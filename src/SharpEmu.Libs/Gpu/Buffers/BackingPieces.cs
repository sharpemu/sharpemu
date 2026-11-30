// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.Libs.Gpu.Buffers;

// How the guest backing is cut into the pieces the device imports: 256 MiB each, aligned to 256 MiB in
// backing offsets, the last one clipped to the backing. A mapping that crosses a boundary needs both.
public static class BackingPieces
{
    public const ulong PieceBytes = 256UL << 20;

    public static int Count(ulong backingSize) => (int)((backingSize + PieceBytes - 1) / PieceBytes);

    public static ulong Offset(int index) => (ulong)index * PieceBytes;

    // The bytes of the piece: PieceBytes, or what is left of the backing, rounded down to the import
    // alignment so the piece never reaches past the backing. 0 when the piece does not exist.
    public static ulong Size(int index, ulong backingSize, ulong alignment)
    {
        var start = Offset(index);
        if (index < 0 || start >= backingSize)
        {
            return 0;
        }

        var size = Math.Min(PieceBytes, backingSize - start);
        return alignment > 1 ? size / alignment * alignment : size;
    }

    // The pieces [first, last] that [backingOffset, backingOffset + length) touches, clipped to the backing.
    public static bool TryGetRange(ulong backingOffset, ulong length, ulong backingSize, out int first, out int last)
    {
        first = last = 0;
        if (length == 0 || backingOffset >= backingSize || backingOffset > ulong.MaxValue - length)
        {
            return false;
        }

        var end = Math.Min(backingOffset + length, backingSize);
        first = (int)(backingOffset / PieceBytes);
        last = (int)((end - 1) / PieceBytes);
        return true;
    }
}
