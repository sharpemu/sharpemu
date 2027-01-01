// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.HLE.Host;
using SharpEmu.Libs.Agc;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Gpu.Vulkan;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Vulkan;
using Silk.NET.Vulkan;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;
using ResourceSnapshot = SharpEmu.ShaderCompiler.Resources.ResourceSnapshot;

namespace SharpEmu.Libs.Tests.VideoOut;

public sealed unsafe partial class RenderHostDeviceTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void PendingDumpPreservesDirtyNeighborAndLaterOverlappingFill(bool laterFill, bool deferredLabel)
    {
        if (!Ready()) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        var harness = presenter.Harness;
        var address = harness.MapBacked(0x10000, ReadWrite);
        var previous = GuestGpuMemoryHook.Current;
        GuestGpuMemoryHook.Attach(harness.Gpu);
        try
        {
            presenter.Run(() =>
            {
                var (buffer, offset) = harness.Cache.ObtainBuffer(address + 16, 4, true);
                buffer.Fill(offset, 4, 0x12345678);
                var pending = presenter.GetField<PendingGuestPublications>("_guestPublications");
                var entry = pending.Add(0, address, 8);
                pending.Register(entry, harness.Scheduler.CurrentTick);
                harness.Scheduler.QueueMemoryPublication(() => pending.Publish(entry, () =>
                {
                    Assert.False(SubmissionScheduler.InDeferredOperation);
                    Assert.True(harness.Memory.TryWrite(address, BitConverter.GetBytes((1UL << 63) | 37)));
                }));
                harness.Scheduler.Flush();
                if (deferredLabel)
                    Assert.True(((ICommandStreamHost)presenter.Instance).TryDeferEndOfPipe(0,
                        new EndOfPipeWrite(EndOfPipeWriteKind.Write64, 1, address, 91)));
                if (laterFill)
                    harness.Cache.FillBuffer(address, 8, 0x11223344, false);
                harness.Scheduler.FinishMemoryAccess();
                Assert.Equal(0, pending.Count);
            });
            var bytes = harness.Read(address, 20);
            Assert.Equal(laterFill ? 0x1122334411223344UL : deferredLabel ? 91UL : (1UL << 63) | 37,
                BinaryPrimitives.ReadUInt64LittleEndian(bytes));
            Assert.Equal(0x12345678u, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(16)));
        }
        finally
        {
            GuestGpuMemoryHook.Attach(previous);
        }
        harness.Shutdown();
    }

    // Both copies take the label, its neighbours stay with the card, and neither the newest writer of the page nor a newer label at the
    // address, whose work has not run, is waited for.
    [Fact]
    public void ALabelLandsInAPageOfTheCardWithoutTheRestOfThePage()
    {
        if (!Ready()) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        var harness = presenter.Harness;
        var address = harness.MapBacked(0x10000, ReadWrite);
        var label = address + 0x20;
        var previous = GuestGpuMemoryHook.Current;
        GuestGpuMemoryHook.Attach(harness.Gpu);
        try
        {
            var host = (ICommandStreamHost)presenter.Instance;
            var (buffer, offset) = presenter.Run(() =>
            {
                var bound = harness.Cache.ObtainBuffer(address, 0x40, true);
                bound.Buffer.Fill(bound.Offset, 0x40, 0x12345678);
                Assert.True(host.TryDeferEndOfPipe(0, new(EndOfPipeWriteKind.Write32, 1, label, 7, WaitForGpu: true)));
                harness.Scheduler.Flush();
                harness.Scheduler.Wait(harness.Scheduler.CurrentTick - 1);
                bound.Buffer.Fill(bound.Offset, 0x10, 0x9ABCDEF0);
                Assert.True(host.TryDeferEndOfPipe(0, new(EndOfPipeWriteKind.Write32, 1, label, 8, WaitForGpu: true)));
                var tick = harness.Scheduler.CurrentTick;
                harness.Scheduler.RunCompletedOperations();
                Assert.Equal(tick, harness.Scheduler.CurrentTick);
                Assert.Equal(7u, BinaryPrimitives.ReadUInt32LittleEndian(harness.ReadBacking(label, 4)));
                Assert.True(harness.Cache.HasGpuDirtyBytes(address, 0x20));
                return bound;
            });
            Assert.Equal(7u, BinaryPrimitives.ReadUInt32LittleEndian(harness.ReadBack(buffer, offset + 0x20, 4)));
            presenter.Run(() => harness.Scheduler.FinishMemoryAccess());
            // As the page fault of a guest read.
            Assert.True(harness.Cache.DownloadToCpu(address, 4));
            var bytes = harness.Read(address, 0x40);
            Assert.Equal([0x9ABCDEF0u, 0x12345678u, 8u], [.. new[] { 0, 0x10, 0x20 }.Select(at => BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(at)))]);
        }
        finally
        {
            GuestGpuMemoryHook.Attach(previous);
        }
        harness.Shutdown();
    }

    // A shader resource read behind a held-back command write sees the written bytes, as the command processor's
    // own reads do; it used to read memory the write had not reached yet.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ResourceReadCompletesAnOverlappingHeldWrite(bool resident)
    {
        if (!Ready()) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        var harness = presenter.Harness;
        var address = harness.MapBacked(0x10000, ReadWrite);
        var previous = GuestGpuMemoryHook.Current;
        GuestGpuMemoryHook.Attach(harness.Gpu);
        try
        {
            var (read, left) = presenter.Run(() =>
            {
                var pending = presenter.GetField<PendingGuestPublications>("_guestPublications");
                var entry = pending.AddWrite(33, address + 0x40, 4);
                pending.Register(entry, harness.Scheduler.CurrentTick);
                harness.Scheduler.QueueMemoryPublication(() => pending.Publish(entry, () =>
                    Assert.True(harness.Memory.TryWrite(address + 0x40, BitConverter.GetBytes(0x55667788u)))));
                harness.Scheduler.Flush();
                var host = (IShaderPipelineHost)presenter.Instance;
                uint word;
                if (resident)
                {
                    var bytes = new byte[sizeof(uint)];
                    Assert.True(host.TryReadResidentGuestBytes(address + 0x40, bytes, false));
                    word = BinaryPrimitives.ReadUInt32LittleEndian(bytes);
                }
                else
                {
                    Assert.True(host.TryReadGuestWord(address + 0x40, out word));
                }

                return (word, pending.Count);
            });
            Assert.Equal(0x55667788u, read);
            Assert.Equal(0, left);
        }
        finally
        {
            GuestGpuMemoryHook.Attach(previous);
        }
        harness.Shutdown();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void NestedResourceReadWaitsForTheDispatchTick(bool submitWriter, bool publishBeforeDispatch)
    {
        if (!GatePrerequisites.Ready(_vulkan, shaderInt64: true)) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        presenter.LoadRenderingCommands();
        presenter.SetField("_minStorageBufferOffsetAlignment", 256UL);
        var harness = presenter.Harness;
        var table = harness.MapBacked(0x10000, ReadWrite);
        var header = table + 0x4000;
        var original = table + 0x8000;
        var updated = original + 4;
        harness.Write(table + 16, BitConverter.GetBytes(header));
        var descriptor = new byte[16];
        BinaryPrimitives.WriteUInt64LittleEndian(descriptor, original);
        BinaryPrimitives.WriteUInt32LittleEndian(descriptor.AsSpan(8), 256);
        BinaryPrimitives.WriteUInt32LittleEndian(descriptor.AsSpan(12), 0x16204);
        harness.Write(header + 48, descriptor);
        var plan = Extract(Program(ScalarLoad(0, 0, 8, count: 2, immediateOffset: 16),
            ScalarLoad(8, 8, 12, count: 4, immediateOffset: 48), BufferLoad(16, 12), EndProgram(24)), userDataCount: 2);
        var previous = GuestGpuMemoryHook.Current;
        GuestGpuMemoryHook.Attach(harness.Gpu);
        try
        {
            presenter.Run(() =>
            {
                var host = (IShaderPipelineHost)presenter.Instance;
                var render = presenter.RenderHost;
                var vulkan = _vulkan!;
                using var readback = new VulkanAsyncReadback(vulkan.DeviceInfo, harness.Scheduler, vulkan.ReadbackQueue, vulkan.QueueFamily, harness.Scheduler.QueueGate);
                harness.Cache.AsyncReadback = readback;
                try
                {
                    var inputs = Inputs([(uint)table, (uint)(table >> 32)], host.TryReadGuestWord, host.TryReadCleanGuestWord);
                    uint PlannedBaseLow()
                    {
                        var snapshot = new ResourceSnapshot();
                        var specialization = new ResourceSpecialization();
                        Assert.True(ResourceMaterializer.Materialize(plan, inputs, ref snapshot, ref specialization));
                        return Assert.Single(snapshot.Buffers)[0];
                    }

                    Assert.Equal((uint)original, PlannedBaseLow());
                    var stage = ShortSliceTests.MakeAtomicAddStage(presenter, header + 48, out var module);
                    var input = new ComputeInputInfo { Stage = stage, ThreadsX = 1, ThreadsY = 1, ThreadsZ = 1 };
                    var pipeline = host.CreateComputePipeline(new ComputePipelineDescription { Program = module, Stage = stage.Program!, Input = input });
                    ulong writerTick;
                    using (render.BeginPreparation())
                    {
                        var bindings = render.PrepareBindings(stage);
                        render.BindResources(bindings);
                        harness.Scheduler.Flush();
                        if (publishBeforeDispatch) Assert.Equal((uint)original, PlannedBaseLow());
                        render.CommitBindings(PipelineBindPoint.Compute, in pipeline, [bindings]);
                        render.BeginCheckedDispatch();
                        render.BindPipeline(PipelineBindPoint.Compute, in pipeline);
                        writerTick = harness.Scheduler.CurrentTick;
                        render.Dispatch(4, 1, 1);
                        render.EndCheckedDispatch();
                        render.ShaderWriteBarrier(PipelineStageFlags.ComputeShaderBit);
                    }
                    if (submitWriter) harness.Scheduler.Flush();
                    Assert.Equal(BitConverter.GetBytes((uint)original), harness.ReadBacking(header + 48, sizeof(uint)));
                    Assert.False(host.TryPeekResidentGuestBytes(header + 48, new byte[sizeof(uint)]));
                    Assert.Equal((uint)updated, PlannedBaseLow());
                    var owner = harness.Cache.GetBuffer(harness.Cache.FindBuffer(header + 48, sizeof(uint)));
                    Assert.Equal(writerTick, owner.LastGpuWriteTickIn(owner.Offset(header + 48), sizeof(uint)));
                }
                finally
                {
                    harness.Scheduler.Finish();
                    harness.Cache.AsyncReadback = null;
                }
            });
        }
        finally
        {
            GuestGpuMemoryHook.Attach(previous);
        }
        harness.Shutdown();
        _vulkan!.AssertNoValidationMessages();
    }

    // A binding can force a submission in front of the dispatch it is for. The marks of that dispatch come with the next one, and until then
    // no thread of the guest gets a page to store beside it.
    [Fact]
    public void AStoreWaitsForADispatchThatIsBoundInFrontOfASubmission()
    {
        if (!Ready()) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        presenter.LoadRenderingCommands();
        presenter.SetField("_minStorageBufferOffsetAlignment", 256UL);
        var harness = presenter.Harness;
        const uint bytes = 2 << 20;
        var address = harness.MapBacked(bytes, ReadWrite);
        var previous = GuestGpuMemoryHook.Current;
        GuestGpuMemoryHook.Attach(harness.Gpu);
        try
        {
            TestThread<bool> store = null!;
            presenter.Run(() =>
            {
                var render = presenter.RenderHost;
                var stage = ShortSliceTests.MakeAtomicAddStage(presenter, address, out var module, bytes: bytes);
                var input = new ComputeInputInfo { Stage = stage, ThreadsX = 1, ThreadsY = 1, ThreadsZ = 1 };
                var pipeline = ((IShaderPipelineHost)presenter.Instance).CreateComputePipeline(
                    new ComputePipelineDescription { Program = module, Stage = stage.Program!, Input = input });
                using (render.BeginPreparation())
                {
                    var bindings = render.PrepareBindings(stage);
                    render.BindResources(bindings);
                    harness.Scheduler.Finish();
                    store = TestThread.Run(() =>
                    {
                        harness.Store.MarkCpuWrite(address + 0x800, sizeof(uint));
                        harness.Write(address + 0x800, BitConverter.GetBytes(9));
                    });
                    store.Join(TimeSpan.FromMilliseconds(200));
                    render.CommitBindings(PipelineBindPoint.Compute, in pipeline, [bindings]);
                    render.BeginCheckedDispatch();
                    render.BindPipeline(PipelineBindPoint.Compute, in pipeline);
                    render.Dispatch(1, 1, 1);
                    render.EndCheckedDispatch();
                    render.ShaderWriteBarrier(PipelineStageFlags.ComputeShaderBit);
                }
            });
            Assert.True(store.Join(TimeSpan.FromSeconds(30)));
            Assert.True(harness.Cache.DownloadToCpu(address, sizeof(uint)));
            Assert.Equal((1, 9), (BitConverter.ToInt32(harness.ReadBacking(address, 4)), BitConverter.ToInt32(harness.ReadBacking(address + 0x800, 4))));
        }
        finally
        {
            GuestGpuMemoryHook.Attach(previous);
        }
        harness.Shutdown();
        _vulkan!.AssertNoValidationMessages();
    }

    // A held command-processor write or a pending occlusion dump over a range lands before a shader reads it, through a
    // buffer binding or a planned device address alike. A shader that reads any address finds the held write in the buffer.
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(false, true, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void APendingPublicationIsVisibleToAGpuReader(bool dump, bool deviceAddress, bool planned = true)
    {
        if (!Ready()) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        presenter.LoadRenderingCommands();
        var harness = presenter.Harness;
        var address = harness.MapBacked(0x10000, ReadWrite) + 0x40;
        harness.Write(address, BitConverter.GetBytes(0x1111111111111111UL));
        var program = FixedProgramProvider.EmptyProgram(ShaderStageKind.Compute, 3);
        var snapshot = new ResourceSnapshot
        {
            DeviceAddressRanges = [new DeviceAddressRange(0, address, 32, planned, false)],
        };
        var expected = dump ? (1UL << 63) | 37 : 0x5566778899AABBCCUL;
        var previous = GuestGpuMemoryHook.Current;
        GuestGpuMemoryHook.Attach(harness.Gpu);
        try
        {
            var (buffer, offset, left) = presenter.Run(() =>
            {
                var pending = presenter.GetField<PendingGuestPublications>("_guestPublications");
                var entry = dump ? pending.Add(0, address, 8) : pending.AddWrite(33, address, 8);
                if (!planned)
                {
                    entry.Payload = BitConverter.GetBytes(expected);
                    _ = harness.Cache.FindBuffer(address, 32);
                }
                pending.Register(entry, harness.Scheduler.CurrentTick);
                harness.Scheduler.QueueMemoryPublication(() => pending.Publish(entry, () =>
                {
                    Assert.True(harness.Memory.TryWrite(address, BitConverter.GetBytes(expected)));
                }));
                if (planned) harness.Scheduler.Flush();
                if (deviceAddress)
                {
                    using var preparation = presenter.RenderHost.BeginPreparation();
                    var prepared = presenter.RenderHost.PrepareBindings(new ShaderStageResources(program, snapshot));
                    presenter.RenderHost.PrepareDeviceAddresses();
                    presenter.RenderHost.BindResources(prepared);
                    var found = harness.Cache.GetBuffer(harness.Cache.FindBuffer(address, 32));
                    return (found, found.Offset(address), pending.Count);
                }

                var (obtained, obtainedOffset) = harness.Cache.ObtainBuffer(address, 32, false);
                return (obtained, obtainedOffset, pending.Count);
            });
            harness.Finish();
            var gpuValue = BinaryPrimitives.ReadUInt64LittleEndian(harness.ReadBack(buffer, offset, 8));
            Assert.Equal(expected, gpuValue);
            Assert.Equal(planned ? 0 : 1, left);
        }
        finally
        {
            GuestGpuMemoryHook.Attach(previous);
        }
        harness.Shutdown();
    }

    // Two held-back writes over the end of the same 64 KiB. The CPU writes behind them, so the older one goes into the buffer again, and the newer one with it.
    [Fact]
    public void ARangeReadByAddressTakesWhatStillLandsInItWithoutAWait()
    {
        if (!Ready()) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        presenter.LoadRenderingCommands();
        var harness = presenter.Harness;
        var memory = harness.MapBacked(0x40000, ReadWrite);
        var edge = (memory + 0x10000) & ~0xFFFFUL;
        var stage = new ShaderStageResources(FixedProgramProvider.EmptyProgram(ShaderStageKind.Compute, 3),
            new ResourceSnapshot { DeviceAddressRanges = [new DeviceAddressRange(0, memory, 0x40000, true, false)] });
        var previous = GuestGpuMemoryHook.Current;
        GuestGpuMemoryHook.Attach(harness.Gpu);
        try
        {
            var buffer = presenter.Run(() =>
            {
                var pending = presenter.GetField<PendingGuestPublications>("_guestPublications");
                void Hold(ulong address, int size, byte value)
                {
                    var bytes = Enumerable.Repeat(value, size).ToArray();
                    var entry = pending.AddWrite(33, address, (ulong)size, bytes);
                    pending.Register(entry, harness.Scheduler.CurrentTick);
                    harness.Scheduler.QueueMemoryPublication(() => pending.Publish(entry, () => Assert.True(harness.Memory.TryWrite(address, bytes))));
                }

                void Bind()
                {
                    using var preparation = presenter.RenderHost.BeginPreparation();
                    var prepared = presenter.RenderHost.PrepareBindings(stage);
                    presenter.RenderHost.PrepareDeviceAddresses();
                    presenter.RenderHost.BindResources(prepared);
                }

                Hold(edge - 16, 32, 1);
                Hold(edge - 16, 8, 2);
                var tick = harness.Scheduler.CurrentTick;
                Bind();
                harness.Store.MarkCpuWrite(edge + 0x100, 1);
                harness.Write(edge + 0x100, [9]);
                Bind();
                Assert.Equal((tick, 2), (harness.Scheduler.CurrentTick, pending.Count));
                return harness.Cache.GetBuffer(harness.Cache.FindBuffer(memory, 0x40000));
            });
            harness.Finish();
            var bytes = harness.ReadBack(buffer, buffer.Offset(edge - 16), 0x111);
            Assert.Equal([.. Enumerable.Repeat((byte)2, 8), .. Enumerable.Repeat((byte)1, 24), 0], bytes.AsSpan(0, 33).ToArray());
            Assert.Equal(9, bytes[0x110]);
        }
        finally
        {
            GuestGpuMemoryHook.Attach(previous);
        }
        harness.Shutdown();
        _vulkan!.AssertNoValidationMessages();
    }

    // The queue's store is held back behind the label of another queue. A worker records the dispatch that loads there, wherever the store stands: the
    // join lands it in front of the segment, and what comes behind the dispatch is not seen by it.
    [Theory]
    [InlineData("in front of the slice", 9u)]
    [InlineData("in the slice", 9u)]
    [InlineData("behind the dispatch", 5u)]
    public void ADispatchInASliceLoadsWhatTheHeldStoreInFrontOfItLeaves(string place, uint expected)
    {
        if (!GatePrerequisites.Ready(_vulkan, shaderInt64: true)) return;
        using var presenter = new PresenterUnderTest(_vulkan);
        presenter.LoadRenderingCommands();
        presenter.SetField("_minStorageBufferOffsetAlignment", 256UL);
        var harness = presenter.Harness;
        var label = harness.MapBacked(0x10000, ReadWrite);
        var (held, output) = (harness.MapBacked(0x10000, ReadWrite) + 0x40, harness.MapBacked(0x10000, ReadWrite));
        harness.Write(held, [5, 0, 0, 0]);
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
                var stage = ShortSliceTests.MakeAtomicAddStage(presenter, 0, out var module,
                    Program(MoveVector(0, 2, 0), GlobalMemory(8, "GlobalLoadDword", 4, 2, 4, 4), BufferStore(16, 0), EndProgram(24)),
                    userData: [(uint)output, (uint)(output >> 32), sizeof(uint), 0, (uint)held, (uint)(held >> 32)], programId: 50);
                Assert.True(stage.Program!.DeviceAddressReadsBounded);
                // What a worker cannot make.
                _ = harness.Cache.DeviceAddressFallbackBuffer;
                _ = harness.Cache.FaultBuffer;
                foreach (var range in new[] { held, output }) _ = harness.Cache.ObtainBuffer(range, 0x100, isWritten: false, allowStream: false);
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
                    void StoreAt(string here)
                    {
                        if (here == place) cutter.AsProducer(() => Assert.True(host.TryDeferOrderedWrite(0, held, [9, 0, 0, 0])));
                    }

                    cutter.AsProducer(() =>
                    {
                        Assert.True(host.TryDeferEndOfPipe(33, new(EndOfPipeWriteKind.Write32, 1, label, 7, WaitForGpu: true)));
                        Assert.True(host.TryReadDeferredLabel(0, label, 4, out _, out _));
                    });
                    StoreAt("in front of the slice");
                    cutter.Call(() => { });
                    for (var fill = 0; fill < 4; fill++) cutter.Add(AgcExports.GlobalBarrierWork.Instance);
                    StoreAt("in the slice");
                    cutter.Add(ShortSliceTests.DispatchOf(stage, module));
                    StoreAt("behind the dispatch");
                    for (var fill = 0; fill < 4; fill++) cutter.Add(AgcExports.GlobalBarrierWork.Instance);
                    cutter.Call(() => { });
                    foreach (var slice in cutter.Cut()) Assert.True(slice.Done.Wait(TimeSpan.FromSeconds(10)));
                    cutter.Run();
                    Assert.Equal(0, inline);
                    harness.Scheduler.Finish();
                }
                finally
                {
                    presenter.SetField("_commandThread", null!);
                }
            });
            Assert.True(harness.Cache.TrySynchronizeCpuRead(output, sizeof(uint)));
            Assert.Equal((expected, 9u), (harness.ReadUInt32(output), harness.ReadUInt32(held)));
        }
        finally
        {
            GuestGpuMemoryHook.Attach(previous);
        }

        harness.Shutdown();
    }

    // The card has run a held-back transfer in a recording that is still open. What the queue, or another one that has read its bytes, stores or releases behind it
    // lands with the label they follow, and a processor that has seen it must not read the bytes from before.
    [Theory]
    [InlineData("a copy", false)]
    [InlineData("a copy", true)]
    [InlineData("a large copy", false)]
    [InlineData("a large copy", true)]
    [InlineData("a fill", false)]
    [InlineData("a fill, read by a third queue", false)]
    public void WhatAHeldTransferWritesIsClosedBeforeTheNextLands(string ahead, bool label)
    {
        if (!Ready() || !OperatingSystem.IsWindows()) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        presenter.LoadRenderingCommands();
        var harness = presenter.Harness;
        harness.Cache.DefersGpuWriteProtection = true;
        var address = harness.MapBacked(0x40000, ReadWrite);
        var (source, foreign, flag) = (address + 0x18000, address + 0x30000, address + 0x34000);
        // The card owns the source of a small copy. The bytes of a large one are the processor's.
        var (copies, large) = (ahead.EndsWith("copy"), ahead == "a large copy");
        var size = large ? 0x11000u : 0x1000u;
        harness.Write(source, [8, 0, 0, 0]);
        var host = (ICommandStreamHost)presenter.Instance;
        presenter.SetField("_translation", AgcExports.CreateCommandStreamTranslation(host.Memory, host));
        var previous = GuestGpuMemoryHook.Current;
        GuestGpuMemoryHook.Attach(harness.Gpu);
        try
        {
            presenter.Run(() =>
            {
                _ = harness.Cache.ObtainBuffer(address, 0x1000, isWritten: false);
                if (!large) _ = harness.Cache.ObtainBuffer(source, 0x1000, isWritten: true);
                using var cutter = new ShortSliceTests.Cutter(presenter);
                cutter.BindToPresenter();
                // The card is not done before the test says so.
                void Done(bool done) => typeof(SubmissionScheduler).GetField("_publishingMemory", PresenterUnderTest.InstanceMembers)!.SetValue(harness.Scheduler, !done);
                void Stream(Action packets)
                {
                    cutter.AsProducer(packets);
                    cutter.Run();
                }

                try
                {
                    Stream(() => Assert.True(host.TryDeferEndOfPipe(33, new(EndOfPipeWriteKind.Write32, 1, foreign, 7, WaitForGpu: true))));
                    var sent = harness.Scheduler.CurrentTick;
                    harness.Scheduler.Flush();
                    Done(false);
                    if (!copies) _ = harness.Cache.ObtainBuffer(address, 0x1000, isWritten: true);
                    var third = ahead.EndsWith("third queue");
                    Stream(() =>
                    {
                        Assert.True(host.TryReadDeferredLabel(0, foreign, 4, out _, out _));
                        Assert.False(host.MustHoldTransfer(0, address, size));
                        if (copies) host.CopyBuffer(address, source, size, destinationIsGds: false, sourceIsGds: false);
                        else host.FillBuffer(address, 0x1000, 5, isGds: false);
                        if (!third) return;
                        Assert.True(host.TryReadDeferredLabel(1, address, 4, out _, out var read));
                        Assert.Equal(5UL, read);
                    });
                    Stream(() => Assert.True(label ? host.TryDeferEndOfPipe(0, new(EndOfPipeWriteKind.Write32, 1, flag, 6, WaitForGpu: false))
                        : host.TryDeferOrderedWrite(third ? 1 : 0, flag, BitConverter.GetBytes(6))));
                    Assert.Equal(0u, BitConverter.ToUInt32(harness.ReadBacking(flag, 4)));
                    Done(true);
                    harness.Scheduler.Wait(sent);
                    harness.Scheduler.RunCompletedOperations();
                    Assert.Equal((7u, 6u), (BitConverter.ToUInt32(harness.ReadBacking(foreign, 4)), BitConverter.ToUInt32(harness.ReadBacking(flag, 4))));
                    Assert.Equal(HostPageProtection.NoAccess, harness.Protection(address));
                    if (!copies) return;
                    harness.Cache.TrySynchronizeCpuRead(address, 4);
                    Assert.Equal([8, 0, 0, 0], harness.ReadBacking(address, 4));
                }
                finally
                {
                    Done(true);
                    presenter.SetField("_commandThread", null!);
                    harness.Scheduler.Finish();
                }
            });
        }
        finally
        {
            GuestGpuMemoryHook.Attach(previous);
        }

        harness.Shutdown();
    }

    // A label that need not wait for the card lands right behind an older one of its queue, and a held-back store with the label of another queue that it follows. Both
    // can be in front of the submission of the work before them. A processor that has seen them must not read the bytes from before that work.
    [Theory]
    [InlineData("a copy of the processor's bytes", "a label")]
    [InlineData("a copy of the card's bytes", "a label")]
    [InlineData("a program", "a label")]
    [InlineData("a program", "a held-back store")]
    public void WhatTheCardWritesIsClosedBeforeTheGuestIsTold(string work, string told)
    {
        if (!Ready() || !OperatingSystem.IsWindows()) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        presenter.LoadRenderingCommands();
        var harness = presenter.Harness;
        harness.Cache.DefersGpuWriteProtection = true;
        var address = harness.MapBacked(0x40000, ReadWrite);
        var (source, older, flag) = (address + 0x18000, address + 0x30000, address + 0x34000);
        harness.Write(source, [8, 0, 0, 0]);
        var host = (ICommandStreamHost)presenter.Instance;
        presenter.SetField("_translation", AgcExports.CreateCommandStreamTranslation(host.Memory, host));
        var previous = GuestGpuMemoryHook.Current;
        GuestGpuMemoryHook.Attach(harness.Gpu);
        try
        {
            presenter.Run(() =>
            {
                _ = harness.Cache.ObtainBuffer(address, 0x1000, isWritten: false);
                var (buffer, offset) = harness.Cache.ObtainBuffer(source, 0x1000, isWritten: false, allowStream: false);
                using var cutter = new ShortSliceTests.Cutter(presenter);
                cutter.BindToPresenter();
                // The card is not done before the test says so.
                void Done(bool done) => typeof(SubmissionScheduler).GetField("_publishingMemory", PresenterUnderTest.InstanceMembers)!.SetValue(harness.Scheduler, !done);
                void Stream(Action packets)
                {
                    cutter.AsProducer(packets);
                    cutter.Run();
                }

                try
                {
                    var queue = told == "a label" ? 0 : 33;
                    Stream(() => Assert.True(host.TryDeferEndOfPipe(queue, new(EndOfPipeWriteKind.Write32, 1, older, 7, WaitForGpu: true))));
                    var sent = harness.Scheduler.CurrentTick;
                    harness.Scheduler.Flush();
                    Done(false);
                    if (work == "a program") Write(address);
                    else
                    {
                        // A store through an address is on its way, and nobody can tell where it goes.
                        harness.StoreUnnoticed(buffer, offset + 0x100, 1);
                        if (work == "a copy of the card's bytes") Write(source);
                        Stream(() => host.CopyBuffer(address, source, 4, destinationIsGds: false, sourceIsGds: false));
                    }

                    void Write(ulong word)
                    {
                        var (target, at) = harness.Cache.ObtainBuffer(word, 0x1000, isWritten: true);
                        target.Fill(at, 4, 8);
                    }

                    Stream(() =>
                    {
                        if (told == "a label")
                        {
                            Assert.True(host.TryDeferEndOfPipe(0, new(EndOfPipeWriteKind.Write32, 1, flag, 6, WaitForGpu: false)));
                            return;
                        }

                        Assert.True(host.TryReadDeferredLabel(0, older, 4, out _, out _));
                        Assert.True(host.TryDeferOrderedWrite(0, flag, BitConverter.GetBytes(6)));
                    });
                    Assert.Equal(0u, BitConverter.ToUInt32(harness.ReadBacking(flag, 4)));
                    Done(true);
                    harness.Scheduler.Wait(sent);
                    harness.Scheduler.RunCompletedOperations();
                    Assert.Equal((7u, 6u), (BitConverter.ToUInt32(harness.ReadBacking(older, 4)), BitConverter.ToUInt32(harness.ReadBacking(flag, 4))));
                    Assert.Equal(sent + 1, harness.Scheduler.CurrentTick);
                    // As a load of the guest: only one from a closed page asks for the bytes.
                    if (harness.Protection(address) == HostPageProtection.NoAccess) harness.Cache.TrySynchronizeCpuRead(address, 4);
                    Assert.Equal([8, 0, 0, 0], harness.ReadBacking(address, 4));
                }
                finally
                {
                    Done(true);
                    presenter.SetField("_commandThread", null!);
                    harness.Scheduler.Finish();
                }
            });
        }
        finally
        {
            GuestGpuMemoryHook.Attach(previous);
        }

        harness.Shutdown();
    }
}
