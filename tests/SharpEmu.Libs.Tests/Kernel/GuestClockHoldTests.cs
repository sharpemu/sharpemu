// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Diagnostics;
using System.Runtime.CompilerServices;
using SharpEmu.HLE;
using SharpEmu.Libs.Kernel;
using Xunit;

namespace SharpEmu.Libs.Tests.Kernel;

// The guest clock is one state for the whole test process. The tests that hold it or measure it run alone, so no hold
// overlaps a measurement. The kernel registers its time stamp counter as the clock's source when the test assembly
// loads, as a boot does at load: the clock takes a new source only before its first hold, and a test or shader build
// that held it first would leave the guest TSC on the stopwatch for the rest of the run.
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class GuestClockHoldCollection
{
    public const string Name = "GuestClockHold";

    [ModuleInitializer]
    internal static void RegisterTheKernelClockSource() =>
        RuntimeHelpers.RunClassConstructor(typeof(KernelRuntimeCompatExports).TypeHandle);

    internal static void HoldAgainAfterGuestTime(object gate, TimeSpan interval)
    {
        var limit = TimeSpan.FromSeconds(5);
        var start = GuestClockHold.GuestStopwatchTicks();
        var release = new Thread(() =>
        {
            GuestClockHold.Resume();
            SpinWait.SpinUntil(() => Stopwatch.GetElapsedTime(start, GuestClockHold.GuestStopwatchTicks()) >= interval, limit);
            GuestClockHold.Pause();
        }) { IsBackground = true };
        bool heldAgain;
        lock (gate)
        {
            release.Start();
            heldAgain = release.Join(limit);
        }
        Assert.True(release.Join(limit));
        Assert.True(heldAgain, "Clock release blocked on the timer's gate.");
        Assert.True(GuestClockHold.Paused);
        Assert.True(Stopwatch.GetElapsedTime(start, GuestClockHold.GuestStopwatchTicks()) >= interval);
    }
}

// The guest clock stands still while held: the TSC and the Stopwatch-based clocks keep their value through a hold, move on
// after it as if no time had passed, never go backwards, and nested holds share one pause.
[Collection(GuestClockHoldCollection.Name)]
public sealed class GuestClockHoldTests
{
    [Fact]
    public void AHeldClockStandsStillAndResumesWithoutTheHeldTime()
    {
        var beforeTsc = GuestClockHold.GuestTsc();
        var beforeTicks = GuestClockHold.GuestStopwatchTicks();
        GuestClockHold.Pause();
        ulong pausedTsc;
        long pausedTicks;
        try
        {
            Assert.True(GuestClockHold.Paused);
            pausedTsc = GuestClockHold.GuestTsc();
            pausedTicks = GuestClockHold.GuestStopwatchTicks();
            Thread.Sleep(60);
            Assert.Equal(pausedTsc, GuestClockHold.GuestTsc());
            Assert.Equal(pausedTicks, GuestClockHold.GuestStopwatchTicks());
        }
        finally
        {
            GuestClockHold.Resume();
        }

        var afterTicks = GuestClockHold.GuestStopwatchTicks();
        Assert.True(GuestClockHold.GuestTsc() >= pausedTsc);
        Assert.True(afterTicks >= pausedTicks);
        Assert.True(pausedTicks >= beforeTicks);
        Assert.True(pausedTsc >= beforeTsc);
        // The 60 ms of the hold did not pass on the guest clock.
        Assert.True(afterTicks - beforeTicks < Stopwatch.Frequency * 50 / 1000,
            $"guest time moved {(afterTicks - beforeTicks) * 1000.0 / Stopwatch.Frequency:F1} ms across a 60 ms hold");
    }

    [Fact]
    public void NestedHoldsShareOnePause()
    {
        if (!GuestClockHold.CompileHolds) return;
        using (GuestClockHold.Scope.Begin())
        {
            var held = GuestClockHold.GuestStopwatchTicks();
            using (GuestClockHold.Scope.Begin())
            {
                Thread.Sleep(10);
            }

            Assert.True(GuestClockHold.Paused);
            Thread.Sleep(10);
            Assert.Equal(held, GuestClockHold.GuestStopwatchTicks());
        }
    }

    [Fact]
    public void ASleepAHoldOverlapsLastsItsGuestTime()
    {
        var start = GuestClockHold.GuestStopwatchTicks();
        var generation = GuestClockHold.Generation;
        var duration = Stopwatch.Frequency * 20 / 1000;
        var released = new ManualResetEventSlim();
        var sleeper = new Thread(() =>
        {
            GuestClockHold.FinishSleep(start, generation, duration);
            released.Set();
        });
        GuestClockHold.Pause();
        try
        {
            sleeper.Start();
            // The sleep cannot end while the guest clock stands still.
            Assert.False(released.Wait(80));
        }
        finally
        {
            GuestClockHold.Resume();
        }

        Assert.True(released.Wait(5000));
        Assert.True(GuestClockHold.GuestStopwatchTicks() - start >= duration);
    }

    [Fact]
    public void ASleepNoHoldOverlapsReturnsAtOnce()
    {
        var watch = Stopwatch.StartNew();
        GuestClockHold.FinishSleep(GuestClockHold.GuestStopwatchTicks(), GuestClockHold.Generation, Stopwatch.Frequency);
        Assert.True(watch.ElapsedMilliseconds < 500);
    }

    // Both holds keep a long sleep through a compile longer than the stall's cap. The stall lets it go at its cap, counted
    // from the end of the host sleep, and reports it as alone; the clock hold keeps it until its guest time has passed
    // after the compile. The sleep returns at the later of the two, about 630 ms here, not at the clock hold's end plus
    // the stall's cap again (about 930 ms), which one hold after the other in full would give.
    [Fact]
    public void ALongSleepBothHoldsReturnsWhenTheLaterOfTheTwoLetsItGo()
    {
        if (!GuestClockHold.CompileHolds) return;
        var reports = new List<bool>();
        var stall = new HostCompileStall(TimeSpan.FromMilliseconds(20), TimeSpan.FromSeconds(2), enabled: true,
            held => { lock (reports) reports.Add(held); }, maxHold: TimeSpan.FromMilliseconds(300));
        var elapsed = SleepThroughCompile(stall, clockHold: true, TimeSpan.FromMilliseconds(600), TimeSpan.FromMilliseconds(30));
        Assert.InRange(elapsed.TotalMilliseconds, 600, 880);
        Assert.Equal(new[] { true, false }, reports);
    }

    // The stall alone, as with SHARPEMU_PAUSE_ON_COMPILE=0, where no compile holds the guest clock: the sleep returns when
    // the stall lets it go, its 150 ms grace after the compile's 200 ms, and the clock hold adds nothing.
    [Fact]
    public void ALongSleepOnlyTheStallHoldsReturnsWhenTheStallLetsItGo()
    {
        var stall = new HostCompileStall(TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(150), enabled: true);
        var elapsed = SleepThroughCompile(stall, clockHold: false, TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(30));
        Assert.InRange(elapsed.TotalMilliseconds, 330, 600);
    }

    // The clock hold alone, as with SHARPEMU_HOLD_SLEEPS_DURING_COMPILES=0: the sleep lasts its 30 ms of guest time, so it
    // returns that long after the compile's 200 ms, and the stall holds and reports nothing.
    [Fact]
    public void ALongSleepOnlyTheClockHoldKeepsLastsItsGuestTime()
    {
        if (!GuestClockHold.CompileHolds) return;
        var reports = new List<bool>();
        var stall = new HostCompileStall(TimeSpan.FromMilliseconds(20), TimeSpan.FromSeconds(2), enabled: false,
            held => { lock (reports) reports.Add(held); });
        var elapsed = SleepThroughCompile(stall, clockHold: true, TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(30));
        Assert.InRange(elapsed.TotalMilliseconds, 220, 450);
        Assert.Empty(reports);
    }

    // A sleep that begins while the guest clock is held and whose hold ends while the stall still keeps it lasts its guest
    // time all the same: the stall lets it go at its cap 10 ms after the compile, and the sleep then waits the rest of its
    // 40 ms of guest time instead of returning as soon as the clock runs again.
    [Fact]
    public void ASleepThatBeginsHeldLastsItsGuestTimeWhenTheHoldEndsInTheStall()
    {
        if (!GuestClockHold.CompileHolds) return;
        var stall = new HostCompileStall(TimeSpan.FromMilliseconds(20), TimeSpan.FromSeconds(2), enabled: true,
            maxHold: TimeSpan.FromMilliseconds(200));
        var sleep = TimeSpan.FromMilliseconds(40);
        var duration = sleep.Ticks * Stopwatch.Frequency / TimeSpan.TicksPerSecond;
        using var compiling = new ManualResetEventSlim();
        using var slept = new ManualResetEventSlim();
        var compiler = new Thread(() =>
        {
            using (stall.Begin())
            {
                using (GuestClockHold.Scope.Begin())
                {
                    compiling.Set();
                    // The host sleep has ended: the hold ends 10 ms before the stall's cap lets the sleep go.
                    slept.Wait(5000);
                    Thread.Sleep(190);
                }
            }
        });
        compiler.Start();
        Assert.True(compiling.Wait(5000));
        var start = GuestClockHold.GuestStopwatchTicks();
        var generation = GuestClockHold.Generation;
        Thread.Sleep(sleep);
        slept.Set();
        GuestClockHold.FinishSleep(stall, sleep, start, generation, duration);
        Assert.True(GuestClockHold.GuestStopwatchTicks() - start >= duration);
        compiler.Join();
    }

    // A guest sleep as the kernel ends it (GuestClockHold.FinishSleep with the stall) through a compile that starts with
    // it: under the stall's scope, and under the guest clock hold too when clockHold. The compiler thread is running before
    // the sleep begins, so its start-up is not part of the sleep. Returns how long the sleep took; with the clock hold, it
    // has also lasted its guest time.
    private static TimeSpan SleepThroughCompile(HostCompileStall stall, bool clockHold, TimeSpan compile, TimeSpan sleep)
    {
        using var go = new ManualResetEventSlim();
        using var compiling = new ManualResetEventSlim();
        var compiler = new Thread(() =>
        {
            go.Wait();
            using (clockHold ? GuestClockHold.Scope.Begin() : default)
            using (stall.Begin())
            {
                compiling.Set();
                Thread.Sleep(compile);
            }
        });
        compiler.Start();
        var duration = sleep.Ticks * Stopwatch.Frequency / TimeSpan.TicksPerSecond;
        var watch = Stopwatch.StartNew();
        var start = GuestClockHold.GuestStopwatchTicks();
        var generation = GuestClockHold.Generation;
        go.Set();
        Assert.True(compiling.Wait(5000));
        Thread.Sleep(sleep);
        GuestClockHold.FinishSleep(stall, sleep, start, generation, duration);
        var elapsed = watch.Elapsed;
        if (clockHold) Assert.True(GuestClockHold.GuestStopwatchTicks() - start >= duration);
        compiler.Join();
        return elapsed;
    }
}
