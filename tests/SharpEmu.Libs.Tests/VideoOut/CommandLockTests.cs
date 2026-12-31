// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using SharpEmu.HLE;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Agc;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Vulkan;
using SharpEmu.Libs.VideoOut;
using Xunit;

namespace SharpEmu.Libs.Tests.VideoOut;

[Collection(SchedulingStateCollection.Name)]
public sealed class CommandLockTests(HeadlessVulkanFixture fixture) : IClassFixture<HeadlessVulkanFixture>
{
    private sealed record NumberedDraw(int Number) : AgcExports.DeferredWork;

    [Fact]
    public async Task MixedPostsWakeTheIdleConsumerAndCompleteInSequence()
    {
        var presenter = RuntimeHelpers.GetUninitializedObject(PresenterUnderTest.PresenterType);
        PresenterUnderTest.PresenterType.GetField("_bufferCache", PresenterUnderTest.InstanceMembers)!.SetValue(
            presenter, RuntimeHelpers.GetUninitializedObject(typeof(GuestBufferCache)));
        var type = typeof(VulkanVideoPresenter).GetNestedType("CommandThread", BindingFlags.NonPublic)!;
        var seen = new List<int>();
        var thread = Activator.CreateInstance(type, [presenter, null, null,
            (Action<AgcExports.DeferredWork>)(draw => seen.Add(((NumberedDraw)draw).Number)), null])!;
        var sink = (AgcExports.IDeferredWorkSink)thread;
        var post = type.GetMethod("Post")!.CreateDelegate<Action<Action, string>>(thread);
        var sync = type.GetMethod("Run", [typeof(Action), typeof(string)])!.CreateDelegate<Action<Action, string>>(thread);
        var run = type.GetMethod("RunBatch")!.CreateDelegate<Func<long, int, Action, int>>(thread);
        var gate = typeof(VulkanVideoPresenter).GetField("_gate", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        using var idle = new ManualResetEventSlim();
        const int total = 16384;
        var producer = Task.Run(() => PresenterUnderTest.AsCommandProducer(thread, () =>
        {
            Assert.True(idle.Wait(TimeSpan.FromSeconds(5)));
            for (int i = 1; i <= total; i++)
            {
                int number = i;
                if (i % 17 == 0) post(() => seen.Add(number), "test");
                else Assert.Equal((long)i, sink.EnqueueDeferred(new NumberedDraw(i), true));
            }
            sink.WaitPending(total);
            sync(() => seen.Add(total + 1), "test");
        }));
        lock (gate)
        {
            type.GetProperty("ConsumerIdle")!.SetValue(thread, true);
            idle.Set();
            Assert.True(Monitor.Wait(gate, TimeSpan.FromSeconds(5)));
            type.GetProperty("ConsumerIdle")!.SetValue(thread, false);
        }
        const BindingFlags statics = BindingFlags.Static | BindingFlags.NonPublic;
        int depth = (int)type.GetField("MaxOutstanding", statics)!.GetValue(null)!;
        if (depth < total)
        {
            var waiting = type.GetField("_waitingForSpace", PresenterUnderTest.InstanceMembers)!;
            Assert.True(SpinWait.SpinUntil(() => (bool)waiting.GetValue(thread)!, TimeSpan.FromSeconds(5)));
            int resume = (int)type.GetField("ResumeBelow", statics)!.GetValue(null)!;
            Assert.Equal(depth - resume, run(long.MaxValue, depth - resume, static () => { }));
            Assert.Equal(depth + 1L, sink.NextSequence);
        }
        var deadline = Stopwatch.StartNew();
        while (!producer.IsCompleted && deadline.Elapsed < TimeSpan.FromSeconds(10))
        {
            if (run(long.MaxValue, 53, static () => { }) == 0) Thread.Yield();
        }
        await producer.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(Enumerable.Range(1, total + 1), seen);
        Assert.Equal(total + 2L, sink.NextSequence);
    }

    // A record marks its writes under the sequence it reads before it is enqueued, behind the lazily posted context.
    [Fact]
    public async Task ARecordBehindAPendingSubmissionContextGetsTheSequenceItRead()
    {
        var presenter = RuntimeHelpers.GetUninitializedObject(PresenterUnderTest.PresenterType);
        PresenterUnderTest.PresenterType.GetField("_bufferCache", PresenterUnderTest.InstanceMembers)!.SetValue(
            presenter, RuntimeHelpers.GetUninitializedObject(typeof(GuestBufferCache)));
        var type = typeof(VulkanVideoPresenter).GetNestedType("CommandThread", BindingFlags.NonPublic)!;
        var thread = Activator.CreateInstance(type, [presenter, null, null, (Action<AgcExports.DeferredWork>)(_ => { }), null])!;
        var sink = (AgcExports.IDeferredWorkSink)thread;
        var context = type.GetMethod("PostSubmissionContext")!.CreateDelegate<Action<Action, string>>(thread);
        await Task.Run(() => PresenterUnderTest.AsCommandProducer(thread, () =>
        {
            Assert.Equal(1L, sink.NextSequence);
            context(static () => { }, "test");
            context(static () => { }, "test");
            var read = sink.NextSequence;
            Assert.Equal(2L, read);
            Assert.Equal(read, sink.EnqueueDeferred(new NumberedDraw(1), true));
            Assert.Equal(read + 1, sink.NextSequence);
        }));
    }

    [Fact]
    public async Task ForeignPostsCannotPublishOrRegisterPendingMemory()
    {
        var presenter = RuntimeHelpers.GetUninitializedObject(PresenterUnderTest.PresenterType);
        PresenterUnderTest.PresenterType.GetField("_bufferCache", PresenterUnderTest.InstanceMembers)!.SetValue(
            presenter, RuntimeHelpers.GetUninitializedObject(typeof(GuestBufferCache)));
        var queue = new CommandStreamQueue((ICommandStreamHost)presenter);
        var type = typeof(VulkanVideoPresenter).GetNestedType("CommandThread", BindingFlags.NonPublic)!;
        var thread = Activator.CreateInstance(type, [presenter, queue, null,
            (Action<AgcExports.DeferredWork>)(_ => { }), (Func<SliceResult>)queue.ProcessOne])!;
        var sink = (AgcExports.IDeferredWorkSink)thread;
        var post = type.GetMethod("Post")!.CreateDelegate<Action<Action, string>>(thread);
        var write = type.GetMethod("PostOwnedWrite")!.CreateDelegate<Action<ulong, byte[], bool>>(thread);
        var range = type.GetMethod("PostRange")!;
        var rangeKind = Enum.ToObject(range.GetParameters()[3].ParameterType, 0);
        var run = type.GetMethod("RunBatch")!.CreateDelegate<Func<long, int, Action, int>>(thread);
        var stop = type.GetMethod("Stop")!.CreateDelegate<Action<Action>>(thread);
        var seen = new List<int>();
        var timeout = TimeSpan.FromSeconds(10);
        void OwnerPost(int id) =>
            Assert.True(queue.TryEnqueueControlBarrier(() => post(() => seen.Add(id), "owner"), () => { }));

        type.GetMethod("Start")!.Invoke(thread, null);
        try
        {
            OwnerPost(1);
            Assert.True(SpinWait.SpinUntil(() => sink.NextSequence == 2, timeout));
            const int callers = 8;
            using var start = new Barrier(callers);
            var writers = Enumerable.Range(0, callers).Select(_ => Task.Factory.StartNew(() =>
            {
                Assert.True(start.SignalAndWait(timeout));
                for (int i = 0; i < 256; i++)
                    Assert.Throws<InvalidOperationException>(() => post(() => seen.Add(-1), "foreign"));
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();
            await Task.WhenAll(writers).WaitAsync(timeout);
            Assert.Throws<InvalidOperationException>(() => sink.EnqueueDeferred(AgcExports.GlobalBarrierWork.Instance, false));
            Assert.Throws<InvalidOperationException>(() => write(0x1000, [42], false));
            var error = Assert.Throws<TargetInvocationException>(() => range.Invoke(thread, [(Action)(() => { }), 0x1000UL, 4UL, rangeKind, null]));
            Assert.IsType<InvalidOperationException>(error.InnerException);
            Assert.False((bool)type.GetMethod("HasPendingStores")!.Invoke(thread, [0x1000UL, 4UL])!);
            Assert.False((bool)type.GetMethod("HasPendingRange")!.Invoke(thread, [0x1000UL, 4UL])!);
            Assert.Equal(2L, sink.NextSequence);
            OwnerPost(2);
            Assert.True(SpinWait.SpinUntil(() => sink.NextSequence == 3, timeout));
        }
        finally
        {
            stop(() => run(long.MaxValue, int.MaxValue, static () => { }));
        }
        Assert.Equal(new[] { 1, 2 }, seen);
    }

    [Fact]
    public void OverflowDrainsInStreamOrder()
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan) || !OperatingSystem.IsWindows()) return;
        using var presenter = new PresenterUnderTest(fixture.Vulkan);
        var thread = CommandStreamStoreIndexTests.NewThread(presenter);
        var type = thread.GetType();
        var post = type.GetMethod("EnqueueDeferred")!;
        var drain = type.GetMethod("RefillDraining", PresenterUnderTest.InstanceMembers)!;
        var batch = type.GetField("_draining", PresenterUnderTest.InstanceMembers)!;
        var seen = new List<long>();
        PresenterUnderTest.AsCommandProducer(thread, () =>
        {
            for (var i = 0; i < 620; i++)
            {
                if (i is 267 or 358)
                    type.GetMethod("Post")!.Invoke(thread, [(Action)(() => { }), "test"]);
                else
                    Assert.Equal(i + 1L, post.Invoke(thread, [AgcExports.GlobalBarrierWork.Instance, false]));
                if (i is 340 or 355) Drain();
            }
        });
        Drain();
        Assert.Equal(Enumerable.Range(1, 620).Select(i => (long)i), seen);

        void Drain()
        {
            while ((bool)drain.Invoke(thread, null)!)
                foreach (var item in (IEnumerable)batch.GetValue(thread)!)
                    seen.Add((long)item.GetType().GetField("Sequence")!.GetValue(item)!);
        }
    }

    [Theory]
    [InlineData(0x1004, 4, 0x1000, 4, true)]
    [InlineData(0x2002, 4, 0x1000, 4, false)]
    [InlineData(0x1FFE, 8, 0x3000, 2, false)]
    public void DisjointStoreProofIncludesPhysicalAliases(int address, int length, int store, int bytes, bool disjoint) =>
        Assert.Equal(disjoint, CommandStoreLanding.DisjointOffsets((ulong)address, length, (ulong)store, bytes));

    [Fact]
    public async Task AnUnrelatedOverlayReadsWhileTheGuestStoreIsReserved()
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan) || !OperatingSystem.IsWindows()) return;
        using var presenter = new PresenterUnderTest(fixture.Vulkan);
        var h = presenter.Harness;
        var address = h.MapBacked(0x10000, GuestPageProtection.Read | GuestPageProtection.Write);
        var thread = CommandStreamStoreIndexTests.NewThread(presenter);
        var type = thread.GetType();
        var post = type.GetMethod("PostOwnedWrite")!;
        PresenterUnderTest.AsCommandProducer(thread, () =>
        {
            post.Invoke(thread, [address, new byte[] { 11 }, false]);
            post.Invoke(thread, [address + 16, new byte[] { 22 }, false]);
        });
        var store = CommandStreamStoreIndexTests.Stores(thread)[0];
        using var reserved = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var previous = GuestGpuMemoryHook.Current;
        GuestGpuMemoryHook.Attach(h.Gpu);
        h.Gpu.BeforeManagedWriteReservationForTest = _ => { reserved.Set(); release.Wait(TimeSpan.FromSeconds(10)); };
        Task? landing = null;
        try
        {
            landing = Task.Run(() => h.Worker.Run(() => type.GetMethod("ApplyWrite", PresenterUnderTest.InstanceMembers)!.Invoke(thread, [store])));
            Assert.True(reserved.Wait(TimeSpan.FromSeconds(5)));
            var disjoint = Task.Run(() => Read(address + 16));
            Assert.Equal(22, await disjoint.WaitAsync(TimeSpan.FromSeconds(3)));
            using var reading = new ManualResetEventSlim();
            var same = Task.Run(() => { reading.Set(); return Read(address); });
            Assert.True(reading.Wait(TimeSpan.FromSeconds(3)));
            await Task.Delay(30);
            Assert.False(same.IsCompleted);
            release.Set();
            await landing;
            Assert.Equal(22, await disjoint);
            Assert.Equal(11, await same);
        }
        finally
        {
            release.Set();
            if (landing is not null) await landing;
            h.Gpu.BeforeManagedWriteReservationForTest = null;
            GuestGpuMemoryHook.Attach(previous);
        }
        byte Read(ulong target) => ((byte[])type.GetMethod("ReadOverlayForTest", PresenterUnderTest.InstanceMembers)!.Invoke(thread, [target, 1])!)[0];
    }
}
