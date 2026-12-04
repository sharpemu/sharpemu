// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later


using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.VideoOut;
using SharpEmu.ShaderCompiler;
using Silk.NET.Vulkan;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.Images;

public sealed class PackedColorOutputTests
{
    [Theory]
    [InlineData(ChannelLayout.Bits4_4_4_4, ChannelType.UNorm, ChannelOrder.Alternate, Format.R4G4B4A4UnormPack16)]
    [InlineData(ChannelLayout.Bits1_5_5_5, ChannelType.UNorm, ChannelOrder.Standard, Format.R5G5B5A1UnormPack16)]
    public void PackedTargetHasFloatExportAndTransferEncoding(ChannelLayout layout, ChannelType type, ChannelOrder order, Format format)
    {
        Assert.True(VulkanVideoPresenter.TryDecodeRenderTargetFormat((uint)layout, (uint)type, (uint)order, out var output));
        Assert.Equal(Gen5PixelOutputKind.Float, output.OutputKind);
        var transfer = TextureTransferLayout.RenderTargetFormat(layout, type, order);
        Assert.Equal(format, transfer.HostFormat);
        Assert.Equal(transfer.ExportMapping.Packed, output.ExportMapping.Packed);
    }
}
