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

public enum SamplerFilterMode : uint
{
    Blend = 0,
    Min = 1,
    Max = 2,
}

public enum SamplerBorderColor : uint
{
    TransparentBlack = 0,
    OpaqueBlack = 1,
    OpaqueWhite = 2,
    FromTable = 3,
}

// One Vulkan sampler per distinct guest sampler descriptor and view numeric class,
// created on first use. The guest border color has no numeric class; Vulkan's has to
// match the sampled view, and integer views cannot be filtered.
public sealed unsafe class SamplerStore : IDisposable
{
    private readonly GpuDeviceInfo _device;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(uint, uint, uint, uint, bool, bool), Sampler> _samplers = new();
    private readonly object _gate = new();

    public SamplerStore(GpuDeviceInfo device) => _device = device;

    public int Count => _samplers.Count;

    // minmaxFilterable: every view the sampler reads has a format that can be min/max filtered
    // (SAMPLED_IMAGE_FILTER_MINMAX); a reduction over another format is undefined, so it stays a blend.
    public Sampler GetSampler(in SamplerDescriptorWords words, bool integerView, bool minmaxFilterable = true)
    {
        lock (_samplers)
        {
            return GetSamplerCore(in words, integerView, minmaxFilterable);
        }
    }

    private Sampler GetSamplerCore(in SamplerDescriptorWords words, bool integerView, bool minmaxFilterable)
    {
        var key = (words[0], words[1], words[2], words[3], integerView, minmaxFilterable);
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

            var sampler = CreateSampler(words, integerView, minmaxFilterable);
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

    private static int _reportedMissingFilterMinmax;
    private static int _reportedUnfilterableMinmaxFormat;

    // Reduction needs samplerFilterMinmax and views whose format supports it; otherwise the sampler stays a weighted blend.
    private SamplerReductionMode? ReductionMode(uint filterMode, bool minmaxFilterable)
    {
        var mode = (SamplerFilterMode)filterMode switch
        {
            SamplerFilterMode.Min => SamplerReductionMode.Min,
            SamplerFilterMode.Max => SamplerReductionMode.Max,
            // Blend, and the reserved value 3.
            _ => (SamplerReductionMode?)null,
        };
        if (mode is not null && _device.SamplerFilterMinmaxSupported && !minmaxFilterable)
        {
            if (Interlocked.Exchange(ref _reportedUnfilterableMinmaxFormat, 1) == 0)
            {
                Console.Error.WriteLine("[LOADER][WARN] A min/max sampler reads a view whose format cannot be min/max filtered; blend is used.");
            }

            return null;
        }

        if (mode is null || _device.SamplerFilterMinmaxSupported)
        {
            return mode;
        }

        if (Interlocked.Exchange(ref _reportedMissingFilterMinmax, 1) == 0)
        {
            Console.Error.WriteLine("[LOADER][WARN] A min/max sampler filter mode needs samplerFilterMinmax, which this device lacks; blend is used.");
        }

        return null;
    }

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

    private Sampler CreateSampler(in SamplerDescriptorWords words, bool integerView, bool minmaxFilterable)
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
            maxLod = words.MaxLod / 256.0f;
        }

        var borderType = (SamplerBorderColor)words.BorderColorType;
        if (borderType == SamplerBorderColor.FromTable)
        {
            Console.Error.WriteLine($"[LOADER][WARN] A table border color is approximated as transparent black: index={words.BorderColorIndex}.");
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
            MipLodBias = (short)((words.LodBias ^ 0x2000) - 0x2000) / 256.0f,
            AnisotropyEnable = anisotropic,
            MaxAnisotropy = anisotropyRatio,
            CompareEnable = words.DepthCompareFunction != 0,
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

        // Integer views are point filtered, so a reduction has nothing to reduce.
        var reduction = integerView ? null : ReductionMode(words.FilterMode, minmaxFilterable);
        var reductionInfo = new SamplerReductionModeCreateInfo
        {
            SType = StructureType.SamplerReductionModeCreateInfo,
            ReductionMode = reduction ?? SamplerReductionMode.WeightedAverage,
        };
        if (reduction is not null)
        {
            info.PNext = &reductionInfo;
        }

        var result = _device.Vk.CreateSampler(_device.Device, &info, null, out var sampler);
        if (result != Result.Success || sampler.Handle == 0)
        {
            throw SubmissionScheduler.Fatal($"vkCreateSampler failed: result={result} words={words[0]:x8},{words[1]:x8},{words[2]:x8},{words[3]:x8}.");
        }

        return sampler;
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
