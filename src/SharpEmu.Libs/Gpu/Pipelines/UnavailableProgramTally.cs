// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using SharpEmu.ShaderCompiler.Resources;

namespace SharpEmu.Libs.Gpu.Pipelines;

// Per render-profile report ([PERF][PROGRAM_UNAVAILABLE]): the draws and dispatches that ran nothing because their program
// was not ready or was refused, by stage and program, and those that waited for their program's link or translation. A
// linked program whose layout changed links and translates on a worker (ShaderProgramCache.DeferLinking) and reports no
// rejection meanwhile ("pending"). A refused program gets its one warning, and its later operations are counted here too.
internal static class UnavailableProgramTally
{
    private const int ReportedPrograms = 8;
    private const int StripeCount = 16;
    private static readonly object Gate = new();
    private static readonly Stripe[] Stripes = Enumerable.Range(0, StripeCount).Select(static _ => new Stripe()).ToArray();
    private static int _writeBank;
    private static long _firstSeenOrder;

    // Draws and dispatches that waited for their program's link or translation instead (TryGetProgramForOperation).
    private static long _waits;
    private static long _waitTicks;
    private static long _longestWaitTicks;
    private static (ShaderStage Stage, ulong Hash) _longestWait;

    public static void Note(ShaderStage stage, ulong hash, bool pending)
    {
        var stripe = Stripes[Environment.CurrentManagedThreadId % StripeCount];
        lock (stripe)
        {
            var counts = stripe.Banks[Volatile.Read(ref _writeBank)];
            ref var count = ref CollectionsMarshal.GetValueRefOrAddDefault(counts, (stage, hash), out var found);
            // Equal skip totals are ranked by the first observation of each program.
            if (!found)
                count.FirstSeen = Interlocked.Increment(ref _firstSeenOrder);
            if (pending)
                count.Pending++;
            else
                count.Refused++;
        }
    }

    public static void NoteWait(ShaderStage stage, ulong hash, long ticks)
    {
        lock (Gate)
        {
            _waits++;
            _waitTicks += ticks;
            if (ticks > _longestWaitTicks)
            {
                _longestWaitTicks = ticks;
                _longestWait = (stage, hash);
            }
        }
    }

    // Switch writers to the next interval, then wait on each stripe for any writer that selected the old bank.
    // The report gate prevents another report from reusing it while these counts are merged.
    private static Dictionary<(ShaderStage Stage, ulong Hash), SkipCount>? DrainSkips()
    {
        var readBank = _writeBank;
        Volatile.Write(ref _writeBank, 1 - readBank);
        Dictionary<(ShaderStage Stage, ulong Hash), SkipCount>? totals = null;
        foreach (var stripe in Stripes)
        {
            Dictionary<(ShaderStage Stage, ulong Hash), SkipCount> counts;
            lock (stripe)
                counts = stripe.Banks[readBank];
            if (counts.Count == 0)
                continue;

            totals ??= new();
            foreach (var (key, count) in counts)
            {
                ref var total = ref CollectionsMarshal.GetValueRefOrAddDefault(totals, key, out var found);
                total.Pending += count.Pending;
                total.Refused += count.Refused;
                if (!found || count.FirstSeen < total.FirstSeen)
                    total.FirstSeen = count.FirstSeen;
            }
            counts.Clear();
        }
        return totals;
    }

    // Null when nothing was skipped or waited for since the last report.
    public static string? TakeReport()
    {
        Dictionary<(ShaderStage Stage, ulong Hash), SkipCount>? entries;
        long waits, waitTicks, longestTicks;
        (ShaderStage Stage, ulong Hash) longest;
        lock (Gate)
        {
            entries = DrainSkips();
            if (entries is null && _waits == 0)
            {
                return null;
            }

            entries ??= new();
            (waits, waitTicks, longestTicks, longest) = (_waits, _waitTicks, _longestWaitTicks, _longestWait);
            (_waits, _waitTicks, _longestWaitTicks, _longestWait) = (0, 0, 0, default);
        }

        long pending = 0, refused = 0;
        foreach (var entry in entries)
        {
            pending += entry.Value.Pending;
            refused += entry.Value.Refused;
        }

        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture,
            $"[PERF][PROGRAM_UNAVAILABLE] skips={pending + refused} pending={pending} refused={refused} programs={entries.Count} top=");
        var first = true;
        foreach (var entry in entries.OrderByDescending(static entry => entry.Value.Pending + entry.Value.Refused)
                     .ThenBy(static entry => entry.Value.FirstSeen).Take(ReportedPrograms))
        {
            text.Append(first ? "" : ",");
            first = false;
            text.Append(CultureInfo.InvariantCulture,
                $"{StageName(entry.Key.Stage)}:{entry.Key.Hash:X16}:{entry.Value.Pending}p{entry.Value.Refused}r");
        }

        if (waits != 0)
        {
            text.Append(CultureInfo.InvariantCulture,
                $" waits={waits} wait_ms={waitTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency:F1} " +
                $"longest_ms={longestTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency:F1} longest={StageName(longest.Stage)}:{longest.Hash:X16}");
        }

        return text.ToString();
    }

    private sealed class Stripe
    {
        public readonly Dictionary<(ShaderStage Stage, ulong Hash), SkipCount>[] Banks = [new(), new()];
    }

    private struct SkipCount
    {
        public long Pending;
        public long Refused;
        public long FirstSeen;
    }

    private static string StageName(ShaderStage stage) => stage switch
    {
        ShaderStage.Vertex => "vs",
        ShaderStage.Pixel => "ps",
        ShaderStage.Compute => "cs",
        ShaderStage.Mesh => "ms",
        ShaderStage.TessellationEvaluation => "ts",
        _ => "unknown",
    };
}
