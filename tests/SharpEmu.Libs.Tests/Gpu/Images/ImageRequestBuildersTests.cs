// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Images;
using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Vulkan;
using Silk.NET.Vulkan;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.Images;

// The image requests the presenter builds from raw target registers, descriptor words and display attributes.
[Collection(SchedulingStateCollection.Name)]
public sealed class ImageRequestBuildersTests : IClassFixture<HeadlessVulkanFixture>
{
    private const ulong Base = 0x1_0000_0000;

    [Theory]
    [InlineData(1u)]
    [InlineData(2u)]
    [InlineData(3u)]
    public void LinearMultisampleTextureIsRejected(uint logSamples)
    {
        using var fatal = new FatalScope();
        uint[] Words(GuestTileMode mode) => RegisterWords.Texture(Base, GuestPixelFormat.Bits8_8_8_8UNorm,
            256, 256, GuestImageType.Color2DMsaa, mode, lastLevel: logSamples, maxMip: logSamples);
        var shape = Sampled2D with { Multisampled = true };
        Assert.Throws<SchedulerFatalException>(() => ImageRequestBuilders.Texture(Words(GuestTileMode.Linear), shape));
        Assert.Equal(1u << (int)logSamples,
            ImageRequestBuilders.Texture(Words(GuestTileMode.RenderTarget), shape).Request.Description.Samples);
    }

    [Fact]
    public void InvalidTextureLayerReportsDescriptorAndShaderContext()
    {
        using var fatal = new FatalScope();
        var words = RegisterWords.Texture(Base, GuestPixelFormat.Bits8_8_8_8UNorm,
            32, 32, GuestImageType.Color2D, baseArray: 1904);
        var error = Assert.Throws<SchedulerFatalException>(() =>
            ImageRequestBuilders.Texture(words, Sampled2D, 0x123456789ABCDEF0, 7));
        Assert.Contains("baseLayer=1904 layers=1", error.Message);
        Assert.Contains("shaderHash=0x123456789ABCDEF0 image=7", error.Message);
        Assert.Contains("type=Color2D", error.Message);
        Assert.Contains("shape=", error.Message);
        Assert.Contains($"words={string.Join(',', words.Select(word => word.ToString("X8")))}", error.Message);
    }

    [Fact]
    public void EightBitUnsignedScaledTextureUsesUnormBackingWithShaderConversion()
    {
        Assert.Equal(ImageNumericClass.Float, GuestImageFormat.SampledNumericClass(GuestImageFormat.Format8Uscaled));
        Assert.Equal(1u, GuestImageFormat.Remap(GuestImageFormat.Format8Uscaled));

        var request = ImageRequestBuilders.Texture(
            RegisterWords.Texture(Base, GuestPixelFormat.Bits8UScaled, 32, 32),
            new ShaderImageShape(false, false, false, false, TextureNumericClass.Float));
        Assert.Equal(Format.R8Unorm, request.Request.Description.PixelFormat);
        Assert.True(request.ExactFormat);

        var twoChannel = ImageRequestBuilders.Texture(
            RegisterWords.Texture(Base, GuestPixelFormat.Bits8_8UScaled, 32, 32),
            new ShaderImageShape(false, false, false, false, TextureNumericClass.Float));
        Assert.Equal(Format.R8G8Unorm, twoChannel.Request.Description.PixelFormat);
        Assert.True(twoChannel.ExactFormat);
    }

    [Fact]
    public void StorageWithoutMipOperandUsesTheAvailableMipRange()
    {
        var words = RegisterWords.Texture(0x22AC00000, GuestPixelFormat.Bits8_8_8_8UNorm,
            512, 512, baseLevel: 0, lastLevel: 9, maxMip: 8);
        var shape = new ShaderImageShape(false, false, true, false, TextureNumericClass.Float);
        var request = ImageRequestBuilders.Texture(words, shape).Request;
        Assert.Equal(9u, request.Description.Resources.Levels);
        Assert.Equal(0u, request.View.BaseLevel);
        using var fatal = new FatalScope();
        Assert.Throws<SchedulerFatalException>(() =>
            ImageRequestBuilders.Texture(words, shape with { DynamicMip = true }));
    }
    private static readonly ShaderImageShape Sampled2D = new(false, false, false, false, TextureNumericClass.Float);

    // The hardware addresses a texture by its T#'s type: a 2D instruction reads a linear 1D texture's single row, and a 1D
    // instruction a linear 2D texture one texel high, so the image is made in the dimension the shader reads it by.
    [Theory]
    [InlineData(GuestImageType.Color1D, false)]
    [InlineData(GuestImageType.Color2D, true)]
    public void LinearSingleRowTextureTakesTheDimensionItIsReadBy(GuestImageType type, bool oneDimensional)
    {
        var words = RegisterWords.Texture(Base, GuestPixelFormat.Bits8_8_8_8UNorm, 13, 1, type);
        var request = ImageRequestBuilders.Texture(words, Sampled2D with { OneDimensional = oneDimensional }).Request;
        Assert.Equal(oneDimensional ? GuestImageType.Color1D : GuestImageType.Color2D, request.Description.Type);
        Assert.Equal(oneDimensional ? ImageViewType.Type1D : ImageViewType.Type2D, request.View.Type);
        Assert.Equal(13u, request.Description.Extent.Width);
        Assert.Equal(1u, request.Description.Extent.Height);
    }

    // A texture more than one row high, or a tiled one, keeps its T#'s type: its rows are not one linear run.
    [Fact]
    public void TallOrTiledTexturesKeepTheirOwnType()
    {
        var tall = RegisterWords.Texture(Base, GuestPixelFormat.Bits8_8_8_8UNorm, 16, 16, GuestImageType.Color2D);
        Assert.Equal(GuestImageType.Color2D,
            ImageRequestBuilders.Texture(tall, Sampled2D with { OneDimensional = true }).Request.Description.Type);
        var tiled = RegisterWords.Texture(Base, GuestPixelFormat.Bits8_8_8_8UNorm, 64, 1, GuestImageType.Color1D, GuestTileMode.Standard64KB);
        Assert.Equal(GuestImageType.Color1D, ImageRequestBuilders.Texture(tiled, Sampled2D).Request.Description.Type);
    }

    [Theory]
    [InlineData(GuestPixelFormat.Bits16UNorm, Format.D16Unorm, Format.R16Unorm)]
    [InlineData(GuestPixelFormat.Bits32Float, Format.D32Sfloat, Format.R32Sfloat)]
    public void ComparisonTexture_SelectsDepthWithoutChangingTheGuestLayout(
        GuestPixelFormat guestFormat, Format depthFormat, Format colorFormat)
    {
        var words = RegisterWords.Texture(Base, guestFormat, 48, 24);
        var ordinary = ImageRequestBuilders.Texture(words, Sampled2D);
        var comparison = ImageRequestBuilders.Texture(words, Sampled2D with { DepthCompare = true });

        Assert.Equal(colorFormat, ordinary.Request.Description.PixelFormat);
        Assert.False(ordinary.Request.Description.IsDepth);
        Assert.Equal(depthFormat, comparison.Request.Description.PixelFormat);
        Assert.Equal(depthFormat, comparison.Request.View.Format);
        Assert.True(comparison.Request.Description.IsDepth);
        Assert.Equal(ordinary.Request.Description.Data, comparison.Request.Description.Data);
        Assert.Equal(ordinary.Request.Description.Pitch, comparison.Request.Description.Pitch);
        Assert.Equal(ordinary.Request.Description.MipLayout[0], comparison.Request.Description.MipLayout[0]);
        Assert.Equal(ImageRole.Texture, comparison.Request.Role);
    }

    [Theory]
    [InlineData(GuestImageType.Color2D, 1u, false)]
    [InlineData(GuestImageType.Color2D, 1u, true)]
    [InlineData(GuestImageType.Color3D, 32u, false)]
    [InlineData(GuestImageType.Color3D, 32u, true)]
    [InlineData(GuestImageType.Color2DArray, 4u, false)]
    [InlineData(GuestImageType.Color2DArray, 4u, true)]
    public void CompressedTexture_CarriesDccMetadataForEverySlice(GuestImageType type, uint layers, bool storage)
    {
        const ulong metadata = 0x1_2000_0000;
        var words = RegisterWords.Texture(Base, GuestPixelFormat.Bits8_8_8_8UNorm, 32, 32, type, GuestTileMode.RenderTarget, layers: layers);
        words[6] |= (1u << 21) | (uint)(((metadata >> 8) & 0xFF) << 24);
        words[7] = (uint)(metadata >> 16);
        var shape = Sampled2D with { Volume = type == GuestImageType.Color3D, Arrayed = type == GuestImageType.Color2DArray, Storage = storage };

        var description = ImageRequestBuilders.Texture(words, shape).Request.Description;

        Assert.Equal(MetadataKind.Dcc, description.Metadata.Kind);
        Assert.Equal(metadata, description.Metadata.Range.Address);
        Assert.Equal((ulong)layers * 0x1000, description.Metadata.Range.Size);
    }

    [Fact]
    public void DemonSlayerColorLut_CarriesItsVolumeDccFootprintAndAlphaPosition()
    {
        uint[] words = [0x606D4E00, 0xC3200000, 0x0007C007, 0xA1B00FAC, 0x0000001F, 0x00700000, 0x006B0000, 0x00606D6E];
        var description = ImageRequestBuilders.Texture(words, Sampled2D with { Volume = true }).Request.Description;

        Assert.Equal(GuestImageType.Color3D, description.Type);
        Assert.Equal(new Extent3D(32, 32, 32), description.Extent);
        Assert.Equal(Format.A2B10G10R10UnormPack32, description.PixelFormat);
        Assert.Equal(MetadataKind.Dcc, description.Metadata.Kind);
        Assert.Equal(0x606D6E0000UL, description.Metadata.Range.Address);
        Assert.Equal(0x20000UL, description.Metadata.Range.Size);
        Assert.True(description.Metadata.DccAlphaMsb);
    }

    [Theory]
    [InlineData(GuestImageType.Color2D, 1u, false)]
    [InlineData(GuestImageType.Color3D, 32u, false)]
    [InlineData(GuestImageType.Color2DArray, 4u, false)]
    [InlineData(GuestImageType.Color2D, 1u, true)]
    [InlineData(GuestImageType.Color3D, 32u, true)]
    [InlineData(GuestImageType.Color2DArray, 4u, true)]
    public void CompressedTexture_PreservesGenericDccAndNativeClearScopes(GuestImageType type, uint layers, bool nativeClear)
    {
        const ulong metadata = 0x1_2000_0000;
        var format = nativeClear ? GuestPixelFormat.Bits8_8_8_8UNorm : GuestPixelFormat.Bits10_10_10_2UInt;
        var words = RegisterWords.Texture(Base, format, 32, 32, type, GuestTileMode.RenderTarget, layers: layers);
        words[6] |= (1u << 21) | (uint)(((metadata >> 8) & 0xFF) << 24);
        words[7] = (uint)(metadata >> 16);
        var shape = Sampled2D with
        {
            Volume = type == GuestImageType.Color3D,
            Arrayed = type == GuestImageType.Color2DArray,
            NumericClass = nativeClear ? TextureNumericClass.Float : TextureNumericClass.Uint,
        };
        var description = ImageRequestBuilders.Texture(words, shape).Request.Description;
        Assert.Equal(MetadataKind.Dcc, description.Metadata.Kind);
        Assert.Equal(metadata, description.Metadata.Range.Address);
        Assert.Equal(nativeClear, description.Metadata.NativeColorClear);
        Assert.Equal((ulong)layers * 0x1000, description.Metadata.Range.Size);
    }

    private readonly HeadlessVulkan? _vulkan;

    public ImageRequestBuildersTests(HeadlessVulkanFixture fixture) => _vulkan = fixture.Vulkan;

    [Fact]
    public void ColorTarget_LinearTargetFromRegisters()
    {
        var resolution = ImageRequestBuilders.ColorTarget(RegisterWords.Color(Base, 64, 64), 0xF, 0, false);

        Assert.NotNull(resolution);
        var request = resolution.Value.Request;
        Assert.Equal(ImageRole.ColorTarget, request.Role);
        Assert.Equal(Base, request.Description.Data.Address);
        Assert.Equal(16384UL, request.Description.Data.Size);
        Assert.Equal(Format.R8G8B8A8Unorm, request.Description.PixelFormat);
        Assert.Equal(GuestImageType.Color2D, request.Description.Type);
        Assert.Equal(new Extent3D(64, 64, 1), request.Description.Extent);
        Assert.Equal(new SubresourceCount(1, 1), request.Description.Resources);
        Assert.Equal(64u, request.Description.Pitch);
        Assert.Equal(4u, request.Description.BytesPerBlock);
        Assert.Equal(1u, request.Description.Samples);
        Assert.Equal(GuestTileMode.Linear, request.Description.TileMode);
        Assert.Equal(16384UL, request.Description.MipLayout[0].Size);
        Assert.Equal(ImageViewType.Type2D, request.View.Type);
        Assert.Equal(ImageUsageFlags.ColorAttachmentBit, request.View.Usage);
        Assert.Equal(new Extent2D(64, 64), resolution.Value.Extent);
        Assert.Equal(16384UL, resolution.Value.BackingSize);
        Assert.Equal(1u, resolution.Value.Samples);
        Assert.Equal(0u, resolution.Value.BaseMipLevel);
        Assert.False(resolution.Value.MetadataClearSupported);
    }

    [Fact]
    public void ColorTarget_NoTargetWithoutAnAddressOrAWriteMask()
    {
        Assert.Null(ImageRequestBuilders.ColorTarget(RegisterWords.Color(0, 64, 64), 0xF, 0, false));
        Assert.Null(ImageRequestBuilders.ColorTarget(RegisterWords.Color(Base, 64, 64), 0, 0, false));
        Assert.NotNull(ImageRequestBuilders.ColorTarget(RegisterWords.Color(Base, 64, 64), 0, 0, ignoreTargetMask: true));
    }

    [Fact]
    public void ColorTarget_MipViewSelectsTheLevelExtent()
    {
        var words = RegisterWords.Color(Base, 64, 64, GuestTileMode.RenderTarget, maxMip: 1, mipLevel: 1);
        var resolution = ImageRequestBuilders.ColorTarget(words, 0xF, 0, false);

        Assert.NotNull(resolution);
        var request = resolution.Value.Request;
        Assert.Equal(2u, request.Description.Resources.Levels);
        Assert.Equal(GuestTileMode.RenderTarget, request.Description.TileMode);
        Assert.True(request.Description.MipLayout[1].Size > 0);
        Assert.Equal(1u, request.View.BaseLevel);
        Assert.Equal(1u, request.View.LevelCount);
        Assert.Equal(new Extent2D(32, 32), resolution.Value.Extent);
        Assert.Equal(1u, resolution.Value.BaseMipLevel);
        Assert.Equal(request.Description.Data.Size, resolution.Value.BackingSize);
    }

    [Fact]
    public void ColorTarget_Standard256BMatchesTheTextureOfItsMemory()
    {
        // The Last of Us Part I renders to 256-byte swizzled targets and samples them back as textures.
        var resolution = ImageRequestBuilders.ColorTarget(RegisterWords.Color(Base, 60, 60, GuestTileMode.Standard256B), 0xF, 0, false);
        var texture = ImageRequestBuilders.Texture(
            RegisterWords.Texture(Base, GuestPixelFormat.Bits8_8_8_8UNorm, 60, 60, GuestImageType.Color2D, GuestTileMode.Standard256B),
            Sampled2D).Request.Description;

        Assert.NotNull(resolution);
        var target = resolution.Value.Request.Description;
        Assert.Equal(GuestTileMode.Standard256B, target.TileMode);
        Assert.Equal(new Extent3D(60, 60, 1), target.Extent);
        Assert.Equal(64UL * 64 * 4, target.Data.Size);
        Assert.Equal(texture.Data.Size, target.Data.Size);
        Assert.Equal(texture.Pitch, target.Pitch);
    }

    [Fact]
    public void ColorTarget_LayeredViewCoversEveryLayer()
    {
        var resolution = ImageRequestBuilders.ColorTarget(RegisterWords.Color(Base, 64, 64, sliceMax: 3), 0xF, 0, false);

        Assert.NotNull(resolution);
        var request = resolution.Value.Request;
        Assert.Equal(new SubresourceCount(1, 4), request.Description.Resources);
        Assert.Equal(4 * 16384UL, request.Description.Data.Size);
        Assert.Equal(ImageViewType.Type2DArray, request.View.Type);
        Assert.Equal(0u, request.View.BaseLayer);
        Assert.Equal(4u, request.View.LayerCount);
        Assert.Equal(4 * 16384UL, resolution.Value.BackingSize);
    }

    [Fact]
    public void ColorTarget_TwoDimensionalViewDoesNotIncludeTrailingSurfaceLayers()
    {
        var words = RegisterWords.Color(Base, 1920, 1080, GuestTileMode.RenderTarget, depth: 1);
        var one = ImageRequestBuilders.ColorTarget(words, 0xF, 0, false)!.Value;
        var two = ImageRequestBuilders.ColorTarget(words with { View = 1u << 13 }, 0xF, 0, false)!.Value;
        var later = ImageRequestBuilders.ColorTarget(words with { View = (1u << 13) | 1u }, 0xF, 0, false)!.Value;

        Assert.Equal(new SubresourceCount(1, 1), one.Request.Description.Resources);
        Assert.Equal(1u, one.Request.View.LayerCount);
        Assert.Equal(0x870000UL, one.BackingSize);
        Assert.Equal(new SubresourceCount(1, 2), two.Request.Description.Resources);
        Assert.Equal(2u, two.Request.View.LayerCount);
        Assert.Equal(0x10E0000UL, two.BackingSize);
        Assert.Equal(1u, later.BaseArrayLayer);
        Assert.Equal(1u, later.Request.View.LayerCount);
        Assert.Equal(0x10E0000UL, later.BackingSize);
    }

    [Fact]
    public void ColorTarget_VolumeAcceptsExclusiveSliceMax()
    {
        var words = RegisterWords.Color(
            Base,
            64,
            64,
            GuestTileMode.Standard4KB,
            sliceMax: 64,
            dimension: 2,
            depth: 63);

        var resolution = ImageRequestBuilders.ColorTarget(words, 0xF, 0, false);

        Assert.NotNull(resolution);
        Assert.Equal(64u, resolution.Value.Request.View.LayerCount);
        Assert.Equal(64u, resolution.Value.Request.Description.Extent.Depth);
    }

    [Fact]
    public void ColorTarget_VolumeViewEndingOnePastTheLastSliceIsClamped()
    {
        var resolution = ImageRequestBuilders.ColorTarget(RegisterWords.Color(Base, 32, 32, GuestTileMode.RenderTarget, sliceMax: 32, dimension: 2, depth: 31), 0xF, 0, false);

        Assert.NotNull(resolution);
        var request = resolution.Value.Request;
        Assert.Equal(32u, request.Description.Extent.Depth);
        Assert.Equal(0u, request.View.BaseLayer);
    }

    [Fact]
    public void ColorTarget_VolumeViewStartingPastTheLastSliceIsFatal()
    {
        using var fatal = new FatalScope();
        Assert.Throws<SchedulerFatalException>(() => ImageRequestBuilders.ColorTarget(
            RegisterWords.Color(Base, 32, 32, GuestTileMode.RenderTarget, sliceStart: 32, sliceMax: 32, dimension: 2, depth: 31), 0xF, 0, false));
    }

    [Fact]
    public void ColorTarget_RejectsUnsupportedRegisterStates()
    {
        using var fatal = new FatalScope();
        Assert.Throws<SchedulerFatalException>(() => ImageRequestBuilders.ColorTarget(RegisterWords.Color(Base, 64, 64, fragmentsLog2: 1), 0xF, 0, false));
        Assert.Throws<SchedulerFatalException>(() => ImageRequestBuilders.ColorTarget(RegisterWords.Color(Base, 64, 64, maxMip: 1), 0xF, 0, false));
        Assert.Throws<SchedulerFatalException>(() => ImageRequestBuilders.ColorTarget(RegisterWords.Color(Base, 64, 64, dimension: 3), 0xF, 0, false));
        Assert.Equal(3, fatal.Messages.Count);
    }

    [Fact]
    public void ColorTarget_EqaaUsesTheFragmentCount()
    {
        using var fatal = new FatalScope();
        var resolution = ImageRequestBuilders.ColorTarget(RegisterWords.Color(Base, 64, 64, GuestTileMode.RenderTarget, samplesLog2: 2, fragmentsLog2: 1), 0xF, 0, false);

        Assert.NotNull(resolution);
        Assert.Equal(2u, resolution.Value.Samples);
        Assert.Equal(2u, resolution.Value.Request.Description.Samples);
    }

    [Theory]
    [InlineData(0u, 0u, 63u, 64u)]
    [InlineData(0u, 0u, 64u, 64u)]
    [InlineData(0u, 4u, 8191u, 60u)]
    [InlineData(1u, 4u, 64u, 28u)]
    [InlineData(0u, 4u, 7u, 4u)]
    public void ColorTarget_VolumeViewUsesOnlyExistingMipSlices(
        uint mipLevel, uint firstSlice, uint lastSlice, uint expectedLayers)
    {
        var words = RegisterWords.Color(Base, 64, 64, GuestTileMode.Standard4KB,
            maxMip: 1, mipLevel: mipLevel, sliceMax: lastSlice, sliceStart: firstSlice,
            dimension: 2, depth: 63);
        var resolution = ImageRequestBuilders.ColorTarget(words, 0xF, 0, false);

        Assert.NotNull(resolution);
        Assert.Equal(new Extent3D(64, 64, 64), resolution.Value.Request.Description.Extent);
        Assert.Equal(new SubresourceCount(2, 1), resolution.Value.Request.Description.Resources);
        Assert.Equal(firstSlice, resolution.Value.Request.View.BaseLayer);
        Assert.Equal(expectedLayers, resolution.Value.Request.View.LayerCount);
    }

    [Fact]
    public void ColorTarget_VolumeViewRejectsFirstSliceOutsideMip()
    {
        using var fatal = new FatalScope();
        var words = RegisterWords.Color(Base, 64, 64, GuestTileMode.Standard4KB,
            maxMip: 1, mipLevel: 1, sliceStart: 32, sliceMax: 64, dimension: 2, depth: 63);
        Assert.Throws<SchedulerFatalException>(() => ImageRequestBuilders.ColorTarget(words, 0xF, 0, false));
    }

    [Fact]
    public void SampleCount_DecodesTheLog2Encoding()
    {
        Assert.Equal(1u, ImageRequestBuilders.SampleCount(0));
        Assert.Equal(2u, ImageRequestBuilders.SampleCount(1));
        Assert.Equal(8u, ImageRequestBuilders.SampleCount(3));
        Assert.Equal(0u, ImageRequestBuilders.SampleCount(4));
    }

    [Fact]
    public void ColorTarget_LinearTargetPitchMatchesTheLinearTexturePitch()
    {
        var target = ImageRequestBuilders.ColorTarget(RegisterWords.Color(Base, 816, 604), 0xF, 0, false);
        var texture = ImageRequestBuilders.Texture(RegisterWords.Texture(Base, GuestPixelFormat.Bits8_8_8_8UNorm, 816, 604), Sampled2D);

        Assert.NotNull(target);
        var description = target.Value.Request.Description;
        Assert.Equal(new Extent3D(816, 604, 1), description.Extent);
        Assert.Equal(832u, description.Pitch);
        Assert.Equal(832UL * 604 * 4, description.Data.Size);
        Assert.Equal(texture.Request.Description.Pitch, description.Pitch);
        Assert.Equal(texture.Request.Description.Data.Size, description.Data.Size);
    }

    [Fact]
    public void Texture_LinearTwoDimensionalFromDescriptor()
    {
        var words = RegisterWords.Texture(Base, GuestPixelFormat.Bits8_8_8_8UNorm, 64, 64);
        var resolution = ImageRequestBuilders.Texture(words, Sampled2D);

        var request = resolution.Request;
        Assert.Equal(ImageRole.Texture, request.Role);
        Assert.Equal(Base, request.Description.Data.Address);
        Assert.True(request.Description.Data.Size >= 16384UL);
        Assert.Equal(Format.R8G8B8A8Unorm, request.Description.PixelFormat);
        Assert.Equal(GuestPixelFormat.Bits8_8_8_8UNorm, request.Description.GuestFormat);
        Assert.Equal(GuestImageType.Color2D, request.Description.Type);
        Assert.Equal(new Extent3D(64, 64, 1), request.Description.Extent);
        Assert.Equal(new SubresourceCount(1, 1), request.Description.Resources);
        Assert.Equal(4u, request.Description.BytesPerBlock);
        Assert.Equal(1u, request.Description.Samples);
        Assert.Equal(request.Description.Data.Size, request.Description.MipLayout[0].Size);
        Assert.Equal(ImageViewType.Type2D, request.View.Type);
        Assert.Equal(ImageUsageFlags.SampledBit, request.View.Usage);
        Assert.Equal(Format.R8G8B8A8Unorm, request.View.Format);
        Assert.False(resolution.ExactFormat);
        Assert.Equal(Format.R8G8B8A8Unorm, resolution.ViewFormat);
        Assert.Equal(ImageRequestBuilders.DestinationSwizzle(new TextureDescriptorWords(words)), resolution.Swizzle);
    }

    // A T# addresses memory in 256-byte units, so a view may start inside a larger allocation at an
    // offset smaller than the layout alignment; the tiled offsets stay relative to that base.
    [Theory]
    [InlineData(0x5032B23800UL)]
    [InlineData(0x5032B23100UL)]
    [InlineData(0x5032B23000UL)]
    public void Texture_Tiled4KBAcceptsAnyDescriptorAddress(ulong address)
    {
        var words = RegisterWords.Texture(address, GuestPixelFormat.Bits16_16_16_16Float, 32, 16,
            GuestImageType.Color2D, GuestTileMode.Standard4KB);

        var description = ImageRequestBuilders.Texture(words, Sampled2D).Request.Description;

        Assert.Equal(address, description.Data.Address);
        Assert.Equal(0x1000UL, description.Data.Size);
        Assert.Equal(GuestTileMode.Standard4KB, description.TileMode);
        Assert.Equal(0UL, description.MipLayout[0].Offset);
    }

    [Fact]
    public void Texture_MipWindowFollowsTheDescriptor()
    {
        var words = RegisterWords.Texture(Base, GuestPixelFormat.Bits8_8_8_8UNorm, 64, 64, baseLevel: 1, lastLevel: 2, maxMip: 2);
        var request = ImageRequestBuilders.Texture(words, Sampled2D).Request;

        // The image holds the levels from the descriptor's base; the layout still describes the chain.
        Assert.Equal(1u, request.Description.FirstLevel);
        Assert.Equal(2u, request.Description.Resources.Levels);
        Assert.True(request.Description.MipLayout[2].Size > 0);
        Assert.NotEqual(request.Description.MipLayout[1].Offset, request.Description.MipLayout[2].Offset);
        Assert.Equal(0u, request.View.BaseLevel);
        Assert.Equal(2u, request.View.LevelCount);

        var whole = ImageRequestBuilders.WithWholeMipChain(request);
        Assert.Equal(0u, whole.Description.FirstLevel);
        Assert.Equal(3u, whole.Description.Resources.Levels);
        Assert.Equal(1u, whole.View.BaseLevel);
        Assert.Equal(2u, whole.View.LevelCount);
    }

    // A streamed 2048x2048 BC7 chain whose descriptor starts at mip 3 (as Ghost of Yotei's village
    // textures are sampled) is a 256x256 image of nine levels, not the twelve-level chain.
    [Fact]
    public void Texture_StreamedChainHoldsOnlyItsResidentLevels()
    {
        var words = RegisterWords.Texture(Base, GuestPixelFormat.Bc7UNorm, 2048, 2048, tile: GuestTileMode.Standard4KB,
            baseLevel: 3, lastLevel: 11, maxMip: 11);
        var request = ImageRequestBuilders.Texture(words, Sampled2D).Request;

        Assert.Equal(3u, request.Description.FirstLevel);
        Assert.Equal(new SubresourceCount(9, 1), request.Description.Resources);
        Assert.Equal(new Extent3D(256, 256, 1), request.Description.HostExtent);
        Assert.Equal(new Extent3D(2048, 2048, 1), request.Description.Extent);
        Assert.Equal(0u, request.View.BaseLevel);
        Assert.Equal(9u, request.View.LevelCount);
    }

    // Storage, volume and level-0 views keep the whole chain: they write or address every level.
    [Fact]
    public void Texture_StorageAndBaseLevelZeroKeepTheWholeChain()
    {
        var words = RegisterWords.Texture(Base, GuestPixelFormat.Bits8_8_8_8UNorm, 64, 64, baseLevel: 1, lastLevel: 2, maxMip: 2);
        var storage = ImageRequestBuilders.Texture(words, Sampled2D with { Storage = true }).Request;
        Assert.Equal(0u, storage.Description.FirstLevel);
        Assert.Equal(3u, storage.Description.Resources.Levels);

        var level0 = ImageRequestBuilders.Texture(
            RegisterWords.Texture(Base, GuestPixelFormat.Bits8_8_8_8UNorm, 64, 64, lastLevel: 2, maxMip: 2), Sampled2D).Request;
        Assert.Equal(0u, level0.Description.FirstLevel);
        Assert.Equal(3u, level0.Description.Resources.Levels);
    }

    [Fact]
    public void Texture_CubeBecomesALayeredTwoDimensionalImage()
    {
        var words = RegisterWords.Texture(Base, GuestPixelFormat.Bits8_8_8_8UNorm, 32, 32, GuestImageType.Cube, layers: 6, baseArray: 2);
        var arrayed = ImageRequestBuilders.Texture(words, Sampled2D with { Arrayed = true }).Request;
        var single = ImageRequestBuilders.Texture(words, Sampled2D).Request;

        Assert.Equal(GuestImageType.Color2D, arrayed.Description.Type);
        Assert.Equal(new SubresourceCount(1, 6), arrayed.Description.Resources);
        Assert.Equal(ImageViewType.Type2DArray, arrayed.View.Type);
        Assert.Equal(2u, arrayed.View.BaseLayer);
        Assert.Equal(4u, arrayed.View.LayerCount);
        Assert.Equal(ImageViewType.Type2D, single.View.Type);
        Assert.Equal(2u, single.View.BaseLayer);
        Assert.Equal(1u, single.View.LayerCount);
    }

    [Theory]
    [InlineData(false, 1u, 0u)]
    [InlineData(true, 1u, 0u)]
    [InlineData(false, 6u, 5u)]
    [InlineData(true, 6u, 5u)]
    [InlineData(false, 6u, 3u)]
    [InlineData(true, 6u, 3u)]
    public void Texture_CubeFaceCopiesAcceptPartialArrayViews(bool storage, uint layers, uint baseArray)
    {
        using var fatal = new FatalScope();
        var words = RegisterWords.Texture(Base, GuestPixelFormat.Bits16_16_16_16Float,
            8, 8, GuestImageType.Cube, layers: layers, baseArray: baseArray);
        var shape = Sampled2D with { Cube = true, Arrayed = true, Storage = storage };
        var request = ImageRequestBuilders.Texture(words, shape).Request;

        Assert.Equal(new SubresourceCount(1, layers), request.Description.Resources);
        Assert.Equal(ImageViewType.Type2DArray, request.View.Type);
        Assert.Equal(baseArray, request.View.BaseLayer);
        Assert.Equal(layers - baseArray, request.View.LayerCount);
        Assert.Equal(storage ? ImageUsageFlags.StorageBit : ImageUsageFlags.SampledBit, request.View.Usage);
        Assert.Empty(fatal.Messages);

        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new ImageTestHarness(_vulkan);
        var image = harness.CreateImage(request.Description);
        Assert.NotEqual(0UL, image.GetOrCreateView(request.View).Handle);
        harness.AssertNoValidationMessages();
    }

    [Fact]
    public void Texture_CapturedSingleFaceCubeDescriptorRemainsOneFace()
    {
        using var fatal = new FatalScope();
        uint[] words = [0x033E4800, 0xC4700000, 0x0001C001, 0xB0900FAC, 0, 0x00700000, 0, 0];
        var request = ImageRequestBuilders.Texture(words,
            Sampled2D with { Cube = true, Arrayed = true }, 0x393A86CB7E41375C, 0).Request;

        Assert.Equal(new Extent3D(8, 8, 1), request.Description.Extent);
        Assert.Equal(new SubresourceCount(1, 1), request.Description.Resources);
        Assert.Equal(Format.R16G16B16A16Sfloat, request.View.Format);
        Assert.Equal(ImageViewType.Type2DArray, request.View.Type);
        Assert.Equal(1u, request.View.LayerCount);
    }

    [Theory]
    [InlineData(8u, 16u, 0u)]
    [InlineData(8u, 8u, 1u)]
    [InlineData(8u, 8u, 0u, true)]
    [InlineData(8u, 8u, 0u, true, 6u, GuestImageType.Color2D)]
    public void Texture_CubeStillRejectsInvalidExtentOrSliceBounds(uint width, uint height, uint baseArray, bool cubeView = false,
        uint layers = 1, GuestImageType type = GuestImageType.Cube)
    {
        using var fatal = new FatalScope();
        var words = RegisterWords.Texture(Base, GuestPixelFormat.Bits16_16_16_16Float,
            width, height, type, layers: layers, baseArray: baseArray);
        Assert.Throws<SchedulerFatalException>(() =>
            ImageRequestBuilders.Texture(words, Sampled2D with { Cube = true, Arrayed = true, CubeView = cubeView }));
    }

    [Fact]
    public void Texture_NullDescriptorBindsAOneTexelImage()
    {
        var words = new uint[8];
        var sampled = ImageRequestBuilders.Texture(words, Sampled2D);
        var storage = ImageRequestBuilders.Texture(words, Sampled2D with { Storage = true, NumericClass = TextureNumericClass.Uint });
        var cube = ImageRequestBuilders.Texture(words, Sampled2D with { Cube = true, Arrayed = true, CubeView = true }).Request;

        Assert.Equal(ImageRole.Texture, sampled.Request.Role);
        Assert.Equal(new Extent3D(1, 1, 1), sampled.Request.Description.Extent);
        Assert.Equal(Format.R32Sfloat, sampled.Request.Description.PixelFormat);
        Assert.Equal(ImageUsageFlags.SampledBit, sampled.Request.View.Usage);
        Assert.Equal(ImageRole.StorageImage, storage.Request.Role);
        Assert.Equal(Format.R32Uint, storage.Request.Description.PixelFormat);
        Assert.Equal(ImageUsageFlags.StorageBit, storage.Request.View.Usage);
        Assert.Equal((ImageViewType.TypeCubeArray, 6u, 6u), (cube.View.Type, cube.View.LayerCount, cube.Description.Resources.Layers));
    }

    [Fact]
    public void NullVolumeSampleBindsAZeroMappedVolumeView()
    {
        var image = new ImageResource { ResourceClass = ImageResourceClass.Sampled, Dimension = ImageDimension.Dim3D,
            NumericClass = ImageNumericClass.Float };
        var texture = ImageRequestBuilders.Texture(new uint[8], ImageRequestBuilders.ShapeOf(image));
        Assert.Equal(ImageRole.Texture, texture.Request.Role);
        Assert.Equal(GuestImageType.Color3D, texture.Request.Description.Type);
        Assert.Equal(new Extent3D(1, 1, 1), texture.Request.Description.Extent);
        Assert.Equal(ImageViewType.Type3D, texture.Request.View.Type);
        Assert.Equal(ImageRequestBuilders.NullTextureMapping, texture.Request.View.Mapping);
        Assert.Equal(0u, texture.Swizzle);
    }

    [Fact]
    public void Texture_AnAtomicOnA64BitTexelViewsTheImageAsR64()
    {
        var words = RegisterWords.Texture(Base, GuestPixelFormat.Bits32_32UInt, 64, 64);
        var shape = Sampled2D with { Storage = true, NumericClass = TextureNumericClass.Uint, Atomic = true, Atomic64 = true };
        var wide = ImageRequestBuilders.Texture(words, shape);
        var narrow = ImageRequestBuilders.Texture(words, shape with { Atomic64 = false });

        // The image keeps its two-dword texels; the shader sees each as one 64-bit integer.
        Assert.Equal(ImageRole.StorageImage, wide.Request.Role);
        Assert.Equal(Format.R32G32Uint, wide.Request.Description.PixelFormat);
        Assert.Equal(Format.R64Uint, wide.Request.View.Format);
        Assert.Equal(ImageUsageFlags.StorageBit, wide.Request.View.Usage);
        Assert.Equal(Format.R32Uint, narrow.Request.View.Format);
    }

    [Fact]
    public void Texture_NullDescriptorOfA64BitAtomicBindsAnR64Image()
    {
        var storage = ImageRequestBuilders.Texture(
            new uint[8], Sampled2D with { Storage = true, NumericClass = TextureNumericClass.Uint, Atomic = true, Atomic64 = true });

        Assert.Equal(ImageRole.StorageImage, storage.Request.Role);
        Assert.Equal(Format.R64Uint, storage.Request.Description.PixelFormat);
        Assert.Equal(Format.R64Uint, storage.Request.View.Format);
        Assert.Equal(8u, storage.Request.Description.BytesPerBlock);
        Assert.Equal(ImageUsageFlags.StorageBit, storage.Request.View.Usage);
    }

    [Fact]
    public void Texture_StorageViewOfAnSrgbImageUsesTheLinearFormat()
    {
        var words = RegisterWords.Texture(Base, GuestPixelFormat.Bits8_8_8_8Srgb, 64, 64);
        var resolution = ImageRequestBuilders.Texture(words, Sampled2D with { Storage = true });

        Assert.Equal(ImageRole.StorageImage, resolution.Request.Role);
        Assert.Equal(Format.R8G8B8A8Srgb, resolution.Request.Description.PixelFormat);
        Assert.Equal(Format.R8G8B8A8Unorm, resolution.Request.View.Format);
        Assert.Equal(ImageUsageFlags.StorageBit, resolution.Request.View.Usage);
        Assert.Equal(Format.R8G8B8A8Srgb, resolution.ViewFormat);
    }

    [Fact]
    public void Texture_RejectsAnInvertedMipWindow()
    {
        using var fatal = new FatalScope();
        var words = RegisterWords.Texture(Base, GuestPixelFormat.Bits8_8_8_8UNorm, 64, 64, baseLevel: 2, lastLevel: 1, maxMip: 2);
        Assert.Throws<SchedulerFatalException>(() => ImageRequestBuilders.Texture(words, Sampled2D));
        Assert.Contains("baseLevel=2", Assert.Single(fatal.Messages));
    }

    [Fact]
    public void DepthTarget_ResolvesTheDepthOnlyAttachment()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        var resolution = ImageRequestBuilders.DepthTarget(RegisterWords.Depth(Base, 64, 64, depthClear: true), _vulkan.DeviceInfo);

        Assert.NotNull(resolution);
        var value = resolution.Value;
        Assert.Equal(Format.D32Sfloat, value.Format);
        Assert.Equal(64u, value.Width);
        Assert.Equal(64u, value.Height);
        Assert.Equal(1u, value.Samples);
        Assert.False(value.HasStencil);
        Assert.False(value.HasHtile);
        Assert.Equal(Base, value.DepthAddress);
        Assert.True(value.DepthSize > 0);
        Assert.Equal(0UL, value.StencilSize);
        Assert.True(value.DepthClearEnabled);
        Assert.False(value.StencilClearEnabled);
        var request = value.Request;
        Assert.Equal(ImageRole.DepthTarget, request.Role);
        Assert.Equal(new GuestSpanCheck(Base, value.DepthSize), new GuestSpanCheck(request.Description.Data.Address, request.Description.Data.Size));
        Assert.Equal(GuestTileMode.Depth, request.Description.TileMode);
        Assert.Equal(value.DepthSize, request.Description.MipLayout[0].Size);
        Assert.Equal(ImageAspectFlags.DepthBit, request.View.Aspect);
        Assert.Equal(ImageUsageFlags.DepthStencilAttachmentBit, request.View.Usage);
    }

    [Fact]
    public void DepthTarget_WithStencilSelectsACombinedFormat()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        var words = RegisterWords.Depth(Base, 64, 64, stencilBase: Base + 0x80000);
        var resolution = ImageRequestBuilders.DepthTarget(words, _vulkan.DeviceInfo);

        Assert.NotNull(resolution);
        var value = resolution.Value;
        Assert.Equal(Format.D32SfloatS8Uint, value.Format);
        Assert.True(value.HasStencil);
        Assert.Equal(Base + 0x80000, value.StencilAddress);
        Assert.True(value.StencilSize > 0);
        Assert.Equal(value.StencilSize, value.Request.Description.Stencil.Size);
        Assert.Equal(ImageAspectFlags.DepthBit | ImageAspectFlags.StencilBit, value.Request.View.Aspect);
        Assert.False(value.StencilClearEnabled);
    }

    [Fact]
    public void DepthTarget_StencilIsCompressedOnlyWithHtileBacking()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        const ulong stencilBase = Base + 0x80000;
        const ulong htileBase = Base + 0x100000;
        var words = RegisterWords.Depth(Base, 64, 64, stencilBase: stencilBase) with
        {
            ZInfo = (uint)GuestDepthFormat.Z32Float | (1u << 29),
            StencilInfo = 0x00100981,
            HtileBase = htileBase,
        };

        var resolution = ImageRequestBuilders.DepthTarget(words, _vulkan.DeviceInfo);

        Assert.NotNull(resolution);
        var value = resolution.Value;
        Assert.True(value.HasStencil);
        Assert.True(value.HasHtile);
        Assert.Equal(MetadataKind.Htile, value.Request.Description.Metadata.Kind);
        Assert.Equal(htileBase, value.Request.Description.Metadata.Range.Address);
        Assert.True(value.Request.Description.Metadata.StencilCompressed);

        using var fatal = new FatalScope();
        var offset = words with { HtileBase = htileBase + 0x4000 };
        Assert.Throws<SchedulerFatalException>(() => ImageRequestBuilders.DepthTarget(offset, _vulkan.DeviceInfo));
        var translated = ImageRequestBuilders.DepthTarget(offset with { HtileAlignment = 256 }, _vulkan.DeviceInfo);
        Assert.Equal(offset.HtileBase, translated!.Value.Request.Description.Metadata.Range.Address);

        var missingHtile = words with { ZInfo = (uint)GuestDepthFormat.Z32Float, HtileBase = 0 };
        var uncompressed = ImageRequestBuilders.DepthTarget(missingHtile, _vulkan.DeviceInfo);

        Assert.NotNull(uncompressed);
        Assert.True(uncompressed.Value.HasStencil);
        Assert.False(uncompressed.Value.HasHtile);
        Assert.False(uncompressed.Value.Request.Description.Metadata.StencilCompressed);
    }

    [Fact]
    public void DepthTarget_ExpClearAccelerationLeavesTheAttachmentUnchanged()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var fatal = new FatalScope();
        var plain = RegisterWords.Depth(Base, 64, 64, stencilBase: Base + 0x80000) with
        {
            ZInfo = (uint)GuestDepthFormat.Z32Float | (1u << 29),
            StencilInfo = 0x00100981,
            HtileBase = Base + 0x100000,
        };
        var expClear = plain with { ZInfo = plain.ZInfo | (1u << 27), StencilInfo = plain.StencilInfo | (1u << 27) };

        var expected = ImageRequestBuilders.DepthTarget(plain, _vulkan.DeviceInfo);
        var actual = ImageRequestBuilders.DepthTarget(expClear, _vulkan.DeviceInfo);

        Assert.NotNull(expected);
        Assert.NotNull(actual);
        Assert.Equal(expected.Value.Format, actual.Value.Format);
        Assert.Equal(expected.Value.HasHtile, actual.Value.HasHtile);
        Assert.Equal(expected.Value.DepthSize, actual.Value.DepthSize);
        Assert.Equal(expected.Value.StencilSize, actual.Value.StencilSize);
        Assert.Equal(expected.Value.HtileSize, actual.Value.HtileSize);
        Assert.Empty(fatal.Messages);
    }

    [Fact]
    public void DepthTarget_NoAttachmentWhenNothingIsActive()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        Assert.Null(ImageRequestBuilders.DepthTarget(RegisterWords.Depth(Base, 64, 64, depthTest: false, depthWrite: false), _vulkan.DeviceInfo));
        var unbound = new DepthTargetWords(0, 0, 0, 0, false, 0, 0, 2, 0, 0, 0, 0, 0);
        Assert.Null(ImageRequestBuilders.DepthTarget(unbound, _vulkan.DeviceInfo));
    }

    [Theory]
    [InlineData(0UL, 0u)]
    [InlineData(Base, 0x003F003Fu)]
    public void DepthTarget_InvalidFormatsLeaveTheAttachmentUnbound(ulong address, uint size)
    {
        using var fatal = new FatalScope();
        var words = new DepthTargetWords(0x80000180, 0x20000180, 0x03000000, size, true, 0, 0, 2,
            address, address, address, address, 0);

        Assert.Null(ImageRequestBuilders.DepthTarget(in words, null!));
    }

    [Fact]
    public void DepthTarget_RejectsAMissingDepthBase()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var fatal = new FatalScope();
        Assert.Throws<SchedulerFatalException>(() => ImageRequestBuilders.DepthTarget(RegisterWords.Depth(0, 64, 64), _vulkan.DeviceInfo));
        Assert.Contains("read=0x0000000000000000", Assert.Single(fatal.Messages));
    }

    [Fact]
    public void DisplaySurface_FromRegisteredAttributes()
    {
        var surface = new DisplaySurfaceWords(Base, 0, 0x8000000022000000, 1920, 1080, 0, 0, 0, 0, false);
        var request = ImageRequestBuilders.DisplaySurface(surface);

        Assert.Equal(ImageRole.DisplaySurface, request.Role);
        Assert.Equal(Base, request.Description.Data.Address);
        Assert.Equal(request.Description.MipLayout[0].Size, request.Description.Data.Size);
        Assert.Equal(Format.R8G8B8A8Srgb, request.Description.PixelFormat);
        Assert.Equal(GuestPixelFormat.Bits8_8_8_8Srgb, request.Description.GuestFormat);
        Assert.Equal(new Extent3D(1920, 1080, 1), request.Description.Extent);
        Assert.Equal(GuestTileMode.RenderTarget, request.Description.TileMode);
        Assert.Equal(4u, request.Description.BytesPerBlock);
        Assert.Equal(MetadataKind.None, request.Description.Metadata.Kind);
        Assert.Equal(ImageViewType.Type2D, request.View.Type);
        Assert.Equal(ImageUsageFlags.TransferSrcBit, request.View.Usage);
    }

    [Theory]
    [InlineData(0x8100070422000000UL, Format.A2B10G10R10UnormPack32, 8UL)]
    [InlineData(0x8100070400000000UL, Format.A2R10G10B10UnormPack32, 40UL)]
    [InlineData(0x8100000622000000UL, Format.A2B10G10R10UnormPack32, 32UL)]
    [InlineData(0x8100000600000000UL, Format.A2R10G10B10UnormPack32, 0UL)]
    public void DisplaySurface_Packed10BitFormatsPreserveEncodedValues(ulong pixelFormat, Format expectedFormat, ulong option)
    {
        var surface = new DisplaySurfaceWords(Base, 0, pixelFormat, 3840, 2160, 0, option, 0, 0, false);
        var request = ImageRequestBuilders.DisplaySurface(surface);
        Assert.Equal(expectedFormat, request.Description.PixelFormat);
        Assert.Equal(GuestPixelFormat.Bits10_10_10_2UNorm, request.Description.GuestFormat);
        Assert.Equal(4u, request.Description.BytesPerBlock);
        Assert.Equal(expectedFormat, request.View.Format);
        Assert.True(DisplayFormatRule.Supports(request.Description));
    }

    [Fact]
    public void DisplaySurface_RejectsUnsupportedAttributes()
    {
        using var fatal = new FatalScope();
        Assert.Throws<SchedulerFatalException>(() => ImageRequestBuilders.DisplaySurface(new DisplaySurfaceWords(Base, 0, 0x8000000022000000, 1920, 1080, 1, 0, 0, 0, false)));
        Assert.Throws<SchedulerFatalException>(() => ImageRequestBuilders.DisplaySurface(new DisplaySurfaceWords(Base, 0, 0x1234, 1920, 1080, 0, 0, 0, 0, false)));
        Assert.Throws<SchedulerFatalException>(() => ImageRequestBuilders.DisplaySurface(new DisplaySurfaceWords(Base, 0, 0x8000000022000000, 0, 1080, 0, 0, 0, 0, false)));
        Assert.Throws<SchedulerFatalException>(() => ImageRequestBuilders.DisplaySurface(new DisplaySurfaceWords(Base, 0, 0x8100070422000000, 1920, 1080, 0, 1, 0, 0, false)));
        Assert.Equal(4, fatal.Messages.Count);
    }

    private readonly record struct GuestSpanCheck(ulong Address, ulong Size);
}
