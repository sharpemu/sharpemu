// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace SharpEmu.Libs.Acm;

/// <summary>
/// Uniformly partitioned overlap-add convolution as the ACM convolution reverb runs it. A block of N samples is
/// transformed with a 2N-point FFT (the block zero-padded), and N bins are kept: bin 0 holds the DC term with a zero
/// imaginary part and the Nyquist term is dropped, as the title prepares its impulse response the same way. Impulse
/// response partitions hold the e^(-i) transform (FMOD transforms with e^(+i) and stores the conjugate), so a block's
/// output spectrum is the sum over partitions p of X[now - p] * H[p]. The 2N-point inverse gives N output samples plus
/// N tail samples carried to the next block.
/// </summary>
internal static class AcmConvolution
{
    internal const uint FormatFloat = 0;
    internal const uint FormatHalf = 1;

    private static readonly ConcurrentDictionary<int, (float[] Cos, float[] Sin)> Twiddles = new();

    internal static int BinBytes(uint format) => format == FormatFloat ? 8 : 4;

    internal static bool IsSupportedFormat(uint format) => format is FormatFloat or FormatHalf;

    internal static bool IsFiniteSpectrum(ReadOnlySpan<byte> spectrum, uint format) =>
        format == FormatFloat
            ? !AnyHasAllBitsSet(MemoryMarshal.Cast<byte, uint>(spectrum), 0x7F80_0000u)
            : !AnyHasAllBitsSet(MemoryMarshal.Cast<byte, ushort>(spectrum), (ushort)0x7C00);

    private static bool AnyHasAllBitsSet<T>(ReadOnlySpan<T> values, T mask)
        where T : unmanaged, IBinaryInteger<T>
    {
        var index = 0;
        if (Vector256.IsHardwareAccelerated)
        {
            var masks = Vector256.Create(mask);
            for (; index <= values.Length - Vector256<T>.Count; index += Vector256<T>.Count)
            {
                if (Vector256.EqualsAny(Vector256.Create(values.Slice(index, Vector256<T>.Count)) & masks, masks))
                {
                    return true;
                }
            }
        }

        for (; index < values.Length; index++)
        {
            if ((values[index] & mask) == mask)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Transforms a block of N samples into its N stored bins.</summary>
    internal static void ForwardBlock(ReadOnlySpan<float> block, Span<float> real, Span<float> imaginary)
    {
        var n = block.Length;
        var size = n * 2;
        Span<float> re = size <= 4096 ? stackalloc float[size] : new float[size];
        Span<float> im = size <= 4096 ? stackalloc float[size] : new float[size];
        block.CopyTo(re);
        re[n..].Clear();
        im.Clear();
        Transform(re, im, inverse: false);
        re[..n].CopyTo(real);
        im[..n].CopyTo(imaginary);
        imaginary[0] = 0;
    }

    /// <summary>
    /// Turns N accumulated bins into 2N time samples: the first N are this block's output, the last N its tail.
    /// </summary>
    internal static void InverseBlock(ReadOnlySpan<float> real, ReadOnlySpan<float> imaginary, Span<float> samples)
    {
        var n = real.Length;
        var size = n * 2;
        Span<float> im = size <= 4096 ? stackalloc float[size] : new float[size];
        samples[0] = real[0];
        im[0] = 0;
        samples[n] = 0;
        im[n] = 0;
        for (var k = 1; k < n; k++)
        {
            samples[k] = real[k];
            im[k] = imaginary[k];
            samples[size - k] = real[k];
            im[size - k] = -imaginary[k];
        }

        Transform(samples, im, inverse: true);
        var scale = 1f / size;
        for (var i = 0; i < size; i++)
        {
            samples[i] *= scale;
        }
    }

    internal static void MultiplyAccumulate(
        ReadOnlySpan<byte> input,
        uint inputFormat,
        ReadOnlySpan<byte> filter,
        uint filterFormat,
        float gain,
        Span<float> accumulator)
    {
        var values = accumulator.Length;
        if (input.Length != values * BinBytes(inputFormat) / 2 || filter.Length != values * BinBytes(filterFormat) / 2)
        {
            throw new ArgumentException("The spectra and the accumulator must hold the same number of bins.");
        }

        var index = 0;
        if (Vector256.IsHardwareAccelerated)
        {
            var scale = Vector256.Create(gain);
            var imaginarySigns = Vector256.Create(-1f, 1f, -1f, 1f, -1f, 1f, -1f, 1f);
            var realLanes = Vector256.Create(0, 0, 2, 2, 4, 4, 6, 6);
            var imaginaryLanes = Vector256.Create(1, 1, 3, 3, 5, 5, 7, 7);
            var swappedLanes = Vector256.Create(1, 0, 3, 2, 5, 4, 7, 6);
            for (; index <= values - Vector256<float>.Count; index += Vector256<float>.Count)
            {
                var x = LoadBins(input, inputFormat, index);
                var h = LoadBins(filter, filterFormat, index) * scale;
                var sum = Vector256.Create(accumulator.Slice(index, Vector256<float>.Count)) +
                    (x * Vector256.Shuffle(h, realLanes)) +
                    (Vector256.Shuffle(x, swappedLanes) * Vector256.Shuffle(h, imaginaryLanes) * imaginarySigns);
                sum.CopyTo(accumulator.Slice(index, Vector256<float>.Count));
            }
        }

        for (; index < values; index += 2)
        {
            var xReal = ReadValue(input, inputFormat, index);
            var xImaginary = ReadValue(input, inputFormat, index + 1);
            var hReal = gain * ReadValue(filter, filterFormat, index);
            var hImaginary = gain * ReadValue(filter, filterFormat, index + 1);
            accumulator[index] += (xReal * hReal) - (xImaginary * hImaginary);
            accumulator[index + 1] += (xImaginary * hReal) + (xReal * hImaginary);
        }
    }

    private static Vector256<float> LoadBins(ReadOnlySpan<byte> source, uint format, int index)
    {
        if (format == FormatFloat)
        {
            return Vector256.Create(MemoryMarshal.Cast<byte, float>(source).Slice(index, Vector256<float>.Count));
        }

        var halves = Vector128.Create(MemoryMarshal.Cast<byte, ushort>(source).Slice(index, Vector128<ushort>.Count));
        return HalfToSingle(Vector256.WidenLower(halves.ToVector256Unsafe()));
    }

    private static Vector256<float> HalfToSingle(Vector256<uint> half)
    {
        var exponentMask = Vector256.Create(0x0F80_0000u);
        var exponentBias = Vector256.Create(0x3800_0000u);
        var bits = (half & Vector256.Create(0x7FFFu)) << 13;
        var exponent = bits & exponentMask;
        bits += exponentBias;
        bits += Vector256.Equals(exponent, exponentMask) & exponentBias;
        var subnormal = (bits + Vector256.Create(0x0080_0000u)).AsSingle() - Vector256.Create(1f / 16384f);
        var magnitude = Vector256.ConditionalSelect(
            Vector256.Equals(exponent, Vector256<uint>.Zero).AsSingle(),
            subnormal,
            bits.AsSingle());
        return (magnitude.AsUInt32() | ((half & Vector256.Create(0x8000u)) << 16)).AsSingle();
    }

    private static float ReadValue(ReadOnlySpan<byte> source, uint format, int index) =>
        format == FormatFloat
            ? BinaryPrimitives.ReadSingleLittleEndian(source[(index * sizeof(float))..])
            : (float)BinaryPrimitives.ReadHalfLittleEndian(source[(index * 2)..]);

    /// <summary>Writes N interleaved (real, imaginary) bins in the given storage format.</summary>
    internal static void WriteBins(ReadOnlySpan<float> real, ReadOnlySpan<float> imaginary, uint format, Span<byte> destination)
    {
        if (format == FormatFloat)
        {
            var values = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(destination);
            for (var k = 0; k < real.Length; k++)
            {
                values[2 * k] = real[k];
                values[(2 * k) + 1] = imaginary[k];
            }

            return;
        }

        var halves = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, Half>(destination);
        for (var k = 0; k < real.Length; k++)
        {
            halves[2 * k] = (Half)real[k];
            halves[(2 * k) + 1] = (Half)imaginary[k];
        }
    }

    /// <summary>In-place radix-2 complex FFT; the forward direction uses e^(-2*pi*i*k*n/size), unscaled.</summary>
    internal static void Transform(Span<float> re, Span<float> im, bool inverse)
    {
        var size = re.Length;
        for (int i = 1, j = 0; i < size; i++)
        {
            var bit = size >> 1;
            for (; (j & bit) != 0; bit >>= 1)
            {
                j ^= bit;
            }

            j ^= bit;
            if (i < j)
            {
                (re[i], re[j]) = (re[j], re[i]);
                (im[i], im[j]) = (im[j], im[i]);
            }
        }

        var (cos, sin) = Twiddles.GetOrAdd(size, static s =>
        {
            var c = new float[s / 2];
            var si = new float[s / 2];
            for (var k = 0; k < s / 2; k++)
            {
                var angle = -2.0 * Math.PI * k / s;
                c[k] = (float)Math.Cos(angle);
                si[k] = (float)Math.Sin(angle);
            }

            return (c, si);
        });

        var direction = inverse ? -1f : 1f;
        for (var length = 2; length <= size; length <<= 1)
        {
            var half = length >> 1;
            var step = size / length;
            for (var start = 0; start < size; start += length)
            {
                for (var k = 0; k < half; k++)
                {
                    var wr = cos[k * step];
                    var wi = direction * sin[k * step];
                    var a = start + k;
                    var b = a + half;
                    var tr = (re[b] * wr) - (im[b] * wi);
                    var ti = (re[b] * wi) + (im[b] * wr);
                    re[b] = re[a] - tr;
                    im[b] = im[a] - ti;
                    re[a] += tr;
                    im[a] += ti;
                }
            }
        }
    }
}
