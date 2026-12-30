// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.HLE.GpuMemory;

// One bit per tracked block: set while the block has at least one CPU-dirty page.
// Regions update their bit under their own lock whenever their CPU-dirty mask
// changes, so a clear bit lets a reader skip the block without taking any lock.
// A reader that must observe a CPU write is ordered after it by the guest's own
// submission, which happens after the write fault published the bit.
public sealed class CpuDirtySummary
{
    private const int WordBits = 64;
    private readonly long[] _words = new long[(TrackerLayout.BlockCount + WordBits - 1) / WordBits];
    private readonly long[] _blockEpochs = new long[TrackerLayout.BlockCount];
    private long _epoch;

    public long Epoch => Volatile.Read(ref _epoch);

    // The render thread selects the coverage before either half of a split sweep starts.
    private PageCoverage? _sweptCoverage;

    internal void SweepOver(PageCoverage coverage)
    {
        if (ReferenceEquals(_sweptCoverage, coverage)) return;
        coverage.ForgetClean();
        Interlocked.Exchange(ref _sweptCoverage, coverage);
    }

    // The block's own epoch reads as unknown (-1) meanwhile: who saw the new epoch must not find the block's old one.
    public long NoteDirtied(ulong block)
    {
        Volatile.Write(ref _blockEpochs[block], -1);
        // A sweep that sees the new epoch must already see the block as a candidate.
        Volatile.Read(ref _sweptCoverage)?.NoteDirtied(block);
        var epoch = Interlocked.Increment(ref _epoch);
        Volatile.Write(ref _blockEpochs[block], epoch);
        return epoch;
    }

    public long BlockEpoch(ulong block) => Volatile.Read(ref _blockEpochs[block]) + 1;

    public bool DirtiedSince(ulong block, long epoch) => Volatile.Read(ref _blockEpochs[block]) is var noted && (noted <= 0 || noted > epoch);

    public void Set(ulong block, bool dirty)
    {
        var bit = 1L << (int)(block % WordBits);
        ref var word = ref _words[block / WordBits];
        // Only the holder of the block's region lock changes its bit, and most changes keep it.
        if (((Volatile.Read(ref word) & bit) != 0) == dirty)
        {
            return;
        }

        if (dirty)
        {
            Interlocked.Or(ref word, bit);
        }
        else
        {
            Interlocked.And(ref word, ~bit);
        }
    }

    public bool IsDirty(ulong block) => (Volatile.Read(ref _words[block / WordBits]) & (1L << (int)(block % WordBits))) != 0;

    public ulong Word(int index) => (ulong)Volatile.Read(ref _words[index]);
}
