// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Diagnostics;
using System.Text;

namespace SharpEmu.Libs.Gpu.GpuCommands;

// Which debug markers a title emits, while guest command labels are on: each new name once, then every 30 s the counts and
// the most frequent names (stderr, "guest_marker.").
internal static class GuestMarkerCensus
{
    internal enum Event
    {
        Push,
        Pop,
        Set,
        UnmatchedPop,
    }

    private const int FirstNamesLogged = 64;
    private const int TopNames = 12;
    // A title that puts a frame number or address in its marker names would otherwise grow the table all session; names
    // past the bound are counted, not kept.
    internal const int MaximumNames = 4096;
    private static readonly long ReportTicks = 30 * Stopwatch.Frequency;

    private static readonly object _gate = new();
    private static readonly Dictionary<string, long> _names = new(StringComparer.Ordinal);
    private static readonly long[] _events = new long[4];
    private static long _untracked;
    private static long _nextReport = Stopwatch.GetTimestamp() + ReportTicks;

    internal static int DistinctNames
    {
        get
        {
            lock (_gate)
            {
                return _names.Count;
            }
        }
    }

    internal static long UntrackedNames => Interlocked.Read(ref _untracked);

    internal static void Note(Event kind, int queueId, string? name = null)
    {
        string? report = null;
        lock (_gate)
        {
            _events[(int)kind]++;
            if (name is not null)
            {
                if (!_names.TryGetValue(name, out var count) && _names.Count >= MaximumNames)
                {
                    _untracked++;
                }
                else
                {
                    _names[name] = count + 1;
                }

                if (count == 0 && _names.Count <= FirstNamesLogged)
                {
                    Console.Error.WriteLine($"[GPU][INFO] guest_marker.first queue={queueId} kind={kind} name=\"{name}\"");
                }
            }

            var now = Stopwatch.GetTimestamp();
            if (now >= _nextReport)
            {
                _nextReport = now + ReportTicks;
                report = Report();
            }
        }

        if (report is not null)
        {
            Console.Error.WriteLine(report);
        }
    }

    // Caller holds _gate.
    private static string Report()
    {
        var text = new StringBuilder(
            $"[GPU][INFO] guest_marker.census pushes={_events[(int)Event.Push]} pops={_events[(int)Event.Pop]} " +
            $"sets={_events[(int)Event.Set]} unmatched_pops={_events[(int)Event.UnmatchedPop]} distinct={_names.Count} untracked={_untracked} top=");
        foreach (var (name, count) in _names.OrderByDescending(static entry => entry.Value).Take(TopNames))
        {
            text.Append('"').Append(name).Append("\":").Append(count).Append(' ');
        }

        return text.ToString().TrimEnd();
    }
}
