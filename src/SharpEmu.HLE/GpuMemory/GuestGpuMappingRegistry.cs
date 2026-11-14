// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.HLE.GpuMemory;

[Flags]
public enum GpuMappingAccess : byte
{
    None = 0,
    Read = 1,
    Write = 2,
}

public enum GpuMappingChangeKind : byte
{
    Mapped,
    Unmapped,
}

public readonly record struct GpuMappingChange(
    GpuMappingChangeKind Kind,
    ulong GuestAddress,
    ulong Length,
    ulong BackingOffset,
    GpuMappingAccess Access);

/// <summary>
/// Every guest mapping that sits on the shared guest backing and carries an Orbis GPU protection bit
/// (0x10 read, 0x20 write). The kernel writes it under its mapping lock; the GPU side reads it to
/// import backing pieces and to translate between guest pages and backing offsets.
/// </summary>
/// <remarks>
/// Intervals never overlap and are kept sorted by guest address, so the forward lookup is a binary
/// search. The reverse lookup scans: it runs once per imported backing piece, and a game holds a few
/// thousand GPU mappings at most, so a second index keyed by backing offset (which would have to
/// handle aliases that overlap in backing space) is not worth it yet.
/// Every change is also appended to a feed that the command thread drains, so reactions to a
/// mapping happen on that thread with no registry lock held across GPU work.
/// </remarks>
public sealed class GuestGpuMappingRegistry
{
    public static GuestGpuMappingRegistry Shared { get; } = new();

    private readonly record struct Interval(ulong Address, ulong Length, ulong BackingOffset, GpuMappingAccess Access)
    {
        public ulong End => Address + Length;
    }

    private readonly object _gate = new();
    private readonly List<Interval> _intervals = [];
    private readonly List<GpuMappingChange> _changes = [];
    private long _generation;

    /// <summary>Incremented by every change; read without the lock.</summary>
    public long Generation => Volatile.Read(ref _generation);

    public int Count
    {
        get { lock (_gate) return _intervals.Count; }
    }

    /// <summary>
    /// Records that [address, address + length) maps the backing from <paramref name="backingOffset"/> with
    /// the given GPU access, replacing whatever overlapped it. No access means the range leaves the registry.
    /// </summary>
    public void Map(ulong address, ulong length, ulong backingOffset, GpuMappingAccess access)
    {
        if (length == 0 || address > ulong.MaxValue - length)
            return;
        lock (_gate)
        {
            RemoveRangeLocked(address, address + length);
            if (access == GpuMappingAccess.None)
                return;
            var index = LowerBound(address);
            _intervals.Insert(index, new Interval(address, length, backingOffset, access));
            AppendLocked(GpuMappingChangeKind.Mapped, address, length, backingOffset, access);
        }
    }

    public void Unmap(ulong address, ulong length)
    {
        if (length == 0 || address > ulong.MaxValue - length)
            return;
        lock (_gate)
        {
            if (_intervals.Count != 0)
                RemoveRangeLocked(address, address + length);
        }
    }

    /// <summary>
    /// Changes the access of the registered parts of a range. A part left with no access leaves the registry.
    /// Unregistered parts stay unregistered: gaining GPU access needs a backing offset, so use <see cref="Map"/>.
    /// </summary>
    public void ChangeProtection(ulong address, ulong length, GpuMappingAccess access)
    {
        if (length == 0 || address > ulong.MaxValue - length)
            return;
        var end = address + length;
        lock (_gate)
        {
            var pieces = new List<Interval>();
            for (var index = LowerBound(address); index < _intervals.Count; index++)
            {
                var interval = _intervals[index];
                if (interval.Address >= end)
                    break;
                if (interval.End <= address)
                    continue;
                var start = Math.Max(interval.Address, address);
                var stop = Math.Min(interval.End, end);
                if (interval.Access != access)
                    pieces.Add(new Interval(start, stop - start, interval.BackingOffset + start - interval.Address, access));
            }

            foreach (var piece in pieces)
            {
                RemoveRangeLocked(piece.Address, piece.End);
                if (piece.Access == GpuMappingAccess.None)
                    continue;
                _intervals.Insert(LowerBound(piece.Address), piece);
                AppendLocked(GpuMappingChangeKind.Mapped, piece.Address, piece.Length, piece.BackingOffset, piece.Access);
            }
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            foreach (var interval in _intervals)
                AppendLocked(GpuMappingChangeKind.Unmapped, interval.Address, interval.Length, interval.BackingOffset, interval.Access);
            _intervals.Clear();
        }
    }

    /// <summary>Backing offset that <paramref name="guestAddress"/> maps, if it lies in a registered mapping.</summary>
    public bool TryGetBackingOffset(ulong guestAddress, out ulong backingOffset)
    {
        lock (_gate)
        {
            var index = UpperBound(guestAddress) - 1;
            if (index >= 0)
            {
                var interval = _intervals[index];
                if (guestAddress < interval.End)
                {
                    backingOffset = interval.BackingOffset + (guestAddress - interval.Address);
                    return true;
                }
            }
        }

        backingOffset = 0;
        return false;
    }

    public bool TryGetAccess(ulong guestAddress, out GpuMappingAccess access)
    {
        lock (_gate)
        {
            var index = UpperBound(guestAddress) - 1;
            if (index >= 0 && guestAddress < _intervals[index].End)
            {
                access = _intervals[index].Access;
                return true;
            }
        }

        access = GpuMappingAccess.None;
        return false;
    }

    /// <summary>
    /// Calls back once per guest range that maps part of [backingStart, backingStart + backingLength),
    /// clipped to it. Aliases give several ranges; the callback runs on a snapshot, without the lock.
    /// </summary>
    public void ForEachGuestRangeInBacking(ulong backingStart, ulong backingLength,
        Action<ulong, ulong, ulong> visit)
    {
        if (backingLength == 0 || backingStart > ulong.MaxValue - backingLength)
            return;
        var backingEnd = backingStart + backingLength;
        List<(ulong Address, ulong Length, ulong Offset)>? hits = null;
        lock (_gate)
        {
            foreach (var interval in _intervals)
            {
                if (interval.BackingOffset >= backingEnd || interval.BackingOffset + interval.Length <= backingStart)
                    continue;
                var start = Math.Max(interval.BackingOffset, backingStart);
                var stop = Math.Min(interval.BackingOffset + interval.Length, backingEnd);
                (hits ??= []).Add((interval.Address + (start - interval.BackingOffset), stop - start, start));
            }
        }

        if (hits is null)
            return;
        foreach (var (address, length, offset) in hits)
            visit(address, length, offset);
    }

    /// <summary>
    /// Calls back once per registered interval that overlaps [address, address + length), clipped to it, with
    /// the backing offset of the clipped start. The callback runs on a snapshot, without the lock.
    /// </summary>
    public void ForEachIntervalInGuestRange(ulong address, ulong length, Action<ulong, ulong, ulong> visit)
    {
        if (length == 0 || address > ulong.MaxValue - length)
            return;
        var end = address + length;
        List<(ulong Address, ulong Length, ulong Offset)>? hits = null;
        lock (_gate)
        {
            for (var index = LowerBound(address); index < _intervals.Count; index++)
            {
                var interval = _intervals[index];
                if (interval.Address >= end)
                    break;
                var start = Math.Max(interval.Address, address);
                var stop = Math.Min(interval.End, end);
                (hits ??= []).Add((start, stop - start, interval.BackingOffset + (start - interval.Address)));
            }
        }

        if (hits is null)
            return;
        foreach (var (start, size, offset) in hits)
            visit(start, size, offset);
    }

    /// <summary>Moves every pending change, oldest first, to <paramref name="destination"/>.</summary>
    public int DrainChanges(List<GpuMappingChange> destination)
    {
        lock (_gate)
        {
            var count = _changes.Count;
            if (count != 0)
            {
                destination.AddRange(_changes);
                _changes.Clear();
            }

            return count;
        }
    }

    private void RemoveRangeLocked(ulong start, ulong end)
    {
        var first = LowerBound(start);
        List<Interval>? kept = null;
        var removeCount = 0;
        for (var index = first; index < _intervals.Count; index++)
        {
            var interval = _intervals[index];
            if (interval.Address >= end)
                break;
            removeCount++;
            var cutStart = Math.Max(interval.Address, start);
            var cutEnd = Math.Min(interval.End, end);
            AppendLocked(GpuMappingChangeKind.Unmapped, cutStart, cutEnd - cutStart,
                interval.BackingOffset + cutStart - interval.Address, interval.Access);
            if (interval.Address < start)
                (kept ??= []).Add(interval with { Length = start - interval.Address });
            if (interval.End > end)
                (kept ??= []).Add(new Interval(end, interval.End - end, interval.BackingOffset + end - interval.Address, interval.Access));
        }

        if (removeCount == 0)
            return;
        _intervals.RemoveRange(first, removeCount);
        if (kept is not null)
            _intervals.InsertRange(first, kept);
    }

    // First interval whose end is above the address: the first one that can overlap a range starting there.
    private int LowerBound(ulong address)
    {
        var low = 0;
        var high = _intervals.Count;
        while (low < high)
        {
            var mid = (low + high) >> 1;
            if (_intervals[mid].End <= address)
                low = mid + 1;
            else
                high = mid;
        }

        return low;
    }

    // First interval that starts above the address.
    private int UpperBound(ulong address)
    {
        var low = 0;
        var high = _intervals.Count;
        while (low < high)
        {
            var mid = (low + high) >> 1;
            if (_intervals[mid].Address <= address)
                low = mid + 1;
            else
                high = mid;
        }

        return low;
    }

    private void AppendLocked(GpuMappingChangeKind kind, ulong address, ulong length, ulong backingOffset,
        GpuMappingAccess access)
    {
        _changes.Add(new GpuMappingChange(kind, address, length, backingOffset, access));
        Interlocked.Increment(ref _generation);
    }
}
