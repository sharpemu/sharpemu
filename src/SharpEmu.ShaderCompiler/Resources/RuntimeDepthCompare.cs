// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.ShaderCompiler.Resources;

public static class RuntimeDepthCompare
{
    public const int SamplerFunction = 8;

    internal static bool CanPair(ImageResource image) => image.DepthCompare &&
        image.ResourceClass == ImageResourceClass.Sampled && image.Dimension is ImageDimension.Dim2D or ImageDimension.Dim2DArray;

    internal static void AddViews(ShaderResourceInfo info)
    {
        var count = info.Images.Count;
        var pairs = info.SampledPairs.Count;
        for (var i = 0; i < count; i++)
        {
            var image = info.Images[i];
            if (!CanPair(image)) continue;
            var color = image.Clone();
            color.DepthCompare = false;
            color.EmulatedCompareFunction = SamplerFunction;
            color.NativeCompareView = i;
            image.ColorCompareView = info.Images.Count;
            info.Images.Add(color);
            for (var j = 0; j < pairs; j++)
            {
                if (info.SampledPairs[j].Image != i) continue;
                var pair = info.SampledPairs[j].Clone();
                pair.Image = (uint)image.ColorCompareView;
                info.SampledPairs.Add(pair);
            }
        }
    }

    public static bool UsesColor(ReadOnlySpan<uint> words) => words.Length >= 4 &&
        (words[0] != 0 || (words[1] & 255) != 0) && !GuestImageFormat.HasDepthEquivalent(GuestImageFormat.FormatOf(words));

    internal static ResourceSpecialization Canonical(ShaderResourcePlan plan, ResourceSpecialization source)
    {
        ResourceSpecialization? result = null;
        var images = plan.Info.Images;
        for (var i = 0; i < Math.Max(source.Images.Count, images.Count); i++)
        {
            var role = i < images.Count ? images[i] : null;
            if (i >= source.Images.Count)
            {
                // Old direct prewarm records have one image per guest T#.
                if (role == null || (uint)role.NativeCompareView >= source.Images.Count) break;
                result ??= source.Clone();
                result.Images.Add(source.Images[role.NativeCompareView] with { EmulatedCompareFunction = SamplerFunction });
                continue;
            }
            var current = source.Images[i];
            var function = role?.NativeCompareView >= 0 ? SamplerFunction :
                role?.ColorCompareView >= 0 && current.Dimension is ImageDimension.Dim2D or ImageDimension.Dim2DArray or ImageDimension.Cube ? -1 :
                current.EmulatedCompareFunction >= 0 ? SamplerFunction : -1;
            if (function == current.EmulatedCompareFunction) continue;
            result ??= source.Clone();
            result.Images[i] = current with { EmulatedCompareFunction = function };
        }
        return result ?? source;
    }

    public static void Write(uint[] data, BindingLayout layout, IReadOnlyList<ImageResource> images,
        IReadOnlyList<uint[]> imageWords, IReadOnlyList<uint[]> samplerWords)
    {
        for (var i = 0; i < layout.CompareSamplerCount; i += 8)
        {
            uint packed = 0;
            for (var j = i; j < Math.Min(i + 8, (int)layout.CompareSamplerCount); j++)
            {
                var words = samplerWords[j];
                var function = words[0] >> 12 & 7;
                var normalized = (words[0] & (1u << 15)) == 0;
                var linear = (words[2] >> 20 & 15) == 5; // Both spatial filters are bilinear.
                packed |= (function | (normalized && linear ? 8u : 0u)) << ((j - i) * 4);
            }
            data[layout.CompareSamplersDword + i / 8] = packed;
        }
        for (var i = 0; i < layout.CompareImageCount; i += 32)
        {
            uint mask = 0;
            for (var j = i; j < Math.Min(i + 32, (int)layout.CompareImageCount); j++)
                if (images[j].ColorCompareView >= 0 && UsesColor(imageWords[j])) mask |= 1u << (j - i);
            data[layout.CompareImagesDword + i / 32] = mask;
        }
    }
}
