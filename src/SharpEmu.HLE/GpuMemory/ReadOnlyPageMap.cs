// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.HLE.GpuMemory;

// One bit per guest page. This is only a hint to the native memory stubs. A missed
// page still faults normally, and a hit must pass the guest access checks again.
internal static class ReadOnlyPageMap
{
    private const int PageShift = 12;
    private static long[]? _bits;

    internal static unsafe nint Address
    {
        get
        {
            if (Volatile.Read(ref _bits) is null)
            {
                var bits = GC.AllocateArray<long>((int)(TrackerLayout.SpaceBytes >> (PageShift + 6)), pinned: true);
                Interlocked.CompareExchange(ref _bits, bits, null);
            }
            fixed (long* start = _bits) return (nint)start;
        }
    }

    // Under the block lock of the range's pages, which lie in one tracking block: no other writer of these words runs,
    // except Clear on another thread, so each word is changed atomically.
    internal static void Note(ulong address, ulong size, bool readOnly)
    {
        var bits = Volatile.Read(ref _bits);
        if (bits == null || size == 0 || address >= TrackerLayout.SpaceBytes || size > TrackerLayout.SpaceBytes - address) return;
        var first = address >> PageShift;
        var last = (address + size - 1) >> PageShift;
        for (var word = first >> 6; word <= last >> 6; word++)
        {
            var low = word == first >> 6 ? (int)(first & 63) : 0;
            var high = word == last >> 6 ? (int)(last & 63) : 63;
            var mask = (long)((ulong.MaxValue >> (63 - high)) & (ulong.MaxValue << low));
            if (readOnly)
            {
                if ((Volatile.Read(ref bits[word]) & mask) != mask) Interlocked.Or(ref bits[word], mask);
            }
            else if ((Volatile.Read(ref bits[word]) & mask) != 0)
            {
                Interlocked.And(ref bits[word], ~mask);
            }
        }
    }

    internal static bool IsSet(ulong address)
    {
        var bits = Volatile.Read(ref _bits);
        if (bits == null || address >= TrackerLayout.SpaceBytes) return false;
        var page = address >> PageShift;
        return (Volatile.Read(ref bits[page >> 6]) & (1L << (int)(page & 63))) != 0;
    }

    // A bit the release could not explain: the stub stops asking for the page until the guard protects it again.
    internal static void Clear(ulong address)
    {
        var bits = Volatile.Read(ref _bits);
        if (bits == null || address >= TrackerLayout.SpaceBytes) return;
        var page = address >> PageShift;
        Interlocked.And(ref bits[page >> 6], ~(1L << (int)(page & 63)));
    }
}
