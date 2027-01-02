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
    // Ranges around the border of a GiB, compared with a list of the events.
    [Fact]
    public void LookupEventBlocks_FindEveryLaterEventAndNoneBesideTheirBlocks()
    {
        const ulong block = 16 * 1024;
        var random = new System.Random(7);
        var blocks = new LookupEventBlocks();
        var events = new List<(ulong Begin, ulong End)>();
        (ulong Begin, ulong End) Next()
        {
            var begin = (4UL << 30) - 64 * block + (ulong)random.NextInt64((long)(128 * block));
            return (begin, begin + 1 + (ulong)random.NextInt64((long)(random.Next(8) == 0 ? 90 * block : 3 * block)));
        }

        for (var generation = 1; generation < 2000; generation++)
        {
            var noted = Next();
            blocks.Note(noted.Begin, noted.End, (ulong)generation);
            events.Add(noted);
            var asked = Next();
            var since = random.Next(generation + 1);
            Assert.Equal(events.Skip(since).Any(entry => entry.Begin / block <= (asked.End - 1) / block && asked.Begin / block <= (entry.End - 1) / block),
                blocks.ChangedSince(asked.Begin, asked.End, (ulong)since));
        }

        blocks.Note(ImagePageOwnerTable.AddressSpaceSize - 1, ImagePageOwnerTable.AddressSpaceSize, 2000);
        Assert.True(blocks.ChangedSince(0, ImagePageOwnerTable.AddressSpaceSize, 1999));
        Assert.False(blocks.ChangedSince(0, ImagePageOwnerTable.AddressSpaceSize, 2000));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("00000001,00000002")]
    public void FindImage_ReusesASameBackingLookupUntilTheIndexChanges(string? descriptor)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x20000, ReadWrite);
        harness.Write(address, Bytes(0x44332211u));

        var first = Sampled(address);
        first.TraceTextureDescriptor = descriptor;
        var firstId = harness.Find(ref first);
        var created = Sampled(address);
        created.TraceTextureDescriptor = descriptor;
        Assert.Equal(firstId, harness.Find(ref created));
        for (var image = 0ul; image < 100; image++)
        {
            var elsewhere = Sampled(address + 0x10000 + image * 0x100);
            harness.Find(ref elsewhere);
        }
        var baseline = harness.Images.LookupMemoCounters;

        var repeated = Sampled(address);
        repeated.TraceTextureDescriptor = descriptor is null ? null : new string(descriptor.ToCharArray());
        Assert.Equal(firstId, harness.Find(ref repeated));
        Assert.Equal(baseline.Hits + 1, harness.Images.LookupMemoCounters.Hits);
        Assert.Equal(first.View, repeated.View);

        var stale = new ResourceSlotIdentifier(firstId.Index, firstId.Generation + 1);
        for (var change = 0ul; change < 100; change++)
        {
            var changed = address + (change << 30);
            harness.Images.AddPageOwner(changed, stale);
            Assert.True(harness.Images.RemovePageOwner(changed, stale));
        }
        var afterChange = Sampled(address);
        afterChange.TraceTextureDescriptor = descriptor;
        Assert.Equal(firstId, harness.Find(ref afterChange));
        Assert.Equal(baseline.Hits + 1, harness.Images.LookupMemoCounters.Hits);

        var reusedAgain = Sampled(address);
        reusedAgain.TraceTextureDescriptor = descriptor;
        Assert.Equal(firstId, harness.Find(ref reusedAgain));
        Assert.Equal(baseline.Hits + 2, harness.Images.LookupMemoCounters.Hits);
    }

    [Fact]
    public void FindImage_ADifferentViewIsNotReused()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x20000, ReadWrite);
        harness.Write(address, Bytes(0x44332211u));

        var first = Sampled(address);
        var firstId = harness.Find(ref first);
        var again = Sampled(address);
        harness.Find(ref again);
        var baseline = harness.Images.LookupMemoCounters;

        var swizzled = Sampled(address);
        swizzled.View = swizzled.View with { Mapping = new ComponentMapping(ComponentSwizzle.B, ComponentSwizzle.G, ComponentSwizzle.R, ComponentSwizzle.A) };
        Assert.Equal(firstId, harness.Find(ref swizzled));
        Assert.Equal(ComponentSwizzle.B, swizzled.View.Mapping.R);
        Assert.Equal(baseline.Hits, harness.Images.LookupMemoCounters.Hits);
    }

    // A title submits dozens of command buffers per frame. An image it writes early in a frame and reads late in it
    // is past the removal window of submissions in between, and an unrelated image the frame requested inside its
    // memory deleted it with its contents: its next use uploaded stale guest memory. An image used this frame stays;
    // once its frame has ended, the overlapping request parks it with its contents.
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void FindImage_AnUnrelatedImageInsideAnImageUsedThisFrameKeepsItsContents(int framesEnded)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        const uint width = 128;
        const uint deviceValue = 0x11223344;
        var address = harness.MapBacked(0x20000, ReadWrite);
        var written = LinearRequest(address, width * width * 4, Format.R32Uint, GuestPixelFormat.Bits32UInt, GuestImageType.Color2D,
            new Extent3D(width, width, 1), 1, 4, 1);
        var writtenId = harness.Acquire(ref written);
        Assert.True(harness.Worker.Run(() => harness.Images.TryClearImageFromBuffer(address, width * width * 4, deviceValue)));
        AgeBeyondTheRemovalWindow(harness, writtenId, framesEnded);

        var inside = LinearRequest(address + 0x8000, 0x4000, Format.R32Uint, GuestPixelFormat.Bits32UInt, GuestImageType.Color2D,
            new Extent3D(64, 64, 1), 1, 4, 1);
        harness.Acquire(ref inside);

        Assert.True(harness.Images.Contains(writtenId));
        Assert.Equal(framesEnded != 0, harness.Image(writtenId).Parked);
        Assert.True(harness.Image(writtenId).IsGpuModified);
        Assert.Equal(Bytes(Enumerable.Repeat(deviceValue, (int)(width * width)).ToArray()), harness.ReadImageBytes(harness.Image(writtenId)));

        harness.Shutdown();
    }

    // Two aliases of the same memory that a title uses every frame swapped at each one's first use in a frame, each
    // request parking the other. An image used in each of the two frames before is a recurring alias and stays
    // registered; an image used in one frame only is parked after it, as above.
    [Fact]
    public void FindImage_AnImageUsedInEachOfTheTwoFramesBeforeStaysRegistered()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        const uint width = 128;
        var address = harness.MapBacked(0x20000, ReadWrite);
        var first = LinearRequest(address, width * width * 4, Format.R32Uint, GuestPixelFormat.Bits32UInt, GuestImageType.Color2D,
            new Extent3D(width, width, 1), 1, 4, 1);
        var recurringId = harness.Acquire(ref first);
        harness.Worker.Run(() => harness.Images.RunGarbageCollector());
        var second = LinearRequest(address, width * width * 4, Format.R32Uint, GuestPixelFormat.Bits32UInt, GuestImageType.Color2D,
            new Extent3D(width, width, 1), 1, 4, 1);
        Assert.Equal(recurringId, harness.Acquire(ref second));
        AgeBeyondTheRemovalWindow(harness, recurringId, framesEnded: 1);

        var inside = LinearRequest(address + 0x8000, 0x4000, Format.R32Uint, GuestPixelFormat.Bits32UInt, GuestImageType.Color2D,
            new Extent3D(64, 64, 1), 1, 4, 1);
        harness.Acquire(ref inside);

        Assert.True(harness.Images.Contains(recurringId));
        Assert.False(harness.Image(recurringId).Parked);

        harness.Shutdown();
    }

    // The same for a stream store the GPU thread writes into guest memory itself, past the write watches.
    [Fact]
    public void FindImage_AParkedImageTakesTheBytesOfAStoreOverGpuBytes()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        const uint width = 128;
        var address = harness.MapBacked(0x20000, ReadWrite);
        harness.Write(address, Bytes(Enumerable.Repeat(0x11111111u, (int)(width * width)).ToArray()));
        var filled = LinearRequest(address, width * width * 4, Format.R32Uint, GuestPixelFormat.Bits32UInt, GuestImageType.Color2D,
            new Extent3D(width, width, 1), 1, 4, 1);
        var filledId = harness.Acquire(ref filled);
        AgeBeyondTheRemovalWindow(harness, filledId);
        var inside = LinearRequest(address + 0x8000, 0x4000, Format.R32Uint, GuestPixelFormat.Bits32UInt, GuestImageType.Color2D,
            new Extent3D(64, 64, 1), 1, 4, 1);
        harness.Acquire(ref inside);
        Assert.True(harness.Image(filledId).Parked);

        Assert.True(harness.Worker.Run(() => harness.Cache.TryWriteOverGpuBytes(address, Bytes(0x22222222u))));

        var again = LinearRequest(address, width * width * 4, Format.R32Uint, GuestPixelFormat.Bits32UInt, GuestImageType.Color2D,
            new Extent3D(width, width, 1), 1, 4, 1);
        Assert.Equal(filledId, harness.Acquire(ref again));
        Assert.Equal(Bytes(0x22222222u, 0x11111111u), harness.ReadImageBytes(harness.Image(filledId))[..8]);

        harness.Shutdown();
    }

    // The memory of an image serves as a buffer now, and the stream stores a word between what a program wrote. Only an image that owns the word is in the way.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AStoreOverGpuBytesLandsUnderAnImageThatOwnsNoneOfThem(bool owned)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        const uint width = 64;
        var address = harness.MapBacked(0x10000, ReadWrite);
        harness.Write(address, Bytes(Enumerable.Repeat(0x11111111u, (int)(width * width)).ToArray()));
        ImageRequest Request() => LinearRequest(address, width * width * 4, Format.R32Uint, GuestPixelFormat.Bits32UInt, GuestImageType.Color2D,
            new Extent3D(width, width, 1), 1, 4, 1);
        var request = Request();
        var id = harness.Acquire(ref request);
        harness.Worker.Run(() =>
        {
            var (buffer, offset) = harness.Cache.ObtainBuffer(address, 0x1000, isWritten: true);
            buffer.Fill(offset, 0x1000, 0x33333333u);
            harness.Images.InvalidateMemoryFromGpu(address, 0x1000);
        });
        if (owned) harness.MarkGpuWritten(id);

        harness.Worker.Run(() =>
        {
            var tick = harness.Scheduler.CurrentTick;
            Assert.Equal(!owned, harness.Cache.TryWriteOverGpuBytes(address + 4, Bytes(0x22222222u)));
            Assert.Equal(tick, harness.Scheduler.CurrentTick);
            Assert.True(harness.Cache.HasGpuDirtyBytes(address + 8, 4));
        });
        if (!owned)
        {
            Assert.Equal(0x22222222u, harness.ReadUInt32(address + 4));
            request = Request();
            Assert.Equal(id, harness.Acquire(ref request));
            Assert.Equal(Bytes(0x33333333u, 0x22222222u, 0x33333333u), harness.ReadImageBytes(harness.Image(id))[..12]);
        }

        harness.Shutdown();
    }

    [Fact]
    public void FindImage_AnImageFilledFromGuestMemoryIsParkedAndReusedWithTheNewerBytes()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        const uint width = 128;
        var address = harness.MapBacked(0x20000, ReadWrite);
        harness.Write(address, Bytes(Enumerable.Repeat(0x11111111u, (int)(width * width)).ToArray()));
        var filled = LinearRequest(address, width * width * 4, Format.R32Uint, GuestPixelFormat.Bits32UInt, GuestImageType.Color2D,
            new Extent3D(width, width, 1), 1, 4, 1);
        var filledId = harness.Acquire(ref filled);
        Assert.False(harness.Image(filledId).IsGpuModified);
        AgeBeyondTheRemovalWindow(harness, filledId);

        var inside = LinearRequest(address + 0x8000, 0x4000, Format.R32Uint, GuestPixelFormat.Bits32UInt, GuestImageType.Color2D,
            new Extent3D(64, 64, 1), 1, 4, 1);
        harness.Acquire(ref inside);
        Assert.True(harness.Image(filledId).Parked);

        harness.Write(address, Bytes(Enumerable.Repeat(0x22222222u, (int)(width * width)).ToArray()));
        harness.Images.InvalidateMemory(address, width * width * 4);
        var again = LinearRequest(address, width * width * 4, Format.R32Uint, GuestPixelFormat.Bits32UInt, GuestImageType.Color2D,
            new Extent3D(width, width, 1), 1, 4, 1);
        Assert.Equal(filledId, harness.Acquire(ref again));
        Assert.False(harness.Image(filledId).Parked);
        Assert.Equal(Bytes(Enumerable.Repeat(0x22222222u, (int)(width * width)).ToArray()), harness.ReadImageBytes(harness.Image(filledId)));

        harness.Shutdown();
    }

    [Fact]
    public void TryClearImageFromBuffer_AClearOfOneLayerClearsOnlyThatLayer()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        const uint width = 64;
        const uint layers = 4;
        const ulong layerSize = width * width * 4;
        var address = harness.MapBacked(layerSize * layers, ReadWrite);
        harness.Write(address, Bytes(Enumerable.Repeat(0x11111111u, (int)(width * width * layers)).ToArray()));
        var request = LinearRequest(address, layerSize * layers, Format.R32Uint, GuestPixelFormat.Bits32UInt, GuestImageType.Color2D,
            new Extent3D(width, width, 1), layers, 4, 1);
        var imageId = harness.Acquire(ref request);

        Assert.True(harness.Worker.Run(() => harness.Images.TryClearImageFromBuffer(address + layerSize * 2, layerSize, 0x22222222u)));

        var expected = Enumerable.Repeat(0x11111111u, (int)(width * width * layers)).ToArray();
        Array.Fill(expected, 0x22222222u, (int)(width * width * 2), (int)(width * width));
        Assert.True(harness.Image(imageId).IsGpuModified);
        Assert.Equal(Bytes(expected), harness.ReadImageBytes(harness.Image(imageId)));

        harness.Shutdown();
    }
}
