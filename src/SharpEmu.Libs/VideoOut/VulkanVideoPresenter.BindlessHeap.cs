// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Numerics;
using System.Runtime.InteropServices;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.ShaderCompiler.Resources;
using Silk.NET.Vulkan;

namespace SharpEmu.Libs.VideoOut;

// Descriptor set 1: the bindless heaps a program reads at a record only its shader knows (see BindlessHeap). Every
// element starts as a null descriptor. Each heap view of a draw (a heap V# and the offset of a descriptor in its records)
// holds a run of elements (BindlessHeapViewTable), which the draw's shader data names. The shader marks each element it
// reads in a feedback bitset; once the marking work completes, the host reads the record's T# or S# from the guest heap
// and writes its view or sampler. The records of a view are read again periodically while draws read the view, and a
// heap image's contents and layout are made current before each command that reads set 1. A record that holds an integer
// texture gets an integer view, and the feedback buffer tells the shader the element's numeric class.
internal static unsafe partial class VulkanVideoPresenter
{
    // Revalidation reads the heap records it compares in runs, one guest read per run of nearby records, instead of one
    // read per record (SHARPEMU_HEAP_BULK_READS=0 reads each record on its own). A run that cannot be read falls back to
    // reading its records one by one, so every entry compares the words its own read would return.
    internal static readonly bool HeapBulkReadsConfigured = Environment.GetEnvironmentVariable("SHARPEMU_HEAP_BULK_READS") != "0";
    // Tests set it.
    internal static bool? HeapBulkReadsOverride;
    internal static bool HeapBulkReadsActive => HeapBulkReadsOverride ?? HeapBulkReadsConfigured;

    // A view is compared again at the next draw that names it whenever guest memory may have changed under it since its
    // last compare, not only once a frame: a guest submission began (CPU stores before it), a guest-label wait or rewind
    // passed (CPU stores it signals), or a command write or transfer landed on a heap the views read
    // (Presenter.NoteStreamWrite). So a record the guest rewrites between two draws of a frame resolves for the later draw,
    // instead of reading the old texture, or null, until the next frame. Record bytes a transfer or shader leaves on the GPU
    // are still not seen (heap gpu_dirty).

    // Heap record resolutions per report window ([PERF][SLICES] heap=): elements shaders marked for the first time, records that
    // resolved to a view, and why the others read null (texture memory unmapped, T# rejected, no valid range, no view of
    // the slot's class, a format the slot cannot hold). Unmapped textures can become available on revalidation.
    internal static readonly SharpEmu.HLE.Diagnostics.ThreadCounter HeapMarked = new(), HeapResolved = new(), HeapUnbacked = new(), HeapRejected = new(),
        HeapInvalid = new(), HeapViewMismatch = new(), HeapUnsupported = new(), HeapWritten = new(), HeapWrittenDeferred = new();

    internal static string TakeHeapReport() => FormattableString.Invariant(
        $"heap=marked:{HeapMarked.Take()},resolved:{HeapResolved.Take()},unbacked:{HeapUnbacked.Take()},rejected:{HeapRejected.Take()},invalid:{HeapInvalid.Take()},view:{HeapViewMismatch.Take()},unsupported:{HeapUnsupported.Take()},written:{HeapWritten.Take()},written_deferred:{HeapWrittenDeferred.Take()},") +
        FormattableString.Invariant(
        $"fresh:{Presenter.HeapRevalidationScans.Take()},fresh_changed:{Presenter.ChangedHeapRecords.Take()},gpu_dirty:{Presenter.HeapGpuDirtyScans.Take()} ");

    // A run spans at most this many bytes and skips at most HeapRunGapBytes between two records it reads.
    internal const uint HeapRunMaxBytes = 64 << 10;
    internal const uint HeapRunGapBytes = 1 << 10;
    private const ulong UnreadableHeapPointer = ulong.MaxValue;

    private static readonly int HeapTwoDimensionalSlot = Array.FindIndex(BindlessHeap.ImageClasses, static heapClass =>
        heapClass is { Dimension: ImageDimension.Dim2D, Cube: false, Compare: false });
    private static readonly int HeapCubeSlot = Array.FindIndex(BindlessHeap.ImageClasses, static heapClass =>
        heapClass is { Cube: true, Compare: false });

    // The image class that reads a T# of its own type, or -1 for types the heap has no plain class for.
    internal static int WrittenRecordSlot(ReadOnlySpan<uint> words) => words.Length < 4 ? -1 : GuestImageFormat.ImageTypeOf(words) switch
    {
        GuestImageFormat.ImageType1D => BindlessHeap.OneDimensionalSlot,
        GuestImageFormat.ImageType2D => HeapTwoDimensionalSlot,
        GuestImageFormat.ImageType2DArray => BindlessHeap.VolumeLayerSlot,
        GuestImageFormat.ImageType3D => BindlessHeap.VolumeSlot,
        GuestImageFormat.ImageTypeCube => HeapCubeSlot,
        _ => -1,
    };

    // The descriptor a record of the run holds, as the shader reads it: the record's own words, or, when the records hold
    // pointers, the words past the pointer's target. Every read of a record (a new element, revalidation, the frame scan)
    // goes through here, so they agree on what the record holds. The word count, or 0 when the record holds no readable
    // descriptor (a null pointer, or memory that cannot be read).
    internal static int ReadHeapDescriptor(SharpEmu.HLE.ICpuMemory memory, BindlessHeapViewTable.Region region, uint record, Span<uint> words)
    {
        var heap = region.Heap;
        var address = heap.PointeeOffset is null ? region.View.DescriptorAddress(heap, record) : ReadHeapPointee(memory, heap, region.View, record);
        return ReadHeapDescriptorAt(memory, address, heap.DescriptorBytes, words);
    }

    private static ulong ReadHeapPointee(SharpEmu.HLE.ICpuMemory memory, BindlessHeapDescriptor heap, HeapView view, uint record)
    {
        Span<uint> pointer = stackalloc uint[2];
        pointer.Clear();
        var offset = (ulong)record * view.Stride + view.FieldOffset;
        var dwords = heap.PointerDwordsInRange(offset);
        // Scalar V# loads ignore the low bits of the byte offset and read a dword-aligned device address.
        var address = (heap.Base + (offset & ~3ul)) & DeviceAddressPaging.AddressMask & ~3ul;
        if (dwords == 0)
        {
            return 0;
        }

        return memory.TryRead(address, MemoryMarshal.AsBytes(pointer[..dwords])) ? HeapPointeeOf(heap, view, record, pointer) : UnreadableHeapPointer;
    }

    // Where the record's pointer leads, from the words at its field. The shader loads the pointer through the table's V#: each
    // dword past its range reads zero.
    private static ulong HeapPointeeOf(BindlessHeapDescriptor heap, HeapView view, uint record, ReadOnlySpan<uint> field)
    {
        var dwords = heap.PointerDwordsInRange((ulong)record * view.Stride + view.FieldOffset);
        return dwords == 0 ? 0 : heap.PointeeAddress([field[0], dwords == 1 ? 0 : field[1]]);
    }

    private static int ReadHeapDescriptorAt(SharpEmu.HLE.ICpuMemory memory, ulong address, uint bytes, Span<uint> words)
    {
        var count = checked((int)(bytes / sizeof(uint)));
        return address is not (0 or UnreadableHeapPointer) && memory.TryRead(address, MemoryMarshal.AsBytes(words[..count])) ? count : 0;
    }

    // A scan can read the texels without registering metadata. A pending clear or an unreadable view waits for feedback.
    internal static bool CanScanHeapImage(NativeColorClearPrediction prediction) =>
        prediction is NativeColorClearPrediction.Settled or NativeColorClearPrediction.RegistrationOnly;

    // The end (exclusive) of the run of sorted record indexes that starts at start: every index in it is below records,
    // the run spans at most HeapRunMaxBytes, and no two neighbors are more than HeapRunGapBytes of records apart.
    internal static int HeapRecordRunEnd(ReadOnlySpan<uint> indexes, int start, uint recordBytes, uint records)
    {
        var first = indexes[start];
        var last = first;
        var end = start + 1;
        while (end < indexes.Length)
        {
            var next = indexes[end];
            if (next >= records || (ulong)(next - last) * recordBytes > HeapRunGapBytes + recordBytes ||
                ((ulong)next - first + 1) * recordBytes > HeapRunMaxBytes)
            {
                break;
            }

            last = next;
            end++;
        }

        return end;
    }

    // What revalidation in runs reads and visits. The presenter implements it over its heaps, guest memory and
    // entries (Presenter.HeapRunVisitor); tests implement it over fakes.
    internal interface IHeapRunVisitor
    {
        // The heap as it is now: a resolve may move it.
        BindlessHeapDescriptor Heap(bool sampler);

        bool TryRead(ulong address, Span<byte> destination);

        // The record of the entry at position, read on its own as ReadHeapRecord reads it; the word count.
        int ReadRecord(int position, Span<uint> words);

        // Touches and compares the entry at position, and resolves it again when its words changed; true when it did.
        bool Visit(int position, ReadOnlySpan<uint> words);
    }

    // Visits the entries at positions [from, to) of one heap, whose sorted record indexes are indexes, each with the
    // words of its record. Records are read in runs (HeapRecordRunEnd) into buffer. A visit that resolved ends its run:
    // the next entry starts a new one, read after that resolve, with the heap as the resolve left it. So no entry compares
    // bytes read before an earlier entry's resolve (which may land GPU data or move the heap), and buffer is never read
    // across one (a nested revalidation may reuse it). A run that cannot be read falls back to one read per entry, each
    // right before its visit. Entries the heap cannot hold get no words, as ReadHeapRecord gives them.
    internal static void VisitHeapRuns<T>(ref T visitor, ReadOnlySpan<uint> indexes, int from, int to, bool sampler,
        Span<byte> buffer, Span<uint> scratch) where T : IHeapRunVisitor
    {
        indexes = indexes[..to];
        var start = from;
        while (start < to)
        {
            var heap = visitor.Heap(sampler);
            var bytes = heap.DescriptorBytes;
            if (heap.Base == 0 || indexes[start] >= heap.Records)
            {
                _ = visitor.Visit(start, ReadOnlySpan<uint>.Empty);
                start++;
                continue;
            }

            // The records of a heap are its stride apart; each holds the descriptor in its first bytes.
            var stride = Math.Max(heap.Stride, bytes);
            var end = HeapRecordRunEnd(indexes, start, stride, heap.Records);
            var first = indexes[start];
            var run = buffer[..checked((int)(((ulong)indexes[end - 1] - first) * stride + bytes))];
            if (!visitor.TryRead(heap.Base + (ulong)first * stride, run))
            {
                for (; start < end; start++)
                {
                    _ = visitor.Visit(start, scratch[..visitor.ReadRecord(start, scratch)]);
                }

                continue;
            }

            while (start < end)
            {
                var offset = checked((int)((indexes[start] - first) * stride));
                var resolved = visitor.Visit(start, System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(run.Slice(offset, (int)bytes)));
                start++;
                if (resolved)
                {
                    break;
                }
            }
        }
    }

    private sealed partial class Presenter : IHeapBackingMoves
    {
        private const DescriptorBindingFlags HeapElementFlags =
            DescriptorBindingFlags.UpdateAfterBindBit | DescriptorBindingFlags.PartiallyBoundBit |
            DescriptorBindingFlags.UpdateUnusedWhilePendingBit;

        // Every this many submission ticks idle views are released and the images of call records kept in use (RevalidateHeapEntries).
        private const ulong HeapRevalidationTicks = 16;

        // Set 1 exists on every device that supports it: programs linked with run-time call records read their records
        // through it, and other programs read guest heap records through it.
        bool Gpu.Pipelines.IShaderPipelineHost.RuntimeCallRecordsSupported => _bindlessHeapSupported;

        private static ulong FeedbackBytes => (ulong)BindlessHeap.FeedbackWords * sizeof(uint);

        // What each copy reads back: the mark bitsets and the request flag after them. The element classes and descriptor rows
        // after the flag are the host's own; the request words after them are read back too, by the copy after one that saw the flag.
        private static ulong MarkBytes => ((ulong)BindlessHeap.RequestFlagWord + 1) * sizeof(uint);

        private static ulong RequestOffset => (ulong)BindlessHeap.ImageRequestWordBase * sizeof(uint);

        private static ulong RequestBytes => (ulong)BindlessHeap.RequestWords * sizeof(uint);

        // A copy's readback holds the marks and flag, then the request words, which the descriptors between them do not need.
        private static ulong ReadbackBytes => MarkBytes + RequestBytes;

        private sealed class HeapRequest(in ImageRequest value)
        {
            public readonly ImageRequest Value = value;
        }

        // One record the shaders marked: the words it was resolved from and what set 1 holds for it.
        private sealed class HeapEntry
        {
            public int Slot;
            public uint Index;
            public ulong NativeHandle;
            public uint Descriptor;
            // The heap view whose run holds the element; null for a call record's element.
            public BindlessHeapViewTable.Region? Region;
            public uint[] Words = [];
            public CachedImage? Image;
            public ResourceSlotIdentifier ImageIdentifier;
            // Shared by the elements that resolved alike, so handing it on copies no request. Never changed once set.
            public HeapRequest? Request;
            public bool Resolved;
            // A supported record may still be waiting for its texture to be mapped.
            public ImageNumericClass NumericClass;
            // Made for a record the guest wrote, not for a shader's mark: dropped when the record no longer resolves.
            public bool Written;
            // The image's backing generation when its view was written: an older one names a view of a retired backing.
            public int BackingGeneration;
            // A move of its image's backing reserved the descriptor its next write takes (TryReserveRewrite).
            public bool RewriteReserved;
            // Its image's elements (_heapEntriesByImage) and where it is in them, so it leaves them without a search or a shift.
            public HeapImageEntries? ImageEntries;
            public int ImagePosition;
        }

        // The elements that name one image, and how many of them have Written: a depth pyramid has thousands, none of which the scan made.
        private sealed class HeapImageEntries : List<HeapEntry>
        {
            public int Written;
        }

        private bool _bindlessHeapSupported;
        // A descriptor can be used by a submitted command until its tick completes. The render thread allocates and
        // reserves; a descriptor is released on the thread that completes its tick.
        private sealed class DescriptorSlots(uint capacity)
        {
            private readonly System.Collections.Concurrent.ConcurrentStack<uint> _available = new();
            private uint _next = 1;
            // The released descriptors in _available, each counted after its push: never more than the stack holds.
            private long _released;
            // Descriptors held back for writes that must not fail (TryReserve), not taken or given back yet.
            private long _reserved;
            // Descriptors more than one element holds (Share), with the number of holders beyond the first. Render thread only.
            private readonly Dictionary<uint, int> _sharers = new();

            private long Free => (long)capacity - _next + Interlocked.Read(ref _released);

            // Holds count descriptors back from unreserved allocations; false when fewer are free.
            public bool TryReserve(int count)
            {
                if (Free - _reserved < count)
                {
                    return false;
                }

                _reserved += count;
                return true;
            }

            public void Unreserve(int count) => _reserved -= count;

            // A reserved allocation takes a descriptor TryReserve held back, so it always finds one.
            public uint Allocate(bool reserved = false)
            {
                if (reserved)
                {
                    _reserved--;
                }
                else if (Free <= _reserved)
                {
                    throw Exhausted();
                }

                if (_available.TryPop(out var descriptor))
                {
                    Interlocked.Decrement(ref _released);
                    return descriptor;
                }

                return _next < capacity ? _next++ : throw Exhausted();
            }

            // One more element holds the descriptor; it is released after the last holder lets go (Disown).
            public void Share(uint descriptor) => _sharers[descriptor] = _sharers.GetValueOrDefault(descriptor) + 1;

            // A holder lets go of the descriptor: true when it was the last one, which retires it.
            public bool Disown(uint descriptor)
            {
                if (!_sharers.TryGetValue(descriptor, out var others))
                {
                    return true;
                }

                if (others == 1)
                {
                    _sharers.Remove(descriptor);
                }
                else
                {
                    _sharers[descriptor] = others - 1;
                }

                return false;
            }

            public void Release(uint descriptor)
            {
                _available.Push(descriptor);
                Interlocked.Increment(ref _released);
            }

            private Exception Exhausted() => SubmissionScheduler.Fatal(
                $"The bindless heap has used all {capacity} descriptors ({_reserved} reserved for rewrites of moved images).");
        }

        private DescriptorSlots _imageDescriptors = null!;
        private DescriptorSlots _samplerDescriptors = null!;

        // shaderSampledImageArrayNonUniformIndexing as enabled on the device; it stays enabled when the heap layout is refused.
        private bool _nonUniformSampledImageIndexing;
        private DescriptorSetLayout _heapSetLayout;
        private DescriptorPool _heapPool;
        private DescriptorSet _heapSet;
        // The tick of the last command that bound set 1: an image the heap releases may still be sampled until it completes.
        private ulong _heapLastBoundTick;
        private GpuBuffer? _heapFeedback;
        // Copies of the marks in flight, taken in the order they were started: a record a draw marks is resolved after the
        // next copy that starts behind it completes. With one copy at a time a record marked in a frame waited for the
        // copy started in the next frame, so it read null for two frames.
        private const int HeapFeedbackCopies = 4;
        private const int HeapFeedbackFree = 0, HeapFeedbackPending = 1, HeapFeedbackReady = 2, HeapFeedbackTaking = 3;
        // A copy starts at most this often (wall time): within a frame of the marks, and few barriers.
        private static readonly long HeapFeedbackCopyInterval = System.Diagnostics.Stopwatch.Frequency / 50;
        // Made with the heap (EnsureBindlessHeap); none while the heap has no feedback buffer.
        private GpuBuffer?[]? _heapFeedbackReadbacks;
        private Action?[]? _heapFeedbackCopyCompleted;
        private int[]? _heapFeedbackStates;
        private Queue<int>? _heapFeedbackOrder;
        private long _heapFeedbackStarted;
        // Per copy slot: the copy in flight holds the request words (a shader had raised the request flag before it started).
        private bool[]? _heapFeedbackRequests;
        // A shader raised the request flag; the next copy that starts is to hold the request words.
        private bool _heapRequestsWanted;

        // The records of a view are resolved before the first draw that names it, and a record the guest writes a T# into
        // (a texture it streamed in, usually for a draw that comes soon) before the next frame's first draw that names its
        // view, all before any shader marks them, so no first read is null. Each view in use is compared with its last words
        // once a frame.

        // Render thread: advances where guest memory under the heaps may have changed. Each view's compares
        // remember the epoch they ran at.
        private long _heapMemoryEpoch;
        // Ordered writes to pointees still require a scan, but they leave the pointer table's words alone.
        private long _heapPointerEpoch;
        // The records the heaps views have read reach, as one sorted union of merged spans: a stream write overlaps the
        // union exactly when it overlaps some heap's records, and each test is a binary search however many heaps (whose
        // bases can move every frame) views have named. A command write elsewhere changes no record.
        private SharpEmu.HLE.GpuMemory.SpanSet? _heapSpans;
        private bool _heapSpansDirty;
        private SharpEmu.HLE.GpuMemory.SpanSet? _heapPointeeSpans;
        private List<(ulong Address, uint Size)>? _heapPointeeRanges;
        private bool _heapPointeeSpansDirty;

        // Rescans inside a frame, the records they found rewritten, and scans of a view with bytes on the GPU.
        internal static readonly SharpEmu.HLE.Diagnostics.ThreadCounter HeapRevalidationScans = new(), ChangedHeapRecords = new(), HeapGpuDirtyScans = new();

        internal void NoteHeapMemoryChanged()
        {
            _heapMemoryEpoch++;
            _heapPointerEpoch++;
            // Only the command thread's items tell of the stream's own stores.
            if (_commandThread is null)
            {
                _firstHeapTableStore = HeapTableStores + 1;
                _heapTableStores?.Clear();
            }
        }

        // Render thread: a command write or transfer of the stream landed on these bytes.
        internal void NoteStreamWrite(ulong address, ulong size)
        {
            // A span test takes a size that does not wrap.
            size = Math.Min(size, ulong.MaxValue - address);
            if (size == 0)
            {
                return;
            }

            if (_commandThread is not null) _bufferCache.NoteOwnStore(address, size);
            if (OverlapsHeapRecords(address, size))
            {
                var stores = _heapTableStores ??= [];
                if (stores.Count == MaxHeapTableStores)
                {
                    _firstHeapTableStore += stores.Count;
                    stores.Clear();
                }

                stores.Add(new GuestSpan(address, size));
                NoteHeapMemoryChanged();
                return;
            }

            if (_heapPointeeSpansDirty)
            {
                RebuildHeapPointeeSpans();
            }

            if (_heapPointeeSpans?.Overlaps(address, size) == true)
            {
                _heapMemoryEpoch++;
            }
        }

        private bool OverlapsHeapRecords(ulong address, ulong size)
        {
            if (_heapSpans?.Overlaps(address, size) != true)
            {
                return false;
            }

            // The union may still hold runs that were released or moved. Rebuild it only when a write lands on it.
            if (_heapSpansDirty)
            {
                _heapSpansDirty = false;
                _heapSpans.Clear();
                AddLiveHeapSpans(_heapImageViews);
                AddLiveHeapSpans(_heapSamplerViews);
                return _heapSpans.Overlaps(address, size);
            }

            return true;
        }

        // The guest's tables with what the stream has written: guest memory takes held-back writes later.
        private SharpEmu.HLE.ICpuMemory HeapMemory => HasPendingDumps ? _heldWriteMemory ??= new HeldWriteMemory(this) : _guestMemory;

        private HeldWriteMemory? _heldWriteMemory;

        private sealed class HeldWriteMemory(Presenter presenter) : SharpEmu.HLE.ICpuMemory
        {
            public bool TryRead(ulong address, Span<byte> destination)
            {
                if (!presenter._guestMemory.TryRead(address, destination)) return false;
                presenter._guestPublications.OverlayHeldWrites(address, destination);
                return true;
            }

            public bool TryWrite(ulong address, ReadOnlySpan<byte> source) => false;
        }

        private void RebuildHeapPointeeSpans()
        {
            _heapPointeeSpansDirty = false;
            var spans = _heapPointeeSpans ??= new SharpEmu.HLE.GpuMemory.SpanSet();
            spans.Clear();

            var ranges = _heapPointeeRanges ??= [];
            ranges.Clear();
            foreach (var scan in _heapRecordScans!.Values)
            {
                foreach (var address in scan.Pointees)
                {
                    if (address is not (0 or UnreadableHeapPointer))
                    {
                        ranges.Add((address, scan.Heap.DescriptorBytes));
                    }
                }
            }

            // Inserting in address order keeps fragmented tables from shifting the span set for every new target.
            ranges.Sort(static (left, right) => left.Address.CompareTo(right.Address));
            foreach (var (address, size) in ranges)
            {
                if (!spans.Contains(address, size))
                {
                    spans.Add(address, size);
                }
            }
        }

        private void InvalidateHeapSpans() => _heapSpansDirty = true;

        private void AddLiveHeapSpans(BindlessHeapViewTable views)
        {
            foreach (var region in views.Regions)
                NoteHeapSpan(region.Heap with { Records = region.StreamWriteRecords });
        }

        // Return the raw V# count covered by this span. A packed heap's view key drops that count.
        private uint NoteHeapSpan(BindlessHeapDescriptor heap)
        {
            var start = heap.Base;
            var bytes = (ulong)heap.Records * Math.Max(heap.Stride, heap.DescriptorBytes);
            var wrapped = 0ul;
            if (heap.PointeeOffset is not null)
            {
                // Pointer reads use the dword-aligned V# address and read only complete dwords inside its byte bound.
                start &= DeviceAddressPaging.AddressMask & ~3ul;
                bytes = (heap.Stride == 0 ? heap.Records : (ulong)heap.Records * heap.Stride) & ~3ul;
                var beforeWrap = DeviceAddressPaging.AddressMask + 1 - start;
                if (bytes > beforeWrap)
                {
                    wrapped = Math.Min(bytes - beforeWrap, start);
                    bytes = beforeWrap;
                }
            }

            if (heap.Base == 0 || bytes == 0 || bytes > ulong.MaxValue - start)
            {
                return 0;
            }

            var spans = _heapSpans ??= new SharpEmu.HLE.GpuMemory.SpanSet();
            if (!spans.Contains(start, bytes))
            {
                spans.Add(start, bytes);
            }
            if (wrapped != 0 && !spans.Contains(0, wrapped))
            {
                spans.Add(0, wrapped);
            }
            return heap.Records;
        }

        private sealed class HeapRecordScan
        {
            public (long Frame, long Epoch, BindlessHeapDescriptor Heap, HeapView View)? LastAttempt;
            public BindlessHeapDescriptor Heap;
            public HeapView View;
            public byte[] Words = [];
            public byte[] Scratch = [];
            public ulong[] Pointees = [];
            public long PointerEpoch;
            // For each part of a watched table the CPU-dirty epoch from before its words were read out of clean pages, or -1.
            public long[] Clean = [];
            // The stream's stores into tables, and the emulator's own into guest memory, that Clean has seen.
            public long Stores;
            public long HostWrites;
            // Scans in a row that found records rewritten.
            public int Rewritten = RewrittenScans;
            // The table could not be read as a whole since, so the elements can hold newer words than these.
            public bool Partial;
            // The words of a record that could not be read stand as zeros.
            public bool Unread;

            // The words of a record as the scan has read them, none where a pointer leads nowhere.
            public ReadOnlySpan<uint> RecordWords(uint record) =>
                record >= View.Records || (Heap.PointeeOffset is not null && Pointees[record] is 0 or UnreadableHeapPointer)
                    ? default
                    : MemoryMarshal.Cast<byte, uint>(Words.AsSpan((int)(record * Heap.DescriptorBytes), (int)Heap.DescriptorBytes));
        }

        // Scanning a smaller table costs less than keeping its pages clean.
        private const ulong WatchedHeapBytes = 64 * 1024;
        private const int RewrittenScans = 4;
        // The tracker stamps the stores of the guest by as much. A scan reads a watched table again only where it can have changed: the guest
        // streams a few records of its texture heap at a time, and the GPU can have written next to them.
        private const ulong HeapPartBytes = 64 * 1024;
        // The stream's stores into tables, numbered from the first one kept. A scan from before that one reads its table whole.
        private const int MaxHeapTableStores = 256;
        private List<GuestSpan>? _heapTableStores;
        private long _firstHeapTableStore;

        private long HeapTableStores => _firstHeapTableStore + (_heapTableStores?.Count ?? 0);

        private static int HeapParts(ulong start, ulong reach) => (int)((start + reach - 1) / HeapPartBytes - start / HeapPartBytes) + 1;

        private static GuestSpan HeapPart(ulong start, ulong reach, int part)
        {
            var from = (start / HeapPartBytes + (ulong)part) * HeapPartBytes;
            var first = Math.Max(start, from);
            return new GuestSpan(first, Math.Min(start + reach, from + HeapPartBytes) - first);
        }

        // Takes the epoch from each part of the table that can hold other bytes than the scan has read there. True when there is one.
        private bool FindChangedHeapParts(HeapRecordScan scan, ulong start, ulong reach)
        {
            if (scan.Stores < _firstHeapTableStore)
            {
                Array.Fill(scan.Clean, -1);
            }
            else
            {
                foreach (var store in CollectionsMarshal.AsSpan(_heapTableStores)[(int)(scan.Stores - _firstHeapTableStore)..])
                {
                    if (!RangesOverlap(store, new GuestSpan(start, reach))) continue;
                    var last = (Math.Min(store.End, start + reach) - 1) / HeapPartBytes - start / HeapPartBytes;
                    for (var part = Math.Max(store.Address, start) / HeapPartBytes - start / HeapPartBytes; part <= last; part++) scan.Clean[part] = -1;
                }
            }

            scan.Stores = HeapTableStores;
            // The emulator writes a fill that a dispatch makes into guest memory, for one, and the pages stay clean.
            var hostWrites = _bufferCache.HostWrites.Ordinal;
            var changed = false;
            for (var index = 0; index < scan.Clean.Length; index++)
            {
                var part = HeapPart(start, reach, index);
                if (scan.Clean[index] >= 0 && (!_bufferCache.HistoryTracker.IsUnchangedSince(part.Address, part.Size, scan.Clean[index]) ||
                    _bufferCache.HostWrites.WrittenSince(part.Address, part.Size, scan.HostWrites))) scan.Clean[index] = -1;
                changed |= scan.Clean[index] < 0;
            }

            scan.HostWrites = hostWrites;
            return changed;
        }

        // The records of the parts without an epoch, which are read next, in runs. A part whose pages are clean by now gets its epoch.
        private List<(int First, int End)> TakeChangedHeapParts(HeapRecordScan scan, ulong start, ulong reach, int size)
        {
            var runs = new List<(int First, int End)>();
            var dirtied = _bufferCache.CpuDirtyEpoch;
            for (var index = 0; index < scan.Clean.Length; index++)
            {
                if (scan.Clean[index] >= 0) continue;
                var part = HeapPart(start, reach, index);
                if (!_bufferCache.MayHaveCpuDirtyPages(part.Address, part.Size)) scan.Clean[index] = dirtied;
                // A record can lie across two parts.
                var first = (int)((part.Address - start) / (ulong)size);
                var end = (int)((part.End - start + (ulong)size - 1) / (ulong)size);
                if (runs.Count != 0 && runs[^1].End >= first) runs[^1] = (runs[^1].First, end);
                else runs.Add((first, end));
            }

            return runs;
        }

        // The next record, from this one on, that the scan has read with other words than it held.
        private static int NextRewrittenRecord(ReadOnlySpan<byte> last, ReadOnlySpan<byte> next, int size, ReadOnlySpan<(int First, int End)> runs, int record)
        {
            foreach (var (first, end) in runs)
            {
                if (record >= end) continue;
                var from = Math.Max(record, first);
                var rewritten = from + last[(from * size)..(end * size)].CommonPrefixLength(next[(from * size)..(end * size)]) / size;
                if (rewritten < end) return rewritten;
            }

            return int.MaxValue;
        }

        private Dictionary<BindlessHeapViewTable.Region, HeapRecordScan>? _heapRecordScans;
        private int _heapRequestReports;
        private uint[] _heapMarked = [];
        // Every mark the shaders have set so far (the feedback's marks, kept until a run gives its elements up): an element
        // the record scan made stops being the scan's once a shader has read its record.
        private uint[] _heapShaderMarks = [];
        // The element classes the feedback buffer holds (BindlessHeap.ClassCode).
        private uint[] _heapClasses = [];
        private readonly Dictionary<(int Slot, uint Index), HeapEntry> _heapEntries = new();
        private readonly Dictionary<CachedImage, HeapImageEntries> _heapEntriesByImage = new(ReferenceEqualityComparer.Instance);
        private readonly HashSet<CachedImage> _heapChangedImages = new(ReferenceEqualityComparer.Instance);
        // Images guest threads wrote, for the commands behind the next point where guest memory may have changed for them. The
        // commands before it would upload a texture again at every write of the guest that fills it.
        private readonly HashSet<CachedImage> _heapGuestWrittenImages = new(ReferenceEqualityComparer.Instance);
        private long _heapGuestWritesEpoch;
        private long _heapImageChanges;

        // While it stays the same within a submission, a heap prepared for one draw is ready for the next one too.
        internal (long Memory, long Images) HeapState => (_heapMemoryEpoch, Volatile.Read(ref _heapImageChanges));
        // The image arrays share their elements (a record has one element in each), and so do the two sampler arrays.
        private readonly BindlessHeapViewTable _heapImageViews = new(BindlessHeap.CallRecordFirstIndex);
        private readonly BindlessHeapViewTable _heapSamplerViews = new(BindlessHeap.CallRecordFirstIndex);
        private Action<BindlessHeapViewTable.Region>? _heapRegionReleased;
        // The entries of each view in record order, and when their records were last compared with the guest's.
        private sealed class HeapRegionEntries
        {
            public readonly List<HeapEntry> Order = [];
            public HeapEntry[]? Snapshot;
            public uint[]? Records;
            // When the entries last held the words of their records.
            public ulong ValidatedTick;
            public long ValidatedEpoch;
            // The image cache's collection tick when the view was last read.
            public ulong ReadCollection;
            // The entries made at an epoch from the words their records held right then, which can be ahead of the commands.
            public readonly List<(HeapEntry Entry, long Epoch)> Added = [];
        }

        private readonly Dictionary<BindlessHeapViewTable.Region, HeapRegionEntries> _heapRegionEntries = new(ReferenceEqualityComparer.Instance);
        private ulong _heapRevalidatedTick;
        private object? _heapPreparedFor;
        private byte[]? _heapRunBytes;
        private Sampler _heapNullSampler;
        private Action<CachedImage>? _heapImageChanged;
        private int _heapReports;

        // Called during device setup with the queried features; the layout is made when the device supports the heap.
        private static bool BindlessHeapSupported(in PhysicalDeviceVulkan12Features features, bool nullDescriptor) =>
            nullDescriptor && features.DescriptorIndexing && features.RuntimeDescriptorArray &&
            features.ShaderSampledImageArrayNonUniformIndexing && features.DescriptorBindingSampledImageUpdateAfterBind &&
            features.DescriptorBindingPartiallyBound && features.DescriptorBindingUpdateUnusedWhilePending;

        private uint _heapImageCapacity;
        private uint _heapSamplerCapacity;
        private bool _computeBindingsFitAlongsideHeap;
        private bool _graphicsBindingsFitAlongsideHeap;

        private void CreateBindlessHeapLayout()
        {
            if (!_bindlessHeapSupported)
            {
                return;
            }

            var indexing = new PhysicalDeviceDescriptorIndexingProperties { SType = StructureType.PhysicalDeviceDescriptorIndexingProperties };
            var properties = new PhysicalDeviceProperties2 { SType = StructureType.PhysicalDeviceProperties2, PNext = &indexing };
            _vk.GetPhysicalDeviceProperties2(_physicalDevice, &properties);
            (_heapImageCapacity, _heapSamplerCapacity, _computeBindingsFitAlongsideHeap) = ShaderDescriptorLimits.SizeBindlessHeap(
                ShaderDescriptorLimits.ComputeImageLimits(_shaderDescriptorLimits), indexing,
                (uint)BindlessHeap.ImageKinds.Length * BindlessHeap.Capacity, 2 * BindlessHeap.Capacity);
            ulong images = _heapImageCapacity, samplers = _heapSamplerCapacity;
            _graphicsBindingsFitAlongsideHeap = ShaderDescriptorLimits.FitsAlongsideHeap(
                ShaderDescriptorLimits.GraphicsImageLimits(_shaderDescriptorLimits), indexing, images, samplers, ordinaryStages: 2);
            if (indexing.MaxDescriptorSetUpdateAfterBindSampledImages < images ||
                indexing.MaxPerStageDescriptorUpdateAfterBindSampledImages < images ||
                indexing.MaxDescriptorSetUpdateAfterBindSamplers < samplers ||
                indexing.MaxPerStageDescriptorUpdateAfterBindSamplers < samplers ||
                indexing.MaxPerStageUpdateAfterBindResources < images + samplers + 1)
            {
                Console.Error.WriteLine(
                    $"[LOADER][WARN] The device cannot hold the bindless heap arrays: images={images} " +
                    $"max_images={indexing.MaxDescriptorSetUpdateAfterBindSampledImages} samplers={samplers} " +
                    $"max_samplers={indexing.MaxDescriptorSetUpdateAfterBindSamplers}; programs that read bindless heap records will fail.");
                _bindlessHeapSupported = false;
                return;
            }

            // Every stage a program that reads heap records can run in, the stages of a tessellated pipeline too.
            var stages = ShaderStageFlags.VertexBit | ShaderStageFlags.FragmentBit | ShaderStageFlags.ComputeBit |
                (_supportsMeshShader ? ShaderStageFlags.MeshBitExt : 0) |
                (_supportsTessellation ? ShaderStageFlags.TessellationControlBit | ShaderStageFlags.TessellationEvaluationBit : 0);
            const int count = 3;
            var bindings = stackalloc DescriptorSetLayoutBinding[count];
            var flags = stackalloc DescriptorBindingFlags[count];
            for (var i = 0; i < 2; i++)
            {
                bindings[i] = new DescriptorSetLayoutBinding
                {
                    Binding = i == 0 ? 0u : (uint)BindlessHeap.SamplerSlot,
                    DescriptorType = i == 0 ? DescriptorType.SampledImage : DescriptorType.Sampler,
                    DescriptorCount = (uint)(i == 0 ? images : samplers),
                    StageFlags = stages,
                };
                flags[i] = HeapElementFlags;
            }

            bindings[count - 1] = new DescriptorSetLayoutBinding
            {
                Binding = BindlessHeap.FeedbackBinding,
                DescriptorType = DescriptorType.StorageBuffer,
                DescriptorCount = 1,
                StageFlags = stages,
            };
            flags[count - 1] = 0;
            var bindingFlags = new DescriptorSetLayoutBindingFlagsCreateInfo
            {
                SType = StructureType.DescriptorSetLayoutBindingFlagsCreateInfo,
                BindingCount = (uint)count,
                PBindingFlags = flags,
            };
            var create = new DescriptorSetLayoutCreateInfo
            {
                SType = StructureType.DescriptorSetLayoutCreateInfo,
                PNext = &bindingFlags,
                Flags = DescriptorSetLayoutCreateFlags.UpdateAfterBindPoolBit,
                BindingCount = (uint)count,
                PBindings = bindings,
            };
            Check(_vk.CreateDescriptorSetLayout(_device, &create, null, out _heapSetLayout), "vkCreateDescriptorSetLayout(bindless heap)");
        }

        private DescriptorSetLayout RequireHeapSetLayout() =>
            _heapSetLayout.Handle != 0
                ? _heapSetLayout
                : throw SubmissionScheduler.Fatal(
                    "A program reads bindless heap records, but the device has no bindless heap set.");

        // The set, its null elements and the feedback bitsets, made at the first command that reads the heap.
        private void EnsureBindlessHeap()
        {
            if (_heapSet.Handle != 0)
            {
                return;
            }

            var layout = RequireHeapSetLayout();
            var sizes = stackalloc DescriptorPoolSize[3];
            sizes[0] = new DescriptorPoolSize { Type = DescriptorType.SampledImage, DescriptorCount = _heapImageCapacity };
            sizes[1] = new DescriptorPoolSize { Type = DescriptorType.Sampler, DescriptorCount = _heapSamplerCapacity };
            sizes[2] = new DescriptorPoolSize { Type = DescriptorType.StorageBuffer, DescriptorCount = 1 };
            var poolInfo = new DescriptorPoolCreateInfo
            {
                SType = StructureType.DescriptorPoolCreateInfo,
                Flags = DescriptorPoolCreateFlags.UpdateAfterBindBit,
                MaxSets = 1,
                PoolSizeCount = 3,
                PPoolSizes = sizes,
            };
            Check(_vk.CreateDescriptorPool(_device, &poolInfo, null, out _heapPool), "vkCreateDescriptorPool(bindless heap)");
            var allocate = new DescriptorSetAllocateInfo
            {
                SType = StructureType.DescriptorSetAllocateInfo,
                DescriptorPool = _heapPool,
                DescriptorSetCount = 1,
                PSetLayouts = &layout,
            };
            DescriptorSet set;
            Check(_vk.AllocateDescriptorSets(_device, &allocate, &set), "vkAllocateDescriptorSets(bindless heap)");
            _heapSet = set;
            _imageDescriptors = new DescriptorSlots(sizes[0].DescriptorCount);
            _samplerDescriptors = new DescriptorSlots(sizes[1].DescriptorCount);
            Console.Error.WriteLine(
                $"[LOADER][INFO] Bindless heap: set={BindlessHeap.DescriptorSet} image_descriptors={sizes[0].DescriptorCount} " +
                $"sampler_descriptors={sizes[1].DescriptorCount} view_capacity={BindlessHeap.CallRecordFirstIndex}");
            SetDebugName(ObjectType.DescriptorSet, set.Handle, "SharpEmu bindless heap");

            _heapFeedback = new GpuBuffer(_deviceInfo, _scheduler, GpuBufferUsage.DeviceLocal, 0, GpuBuffer.AllFlags, FeedbackBytes);
            var readbacks = new GpuBuffer?[HeapFeedbackCopies];
            var states = new int[HeapFeedbackCopies];
            var completions = new Action?[HeapFeedbackCopies];
            _heapFeedbackRequests = new bool[HeapFeedbackCopies];
            _heapRequestsWanted = false;
            for (var copy = 0; copy < HeapFeedbackCopies; copy++)
            {
                var slot = copy;
                readbacks[slot] = new GpuBuffer(_deviceInfo, _scheduler, GpuBufferUsage.Download, 0, GpuBuffer.AllFlags, ReadbackBytes);
                completions[slot] = () =>
                {
                    // A callback from a retired heap must not make a replacement slot appear complete.
                    if (ReferenceEquals(_heapFeedbackStates, states))
                        Interlocked.CompareExchange(ref states[slot], HeapFeedbackReady, HeapFeedbackPending);
                };
            }

            _heapFeedbackReadbacks = readbacks;
            _heapFeedbackStates = states;
            _heapFeedbackCopyCompleted = completions;
            _heapFeedbackOrder = new Queue<int>();
            _heapFeedbackStarted = 0;
            _ = BeginBatchedGuestCommands();
            _heapFeedback.Fill(0, FeedbackBytes, 0);
            _heapMarked = new uint[BindlessHeap.MarkWords];
            _heapShaderMarks = new uint[BindlessHeap.MarkWords];
            _heapClasses = new uint[BindlessHeap.ClassWords];
            Span<uint> nullSampler = stackalloc uint[4];
            _heapNullSampler = _samplerStore.GetSampler(new SamplerDescriptorWords(nullSampler), integerView: false);
            _heapImageChanged = image =>
            {
                var guestWrite = image.Registered && SharpEmu.HLE.GuestThreadExecution.IsGuestThread;
                lock (_heapChangedImages)
                {
                    (guestWrite ? _heapGuestWrittenImages : _heapChangedImages).Add(image);
                    if (!guestWrite) _heapImageChanges++;
                }
            };
            if (_imageCache is { } images)
            {
                images.HeapBackingMoves = this;
            }

            _heapRegionReleased = ReleaseHeapRegion;

            // Unresolved records map to zero. Every other slot is written before its index is published.
            var image = new DescriptorImageInfo { ImageLayout = ImageLayout.General };
            var sampler = new DescriptorImageInfo { Sampler = _heapNullSampler };
            var feedback = new DescriptorBufferInfo { Buffer = _heapFeedback.Handle, Range = FeedbackBytes };
            var writes = stackalloc WriteDescriptorSet[3];
            writes[0] = new WriteDescriptorSet
            {
                SType = StructureType.WriteDescriptorSet, DstSet = set, DescriptorCount = 1,
                DescriptorType = DescriptorType.SampledImage, PImageInfo = &image,
            };
            writes[1] = new WriteDescriptorSet
            {
                SType = StructureType.WriteDescriptorSet, DstSet = set, DstBinding = (uint)BindlessHeap.SamplerSlot, DescriptorCount = 1,
                DescriptorType = DescriptorType.Sampler, PImageInfo = &sampler,
            };
            writes[2] = new WriteDescriptorSet
            {
                SType = StructureType.WriteDescriptorSet, DstSet = set, DstBinding = BindlessHeap.FeedbackBinding, DescriptorCount = 1,
                DescriptorType = DescriptorType.StorageBuffer, PBufferInfo = &feedback,
            };
            _vk.UpdateDescriptorSets(_device, 3, writes, 0, null);
        }

        private void DestroyBindlessHeap()
        {
            if (_imageCache is { } images && ReferenceEquals(images.HeapBackingMoves, this))
            {
                images.HeapBackingMoves = null;
            }

            // The image cache disposes every slot after this, the ones the heap holds too. Backings an exchange retired while
            // the heap named them are not slots: they are freed after the current tick, as an exchange without the heap does.
            foreach (var image in _heapEntriesByImage.Keys)
            {
                image.HeapChanged = null;
                image.DeferredErase = null;
                var retired = image.DeferredBackingRelease;
                image.DeferredBackingRelease = null;
                retired?.Invoke();
            }

            _heapEntriesByImage.Clear();
            _heapEntries.Clear();
            _heapRegionEntries.Clear();
            _heapRecordScans?.Clear();
            _heapSpans?.Clear();
            _heapSpansDirty = false;
            _heapPointeeSpans?.Clear();
            _heapPointeeRanges?.Clear();
            _heapPointeeSpansDirty = false;
            _heapImageViews.ReleaseIdle(ulong.MaxValue, ulong.MaxValue, static _ => { });
            _heapSamplerViews.ReleaseIdle(ulong.MaxValue, ulong.MaxValue, static _ => { });
            _callRecordEntries.Clear();
            Array.Clear(_callRecordNext);
            _heapFeedback?.Dispose();
            _heapFeedback = null;
            if (_heapFeedbackReadbacks is { } readbacks)
            {
                foreach (var readback in readbacks)
                {
                    readback?.Dispose();
                }
            }

            _heapFeedbackReadbacks = null;
            _heapFeedbackCopyCompleted = null;
            _heapFeedbackStates = null;
            _heapFeedbackOrder = null;
            _heapLastBoundTick = 0;
            if (_heapPool.Handle != 0)
            {
                _vk.DestroyDescriptorPool(_device, _heapPool, null);
                _heapPool = default;
                _heapSet = default;
            }

            if (_heapSetLayout.Handle != 0)
            {
                _vk.DestroyDescriptorSetLayout(_device, _heapSetLayout, null);
                _heapSetLayout = default;
            }
        }

        // The recording host reuses one preparation object for every draw, so the first stage of each draw that reads set 1
        // forgets the heap prepared for the previous one; otherwise the heap is prepared once and the records later draws
        // mark never get images.
        internal void ForgetHeapPreparation(object preparation)
        {
            if (ReferenceEquals(_heapPreparedFor, preparation))
            {
                _heapPreparedFor = null;
            }
        }

        // A heavy frame can take hundreds of submission ticks. Keep its heap views resident across frames
        // so a once-per-frame pass can read them before the next feedback copy resolves any missing entries.
        private const ulong HeapIdleTicks = 256;
        private const long HeapIdleFrames = 2;

        // Before the images of a draw or dispatch that reads set 1 are found: the records marked since the last look,
        // records rewritten since they were read, and heap images whose contents or layout changed.
        internal void PrepareBindlessHeap(object preparation)
        {
            if (ReferenceEquals(_heapPreparedFor, preparation))
            {
                return;
            }

            _heapPreparedFor = preparation;
            EnsureBindlessHeap();
            PollHeapFeedback();
            if (_scheduler.CurrentTick - _heapRevalidatedTick >= HeapRevalidationTicks)
            {
                RevalidateHeapEntries();
            }

            RefreshChangedHeapImages();
        }

        // The runs of set-1 elements of a stage's heap views, as the stage's shader data (HeapView, two dwords each).
        internal void WriteHeapViews(ReadOnlySpan<BindlessHeapDescriptor> heaps, Span<uint> words)
        {
            EnsureBindlessHeap();
            var tick = _scheduler.CurrentTick;
            var completed = _scheduler.CompletedTick;
            var frame = Volatile.Read(ref _guestFlipVersionSequence);
            for (var index = 0; index < heaps.Length; index++)
            {
                ref readonly var heap = ref heaps[index];
                var table = ViewsOf(heap);
                var region = table.Acquire(heap, tick, completed, _heapRegionReleased!, out var moved, out var grownFrom, frame);
                // A packed heap that outgrew its run gets the elements of the old one at once.
                if (region is not null && grownFrom is not null)
                {
                    CopyHeapEntries(grownFrom, region);
                    // The records keep their words: the grown view compares them, and its new records count as written.
                    if (_heapRecordScans is { } scans && scans.Remove(grownFrom, out var grownScan))
                    {
                        scans[region] = grownScan;
                    }
                }

                HeapRegionEntries? entries = null;
                // Set 1 is updated after bind, but an element a command not yet completed reads must not change under it.
                // A small view the guest rewrote while such commands still read its run gets another run for this command
                // (Fork); the old run keeps its textures for them.
                if (region is { ReadByPending: true } && !moved && region.View.Records <= EagerHeapRecords &&
                    _heapRegionEntries.TryGetValue(region, out entries) && entries.ValidatedTick != tick && entries.ValidatedEpoch != _heapMemoryEpoch)
                {
                    if (!HeapRegionChanged(entries))
                    {
                        (entries.ValidatedTick, entries.ValidatedEpoch) = (tick, _heapMemoryEpoch);
                    }
                    else if (table.Fork(region, tick, completed, _heapRegionReleased!, out _, frame) is { } fork)
                    {
                        // A new run is resolved whole below; one taken over from an idle view is compared as moved.
                        region = fork;
                        moved = true;
                        entries = null;
                    }
                }

                // The records the run reaches, for the stream writes that change them (after a fork: the new run's). A shader can have asked for
                // more than the V# names.
                var reached = region is null || heap.PointeeOffset is not null ? heap : heap with { Records = Math.Max(heap.Records, region.View.Records) };
                if (region is not null && (moved || reached.Records > region.StreamWriteRecords))
                {
                    if (moved)
                    {
                        InvalidateHeapSpans();
                        region.StreamWriteRecords = 0;
                    }
                    region.StreamWriteRecords = Math.Max(region.StreamWriteRecords, NoteHeapSpan(reached));
                }

                var view = region?.View.ForAccess(heap) ?? HeapView.None;
                words[index * (int)HeapView.DwordCount] = view.Word0;
                words[index * (int)HeapView.DwordCount + 1] = view.Word1;
                if (region is null)
                {
                    if (heap.Base != 0 && heap.Records != 0 && _heapReports++ < 16)
                    {
                        Console.Error.WriteLine(
                            $"[GPU][WARN] Bindless heap view has no elements left: heap=0x{heap.Base:X16} records={heap.Records} stride={heap.Stride}; its records read as null.");
                    }
                }
                else
                {
                    // A small access needs its descriptors before its first read, even when a longer V# shares the run.
                    // Resolve just the records this access can name and leave the shared tail to its own users.
                    if (view.Records is > 0 and <= EagerHeapRecords)
                    {
                        ResolveEagerHeapRecords(region, view.Records);
                    }

                    // Only a view some draw reads is compared with the guest's records: an idle view's memory may hold
                    // anything, and is read again when a draw comes back to it. A run that moved to this heap is compared
                    // now: the records that are the same textures at the new address keep their elements.
                    // A sampler view has no frame scan: its held records are compared at each new epoch instead.
                    // The scan reads first, and the elements are compared with what it read. What the guest writes meanwhile differs from that at the next scan.
                    var unknown = !heap.Sampler && ScanWrittenRecords(region, frame);
                    if (entries is not null || _heapRegionEntries.TryGetValue(region, out entries))
                    {
                        if (moved || unknown || (heap.Sampler && entries.ValidatedEpoch != _heapMemoryEpoch))
                        {
                            RevalidateHeapRegion(region, entries);
                        }
                        else
                        {
                            CompareAddedHeapEntries(entries);
                        }

                        if (!heap.Sampler && entries.ReadCollection != _imageCache.CollectionTick)
                        {
                            KeepHeapImages(entries, _imageCache.CollectionTick);
                        }
                    }

                    if (heap.Sampler) ResolveRepeatedHeapSamplers(region);
                }
            }
        }

        // Compares the view's records with the words this scan last saw (once a frame) and resolves each record whose T#
        // changed through the image class of its own type. A new or moved view's existing records are its baseline. True when the elements
        // can hold other words than the scan had, so that they have to be compared themselves.
        private bool ScanWrittenRecords(BindlessHeapViewTable.Region region, long frame)
        {
            var scans = _heapRecordScans ??= new Dictionary<BindlessHeapViewTable.Region, HeapRecordScan>(ReferenceEqualityComparer.Instance);
            if (!scans.TryGetValue(region, out var scan))
            {
                scan = new HeapRecordScan();
                scans.Add(region, scan);
            }

            var heap = region.Heap;
            var view = region.View;
            // A new memory epoch is a new attempt inside the frame too.
            var attempt = (frame, _heapMemoryEpoch, heap, view);
            if (scan.LastAttempt == attempt)
            {
                return false;
            }

            var rescan = scan.LastAttempt is { } previous && previous.Frame == frame && previous.Heap == heap && previous.View == view;
            scan.LastAttempt = attempt;
            var size = (int)heap.DescriptorBytes;
            var records = (int)view.Records;
            if (records == 0 || size == 0)
            {
                return false;
            }

            var bytes = records * size;
            var start = view.DescriptorAddress(heap, 0);
            var reach = (ulong)(records - 1) * view.Stride + (ulong)size;
            ReadOnlySpan<(int First, int End)> runs = [(0, records)];
            if (heap.PointeeOffset is not null || reach < WatchedHeapBytes ||
                !ImageDescription.IsValidRange(new(start, reach)) || !_guestMemory.CanRead(start, reach))
            {
                scan.Clean = [];
            }
            else
            {
                if (scan.Heap != heap || scan.View != view || scan.Clean.Length == 0)
                {
                    scan.Clean = new long[HeapParts(start, reach)];
                    Array.Fill(scan.Clean, -1);
                    (scan.Stores, scan.HostWrites) = (HeapTableStores, _bufferCache.HostWrites.Ordinal);
                }
                else if (!FindChangedHeapParts(scan, start, reach))
                {
                    return false;
                }

                // Bound as a buffer, the table has clean pages until the next store into them. A new table, or one that changes
                // from scan to scan, is not worth it.
                if (scan.Rewritten < RewrittenScans)
                {
                    _ = BeginBatchedGuestCommands();
                    _ = _bufferCache.ObtainBuffer(start, reach, isWritten: false, allowStream: false);
                }

                var changedParts = TakeChangedHeapParts(scan, start, reach, size);
                if (view.Stride == (uint)size) runs = CollectionsMarshal.AsSpan(changedParts);
            }

            if (scan.Scratch.Length != bytes)
            {
                scan.Scratch = new byte[bytes];
            }

            var next = scan.Scratch.AsSpan();
            scan.Unread = false;
            if (heap.PointeeOffset is not null)
            {
                // Only reuse pointers during this frame, with the same view, when ordered writes missed the watched V#.
                var reusePointers = rescan && scan.PointerEpoch == _heapPointerEpoch && region.StreamWriteRecords >= heap.Records;
                scan.PointerEpoch = _heapPointerEpoch;
                if (scan.Pointees.Length != records)
                {
                    Array.Resize(ref scan.Pointees, records);
                    _heapPointeeSpansDirty = true;
                }

                var pointers = ReadOnlySpan<byte>.Empty;
                int runStart = 0, runEnd = 0;
                var lastAddress = 0ul;
                for (var record = 0; record < records; record++)
                {
                    if (!reusePointers && record == runEnd)
                    {
                        runStart = record;
                        pointers = ReadHeapRecordRun(view.DescriptorAddress(heap, 0), view.Stride, (int)BindlessHeapDescriptor.PointerBytes,
                            record, records, out runEnd);
                    }

                    var address = scan.Pointees[record];
                    if (!reusePointers || address == UnreadableHeapPointer)
                    {
                        var current = pointers.IsEmpty
                            ? ReadHeapPointee(HeapMemory, heap, view, (uint)record)
                            : HeapPointeeOf(heap, view, (uint)record, MemoryMarshal.Cast<byte, uint>(pointers.Slice((record - runStart) * (int)view.Stride, (int)BindlessHeapDescriptor.PointerBytes)));
                        if (address != current)
                        {
                            address = scan.Pointees[record] = current;
                            _heapPointeeSpansDirty = true;
                        }
                    }

                    // Watch the address even when its T# is currently unreadable or invalid.
                    var words = next.Slice(record * size, size);
                    if (record != 0 && address == lastAddress)
                    {
                        // One record per object often names the same T# as the record before it.
                        next.Slice((record - 1) * size, size).CopyTo(words);
                        continue;
                    }

                    lastAddress = address;
                    if (ReadHeapDescriptorAt(HeapMemory, address, heap.DescriptorBytes, MemoryMarshal.Cast<byte, uint>(words)) == 0)
                    {
                        words.Clear();
                        scan.Unread |= address is not (0 or UnreadableHeapPointer);
                    }
                }
            }
            else if (view.Stride == (uint)size)
            {
                foreach (var (first, end) in runs)
                {
                    if (!HeapMemory.TryRead(view.DescriptorAddress(heap, (uint)first), next[(first * size)..(end * size)]))
                    {
                        // Some of its records cannot be read: each is read on its own, of a large view once a frame.
                        scan.Clean = [];
                        scan.Partial = true;
                        return !rescan || records <= EagerHeapRecords;
                    }
                }
            }
            else
            {
                var run = ReadOnlySpan<byte>.Empty;
                int runStart = 0, runEnd = 0;
                for (var record = 0; record < records; record++)
                {
                    if (record == runEnd)
                    {
                        runStart = record;
                        run = ReadHeapRecordRun(view.DescriptorAddress(heap, 0), view.Stride, size, record, records, out runEnd);
                    }

                    var words = next.Slice(record * size, size);
                    if (!run.IsEmpty)
                    {
                        run.Slice((record - runStart) * (int)view.Stride, size).CopyTo(words);
                    }
                    else if (ReadHeapDescriptor(HeapMemory, region, (uint)record, MemoryMarshal.Cast<byte, uint>(words)) == 0)
                    {
                        words.Clear();
                        scan.Unread = true;
                    }
                }
            }

            if (heap.PointeeOffset is not null && records > EagerHeapRecords)
            {
                ResolveRepeatedHeapRecords(region, next, size);
            }

            // The records are where they were (same heap address, stride and field) unless the view is new or moved to
            // another heap. A new or moved view of several records takes its current records as the baseline: the records
            // it already holds resolve when a shader marks them, as every heap record did before this scan, so a table
            // of thousands of textures does not create an image for each. A single record's index is known, so it still
            // counts as written. A view that grew or shrank compares the records it shares, and the records it gained
            // count as written (a texture heap grows as the guest streams textures in).
            var unknown = scan.Partial;
            scan.Partial = false;
            if (scan.Words.Length == 0 || scan.Heap.Base != heap.Base || scan.View.Stride != view.Stride ||
                scan.View.FieldOffset != view.FieldOffset || scan.Heap.DescriptorBytes != heap.DescriptorBytes)
            {
                if (records > 1) (scan.Words, scan.Scratch) = (scan.Scratch, scan.Words);
                else scan.Words = new byte[bytes];
                unknown = true;
            }
            else if (scan.Words.Length != bytes)
            {
                var resized = new byte[bytes];
                scan.Words.AsSpan(0, Math.Min(scan.Words.Length, bytes)).CopyTo(resized);
                scan.Words = resized;
            }

            scan.Heap = heap;
            scan.View = view;
            if (rescan)
            {
                HeapRevalidationScans.Increment();
            }

            // The guest's bytes only: a record a transfer or a shader left on the GPU compares as it was before.
            if (RenderPhaseProfile.Enabled && _bufferCache.MayHaveGpuDirtyPages(start, reach) && _bufferCache.HasGpuDirtyBytes(start, reach))
            {
                HeapGpuDirtyScans.Increment();
            }

            var last = scan.Words.AsSpan();
            var changed = NextRewrittenRecord(last, next, size, runs, 0);
            if (changed >= records)
            {
                scan.Rewritten = 0;
                return unknown;
            }

            scan.Rewritten++;

            var slots = region.Slots;
            // The table of a frame can be rewritten whole at its address, too, with one T# in all of its records.
            var batch = BeginHeapBatch();
            try
            {
                for (var record = changed; record < records; record = NextRewrittenRecord(last, next, size, runs, record))
                {
                    var before = last.Slice(record * size, size);
                    var now = next.Slice(record * size, size);
                    if (rescan)
                    {
                        ChangedHeapRecords.Increment();
                    }

                    var words = MemoryMarshal.Cast<byte, uint>(now);
                    var index = view.First + (uint)record;
                    for (var remaining = slots; remaining != 0; remaining &= remaining - 1)
                    {
                        var slot = BitOperations.TrailingZeroCount(remaining);
                        if (_heapEntries.TryGetValue((slot, index), out var entry))
                        {
                            RevalidateHeapEntry(entry, words);
                        }
                    }

                    now.CopyTo(before);
                    ResolveWrittenRecord(region, (uint)record, words);
                }
            }
            finally
            {
                EndHeapBatch(batch);
            }

            return unknown;
        }

        // The bytes of the records [record, end) of a view whose record 0 is at first, from one guest read; empty when they
        // are read one by one: records too far apart, or a run that cannot be read whole.
        private ReadOnlySpan<byte> ReadHeapRecordRun(ulong first, uint stride, int size, int record, int records, out int end)
        {
            end = records;
            // A pointer is read dword by dword from an aligned address (ReadHeapPointee).
            if (!HeapBulkReadsActive || stride - (uint)size > HeapRunGapBytes || ((first | stride) & 3) != 0)
            {
                return default;
            }

            end = Math.Min(records, record + ((int)HeapRunMaxBytes - size) / (int)stride + 1);
            var run = (_heapRunBytes ??= new byte[HeapRunMaxBytes]).AsSpan(0, (end - 1 - record) * (int)stride + size);
            return HeapMemory.TryRead(first + (ulong)record * stride, run) ? run : default;
        }

        private void ResolveWrittenRecord(BindlessHeapViewTable.Region region, uint record, ReadOnlySpan<uint> words)
        {
            var slot = WrittenRecordSlot(words);
            var index = region.View.First + record;
            if (slot < 0 || !region.Holds(index) || _heapEntries.ContainsKey((slot, index)))
            {
                return;
            }

            // An R128 T# is its four words; the rest of the T# is zero.
            var full = new uint[8];
            words[..Math.Min(words.Length, 8)].CopyTo(full);
            if (!ImageDescription.IsValidRange(new GuestSpan(new TextureDescriptorWords(full).BaseAddress, 1)))
            {
                return;
            }

            var numericClass = ResourceMaterializer.HeapImageNumericClass(full, region.Heap.R128);
            if (numericClass == ImageNumericClass.Unsupported || (numericClass != ImageNumericClass.Float && !BindlessHeap.HoldsIntegers(slot)))
            {
                return;
            }

            // Only a T# the image cache can make an image of now: an unfilled record, a texture whose memory is not mapped
            // yet, or words that are not a T# a sample could read (CanMakeImageOf) wait for a shader to mark it as before.
            TextureRequestResolution resolution;
            try
            {
                using (ImageRequestBuilders.RejectInvalidDescriptors())
                {
                    resolution = ImageRequestBuilders.Texture(full, HeapImageShape(slot, numericClass, region.Heap.R128));
                    _ = CachedImage.Configure(_deviceInfo, resolution.Request.Description);
                }
            }
            catch (TextureDescriptorRejectedException)
            {
                return;
            }

            if (!_imageCache.CanMakeImageOf(resolution.Request))
            {
                return;
            }

            _heapMarked[slot * (int)BindlessHeap.FeedbackWordsPerArray + (int)(index >> 5)] |= 1u << (int)(index & 31);
            // A guest store during an earlier lookup may already have changed this record.
            AddHeapEntry(slot, index, region, written: true, full);
            HeapWritten.Increment();
        }

        // Whether only the record scan asked for the element: no shader has marked its record yet. Once one has, the element
        // is the shaders' as any marked one (it is no longer dropped when its record stops resolving).
        private bool IsScanOnly(HeapEntry entry)
        {
            if (!entry.Written)
            {
                return false;
            }

            var word = entry.Slot * (int)BindlessHeap.FeedbackWordsPerArray + (int)(entry.Index >> 5);
            if (word < _heapShaderMarks.Length && (_heapShaderMarks[word] & (1u << (int)(entry.Index & 31))) != 0)
            {
                entry.Written = false;
                if (entry.ImageEntries is { } entries) entries.Written--;
            }

            return entry.Written;
        }

        // A written entry whose record no longer resolves (the guest put another texture's T# there, or unmapped it) is
        // dropped: no shader asked for it, so it would only be read again every revalidation. A shader that reads the
        // record marks it as before.
        private void RemoveWrittenEntry(HeapEntry entry)
        {
            if (!_heapEntries.Remove((entry.Slot, entry.Index)))
            {
                return;
            }

            var previous = DetachHeapEntry(entry);
            if (entry.Region is { } region && _heapRegionEntries.TryGetValue(region, out var entries))
            {
                entries.Order.Remove(entry);
                entries.Snapshot = null;
                entries.Records = null;
            }

            _heapMarked[entry.Slot * (int)BindlessHeap.FeedbackWordsPerArray + (int)(entry.Index >> 5)] &= ~(1u << (int)(entry.Index & 31));
            SettleHeapImage(previous);
        }

        // True when a record of the view's entries no longer holds the words the entry was resolved from.
        private bool HeapRegionChanged(HeapRegionEntries entries)
        {
            Span<uint> words = stackalloc uint[8];
            foreach (var entry in entries.Snapshot ?? [.. entries.Order])
            {
                if (!words[..ReadHeapRecord(entry, words)].SequenceEqual(entry.Words))
                {
                    return true;
                }
            }

            return false;
        }

        // Views of at most this many records are resolved eagerly; larger ones, a title's texture heap
        // of tens of thousands of records, only resolve the records the shaders mark.
        private const uint EagerHeapRecords = 1024;

        // Gives the accessible prefix an entry in each array the shaders have read the run through. A run no shader has
        // read yet waits for its first marks, which name the arrays.
        private void ResolveEagerHeapRecords(BindlessHeapViewTable.Region region, uint records)
        {
            var slots = region.Slots;
            var newSlots = (slots & ~region.ResolvedSlots) != 0;
            if (slots == 0 || (!newSlots && records <= region.ResolvedRecords))
            {
                return;
            }

            var batch = BeginHeapBatch();
            try
            {
                for (var remaining = slots; remaining != 0; remaining &= remaining - 1)
                {
                    var slot = BitOperations.TrailingZeroCount(remaining);
                    for (var record = 0u; record < records; record++)
                    {
                        var index = region.View.First + record;
                        if (_heapEntries.ContainsKey((slot, index)))
                        {
                            continue;
                        }

                        _heapMarked[slot * (int)BindlessHeap.FeedbackWordsPerArray + (int)(index >> 5)] |= 1u << (int)(index & 31);
                        AddHeapEntry(slot, index, region);
                    }
                }
            }
            finally
            {
                EndHeapBatch(batch);
            }

            // The cached prefix must be complete in every resolved slot, including any added by this access.
            region.ResolvedRecords = newSlots ? records : Math.Max(region.ResolvedRecords, records);
            region.ResolvedSlots = slots;
        }

        // Whether every record of the view has an entry in each array the shaders read it through (none before a first mark).
        private static bool HoldsEveryHeapRecord(BindlessHeapViewTable.Region region) =>
            region.Slots == 0 || ((region.Slots & ~region.ResolvedSlots) == 0 && region.View.Records <= region.ResolvedRecords);

        // The samplers of such a table: no frame scan reads them.
        private void ResolveRepeatedHeapSamplers(BindlessHeapViewTable.Region region)
        {
            if (region.Heap.PointeeOffset is null || region.View.Records <= EagerHeapRecords || HoldsEveryHeapRecord(region) || region.Scattered == (region.Heap, _heapMemoryEpoch))
            {
                return;
            }

            var size = (int)region.Heap.DescriptorBytes;
            var descriptors = new byte[region.View.Records * size];
            for (var record = 0; record < region.View.Records; record++)
            {
                var words = MemoryMarshal.Cast<byte, uint>(descriptors.AsSpan(record * size, size));
                if (ReadHeapDescriptor(HeapMemory, region, (uint)record, words) == 0)
                {
                    words.Clear();
                }
            }

            ResolveRepeatedHeapRecords(region, descriptors, size);
            if (!HoldsEveryHeapRecord(region)) region.Scattered = (region.Heap, _heapMemoryEpoch);
        }

        // A longer table whose pointers lead to few descriptors (one record per object, all naming the frame's depth
        // pyramid) needs no more images than a small view, so it is resolved whole too. The guest builds such a table anew
        // each frame, in another run: a record no shader had marked in that run read null for its first frame there.
        private void ResolveRepeatedHeapRecords(BindlessHeapViewTable.Region region, ReadOnlySpan<byte> descriptors, int size)
        {
            var records = region.View.Records;
            if (HoldsEveryHeapRecord(region))
            {
                return;
            }

            var distinct = new HashSet<(UInt128, UInt128)>();
            for (var offset = 0; offset < descriptors.Length; offset += size)
            {
                var words = descriptors.Slice(offset, size);
                distinct.Add((MemoryMarshal.Read<UInt128>(words), size == 32 ? MemoryMarshal.Read<UInt128>(words[16..]) : default));
                if (distinct.Count > EagerHeapRecords)
                {
                    return;
                }
            }

            ResolveEagerHeapRecords(region, records);
        }

        // A heap that grew past its run takes a larger one: the records its shaders read through the old run get their
        // elements in the new run now, so a draw reads them at once instead of null until the next marks come back.
        private void CopyHeapEntries(BindlessHeapViewTable.Region from, BindlessHeapViewTable.Region to)
        {
            if (!_heapRegionEntries.TryGetValue(from, out var entries))
            {
                return;
            }

            foreach (var entry in entries.Order.ToArray())
            {
                var index = to.View.First + (entry.Index - from.View.First);
                if (!to.Holds(index) || _heapEntries.ContainsKey((entry.Slot, index)))
                {
                    continue;
                }

                _heapMarked[entry.Slot * (int)BindlessHeap.FeedbackWordsPerArray + (int)(index >> 5)] |= 1u << (int)(index & 31);
                AddHeapEntry(entry.Slot, index, to, entry.Written);
            }
        }

        private void AddHeapEntry(int slot, uint index, BindlessHeapViewTable.Region region, bool written = false, uint[]? words = null)
        {
            HeapMarked.Increment();
            var entry = new HeapEntry { Slot = slot, Index = index, Region = region, Written = written };
            region.Slots |= 1u << slot;
            _heapEntries[(slot, index)] = entry;
            if (!_heapRegionEntries.TryGetValue(region, out var entries))
            {
                entries = new HeapRegionEntries
                {
                    ValidatedTick = _scheduler.CurrentTick, ValidatedEpoch = _heapMemoryEpoch, ReadCollection = _imageCache.CollectionTick,
                };
                _heapRegionEntries.Add(region, entries);
            }

            var position = entries.Order.Count;
            while (position > 0 && (entries.Order[position - 1].Index > index ||
                       (entries.Order[position - 1].Index == index && entries.Order[position - 1].Slot > slot)))
            {
                position--;
            }

            entries.Order.Insert(position, entry);
            entries.Snapshot = null;
            entries.Records = null;
            if (words is null) entries.Added.Add((entry, _heapMemoryEpoch));
            entry.Words = words ?? ReadHeapRecord(entry);
            ResolveHeapEntryOnce(entry);
        }

        // A view gives its elements up: they read null again, and a later view that takes them starts unmarked.
        private void ReleaseHeapRegion(BindlessHeapViewTable.Region region)
        {
            if (_heapRecordScans?.Remove(region, out var scan) == true && scan.Pointees.Length != 0)
            {
                _heapPointeeSpansDirty = true;
            }
            var sampler = region.Heap.Sampler;
            if (_heapRegionEntries.Remove(region, out var entries))
            {
                foreach (var entry in entries.Order)
                {
                    _heapEntries.Remove((entry.Slot, entry.Index));
                    _heapMarked[entry.Slot * (int)BindlessHeap.FeedbackWordsPerArray + (int)(entry.Index >> 5)] &= ~(1u << (int)(entry.Index & 31));
                    var previous = DetachHeapEntry(entry);
                    if (sampler)
                    {
                        entry.Words = [];
                        WriteHeapSampler(entry);
                    }
                    else
                    {
                        WriteHeapImage(entry, default);
                    }

                    // The view's last element of a retired backing may go here while an element of the new backing stays.
                    SettleHeapImage(previous);
                }
            }

            // The marks of the words the run touches: a neighbor's shader marks its element again when it reads it.
            var firstSlot = sampler ? BindlessHeap.SamplerSlot : 0;
            var endSlot = sampler ? BindlessHeap.ArrayCount : BindlessHeap.ImageKinds.Length;
            var firstWord = region.View.First >> 5;
            var endWord = (region.View.First + region.Length + 31) >> 5;
            _ = BeginBatchedGuestCommands();
            for (var slot = firstSlot; slot < endSlot; slot++)
            {
                _heapFeedback!.Fill(
                    ((ulong)slot * BindlessHeap.FeedbackWordsPerArray + firstWord) * sizeof(uint), (ulong)(endWord - firstWord) * sizeof(uint), 0);
                _heapShaderMarks.AsSpan(slot * (int)BindlessHeap.FeedbackWordsPerArray + (int)firstWord, (int)(endWord - firstWord)).Clear();
            }
            InvalidateHeapSpans();
            // What the shaders asked for through the run's first element is not the next view's to inherit.
            var requestWord = (sampler ? BindlessHeap.SamplerRequestWordBase : BindlessHeap.ImageRequestWordBase) + region.View.First;
            _heapFeedback!.Fill((ulong)requestWord * sizeof(uint), sizeof(uint), 0);
        }

        // Render workers read the heap once the render thread has made it.
        internal bool HasBindlessHeap => _heapSet.Handle != 0;

        private BindlessHeapViewTable ViewsOf(in BindlessHeapDescriptor heap) => heap.Sampler ? _heapSamplerViews : _heapImageViews;

        internal HeapView? ViewOfHeap(in BindlessHeapDescriptor heap) => ViewsOf(heap).ViewOf(heap);

        // For a worker, whose items run later.
        internal HeapView? ReserveHeapView(in BindlessHeapDescriptor heap) => ViewsOf(heap).Reserve(heap, _scheduler.CompletedTick);

        // Before a segment joins: the heap as the items of the segment need it. They hold only where the elements of their
        // views are, since a shader reads a descriptor when it runs. False when that has changed, or when the heap has taken in an image
        // the segment writes without a barrier for it.
        private bool PrepareSliceHeaps(SliceSegment segment)
        {
            PrepareBindlessHeap(segment);
            var heaps = segment.Requests.Heaps;
            Span<uint> words = stackalloc uint[(int)HeapView.DwordCount];
            foreach (var (heap, _) in heaps)
            {
                WriteHeapViews([heap], words);
            }

            // A store of the segment into a heap changes records its items read.
            var epoch = _heapMemoryEpoch;
            foreach (var store in segment.Requests.Stores)
            {
                NoteStreamWrite(store.Address, store.Size);
            }

            // After all of them, because two views can take one run by turns when the table is full.
            return _heapMemoryEpoch == epoch && !segment.Requests.OutsideHeap.Exists(static image => image.HeapChanged is not null) && heaps.TrueForAll(use => HoldsHeapView(use.Heap, use.View));
        }

        // The submission that holds a segment reads the heap, maybe a later one than the join looked at it for.
        private void NoteSliceHeapUse(SliceRequests requests)
        {
            foreach (var (heap, _) in requests.Heaps) NoteHeapUse(heap);
        }

        internal void NoteHeapUse(in BindlessHeapDescriptor heap)
        {
            _heapLastBoundTick = _scheduler.CurrentTick;
            ViewsOf(heap).NoteUse(heap, _heapLastBoundTick);
        }

        // Whether the elements that an item recorded ahead of its turn names are still those of the heap, and all that it can read.
        internal bool HoldsHeapView(in BindlessHeapDescriptor heap, HeapView recorded) => ViewsOf(heap).Holds(heap, recorded);

        public void BindBindlessHeap(CommandBuffer command, PipelineBindPoint bindPoint, PipelineLayout layout)
        {
            var set = _heapSet;
            if (set.Handle == 0)
            {
                throw SubmissionScheduler.Fatal("A program reads bindless heap records before the heap set exists.");
            }

            _vk.CmdBindDescriptorSets(command, bindPoint, layout, BindlessHeap.DescriptorSet, 1, &set, 0, null);
            // A worker's segment counts as a reader when it is submitted (NoteSliceHeapUse).
            if (!SubmissionScheduler.ReadOnlyThread) _heapLastBoundTick = _scheduler.CurrentTick;
        }

        // Takes the marks of the completed copies in the order they started, then starts another copy when a slot is free
        // and the last one started at least HeapFeedbackCopyInterval ago.
        private void PollHeapFeedback()
        {
            if (_heapFeedbackReadbacks is not { } readbacks || _heapFeedbackStates is not { } states || _heapFeedbackOrder is not { } order ||
                _heapFeedbackCopyCompleted is not { } completions)
            {
                return;
            }

            while (order.TryPeek(out var slot) &&
                   Interlocked.CompareExchange(ref states[slot], HeapFeedbackTaking, HeapFeedbackReady) == HeapFeedbackReady)
            {
                var completed = readbacks[slot]!;
                completed.Invalidate(0, MarkBytes);
                // The slot stays taken through consumption, including any reentrant preparation (which neither takes it
                // nor starts a copy into it): no GPU copy may overwrite these mapped words until every marked record
                // has been resolved.
                var feedbackWords = MemoryMarshal.Cast<byte, uint>(completed.Mapped[..(int)MarkBytes]);
                ResolveMarkedRecords(feedbackWords[..(int)BindlessHeap.MarkWords]);
                _heapRequestsWanted |= feedbackWords[(int)BindlessHeap.RequestFlagWord] != 0;
                if (_heapFeedbackRequests![slot])
                {
                    completed.Invalidate(MarkBytes, RequestBytes);
                    ResolveRequestedRecords(MemoryMarshal.Cast<byte, uint>(completed.Mapped.Slice((int)MarkBytes, (int)RequestBytes)));
                }

                order.Dequeue();
                Volatile.Write(ref states[slot], HeapFeedbackFree);
            }

            var now = System.Diagnostics.Stopwatch.GetTimestamp();
            if (now - _heapFeedbackStarted < HeapFeedbackCopyInterval)
            {
                return;
            }

            var free = Array.IndexOf(states, HeapFeedbackFree);
            if (free < 0)
            {
                return;
            }

            _heapFeedbackStarted = now;
            var feedback = _heapFeedback!;
            var readback = readbacks[free]!;
            Volatile.Write(ref states[free], HeapFeedbackPending);
            order.Enqueue(free);
            _ = BeginBatchedGuestCommands();
            readback.CopyFrom(
                _scheduler.Current, feedback, 0, 0, MarkBytes,
                AccessFlags.ShaderWriteBit | AccessFlags.MemoryWriteBit, AccessFlags.None,
                AccessFlags.ShaderReadBit | AccessFlags.ShaderWriteBit | AccessFlags.MemoryReadBit | AccessFlags.MemoryWriteBit,
                AccessFlags.HostReadBit);
            _heapFeedbackRequests![free] = _heapRequestsWanted;
            if (_heapRequestsWanted)
            {
                // The request words go out with this copy and start over after it, with the flag; a shader that reads past
                // its view between the copy and the clear reports again at its next draw.
                _heapRequestsWanted = false;
                readback.CopyFrom(
                    _scheduler.Current, feedback, RequestOffset, MarkBytes, RequestBytes,
                    AccessFlags.ShaderWriteBit | AccessFlags.MemoryWriteBit, AccessFlags.None,
                    AccessFlags.ShaderReadBit | AccessFlags.ShaderWriteBit | AccessFlags.MemoryReadBit | AccessFlags.MemoryWriteBit,
                    AccessFlags.HostReadBit);
                feedback.Fill(RequestOffset, RequestBytes, 0);
                feedback.Fill((ulong)BindlessHeap.RequestFlagWord * sizeof(uint), sizeof(uint), 0);
            }

            _scheduler.QueueCompletionAction(completions[free]!);
        }

        // The records the shaders read past their views (the image views' words, then the sampler views'; each word is
        // indexed by the view's first element). The next draw's view holds them (BindlessHeapViewTable.Request). The words
        // were cleared right after the copy (PollHeapFeedback), so a shader that still reads past the view reports again.
        private void ResolveRequestedRecords(ReadOnlySpan<uint> requests)
        {
            for (var table = 0; table < 2; table++)
            {
                var views = table == 0 ? _heapImageViews : _heapSamplerViews;
                var baseWord = table == 0 ? 0 : (int)BindlessHeap.Capacity;
                foreach (var region in views.Regions)
                {
                    var word = baseWord + (int)region.View.First;
                    if (region.Heap.PointeeOffset is not null || word >= requests.Length || requests[word] == 0)
                    {
                        continue;
                    }

                    views.Request(region.Demand, requests[word]);
                    if (_heapRequestReports++ < 32)
                    {
                        Console.Error.WriteLine(
                            $"[GPU][INFO] Heap view grows on demand: view=0x{region.Demand:X16} heap=0x{region.Heap.Base:X16} records={region.View.Records}->{requests[word]}");
                    }
                }
            }
        }

        private void ResolveMarkedRecords(ReadOnlySpan<uint> marked)
        {
            var count = Math.Min(marked.Length, _heapMarked.Length);
            var shaderMarks = _heapShaderMarks.AsSpan(0, Math.Min(count, _heapShaderMarks.Length));
            var at = 0;
            if (Vector.IsHardwareAccelerated)
            {
                for (; at + Vector<uint>.Count <= shaderMarks.Length; at += Vector<uint>.Count)
                {
                    // Most vectors hold no mark at all, and need nothing of the other arrays.
                    var marks = new Vector<uint>(marked.Slice(at));
                    if (marks != Vector<uint>.Zero) (new Vector<uint>(shaderMarks.Slice(at)) | marks).CopyTo(shaderMarks.Slice(at));
                }
            }

            for (; at < shaderMarks.Length; at++)
            {
                shaderMarks[at] |= marked[at];
            }

            var start = 0;
            if (Vector.IsHardwareAccelerated)
            {
                // Most words hold no new mark: skip a vector of them at a time.
                var width = Vector<uint>.Count;
                var known = _heapMarked.AsSpan(0, count);
                for (; start + width <= count; start += width)
                {
                    var marks = new Vector<uint>(marked.Slice(start, width));
                    if (marks != Vector<uint>.Zero && Vector.AndNot(marks, new Vector<uint>(known.Slice(start, width))) != Vector<uint>.Zero)
                    {
                        ResolveMarkedWords(marked, start, start + width);
                    }
                }
            }

            ResolveMarkedWords(marked, start, count);
        }

        private void ResolveMarkedWords(ReadOnlySpan<uint> marked, int startWord, int endWord)
        {
            for (var word = startWord; word < endWord && word < _heapMarked.Length; word++)
            {
                var fresh = marked[word] & ~_heapMarked[word];
                if (fresh == 0)
                {
                    continue;
                }

                _heapMarked[word] |= fresh;
                var slot = word / (int)BindlessHeap.FeedbackWordsPerArray;
                var first = (uint)(word % (int)BindlessHeap.FeedbackWordsPerArray) * 32;
                while (fresh != 0)
                {
                    var index = first + (uint)BitOperations.TrailingZeroCount(fresh);
                    fresh &= fresh - 1;
                    if (index >= BindlessHeap.CallRecordFirstIndex)
                    {
                        // Call records own these elements; the shader reads a heap record past the heap's range as null.
                        continue;
                    }

                    // An element no view holds was marked before its view gave it up.
                    var sampler = slot >= BindlessHeap.ImageKinds.Length;
                    if ((sampler ? _heapSamplerViews : _heapImageViews).Find(index) is not { } region)
                    {
                        _heapMarked[word] &= ~(1u << (int)(index & 31));
                        continue;
                    }

                    AddHeapEntry(slot, index, region);
                }
            }
        }

        private void RevalidateHeapEntries()
        {
            _heapRevalidatedTick = _scheduler.CurrentTick;
            var frame = Volatile.Read(ref _guestFlipVersionSequence);
            if (_heapRevalidatedTick > HeapIdleTicks && frame > HeapIdleFrames)
            {
                var idleBefore = _heapRevalidatedTick - HeapIdleTicks;
                var idleBeforeFrame = frame - HeapIdleFrames;
                var completed = _scheduler.CompletedTick;
                _heapImageViews.ReleaseIdle(idleBefore, completed, _heapRegionReleased!, idleBeforeFrame);
                _heapSamplerViews.ReleaseIdle(idleBefore, completed, _heapRegionReleased!, idleBeforeFrame);
            }

            // A call record entry is named by its words, which never change; its image stays in use.
            foreach (var entry in _callRecordEntries.Values)
            {
                if (entry.Image is { } image) _imageCache.TouchHeapImage(entry.ImageIdentifier, image);
            }
        }

        // True when the entry's words changed and it was resolved again.
        private bool RevalidateHeapEntry(HeapEntry entry, scoped ReadOnlySpan<uint> words)
        {
            // An R128 T# is its four words; the rest of the T# is zero.
            Span<uint> extended = stackalloc uint[8];
            if (words.Length == 4 && entry.Region is { Heap: { Sampler: false, R128: true } })
            {
                extended.Clear();
                words.CopyTo(extended);
                words = extended;
            }

            if (!words.SequenceEqual(entry.Words))
            {
                entry.Words = words.ToArray();
            }
            else if (entry.Resolved || entry.NumericClass == ImageNumericClass.Unsupported)
            {
                // KeepHeapImages keeps the image in use.
                return false;
            }

            if (entry.Image is { } image) _imageCache.TouchHeapImage(entry.ImageIdentifier, image);
            ResolveHeapEntryOnce(entry);
            return true;
        }

        // The presenter's side of VisitHeapRuns, over the entries of one heap view in record order: the view's
        // descriptors are its heap's records, a stride apart.
        private readonly struct HeapRunVisitor(Presenter owner, HeapEntry[] order, BindlessHeapViewTable.Region region) : IHeapRunVisitor
        {
            public BindlessHeapDescriptor Heap(bool sampler) => region.Descriptors with { Sampler = sampler };

            public bool TryRead(ulong address, Span<byte> destination) => owner.HeapMemory.TryRead(address, destination);

            public int ReadRecord(int position, Span<uint> words) => owner.ReadHeapRecord(order[position], words);

            public bool Visit(int position, ReadOnlySpan<uint> words) => owner.RevalidateHeapEntry(order[position], words);
        }

        // The entries of one view, in record order, compared with the words its scan has just read or, without them, with words read in runs
        // (HeapRecordRunEnd).
        private void RevalidateHeapRegion(BindlessHeapViewTable.Region region, HeapRegionEntries entries)
        {
            (entries.ValidatedTick, entries.ValidatedEpoch) = (_scheduler.CurrentTick, _heapMemoryEpoch);
            entries.Added.Clear();
            // The arrays are replaced, never changed, when the entries change: a nested preparation leaves these intact.
            var order = entries.Snapshot ??= [.. entries.Order];
            var records = entries.Records ??= Array.ConvertAll(order, entry => entry.Index - region.View.First);
            Span<uint> scratch = stackalloc uint[8];
            var batch = BeginHeapBatch();
            try
            {
                var next = 0;
                if (!region.Heap.Sampler && _heapRecordScans!.TryGetValue(region, out var scan) && scan is { Partial: false, Unread: false } &&
                    scan.Heap == region.Heap && scan.View == region.View)
                {
                    var attempt = scan.LastAttempt;
                    while (next < order.Length)
                    {
                        var position = next++;
                        // A resolve can prepare the heap for other work, which can scan the run again, also as another table.
                        if (RevalidateHeapEntry(order[position], scan.RecordWords(records[position])) && scan.LastAttempt != attempt) break;
                    }
                }

                // The records of a pointer view hold where each descriptor is, so each is read on its own.
                if (HeapBulkReadsActive && region.Heap.PointeeOffset is null)
                {
                    var visitor = new HeapRunVisitor(this, order, region);
                    VisitHeapRuns(ref visitor, records, next, order.Length, region.Heap.Sampler, (_heapRunBytes ??= new byte[HeapRunMaxBytes]).AsSpan(), scratch);
                    return;
                }

                // The entries of one record, one per array that holds it, follow each other and compare one read of it, unless
                // one of them resolved.
                var count = 0;
                var read = uint.MaxValue;
                foreach (var entry in order.AsSpan(next))
                {
                    if (entry.Index != read)
                    {
                        count = ReadHeapRecord(entry, scratch);
                        read = entry.Index;
                    }

                    if (RevalidateHeapEntry(entry, scratch[..count]))
                    {
                        read = uint.MaxValue;
                    }
                }
            }
            finally
            {
                EndHeapBatch(batch);
            }
        }

        // Once a frame: the images of a view that is read stay in use, and a T# without an image is looked at again. The records are the
        // scan's (ScanWrittenRecords).
        private void KeepHeapImages(HeapRegionEntries entries, ulong collection)
        {
            // A view the frame before did not read touches them all.
            var turns = entries.ReadCollection + 1 == collection ? GuestImageCache.HeapTouchTurns : 1;
            entries.ReadCollection = collection;
            foreach (var entry in entries.Snapshot ??= [.. entries.Order])
            {
                if (entry.Image is not { } image)
                {
                    if (entry.NumericClass != ImageNumericClass.Unsupported) ResolveHeapEntry(entry);
                }
                else if ((entry.Index + collection) % turns == 0)
                {
                    _imageCache.TouchHeapImage(entry.ImageIdentifier, image);
                }
            }
        }

        // The scan compares a record with what it read last, and the words of a new entry can differ from both.
        private void CompareAddedHeapEntries(HeapRegionEntries entries)
        {
            // They stand in the order of their epochs.
            if (entries.Added.Count == 0 || entries.Added[0].Epoch == _heapMemoryEpoch) return;
            Span<uint> scratch = stackalloc uint[8];
            for (var index = 0; index < entries.Added.Count && entries.Added[index].Epoch != _heapMemoryEpoch; index++)
            {
                var entry = entries.Added[index].Entry;
                if (_heapEntries.TryGetValue((entry.Slot, entry.Index), out var held) && ReferenceEquals(held, entry))
                    RevalidateHeapEntry(entry, scratch[..ReadHeapRecord(entry, scratch)]);
            }

            entries.Added.RemoveAll(added => added.Epoch != _heapMemoryEpoch);
        }

        // The words of the entry's record, or none when its heap has no such record or it cannot be read.
        private uint[] ReadHeapRecord(HeapEntry entry)
        {
            Span<uint> words = stackalloc uint[8];
            return words[..ReadHeapRecord(entry, words)].ToArray();
        }

        // Revalidation compares current words in scratch; only a changed entry needs a new retained array.
        private int ReadHeapRecord(HeapEntry entry, Span<uint> words)
        {
            if (entry.Region is not { } region || !region.Holds(entry.Index))
            {
                return 0;
            }

            var count = ReadHeapDescriptor(HeapMemory, region, entry.Index - region.View.First, words);
            if (count == 0)
            {
                return 0;
            }

            if (region.Heap is { Sampler: false, R128: true })
            {
                // An R128 T# is its four words; the rest of the T# is zero.
                words[count..8].Clear();
                count = 8;
            }

            return count;
        }

        private readonly struct RebindKey(int slot, bool r128, bool scanOnly, uint[] words) : IEquatable<RebindKey>
        {
            private readonly int _slot = slot;
            private readonly bool _r128 = r128;
            private readonly bool _scanOnly = scanOnly;
            private readonly uint[] _words = words;

            public bool Equals(RebindKey other) => _slot == other._slot && _r128 == other._r128 && _scanOnly == other._scanOnly &&
                _words.AsSpan().SequenceEqual(other._words);

            public override bool Equals(object? obj) => obj is RebindKey other && Equals(other);

            public override int GetHashCode()
            {
                var hash = new HashCode();
                hash.Add(_slot);
                hash.Add(_r128);
                hash.Add(_scanOnly);
                foreach (var word in _words) hash.Add(word);
                return hash.ToHashCode();
            }
        }

        // Gives an image element of the same record and array the image and view source resolved to in this refresh, as its
        // own resolution would: the lookup source made is what this one would find. It shares source's descriptor of the view.
        private void ResolveHeapEntryLike(HeapEntry entry, HeapEntry source)
        {
            var keepsClass = entry.Resolved && entry.NumericClass == source.NumericClass;
            var left = entry.ImageEntries;
            var previous = DetachHeapEntry(entry);
            var image = source.Image!;
            entry.Image = image;
            entry.ImageIdentifier = source.ImageIdentifier;
            entry.Request = source.Request;
            entry.Resolved = true;
            entry.NumericClass = source.NumericClass;
            AddImageEntry(source.ImageEntries!, entry);
            HeapResolved.Increment();
            ShareHeapImage(entry, source, keepsClass);
            entry.BackingGeneration = source.BackingGeneration;
            if (left is { Count: 0 } || previous?.DeferredBackingRelease is not null)
            {
                SettleHeapImage(previous);
            }
        }

        // Elements that hold one T# in one array resolve alike: the first one's lookup (with the replacement or copy
        // it makes) is what the others would find, so they take its image and view and share its descriptor.
        // A table's elements often repeat a few T#s (a depth/R32 pair: ~1.5k elements, one T#).
        // A lookup that creates, replaces or removes an image can change what an earlier T# finds, so the
        // results kept before it are dropped.
        private sealed class HeapLookups
        {
            public readonly Dictionary<RebindKey, HeapEntry> ResolvedBy = new();
            public ulong Generation;
            // The image element the last lookup found or made: a run of elements with one T# takes it without hashing.
            public HeapEntry? Last;
            public bool LastR128;
            public bool LastScanOnly;

            public void Clear()
            {
                ResolvedBy.Clear();
                Last = null;
            }

            public void Keep(HeapEntry source, bool r128, bool scanOnly) => (Last, LastR128, LastScanOnly) = (source, r128, scanOnly);
        }

        // The lookups of the batch in progress (BeginHeapBatch).
        private HeapLookups? _heapLookups;

        private void ResolveHeapEntryOnce(HeapEntry entry)
        {
            if (_heapLookups is not { } lookups)
            {
                ResolveHeapEntry(entry);
                return;
            }

            var r128 = entry.Region is { Heap.R128: true };
            var scanOnly = IsScanOnly(entry);
            if (lookups.Last is { } last && last.Slot == entry.Slot && lookups.LastR128 == r128 && lookups.LastScanOnly == scanOnly &&
                IsStillResolved(lookups, last, entry))
            {
                ResolveHeapEntryLike(entry, last);
                return;
            }

            var key = new RebindKey(entry.Slot, r128, scanOnly, entry.Words);
            if (entry.Slot >= BindlessHeap.ImageKinds.Length)
            {
                if (lookups.ResolvedBy.TryGetValue(key, out var held) && held.NativeHandle != 0 && held.Words.AsSpan().SequenceEqual(entry.Words))
                {
                    var info = new DescriptorImageInfo { Sampler = new Sampler(held.NativeHandle) };
                    WriteHeapDescriptor(entry, held.NativeHandle, info, DescriptorType.Sampler, _samplerDescriptors, held.Descriptor);
                    entry.Resolved = true;
                    return;
                }

                ResolveHeapEntry(entry);
                lookups.ResolvedBy[key] = entry;
                return;
            }

            if (lookups.ResolvedBy.TryGetValue(key, out var source) && IsStillResolved(lookups, source, entry))
            {
                lookups.Keep(source, r128, scanOnly);
                ResolveHeapEntryLike(entry, source);
                return;
            }

            ResolveHeapEntry(entry);
            if (lookups.Generation != _imageCache.LookupGeneration)
            {
                lookups.Clear();
                lookups.Generation = _imageCache.LookupGeneration;
            }

            if (entry.Resolved && entry.Image is not null)
            {
                lookups.ResolvedBy[key] = entry;
                lookups.Keep(entry, r128, scanOnly);
            }
        }

        private bool IsStillResolved(HeapLookups lookups, HeapEntry source, HeapEntry entry) =>
            lookups.Generation == _imageCache.LookupGeneration && !ReferenceEquals(source, entry) &&
            source is { Resolved: true, Image: { } image } && source.BackingGeneration == image.BackingGeneration &&
            source.Words.AsSpan().SequenceEqual(entry.Words);

        // Until the matching EndHeapBatch, elements that repeat a T# share its lookup and the new indices are published
        // together. A batch inside another one is part of it.
        private bool BeginHeapBatch()
        {
            if (_heapIndexBatching)
            {
                return false;
            }

            _heapIndexWords ??= [];
            _heapIndexBatching = true;
            _heapLookups = new HeapLookups { Generation = _imageCache.LookupGeneration };
            return true;
        }

        private void EndHeapBatch(bool began)
        {
            if (!began)
            {
                return;
            }

            _heapIndexBatching = false;
            _heapLookups = null;
            try
            {
                PublishHeapIndexBatch(_heapIndexWords!);
            }
            finally
            {
                _heapIndexWords!.Clear();
            }
        }

        // Called before each heap element's image lookup (tests count lookups).
        internal Action? HeapImageLookupForTest;

        private void ResolveHeapEntry(HeapEntry entry)
        {
            var previous = DetachHeapEntry(entry);
            if (entry.Slot >= BindlessHeap.ImageKinds.Length)
            {
                WriteHeapSampler(entry);
            }
            else
            {
                ImageView view = default;
                var generation = 0;
                entry.NumericClass = HeapRecordClass(entry, entry.Words);
                if (entry.NumericClass != ImageNumericClass.Unsupported)
                {
                    view = AcquireHeapImage(entry);
                    generation = entry.Image?.BackingGeneration ?? 0;
                    if (view.Handle != 0) HeapResolved.Increment();
                }
                else
                {
                    HeapUnsupported.Increment();
                }

                WriteHeapImage(entry, view);
                // The element names the new view's backing only once set 1 holds the view: until then it still names the
                // view it held, whose backing stays allocated.
                entry.BackingGeneration = generation;
            }

            // A deleted image is freed once no element of the heap names its view, and a retired backing once no element
            // names a view of it.
            SettleHeapImage(previous);
            // An element only the record scan made that resolves to no image is dropped: no shader asked for it, and a shader
            // that reads the record marks it again.
            if (entry.Written && !entry.Resolved)
            {
                RemoveWrittenEntry(entry);
            }
        }

        // The numeric class of the view an array of this slot holds for the record, or Unsupported when it holds none:
        // every class holds float textures, and the ones with integer forms hold integer textures too. Only a cube T# has a
        // cube view; a shader reads any other record through the 2D-array class.
        private static ImageNumericClass HeapRecordClass(HeapEntry entry, ReadOnlySpan<uint> words)
        {
            if (words.Length == 8 && BindlessHeap.ImageClasses[entry.Slot].Cube && GuestImageFormat.ImageTypeOf(words) != GuestImageFormat.ImageTypeCube)
                return ImageNumericClass.Unsupported;
            var numericClass = words.Length == 8
                ? ResourceMaterializer.HeapImageNumericClass(words, entry.Region is { Heap.R128: true })
                : ImageNumericClass.Unsupported;
            return numericClass == ImageNumericClass.Float || BindlessHeap.HoldsIntegers(entry.Slot) ? numericClass : ImageNumericClass.Unsupported;
        }

        private static ShaderImageShape HeapImageShape(int slot, ImageNumericClass numericClass, bool r128)
        {
            var heapClass = BindlessHeap.ImageClasses[slot];
            var dimension = heapClass.Dimension;
            return new ShaderImageShape(
                Volume: dimension == ImageDimension.Dim3D,
                Arrayed: heapClass.Cube || dimension is ImageDimension.Dim1DArray or ImageDimension.Dim2DArray,
                Cube: heapClass.Cube,
                Storage: false,
                DynamicMip: false,
                NumericClass: numericClass switch
                {
                    ImageNumericClass.Uint => TextureNumericClass.Uint,
                    ImageNumericClass.Sint => TextureNumericClass.Sint,
                    _ => TextureNumericClass.Float,
                },
                OneDimensional: dimension is ImageDimension.Dim1D or ImageDimension.Dim1DArray,
                R128: r128,
                DepthCompare: heapClass.Compare,
                CubeView: heapClass.Cube);
        }

        private static bool IsDepthViewFormat(Format format) =>
            format is Format.D16Unorm or Format.D32Sfloat or Format.D24UnormS8Uint or Format.D32SfloatS8Uint or Format.D16UnormS8Uint;

        private static int _rejectedRecordReported;

        // Finds the record's image the way a draw finds a texture, and leaves it in the general layout the heap reads.
        private ImageView AcquireHeapImage(HeapEntry entry)
        {
            TextureRequestResolution resolution;
            try
            {
                using (ImageRequestBuilders.RejectInvalidDescriptors())
                {
                    resolution = ImageRequestBuilders.Texture(entry.Words,
                        HeapImageShape(entry.Slot, entry.NumericClass, entry.Region is { Heap.R128: true }));
                    _ = CachedImage.Configure(_deviceInfo, resolution.Request.Description);
                }
            }
            catch (TextureDescriptorRejectedException rejection)
            {
                if (!IsScanOnly(entry) && Interlocked.Exchange(ref _rejectedRecordReported, 1) == 0)
                {
                    var words = string.Join(",", entry.Words.Select(static word => word.ToString("X8")));
                    Console.Error.WriteLine($"[GPU][WARN] A shader reads a heap record that describes no texture as null: words={words} reason={rejection.Message}");
                }

                entry.NumericClass = ImageNumericClass.Unsupported;
                HeapRejected.Increment();
                return default;
            }

            var request = resolution.Request;
            // The record of a table may hold no T# the guest uses (a record it has not filled, one whose memory it uses
            // for other data by now, or the T# of a texture it has unloaded): words whose texels are not all mapped
            // (HoldsMappedTexels) are no image for now. The GPU reads a T# only when a shader samples it, and a game
            // samples no texture it has unloaded.
            if (!_imageCache.HoldsMappedTexels(request.Description))
            {
                // A call record can name the texture before the guest maps its backing.
                entry.Request = new HeapRequest(in request);
                var valid = ImageDescription.IsValidRange(request.Description.Data);
                (valid ? HeapUnbacked : HeapInvalid).Increment();
                return default;
            }

            // A record the scan resolved can change to words that are no T# a sample could read; until a shader marks it, the
            // element drops them as the scan does (RevalidateHeapEntry removes it). A marked record's T# is looked up as is.
            if (IsScanOnly(entry) && !_imageCache.CanMakeImageOf(request))
            {
                HeapInvalid.Increment();
                return default;
            }

            // An element only the record scan made (no shader has asked for it) takes an image only when its lookup leaves the
            // images the GPU writes over the record's memory as they are. A lookup of another shape there (a render target's
            // other extent, a compressor's block view of a texture) would replace or copy such an image for a record no shader
            // reads. That record waits for a shader's mark; a texture streamed over another texture still resolves now.
            if (IsScanOnly(entry) && !_imageCache.LookupLeavesGpuWrittenImages(request, resolution.ExactFormat))
            {
                HeapWrittenDeferred.Increment();
                return default;
            }

            _ = BeginBatchedGuestCommands();
            CompleteOverlappingPublications(request.Description.Data.Address, request.Description.Data.Size, includeLabels: false);
            _imageCache.SynchronizeColorMetadata(request);
            _ = BeginBatchedGuestCommands();
            HeapImageLookupForTest?.Invoke();
            var identifier = _imageCache.FindImage(ref request, resolution.ExactFormat);
            resolution = resolution with { Request = request };
            identifier = ImageRequestBuilders.ValidateTextureOwner(_imageCache, identifier, resolution);

            // Even a matching image may alias a buffer the guest now writes. Consuming its clear would give the
            // image ownership of those bytes. Only a shader request can do that, including on a heap refresh.
            if (!IsScanOnly(entry))
            {
                _imageCache.ApplyNativeColorClear(identifier, resolution.Request);
            }
            else if (!CanScanHeapImage(_imageCache.PredictNativeColorClear(identifier, resolution.Request)))
            {
                HeapWrittenDeferred.Increment();
                return default;
            }

            var image = _imageCache.GetImage(identifier);
            var viewDescription = resolution.Request.View;
            // Depth-reference sampling needs a depth view; the view has the numeric class the shader reads the element by.
            if (!image.SupportsViewType(viewDescription) ||
                ViewFormatRules.IsIntegerFormat(viewDescription.Format) != (entry.NumericClass != ImageNumericClass.Float) ||
                (BindlessHeap.ImageClasses[entry.Slot].Compare && !IsDepthViewFormat(viewDescription.Format)))
            {
                HeapViewMismatch.Increment();
                return default;
            }

            var view = _imageCache.AcquireTextureView(identifier, resolution.Request);
            image.Transition(AccessFlags.ShaderReadBit, null, BeginBatchedGuestCommands());
            entry.Image = image;
            entry.ImageIdentifier = identifier;
            entry.Request = new HeapRequest(resolution.Request);
            entry.Resolved = true;
            if (!_heapEntriesByImage.TryGetValue(image, out var entries))
            {
                entries = [];
                _heapEntriesByImage[image] = entries;
                image.HeapChanged = _heapImageChanged;
            }

            AddImageEntry(entries, entry);
            return view;
        }

        private static void AddImageEntry(HeapImageEntries entries, HeapEntry entry)
        {
            if (entry.Written) entries.Written++;
            entry.ImageEntries = entries;
            entry.ImagePosition = entries.Count;
            entries.Add(entry);
        }

        // Takes the entry from its image's elements and returns that image. The caller writes the element's descriptor, then
        // settles the image (SettleHeapImage): nothing the image holds for the heap is released before set 1 stops naming it.
        private CachedImage? DetachHeapEntry(HeapEntry entry)
        {
            var image = entry.Image;
            if (entry.ImageEntries is { } entries)
            {
                // The image's last element takes the place of this one.
                var position = entry.ImagePosition;
                if ((uint)position >= (uint)entries.Count || !ReferenceEquals(entries[position], entry))
                {
                    position = entries.IndexOf(entry);
                }

                if (position >= 0)
                {
                    var last = entries[^1];
                    entries[position] = last;
                    last.ImagePosition = position;
                    entries.RemoveAt(entries.Count - 1);
                    if (entry.Written) entries.Written--;
                }
            }

            entry.Image = null;
            entry.ImageEntries = null;
            entry.ImageIdentifier = default;
            entry.Request = null;
            entry.Resolved = false;
            return image;
        }

        // Runs the held erase of an image deleted while the heap named it once no element names the image, and the held
        // release of a backing an exchange retired once no element names a view of it (the heap reserves its rewrite before
        // an exchange, so an image has at most one such backing). An element of the new backing can come before the last
        // element of the retired one goes (a shader marks a record of another view first), so this runs after every write
        // that takes an element from an image.
        private void SettleHeapImage(CachedImage? image)
        {
            if (image is null || !_heapEntriesByImage.TryGetValue(image, out var entries))
            {
                return;
            }

            Action? released = null;
            if (entries.Count == 0)
            {
                _heapEntriesByImage.Remove(image);
                image.HeapChanged = null;
                released = image.DeferredErase;
                image.DeferredErase = null;
            }

            if (image.DeferredBackingRelease is { } retired && !HoldsRetiredBacking(image, entries))
            {
                image.DeferredBackingRelease = null;
                released += retired;
            }

            // No recorded user of set 1 may still sample the image when it is freed: the guest can rewrite a record
            // (revalidation) while earlier work reading it is pending.
            if (released is not null)
            {
                if (_scheduler.IsTickComplete(_heapLastBoundTick))
                {
                    released();
                }
                else
                {
                    _scheduler.QueueCompletionAction(released);
                }
            }
        }

        // The image cache asks before it exchanges the backing of an image set 1 holds (GuestImageCache.MigrateSystemMemory-
        // Images). The next heap preparation writes every element that names the image again, with a view of the new
        // backing, each into a new descriptor: the old one serves commands already recorded until their tick completes.
        // Those descriptors are reserved here, so the rewrite never runs out halfway; a heap without room for them, or one
        // that has not finished the rewrite of an earlier exchange, postpones the exchange.
        bool IHeapBackingMoves.TryReserveRewrite(CachedImage image)
        {
            if (image.DeferredBackingRelease is not null)
            {
                return false;
            }

            if (!_heapEntriesByImage.TryGetValue(image, out var entries))
            {
                return true;
            }

            var count = 0;
            foreach (var entry in entries)
            {
                count += entry.RewriteReserved ? 0 : 1;
            }

            if (!_imageDescriptors.TryReserve(count))
            {
                return false;
            }

            foreach (var entry in entries)
            {
                entry.RewriteReserved = true;
            }

            return true;
        }

        void IHeapBackingMoves.CancelRewrite(CachedImage image)
        {
            if (!_heapEntriesByImage.TryGetValue(image, out var entries))
            {
                return;
            }

            foreach (var entry in entries)
            {
                if (entry.RewriteReserved)
                {
                    entry.RewriteReserved = false;
                    _imageDescriptors.Unreserve(1);
                }
            }
        }

        private void WriteHeapImage(HeapEntry entry, ImageView view)
        {
            var info = new DescriptorImageInfo { ImageView = view, ImageLayout = ImageLayout.General };
            WriteHeapDescriptor(entry, view.Handle, info, DescriptorType.SampledImage, _imageDescriptors);
            WriteHeapElementClass(entry.Index);
        }

        // Gives the element the view source holds (same array, so same binding) in source's descriptor, which it shares
        // instead of writing its own.
        private void ShareHeapImage(HeapEntry entry, HeapEntry source, bool keepsClass)
        {
            var info = new DescriptorImageInfo { ImageView = new ImageView(source.NativeHandle), ImageLayout = ImageLayout.General };
            WriteHeapDescriptor(entry, source.NativeHandle, info, DescriptorType.SampledImage, _imageDescriptors, source.Descriptor);
            if (!keepsClass) WriteHeapElementClass(entry.Index);
        }

        // Called for each write the queue records into the descriptor rows (tests count them).
        internal Action? HeapIndexPublishForTest;

        // The new indices of the elements one refresh writes again, by row word: the queue gets them together, one write per run
        // of adjacent words, instead of one fill and two barriers per element. No command that reads set 1 is recorded before
        // they are published, so the order against draws is the one the fills had.
        private List<(uint Word, uint Descriptor)>? _heapIndexWords;
        private ulong[]? _heapIndexOrder;
        private bool _heapIndexBatching;

        private void PublishHeapIndexBatch(List<(uint Word, uint Descriptor)> batch)
        {
            if (batch.Count == 0)
            {
                return;
            }

            _ = BeginBatchedGuestCommands();
            // By word, then in the order written: the last write of a word stands. The records of one array come in order already.
            if (_heapIndexOrder is null || _heapIndexOrder.Length < batch.Count) _heapIndexOrder = new ulong[BitOperations.RoundUpToPowerOf2((uint)batch.Count)];
            var order = _heapIndexOrder.AsSpan(0, batch.Count);
            var ordered = true;
            for (var index = 0; index < order.Length; index++)
            {
                order[index] = (ulong)batch[index].Word << 32 | (uint)index;
                ordered &= index == 0 || order[index] > order[index - 1];
            }

            if (!ordered) order.Sort();
            var run = new List<uint>(batch.Count);
            var first = 0u;
            for (var index = 0; index < order.Length; index++)
            {
                var (word, descriptor) = batch[(int)(uint)order[index]];
                if (index + 1 < order.Length && (uint)(order[index + 1] >> 32) == word)
                {
                    continue;
                }

                if (run.Count != 0 && word != first + (uint)run.Count)
                {
                    HeapIndexPublishForTest?.Invoke();
                    _heapFeedback!.Update((ulong)first * sizeof(uint), CollectionsMarshal.AsSpan(run));
                    run.Clear();
                }

                if (run.Count == 0)
                {
                    first = word;
                }

                run.Add(descriptor);
            }

            HeapIndexPublishForTest?.Invoke();
            _heapFeedback!.Update((ulong)first * sizeof(uint), CollectionsMarshal.AsSpan(run));
        }

        // A descriptor is written once, for one view, and never again while an element holds it: an element that takes another
        // view takes another descriptor, and the old one is released after the commands recorded so far, once no element
        // holds it (elements of one view can share it, DescriptorSlots.Share).
        private void WriteHeapDescriptor(HeapEntry entry, ulong handle, DescriptorImageInfo info, DescriptorType type, DescriptorSlots slots,
            uint shared = 0)
        {
            // The next write of an element whose image's backing moved takes the descriptor reserved for it, or gives it back.
            var reserved = entry.RewriteReserved;
            entry.RewriteReserved = false;
            if (reserved && (handle == 0 || entry.NativeHandle == handle || shared != 0))
            {
                slots.Unreserve(1);
                reserved = false;
            }

            if (entry.NativeHandle == handle)
            {
                return;
            }
            uint descriptor = 0;
            if (shared != 0)
            {
                slots.Share(shared);
                descriptor = shared;
            }
            else if (handle != 0)
            {
                descriptor = slots.Allocate(reserved);
                var write = new WriteDescriptorSet
                {
                    SType = StructureType.WriteDescriptorSet,
                    DstSet = _heapSet,
                    DstBinding = BindlessHeap.DescriptorBinding(entry.Slot),
                    DstArrayElement = descriptor,
                    DescriptorCount = 1,
                    DescriptorType = type,
                    PImageInfo = &info,
                };
                _vk.UpdateDescriptorSets(_device, 1, &write, 0, null);
            }

            // The queue publishes the new index after earlier draws using the old descriptor.
            var word = BindlessHeap.DescriptorRow(entry.Slot) + entry.Index;
            if (_heapIndexBatching)
            {
                _heapIndexWords!.Add((word, descriptor));
            }
            else
            {
                _ = BeginBatchedGuestCommands();
                HeapIndexPublishForTest?.Invoke();
                _heapFeedback!.Fill((ulong)word * sizeof(uint), sizeof(uint), descriptor);
            }

            var previous = entry.Descriptor;
            if (previous != 0 && slots.Disown(previous))
            {
                _bufferCache.QueueResourceRetirement(() => slots.Release(previous));
            }
            entry.Descriptor = descriptor;
            entry.NativeHandle = handle;
        }

        // The numeric class of the element at index, for the shaders: that of the integer view an array holds there (the
        // arrays hold views of one record at an index), or float.
        private void WriteHeapElementClass(uint index)
        {
            var code = 0u;
            for (var slot = 0; slot < BindlessHeap.ImageKinds.Length && code == 0; slot++)
            {
                // Every element is marked (_heapMarked), and the classes that hold no integer view have the float code.
                if (BindlessHeap.HoldsIntegers(slot) &&
                    (_heapMarked[slot * (int)BindlessHeap.FeedbackWordsPerArray + (int)(index >> 5)] & (1u << (int)(index & 31))) != 0 &&
                    _heapEntries.TryGetValue((slot, index), out var entry) && entry.Resolved)
                {
                    code = BindlessHeap.ClassCode(entry.NumericClass);
                }
            }

            var word = (int)(index >> (int)BindlessHeap.ClassWordShift);
            var shift = (int)((index & (BindlessHeap.ClassesPerWord - 1)) * BindlessHeap.ClassBits);
            var classes = (_heapClasses[word] & ~(BindlessHeap.ClassMask << shift)) | (code << shift);
            if (classes == _heapClasses[word])
            {
                return;
            }

            _heapClasses[word] = classes;
            _ = BeginBatchedGuestCommands();
            _heapFeedback!.Fill((BindlessHeap.ClassWordBase + (ulong)word) * sizeof(uint), sizeof(uint), classes);
        }

        private static bool IsUninitializedHeapSampler(ReadOnlySpan<uint> words) => words is [0xFEFEFEFE, 0xFEFEFEFE, ..];

        private void WriteHeapSampler(HeapEntry entry)
        {
            var sampler = _heapNullSampler;
            if (entry.Words.Length == 4 && !IsUninitializedHeapSampler(entry.Words))
            {
                Span<uint> native = stackalloc uint[4] { entry.Words[0], entry.Words[1], entry.Words[2], entry.Words[3] };
                if (entry.Slot != BindlessHeap.CompareSamplerSlot)
                {
                    native[0] &= ~(0x7u << 12);
                }

                sampler = _samplerStore.GetSampler(new SamplerDescriptorWords(native), integerView: false,
                    depthCompare: entry.Slot == BindlessHeap.CompareSamplerSlot);
                entry.Resolved = true;
            }

            var info = new DescriptorImageInfo { Sampler = sampler };
            WriteHeapDescriptor(entry, sampler.Handle == _heapNullSampler.Handle ? 0 : sampler.Handle, info, DescriptorType.Sampler, _samplerDescriptors);
        }

        // Heap images whose contents, layout or registration changed: a replaced image is found again, a CPU-written one
        // is uploaded again, and each goes back to the general layout. A target of the draw being prepared waits.
        private void RefreshChangedHeapImages()
        {
            CachedImage[] changed;
            lock (_heapChangedImages)
            {
                if (_heapGuestWritesEpoch != _heapMemoryEpoch)
                {
                    _heapGuestWritesEpoch = _heapMemoryEpoch;
                    _heapChangedImages.UnionWith(_heapGuestWrittenImages);
                    _heapGuestWrittenImages.Clear();
                }

                if (_heapChangedImages.Count == 0)
                {
                    return;
                }

                changed = [.. _heapChangedImages];
                _heapChangedImages.Clear();
            }

            var batch = BeginHeapBatch();
            try
            {
                RefreshHeapImages(changed);
            }
            finally
            {
                EndHeapBatch(batch);
            }
        }

        private void RefreshHeapImages(CachedImage[] changed)
        {
            List<CachedImage>? waiting = null;
            foreach (var image in changed)
            {
                if (!_heapEntriesByImage.TryGetValue(image, out var entries) || entries.Count == 0)
                {
                    continue;
                }

                // An element only the record scan made is found again instead of keeping its image: the record may name memory
                // a GPU producer now writes as another image, which the scan's copy of guest memory would show stale. A target of
                // the draw being prepared waits, as below.
                var scanOnly = false;
                if (entries.Written != 0)
                {
                    foreach (var entry in entries)
                    {
                        scanOnly |= IsScanOnly(entry);
                    }
                }

                if (scanOnly && !image.Binding.IsTarget)
                {
                    Rebind(entries, unmarkedOnly: true);
                    if (!_heapEntriesByImage.TryGetValue(image, out entries) || entries.Count == 0)
                    {
                        continue;
                    }
                }

                var first = entries[0];
                if (!image.Registered || image.DepthOwner.IsValid || image.Binding.NeedsRebind || HoldsRetiredBacking(image, entries) ||
                    !_imageCache.HoldsHeapImage(first.ImageIdentifier, image))
                {
                    Rebind(entries, unmarkedOnly: false);
                    continue;
                }

                void Rebind(List<HeapEntry> held, bool unmarkedOnly)
                {
                    if (held.Count == 1)
                    {
                        ResolveHeapEntry(held[0]);
                        return;
                    }

                    // An element that named a view of a retired backing takes a view of the new backing in the descriptor
                    // the exchange reserved; the write of the last such element releases the retired backing.
                    // Results of this image's elements only: an earlier one may name an image that itself waits here.
                    _heapLookups!.Clear();
                    foreach (var entry in held.ToArray())
                    {
                        if (unmarkedOnly && !IsScanOnly(entry)) continue;
                        ResolveHeapEntryOnce(entry);
                    }
                }

                // A read of a kept target pair's memory sees the target the GPU wrote last: an element that can view that one as
                // it is resolves again to it (GuestImageCache.ReadsNewerKeptAlias).
                if (image.KeptAlias is not null)
                {
                    foreach (var entry in entries.ToArray())
                    {
                        if (GuestImageCache.ReadsNewerKeptAlias(image, entry.Request!.Value.View.Format))
                        {
                            ResolveHeapEntry(entry);
                        }
                    }

                    if (!_heapEntriesByImage.TryGetValue(image, out entries) || entries.Count == 0)
                    {
                        continue;
                    }

                    first = entries[0];
                }

                if (image.Binding.IsTarget)
                {
                    (waiting ??= []).Add(image);
                    continue;
                }

                if (image.IsCpuDirty)
                {
                    _ = _imageCache.AcquireTextureView(first.ImageIdentifier, first.Request!.Value);
                }

                image.Transition(AccessFlags.ShaderReadBit, null, BeginBatchedGuestCommands());
            }

            if (waiting is not null)
            {
                lock (_heapChangedImages)
                {
                    foreach (var image in waiting)
                    {
                        _heapChangedImages.Add(image);
                    }
                }
            }
        }

        // Whether an element names a view the image made before an exchange of its backing (VRAM migration): that view
        // belongs to the retired backing, which is freed once no element names it.
        private static bool HoldsRetiredBacking(CachedImage image, List<HeapEntry> entries)
        {
            // Its first backing still.
            if (image.BackingGeneration == 0) return false;
            foreach (var entry in entries)
            {
                if (entry.BackingGeneration != image.BackingGeneration)
                {
                    return true;
                }
            }

            return false;
        }
    }
}
