// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Vulkan;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;

namespace SharpEmu.Libs.Tests.Gpu.Buffers;

// The fallback of a device without sparse binding (the arena is switched off here): a request that runs into the end
// (or the start) of a large buffer takes over the overlapped pages and leaves the
// rest of the large buffer where it is, instead of merging everything into one ever larger buffer.
[Collection(SchedulingStateCollection.Name)]
public sealed class GuestBufferTrimTests : IClassFixture<HeadlessVulkanFixture>
{
    private const ulong Mib = 1UL << 20;
    private const ulong Large = 2 * Mib;
    private const ulong Chunk = Mib + Mib / 2;
    private const ulong Region = 12 * Mib;

    private readonly HeadlessVulkan? _vulkan;

    public GuestBufferTrimTests(HeadlessVulkanFixture fixture) => _vulkan = fixture.Vulkan;

    private static byte[] Pattern(ulong size) => Enumerable.Range(0, (int)size).Select(index => (byte)(index * 7 + (index >> 12) + 3)).ToArray();

    private static GpuBuffer Owner(GuestBufferCache cache, ulong address) => cache.GetBuffer(cache.FindBuffer(address, 1));

    [Fact]
    public void ConsecutiveOverlappingRequestsNeverBuildABufferBeyondTheLargeSize()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var cache = harness.Cache;
        cache.LargeBufferSize = Large;
        cache.SparseArenasEnabled = false;
        var address = harness.MapBacked(Region, ReadWrite);
        var pattern = Pattern(Region);
        harness.Write(address, pattern);
        var trims = GuestBufferCache.LargeBufferTrims.Take();

        harness.Worker.Run(() =>
        {
            for (var begin = 0UL; begin + Chunk <= Region; begin += Mib)
            {
                cache.ObtainBuffer(address + begin, Chunk, isWritten: true);
                for (var probe = 0UL; probe < begin + Chunk; probe += Mib / 2)
                {
                    var owner = Owner(cache, address + probe);
                    Assert.True(owner.Size < Large + Chunk, $"buffer of 0x{owner.Size:X} bytes at 0x{owner.CpuAddress:X}");
                    Assert.True(owner.IsInBounds(address + probe, 1));
                }
            }
        });

        Assert.True(GuestBufferCache.LargeBufferTrims.Take() > 0);
        _ = trims;
        // Every byte is still served, from the buffer that owns its page.
        foreach (var probe in new[] { 0UL, Mib - 4096, 2 * Mib, 3 * Mib + 8192, 5 * Mib, 7 * Mib + 4096, Region - Chunk })
        {
            var owner = harness.Worker.Run(() => Owner(cache, address + probe));
            Assert.Equal(pattern[(int)probe..(int)(probe + 4096)], harness.ReadBack(owner, owner.Offset(address + probe), 4096));
        }

        harness.Shutdown();
    }

    [Fact]
    public void TheOverlappedTailOfTheLargeBufferIsVisibleThroughTheNewBuffer()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var cache = harness.Cache;
        cache.LargeBufferSize = Large;
        cache.SparseArenasEnabled = false;
        var address = harness.MapBacked(Region, ReadWrite);
        var pattern = Pattern(Region);
        harness.Write(address, pattern);

        var large = harness.Worker.Run(() =>
        {
            cache.ObtainBuffer(address, Chunk, isWritten: true);
            var merged = cache.ObtainBuffer(address + Mib, Chunk, isWritten: true).Buffer;
            Assert.True(merged.Size >= Large);
            // Data only the GPU has, in the part the next request will take over.
            merged.Fill(2 * Mib, 0x8000, 0xABABABAB);
            return merged;
        });

        var taken = harness.Worker.Run(() => cache.ObtainBuffer(address + 2 * Mib, Chunk, isWritten: true).Buffer);
        Assert.Equal(address + 2 * Mib, taken.CpuAddress);
        var kept = harness.Worker.Run(() => Owner(cache, address));
        Assert.NotSame(large, kept);
        Assert.Equal(address, kept.CpuAddress);
        Assert.Equal(2 * Mib, kept.Size);
        Assert.Equal(Enumerable.Repeat((byte)0xAB, 0x8000).ToArray(), harness.ReadBack(taken, 0, 0x8000));
        Assert.Equal(pattern[(int)(2 * Mib + 0x8000)..(int)(2 * Mib + 0x9000)], harness.ReadBack(taken, 0x8000, 0x1000));
        Assert.Equal(pattern[..4096], harness.ReadBack(kept, 0, 4096));
        Assert.Equal(pattern[(int)(2 * Mib - 4096)..(int)(2 * Mib)], harness.ReadBack(kept, 2 * Mib - 4096, 4096));
        harness.Shutdown();
    }

    [Fact]
    public void TheOverlappedHeadOfTheLargeBufferIsVisibleThroughTheNewBuffer()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var cache = harness.Cache;
        cache.LargeBufferSize = Large;
        cache.SparseArenasEnabled = false;
        var address = harness.MapBacked(Region, ReadWrite);
        var pattern = Pattern(Region);
        harness.Write(address, pattern);
        var top = address + 10 * Mib;

        harness.Worker.Run(() =>
        {
            cache.ObtainBuffer(top, Chunk, isWritten: true);
            var merged = cache.ObtainBuffer(top - Mib, Chunk, isWritten: true).Buffer;
            Assert.True(merged.Size >= Large);
            Assert.Equal(top - Mib, merged.CpuAddress);
            merged.Fill(0, 0x8000, 0xCDCDCDCD);
        });

        var taken = harness.Worker.Run(() => cache.ObtainBuffer(top - 2 * Mib, Chunk, isWritten: true).Buffer);
        var kept = harness.Worker.Run(() => Owner(cache, top + Mib / 2));
        Assert.Equal(top - 2 * Mib, taken.CpuAddress);
        Assert.Equal(top - Mib / 2, kept.CpuAddress);
        Assert.Equal(Large, kept.Size);
        var takenOffset = taken.Offset(top - Mib);
        Assert.Equal(Enumerable.Repeat((byte)0xCD, 0x8000).ToArray(), harness.ReadBack(taken, takenOffset, 0x8000));
        var keptAddress = top + Mib / 2;
        var expected = pattern[(int)(keptAddress - address)..(int)(keptAddress - address + 4096)];
        Assert.Equal(expected, harness.ReadBack(kept, kept.Offset(keptAddress), 4096));
        harness.Shutdown();
    }

    [Fact]
    public void SmallBuffersStillMerge()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var cache = harness.Cache;
        const ulong page = GuestBufferCache.CachingPageSize;
        var address = harness.MapBacked(0x40000, ReadWrite);
        harness.Write(address, Pattern(0x40000));
        harness.Worker.Run(() =>
        {
            cache.ObtainBuffer(address, 2 * page, isWritten: false);
            cache.ObtainBuffer(address + page, 3 * page, isWritten: false);
            var first = Owner(cache, address);
            Assert.Same(first, Owner(cache, address + 3 * page));
            Assert.True(first.IsInBounds(address, 4 * page));
        });
        harness.Shutdown();
    }
}
