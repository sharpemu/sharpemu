// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Reflection;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Vulkan;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;

namespace SharpEmu.Libs.Tests.Gpu.Buffers;

// Buffers that a recording thread makes for memory without one. The thread of the test is that thread.
[Collection(SchedulingStateCollection.Name)]
public sealed class GuestBufferAheadTests(HeadlessVulkanFixture fixture) : IClassFixture<HeadlessVulkanFixture>
{
    private readonly HeadlessVulkan? _vulkan = fixture.Vulkan;
    private const ulong Page = GuestBufferCache.CachingPageSize;

    // A mapping too large to get one buffer as a whole.
    private static (CacheHarness Harness, ulong Address) Open(HeadlessVulkan vulkan)
    {
        var harness = new CacheHarness(vulkan);
        var address = harness.MapBacked(128 * Page, ReadWrite);
        harness.Worker.Run(() => _ = harness.Cache.ObtainBuffer(address + 60 * Page, 4, isWritten: false, allowStream: false));
        harness.Worker.Run(() => _ = harness.Cache.RefreshSnapshot());
        return (harness, address);
    }

    private static int Listed(GuestBufferCache cache) =>
        ((System.Collections.ICollection)typeof(GuestBufferCache).GetField("_ahead", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(cache)!).Count;

    [Fact]
    public void EveryThreadFindsTheBufferThatOneHasMade()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        var (harness, address) = Open(_vulkan);
        using var opened = harness;
        var cache = harness.Cache;
        var made = cache.MakeBufferAhead(address + 0x100, 0x200, sequence: 5)!;
        Assert.Equal((address, Page), (made.RangeBegin, made.RangeSize));
        void AllFindIt()
        {
            Assert.Same(made, cache.MakeBufferAhead(address + 0x180, 0x40, sequence: 6));
            Assert.Same(made, cache.FindBufferAhead(address, 4, out var overlaps));
            // Only the render thread merges buffers.
            Assert.Null(cache.MakeBufferAhead(address + Page - 4, 8, sequence: 6));
            Assert.Null(cache.FindBufferAhead(address + Page - 4, 8, out overlaps));
            Assert.True(overlaps);
        }

        AllFindIt();
        Assert.Null(cache.FindBufferAhead(address + Page, 4, out var over));
        Assert.False(over);
        Assert.False(cache.IsRegionRegistered(address, 4));
        // The render thread comes to the range: it takes the same one. Before a view has it, while one is published, and after.
        Assert.Same(made, harness.Worker.Run(() => cache.GetBuffer(cache.FindBuffer(address + 0x40, 0x10))));
        Assert.True(cache.IsRegionRegistered(address, Page));
        AllFindIt();
        Assert.Equal(1, Listed(cache));
        harness.Worker.Run(cache.RefreshSnapshot);
        Assert.Equal(0, Listed(cache));
        AllFindIt();
        Assert.True(harness.Worker.Run(() => cache.OwnBuffersAhead([made])));
        harness.Shutdown();
    }

    // A guest that fills new memory in small steps gets one buffer for several of them.
    [Fact]
    public void ANewBufferCoversASmallMappingOrWhatIsFreeInABlockThatHasOne()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        var (harness, address) = Open(_vulkan);
        using var opened = harness;
        var cache = harness.Cache;
        void Covers(ulong page, ulong pages, ulong first, ulong count)
        {
            var buffer = cache.MakeBufferAhead(address + page * Page + 8, pages * Page - 16, sequence: 1)!;
            Assert.Equal((first, count), ((buffer.RangeBegin - address) / Page, buffer.RangeSize / Page));
            Assert.Same(buffer, cache.MakeBufferAhead(address + first * Page, count * Page, sequence: 1));
        }

        // The first one in a block of four pages is as large as its use.
        Covers(1, 1, 1, 1);
        Covers(3, 1, 2, 2);
        Covers(0, 1, 0, 1);
        // Across a border, and without one in either block.
        Covers(9, 6, 9, 6);
        Covers(6, 2, 6, 2);
        Covers(18, 4, 18, 4);
        Covers(17, 1, 16, 2);
        Covers(22, 1, 22, 2);
        // Next to the one that the view has.
        Covers(62, 1, 61, 3);
        // The render thread goes by the same rule.
        var owner = harness.Worker.Run(() => cache.GetBuffer(cache.FindBuffer(address + 5 * Page, 4)));
        Assert.Equal((address + 4 * Page, 2 * Page), (owner.RangeBegin, owner.RangeSize));

        // Mappings that touch stay apart.
        address = harness.MapBackedNeighbours(64 * Page, 2);
        Covers(5, 1, 0, 64);
        owner = harness.Worker.Run(() => cache.GetBuffer(cache.FindBuffer(address + 73 * Page, 4)));
        Assert.Equal((address + 64 * Page, 64 * Page), (owner.RangeBegin, owner.RangeSize));
        harness.Shutdown();
    }

    // A program that stores through addresses can reach every page of a buffer. A buffer made behind the sweep in front of it needs the bytes of guest memory on
    // all of them, or the next sweep puts those over what the program has stored. The upload for the first page ends with the tracker's block.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ABufferMadeBehindTheSweepInFrontOfAProgramHasAllItsBytes(bool madeAhead)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        var (harness, _) = Open(_vulkan);
        using var opened = harness;
        var cache = harness.Cache;
        var address = harness.MapBacked(16 * Page, ReadWrite, (64ul << 30) + TrackerLayout.BlockBytes - 8 * Page);
        if (madeAhead) Assert.NotNull(cache.MakeBufferAhead(address, 4, sequence: 1));
        harness.Worker.Run(() =>
        {
            cache.ExpectDeviceAddressWriter();
            cache.PrepareBda([new GuestSpan(address, 16 * Page)]);
            _ = cache.ObtainBuffer(address, Page, isWritten: false, allowStream: false);
        });
        Assert.True(cache.IsRegionRegistered(address, Page));
        for (var page = address; page < address + 16 * Page; page += Page)
            Assert.False(cache.IsRegionRegistered(page, Page) && cache.HasCpuDirtyPages(page, Page));
        harness.Shutdown();
    }

    // The render thread has made a buffer since, over a part of the range or over all of it: that one is the owner, and a segment with the other is refused.
    // Recorded again, it finds the owner, which covers what the lost one did.
    [Theory]
    [InlineData(0UL, 2UL)]
    [InlineData(1UL, 2UL)]
    public void ABufferOfTheRenderThreadTakesTheRange(ulong firstPage, ulong pages)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        var (harness, address) = Open(_vulkan);
        using var opened = harness;
        var cache = harness.Cache;
        var made = cache.MakeBufferAhead(address, firstPage == 0 ? Page : 2 * Page, sequence: 5)!;
        var owner = harness.Worker.Run(() => cache.GetBuffer(cache.FindBuffer(address + firstPage * Page, pages * Page)));
        Assert.NotSame(made, owner);
        Assert.Same(owner, cache.MakeBufferAhead(address, made.RangeSize, sequence: 6));
        Assert.Same(owner, cache.MakeBufferAhead(address + firstPage * Page, pages * Page, sequence: 6));
        Assert.False(harness.Worker.Run(() => cache.OwnBuffersAhead([made])));
        // It goes once no segment can name it.
        Assert.NotEqual(0UL, made.Handle.Handle);
        harness.Worker.Run(harness.Scheduler.Finish);
        Assert.Equal(0UL, made.Handle.Handle);
        harness.Shutdown();
    }

    [Fact]
    public void ABufferThatItsItemDidNotTakeGoes()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        var (harness, address) = Open(_vulkan);
        using var opened = harness;
        var cache = harness.Cache;
        var made = cache.MakeBufferAhead(address, 4, sequence: 3)!;
        // A later item uses it as well, whichever thread comes first.
        Assert.Same(made, cache.MakeBufferAhead(address, 4, sequence: 5));
        Assert.Same(made, cache.MakeBufferAhead(address, 4, sequence: 4));
        harness.Worker.Run(() => cache.DropUnusedBuffersAhead(executed: 4));
        Assert.Same(made, cache.FindBufferAhead(address, 4, out bool _));
        harness.Worker.Run(() => cache.DropUnusedBuffersAhead(executed: 5));
        Assert.Null(cache.FindBufferAhead(address, 4, out bool _));
        Assert.False(harness.Worker.Run(() => cache.OwnBuffersAhead([made])));
        // One that has its range by then stays.
        made = cache.MakeBufferAhead(address, 4, sequence: 6)!;
        Assert.True(harness.Worker.Run(() => cache.OwnBuffersAhead([made])));
        harness.Worker.Run(() => cache.DropUnusedBuffersAhead(executed: 7));
        Assert.Same(made, cache.FindBufferAhead(address, 4, out bool _));
        harness.Shutdown();
    }

    // A program of the segment stores through addresses. What it leaves in a buffer that only the list has is not in guest memory, so a copy from there
    // is not repeated by the processor.
    [Fact]
    public void ACopyFromABufferMadeAheadIsNotMirrored()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        var (harness, address) = Open(_vulkan);
        using var opened = harness;
        var cache = harness.Cache;
        var view = cache.Snapshot;
        var (source, destination) = (address, address + 8 * Page);
        Assert.True(cache.MirrorsDeviceCopy(destination, source, 64, view, recordedWriter: true));
        Assert.NotNull(cache.MakeBufferAhead(source, 64, sequence: 1));
        Assert.False(cache.MirrorsDeviceCopy(destination, source, 64, view, recordedWriter: true));
        Assert.True(cache.MirrorsDeviceCopy(destination, source, 64, view, recordedWriter: false));
        harness.Shutdown();
    }

    // Memory that another buffer used holds its bytes until the render thread clears it, which a recording thread cannot.
    [Fact]
    public void ReusedMemoryIsClearedWhenTheBufferGetsItsRange()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        var (harness, address) = Open(_vulkan);
        using var opened = harness;
        var cache = harness.Cache;
        var first = cache.MakeBufferAhead(address, 4, sequence: 1)!;
        harness.Worker.Run(() =>
        {
            Assert.True(cache.OwnBuffersAhead([first]));
            first.Fill(0, Page, 0x55555555);
            harness.Scheduler.Finish();
            cache.SetCollectionThresholds(1, 1);
            for (var tick = 0; tick < 1000 && cache.IsRegionRegistered(address, 4); tick++) cache.RunGarbageCollector();
            Assert.False(cache.IsRegionRegistered(address, 4));
            // No view had it yet.
            Assert.Null(cache.FindBufferAhead(address, 4, out bool _));
            harness.Scheduler.Finish();
            harness.Scheduler.RunCompletedOperations();
            cache.RefreshSnapshot();
        });
        var second = cache.MakeBufferAhead(address + 8 * Page, 4, sequence: 2)!;
        Assert.True(harness.Worker.Run(() => cache.OwnBuffersAhead([second])));
        Assert.Equal(new byte[Page], harness.ReadBack(second, 0, Page));
        harness.Shutdown();
    }

    [Fact]
    public void AWindowBehindAnAddressIsHeldAroundTheBuffersThatAreThere()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        var (harness, address) = Open(_vulkan);
        using var opened = harness;
        var cache = harness.Cache;
        cache.GpuMemory = harness.Gpu;
        var made = cache.MakeBufferAhead(address + 4 * Page, Page, sequence: 1)!;
        List<GpuBuffer> buffers = [];
        Assert.True(cache.HoldDeviceAddressWindowAhead(address + Page + 16, sequence: 2, buffers));
        Assert.Contains(made, buffers);
        Assert.False(cache.IsRegionRegistered(address + 2 * Page, 4));
        var view = cache.Snapshot;
        Assert.False(cache.HoldsDeviceAddressWindow(address + Page + 16, view));
        harness.Worker.Run(() =>
        {
            Assert.True(cache.OwnBuffersAhead(buffers));
            view = cache.RefreshSnapshot();
        });
        Assert.True(cache.HoldsDeviceAddressWindow(address + Page + 16, view));
        Assert.False(cache.IsRegionRegistered(address, 4));
        Assert.All(buffers, buffer => Assert.Same(buffer, cache.FindBufferAhead(buffer.RangeBegin, buffer.RangeSize, out bool _)));

        // The render thread holds a window with the buffers that were made for it.
        var other = harness.MapBacked(128 * Page, ReadWrite);
        List<GpuBuffer> ahead = [];
        Assert.True(cache.HoldDeviceAddressWindowAhead(other + 3 * Page, sequence: 3, ahead));
        harness.Worker.Run(() => cache.HoldDeviceAddressWindow(other));
        Assert.True(harness.Worker.Run(() => cache.OwnBuffersAhead(ahead)));
        Assert.True(cache.IsRegionRegistered(other, 4));
        harness.Shutdown();
    }
}
