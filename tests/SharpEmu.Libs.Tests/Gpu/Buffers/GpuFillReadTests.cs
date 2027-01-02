// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.InteropServices;
using SharpEmu.Libs.Tests.Gpu.Vulkan;
using Silk.NET.Vulkan;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;

namespace SharpEmu.Libs.Tests.Gpu.Buffers;

// A title clears the metadata of a surface with a program and binds the surface next. The bind looks at the metadata.
public sealed class GpuFillReadTests(HeadlessVulkanFixture fixture) : IClassFixture<HeadlessVulkanFixture>
{
    private const uint Word = 0x80808080;

    [Theory]
    [InlineData("nothing", true)]
    [InlineData("a larger buffer", true)]
    [InlineData("a write beside it", true)]
    [InlineData("a write", false)]
    [InlineData("a copy into the middle of a word", false)]
    [InlineData("a store through an address", false)]
    public void AReadOfWhatTheGpuFilledWaitsOnlyBehindALaterWrite(string later, bool known)
    {
        if (fixture.Vulkan is not { } vulkan) return;
        using var harness = new CacheHarness(vulkan);
        var cache = harness.Cache;
        var address = harness.MapBacked(0x40000, ReadWrite);
        var (keys, source) = (address + 0x2000, address + 0x38000);
        harness.Write(source, [0x80, 0x80, 0x80, 0x80]);
        void Store(ulong target)
        {
            var (buffer, offset) = cache.ObtainBuffer(target, 4, isWritten: true);
            buffer.Fill(offset, 4, 5);
        }

        harness.Worker.Run(() =>
        {
            var (buffer, offset) = cache.ObtainBuffer(address, 0x10000, isWritten: true);
            vulkan.Vk.CmdFillBuffer(new CommandBuffer(harness.Scheduler.Current.TransferHandle), buffer.Handle, offset, 0x10000, Word);
            cache.NoteGpuFill(address, 0x10000, Word);
            if (later == "a larger buffer") _ = cache.ObtainBuffer(address, 0x30000, isWritten: false, allowStream: false);
            if (later == "a write beside it") Store(keys + 0x1000);
            if (later == "a write") Store(keys + 0x800);
            if (later == "a copy into the middle of a word") cache.CopyBuffer(keys + 0x801, source, 4, dstGds: false, srcGds: false);
            if (later == "a store through an address") cache.NoteDeviceAddressWrites(keys, 0x1000);
            var tick = harness.Scheduler.CurrentTick;
            cache.ReadMemory(keys, 0x1000);
            Assert.Equal(known, tick == harness.Scheduler.CurrentTick);
            Assert.False(cache.HasGpuDirtyBytes(keys, 0x1000));
            if (known) Assert.True(cache.HasGpuDirtyBytes(keys + 0x1000, 4));
        });

        var words = MemoryMarshal.Cast<byte, uint>(harness.ReadBacking(keys, 0x1000)).ToArray();
        for (var index = 0; index < words.Length; index++) Assert.Equal(later == "a write" && index == 0x200 ? 5 : Word, words[index]);
        harness.Shutdown();
        vulkan.AssertNoValidationMessages();
    }

    // Which pages a program stored to through addresses is known once it has run. It cannot have changed what a later submission filled.
    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    public void AFillBehindStoresThroughAddressesIsKnownBeforeTheyAreReported(bool filledLater, bool storesAgain, bool known)
    {
        if (fixture.Vulkan is not { } vulkan) return;
        using var harness = new CacheHarness(vulkan);
        var cache = harness.Cache;
        var keys = harness.MapBacked(0x10000, ReadWrite);
        harness.Worker.Run(() =>
        {
            var (buffer, offset) = cache.ObtainBuffer(keys, 0x10000, isWritten: true);
            cache.NoteDeviceAddressWriter();
            if (filledLater) harness.Scheduler.Flush();
            buffer.Fill(offset, 0x10000, Word);
            cache.NoteGpuFill(keys, 0x10000, Word);
            if (storesAgain) cache.NoteDeviceAddressWriter();
            Assert.True(cache.HasUnreportedStores);
            var tick = harness.Scheduler.CurrentTick;
            cache.ReadMemory(keys, 0x1000);
            Assert.Equal(known, tick == harness.Scheduler.CurrentTick);
        });

        Assert.All(MemoryMarshal.Cast<byte, uint>(harness.ReadBacking(keys, 0x1000)).ToArray(), static word => Assert.Equal(Word, word));
        harness.Shutdown();
        vulkan.AssertNoValidationMessages();
    }

    // The memory was a surface before, whose picture is still on its way there. Memory holds the word already, so only the read can tell that it is newer.
    [Fact]
    public void AFillThatWasReadStaysWhenTheSurfaceBeforeItLands()
    {
        if (fixture.Vulkan is not { } vulkan) return;
        using var harness = new CacheHarness(vulkan);
        var keys = harness.MapBacked(0x20000, ReadWrite) + 0x4000;
        var surface = AsColorTarget(Color32(keys, 1024));
        surface.Description.MipLayout[0] = new() { Offset = 0, Size = 0x1000, Pitch = 1024, Height = 1 };
        var id = harness.Acquire(ref surface);
        Assert.True(harness.Worker.Run(() => harness.Images.TryClearImageFromBuffer(keys, 0x1000, 0x11111111)));
        harness.Worker.Run(() =>
        {
            harness.Images.SetCollectionThresholds(1, 1, ulong.MaxValue, 1000);
            harness.Images.ResetRecency([id], 1000);
            harness.Images.RunGarbageCollector();
            var (buffer, offset) = harness.Cache.ObtainBuffer(keys, 0x1000, isWritten: true);
            buffer.Fill(offset, 0x1000, 0);
            harness.Cache.NoteGpuFill(keys, 0x1000, 0);
            harness.Cache.ReadMemory(keys, 0x1000);
        });
        harness.Finish();
        Assert.Equal(new byte[0x1000], harness.ReadBacking(keys, 0x1000).ToArray());
        harness.Shutdown();
        vulkan.AssertNoValidationMessages();
    }
}
