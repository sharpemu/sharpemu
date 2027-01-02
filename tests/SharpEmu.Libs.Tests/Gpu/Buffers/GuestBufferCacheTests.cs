// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.HLE.Host;
using SharpEmu.Libs.Gpu;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.Libs.Gpu.Vulkan;
using SharpEmu.Libs.VideoOut;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Vulkan;
using Silk.NET.Vulkan;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;
using static SharpEmu.Libs.Tests.Gpu.Scheduling.SchedulingTestSupport;

namespace SharpEmu.Libs.Tests.Gpu.Buffers;

[Collection(SchedulingStateCollection.Name)]
public sealed partial class GuestBufferCacheTests : IClassFixture<HeadlessVulkanFixture>
{
    private const ulong Page = GuestBufferCache.CachingPageSize;

    [Fact]
    public void TransferRingCapacityFollowsReservationsAndKeepsPreviouslyRecordedSources()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var cache = harness.Cache;
        const ulong mib = 1UL << 20;
        Assert.Equal(8 * mib, cache.GetTransferRing(GpuBufferUsage.Stream, 0).Size);
        Assert.Equal(4 * mib, cache.GetTransferRing(GpuBufferUsage.Download, 0).Size);
        Assert.Equal(mib, cache.GetTransferRing(GpuBufferUsage.DeviceLocal, 0).Size);
        var address = harness.MapBacked(0x10000, ReadWrite);
        harness.Write(address, Pattern(256, 9));
        var source = harness.Worker.Run(() => cache.ObtainBufferForImage(address, 4096));
        harness.Worker.Run(() =>
        {
            var download = cache.GetTransferRing(GpuBufferUsage.Download, 25 * mib);
            var scratch = cache.GetTransferRing(GpuBufferUsage.DeviceLocal, 9 * mib);
            Assert.Equal(32 * mib, download.Size);
            Assert.Equal(16 * mib, scratch.Size);
            // Prepared bindings keep their stream generation while a larger request is outstanding.
            var stream = cache.GetTransferRing(GpuBufferUsage.Stream, 1);
            using (stream.RetainContents()) Assert.Same(stream, cache.GetTransferRing(GpuBufferUsage.Stream, 20 * mib));
            Assert.True(cache.GetTransferRing(GpuBufferUsage.Stream, 20 * mib).Size >= 20 * mib);
            var retained = cache.GetTransferRing(GpuBufferUsage.Stream, 0);
            GpuBuffer exported;
            using (retained.RetainContents())
            {
                exported = cache.GetUtilityBuffer(GpuBufferUsage.Stream);
                Assert.Same(retained, exported);
                Assert.Same(retained, cache.GetTransferRing(GpuBufferUsage.Stream, 0));
            }
            Assert.Same(exported, cache.GetTransferRing(GpuBufferUsage.Stream, 0));
            var full = cache.GetUtilityBuffer(GpuBufferUsage.Upload);
            Assert.Equal(512 * mib, full.Size);
            Assert.Same(full, cache.GetUtilityBuffer(GpuBufferUsage.Upload));
        });
        Assert.Equal(Pattern(256, 9), harness.ReadBack(source.Buffer, source.Offset, 256));
        harness.Shutdown();
    }

    [Fact]
    public void SparseAddressTablePreservesMissingAndRegisteredEntriesAcrossBlocks()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var cache = harness.Cache;
        var address = harness.MapBacked(0x10000, ReadWrite);
        var buffer = harness.Worker.Run(() => cache.ObtainBuffer(address, 2 * Page, false).Buffer);
        var table = cache.BdaPageTableBuffer;
        var offset = address / Page * sizeof(ulong);
        Assert.Equal(GuestBufferCache.BdaPageTableSize, table.Size);
        Assert.Equal(buffer.DeviceAddress, BitConverter.ToUInt64(harness.ReadBack(table, offset, 8)));
        Assert.Equal(0UL, BitConverter.ToUInt64(harness.ReadBack(table, table.Size - 8, 8)));
        var device = _vulkan.DeviceInfo;
        var live = harness.Worker.Run(() => device.LiveAllocations);
        var sparse = harness.Worker.Run(() => SparseAddressTable.TryCreate(device, harness.Scheduler));
        if (sparse is null)
        {
            harness.Shutdown();
            return;
        }

        try
        {
            // Every block starts on one shared zeroed block, so an uncovered entry reads as missing.
            Assert.Equal(live + 1, device.LiveAllocations);
            Assert.Equal(0UL, BitConverter.ToUInt64(harness.ReadBack(sparse.Buffer, sparse.Buffer.Size - 8, 8)));
            harness.Worker.Run(() => sparse.Cover(0, 8));
            Assert.Equal(live + 2, device.LiveAllocations);
            harness.Worker.Run(() => sparse.Cover(8, 8));
            Assert.Equal(live + 2, device.LiveAllocations);
        }
        finally { harness.Worker.Run(sparse.Dispose); }
        Assert.Equal(live, device.LiveAllocations);
        harness.Shutdown();
    }

    [Fact]
    public void DownloadRingAcceptsFiftyMiBReservation()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        harness.Worker.Run(() =>
        {
            var download = harness.Cache.GetUtilityBuffer(GpuBufferUsage.Download);
            Assert.True(download.TryMap(50UL * 1024 * 1024, out var offset, 256));
            Assert.Equal(0UL, offset);
            download.Commit();
        });
        harness.Shutdown();
    }

    [Fact]
    public void UnalignedImageObtainUploadsTheWholeDirtyPageToItsBufferOwner()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var owner = harness.Worker.Run(() =>
            harness.Cache.GetBuffer(harness.Cache.FindBuffer(address, Page)));
        var expected = Pattern(0x1000, 37);
        harness.Write(address, expected);
        var source = harness.Worker.Run(() => harness.Cache.ObtainBufferForImage(address + 17, 64));
        Assert.Same(owner, source.Buffer);
        Assert.Equal(expected, harness.ReadBack(owner, owner.Offset(address), 0x1000));
        harness.Shutdown();
    }

    // The render thread waits for the bytes of every image a scene brings, so the copying threads help with a large one.
    [Theory]
    [InlineData(GuestBufferCache.ParallelImageCopyBytes - 4, false)]
    [InlineData(3 * GuestBufferCache.ParallelImageCopyBytes + 4, true)]
    public void ALargeImageSourceIsStagedWithTheCopyWorkers(int size, bool helped)
    {
        if (!GatePrerequisites.Ready(_vulkan) || Environment.ProcessorCount == 1) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(4UL * GuestBufferCache.ParallelImageCopyBytes, ReadWrite);
        var expected = Pattern(size, 41);
        harness.Write(address, expected);
        var source = harness.Worker.Run(() => harness.Cache.ObtainBufferForImage(address, (ulong)size));
        Assert.Equal(expected, harness.ReadBack(source.Buffer, source.Offset, (ulong)size));
        const System.Reflection.BindingFlags hidden = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var copy = typeof(GuestBufferCache).GetField("_sweepCopy", hidden)!.GetValue(harness.Cache)!;
        Assert.Equal(helped, copy.GetType().GetField("_helpers", hidden)!.GetValue(copy) is not null);
        harness.Shutdown();
    }

    // A buffer merged over the image would mirror it in device memory for good and join every buffer around it.
    [Fact]
    public void AnImageOverPartsOfBuffersNeedsNoBufferOfItsOwn()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var cache = harness.Cache;
        const ulong size = 0x40000;
        var address = harness.MapBacked(size, ReadWrite);
        var expected = Pattern((int)size, 5);
        harness.Write(address, expected);
        harness.Worker.Run(() =>
        {
            // Two neighbours whose GPU bytes form one range, and one the CPU writes after its upload.
            var (first, firstOffset) = cache.ObtainBuffer(address, Page, isWritten: true);
            first.Fill(firstOffset, Page, 0x11111111);
            var (second, secondOffset) = cache.ObtainBuffer(address + Page, Page, isWritten: true);
            Assert.NotSame(first, second);
            second.Fill(secondOffset, Page, 0x22222222);
            Assert.False(cache.ObtainBuffer(address + 0x20000, Page, isWritten: false, allowStream: false).Buffer.IsInBounds(address, 1));
        });
        Array.Fill(expected, (byte)0x11, 0, (int)Page);
        Array.Fill(expected, (byte)0x22, (int)Page, (int)Page);
        Array.Fill(expected, (byte)0x33, 0x20000, 16);
        Assert.True(harness.Store.MarkCpuStore(address + 0x20000, 16));
        harness.Write(address + 0x20000, expected[0x20000..0x20010]);

        var registered = cache.TotalUsedMemory;
        var source = harness.Worker.Run(() => cache.ObtainBufferForImage(address, size));
        Assert.Equal(registered, cache.TotalUsedMemory);
        Assert.Equal(expected, harness.ReadBack(source.Buffer, source.Offset, size));
        // An image the two neighbours cover between them.
        source = harness.Worker.Run(() => cache.ObtainBufferForImage(address, 2 * Page));
        Assert.Equal(registered, cache.TotalUsedMemory);
        Assert.Equal(expected[..(int)(2 * Page)], harness.ReadBack(source.Buffer, source.Offset, 2 * Page));
        // The buffers still own what the GPU wrote.
        Assert.True(cache.HasGpuDirtyBytes(address, 2 * Page));
        harness.Shutdown();
    }

    [Fact]
    public void ARangeThatKeepsBecomingAnImageGetsItsBuffer()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var cache = harness.Cache;
        Assert.False(cache.RepeatsImageSource(0x10000, 0x40000, 0));
        Assert.False(cache.RepeatsImageSource(0x10000, 0x40000, 400));
        Assert.True(cache.RepeatsImageSource(0x10000, 0x40000, 800));
        // Three uses spread over a load are not a pattern.
        Assert.False(cache.RepeatsImageSource(0x10000, 0x40000, 5000));
        Assert.False(cache.RepeatsImageSource(0x10000, 0x40000, 9000));
        Assert.False(cache.RepeatsImageSource(0x10000, 0x40000, 13000));
    }

    [Fact]
    public void ImageUploadFailureIdentifiesAHoleBetweenBackedEndpoints()
    {
        if (_vulkan is null) return;
        using var harness = new CacheHarness(_vulkan);
        using var fatal = new FatalScope();
        var (address, granule, _) = harness.MapBackedSandwich();
        var size = 3 * granule;
        harness.Worker.Run(() =>
        {
            var failure = Assert.Throws<SchedulerFatalException>(() =>
                harness.Cache.ObtainBufferForImage(address, size));
            Assert.Contains("Could not read the mapped guest image backing", failure.Message);
            Assert.Contains($"address=0x{address:X16} size=0x{size:X16}", failure.Message);
            Assert.Contains("range_backed=False first_byte_backed=True last_byte_backed=True", failure.Message);
            Assert.True(harness.Memory.IsBackedRange(address, granule));
            Assert.True(harness.Memory.IsBackedRange(address + 2 * granule, granule));
            _ = harness.Cache.ObtainBufferForImage(address, granule);
            harness.Scheduler.Finish();
        });
    }

    [Fact]
    public void ImageUploadFailureDistinguishesStagingCapacityFromBackingReads()
    {
        if (_vulkan is null) return;
        using var harness = new CacheHarness(_vulkan);
        using var fatal = new FatalScope();
        var address = harness.MapBacked(0x10000, ReadWrite);
        const ulong size = 512UL * 1024 * 1024 + 1;
        harness.Worker.Run(() =>
        {
            var failure = Assert.Throws<SchedulerFatalException>(() =>
                harness.Cache.ObtainBufferForImage(address, size));
            Assert.Contains("Cannot reserve image staging space", failure.Message);
            Assert.Contains($"address=0x{address:X16} size=0x{size:X16}", failure.Message);
            Assert.Contains("capacity=0x0000000020000000", failure.Message);
            Assert.DoesNotContain("Could not read", failure.Message);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GeometryPreparationKeepsWritableGlobalBufferInTheFinalAllocation(bool indexed)
    {
        if (_vulkan is null) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x20000, ReadWrite);
        harness.Worker.Run(() =>
        {
            var globals = new[] { new GuestMemoryBuffer(address, [], 0, 0x8000, false, Writable: true) };
            var vertex = new GuestVertexBuffer(0, 4, 0, 0, address + 0x4000, 16, 0, [], 0x10000, false);
            var indices = new GuestIndexBuffer([], 0x10000, false, false) { GuestAddress = address + 0x4000 };
            VulkanVideoPresenter.PrepareCachedBufferAllocations(harness.Cache, globals,
                indexed ? [] : [vertex], indexed ? indices : null);
            var (global, offset) = harness.Cache.ObtainBuffer(address, 0x8000, true);
            var (geometry, _) = harness.Cache.ObtainBuffer(address + 0x4000, 0x10000, false);
            Assert.Same(global, geometry);
            global.Fill(offset, 4, 0x12345678);
        });
        Assert.True(harness.Cache.TrySynchronizeCpuRead(address, 4));
        Assert.Equal(new byte[] { 0x78, 0x56, 0x34, 0x12 }, harness.Read(address, 4));
    }

    [Fact]
    public void HostWordCopyDeclinesWhenItsSourceHasAnUnpublishedDeviceStore()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var cache = harness.Cache;
        var address = harness.MapBacked(0x20000, ReadWrite);
        var destination = address + 0x10000;
        harness.Worker.Run(() =>
        {
            // A read-only obtain of 16 KiB or less is a stream buffer: obtain enough for a registered owner.
            var (owner, offset) = cache.ObtainBuffer(address, 0x8000, false);
            cache.PrepareBoundedBda([new GuestSpan(address, 4)], 0);
            cache.NoteDeviceAddressWriter();
            owner.Fill(offset, 4, 0xABABABAB);
            var page = address >> GuestBufferCache.CachingPageBits;
            var word = GuestBufferCache.CachingPageCount / 8 + page / 32 * 4;
            cache.FaultBuffer.Fill(word, 4, 1u << (int)(page % 32));
            Assert.False(cache.TryCopyWordsOnHost(destination, address, 1, 1));
            cache.ProcessPendingFaultBuffer();
            Assert.False(cache.TryCopyWordsOnHost(destination, address, 1, 1));
            harness.Scheduler.Finish();
        });
        Assert.True(cache.TrySynchronizeCpuRead(address, 4));
        Assert.True(harness.Worker.Run(() => cache.TryCopyWordsOnHost(destination, address, 1, 1)));
        Assert.Equal(Bytes(0xABABABABu), harness.Read(destination, 4));
        harness.Shutdown();
    }

    [Fact]
    public void AHostWordCopyRepeatsTheSourceAndReachesARegisteredBuffer()
    {
        if (_vulkan is null) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(Page, ReadWrite);
        var destination = address + 0x100;
        harness.Write(address, Bytes(1u, 2u, 3u));
        var (before, beforeOffset) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(destination, 28, isWritten: false));
        Assert.Equal(new byte[28], harness.ReadBack(before, beforeOffset, 28));

        Assert.True(harness.Worker.Run(() => harness.Cache.TryCopyWordsOnHost(destination, address, 3, 7)));

        var expected = Bytes(1u, 2u, 3u, 1u, 2u, 3u, 1u);
        Assert.Equal(expected, harness.Read(destination, 28));
        Assert.False(harness.Cache.HasGpuDirtyBytes(destination, 28));
        var (buffer, offset) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(destination, 28, isWritten: false));
        Assert.Equal(expected, harness.ReadBack(buffer, offset, 28));
        harness.Shutdown();
    }

    [Fact]
    public void AHostWordCopyIsRefusedForGpuWrittenOrOverlappingRanges()
    {
        if (_vulkan is null) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(Page, ReadWrite);
        harness.Write(address, Bytes(1u, 2u, 3u, 4u));

        Assert.False(harness.Worker.Run(() => harness.Cache.TryCopyWordsOnHost(address + 8, address, 4, 4)));
        harness.Worker.Run(() => harness.Cache.ObtainBuffer(address + 0x200, 4, isWritten: true));
        Assert.False(harness.Worker.Run(() => harness.Cache.TryCopyWordsOnHost(address + 0x100, address + 0x200, 1, 1)));
        Assert.False(harness.Worker.Run(() => harness.Cache.TryCopyWordsOnHost(address + 0x200, address, 1, 1)));
        Assert.True(harness.Worker.Run(() => harness.Cache.TryCopyWordsOnHost(address + 0x100, address, 4, 4)));
        harness.Shutdown();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CpuReadAcrossTrackingBoundaryDownloadsTheDirtyPart(bool dirtyBeforeBoundary)
    {
        if (_vulkan is null) return;
        using var harness = new CacheHarness(_vulkan);
        const ulong regionSize = 0x400000;
        var address = harness.MapBacked(3 * regionSize, ReadWrite);
        var boundary = (address + regionSize) & ~(regionSize - 1);
        var dirtyAddress = dirtyBeforeBoundary ? boundary - 4 : boundary;
        harness.Worker.Run(() =>
        {
            var (buffer, offset) = harness.Cache.ObtainBuffer(dirtyAddress, 4, isWritten: true);
            buffer.Fill(offset, 4, 0x12345678);
        });

        Assert.False(harness.Store.DownloadToCpu(boundary - 2, 4));
        Assert.True(harness.Cache.HasGpuDirtyPages(boundary - 2, 4));
        Assert.True(harness.Cache.TrySynchronizeCpuRead(boundary - 2, 4));
        Assert.False(harness.Cache.HasGpuDirtyPages(boundary - 2, 4));
        Assert.Equal(new byte[] { 0x78, 0x56, 0x34, 0x12 }, harness.Read(dirtyAddress, 4));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SynchronousDownloadKeepsTheWriterRecordedDuringFenceCompletion(bool hostStore)
    {
        if (_vulkan is null) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        harness.Worker.Run(() =>
        {
            var (buffer, offset) = harness.Cache.ObtainBuffer(address, 16, true);
            buffer.Fill(offset, 16, 0x11111111);
            var first = harness.Scheduler.CurrentTick;
            harness.Scheduler.QueueMemoryPublication(() =>
            {
                Assert.True(harness.Scheduler.CurrentTick > first);
                if (hostStore)
                    Assert.True(harness.Cache.TryWriteOverGpuBytes(address + 4, BitConverter.GetBytes(0x22222222u)));
                else
                {
                    var (later, next) = harness.Cache.ObtainBuffer(address + 4, 4, true);
                    later.Fill(next, 4, 0x22222222);
                }
            });
            Assert.True(harness.Cache.TrySynchronizeCpuRead(address, 16));
            Assert.False(harness.Cache.HasGpuDirtyBytes(address, 16));
        });
        Assert.Equal(0x11111111u, harness.ReadUInt32(address));
        Assert.Equal(0x22222222u, harness.ReadUInt32(address + 4));
        Assert.Equal(0x11111111u, harness.ReadUInt32(address + 8));
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PredictedWordsStayGpuOwnedUntilTheirWriterCompletes(bool overwrite)
    {
        if (_vulkan is null) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        harness.Worker.Run(() =>
        {
            harness.Scheduler.Finish();
            var previous = harness.Scheduler.CurrentTick - 1;
            var (buffer, offset) = harness.Cache.ObtainBuffer(address, 8, true);
            buffer.Fill(offset, 8, 0x22222222);
            harness.Cache.NoteKnownGpuContents(address, [0x22222222]);
            harness.Scheduler.Wait(previous);
            Assert.Equal(0u, BitConverter.ToUInt32(harness.ReadBacking(address, 4)));
            Assert.True(harness.Cache.HasGpuDirtyBytes(address, 4));
            if (overwrite) buffer.Fill(offset, 4, 0x33333333);
            harness.Scheduler.Finish();
            Assert.Equal(overwrite, harness.Cache.HasGpuDirtyBytes(address, 4));
        });
        Assert.True(harness.Cache.DownloadToCpu(address, 8));
        Assert.Equal(overwrite ? 0x33333333u : 0x22222222u, harness.ReadUInt32(address));
        Assert.Equal(0x22222222u, harness.ReadUInt32(address + 4));
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }

    [Fact]
    public void KnownGpuContentsReachGuestMemoryAndEndGpuOwnershipOfTheirBytes()
    {
        if (_vulkan is null) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x20000, ReadWrite);
        harness.Write(address, Pattern(0x8000, 3));
        harness.Worker.Run(() =>
        {
            _ = harness.Cache.ObtainBuffer(address + 0x100, 0x40, isWritten: true);
            _ = harness.Cache.ObtainBuffer(address + 0x4000, 0x40, isWritten: true);
            Assert.True(harness.Cache.HasGpuDirtyBytes(address + 0x100, 0x40));

            harness.Cache.NoteKnownGpuContents(address + 0x100, [0x11111111, 0x22222222, 0x33333333]);
            Assert.True(harness.Cache.HasGpuDirtyBytes(address + 0x100, 4));
            harness.Scheduler.Finish();

            // The written words are the CPU's now; the rest of the declared range and other ranges stay with the GPU.
            Assert.False(harness.Cache.HasGpuDirtyBytes(address + 0x100, 12));
            Assert.True(harness.Cache.HasGpuDirtyBytes(address + 0x10C, 4));
            Assert.True(harness.Cache.HasGpuDirtyBytes(address + 0x4000, 0x40));
            Assert.True(harness.Cache.HasGpuDirtyPages(address, 0x1000));
            Assert.True(harness.Cache.HasGpuDirtyPages(address + 0x4000, 0x1000));
        });

        var bytes = harness.Read(address + 0x100, 12);
        Assert.Equal(0x11111111u, BitConverter.ToUInt32(bytes, 0));
        Assert.Equal(0x33333333u, BitConverter.ToUInt32(bytes, 8));
        harness.Shutdown();
    }

    [Fact]
    public void KnownGpuContentsCoveringEveryGpuByteOfAPageEndItsGpuOwnership()
    {
        if (_vulkan is null) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x20000, ReadWrite);
        harness.Worker.Run(() =>
        {
            _ = harness.Cache.ObtainBuffer(address + 0x100, 8, isWritten: true);
            Assert.True(harness.Cache.HasGpuDirtyPages(address, 0x1000));

            harness.Cache.NoteKnownGpuContents(address + 0x100, [0xAAAAAAAA, 0xBBBBBBBB]);
            Assert.True(harness.Cache.HasGpuDirtyBytes(address + 0x100, 4));
            harness.Scheduler.Finish();

            Assert.False(harness.Cache.HasGpuDirtyBytes(address + 0x100, 8));
            Assert.False(harness.Cache.HasGpuDirtyPages(address, 0x1000));
        });
        harness.Shutdown();
    }

    [Fact]
    public void AStoreOverEveryGpuByteOfItsPage_LandsOnBothCopiesAndEndsGpuOwnership()
    {
        if (_vulkan is null) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x20000, ReadWrite);
        harness.Write(address, Pattern(0x2000, 5));
        var stored = Pattern(0x40, 9);
        var owner = harness.Worker.Run(() =>
        {
            var (buffer, _) = harness.Cache.ObtainBuffer(address + 0x100, 0x40, isWritten: true);
            buffer.Fill(buffer.Offset(address + 0x100), 0x40, 0x77777777);
            Assert.True(harness.Cache.HasGpuDirtyPages(address, 0x1000));

            Assert.True(harness.Cache.TryWriteOverGpuBytes(address + 0x100, stored));

            Assert.False(harness.Cache.HasGpuDirtyBytes(address + 0x100, 0x40));
            Assert.False(harness.Cache.HasGpuDirtyPages(address, 0x1000));
            harness.Scheduler.Finish();
            return buffer;
        });

        Assert.Equal(stored, harness.Read(address + 0x100, 0x40));
        Assert.Equal(stored, harness.ReadBack(owner, owner.Offset(address + 0x100), 0x40));
        harness.Shutdown();
    }

    [Fact]
    public void AStoreOverPartOfTheGpuBytesOfItsPage_LeavesTheOtherBytesWithTheGpu()
    {
        if (_vulkan is null) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x20000, ReadWrite);
        harness.Write(address, Pattern(0x2000, 5));
        var stored = Pattern(0x20, 9);
        var owner = harness.Worker.Run(() =>
        {
            var (buffer, _) = harness.Cache.ObtainBuffer(address + 0x100, 0x40, isWritten: true);
            buffer.Fill(buffer.Offset(address + 0x100), 0x40, 0x77777777);

            Assert.True(harness.Cache.TryWriteOverGpuBytes(address + 0x100, stored));

            Assert.False(harness.Cache.HasGpuDirtyBytes(address + 0x100, 0x20));
            Assert.True(harness.Cache.HasGpuDirtyBytes(address + 0x120, 0x20));
            Assert.True(harness.Cache.HasGpuDirtyPages(address, 0x1000));
            harness.Scheduler.Finish();
            return buffer;
        });

        var gpu = harness.ReadBack(owner, owner.Offset(address + 0x100), 0x40);
        Assert.Equal(stored, gpu[..0x20]);
        Assert.All(gpu[0x20..], value => Assert.Equal(0x77, value));
        Assert.Equal(stored, harness.Read(address + 0x100, 0x20));
        harness.Shutdown();
    }

    [Fact]
    public void OverlappingPreparedBindingsUseTheFinalCacheAllocation()
    {
        if (_vulkan is null) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x20000, ReadWrite);
        harness.Worker.Run(() =>
        {
            harness.Scheduler.Begin(new SubmissionContext());
            VulkanVideoPresenter.PrepareCachedBufferAllocations(harness.Cache,
            [
                new GuestMemoryBuffer(address, [], 0, 0x8000, false),
                new GuestMemoryBuffer(address + 0x4000, [], 0, 0x10000, false),
            ]);
            var first = harness.Cache.ObtainBuffer(address, 0x8000, false);
            var second = harness.Cache.ObtainBuffer(address + 0x4000, 0x10000, false);
            harness.Scheduler.Finish();
            Assert.NotEqual(0UL, first.Buffer.Handle.Handle);
            Assert.Same(first.Buffer, second.Buffer);
        });
    }

    [Fact]
    public void MergedAllocationPreservesBothGpuWrittenRanges()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        harness.Worker.Run(() =>
        {
            var first = harness.Cache.ObtainBuffer(address, 4, isWritten: true);
            first.Buffer.Fill(first.Offset, 4, 0x12345678);
            var second = harness.Cache.ObtainBuffer(address + 2 * Page, 4, isWritten: true);
            second.Buffer.Fill(second.Offset, 4, 0xABCDEF01);
            Assert.Equal(2, harness.Cache.BufferCount);
            _ = harness.Cache.FindBuffer(address, 2 * Page + 4);
            Assert.Equal(1, harness.Cache.BufferCount);
        });
        Assert.True(harness.Store.DownloadToCpu(address, 2 * Page + 4));
        Assert.Equal(0x12345678U, BitConverter.ToUInt32(harness.Read(address, 4)));
        Assert.Equal(0xABCDEF01U, BitConverter.ToUInt32(harness.Read(address + 2 * Page, 4)));
        Assert.False(harness.Cache.HasGpuDirtyBytes(address, 2 * Page + 4));
        harness.Shutdown();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UploadSourcePacksRangesAndSurvivesUntilGpuCompletion(bool useTemporaryBuffer)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        harness.Write(address, [1, 2, 3, 4, 5, 6, 7, 8]);
        harness.Write(address + 32, [9, 10, 11, 12, 13, 14, 15, 16]);
        harness.Worker.Run(() =>
        {
            using var staging = new GpuRingBuffer(_vulkan.DeviceInfo, harness.Scheduler,
                GpuBufferUsage.Upload, useTemporaryBuffer ? 8UL : 128UL);
            if (!useTemporaryBuffer) staging.Copy(new byte[16], 4);
            var uploader = new GuestBufferUploader(_vulkan.DeviceInfo, harness.Scheduler, harness.Memory, staging);
            BufferCopy[] regions = [new(0, 0, 8), new(8, 32, 8)];
            var source = uploader.PrepareSource(address, regions, 16, address, 40);
            Assert.NotNull(source);
            Assert.Equal(useTemporaryBuffer, !ReferenceEquals(staging, source));
            Assert.Equal(useTemporaryBuffer ? 0UL : 16UL, regions[0].SrcOffset);
            Assert.Equal(regions[0].SrcOffset + 8, regions[1].SrcOffset);
            Assert.Equal(32UL, regions[1].DstOffset);
            using var download = new GpuBuffer(_vulkan.DeviceInfo, harness.Scheduler,
                GpuBufferUsage.Download, 0, GpuBuffer.AllFlags, 16);
            download.CopyFrom(harness.Scheduler.Current, source, regions[0].SrcOffset, 0, 16,
                AccessFlags.HostWriteBit, AccessFlags.None,
                AccessFlags.MemoryReadBit | AccessFlags.MemoryWriteBit, AccessFlags.HostReadBit);
            Assert.NotEqual(0UL, source.Handle.Handle);
            harness.Scheduler.Finish();
            download.Invalidate(0, 16);
            Assert.Equal(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16 },
                download.Mapped[..16].ToArray());
            Assert.Equal(useTemporaryBuffer, source.Handle.Handle == 0);
        });
        harness.Shutdown();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ALargeUploadCopiesTheSameBytesInParallel(bool useTemporaryBuffer)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        const int length = 0x60000;
        var address = harness.MapBacked(0x100000, ReadWrite);
        var pattern = new byte[length];
        for (var index = 0; index < length; index++) pattern[index] = (byte)(index * 7 + index / 4096);
        harness.Write(address, pattern);
        harness.Write(address + 0x80000, pattern);
        harness.Worker.Run(() =>
        {
            using var staging = new GpuRingBuffer(_vulkan.DeviceInfo, harness.Scheduler,
                GpuBufferUsage.Upload, useTemporaryBuffer ? 8UL : 2UL * length);
            using var parallel = new ParallelGuestCopy(harness.Memory, 3);
            var uploader = new GuestBufferUploader(_vulkan.DeviceInfo, harness.Scheduler, harness.Memory, staging, parallel);
            BufferCopy[] regions = [new(0, 0, length), new(length, 0x80000, length)];
            var source = uploader.PrepareSource(address, regions, 2 * length, address, 0x80000 + length);
            Assert.NotNull(source);
            Assert.Equal(useTemporaryBuffer, !ReferenceEquals(staging, source));
            using var download = new GpuBuffer(_vulkan.DeviceInfo, harness.Scheduler,
                GpuBufferUsage.Download, 0, GpuBuffer.AllFlags, 2 * length);
            download.CopyFrom(harness.Scheduler.Current, source, regions[0].SrcOffset, 0, 2 * length,
                AccessFlags.HostWriteBit, AccessFlags.None,
                AccessFlags.MemoryReadBit | AccessFlags.MemoryWriteBit, AccessFlags.HostReadBit);
            harness.Scheduler.Finish();
            download.Invalidate(0, 2 * length);
            Assert.Equal(pattern, download.Mapped[..length].ToArray());
            Assert.Equal(pattern, download.Mapped[length..(2 * length)].ToArray());
        });
        harness.Shutdown();
    }

    [Fact]
    public void EmptyUploadDoesNotReserveStagingBytes()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        harness.Worker.Run(() =>
        {
            using var staging = new GpuRingBuffer(_vulkan.DeviceInfo, harness.Scheduler, GpuBufferUsage.Upload, 128);
            var uploader = new GuestBufferUploader(_vulkan.DeviceInfo, harness.Scheduler, harness.Memory, staging);
            Assert.Null(uploader.PrepareSource(0, [], 0, 0, 0));
            Assert.True(staging.TryMap(128, out var offset, 4));
            Assert.Equal(0UL, offset);
        });
        harness.Shutdown();
    }

    [Fact]
    public void ReplacedBufferRemainsAliveUntilRecordedCopiesComplete()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        harness.Worker.Run(() =>
        {
            var originalIdentifier = harness.Cache.FindBuffer(address, Page);
            var original = harness.Cache.GetBuffer(originalIdentifier);
            var replacementIdentifier = harness.Cache.FindBuffer(address, 2 * Page);
            Assert.NotEqual(originalIdentifier, replacementIdentifier);
            Assert.Equal(replacementIdentifier, harness.Cache.FindBuffer(address, Page));
            Assert.Same(original, harness.Cache.GetBuffer(originalIdentifier));
            Assert.NotEqual(0UL, original.Handle.Handle);
            // The request ran past the original: the replacement doubles it (1 + 1 pages) beside the original.
            Assert.Equal(3 * Page, harness.Cache.TotalUsedMemory);
            harness.Scheduler.Finish();
            Assert.Equal(0UL, original.Handle.Handle);
            Assert.NotEqual(0UL, harness.Cache.GetBuffer(replacementIdentifier).Handle.Handle);
        });
        harness.Shutdown();
    }

    private const GuestPageProtection ReadWrite = GuestPageProtection.Read | GuestPageProtection.Write;

    private readonly HeadlessVulkan? _vulkan;

    public GuestBufferCacheTests(HeadlessVulkanFixture fixture) => _vulkan = fixture.Vulkan;

    // Forwards to the real backing but refuses alias writes when asked to.
    private sealed class FailingBacking(IGuestBackedSpace inner) : IGuestBackedSpace
    {
        public bool FailWrites { get; set; }

        public bool TryHoldRange(ulong address, ulong size) => inner.TryHoldRange(address, size);

        public bool TryHoldRangeAtOrAbove(ulong searchStart, ulong size, ulong alignment, out ulong address) =>
            inner.TryHoldRangeAtOrAbove(searchStart, size, alignment, out address);

        public bool TryMapBacked(ulong address, ulong size, ulong backingOffset, GuestPageProtection protection, out HostViewFailure failure) =>
            inner.TryMapBacked(address, size, backingOffset, protection, out failure);

        public bool TryUnmapBacked(ulong address, ulong size) => inner.TryUnmapBacked(address, size);

        public bool TryClearBacking(ulong offset, ulong size) => inner.TryClearBacking(offset, size);

        public bool IsBackedView(ulong address) => inner.IsBackedView(address);

        public bool IsBackedRange(ulong address, ulong size) => inner.IsBackedRange(address, size);

        public bool TryGetMappingBounds(ulong address, out ulong begin, out ulong end) =>
            inner.TryGetMappingBounds(address, out begin, out end);

        public int Copies { get; private set; }
        public bool TryEnterBackingAliasAccess() => !FailWrites && inner.TryEnterBackingAliasAccess();
        public void ExitBackingAliasAccess() => inner.ExitBackingAliasAccess();
        public bool TryResolveBackingAlias(ulong address, ulong size, out ulong alias) => inner.TryResolveBackingAlias(address, size, out alias);

        public bool TryWriteBacking(ulong address, ReadOnlySpan<byte> data)
        {
            Copies++;
            return !FailWrites && inner.TryWriteBacking(address, data);
        }

        public ParallelGuestCopy.Reader? Read;
        public bool TryReadBacking(ulong address, Span<byte> data) =>
            Read is null ? inner.TryReadBacking(address, data) : Read(address, data);
    }

    private static byte[] Pattern(int size, byte seed)
    {
        var bytes = new byte[size];
        for (var i = 0; i < size; i++)
        {
            bytes[i] = (byte)(seed + i);
        }

        return bytes;
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public void GpuOwnedIndices_KeepGuestOffsetWithoutPublishingToCpu(int stride)
    {
        if (_vulkan is null) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        harness.Worker.Run(() =>
        {
            var (buffer, offset) = harness.Cache.ObtainBuffer(address, 0x100, isWritten: true);
            buffer.Fill(offset, 0x100, 0x00020001);
        });
        GuestGpuMemoryHook.Attach(harness.Gpu);
        try
        {
            Assert.True(harness.Cache.HasGpuDirtyPages(address, 0x100));

            var indexAddress = address + 7UL * (ulong)stride;
            var indexLength = 6UL * (ulong)stride;
            var (resident, offset) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(indexAddress, indexLength, false));
            Assert.Equal(7UL * (ulong)stride, offset);
            var gpuBytes = harness.ReadBack(resident, offset, indexLength);
            Assert.Contains(gpuBytes, value => value != 0);

            Assert.True(harness.Store.DownloadToCpu(address, 0x100));
            var cpuBytes = new byte[indexLength];
            Assert.True(harness.Memory.TryRead(indexAddress, cpuBytes));
            Assert.Equal(gpuBytes, cpuBytes);
        }
        finally
        {
            GuestGpuMemoryHook.Attach(null);
        }
    }

    [Fact]
    public void ManagedGuestWrites_MarkTheBufferAfterTheWriteAndKeepItsProtection()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x20000, ReadWrite);
        var (buffer, offset) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, 0x8000, isWritten: false));
        harness.Worker.Run(() =>
        {
            var (written, writtenOffset) = harness.Cache.ObtainBuffer(address + 0x10000, 0x100, isWritten: true);
            written.Fill(writtenOffset, 0x100, 0x5A5A5A5A);
        });
        GuestGpuMemoryHook.Attach(harness.Gpu);
        try
        {
            Assert.True(harness.Memory.TryWrite(address + 0x40, Pattern(0x20, 6)));
            Assert.True(harness.Memory.TryCopy(address + 0x1040, address + 0x40, 0x20));
            Assert.Equal(HostPageProtection.ReadOnly, harness.Protection(address));
            Assert.Equal(HostPageProtection.ReadOnly, harness.Protection(address + 0x1000));
            Assert.True(harness.Cache.HasCpuDirtyPages(address, 0x2000));
            var (again, againOffset) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, 0x8000, isWritten: false));
            Assert.Same(buffer, again);
            Assert.Equal(Pattern(0x20, 6), harness.ReadBack(again, againOffset + 0x40, 0x20));
            Assert.Equal(Pattern(0x20, 6), harness.ReadBack(again, againOffset + 0x1040, 0x20));

            Assert.True(harness.Memory.TryWrite(address + 0x10010, Pattern(0x10, 7)));
            Assert.False(harness.Cache.HasGpuDirtyPages(address + 0x10000, 0x1000));
            var bytes = harness.Read(address + 0x10000, 0x100);
            Assert.Equal(0x5A5A5A5Au, BitConverter.ToUInt32(bytes, 0));
            Assert.Equal(Pattern(0x10, 7), bytes[0x10..0x20]);
            Assert.Equal(0x5A5A5A5Au, BitConverter.ToUInt32(bytes, 0x20));
        }
        finally
        {
            GuestGpuMemoryHook.Attach(null);
        }

        harness.Shutdown();
    }

    [Fact]
    public void UploadBatch_SharesOneBarrierPairUntilAnUploadRewritesBytesOfTheBatch()
    {
        if (_vulkan is null) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x20000, ReadWrite);
        harness.Write(address + 0x40, Pattern(0x100, 1));
        harness.Write(address + 0x10040, Pattern(0x100, 2));
        var pairs = harness.Worker.Run(() =>
        {
            _ = harness.Cache.ObtainBuffer(address, 0x20000, isWritten: false);
            harness.Scheduler.Finish();
            return harness.Cache.UploadBarrierPairs;
        });
        Assert.True(harness.Store.MarkCpuWrite(address + 0x40, 8));
        Assert.True(harness.Store.MarkCpuWrite(address + 0x10040, 8));
        harness.Write(address + 0x40, Pattern(0x100, 3));
        harness.Write(address + 0x10040, Pattern(0x100, 4));

        var (buffer, _) = harness.Worker.Run(() =>
        {
            harness.Cache.BeginUploadBatch();
            var obtained = harness.Cache.ObtainBuffer(address + 0x40, 0x4100, isWritten: false);
            _ = harness.Cache.ObtainBuffer(address + 0x10040, 0x4100, isWritten: false);
            return obtained;
        });
        Assert.Equal(pairs + 1, harness.Worker.Run(() => harness.Cache.UploadBarrierPairs));

        Assert.True(harness.Store.MarkCpuWrite(address + 0x40, 8));
        harness.Write(address + 0x40, Pattern(0x100, 5));
        harness.Worker.Run(() =>
        {
            _ = harness.Cache.ObtainBuffer(address + 0x40, 0x4100, isWritten: false);
            harness.Cache.EndUploadBatch();
        });

        Assert.Equal(pairs + 2, harness.Worker.Run(() => harness.Cache.UploadBarrierPairs));
        Assert.Equal(Pattern(0x100, 5), harness.ReadBack(buffer, 0x40, 0x100));
        Assert.Equal(Pattern(0x100, 4), harness.ReadBack(buffer, 0x10040, 0x100));
        harness.Shutdown();
    }

    [Fact]
    public void ObtainBuffer_CreatesRegistersAndUploadsOnlyCpuDirtyPages()
    {
        if (_vulkan is null) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var version1 = Pattern(0x100, 1);
        harness.Write(address + 0x40, version1);

        // Larger than one caching page, so the request bypasses the stream ring.
        var (buffer, offset) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address + 0x40, 0x4100, isWritten: false));
        Assert.Equal(1, harness.Cache.BufferCount);
        Assert.Equal(address, buffer.CpuAddress);
        Assert.Equal(2 * Page, buffer.Size);
        Assert.Equal(0x40UL, offset);
        Assert.Equal(buffer.CpuAddress, harness.Cache.GetBuffer(harness.Cache.FindBuffer(address, 8)).CpuAddress);
        Assert.Equal(version1, harness.ReadBack(buffer, 0x40, 0x100));
        Assert.False(harness.Cache.HasCpuDirtyPages(address, 0x8000));
        Assert.True(harness.Cache.HasCpuDirtyPages(address + 0x8000, 0x1000));
        Assert.Equal(HostPageProtection.ReadOnly, harness.Protection(address));
        Assert.Equal(HostPageProtection.ReadOnly, harness.Protection(address + 0x6000));
        Assert.Equal(HostPageProtection.ReadWrite, harness.Protection(address + 0x8000));

        // The BDA table maps every 16 KiB page of the buffer to its device address.
        var slice = harness.ReadBack(harness.Cache.BdaPageTableBuffer, (address >> GuestBufferCache.CachingPageBits) * 8, 24);
        Assert.Equal(buffer.DeviceAddress, BitConverter.ToUInt64(slice, 0));
        Assert.Equal(buffer.DeviceAddress + Page, BitConverter.ToUInt64(slice, 8));
        Assert.Equal(0UL, BitConverter.ToUInt64(slice, 16));

        // A CPU write marks the page dirty again and the next obtain uploads the new bytes.
        var version2 = Pattern(0x100, 9);
        Assert.True(harness.Store.MarkCpuWrite(address + 0x40, 8));
        Assert.Equal(HostPageProtection.ReadWrite, harness.Protection(address));
        Assert.Equal(HostPageProtection.ReadOnly, harness.Protection(address + 0x1000));
        harness.Write(address + 0x40, version2);
        var (again, _) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address + 0x40, 0x4100, isWritten: false));
        Assert.Same(buffer, again);
        Assert.Equal(version2, harness.ReadBack(buffer, 0x40, 0x100));
        Assert.Equal(HostPageProtection.ReadOnly, harness.Protection(address));

        harness.Shutdown();
        Assert.Equal(HostPageProtection.ReadWrite, harness.Protection(address));
    }

    [Fact]
    public void ObtainBuffer_SmallReadOfADirtyPageUsesTheStreamRing()
    {
        if (_vulkan is null) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        harness.Write(address, Pattern(0x80, 3));

        Assert.True(harness.Cache.PrefersStreamCopy(address, 0x80, false));
        Assert.False(harness.Cache.HistoryTracker.HasRegion(address, Page));
        var (buffer, offset) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, 0x80, isWritten: false));

        Assert.Equal(harness.Cache.GetUtilityBuffer(GpuBufferUsage.Stream).Handle.Handle, buffer.Handle.Handle);
        Assert.Equal(Pattern(0x80, 3), buffer.Mapped.Slice((int)offset, 0x80).ToArray());
        Assert.Equal(0, harness.Cache.BufferCount);
        Assert.True(harness.Cache.HasCpuDirtyPages(address, Page));
        harness.Shutdown();
    }

    [Fact]
    public void ObtainBuffer_StreamReadFollowsAReplacedBackingView()
    {
        if (_vulkan is null) return;
        using var harness = new CacheHarness(_vulkan);
        const ulong size = 0x10000;
        var address = harness.MapBacked(size, ReadWrite);
        byte[] ReadStream() => harness.Worker.Run(() =>
        {
            var (buffer, offset) = harness.Cache.ObtainBuffer(address + 0x80, 0x80, isWritten: false);
            Assert.IsType<GpuRingBuffer>(buffer);
            return buffer.Mapped.Slice((int)offset, 0x80).ToArray();
        });

        harness.Write(address + 0x80, Pattern(0x80, 3));
        Assert.Equal(Pattern(0x80, 3), ReadStream());
        harness.Gpu.Unregister(address, size);
        Assert.True(harness.Memory.TryUnmapBacked(address, size));
        Assert.True(harness.Memory.TryMapBacked(address, size, size, ReadWrite, out _));
        harness.Gpu.Register(address, size, ReadWrite);
        harness.Write(address + 0x80, Pattern(0x80, 4));
        Assert.Equal(Pattern(0x80, 4), ReadStream());
        harness.Shutdown();
    }

    [Fact]
    public void ObtainBuffer_RepeatedStreamReadInOneObservationSharesTheCopy()
    {
        if (_vulkan is null) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        harness.Write(address, Pattern(0x400, 3));
        harness.Cache.ObservationGated = true;

        var first = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, 0x80, isWritten: false));
        var second = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, 0x80, isWritten: false));
        Assert.Same(first.Buffer, second.Buffer);
        Assert.Equal(first.Offset, second.Offset);

        var before = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address + 0x100, 0x80, isWritten: false));
        harness.Cache.NoteObservation();
        harness.Write(address + 0x100, Pattern(0x80, 4));
        var observed = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address + 0x100, 0x80, isWritten: false));
        Assert.NotEqual(before.Offset, observed.Offset);
        Assert.Equal(Pattern(0x80, 4), observed.Buffer.Mapped.Slice((int)observed.Offset, 0x80).ToArray());

        var beforeSubmit = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address + 0x200, 0x80, isWritten: false));
        harness.Worker.Run(() => harness.Scheduler.Finish());
        var afterSubmit = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address + 0x200, 0x80, isWritten: false));
        Assert.Same(beforeSubmit.Buffer, afterSubmit.Buffer);
        Assert.NotEqual(beforeSubmit.Offset, afterSubmit.Offset);
        harness.Shutdown();
    }

    [Fact]
    public void ObtainBuffer_RewrittenLargeReadUsesCurrentBytesFromTheStreamRing()
    {
        if (_vulkan is null) return;
        using var harness = new CacheHarness(_vulkan);
        const int size = 0x4100;
        var address = harness.MapBacked(0x10000, ReadWrite);
        harness.Write(address, Pattern(size, 1));
        _ = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, size, isWritten: false));

        MarkRangeWritten();
        harness.Write(address, Pattern(size, 2));
        _ = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, size, isWritten: false));

        MarkRangeWritten();
        var latest = Pattern(size, 3);
        harness.Write(address, latest);
        var (buffer, offset) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, size, isWritten: false));
        Assert.Equal(harness.Cache.GetUtilityBuffer(GpuBufferUsage.Stream).Handle.Handle, buffer.Handle.Handle);
        Assert.Equal(latest, buffer.Mapped.Slice((int)offset, size).ToArray());
        Assert.Equal(HostPageProtection.ReadWrite, harness.Protection(address));
        Assert.Equal(HostPageProtection.ReadWrite, harness.Protection(address + Page));
        harness.Shutdown();

        void MarkRangeWritten()
        {
            Assert.True(harness.Store.MarkCpuWrite(address, size));
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void PersistentReadTracksHotPagesAndPreservesEachUpload(bool formatted, bool entireRangeHot)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        const ulong size = 3 * Page;
        var address = harness.MapBacked(0x10000, ReadWrite);
        var expected = Pattern((int)size, 1);
        harness.Write(address, expected);
        var (buffer, offset) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, size, false, formatted));
        var writeAddress = entireRangeHot ? address : address + Page;
        var writeSize = entireRangeHot ? size : Page;

        for (var version = 2; version <= 4; version++)
        {
            Assert.True(harness.Store.MarkCpuWrite(writeAddress, writeSize));
            var changedBytes = Pattern((int)writeSize, (byte)version);
            harness.Write(writeAddress, changedBytes);
            changedBytes.CopyTo(expected, (int)(writeAddress - address));
            var current = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, size, false, formatted));
            Assert.Same(buffer, current.Buffer);
            Assert.False(harness.Cache.HasCpuDirtyPages(address, size));
            Assert.Equal(HostPageProtection.ReadOnly, harness.Protection(writeAddress));
            Assert.Equal(expected, harness.ReadBack(buffer, offset, size));

            var repeated = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, size, false, formatted));
            Assert.Same(buffer, repeated.Buffer);
            Assert.False(harness.Cache.HasCpuDirtyPages(address, size));
        }

        harness.Shutdown();
    }

    [Fact]
    public void FullStreamRingFallsBackToTrackedStorageAndAllowsLaterStreaming()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        const ulong size = 2 * Page;
        var address = harness.MapBacked(0x10000, ReadWrite);
        var (buffer, _) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, size, false, true));
        for (var version = 1; version <= 2; version++)
        {
            Assert.True(harness.Store.MarkCpuWrite(address, size));
            harness.Write(address, Pattern((int)size, (byte)version));
            _ = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, size, false, true));
        }

        Assert.True(harness.Store.MarkCpuWrite(address, size));
        var expected = Pattern((int)size, 3);
        harness.Write(address, expected);
        var stream = (GpuRingBuffer)harness.Cache.GetUtilityBuffer(GpuBufferUsage.Stream);
        using (stream.RetainContents())
        {
            var current = harness.Worker.Run(() =>
            {
                Assert.True(stream.TryMap(stream.Size, out _));
                stream.Commit();
                return harness.Cache.ObtainBuffer(address, size, false);
            });
            Assert.Same(buffer, current.Buffer);
            Assert.False(harness.Cache.HasCpuDirtyPages(address, size));
            Assert.Equal(HostPageProtection.ReadOnly, harness.Protection(address));
            Assert.Equal(expected, harness.ReadBack(current.Buffer, current.Offset, size));
        }

        Assert.True(harness.Store.MarkCpuWrite(address, size));
        expected = Pattern((int)size, 4);
        harness.Write(address, expected);
        var streamed = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, size, false));
        Assert.Same(stream, streamed.Buffer);
        Assert.True(harness.Cache.HasCpuDirtyPages(address, size));
        Assert.Equal(HostPageProtection.ReadWrite, harness.Protection(address));
        Assert.Equal(expected, harness.ReadBack(streamed.Buffer, streamed.Offset, size));
        harness.Shutdown();
    }

    [Fact]
    public void WrittenObtain_MakesThePageGpuDirtyUntilACpuFaultDownloadsIt()
    {
        if (_vulkan is null) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x20000, ReadWrite);
        var hops = 0;

        harness.Worker.Run(() =>
        {
            var (buffer, offset) = harness.Cache.ObtainBuffer(address + 0x100, 0x200, isWritten: true);
            buffer.Fill(offset, 0x200, 0x11223344);
        });
        Assert.True(harness.Cache.HasGpuDirtyPages(address, Page));
        Assert.True(harness.Cache.HasGpuDirtyBytes(address + 0x100, 0x200));
        Assert.Equal(HostPageProtection.NoAccess, harness.Protection(address));
        Assert.Equal(HostPageProtection.ReadWrite, harness.Protection(address + Page));

        // The read fault arrives from a foreign thread and returns after the download landed.
        var faultThread = Environment.CurrentManagedThreadId;
        harness.Worker.Post(() => Interlocked.Increment(ref hops));
        Assert.True(harness.Store.DownloadToCpu(address + 0x104, 8));
        Assert.NotEqual(faultThread, harness.Worker.Relay.IsGpuQueueThread ? faultThread : 0);
        Assert.False(harness.Cache.HasGpuDirtyPages(address, Page));
        Assert.False(harness.Cache.HasGpuDirtyBytes(address, 0x20000));
        Assert.Equal(HostPageProtection.ReadOnly, harness.Protection(address));
        var bytes = harness.Read(address + 0x100, 0x200);
        Assert.All(Enumerable.Range(0, 0x80), i => Assert.Equal(0x11223344u, BitConverter.ToUInt32(bytes, i * 4)));
        Assert.Equal(0, harness.Read(address + 0x300, 4)[0]);

        // A second fault on the clean page needs no hop and still counts as handled.
        Assert.True(harness.Store.DownloadToCpu(address + 0x104, 8));
        Assert.True(harness.Store.MarkCpuWrite(address + 0x104, 8));
        Assert.Equal(HostPageProtection.ReadWrite, harness.Protection(address));
        Assert.False(harness.Store.DownloadToCpu(address + 0x40_0000, 8));
        harness.Shutdown();
    }

    [Fact]
    public void HasGpuDirtyBytes_StaysExactForReadersWhileRangesChange()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x40000, ReadWrite);
        harness.Worker.Run(() =>
        {
            var (buffer, offset) = harness.Cache.ObtainBuffer(address, 0x100, isWritten: true);
            buffer.Fill(offset, 0x100, 1);
        });
        using var stop = new ManualResetEventSlim();
        var wrong = 0;
        var readers = Enumerable.Range(0, 4).Select(_ => new Thread(() =>
        {
            while (!stop.IsSet)
            {
                if (!harness.Cache.HasGpuDirtyBytes(address + 0x80, 8) || harness.Cache.HasGpuDirtyBytes(address + 0x30000, 0x1000) ||
                    harness.Cache.HasGpuDirtyBytes(address + 0x100, 0x100))
                {
                    Interlocked.Increment(ref wrong);
                }
            }
        })).ToArray();
        foreach (var reader in readers)
        {
            reader.Start();
        }

        for (var round = 0; round < 50; round++)
        {
            var moving = address + 0x10000 + (ulong)(round % 4) * 0x1000;
            harness.Worker.Run(() =>
            {
                var (buffer, offset) = harness.Cache.ObtainBuffer(moving, 0x40, isWritten: true);
                buffer.Fill(offset, 0x40, (uint)round);
            });
            Assert.True(harness.Cache.HasGpuDirtyBytes(moving, 0x40));
            Assert.True(harness.Store.DownloadToCpu(moving, 8));
            Assert.False(harness.Cache.HasGpuDirtyBytes(moving, 0x40));
        }

        stop.Set();
        foreach (var reader in readers)
        {
            reader.Join();
        }

        Assert.Equal(0, wrong);
        Assert.True(harness.Cache.HasGpuDirtyBytes(address, 0x100));
        harness.Shutdown();
    }

    [Fact]
    public void WriteFault_OnAGpuDirtyPageDownloadsThenReleasesTheWrite()
    {
        if (_vulkan is null) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        harness.Worker.Run(() =>
        {
            var (buffer, offset) = harness.Cache.ObtainBuffer(address, 0x40, isWritten: true);
            buffer.Fill(offset, 0x40, 0xCAFEF00D);
        });

        Assert.True(harness.Store.MarkCpuWrite(address + 8, 8));

        Assert.Equal(HostPageProtection.ReadWrite, harness.Protection(address));
        Assert.True(harness.Cache.HasCpuDirtyPages(address, Page));
        Assert.Equal(0xCAFEF00Du, BitConverter.ToUInt32(harness.Read(address + 0x3C, 4)));
        harness.Shutdown();
    }

    [Fact]
    public void LandedCpuWrite_MarksAnUploadedPageAgainAndNeverDownloads()
    {
        if (_vulkan is null) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        harness.Write(address + 0x40, Pattern(0x100, 1));
        var (buffer, _) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address + 0x40, 0x4100, isWritten: false));
        Assert.False(harness.Cache.HasCpuDirtyPages(address, 0x4140));
        Assert.Equal(HostPageProtection.ReadOnly, harness.Protection(address));

        // A managed write lands through the backing after an upload made the page clean.
        var landed = Pattern(0x100, 9);
        harness.Write(address + 0x40, landed);
        harness.Store.MarkCpuWriteLanded(address + 0x40, 0x100);
        Assert.True(harness.Cache.HasCpuDirtyPages(address, 0x1000));
        Assert.Equal(HostPageProtection.ReadWrite, harness.Protection(address));
        var (again, _) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address + 0x40, 0x4100, isWritten: false));
        Assert.Same(buffer, again);
        Assert.Equal(landed, harness.ReadBack(buffer, 0x40, 0x100));

        // On a page the GPU wrote, no download replaces the bytes the write left.
        var gpuWritten = harness.MapBacked(0x10000, ReadWrite);
        harness.Worker.Run(() =>
        {
            var (target, offset) = harness.Cache.ObtainBuffer(gpuWritten, 0x40, isWritten: true);
            target.Fill(offset, 0x40, 0xCAFEF00D);
        });
        var cpuBytes = Pattern(8, 0x70);
        harness.Write(gpuWritten + 8, cpuBytes);
        harness.Store.MarkCpuWriteLanded(gpuWritten + 8, 8);
        Assert.True(harness.Cache.HasGpuDirtyPages(gpuWritten, Page));
        var after = new byte[8];
        Assert.True(harness.Memory.TryReadBacking(gpuWritten + 8, after));
        Assert.Equal(cpuBytes, after);
        harness.Shutdown();
    }

    [Fact]
    public void EmulatorWrite_KeepsTheWriteWatchAndTheNextObtainUploadsTheBytes()
    {
        if (_vulkan is null) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var (buffer, _) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, 0x4100, isWritten: false));
        Assert.Equal(HostPageProtection.ReadOnly, harness.Protection(address));

        var written = Pattern(0x40, 5);
        harness.Write(address + 0x80, written);
        Assert.True(harness.Store.NoteEmulatorWrite(address + 0x80, 0x40));

        Assert.Equal(HostPageProtection.ReadOnly, harness.Protection(address));
        Assert.True(harness.Cache.HasCpuDirtyPages(address, Page));
        var (again, _) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, 0x4100, isWritten: false));
        Assert.Same(buffer, again);
        Assert.Equal(written, harness.ReadBack(buffer, 0x80, 0x40));
        Assert.Equal(HostPageProtection.ReadOnly, harness.Protection(address));
        Assert.False(harness.Store.NoteEmulatorWrite(0x40_0000, 8));
        harness.Shutdown();
    }

    [Fact]
    public void EmulatorWrite_OverAGpuDirtyPageLeavesItToTheGpu()
    {
        if (_vulkan is null) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        harness.Worker.Run(() =>
        {
            var (buffer, offset) = harness.Cache.ObtainBuffer(address, 0x40, isWritten: true);
            buffer.Fill(offset, 0x40, 0xCAFEF00D);
        });

        Assert.True(harness.Store.NoteEmulatorWrite(address + 8, 8));

        Assert.True(harness.Cache.HasGpuDirtyPages(address, Page));
        var backing = new byte[4];
        Assert.True(harness.Memory.TryReadBacking(address + 0x3C, backing));
        Assert.NotEqual(0xCAFEF00Du, BitConverter.ToUInt32(backing));
        harness.Shutdown();
    }

    [Fact]
    public void UnalignedReadbackAcrossDownloadBatchesPreservesAdjacentGuestBytes()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan, backingBytes: 64 * 1024 * 1024);
        const int downloadSize = 32 * 1024 * 1024 + 7;
        var address = harness.MapBacked(32 * 1024 * 1024 + Page, ReadWrite);
        harness.Write(address, [0x71, 0x72, 0x73]);
        harness.Write(address + 3 + downloadSize, [0x74, 0x75]);
        harness.Worker.Run(() =>
        {
            var (buffer, offset) = harness.Cache.ObtainBuffer(address + 3, downloadSize, isWritten: true);
            buffer.Fill(offset - 3, (ulong)downloadSize + 5, 0xA5A5A5A5);
        });

        Assert.True(harness.Cache.HasGpuDirtyBytes(address + 3, downloadSize));
        Assert.True(harness.Store.DownloadToCpu(address + 3, downloadSize));
        Assert.Equal(new byte[] { 0x71, 0x72, 0x73 }, harness.Read(address, 3));
        Assert.Equal(new byte[] { 0x74, 0x75 }, harness.Read(address + 3 + downloadSize, 2));
        Assert.True(harness.Read(address + 3, downloadSize).AsSpan().IndexOfAnyExcept((byte)0xA5) < 0);
        Assert.False(harness.Cache.HasGpuDirtyBytes(address, (ulong)downloadSize + 5));
        Assert.False(harness.Cache.HasGpuDirtyPages(address, (ulong)downloadSize + 5));
        harness.Shutdown();
    }

    [Fact]
    public void WriteHostMemory_LandsInGuestMemoryAndEveryOverlappingBuffer()
    {
        if (_vulkan is null) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var (buffer, _) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, 0x8000, isWritten: false));

        harness.Worker.Run(() => harness.Cache.WriteHostMemory(address + 0x1000, Pattern(0x100, 7)));

        Assert.Equal(Pattern(0x100, 7), harness.Read(address + 0x1000, 0x100));
        Assert.Equal(Pattern(0x100, 7), harness.ReadBack(buffer, 0x1000, 0x100));
        harness.Shutdown();
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(0, true)]
    [InlineData(1, true)]
    [InlineData(2, true)]
    public void ManagedWrite_InvalidatesTrackedPagesAcrossUntrackedRegions(int trackedRegionIndex, bool gpuWritten)
    {
        if (_vulkan is null) return;
        using var harness = new CacheHarness(_vulkan);
        const ulong regionBytes = TrackerLayout.BlockBytes;
        var address = harness.MapBacked(3 * regionBytes, ReadWrite);
        var trackedAddress = address + (ulong)trackedRegionIndex * regionBytes + 0x10000;
        harness.Worker.Run(() =>
        {
            var (buffer, offset) = harness.Cache.ObtainBuffer(trackedAddress, 0x8000, isWritten: gpuWritten);
            if (gpuWritten)
                buffer.Fill(offset, 0x8000, 0x11223344);
        });

        GuestGpuMemoryHook.Attach(harness.Gpu);
        try
        {
            var replacement = new byte[checked((int)(3 * regionBytes))];
            Array.Fill(replacement, (byte)0x5A);
            Assert.True(harness.Memory.TryWrite(address, replacement));
            Assert.False(harness.Cache.HasGpuDirtyPages(trackedAddress, 0x8000));
            Assert.Equal(gpuWritten ? HostPageProtection.ReadWrite : HostPageProtection.ReadOnly, harness.Protection(trackedAddress));
            Assert.True(harness.Store.DownloadToCpu(trackedAddress, 8));
            Assert.Equal(0x5A5A5A5Au, BitConverter.ToUInt32(harness.Read(trackedAddress, 4)));
            var (reuploaded, offset) = harness.Worker.Run(() =>
                harness.Cache.ObtainBuffer(trackedAddress, 0x8000, isWritten: false));
            Assert.Equal(0x5A5A5A5Au, BitConverter.ToUInt32(harness.ReadBack(reuploaded, offset, 4)));
            harness.Shutdown();
        }
        finally
        {
            GuestGpuMemoryHook.Attach(null);
        }
    }

    // A memory-to-memory DMA moves any number of bytes. Both copy paths move a count that is not a whole
    // number of dwords across a caching page and leave the bytes after it alone; the device path tracks
    // its tail as GPU-written, so a download returns it.
    [Fact]
    public void CopyBuffer_MovesByteCountsThatAreNotWholeDwords()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        const int size = 4098;
        var table = Pattern(size, 0x31);
        var source = address + 0x100;
        var hostDestination = address + Page - 0x800;
        var deviceDestination = address + 3 * Page - 0x800;
        harness.Write(source, table);
        harness.Write(hostDestination, Enumerable.Repeat((byte)0xEE, size + 2).ToArray());
        harness.Write(deviceDestination, Enumerable.Repeat((byte)0xEE, size + 2).ToArray());

        harness.Worker.Run(() => harness.Cache.CopyBuffer(hostDestination, source, size, dstGds: false, srcGds: false));
        Assert.Equal(table, harness.Read(hostDestination, size));
        Assert.Equal(new byte[] { 0xEE, 0xEE }, harness.Read(hostDestination + size, 2));
        Assert.False(harness.Cache.HasGpuDirtyBytes(hostDestination, size));

        harness.Worker.Run(() =>
        {
            var (buffer, offset) = harness.Cache.ObtainBuffer(deviceDestination, 0x100, isWritten: true);
            buffer.Fill(offset, 0x100, 0xDDDDDDDD);
            harness.Cache.CopyBuffer(deviceDestination, source, size, dstGds: false, srcGds: false);
        });
        Assert.True(harness.Cache.HasGpuDirtyBytes(deviceDestination + size - 2, 2));
        Assert.True(harness.Store.DownloadToCpu(deviceDestination, size + 2));
        Assert.Equal(table, harness.Read(deviceDestination, size));
        Assert.Equal(new byte[] { 0xEE, 0xEE }, harness.Read(deviceDestination + size, 2));
        harness.Shutdown();
    }

    [Theory]
    [InlineData(false, 0, 37)]
    [InlineData(false, 37, 0)]
    [InlineData(true, 0, 37)]
    [InlineData(true, 37, 0)]
    [InlineData(true, 37, 37)]
    public void CopyBuffer_OverlappingRangesPreserveUnreadBytes(bool onGpu, int source, int destination)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        const int size = 1024 * 1024 + 123;
        var address = harness.MapBacked(0x110000, ReadWrite);
        var expected = new byte[size + 64];
        new System.Random(42).NextBytes(expected);
        harness.Write(address, expected);
        Array.Copy(expected, source, expected, destination, size);

        harness.Worker.Run(() => harness.Cache.CopyBuffer(address + (ulong)destination, address + (ulong)source,
            size, dstGds: false, srcGds: false, onGpu: onGpu));
        if (onGpu)
        {
            Assert.True(harness.Store.DownloadToCpu(address, (ulong)expected.Length));
        }
        Assert.Equal(expected, harness.Read(address, expected.Length));
        harness.Shutdown();
    }

    [Fact]
    public void FillAndCopy_InvalidateImageBytesAndTexelObtainsReadTheImage()
    {
        if (_vulkan is null) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);

        harness.Worker.Run(() => harness.Cache.FillBuffer(0x100, 0x40, 0x5A5A5A5A, isGds: true));
        var gds = harness.ReadBack(harness.Cache.GdsBuffer, 0x100, 0x40);
        Assert.All(gds, value => Assert.Equal(0x5A, value));

        // A host fill over image bytes lands in guest memory and marks the image dirty.
        harness.Write(address, Pattern(0x10, 0x01));
        var request = Color32(address, 4);
        var imageIdentifier = harness.Acquire(ref request);
        Assert.False(harness.Image(imageIdentifier).IsCpuDirty);
        harness.Worker.Run(() => harness.Cache.FillBuffer(address, 0x10, 0x11111111, isGds: false));
        Assert.True(harness.Image(imageIdentifier).IsDefinitelyCpuDirty);
        Assert.Equal(Bytes(0x11111111u, 0x11111111u, 0x11111111u, 0x11111111u), harness.Read(address, 0x10));
        Assert.Equal(imageIdentifier, harness.Acquire(ref request));
        Assert.False(harness.Image(imageIdentifier).IsCpuDirty);
        Assert.Equal(Bytes(0x11111111u, 0x11111111u, 0x11111111u, 0x11111111u), harness.ReadImageBytes(harness.Image(imageIdentifier)));

        // A GPU copy from GDS into the image bytes leaves the result in the buffer store.
        harness.Worker.Run(() => harness.Cache.CopyBuffer(address, 0x100, 0x10, dstGds: false, srcGds: true));
        Assert.True(harness.Image(imageIdentifier).IsBufferModified);
        Assert.True(harness.Cache.HasGpuDirtyBytes(address, 0x10));
        Assert.Equal(imageIdentifier, harness.Acquire(ref request));
        Assert.False(harness.Image(imageIdentifier).IsBufferModified);
        Assert.Equal(Bytes(0x5A5A5A5Au, 0x5A5A5A5Au, 0x5A5A5A5Au, 0x5A5A5A5Au), harness.ReadImageBytes(harness.Image(imageIdentifier)));

        // A GPU-written image serves a texel obtain of its range through the image store; the
        // obtain is larger than a caching page so it does not take the stream ring.
        var texelAddress = address + 0x8000;
        harness.Write(texelAddress, Pattern(0x10, 0x02));
        var texelRequest = Color32(texelAddress, 4);
        var texelImageIdentifier = harness.Acquire(ref texelRequest);
        Assert.True(harness.Worker.Run(() => harness.Images.TryClearImageFromBuffer(texelAddress, 0x10, 0x22222222u)));
        Assert.True(harness.Image(texelImageIdentifier).IsGpuModified);
        var (texel, texelOffset) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(texelAddress, 0x4100, isWritten: false, isTexelBuffer: true));
        Assert.True(harness.Image(texelImageIdentifier).IsGpuModified);
        Assert.Equal(Bytes(0x22222222u, 0x22222222u, 0x22222222u, 0x22222222u), harness.ReadBack(texel, texelOffset, 0x10));
        Assert.False(harness.Cache.HasGpuDirtyBytes(texelAddress, 0x10));
        harness.Shutdown();
    }

    [Fact]
    public void SynchronizeBuffersInRange_UploadsDirtyPagesOfEveryBufferInTheRange()
    {
        if (_vulkan is null) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x20000, ReadWrite);
        var (buffer, _) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, 0x8000, isWritten: false));
        Assert.True(harness.Store.MarkCpuWrite(address + 0x4000, 8));
        harness.Write(address + 0x4000, Pattern(0x10, 5));

        harness.Worker.Run(() => harness.Cache.PrepareBda([new GuestSpan(address, 0x20000)]));

        Assert.False(harness.Cache.HasCpuDirtyPages(address, 0x8000));
        Assert.Equal(Pattern(0x10, 5), harness.ReadBack(buffer, 0x4000, 0x10));
        harness.Shutdown();
    }

    [Fact]
    public void DeviceAddressSweep_CountsTheSweptPagesInsideTheHandleWindows()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x40000, ReadWrite);
        _ = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, 0x40000, isWritten: false));
        Assert.True(harness.Store.MarkCpuWrite(address + 0x1000, 8));
        Assert.True(harness.Store.MarkCpuWrite(address + 0x30000, 8));
        _ = GuestBufferCache.TakeDirtyTrackingReport();

        harness.Worker.Run(() =>
        {
            harness.Cache.NoteDeviceAddressWindow(address + 0x20000);
            harness.Cache.PrepareBda([new GuestSpan(address, 0x40000)]);
        });

        var report = GuestBufferCache.TakeDirtyTrackingReport();
        Assert.Matches(@"sweep_pages=[1-9]", report);
        Assert.Matches(@"swept_pages=[1-9]", report);
        Assert.Matches(@"pages_in_handle_windows=[1-9]", report);
        Assert.Contains("stream_shared=", report);
        harness.Shutdown();
    }

    [Fact]
    public void DeviceAddressSweep_UploadsTheDirtyPagesOfEveryBufferInABlockAndProtectsThem()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x40000, ReadWrite);
        var (first, firstOffset) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, 0x8000, isWritten: false));
        var (second, secondOffset) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address + 0x20000, 0x8000, isWritten: false));
        Assert.NotSame(first, second);
        harness.Worker.Run(() => harness.Cache.PrepareBda([new GuestSpan(address, 0x40000)]));

        harness.Write(address + 0x1000, Pattern(0x20, 1));
        Assert.True(harness.Store.NoteEmulatorWrite(address + 0x1000, 0x20));
        Assert.True(harness.Store.MarkCpuWrite(address + 0x5000, 8));
        harness.Write(address + 0x5000, Pattern(0x20, 2));
        Assert.True(harness.Store.MarkCpuWrite(address + 0x21000, 8));
        harness.Write(address + 0x21000, Pattern(0x20, 3));
        Assert.Equal(HostPageProtection.ReadWrite, harness.Protection(address + 0x5000));

        harness.Worker.Run(() => harness.Cache.PrepareBda([new GuestSpan(address, 0x40000)]));

        Assert.False(harness.Cache.HasCpuDirtyPages(address, 0x8000));
        Assert.False(harness.Cache.HasCpuDirtyPages(address + 0x20000, 0x8000));
        Assert.Equal(HostPageProtection.ReadOnly, harness.Protection(address + 0x1000));
        Assert.Equal(HostPageProtection.ReadOnly, harness.Protection(address + 0x5000));
        Assert.Equal(HostPageProtection.ReadOnly, harness.Protection(address + 0x21000));
        Assert.Equal(Pattern(0x20, 1), harness.ReadBack(first, firstOffset + 0x1000, 0x20));
        Assert.Equal(Pattern(0x20, 2), harness.ReadBack(first, firstOffset + 0x5000, 0x20));
        Assert.Equal(Pattern(0x20, 3), harness.ReadBack(second, secondOffset + 0x1000, 0x20));

        harness.Write(address + 0x1000, Pattern(0x20, 4));
        Assert.True(harness.Store.NoteEmulatorWrite(address + 0x1000, 0x20));
        harness.Worker.Run(() => harness.Cache.PrepareBda([new GuestSpan(address, 0x40000)]));
        Assert.Equal(Pattern(0x20, 4), harness.ReadBack(first, firstOffset + 0x1000, 0x20));
        harness.Shutdown();
    }

    [Fact]
    public void DeviceAddressPreparationTracksHotWritesAndPreservesStreamedReads()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x20000, ReadWrite);
        const ulong size = 0x8000;
        var (buffer, offset) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, size, false));
        for (var write = 1; write <= 3; write++)
        {
            Assert.True(harness.Store.MarkCpuWrite(address, size));
            var expected = Pattern((int)size, (byte)write);
            harness.Write(address, expected);
            harness.Worker.Run(() =>
            {
                harness.Cache.PrepareBda([new GuestSpan(address, size)]);
                Assert.False(harness.Cache.HasCpuDirtyPages(address, size));
                Assert.False(harness.Cache.HasGpuDirtyPages(address, size));
                harness.Cache.PrepareBda([new GuestSpan(address, size)]);
            });
            Assert.Equal(expected, harness.ReadBack(buffer, offset, size));
        }

        Assert.True(harness.Store.MarkCpuWrite(address, size));
        var latest = Pattern((int)size, 4);
        harness.Write(address, latest);
        var (stream, streamOffset) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, size, false));
        Assert.NotSame(buffer, stream);
        Assert.True(harness.Cache.HasCpuDirtyPages(address, size));
        Assert.Equal(latest, harness.ReadBack(stream, streamOffset, size));
        harness.Shutdown();
    }

    [Fact]
    public async Task CleanDeviceAddressSweepKeepsGpuOwnershipAndObservesTheNextCpuWrite()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x20000, ReadWrite);
        const ulong size = 0x8000;
        var (buffer, offset) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, size, true));
        harness.Worker.Run(() =>
        {
            buffer.Fill(offset, size, 0x12345678);
            harness.Cache.PrepareBda([new GuestSpan(address, size)]);
            Assert.True(harness.Cache.HasGpuDirtyPages(address, size));
        });
        Assert.Equal(Bytes(0x12345678u), harness.ReadBack(buffer, offset, 4));
        Assert.True(harness.Cache.TrySynchronizeCpuRead(address, size));
        harness.Worker.Run(() => harness.Cache.PrepareBda([new GuestSpan(address, size)]));

        var expected = Pattern((int)size, 7);
        await Task.Run(() =>
        {
            Assert.True(harness.Store.MarkCpuWrite(address, size));
            harness.Write(address, expected);
        });
        harness.Worker.Run(() => harness.Cache.PrepareBda([new GuestSpan(address, size)]));
        Assert.False(harness.Cache.HasCpuDirtyPages(address, size));
        Assert.Equal(expected, harness.ReadBack(buffer, offset, size));
        harness.Shutdown();
    }

    [Fact]
    public void LargeSweepsShareGuestReadsWithCopyWorkers()
    {
        if (!GatePrerequisites.Ready(_vulkan) || Environment.ProcessorCount == 1) return;
        var memory = new ParallelGuestCopyTests.PatternMemory { DelayMilliseconds = 1 };
        using var harness = new CacheHarness(_vulkan, guest: memory);
        const ulong size = GuestBufferCache.ParallelSweepCopyBytes;
        var address = harness.MapBacked(size, ReadWrite);
        harness.Worker.Run(() => harness.Cache.FindBuffer(address, size));
        memory.ReadsByThread.Clear();
        harness.Worker.Run(() => harness.Cache.PrepareBda([new GuestSpan(address, size)]));
        Assert.True(memory.ReadsByThread.Count > 1);
        harness.Shutdown();
    }

    // The sweeps stage too little for the copy workers, so only closing the pages can have called one.
    [Theory]
    [InlineData(32, true, false)]
    [InlineData(128, false, false)]
    [InlineData(128, true, true)]
    public void AWindowWithManyPagesToCloseSharesThemWithACopyWorker(int pagesInABlock, bool windowed, bool shared)
    {
        if (!GatePrerequisites.Ready(_vulkan) || Environment.ProcessorCount == 1) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(2 * TrackerLayout.BlockBytes, ReadWrite);
        var size = (ulong)pagesInABlock * TrackerLayout.PageBytes;
        ulong[] ranges = [address, address + TrackerLayout.BlockBytes];
        foreach (var range in ranges)
        {
            harness.Write(range, Pattern((int)size, (byte)(range >> 22)));
            harness.Worker.Run(() => harness.Cache.FindBuffer(range, size));
        }

        List<GuestSpan> spans = [new GuestSpan(address, 2 * TrackerLayout.BlockBytes)];
        var mapping = GuestBufferCache.MappingKey(spans);
        harness.Worker.Run(() =>
        {
            if (windowed) harness.Cache.PrepareWindowedBda(spans, mapping, mapping);
            else harness.Cache.PrepareBda(spans, mapping);
        });
        foreach (var range in ranges)
        {
            Assert.False(harness.Cache.HasCpuDirtyPages(range, size));
            var (buffer, offset) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(range, size, false));
            Assert.Equal(Pattern((int)size, (byte)(range >> 22)), harness.ReadBack(buffer, offset, size));
        }

        const System.Reflection.BindingFlags hidden = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var workers = typeof(GuestBufferCache).GetField("_sweepCopy", hidden)!.GetValue(harness.Cache)!;
        // Outside of Windows a sweep has no helpers for this (SweepHelpers).
        Assert.Equal(shared && OperatingSystem.IsWindows(), workers.GetType().GetField("_helpers", hidden)!.GetValue(workers) is not null);
        harness.Shutdown();
    }

    // The guest stores to pages between the ones that several threads close. A program sees every store made in front of its sweep, and none is lost.
    [Fact]
    public async Task StoresBetweenPagesThatSeveralThreadsCloseReachTheBuffers()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        const ulong size = GuestPageTracker.SharedSweep.ManyParts * TrackerLayout.BlockBytes;
        const int page = (int)TrackerLayout.PageBytes, guests = 4, stride = guests + 1;
        var address = harness.MapBacked(size, ReadWrite);
        var (buffer, offset) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, size, false, allowStream: false));
        var stored = new int[size / page];
        var stop = false;
        bool IsOpen(ulong target) => harness.Protection(target) == HostPageProtection.ReadWrite;
        void Store(int index, int value)
        {
            var target = address + (ulong)index * page;
            var faults = 0;
            do
            {
                // A page that never opens fails the test instead of hanging it.
                for (; !IsOpen(target); faults++) Assert.True(harness.WriteFault(target) && faults < 1000);
                harness.Write(target, BitConverter.GetBytes(value));
            }
            while (!IsOpen(target));
            Volatile.Write(ref stored[index], value);
        }

        // Each thread has its own pages, next to those of the others and to one that stays closed.
        var threads = Enumerable.Range(0, guests).Select(guest => Task.Factory.StartNew(() =>
        {
            for (var value = 1; !Volatile.Read(ref stop); value++)
                for (var index = guest; index < stored.Length; index += stride) Store(index, value);
        }, TaskCreationOptions.LongRunning)).ToArray();
        void SweepAndCheck()
        {
            var before = stored.Select((_, index) => Volatile.Read(ref stored[index])).ToArray();
            harness.Worker.Run(() => harness.Cache.PrepareBda([new GuestSpan(address, size)]));
            var held = harness.ReadBack(buffer, offset, size);
            Assert.DoesNotContain(true, before.Select((value, index) => BitConverter.ToInt32(held, index * page) < value));
        }

        try
        {
            for (var sweep = 0; sweep < 30; sweep++) SweepAndCheck();
        }
        finally
        {
            Volatile.Write(ref stop, true);
            await Task.WhenAll(threads);
        }

        SweepAndCheck();
        Assert.True(stored.Max() > 1);
        harness.Shutdown();
    }

    // A device-address sweep stages its buffers together: on the render thread alone for a small sweep,
    // with helper threads once it stages ParallelSweepCopyBytes, and each buffer on its own when the
    // sweep is more than the staging ring takes at once. Each way leaves the bytes in the buffers and the
    // tracker state that synchronizing every buffer on its own leaves.
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void DeviceAddressSweepStagesItsBuffersTogether(bool large, bool overStagingLimit)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        var separately = SweepAndDescribePages(_vulkan, large, overStagingLimit, sweep: false);
        var together = SweepAndDescribePages(_vulkan, large, overStagingLimit, sweep: true);
        Assert.Equal(separately, together);
    }

    private static (bool CpuDirty, bool GpuDirty, HostPageProtection Protection)[] SweepAndDescribePages(HeadlessVulkan vulkan,
        bool large, bool overStagingLimit, bool sweep)
    {
        const int bufferCount = 48;
        const ulong bufferBytes = 0x20000;
        const ulong pageBytes = 0x1000;
        using var harness = new CacheHarness(vulkan);
        if (overStagingLimit)
            harness.Cache.SweepStagingLimit = 1;
        var address = harness.MapBacked(bufferCount * bufferBytes, ReadWrite);
        var buffers = harness.Worker.Run(() => Enumerable.Range(0, bufferCount)
            .Select(index => harness.Cache.ObtainBuffer(address + (ulong)index * bufferBytes, bufferBytes, isWritten: false))
            .ToArray());
        for (var round = 1; round <= 2; round++)
        {
            var staged = 0UL;
            for (var index = 0; index < bufferCount; index++)
            {
                // A third of the buffers get one run (longer than a copy piece in a large sweep), a third
                // two runs, and the rest nothing.
                var start = address + (ulong)index * bufferBytes;
                (ulong Offset, ulong Bytes)[] writes = (index % 3) switch
                {
                    0 => [(0x3000, large ? bufferBytes - 0x3000 : pageBytes)],
                    1 => [(0x1000, pageBytes), (0x9000, 2 * pageBytes)],
                    _ => [],
                };
                foreach (var (offset, bytes) in writes)
                {
                    Assert.True(harness.Store.MarkCpuWrite(start + offset, bytes));
                    harness.Write(start + offset, Pattern((int)bytes, (byte)(round * 64 + index)));
                    staged += bytes;
                }
            }

            Assert.Equal(large, staged >= GuestBufferCache.ParallelSweepCopyBytes);
            harness.Worker.Run(() =>
            {
                if (sweep)
                    harness.Cache.PrepareBda([new GuestSpan(address, bufferCount * bufferBytes)]);
                else
                    harness.Cache.SynchronizeBuffersInRange(address, bufferCount * bufferBytes);
            });
            for (var index = 0; index < bufferCount; index++)
            {
                var (buffer, offset) = buffers[index];
                Assert.Equal(harness.Read(address + (ulong)index * bufferBytes, (int)bufferBytes), harness.ReadBack(buffer, offset, bufferBytes));
            }
        }

        var pages = new (bool, bool, HostPageProtection)[bufferCount * bufferBytes / pageBytes];
        for (var page = 0; page < pages.Length; page++)
        {
            var at = address + (ulong)page * pageBytes;
            pages[page] = (harness.Cache.HasCpuDirtyPages(at, pageBytes), harness.Cache.HasGpuDirtyPages(at, pageBytes), harness.Protection(at));
        }

        harness.Shutdown();
        return pages;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DeviceAddressPreparationKeepsCleanBuffersResident(bool aggressiveCollection)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x20000, ReadWrite);
        harness.Worker.Run(() =>
        {
            harness.Cache.RunGarbageCollector();
            _ = harness.Cache.ObtainBuffer(address, 0x8000, false);
            harness.Cache.SetCollectionThresholds(1, aggressiveCollection ? 1UL : ulong.MaxValue);
            for (var collection = 0; collection < 170; collection++)
            {
                harness.Cache.PrepareBda([new GuestSpan(address, 0x20000)]);
                harness.Cache.RunGarbageCollector();
                Assert.True(harness.Cache.IsRegionRegistered(address, 0x8000));
                harness.Scheduler.Finish();
            }

            for (var collection = 0; collection < 161; collection++)
                harness.Cache.RunGarbageCollector();
            Assert.False(harness.Cache.IsRegionRegistered(address, 0x8000));
        });
        harness.Shutdown();
    }

    [Fact]
    public void GarbageCollector_DownloadsDirtyBuffersAndUntracksCleanOnes()
    {
        if (_vulkan is null) return;
        using var harness = new CacheHarness(_vulkan);
        var clean = harness.MapBacked(0x10000, ReadWrite);
        var dirty = harness.MapBacked(0x10000, ReadWrite);
        harness.Worker.Run(() =>
        {
            _ = harness.Cache.ObtainBuffer(clean, 0x4100, isWritten: false);
            var (buffer, offset) = harness.Cache.ObtainBuffer(dirty, 0x100, isWritten: true);
            buffer.Fill(offset, 0x100, 0x0BADF00D);
        });
        Assert.Equal(2, harness.Cache.BufferCount);

        // Below the trigger nothing happens; above it only clean buffers retire.
        harness.Worker.Run(() => harness.Cache.RunGarbageCollector());
        Assert.Equal(2, harness.Cache.BufferCount);
        harness.Cache.SetCollectionThresholds(1, ulong.MaxValue);
        harness.Worker.Run(() =>
        {
            for (var tick = 0; tick < 161; tick++)
            {
                harness.Cache.RunGarbageCollector();
            }
        });
        Assert.Equal(1, harness.Cache.BufferCount);
        Assert.Equal(HostPageProtection.ReadWrite, harness.Protection(clean));
        Assert.Equal(HostPageProtection.NoAccess, harness.Protection(dirty));

        // The critical threshold downloads dirty buffers, then erases them at once.
        harness.Cache.SetCollectionThresholds(1, 1);
        harness.Worker.Run(() => harness.Cache.RunGarbageCollector());
        Assert.Equal(0, harness.Cache.BufferCount);
        Assert.Equal(HostPageProtection.ReadWrite, harness.Protection(dirty));
        Assert.Equal(0x0BADF00Du, BitConverter.ToUInt32(harness.Read(dirty + 0xFC, 4)));
        Assert.False(harness.Cache.HasGpuDirtyBytes(dirty, 0x10000));
        harness.Shutdown();
    }

    [Fact]
    public void GarbageCollector_KeepsABufferThatOnlySubmissionsPassedBy()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        harness.Worker.Run(() =>
        {
            harness.Cache.RunGarbageCollector();
            var buffer = harness.Cache.ObtainBuffer(address, 0x4100, isWritten: false).Buffer;
            harness.Cache.SetCollectionThresholds(1, ulong.MaxValue);
            for (var submission = 0; submission < 1000; submission++) harness.Cache.RunGarbageCollector(endsFrame: false);
            for (var frame = 0; frame < 160; frame++) harness.Cache.RunGarbageCollector();
            Assert.Same(buffer, harness.Cache.ObtainBuffer(address, 0x4100, isWritten: false).Buffer);

            for (var frame = 0; frame < 161; frame++) harness.Cache.RunGarbageCollector();
            Assert.False(harness.Cache.IsRegionRegistered(address, 0x4100));
        });
        harness.Shutdown();
    }

    [Theory]
    [InlineData(false, 32)]
    [InlineData(true, 64)]
    public void GarbageCollector_StopsAtTheRetirementLimit(bool critical, int expectedRetired)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        const int bufferCount = 65;
        for (var index = 0; index < bufferCount; index++)
        {
            var address = harness.MapBacked(0x10000, ReadWrite);
            harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, 0x4100, isWritten: false));
        }

        harness.Worker.Run(() =>
        {
            for (var index = 0; index < 161; index++) harness.Cache.RunGarbageCollector();
            Assert.Equal(bufferCount, harness.Cache.BufferCount);
            harness.Cache.SetCollectionThresholds(1, critical ? 1UL : ulong.MaxValue);
            harness.Cache.RunGarbageCollector();
        });
        Assert.Equal(bufferCount - expectedRetired, harness.Cache.BufferCount);
        harness.Shutdown();
    }

    [Fact]
    public async Task Shutdown_DownloadsEveryGpuResultAndRestoresTheLedgerProtection()
    {
        if (_vulkan is null) return;
        using var harness = new CacheHarness(_vulkan);
        var writable = harness.MapBacked(0x10000, ReadWrite);
        var readOnly = harness.MapBacked(0x10000, GuestPageProtection.Read);
        var executable = harness.MapBacked(0x10000, GuestPageProtection.Read | GuestPageProtection.Execute);
        var noAccess = harness.MapBacked(0x10000, GuestPageProtection.None);
        harness.Worker.Run(() =>
        {
            var (buffer, offset) = harness.Cache.ObtainBuffer(writable, 0x100, isWritten: true);
            buffer.Fill(offset, 0x100, 0x600DF00D);
            _ = harness.Cache.ObtainBuffer(readOnly, 0x4100, isWritten: false);
            _ = harness.Cache.ObtainBuffer(executable, 0x4100, isWritten: false);
            _ = harness.Cache.ObtainBuffer(noAccess, 0x100, isWritten: true);
        });
        Assert.Equal(HostPageProtection.NoAccess, harness.Protection(writable));
        Assert.Equal(HostPageProtection.ReadOnly, harness.Protection(readOnly));
        Assert.Equal(HostPageProtection.ReadExecute, harness.Protection(executable));
        Assert.Equal(HostPageProtection.NoAccess, harness.Protection(noAccess));

        // A fault that races closure waits for the drain and reports coverage only afterwards.
        harness.Worker.Relay.StopAcceptingWork();
        var racing = Task.Run(() => harness.Store.DownloadToCpu(writable + 8, 8));
        Assert.False(await CompletesWithin(racing, 100));
        harness.Worker.Run(() =>
        {
            harness.Cache.Shutdown();
            harness.Gpu.AttachStores(null, null);
            harness.Scheduler.Shutdown();
            harness.Gpu.AttachGpuQueue(null, null);
        });
        Assert.True(await racing);

        Assert.Equal(0, harness.Cache.BufferCount);
        Assert.Equal(0x600DF00Du, BitConverter.ToUInt32(harness.Read(writable + 0xFC, 4)));
        Assert.Equal(HostPageProtection.ReadWrite, harness.Protection(writable));
        Assert.Equal(HostPageProtection.ReadOnly, harness.Protection(readOnly));
        Assert.Equal(HostPageProtection.ReadExecute, harness.Protection(executable));
        Assert.Equal(HostPageProtection.NoAccess, harness.Protection(noAccess));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(4, 5)]
    public void MetadataFillCopiesOnlyFromTheFirstChunkThatStraddlesViews(int offset, int copies)
    {
        if (_vulkan is null) return;
        FailingBacking backing = null!;
        using var harness = new CacheHarness(_vulkan, memory => backing = new FailingBacking(memory));
        var address = harness.MapBackedNeighbours(0x10000, 2, gap: 0x10000) + (uint)offset;
        harness.Worker.Run(() => harness.Cache.FillDccMetadata(address, 0x20000 - (uint)offset, 0x55555555));
        Assert.Equal(-1, harness.Read(address, 0x20000 - offset).AsSpan().IndexOfAnyExcept((byte)0x55));
        Assert.Equal(copies, backing.Copies);
    }

    [Fact]
    public async Task Shutdown_ThatCannotWriteTheBackingFailsAndReleasesWaitersWithFalse()
    {
        if (_vulkan is null) return;
        FailingBacking backing = null!;
        using var harness = new CacheHarness(_vulkan, memory => backing = new FailingBacking(memory));
        using var fatal = new FatalScope();
        var address = harness.MapBacked(0x10000, ReadWrite);
        harness.Worker.Run(() =>
        {
            var (buffer, offset) = harness.Cache.ObtainBuffer(address, 0x100, isWritten: true);
            buffer.Fill(offset, 0x100, 1);
        });

        backing.FailWrites = true;
        harness.Worker.Relay.StopAcceptingWork();
        var racing = Task.Run(() => harness.Store.DownloadToCpu(address + 8, 8));
        Assert.False(await CompletesWithin(racing, 100));
        Assert.Throws<SchedulerFatalException>(harness.Shutdown);
        Assert.Contains(fatal.Messages, message => message.StartsWith("Could not write the required direct backing", StringComparison.Ordinal));

        Assert.False(await racing);
    }

    [Fact]
    public void WrittenObtain_OnAPrivateSpanIsRefusedBeforeAnyPageChanges()
    {
        if (_vulkan is null) return;
        using var harness = new CacheHarness(_vulkan);
        using var fatal = new FatalScope();
        var address = harness.MapPrivate(0x10000);

        var (buffer, _) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, 0x100, isWritten: false));
        Assert.Equal(1, harness.Cache.BufferCount);
        harness.Worker.Run(() => Assert.Throws<SchedulerFatalException>(() => harness.Cache.ObtainBuffer(address, 0x100, isWritten: true)));

        Assert.Contains(fatal.Messages, message => message.StartsWith("Could not write the required direct backing", StringComparison.Ordinal));
        Assert.False(harness.Cache.HasGpuDirtyPages(address, Page));
        Assert.Equal(HostPageProtection.ReadOnly, harness.Protection(address));
        Assert.NotNull(buffer);
        harness.Shutdown();
    }

    [Fact]
    public void WrittenObtain_AcrossABackingGapIsRefusedEvenWhenBothEndsAreBacked()
    {
        if (_vulkan is null) return;
        using var harness = new CacheHarness(_vulkan);
        using var fatal = new FatalScope();
        var (first, gap, last) = harness.MapBackedSandwich();
        Assert.Equal(first + gap, last - gap);

        harness.Worker.Run(() => Assert.Throws<SchedulerFatalException>(() => harness.Cache.ObtainBuffer(first + gap - 0x10, 0x20 + gap, isWritten: true)));

        Assert.Contains(fatal.Messages, message => message.StartsWith("Could not write the required direct backing", StringComparison.Ordinal));
        Assert.Equal(0, harness.Cache.BufferCount);
        Assert.False(harness.Cache.HasGpuDirtyPages(first, 3 * gap));
        Assert.Equal(HostPageProtection.ReadWrite, harness.Protection(first));
        Assert.Equal(HostPageProtection.ReadWrite, harness.Protection(last));
        harness.Shutdown();
    }

    [Fact]
    public void CpuWriteFault_HopsExactlyOnceAndTheDownloadNeverReentersTheStore()
    {
        if (_vulkan is null) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        harness.Worker.Run(() =>
        {
            var (buffer, offset) = harness.Cache.ObtainBuffer(address, 0x100, isWritten: true);
            buffer.Fill(offset, 0x100, 0x22222222);
        });
        var storeCalls = 0;
        GuestGpuMemoryHook.Attach(harness.Gpu);
        try
        {
            var hops = 0;
            harness.Worker.Post(() => hops++);
            Assert.True(harness.Store.MarkCpuWrite(address + 16, 8));
            harness.Worker.Run(() => storeCalls = hops);
        }
        finally
        {
            GuestGpuMemoryHook.Attach(null);
        }

        Assert.Equal(1, storeCalls);
        Assert.Equal(HostPageProtection.ReadWrite, harness.Protection(address));
        Assert.Equal(0x22222222u, BitConverter.ToUInt32(harness.Read(address + 0x20, 4)));
        harness.Shutdown();
    }

    [Fact]
    public void ManagedWrite_MarksThePageDirtyAndDownloadsGpuResultsFirst()
    {
        if (_vulkan is null) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        GuestGpuMemoryHook.Attach(harness.Gpu);
        try
        {
            var (buffer, _) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, 0x4100, isWritten: false));
            Assert.Equal(HostPageProtection.ReadOnly, harness.Protection(address));

            Assert.True(harness.Memory.TryWrite(address + 0x40, Pattern(0x10, 2)));
            Assert.Equal(HostPageProtection.ReadOnly, harness.Protection(address));
            Assert.True(harness.Cache.HasCpuDirtyPages(address, Page));
            Assert.Equal(Pattern(0x10, 2), harness.Read(address + 0x40, 0x10));
            var (again, _) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, 0x4100, isWritten: false));
            Assert.Same(buffer, again);
            Assert.Equal(Pattern(0x10, 2), harness.ReadBack(buffer, 0x40, 0x10));

            // A managed write to a GPU-dirty page downloads the GPU result first, then lands.
            harness.Worker.Run(() =>
            {
                var (written, offset) = harness.Cache.ObtainBuffer(address, 0x100, isWritten: true);
                written.Fill(offset, 0x100, 0x33333333);
            });
            Assert.Equal(HostPageProtection.NoAccess, harness.Protection(address));
            Assert.True(harness.Memory.TryWrite(address + 0x10, Pattern(4, 9)));
            Assert.Equal(HostPageProtection.ReadWrite, harness.Protection(address));
            Assert.Equal(Pattern(4, 9), harness.Read(address + 0x10, 4));
            Assert.Equal(0x33333333u, BitConverter.ToUInt32(harness.Read(address + 0x14, 4)));
            Assert.False(harness.Cache.HasGpuDirtyBytes(address, 0x10000));
        }
        finally
        {
            GuestGpuMemoryHook.Attach(null);
        }

        harness.Shutdown();
    }

    [Fact]
    public void Unregister_RacingAWrittenObtainDrainsThroughTheWorkerBeforeUntracking()
    {
        if (_vulkan is null) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        harness.Worker.Run(() =>
        {
            var (buffer, offset) = harness.Cache.ObtainBuffer(address, 0x100, isWritten: true);
            buffer.Fill(offset, 0x100, 0x44444444);
        });
        Assert.Equal(HostPageProtection.NoAccess, harness.Protection(address));

        harness.Gpu.Unregister(address, 0x10000);

        Assert.False(harness.Gpu.Covers(address, 0x10000));
        Assert.Equal(0x44444444u, BitConverter.ToUInt32(harness.Read(address + 0xFC, 4)));
        Assert.True(harness.Cache.HasCpuDirtyPages(address, Page));
        Assert.Equal(HostPageProtection.ReadWrite, harness.Protection(address));
        harness.Shutdown();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MappingChangeDrainsRecordedBufferWorkAndPublishesBeforeUnmapping(bool recordInsideChange)
    {
        if (_vulkan is null) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        ulong writeTick = 0;
        var published = false;
        void RecordWrite()
        {
            var (buffer, offset) = harness.Cache.ObtainBuffer(address, 0x100, isWritten: true);
            buffer.Fill(offset, 0x100, 0x55555555);
            writeTick = harness.Scheduler.CurrentTick;
            harness.Scheduler.QueuePriorityCompletionAction(() => published = true);
        }

        if (!recordInsideChange)
            harness.Worker.Run(RecordWrite);
        harness.Gpu.RunMappingChange(() =>
        {
            if (recordInsideChange)
                RecordWrite();
            harness.Gpu.Unregister(address, 0x10000);
            Assert.True(published);
            Assert.True(harness.Scheduler.IsTickComplete(writeTick));
        });

        Assert.False(harness.Gpu.Covers(address, 0x10000));
        Assert.Equal(0x55555555u, BitConverter.ToUInt32(harness.Read(address + 0xFC, 4)));
        Assert.Equal(HostPageProtection.ReadWrite, harness.Protection(address));
        harness.Shutdown();
    }

    // Draw 1 reads version 1, the label completes only after its tick retired, the guest writes
    // version 2 after the label, draw 2 reads version 2; the earlier draw stays live until obtained.
    [Fact]
    public void OrderedActionsConsumeEachVersionInStreamOrder()
    {
        if (_vulkan is null) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        GuestGpuMemoryHook.Attach(harness.Gpu);
        try
        {
            var info = _vulkan.DeviceInfo;
            using var first = new GpuBuffer(info, harness.Scheduler, GpuBufferUsage.Download, 0, GpuBuffer.AllFlags, 0x100);
            using var second = new GpuBuffer(info, harness.Scheduler, GpuBufferUsage.Download, 0, GpuBuffer.AllFlags, 0x100);
            using var labelWritten = new ManualResetEventSlim();
            using var workerBlocked = new ManualResetEventSlim();
            using var releaseWorker = new ManualResetEventSlim();
            var labelTick = 0UL;
            var labelRetired = false;

            void Draw(GpuBuffer target)
            {
                var (buffer, offset) = harness.Cache.ObtainBuffer(address, 0x4100, isWritten: false);
                target.CopyFrom(harness.Scheduler.Current, buffer, offset, 0, 0x100, AccessFlags.MemoryWriteBit, AccessFlags.None, AccessFlags.MemoryReadBit | AccessFlags.MemoryWriteBit, AccessFlags.HostReadBit);
            }

            // The guest writes version 1 after the draw was queued but before the worker obtains it.
            harness.Worker.Post(() =>
            {
                workerBlocked.Set();
                releaseWorker.Wait();
            });
            harness.Worker.Post(() => Draw(first));
            harness.Worker.Post(() =>
            {
                labelTick = harness.Scheduler.CurrentTick;
                harness.Scheduler.Finish();
                labelRetired = harness.Scheduler.IsTickComplete(labelTick);
                labelWritten.Set();
            });
            workerBlocked.Wait();
            Assert.True(harness.Memory.TryWrite(address, Pattern(0x100, 1)));
            releaseWorker.Set();

            labelWritten.Wait();
            Assert.True(labelRetired);
            Assert.True(harness.Memory.TryWrite(address, Pattern(0x100, 2)));
            harness.Worker.Run(() =>
            {
                Draw(second);
                harness.Scheduler.Finish();
            });

            first.Invalidate(0, 0x100);
            second.Invalidate(0, 0x100);
            Assert.Equal(Pattern(0x100, 1), first.Mapped[..0x100].ToArray());
            Assert.Equal(Pattern(0x100, 2), second.Mapped[..0x100].ToArray());
        }
        finally
        {
            GuestGpuMemoryHook.Attach(null);
        }

        harness.Shutdown();
    }

    [Theory]
    [InlineData(1056)]
    [InlineData(2080)]
    public void ProcessFaultBufferPreservesRequestsBeyondOutputCapacity(int pageCount)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan, backingBytes: 64UL * 1024 * 1024);
        var address = harness.MapBacked((ulong)(pageCount + 32) * Page, ReadWrite);
        var firstPage = ((address / Page) + 31) & ~31UL;
        var bitmap = Enumerable.Repeat((byte)255, pageCount / 8).ToArray();
        harness.Worker.Run(() =>
        {
            var staging = harness.Cache.GetUtilityBuffer(GpuBufferUsage.Upload);
            var offset = staging.Copy(bitmap, 4);
            harness.Cache.FaultBuffer.CopyFrom(harness.Scheduler.Current, staging, offset,
                firstPage / 8, (ulong)bitmap.Length, Silk.NET.Vulkan.AccessFlags.HostWriteBit);
        });

        // The list holds 1,023 page addresses per scan. Every overflow bit must survive for the next one.
        for (var pending = pageCount; pending > 0; pending -= 1023)
        {
            harness.Worker.Run(() =>
            {
                harness.Cache.ProcessFaultBuffer();
                harness.Scheduler.Finish();
            });
            var remaining = harness.ReadBack(harness.Cache.FaultBuffer, firstPage / 8, (ulong)bitmap.Length);
            Assert.Equal(Math.Max(0, pending - 1023), remaining.Sum(value => System.Numerics.BitOperations.PopCount((uint)value)));
        }

        for (var page = 0; page < pageCount; page++)
            Assert.True(harness.Cache.IsRegionRegistered((firstPage + (ulong)page) * Page, Page));
        harness.Shutdown();
    }

    [Fact]
    public void ProcessFaultBuffer_CreatesBuffersForTheFlaggedPagesAndClearsTheBitmap()
    {
        if (_vulkan is null) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x40000, ReadWrite);
        var firstPage = address >> GuestBufferCache.CachingPageBits;

        // Flag pages 0, 1 and 3 of the mapping: two coalesced ranges.
        var word = firstPage / 32;
        var bits = (1u << (int)(firstPage % 32)) | (1u << (int)((firstPage + 1) % 32)) | (1u << (int)((firstPage + 3) % 32));
        harness.Worker.Run(() =>
        {
            var staging = harness.Cache.GetUtilityBuffer(GpuBufferUsage.Upload);
            var offset = staging.Copy(BitConverter.GetBytes(bits), 4);
            harness.Cache.FaultBuffer.CopyFrom(harness.Scheduler.Current, staging, offset, word * 4, 4, Silk.NET.Vulkan.AccessFlags.HostWriteBit);
            harness.Cache.ProcessFaultBuffer();
            harness.Scheduler.Finish();
        });

        Assert.Equal(2, harness.Cache.BufferCount);
        Assert.True(harness.Cache.IsRegionRegistered(address, 2 * Page));
        Assert.False(harness.Cache.IsRegionRegistered(address + 2 * Page, Page));
        Assert.True(harness.Cache.IsRegionRegistered(address + 3 * Page, Page));
        Assert.All(harness.ReadBack(harness.Cache.FaultBuffer, word * 4, 4), value => Assert.Equal(0, value));
        harness.Shutdown();
    }

    // A write that landed through the backing marks every page the GPU does not own CPU-dirty, also a page an upload
    // cleaned in a block where another page is GPU-dirty.
    [Fact]
    public void ALandedCpuWriteMarksTheCleanPagesBesideAGpuDirtyPage()
    {
        if (_vulkan is null) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        harness.Write(address, BitConverter.GetBytes(1u));
        harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, 0x5000, isWritten: false));
        Assert.False(harness.Cache.HasCpuDirtyPages(address, 0x1000));
        harness.Worker.Run(() =>
        {
            var (target, targetOffset) = harness.Cache.ObtainBuffer(address + 0x6000, 0x1000, isWritten: true);
            target.Fill(targetOffset, 0x1000, 0xCAFEF00D);
        });
        Assert.True(harness.Cache.HasGpuDirtyPages(address + 0x6000, 0x1000));

        harness.Write(address, BitConverter.GetBytes(2u));
        harness.Store.MarkCpuWriteLanded(address, 0x7000);

        Assert.True(harness.Cache.HasCpuDirtyPages(address, 0x1000));
        Assert.True(harness.Cache.HasGpuDirtyPages(address + 0x6000, 0x1000));
        var (again, againOffset) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, 0x5000, isWritten: false));
        Assert.Equal(2u, BitConverter.ToUInt32(harness.ReadBack(again, againOffset, 4)));
        harness.Shutdown();
    }

    // A shader's stores to a page without a buffer reach guest memory before the page gets one: whole words, single bytes and
    // the later of two stores to one word. A page the GPU wrote since keeps the newer bytes: the store ran before it had a buffer.
    [Fact]
    public void ProcessFaultBuffer_PutsTheStoresToAPageWithoutABufferIntoIt()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        harness.Write(address, Enumerable.Repeat((byte)0x80, 0x10000).ToArray());
        var written = address + 0x8000;
        harness.Worker.Run(() =>
        {
            var (target, targetOffset) = harness.Cache.ObtainBuffer(written, 0x1000, isWritten: true);
            target.Fill(targetOffset, 0x1000, 0xCAFEF00D);
        });
        (ulong Address, uint Value, uint Mask)[] stores =
            [(address, 1, uint.MaxValue), (address + 4, 0x0000AB00, 0x0000FF00), (address, 2, uint.MaxValue), (written, 3, uint.MaxValue)];
        var list = new uint[4 + 4 * stores.Length];
        list[0] = (uint)stores.Length;
        for (var index = 0; index < stores.Length; index++)
        {
            list[4 + 4 * index] = (uint)stores[index].Address;
            list[5 + 4 * index] = (uint)(stores[index].Address >> 32);
            list[6 + 4 * index] = stores[index].Value;
            list[7 + 4 * index] = stores[index].Mask;
        }

        var bytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes(list.AsSpan()).ToArray();
        harness.Worker.Run(() =>
        {
            var staging = harness.Cache.GetUtilityBuffer(GpuBufferUsage.Upload);
            var offset = staging.Copy(bytes, 4);
            harness.Cache.FaultBuffer.CopyFrom(harness.Scheduler.Current, staging, offset, harness.Cache.KeptStoreOffset,
                (ulong)bytes.Length, Silk.NET.Vulkan.AccessFlags.HostWriteBit);
            harness.Cache.NoteDeviceAddressWriter();
            harness.Cache.ProcessFaultBuffer();
            harness.Scheduler.Finish();
            harness.Scheduler.Finish();
        });

        var (buffer, start) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, 0x1000, isWritten: false));
        var page = harness.ReadBack(buffer, start, 12);
        Assert.Equal(2u, BitConverter.ToUInt32(page, 0));
        Assert.Equal(0x8080AB80u, BitConverter.ToUInt32(page, 4));
        Assert.Equal(0x80808080u, BitConverter.ToUInt32(page, 8));
        var (kept, keptStart) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(written, 0x1000, isWritten: false));
        var keptPage = harness.ReadBack(kept, keptStart, 8);
        Assert.Equal(0xCAFEF00Du, BitConverter.ToUInt32(keptPage, 0));
        Assert.Equal(0xCAFEF00Du, BitConverter.ToUInt32(keptPage, 4));

        // A scan that brings no more of them empties the list.
        harness.Worker.Run(() =>
        {
            harness.Cache.NoteDeviceAddressWriter();
            harness.Cache.ProcessFaultBuffer();
            harness.Scheduler.Finish();
            harness.Scheduler.Finish();
        });
        Assert.All(harness.ReadBack(harness.Cache.FaultBuffer, harness.Cache.KeptStoreOffset, 4), value => Assert.Equal(0, value));
        harness.Shutdown();
    }

    // Between the store and its turn a binding gave the page its buffer. One that only read it lacks the store; the bytes one
    // wrote are newer than the store.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ApplyKeptStores_ReachesABufferMadeSinceButNotTheBytesWrittenThroughIt(bool isWritten)
    {
        if (_vulkan is null) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        harness.Write(address, Enumerable.Repeat((byte)0x80, 0x10000).ToArray());
        harness.Worker.Run(() =>
        {
            var (target, targetOffset) = harness.Cache.ObtainBuffer(address, 64, isWritten);
            if (isWritten) target.Fill(targetOffset, 64, 0xCAFEF00D);
            var (version, ranges) = (harness.Cache.GpuModifiedVersion, harness.Cache.GpuRangeChanges.Ordinal);
            harness.Cache.ApplyKeptStores([new KeptStore(address + 60, 1, uint.MaxValue), new KeptStore(address + 64, 2, uint.MaxValue)], harness.Scheduler.CurrentTick);
            // A slice that copied the page before compares its copy again.
            Assert.NotEqual(version, harness.Cache.GpuModifiedVersion);
            Assert.True(harness.Cache.GpuRangeChanges.WrittenSince(address + 64, 4, ranges));
        });

        var (buffer, start) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, 0x1000, isWritten: false));
        var page = harness.ReadBack(buffer, start, 0x1000);
        Assert.Equal(isWritten ? 0xCAFEF00Du : 1u, BitConverter.ToUInt32(page, 60));
        Assert.Equal(2u, BitConverter.ToUInt32(page, 64));
        harness.Shutdown();
    }

    // The readback of a GPU-dirty page brings only the bytes the GPU wrote, so a kept store beside them, also one of a few
    // bits, goes into guest memory as well as into the buffer. The next CPU write to the page then uploads it again.
    [Fact]
    public void ApplyKeptStores_BesideGpuWrittenBytesReachGuestMemoryAndTheBuffer()
    {
        if (_vulkan is null) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        harness.Write(address, Enumerable.Repeat((byte)0x80, 0x10000).ToArray());
        harness.Worker.Run(() =>
        {
            var (target, targetOffset) = harness.Cache.ObtainBuffer(address, 64, isWritten: true);
            target.Fill(targetOffset, 64, 0xCAFEF00D);
            harness.Cache.ApplyKeptStores([new KeptStore(address + 256, 2, uint.MaxValue), new KeptStore(address + 260, 5, 0xF)], harness.Scheduler.CurrentTick);
        });
        Assert.True(harness.Cache.HasGpuDirtyPages(address, 0x1000));

        byte[] expected = [2, 0, 0, 0, 0x85, 0x80, 0x80, 0x80];
        Assert.True(harness.Cache.TrySynchronizeCpuRead(address + 256, 8));
        Assert.Equal(expected, harness.ReadBacking(address + 256, 8));
        Assert.Equal(0xCAFEF00Du, BitConverter.ToUInt32(harness.ReadBacking(address, 4)));
        var (buffer, start) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, 0x1000, isWritten: false));
        Assert.Equal(expected, harness.ReadBack(buffer, start + 256, 8));

        harness.Write(address + 512, [1]);
        harness.Store.MarkCpuWriteLanded(address + 512, 1);
        (buffer, start) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, 0x1000, isWritten: false));
        Assert.Equal(expected, harness.ReadBack(buffer, start + 256, 8));
        harness.Shutdown();
    }

    // The submission that made the stores has completed. The guest may reuse the memory from here on, so the stores must
    // already be in it: put there later, they would replace what the guest writes now.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ProcessFaultBuffer_KeptStoresNeverReplaceAGuestWriteAfterTheirSubmission(bool readbackQueue)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        if (readbackQueue) harness.Cache.AsyncReadback = new VulkanAsyncReadback(_vulkan.DeviceInfo, harness.Scheduler, _vulkan.ReadbackQueue, _vulkan.QueueFamily);
        var address = harness.MapBacked(0x10000, ReadWrite);
        uint[] list = [2, 0, 0, 0, (uint)address, (uint)(address >> 32), 0xEEEEEEEE, uint.MaxValue, (uint)address + 4, (uint)(address >> 32), 0xEEEEEEEE, uint.MaxValue];
        harness.Worker.Run(() =>
        {
            var staging = harness.Cache.GetUtilityBuffer(GpuBufferUsage.Upload);
            var bytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes(list.AsSpan());
            harness.Cache.FaultBuffer.CopyFrom(harness.Scheduler.Current, staging, staging.Copy(bytes, 4), harness.Cache.KeptStoreOffset,
                (ulong)bytes.Length, Silk.NET.Vulkan.AccessFlags.HostWriteBit);
            harness.Cache.NoteDeviceAddressWriter();
            harness.Cache.ProcessFaultBuffer();
            harness.Scheduler.Finish();
        });

        harness.Write(address, BitConverter.GetBytes(7u));
        harness.Worker.Run(() => harness.Scheduler.Finish());
        Assert.Equal(7u, BitConverter.ToUInt32(harness.ReadBacking(address, 4)));
        Assert.Equal(0xEEEEEEEE, BitConverter.ToUInt32(harness.ReadBacking(address + 4, 4)));
        harness.Worker.Run(() =>
        {
            harness.Cache.Shutdown();
            harness.Cache.AsyncReadback?.Dispose();
            harness.Cache.AsyncReadback = null;
        });
        harness.Shutdown();
    }

    private static void PutKept(CacheHarness harness, ulong offset, uint[] words)
    {
        var staging = harness.Cache.GetUtilityBuffer(GpuBufferUsage.Upload);
        var bytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes(words.AsSpan());
        harness.Cache.FaultBuffer.CopyFrom(harness.Scheduler.Current, staging, staging.Copy(bytes, 4), harness.Cache.KeptStoreOffset + offset,
            (ulong)bytes.Length, Silk.NET.Vulkan.AccessFlags.HostWriteBit);
    }

    // The label of a submission lets the guest use its memory again, and the scan of its stores comes with a later one. They are there before the label.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void KeptStoresAreInMemoryBeforeTheLabelOfTheirSubmission(bool readbackQueue)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        if (readbackQueue) harness.Cache.AsyncReadback = new VulkanAsyncReadback(_vulkan.DeviceInfo, harness.Scheduler, _vulkan.ReadbackQueue, _vulkan.QueueFamily);
        harness.Worker.PrepareSubmit = harness.Cache.ScanBehindDeviceAddressWriters;
        var address = harness.MapBacked(0x10000, ReadWrite);
        var seen = 0u;
        harness.Worker.Run(() =>
        {
            PutKept(harness, 0, [1, 0, 0, 0, (uint)address, (uint)(address >> 32), 5, uint.MaxValue]);
            harness.Cache.NoteDeviceAddressWriter();
            harness.Scheduler.QueueMemoryPublication(() =>
            {
                seen = BitConverter.ToUInt32(harness.ReadBacking(address, 4));
                harness.Write(address, BitConverter.GetBytes(7u));
            });
            harness.Scheduler.Finish();
            harness.Scheduler.Finish();
            harness.Scheduler.Finish();
        });
        Assert.Equal((5u, 7u), (seen, BitConverter.ToUInt32(harness.ReadBacking(address, 4))));
        harness.Worker.Run(() =>
        {
            harness.Cache.Shutdown();
            harness.Cache.AsyncReadback?.Dispose();
            harness.Cache.AsyncReadback = null;
        });
        harness.Shutdown();
    }

    // What the queue writes on the host behind a store on its way to a page without a buffer is newer, and what it wrote in front of it is older. A copy
    // that guest memory took over leaves no page of the GPU to tell. A label can land while a later submission has stored to its place already.
    [Theory]
    [InlineData("write", true)]
    [InlineData("fill", true)]
    [InlineData("mirrored copy", true)]
    [InlineData("write in front", false)]
    [InlineData("label of the submission in front", false)]
    public void KeptStoresLeaveWhatTheQueueWroteBehindThem(string how, bool isNewer)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        harness.Cache.AsyncReadback = new VulkanAsyncReadback(_vulkan.DeviceInfo, harness.Scheduler, _vulkan.ReadbackQueue, _vulkan.QueueFamily);
        harness.Worker.PrepareSubmit = harness.Cache.ScanBehindDeviceAddressWriters;
        var address = harness.MapBacked(0x10000, ReadWrite);
        var (source, nines) = (address + 2 * Page, Enumerable.Repeat((byte)9, 16).ToArray());
        harness.Write(source, nines);
        harness.Worker.Run(() =>
        {
            if (how.StartsWith("label"))
            {
                harness.Cache.NoteDeviceAddressWriter();
                harness.Scheduler.QueueMemoryPublication(() => harness.Cache.WriteHostMemory(address, nines));
                harness.Scheduler.Wait(harness.Scheduler.Flush());
            }

            if (how == "write in front") harness.Cache.WriteHostMemory(address, nines);
            uint[] list = [2, 0, 0, 0, (uint)address, (uint)(address >> 32), 5, uint.MaxValue, (uint)address + 32, (uint)(address >> 32), 6, uint.MaxValue];
            PutKept(harness, 0, list);
            harness.Cache.NoteDeviceAddressWriter();
            if (how.StartsWith("label")) harness.Scheduler.RunCompletedOperations();
            harness.Scheduler.Flush();
            switch (how)
            {
                case "write": harness.Cache.WriteHostMemory(address, nines); break;
                case "fill": harness.Cache.FillBuffer(address, 16, 0x09090909, false); break;
                case "mirrored copy":
                    var (buffer, offset) = harness.Cache.ObtainBuffer(address, 16, isWritten: true);
                    buffer.Fill(offset, 16, 0x09090909);
                    harness.Cache.MirrorDeviceCopy(address, source, 16);
                    break;
            }

            harness.Scheduler.Finish();
            harness.Scheduler.Finish();
            harness.Scheduler.Finish();
        });
        byte[] expected = [.. isNewer ? nines[..4] : new byte[] { 5, 0, 0, 0 }, .. nines[4..], .. new byte[16], 6, 0, 0, 0];
        Assert.Equal(expected, harness.ReadBacking(address, 36));
        var (bound, start) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, 2 * Page, isWritten: false));
        Assert.Equal(expected, harness.ReadBack(bound, start, 36));
        harness.Worker.Run(() =>
        {
            harness.Cache.Shutdown();
            harness.Cache.AsyncReadback?.Dispose();
            harness.Cache.AsyncReadback = null;
        });
        harness.Shutdown();
    }

    // Reading a count back takes the whole atom it lies in, and the submissions behind it may still write theirs.
    [Theory]
    [InlineData(1)]
    [InlineData(16)]
    [InlineData(64)]
    [InlineData(256)]
    public void EveryCountOfKeptStoresHasItsOwnNonCoherentAtom(ulong atom)
    {
        var stride = BdaFaultProcessor.KeptCountStride(atom);
        Assert.True(stride >= BdaFaultProcessor.KeptStoreHeaderBytes);
        Assert.Equal((0UL, 0UL), (stride % atom, stride % sizeof(uint)));
    }

    // Without a queue for readbacks as well, the stores that programs add behind the count of a scan come with a later one.
    [Fact]
    public void EveryStoreAddedSinceTheCountLandsWithoutAReadbackQueue()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        harness.Worker.PrepareSubmit = harness.Cache.ScanBehindDeviceAddressWriters;
        var address = harness.MapBacked(0x10000, ReadWrite);
        var dropped = BdaFaultProcessor.KeptStoresDropped;
        harness.Worker.Run(() =>
        {
            PutKept(harness, 0, [1, 0, 0, 0, (uint)address, (uint)(address >> 32), 5, uint.MaxValue]);
            harness.Cache.NoteDeviceAddressWriter();
            harness.Cache.ProcessFaultBuffer();
            harness.Scheduler.Flush();
            PutKept(harness, 0, [9000, 0, 0, 0]);
            PutKept(harness, BdaFaultProcessor.KeptStoreHeaderBytes + 8999 * BdaFaultProcessor.KeptStoreBytes, [(uint)address + 4, (uint)(address >> 32), 6, uint.MaxValue]);
            harness.Cache.NoteDeviceAddressWriter();
            harness.Scheduler.Finish();
            harness.Scheduler.Finish();
        });
        Assert.Equal([5, 0, 0, 0, 6, 0, 0, 0], harness.ReadBacking(address, 8));
        Assert.Equal(dropped, BdaFaultProcessor.KeptStoresDropped);
        harness.Shutdown();
    }

    // Stores that come over several scans each reach guest memory with their own scan, once, and a scan that brings none
    // empties the list. What the shaders put into the emptied list is new again.
    [Fact]
    public void ProcessFaultBuffer_KeptStoresOfEveryScanLandOnceAndAQuietScanEmptiesTheList()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        harness.Cache.AsyncReadback = new VulkanAsyncReadback(_vulkan.DeviceInfo, harness.Scheduler, _vulkan.ReadbackQueue, _vulkan.QueueFamily);
        var address = harness.MapBacked(0x10000, ReadWrite);
        uint Word(uint index) => BitConverter.ToUInt32(harness.ReadBacking(address + index * 4, 4));

        // The shaders' list after `count` stores in all; store n puts n + 1 into word n.
        void Scan(uint count, uint firstWord)
        {
            var list = new List<uint> { count, 0, 0, 0 };
            for (var store = 0u; store < count; store++)
                list.AddRange([(uint)address + (firstWord + store) * 4, (uint)(address >> 32), firstWord + store + 1, uint.MaxValue]);
            var staging = harness.Cache.GetUtilityBuffer(GpuBufferUsage.Upload);
            var bytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes(list.ToArray().AsSpan());
            harness.Cache.FaultBuffer.CopyFrom(harness.Scheduler.Current, staging, staging.Copy(bytes, 4), harness.Cache.KeptStoreOffset,
                (ulong)bytes.Length, Silk.NET.Vulkan.AccessFlags.HostWriteBit);
            EndScan();
        }

        void EndScan()
        {
            harness.Cache.NoteDeviceAddressWriter();
            harness.Cache.ProcessFaultBuffer();
        }

        harness.Worker.Run(() =>
        {
            Scan(1, 0);
            harness.Scheduler.Finish();
        });
        Assert.Equal((1u, 0u), (Word(0), Word(1)));
        harness.Write(address, BitConverter.GetBytes(7u));
        harness.Worker.Run(() =>
        {
            Scan(3, 0);
            harness.Scheduler.Finish();
        });
        Assert.Equal((7u, 2u, 3u), (Word(0), Word(1), Word(2)));

        harness.Write(address + 4, BitConverter.GetBytes(7u));
        harness.Worker.Run(() =>
        {
            EndScan();
            harness.Scheduler.Finish();
            harness.Scheduler.Finish();
        });
        Assert.Equal(new byte[4], harness.ReadBack(harness.Cache.FaultBuffer, harness.Cache.KeptStoreOffset, 4));
        harness.Worker.Run(() =>
        {
            Scan(2, 8);
            harness.Scheduler.Finish();
        });
        Assert.Equal((7u, 7u, 3u), (Word(0), Word(1), Word(2)));
        Assert.Equal((9u, 10u), (Word(8), Word(9)));
        harness.Worker.Run(() =>
        {
            harness.Cache.Shutdown();
            harness.Cache.AsyncReadback?.Dispose();
            harness.Cache.AsyncReadback = null;
        });
        harness.Shutdown();
    }

    // Scans overlap in slow frames: the first one finds the list half full while the second, with a store of its own, is
    // still queued. The second store is in memory when its submission completes all the same, so the guest's later write
    // stays, and the list is emptied before the scan after them. Slow frames can also have every readback slot taken.
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void ProcessFaultBuffer_ScansQueuedBehindAFillingListLandWithTheirSubmission(bool reported, bool slotsTaken)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        harness.Cache.AsyncReadback = new VulkanAsyncReadback(_vulkan.DeviceInfo, harness.Scheduler, _vulkan.ReadbackQueue, _vulkan.QueueFamily);
        var address = harness.MapBacked(0x10000, ReadWrite);
        const uint half = BdaFaultProcessor.MaxKeptStores / 2;
        uint Word(uint index) => BitConverter.ToUInt32(harness.ReadBacking(address + index * 4, 4));

        void Put(ulong offset, uint[] words)
        {
            var staging = harness.Cache.GetUtilityBuffer(GpuBufferUsage.Upload);
            var bytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes(words.AsSpan());
            harness.Cache.FaultBuffer.CopyFrom(harness.Scheduler.Current, staging, staging.Copy(bytes, 4), harness.Cache.KeptStoreOffset + offset,
                (ulong)bytes.Length, Silk.NET.Vulkan.AccessFlags.HostWriteBit);
        }

        // Store `index` of the list puts value into the word; the count follows it.
        void Store(uint index, uint word, uint value)
        {
            Put(BdaFaultProcessor.KeptStoreHeaderBytes + index * BdaFaultProcessor.KeptStoreBytes,
                [(uint)address + word * 4, (uint)(address >> 32), value, uint.MaxValue]);
            Put(0, [index + 1, 0, 0, 0]);
        }

        void Scan()
        {
            harness.Cache.NoteDeviceAddressWriter();
            harness.Cache.ProcessFaultBuffer();
            harness.Scheduler.Flush();
        }

        harness.Worker.Run(() =>
        {
            if (reported)
            {
                // The second scan also names the page, which its store must not lose to.
                var (buffer, offset) = harness.Cache.ObtainBuffer(address, 2 * Page, isWritten: false);
                buffer.Fill(offset + 64, 4, 0xCAFEF00D);
            }

            while (slotsTaken && harness.Cache.AsyncReadback!.TryBegin([new ReadbackPiece(harness.Cache.FaultBuffer, 0, 4)],
                       harness.Scheduler.Timeline.LastSubmittedTick, out _)) { }
            Store(half - 1, 0, 1);
            Scan();
            Store(half, 1, 2);
            if (reported)
            {
                var page = address >> GuestBufferCache.CachingPageBits;
                harness.Cache.FaultBuffer.Fill(GuestBufferCache.CachingPageCount / 8 + page / 32 * 4, 4, 1u << (int)(page % 32));
            }

            Scan();
            harness.Scheduler.Finish();
        });
        Assert.Equal((1u, 2u), (Word(0), Word(1)));
        harness.Write(address + 4, BitConverter.GetBytes(7u));
        harness.Worker.Run(() => harness.Scheduler.Finish());
        Assert.Equal((1u, 7u), (Word(0), Word(1)));
        Assert.Equal(new byte[4], harness.ReadBack(harness.Cache.FaultBuffer, harness.Cache.KeptStoreOffset, 4));
        harness.Worker.Run(() =>
        {
            harness.Cache.Shutdown();
            harness.Cache.AsyncReadback?.Dispose();
            harness.Cache.AsyncReadback = null;
        });
        harness.Shutdown();
    }

    // Scans that follow each other without a gap: a filling list is emptied all the same, with the stores no scan has seen.
    [Fact]
    public void ProcessFaultBuffer_AFillingListIsEmptiedAlsoWhenScansNeverPause()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        harness.Cache.AsyncReadback = new VulkanAsyncReadback(_vulkan.DeviceInfo, harness.Scheduler, _vulkan.ReadbackQueue, _vulkan.QueueFamily);
        var address = harness.MapBacked(0x10000, ReadWrite);
        const uint half = BdaFaultProcessor.MaxKeptStores / 2;
        harness.Worker.Run(() =>
        {
            void Put(ulong offset, uint[] words)
            {
                var staging = harness.Cache.GetUtilityBuffer(GpuBufferUsage.Upload);
                var bytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes(words.AsSpan());
                harness.Cache.FaultBuffer.CopyFrom(harness.Scheduler.Current, staging, staging.Copy(bytes, 4), harness.Cache.KeptStoreOffset + offset,
                    (ulong)bytes.Length, Silk.NET.Vulkan.AccessFlags.HostWriteBit);
            }

            void Scan()
            {
                harness.Cache.NoteDeviceAddressWriter();
                harness.Cache.ProcessFaultBuffer();
            }

            Put(0, [half, 0, 0, 0]);
            Scan();
            var first = harness.Scheduler.CurrentTick;
            harness.Scheduler.Flush();
            Scan();
            harness.Scheduler.Flush();
            harness.Scheduler.Wait(first);
            harness.Scheduler.RunCompletedOperations();

            Put(BdaFaultProcessor.KeptStoreHeaderBytes + half * BdaFaultProcessor.KeptStoreBytes, [(uint)address, (uint)(address >> 32), 5, uint.MaxValue]);
            Put(0, [half + 1, 0, 0, 0]);
            Scan();
            harness.Scheduler.Finish();
        });
        Assert.Equal(5u, BitConverter.ToUInt32(harness.ReadBacking(address, 4)));
        Assert.Equal(new byte[4], harness.ReadBack(harness.Cache.FaultBuffer, harness.Cache.KeptStoreOffset, 4));
        harness.Worker.Run(() =>
        {
            harness.Cache.Shutdown();
            harness.Cache.AsyncReadback?.Dispose();
            harness.Cache.AsyncReadback = null;
        });
        harness.Shutdown();
    }

    // A store kept while the page had no buffer, and a later one of another word through the buffer the page got since. The
    // write scan names the page, not the bytes, and an upload of the whole page would take the later store along: neither
    // store may be lost, whether the scan has the later one yet or not.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ProcessFaultBuffer_KeptStoresAndLaterStoresToTheirPageBothStay(bool reported)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        harness.Cache.AsyncReadback = new VulkanAsyncReadback(_vulkan.DeviceInfo, harness.Scheduler, _vulkan.ReadbackQueue, _vulkan.QueueFamily);
        var address = harness.MapBacked(0x10000, ReadWrite);
        uint[] list = [1, 0, 0, 0, (uint)address + 256, (uint)(address >> 32), 2, uint.MaxValue];
        harness.Worker.Run(() =>
        {
            var (buffer, offset) = harness.Cache.ObtainBuffer(address, 2 * Page, isWritten: false);
            buffer.Fill(offset, 8, 0xCAFEF00D);
            if (reported)
            {
                var page = address >> GuestBufferCache.CachingPageBits;
                harness.Cache.FaultBuffer.Fill(GuestBufferCache.CachingPageCount / 8 + page / 32 * 4, 4, 1u << (int)(page % 32));
            }

            var staging = harness.Cache.GetUtilityBuffer(GpuBufferUsage.Upload);
            var bytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes(list.AsSpan());
            harness.Cache.FaultBuffer.CopyFrom(harness.Scheduler.Current, staging, staging.Copy(bytes, 4), harness.Cache.KeptStoreOffset,
                (ulong)bytes.Length, Silk.NET.Vulkan.AccessFlags.HostWriteBit);
            harness.Cache.NoteDeviceAddressWriter();
            harness.Cache.ProcessFaultBuffer();
            harness.Scheduler.Finish();
            harness.Scheduler.Finish();
        });
        var (bound, start) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, 2 * Page, isWritten: false));
        Assert.Equal(0xCAFEF00Du, BitConverter.ToUInt32(harness.ReadBack(bound, start, 4)));
        Assert.Equal(2u, BitConverter.ToUInt32(harness.ReadBack(bound, start + 256, 4)));
        Assert.True(harness.Cache.TrySynchronizeCpuRead(address, 0x1000));
        Assert.Equal(2u, BitConverter.ToUInt32(harness.ReadBacking(address + 256, 4)));
        harness.Worker.Run(() =>
        {
            harness.Cache.Shutdown();
            harness.Cache.AsyncReadback?.Dispose();
            harness.Cache.AsyncReadback = null;
        });
        harness.Shutdown();
    }

    // The shaders count on past a full list. What it holds still lands, the rest is reported lost, and it starts over.
    [Fact]
    public void ProcessFaultBuffer_AFullListLandsAndStartsOver()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        harness.Cache.AsyncReadback = new VulkanAsyncReadback(_vulkan.DeviceInfo, harness.Scheduler, _vulkan.ReadbackQueue, _vulkan.QueueFamily);
        var address = harness.MapBacked(0x10000, ReadWrite);
        const uint last = BdaFaultProcessor.MaxKeptStores - 1;
        var dropped = BdaFaultProcessor.KeptStoresDropped;
        harness.Worker.Run(() =>
        {
            void Put(ulong offset, uint[] words)
            {
                var staging = harness.Cache.GetUtilityBuffer(GpuBufferUsage.Upload);
                var bytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes(words.AsSpan());
                harness.Cache.FaultBuffer.CopyFrom(harness.Scheduler.Current, staging, staging.Copy(bytes, 4), harness.Cache.KeptStoreOffset + offset,
                    (ulong)bytes.Length, Silk.NET.Vulkan.AccessFlags.HostWriteBit);
            }

            Put(0, [last + 6, 0, 0, 0]);
            Put(BdaFaultProcessor.KeptStoreHeaderBytes + last * BdaFaultProcessor.KeptStoreBytes, [(uint)address, (uint)(address >> 32), 5, uint.MaxValue]);
            harness.Cache.NoteDeviceAddressWriter();
            harness.Cache.ProcessFaultBuffer();
            harness.Scheduler.Finish();
            harness.Scheduler.Finish();
        });
        Assert.Equal(5u, BitConverter.ToUInt32(harness.ReadBacking(address, 4)));
        Assert.Equal(5, BdaFaultProcessor.KeptStoresDropped - dropped);
        Assert.Equal(new byte[4], harness.ReadBack(harness.Cache.FaultBuffer, harness.Cache.KeptStoreOffset, 4));
        harness.Worker.Run(() =>
        {
            harness.Cache.Shutdown();
            harness.Cache.AsyncReadback?.Dispose();
            harness.Cache.AsyncReadback = null;
        });
        harness.Shutdown();
    }

    [Fact]
    public void ProcessFaultBuffer_BringsInTheWindowAroundAFaultedPage()
    {
        if (_vulkan is null) return;
        using var harness = new CacheHarness(_vulkan);
        harness.Cache.GpuMemory = harness.Gpu;
        const ulong window = GuestBufferCache.DeviceAddressFaultWindow;
        var address = harness.MapBacked(3 * window, ReadWrite);
        var windowStart = (address + window - 1) & ~(window - 1);
        var page = (windowStart + window / 2) >> GuestBufferCache.CachingPageBits;
        harness.Worker.Run(() =>
        {
            var staging = harness.Cache.GetUtilityBuffer(GpuBufferUsage.Upload);
            var offset = staging.Copy(BitConverter.GetBytes(1u << (int)(page % 32)), 4);
            harness.Cache.FaultBuffer.CopyFrom(harness.Scheduler.Current, staging, offset, page / 32 * 4, 4, Silk.NET.Vulkan.AccessFlags.HostWriteBit);
            harness.Cache.ProcessFaultBuffer();
            harness.Scheduler.Finish();
        });

        Assert.Equal(1, harness.Cache.BufferCount);
        Assert.True(harness.Cache.IsRegionRegistered(windowStart, Page));
        Assert.True(harness.Cache.IsRegionRegistered(windowStart + window - Page, Page));
        Assert.False(harness.Cache.IsRegionRegistered(windowStart + window, Page));
        harness.Shutdown();
    }

    // A scan looks at the GiB that mappings and buffers lie in; the bit of an address no mapping covers waits for the scan of
    // the whole address space, which comes now and then.
    [Fact]
    public void AScanOfTheDeviceAddressBitmapsLooksAtMappedMemoryAndNowAndThenAtTheRest()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var cache = harness.Cache;
        cache.GpuMemory = harness.Gpu;
        var address = harness.MapBacked(0x20000, ReadWrite);
        const ulong strayWord = (500UL << 30 >> GuestBufferCache.CachingPageBits) / 32 * 4;
        var writes = GuestBufferCache.CachingPageCount / 8;
        var page = address >> GuestBufferCache.CachingPageBits;
        var word = writes + page / 32 * 4;
        harness.Worker.Run(() =>
        {
            _ = cache.ObtainBuffer(address, 0x8000, false);
            cache.ProcessFaultBuffer(); // The first scan covers everything.
            harness.Scheduler.Finish();
            cache.FaultBuffer.Fill(writes + strayWord, 4, 1);
            cache.FaultBuffer.Fill(word, 4, 1u << (int)(page % 32));
            cache.NoteDeviceAddressWriter();
            cache.ProcessFaultBuffer();
            harness.Scheduler.Finish();
            Assert.True(cache.HasGpuDirtyPages(address, 4));
        });
        Assert.Equal(new byte[4], harness.ReadBack(cache.FaultBuffer, word, 4));
        Assert.Equal(Bytes(1u), harness.ReadBack(cache.FaultBuffer, writes + strayWord, 4));
        harness.Worker.Run(() =>
        {
            for (var scan = 0; scan < BdaFaultProcessor.WholeScanInterval; scan++)
            {
                cache.NoteDeviceAddressWriter();
                cache.ProcessFaultBuffer();
                harness.Scheduler.Finish();
            }
        });
        Assert.Equal(new byte[4], harness.ReadBack(cache.FaultBuffer, writes + strayWord, 4));
        harness.Shutdown();
    }

    // A device-address store reaches the owner without a binding marking the page; the write scan reports it. A reported
    // page is downloaded before a collection drops its owner; an unreported one would lose the GPU's bytes.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void GarbageCollector_DownloadsReportedDeviceAddressWrites(bool reported)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var cache = harness.Cache;
        var address = harness.MapBacked(0x20000, ReadWrite);
        harness.Write(address + 0x4000, new byte[16]);
        harness.Worker.Run(() =>
        {
            // Two caching pages: an owner, not a stream copy.
            var (buffer, offset) = cache.ObtainBuffer(address, 0x8000, false);
            buffer.Fill(offset + 0x4000, 16, 0xA5A5A5A5);
            harness.Scheduler.Finish();
            Assert.False(cache.HasGpuDirtyPages(address + 0x4000, 16));
            if (reported) cache.NoteDeviceAddressWrites(address + 0x4000, Page);
            Assert.Equal(reported, cache.HasGpuDirtyPages(address + 0x4000, 16));
            cache.SetCollectionThresholds(1, 1);
            for (var collection = 0; collection < 170; collection++)
                cache.RunGarbageCollector();
            harness.Scheduler.Finish();
            Assert.False(cache.IsRegionRegistered(address + 0x4000, 16));
        });
        Assert.Equal(reported ? (byte)0xA5 : (byte)0, harness.Read(address + 0x4000, 16)[0]);
        harness.Shutdown();
    }

    [Fact]
    public void CollectionReadsAnInFlightWriteBitmapBeforeDroppingAnOldOwner()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var cache = harness.Cache;
        var address = harness.MapBacked(0x20000, ReadWrite);
        harness.Worker.Run(() =>
        {
            var (buffer, offset) = cache.ObtainBuffer(address, 0x8000, false);
            // Age the owner below the collection threshold, without evicting it.
            for (var tick = 0; tick < 161; tick++) cache.RunGarbageCollector();
            cache.NoteDeviceAddressWriter();
            buffer.Fill(offset, 4, 0xABABABAB);
            var page = address >> GuestBufferCache.CachingPageBits;
            var word = GuestBufferCache.CachingPageCount / 8 + page / 32 * 4;
            cache.FaultBuffer.Fill(word, 4, 1u << (int)(page % 32));
            cache.ProcessFaultBuffer();
            cache.SetCollectionThresholds(1, 1);
            cache.RunGarbageCollector();
            harness.Scheduler.Finish();
            for (var tick = 0; tick < 161; tick++) cache.RunGarbageCollector();
            harness.Scheduler.Finish();
            Assert.False(cache.IsRegionRegistered(address, 4));
        });
        Assert.Equal((byte)0xAB, harness.Read(address, 4)[0]);
        harness.Shutdown();
    }

    [Fact]
    public void AnotherScanDrainsOverflowEvenAfterTheLastWriter()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var cache = harness.Cache;
        const ulong bytes = 2048; // 16,384 distinct pages, one more than the list can hold.
        var bitmapOffset = GuestBufferCache.CachingPageCount / 8 + 4;
        var bitmap = harness.Worker.Run(() =>
        {
            var buffer = cache.FaultBuffer;
            cache.NoteDeviceAddressWriter();
            buffer.Fill(bitmapOffset, bytes, uint.MaxValue);
            cache.ProcessFaultBuffer();
            harness.Scheduler.Finish();
            return buffer;
        });
        var remainder = harness.ReadBack(bitmap, bitmapOffset, bytes);
        Assert.Equal(1, remainder.Sum(value => System.Numerics.BitOperations.PopCount((uint)value)));
        harness.Worker.Run(() =>
        {
            cache.ProcessPendingFaultBuffer();
            harness.Scheduler.Finish();
        });
        Assert.All(harness.ReadBack(bitmap, bitmapOffset, bytes), value => Assert.Equal((byte)0, value));
        harness.Shutdown();
    }

    // A page the CPU wrote since its upload stays the CPU's when the write scan reports it.
    [Fact]
    public void ReportedDeviceAddressWritesLeaveCpuDirtyPagesToTheCpu()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var cache = harness.Cache;
        var address = harness.MapBacked(0x20000, ReadWrite);
        harness.Worker.Run(() =>
        {
            _ = cache.ObtainBuffer(address, 0x8000, false);
            harness.Scheduler.Finish();
        });
        harness.Write(address + 0x1000, [1, 2, 3, 4]);
        Assert.True(harness.Store.MarkCpuWrite(address + 0x1000, 4));
        harness.Worker.Run(() =>
        {
            Assert.True(cache.HasCpuDirtyPages(address + 0x1000, 4));
            cache.NoteDeviceAddressWrites(address, 0x8000);
            Assert.False(cache.HasGpuDirtyPages(address + 0x1000, 4));
            Assert.True(cache.HasGpuDirtyPages(address + 0x3000, 4));
        });
        harness.Shutdown();
    }

    // A reported page has a store-diff shadow from its last upload. Its clean owner is collected; a new owner over the
    // page starts from nothing, so its first upload must send the whole page, not only what changed since the shadow.
    [Fact]
    public void ANewOwnerOfAReportedPageTakesTheWholePage()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var cache = harness.Cache;
        var address = harness.MapBacked(0x20000, ReadWrite);
        harness.Worker.Run(() =>
        {
            _ = cache.ObtainBuffer(address, 0x8000, false);
            harness.Scheduler.Finish();
        });
        harness.Write(address + 0x1000, Enumerable.Repeat((byte)0x11, 0x1000).ToArray());
        Assert.True(harness.Store.MarkCpuWrite(address + 0x1000, 0x1000));
        harness.Worker.Run(() =>
        {
            cache.NoteDeviceAddressWrites(address, 0x8000);
            var (buffer, offset) = cache.ObtainBuffer(address, 0x8000, false);
            // An unreported store: the collection may drop it, the new owner must not show it.
            buffer.Fill(offset + 0x1000, 0x1000, 0x99999999);
            harness.Scheduler.Finish();
            cache.SetCollectionThresholds(1, 1);
            for (var collection = 0; collection < 170; collection++)
                cache.RunGarbageCollector();
            harness.Scheduler.Finish();
            Assert.False(cache.IsRegionRegistered(address + 0x1000, 16));
        });
        var (owner, ownerOffset) = harness.Worker.Run(() => cache.ObtainBuffer(address, 0x8000, false));
        Assert.All(harness.ReadBack(owner, ownerOffset + 0x1000, 0x1000), value => Assert.Equal((byte)0x11, value));
        harness.Shutdown();
    }

    [Fact]
    public void FirstFaultBitmapClearRunsOnQueueOwner()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        Exception? BindOnRecordingWorker()
        {
            Exception? failure = null;
            var thread = new Thread(() =>
            {
                SubmissionScheduler.MarkReadOnlyThread(operation => new InvalidOperationException(operation));
                try { _ = harness.Cache.FaultBuffer; }
                catch (Exception exception) { failure = exception; }
            });
            thread.Start();
            thread.Join();
            return failure;
        }

        Assert.IsType<InvalidOperationException>(BindOnRecordingWorker());
        harness.Worker.Run(() => { _ = harness.Cache.FaultBuffer; });
        Assert.Null(BindOnRecordingWorker());
        harness.Shutdown();
    }

    [Fact]
    public void DeviceAddressFaultRange_StaysInsideTheRegisteredSpan()
    {
        if (_vulkan is null) return;
        using var harness = new CacheHarness(_vulkan);
        harness.Cache.GpuMemory = harness.Gpu;
        var address = harness.MapBacked(0x40000, ReadWrite);

        var range = harness.Cache.DeviceAddressFaultRange(address + 0x8000, Page);
        Assert.True(range.Address >= address && range.Address + range.Size <= address + 0x40000);
        Assert.True(range.Size > Page);
        Assert.Equal(new GuestSpan(address + 0x100000, Page), harness.Cache.DeviceAddressFaultRange(address + 0x100000, Page));
        harness.Shutdown();
    }

    [Fact]
    public void EagerCoveragePublishesOnlyTheMappedPagesAcrossAWindowBoundary()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        harness.Cache.GpuMemory = harness.Gpu;
        const ulong window = GuestBufferCache.DeviceAddressFaultWindow;
        var mapped = harness.MapBacked(3 * window, ReadWrite);
        var boundary = ((mapped + window - 1) & ~(window - 1)) + window;
        var start = boundary - Page;
        var first = Pattern(64, 1);
        var second = Pattern(64, 2);
        harness.Write(start, first);
        harness.Write(start + Page, second);

        harness.Worker.Run(() =>
        {
            harness.Cache.CoverDeviceAddressWindows(start, 2 * Page);
            harness.Cache.PrepareBda([new GuestSpan(start, 2 * Page)]);
        });

        var entries = harness.ReadBack(harness.Cache.BdaPageTableBuffer,
            ((start - Page) >> GuestBufferCache.CachingPageBits) * sizeof(ulong), 4 * sizeof(ulong));
        for (var index = 0; index < 2; index++)
        {
            var page = start + (ulong)index * Page;
            var owner = Assert.IsType<GpuBuffer>(harness.Cache.MarkContents(page, Page).Buffer);
            var offset = owner.Offset(page);
            Assert.Equal(owner.DeviceAddress + offset, BitConverter.ToUInt64(entries, (index + 1) * sizeof(ulong)));
            Assert.Equal(index == 0 ? first : second, harness.ReadBack(owner, offset, 64));
        }

        Assert.Equal(2 * Page, harness.Cache.TotalUsedMemory);
        Assert.Equal(0UL, BitConverter.ToUInt64(entries, 0));
        Assert.Equal(0UL, BitConverter.ToUInt64(entries, 3 * sizeof(ulong)));
        harness.Shutdown();
    }

    [Fact]
    public void PendingCoverageSkipsAnUnmappedHoleAndPublishesItsReplacement()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        harness.Cache.GpuMemory = harness.Gpu;
        const ulong window = GuestBufferCache.DeviceAddressFaultWindow;
        var mapped = harness.MapBacked(4 * window, ReadWrite);
        var address = (mapped + window - 1) & ~(window - 1);
        var start = address + window - Page;
        var end = address + 2 * window + Page;
        var hole = address + window + window / 2;
        var size = harness.Granularity;

        // The pending request spans two partial windows and a whole one. Its middle backing is gone when it runs.
        harness.Gpu.Unregister(hole, size);
        Assert.True(harness.Memory.TryUnmapBacked(hole, size));
        harness.Worker.Run(() => harness.Cache.CoverDeviceAddressWindows(start, end - start));

        var first = start - Page;
        byte[] ReadTable() => harness.ReadBack(harness.Cache.BdaPageTableBuffer,
            (first >> GuestBufferCache.CachingPageBits) * sizeof(ulong), ((end - first) / Page + 1) * sizeof(ulong));
        void CheckTable(bool remapped)
        {
            var table = ReadTable();
            for (var page = first; page <= end; page += Page)
            {
                var pte = BitConverter.ToUInt64(table, (int)((page - first) / Page * sizeof(ulong)));
                if (page < start || page == end || (!remapped && page >= hole && page < hole + size))
                {
                    Assert.Equal(0UL, pte);
                    continue;
                }

                var owner = Assert.IsType<GpuBuffer>(harness.Cache.MarkContents(page, Page).Buffer);
                Assert.Equal(owner.DeviceAddress + owner.Offset(page), pte);
            }
        }

        CheckTable(remapped: false);
        Assert.True(harness.Memory.TryMapBacked(hole, size, 4 * window, ReadWrite, out _));
        harness.Gpu.Register(hole, size, ReadWrite);
        var expected = Pattern(64, 7);
        harness.Write(hole + size - Page, expected);
        harness.Worker.Run(() =>
        {
            harness.Cache.CoverDeviceAddressWindows(hole, size);
            harness.Cache.PrepareBda([new GuestSpan(start, end - start)]);
        });

        CheckTable(remapped: true);
        var replacement = Assert.IsType<GpuBuffer>(harness.Cache.MarkContents(hole + size - Page, Page).Buffer);
        Assert.Equal(expected, harness.ReadBack(replacement, replacement.Offset(hole + size - Page), 64));
        Assert.Equal(end - start, harness.Cache.TotalUsedMemory);
        harness.Shutdown();
    }

    [Fact]
    public void EagerCoverageKeepsReadablePagesAcrossBackingBoundaries()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        harness.Cache.GpuMemory = harness.Gpu;
        var backed = harness.MapBacked(0x40000, ReadWrite);
        var other = harness.MapPrivate(0x40000);
        Assert.Equal(backed + 0x40000, other);
        Assert.False(harness.Memory.CanRead(backed, 0x80000));
        harness.Worker.Run(() =>
        {
            harness.Cache.CoverDeviceAddressWindows(backed, 0x80000);
            for (ulong offset = 0; offset < 0x80000; offset += GuestBufferCache.CachingPageSize)
                Assert.True(harness.Cache.IsRegionRegistered(backed + offset, GuestBufferCache.CachingPageSize));
        });
        harness.Shutdown();
    }

    // The pages behind an address get their buffers before a program runs that uses them, with what guest memory holds. Only those without one
    // do, no further than a fault would go, and not past the mapped span.
    [Fact]
    public void HoldingAnAddressFillsOnlyTheGapsBehindIt()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var cache = harness.Cache;
        cache.GpuMemory = harness.Gpu;
        const ulong window = GuestBufferCache.DeviceAddressFaultWindow;
        var mapped = harness.MapBacked(2 * window, ReadWrite);
        var end = mapped + 2 * window;
        var start = mapped + 5 * Page + 0x348;
        var bytes = Pattern(64, 3);
        harness.Write(mapped + 7 * Page, bytes);
        GpuBuffer? Owner(ulong address) => cache.MarkContents(address, 1).Buffer;
        harness.Worker.Run(() =>
        {
            _ = cache.ObtainBuffer(mapped + 4 * Page, 2 * Page, isWritten: false, allowStream: false);
            _ = cache.ObtainBuffer(mapped + 8 * Page, Page, isWritten: false, allowStream: false);
            var (first, second) = (Owner(start), Owner(mapped + 8 * Page));
            Assert.False(cache.HoldsDeviceAddressWindow(start, cache.RefreshSnapshot()));

            cache.HoldDeviceAddressWindow(start);
            cache.PrepareBda([new GuestSpan(mapped, 2 * window)]);
            Assert.True(cache.HoldsDeviceAddressWindow(start, cache.RefreshSnapshot()));
            Assert.Same(first, Owner(start));
            Assert.Same(second, Owner(mapped + 8 * Page));
            Assert.Null(Owner(mapped + 3 * Page));
            for (var page = mapped + 4 * Page; page < start + window; page += Page) Assert.NotNull(Owner(page));
            Assert.Null(Owner(start + window + Page));

            // Nothing is left to do for the same address, and nothing at all without memory.
            var buffers = cache.BufferCount;
            foreach (var address in (ulong[])[start, 0, end, end + window, ulong.MaxValue])
            {
                cache.HoldDeviceAddressWindow(address);
                Assert.True(cache.HoldsDeviceAddressWindow(address, cache.RefreshSnapshot()));
            }

            Assert.Equal(buffers, cache.BufferCount);
            cache.HoldDeviceAddressWindow(end - Page);
            Assert.NotNull(Owner(end - 1));
            Assert.Equal(buffers + 1, cache.BufferCount);
        });
        var filled = Owner(mapped + 7 * Page)!;
        Assert.Equal(bytes, harness.ReadBack(filled, filled.Offset(mapped + 7 * Page), 64));
        Assert.Equal(filled.DeviceAddress + filled.Offset(mapped + 7 * Page), BitConverter.ToUInt64(harness.ReadBack(cache.BdaPageTableBuffer,
            ((mapped + 7 * Page) >> GuestBufferCache.CachingPageBits) * sizeof(ulong), sizeof(ulong))));
        harness.Shutdown();
    }

    // Backed memory followed by private memory is one registered span, but no single read covers both:
    // the uploader would fail on the window, so the fault keeps its page.
    [Fact]
    public void DeviceAddressFaultRange_KeepsThePageWhenTheGuestCannotReadTheWindow()
    {
        if (_vulkan is null) return;
        using var harness = new CacheHarness(_vulkan);
        harness.Cache.GpuMemory = harness.Gpu;
        var backed = harness.MapBacked(0x40000, ReadWrite);
        var unbacked = harness.MapPrivate(0x40000);
        Assert.Equal(backed + 0x40000, unbacked);
        Assert.False(harness.Memory.CanRead(backed, 0x80000));

        Assert.Equal(new GuestSpan(backed + 0x8000, Page), harness.Cache.DeviceAddressFaultRange(backed + 0x8000, Page));
        harness.Shutdown();
    }

    // Faults of one scan in the adjacent windows of two mappings: each window reads in one piece, but the scan's
    // ranges join them into one that does not, so each window keeps its own buffer and the next upload of the
    // device-address preparation reads them apart.
    [Fact]
    public void ProcessFaultBuffer_KeepsAdjacentWindowsOfTwoMappingsApart()
    {
        if (_vulkan is null) return;
        using var harness = new CacheHarness(_vulkan);
        using var fatal = new FatalScope();
        harness.Cache.GpuMemory = harness.Gpu;
        const ulong window = GuestBufferCache.DeviceAddressFaultWindow;
        var backed = harness.MapBacked(window, ReadWrite);
        var unbacked = harness.MapPrivate(window);
        Assert.Equal(backed + window, unbacked);
        Assert.Equal(0UL, backed % window);
        Assert.Equal(window, unbacked % TrackerLayout.BlockBytes);
        Assert.False(harness.Memory.CanRead(backed, 2 * window));
        Assert.Equal(new GuestSpan(backed, window), harness.Cache.DeviceAddressFaultRange(backed + 8 * Page, Page));
        Assert.Equal(new GuestSpan(unbacked, window), harness.Cache.DeviceAddressFaultRange(unbacked + 8 * Page, Page));

        harness.Worker.Run(() =>
        {
            FlagFault(harness, backed + 8 * Page);
            FlagFault(harness, unbacked + 8 * Page);
            harness.Cache.ProcessFaultBuffer();
            harness.Scheduler.Finish();
        });
        harness.Worker.Run(() =>
        {
            harness.Cache.PrepareBda([new GuestSpan(backed, 2 * window)]);
            harness.Scheduler.Finish();
        });

        Assert.Empty(fatal.Messages);
        Assert.Equal(2, harness.Cache.BufferCount);
        harness.Shutdown();
    }

    private static void FlagFault(CacheHarness harness, ulong address)
    {
        var page = address >> GuestBufferCache.CachingPageBits;
        var staging = harness.Cache.GetUtilityBuffer(GpuBufferUsage.Upload);
        var offset = staging.Copy(BitConverter.GetBytes(1u << (int)(page % 32)), 4);
        harness.Cache.FaultBuffer.CopyFrom(harness.Scheduler.Current, staging, offset, page / 32 * 4, 4,
            Silk.NET.Vulkan.AccessFlags.HostWriteBit);
    }
}

