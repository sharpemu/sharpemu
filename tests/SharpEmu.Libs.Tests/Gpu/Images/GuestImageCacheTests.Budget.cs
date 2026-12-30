// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Reflection;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Buffers;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using Silk.NET.Vulkan;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;

namespace SharpEmu.Libs.Tests.Gpu.Images;

public sealed partial class GuestImageCacheTests
{
    [Fact]
    public void AStencilStorageImageReusesTheBackingOfTheLastOne()
    {
        if (!GatePrerequisites.Ready(_vulkan) || !_vulkan.StorageImageExtendedFormats) return;
        using var harness = new ImageTestHarness(_vulkan);
        using var pool = new ImageBackingPool(harness.Device);
        var description = CachedImageTests.Color2D(64, 64);
        description.PixelFormat = Format.D32SfloatS8Uint;
        description.GuestFormat = GuestPixelFormat.Bits32Float;
        using var depth = new CachedImage(harness.Device, harness.Scheduler, harness.Guest, description, pool);
        ulong first;
        using (var storage = depth.CreateStencilStorageImage(64, 64)) first = storage.Backing.Handle.Handle;
        var allocations = harness.Device.LiveAllocations;

        using var next = depth.CreateStencilStorageImage(64, 64);

        Assert.Equal(first, next.Backing.Handle.Handle);
        Assert.Equal(allocations, harness.Device.LiveAllocations);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CompletedPoolsExpireWithoutBudgetPressureAndRecreateOnDemand(bool replacedInTheHeap)
    {
        if (!GatePrerequisites.Ready(_vulkan) || !ImageBackingPool.Enabled) return;
        using var harness = new CacheHarness(_vulkan);
        var request = Color32(harness.MapBacked(0x10000, ReadWrite));
        var id = harness.Acquire(ref request);
        var cache = harness.Images;
        var image = harness.Image(id);
        if (replacedInTheHeap)
        {
            // The cache is past its own limit, but the card has room.
            image.HeapChanged = static _ => { };
            cache.SetCollectionThresholds(1, 1, ulong.MaxValue, 200);
            typeof(GuestImageCache).GetField("_hasBudget", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(cache, true);
        }

        harness.Worker.Run(() =>
        {
            cache.DeleteImageForTest(id);
            image.HeapChanged = null;
            image.DeferredErase?.Invoke();
            cache.TilerForTest.GetScratchBuffer(8UL << 20);
            Assert.Equal((0UL, 0UL), cache.TrimExpiredPools(Environment.TickCount64));
        });
        harness.Finish();
        harness.Worker.Run(() =>
        {
            var released = cache.TrimExpiredPools(Environment.TickCount64 + 12_000);
            Assert.True(released.Scratch >= 8UL << 20);
            Assert.True(released.Images > 0);
        });
        Assert.True(harness.Acquire(ref request).IsValid);
        harness.Worker.Run(() => cache.TilerForTest.GetScratchBuffer(8UL << 20));
        harness.Finish();
    }

    [Fact]
    public void AnImageOutOfUseStaysWhileTheBudgetHasRoom()
    {
        Assert.True(GuestImageCache.HasRoom(8UL << 30, (8UL << 30) - (1536UL << 20) - 1));
        Assert.False(GuestImageCache.HasRoom(8UL << 30, (8UL << 30) - (1536UL << 20)));
        Assert.False(GuestImageCache.HasRoom(0, 0));
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x400000, ReadWrite);
        var request = Color32(address + 0x330000);
        ResourceSlotIdentifier[] images = [harness.Find(ref request)];
        void PassFrames(bool keepsWithRoom) => harness.Worker.Run(() =>
        {
            harness.Images.SetCollectionThresholds(0, 0, 0, 1, keepsWithRoom);
            harness.Images.ResetRecency(images, 1);
            for (var frame = 0; frame < 200; frame++) harness.Images.RunGarbageCollector(endsFrame: true);
        });

        if (harness.Images.HasRoomForTest) PassFrames(keepsWithRoom: true);
        Assert.True(harness.Images.Contains(images[0]));
        PassFrames(keepsWithRoom: false);
        Assert.False(harness.Images.Contains(images[0]));
        harness.Shutdown();
    }

    [Theory]
    [InlineData(4096, 256)]
    [InlineData(12288, 512)]
    public void TheRoomShortfallCountsOnlyTheBytesPastTheRoom(int budgetMiB, int marginMiB)
    {
        var budget = (ulong)budgetMiB << 20;
        var line = budget - 3 * ((ulong)marginMiB << 20);
        Assert.Equal(0UL, GuestImageCache.RoomShortfall(budget, line));
        Assert.Equal(1UL, GuestImageCache.RoomShortfall(budget, line + 1));
        Assert.Equal(budget - line, GuestImageCache.RoomShortfall(budget, budget));
        Assert.Equal(0UL, GuestImageCache.RoomShortfall(0, budget));
        Assert.Equal(3UL, GuestImageCache.UncoveredShortfall(10, 7));
        Assert.Equal(0UL, GuestImageCache.UncoveredShortfall(10, 11));
    }

    [Fact]
    public void ABudgetShortfallCollectsOnlyTheImagesItNeeds()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        const int count = 8;
        var address = harness.MapBacked(count * 0x4000, ReadWrite);
        var images = new ResourceSlotIdentifier[count];
        for (var index = 0; index < count; index++)
        {
            var request = Color32(address + (ulong)index * 0x4000);
            images[index] = harness.Find(ref request);
        }

        var size = harness.Image(images[0]).Backing.AllocationSize;
        harness.Worker.Run(() =>
        {
            var cache = harness.Images;
            cache.SetCollectionThresholds(0, 0, 0, 200, keepsWithRoom: true);
            cache.ResetRecency(images, 200);
            cache.CollectForBudgetForTest(3 * size, 200);
            Assert.Equal(count - 3, images.Count(cache.Contains));
            cache.CollectForBudgetForTest(0, 200);
            Assert.Equal(count - 3, images.Count(cache.Contains));
        });
        harness.Shutdown();
    }

    [Theory]
    [InlineData(4096, 256)]
    [InlineData(8192, 512)]
    [InlineData(24576, 512)]
    public void BudgetPressureRecoversWithHeadroom(int budgetMiB, int marginMiB)
    {
        var budget = (ulong)budgetMiB << 20;
        var margin = (ulong)marginMiB << 20;
        var near = false;
        Assert.Equal(0UL, GuestImageCache.BudgetReclaimTarget(budget, budget - margin, ref near));
        Assert.False(near);
        Assert.Equal(margin + 1, GuestImageCache.BudgetReclaimTarget(budget, budget - margin + 1, ref near));
        Assert.True(near);
        Assert.Equal(1UL, GuestImageCache.BudgetReclaimTarget(budget, budget - 2 * margin + 1, ref near));
        Assert.Equal(0UL, GuestImageCache.BudgetReclaimTarget(budget, budget - 2 * margin, ref near));
        Assert.False(near);
        Assert.Equal(3 * margin, GuestImageCache.BudgetReclaimTarget(budget, budget + margin, ref near));
        Assert.Equal(0UL, GuestImageCache.BudgetReclaimTarget(0, budget, ref near));
        Assert.False(near);
    }

    [Fact]
    public void BudgetHeadroomCoalescesOnlyUnchangedSubmissions()
    {
        ulong last = 0;
        Assert.True(GuestImageCache.NeedsRecencyScan(true, false, false, 1, ref last));
        Assert.False(GuestImageCache.NeedsRecencyScan(true, false, false, 1, ref last));
        Assert.True(GuestImageCache.NeedsRecencyScan(true, false, false, 2, ref last));
        Assert.True(GuestImageCache.NeedsRecencyScan(true, true, false, 2, ref last));
        Assert.True(GuestImageCache.NeedsRecencyScan(true, false, true, 2, ref last));
        Assert.True(GuestImageCache.NeedsRecencyScan(false, false, false, 2, ref last));
    }

    [Fact]
    public void BudgetTrimsOnlyCompletedTilerScratch()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new ImageTestHarness(_vulkan);
        var device = harness.Device;
        var baseline = device.LiveAllocations;
        harness.Run(() =>
        {
            harness.Tiler.GetScratchBuffer(64);
            harness.Tiler.GetScratchBuffer(64);
            for (uint heap = 0; heap < device.MemoryHeapCount; heap++)
                Assert.Equal(0UL, harness.Tiler.TrimIdleScratch(heap, 1, long.MaxValue));
            harness.Scheduler.Finish();
            for (uint heap = 0; heap < device.MemoryHeapCount; heap++)
            {
                Assert.Equal(0UL, harness.Tiler.TrimIdleScratch(heap, 1, long.MinValue));
                if (harness.Tiler.TrimIdleScratch(heap, 1, long.MaxValue) > 0)
                    break;
            }
            Assert.Equal(baseline + 1, device.LiveAllocations);
        });
        harness.AssertNoValidationMessages();
    }

    [Fact]
    public void BudgetRetirementCoversAShortageOfManySmallTextures()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var fatal = new FatalScope();
        using var harness = new CacheHarness(_vulkan);
        const int count = 40;
        var address = harness.MapBacked(count * 0x4000, ReadWrite);
        var textures = new SharpEmu.Libs.Gpu.Buffers.ResourceSlotIdentifier[count];
        for (var index = 0; index < count; index++)
        {
            var request = Color32(address + (ulong)index * 0x4000);
            textures[index] = harness.Acquire(ref request);
        }

        harness.Worker.Run(() =>
        {
            var cache = harness.Images;
            var backing = harness.Image(textures[0]).Backing;
            cache.ResetRecency(textures, 100);
            Assert.Equal(count * backing.AllocationSize, cache.RetireColdTextures(backing.MemoryHeap, ulong.MaxValue, 5));
        });
        harness.Finish();
        _vulkan.AssertNoValidationMessages();
    }

    // A frame of a world load takes seconds: near the budget a parked image goes after a second, not after eight frames.
    [Fact]
    public void AParkedImageIsReleasedAfterASecondNearTheBudget()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var fatal = new FatalScope();
        using var harness = new CacheHarness(_vulkan);
        const uint width = 128;
        var address = harness.MapBacked(0x20000, ReadWrite);
        var filled = LinearRequest(address, width * width * 4, Format.R32Uint, GuestPixelFormat.Bits32UInt, GuestImageType.Color2D,
            new Extent3D(width, width, 1), 1, 4, 1);
        var id = harness.Acquire(ref filled);
        AgeBeyondTheRemovalWindow(harness, id);
        var inside = LinearRequest(address + 0x8000, 0x4000, Format.R32Uint, GuestPixelFormat.Bits32UInt, GuestImageType.Color2D,
            new Extent3D(64, 64, 1), 1, 4, 1);
        harness.Acquire(ref inside);
        var image = harness.Image(id);
        Assert.True(image.Parked);
        var (tick, parkedAt) = (image.ParkedTick, image.ParkedAtMilliseconds);

        harness.Worker.Run(() => harness.Images.ExpireParkedImagesForTest(tick, parkedAt + 5000, nearBudget: false));
        Assert.True(image.Parked);
        harness.Worker.Run(() => harness.Images.ExpireParkedImagesForTest(tick, parkedAt + 500, nearBudget: true));
        Assert.True(image.Parked);
        harness.Worker.Run(() => harness.Images.ExpireParkedImagesForTest(tick, parkedAt + 1000, nearBudget: true));
        Assert.False(image.Registered);

        harness.Shutdown();
    }

    // An integrated GPU can have device-local memory alone: an image has nowhere to move then.
    private bool HasSystemMemoryFor(CachedImage image)
    {
        var device = _vulkan!.DeviceInfo;
        _vulkan.Vk.GetImageMemoryRequirements(device.Device, image.Backing.Handle, out var requirements);
        return Enumerable.Range(0, (int)device.MemoryTypeCount).Any(type => (requirements.MemoryTypeBits & (1u << type)) != 0 &&
            (device.GetMemoryTypeFlags((uint)type) & MemoryPropertyFlags.DeviceLocalBit) == 0);
    }

    [Fact]
    public void AnUnusedTargetStaysWhereItIsWithoutSystemMemory()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var fatal = new FatalScope();
        using var harness = new CacheHarness(_vulkan);
        var request = AsColorTarget(Color32(harness.MapBacked(0x10000, ReadWrite)));
        var target = harness.Find(ref request);
        ClearColor(harness, target, 0x12345678);
        var image = harness.Image(target);
        var backing = image.Backing.Handle.Handle;
        harness.Finish();
        var device = _vulkan.DeviceInfo;
        try
        {
            device.SimulateExhaustedMemoryType = type => (device.GetMemoryTypeFlags(type) & MemoryPropertyFlags.DeviceLocalBit) == 0;
            harness.Worker.Run(() =>
            {
                harness.Images.ResetRecency([target], 100);
                harness.Images.MoveIdleTargetsOutForTest(ulong.MaxValue, 100);
            });
        }
        finally
        {
            device.SimulateExhaustedMemoryType = null;
        }

        Assert.Equal(0L, (long)typeof(GuestImageCache).GetField("_pendingBudgetBytes", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(harness.Images)!);
        Assert.Equal(backing, image.Backing.Handle.Handle);
        Assert.False(image.Backing.InSystemMemory);
        Assert.Equal(Bytes(0x12345678u), harness.ReadImageBytes(image));
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }

    // Near the budget a target the title stopped using makes room for what the frame reads: only the GPU has its contents,
    // so it moves to system memory, and its next use brings it back.
    [Fact]
    public void AnUnusedTargetMovesToSystemMemoryAndReturnsOnItsNextUse()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var fatal = new FatalScope();
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var idleRequest = AsColorTarget(Color32(address));
        var usedRequest = AsColorTarget(Color32(address + 0x4000));
        var cleanRequest = Color32(address + 0x8000);
        var idle = harness.Find(ref idleRequest);
        var used = harness.Find(ref usedRequest);
        var clean = harness.Acquire(ref cleanRequest);
        ClearColor(harness, idle, 0x12345678);
        ClearColor(harness, used, 0x9ABCDEF0);
        var image = harness.Image(idle);   // looking it up again would count as a use
        if (!HasSystemMemoryFor(image)) return;
        harness.Finish();
        var worker = idleRequest;
        Assert.True(harness.Images.TryFindImageForSlice(ref worker, false, out _));

        // The budget counts its bytes as on their way until the GPU has copied the contents.
        var pending = typeof(GuestImageCache).GetField("_pendingBudgetBytes", BindingFlags.NonPublic | BindingFlags.Instance)!;
        harness.Worker.Run(() =>
        {
            var bytes = (long)image.Backing.AllocationSize;
            harness.Images.ResetRecency([idle, clean], 100);
            harness.Images.MoveIdleTargetsOutForTest(ulong.MaxValue, 100);
            Assert.Equal(bytes, (long)pending.GetValue(harness.Images)!);
        });
        harness.Finish();
        Assert.Equal(0L, (long)pending.GetValue(harness.Images)!);
        Assert.True(image.Backing.InSystemMemory);
        Assert.False(harness.Image(used).Backing.InSystemMemory);
        Assert.False(harness.Image(clean).Backing.InSystemMemory);

        // It stays there while nothing uses it.
        harness.Worker.Run(() => harness.Images.ManageDeviceMemoryForTest(101));
        Assert.True(image.Backing.InSystemMemory);

        Assert.Equal(Bytes(0x12345678u), harness.ReadImageBytes(image));
        // A recording worker cannot move it and leaves its use to the render thread.
        worker = idleRequest;
        Assert.False(harness.Images.TryFindImageForSlice(ref worker, false, out _));
        // The lookup itself brings it back: the pass that uses it must not run on system memory.
        Assert.Equal(idle, harness.Find(ref idleRequest));
        Assert.False(image.Backing.InSystemMemory);
        harness.Worker.Run(() => harness.Images.ManageDeviceMemoryForTest(102));
        harness.Finish();
        Assert.False(image.Backing.InSystemMemory);
        Assert.True(image.IsGpuModified);
        Assert.Equal(Bytes(0x12345678u), harness.ReadImageBytes(image));
        _vulkan.AssertNoValidationMessages();
    }

    // The card refuses the memory for a moved-out target that is used again: one try, then it is used where it is, by recording
    // workers too, and the migration of images in system memory tries again later.
    [Fact]
    public void AMovedOutTargetTheCardHasNoRoomForIsUsedFromSystemMemory()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var fatal = new FatalScope();
        using var harness = new CacheHarness(_vulkan);
        var request = AsColorTarget(Color32(harness.MapBacked(0x10000, ReadWrite)));
        var target = harness.Find(ref request);
        ClearColor(harness, target, 0x12345678);
        var image = harness.Image(target);
        if (!HasSystemMemoryFor(image)) return;
        harness.Finish();
        harness.Worker.Run(() =>
        {
            harness.Images.ResetRecency([target], 100);
            harness.Images.MoveIdleTargetsOutForTest(ulong.MaxValue, 100);
        });
        harness.Finish();
        Assert.True(image.Backing.InSystemMemory);

        var tries = 0;
        try
        {
            _vulkan.DeviceInfo.SimulateExhaustedMemoryType = _ => ++tries > 0;
            Assert.Equal(target, harness.Find(ref request));
            var first = tries;
            Assert.True(first > 0);
            Assert.Equal(target, harness.Find(ref request));
            Assert.Equal(first, tries);
        }
        finally
        {
            _vulkan.DeviceInfo.SimulateExhaustedMemoryType = null;
        }

        Assert.True(image.Backing.InSystemMemory);
        Assert.Equal(1, harness.Images.SystemMemoryImageCount);
        var worker = request;
        Assert.True(harness.Images.TryFindImageForSlice(ref worker, false, out _));
        Assert.Equal(Bytes(0x12345678u), harness.ReadImageBytes(image));
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ALargeUnusedTargetMovesInPartsAndStaysWhenItIsUsedMeanwhile(bool used)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var fatal = new FatalScope();
        using var harness = new CacheHarness(_vulkan);
        var request = AsColorTarget(LinearRequest(harness.MapBacked(0x10000, ReadWrite), 0x4000, Format.R32Uint, GuestPixelFormat.Bits32UInt,
            GuestImageType.Color2D, new Extent3D(64, 64, 1), 1, 4, 1));
        var target = harness.Find(ref request);
        ClearColor(harness, target, 0x12345678);
        var image = harness.Image(target);
        if (!HasSystemMemoryFor(image)) return;
        var expected = Bytes(Enumerable.Repeat(used ? 0x9ABCDEF0u : 0x12345678u, 64 * 64).ToArray());
        harness.Finish();
        harness.Images.StagedMoveBytes = image.Backing.AllocationSize / 4;
        harness.Worker.Run(() =>
        {
            harness.Images.ResetRecency([target], 100);
            harness.Images.MoveIdleTargetsOutForTest(ulong.MaxValue, 1000);
        });
        Assert.False(image.Backing.InSystemMemory);
        harness.Finish();
        if (used)
        {
            ClearColor(harness, target, 0x9ABCDEF0);
        }

        var parts = 1;
        var moving = true;
        while (moving)
        {
            harness.Worker.Run(() => moving = harness.Images.ContinueStagedMoveForTest());
            harness.Finish();
            Assert.True(++parts <= 8);
        }

        Assert.Equal(!used, image.Backing.InSystemMemory);
        Assert.True(used ? parts == 2 : parts >= 4);
        Assert.Equal(0L, (long)typeof(GuestImageCache).GetField("_pendingBudgetBytes", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(harness.Images)!);
        Assert.Equal(expected, harness.ReadImageBytes(image));
        Assert.Equal(target, harness.Find(ref request));
        Assert.False(image.Backing.InSystemMemory);
        Assert.Equal(expected, harness.ReadImageBytes(image));
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }

    [Fact]
    public void BudgetRetirementStopsAtTheTargetAndPreservesOwners()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var modified = Color32(address);
        modified.Description.TileMode = GuestTileMode.Standard4KB;
        var dirty = harness.Find(ref modified);
        harness.MarkGpuWritten(dirty);
        var held = Color32(address + 0x4000);
        var bound = harness.Acquire(ref held);
        var first = Color32(address + 0x8000);
        var second = Color32(address + 0xC000);
        harness.Write(first.Description.Data.Address, Bytes(0x12345678u));
        var clean = harness.Acquire(ref first);
        var other = harness.Acquire(ref second);
        var backing = harness.Image(clean);
        harness.Worker.Run(() =>
        {
            var cache = harness.Images;
            var heap = backing.Backing.MemoryHeap;
            harness.Image(bound).HeapChanged = static _ => { };
            cache.ResetRecency([dirty, bound, clean, other], 100);
            Assert.Equal(0UL, cache.RetireColdTextures(heap, 1, 1));
            Assert.Equal(0UL, cache.RetireColdTextures(uint.MaxValue, 1, 100));
            Assert.Equal(backing.Backing.AllocationSize, cache.RetireColdTextures(heap, 1, 100));
            Assert.True(cache.Contains(dirty) && harness.Image(dirty).IsGpuModified);
            Assert.True(cache.Contains(bound) && cache.Contains(other));
            Assert.False(cache.Contains(clean));
            Assert.True(backing.Backing.Exists);
            harness.Image(bound).HeapChanged = null;
        });
        harness.Finish();
        Assert.False(backing.Backing.Exists);
        var replacement = harness.Acquire(ref first);
        Assert.Equal(Bytes(0x12345678u), harness.ReadImageBytes(harness.Image(replacement)));
        _vulkan.AssertNoValidationMessages();
    }

    [Fact]
    public void BudgetAllocationRetryRequiresImmediateReleaseFromTheFailedHeap()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new ImageTestHarness(_vulkan);
        var device = harness.Device;
        using var pool = new ImageBackingPool(device);
        var description = CachedImageTests.Color2D(16, 16);
        uint heap;
        using (var idle = new CachedImage(device, harness.Scheduler, harness.Guest, description, pool))
            heap = idle.Backing.MemoryHeap;
        var before = device.LiveAllocations;
        Assert.Equal(0UL, pool.Trim(uint.MaxValue, 1, long.MaxValue));
        Assert.Equal(0UL, pool.Trim(heap, 1, long.MinValue));
        var keys = Assert.IsAssignableFrom<System.Collections.IDictionary>(typeof(ImageBackingPool)
            .GetField("_entries", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(pool));
        Assert.Single(keys.Keys);
        using (var reused = new CachedImage(device, harness.Scheduler, harness.Guest, description, pool))
        {
            Assert.Empty(keys.Keys);
            Assert.Equal(before, device.LiveAllocations);
        }
        Assert.Single(keys.Keys);
        var calls = new List<uint>();
        var previous = device.ReleaseIdleMemory;
        try
        {
            var info = new MemoryAllocateInfo { SType = StructureType.MemoryAllocateInfo, AllocationSize = 4096 };
            info.MemoryTypeIndex = Enumerable.Range(0, (int)device.MemoryTypeCount).Select(i => (uint)i).First(i => device.GetMemoryHeapIndex(i) == heap);
            device.ReleaseIdleMemory = (failedHeap, size) => pool.Trim(failedHeap, size, long.MaxValue);
            device.SimulateExhaustedMemoryType = type => { calls.Add(type); return calls.Count == 1; };
            Assert.Equal(Result.Success, device.AllocateMemory(info, out var memory));
            device.FreeMemory(memory);
            Assert.Equal(new[] { info.MemoryTypeIndex, info.MemoryTypeIndex }, calls);
            Assert.Equal(before - 1, device.LiveAllocations);
            Assert.Empty(keys.Keys);
            device.FinishReleases();
            calls.Clear();
            Assert.Equal(Result.ErrorOutOfDeviceMemory, device.AllocateMemory(info, out _));
            Assert.Single(calls);
        }
        finally
        {
            device.ReleaseIdleMemory = previous;
            device.SimulateExhaustedMemoryType = null;
        }
        _vulkan.AssertNoValidationMessages();
    }
}
