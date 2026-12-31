// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.InteropServices;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.Libs.VideoOut;
using Silk.NET.Vulkan;

namespace SharpEmu.Libs.Gpu.Images;

// What a depth bind does to the target's aspects. The stencil plane is the guest's memory: the depth image claims it only when
// the bind tests or writes stencil (the DB leaves it alone otherwise), and takes its GPU ownership only when stencil is written.
public readonly record struct DepthTargetUse(ImageAspectFlags Writes, bool StencilTested)
{
    public static DepthTargetUse Full { get; } = new(ImageAspectFlags.DepthBit | ImageAspectFlags.StencilBit, true);

    public bool WritesAnyAspect => Writes != ImageAspectFlags.None;

    public bool WritesStencil => (Writes & ImageAspectFlags.StencilBit) != 0;

    public bool UsesStencil => StencilTested || WritesStencil;

    // Whether a target acquired for this use serves the other one too.
    public bool Covers(DepthTargetUse other) => (other.Writes & ~Writes) == 0 && (UsesStencil || !other.UsesStencil);

    public DepthTargetUse With(DepthTargetUse other) => new(Writes | other.Writes, StencilTested || other.StencilTested);
}

// Recorded as each distinct image use enters the worker's journal. The slot's generation identifies its
// occupant, and the cache's state epoch advances on unregistration, erasure, parking, rebind and stencil adoption.
internal struct SliceImageValidationProof
{
    private GuestImageCache? _cache;
    private long _epoch;
    private int _count;

    internal SliceImageValidationProof(GuestImageCache cache) => (_cache, _epoch) = (cache, cache.StateEpoch);

    internal void Add(ResourceSlotIdentifier slot, CachedImage? image)
    {
        if (_cache is null) return;
        if (image is not { Registered: true, Parked: false } || image.Binding.NeedsRebind || image.DepthOwner.IsValid ||
            !ReferenceEquals(image.RegistrationCache, _cache) || image.RegistrationSlot != slot)
            _cache = null;
        else
            _count++;
    }

    internal readonly bool Holds(GuestImageCache cache, int uses) =>
        uses != 0 && _count == uses && ReferenceEquals(_cache, cache) && _epoch == cache.StateEpoch;
}

public readonly record struct ImageSliceUse(ResourceSlotIdentifier Image, CachedImage Expected, ImageRequest Request, DepthTargetUse? Depth = null)
{
    // A field, so that reading the large request does not copy it.
    public readonly ImageRequest Request = Request;
}

// Lookups and view acquisitions that only read the cache, for recording threads that run ahead of
// the stream order; the mutations they skip are applied in stream order by ApplyUse.
public sealed partial class GuestImageCache
{
    private enum SliceLookupFailure
    {
        Display,
        TargetDccSync,
        NoCandidate,
        Format,
        Resources,
        ViewType,
        Unregistered,
        TextureMetadata,
        TextureDccSync,
        DccClear,
        NullImage,
        DepthRecreate,
        Grow,
        Park,
        Unresolved,
        ChangedAtJoin,
        MetadataChangedAtJoin,
        DepthUnregistered,
        DepthOwner,
        DepthRebind,
        DepthMetadataAddress,
        DepthMetadataSize,
        DepthMetadataKind,
        DepthMetadataCompression,
        DepthMetadataUnregistered,
        DepthStencil,
        DepthStencilAssociation,
        TargetAlias,
        GoneAtJoin,
        UnregisteredAtJoin,
        MovedOut,
        ResidentLevels,
    }

    private static readonly string[] SliceLookupFailureNames =
    [
        "display", "target_dcc_sync", "no_candidate", "format", "resources", "view_type", "unregistered", "texture_metadata", "texture_dcc_sync", "dcc_clear",
        "null_image", "depth_recreate", "grow", "park", "unresolved", "changed_at_join", "metadata_changed_at_join",
        "depth_unregistered", "depth_owner", "depth_rebind", "depth_metadata_address", "depth_metadata_size", "depth_metadata_kind", "depth_metadata_compression", "depth_metadata_unregistered", "depth_stencil", "depth_stencil_association",
        "target_alias", "gone_at_join", "unregistered_at_join", "moved_out", "resident_levels",
    ];
    private static readonly string[] SliceLookupRoleNames = ["texture", "storage", "color", "depth", "display"];
    private static readonly long[] SliceLookupFailures = new long[SliceLookupFailureNames.Length];
    private static readonly long[] SliceLookupRoleFailures = new long[SliceLookupRoleNames.Length];

    private static bool SliceLookupFailed(SliceLookupFailure reason, ImageRole role)
    {
        Interlocked.Increment(ref SliceLookupFailures[(int)reason]);
        Interlocked.Increment(ref SliceLookupRoleFailures[(int)role]);
        return false;
    }

    private static long _parks;
    private static long _parkReleases;
    private static long _unparks;
    private static long _parkExpiries;

    public static string TakeSliceLookupReport() =>
        "lookup_fail=" + TakeCounts(SliceLookupFailures, SliceLookupFailureNames) + " lookup_fail_role=" + TakeCounts(SliceLookupRoleFailures, SliceLookupRoleNames) +
        FormattableString.Invariant($" parks={Interlocked.Exchange(ref _parks, 0)} park_releases={Interlocked.Exchange(ref _parkReleases, 0)} unparks={Interlocked.Exchange(ref _unparks, 0)} park_expiries={Interlocked.Exchange(ref _parkExpiries, 0)}") +
        " metadata_changes=" + TakeMetadataChangeReport();

    private static string TakeCounts(long[] counters, string[] names)
    {
        var parts = new List<string>();
        for (var index = 0; index < counters.Length; index++)
        {
            var count = Interlocked.Exchange(ref counters[index], 0);
            if (count != 0)
            {
                parts.Add(names[index] + ":" + count.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
        }

        return string.Join(",", parts);
    }

    public CachedImage? PeekImage(ResourceSlotIdentifier imageIdentifier) => _slots.TryGet(imageIdentifier);

    // The image with the depth image it leads to when it is a stencil plane's record, as one state: the render thread
    // moves such a record to another depth image, detaching it first, under the lock.
    internal CachedImage? PeekImage(ResourceSlotIdentifier imageIdentifier, out ResourceSlotIdentifier depthOwner)
    {
        using var held = _lock.Read();
        var image = _slots.TryGet(imageIdentifier);
        depthOwner = image?.DepthOwner ?? ResourceSlotIdentifier.Invalid;
        return image;
    }

    public bool TryFindImageForSlice(ref ImageRequest request, bool exactFormat, out ResourceSlotIdentifier result) =>
        TryFindImageForSlice(ref request, exactFormat, out result, nativeClearFollows: false);

    internal bool TryFindImageForSlice(ref ImageRequest request, bool exactFormat, out ResourceSlotIdentifier result, bool nativeClearFollows) =>
        TryFindImageForSlice(ref request, exactFormat, out result, nativeClearFollows, out var redescribes) && !redescribes;

    // redescribes: the lookup is complete once the join has called RedescribeDcc for it.
    internal bool TryFindImageForSlice(ref ImageRequest request, bool exactFormat, out ResourceSlotIdentifier result, bool nativeClearFollows, out bool redescribes)
    {
        redescribes = false;
        var metadataBaseLayer = request.View.BaseLayer;
        using var profileScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.ImageLookup);
        result = ResourceSlotIdentifier.Invalid;
        ValidateRequest(request);
        using var held = _lock.Read();
        if (ImageDescription.IsEmptyRange(request.Description.Data))
        {
            return _nullImages.TryGetValue(NullImageKey(request), out result) ||
                SliceLookupFailed(SliceLookupFailure.NullImage, request.Role);
        }

        if (request.Role == ImageRole.DisplaySurface)
        {
            return SliceLookupFailed(SliceLookupFailure.Display, request.Role);
        }

        // A stencil view of a depth image's stencil plane finds the plane's record, as the serial lookup does (LookUpImage):
        // the record leads to the depth image (ImageRequestBuilders.ValidateTextureOwner).
        if (ReadsStencilPlane(request))
        {
            foreach (var candidate in CollectImagesInRange(request.Description.Data.Address, 1))
            {
                TakeNewerStencilPlaneRecord(candidate, request, ref result);
            }

            if (result.IsValid && _slots[result].DepthOwner.IsValid)
            {
                return true;
            }

            result = ResourceSlotIdentifier.Invalid;
        }

        var readsKeysBack = nativeClearFollows && request.Description.Metadata.NativeColorClear;
        if (request.Role == ImageRole.ColorTarget && !readsKeysBack && request.Description.DccSliceSize is var targetSliceSize and not 0 &&
            GuestDccMetadataNeedsSync(request.Description.Metadata.Range.Address, targetSliceSize, request.View.BaseLayer, request.View.LayerCount))
        {
            return SliceLookupFailed(SliceLookupFailure.TargetDccSync, request.Role);
        }

        if (!TryReuseLookupForSlice(ref request, exactFormat, out result))
        {
            var candidates = CollectImagesInRange(request.Description.Data.Address, request.Description.Data.Size);
            foreach (var candidate in candidates)
            {
                if (HasSameBacking(_slots[candidate].Description, request.Description, exactFormat) &&
                    !HoldsAnotherTexture(request.Description, request.Role, _slots[candidate]))
                {
                    result = candidate;
                }
            }

            var viewMip = -1;
            var viewLayer = -1;
            if (!result.IsValid && !TryResolveOverlapsForSlice(request.Description, request.Role, candidates, exactFormat, out result, out viewMip, out viewLayer, out var failure))
            {
                if (failure is not (SliceLookupFailure.Park or SliceLookupFailure.Unresolved or SliceLookupFailure.NoCandidate) ||
                    FindParkedImage(in request, exactFormat) is not { IsValid: true } parked || !ServesAlone(in request, parked))
                {
                    return SliceLookupFailed(failure, request.Role);
                }

                (result, viewMip, viewLayer) = (parked, -1, -1);
            }

            var resolved = _slots[result];
            if (exactFormat && resolved.Description.PixelFormat != request.Description.PixelFormat)
            {
                result = ResourceSlotIdentifier.Invalid;
                return SliceLookupFailed(SliceLookupFailure.Format, request.Role);
            }

            if (LacksSubresources(resolved.Description, request.Description) ||
                resolved.Description.FirstLevel > request.Description.FirstLevel ||
                resolved.Description.FirstLevel + resolved.Description.Resources.Levels <
                    request.Description.FirstLevel + request.Description.Resources.Levels)
            {
                result = ResourceSlotIdentifier.Invalid;
                return SliceLookupFailed(SliceLookupFailure.Resources, request.Role);
            }

            if (!resolved.SupportsViewType(request.View) ||
                (request.Role == ImageRole.StorageImage && resolved.Description.IsBlock && !request.Description.IsBlock &&
                 (resolved.Backing.Usage & ImageUsageFlags.StorageBit) == 0) ||
                ((viewMip >= 0 || viewLayer >= 0) && resolved.Description.ViewsBlocksOf(request.Description) &&
                 (request.Description.IsBlock || request.Role is not (ImageRole.Texture or ImageRole.StorageImage) ||
                  request.View.LevelCount > 1 || request.View.LayerCount > 1)))
            {
                result = ResourceSlotIdentifier.Invalid;
                return SliceLookupFailed(SliceLookupFailure.ViewType, request.Role);
            }

            if (viewMip >= 0)
            {
                request.View = request.View with { BaseLevel = (uint)viewMip };
            }
            else
            {
                request.View = ImageRequestBuilders.RebaseView(request.View, request.Description.FirstLevel - resolved.Description.FirstLevel);
            }

            if (viewLayer >= 0)
            {
                request.View = request.View with { BaseLayer = (uint)viewLayer };
            }
        }

        var image = _slots[result];
        if (!image.Registered)
        {
            result = ResourceSlotIdentifier.Invalid;
            return SliceLookupFailed(SliceLookupFailure.Unregistered, request.Role);
        }

        // The serial lookup brings it back to device-local memory first (BringBackMovedOutTarget).
        if (image.MovedOutIdle)
        {
            result = ResourceSlotIdentifier.Invalid;
            return SliceLookupFailed(SliceLookupFailure.MovedOut, request.Role);
        }

        // Which target of a kept pair a use of the memory names depends on the writes before it in stream order, and a
        // segment's own writes are applied only at its join: the serial path takes every use of a pair's memory.
        if (image.KeptAlias is { Registered: true })
        {
            result = ResourceSlotIdentifier.Invalid;
            return SliceLookupFailed(SliceLookupFailure.TargetAlias, request.Role);
        }

        if (request.Role == ImageRole.ColorTarget && ColorTargetNeedsNewBacking(image, request))
        {
            result = ResourceSlotIdentifier.Invalid;
            return SliceLookupFailed(SliceLookupFailure.Grow, request.Role);
        }

        if (request.Role is ImageRole.Texture or ImageRole.StorageImage)
        {
            if (request.Description.Metadata.Kind == MetadataKind.Dcc && request.Description.Metadata.Range.Size == 0 &&
                image.Description.Metadata.Kind == MetadataKind.None)
            {
                return SliceLookupFailed(SliceLookupFailure.TextureMetadata, request.Role);
            }

            if (TextureKeysNeedSync(image, in request, readsKeysBack))
            {
                return SliceLookupFailed(SliceLookupFailure.TextureDccSync, request.Role);
            }
        }

        // MaterializeDccClear returns immediately for native metadata. These callers check the
        // view-aware native clear next and record its ordered join validation or run the item inline.
        if (nativeClearFollows && request.Description.Metadata.NativeColorClear &&
            request.Description.Metadata.Kind == MetadataKind.Dcc)
        {
            return true;
        }

        if (DccClearMaterializationIsNoop(image, in request))
        {
            return true;
        }

        redescribes = OnlyRedescribesDcc(image, in request, metadataBaseLayer);
        return redescribes || SliceLookupFailed(SliceLookupFailure.DccClear, request.Role);
    }

    // The serial overlap loop restricted to the outcomes that leave the cache unchanged; false names
    // the mutation the render thread has to perform instead.
    private bool TryResolveOverlapsForSlice(in ImageDescription requested, ImageRole role, in ImageQueryResults candidates, bool exactFormat,
        out ResourceSlotIdentifier result, out int mip, out int layer, out SliceLookupFailure failure)
    {
        result = ResourceSlotIdentifier.Invalid;
        mip = -1;
        layer = -1;
        foreach (var candidate in candidates)
        {
            mip = -1;
            layer = -1;
            var merged = result.IsValid ? _slots[result].Description : requested;
            if (!TryResolveOverlapForSlice(merged, role, candidate, result, exactFormat, out var resolved, out var resolvedMip, out var resolvedLayer, out failure))
            {
                return false;
            }

            if (resolved.IsValid)
            {
                result = resolved;
                mip = resolvedMip;
                layer = resolvedLayer;
                if (mip >= 0 || layer >= 0)
                {
                    break;
                }
            }
        }

        failure = candidates.Count == 0 ? SliceLookupFailure.NoCandidate : SliceLookupFailure.Unresolved;
        return result.IsValid;
    }

    private bool TryResolveOverlapForSlice(in ImageDescription requested, ImageRole role, ResourceSlotIdentifier candidate, ResourceSlotIdentifier merged, bool exactFormat,
        out ResourceSlotIdentifier resolved, out int mip, out int layer, out SliceLookupFailure failure)
    {
        resolved = merged;
        mip = -1;
        layer = -1;
        failure = SliceLookupFailure.Unresolved;
        if (_slots.TryGet(candidate) is not { } cached)
        {
            return true;
        }

        ref readonly var cachedInfo = ref cached.Description;
        if (requested.FirstLevel != 0 || cachedInfo.FirstLevel != 0)
        {
            if (role != ImageRole.Texture && ReplacesResidentLevels(requested, cached))
            {
                failure = SliceLookupFailure.ResidentLevels;
                return false;
            }

            return true;
        }

        var currentTick = _scheduler.CurrentTick;
        var usedThisFrame = UsedThisFrameForOverlap(cached);
        var safeToDelete = !usedThisFrame && currentTick - Math.Min(currentTick, cached.LastAccessTick) > TicksBeforeRemoval;
        if (requested.Data.Address == cachedInfo.Data.Address &&
            requested.BlockExtent.Width == cachedInfo.BlockExtent.Width && requested.BlockExtent.Height == cachedInfo.BlockExtent.Height &&
            requested.BytesPerBlock * requested.Samples == cachedInfo.BytesPerBlock * cachedInfo.Samples)
        {
            if (cachedInfo.IsDepth || requested.IsDepth)
            {
                // A target kept apart from one of the other kind is linked to it by the serial lookup (KeepsTargetAliasApart).
                if (KeepsTargetAliasApart(requested, role, cached))
                {
                    failure = SliceLookupFailure.TargetAlias;
                    return false;
                }

                if (DepthOverlapRecreates(requested, role, cached, exactFormat))
                {
                    failure = SliceLookupFailure.DepthRecreate;
                    return false;
                }

                resolved = candidate;
                return true;
            }

            if (requested.IsBlock != cachedInfo.IsBlock &&
                (!requested.SameTiling(cachedInfo) ||
                 !SameMipLayout(requested, cachedInfo, (int)Math.Min(requested.Resources.Levels, cachedInfo.Resources.Levels))))
            {
                if (requested.FindMatchingMipLevel(cachedInfo) is var viewMip and >= 0)
                {
                    mip = viewMip;
                    layer = requested.FindMatchingArraySlice(cachedInfo, viewMip);
                    resolved = candidate;
                    return true;
                }

                failure = SliceLookupFailure.Park;
                return !safeToDelete;
            }

            if ((requested.IsBlock && !cachedInfo.IsBlock) || (requested.Data.Size == cachedInfo.Data.Size && (requested.IsVolume || cachedInfo.IsVolume)))
            {
                failure = SliceLookupFailure.Grow;
                return false;
            }

            if (!requested.SameTiling(cachedInfo) || HoldsAnotherTexture(requested, role, cached) ||
                (requested.Resources == cachedInfo.Resources && !SameMipLayout(requested, cachedInfo)))
            {
                if (safeToDelete)
                {
                    failure = SliceLookupFailure.Park;
                    return false;
                }

                return true;
            }

            if (requested.Data.Size == cachedInfo.Data.Size && requested.Resources == cachedInfo.Resources && requested.Type == cachedInfo.Type &&
                requested.Extent.Width > cachedInfo.Extent.Width && requested.Extent.Height >= cachedInfo.Extent.Height &&
                requested.Extent.Depth >= cachedInfo.Extent.Depth && ViewFormatRules.AreCompatible(cachedInfo.PixelFormat, requested.PixelFormat))
            {
                failure = SliceLookupFailure.Grow;
                return false;
            }

            if (IsResizeSibling(requested, cachedInfo))
            {
                resolved = ResourceSlotIdentifier.Invalid;
                return true;
            }

            if (requested.Type == cachedInfo.Type && LieApart(requested.Resources, cachedInfo.Resources))
            {
                failure = SliceLookupFailure.Park;
                return !safeToDelete;
            }

            if (requested.PixelFormat != cachedInfo.PixelFormat || requested.Data.Size <= cachedInfo.Data.Size)
            {
                var viewed = merged.IsValid ? merged : candidate;
                resolved = _slots.TryGet(viewed) is { } image && ViewFormatRules.AreCompatible(image.Description.PixelFormat, requested.PixelFormat)
                    ? viewed
                    : ResourceSlotIdentifier.Invalid;
                return true;
            }

            failure = SliceLookupFailure.Grow;
            return false;
        }

        var requestedMip = requested.FindMatchingMipLevel(cachedInfo);
        if (requestedMip >= 0)
        {
            mip = requestedMip;
            layer = requested.FindMatchingArraySlice(cachedInfo, requestedMip);
            resolved = candidate;
            return true;
        }

        if (cachedInfo.FindMatchingMipLevel(requested) >= 0)
        {
            failure = SliceLookupFailure.Grow;
            return false;
        }

        if (requested.Data.Address >= cachedInfo.Data.Address && safeToDelete)
        {
            failure = SliceLookupFailure.Park;
            return false;
        }

        return true;
    }

    private bool ServesAlone(in ImageRequest request, ResourceSlotIdentifier imageIdentifier)
    {
        if (request.Description.FirstLevel != 0 || _slots[imageIdentifier].DimensionTwin is not null) return false;
        foreach (var other in CollectImagesInRange(request.Description.Data.Address, request.Description.Data.Size, includeParked: true))
        {
            if (other == imageIdentifier) continue;
            var stays = TryResolveOverlapForSlice(request.Description, request.Role, other, ResourceSlotIdentifier.Invalid, exactFormat: false,
                out var resolved, out _, out _, out var failure);
            if (stays ? resolved.IsValid : failure != SliceLookupFailure.Park) return false;
        }

        return true;
    }

    private bool CanTakeTurn(in ImageRequest request, ResourceSlotIdentifier imageIdentifier, CachedImage image) =>
        CanPark(image) && image is { MovedOutIdle: false, KeptAlias: not { Registered: true } } && ServesParked(image, in request, exactFormat: false) &&
        ServesAlone(in request, imageIdentifier);

    private void TakeTurn(in ImageRequest request, ResourceSlotIdentifier imageIdentifier)
    {
        using var held = _lock.Hold();
        Unpark(imageIdentifier);
        foreach (var other in FindImagesInRange(request.Description.Data.Address, request.Description.Data.Size, pageOverlap: false))
        {
            if (other != imageIdentifier && !TryResolveOverlapForSlice(request.Description, request.Role, other, ResourceSlotIdentifier.Invalid,
                    exactFormat: false, out _, out _, out _, out var failure) && failure == SliceLookupFailure.Park)
            {
                ParkOrReleaseImage(other);
            }
        }
    }

    private bool TryReuseLookupForSlice(ref ImageRequest request, bool exactFormat, out ResourceSlotIdentifier result)
    {
        result = ResourceSlotIdentifier.Invalid;
        if (!LookupMemoEnabled || _lookups is not { } lookups)
        {
            return false;
        }

        ref var memo = ref lookups[LookupSlot(request, exactFormat)];
        if (memo.ExactFormat != exactFormat || !SameRequest(memo.Request, request) || !LookupUnchangedSince(memo.Generation, memo.Begin, memo.End) ||
            _slots.TryGet(memo.Result) is not { Registered: true } image || (image.Parked && !CanTakeTurn(in request, memo.Result, image)))
        {
            return false;
        }

        memo.Generation = _lookupGeneration;
        request.View = memo.View;
        result = memo.Result;
        return true;
    }

    private ImageQueryResults CollectImagesInRange(ulong address, ulong size, bool includeParked = false)
    {
        var result = new ImageQueryResults();
        if (!ImagePageOwnerTable.TryGetPageRange(address, size, out var first, out var lastExclusive))
        {
            return result;
        }

        for (var page = first; page < lastExclusive; page++)
        {
            var owners = _pageOwners.Find(page);
            if (owners == null)
            {
                continue;
            }

            for (var ownerIndex = 0; ownerIndex < owners.Count; ownerIndex++)
            {
                var imageIdentifier = owners[ownerIndex];
                var image = _slots.TryGet(imageIdentifier);
                if (image == null || (image.Parked && !includeParked) || page != Math.Max(first, image.Description.Data.Address >> ImagePageOwnerTable.PageBits) ||
                    !image.Overlaps(address, size))
                {
                    continue;
                }

                result.Add(imageIdentifier);
            }
        }

        return result;
    }

    // The join reads the keys of a native clear back in front of its item (SynchronizeColorMetadata).
    private bool TextureKeysNeedSync(CachedImage image, in ImageRequest request, bool readsKeysBack)
    {
        var keys = image.Description.Metadata.Range;
        return image.Description.DccSliceSize is var sliceSize and not 0 && !(readsKeysBack && keys == request.Description.Metadata.Range) &&
            GuestDccMetadataNeedsSync(keys.Address, sliceSize, request.View.BaseLayer, request.View.LayerCount);
    }

    private bool GuestDccMetadataNeedsSync(ulong metadataAddress, ulong sliceSize, uint baseLayer, uint layerCount)
    {
        if (metadataAddress == 0 || sliceSize == 0 || layerCount == 0 ||
            (ulong)baseLayer + layerCount > (ulong.MaxValue - metadataAddress) / sliceSize)
        {
            return false;
        }

        var address = metadataAddress + (ulong)baseLayer * sliceSize;
        var size = (ulong)layerCount * sliceSize;
        return IsValidRange(address, size) && _bufferCache.HasGpuDirtyBytes(address, size);
    }

    private bool DccClearMaterializationIsNoop(CachedImage image, in ImageRequest request)
    {
        ref readonly var description = ref request.Description;
        if (description.Metadata.Kind != MetadataKind.Dcc)
        {
            return true;
        }

        if (!image.Description.Metadata.SameAs(description.Metadata))
        {
            return false;
        }

        var range = description.Metadata.Range;
        if (range.Size == 0 || description.Resources.Levels != 1 || image.Description.Resources.Levels != 1)
        {
            return true;
        }

        return DccKeysHoldNoClear(in request, request.View.BaseLayer);
    }

    private static readonly bool RedescribesAtJoins = Environment.GetEnvironmentVariable("SHARPEMU_JOIN_DCC_DESCRIPTION") != "0";

    // Whether the lookup would change only how the image describes the DCC it already has.
    private bool OnlyRedescribesDcc(CachedImage image, in ImageRequest request, uint metadataBaseLayer)
    {
        ref readonly var description = ref request.Description;
        var range = description.Metadata.Range;
        if (!RedescribesAtJoins || description.Metadata.Kind != MetadataKind.Dcc || description.Metadata.NativeColorClear ||
            !RedescribesDcc(in image.Description.Metadata, range.Address, _surfaceMetadata.GetValueOrDefault(range.Address)))
        {
            return false;
        }

        return range.Size == 0 || description.Resources.Levels != 1 ||
            (HasDccSliceLayout(range, description.TransferLayers) && DccKeysHoldNoClear(in request, metadataBaseLayer));
    }

    internal bool DccRedescriptionStillHolds(ResourceSlotIdentifier imageIdentifier, in ImageRequest request, uint metadataBaseLayer)
    {
        using var held = _lock.Read();
        return _slots.TryGet(imageIdentifier) is { } image &&
            (DccClearMaterializationIsNoop(image, in request) || OnlyRedescribesDcc(image, in request, metadataBaseLayer));
    }

    // The native checks of the join decide the rest of a native use.
    internal bool HoldsUnclearedDcc(in ImageSliceUse use)
    {
        using var held = _lock.Read();
        var keys = use.Request.Description.Metadata.Range.Address;
        return _slots.TryGet(use.Image) is { } image && ReferenceEquals(image, use.Expected) &&
            use.Request.Description.Metadata.Kind == MetadataKind.Dcc &&
            RedescribesDcc(in image.Description.Metadata, keys, _surfaceMetadata.GetValueOrDefault(keys));
    }

    internal void RedescribeDcc(ResourceSlotIdentifier imageIdentifier, in ImageRequest request) => DescribeDcc(imageIdentifier, in request);

    private bool DccKeysHoldNoClear(in ImageRequest request, uint baseLayer)
    {
        ref readonly var description = ref request.Description;
        var range = description.Metadata.Range;
        var layers = description.TransferLayers;
        if (!ImageDescription.IsValidRange(range) || layers == 0 || range.Size % layers != 0)
        {
            return false;
        }

        var view = request.View;
        var volume = description.IsVolume && view.Type == ImageViewType.Type3D;
        var first = volume ? 0u : baseLayer;
        var count = volume ? description.Extent.Depth : view.LayerCount;
        if (first >= layers || count == 0 || count > layers - first)
        {
            return false;
        }

        var sliceSize = range.Size / layers;
        if (_bufferCache.HasGpuDirtyBytes(range.Address + sliceSize * first, sliceSize * count))
        {
            return false;
        }

        Span<byte> firstByte = stackalloc byte[1];
        for (uint slice = 0; slice < count; slice++)
        {
            var address = range.Address + sliceSize * (first + slice);
            if (!_backing.TryReadBacking(address, firstByte))
            {
                return false;
            }

            if (PackedClearValue.TryDecodeDccColor(request.ColorMetadataFormat, firstByte[0] * 0x01010101u, description.Metadata,
                    allowClearToRegister: request.Role == ImageRole.ColorTarget, out _))
            {
                return false;
            }
        }

        return true;
    }

    public bool IsStaleForSlice(ResourceSlotIdentifier imageIdentifier)
    {
        var image = _slots.TryGet(imageIdentifier);
        return image is null || (!image.Registered && !ImageDescription.IsEmptyRange(image.Description.Data)) || image.Binding.NeedsRebind;
    }

    public bool CanReuseAcquiredForSlice(ResourceSlotIdentifier imageIdentifier, ulong backing, ulong textureMetadata = 0)
    {
        if (_slots.TryGet(imageIdentifier) is not { Registered: true, Parked: false } image || image.DepthOwner.IsValid ||
            image.Binding.NeedsRebind || image.IsCpuDirty || image.IsBufferModified || image.Backing.Handle.Handle != backing) return false;
        if (!image.MayClearDepthBeforeSample) return true;
        using var held = _lock.Read();
        return !SampleClearsDepth(image, textureMetadata);
    }

    public bool TryRememberedForSlice(ResourceSlotIdentifier imageIdentifier, ref ulong generation, ulong begin, ulong end)
    {
        using var held = _lock.Read();
        if (!LookupUnchangedSince(generation, begin, end) || _slots.TryGet(imageIdentifier) is not { Registered: true, Parked: false })
        {
            return false;
        }

        generation = _lookupGeneration;
        return true;
    }

    public bool CompleteLookupIsNoopForSlice(ResourceSlotIdentifier imageIdentifier, in ImageRequest request) =>
        CanCompleteLookupForSlice(imageIdentifier, in request, request.View.BaseLayer, out var redescribes) && !redescribes;

    internal bool CanCompleteLookupForSlice(ResourceSlotIdentifier imageIdentifier, in ImageRequest request, uint metadataBaseLayer, out bool redescribes)
    {
        redescribes = false;
        using var held = _lock.Read();
        var image = _slots.TryGet(imageIdentifier);
        if (image is null)
        {
            return false;
        }

        if (request.Role is ImageRole.Texture or ImageRole.StorageImage)
        {
            if (request.Description.Metadata.Kind == MetadataKind.Dcc && request.Description.Metadata.Range.Size == 0 &&
                image.Description.Metadata.Kind == MetadataKind.None)
            {
                return false;
            }

            if (TextureKeysNeedSync(image, in request, request.Description.Metadata.NativeColorClear))
            {
                return false;
            }
        }

        if (request.Role == ImageRole.DisplaySurface)
        {
            return false;
        }

        // The native clear check that follows takes the rest, as in TryFindImageForSlice.
        if (request.Description.Metadata is { NativeColorClear: true, Kind: MetadataKind.Dcc } || DccClearMaterializationIsNoop(image, in request))
        {
            return true;
        }

        redescribes = OnlyRedescribesDcc(image, in request, metadataBaseLayer);
        return redescribes;
    }

    internal bool PendingColorMetadataLookupIsNoop(in ImageSliceUse use, in MetadataDescription recorded)
    {
        using var held = _lock.Read();
        var image = _slots.TryGet(use.Image);
        if (!ReferenceEquals(image, use.Expected) || image is null || !image.Description.Metadata.SameAs(recorded))
            return false;

        ref readonly var request = ref use.Request;
        ref readonly var metadata = ref request.Description.Metadata;
        if (metadata.NativeColorClear) return true; // The existing native join checks re-run settlement.
        if (recorded.NativeColorClear) return false;
        if (HasExplicitKeys(request.Description)) return ExplicitLookupIsNoop(image, request);
        // Uses without keys of their own keep the conservative tracked-clear check, including a missing registration.
        if (recorded.Kind == MetadataKind.Dcc && AnyCoveredSliceClear(recorded.Range.Address, request.View)) return false;

        if (request.Role is ImageRole.Texture or ImageRole.StorageImage && recorded.Kind == MetadataKind.Dcc && metadata.Range.Size == 0)
        {
            InertDccKeys lastInert = default;
            if (!DccKeysAreInert(image.Description, request, ref lastInert)) return false;
        }

        return DccClearMaterializationIsNoop(image, request);
    }

    private static bool HasExplicitKeys(in ImageDescription description) =>
        description.Metadata is { Kind: MetadataKind.Dcc, NativeColorClear: false, Range.Size: not 0 } && description.Resources.Levels == 1;

    // Explicit lookup can unregister the surface or materialize keys with the original layer index.
    // Only use the recorded view's probe when the backing did not rebase it and has one level.
    private bool ExplicitLookupIsNoop(CachedImage image, in ImageRequest request)
    {
        var range = request.Description.Metadata.Range;
        var layers = request.Description.TransferLayers;
        return !_surfaceMetadata.ContainsKey(range.Address) && image.Description.Resources.Levels == 1 &&
               request.Description.Data.Address == image.Description.Data.Address && layers != 0 &&
               range.Size % layers == 0 && ((range.Address | range.Size / layers) & 0xfff) == 0 && DccClearMaterializationIsNoop(image, request);
    }

    public bool TryPrepareTextureViewForSlice(ResourceSlotIdentifier imageIdentifier, in ImageRequest request, out ImageView view)
    {
        using var profileScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.ImageAcquire);
        view = default;
        if (request.Role is not (ImageRole.Texture or ImageRole.StorageImage))
        {
            return false;
        }

        using var held = _lock.Read();
        var image = _slots.TryGet(imageIdentifier);
        if (image is null)
        {
            return false;
        }

        var hasData = !ImageDescription.IsEmptyRange(image.Description.Data);
        if (hasData && (!image.Registered || image.DepthOwner.IsValid || image.Binding.NeedsRebind))
        {
            return false;
        }

        if (hasData && image.Description.Metadata.Compression != DisplayCompression.Uncompressed && (image.IsBufferModified || image.IsDefinitelyCpuDirty))
        {
            return false;
        }

        // A sample that would record the pending HTile clear first is the render thread's (AcquireTextureCore).
        if (hasData && request.Role == ImageRole.Texture)
        {
            var sampled = SliceBits(request.View.BaseLayer, request.View.LayerCount);
            image.NoteSampledLayers(sampled);
            if (SampleClearsDepth(image, request.MetadataAddress, sampled)) return false;
        }

        view = image.GetOrCreateView(request.View);
        return true;
    }

    public bool TryPrepareColorTargetViewForSlice(ResourceSlotIdentifier imageIdentifier, in ImageRequest request, out ImageView view)
    {
        using var profileScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.ImageAcquire);
        view = default;
        if (request.Role != ImageRole.ColorTarget)
        {
            return false;
        }

        using var held = _lock.Read();
        var image = _slots.TryGet(imageIdentifier);
        if (image is null || !image.Registered || image.DepthOwner.IsValid || image.Binding.NeedsRebind || ColorTargetNeedsNewBacking(image, request))
        {
            return false;
        }

        if (request.Description.Metadata.Kind == MetadataKind.Dcc && request.Description.Metadata.Range.Size == 0)
        {
            if (!image.Description.Metadata.SameAs(request.Description.Metadata) ||
                !_surfaceMetadata.TryGetValue(request.Description.Metadata.Range.Address, out var metadata) ||
                metadata.Kind != SurfaceMetadataKind.Dcc ||
                metadata.Size < request.Description.DccSliceSize * request.Description.TransferLayers)
            {
                return false;
            }
        }

        view = image.GetOrCreateView(request.View);
        return true;
    }

    public bool TryPrepareDepthTargetViewForSlice(ResourceSlotIdentifier imageIdentifier, in ImageRequest request, DepthTargetUse use, out ImageView view)
    {
        using var profileScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.ImageAcquire);
        view = default;
        if (request.Role != ImageRole.DepthTarget)
        {
            return false;
        }

        using var held = _lock.Read();
        var image = _slots.TryGet(imageIdentifier);
        if (image is null || !image.Registered)
        {
            return SliceLookupFailed(SliceLookupFailure.DepthUnregistered, request.Role);
        }

        if (image.DepthOwner.IsValid)
        {
            return SliceLookupFailed(SliceLookupFailure.DepthOwner, request.Role);
        }

        if (image.Binding.NeedsRebind)
        {
            return SliceLookupFailed(SliceLookupFailure.DepthRebind, request.Role);
        }

        if (request.Description.HasMetadata && !SameMetadataPlacement(image.Description.Metadata, request.Description.Metadata))
        {
            ref readonly var cached = ref image.Description.Metadata;
            ref readonly var requested = ref request.Description.Metadata;
            return SliceLookupFailed(cached.Range.Address != requested.Range.Address ? SliceLookupFailure.DepthMetadataAddress :
                cached.Kind != requested.Kind ? SliceLookupFailure.DepthMetadataKind : SliceLookupFailure.DepthMetadataCompression, request.Role);
        }

        if (request.Description.HasMetadata &&
            (!_surfaceMetadata.TryGetValue(request.Description.Metadata.Range.Address, out var metadata) || metadata.Kind != SurfaceMetadataKind.HTile))
        {
            return SliceLookupFailed(SliceLookupFailure.DepthMetadataUnregistered, request.Role);
        }

        if (request.Description.HasStencil)
        {
            if (!image.Description.Stencil.Equals(request.Description.Stencil) || !ImageDescription.IsValidRange(request.Description.Stencil))
            {
                return SliceLookupFailed(SliceLookupFailure.DepthStencil, request.Role);
            }

            // A bind that neither tests nor writes stencil claims no plane record (AcquireDepthTargetCore).
            if (use.UsesStencil)
            {
                var association = ResourceSlotIdentifier.Invalid;
                foreach (var candidate in CollectImagesInRange(request.Description.Stencil.Address, request.Description.Stencil.Size))
                {
                    if (_slots[candidate].Description.Data.Address == request.Description.Stencil.Address)
                    {
                        association = candidate;
                    }
                }

                if (!association.IsValid)
                {
                    return SliceLookupFailed(SliceLookupFailure.DepthStencilAssociation, request.Role);
                }
            }
        }

        view = image.GetOrCreateView(request.View);
        return true;
    }

    private static bool SameMetadataPlacement(in MetadataDescription cached, in MetadataDescription requested) =>
        cached.Range.Address == requested.Range.Address && cached.Kind == requested.Kind && cached.Compression == requested.Compression;

    // Whether the GPU ever wrote an image on the pages of the range.
    internal bool MayHaveGpuImageBytes(ulong address, ulong size) => _pageOwners.MayHaveGpuWrites(address, size);

    // The bytes a write of the range brings into play: its own, and all of an image over them that the GPU wrote, which goes to the buffer first.
    internal GuestSpan ReachOfWrite(GuestSpan range)
    {
        if (!IsValidRange(range.Address, range.Size) || !_pageOwners.MayHaveGpuWrites(range.Address, range.Size)) return range;
        var (begin, end) = (range.Address, range.End);
        using var held = _lock.Read();
        foreach (var identifier in CollectImagesInRange(range.Address, range.Size, includeParked: true))
        {
            var image = _slots[identifier];
            if (!image.IsGpuModified) continue;
            begin = Math.Min(begin, image.Description.Data.Address);
            end = Math.Max(end, image.Description.Data.End);
        }

        return new GuestSpan(begin, end - begin);
    }

    // Whether PublishPartlyWrittenImages would publish an image for this binding, without publishing it.
    public bool WouldPublishImagesUnderWrite(ulong address, ulong size, bool wholeImages, bool exactImages = false, string caller = "", bool includeParked = false)
    {
        if (OverlapsRegisteredHtile(address, size))
        {
            return true;
        }

        if (!IsValidRange(address, size) || !_pageOwners.MayHaveGpuWrites(address, size))
        {
            return false;
        }

        using var held = _lock.Read();
        if (!ImagePageOwnerTable.TryGetPageRange(address, size, out var first, out var lastExclusive))
        {
            return false;
        }

        List<ResourceSlotIdentifier>? predicted = null;
        for (var page = first; page < lastExclusive; page++)
        {
            var owners = _pageOwners.Find(page);
            if (owners == null)
            {
                continue;
            }

            for (var ownerIndex = 0; ownerIndex < owners.Count; ownerIndex++)
            {
                var imageIdentifier = owners[ownerIndex];
                var image = _slots.TryGet(imageIdentifier);
                if (image == null || (image.Parked && !includeParked))
                {
                    continue;
                }

                var range = image.Description.Data;
                if (image.IsGpuModified && !image.DepthOwner.IsValid && image.Overlaps(address, size) &&
                    (wholeImages || (exactImages && address == range.Address && size == range.Size) ||
                        address > range.Address || address + size < range.Address + range.Size) &&
                    image.SafeToDownload && !image.RawWriteAfterGpuWrite &&
                    (!exactImages || !HasNewerHandedOverImage(imageIdentifier, image)))
                {
                    if (!SharpEmu.HLE.BranchPathCounters.Enabled)
                    {
                        return true;
                    }

                    // Diagnostics keep scanning so every image that made the predicate true is named.
                    predicted ??= [];
                    if (!predicted.Contains(imageIdentifier))
                    {
                        predicted.Add(imageIdentifier);
                    }
                }
            }
        }

        if (predicted is null)
        {
            return false;
        }

        TracePredicted(caller, address, size, predicted.ToArray(), predicted.Select(id => _slots.TryGet(id)).ToArray());
        return true;
    }

    public bool WouldClearImageFromBuffer(ulong address, ulong size, uint packedClear)
    {
        if (!IsValidRange(address, size))
        {
            return false;
        }

        using var held = _lock.Read();
        var selected = ResourceSlotIdentifier.Invalid;
        ImageAspectFlags aspect = 0;
        foreach (var imageIdentifier in CollectImagesInRange(address, size, includeParked: true))
        {
            var owner = _slots.TryGet(imageIdentifier);
            if (owner == null)
            {
                continue;
            }

            ImageAspectFlags candidate = 0;
            var candidateId = imageIdentifier;
            if (owner.DepthOwner.IsValid && owner.Description.Data.Address == address && owner.Description.Data.Size == size)
            {
                candidate = ImageAspectFlags.StencilBit;
                candidateId = owner.DepthOwner;
                owner = _slots.TryGet(candidateId);
                if (owner == null || !owner.Backing.Exists || !owner.Description.HasStencil)
                {
                    continue;
                }
            }
            else if (!owner.DepthOwner.IsValid && owner.Description.Data.Address == address && owner.Description.Data.Size == size)
            {
                candidate = owner.Description.IsDepth ? ImageAspectFlags.DepthBit : ImageAspectFlags.ColorBit;
            }

            if (candidate == 0)
            {
                continue;
            }

            if (selected.IsValid && selected != candidateId)
            {
                return false;
            }

            selected = candidateId;
            aspect = candidate;
        }

        if (!selected.IsValid)
        {
            return false;
        }

        var image = _slots[selected];
        return aspect switch
        {
            ImageAspectFlags.ColorBit => TryDecodeWholeFill(image.Description, packedClear, out _),
            ImageAspectFlags.DepthBit => PackedClearValue.TryDecodeDepth(image.Description.PixelFormat, packedClear, out _),
            _ => PackedClearValue.TryDecodeStencil(packedClear, out _),
        };
    }

    // depthClears are the depth views whose pending HTILE clear the segment's join applies itself: a depth use of one of them
    // passes when only clear-state events reached its metadata, even with a covered slice still waiting on a clear.
    public bool ValidateSliceImages(List<ImageSliceUse> uses, ulong lookupGeneration, long metadataGeneration,
        IReadOnlyList<(ResourceSlotIdentifier Image, ImageViewDescription View)>? depthClears = null) =>
        ValidateSliceImages(uses, lookupGeneration, metadataGeneration, depthClears, out var changed) && !changed;

    internal bool ValidateSliceImages(List<ImageSliceUse> uses, ulong lookupGeneration, long metadataGeneration,
        IReadOnlyList<(ResourceSlotIdentifier Image, ImageViewDescription View)>? depthClears, out bool changedNative,
        SliceImageValidationProof proof = default)
    {
        using var held = _lock.Read();
        changedNative = false;
        if (lookupGeneration == _lookupGeneration && metadataGeneration == _metadataGeneration && proof.Holds(this, uses.Count))
            return true;

        InertDccKeys lastInert = default;
        _returning?.Clear();
        foreach (ref readonly var use in CollectionsMarshal.AsSpan(uses))
        {
            var image = _slots.TryGet(use.Image);
            if (!ReferenceEquals(image, use.Expected) || image is null)
            {
                return SliceLookupFailed(SliceLookupFailure.GoneAtJoin, use.Request.Role);
            }

            if (ImageDescription.IsEmptyRange(image.Description.Data))
            {
                continue;
            }

            if (!image.Registered || image.Binding.NeedsRebind || image.DepthOwner.IsValid ||
                ((image.Parked || LosesTurn(image)) && !CanTakeTurn(in use.Request, use.Image, image)))
            {
                return SliceLookupFailed(SliceLookupFailure.UnregisteredAtJoin, use.Request.Role);
            }

            if (image.Parked) (_returning ??= []).Add(image.Description.Data);

            var range = UnionRange(use.Request.Description.Data, image.Description.Data);
            if (!LookupUnchangedSince(lookupGeneration, range.Address, range.End))
            {
                return SliceLookupFailed(SliceLookupFailure.ChangedAtJoin, use.Request.Role);
            }

            // Clear keys a host fill wrote change DCC and native CMask metadata, whose clears are read from them; an HTile use
            // is changed by its own events alone, as on main.
            if (metadataGeneration == _metadataGeneration) continue;
            ref readonly var request = ref use.Request;
            var requestChanged = request.Description.HasMetadata && !MetadataUnchangedSince(metadataGeneration,
                request.Description.Metadata.Range.Address, MetadataKeyRangeSize(request.Description), ReadsKeyBytes(request.Description.Metadata.Kind));
            var imageChanged = image.Description.HasMetadata && ReadsImageMetadata(request, image) && !MetadataUnchangedSince(metadataGeneration,
                image.Description.Metadata.Range.Address, MetadataKeyRangeSize(image.Description), ReadsKeyBytes(image.Description.Metadata.Kind));
            if (!requestChanged && !imageChanged) continue;
            // Such a use goes by its keys alone. When a lookup has nothing to do now, any clear since was made in front of the segment.
            if (HasExplicitKeys(request.Description) && ExplicitLookupIsNoop(image, request)) continue;

            var clearApplied = request.Role == ImageRole.DepthTarget && HasDepthClear(depthClears, use.Image, request.View);
            if ((requestChanged && !ConsumedClearsOnly(request.Description, request, metadataGeneration, clearApplied, ref lastInert)) ||
                (imageChanged && !ConsumedClearsOnly(image.Description, request, metadataGeneration, clearApplied, ref lastInert)))
            {
                if (!request.Description.Metadata.NativeColorClear || (imageChanged && !image.Description.Metadata.NativeColorClear))
                    return SliceLookupFailed(SliceLookupFailure.MetadataChangedAtJoin, use.Request.Role);
                changedNative = true;
            }
        }

        return true;
    }

    private List<GuestSpan>? _returning;

    private bool LosesTurn(CachedImage image)
    {
        if (_returning is not { Count: > 0 } || UsedThisFrameForOverlap(image)) return false;
        foreach (var range in _returning)
            if (range.Address >= image.Description.Data.Address && image.Overlaps(range.Address, range.Size)) return true;
        return false;
    }

    private static readonly bool UnreadCmaskKeepsJoins = Environment.GetEnvironmentVariable("SHARPEMU_JOIN_UNREAD_CMASK") != "0";

    // Only a color target that names a CMask reads it (ApplyNativeColorClear).
    internal static bool ReadsImageMetadata(in ImageRequest request, CachedImage image) =>
        !UnreadCmaskKeepsJoins || image.Description.Metadata.Kind != MetadataKind.Cmask || request.Description.Metadata.Kind == MetadataKind.Cmask;

    private static bool HasDepthClear(IReadOnlyList<(ResourceSlotIdentifier Image, ImageViewDescription View)>? clears, ResourceSlotIdentifier image,
        in ImageViewDescription view)
    {
        if (clears is null)
        {
            return false;
        }

        for (var index = 0; index < clears.Count; index++)
        {
            if (clears[index].Image == image && clears[index].View == view)
            {
                return true;
            }
        }

        return false;
    }

    // Stop at the first use that can refresh texels, including a mip tail at the start of another layer.
    internal int TouchSliceTextures(ReadOnlySpan<ImageSliceUse> uses)
    {
        if (uses.IsEmpty || uses[0].Request.Role != ImageRole.Texture || ImageClearTrace.Enabled) return 0;
        using var held = _lock.Hold();
        var tick = _scheduler.CurrentTick;
        var count = 0;
        foreach (ref readonly var use in uses)
        {
            if (use.Request.Role != ImageRole.Texture || _slots.TryGet(use.Image) is not { Parked: false } image) break;
            ref readonly var info = ref image.Description;
            var watched = image.WatchedRange;
            if (!ImageDescription.IsEmptyRange(info.Data) &&
                (!image.Registered || info.IsDepth || image.IsCpuDirty || image.IsBufferModified ||
                 image.UnwatchedLayers is { Any: true } || image.WatchBegin != watched.Address || image.WatchEnd != watched.End ||
                 SharesStartWithAnotherImage(image) || (info.Resources.Levels > 1 && info.Resources.Layers > 1))) break;

            image.LastAccessTick = tick;
            TouchImage(image);
            count++;
        }
        return count;
    }

    // Applies in stream order what a slice's recording thread only read: recency, refreshes from
    // guest memory, GPU ownership, metadata registration and readback scheduling.
    public void ApplySliceUse(ResourceSlotIdentifier imageIdentifier, in ImageRequest request, DepthTargetUse? depth = null, float? depthClear = null)
    {
        using var profileScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.ImageAcquire);
        if (_slots.TryGet(imageIdentifier) is { Parked: true }) TakeTurn(in request, imageIdentifier);
        PublishHtilesPartlyUnder(in request);
        _preparedStencilBuffers = request.Role == ImageRole.DepthTarget ? PrepareStencilBuffers(imageIdentifier, in request) : null;
        if (request.Role == ImageRole.Texture)
        {
            using (var held = _lock.Hold())
            {
                // An image alone at its address has nothing to take from another one, so the use applies under this lock.
                if (_slots.TryGet(imageIdentifier) is { } image && !SharesStartWithAnotherImage(image))
                {
                    ApplySliceUseLocked(imageIdentifier, in request, depth, alone: true);
                    return;
                }
            }

            HandOverNewerImagesToTexture(imageIdentifier);
        }

        try
        {
            using var held = _lock.Hold();
            ApplySliceUseLocked(imageIdentifier, in request, depth, depthClear);
        }
        finally
        {
            _preparedStencilBuffers = null;
        }
    }

    private void ApplySliceUseLocked(ResourceSlotIdentifier imageIdentifier, in ImageRequest request, DepthTargetUse? depth, float? depthClear = null, bool alone = false)
    {
        var image = _slots.TryGet(imageIdentifier);
        if (image is null)
        {
            throw SubmissionScheduler.Fatal($"A slice used an image that no longer exists: image={imageIdentifier.Index}.");
        }

        image.LastAccessTick = _scheduler.CurrentTick;
        TouchImage(image);
        switch (request.Role)
        {
            case ImageRole.Texture:
            case ImageRole.StorageImage:
                AcquireTextureCore(imageIdentifier, image, in request, alone);
                break;
            case ImageRole.ColorTarget:
                AcquireColorTargetCore(imageIdentifier, image, in request);
                break;
            case ImageRole.DepthTarget:
                AcquireDepthTargetCore(imageIdentifier, image, in request, depth ?? DepthTargetUse.Full, writes: true, depthClear);
                break;
            default:
                throw SubmissionScheduler.Fatal($"The slice image role is invalid: role={request.Role}.");
        }
    }
}
