// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Agc;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.Libs.VideoOut;
using SharpEmu.ShaderCompiler;
using Silk.NET.Vulkan;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.Libs.Tests.VideoOut;

public sealed unsafe partial class RenderHostDeviceTests
{
    // A dispatch writes a record count, the next one stores through a V# with that count to memory that nothing has bound before, and a third
    // one loads it again through such a V#. All three are in one submission: a page that only its fault brings in would come too late.
    // queued: the parser has come to the store, and only a report can place it. The third one binds the word alone, which is small enough to be copied out of guest
    // memory. A worker must not get there before the store has run, so it leaves the missing buffer to the render thread.
    // remembered: the same, but the worker has made that buffer for the same binding when no store was on its way, and has not looked for it since.
    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(true, "retire")]
    [InlineData(true, "map")]
    [InlineData(true, "leave")]
    [InlineData(true, "queued")]
    [InlineData(true, "remembered")]
    public void AStoreThroughAnUncountedBufferIsThereForTheNextDispatch(bool worker, string? change)
    {
        if (!GatePrerequisites.Ready(_vulkan, shaderInt64: true)) return;
        using var presenter = new PresenterUnderTest(_vulkan);
        presenter.LoadRenderingCommands();
        presenter.SetField("_minStorageBufferOffsetAlignment", 256UL);
        var harness = presenter.Harness;
        var counts = harness.MapBacked(0x20000, ReadWrite);
        var mapping = harness.MapBacked(0x40000, ReadWrite);
        var target = mapping + 0x8010;
        if (change == "map") harness.Gpu.Unregister(mapping, 0x40000);
        var previous = GuestGpuMemoryHook.Current;
        GuestGpuMemoryHook.Attach(harness.Gpu);
        harness.Cache.GpuMemory = harness.Gpu;
        try
        {
            presenter.Run(() =>
            {
                uint[] BufferAt(ulong address, uint bytes) => [(uint)address, (uint)(address >> 32), bytes, 0];
                // s[8:11] = the target and the count that the first dispatch wrote.
                Gen5ShaderInstruction[] uncounted = [BufferLoad(0, 0), ReadFirstLane(8, 10, 4), MoveScalarRegister(12, 8, 4), MoveScalarRegister(16, 9, 5), MoveScalar(20, 11, 0)];
                (Gen5ShaderProgram Program, uint[] Words)[] passes =
                [
                    (Program(MoveVector(0, 4, 0x1000), BufferStore(8, 0), EndProgram(16)), BufferAt(counts, 4)),
                    (Program([.. uncounted, MoveVector(24, 4, 37), BufferStore(32, 8, 0x800), EndProgram(40)]), [.. BufferAt(counts, 4), (uint)target, (uint)(target >> 32)]),
                    (Program([.. uncounted, BufferLoad(24, 8, 0x800), BufferStore(32, 12), EndProgram(40)]),
                        [.. BufferAt(counts, 4), (uint)target, (uint)(target >> 32), 0, 0, 0, 0, 0, 0, .. BufferAt(counts + 0x10000, 4)]),
                ];
                if (change is "queued" or "remembered")
                    passes[2] = (Program(BufferLoad(0, 0), BufferStore(8, 4), EndProgram(16)), [.. BufferAt(target + 0x800, 4), .. BufferAt(counts + 0x10000, 4)]);
                var stages = passes.Select((pass, index) =>
                    (Stage: ShortSliceTests.MakeAtomicAddStage(presenter, 0, out var module, pass.Program, userData: pass.Words, programId: 40u + (ulong)index), Module: module)).ToArray();
                // The guest waits between them. Without that the card can run them side by side, and the second can miss the count.
                AgcExports.DeferredWork[] Dispatches() => [.. stages.Select((stage, index) =>
                    ShortSliceTests.DispatchOf(stage.Stage, stage.Module, guestSyncs: index))];
                var host = (ICommandStreamHost)presenter.Instance;
                var translation = AgcExports.CreateCommandStreamTranslation(host.Memory, host);
                presenter.SetField("_translation", translation);
                if (!worker)
                {
                    foreach (var pass in Dispatches()) translation.RunDeferred(pass);
                    Assert.True(harness.Cache.IsRegionRegistered(target, 0x1000));
                    harness.Scheduler.Finish();
                    return;
                }

                // Warm the shared bindings so the worker only falls back when the target has a hole.
                _ = harness.Cache.DeviceAddressFallbackBuffer;
                _ = harness.Cache.FaultBuffer;
                if (change == "retire")
                {
                    harness.Cache.HoldDeviceAddressWindow(target);
                    for (var tick = 0; tick < 161; tick++) harness.Cache.RunGarbageCollector();
                }
                if (change == "leave")
                {
                    harness.Cache.HoldDeviceAddressWindow(target);
                    for (var frame = 0; frame < UnreadPageRule.WrittenStreak + UnreadPageRule.WatchFrames; frame++)
                    {
                        harness.Store.MarkCpuWrite(target, 4);
                        harness.Cache.PrepareBda([new GuestSpan(mapping, 0x40000)]);
                        harness.Cache.RunGarbageCollector();
                    }
                    Assert.True(harness.Cache.HasLeftPages);
                }
                _ = harness.Cache.ObtainBuffer(counts, 0x20000, isWritten: false, allowStream: false);
                if (change == "queued") translation.PendingWrites!.Mark(0, 0, 1, PendingWriteKind.Unreported);

                // The worker makes the buffer that the store needs.
                var inline = new List<AgcExports.DeferredWork>();
                using var cutter = new ShortSliceTests.Cutter(presenter, record: item =>
                {
                    if (item is AgcExports.GlobalBarrierWork) host.EmitGlobalBarrier();
                    else { inline.Add(item); translation.RunDeferred(item); }
                });
                cutter.BindToPresenter();
                try
                {
                    if (change == "remembered")
                    {
                        // Each worker remembers for itself.
                        presenter.InvokeMethod("StopRenderWorkers");
                        presenter.SetField("_workers", Activator.CreateInstance(
                            typeof(VulkanVideoPresenter).GetNestedType("RenderWorkerPool", System.Reflection.BindingFlags.NonPublic)!, presenter.Instance, 1)!);
                        cutter.Call(() => { });
                        cutter.Add(Dispatches()[2]);
                        for (var index = 0; index < 7; index++) cutter.Add(AgcExports.GlobalBarrierWork.Instance);
                        cutter.Call(() => { });
                        Assert.True(Assert.Single(cutter.Cut()).Done.Wait(TimeSpan.FromSeconds(10)));
                        translation.PendingWrites!.Mark(0, 0, 1, PendingWriteKind.Unreported);
                    }

                    for (var round = 0; round < 2; round++)
                    {
                        var work = Dispatches();
                        cutter.Call(() => { });
                        foreach (var pass in work) cutter.Add(pass);
                        for (var index = 0; index < 6; index++) cutter.Add(AgcExports.GlobalBarrierWork.Instance);
                        cutter.Call(() => { });
                        var cuts = cutter.Cut();
                        Assert.Equal(change == "remembered" ? 2 : 1, cuts.Count);
                        Assert.True(cuts[^1].Done.Wait(TimeSpan.FromSeconds(10)));
                        if (change == "retire")
                        {
                            harness.Cache.SetCollectionThresholds(1, 1);
                            harness.Cache.RunGarbageCollector();
                            Assert.False(harness.Cache.IsRegionRegistered(target, 4));
                        }
                        if (change == "map")
                        {
                            harness.Gpu.Register(mapping, 0x40000, ReadWrite);
                            Assert.False(harness.Cache.IsRegionRegistered(target, 4));
                        }
                        cutter.Run();
                        Assert.Equal(change is "queued" or "remembered" ? 2 : 0, inline.Count);
                        if (change is not null) break;
                    }

                    harness.Scheduler.Finish();
                }
                finally { presenter.SetField("_commandThread", null!); }
            });
            Assert.True(harness.Cache.TrySynchronizeCpuRead(counts + 0x10000, 4));
            Assert.Equal(37u, BitConverter.ToUInt32(harness.Read(counts + 0x10000, 4)));
            Assert.True(harness.Cache.IsRegionRegistered(target + 0x800, 4));
        }
        finally
        {
            GuestGpuMemoryHook.Attach(previous);
            harness.Shutdown();
        }
    }

    // Stores 37 to records of a V# that starts at s[0:1], with a stride of 64. Its record count is a constant of the program, or the word at s[0:1] + 88, which
    // the program loads through the V# in s[2:5].
    private static Gen5ShaderProgram StoreToRecords(string kind, uint count, params uint[] records) => Program([
        .. kind == "binding" ? (Gen5ShaderInstruction[])[MoveScalar(0, 10, count)] : [BufferLoad(0, 2, 88), ReadFirstLane(8, 10, 4)],
        MoveScalarRegister(12, 8, 0), Sop2(16, "SOrB32", 9, Gen5Operand.Scalar(1), Operand(0x400000)), MoveScalar(24, 11, 0x16204), MoveVector(32, 4, 37),
        .. records.SelectMany(static (record, index) => (Gen5ShaderInstruction[])[
            MoveVector(40 + (uint)index * 16, 0, record), BufferAccess(48 + (uint)index * 16, "BufferStoreDword", 8, offset: 16, indexEnabled: true)]),
        EndProgram(200)]);

    // A dispatch writes a record count, the next one stores to the records, and a label behind that tells the guest. The processor finds the stores at the label,
    // whether the host knew the count or only the running program did. In a segment of a worker they run behind the command buffer that the join ends, and the
    // next segment can bring more of them. A clock that stands in the segment lands with the segment's own submission, if nothing else is to come.
    [Theory]
    [InlineData("binding", false, false)]
    [InlineData("binding", true, true)]
    [InlineData("count from a lane", false, false)]
    [InlineData("count from a lane", true, false)]
    [InlineData("count from a lane", true, true)]
    public void AtTheLabelTheProcessorFindsTheStores(string kind, bool segments, bool clocks)
    {
        if (!GatePrerequisites.Ready(_vulkan, shaderInt64: true)) return;
        using var clock = clocks ? CreateClock(_vulkan!) : null;
        if (clocks && clock is null) return;
        using var presenter = new PresenterUnderTest(_vulkan);
        presenter.LoadRenderingCommands();
        presenter.SetField("_minStorageBufferOffsetAlignment", 256UL);
        var harness = presenter.Harness;
        const uint count = 1024;
        ulong[] starts = [harness.MapBacked(0x40000, ReadWrite), harness.MapBacked(0x40000, ReadWrite)];
        var labels = harness.MapBacked(0x10000, ReadWrite);
        var previous = GuestGpuMemoryHook.Current;
        GuestGpuMemoryHook.Attach(harness.Gpu);
        harness.Cache.GpuMemory = harness.Gpu;
        var found = new List<uint>();
        void AtTheLabel()
        {
            var stored = starts[found.Count / 2] + count * 64 + 16;
            foreach (var address in new[] { stored - 64, stored })
            {
                Assert.True(harness.Cache.TrySynchronizeCpuRead(address, sizeof(uint)));
                found.Add(harness.ReadUInt32(address));
            }
        }

        try
        {
            presenter.Run(() =>
            {
                if (clocks)
                {
                    presenter.SetField("_endOfPipeClock", clock!);
                    presenter.SetField("_endOfPipe", new EndOfPipe(new ShortSliceTests.InterruptProbe((_, _) => AtTheLabel()), (IFlipSubmitter)presenter.Instance));
                }

                // The last record, and one behind it.
                var program = StoreToRecords(kind, count, count - 1, count);
                var stages = starts.SelectMany((start, index) => new[]
                {
                    (Stage: ShortSliceTests.MakeAtomicAddStage(presenter, 0, out var countModule, Program(MoveVector(0, 4, count), BufferStore(8, 0), EndProgram(16)),
                        userData: [(uint)start + 88, (uint)(start >> 32), sizeof(uint), 0], programId: 40 + 2 * (ulong)index), Module: countModule),
                    (Stage: ShortSliceTests.MakeAtomicAddStage(presenter, 0, out var storeModule, program,
                        userData: [(uint)start, (uint)(start >> 32), (uint)start, (uint)(start >> 32), 0x100, 0], programId: 41 + 2 * (ulong)index), Module: storeModule),
                }).ToArray();
                Assert.Equal(kind != "binding", stages[1].Stage.Program!.WritesDeviceAddresses);
                var host = (ICommandStreamHost)presenter.Instance;
                var translation = AgcExports.CreateCommandStreamTranslation(host.Memory, host);
                presenter.SetField("_translation", translation);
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
                if (segments)
                {
                    // What a worker cannot make. It copies words that were never uploaded from guest memory, and nothing tells it here that the first dispatch
                    // writes the count.
                    _ = harness.Cache.DeviceAddressFallbackBuffer;
                    _ = harness.Cache.FaultBuffer;
                    foreach (var start in starts)
                    {
                        harness.Cache.HoldDeviceAddressWindow(start);
                        _ = harness.Cache.ObtainBuffer(start, 0x100, isWritten: false, allowStream: false);
                    }

                    cutter.BindToPresenter();
                }

                try
                {
                    for (var index = 0; index < starts.Length; index++)
                    {
                        AgcExports.DeferredWork[] work = [.. new[] { 0, 1 }.Select(pass =>
                            ShortSliceTests.DispatchOf(stages[2 * index + pass].Stage, stages[2 * index + pass].Module, guestSyncs: 2 * index + pass))];
                        if (segments)
                        {
                            cutter.Call(() => { });
                            foreach (var item in work) cutter.Add(item);
                            var label = new EndOfPipeWrite(EndOfPipeWriteKind.InterruptWriteBack64, 1, labels + (ulong)index * 8, EndOfPipe.ReadReferenceClock(), IsClock: true);
                            if (clocks) cutter.AsProducer(() => Assert.True(host.TryDeferEndOfPipe(0, label)));
                            for (var fill = 0; fill < 6; fill++) cutter.Add(AgcExports.GlobalBarrierWork.Instance);
                            cutter.Call(() => { });
                            Assert.True(Assert.Single(cutter.Cut()).Done.Wait(TimeSpan.FromSeconds(10)));
                            cutter.Run();
                        }
                        else
                        {
                            foreach (var item in work) translation.RunDeferred(item);
                        }

                        if (!clocks) harness.Scheduler.QueueMemoryPublication(AtTheLabel);
                    }

                    Assert.Equal(0, inline);
                    host.Flush();
                    harness.Scheduler.Finish();
                }
                finally
                {
                    if (segments) presenter.SetField("_commandThread", null!);
                }
            });
            Assert.Equal([37u, 0u, 37u, 0u], found);
        }
        finally
        {
            GuestGpuMemoryHook.Attach(previous);
            harness.Shutdown();
        }

        _vulkan.AssertNoValidationMessages();
    }

    // The guest has given the memory of an image that the GPU wrote to a buffer. What the image held never comes over what a dispatch stores there, whether the
    // host knows the record count or only the running program does.
    [Theory]
    [InlineData("binding")]
    [InlineData("count from a lane")]
    public void AnOldImageInTheMemoryOfABufferStaysBehindTheStores(string kind)
    {
        if (!GatePrerequisites.Ready(_vulkan, shaderInt64: true)) return;
        using var presenter = new PresenterUnderTest(_vulkan);
        presenter.LoadRenderingCommands();
        presenter.SetField("_minStorageBufferOffsetAlignment", 256UL);
        var harness = presenter.Harness;
        var start = harness.MapBacked(0x40000, ReadWrite);
        var sums = harness.MapBacked(0x10000, ReadWrite);
        // Inside the held memory from its first to its last byte, and in part under the binding.
        var image = start + 0x8000;
        const uint record = 0x8400 / 64;
        harness.Write(start + 88, BitConverter.GetBytes(record + 1));
        var previous = GuestGpuMemoryHook.Current;
        GuestGpuMemoryHook.Attach(harness.Gpu);
        harness.Cache.GpuMemory = harness.Gpu;
        try
        {
            presenter.Run(() =>
            {
                var request = LinearRequest(image, 0x4000, Format.R8G8B8A8Unorm, GuestPixelFormat.Bits8_8_8_8UNorm, GuestImageType.Color2D, new Extent3D(64, 64, 1), 1, 4, 1);
                var identifier = harness.Images.FindImage(ref request, exactFormat: false);
                harness.Images.AcquireTextureView(identifier, request);
                FillImage(harness, harness.Images.GetImage(identifier), 1f / 3);
                harness.Images.MarkGpuWritten(identifier);

                var stores = ShortSliceTests.MakeAtomicAddStage(presenter, 0, out var storeModule, StoreToRecords(kind, record + 1, record),
                    userData: [(uint)start, (uint)(start >> 32), (uint)start, (uint)(start >> 32), 0x100, 0], programId: 41);
                Assert.Equal(kind != "binding", stores.Program!.WritesDeviceAddresses);
                // Reads what the store left, by a binding that covers the image in part.
                var stored = start + record * 64 + 16;
                var sum = ShortSliceTests.MakeAtomicAddStage(presenter, 0, out var sumModule, Program(BufferLoad(0, 0), BufferAtomicAdd(8, 4), EndProgram(16)),
                    userData: [(uint)stored, (uint)(stored >> 32), sizeof(uint), 0, (uint)sums, (uint)(sums >> 32), sizeof(uint), 0], programId: 42);
                var host = (ICommandStreamHost)presenter.Instance;
                var translation = AgcExports.CreateCommandStreamTranslation(host.Memory, host);
                presenter.SetField("_translation", translation);
                translation.RunDeferred(ShortSliceTests.DispatchOf(stores, storeModule));
                translation.RunDeferred(ShortSliceTests.DispatchOf(sum, sumModule, guestSyncs: 1));
                host.Flush();
                harness.Scheduler.Finish();
            });
            Assert.True(harness.Cache.TrySynchronizeCpuRead(sums, sizeof(uint)));
            Assert.Equal(37u, harness.ReadUInt32(sums));
        }
        finally
        {
            GuestGpuMemoryHook.Attach(previous);
            harness.Shutdown();
        }

        _vulkan.AssertNoValidationMessages();
    }

    // A program loads a record through a descriptor whose count only it knows, and stores nothing through it. An image that the GPU wrote lies whole in the held
    // memory behind the records. Nothing says that the program reads it, so it stays the GPU's, as under a binding that covers more than the image.
    [Fact]
    public void ALoadLeavesAnImageBehindItsBufferWithTheGpu()
    {
        if (!GatePrerequisites.Ready(_vulkan, shaderInt64: true)) return;
        using var presenter = new PresenterUnderTest(_vulkan);
        presenter.LoadRenderingCommands();
        presenter.SetField("_minStorageBufferOffsetAlignment", 256UL);
        var harness = presenter.Harness;
        var start = harness.MapBacked(0x40000, ReadWrite);
        harness.Write(start + 88, BitConverter.GetBytes(4));
        harness.Write(start + 3 * 64 + 16, BitConverter.GetBytes(37));
        var previous = GuestGpuMemoryHook.Current;
        GuestGpuMemoryHook.Attach(harness.Gpu);
        harness.Cache.GpuMemory = harness.Gpu;
        try
        {
            presenter.Run(() =>
            {
                var identifier = MakeImage(harness, start + 0x8000, Format.R8G8B8A8Unorm, GuestPixelFormat.Bits8_8_8_8UNorm);
                FillImage(harness, harness.Images.GetImage(identifier), 1f / 3);
                harness.Images.MarkGpuWritten(identifier);
                var load = Program(BufferLoad(0, 2, 88), ReadFirstLane(8, 10, 4), MoveScalarRegister(12, 8, 0), Sop2(16, "SOrB32", 9, Gen5Operand.Scalar(1), Operand(0x400000)),
                    MoveScalar(24, 11, 0x16204), MoveVector(32, 0, 3), BufferAccess(40, "BufferLoadDword", 8, offset: 16, indexEnabled: true), BufferStore(48, 2), EndProgram(56));
                var stage = ShortSliceTests.MakeAtomicAddStage(presenter, 0, out var module, load,
                    userData: [(uint)start, (uint)(start >> 32), (uint)start, (uint)(start >> 32), 0x100, 0], programId: 41);
                Assert.Equal((1, false), (stage.Program!.UncountedBuffers.Length, stage.Program.WritesDeviceAddresses));
                var host = (ICommandStreamHost)presenter.Instance;
                var translation = AgcExports.CreateCommandStreamTranslation(host.Memory, host);
                presenter.SetField("_translation", translation);
                translation.RunDeferred(ShortSliceTests.DispatchOf(stage, module));
                Assert.True(harness.Images.GetImage(identifier).IsGpuModified);
                host.Flush();
                harness.Scheduler.Finish();
            });
            Assert.True(harness.Cache.TrySynchronizeCpuRead(start, sizeof(uint)));
            Assert.Equal(37u, harness.ReadUInt32(start));
        }
        finally
        {
            GuestGpuMemoryHook.Attach(previous);
            harness.Shutdown();
        }

        _vulkan.AssertNoValidationMessages();
    }

    // The guest has written a word since the last upload of its page. A program stores there through a descriptor that it loads itself, and the next one reads the
    // word by a binding. A recording thread copies such small reads out of guest memory, but not while the first program is still on its way.
    [Fact]
    public void AReadBehindAStoreThatNobodyCanPlaceYetTakesTheBuffer()
    {
        if (!GatePrerequisites.Ready(_vulkan, shaderInt64: true)) return;
        using var presenter = new PresenterUnderTest(_vulkan);
        presenter.LoadRenderingCommands();
        presenter.SetField("_minStorageBufferOffsetAlignment", 256UL);
        var harness = presenter.Harness;
        var (memory, sums) = (harness.MapBacked(0x10000, ReadWrite), harness.MapBacked(0x10000, ReadWrite));
        var word = memory + 0x4100;
        // The address and the value.
        harness.Write(memory, [.. BitConverter.GetBytes(word), 7, 0, 0, 0]);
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
                // What a worker cannot make.
                _ = harness.Cache.DeviceAddressFallbackBuffer;
                _ = harness.Cache.FaultBuffer;
                foreach (var range in new[] { memory, sums }) _ = harness.Cache.ObtainBuffer(range, 0x10000, isWritten: false, allowStream: false);
                // Programs store around there.
                harness.Cache.NoteDeviceAddressWrites(memory + 0x8000, 0x1000);
            });
            Assert.True(harness.Store.MarkCpuStore(word, sizeof(uint)));
            harness.Write(word, BitConverter.GetBytes(5));
            presenter.Run(() =>
            {
                harness.Cache.RefreshSnapshot();
                var store = ShortSliceTests.MakeAtomicAddStage(presenter, 0, out var storeModule, Program(BufferLoad(0, 0, 0, 3), ReadFirstLane(8, 8, 4), ReadFirstLane(12, 9, 5),
                    MoveScalar(16, 10, sizeof(uint)), MoveScalar(20, 11, 0), BufferAccess(24, "BufferStoreDword", 8, vectorData: 6), EndProgram(32)),
                    userData: [(uint)memory, (uint)(memory >> 32), 12, 0], programId: 43);
                Assert.True(store.Program!.WritesDeviceAddresses);
                var read = MakeAddWordStage(presenter, word, sizeof(uint), sums, 44, out var readModule);
                // As the parser announces the first one.
                translation.PendingWrites!.Mark(0, 1, 1000, PendingWriteKind.Unreported);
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
                    cutter.Call(() => { });
                    for (var index = 0; index < 4; index++) cutter.Add(AgcExports.GlobalBarrierWork.Instance);
                    cutter.Add(ShortSliceTests.DispatchOf(store, storeModule));
                    cutter.Add(AgcExports.GlobalBarrierWork.Instance);
                    cutter.Add(ShortSliceTests.DispatchOf(read, readModule, guestSyncs: 1));
                    for (var index = 0; index < 4; index++) cutter.Add(AgcExports.GlobalBarrierWork.Instance);
                    cutter.Call(() => { });
                    Assert.All(cutter.Cut(), static slice => Assert.True(slice.Done.Wait(TimeSpan.FromSeconds(10))));
                    cutter.Run();
                    Assert.Equal(0, inline);
                    harness.Scheduler.Finish();
                }
                finally { presenter.SetField("_commandThread", null!); }
            });
            Assert.True(harness.Cache.TrySynchronizeCpuRead(sums, sizeof(uint)));
            Assert.Equal(7u, harness.ReadUInt32(sums));
        }
        finally { GuestGpuMemoryHook.Attach(previous); }

        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }

    // A program has stored into the second page through an address. A store of the stream covers the end of the first page and the start of that one, the next
    // store covers the first of these words again. The card has both in their order from the segment, so behind it only guest memory takes them.
    [Fact]
    public void StoresOverAPageThatAProgramStoredIntoKeepTheirOrder()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan);
        var harness = presenter.Harness;
        var memory = harness.MapBacked(0x10000, ReadWrite);
        var second = memory + 0x5000;
        var host = (ICommandStreamHost)presenter.Instance;
        presenter.SetField("_translation", AgcExports.CreateCommandStreamTranslation(host.Memory, host));
        var previous = GuestGpuMemoryHook.Current;
        GuestGpuMemoryHook.Attach(harness.Gpu);
        harness.Cache.GpuMemory = harness.Gpu;
        try
        {
            var buffer = presenter.Run(() =>
            {
                var made = harness.Cache.ObtainBuffer(memory, 0x10000, isWritten: false, allowStream: false).Buffer;
                harness.Cache.NoteDeviceAddressWrites(second, 0x1000);
                harness.Cache.RefreshSnapshot();
                using var cutter = new ShortSliceTests.Cutter(presenter, record: _ => host.EmitGlobalBarrier());
                cutter.BindToPresenter();
                try
                {
                    cutter.Call(() => { });
                    for (var index = 0; index < 8; index++) cutter.Add(AgcExports.GlobalBarrierWork.Instance);
                    cutter.Write(second - 4, [1, 0, 0, 0, 2, 0, 0, 0]);
                    cutter.Add(AgcExports.GlobalBarrierWork.Instance);
                    cutter.Write(second - 4, [3, 0, 0, 0]);
                    for (var index = 0; index < 8; index++) cutter.Add(AgcExports.GlobalBarrierWork.Instance);
                    cutter.Call(() => { });
                    Assert.True(Assert.Single(cutter.Cut()).Done.Wait(TimeSpan.FromSeconds(10)));
                    cutter.Run();
                }
                finally { presenter.SetField("_commandThread", null!); }

                return made;
            });
            Assert.Equal([3, 0, 0, 0, 2, 0, 0, 0], harness.ReadBack(buffer, buffer.Offset(second - 4), 8));
            Assert.True(harness.Cache.TrySynchronizeCpuRead(second - 4, 8));
            Assert.Equal([3, 0, 0, 0, 2, 0, 0, 0], harness.Read(second - 4, 8));
        }
        finally { GuestGpuMemoryHook.Attach(previous); }

        harness.Shutdown();
        _vulkan!.AssertNoValidationMessages();
    }
}
