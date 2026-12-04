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
            var states = (IDictionary)typeof(KernelPthreadCompatExports).GetField("_condStates",
                BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
            var state = states[cond]!;
            var registration = Assert.Single((IEnumerable)state.GetType().GetProperty("WaiterQueue")!.GetValue(state)!);
            Assert.NotNull(registration);
            var timer = Assert.IsType<Timer>(registration.GetType().GetProperty("TimeoutTimer")!.GetValue(registration));

            var backend = new DirectExecutionBackend(new ModuleManager());
            using (backend)
            {
                backend.AttachBlockedWaiter(0x705, waiter, 0);
                if (signal)
                    condition.Signal();
                if (grantMutex)
                    Assert.True(waiter.TryWake());
            }
            Assert.False(backend.GuestSessionLeaked);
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
