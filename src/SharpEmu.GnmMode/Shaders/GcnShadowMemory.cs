// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.GnmMode.Shaders;

internal sealed class GcnShadowMemory(Func<ulong, ulong?> allocate, ulong capacity)
{
    private const ulong GuestPage = 0x4000;
    private const ulong MappingUnit = 0x10000;
    private readonly Dictionary<ulong, ulong> _sizeByStart = [];
    private readonly Dictionary<ulong, ulong> _startByEnd = [];
    private ulong _reserved;

    internal static ulong SizeOf(ulong bytes)
    {
        var unit = bytes > MappingUnit ? MappingUnit : GuestPage;
        return (bytes + unit - 1) & ~(unit - 1);
    }

    internal bool TryTake(ulong size, out ulong address)
    {
        address = 0;
        var best = ulong.MaxValue;
        foreach (var (start, free) in _sizeByStart)
        {
            if (free < size || free >= best) continue;
            address = start;
            best = free;
        }
        if (address != 0)
        {
            RemoveFree(address, best);
            if (best != size) AddFree(address + size, best - size);
            return true;
        }
        if (_reserved + size > capacity || allocate(size) is not { } allocated || allocated == 0 || (allocated & 0xFF) != 0)
            return false;
        _reserved += size;
        address = allocated;
        return true;
    }

    internal ulong Return(ulong address, ulong size)
    {
        if (_sizeByStart.TryGetValue(address + size, out var next))
        {
            RemoveFree(address + size, next);
            size += next;
        }
        if (_startByEnd.TryGetValue(address, out var previous))
        {
            RemoveFree(previous, address - previous);
            size += address - previous;
            address = previous;
        }
        AddFree(address, size);
        return size;
    }

    private void AddFree(ulong start, ulong size)
    {
        _sizeByStart[start] = size;
        _startByEnd[start + size] = start;
    }

    private void RemoveFree(ulong start, ulong size)
    {
        _sizeByStart.Remove(start);
        _startByEnd.Remove(start + size);
    }
}
