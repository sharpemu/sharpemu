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
            harness.Images.BeginBoundedWriteVerification(7, address + RowsBlockBytes, RowsBlockBytes, dense: true);
            buffer.Fill(offset + RowsBlockBytes, RowsBlockBytes, 0x12345678);
            harness.Images.EndBoundedWriteVerification();
        });
        harness.Shutdown();

        Assert.Contains("verified:1,", FormattedWriteExact.TakeReport(1));
    }
}
