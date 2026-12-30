// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.HLE.Host;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Buffers;
using Silk.NET.Vulkan;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;

namespace SharpEmu.Libs.Tests.Gpu.Images;

// Ownership hand-overs between the guest, the buffer store and the image store.
public sealed partial class GuestImageCacheTests
{
    [Fact]
    public void DmaFromInsideGpuWrittenImageCopiesCurrentTexels()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x20000, ReadWrite);
        var source = address + 0x3000;
        var destination = address + 0x14000;
        harness.Write(source, Bytes(0xdeadbeefu, 0xdeadbeefu));
        harness.Write(destination, Bytes(1u, 2u, 3u, 4u));
        var image = Color32(address, 8192);
        var imageId = harness.Acquire(ref image);
        Assert.True(harness.Worker.Run(() => harness.Images.TryClearImageFromBuffer(address, 0x8000, 0x12345678u)));
        Assert.True(harness.Image(imageId).IsGpuModified);

        harness.Worker.Run(() => harness.Cache.CopyBuffer(destination + 4, source, 8, dstGds: false, srcGds: false));
        var view = Color32(destination, 4);
        var viewId = harness.Acquire(ref view);
        Assert.Equal(Bytes(1u, 0x12345678u, 0x12345678u, 4u), harness.ReadImageBytes(harness.Image(viewId)));
        harness.Shutdown();
    }

    [Fact]
    public void TwoMiBFillInsideGpuWrittenTexturePreservesPixelsOutsideTheFill()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        const int size = 768 * 768 * 4;
        const int start = 0x20000;
        const int count = 0x200000;
        var address = harness.MapBacked(size, ReadWrite);
        var image = LinearRequest(address, size, Format.R32Uint, GuestPixelFormat.Bits32UInt,
            GuestImageType.Color2D, new Extent3D(768, 768, 1), 1, 4, 1);
        var id = harness.Acquire(ref image);
        Assert.True(harness.Worker.Run(() => harness.Images.TryClearImageFromBuffer(address, size, 0x12345678u)));
        harness.Worker.Run(() => harness.Cache.FillBuffer(address + start, count, 0xabcdef01u, isGds: false));
        Assert.Equal(id, harness.Acquire(ref image));
        var texels = harness.ReadImageBytes(harness.Image(id));
        Assert.Equal(0x12345678u, BitConverter.ToUInt32(texels, start - 4));
        Assert.Equal(0xabcdef01u, BitConverter.ToUInt32(texels, start));
        Assert.Equal(0xabcdef01u, BitConverter.ToUInt32(texels, start + count - 4));
        Assert.Equal(0x12345678u, BitConverter.ToUInt32(texels, start + count));
        harness.Shutdown();
    }

    [Fact]
    public unsafe void SmallTexelBufferReadUsesGpuImageContentsInsteadOfStreamingStaleGuestBytes()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var image = LinearRequest(address, 8, Format.R32G32Sfloat, GuestPixelFormat.Bits32_32Float,
            GuestImageType.Color2D, new Extent3D(1, 1, 1), 1, 8, 1);
        image = AsColorTarget(image);
        var id = harness.Acquire(ref image);
        harness.Worker.Run(() =>
        {
            var target = harness.Image(id);
            var command = new CommandBuffer(harness.Scheduler.Current.Handle);
            target.Transition(AccessFlags.TransferWriteBit, null, command);
            var range = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1);
            var clear = new ClearColorValue(1f, 1f, 0f, 0f);
            _vulkan.Vk.CmdClearColorImage(command, target.Backing.Handle, ImageLayout.General, &clear, 1, &range);
            harness.Images.MarkGpuWritten(id);
        });
        Assert.True(harness.Image(id).IsGpuModified);
        var (buffer, offset) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, 8,
            isWritten: false, isTexelBuffer: true));
        Assert.Equal(Bytes(0x3F800000u, 0x3F800000u), harness.ReadBufferBytes(buffer, offset, 8));
        harness.Shutdown();
    }

    [Fact]
    public void BufferMirror_ReadsTheImageAndKeepsItsOwnership()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        harness.Write(address + 0x5000, Bytes(0xa1b2c3d4u));
        var mirror = Color32(address + 0x5000);
        var mirrorId = harness.Acquire(ref mirror);
        harness.MarkGpuWritten(mirrorId);

        Assert.True(harness.WriteFault(address + 0x5000));
        harness.Write(address + 0x5000, Bytes(0x0f1e2d3cu));
        var (mirrorBuffer, mirrorOffset) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address + 0x5000, 4, isWritten: false, isTexelBuffer: true));
        Assert.False(harness.Image(mirrorId).IsBufferModified);
        Assert.Equal(Bytes(0x0f1e2d3cu), harness.ReadBufferBytes(mirrorBuffer, mirrorOffset, 4));

        var refresh = mirror;
        var refreshId = harness.Acquire(ref refresh);
        Assert.Equal(mirrorId, refreshId);
        Assert.False(harness.Image(refreshId).IsBufferModified);
        harness.MarkGpuWritten(refreshId);

        harness.Write(address + 0x9000, Bytes(0x3f234567u));
        var exact = Color32(address + 0x9000);
        var exactId = harness.Acquire(ref exact);
        harness.MarkGpuWritten(exactId);
        var (exactBuffer, _) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address + 0x9000, 4, isWritten: false, isTexelBuffer: true));
        Assert.NotNull(exactBuffer);
        Assert.False(harness.Image(exactId).IsBufferModified);
        Assert.True(harness.Image(exactId).IsGpuModified);

        var exactFloat = exact;
        exactFloat.Description.PixelFormat = Format.R32Sfloat;
        exactFloat.Description.GuestFormat = GuestPixelFormat.Bits32Float;
        exactFloat.View = exactFloat.View with { Format = Format.R32Sfloat };
        var exactFloatId = harness.Acquire(ref exactFloat, exactFormat: true);
        Assert.NotEqual(exactId, exactFloatId);
        Assert.True(harness.Images.Contains(exactId));
        Assert.True(harness.Image(exactId).IsGpuModified);
        Assert.False(harness.Image(exactFloatId).IsBufferModified);
        // The float alias copies the GPU-owned contents of the same-layout integer image.
        Assert.True(harness.Image(exactFloatId).IsGpuModified);
        Assert.Equal(Bytes(0x3f234567u), harness.ReadImageBytes(harness.Image(exactFloatId)));
        harness.Shutdown();
    }

    // One surface read through two formats of the same layout is two cache images. The one
    // used next copies the newer GPU contents of the other, which guest memory does not hold.
    [Fact]
    public void SameLayoutAlias_ReadsTheNewerGpuContentsOfTheOtherFormat()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        harness.Write(address + 0x4000, Bytes(0x11111111u));
        var integer = Color32(address + 0x4000);
        var integerId = harness.Acquire(ref integer, exactFormat: true);
        Assert.True(harness.Worker.Run(() => harness.Images.TryClearImageFromBuffer(address + 0x4000, 4, 0xaabbccddu)));

        var floating = LinearRequest(address + 0x4000, 4, Format.R32Sfloat, GuestPixelFormat.Bits32Float, GuestImageType.Color2D, new Extent3D(1, 1, 1), 1, 4, 1);
        var floatingId = harness.Acquire(ref floating, exactFormat: true);

        Assert.NotEqual(integerId, floatingId);
        Assert.Equal(Bytes(0xaabbccddu), harness.ReadImageBytes(harness.Image(floatingId)));
        Assert.Equal(Bytes(0x11111111u), harness.Read(address + 0x4000, 4));
        harness.Shutdown();
    }

    // An alias already holding the newest contents is not copied again.
    [Fact]
    public void SameLayoutAlias_DoesNotCopyContentsItAlreadyHolds()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        harness.Write(address + 0x4000, Bytes(0x11111111u));
        var integer = Color32(address + 0x4000);
        var integerId = harness.Acquire(ref integer, exactFormat: true);
        Assert.True(harness.Worker.Run(() => harness.Images.TryClearImageFromBuffer(address + 0x4000, 4, 0xaabbccddu)));
        var floating = LinearRequest(address + 0x4000, 4, Format.R32Sfloat, GuestPixelFormat.Bits32Float, GuestImageType.Color2D, new Extent3D(1, 1, 1), 1, 4, 1);
        var floatingId = harness.Acquire(ref floating, exactFormat: true);
        var floatingContents = harness.Image(floatingId).ContentSequence;
        var integerContents = harness.Image(integerId).ContentSequence;

        var again = integer;
        Assert.Equal(integerId, harness.Acquire(ref again, exactFormat: true));
        var floatingAgain = floating;
        Assert.Equal(floatingId, harness.Acquire(ref floatingAgain, exactFormat: true));

        Assert.Equal(integerContents, harness.Image(integerId).ContentSequence);
        Assert.Equal(floatingContents, harness.Image(floatingId).ContentSequence);
        Assert.Equal(integerContents, floatingContents);
        harness.Shutdown();
    }

    [Fact]
    public void BufferWriteThenImageClear_TransfersOwnershipToTheImage()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        harness.Write(address + 0x6000, Bytes(0x01010101u));
        var clear = LinearRequest(address + 0x6000, 4, Format.R8G8B8A8Unorm, GuestPixelFormat.Bits8_8_8_8UNorm, GuestImageType.Color2D, new Extent3D(1, 1, 1), 1, 4, 1);
        var clearId = harness.Find(ref clear);
        harness.Worker.Run(() =>
        {
            var (buffer, _) = harness.Cache.ObtainBuffer(address + 0x6000, 4, isWritten: true, isTexelBuffer: true);
            Assert.NotNull(buffer);
            harness.Images.InvalidateMemoryFromGpu(address + 0x6000, 4);
        });
        Assert.True(harness.Image(clearId).IsBufferModified);

        Assert.True(harness.Worker.Run(() => harness.Images.TryClearImageFromBuffer(address + 0x6000, 4, 0xaabbccddu)));
        Assert.False(harness.Image(clearId).IsBufferModified);
        Assert.True(harness.Image(clearId).IsGpuModified);
        Assert.True(harness.Image(clearId).IsWatched);
        var reread = clear;
        Assert.Equal(clearId, harness.Find(ref reread));
        Assert.Equal(new byte[] { 0xdd, 0xcc, 0xbb, 0xaa }, harness.ReadImageBytes(harness.Image(clearId)));
        harness.Shutdown();
    }

    [Fact]
    public void RawBufferWrite_InvalidatesMemoryCopiesAndKeepsGpuOwnedImages()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        harness.Write(address, Bytes(0x01010101u));
        harness.Write(address + 0x6000, Bytes(0x02020202u));
        var copy = LinearRequest(address, 4, Format.R8G8B8A8Unorm, GuestPixelFormat.Bits8_8_8_8UNorm, GuestImageType.Color2D, new Extent3D(1, 1, 1), 1, 4, 1);
        var copyId = harness.Find(ref copy);
        var owned = LinearRequest(address + 0x6000, 4, Format.R8G8B8A8Unorm, GuestPixelFormat.Bits8_8_8_8UNorm, GuestImageType.Color2D, new Extent3D(1, 1, 1), 1, 4, 1);
        var ownedId = harness.Find(ref owned);
        Assert.True(harness.Worker.Run(() => harness.Images.TryClearImageFromBuffer(address + 0x6000, 4, 0xaabbccddu)));
        Assert.True(harness.Image(ownedId).IsGpuModified);

        harness.Worker.Run(() => harness.Images.InvalidateMemoryCopiesFromGpu(address, 0x10000));

        Assert.True(harness.Image(copyId).IsBufferModified);
        Assert.False(harness.Image(ownedId).IsBufferModified);
        Assert.True(harness.Image(ownedId).IsGpuModified);
        Assert.Equal(new byte[] { 0xdd, 0xcc, 0xbb, 0xaa }, harness.ReadImageBytes(harness.Image(ownedId)));
        harness.Shutdown();
    }

    // A typed buffer write over part of a GPU-modified image (an engine's transient allocator reusing memory
    // inside a frame) leaves the image's other bytes in memory: they reach the buffer first, so the image's
    // next upload keeps them instead of reading stale guest memory.
    [Fact]
    public void PartialBufferWriteOverGpuImage_KeepsTheImagesOtherBytes()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var image = Color32(address, 8192);
        var imageId = harness.Acquire(ref image);
        Assert.True(harness.Worker.Run(() => harness.Images.TryClearImageFromBuffer(address, 0x8000, 0x11111111)));
        Assert.True(harness.Image(imageId).IsGpuModified);

        var writeAddress = address + 0x3000;
        harness.Worker.Run(() =>
        {
            harness.Images.InvalidateMemoryFromGpu(writeAddress, 4);
            var (bound, offset) = harness.Cache.ObtainBuffer(writeAddress, 4, isWritten: true, isTexelBuffer: true);
            bound.Fill(offset, 4, 0x55667788);
        });

        var again = Color32(address, 8192);
        Assert.Equal(imageId, harness.Acquire(ref again));
        var pixels = harness.ReadImageBytes(harness.Image(imageId));
        Assert.Equal(0x11111111u, BitConverter.ToUInt32(pixels, 0));
        Assert.Equal(0x55667788u, BitConverter.ToUInt32(pixels, 0x3000));
        Assert.Equal(0x11111111u, BitConverter.ToUInt32(pixels, 0x7FFC));
        harness.Shutdown();
    }

    // Memory a title reuses can hold two GPU-written images over the same bytes. A buffer write inside both
    // publishes each of them; the bytes must end as the image the GPU wrote last left them, whichever of the
    // two the cache lists first.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PartialWriteOverTwoGpuImages_KeepsTheContentsWrittenLast(bool newerRegisteredFirst)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var outer = Color32(address, 8192);
        var inner = Color32(address + 0x2000, 2048);
        ResourceSlotIdentifier outerId;
        ResourceSlotIdentifier innerId;
        if (newerRegisteredFirst)
        {
            innerId = harness.Acquire(ref inner);
            outerId = harness.Acquire(ref outer);
        }
        else
        {
            outerId = harness.Acquire(ref outer);
            innerId = harness.Acquire(ref inner);
        }

        Assert.NotEqual(outerId, innerId);
        Assert.True(harness.Worker.Run(() => harness.Images.TryClearImageFromBuffer(address, 0x8000, 0x11111111)));
        Assert.True(harness.Worker.Run(() => harness.Images.TryClearImageFromBuffer(address + 0x2000, 0x2000, 0x22222222)));
        Assert.True(harness.Image(outerId).IsGpuModified);
        Assert.True(harness.Image(innerId).IsGpuModified);

        var writeAddress = address + 0x3000;
        harness.Worker.Run(() =>
        {
            harness.Images.InvalidateMemoryFromGpu(writeAddress, 4);
            var (bound, offset) = harness.Cache.ObtainBuffer(writeAddress, 4, isWritten: true, isTexelBuffer: true);
            bound.Fill(offset, 4, 0x55667788);
        });

        Assert.True(harness.Cache.DownloadToCpu(address, 0x8000));
        Assert.Equal(0x11111111u, harness.ReadUInt32(address));
        Assert.Equal(0x22222222u, harness.ReadUInt32(address + 0x2000));
        Assert.Equal(0x55667788u, harness.ReadUInt32(writeAddress));
        Assert.Equal(0x22222222u, harness.ReadUInt32(address + 0x3ffc));
        Assert.Equal(0x11111111u, harness.ReadUInt32(address + 0x4000));
        harness.Shutdown();
    }

    // A newer GPU-written image that partly covers an older one publishes first, on a write only it covers. A later
    // write that only the older image covers must not put the older image's stale bytes over the newer image's.
    [Fact]
    public void PartialWriteOverAnOlderImage_KeepsTheBytesANewerImagePublishedEarlier()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var older = Color32(address, 4096);
        var newer = Color32(address + 0x2000, 4096);
        var olderId = harness.Acquire(ref older);
        var newerId = harness.Acquire(ref newer);
        Assert.NotEqual(olderId, newerId);
        Assert.True(harness.Worker.Run(() => harness.Images.TryClearImageFromBuffer(address, 0x4000, 0x11111111)));
        Assert.True(harness.Worker.Run(() => harness.Images.TryClearImageFromBuffer(address + 0x2000, 0x4000, 0x22222222)));
        Assert.True(harness.Image(olderId).IsGpuModified);
        Assert.True(harness.Image(newerId).IsGpuModified);

        foreach (var (writeAddress, value) in new[] { (address + 0x5000, 0x55555555u), (address + 0x1000, 0x66666666u) })
        {
            harness.Worker.Run(() =>
            {
                harness.Images.InvalidateMemoryFromGpu(writeAddress, 4);
                var (bound, offset) = harness.Cache.ObtainBuffer(writeAddress, 4, isWritten: true, isTexelBuffer: true);
                bound.Fill(offset, 4, value);
            });
        }

        Assert.True(harness.Cache.DownloadToCpu(address, 0x6000));
        Assert.Equal(0x66666666u, harness.ReadUInt32(address + 0x1000));
        Assert.Equal(0x22222222u, harness.ReadUInt32(address + 0x2000));
        Assert.Equal(0x22222222u, harness.ReadUInt32(address + 0x3ffc));
        Assert.Equal(0x22222222u, harness.ReadUInt32(address + 0x4000));
        Assert.Equal(0x55555555u, harness.ReadUInt32(address + 0x5000));
        harness.Shutdown();
    }

    // A shader writes a plain buffer that lies inside a GPU-written image (a light grid placed in the memory of a
    // finished shadow mask). The image hands its bytes over first, so a later publish of it, triggered by a
    // formatted write elsewhere in its range, cannot put its old contents over the shader's bytes.
    [Fact]
    public void RawWriteInsideGpuImage_SurvivesTheImagesLaterPublish()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var image = Color32(address, 8192);
        var imageId = harness.Acquire(ref image);
        Assert.True(harness.Worker.Run(() => harness.Images.TryClearImageFromBuffer(address, 0x8000, 0x11111111)));
        Assert.True(harness.Image(imageId).IsGpuModified);

        var rawAddress = address + 0x5000;
        harness.Worker.Run(() =>
        {
            harness.Images.PublishImagesUnderRawWrite(rawAddress, 0x100);
            var (bound, offset) = harness.Cache.ObtainBuffer(rawAddress, 0x100, isWritten: true);
            harness.Images.InvalidateMemoryCopiesFromGpu(rawAddress, 0x100);
            bound.Fill(offset, 0x100, 0x33333333);
        });

        var writeAddress = address + 0x3000;
        harness.Worker.Run(() =>
        {
            harness.Images.InvalidateMemoryFromGpu(writeAddress, 4);
            var (bound, offset) = harness.Cache.ObtainBuffer(writeAddress, 4, isWritten: true, isTexelBuffer: true);
            bound.Fill(offset, 4, 0x55667788);
        });

        Assert.True(harness.Cache.DownloadToCpu(address, 0x8000));
        Assert.Equal(0x11111111u, harness.ReadUInt32(address));
        Assert.Equal(0x55667788u, harness.ReadUInt32(writeAddress));
        Assert.Equal(0x11111111u, harness.ReadUInt32(rawAddress - 4));
        Assert.Equal(0x33333333u, harness.ReadUInt32(rawAddress));
        Assert.Equal(0x33333333u, harness.ReadUInt32(rawAddress + 0xfc));
        Assert.Equal(0x11111111u, harness.ReadUInt32(rawAddress + 0x100));
        harness.Shutdown();
    }

    // Memory a title reuses holds GPU-written buffer bytes from before an image was rendered over it. A write
    // over part of the image still publishes the image: its contents are newer than those bytes.
    [Fact]
    public void PartialWriteOverGpuImage_PublishesItOverOlderBufferWrites()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        harness.Worker.Run(() =>
        {
            var (bound, offset) = harness.Cache.ObtainBuffer(address + 0x6000, 0x100, isWritten: true);
            bound.Fill(offset, 0x100, 0x44444444);
        });

        var image = Color32(address, 8192);
        var imageId = harness.Acquire(ref image);
        Assert.True(harness.Worker.Run(() => harness.Images.TryClearImageFromBuffer(address, 0x8000, 0x11111111)));
        Assert.True(harness.Image(imageId).IsGpuModified);

        var writeAddress = address + 0x3000;
        harness.Worker.Run(() =>
        {
            harness.Images.InvalidateMemoryFromGpu(writeAddress, 4);
            var (bound, offset) = harness.Cache.ObtainBuffer(writeAddress, 4, isWritten: true, isTexelBuffer: true);
            bound.Fill(offset, 4, 0x55667788);
        });

        Assert.True(harness.Cache.DownloadToCpu(address, 0x8000));
        Assert.Equal(0x11111111u, harness.ReadUInt32(address));
        Assert.Equal(0x55667788u, harness.ReadUInt32(writeAddress));
        Assert.Equal(0x11111111u, harness.ReadUInt32(address + 0x6000));
        Assert.Equal(0x11111111u, harness.ReadUInt32(address + 0x7FFC));
        harness.Shutdown();
    }

    // A raw binding over a whole GPU-modified image leaves the image its GPU ownership (it may be a window that
    // never writes there), but the shader can write the image's bytes. A later typed write over part of the
    // image must not publish the image's older contents over the bytes the raw binding wrote.
    [Fact]
    public void RawWindowWriteOverGpuImage_SurvivesALaterPartialWrite()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var image = Color32(address, 8192);
        var imageId = harness.Acquire(ref image);
        Assert.True(harness.Worker.Run(() => harness.Images.TryClearImageFromBuffer(address, 0x8000, 0x11111111)));
        Assert.True(harness.Image(imageId).IsGpuModified);

        harness.Worker.Run(() =>
        {
            harness.Images.PublishImagesUnderRawWrite(address, 0x10000);
            var (bound, offset) = harness.Cache.ObtainBuffer(address, 0x10000, isWritten: true);
            harness.Images.InvalidateMemoryCopiesFromGpu(address, 0x10000);
            bound.Fill(offset + 0x5000, 0x100, 0x33333333);
        });
        Assert.True(harness.Image(imageId).IsGpuModified);

        var writeAddress = address + 0x3000;
        harness.Worker.Run(() =>
        {
            harness.Images.InvalidateMemoryFromGpu(writeAddress, 4);
            var (bound, offset) = harness.Cache.ObtainBuffer(writeAddress, 4, isWritten: true, isTexelBuffer: true);
            bound.Fill(offset, 4, 0x55667788);
        });

        Assert.True(harness.Cache.DownloadToCpu(address, 0x10000));
        Assert.Equal(0x55667788u, harness.ReadUInt32(writeAddress));
        Assert.Equal(0x33333333u, harness.ReadUInt32(address + 0x5000));
        Assert.Equal(0x33333333u, harness.ReadUInt32(address + 0x50FC));
        harness.Shutdown();
    }

    [Fact]
    public void RawWriteOfExactlyAGpuImagesRange_HandsTheImageToTheBuffer()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var image = Color32(address, 8192);
        var imageId = harness.Acquire(ref image);
        Assert.True(harness.Worker.Run(() => harness.Images.TryClearImageFromBuffer(address, 0x8000, 0x11111111)));
        Assert.True(harness.Image(imageId).IsGpuModified);

        harness.Worker.Run(() =>
        {
            harness.Images.PublishImagesUnderRawWrite(address, 0x8000);
            var (bound, offset) = harness.Cache.ObtainBuffer(address, 0x8000, isWritten: true);
            harness.Images.InvalidateMemoryCopiesFromGpu(address, 0x8000);
            bound.Fill(offset + 0x5000, 0x100, 0x33333333);
        });
        Assert.False(harness.Image(imageId).IsGpuModified);

        Assert.True(harness.Cache.DownloadToCpu(address, 0x8000));
        Assert.Equal(0x11111111u, harness.ReadUInt32(address));
        Assert.Equal(0x33333333u, harness.ReadUInt32(address + 0x5000));
        Assert.Equal(0x33333333u, harness.ReadUInt32(address + 0x50FC));
        Assert.Equal(0x11111111u, harness.ReadUInt32(address + 0x7FFC));
        harness.Shutdown();
    }

    // A write proven to cover every byte of its range (a compute fill or copy) is newer than the GPU writes of the images inside
    // the range: such an image takes the written bytes on its next use, where a raw binding alone leaves it its contents. An
    // image the range covers in part keeps the raw rule.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WholeWriteOverGpuImages_HandsTheImagesInsideItToTheBuffer(bool wholeWrite)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var inside = Color32(address + 0x2000, 1024);
        var insideId = harness.Acquire(ref inside);
        var straddling = Color32(address + 0x8000, 4096);
        var straddlingId = harness.Acquire(ref straddling);
        Assert.True(harness.Worker.Run(() => harness.Images.TryClearImageFromBuffer(address + 0x2000, 0x1000, 0x11111111)));
        Assert.True(harness.Worker.Run(() => harness.Images.TryClearImageFromBuffer(address + 0x8000, 0x4000, 0x22222222)));
        Assert.True(harness.Image(insideId).IsGpuModified);
        Assert.True(harness.Image(straddlingId).IsGpuModified);

        // The write covers 0x1000-0xA000: all of the first image and half of the second.
        Assert.True(harness.Images.WouldTakeGpuImagesInsideWholeWrite(address + 0x1000, 0x9000));
        Assert.False(harness.Images.WouldTakeGpuImagesInsideWholeWrite(address + 0x2800, 0x7000));
        // As the recorder runs a fill it proved: the note, then the raw binding's publication and rule, then the write.
        harness.Worker.Run(() =>
        {
            if (wholeWrite)
            {
                harness.Images.TakeImagesInsideWholeWrite(address + 0x1000, 0x9000);
            }

            harness.Images.PublishImagesUnderRawWrite(address + 0x1000, 0x9000);
            var (bound, offset) = harness.Cache.ObtainBuffer(address + 0x1000, 0x9000, isWritten: true);
            harness.Images.InvalidateMemoryCopiesFromGpu(address + 0x1000, 0x9000);
            bound.Fill(offset, 0x9000, 0x33333333);
        });

        Assert.Equal(!wholeWrite, harness.Image(insideId).IsGpuModified);
        var again = Color32(address + 0x2000, 1024);
        Assert.Equal(insideId, harness.Acquire(ref again));
        var pixels = harness.ReadImageBytes(harness.Image(insideId));
        var expected = wholeWrite ? 0x33333333u : 0x11111111u;
        Assert.Equal(expected, BitConverter.ToUInt32(pixels, 0));
        Assert.Equal(expected, BitConverter.ToUInt32(pixels, 0xFFC));
        // The image covered in part handed its bytes to the buffer before the write, so it keeps the half the write missed.
        var straddledAgain = Color32(address + 0x8000, 4096);
        Assert.Equal(straddlingId, harness.Acquire(ref straddledAgain));
        var straddled = harness.ReadImageBytes(harness.Image(straddlingId));
        Assert.Equal(0x33333333u, BitConverter.ToUInt32(straddled, 0));
        Assert.Equal(0x22222222u, BitConverter.ToUInt32(straddled, 0x3FFC));
        harness.Shutdown();
    }

    [Fact]
    public void AnImageOfAnotherShapeOverAGpuImage_StartsFromItsContents()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var square = LinearRequest(address, 0x4000, Format.R32Uint, GuestPixelFormat.Bits32UInt, GuestImageType.Color2D, new Extent3D(64, 64, 1), 1, 4, 1);
        var squareId = harness.Acquire(ref square);
        Assert.True(harness.Worker.Run(() => harness.Images.TryClearImageFromBuffer(address, 0x4000, 0x11111111)));
        Assert.True(harness.Image(squareId).IsGpuModified);

        var wide = LinearRequest(address, 0x4000, Format.R32Uint, GuestPixelFormat.Bits32UInt, GuestImageType.Color2D, new Extent3D(128, 32, 1), 1, 4, 1);
        var wideId = harness.Acquire(ref wide);
        Assert.NotEqual(squareId, wideId);
        Assert.False(harness.Image(squareId).IsGpuModified);
        Assert.All(harness.ReadImageBytes(harness.Image(wideId)).Chunk(4), word => Assert.Equal(Bytes(0x11111111u), word));

        Assert.True(harness.Cache.DownloadToCpu(address, 0x4000));
        Assert.Equal(0x11111111u, harness.ReadUInt32(address));
        Assert.Equal(0x11111111u, harness.ReadUInt32(address + 0x3FFC));
        harness.Shutdown();
    }

    // A texture made from guest memory before an image of another shape draws into that memory (a transient heap:
    // Ghost of Yotei's upscaler samples R16F 1080p memory that its dynamic-resolution R8 targets draw each frame)
    // reads what the GPU wrote there since, frame after frame, as unified memory shows it.
    [Fact]
    public unsafe void ATextureOverMemoryAnImageOfAnotherShapeDrawsLater_ReadsEachNewerWrite()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var texture = LinearRequest(address, 0x4000, Format.R32Uint, GuestPixelFormat.Bits32UInt, GuestImageType.Color2D, new Extent3D(128, 32, 1), 1, 4, 1);
        var textureId = harness.Acquire(ref texture);
        Assert.All(harness.ReadImageBytes(harness.Image(textureId)).Chunk(4), word => Assert.Equal(Bytes(0u), word));
        var use = new ImageSliceUse(textureId, harness.Image(textureId), texture);
        int Touch() => harness.Worker.Run(() => harness.Images.TouchSliceTextures([use, use]));
        Assert.Equal(2, Touch());

        var target = AsColorTarget(LinearRequest(address, 0x4000, Format.R32Uint, GuestPixelFormat.Bits32UInt, GuestImageType.Color2D, new Extent3D(64, 64, 1), 1, 4, 1));
        var targetId = harness.Acquire(ref target);
        Assert.NotEqual(textureId, targetId);
        foreach (var value in new[] { 0x11111111u, 0x22222222u })
        {
            harness.Worker.Run(() =>
            {
                var image = harness.Image(targetId);
                var command = new CommandBuffer(harness.Scheduler.Current.Handle);
                image.Transition(AccessFlags.TransferWriteBit, null, command);
                var range = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1);
                var clear = new ClearColorValue { Uint32_0 = value, Uint32_1 = value, Uint32_2 = value, Uint32_3 = value };
                _vulkan.Vk.CmdClearColorImage(command, image.Backing.Handle, ImageLayout.General, &clear, 1, &range);
                harness.Images.MarkGpuWritten(targetId);
            });

            Assert.Equal(0, Touch());
            var again = texture;
            Assert.Equal(textureId, harness.Acquire(ref again));
            Assert.All(harness.ReadImageBytes(harness.Image(textureId)).Chunk(4), word => Assert.Equal(Bytes(value), word));
        }

        harness.Shutdown();
    }

    // The same texture bound again by a memoized shader stage, which reuses the acquired view unless the cache says
    // the texture changed: an image of another shape that drew into its memory since is such a change.
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void AMemoizedTextureOverMemoryAnImageOfAnotherLayoutDrawsLater_ReadsEachNewerWrite(bool textureAlreadyWritten, bool sameExtent)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var texture = LinearRequest(address, 0x4000, Format.R32Uint, GuestPixelFormat.Bits32UInt, GuestImageType.Color2D, new Extent3D(128, 32, 1), 1, 4, 1);
        var textureId = harness.Acquire(ref texture);
        var target = sameExtent
            ? AsColorTarget(texture)
            : AsColorTarget(LinearRequest(address, 0x4000, Format.R32Uint, GuestPixelFormat.Bits32UInt, GuestImageType.Color2D, new Extent3D(64, 64, 1), 1, 4, 1));
        if (sameExtent)
            target.Description.TileMode = GuestTileMode.Standard4KB;
        var targetId = harness.Acquire(ref target);
        Assert.NotEqual(textureId, targetId);
        if (textureAlreadyWritten)
        {
            ClearColor(harness, textureId, 0x00000000u);
            Assert.True(harness.Image(textureId).IsGpuModified);
        }

        foreach (var value in new[] { 0x11111111u, 0x22222222u })
        {
            ClearColor(harness, targetId, value);
            ReuseOrAcquireTexture(harness, textureId, texture);
            Assert.All(harness.ReadImageBytes(harness.Image(textureId)).Chunk(4), word => Assert.Equal(Bytes(value), word));
        }

        harness.Shutdown();
    }

    [Fact]
    public unsafe void ANewerWriteToTheSameGuestLayoutPreservesTexelPositionsAcrossTransferLayouts()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        const int width = 128, height = 32, bytesPerTexel = 4;
        var address = harness.MapBacked(0x10000, ReadWrite);
        var texture = LinearRequest(address, width * height * bytesPerTexel, Format.R32Uint, GuestPixelFormat.Bits32UInt,
            GuestImageType.Color2D, new Extent3D(width, height, 1), 1, bytesPerTexel, 1);
        texture.Description.GuestLayoutKey = 1;
        var textureId = harness.Acquire(ref texture);
        var target = AsColorTarget(texture);
        target.Description.TileMode = GuestTileMode.Standard4KB;
        var targetId = harness.Acquire(ref target);
        Assert.NotEqual(textureId, targetId);
        ClearColor(harness, textureId, 0xFFFFFFFFu);

        var texels = new byte[width * height * bytesPerTexel];
        for (var row = 0; row < height; row++)
        {
            for (var column = 0; column < width; column++)
            {
                var offset = (row * width + column) * bytesPerTexel;
                texels[offset] = (byte)column;
                texels[offset + 1] = (byte)row;
            }
        }

        var image = harness.Image(targetId);
        harness.Worker.Run(() =>
        {
            using var upload = new GpuBuffer(harness.Vulkan.DeviceInfo, harness.Scheduler, GpuBufferUsage.Upload, 0, GpuBuffer.AllFlags, (ulong)texels.Length);
            upload.Write(0, texels);
            upload.Flush(0, (ulong)texels.Length);
            var command = new CommandBuffer(harness.Scheduler.Current.Handle);
            image.Transition(AccessFlags.TransferWriteBit, null, command);
            var region = new BufferImageCopy
            {
                ImageSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
                ImageExtent = new Extent3D(width, height, 1),
            };
            harness.Vulkan.Vk.CmdCopyBufferToImage(command, upload.Handle, image.Backing.Handle, ImageLayout.General, 1, &region);
            harness.Scheduler.Finish();
        });
        harness.MarkGpuWritten(targetId);

        ReuseOrAcquireTexture(harness, textureId, texture);
        Assert.Equal(texels, harness.ReadImageBytes(harness.Image(textureId)));
        harness.Shutdown();
    }

    // The other image may share the texture's extent and pitch and differ only in texel size (Ghost of Yotei's upscaler
    // samples an R16F 1080p texture over the memory of an R8 1080p target): its bytes are still laid out differently.
    [Fact]
    public void AMemoizedTextureOverATargetOfAnotherTexelSize_ReadsEachNewerWrite()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var texture = LinearRequest(address, 0x1000, Format.R16Uint, GuestPixelFormat.Bits16UInt, GuestImageType.Color2D, new Extent3D(64, 32, 1), 1, 2, 1);
        var textureId = harness.Acquire(ref texture);
        var target = AsColorTarget(LinearRequest(address, 0x800, Format.R8Uint, GuestPixelFormat.Bits8UInt, GuestImageType.Color2D, new Extent3D(64, 32, 1), 1, 1, 1));
        var targetId = harness.Acquire(ref target);
        Assert.NotEqual(textureId, targetId);
        foreach (var value in new[] { 0x11u, 0x22u })
        {
            ClearColor(harness, targetId, value);
            ReuseOrAcquireTexture(harness, textureId, texture);
            // The target's 64-byte rows land 256 bytes apart (its linear row alignment); the texture shows them there.
            var bytes = harness.ReadImageBytes(harness.Image(textureId));
            for (var row = 0; row < 16; row++)
            {
                Assert.All(bytes.Skip(row * 256).Take(64), b => Assert.Equal((byte)value, b));
            }
        }

        harness.Shutdown();
    }

    // A dynamic-resolution title draws one surface at alternating sizes, each its own image, and samples the size of
    // the moment. A size that already exists takes the shared rectangle of the newer size as a new one does, instead
    // of the contents from the last time the title used that size (Ghost of Yotei's temporal passes when moving).
    [Fact]
    public void AnExistingSizeOfASurfaceReadAfterAnotherSizeDrew_TakesTheNewerSharedRectangle()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x30000, ReadWrite);
        var large = AsColorTarget(LinearRequest(address, 0x10, Format.R32Uint, GuestPixelFormat.Bits32UInt, GuestImageType.Color2D, new Extent3D(4, 1, 1), 1, 4, 1));
        var largeId = harness.Acquire(ref large);
        ClearColor(harness, largeId, 0x11111111u);

        var small = large;
        small.Description.Data = new GuestSpan(address, 0x8);
        small.Description.Extent = new Extent3D(2, 1, 1);
        small.Description.Pitch = 2;
        small.Description.MipLayout[0] = new MipLevelLayout { Offset = 0, Size = 0x8, Pitch = 2, Height = 1 };
        var smallId = harness.Acquire(ref small);
        Assert.NotEqual(largeId, smallId);
        ClearColor(harness, smallId, 0x33333333u);
        var sampled = small;
        sampled.Role = ImageRole.Texture;
        sampled.View = sampled.View with { Usage = ImageUsageFlags.SampledBit };
        Assert.Equal(smallId, harness.Acquire(ref sampled));
        Assert.Equal(Bytes(0x33333333u, 0x33333333u), harness.ReadImageBytes(harness.Image(smallId)));

        var largeAgain = large;
        Assert.Equal(largeId, harness.Acquire(ref largeAgain));
        ClearColor(harness, largeId, 0x22222222u);
        ReuseOrAcquireTexture(harness, smallId, sampled);
        Assert.Equal(Bytes(0x22222222u, 0x22222222u), harness.ReadImageBytes(harness.Image(smallId)));

        var sampledAgain = sampled;
        Assert.Equal(smallId, harness.Acquire(ref sampledAgain));
        Assert.Equal(Bytes(0x22222222u, 0x22222222u), harness.ReadImageBytes(harness.Image(smallId)));
        harness.Shutdown();
    }

    // As the presenter binds a memoized stage's texture: the acquired view is reused when the cache allows it.
    private static void ReuseOrAcquireTexture(CacheHarness harness, ResourceSlotIdentifier imageIdentifier, ImageRequest request) =>
        harness.Worker.Run(() =>
        {
            if (!harness.Images.TryReuseAcquired(imageIdentifier, harness.Image(imageIdentifier).Backing.Handle.Handle))
            {
                harness.Images.AcquireTextureView(imageIdentifier, request);
            }
        });

    private unsafe void ClearColor(CacheHarness harness, ResourceSlotIdentifier imageIdentifier, uint value) =>
        harness.Worker.Run(() =>
        {
            var image = harness.Image(imageIdentifier);
            var command = new CommandBuffer(harness.Scheduler.Current.Handle);
            image.Transition(AccessFlags.TransferWriteBit, null, command);
            var range = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1);
            var clear = new ClearColorValue { Uint32_0 = value, Uint32_1 = value, Uint32_2 = value, Uint32_3 = value };
            _vulkan!.Vk.CmdClearColorImage(command, image.Backing.Handle, ImageLayout.General, &clear, 1, &range);
            harness.Images.MarkGpuWritten(imageIdentifier);
        });

    [Fact]
    public void FullColorClear_SkipsSourceBufferAndRetainsWriteObservation()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        ImageClearBacking? backing = null;
        using var harness = new CacheHarness(_vulkan, backing: memory => backing = new ImageClearBacking(memory));
        var address = harness.MapBacked(0x10000, ReadWrite);
        harness.Write(address, Bytes(0x01020304u));
        var request = Color32(address);
        var imageIdentifier = harness.Find(ref request);
        var bufferCount = harness.Cache.BufferCount;
        var readCount = backing!.ReadCount;
        Assert.True(harness.Image(imageIdentifier).IsCpuDirty);

        Assert.True(harness.Worker.Run(() => harness.Images.TryClearImageFromBuffer(address, 4, 0xaabbccddu)));

        Assert.Equal(bufferCount, harness.Cache.BufferCount);
        Assert.Equal(readCount, backing.ReadCount);
        Assert.False(harness.Image(imageIdentifier).IsCpuDirty);
        Assert.True(harness.Image(imageIdentifier).IsGpuModified);
        Assert.True(harness.Image(imageIdentifier).IsWatched);
        Assert.Equal(Bytes(0xaabbccddu), harness.ReadImageBytes(harness.Image(imageIdentifier)));
        Assert.True(harness.WriteFault(address));
        Assert.True(harness.Image(imageIdentifier).IsCpuDirty);
        harness.Shutdown();
    }

    private sealed class ImageClearBacking(IGuestBackedSpace inner) : IGuestBackedSpace
    {
        public ulong CountsFrom;
        public int ReadCount { get; private set; }

        public bool TryHoldRange(ulong address, ulong size) => inner.TryHoldRange(address, size);
        public bool TryHoldRangeAtOrAbove(ulong searchStart, ulong size, ulong alignment, out ulong address) =>
            inner.TryHoldRangeAtOrAbove(searchStart, size, alignment, out address);
        public bool TryMapBacked(ulong address, ulong size, ulong backingOffset, GuestPageProtection protection, out HostViewFailure failure) =>
            inner.TryMapBacked(address, size, backingOffset, protection, out failure);
        public bool TryUnmapBacked(ulong address, ulong size) => inner.TryUnmapBacked(address, size);
        public bool TryClearBacking(ulong offset, ulong size) => inner.TryClearBacking(offset, size);
        public bool IsBackedView(ulong address) => inner.IsBackedView(address);
        public bool IsBackedRange(ulong address, ulong size) => inner.IsBackedRange(address, size);
        public bool TryWriteBacking(ulong address, ReadOnlySpan<byte> data) => inner.TryWriteBacking(address, data);

        public bool TryReadBacking(ulong address, Span<byte> data)
        {
            if (address >= CountsFrom) ReadCount++;
            return inner.TryReadBacking(address, data);
        }
    }

    [Theory]
    [InlineData(Format.R16G16Sfloat, GuestPixelFormat.Bits16_16Float, 4u, 0x3c00bc00u)]
    [InlineData(Format.R16G16B16A16Sfloat, GuestPixelFormat.Bits16_16_16_16Float, 8u, 0x3c00bc00u)]
    [InlineData(Format.R16G16B16A16Sfloat, GuestPixelFormat.Bits16_16_16_16Float, 8u, 0x80000001u)]
    [InlineData(Format.R32G32Uint, GuestPixelFormat.Bits32_32UInt, 8u, 0xdeadbeefu)]
    [InlineData(Format.R32G32B32A32Uint, GuestPixelFormat.Bits32_32_32_32UInt, 16u, 0xdeadbeefu)]
    public void FullColorBufferFillPreservesRawWords(Format format, GuestPixelFormat guestFormat, uint bytesPerTexel, uint word)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var request = LinearRequest(address, bytesPerTexel, format, guestFormat, GuestImageType.Color2D,
            new Extent3D(1, 1, 1), 1, bytesPerTexel, 1);
        var image = harness.Find(ref request);
        Assert.True(harness.Worker.Run(() => harness.Images.TryClearImageFromBuffer(address, bytesPerTexel, word)));
        Assert.Equal(Bytes(Enumerable.Repeat(word, (int)bytesPerTexel / 4).ToArray()), harness.ReadImageBytes(harness.Image(image)));
        Assert.True(harness.Image(image).IsGpuModified);
        harness.Shutdown();
    }

    [Fact]
    public void HalfFloatNaNBufferFillFallsBackWithoutChangingImageOwnership()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var request = LinearRequest(address, 8, Format.R16G16B16A16Sfloat, GuestPixelFormat.Bits16_16_16_16Float,
            GuestImageType.Color2D, new Extent3D(1, 1, 1), 1, 8, 1);
        var image = harness.Find(ref request);
        Assert.True(harness.Image(image).IsCpuDirty);
        Assert.False(harness.Worker.Run(() => harness.Images.TryClearImageFromBuffer(address, 8, 0x7e003c00u)));
        Assert.True(harness.Image(image).IsCpuDirty);
        Assert.False(harness.Image(image).IsGpuModified);
        harness.Shutdown();
    }

    [Fact]
    public void HalfFloatBufferFillStillRequiresAnExactRange()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var request = LinearRequest(address, 16, Format.R16G16B16A16Sfloat, GuestPixelFormat.Bits16_16_16_16Float,
            GuestImageType.Color2D, new Extent3D(2, 1, 1), 1, 8, 1);
        var image = harness.Find(ref request);
        Assert.False(harness.Worker.Run(() => harness.Images.TryClearImageFromBuffer(address + 8, 8, 0x3c00bc00u)));
        Assert.False(harness.Worker.Run(() => harness.Images.TryClearImageFromBuffer(address, 20, 0x3c00bc00u)));
        Assert.True(harness.Image(image).IsCpuDirty);
        Assert.False(harness.Image(image).IsGpuModified);
        harness.Shutdown();
    }

    [Fact]
    public void PartialPage_BufferAndImageShareOneTrackerPage()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var imageAddress = address + 0xa000;
        var bufferAddress = address + 0xa010;
        var cleanAddress = address + 0xa020;
        harness.Write(cleanAddress, Bytes(0xabcdef01u));
        harness.Worker.Run(() =>
        {
            var (buffer, _) = harness.Cache.ObtainBuffer(imageAddress, 4, isWritten: true);
            Assert.NotNull(buffer);
            harness.Cache.FillBuffer(imageAddress, 4, 0x31415926u, isGds: false);
            harness.Cache.FillBuffer(bufferAddress, 4, 0x27182818u, isGds: false);
        });

        var partial = Color32(imageAddress);
        var partialId = harness.Find(ref partial);
        Assert.False(harness.Image(partialId).IsGpuModified);
        harness.Worker.Run(() =>
        {
            var (mirror, _) = harness.Cache.ObtainBuffer(imageAddress, 4, isWritten: false, isTexelBuffer: true);
            Assert.NotNull(mirror);
        });
        Assert.False(harness.Image(partialId).IsGpuModified);
        harness.Worker.Run(() => Assert.NotNull(harness.Cache.ObtainBufferForImage(cleanAddress, 4).Buffer));

        Assert.True(harness.ReadFault(bufferAddress));
        Assert.Equal(0x31415926u, harness.ReadUInt32(imageAddress));
        Assert.Equal(0x27182818u, harness.ReadUInt32(bufferAddress));

        Assert.True(harness.WriteFault(cleanAddress));
        harness.Write(cleanAddress, Bytes(0x13579bdfu));
        var (source, sourceOffset) = harness.Worker.Run(() => harness.Cache.ObtainBufferForImage(cleanAddress, 4));
        Assert.NotNull(source);
        Assert.Equal(Bytes(0x13579bdfu), harness.ReadBufferBytes(source, sourceOffset, 4));
        harness.Shutdown();
    }

    [Fact]
    public void SamePageImages_WatchAndInvalidateIndependently()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        harness.Write(address + 0x8000, Bytes(0x01020304u));
        harness.Write(address + 0x8010, Bytes(0x11121314u));
        var first = Color32(address + 0x8000);
        var second = Color32(address + 0x8010);
        var firstId = harness.Acquire(ref first);
        var secondId = harness.Acquire(ref second);
        harness.MarkGpuWritten(firstId);
        harness.MarkGpuWritten(secondId);
        Assert.True(harness.Image(firstId).IsWatched);
        Assert.True(harness.Image(secondId).IsWatched);
        Assert.Equal(HostPageProtection.ReadOnly, harness.Protection(address + 0x8000));

        Assert.Equal(0x01020304u, harness.ReadUInt32(address + 0x8000));
        Assert.Equal(0x11121314u, harness.ReadUInt32(address + 0x8010));
        Assert.True(harness.Image(firstId).IsGpuModified);
        Assert.True(harness.Image(secondId).IsGpuModified);

        Assert.True(harness.WriteFault(address + 0x8080));
        Assert.True(harness.Image(firstId).IsGpuModified);
        Assert.True(harness.Image(secondId).IsGpuModified);
        Assert.False(harness.Image(firstId).IsWatched);
        Assert.False(harness.Image(secondId).IsWatched);
        Assert.True(harness.Image(firstId).IsMaybeCpuDirty);
        Assert.True(harness.Image(secondId).IsMaybeCpuDirty);
        Assert.Equal(HostPageProtection.ReadWrite, harness.Protection(address + 0x8000));

        var retrackedFirst = harness.Acquire(ref first);
        var retrackedSecond = harness.Acquire(ref second);
        var (mirror, _) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address + 0x8000, 4, isWritten: false, isTexelBuffer: true));
        Assert.Equal(firstId, retrackedFirst);
        Assert.Equal(secondId, retrackedSecond);
        Assert.NotNull(mirror);
        Assert.True(harness.Image(firstId).IsWatched);
        Assert.True(harness.Image(secondId).IsWatched);
        Assert.False(harness.Image(firstId).IsCpuDirty);
        Assert.False(harness.Image(secondId).IsCpuDirty);
        Assert.True(harness.Image(firstId).IsGpuModified);
        Assert.True(harness.Image(secondId).IsGpuModified);

        Assert.True(harness.WriteFault(address + 0x8010));
        Assert.True(harness.Image(secondId).IsGpuModified);
        Assert.True(harness.Image(secondId).IsDefinitelyCpuDirty);
        harness.Write(address + 0x8010, Bytes(0xa5a6a7a8u));
        var refreshedSecond = harness.Acquire(ref second);
        Assert.Equal(secondId, refreshedSecond);
        Assert.False(harness.Image(secondId).IsDefinitelyCpuDirty);
        Assert.True(harness.Image(secondId).IsGpuModified);
        Assert.Equal(Bytes(0xa5a6a7a8u), harness.ReadImageBytes(harness.Image(secondId)));
        harness.Shutdown();
    }

    [Fact]
    public void ExactDisjointReplacement_PublishesWithoutDirtyingNeighbors()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x40000, ReadWrite);
        var imageAddress = address + 0x26000;
        var bufferAddress = address + 0x26010;
        harness.Write(imageAddress, Bytes(0x31415926u));
        var publish = Color32(imageAddress);
        var publishId = harness.Acquire(ref publish);
        harness.MarkGpuWritten(publishId);
        harness.Worker.Run(() => harness.Cache.FillBuffer(bufferAddress, 4, 0x27182818u, isGds: false));

        var replacement = publish;
        replacement.Description.PixelFormat = Format.R32Sfloat;
        replacement.Description.GuestFormat = GuestPixelFormat.Bits32Float;
        replacement.View = replacement.View with { Format = Format.R32Sfloat };
        var replacementId = harness.Find(ref replacement, exactFormat: true);
        Assert.True(replacementId.IsValid);
        Assert.NotEqual(publishId, replacementId);
        Assert.False(harness.Cache.HasGpuDirtyBytes(bufferAddress, 4));
        Assert.Equal(0x31415926u, harness.ReadUInt32(imageAddress));
        Assert.Equal(0x27182818u, harness.ReadUInt32(bufferAddress));
        harness.Shutdown();
    }

    [Fact]
    public void StandaloneMultisampleTarget_KeepsWriteOnlyOwnership()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x20000, ReadWrite);
        foreach (var (offset, samples) in new[] { (0x10000UL, 2u), (0x11000UL, 4u) })
        {
            harness.Write(address + offset, new byte[samples * 2]);
            var request = LinearRequest(address + offset, samples * 2, Format.D16Unorm, GuestPixelFormat.Bits16UNorm, GuestImageType.Color2D, new Extent3D(1, 1, 1), 1, 2, samples);
            request = AsDepthTarget(request, Format.D16Unorm);
            var imageIdentifier = harness.Acquire(ref request);
            harness.MarkGpuWritten(imageIdentifier);
            Assert.True(harness.Image(imageIdentifier).IsGpuModified);
            Assert.Equal(0, BitConverter.ToUInt16(harness.Read(address + offset, 2)));
            Assert.True(harness.Image(imageIdentifier).IsGpuModified);
            Assert.True(harness.WriteFault(address + offset));
            Assert.True(harness.Image(imageIdentifier).IsGpuModified);
            Assert.True(harness.Image(imageIdentifier).IsDefinitelyCpuDirty);
        }

        harness.Shutdown();
    }

    [Fact]
    public void UnformattedBufferAlias_KeepsImageOwnership()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var request = Color32(address + 0x5000);
        var imageIdentifier = harness.Acquire(ref request);
        harness.MarkGpuWritten(imageIdentifier);
        var (buffer, _) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address + 0x5000, 4, isWritten: false));
        Assert.NotNull(buffer);
        Assert.True(harness.Image(imageIdentifier).IsGpuModified);
        Assert.False(harness.Image(imageIdentifier).IsBufferModified);
        harness.Shutdown();
    }

    [Fact]
    public void Replacement_WatchesTheWholeRangeOfTheNewImage()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x20000, ReadWrite);
        var start = address + 0x18000;
        harness.Write(start, new byte[0x2000]);
        harness.Write(start, Bytes(0xcafebabeu));
        harness.Write(start + 0x2000 - 4, Bytes(0x0badf00du));
        var source = Color32(start);
        var sourceId = harness.Acquire(ref source);
        harness.MarkGpuWritten(sourceId);

        var replacement = LinearRequest(start, 0x2000, Format.R32Uint, GuestPixelFormat.Bits32UInt, GuestImageType.Color2D, new Extent3D(1, 1, 1), 2, 4, 1);
        var replacementId = harness.Find(ref replacement);
        Assert.NotEqual(sourceId, replacementId);
        Assert.True(harness.Image(replacementId).IsGpuModified);
        Assert.True(harness.WriteFault(start + 0x1000));
        Assert.True(harness.Image(replacementId).IsGpuModified);
        Assert.True(harness.Image(replacementId).IsDefinitelyCpuDirty);
        Assert.Equal(0xcafebabeu, harness.ReadUInt32(start));
        Assert.Equal(0x0badf00du, harness.ReadUInt32(start + 0x2000 - 4));
        harness.Shutdown();
    }

    [Fact]
    public void MixedPageSource_UploadsBothOwnershipDomains()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x40000, ReadWrite);
        var source = address + 0x20000;
        const uint width = 1025;
        const ulong size = 0x1004;
        harness.Worker.Run(() => Assert.NotNull(harness.Cache.ObtainBuffer(source, size, isWritten: true).Buffer));
        Assert.True(harness.WriteFault(source));
        harness.Write(source, Bytes(0x1234abcdu));
        harness.Worker.Run(() => harness.Cache.FillBuffer(source + 0x1000, 4, 0x9876fedcu, isGds: false));

        var request = Color32(source, width);
        var imageIdentifier = harness.Acquire(ref request);
        Assert.False(harness.Image(imageIdentifier).IsGpuModified);
        var bytes = harness.ReadImageBytes(harness.Image(imageIdentifier));
        Assert.Equal(0x1234abcdu, BitConverter.ToUInt32(bytes, 0));
        Assert.Equal(0x9876fedcu, BitConverter.ToUInt32(bytes, 0x1000));
        harness.Shutdown();
    }

    [Fact]
    public void BridgedBufferOwners_UploadBothDomains()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x200000, ReadWrite);
        var gpuAddress = address + 0x101000;
        var cpuAddress = address + 0x105000;
        const ulong texel = 16;
        var sourceSize = cpuAddress - gpuAddress + texel;
        var width = (uint)(sourceSize / texel);
        harness.Write(cpuAddress, Bytes(0x56473829u, 0x56473829u, 0x56473829u, 0x56473829u));
        harness.Worker.Run(() =>
        {
            Assert.NotNull(harness.Cache.ObtainBuffer(cpuAddress, texel, isWritten: true).Buffer);
            harness.Cache.FillBuffer(cpuAddress, texel, 0, isGds: false);
        });
        Assert.True(harness.WriteFault(cpuAddress));
        harness.Write(cpuAddress, Bytes(0x56473829u, 0x56473829u, 0x56473829u, 0x56473829u));
        harness.Write(gpuAddress, Bytes(0xa5a5a5a5u, 0xa5a5a5a5u, 0xa5a5a5a5u, 0xa5a5a5a5u));
        var (cpuOwner, gpuOwner) = harness.Worker.Run(() =>
        {
            var (gpu, _) = harness.Cache.ObtainBuffer(gpuAddress, texel, isWritten: true);
            harness.Cache.FillBuffer(gpuAddress, texel, 0x10293847u, isGds: false);
            return (harness.Cache.ObtainBuffer(cpuAddress, texel, isWritten: false).Buffer, gpu);
        });
        Assert.NotSame(cpuOwner, gpuOwner);
        Assert.True(harness.Cache.HasGpuDirtyBytes(gpuAddress, texel));
        Assert.False(harness.Cache.HasGpuDirtyBytes(cpuAddress, texel));

        var request = LinearRequest(gpuAddress, sourceSize, Format.R32G32B32A32Uint, GuestPixelFormat.Bits32_32_32_32UInt, GuestImageType.Color2D, new Extent3D(width, 1, 1), 1, (uint)texel, 1);
        var imageIdentifier = harness.Acquire(ref request);
        var bytes = harness.ReadImageBytes(harness.Image(imageIdentifier));
        Assert.Equal(0x10293847u, BitConverter.ToUInt32(bytes, 0));
        Assert.Equal(0x56473829u, BitConverter.ToUInt32(bytes, bytes.Length - 4));
        harness.Shutdown();
    }

    [Fact]
    public void ByteImageMirror_KeepsOwnership()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x40000, ReadWrite);
        harness.Write(address + 0x24000, [0xac, 0x5a, 0xbd, 0xce]);
        var request = LinearRequest(address + 0x24001, 1, Format.R8Unorm, GuestPixelFormat.Bits8UNorm, GuestImageType.Color2D, new Extent3D(1, 1, 1), 1, 1, 1);
        var imageIdentifier = harness.Acquire(ref request);
        harness.MarkGpuWritten(imageIdentifier);
        var (mirror, _) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address + 0x24001, 1, isWritten: false, isTexelBuffer: true));
        Assert.NotNull(mirror);
        Assert.False(harness.Image(imageIdentifier).IsBufferModified);
        Assert.True(harness.Image(imageIdentifier).IsGpuModified);
        harness.Shutdown();
    }

    [Fact]
    public void Bgra16Target_UploadsTheSwappedHalves()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        harness.Write(address + 0xb000, Bytes((ushort)0x3c00, (ushort)0x4000, (ushort)0x4200, (ushort)0x4400));
        var request = LinearRequest(address + 0xb000, 8, Format.R16G16B16A16Sfloat, GuestPixelFormat.Bits16_16_16_16Float, GuestImageType.Color2D, new Extent3D(1, 1, 1), 1, 8, 1);
        request = AsColorTarget(request);
        request.Description.Bgra16 = true;
        var imageIdentifier = harness.Acquire(ref request);
        Assert.Equal(Bytes(0x40004200u, 0x44003c00u), harness.ReadImageBytes(harness.Image(imageIdentifier)));
        harness.Shutdown();
    }

    [Fact]
    public void SamePageDirtySibling_BlocksTheStaleImageSource()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x400000, ReadWrite);
        var imageAddress = address + 0x334100;
        var siblingAddress = address + 0x334200;
        harness.Worker.Run(() =>
        {
            Assert.NotNull(harness.Cache.ObtainBuffer(siblingAddress, 4, isWritten: true).Buffer);
            harness.Cache.FillBuffer(siblingAddress, 4, 0xc001d00du, isGds: false);
        });
        var exact = Color32(imageAddress);
        var exactId = harness.Acquire(ref exact);
        harness.MarkGpuWritten(exactId);
        Assert.True(harness.Cache.HasGpuDirtyBytes(siblingAddress, 4));
        Assert.False(harness.Cache.HasGpuDirtyBytes(imageAddress, 4));
        Assert.True(harness.Image(exactId).IsGpuModified);

        harness.Worker.Run(() =>
        {
            var (buffer, offset) = harness.Cache.ObtainBuffer(imageAddress, 4, isWritten: true);
            buffer.Fill(offset, 4, 0xc001d00du);
            using var download = new GpuBuffer(harness.Vulkan.DeviceInfo, harness.Scheduler, GpuBufferUsage.DeviceLocal, imageAddress, GpuBuffer.AllFlags, 4);
            Assert.False(harness.Images.TrySynchronizeBufferFromImage(download, imageAddress, 4));
            harness.Scheduler.Finish();
        });
        Assert.True(harness.Cache.TrySynchronizeCpuRead(imageAddress, 4));
        Assert.True(harness.Cache.TrySynchronizeCpuRead(siblingAddress, 4));
        harness.Shutdown();
    }

    [Fact]
    public void PartialUnmap_DeletesTheImage()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var request = LinearRequest(address, 0x2000, Format.R32Uint, GuestPixelFormat.Bits32UInt, GuestImageType.Color2D, new Extent3D(2048, 1, 1), 1, 4, 1);
        var imageIdentifier = harness.Find(ref request);
        Assert.True(imageIdentifier.IsValid);
        harness.Worker.Run(() => harness.ImageStore.Unregister(address, 0x1000));
        Assert.False(harness.Images.Contains(imageIdentifier));
        Assert.Empty(harness.ImagesInRange(address, 0x2000));
        harness.Shutdown();
    }

    // A managed write lands through the backing, where no watch sees it, after an upload made the image clean
    // and watched it again. The memory notifies the image store once more, and the next use uploads the new bytes.
    [Fact]
    public void LandedCpuWrite_MarksAnUploadedImageAgain()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        harness.Write(address, Bytes(1u, 2u, 3u, 4u));
        var request = Color32(address, 4);
        var imageIdentifier = harness.Acquire(ref request);
        Assert.False(harness.Image(imageIdentifier).IsCpuDirty);
        Assert.Equal(HostPageProtection.ReadOnly, harness.Protection(address));

        harness.Write(address + 4, Bytes(0x22u));
        harness.Gpu.MarkCpuWriteLanded(address + 4, 4);

        Assert.True(harness.Image(imageIdentifier).IsDefinitelyCpuDirty);
        Assert.Equal(imageIdentifier, harness.Acquire(ref request));
        Assert.Equal(Bytes(1u, 0x22u, 3u, 4u), harness.ReadImageBytes(harness.Image(imageIdentifier)));
        harness.Shutdown();
    }

    // A formatted write that covers a GPU-written image whole publishes nothing at prepare time; its buffer takes the
    // image's contents when it is obtained, and only then do the images under it lose their ownership. The bytes the
    // shader does not write keep the image's contents.
    [Fact]
    public void AFormattedWriteOverAWholeGpuImageKeepsTheBytesItDoesNotWrite()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var image = Color32(address, 8192);
        var imageId = harness.Acquire(ref image);
        Assert.True(harness.Worker.Run(() => harness.Images.TryClearImageFromBuffer(address, 0x8000, 0x11111111)));
        Assert.True(harness.Image(imageId).IsGpuModified);

        harness.Worker.Run(() =>
        {
            harness.Images.PublishImagesUnderRawWrite(address, 0x8000);
            var (bound, offset) = harness.Cache.ObtainBuffer(address, 0x8000, isWritten: true, isTexelBuffer: true);
            harness.Images.InvalidateMemoryFromGpuAfterPublish(address, 0x8000);
            bound.Fill(offset + 0x3000, 4, 0x55667788);
        });

        Assert.True(harness.Cache.DownloadToCpu(address, 0x8000));
        Assert.Equal(0x11111111u, harness.ReadUInt32(address));
        Assert.Equal(0x55667788u, harness.ReadUInt32(address + 0x3000));
        Assert.Equal(0x11111111u, harness.ReadUInt32(address + 0x7ffc));
        harness.Shutdown();
    }
}
