// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Scheduling;
using Silk.NET.Vulkan;

namespace SharpEmu.Libs.Gpu.Images;

public enum SamplerClampMode : uint
{
    Wrap = 0,
    Mirror = 1,
    ClampLastTexel = 2,
    MirrorOnceLastTexel = 3,
    ClampHalfBorder = 4,
    MirrorOnceHalfBorder = 5,
    ClampBorder = 6,
    MirrorOnceBorder = 7,
}

public enum SamplerFilter : uint
{
    Point = 0,
    Bilinear = 1,
    AnisotropicPoint = 2,
    AnisotropicLinear = 3,
}

public enum SamplerMipFilter : uint
{
    None = 0,
    Point = 1,
    Linear = 2,
}

public enum SamplerBorderColor : uint
{
    TransparentBlack = 0,
    OpaqueBlack = 1,
    OpaqueWhite = 2,
    FromTable = 3,
}

// FILTER_MODE (word 0 bits 30:29): what the filter makes of the texels it weighs. Blend is the weighted average; Minimum
// and Maximum take the smallest and largest of the texels with a nonzero weight, per component.
public enum SamplerFilterMode : uint
{
    Blend = 0,
    Minimum = 1,
    Maximum = 2,
}

// One Vulkan sampler per distinct guest sampler descriptor and view numeric class,
// created on first use. The guest border color has no numeric class; Vulkan's has to
// match the sampled view, and integer views cannot be filtered.
public sealed unsafe class SamplerStore : IDisposable
{
    private readonly GpuDeviceInfo _device;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(uint, uint, uint, uint, bool, bool, bool), Sampler> _samplers = new();
    private readonly object _gate = new();

    public SamplerStore(GpuDeviceInfo device) => _device = device;

    public int Count => _samplers.Count;

    // The render thread and the render workers look samplers up for every binding: a lookup reads the concurrent map
    // without a lock, and only the creation of a new sampler takes the gate. minmaxFilterable: every view the sampler
    // reads has a format that can be min/max filtered (SAMPLED_IMAGE_FILTER_MINMAX); a reduction over another format is
    // undefined, so it stays a blend.
    public Sampler GetSampler(in SamplerDescriptorWords words, bool integerView, bool? depthCompare = null, bool minmaxFilterable = true) =>
        GetSamplerCore(in words, integerView, depthCompare ?? words.DepthCompareFunction != 0, minmaxFilterable);

    private Sampler GetSamplerCore(in SamplerDescriptorWords words, bool integerView, bool depthCompare, bool minmaxFilterable)
    {
        var key = (words[0], words[1], words[2], words[3], integerView, depthCompare, minmaxFilterable);
        // Every sampler binding of every draw asks; only the first of each kind creates.
        if (_samplers.TryGetValue(key, out var found))
        {
            return found;
        }

        lock (_gate)
        {
            if (_samplers.TryGetValue(key, out var existing))
            {
                return existing;
            }

            var sampler = CreateSampler(words, integerView, depthCompare, minmaxFilterable);
            _samplers[key] = sampler;
            return sampler;
        }
    }

    private static bool IsAnisotropic(uint filter) => (SamplerFilter)filter switch
    {
        SamplerFilter.AnisotropicPoint or SamplerFilter.AnisotropicLinear => true,
        SamplerFilter.Point or SamplerFilter.Bilinear => false,
        _ => throw SubmissionScheduler.Fatal($"The sampler filter is unknown: filter={filter}."),
    };

    private static Filter ToFilter(uint filter) => (SamplerFilter)filter switch
    {
        SamplerFilter.Point or SamplerFilter.AnisotropicPoint => Filter.Nearest,
        SamplerFilter.Bilinear or SamplerFilter.AnisotropicLinear => Filter.Linear,
        _ => throw SubmissionScheduler.Fatal($"The sampler filter is unknown: filter={filter}."),
    };

    private static SamplerAddressMode ToAddressMode(uint clamp) => (SamplerClampMode)clamp switch
    {
        SamplerClampMode.Wrap => SamplerAddressMode.Repeat,
        SamplerClampMode.Mirror => SamplerAddressMode.MirroredRepeat,
        SamplerClampMode.ClampLastTexel => SamplerAddressMode.ClampToEdge,
        SamplerClampMode.MirrorOnceLastTexel => SamplerAddressMode.MirrorClampToEdge,
        SamplerClampMode.ClampHalfBorder => SamplerAddressMode.ClampToBorder,
        SamplerClampMode.MirrorOnceHalfBorder => SamplerAddressMode.MirrorClampToEdge,
        SamplerClampMode.ClampBorder => SamplerAddressMode.ClampToBorder,
        SamplerClampMode.MirrorOnceBorder => SamplerAddressMode.MirrorClampToEdge,
        _ => throw SubmissionScheduler.Fatal($"The sampler clamp mode is unknown: clamp={clamp}."),
    };

    // Bit per reserved ratio encoding already reported, so each warns once.
    private static int _reportedReservedAnisotropyRatios;

    private static float ReservedAnisotropyRatio(uint ratio)
    {
        var bit = 1 << (int)(ratio & 0x7);
        if ((Interlocked.Or(ref _reportedReservedAnisotropyRatios, bit) & bit) == 0)
        {
            Console.Error.WriteLine($"[LOADER][WARN] A reserved sampler anisotropy ratio is clamped to 16x: ratio={ratio}.");
        }

        return 16.0f;
    }

    // FILTER_MODE as a Vulkan reduction. A comparison sampler compares before it filters and keeps the weighted
    // average (Vulkan allows no other with comparison), and an integer view is point-sampled, where one texel is
    // weighed and every reduction is that texel.
    internal static SamplerReductionMode ReductionMode(in SamplerDescriptorWords words, bool integerView, bool depthCompare) =>
        integerView || depthCompare ? SamplerReductionMode.WeightedAverage : (SamplerFilterMode)words.FilterMode switch
        {
            SamplerFilterMode.Minimum => SamplerReductionMode.Min,
            SamplerFilterMode.Maximum => SamplerReductionMode.Max,
            // 3 is reserved; the weighted average is the documented default.
            _ => SamplerReductionMode.WeightedAverage,
        };

    private static int _reportedUnsupportedReduction;
    private static int _reportedUnfilterableMinmaxFormat;
    private static int _reportedDegamma;

    // FORCE_DEGAMMA reads the texels as sRGB whatever the view's format, and SKIP_DEGAMMA reads an sRGB view without its
    // conversion. A Vulkan sampler has no such state (the view's format would have to change), so neither is applied.
    // DegammaRequest names what a descriptor asks for, null when it asks for neither.
    internal static string? DegammaRequest(in SamplerDescriptorWords words) => (words.ForceDegamma, words.SkipDegamma) switch
    {
        (true, true) => "FORCE_DEGAMMA and SKIP_DEGAMMA",
        (true, false) => "FORCE_DEGAMMA",
        (false, true) => "SKIP_DEGAMMA",
        _ => null,
    };

    // Each kind is reported once, with the first descriptor that asks for it, so a run shows whether a title uses them.
    private static void ReportDegamma(in SamplerDescriptorWords words)
    {
        var kinds = (words.ForceDegamma ? 1 : 0) | (words.SkipDegamma ? 2 : 0);
        if (kinds == 0 || (Interlocked.Or(ref _reportedDegamma, kinds) & kinds) == kinds)
        {
            return;
        }

        Console.Error.WriteLine(
            $"[GPU][WARN] A sampler asks for {DegammaRequest(words)}, which is not applied: words={words[0]:x8},{words[1]:x8},{words[2]:x8},{words[3]:x8}.");
    }

    private Sampler CreateSampler(in SamplerDescriptorWords words, bool integerView, bool depthCompare, bool minmaxFilterable)
    {
        if ((SamplerBorderColor)words.BorderColorType == SamplerBorderColor.FromTable)
        {
            Console.Error.WriteLine($"[LOADER][WARN] A table border color is approximated as transparent black: index={words.BorderColorIndex}.");
        }

        ReportDegamma(words);
        var info = DescribeSampler(words, integerView, depthCompare);
        info.MipLodBias = Math.Clamp(info.MipLodBias, -_device.MaxSamplerLodBias, _device.MaxSamplerLodBias);
        var reduction = new SamplerReductionModeCreateInfo
        {
            SType = StructureType.SamplerReductionModeCreateInfo,
            ReductionMode = ReductionMode(words, integerView, depthCompare),
        };
        if (reduction.ReductionMode != SamplerReductionMode.WeightedAverage)
        {
            if (_device.SamplerFilterMinmaxSupported && !minmaxFilterable)
            {
                if (Interlocked.Exchange(ref _reportedUnfilterableMinmaxFormat, 1) == 0)
                {
                    Console.Error.WriteLine(
                        $"[GPU][WARN] A minimum or maximum sampler is filtered as a weighted average: a view it reads has a format that cannot be min/max filtered: words={words[0]:x8},{words[1]:x8},{words[2]:x8},{words[3]:x8}.");
                }
            }
            else if (_device.SamplerFilterMinmaxSupported)
            {
                info.PNext = &reduction;
            }
            else if (Interlocked.Exchange(ref _reportedUnsupportedReduction, 1) == 0)
            {
                Console.Error.WriteLine(
                    $"[GPU][WARN] A minimum or maximum sampler is filtered as a weighted average: the device lacks samplerFilterMinmax: words={words[0]:x8},{words[1]:x8},{words[2]:x8},{words[3]:x8}.");
            }
        }

        var result = _device.Vk.CreateSampler(_device.Device, &info, null, out var sampler);
        if (result != Result.Success || sampler.Handle == 0)
        {
            throw SubmissionScheduler.Fatal($"vkCreateSampler failed: result={result} words={words[0]:x8},{words[1]:x8},{words[2]:x8},{words[3]:x8}.");
        }

        return sampler;
    }

    internal static SamplerCreateInfo DescribeSampler(in SamplerDescriptorWords words, bool integerView, bool depthCompare)
    {
        var magnify = integerView ? (uint)SamplerFilter.Point : words.MagnifyFilter;
        var minify = integerView ? (uint)SamplerFilter.Point : words.MinifyFilter;
        var anisotropic = IsAnisotropic(magnify) || IsAnisotropic(minify);
        var anisotropyRatio = 1.0f;
        if (anisotropic)
        {
            anisotropyRatio = words.MaxAnisotropyRatio switch
            {
                0 => 1.0f,
                1 => 2.0f,
                2 => 4.0f,
                3 => 8.0f,
                4 => 16.0f,
                // The reserved encodings clamp to the 16x maximum instead of failing.
                _ => ReservedAnisotropyRatio(words.MaxAnisotropyRatio),
            };
        }

        var mipFilter = (SamplerMipFilter)words.MipFilter;
        if (integerView && mipFilter == SamplerMipFilter.Linear)
        {
            mipFilter = SamplerMipFilter.Point;
        }

        var minLod = 0.0f;
        var maxLod = 0.0f;
        if (mipFilter != SamplerMipFilter.None)
        {
            minLod = words.MinLod / 256.0f;
            maxLod = Math.Max(minLod, words.MaxLod / 256.0f);
        }

        // CreateSampler reports the approximation once per sampler; describing a sampler has no side effect.
        var borderType = (SamplerBorderColor)words.BorderColorType;
        if (borderType == SamplerBorderColor.FromTable)
        {
            borderType = SamplerBorderColor.TransparentBlack;
        }

        var border = borderType switch
        {
            SamplerBorderColor.TransparentBlack => integerView ? BorderColor.IntTransparentBlack : BorderColor.FloatTransparentBlack,
            SamplerBorderColor.OpaqueBlack => integerView ? BorderColor.IntOpaqueBlack : BorderColor.FloatOpaqueBlack,
            SamplerBorderColor.OpaqueWhite => integerView ? BorderColor.IntOpaqueWhite : BorderColor.FloatOpaqueWhite,
            _ => throw SubmissionScheduler.Fatal($"The border color type is unknown: type={words.BorderColorType}."),
        };

        var info = new SamplerCreateInfo
        {
            SType = StructureType.SamplerCreateInfo,
            MagFilter = ToFilter(magnify),
            MinFilter = ToFilter(minify),
            MipmapMode = mipFilter == SamplerMipFilter.Linear ? SamplerMipmapMode.Linear : SamplerMipmapMode.Nearest,
            AddressModeU = ToAddressMode(words.ClampX),
            AddressModeV = ToAddressMode(words.ClampY),
            AddressModeW = ToAddressMode(words.ClampZ),
            MipLodBias = words.LodBias,
            AnisotropyEnable = anisotropic,
            MaxAnisotropy = anisotropyRatio,
            CompareEnable = depthCompare,
            CompareOp = (CompareOp)words.DepthCompareFunction,
            MinLod = minLod,
            MaxLod = maxLod,
            BorderColor = border,
            UnnormalizedCoordinates = words.ForceUnnormalizedCoordinates,
        };

        if (words.ForceUnnormalizedCoordinates)
        {
            info.AddressModeU = SamplerAddressMode.ClampToEdge;
            info.AddressModeV = SamplerAddressMode.ClampToEdge;
            info.AddressModeW = SamplerAddressMode.ClampToEdge;
            info.MipmapMode = SamplerMipmapMode.Nearest;
            info.MinLod = 0.0f;
            info.MaxLod = 0.0f;
            info.AnisotropyEnable = false;
            info.MaxAnisotropy = 1.0f;
            info.CompareEnable = false;
            info.MipLodBias = 0.0f;
        }

        return info;
    }

    public void Dispose()
    {
        foreach (var sampler in _samplers.Values)
        {
            _device.InvalidateDescriptorResources();
            _device.Vk.DestroySampler(_device.Device, sampler, null);
        }

        _samplers.Clear();
    }
}
