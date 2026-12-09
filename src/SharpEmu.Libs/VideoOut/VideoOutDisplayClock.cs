// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE;
using System.Diagnostics;

namespace SharpEmu.Libs.VideoOut;

// Callers hold the port-state lock when reading or advancing the clock. When a guest process counter is supplied,
// vblank process time follows that clock through holds. Otherwise it follows host time from the anchor, like the TSC.
internal sealed class VideoOutDisplayClock(long openedAt, ulong processCounter, ulong timestampCounter, ulong timestampFrequency,
    Func<ulong>? processTime = null)
{
    private const int FlipModeAsap = 2;
    private const int FlipModeWindow = 3;
    internal const int FlipModeVsyncMultiple = 4;
    private long _anchor = openedAt;
    private ulong _anchorCount;
    private ulong _anchorProcessCounter = processCounter;
    private ulong _anchorTimestampCounter = timestampCounter;
    public ulong Count { get; private set; }
    public long LastTimestamp { get; private set; }
    public ulong ProcessCounter { get; private set; }
    public ulong TimestampCounter { get; private set; }
    public ulong ProcessMicroseconds => (ulong)((UInt128)ProcessCounter * 1_000_000 / timestampFrequency);
    public long Anchor => _anchor;

    public void Advance(long timestamp, uint refreshRate)
    {
        var interval = RefreshInterval(refreshRate);
        for (;;)
        {
            var intervals = (ulong)(Math.Max(0, timestamp - _anchor) / interval);
            var count = _anchorCount + intervals;
            if (count <= Count) return;
            var elapsed = (ulong)interval * intervals;
            var boundary = _anchor + (long)elapsed;
            var elapsedTsc = (ulong)((UInt128)elapsed * timestampFrequency / (ulong)Stopwatch.Frequency);
            var process = _anchorProcessCounter + elapsedTsc;
            if (processTime is not null)
            {
                var held = GuestClockHold.HeldStopwatchTicks(boundary, timestamp, out var complete);
                if (!complete)
                {
                    // A suspended polling thread can outlive the history for its original timestamp.
                    timestamp = Stopwatch.GetTimestamp();
                    continue;
                }
                var guest = Math.Max(0, timestamp - boundary - held);
                var since = (ulong)((UInt128)(ulong)guest * timestampFrequency / (ulong)Stopwatch.Frequency);
                var now = processTime();
                process = Math.Max(ProcessCounter, now > since ? now - since : 0);
            }

            Count = count;
            LastTimestamp = boundary;
            ProcessCounter = process;
            TimestampCounter = _anchorTimestampCounter + elapsedTsc;
            return;
        }
    }

    public long NextTimestamp(uint refreshRate) =>
        _anchor + checked((long)(Count - _anchorCount + 1) * RefreshInterval(refreshRate));

    public void Rebase(long timestamp, uint previousRefreshRate)
    {
        Advance(timestamp, previousRefreshRate);
        if (Count == _anchorCount)
        {
            return;
        }

        _anchor = LastTimestamp;
        _anchorCount = Count;
        _anchorProcessCounter = ProcessCounter;
        _anchorTimestampCounter = TimestampCounter;
    }

    internal static long RefreshInterval(uint refreshRate) => Math.Max(1, Stopwatch.Frequency / Math.Max(1L, refreshRate));

    // A frame limit is a floor on the time between two flips, whatever the flip mode asks for.
    internal static long FpsLimitInterval(int fpsLimit) =>
        fpsLimit > 0 ? Math.Max(1, Stopwatch.Frequency / fpsLimit) : 0;

    // Where the next limited interval starts. A flip that slept to its scheduled time counts from that
    // time, not from the later moment the thread woke, so the wake-up latency never accumulates into
    // the frame rate. A flip that ran far past its schedule starts over from now instead of catching up.
    internal static long FlipAnchor(long now, long? scheduled, long minFlipInterval) =>
        minFlipInterval > 0 && scheduled is { } at && at <= now && now - at < minFlipInterval ? at : now;

    internal static long NextFlipTimestamp(long openedAt, long lastPresentedAt, long timestamp,
        uint refreshRate, int flipRate, int flipMode, uint height, int windowTop, int windowBottom, long readyAt,
        long minFlipInterval)
    {
        var next = NextFlipTimestamp(openedAt, lastPresentedAt, timestamp,
            refreshRate, flipRate, flipMode, height, windowTop, windowBottom, readyAt);
        return minFlipInterval > 0 && lastPresentedAt >= 0
            ? Math.Max(next, lastPresentedAt + minFlipInterval)
            : next;
    }

    internal static long NextFlipTimestamp(long openedAt, long lastPresentedAt, long timestamp,
        uint refreshRate, int flipRate, int flipMode, uint height, int windowTop, int windowBottom, long readyAt)
    {
        if (flipMode == FlipModeAsap) return timestamp;
        if (flipMode == FlipModeVsyncMultiple)
        {
            // All flips ready in one interval share its next boundary.
            // Keep readiness fixed so polling cannot move the deadline.
            var refreshInterval = RefreshInterval(refreshRate);
            var readyInterval = Math.Max(0, readyAt - openedAt) / refreshInterval;
            return checked(openedAt + (readyInterval + 1) * refreshInterval);
        }
        if (lastPresentedAt < 0 && flipMode != FlipModeWindow) return timestamp;
        var interval = RefreshInterval(refreshRate);
        var flipInterval = interval * Math.Max(1L, (long)flipRate + 1);
        var previousInterval = Math.Max(0, lastPresentedAt - openedAt) / flipInterval;
        var next = openedAt + (previousInterval + 1) * flipInterval;
        if (flipMode != FlipModeWindow || height == 0) return Math.Max(timestamp, next);

        // Window margins are scanline positions at the top and bottom of the image.
        var topEnd = interval * Math.Clamp((long)windowTop, 0, height) / height;
        var bottomStart = interval * Math.Clamp((long)windowBottom, 0, height) / height;
        if (topEnd == 0 && bottomStart == interval)
            return lastPresentedAt < 0 ? timestamp : Math.Max(timestamp, next);
        var windowLead = interval - bottomStart;
        var previousWindow = lastPresentedAt < 0
            ? -1
            : (Math.Max(0, lastPresentedAt - openedAt) + windowLead) / flipInterval;
        var windowStart = openedAt + (previousWindow + 1) * flipInterval - windowLead;
        if (timestamp < windowStart) return windowStart;
        var phase = Math.Max(0, timestamp - openedAt) % interval;
        return phase <= topEnd || phase >= bottomStart
            ? timestamp
            : timestamp - phase + bottomStart;
    }
}
