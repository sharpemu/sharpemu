// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Diagnostics;

namespace SharpEmu.HLE;

// A console ships its shader pipelines prebuilt; here a frame can wait seconds while the host compiles one, and the guest
// cannot tell that wait from a hang. A watchdog that sleeps between checks of its game's progress counts those seconds and
// ends the game. While the host compiles a pipeline a frame waits for (Begin), and for a short grace after the last such
// wait ends (one frame waits on several compiles in a row), a long guest sleep that has run its time does not return
// (HoldLongSleep), so the watchdog sees one long sleep instead of many checks. Short sleeps, which pace audio and frames,
// are left alone. A wait counts once it has lasted minimumWait: a pipeline the host loads from its cache keeps the frame
// for a few milliseconds, which a watchdog never notices, and holding sleeps (and their grace) for each of the many loads
// of a scene would slow the game and report compiles that do not happen. SHARPEMU_HOLD_SLEEPS_DURING_COMPILES=0 turns
// this off. When the first sleep starts being held and when the last held one returns, a line is written
// (HostCompileStallLog) so the launcher can show it over the game.
internal sealed class HostCompileStall(TimeSpan longSleep, TimeSpan grace, bool enabled, Action<bool>? held = null,
    TimeSpan minimumWait = default)
{
    public static HostCompileStall Shared { get; } = new(
        TimeSpan.FromMilliseconds(100),
        TimeSpan.FromMilliseconds(500),
        Environment.GetEnvironmentVariable("SHARPEMU_HOLD_SLEEPS_DURING_COMPILES") != "0",
        static holding => Console.Error.WriteLine(holding ? HostCompileStallLog.HeldLine : HostCompileStallLog.ReleasedLine),
        TimeSpan.FromMilliseconds(50));

    private readonly object _gate = new();
    // The Stopwatch timestamps the waits in progress started at.
    private readonly List<long> _starts = [];
    // Sleeps waiting in HoldLongSleep.
    private int _holding;
    // The Stopwatch timestamp the last wait of at least minimumWait ended at; 0 before the first.
    private long _lastEnd;

    // Marks a wait for a host compile until the scope is disposed.
    public Scope Begin()
    {
        if (!enabled)
        {
            return default;
        }

        var start = Stopwatch.GetTimestamp();
        lock (_gate)
        {
            _starts.Add(start);
        }

        return new Scope(this, start);
    }

    // Returns once no compile has held a frame for the grace period. A sleep shorter than longSleep returns at once.
    public void HoldLongSleep(TimeSpan requested)
    {
        if (!enabled || requested < longSleep)
        {
            return;
        }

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
                    if (_starts.Count != 0)
                    {
                        var oldest = Stopwatch.GetElapsedTime(_starts.Min());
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

    private void End(long start)
    {
        lock (_gate)
        {
            _starts.Remove(start);
            if (Stopwatch.GetElapsedTime(start) >= minimumWait)
            {
                _lastEnd = Stopwatch.GetTimestamp();
            }

            Monitor.PulseAll(_gate);
        }
    }

    public readonly struct Scope : IDisposable
    {
        private readonly HostCompileStall? _owner;
        private readonly long _start;

        internal Scope(HostCompileStall owner, long start)
        {
            _owner = owner;
            _start = start;
        }

        public void Dispose() => _owner?.End(_start);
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
