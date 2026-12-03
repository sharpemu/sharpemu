// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using System.Collections;
using System.Diagnostics;
using System.Reflection;
using SharpEmu.Core.Cpu.Native;
using SharpEmu.GnmMode.Libraries.Gnm;
using SharpEmu.HLE;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.Libs.Kernel;
using SharpEmu.Libs.Tests.Cpu;
using Xunit;

namespace SharpEmu.Libs.Tests.Kernel;

[Collection(GuestClockHoldCollection.Name)]
public sealed class KernelEventQueueWaiterLifetimeTests
{
    private const ulong BaseAddress = 0x1_0000_0000;
    private const ulong HandleAddress = BaseAddress + 0x100;
    private const ulong EventsAddress = BaseAddress + 0x200;
    private const ulong OutCountAddress = BaseAddress + 0x300;

    [Fact]
    public void DeleteEqueue_CompletesStagedWaiterAsDeleted()
    {
        var (memory, ctx, handle) = CreateEqueue();
        var waiter = StageGuestWait(ctx, handle, threadHandle: 0x701);

        ctx[CpuRegister.Rdi] = handle;
        Assert.Equal(
            (int)OrbisGen2Result.ORBIS_GEN2_OK,
            KernelEventQueueCompatExports.KernelDeleteEqueue(ctx));

        Assert.True(waiter.TryWake());
        Assert.Equal(
            (int)OrbisGen2Result.ORBIS_GEN2_ERROR_DELETED,
            waiter.Resume());
        Assert.Equal(0u, ReadUInt32(memory, OutCountAddress));
        Assert.False(KernelEventQueueCompatExports.IsValidEqueue(handle));

        ctx[CpuRegister.Rdi] = handle;
        Assert.Equal(
            (int)OrbisGen2Result.ORBIS_GEN2_ERROR_NOT_FOUND,
            KernelEventQueueCompatExports.KernelDeleteEqueue(ctx));
    }

    [Fact]
    public void DeletedGenerationWaiter_CannotConsumeNewQueueEvent()
    {
        var (memory, ctx, oldHandle) = CreateEqueue();
        var oldWaiter = StageGuestWait(ctx, oldHandle, threadHandle: 0x702);

        ctx[CpuRegister.Rdi] = oldHandle;
        Assert.Equal(
            (int)OrbisGen2Result.ORBIS_GEN2_OK,
            KernelEventQueueCompatExports.KernelDeleteEqueue(ctx));

        var newHandle = CreateEqueue(ctx, memory);
        Assert.NotEqual(oldHandle, newHandle);
        var expected = new KernelEventQueueCompatExports.KernelQueuedEvent(
            Ident: 0x77,
            Filter: KernelEventQueueCompatExports.KernelEventFilterUser,
            Flags: KernelEventQueueCompatExports.KernelEventFlagClear,
            Fflags: 1,
            Data: 0x1234,
            UserData: 0x5678);
        Assert.True(KernelEventQueueCompatExports.EnqueueEvent(
            newHandle,
            expected));

        Assert.True(oldWaiter.TryWake());
        Assert.Equal(
            (int)OrbisGen2Result.ORBIS_GEN2_ERROR_DELETED,
            oldWaiter.Resume());
        Assert.True(
            KernelEventQueueCompatExports.TryReservePendingEventForTest(
                newHandle,
                out var delivered));
        Assert.Equal(expected, delivered);

        ctx[CpuRegister.Rdi] = newHandle;
        Assert.Equal(
            (int)OrbisGen2Result.ORBIS_GEN2_OK,
            KernelEventQueueCompatExports.KernelDeleteEqueue(ctx));
    }

    private const ulong TimeoutAddress = BaseAddress + 0x400;
    private const uint TimeoutUsec = 50_000;

    [Fact]
    public void MonotonicDeadlineKeepsTheLargestRelativeAndAbsoluteIntervals()
    {
        GuestClockHold.Pause();
        try
        {
            var relative = KernelWaitDeadline.AfterMicroseconds(uint.MaxValue, out var host);
            Assert.True(host > Stopwatch.GetTimestamp());
            Assert.Equal(uint.MaxValue, relative.RemainingMicroseconds());
            var absolute = KernelWaitDeadline.Absolute(4, long.MaxValue, 999_999_999, out var initial);
            Assert.Equal(uint.MaxValue, initial);
            Assert.Equal(uint.MaxValue, absolute.RemainingAfterHostTimeout());
            var realtime = KernelWaitDeadline.Absolute(0, long.MaxValue, 999_999_999, out initial);
            Assert.Equal(uint.MaxValue, initial);
            Assert.Equal(0u, realtime.RemainingAfterHostTimeout());
        }
        finally { GuestClockHold.Resume(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HostTimedWaitUsesGuestElapsedTime(bool sendEvent)
    {
        var (memory, ctx, handle) = CreateEqueue();
        var (state, signalField) = ExtendedWaitSignal(handle);
        Assert.True(ctx.TryWriteUInt32(TimeoutAddress, TimeoutUsec));
        Assert.True(ctx.TryWriteUInt32(OutCountAddress, uint.MaxValue));
        SetWaitArguments(ctx, handle, TimeoutAddress);

        GuestClockHold.Pause();
        var start = GuestClockHold.GuestStopwatchTicks();
        var wait = Task.Run(() =>
        {
            var result = KernelEventQueueCompatExports.KernelWaitEqueue(ctx);
            return (result, end: GuestClockHold.GuestStopwatchTicks());
        });
        try
        {
            // The export clears the count after its first empty dequeue.
            Assert.True(SpinWait.SpinUntil(() => ReadUInt32(memory, OutCountAddress) == 0, 5000));
            await Task.Delay(150);
            Assert.True(SpinWait.SpinUntil(() => signalField.GetValue(state) is not null, 5000));
            Assert.False(wait.IsCompleted);
            if (sendEvent)
            {
                EnqueueUserEvent(handle);
                Assert.Equal((0, start), await wait.WaitAsync(TimeSpan.FromSeconds(5)));
                Assert.Equal(1u, ReadUInt32(memory, OutCountAddress));
                Assert.Equal(23UL, ReadUInt64(memory, EventsAddress));
            }
        }
        finally
        {
            GuestClockHold.Resume();
            try
            {
                var (result, end) = await wait.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Null(signalField.GetValue(state));
                if (!sendEvent)
                {
                    Assert.Equal((int)OrbisGen2Result.ORBIS_GEN2_ERROR_TIMED_OUT, result);
                    Assert.True(Stopwatch.GetElapsedTime(start, end) >= TimeSpan.FromMicroseconds(TimeoutUsec));
                }
            }
            finally
            {
                var delete = new CpuContext(memory, Generation.Gen5);
                delete[CpuRegister.Rdi] = handle;
                KernelEventQueueCompatExports.KernelDeleteEqueue(delete);
            }
        }
    }

    [NativeX64Theory]
    [InlineData(Generation.Gen4, true)]
    [InlineData(Generation.Gen5, false)]
    public void SchedulerTimedWaitUsesGuestElapsedTime(Generation generation, bool sendEvent)
    {
        var memory = new FakeCpuMemory(BaseAddress, 0x1000);
        var ctx = new CpuContext(memory, generation);
        var handle = CreateEqueue(ctx, memory);
        Assert.True(ctx.TryWriteUInt32(TimeoutAddress, TimeoutUsec));
        using var backend = new DirectExecutionBackend(new ModuleManager());
        Func<int> expire;

        try
        {
            IGuestThreadBlockWaiter waiter;
            GuestClockHold.Pause();
            var start = GuestClockHold.GuestStopwatchTicks();
            try
            {
                waiter = StageGuestWait(ctx, handle, 0x703, TimeoutAddress, out var deadline);
                expire = backend.AttachBlockedWaiter(0x703, waiter, deadline);
                Assert.True(deadline > 0);
                Thread.Sleep(150);
                if (sendEvent)
                {
                    Assert.Equal(0, expire());
                    EnqueueUserEvent(handle);
                    Assert.True(waiter.TryWake());
                    Assert.Equal(0, waiter.Resume());
                    Assert.Equal(23UL, ReadUInt64(memory, EventsAddress));
                }
            }
            finally
            {
                GuestClockHold.Resume();
            }

            if (!sendEvent)
            {
                // The first scheduler sweep can see the original host deadline after the hold already ended.
                Assert.True(SpinWait.SpinUntil(() => expire() == 1, 5000));
                Assert.True(Stopwatch.GetElapsedTime(start, GuestClockHold.GuestStopwatchTicks()) >= TimeSpan.FromMicroseconds(TimeoutUsec));
                Assert.Equal((int)OrbisGen2Result.ORBIS_GEN2_ERROR_TIMED_OUT, waiter.Resume());
            }
        }
        finally
        {
            ctx[CpuRegister.Rdi] = handle;
            KernelEventQueueCompatExports.KernelDeleteEqueue(ctx);
        }
    }

    [Fact]
    public void ExpiringWaitSeesHoldWhileTheHostCounterIsBeingSampled()
    {
        var deadline = KernelWaitDeadline.AfterMicroseconds(1000, out var hostDeadline);
        var source = typeof(GuestClockHold).GetField("_rawTsc", BindingFlags.Static | BindingFlags.NonPublic)!;
        var original = (Func<ulong>)source.GetValue(null)!;
        using var entered = new ManualResetEventSlim();
        using var finish = new ManualResetEventSlim();
        source.SetValue(null, (Func<ulong>)(() =>
        {
            entered.Set();
            finish.Wait();
            return original();
        }));
        var holder = new Thread(GuestClockHold.Pause) { IsBackground = true };
        try
        {
            holder.Start();
            Assert.True(entered.Wait(5000));
            Assert.True(SpinWait.SpinUntil(() => Stopwatch.GetTimestamp() >= hostDeadline, 5000));
            Assert.True(deadline.OverlappedHold);
        }
        finally
        {
            finish.Set();
            holder.Join();
            source.SetValue(null, original);
            if (GuestClockHold.Paused) GuestClockHold.Resume();
        }
    }

    [NativeX64Fact]
    public void FrozenDeadlineChecksAreBoundedUntilClockRelease()
    {
        var (_, ctx, handle) = CreateEqueue();
        using var backend = new DirectExecutionBackend(new ModuleManager());
        Assert.True(ctx.TryWriteUInt32(TimeoutAddress, 1));
        GuestClockHold.Pause();
        try
        {
            var waiter = new CountedWaiter(StageGuestWait(ctx, handle, 0x704, TimeoutAddress, out var deadline));
            var expire = backend.AttachBlockedWaiter(0x704, waiter, deadline);
            var start = Stopwatch.GetTimestamp();
            var sweeps = 0;
            do
            {
                Assert.Equal(0, expire());
                sweeps++;
            } while (sweeps < 10_000 || Stopwatch.GetElapsedTime(start) < TimeSpan.FromMilliseconds(100));
            Assert.Equal(1, waiter.Checks);
            GuestClockHold.Resume();
            Assert.True(SpinWait.SpinUntil(() => expire() == 1, 5000));
            Assert.Equal((int)OrbisGen2Result.ORBIS_GEN2_ERROR_TIMED_OUT, waiter.Resume());
        }
        finally
        {
            if (GuestClockHold.Paused)
                GuestClockHold.Resume();
            ctx[CpuRegister.Rdi] = handle;
            KernelEventQueueCompatExports.KernelDeleteEqueue(ctx);
        }
    }

    [NativeX64Theory]
    [InlineData(true, false, false)]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public void FinalReleaseDrivesOnlyAffectedDeadlinesWithWatchdogDisabled(bool sweepWhileHeld, bool startIdle, bool releaseInCheck)
    {
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
        const ulong thread = 0x707;
        var (_, ctx, handle) = CreateEqueue();
        using var backend = new DirectExecutionBackend(new ModuleManager());
        var watchdog = Environment.GetEnvironmentVariable("SHARPEMU_STALL_WATCHDOG_SECONDS");
        Environment.SetEnvironmentVariable("SHARPEMU_STALL_WATCHDOG_SECONDS", "0");
        var type = typeof(DirectExecutionBackend);
        var gate = type.GetField("_guestThreadGate", flags)!.GetValue(backend)!;
        var threads = (IDictionary)type.GetField("_guestThreads", flags)!.GetValue(backend)!;
        bool Ready(ulong handle)
        {
            lock (gate)
            {
                var record = threads[handle]!;
                return record.GetType().GetProperty("State")!.GetValue(record)!.ToString() == "Ready";
            }
        }
        GuestClockHold.Pause();
        GuestClockHold.Pause();
        try
        {
            void StartDispatcher()
            {
                type.GetMethod("StartStallWatchdog", flags)!.Invoke(backend, null);
                type.GetMethod("StartReadyThreadDispatcher", flags)!.Invoke(backend, null);
            }
            if (startIdle) StartDispatcher();
            Assert.True(ctx.TryWriteUInt32(TimeoutAddress, 30_000));
            var waiter = new CountedWaiter(StageGuestWait(ctx, handle, thread, TimeoutAddress, out var deadline));
            var sweep = backend.AttachBlockedWaiter(thread, waiter, deadline);
            var record = threads[thread]!;
            // Keep execution ownership here so the dispatcher can mark Ready without running guest code.
            record.GetType().GetProperty("ExecutorActive")!.SetValue(record, true);
            if (startIdle)
            {
                lock (gate)
                    type.GetMethod("NotifyRestoredDeadlineLocked", flags)!.Invoke(backend, [record]);
            }
            else StartDispatcher();
            Thread.Sleep(75);
            if (sweepWhileHeld) Assert.Equal(0, sweep());
            GuestClockHold.Resume();
            Thread.Sleep(50);
            Assert.False(Ready(thread));
            var start = GuestClockHold.GuestStopwatchTicks();
            const ulong other = thread + 1;
            lock (gate)
            {
                if (releaseInCheck)
                {
                    waiter.AfterNextCheck = GuestClockHold.Resume;
                    Assert.Equal(0, sweep());
                    Assert.False(GuestClockHold.Paused);
                }
                else GuestClockHold.Resume();
                // Place a new no-hold wait beside the released one before the idle dispatcher can run.
                Assert.True(ctx.TryWriteUInt32(TimeoutAddress, 1000));
                var unaffected = StageGuestWait(ctx, handle, other, TimeoutAddress, out var otherDeadline);
                backend.AttachBlockedWaiter(other, unaffected, otherDeadline);
                var otherRecord = threads[other]!;
                otherRecord.GetType().GetProperty("ExecutorActive")!.SetValue(otherRecord, true);
            }
            Assert.True(SpinWait.SpinUntil(() => Ready(thread), 1000));
            Assert.False(Ready(other));
            Assert.True(Stopwatch.GetElapsedTime(start, GuestClockHold.GuestStopwatchTicks()) >= TimeSpan.FromMilliseconds(30));
            Assert.Equal((int)OrbisGen2Result.ORBIS_GEN2_ERROR_TIMED_OUT, waiter.Resume());
        }
        finally
        {
            while (GuestClockHold.Paused) GuestClockHold.Resume();
            type.GetMethod("StopReadyThreadDispatcher", flags)!.Invoke(backend, null);
            foreach (var record in threads.Values) record!.GetType().GetProperty("ExecutorActive")!.SetValue(record, false);
            Environment.SetEnvironmentVariable("SHARPEMU_STALL_WATCHDOG_SECONDS", watchdog);
            ctx[CpuRegister.Rdi] = handle;
            KernelEventQueueCompatExports.KernelDeleteEqueue(ctx);
        }
    }

    [NativeX64Fact]
    public void ClockReleaseLetsRenderWorkerServiceEventFlagResultWrite()
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        const ulong queueThread = 0x721, flagThread = 0x722;
        const ulong flagAddress = BaseAddress + 0x500, resultAddress = BaseAddress + 0x600;
        var (_, queueContext, queue) = CreateEqueue();
        using var backend = new DirectExecutionBackend(new ModuleManager());
        var type = typeof(DirectExecutionBackend);
        var gate = type.GetField("_guestThreadGate", flags)!.GetValue(backend)!;
        var threads = (IDictionary)type.GetField("_guestThreads", flags)!.GetValue(backend)!;
        using var queued = new ManualResetEventSlim();
        var relay = new GpuWorkerRelay(queued.Set);
        var memory = new FakeCpuMemory(BaseAddress, 4096);
        var flagContext = new CpuContext(new RelayedWriteMemory(memory, relay, resultAddress), Generation.Gen5);
        flagContext[CpuRegister.Rdi] = flagAddress;
        flagContext[CpuRegister.Rsi] = memory.WriteCString(BaseAddress + 0x700, "result");
        Assert.Equal(0, KernelEventFlagCompatExports.KernelCreateEventFlag(flagContext));
        var flag = ReadUInt64(memory, flagAddress);
        var publisherContext = new CpuContext(memory, Generation.Gen5);
        publisherContext[CpuRegister.Rdi] = flag;
        publisherContext[CpuRegister.Rsi] = 1;
        var publishResult = -1;
        var relayDrained = 0;
        void DrainRelay()
        {
            if (Interlocked.Exchange(ref relayDrained, 1) == 0)
            {
                relay.BindCurrentThread();
                relay.RunPendingCommands();
            }
        }

        var renderer = new Thread(() =>
        {
            GuestClockHold.Resume();
            DrainRelay();
        }) { IsBackground = true };
        var publisher = new Thread(() => publishResult = KernelEventFlagCompatExports.KernelSetEventFlag(publisherContext))
            { IsBackground = true };
        var previousScheduler = GuestThreadExecution.Scheduler;
        var rendererStarted = false;
        GuestClockHold.Pause();
        try
        {
            GuestThreadExecution.Scheduler = backend;
            Assert.True(queueContext.TryWriteUInt32(TimeoutAddress, 30_000));
            var queueWaiter = StageGuestWait(queueContext, queue, queueThread, TimeoutAddress, out var queueDeadline);
            backend.AttachBlockedWaiter(queueThread, queueWaiter, queueDeadline);

            var previous = GuestThreadExecution.EnterGuestThread(flagThread);
            var frame = GuestThreadExecution.EnterImportCallFrame(0x10000, 0x20000, 0x30000);
            try
            {
                flagContext[CpuRegister.Rdi] = flag;
                flagContext[CpuRegister.Rsi] = 1;
                flagContext[CpuRegister.Rdx] = 1;
                flagContext[CpuRegister.Rcx] = resultAddress;
                Assert.Equal(0, KernelEventFlagCompatExports.KernelWaitEventFlag(flagContext));
                Assert.True(GuestThreadExecution.TryConsumeCurrentThreadBlock(out _, out _, out var captured,
                    out var key, out var waiter, out var deadline));
                Assert.True(captured);
                backend.AttachBlockedWaiter(flagThread, Assert.IsAssignableFrom<IGuestThreadBlockWaiter>(waiter), deadline, key);
            }
            finally
            {
                GuestThreadExecution.RestoreImportCallFrame(frame);
                GuestThreadExecution.RestoreGuestThread(previous);
            }

            var record = threads[queueThread]!;
            foreach (var entry in threads.Values)
                entry!.GetType().GetProperty("ExecutorActive")!.SetValue(entry, true);
            type.GetMethod("StartReadyThreadDispatcher", flags)!.Invoke(backend, null);
            Assert.True((bool)type.GetField("_clockResumeSubscribed", flags)!.GetValue(backend)!);

            publisher.Start();
            Assert.True(queued.Wait(3000));
            renderer.Start();
            rendererStarted = true;
            Assert.True(renderer.Join(2000), "Clock release blocked the render worker while the result write needed it.");
            Assert.True(publisher.Join(3000));
            Assert.Equal(0, publishResult);
            Assert.Equal(1UL, ReadUInt64(memory, resultAddress));
            Assert.True(SpinWait.SpinUntil(() =>
            {
                lock (gate) return record.GetType().GetProperty("State")!.GetValue(record)!.ToString() == "Ready";
            }, 3000));
            Assert.Equal((int)OrbisGen2Result.ORBIS_GEN2_ERROR_TIMED_OUT, queueWaiter.Resume());
        }
        finally
        {
            // Allow the fixture to drain its command even if the render worker blocks in clock release.
            if (publisher.IsAlive)
            {
                var rescue = new Thread(() =>
                {
                    if (queued.Wait(3000)) DrainRelay();
                }) { IsBackground = true };
                rescue.Start();
                rescue.Join(3000);
            }
            if (renderer.IsAlive) renderer.Join(3000);
            if (publisher.IsAlive) publisher.Join(3000);
            if (!rendererStarted) GuestClockHold.Resume();
            type.GetMethod("StopReadyThreadDispatcher", flags)!.Invoke(backend, null);
            foreach (var entry in threads.Values)
                entry!.GetType().GetProperty("ExecutorActive")!.SetValue(entry, false);
            GuestThreadExecution.Scheduler = previousScheduler;
            flagContext[CpuRegister.Rdi] = flag;
            KernelEventFlagCompatExports.KernelDeleteEventFlag(flagContext);
            queueContext[CpuRegister.Rdi] = queue;
            KernelEventQueueCompatExports.KernelDeleteEqueue(queueContext);
        }
    }

    private sealed class RelayedWriteMemory(FakeCpuMemory memory, GpuWorkerRelay relay, ulong resultAddress) : ICpuMemory
    {
        public bool CanRead(ulong address, ulong size) => memory.CanRead(address, size);
        public bool TryRead(ulong address, Span<byte> destination) => memory.TryRead(address, destination);
        public bool TryWrite(ulong address, ReadOnlySpan<byte> source) =>
            (address != resultAddress || relay.TryRunOnGpuQueue(static () => { })) && memory.TryWrite(address, source);
    }

    private sealed class CountedWaiter(IGuestThreadBlockWaiter inner) : IGuestThreadBlockWaiter
    {
        public int Checks { get; private set; }
        public Action? AfterNextCheck { get; set; }
        public int Resume() => inner.Resume();
        public bool TryWake() => inner.TryWake();
        public long InitialClockGeneration => inner.InitialClockGeneration;
        public long RemainingTimeoutTicks(long generation)
        {
            Checks++;
            var remaining = inner.RemainingTimeoutTicks(generation);
            var after = AfterNextCheck;
            AfterNextCheck = null;
            after?.Invoke();
            return remaining;
        }
    }

    [Fact]
    public async Task DisplayPublicationNotifiesExtendedHostWait()
    {
        var (memory, ctx, handle) = CreateEqueue();
        Assert.True(ctx.TryWriteUInt32(TimeoutAddress, 5_000_000));
        Assert.True(ctx.TryWriteUInt32(OutCountAddress, uint.MaxValue));
        SetWaitArguments(ctx, handle, TimeoutAddress);
        var (state, signalField) = ExtendedWaitSignal(handle);
        int result = -1;
        long published = 0, returned = 0;
        var host = new Thread(() =>
        {
            result = KernelEventQueueCompatExports.KernelWaitEqueue(ctx);
            returned = Stopwatch.GetTimestamp();
        }) { IsBackground = true };
        GuestClockHold.Pause();
        try
        {
            host.Start();
            Assert.True(SpinWait.SpinUntil(() => ReadUInt32(memory, OutCountAddress) == 0 &&
                host.ThreadState.HasFlag(System.Threading.ThreadState.WaitSleepJoin), 5000));
            TaskCompletionSource? signal = null;
            Assert.True(SpinWait.SpinUntil(() => (signal = (TaskCompletionSource?)signalField.GetValue(state)) is not null, 2000));
            published = Stopwatch.GetTimestamp();
            Assert.True(KernelEventQueueCompatExports.TriggerDisplayEvent(handle, 0x40, -13, 0, 0));
            await signal!.Task.WaitAsync(TimeSpan.FromSeconds(1));
            Assert.True(host.Join(5000));
            Assert.InRange(Stopwatch.GetElapsedTime(published, returned), TimeSpan.Zero, TimeSpan.FromMilliseconds(75));
            Assert.Equal(0, result);
            Assert.Equal(1u, ReadUInt32(memory, OutCountAddress));
            Assert.Equal(0x40UL, ReadUInt64(memory, EventsAddress));
        }
        finally
        {
            var admin = new CpuContext(memory, Generation.Gen5);
            admin[CpuRegister.Rdi] = handle;
            KernelEventQueueCompatExports.KernelDeleteEqueue(admin);
            GuestClockHold.Resume();
            host.Join(5000);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExtendedHostWaitReportsCopyFaultOrDeletion(bool delete)
    {
        var (memory, ctx, handle) = CreateEqueue();
        var admin = new CpuContext(memory, Generation.Gen5);
        Assert.True(ctx.TryWriteUInt32(TimeoutAddress, 1000));
        SetWaitArguments(ctx, handle, TimeoutAddress);
        ctx[CpuRegister.Rsi] = BaseAddress + 0x2000;
        var (state, signalField) = ExtendedWaitSignal(handle);
        GuestClockHold.Pause();
        try
        {
            var wait = Task.Run(() => KernelEventQueueCompatExports.KernelWaitEqueue(ctx));
            Assert.True(SpinWait.SpinUntil(() => signalField.GetValue(state) is not null, 5000));
            if (delete)
            {
                admin[CpuRegister.Rdi] = handle;
                Assert.Equal(0, KernelEventQueueCompatExports.KernelDeleteEqueue(admin));
            }
            else
            {
                EnqueueUserEvent(handle);
            }
            Assert.Equal(delete ? (int)OrbisGen2Result.ORBIS_GEN2_ERROR_DELETED :
                (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT, await wait.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.Equal(0u, ReadUInt32(memory, OutCountAddress));
        }
        finally
        {
            GuestClockHold.Resume();
            admin[CpuRegister.Rdi] = handle;
            if (KernelEventQueueCompatExports.IsValidEqueue(handle)) KernelEventQueueCompatExports.KernelDeleteEqueue(admin);
        }
    }

    [Fact]
    public async Task ExtendedHostSignalSurvivesAnotherWaiterTimingOut()
    {
        var (memory, first, handle) = CreateEqueue();
        var second = new CpuContext(memory, Generation.Gen5);
        KernelWaitParityTests.SetWait(first, handle, BaseAddress + 0x400, BaseAddress + 0x500, 10_000);
        KernelWaitParityTests.SetWait(second, handle, BaseAddress + 0x600, BaseAddress + 0x700, 300_000);
        var (state, signal) = ExtendedWaitSignal(handle);
        var count = state.GetType().GetField("ExtendedWaiters")!;
        GuestClockHold.Pause();
        try
        {
            var shortWait = Task.Run(() => KernelEventQueueCompatExports.KernelWaitEqueue(first));
            var longWait = Task.Run(() => KernelEventQueueCompatExports.KernelWaitEqueue(second));
            Assert.True(SpinWait.SpinUntil(() => (int)count.GetValue(state)! == 2 && signal.GetValue(state) is not null, 5000));
            GuestClockHold.Resume();
            Assert.Equal((int)OrbisGen2Result.ORBIS_GEN2_ERROR_TIMED_OUT, await shortWait.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.NotNull(signal.GetValue(state));
            Assert.True(KernelEventQueueCompatExports.TriggerDisplayEvent(handle, 0x40, -13, 0, 0));
            Assert.Equal(0, await longWait.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.Equal(0x40UL, ReadUInt64(memory, BaseAddress + 0x600));
            Assert.Null(signal.GetValue(state));
        }
        finally
        {
            if (GuestClockHold.Paused) GuestClockHold.Resume();
            var admin = new CpuContext(memory, Generation.Gen5);
            admin[CpuRegister.Rdi] = handle;
            KernelEventQueueCompatExports.KernelDeleteEqueue(admin);
        }
    }

    [NativeX64Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ReleasedDeadlineObservesPublicationBeforeSchedulerWake(bool idleDispatcher, bool delete)
    {
        const BindingFlags instance = BindingFlags.Instance | BindingFlags.NonPublic;
        const ulong thread = 0x719;
        var (memory, ctx, handle) = CreateEqueue();
        using var backend = new DirectExecutionBackend(new ModuleManager());
        var schedulerGate = typeof(DirectExecutionBackend).GetField("_guestThreadGate", instance)!.GetValue(backend)!;
        var queueGate = typeof(KernelEventQueueCompatExports).GetField("_eventQueueGate",
            BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        var hasPending = typeof(KernelEventQueueCompatExports).GetMethod("HasPendingEventsLocked",
            BindingFlags.Static | BindingFlags.NonPublic)!.CreateDelegate<Func<ulong, bool>>();
        var originalScheduler = GuestThreadExecution.Scheduler;
        GuestThreadExecution.Scheduler = backend;
        GuestClockHold.Pause();
        try
        {
            Assert.True(ctx.TryWriteUInt32(TimeoutAddress, 2000));
            var waiter = StageGuestWait(ctx, handle, thread, TimeoutAddress, out var deadline, out var key);
            var sweep = backend.AttachBlockedWaiter(thread, waiter, deadline, key);
            var admin = new CpuContext(memory, Generation.Gen5);
            admin[CpuRegister.Rdi] = handle;
            Task publisher;
            lock (schedulerGate)
            {
                publisher = Task.Run(() =>
                {
                    if (delete)
                        Assert.Equal(0, KernelEventQueueCompatExports.KernelDeleteEqueue(admin));
                    else
                        EnqueueUserEvent(handle);
                });
                // Observe the published state under the queue lock while its scheduler wake is blocked.
                Assert.True(SpinWait.SpinUntil(() =>
                {
                    lock (queueGate)
                        return delete ? !KernelEventQueueCompatExports.IsValidEqueue(handle) : hasPending(handle);
                }, 5000));
                GuestClockHold.Resume();
                Assert.True(SpinWait.SpinUntil(() => waiter.RemainingTimeoutTicks(GuestClockHold.Generation) == 0, 5000));
                if (idleDispatcher)
                    typeof(DirectExecutionBackend).GetMethod("CheckReleasedDeadlinesLocked", instance)!.Invoke(backend, null);
                else
                    Assert.Equal(1, sweep());
                Assert.Equal(0, sweep());
            }
            await publisher.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(delete ? (int)OrbisGen2Result.ORBIS_GEN2_ERROR_DELETED : 0, waiter.Resume());
            if (!delete)
            {
                Assert.Equal(1u, ReadUInt32(memory, OutCountAddress));
                Assert.Equal(23UL, ReadUInt64(memory, EventsAddress));
                Assert.False(KernelEventQueueCompatExports.TryReservePendingEventForTest(handle, out _));
            }
        }
        finally
        {
            if (GuestClockHold.Paused) GuestClockHold.Resume();
            GuestThreadExecution.Scheduler = originalScheduler;
            ctx[CpuRegister.Rdi] = handle;
            KernelEventQueueCompatExports.KernelDeleteEqueue(ctx);
        }
    }

    [NativeX64Theory]
    [InlineData(Generation.Gen5, false)]
    [InlineData(Generation.Gen4, false)]
    [InlineData(Generation.Gen5, true)]
    public void OrdinaryPublicationReachesHeldHostWaiterWhileSchedulerIsBusy(Generation generation, bool delete)
    {
        const BindingFlags instance = BindingFlags.Instance | BindingFlags.NonPublic;
        const ulong thread = 0x723, hostEvents = BaseAddress + 0x600, hostCount = BaseAddress + 0x700;
        var memory = new FakeCpuMemory(BaseAddress, 4096);
        var cooperative = new CpuContext(memory, generation);
        var handle = CreateEqueue(cooperative, memory);
        var hostContext = new CpuContext(memory, generation);
        KernelWaitParityTests.SetWait(hostContext, handle, hostEvents, hostCount, 5_000_000);
        using var backend = new DirectExecutionBackend(new ModuleManager());
        var schedulerGate = typeof(DirectExecutionBackend).GetField("_guestThreadGate", instance)!.GetValue(backend)!;
        var queueGate = typeof(KernelEventQueueCompatExports).GetField("_eventQueueGate",
            BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        var (queue, signal) = ExtendedWaitSignal(handle);
        var hostResult = -1;
        var publishResult = -1;
        var host = new Thread(() => hostResult = generation == Generation.Gen4
            ? GnmDriverExports.WaitEqueue(hostContext)
            : KernelEventQueueCompatExports.KernelWaitEqueue(hostContext)) { IsBackground = true };
        var admin = new CpuContext(memory, generation);
        admin[CpuRegister.Rdi] = handle;
        bool Enqueue(ulong id) => KernelEventQueueCompatExports.EnqueueEvent(handle, new(id,
            KernelEventQueueCompatExports.KernelEventFilterUser,
            KernelEventQueueCompatExports.KernelEventFlagClear, 0, 0, 0));
        var publisher = new Thread(() =>
        {
            publishResult = delete ? KernelEventQueueCompatExports.KernelDeleteEqueue(admin) : (Enqueue(0x40) ? 0 : -1);
        }) { IsBackground = true };
        var previousScheduler = GuestThreadExecution.Scheduler;
        var clockHeld = true;
        GuestClockHold.Pause();
        try
        {
            IGuestThreadBlockWaiter? waiter = null;
            if (!delete)
            {
                Assert.True(cooperative.TryWriteUInt32(TimeoutAddress, 5_000_000));
                waiter = StageGuestWait(cooperative, handle, thread, TimeoutAddress, out var deadline, out var key);
                backend.AttachBlockedWaiter(thread, waiter, deadline, key);
            }

            GuestThreadExecution.Scheduler = backend;
            host.Start();
            Assert.True(SpinWait.SpinUntil(() =>
            {
                lock (queueGate) return signal.GetValue(queue) is not null;
            }, 2000));
            GuestClockHold.Resume();
            clockHeld = false;

            lock (schedulerGate)
            {
                publisher.Start();
                Assert.True(SpinWait.SpinUntil(() => publisher.ThreadState.HasFlag(System.Threading.ThreadState.WaitSleepJoin), 2000));
                Assert.True(host.Join(1000), "The host waiter remained parked after publication.");
            }

            Assert.True(publisher.Join(2000));
            Assert.Equal(0, publishResult);
            Assert.Equal(delete ? (int)OrbisGen2Result.ORBIS_GEN2_ERROR_DELETED : 0, hostResult);
            if (waiter is not null)
            {
                Assert.True(Enqueue(0x41));
                Assert.Equal(0, waiter.Resume());
                Assert.Equal(0x40UL, ReadUInt64(memory, hostEvents));
                Assert.Equal(0x41UL, ReadUInt64(memory, EventsAddress));
            }
        }
        finally
        {
            if (clockHeld) GuestClockHold.Resume();
            if (publisher.IsAlive) publisher.Join(3000);
            GuestThreadExecution.Scheduler = previousScheduler;
            admin[CpuRegister.Rdi] = handle;
            KernelEventQueueCompatExports.KernelDeleteEqueue(admin);
            if (host.IsAlive) host.Join(3000);
        }
    }

    private static (object State, FieldInfo Signal) ExtendedWaitSignal(ulong handle)
    {
        var queues = (IDictionary)typeof(KernelEventQueueCompatExports).GetField("_eventQueues",
            BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        var state = queues[handle]!;
        return (state, state.GetType().GetField("ExtendedWaitSignal")!);
    }

    private static void EnqueueUserEvent(ulong handle) =>
        Assert.True(KernelEventQueueCompatExports.EnqueueEvent(handle, new(23,
            KernelEventQueueCompatExports.KernelEventFilterUser,
            KernelEventQueueCompatExports.KernelEventFlagClear, 0, 0, 0)));

    private static void SetWaitArguments(CpuContext ctx, ulong handle, ulong timeoutAddress)
    {
        ctx[CpuRegister.Rdi] = handle;
        ctx[CpuRegister.Rsi] = EventsAddress;
        ctx[CpuRegister.Rdx] = 1;
        ctx[CpuRegister.Rcx] = OutCountAddress;
        ctx[CpuRegister.R8] = timeoutAddress;
    }

    private static (FakeCpuMemory Memory, CpuContext Context, ulong Handle)
        CreateEqueue()
    {
        var memory = new FakeCpuMemory(BaseAddress, 0x1000);
        var ctx = new CpuContext(memory, Generation.Gen5);
        return (memory, ctx, CreateEqueue(ctx, memory));
    }

    private static ulong CreateEqueue(CpuContext ctx, FakeCpuMemory memory)
    {
        ctx[CpuRegister.Rdi] = HandleAddress;
        Assert.Equal(
            (int)OrbisGen2Result.ORBIS_GEN2_OK,
            KernelEventQueueCompatExports.KernelCreateEqueue(ctx));
        return ReadUInt64(memory, HandleAddress);
    }

    private static IGuestThreadBlockWaiter StageGuestWait(
        CpuContext ctx,
        ulong handle,
        ulong threadHandle) => StageGuestWait(ctx, handle, threadHandle, 0, out _);

    private static IGuestThreadBlockWaiter StageGuestWait(
        CpuContext ctx, ulong handle, ulong threadHandle, ulong timeoutAddress, out long deadline) =>
        StageGuestWait(ctx, handle, threadHandle, timeoutAddress, out deadline, out _);

    private static IGuestThreadBlockWaiter StageGuestWait(
        CpuContext ctx, ulong handle, ulong threadHandle, ulong timeoutAddress, out long deadline, out string wakeKey)
    {
        var previousThread = GuestThreadExecution.EnterGuestThread(threadHandle);
        var previousFrame = GuestThreadExecution.EnterImportCallFrame(
            returnRip: 0x1_0000 + threadHandle,
            resumeRsp: 0x2_0000 + threadHandle,
            returnSlotAddress: 0x3_0000 + threadHandle);
        try
        {
            SetWaitArguments(ctx, handle, timeoutAddress);
            Assert.Equal(0, ctx.TargetGeneration == Generation.Gen4
                ? GnmDriverExports.WaitEqueue(ctx)
                : KernelEventQueueCompatExports.KernelWaitEqueue(ctx));

            Assert.True(GuestThreadExecution.TryConsumeCurrentThreadBlock(
                out var reason,
                out _,
                out var hasContinuation,
                out wakeKey,
                out var waiter,
                out deadline));
            Assert.Equal("sceKernelWaitEqueue", reason);
            Assert.True(hasContinuation);
            return Assert.IsAssignableFrom<IGuestThreadBlockWaiter>(waiter);
        }
        finally
        {
            GuestThreadExecution.RestoreImportCallFrame(previousFrame);
            GuestThreadExecution.RestoreGuestThread(previousThread);
        }
    }

    private static uint ReadUInt32(FakeCpuMemory memory, ulong address)
    {
        Span<byte> bytes = stackalloc byte[sizeof(uint)];
        Assert.True(memory.TryRead(address, bytes));
        return BinaryPrimitives.ReadUInt32LittleEndian(bytes);
    }

    private static ulong ReadUInt64(FakeCpuMemory memory, ulong address)
    {
        Span<byte> bytes = stackalloc byte[sizeof(ulong)];
        Assert.True(memory.TryRead(address, bytes));
        return BinaryPrimitives.ReadUInt64LittleEndian(bytes);
    }
}
