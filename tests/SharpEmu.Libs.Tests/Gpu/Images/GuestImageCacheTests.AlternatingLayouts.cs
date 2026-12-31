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
    private const uint TurnWidth = 128;
    private const ulong TurnBytes = TurnWidth * TurnWidth * 4;

    private static ImageRequest TurnImage(ulong address) =>
        LinearRequest(address, TurnBytes, Format.R32Uint, GuestPixelFormat.Bits32UInt, GuestImageType.Color2D, new Extent3D(TurnWidth, TurnWidth, 1), 1, 4, 1);

    private readonly record struct TurnUse(ResourceSlotIdentifier Id, CachedImage Image);

    private static void EndTurn(CacheHarness harness, params TurnUse[] used)
    {
        for (var pass = 0; pass < 100 && harness.Scheduler.CurrentTick <= 40; pass++) harness.Finish();
        Assert.True(harness.Scheduler.CurrentTick > 40);
        foreach (var use in used) use.Image.LastAccessTick = 0;
        harness.Worker.Run(() => harness.Images.RunGarbageCollector());
    }

    private static TurnUse UseTurn(CacheHarness harness, ref ImageRequest request, bool written = true)
    {
        var identifier = harness.Acquire(ref request);
        if (written) harness.MarkGpuWritten(identifier);
        return new TurnUse(identifier, harness.Image(identifier));
    }

    private static TurnUse WriteTurn(CacheHarness harness, ulong address)
    {
        var request = AsStorage(TurnImage(address));
        return UseTurn(harness, ref request);
    }

    [Fact]
    public void FindImage_TwoLayoutsThatTakeTurnsKeepTheirImages()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x40000, ReadWrite);
        ulong[][] layouts = [[address, address + 0x10000], [address + 0x4000, address + 0x14000]];
        var first = new CachedImage[2][];
        for (var frame = 0; frame < 10; frame++)
        {
            var used = Array.ConvertAll(layouts[frame & 1], start => WriteTurn(harness, start));
            var images = Array.ConvertAll(used, use => use.Image);
            Assert.All(images, image => Assert.False(image.Parked));
            if (frame < 2) first[frame] = images;
            else Assert.Equal(first[frame & 1], images);
            EndTurn(harness, used);
        }

        harness.Shutdown();
    }

    [Fact]
    public void FindImage_MoreImagesThanOneFrameUsedToKeepComeBack()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        const int count = 100;
        const uint width = 32;
        const ulong bytes = width * width * 4;
        var address = harness.MapBacked(0x70000, ReadWrite);
        TurnUse[] Use() => Enumerable.Range(0, count).Select(index =>
        {
            var request = LinearRequest(address + 0x1000 + (ulong)index * bytes, bytes, Format.R32Uint, GuestPixelFormat.Bits32UInt, GuestImageType.Color2D,
                new Extent3D(width, width, 1), 1, 4, 1);
            return UseTurn(harness, ref request, written: false);
        }).ToArray();

        var first = Use();
        EndTurn(harness, first);
        var others = new List<TurnUse>();
        for (var index = 0; index <= count; index++)
        {
            var request = LinearRequest(address + 0x1800 + (ulong)index * bytes, bytes, Format.R16G16B16A16Uint, GuestPixelFormat.Bits16_16_16_16UInt,
                GuestImageType.Color2D, new Extent3D(width, width / 2, 1), 1, 8, 1);
            others.Add(UseTurn(harness, ref request, written: false));
        }

        Assert.All(first, use => Assert.True(use.Image.Parked));
        EndTurn(harness, [.. others]);
        Assert.Equal(first, Use());

        harness.Shutdown();
    }

    [Fact]
    public void TryFindImageForSlice_AnImageSetAsideComesBackAtTheJoin()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x40000, ReadWrite);
        var low = WriteTurn(harness, address);
        var high = WriteTurn(harness, address + 0x10000);
        EndTurn(harness, low, high);
        var between = WriteTurn(harness, address + 0x8000);
        var behind = WriteTurn(harness, address + 0x18000);
        Assert.True(low.Image.Parked);
        Assert.True(high.Image.Parked);
        EndTurn(harness, between, behind);

        var (lookup, metadata) = (harness.Images.LookupGeneration, harness.Images.MetadataGeneration);
        var (lowUse, highUse) = (RecordTurn(harness, address, low), RecordTurn(harness, address + 0x10000, high));
        Assert.True(low.Image.Parked);

        JoinTurn(harness, [lowUse], lookup, metadata);
        Assert.False(low.Image.Parked);
        Assert.False(between.Image.Parked);
        JoinTurn(harness, [highUse], lookup, metadata);
        Assert.False(high.Image.Parked);
        Assert.True(between.Image.Parked);
        Assert.False(behind.Image.Parked);
        Assert.Equal(lookup, harness.Images.LookupGeneration);

        harness.Shutdown();
    }

    [Fact]
    public void ValidateSliceImages_AnImageTheSegmentItselfSetsAsideComesBack()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x40000, ReadWrite);
        var high = WriteTurn(harness, address + 0x8000);
        EndTurn(harness, high);
        var low = WriteTurn(harness, address + 0x10000);
        Assert.True(high.Image.Parked);
        EndTurn(harness, low);
        var still = WriteTurn(harness, address);
        Assert.False(low.Image.Parked);
        EndTurn(harness, still);

        var (lookup, metadata) = (harness.Images.LookupGeneration, harness.Images.MetadataGeneration);
        List<ImageSliceUse> uses = [RecordTurn(harness, address + 0x8000, high), RecordTurn(harness, address, still)];
        JoinTurn(harness, uses, lookup, metadata);
        Assert.False(high.Image.Parked);
        Assert.False(still.Image.Parked);

        harness.Shutdown();
    }

    [Fact]
    public void ValidateSliceImages_AViewOfAnImageThatIsSetAsideFirstIsRefused()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x40000, ReadWrite);
        var layered = LinearRequest(address, 2 * TurnBytes, Format.R32Uint, GuestPixelFormat.Bits32UInt, GuestImageType.Color2D,
            new Extent3D(TurnWidth, TurnWidth, 1), 2, 4, 1);
        var array = UseTurn(harness, ref layered);
        var returning = WriteTurn(harness, address + 0x8000);
        EndTurn(harness, array, returning);
        var other = WriteTurn(harness, address + 0xc000);
        Assert.True(returning.Image.Parked);
        Assert.Equal(array, UseTurn(harness, ref layered));
        EndTurn(harness, array, other);
        EndTurn(harness);

        var (lookup, metadata) = (harness.Images.LookupGeneration, harness.Images.MetadataGeneration);
        var view = RecordTurn(harness, address + TurnBytes, array);
        Assert.Equal(1u, view.Request.View.BaseLayer);
        var turn = RecordTurn(harness, address + 0x8000, returning);
        Assert.True(harness.Images.ValidateSliceImages([view], lookup, metadata));
        Assert.True(harness.Images.ValidateSliceImages([view, turn], lookup, metadata));
        Assert.False(harness.Images.ValidateSliceImages([turn, view], lookup, metadata));

        harness.Shutdown();
    }

    [Fact]
    public void TryFindImageForSlice_AParkedImageWithARelatedOneOverItsMemoryIsLeftToTheRenderThread()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x40000, ReadWrite);
        var layered = LinearRequest(address, 2 * TurnBytes, Format.R32Uint, GuestPixelFormat.Bits32UInt, GuestImageType.Color2D,
            new Extent3D(TurnWidth, TurnWidth, 1), 2, 4, 1);
        var array = UseTurn(harness, ref layered);
        EndTurn(harness, array);
        var other = WriteTurn(harness, address + 0x8000);
        Assert.True(array.Image.Parked);
        EndTurn(harness, other);
        var slice = WriteTurn(harness, address + TurnBytes);
        Assert.NotEqual(array, slice);
        Assert.True(other.Image.Parked);
        EndTurn(harness, slice);

        var worker = layered;
        Assert.False(harness.Images.TryFindImageForSlice(ref worker, false, out _));
        var unrelated = AsStorage(TurnImage(address + 0x8000));
        Assert.True(harness.Images.TryFindImageForSlice(ref unrelated, false, out var found));
        Assert.Equal(other.Id, found);

        harness.Shutdown();
    }

    [Fact]
    public void ParkedImagesGoOldestFirstWhenTheyHoldTooMuch()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        const int count = 6;
        var address = harness.MapBacked(0x80000, ReadWrite);
        var images = new CachedImage[count];
        for (var index = 0; index < count; index++)
        {
            var use = WriteTurn(harness, address + (ulong)index * 0x4000);
            images[index] = use.Image;
            EndTurn(harness, use);
        }

        Assert.Equal(count - 1, images.Count(image => image is { Registered: true, Parked: true }));
        const System.Reflection.BindingFlags Fields = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
        typeof(GuestImageCache).GetField("_hasBudget", Fields)!.SetValue(harness.Images, true);
        typeof(GuestImageCache).GetField("_sampledBudget", Fields)!.SetValue(harness.Images, 6 * 2 * images[0].Backing.AllocationSize);
        harness.Worker.Run(() => harness.Images.ExpireParkedImagesForTest(harness.Images.CollectionTick, 0, nearBudget: false));
        Assert.Equal([false, false, false, true, true, true], images.Select(image => image.Registered));

        harness.Shutdown();
    }

    [Fact]
    public void ParkedImagesOverOnePageStayWithinItsWatches()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        const int count = 80;
        const uint width = 32;
        var address = harness.MapBacked(0x20000, ReadWrite);
        var images = new List<CachedImage>();
        for (var index = 0; index < count; index++)
        {
            var request = LinearRequest(address + (ulong)index * 0x10, width * width * 4, Format.R32Uint, GuestPixelFormat.Bits32UInt, GuestImageType.Color2D,
                new Extent3D(width, width, 1), 1, 4, 1);
            images.Add(UseTurn(harness, ref request, written: false).Image);
            foreach (var image in images) image.LastAccessTick = 0;
            if (index == 0) EndTurn(harness);
            else harness.Worker.Run(() => harness.Images.RunGarbageCollector());
            foreach (var image in images) image.ParkedTick = harness.Images.CollectionTick;
        }

        Assert.Equal(64, images.Count(image => image is { Registered: true, Parked: true }));
        Assert.True(images[^2].Parked);
        Assert.False(images[0].Registered);

        harness.Shutdown();
    }

    [Fact]
    public void TryFindImageForSlice_AnotherSizeOfASurfaceKeepsItsOwnImage()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x20000, ReadWrite);
        var full = WriteTurn(harness, address);
        var half = AsStorage(LinearRequest(address, TurnBytes / 4, Format.R32Uint, GuestPixelFormat.Bits32UInt, GuestImageType.Color2D,
            new Extent3D(TurnWidth / 2, TurnWidth / 2, 1), 1, 4, 1));
        var worker = half;
        Assert.False(harness.Images.TryFindImageForSlice(ref worker, false, out _));
        var halfUse = UseTurn(harness, ref half);
        Assert.NotEqual(full, halfUse);
        Assert.True(harness.Images.TryFindImageForSlice(ref worker, false, out var found));
        Assert.Equal(halfUse.Id, found);

        harness.Shutdown();
    }

    private static ImageSliceUse RecordTurn(CacheHarness harness, ulong address, TurnUse expected)
    {
        var request = AsStorage(TurnImage(address));
        Assert.True(harness.Images.TryFindImageForSlice(ref request, false, out var found));
        Assert.Equal(expected.Id, found);
        Assert.True(harness.Images.TryPrepareTextureViewForSlice(found, request, out _));
        return new ImageSliceUse(found, expected.Image, request);
    }

    private static void JoinTurn(CacheHarness harness, List<ImageSliceUse> uses, ulong lookup, long metadata)
    {
        Assert.True(harness.Images.ValidateSliceImages(uses, lookup, metadata));
        harness.Worker.Run(() =>
        {
            foreach (var use in uses) harness.Images.ApplySliceUse(use.Image, use.Request);
        });
    }
}
