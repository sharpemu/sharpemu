// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.InteropServices;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.VideoOut;
using SharpEmu.ShaderCompiler.Resources;
using Xunit;

namespace SharpEmu.Libs.Tests.VideoOut;

// Bindless heap revalidation reads sorted records in runs (VulkanVideoPresenter.HeapRecordRunEnd).
public sealed class BindlessHeapRunTests
{
    private const uint ImageBytes = BindlessHeap.ImageRecordBytes;

    [Fact]
    public void AHeapScanOnlyAcceptsImagesKnownToHaveNoPendingNativeClear()
    {
        Assert.True(VulkanVideoPresenter.CanScanHeapImage(NativeColorClearPrediction.Settled));
        Assert.True(VulkanVideoPresenter.CanScanHeapImage(NativeColorClearPrediction.RegistrationOnly));
        Assert.False(VulkanVideoPresenter.CanScanHeapImage(NativeColorClearPrediction.ClearCode));
        Assert.False(VulkanVideoPresenter.CanScanHeapImage(NativeColorClearPrediction.BadView));
    }

    // A record the guest writes is resolved early through the image class of its T#'s own type: 1D, 2D, 2D array, 3D and
    // cube T#s each have one; a 1D-array or multisampled T#, or words too short for a T#, have none.
    [Theory]
    [InlineData(8u, "1D")]
    [InlineData(9u, "2D")]
    [InlineData(13u, "2DArray")]
    [InlineData(10u, "3D")]
    [InlineData(11u, "Cube")]
    [InlineData(12u, "none")]
    [InlineData(14u, "none")]
    public void AWrittenRecordTakesTheClassOfItsOwnType(uint type, string expected)
    {
        uint[] words = [0x1000, 0, 0, type << 28, 0, 0, 0, 0];
        var slot = VulkanVideoPresenter.WrittenRecordSlot(words);
        if (expected == "none")
        {
            Assert.Equal(-1, slot);
            return;
        }

        var heapClass = BindlessHeap.ImageClasses[slot];
        Assert.False(heapClass.Compare);
        var actual = heapClass.Cube ? "Cube" : heapClass.Dimension switch
        {
            ImageDimension.Dim1D => "1D",
            ImageDimension.Dim2D => "2D",
            ImageDimension.Dim2DArray => "2DArray",
            ImageDimension.Dim3D => "3D",
            _ => "other",
        };
        Assert.Equal(expected, actual);
        Assert.Equal(-1, VulkanVideoPresenter.WrittenRecordSlot(words.AsSpan(0, 3)));
    }

    [Fact]
    public void ARunKeepsRepeatedAndNearbyRecordsAndEndsAtAGap()
    {
        var gapRecords = VulkanVideoPresenter.HeapRunGapBytes / ImageBytes;
        uint[] indexes = [3, 3, 4, 4 + gapRecords + 1, 4 + gapRecords + 1 + gapRecords + 2];
        Assert.Equal(4, VulkanVideoPresenter.HeapRecordRunEnd(indexes, 0, ImageBytes, 49152));
        // 37 skips 32 records after 4 (the gap limit) and stays; 71 skips 33 after 37 and starts its own run.
        Assert.Equal(4, VulkanVideoPresenter.HeapRecordRunEnd(indexes, 3, ImageBytes, 49152));
        Assert.Equal(5, VulkanVideoPresenter.HeapRecordRunEnd(indexes, 4, ImageBytes, 49152));
    }

    [Fact]
    public void ARunEndsBeforeTheRecordsTheHeapHasNot()
    {
        uint[] indexes = [10, 11, 12, 13];
        Assert.Equal(2, VulkanVideoPresenter.HeapRecordRunEnd(indexes, 0, ImageBytes, 12));
    }

    [Fact]
    public void ARunSpansAtMostTheRunLimit()
    {
        var limitRecords = VulkanVideoPresenter.HeapRunMaxBytes / ImageBytes;
        var indexes = Enumerable.Range(0, (int)limitRecords + 5).Select(static index => (uint)index).ToArray();
        Assert.Equal((int)limitRecords, VulkanVideoPresenter.HeapRecordRunEnd(indexes, 0, ImageBytes, uint.MaxValue));
    }

    // Any sorted set of indexes splits into runs that cover it once each, and every run obeys the limits.
    [Theory]
    [InlineData(1, 16u)]
    [InlineData(2, 32u)]
    [InlineData(3, 16u)]
    [InlineData(4, 32u)]
    public void RunsPartitionSortedIndexesWithinTheLimits(int seed, uint recordBytes)
    {
        var random = new System.Random(seed);
        var indexes = Enumerable.Range(0, 3000).Select(_ => (uint)random.Next(0, 49152)).Order().ToArray();
        var start = 0;
        while (start < indexes.Length)
        {
            var end = VulkanVideoPresenter.HeapRecordRunEnd(indexes, start, recordBytes, 49152);
            Assert.True(end > start);
            Assert.True(((ulong)indexes[end - 1] - indexes[start] + 1) * recordBytes <= VulkanVideoPresenter.HeapRunMaxBytes);
            for (var at = start + 1; at < end; at++)
            {
                Assert.True((ulong)(indexes[at] - indexes[at - 1]) * recordBytes <= VulkanVideoPresenter.HeapRunGapBytes + recordBytes);
            }

            if (end < indexes.Length)
            {
                var next = indexes[end];
                Assert.True((ulong)(next - indexes[end - 1]) * recordBytes > VulkanVideoPresenter.HeapRunGapBytes + recordBytes ||
                    ((ulong)next - indexes[start] + 1) * recordBytes > VulkanVideoPresenter.HeapRunMaxBytes);
            }

            start = end;
        }
    }

    private const ulong MemoryBase = 0x10000;

    // Guest memory as a byte array from MemoryBase, and one heap in it; every visit is kept with its words.
    private sealed class FakeHeap(byte[] memory, ulong heapBase, uint records, uint[] indexes, bool sampler, bool r128 = false)
        : VulkanVideoPresenter.IHeapRunVisitor
    {
        public ulong Base = heapBase;
        public uint Records = records;
        public bool FailRunReads;
        public int RunReads;
        public int RecordReads;
        public readonly List<(int Position, uint[] Words)> Visits = new();
        // Runs on each visit; true means the visit resolved.
        public Func<int, bool> OnVisit = _ => false;
        public readonly uint RecordBytes = new BindlessHeapDescriptor(sampler, 0, 0, 0, 0, r128).DescriptorBytes;
        // The records of a table are larger than the descriptor each one starts with.
        private uint? _stride;
        public uint Stride { get => _stride ?? RecordBytes; set => _stride = value; }

        public BindlessHeapDescriptor Heap(bool samplerHeap) => new(samplerHeap, Base, Records, Stride, 0, r128);

        public bool TryRead(ulong address, Span<byte> destination)
        {
            RunReads++;
            return !FailRunReads && Read(address, destination);
        }

        public int ReadRecord(int position, Span<uint> words)
        {
            RecordReads++;
            var index = indexes[position];
            var count = (int)(RecordBytes / sizeof(uint));
            return Base != 0 && index < Records &&
                Read(Base + (ulong)index * Stride, System.Runtime.InteropServices.MemoryMarshal.AsBytes(words[..count])) ? count : 0;
        }

        public bool Visit(int position, ReadOnlySpan<uint> words)
        {
            Visits.Add((position, words.ToArray()));
            return OnVisit(position);
        }

        // What one read of the record at index returns now.
        public uint[] RecordWords(uint index)
        {
            var words = new uint[RecordBytes / sizeof(uint)];
            return Base != 0 && index < Records &&
                Read(Base + (ulong)index * Stride, System.Runtime.InteropServices.MemoryMarshal.AsBytes(words.AsSpan())) ? words : [];
        }

        private bool Read(ulong address, Span<byte> destination)
        {
            if (address < MemoryBase || address - MemoryBase + (ulong)destination.Length > (ulong)memory.Length) return false;
            memory.AsSpan((int)(address - MemoryBase), destination.Length).CopyTo(destination);
            return true;
        }
    }

    private static byte[] Pattern(int bytes, int seed)
    {
        var memory = new byte[bytes];
        new System.Random(seed).NextBytes(memory);
        return memory;
    }

    private static void Visit(FakeHeap heap, uint[] indexes, bool sampler, byte[] buffer)
    {
        Span<uint> scratch = stackalloc uint[8];
        VulkanVideoPresenter.VisitHeapRuns(ref heap, indexes, 0, indexes.Length, sampler, buffer, scratch);
    }

    // Every entry is visited once, in order, with the words its own read returns, from far fewer reads.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RunsVisitEveryEntryOnceInOrderWithItsRecordWords(bool sampler)
    {
        var memory = Pattern(0x40000, 7);
        var random = new System.Random(3);
        var indexes = Enumerable.Range(0, 600).Select(_ => (uint)random.Next(0, 4000)).Order().ToArray();
        var heap = new FakeHeap(memory, MemoryBase + 0x100, 4000, indexes, sampler);
        Visit(heap, indexes, sampler, new byte[VulkanVideoPresenter.HeapRunMaxBytes]);
        Assert.Equal(Enumerable.Range(0, indexes.Length), heap.Visits.Select(visit => visit.Position));
        for (var at = 0; at < indexes.Length; at++)
        {
            Assert.Equal(heap.RecordWords(indexes[at]), heap.Visits[at].Words);
        }

        Assert.True(heap.RunReads < indexes.Length / 4);
        Assert.Equal(0, heap.RecordReads);
    }

    // The descriptors of a heap view are a record stride apart (a table of 440-byte records, each starting with its T#):
    // a run reads from the first record's descriptor to the last one's, and each entry takes its own record's words.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RunsOverATablesRecordsReadEachRecordsDescriptor(bool sampler)
    {
        var memory = Pattern(0x40000, 17);
        uint[] indexes = [0, 1, 2, 3, 5, 5, 8, 40, 47, 48];
        var heap = new FakeHeap(memory, MemoryBase + 0x40, 49, indexes, sampler) { Stride = 440 };
        Visit(heap, indexes, sampler, new byte[VulkanVideoPresenter.HeapRunMaxBytes]);
        Assert.Equal(Enumerable.Range(0, indexes.Length), heap.Visits.Select(visit => visit.Position));
        for (var at = 0; at < indexes.Length; at++)
        {
            Assert.Equal(heap.RecordWords(indexes[at]), heap.Visits[at].Words);
        }

        // Records 0..8 are one run; 40 and 47 are each more than the gap from the record before.
        Assert.Equal(3, heap.RunReads);
        Assert.Equal(0, heap.RecordReads);
    }

    // A view of 16-byte T#s (R128) takes the four words of each record's descriptor, in a table and in a heap of packed
    // descriptors, where the records are 16 bytes apart.
    [Theory]
    [InlineData(440u)]
    [InlineData(16u)]
    public void RunsOverR128DescriptorsReadSixteenBytesOfEachRecord(uint stride)
    {
        var memory = Pattern(0x40000, 23);
        uint[] indexes = [0, 1, 2, 3, 5, 8, 47, 48];
        var heap = new FakeHeap(memory, MemoryBase + 0x40, 49, indexes, sampler: false, r128: true) { Stride = stride };
        Visit(heap, indexes, false, new byte[VulkanVideoPresenter.HeapRunMaxBytes]);
        Assert.Equal(Enumerable.Range(0, indexes.Length), heap.Visits.Select(visit => visit.Position));
        for (var at = 0; at < indexes.Length; at++)
        {
            Assert.Equal(4, heap.Visits[at].Words.Length);
            Assert.Equal(heap.RecordWords(indexes[at]), heap.Visits[at].Words);
        }

        Assert.Equal(0, heap.RecordReads);
    }

    // A resolve may land bytes over later records of its run: the entries after it read them after it.
    [Fact]
    public void AResolveRereadsTheRestOfItsRun()
    {
        var memory = Pattern(0x10000, 11);
        uint[] indexes = [0, 1, 2, 3];
        var heap = new FakeHeap(memory, MemoryBase, 64, indexes, sampler: false);
        heap.OnVisit = position =>
        {
            if (position != 1) return false;
            memory.AsSpan((int)(2 * heap.RecordBytes), (int)heap.RecordBytes).Fill(0xAB);
            return true;
        };
        Visit(heap, indexes, sampler: false, new byte[VulkanVideoPresenter.HeapRunMaxBytes]);
        Assert.Equal(4, heap.Visits.Count);
        Assert.All(heap.Visits[2].Words, word => Assert.Equal(0xABABABABu, word));
        Assert.Equal(heap.RecordWords(3), heap.Visits[3].Words);
        Assert.Equal(2, heap.RunReads);
    }

    // A nested revalidation inside a resolve may reuse the run buffer: no entry after the resolve reads it as it was.
    [Fact]
    public void ARunBufferOverwrittenDuringAResolveIsReadAgain()
    {
        var memory = Pattern(0x10000, 13);
        uint[] indexes = [4, 5, 6, 7];
        var buffer = new byte[VulkanVideoPresenter.HeapRunMaxBytes];
        var heap = new FakeHeap(memory, MemoryBase, 64, indexes, sampler: false);
        heap.OnVisit = position =>
        {
            if (position != 0) return false;
            buffer.AsSpan().Fill(0x5A);
            return true;
        };
        Visit(heap, indexes, sampler: false, buffer);
        for (var at = 0; at < indexes.Length; at++)
        {
            Assert.Equal(heap.RecordWords(indexes[at]), heap.Visits[at].Words);
        }
    }

    // A run that cannot be read is visited one record read at a time, each right before its visit.
    [Fact]
    public void AnUnreadableRunFallsBackToOneReadPerEntry()
    {
        var memory = Pattern(0x10000, 17);
        uint[] indexes = [1, 2, 2, 9];
        var heap = new FakeHeap(memory, MemoryBase, 64, indexes, sampler: true) { FailRunReads = true };
        heap.OnVisit = position =>
        {
            if (position != 1) return false;
            memory.AsSpan((int)(9 * heap.RecordBytes), (int)heap.RecordBytes).Fill(0x11);
            return true;
        };
        Visit(heap, indexes, sampler: true, new byte[VulkanVideoPresenter.HeapRunMaxBytes]);
        Assert.Equal(4, heap.RecordReads);
        for (var at = 0; at < indexes.Length; at++)
        {
            Assert.Equal(heap.RecordWords(indexes[at]), heap.Visits[at].Words);
        }

        Assert.All(heap.Visits[3].Words, word => Assert.Equal(0x11111111u, word));
    }

    // Records the heap does not hold, and every record of a heap at address zero, get no words.
    [Fact]
    public void RecordsPastTheHeapGetNoWords()
    {
        var memory = Pattern(0x10000, 19);
        uint[] indexes = [1, 3, 5, 9];
        var heap = new FakeHeap(memory, MemoryBase, 4, indexes, sampler: false);
        Visit(heap, indexes, sampler: false, new byte[VulkanVideoPresenter.HeapRunMaxBytes]);
        Assert.Equal(heap.RecordWords(1), heap.Visits[0].Words);
        Assert.Equal(heap.RecordWords(3), heap.Visits[1].Words);
        Assert.Empty(heap.Visits[2].Words);
        Assert.Empty(heap.Visits[3].Words);

        var unplaced = new FakeHeap(memory, 0, 64, indexes, sampler: false);
        Visit(unplaced, indexes, sampler: false, new byte[VulkanVideoPresenter.HeapRunMaxBytes]);
        Assert.All(unplaced.Visits, visit => Assert.Empty(visit.Words));
        Assert.Equal(0, unplaced.RunReads);
    }

    // A resolve that moves the heap: the entries after it read their records at the new base.
    [Fact]
    public void AMovedHeapIsReadAtItsNewBaseAfterAResolve()
    {
        var memory = Pattern(0x20000, 23);
        uint[] indexes = [0, 1, 2];
        var heap = new FakeHeap(memory, MemoryBase, 64, indexes, sampler: false);
        heap.OnVisit = position =>
        {
            if (position != 0) return false;
            heap.Base = MemoryBase + 0x10000;
            return true;
        };
        Visit(heap, indexes, sampler: false, new byte[VulkanVideoPresenter.HeapRunMaxBytes]);
        Assert.Equal(heap.RecordWords(1), heap.Visits[1].Words);
        Assert.Equal(heap.RecordWords(2), heap.Visits[2].Words);
        Assert.NotEqual(heap.Visits[1].Words, new FakeHeap(memory, MemoryBase, 64, indexes, sampler: false).RecordWords(1));
    }

    // A pointer view's records hold pointers the shader loads with s_buffer_load from the table's V#, and each dword of such a
    // load past the V#'s range reads zero. A view grown past the table's records on a shader's request (a probe one record past
    // a table of pointers) reads a null pointer there, not the pointer that follows the table.
    [Theory]
    [InlineData(8u, 0u)]
    [InlineData(0x40u, 8u)]
    public void APointerRecordPastItsTablesRangeReadsANullPointer(uint stride, uint field)
    {
        var memory = new FakeCpuMemory(MemoryBase, 0x10000);
        var table = new BindlessHeapViewTable(1000);
        var heap = new BindlessHeapDescriptor(false, MemoryBase, 2, stride, field, Demand: 5) with { PointeeOffset = 0x20 };
        table.Request(heap.Demand, 3);
        var region = table.Acquire(heap, tick: 1, completedTick: 0, static _ => { }, out _)!;
        Assert.Equal(2u, region.View.Records);
        for (var record = 0u; record < 3; record++)
        {
            var target = MemoryBase + 0x8000 + record * 0x100ul;
            Assert.True(memory.TryWrite(MemoryBase + record * stride + field, BitConverter.GetBytes(target)));
            Assert.True(memory.TryWrite(target + 0x20, MemoryMarshal.AsBytes(PointeeDescriptor(record).AsSpan())));
        }

        Span<uint> words = stackalloc uint[8];
        for (var record = 0u; record < 2; record++)
        {
            Assert.Equal(8, VulkanVideoPresenter.ReadHeapDescriptor(memory, region, record, words));
            Assert.Equal(PointeeDescriptor(record), words.ToArray());
        }

        Assert.Equal(0, VulkanVideoPresenter.ReadHeapDescriptor(memory, region, 2, words));
    }

    // A raw V# of 12 bytes holds one pointer and the low dword of the next: that pointer's high dword reads zero.
    [Fact]
    public void APointersHighDwordPastItsTablesRangeReadsZero()
    {
        var memory = new FakeCpuMemory(MemoryBase, 0x10000);
        var table = new BindlessHeapViewTable(1000);
        var heap = new BindlessHeapDescriptor(false, MemoryBase, 12, 0, Demand: 5) with { PointeeOffset = 0x20 };
        table.Request(heap.Demand, 2);
        var region = table.Acquire(heap, tick: 1, completedTick: 0, static _ => { }, out _)!;
        Assert.Equal(2u, region.View.Records);
        var target = MemoryBase + 0x8100;
        Assert.True(memory.TryWrite(MemoryBase + 8, BitConverter.GetBytes(target | 0x0000_0001_0000_0000ul)));
        Assert.True(memory.TryWrite(target + 0x20, MemoryMarshal.AsBytes(PointeeDescriptor(1).AsSpan())));

        Span<uint> words = stackalloc uint[8];
        Assert.Equal(8, VulkanVideoPresenter.ReadHeapDescriptor(memory, region, 1, words));
        Assert.Equal(PointeeDescriptor(1), words.ToArray());
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(8u)]
    public void ShorterPackedPointerViewDoesNotShrinkALiveRun(uint stride)
    {
        var memory = new FakeCpuMemory(MemoryBase, 0x10000);
        var table = new BindlessHeapViewTable(3000);
        var longer = new BindlessHeapDescriptor(false, MemoryBase, stride == 0 ? 2600u * 8 : 2600u, stride, PointeeOffset: 0);
        var shorter = longer with { Records = stride == 0 ? 2000u * 8 : 2000u };
        var other = new BindlessHeapDescriptor(false, MemoryBase + 0x8000, 400, 32);
        var target = MemoryBase + 0x9000;
        Assert.True(memory.TryWrite(MemoryBase + 2400 * 8, BitConverter.GetBytes(target)));
        Assert.True(memory.TryWrite(target, MemoryMarshal.AsBytes(PointeeDescriptor(0).AsSpan())));

        var region = table.Acquire(longer, 1, 0, static _ => { }, out _)!;
        Assert.NotNull(table.Acquire(other, 1, 0, static _ => { }, out _));
        var shortRegion = table.Acquire(shorter, 1, 0, static _ => { }, out var moved);
        Assert.Same(region, shortRegion);
        Span<uint> words = stackalloc uint[8];
        Assert.Equal(8, VulkanVideoPresenter.ReadHeapDescriptor(memory, region, 2400, words));
        Assert.Equal(PointeeDescriptor(0), words.ToArray());
        Assert.False(moved);
        Assert.Equal(2600u, region.View.Records);
        Assert.Equal(2600u, region.View.ForAccess(longer).Word1 & HeapView.ElementMask);
        Assert.Equal(2000u, region.View.ForAccess(shorter).Word1 & HeapView.ElementMask);
        Assert.Equal(region.View.ForAccess(longer).Word0, region.View.ForAccess(shorter).Word0);
    }

    [Fact]
    public void ALivePointerRunGrowsIntoItsFreeTailWithoutClippingEitherView()
    {
        var memory = new FakeCpuMemory(MemoryBase, 0x10000);
        var table = new BindlessHeapViewTable(7);
        var shorter = new BindlessHeapDescriptor(false, MemoryBase, 3, 8, PointeeOffset: 0);
        var longer = shorter with { Records = 5 };
        var following = new BindlessHeapDescriptor(false, MemoryBase + 0x4000, 2, 32);
        var target = MemoryBase + 0x8100;
        Assert.True(memory.TryWrite(MemoryBase + 4 * 8, BitConverter.GetBytes(target)));
        Assert.True(memory.TryWrite(target, MemoryMarshal.AsBytes(PointeeDescriptor(4).AsSpan())));

        var region = table.Acquire(shorter, 1, 0, static _ => { }, out _)!;
        var shortView = region.View.ForAccess(shorter);
        var grown = table.Acquire(longer, 1, 0, static _ => { }, out var moved, out var grownFrom)!;

        Assert.Same(region, grown);
        Assert.False(moved);
        Assert.Null(grownFrom);
        Assert.Equal(shortView, grown.View.ForAccess(shorter));
        Assert.Equal(5u, grown.View.ForAccess(longer).Records);
        Span<uint> words = stackalloc uint[8];
        Assert.Equal(8, VulkanVideoPresenter.ReadHeapDescriptor(memory, grown, 4, words));
        Assert.Equal(PointeeDescriptor(4), words.ToArray());
        Assert.Equal(shortView.First + 5, table.Acquire(following, 1, 0, static _ => { }, out _)!.View.First);
    }

    [Fact]
    public void PackedViewsWithAnIncompatiblePartialPointerCannotTakeEachOthersLiveRun()
    {
        var table = new BindlessHeapViewTable(2);
        var longer = new BindlessHeapDescriptor(false, MemoryBase, 16, 0, PointeeOffset: 0);
        var shorter = longer with { Records = 12 };
        var region = table.Acquire(longer, 1, 0, static _ => { }, out _)!;
        Assert.Null(table.Acquire(shorter, 1, 0, static _ => { }, out _));
        Assert.Equal(longer.Records, region.Heap.Records);
        Assert.Equal(2, region.Heap.PointerDwordsInRange(8));
    }

    [Fact]
    public void PointerReadStartsAtTheScalarLoadsAlignedDword()
    {
        var memory = new FakeCpuMemory(MemoryBase, 0x10000);
        var heap = new BindlessHeapDescriptor(false, MemoryBase, 1, 0x40, 2, PointeeOffset: 0);
        var table = new BindlessHeapViewTable(1000);
        var region = table.Acquire(heap, 1, 0, static _ => { }, out _)!;
        var target = MemoryBase + 0x8100;
        Assert.True(memory.TryWrite(MemoryBase, BitConverter.GetBytes(target)));
        Assert.True(memory.TryWrite(target, MemoryMarshal.AsBytes(PointeeDescriptor(0).AsSpan())));

        Span<uint> words = stackalloc uint[8];
        Assert.Equal(8, VulkanVideoPresenter.ReadHeapDescriptor(memory, region, 0, words));
        Assert.Equal(PointeeDescriptor(0), words.ToArray());
    }

    private static uint[] PointeeDescriptor(uint record) => [.. Enumerable.Range(0, 8).Select(word => 0x1000u * (record + 1) + (uint)word)];
}
