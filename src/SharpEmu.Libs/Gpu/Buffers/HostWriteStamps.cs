// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.Libs.Gpu.Buffers;

public sealed class HostWriteStamps
{
    internal const int GranuleShift = 14;
    private const int BlockShift = 20;
    private const ulong MaxGranulesPerRange = 1024;

    // Granules far apart share a slot, which only costs a needless look.
    private readonly long[] _granules = new long[1 << 16];
    // The blocks of ranges wider than one.
    private readonly long[] _blocks = new long[1 << 12];
    private long _ordinal;

    public long Ordinal => Volatile.Read(ref _ordinal);

    public void Note(ulong address, ulong size)
    {
        if (size == 0)
        {
            return;
        }

        var ordinal = Interlocked.Increment(ref _ordinal);
        var (slots, shift) = size <= 1UL << BlockShift ? (_granules, GranuleShift) : (_blocks, BlockShift);
        var first = address >> shift;
        var count = Math.Min(((address + size - 1) >> shift) - first + 1, (ulong)slots.Length);
        for (var index = 0UL; index < count; index++)
        {
            RaiseTo(ref Slot(slots, first + index), ordinal);
        }
    }

    public bool WrittenSince(ulong address, ulong size, long ordinal)
    {
        if (Volatile.Read(ref _ordinal) == ordinal || size == 0)
        {
            return false;
        }

        var first = address >> GranuleShift;
        var last = (address + size - 1) >> GranuleShift;
        if (last < first || last - first >= MaxGranulesPerRange)
        {
            return true;
        }

        for (var granule = first; granule <= last; granule++)
        {
            if (Volatile.Read(ref Slot(_granules, granule)) > ordinal ||
                Volatile.Read(ref Slot(_blocks, granule >> (BlockShift - GranuleShift))) > ordinal)
            {
                return true;
            }
        }

        return false;
    }

    private static ref long Slot(long[] slots, ulong index) => ref slots[index & (ulong)(slots.Length - 1)];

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
}
