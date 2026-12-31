// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Vulkan;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;

namespace SharpEmu.Libs.Tests.Gpu.Buffers;

// A device-address program that reaches only its handles' windows sweeps the mapped spans inside them.
[Collection(SchedulingStateCollection.Name)]
public sealed class GuestBufferWindowSweepTests : IClassFixture<HeadlessVulkanFixture>
{
    private readonly HeadlessVulkan? _vulkan;

    public GuestBufferWindowSweepTests(HeadlessVulkanFixture fixture) => _vulkan = fixture.Vulkan;

    [Fact]
    public void TheMappedSpansAreCutToTheMergedWindows()
    {
        var spans = new List<GuestSpan> { new(0x1000, 0x3000), new(0x10000, 0x2000), new(0x20000, 0x1000) };
        var windows = new List<(ulong Start, ulong End)> { (0x11000, 0x18000), (0x2000, 0x3000), (0x2800, 0x11800) };
        var clipped = new List<GuestSpan>();

        GuestBufferCache.ClipSpansToWindows(spans, windows, clipped);

        Assert.Equal([new GuestSpan(0x2000, 0x2000), new GuestSpan(0x10000, 0x2000)], clipped);
        Assert.Equal([(0x2000ul, 0x18000ul)], windows);
    }

    [Fact]
    public void SparseWindowsMatchEveryIntersectionInMappingOrder()
    {
        var spans = Enumerable.Range(0, 257).Select(i => new GuestSpan((ulong)i * 0x2000, 0x1800)).ToList();
        var random = new System.Random(2026);
        for (var run = 0; run < 40; run++)
        {
            var windows = new List<(ulong Start, ulong End)> { (0, 4), (8, 12), (0x1800, 0x2000), (0x300000, 0x301000) };
            for (var i = 0; i < 16; i++)
            {
                var start = (ulong)random.Next(0x210000);
                windows.Add((start, start + (ulong)random.Next(0, 0x6000)));
            }

            var clipped = new List<GuestSpan>();
            GuestBufferCache.ClipSpansToWindows(spans, windows, clipped);
            var expected = from span in spans
                           from window in windows
                           let start = Math.Max(span.Address, window.Start)
                           let end = Math.Min(span.End, window.End)
                           where start < end
                           select new GuestSpan(start, end - start);
            Assert.Equal(expected, clipped);
        }
    }

    [Fact]
    public void NoWindowsLeaveNothingToSweep()
    {
        var clipped = new List<GuestSpan> { new(1, 1) };

        GuestBufferCache.ClipSpansToWindows([new GuestSpan(0x1000, 0x1000)], [], clipped);

        Assert.Empty(clipped);
    }

    // A windowed preparation uploads the dirty pages inside its windows and leaves the others dirty for a later sweep.
    [Fact]
    public void AWindowedPreparationSweepsOnlyItsWindows()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x40000, ReadWrite);
        var (first, firstOffset) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, 0x8000, isWritten: false));
        var (second, secondOffset) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address + 0x20000, 0x8000, isWritten: false));
        var spans = new List<GuestSpan> { new(address, 0x40000) };
        var mapping = GuestBufferCache.MappingKey(spans);
        harness.Worker.Run(() => harness.Cache.PrepareBda(spans, mapping));

        Assert.True(harness.Store.MarkCpuWrite(address + 0x1000, 8));
        harness.Write(address + 0x1000, Pattern(0x20, 1));
        Assert.True(harness.Store.MarkCpuWrite(address + 0x21000, 8));
        harness.Write(address + 0x21000, Pattern(0x20, 2));
        var window = new List<GuestSpan> { new(address, 0x10000) };
        harness.Worker.Run(() => harness.Cache.PrepareWindowedBda(window, GuestBufferCache.MappingKey(window), mapping));

        Assert.Equal(Pattern(0x20, 1), harness.ReadBack(first, firstOffset + 0x1000, 0x20));
        Assert.False(harness.Cache.HasCpuDirtyPages(address + 0x1000, 0x20));
        Assert.True(harness.Cache.HasCpuDirtyPages(address + 0x21000, 0x20));
        Assert.NotEqual(Pattern(0x20, 2), harness.ReadBack(second, secondOffset + 0x1000, 0x20));

        harness.Worker.Run(() => harness.Cache.PrepareBda(spans, mapping));
        Assert.Equal(Pattern(0x20, 2), harness.ReadBack(second, secondOffset + 0x1000, 0x20));
        Assert.False(harness.Cache.HasCpuDirtyPages(address + 0x21000, 0x20));
        harness.Shutdown();
    }

    // The guest maps and unmaps memory many times a frame. A sweep behind that looks only at what was mapped and at what was stored to, and the buffers are
    // not marked as used each time.
    [Fact]
    public void ASweepGoesOnFromTheLastOneWhenTheMappingChanges()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        const ulong block = TrackerLayout.BlockBytes;
        const ulong half = block / 2;
        var address = harness.MapBacked(7 * block, ReadWrite);
        address = (address + block - 1) & ~(block - 1);
        var buffers = Enumerable.Range(0, 12).Select(index => harness.Worker.Run(() => harness.Cache.ObtainBuffer(address + (ulong)index * half, 0x1000, isWritten: false, allowStream: false))).ToArray();
        byte seed = 0;
        void Store(int index)
        {
            Assert.True(harness.Store.MarkCpuWrite(address + (ulong)index * half, 8));
            harness.Write(address + (ulong)index * half, Pattern(0x20, ++seed));
        }

        // The blocks a sweep of the spans looks at.
        long Sweep(params GuestSpan[] spans) => harness.Worker.Run(() =>
        {
            GuestPageTracker.SweepBlocks.Take();
            harness.Cache.PrepareBda(spans);
            return GuestPageTracker.SweepBlocks.Take();
        });
        void Holds(int index, byte expected) => Assert.Equal(Pattern(0x20, expected), harness.ReadBack(buffers[index].Buffer, buffers[index].Offset, 0x20));

        Sweep(new GuestSpan(address, 3 * block), new GuestSpan(address + 4 * block, half));
        var touches = Interlocked.Read(ref GuestBufferCache.BdaTouches);
        Store(2);
        // The first lies in a gap between the spans, the second behind the end of the last one, in a block of it.
        Store(6);
        Store(9);
        Assert.Equal(2, Sweep(new GuestSpan(address, 3 * block), new GuestSpan(address + 4 * block, half - 0x1000)));
        Holds(2, 1);
        // Block 1 is unmapped, the gap filled, the last span longer.
        Store(0);
        Assert.Equal(3, Sweep(new GuestSpan(address, block), new GuestSpan(address + 2 * block, 3 * block)));
        Holds(6, 2);
        Holds(9, 3);
        Holds(0, 4);
        Assert.Equal(0, Sweep(new GuestSpan(address, block), new GuestSpan(address + 2 * block, 3 * block)));
        // Stored to while no span had it.
        Store(3);
        Sweep(new GuestSpan(address, block), new GuestSpan(address + 2 * block, 2 * block));
        Assert.Equal(1, Sweep(new GuestSpan(address, 3 * block)));
        Holds(3, 5);
        Assert.Equal(touches, Interlocked.Read(ref GuestBufferCache.BdaTouches));
        harness.Shutdown();
    }

    // The window's own state: a second windowed preparation with nothing new written sweeps nothing, and a write inside the
    // window is taken by the next one.
    [Fact]
    public void AWindowKeepsItsOwnSweepState()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x40000, ReadWrite);
        var (first, firstOffset) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, 0x8000, isWritten: false));
        var spans = new List<GuestSpan> { new(address, 0x40000) };
        var mapping = GuestBufferCache.MappingKey(spans);
        var window = new List<GuestSpan> { new(address, 0x10000) };
        var windowMapping = GuestBufferCache.MappingKey(window);
        harness.Worker.Run(() => harness.Cache.PrepareWindowedBda(window, windowMapping, mapping));
        var sweeps = Interlocked.Read(ref GuestBufferCache.BdaSweeps);
        harness.Worker.Run(() => harness.Cache.PrepareWindowedBda(window, windowMapping, mapping));
        Assert.Equal(sweeps, Interlocked.Read(ref GuestBufferCache.BdaSweeps));

        Assert.True(harness.Store.MarkCpuWrite(address + 0x2000, 8));
        harness.Write(address + 0x2000, Pattern(0x20, 3));
        harness.Worker.Run(() => harness.Cache.PrepareWindowedBda(window, windowMapping, mapping));
        Assert.Equal(Pattern(0x20, 3), harness.ReadBack(first, firstOffset + 0x2000, 0x20));
        harness.Shutdown();
    }

    [Fact]
    public void ReplacedWindowsMarkTheirBuffersAsUsedOnlyNowAndThen()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        const int count = 24;
        const int frames = 200;
        var address = harness.MapBacked(count * 0x10000, ReadWrite);
        var mapped = new List<GuestSpan> { new(address, count * 0x10000) };
        var mapping = GuestBufferCache.MappingKey(mapped);
        var windows = Enumerable.Range(0, count).Select(index => new List<GuestSpan> { new(address + (ulong)index * 0x10000, 0x8000) }).ToArray();
        harness.Worker.Run(() =>
        {
            harness.Cache.RunGarbageCollector();
            foreach (var window in windows) _ = harness.Cache.ObtainBuffer(window[0].Address, 0x4000, isWritten: false, allowStream: false);
            harness.Cache.SetCollectionThresholds(1, ulong.MaxValue);
        });
        var touches = Interlocked.Read(ref GuestBufferCache.BdaTouches);
        for (var frame = 0; frame < frames; frame++)
        {
            harness.Worker.Run(() =>
            {
                foreach (var window in windows) harness.Cache.PrepareWindowedBda(window, GuestBufferCache.MappingKey(window), mapping);
                harness.Cache.RunGarbageCollector();
            });
        }

        Assert.InRange(Interlocked.Read(ref GuestBufferCache.BdaTouches) - touches, 1, frames / 32);
        Assert.All(windows, window => Assert.True(harness.Cache.IsRegionRegistered(window[0].Address, 0x4000)));
        for (var frame = 0; frame < frames; frame++) harness.Worker.Run(() => harness.Cache.RunGarbageCollector());
        Assert.All(windows, window => Assert.False(harness.Cache.IsRegionRegistered(window[0].Address, 0x4000)));
        harness.Shutdown();
    }

    [Fact]
    public void BatchedRangeSyncObservesACpuWriteAfterACleanProof()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x20000, ReadWrite);
        var (buffer, offset) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, 0x8000, false, allowStream: false));
        void Sync() => harness.Worker.Run(() =>
        {
            harness.Cache.BeginUploadBatch();
            try { harness.Cache.SynchronizeBuffersInRange(address, 0x8000); }
            finally { harness.Cache.EndUploadBatch(); }
        });
        Sync();
        Sync();
        var data = Pattern(16, 41);
        Assert.True(harness.Store.MarkCpuWrite(address, 16));
        harness.Write(address, data);
        Sync();
        Assert.Equal(data, harness.ReadBack(buffer, offset, 16));
        harness.Shutdown();
    }

    private static byte[] Pattern(int size, byte seed) => Enumerable.Range(0, size).Select(index => (byte)(seed * 37 + index)).ToArray();
}
