// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.GpuMemory;

namespace SharpEmu.Libs.Gpu.Images;

// The DCC clear keys that host fills wrote and no lookup has consumed: disjoint byte ranges of guest memory, each with the
// GPU write sequence current when its fill wrote it. A newer fill replaces the part of a range it covers, and consumed,
// rewritten or unmapped keys leave, so the set holds only keys still outstanding on live surfaces. The image cache lock
// serializes every call but MayTouchPages, which reads the pages of the live records from a snapshot each change publishes.
internal sealed class DccKeyFillRanges
{
    private readonly SortedList<ulong, (ulong End, long Sequence)> _ranges = new();
    private (ulong First, ulong End)[] _pages = [];

    public int Count => _ranges.Count;

    internal int PageRangeCount => Volatile.Read(ref _pages).Length;

    public void Note(ulong address, ulong size, long sequence)
    {
        if (size == 0) return;
        var end = End(address, size);
        var index = FirstOverlap(address);
        if (index < _ranges.Count && _ranges.GetKeyAtIndex(index) == address && _ranges.GetValueAtIndex(index).End == end)
        {
            // A refill changes the writer sequence while covering exactly the same bytes and pages.
            _ranges.SetValueAtIndex(index, (end, sequence));
            return;
        }

        Remove(index, address, end);
        _ranges.Add(address, (end, sequence));
        PublishPages();
    }

    // Whether a live record touches a page of the range (whole guest pages: a CPU write is reported once per page).
    public bool MayTouchPages(ulong address, ulong size)
    {
        var pages = Volatile.Read(ref _pages);
        var first = address & ~(TrackerLayout.PageBytes - 1);
        var end = End(address, Math.Max(size, 1UL));
        var low = 0;
        var high = pages.Length;
        while (low < high)
        {
            var middle = low + ((high - low) >> 1);
            if (pages[middle].End <= first) low = middle + 1;
            else high = middle;
        }

        return low < pages.Length && pages[low].First < end;
    }

    // The write sequence at the newest fill over any byte of the range, or -1 when no outstanding fill reaches it.
    public long Newest(ulong address, ulong size)
    {
        var newest = -1L;
        if (size == 0) return newest;
        var end = End(address, size);
        for (var index = FirstOverlap(address); index < _ranges.Count && _ranges.GetKeyAtIndex(index) < end; index++)
        {
            newest = Math.Max(newest, _ranges.GetValueAtIndex(index).Sequence);
        }

        return newest;
    }

    // The bytes of the range leave every record; the parts of a record outside the range stay.
    public void Forget(ulong address, ulong size)
    {
        if (size != 0 && Remove(FirstOverlap(address), address, End(address, size))) PublishPages();
    }

    private bool Remove(int index, ulong start, ulong end)
    {
        var removed = false;
        while (index < _ranges.Count)
        {
            var first = _ranges.GetKeyAtIndex(index);
            if (first >= end) break;
            var (last, sequence) = _ranges.GetValueAtIndex(index);
            _ranges.RemoveAt(index);
            removed = true;
            if (first < start)
            {
                _ranges.Add(first, (start, sequence));
                index++;
            }

            if (last > end)
            {
                // Records are disjoint: none after this one starts before its end.
                _ranges.Add(end, (last, sequence));
                break;
            }
        }

        return removed;
    }

    private void PublishPages()
    {
        const ulong PageMask = TrackerLayout.PageBytes - 1;
        var pages = new List<(ulong First, ulong End)>(_ranges.Count);
        for (var index = 0; index < _ranges.Count; index++)
        {
            var first = _ranges.GetKeyAtIndex(index) & ~PageMask;
            var last = _ranges.GetValueAtIndex(index).End;
            var end = last > ulong.MaxValue - PageMask ? ulong.MaxValue : (last + PageMask) & ~PageMask;
            if (pages.Count != 0 && pages[^1].End >= first) pages[^1] = (pages[^1].First, Math.Max(pages[^1].End, end));
            else pages.Add((first, end));
        }

        Volatile.Write(ref _pages, pages.ToArray());
    }

    // The first record that can reach the address: the one that starts before it and ends past it, or the first that
    // starts at or after it.
    private int FirstOverlap(ulong address)
    {
        var low = 0;
        var high = _ranges.Count;
        while (low < high)
        {
            var middle = low + ((high - low) >> 1);
            if (_ranges.GetKeyAtIndex(middle) < address) low = middle + 1;
            else high = middle;
        }

        return low > 0 && _ranges.GetValueAtIndex(low - 1).End > address ? low - 1 : low;
    }

    private static ulong End(ulong address, ulong size) => size > ulong.MaxValue - address ? ulong.MaxValue : address + size;
}
