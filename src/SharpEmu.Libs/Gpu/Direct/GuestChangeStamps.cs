// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace SharpEmu.Libs.Gpu.Direct;

internal static unsafe class GuestChangeStamps
{
    private const int PageShift = 12;
    private const int BlockShift = 20;
    private const ulong PageSlots = 1 << 16;
    private const ulong BlockSlots = 1 << 12;
    private const ulong MaximumPages = 64;

    private static readonly int[] _pages = GC.AllocateArray<int>((int)PageSlots, pinned: true);
    private static readonly int[] _blocks = GC.AllocateArray<int>((int)BlockSlots, pinned: true);
    private static readonly int* _pagePointer = (int*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(_pages));
    private static readonly int* _blockPointer = (int*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(_blocks));

    internal static void Note(ulong address, ulong size)
    {
        if (size == 0) return;
        var last = address + size - 1;
        if (last < address) last = ulong.MaxValue;
        var firstPage = address >> PageShift;
        var lastPage = last >> PageShift;
        if (lastPage - firstPage < MaximumPages)
        {
            for (var page = firstPage; page <= lastPage; page++) Interlocked.Increment(ref _pagePointer[page & (PageSlots - 1)]);
            return;
        }

        var firstBlock = address >> BlockShift;
        var count = Math.Min((last >> BlockShift) - firstBlock + 1, BlockSlots);
        for (var index = 0ul; index < count; index++) Interlocked.Increment(ref _blockPointer[(firstBlock + index) & (BlockSlots - 1)]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int OfPage(ulong page) =>
        unchecked(Volatile.Read(ref _pagePointer[page & (PageSlots - 1)]) + Volatile.Read(ref _blockPointer[(page >> (BlockShift - PageShift)) & (BlockSlots - 1)]));
}
