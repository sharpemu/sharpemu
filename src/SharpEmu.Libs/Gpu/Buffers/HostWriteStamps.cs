// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.Libs.Gpu.Buffers;

public sealed class HostWriteStamps
{
    private const int GranuleShift = 16;
    private const int SlotBits = 12;
    private const ulong MaxGranulesPerRange = 256;

    private readonly long[] _granules = new long[1 << SlotBits];
    private long _ordinal;
    private long _everything;

    public long Ordinal => Volatile.Read(ref _ordinal);

    public void Note(ulong address, ulong size)
    {
        if (size == 0)
        {
            return;
        }

        var ordinal = Interlocked.Increment(ref _ordinal);
        var first = address >> GranuleShift;
        var last = (address + size - 1) >> GranuleShift;
        if (last < first || last - first >= MaxGranulesPerRange)
        {
            RaiseTo(ref _everything, ordinal);
            return;
        }

        for (var granule = first; granule <= last; granule++)
        {
            RaiseTo(ref _granules[Slot(granule)], ordinal);
        }
    }

    public bool WrittenSince(ulong address, ulong size, long ordinal)
    {
        if (Volatile.Read(ref _ordinal) == ordinal || size == 0)
        {
            return false;
        }

        if (Volatile.Read(ref _everything) > ordinal)
        {
            return true;
        }

        var first = address >> GranuleShift;
        var last = (address + size - 1) >> GranuleShift;
        if (last < first || last - first >= MaxGranulesPerRange)
        {
            return true;
        }

        for (var granule = first; granule <= last; granule++)
        {
            if (Volatile.Read(ref _granules[Slot(granule)]) > ordinal)
            {
                return true;
            }
        }

        return false;
    }

    private static int Slot(ulong granule) => (int)(granule & ((1UL << SlotBits) - 1));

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
