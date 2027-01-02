// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Diagnostics;

namespace SharpEmu.Libs.VideoOut;

internal static class PublicationWaitProfile
{
    private static readonly object _gate = new();
    private static readonly Dictionary<string, (long Count, long Ticks, ulong Address, ulong Size)> _waits = new(StringComparer.Ordinal);

    public static void Note(string access, string waitedFor, string? refusal, ulong address, ulong size, long ticks)
    {
        var key = $"access={access} waited_for={waitedFor} refused={refusal?.Replace(' ', '_') ?? "none"}";
        lock (_gate)
        {
            _waits.TryGetValue(key, out var wait);
            _waits[key] = (wait.Count + 1, wait.Ticks + ticks, address, size);
        }
    }

    public static void Report()
    {
        KeyValuePair<string, (long Count, long Ticks, ulong Address, ulong Size)>[] ranked;
        lock (_gate)
        {
            if (_waits.Count == 0) return;
            ranked = [.. _waits.OrderByDescending(static wait => wait.Value.Ticks).Take(8)];
            _waits.Clear();
        }

        foreach (var (key, (count, ticks, address, size)) in ranked)
            Console.Error.WriteLine(FormattableString.Invariant(
                $"[PERF][PUBLICATION_WAITS] ms={ticks * 1000.0 / Stopwatch.Frequency:F1} n={count} {key} last=0x{address:X}+0x{size:X}"));
    }
}
