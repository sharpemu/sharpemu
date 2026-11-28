// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Diagnostics;

namespace SharpEmu.HLE;

// A console ships its shader pipelines prebuilt; here a frame can wait seconds while the host compiles one, and the guest
// cannot tell that wait from a hang. A watchdog that sleeps between checks of its game's progress counts those seconds and
// ends the game. While the host compiles a pipeline a frame waits for (Begin), and for a short grace after the last such
// wait ends (one frame waits on several compiles in a row), a long guest sleep that has run its time does not return
// (HoldLongSleep), so the watchdog sees one long sleep instead of many checks. Short sleeps, which pace audio and frames,
// are left alone. SHARPEMU_HOLD_SLEEPS_DURING_COMPILES=0 turns this off. When the first sleep starts being held and
// when the last held one returns, a line is written (HostCompileStallLog) so the launcher can show it over the game.
internal sealed class HostCompileStall(TimeSpan longSleep, TimeSpan grace, bool enabled, Action<bool>? held = null)
{
    public static HostCompileStall Shared { get; } = new(
        TimeSpan.FromMilliseconds(100),
        TimeSpan.FromMilliseconds(500),
        Environment.GetEnvironmentVariable("SHARPEMU_HOLD_SLEEPS_DURING_COMPILES") != "0",
        static holding => Console.Error.WriteLine(holding ? HostCompileStallLog.HeldLine : HostCompileStallLog.ReleasedLine));

    private readonly object _gate = new();
    private int _active;
    // Sleeps waiting in HoldLongSleep.
    private int _holding;
    // The Stopwatch timestamp the last stall ended at; 0 before the first.
    private long _lastEnd;

    // Marks a wait for a host compile until the scope is disposed.
    public Scope Begin()
    {
        if (!enabled)
        {
            return default;
        }

        lock (_gate)
        {
            _active++;
        }

        return new Scope(this);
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
                    var remaining = Timeout.InfiniteTimeSpan;
                    if (_active == 0)
                    {
                        if (_lastEnd == 0)
                        {
                            return;
                        }

                        remaining = grace - Stopwatch.GetElapsedTime(_lastEnd);
                        if (remaining <= TimeSpan.Zero)
                        {
                            return;
                        }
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
            _lastEnd = Stopwatch.GetTimestamp();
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
