// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System;
using System.Collections.Generic;

namespace SharpEmu.ShaderCompiler.Resources;

// SHARPEMU_RUNTIME_IMAGE_SWIZZLE (on by default; =0 off): the destination select of a storage image (T# word 3, bits 0-11)
// is shader data instead of part of the module. Of a storage image with no conversion format, only a store reads the
// select: it puts each logical component in the physical channel the select names first (the other channels store zero,
// Gen5ShaderTranslator.GetImageStoreSourceIndex); its loads return the channels as stored. So the specialization keeps the
// identity select, the layout carries a store channel map per written image (BindingLayout.StorageImageSwizzlesDword), the
// descriptor path writes the maps from the bound T#s, and a store picks its channels by the map. Dispatches of one program
// over images whose selects differ share one module.
public static class RuntimeImageSwizzle
{
    public static bool Enabled { get; } = Environment.GetEnvironmentVariable("SHARPEMU_RUNTIME_IMAGE_SWIZZLE") != "0";

    // An image whose stores take their channel map from shader data: a storage image bound through its own T#, not an indirect
    // table's, with no conversion format. Heap and call-record images keep the identity select.
    public static bool Serves(ImageResource image) =>
        image.ResourceClass == ImageResourceClass.Storage && image.ConversionFormat == DescriptorConstants.InvalidFormat &&
        image.IndirectRoot == DescriptorConstants.NoIndex;

    // Bit 12 of an image's slot, above its channel map: the bound T# has a 16-bit float format (16, 16_16, 16_16_16_16
    // FLOAT). The console stores a finite float beyond the half range as the largest half of its sign (65504); a host
    // conversion makes it infinity, which bloom and exposure passes then spread over the frame. A float store reads the
    // bit and saturates such values first.
    public const uint HalfFloatStoreBit = 1u << 12;

    public static bool IsHalfFloatFormat(uint format) => format is 13 or 29 or 71;

    // The store channel map of a destination select: per physical channel (3 bits, X first) the logical component whose selector
    // names it first (0-3), or 4 when none does and the channel stores zero. Each code is kept xor its channel, so the identity
    // select's map, and an unwritten slot, is zero.
    public static uint StoreChannelMap(uint destinationSelect)
    {
        var map = 0u;
        for (var channel = 0u; channel < 4; channel++)
        {
            var source = 4u;
            for (var component = 0u; component < 4; component++)
            {
                if (((destinationSelect >> (int)(component * 3)) & 7u) == 4u + channel)
                {
                    source = component;
                    break;
                }
            }

            map |= (source ^ channel) << (int)(channel * 3);
        }

        return map;
    }

    // The slot of an image's store channel map: its rank among the written images whose select is shader data, or -1
    // for any other image.
    public static int Slot(IReadOnlyList<ImageResource> images, int index)
    {
        if ((uint)index >= (uint)images.Count || !TakesMap(images[index]))
        {
            return -1;
        }

        var slot = 0;
        for (var other = 0; other < index; other++)
        {
            slot += TakesMap(images[other]) ? 1 : 0;
        }

        return slot;
    }

    public static uint SlotCount(IReadOnlyList<ImageResource> images)
    {
        var count = 0u;
        foreach (var image in images)
        {
            count += TakesMap(image) ? 1u : 0u;
        }

        return count;
    }

    // Each written image's map in its slot, two to a dword: from its materialized T#, the identity for a null or absent
    // descriptor (the select the module would have kept for it).
    public static void WriteStoreMaps(uint[] shaderData, BindingLayout layout, IReadOnlyList<ImageResource> images,
        IReadOnlyList<uint[]> descriptors)
    {
        if (layout.StorageImageSwizzleCount == 0)
        {
            return;
        }

        var first = (int)layout.StorageImageSwizzlesDword;
        Array.Clear(shaderData, first, (int)(layout.StorageImageSwizzleCount + 1) / 2);
        var slot = 0u;
        for (var index = 0; index < images.Count; index++)
        {
            if (!TakesMap(images[index]))
            {
                continue;
            }

            if (slot < layout.StorageImageSwizzleCount)
            {
                var descriptor = index < descriptors.Count ? descriptors[index] : null;
                var map = StoredChannels(StoreChannelMap(DestinationSelect(descriptor)), descriptor) | (StoresHalfFloats(descriptor) ? HalfFloatStoreBit : 0);
                shaderData[first + (int)(slot / 2)] |= map << (int)(slot % 2 * 16);
            }

            slot++;
        }

        if (slot != layout.StorageImageSwizzleCount)
        {
            throw new InvalidOperationException(
                $"The store channel maps do not match the layout: images={slot} layout={layout.StorageImageSwizzleCount}.");
        }
    }

    // A channel the image's format does not have keeps the identity code: whatever a store puts there is dropped, and the map
    // of an image that stores its own channels in order is then zero, which a store takes as it is.
    private static uint StoredChannels(uint map, uint[]? words)
    {
        var channels = words is { Length: >= 8 } && Gfx10UnifiedFormat.TryDecode(GuestImageFormat.FormatOf(words), out var format, out _)
            ? Gfx10UnifiedFormat.ComponentCount(format)
            : 0u;
        return channels == 0 ? map : map & ((1u << (int)(channels * 3)) - 1);
    }

    private static bool TakesMap(ImageResource image) => image.Written && Serves(image);

    private static bool StoresHalfFloats(uint[]? words) =>
        words is { Length: >= 8 } && (words[0] != 0 || (words[1] & 0xFF) != 0) && IsHalfFloatFormat(GuestImageFormat.FormatOf(words));

    private static uint DestinationSelect(uint[]? words) =>
        words is { Length: >= 8 } && (words[0] != 0 || (words[1] & 0xFF) != 0)
            ? words[3] & 0xFFF
            : DescriptorConstants.IdentityImageSwizzle;

    // A recorded specialization (a prewarm record written with the selects baked in) with the select of every image
    // whose select is shader data set to the identity, as the materializer keeps it; the same instance when nothing
    // changes.
    public static ResourceSpecialization Canonical(ShaderResourcePlan plan, ResourceSpecialization specialization)
    {
        if (!plan.Info.UsesRuntimeImageSwizzles)
        {
            return specialization;
        }

        ResourceSpecialization? canonical = null;
        var count = Math.Min(plan.Info.Images.Count, specialization.Images.Count);
        for (var index = 0; index < count; index++)
        {
            var image = specialization.Images[index];
            if (plan.Info.Images[index].ResourceClass != ImageResourceClass.Storage ||
                image.ConversionFormat != DescriptorConstants.InvalidFormat || image.IndirectRoot != DescriptorConstants.NoIndex ||
                image.ShaderSwizzle == DescriptorConstants.IdentityImageSwizzle)
            {
                continue;
            }

            canonical ??= specialization.Clone();
            canonical.Images[index] = image with { ShaderSwizzle = DescriptorConstants.IdentityImageSwizzle };
        }

        return canonical ?? specialization;
    }
}
