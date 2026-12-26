// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.VideoOut;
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

        // What a view does when it gives its run up; no view is left alive here.
        public void Release()
        {
            foreach (var name in new[] { "_heapImageViews", "_heapSamplerViews" })
            {
                PresenterUnderTest.PresenterType.GetField(name, PresenterUnderTest.InstanceMembers)!.SetValue(_presenter, new BindlessHeapViewTable(1024));
            }

            PresenterUnderTest.PresenterType.GetMethod("InvalidateHeapSpans", PresenterUnderTest.InstanceMembers)!.Invoke(_presenter, null);
        }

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

    // The union is rebuilt only by a write that lands on it, and that write is judged by what is still alive.
    [Fact]
    public void AReleasedHeapNoLongerCountsAndOtherWritesDoNotRebuildTheUnion()
    {
        var spans = new Spans();
        spans.Note(0x10000, 4);
        spans.Note(0x20000, 4);
        spans.Release();

        spans.Write(0x30000, 4);
        Assert.Equal(2, spans.Count);
        spans.Write(0x10000, 4);
        Assert.Equal(0, spans.Epoch);
        Assert.Equal(0, spans.Count);

        spans.Release();
        spans.Note(0x20000, 4);
        spans.Write(0x10000, 4);
        Assert.Equal(0, spans.Epoch);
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
