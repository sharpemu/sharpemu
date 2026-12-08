// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Kernel;
using Xunit;

namespace SharpEmu.Libs.Tests.Kernel;

[Collection(KernelMemoryCompatStateCollection.Name)]
public sealed class LibcGuestHeapTests
{
    private sealed class Provider
    {
        public ulong Next = 0x1_0000_0000;
        public int Calls;
        public bool Fail;
        public readonly List<ulong> Lengths = new();

        public ulong Provide(object? state, ulong length, ulong alignment)
        {
            Calls++;
            if (Fail)
            {
                return 0;
            }

            Lengths.Add(length);
            var address = (Next + alignment - 1) & ~(alignment - 1);
            Next = address + length + 0x10000;
            return address;
        }
    }

    private static LibcGuestHeap Create(Provider provider) => new(provider.Provide);

    private static ulong Alloc(LibcGuestHeap heap, ulong size, ulong alignment, out ulong capacity, out bool large)
    {
        Assert.True(heap.TryAllocate(null, size, alignment, out var address, out capacity, out large));
        return address;
    }

    [Fact]
    public void ClassIndex_RoundTripsThroughClassSize()
    {
        for (var i = 0; i < LibcGuestHeap.ClassCount; i++)
        {
            var size = LibcGuestHeap.ClassSize(i);
            Assert.Equal(i, LibcGuestHeap.ClassIndex(size));
            if (i > 0)
            {
                Assert.Equal(i, LibcGuestHeap.ClassIndex(LibcGuestHeap.ClassSize(i - 1) + 1));
            }

            Assert.Equal(0UL, size % 16);
        }

        Assert.Equal(LibcGuestHeap.MaxSmallSize, LibcGuestHeap.ClassSize(LibcGuestHeap.ClassCount - 1));
    }

    [Fact]
    public void Small_FreeThenAllocateReusesBlock()
    {
        var heap = Create(new Provider());
        var a = Alloc(heap, 40, 16, out var capacity, out var large);
        Assert.False(large);
        Assert.Equal(48UL, capacity);
        heap.Free(a, capacity, large);
        var b = Alloc(heap, 33, 16, out _, out _);
        Assert.Equal(a, b);
    }

    [Fact]
    public void Small_BlocksAreDistinctAlignedAndNonOverlapping()
    {
        var heap = Create(new Provider());
        var blocks = new List<(ulong Address, ulong Capacity)>();
        foreach (var size in new ulong[] { 1, 16, 17, 100, 300, 1000, 5000, 32768 })
        {
            blocks.Add((Alloc(heap, size, 16, out var cap, out _), cap));
        }

        foreach (var (address, capacity) in blocks)
        {
            Assert.Equal(0UL, address % 16);
            Assert.True(capacity > 0);
        }

        var ordered = blocks.OrderBy(b => b.Address).ToList();
        for (var i = 1; i < ordered.Count; i++)
        {
            Assert.True(ordered[i - 1].Address + ordered[i - 1].Capacity <= ordered[i].Address);
        }
    }

    [Fact]
    public void ZeroSize_ReturnsUniqueBlocks()
    {
        var heap = Create(new Provider());
        Assert.NotEqual(Alloc(heap, 0, 16, out _, out _), Alloc(heap, 0, 16, out _, out _));
    }

    [Theory]
    [InlineData(64UL)]
    [InlineData(4096UL)]
    [InlineData(65536UL)]
    public void Aligned_AllocationHonoursAlignment(ulong alignment)
    {
        var heap = Create(new Provider());
        _ = Alloc(heap, 24, 16, out _, out _);
        var address = Alloc(heap, 24, alignment, out _, out var large);
        Assert.True(large);
        Assert.Equal(0UL, address % alignment);
    }

    [Fact]
    public void Large_FreeCoalescesAdjacentRanges()
    {
        var provider = new Provider();
        var heap = Create(provider);
        var a = Alloc(heap, 100_000, 16, out var capA, out _);
        var b = Alloc(heap, 100_000, 16, out var capB, out _);
        var c = Alloc(heap, 100_000, 16, out var capC, out _);
        Assert.Equal(a + capA, b);
        Assert.Equal(b + capB, c);
        heap.Free(a, capA, true);
        heap.Free(c, capC, true);
        heap.Free(b, capB, true);
        Assert.Equal(1, heap.FreeRangeCount);
        var merged = Alloc(heap, 280_000, 16, out _, out _);
        Assert.Equal(a, merged);
        Assert.Equal(1, provider.Calls);
    }

    [Fact]
    public void Large_FirstFitReusesFreedRange()
    {
        var heap = Create(new Provider());
        var a = Alloc(heap, 50_000, 16, out var capA, out _);
        _ = Alloc(heap, 50_000, 16, out _, out _);
        heap.Free(a, capA, true);
        Assert.Equal(a, Alloc(heap, 40_000, 16, out _, out _));
    }

    [Fact]
    public void ChunkExhaustion_RequestsNewChunk()
    {
        var provider = new Provider();
        var heap = Create(provider);
        _ = Alloc(heap, 100, 16, out _, out _);
        Assert.Equal(1, provider.Calls);
        for (var i = 0; i < 3; i++)
        {
            _ = Alloc(heap, 30_000_000, 16, out _, out _);
        }

        Assert.True(provider.Calls >= 2);
        Assert.All(provider.Lengths, l => Assert.Equal(LibcGuestHeap.ChunkSize, l));
    }

    [Fact]
    public void Oversized_UsesDedicatedRange()
    {
        var provider = new Provider();
        var heap = Create(provider);
        var size = LibcGuestHeap.ChunkSize + 1;
        var address = Alloc(heap, size, 16, out var capacity, out var large);
        Assert.True(large);
        Assert.NotEqual(0UL, address);
        Assert.Equal(0UL, capacity % 0x10000);
        Assert.True(capacity >= size);
        Assert.Equal(capacity, provider.Lengths[^1]);
    }

    [Fact]
    public void ProviderFailure_ReturnsFalse()
    {
        var provider = new Provider { Fail = true };
        var heap = Create(provider);
        Assert.False(heap.TryAllocate(null, 64, 16, out var address, out _, out _));
        Assert.Equal(0UL, address);
        Assert.False(heap.TryAllocate(null, 1 << 20, 16, out _, out _, out _));
    }

    [Fact]
    public void FreedTail_OfOldChunkServesLargeRequests()
    {
        var provider = new Provider();
        var heap = Create(provider);
        _ = Alloc(heap, 40_000_000, 16, out _, out _);
        _ = Alloc(heap, 40_000_000, 16, out _, out _);
        Assert.Equal(2, provider.Calls);
        Assert.True(heap.FreeRangeBytes > 0);
        var tail = Alloc(heap, 20_000_000, 16, out _, out _);
        Assert.Equal(2, provider.Calls);
        Assert.NotEqual(0UL, tail);
    }
}
