// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using Iced.Intel;
using SharpEmu.Core.Memory;

namespace SharpEmu.Core.Loader;

internal static partial class GuestRedZonePatcher
{
    private static void TrapUncoveredTscRead(List<TscTrapSite> trapped, in Instruction instruction)
    {
        if (RdtscRewrite.IsRequired && RdtscRewrite.CanRewrite(instruction))
        {
            trapped.Add(new TscTrapSite(instruction.IP, instruction.Length, instruction.Code == Code.Rdtscp));
        }
    }

    // A backward span can start before a read an earlier iteration already refused. The span relocates that read
    // with the rest of its instructions, so the read must not also be overwritten in place.
    private static void RemoveTrapsInsideSpans(List<TscTrapSite> trapped, IReadOnlyList<PatchSite> sites)
    {
        if (trapped.Count == 0)
            return;
        var spans = sites.Select(static site => (Start: site.Address, End: site.Address + (ulong)site.ByteLength))
            .OrderBy(static span => span.Start).ToArray();
        trapped.RemoveAll(trap => InsideAnySpan(spans, trap));
        trapped.Sort(static (left, right) => left.Address.CompareTo(right.Address));
    }

    private static bool InsideAnySpan((ulong Start, ulong End)[] sortedSpans, TscTrapSite trap)
    {
        var low = 0;
        var high = sortedSpans.Length - 1;
        while (low <= high)
        {
            var middle = (low + high) >>> 1;
            var span = sortedSpans[middle];
            if (trap.Address + (ulong)trap.Length <= span.Start)
                high = middle - 1;
            else if (trap.Address >= span.End)
                low = middle + 1;
            else
                return true;
        }

        return false;
    }

    internal static bool OverlapsAnySpan(IReadOnlyList<TscTrapSite> trapped, IEnumerable<(ulong Start, ulong End)> spans)
    {
        var sorted = spans.OrderBy(static span => span.Start).ToArray();
        return trapped.Any(trap => InsideAnySpan(sorted, trap));
    }

    internal static byte[] TrapBytes(TscTrapSite trap)
    {
        // UD2, then a NOP when the original read is RDTSCP's three bytes. The length never changes, so no
        // branch target moves.
        var bytes = new byte[trap.Length];
        bytes.AsSpan().Fill(0x90);
        bytes[0] = 0x0F;
        bytes[1] = 0x0B;
        return bytes;
    }

    private static int ApplyTscTraps(IVirtualMemory memory, IReadOnlyList<TscTrapSite> trapSites)
    {
        if (trapSites.Count == 0)
            return 0;
        var applied = new List<TscTrapSite>(trapSites.Count);
        foreach (var trap in trapSites)
        {
            if (memory.TryWrite(trap.Address, TrapBytes(trap)))
                applied.Add(trap);
        }

        TscTrapRegistry.Register(applied);
        return applied.Count;
    }

    private static void LogTscRewrite(string hostName, int patched, int trapped, int candidates)
    {
        if (!RdtscRewrite.IsRequired || candidates == 0)
            return;
        var uncovered = patched + trapped < candidates;
        Console.Error.WriteLine(
            $"[LOADER]{(uncovered ? "[WARN]" : string.Empty)} {hostName} RDTSC/RDTSCP guest TSC rewrite: " +
            $"patched={patched} trapped={trapped} candidates={candidates}" +
            (uncovered ? "; the unpatched reads return the host counter rate." : "."));
    }
}

/// <summary>An RDTSC or RDTSCP that no relocation span covers, overwritten in place by UD2.</summary>
internal readonly record struct TscTrapSite(ulong Address, int Length, bool IsRdtscp);
