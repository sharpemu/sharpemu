// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Vulkan;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.Images;

public sealed class TextureOutsideGuestMemoryTests
{
    private static readonly ShaderImageShape Shape = new(false, false, false, false, TextureNumericClass.Float);

    // Horizon Zero Dawn binds a stale table entry whose T# points past guest GPU memory; it must bind as null.
    [Fact]
    public void ATextureOutsideGuestMemoryBindsAsNull()
    {
        var words = RegisterWords.Texture(TrackerLayout.SpaceBytes + 0x1000_0000, GuestPixelFormat.Bits8_8_8_8UNorm, 256, 256);

        var description = ImageRequestBuilders.Texture(words, Shape).Request.Description;

        Assert.True(ImageDescription.IsEmptyRange(description.Data));
    }

    [Fact]
    public void ATextureInsideGuestMemoryKeepsItsRange()
    {
        var words = RegisterWords.Texture(0x2_0000_0000, GuestPixelFormat.Bits8_8_8_8UNorm, 256, 256);

        var description = ImageRequestBuilders.Texture(words, Shape).Request.Description;

        Assert.Equal(0x2_0000_0000UL, description.Data.Address);
    }

    // A 1D T# has no height; Horizon Zero Dawn leaves 2352 in the field of a 1D array T# it never samples.
    [Theory]
    [InlineData(GuestImageType.Color1D)]
    [InlineData(GuestImageType.Color1DArray)]
    public void AOneDimensionalTextureIgnoresItsHeightField(GuestImageType type)
    {
        var words = RegisterWords.Texture(0x2_0000_0000, GuestPixelFormat.Bits8_8_8_8UNorm, 1128, 2352, type,
            GuestTileMode.Depth, layers: 4);
        var oneDimensional = new ShaderImageShape(false, false, false, false, TextureNumericClass.Float) { OneDimensional = true };

        var description = ImageRequestBuilders.Texture(words, oneDimensional).Request.Description;

        Assert.Equal(1u, description.Extent.Height);
        Assert.Equal(1u, description.Extent.Depth);
    }

    // A depth swizzle has no layout for a block-compressed format; Horizon Zero Dawn leaves such words in a slot it skips.
    [Fact]
    public void ACompressedTextureWithADepthSwizzleBindsAsNull()
    {
        var words = RegisterWords.Texture(0x2_0000_0000, GuestPixelFormat.Bc7UNorm, 2776, 2350, GuestImageType.Color2D,
            GuestTileMode.Depth, maxMip: 10, lastLevel: 10);

        var description = ImageRequestBuilders.Texture(words, Shape).Request.Description;

        Assert.True(ImageDescription.IsEmptyRange(description.Data));
    }

    // Horizon Zero Dawn samples a 16-sample, one-fragment FMASK; every sample reads fragment 0, as a null texture does.
    [Fact]
    public void AOneFragmentFmaskBindsAsNull()
    {
        var words = RegisterWords.Texture(0x2_0000_0000, GuestPixelFormat.Fmask16S16F1, 256, 256);

        var description = ImageRequestBuilders.Texture(words, Shape).Request.Description;

        Assert.True(ImageDescription.IsEmptyRange(description.Data));
    }

    // A direct binding validates its texture inside the rejection scope, so an impossible description is skipped, not fatal.
    [Fact]
    public void AnInvalidDescriptionIsRejectedInsideTheRejectionScope()
    {
        var description = ImageRequestBuilders.Texture(
            RegisterWords.Texture(0x2_0000_0000, GuestPixelFormat.Bits8_8_8_8UNorm, 256, 256), Shape).Request.Description;
        description.BytesPerBlock = 0;

        using (ImageRequestBuilders.RejectInvalidDescriptors())
            Assert.Throws<TextureDescriptorRejectedException>(() => description.Validate());
    }

    // A record of a heap holds whatever the title last wrote there, so every field can be wild.
    [Theory]
    [InlineData(GuestPixelFormat.Fmask64S16F8, 256u, 1u)]
    [InlineData(GuestPixelFormat.Bits8_8_8_8UNorm, 256u, 1u, GuestImageType.Color2D, GuestTileMode.Linear, 2u)]
    [InlineData(GuestPixelFormat.Bits32_32_32_32Float, 16384u, 1u)]
    [InlineData(GuestPixelFormat.Bits32_32_32_32Float, 16384u, 1u, GuestImageType.Color2D, GuestTileMode.Standard64KB)]
    [InlineData(GuestPixelFormat.Bits8_8_8_8UNorm, 4096u, 8192u, GuestImageType.Color2DArray, GuestTileMode.Standard64KB)]
    [InlineData(GuestPixelFormat.Bits8_8_8_8UNorm, 4096u, 8192u, GuestImageType.Color3D, GuestTileMode.Standard64KB)]
    [InlineData(GuestPixelFormat.Bits8_8_8_8UNorm, 256u, 4u, GuestImageType.Color3D, GuestTileMode.Display64KBXor)]
    public void ARecordThatDescribesNoImageIsRejectedInsideTheRejectionScope(GuestPixelFormat format, uint extent, uint layers,
        GuestImageType type = GuestImageType.Color2D, GuestTileMode tile = GuestTileMode.Linear, uint selector = 4)
    {
        var words = RegisterWords.Texture(0x2_0000_0000, format, extent, extent, type, tile, layers: layers);
        words[3] = (words[3] & ~7u) | selector;

        using (ImageRequestBuilders.RejectInvalidDescriptors())
            Assert.Throws<TextureDescriptorRejectedException>(() => ImageRequestBuilders.Texture(words, Shape));
    }

    // Horizon Zero Dawn streams with MIN_LOD (4.8 fixed point) while BASE_LEVEL stays 0: the levels under it are unmapped.
    private static ImageRequest StreamedTexture(uint minLod, uint maxMip = 12) =>
        ImageRequestBuilders.Texture(
            RegisterWords.Texture(0x2_0000_0000, GuestPixelFormat.Bc7UNorm, 4096, 4096, GuestImageType.Color2D,
                GuestTileMode.Standard64KB, maxMip: maxMip, lastLevel: maxMip, minLod: minLod), Shape).Request;

    [Fact]
    public void AWholeMinLodStartsTheResidentLevelsThere()
    {
        var request = StreamedTexture(3 * 256);

        Assert.Equal(3u, request.Description.FirstLevel);
        Assert.Equal(10u, request.Description.Resources.Levels);
        Assert.Equal(0u, request.View.BaseLevel);
        Assert.Equal(10u, request.View.LevelCount);
        Assert.Equal(0f, request.View.MinLod);
    }

    [Fact]
    public void AFractionalMinLodKeepsItsFractionInTheView()
    {
        var request = StreamedTexture(3 * 256 + 128);

        Assert.Equal(3u, request.Description.FirstLevel);
        Assert.Equal(0.5f, request.View.MinLod);
    }

    [Fact]
    public void AZeroMinLodKeepsTheWholeChain()
    {
        var request = StreamedTexture(0);

        Assert.Equal(0u, request.Description.FirstLevel);
        Assert.Equal(13u, request.Description.Resources.Levels);
        Assert.Equal(0u, request.View.BaseLevel);
        Assert.Equal(13u, request.View.LevelCount);
    }

    [Fact]
    public void AMinLodPastTheLastLevelKeepsTheLastLevel()
    {
        var request = StreamedTexture(15 * 256);

        Assert.Equal(12u, request.Description.FirstLevel);
        Assert.Equal(1u, request.Description.Resources.Levels);
        Assert.Equal(0u, request.View.BaseLevel);
        Assert.Equal(1u, request.View.LevelCount);
    }

    [Fact]
    public void TheWholeMipChainViewsFromTheResidentLevelWithTheTrueMinLod()
    {
        var whole = ImageRequestBuilders.WithWholeMipChain(StreamedTexture(3 * 256 + 128));

        Assert.Equal(0u, whole.Description.FirstLevel);
        Assert.Equal(13u, whole.Description.Resources.Levels);
        Assert.Equal(3u, whole.View.BaseLevel);
        Assert.Equal(10u, whole.View.LevelCount);
        Assert.Equal(3.5f, whole.View.MinLod);
    }
}
