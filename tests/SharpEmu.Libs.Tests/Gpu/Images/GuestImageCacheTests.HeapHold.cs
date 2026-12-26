// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Buffers;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;

namespace SharpEmu.Libs.Tests.Gpu.Images;

public sealed partial class GuestImageCacheTests
{
    [Fact]
    public void RetiredHeapImageReleasesItsDeviceMemoryUnderPressure()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(65536, ReadWrite);
        var request = GrowthRequest(address, 1, GuestTileMode.Linear);
        var id = harness.Acquire(ref request);
        var held = harness.Image(id);
        held.HeapChanged = static _ => { };
        harness.Finish();
        var live = _vulkan.DeviceInfo.LiveAllocations;
        harness.Worker.Run(() =>
        {
            harness.Images.SetCollectionThresholds(1, 1, 1, 200);
            harness.Images.DeleteImageForTest(id);
        });
        harness.Finish();
        Assert.Equal(live, _vulkan.DeviceInfo.LiveAllocations);
        Assert.True(held.Backing.Exists);
        held.HeapChanged = null;
        var erase = Assert.IsType<Action>(held.DeferredErase);
        held.DeferredErase = null;
        harness.Worker.Run(erase);
        harness.Finish();
        Assert.Equal(live - 1, _vulkan.DeviceInfo.LiveAllocations);
        _vulkan.AssertNoValidationMessages();
    }

    // An image moves to a new backing (the budget moving an image placed in system memory to device memory). Descriptor
    // set 1 can still name views of the retired backing, so while the heap holds the image that backing stays allocated
    // past the tick until the heap releases it; without the heap it is freed after the tick.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MovedBackingOfAHeapImageIsFreedOnlyWhenTheHeapReleasesIt(bool heapHeld)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(65536, ReadWrite);
        var request = GrowthRequest(address, 1, GuestTileMode.Linear);
        var id = harness.Acquire(ref request);
        var image = harness.Image(id);
        var changes = 0;
        if (heapHeld) image.HeapChanged = _ => changes++;
        harness.Finish();
        var live = _vulkan.DeviceInfo.LiveAllocations;

        harness.Worker.Run(() => harness.Images.MoveToDeviceMemoryForTest(id));
        harness.Finish();
        Assert.Equal(1, image.BackingGeneration);
        Assert.False(image.Backing.InSystemMemory);
        if (heapHeld)
        {
            Assert.Equal(1, changes);
            Assert.Equal(live + 1, _vulkan.DeviceInfo.LiveAllocations);
            image.HeapChanged = null;
            var release = Assert.IsType<Action>(image.DeferredBackingRelease);
            image.DeferredBackingRelease = null;
            harness.Worker.Run(release);
            harness.Finish();
        }

        Assert.Null(image.DeferredBackingRelease);
        Assert.Equal(live, _vulkan.DeviceInfo.LiveAllocations);
        _vulkan.AssertNoValidationMessages();
    }

    [Fact]
    public void CollectionReclaimsOnlyImagesWhoseHeapEntriesHaveBeenReleased()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(4 * 65536, ReadWrite);
        var heldRequest = GrowthRequest(address, 1, GuestTileMode.Linear);
        var plainRequest = GrowthRequest(address + 2 * 65536, 1, GuestTileMode.Linear);
        var heldId = harness.Acquire(ref heldRequest);
        var plainId = harness.Acquire(ref plainRequest);
        var held = harness.Image(heldId);
        var plain = harness.Image(plainId);
        held.HeapChanged = static _ => { };
        harness.Worker.Run(() =>
        {
            harness.Images.SetCollectionThresholds(1, 1, 1, 200);
            harness.Images.ResetRecency([heldId, plainId], 200);
            harness.Images.RunGarbageCollector();
        });
        harness.Finish();
        Assert.True(held.Registered);
        Assert.Null(held.DeferredErase);
        Assert.False(plain.Backing.Exists);
        held.HeapChanged = null;
        harness.Worker.Run(() =>
        {
            harness.Images.ResetRecency([heldId], 201);
            harness.Images.RunGarbageCollector();
        });
        harness.Finish();
        Assert.False(held.Backing.Exists);
        _vulkan.AssertNoValidationMessages();
    }

    // A heap record can name a texture the guest has unloaded (a table it no longer reads keeps the T#): the heap asks
    // whether the texels could be read before it finds the record's image, since an image of unmapped memory cannot
    // be populated. A streamed texture maps only a prefix of its range, which is enough.
    [Fact]
    public void AnImageRangeIsBackedWhenItsFirstPageIsMapped()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(65536, ReadWrite);

        Assert.True(harness.Images.IsBackedImageRange(new SharpEmu.HLE.GpuMemory.GuestSpan(address, 4096)));
        Assert.True(harness.Images.IsBackedImageRange(new SharpEmu.HLE.GpuMemory.GuestSpan(address, 4 * 65536)));
        Assert.False(harness.Images.IsBackedImageRange(new SharpEmu.HLE.GpuMemory.GuestSpan(address + 16 * 65536, 4096)));
        Assert.False(harness.Images.IsBackedImageRange(new SharpEmu.HLE.GpuMemory.GuestSpan(0, 0)));
        Assert.False(harness.Images.IsBackedImageRange(new SharpEmu.HLE.GpuMemory.GuestSpan(0x0000_2045_2881_9A00, 0x1000)));
        harness.Shutdown();
    }

    // The heap's record scan makes an image only of a T# whose texels the upload can read. An image from level 0 reads
    // its whole range, so a mapped first page is not enough (Rayman Legends Retold: a 512x512 texture whose last half
    // was unmapped failed its upload); a streamed texture reads only the prefix of its resident levels.
    [Fact]
    public void AnImageIsMadeOnlyOfATextureWhoseReadBytesAreMapped()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(65536, ReadWrite);

        var mapped = GrowthRequest(address, 1, GuestTileMode.Linear);
        Assert.True(harness.Images.CanMakeImageOf(mapped));
        mapped.Description.Resources = new SubresourceCount(1, 1u << 20);
        using (ImageRequestBuilders.RejectInvalidDescriptors())
            Assert.Throws<TextureDescriptorRejectedException>(() => CachedImage.Configure(_vulkan.DeviceInfo, mapped.Description));
        var partlyMapped = GrowthRequest(address, 2, GuestTileMode.Linear);
        Assert.False(harness.Images.CanMakeImageOf(partlyMapped));
        partlyMapped.Description.FirstLevel = 1;
        Assert.True(harness.Images.CanMakeImageOf(partlyMapped));
        harness.Shutdown();
    }

    // Rayman Legends Retold unmaps a texture's pages one by one and leaves its T# in the bindless heap: a heap element
    // whose texels are only partly mapped is no image until the guest maps them again.
    [Fact]
    public void ATextureWhoseLaterPagesTheGuestUnmapsHoldsNoMappedTexels()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        Assert.True(harness.Granularity <= 65536);
        var address = harness.MapBacked(2 * 65536, ReadWrite);
        var texture = GrowthRequest(address, 2, GuestTileMode.Linear);
        Assert.True(harness.Images.HoldsMappedTexels(texture.Description));

        harness.Gpu.Unregister(address + 65536, 65536);
        Assert.True(harness.Memory.TryUnmapBacked(address + 65536, 65536));
        Assert.False(harness.Images.HoldsMappedTexels(texture.Description));
        texture.Description.FirstLevel = 1;
        Assert.True(harness.Images.HoldsMappedTexels(texture.Description));
        harness.Shutdown();
    }

    // An image deleted while the bindless heap names its view keeps its memory through completed ticks and is freed
    // after the tick in which the heap lets go of it; an image the heap does not name is freed after its tick.
    [Fact]
    public void HeapHeldImage_IsFreedOnlyAfterTheHeapLetsGo()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(4 * 65536, ReadWrite);
        var heldRequest = GrowthRequest(address, 1, GuestTileMode.Linear);
        var plainRequest = GrowthRequest(address + 2 * 65536, 1, GuestTileMode.Linear);
        var heldId = harness.Acquire(ref heldRequest);
        var plainId = harness.Acquire(ref plainRequest);
        var held = harness.Image(heldId);
        var plain = harness.Image(plainId);
        var changes = 0;
        held.HeapChanged = _ => changes++;

        harness.Worker.Run(() =>
        {
            harness.Images.DeleteImageForTest(heldId);
            harness.Images.DeleteImageForTest(plainId);
        });
        harness.Finish();

        Assert.Equal(1, changes);
        Assert.False(held.Registered);
        Assert.True(held.Backing.Exists);
        Assert.NotNull(held.DeferredErase);
        Assert.False(plain.Backing.Exists);
        Assert.Null(plain.DeferredErase);

        // What the heap does when it rewrites the image's last element.
        held.HeapChanged = null;
        var erase = held.DeferredErase!;
        held.DeferredErase = null;
        harness.Worker.Run(erase);
        Assert.True(held.Backing.Exists);
        harness.Finish();
        Assert.False(held.Backing.Exists);
        _vulkan.AssertNoValidationMessages();
    }
}
