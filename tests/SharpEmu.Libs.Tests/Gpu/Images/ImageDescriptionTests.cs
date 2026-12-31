// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using Silk.NET.Vulkan;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.Images;

[Collection(SchedulingStateCollection.Name)]
public sealed class ImageDescriptionTests
{
    private const ulong Base = 0x10000;

    private static ImageDescription Color(ulong address, ulong size, uint width, uint height, uint levels = 1, uint layers = 1)
    {
        var description = ImageDescription.Create();
        description.Data = new GuestSpan(address, size);
        description.PixelFormat = Format.R8G8B8A8Unorm;
        description.GuestFormat = GuestPixelFormat.Bits8_8_8_8UNorm;
        description.Extent = new Extent3D(width, height, 1);
        description.Resources = new SubresourceCount(levels, layers);
        description.Pitch = width;
        description.BytesPerBlock = 4;
        description.MipLayout[0] = new MipLevelLayout { Size = size, Pitch = width, Height = height };
        return description;
    }

    private static ImageDescription MipContainer()
    {
        var container = Color(Base, 21504, 64, 64, levels: 3);
        container.MipLayout[0] = new MipLevelLayout { Offset = 0, Size = 16384, Pitch = 64, Height = 64 };
        container.MipLayout[1] = new MipLevelLayout { Offset = 16384, Size = 4096, Pitch = 32, Height = 32 };
        container.MipLayout[2] = new MipLevelLayout { Offset = 20480, Size = 1024, Pitch = 16, Height = 16 };
        return container;
    }

    [Fact]
    public void MetadataEquality_ChecksAllFieldsAndClearWordBits()
    {
        var original = new MetadataDescription { PackedColorClear = new ClearColorValue { Uint32_0 = 0x7FC0_0001 } };
        Assert.True(original.SameAs(original));
        MetadataDescription[] changed =
        [
            original with { Range = new GuestSpan(4096, 256) }, original with { Kind = MetadataKind.Dcc },
            original with { Control = 1 }, original with { DccClearWord = 1 }, original with { Compression = DisplayCompression.Dcc256_256_0 },
            original with { StencilCompressed = true }, original with { DccClearRegisterValid = true }, original with { DccAlphaMsb = true },
            original with { NativeColorClear = true }, original with { ColorAlphaOnLeastSignificantBits = true },
            original with { ColorMetadataBaseLayer = 1 }, original with { PackedColorClearSupported = true },
            original with { PackedColorClear = original.PackedColorClear with { Uint32_0 = 0x7FC0_0002 } },
            original with { PackedColorClear = original.PackedColorClear with { Uint32_1 = 0x8000_0000 } },
            original with { PackedColorClear = original.PackedColorClear with { Uint32_2 = 1 } },
            original with { PackedColorClear = original.PackedColorClear with { Uint32_3 = 1 } },
        ];
        foreach (var other in changed)
        {
            Assert.False(original.Equals(other));
            Assert.False(original.SameAs(other));
        }
    }

    // An image of resident levels holds only the span of those levels, not the chain before them.
    [Fact]
    public void HeldGuestRange_IsTheSpanOfTheResidentLevels()
    {
        var whole = MipContainer();
        Assert.Equal(whole.Data, whole.HeldGuestRange);

        var resident = MipContainer();
        resident.FirstLevel = 1;
        resident.Resources = new SubresourceCount(2, 1);
        Assert.Equal(new GuestSpan(Base + 16384, 5120), resident.HeldGuestRange);
        Assert.Equal(5120UL, resident.HeldGuestSize);
    }

    [Fact]
    public void FindMatchingMipLevel_FindsTheLevelByAddressAndExtent()
    {
        var container = MipContainer();
        Assert.Equal(1, Color(Base + 16384, 4096, 32, 32).FindMatchingMipLevel(container));
        Assert.Equal(2, Color(Base + 20480, 1024, 16, 16).FindMatchingMipLevel(container));
        Assert.Equal(-1, Color(Base, 16384, 32, 32).FindMatchingMipLevel(container));
        Assert.Equal(-1, Color(Base + 16384, 4096, 32, 32, levels: 2).FindMatchingMipLevel(container));
        Assert.Equal(-1, Color(Base + 16384 + 4, 4096, 32, 32).FindMatchingMipLevel(container));

        var sampled = Color(Base + 16384, 4096, 32, 32);
        sampled.Samples = 2;
        Assert.Equal(-1, sampled.FindMatchingMipLevel(container));
        var tiled = Color(Base + 16384, 4096, 32, 32);
        tiled.TileMode = GuestTileMode.Standard64KB;
        Assert.Equal(-1, tiled.FindMatchingMipLevel(container));
    }

    [Fact]
    public void FindMatchingMipLevel_AcceptsArraySlicesAndVolumeSlices()
    {
        var layered = Color(Base, 32768, 64, 64, layers: 2);
        layered.MipLayout[0] = new MipLevelLayout { Offset = 0, Size = 32768, Pitch = 64, Height = 64 };
        Assert.Equal(0, Color(Base + 16384, 16384, 64, 64).FindMatchingMipLevel(layered));
        Assert.Equal(1, Color(Base + 16384, 16384, 64, 64).FindMatchingArraySlice(layered, 0));
        Assert.Equal(0, Color(Base, 16384, 64, 64).FindMatchingArraySlice(layered, 0));
        Assert.Equal(-1, Color(Base + 16384, 16384, 64, 64).FindMatchingArraySlice(layered, 1));
        Assert.Equal(-1, Color(Base + 16384, 12000, 64, 64).FindMatchingArraySlice(layered, 0));
        Assert.Equal(-1, Color(Base - 16384, 16384, 64, 64).FindMatchingArraySlice(layered, 0));

        var volume = Color(Base, 32768, 32, 32);
        volume.Type = GuestImageType.Color3D;
        volume.Extent = new Extent3D(32, 32, 8);
        volume.MipLayout[0] = new MipLevelLayout { Offset = 0, Size = 32768, Pitch = 32, Height = 32 };
        Assert.Equal(-1, Color(Base, 32768, 32, 32, layers: 8).FindMatchingMipLevel(volume));
        Assert.Equal(-1, Color(Base, 32768, 32, 32, layers: 4).FindMatchingMipLevel(volume));
    }

    private static ImageDescription Tiled4KB(ulong address, GuestPixelFormat guestFormat, Format format, uint width, uint levels, uint layers)
    {
        var description = Color(address, 0, width, width, levels, layers);
        description.GuestFormat = guestFormat;
        description.PixelFormat = format;
        description.BytesPerBlock = 16;
        description.TileMode = GuestTileMode.Standard4KB;
        ImageRequestBuilders.PopulateTextureMipLayout(ref description);
        Assert.True(TileGeometry.TryGetTextureSize(guestFormat, width, width, levels, GuestTileMode.Standard4KB, out var slice, null, null));
        description.Data = new GuestSpan(address, (ulong)slice.Size * layers);
        return description;
    }

    // A 256x256 BC6H probe array with 6 levels in 4 KiB blocks: levels 3-5 (8x8, 4x4, 2x2 blocks) share each layer's tail
    // block, at elements (8,0), (4,8) and (0,12) of its 16x16 16-byte elements, bytes 0x800, 0x600 and 0x500 of it. The game's
    // BC6H encoder writes a tail level through a one-level R32G32B32A32 image whose element (0,0) is that location.
    [Theory]
    [InlineData(3, 8u, 0x800u)]
    [InlineData(4, 4u, 0x600u)]
    [InlineData(5, 2u, 0x500u)]
    public void FindMatchingArraySlice_AnUncompressedViewOfAMipTailLevelStartsAtItsTailLocation(int level, uint blocks, uint tailOffset)
    {
        var array = Tiled4KB(Base, GuestPixelFormat.Bc6UFloat, Format.BC6HUfloatBlock, 256, levels: 6, layers: 4);
        var sliceStride = array.Data.Size / 4;
        Assert.Equal(0x16000ul, sliceStride);

        var view = Tiled4KB(Base + 2 * sliceStride + tailOffset, GuestPixelFormat.Bits32_32_32_32UInt, Format.R32G32B32A32Uint, blocks, 1, 1);
        Assert.Equal(level, view.FindMatchingMipLevel(array));
        Assert.Equal(2, view.FindMatchingArraySlice(array, level));

        // The tail block's first byte is another level's location (or none): an image there is not this level.
        var atTailStart = Tiled4KB(Base + 2 * sliceStride, GuestPixelFormat.Bits32_32_32_32UInt, Format.R32G32B32A32Uint, blocks, 1, 1);
        Assert.Equal(-1, atTailStart.FindMatchingArraySlice(array, level));
    }

    private static ImageDescription TiledRgba8(ulong address, GuestTileMode tileMode, uint width, uint levels, uint layers)
    {
        var description = Color(address, 0, width, width, levels, layers);
        description.TileMode = tileMode;
        ImageRequestBuilders.PopulateTextureMipLayout(ref description);
        Assert.True(TileGeometry.TryGetTextureSize(GuestPixelFormat.Bits8_8_8_8UNorm, width, width, levels, tileMode, out var slice, null, null));
        description.Data = new GuestSpan(address, (ulong)slice.Size * layers);
        return description;
    }

    // An image of one tail level alone (its element (i,j) at swizzle(i,j) from its start) is that level of the chain (element
    // (i,j) at swizzle(tx+i,ty+j) in the tail block) only where the two agree for every element of the level. Tile modes that
    // fold x and y into shared address bits break that for some levels; there the image is its own, not the level. The last
    // layer counts too: an image of a tail level ends a whole block after its start, past the layer's tail block.
    [Theory]
    [InlineData(GuestTileMode.Standard4KB, 256u, 9u)]
    [InlineData(GuestTileMode.Standard64KB, 512u, 10u)]
    [InlineData(GuestTileMode.RenderTarget, 512u, 10u)]
    [InlineData(GuestTileMode.Prt, 512u, 10u)]
    [InlineData(GuestTileMode.Standard4KB, 16u, 5u)]
    [InlineData(GuestTileMode.Standard64KB, 64u, 7u)]
    public void FindMatchingArraySlice_AnImageOfAMipTailLevelIsThatLevelWhereItsElementsLieWhereTheLevelsDo(GuestTileMode tileMode, uint width, uint levels)
    {
        const uint layers = 3;
        var chain = TiledRgba8(Base, tileMode, width, levels, layers);
        var sliceStride = chain.Data.Size / layers;
        Assert.True(TileGeometry.TryGetTiledTextureLayout(
            new TiledSurfaceDescription(GuestPixelFormat.Bits8_8_8_8UNorm, tileMode, TileSurfaceDimension.Flat2D, width, width, 1, levels), out var surface));
        Assert.True(surface.FirstTailLevel < levels);
        var block = surface.Texture.Block;

        var matched = 0;
        for (var level = (int)surface.FirstTailLevel; level < levels; level++)
        {
            var mip = surface.Mips[level];
            Assert.True(TileGeometry.TryGetBlockOffset(block, mip.TailX, mip.TailY, 0, out var location));
            var same = true;
            for (uint y = 0; y < mip.Height && same; y++)
            {
                for (uint x = 0; x < mip.Width && same; x++)
                {
                    Assert.True(TileGeometry.TryGetBlockOffset(block, mip.TailX + x, mip.TailY + y, 0, out var inChain));
                    Assert.True(TileGeometry.TryGetBlockOffset(block, x, y, 0, out var inImage));
                    same = inChain == location + inImage;
                }
            }

            for (var layer = 1; layer < layers; layer++)
            {
                var image = TiledRgba8(Base + (ulong)layer * sliceStride + location, tileMode, Math.Max(width >> level, 1), 1, 1);
                Assert.Equal(same ? layer : -1, image.FindMatchingArraySlice(chain, level));
            }

            matched += same ? 1 : 0;
        }

        if (tileMode is GuestTileMode.Standard4KB or GuestTileMode.Standard64KB)
        {
            Assert.Equal((int)(levels - surface.FirstTailLevel), matched);
        }
        else
        {
            Assert.True(matched < levels - surface.FirstTailLevel);
        }
    }

    [Fact]
    public void FindMatchingArraySlice_UsesTheFullMipChainStrideForEachArrayLayer()
    {
        const ulong sliceStride = 21504;
        var container = Color(Base, 2 * sliceStride, 64, 64, levels: 3, layers: 2);
        container.MipLayout[0] = new MipLevelLayout { Offset = 0, Size = 2 * 16384, Pitch = 64, Height = 64 };
        container.MipLayout[1] = new MipLevelLayout { Offset = 16384, Size = 2 * 4096, Pitch = 32, Height = 32 };
        container.MipLayout[2] = new MipLevelLayout { Offset = 20480, Size = 2 * 1024, Pitch = 16, Height = 16 };

        var secondLayerMip = Color(Base + sliceStride + 16384, 4096, 32, 32);
        Assert.Equal(1, secondLayerMip.FindMatchingMipLevel(container));
        Assert.Equal(1, secondLayerMip.FindMatchingArraySlice(container, 1));
    }

    [Fact]
    public void DepthRules_AreFoundWithoutAllocating()
    {
        var matches = 0;
        void Find(int count)
        {
            for (var index = 0; index < count; index++)
            {
                matches += DepthFormatRule.Find(GuestDepthFormat.Z32Float)?.DepthAttachmentFormat == Format.D32Sfloat ? 1 : 0;
                matches += DepthFormatRule.FindByGuestFormat(GuestPixelFormat.Bits16UNorm)?.DepthFormat == GuestDepthFormat.Z16 ? 1 : 0;
            }
        }

        Assert.Equal(0, AllocationMeasurement.SteadyState(() => Find(4), () => Find(256)));
        Assert.True(matches >= 2 * (4 + 256));
    }

    [Fact]
    public void DepthRules_ResolveAttachmentAndTransferFormats()
    {
        Assert.Equal(Format.D16Unorm, DepthFormatRule.Find(GuestDepthFormat.Z16)!.AttachmentFormat(false));
        Assert.Equal(Format.D16UnormS8Uint, DepthFormatRule.Find(GuestDepthFormat.Z16)!.AttachmentFormat(true));
        Assert.Equal(Format.D32SfloatS8Uint, DepthFormatRule.AttachmentFormat(GuestDepthFormat.Z32Float, GuestStencilFormat.Stencil8UInt));
        Assert.Equal(Format.Undefined, DepthFormatRule.AttachmentFormat(GuestDepthFormat.Z16, (GuestStencilFormat)5));
        Assert.Equal(Format.Undefined, DepthFormatRule.AttachmentFormat(GuestDepthFormat.Invalid, GuestStencilFormat.Invalid));
        Assert.True(DepthFormatRule.Find(GuestDepthFormat.Z16)!.IsStencilAttachmentFormat(Format.D24UnormS8Uint));
        Assert.False(DepthFormatRule.Find(GuestDepthFormat.Z32Float)!.IsStencilAttachmentFormat(Format.D24UnormS8Uint));
        Assert.Equal(GuestPixelFormat.Bits32Float, DepthFormatRule.FindByGuestFormat(GuestPixelFormat.Bits32Float)!.GuestFormat);
        Assert.Equal(Format.X8D24UnormPack32, DepthFormatRule.AspectTransferFormat(Format.D24UnormS8Uint));
        Assert.Equal(Format.Undefined, DepthFormatRule.AspectTransferFormat(Format.R32Sfloat));
        Assert.Equal(2u, DepthFormatRule.AspectTransferBytes(Format.D16UnormS8Uint));
        Assert.Equal(4u, DepthFormatRule.AspectTransferBytes(Format.D32Sfloat));
        Assert.Equal(0u, DepthFormatRule.AspectTransferBytes(Format.R8Unorm));
        Assert.Equal(0xffffffu, DepthFormatRule.EncodeD16AsD24(0xffff));
        Assert.Equal(0u, DepthFormatRule.EncodeD16AsD24(0));
        Assert.Equal(0x3f800000u, DepthFormatRule.EncodeD16AsD32(0xffff));
        Assert.Equal(0u, DepthFormatRule.EncodeD16AsD32(0));
    }

    [Fact]
    public void DisplayFormats_DecodeSupportedPixelFormats()
    {
        Assert.True(DisplayFormatRule.TryDecode(0x8000000022000000, out var rgba));
        Assert.Equal((Format.R8G8B8A8Srgb, GuestPixelFormat.Bits8_8_8_8Srgb, 4u, false), (rgba.HostFormat, rgba.GuestFormat, rgba.BytesPerElement, rgba.Bgra16));
        Assert.True(DisplayFormatRule.TryDecode(0xc001000600000000, out var bgra16));
        Assert.True(bgra16.Bgra16);
        Assert.Equal(8u, bgra16.BytesPerElement);
        Assert.False(DisplayFormatRule.TryDecode(1, out _));

        var description = ImageDescription.Create();
        description.PixelFormat = Format.R16G16B16A16Sfloat;
        description.GuestFormat = GuestPixelFormat.Bits16_16_16_16Float;
        description.BytesPerBlock = 8;
        description.Bgra16 = true;
        Assert.True(DisplayFormatRule.Supports(description));
        description.Bgra16 = false;
        Assert.True(DisplayFormatRule.Supports(description));
        description.PixelFormat = Format.R8G8B8A8Unorm;
        Assert.False(DisplayFormatRule.Supports(description));
        Assert.True(ImageDescription.IsSupportedDisplayRenderTargetTileMode(GuestTileMode.RenderTarget));
        Assert.False(ImageDescription.IsSupportedDisplayRenderTargetTileMode(GuestTileMode.Linear));
    }

    [Fact]
    public void DisplayCompression_ClassifiesTheControlWord()
    {
        Assert.Equal(DisplayCompression.Uncompressed, ImageDescription.ClassifyDisplayCompression(false, 0, 0, 0));
        Assert.Equal(DisplayCompression.Unsupported, ImageDescription.ClassifyDisplayCompression(false, 0x100, 0, 0));
        Assert.Equal(DisplayCompression.Unsupported, ImageDescription.ClassifyDisplayCompression(true, 0, 0x48, 0));
        Assert.Equal(DisplayCompression.Dcc256_256_0, ImageDescription.ClassifyDisplayCompression(true, 0x20000, 0x48, 0));
        Assert.Equal(DisplayCompression.Dcc256_64_64, ImageDescription.ClassifyDisplayCompression(true, 0x20000, 0x208, 0));
        Assert.Equal(DisplayCompression.Unsupported, ImageDescription.ClassifyDisplayCompression(true, 0x20001, 0x48, 0));
        Assert.Equal(DisplayCompression.Unsupported, ImageDescription.ClassifyDisplayCompression(true, 0x20000, 0x49, 0));
        Assert.Equal(DisplayCompression.Unsupported, ImageDescription.ClassifyDisplayCompression(true, 0x20000, 0x48, 1));
        Assert.True(ImageDescription.CanUseDisplayNativeWithoutUpload(DisplayCompression.Dcc256_256_0, renderTarget: false, gpuModified: true, guestModified: false));
        Assert.True(ImageDescription.CanUseDisplayNativeWithoutUpload(DisplayCompression.Dcc256_64_64, renderTarget: true, gpuModified: false, guestModified: false));
        Assert.False(ImageDescription.CanUseDisplayNativeWithoutUpload(DisplayCompression.Dcc256_256_0, renderTarget: false, gpuModified: false, guestModified: false));
        Assert.False(ImageDescription.CanUseDisplayNativeWithoutUpload(DisplayCompression.Dcc256_256_0, renderTarget: true, gpuModified: true, guestModified: true));
        Assert.False(ImageDescription.CanUseDisplayNativeWithoutUpload(DisplayCompression.Uncompressed, renderTarget: true, gpuModified: true, guestModified: false));
        Assert.False(ImageDescription.CanUseDisplayNativeWithoutUpload(DisplayCompression.Unsupported, renderTarget: true, gpuModified: true, guestModified: false));
    }

    [Theory]
    [InlineData(true, 0.0f, 1.0f)]
    [InlineData(false, 1.0f, 0.0f)]
    public void DccFixedClear_RespectsTheAlphaPosition(bool alphaMsb, float red, float alpha)
    {
        var metadata = new MetadataDescription { DccAlphaMsb = alphaMsb };
        Assert.True(PackedClearValue.TryDecodeDccColor(
            Format.A2B10G10R10UnormPack32, 0x40404040, metadata, false, out var clear));
        Assert.Equal((red, 0.0f, 0.0f, alpha), (clear.Float32_0, clear.Float32_1, clear.Float32_2, clear.Float32_3));
        Assert.False(PackedClearValue.TryDecodeDccColor(
            Format.A2B10G10R10UnormPack32, 0x40400040, metadata, false, out _));
        Assert.False(PackedClearValue.TryDecodeDccColor(
            Format.A2B10G10R10UnormPack32, 0xffffffff, metadata, false, out _));
    }

    [Fact]
    public void PackedClears_DecodePerFormat()
    {
        Assert.True(PackedClearValue.TryDecodeColor(Format.R8G8B8A8Unorm, 0xff804000, out var rgba));
        Assert.Equal((0.0f, 64 / 255.0f, 128 / 255.0f, 1.0f), (rgba.Float32_0, rgba.Float32_1, rgba.Float32_2, rgba.Float32_3));
        Assert.True(PackedClearValue.TryDecodeColor(Format.B8G8R8A8Unorm, 0xff804000, out var bgra));
        Assert.Equal((128 / 255.0f, 64 / 255.0f, 0.0f, 1.0f), (bgra.Float32_0, bgra.Float32_1, bgra.Float32_2, bgra.Float32_3));
        Assert.True(PackedClearValue.TryDecodeColor(Format.R8G8B8A8Srgb, 0x000000ff, out var srgb));
        Assert.Equal(1.0f, srgb.Float32_0);
        Assert.Equal(0.0f, srgb.Float32_3);
        Assert.True(PackedClearValue.TryDecodeColor(Format.R32Uint, 0xdeadbeef, out var raw));
        Assert.Equal(0xdeadbeefu, raw.Uint32_0);
        Assert.True(PackedClearValue.TryDecodeColor(Format.R32Sfloat, BitConverter.SingleToUInt32Bits(0.25f), out var single));
        Assert.Equal(0.25f, single.Float32_0);
        Assert.True(PackedClearValue.TryDecodeColor(Format.A2B10G10R10UnormPack32, 0xC00003ff, out var packed));
        Assert.Equal((1.0f, 0.0f, 0.0f, 1.0f), (packed.Float32_0, packed.Float32_1, packed.Float32_2, packed.Float32_3));
        Assert.False(PackedClearValue.TryDecodeColor(Format.R16G16B16A16Sfloat, 0, out _));

        Assert.True(PackedClearValue.TryDecodeStencil(0x05050505, out var stencil));
        Assert.Equal(5, stencil);
        Assert.False(PackedClearValue.TryDecodeStencil(0x00000005, out _));
        Assert.True(PackedClearValue.TryDecodeDepth(Format.D32Sfloat, BitConverter.SingleToUInt32Bits(0.5f), out var depth));
        Assert.Equal(0.5f, depth);
        Assert.False(PackedClearValue.TryDecodeDepth(Format.D16Unorm, 0, out _));
        Assert.False(PackedClearValue.TryDecodeDepth(Format.D32Sfloat, BitConverter.SingleToUInt32Bits(2.0f), out _));
        Assert.False(PackedClearValue.TryDecodeDepth(Format.D32SfloatS8Uint, BitConverter.SingleToUInt32Bits(float.NaN), out _));
    }

    [Fact]
    public void Overlaps_AreByteExactOrPageBased()
    {
        Assert.True(GuestRangeOverlap.Bytes(0x1000, 0x100, 0x10ff, 1));
        Assert.False(GuestRangeOverlap.Bytes(0x1000, 0x100, 0x1100, 1));
        Assert.True(GuestRangeOverlap.Pages(0x1000, 0x100, 0x1f00, 0x10));
        Assert.False(GuestRangeOverlap.Pages(0x1000, 0x100, 0x2000, 1));
        Assert.True(GuestRangeOverlap.Bytes(new GuestSpan(0x1000, 0x100), new GuestSpan(0x10ff, 1)));

        using var fatal = new FatalScope();
        Assert.Throws<SchedulerFatalException>(() => GuestRangeOverlap.Bytes(0x1000, 0, 0x1000, 1));
        Assert.Throws<SchedulerFatalException>(() => GuestRangeOverlap.Pages(ulong.MaxValue, 2, 0x1000, 1));
        Assert.All(fatal.Messages, message => Assert.Contains("overlap range is invalid", message));
    }

    // The clear registers hold one pixel in the target's own format: 8 and 16 bits at the bottom of the first word, 64 bits over
    // both words, and of a 128-bit pixel one value for red, green and blue and the alpha. The expected channels are raw bits.
    [Theory]
    [InlineData(Format.R8Unorm, 0xFFFFFF00_FFFFFF00UL, 0u, 0u, 0u, 0u)]
    [InlineData(Format.R8G8Sint, 0xFFFFFFFF_FFFF7F80UL, 0xFFFFFF80u, 0x7Fu, 0u, 0u)]
    [InlineData(Format.R8G8B8A8SNorm, 0x00000000_7F810080UL, 0xBF800000u, 0u, 0xBF800000u, 0x3F800000u)]
    [InlineData(Format.R16Sfloat, 0xFFFFFFFF_FFFF3800UL, 0x3F000000u, 0u, 0u, 0u)]
    [InlineData(Format.R16G16Uint, 0xFFFFFFFF_80017FFFUL, 0x7FFFu, 0x8001u, 0u, 0u)]
    [InlineData(Format.R16G16B16A16Sfloat, 0x40003800_BC003C00UL, 0x3F800000u, 0xBF800000u, 0x3F000000u, 0x40000000u)]
    [InlineData(Format.R16G16B16A16Unorm, 0xFFFF0000_0000FFFFUL, 0x3F800000u, 0u, 0u, 0x3F800000u)]
    [InlineData(Format.R5G6B5UnormPack16, 0xFFFFFFFF_FFFFF81FUL, 0x3F800000u, 0u, 0x3F800000u, 0x3F800000u)]
    [InlineData(Format.A1R5G5B5UnormPack16, 0xFFFFFFFF_FFFF03E0UL, 0u, 0x3F800000u, 0u, 0u)]
    [InlineData(Format.B10G11R11UfloatPack32, 0xFFFFFFFF_801E0380UL, 0x3F000000u, 0x3F800000u, 0x40000000u, 0x3F800000u)]
    [InlineData(Format.A2B10G10R10UintPack32, 0xFFFFFFFF_C0300801UL, 1u, 2u, 3u, 3u)]
    [InlineData(Format.R32G32Uint, 0x89ABCDEF_01234567UL, 0x01234567u, 0x89ABCDEFu, 0u, 0u)]
    [InlineData(Format.R32G32B32A32Sfloat, 0x3F800000_3F000000UL, 0x3F000000u, 0x3F000000u, 0x3F000000u, 0x3F800000u)]
    public void RegisterClears_DecodeThePixelOfTheTarget(Format format, ulong words, uint red, uint green, uint blue, uint alpha)
    {
        Assert.True(PackedClearValue.TryDecodeRegisterColor(format, words, out var clear));
        Assert.Equal((red, green, blue, alpha), (clear.Uint32_0, clear.Uint32_1, clear.Uint32_2, clear.Uint32_3));
    }

    // A fill repeats its word over texels of any size, so the bytes of one pixel of the registers say nothing about it.
    [Theory]
    [InlineData(Format.R8Unorm)]
    [InlineData(Format.R8G8Uint)]
    [InlineData(Format.R16Sfloat)]
    [InlineData(Format.R32G32Sfloat)]
    public void BufferFillsDoNotUseTheRegisterFormOfAClear(Format format) =>
        Assert.False(PackedClearValue.TryDecodeBufferColor(format, 0x3C003800, out _));

    [Theory]
    [InlineData(Format.R16G16Sfloat)]
    [InlineData(Format.R16G16B16A16Sfloat)]
    public void BufferFillDecodesRepeatedHalfWordsWithoutChangingDccClears(Format format)
    {
        Assert.True(PackedClearValue.TryDecodeBufferColor(format, 0x3c00bc00u, out var clear));
        Assert.Equal((-1f, 1f, -1f, 1f), (clear.Float32_0, clear.Float32_1, clear.Float32_2, clear.Float32_3));
        Assert.False(PackedClearValue.TryDecodeColor(format, 0x3c00bc00u, out _));
        Assert.False(PackedClearValue.TryDecodeBufferColor(format, 0x7e003c00u, out _));
        Assert.False(PackedClearValue.TryDecodeBufferColor(format, 0x3c007e00u, out _));
    }

    [Theory]
    [InlineData(Format.R32G32Uint)]
    [InlineData(Format.R32G32B32A32Uint)]
    public void BufferFillRepeatsTheEntireUintWordInEveryComponent(Format format)
    {
        Assert.True(PackedClearValue.TryDecodeBufferColor(format, 0xdeadbeefu, out var clear));
        Assert.Equal((0xdeadbeefu, 0xdeadbeefu, 0xdeadbeefu, 0xdeadbeefu),
            (clear.Uint32_0, clear.Uint32_1, clear.Uint32_2, clear.Uint32_3));
    }

    [Theory]
    [InlineData(Format.R16G16B16A16Sfloat, new[] { 0x3C003800u, 0xBC000000u }, 0x3F000000u, 0x3F800000u, 0u, 0xBF800000u)]
    [InlineData(Format.R16G16B16A16Unorm, new[] { 0xFFFF0000u, 0x0000FFFFu }, 0u, 0x3F800000u, 0x3F800000u, 0u)]
    [InlineData(Format.R16G16B16A16Uint, new[] { 0x00020001u, 0x00040003u }, 1u, 2u, 3u, 4u)]
    [InlineData(Format.R32G32B32A32Sfloat, new[] { 1u, 2u, 3u, 4u }, 1u, 2u, 3u, 4u)]
    [InlineData(Format.R32G32B32A32Sfloat, new[] { 1u, 2u }, 1u, 2u, 1u, 2u)]
    [InlineData(Format.R32G32Sfloat, new[] { 0x3F800000u }, 0x3F800000u, 0x3F800000u, 0u, 0u)]
    [InlineData(Format.B10G11R11UfloatPack32, new[] { 0x3C0u | (0x3C0u << 11) | (0x1E0u << 22) }, 0x3F800000u, 0x3F800000u, 0x3F800000u, 0x3F800000u)]
    [InlineData(Format.R8Unorm, new[] { 0xFFFFFFFFu }, 0x3F800000u, 0u, 0u, 0u)]
    [InlineData(Format.R8G8B8A8Unorm, new[] { 0xFF0000FFu }, 0x3F800000u, 0u, 0u, 0x3F800000u)]
    public void AFillOfWholeTexels_IsTheirClear(Format format, uint[] fill, uint red, uint green, uint blue, uint alpha)
    {
        Assert.True(PackedClearValue.TryDecodeFill(format, fill, out var clear));
        Assert.Equal((red, green, blue, alpha), (clear.Uint32_0, clear.Uint32_1, clear.Uint32_2, clear.Uint32_3));
    }

    [Theory]
    [InlineData(Format.R8G8B8A8Unorm, new[] { 1u, 2u })]
    [InlineData(Format.R32G32Uint, new[] { 1u, 2u, 3u, 4u })]
    [InlineData(Format.R16G16B16A16Sfloat, new[] { 1u, 2u, 3u })]
    [InlineData(Format.R8Unorm, new[] { 0x01020102u })]
    [InlineData(Format.R16Sfloat, new[] { 0x3C003800u })]
    [InlineData(Format.R16G16B16A16Sfloat, new[] { 0x3C003C00u, 0x7E003C00u })]
    [InlineData(Format.B10G11R11UfloatPack32, new[] { 0x7C1u })]
    [InlineData(Format.R16G16B16A16SNorm, new[] { 1u, 2u })]
    [InlineData(Format.BC1RgbaUnormBlock, new[] { 1u, 2u })]
    [InlineData(Format.R8G8B8A8Unorm, new uint[0])]
    public void AFillThatIsNotOneClearableTexel_IsLeftToTheBuffer(Format format, uint[] fill) =>
        Assert.False(PackedClearValue.TryDecodeFill(format, fill, out _));

    [Fact]
    public void BufferFillPreservesEveryRepresentableHalfWord()
    {
        for (var bits = 0; bits <= ushort.MaxValue; bits++)
        {
            var packed = (uint)bits | ((uint)bits << 16);
            var decoded = PackedClearValue.TryDecodeBufferColor(Format.R16G16B16A16Sfloat, packed, out var clear);
            if (Half.IsNaN(BitConverter.UInt16BitsToHalf((ushort)bits)))
            {
                Assert.False(decoded);
                continue;
            }

            Assert.True(decoded);
            Assert.Equal((ushort)bits, BitConverter.HalfToUInt16Bits((Half)clear.Float32_0));
            Assert.Equal((ushort)bits, BitConverter.HalfToUInt16Bits((Half)clear.Float32_1));
        }
    }

    [Fact]
    public void Validate_RejectsInconsistentDescriptions()
    {
        using var fatal = new FatalScope();
        var image = Color(Base, 16384, 64, 64);
        image.Validate();

        static void Reject(ImageDescription description, string fragment, FatalScope scope)
        {
            var before = scope.Messages.Count;
            Assert.Throws<SchedulerFatalException>(description.Validate);
            Assert.Contains(fragment, scope.Messages[before]);
        }

        var noBytes = image;
        noBytes.BytesPerBlock = 0;
        Reject(noBytes, "geometry or format is invalid", fatal);
        var deep = image;
        deep.Extent = new Extent3D(64, 64, 2);
        Reject(deep, "2D image must have a depth of one", fatal);
        var flat1D = image;
        flat1D.Type = GuestImageType.Color1D;
        Reject(flat1D, "1D image must have a height and depth of one", fatal);
        var layeredVolume = image;
        layeredVolume.Type = GuestImageType.Color3D;
        layeredVolume.Resources = new SubresourceCount(1, 2);
        Reject(layeredVolume, "3D image cannot have array layers", fatal);
        var cube = image;
        cube.Type = GuestImageType.Cube;
        Reject(cube, "not a base type", fatal);
        var multisampledMips = image;
        multisampledMips.Samples = 4;
        multisampledMips.Resources = new SubresourceCount(2, 1);
        Reject(multisampledMips, "multisampled image cannot have mip levels", fatal);
        var oddSamples = image;
        oddSamples.Samples = 3;
        Reject(oddSamples, "geometry or format is invalid", fatal);
        var strayMetadata = image;
        strayMetadata.Metadata.Control = 1;
        Reject(strayMetadata, "without metadata carries metadata state", fatal);
        var htile = image;
        htile.Metadata.Kind = MetadataKind.Htile;
        Reject(htile, "HTile metadata is invalid", fatal);
        var dcc = image;
        dcc.Metadata.Kind = MetadataKind.Dcc;
        dcc.Metadata.Range = new GuestSpan(0x2000, 0x100);
        dcc.Metadata.Compression = DisplayCompression.Unsupported;
        Reject(dcc, "DCC metadata is invalid", fatal);
        var stencilCompressed = image;
        stencilCompressed.Metadata.StencilCompressed = true;
        Reject(stencilCompressed, "needs a stencil plane", fatal);
        var badRange = image;
        badRange.Data = new GuestSpan(Base, 0);
        Reject(badRange, "data range is invalid", fatal);

        var association = ImageDescription.Create();
        association.Data = new GuestSpan(Base, 0x100);
        association.Validate();
        association.Pitch = 4;
        Reject(association, "stencil-association image", fatal);
    }

    [Theory]
    [InlineData(2560u, 1440u, 8u, 1u, 1u, 0x1E000ul)]
    [InlineData(1920u, 1080u, 4u, 1u, 1u, 0xC000ul)]
    [InlineData(3840u, 2160u, 4u, 1u, 1u, 0x28000ul)]
    [InlineData(640u, 360u, 16u, 1u, 1u, 0x6000ul)]
    [InlineData(1920u, 1080u, 12u, 1u, 1u, 0ul)]
    [InlineData(1920u, 1080u, 4u, 2u, 1u, 0ul)]
    [InlineData(1920u, 1080u, 4u, 1u, 2u, 0ul)]
    public void DccSliceSize_CoversOneMetadataBytePerColorBlock(uint width, uint height, uint bytesPerElement, uint levels, uint samples, ulong expected)
    {
        var description = Color(Base, 0x100, width, height, levels);
        description.BytesPerBlock = bytesPerElement;
        description.Samples = samples;
        description.TileMode = GuestTileMode.RenderTarget;
        description.Metadata.Kind = MetadataKind.Dcc;
        description.Metadata.Range = new GuestSpan(0x200000, 0);
        Assert.Equal(expected, description.DccSliceSize);

        description.TileMode = GuestTileMode.Linear;
        Assert.Equal(0ul, description.DccSliceSize);
    }

    [Fact]
    public void Predicates_ReadTheDescription()
    {
        var image = Color(Base, 16384, 64, 64);
        Assert.False(image.HasStencil);
        Assert.False(image.IsDepth);
        Assert.False(image.IsBlock);
        Assert.False(image.IsTiled);
        Assert.False(image.IsVolume);
        Assert.Equal(1u, image.TransferLayers);
        image.Stencil = new GuestSpan(Base + 0x8000, 0x1000);
        Assert.True(image.HasStencil);
        image.PixelFormat = Format.D32SfloatS8Uint;
        Assert.True(image.IsDepth);
        Assert.Equal(SampleCountFlags.Count4Bit, ImageDescription.VulkanSampleCount(4));
        Assert.Equal((SampleCountFlags)0, ImageDescription.VulkanSampleCount(16));
        Assert.Equal(GuestPixelFormat.Bits32Float, ImageDescription.RenderTargetTransferFormat(4));
        Assert.Equal(GuestPixelFormat.Bits32_32_32_32Float, ImageDescription.RenderTargetTransferFormat(16));
        using var fatal = new FatalScope();
        Assert.Throws<SchedulerFatalException>(() => ImageDescription.RenderTargetTransferFormat(3));
        Assert.Contains(fatal.Messages, message => message.Contains("bytes=3"));
    }
}
