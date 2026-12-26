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
    private const ulong RowsBlockBytes = 65536;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public unsafe void AFormattedWriteOverPartOfAnImageEndsWithTheSameTexelsPublishedByRows(bool dccFill)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        var saved = GuestImageCache.PartialPublish;
        GuestImageCache.PartialPublish = true;
        try
        {
            using var harness = new CacheHarness(_vulkan);
            var address = harness.MapBacked(4 * RowsBlockBytes, ReadWrite);
            var pattern = new byte[3 * RowsBlockBytes];
            for (var index = 0; index < pattern.Length; index++) pattern[index] = (byte)(index * 29 + (index >> 9));
            harness.Write(address, pattern);
            var request = LinearRequest(address, 3 * RowsBlockBytes, Format.R32Uint, GuestPixelFormat.Bits32UInt,
                GuestImageType.Color2D, new Extent3D(128, 384, 1), 1, 4, 1);
            request.Description.TileMode = GuestTileMode.RenderTarget;
            var id = harness.Acquire(ref request);
            var image = harness.Image(id);
            harness.Worker.Run(() =>
            {
                var command = new CommandBuffer(harness.Scheduler.Current.Handle);
                image.Transition(AccessFlags.TransferWriteBit, null, command);
                var clear = new ClearColorValue { Uint32_0 = 0x77777777 };
                var range = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1);
                harness.Vulkan.Vk.CmdClearColorImage(command, image.Backing.Handle, ImageLayout.General, &clear, 1, &range);
            });
            harness.MarkGpuWritten(id);
            var window = address + RowsBlockBytes + 0x1000;
            const ulong windowSize = 0x3000;
            harness.Worker.Run(() =>
            {
                if (dccFill)
                {
                    harness.Cache.FillDccMetadata(window, windowSize, 0x12345678);
                    return;
                }

                harness.Images.PublishImagesUnderFormattedWrite(window, windowSize, computeStage: true);
                var (buffer, offset) = harness.Cache.ObtainBuffer(window, windowSize, isWritten: true, isTexelBuffer: true);
                harness.Images.InvalidateMemoryFromGpuAfterPublish(window, windowSize);
                buffer.Fill(offset, windowSize, 0x12345678);
                harness.Images.CompletePendingRows();
            });

            Assert.True(image.IsGpuModified);
            Assert.False(image.IsBufferModified);
            Assert.Equal(id, harness.Acquire(ref request));
            var texels = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(harness.ReadImageBytes(harness.Image(id))).ToArray();
            Assert.Equal(128 * 384, texels.Length);
            var written = texels.Count(texel => texel == 0x12345678u);
            Assert.Equal(0x3000 / 4, written);
            Assert.Equal(128 * 384 - written, texels.Count(texel => texel == 0x77777777u));
            for (var row = 0; row < 384; row++)
            {
                if (row is < 128 or >= 256)
                {
                    Assert.All(texels.AsSpan(row * 128, 128).ToArray(), texel => Assert.Equal(0x77777777u, texel));
                }
            }

            // The rows leave the image and return through one scratch.
            var tiler = harness.Images.TilerForTest;
            Assert.True(harness.Worker.Run(() => tiler.TrimIdleScratch(null, ulong.MaxValue, long.MaxValue, 1)) > 0);
            Assert.Equal(0UL, harness.Worker.Run(() => tiler.TrimIdleScratch(null, ulong.MaxValue, long.MaxValue)));
            harness.Shutdown();
            _vulkan.AssertNoValidationMessages();
        }
        finally
        {
            GuestImageCache.PartialPublish = saved;
        }
    }

    [Fact]
    public unsafe void RepeatedFormattedWritesOverPartOfAnImageMoveItToTheBufferOnce()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(4 * RowsBlockBytes, ReadWrite);
        harness.Write(address, new byte[4 * RowsBlockBytes]);
        var request = LinearRequest(address, 3 * RowsBlockBytes, Format.R32Uint, GuestPixelFormat.Bits32UInt,
            GuestImageType.Color2D, new Extent3D(128, 384, 1), 1, 4, 1);
        request.Description.TileMode = GuestTileMode.RenderTarget;
        var id = harness.Acquire(ref request);
        var image = harness.Image(id);
        harness.Worker.Run(() =>
        {
            var command = new CommandBuffer(harness.Scheduler.Current.Handle);
            image.Transition(AccessFlags.TransferWriteBit, null, command);
            var clear = new ClearColorValue { Uint32_0 = 0x77777777 };
            var range = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1);
            harness.Vulkan.Vk.CmdClearColorImage(command, image.Backing.Handle, ImageLayout.General, &clear, 1, &range);
        });
        harness.MarkGpuWritten(id);
        _ = GuestImageCache.TakeRowReport(1);
        for (ulong write = 0; write < 4; write++)
        {
            var window = address + RowsBlockBytes + write * 0x1000;
            harness.Worker.Run(() =>
            {
                harness.Images.PublishImagesUnderFormattedWrite(window, 0x1000, computeStage: true);
                var (buffer, offset) = harness.Cache.ObtainBuffer(window, 0x1000, isWritten: true, isTexelBuffer: true);
                harness.Images.InvalidateMemoryFromGpuAfterPublish(window, 0x1000);
                buffer.Fill(offset, 0x1000, 0x12345678);
                harness.Images.CompletePendingRows();
            });
            Assert.Equal(write == 0, image.IsGpuModified);
        }

        Assert.StartsWith("publishes:1,", GuestImageCache.TakeRowReport(1));
        Assert.Equal(id, harness.Acquire(ref request));
        var texels = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(harness.ReadImageBytes(harness.Image(id))).ToArray();
        Assert.Equal(0x4000 / 4, texels.Count(texel => texel == 0x12345678u));
        Assert.Equal((128 * 384) - (0x4000 / 4), texels.Count(texel => texel == 0x77777777u));

        harness.MarkGpuWritten(id);
        harness.Worker.Run(() => harness.Images.PublishImagesUnderFormattedWrite(address, 0x1000, computeStage: true));
        Assert.False(harness.Image(id).IsGpuModified);
        Assert.StartsWith("publishes:0,", GuestImageCache.TakeRowReport(1));
        harness.Shutdown();
    }

    [Fact]
    public unsafe void ADenseWriteOverWholeRowsOfAnImageReturnsThemWithoutDownloadingThemFirst()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(4 * RowsBlockBytes, ReadWrite);
        harness.Write(address, new byte[4 * RowsBlockBytes]);
        var request = LinearRequest(address, 3 * RowsBlockBytes, Format.R32Uint, GuestPixelFormat.Bits32UInt,
            GuestImageType.Color2D, new Extent3D(128, 384, 1), 1, 4, 1);
        request.Description.TileMode = GuestTileMode.RenderTarget;
        var id = harness.Acquire(ref request);
        var image = harness.Image(id);
        harness.Worker.Run(() =>
        {
            var command = new CommandBuffer(harness.Scheduler.Current.Handle);
            image.Transition(AccessFlags.TransferWriteBit, null, command);
            var clear = new ClearColorValue { Uint32_0 = 0x77777777 };
            var range = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1);
            harness.Vulkan.Vk.CmdClearColorImage(command, image.Backing.Handle, ImageLayout.General, &clear, 1, &range);
        });
        harness.MarkGpuWritten(id);
        var window = address + RowsBlockBytes;
        _ = GuestImageCache.TakeRowReport(1);
        harness.Worker.Run(() =>
        {
            using var dense = GuestImageCache.DenseWrite(window, RowsBlockBytes);
            harness.Images.PublishImagesUnderFormattedWrite(window, RowsBlockBytes, computeStage: true);
            var (buffer, offset) = harness.Cache.ObtainBuffer(window, RowsBlockBytes, isWritten: true, isTexelBuffer: true);
            harness.Images.InvalidateMemoryFromGpuAfterPublish(window, RowsBlockBytes);
            buffer.Fill(offset, RowsBlockBytes, 0x12345678);
            harness.Images.CompletePendingRows();
        });

        Assert.Contains("dense_rows:1.0,", GuestImageCache.TakeRowReport(1));
        Assert.True(image.IsGpuModified);
        Assert.False(image.IsBufferModified);
        var texels = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(harness.ReadImageBytes(image)).ToArray();
        Assert.Equal((int)(RowsBlockBytes / 4), texels.Count(texel => texel == 0x12345678u));
        Assert.Equal((int)(2 * RowsBlockBytes / 4), texels.Count(texel => texel == 0x77777777u));
        harness.Shutdown();
    }

    [Fact]
    public unsafe void AGuestFillOverWholeRowsOfAnImageKeepsTheImageAndReturnsOnlyThoseRows()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(4 * RowsBlockBytes, ReadWrite);
        harness.Write(address, new byte[4 * RowsBlockBytes]);
        var request = LinearRequest(address, 3 * RowsBlockBytes, Format.R32Uint, GuestPixelFormat.Bits32UInt,
            GuestImageType.Color2D, new Extent3D(128, 384, 1), 1, 4, 1);
        request.Description.TileMode = GuestTileMode.RenderTarget;
        var id = harness.Acquire(ref request);
        var image = harness.Image(id);
        harness.Worker.Run(() =>
        {
            var command = new CommandBuffer(harness.Scheduler.Current.Handle);
            image.Transition(AccessFlags.TransferWriteBit, null, command);
            var clear = new ClearColorValue { Uint32_0 = 0x77777777 };
            var range = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1);
            harness.Vulkan.Vk.CmdClearColorImage(command, image.Backing.Handle, ImageLayout.General, &clear, 1, &range);
        });
        harness.MarkGpuWritten(id);
        _ = GuestImageCache.TakeRowReport(1);
        harness.Worker.Run(() => harness.Cache.FillBuffer(address + RowsBlockBytes, RowsBlockBytes, 0x12345678, isGds: false));

        Assert.Contains("dense_rows:1.0,", GuestImageCache.TakeRowReport(1));
        Assert.True(image.IsGpuModified);
        Assert.False(image.IsBufferModified);
        var texels = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(harness.ReadImageBytes(image)).ToArray();
        Assert.Equal((int)(RowsBlockBytes / 4), texels.Count(texel => texel == 0x12345678u));
        Assert.Equal((int)(2 * RowsBlockBytes / 4), texels.Count(texel => texel == 0x77777777u));
        harness.Shutdown();
    }
}
