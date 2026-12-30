// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Diagnostics;
using SharpEmu.HLE;
using Xunit;

namespace SharpEmu.Libs.Tests.HLE;

// A long guest sleep does not return while the host compiles a pipeline a frame waits for, nor within the grace after;
// short sleeps, sleeps with no stall, and a disabled gate return at once.
public sealed class HostCompileStallTests
{
    private static readonly TimeSpan LongSleep = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan Grace = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan Quick = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan MinimumWait = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan JoinGap = TimeSpan.FromMilliseconds(50);

    [Fact]
    public void ALongSleepWithNoStallReturnsAtOnce()
    {
        var reports = new List<bool>();
        var stall = new HostCompileStall(LongSleep, Grace, enabled: true, held => reports.Add(held));
        stall.HoldLongSleep(TimeSpan.FromSeconds(1));
        Assert.Empty(reports);
    }

    [Fact]
    public void AShortSleepDuringAStallReturnsAtOnce()
    {
        var reports = new List<bool>();
        var stall = new HostCompileStall(LongSleep, Grace, enabled: true, held => reports.Add(held));
        using var compile = stall.Begin();
        stall.HoldLongSleep(TimeSpan.FromMilliseconds(10));
        Assert.Empty(reports);
    }

    [Fact]
    public void ADisabledGateDoesNotHoldALongSleep()
    {
        var reports = new List<bool>();
        var stall = new HostCompileStall(LongSleep, Grace, enabled: false, held => reports.Add(held));
        using var compile = stall.Begin();
        stall.HoldLongSleep(TimeSpan.FromSeconds(1));
        Assert.Empty(reports);
    }

    [Fact]
    public void AnActiveWaitHoldsFramesFromItsStart()
    {
        var stall = new HostCompileStall(LongSleep, Grace, enabled: true);
        Assert.False(stall.HeldFramesRecently(out _));

        using var compile = stall.Begin();
        Thread.Sleep(20);
        Assert.True(stall.HeldFramesRecently(out var elapsed));
        Assert.True(elapsed >= TimeSpan.FromMilliseconds(10), $"elapsed {elapsed.TotalMilliseconds} ms");
    }

    [Fact]
    public void FramesCountAsHeldThroughTheGapsOfAStall()
    {
        var stall = new HostCompileStall(LongSleep, Grace, enabled: true);
        Assert.False(stall.HeldFramesRecently(out _));

        stall.Begin().Dispose();
        Assert.True(stall.HeldFramesRecently(out _));

        Thread.Sleep(Grace + TimeSpan.FromMilliseconds(50));
        Assert.False(stall.HeldFramesRecently(out _));
    }

    [Fact]
    public void ADisabledGateHoldsNoFrames()
    {
        var stall = new HostCompileStall(LongSleep, Grace, enabled: false);
        using var compile = stall.Begin();
        Assert.False(stall.HeldFramesRecently(out _));
    }

    [Fact]
    public void ALongSleepReturnsOnlyAfterTheStallAndItsGrace()
    {
        var stall = new HostCompileStall(LongSleep, Grace, enabled: true);
        var compile = stall.Begin();
        var (sleeper, returned) = StartSleeper(stall);

        Thread.Sleep(200);
        Assert.True(sleeper.IsAlive);
        var ended = Stopwatch.GetTimestamp();
        compile.Dispose();

        Assert.True(sleeper.Join(TimeSpan.FromSeconds(5)));
        var held = Stopwatch.GetElapsedTime(ended, returned());
        Assert.True(held >= Grace - TimeSpan.FromMilliseconds(10), $"returned {held.TotalMilliseconds} ms after the stall");
    }

    [Fact]
    public void OverlappingStallsHoldUntilTheLastEnds()
    {
        var stall = new HostCompileStall(LongSleep, Grace, enabled: true);
        var first = stall.Begin();
        var second = stall.Begin();
        var (sleeper, _) = StartSleeper(stall);

        first.Dispose();
        Thread.Sleep(Grace + Quick);
        Assert.True(sleeper.IsAlive);
        second.Dispose();
        Assert.True(sleeper.Join(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void HeldSleepsAreReportedOnceWhenTheFirstIsHeldAndTheLastReturns()
    {
        var reports = new List<bool>();
        var stall = new HostCompileStall(LongSleep, Grace, enabled: true, held => reports.Add(held));
        stall.HoldLongSleep(TimeSpan.FromSeconds(1));
        Assert.Empty(reports);

        var compile = stall.Begin();
        var (first, _) = StartSleeper(stall);
        var (second, _) = StartSleeper(stall);
        foreach (var sleeper in new[] { first, second })
        {
            Assert.True(SpinWait.SpinUntil(() => (sleeper.ThreadState & System.Threading.ThreadState.WaitSleepJoin) != 0, TimeSpan.FromSeconds(30)));
        }

        compile.Dispose();
        Assert.True(first.Join(TimeSpan.FromSeconds(5)));
        Assert.True(second.Join(TimeSpan.FromSeconds(5)));

        Assert.Equal([true, false], reports);
    }

    [Fact]
    public void AWaitForTheRenderThreadHoldsALongSleepWithoutReportingACompile()
    {
        var reports = new List<bool>();
        var stall = new HostCompileStall(LongSleep, Grace, enabled: true, held => reports.Add(held));
        var catchUp = stall.BeginCatchUp();
        var (sleeper, _) = StartSleeper(stall);

        Thread.Sleep(Quick);
        Assert.True(sleeper.IsAlive);
        catchUp.Dispose();
        Assert.True(sleeper.Join(TimeSpan.FromSeconds(5)));
        Assert.Empty(reports);
    }

    [Fact]
    public void ACompileThatStartsDuringAHoldIsReported()
    {
        var reports = new List<bool>();
        var stall = new HostCompileStall(LongSleep, Grace, enabled: true, held => reports.Add(held), Quick);
        using (stall.BeginCatchUp())
        {
            Thread.Sleep(Quick * 2);
            var (sleeper, _) = StartSleeper(stall);
            Assert.True(SpinWait.SpinUntil(() => (sleeper.ThreadState & System.Threading.ThreadState.WaitSleepJoin) != 0, TimeSpan.FromSeconds(30)));
            using (stall.Begin())
            {
                Assert.True(SpinWait.SpinUntil(() => reports.Count == 1, TimeSpan.FromSeconds(30)));
            }

            Assert.True(sleeper.IsAlive);
        }

        Assert.True(SpinWait.SpinUntil(() => reports.Count == 2, TimeSpan.FromSeconds(30)));
        Assert.Equal([true, false], reports);
    }

    [Theory]
    [InlineData(HostCompileStallLog.HeldLine, true)]
    [InlineData("[12:00:00] " + HostCompileStallLog.ReleasedLine, false)]
    public void TheLauncherReadsTheHeldState(string line, bool held)
    {
        Assert.True(HostCompileStallLog.TryParse(line, out var parsed));
        Assert.Equal(held, parsed);
        Assert.False(HostCompileStallLog.TryParse("[KERNEL][INFO] something else", out _));
    }

    // A thread in a one-second sleep, started once it is about to sleep, and when its sleep returned.
    private static (Thread Sleeper, Func<long> Returned) StartSleeper(HostCompileStall stall)
    {
        var started = new ManualResetEventSlim();
        long returned = 0;
        var sleeper = new Thread(() =>
        {
            started.Set();
            stall.HoldLongSleep(TimeSpan.FromSeconds(1));
            Volatile.Write(ref returned, Stopwatch.GetTimestamp());
        }) { IsBackground = true };
        sleeper.Start();
        Assert.True(started.Wait(TimeSpan.FromSeconds(5)));
        return (sleeper, () => Volatile.Read(ref returned));
    }

    // A pipeline loaded from the host's cache keeps its frame for milliseconds: neither the wait nor the grace after it
    // holds a sleep.
    [Fact]
    public void AWaitShorterThanTheMinimumHoldsNothing()
    {
        var reports = new List<bool>();
        var stall = new HostCompileStall(LongSleep, Grace, enabled: true, held => reports.Add(held), TimeSpan.FromSeconds(30));
        using (stall.Begin())
        {
            stall.HoldLongSleep(TimeSpan.FromSeconds(1));
        }

        stall.HoldLongSleep(TimeSpan.FromSeconds(1));
        Assert.Empty(reports);
    }

    [Fact]
    public void AWaitHoldsSleepsOnceItHasLastedTheMinimum()
    {
        var stall = new HostCompileStall(LongSleep, Grace, enabled: true, minimumWait: MinimumWait);
        var compile = stall.Begin();
        Thread.Sleep(MinimumWait + Quick);
        var (sleeper, returned) = StartSleeper(stall);

        Thread.Sleep(Quick);
        Assert.True(sleeper.IsAlive);
        var ended = Stopwatch.GetTimestamp();
        compile.Dispose();

        Assert.True(sleeper.Join(TimeSpan.FromSeconds(5)));
        var held = Stopwatch.GetElapsedTime(ended, returned());
        Assert.True(held >= Grace - TimeSpan.FromMilliseconds(10), $"returned {held.TotalMilliseconds} ms after the stall");
    }

    // A frame that prepares many programs waits a few milliseconds for each, one after another: together they hold sleeps
    // once they have lasted the minimum.
    [Fact]
    public void WaitsThatFollowOneAnotherHoldSleepsTogether()
    {
        var stall = new HostCompileStall(LongSleep, Grace, enabled: true, minimumWait: MinimumWait, joinGap: TimeSpan.FromSeconds(30));
        stall.Begin().Dispose();
        using (stall.Begin())
        {
            Thread.Sleep(MinimumWait / 2);
        }

        // Alone this wait has not lasted the minimum yet, so only the waits before it can make the sleep wait.
        var compile = stall.Begin();
        Thread.Sleep(MinimumWait / 2 + Quick / 2);
        var (sleeper, _) = StartSleeper(stall);

        Thread.Sleep(Quick / 5);
        Assert.True(sleeper.IsAlive);
        compile.Dispose();
        Assert.True(sleeper.Join(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void WaitsFartherApartThanTheJoinGapHoldNothing()
    {
        var reports = new List<bool>();
        var minimumWait = TimeSpan.FromSeconds(1);
        // The sleep is asked for inside the second wait, on the thread that holds it: maxHold ends it on a machine slow
        // enough to stretch a wait past the minimum, where it would otherwise wait for itself.
        var stall = new HostCompileStall(LongSleep, Grace, enabled: true, held => reports.Add(held), minimumWait, JoinGap, TimeSpan.FromSeconds(1));
        using (stall.Begin())
        {
            Thread.Sleep(Quick / 2);
        }

        Thread.Sleep(minimumWait);
        using (stall.Begin())
        {
            Thread.Sleep(Quick / 2);
            stall.HoldLongSleep(TimeSpan.FromSeconds(1));
        }

        Assert.Empty(reports);
    }

    // A stall of minutes still lets each held sleep return after maxHold, so the guest's own long sleepers move on.
    [Fact]
    public void AHeldSleepReturnsAfterTheLongestHoldEvenDuringAStall()
    {
        var maxHold = TimeSpan.FromMilliseconds(150);
        var stall = new HostCompileStall(LongSleep, Grace, enabled: true, maxHold: maxHold);
        using var compile = stall.Begin();
        var (sleeper, _) = StartSleeper(stall);

        Thread.Sleep(Quick);
        Assert.True(sleeper.IsAlive);
        Assert.True(sleeper.Join(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void ALongSleepThatEndsAfterTheGraceReturnsAtOnce()
    {
        var reports = new List<bool>();
        var stall = new HostCompileStall(LongSleep, Grace, enabled: true, held => reports.Add(held));
        stall.Begin().Dispose();
        Thread.Sleep(Grace + Quick);
        stall.HoldLongSleep(TimeSpan.FromSeconds(1));
        Assert.Empty(reports);
    }
}
