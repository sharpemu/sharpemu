// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections.Concurrent;
using SharpEmu.ShaderCompiler;

namespace SharpEmu.GnmMode.Shaders;

public static class GcnBufferDescriptor
{
    private const uint SignedNormalized16x4WithoutZero = 127;
    private static readonly uint[] Formats = BuildFormats();
    private static readonly ConcurrentDictionary<(uint Format, bool Swizzled), byte> ReportedBuffers = new();

    internal static (uint DataFormat, uint NumberFormat)? DecodeAdditionalFormat(uint format) =>
        format == SignedNormalized16x4WithoutZero ? (12u, 6u) : null;

    internal static bool TryNormalizeFormat(uint legacy, out uint unified)
    {
        unified = legacy < 8 ? 0u : legacy < Formats.Length ? Formats[legacy] : uint.MaxValue;
        return unified != uint.MaxValue;
    }

    public static uint[] Normalize(ReadOnlySpan<uint> words)
    {
        if (words.Length != 4)
            throw new InvalidDataException("A GCN buffer descriptor must contain four dwords.");
        if (IsProjection(words))
            return GcnStorageImageLowering.NormalizeProjection(words);
        var result = words.ToArray();
        if (TryNormalizeInPlace(result))
            return result;
        if (IsSwizzled(words))
            throw new InvalidDataException("GCN swizzled buffer addressing requires legacy element-size lowering.");
        var format = (words[3] >> 12) & 127;
        throw new InvalidDataException($"Unsupported GCN buffer format: data={format >> 3} number={format & 7}.");
    }

    public static bool TryNormalize(Span<uint> words)
    {
        if (words.Length != 4)
            return false;
        if (!IsProjection(words))
            return TryNormalizeInPlace(words);
        try
        {
            GcnStorageImageLowering.NormalizeProjection(words).CopyTo(words);
            return true;
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }

    internal static uint[] NormalizeOrUnbind(ReadOnlySpan<uint> words)
    {
        if (words.Length != 4 || IsProjection(words))
            return Normalize(words);
        var result = words.ToArray();
        UnbindUntranslatable(result);
        return result;
    }

    internal static bool TryNormalizeOrUnbind(Span<uint> words)
    {
        if (words.Length != 4 || IsProjection(words))
            return TryNormalize(words);
        UnbindUntranslatable(words);
        return true;
    }

    private static void UnbindUntranslatable(Span<uint> words)
    {
        if (TryNormalizeInPlace(words))
            return;
        var format = (words[3] >> 12) & 127;
        var swizzled = IsSwizzled(words);
        if (!ReportedBuffers.ContainsKey((format, swizzled)) && ReportedBuffers.TryAdd((format, swizzled), 0))
            Console.Error.WriteLine($"[GNMMODE][WARN] Unsupported GCN buffer descriptor bound as an empty buffer: data={format >> 3} " +
                $"number={format & 7} swizzled={swizzled} raw=[{words[0]:X8} {words[1]:X8} {words[2]:X8} {words[3]:X8}].");
        words.Clear();
    }

    private static bool IsProjection(ReadOnlySpan<uint> words) =>
        (words[3] & GcnStorageImageLowering.ProjectionMask) == GcnStorageImageLowering.ProjectionMarker;

    private static bool IsSwizzled(ReadOnlySpan<uint> words) => (words[1] & 0x80000000) != 0;

    private static bool TryNormalizeInPlace(Span<uint> words)
    {
        if ((words[3] >> 30) != 0)
        {
            words.Clear();
            return true;
        }
        // Untyped byte buffers do not give NUM_FORMAT a meaning when DATA_FORMAT is zero.
        if (IsSwizzled(words))
            return false;
        var legacy = (words[3] >> 12) & 127;
        var unified = SignedNormalized16x4WithoutZero;
        if (legacy != ((12u << 3) | 6u) && !TryNormalizeFormat(legacy, out unified))
            return false;
        // GCN V# addresses are 40-bit; bits 40..47 are not RDNA's address extension.
        words[1] &= 0xFFFF00FF;
        words[3] = (words[3] & ~(127u << 12)) | (unified << 12);
        return true;
    }

    private static uint[] BuildFormats()
    {
        var result = new uint[128];
        Array.Fill(result, uint.MaxValue);
        // GFX6/7 DATA_FORMAT uses the same component layouts as the common format table.
        // Preserve only exact pairs: legacy SNORM_OGL has no equivalent here.
        for (var unified = 0u; unified <= 77; unified++)
            if (Gfx10UnifiedFormat.TryDecodeBuffer(unified, out var data, out var number))
                result[(data << 3) | number] = unified;
        return result;
    }
}
