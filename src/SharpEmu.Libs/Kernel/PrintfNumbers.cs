// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Globalization;
using System.Numerics;

namespace SharpEmu.Libs.Kernel;

internal static class PrintfNumbers
{
    private const int DefaultPrecision = 6;
    private const int MantissaBits = 52;
    private const int ExponentBias = 1075;
    private const int LargestUInt64PowerOfTen = 19;
    private const int LargestInlineLeftShift = 10;

    internal static string FormatDouble(double value, char specifier, int precision, bool alternateForm)
    {
        var upper = char.IsAsciiLetterUpper(specifier);
        if (double.IsNaN(value))
        {
            return upper ? "NAN" : "nan";
        }

        var sign = double.IsNegative(value) ? "-" : string.Empty;
        if (double.IsInfinity(value))
        {
            return sign + (upper ? "INF" : "inf");
        }

        var digits = precision < 0 ? DefaultPrecision : precision;
        var magnitude = Math.Abs(value);
        var exponentMark = upper ? 'E' : 'e';
        return sign + char.ToLowerInvariant(specifier) switch
        {
            'f' => FormatFixed(magnitude, digits, alternateForm),
            'e' => FormatExponent(magnitude, digits, exponentMark, alternateForm),
            'g' => FormatGeneral(magnitude, Math.Max(digits, 1), exponentMark, alternateForm),
            _ => throw new ArgumentOutOfRangeException(nameof(specifier)),
        };
    }

    internal static string ApplyIntegerPrecision(string digits, int precision) =>
        precision == 0 && digits == "0" ? string.Empty : digits.PadLeft(Math.Max(precision, 0), '0');

    internal static string PadWithZeros(string text, int width)
    {
        if (width <= text.Length)
        {
            return text;
        }

        var prefix = text.Length > 0 && text[0] is '+' or '-' or ' ' ? 1 : 0;
        if (text.AsSpan(prefix).StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            prefix += 2;
        }

        return string.Concat(text.AsSpan(0, prefix), new string('0', width - text.Length), text.AsSpan(prefix));
    }

    private static string FormatFixed(double magnitude, int precision, bool alternateForm)
    {
        var digits = ScaleToFixed(magnitude, precision).PadLeft(precision + 1, '0');
        return InsertPoint(digits, digits.Length - precision, alternateForm);
    }

    private static string FormatExponent(double magnitude, int precision, char exponentMark, bool alternateForm)
    {
        var (digits, exponent) = ScaleToSignificant(magnitude, precision + 1);
        return InsertPoint(digits, 1, alternateForm) + FormatExponentSuffix(exponent, exponentMark);
    }

    private static string FormatGeneral(double magnitude, int significant, char exponentMark, bool alternateForm)
    {
        var (digits, exponent) = ScaleToSignificant(magnitude, significant);
        var usesExponent = exponent < -4 || exponent >= significant;
        var pointPosition = usesExponent ? 1 : exponent + 1;
        if (pointPosition < 1)
        {
            digits = new string('0', 1 - pointPosition) + digits;
            pointPosition = 1;
        }

        if (!alternateForm)
        {
            digits = digits[..Math.Max(digits.AsSpan().TrimEnd('0').Length, pointPosition)];
        }

        var text = InsertPoint(digits, pointPosition, alternateForm);
        return usesExponent ? text + FormatExponentSuffix(exponent, exponentMark) : text;
    }

    private static string InsertPoint(string digits, int position, bool alwaysShowPoint) =>
        position < digits.Length || alwaysShowPoint
            ? string.Concat(digits.AsSpan(0, position), ".", digits.AsSpan(position))
            : digits;

    private static string FormatExponentSuffix(int exponent, char exponentMark) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"{exponentMark}{(exponent < 0 ? '-' : '+')}{Math.Abs(exponent):00}");

    private static string ScaleToFixed(double magnitude, int precision)
    {
        var (mantissa, exponent) = Decompose(magnitude);
        if (precision > LargestUInt64PowerOfTen || exponent > LargestInlineLeftShift)
        {
            return ScaleExactly(mantissa, exponent, precision).ToString(CultureInfo.InvariantCulture);
        }

        var scaled = (UInt128)mantissa * PowerOfTen(precision);
        if (exponent >= 0)
        {
            return (scaled << exponent).ToString(CultureInfo.InvariantCulture);
        }

        var shift = -exponent;
        if (shift >= 128)
        {
            return "0";
        }

        var quotient = scaled >> shift;
        var remainder = scaled - (quotient << shift);
        var half = UInt128.One << (shift - 1);
        if (remainder > half || (remainder == half && UInt128.IsOddInteger(quotient)))
        {
            quotient++;
        }

        return quotient.ToString(CultureInfo.InvariantCulture);
    }

    private static (string Digits, int Exponent) ScaleToSignificant(double magnitude, int significant)
    {
        if (magnitude == 0)
        {
            return (new string('0', significant), 0);
        }

        var (mantissa, binaryExponent) = Decompose(magnitude);
        var exponent = (int)Math.Floor(Math.Log10(magnitude));
        while (true)
        {
            var digits = ScaleExactly(mantissa, binaryExponent, significant - 1 - exponent)
                .ToString(CultureInfo.InvariantCulture);
            if (digits.Length == significant && digits != "0")
            {
                return (digits, exponent);
            }

            exponent += digits.Length > significant ? 1 : -1;
        }
    }

    private static BigInteger ScaleExactly(ulong mantissa, int binaryExponent, int decimalExponent)
    {
        BigInteger numerator = mantissa;
        var denominator = BigInteger.One;
        if (binaryExponent >= 0)
        {
            numerator <<= binaryExponent;
        }
        else
        {
            denominator <<= -binaryExponent;
        }

        if (decimalExponent >= 0)
        {
            numerator *= BigInteger.Pow(10, decimalExponent);
        }
        else
        {
            denominator *= BigInteger.Pow(10, -decimalExponent);
        }

        var quotient = BigInteger.DivRem(numerator, denominator, out var remainder);
        var comparison = (remainder << 1).CompareTo(denominator);
        return comparison > 0 || (comparison == 0 && !quotient.IsEven) ? quotient + 1 : quotient;
    }

    private static (ulong Mantissa, int Exponent) Decompose(double magnitude)
    {
        var bits = BitConverter.DoubleToUInt64Bits(magnitude);
        var fraction = bits & ((1UL << MantissaBits) - 1);
        var exponent = (int)(bits >> MantissaBits);
        return exponent == 0
            ? (fraction, 1 - ExponentBias)
            : (fraction | (1UL << MantissaBits), exponent - ExponentBias);
    }

    private static ulong PowerOfTen(int exponent)
    {
        var result = 1UL;
        for (var i = 0; i < exponent; i++)
        {
            result *= 10;
        }

        return result;
    }
}
