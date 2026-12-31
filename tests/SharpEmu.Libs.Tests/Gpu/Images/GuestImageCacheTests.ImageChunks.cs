// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Buffers;
using Silk.NET.Vulkan;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;

namespace SharpEmu.Libs.Tests.Gpu.Images;

public sealed partial class GuestImageCacheTests
{
    private static ImageRequest ChunkTexture(ulong address) =>
        LinearRequest(address, 16384, Format.R8G8B8A8Unorm, GuestPixelFormat.Bits8_8_8_8UNorm,
            GuestImageType.Color2D, new Extent3D(64, 64, 1), 1, 4, 1);

    private static unsafe bool DriverWantsDedicated(GpuDeviceInfo device, CachedImage image)
    {
        var query = new ImageMemoryRequirementsInfo2 { SType = StructureType.ImageMemoryRequirementsInfo2, Image = image.Backing.Handle };
        var hint = new MemoryDedicatedRequirements { SType = StructureType.MemoryDedicatedRequirements };
        var result = new MemoryRequirements2 { SType = StructureType.MemoryRequirements2, PNext = &hint };
        device.Vk.GetImageMemoryRequirements2(device.Device, &query, &result);
        if (!hint.RequiresDedicatedAllocation && !hint.PrefersDedicatedAllocation) return false;
        Assert.Null(image.Backing.Block);
        return true;
    }

    [Fact]
    public void ImageChunksRequireACompleteUploadAndNoDedicatedHint()
    {
        var request = ChunkTexture(ArrayBackedSpace.Base);
        Assert.True(GuestImageCache.CanUploadWholeTexture(request));
        Assert.False(GuestImageCache.CanUploadWholeTexture(AsColorTarget(request)));
        Assert.False(GuestImageCache.CanUploadWholeTexture(AsStorage(request)));
        Assert.False(GuestImageCache.CanUploadWholeTexture(AsDepthTarget(request, Format.D32Sfloat)));
        var original = request.Description;
        request.Description.PixelFormat = Format.D32Sfloat;
        Assert.False(GuestImageCache.CanUploadWholeTexture(request));
        request.Description = original with { Data = default };
        Assert.False(GuestImageCache.CanUploadWholeTexture(request));
        request.Description = original with { FirstLevel = 1 };
        Assert.False(GuestImageCache.CanUploadWholeTexture(request));
        request.Description = original with { Samples = 4 };
        Assert.False(GuestImageCache.CanUploadWholeTexture(request));
        request.Description = original;
        request.Description.Metadata.Compression = DisplayCompression.Dcc256_256_0;
        Assert.False(GuestImageCache.CanUploadWholeTexture(request));

        Assert.True(ImageMemoryChunks.CanPlace(ImageMemoryChunks.MaximumImage, default));
        Assert.False(ImageMemoryChunks.CanPlace(ImageMemoryChunks.MaximumImage + 1, default));
        Assert.False(ImageMemoryChunks.CanPlace(4096, new MemoryDedicatedRequirements { PrefersDedicatedAllocation = true }));
        Assert.False(ImageMemoryChunks.CanPlace(4096, new MemoryDedicatedRequirements { RequiresDedicatedAllocation = true }));
    }

    [Fact]
    public void ImageChunksSplitAlignJoinAndKeepOneEmptyAllocation()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        var device = _vulkan.DeviceInfo;
        var type = Enumerable.Range(0, (int)device.MemoryTypeCount).Select(i => (uint)i)
            .First(i => (device.GetMemoryTypeFlags(i) & MemoryPropertyFlags.DeviceLocalBit) != 0);
        var baseline = device.LiveAllocations;
        using var chunks = new ImageMemoryChunks(device);
        ImageMemoryChunks.Block Take(ulong size, ulong alignment)
        {
            Assert.True(chunks.TryTake(type, new MemoryRequirements { Size = size, Alignment = alignment }, out var block));
            Assert.Equal(0UL, block.Offset % alignment);
            return block;
        }

        var a = Take(1024, 256);
        var b = Take(2048, 4096);
        var c = Take(3072, 1024);
        Assert.Equal(4096UL, b.Offset);
        Assert.Equal(1024UL, c.Offset);
        a.Release();
        b.Release();
        c.Release();
        var full = Take(ImageMemoryChunks.Capacity, 4096);
        Assert.Same(a.Chunk, full.Chunk);
        var extra = Take(1024, 1024);
        Assert.NotSame(full.Chunk, extra.Chunk);
        Assert.Equal(baseline + 2, device.LiveAllocations);
        extra.Release();
        full.Release();
        Assert.Equal(baseline + 1, device.LiveAllocations);
        Assert.Equal(ImageMemoryChunks.Capacity, chunks.UnusedBytes);
        Assert.Equal(0UL, chunks.Trim(uint.MaxValue));
        Assert.Equal(ImageMemoryChunks.Capacity, chunks.Trim(device.GetMemoryHeapIndex(type)));
        Assert.Equal(baseline, device.LiveAllocations);
        Assert.Equal(0UL, chunks.UnusedBytes);
        _vulkan.AssertNoValidationMessages();
    }

    [Fact]
    public void ImageChunksDropTheReserveAndStopGrowingWhenLiveImagesPinHoles()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        var device = _vulkan.DeviceInfo;
        var type = Enumerable.Range(0, (int)device.MemoryTypeCount).Select(i => (uint)i)
            .First(i => (device.GetMemoryTypeFlags(i) & MemoryPropertyFlags.DeviceLocalBit) != 0);
        using var chunks = new ImageMemoryChunks(device);
        var blocks = new ImageMemoryChunks.Block[128];
        var requirements = new MemoryRequirements { Size = 1 << 20, Alignment = 4096 };
        for (int i = 0; i < blocks.Length; i++)
            Assert.True(chunks.TryTake(type, requirements, out blocks[i]));
        Assert.Equal(0UL, chunks.UnusedBytes);
        for (int i = 0; i < 32; i++) blocks[i].Release();
        Assert.Equal(ImageMemoryChunks.Capacity, chunks.UnusedBytes);
        for (int i = 32; i < blocks.Length; i += 2) blocks[i].Release();
        Assert.Equal(48UL << 20, chunks.UnusedBytes);
        requirements.Size = 2 << 20;
        Assert.False(chunks.TryTake(type, requirements, out _));
        for (int i = 33; i < blocks.Length; i += 2) blocks[i].Release();
        Assert.Equal(ImageMemoryChunks.Capacity, chunks.UnusedBytes);
        _vulkan.AssertNoValidationMessages();
    }

    [Fact]
    public void ImageChunksKeepNeighboursIntactAndReuseOnlyAfterRetirement()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        harness.Images.SharesTextureMemory = true;
        var address = harness.MapBacked(0x40000, ReadWrite);
        ResourceSlotIdentifier Make(ulong offset, byte value)
        {
            var request = ChunkTexture(address + offset);
            harness.Write(address + offset, Enumerable.Repeat(value, 16384).ToArray());
            return harness.Find(ref request);
        }

        var first = Make(0, 0x12);
        var second = Make(0x10000, 0x34);
        var a = harness.Image(first);
        var b = harness.Image(second);
        if (DriverWantsDedicated(_vulkan.DeviceInfo, a)) return;
        Assert.NotNull(a.Backing.Block);
        var block = a.Backing.Block.Value;
        Assert.Equal(a.Backing.Memory, b.Backing.Memory);
        Assert.NotEqual(block.Offset, b.Backing.Block!.Value.Offset);
        Assert.All(harness.ReadImageBytes(a), value => Assert.Equal(0x12, value));
        harness.Worker.Run(() => harness.Images.DeleteImageForTest(first));
        var third = Make(0x20000, 0x56);
        Assert.True(a.Backing.Exists);
        Assert.NotEqual(block, harness.Image(third).Backing.Block);
        harness.Finish();
        Assert.False(a.Backing.Exists);
        var fourth = Make(0x30000, 0x78);
        Assert.Equal(block, harness.Image(fourth).Backing.Block);
        Assert.All(harness.ReadImageBytes(b), value => Assert.Equal(0x34, value));
        Assert.All(harness.ReadImageBytes(harness.Image(fourth)), value => Assert.Equal(0x78, value));
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }

    [Fact]
    public void ImageChunksReclaimOnlyWholeColdChunksAndSealThemUntilCompletion()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        harness.Images.SharesTextureMemory = true;
        var address = harness.MapBacked(0x30000, ReadWrite);
        var first = ChunkTexture(address);
        var second = ChunkTexture(address + 0x10000);
        var a = harness.Acquire(ref first);
        var b = harness.Acquire(ref second);
        var image = harness.Image(a);
        if (DriverWantsDedicated(_vulkan.DeviceInfo, image)) return;
        var heap = image.Backing.MemoryHeap;
        Assert.NotNull(image.Backing.Block);
        var chunks = image.Backing.Block.Value.Chunk.Owner;
        var cache = harness.Images;
        harness.Worker.Run(() =>
        {
            cache.ResetRecency([a], 100);
            Assert.Equal(0UL, cache.RetireColdTextures(heap, 1, 5));
            Assert.True(cache.Contains(a) && cache.Contains(b));
            Assert.Equal(0UL, _vulkan.DeviceInfo.ReleaseIdleMemory!(heap, 1));
            cache.ResetRecency([a, b], 100);
            Assert.Equal(ImageMemoryChunks.Capacity, cache.RetireColdTextures(heap, 1, 5));
            Assert.Equal(ImageMemoryChunks.Capacity, chunks.PendingBytes);
            Assert.False(cache.Contains(a) || cache.Contains(b));
        });
        var third = ChunkTexture(address + 0x20000);
        var next = harness.Image(harness.Acquire(ref third));
        Assert.NotEqual(image.Backing.Memory, next.Backing.Memory);
        harness.Finish();
        Assert.Equal(0UL, chunks.PendingBytes);
        Assert.Equal(ImageMemoryChunks.Capacity - next.Backing.AllocationSize, chunks.UnusedBytes);
        harness.Worker.Run(() => cache.DeleteImageForTest(next.RegistrationSlot));
        harness.Finish();
        Assert.Equal(ImageMemoryChunks.Capacity, _vulkan.DeviceInfo.ReleaseIdleMemory!(heap, 1));
        Assert.Equal(0UL, chunks.UnusedBytes);
        _vulkan.AssertNoValidationMessages();
    }

    [Theory]
    [InlineData(8UL << 30, false)]
    [InlineData((8UL << 30) - (16UL << 20), false)]
    [InlineData(10UL << 30, true)]
    [InlineData(12UL << 30, true)]
    public void SmallCardsKeepAnAllocationPerTexture(ulong deviceMemory, bool shares) =>
        Assert.Equal(shares, GuestImageCache.SharesTextureMemoryAt(deviceMemory));

    // A budget scan sees only a part of the images. The images of one allocation can fall into different scans.
    [Fact]
    public void ImageChunksAreReclaimedAcrossScansButNotWithAnImageInUseAgain()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        harness.Images.SharesTextureMemory = true;
        var address = harness.MapBacked(0x20000, ReadWrite);
        var first = ChunkTexture(address);
        var second = ChunkTexture(address + 0x10000);
        var a = harness.Acquire(ref first);
        var b = harness.Acquire(ref second);
        var image = harness.Image(a);
        if (DriverWantsDedicated(_vulkan.DeviceInfo, image)) return;
        var heap = image.Backing.MemoryHeap;
        var cache = harness.Images;
        harness.Worker.Run(() =>
        {
            cache.ResetRecency([a, b], 100);
            Assert.Equal(0UL, cache.RetireColdTextures(heap, 1, 5, maximumCandidates: 1));
            cache.ResetRecency([b], 100);
            Assert.Equal(0UL, cache.RetireColdTextures(heap, 1, 5, maximumCandidates: 1));
            Assert.True(cache.Contains(a) && cache.Contains(b));
            cache.ResetRecency([a, b], 100);
            Assert.Equal(ImageMemoryChunks.Capacity, cache.RetireColdTextures(heap, 1, 5, maximumCandidates: 1));
            Assert.False(cache.Contains(a) || cache.Contains(b));
        });
        harness.Finish();
        _vulkan.AssertNoValidationMessages();
    }

    [Fact]
    public void ImageChunksFollowTheHandleThroughExchangeAndDispose()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        harness.Images.SharesTextureMemory = true;
        var request = ChunkTexture(harness.MapBacked(0x10000, ReadWrite));
        var image = harness.Image(harness.Acquire(ref request));
        harness.Finish();
        if (DriverWantsDedicated(_vulkan.DeviceInfo, image)) return;
        var handle = image.Backing.Handle;
        var block = image.Backing.Block;
        Assert.NotNull(block);
        var owner = block.Value.Chunk.Owner;
        using var replacement = new CachedImage(_vulkan.DeviceInfo, harness.Scheduler, new ArrayBackedSpace(), image.Description, deviceLocalOnly: true);
        Assert.Null(replacement.Backing.Block);
        image.ExchangeBacking(replacement);
        Assert.Equal(handle, replacement.Backing.Handle);
        Assert.Equal(block, replacement.Backing.Block);
        Assert.Null(image.Backing.Block);
        replacement.Dispose();
        Assert.Equal(ImageMemoryChunks.Capacity, owner.UnusedBytes);
        harness.Shutdown();
        Assert.Equal(0UL, owner.UnusedBytes);
        _vulkan.AssertNoValidationMessages();
    }

    [Fact]
    public void ImageChunksFillEveryBcMipOnCreation()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        harness.Images.SharesTextureMemory = true;
        var address = harness.MapBacked(0x100000, ReadWrite);
        var request = ImageRequestBuilders.Texture(RegisterWords.Texture(address, GuestPixelFormat.Bc1UNorm, 256, 256,
            tile: GuestTileMode.Standard64KB, lastLevel: 8, maxMip: 8), StreamedShape).Request;
        harness.Write(address, Enumerable.Repeat((byte)0x5a, (int)request.Description.Data.Size).ToArray());
        var image = harness.Image(harness.Find(ref request));
        if (DriverWantsDedicated(_vulkan.DeviceInfo, image)) return;
        Assert.NotNull(image.Backing.Block);
        Assert.Equal(9u, image.Backing.MipLevels);
        var copies = new BufferImageCopy[9];
        ulong size = 0;
        for (uint level = 0; level < copies.Length; level++)
        {
            var width = 256u >> (int)level;
            copies[level] = new BufferImageCopy
            {
                BufferOffset = size, ImageExtent = new Extent3D(width, width, 1),
                ImageSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, level, 0, 1),
            };
            var blocks = (width + 3) / 4;
            size += blocks * blocks * 8;
        }
        using var reader = new ImageTestHarness(_vulkan, harness.Worker);
        Assert.All(reader.ReadImage(image, copies, size), value => Assert.Equal(0x5a, value));
        _vulkan.AssertNoValidationMessages();
    }

    [Fact]
    public void ImageChunksPackTwoHundredTexturesAndFillBothLayers()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        harness.Images.SharesTextureMemory = true;
        const int count = 200;
        var address = harness.MapBacked(count * 131072, ReadWrite);
        var bytes = new byte[131072];
        new System.Random(31).NextBytes(bytes);
        harness.Write(address, bytes);
        var request = GrowthRequest(address, 2, GuestTileMode.Linear);
        var first = harness.Image(harness.Acquire(ref request));
        if (DriverWantsDedicated(_vulkan.DeviceInfo, first)) return;
        Assert.True(first.Backing.Block.HasValue);
        Assert.Equal(bytes, harness.ReadImageBytes(first));
        var allocations = new HashSet<DeviceMemory> { first.Backing.Memory };
        for (int i = 1; i < count; i++)
        {
            request = GrowthRequest(address + (ulong)i * 131072, 2, GuestTileMode.Linear);
            allocations.Add(harness.Image(harness.Find(ref request)).Backing.Memory);
        }
        Assert.True(allocations.Count < 10);
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }

    [Fact]
    public void ImageChunksFallBackToDedicatedWhenAChunkAllocationFails()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new ImageTestHarness(_vulkan);
        var device = harness.Device;
        using var chunks = new ImageMemoryChunks(device);
        device.FinishReleases();
        var attempts = 0;
        try
        {
            device.SimulateExhaustedMemoryType = _ => ++attempts == 1;
            var request = ChunkTexture(ArrayBackedSpace.Base);
            using var image = new CachedImage(device, harness.Scheduler, harness.Guest, request.Description, null, null, chunks);
            Assert.True(image.Backing.Exists);
            Assert.Null(image.Backing.Block);
            if (!DriverWantsDedicated(device, image))
            {
                Assert.Equal(2, attempts);
                Assert.False(image.Backing.InSystemMemory);
            }
            Assert.Equal(0UL, chunks.UnusedBytes);
        }
        finally
        {
            device.SimulateExhaustedMemoryType = null;
        }
        _vulkan.AssertNoValidationMessages();
    }
}
