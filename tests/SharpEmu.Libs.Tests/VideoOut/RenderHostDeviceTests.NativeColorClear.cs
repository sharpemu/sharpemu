// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.Images;
using Silk.NET.Vulkan;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;

namespace SharpEmu.Libs.Tests.VideoOut;

public sealed unsafe partial class RenderHostDeviceTests
{
    [Theory]
    [InlineData(GuestDepthFormat.Z16)]
    [InlineData(GuestDepthFormat.Z32Float)]
    public void DepthOnlyAttachmentKeepsACombinedImageWhenItsDepthFormatMatches(GuestDepthFormat depthFormat)
    {
        if (!Ready()) return;
        using var presenter = new PresenterUnderTest(_vulkan);
        presenter.LoadRenderingCommands();
        var harness = presenter.Harness;
        var address = harness.MapBacked(0x20000, ReadWrite);
        var rule = DepthFormatRule.Find(depthFormat)!;
        var combinedFormat = rule.StencilAttachmentFormats.First(format => format != Format.Undefined &&
            harness.Vulkan.DeviceInfo.TryGetImageFormatProperties(format, ImageType.Type2D, ImageTiling.Optimal,
                ImageRequestBuilders.DepthTargetUsage, 0, out var props) && (props.SampleCounts & SampleCountFlags.Count1Bit) != 0);
        var depth = AsDepthTarget(LinearRequest(address, 4 * rule.BytesPerElement, rule.DepthAttachmentFormat, rule.GuestFormat,
            GuestImageType.Color2D, new Extent3D(4, 1, 1), 1, rule.BytesPerElement, 1), rule.DepthAttachmentFormat);
        var combined = depth;
        combined.Description.Stencil = new GuestSpan(address + 0x10000, 4);
        combined.Description.PixelFormat = combinedFormat;
        combined.View = combined.View with { Format = combinedFormat, Aspect = ImageAspectFlags.DepthBit | ImageAspectFlags.StencilBit };
        var originalDepth = depthFormat == GuestDepthFormat.Z16
            ? Bytes((ushort)0, (ushort)1, (ushort)0x8000, ushort.MaxValue)
            : Bytes(0f, 0.125f, 0.5f, 1f);
        harness.Write(address, originalDepth);
        harness.Write(address + 0x10000, [11, 22, 33, 44]);
        var first = harness.Acquire(ref combined);
        presenter.Run(() =>
        {
            var owner = harness.Image(first);
            var cmd = new CommandBuffer(harness.Scheduler.Current.Handle);
            owner.Transition(AccessFlags.TransferWriteBit, null, cmd);
            var range = new ImageSubresourceRange(ImageAspectFlags.StencilBit, 0, 1, 0, 1);
            var clear = new ClearDepthStencilValue(0, 0xA7);
            _vulkan.Vk.CmdClearDepthStencilImage(cmd, owner.Backing.Handle, ImageLayout.General, &clear, 1, &range);
        });
        harness.MarkGpuWritten(first);
        var shares = DepthFormatRule.AspectTransferFormat(combinedFormat) == rule.DepthAttachmentFormat;
        var extent = new Extent2D(4, 1);
        var only = presenter.Run(() => presenter.RenderHost.FindAttachment(ref depth, ref extent, exactFormat: false));
        Assert.Equal(shares, first == only);
        Assert.Equal(originalDepth, harness.ReadImageBytes(harness.Image(only), ImageAspectFlags.DepthBit));
        presenter.Run(() =>
        {
            var view = harness.Images.AcquireDepthTargetView(only, depth);
            var image = harness.Image(only);
            Assert.Equal(image.Backing.Format, depth.View.Format);
            Assert.Equal(ImageAspectFlags.DepthBit, depth.View.Aspect);
            var cmd = new CommandBuffer(harness.Scheduler.Current.Handle);
            image.Transition(AccessFlags.DepthStencilAttachmentWriteBit, null, cmd);
            var attachment = new RenderingAttachmentInfo { SType = StructureType.RenderingAttachmentInfo, ImageView = view,
                ImageLayout = ImageLayout.General, LoadOp = AttachmentLoadOp.Clear, StoreOp = AttachmentStoreOp.Store,
                ClearValue = new ClearValue { DepthStencil = new ClearDepthStencilValue(1, 0) } };
            var rendering = new RenderingInfo { SType = StructureType.RenderingInfo, RenderArea = new(default, extent),
                LayerCount = 1, PDepthAttachment = &attachment };
            _vulkan.Vk.CmdBeginRendering(cmd, &rendering);
            _vulkan.Vk.CmdEndRendering(cmd);
        });
        harness.MarkGpuWritten(only);
        var depthBytes = harness.ReadImageBytes(harness.Image(only), ImageAspectFlags.DepthBit);
        Assert.Equal(depthFormat == GuestDepthFormat.Z16 ? Enumerable.Repeat((byte)255, 8).ToArray() : Bytes(1f, 1f, 1f, 1f), depthBytes);
        var again = harness.Acquire(ref combined);
        if (shares) Assert.Equal(first, again);
        var restored = harness.ReadImageBytes(harness.Image(again), ImageAspectFlags.DepthBit);
        if (combinedFormat == Format.D24UnormS8Uint)
            for (var i = 0; i < 4; i++) Assert.Equal(0xffffffu, BitConverter.ToUInt32(restored, 4 * i) & 0xffffff);
        else
            Assert.Equal(combinedFormat == Format.D16UnormS8Uint ? Enumerable.Repeat((byte)255, 8).ToArray() : Bytes(1f, 1f, 1f, 1f), restored);
        Assert.Equal(new byte[] { 0xA7, 0xA7, 0xA7, 0xA7 }, harness.ReadImageBytes(harness.Image(again), ImageAspectFlags.StencilBit)[..4]);
        Console.WriteLine($"Guest {depthFormat}: combined {combinedFormat}, depth-only {depth.View.Format}, shared {shares}");
        harness.Shutdown();
    }

    [Fact]
    public void VolumeAttachmentClipsRenderingToTheRemainingSlicesAndBackingExtent()
    {
        if (!Ready()) return;
        using var presenter = new PresenterUnderTest(_vulkan);
        presenter.LoadRenderingCommands();
        var harness = presenter.Harness;
        var address = harness.MapBacked(0x10000, ReadWrite);
        var request = AsColorTarget(LinearRequest(address, 3 * 256, Format.R32Uint, GuestPixelFormat.Bits32UInt,
            GuestImageType.Color3D, new Extent3D(4, 2, 3), 1, 4, 1));
        request.View = request.View with { Type = ImageViewType.Type2DArray, BaseLayer = 1, LayerCount = 3 };
        var image = presenter.Run(() =>
        {
            var extent = new Extent2D(6, 4);
            var id = presenter.RenderHost.FindAttachment(ref request, ref extent, exactFormat: false);
            Assert.Equal((4u, 2u, 2u), (extent.Width, extent.Height, request.View.LayerCount));
            var view = harness.Images.AcquireColorTargetView(id, request);
            var owner = harness.Images.GetImage(id);
            var cmd = new CommandBuffer(harness.Scheduler.Current.Handle);
            owner.Transition(AccessFlags.ColorAttachmentWriteBit, null, cmd);
            var color = new RenderingAttachmentInfo { SType = StructureType.RenderingAttachmentInfo, ImageView = view,
                ImageLayout = ImageLayout.General, LoadOp = AttachmentLoadOp.Clear, StoreOp = AttachmentStoreOp.Store,
                ClearValue = new ClearValue { Color = new ClearColorValue { Uint32_0 = 123 } } };
            var rendering = new RenderingInfo { SType = StructureType.RenderingInfo, RenderArea = new(default, extent),
                LayerCount = request.View.LayerCount, ColorAttachmentCount = 1, PColorAttachments = &color };
            _vulkan.Vk.CmdBeginRendering(cmd, &rendering);
            _vulkan.Vk.CmdEndRendering(cmd);
            return owner;
        });
        var data = harness.ReadImageBytes(image);
        for (var i = 0; i < 24; i++)
            Assert.Equal(i < 8 ? 0u : 123u, BitConverter.ToUInt32(data, i * 4));
        harness.Shutdown();
    }

    [Fact]
    public void NativeColorClear_FindImageConsumesCompletedGpuMetadata()
    {
        if (!Ready()) return;
        using var presenter = new PresenterUnderTest(_vulkan);
        presenter.LoadRenderingCommands();
        var harness = presenter.Harness;
        var address = harness.MapBacked(0x20000, ReadWrite);
        var metadataAddress = address + 0x10000;
        harness.Write(address, Bytes((ushort)0, (ushort)0, (ushort)0, (ushort)0));
        harness.Write(metadataAddress, Enumerable.Repeat((byte)0xff, 4096).ToArray());
        var request = AsColorTarget(LinearRequest(address, 256, Format.R16G16B16A16Sfloat,
            GuestPixelFormat.Bits16_16_16_16Float, GuestImageType.Color2D, new Extent3D(1, 1, 1), 1, 8, 1));
        request.Description.Metadata.Kind = MetadataKind.Dcc;
        request.Description.Metadata.Range = new GuestSpan(metadataAddress, 4096);
        request.Description.Metadata.NativeColorClear = true;
        var image = presenter.Run(() =>
        {
            var (buffer, offset) = harness.Cache.ObtainBuffer(metadataAddress, 4096, isWritten: true);
            buffer.Fill(offset, 4096, 0x40404040);
            var identifier = presenter.RenderHost.FindImage(ref request, exactFormat: false);
            harness.Images.AcquireColorTargetView(identifier, request);
            return harness.Images.GetImage(identifier);
        });
        Assert.Equal(Bytes((ushort)0, (ushort)0, (ushort)0, (ushort)0x3c00), harness.ReadImageBytes(image));
        Assert.Equal(uint.MaxValue, harness.ReadUInt32(metadataAddress));
        harness.Shutdown();
    }
}
