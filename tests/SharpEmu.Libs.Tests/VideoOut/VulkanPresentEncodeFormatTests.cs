// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.VideoOut;
using Silk.NET.Vulkan;
using Xunit;

namespace SharpEmu.Libs.Tests.VideoOut;

public sealed class VulkanPresentEncodeFormatTests
{
    [Fact]
    public void UnsignedByteTargetUsesUnsignedPixelOutput()
    {
        Assert.True(VulkanVideoPresenter.TryDecodeRenderTargetFormat(1, 4, 0, out var decoded));
        Assert.Equal(Format.R8Uint, decoded.Format);
        Assert.Equal(SharpEmu.ShaderCompiler.Gen5PixelOutputKind.Uint, decoded.OutputKind);
    }

    [Fact]
    public void UnsignedRgba32TargetUsesUnsignedPixelOutput()
    {
        Assert.True(VulkanVideoPresenter.TryDecodeRenderTargetFormat(14, 4, 0, out var decoded));
        Assert.Equal(Format.R32G32B32A32Uint, decoded.Format);
        Assert.Equal(SharpEmu.ShaderCompiler.Gen5PixelOutputKind.Uint, decoded.OutputKind);
        Assert.True(decoded.ExportMapping.IsIdentity);
    }

    [Theory]
    [InlineData(13u, 4u, Format.R32G32B32A32Uint, SharpEmu.ShaderCompiler.Gen5PixelOutputKind.Uint)]
    [InlineData(14u, 4u, Format.R32G32B32A32Uint, SharpEmu.ShaderCompiler.Gen5PixelOutputKind.Uint)]
    [InlineData(13u, 5u, Format.R32G32B32A32Sint, SharpEmu.ShaderCompiler.Gen5PixelOutputKind.Sint)]
    [InlineData(14u, 5u, Format.R32G32B32A32Sint, SharpEmu.ShaderCompiler.Gen5PixelOutputKind.Sint)]
    [InlineData(14u, 7u, Format.R32G32B32A32Sfloat, SharpEmu.ShaderCompiler.Gen5PixelOutputKind.Float)]
    // A game can bind an 8-bit sRGB colour target (slot 5, data format 1, number type 6).
    [InlineData(1u, 6u, Format.R8Unorm, SharpEmu.ShaderCompiler.Gen5PixelOutputKind.Float)]
    [InlineData(1u, 9u, Format.R8Unorm, SharpEmu.ShaderCompiler.Gen5PixelOutputKind.Float)]
    [InlineData(3u, 6u, Format.R8G8Unorm, SharpEmu.ShaderCompiler.Gen5PixelOutputKind.Float)]
    public void FullWidthTargetsFollowTheirNumberType(
        uint dataFormat,
        uint numberType,
        Format expectedFormat,
        SharpEmu.ShaderCompiler.Gen5PixelOutputKind expectedKind)
    {
        Assert.True(VulkanVideoPresenter.TryDecodeRenderTargetFormat(dataFormat, numberType, 0, out var decoded));
        Assert.Equal(expectedFormat, decoded.Format);
        Assert.Equal(expectedKind, decoded.OutputKind);
    }

    [Theory]
    [InlineData(Format.B8G8R8A8Srgb, Format.B8G8R8A8Unorm)]
    [InlineData(Format.R8G8B8A8Srgb, Format.R8G8B8A8Unorm)]
    [InlineData(Format.B8G8R8A8Unorm, Format.B8G8R8A8Unorm)]
    [InlineData(Format.R8G8B8A8Unorm, Format.R8G8B8A8Unorm)]
    [InlineData(Format.R16G16B16A16Sfloat, Format.R16G16B16A16Sfloat)]
    [InlineData(Format.R32G32B32A32Sfloat, Format.R32G32B32A32Sfloat)]
    public void PresentationSnapshotPreservesEncodedBytes(Format sourceFormat, Format expected)
    {
        Assert.Equal(expected, VulkanVideoPresenter.GetPresentationSnapshotFormat(sourceFormat));
    }

    [Theory]
    // A compute pass last wrote the display buffer through an integer view.
    [InlineData(Format.R8G8B8A8Srgb, Format.R8G8B8A8Uint, Format.R8G8B8A8Unorm)]
    [InlineData(Format.B8G8R8A8Srgb, Format.R8G8B8A8Uint, Format.B8G8R8A8Unorm)]
    [InlineData(Format.A2B10G10R10UnormPack32, Format.R32Uint, Format.A2B10G10R10UnormPack32)]
    [InlineData(Format.R16G16B16A16Sfloat, Format.R16G16B16A16Uint, Format.R16G16B16A16Sfloat)]
    // The cached image already matches the registered format.
    [InlineData(Format.R8G8B8A8Srgb, Format.R8G8B8A8Srgb, Format.R8G8B8A8Unorm)]
    // Texel sizes differ, so the bytes cannot be reinterpreted by a copy.
    [InlineData(Format.R8G8B8A8Srgb, Format.R16G16B16A16Sfloat, Format.R16G16B16A16Sfloat)]
    public void FlipSnapshotUsesTheRegisteredDisplayFormat(Format declaredFormat, Format backingFormat, Format expected)
    {
        Assert.Equal(expected, VulkanVideoPresenter.GetFlipSnapshotFormat(declaredFormat, backingFormat));
    }

    [Theory]
    [InlineData(false, false, PipelineStageFlags.TransferBit)]
    [InlineData(false, true, PipelineStageFlags.TransferBit)]
    [InlineData(true, false, PipelineStageFlags.TopOfPipeBit)]
    [InlineData(true, true, PipelineStageFlags.FragmentShaderBit)]
    public void UploadSourceStageMatchesOutputModeAndImageState(
        bool isHdrOutput, bool isImageInitialized, PipelineStageFlags expected)
    {
        Assert.Equal(expected, VulkanVideoPresenter.GetPresentationUploadSourceStage(isHdrOutput, isImageInitialized));
    }

    [Theory]
    [InlineData(Format.B8G8R8A8Unorm, Format.B8G8R8A8Srgb)]
    [InlineData(Format.R8G8B8A8Unorm, Format.R8G8B8A8Srgb)]
    public void UnormSwapchainFormatsHaveSrgbCounterparts(
        Format swapchainFormat,
        Format expected)
    {
        Assert.Equal(
            expected,
            VulkanVideoPresenter.GetSrgbCounterpart(swapchainFormat));
    }

    [Theory]
    // Already-sRGB swapchains encode on store; the direct blit stays.
    [InlineData(Format.B8G8R8A8Srgb)]
    [InlineData(Format.R8G8B8A8Srgb)]
    // No same-class sRGB counterpart exists; the raw blit must remain.
    [InlineData(Format.A2B10G10R10UnormPack32)]
    [InlineData(Format.R16G16B16A16Sfloat)]
    [InlineData(Format.R5G6B5UnormPack16)]
    [InlineData(Format.Undefined)]
    public void OtherSwapchainFormatsKeepTheDirectBlit(Format swapchainFormat)
    {
        Assert.Equal(
            Format.Undefined,
            VulkanVideoPresenter.GetSrgbCounterpart(swapchainFormat));
    }

    [Theory]
    [InlineData(Format.R16G16B16A16Sfloat)]
    [InlineData(Format.R32G32B32A32Sfloat)]
    public void FloatFlipSourcesNeedLinearToSrgbEncode(Format sourceFormat)
    {
        Assert.True(VulkanVideoPresenter.IsLinearFloatPresentSource(sourceFormat));
    }

    [Theory]
    [InlineData(Format.B8G8R8A8Unorm)]
    [InlineData(Format.R8G8B8A8Unorm)]
    [InlineData(Format.B8G8R8A8Srgb)]
    [InlineData(Format.A2B10G10R10UnormPack32)]
    [InlineData(Format.B10G11R11UfloatPack32)]
    [InlineData(Format.Undefined)]
    public void NonFloatFlipSourcesDoNotNeedLinearFloatEncoding(Format sourceFormat)
    {
        Assert.False(VulkanVideoPresenter.IsLinearFloatPresentSource(sourceFormat));
    }

    [Theory]
    [InlineData(Format.B8G8R8A8Srgb, Format.B8G8R8A8Unorm)]
    [InlineData(Format.R8G8B8A8Srgb, Format.R8G8B8A8Unorm)]
    public void MatchingSrgbAndUnormLayoutsCanPreserveEncodedBytes(
        Format sourceFormat,
        Format swapchainFormat)
    {
        Assert.True(
            VulkanVideoPresenter.CanCopyEncodedSrgbPresentSource(
                sourceFormat,
                swapchainFormat));
    }

    [Theory]
    [InlineData(Format.B8G8R8A8Srgb, Format.R8G8B8A8Unorm)]
    [InlineData(Format.R8G8B8A8Srgb, Format.B8G8R8A8Unorm)]
    [InlineData(Format.B8G8R8A8Unorm, Format.B8G8R8A8Unorm)]
    [InlineData(Format.R16G16B16A16Sfloat, Format.B8G8R8A8Unorm)]
    [InlineData(Format.B8G8R8A8Srgb, Format.B8G8R8A8Srgb)]
    public void OtherPresentFormatPairsNeedTheirExistingPath(
        Format sourceFormat,
        Format swapchainFormat)
    {
        Assert.False(
            VulkanVideoPresenter.CanCopyEncodedSrgbPresentSource(
                sourceFormat,
                swapchainFormat));
    }

    // GTA V Enhanced early G-buffer color targets observed as COMPAT failures
    // when missing from TryDecodeRenderTargetFormat (format=2 / format=11).
    [Theory]
    [InlineData(2u, 0u, Format.R16Unorm)]
    [InlineData(2u, 4u, Format.R16Uint)]
    [InlineData(2u, 7u, Format.R16Sfloat)]
    [InlineData(11u, 4u, Format.R32G32Uint)]
    [InlineData(11u, 5u, Format.R32G32Sint)]
    [InlineData(11u, 7u, Format.R32G32Sfloat)]
    public void TryDecodeRenderTargetFormat_DecodesGen5R16AndRg32(
        uint dataFormat,
        uint numberType,
        Format expected)
    {
        Assert.True(
            VulkanVideoPresenter.TryDecodeRenderTargetFormat(
                dataFormat,
                numberType,
                out var decoded));
        Assert.Equal(expected, decoded.Format);
    }

    [Theory]
    [InlineData(0u, Format.R8G8B8A8Unorm, 0xE4)]
    [InlineData(1u, Format.B8G8R8A8Unorm, 0xE4)]
    [InlineData(2u, Format.R8G8B8A8Unorm, 0x1B)]
    [InlineData(3u, Format.R8G8B8A8Unorm, 0x93)]
    public void TryDecodeRenderTargetFormat_MapsRgba8ComponentSwap(
        uint componentSwap,
        Format expectedFormat,
        byte expectedMapping)
    {
        Assert.True(
            VulkanVideoPresenter.TryDecodeRenderTargetFormat(
                dataFormat: 10,
                numberType: 0,
                componentSwap,
                out var decoded));

        Assert.Equal(expectedFormat, decoded.Format);
        Assert.Equal(expectedMapping, decoded.ExportMapping.Packed);
    }

    [Theory]
    [InlineData(6u, 0u, Format.R8G8B8A8Srgb)]
    [InlineData(6u, 1u, Format.B8G8R8A8Srgb)]
    // Keep the texture NUMBER_FORMAT value as a compatibility input.
    [InlineData(9u, 0u, Format.R8G8B8A8Srgb)]
    [InlineData(9u, 1u, Format.B8G8R8A8Srgb)]
    public void TryDecodeRenderTargetFormat_DecodesCbSrgbNumberType(
        uint numberType,
        uint componentSwap,
        Format expectedFormat)
    {
        Assert.True(
            VulkanVideoPresenter.TryDecodeRenderTargetFormat(
                dataFormat: 10,
                numberType,
                componentSwap,
                out var decoded));

        Assert.Equal(expectedFormat, decoded.Format);
        Assert.True(decoded.ExportMapping.IsIdentity);
    }

    [Theory]
    [InlineData(0u, Format.A2B10G10R10UnormPack32)]
    [InlineData(1u, Format.A2R10G10B10UnormPack32)]
    public void TryDecodeRenderTargetFormat_SelectsRgb10HostOrder(
        uint componentSwap,
        Format expectedFormat)
    {
        Assert.True(
            VulkanVideoPresenter.TryDecodeRenderTargetFormat(
                dataFormat: 9,
                numberType: 0,
                componentSwap,
                out var decoded));

        Assert.Equal(expectedFormat, decoded.Format);
        Assert.True(decoded.ExportMapping.IsIdentity);
    }

    // Narrow and signed-normalized targets: the pixel output kind must follow the number type.
    [Theory]
    [InlineData(1u, 1u, Format.R8SNorm, SharpEmu.ShaderCompiler.Gen5PixelOutputKind.Float)]
    [InlineData(1u, 5u, Format.R8Sint, SharpEmu.ShaderCompiler.Gen5PixelOutputKind.Sint)]
    [InlineData(1u, 6u, Format.R8Unorm, SharpEmu.ShaderCompiler.Gen5PixelOutputKind.Float)]
    [InlineData(1u, 9u, Format.R8Unorm, SharpEmu.ShaderCompiler.Gen5PixelOutputKind.Float)]
    [InlineData(3u, 1u, Format.R8G8SNorm, SharpEmu.ShaderCompiler.Gen5PixelOutputKind.Float)]
    [InlineData(3u, 4u, Format.R8G8Uint, SharpEmu.ShaderCompiler.Gen5PixelOutputKind.Uint)]
    [InlineData(3u, 5u, Format.R8G8Sint, SharpEmu.ShaderCompiler.Gen5PixelOutputKind.Sint)]
    [InlineData(3u, 6u, Format.R8G8Unorm, SharpEmu.ShaderCompiler.Gen5PixelOutputKind.Float)]
    [InlineData(5u, 1u, Format.R16G16SNorm, SharpEmu.ShaderCompiler.Gen5PixelOutputKind.Float)]
    [InlineData(10u, 1u, Format.R8G8B8A8SNorm, SharpEmu.ShaderCompiler.Gen5PixelOutputKind.Float)]
    [InlineData(12u, 1u, Format.R16G16B16A16SNorm, SharpEmu.ShaderCompiler.Gen5PixelOutputKind.Float)]
    [InlineData(6u, 0u, Format.B10G11R11UfloatPack32, SharpEmu.ShaderCompiler.Gen5PixelOutputKind.Float)]
    public void TryDecodeRenderTargetFormat_DecodesNarrowAndSignedTargets(
        uint dataFormat,
        uint numberType,
        Format expected,
        SharpEmu.ShaderCompiler.Gen5PixelOutputKind expectedKind)
    {
        Assert.True(VulkanVideoPresenter.TryDecodeRenderTargetFormat(dataFormat, numberType, 0, out var decoded));

        Assert.Equal(expected, decoded.Format);
        Assert.Equal(expectedKind, decoded.OutputKind);
    }

    [Fact]
    public void TryDecodeRenderTargetFormat_RejectsInvalidComponentSwap()
    {
        Assert.False(
            VulkanVideoPresenter.TryDecodeRenderTargetFormat(
                dataFormat: 10,
                numberType: 0,
                componentSwap: 4,
                out _));
    }
}
