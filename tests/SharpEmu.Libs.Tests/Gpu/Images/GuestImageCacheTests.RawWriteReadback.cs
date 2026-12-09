// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Buffers;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;

namespace SharpEmu.Libs.Tests.Gpu.Images;

public sealed partial class GuestImageCacheTests
{
    // A shader writes a raw buffer over the image's memory, and the bytes then reach guest memory.
    private static void ShaderWritesOverImage(CacheHarness harness, ulong address, ulong window = 0x10000)
    {
        harness.Worker.Run(() =>
        {
            harness.Images.PublishImagesUnderRawWrite(address, window);
            var (buffer, offset) = harness.Cache.ObtainBuffer(address, window, isWritten: true);
            harness.Images.InvalidateMemoryCopiesFromGpu(address, window);
            buffer.Fill(offset, window, 0x22222222u);
        });
        harness.ReadFault(address);
        Assert.Equal(0x22222222u, harness.ReadUInt32(address));
    }

    // A buffer reuses a render target's memory and a shader writes it. Once those bytes reached guest memory, a copy out
    // of the range must still take the shader's bytes, not the older image that starts at the same address.
    [Fact]
    public void CopyAfterARawWriteOverAGpuImage_KeepsTheShaderBytes()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x20000, ReadWrite);
        var copy = address + 0x10000;
        GpuWrittenMask(harness, address, 0x11111111);

        ShaderWritesOverImage(harness, address);

        harness.Worker.Run(() => harness.Cache.CopyBuffer(copy, address, 0x10000, dstGds: false, srcGds: false));
        harness.ReadFault(copy);

        Assert.Equal(0x22222222u, harness.ReadUInt32(copy));
        harness.Shutdown();
    }

    // Evicting such an image under memory pressure frees it without writing its older contents back over the shader's bytes.
    [Fact]
    public void CollectionAfterARawWriteOverAGpuImage_KeepsTheShaderBytes()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x20000, ReadWrite);
        var image = GpuWrittenMask(harness, address, 0x11111111);
        var cached = harness.Image(image);
        ShaderWritesOverImage(harness, address);

        harness.Worker.Run(() =>
        {
            harness.Images.SetCollectionThresholds(1, 1, ulong.MaxValue, 1000);
            harness.Images.ResetRecency([image], 1000);
            harness.Images.RunGarbageCollector();
        });
        harness.Finish();
        harness.ReadFault(address);

        Assert.False(cached.Registered);
        Assert.Equal(0x22222222u, harness.ReadUInt32(address));
        harness.Shutdown();
    }

    // An image recreated with more layers, or as part of a larger one, carries the older contents over, so it carries the
    // mark too.
    [Theory]
    [InlineData(0u)]
    [InlineData(1u)]
    public void CollectionOfARecreatedImageAfterARawWrite_KeepsTheShaderBytes(uint sourceLayer)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(8 * 65536, ReadWrite);
        var written = address + sourceLayer * 65536UL;
        var original = GrowthRequest(written, 1, GuestTileMode.Linear);
        var sourceId = harness.Acquire(ref original);
        harness.MarkGpuWritten(sourceId);
        // A window wider than the image: the image stays GPU-owned and is only marked.
        ShaderWritesOverImage(harness, written, 0x20000);
        Assert.True(harness.Image(sourceId).RawWriteAfterGpuWrite);

        var grown = GrowthRequest(address, 2, GuestTileMode.Linear);
        var grownId = harness.Acquire(ref grown);
        Assert.NotEqual(sourceId, grownId);

        harness.Worker.Run(() =>
        {
            harness.Images.SetCollectionThresholds(1, 1, ulong.MaxValue, 1000);
            harness.Images.ResetRecency([grownId], 1000);
            harness.Images.RunGarbageCollector();
        });
        harness.Finish();
        harness.ReadFault(written);

        Assert.Equal(0x22222222u, harness.ReadUInt32(written));
        harness.Shutdown();
    }

    // Only a write of every layer after the raw write makes the image the newer copy again.
    [Fact]
    public void RawWriteMark_LastsUntilEveryLayerIsWrittenAgain()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(2 * 65536, ReadWrite);
        var request = GrowthRequest(address, 2, GuestTileMode.Linear);
        var image = harness.Image(harness.Acquire(ref request));

        harness.Worker.Run(() =>
        {
            image.MarkGpuModified();
            image.MarkRawWriteAfterGpuWrite();

            image.MarkGpuModified(packedAttachment: false, advanceOrder: false);
            Assert.True(image.RawWriteAfterGpuWrite);

            image.MarkGpuModified(packedAttachment: false, firstLayer: 0, layerCount: 1);
            Assert.True(image.RawWriteAfterGpuWrite);

            image.MarkGpuModified(packedAttachment: false, firstLayer: 1, layerCount: 1);
            Assert.False(image.RawWriteAfterGpuWrite);

            image.MarkRawWriteAfterGpuWrite();
            image.MarkGpuModified();
            Assert.False(image.RawWriteAfterGpuWrite);
        });
        harness.Shutdown();
    }
}
