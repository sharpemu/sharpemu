// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.HLE.GpuMemory;

public sealed partial class GuestPageTracker
{
    // Does the work for every number below the count, with so many helpers and in any order. False when it failed for one of them.
    internal delegate bool RunShared(int count, int helpers, Action<int> work);

    // Enough protection work to amortize a helper wake.
    private const int PagesPerSweepPart = 64;

    // Cuts a sweep into runs of blocks that threads can take side by side. A scheduling hint only: whoever takes a part rechecks the actual window, coverage
    // and dirtiness. None where the sweep has too few blocks for as many parts as the caller needs.
    internal void FindSweepParts(SweepPlan plan, PageCoverage coverage, List<ulong> firstBlocks, int fewest = 1)
    {
        firstBlocks.Clear();
        _cpuDirtySummary.SweepOver(coverage);
        if (!HasSweepBlocks(plan, coverage, fewest)) return;
        var nextSpan = 0;
        var pages = PagesPerSweepPart;
        for (var offset = 0; offset < plan.Blocks.Length; offset++)
        {
            var word = plan.Words[offset];
            var pending = plan.Blocks[offset] & coverage.BlockWord(word) &
                (~(ulong)Volatile.Read(ref _presentRegions[word]) | _cpuDirtySummary.Word(word));
            while (pending != 0)
            {
                var block = (ulong)word * 64 + (ulong)System.Numerics.BitOperations.TrailingZeroCount(pending);
                pending &= pending - 1;
                if (!_cpuDirtySummary.DirtiedSince(block, plan.SweptEpoch) || coverage.BlockAt(block) is not { } covered) continue;
                var region = Volatile.Read(ref _regions[block]);
                var dirty = region is null ? covered.Pages : region.CpuDirtyPages(in covered.Pages);
                if (dirty.None) continue;
                dirty &= SpanPages(plan.Spans, ref nextSpan, block);
                if (region is not null) dirty &= ~region.LeftAlone;
                if (dirty.None) continue;
                if (pages >= PagesPerSweepPart)
                {
                    firstBlocks.Add(block);
                    pages = 0;
                }

                pages += dirty.CountPages();
            }
        }

        if (firstBlocks.Count > 1 && pages < PagesPerSweepPart) firstBlocks.RemoveAt(firstBlocks.Count - 1);
    }

    private bool HasSweepBlocks(SweepPlan plan, PageCoverage coverage, int count)
    {
        for (var offset = 0; offset < plan.Blocks.Length; offset++)
        {
            var word = plan.Words[offset];
            var pending = plan.Blocks[offset] & coverage.BlockWord(word) &
                (~(ulong)Volatile.Read(ref _presentRegions[word]) | _cpuDirtySummary.Word(word));
            for (; pending != 0; pending &= pending - 1)
            {
                var block = (ulong)word * 64 + (ulong)System.Numerics.BitOperations.TrailingZeroCount(pending);
                if (_cpuDirtySummary.DirtiedSince(block, plan.SweptEpoch) && --count <= 0) return true;
            }
        }

        return false;
    }

    private readonly record struct ProtectedBlock(TrackedRegion Region, PageMask Pages)
    {
        public void Visit(Action<ulong, ulong> visit, Action? blockVisited)
        {
            foreach (var (start, end) in Pages)
            {
                SweepPagesTaken.Add(end - start);
                visit(Region.BaseAddress + (ulong)start * PageBytes, (ulong)(end - start) * PageBytes);
            }

            blockVisited?.Invoke();
        }
    }

    // Several threads close the pages of a sweep. The caller visits all parts in address order after that.
    // An upload failure returns every block that has not been fully handed off.
    internal sealed class SharedSweep(GuestPageTracker tracker, int helpers, RunShared run)
    {
        // Only a sweep of so many parts calls all helpers: they run on the processors of the guest's threads, and a page that the guest stores to between its
        // closing and its copy opens again.
        internal const int ManyParts = 8;

        private readonly List<ulong> _firstBlocks = [];
        private readonly List<List<ProtectedBlock>> _held = [];
        private SweepPlan _plan = null!;
        private PageCoverage _coverage = null!;
        private Action<int>? _take;
        private Exception? _failure;

        // A smaller sweep has one helper, or with onHelper unset none: then the caller closes each block right in front of its visit.
        internal void Sweep(SweepPlan plan, PageCoverage coverage, Action<ulong, ulong> visit, Action? blockVisited, bool onHelper)
        {
            var fewest = onHelper ? 2 : ManyParts;
            if (helpers > 0) tracker.FindSweepParts(plan, coverage, _firstBlocks, fewest);
            if (_firstBlocks.Count < fewest)
            {
                tracker.ForEachCoveredCpuDirtyPageRun(plan, coverage, visit, blockVisited);
                return;
            }

            while (_held.Count < _firstBlocks.Count) _held.Add([]);
            (_plan, _coverage, _failure) = (plan, coverage, null);
            var (part, next) = (0, 0);
            try
            {
                if (!run(_firstBlocks.Count, _firstBlocks.Count < ManyParts ? 1 : helpers, _take ??= Take)) throw new InvalidOperationException("Sweep protection failed.", _failure);
                for (; part < _firstBlocks.Count; part++, next = 0)
                    for (; next < _held[part].Count; next++) _held[part][next].Visit(visit, blockVisited);
            }
            finally
            {
                for (var index = 0; index < _firstBlocks.Count; index++) ReturnUnvisited(_held[index], index < part ? int.MaxValue : index == part ? next : 0);
            }
        }

        private void Take(int part)
        {
            try
            {
                tracker.TakeSweepBlocks(_plan, _coverage, null!, null, _held[part], part == 0 ? 0 : _firstBlocks[part],
                    part + 1 < _firstBlocks.Count ? _firstBlocks[part + 1] : TrackerLayout.BlockCount);
            }
            catch (Exception exception)
            {
                _failure = exception;
                throw;
            }
        }

        private static void ReturnUnvisited(List<ProtectedBlock> held, int next)
        {
            for (; next < held.Count; next++)
            {
                var (region, pages) = held[next];
                using var guard = region.Lock.Hold();
                region.ReturnCpuDirtyPages(in pages);
            }
            held.Clear();
        }
    }
}
