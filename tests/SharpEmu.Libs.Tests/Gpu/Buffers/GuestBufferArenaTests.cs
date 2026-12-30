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

// A merged range that reaches the large-buffer size moves into one sparse arena per guest mapping; after that, merging
// inside the mapping recreates and copies nothing.
[Collection(SchedulingStateCollection.Name)]
public sealed class GuestBufferArenaTests : IClassFixture<HeadlessVulkanFixture>
{
    private const ulong Mib = 1UL << 20;
    private const ulong Large = 2 * Mib;
    private const ulong Chunk = Mib + Mib / 2;
    private const ulong Region = 12 * Mib;

    private readonly HeadlessVulkan? _vulkan;

    public GuestBufferArenaTests(HeadlessVulkanFixture fixture) => _vulkan = fixture.Vulkan;

    private bool Ready() => GatePrerequisites.Ready(_vulkan) && SparseGuestArena.IsSupported(_vulkan!.DeviceInfo);

    private static byte[] Pattern(ulong size) => Enumerable.Range(0, (int)size).Select(index => (byte)(index * 7 + (index >> 12) + 3)).ToArray();

    private static GpuBuffer Owner(GuestBufferCache cache, ulong address) => cache.GetBuffer(cache.FindBuffer(address, 1));

    [Fact]
    public void AChainThatWouldMergePastTheLargeSizeEndsInTheArena()
    {
        if (!Ready()) return;
        using var harness = new CacheHarness(_vulkan!);
        var cache = harness.Cache;
        cache.LargeBufferSize = Large;
        var address = harness.MapBacked(Region, ReadWrite);
        var pattern = Pattern(Region);
        harness.Write(address, pattern);

        harness.Worker.Run(() =>
        {
            for (var begin = 0UL; begin + Chunk <= Region; begin += Mib)
            {
                cache.ObtainBuffer(address + begin, Chunk, isWritten: true);
                for (var probe = 0UL; probe < begin + Chunk; probe += Mib / 2)
                {
                    var owner = Owner(cache, address + probe);
                    Assert.True(owner.IsArenaBacked || owner.Size < Large, $"standalone buffer of 0x{owner.Size:X} bytes at 0x{owner.CpuAddress:X}");
                    Assert.True(owner.IsInBounds(address + probe, 1));
                }
            }
        });

        Assert.True(SparseGuestArena.BoundBytes > 0);
        foreach (var probe in new[] { 0UL, Mib - 4096, 2 * Mib, 3 * Mib + 8192, 5 * Mib, 7 * Mib + 4096, Region - Chunk })
        {
            var owner = harness.Worker.Run(() => Owner(cache, address + probe));
            Assert.True(owner.IsArenaBacked);
            Assert.Equal(pattern[(int)probe..(int)(probe + 4096)], harness.ReadBack(owner, owner.Offset(address + probe), 4096));
        }

        harness.Shutdown();
    }

    [Fact]
    public void DataWrittenBeforeTheSwitchIsKept()
    {
        if (!Ready()) return;
        using var harness = new CacheHarness(_vulkan!);
        var cache = harness.Cache;
        cache.LargeBufferSize = Large;
        var address = harness.MapBacked(Region, ReadWrite);
        var pattern = Pattern(Region);
        harness.Write(address, pattern);

        var first = harness.Worker.Run(() =>
        {
            var buffer = cache.ObtainBuffer(address, Chunk, isWritten: true).Buffer;
            Assert.False(buffer.IsArenaBacked);
            // Data only the GPU has.
            buffer.Fill(0x10000, 0x8000, 0xABABABAB);
            return buffer;
        });

        var merged = harness.Worker.Run(() => cache.ObtainBuffer(address + Mib, Chunk, isWritten: true).Buffer);
        Assert.True(merged.IsArenaBacked);
        Assert.NotSame(first, merged);
        Assert.Equal(Enumerable.Repeat((byte)0xAB, 0x8000).ToArray(), harness.ReadBack(merged, merged.Offset(address + 0x10000), 0x8000));
        Assert.Equal(pattern[0x18000..0x19000], harness.ReadBack(merged, merged.Offset(address + 0x18000), 0x1000));
        Assert.Equal(pattern[(int)(Mib + Mib / 2 - 4096)..(int)(Mib + Mib / 2)], harness.ReadBack(merged, merged.Offset(address + Mib + Mib / 2 - 4096), 4096));

        // A later merge inside the arena moves nothing and keeps the bytes.
        var later = harness.Worker.Run(() => cache.ObtainBuffer(address + 2 * Mib, Chunk, isWritten: true).Buffer);
        Assert.True(later.IsArenaBacked);
        Assert.Equal(merged.Handle.Handle, later.Handle.Handle);
        Assert.Equal(Enumerable.Repeat((byte)0xAB, 0x8000).ToArray(), harness.ReadBack(later, later.Offset(address + 0x10000), 0x8000));
        harness.Shutdown();
    }

    [Fact]
    public void RangesShareTheArenaHandleAndOffsetsAgree()
    {
        if (!Ready()) return;
        using var harness = new CacheHarness(_vulkan!);
        var cache = harness.Cache;
        cache.LargeBufferSize = Large;
        var address = harness.MapBacked(Region, ReadWrite);
        harness.Write(address, Pattern(Region));

        harness.Worker.Run(() =>
        {
            cache.ObtainBuffer(address, Chunk, isWritten: false, allowStream: false);
            var low = cache.ObtainBuffer(address + Mib, Chunk, isWritten: false, allowStream: false).Buffer;
            Assert.True(low.IsArenaBacked);
            // A small range that overlaps no arena buffer stays standalone; another large range shares the arena.
            Assert.False(cache.ObtainBuffer(address + 8 * Mib, 0x4000, isWritten: false, allowStream: false).Buffer.IsArenaBacked);
            var high = cache.ObtainBuffer(address + 10 * Mib, Large, isWritten: false, allowStream: false).Buffer;
            Assert.True(high.IsArenaBacked);
            Assert.NotSame(low, high);
            Assert.Equal(low.Handle.Handle, high.Handle.Handle);
            Assert.Equal(low.CpuAddress, high.CpuAddress);
            foreach (var probe in new[] { address, address + Mib, address + 10 * Mib + 0x100 })
            {
                Assert.Equal(low.Offset(probe), high.Offset(probe));
                Assert.Equal(low.DeviceAddressOf(probe), high.DeviceAddressOf(probe));
            }

            Assert.True(low.IsInBounds(address + Mib, 1));
            Assert.False(low.IsInBounds(address + 10 * Mib, 1));
            Assert.True(high.IsInBounds(address + 10 * Mib, Large));
            Assert.False(high.IsInBounds(address + 10 * Mib, Large + 1));
            Assert.False(low.IsMapped);
        });
        harness.Shutdown();
    }

    [Fact]
    public void EvictingOneRangeKeepsTheOtherUsable()
    {
        if (!Ready()) return;
        using var harness = new CacheHarness(_vulkan!);
        var cache = harness.Cache;
        cache.LargeBufferSize = Large;
        var address = harness.MapBacked(Region, ReadWrite);
        var pattern = Pattern(Region);
        harness.Write(address, pattern);
        var high = address + 10 * Mib;

        harness.Worker.Run(() =>
        {
            cache.ObtainBuffer(address, Chunk, isWritten: false, allowStream: false);
            Assert.True(cache.ObtainBuffer(address + Mib, Chunk, isWritten: false, allowStream: false).Buffer.IsArenaBacked);
            cache.ObtainBuffer(high, Large, isWritten: false, allowStream: false);
        });

        cache.SetCollectionThresholds(1, ulong.MaxValue);
        harness.Worker.Run(() =>
        {
            for (var tick = 0; tick < 170; tick++)
            {
                // Only the high range stays in use.
                cache.ObtainBuffer(high, Large, isWritten: false, allowStream: false);
                cache.RunGarbageCollector();
                harness.Scheduler.Finish();
            }
        });

        Assert.False(cache.IsRegionRegistered(address, 0x1000));
        Assert.True(cache.IsRegionRegistered(high, 0x4000));
        var owner = harness.Worker.Run(() => Owner(cache, high));
        Assert.True(owner.IsArenaBacked);
        Assert.Equal(pattern[(int)(10 * Mib)..(int)(10 * Mib + 4096)], harness.ReadBack(owner, owner.Offset(high), 4096));
        // The evicted range, requested again as a large range, goes back into the same arena.
        var again = harness.Worker.Run(() => cache.ObtainBuffer(address, Large, isWritten: false, allowStream: false).Buffer);
        Assert.True(again.IsArenaBacked);
        Assert.Equal(owner.Handle.Handle, again.Handle.Handle);
        Assert.Equal(pattern[..4096], harness.ReadBack(again, again.Offset(address), 4096));
        harness.Shutdown();
    }

    // A game that streams large buffers through one mapping after another would otherwise keep the memory of them all.
    [Fact]
    public void AnArenaGivesItsMemoryBackBehindItsLastRange()
    {
        if (!Ready()) return;
        using var harness = new CacheHarness(_vulkan!);
        var cache = harness.Cache;
        cache.ArenaBufferSize = Large;
        var address = harness.MapBacked(Region, ReadWrite);
        var pattern = Pattern(Region);
        harness.Write(address, pattern);
        var bound = SparseGuestArena.BoundBytes;
        cache.SetCollectionThresholds(1, ulong.MaxValue);
        void Collect(int ticks) => harness.Worker.Run(() =>
        {
            for (var tick = 0; tick < ticks; tick++)
            {
                cache.RunGarbageCollector();
                harness.Scheduler.Finish();
            }
        });

        var first = harness.Worker.Run(() => cache.ObtainBuffer(address, Large, isWritten: false, allowStream: false).Buffer);
        Assert.True(first.IsArenaBacked);
        Assert.Equal(bound + (long)Large, SparseGuestArena.BoundBytes);

        // A copy of another queue still reads the range when it retires.
        first.RetainForeignRead();
        Collect(170);
        Assert.False(cache.IsRegionRegistered(address, 0x1000));
        Assert.Equal(bound + (long)Large, SparseGuestArena.BoundBytes);
        first.ReleaseForeignRead();
        Collect(1);
        Assert.Equal(bound, SparseGuestArena.BoundBytes);

        var again = harness.Worker.Run(() => cache.ObtainBuffer(address, Large, isWritten: false, allowStream: false).Buffer);
        Assert.True(again.IsArenaBacked);
        Assert.Equal(pattern[..4096], harness.ReadBack(again, again.Offset(address), 4096));
        harness.Shutdown();
    }

    [Fact]
    public void ARangeAcrossSmallMappingsMovesToOneArenaAndGivesItsMemoryBack()
    {
        if (!Ready()) return;
        using var harness = new CacheHarness(_vulkan!);
        var cache = harness.Cache;
        const ulong piece = 2 * Mib;
        var first = harness.MapBackedNeighbours(piece, 4);
        cache.PiecedRangeSize = piece;
        cache.JoinRegions = (_, _, _) => new GuestSpan(first, 4 * piece);
        var pattern = Pattern(4 * piece);
        harness.Write(first, pattern);
        var bound = SparseGuestArena.BoundBytes;

        harness.Worker.Run(() =>
        {
            // Growth covers a range inside one mapping, so it stays standalone.
            Assert.False(cache.ObtainBuffer(first, piece, isWritten: false, allowStream: false).Buffer.IsArenaBacked);
            var crossing = cache.ObtainBuffer(first + Mib, piece, isWritten: false, allowStream: false).Buffer;
            Assert.True(crossing.IsArenaBacked);
            for (var begin = 2 * Mib; begin + piece <= 4 * piece; begin += Mib)
                Assert.Equal(crossing.Handle.Handle, cache.ObtainBuffer(first + begin, piece, isWritten: false, allowStream: false).Buffer.Handle.Handle);
        });
        foreach (var probe in new[] { 0UL, Mib, 2 * piece - 4096, 4 * piece - 4096 })
        {
            var owner = harness.Worker.Run(() => Owner(cache, first + probe));
            Assert.Equal(pattern[(int)probe..(int)(probe + 4096)], harness.ReadBack(owner, owner.Offset(first + probe), 4096));
        }

        Assert.True(SparseGuestArena.BoundBytes >= bound + 4 * (long)piece);
        cache.SetCollectionThresholds(1, ulong.MaxValue);
        harness.Worker.Run(() =>
        {
            for (var tick = 0; tick < 400 && cache.IsRegionRegistered(first, 0x1000); tick++)
            {
                cache.RunGarbageCollector();
                harness.Scheduler.Finish();
            }

            harness.Scheduler.Finish();
            cache.RunGarbageCollector();
        });
        Assert.False(cache.IsRegionRegistered(first, 0x1000));
        Assert.Equal(bound, SparseGuestArena.BoundBytes);
        var again = harness.Worker.Run(() => cache.ObtainBuffer(first + Mib, piece, isWritten: false, allowStream: false).Buffer);
        Assert.True(again.IsArenaBacked);
        Assert.Equal(pattern[(int)Mib..(int)(Mib + 4096)], harness.ReadBack(again, again.Offset(first + Mib), 4096));
        harness.Shutdown();
    }

    [Fact]
    public void LargeRangesAcrossNeighbouringMappingsShareOneArena()
    {
        if (!Ready()) return;
        using var harness = new CacheHarness(_vulkan!);
        var cache = harness.Cache;
        cache.LargeBufferSize = Large;
        const ulong mapping = 4 * Mib;
        var address = harness.MapBackedNeighbours(mapping, 3);
        Assert.True(harness.Memory.TryGetMappingBounds(address, out var mappingBegin, out var mappingEnd));
        Assert.Equal((address, address + mapping), (mappingBegin, mappingEnd));
        var pattern = Pattern(3 * mapping);
        harness.Write(address, pattern);

        // The first range starts in the middle mapping and ends in the last one; the second starts in the first mapping and
        // overlaps it.
        var high = harness.Worker.Run(() => cache.ObtainBuffer(address + 7 * Mib, 4 * Mib, isWritten: false, allowStream: false).Buffer);
        Assert.True(high.IsArenaBacked);
        var bound = SparseGuestArena.BoundBytes;
        var all = harness.Worker.Run(() => cache.ObtainBuffer(address + Mib, 11 * Mib, isWritten: false, allowStream: false).Buffer);
        Assert.True(all.IsArenaBacked);
        Assert.Equal(high.Handle.Handle, all.Handle.Handle);
        // The bytes both ranges cover are bound once.
        Assert.True(SparseGuestArena.BoundBytes - bound < 11 * (long)Mib, $"bound 0x{SparseGuestArena.BoundBytes - bound:X} more bytes");
        foreach (var probe in new[] { Mib, mapping - 4096, mapping, 2 * mapping - 4096, 2 * mapping, 3 * mapping - 4096 })
        {
            Assert.Equal(pattern[(int)probe..(int)(probe + 4096)], harness.ReadBack(all, all.Offset(address + probe), 4096));
        }

        harness.Shutdown();
    }

    [Fact]
    public void AnArenaStopsAtAGapBetweenMappings()
    {
        if (!Ready()) return;
        using var harness = new CacheHarness(_vulkan!);
        var cache = harness.Cache;
        cache.LargeBufferSize = Large;
        const ulong mapping = 4 * Mib;
        var address = harness.MapBackedNeighbours(mapping, 3);
        harness.Gpu.Unregister(address + 2 * mapping, mapping);
        Assert.True(harness.Memory.TryUnmapBacked(address + 2 * mapping, mapping));

        var buffer = harness.Worker.Run(() => cache.ObtainBuffer(address + Mib, 6 * Mib, isWritten: false, allowStream: false).Buffer);
        Assert.True(buffer.IsArenaBacked);
        Assert.Equal(address, buffer.Arena!.Base);
        Assert.Equal(2 * mapping, buffer.Arena.Size);
        harness.Shutdown();
    }

    [Fact]
    public void ARangeInsideOneMappingKeepsThatMappingsArena()
    {
        if (!Ready()) return;
        using var harness = new CacheHarness(_vulkan!);
        var cache = harness.Cache;
        cache.LargeBufferSize = Large;
        const ulong mapping = 4 * Mib;
        var address = harness.MapBackedNeighbours(mapping, 2);
        var buffer = harness.Worker.Run(() => cache.ObtainBuffer(address, Large, isWritten: false, allowStream: false).Buffer);
        Assert.Equal((address, mapping), (buffer.Arena!.Base, buffer.Arena.Size));
        harness.Shutdown();
    }

    [Fact]
    public void WithoutSparseBindingTheTrimStaysTheFallback()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan!);
        var cache = harness.Cache;
        cache.LargeBufferSize = Large;
        cache.SparseArenasEnabled = false;
        var address = harness.MapBacked(Region, ReadWrite);
        harness.Write(address, Pattern(Region));
        harness.Worker.Run(() =>
        {
            cache.ObtainBuffer(address, Chunk, isWritten: true);
            cache.ObtainBuffer(address + Mib, Chunk, isWritten: true);
            Assert.False(Owner(cache, address + Mib).IsArenaBacked);
        });
        harness.Shutdown();
    }

    // A buffer merged from many small ones has a stream score past the threshold, so its next merge takes the stream
    // expansion. At the edge of the mapping that must not push the range out of the arena.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AStreamExpansionAtTheMappingEdgeStaysInTheArena(bool atTheEnd)
    {
        if (!Ready()) return;
        using var harness = new CacheHarness(_vulkan!);
        var cache = harness.Cache;
        cache.ArenaBufferSize = Large;
        var address = harness.MapBacked(Region, ReadWrite);
        harness.Write(address, Pattern(Region));

        harness.Worker.Run(() =>
        {
            // The same requests, mirrored when they start from the end of the mapping.
            GpuBuffer Obtain(ulong begin, ulong size) => cache.ObtainBuffer(
                address + (atTheEnd ? Region - begin - size : begin), size, isWritten: true).Buffer;
            for (var index = 0UL; index < 20; index++) Obtain(index * 0x10000, 0x4000);
            var merged = Obtain(0, Large);
            Assert.True(merged.IsArenaBacked);
            Assert.True(merged.StreamScore > 16);
            // Runs past the end of the merged buffer.
            var next = Obtain(merged.RangeSize - 0x4000, 0x8000);
            Assert.True(next.IsArenaBacked, $"standalone buffer of 0x{next.Size:X} bytes at 0x{next.CpuAddress:X}");
            Assert.Equal(merged.Handle.Handle, next.Handle.Handle);
        });
        harness.Shutdown();
    }

    // In the arena growth copies nothing and is bounded. A standalone buffer doubles: a bounded step would copy all of it
    // once per step.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OnlyABufferInTheArenaGrowsByTheBoundedStep(bool arenas)
    {
        if (!Ready()) return;
        using var harness = new CacheHarness(_vulkan!, backingBytes: 96 * Mib);
        var cache = harness.Cache;
        cache.ArenaBufferSize = Large;
        cache.SparseArenasEnabled = arenas;
        const ulong size = 36 * Mib;
        var address = harness.MapBacked(80 * Mib, ReadWrite);
        harness.Worker.Run(() =>
        {
            cache.ObtainBuffer(address, size, isWritten: true);
            var grown = cache.ObtainBuffer(address + size - 0x4000, 0x8000, isWritten: true).Buffer;
            Assert.Equal(arenas, grown.IsArenaBacked);
            Assert.Equal(size + 0x4000 + (arenas ? BufferMergeRange.GrowthLimit : size), grown.RangeSize);
        });
        harness.Shutdown();
    }

    // The arena can still refuse the merged range. The range is then resolved again as a standalone buffer's.
    [Fact]
    public void ABufferTheArenaRefusesDoubles()
    {
        if (!Ready()) return;
        const ulong mapping = 80 * Mib, size = 36 * Mib;
        using var harness = new CacheHarness(_vulkan!, backingBytes: 2 * mapping);
        var cache = harness.Cache;
        cache.ArenaBufferSize = Large;
        var second = harness.MapBackedNeighbours(mapping, 2) + mapping;
        harness.Worker.Run(() =>
        {
            Assert.True(cache.ObtainBuffer(second - mapping, Large, isWritten: true).Buffer.IsArenaBacked);
            // Starts in the first mapping, whose arena ends before it does; the second mapping cannot get its own then.
            Assert.False(cache.ObtainBuffer(second - 0x10000, size + 0x10000, isWritten: true).Buffer.IsArenaBacked);
            var grown = cache.ObtainBuffer(second + size - 0x4000, 0x8000, isWritten: true).Buffer;
            Assert.False(grown.IsArenaBacked);
            Assert.Equal(2 * (size + 0x10000) + 0x4000, grown.RangeSize);
        });
        harness.Shutdown();
    }

    // A load grows an arena many times within one submission. The queue orders the binds; none waits for the GPU.
    [Fact]
    public void BindingMoreOfTheArenaDoesNotWaitForTheGpu()
    {
        if (!Ready()) return;
        using var harness = new CacheHarness(_vulkan!);
        var cache = harness.Cache;
        cache.ArenaBufferSize = Large;
        var address = harness.MapBacked(Region, ReadWrite);
        var pattern = Pattern(Region);
        harness.Write(address, pattern);
        harness.Worker.Run(() => Assert.True(cache.ObtainBuffer(address, Large, isWritten: true).Buffer.IsArenaBacked));
        harness.Finish();

        var work = harness.Worker.Run(() => new GpuBuffer(_vulkan!.DeviceInfo, harness.Scheduler, GpuBufferUsage.DeviceLocal, 0, GpuBuffer.AllFlags, 64 * Mib));
        var stillBusy = harness.Worker.Run(() =>
        {
            // Work that keeps the queue busy far longer than the binds below take.
            var busy = 0UL;
            for (var submission = 0; submission < 8; submission++)
            {
                for (var fill = 0u; fill < 128; fill++) work.Fill(0, work.Size, fill);
                busy = harness.Scheduler.Flush();
            }

            for (var begin = 4 * Mib; begin + Large <= Region; begin += 4 * Mib) cache.ObtainBuffer(address + begin, Large, isWritten: true);
            return !harness.Scheduler.IsTickComplete(busy);
        });
        Assert.True(stillBusy);
        harness.Finish();
        work.Dispose();

        foreach (var probe in new[] { 0UL, 4 * Mib, 8 * Mib })
        {
            var owner = harness.Worker.Run(() => Owner(cache, address + probe));
            Assert.True(owner.IsArenaBacked);
            Assert.Equal(pattern[(int)probe..(int)(probe + 4096)], harness.ReadBack(owner, owner.Offset(address + probe), 4096));
        }

        harness.Shutdown();
    }
}
