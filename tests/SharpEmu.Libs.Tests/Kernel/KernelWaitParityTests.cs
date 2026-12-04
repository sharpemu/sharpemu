// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections;
using System.Diagnostics;
using System.Reflection;
using SharpEmu.Core.Cpu.Native;
using SharpEmu.GnmMode.Libraries.Gnm;
using SharpEmu.HLE;
using SharpEmu.Libs.Tests.Cpu;
using Xunit;
using Equeue = SharpEmu.Libs.Kernel.KernelEventQueueCompatExports;
using PthreadApi = SharpEmu.Libs.Kernel.KernelPthreadCompatExports;
using Runtime = SharpEmu.Libs.Kernel.KernelRuntimeCompatExports;

namespace SharpEmu.Libs.Tests.Kernel;

[Collection(GuestClockHoldCollection.Name)]
public sealed class KernelWaitParityTests
{
    private const ulong Base = 0x6_5100_0000;
    private const BindingFlags PrivateInstance = BindingFlags.NonPublic | BindingFlags.Instance;

    [NativeX64Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ContendedPublicationPreservesRecipientOrder(bool display)
    {
        // A host can also poll after 100 ms. Only a trial which keeps the cooperative reservation
        // inside that first park distinguishes the publisher's notification from the independent poll.
        for (var attempt = 0; attempt < 10; attempt++)
            if (CompareBeforeFirstHostPoll(display)) return;
        Assert.Fail("Could not complete a publication before the first host poll.");
    }

    private static bool CompareBeforeFirstHostPoll(bool display)
    {
        var ctx = new CpuContext(new FakeCpuMemory(Base, 4096), Generation.Gen5);
        var handle = CreateQueue(ctx);
        var host = new CpuContext(ctx.Memory, Generation.Gen5);
        SetWait(host, handle, Base + 0x180, Base + 0x200, 2_000_000);
        SetWait(ctx, handle, Base + 0x280, Base + 0x300, 2_000_000);
        var previousScheduler = GuestThreadExecution.Scheduler;
        using var backend = new DirectExecutionBackend(new ModuleManager());
        var gate = typeof(DirectExecutionBackend).GetField("_guestThreadGate", PrivateInstance)!.GetValue(backend)!;
        var queueGate = typeof(Equeue).GetField("_eventQueueGate", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        using var entering = new ManualResetEventSlim();
        using var publish = new ManualResetEventSlim();
        using var publishing = new ManualResetEventSlim();
        var hostResult = -1;
        long enteredAt = 0, publishedAt = 0;
        var hostThread = new Thread(() =>
        {
            lock (queueGate)
            {
                enteredAt = Stopwatch.GetTimestamp();
                entering.Set();
                hostResult = Equeue.KernelWaitEqueue(host);
            }
        }) { IsBackground = true };
        bool Publish(ulong id) => display
            ? Equeue.TriggerDisplayEvent(handle, id, -13, 0, 0)
            : Equeue.EnqueueEvent(handle, new(id, Equeue.KernelEventFilterUser, Equeue.KernelEventFlagClear, 0, 0, 0));
        var published = false;
        var publisher = new Thread(() =>
        {
            publish.Wait();
            publishing.Set();
            published = Publish(0x40);
            publishedAt = Stopwatch.GetTimestamp();
        }) { IsBackground = true };
        try
        {
            var previous = GuestThreadExecution.EnterGuestThread(0x701);
            var frame = GuestThreadExecution.EnterImportCallFrame(0x10000, 0x20000, 0x30000);
            IGuestThreadBlockWaiter waiter;
            try
            {
                Assert.Equal(0, Equeue.KernelWaitEqueue(ctx));
                Assert.True(GuestThreadExecution.TryConsumeCurrentThreadBlock(out _, out _, out var valid,
                    out var key, out var staged, out var deadline));
                Assert.True(valid);
                waiter = Assert.IsAssignableFrom<IGuestThreadBlockWaiter>(staged);
                backend.AttachBlockedWaiter(0x701, waiter, deadline, key);
            }
            finally
            {
                GuestThreadExecution.RestoreImportCallFrame(frame);
                GuestThreadExecution.RestoreGuestThread(previous);
            }

            GuestThreadExecution.Scheduler = backend;
            publisher.Start();
            hostThread.Start();
            Assert.True(entering.Wait(2000));
            // The fallback releases this monitor for the first time in its production Monitor.Wait.
            lock (queueGate) { }
            bool hostReceivedBeforeReservation;
            lock (gate)
            {
                publish.Set();
                Assert.True(publishing.Wait(2000));
                Assert.True(SpinWait.SpinUntil(() => publisher.ThreadState.HasFlag(System.Threading.ThreadState.WaitSleepJoin), 2000));
                hostReceivedBeforeReservation = hostThread.Join(display ? 15 : 50);
            }
            Assert.True(publisher.Join(2000));
            Assert.True(published);
            Assert.True(Publish(0x41));
            Assert.True(hostThread.Join(2500));
            Assert.Equal(0, hostResult);
            Assert.Equal(0, waiter.Resume());
            Assert.True(host.TryReadUInt64(Base + 0x180, out var hostId));
            Assert.True(ctx.TryReadUInt64(Base + 0x280, out var cooperativeId));
            Assert.Equal(new ulong[] { 0x40, 0x41 }, new[] { hostId, cooperativeId }.Order());
            if (Stopwatch.GetElapsedTime(enteredAt, publishedAt) >= TimeSpan.FromMilliseconds(80)) return false;
            Assert.Equal(!display, hostReceivedBeforeReservation);
            Assert.Equal(display ? (0x41UL, 0x40UL) : (0x40UL, 0x41UL), (hostId, cooperativeId));
            return true;
        }
        finally
        {
            publish.Set();
            GuestThreadExecution.Scheduler = previousScheduler;
            ctx[CpuRegister.Rdi] = handle;
            Equeue.KernelDeleteEqueue(ctx);
            if (hostThread.IsAlive) hostThread.Join(2500);
            if (publisher.IsAlive) publisher.Join(2500);
        }
    }

    [NativeX64Theory]
    [InlineData(Generation.Gen4)]
    [InlineData(Generation.Gen5)]
    public void NoHoldSweepKeepsHostDeadlinesAndReadyOrder(Generation generation)
    {
        var ctx = new CpuContext(new FakeCpuMemory(Base, 4096), generation);
        var handle = CreateQueue(ctx);
        using var backend = new DirectExecutionBackend(new ModuleManager());
        var ready = (IEnumerable)typeof(DirectExecutionBackend).GetField("_readyGuestThreads", PrivateInstance)!.GetValue(backend)!;
        var waits = new List<(ulong Thread, long Deadline, IGuestThreadBlockWaiter Waiter)>();
        Func<int>? sweep = null;
        try
        {
            foreach (uint duration in new uint[] { 120_000, 8_000, 8_000 })
            {
                var thread = (ulong)(0x901 + waits.Count);
                var previous = GuestThreadExecution.EnterGuestThread(thread);
                var frame = GuestThreadExecution.EnterImportCallFrame(0x10000, 0x20000, 0x30000);
                try
                {
                    var count = Base + 0x200 + (ulong)waits.Count * 16;
                    SetWait(ctx, handle, Base + 0x100, count, duration);
                    var before = Stopwatch.GetTimestamp();
                    Assert.Equal(0, generation == Generation.Gen4 ? GnmDriverExports.WaitEqueue(ctx) : Equeue.KernelWaitEqueue(ctx));
                    Assert.True(GuestThreadExecution.TryConsumeCurrentThreadBlock(out _, out _, out var valid,
                        out var key, out var waiter, out var deadline));
                    var after = Stopwatch.GetTimestamp();
                    Assert.True(valid);
                    var interval = (long)Math.Ceiling(TimeSpan.FromMicroseconds(duration).TotalSeconds * Stopwatch.Frequency);
                    Assert.InRange(deadline, before + interval, after + interval);
                    waits.Add((thread, deadline, Assert.IsAssignableFrom<IGuestThreadBlockWaiter>(waiter)));
                    sweep = backend.AttachBlockedWaiter(thread, waiter!, deadline, key);
                }
                finally
                {
                    GuestThreadExecution.RestoreImportCallFrame(frame);
                    GuestThreadExecution.RestoreGuestThread(previous);
                }
            }

            var started = Stopwatch.GetTimestamp();
            var priorCount = 0;
            while (priorCount < waits.Count)
            {
                var before = Stopwatch.GetTimestamp();
                var newCount = sweep!();
                var after = Stopwatch.GetTimestamp();
                var ids = ready.Cast<object>().Select(entry =>
                    (ulong)entry.GetType().GetProperty("ThreadHandle")!.GetValue(entry)!).ToArray();
                Assert.Equal(priorCount + newCount, ids.Length);
                var justWoken = ids.Skip(priorCount).ToArray();
                Assert.Equal(waits.Select(w => w.Thread).Where(justWoken.Contains), justWoken);
                foreach (var wait in waits)
                {
                    if (wait.Deadline <= before) Assert.Contains(wait.Thread, ids);
                    if (wait.Deadline > after) Assert.DoesNotContain(wait.Thread, ids);
                }
                priorCount = ids.Length;
                Assert.True(Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(5));
                if (priorCount < waits.Count) Thread.Sleep(1);
            }
            foreach (var wait in waits)
                Assert.Equal((int)OrbisGen2Result.ORBIS_GEN2_ERROR_TIMED_OUT, wait.Waiter.Resume());
        }
        finally
        {
            ctx[CpuRegister.Rdi] = handle;
            Equeue.KernelDeleteEqueue(ctx);
        }
    }

    [Fact]
    public void TimedConditionSignalUsesFifoMutexHandoff()
    {
        var ctx = new CpuContext(new FakeCpuMemory(Base, 4096), Generation.Gen5);
        const ulong cond = Base + 256, mutex = Base + 384;
        ctx[CpuRegister.Rdi] = cond;
        Assert.Equal(0, PthreadApi.PosixPthreadCondInit(ctx));
        ctx[CpuRegister.Rdi] = mutex;
        Assert.Equal(0, PthreadApi.PosixPthreadMutexInit(ctx));
        IGuestThreadBlockWaiter Park(ulong thread)
        {
            var previous = GuestThreadExecution.EnterGuestThread(thread);
            var frame = GuestThreadExecution.EnterImportCallFrame(0x10000, 0x20000, 0x30000);
            try
            {
                ctx[CpuRegister.Rdi] = mutex;
                Assert.Equal(0, PthreadApi.PosixPthreadMutexLock(ctx));
                ctx[CpuRegister.Rdi] = cond;
                ctx[CpuRegister.Rsi] = mutex;
                ctx[CpuRegister.Rdx] = 2_000_000;
                Assert.Equal(0, PthreadApi.PthreadCondTimedwait(ctx));
                Assert.True(GuestThreadExecution.TryConsumeCurrentThreadBlock(out _, out _, out _, out _, out var waiter));
                return Assert.IsAssignableFrom<IGuestThreadBlockWaiter>(waiter);
            }
            finally
            {
                GuestThreadExecution.RestoreImportCallFrame(frame);
                GuestThreadExecution.RestoreGuestThread(previous);
            }
        }
        void ResumeOwner(IGuestThreadBlockWaiter waiter, ulong thread)
        {
            var previous = GuestThreadExecution.EnterGuestThread(thread);
            try
            {
                Assert.True(waiter.TryWake());
                Assert.Equal(0, waiter.Resume());
                ctx[CpuRegister.Rdi] = mutex;
                Assert.Equal(0, PthreadApi.PosixPthreadMutexUnlock(ctx));
            }
            finally { GuestThreadExecution.RestoreGuestThread(previous); }
        }
        try
        {
            var first = Park(0x801);
            var second = Park(0x802);
            ctx[CpuRegister.Rdi] = cond;
            Assert.Equal(0, PthreadApi.PosixPthreadCondSignal(ctx));
            Assert.False(second.TryWake());
            ResumeOwner(first, 0x801);
            ctx[CpuRegister.Rdi] = cond;
            Assert.Equal(0, PthreadApi.PosixPthreadCondSignal(ctx));
            ResumeOwner(second, 0x802);
        }
        finally
        {
            ctx[CpuRegister.Rdi] = cond;
            PthreadApi.PosixPthreadCondDestroy(ctx);
            ctx[CpuRegister.Rdi] = mutex;
            PthreadApi.PosixPthreadMutexDestroy(ctx);
        }
    }

    [Theory]
    [InlineData(Generation.Gen4)]
    [InlineData(Generation.Gen5)]
    public void SleepAndTimerPublishInDeadlineOrder(Generation generation)
    {
        var ctx = new CpuContext(new FakeCpuMemory(Base, 4096), generation);
        var handle = CreateQueue(ctx);
        try
        {
            ArmTimer(ctx, handle, 2, 120_000_000);
            ArmTimer(ctx, handle, 1, 500_000);
            ctx[CpuRegister.Rdi] = 10_000;
            var start = Stopwatch.GetTimestamp();
            Assert.Equal(0, Runtime.KernelUsleep(ctx));
            Assert.True(Stopwatch.GetElapsedTime(start) >= TimeSpan.FromMilliseconds(8));
            SetWait(ctx, handle, Base + 0x180, Base + 0x200, 500_000);
            for (ulong id = 1; id <= 2; id++)
            {
                Assert.Equal(0, Equeue.KernelWaitEqueue(ctx));
                Assert.True(ctx.TryReadUInt64(Base + 0x180, out var actual));
                Assert.Equal(id, actual);
                Assert.True(ctx.TryReadUInt32(Base + 0x200, out var count));
                Assert.Equal(1u, count);
            }
        }
        finally
        {
            ctx[CpuRegister.Rdi] = handle;
            Equeue.KernelDeleteEqueue(ctx);
        }
    }

    internal static ulong CreateQueue(CpuContext ctx)
    {
        ctx[CpuRegister.Rdi] = Base;
        Assert.Equal(0, Equeue.KernelCreateEqueue(ctx));
        Assert.True(ctx.TryReadUInt64(Base, out var handle));
        return handle;
    }

    internal static void SetWait(CpuContext ctx, ulong handle, ulong events, ulong count, uint timeout)
    {
        ctx[CpuRegister.Rdi] = handle;
        ctx[CpuRegister.Rsi] = events;
        ctx[CpuRegister.Rdx] = 1;
        ctx[CpuRegister.Rcx] = count;
        ctx[CpuRegister.R8] = count + 8;
        Assert.True(ctx.TryWriteUInt32(count + 8, timeout));
        Assert.True(ctx.TryWriteUInt32(count, uint.MaxValue));
    }

    internal static void ArmTimer(CpuContext ctx, ulong handle, int id, ulong nanoseconds)
    {
        const ulong spec = Base + 0x380;
        Assert.True(ctx.TryWriteUInt64(spec, 0));
        Assert.True(ctx.TryWriteUInt64(spec + 8, nanoseconds));
        ctx[CpuRegister.Rdi] = handle;
        ctx[CpuRegister.Rsi] = (uint)id;
        ctx[CpuRegister.Rdx] = spec;
        ctx[CpuRegister.Rcx] = 0;
        Assert.Equal(0, Equeue.KernelAddHrTimerEvent(ctx));
    }
}
