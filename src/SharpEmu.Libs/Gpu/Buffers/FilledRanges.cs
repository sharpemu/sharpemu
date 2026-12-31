// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.GpuMemory;

namespace SharpEmu.Libs.Gpu.Buffers;

// The whole pages that their last write filled with one word, in order and disjoint. Their bytes are known before the GPU has got to the write.
internal sealed class FilledRanges
{
    private const int Capacity = 256;
    private readonly List<(ulong Begin, ulong End, uint Value, ulong Tick, long Order)> _ranges = [];

    internal IReadOnlyList<(ulong Begin, ulong End, uint Value, ulong Tick, long Order)> All => _ranges;

    // tick: the submission with the write. order: the last GPU write of an image in front of it (CachedImage.GpuWriteSequence).
    internal void Add(ulong address, ulong size, uint value, ulong tick = 0, long order = 0)
    {
        Remove(address, size);
        var begin = (address + TrackerLayout.PageBytes - 1) & ~(TrackerLayout.PageBytes - 1);
        var end = (address + size) & ~(TrackerLayout.PageBytes - 1);
        if (begin >= end) return;
        if (_ranges.Count >= Capacity) _ranges.Clear();
        _ranges.Insert(FirstEndingAfter(begin), (begin, end, value, tick, order));
    }

    // imageWritten: a copy of an image wrote there, whose last GPU write this is. What was filled since, the image has taken back
    // (GuestImageCache.CompletePendingRows), so the copy leaves it as it is.
    internal void Remove(ulong address, ulong size, long imageWritten = long.MaxValue)
    {
        for (var index = FirstEndingAfter(address); index < _ranges.Count && _ranges[index].Begin < address + size;)
        {
            var range = _ranges[index];
            if (range.Order >= imageWritten)
            {
                index++;
                continue;
            }

            _ranges.RemoveAt(index);
            if (range.Begin < address) _ranges.Insert(index++, range with { End = address });
            if (range.End > address + size) _ranges.Insert(index++, range with { Begin = address + size });
        }
    }

    // The word at the address, and where the range that it fills ends. A write of the submission given, or of one in front of it, does not count.
    internal bool TryGet(ulong address, out ulong end, out uint value, ulong behind = 0)
    {
        var index = FirstEndingAfter(address);
        (var begin, end, value, var tick, _) = index < _ranges.Count ? _ranges[index] : (ulong.MaxValue, 0, 0, 0, 0);
        return begin <= address && (behind == 0 || tick > behind);
    }

    internal void Clear() => _ranges.Clear();

    private int FirstEndingAfter(ulong address)
    {
        var (low, high) = (0, _ranges.Count);
        while (low < high)
        {
            var middle = (low + high) >> 1;
            if (_ranges[middle].End <= address) low = middle + 1;
            else high = middle;
        }

        return low;
    }
}
