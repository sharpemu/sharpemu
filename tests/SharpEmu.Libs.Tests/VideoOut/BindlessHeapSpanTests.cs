// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.ShaderCompiler.Resources;
using Xunit;

namespace SharpEmu.Libs.Tests.VideoOut;

// A command write or transfer that lands on records a heap view reads advances the heap memory epoch, so the next draw
// compares the view again; a write elsewhere does not. The heaps views have named stay one sorted union, so a write is
// tested with a binary search however many heap bases came and went.
public sealed class BindlessHeapSpanTests
{
    private sealed class Spans
    {
        private static readonly FieldInfo EpochField =
            PresenterUnderTest.PresenterType.GetField("_heapMemoryEpoch", PresenterUnderTest.InstanceMembers)!;
        private static readonly FieldInfo SpansField =
            PresenterUnderTest.PresenterType.GetField("_heapSpans", PresenterUnderTest.InstanceMembers)!;

        // Only the heap span bookkeeping runs, on a presenter whose other state is never touched.
        private readonly object _presenter = RuntimeHelpers.GetUninitializedObject(PresenterUnderTest.PresenterType);
        private readonly Func<BindlessHeapDescriptor, uint> _note;
        private readonly Action<ulong, ulong> _write;

        public Spans()
        {
            _note = PresenterUnderTest.PresenterType.GetMethod("NoteHeapSpan", PresenterUnderTest.InstanceMembers)!
                .CreateDelegate<Func<BindlessHeapDescriptor, uint>>(_presenter);
            _write = PresenterUnderTest.PresenterType.GetMethod("NoteStreamWrite", PresenterUnderTest.InstanceMembers)!
                .CreateDelegate<Action<ulong, ulong>>(_presenter);
        }

        public long Epoch => (long)EpochField.GetValue(_presenter)!;

        public void Note(ulong address, uint records, uint stride = 32) => _note(new BindlessHeapDescriptor(false, address, records, stride));

        public void Write(ulong address, ulong size) => _write(address, size);

        // The spans a write is tested against.
        public int Count
        {
            get
            {
                switch (SpansField.GetValue(_presenter))
                {
                    case null:
                        return 0;
                    case SpanSet set:
                        var ranges = new List<GuestSpan>();
                        set.CopyTo(ranges);
                        return ranges.Count;
                    case ICollection collection:
                        return collection.Count;
                    case var other:
                        throw new InvalidOperationException($"Unexpected heap span store: {other.GetType()}.");
                }
            }
        }
    }

    [Fact]
    public void WriteOverALiveHeapAdvancesTheEpochAndAWriteElsewhereDoesNot()
    {
        var spans = new Spans();
        const ulong heap = 0x10000;
        spans.Note(heap, 4);
        var epoch = spans.Epoch;

        spans.Write(0x9000, 16);
        spans.Write(heap - 4, 4);
        spans.Write(heap + 4 * 32, 4);
        Assert.Equal(epoch, spans.Epoch);

        spans.Write(heap + 40, 4);
        Assert.Equal(epoch + 1, spans.Epoch);
        spans.Write(heap - 2, 4);
        Assert.Equal(epoch + 2, spans.Epoch);
    }

    // A heap whose base moves along memory every frame, as a title that streams its descriptor tables does.
    [Fact]
    public void HeapsThatMoveThroughMemoryStayOneSpan()
    {
        var spans = new Spans();
        for (var frame = 0UL; frame < 4096; frame++)
        {
            spans.Note(0x100000 + frame * 64, 4);
        }

        Assert.Equal(1, spans.Count);
        var epoch = spans.Epoch;
        spans.Write(0x100000 + 4095 * 64 + 100, 4);
        Assert.Equal(epoch + 1, spans.Epoch);
    }

    // Thousands of disjoint heap bases: a write between them costs about what it costs among a few, where a walk of every
    // heap costs a thousand times more.
    [Fact]
    public void WriteAmongThousandsOfHeapsDoesNotWalkEveryHeap()
    {
        static ulong Base(ulong heap) => 0x1_0000_0000UL + heap * 0x1000;
        var few = new Spans();
        var many = new Spans();
        for (var heap = 0UL; heap < 64; heap++) few.Note(Base(heap), 4);
        for (var heap = 0UL; heap < 65536; heap++) many.Note(Base(heap), 4);
        Assert.Equal(64, few.Count);
        Assert.Equal(65536, many.Count);

        static long Fastest(Spans spans)
        {
            var best = long.MaxValue;
            for (var trial = 0; trial < 5; trial++)
            {
                var started = Stopwatch.GetTimestamp();
                for (var write = 0UL; write < 20000; write++)
                {
                    // Between two heaps: every heap is tested and none matches.
                    spans.Write(Base(write % 64) + 0x800, 8);
                }

                best = Math.Min(best, Stopwatch.GetTimestamp() - started);
            }

            return best;
        }

        var fewTicks = Fastest(few);
        var manyTicks = Fastest(many);
        Assert.Equal(0, many.Epoch);
        Assert.True(manyTicks < 25 * fewTicks + Stopwatch.Frequency / 100,
            $"65,536 heaps took {manyTicks} ticks for 20,000 writes, 64 heaps {fewTicks}.");
    }

    // A range that would wrap past the top of the address space, or holds nothing, is never handed to the span set.
    [Fact]
    public void EmptyAndWrappingRangesAreIgnored()
    {
        var spans = new Spans();
        spans.Note(ulong.MaxValue - 16, 4);
        spans.Note(0x20000, 0);
        Assert.Equal(0, spans.Count);

        spans.Note(0x20000, 4);
        spans.Write(ulong.MaxValue - 2, 8);
        spans.Write(ulong.MaxValue, 1);
        spans.Write(0x20000, 0);
        Assert.Equal(0, spans.Epoch);
        Assert.Equal(1, spans.Count);
    }
}
