// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.InteropServices;
using SharpEmu.HLE.Diagnostics;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.Buffers;

namespace SharpEmu.Libs.Gpu.Images;

public sealed partial class GuestImageCache
{
    private const int LookupSlots = 4096;

    private static readonly bool LookupMemoEnabled = Environment.GetEnvironmentVariable("SHARPEMU_IMAGE_LOOKUP_MEMO") != "0";

    private struct LookupMemo
    {
        public ImageRequest Request;
        public ImageViewDescription View;
        public ResourceSlotIdentifier Result;
        public ulong Generation;
        public ulong Begin;
        public ulong End;
        public bool ExactFormat;
    }

    private const int LookupEventSlots = 64;

    private readonly record struct LookupEvent(ulong Generation, ulong Begin, ulong End);

    private readonly LookupEvent[] _lookupEvents = new LookupEvent[LookupEventSlots];
    private readonly LookupEventBlocks _lookupEventBlocks = new();
    private int _lookupEventCursor;
    private static readonly ThreadCounter _totalLookupRevalidations = new();

    private LookupMemo[]? _lookups;
    private ulong _lookupGeneration = 1;
    private long _lookupHits;
    private long _lookupMisses;
    private static readonly ThreadCounter _totalLookupHits = new();
    private static readonly ThreadCounter _totalLookupMisses = new();
    private static readonly ThreadCounter _totalGenerationBumps = new();
    private static readonly ThreadCounter _totalBindingHits = new();
    private static readonly ThreadCounter _totalBindingMisses = new();

    public static void CountBindingMemo(bool hit) => (hit ? _totalBindingHits : _totalBindingMisses).Increment();

    public (long Hits, long Misses) LookupMemoCounters => (_lookupHits, _lookupMisses);

    public static string TakeLookupReport() =>
        FormattableString.Invariant($"[PERF][IMAGE_LOOKUP] memo_hits={_totalLookupHits.Take()} memo_misses={_totalLookupMisses.Take()} ") +
        FormattableString.Invariant($"generation_bumps={_totalGenerationBumps.Take()} revalidated={_totalLookupRevalidations.Take()} ") +
        FormattableString.Invariant($"binding_hits={_totalBindingHits.Take()} binding_misses={_totalBindingMisses.Take()}");

    // Advance when registration or binding changes can invalidate a recorded image use.
    private long _stateEpoch;
    internal long StateEpoch => Volatile.Read(ref _stateEpoch);
    internal void BumpStateEpoch() => Interlocked.Increment(ref _stateEpoch);

    private void InvalidateLookups(ulong begin, ulong end)
    {
        BumpStateEpoch();
        _lookupGeneration++;
        _lookupEvents[_lookupEventCursor++ & (LookupEventSlots - 1)] = new LookupEvent(_lookupGeneration, begin, end);
        _lookupEventBlocks.Note(begin, end, _lookupGeneration);
        _totalGenerationBumps.Increment();
    }

    // Changes whenever an image a lookup could find is created, removed or replaced, so a caller
    // that remembers a lookup's result can tell when it may have changed.
    public ulong LookupGeneration => _lookupGeneration;

    // Changes whenever an image leaves. The generation stays the same then when no other image comes in its place.
    private long _removals;
    internal long Removals => Volatile.Read(ref _removals);

    internal ulong CollectionTick => Volatile.Read(ref _collectionTick);

    // Whether a lookup of the request would leave every image the GPU writes over its memory as it is: none of them holds the
    // memory, or one holds it with the same backing, which the lookup then returns. A lookup of another shape over a target,
    // a storage image or an image the GPU wrote would replace it, copy it across or put a new image beside it.
    internal bool LookupLeavesGpuWrittenImages(in ImageRequest request, bool exactFormat)
    {
        using var held = _lock.Hold();
        var gpuWritten = false;
        foreach (var candidate in FindImagesInRange(request.Description.Data.Address, request.Description.Data.Size, pageOverlap: false))
        {
            var image = _slots[candidate];
            if (HasSameBacking(image.Description, request.Description, exactFormat))
            {
                return true;
            }

            gpuWritten |= image.IsGpuModified || image.Uses.RenderTarget || image.Uses.DepthTarget || image.Uses.Storage;
        }

        return !gpuWritten;
    }

    // What a remembered lookup still does on reuse: the image counts as used now. False when the
    // image is gone, or when the texture must first take what another image drew into its memory or a clear of its HTile.
    public bool TryReuseAcquired(ResourceSlotIdentifier imageIdentifier, ulong backing, ulong textureMetadata = 0)
    {
        using var held = _lock.Hold();
        if (_slots.TryGet(imageIdentifier) is not { Registered: true, Parked: false } image || image.DepthOwner.IsValid ||
            image.Binding.NeedsRebind || image.IsCpuDirty || image.IsBufferModified || image.Backing.Handle.Handle != backing ||
            HasNewerImageContents(imageIdentifier, image) || SampleClearsDepth(image, textureMetadata))
        {
            return false;
        }

        image.LastAccessTick = _scheduler.CurrentTick;
        TouchImage(image);
        if (!ImageDescription.IsEmptyRange(image.Description.Data))
        {
            MergeMipTailBlock(image);
        }

        return true;
    }

    public bool TryTouchRemembered(ResourceSlotIdentifier imageIdentifier)
    {
        using var held = _lock.Hold();
        if (_slots.TryGet(imageIdentifier) is not { Registered: true, Parked: false } image)
        {
            return false;
        }

        image.LastAccessTick = _scheduler.CurrentTick;
        TouchImage(image);
        return true;
    }

    public bool TryTouchRemembered(ResourceSlotIdentifier imageIdentifier, ref ulong generation, ulong begin, ulong end)
    {
        using var held = _lock.Hold();
        if (!LookupUnchangedSince(generation, begin, end) || _slots.TryGet(imageIdentifier) is not { Registered: true, Parked: false } image)
        {
            return false;
        }

        generation = _lookupGeneration;
        image.LastAccessTick = _scheduler.CurrentTick;
        TouchImage(image);
        return true;
    }

    internal readonly record struct RememberedTexture(ResourceSlotIdentifier Image, bool Ranged, ulong Begin, ulong End);

    internal bool TryTouchRememberedSet(ReadOnlySpan<RememberedTexture> textures, ref ulong generation)
    {
        using var held = _lock.Hold();
        if (!RememberedSetHolds(textures, generation))
        {
            return false;
        }

        var tick = _scheduler.CurrentTick;
        var ranged = false;
        foreach (var texture in textures)
        {
            if (!texture.Ranged)
            {
                continue;
            }

            var image = _slots[texture.Image];
            image.LastAccessTick = tick;
            TouchImage(image);
            ranged = true;
        }

        if (ranged)
        {
            generation = _lookupGeneration;
        }

        return true;
    }

    internal bool TryRememberedSetForSlice(ReadOnlySpan<RememberedTexture> textures, ref ulong generation)
    {
        using var held = _lock.Read();
        if (!RememberedSetHolds(textures, generation))
        {
            return false;
        }

        foreach (var texture in textures)
        {
            if (texture.Ranged)
            {
                generation = _lookupGeneration;
                break;
            }
        }

        return true;
    }

    private bool RememberedSetHolds(ReadOnlySpan<RememberedTexture> textures, ulong generation)
    {
        foreach (var texture in textures)
        {
            if (_slots.TryGet(texture.Image) is not { } image ||
                ((!image.Registered || image.DepthOwner.IsValid) && !ImageDescription.IsEmptyRange(image.Description.Data)) ||
                image.Binding.NeedsRebind)
            {
                return false;
            }

            if (texture.Ranged && (!LookupUnchangedSince(generation, texture.Begin, texture.End) || image is not { Registered: true, Parked: false }))
            {
                return false;
            }
        }

        return true;
    }

    public GuestSpan RememberedRange(ResourceSlotIdentifier imageIdentifier, in ImageRequest request)
    {
        using var held = _lock.Read();
        return UnionRange(request.Description.Data, _slots.TryGet(imageIdentifier)?.Description.Data ?? request.Description.Data);
    }

    private static GuestSpan UnionRange(GuestSpan left, GuestSpan right)
    {
        var begin = Math.Min(left.Address, right.Address);
        var end = Math.Max(left.End, right.End);
        return new GuestSpan(begin, end - begin);
    }

    private bool LookupUnchangedSince(ulong generation, ulong begin, ulong end)
    {
        if (generation == _lookupGeneration)
        {
            return true;
        }

        // A busy scene makes more images between two uses of a texture than the events hold.
        if (_lookupGeneration - generation > LookupEventSlots)
        {
            if (_lookupEventBlocks.ChangedSince(begin, end, generation)) return false;
            _totalLookupRevalidations.Increment();
            return true;
        }

        for (var index = _lookupEventCursor - 1; index >= 0 && index > _lookupEventCursor - 1 - LookupEventSlots; index--)
        {
            ref readonly var lookupEvent = ref _lookupEvents[index & (LookupEventSlots - 1)];
            if (lookupEvent.Generation <= generation)
            {
                break;
            }

            if (lookupEvent.Begin < end && begin < lookupEvent.End)
            {
                return false;
            }
        }

        _totalLookupRevalidations.Increment();
        return true;
    }

    private static int LookupSlot(in ImageRequest request, bool exactFormat)
    {
        var hash = HashCode.Combine(request.Description.Data.Address, request.Description.Data.Size, request.Description.PixelFormat,
            request.Description.Extent.Width, request.View.Format, request.View.BaseLevel, request.View.BaseLayer,
            HashCode.Combine(request.Role, exactFormat, request.View.Type, request.Description.Resources));
        return hash & (LookupSlots - 1);
    }

    internal static bool SameRequest(in ImageRequest left, in ImageRequest right) =>
        SameDescription(left.Description, right.Description) && left.View == right.View && left.Role == right.Role && left.ReachedLayers == right.ReachedLayers &&
        left.TraceTextureMetadataAddress == right.TraceTextureMetadataAddress &&
        string.Equals(left.TraceTextureDescriptor, right.TraceTextureDescriptor, StringComparison.Ordinal) &&
        left.TraceMetadataCompress == right.TraceMetadataCompress && left.TraceWriteCompress == right.TraceWriteCompress;

    private static bool SameDescription(in ImageDescription left, in ImageDescription right)
    {
        if (!SameGuestLayout(left, right) || left.HtileClearMask != right.HtileClearMask || left.PixelFormat != right.PixelFormat)
        {
            return false;
        }

        ref readonly var a = ref left.Metadata;
        ref readonly var b = ref right.Metadata;
        if (a.Range != b.Range || a.Kind != b.Kind || a.Control != b.Control || a.Compression != b.Compression ||
            a.StencilCompressed != b.StencilCompressed || a.NativeColorClear != b.NativeColorClear ||
            a.ColorAlphaOnLeastSignificantBits != b.ColorAlphaOnLeastSignificantBits ||
            a.ColorMetadataBaseLayer != b.ColorMetadataBaseLayer || a.PackedColorClearSupported != b.PackedColorClearSupported ||
            a.PackedColorClear.Uint32_0 != b.PackedColorClear.Uint32_0 ||
            a.PackedColorClear.Uint32_1 != b.PackedColorClear.Uint32_1 ||
            a.PackedColorClear.Uint32_2 != b.PackedColorClear.Uint32_2 ||
            a.PackedColorClear.Uint32_3 != b.PackedColorClear.Uint32_3)
        {
            return false;
        }

        return true;
    }

    internal static bool SameGuestLayout(in ImageDescription left, in ImageDescription right)
    {
        if (left.Data != right.Data || left.Stencil != right.Stencil ||
            left.GuestFormat != right.GuestFormat || left.Type != right.Type ||
            left.Extent.Width != right.Extent.Width || left.Extent.Height != right.Extent.Height ||
            left.Extent.Depth != right.Extent.Depth || left.Resources != right.Resources ||
            left.Pitch != right.Pitch || left.BytesPerBlock != right.BytesPerBlock || left.FirstLevel != right.FirstLevel ||
            left.Samples != right.Samples || !left.SameTiling(right) || left.GuestLayoutKey != right.GuestLayoutKey ||
            left.Bgra16 != right.Bgra16)
        {
            return false;
        }

        for (var level = 0; level < ImageDescription.MaxLevels; level++)
        {
            ref readonly var first = ref left.MipLayout[level];
            ref readonly var second = ref right.MipLayout[level];
            if (first.Offset != second.Offset || first.Size != second.Size ||
                first.Pitch != second.Pitch || first.Height != second.Height)
            {
                return false;
            }
        }

        return true;
    }

    private bool TryReuseLookup(ref ImageRequest request, bool exactFormat, out ResourceSlotIdentifier result)
    {
        result = ResourceSlotIdentifier.Invalid;
        if (!LookupMemoEnabled || _lookups is not { } lookups || request.Role == ImageRole.DisplaySurface)
        {
            return false;
        }

        ref var memo = ref lookups[LookupSlot(request, exactFormat)];
        if (memo.ExactFormat != exactFormat || !SameRequest(memo.Request, request) || !LookupUnchangedSince(memo.Generation, memo.Begin, memo.End) ||
            _slots.TryGet(memo.Result) is not { Registered: true, Parked: false, DimensionTwinStale: false } image)
        {
            _lookupMisses++;
            _totalLookupMisses.Increment();
            return false;
        }

        memo.Generation = _lookupGeneration;
        _lookupHits++;
        _totalLookupHits.Increment();
        request.View = memo.View;
        image.LastAccessTick = _scheduler.CurrentTick;
        TouchImage(image);
        BringBackMovedOutTarget(memo.Result, image);
        result = memo.Result;
        return true;
    }

    private void RememberLookup(in ImageRequest original, bool exactFormat, in ImageViewDescription view, ResourceSlotIdentifier result)
    {
        // A worker reads these memos too, and a store to a depth image needs the render thread (StoresThroughDepthCopy).
        if (!LookupMemoEnabled || original.Role == ImageRole.DisplaySurface ||
            (original.Role == ImageRole.StorageImage && _slots[result].Description.IsDepth))
        {
            return;
        }

        var lookups = _lookups ??= new LookupMemo[LookupSlots];
        ref var memo = ref lookups[LookupSlot(original, exactFormat)];
        memo.Request = original;
        memo.View = view;
        memo.Result = result;
        memo.ExactFormat = exactFormat;
        memo.Generation = _lookupGeneration;
        var range = UnionRange(original.Description.Data, _slots[result].Description.Data);
        memo.Begin = range.Address;
        memo.End = range.End;
    }
}

// The generation of the last lookup event over each 16 KiB of guest memory, by the GiB. No event is forgotten, but one beside a
// range counts for it when both touch the same 16 KiB.
internal sealed class LookupEventBlocks
{
    private const int BlockBits = 14;
    private const int BucketBits = 30;
    private const int BucketBlocks = 1 << (BucketBits - BlockBits);

    private readonly ulong[]?[] _buckets = new ulong[]?[ImagePageOwnerTable.AddressSpaceSize >> BucketBits];

    public void Note(ulong begin, ulong end, ulong generation)
    {
        while (TryTakeRun(ref begin, end, out var bucket, out var first, out var count))
            (_buckets[bucket] ??= new ulong[BucketBlocks]).AsSpan(first, count).Fill(generation);
    }

    public bool ChangedSince(ulong begin, ulong end, ulong generation)
    {
        while (TryTakeRun(ref begin, end, out var bucket, out var first, out var count))
            if (_buckets[bucket] is { } generations && generations.AsSpan(first, count).ContainsAnyExceptInRange(0UL, generation)) return true;
        return end > ImagePageOwnerTable.AddressSpaceSize;
    }

    // The blocks of one bucket that the range starts with. The range goes on behind them.
    private static bool TryTakeRun(ref ulong begin, ulong end, out int bucket, out int first, out int count)
    {
        end = Math.Min(end, ImagePageOwnerTable.AddressSpaceSize);
        bucket = (int)(begin >> BucketBits);
        first = (int)(begin >> BlockBits) & (BucketBlocks - 1);
        var next = Math.Min(end, (begin | ((1UL << BucketBits) - 1)) + 1);
        count = begin < end ? (int)((next - 1 >> BlockBits) - (begin >> BlockBits)) + 1 : 0;
        begin = next;
        return count != 0;
    }
}
