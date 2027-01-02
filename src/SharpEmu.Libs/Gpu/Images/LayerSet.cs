// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.Libs.Gpu.Images;

internal sealed class LayerSet(uint count)
{
    private readonly ulong[] _bits = new ulong[(count + 63) / 64];

    public uint Count { get; } = count;

    public bool Any { get; private set; }

    public bool Contains(uint layer) => (_bits[layer / 64] >> (int)(layer % 64) & 1) != 0;

    public void Add(uint first, uint last)
    {
        for (var layer = first; layer <= last; layer++)
        {
            _bits[layer / 64] |= 1UL << (int)(layer % 64);
        }

        Any = true;
    }

    public void Remove(uint first, uint last)
    {
        for (var layer = first; layer <= last; layer++)
        {
            _bits[layer / 64] &= ~(1UL << (int)(layer % 64));
        }

        Any = _bits.AsSpan().ContainsAnyExcept(0UL);
    }

    public void Clear()
    {
        if (Any)
        {
            Array.Clear(_bits);
            Any = false;
        }
    }

    public bool TryNextRun(bool held, ref uint cursor, out uint first, out uint length)
    {
        while (cursor < Count && Contains(cursor) != held)
        {
            cursor++;
        }

        first = cursor;
        while (cursor < Count && Contains(cursor) == held)
        {
            cursor++;
        }

        length = cursor - first;
        return length != 0;
    }
}
