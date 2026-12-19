// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Diagnostics;

namespace SharpEmu.HLE;

// A console ships its shader pipelines prebuilt; here a frame can wait seconds while the host compiles one or prepares
// its programs, and the guest cannot tell that wait from a hang. A watchdog that sleeps between checks of its game's
// progress counts those seconds and ends the game; one that sees a sleep last far longer than it asked for takes it as a
// stall of the whole system and starts counting again. While the host makes a frame wait (Begin), and for a grace after
// the last such wait ends, a long guest sleep that has run its time does not return (HoldLongSleep): the watchdog sees
// one long sleep instead of many checks. The grace spans the gaps between the waits of one stall (a scene compiles,
// prepares and uploads in turns). Frames the guest completes meanwhile do not end it: a game can present from one thread
// while the loop its watchdog checks waits on the stalled work. A held sleep returns after maxHold all the same, still
// far longer than it asked for, so a thread that paces the game's own loading with long sleeps keeps it going through a
// stall of minutes. Short sleeps, which pace audio and frames, are left alone. A wait counts once it has lasted
// minimumWait: a pipeline the host loads from its cache keeps the frame for a few milliseconds, which a watchdog never
// notices, and holding sleeps for each of the many loads of a scene would slow the game and report compiles that do not
// happen. Waits that follow one another within joinGap count as one, from the start of the first: a frame that prepares
// a thousand programs a few milliseconds each waits as long as one that compiles a pipeline for seconds.
// SHARPEMU_HOLD_SLEEPS_DURING_COMPILES=0 turns this off. When the first sleep starts being held and when the last held
// one returns, a line is written (HostCompileStallLog) so the launcher can show it over the game.
internal sealed class HostCompileStall(TimeSpan longSleep, TimeSpan grace, bool enabled, Action<bool>? held = null,
    TimeSpan minimumWait = default, TimeSpan joinGap = default, TimeSpan maxHold = default)
{
    public static HostCompileStall Shared { get; } = new(
        TimeSpan.FromMilliseconds(100),
        TimeSpan.FromSeconds(5),
        Environment.GetEnvironmentVariable("SHARPEMU_HOLD_SLEEPS_DURING_COMPILES") != "0",
        static holding => Console.Error.WriteLine(holding ? HostCompileStallLog.HeldLine : HostCompileStallLog.ReleasedLine),
        TimeSpan.FromMilliseconds(50),
        TimeSpan.FromMilliseconds(5),
        TimeSpan.FromSeconds(5));

    private readonly object _gate = new();
    // Waits in progress.
    private int _active;
    // Sleeps waiting in HoldLongSleep.
    private int _holding;
    // The Stopwatch timestamp the last wait of at least minimumWait ended at; 0 before the first.
    private long _lastEnd;
    // The Stopwatch timestamps the first of the waits joined into the current one started at, and the last wait ended at.
    private long _joinedStart;
    private long _lastAnyEnd;

    // Marks a wait for a host compile, or for a program the host prepares, until the scope is disposed.
    public Scope Begin()
    {
        if (!enabled)
        {
            return default;
        }

        var start = Stopwatch.GetTimestamp();
        lock (_gate)
        {
            if (_active++ == 0 && (_lastAnyEnd == 0 || Stopwatch.GetElapsedTime(_lastAnyEnd, start) > joinGap))
            {
                _joinedStart = start;
            }
        }

        return new Scope(this);
    }

    public bool TryGetActiveWait(out TimeSpan elapsed)
    {
        lock (_gate)
        {
            if (_active == 0)
            {
                elapsed = default;
                return false;
            }

            elapsed = Stopwatch.GetElapsedTime(_joinedStart);
            return true;
        }
    }

    // Whether the host holds frames, or did within the grace. A stall can be many short waits, with moments between them in
    // which none is active; one look at such a moment must not take the stall for over.
    public bool HeldFramesRecently(out TimeSpan elapsed)
    {
        lock (_gate)
        {
            if (_active == 0 && (_lastEnd == 0 || Stopwatch.GetElapsedTime(_lastEnd) >= grace))
            {
                elapsed = default;
                return false;
            }

            elapsed = Stopwatch.GetElapsedTime(_joinedStart);
            return true;
        }
    }

    // Returns once no compile has held a frame for the grace period, or after maxHold (unless it is zero). A sleep shorter
    // than longSleep returns at once.
    public void HoldLongSleep(TimeSpan requested)
    {
        if (!enabled || requested < longSleep)
        {
            return;
        }

        var heldSince = Stopwatch.GetTimestamp();
        lock (_gate)
        {
            var holding = false;
            try
            {
                while (true)
                {
                    // A wait that has not lasted minimumWait yet holds nothing until it has.
                    var untilCounted = Timeout.InfiniteTimeSpan;
                    var counted = false;
                    if (_active != 0)
                    {
                        var oldest = Stopwatch.GetElapsedTime(_joinedStart);
                        counted = oldest >= minimumWait;
                        untilCounted = counted ? Timeout.InfiniteTimeSpan : minimumWait - oldest;
                    }

                    var remaining = Timeout.InfiniteTimeSpan;
                    if (!counted)
                    {
                        var graceLeft = _lastEnd == 0 ? TimeSpan.Zero : grace - Stopwatch.GetElapsedTime(_lastEnd);
                        if (graceLeft <= TimeSpan.Zero)
                        {
                            return;
                        }

                        remaining = untilCounted == Timeout.InfiniteTimeSpan || graceLeft < untilCounted ? graceLeft : untilCounted;
                    }

                    if (maxHold > TimeSpan.Zero)
                    {
                        var holdLeft = maxHold - Stopwatch.GetElapsedTime(heldSince);
                        if (holdLeft <= TimeSpan.Zero)
                        {
                            return;
                        }

                        remaining = remaining == Timeout.InfiniteTimeSpan || holdLeft < remaining ? holdLeft : remaining;
                    }

                    if (!holding)
                    {
                        holding = true;
                        // Reported under the gate so the held and released lines keep their order.
                        if (_holding++ == 0)
                        {
                            held?.Invoke(true);
                        }
                    }

                    Monitor.Wait(_gate, remaining);
                }
            }
            finally
            {
                if (holding && --_holding == 0)
                {
                    held?.Invoke(false);
                }
            }
        }
    }

    private void End()
    {
        lock (_gate)
        {
            _active--;
            _lastAnyEnd = Stopwatch.GetTimestamp();
            if (Stopwatch.GetElapsedTime(_joinedStart, _lastAnyEnd) >= minimumWait)
            {
                _lastEnd = _lastAnyEnd;
            }

            Monitor.PulseAll(_gate);
        }
    }

    public readonly struct Scope : IDisposable
    {
        private readonly HostCompileStall? _owner;

        internal Scope(HostCompileStall owner) => _owner = owner;

        public void Dispose() => _owner?.End();
    }
}

// The lines HostCompileStall writes when long guest sleeps start and stop being held.
public static class HostCompileStallLog
{
    public const string Marker = "[KERNEL][INFO][COMPILE_HOLD] ";
    public const string HeldLine = Marker + "held: long guest sleeps wait for a host shader compile.";
    public const string ReleasedLine = Marker + "released: long guest sleeps run again.";

    // Whether line is one of those lines, and if so whether sleeps are held from it on.
    public static bool TryParse(string line, out bool held)
    {
        held = line.Contains(HeldLine, StringComparison.Ordinal);
        return held || line.Contains(ReleasedLine, StringComparison.Ordinal);
    }
}
