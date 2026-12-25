// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Numerics;
using System.Runtime.InteropServices;
using SharpEmu.HLE.Diagnostics;

namespace SharpEmu.Libs.Gpu.Rendering;

public enum PendingWriteKind : byte
{
    Other,
    Target,
    Buffer,
    Image,
    Range,
    Fill,
    Copy,
    // A store whose address is known once its item is recorded.
    Unplaced,
    // One whose address the GPU reports once its item has run.
    Unreported,
    Count,
}

public sealed class PendingGpuWrites
{
    private const int FineShift = 14;
    private const int CoarseShift = 20;
    private const ulong MaxFineBlocks = 16;
    private const ulong MaxFineBlocksPerRead = 256;
    private const int BucketBits = 20;
    private const ulong MaxBlocksPerMark = 1ul << 14;
    private const int SweepThreshold = 512;

    private readonly Level _fine = new(FineShift);
    private readonly Level _coarse = new(CoarseShift);
    private readonly ReaderWriterLockSlim _gate = new(LockRecursionPolicy.NoRecursion);
    private const int ReaderStride = 32;
    private readonly int[] _readers = new int[32 * ReaderStride];
    private int _writing;

    private readonly Dictionary<(ulong Address, ulong Size), Entry> _entries = new();
    private long _everythingSince;
    private int _sweepAt = SweepThreshold;
    private int _fineEntries;
    private long _released;
    private long _generation;
    private Entry? _lastPending;

    private static long _marked;
    private static long _remarked;
    private static long _markedBlocks;
    private static long _markedEverything;
    private static long _swept;
    private static readonly ThreadCounter _readsChecked = new();
    private static readonly ThreadCounter _readsPending = new();
    private static readonly ThreadCounter _lockedScans = new();
    private static readonly ThreadCounter _scannedEntries = new();
    private static readonly ThreadCounter[] _pendingByKind = Enumerable.Range(0, (int)PendingWriteKind.Count).Select(_ => new ThreadCounter()).ToArray();

    private sealed class Entry(ulong address, ulong size, Level level, long sequence, bool compact)
    {
        public readonly ulong Address = address;
        public readonly ulong Size = size;
        public readonly Level Level = level;
        public long Sequence = sequence;
        // Only the boolean cache uses this sequence. Renew it after every covered bucket is current.
        public long WitnessSequence = sequence;
        public long Oldest = sequence;
        public PendingWriteKind Kind;
        public bool FullyIndexed;
        private SortedSequenceList? _sequences = compact ? null : new(sequence);
        // Nonnegative bits describe the complete, unpruned history, relative to the first sequence.
        // Promotion freezes the bits before merging them into the ordered history under its lock.
        private readonly long _first = sequence;
        private long _window = compact ? 1 : -1;
        private long _prunedThrough;

        public void NoteSequence(long value, long released, bool locked = false)
        {
            var bits = Volatile.Read(ref _window);
            if (bits >= 0 && released < _first &&
                value >= _first && value - _first < 63)
            {
                var bit = 1L << (int)(value - _first);
                if (locked)
                {
                    Volatile.Write(ref _window, bits | bit);
                    return;
                }
                while (bits >= 0)
                {
                    var found = Interlocked.CompareExchange(ref _window, bits | bit, bits);
                    if (found == bits)
                    {
                        return;
                    }
                    bits = found;
                }
            }
            if (locked) NotePromoted();
            else lock (this) NotePromoted();

            void NotePromoted()
            {
                // The common short history needs neither a List nor its backing array.
                var sequences = _sequences ??= new(_first);
                if (_window >= 0)
                {
                    var extras = (ulong)Interlocked.Exchange(ref _window, -1) & ~1UL;
                    while (extras != 0)
                    {
                        sequences.Add(_first + BitOperations.TrailingZeroCount(extras));
                        extras &= extras - 1;
                    }
                }
                if (sequences.Count != 0 && sequences.First <= released)
                {
                    var through = sequences.BinarySearch(released);
                    var count = through >= 0 ? through + 1 : ~through;
                    _prunedThrough = Math.Max(_prunedThrough, sequences[count - 1]);
                    sequences.RemoveFirst(count);
                }

                if (sequences.Count == 0 || value > sequences.Last)
                {
                    sequences.Add(value);
                }
                else
                {
                    var index = sequences.BinarySearch(value);
                    if (index < 0) sequences.Insert(~index, value);
                }
            }
        }

        public bool HasBetween(long after, long before)
        {
            var oldest = Volatile.Read(ref Oldest);
            var newest = Volatile.Read(ref Sequence);
            if ((oldest > after && oldest < before) || (newest > after && newest < before)) return true;
            var bits = Volatile.Read(ref _window);
            if (bits >= 0)
            {
                if (before <= _first || after >= _first + 62 || after >= before) return false;
                var low = after < _first ? 0 : (int)(after - _first + 1);
                var high = (int)Math.Min(before - _first, 63);
                return ((ulong)bits & (ulong.MaxValue << low) & ((1UL << high) - 1)) != 0;
            }
            lock (this)
            {
                if (after < _prunedThrough) return true;
                var sequences = _sequences!;
                var index = sequences.BinarySearch(after);
                index = index >= 0 ? index + 1 : ~index;
                return index < sequences.Count && sequences[index] < before;
            }
        }

        public ulong FirstBlock => Address >> Level.Shift;

        public ulong LastBlock => (Address + Size - 1) >> Level.Shift;
    }

    private sealed class Level(int shift)
    {
        public readonly int Shift = shift;
        public readonly uint[] Coverage = new uint[1 << BucketBits];
        public readonly long[] Newest = new long[1 << BucketBits];
        public readonly Dictionary<ulong, List<Entry>> ByBlock = new();
        // Number of exact block lists sharing each coverage mask. Clear it only after the last list leaves.
        public readonly Dictionary<int, int> ByBucket = new();

        public void NoteNewest(int bucket, long sequence) => RaiseTo(ref Newest[bucket], sequence);

        public List<Entry> GetOrAddBlock(ulong block, int bucket)
        {
            if (ByBlock.TryGetValue(block, out var entries)) return entries;
            entries = new List<Entry>();
            // Reserve the mask's count before inserting the list. Neither index owns a new block on failure.
            ref int blocks = ref CollectionsMarshal.GetValueRefOrAddDefault(ByBucket, bucket, out bool existed);
            try { ByBlock.Add(block, entries); }
            catch
            {
                if (!existed) ByBucket.Remove(bucket);
                throw;
            }
            blocks++;
            return entries;
        }

        // A bucket is the union of 32 subranges of its blocks. Aliases can only add candidates.
        public uint CoveredParts(ulong block, ulong address, ulong lastByte)
        {
            if (lastByte < address) return uint.MaxValue;
            var low = block == address >> Shift ? (int)(address >> (Shift - 5)) & 31 : 0;
            var high = block == lastByte >> Shift ? (int)(lastByte >> (Shift - 5)) & 31 : 31;
            return (uint.MaxValue << low) & (uint.MaxValue >> (31 - high));
        }

        public bool MayHavePending(ulong address, ulong size, long released)
        {
            var lastByte = address + size - 1;
            var first = address >> Shift;
            var last = lastByte >> Shift;
            if (last < first)
            {
                last = ulong.MaxValue >> Shift;
            }

            for (var block = first; block <= last; block++)
            {
                var index = Bucket(block);
                var covered = Volatile.Read(ref Coverage[index]);
                if (covered != 0 && Volatile.Read(ref Newest[index]) > released &&
                    (covered == uint.MaxValue || (covered & CoveredParts(block, address, lastByte)) != 0))
                {
                    return true;
                }
            }

            return false;
        }

        public bool AnyBetween(ulong address, ulong size, long afterSequence, long beforeSequence)
        {
            var first = address >> Shift;
            var last = (address + size - 1) >> Shift;
            if (last < first)
            {
                last = ulong.MaxValue >> Shift;
            }

            for (var block = first; block <= last; block++)
            {
                if (!ByBlock.TryGetValue(block, out var entries))
                {
                    continue;
                }

                foreach (var entry in entries)
                {
                    var entrySequence = Volatile.Read(ref entry.Sequence);
                    if (entrySequence > afterSequence && Volatile.Read(ref entry.Oldest) < beforeSequence &&
                        entry.Address < address + size && address < entry.Address + entry.Size &&
                        entry.HasBetween(afterSequence, beforeSequence))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        public void Scan(ulong address, ulong size, long released, ref long sequence, ref Entry? match)
        {
            var first = address >> Shift;
            var last = (address + size - 1) >> Shift;
            if (last < first)
            {
                last = ulong.MaxValue >> Shift;
            }

            for (var block = first; block <= last; block++)
            {
                if (!ByBlock.TryGetValue(block, out var entries))
                {
                    continue;
                }

                _scannedEntries.Add(entries.Count);
                foreach (var entry in entries)
                {
                    var entrySequence = Volatile.Read(ref entry.Sequence);
                    if (entrySequence > released && entrySequence > sequence &&
                        entry.Address < address + size && address < entry.Address + entry.Size)
                    {
                        sequence = entrySequence;
                        match = entry;
                    }
                }
            }
        }
    }

    public long Released => Volatile.Read(ref _released);

    private long _unplaced;
    private long _unreported;

    public bool HasUnplaced => HasUnplacedAfter(0);

    internal bool HasUnplacedAfter(long sequence) =>
        Math.Max(Volatile.Read(ref _unplaced), Volatile.Read(ref _unreported)) > Math.Max(sequence, Released);

    // Leaves out the stores that only a report places.
    internal bool HasUnplacedUntilRecorded => Volatile.Read(ref _unplaced) > Released;

    internal bool HasUnknownExtent => HasUnplaced || Volatile.Read(ref _everythingSince) > Released;

    public long Generation => Volatile.Read(ref _generation);

    private const int RemarkSlots = 64;

    private sealed class RemarkCache
    {
        public readonly PendingGpuWrites?[] Owners = new PendingGpuWrites?[RemarkSlots];
        public readonly Entry?[] Entries = new Entry?[RemarkSlots];
    }

    [ThreadStatic]
    private static RemarkCache? t_remarkCache;

    private static int RemarkSlot(ulong address, ulong size) =>
        (int)(((address ^ (size * 0x9E3779B97F4A7C15ul)) * 0xBF58476D1CE4E5B9ul) >> 58);

    // Only Sweep removes entries, under the write gate, and it zeros WitnessSequence first, so under the read gate a
    // live cached entry is the dictionary's entry for its range.
    private Entry? FindForRemark(in PendingMark mark)
    {
        var cache = t_remarkCache ??= new RemarkCache();
        var slot = RemarkSlot(mark.Address, mark.Size);
        if (ReferenceEquals(cache.Owners[slot], this) && cache.Entries[slot] is { } cached &&
            cached.Address == mark.Address && cached.Size == mark.Size && Volatile.Read(ref cached.WitnessSequence) != 0)
        {
            return cached;
        }

        if (!_entries.TryGetValue((mark.Address, mark.Size), out var entry))
        {
            return null;
        }

        cache.Owners[slot] = this;
        cache.Entries[slot] = entry;
        return entry;
    }

    // Publishes the marks of one resolved command under one read gate. A range without an entry falls back to Mark,
    // which handles insertion and oversized ranges.
    public void MarkBatch(ReadOnlySpan<PendingMark> marks, long sequence)
    {
        var missing = 0UL;
        var remarked = 0;
        var slot = EnterRead();
        try
        {
            for (var index = 0; index < marks.Length; index++)
            {
                ref readonly var mark = ref marks[index];
                if (mark.Size == 0 || RepeatsEarlierMark(marks, index))
                {
                    continue;
                }

                if (index < 64 && FindForRemark(in mark) is { } entry)
                {
                    Interlocked.Increment(ref _generation);
                    Remark(entry, sequence, mark.Kind);
                    if (mark.Kind != PendingWriteKind.Target) Direct.GuestChangeStamps.Note(mark.Address, mark.Size);
                    remarked++;
                }
                else if (index < 64)
                {
                    missing |= 1UL << index;
                }
            }
        }
        finally
        {
            ExitRead(slot);
        }

        if (remarked != 0) Interlocked.Add(ref _remarked, remarked);
        for (; missing != 0; missing &= missing - 1)
        {
            ref readonly var mark = ref marks[BitOperations.TrailingZeroCount(missing)];
            Mark(mark.Address, mark.Size, sequence, mark.Kind);
        }

        for (var index = 64; index < marks.Length; index++)
        {
            ref readonly var mark = ref marks[index];
            if (!RepeatsEarlierMark(marks, index))
            {
                Mark(mark.Address, mark.Size, sequence, mark.Kind);
            }
        }
    }

    private static bool RepeatsEarlierMark(ReadOnlySpan<PendingMark> marks, int index)
    {
        var mark = marks[index];
        for (var earlier = 0; earlier < index; earlier++)
        {
            if (marks[earlier] == mark)
            {
                return true;
            }
        }

        return false;
    }

    // The sequence history, bucket updates and witness of a mark that renews an existing entry.
    private void Remark(Entry remarked, long sequence, PendingWriteKind kind)
    {
        // A fully indexed range that fits one read is renewed under its own lock: every sequence is retained,
        // and only a newer witness repeats the bucket updates an older completed write already covered. Every
        // renewal of such a range takes this path, so its sequence is never stored both ways at once.
        if (remarked.FullyIndexed && remarked.LastBlock - remarked.FirstBlock < MaxFineBlocksPerRead)
        {
            lock (remarked)
            {
                var released = Released;
                remarked.NoteSequence(sequence, released, locked: true);
                if (remarked.Sequence <= released || sequence < remarked.Oldest)
                    Volatile.Write(ref remarked.Oldest, sequence);
                if (sequence > remarked.Sequence) Volatile.Write(ref remarked.Sequence, sequence);
                remarked.Kind = kind;
                if (sequence > remarked.WitnessSequence)
                {
                    for (var block = remarked.FirstBlock; block <= remarked.LastBlock; block++)
                        remarked.Level.NoteNewest(Bucket(block), sequence);
                    Volatile.Write(ref remarked.WitnessSequence, sequence);
                }
            }
            return;
        }
        remarked.NoteSequence(sequence, Volatile.Read(ref _released));
        if (Volatile.Read(ref remarked.Sequence) <= Volatile.Read(ref _released))
        {
            Volatile.Write(ref remarked.Oldest, sequence);
        }
        else
        {
            LowerTo(ref remarked.Oldest, sequence);
        }

        RaiseTo(ref remarked.Sequence, sequence);
        remarked.Kind = kind;
        for (var block = remarked.FirstBlock; block <= remarked.LastBlock; block++)
        {
            remarked.Level.NoteNewest(Bucket(block), sequence);
        }

        RaiseTo(ref remarked.WitnessSequence, sequence);
    }

    public void Mark(ulong address, ulong size, long sequence, PendingWriteKind kind = PendingWriteKind.Other)
    {
        if (kind is PendingWriteKind.Unplaced or PendingWriteKind.Unreported)
        {
            RaiseTo(ref kind == PendingWriteKind.Unplaced ? ref _unplaced : ref _unreported, sequence);
            return;
        }

        Record(address, size, sequence, kind);
        if (kind != PendingWriteKind.Target) Direct.GuestChangeStamps.Note(address, size);
    }

    private void Record(ulong address, ulong size, long sequence, PendingWriteKind kind)
    {
        if (size == 0)
        {
            return;
        }

        Interlocked.Increment(ref _generation);
        var coarseFirst = address >> CoarseShift;
        var coarseLast = (address + size - 1) >> CoarseShift;
        if (coarseLast < coarseFirst || coarseLast - coarseFirst >= MaxBlocksPerMark)
        {
            MarkEverything(sequence);
            return;
        }

        var slot = EnterRead();
        try
        {
            if (_entries.TryGetValue((address, size), out var remarked))
            {
                Remark(remarked, sequence, kind);
                Interlocked.Increment(ref _remarked);
                return;
            }
        }
        finally
        {
            ExitRead(slot);
        }

        _gate.EnterWriteLock();
        try
        {
            // The exchange pairs with reader registration. A racing reader either
            // observes the closed gate or is counted while the writer drains it.
            Interlocked.Exchange(ref _writing, 1);
            for (var i = 0; i < _readers.Length; i += ReaderStride)
            {
                var spin = new SpinWait();
                while (Volatile.Read(ref _readers[i]) != 0) spin.SpinOnce();
            }

            if (_entries.TryGetValue((address, size), out var remarked))
            {
                Remark(remarked, sequence, kind);
                Interlocked.Increment(ref _remarked);
                return;
            }

            var fine = ((address + size - 1) >> FineShift) - (address >> FineShift) < MaxFineBlocks;
            var compact = sequence is > 0 and < long.MaxValue - 63;
            var entry = new Entry(address, size, fine ? _fine : _coarse, sequence, compact) { Kind = kind };
            _entries.Add((address, size), entry);
            if (fine)
            {
                Volatile.Write(ref _fineEntries, _fineEntries + 1);
            }

            var level = entry.Level;
            for (var block = entry.FirstBlock; block <= entry.LastBlock; block++)
            {
                var index = Bucket(block);
                level.GetOrAddBlock(block, index).Add(entry);
                level.NoteNewest(index, sequence);
                ref var covered = ref level.Coverage[index];
                Volatile.Write(ref covered, covered | level.CoveredParts(block, address, address + size - 1));
                _markedBlocks++;
            }

            // An allocation failure partway through insertion can leave only a subset of the buckets indexed.
            entry.FullyIndexed = true;
            _marked++;
            if (_entries.Count > _sweepAt)
            {
                Sweep();
                _sweepAt = Math.Max(SweepThreshold, _entries.Count * 2);
            }
        }
        finally
        {
            Volatile.Write(ref _writing, 0);
            _gate.ExitWriteLock();
        }
    }

    private static void LowerTo(ref long target, long value)
    {
        var current = Volatile.Read(ref target);
        while (value < current)
        {
            var seen = Interlocked.CompareExchange(ref target, value, current);
            if (seen == current)
            {
                return;
            }

            current = seen;
        }
    }

    private static void RaiseTo(ref long target, long value)
    {
        var current = Volatile.Read(ref target);
        while (value > current)
        {
            var seen = Interlocked.CompareExchange(ref target, value, current);
            if (seen == current)
            {
                return;
            }

            current = seen;
        }
    }

    public void MarkEverything(long sequence)
    {
        Interlocked.Increment(ref _generation);
        RaiseTo(ref _everythingSince, sequence);
        Interlocked.Increment(ref _markedEverything);
        Direct.GuestChangeStamps.Note(0, ulong.MaxValue);
    }

    public void Release(long sequence)
    {
        // While a deferred dispatch run is open, its members' marks stay pending, so the in-order checks of later members and
        // of the command thread's register tables see every write before them; the release lands when the run closes.
        var held = Volatile.Read(ref _holdFrom);
        if (sequence >= held)
        {
            RaiseTo(ref _heldRelease, sequence);
            RaiseTo(ref _released, held - 1);
            return;
        }

        if (sequence > Volatile.Read(ref _released))
        {
            Volatile.Write(ref _released, sequence);
        }
    }

    private long _holdFrom = long.MaxValue;
    private long _heldRelease;

    // No release reaches the first member of the open deferred dispatch run, or anything after it, until EndHold.
    public void HoldFrom(long sequence) => Volatile.Write(ref _holdFrom, sequence);

    public void EndHold()
    {
        Volatile.Write(ref _holdFrom, long.MaxValue);
        Interlocked.MemoryBarrier();
        RaiseTo(ref _released, Interlocked.Exchange(ref _heldRelease, 0));
    }

    private void Sweep()
    {
        var released = Volatile.Read(ref _released);
        var stale = new List<Entry>();
        foreach (var entry in _entries.Values)
        {
            if (entry.Sequence <= released)
            {
                stale.Add(entry);
            }
        }

        foreach (var entry in stale)
        {
            Volatile.Write(ref entry.WitnessSequence, 0);
            _entries.Remove((entry.Address, entry.Size));
            var level = entry.Level;
            if (level == _fine)
            {
                Volatile.Write(ref _fineEntries, _fineEntries - 1);
            }

            for (var block = entry.FirstBlock; block <= entry.LastBlock; block++)
            {
                var index = Bucket(block);
                if (!level.ByBlock.TryGetValue(block, out var entries))
                {
                    // A failed insertion may never have reached this block. Preserve the sweep's
                    // missing-bucket error, and leave any aliased block's membership alone.
                    _ = level.ByBucket[index];
                    continue;
                }
                entries.Remove(entry);
                if (entries.Count == 0)
                {
                    level.ByBlock.Remove(block);
                    if (--level.ByBucket[index] == 0)
                    {
                        level.ByBucket.Remove(index);
                        Volatile.Write(ref level.Coverage[index], 0);
                    }
                }
            }
        }

        _swept += stale.Count;
    }

    public bool MayHavePending(ulong address, ulong size)
    {
        if (size == 0)
        {
            return false;
        }

        var released = Volatile.Read(ref _released);
        if (Volatile.Read(ref _everythingSince) > released)
        {
            return true;
        }

        var wideRead = ((address + size - 1) >> FineShift) - (address >> FineShift) >= MaxFineBlocksPerRead || address + size < address;
        return (wideRead ? Volatile.Read(ref _fineEntries) != 0 : _fine.MayHavePending(address, size, released)) ||
            _coarse.MayHavePending(address, size, released);
    }

    // A marked write with a sequence strictly between the two, released or not.
    public bool HasPendingBetween(ulong address, ulong size, long afterSequence, long beforeSequence)
    {
        if (size == 0)
        {
            return false;
        }

        var everything = Volatile.Read(ref _everythingSince);
        if (everything > afterSequence && everything < beforeSequence)
        {
            return true;
        }

        var wideRead = ((address + size - 1) >> FineShift) - (address >> FineShift) >= MaxFineBlocksPerRead || address + size < address;
        var slot = EnterRead();
        try
        {
            if (wideRead)
            {
                foreach (var entry in _entries.Values)
                {
                    var entrySequence = Volatile.Read(ref entry.Sequence);
                    if (entrySequence > afterSequence && Volatile.Read(ref entry.Oldest) < beforeSequence &&
                        entry.Address < address + size && address < entry.Address + entry.Size &&
                        entry.HasBetween(afterSequence, beforeSequence))
                    {
                        return true;
                    }
                }

                return false;
            }

            return _fine.AnyBetween(address, size, afterSequence, beforeSequence) || _coarse.AnyBetween(address, size, afterSequence, beforeSequence);
        }
        finally
        {
            ExitRead(slot);
        }
    }

    public PendingWriteKind? KindBetween(ulong address, ulong size, long afterSequence, long beforeSequence)
    {
        var slot = EnterRead();
        try
        {
            foreach (var entry in _entries.Values)
            {
                if (Volatile.Read(ref entry.Sequence) > afterSequence && Volatile.Read(ref entry.Oldest) < beforeSequence &&
                    entry.Address < address + size && address < entry.Address + entry.Size &&
                    entry.HasBetween(afterSequence, beforeSequence))
                {
                    return entry.Kind;
                }
            }

            return null;
        }
        finally
        {
            ExitRead(slot);
        }
    }

    private bool TryEnterRead(out int slot)
    {
        slot = (Environment.CurrentManagedThreadId & 31) * ReaderStride;
        Interlocked.Increment(ref _readers[slot]);
        if (Volatile.Read(ref _writing) == 0) return true;
        Interlocked.Decrement(ref _readers[slot]);
        return false;
    }

    private int EnterRead()
    {
        if (TryEnterRead(out var slot)) return slot;
        _gate.EnterReadLock();
        return -1;
    }

    private void ExitRead(int slot)
    {
        if (slot < 0) _gate.ExitReadLock();
        else Interlocked.Decrement(ref _readers[slot]);
    }

    // A cached writer saves the bucket scan. Order its verdict against complete insertions and sweeps.
    internal bool HasPending(ulong address, ulong size)
    {
        var entry = Volatile.Read(ref _lastPending);
        if (size != 0 && entry is not null && entry.Address < address + size && address < entry.Address + entry.Size &&
            TryEnterRead(out var slot))
        {
            try
            {
                if (IsPendingWitness(entry, Volatile.Read(ref entry.WitnessSequence)))
                {
                    _readsChecked.Increment();
                    _readsPending.Increment();
                    _pendingByKind[(int)entry.Kind].Increment();
                    return true;
                }
            }
            finally { ExitRead(slot); }
        }
        return TryGetPending(address, size, out _, remember: true);
    }

    // A delayed release can lower Released after a sweep. Check retirement again after sampling it.
    private bool IsPendingWitness(Entry entry, long observed) =>
        observed > Released && Volatile.Read(ref entry.WitnessSequence) != 0;

    public bool TryGetPending(ulong address, ulong size, out long sequence) => TryGetPending(address, size, out sequence, remember: false);

    private bool TryGetPending(ulong address, ulong size, out long sequence, bool remember)
    {
        sequence = 0;
        if (size == 0)
        {
            return false;
        }

        _readsChecked.Increment();
        var released = Volatile.Read(ref _released);
        var everything = Volatile.Read(ref _everythingSince);
        if (everything > released)
        {
            sequence = everything;
            _readsPending.Increment();
            return true;
        }

        var wideRead = ((address + size - 1) >> FineShift) - (address >> FineShift) >= MaxFineBlocksPerRead || address + size < address;
        var fine = wideRead ? Volatile.Read(ref _fineEntries) != 0 : _fine.MayHavePending(address, size, released);
        var coarse = _coarse.MayHavePending(address, size, released);
        if (!fine && !coarse)
        {
            return false;
        }

        Entry? match = null;
        var slot = EnterRead();
        try
        {
            _lockedScans.Increment();
            released = Volatile.Read(ref _released);
            if (fine && wideRead)
            {
                foreach (var entry in _entries.Values)
                {
                    _scannedEntries.Increment();
                    var entrySequence = Volatile.Read(ref entry.Sequence);
                    if (entry.Level == _fine && entrySequence > released && entrySequence > sequence &&
                        entry.Address < address + size && address < entry.Address + entry.Size)
                    {
                        sequence = entrySequence;
                        match = entry;
                    }
                }
            }
            else if (fine)
            {
                _fine.Scan(address, size, released, ref sequence, ref match);
            }

            if (coarse)
            {
                _coarse.Scan(address, size, released, ref sequence, ref match);
            }
        }
        finally
        {
            ExitRead(slot);
        }

        if (sequence == 0)
        {
            return false;
        }

        _readsPending.Increment();
        if (remember && match!.FullyIndexed) Volatile.Write(ref _lastPending, match);
        _pendingByKind[(int)match!.Kind].Increment();
        return true;
    }

    private static int Bucket(ulong block) => (int)((block * 0x9E3779B97F4A7C15ul) >> (64 - BucketBits));

    public static string TakeReport()
    {
        var line = new System.Text.StringBuilder(FormattableString.Invariant(
            $"[PERF][PENDING_WRITES] marked={Interlocked.Exchange(ref _marked, 0)} remarked={Interlocked.Exchange(ref _remarked, 0)} blocks={Interlocked.Exchange(ref _markedBlocks, 0)} "));
        line.Append(FormattableString.Invariant(
            $"everything={Interlocked.Exchange(ref _markedEverything, 0)} swept={Interlocked.Exchange(ref _swept, 0)} reads_checked={_readsChecked.Take()} reads_pending={_readsPending.Take()} "));
        line.Append(FormattableString.Invariant(
            $"locked_scans={_lockedScans.Take()} scanned_entries={_scannedEntries.Take()} pending_by_kind="));
        for (var kind = 0; kind < (int)PendingWriteKind.Count; kind++)
        {
            line.Append(FormattableString.Invariant($"{(kind == 0 ? "" : ",")}{(PendingWriteKind)kind}:{_pendingByKind[kind].Take()}"));
        }

        return line.ToString();
    }
}

internal sealed class SortedSequenceList
{
    private long[] _items = new long[8];
    private int _start;
    private int _count;

    public SortedSequenceList(long first)
    {
        _items[0] = first;
        _count = 1;
    }

    public int Count => _count;

    public long First => _items[_start];

    public long Last => _items[_start + _count - 1];

    public long this[int index] => _items[_start + index];

    public int BinarySearch(long value)
    {
        var found = Array.BinarySearch(_items, _start, _count, value);
        return found >= 0 ? found - _start : ~(~found - _start);
    }

    public void RemoveFirst(int count)
    {
        _start += count;
        _count -= count;
        if (_count == 0)
        {
            _start = 0;
        }
    }

    public void Add(long value)
    {
        MakeRoom();
        _items[_start + _count++] = value;
    }

    public void Insert(int index, long value)
    {
        MakeRoom();
        var at = _start + index;
        Array.Copy(_items, at, _items, at + 1, _count - index);
        _items[at] = value;
        _count++;
    }

    private void MakeRoom()
    {
        if (_start + _count < _items.Length)
        {
            return;
        }

        var target = _count < _items.Length / 2 ? _items : new long[_items.Length * 2];
        Array.Copy(_items, _start, target, 0, _count);
        _items = target;
        _start = 0;
    }
}
