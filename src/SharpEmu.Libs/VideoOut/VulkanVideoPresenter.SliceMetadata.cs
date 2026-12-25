// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Agc;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Images;

namespace SharpEmu.Libs.VideoOut;

internal static partial class VulkanVideoPresenter
{
    private static readonly bool KeepsKeyOrder = Environment.GetEnvironmentVariable("SHARPEMU_JOIN_KEY_ORDER") != "0";

    private readonly record struct PendingColorMetadataUse(ImageSliceUse Use, MetadataDescription CachedMetadata,
        GuestSpan RequestedRange, GuestSpan CachedRange);

    private static string? PendingColorTargetDccClear(GuestImageCache cache, in ImageRequest request)
    {
        var description = request.Description;
        if (description.Metadata.Kind != MetadataKind.Dcc || description.Metadata.Range.Size != 0) return null;
        var address = description.Metadata.Range.Address;
        var sliceSize = description.DccSliceSize;
        for (uint layer = 0; layer < request.View.LayerCount; layer++)
        {
            var slice = request.View.BaseLayer + layer;
            if (cache.IsMetadataCleared(address, slice)) return "pending dcc clear";
            if (sliceSize != 0 && cache.TryReadGuestDccClear(address, sliceSize, slice, out _, out _)) return "guest dcc clear";
        }
        return null;
    }

    private static GuestSpan ColorMetadataRange(in ImageDescription description)
    {
        var range = description.Metadata.Range;
        if (description.Metadata.Kind == MetadataKind.None || range.Address == 0) return default;
        if (range.Size != 0 || description.Metadata.Kind != MetadataKind.Dcc) return range;

        var layers = description.TransferLayers;
        var slice = description.DccSliceSize;
        if (!range.IsValid || (layers != 0 && slice > (TrackerLayout.SpaceBytes - range.Address) / layers))
            return new GuestSpan(TrackerLayout.SpaceBytes, 0);
        return range with { Size = Math.Max(1UL, slice * layers) };
    }

    private sealed partial class RecordingHost
    {
        private long _segmentFirstSequence;
        private bool _deferredMetadataForItem;

        private bool TryDeferPendingColorMetadata(ResourceSlotIdentifier identifier, CachedImage? image, in ImageRequest request, long writer)
        {
            if (request.Role is not (ImageRole.Texture or ImageRole.StorageImage or ImageRole.ColorTarget) ||
                !CanRecheck(request.Description))
                return false;

            var requested = ColorMetadataRange(request.Description);
            var cached = default(GuestSpan);
            var use = default(ImageSliceUse);
            var cachedMetadata = default(MetadataDescription);
            if (image is null)
            {
                // Native synchronization only pulls GPU-dirty bytes. The resolved use still runs
                // ApplyNativeColorClearForSlice and its existing settled/registration checks at join.
                if (!request.Description.Metadata.NativeColorClear || request.Description.Metadata.Range.Size == 0)
                    return false;
            }
            else
            {
                if (!identifier.IsValid || !CanRecheck(image.Description))
                    return false;
                cached = ColorMetadataRange(image.Description);
                cachedMetadata = image.Description.Metadata;
                use = new ImageSliceUse(identifier, image, request);
            }

            if (!requested.IsValid || !cached.IsValid || (requested.Size | cached.Size) == 0) return false;

            var requests = Requests;
            var uses = requests.PendingColorMetadataUses ??= [];
            if (uses.Count == 0 || uses[^1].Use.Image != identifier || uses[^1].RequestedRange != requested ||
                uses[^1].CachedRange != cached || !uses[^1].CachedMetadata.SameAs(cachedMetadata) ||
                (image is not null && !SliceRequests.SameRequest(uses[^1].Use.Request, request)))
            {
                uses.Add(new PendingColorMetadataUse(use, cachedMetadata, requested, cached));
            }
            if (KeepsKeyOrder && image is not null && request.Description.Data.Address == image.Description.Data.Address &&
                request.Description.Metadata is { Kind: MetadataKind.Dcc, NativeColorClear: false })
            {
                requests.DescribeDccLast(identifier, request, request.View.BaseLayer);
            }

            requests.PendingMetadataWriter = Math.Max(requests.PendingMetadataWriter, writer);
            _deferredMetadataForItem = true;
            return true;

            static bool CanRecheck(in ImageDescription description) => !description.IsDepth &&
                (description.Metadata.Kind is MetadataKind.None or MetadataKind.Dcc ||
                 (description.Metadata.Kind == MetadataKind.Cmask && description.Metadata.NativeColorClear));
        }

        private void DropPendingColorMetadata(SliceRequests requests, int count, long writer, int nativeUses, int nativeEntries)
        {
            if (!_deferredMetadataForItem) return;
            if (requests.PendingColorMetadataUses is { } uses && uses.Count > count)
                uses.RemoveRange(count, uses.Count - count);
            requests.PendingMetadataWriter = writer;
            // A failed speculative item runs inline. Its native entry must not update the
            // registration as part of the prefix's join.
            requests.NativeColorUses.RemoveRange(nativeUses, requests.NativeColorUses.Count - nativeUses);
            requests.NativeColorEntries.RemoveRange(nativeEntries, requests.NativeColorEntries.Count - nativeEntries);
        }
    }

    private sealed partial class Presenter
    {
        private static bool IsNativeColorEntry(SliceRequests requests, in ImageSliceUse use)
        {
            foreach (var (image, request) in requests.NativeColorEntries)
                if (image == use.Image && SliceRequests.SameRequest(request, use.Request)) return true;
            return false;
        }

        private static bool HasRecordedNativeColorUse(SliceRequests requests, in ImageSliceUse use)
        {
            foreach (var (image, request) in requests.NativeColorUses)
                if (image == use.Image && SliceRequests.SameRequest(request, use.Request)) return true;
            return false;
        }

        private bool CanApplyColorClear(RenderSlice slice, SliceSegment segment, ImageSliceUse clear, GuestSpan keys)
        {
            var requests = segment.Requests;
            var data = clear.Request.Description.Data;
            if (requests.WritesDeviceAddresses || requests.NeedsBdaSweep || requests.NeedsBdaTouch ||
                (requests.Heaps.Count != 0 && clear.Expected.HeapChanged is not null) ||
                requests.GpuWordCopies is { Count: not 0 } || !_bufferCache.HasBufferOwner(keys) ||
                _imageCache.QueryRegion(keys.Address, keys.Size).ImageBytes || HasPendingMemoryPublication(data.Address, data.Size))
                return false;

            foreach (var use in requests.Buffers)
                if (IntersectsClear(new GuestSpan(use.Address, use.Size))) return false;
            foreach (var (address, size) in requests.SyncRanges)
                if (IntersectsClear(new GuestSpan(address, size))) return false;

            foreach (var other in requests.Images)
            {
                if ((other.Image != clear.Image || !ReferenceEquals(clear.Expected, other.Expected) || !SliceRequests.SameRequest(clear.Request, other.Request)) &&
                    (IntersectsImage(other.Expected.Description) || IntersectsImage(other.Request.Description)))
                    return false;
            }
            foreach (var (image, request) in requests.NativeColorUses)
                if ((image != clear.Image || !SliceRequests.SameRequest(request, clear.Request)) &&
                    IntersectsImage(request.Description)) return false;
            foreach (var (image, request) in requests.NativeColorEntries)
                if (!(image == clear.Image && SliceRequests.SameRequest(request, clear.Request)) &&
                    IntersectsImage(request.Description)) return false;

            // These CPU reads were baked into the items. Moving a clear ahead of them must
            // not change those bytes or turn a previously clean read into a GPU-owned read.
            for (var index = segment.First; index < segment.First + segment.Count; index++)
            {
                var reads = slice.Items[index].Work switch
                {
                    AgcExports.DeferredDraw draw => draw.Reads,
                    AgcExports.DeferredDispatch { Cancelled: false } dispatch => dispatch.Reads,
                    _ => null,
                };
                if (reads is null) continue;
                for (var read = 0; read < reads.Count; read++)
                {
                    var size = (ulong)reads.Bytes(read, out var address).Length;
                    var span = new GuestSpan(address, size);
                    if (size == 0 || !span.IsValid) return false;
                    if (reads.IsClean(read))
                    {
                        var page = address & ~(TrackerLayout.PageBytes - 1);
                        var end = (span.End + TrackerLayout.PageBytes - 1) & ~(TrackerLayout.PageBytes - 1);
                        span = new GuestSpan(page, end - page);
                    }
                    if (IntersectsClear(span)) return false;
                }
            }
            return true;

            bool IntersectsImage(in ImageDescription description) =>
                IntersectsClear(description.Data) || IntersectsClear(description.Stencil) || IntersectsClear(ColorMetadataRange(description));
            bool IntersectsClear(GuestSpan span) => RangesOverlap(data, span) || RangesOverlap(keys, span);
        }

        private static bool RangesOverlap(GuestSpan left, GuestSpan right) =>
            left.Size != 0 && right.Size != 0 && left.Address < right.End && right.Address < left.End;

        private bool DescribesPendingKeys(SliceRequests requests, in ImageSliceUse use)
        {
            if (use.Request.Description.Metadata.NativeColorClear) return _imageCache.HoldsUnclearedDcc(use);
            foreach (var (image, request, metadataBaseLayer) in requests.DccRedescriptions)
                if (image == use.Image && SliceRequests.SameRequest(request, use.Request))
                    return ReferenceEquals(_imageCache.PeekImage(image), use.Expected) && _imageCache.DccRedescriptionStillHolds(image, request, metadataBaseLayer);
            return false;
        }
        private bool PendingColorMetadataStillHolds(SliceRequests requests, bool native)
        {
            // This path waits in stream order through the ordinary cutter. It never runs a producer
            // early or reads back GPU-owned keys to make a recorded command usable.
            // Stores of the segment through addresses are no more known to a lookup on the render thread before they are reported.
            if (_commandThread is not { } thread || thread.Executed < requests.PendingMetadataWriter) return false;
            if (requests.PendingColorMetadataUses is not { Count: > 0 } uses) return false;

            foreach (var pending in uses)
            {
                if (!KeysReady(pending.RequestedRange) || !KeysReady(pending.CachedRange)) return false;

                var use = pending.Use;
                if (!use.Image.IsValid) continue;

                if (!KeepsKeyOrder && requests.NativeColorEntries.Count != 0 && use.Request.Description is
                    { Resources.Levels: 1, Metadata: { Kind: MetadataKind.Dcc, NativeColorClear: false, Range.Size: > 0 } metadata })
                {
                    // Explicit lookup removes the registration at this address. The join applies native
                    // entries after validation, so the absence of a registration now is insufficient.
                    foreach (var (_, entry) in requests.NativeColorEntries)
                        if (entry.Description.Metadata.Range.Address == metadata.Range.Address)
                            return false;
                }

                var current = use.Expected.Description.Metadata;
                var relaxed = native && use.Request.Description.Metadata.NativeColorClear && pending.CachedMetadata.NativeColorClear &&
                    current.NativeColorClear && !current.SameAs(pending.CachedMetadata);
                var range = ColorMetadataRange(use.Expected.Description);
                if (pending.CachedRange != range && !(relaxed && KeysReady(range))) return false;
                // With the current description the proof keeps its identity check; a native request needs nothing more.
                if (!_imageCache.PendingColorMetadataLookupIsNoop(use, relaxed ? current : pending.CachedMetadata) &&
                    !(KeepsKeyOrder && DescribesPendingKeys(requests, use)))
                    return false;
                if (use.Request.Role == ImageRole.ColorTarget && PendingColorTargetDccClear(_imageCache, use.Request) is not null) return false;
            }

            return true;

            bool KeysReady(GuestSpan range) => range.Size == 0 ||
                (!HasPendingMemoryPublication(range.Address, range.Size) && !_bufferCache.HasGpuDirtyBytes(range.Address, range.Size) &&
                 !SegmentWritesKeys(range));

            bool SegmentWritesKeys(GuestSpan range)
            {
                if (requests.WritesRange(range)) return true;
                if (requests.GpuWordCopies is { } copies)
                    foreach (var copy in copies)
                        if (Overlaps(range, copy)) return true;
                foreach (var image in requests.Images)
                {
                    if (image.Request.Role is not (ImageRole.ColorTarget or ImageRole.StorageImage or ImageRole.DepthTarget))
                        continue;
                    var requested = image.Request.Description;
                    var cached = image.Expected.Description;
                    if (Overlaps(range, requested.Data) || Overlaps(range, requested.Stencil) ||
                        Overlaps(range, cached.Data) || Overlaps(range, cached.Stencil))
                        return true;
                }
                return false;
            }

            static bool Overlaps(GuestSpan range, GuestSpan other) =>
                other.Size != 0 && other.Address < range.End && range.Address < other.End;
        }
    }
}
