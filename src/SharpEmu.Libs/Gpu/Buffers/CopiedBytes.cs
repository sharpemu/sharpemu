// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.Libs.Gpu.Buffers;

// The bytes of the last small copies that the GPU makes for the command stream, by their targets. Only the render thread changes them, any thread reads them.
internal sealed class CopiedBytes
{
    internal const int MaxSize = 64 * 1024;
    internal const int MaxCopies = 256;
    private const int RingSize = 1024 * 1024;
    private const int BlockShift = 16;

    private readonly record struct Copy(ulong Address, ulong End, int Offset)
    {
        public Copy From(ulong address) => new(address, End, Offset + (int)(address - Address));
    }

    private readonly Lock _gate = new();
    // Oldest first, so their bytes follow each other around the ring.
    private readonly List<Copy> _copies = [];
    private readonly byte[] _ring = new byte[RingSize];
    private int _next;
    // A bit for each block of guest memory that a copy may lie in, by the low bits of its number: most writes go elsewhere. The bits of copies that are gone stay
    // until all blocks are marked again.
    private readonly ulong[] _blocks = new ulong[64];
    private int _added;

    // Room for the bytes of the next copy, which Add then names. The oldest copies make way.
    internal Span<byte> Reserve(int size)
    {
        using var gate = _gate.EnterScope();
        if (_next + size > RingSize)
        {
            while (IsAhead(RingSize)) _copies.RemoveAt(0);
            _next = 0;
        }

        while (_copies.Count >= MaxCopies || IsAhead(_next + size)) _copies.RemoveAt(0);
        return _ring.AsSpan(_next, size);

        // Whether the bytes of the oldest copy start in front of this end.
        bool IsAhead(int end) => _copies.Count != 0 && _copies[0].Offset >= _next && _copies[0].Offset < end;
    }

    internal void Add(ulong address, int size)
    {
        var copy = new Copy(address, address + (ulong)size, _next);
        using (_gate.EnterScope()) _copies.Add(copy);
        _next += size;
        Mark(copy);
        if (++_added < MaxCopies) return;
        _added = 0;
        Array.Clear(_blocks);
        foreach (var kept in _copies) Mark(kept);
    }

    private void Mark(in Copy copy)
    {
        for (var block = copy.Address >> BlockShift; block <= (copy.End - 1) >> BlockShift; block++) _blocks[block / 64 % 64] |= 1UL << (int)(block % 64);
    }

    // Something else writes there. The bytes of a copy beside that stay.
    internal void Remove(ulong address, ulong size)
    {
        if (!MayOverlap(address, size)) return;
        var end = address + size;
        using var gate = _gate.EnterScope();
        for (var index = _copies.Count - 1; index >= 0; index--)
        {
            var copy = _copies[index];
            if (end <= copy.Address || copy.End <= address) continue;
            _copies.RemoveAt(index);
            if (end < copy.End) _copies.Insert(index, copy.From(end));
            if (copy.Address < address) _copies.Insert(index, copy with { End = address });
        }
    }

    private bool MayOverlap(ulong address, ulong size)
    {
        if (_copies.Count == 0) return false;
        var (block, last) = (address >> BlockShift, (address + size - 1) >> BlockShift);
        if (last - block >= 64) return true;
        for (; block <= last; block++)
            if ((_blocks[block / 64 % 64] >> (int)(block % 64) & 1) != 0) return true;
        return false;
    }

    internal bool TryRead(ulong address, Span<byte> destination)
    {
        var end = address + (ulong)destination.Length;
        using var gate = _gate.EnterScope();
        foreach (var copy in _copies)
        {
            if (address < copy.Address || copy.End < end) continue;
            _ring.AsSpan(copy.From(address).Offset, destination.Length).CopyTo(destination);
            return true;
        }

        return false;
    }
}
