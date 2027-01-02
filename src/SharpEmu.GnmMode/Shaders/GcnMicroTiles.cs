// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using SharpEmu.Libs.Gpu.Images;

namespace SharpEmu.GnmMode.Shaders;

internal static class GcnMicroTiles
{
    private const int Side = 8;
    private const int PairsPerRow = Side / 2;

    [StructLayout(LayoutKind.Sequential, Size = 24)]
    private struct WideTexelPair;

    internal static void CopyToLinear(ReadOnlySpan<byte> tiles, Span<byte> rows, in TileTransfer transfer, bool thick)
    {
        var elementBytes = (int)transfer.BytesPerElement;
        Span<int> pairs = stackalloc int[Side * PairsPerRow];
        for (var pair = 0; pair < pairs.Length; pair++)
            pairs[pair] = elementBytes * (int)ElementIndex((uint)(pair % PairsPerRow * 2), (uint)(pair / PairsPerRow), transfer.SurfaceZ, (uint)elementBytes, thick);
        var tileBytes = Side * Side * (thick ? 4 : 1) * elementBytes;
        switch (elementBytes)
        {
            case 1: Copy<ushort>(tiles, rows, transfer, pairs, tileBytes); break;
            case 2: Copy<uint>(tiles, rows, transfer, pairs, tileBytes); break;
            case 4: Copy<ulong>(tiles, rows, transfer, pairs, tileBytes); break;
            case 8: Copy<Vector128<byte>>(tiles, rows, transfer, pairs, tileBytes); break;
            case 12: Copy<WideTexelPair>(tiles, rows, transfer, pairs, tileBytes); break;
            case 16: Copy<Vector256<byte>>(tiles, rows, transfer, pairs, tileBytes); break;
            default: throw new UnreachableException($"A GCN microtile has no element of {elementBytes} bytes.");
        }
    }

    internal static uint ElementIndex(uint x, uint y, uint z, uint elementBytes, bool thick)
    {
        if (!thick)
            return (x & 1) | ((y & 1) << 1) | ((x & 2) << 1) | ((y & 2) << 2) | ((x & 4) << 2) | ((y & 4) << 3);
        var low = elementBytes switch
        {
            1 or 2 => (x & 1) | ((y & 1) << 1) | ((x & 2) << 1) | ((y & 2) << 2) | ((z & 1) << 4),
            4 => (x & 1) | ((y & 1) << 1) | ((x & 2) << 1) | ((z & 1) << 3) | ((y & 2) << 3),
            _ => (x & 1) | ((y & 1) << 1) | ((z & 1) << 2) | ((x & 2) << 2) | ((y & 2) << 3),
        };
        return low | ((z & 2) << 4) | ((x & 4) << 4) | ((y & 4) << 5);
    }

    private static void Copy<TPair>(ReadOnlySpan<byte> tiles, Span<byte> rows, in TileTransfer transfer, ReadOnlySpan<int> pairs, int tileBytes)
        where TPair : unmanaged
    {
        var elementBytes = Unsafe.SizeOf<TPair>() / 2;
        var (width, height) = ((int)transfer.Width, (int)transfer.Height);
        var rowBytes = (int)transfer.Pitch * elementBytes;
        var tileRowBytes = (int)transfer.TiledWidth / Side * tileBytes;
        var (wholeTiles, looseElements) = (width / Side, width % Side);
        ref var source = ref MemoryMarshal.GetReference(tiles[..((height + Side - 1) / Side * tileRowBytes)]);
        ref var target = ref MemoryMarshal.GetReference(rows[..((height - 1) * rowBytes + width * elementBytes)]);
        ref var offsets = ref MemoryMarshal.GetReference(pairs);
        for (var y = 0; y < height; y++)
        {
            ref var tile = ref Unsafe.Add(ref source, y / Side * tileRowBytes);
            ref var output = ref Unsafe.Add(ref target, y * rowBytes);
            ref var offset = ref Unsafe.Add(ref offsets, y % Side * PairsPerRow);
            var (first, second, third, fourth) = (offset, Unsafe.Add(ref offset, 1), Unsafe.Add(ref offset, 2), Unsafe.Add(ref offset, 3));
            for (var column = 0; column < wholeTiles; column++)
            {
                Unsafe.WriteUnaligned(ref output, Unsafe.ReadUnaligned<TPair>(ref Unsafe.Add(ref tile, first)));
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref output, 2 * elementBytes), Unsafe.ReadUnaligned<TPair>(ref Unsafe.Add(ref tile, second)));
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref output, 4 * elementBytes), Unsafe.ReadUnaligned<TPair>(ref Unsafe.Add(ref tile, third)));
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref output, 6 * elementBytes), Unsafe.ReadUnaligned<TPair>(ref Unsafe.Add(ref tile, fourth)));
                tile = ref Unsafe.Add(ref tile, tileBytes);
                output = ref Unsafe.Add(ref output, Side * elementBytes);
            }
            for (var element = 0; element < looseElements; element++)
                Unsafe.CopyBlockUnaligned(ref Unsafe.Add(ref output, element * elementBytes),
                    ref Unsafe.Add(ref tile, Unsafe.Add(ref offset, element / 2) + element % 2 * elementBytes), (uint)elementBytes);
        }
    }
}
