// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Buffers;
using Silk.NET.Vulkan;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;

namespace SharpEmu.Libs.Tests.Gpu.Images;

public sealed partial class GuestImageCacheTests
{
    [Fact]
    public unsafe void ABoundedFillUnderAFormattedWindowClearsTheImageItCoversAndLeavesTheImageOutsideIt()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(4 * RowsBlockBytes, ReadWrite);
        harness.Write(address, new byte[4 * RowsBlockBytes]);
        var ids = new SharpEmu.Libs.Gpu.Buffers.ResourceSlotIdentifier[2];
        var requests = new ImageRequest[2];
        for (var index = 0; index < 2; index++)
        {
            requests[index] = LinearRequest(address + (ulong)index * 2 * RowsBlockBytes, RowsBlockBytes, Format.R32Uint, GuestPixelFormat.Bits32UInt,
                GuestImageType.Color2D, new Extent3D(128, 128, 1), 1, 4, 1);
            requests[index].Description.TileMode = GuestTileMode.RenderTarget;
            ids[index] = harness.Acquire(ref requests[index]);
            var image = harness.Image(ids[index]);
            harness.Worker.Run(() =>
            {
                var command = new CommandBuffer(harness.Scheduler.Current.Handle);
                image.Transition(AccessFlags.TransferWriteBit, null, command);
                var clear = new ClearColorValue { Uint32_0 = 0x77777777 };
                var range = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1);
                harness.Vulkan.Vk.CmdClearColorImage(command, image.Backing.Handle, ImageLayout.General, &clear, 1, &range);
            });
            harness.MarkGpuWritten(ids[index]);
        }

        const ulong windowSize = 4 * RowsBlockBytes;
        const ulong writtenSize = RowsBlockBytes + 0x1000;
        var cleared = 0;
        harness.Worker.Run(() =>
        {
            using var scope = new FormattedWriteExact.DispatchScope(1, 1, 1, 1, true, address, writtenSize);
            using var dense = GuestImageCache.DenseWrite(address, writtenSize);
            var (clippedAddress, clippedSize) = (address, windowSize);
            Assert.True(harness.Images.ClipBoundedWrite(ref clippedAddress, ref clippedSize, publishing: true));
            harness.Images.PublishImagesUnderFormattedWrite(clippedAddress, clippedSize, computeStage: true);
            var (buffer, offset) = harness.Cache.ObtainBuffer(address, windowSize, isWritten: true, isTexelBuffer: true);
            harness.Images.InvalidateMemoryFromGpuAfterPublish(clippedAddress, clippedSize);
            buffer.Fill(offset, writtenSize, 0x12345678);
            cleared = harness.Images.ClearImagesUnderFill(address, writtenSize, [0x12345678]);
        });

        var covered = harness.Image(ids[0]);
        var outside = harness.Image(ids[1]);
        Assert.Equal(1, cleared);
        Assert.False(covered.IsBufferModified);
        Assert.True(outside.IsGpuModified);
        Assert.False(outside.IsBufferModified);
        Assert.All(System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(harness.ReadImageBytes(covered)).ToArray(), texel => Assert.Equal(0x12345678u, texel));
        Assert.All(System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(harness.ReadImageBytes(outside)).ToArray(), texel => Assert.Equal(0x77777777u, texel));
        harness.Shutdown();
    }

    // A transient heap clears one range that several image shapes share (Ghost of Yotei's R8 1080p and B10G11R11 960x540
    // targets at one address): no single image owns the fill, and each used to be untiled from the filled buffer again.
    [Theory]
    [InlineData(0u, true, true)]
    [InlineData(0xFFFFFFFFu, true, false)]
    [InlineData(0x80818283u, false, true)]
    public void AFillOverImagesOfSeveralShapesLeavesEachWithTheFilledBytes(uint value, bool clearsBytes, bool clearsPacked)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(4 * RowsBlockBytes, ReadWrite);
        harness.Write(address, Enumerable.Repeat((byte)0x5A, (int)(4 * RowsBlockBytes)).ToArray());
        ImageRequest Target(ulong at, Format format, GuestPixelFormat guest, uint side, uint bytes)
        {
            var request = LinearRequest(at, RowsBlockBytes, format, guest, GuestImageType.Color2D, new Extent3D(side, side, 1), 1, bytes, 1);
            request.Description.TileMode = GuestTileMode.RenderTarget;
            return AsColorTarget(request);
        }

        var bytesTarget = Target(address, Format.R8Unorm, GuestPixelFormat.Bits8UNorm, 256, 1);
        var packedTarget = Target(address, Format.B10G11R11UfloatPack32, GuestPixelFormat.Bits11_11_10Float, 128, 4);
        var laterTarget = Target(address + 2 * RowsBlockBytes, Format.R8Unorm, GuestPixelFormat.Bits8UNorm, 256, 1);
        var bytesId = harness.Acquire(ref bytesTarget);
        harness.Image(bytesId).Description.Metadata.Kind = MetadataKind.Dcc;
        var packedId = harness.Acquire(ref packedTarget);
        var laterId = harness.Acquire(ref laterTarget);
        Assert.NotEqual(bytesId, packedId);

        // The third image reaches past the fill: it keeps its own bytes there.
        harness.Worker.Run(() => harness.Cache.FillDccMetadata(address, 2 * RowsBlockBytes + 0x1000, value));

        Assert.Equal(!clearsBytes, harness.Image(bytesId).IsBufferModified);
        Assert.Equal(!clearsPacked, harness.Image(packedId).IsBufferModified);
        Assert.True(harness.Image(laterId).IsBufferModified);
        Assert.False(harness.Image(bytesId).IsGpuModified);
        Assert.Equal(value, harness.ReadUInt32(address));

        _ = harness.Acquire(ref laterTarget);
        var later = harness.ReadImageBytes(harness.Image(laterId));
        Assert.Contains((byte)0x5A, later);
        Assert.Contains((byte)value, later);
        _ = harness.Acquire(ref packedTarget);
        Assert.All(System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(harness.ReadImageBytes(harness.Image(packedId))).ToArray(), texel => Assert.Equal(value, texel));
        if (value != 0x80818283u)
        {
            Assert.All(harness.ReadImageBytes(harness.Image(bytesId)), texel => Assert.Equal((byte)value, texel));
        }

        harness.Shutdown();
    }

    // A title with a dynamic resolution draws a larger size of a surface, then clears the smaller one by a fill of its memory and samples it.
    // The larger one was drawn after the last use of the smaller, but before the fill.
    [Fact]
    public unsafe void AFillOfOneSizeOfASurfaceIsNotHiddenByALargerSizeDrawnBeforeIt()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(4 * RowsBlockBytes, ReadWrite);
        ImageRequest Size(uint width, uint height)
        {
            var request = LinearRequest(address, (ulong)width * height, Format.R8Unorm, GuestPixelFormat.Bits8UNorm, GuestImageType.Color2D, new Extent3D(width, height, 1), 1, 1, 1);
            request.Description.TileMode = GuestTileMode.RenderTarget;
            return request;
        }

        var small = AsColorTarget(Size(256, 512));
        var smallId = harness.Acquire(ref small);
        var large = AsColorTarget(Size(512, 512));
        var largeId = harness.Acquire(ref large);
        Assert.NotEqual(smallId, largeId);
        harness.Worker.Run(() =>
        {
            var command = new CommandBuffer(harness.Scheduler.Current.Handle);
            var image = harness.Image(largeId);
            image.Transition(AccessFlags.TransferWriteBit, null, command);
            var clear = new ClearColorValue(0.5f);
            var range = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1);
            harness.Vulkan.Vk.CmdClearColorImage(command, image.Backing.Handle, ImageLayout.General, &clear, 1, &range);
        });
        harness.MarkGpuWritten(largeId);

        harness.Worker.Run(() => harness.Cache.FillBuffer(address, 2 * RowsBlockBytes, 0, isGds: false));
        var texture = Size(256, 512);
        Assert.Equal(smallId, harness.Acquire(ref texture));

        Assert.All(harness.ReadImageBytes(harness.Image(smallId)), texel => Assert.Equal(0, texel));
        harness.Shutdown();
    }

    [Fact]
    public void AVerifiedBoundedWriteThatWritesItsWholeRangeAndNothingElsePasses()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(4 * RowsBlockBytes, ReadWrite);
        harness.Write(address, new byte[4 * RowsBlockBytes]);
        _ = FormattedWriteExact.TakeReport(1);
        harness.Worker.Run(() =>
        {
            var (buffer, offset) = harness.Cache.ObtainBuffer(address, 4 * RowsBlockBytes, isWritten: true, isTexelBuffer: true);
            harness.Images.BeginBoundedWriteVerification(7, address + RowsBlockBytes, RowsBlockBytes, dense: true, fill: null);
            buffer.Fill(offset + RowsBlockBytes, RowsBlockBytes, 0x12345678);
            harness.Images.EndBoundedWriteVerification();
        });
        harness.Shutdown();

        Assert.Contains("verified:1,", FormattedWriteExact.TakeReport(1));
    }
}
