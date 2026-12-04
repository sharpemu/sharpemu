// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.ShaderCompiler.Vulkan;
using Silk.NET.Vulkan;

namespace SharpEmu.Libs.Gpu.Images;

// The conversion shader addresses fields from the low end of the packed word.
// LowToNative gives the corresponding Vulkan component for each field.
internal readonly record struct PackedColorTarget(PackedColorLayout Layout, ColorComponentMap LowToNative, bool Srgb = false)
{
    internal Format StorageFormat => Layout.SharedExponent ? Format.R16G16B16A16Sfloat : Format.R8G8B8A8Unorm;
    internal Format AttachmentFormat => Srgb ? Format.R8G8B8A8Srgb : StorageFormat;

    // Null for a format no packed conversion covers (an R64 view of a 64-bit atomic image, for example).
    internal static PackedColorTarget? TryEncoding(Format format) => format switch
    {
        Format.R4G4UnormPack8 => new(new(4, 4, 0, 0), ColorComponentMap.Gr),
        Format.R4G4B4A4UnormPack16 => new(new(4, 4, 4, 4), ColorComponentMap.Abgr),
        Format.B4G4R4A4UnormPack16 => new(new(4, 4, 4, 4), ColorComponentMap.Argb),
        Format.A4R4G4B4UnormPack16 => new(new(4, 4, 4, 4), ColorComponentMap.Bgra),
        Format.A4B4G4R4UnormPack16 => new(new(4, 4, 4, 4), ColorComponentMap.Identity),
        Format.R5G5B5A1UnormPack16 => new(new(1, 5, 5, 5), ColorComponentMap.Abgr),
        Format.B5G5R5A1UnormPack16 => new(new(1, 5, 5, 5), ColorComponentMap.Argb),
        Format.A1R5G5B5UnormPack16 => new(new(5, 5, 5, 1), ColorComponentMap.Bgra),
        (Format)1000470000 => new(new(5, 5, 5, 1), ColorComponentMap.Identity), // A1B5G5R5_UNORM_PACK16
        Format.R5G6B5UnormPack16 => new(new(5, 6, 5, 0), ColorComponentMap.Bgra),
        Format.B5G6R5UnormPack16 => new(new(5, 6, 5, 0), ColorComponentMap.Identity),
        Format.R8Unorm or Format.R8Srgb => new(new(8, 0, 0, 0), ColorComponentMap.Identity, format == Format.R8Srgb),
        Format.R8G8Unorm => new(new(8, 8, 0, 0), ColorComponentMap.Identity),
        Format.R8G8B8A8Unorm => new(new(8, 8, 8, 8), ColorComponentMap.Identity),
        Format.B8G8R8A8Unorm => new(new(8, 8, 8, 8), ColorComponentMap.Bgra),
        Format.E5B9G9R9UfloatPack32 => new(new(9, 9, 9, 0, true), ColorComponentMap.Identity),
        _ => null,
    };

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Format, byte> Reported = new();

    internal static ColorTargetResolution? Select(ColorTargetResolution color, IImageFormatSupport? device) =>
        TrySelect(ref color, device) ? color : null;

    internal static bool TrySelect(ref ColorTargetResolution color, IImageFormatSupport? device) =>
        device is null || device.SupportsColorAttachment(color.Request.View.Format) || TrySelectUnsupported(ref color, device);

    private static bool TrySelectUnsupported(ref ColorTargetResolution color, IImageFormatSupport device)
    {
        var format = color.Request.View.Format;
        // Without a packed conversion the target stays as it was before proxies: bound in its own format.
        if (TryEncoding(format) is not { } encoding)
        {
            if (Reported.TryAdd(format, 0))
                Console.Error.WriteLine($"[GPU][WARN] Color target {format} is not renderable and has no packed conversion; it stays bound in its own format.");
            return true;
        }
        var samples = color.Samples;
        if (samples > 1 && (!device.StorageImageMultisampleSupported ||
            !SupportsSamples(ViewFormatRules.PackedStorageFormat(format), ImageUsageFlags.StorageBit) ||
            !SupportsSamples(encoding.AttachmentFormat, ImageUsageFlags.ColorAttachmentBit | ImageUsageFlags.StorageBit) ||
            !SupportsSamples(color.Request.Description.PixelFormat, ImageUsageFlags.SampledBit | ImageUsageFlags.StorageBit |
                ImageUsageFlags.TransferSrcBit | ImageUsageFlags.TransferDstBit, ImageCreateFlags.CreateMutableFormatBit | ImageCreateFlags.CreateExtendedUsageBit)))
        {
            if (Reported.TryAdd(format, 0))
                Console.Error.WriteLine($"[GPU][WARN] Leaving {color.Samples}x color target {format} unbound: packed writeback requires shaderStorageImageMultisample and storage support at this sample count.");
            return false;
        }
        color = color with { Proxy = encoding, ExportMapping = encoding.LowToNative.Then(color.ExportMapping) };
        return true;

        bool SupportsSamples(Format view, ImageUsageFlags usage, ImageCreateFlags flags = 0) =>
            device.TryGetImageFormatProperties(view, ImageType.Type2D, ImageTiling.Optimal, usage, flags, out var properties) &&
            (properties.SampleCounts & ImageDescription.VulkanSampleCount(samples)) != 0;
    }

    internal ColorComponentMap NativeToLow
    {
        get
        {
            byte inverse = 0;
            for (uint i = 0; i < 4; i++) inverse |= (byte)(i << (int)(LowToNative.Map(i) * 2));
            return new(inverse);
        }
    }

    internal ClearColorValue ConvertClear(ClearColorValue native)
    {
        ReadOnlySpan<uint> c = [native.Uint32_0, native.Uint32_1, native.Uint32_2, native.Uint32_3];
        return new ClearColorValue { Uint32_0 = c[(int)LowToNative.Map(0)], Uint32_1 = c[(int)LowToNative.Map(1)],
            Uint32_2 = c[(int)LowToNative.Map(2)], Uint32_3 = c[(int)LowToNative.Map(3)] };
    }
}
