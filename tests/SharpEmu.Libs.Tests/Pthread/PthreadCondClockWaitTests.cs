// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections;
using System.Reflection;
using SharpEmu.Core.Cpu.Native;
using SharpEmu.HLE;
using SharpEmu.Libs.Kernel;
using SharpEmu.Libs.Tests.Cpu;
using SharpEmu.Libs.Tests.Kernel;
using Xunit;

namespace SharpEmu.Libs.Tests.Pthread;

[Collection(GuestClockHoldCollection.Name)]
public sealed class PthreadCondClockWaitTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, true, true)]
    public async Task TimedConditionWaitUsesItsGuestClock(bool cooperative, bool signal, bool relative)
    {
        using var monotonic = new Condition(0x4_0010_0000, 4);
        using var realtime = new Condition(0x4_0020_0000, 0);
        GuestClockHold.Pause();
        var start = ClockNanoseconds(4);
        var waiting = Task.Run(() => monotonic.Wait(cooperative, relative, 50_000));
        try
        {
            await monotonic.Locked.Task.WaitAsync(Limit);
            // Confirm the waiter released the mutex before issuing any signal.
            monotonic.AcquireAndRelease();
            var wallWait = Task.Run(() => realtime.Wait(cooperative, false, 150_000));
            Assert.Equal(60, (await wallWait.WaitAsync(Limit)).Result);
            Assert.Equal(start, ClockNanoseconds(4));
            if (waiting.IsCompleted)
            {
                var early = await waiting;
                Assert.Fail($"Wait returned {early.Result} after {early.End - start} guest nanoseconds.");
            }
            if (signal)
            {
                monotonic.Signal();
                Assert.Equal((0, start), await waiting.WaitAsync(Limit));
            }
        }
        finally
        {
            GuestClockHold.Resume();
        }

        var (result, end) = await waiting.WaitAsync(Limit);
        if (!signal)
        {
            Assert.Equal(relative ? (int)OrbisGen2Result.ORBIS_GEN2_ERROR_TIMED_OUT : 60, result);
            Assert.True(end >= start + 50_000_000);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task CompletedHoldExtendsAnAlreadyArmedCondition(bool cooperative, bool relative)
    {
        using var condition = new Condition(0x4_0050_0000, 4);
        var start = ClockNanoseconds(4);
        var waiting = Task.Run(() => condition.Wait(cooperative, relative, 200_000));
        await condition.Locked.Task.WaitAsync(Limit);
        condition.AcquireAndRelease();
        GuestClockHold.Pause();
        try { await Task.Delay(80); }
        finally { GuestClockHold.Resume(); }
        var (result, end) = await waiting.WaitAsync(Limit);
        Assert.Equal(relative ? (int)OrbisGen2Result.ORBIS_GEN2_ERROR_TIMED_OUT : 60, result);
        Assert.True(end - start >= 200_000_000);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void HeldCooperativeConditionTimeoutParksUntilReleaseOrSignal(bool relative, bool signal)
    {
        const ulong address = 0x4_00B0_0000;
        const ulong cond = address + 0x200, mutex = address + 0x300, deadlineAddress = address + 0x400;
        using var condition = new Condition(address, 4);
        var ctx = condition.CreateContext();
        var previousThread = GuestThreadExecution.EnterGuestThread(0x717);
        var frame = GuestThreadExecution.EnterImportCallFrame(0x10000, 0x20000, 0x30000);
        IGuestThreadBlockWaiter? waiter = null;
        var held = true;
        GuestClockHold.Pause();
        try
        {
            ctx[CpuRegister.Rdi] = mutex;
            Assert.Equal(0, KernelPthreadCompatExports.PosixPthreadMutexLock(ctx));
            var deadline = ClockNanoseconds(4) + 2_000_000;
            Assert.True(ctx.TryWriteUInt64(deadlineAddress, (ulong)(deadline / 1_000_000_000)));
            Assert.True(ctx.TryWriteUInt64(deadlineAddress + 8, (ulong)(deadline % 1_000_000_000)));
            ctx[CpuRegister.Rdi] = cond;
            ctx[CpuRegister.Rsi] = mutex;
            ctx[CpuRegister.Rdx] = relative ? 2000UL : deadlineAddress;
            Assert.Equal(0, relative ? KernelPthreadCompatExports.PthreadCondTimedwait(ctx)
                : KernelPthreadCompatExports.PosixPthreadCondTimedwait(ctx));
            Assert.True(GuestThreadExecution.TryConsumeCurrentThreadBlock(out _, out _, out var captured, out _, out waiter, out _));
            Assert.True(captured);
            Assert.NotNull(waiter);

            var state = GetConditionState(cond);
            var gate = state.GetType().GetProperty("SyncRoot")!.GetValue(state)!;
            var parked = waiter.GetType().GetProperty("TimeoutParked")!;
            bool IsParked()
            {
                lock (gate) return (bool)parked.GetValue(waiter)!;
            }

            Assert.True(SpinWait.SpinUntil(IsParked, Limit), "The elapsed host arm did not park while guest time was held.");
            Assert.False(waiter.TryWake());

            var release = new Thread(GuestClockHold.Resume) { IsBackground = true };
            bool releasedWhileBusy;
            lock (gate)
            {
                release.Start();
                releasedWhileBusy = release.Join(1000);
                // Let the signal complete before queued timeout rearming can take the lock.
                if (signal) condition.Signal();
            }
            Assert.True(release.Join(Limit));
            held = false;
            Assert.True(releasedWhileBusy, "Clock release blocked on the condition lock.");
            Assert.True(SpinWait.SpinUntil(waiter.TryWake, Limit));
            if (!signal)
                Assert.True(ClockNanoseconds(4) >= deadline);
            Assert.False(IsParked());
            var expected = signal ? 0 : relative ? (int)OrbisGen2Result.ORBIS_GEN2_ERROR_TIMED_OUT : 60;
            Assert.Equal(expected, waiter.Resume());
            ctx[CpuRegister.Rdi] = mutex;
            Assert.Equal(0, KernelPthreadCompatExports.PosixPthreadMutexUnlock(ctx));
            waiter = null;
        }
        finally
        {
            waiter?.Abandon();
            if (held) GuestClockHold.Resume();
            GuestThreadExecution.RestoreImportCallFrame(frame);
            GuestThreadExecution.RestoreGuestThread(previousThread);
        }
    }

    [Fact]
    public void DueConditionTimeoutCompletesDuringNextClockHold()
    {
        const ulong address = 0x4_00C0_0000;
        using var condition = new Condition(address, 4);
        var gate = GetConditionGate(address + 0x200);
        var previousThread = GuestThreadExecution.EnterGuestThread(0x718);
        var frame = GuestThreadExecution.EnterImportCallFrame(0x10000, 0x20000, 0x30000);
        IGuestThreadBlockWaiter? waiter = null;
        GuestClockHold.Pause();
        try
        {
            var staged = condition.StageRelativeWait(20_000);
            waiter = staged;
            var parked = staged.GetType().GetProperty("TimeoutParked")!;
            Assert.True(SpinWait.SpinUntil(() =>
            {
                lock (gate) return (bool)parked.GetValue(staged)!;
            }, Limit));
            GuestClockHoldCollection.HoldAgainAfterGuestTime(gate, TimeSpan.FromMilliseconds(75));

            var readyBeforeSignal = SpinWait.SpinUntil(staged.TryWake, Limit);
            condition.Signal();
            Assert.True(SpinWait.SpinUntil(staged.TryWake, Limit));
            var result = staged.Resume();
            var ctx = condition.CreateContext();
            ctx[CpuRegister.Rdi] = address + 0x300;
            Assert.Equal(0, KernelPthreadCompatExports.PosixPthreadMutexUnlock(ctx));
            waiter = null;
            Assert.Equal((int)OrbisGen2Result.ORBIS_GEN2_ERROR_TIMED_OUT, result);
            Assert.True(readyBeforeSignal, "The due timeout was still parked during the second hold.");
        }
        finally
        {
            waiter?.Abandon();
            GuestClockHold.Resume();
            GuestThreadExecution.RestoreImportCallFrame(frame);
            GuestThreadExecution.RestoreGuestThread(previousThread);
        }
    }

    [Fact]
    public void RepeatedClockReleasesShareOneRearmPerParkedConditionWaiter()
    {
        const ulong address = 0x4_00D0_0000;
        const int waiterCount = 32, releaseCount = 64;
        using var condition = new Condition(address, 4);
        var gate = GetConditionGate(address + 0x200);
        var waiters = new List<IGuestThreadBlockWaiter>(waiterCount);
        long beforeCallbacks = 0, firstReleaseBytes = 0, repeatedReleaseBytes = 0;
        var releases = 0;
        void BeginSample() => beforeCallbacks = GC.GetAllocatedBytesForCurrentThread();
        void EndSample()
        {
            var bytes = GC.GetAllocatedBytesForCurrentThread() - beforeCallbacks;
            if (releases++ == 0) firstReleaseBytes = bytes;
            else repeatedReleaseBytes += bytes;
        }

        GuestClockHold.Pause();
        GuestClockHold.Resumed += BeginSample;
        try
        {
            for (var i = 0; i < waiterCount; i++)
            {
                var previousThread = GuestThreadExecution.EnterGuestThread(0x730 + (ulong)i);
                var frame = GuestThreadExecution.EnterImportCallFrame(0x10000, 0x20000, 0x30000);
                try { waiters.Add(condition.StageRelativeWait(100_000)); }
                finally
                {
                    GuestThreadExecution.RestoreImportCallFrame(frame);
                    GuestThreadExecution.RestoreGuestThread(previousThread);
                }
            }

            var parked = waiters[0].GetType().GetProperty("TimeoutParked")!;
            Assert.True(SpinWait.SpinUntil(() =>
            {
                lock (gate) return waiters.All(waiter => (bool)parked.GetValue(waiter)!);
            }, Limit));

            var release = new Thread(() =>
            {
                for (var i = 0; i < releaseCount; i++)
                {
                    GuestClockHold.Resume();
                    GuestClockHold.Pause();
                }
            }) { IsBackground = true };
            // Sample only the release callbacks on their calling thread while rearm workers are held at the gate.
            GuestClockHold.Resumed += EndSample;
            try
            {
                bool completedWhileBusy;
                lock (gate)
                {
                    release.Start();
                    completedWhileBusy = release.Join(Limit);
                }
                Assert.True(release.Join(Limit));
                Assert.True(completedWhileBusy, "Clock release blocked on the condition lock.");
            }
            finally { GuestClockHold.Resumed -= EndSample; }

            Assert.Equal(releaseCount, releases);
            Assert.True(firstReleaseBytes > 0);
            Assert.Equal(0, repeatedReleaseBytes);
        }
        finally
        {
            GuestClockHold.Resumed -= BeginSample;
            foreach (var waiter in waiters) waiter.Abandon();
            GuestClockHold.Resume();
        }
    }

    [NativeX64Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void DisposingBlockedThreadDisarmsConditionWait(bool signal, bool grantMutex)
    {
        var address = 0x4_0030_0000UL + (signal ? 0x10000UL : 0) + (grantMutex ? 0x20000UL : 0);
        var cond = address + 0x200;
        var mutex = address + 0x300;
        using var condition = new Condition(address, 4);
        var ctx = condition.CreateContext();
        var previousThread = GuestThreadExecution.EnterGuestThread(0x705);
        var frame = GuestThreadExecution.EnterImportCallFrame(0x10000, 0x20000, 0x30000);
        GuestClockHold.Pause();
        try
        {
            ctx[CpuRegister.Rdi] = mutex;
            Assert.Equal(0, KernelPthreadCompatExports.PosixPthreadMutexLock(ctx));
            ctx[CpuRegister.Rdi] = cond;
            ctx[CpuRegister.Rsi] = mutex;
            ctx[CpuRegister.Rdx] = 1000;
            Assert.Equal(0, KernelPthreadCompatExports.PthreadCondTimedwait(ctx));
            Assert.True(GuestThreadExecution.TryConsumeCurrentThreadBlock(out _, out _, out _, out _, out var waiter, out _));
            Assert.NotNull(waiter);
            var state = GetConditionState(cond);
            var registration = Assert.Single((IEnumerable)state.GetType().GetProperty("WaiterQueue")!.GetValue(state)!);
            Assert.NotNull(registration);
            var timer = Assert.IsType<Timer>(registration.GetType().GetProperty("TimeoutTimer")!.GetValue(registration));
            var gate = state.GetType().GetProperty("SyncRoot")!.GetValue(state)!;
            var parked = registration.GetType().GetProperty("TimeoutParked")!;

            var backend = new DirectExecutionBackend(new ModuleManager());
            using (backend)
            {
                backend.AttachBlockedWaiter(0x705, waiter, 0);
                Assert.True(SpinWait.SpinUntil(() =>
                {
                    lock (gate) return (bool)parked.GetValue(registration)!;
                }, Limit));
                if (signal)
                    condition.Signal();
                if (grantMutex)
                    Assert.True(waiter.TryWake());
            }
            Assert.False(backend.GuestSessionLeaked);
            Assert.False((bool)parked.GetValue(registration)!);
            ctx[CpuRegister.Rdi] = cond;
            Assert.Equal(0, KernelPthreadCompatExports.PosixPthreadCondDestroy(ctx));
            // An already disposed timer cannot queue another callback.
            Assert.False(timer.Change(Timeout.Infinite, Timeout.Infinite));
            Assert.False(waiter.TryWake());
            var previousOwner = GuestThreadExecution.EnterGuestThread(0x706);
            try
            {
                condition.AcquireAndRelease();
            }
            finally
            {
                GuestThreadExecution.RestoreGuestThread(previousOwner);
            }
        }
        finally
        {
            GuestClockHold.Resume();
            GuestThreadExecution.RestoreImportCallFrame(frame);
            GuestThreadExecution.RestoreGuestThread(previousThread);
        }
    }

    [NativeX64Theory]
    [InlineData(0UL, false)]
    [InlineData(0x400900000UL, false)]
    [InlineData(0x400810100UL, true)]
    public unsafe void FailedImportHandoffAbandonsTimedCondition(ulong slot, bool canYield)
    {
        const ulong address = 0x4_0081_0000;
        using var backend = new DirectExecutionBackend(new ModuleManager());
        using var condition = new Condition(address, 4);
        var ctx = condition.CreateContext();
        var previousThread = GuestThreadExecution.EnterGuestThread(0x715);
        var frame = GuestThreadExecution.EnterImportCallFrame(0x10000, 0x20000, slot);
        var backendType = typeof(DirectExecutionBackend);
        string[] names = ["_activeExecutionBackend", "_activeCpuContext", "_activeGuestReturnSlotAddress",
            "_activeEntryReturnSentinelRip", "_activeGuestThreadYieldRequested", "_activeGuestThreadYieldReason"];
        var fields = names.Select(name => backendType.GetField(name, BindingFlags.NonPublic | BindingFlags.Static)!).ToArray();
        var previous = fields.Select(field => field.GetValue(null)).ToArray();
        GuestClockHold.Pause();
        try
        {
            object[] active = [backend, ctx, slot, 0x14000UL];
            for (var i = 0; i < active.Length; i++) fields[i].SetValue(null, active[i]);
            ctx[CpuRegister.Rdi] = address + 0x300;
            Assert.Equal(0, KernelPthreadCompatExports.PosixPthreadMutexLock(ctx));
            ctx[CpuRegister.Rdi] = address + 0x200;
            ctx[CpuRegister.Rsi] = address + 0x300;
            ctx[CpuRegister.Rdx] = 1000;
            Assert.Equal(0, KernelPthreadCompatExports.PthreadCondTimedwait(ctx));
            Assert.True(GuestThreadExecution.TryConsumeCurrentThreadBlock(out var reason, out var continuation,
                out var captured, out var key, out var waiter, out var deadline));
            Assert.Equal(slot != 0, captured);
            byte* pack = stackalloc byte[128];
            var yielded = backendType.GetMethod("YieldBlockedImport", BindingFlags.NonPublic | BindingFlags.Instance)!
                .Invoke(backend, [(nint)pack, 1L, 0x10000UL, "wait", reason, continuation, captured, key, waiter, deadline]);
            Assert.Equal(canYield, yielded);
            var owner = GuestThreadExecution.EnterGuestThread(0x716);
            try
            {
                condition.AcquireAndRelease();
                condition.Signal();
                condition.AcquireAndRelease();
            }
            finally { GuestThreadExecution.RestoreGuestThread(owner); }
            ctx[CpuRegister.Rdi] = address + 0x200;
            Assert.Equal(0, KernelPthreadCompatExports.PosixPthreadCondDestroy(ctx));
        }
        finally
        {
            GuestClockHold.Resume();
            for (var i = 0; i < fields.Length; i++) fields[i].SetValue(null, previous[i]);
            GuestThreadExecution.RestoreImportCallFrame(frame);
            GuestThreadExecution.RestoreGuestThread(previousThread);
        }
    }

    private static object GetConditionState(ulong address)
    {
        var states = (IDictionary)typeof(KernelPthreadCompatExports).GetField("_condStates",
            BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        return states[address]!;
    }

    private static object GetConditionGate(ulong address)
    {
        var state = GetConditionState(address);
        return state.GetType().GetProperty("SyncRoot")!.GetValue(state)!;
    }

    private static long ClockNanoseconds(int clock)
    {
        KernelRuntimeCompatExports.GetClockTime(clock, out var seconds, out var nanoseconds);
        return seconds * 1_000_000_000 + nanoseconds;
    }

    private sealed class Condition : IDisposable
    {
        private readonly CpuContext _context;
        private readonly ulong _cond;
        private readonly ulong _mutex;
        private readonly ulong _deadline;
        private readonly int _clock;
        public TaskCompletionSource Locked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Condition(ulong address, int clock)
        {
            _clock = clock;
            _context = new CpuContext(new FakeCpuMemory(address, 0x4000), Generation.Gen5);
            _cond = address + 0x200;
            _mutex = address + 0x300;
            _deadline = address + 0x400;
            var attr = address + 0x100;
            _context[CpuRegister.Rdi] = attr;
            Assert.Equal(0, KernelPthreadCompatExports.PosixPthreadCondattrInit(_context));
            _context[CpuRegister.Rsi] = (ulong)clock;
            Assert.Equal(0, KernelPthreadCompatExports.PosixPthreadCondattrSetclock(_context));
            _context[CpuRegister.Rdi] = _cond;
            _context[CpuRegister.Rsi] = attr;
            Assert.Equal(0, KernelPthreadCompatExports.PosixPthreadCondInit(_context));
            _context[CpuRegister.Rdi] = attr;
            Assert.Equal(0, KernelPthreadCompatExports.PosixPthreadCondattrDestroy(_context));
            _context[CpuRegister.Rdi] = _mutex;
            _context[CpuRegister.Rsi] = 0;
            Assert.Equal(0, KernelPthreadCompatExports.PosixPthreadMutexInit(_context));
        }

        public (int Result, long End) Wait(bool cooperative, bool relative, uint timeoutUsec)
        {
            var ctx = new CpuContext(_context.Memory, Generation.Gen5);
            var thread = GuestThreadExecution.EnterGuestThread(_cond);
            var frame = cooperative ? GuestThreadExecution.EnterImportCallFrame(0x10000, 0x20000, 0x30000) : default;
            try
            {
                ctx[CpuRegister.Rdi] = _mutex;
                Assert.Equal(0, KernelPthreadCompatExports.PosixPthreadMutexLock(ctx));
                Locked.SetResult();
                var deadline = ClockNanoseconds(_clock) + timeoutUsec * 1000L;
                Assert.True(ctx.TryWriteUInt64(_deadline, (ulong)(deadline / 1_000_000_000)));
                Assert.True(ctx.TryWriteUInt64(_deadline + 8, (ulong)(deadline % 1_000_000_000)));
                ctx[CpuRegister.Rdi] = _cond;
                ctx[CpuRegister.Rsi] = _mutex;
                ctx[CpuRegister.Rdx] = relative ? timeoutUsec : _deadline;
                var result = relative ? KernelPthreadCompatExports.PthreadCondTimedwait(ctx)
                    : KernelPthreadCompatExports.PosixPthreadCondTimedwait(ctx);
                if (cooperative)
                {
                    Assert.Equal(0, result);
                    Assert.True(GuestThreadExecution.TryConsumeCurrentThreadBlock(out _, out _, out var continuation,
                        out _, out var waiter, out _));
                    Assert.True(continuation);
                    Assert.NotNull(waiter);
                    Assert.True(SpinWait.SpinUntil(waiter.TryWake, Limit));
                    result = waiter.Resume();
                }

                var end = ClockNanoseconds(_clock);
                ctx[CpuRegister.Rdi] = _mutex;
                Assert.Equal(0, KernelPthreadCompatExports.PosixPthreadMutexUnlock(ctx));
                return (result, end);
            }
            finally
            {
                if (cooperative)
                    GuestThreadExecution.RestoreImportCallFrame(frame);
                GuestThreadExecution.RestoreGuestThread(thread);
            }
        }

        public CpuContext CreateContext() => new(_context.Memory, Generation.Gen5);

        public IGuestThreadBlockWaiter StageRelativeWait(uint timeoutUsec)
        {
            var ctx = CreateContext();
            ctx[CpuRegister.Rdi] = _mutex;
            Assert.Equal(0, KernelPthreadCompatExports.PosixPthreadMutexLock(ctx));
            ctx[CpuRegister.Rdi] = _cond;
            ctx[CpuRegister.Rsi] = _mutex;
            ctx[CpuRegister.Rdx] = timeoutUsec;
            Assert.Equal(0, KernelPthreadCompatExports.PthreadCondTimedwait(ctx));
            Assert.True(GuestThreadExecution.TryConsumeCurrentThreadBlock(out _, out _, out var captured, out _, out var waiter, out _));
            Assert.True(captured);
            return Assert.IsAssignableFrom<IGuestThreadBlockWaiter>(waiter);
        }

        public void AcquireAndRelease()
        {
            _context[CpuRegister.Rdi] = _mutex;
            Assert.True(SpinWait.SpinUntil(() => KernelPthreadCompatExports.PosixPthreadMutexTrylock(_context) == 0, Limit));
            Assert.Equal(0, KernelPthreadCompatExports.PosixPthreadMutexUnlock(_context));
        }

        public void Signal()
        {
            _context[CpuRegister.Rdi] = _cond;
            Assert.Equal(0, KernelPthreadCompatExports.PosixPthreadCondSignal(_context));
        }

        public void Dispose()
        {
            _context[CpuRegister.Rdi] = _cond;
            KernelPthreadCompatExports.PosixPthreadCondDestroy(_context);
            _context[CpuRegister.Rdi] = _mutex;
            KernelPthreadCompatExports.PosixPthreadMutexDestroy(_context);
        }
    }
}
