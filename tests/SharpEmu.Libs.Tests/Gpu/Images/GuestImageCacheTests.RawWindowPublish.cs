// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.HLE.Host;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Buffers;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;

namespace SharpEmu.Libs.Tests.Gpu.Images;

// A GPU-written image under a raw writable binding window that covers it whole keeps its GPU ownership and contents (the
// window may never write there). A write proven to cover every byte (a fill) takes the images it covers whole.
public sealed partial class GuestImageCacheTests
{
    // A small R32Uint image of 0x900 bytes, the shape of a screen-tile mask.
    private const int MaskTexels = 576;
    private const ulong MaskBytes = MaskTexels * 4;

    private static ImageRequest Mask(ulong address) => Color32(address, MaskTexels);

    private static ResourceSlotIdentifier GpuWrittenMask(CacheHarness harness, ulong address, uint value)
    {
        var mask = Mask(address);
        var maskId = harness.Acquire(ref mask);
        Assert.True(harness.Worker.Run(() => harness.Images.TryClearImageFromBuffer(address, MaskBytes, value)));
        Assert.True(harness.Image(maskId).IsGpuModified);
        return maskId;
    }

    private static uint[] MaskTexelsOf(CacheHarness harness, ResourceSlotIdentifier maskId, ulong address)
    {
        var again = Mask(address);
        Assert.Equal(maskId, harness.Acquire(ref again));
        var bytes = harness.ReadImageBytes(harness.Image(maskId));
        var texels = new uint[MaskTexels];
        for (var texel = 0; texel < MaskTexels; texel++)
        {
            texels[texel] = BitConverter.ToUInt32(bytes, texel * 4);
        }

        return texels;
    }

    private static void RawWindow(CacheHarness harness, ulong address, ulong size) => harness.Worker.Run(() =>
    {
        harness.Images.PublishImagesUnderRawWrite(address, size);
        _ = harness.Cache.ObtainBuffer(address, size, isWritten: true);
        harness.Images.InvalidateMemoryCopiesFromGpu(address, size);
    });

    // A raw window over a GPU-written image it covers whole: the image stays GPU-owned and is not buffer-modified, so its next use
    // uploads nothing and keeps its own contents.
    [Fact]
    public void GpuImageUnderARawWindow_StaysGpuOwned()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var maskAddress = address + 0x2000;
        var maskId = GpuWrittenMask(harness, maskAddress, 0x11111111);

        RawWindow(harness, address, 0x10000);

        Assert.True(harness.Image(maskId).IsGpuModified);
        Assert.True(harness.Image(maskId).RawWriteAfterGpuWrite);
        Assert.False(harness.Image(maskId).IsBufferModified);
        Assert.All(MaskTexelsOf(harness, maskId, maskAddress), texel => Assert.Equal(0x11111111u, texel));
        Assert.True(harness.Image(maskId).IsGpuModified);
        Assert.False(harness.Image(maskId).IsBufferModified);
        harness.Shutdown();
    }

    // A fill writes every byte of its range: an image it covers whole takes the fill without being published first.
    [Fact]
    public void FillOfEveryByte_TakesAGpuImageItCoversWholeWithoutPublishingIt()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var maskAddress = address + 0x2000;
        var maskId = GpuWrittenMask(harness, maskAddress, 0x11111111);

        harness.Worker.Run(() => harness.Cache.FillBuffer(address + 0x1000, 0x4000, 0x44444444u, isGds: false));

        Assert.False(harness.Image(maskId).IsGpuModified);
        Assert.False(harness.Image(maskId).BufferHoldsGpuContents);
        Assert.All(MaskTexelsOf(harness, maskId, maskAddress), texel => Assert.Equal(0x44444444u, texel));
        harness.Shutdown();
    }

    // A read-only raw binding of exactly a GPU-written image's range reads the image's bytes: they reach memory first, and the worker
    // check asks for the serial publication that does it.
    [Fact]
    public void RawReadOfExactlyAGpuImage_PublishesIt()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var maskAddress = address + 0x2000;
        var maskId = GpuWrittenMask(harness, maskAddress, 0x11111111);

        Assert.True(harness.Images.WouldPublishImagesUnderWrite(maskAddress, MaskBytes, wholeImages: false, exactImages: true));
        var start = GC.GetAllocatedBytesForCurrentThread();
        var publish = harness.Images.WouldPublishImagesUnderWrite(address, 0x10000, wholeImages: false);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - start);
        Assert.False(publish);
        harness.Worker.Run(() => harness.Images.PublishImagesUnderRawRead(maskAddress, MaskBytes));

        Assert.False(harness.Image(maskId).IsGpuModified);
        Assert.True(harness.Image(maskId).BufferHoldsGpuContents);
        harness.Shutdown();
    }

    // A read over part of a GPU-written image publishes it as a write over part of it does.
    [Fact]
    public void RawReadOfPartOfAGpuImage_PublishesIt()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var maskAddress = address + 0x2000;
        var maskId = GpuWrittenMask(harness, maskAddress, 0x11111111);

        Assert.True(harness.Images.WouldPublishImagesUnderWrite(maskAddress + 0x100, 0x400, wholeImages: false, exactImages: true));
        harness.Worker.Run(() => harness.Images.PublishImagesUnderRawRead(maskAddress + 0x100, 0x400));

        Assert.False(harness.Image(maskId).IsGpuModified);
        harness.Shutdown();
    }

    // A read window covering the image whole and more (a heap binding) does not prove it reads the image: it keeps its GPU contents.
    [Fact]
    public void RawReadWindowCoveringAGpuImageWhole_DoesNotPublishIt()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var maskAddress = address + 0x2000;
        var maskId = GpuWrittenMask(harness, maskAddress, 0x11111111);

        Assert.False(harness.Images.WouldPublishImagesUnderWrite(address, 0x10000, wholeImages: false, exactImages: true));
        harness.Worker.Run(() => harness.Images.PublishImagesUnderRawRead(address, 0x10000));

        Assert.True(harness.Image(maskId).IsGpuModified);
        harness.Shutdown();
    }
}
