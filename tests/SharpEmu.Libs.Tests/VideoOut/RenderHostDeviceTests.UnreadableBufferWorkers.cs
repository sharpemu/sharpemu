// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections;
using System.Reflection;
using SharpEmu.HLE;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Agc;
using SharpEmu.Libs.Gpu;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Kernel;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;

namespace SharpEmu.Libs.Tests.VideoOut;

public sealed unsafe partial class RenderHostDeviceTests
{
    // Guest memory that holds a recording worker after its given read of one address, until the test releases it.
    internal sealed class PausingMemory(ICpuMemory memory, ulong target, int pauseAt, string worker = "SharpEmu render worker") : ICpuMemory
    {
        internal readonly ManualResetEventSlim Paused = new(), Resume = new();
        public int RangeChecks { get; private set; }
        private int _reads;

        public bool CanRead(ulong address, ulong size)
        {
            var readable = memory.CanRead(address, size);
            if (address == target) RangeChecks++;
            if (address == target && Thread.CurrentThread.Name?.StartsWith(worker) == true &&
                Interlocked.Increment(ref _reads) == pauseAt)
            {
                Paused.Set();
                Assert.True(Resume.Wait(TimeSpan.FromSeconds(8)));
            }

            return readable;
        }

        public bool TryRead(ulong address, Span<byte> bytes) => memory.TryRead(address, bytes);

        public bool TryWrite(ulong address, ReadOnlySpan<byte> bytes) => memory.TryWrite(address, bytes);
    }

    // A recording worker records dispatches that add one to a word in a PRT page while the render thread changes the page's
    // mapping. The schedules:
    //   0: the guest's map waits for the render thread when the slice is cut; the item runs on the render thread after it.
    //  -1: the page stays unmapped; every item runs once on the render thread and the slice still completes.
    //  -2: the page is unmapped after the worker recorded the item; the segment must not join.
    //  -3: as -2, joined through the slice consumer; the item runs on the render thread.
    //  -4: as -3, but another page is unmapped; the segment joins.
    //  -5: as -4, with a call record among its reads; the item runs on the render thread.
    //   1, 2: the page is unmapped after the worker's first or second read found it mapped, and mapped again before the item;
    //      the worker leaves the item to the render thread instead of failing or binding a null buffer.
    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(-2)]
    [InlineData(-3)]
    [InlineData(-4)]
    [InlineData(-5)]
    [InlineData(1)]
    [InlineData(2)]
    public void AWorkerItemFollowsTheMappingChangesBeforeItsJoin(int schedule)
    {
        if (!Ready()) return;
        using var fatal = new FatalScope();
        using var p = new PresenterUnderTest(_vulkan!);
        p.SetField("_minStorageBufferOffsetAlignment", 256UL);
        p.LoadRenderingCommands();
        var h = p.Harness;
        var size = h.Granularity;
        Assert.True(h.Memory.TryHoldRangeAtOrAbove(0x2_0020_0000, size, size, out var address));
        var other = h.MapBacked(size, ReadWrite);
        var apertures = ((ulong Base, ulong Size)[])typeof(KernelRuntimeCompatExports)
            .GetField("_prtApertures", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        var oldAperture = apertures[2];
        apertures[2] = (address, size);
        Assert.Null(GuestGpuMemoryHook.Current);
        GuestGpuMemoryHook.Attach(h.Gpu);
        h.Cache.GpuMemory = h.Gpu;
        var gate = new PausingMemory(h.Memory, address, schedule);
        try
        {
            p.Run(() =>
            {
                void Map()
                {
                    Assert.True(h.Memory.TryMapBacked(address, size, 2 * size, ReadWrite, out _));
                    h.Gpu.Register(address, size, ReadWrite);
                }

                void Unmap()
                {
                    h.Gpu.Unregister(address, size);
                    Assert.True(h.Memory.TryUnmapBacked(address, size));
                    Assert.False(h.Memory.CanRead(address, 1));
                }

                if (schedule is < -1 or > 0)
                {
                    Map();
                    _ = h.Cache.ObtainBuffer(address, 4, isWritten: false, allowStream: false);
                }

                var stage = ShortSliceTests.MakeAtomicAddStage(p, address, out var module);
                var info = new ComputeProgram { Program = module, Input = new ComputeInputInfo
                    { Stage = stage, ThreadsX = 1, ThreadsY = 1, ThreadsZ = 1 } };
                var host = (ICommandStreamHost)p.Instance;
                var translation = AgcExports.CreateCommandStreamTranslation(host.Memory, host);
                p.SetField("_translation", translation);
                // The render host reads memory directly; the recording workers created after this read through the gate.
                _ = p.Recording;
                p.SetField("_guestMemory", gate);
                var inline = 0;
                using var cutter = new ShortSliceTests.Cutter(p, record: work =>
                {
                    if (work is AgcExports.GlobalBarrierWork) host.EmitGlobalBarrier();
                    else { inline++; translation.RunDeferred(work); }
                });
                cutter.BindToPresenter();
                try
                {
                    var deferred = typeof(AgcExports.CommandStreamTranslation).GetNestedType("ResolvedDispatchWork", BindingFlags.NonPublic)!;
                    var items = schedule == -1 ? 8 : 1;
                    if (schedule == 0) Task.Run(() => h.Worker.Relay.Post(Map)).GetAwaiter().GetResult();
                    for (var index = 0; index < 8; index++)
                    {
                        if (index >= items)
                        {
                            cutter.Add(AgcExports.GlobalBarrierWork.Instance);
                            continue;
                        }

                        var dispatch = new ResolvedDispatch { Program = info, Sequence = index + 1, GroupsX = 1, GroupsY = 1, GroupsZ = 1, HasStorageWrites = true };
                        cutter.Add((AgcExports.DeferredWork)Activator.CreateInstance(deferred, dispatch)!);
                    }

                    cutter.Call(() => { });
                    var cut = Assert.Single(cutter.Cut());
                    if (schedule > 0)
                    {
                        Assert.True(gate.Paused.Wait(TimeSpan.FromSeconds(8)), "The worker did not reach the paused read.");
                        Unmap();
                        gate.Resume.Set();
                    }

                    Assert.True(cut.Done.Wait(TimeSpan.FromSeconds(8)));
                    var slice = cut.Slice;
                    if (slice.GetType().GetField("Failure")!.GetValue(slice) is Exception failure)
                    {
                        throw new InvalidOperationException("The worker failed.", failure);
                    }

                    var segments = ((IEnumerable)slice.GetType().GetField("Segments")!.GetValue(slice)!).Cast<object>().ToArray();
                    var reasons = segments.Select(segment => (string?)segment.GetType().GetField("SerialReason")!.GetValue(segment)).ToArray();
                    if (schedule == -3) Unmap();
                    if (schedule is -5 or -4) h.Gpu.Unregister(other, size);
                    if (schedule == -5)
                    {
                        var requests = segments[0].GetType().GetField("Requests")!.GetValue(segments[0])!;
                        ((IList)requests.GetType().GetField("ItemReads")!.GetValue(requests)!).Add((new ResolveReadLog(), 0L));
                    }

                    if (schedule == -2)
                    {
                        var segment = segments[0];
                        var requests = segment.GetType().GetField("Requests")!.GetValue(segment)!;
                        var uses = (IList)requests.GetType().GetField("Buffers")!.GetValue(requests)!;
                        Assert.True(uses.Count > 0, $"The worker recorded no buffer use. Reasons: {string.Join(',', reasons)}");
                        var serial = h.Cache.RegistrationSerial;
                        Unmap();
                        // The unmap keeps the cache buffer registered, so a check of the obtained buffers alone passes.
                        Assert.Equal(serial, h.Cache.RegistrationSerial);
                        var validate = PresenterUnderTest.PresenterType.GetMethod("ValidateSegment", PresenterUnderTest.InstanceMembers)!;
                        var joined = (bool)validate.Invoke(p.Instance, [slice, segment])!;
                        // Map the range again for an orderly teardown before asserting.
                        Map();
                        Assert.False(joined, "A segment that bound a buffer whose page was unmapped since the cut must not join.");
                    }

                    if (schedule > 0) Task.Run(() => h.Worker.Relay.Post(Map)).GetAwaiter().GetResult();
                    Assert.Equal(9, cutter.Run(betweenItems: () => h.Worker.Relay.RunPendingCommands()));
                    h.Scheduler.Finish();
                    h.Scheduler.WaitForAllPriorityOperations();
                    if (schedule is < -2) Assert.Equal(schedule == -4 ? 0 : 1, inline);
                    if (schedule is 0 or -1)
                    {
                        Assert.Equal(items, inline);
                        Assert.Equal(items, reasons.Count(reason => reason == "unresident buffer"));
                    }
                }
                finally
                {
                    gate.Resume.Set();
                    if (schedule == -3 && !h.Memory.CanRead(address, 1)) Map();
                    p.SetField("_commandThread", null!);
                }
            });
            if (schedule >= 0)
            {
                Assert.True(h.Cache.TrySynchronizeCpuRead(address, 4));
                Assert.Equal(1u, BitConverter.ToUInt32(h.Read(address, 4)));
            }
        }
        finally
        {
            gate.Resume.Set();
            GuestGpuMemoryHook.Attach(null);
            apertures[2] = oldAperture;
            h.Shutdown();
        }
    }
}
