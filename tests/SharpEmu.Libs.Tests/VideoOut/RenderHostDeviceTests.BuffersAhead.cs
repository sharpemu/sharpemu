// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Agc;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.ShaderCompiler;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.Libs.Tests.VideoOut;

public sealed unsafe partial class RenderHostDeviceTests
{
    // Two dispatches move a word on through memory that has no buffer yet, in one slice or in two that are recorded side by side. The workers make the
    // buffers and the render thread records nothing itself, unless one has lost its range in the meantime.
    [Theory]
    [InlineData("one slice", 5u, 0)]
    [InlineData("two slices", 5u, 0)]
    [InlineData("a store in the slice", 9u, 0)]
    [InlineData("a store between the dispatches", 9u, 0)]
    [InlineData("a store in front of the same dispatch", 9u, 0)]
    [InlineData("another buffer since", 5u, 2)]
    [InlineData("dropped since", 5u, 2)]
    public void DispatchesOverMemoryWithoutABufferAreJoined(string kind, uint expected, int recordedInline)
    {
        if (!GatePrerequisites.Ready(_vulkan, shaderInt64: true)) return;
        using var presenter = new PresenterUnderTest(_vulkan);
        presenter.LoadRenderingCommands();
        presenter.SetField("_minStorageBufferOffsetAlignment", 256UL);
        var harness = presenter.Harness;
        // Larger than what a worker copies out of guest memory.
        const uint bytes = 0x8000;
        // Each at another offset: a worker remembers its uses in slots by the low bits of their address. Mappings this large do not get one buffer as a whole.
        ulong[] memory = [.. Enumerable.Range(0, 3).Select(index => harness.MapBacked(0x200000, ReadWrite) + (ulong)index * GuestBufferCache.CachingPageSize)];
        harness.Write(memory[0] + bytes - 4, [5, 0, 0, 0]);
        var host = (ICommandStreamHost)presenter.Instance;
        var translation = AgcExports.CreateCommandStreamTranslation(host.Memory, host);
        presenter.SetField("_translation", translation);
        var previous = GuestGpuMemoryHook.Current;
        GuestGpuMemoryHook.Attach(harness.Gpu);
        harness.Cache.GpuMemory = harness.Gpu;
        try
        {
            presenter.Run(() =>
            {
                uint[] BufferAt(ulong address) => [(uint)address, (uint)(address >> 32), bytes, 0];
                var copies = new[] { 0, 1 }.Select(index => (Stage: ShortSliceTests.MakeAtomicAddStage(presenter, 0, out var module,
                    Program(BufferLoad(0, 0, (int)bytes - 4), BufferStore(8, 4, (int)bytes - 4), EndProgram(16)),
                    userData: [.. BufferAt(memory[index]), .. BufferAt(memory[index + 1])], programId: 60u + (ulong)index), Module: module)).ToArray();
                var inline = 0;
                using var cutter = new ShortSliceTests.Cutter(presenter, record: item =>
                {
                    if (item is AgcExports.GlobalBarrierWork) host.EmitGlobalBarrier();
                    else
                    {
                        inline++;
                        translation.RunDeferred(item);
                    }
                });
                cutter.BindToPresenter();
                try
                {
                    void Fill()
                    {
                        // Too few items for the workers to record a refused slice again.
                        for (var index = 0; index < 4; index++) cutter.Add(AgcExports.GlobalBarrierWork.Instance);
                    }

                    cutter.Call(() => { });
                    Fill();
                    if (kind == "a store in the slice") cutter.Write(memory[0] + bytes - 4, 9, 0, 0, 0);
                    cutter.Add(ShortSliceTests.DispatchOf(copies[0].Stage, copies[0].Module));
                    cutter.Add(AgcExports.GlobalBarrierWork.Instance);
                    if (kind == "a store between the dispatches") cutter.Write(memory[1] + bytes - 4, 9, 0, 0, 0);
                    if (kind == "a store in front of the same dispatch")
                    {
                        cutter.Write(memory[0] + bytes - 4, 9, 0, 0, 0);
                        cutter.Add(ShortSliceTests.DispatchOf(copies[0].Stage, copies[0].Module));
                        cutter.Add(AgcExports.GlobalBarrierWork.Instance);
                    }

                    if (kind == "two slices")
                    {
                        Fill();
                        cutter.Call(() => { });
                        Fill();
                    }

                    cutter.Add(ShortSliceTests.DispatchOf(copies[1].Stage, copies[1].Module));
                    Fill();
                    cutter.Call(() => { });
                    var slices = cutter.Cut();
                    Assert.Equal(kind == "two slices" ? 2 : 1, slices.Count);
                    Assert.All(slices, static slice => Assert.True(slice.Done.Wait(TimeSpan.FromSeconds(10))));
                    Assert.False(harness.Cache.IsRegionRegistered(memory[1], bytes));
                    // It holds more than the buffer that a worker made there, and what is free in the two blocks.
                    var since = kind == "another buffer since";
                    if (since) _ = harness.Cache.ObtainBuffer(memory[1], 2 * bytes, isWritten: false, allowStream: false);
                    if (kind == "dropped since") harness.Cache.DropUnusedBuffersAhead(long.MaxValue);
                    cutter.Run();
                    Assert.Equal(recordedInline, inline);
                    Assert.Equal(since ? 4 * bytes : bytes, harness.Cache.GetBuffer(harness.Cache.FindBuffer(memory[1], bytes)).RangeSize);
                    Assert.True(harness.Cache.IsRegionRegistered(memory[2], bytes));
                    harness.Scheduler.Finish();
                }
                finally
                {
                    presenter.SetField("_commandThread", null!);
                }
            });
            foreach (var address in memory) Assert.True(harness.Cache.TrySynchronizeCpuRead(address + bytes - 4, sizeof(uint)));
            Assert.Equal(expected, harness.ReadUInt32(memory[2] + bytes - 4));
        }
        finally
        {
            GuestGpuMemoryHook.Attach(previous);
        }

        harness.Shutdown();
        _vulkan!.AssertNoValidationMessages();
    }

    // A store finds no buffer and goes to guest memory alone. The program behind it writes to the same page and brings a buffer that holds the word, too. The
    // second store covers the word, or that and the one that the program uses. It can neither be recorded, since the first one lands behind the segment, nor go
    // to guest memory alone, since the program finds its buffer again without a look at the stores.
    [Theory]
    [InlineData("reads", 1, 5u + 5u, 5u)]
    [InlineData("reads", 2, 5u + 7u, 7u)]
    [InlineData("writes", 2, 0u, 8u)]
    public void AStoreOverOneThatFoundNoBufferWaitsForItsJoin(string program, int words, uint sum, uint last)
    {
        if (!GatePrerequisites.Ready(_vulkan, shaderInt64: true)) return;
        using var presenter = new PresenterUnderTest(_vulkan);
        presenter.LoadRenderingCommands();
        presenter.SetField("_minStorageBufferOffsetAlignment", 256UL);
        var harness = presenter.Harness;
        // Larger than what a worker copies out of guest memory.
        const uint bytes = 0x8000;
        var (memory, sums) = (harness.MapBacked(0x10000, ReadWrite), harness.MapBacked(0x10000, ReadWrite));
        var (word, used, counted) = (memory + 0x40FC, memory + 0x4100, memory + 0x4200);
        harness.Write(used, BitConverter.GetBytes(5));
        var host = (ICommandStreamHost)presenter.Instance;
        var translation = AgcExports.CreateCommandStreamTranslation(host.Memory, host);
        presenter.SetField("_translation", translation);
        var previous = GuestGpuMemoryHook.Current;
        GuestGpuMemoryHook.Attach(harness.Gpu);
        harness.Cache.GpuMemory = harness.Gpu;
        var inline = 0;
        try
        {
            presenter.Run(() =>
            {
                _ = harness.Cache.ObtainBuffer(sums, 0x10000, isWritten: false, allowStream: false);
                harness.Cache.RefreshSnapshot();
                using var cutter = new ShortSliceTests.Cutter(presenter, record: item =>
                {
                    if (item is AgcExports.GlobalBarrierWork) host.EmitGlobalBarrier();
                    else
                    {
                        inline++;
                        translation.RunDeferred(item);
                    }
                });
                cutter.BindToPresenter();
                try
                {
                    var stage = program == "writes" ? ShortSliceTests.MakeAtomicAddStage(presenter, used, out var module)
                        : MakeAddWordStage(presenter, used, bytes, counted, 70, out module);
                    var syncs = 0;
                    void Use()
                    {
                        cutter.Add(ShortSliceTests.DispatchOf(stage, module, guestSyncs: ++syncs));
                        cutter.Add(AgcExports.GlobalBarrierWork.Instance);
                    }

                    void Fill()
                    {
                        for (var index = 0; index < 4; index++) cutter.Add(AgcExports.GlobalBarrierWork.Instance);
                    }

                    cutter.Call(() => { });
                    Fill();
                    cutter.Write(word, BitConverter.GetBytes(1));
                    Use();
                    cutter.Write(word, [.. BitConverter.GetBytes(2), .. words == 2 ? BitConverter.GetBytes(7) : []]);
                    Use();
                    Fill();
                    cutter.Call(() => { });
                    Assert.True(Assert.Single(cutter.Cut()).Done.Wait(TimeSpan.FromSeconds(10)));
                    cutter.Run();
                    // What the card finds there from now on.
                    translation.RunDeferred(ShortSliceTests.DispatchOf(MakeAddWordStage(presenter, word, sizeof(uint), sums + 4, 71, out var reader), reader));
                    translation.RunDeferred(ShortSliceTests.DispatchOf(MakeAddWordStage(presenter, used, sizeof(uint), sums + 8, 72, out reader), reader));
                    translation.RunDeferred(ShortSliceTests.DispatchOf(MakeAddWordStage(presenter, counted, sizeof(uint), sums, 73, out reader), reader));
                    harness.Scheduler.Finish();
                }
                finally
                {
                    presenter.SetField("_commandThread", null!);
                }
            });
            foreach (var address in new[] { sums, word, used }) Assert.True(harness.Cache.TrySynchronizeCpuRead(address, sizeof(uint)));
            Assert.Equal((sum, 2u, last), (harness.ReadUInt32(sums), harness.ReadUInt32(sums + 4), harness.ReadUInt32(sums + 8)));
            Assert.Equal((2u, last, 0), (harness.ReadUInt32(word), harness.ReadUInt32(used), inline));
        }
        finally
        {
            GuestGpuMemoryHook.Attach(previous);
        }

        harness.Shutdown();
        _vulkan!.AssertNoValidationMessages();
    }
}
