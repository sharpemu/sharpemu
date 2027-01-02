// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using SharpEmu.GnmMode.Shaders;
using SharpEmu.HLE;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.HLE.Host;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Buffers;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Vulkan;
using SharpEmu.ShaderCompiler.Resources;
using Xunit;

namespace SharpEmu.Libs.Tests.Loader;

[Collection(SchedulingStateCollection.Name)]
public sealed class GcnSourceWatchTests
{
    private const GuestPageProtection ReadWrite = GuestPageProtection.Read | GuestPageProtection.Write;

    private sealed class CountingMemory(ICpuMemory inner, ulong source, ulong size) : ICpuMemory
    {
        public int SourceReads;

        public bool TryRead(ulong address, Span<byte> destination)
        {
            if (address < source + size && source < address + (ulong)destination.Length) SourceReads++;
            return inner.TryRead(address, destination);
        }

        public bool TryWrite(ulong address, ReadOnlySpan<byte> data) => inner.TryWrite(address, data);

        public bool CanRead(ulong address, ulong size) => inner.CanRead(address, size);
    }

    private sealed class Scene : IDisposable
    {
        private readonly HeadlessVulkan _vulkan;
        private readonly FatalScope _fatal = new();
        private readonly GcnShaderFrontend _frontend;
        private readonly uint[] _words;

        public Scene(HeadlessVulkan vulkan, uint side, ulong offset)
        {
            _vulkan = vulkan;
            var mapped = Math.Max(0x20000, ((ulong)side * side * 4 + 0xFFFF) & ~0xFFFFUL);
            Harness = new CacheHarness(vulkan, backingBytes: Math.Max(32UL << 20, 3 * mapped));
            GuestGpuMemoryHook.Attach(Harness.Gpu);
            Source = Harness.MapBacked(mapped, ReadWrite) + offset;
            Shadow = Harness.MapBacked(mapped, ReadWrite);
            Other = Harness.MapBacked(0x20000, ReadWrite);
            Memory = new CountingMemory(Harness.Memory, Source, side * side * 4);
            _frontend = new GcnShaderFrontend(Memory, _ => Shadow);
            uint[] descriptor = [(uint)(Source >> 8), 10u << 20 | (uint)(Source >> 40), (side - 1) | ((side - 1) << 14),
                (9u << 28) | (13u << 20) | 0xFAC, (side - 1) << 13, 0, 0, 0];
            _words = _frontend.NormalizeImageForResolution(descriptor, ShaderStage.Pixel, 0x50C, "test-watch", true);
            Assert.Equal(Shadow, new TextureDescriptorWords(_words).BaseAddress);
        }

        public CacheHarness Harness { get; }

        public CountingMemory Memory { get; }

        public ulong Source { get; }

        public ulong Shadow { get; }

        public ulong Other { get; }

        public bool Ready => Harness.Worker.Run(() => _frontend.IsTexturePrepared(_words, ordered: true, out _, out _));

        public void Prepare() => Harness.Worker.Run(() => Assert.True(_frontend.PrepareTexture(_words)));

        public uint FirstTexel => BinaryPrimitives.ReadUInt32LittleEndian(Harness.Read(Shadow, 4));

        public void Dispose()
        {
            GuestGpuMemoryHook.Attach(null);
            Harness.Dispose();
            _fatal.Dispose();
            _vulkan.Dispose();
        }
    }

    private static Scene? Create(uint side = 64, ulong offset = 0)
    {
        var vulkan = HeadlessVulkan.TryCreate();
        return GatePrerequisites.Ready(vulkan) ? new Scene(vulkan!, side, offset) : null;
    }

    private static byte[] Word(uint value) => BitConverter.GetBytes(value);

    [Fact]
    public void AnUnwrittenSourceIsReadOnlyForItsFirstUse()
    {
        using var scene = Create();
        if (scene is null) return;
        scene.Harness.Write(scene.Source, Word(0x11223344));
        scene.Prepare();
        Assert.Equal(0x11223344u, scene.FirstTexel);
        Assert.Equal(HostPageProtection.ReadOnly, scene.Harness.Protection(scene.Source));
        var reads = scene.Memory.SourceReads;

        for (var epoch = 0; epoch < 64; epoch++)
        {
            GcnSampledImageDetiler.AdvanceEpoch();
            Assert.True(scene.Ready);
            scene.Prepare();
        }

        Assert.Equal(reads, scene.Memory.SourceReads);
    }

    [Fact]
    public void AWideTextureIsNotReadAgainForWritesElsewhere()
    {
        using var scene = Create(side: 2304);
        if (scene is null) return;
        scene.Prepare();
        var reads = scene.Memory.SourceReads;
        for (var epoch = 0u; epoch < 40; epoch++)
        {
            scene.Harness.Worker.Run(() => scene.Harness.Cache.WriteHostMemory(scene.Other, Word(epoch)));
            GcnSampledImageDetiler.AdvanceEpoch();
            Assert.True(scene.Ready);
            scene.Prepare();
        }

        Assert.Equal(reads, scene.Memory.SourceReads);
        scene.Harness.Worker.Run(() => scene.Harness.Cache.WriteHostMemory(scene.Source, Word(0xA0B0C0D0)));
        Assert.False(scene.Ready);
        scene.Prepare();
        Assert.Equal(0xA0B0C0D0u, scene.FirstTexel);
    }

    [Theory]
    [InlineData("guest")]
    [InlineData("emulator")]
    [InlineData("stream")]
    public void AWriteIsTakenByTheNextUseOfTheSameFrame(string writer)
    {
        using var scene = Create();
        if (scene is null) return;
        scene.Prepare();
        Assert.True(scene.Ready);

        switch (writer)
        {
            case "guest":
                Assert.True(scene.Harness.Gpu.TryResolveFault(FaultKind.Write, scene.Source));
                Assert.Equal(HostPageProtection.ReadWrite, scene.Harness.Protection(scene.Source));
                scene.Harness.Write(scene.Source, Word(0xA0B0C0D0));
                break;
            case "emulator":
                Assert.True(scene.Harness.Memory.TryWrite(scene.Source, Word(0xA0B0C0D0)));
                break;
            default:
                scene.Harness.Worker.Run(() => scene.Harness.Cache.WriteHostMemory(scene.Source, Word(0xA0B0C0D0)));
                break;
        }

        Assert.False(scene.Ready);
        scene.Prepare();
        Assert.Equal(0xA0B0C0D0u, scene.FirstTexel);
        Assert.True(scene.Ready);
    }

    [Fact]
    public void AGpuWriteMovesTheTextureToTheGpuCopy()
    {
        using var scene = Create();
        if (scene is null) return;
        scene.Prepare();

        scene.Harness.Worker.Run(() => scene.Harness.Cache.FillBuffer(scene.Source, 0x100, 0x55667788, false));

        Assert.False(scene.Ready);
        scene.Prepare();
        Assert.True(scene.Ready);
        var (buffer, offset) = scene.Harness.Worker.Run(() => scene.Harness.Cache.ObtainBuffer(scene.Shadow, 0x100, isWritten: false));
        Assert.Equal(0x55667788u, BitConverter.ToUInt32(scene.Harness.ReadBack(buffer, offset, 4)));
    }

    [Fact]
    public void AStoreBesideTheTextureOnEveryFrameEndsTheWatching()
    {
        using var scene = Create(side: 16, offset: 0x400);
        if (scene is null) return;
        scene.Prepare();
        var faults = 0;
        for (var epoch = 0; epoch < 30; epoch++)
        {
            if (scene.Harness.Protection(scene.Source) == HostPageProtection.ReadOnly)
            {
                faults++;
                Assert.True(scene.Harness.Gpu.TryResolveFault(FaultKind.Write, scene.Source - 0x400));
            }

            GcnSampledImageDetiler.AdvanceEpoch();
            scene.Prepare();
            Assert.True(scene.Ready);
        }

        Assert.Equal(2, faults);
        scene.Harness.Write(scene.Source, Word(0x0F1E2D3C));
        GcnSampledImageDetiler.AdvanceEpoch();
        scene.Prepare();
        Assert.Equal(0x0F1E2D3Cu, scene.FirstTexel);
    }
}
