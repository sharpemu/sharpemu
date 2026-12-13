// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections.Concurrent;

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

    internal static bool IsFiniteSpectrum(ReadOnlySpan<float> real, ReadOnlySpan<float> imaginary)
    {
        for (var bin = 0; bin < real.Length; bin++)
        {
            if (!float.IsFinite(real[bin]) || !float.IsFinite(imaginary[bin]))
            {
                return false;
            }
        }

        return true;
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

    /// <summary>Adds X * H into the accumulator.</summary>
    internal static void MultiplyAccumulate(
        ReadOnlySpan<float> xReal,
        ReadOnlySpan<float> xImaginary,
        ReadOnlySpan<float> hReal,
        ReadOnlySpan<float> hImaginary,
        Span<float> accReal,
        Span<float> accImaginary)
    {
        for (var k = 0; k < accReal.Length; k++)
        {
            accReal[k] += (xReal[k] * hReal[k]) - (xImaginary[k] * hImaginary[k]);
            accImaginary[k] += (xImaginary[k] * hReal[k]) + (xReal[k] * hImaginary[k]);
        }
    }

    /// <summary>Reads N interleaved (real, imaginary) bins in the given storage format.</summary>
    internal static void ReadBins(ReadOnlySpan<byte> source, uint format, Span<float> real, Span<float> imaginary)
    {
        if (format == FormatFloat)
        {
            var values = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(source);
            for (var k = 0; k < real.Length; k++)
            {
                real[k] = values[2 * k];
                imaginary[k] = values[(2 * k) + 1];
            }

            return;
        }

        var halves = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, Half>(source);
        for (var k = 0; k < real.Length; k++)
        {
            real[k] = (float)halves[2 * k];
            imaginary[k] = (float)halves[(2 * k) + 1];
        }
    }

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
