// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.InteropServices;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Vulkan;
using Silk.NET.Vulkan;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.Images;

public sealed unsafe class FillClearDeviceTests(HeadlessVulkanFixture fixture) : IClassFixture<HeadlessVulkanFixture>
{
    private const uint Layers = 2048;
    private const uint LayerBytes = 16;
    private const uint Rounds = 8;

    public static TheoryData<Format> Formats =>
    [
        Format.R8Unorm, Format.R8Uint, Format.R8Sint, Format.R8G8Unorm, Format.R8G8Uint, Format.R8G8Sint,
        Format.R8G8B8A8Unorm, Format.R8G8B8A8Uint, Format.R8G8B8A8Sint, Format.R16Sfloat, Format.R16Unorm, Format.R16Uint, Format.R16Sint,
        Format.R16G16Sfloat, Format.R16G16Unorm, Format.R16G16Uint, Format.R16G16Sint,
        Format.R16G16B16A16Sfloat, Format.R16G16B16A16Unorm, Format.R16G16B16A16Uint, Format.R16G16B16A16Sint,
        Format.R5G6B5UnormPack16, Format.A1R5G5B5UnormPack16, Format.A2B10G10R10UnormPack32, Format.A2B10G10R10UintPack32, Format.B10G11R11UfloatPack32,
        Format.R32Uint, Format.R32Sfloat, Format.R32G32Uint, Format.R32G32Sint, Format.R32G32Sfloat,
        Format.R32G32B32A32Uint, Format.R32G32B32A32Sint, Format.R32G32B32A32Sfloat,
    ];

    private static uint Word(Format format, uint texelBytes, uint index)
    {
        var mixed = unchecked(index * 0x9E3779B1u);
        return format switch
        {
            Format.B10G11R11UfloatPack32 => (index & 0x7FF) | (((index * 5) & 0x7FF) << 11) | (index << 22),
            _ when texelBytes == 1 => (index & 0xFF) * 0x01010101u,
            _ when texelBytes == 2 => (mixed >> 16) * 0x00010001u,
            Format.R16G16Sfloat or Format.R16G16Unorm or Format.R16G16B16A16Sfloat or Format.R16G16B16A16Unorm => ((index * 2) & 0xFFFF) | ((index * 2 + 1) << 16),
            _ => mixed,
        };
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public void AnImageClearedToTheTexelOfAFill_HoldsTheWordsOfTheFill(Format format)
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var harness = new ImageTestHarness(fixture.Vulkan);
        var texelBytes = ViewFormatRules.BlockBytes(format);
        var fillWords = Math.Max(texelBytes / sizeof(uint), 1);
        var description = ImageCacheTestSupport.LinearRequest(ArrayBackedSpace.Base, Layers * LayerBytes, format, GuestPixelFormat.Bits8_8_8_8UNorm,
            GuestImageType.Color2D, new Extent3D(LayerBytes / texelBytes, 1, 1), Layers, texelBytes, 1).Description;
        var copies = ImageTestHarness.WholeImageCopies(description, 0);
        var image = harness.CreateImage(description);
        var cleared = 0;
        for (var round = 0u; round < Rounds; round++)
        {
            var fills = new uint[]?[Layers];
            harness.Run(() =>
            {
                var command = new CommandBuffer(harness.Scheduler.Current.Handle);
                image.Transition(AccessFlags.TransferWriteBit, null, command);
                for (var layer = 0u; layer < Layers; layer++)
                {
                    var fill = new uint[fillWords];
                    for (var word = 0u; word < fillWords; word++)
                    {
                        fill[word] = Word(format, texelBytes, (round * Layers + layer) * fillWords + word);
                    }

                    if (!PackedClearValue.TryDecodeFill(format, fill, out var clear))
                    {
                        continue;
                    }

                    fills[layer] = fill;
                    var range = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, layer, 1);
                    harness.Vk.CmdClearColorImage(command, image.Backing.Handle, ImageLayout.General, &clear, 1, &range);
                }
            });
            var words = MemoryMarshal.Cast<byte, uint>(harness.ReadImage(image, copies, Layers * LayerBytes)).ToArray();
            for (var layer = 0; layer < Layers; layer++)
            {
                if (fills[layer] is not { } fill)
                {
                    continue;
                }

                cleared++;
                for (var word = 0; word < LayerBytes / sizeof(uint); word++)
                {
                    var actual = words[layer * (int)(LayerBytes / sizeof(uint)) + word];
                    Assert.True(actual == fill[word % fill.Length], $"{format}: a fill of {fill[word % fill.Length]:X8} became {actual:X8}");
                }
            }
        }

        Assert.True(cleared > Layers * Rounds / 2, $"{format}: only {cleared} fills are clears");
        harness.AssertNoValidationMessages();
    }
}
