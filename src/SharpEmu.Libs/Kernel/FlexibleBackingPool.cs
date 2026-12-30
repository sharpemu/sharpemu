// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE;

namespace SharpEmu.Libs.Kernel;

internal sealed class FlexibleBackingPool
{
    internal readonly record struct Block(ulong Address, ulong Size, ulong Offset);

    private static readonly bool SkipFreshClear = Environment.GetEnvironmentVariable("SHARPEMU_FLEXIBLE_SKIP_FRESH_CLEAR") != "0";

    private readonly SortedList<ulong, ulong> _free = new();
    private readonly SortedList<ulong, ulong> _neverMapped = new();
    private readonly List<Block> _blocks = new();
    private readonly ulong _offset;
    private readonly ulong _size;

    public FlexibleBackingPool(ulong offset, ulong size)
    {
        _offset = offset;
        _size = size;
        if (SkipFreshClear && size != 0) _neverMapped.Add(offset, size);
        Reset();
    }

    public ulong Capacity => _size;
    public ulong Used { get; private set; }
    public ulong Wired { get; private set; }
    public ulong Available => _size - Used - Wired;

    public void Reset()
    {
        _free.Clear();
        _free.Add(_offset, _size);
        _blocks.Clear();
        Used = 0;
        Wired = 0;
    }

    public bool TryWire(ulong size)
    {
        if (size > Available)
            return false;
        Wired += size;
        return true;
    }

    public bool TryMap(IGuestBackedSpace space, ulong address, ulong size,
        GuestPageProtection protection, out Block[] blocks)
    {
        blocks = [];
        if (size == 0 || size > Available || address > ulong.MaxValue - size)
            return false;

        var planned = new List<Block>();
        var remaining = size;
        var current = address;
        foreach (var range in _free)
        {
            var count = Math.Min(remaining, range.Value);
            planned.Add(new Block(current, count, range.Key));
            remaining -= count;
            current += count;
            if (remaining == 0)
                break;
        }
        if (remaining != 0)
            return false;

        for (var index = 0; index < planned.Count; index++)
        {
            var block = planned[index];
            if (ClearMappedBefore(space, block.Offset, block.Size) &&
                space.TryMapBacked(block.Address, block.Size, block.Offset, protection, out _))
                continue;

            for (var rollback = index - 1; rollback >= 0; rollback--)
                if (!space.TryUnmapBacked(planned[rollback].Address, planned[rollback].Size))
                    throw new InvalidOperationException("Cannot restore a failed flexible mapping.");
            return false;
        }

        foreach (var block in planned)
        {
            RemoveNeverMapped(block.Offset, block.Size);
            var freeSize = _free[block.Offset];
            _free.Remove(block.Offset);
            if (block.Size < freeSize)
                _free.Add(block.Offset + block.Size, freeSize - block.Size);
            _blocks.Add(block);
        }
        _blocks.Sort((left, right) => left.Address.CompareTo(right.Address));
        Used += size;
        blocks = planned.ToArray();
        return true;
    }

    // The caller must remove the host views before it returns their backing.
    public void Release(ulong address, ulong size)
    {
        var end = checked(address + size);
        var remaining = new List<Block>();
        ulong removed = 0;
        foreach (var block in _blocks)
        {
            var blockEnd = block.Address + block.Size;
            var start = Math.Max(address, block.Address);
            var stop = Math.Min(end, blockEnd);
            if (start >= stop)
            {
                remaining.Add(block);
                continue;
            }
            AddFree(block.Offset + start - block.Address, stop - start);
            removed += stop - start;
            if (block.Address < start)
                remaining.Add(block with { Size = start - block.Address });
            if (stop < blockEnd)
                remaining.Add(new Block(stop, blockEnd - stop, block.Offset + stop - block.Address));
        }
        if (removed != size || removed > Used)
            throw new InvalidOperationException("Flexible backing ownership is incomplete.");
        _blocks.Clear();
        _blocks.AddRange(remaining);
        Used -= removed;
    }

    private bool ClearMappedBefore(IGuestBackedSpace space, ulong start, ulong size)
    {
        var end = start + size;
        var cursor = start;
        foreach (var (neverStart, neverSize) in _neverMapped)
        {
            var neverEnd = neverStart + neverSize;
            if (neverEnd <= cursor) continue;
            if (neverStart >= end) break;
            if (neverStart > cursor && !space.TryClearBacking(cursor, neverStart - cursor)) return false;
            cursor = neverEnd;
            if (cursor >= end) return true;
        }

        return space.TryClearBacking(cursor, end - cursor);
    }

    private void RemoveNeverMapped(ulong start, ulong size)
    {
        var end = start + size;
        var overlapping = new List<(ulong Start, ulong End)>();
        foreach (var (neverStart, neverSize) in _neverMapped)
        {
            if (neverStart >= end) break;
            if (neverStart + neverSize > start) overlapping.Add((neverStart, neverStart + neverSize));
        }

        foreach (var (neverStart, neverEnd) in overlapping)
        {
            _neverMapped.Remove(neverStart);
            if (neverStart < start) _neverMapped.Add(neverStart, start - neverStart);
            if (end < neverEnd) _neverMapped.Add(end, neverEnd - end);
        }
    }

    private void AddFree(ulong start, ulong size)
    {
        var end = start + size;
        for (var index = _free.Count - 1; index >= 0; index--)
        {
            var rangeStart = _free.Keys[index];
            var rangeEnd = rangeStart + _free.Values[index];
            if (rangeStart > end || rangeEnd < start)
                continue;
            start = Math.Min(start, rangeStart);
            end = Math.Max(end, rangeEnd);
            _free.RemoveAt(index);
        }
        _free.Add(start, end - start);
    }
}
