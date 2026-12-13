// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Buffers;
using Silk.NET.Vulkan;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;

namespace SharpEmu.Libs.Tests.Gpu.Images;

public sealed partial class GuestImageCacheTests
{
    private const int SharedBytes = 0x10000;

    private static ImageRequest Surface(ulong address, uint width, uint height) =>
        LinearRequest(address, width * height * sizeof(uint), Format.R32Uint, GuestPixelFormat.Bits32UInt, GuestImageType.Color2D,
            new Extent3D(width, height, 1), 1, sizeof(uint), 1);

    // Metadata whose keys say the surface is expanded: its contents are its texels.
    private static ImageRequest WithMetadata(CacheHarness harness, ImageRequest request, MetadataKind kind, ulong address)
    {
        if (kind == MetadataKind.None) return request;
        harness.Write(address, Enumerable.Repeat((byte)0xff, 0x1000).ToArray());
        request.Description.Metadata.Kind = kind;
        request.Description.Metadata.Range = new GuestSpan(address, 0x1000);
        return request;
    }

    private static byte[] Noise(int seed, int size = SharedBytes)
    {
        var bytes = new byte[size];
        new System.Random(seed).NextBytes(bytes);
        return bytes;
    }

    // The title overwrites the surfaces' memory: every image over it is loaded again before its next use.
    private static void Overwrite(CacheHarness harness, ulong address, byte[] bytes)
    {
        harness.Write(address, bytes);
        harness.Worker.Run(() => harness.Images.InvalidateMemoryFromGpu(address, (ulong)bytes.Length));
        harness.Images.EndImageUses();
        harness.Finish();
    }

    private static void Share(CacheHarness harness) => harness.Worker.Run(() => harness.Images.ShareOutdatedMemoryForTest());

    private (ResourceSlotIdentifier Wide, ResourceSlotIdentifier Tall) AcquireShared(CacheHarness harness, ref ImageRequest wide, ref ImageRequest tall)
    {
        harness.Write(wide.Description.Data.Address, Noise(1));
        var ids = (harness.Acquire(ref wide), harness.Acquire(ref tall));
        Assert.NotEqual(harness.Image(ids.Item1).Backing.Memory.Handle, harness.Image(ids.Item2).Backing.Memory.Handle);
        harness.Finish();
        Overwrite(harness, wide.Description.Data.Address, Noise(2));
        Share(harness);
        harness.Finish();
        Assert.Equal(harness.Image(ids.Item1).Backing.Memory.Handle, harness.Image(ids.Item2).Backing.Memory.Handle);
        harness.Images.EndImageUses();
        return ids;
    }

    [Theory]
    [InlineData(MetadataKind.None)]
    [InlineData(MetadataKind.Dcc)]
    [InlineData(MetadataKind.Cmask)]
    public void SurfacesInTheSameMemoryTakeTurnsInOneAllocation(MetadataKind metadata)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(2 * SharedBytes, ReadWrite);
        var wide = WithMetadata(harness, Surface(address, 256, 64), metadata, address + SharedBytes);
        var tall = WithMetadata(harness, Surface(address, 128, 128), metadata, address + SharedBytes + 0x1000);
        var (wideId, tallId) = AcquireShared(harness, ref wide, ref tall);
        var memory = harness.Image(wideId).Backing.Memory.Handle;

        for (var turn = 3; turn < 9; turn++)
        {
            var bytes = Noise(turn);
            Overwrite(harness, address, bytes);
            var id = turn % 2 == 0 ? harness.Acquire(ref wide) : harness.Acquire(ref tall);
            Assert.Equal(turn % 2 == 0 ? wideId : tallId, id);
            Assert.Equal(bytes, harness.ReadImageBytes(harness.Image(id)));
            harness.Finish();
        }

        Assert.Equal(memory, harness.Image(wideId).Backing.Memory.Handle);
        Assert.Equal(memory, harness.Image(tallId).Backing.Memory.Handle);
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }

    // Contents are never lost to the other image: not those the GPU wrote, and not a loaded copy still in use.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnImageNeededWhileTheOtherHasContentsGetsItsOwnMemory(bool gpuWritten)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(SharedBytes, ReadWrite);
        var wide = Surface(address, 256, 64);
        var tall = Surface(address, 128, 128);
        var (wideId, tallId) = AcquireShared(harness, ref wide, ref tall);
        harness.Acquire(ref wide);
        if (gpuWritten) harness.MarkGpuWritten(wideId);
        harness.Finish();

        harness.Images.EndImageUses();
        harness.Write(address, Noise(5));
        harness.Acquire(ref tall);
        Assert.NotEqual(harness.Image(wideId).Backing.Memory.Handle, harness.Image(tallId).Backing.Memory.Handle);
        Assert.Equal(Noise(5), harness.ReadImageBytes(harness.Image(tallId)));
        Assert.Equal(Noise(2), harness.ReadImageBytes(harness.Image(wideId)));
        harness.Finish();

        // Both had contents at once, so each keeps the place it has now.
        Overwrite(harness, address, Noise(6));
        Share(harness);
        Assert.NotEqual(harness.Image(wideId).Backing.Memory.Handle, harness.Image(tallId).Backing.Memory.Handle);
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }

    // The first image is outdated again, but the draw that uses it may not be recorded yet.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MemoryUsedByAnOpenDrawDoesNotChangeHands(bool recorded)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(SharedBytes, ReadWrite);
        var wide = Surface(address, 256, 64);
        var tall = Surface(address, 128, 128);
        var (wideId, tallId) = AcquireShared(harness, ref wide, ref tall);
        harness.Acquire(ref wide);
        harness.Worker.Run(() => harness.Images.InvalidateMemoryFromGpu(address, SharedBytes));
        if (recorded) harness.Images.EndImageUses();
        harness.Acquire(ref tall);
        Assert.Equal(recorded, harness.Image(wideId).Backing.Memory.Handle == harness.Image(tallId).Backing.Memory.Handle);
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }

    // The memory changes hands while the GPU may still work on the image that held it: what is left of that work comes first, and
    // the next image starts from an undefined layout. (The synchronization validation layer reports a missing barrier.)
    [Fact]
    public void MemoryChangesHandsInGpuOrder()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(SharedBytes, ReadWrite);
        var wide = Surface(address, 256, 64);
        var tall = Surface(address, 128, 128);
        var (wideId, tallId) = AcquireShared(harness, ref wide, ref tall);
        for (var turn = 3; turn < 9; turn++)
        {
            var bytes = Noise(turn);
            harness.Write(address, bytes);
            harness.Worker.Run(() => harness.Images.InvalidateMemoryFromGpu(address, SharedBytes));
            var changes = !harness.Image(turn % 2 == 0 ? wideId : tallId).HoldsMemory;
            Assert.True(changes || turn == 3);
            harness.Images.EndImageUses();
            var id = turn % 2 == 0 ? harness.Find(ref wide) : harness.Find(ref tall);
            if (changes) Assert.Equal(ImageLayout.Undefined, harness.Image(id).Backing.State.Layout);
            Assert.Null(harness.Image(id).Backing.SubresourceStates);
            id = turn % 2 == 0 ? harness.Acquire(ref wide) : harness.Acquire(ref tall);
            harness.Images.EndImageUses();
            if (turn % 3 == 0) harness.Worker.Run(() => harness.Scheduler.Flush());
        }

        Assert.Equal(harness.Image(wideId).Backing.Memory.Handle, harness.Image(tallId).Backing.Memory.Handle);
        Assert.Equal(Noise(8), harness.ReadImageBytes(harness.Image(wideId)));
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }

    [Fact]
    public void ImagesWithContentsOrHeapViewsKeepTheirMemory()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(SharedBytes, ReadWrite);
        var wide = Surface(address, 256, 64);
        var tall = Surface(address, 128, 128);
        var wideId = harness.Acquire(ref wide);
        var tallId = harness.Acquire(ref tall);
        harness.Finish();
        Share(harness);
        Assert.Null(harness.Image(wideId).Backing.Shared);

        Overwrite(harness, address, Noise(1));
        harness.Image(tallId).HeapChanged = static _ => { };
        Share(harness);
        Assert.Null(harness.Image(wideId).Backing.Shared);
        Assert.Null(harness.Image(tallId).Backing.Shared);
        harness.Image(tallId).HeapChanged = null;
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }

    // The cache counts shared memory once, and it is freed with its last image, whichever goes first.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SharedMemoryIsCountedOnceAndOutlivesTheFirstImageDeleted(bool deleteHolder)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(SharedBytes, ReadWrite);
        var wide = Surface(address, 256, 64);
        var tall = Surface(address, 128, 128);
        var (wideId, tallId) = AcquireShared(harness, ref wide, ref tall);
        Assert.Equal((ulong)SharedBytes, harness.Images.TotalUsedMemory);

        var holderIsWide = harness.Image(wideId).HoldsMemory;
        var deletedId = holderIsWide == deleteHolder ? wideId : tallId;
        var keptId = deletedId == wideId ? tallId : wideId;
        harness.Images.EndImageUses();
        ref var kept = ref (deletedId == wideId ? ref tall : ref wide);
        harness.Worker.Run(() => harness.Images.DeleteImageForTest(deletedId));
        harness.Finish();
        Assert.Equal((ulong)SharedBytes, harness.Images.TotalUsedMemory);

        Assert.Equal(keptId, harness.Acquire(ref kept));
        Assert.Equal(Noise(2), harness.ReadImageBytes(harness.Image(keptId)));
        harness.Finish();
        var live = _vulkan.DeviceInfo.LiveAllocations;
        harness.Worker.Run(() => harness.Images.DeleteImageForTest(keptId));
        harness.Finish();
        Assert.Equal(0UL, harness.Images.TotalUsedMemory);
        Assert.Equal(live - 1, _vulkan.DeviceInfo.LiveAllocations);
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }

    // The clear its keys ask for is the whole contents of a compressed surface, so it takes the memory as a load does.
    [Fact]
    public void ADccClearOfAnImageTakesTheSharedMemory()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(2 * SharedBytes, ReadWrite);
        var wide = WithMetadata(harness, Surface(address, 256, 64), MetadataKind.Dcc, address + SharedBytes);
        var tall = Surface(address, 128, 128);
        var (wideId, tallId) = AcquireShared(harness, ref wide, ref tall);
        harness.Acquire(ref tall);
        Overwrite(harness, address, Noise(4));
        Assert.False(harness.Image(wideId).HoldsMemory);

        harness.Write(address + SharedBytes, new byte[0x1000]);
        Assert.Equal(wideId, harness.Acquire(ref wide));
        Assert.True(harness.Image(wideId).HoldsMemory);
        Assert.Equal(new byte[SharedBytes], harness.ReadImageBytes(harness.Image(wideId)));
        harness.Finish();

        harness.Images.EndImageUses();
        Overwrite(harness, address, Noise(5));
        Assert.Equal(tallId, harness.Acquire(ref tall));
        Assert.Equal(Noise(5), harness.ReadImageBytes(harness.Image(tallId)));
        Assert.Equal(harness.Image(wideId).Backing.Memory.Handle, harness.Image(tallId).Backing.Memory.Handle);
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }

    // Images that fit side by side in a block do not need another one, though the title puts them at the same address.
    [Fact]
    public void ImagesWithContentsLieSideBySideInABlock()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(4 * SharedBytes, ReadWrite);
        var large = Surface(address, 256, 256);
        var wide = Surface(address, 256, 64);
        var tall = Surface(address, 128, 128);
        var largeId = harness.Acquire(ref large);
        var wideId = harness.Acquire(ref wide);
        var tallId = harness.Acquire(ref tall);
        harness.Finish();
        Overwrite(harness, address, Noise(1, 4 * SharedBytes));
        Share(harness);
        harness.Finish();
        Assert.Equal(1, harness.Images.SharedBlockCountForTest);
        Assert.Equal(harness.Image(largeId).Backing.AllocationSize, harness.Images.SharedBlockBytesForTest);
        Assert.Equal(harness.Images.SharedBlockBytesForTest, harness.Images.TotalUsedMemory);

        harness.Images.EndImageUses();
        var first = Noise(1, 4 * SharedBytes).AsSpan(0, SharedBytes).ToArray();
        harness.Acquire(ref wide);
        harness.MarkGpuWritten(wideId);
        harness.Images.EndImageUses();
        harness.Write(address, Noise(2));
        harness.Acquire(ref tall);
        harness.Images.EndImageUses();
        Assert.Equal(1, harness.Images.SharedBlockCountForTest);
        Assert.Equal(first, harness.ReadImageBytes(harness.Image(wideId)));
        Assert.Equal(Noise(2), harness.ReadImageBytes(harness.Image(tallId)));
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }

    // Images that have contents at once find places apart the first time; a frame that repeats the uses makes no new image.
    [Fact]
    public void ARepeatedFrameKeepsItsPlaces()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(SharedBytes, ReadWrite);
        var requests = new[] { Surface(address, 256, 64), Surface(address, 128, 128), Surface(address, 64, 256), Surface(address, 32, 512), Surface(address, 512, 32) };
        var ids = new ResourceSlotIdentifier[requests.Length];
        for (var index = 0; index < requests.Length; index++) ids[index] = harness.Acquire(ref requests[index]);
        harness.Finish();
        ulong[] handles = [];
        var blocks = 0UL;
        for (var frame = 0; frame < 6; frame++)
        {
            var written = Noise(frame);
            Overwrite(harness, address, written);
            Share(harness);
            // Three images have contents at once, then the last two take turns.
            for (var index = 0; index < 3; index++)
            {
                harness.Acquire(ref requests[index]);
                harness.Images.EndImageUses();
            }

            for (var index = 0; index < 3; index++) Assert.Equal(written, harness.ReadImageBytes(harness.Image(ids[index])));
            for (var index = 3; index < 5; index++)
            {
                var bytes = Noise(100 * frame + index);
                Overwrite(harness, address, bytes);
                harness.Acquire(ref requests[index]);
                Assert.Equal(bytes, harness.ReadImageBytes(harness.Image(ids[index])));
                harness.Images.EndImageUses();
            }

            var now = System.Array.ConvertAll(ids, id => harness.Image(id).Backing.Handle.Handle);
            if (frame >= 3)
            {
                Assert.Equal(handles, now);
                Assert.Equal(blocks, harness.Images.SharedBlockBytesForTest);
            }

            (handles, blocks) = (now, harness.Images.SharedBlockBytesForTest);
        }

        Assert.True(blocks <= 4 * SharedBytes, $"{blocks:X}");
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }

    [Fact]
    public void ANewImageStartsInMemoryTheBlocksHave()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(2 * SharedBytes, ReadWrite);
        var wide = Surface(address, 256, 64);
        var tall = Surface(address, 128, 128);
        AcquireShared(harness, ref wide, ref tall);
        var live = _vulkan.DeviceInfo.LiveAllocations;
        harness.Write(address + SharedBytes, Noise(7));
        var apart = Surface(address + SharedBytes, 64, 256);
        var apartId = harness.Acquire(ref apart);
        Assert.Equal(live, _vulkan.DeviceInfo.LiveAllocations);
        Assert.Equal((ulong)SharedBytes, harness.Images.TotalUsedMemory);
        harness.Images.EndImageUses();
        harness.Acquire(ref wide);
        Assert.Equal(Noise(7), harness.ReadImageBytes(harness.Image(apartId)));
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }

    // Memory that only a past scene needed is freed though its images are kept.
    [Fact]
    public void ABlockNoOneUsesIsFreed()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(SharedBytes, ReadWrite);
        var wide = Surface(address, 256, 64);
        var tall = Surface(address, 128, 128);
        var (wideId, tallId) = AcquireShared(harness, ref wide, ref tall);
        harness.Acquire(ref wide);
        harness.Images.EndImageUses();
        harness.Acquire(ref tall);
        harness.Images.EndImageUses();
        Assert.Equal(2, harness.Images.SharedBlockCountForTest);
        Overwrite(harness, address, Noise(9));
        var live = _vulkan.DeviceInfo.LiveAllocations;
        for (var frame = 0; frame < 20; frame++)
        {
            harness.Worker.Run(() => harness.Images.RunGarbageCollector(endsFrame: true));
            harness.Acquire(ref wide);
            Overwrite(harness, address, Noise(9));
        }

        Assert.Equal(1, harness.Images.SharedBlockCountForTest);
        Assert.Equal(live - 1, _vulkan.DeviceInfo.LiveAllocations);
        Assert.Equal((ulong)SharedBytes, harness.Images.TotalUsedMemory);
        harness.Acquire(ref tall);
        Assert.Equal(Noise(9), harness.ReadImageBytes(harness.Image(tallId)));
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }

    // Whatever the order of uses, writes and frames, each image shows the bytes of its last load and no other image's.
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void RandomUsesNeverMixContents(int seed)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        const int units = 8;
        var address = harness.MapBacked(units * SharedBytes, ReadWrite);
        var random = new System.Random(seed);
        var guest = Noise(seed, units * SharedBytes);
        harness.Write(address, guest);
        var requests = new List<ImageRequest>();
        var offsets = new List<int>();
        (uint Width, uint Height)[] shapes = [(256, 64), (128, 128), (64, 256), (256, 128), (128, 256), (512, 64), (256, 256), (512, 128)];
        foreach (var (width, height) in shapes)
        {
            var size = (int)(width * height * sizeof(uint)) / SharedBytes;
            for (var copy = 0; copy < 2; copy++)
            {
                var offset = random.Next(units - size + 1) * SharedBytes;
                if (offsets.Contains(offset) && requests.Exists(r => r.Description.Data.Address == address + (ulong)offset && r.Description.Extent.Width == width && r.Description.Extent.Height == height)) continue;
                requests.Add(Surface(address + (ulong)offset, width, height));
                offsets.Add(offset);
            }
        }

        var loaded = new Dictionary<int, (ResourceSlotIdentifier Id, byte[] Bytes)>();
        void Check(int index)
        {
            if (harness.Images.TryGetImage(loaded[index].Id, out var image) && image.Registered && !image.IsBufferModified && image.Description.Data.Address == requests[index].Description.Data.Address)
                Assert.Equal(loaded[index].Bytes, harness.ReadImageBytes(image));
        }

        var checkedLive = 0;
        for (var step = 0; step < 400; step++)
        {
            switch (random.Next(8))
            {
                case 0 or 1:
                    var first = random.Next(units);
                    var bytes = Noise(step + 1000 * seed, random.Next(1, units - first + 1) * SharedBytes);
                    bytes.CopyTo(guest, first * SharedBytes);
                    var at = address + (ulong)(first * SharedBytes);
                    harness.Write(at, bytes);
                    harness.Worker.Run(() => harness.Images.InvalidateMemoryFromGpu(at, (ulong)bytes.Length));
                    break;
                case 2:
                    harness.Worker.Run(() => harness.Images.RunGarbageCollector(endsFrame: true));
                    break;
                case 3 when loaded.Count != 0:
                    foreach (var index in loaded.Keys)
                    {
                        Check(index);
                        checkedLive++;
                    }

                    break;
                default:
                    var used = random.Next(requests.Count);
                    var request = requests[used];
                    var id = harness.Acquire(ref request);
                    var size = (int)request.Description.Data.Size;
                    loaded[used] = (id, guest.AsSpan(offsets[used], size).ToArray());
                    Check(used);
                    if (random.Next(3) != 0) harness.Images.EndImageUses();
                    if (random.Next(5) == 0) harness.Worker.Run(() => harness.Scheduler.Flush());
                    break;
            }
        }

        Assert.True(checkedLive > 50);
        Assert.NotEqual(0, harness.Images.SharedBlockCountForTest);
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }

    // A recording thread cannot take the memory, so it leaves the image to the render thread.
    [Fact]
    public void ASliceDoesNotPrepareAnImageThatDoesNotHoldItsMemory()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(SharedBytes, ReadWrite);
        var wide = Surface(address, 256, 64);
        var tall = Surface(address, 128, 128);
        var (wideId, tallId) = AcquireShared(harness, ref wide, ref tall);
        harness.Acquire(ref wide);
        Assert.True(harness.Images.TryPrepareTextureViewForSlice(wideId, wide, out _));
        Assert.False(harness.Images.TryPrepareTextureViewForSlice(tallId, tall, out _));
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }
}
