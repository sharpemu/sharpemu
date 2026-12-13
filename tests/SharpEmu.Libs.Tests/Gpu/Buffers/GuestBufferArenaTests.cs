// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Vulkan;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;

namespace SharpEmu.Libs.Tests.Gpu.Buffers;

// A merged range that reaches the large-buffer size moves into a sparse arena; after that, merging inside the arena
// recreates and copies nothing. The arena follows the buffers, not the guest's mappings.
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

    // Under pressure the driver moves the memory of the lowest priority out of video memory first. An arena in use ranks with
    // the other buffers in use, and cools down with them.
    [Fact]
    public void ArenaMemoryInUseHasThePriorityOfABoundBuffer()
    {
        if (!Ready() || _vulkan!.DeviceInfo.Residency is not { } residency) return;
        using var harness = new CacheHarness(_vulkan!);
        var cache = harness.Cache;
        cache.LargeBufferSize = Large;
        var address = harness.MapBacked(Region, ReadWrite);
        harness.Worker.Run(() =>
        {
            for (var begin = 0UL; begin + Chunk <= Region; begin += Mib) cache.ObtainBuffer(address + begin, Chunk, isWritten: true);
            var owner = Owner(cache, address);
            Assert.True(owner.IsArenaBacked);
            AssertBands(GpuResidency.Band.High);
            residency.Advance(residency.Frame + 2 * GpuResidency.ColdFrames);
            AssertBands(GpuResidency.Band.Default);
            cache.ObtainBuffer(address, Chunk, isWritten: true);
            AssertBands(GpuResidency.Band.High);

            void AssertBands(GpuResidency.Band band)
            {
                var entries = owner.Arena!.ResidencyForTest.ToArray();
                Assert.NotEmpty(entries);
                Assert.All(entries, entry => Assert.Equal(band, entry!.Applied));
            }
        });
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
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

    [Fact]
    public void ARangeAcrossNeighbouringMappingsLivesInOneArena()
    {
        if (!Ready()) return;
        using var harness = new CacheHarness(_vulkan!);
        var cache = harness.Cache;
        cache.LargeBufferSize = Large;
        var (first, second) = harness.MapBackedNeighbours(4 * Mib, ReadWrite);
        Assert.True(harness.Memory.TryGetMappingBounds(first, out _, out var firstEnd));
        Assert.Equal(second, firstEnd);
        var pattern = Pattern(8 * Mib);
        harness.Write(first, pattern[..(int)(4 * Mib)]);
        harness.Write(second, pattern[(int)(4 * Mib)..]);

        // The first large range crosses the edge; the next ones lie in either mapping.
        var across = harness.Worker.Run(() => cache.ObtainBuffer(second - 2 * Mib, 3 * Mib, isWritten: true).Buffer);
        Assert.True(across.IsArenaBacked);
        var before = harness.Worker.Run(() => cache.ObtainBuffer(first, 3 * Mib, isWritten: true).Buffer);
        var after = harness.Worker.Run(() => cache.ObtainBuffer(second + Mib / 2, 3 * Mib, isWritten: true).Buffer);
        Assert.Equal(across.Handle.Handle, before.Handle.Handle);
        Assert.Equal(across.Handle.Handle, after.Handle.Handle);
        foreach (var probe in new[] { 0UL, 2 * Mib, 4 * Mib - 4096, 4 * Mib, 5 * Mib, 7 * Mib })
        {
            var owner = harness.Worker.Run(() => Owner(cache, first + probe));
            Assert.Equal(pattern[(int)probe..(int)(probe + 4096)], harness.ReadBack(owner, owner.Offset(first + probe), 4096));
        }

        harness.Shutdown();
    }

    [Fact]
    public void ARangePastTheArenaKeepsItsMemoryInAWiderOne()
    {
        if (!Ready()) return;
        using var harness = new CacheHarness(_vulkan!);
        var cache = harness.Cache;
        cache.LargeBufferSize = Large;
        cache.ArenaRoom = 0;
        var (first, second) = harness.MapBackedNeighbours(8 * Mib, ReadWrite);
        var pattern = Pattern(8 * Mib);
        harness.Write(first, pattern);
        harness.Write(second, pattern);
        var start = SparseGuestArena.BoundBytes;

        // The arena ends with the first range. The write stays unsubmitted until after the wider arena exists.
        var (low, wide, bound) = harness.Worker.Run(() =>
        {
            var owner = cache.ObtainBuffer(first, 8 * Mib, isWritten: true).Buffer;
            Assert.True(owner.IsArenaBacked);
            var before = SparseGuestArena.BoundBytes;
            owner.Fill(owner.Offset(first + 5 * Mib), 0x8000, 0xABABABAB);
            return (owner, cache.ObtainBuffer(second - Mib, 3 * Mib, isWritten: true).Buffer, before);
        });
        Assert.True(wide.IsArenaBacked);
        Assert.NotSame(low, wide);
        Assert.Equal(8 * Mib, (ulong)(bound - start));
        Assert.True((ulong)(SparseGuestArena.BoundBytes - bound) <= 8 * Mib, "the memory of the first range was allocated again");
        Assert.Equal(Enumerable.Repeat((byte)0xAB, 0x8000).ToArray(), harness.ReadBack(wide, wide.Offset(first + 5 * Mib), 0x8000));
        Assert.Equal(pattern[..4096], harness.ReadBack(wide, wide.Offset(first), 4096));
        Assert.Equal(pattern[(int)Mib..(int)(Mib + 4096)], harness.ReadBack(wide, wide.Offset(second + Mib), 4096));
        harness.Shutdown();
    }

    [Fact]
    public void ARangeAcrossTwoArenasJoinsThemAndMovesTheirOtherBuffers()
    {
        if (!Ready()) return;
        using var harness = new CacheHarness(_vulkan!);
        var cache = harness.Cache;
        cache.LargeBufferSize = Large;
        cache.ArenaRoom = 0;
        var address = harness.MapBacked(16 * Mib, ReadWrite);
        var pattern = Pattern(16 * Mib);
        harness.Write(address, pattern);

        harness.Worker.Run(() =>
        {
            var low = cache.ObtainBuffer(address, Large, isWritten: true).Buffer;
            var high = cache.ObtainBuffer(address + 12 * Mib, Large, isWritten: true).Buffer;
            Assert.NotEqual(low.Handle.Handle, high.Handle.Handle);
            high.Fill(high.Offset(address + 12 * Mib), 0x1000, 0xCDCDCDCD);
            // Reaches into both arenas' spans, and only overlaps the low buffer.
            var across = cache.ObtainBuffer(address + Mib, 10 * Mib, isWritten: true).Buffer;
            cache.ObtainBuffer(address + 10 * Mib, 3 * Mib, isWritten: true);
            foreach (var probe in new[] { 0UL, 5 * Mib, 11 * Mib, 12 * Mib, 13 * Mib })
            {
                Assert.Equal(Owner(cache, address).Handle.Handle, Owner(cache, address + probe).Handle.Handle);
            }
        });

        var owner = harness.Worker.Run(() => Owner(cache, address + 12 * Mib));
        Assert.Equal(Enumerable.Repeat((byte)0xCD, 0x1000).ToArray(), harness.ReadBack(owner, owner.Offset(address + 12 * Mib), 0x1000));
        foreach (var probe in new[] { 0UL, 6 * Mib, 13 * Mib })
        {
            owner = harness.Worker.Run(() => Owner(cache, address + probe));
            Assert.Equal(pattern[(int)probe..(int)(probe + 4096)], harness.ReadBack(owner, owner.Offset(address + probe), 4096));
        }

        harness.Shutdown();
    }

    [Fact]
    public void MemoryNoBufferLiesOnGoesBackAndReturnsWithTheGuestsData()
    {
        if (!Ready()) return;
        using var harness = new CacheHarness(_vulkan!);
        var cache = harness.Cache;
        cache.LargeBufferSize = Large;
        var address = harness.MapBacked(Region, ReadWrite);
        var pattern = Pattern(4 * Mib);
        harness.Write(address, pattern);
        var far = address + 8 * Mib;
        harness.Write(far, pattern);
        var start = SparseGuestArena.BoundBytes;
        harness.Worker.Run(() =>
        {
            cache.ObtainBuffer(address, 4 * Mib, isWritten: false, allowStream: false);
            cache.ObtainBuffer(far, 4 * Mib, isWritten: false, allowStream: false);
        });
        var both = SparseGuestArena.BoundBytes - start;
        Assert.True(both >= (long)(8 * Mib));

        cache.SetCollectionThresholds(1, ulong.MaxValue);
        harness.Worker.Run(() =>
        {
            for (var tick = 0; tick < 170; tick++)
            {
                cache.ObtainBuffer(address, 4 * Mib, isWritten: false, allowStream: false);
                cache.RunGarbageCollector();
                harness.Scheduler.Finish();
            }

            // The first call unbinds the idle memory, the second frees it once the bind is done.
            cache.TrimArenas(Environment.TickCount64 + 10_000);
            harness.Scheduler.Finish();
            cache.TrimArenas(Environment.TickCount64 + 10_000);
        });

        Assert.False(cache.IsRegionRegistered(far, 0x1000));
        Assert.Equal(both / 2, SparseGuestArena.BoundBytes - start);
        var kept = harness.Worker.Run(() => Owner(cache, address));
        Assert.Equal(pattern[..4096], harness.ReadBack(kept, kept.Offset(address), 4096));
        var again = harness.Worker.Run(() => cache.ObtainBuffer(far, 4 * Mib, isWritten: false, allowStream: false).Buffer);
        Assert.Equal(kept.Handle.Handle, again.Handle.Handle);
        Assert.Equal(pattern[(int)Mib..(int)(Mib + 4096)], harness.ReadBack(again, again.Offset(far + Mib), 4096));
        harness.Shutdown();
        Assert.Equal(start, SparseGuestArena.BoundBytes);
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
}
