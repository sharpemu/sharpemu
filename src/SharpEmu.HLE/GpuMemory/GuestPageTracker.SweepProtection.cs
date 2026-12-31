// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.HLE.GpuMemory;

public sealed partial class GuestPageTracker
{
    [ThreadStatic] private static List<(ulong Block, int Pages)>? t_splitWeights;

    // A scheduling hint only. Both halves recheck the actual window, coverage and dirtiness.
    // The two pieces must have enough protection work to amortize a helper wake.
    internal ulong FindSweepSplit(SweepPlan plan, PageCoverage coverage)
    {
        var weights = t_splitWeights ??= [];
        weights.Clear();
        var nextSpan = 0;
        long pages = 0;
        for (var offset = 0; offset < plan.Blocks.Length; offset++)
        {
            var word = plan.FirstWord + offset;
            var pending = plan.Blocks[offset] & coverage.BlockWord(word) &
                (~(ulong)Volatile.Read(ref _presentRegions[word]) | _cpuDirtySummary.Word(word));
            while (pending != 0)
            {
                var block = (ulong)word * 64 + (ulong)System.Numerics.BitOperations.TrailingZeroCount(pending);
                pending &= pending - 1;
                if (!_cpuDirtySummary.DirtiedSince(block, plan.SweptEpoch) || coverage.BlockAt(block) is not { } covered) continue;
                var region = Volatile.Read(ref _regions[block]);
                if (region is not null && covered.CleanRegionVersion == region.CpuDirtyVersion &&
                    covered.CleanCoverageVersion == covered.Version) continue;
                var dirty = region is null ? covered.Pages : region.CpuDirtyPages(in covered.Pages);
                if (dirty.None) continue;
                dirty &= SpanPages(plan.Spans, ref nextSpan, block);
                if (region is not null) dirty &= ~region.LeftAlone;
                var count = dirty.CountPages();
                if (count == 0) continue;
                pages += count;
                weights.Add((block, count));
            }
        }

        const int minimumPagesPerSide = 64;
        long lower = 0, best = minimumPagesPerSide - 1;
        ulong split = 0;
        foreach (var (block, count) in weights)
        {
            var smaller = Math.Min(lower, pages - lower);
            if (smaller > best)
            {
                best = smaller;
                split = block;
            }
            lower += count;
        }
        return split;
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

    // The caller visits both halves in address order after protection finishes.
    // An upload failure returns every block that has not been fully handed off.
    internal sealed class WindowProtection(GuestPageTracker tracker) : IDisposable
    {
        private readonly List<ProtectedBlock> _lower = [], _upper = [];
        private readonly AutoResetEvent _work = new(false);
        private readonly ManualResetEventSlim _done = new(false);
        private Thread? _thread;
        private SweepPlan? _plan;
        private PageCoverage _coverage = null!;
        private ulong _split;
        private Exception? _failure;

        internal void Sweep(SweepPlan plan, PageCoverage coverage, Action<ulong, ulong> visit, Action? blockVisited)
        {
            _split = tracker.FindSweepSplit(plan, coverage);
            if (_split == 0)
            {
                tracker.ForEachCoveredCpuDirtyPageRun(plan, coverage, visit, blockVisited);
                return;
            }

            if (_thread is null)
            {
                _thread = new Thread(Run) { IsBackground = true, Name = "SharpEmu window protection" };
                _thread.Start();
            }

            _plan = plan;
            _coverage = coverage;
            _failure = null;
            _done.Reset();
            _work.Set();
            var lower = 0;
            var upper = 0;
            try
            {
                try
                {
                    tracker.TakeSweepBlocks(plan, coverage, null!, null, _lower, 0, _split);
                }
                finally
                {
                    _done.Wait();
                }

                if (_failure is not null) throw new InvalidOperationException("Window protection failed.", _failure);
                for (; lower < _lower.Count; lower++) _lower[lower].Visit(visit, blockVisited);
                for (; upper < _upper.Count; upper++) _upper[upper].Visit(visit, blockVisited);
            }
            finally
            {
                ReturnUnvisited(_lower, lower);
                ReturnUnvisited(_upper, upper);
                _plan = null;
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

        private void Run()
        {
            Host.HostLaneReservation.ApplyToHostWorkerThread();
            while (true)
            {
                _work.WaitOne();
                if (_plan is null) return;
                try
                {
                    tracker.TakeSweepBlocks(_plan, _coverage, null!, null, _upper, _split, TrackerLayout.BlockCount);
                }
                catch (Exception exception)
                {
                    _failure = exception;
                }
                finally
                {
                    _done.Set();
                }
            }
        }

        public void Dispose()
        {
            _plan = null;
            _work.Set();
            _thread?.Join();
            _work.Dispose();
            _done.Dispose();
        }
    }
}
