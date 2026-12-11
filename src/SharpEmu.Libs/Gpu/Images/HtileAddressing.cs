// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.Libs.Gpu.Images;

// Where the HTile dword of an 8x8-pixel depth tile lies. A 32 KiB block holds 128x64 tiles (1024x512 pixels) and blocks
// follow in row-major order; the slice index takes part in the swizzle of the dword inside a block.
// The shader that writes the words (TilerShaders.CreateHtileGeneration) computes the same offsets.
public static class HtileAddressing
{
    public const uint BlockBytes = 32768;
    public const uint BlockTilesX = 128;
    public const uint BlockTilesY = 64;

    public static uint PitchBlocks(uint width) => (width + 1023) / 1024;

    public static ulong SliceSize(uint width, uint height) =>
        (ulong)PitchBlocks(width) * ((height + 511) / 512) * BlockBytes;

    // Byte offset of the dword of tile (x, y) in slice `slice` from the start of the HTile.
    public static ulong TileOffset(uint x, uint y, uint slice, uint width, uint height) =>
        slice * SliceSize(width, height) + TileOffsetInSlice(x, y, slice, width);

    public static ulong TileOffsetInSlice(uint x, uint y, uint slice, uint width)
    {
        var block = (y >> 6) * (ulong)PitchBlocks(width) + (x >> 7);
        return block * BlockBytes + InBlockOffset(x, y, slice);
    }

    private static uint InBlockOffset(uint x, uint y, uint slice)
    {
        static uint B(uint value, int bit) => (value >> bit) & 1;
        return (B(x, 0) << 2) | (B(y, 1) << 3) | (B(x, 3) << 4) | (B(y, 3) << 5) | (B(x, 4) << 6) | (B(y, 4) << 7) |
               ((B(x, 0) ^ B(y, 0) ^ B(slice, 3)) << 8) | ((B(x, 1) ^ B(y, 1) ^ B(slice, 2)) << 9) |
               ((B(x, 3) ^ B(y, 2) ^ B(slice, 1)) << 10) | ((B(x, 2) ^ B(y, 3) ^ B(slice, 0)) << 11) |
               (B(x, 5) << 12) | (B(y, 5) << 13) | (B(x, 6) << 14);
    }
}
