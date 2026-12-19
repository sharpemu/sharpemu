// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Diagnostics;
using SharpEmu.HLE;
using SharpEmu.Libs.Kernel;
using SharpEmu.Libs.Tests.Kernel;
using SharpEmu.Libs.VideoOut;
using Xunit;

namespace SharpEmu.Libs.Tests.VideoOut;

public sealed class VideoOutDisplayClockTests
{
    [Theory]
    [InlineData(60u)]
    [InlineData(120u)]
    public void RepeatedReadersDoNotAdvanceCountOrChangeEventTimestamps(uint refreshRate)
    {
        var openedAt = Stopwatch.Frequency;
        var interval = VideoOutDisplayClock.RefreshInterval(refreshRate);
        var clock = new VideoOutDisplayClock(openedAt, 1000, 2000, (ulong)Stopwatch.Frequency * 3);
        clock.Advance(openedAt + interval - 1, refreshRate);
        Assert.Equal(0UL, clock.Count);
        Assert.Equal(0UL, clock.ProcessCounter);
        Assert.Equal(openedAt + interval, clock.NextTimestamp(refreshRate));
        for (var reader = 0; reader < 100; reader++)
        {
            clock.Advance(openedAt + 5 * interval + reader, refreshRate);
            Assert.Equal(5UL, clock.Count);
            Assert.Equal(openedAt + 5 * interval, clock.LastTimestamp);
            Assert.Equal(1000UL + (ulong)(15 * interval), clock.ProcessCounter);
            Assert.Equal(2000UL + (ulong)(15 * interval), clock.TimestampCounter);
            Assert.Equal((ulong)((UInt128)clock.ProcessCounter * 1_000_000 / ((ulong)Stopwatch.Frequency * 3)), clock.ProcessMicroseconds);
        }
        clock.Advance(openedAt + 2 * interval, refreshRate);
        Assert.Equal(5UL, clock.Count);
        Assert.Equal(openedAt + 6 * interval, clock.NextTimestamp(refreshRate));
    }

    // A refresh-rate change rebases the clock at its last vblank: the count goes on from there at the new rate, and the
    // process and timestamp counters go on in TSC ticks from the values they had.
    [Fact]
    public void ARebaseKeepsTheCountAndTheTscCountersGoingAtTheNewRate()
    {
        var openedAt = Stopwatch.Frequency;
        var frequency = (ulong)Stopwatch.Frequency * 3;
        var slow = VideoOutDisplayClock.RefreshInterval(60);
        var fast = VideoOutDisplayClock.RefreshInterval(120);
        var clock = new VideoOutDisplayClock(openedAt, 1000, 2000, frequency);
        clock.Rebase(openedAt + 5 * slow + slow / 2, 60);
        Assert.Equal(5UL, clock.Count);
        Assert.Equal(openedAt + 5 * slow, clock.Anchor);
        Assert.Equal(1000UL + (ulong)(15 * slow), clock.ProcessCounter);

        clock.Advance(openedAt + 5 * slow + 4 * fast, 120);
        Assert.Equal(9UL, clock.Count);
        Assert.Equal(openedAt + 5 * slow + 4 * fast, clock.LastTimestamp);
        Assert.Equal(1000UL + (ulong)(15 * slow + 12 * fast), clock.ProcessCounter);
        Assert.Equal(2000UL + (ulong)(15 * slow + 12 * fast), clock.TimestampCounter);
        Assert.Equal((ulong)((UInt128)clock.ProcessCounter * 1_000_000 / frequency), clock.ProcessMicroseconds);
        Assert.Equal(openedAt + 5 * slow + 5 * fast, clock.NextTimestamp(120));
    }

    [Theory]
    [InlineData(60u, 0)]
    [InlineData(60u, 1)]
    [InlineData(60u, 2)]
    [InlineData(120u, 0)]
    [InlineData(120u, 1)]
    [InlineData(120u, 2)]
    public void VsyncDeadlineUsesPortRefreshRateAndFlipInterval(uint refreshRate, int flipRate)
    {
        var openedAt = Stopwatch.Frequency;
        var interval = VideoOutDisplayClock.RefreshInterval(refreshRate) * (flipRate + 1);
        Assert.Equal(openedAt + interval, GetNextFlipTimestamp(openedAt, openedAt, openedAt + 1, refreshRate, flipRate, 1));
        var late = openedAt + 10 * interval + interval / 2;
        Assert.Equal(late, GetNextFlipTimestamp(openedAt, openedAt, late, refreshRate, flipRate, 1));
        Assert.Equal(openedAt + 11 * interval, GetNextFlipTimestamp(openedAt, late, late + 1, refreshRate, flipRate, 1));
    }

    [Fact]
    public void AsapDoesNotInheritFlipRateLimit()
    {
        var openedAt = Stopwatch.Frequency;
        Assert.Equal(openedAt + 1, GetNextFlipTimestamp(openedAt, openedAt, openedAt + 1, 60, 2, 2));
    }

    [Fact]
    public void FpsLimitHoldsAsapFlipsToTheLimitedInterval()
    {
        var openedAt = Stopwatch.Frequency;
        var interval = VideoOutDisplayClock.FpsLimitInterval(30);
        Assert.Equal(Stopwatch.Frequency / 30, interval);
        Assert.Equal(openedAt + interval, NextLimitedFlip(openedAt, openedAt, openedAt + 1, 2, interval));
        var late = openedAt + 3 * interval;
        Assert.Equal(late, NextLimitedFlip(openedAt, openedAt, late, 2, interval));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public void FpsLimitAppliesToEveryFlipMode(int flipMode)
    {
        var openedAt = Stopwatch.Frequency;
        var interval = VideoOutDisplayClock.FpsLimitInterval(20);
        var presentedAt = openedAt + 5;
        var next = NextLimitedFlip(openedAt, presentedAt, presentedAt + 1, flipMode, interval);
        Assert.True(next >= presentedAt + interval);
    }

    [Fact]
    public void NoFpsLimitLeavesFlipTimingUnchanged()
    {
        var openedAt = Stopwatch.Frequency;
        Assert.Equal(0, VideoOutDisplayClock.FpsLimitInterval(0));
        Assert.Equal(openedAt + 1, NextLimitedFlip(openedAt, openedAt, openedAt + 1, 2, 0));
    }

    [Fact]
    public void FpsLimitCountsFromTheScheduledTimeNotTheWakeUp()
    {
        var interval = VideoOutDisplayClock.FpsLimitInterval(60);
        var scheduled = Stopwatch.Frequency;
        var woke = scheduled + interval / 20;
        Assert.Equal(scheduled, VideoOutDisplayClock.FlipAnchor(woke, scheduled, interval));
        Assert.Equal(woke, VideoOutDisplayClock.FlipAnchor(woke, null, interval));
        Assert.Equal(woke, VideoOutDisplayClock.FlipAnchor(woke, scheduled, 0));
        var late = scheduled + 3 * interval;
        Assert.Equal(late, VideoOutDisplayClock.FlipAnchor(late, scheduled, interval));
    }

    [Theory]
    [InlineData(0, true, 144, 60u, 144)]
    [InlineData(0, true, 0, 60u, 0)]
    [InlineData(0, false, 144, 60u, 0)]
    [InlineData(60, true, 144, 60u, 60)]
    [InlineData(60, false, 144, 60u, 60)]
    [InlineData(300, true, 144, 60u, 300)]
    [InlineData(30, true, 0, 60u, 30)]
    [InlineData(30, true, 60, 120u, 30)]
    [InlineData(0, true, 60, 120u, 120)]
    public void EffectiveFpsLimitUsesAChosenLimitAndOtherwiseFollowsVSync(
        int limit, bool vsync, int display, uint guest, int expected) =>
        Assert.Equal(expected, new HostVideoOptions { FpsLimit = limit, VSync = vsync }.EffectiveFpsLimit(display, guest));

    [Fact]
    public void FirstFlipIsNeverHeldByFpsLimit()
    {
        var openedAt = Stopwatch.Frequency;
        Assert.Equal(openedAt + 1, NextLimitedFlip(openedAt, -1, openedAt + 1, 2, VideoOutDisplayClock.FpsLimitInterval(10)));
    }

    [Theory]
    [InlineData(60u, 0)]
    [InlineData(60u, 1)]
    [InlineData(60u, 2)]
    [InlineData(120u, 0)]
    [InlineData(120u, 1)]
    [InlineData(120u, 2)]
    public void MultipleFlipsShareTheNextVblankWithoutMovingItOnRepeatedChecks(uint refreshRate, int flipRate)
    {
        var openedAt = Stopwatch.Frequency;
        var refreshInterval = VideoOutDisplayClock.RefreshInterval(refreshRate);
        var readyAt = openedAt + refreshInterval / 2;
        var expectedBoundary = openedAt + refreshInterval;
        foreach (var timestamp in new[] { readyAt, expectedBoundary - 1, expectedBoundary, expectedBoundary + 1,
            expectedBoundary + 10 * refreshInterval })
        {
            Assert.Equal(expectedBoundary, VideoOutDisplayClock.NextFlipTimestamp(openedAt, timestamp,
                timestamp, refreshRate, flipRate, 4, 1000, 100, 900, readyAt));
        }
        Assert.Equal(expectedBoundary, VideoOutDisplayClock.NextFlipTimestamp(openedAt, expectedBoundary,
            expectedBoundary, refreshRate, flipRate, 4, 1000, 100, 900, readyAt + 1));
        Assert.Equal(expectedBoundary + refreshInterval, VideoOutDisplayClock.NextFlipTimestamp(openedAt, expectedBoundary,
            expectedBoundary, refreshRate, flipRate, 4, 1000, 100, 900, expectedBoundary));
    }

    [Fact]
    public void WindowModeUsesScanlineMarginsAndDoesNotRepeatWithinOneWindow()
    {
        var openedAt = Stopwatch.Frequency;
        var interval = VideoOutDisplayClock.RefreshInterval(60);
        var bottom = interval * 900 / 1000;
        var middle = openedAt + interval / 2;
        Assert.Equal(openedAt + bottom, GetNextFlipTimestamp(openedAt, -1, middle, 60, 0, 3));
        Assert.Equal(openedAt + bottom, GetNextFlipTimestamp(openedAt, openedAt, middle, 60, 0, 3));
        var presented = openedAt + bottom + 1;
        Assert.Equal(openedAt + interval + bottom, GetNextFlipTimestamp(openedAt, presented, presented + 1, 60, 0, 3));
        Assert.Equal(openedAt + interval + 1, GetNextFlipTimestamp(openedAt, openedAt, openedAt + interval + 1, 60, 0, 3));
    }

    [Fact]
    public void WindowModeWithoutMarginsUsesTheNextRefreshWithoutRequiringAnExactTimestamp()
    {
        var openedAt = Stopwatch.Frequency;
        var interval = VideoOutDisplayClock.RefreshInterval(60);
        var late = openedAt + interval + 1;
        Assert.Equal(late, VideoOutDisplayClock.NextFlipTimestamp(openedAt, openedAt,
            late, 60, 0, 3, 1080, 0, int.MaxValue, late));
        Assert.Equal(late, VideoOutDisplayClock.NextFlipTimestamp(openedAt, -1,
            late, 60, 0, 3, 1080, 0, int.MaxValue, late));
    }

    [Fact]
    public void DifferentPortsHaveIndependentVblankOrigins()
    {
        var openedAt = Stopwatch.Frequency;
        var interval = VideoOutDisplayClock.RefreshInterval(60);
        var first = new VideoOutDisplayClock(openedAt, 0, 0, (ulong)Stopwatch.Frequency);
        var second = new VideoOutDisplayClock(openedAt + interval / 2, 0, 0, (ulong)Stopwatch.Frequency);
        first.Advance(openedAt + interval, 60);
        second.Advance(openedAt + interval, 60);
        Assert.Equal(1UL, first.Count);
        Assert.Equal(0UL, second.Count);
    }

    private static long NextLimitedFlip(long openedAt, long lastPresentedAt, long timestamp, int flipMode, long minInterval) =>
        VideoOutDisplayClock.NextFlipTimestamp(openedAt, lastPresentedAt, timestamp, 60, 0, flipMode, 1000, 100, 900, timestamp, minInterval);

    private static long GetNextFlipTimestamp(long openedAt, long lastPresentedAt, long timestamp, uint refreshRate, int flipRate, int flipMode) =>
        VideoOutDisplayClock.NextFlipTimestamp(openedAt, lastPresentedAt, timestamp, refreshRate, flipRate, flipMode, 1000, 100, 900, timestamp);
}

// A vblank's process time follows the guest clock, as the kernel's process time counter does: vblanks go on through a hold,
// but their process time never runs ahead of the kernel's, during the hold or after it.
[Collection(GuestClockHoldCollection.Name)]
public sealed class VideoOutHeldProcessTimeTests
{
    [Fact]
    public void VblankProcessTimeIncludesEveryHoldSinceTheBoundary()
    {
        long boundary, poll;
        ulong atBoundary, atPoll;
        GuestClockHold.Pause();
        try
        {
            boundary = Stopwatch.GetTimestamp();
            atBoundary = (ulong)GuestClockHold.GuestStopwatchTicks();
            SpinWait.SpinUntil(() => Stopwatch.GetTimestamp() > boundary);
        }
        finally
        {
            GuestClockHold.Resume();
        }

        GuestClockHold.Pause();
        try
        {
            poll = Stopwatch.GetTimestamp();
            atPoll = (ulong)GuestClockHold.GuestStopwatchTicks();
        }
        finally
        {
            GuestClockHold.Resume();
        }

        // Reconstruct the first sample from the second after both pauses have ended.
        var interval = VideoOutDisplayClock.RefreshInterval(1);
        var clock = new VideoOutDisplayClock(boundary - interval, 0, 0, (ulong)Stopwatch.Frequency, () => atPoll);
        clock.Advance(poll, 1);
        Assert.Equal(boundary, clock.LastTimestamp);
        Assert.Equal(atBoundary, clock.ProcessCounter);
    }

    [Fact]
    public void VblankProcessTimeNeverRunsAheadOfTheKernels()
    {
        const uint refreshRate = 120;
        var clock = new VideoOutDisplayClock(Stopwatch.GetTimestamp(), KernelRuntimeCompatExports.ReadProcessTimeCounter(),
            KernelRuntimeCompatExports.ReadTscCounter(), KernelRuntimeCompatExports.TscFrequency,
            KernelRuntimeCompatExports.ReadProcessTimeCounter);
        GuestClockHold.Pause();
        try
        {
            for (var step = 0; step < 6; step++)
            {
                Thread.Sleep(15);
                clock.Advance(Stopwatch.GetTimestamp(), refreshRate);
                Assert.True(clock.ProcessCounter <= KernelRuntimeCompatExports.ReadProcessTimeCounter(),
                    $"vblank {clock.Count}: {clock.ProcessCounter} > {KernelRuntimeCompatExports.ReadProcessTimeCounter()}");
            }

            Assert.True(clock.Count >= 4, $"count={clock.Count}");
        }
        finally
        {
            GuestClockHold.Resume();
        }

        var held = clock.ProcessCounter;
        for (var step = 0; step < 4; step++)
        {
            Thread.Sleep(15);
            clock.Advance(Stopwatch.GetTimestamp(), refreshRate);
            Assert.True(clock.ProcessCounter <= KernelRuntimeCompatExports.ReadProcessTimeCounter());
        }

        Assert.True(clock.ProcessCounter > held);
    }

    // One boundary inside a hold polled late, the next promptly: both report the held process time. The first boundary
    // after the hold counts on from it by the guest time since.
    [Fact]
    public void VblanksInsideOneHoldShareItsProcessTime()
    {
        const uint refreshRate = 120;
        var clock = new VideoOutDisplayClock(Stopwatch.GetTimestamp(), KernelRuntimeCompatExports.ReadProcessTimeCounter(),
            KernelRuntimeCompatExports.ReadTscCounter(), KernelRuntimeCompatExports.TscFrequency,
            KernelRuntimeCompatExports.ReadProcessTimeCounter);
        clock.Advance(Stopwatch.GetTimestamp(), refreshRate);
        ulong held, first, second;
        GuestClockHold.Pause();
        try
        {
            held = KernelRuntimeCompatExports.ReadProcessTimeCounter();
            SleepUntil(clock.NextTimestamp(refreshRate) + 2 * VideoOutDisplayClock.RefreshInterval(refreshRate));
            clock.Advance(Stopwatch.GetTimestamp(), refreshRate);
            first = clock.ProcessCounter;
            SleepUntil(clock.NextTimestamp(refreshRate));
            clock.Advance(Stopwatch.GetTimestamp(), refreshRate);
            second = clock.ProcessCounter;
        }
        finally
        {
            GuestClockHold.Resume();
        }

        Assert.Equal(held, first);
        Assert.Equal(held, second);
        // The first boundary after the release (one the thread passes before it can poll is inside the hold).
        var released = Stopwatch.GetTimestamp();
        do
        {
            SleepUntil(clock.NextTimestamp(refreshRate));
            clock.Advance(Stopwatch.GetTimestamp(), refreshRate);
        }
        while (clock.LastTimestamp <= released);
        Assert.True(clock.ProcessCounter > held);
        Assert.True(clock.ProcessCounter <= KernelRuntimeCompatExports.ReadProcessTimeCounter());
    }

    private static void SleepUntil(long timestamp)
    {
        while (Stopwatch.GetTimestamp() < timestamp)
            Thread.Sleep(1);
    }
}
