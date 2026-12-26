// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.InteropServices;
using SharpEmu.HLE.GpuMemory;

namespace SharpEmu.Libs.Gpu.Buffers;

internal sealed class PendingRangeTouches
{
    private List<GuestSpan> _spans = [];
    private List<GuestSpan> _merged = [];

    public bool IsEmpty => _spans.Count == 0;

    public ulong Tick { get; private set; }

    public ulong FirstTick { get; private set; }

    public ReadOnlySpan<GuestSpan> Spans => CollectionsMarshal.AsSpan(_spans);

    public void Add(ReadOnlySpan<GuestSpan> sorted, ulong tick)
    {
        if (IsEmpty)
        {
            FirstTick = tick;
        }

        Tick = Math.Max(Tick, tick);
        if (Covers(sorted))
        {
            return;
        }

        _merged.Clear();
        var held = Spans;
        var heldIndex = 0;
        var addedIndex = 0;
        ulong start = 0;
        ulong end = 0;
        while (heldIndex < held.Length || addedIndex < sorted.Length)
        {
            var takeHeld = addedIndex == sorted.Length ||
                (heldIndex < held.Length && held[heldIndex].Address <= sorted[addedIndex].Address);
            var next = takeHeld ? held[heldIndex++] : sorted[addedIndex++];
            if (next.Size == 0)
            {
                continue;
            }

            if (end != 0 && next.Address <= end)
            {
                end = Math.Max(end, next.End);
                continue;
            }

            if (end != 0)
            {
                _merged.Add(new GuestSpan(start, end - start));
            }

            start = next.Address;
            end = next.End;
        }

        if (end != 0)
        {
            _merged.Add(new GuestSpan(start, end - start));
        }

        (_spans, _merged) = (_merged, _spans);
    }

    public void Clear()
    {
        _spans.Clear();
        Tick = 0;
        FirstTick = 0;
    }

    public static bool Overlaps(ReadOnlySpan<GuestSpan> sorted, ulong address, ulong size)
    {
        var low = 0;
        var high = sorted.Length;
        while (low < high)
        {
            var middle = low + ((high - low) >> 1);
            if (sorted[middle].End <= address)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        return low < sorted.Length && sorted[low].Address < address + size;
    }

    private bool Covers(ReadOnlySpan<GuestSpan> sorted)
    {
        var held = Spans;
        var index = 0;
        foreach (var span in sorted)
        {
            if (span.Size == 0)
            {
                continue;
            }

            while (index < held.Length && held[index].End <= span.Address)
            {
                index++;
            }

            if (index == held.Length || held[index].Address > span.Address || held[index].End < span.End)
            {
                return false;
            }
        }

        return true;
    }
}
