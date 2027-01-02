// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.Libs.VideoOut;

using System.Buffers;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SharpEmu.HLE.Diagnostics;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Agc;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Direct;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.Libs.Gpu.Vulkan;
using SharpEmu.ShaderCompiler.Resources;
using Silk.NET.Vulkan;
using VkBuffer = Silk.NET.Vulkan.Buffer;

// Thrown by a recording thread when an item needs a cache mutation only the render thread may make in
// stream order; the slice ends before the item and the render thread records it itself.
internal sealed class SerialRequiredException(string reason, bool resumable = false, long restAfter = 0, bool beginsSegment = false) : Exception(reason)
{
    public bool Resumable => resumable;

    public long RestAfter => restAfter;

    // Only what stands in front of the item in its segment keeps it out: the worker records it as the first one of the next segment.
    public bool BeginsSegment => beginsSegment;
}

internal static unsafe partial class VulkanVideoPresenter
{
    private static readonly ThreadCounter _slicesRecorded = new();
    private static readonly ThreadCounter _segmentsRecorded = new();
    private static readonly ThreadCounter _usesShared = new();
    private static readonly ThreadCounter _nativeColorRechecksFailed = new();
    private static readonly ThreadCounter _segmentsEmpty = new();
    private static readonly ThreadCounter _slicesSerial = new();
    private static readonly ThreadCounter _slicesInvalid = new();
    private static readonly string[] SegmentRefusalNames =
        ["mapping", "word_copies", "frontend", "images", "buffers", "native_uses", "deferred", "depth_clears", "native_entries", "stores", "pending_metadata", "dcc_descriptions", "heap_views", "merged_in_join"];
    private static readonly ThreadCounter[] _segmentRefusals = [.. SegmentRefusalNames.Select(static _ => new ThreadCounter())];
    private static readonly ThreadCounter _segmentsKeptAcrossMaps = new();
    private static readonly ThreadCounter _frontendTexturesStale = new();

    internal enum RenderReadSource
    {
        Wait,
        Operand,
        Memory,
        Word,
    }

    internal static class RoundTripTotals
    {
        public const int ReadKinds = 8;
        public static long FlipCount;
        public static long FlipTicks;
        public static long ReadCount;
        public static long ReadTicks;
        public static readonly long[] KindCounts = new long[ReadKinds];
        public static readonly long[] KindTicks = new long[ReadKinds];
        private static long _slowestTicks;
        private static long _slowestAddress;
        private static int _slowestKind;
        private static string _slowestSite = "";

        public static string KindName(int kind) => ((RenderReadSource)(kind / 2)).ToString().ToLowerInvariant() + (kind % 2 == 0 ? "/publication" : "/gpu_dirty");

        public static void NoteRead(int kind, long ticks, ulong address, string site)
        {
            Interlocked.Increment(ref KindCounts[kind]);
            Interlocked.Add(ref KindTicks[kind], ticks);
            var slowest = Volatile.Read(ref _slowestTicks);
            while (ticks > slowest)
            {
                var previous = Interlocked.CompareExchange(ref _slowestTicks, ticks, slowest);
                if (previous == slowest)
                {
                    Volatile.Write(ref _slowestAddress, (long)address);
                    Volatile.Write(ref _slowestKind, kind);
                    Volatile.Write(ref _slowestSite, site);
                    break;
                }

                slowest = previous;
            }
        }

        public static (long Ticks, ulong Address, int Kind, string Site) TakeSlowest()
        {
            var address = (ulong)Volatile.Read(ref _slowestAddress);
            var kind = Volatile.Read(ref _slowestKind);
            var site = Volatile.Read(ref _slowestSite);
            return (Interlocked.Exchange(ref _slowestTicks, 0), address, kind, site);
        }
    }
    private static readonly ThreadCounter _sliceItems = new();
    private static readonly ThreadCounter _serialItems = new();
    private static readonly ThreadCounter _sliceWaitTicks = new();
    private static readonly ThreadCounter _slicesStolen = new();
    private static readonly ThreadCounter _stolenItems = new();
    private static readonly ThreadCounter _restChunks = new();
    private static readonly ThreadCounter _restItems = new();
    private static readonly ThreadCounter _workerBusyTicks = new();
    private static readonly ThreadCounter _workerItems = new();
    private static readonly ThreadCounter _inlineTicks = new();
    private static readonly ThreadCounter _joinTicks = new();
    private static readonly ThreadCounter _validateTicks = new();
    private static readonly ThreadCounter _prologueTicks = new();
    private static readonly ThreadCounter[] _stolenByOrigin = NewThreadCounters(3);
    private static readonly ThreadCounter[] _invalidByOrigin = NewThreadCounters(3);
    private static readonly ThreadCounter _invalidItems = new();
    private static readonly ThreadCounter _restsPromoted = new();
    private static readonly ThreadCounter _nativeClearsFollowed = new();
    private static readonly ThreadCounter _nativeClearsInFront = new();
    private static readonly ThreadCounter[] _waitByOrigin = NewThreadCounters(3);
    private static readonly ThreadCounter[] _stolenByAge = NewThreadCounters(3);
    private static readonly ThreadCounter[] _tailByProducer = NewThreadCounters(5);
    private static readonly ConcurrentDictionary<string, long[]> _roundTrips = new();
    private static readonly ThreadCounter _relayInWait = new();
    private static readonly ThreadCounter _relayInWaitTicks = new();
    private static readonly ThreadCounter _validatePublicationsSkipped = new();
    private static readonly ThreadCounter _validateBuffersSkipped = new();
    private static readonly ThreadCounter _validateDeferredSkipped = new();
    private static readonly ThreadCounter _validateImageTicks = new();
    private static readonly ThreadCounter _validateBufferTicks = new();
    private static readonly ThreadCounter _validateDeferredTicks = new();
    private static readonly ThreadCounter _streamCopies = new();
    private static readonly ThreadCounter _streamFallbacks = new();
    private static readonly ThreadCounter _sliceStores = new();
    private static readonly ThreadCounter _sliceStoreUpdates = new();
    private static readonly ThreadCounter _sliceStoreRuns = new();
    private static readonly ConcurrentDictionary<string, StrongBox<long>> _serialReasons = new();
    private static int _gc0;
    private static int _gc1;
    private static int _gc2;
    private static long _allocated;
    private static TimeSpan _gcPaused;
    private static long _renderAllocated;
    private static readonly ThreadCounter _workerAllocated = new();

    private static string TakeSegmentRefusals() =>
        string.Join(',', SegmentRefusalNames.Select(static (name, index) => FormattableString.Invariant($"{name}:{_segmentRefusals[index].Take()}")));

    internal static string TakeSliceReport() =>
        FormattableString.Invariant($"[PERF][SLICES] slices={_slicesRecorded.Take()} segments={_segmentsRecorded.Take()} empty={_segmentsEmpty.Take()} uses_shared={_usesShared.Take()} attachments_kept={RecordingHost.TakeAttachmentsKept()} worker_queries={RecordingHost.TakeWorkerQueries()} native_rechecks_failed={_nativeColorRechecksFailed.Take()} ") +
        SharpEmu.Libs.Gpu.Rendering.RenderRecorder.TakeInPlaceReport() + FormattableString.Invariant($" textures_kept={RecordingHost.TakeTexturesKept()} ") + RecordingHost.TakeTableReport() + TakeHeapReport() +
        FormattableString.Invariant($"bda_sweeps={Interlocked.Exchange(ref GuestBufferCache.BdaSweeps, 0)}/skipped:{Interlocked.Exchange(ref GuestBufferCache.BdaSweepsSkipped, 0)}/bounded:{Interlocked.Exchange(ref GuestBufferCache.BdaBoundedPreparations, 0)}/touches:{Interlocked.Exchange(ref GuestBufferCache.BdaTouches, 0)} gpu_memory_owners={Interlocked.Exchange(ref GuestBufferCache.CoverageOwners, 0)} bda_faults=guest:{Interlocked.Exchange(ref BdaFaultProcessor.FaultsOnGuestMemory, 0)},unmapped:{Interlocked.Exchange(ref BdaFaultProcessor.FaultsOffGuestMemory, 0)} bda_writes=pages:{Interlocked.Exchange(ref BdaFaultProcessor.DeviceAddressWritePages, 0)},ranges:{Interlocked.Exchange(ref GuestBufferCache.DeviceAddressWriteRanges, 0)},deferred:{Interlocked.Exchange(ref GuestBufferCache.RetirementsDeferredForWriteScan, 0)} heap_table_replans={Interlocked.Exchange(ref SharpEmu.Libs.Gpu.Pipelines.ShaderProgramCache.HeapRecordTableReplans, 0)} retired_buffers={Interlocked.Exchange(ref GuestBufferCache.RetiredBuffers, 0)} {GuestFramePacer.TakeReport()} ") + GuestBufferCache.TakeHeldSliceUseReport() + " " +
        FormattableString.Invariant($"serial_cuts={_slicesSerial.Take()} invalid={_slicesInvalid.Take()} invalid_reasons={TakeSegmentRefusals()} ") +
        FormattableString.Invariant($"invalid_origin=ahead:{_invalidByOrigin[0].Take()},tail:{_invalidByOrigin[1].Take()},rest:{_invalidByOrigin[2].Take()} invalid_items={_invalidItems.Take()} rests_promoted={_restsPromoted.Take()} native_clears_followed={_nativeClearsFollowed.Take()} native_clears_in_front={_nativeClearsInFront.Take()} ") +
        FormattableString.Invariant($"{GuestBufferCache.TakeMirrorReport()} kept_across_maps={_segmentsKeptAcrossMaps.Take()} frontend_textures_stale={_frontendTexturesStale.Take()} ") +
        FormattableString.Invariant($"slice_items={_sliceItems.Take()} serial_items={_serialItems.Take()} join_wait_ms={_sliceWaitTicks.Take() * 1000.0 / System.Diagnostics.Stopwatch.Frequency:F1} ") +
        FormattableString.Invariant($"image_barriers={ImageAccessState.Barriers.Take()}/elided:{ImageAccessState.BarriersElided.Take()} ") +
        FormattableString.Invariant($"relay_in_wait={_relayInWait.Take()}/{_relayInWaitTicks.Take() * 1000.0 / System.Diagnostics.Stopwatch.Frequency:F1}ms ") +
        FormattableString.Invariant($"stream_copies={_streamCopies.Take()} stream_fallbacks={_streamFallbacks.Take()} slice_stores={_sliceStores.Take()}/gpu:{_sliceStoreUpdates.Take()}/runs:{_sliceStoreRuns.Take()} ") +
        FormattableString.Invariant($"worker_busy_ms={_workerBusyTicks.Take() * 1000.0 / System.Diagnostics.Stopwatch.Frequency:F1} worker_items={_workerItems.Take()} inline_ms={_inlineTicks.Take() * 1000.0 / System.Diagnostics.Stopwatch.Frequency:F1} ") +
        FormattableString.Invariant($"join_ms={Ticks(_joinTicks):F1} validate_ms={Ticks(_validateTicks):F1} ") +
        FormattableString.Invariant($"validate_kind_ms=images:{Ticks(_validateImageTicks):F1},buffers:{Ticks(_validateBufferTicks):F1},deferred:{Ticks(_validateDeferredTicks):F1} validate_skipped=publications:{_validatePublicationsSkipped.Take()},buffers:{_validateBuffersSkipped.Take()},deferred:{_validateDeferredSkipped.Take()} arena_reads_compared={Presenter.ArenaReadsCompared} ") +
        FormattableString.Invariant($"prologue_ms={Ticks(_prologueTicks):F1} stolen_origin=ahead:{_stolenByOrigin[0].Take()},tail:{_stolenByOrigin[1].Take()},rest:{_stolenByOrigin[2].Take()} ") +
        FormattableString.Invariant($"stolen_age=lt100us:{_stolenByAge[0].Take()},lt1ms:{_stolenByAge[1].Take()},ge1ms:{_stolenByAge[2].Take()} ") +
        FormattableString.Invariant($"wait_origin_ms=ahead:{Ticks(_waitByOrigin[0]):F1},tail:{Ticks(_waitByOrigin[1]):F1},rest:{Ticks(_waitByOrigin[2]):F1} ") +
        FormattableString.Invariant($"stolen={_slicesStolen.Take()} stolen_items={_stolenItems.Take()} rest_chunks={_restChunks.Take()} rest_items={_restItems.Take()} ") +
        FormattableString.Invariant($"tail_producer=busy:{_tailByProducer[0].Take()},idle:{_tailByProducer[1].Take()},blocked:{_tailByProducer[2].Take()},space:{_tailByProducer[3].Take()},run:{_tailByProducer[4].Take()} ") +
        "round_trips=" + TakeRoundTrips() + " command_span_syncs=" + Presenter.TakeCommandSpanSyncs() + " " +
        Presenter.TakeCommandReadReport() + " " + SharpEmu.ShaderCompiler.Resources.ResourceMaterializer.TakeProgramReport() + " " +
        SharpEmu.ShaderCompiler.Resources.ResourceMaterializer.TakeFastReport() + " " + SharpEmu.Libs.Gpu.Pipelines.ShaderPipelineCache.TakePairReport() + " " + SubmissionScheduler.TakeDeferredReport() + " " +
        GuestBufferCache.TakeAheadReport() + " serial_reasons=" + TakeSerialReasons() + " " + GuestImageCache.TakeSliceLookupReport() + " " + TakeGcReport() + " " + Diagnostics.ItemCostTally.TakeReport() + " posts=" + TakePosts() +
        " inline_groups(groups/items/dispatches)=" + TakeInlineGroups();

    private static double Ticks(ThreadCounter ticks) => ticks.Take() * 1000.0 / System.Diagnostics.Stopwatch.Frequency;

    private static ThreadCounter[] NewThreadCounters(int count)
    {
        var counters = new ThreadCounter[count];
        for (var index = 0; index < count; index++)
        {
            counters[index] = new ThreadCounter();
        }

        return counters;
    }

    private static string TakeGcReport()
    {
        var gc0 = GC.CollectionCount(0);
        var gc1 = GC.CollectionCount(1);
        var gc2 = GC.CollectionCount(2);
        var allocated = GC.GetTotalAllocatedBytes();
        var paused = GC.GetTotalPauseDuration();
        var renderAllocated = GC.GetAllocatedBytesForCurrentThread();
        var report = FormattableString.Invariant($"gc={gc0 - _gc0}/{gc1 - _gc1}/{gc2 - _gc2} alloc_mb={(allocated - _allocated) / 1048576.0:F0} gc_pause_ms={(paused - _gcPaused).TotalMilliseconds:F0} ") +
            FormattableString.Invariant($"render_alloc_mb={(renderAllocated - _renderAllocated) / 1048576.0:F0} worker_alloc_mb={_workerAllocated.Take() / 1048576.0:F0}");
        _renderAllocated = renderAllocated;
        _gc0 = gc0;
        _gc1 = gc1;
        _gc2 = gc2;
        _allocated = allocated;
        _gcPaused = paused;
        return report;
    }

    private static string TakeRoundTrips()
    {
        var parts = new List<string>();
        foreach (var (caller, totals) in _roundTrips)
        {
            var count = Interlocked.Exchange(ref totals[0], 0);
            var ticks = Interlocked.Exchange(ref totals[1], 0);
            if (count != 0)
            {
                parts.Add(caller + ":" + FormattableString.Invariant($"{count}/{ticks * 1000.0 / System.Diagnostics.Stopwatch.Frequency:F1}ms"));
            }
        }

        return string.Join(",", parts);
    }

    private static readonly ConcurrentDictionary<string, long> _posts = new();
    private static readonly Dictionary<(string Start, string End), long[]> _inlineGroups = new();

    private static string TakeInlineGroups()
    {
        (string Start, string End, long Groups, long Items, long Dispatches)[] groups;
        lock (_inlineGroups)
        {
            groups = _inlineGroups.Select(static pair => (pair.Key.Start, pair.Key.End, pair.Value[0], pair.Value[1], pair.Value[2])).ToArray();
            _inlineGroups.Clear();
        }

        return string.Join(",", groups.OrderByDescending(static group => group.Items).Take(12)
            .Select(static group => FormattableString.Invariant($"{group.Start}>{group.End}:{group.Groups}/{group.Items}/{group.Dispatches}")));
    }

    private static string TakePosts()
    {
        var posts = _posts.ToArray();
        foreach (var post in posts)
        {
            _posts.TryRemove(post.Key, out _);
        }

        return string.Join(",", posts.OrderByDescending(post => post.Value).Select(post => post.Key + ":" + post.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)));
    }

    private static string TakeSerialReasons()
    {
        var reasons = _serialReasons.Select(reason => (reason.Key, Count: Interlocked.Exchange(ref reason.Value.Value, 0))).Where(reason => reason.Count != 0).ToArray();
        return string.Join(",", reasons.OrderByDescending(reason => reason.Count).Select(reason => reason.Key.Replace(' ', '_') + ":" + reason.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)));
    }

    private readonly record struct SliceArenaRead(ulong Address, long Sequence, long GpuVersion, long GpuRangeChange, long PublicationOrdinal,
        long StoredPages, bool Texel, SliceArenaReservation Reservation, int CopyOffset, int CopySize);

    private sealed class SliceRequests
    {
        public readonly List<BufferSliceUse> Buffers = new();
        public List<SliceArenaRead>? ArenaReads;
        private const int MinimumArenaCopyBytes = 4096;
        private byte[] _arenaCopies = [];

        public int ArenaCopyEnd => ArenaReads is { Count: > 0 } reads ? reads[^1].CopyOffset + reads[^1].CopySize : 0;

        public Span<byte> ArenaCopySpace(int size, out int offset)
        {
            offset = ArenaCopyEnd;
            var needed = offset + size;
            if (_arenaCopies.Length < needed)
            {
                var grown = ArrayPool<byte>.Shared.Rent(Math.Max(needed, Math.Max(MinimumArenaCopyBytes, _arenaCopies.Length * 2)));
                _arenaCopies.AsSpan(0, offset).CopyTo(grown);
                ReturnArenaCopies();
                _arenaCopies = grown;
            }

            return _arenaCopies.AsSpan(offset, size);
        }

        public bool HoldsArenaCopy(in SliceArenaRead read, ReadOnlySpan<byte> bytes) =>
            read.CopySize != 0 ? _arenaCopies.AsSpan(read.CopyOffset, read.CopySize).SequenceEqual(bytes) : read.Reservation.Holds(bytes);

        private void ReturnArenaCopies()
        {
            if (_arenaCopies.Length == 0) return;
            ArrayPool<byte>.Shared.Return(_arenaCopies);
            _arenaCopies = [];
        }

        public readonly List<(ulong Address, ulong Size)> SyncRanges = new();
        // What the segment reads under publications in front of it, which the join completes first. A refused item can leave its own.
        public readonly List<(ulong Address, ulong Size, bool IncludeLabels)> PublicationsInFront = [];
        // Buffers of the segment that its slice's view lacks. The join gives them their ranges first (OwnBuffersAhead).
        public readonly List<GpuBuffer> BuffersAhead = [];
        public readonly List<(GuestSpan Range, GuestBufferCache.SparseBinding Binding)> SparseBindings = [];
        public readonly List<SliceStore> Stores = new();
        public readonly List<(BindlessHeapDescriptor Heap, HeapView View)> Heaps = [];
        // How many of the publications stand in front of the last item that reads the heap.
        public int PublicationsInFrontOfHeap;
        public readonly List<CachedImage> OutsideHeap = [];
        public readonly List<ImageSliceUse> Images = new();
        // The bytes of the images its items write, in the order of the first writes, and of those they sample.
        public readonly List<(GuestSpan Bytes, CachedImage Image)> ImageWrites = [];
        public readonly List<GuestSpan> ImageSamples = [];
        // Its buffer writes over pages that hold images.
        public readonly List<GuestSpan> WritesOverImages = [];
        public SliceImageValidationProof ImageProof;
        private const int BufferSlotBits = 8;
        private readonly byte[] _bufferSlots = new byte[1 << BufferSlotBits];
        private HashSet<BufferSliceUse>? _bufferSet;
        private Dictionary<(ResourceSlotIdentifier Image, ImageRole Role, ImageViewDescription View), int>? _imageIndex;
        private readonly List<int> _previousImageUses = new();

        private bool TryAddFlatBuffer(in BufferSliceUse use)
        {
            var slots = _bufferSlots;
            var hash = unchecked((use.Address ^ System.Numerics.BitOperations.RotateLeft(use.Size, 23)) * 0x9E3779B97F4A7C15UL);
            var slot = (int)(hash >> (64 - BufferSlotBits));
            var uses = CollectionsMarshal.AsSpan(Buffers);
            for (var probe = 0; probe < 8; probe++, slot = (slot + 1) & (slots.Length - 1))
            {
                var index = slots[slot] - 1;
                if (index < 0)
                {
                    if (uses.Length >= byte.MaxValue) break;
                    slots[slot] = (byte)(uses.Length + 1);
                    Buffers.Add(use);
                    return true;
                }

                if (uses[index] == use)
                {
                    _usesShared.Increment();
                    return true;
                }
            }

            // AddBuffer seeds the empty set from Buffers, including every prior flat insertion.
            return false;
        }

        public void AddBuffer(in BufferSliceUse use)
        {
            if (_bufferSet is not { Count: > 0 } && TryAddFlatBuffer(use)) return;
            if (Buffers.Count != 0)
            {
                _bufferSet ??= new();
                if (_bufferSet.Count == 0)
                {
                    _bufferSet.UnionWith(Buffers);
                }

                if (!_bufferSet.Add(use))
                {
                    _usesShared.Increment();
                    return;
                }
            }

            Buffers.Add(use);
        }

        public void AddImage(in ImageSliceUse use) => AddImageUse(use.Image, use.Expected, use.Request, use.Depth);

        public void AddImageUse(ResourceSlotIdentifier image, CachedImage expected, in ImageRequest request, DepthTargetUse? depth = null)
        {
            var key = (image, request.Role, request.View);
            _imageIndex ??= new();
            ref var latest = ref CollectionsMarshal.GetValueRefOrAddDefault(_imageIndex, key, out var found);
            var previous = found ? latest : -1;
            for (var index = previous; index >= 0; index = _previousImageUses[index])
            {
                ref readonly var known = ref CollectionsMarshal.AsSpan(Images)[index];
                if (ReferenceEquals(known.Expected, expected) && SameRequest(known.Request, request) && known.Depth == depth)
                {
                    _usesShared.Increment();
                    return;
                }
            }

            // Keep distinct metadata requests, but retain each repeated variant only once.
            latest = Images.Count;
            _previousImageUses.Add(previous);
            ImageProof.Add(image, expected);
            Images.Add(new ImageSliceUse(image, expected, request, depth));
            if (request.Role == ImageRole.Texture)
            {
                if (expected.Description.Data.Size != 0) ImageSamples.Add(expected.Description.Data);
                return;
            }

            NoteImageWrite(expected.Description.Data, expected);
            if (depth is { WritesStencil: true }) NoteImageWrite(expected.Description.Stencil, expected);
        }

        private void NoteImageWrite(GuestSpan bytes, CachedImage image)
        {
            if (bytes.Size != 0 && !ImageWrites.Contains((bytes, image))) ImageWrites.Add((bytes, image));
        }

        // Whether an item in front has written another image over the bytes of this one. A use takes over what the other images of its memory got since, and
        // the join does that for all uses in front of the segment.
        public bool WritesAnotherImageOver(CachedImage image, int writesInFront)
        {
            foreach (var (bytes, written) in CollectionsMarshal.AsSpan(ImageWrites)[..writesInFront])
            {
                if (!ReferenceEquals(written, image) &&
                    (RangesOverlap(bytes, image.Description.Data) || RangesOverlap(bytes, image.Description.Stencil))) return true;
            }

            return false;
        }

        // Whether a buffer access takes the bytes of an image its items wrote, or their ownership. The join applies the image writes
        // behind the segment's buffer accesses, so such an access has to follow it. A read of more than the image takes its bytes
        // only as a texel buffer that begins with it (TrySynchronizeBufferFromImage).
        public bool WritesImageUnder(GuestSpan access, bool written, bool formatted)
        {
            foreach (var (image, _) in ImageWrites)
            {
                if (RangesOverlap(access, image) && (written || access.Address > image.Address || access.End < image.End ||
                    (access.Address == image.Address && (formatted || access.Size == image.Size))))
                {
                    return true;
                }
            }

            return false;
        }

        // Whether a buffer write gives an image its items sampled other bytes. The join would mark the image behind the write, and
        // its use would then fill it from the buffer in front of the sample.
        public bool SamplesImageUnder(GuestSpan write)
        {
            foreach (var image in ImageSamples)
            {
                if (RangesOverlap(write, image)) return true;
            }

            return false;
        }

        public void NoteWriteOverImages(GuestSpan write)
        {
            if (!WritesOverImages.Contains(write)) WritesOverImages.Add(write);
        }

        public bool WritesBytesOf(in ImageDescription image)
        {
            foreach (var write in WritesOverImages)
            {
                if (RangesOverlap(write, image.Data) || RangesOverlap(write, image.Stencil)) return true;
            }

            return false;
        }

        internal static bool SameRequest(in ImageRequest left, in ImageRequest right) =>
            SameBytes(left.Description, right.Description) && left.View == right.View && left.Role == right.Role &&
            left.TraceTextureMetadataAddress == right.TraceTextureMetadataAddress &&
            string.Equals(left.TraceTextureDescriptor, right.TraceTextureDescriptor, StringComparison.Ordinal) &&
            left.TraceMetadataCompress == right.TraceMetadataCompress && left.TraceWriteCompress == right.TraceWriteCompress;

        private static bool SameBytes<T>(in T left, in T right) where T : unmanaged =>
            MemoryMarshal.AsBytes(new ReadOnlySpan<T>(in left)).SequenceEqual(MemoryMarshal.AsBytes(new ReadOnlySpan<T>(in right)));

        public readonly List<SubmissionUploadResources> Resources = new();
        public bool NeedsBdaSweep;
        public bool NeedsBdaTouch;
        public bool WritesDeviceAddresses;
        public bool StoresForBindings;
        // Those that have not stored through addresses before.
        public readonly List<ShaderProgramInfo> NewWriters = [];
        public bool ReadsUnmappedMemory;
        public bool CopiedIndirectArguments;
        public bool MarksCalls;
        // The guest bytes items were recorded with, and the items' sequences.
        public readonly List<(ResolveReadLog Reads, long Sequence)> ItemReads = [];
        public List<PendingColorMetadataUse>? PendingColorMetadataUses;
        public long PendingMetadataWriter;
        // The last of the images are those of an item that failed. It runs behind the segment and looks at them anew.
        public int LeftImages;
        public ReadOnlySpan<ImageSliceUse> ItemImages => CollectionsMarshal.AsSpan(Images)[..^LeftImages];
        // So are the last of the buffers. The commands in front of its failure can name them, so the join checks them with the others, but applies none.
        public int LeftBuffers;
        public List<GuestSpan>? GpuWordCopies;
        // What the last write of the segment to a range filled it with.
        public readonly FilledRanges Fills = new();
        public long BufferSerial;
        public long? CleanBufferEpoch;
        public bool Graphics;
        public RecordedBufferReadPlan? BufferReadPlan;
        // The oldest versions the guest reads of the items began at, and the pieces of guest memory they touch.
        public long? ReadsVersion;
        public long ReadPublications;
        public long ReadHostWrites;
        public long ReadFrontendVersion;
        public readonly HashSet<ulong> ReadPieces = [];
        public readonly List<(ResolveReadLog Reads, long Sequence, long FrontendVersion)> DeferredReads = [];
        public readonly List<(ResourceSlotIdentifier Image, ImageRequest Request)> NativeColorUses = new();
        // Native color clears the worker passed because only their registration was not current; the join applies them.
        public readonly List<(ResourceSlotIdentifier Image, ImageRequest Request)> NativeColorEntries = new();
        // The surfaces among them that the join clears in front of the segment. Nothing in front of their first use sees them or their keys.
        public readonly List<NativeClearKey> NativeColorClears = new();
        // For each of them the bytes its clear may bring into play (ReachOfWrite).
        public readonly List<GuestSpan> NativeClearReaches = [];
        // What each item and each draw of a batch had in front of it.
        public readonly List<RecordingHost.RequestMark> ItemMarks = [];

        public void AddNativeClear(in NativeClearKey key, GuestSpan reach)
        {
            NativeColorClears.Add(key);
            NativeClearReaches.Add(reach);
        }
        // Lookups that only describe the DCC of their image again; the join does it.
        public readonly List<(ResourceSlotIdentifier Image, ImageRequest Request, uint MetadataBaseLayer)> DccRedescriptions = new();

        // The join applies these in order, so the last use of the keys decides who owns them.
        public void DescribeDccLast(ResourceSlotIdentifier image, in ImageRequest request, uint metadataBaseLayer)
        {
            var last = LastDccDescription(request.Description.Metadata.Range.Address);
            if (last < 0 || DccRedescriptions[last].Image != image || DccRedescriptions[last].MetadataBaseLayer != metadataBaseLayer ||
                !SameRequest(DccRedescriptions[last].Request, request))
                DccRedescriptions.Add((image, request, metadataBaseLayer));
        }

        public void RestoreNativeDccLast(ResourceSlotIdentifier image, in ImageRequest request)
        {
            if (LastDccDescription(request.Description.Metadata.Range.Address) >= 0) DescribeDccLast(image, request, 0);
        }

        // Keys the slice used natively: a later explicit use has to describe them again even when its own lookup changed nothing.
        public readonly HashSet<ulong> NativeKeys = new();

        private int LastDccDescription(ulong keys)
        {
            var index = DccRedescriptions.Count - 1;
            while (index >= 0 && DccRedescriptions[index].Request.Description.Metadata.Range.Address != keys) index--;
            return index;
        }
        // One clear entry per depth view with HTILE first acquired in the segment, and their keys for the join's image check.
        public readonly List<SliceDepthClear> DepthClears = new();
        public readonly List<(ResourceSlotIdentifier Image, ImageViewDescription View)> DepthClearKeys = new();
        internal float? DepthClearOf(in ImageSliceUse use)
        {
            foreach (var entry in DepthClears)
            {
                if (entry.Image == use.Image && entry.View == use.Request.View) return BitConverter.UInt32BitsToSingle(entry.ClearWord);
            }

            return null;
        }

        // The depth binds that write a maintained HTile, applied at the join in stream order (GuestImageCache.MarkHtileStale).
        public readonly List<SliceHtileMark> HtileMarks = new();

        public bool WritesRange(GuestSpan range, RecordingHost.RequestMark? front = null)
        {
            foreach (ref readonly var use in CollectionsMarshal.AsSpan(Buffers)[..(front?.Buffers ?? Buffers.Count)])
            {
                if (use.Written && use.Address < range.Address + range.Size && range.Address < use.Address + use.Size)
                {
                    return true;
                }
            }

            foreach (var store in CollectionsMarshal.AsSpan(Stores)[..(front?.Stores ?? Stores.Count)])
            {
                if (store.Address < range.Address + range.Size && range.Address < store.Address + store.Size)
                {
                    return true;
                }
            }

            return false;
        }

        public readonly List<(IShaderFrontend Frontend, uint[] Words)> FrontendTextures = new();

        public bool HasNativeColor(ResourceSlotIdentifier image, in ImageRequest request)
        {
            foreach (ref readonly var use in CollectionsMarshal.AsSpan(NativeColorUses))
                if (use.Image == image && SameRequest(use.Request, request)) return true;
            foreach (ref readonly var use in CollectionsMarshal.AsSpan(NativeColorEntries))
                if (use.Image == image && SameRequest(use.Request, request)) return true;
            return false;
        }

        public bool UsesDeviceAddresses => WritesDeviceAddresses || NeedsBdaSweep || NeedsBdaTouch;

        // Whether something in the segment sees a surface or its keys, beside the uses like the one given and those of device addresses.
        public bool Sees(GuestSpan data, GuestSpan keys, ImageSliceUse? but = null)
        {
            foreach (var use in Buffers)
                if (Covers(new GuestSpan(use.Address, use.Size))) return true;
            foreach (var (address, size) in SyncRanges)
                if (Covers(new GuestSpan(address, size))) return true;
            foreach (ref readonly var use in ItemImages)
                if (!(IsBut(use.Image, use.Request) && ReferenceEquals(use.Expected, but!.Value.Expected)) && (CoversImage(use.Expected.Description) || CoversImage(use.Request.Description)))
                    return true;
            foreach (var (image, request) in NativeColorUses)
                if (!IsBut(image, request) && CoversImage(request.Description)) return true;
            foreach (var (image, request) in NativeColorEntries)
                if (!IsBut(image, request) && CoversImage(request.Description)) return true;
            return GpuWordCopies is { Count: not 0 };

            bool IsBut(ResourceSlotIdentifier image, in ImageRequest request) => but is { } use && image == use.Image && SameRequest(request, use.Request);
            bool CoversImage(in ImageDescription description) => Covers(description.Data) || Covers(description.Stencil) || Covers(ColorMetadataRange(description));
            bool Covers(GuestSpan span) => RangesOverlap(data, span) || RangesOverlap(keys, span);
        }

        // Whether a program writes rows of an image that the heap reads. They return to it behind the segment.
        public bool WritesRowsOfHeap(GuestImageCache images, int first, int end)
        {
            foreach (ref readonly var publication in CollectionsMarshal.AsSpan(Publications)[first..end])
                if (publication.WholeImages && images.HoldsHeapImage(publication.Address, publication.Size)) return true;
            return false;
        }

        // The same for a span and what stands in front of an item.
        public bool SeesInFront(GuestSpan span, in RecordingHost.RequestMark front)
        {
            foreach (ref readonly var use in CollectionsMarshal.AsSpan(Buffers)[..front.Buffers])
                if (RangesOverlap(span, new GuestSpan(use.Address, use.Size))) return true;
            foreach (ref readonly var range in CollectionsMarshal.AsSpan(SyncRanges)[..front.SyncRanges])
                if (RangesOverlap(span, new GuestSpan(range.Address, range.Size))) return true;
            foreach (ref readonly var use in CollectionsMarshal.AsSpan(Images)[..front.Images])
                if (CoversImage(span, use.Expected.Description) || CoversImage(span, use.Request.Description)) return true;
            foreach (ref readonly var store in CollectionsMarshal.AsSpan(Stores)[..front.Stores])
                if (RangesOverlap(span, new GuestSpan(store.Address, store.Size))) return true;
            return front.WordCopies != 0;
        }

        private static bool CoversImage(GuestSpan span, in ImageDescription description) =>
            RangesOverlap(span, description.Data) || RangesOverlap(span, description.Stencil) || RangesOverlap(span, ColorMetadataRange(description));

        // The accesses of the segment over images. The join publishes the images in front of it.
        public readonly List<ImagePublication> Publications = [];
        // Those where no image had ever been, and the state of the cache in which that was so.
        public readonly List<GuestSpan> AccessesWithoutImages = [];
        public long PublishingPlaces;

        // Whether something in front of an item uses bytes of an image, except as that image or by an access that publishes it itself. A parked image has bytes
        // to publish once a use brings it back, and the join applies the uses of the segment behind what it publishes.
        public bool UsesBytesInFront(CachedImage image, in RecordingHost.RequestMark front)
        {
            if (image.Parked) return UsesImage(image);
            if (front.DeviceAddresses || front.Heaps != 0) return true;
            var bytes = image.Description.Data;
            foreach (ref readonly var use in CollectionsMarshal.AsSpan(Buffers)[..front.Buffers])
                if (RangesOverlap(bytes, new GuestSpan(use.Address, use.Size)) && !Publishes(use, image, front.Publications)) return true;
            foreach (ref readonly var use in CollectionsMarshal.AsSpan(Images)[..front.Images])
                if (!ReferenceEquals(use.Expected, image) && (CoversImage(bytes, use.Expected.Description) || CoversImage(bytes, use.Request.Description))) return true;
            return SeesInFront(bytes, front with { Buffers = 0, Images = 0 });
        }

        private bool UsesImage(CachedImage image)
        {
            foreach (ref readonly var use in CollectionsMarshal.AsSpan(Images))
                if (ReferenceEquals(use.Expected, image)) return true;
            return false;
        }

        public bool AccessesImageBytes(CachedImage image)
        {
            foreach (ref readonly var publication in CollectionsMarshal.AsSpan(Publications))
                if (RangesOverlap(publication.Span, image.Description.Data)) return true;
            return false;
        }

        private bool Publishes(in BufferSliceUse use, CachedImage image, int publications)
        {
            foreach (ref readonly var publication in CollectionsMarshal.AsSpan(Publications)[..publications])
                if (publication.IsOf(use) && GuestImageCache.ReachesImage(image, use.Address, use.Size, publication.WholeImages, exactImages: true)) return true;
            return false;
        }

        public bool WritesImageRange(GuestSpan range)
        {
            if (WritesRange(range))
            {
                return true;
            }

            foreach (ref readonly var use in CollectionsMarshal.AsSpan(Images))
            {
                var data = use.Request.Description.Data;
                if (use.Request.Role is ImageRole.ColorTarget or ImageRole.DepthTarget or ImageRole.StorageImage &&
                    data.Address < range.Address + range.Size && range.Address < data.Address + data.Size)
                {
                    return true;
                }
            }

            return false;
        }
        public ulong LookupGeneration;
        public long MetadataGeneration;
        public IReadOnlyList<GuestSpan>? BdaSpans;
        public ulong BdaMapping;
        public long MappingVersion;
        public List<ulong>? UncountedStarts;
        // The windows of the segment's windowed device-address programs; one program that is not windowed sweeps every
        // mapped span.
        public readonly List<(ulong Start, ulong End)> BdaWindows = new();
        public readonly List<(ulong Start, ulong End)> FiniteWindows = [];
        public WindowProof FiniteProof;
        public bool BdaFullSweep;

        public void Reset()
        {
            Buffers.Clear();
            ArenaReads?.Clear();
            ReturnArenaCopies();
            SyncRanges.Clear();
            PublicationsInFront.Clear();
            BuffersAhead.Clear();
            SparseBindings.Clear();
            Stores.Clear();
            Images.Clear();
            ImageWrites.Clear();
            ImageSamples.Clear();
            WritesOverImages.Clear();
            ImageProof = default;
            Array.Clear(_bufferSlots);
            _bufferSet?.Clear();
            _imageIndex?.Clear();
            _previousImageUses.Clear();
            Resources.Clear();
            Heaps.Clear();
            OutsideHeap.Clear();
            NeedsBdaSweep = false;
            NeedsBdaTouch = false;
            WritesDeviceAddresses = false;
            StoresForBindings = false;
            NewWriters.Clear();
            ReadsUnmappedMemory = false;
            CopiedIndirectArguments = false;
            MarksCalls = false;
            ItemReads.Clear();
            PendingColorMetadataUses?.Clear();
            PendingMetadataWriter = 0;
            LeftImages = 0;
            LeftBuffers = 0;
            GpuWordCopies?.Clear();
            Fills.Clear();
            BufferSerial = 0;
            CleanBufferEpoch = null;
            Graphics = false;
            BufferReadPlan?.Clear();
            ReadsVersion = null;
            ReadPublications = 0;
            ReadHostWrites = 0;
            ReadFrontendVersion = 0;
            ReadPieces.Clear();
            DeferredReads.Clear();
            NativeColorUses.Clear();
            NativeColorEntries.Clear();
            NativeColorClears.Clear();
            NativeClearReaches.Clear();
            ItemMarks.Clear();
            PublicationsInFrontOfHeap = 0;
            Publications.Clear();
            AccessesWithoutImages.Clear();
            PublishingPlaces = 0;
            DccRedescriptions.Clear();
            NativeKeys.Clear();
            DepthClears.Clear();
            DepthClearKeys.Clear();
            HtileMarks.Clear();
            FrontendTextures.Clear();
            LookupGeneration = 0;
            MetadataGeneration = 0;
            BdaSpans = null;
            BdaMapping = 0;
            MappingVersion = 0;
            UncountedStarts?.Clear();
            BdaWindows.Clear();
            FiniteWindows.Clear();
            FiniteProof = WindowProof.None;
            BdaFullSweep = false;
        }
    }

    // A buffer access over images whose contents go to the buffer first (PublishImagesUnderAccess), and what its segment has in front of the item.
    // OverImages: whether an image lay on its pages when the worker looked.
    private readonly record struct ImagePublication(ulong Address, ulong Size, bool Formatted, bool Written, bool ComputeStage, GuestSpan Dense,
        RecordingHost.RequestMark InFront, bool OverImages = true)
    {
        // Only a formatted write takes whole images.
        public bool WholeImages => Formatted && Written;
        public GuestSpan Span => new(Address, Size);

        public bool IsOf(in BufferSliceUse use) => Address == use.Address && Size == use.Size && Written == use.Written && Formatted == use.Texel;
    }

    // A depth view with HTILE that a render worker acquired in a segment, and what the render thread's first acquisition of
    // it would clear when its base layer's HTILE slice is clear at the join: the area of the segment's first rendering with
    // the view, with the draw's clear value.
    internal readonly record struct SliceHtileMark(ulong Htile, uint FirstLayer, uint LayerCount, ResourceSlotIdentifier Image,
        ulong SliceSize, ulong RangeSize, float DepthClear, byte StencilClear);

    private sealed class SliceDepthClear
    {
        public ResourceSlotIdentifier Image;
        public CachedImage Expected = null!;
        public ImageViewDescription View;
        public ImageView NativeView;
        public ulong Htile;
        public uint BaseLayer;
        public uint ClearWord;
        public bool AfterHeapRead;
        // A draw of the segment reads stencil through the HTile: a stencil clear pending at the join goes to the render thread.
        public bool LoadsStencil;
        public bool HasArea;
        public uint Width;
        public uint Height;
        public uint Layers;
    }

    private readonly record struct SliceStore(ulong Address, ulong Size, GpuBuffer? Buffer);

    private readonly record struct NativeClearKey(ResourceSlotIdentifier Image, ulong Metadata, uint MetadataLayer, uint BaseLayer, uint Layers);

    private sealed class PendingNativeClears
    {
        private const int Capacity = 64;
        private readonly List<(NativeClearKey Key, long Sequence)> _entries = new(Capacity);
        private readonly object _gate = new();

        public static NativeClearKey KeyOf(ResourceSlotIdentifier image, in ImageRequest request)
        {
            ref readonly var description = ref request.Description;
            var view = request.View;
            var layers = description.IsVolume && view.Type == ImageViewType.Type3D ? description.Extent.Depth : view.LayerCount;
            return new NativeClearKey(image, description.Metadata.Range.Address, description.Metadata.ColorMetadataBaseLayer, view.BaseLayer, layers);
        }

        public bool Precedes(in NativeClearKey key, long sequence, long executed)
        {
            lock (_gate)
            {
                foreach (var (entryKey, entrySequence) in _entries)
                {
                    if (entrySequence > executed && entrySequence < sequence && entryKey == key)
                    {
                        return true;
                    }
                }

                return false;
            }
        }

        public void Note(in NativeClearKey key, long sequence, long executed)
        {
            lock (_gate)
            {
                if (_entries.Count == Capacity)
                {
                    var kept = 0;
                    for (var index = 0; index < _entries.Count; index++)
                    {
                        if (_entries[index].Sequence > executed)
                        {
                            _entries[kept++] = _entries[index];
                        }
                    }

                    _entries.RemoveRange(kept, _entries.Count - kept);
                    if (_entries.Count == Capacity)
                    {
                        _entries.RemoveAt(0);
                    }
                }

                _entries.Add((key, sequence));
            }
        }
    }

    // Items recorded into one command buffer; the item after them, if any, needs the render thread.
    private sealed class SliceSegment
    {
        private static long _serials;
        public readonly long Serial = Interlocked.Increment(ref _serials);

        public SliceSegment() : this(new SliceRequests())
        {
        }

        public SliceSegment(SliceRequests requests) => Requests = requests;

        public readonly SliceRequests Requests;
        public int First;
        public int Count;
        public int Attached;
        public string? SerialReason;
        public bool StopsRecording;
        // Draws of the batch behind its items that it holds as well.
        public int Draws;
        public bool YieldedPrefix;
        public int InlineAfter;
        public long ReleaseTo;
        public long Opened;
        public RecordingBuffer? Buffer;
        public List<VulkanOcclusionQueries.Block>? QueryBlocks;
        public List<(int Item, int Queries)>? Dumps;
        public int DrawCount;
        public bool HasWork;
        // Its items are barriers, calls and stores that only guest memory takes.
        public bool RecordsNothing;
    }

    private static long _inlineTicksPerItem;

    // Split the tail so that joining the prefix and executing the inline part overlap
    // the remaining recording. Both recordings have to be worth a join of their own.
    internal static int InlineShare(int tail, int recorded, long worker, long inline, long join)
    {
        if (recorded < CommandThread.MinimumSliceItems) return -1;
        var share = (int)Math.Clamp((tail * worker - recorded * join) / (worker + inline), 0, 16);
        return share != 0 && tail - share >= CommandThread.MinimumSliceItems ? share : -1;
    }

    private static int InlineShare(int tail, SliceSegment segment)
    {
        var worker = (System.Diagnostics.Stopwatch.GetTimestamp() - segment.Opened) / segment.Count;
        var inline = Volatile.Read(ref _inlineTicksPerItem);
        if (worker <= 0) worker = inline > 0 ? inline : Math.Max(1, System.Diagnostics.Stopwatch.Frequency * 7 / 1_000_000);
        var join = Math.Max(1, System.Diagnostics.Stopwatch.Frequency * 12 / 10_000_000);
        return InlineShare(tail, segment.Count, worker, inline > 0 ? inline : worker, join);
    }

    private sealed class RenderSlice
    {
        public readonly List<CommandThread.Item> Items = new();
        // Stores and labels: the worker records around them and the render thread runs them at the join.
        public int Attached;
        public int Deferred => Items.Count - Attached;
        // The draws of batches beyond their first.
        public int BatchDraws;
        public int Cost => Deferred + BatchDraws;
        public readonly ConcurrentQueue<SliceSegment> Segments = new();
        public readonly ManualResetEventSlim Progress = new(false);
        public readonly ManualResetEventSlim Done = new(false);
        public long Generation;
        // The guest GPU mapping version when the slice was cut, before any worker looked up a buffer for it.
        public long MappingVersion;
        public long UnmapVersion;
        public int Resume;
        public RecordingHost? Host;
        public List<SliceArenaChunk> Chunks = [];
        public List<DescriptorPool> DescriptorPools = [];
        public bool Submitted;
        public bool WatchHead;
        public long HeadWaitTicks;
        public int ItemsStarted;
        public bool YieldRequested;
        public bool TakeoverRequested;
        // The render thread waits for a segment of this slice.
        public bool Awaited;
        public bool Dispatched;
        public long DispatchedAt;
        public int Origin;
        public long FirstSequence;
        public bool RestQueued;
        // Holds items of a refused segment. Later segments of that slice follow it, so it queues nothing behind itself.
        public bool Again;
        public Exception? Failure;
        private int _claimed;

        public bool TryClaim() => Interlocked.CompareExchange(ref _claimed, 1, 0) == 0;
    }

    private sealed class RenderWorkerPool : IDisposable
    {
        // The queues change under the lock of the first. A concurrent queue keeps what it handed out once its head was peeked at.
        private readonly Queue<RenderSlice> _queue = new();
        private readonly Queue<RenderSlice> _urgent = new();
        private readonly Queue<Gpu.Direct.DirectStrand> _strands = new();
        // A permit for each entry; one without an entry ends a worker.
        private readonly SemaphoreSlim _available = new(0);
        private readonly Thread[] _threads;
        private readonly RecordingHost[] _hosts;
        private readonly Presenter _presenter;

        public RenderWorkerPool(Presenter presenter, int count)
        {
            _presenter = presenter;
            _hosts = new RecordingHost[count];
            _threads = new Thread[count];
            for (var index = 0; index < count; index++)
            {
                var host = new RecordingHost(presenter, worker: true);
                _hosts[index] = host;
                _threads[index] = new Thread(() => Run(host)) { IsBackground = true, Name = $"SharpEmu render worker {index}" };
                _threads[index].Start();
            }
        }

        public int Count => _threads.Length;

        public void Dispatch(RenderSlice slice, bool urgent)
        {
            slice.FirstSequence = slice.Items[0].Sequence;
            lock (_queue) (urgent ? _urgent : _queue).Enqueue(slice);
            _available.Release();
        }

        public void Dispatch(Gpu.Direct.DirectStrand strand)
        {
            lock (_queue) _strands.Enqueue(strand);
            _available.Release();
        }

        // Urgent slices first, then what is nearer in the stream.
        private bool TryTake(out RenderSlice? slice, out Gpu.Direct.DirectStrand? strand)
        {
            strand = null;
            lock (_queue)
            {
                if (_urgent.TryDequeue(out slice)) return true;
                var nearer = _strands.TryPeek(out var ahead) && (!_queue.TryPeek(out var next) || ahead.Batch.Sequence < next.FirstSequence);
                return nearer ? _strands.TryDequeue(out strand) : _queue.TryDequeue(out slice);
            }
        }

        private void Run(RecordingHost host)
        {
            SharpEmu.HLE.Host.HostLaneReservation.ApplyToHostWorkerThread();
            RenderPhaseProfile.AttachResolveWorker();
            SubmissionScheduler.MarkReadOnlyThread(static operation => new SerialRequiredException("unguarded " + operation));
            while (true)
            {
                if (_presenter._commandThread is { Backlog: > 0 } thread)
                {
                    try
                    {
                        while (_available.CurrentCount == 0 && thread.RecycleFinished(_available, int.MaxValue) != 0)
                        {
                        }
                    }
                    catch (Exception exception)
                    {
                        thread.ReportFailure(exception);
                        Presenter.WakeRenderThread();
                    }
                }

                if (!host.WaitForWork(_available)) continue;
                if (!TryTake(out var slice, out var strand)) break;
                if (strand is not null)
                {
                    host.RecordStrand(strand);
                    continue;
                }

                if (!slice!.TryClaim())
                {
                    continue;
                }

                var allocated = RenderPhaseProfile.Enabled ? GC.GetAllocatedBytesForCurrentThread() : 0;
                var busyStarted = RenderPhaseProfile.Enabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                try
                {
                    host.RecordSlice(slice);
                    if (RenderPhaseProfile.Enabled) _workerItems.Add(slice.Resume);
                }
                catch (Exception exception)
                {
                    slice.Failure = exception;
                }
                finally
                {
                    if (allocated != 0)
                    {
                        _workerAllocated.Add(GC.GetAllocatedBytesForCurrentThread() - allocated);
                    }

                    if (RenderPhaseProfile.Enabled) _workerBusyTicks.Add(System.Diagnostics.Stopwatch.GetTimestamp() - busyStarted);
                    slice.Done.Set();
                    slice.Progress.Set();
                }
            }
        }

        public void Dispose()
        {
            _available.Release(_threads.Length);
            foreach (var thread in _threads)
            {
                thread.Join();
            }

            foreach (var host in _hosts)
            {
                host.DisposeWorker();
            }
        }
    }

    private sealed partial class Presenter
    {
        internal static readonly int RenderWorkerCount =
            int.TryParse(Environment.GetEnvironmentVariable("SHARPEMU_RENDER_WORKERS"), out var workers) && workers >= 0
                ? workers
                : Environment.ProcessorCount >= 16 ? 6 : Math.Clamp(Environment.ProcessorCount / 4, 1, 6);

        private RenderWorkerPool? _workers;
        internal readonly PendingNativeClears _pendingNativeClears = new();
        internal SliceArenaPool? _arenaPool;
        internal DescriptorPoolStock? _descriptorPoolStock;
        private ConcurrentQueue<SliceRequests>? _spareSliceRequests;
        private int _spareSliceRequestCount;
        private const int MaxSpareSliceRequests = 64;

        internal SliceRequests RentSliceRequests()
        {
            if (_spareSliceRequests is not { } spare || !spare.TryDequeue(out var requests))
            {
                return new SliceRequests();
            }

            Interlocked.Decrement(ref _spareSliceRequestCount);
            requests.Reset();
            return requests;
        }

        internal void ReturnSliceRequests(SliceRequests requests)
        {
            if (_spareSliceRequests is not { } spare)
            {
                return;
            }

            if (Interlocked.Increment(ref _spareSliceRequestCount) > MaxSpareSliceRequests)
            {
                Interlocked.Decrement(ref _spareSliceRequestCount);
                return;
            }

            spare.Enqueue(requests);
        }

        private void CreateRenderWorkers()
        {
            if (RenderWorkerCount == 0)
            {
                return;
            }

            _scheduler.MemoryBarrierRecorder ??= RecordRequestedMemoryBarrier;
            _arenaPool = new SliceArenaPool(_deviceInfo, _scheduler);
            _descriptorPoolStock ??= new DescriptorPoolStock(_deviceInfo);
            _spareSliceRequests ??= new ConcurrentQueue<SliceRequests>();
            _workers = new RenderWorkerPool(this, RenderWorkerCount);
            SharpEmu.HLE.Diagnostics.LiveComparison.Start();
            Console.Error.WriteLine($"[LOADER][INFO] Render workers: {RenderWorkerCount} {CommandThread.DescribeQueue()}");
        }

        private void StopRenderWorkers()
        {
            _workers?.Dispose();
            _workers = null;
        }

        internal bool SlicesEnabled => _workers is not null && !_deviceLost;

        internal long GuestPublicationOrdinal => _guestPublications.Ordinal;

        internal int WorkerCount => _workers?.Count ?? 0;

        internal void DispatchSlice(RenderSlice slice, bool urgent = false)
        {
            slice.Dispatched = true;
            slice.DispatchedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            slice.Generation = _scheduler.BeginSliceCut();
            var mapping = GuestGpuMemoryHook.Current;
            slice.MappingVersion = mapping?.SpanVersion ?? 0;
            slice.UnmapVersion = mapping?.UnmapVersion ?? 0;
            _bufferCache.RefreshSnapshot();
            _workers!.Dispatch(slice, urgent);
        }

        internal static void NoteStolen(RenderSlice slice, int inlineItems)
        {
            _slicesStolen.Increment();
            _stolenItems.Add(inlineItems);
            _stolenByOrigin[slice.Origin].Increment();
            var age = (System.Diagnostics.Stopwatch.GetTimestamp() - slice.DispatchedAt) * 1_000_000 / System.Diagnostics.Stopwatch.Frequency;
            _stolenByAge[age < 100 ? 0 : age < 1000 ? 1 : 2].Increment();
        }

        internal static void NoteTail(int producerState) => _tailByProducer[producerState].Increment();

        internal static void NotePost(string caller)
        {
            if (RenderPhaseProfile.Enabled)
                _posts.AddOrUpdate(caller, 1, static (_, count) => count + 1);
        }

        internal static void NoteInlineGroup(string start, string end, List<CommandThread.Item> items)
        {
            var dispatches = 0;
            foreach (var item in items)
            {
                if (item.Work is { IsDispatch: true })
                {
                    dispatches++;
                }
            }

            lock (_inlineGroups)
            {
                if (!_inlineGroups.TryGetValue((start, end), out var totals))
                {
                    totals = new long[3];
                    _inlineGroups.Add((start, end), totals);
                }

                totals[0]++;
                totals[1] += items.Count;
                totals[2] += dispatches;
            }
        }

        internal static void NoteRoundTrip(string caller, long ticks)
        {
            var totals = _roundTrips.GetOrAdd(caller, static _ => new long[2]);
            Interlocked.Increment(ref totals[0]);
            Interlocked.Add(ref totals[1], ticks);
            var flip = caller == "PrepareCpuFlip";
            Interlocked.Increment(ref flip ? ref RoundTripTotals.FlipCount : ref RoundTripTotals.ReadCount);
            Interlocked.Add(ref flip ? ref RoundTripTotals.FlipTicks : ref RoundTripTotals.ReadTicks, ticks);
        }

        internal static long NoteJoin(long started)
        {
            var ticks = System.Diagnostics.Stopwatch.GetTimestamp() - started;
            if (RenderPhaseProfile.Enabled) _joinTicks.Add(ticks);
            return ticks;
        }

        internal static void NoteRestChunk(int items)
        {
            _restChunks.Increment();
            _restItems.Add(items);
        }

        // The next finished segment of the slice in order, or null once the recording thread is done with it.
        internal SliceSegment? NextSegment(RenderSlice slice, Action whileWaiting)
        {
            var waitStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            var relayTicks = 0L;
            var spinner = new SpinWait();
            SliceSegment? segment;
            var requested = false;
            while (!slice.Segments.TryDequeue(out segment))
            {
                if (slice.Done.IsSet)
                {
                    if (slice.Segments.TryDequeue(out segment))
                    {
                        break;
                    }

                    var waitedForDone = System.Diagnostics.Stopwatch.GetTimestamp() - waitStarted - relayTicks;
                    _sliceWaitTicks.Add(waitedForDone);
                    _waitByOrigin[slice.Origin].Add(waitedForDone);
                    if (slice.Failure is { } failure)
                    {
                        throw new InvalidOperationException("A render worker failed.", failure);
                    }

                    return null;
                }

                if (!requested)
                {
                    requested = true;
                    Volatile.Write(ref slice.Awaited, true);
                    var available = slice.Items.Count - Volatile.Read(ref slice.ItemsStarted);
                    if (slice.Origin == 0 && available >= CommandThread.RestChunkItems &&
                        slice.Items.Count >= CommandThread.MinimumSliceItems + CommandThread.RestChunkItems && !slice.YieldRequested)
                        Volatile.Write(ref slice.YieldRequested, true);
                    else if (available >= 4 && slice.Items[0].Graphics)
                        Volatile.Write(ref slice.TakeoverRequested, true);
                }

                if (_relay.HasPendingCommands)
                {
                    relayTicks += RunRelayInSegmentWait(whileWaiting);
                    continue;
                }

                // Keep feeding the workers without executing any later unit ahead of this segment.
                if (_commandThread is { } thread)
                {
                    var started = System.Diagnostics.Stopwatch.GetTimestamp();
                    var added = thread.CutDuringWait() || (thread.Backlog > 0 && thread.RecycleFinished(null, 8) > 0);
                    relayTicks += System.Diagnostics.Stopwatch.GetTimestamp() - started;
                    if (added) continue;
                }

                if (spinner.Count < 200)
                {
                    spinner.SpinOnce(sleep1Threshold: -1);
                    continue;
                }

                slice.Progress.Reset();
                Interlocked.Exchange(ref _segmentWaitSlice, slice);
                try
                {
                    if (slice.Segments.TryDequeue(out segment))
                    {
                        break;
                    }

                    if (!slice.Done.IsSet && !_relay.HasPendingCommands)
                    {
                        slice.Progress.Wait();
                    }
                }
                finally
                {
                    Volatile.Write(ref _segmentWaitSlice, null);
                }
            }

            var waited = System.Diagnostics.Stopwatch.GetTimestamp() - waitStarted - relayTicks;
            if (slice.WatchHead && (spinner.Count != 0 || relayTicks != 0)) slice.HeadWaitTicks = waited;
            _sliceWaitTicks.Add(waited);
            _waitByOrigin[slice.Origin].Add(waited);
            return segment;
        }

        private RenderSlice? _segmentWaitSlice;

        private void WakeRenderThreadForRelay()
        {
            WakeRenderThread();
            Volatile.Read(ref _segmentWaitSlice)?.Progress.Set();
        }

        private static long RunRelayInSegmentWait(Action whileWaiting)
        {
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            whileWaiting();
            var ticks = System.Diagnostics.Stopwatch.GetTimestamp() - started;
            _relayInWait.Increment();
            _relayInWaitTicks.Add(ticks);
            return ticks;
        }

        // Joins one segment in stream order: validates what the recording thread resolved, records the
        // prologue, applies the mutations it skipped and submits the prologue and the segment together.
        // False when the segment's items must run on this thread instead.
        internal bool JoinSegment(RenderSlice slice, SliceSegment segment)
        {
            try
            {
                if (segment is { Count: 0, Draws: 0 })
                {
                    _segmentsEmpty.Increment();
                    if (segment.Buffer is { } emptyBuffer)
                    {
                        _scheduler.DiscardRecording(emptyBuffer);
                    }
                    return false;
                }

                var validateStarted = RenderPhaseProfile.Enabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                // The segment's items take the mapping changes handed to the GPU queue before them, as items recorded here do.
                Recording.RunPendingOperations();
                // The checks look at the memory that these leave.
                foreach (var (address, size, includeLabels) in segment.Requests.PublicationsInFront)
                    CompleteOverlappingPublications(address, size, includeLabels);
                var valid = OwnBuffersAhead(segment.Requests) && ValidateSegment(slice, segment);
                if (RenderPhaseProfile.Enabled) _validateTicks.Add(System.Diagnostics.Stopwatch.GetTimestamp() - validateStarted);
                if (!valid) return Discard();
                if (segment.RecordsNothing)
                {
                    // The render loop submits an open batch when the guest sends nothing more, and a label of the segment can wait for that.
                    EnsureBatchedGuestCommands();
                    if (segment.Attached != segment.Count) Recording.RecordGuestCacheFlush();
                    _sliceItems.Add(segment.Count);
                    return true;
                }

                var prologueStarted = RenderPhaseProfile.Enabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                if (segment.Requests.WritesDeviceAddresses) _bufferCache.ExpectDeviceAddressWriter(RecordingHost.StoresFirst(segment.Requests.NewWriters));
                var (owners, imageWrites) = (_bufferCache.OwnerGeneration, CachedImage.CurrentGpuWriteSequence);
                RecordSlicePrologue(segment.Requests);
                if (RenderPhaseProfile.Enabled) _prologueTicks.Add(System.Diagnostics.Stopwatch.GetTimestamp() - prologueStarted);
                // The prologue can wait for a label, which runs what else has completed, or give an image its source: both can merge a buffer the segment
                // was recorded with. The old one is copied and retired in front of the segment, so what that writes would be lost.
                // Its stores are commands of its own, which name their buffer without a use of it.
                if (_bufferCache.OwnerGeneration != owners && !(_bufferCache.ValidateSliceBuffers(segment.Requests.Buffers) &&
                    segment.Requests.Stores.TrueForAll(store => store.Buffer is not { } buffer || _bufferCache.HoldsSliceStore(buffer, store.Address, store.Size))))
                {
                    _bufferCache.ReportsRunLater = false;
                    RefuseSegment(13);
                    return Discard();
                }

                // Only a segment that runs leaves them: the items of a refused one run again from the first. The segment can write an image behind the fill.
                foreach (var (begin, end, value, _, _) in segment.Requests.Fills.All) _bufferCache.NoteGpuFill(begin, end - begin, value, imageWrites);
                var uploads = _spareSubmissionResources is { Count: not 0 } spare ? spare.Pop() : new SubmissionUploadResources();
                uploads.DebugName = "SharpEmu slice";
                _batchResources.Add(uploads);
                _batchResources.AddRange(segment.Requests.Resources);
                if (segment.DrawCount != 0)
                {
                    if (_batchDrawCount == 0)
                    {
                        _batchOpenedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                    }

                    _batchDrawCount += segment.DrawCount;
                }

                using (RenderPhaseProfile.Measure(RenderPhaseProfile.Phase.QueueSubmit))
                {
                    if (segment.Requests.WritesDeviceAddresses) _bufferCache.NoteDeviceAddressWriter(segment.Requests.StoresForBindings);
                    NoteSliceHeapUse(segment.Requests);
                    _ = _scheduler.FlushDeferred([segment.Buffer!]);
                    _bufferCache.ReportsRunLater = false;
                }

                var firstQuery = _occlusionQueries?.RecordedCount(_occlusionQueueId) ?? 0;
                if (segment.QueryBlocks is { } blocks)
                {
                    segment.QueryBlocks = null;
                    foreach (var block in blocks)
                    {
                        _occlusionQueries!.Adopt(block, _occlusionQueueId);
                    }
                }

                EnsureBatchedGuestCommands();
                RequestGuestMemoryBarrier(RecordingHost.GlobalMemoryBarrier);
                // Every dump takes its place among the queries before anything between two dumps can submit and complete them.
                foreach (var (item, count) in segment.Dumps ?? [])
                {
                    QueueDump(slice.Items[item].Dump!, firstQuery + count);
                }

                slice.Submitted = true;
                _imageCache.ReturnHeldRows();
                _bufferCache.OnBatchSubmitted();
                _segmentsRecorded.Increment();
                _sliceItems.Add(segment.Count);
                if (segment.SerialReason is not null)
                {
                    _slicesSerial.Increment();
                }

                return true;
            }
            finally
            {
                if (segment.QueryBlocks is { } unused)
                {
                    segment.QueryBlocks = null;
                    unused.ForEach(_occlusionQueries!.ReturnBlock);
                }

                if (segment.Buffer is { } buffer)
                {
                    segment.Buffer = null;
                    slice.Host!.ReturnWorkerBuffer(buffer);
                }
            }

            bool Discard()
            {
                _segmentRefusals[_refusal].Increment();
                _slicesInvalid.Increment();
                _invalidByOrigin[slice.Origin].Increment();
                _invalidItems.Add(segment.Count);
                _scheduler.DiscardRecording(segment.Buffer!);
                return false;
            }
        }

        private bool OwnBuffersAhead(SliceRequests requests)
        {
            if (requests.BuffersAhead.Count == 0) return true;
            Recording.EndRendering();
            EnsureBatchedGuestCommands();
            return _bufferCache.OwnBuffersAhead(requests.BuffersAhead) || RefuseSegment(4);
        }

        // A clear that is due in front of a refused segment can be what refused it.
        private bool ValidateSegment(RenderSlice slice, SliceSegment segment) =>
            CheckSegment(slice, segment) || (ClearInFront(slice, segment) && CheckSegment(slice, segment));

        private bool CheckSegment(RenderSlice slice, SliceSegment segment)
        {
            // A new mapping can make a null binding stale. An unmap can invalidate a buffer or its copied bytes.
            var requests = segment.Requests;
            var mapping = GuestGpuMemoryHook.Current;
            var unmapped = false;
            if (slice.MappingVersion != (mapping?.SpanVersion ?? 0))
            {
                unmapped = slice.UnmapVersion != (mapping?.UnmapVersion ?? 0);
                if (requests.ReadsUnmappedMemory || (unmapped && !BindsMappedMemory(requests)))
                {
                    return RefuseSegment(0);
                }

                _segmentsKeptAcrossMaps.Increment();
            }

            // In front of everything that a flush could take back.
            var clears = false;
            foreach (ref readonly var use in CollectionsMarshal.AsSpan(requests.NativeColorUses)) clears |= ReadsBackNewClear(requests, use.Request);
            foreach (ref readonly var entry in CollectionsMarshal.AsSpan(requests.NativeColorEntries)) clears |= ReadsBackNewClear(requests, entry.Request);
            // Made here, they are in front of the checks, and one round of those is enough.
            if (clears) _ = ClearInFront(slice, segment);

            if (requests.NativeColorClears.Count != 0) ClearUnderImages(requests);
            if (!PublishInFront(requests)) return RefuseSegment(3);

            // First, because it can make or replace images the checks below look at.
            if (requests.Heaps.Count != 0 && (!PrepareSliceHeaps(segment) || _parkedUnderAccesses!.Exists(static image => image is { Registered: true, Parked: false })))
            {
                return RefuseSegment(12);
            }

            // A copy may now target keys a later item in this segment sampled. Replay it in stream order.
            if (requests.GpuWordCopies is { } copies)
            {
                foreach (var copy in copies)
                {
                    if (_imageCache.MayOverlapMetadata(copy.Address, copy.Size)) return RefuseSegment(1);
                    // The join itself can register native keys before submitting the segment.
                    foreach (ref readonly var entry in CollectionsMarshal.AsSpan(requests.NativeColorEntries))
                    {
                        var range = entry.Request.Description.Metadata.Range;
                        if (copy.Address < range.End && range.Address < copy.End) return RefuseSegment(1);
                    }

                    foreach (var (_, request, _) in requests.DccRedescriptions)
                        if (RangesOverlap(request.Description.Metadata.Range, copy)) return RefuseSegment(1);
                }
            }

            foreach (var (frontend, words) in requests.FrontendTextures)
            {
                if (!frontend.IsTexturePrepared(words, ordered: true, out _, out _))
                {
                    _frontendTexturesStale.Increment();
                    return RefuseSegment(2);
                }
            }

            var started = RenderPhaseProfile.Enabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            var valid = _imageCache.ValidateSliceImages(requests.Images, requests.LookupGeneration, requests.MetadataGeneration,
                requests.DepthClearKeys.Count != 0 ? requests.DepthClearKeys : null, out var changedNative, requests.ImageProof);
            var pendingHolds = !valid || requests.PendingMetadataWriter == 0 || PendingColorMetadataStillHolds(requests, changedNative);
            var imagesDone = RenderPhaseProfile.Enabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            if (RenderPhaseProfile.Enabled) _validateImageTicks.Add(imagesDone - started);
            if (!valid || !pendingHolds)
            {
                return RefuseSegment(valid ? 10 : 3);
            }

            if (requests.BufferSerial == _bufferCache.RegistrationSerial)
            {
                _validateBuffersSkipped.Increment();
            }
            else
            {
                // A read by address names no buffer, and the one the worker saw can be gone. Its successor can take in buffers that the segment names.
                foreach (var (address, size) in requests.SyncRanges)
                {
                    if (_bufferCache.HasBufferOwner(new GuestSpan(address, size))) continue;
                    Recording.EndRendering();
                    EnsureBatchedGuestCommands();
                    _ = _bufferCache.FindBuffer(address, size);
                }

                valid = _bufferCache.ValidateSliceBuffers(requests.Buffers);
            }

            valid = valid && requests.SparseBindings.TrueForAll(use => _bufferCache.SparseBindingHolds(use.Range, use.Binding));
            // Arena reads depend on the source bytes even when the buffer registry has not changed.
            if (valid && requests.ArenaReads is { } arenaReads)
            {
                valid = ValidateSliceArenaReads(requests, arenaReads, unmapped);
            }

            var buffersDone = RenderPhaseProfile.Enabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            if (RenderPhaseProfile.Enabled) _validateBufferTicks.Add(buffersDone - imagesDone);
            if (!valid)
            {
                return RefuseSegment(4);
            }

            if (changedNative) (_changedColors ??= []).Clear();
            foreach (ref readonly var use in CollectionsMarshal.AsSpan(requests.NativeColorUses))
            {
                var image = use.Image;
                ref readonly var request = ref use.Request;
                var range = request.Description.Metadata.Range;
                if (_bufferCache.HasGpuDirtyBytes(range.Address, range.Size) || !_imageCache.NativeColorClearSettled(image, request))
                {
                    if (!changedNative && ReappliesUnsettledColors)
                    {
                        changedNative = true;
                        (_changedColors ??= []).Clear();
                    }

                    if (changedNative)
                    {
                        var colors = _changedColors!;
                        if (colors.Count == 0 || colors[^1].Image != image ||
                            !SliceRequests.SameRequest(CollectionsMarshal.AsSpan(colors)[^1].Request, request))
                            colors.Add((image, request));
                        continue;
                    }
                    _nativeColorRechecksFailed.Increment();
                    return RefuseSegment(5);
                }
            }

            if (requests.ReadsVersion is not { } version ||
                (requests.ReadFrontendVersion == _translation.KnownFrontendImageVersion && ReadsUntouched(requests, version)))
            {
                _validateDeferredSkipped.Increment();
            }
            else
            {
                valid = ValidateDeferredItems(requests);
            }

            if (valid && requests.ItemReads.Count != 0)
                valid = requests.ItemReads.TrueForAll(item => ValidateWorkerReads(item.Reads, item.Sequence));
            if (RenderPhaseProfile.Enabled) _validateDeferredTicks.Add(System.Diagnostics.Stopwatch.GetTimestamp() - buffersDone);
            if (!valid)
            {
                return RefuseSegment(6);
            }

            if (requests.DepthClears.Count != 0 && !DepthClearsAppliable(requests))
            {
                return RefuseSegment(7);
            }

            if (requests.Stores.Count != 0 && !SliceStoresApply(requests))
            {
                return RefuseSegment(9);
            }

            foreach (ref readonly var use in CollectionsMarshal.AsSpan(requests.DccRedescriptions))
            {
                ref readonly var request = ref use.Request;
                if (request.Description.Metadata.NativeColorClear) continue;
                var keys = request.Description.Metadata.Range;
                if (HasPendingMemoryPublication(keys.Address, keys.Size) || !_imageCache.DccRedescriptionStillHolds(use.Image, request, use.MetadataBaseLayer))
                {
                    return RefuseSegment(11);
                }
            }

            // Last, so nothing refuses the segment after its entries are applied.
            if ((changedNative || requests.NativeColorEntries.Count != 0) && !ApplyNativeColorEntries(slice, segment, changedNative))
            {
                return RefuseSegment(8);
            }

            foreach (ref readonly var use in CollectionsMarshal.AsSpan(requests.DccRedescriptions))
            {
                if (use.Request.Description.Metadata.NativeColorClear) _imageCache.ApplyNativeColorClear(use.Image, use.Request);
                else _imageCache.RedescribeDcc(use.Image, use.Request);
            }

            return true;
        }

        // Whether work in front of the segment can have left a clear in the keys since the worker looked.
        private bool ReadsBackNewClear(SliceRequests requests, in ImageRequest request)
        {
            _imageCache.SynchronizeColorMetadata(request);
            return requests.MetadataGeneration != _imageCache.MetadataGeneration && _imageCache.MayHoldNativeClear(request);
        }

        private bool BindsMappedMemory(SliceRequests requests) =>
            !requests.CopiedIndirectArguments && requests.ItemReads.Count == 0 && requests.FrontendTextures.Count == 0 &&
            requests.Buffers.TrueForAll(use => _guestMemory.CanRead(use.Address, use.Size)) &&
            requests.SyncRanges.TrueForAll(range => _guestMemory.CanRead(range.Address, range.Size));

        private int _refusal;

        private bool RefuseSegment(int reason)
        {
            _refusal = reason;
            // Its programs do not write them now.
            _imageCache.ForgetRows();
            return false;
        }

        private bool SliceStoresApply(SliceRequests requests)
        {
            var sameBuffers = requests.BufferSerial == _bufferCache.RegistrationSerial;
            GpuBuffer? touched = null;
            foreach (var store in requests.Stores)
            {
                if (HoldsImageBytes(store.Address, store.Size) || _imageCache.MayOverlapMetadata(store.Address, store.Size) ||
                    TakesParkedImageUnder(requests, store.Address, store.Size))
                {
                    return false;
                }

                foreach (ref readonly var entry in CollectionsMarshal.AsSpan(requests.NativeColorEntries))
                {
                    var range = entry.Request.Description.Metadata.Range;
                    if (store.Address < range.End && range.Address < store.Address + store.Size)
                    {
                        return false;
                    }
                }

                if (store.Buffer is not { } buffer || (sameBuffers && ReferenceEquals(buffer, touched)))
                {
                    continue;
                }

                if (!_bufferCache.HoldsSliceStore(buffer, store.Address, store.Size))
                {
                    return false;
                }

                touched = buffer;
            }

            return true;
        }

        private static bool TakesParkedImageUnder(SliceRequests requests, ulong address, ulong size)
        {
            foreach (ref readonly var use in CollectionsMarshal.AsSpan(requests.Images))
                if (use.Expected.Parked && use.Expected.Overlaps(address, size)) return true;
            return false;
        }

        internal bool HoldsImageBytes(ulong address, ulong size) =>
            _bufferCache.MayHaveImageBytes(address, size) && _imageCache.QueryRegion(address, size).ImageBytes;

        private static readonly bool ArenaRangeStamps = Environment.GetEnvironmentVariable("SHARPEMU_ARENA_RANGE_STAMPS") != "0";
        private static readonly ThreadCounter _arenaReadsCompared = new();

        internal static long ArenaReadsCompared => _arenaReadsCompared.Take();

        private bool ValidateSliceArenaReads(SliceRequests requests, List<SliceArenaRead> reads, bool unmapped)
        {
            var gpuVersion = _bufferCache.GpuModifiedVersion;
            var publicationOrdinal = GuestPublicationOrdinal;
            var storedPages = _bufferCache.TrackedPages;
            Span<byte> scratch = stackalloc byte[256];
            foreach (var read in reads)
            {
                var address = read.Address;
                var size = read.Reservation.Size;
                var publicationsChanged = read.PublicationOrdinal != publicationOrdinal &&
                    _guestPublications.AddedSince(address, size, read.PublicationOrdinal);
                // The copy was taken of pages without a reported store, and a page that had one keeps it, so only a new page
                // since then needs the look.
                if ((read.StoredPages != storedPages && _bufferCache.MayHoldShaderStores(address, size)) ||
                    (read.Texel && _bufferCache.MayHaveImageBytes(address, size)))
                {
                    return false;
                }

                // Most copies are of pages the GPU never wrote, which need no look at its ranges. The version alone does not
                // tell: a write inside a range already marked leaves it as it is.
                var gpuWritten = _bufferCache.EverGpuWritten(address, size);
                if ((gpuWritten && _bufferCache.HasGpuDirtyBytes(address, size)) ||
                    (publicationsChanged && PlaceOfPublications(address, size, 0, read.Sequence) != PendingGuestPublications.Place.Clear))
                {
                    return false;
                }

                if (!unmapped && !publicationsChanged && (!gpuWritten || read.GpuVersion == gpuVersion ||
                    (ArenaRangeStamps && !_bufferCache.GpuRangeChanges.WrittenSince(address, size, read.GpuRangeChange))))
                {
                    continue;
                }

                // A write may already have landed in guest backing, or a remap replaced it. Compare the bytes at the draw's
                // stream position.
                _arenaReadsCompared.Increment();
                var rented = size > (ulong)scratch.Length ? ArrayPool<byte>.Shared.Rent((int)size) : null;
                try
                {
                    var current = (rented ?? scratch)[..(int)size];
                    if (!_commandThread!.ReadOverlayBefore(address, current, read.Sequence) || !requests.HoldsArenaCopy(read, current))
                    {
                        return false;
                    }
                }
                catch (SerialResolveRequiredException)
                {
                    return false;
                }
                finally
                {
                    if (rented is not null) ArrayPool<byte>.Shared.Return(rented);
                }
            }

            return true;
        }

        private static readonly bool ReappliesUnsettledColors = Environment.GetEnvironmentVariable("SHARPEMU_JOIN_UNSETTLED_COLORS") != "0";
        private List<(ResourceSlotIdentifier Image, ImageRequest Request)>? _changedColors;

        // Validate every entry before making any change. A clear may move to the prologue
        // only when the other recorded operations cannot observe it.
        private bool ApplyNativeColorEntries(RenderSlice slice, SliceSegment segment, bool changedNative)
        {
            var requests = segment.Requests;
            var clears = false;
            if (changedNative)
            {
                foreach (ref readonly var use in requests.ItemImages)
                    if (use.Request.Description.Metadata.NativeColorClear && !requests.HasNativeColor(use.Image, use.Request)) return false;
                foreach (ref readonly var use in CollectionsMarshal.AsSpan(_changedColors!))
                    if ((KeepsKeyOrder ? SharesKeysUnordered(requests, use.Image, use.Request) : SharesKeys(requests, use.Image, use.Request)) ||
                        !Appliable(use.Image, use.Request)) return false;
            }
            foreach (ref readonly var entry in CollectionsMarshal.AsSpan(requests.NativeColorEntries))
                if (!Appliable(entry.Image, entry.Request)) return false;

            if (changedNative)
                foreach (ref readonly var use in CollectionsMarshal.AsSpan(_changedColors!)) Apply(use.Image, use.Request);
            foreach (ref readonly var entry in CollectionsMarshal.AsSpan(requests.NativeColorEntries)) Apply(entry.Image, entry.Request);
            return true;

            bool Appliable(ResourceSlotIdentifier image, in ImageRequest request)
            {
                var keys = request.Description.Metadata.Range;
                if (_bufferCache.HasGpuDirtyBytes(keys.Address, keys.Size)) return false;
                switch (_imageCache.PredictNativeColorClear(image, request))
                {
                    case NativeColorClearPrediction.BadView:
                        return false;
                    case NativeColorClearPrediction.ClearCode:
                        var data = request.Description.Data;
                        if (HasPendingMemoryPublication(keys.Address, keys.Size) || HasPendingMemoryPublication(data.Address, data.Size) ||
                            !_bufferCache.HasBufferOwner(keys) || HoldsImageBytes(keys.Address, keys.Size) ||
                            (KeepsKeyOrder && SharesKeys(requests, image, request))) return false;
                        // Of the worker's own clears nothing in front of them sees the surface.
                        if (!requests.NativeColorClears.Contains(PendingNativeClears.KeyOf(image, request)) &&
                            (!changedNative || FindImageUse(requests, image, request) is not { } use || !CanApplyColorClear(slice, segment, use, keys))) return false;
                        clears = true;
                        break;
                }
                return true;
            }

            void Apply(ResourceSlotIdentifier image, in ImageRequest request)
            {
                if (clears)
                {
                    Recording.EndRendering();
                    EnsureBatchedGuestCommands();
                }

                _imageCache.ApplyNativeColorClear(image, request);
            }
        }

        private List<ImageSliceUse>? _clearedUse;

        // A clear of keys that lie under other images can hand those to the buffer. It goes in front of the checks, which then find what it left.
        private void ClearUnderImages(SliceRequests requests)
        {
            for (var index = 0; index < requests.NativeColorClears.Count; index++)
            {
                if (FindNativeUse(requests, requests.NativeColorClears[index]) is not { } use) continue;
                var keys = use.Request.Description.Metadata.Range;
                if (!HoldsImageBytes(keys.Address, keys.Size)) continue;
                var (reach, known) = (_imageCache.ReachOfWrite(keys), requests.NativeClearReaches[index]);
                if (reach.Address >= known.Address && reach.End <= known.End) _ = ClearInFront(requests, use);
            }
        }

        // The clears that work in front of the segment left behind the worker's look. Each goes in front of the segment when nothing in front of the first item
        // with the surface sees the surface, its keys or an image that the clear hands to the buffer. Reads by address or through a heap can see all of them.
        // True when there was one.
        private bool ClearInFront(RenderSlice slice, SliceSegment segment)
        {
            var requests = segment.Requests;
            var cleared = false;
            for (var index = 0; index < requests.ItemImages.Length; index++)
            {
                ref readonly var use = ref requests.ItemImages[index];
                ref readonly var request = ref use.Request;
                if (!request.Description.Metadata.NativeColorClear || !requests.HasNativeColor(use.Image, request) || !_imageCache.MayHoldNativeClear(request)) continue;
                var image = index;
                var front = requests.ItemMarks.FindLast(mark => mark.Images <= image);
                var (data, keys) = (request.Description.Data, request.Description.Metadata.Range);
                var reach = _imageCache.ReachOfWrite(keys);
                if (front.DeviceAddresses || front.Heaps != 0 || requests.SeesInFront(data, front) || requests.SeesInFront(reach, front) ||
                    ReadsBakedIn(slice, segment, data, keys)) continue;
                if (!ClearInFront(requests, use)) continue;
                _nativeClearsInFront.Increment();
                cleared = true;
            }

            return cleared;
        }

        private bool ClearInFront(SliceRequests requests, ImageSliceUse use)
        {
            var request = use.Request;
            (_clearedUse ??= []).Clear();
            _clearedUse.Add(use);
            CompleteOverlappingPublications(request.Description.Data.Address, request.Description.Data.Size, includeLabels: false);
            // An image that the clear before it handed over can lie on these keys, too.
            _imageCache.SynchronizeColorMetadata(request);
            if (!_imageCache.ValidateSliceImages(_clearedUse, requests.LookupGeneration, requests.MetadataGeneration, null, out _) ||
                _imageCache.PredictNativeColorClear(use.Image, request) != NativeColorClearPrediction.ClearCode) return false;
            Recording.EndRendering();
            EnsureBatchedGuestCommands();
            _imageCache.ApplyNativeColorClear(use.Image, request);
            return true;
        }

        private List<CachedImage>? _imagesToPublish;
        // What PublishInFront left aside. The heap can bring one of them back.
        private List<CachedImage>? _parkedUnderAccesses;

        // Work in front of the segment can have written an image since the worker looked, or made one. False when the segment uses its bytes in front of the item
        // that publishes it.
        private bool PublishInFront(SliceRequests requests)
        {
            var parked = _parkedUnderAccesses ??= [];
            parked.Clear();
            if (requests.PublishingPlaces != _imageCache.PublishingPlaces)
                foreach (var access in requests.AccessesWithoutImages)
                    if (_imageCache.MayPublishUnder(access.Address, access.Size)) return false;

            var found = _imagesToPublish ??= [];
            var unchanged = requests.LookupGeneration == _imageCache.LookupGeneration && requests.PublishingPlaces == _imageCache.PublishingPlaces;
            foreach (ref readonly var publication in CollectionsMarshal.AsSpan(requests.Publications))
            {
                if (unchanged && !publication.OverImages)
                {
                    _validatePublicationsSkipped.Increment();
                    continue;
                }

                _imageCache.FindImagesToPublish(publication.Address, publication.Size, publication.WholeImages, found, "Join");
                foreach (var image in found)
                {
                    if (requests.UsesBytesInFront(image, publication.InFront)) return false;
                    if (image.Parked) parked.Add(image);
                }

                if (found.TrueForAll(static image => image.Parked) && !_imageCache.OverlapsRegisteredHtile(publication.Address, publication.Size)) continue;
                Recording.EndRendering();
                EnsureBatchedGuestCommands();
                var dense = publication.Dense;
                using var scope = dense.Size != 0 ? GuestImageCache.DenseWrite(dense.Address, dense.Size) : default;
                if (publication.WholeImages) _imageCache.PublishImagesUnderFormattedWrite(publication.Address, publication.Size, publication.ComputeStage);
                else if (publication.Written) _imageCache.PublishImagesUnderRawWrite(publication.Address, publication.Size);
                else _imageCache.PublishImagesUnderRawRead(publication.Address, publication.Size);
            }

            _imageCache.HoldRows();
            return true;
        }

        private static ImageSliceUse? FindNativeUse(SliceRequests requests, in NativeClearKey key)
        {
            foreach (ref readonly var use in requests.ItemImages)
                if (use.Request.Description.Metadata.NativeColorClear && PendingNativeClears.KeyOf(use.Image, use.Request) == key) return use;
            return null;
        }

        private static ImageSliceUse? FindImageUse(SliceRequests requests, ResourceSlotIdentifier image, in ImageRequest request)
        {
            foreach (ref readonly var use in CollectionsMarshal.AsSpan(requests.Images))
                if (use.Image == image && SliceRequests.SameRequest(use.Request, request)) return use;
            return null;
        }

        private static bool SharesKeys(SliceRequests requests, ResourceSlotIdentifier image, in ImageRequest request)
        {
            var keys = ColorMetadataRange(request.Description);
            foreach (ref readonly var use in requests.ItemImages)
                if ((use.Image != image || !SliceRequests.SameRequest(use.Request, request)) &&
                    (RangesOverlap(keys, ColorMetadataRange(use.Request.Description)) || RangesOverlap(keys, ColorMetadataRange(use.Expected.Description))))
                    return true;
            return requests.GpuWordCopies?.Exists(copy => RangesOverlap(keys, copy)) == true;
        }

        // The registrations and descriptions of one image's keys are applied in the order of their uses; another image, a use
        // that does not name the keys and a copy into them have no place in that order.
        private static bool SharesKeysUnordered(SliceRequests requests, ResourceSlotIdentifier image, in ImageRequest request)
        {
            var keys = ColorMetadataRange(request.Description);
            foreach (ref readonly var use in requests.ItemImages)
            {
                var requested = RangesOverlap(keys, ColorMetadataRange(use.Request.Description));
                if (use.Image == image
                    ? !requested && RangesOverlap(keys, ColorMetadataRange(use.Expected.Description))
                    : requested || RangesOverlap(keys, ColorMetadataRange(use.Expected.Description)))
                    return true;
            }

            return requests.GpuWordCopies?.Exists(copy => RangesOverlap(keys, copy)) == true;
        }

        // A clear the join records ahead of the segment needs the area of its view's first rendering, and no other use of its
        // image in the segment: a sampled use there, or an earlier one through the bindless heap, would see the clear before
        // its turn.
        private bool DepthClearsAppliable(SliceRequests requests)
        {
            foreach (var entry in requests.DepthClears)
            {
                var pending = _imageCache.PendingHtileClears(entry.Htile, entry.BaseLayer, entry.HasArea ? entry.Layers : entry.View.LayerCount);
                if (entry.LoadsStencil && (pending & ImageAspectFlags.StencilBit) != 0)
                {
                    return false;
                }

                if ((pending & ImageAspectFlags.DepthBit) == 0)
                {
                    continue;
                }

                if (!entry.HasArea || (entry.AfterHeapRead && entry.Expected.HeapChanged is not null))
                {
                    return false;
                }

                foreach (ref readonly var use in CollectionsMarshal.AsSpan(requests.Images))
                {
                    if (use.Image == entry.Image && use.Request.Role != ImageRole.DepthTarget)
                    {
                        return false;
                    }
                }
            }

            return true;
        }

        // Whether nothing changed hands and nothing was queued since where any item read, so that no item has to be looked at.
        private bool ReadsUntouched(SliceRequests requests, long version)
        {
            var published = requests.ReadPublications != _guestPublications.Ordinal;
            var (gpuChanges, hostWrites) = (_bufferCache.GpuRangeChanges, _bufferCache.HostWrites);
            if (!published && version == gpuChanges.Ordinal && requests.ReadHostWrites == hostWrites.Ordinal) return true;
            const int shift = HostWriteStamps.GranuleShift;
            foreach (var piece in requests.ReadPieces)
                if (gpuChanges.WrittenSince(piece << shift, 1 << shift, version) || hostWrites.WrittenSince(piece << shift, 1 << shift, requests.ReadHostWrites) ||
                    (published && _guestPublications.AddedSince(piece << shift, 1 << shift, requests.ReadPublications))) return false;
            return true;
        }

        private bool ValidateDeferredItems(SliceRequests requests)
        {
            var frontendVersion = _translation.KnownFrontendImageVersion ?? 0;
            foreach (ref readonly var item in CollectionsMarshal.AsSpan(requests.DeferredReads))
            {
                if (item.FrontendVersion != frontendVersion || !ValidateWorkerReads(item.Reads, item.Sequence))
                {
                    return false;
                }
            }

            // A guest thread can invalidate image normalization while the join checks the reads.
            return frontendVersion == (_translation.KnownFrontendImageVersion ?? 0);
        }

        internal void FinishSlice(RenderSlice slice)
        {
            slice.Done.Wait();
            _slicesRecorded.Increment();
            _scheduler.NoteSliceJoined(slice.Generation);
            RetireSliceDescriptorPools(slice);
            if (slice.Chunks.Count == 0)
            {
                return;
            }

            var chunks = slice.Chunks;
            var arenas = _arenaPool!;
            slice.Chunks = [];
            if (slice.Submitted)
            {
                _scheduler.QueueCompletionAction(() =>
                {
                    if (ReferenceEquals(_arenaPool, arenas))
                    {
                        chunks.ForEach(arenas.Return);
                    }
                });
            }
            else
            {
                chunks.ForEach(arenas.Return);
            }
        }

        private void RetireSliceDescriptorPools(RenderSlice slice)
        {
            if (slice.DescriptorPools.Count == 0)
            {
                return;
            }

            var pools = slice.DescriptorPools;
            var stock = _descriptorPoolStock!;
            slice.DescriptorPools = [];
            if (slice.Submitted)
            {
                _scheduler.QueueCompletionAction(() => pools.ForEach(stock.Return));
            }
            else
            {
                pools.ForEach(stock.Return);
            }
        }

        private readonly List<GuestSpan> _prologueWindowSpans = [];

        private void RecordSlicePrologue(SliceRequests requests)
        {
            Recording.EndRendering();
            EnsureBatchedGuestCommands();
            // A page can be mapped, its buffer retired or its entry taken out after the worker checked its snapshot.
            // Restore coverage before the sweep uploads new buffers. The shader uses the live page table.
            if (requests.UncountedStarts is { Count: > 0 } starts &&
                (_bufferCache.HasLeftPages || requests.BufferSerial != _bufferCache.RegistrationSerial || requests.MappingVersion != (GuestGpuMemoryHook.Current?.SpanVersion ?? 0)))
            {
                foreach (var start in starts) _bufferCache.HoldDeviceAddressWindow(start);
            }
            if (requests.MarksCalls) PollCallMarks();
            RequestGuestMemoryBarrier(RecordingHost.GlobalMemoryBarrier);
            _bufferCache.CopyStoredPages();
            _bufferCache.ReportsRunLater = true;
            var uploadsBefore = _bufferCache.UploadsRecorded;
            var pairsBefore = _bufferCache.UploadBarrierPairs;
            var prologueTick = _scheduler.CurrentTick;
            _bufferCache.BeginUploadBatch();
            try
            {
                // A worker captured these spans before this thread ran the relay's mapping changes between items.
                // A guest munmap among them marks the buffers it covered CPU-dirty, and sweeping the captured spans
                // then reads memory that is gone. Use the spans current at the join.
                var (spans, mapping) = (requests.BdaSpans, requests.BdaMapping);
                if (spans is not null && GuestGpuMemoryHook.Current is { } memory)
                {
                    spans = Recording.DeviceAddressSpans(memory);
                    mapping = Recording.DeviceAddressSpanMapping;
                }

                if (requests.NeedsBdaSweep && spans is not null)
                {
                    if (!requests.BdaFullSweep && requests.BdaWindows.Count != 0)
                    {
                        GuestBufferCache.ClipSpansToWindows(spans, requests.BdaWindows, _prologueWindowSpans);
                        Recording.PrepareWindows(_prologueWindowSpans, mapping, requests.FiniteWindows, requests.FiniteProof);
                    }
                    else
                    {
                        _bufferCache.PrepareBda(spans, mapping);
                    }
                }
                else if (requests.NeedsBdaTouch && spans is not null)
                {
                    _bufferCache.PrepareBoundedBda(spans, mapping);
                }

                foreach (var (address, size) in requests.SyncRanges)
                {
                    SynchronizeAddressedRange(address, size);
                }

                _bufferCache.ApplyRecordedBufferUses(requests.Buffers, requests.BufferSerial, requests.CleanBufferEpoch,
                    _guestPublications, requests.Graphics, requests.BufferReadPlan, requests.LeftBuffers);
            }
            finally
            {
                _bufferCache.EndUploadBatch();
            }

            if (GpuSyncProfile.Enabled)
            {
                BarrierTally.PrologueUploads.Add(_bufferCache.UploadsRecorded - uploadsBefore);
                BarrierTally.PrologueUploadPairs.Add(_bufferCache.UploadBarrierPairs - pairsBefore);
            }

            var images = CollectionsMarshal.AsSpan(requests.Images);
            while (!images.IsEmpty)
            {
                images = images[_imageCache.TouchSliceTextures(images)..];
                if (images.IsEmpty) break;
                ref readonly var use = ref images[0];
                _imageCache.ApplySliceUse(use.Image, use.Request, use.Depth, requests.DepthClearOf(in use));
                images = images[1..];
            }

            // The segment's depth binds mark their HTile here, in stream order: a read the render thread records later publishes them.
            Recording.ApplySliceHtileMarks(requests.HtileMarks);

            // After the image uses, so a refresh from guest memory comes before the clear, as before a load-op clear.
            if (requests.DepthClears.Count != 0)
            {
                Recording.ApplySliceDepthClears(requests.DepthClears);
            }

            // The trailing command buffer executes in the tick that submits the completed prologue.
            if (prologueTick != _scheduler.CurrentTick)
                foreach (ref readonly var use in CollectionsMarshal.AsSpan(requests.Buffers)[..^requests.LeftBuffers])
                    if (use.Written) _bufferCache.NoteShaderWriteAfterSubmit(use.Buffer, use.Address, use.Size, use.ReportsPages);

            foreach (var store in requests.Stores)
            {
                if (store.Buffer is { } buffer)
                {
                    buffer.NoteGpuWrite(buffer.Offset(store.Address), store.Size, PipelineStageFlags.TransferBit);
                }
            }
        }
    }

    private sealed partial class RecordingHost : IRenderingState
    {
        private readonly bool _worker;
        private RecordingBuffer? _workerBuffer;
        private long _itemSequence;
        private readonly ConcurrentBag<RecordingBuffer>? _spareBuffers;
        private WorkerCommandPools? _workerPools;
        private readonly SliceArena? _arena;
        private readonly SliceDescriptorHeap? _sliceDescriptors;
        private readonly SliceHazards? _hazards;
        private readonly RenderRecorder? _workerRecorder;
        private readonly Dictionary<CachedImage, ImageBindingState> _workerBindings = new(ReferenceEqualityComparer.Instance);

        private SliceSegment? _segment;
        private long SegmentSerial => _segment?.Serial ?? -1;
        private BufferSnapshot _buffers = BufferSnapshot.Empty;
        private int _sliceDrawCount;

        bool IRenderingState.IsRendering => _renderingActive;

        void IRenderingState.EndRendering() => EndRendering();

        bool IRenderingState.TryDeferUntilRenderingEnds(PipelineStageFlags sourceStages, PipelineStageFlags destinationStages, List<ImageMemoryBarrier2> barriers) =>
            TryDeferUntilRenderingEnds(sourceStages, destinationStages, barriers);

        private static SerialRequiredException Serial(string reason, bool resumable = false) => new(reason, resumable);

        private SliceRequests Requests => _segment?.Requests ?? throw SubmissionScheduler.Fatal("The recording host is not recording a slice.");

        private readonly AgcExports.CommandStreamTranslation.SliceResolver _sliceResolver = new();
        private long _landingDeadline;

        // Bytes a GPU write still owned when a draw resolved can land while the worker is ahead: it waits for them, up to 4 ms a
        // slice and not while the render thread waits for this slice, and resolves the draw again.
        private bool CanRecordDeferred(AgcExports.DeferredWork work, RenderSlice slice)
        {
            var ready = _presenter._translation.CanRecordDeferred(work, _sliceResolver);
            var spinner = new SpinWait();
            while (!ready && AgcExports.CommandStreamTranslation.BlockedRead(work) is { Size: > 0 } read)
            {
                while (_presenter.IsGpuOwnedForWorkerRead(read.Address, read.Size))
                {
                    if (_landingDeadline == 0) _landingDeadline = System.Diagnostics.Stopwatch.GetTimestamp() + System.Diagnostics.Stopwatch.Frequency / 250;
                    if (Volatile.Read(ref slice.Awaited) || System.Diagnostics.Stopwatch.GetTimestamp() > _landingDeadline) return false;
                    spinner.SpinOnce(sleep1Threshold: -1);
                }

                ready = _presenter._translation.CanRecordDeferred(work, _sliceResolver, again: true);
            }

            return ready;
        }

        internal void RecordSlice(RenderSlice slice)
        {
            slice.Host = this;
            _landingDeadline = 0;
            _handedBackWrite = 0;
            _failedSliceLookups.Clear();
            _buffers = _bufferCache.Snapshot;
            SliceSegment? segment = null;
            slice.Resume = slice.Items.Count;
            // Where a batch goes on in a new segment.
            var firstDraw = 0;
            try
            {
                for (var index = 0; index < slice.Items.Count; index++)
                {
                    var again = false;
                    Volatile.Write(ref slice.ItemsStarted, index + 1);
                    var started = RenderPhaseProfile.Enabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                    _deferredMetadataForItem = false;
                    try
                    {
                        // The first item that reads the bindless heap makes it, which only the render thread can.
                        var work = slice.Items[index].Work;
                        var isStore = slice.Items[index].Kind == CommandThread.Kind.Write;
                        GpuBuffer? storeBuffer = null;
                        var reason = work is null ? isStore ? SliceStoreRefusal(slice.Items[index], segment, out storeBuffer) : null
                            : !CanRecordDeferred(work, slice) ? "unresolved draw"
                            : !_presenter.HasBindlessHeap && AgcExports.CommandStreamTranslation.ReadsBindlessHeap(work) ? "bindless heap"
                            : AgcExports.CommandStreamTranslation.TessellationOf(work) is { } tessellated && !RenderRecorder.HullRunsAgain(tessellated) ? "hull counts" : null;
                        if (reason is not null)
                        {
                            if (RenderPhaseProfile.Enabled) Interlocked.Increment(ref _serialReasons.GetOrAdd(reason, static _ => new StrongBox<long>()).Value);
                            if (segment is null)
                            {
                                slice.Segments.Enqueue(new SliceSegment(_presenter.RentSliceRequests()) { First = index, SerialReason = reason });
                                slice.Progress.Set();
                            }
                            else
                            {
                                segment.SerialReason = reason;
                                EndSegment(slice, segment);
                                segment = null;
                            }

                            continue;
                        }

                        if (segment is null)
                        {
                            _segmentFirstSequence = slice.Items[index].Sequence;
                            segment = BeginSegment(index);
                            segment.Requests.MappingVersion = slice.MappingVersion;
                            segment.Requests.Graphics = slice.Items[0].Graphics;
                            _writerScopes = segment.Requests.Graphics;
                            if (segment.Requests.Graphics) segment.Requests.ImageProof = new SliceImageValidationProof(_imageCache);
                        }
                        MarkItem(segment.Requests);
                        if (work is null)
                        {
                            if (isStore) RecordSliceStore(slice.Items[index], storeBuffer);
                            else if (slice.Items[index].Dump is { Clock: true } clock) _presenter._endOfPipeClock!.Record(_workerBuffer!, clock.Query);
                            else if (slice.Items[index].Dump is not null) RecordSliceDump(segment, index);
                            segment.Attached++;
                            segment.Count++;
                            continue;
                        }

                        _hazards!.AfterHeapRead = segment.Requests.Heaps.Count != 0;
                        _itemSequence = slice.Items[index].Sequence;
                        NoteGuestSyncs(slice.Items[index].GuestSyncs);
                        if (work is SharpEmu.Libs.Agc.AgcExports.GlobalBarrierWork)
                        {
                            RecordGuestCacheFlush();
                        }
                        else if (work is DirectBatch batch)
                        {
                            RecordSliceBatch(batch, Math.Max(batch.First, firstDraw));
                        }
                        else
                        {
                            RecordHullsAhead(slice, index);
                            _presenter._translation.RunDeferred(work, _workerRecorder!);
                        }

                        segment!.Count++;
                        segment.HasWork |= work is not SharpEmu.Libs.Agc.AgcExports.GlobalBarrierWork;
                        var release = AgcExports.CommandStreamTranslation.ReleaseSequence(work);
                        segment.ReleaseTo = Math.Max(release, segment.ReleaseTo);
                        NoteReadsVersion(segment.Requests, work);

                        // Only the worker can seal a prefix. The untouched tail is safe to queue again.
                        if (segment.Count >= CommandThread.MinimumSliceItems &&
                            slice.Items.Count - index - 1 >= CommandThread.RestChunkItems && Volatile.Read(ref slice.YieldRequested))
                        {
                            slice.Resume = index + 1;
                            segment.YieldedPrefix = true;
                            break;
                        }

                        if (Volatile.Read(ref slice.TakeoverRequested))
                        {
                            var taken = InlineShare(slice.Items.Count - index - 1, segment);
                            if (taken >= 0)
                            {
                                Volatile.Write(ref slice.TakeoverRequested, false);
                                segment.InlineAfter = taken;
                                EndSegment(slice, segment);
                                segment = null;
                                index += taken;
                                Volatile.Write(ref slice.ItemsStarted, index + 1);
                            }
                        }
                    }
                    catch (SerialRequiredException serial)
                    {
                        DropRequests(segment!.Requests);
                        if (RenderPhaseProfile.Enabled) Interlocked.Increment(ref _serialReasons.GetOrAdd(serial.Message, static _ => new StrongBox<long>()).Value);
                        if (serial.BeginsSegment)
                        {
                            (again, firstDraw) = (true, segment.Draws);
                            EndSegment(slice, segment);
                            segment = null;
                            continue;
                        }

                        segment.SerialReason = serial.Message;
                        segment.StopsRecording = !serial.Resumable;
                        EndSegment(slice, segment);
                        segment = null;
                        if (!serial.Resumable || index + 1 == slice.Items.Count)
                        {
                            slice.Resume = index + 1;
                            if (!serial.Resumable && serial.RestAfter != 0)
                                _presenter._commandThread!.NoteRestAfter(slice, serial.RestAfter);

                            break;
                        }
                    }
                    finally
                    {
                        if (RenderPhaseProfile.Enabled)
                            Diagnostics.ItemCostTally.Note(slice.Items[index].Work?.CostKind ?? Diagnostics.ItemCostTally.Other,
                                Diagnostics.ItemCostTally.Record, System.Diagnostics.Stopwatch.GetTimestamp() - started);
                        if (again) index--;
                        else firstDraw = 0;
                    }
                }

                if (segment is not null)
                {
                    EndSegment(slice, segment);
                }
            }
            finally
            {
                slice.Chunks = _arena!.TakeChunks();
                slice.DescriptorPools = _sliceDescriptors!.TakePools();
                _segment = null;
            }
        }

        // As CommandThread.RecordHullsAhead does for the draws that the render thread records. A draw that has to make the bindless heap ends the batch.
        private void RecordHullsAhead(RenderSlice slice, int index)
        {
            var first = slice.Items[index];
            for (var next = index; next < slice.Items.Count && slice.Items[next] is { Work: { } work } item && item.OrderPoint == first.OrderPoint &&
                item.GuestSyncs == first.GuestSyncs && (_presenter.HasBindlessHeap || !AgcExports.CommandStreamTranslation.ReadsBindlessHeap(work)) &&
                _workerRecorder!.TryAddHull(AgcExports.CommandStreamTranslation.TessellationOf(work)); next++)
            {
            }

            _workerRecorder!.RecordHullRun();
        }

        internal readonly record struct RequestMark(int DepthClears, int HtileMarks, int MetadataUses, long MetadataWriter, int ColorUses, int ColorEntries,
            int ColorClears, int DccRedescriptions, int Images, int Buffers, int SyncRanges, int NewWriters, int Publications,
            int AccessesWithoutImages, int Stores, int WordCopies, int Heaps, bool DeviceAddresses, int UncountedStarts, int ImageWrites)
        {
            public RequestMark(SliceRequests requests) : this(requests.DepthClears.Count, requests.HtileMarks.Count, requests.PendingColorMetadataUses?.Count ?? 0,
                requests.PendingMetadataWriter, requests.NativeColorUses.Count, requests.NativeColorEntries.Count, requests.NativeColorClears.Count,
                requests.DccRedescriptions.Count, requests.Images.Count, requests.Buffers.Count, requests.SyncRanges.Count, requests.NewWriters.Count,
                requests.Publications.Count, requests.AccessesWithoutImages.Count, requests.Stores.Count, requests.GpuWordCopies?.Count ?? 0, requests.Heaps.Count,
                requests.UsesDeviceAddresses, requests.UncountedStarts?.Count ?? 0, requests.ImageWrites.Count)
            {
            }
        }

        // In front of the item, or the draw of a batch, that the worker records.
        private RequestMark _mark;

        private void MarkItem(SliceRequests requests) => requests.ItemMarks.Add(_mark = new RequestMark(requests));

        // The render thread runs what the worker could not record, so the clears it asked for leave the segment.
        private void DropRequests(SliceRequests requests)
        {
            var clears = requests.DepthClears.Count - _mark.DepthClears;
            requests.DepthClears.RemoveRange(_mark.DepthClears, clears);
            requests.DepthClearKeys.RemoveRange(_mark.DepthClears, clears);
            requests.HtileMarks.RemoveRange(_mark.HtileMarks, requests.HtileMarks.Count - _mark.HtileMarks);
            requests.NativeColorUses.RemoveRange(_mark.ColorUses, requests.NativeColorUses.Count - _mark.ColorUses);
            requests.NativeColorEntries.RemoveRange(_mark.ColorEntries, requests.NativeColorEntries.Count - _mark.ColorEntries);
            requests.NativeColorClears.RemoveRange(_mark.ColorClears, requests.NativeColorClears.Count - _mark.ColorClears);
            requests.NativeClearReaches.RemoveRange(_mark.ColorClears, requests.NativeClearReaches.Count - _mark.ColorClears);
            requests.DccRedescriptions.RemoveRange(_mark.DccRedescriptions, requests.DccRedescriptions.Count - _mark.DccRedescriptions);
            requests.NewWriters.RemoveRange(_mark.NewWriters, requests.NewWriters.Count - _mark.NewWriters);
            if (requests.UncountedStarts is { } starts) starts.RemoveRange(_mark.UncountedStarts, starts.Count - _mark.UncountedStarts);
            requests.Publications.RemoveRange(_mark.Publications, requests.Publications.Count - _mark.Publications);
            requests.AccessesWithoutImages.RemoveRange(_mark.AccessesWithoutImages, requests.AccessesWithoutImages.Count - _mark.AccessesWithoutImages);
            DropPendingColorMetadata(requests, _mark.MetadataUses, _mark.MetadataWriter);
            requests.LeftImages = requests.Images.Count - _mark.Images;
            requests.LeftBuffers = requests.Buffers.Count - _mark.Buffers;
        }

        private readonly ResolvedDraw _batchDraw = new();

        private void RecordSliceBatch(DirectBatch batch, int first)
        {
            _itemSequence = batch.Sequence;
            for (var index = first; index < batch.Published; index++)
            {
                MarkItem(Requests);
                _batchDraw.Reset();
                DirectDraws.Fill(_batchDraw, in batch.Draws[index], batch.Words + batch.Draws[index].Words);
                _hazards!.AfterHeapRead = Requests.Heaps.Count != 0;
                _workerRecorder!.RecordBatchDraw(_batchDraw, index);
                _segment!.Draws = index + 1 < batch.Published ? index + 1 : 0;
            }
        }

        private readonly List<(ulong Start, ulong End, bool Backed)> _segmentStores = [];
        private int _storeRunFirst;
        private long _storeRunBarriers;

        // Gives the buffer that holds the range, too. Another thread can make one at any time, so the store is recorded with what was found here.
        private string? SliceStoreRefusal(CommandThread.Item store, SliceSegment? segment, out GpuBuffer? buffer)
        {
            var address = store.Address;
            var size = (ulong)store.Length;
            buffer = null;
            if (_presenter.HoldsImageBytes(address, size))
            {
                return "slice store image";
            }

            if (_imageCache.MayOverlapMetadata(address, size))
            {
                return "slice store metadata";
            }

            if (!_buffers.TryFind(address, size, out buffer, out _) && (buffer = _bufferCache.FindBufferAhead(address, size, out var overlaps)) is null)
            {
                return overlaps || _buffers.Overlaps(address, size) ? "slice store split" : null;
            }

            // One in front of the program that brought the buffer has gone to guest memory alone. It lands behind the segment and would cover what that records
            // of this one. A held store records nothing.
            if (segment is not null && store.Action is null && OverlapsSegmentStore(address, size, unbackedOnly: true)) return "slice store over a store";
            return ((address | size) & 3) != 0 ? "slice store alignment" : null;
        }

        private void RecordSliceStore(CommandThread.Item store, GpuBuffer? buffer)
        {
            var address = store.Address;
            var size = (ulong)store.Length;
            // A held store participates in hazard checks but only its publication may write the bytes.
            if (buffer is not null && !_buffers.TryFind(address, size, out _, out _)) UseBufferAhead(buffer);
            var backed = buffer is not null && store.Action is null;
            if (backed)
            {
                RecordSliceStoreUpdate(buffer!, address, store.Data.AsSpan(0, store.Length));
                _sliceStoreUpdates.Increment();
            }

            Requests.Stores.Add(new SliceStore(address, size, backed ? buffer : null));
            _segmentStores.Add((address, address + size, backed));
            Requests.Fills.Remove(address, size);
            _sliceStores.Increment();
        }

        private void RecordSliceStoreUpdate(GpuBuffer buffer, ulong address, ReadOnlySpan<byte> data)
        {
            var recording = _workerBuffer!;
            var extendsRun = _storeRunFirst < _segmentStores.Count && recording.RecordedBarriers == _storeRunBarriers &&
                !OverlapsSegmentStore(address, (ulong)data.Length, _storeRunFirst);
            if (!extendsRun)
            {
                EndRendering(ScopeBreak.SliceStore);
                RequestGuestMemoryBarrier(GlobalMemoryBarrier);
                _storeRunFirst = _segmentStores.Count;
                _sliceStoreRuns.Increment();
            }

            var command = extendsRun ? BeginBatchedGuestStateCommands() : BeginBatchedGuestCommands();
            using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
            {
                fixed (byte* bytes = data)
                {
                    _vk.CmdUpdateBuffer(command, buffer.Handle, buffer.Offset(address), (ulong)data.Length, bytes);
                }
            }

            NoteSliceWrite(buffer, isWritten: true);
            if (!extendsRun)
            {
                RequestGuestMemoryBarrier(GlobalMemoryBarrier);
                _storeRunBarriers = recording.RecordedBarriers;
            }
        }

        private void TransitionForHeapRead()
        {
            var barriers = _hazards!.TransitionForHeapRead(_isTarget ??= image => BindingOf(image).IsTarget, out var source);
            if (barriers.Count != 0)
            {
                RecordImageBarriers(barriers, source, SliceHazards.StagesOf(AccessFlags.ShaderReadBit), BeginBatchedGuestStateCommands());
            }
        }

        private Func<CachedImage, bool>? _isTarget;

        // The call records as the item will find them; the join reads them again. Images and samplers of records get elements of
        // the bindless heap, which only the render thread gives.
        private (uint[] Words, DeviceAddressRange[] Ranges) PrepareCallRecordsForSlice(ShaderProgramInfo program, ShaderStageResources stage)
        {
            if (program.CallRecordCallees.Any(static callee => callee.Fields.Length != 0)) throw Serial("call records", resumable: true);
            ICommandStreamHost host = _presenter;
            var reads = new ResolveReadLog();
            host.BeginWorkerResolve(_itemSequence, reads);
            try
            {
                var prepared = _presenter.PrepareCallRecordsSpanned(program, stage);
                Requests.ItemReads.Add((reads, _itemSequence));
                return prepared;
            }
            catch (SerialResolveRequiredException)
            {
                throw Serial("call records", resumable: true);
            }
            finally
            {
                host.EndWorkerResolve();
            }
        }

        // Where the elements of the item's heaps are now. The join brings them up to date (PrepareSliceHeaps).
        private void WriteHeapViewsForSlice(ReadOnlySpan<BindlessHeapDescriptor> heaps, Span<uint> words)
        {
            foreach (ref readonly var heap in heaps)
            {
                var view = _presenter.ReserveHeapView(heap) ?? throw Serial("heap view", resumable: true);
                (words[0], words[1]) = (view.Word0, view.Word1);
                words = words[(int)HeapView.DwordCount..];
                if (!Requests.Heaps.Contains((heap, view))) Requests.Heaps.Add((heap, view));
            }
        }

        private bool OverlapsSegmentStore(ulong address, ulong size, int first = 0, bool unbackedOnly = false)
        {
            var end = size > ulong.MaxValue - address ? ulong.MaxValue : address + size;
            foreach (ref readonly var store in CollectionsMarshal.AsSpan(_segmentStores)[first..])
            {
                if ((!unbackedOnly || !store.Backed) && address < store.End && store.Start < end)
                {
                    return true;
                }
            }

            return false;
        }

        // A wait or release of the guest orders what the draws of the open scope stored, as a flush does.
        internal void NoteGuestSyncs(long count)
        {
            if (_renderingWritesMemory && count != _chain.GuestSyncs) EndRendering(ScopeBreak.GuestFlush);
            _chain.NoteGuestSyncs(count);
        }

        internal void RecordGuestCacheFlush()
        {
            if (_renderingWritesMemory) EndRendering(ScopeBreak.GuestFlush);
            _chain.NoteGuestFlush();
            // Inside a rendering scope whose draws only wrote attachments, the barrier matters only
            // to what runs after the scope: everything before the scope is ordered by the barrier
            // BeginRendering records, and a draw that stores to memory ends a deferred scope first.
            if (DeferGlobalBarriers && _renderingActive)
            {
                _globalBarrierAfterRendering = true;
                return;
            }

            EndRendering(ScopeBreak.GuestFlush);
            if (BatchBarriers)
            {
                RequestGuestMemoryBarrier(GlobalMemoryBarrier);
                return;
            }

            _presenter.RecordGlobalBarrier(BeginBatchedGuestCommands());
        }

        private static void NoteReadsVersion(SliceRequests requests, AgcExports.DeferredWork work)
        {
            ResolveReadLog reads;
            long sequence;
            long frontendVersion;
            if (work is AgcExports.DeferredDraw draw)
            {
                sequence = draw.Sequence;
                reads = draw.Reads;
                frontendVersion = draw.FrontendImageVersion;
            }
            else if (work is AgcExports.DeferredDispatch { Cancelled: false } dispatch)
            {
                sequence = dispatch.Sequence;
                reads = dispatch.Reads;
                frontendVersion = dispatch.FrontendImageVersion;
            }
            else
            {
                return;
            }

            requests.DeferredReads.Add((reads, sequence, frontendVersion));
            reads.CollectPieces(requests.ReadPieces);
            var first = requests.ReadsVersion is null;
            requests.ReadsVersion = Math.Min(requests.ReadsVersion ?? reads.Version, reads.Version);
            requests.ReadPublications = first ? reads.Publications : Math.Min(requests.ReadPublications, reads.Publications);
            requests.ReadHostWrites = first ? reads.HostWrites : Math.Min(requests.ReadHostWrites, reads.HostWrites);
            requests.ReadFrontendVersion = first ? frontendVersion : Math.Min(requests.ReadFrontendVersion, frontendVersion);
        }

        internal bool WaitForWork(SemaphoreSlim available)
        {
            if (_workerPools?.NeedsSweep != true)
            {
                available.Wait();
                return true;
            }
            if (available.Wait(1000)) return true;
            _workerPools.Sweep(_spareBuffers!, Environment.TickCount64);
            return false;
        }

        private SliceSegment BeginSegment(int first)
        {
            _segmentStartExecuted = _presenter._commandThread!.Executed;
            _segmentStores.Clear();
            _storeRunFirst = int.MaxValue;
            var segment = new SliceSegment(_presenter.RentSliceRequests())
            {
                First = first,
                Opened = System.Diagnostics.Stopwatch.GetTimestamp(),
            };
            segment.Requests.BufferSerial = _buffers.Serial;
            segment.Requests.CleanBufferEpoch = _bufferCache.CpuDirtyEpoch;
            segment.Requests.LookupGeneration = _imageCache.LookupGeneration;
            segment.Requests.PublishingPlaces = _imageCache.PublishingPlaces;
            segment.Requests.MetadataGeneration = _imageCache.MetadataGeneration;
            _segment = segment;
            _workerPools ??= new WorkerCommandPools(_scheduler, this);
            _workerBuffer = _workerPools.Take(_spareBuffers!, Environment.TickCount64);
            _scheduler.BeginRecording(_workerBuffer);
            _workerRecorder?.BeginRecording();
            _workerBuffer.RequestMemoryBarrier(GlobalMemoryBarrier);
            _hazards!.Reset();
            _workerBindings.Clear();
            _hasBoundDepth = false;
            _attachments.Clear();
            _workerQueryBlock = null;
            _segmentQueries = 0;
            _depthClearRecordedSeparately = false;
            _boundGraphicsPipeline = null;
            _sliceDrawCount = 0;
            return segment;
        }

        private void EndSegment(RenderSlice slice, SliceSegment segment)
        {
            EndRendering();
            segment.RecordsNothing = segment is { HasWork: false, Draws: 0 } && _workerBuffer!.TryGetBarrierOnlyRecording(out _);
            if (segment is { Count: 0, Draws: 0 } or { RecordsNothing: true })
            {
                _scheduler.EndDiscardedRecording(_workerBuffer!);
            }
            else
            {
                _scheduler.EndSliceRecording(_workerBuffer!);
            }

            segment.Buffer = _workerBuffer;
            segment.DrawCount = _sliceDrawCount;
            var requests = segment.Requests;
            requests.OutsideHeap.AddRange(_hazards!.OutsideHeap);
            if (segment.Count != 0 && requests.Buffers.Count >= 2)
                (requests.BufferReadPlan ??= new()).Build(requests.Buffers, requests.LeftBuffers);
            slice.Segments.Enqueue(segment);
            slice.Progress.Set();
        }

        internal void ReturnWorkerBuffer(RecordingBuffer buffer)
        {
            if (!buffer.IsInvalid)
            {
                _scheduler.DiscardRecording(buffer);
            }

            _spareBuffers!.Add(buffer);
        }

        internal void DisposeWorker()
        {
            while (_spareBuffers!.TryTake(out var buffer))
            {
                if (!buffer.IsInvalid)
                {
                    _scheduler.DiscardRecording(buffer);
                }
            }
        }

        private CachedImage Image(ResourceSlotIdentifier imageIdentifier) =>
            _worker ? _imageCache.PeekImage(imageIdentifier) ?? throw Serial("image released", resumable: true) : _imageCache.GetImage(imageIdentifier);

        private ref ImageBindingState BindingOf(CachedImage image)
        {
            if (!_worker)
            {
                return ref image.Binding;
            }

            // A binding is consumed before the next image lookup can grow the dictionary.
            return ref CollectionsMarshal.GetValueRefOrAddDefault(_workerBindings, image, out _);
        }

        private ResourceSlotIdentifier FindBuffer(ulong address, ulong size)
        {
            if (!_worker)
            {
                return _bufferCache.FindBuffer(address, size);
            }

            if (address == 0)
            {
                return GuestBufferCache.NullBufferId;
            }

            // One made ahead has no identifier yet: a worker binds by the range.
            if (!_buffers.TryFind(address, size, out _, out var identifier)) ObtainBufferAhead(address, size);
            return identifier;
        }

        // Whether a program is queued or has run whose stores nobody can place until a scan tells of them. Later items can miss them until then, so a missing buffer
        // ends the segment: the render thread makes it behind all the work in front, and the scan comes sooner.
        private bool WaitsForStores => _presenter._translation.PendingWrites is { HasUnplaced: true } || _bufferCache.HasUnreportedStores;

        // The view of the slice has no such buffer. Another thread can have made it since, else this one does.
        private GpuBuffer ObtainBufferAhead(ulong address, ulong size)
        {
            if (WaitsForStores) throw Serial("buffer lookup", resumable: true);
            // What the segment has stored there went to guest memory alone. The next one finds it uploaded.
            if (OverlapsSegmentStore(address, size, unbackedOnly: true)) throw NextSegment("slice store buffer");
            var buffer = _bufferCache.MakeBufferAhead(address, size, _itemSequence) ?? throw Serial("buffer lookup", resumable: true);
            UseBufferAhead(buffer);
            return buffer;
        }

        private void UseBufferAhead(GpuBuffer buffer)
        {
            if (Requests.BuffersAhead is not [.., var last] || !ReferenceEquals(last, buffer)) Requests.BuffersAhead.Add(buffer);
        }

        private (GpuBuffer Buffer, ulong Offset) ObtainBufferForSlice(ulong address, ulong size, bool isWritten, bool isTexelBuffer, bool invalidateImages = false)
        {
            var (buffer, offset, _) = ObtainBufferRangeForSlice(address, size, isWritten, isTexelBuffer, invalidateImages);
            return (buffer, offset);
        }

        private (GpuBuffer Buffer, ulong Offset, ulong Available) ObtainBufferRangeForSlice(ulong address, ulong size, bool isWritten, bool isTexelBuffer,
            bool invalidateImages = false, bool reportsPages = false, bool mayCopy = true)
        {
            if (address == 0 || size == 0)
            {
                throw Serial("buffer range", resumable: true);
            }

            var publicationOrdinal = _presenter.GuestPublicationOrdinal;
            // The join completes what is pending in front of the segment, not what the segment itself has.
            var pending = _presenter.PlaceOfPublications(address, size, _segmentFirstSequence, _itemSequence);
            if (pending == PendingGuestPublications.Place.InRecording) throw NextSegment("publication in segment");
            // The time of a clock is not known yet: not to a copy of the bytes, and not to the slice that has the clock itself.
            if (pending == PendingGuestPublications.Place.Unknown || _presenter.NoteTimeRead(address, size))
            {
                throw Serial("pending publication", resumable: true);
            }

            mayCopy &= pending == PendingGuestPublications.Place.Clear;
            if (isWritten)
            {
                if (_segmentStores.Count != 0 && OverlapsSegmentStore(address, size)) throw Serial("slice store write", resumable: true);
                Requests.Fills.Remove(address, size);
            }

            ref var entry = ref SliceUse(address, size);
            if (entry.Buffer is { } cached && entry.IsOf(address, size, isWritten, isTexelBuffer) && entry.InvalidateImages == invalidateImages)
            {
                var noted = entry.NotedIn == SegmentSerial && entry.ReportsPages == reportsPages;
                // One made ahead counts for the segment that names it: the join looks whether it has kept its range.
                if (entry.Snapshot is null ? noted
                    : ReferenceEquals(entry.Snapshot, _buffers) && (noted || isWritten || !_bufferCache.MayHaveCpuDirtyPages(address, size)))
                {
                    _sliceUseHits.Increment();
                    NoteSliceWrite(cached, isWritten);
                    if (!noted) Requests.AddBuffer(new BufferSliceUse(address, size, isWritten, isTexelBuffer, invalidateImages, cached, reportsPages));
                    (entry.NotedIn, entry.ReportsPages) = (SegmentSerial, reportsPages);
                    return (cached, cached.Offset(address), cached.RangeEndOffset - cached.Offset(address));
                }

                _sliceUseStale.Increment();
            }
            else
            {
                _sliceUseMisses.Increment();
            }

            var imageBytes = isTexelBuffer && _bufferCache.MayHaveImageBytes(address, size);
            var gpuVersion = _bufferCache.GpuModifiedVersion;
            var gpuRangeChange = _bufferCache.GpuRangeChanges.Ordinal;
            var storedPages = _bufferCache.TrackedPages;
            // The render thread publishes GPU ownership before releasing its pending mark.
            // Observe the mark first so a release cannot hide the write from both checks.
            if (mayCopy && !isWritten && !imageBytes && _presenter._translation.PendingWrites is { } writes &&
                !writes.MayHavePending(address, size) && _bufferCache.PrefersStreamCopy(address, size, isTexelBuffer, writes.HasUnplaced))
            {
                var thread = _presenter._commandThread!;
                if (thread.HasPendingRange(address, size))
                {
                    _streamFallbacks.Increment();
                }
                else if (_arena!.TryReserve(size, _bufferCache.StreamOffsetAlignment, out var reservation))
                {
                    var hostCopy = _bufferCache.EverGpuWritten(address, size);
                    var copyOffset = Requests.ArenaCopyEnd;
                    var copied = hostCopy ? Requests.ArenaCopySpace((int)size, out copyOffset) : reservation.Destination;
                    if (thread.ReadOverlayBefore(address, copied, _itemSequence))
                    {
                        if (hostCopy) copied.CopyTo(reservation.Destination);
                        _arena.Commit(in reservation);
                        (Requests.ArenaReads ??= []).Add(new SliceArenaRead(address, _itemSequence, gpuVersion, gpuRangeChange,
                            publicationOrdinal, storedPages, isTexelBuffer, reservation, copyOffset, hostCopy ? (int)size : 0));
                        _streamCopies.Increment();
                        _preparationStreamCopied = true;
                        return (reservation.Chunk.Buffer, reservation.Offset, (size + 3) & ~3UL);
                    }
                }
            }

            var inView = _buffers.TryFind(address, size, out var buffer, out _);
            if (!inView) buffer = ObtainBufferAhead(address, size);

            // Memo hits above prove plain reads clean already. A dirty persistent read on a miss
            // requires a fresh range check at join, even if the CPU epoch itself did not move.
            var requests = Requests;
            if (requests.CleanBufferEpoch >= 0 && !isWritten && !isTexelBuffer && !invalidateImages &&
                _bufferCache.MayHaveCpuDirtyPages(address, size))
                requests.CleanBufferEpoch = -1;

            entry = new SliceUseEntry(address, size, isWritten, isTexelBuffer, invalidateImages, inView ? _buffers : null, buffer) { NotedIn = SegmentSerial, ReportsPages = reportsPages };
            NoteSliceWrite(buffer, isWritten);
            requests.AddBuffer(new BufferSliceUse(address, size, isWritten, isTexelBuffer, invalidateImages, buffer, reportsPages));
            return (buffer, buffer.Offset(address), buffer.RangeEndOffset - buffer.Offset(address));
        }

        private void CompleteOverlappingPublications(ulong address, ulong size, bool includeLabels = true)
        {
            if (!_worker)
            {
                _presenter.CompleteOverlappingPublications(address, size, includeLabels);
                return;
            }

            switch (_presenter.PlaceOfPublications(address, size, _segmentFirstSequence, _itemSequence, includeLabels))
            {
                case PendingGuestPublications.Place.AheadOfRecording:
                    Requests.PublicationsInFront.Add((address, size, includeLabels));
                    break;
                case PendingGuestPublications.Place.InRecording:
                    throw NextSegment("publication in segment");
                case PendingGuestPublications.Place.Unknown:
                    throw Serial("pending publication", resumable: true);
            }
        }

        private void SynchronizeColorMetadata(in ImageRequest request)
        {
            if (!request.Description.Metadata.NativeColorClear) return;

            if (!_worker)
            {
                _imageCache.SynchronizeColorMetadata(request);
                return;
            }

            StopBeforePendingMetadataWrite(request, image: null);
            // The join reads back what the GPU wrote there in front of the segment.
            if (Requests.WritesRange(request.Description.Metadata.Range)) throw NextSegment("native color metadata");
        }

        private SerialRequiredException NextSegment(string reason) => new(reason, resumable: true, beginsSegment: _segment is not { Count: 0, Draws: 0 });

        private void ApplyNativeColorClear(ResourceSlotIdentifier imageIdentifier, in ImageRequest request)
        {
            if (!request.Description.Metadata.NativeColorClear) return;

            if (_worker) ApplyNativeColorClearForSlice(imageIdentifier, request);
            else _imageCache.ApplyNativeColorClear(imageIdentifier, request);
        }

        private void NoteDccRedescription(ResourceSlotIdentifier image, in ImageRequest request, uint metadataBaseLayer)
        {
            var requests = Requests;
            if (requests.WritesRange(request.Description.Metadata.Range))
            {
                throw Serial("dcc description", resumable: true);
            }

            requests.DescribeDccLast(image, request, metadataBaseLayer);
        }

        private bool FollowsNativeKeys(in ImageRequest request) => KeepsKeyOrder &&
            request.Description.Metadata is { Kind: MetadataKind.Dcc, NativeColorClear: false } metadata && Requests.NativeKeys.Contains(metadata.Range.Address);

        private void ApplyNativeColorClearForSlice(ResourceSlotIdentifier imageIdentifier, in ImageRequest request)
        {
            Requests.RestoreNativeDccLast(imageIdentifier, request);
            Requests.NativeKeys.Add(request.Description.Metadata.Range.Address);
            // One look at the keys for all uses in the segment: the join looks at them again.
            if (Requests.HasNativeColor(imageIdentifier, request)) return;
            // A clear whose only change would be its registration passes: no slice holds a clear code, so the serial
            // apply records nothing, and the join runs it in stream order. Its use is not part of the join's settled check.
            // Keys that the GPU wrote can hold a clear code: the join tells.
            var keys = request.Description.Metadata.Range;
            switch (_bufferCache.HasGpuDirtyBytes(keys.Address, keys.Size) ? NativeColorClearPrediction.ClearCode
                : _imageCache.PredictNativeColorClear(imageIdentifier, request))
            {
                case NativeColorClearPrediction.Settled:
                    NoteClearToCome(imageIdentifier, request);
                    Requests.NativeColorUses.Add((imageIdentifier, request));
                    break;
                case NativeColorClearPrediction.RegistrationOnly:
                    NoteClearToCome(imageIdentifier, request);
                    Requests.NativeColorEntries.Add((imageIdentifier, request));
                    break;
                case NativeColorClearPrediction.ClearCode when FollowNativeClears:
                    var key = PendingNativeClears.KeyOf(imageIdentifier, in request);
                    if (!Requests.NativeColorClears.Contains(key))
                    {
                        var executed = _presenter._commandThread!.Executed;
                        if (_presenter._pendingNativeClears.Precedes(key, _itemSequence, executed))
                        {
                            _nativeClearsFollowed.Increment();
                            // The keys can be filled once more behind that one.
                            NoteClearToCome(imageIdentifier, request);
                            Requests.NativeColorUses.Add((imageIdentifier, request));
                            break;
                        }

                        var clears = ClearsAhead(imageIdentifier, request, out var reach);
                        _presenter._pendingNativeClears.Note(key, _itemSequence, executed);
                        if (!clears) throw Serial("native color clear", resumable: true);
                        Requests.AddNativeClear(key, reach);
                    }

                    Requests.NativeColorEntries.Add((imageIdentifier, request));
                    break;
                default:
                    throw Serial("native color clear", resumable: true);
            }
        }

        // A write of the keys in front of the segment is still to run. When it leaves a clear, the join makes that one, too.
        private void NoteClearToCome(ResourceSlotIdentifier identifier, in ImageRequest request)
        {
            if (!_deferredMetadataForItem || Requests.NativeColorClears.Contains(PendingNativeClears.KeyOf(identifier, request))) return;
            var keys = request.Description.Metadata.Range;
            var write = _presenter._commandThread!.LatestPendingMetadataWrite(keys.Address, keys.Size, _segmentStartExecuted, _itemSequence);
            if (write is { Sequence: not 0, Fill: not uint.MaxValue } && ClearsAhead(identifier, request, out var reach))
                Requests.AddNativeClear(PendingNativeClears.KeyOf(identifier, request), reach);
        }

        private List<CachedImage>? _imagesToPublish;

        // The join publishes the images under an access in front of the segment. One that the segment itself has written, or uses, goes in front of the next one.
        // The rows that a formatted write of a program changes return to their image behind the segment, and a later use of the image begins the next one.
        private void PublishAtJoin(in ImagePublication publication)
        {
            var requests = Requests;
            if (requests.WritesImageUnder(publication.Span, publication.Written, publication.Formatted)) throw LeavePublication(NextSegment("image publication"));
            var found = _imagesToPublish ??= [];
            var overImages = _imageCache.FindImagesToPublish(publication.Address, publication.Size, publication.WholeImages, found,
                publication.WholeImages ? "FormattedWrite" : publication.Written ? "RawWrite" : "RawRead");
            foreach (var image in found)
                if (requests.UsesBytesInFront(image, publication.InFront)) throw LeavePublication(NextSegment("image publication"));
            requests.Publications.Add(publication with { OverImages = overImages });
        }

        private static SerialRequiredException LeavePublication(SerialRequiredException refusal)
        {
            if (SharpEmu.HLE.BranchPathCounters.Enabled && !refusal.BeginsSegment)
                SharpEmu.HLE.BranchPathCounters.Add(SharpEmu.HLE.BranchPathCounters.Path.WorkerSerialImagePublication);
            return refusal;
        }

        // Whether the join can clear a surface in front of the segment: nothing in front of the item sees the surface, its keys or an image that the clear
        // hands to the buffer (ClearUnderImages), and the clear registers no buffer.
        private bool ClearsAhead(ResourceSlotIdentifier identifier, in ImageRequest request, out GuestSpan reach)
        {
            var keys = request.Description.Metadata.Range;
            reach = _imageCache.ReachOfWrite(keys);
            if (!_buffers.TryFind(keys.Address, keys.Size, out _, out _)) return false;
            var alone = reach == keys;
            if (!_mark.DeviceAddresses && !(_hazards!.AfterHeapRead && (!alone || Image(identifier).HeapChanged is not null)) &&
                !Requests.Sees(request.Description.Data, keys) &&
                (alone || !Requests.SeesInFront(reach, _mark))) return true;
            return _segment is { Count: 0, Draws: 0 } ? false : throw new SerialRequiredException("native color clear", resumable: true, beginsSegment: true);
        }

        private static readonly bool FollowNativeClears = Environment.GetEnvironmentVariable("SHARPEMU_FOLLOW_NATIVE_CLEARS") != "0";

        private static readonly bool StopBeforeMetadataWrites = Environment.GetEnvironmentVariable("SHARPEMU_STOP_BEFORE_METADATA_WRITES") != "0";

        private long _segmentStartExecuted;
        private long _handedBackWrite;

        // The slice goes on behind a metadata write that the render thread runs, up to the first use of the written range that looks the metadata up. What
        // the write leaves for a native use, the join finds out.
        private SerialRequiredException HandBackMetadataWrite(string reason)
        {
            if (_handedBackWrite == 0) _handedBackWrite = _itemSequence;
            return Serial(reason, resumable: true);
        }

        private void StopBeforePendingMetadataWrite(in ImageRequest request, CachedImage? image, ResourceSlotIdentifier identifier = default)
        {
            if (!_worker || !StopBeforeMetadataWrites)
            {
                return;
            }

            var thread = _presenter._commandThread!;
            var writer = Math.Max(LatestPendingMetadataWrite(thread, request.Description),
                image is null || !GuestImageCache.ReadsImageMetadata(request, image) ? 0 : LatestPendingMetadataWrite(thread, image.Description));
            if (writer != 0)
            {
                var handedBack = _handedBackWrite != 0 && writer >= _handedBackWrite && !request.Description.Metadata.NativeColorClear;
                if (writer < _segmentFirstSequence && !handedBack && TryDeferPendingColorMetadata(identifier, image, request, writer)) return;
                throw new SerialRequiredException("pending metadata write", resumable: false, restAfter: writer);
            }
        }

        private long LatestPendingMetadataWrite(CommandThread thread, in ImageDescription description)
        {
            var metadata = description.Metadata;
            if (metadata.Kind == MetadataKind.None || metadata.Range.Address == 0)
            {
                return 0;
            }

            var size = metadata.Range.Size != 0 || metadata.Kind != MetadataKind.Dcc
                ? metadata.Range.Size
                : description.DccSliceSize * description.TransferLayers;
            return thread.LatestPendingMetadataWrite(metadata.Range.Address, size, _segmentStartExecuted, _itemSequence).Sequence;
        }

        private void NoteSliceWrite(GpuBuffer buffer, bool isWritten)
        {
            if (isWritten && buffer.IsMapped)
            {
                _workerBuffer?.NoteMappedMemoryWrite();
            }
        }

        private const int SliceUseSlots = 4096;
        private SliceUseEntry[]? _sliceUses;

        private record struct SliceUseEntry(ulong Address, ulong Size, bool Written, bool Texel, bool InvalidateImages, BufferSnapshot? Snapshot, GpuBuffer Buffer)
        {
            // The last segment that holds the use, and the last that looked for images over it: the number it had written by then, for
            // a write also sampled, or -1 where no image lies on the pages.
            public long NotedIn;
            public long LookedIn;
            public int LookedImages;
            public bool ReportsPages;

            public readonly bool IsOf(ulong address, ulong size, bool written, bool texel) => Address == address && Size == size && Written == written && Texel == texel;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool LookedForImages(in SliceUseEntry use) =>
            use.LookedIn == SegmentSerial && (use.LookedImages < 0 || use.LookedImages == ImagesToLookAt(use.Written));

        private int ImagesToLookAt(bool written) => Requests.ImageWrites.Count + (written ? Requests.ImageSamples.Count : 0);

        private bool HoldsUse(ulong address, ulong size, BufferResource resource)
        {
            ref readonly var use = ref SliceUse(address, size);
            return use.NotedIn == SegmentSerial && LookedForImages(use) && use.IsOf(address, size, resource.Written, resource.Formatted) &&
                !(resource.Written && FormattedWriteExact.Bounded);
        }

        private ref SliceUseEntry SliceUse(ulong address, ulong size) =>
            ref (_sliceUses ??= new SliceUseEntry[SliceUseSlots])[(int)(((address >> 4) ^ (address >> 17) ^ (size * 0x9E3779B1UL)) & (SliceUseSlots - 1))];

        private void TransitionImage(CachedImage image, AccessFlags access, SubresourceRange? range, CommandBuffer command, bool guest = false,
            DepthAspectUse depth = default)
        {
            if (!_worker)
            {
                image.Transition(access, range, command, guest, depth);
                return;
            }

            var stage = SliceHazards.StagesOf(access);
            var barriers = _hazards!.Transition(image, access, stage, out var sourceStages, guest, depth);
            if (barriers.Count == 0)
            {
                return;
            }

            var source = sourceStages == 0 ? PipelineStageFlags.TopOfPipeBit : sourceStages;
            if (CachedImage.OnlyRepeatsAttachmentAccess(barriers) && TryDeferUntilRenderingEnds(source, stage, barriers))
            {
                return;
            }

            RecordImageBarriers(barriers, source, stage, command);
        }

        private void RecordImageBarriers(List<ImageMemoryBarrier2> barriers, PipelineStageFlags source, PipelineStageFlags stage, CommandBuffer command)
        {
            EndRendering(ScopeBreak.SliceImage);
            fixed (ImageMemoryBarrier2* pointer = CollectionsMarshal.AsSpan(barriers))
            {
                // A shader can sample outside its fragment's tile. Keep image dependencies global
                // when a memory-writing scope can begin without a speculative full barrier.
                var flags = _writerScopes ? 0 : DependencyFlags.ByRegionBit;
                VulkanSynchronization.PipelineBarrier(_vk, command, source, stage, flags, 0, null, 0, null, (uint)barriers.Count, pointer, BarrierSource.SliceImage);
            }
        }

        // Targets this segment already acquired: the join validates the first use for all of them.
        private readonly List<(ResourceSlotIdentifier Image, ImageRequest Request, ImageView View, CachedImage Cached)> _attachments = new();
        private static long _attachmentsKept;

        internal static long TakeAttachmentsKept() => Interlocked.Exchange(ref _attachmentsKept, 0);

        private bool TryKeptAttachment(ResourceSlotIdentifier imageIdentifier, in ImageRequest request, out ImageView view, out CachedImage image)
        {
            foreach (ref readonly var kept in CollectionsMarshal.AsSpan(_attachments))
            {
                if (kept.Image == imageIdentifier && SliceRequests.SameRequest(kept.Request, request))
                {
                    if (RenderPhaseProfile.Enabled) Interlocked.Increment(ref _attachmentsKept);
                    view = kept.View;
                    image = kept.Cached;
                    return true;
                }
            }

            view = default;
            image = null!;
            return false;
        }

        private void AcquireColorAttachmentForSlice(ColorAttachment target)
        {
            if (TryKeptAttachment(target.ImageIdentifier, target.Request, out var keptView, out var keptImage))
            {
                target.View = keptView;
                target.Image = keptImage;
                var keptRange = target.Request.View;
                TransitionImage(keptImage, AccessFlags.ColorAttachmentReadBit | AccessFlags.ColorAttachmentWriteBit,
                    new SubresourceRange(keptRange.BaseLevel, keptRange.LevelCount, keptRange.BaseLayer, keptRange.LayerCount), BeginBatchedGuestStateCommands());
                target.Clear = false;
                target.ClearValue = default;
                return;
            }

            if (_imageCache.IsStaleForSlice(target.ImageIdentifier))
            {
                throw Serial("stale color target");
            }

            if (!_imageCache.TryPrepareColorTargetViewForSlice(target.ImageIdentifier, target.Request, out var view))
            {
                throw Serial("color target acquire", resumable: true);
            }

            var image = Image(target.ImageIdentifier);
            if (image.Backing.Samples != target.Resolution.Samples || view.Handle == 0)
            {
                throw SubmissionScheduler.Fatal(
                    $"The color target backing does not match its request: address=0x{target.Address:X16} backingSamples={image.Backing.Samples} samples={target.Resolution.Samples}.");
            }

            StopBeforePendingMetadataWrite(target.Request, image, target.ImageIdentifier);
            target.View = view;
            target.Image = image;
            NoteImageUse(target.ImageIdentifier, image, target.Request);
            var range = target.Request.View;
            TransitionImage(image, AccessFlags.ColorAttachmentReadBit | AccessFlags.ColorAttachmentWriteBit,
                new SubresourceRange(range.BaseLevel, range.LevelCount, range.BaseLayer, range.LayerCount), BeginBatchedGuestStateCommands());
            target.Clear = false;
            target.ClearValue = default;
            if (PendingColorTargetDccClear(_imageCache, target.Request) is { } pending) throw Serial(pending);

            _attachments.Add((target.ImageIdentifier, target.Request, view, image));
        }

        private DepthAttachmentAcquisition AcquireDepthAttachmentForSlice(in DepthAttachmentState depth)
        {
            ref readonly var resolution = ref depth.Target.Target;
            if (_imageCache.IsStaleForSlice(depth.Image))
            {
                throw Serial("stale depth target");
            }

            // A pending HTILE clear passes when the segment holds a clear entry for the view: the join records the clear ahead
            // of the segment. The draw's own depth clear, or an earlier use of the image other than as depth, which a read of
            // the bindless heap can be, stops the worker.
            var layer = resolution.Request.View.BaseLayer;
            var clears = resolution.HasHtile ? _imageCache.PendingHtileClears(resolution.HtileAddress, layer, resolution.Request.View.LayerCount) : 0;
            var pending = false;
            if (resolution.HasHtile && (resolution.DepthClearEnabled || (clears & ImageAspectFlags.DepthBit) != 0))
            {
                if (resolution.DepthClearEnabled || HasNonDepthUse(depth.Image) ||
                    (_hazards is { AfterHeapRead: true } && Image(depth.Image).HeapChanged is not null))
                {
                    throw Serial("depth clear");
                }

                pending = true;
            }

            var loadsStencil = LoadsHtileStencil(in depth);
            if (loadsStencil && (clears & ImageAspectFlags.StencilBit) != 0)
            {
                throw Serial("stencil clear");
            }

            // Marking the HTile stale changes image cache state, so the join does it in stream order. Whether the slices look stale
            // now says nothing: a read the render thread has yet to record may clear them before this segment's bind.
            if (HtileMarkOf(in depth, depth.Target.State.AttachmentWriteAspects(resolution.Format) != ImageAspectFlags.None, out var mark))
            {
                var marks = Requests.HtileMarks;
                if (marks.Count == 0 || marks[^1] != mark)
                {
                    marks.Add(mark);
                }
            }

            if (TryKeptAttachment(depth.Image, resolution.Request, out var keptView, out var keptImage))
            {
                if (pending && !HasDepthClear(depth.Image, resolution.Request.View))
                {
                    throw Serial("depth clear");
                }

                // The join acquires the target for the segment's first draw on it. Without a use of stencil it claims no stencil plane, so
                // the first draw that uses stencil begins the next segment.
                var use = DepthUseOf(in depth);
                if (resolution.Request.Description.HasStencil && use.UsesStencil && !ClaimsStencilPlane(depth.Image, resolution.Request))
                {
                    throw new SerialRequiredException("stencil claim", resumable: true, beginsSegment: _segment is not { Count: 0, Draws: 0 });
                }

                // The first draw only tested stencil: the join has to hear of the write, too, which makes the plane the newest one.
                if (resolution.Request.Description.HasStencil && use.WritesStencil && !ClaimsStencilPlane(depth.Image, resolution.Request, written: true))
                {
                    NoteImageUse(depth.Image, keptImage, resolution.Request, use);
                }

                return new DepthAttachmentAcquisition(keptView, keptImage.Backing.Samples, false);
            }

            if (!_imageCache.TryPrepareDepthTargetViewForSlice(depth.Image, resolution.Request, DepthUseOf(in depth), out var view))
            {
                throw Serial("depth target acquire", resumable: true);
            }

            var image = Image(depth.Image);
            NoteImageUse(depth.Image, image, resolution.Request, DepthUseOf(in depth));
            _attachments.Add((depth.Image, resolution.Request, view, image));
            if (resolution.HasHtile && !HasDepthClear(depth.Image, resolution.Request.View))
            {
                Requests.DepthClears.Add(new SliceDepthClear
                {
                    Image = depth.Image,
                    Expected = image,
                    View = resolution.Request.View,
                    NativeView = view,
                    Htile = resolution.HtileAddress,
                    BaseLayer = layer,
                    ClearWord = BitConverter.SingleToUInt32Bits(depth.Target.State.DepthClearValue),
                    AfterHeapRead = _hazards is { AfterHeapRead: true },
                });
                Requests.DepthClearKeys.Add((depth.Image, resolution.Request.View));
            }

            if (loadsStencil)
            {
                NoteStencilLoad(depth.Image, resolution.Request.View);
            }

            return new DepthAttachmentAcquisition(view, image.Backing.Samples, false);
        }

        private void NoteStencilLoad(ResourceSlotIdentifier image, in ImageViewDescription view)
        {
            foreach (var entry in Requests.DepthClears)
            {
                entry.LoadsStencil |= entry.Image == image && entry.View == view;
            }
        }

        private bool HasDepthClear(ResourceSlotIdentifier image, in ImageViewDescription view)
        {
            foreach (var key in Requests.DepthClearKeys)
            {
                if (key.Image == image && key.View == view)
                {
                    return true;
                }
            }

            return false;
        }

        private bool ClaimsStencilPlane(ResourceSlotIdentifier image, in ImageRequest request, bool written = false)
        {
            foreach (ref readonly var use in CollectionsMarshal.AsSpan(Requests.Images))
            {
                if (use.Image == image && use.Depth is { UsesStencil: true } claimed && (!written || claimed.WritesStencil) &&
                    SliceRequests.SameRequest(use.Request, request))
                {
                    return true;
                }
            }

            return false;
        }

        private bool HasNonDepthUse(ResourceSlotIdentifier image)
        {
            foreach (ref readonly var use in CollectionsMarshal.AsSpan(Requests.Images))
            {
                if (use.Image == image && use.Request.Role != ImageRole.DepthTarget)
                {
                    return true;
                }
            }

            return false;
        }

        // A worker notes the area of the segment's first rendering with each clear entry's view.
        private static void NoteDepthClearArea(SliceRequests requests, in RenderingState state)
        {
            if (!state.DepthStencilAttachment.HasDepth)
            {
                return;
            }

            foreach (var entry in requests.DepthClears)
            {
                if (!entry.HasArea && entry.NativeView.Handle == state.DepthStencilAttachment.View.Handle)
                {
                    entry.HasArea = true;
                    entry.Width = state.Width;
                    entry.Height = state.Height;
                    entry.Layers = state.Layers;
                }
            }
        }

        // The render thread records a segment's pending depth clears ahead of it, as the first acquisition of each view would:
        // it consumes the HTILE clear state of the layers that rendering has and clears its area with the draw's value. Stencil
        // is not touched.
        internal void ApplySliceHtileMarks(List<SliceHtileMark> marks)
        {
            foreach (var mark in marks)
            {
                _imageCache.MarkHtileStale(mark.Htile, mark.FirstLayer, mark.LayerCount, mark.Image, mark.SliceSize, mark.RangeSize,
                    mark.DepthClear, mark.StencilClear);
            }
        }

        internal void ApplySliceDepthClears(List<SliceDepthClear> clears)
        {
            foreach (var entry in clears)
            {
                var depth = BitConverter.UInt32BitsToSingle(entry.ClearWord);
                _imageCache.NoteDepthClearValue(entry.Htile, depth);
                if (entry.HasArea)
                {
                    ClearPendingLayers(entry.Expected, entry.Htile, entry.View with { LayerCount = entry.Layers }, new Extent2D(entry.Width, entry.Height),
                        new ClearDepthStencilValue(depth, 0), ImageAspectFlags.DepthBit, onlyMixed: false);
                }
                else if ((_imageCache.PendingHtileClears(entry.Htile, entry.BaseLayer, entry.View.LayerCount) & ImageAspectFlags.DepthBit) != 0)
                {
                    throw SubmissionScheduler.Fatal($"A slice depth clear has no rendering area: htile=0x{entry.Htile:X16}.");
                }
            }
        }

        private ImageView AcquireTextureViewForSlice(ResourceSlotIdentifier imageIdentifier, in ImageRequest request)
        {
            if (!_imageCache.TryPrepareTextureViewForSlice(imageIdentifier, in request, out var view))
            {
                throw Serial("texture acquire", resumable: true);
            }

            var image = Image(imageIdentifier);
            StopBeforePendingMetadataWrite(request, image, imageIdentifier);
            NoteImageUse(imageIdentifier, image, request);
            return view;
        }

        // The join fills an image from the buffers as they are in front of the segment and calls it current, so one over bytes that the
        // segment wrote waits for the join of that write. A parked image waits for the join of every access to its bytes (UsesBytesInFront).
        private void NoteImageUse(ResourceSlotIdentifier identifier, CachedImage image, in ImageRequest request, DepthTargetUse? depth = null)
        {
            if (Requests.WritesBytesOf(image.Description) || (image is { Parked: true, IsGpuModified: true } && Requests.AccessesImageBytes(image)))
                throw NextSegment("image over a buffer write");
            if (Requests.WritesAnotherImageOver(image, _mark.ImageWrites)) throw NextSegment("image over another image");
            Requests.AddImageUse(identifier, image, request, depth);
        }
    }
}
