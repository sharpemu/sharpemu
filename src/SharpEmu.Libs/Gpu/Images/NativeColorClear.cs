// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using Silk.NET.Vulkan;

namespace SharpEmu.Libs.Gpu.Images;

internal static class NativeColorClear
{
    internal static ulong CmaskSliceSize(uint width, uint height) => width == 0 || height == 0 ? 0 :
        ((width + 1023UL) / 1024) * ((height + 511UL) / 512) * 4096;

    internal static ulong SliceSize(uint width, uint height, uint bytesPerPixel)
    {
        var block = bytesPerPixel switch
        {
            1 => (Width: 1024u, Height: 1024u),
            2 => (Width: 1024u, Height: 512u),
            4 => (Width: 512u, Height: 512u),
            8 => (Width: 512u, Height: 256u),
            16 => (Width: 256u, Height: 256u),
            _ => (Width: 0u, Height: 0u),
        };
        if (width == 0 || height == 0 || block.Width == 0) return 0;
        return ((width + (ulong)block.Width - 1) / block.Width) *
            ((height + (ulong)block.Height - 1) / block.Height) * 4096;
    }

    // A DCC key of 0x10 marks a 256-byte block that reads as the element stored at its start.
    internal const byte DccBlockFirstElementCode = 0x10;

    internal static bool IsBlockFirstElement(byte code, bool cmask) => !cmask && code == DccBlockFirstElementCode;

    // Why the block-expanding fill cannot prove the surface right; null when it can.
    internal static string? BlockFirstElementRefusal(in ImageRequest request)
    {
        var description = request.Description;
        if (description.IsDepth || description.IsVolume) return "the image is a depth or volume image";
        if (description.Samples != 1) return "the image is multisampled";
        if (description.FirstLevel != 0 || description.Resources.Levels != 1 || request.View.BaseLevel != 0)
            return "the image has more than one mip level";
        if (!description.IsTiled) return "the image is linear";
        if (description.BytesPerBlock is not (1 or 2 or 4 or 8 or 16)) return "the element size is unsupported";
        if ((description.Data.Address & (GpuTiler.ExpandBlockBytes - 1)) != 0) return "the surface is not 256-byte aligned";
        return null;
    }

    internal static bool TryDecode(byte code, Format format, bool alphaOnLeastSignificantBits, out ClearColorValue color)
    {
        color = default;
        if (code is not (0x00 or 0x40 or 0x80 or 0xc0)) return false;
        var rgb = (code & 0x80) != 0 ? 1f : 0f;
        var alpha = (code & 0x40) != 0 ? 1f : 0f;
        var first = alphaOnLeastSignificantBits ? alpha : rgb;
        var last = alphaOnLeastSignificantBits ? rgb : alpha;
        ClearColorValue? decoded = format switch
        {
            Format.R8Unorm or Format.R16Unorm or Format.R16Sfloat or Format.R32Sfloat or
                Format.R8Uint or Format.R8Sint or Format.R16Uint or Format.R16Sint or Format.R32Uint or Format.R32Sint =>
                new ClearColorValue(last, rgb, rgb, last),
            Format.R8G8Unorm or Format.R16G16Unorm or Format.R16G16Sfloat or Format.R32G32Sfloat or
                Format.R8G8Uint or Format.R8G8Sint or Format.R16G16Uint or Format.R16G16Sint or Format.R32G32Uint or Format.R32G32Sint =>
                new ClearColorValue(first, last, rgb, last),
            Format.B8G8R8A8Unorm or Format.B8G8R8A8Srgb or Format.A2R10G10B10UnormPack32 or
                Format.A1R5G5B5UnormPack16 or Format.R5G6B5UnormPack16 =>
                new ClearColorValue(rgb, rgb, first, last),
            Format.R4G4B4A4UnormPack16 or Format.R5G5B5A1UnormPack16 => new ClearColorValue(last, rgb, rgb, first),
            Format.R8G8B8A8Unorm or Format.R8G8B8A8Srgb or Format.A2B10G10R10UnormPack32 or
                Format.R16G16B16A16Unorm or Format.R16G16B16A16Sfloat or Format.R32G32B32A32Sfloat or
                Format.B10G11R11UfloatPack32 or Format.E5B9G9R9UfloatPack32 or
                Format.R8G8B8A8Uint or Format.R8G8B8A8Sint or Format.R16G16B16A16Uint or Format.R16G16B16A16Sint or
                Format.R32G32B32A32Uint or Format.R32G32B32A32Sint => new ClearColorValue(first, rgb, rgb, last),
            _ => null,
        };
        color = decoded.GetValueOrDefault();
        if (LargestInteger(format) is var largest and not 0)
        {
            color = new ClearColorValue
            {
                Uint32_0 = color.Float32_0 != 0 ? largest : 0, Uint32_1 = color.Float32_1 != 0 ? largest : 0,
                Uint32_2 = color.Float32_2 != 0 ? largest : 0, Uint32_3 = color.Float32_3 != 0 ? largest : 0,
            };
        }

        return decoded.HasValue;
    }

    internal static bool IsInteger(Format format) => LargestInteger(format) != 0;

    // What the 1 of a clear code stands for in an integer channel; 0 for the other formats.
    private static uint LargestInteger(Format format) => format switch
    {
        Format.R8Uint or Format.R8G8Uint or Format.R8G8B8A8Uint => byte.MaxValue,
        Format.R8Sint or Format.R8G8Sint or Format.R8G8B8A8Sint => (uint)sbyte.MaxValue,
        Format.R16Uint or Format.R16G16Uint or Format.R16G16B16A16Uint => ushort.MaxValue,
        Format.R16Sint or Format.R16G16Sint or Format.R16G16B16A16Sint => (uint)short.MaxValue,
        Format.R32Uint or Format.R32G32Uint or Format.R32G32B32A32Uint => uint.MaxValue,
        Format.R32Sint or Format.R32G32Sint or Format.R32G32B32A32Sint => int.MaxValue,
        _ => 0,
    };

    internal static bool IsUniform(ReadOnlySpan<byte> bytes, byte code) => !bytes.IsEmpty && bytes.IndexOfAnyExcept(code) < 0;
}
