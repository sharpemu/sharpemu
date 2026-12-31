// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.ShaderCompiler.Evaluation;

public static class Gen5StoredElement
{
    private const int MaxRegisters = 4;
    private const int FormatCount = 128;

    private readonly record struct Field(int Bit, int Width);

    private sealed record Layout(uint Bytes, Field[] Fields, uint NumberFormat, bool MiniFloat);

    private static readonly Layout?[] _layouts = BuildLayouts();

    public static uint WholeBytes(uint format, uint registers) => Find(format, registers)?.Bytes ?? 0;

    public static uint[]? Pattern(uint format, ReadOnlySpan<uint> registers)
    {
        if (Find(format, (uint)registers.Length) is not { } layout)
        {
            return null;
        }

        Span<uint> words = stackalloc uint[MaxRegisters];
        words.Clear();
        for (var component = 0; component < layout.Fields.Length; component++)
        {
            var field = layout.Fields[component];
            if (!TryEncode(registers[component], field.Width, layout.NumberFormat, layout.MiniFloat, out var bits))
            {
                return null;
            }

            words[field.Bit / 32] |= bits << (field.Bit % 32);
        }

        return layout.Bytes switch
        {
            1 => [words[0] * 0x01010101u],
            2 => [words[0] * 0x00010001u],
            _ => Pattern(words[..(int)(layout.Bytes / sizeof(uint))]),
        };
    }

    public static uint[] Pattern(ReadOnlySpan<uint> words)
    {
        for (var length = 1; length <= words.Length / 2; length *= 2)
        {
            if (words.Length % length == 0 && words[length..].SequenceEqual(words[..^length]))
            {
                return words[..length].ToArray();
            }
        }

        return words.ToArray();
    }

    private static Layout? Find(uint format, uint registers) =>
        format < FormatCount && registers is not 0 and <= MaxRegisters ? _layouts[format * MaxRegisters + registers - 1] : null;

    private static Layout?[] BuildLayouts()
    {
        var layouts = new Layout?[FormatCount * MaxRegisters];
        for (var format = 1u; format < FormatCount; format++)
        {
            if (!Gfx10UnifiedFormat.TryDecodeBuffer(format, out var dataFormat, out var numberFormat))
            {
                continue;
            }

            for (var registers = 1u; registers <= MaxRegisters; registers++)
            {
                var components = Math.Min(registers, Gfx10UnifiedFormat.ComponentCount(dataFormat));
                var bytes = Gfx10UnifiedFormat.GetAccessByteSize(dataFormat, components);
                var fields = new Field[components];
                var stored = 0u;
                for (var component = 0u; component < components; component++)
                {
                    Gfx10UnifiedFormat.TryGetComponentLayout(dataFormat, component, out var byteOffset, out var bitOffset, out var bitCount);
                    fields[component] = new Field((int)(byteOffset * 8 + bitOffset), (int)bitCount);
                    stored += bitCount;
                }

                if (stored != 0 && stored == bytes * 8)
                {
                    layouts[format * MaxRegisters + registers - 1] = new Layout(bytes, fields, numberFormat, numberFormat == 7 && dataFormat is 6 or 7);
                }
            }
        }

        return layouts;
    }

    private static bool TryEncode(uint register, int width, uint numberFormat, bool miniFloat, out uint bits)
    {
        bits = register;
        if (width == 32)
        {
            return true;
        }

        var mask = (1u << width) - 1;
        var value = BitConverter.UInt32BitsToSingle(register);
        switch (numberFormat)
        {
            case 0:
                bits = float.IsNaN(value) ? 0 : (uint)Math.Round(Math.Clamp((double)value, 0, 1) * mask, MidpointRounding.ToEven);
                return true;
            case 1:
                bits = float.IsNaN(value) ? 0 : (uint)(int)Math.Round(Math.Clamp((double)value, -1, 1) * (mask >> 1), MidpointRounding.ToEven) & mask;
                return true;
            case 4:
                bits = Math.Min(register, mask);
                return true;
            case 5:
                var maximum = (int)(mask >> 1);
                bits = (uint)Math.Clamp((int)register, -maximum - 1, maximum) & mask;
                return true;
            case 7 when miniFloat:
                return TryEncodeMiniFloat(register, value, width - 5, out bits);
            case 7 when width == 16:
                return TryEncodeHalf(value, out bits);
            default:
                return false;
        }
    }

    private static bool TryEncodeHalf(float value, out uint bits)
    {
        const float largest = 65504f;
        const float smallestNormal = 1f / 16384;
        bits = 0;
        if (BitConverter.SingleToUInt32Bits(value) == 0)
        {
            return true;
        }

        if (!float.IsFinite(value) || Math.Abs(value) < smallestNormal)
        {
            return false;
        }

        bits = BitConverter.HalfToUInt16Bits((Half)Math.Clamp(value, -largest, largest));
        return true;
    }

    private static bool TryEncodeMiniFloat(uint register, float value, int mantissaBits, out uint bits)
    {
        bits = 0;
        if (float.IsNaN(value))
        {
            return false;
        }

        if (value <= 0)
        {
            return true;
        }

        if (((register >> 23) & 0xFF) < 113)
        {
            bits = (uint)MathF.Round(value * (1u << (14 + mantissaBits)), MidpointRounding.ToEven);
            return true;
        }

        var shift = 23 - mantissaBits;
        var rounded = register + (1u << (shift - 1)) - 1 + ((register >> shift) & 1);
        var exponent = (rounded >> 23) & 0xFF;
        bits = exponent >= 143 ? 31u << mantissaBits : ((exponent - 112) << mantissaBits) | ((rounded >> shift) & ((1u << mantissaBits) - 1));
        return true;
    }
}
