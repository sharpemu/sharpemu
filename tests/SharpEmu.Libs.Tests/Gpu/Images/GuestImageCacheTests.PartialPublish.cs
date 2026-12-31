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
    [InlineData(false, true)]
    public unsafe void AFormattedWriteOverPartOfAnImageEndsWithTheSameTexelsPublishedByRows(bool dccFill, bool held = false)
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
                // A fill in front of the program returns its own rows only.
                if (held)
                {
                    harness.Images.HoldRows();
                    harness.Cache.FillDccMetadata(address + 3 * RowsBlockBytes, 0x1000, 0);
                }

                var (buffer, offset) = harness.Cache.ObtainBuffer(window, windowSize, isWritten: true, isTexelBuffer: true);
                harness.Images.InvalidateMemoryFromGpuAfterPublish(window, windowSize);
                buffer.Fill(offset, windowSize, 0x12345678);
                if (held) harness.Images.ReturnHeldRows();
                else harness.Images.CompletePendingRows();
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

            // The rows leave the image and return without a scratch.
            Assert.Equal(0UL, harness.Worker.Run(() => harness.Images.TilerForTest.TrimIdleScratch(null, ulong.MaxValue, long.MaxValue)));
            harness.Shutdown();
            _vulkan.AssertNoValidationMessages();
        }
        finally
        {
            GuestImageCache.PartialPublish = saved;
        }
    }

    // A title keeps a small buffer in the memory of a large target. A read of it takes the rows under it, and the target stays as it is.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public unsafe void ARawReadOverPartOfAnImageTakesItsRowsAndLeavesTheImageItsContents(bool rows)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        var saved = GuestImageCache.PartialPublishMode;
        if (!rows) GuestImageCache.PartialPublishMode &= ~GuestImageCache.PartialPublishFeatures.RawReads;
        try
        {
            using var harness = new CacheHarness(_vulkan);
            var address = harness.MapBacked(4 * RowsBlockBytes, ReadWrite);
            harness.Write(address, new byte[4 * RowsBlockBytes]);
            var request = LinearRequest(address, 3 * RowsBlockBytes, Format.R32Uint, GuestPixelFormat.Bits32UInt,
                GuestImageType.Color2D, new Extent3D(128, 384, 1), 1, 4, 1);
            request.Description.TileMode = GuestTileMode.RenderTarget;
            var id = harness.Acquire(ref request);
            harness.Worker.Run(() =>
            {
                var command = new CommandBuffer(harness.Scheduler.Current.Handle);
                harness.Image(id).Transition(AccessFlags.TransferWriteBit, null, command);
                var clear = new ClearColorValue { Uint32_0 = 0x77777777 };
                var range = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1);
                harness.Vulkan.Vk.CmdClearColorImage(command, harness.Image(id).Backing.Handle, ImageLayout.General, &clear, 1, &range);
            });
            harness.MarkGpuWritten(id);
            _ = GuestImageCache.TakeRowReport(1);
            var window = address + RowsBlockBytes + 0x1000;
            harness.Worker.Run(() => harness.Images.PublishImagesUnderRawRead(window, 0x3000));

            Assert.Equal(rows, harness.Image(id).IsGpuModified);
            Assert.False(harness.Images.HasPendingRows);
            Assert.StartsWith(rows ? "publishes:1,mb:0.06," : "publishes:0,", GuestImageCache.TakeRowReport(1));
            var (buffer, offset) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, 3 * RowsBlockBytes, isWritten: false));
            var words = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(harness.ReadBufferBytes(buffer, offset, 3 * RowsBlockBytes)).ToArray();
            Assert.All(words.AsSpan(0x11000 / 4, 0x3000 / 4).ToArray(), word => Assert.Equal(0x77777777u, word));
            Assert.All(words.AsSpan(0, (int)RowsBlockBytes / 4).ToArray(), word => Assert.Equal(rows ? 0u : 0x77777777u, word));

            // What the CPU stores there afterwards is newer than the image, which still owns its contents.
            harness.Cache.InvalidateMemory(window, 0x3000);
            harness.Images.InvalidateMemory(window, 0x3000);
            harness.Write(window, Enumerable.Repeat((byte)0x21, 0x3000).ToArray());
            harness.Worker.Run(() => harness.Images.PublishImagesUnderRawRead(window, 0x3000));
            (buffer, offset) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(window, 0x3000, isWritten: false));
            Assert.All(harness.ReadBufferBytes(buffer, offset, 0x3000), stored => Assert.Equal(0x21, stored));
            harness.Shutdown();
            _vulkan.AssertNoValidationMessages();
        }
        finally
        {
            GuestImageCache.PartialPublishMode = saved;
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

    // The buffer never gets the rows of an image that a program overwrites as a whole. When the segment of the program is refused, the image keeps its own.
    [Theory]
    [InlineData("runs")]
    [InlineData("refused")]
    [InlineData("refused, held")]
    public unsafe void ADenseWriteOverWholeRowsOfAnImageReturnsThemWithoutDownloadingThemFirst(string segment)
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
            if (segment != "runs")
            {
                if (segment.Contains("held")) harness.Images.HoldRows();
                harness.Images.ForgetRows();
                harness.Images.CompletePendingRows();
                harness.Images.ReturnHeldRows();
                return;
            }

            var (buffer, offset) = harness.Cache.ObtainBuffer(window, RowsBlockBytes, isWritten: true, isTexelBuffer: true);
            harness.Images.InvalidateMemoryFromGpuAfterPublish(window, RowsBlockBytes);
            buffer.Fill(offset, RowsBlockBytes, 0x12345678);
            harness.Images.CompletePendingRows();
        });

        Assert.Contains("dense_rows:1.0,", GuestImageCache.TakeRowReport(1));
        Assert.True(image.IsGpuModified);
        Assert.False(image.IsBufferModified);
        var texels = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(harness.ReadImageBytes(image)).ToArray();
        var rows = segment == "runs" ? 1 : 0;
        Assert.Equal(rows * (int)(RowsBlockBytes / 4), texels.Count(texel => texel == 0x12345678u));
        Assert.Equal((3 - rows) * (int)(RowsBlockBytes / 4), texels.Count(texel => texel == 0x77777777u));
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

    // A title keeps the keys of a surface in the memory of an older target, which takes them over when they are filled. A copy of the target back to
    // memory changes them only if it was written again.
    [Theory]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    public void WhatWasFilledInTheMemoryOfAnImageStaysKnownWhenTheImageIsPublished(bool rows, bool inGuestMemory, bool writtenAgain)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var (cache, images) = (harness.Cache, harness.Images);
        var address = harness.MapBacked(8 * RowsBlockBytes, ReadWrite);
        harness.Write(address, new byte[8 * RowsBlockBytes]);
        var request = LinearRequest(address, 8 * RowsBlockBytes, Format.R32Uint, GuestPixelFormat.Bits32UInt,
            GuestImageType.Color2D, new Extent3D(128, 1024, 1), 1, 4, 1);
        request.Description.TileMode = GuestTileMode.RenderTarget;
        var id = harness.Acquire(ref request);
        var image = harness.Image(id);
        void Fill(ulong target, ulong size, uint value, bool formatted)
        {
            if (formatted) images.PublishImagesUnderFormattedWrite(target, size, computeStage: true);
            else images.PublishImagesUnderRawWrite(target, size);
            var (buffer, offset) = cache.ObtainBuffer(target, size, isWritten: true, isTexelBuffer: formatted);
            if (formatted) images.InvalidateMemoryFromGpuAfterPublish(target, size);
            else images.InvalidateMemoryCopiesFromGpu(target, size);
            buffer.Fill(offset, size, value);
            images.CompletePendingRows();
            cache.NoteGpuFill(target, size, value);
        }

        const ulong size = 0x3000;
        var keys = address + RowsBlockBytes + 0x1000;
        ClearColor(harness, id, 0x77777777);
        harness.Worker.Run(() =>
        {
            if (inGuestMemory) cache.FillDccMetadata(keys, size, 0x80808080);
            else Fill(keys, size, 0x80808080, formatted: true);
            Assert.Equal(!inGuestMemory, cache.HasGpuDirtyBytes(keys, size));
        });
        Assert.True(image.IsGpuModified);
        if (writtenAgain) ClearColor(harness, id, 0x11111111);

        harness.Worker.Run(() =>
        {
            Fill(keys + 0x8000, 0x1000, 5, formatted: rows);
            Assert.Equal(rows, image.IsGpuModified);
            Assert.Equal(writtenAgain || !inGuestMemory, cache.HasGpuDirtyBytes(keys, size));
            Assert.True(cache.HasGpuDirtyBytes(keys + size, 0x1000));
            var tick = harness.Scheduler.CurrentTick;
            cache.ReadMemory(keys, size);
            Assert.Equal(!writtenAgain, tick == harness.Scheduler.CurrentTick);
        });

        Assert.All(harness.ReadBacking(keys, (int)size), value => Assert.Equal(writtenAgain ? 0x11 : 0x80, value));
        var (published, start) = harness.Worker.Run(() => cache.ObtainBuffer(keys, size, isWritten: false, allowStream: false));
        Assert.All(harness.ReadBufferBytes(published, start, size), value => Assert.Equal(writtenAgain ? 0x11 : 0x80, value));
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }

    // The target was read back before the fill, and that lands behind it. Memory held the word already, so the landing cannot tell that the word is newer.
    [Fact]
    public void AnOlderReadbackOfAnImageDoesNotHideWhatWasFilledInItsMemory()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var (cache, images) = (harness.Cache, harness.Images);
        var address = harness.MapBacked(8 * RowsBlockBytes, ReadWrite);
        harness.Write(address, Enumerable.Repeat((byte)0x80, (int)(8 * RowsBlockBytes)).ToArray());
        var request = LinearRequest(address, 8 * RowsBlockBytes, Format.R32Uint, GuestPixelFormat.Bits32UInt,
            GuestImageType.Color2D, new Extent3D(128, 1024, 1), 1, 4, 1);
        request.Description.TileMode = GuestTileMode.RenderTarget;
        var id = harness.Acquire(ref request);
        ClearColor(harness, id, 0x77777777);
        const ulong size = 0x3000;
        var keys = address + RowsBlockBytes + 0x1000;
        harness.Worker.Run(() =>
        {
            Assert.True(images.TryDownloadForTest(id));
            cache.FillDccMetadata(keys, size, 0x80808080);
            images.PublishImagesUnderFormattedWrite(keys + 0x8000, 0x1000, computeStage: true);
            images.CompletePendingRows();
        });
        harness.Finish();
        harness.Worker.Run(() => cache.ReadMemory(keys, size));
        Assert.All(harness.ReadBacking(keys, (int)size), value => Assert.Equal(0x80, value));
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }
}
