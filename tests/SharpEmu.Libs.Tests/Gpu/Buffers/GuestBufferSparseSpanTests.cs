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

// A read binding over a range mapped in pieces binds one sparse arena: the mapped runs read their data and the hole
// between them reads zeros.
[Collection(SchedulingStateCollection.Name)]
public sealed class GuestBufferSparseSpanTests : IClassFixture<HeadlessVulkanFixture>
{
    private readonly HeadlessVulkan? _vulkan;

    public GuestBufferSparseSpanTests(HeadlessVulkanFixture fixture) => _vulkan = fixture.Vulkan;

    private bool Ready() => GatePrerequisites.Ready(_vulkan) && SparseGuestArena.IsSupported(_vulkan!.DeviceInfo);

    [Fact]
    public void InitialZeroBindIsRetiredLikeLaterBinds()
    {
        if (!Ready()) return;
        using var harness = new CacheHarness(_vulkan!);
        var arena = harness.Worker.Run(() => SparseGuestArena.TryCreate(_vulkan!.DeviceInfo, harness.Scheduler, 0x200000, 0x400000));
        Assert.NotNull(arena);
        try
        {
            // Pending records fence ownership even if this small clear already finished on the device.
            var binds = (System.Collections.IList)typeof(SparseGuestArena)
                .GetField("_binds", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(arena)!;
            var bind = Assert.Single(binds);
            Assert.True((bool)bind!.GetType().GetField("Pending")!.GetValue(bind)!);
            using var buffer = new GpuBuffer(arena, arena.Base, arena.Size);
            Assert.Equal(new byte[4096], harness.ReadBack(buffer, arena.Size - 4096, 4096));
        }
        finally
        {
            arena.Release();
        }
        harness.Shutdown();
    }

    [Fact]
    public void ArenasShareTheZeroedBlockBehindTheirUnboundRanges()
    {
        if (!Ready()) return;
        using var harness = new CacheHarness(_vulkan!);
        var device = _vulkan!.DeviceInfo;
        SparseGuestArena Create(ulong begin) => harness.Worker.Run(() => SparseGuestArena.TryCreate(device, harness.Scheduler, begin, begin + 0x400000))!;
        void ReadsZeros(SparseGuestArena arena, ulong offset)
        {
            using var buffer = new GpuBuffer(arena, arena.Base, arena.Size);
            Assert.Equal(new byte[4096], harness.ReadBack(buffer, offset, 4096));
        }

        // What the first readback leaves allocated does not count.
        var warm = Create(0x200000);
        ReadsZeros(warm, 0);
        warm.Release();
        harness.Worker.Run(harness.Scheduler.Finish);
        var before = device.LiveAllocations;
        var first = Create(0x200000);
        var second = Create(0x800000);
        Assert.Equal(before + 1, device.LiveAllocations);
        harness.Worker.Run(() =>
        {
            first.Cover(first.Base, first.Base + 0x1000);
            using var buffer = new GpuBuffer(first, first.Base, first.Size);
            buffer.Fill(0, 0x1000, 0x55555555);
        });
        ReadsZeros(first, first.Size - 4096);
        ReadsZeros(second, 0);
        harness.Worker.Run(harness.Scheduler.Finish);
        first.Release();
        ReadsZeros(second, second.Size - 4096);
        harness.Worker.Run(harness.Scheduler.Finish);
        second.Release();
        Assert.Equal(before, device.LiveAllocations);
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }

    private static byte[] Pattern(ulong size, int seed) =>
        Enumerable.Range(0, (int)size).Select(index => (byte)(index * 7 + (index >> 12) + seed)).ToArray();

    // The resolver the kernel's mapping table stands in for: the sandwich's outer granules are the mapped runs.
    private static void UseSandwichSpan(GuestBufferCache cache, ulong first, ulong granule)
    {
        cache.ResolveSparseSpan = (ulong address, ulong size, ulong limit, List<GuestSpan> mapped, out ulong begin, out ulong end) =>
        {
            mapped.Clear();
            begin = first;
            end = first + 3 * granule;
            if (address != first || size > 3 * granule || size <= granule) return false;
            mapped.Add(new GuestSpan(first, granule));
            if (size > 2 * granule) mapped.Add(new GuestSpan(first + 2 * granule, size - 2 * granule));
            return true;
        };
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MappedRunsReadTheirDataAndTheHoleReadsZeros(bool isTexelBuffer)
    {
        if (!Ready()) return;
        using var harness = new CacheHarness(_vulkan!);
        var cache = harness.Cache;
        var (first, granule, last) = harness.MapBackedSandwich();
        var head = Pattern(granule, 3);
        var tail = Pattern(granule, 11);
        harness.Write(first, head);
        harness.Write(last, tail);
        UseSandwichSpan(cache, first, granule);

        Assert.Equal(3 * granule, cache.SparseBindingSize(first, 3 * granule));
        var bound = harness.Worker.Run(() => cache.ObtainSparseBinding(first, 3 * granule, isTexelBuffer));
        Assert.NotNull(bound);
        var (buffer, offset, available) = bound.Value;
        Assert.True(buffer.IsArenaBacked);
        Assert.True(available >= 3 * granule);

        Assert.Equal(head, harness.ReadBack(buffer, offset, granule));
        Assert.Equal(new byte[granule], harness.ReadBack(buffer, offset + granule, granule));
        Assert.Equal(tail, harness.ReadBack(buffer, offset + 2 * granule, granule));
        harness.Shutdown();
    }

    // Small spans lie side by side, and a title binds them in any order. One that comes after its upper neighbour still reads the part behind its hole.
    [Fact]
    public void ASpanInFrontOfAnotherReadsThePartBehindItsHole()
    {
        if (!Ready()) return;
        using var harness = new CacheHarness(_vulkan!);
        var cache = harness.Cache;
        var (lower, granule, _) = harness.MapBackedSandwich();
        var (upper, _, _) = harness.MapBackedSandwich();
        Assert.InRange(upper, lower + 3 * granule, lower + (1UL << 20));
        cache.ResolveSparseSpan = (ulong address, ulong size, ulong limit, List<GuestSpan> mapped, out ulong begin, out ulong end) =>
        {
            mapped.Clear();
            mapped.Add(new GuestSpan(address, granule));
            mapped.Add(new GuestSpan(address + 2 * granule, granule));
            (begin, end) = (address, address + size);
            return true;
        };
        foreach (var span in new[] { upper, lower })
        {
            var (head, tail) = (Pattern(granule, (int)(span >> 16) + 3), Pattern(granule, (int)(span >> 16) + 11));
            harness.Write(span, head);
            harness.Write(span + 2 * granule, tail);
            var bound = harness.Worker.Run(() => cache.ObtainSparseBinding(span, 3 * granule));
            Assert.NotNull(bound);
            var (buffer, offset, _) = bound.Value;
            Assert.Equal(head, harness.ReadBack(buffer, offset, granule));
            Assert.Equal(new byte[granule], harness.ReadBack(buffer, offset + granule, granule));
            Assert.Equal(tail, harness.ReadBack(buffer, offset + 2 * granule, granule));
        }

        harness.Shutdown();
    }

    [Fact]
    public void AStandaloneBufferOverARunMovesIntoTheArenaWithItsData()
    {
        if (!Ready()) return;
        using var harness = new CacheHarness(_vulkan!);
        var cache = harness.Cache;
        var (first, granule, last) = harness.MapBackedSandwich();
        var tail = Pattern(granule, 5);
        harness.Write(last, tail);
        UseSandwichSpan(cache, first, granule);

        var standalone = harness.Worker.Run(() => cache.ObtainBuffer(last, granule, isWritten: true).Buffer);
        Assert.False(standalone.IsArenaBacked);

        var bound = harness.Worker.Run(() => cache.ObtainSparseBinding(first, 3 * granule));
        Assert.NotNull(bound);
        var owner = harness.Worker.Run(() => cache.GetBuffer(cache.FindBuffer(last, 1)));
        Assert.True(owner.IsArenaBacked);
        Assert.Equal(tail, harness.ReadBack(bound.Value.Buffer, bound.Value.Offset + 2 * granule, granule));
        harness.Shutdown();
    }

    [Fact]
    public void ARangeTheResolverRefusesKeepsItsMappedPrefix()
    {
        if (!Ready()) return;
        using var harness = new CacheHarness(_vulkan!);
        var cache = harness.Cache;
        var (first, granule, _) = harness.MapBackedSandwich();
        UseSandwichSpan(cache, first, granule);

        Assert.Equal(0UL, cache.SparseBindingSize(first + granule, 2 * granule));
        Assert.Null(harness.Worker.Run(() => cache.ObtainSparseBinding(first + granule, 2 * granule)));
        cache.SparseArenasEnabled = false;
        Assert.Equal(0UL, cache.SparseBindingSize(first, 3 * granule));
        harness.Shutdown();
    }
}
