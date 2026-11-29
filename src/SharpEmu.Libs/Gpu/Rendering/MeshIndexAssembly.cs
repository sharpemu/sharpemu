// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace SharpEmu.Libs.Gpu.Rendering;

internal static class MeshIndexAssembly
{
    internal static int ExpandPoints(ReadOnlySpan<byte> indices, Span<uint> output, uint elementSize,
        int baseVertex, bool restartEnabled, uint restartIndex)
    {
        _ = GetMaximumCount(indices.Length, elementSize, false);
        if (output.Length < indices.Length / (int)elementSize)
            throw new ArgumentException("The index output is too small.", nameof(output));
        var mask = elementSize == 1 ? byte.MaxValue : elementSize == 2 ? ushort.MaxValue : uint.MaxValue;
        restartIndex &= mask;
        var count = indices.Length / (int)elementSize;
        if (TryWiden(indices, output, elementSize, count, baseVertex, restartEnabled, restartIndex))
        {
            return count;
        }

        var written = 0;
        for (var offset = 0; offset < indices.Length; offset += (int)elementSize)
        {
            var index = elementSize switch
            {
                1 => indices[offset],
                2 => BinaryPrimitives.ReadUInt16LittleEndian(indices[offset..]),
                _ => BinaryPrimitives.ReadUInt32LittleEndian(indices[offset..]),
            };
            if (restartEnabled && index == restartIndex) continue;
            output[written++] = unchecked(index + (uint)baseVertex);
        }
        return written;
    }

    internal static int GetMaximumCount(int byteCount, uint elementSize, bool triangleStrip)
    {
        if (elementSize is not (1 or 2 or 4) || byteCount < 0 || byteCount % elementSize != 0)
            throw new ArgumentException("The index data has an invalid element size or length.");
        var elementCount = byteCount / (int)elementSize;
        return triangleStrip ? checked(Math.Max(0, elementCount - 2) * 3) : elementCount / 3 * 3;
    }

    internal static int ExpandTriangles(ReadOnlySpan<byte> indices, Span<uint> output, uint elementSize,
        int baseVertex, bool triangleStrip, bool restartEnabled, uint restartIndex,
        bool provokingVertexLast = true)
    {
        var maximumCount = GetMaximumCount(indices.Length, elementSize, triangleStrip);
        if (output.Length < maximumCount)
            throw new ArgumentException("The index output is too small.", nameof(output));
        var mask = elementSize == 1 ? byte.MaxValue : elementSize == 2 ? ushort.MaxValue : uint.MaxValue;
        restartIndex &= mask;
        if (!triangleStrip && TryWiden(indices, output, elementSize, maximumCount, baseVertex, restartEnabled, restartIndex))
        {
            return maximumCount;
        }

        var written = 0;
        uint first = 0, second = 0;
        var segmentCount = 0;
        for (var offset = 0; offset < indices.Length; offset += (int)elementSize)
        {
            var index = elementSize switch
            {
                1 => indices[offset],
                2 => BinaryPrimitives.ReadUInt16LittleEndian(indices[offset..]),
                _ => BinaryPrimitives.ReadUInt32LittleEndian(indices[offset..]),
            };
            if (restartEnabled && index == restartIndex)
            {
                segmentCount = 0;
                continue;
            }

            var vertex = unchecked(index + (uint)baseVertex);
            if (segmentCount == 0) first = vertex;
            else if (segmentCount == 1) second = vertex;
            else if (triangleStrip)
            {
                var odd = (segmentCount & 1) != 0;
                output[written++] = odd && provokingVertexLast ? second : first;
                output[written++] = odd ? (provokingVertexLast ? first : vertex) : second;
                output[written++] = odd && !provokingVertexLast ? second : vertex;
                first = second;
                second = vertex;
            }
            else
            {
                output[written++] = first;
                output[written++] = second;
                output[written++] = vertex;
            }
            segmentCount++;
            if (!triangleStrip && segmentCount == 3) segmentCount = 0;
        }
        return written;
    }

    private static bool TryWiden(ReadOnlySpan<byte> indices, Span<uint> output, uint elementSize, int count,
        int baseVertex, bool restartEnabled, uint restartIndex)
    {
        if (!BitConverter.IsLittleEndian)
        {
            return false;
        }

        var bias = unchecked((uint)baseVertex);
        if (elementSize == 2)
        {
            var source = MemoryMarshal.Cast<byte, ushort>(indices)[..count];
            if (restartEnabled && source.Contains((ushort)restartIndex))
            {
                return false;
            }

            WidenShorts(source, output[..count], bias);
            return true;
        }

        if (elementSize == 4)
        {
            var source = MemoryMarshal.Cast<byte, uint>(indices)[..count];
            if (restartEnabled && source.Contains(restartIndex))
            {
                return false;
            }

            AddBias(source, output[..count], bias);
            return true;
        }

        return false;
    }

    private static void WidenShorts(ReadOnlySpan<ushort> source, Span<uint> destination, uint bias)
    {
        var index = 0;
        if (Vector256.IsHardwareAccelerated)
        {
            var offset = Vector256.Create(bias);
            ref var input = ref MemoryMarshal.GetReference(source);
            ref var result = ref MemoryMarshal.GetReference(destination);
            for (; index <= source.Length - Vector256<ushort>.Count; index += Vector256<ushort>.Count)
            {
                var (lower, upper) = Vector256.Widen(Vector256.LoadUnsafe(ref input, (nuint)index));
                (lower + offset).StoreUnsafe(ref result, (nuint)index);
                (upper + offset).StoreUnsafe(ref result, (nuint)(index + Vector256<uint>.Count));
            }
        }

        for (; index < source.Length; index++)
        {
            destination[index] = unchecked(source[index] + bias);
        }
    }

    private static void AddBias(ReadOnlySpan<uint> source, Span<uint> destination, uint bias)
    {
        var index = 0;
        if (Vector256.IsHardwareAccelerated)
        {
            var offset = Vector256.Create(bias);
            ref var input = ref MemoryMarshal.GetReference(source);
            ref var result = ref MemoryMarshal.GetReference(destination);
            for (; index <= source.Length - Vector256<uint>.Count; index += Vector256<uint>.Count)
            {
                (Vector256.LoadUnsafe(ref input, (nuint)index) + offset).StoreUnsafe(ref result, (nuint)index);
            }
        }

        for (; index < source.Length; index++)
        {
            destination[index] = unchecked(source[index] + bias);
        }
    }
}
