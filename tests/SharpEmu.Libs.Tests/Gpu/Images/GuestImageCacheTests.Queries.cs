// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Reflection;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Buffers;
using SharpEmu.Libs.Tests.Gpu.Vulkan;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;

namespace SharpEmu.Libs.Tests.Gpu.Images;

public sealed partial class GuestImageCacheTests
{
    [Theory]
    [InlineData(16)]
    [InlineData(17)]
    [InlineData(65)]
    public void RangeQueriesKeepAllAliasesAndInvalidateAcrossOwnerPages(int count)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x400000, ReadWrite);
        var firstPage = (address + 0xfffff) & ~0xfffffUL;
        var range = Ownership(firstPage + 0xff000, 0x2000);
        var identifiers = new List<ResourceSlotIdentifier>();
        for (var index = 0; index < count; index++) identifiers.Add(harness.Images.InsertImageForTest(range));
        Assert.Equal(identifiers, harness.ImagesInRange(range.Data.Address, range.Data.Size));
        foreach (var identifier in identifiers) harness.Image(identifier).MarkGpuModified();
        Assert.True(harness.Images.HasGpuModifiedImageBytes(range.Data.Address, range.Data.Size));
        Assert.True(((IGuestImageStore)harness.Images).MarkCpuWrite(range.Data.Address, range.Data.Size));
        foreach (var identifier in identifiers) Assert.True(harness.Image(identifier).IsCpuDirty);
        if (count <= 16)
        {
            Assert.Equal(0, MeasureImageQueryAllocations(() =>
                ((IGuestImageStore)harness.Images).MarkCpuWrite(range.Data.Address, range.Data.Size)));
        }
        Assert.Equal(identifiers, harness.ImagesInRange(range.Data.Address, range.Data.Size));
        foreach (var identifier in identifiers) harness.Image(identifier).ClearGpuModified();
        ((IGuestImageStore)harness.Images).Unregister(range.Data.Address, range.Data.Size);
        Assert.Empty(harness.ImagesInRange(range.Data.Address, range.Data.Size));
        harness.Shutdown();
    }

    [Fact]
    public void ARangeQueryFindsEachImageOnceWhereverItBegins()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var start = (harness.MapBacked(0x600000, ReadWrite) + 0xfffff) & ~0xffffful;
        ResourceSlotIdentifier Image(ulong offset, ulong size) => harness.Images.InsertImageForTest(Ownership(start + offset, size));
        var before = Image(0x080000, 0x300000);
        var first = Image(0x180000, 0x200000);
        var inside = Image(0x280000, 0x1000);
        var across = Image(0x2ff000, 0x2000);
        var last = Image(0x300000, 0x1000);
        Assert.Equal(new[] { before, first, inside, across, last }, harness.ImagesInRange(start + 0x1c0000, 0x200000));
        Assert.Equal(new[] { before, first, across, last }, harness.ImagesInRange(start + 0x2ff800, 0x900));
        Assert.Equal(new[] { before, first, across, last }, harness.ImagesInRange(start + 0x2fff00, 0x200, pageOverlap: true));
        harness.Shutdown();
    }

    // The render workers read under the lock while the render thread looks for images. A look changes nothing, so it shares the lock. The one of a read binding
    // over the image and more finds that it leaves the image its contents.
    [Theory]
    [InlineData("region")]
    [InlineData("raw read")]
    public Task ALookForImagesSharesTheLock(string look) => LookWhileLocked(shared: true, (images, address) =>
    {
        if (look == "region") Assert.True(images.QueryRegion(address, 4).GpuImageBytes);
        else images.PublishImagesUnderRawRead(address, 0x8000);
    });

    // Other data in the megabyte of an image: that no image lies there shows without the lock.
    [Theory]
    [InlineData("region")]
    [InlineData("images to publish")]
    [InlineData("raw write")]
    [InlineData("buffer write")]
    [InlineData("copies")]
    [InlineData("image to buffer")]
    [InlineData("clear")]
    [InlineData("metadata clear")]
    public Task ALookBesideTheImagesNeedsNoLock(string look) => LookWhileLocked(shared: false, (images, address) =>
    {
        var beside = address + 0x20000;
        switch (look)
        {
            case "region": Assert.Equal(default, images.QueryRegion(beside, 0x100)); break;
            case "images to publish": images.FindImagesToPublish(beside, 0x100, wholeImages: true, []); break;
            case "raw write": images.PublishImagesUnderRawWrite(beside, 0x100); break;
            case "buffer write": images.InvalidateMemoryFromGpu(beside, 0x100); break;
            case "copies": images.InvalidateMemoryCopiesFromGpu(beside, 0x100); break;
            case "image to buffer": Assert.False(images.TrySynchronizeBufferFromImage(null!, beside, 0x100)); break;
            case "clear": Assert.False(images.TryClearImageFromBuffer(beside, 0x100, 0)); break;
            case "metadata clear": Assert.False(images.ClearMetadata(beside)); break;
            default: throw new ArgumentOutOfRangeException(nameof(look));
        }
    });

    private async Task LookWhileLocked(bool shared, Action<GuestImageCache, ulong> look)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x40000, ReadWrite);
        var request = Color32(address);
        var drawn = harness.Acquire(ref request);
        harness.MarkGpuWritten(drawn);
        var gate = (SpinReadWriteLock)typeof(GuestImageCache).GetField("_lock", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(harness.Images)!;
        if (shared) gate.EnterRead();
        else gate.EnterWrite();
        var looks = Task.Run(() => harness.Worker.Run(() => look(harness.Images, address)));
        var returned = ((IAsyncResult)looks).AsyncWaitHandle.WaitOne(3000);
        if (shared) gate.ExitRead();
        else gate.ExitWrite();
        await looks;
        Assert.True(returned);
        Assert.True(harness.Image(drawn).IsGpuModified);
        harness.Shutdown();
    }

    [Fact]
    public void DirtyImageQueryMatchesRegionQueryAndDoesNotAllocate()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var owner = harness.Images.InsertImageForTest(Ownership(address + 0x100, 0x100));
        var image = harness.Image(owner);
        Assert.False(harness.Images.HasGpuModifiedImageBytes(address + 0x100, 4));
        image.MarkGpuModified();
        var stale = new ResourceSlotIdentifier(owner.Index, owner.Generation + 1);
        harness.Images.AddPageOwner(address, stale);
        foreach (var queryAddress in new[] { address, address + 0x100, address + 0x1fc, address + 0x200, address + 0x1000 })
            Assert.Equal(harness.Images.QueryRegion(queryAddress, 4).GpuImageBytes,
                harness.Images.HasGpuModifiedImageBytes(queryAddress, 4));
        Assert.False(harness.Images.HasGpuModifiedImageBytes(address, 0));
        Assert.False(harness.Images.HasGpuModifiedImageBytes(ulong.MaxValue, 4));
        image.DepthOwner = owner;
        Assert.False(harness.Images.HasGpuModifiedImageBytes(address + 0x100, 4));
        image.DepthOwner = ResourceSlotIdentifier.Invalid;
        Assert.Equal(0, MeasureImageQueryAllocations(Query));
        Assert.True(harness.Images.RemovePageOwner(address, stale));
        image.ClearGpuModified();
        harness.Shutdown();

        void Query()
        {
            _ = harness.Images.QueryRegion(address + 0x100, 4);
            _ = harness.Images.QueryRegion(address + 0x2000, 4);
            _ = harness.Images.HasGpuModifiedImageBytes(address + 0x100, 4);
            _ = harness.Images.HasGpuModifiedImageBytes(address + 0x2000, 4);
            _ = ((IGuestImageStore)harness.Images).MarkCpuWrite(address + 0x2000, 4);
        }
    }

    [Fact]
    public void ThePublishUnderWriteQueryFindsAGpuWrittenImageWithoutAllocating()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var request = Color32(address);
        var owner = harness.Acquire(ref request);
        Assert.True(harness.Worker.Run(() => harness.Images.TryClearImageFromBuffer(address, 4, 0x5a5a5a5au)));
        Assert.True(harness.Image(owner).SafeToDownload);
        var found = false;
        var other = true;

        Assert.Equal(0, MeasureImageQueryAllocations(() =>
        {
            found = harness.Images.WouldPublishImagesUnderWrite(address, 4, wholeImages: true);
            other = harness.Images.WouldPublishImagesUnderWrite(address + 0x2000, 4, wholeImages: true);
        }));
        Assert.True(found);
        Assert.False(other);
        harness.Shutdown();
    }

    // Use a dedicated thread so test-runner work cannot enter the allocation sample.
    private static long MeasureImageQueryAllocations(Action query)
    {
        long allocated = -1;
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                for (var warmup = 0; warmup < 100; warmup++) query();
                allocated = 0;
                for (var iteration = 0; iteration < 1000; iteration++)
                {
                    var before = GC.GetAllocatedBytesForCurrentThread();
                    query();
                    allocated += GC.GetAllocatedBytesForCurrentThread() - before;
                }
            }
            catch (Exception exception) { failure = exception; }
        }) { IsBackground = true };
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)));
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        return allocated;
    }
}
