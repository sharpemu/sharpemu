// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections;
using System.Diagnostics;
using System.Reflection;
using SharpEmu.HLE;
using Xunit;
using Equeue = SharpEmu.Libs.Kernel.KernelEventQueueCompatExports;
using Runtime = SharpEmu.Libs.Kernel.KernelRuntimeCompatExports;

namespace SharpEmu.Libs.Tests.Kernel;

[Collection(GuestClockHoldCollection.Name)]
public sealed class KernelClockOverlapTests
{
    private const ulong Base = 0x6_5100_0000;
    private const int TimedOut = (int)OrbisGen2Result.ORBIS_GEN2_ERROR_TIMED_OUT;

    [Fact]
    public void ConcurrentHoldersPublishOneOuterGenerationPair()
    {
        var before = GuestClockHold.Generation;
        var clocks = new long[4];
        using var allPaused = new CountdownEvent(clocks.Length);
        using var release = new ManualResetEventSlim();
        var holders = Enumerable.Range(0, clocks.Length).Select(index => new Thread(() =>
        {
            GuestClockHold.Pause();
            try
            {
                clocks[index] = GuestClockHold.GuestStopwatchTicks();
                allPaused.Signal();
                release.Wait();
            }
            finally { GuestClockHold.Resume(); }
        }) { IsBackground = true }).ToArray();

        foreach (var thread in holders) thread.Start();
        try
        {
            Assert.True(allPaused.Wait(TimeSpan.FromSeconds(5)));
            Assert.Equal(unchecked(before + 1), GuestClockHold.Generation);
            Assert.All(clocks, clock => Assert.Equal(GuestClockHold.GuestStopwatchTicks(), clock));
        }
        finally
        {
            release.Set();
            foreach (var thread in holders) Assert.True(thread.Join(5000));
        }
        Assert.Equal(unchecked(before + 2), GuestClockHold.Generation);
    }

    [Theory]
    [InlineData(Generation.Gen4, 500_000)]
    [InlineData(Generation.Gen5, 20_000_000)]
    public void HeldTimerFiresOnceAfterItsGuestInterval(Generation generation, int nanoseconds)
    {
        var ctx = new CpuContext(new FakeCpuMemory(Base, 4096), generation);
        var handle = KernelWaitParityTests.CreateQueue(ctx);
        GuestClockHold.Pause();
        var start = GuestClockHold.GuestStopwatchTicks();
        try
        {
            KernelWaitParityTests.ArmTimer(ctx, handle, 7, (ulong)nanoseconds);
            Thread.Sleep(80);
            KernelWaitParityTests.SetWait(ctx, handle, Base + 128, Base + 256, 0);
            Assert.Equal(TimedOut, Equeue.KernelWaitEqueue(ctx));
            GuestClockHold.Resume();
            Assert.True(SpinWait.SpinUntil(() => Equeue.KernelWaitEqueue(ctx) == 0, 1000));
            Assert.True(Stopwatch.GetElapsedTime(start, GuestClockHold.GuestStopwatchTicks()).TotalNanoseconds >= nanoseconds);
            Assert.True(ctx.TryReadUInt64(Base + 128, out var id));
            Assert.Equal(7UL, id);
            Assert.Equal(TimedOut, Equeue.KernelWaitEqueue(ctx));
        }
        finally
        {
            if (GuestClockHold.Paused) GuestClockHold.Resume();
            ctx[CpuRegister.Rdi] = handle;
            Equeue.KernelDeleteEqueue(ctx);
        }
    }

    [Fact]
    public void HeldShortTimerRearmsWithoutAThreadPoolWorker()
    {
        var ctx = new CpuContext(new FakeCpuMemory(Base, 4096), Generation.Gen5);
        var handle = KernelWaitParityTests.CreateQueue(ctx);
        using var pool = new ThreadPoolSaturation();

        GuestClockHold.Pause();
        try
        {
            Assert.True(pool.WaitUntilSaturated(TimeSpan.FromSeconds(5)));
            KernelWaitParityTests.ArmTimer(ctx, handle, 11, 500_000);
            Thread.Sleep(80);
            GuestClockHold.Resume();
            KernelWaitParityTests.SetWait(ctx, handle, Base + 128, Base + 256, 0);
            // With every pool worker busy, only the timer thread can deliver the re-armed timer.
            Assert.True(SpinWait.SpinUntil(() => Equeue.KernelWaitEqueue(ctx) == 0, 300));
        }
        finally
        {
            pool.Dispose();
            if (GuestClockHold.Paused) GuestClockHold.Resume();
            ctx[CpuRegister.Rdi] = handle;
            Equeue.KernelDeleteEqueue(ctx);
        }
    }

    [Fact]
    public void HrTimerFiresOnTimeWhileTheThreadPoolIsSaturated()
    {
        var ctx = new CpuContext(new FakeCpuMemory(Base, 4096), Generation.Gen5);
        var handle = KernelWaitParityTests.CreateQueue(ctx);
        using var pool = new ThreadPoolSaturation();

        try
        {
            Assert.True(pool.WaitUntilSaturated(TimeSpan.FromSeconds(5)));
            var start = Stopwatch.GetTimestamp();
            KernelWaitParityTests.ArmTimer(ctx, handle, 13, 20_000_000);
            KernelWaitParityTests.SetWait(ctx, handle, Base + 128, Base + 256, 0);
            // The pool cannot run anything now; the timer thread must deliver a 20 ms timer.
            Assert.True(SpinWait.SpinUntil(() => Equeue.KernelWaitEqueue(ctx) == 0, 2000));
            var elapsed = Stopwatch.GetElapsedTime(start);
            Assert.True(elapsed >= TimeSpan.FromMilliseconds(15), elapsed.ToString());
            Assert.True(elapsed < TimeSpan.FromMilliseconds(1500), elapsed.ToString());
        }
        finally
        {
            pool.Dispose();
            ctx[CpuRegister.Rdi] = handle;
            Equeue.KernelDeleteEqueue(ctx);
        }
    }

    [Fact]
    public void SubmillisecondTimerKeepsItsPrecisionArmAcrossAClockHold()
    {
        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
        var ctx = new CpuContext(new FakeCpuMemory(Base, 4096), Generation.Gen5);
        var handle = KernelWaitParityTests.CreateQueue(ctx);
        var gate = typeof(Equeue).GetField("_eventQueueGate", flags)!.GetValue(null)!;
        var timers = (IDictionary)typeof(Equeue).GetField("_hrTimers", flags)!.GetValue(null)!;
        GuestClockHold.Pause();
        try
        {
            lock (gate)
            {
                KernelWaitParityTests.ArmTimer(ctx, handle, 7, 500_000);
                var timer = timers[(handle, 7)]!;
                // Run the initial callback while the guest clock is frozen. Its continuation
                // must retain precision independently of the host's scheduling quantum.
                typeof(Equeue).GetMethod("FireHrTimer", flags)!.Invoke(null, [timer]);
                Assert.NotNull(timer.GetType().GetProperty("Timer")!.GetValue(timer));
                ctx[CpuRegister.Rdi] = handle;
                ctx[CpuRegister.Rsi] = 7;
                Assert.Equal(0, Equeue.KernelDeleteHrTimerEvent(ctx));
            }
        }
        finally
        {
            GuestClockHold.Resume();
            ctx[CpuRegister.Rdi] = handle;
            Equeue.KernelDeleteEqueue(ctx);
        }
    }

    [Fact]
    public void ReplacedHeldTimerCannotPublishTheOldEvent()
    {
        var ctx = new CpuContext(new FakeCpuMemory(Base, 4096), Generation.Gen5);
        var handle = KernelWaitParityTests.CreateQueue(ctx);
        GuestClockHold.Pause();
        try
        {
            KernelWaitParityTests.ArmTimer(ctx, handle, 9, 500_000);
            Thread.Sleep(40);
            ctx[CpuRegister.Rdi] = handle;
            ctx[CpuRegister.Rsi] = 9;
            Assert.Equal(0, Equeue.KernelDeleteHrTimerEvent(ctx));
            KernelWaitParityTests.ArmTimer(ctx, handle, 9, 40_000_000);
            var start = GuestClockHold.GuestStopwatchTicks();
            GuestClockHold.Resume();
            KernelWaitParityTests.SetWait(ctx, handle, Base + 128, Base + 256, 0);
            Assert.True(SpinWait.SpinUntil(() => Equeue.KernelWaitEqueue(ctx) == 0, 1000));
            Assert.True(Stopwatch.GetElapsedTime(start, GuestClockHold.GuestStopwatchTicks()) >= TimeSpan.FromMilliseconds(40));
            Assert.Equal(TimedOut, Equeue.KernelWaitEqueue(ctx));
        }
        finally
        {
            if (GuestClockHold.Paused) GuestClockHold.Resume();
            ctx[CpuRegister.Rdi] = handle;
            Equeue.KernelDeleteEqueue(ctx);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void NanosleepCompletesItsIntervalAndClearsTheRemainder(bool held, bool posix)
    {
        const ulong request = Base + 128, remainder = Base + 256;
        var ctx = new CpuContext(new FakeCpuMemory(Base, 4096), Generation.Gen5);
        Assert.True(ctx.TryWriteUInt64(request, 0));
        Assert.True(ctx.TryWriteUInt64(request + 8, 35_000_000));
        Assert.True(ctx.TryWriteUInt64(remainder, ulong.MaxValue));
        Assert.True(ctx.TryWriteUInt64(remainder + 8, ulong.MaxValue));
        ctx[CpuRegister.Rdi] = request;
        ctx[CpuRegister.Rsi] = remainder;
        long start = 0, end = 0;
        var result = -1;
        var worker = new Thread(() =>
        {
            start = GuestClockHold.GuestStopwatchTicks();
            result = posix ? Runtime.PosixNanosleep(ctx) : Runtime.KernelNanosleep(ctx);
            end = GuestClockHold.GuestStopwatchTicks();
        }) { IsBackground = true };
        if (held) GuestClockHold.Pause();
        try
        {
            worker.Start();
            if (held)
            {
                Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref start) != 0, 1000));
                Assert.False(worker.Join(80));
            }
        }
        finally { if (held) GuestClockHold.Resume(); }
        Assert.True(worker.Join(1000));
        Assert.Equal(0, result);
        Assert.True(ctx.TryReadUInt64(remainder, out var seconds));
        Assert.True(ctx.TryReadUInt64(remainder + 8, out var nanoseconds));
        Assert.Equal((0UL, 0UL), (seconds, nanoseconds));
        Assert.True(Stopwatch.GetElapsedTime(start, end) >= TimeSpan.FromMilliseconds(held ? 35 : 30));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HoldEndingBeforeOriginalHostDeadlineStillExtendsWait(bool sleep)
    {
        var ctx = new CpuContext(new FakeCpuMemory(Base, 4096), Generation.Gen5);
        var handle = KernelWaitParityTests.CreateQueue(ctx);
        KernelWaitParityTests.SetWait(ctx, handle, Base + 128, Base + 256, 250_000);
        long begin = 0, end = 0;
        int result = -1;
        var worker = new Thread(() =>
        {
            begin = GuestClockHold.GuestStopwatchTicks();
            if (sleep)
            {
                ctx[CpuRegister.Rdi] = 250_000;
                result = Runtime.KernelUsleep(ctx);
            }
            else
            {
                result = Equeue.KernelWaitEqueue(ctx);
            }
            end = GuestClockHold.GuestStopwatchTicks();
        }) { IsBackground = true };
        try
        {
            worker.Start();
            Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref begin) != 0, 1000));
            Thread.Sleep(40);
            GuestClockHold.Pause();
            try { Thread.Sleep(90); }
            finally { GuestClockHold.Resume(); }
            Assert.True(worker.Join(1500));
            Assert.Equal(sleep ? 0 : TimedOut, result);
            Assert.True(Stopwatch.GetElapsedTime(begin, end) >= TimeSpan.FromMilliseconds(250));
        }
        finally
        {
            worker.Join(1500);
            ctx[CpuRegister.Rdi] = handle;
            Equeue.KernelDeleteEqueue(ctx);
        }
    }

    // Occupies every thread-pool worker until disposed. Disposal waits for all queued items to
    // leave: disposing the events while a late item still waits on them crashes the test host.
    private sealed class ThreadPoolSaturation : IDisposable
    {
        private readonly ManualResetEventSlim _release = new();
        private readonly CountdownEvent _started;
        private readonly CountdownEvent _finished;
        private bool _disposed;

        public ThreadPoolSaturation()
        {
            ThreadPool.GetMinThreads(out var minimum, out _);
            var count = minimum + 8;
            _started = new CountdownEvent(minimum);
            _finished = new CountdownEvent(count);
            for (var i = 0; i < count; i++)
            {
                ThreadPool.UnsafeQueueUserWorkItem(_ =>
                {
                    try
                    {
                        // Two items can both see a count of one; only the first may take it.
                        try { _started.Signal(); } catch (InvalidOperationException) { }
                        _release.Wait();
                    }
                    finally { _finished.Signal(); }
                }, (object?)null, preferLocal: false);
            }
        }

        public bool WaitUntilSaturated(TimeSpan timeout) => _started.Wait(timeout);

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _release.Set();
            _finished.Wait();
            _release.Dispose();
            _started.Dispose();
            _finished.Dispose();
        }
    }
}
