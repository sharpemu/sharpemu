// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Gpu.Scheduling;
using Silk.NET.Vulkan;

using SharpEmu.Libs.VideoOut;

namespace SharpEmu.Libs.Gpu.Images;

// The host image store: images registered by guest range, page-watched, uploaded on use,
// downloaded back when scheduled, with metadata tracking and overlap resolution.
public sealed unsafe partial class GuestImageCache : IGuestImageCache, IGuestImageStore, IDisposable
{
    private const ulong TicksBeforeRemoval = 32;
    private const ulong ParkedFramesBeforeRemoval = 8;
    private const ulong ParkedFramesNearBudget = 3;
    private const int ParkedImageLimit = 512;
    private const int ParkedOverlapLimit = 64;
    private const ulong ParkedBytesLimit = 2048 * MiB;
    // Near the memory budget. A frame of a world load takes seconds, and the images parked in it held a gigabyte.
    private const long ParkedMillisecondsNearBudget = 1000;
    private readonly List<ParkedImage> _parked = new();
    private ulong _parkedBytes;
    private int _uncheckedParks;
    private const ulong MiB = 1024 * 1024;

    private readonly GpuDeviceInfo _device;
    private readonly SubmissionScheduler _scheduler;
    private readonly SpinReadWriteLock _lock = new();
    private readonly PageGuard _pages;
    private readonly ColorToMultisampleDepthBlit _blit;
    private readonly DepthPlaneCopies _depthPlanes;
    private readonly GpuTiler _tiler;
    private PackedColorConverter? _packedColors;
    internal PackedColorConverter PackedColors => _packedColors ??= new(_device, _scheduler);
    private MixedSampleColorResolver? _mixedSamples;
    internal MixedSampleColorResolver MixedSamples => _mixedSamples ??= new(_device, _scheduler, _backing);
    private readonly GuestBufferCache _bufferCache;
    private readonly IGuestBackedSpace _backing;
    private readonly SlotTable<CachedImage> _slots = new();
    private readonly ImageBackingPool? _backingPool;
    private readonly ImageMemoryChunks _chunks;
    // The holes that live textures leave in the shared allocations cost up to 200 MiB. A card of 8 GB has no room for them.
    internal bool SharesTextureMemory;
    private readonly ImagePageOwnerTable _pageOwners = new();
    private readonly Dictionary<(Format Format, GuestImageType Type, uint Layers, uint Samples, bool Storage), ResourceSlotIdentifier> _nullImages = new();
    private RecencyQueue<ResourceSlotIdentifier> _recencyQueue = new();
    private readonly HashSet<ResourceSlotIdentifier> _scheduledReadbacks = new();
    private readonly ReadbackLandings _readbackLandings = new();
    private readonly SortedList<ulong, SurfaceMetadata> _surfaceMetadata = new();
    private ulong _totalUsedMemory;
    private ulong _collectionStartBytes = 1536 * MiB;
    private ulong _memoryPressureBytes = 1536 * MiB;
    private ulong _criticalMemoryBytes = 3072 * MiB;
    private ulong _collectionTick;
    private uint _queryEpoch;
    private bool _readbackLinearImages;
    private bool _disposed;
    private readonly Action _reportAllocationFailure;
    private ulong _createdImageCount;

    public GuestImageCache(GpuDeviceInfo device, SubmissionScheduler scheduler, PageGuard pages, GuestBufferCache bufferCache, IGuestBackedSpace backing, bool readbackLinearImages)
    {
        _device = device;
        _reportAllocationFailure = () => ReportImageMemory("allocation-failure", true);
        _scheduler = scheduler;
        _pages = pages;
        pages.RegisterWatchDescriber(DescribeImageWatches);
        _bufferCache = bufferCache;
        _backing = backing;
        _readbackLinearImages = readbackLinearImages;
        _blit = new ColorToMultisampleDepthBlit(device, scheduler);
        _depthPlanes = new DepthPlaneCopies(device, scheduler, _blit);
        _tiler = new GpuTiler(device, scheduler, size => bufferCache.GetTransferRing(GpuBufferUsage.Stream, size));
        _backingPool = ImageBackingPool.Enabled ? new ImageBackingPool(device) : null;
        _chunks = new ImageMemoryChunks(device);
        for (uint heap = 0; heap < device.MemoryHeapCount; heap++)
        {
            SharesTextureMemory |= device.IsDeviceLocalHeap(heap) && SharesTextureMemoryAt(device.GetMemoryHeapSize(heap));
        }

        device.ReleaseIdleMemory = ReleaseIdleMemoryOnAllocationFailure;
    }

    // Diagnostic for a page whose watch count overflowed. It runs on the failing thread, which may hold the cache lock,
    // so it reads the slots without locking and prints whatever it can.
    internal string DescribeImageWatches(ulong address)
    {
        const int MaxLines = 200;
        var text = new System.Text.StringBuilder();
        try
        {
            var page = address & ~(TrackerLayout.PageBytes - 1);
            var pageEnd = page + TrackerLayout.PageBytes;
            var total = 0;
            var groups = new Dictionary<(ulong Address, ulong Size, Format Format), int>();
            var lines = new List<string>();
            _slots.ForEach((identifier, image) =>
            {
                if (!image.IsWatched || image.WatchBegin >= pageEnd || image.WatchEnd <= page ||
                    (image.UnwatchedLayers is { Any: true } unwatched && unwatched.Contains(image.LayersIn(page, 1).First)))
                {
                    return;
                }

                total++;
                var description = image.Description;
                groups[(description.Data.Address, description.Data.Size, description.PixelFormat)] =
                    groups.GetValueOrDefault((description.Data.Address, description.Data.Size, description.PixelFormat)) + 1;
                if (lines.Count >= MaxLines)
                {
                    return;
                }

                var held = description.HeldGuestRange;
                var uses = image.Uses;
                lines.Add($"  slot={identifier.Index}/{identifier.Generation} data=0x{description.Data.Address:X}+0x{description.Data.Size:X} " +
                    $"held=0x{held.Address:X}+0x{held.Size:X} watch=0x{image.WatchBegin:X}..0x{image.WatchEnd:X} first_level={description.FirstLevel} " +
                    $"levels={description.Resources.Levels} layers={description.Resources.Layers} extent={description.Extent.Width}x{description.Extent.Height}x{description.Extent.Depth} " +
                    $"type={description.Type} format={description.PixelFormat} tile={description.TileMode} samples={description.Samples} " +
                    $"uses=[texture={uses.Texture} storage={uses.Storage} render_target={uses.RenderTarget} depth={uses.DepthTarget}] " +
                    $"gpu_modified={image.IsGpuModified} last_access_tick={image.LastAccessTick}");
            });
            text.AppendLine($"GuestImageCache: {total} registered image(s) watch the page at 0x{page:X16} ({lines.Count} listed)");
            foreach (var line in lines)
            {
                text.AppendLine(line);
            }

            foreach (var ((groupAddress, groupSize, format), count) in groups.OrderByDescending(group => group.Value))
            {
                text.AppendLine($"  group data=0x{groupAddress:X}+0x{groupSize:X} format={format} count={count}");
            }
        }
        catch (Exception exception)
        {
            text.AppendLine($"GuestImageCache describer failed: {exception.GetType().Name}: {exception.Message}");
        }

        return text.ToString().TrimEnd();
    }

    public ulong TotalUsedMemory => _totalUsedMemory + _chunks.UnusedBytes;

    public int ImageCount => _slots.Count;

    // Finishes GPU work, removes every image from the index and its watches, then frees the images.
    public void Shutdown()
    {
        if (_scheduler.Active)
        {
            _scheduler.Finish();
        }

        var registered = new List<ResourceSlotIdentifier>();
        _slots.ForEach((imageIdentifier, image) =>
        {
            if (image.Registered)
            {
                registered.Add(imageIdentifier);
            }
        });
        foreach (var imageIdentifier in registered)
        {
            RemoveFromIndex(imageIdentifier);
        }

        if (_scheduler.Active)
        {
            _scheduler.Finish();
        }

        OpenAllReads();

        Dispose();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_device.ReleaseIdleMemory == ReleaseIdleMemoryOnAllocationFailure)
            _device.ReleaseIdleMemory = null;
        if (ImageClearTrace.Enabled) _volumeTraceStates.WriteTo(Console.Error, "VolumeImageHistory");
        PrintRangeResourceHistory();
        _slots.ForEach((_, image) => image.Dispose());
        DisposeStagedMove();
        _chunks.Dispose();
        _backingPool?.Dispose();
        _packedColors?.Dispose();
        _mixedSamples?.Dispose();
        _tiler.Dispose();
        _depthPlanes.Dispose();
        _blit.Dispose();
    }

    private static bool IsValidRange(ulong address, ulong size) => ImageDescription.IsValidRange(new GuestSpan(address, size));

    private static ImageRequest RefreshRequest(CachedImage image) => ImageRequest.Refresh(image.Description, UploadRole(image));

    // The image for the request; creates, grows or replaces cached images as the overlap rules decide.
    public ResourceSlotIdentifier FindImage(ref ImageRequest request, bool exactFormat = false)
    {
        if (SubmissionScheduler.ReadOnlyThread)
        {
            throw SubmissionScheduler.ReadOnlyViolation("image lookup");
        }

        _bufferCache.CompleteGuestPublications?.Invoke(request.Description.Data.Address, request.Description.Data.Size,
            request.Role != ImageRole.Texture ? Buffers.GuestBufferCache.PublicationAccess.Write : Buffers.GuestBufferCache.PublicationAccess.Read);
        using var profileScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.ImageLookup);
        var command = _scheduler.Current;
        if (command.IsInvalid)
        {
            throw SubmissionScheduler.Fatal("An image lookup needs a command buffer that is recording.");
        }

        ValidateRequest(request);
        if (ImageDescription.IsEmptyRange(request.Description.Data))
        {
            using var nullHeld = _lock.Hold();
            return GetNullImage(request);
        }

        PublishHtilesPartlyUnder(in request);
        var metadataBaseLayer = request.View.BaseLayer;
        var result = LookUpImage(ref request, exactFormat);
        if (request.Role == ImageRole.ColorTarget)
        {
            ReturnStencilPlaneToColor(result);
        }

        if (_insertedOverGpuImages == result)
        {
            _insertedOverGpuImages = ResourceSlotIdentifier.Invalid;
            HandOverImagesToNewImage(result);
        }

        CompleteLookup(result, in request, metadataBaseLayer);
        return result;
    }

    public void CompleteLookup(ResourceSlotIdentifier result, in ImageRequest request, uint metadataBaseLayer)
    {
        if (SubmissionScheduler.ReadOnlyThread)
        {
            throw SubmissionScheduler.ReadOnlyViolation("lookup completion");
        }

        if (request.Role is ImageRole.Texture or ImageRole.StorageImage)
        {
            ulong metadataAddress;
            ulong sliceSize;
            using (var held = _lock.Hold())
            {
                var image = _slots[result];
                if (request.Description.Metadata.Kind == MetadataKind.Dcc && request.Description.Metadata.Range.Size == 0 &&
                    image.Description.Metadata.Kind == MetadataKind.None)
                {
                    image.Description.Metadata = request.Description.Metadata;
                }

                ref readonly var description = ref image.Description;
                metadataAddress = description.Metadata.Range.Address;
                sliceSize = description.DccSliceSize;
            }

            if (sliceSize != 0)
            {
                SynchronizeGuestDccMetadata(metadataAddress, sliceSize, request.View.BaseLayer, request.View.LayerCount);
            }
        }

        MaterializeDccClear(result, request, metadataBaseLayer);
        if (request.Role == ImageRole.DisplaySurface && request.Description.Metadata.Compression != DisplayCompression.Uncompressed)
        {
            using var held = _lock.Hold();
            var image = _slots[result];
            var guestDirty = image.IsBufferModified || image.IsCpuDirty;
            var nativeCurrent = (image.Uses.RenderTarget || image.IsGpuModified) && !guestDirty;
            if (!nativeCurrent)
            {
                throw SubmissionScheduler.Fatal(
                    $"A compressed display surface can only be read from clean native GPU contents: address=0x{image.Description.Data.Address:X16} bufferModified={image.IsBufferModified} cpuDirty={image.IsCpuDirty} gpuModified={image.IsGpuModified}.");
            }
        }
    }

    private ResourceSlotIdentifier _insertedOverGpuImages = ResourceSlotIdentifier.Invalid;

    // A new image over memory that GPU-written images of another shape hold starts from their contents:
    // they move into the buffer first, and the new image is filled from it.
    private void HandOverImagesToNewImage(ResourceSlotIdentifier imageIdentifier)
    {
        GuestSpan range;
        using (var held = _lock.Hold())
        {
            range = _slots[imageIdentifier].Description.Data;
        }

        if (!PublishPartlyWrittenImages(range.Address, range.Size, wholeImages: true))
        {
            return;
        }

        using (var held = _lock.Hold())
        {
            _slots.TryGet(imageIdentifier)?.MarkBufferModified();
        }
    }

    // The same hand-over for a texture that already exists: an image of another shape can draw into its memory
    // after the texture was uploaded or written by the GPU. The newer writer owns the overlapping bytes.
    // Another size of the same surface that drew since gives its shared rectangle, as it does to a new size.
    private void HandOverNewerImagesToTexture(ResourceSlotIdentifier imageIdentifier)
    {
        GuestSpan range;
        using (var held = _lock.Hold())
        {
            if (_slots.TryGet(imageIdentifier) is not { Registered: true } image || !SharesStartWithAnotherImage(image) ||
                !HasNewerGpuWriterAtStart(imageIdentifier, image))
            {
                return;
            }

            SyncResizedSibling(imageIdentifier);

            var newest = FindNewerImageOfAnotherLayout(imageIdentifier, image);
            if (!newest.IsValid)
            {
                return;
            }

            var source = _slots[newest];
            if (CanCopyGuestLayoutAlias(image, source))
            {
                CopyWholeImage(imageIdentifier, newest);
                return;
            }

            range = image.Description.Data;
        }

        if (!PublishPartlyWrittenImages(range.Address, range.Size, wholeImages: true))
        {
            return;
        }

        using (var held = _lock.Hold())
        {
            _slots.TryGet(imageIdentifier)?.MarkBufferModified();
        }
    }

    // Whether a texture use must first take what another image drew into its memory (HandOverNewerImagesToTexture).
    private bool HasNewerImageContents(ResourceSlotIdentifier imageIdentifier, CachedImage image) =>
        image.Registered && SharesStartWithAnotherImage(image) && HasNewerGpuWriterAtStart(imageIdentifier, image) &&
        (FindNewerResizedSibling(imageIdentifier).IsValid || FindNewerImageOfAnotherLayout(imageIdentifier, image).IsValid);

    private bool SharesStartWithAnotherImage(CachedImage image) =>
        _registeredStarts.TryGetValue(image.Description.Data.Address, out var registered) && registered > (image.Registered ? 1 : 0);

    private bool HasNewerGpuWriterAtStart(ResourceSlotIdentifier imageIdentifier, CachedImage image)
    {
        foreach (var otherIdentifier in FindImagesInRange(image.Description.Data.Address, 1, pageOverlap: false))
        {
            if (otherIdentifier != imageIdentifier &&
                _slots.TryGet(otherIdentifier) is { Registered: true, IsGpuModified: true } other &&
                !other.DepthOwner.IsValid && other.GpuWriteSequence > image.GpuWriteSequence)
            {
                return true;
            }
        }

        return false;
    }

    // Another extent, pitch, texel size or tiling lays the same bytes out differently. Ghost of Yotei's upscaler samples
    // an R16F 1080p Standard256B texture over the memory of an R8 1080p render target, the same extent and pitch.
    private static bool HasAnotherLayout(in ImageDescription image, in ImageDescription other) =>
        other.Extent.Width != image.Extent.Width || other.Extent.Height != image.Extent.Height || other.Pitch != image.Pitch ||
        other.BytesPerBlock != image.BytesPerBlock || !other.SameTiling(image) || LieApart(image.Resources, other.Resources);

    // One has more levels and the other more layers, so the levels lie elsewhere.
    private static bool LieApart(SubresourceCount left, SubresourceCount right) => !left.Covers(right) && !right.Covers(left);

    // Find the newest GPU write at the texture's start address that uses another layout. Same-layout aliases and resize
    // siblings keep their own copies (SynchronizeAliases, SyncResizedSibling). The caller holds the lock.
    private ResourceSlotIdentifier FindNewerImageOfAnotherLayout(ResourceSlotIdentifier imageIdentifier, CachedImage image)
    {
        ref readonly var info = ref image.Description;
        if (!image.Registered || image.DepthOwner.IsValid || info.IsDepth || ImageDescription.IsEmptyRange(info.Data))
        {
            return ResourceSlotIdentifier.Invalid;
        }

        var newest = ResourceSlotIdentifier.Invalid;
        var newestWrite = image.GpuWriteSequence;
        foreach (var otherIdentifier in FindImagesInRange(info.Data.Address, 1, pageOverlap: false))
        {
            if (otherIdentifier != imageIdentifier &&
                _slots.TryGet(otherIdentifier) is { Registered: true, IsGpuModified: true, SafeToDownload: true, RawWriteAfterGpuWrite: false } other &&
                !other.DepthOwner.IsValid && !other.Description.IsDepth && other.Description.Data.Address == info.Data.Address &&
                other.GpuWriteSequence > newestWrite &&
                HasAnotherLayout(info, other.Description) &&
                !IsSameLayoutAlias(info, other.Description) && !IsResizeSibling(info, other.Description) &&
                !HasNewerHandedOverImage(otherIdentifier, other))
            {
                newest = otherIdentifier;
                newestWrite = other.GpuWriteSequence;
            }
        }

        return newest;
    }

    // These views describe one guest surface. Copy texels between the host images, whose transfer layouts can differ.
    private static bool CanCopyGuestLayoutAlias(CachedImage image, CachedImage source)
    {
        ref readonly var destination = ref image.Description;
        ref readonly var origin = ref source.Description;
        return destination.GuestLayoutKey != 0 && destination.GuestLayoutKey == origin.GuestLayoutKey &&
            !image.IsCpuDirty && !image.IsBufferModified && destination.Bgra16 == origin.Bgra16 &&
            destination.Type == GuestImageType.Color2D && origin.Type == GuestImageType.Color2D &&
            destination.Resources == SubresourceCount.Single && origin.Resources == SubresourceCount.Single &&
            destination.FirstLevel == 0 && origin.FirstLevel == 0 && destination.Samples == 1 && origin.Samples == 1 &&
            destination.BytesPerBlock == origin.BytesPerBlock && SameExtent(destination.Extent, origin.Extent) &&
            image.Backing.Format == source.Backing.Format;
    }

    private ResourceSlotIdentifier LookUpImage(ref ImageRequest request, bool exactFormat)
    {
        using var held = _lock.Hold();
        if (ReadsStencilPlane(request))
        {
            var record = ResourceSlotIdentifier.Invalid;
            foreach (var candidate in FindImagesInRange(request.Description.Data.Address, 1, pageOverlap: false))
            {
                TakeNewerStencilPlaneRecord(candidate, request, ref record);
            }

            if (record.IsValid && _slots[record].DepthOwner.IsValid)
            {
                TouchImage(_slots[record]);
                return record;
            }
        }

        if (TryReuseLookup(ref request, exactFormat, out var reused))
        {
            if (ImageClearTrace.Enabled) ImageTraceRange.NoteImageLookup(request.Description.Data.Address, request.Description.Data.Size);
            PrintResourceHistory(request);
            TraceVolumeState("lookup", _slots[reused], request);
            return reused;
        }

        var original = request;
        var generation = _lookupGeneration;
        var result = ResourceSlotIdentifier.Invalid;
        if (ImageClearTrace.Enabled) ImageTraceRange.NoteImageLookup(request.Description.Data.Address, request.Description.Data.Size);
        PrintResourceHistory(request);
        var candidates = FindImagesInRange(request.Description.Data.Address, request.Description.Data.Size, pageOverlap: false);
        if (ReleaseStaleDimensionTwins(candidates))
        {
            candidates = FindImagesInRange(request.Description.Data.Address, request.Description.Data.Size, pageOverlap: false);
        }

        if (ImageClearTrace.Enabled && request.TraceTextureMetadataAddress != 0)
        {
            ImageClearTrace.Write($"texture-owner-search image=0x{request.Description.Data.Address:X16} candidates={candidates.Count}");
            foreach (var candidate in candidates)
            {
                var cached = _slots[candidate];
                ImageClearTrace.Write($"texture-owner-candidate request=0x{request.Description.Data.Address:X16} " +
                    $"cached=0x{cached.Description.Data.Address:X16} size=0x{cached.Description.Data.Size:X} " +
                    $"format={cached.Description.PixelFormat} host=0x{cached.Backing.Handle.Handle:X} " +
                    $"cpuDirty={cached.IsCpuDirty} bufferDirty={cached.IsBufferModified} gpuDirty={cached.IsGpuModified} target={cached.Uses.RenderTarget}");
            }
        }
        if (request.Description.FirstLevel != 0 && HoldsWholeChain(request, candidates))
        {
            request = ImageRequestBuilders.WithWholeMipChain(request);
        }

        // Of a single-row image's dimension twins, the one of the requested type serves the request, whatever its role: a
        // storage lookup that took the other twin grew another image of its type each time and left the first one behind.
        foreach (var imageIdentifier in candidates)
        {
            var cached = _slots[imageIdentifier];
            if (HasSameBacking(cached.Description, request.Description, exactFormat) &&
                !HoldsAnotherTexture(request.Description, request.Role, cached) &&
                (!result.IsValid || cached.SupportsViewType(request.View) || !_slots[result].SupportsViewType(request.View)))
            {
                result = imageIdentifier;
            }
        }

        // A read of a target pair's memory resolves against the newest writer alone (the depth image serves an R32 view, and a
        // colour view of depth bytes takes the depth-to-colour copy), and the lookup is not remembered.
        var overlapCandidates = candidates;
        if (result.IsValid && NewerKeptAlias(request.Role, _slots[result]) is { } newer)
        {
            foreach (var candidate in candidates)
            {
                if (ReferenceEquals(_slots[candidate], newer))
                {
                    result = ResourceSlotIdentifier.Invalid;
                    overlapCandidates = default;
                    overlapCandidates.Add(candidate);
                    break;
                }
            }
        }
        else if (!result.IsValid && candidates.Count > 1 && request.Role is not (ImageRole.ColorTarget or ImageRole.DepthTarget))
        {
            overlapCandidates = LeaveOutOverwrittenKind(request.Description, candidates);
        }

        _keptApartTarget = null;
        var sameBacking = result.IsValid;
        var viewMip = -1;
        var viewLayer = -1;
        var exactMatch = result.IsValid;
        if (!result.IsValid)
        {
            foreach (var candidate in overlapCandidates)
            {
                viewMip = -1;
                viewLayer = -1;
                var mergedDescription = result.IsValid ? _slots[result].Description : request.Description;
                var overlap = ResolveOverlap(mergedDescription, request.Role, candidate, result, exactFormat);
                if (overlap.Image.IsValid)
                {
                    result = overlap.Image;
                    viewMip = overlap.Mip;
                    viewLayer = overlap.Layer;
                    // A view of one level or layer of an image is found; another overlapping image would be compared with
                    // the whole image and lose the level and layer.
                    if (viewMip >= 0 || viewLayer >= 0)
                    {
                        break;
                    }
                }
            }
        }

        if (result.IsValid)
        {
            var resolved = _slots[result];
            if (exactFormat && resolved.Description.PixelFormat != request.Description.PixelFormat)
            {
                result = ResourceSlotIdentifier.Invalid;
            }
            else if (LacksSubresources(resolved.Description, request.Description) ||
                     resolved.Description.FirstLevel > request.Description.FirstLevel ||
                     resolved.Description.FirstLevel + resolved.Description.Resources.Levels <
                     request.Description.FirstLevel + request.Description.Resources.Levels)
            {
                ReleaseImage(result);
                result = ResourceSlotIdentifier.Invalid;
            }
            else if (IsUnmappedSupersetOfStreamedChain(request, resolved))
            {
                // The image holds finer levels of the chain than the request needs, and the game streamed them out: a refresh
                // of it would read unmapped memory. The request's own image holds only the levels still mapped.
                resolved.Binding.NeedsRebind |= resolved.Binding.IsBound || resolved.Binding.IsTarget;
                ReleaseImage(result);
                result = ResourceSlotIdentifier.Invalid;
            }
            else if (!resolved.SupportsViewType(request.View) &&
                     resolved.Description.Extent.Height == 1 && resolved.Description.Extent.Depth == 1 &&
                     ((resolved.Backing.ImageType == ImageType.Type1D &&
                       request.View.Type is ImageViewType.Type2D or ImageViewType.Type2DArray or ImageViewType.TypeCubeArray) ||
                      (resolved.Backing.ImageType == ImageType.Type2D &&
                       request.View.Type is ImageViewType.Type1D or ImageViewType.Type1DArray)))
            {
                // Keep all cached subresources when an overlap needs a different dimensional type.
                var replacement = resolved.Description;
                replacement.Type = request.View.Type is ImageViewType.Type1D or ImageViewType.Type1DArray
                    ? GuestImageType.Color1D : GuestImageType.Color2D;
                // A texture read both as 1D and as 2D keeps an image of each type, with the guest's contents or the GPU's.
                // Replacing one with the other on every lookup recreated the image endlessly when both types were read.
                result = request.Role == ImageRole.Texture
                    ? FindDimensionTwin(candidates, resolved, request.View) is { IsValid: true } twin
                        ? twin
                        : InsertDimensionTwin(replacement, result)
                    : GrowImage(replacement, result);
            }
            // A volume view needs a 3D image, and only a volume request makes one: an image made from any other request
            // would not be 3D either, so each lookup would make another image that never serves the view. In the same way a
            // cube view needs an image of equal sides, and the one the GPU wrote can be wider than the request.
            else if ((request.View.Type == ImageViewType.Type3D && resolved.Backing.ImageType != ImageType.Type3D &&
                      request.Description.IsVolume) ||
                     (request.View.Type == ImageViewType.TypeCubeArray && !resolved.SupportsViewType(request.View) &&
                      request.Description.Extent.Width == request.Description.Extent.Height))
            {
                result = ResourceSlotIdentifier.Invalid;
                viewMip = -1;
                viewLayer = -1;
            }
            else if (viewMip < 0 && viewLayer < 0 && resolved.Description.IsBlock && !request.Description.IsBlock &&
                     ((request.Role == ImageRole.StorageImage && (resolved.Backing.Usage & ImageUsageFlags.StorageBit) == 0) ||
                      request.View.LevelCount > 1 || request.View.LayerCount > 1))
            {
                result = ReplaceCompressedForStorage(request.Description, result);
            }
            // A view of the blocks of one level and layer inside the compressed image (an encoder's output) is a view of the
            // image only when the image can give it: Vulkan views blocks one level and one layer at a time, for sampling or
            // storage only (a compressed image is never drawn into), and a storage view needs storage usage. Otherwise the
            // request keeps its own image, as before such views were matched.
            else if ((viewMip >= 0 || viewLayer >= 0) && resolved.Description.ViewsBlocksOf(request.Description) &&
                     (request.Description.IsBlock || request.Role is not (ImageRole.Texture or ImageRole.StorageImage) ||
                      (request.Role == ImageRole.StorageImage && (resolved.Backing.Usage & ImageUsageFlags.StorageBit) == 0) ||
                      request.View.LevelCount > 1 || request.View.LayerCount > 1))
            {
                result = ResourceSlotIdentifier.Invalid;
                viewMip = -1;
                viewLayer = -1;
            }
        }

        if (result.IsValid && request.Role == ImageRole.ColorTarget && ColorTargetNeedsNewBacking(_slots[result], request))
        {
            var cached = _slots[result];
            if (cached.Description.IsBlock && !request.Description.IsBlock)
            {
                result = cached.Description.Data == request.Description.Data && cached.Description.Resources == request.Description.Resources
                    ? ReplaceCompressedForStorage(request.Description, result)
                    : ResourceSlotIdentifier.Invalid;
                viewMip = -1;
                viewLayer = -1;
            }
            else
            {
                // Keep all layers and mips when a renderable alias needs usage the original allocation lacks.
                var replacement = cached.Description;
                replacement.PixelFormat = request.View.Format;
                replacement.GuestFormat = request.Description.GuestFormat;
                result = GrowImage(replacement, result);
            }
        }

        if (RenderPhaseProfile.Enabled && result.IsValid)
        {
            if (exactMatch) _exactImageMatches++;
            else _overlapImageMatches++;
        }
        if (!result.IsValid && !TryUnparkImage(in request, exactFormat, out result))
        {
            if (RenderPhaseProfile.Enabled)
            {
                if (candidates.Count == 0) _emptyImageSearches++;
                else _unmatchedImageOverlaps++;
                if (request.Description.Data.Size >= 64UL * 1024 * 1024 && _largeImageLookupReports < 64)
                {
                    _largeImageLookupReports++;
                    Console.Error.WriteLine($"[GPU][INFO] ImageMemoryLookupLarge address=0x{request.Description.Data.Address:X} " +
                        $"role={request.Role} candidates={candidates.Count} exact_format={exactFormat} " +
                        $"view_type={request.View.Type} view_mip={request.View.BaseLevel} view_layer={request.View.BaseLayer}");
                    var reported = 0;
                    foreach (var candidate in candidates)
                    {
                        if (reported++ == 8) break;
                        var previous = _slots.TryGet(candidate);
                        if (previous == null) continue;
                        Console.Error.WriteLine($"[GPU][INFO] ImageMemoryOverlapLarge address=0x{previous.Description.Data.Address:X} " +
                            $"guest_bytes={previous.Description.Data.Size} format={previous.Description.PixelFormat} " +
                            $"extent={previous.Description.Extent.Width}x{previous.Description.Extent.Height}x{previous.Description.Extent.Depth} " +
                            $"layers={previous.Description.Resources.Layers} levels={previous.Description.Resources.Levels} " +
                            $"registered={previous.Registered} gpu_modified={previous.IsGpuModified}");
                    }
                }
            }
            var place = SharesTextureMemory && candidates.Count == 0 && CanUploadWholeTexture(request) &&
                _backing.IsBackedRange(request.Description.Data.Address, request.Description.Data.Size);
            result = InsertImage(request.Description, place ? _chunks : null);
            var inserted = _slots[result];
            if (_bufferCache.HasGpuDirtyBytes(inserted.Description.Data.Address, inserted.Description.Data.Size))
            {
                inserted.MarkBufferModified();
            }

            // No alias or metadata can supply the contents. Fill every level before the image leaves this lookup.
            if (inserted.Backing.Block != null)
            {
                try
                {
                    PopulateFromGuest(result, request, "initial");
                }
                catch
                {
                    ReleaseImage(result);
                    throw;
                }
            }

            // A synced resize sibling already holds the newest content in its own layout: handing
            // the other size over through guest memory would refresh it from bytes laid out for
            // the other extent (port of edea2afa onto #1130's handover).
            if (!SyncResizedSibling(result))
            {
                foreach (var candidate in candidates)
                {
                    if (_slots.TryGet(candidate) is { IsGpuModified: true } overlapped &&
                        overlapped.Description.Data.Address == inserted.Description.Data.Address &&
                        (overlapped.Description.Extent.Width != inserted.Description.Extent.Width ||
                         overlapped.Description.Extent.Height != inserted.Description.Extent.Height ||
                         overlapped.Description.Pitch != inserted.Description.Pitch ||
                         LieApart(overlapped.Description.Resources, inserted.Description.Resources)))
                    {
                        _insertedOverGpuImages = result;
                        break;
                    }
                }
            }
        }

        var image = _slots[result];
        if (_keptApartTarget is { } kept && !ReferenceEquals(kept, image) && kept.Description.IsDepth != image.Description.IsDepth)
        {
            kept.KeptAlias = image;
            image.KeptAlias = kept;
        }

        _keptApartTarget = null;
        if (viewMip >= 0)
        {
            request.View = request.View with { BaseLevel = (uint)viewMip };
        }
        else
        {
            // The image starts at an earlier guest level than the request (a texture of a streamed
            // chain's resident levels found the whole chain): its view starts that many levels later.
            request.View = ImageRequestBuilders.RebaseView(request.View, request.Description.FirstLevel - image.Description.FirstLevel);
        }

        if (viewLayer >= 0)
        {
            request.View = request.View with { BaseLayer = (uint)viewLayer };
        }

        image.LastAccessTick = _scheduler.CurrentTick;
        TouchImage(image);
        BringBackMovedOutTarget(result, image);
        if (sameBacking && generation == _lookupGeneration)
        {
            RememberLookup(original, exactFormat, request.View, result);
        }

        TraceVolumeState("lookup", image, request);
        return result;
    }

    private bool ColorTargetNeedsNewBacking(CachedImage image, in ImageRequest request)
    {
        if (image.Description.IsBlock && !request.Description.IsBlock)
        {
            return true;
        }

        var format = request.View.Format;
        if (image.Backing.Format == format || !ViewFormatRules.AreCompatible(image.Backing.Format, format))
        {
            return false;
        }

        var usage = _device.SupportsColorAttachment(format) ? ImageUsageFlags.ColorAttachmentBit : ImageUsageFlags.StorageBit;
        return (image.Backing.Usage & usage) == 0;
    }

    // Mapped space beyond a sampled BC mip tail can hold other textures. Allocate the higher-resolution
    // levels when a view needs them. Existing images of the whole chain still serve through a rebased view.
    private bool HoldsWholeChain(in ImageRequest request, in ImageQueryResults candidates)
    {
        var range = request.Description.Data;
        if (!(request.Description.IsBlock && request.Description.IsTiled) && _backing.IsBackedRange(range.Address, range.Size))
        {
            return true;
        }

        foreach (var candidate in candidates)
        {
            if (_slots.TryGet(candidate) is { } image && (image.IsGpuModified || image.Uses.RenderTarget || image.Uses.Storage))
            {
                return true;
            }
        }

        return false;
    }

    // A read-only copy of a streamed chain that starts at a finer level than the request serves it through a rebased view
    // only while the memory of its levels stays mapped. The levels the copy holds are those of its held range.
    private bool IsUnmappedSupersetOfStreamedChain(in ImageRequest request, CachedImage cached)
    {
        if (request.Role != ImageRole.Texture || request.Description.FirstLevel == 0 || cached.Description.FirstLevel >= request.Description.FirstLevel ||
            cached.IsGpuModified || cached.IsBufferModified || cached.Uses.RenderTarget || cached.Uses.Storage)
        {
            return false;
        }

        var held = cached.Description.HeldGuestRange;
        var unmapped = !_backing.IsBackedRange(held.Address, held.Size);
        if (unmapped && SharpEmu.HLE.BranchPathCounters.Enabled)
            SharpEmu.HLE.BranchPathCounters.Add(SharpEmu.HLE.BranchPathCounters.Path.StreamedChainReleases);
        return unmapped;
    }

    // Uploads guest changes of an image that was found earlier.
    public void RefreshImage(ResourceSlotIdentifier imageIdentifier)
    {
        if (SubmissionScheduler.ReadOnlyThread)
        {
            throw SubmissionScheduler.ReadOnlyViolation("image refresh");
        }

        using var held = _lock.Hold();
        var image = _slots[imageIdentifier];
        TouchImage(image);
        RefreshFromGuest(imageIdentifier, RefreshRequest(image));
    }

    // The image behind a slot without touching its recency; false once the slot was erased.
    public bool TryGetImage(ResourceSlotIdentifier imageIdentifier, out CachedImage image)
    {
        var found = _slots.TryGet(imageIdentifier);
        image = found!;
        return found != null;
    }

    // Whether the texels of an image over this range could be read from the guest: the range is valid and its first page
    // is mapped (ResidentImageBacking reads a mapped prefix). A descriptor read from a table the guest no longer uses may
    // name memory it has unmapped since.
    public bool IsBackedImageRange(GuestSpan data) => ImageDescription.IsValidRange(data) && _backing.IsBackedRange(data.Address, 1);

    // A stencil view (R8 or S8) of a registered depth image's stencil plane reads the stencil the GPU wrote there. The
    // plane's record (AssociateStencilRange) holds no format of its own, so a backing match never selects it, and an
    // ordinary image made over the plane holds the guest's older bytes. The record leads to the depth image
    // (ImageRequestBuilders.ValidateTextureOwner), whose stencil the binding copies (AcquireStencilStorage). A view the depth
    // image cannot give (of a volume, a row of texels) is one of another texture, in memory the depth target no longer uses.
    private static bool ReadsStencilPlane(in ImageRequest request) =>
        request.Role is ImageRole.Texture or ImageRole.StorageImage && ViewFormatRules.IsStencilViewFormat(request.View.Format);

    private bool IsStencilPlaneRecordFor(ResourceSlotIdentifier candidate, in ImageRequest request)
    {
        ref readonly var wanted = ref request.Description;
        if (_slots.TryGet(candidate) is not { } record || !record.DepthOwner.IsValid ||
            record.Description.Data.Address != wanted.Data.Address || wanted.Data.Size > record.Description.Data.Size ||
            _slots.TryGet(record.DepthOwner) is not { Registered: true } depth || depth.DepthOwner.IsValid || !depth.Backing.Exists)
        {
            return false;
        }

        return depth.Description.IsDepth && depth.Description.HasStencil &&
            depth.Description.Stencil.Address == wanted.Data.Address && wanted.Data.Size <= depth.Description.Stencil.Size &&
            wanted.Type == GuestImageType.Color2D && depth.SupportsViewType(request.View) && depth.Backing.Samples == 1 && depth.Backing.MipLevels == 1 &&
            wanted.Samples <= 1 && wanted.Resources.Levels == 1 && wanted.Resources.Layers == depth.Backing.Layers &&
            wanted.Extent.Width <= depth.Backing.Extent.Width && wanted.Extent.Height <= depth.Backing.Extent.Height;
    }

    // Depths of different sizes over one plane (a title that changes its render size) each have a record of it: the plane
    // holds what the depth written last left there. When that depth has been replaced, its stencil is in an image without
    // an owner (KeepStencilPlanesInProxies, PreserveStencilBeforeDepthSplit), which the ordinary lookup finds.
    private void TakeNewerStencilPlaneRecord(ResourceSlotIdentifier candidate, in ImageRequest request, ref ResourceSlotIdentifier record)
    {
        if ((IsStencilPlaneRecordFor(candidate, request) || IsImageOfPlane(_slots.TryGet(candidate), request.Description.Data)) &&
            (!record.IsValid || _slots[candidate].GpuWriteSequence > _slots[record].GpuWriteSequence))
        {
            record = candidate;
        }
    }

    private static bool IsImageOfPlane(CachedImage? image, GuestSpan plane) =>
        image is { Registered: true, DepthOwner.IsValid: false, Backing.Exists: true } && image.Description.Data.Address == plane.Address &&
        image.Description.Data.Size >= plane.Size;

    // The registered depth image whose stencil aspect holds the plane starting at this span, with the
    // newest GPU write of the plane when several do (a copied depth buffer shares its source's plane).
    public bool TryFindStencilOwner(GuestSpan plane, out ResourceSlotIdentifier owner)
    {
        using var held = _lock.Hold();
        var best = ResourceSlotIdentifier.Invalid;
        long bestWrite = -1;
        _slots.ForEach((identifier, image) =>
        {
            if (image.DepthOwner.IsValid && image.Description.Data.Address == plane.Address &&
                image.Description.Data.Size >= plane.Size &&
                _slots.TryGet(image.DepthOwner) is { Registered: true, DepthOwner.IsValid: false } &&
                image.GpuWriteSequence > bestWrite)
            {
                best = image.DepthOwner;
                bestWrite = image.GpuWriteSequence;
            }
        });
        owner = best;
        return best.IsValid;
    }

    public CachedImage GetImage(ResourceSlotIdentifier imageIdentifier)
    {
        var image = _slots[imageIdentifier];
        TouchImage(image);
        return image;
    }

    public ImageView AcquireTextureView(ResourceSlotIdentifier imageIdentifier, in ImageRequest request) =>
        AcquireTextureView(imageIdentifier, request, out _);

    internal ImageView AcquireTextureView(ResourceSlotIdentifier imageIdentifier, in ImageRequest request, out ImageViewDescription description)
    {
        if (SubmissionScheduler.ReadOnlyThread)
        {
            throw SubmissionScheduler.ReadOnlyViolation("texture view");
        }

        using var profileScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.ImageAcquire);
        if (request.Role == ImageRole.Texture)
        {
            // Few textures share their memory's start with another image: the others are acquired under the one lock.
            using (var held = _lock.Hold())
            {
                if (_slots.TryGet(imageIdentifier) is not { } texture || !SharesStartWithAnotherImage(texture))
                {
                    return AcquireTextureViewLocked(imageIdentifier, in request, out description);
                }
            }

            HandOverNewerImagesToTexture(imageIdentifier);
        }

        using (var held = _lock.Hold())
        {
            return AcquireTextureViewLocked(imageIdentifier, in request, out description);
        }
    }

    private ImageView AcquireTextureViewLocked(ResourceSlotIdentifier imageIdentifier, in ImageRequest request, out ImageViewDescription description)
    {
        var image = _slots[imageIdentifier];
        TouchImage(image);
        var hasData = !ImageDescription.IsEmptyRange(image.Description.Data);
        if (hasData && (!image.Registered || image.DepthOwner.IsValid || image.Binding.NeedsRebind))
        {
            throw SubmissionScheduler.Fatal($"A texture must be found again before its view is acquired: address=0x{image.Description.Data.Address:X16} registered={image.Registered} proxy={image.DepthOwner.IsValid} rebind={image.Binding.NeedsRebind}.");
        }

        AcquireTextureCore(imageIdentifier, image, in request);
        return image.GetOrCreateView(request.View, out description);
    }

    // alone: the caller found no other image at the image's address, so there is no alias to synchronize.
    private void AcquireTextureCore(ResourceSlotIdentifier imageIdentifier, CachedImage image, in ImageRequest request, bool alone = false)
    {
        var hasData = !ImageDescription.IsEmptyRange(image.Description.Data);
        if (hasData && !alone)
        {
            // Before a storage use marks the image written: that would make it the newest alias.
            SynchronizeAliases(imageIdentifier);
        }

        // As a colour target, a storage view of some layers writes those alone.
        var (firstLayer, layerCount) = image.Description.IsVolume ? (0u, uint.MaxValue) : (request.View.BaseLayer, request.View.LayerCount);
        if (request.Role == ImageRole.StorageImage)
        {
            MarkImageGpuWrite(image, firstLayer: firstLayer, layerCount: layerCount, by: "storage");
        }

        var cpuWritten = false;
        if (hasData)
        {
            cpuWritten = RefreshFromGuest(imageIdentifier, request);
            MergeMipTailBlock(image);
        }

        switch (request.Role)
        {
            case ImageRole.Texture:
                image.DepthStorageCopies = 0;
                var sampled = SliceBits(request.View.BaseLayer, request.View.LayerCount);
                image.NoteSampledLayers(sampled);
                if (hasData && SampleClearsDepth(image, request.MetadataAddress, sampled))
                {
                    ClearDepthBeforeSample(image, sampled);
                }

                break;
            case ImageRole.StorageImage:
                if (hasData)
                {
                    if (!image.Registered || image.DepthOwner.IsValid)
                    {
                        throw SubmissionScheduler.Fatal($"A storage image that is not available cannot be acquired: address=0x{image.Description.Data.Address:X16}.");
                    }

                    TakeGpuOwnership(image, firstLayer: firstLayer, layerCount: layerCount);
                }

                ScheduleReadbackAfterCpuWrite(imageIdentifier, image, cpuWritten);
                break;
            default:
                throw SubmissionScheduler.Fatal($"The texture role is invalid: role={request.Role}.");
        }

        TraceVolumeState("acquire", image, request);
    }

    public ImageView AcquireColorTargetView(ResourceSlotIdentifier imageIdentifier, in ImageRequest request) =>
        AcquireColorTargetView(imageIdentifier, request, null, out _);

    internal ImageView AcquireColorTargetView(ResourceSlotIdentifier imageIdentifier, in ImageRequest request,
        PackedColorTarget? encoding, out PackedColorBinding? packed)
    {
        if (SubmissionScheduler.ReadOnlyThread)
        {
            throw SubmissionScheduler.ReadOnlyViolation("color target view");
        }

        if (MeshDrawTrace.Active) MeshDrawTrace.Range("color-acquire", request.Description.Data.Address, request.Description.Data.Size, $"view={request.View}", remember: true);
        using var profileScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.ImageAcquire);
        if (request.Role != ImageRole.ColorTarget)
        {
            throw SubmissionScheduler.Fatal($"The color-target role is invalid: role={request.Role}.");
        }

        using var held = _lock.Hold();
        var image = _slots[imageIdentifier];
        if (!image.Registered || image.DepthOwner.IsValid || image.Binding.NeedsRebind)
        {
            throw SubmissionScheduler.Fatal($"A color target must be found again before its view is acquired: address=0x{image.Description.Data.Address:X16} registered={image.Registered} proxy={image.DepthOwner.IsValid} rebind={image.Binding.NeedsRebind}.");
        }

        TouchImage(image);
        AcquireColorTargetCore(imageIdentifier, image, in request, packedAttachment: encoding.HasValue);
        packed = encoding is { } format ? PackedAttachment(image, request.View, format) : null;
        return packed?.Attachment ?? image.GetOrCreateView(request.View);
    }

    // Called under the image cache lock. Include the allocation even if creation of a view then fails.
    private PackedColorBinding PackedAttachment(CachedImage image, ImageViewDescription view, PackedColorTarget encoding)
    {
        var before = image.ColorProxyBytes;
        try { return image.PackedAttachment(view, encoding); }
        finally { if (image.Registered) _totalUsedMemory += image.ColorProxyBytes - before; }
    }

    // A texture reads the stored values of a one- or two-channel image from its first use as a target on (CachedImage.GetOrCreateView),
    // so the views kept from before are looked up again.
    private void NoteTargetUse(CachedImage image)
    {
        if (!image.Uses.RenderTarget && image.Backing.Format is Format.R8Unorm or Format.R8G8Unorm)
        {
            InvalidateLookups(image.Description.Data.Address, image.Description.Data.End);
            image.HeapChanged?.Invoke(image);
        }

        image.Uses.RenderTarget = true;
    }

    private void AcquireColorTargetCore(ResourceSlotIdentifier imageIdentifier, CachedImage image, in ImageRequest request, bool packedAttachment = false)
    {
        // A view of some layers writes those layers alone (CachedImage.LayerWriteSequence).
        var (firstLayer, layerCount) = image.Description.IsVolume ? (0u, uint.MaxValue) : (request.View.BaseLayer, request.View.LayerCount);
        SynchronizeAliases(imageIdentifier);
        MarkImageGpuWrite(image, packedAttachment, firstLayer, layerCount, by: "color");
        NoteTargetUse(image);
        TraceVolumeState("color-acquire", image, request);
        var cpuWritten = RefreshFromGuest(imageIdentifier, request);
        TraceMetadataBinding(request);
        if (request.Description.Metadata.Kind == MetadataKind.Dcc && request.Description.Metadata.Range.Size == 0)
        {
            image.Description.Metadata = request.Description.Metadata;
            var address = request.Description.Metadata.Range.Address;
            IncludeMetadataWriteRange(address, Math.Max(request.Description.Metadata.Range.Size,
                request.Description.DccSliceSize * request.Description.TransferLayers));
            if (!_surfaceMetadata.TryGetValue(address, out var metadata) || metadata.Invalidated)
            {
                metadata = new SurfaceMetadata { Kind = SurfaceMetadataKind.Dcc };
                _surfaceMetadata[address] = metadata;
                NoteMetadataChange(address);
            }
            else if (metadata.Kind == SurfaceMetadataKind.PendingDcc)
            {
                metadata.Kind = SurfaceMetadataKind.Dcc;
                NoteMetadataChange(address);
            }
            else if (metadata.Kind != SurfaceMetadataKind.Dcc)
            {
                metadata = ReplaceSurfaceMetadata(address, metadata, new SurfaceMetadata { Kind = SurfaceMetadataKind.Dcc });
            }

            metadata.Size = Math.Max(metadata.Size, request.Description.DccSliceSize * request.Description.TransferLayers);
            metadata.RangeSize = Math.Max(metadata.RangeSize, request.Description.Metadata.Range.Size);
            metadata.NativeColorClear = request.Description.Metadata.NativeColorClear;
            metadata.SliceCount = request.Description.TransferLayers;
            image.MetadataRegistration = metadata;
        }

        TakeGpuOwnership(image, packedAttachment, firstLayer, layerCount);
        ScheduleReadbackAfterCpuWrite(imageIdentifier, image, cpuWritten);
    }

    public ImageView AcquireDepthTargetView(ResourceSlotIdentifier imageIdentifier, in ImageRequest request) =>
        AcquireDepthTargetView(imageIdentifier, request, DepthTargetUse.Full);

    // A bind that writes neither aspect (a depth test without depth or stencil writes) leaves the write order
    // alone: after a colour write over the same memory, the colour target stays the newer of a kept pair (NewerKeptAlias).
    // The stencil plane is claimed only by a bind that tests or writes stencil (DepthTargetUse).
    // depthClear: what the pass loads where the HTile reads as cleared.
    internal ImageView AcquireDepthTargetView(ResourceSlotIdentifier imageIdentifier, in ImageRequest request, DepthTargetUse use, float? depthClear = null)
    {
        if (SubmissionScheduler.ReadOnlyThread)
        {
            throw SubmissionScheduler.ReadOnlyViolation("depth target view");
        }

        if (MeshDrawTrace.Active) MeshDrawTrace.Range("depth-acquire", request.Description.Data.Address, request.Description.Data.Size, $"view={request.View}", remember: true);
        using var profileScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.ImageAcquire);
        if (request.Role != ImageRole.DepthTarget)
        {
            throw SubmissionScheduler.Fatal($"The depth-target role is invalid: role={request.Role}.");
        }

        _preparedStencilBuffers = PrepareStencilBuffers(imageIdentifier, in request);
        try
        {
            using var held = _lock.Hold();
            var image = _slots[imageIdentifier];
            if (!image.Registered || image.DepthOwner.IsValid || image.Binding.NeedsRebind)
            {
                throw SubmissionScheduler.Fatal($"A depth target must be found again before its view is acquired: address=0x{image.Description.Data.Address:X16} registered={image.Registered} proxy={image.DepthOwner.IsValid} rebind={image.Binding.NeedsRebind}.");
            }

            TouchImage(image);
            AcquireDepthTargetCore(imageIdentifier, image, in request, use, use.WritesAnyAspect, depthClear);
            return image.GetOrCreateView(request.View);
        }
        finally
        {
            _preparedStencilBuffers = null;
        }
    }

    // A bind acquired as read-only that loads the clear of its HTile state, which the view's acquisition registered, writes.
    internal void MarkDepthTargetCleared(ResourceSlotIdentifier imageIdentifier, bool stencil)
    {
        if (SubmissionScheduler.ReadOnlyThread)
        {
            throw SubmissionScheduler.ReadOnlyViolation("depth target clear");
        }

        using var held = _lock.Hold();
        var image = _slots[imageIdentifier];
        MarkImageGpuWrite(image, by: "depth");
        // The bind has used up the HTile clears of its layers. Those of the other layers stay pending.
        image.HtileClear.Sequence = image.ContentSequence;
        if (stencil) TakeStencilOwnership(imageIdentifier, image);
    }

    private void AcquireDepthTargetCore(ResourceSlotIdentifier imageIdentifier, CachedImage image, in ImageRequest request, DepthTargetUse use, bool writes, float? depthClear)
    {
        // Before the sequence below moves on, and before the new plane's bytes replace the aspect.
        if (request.Description.HasStencil && image.Description.HasStencil &&
            !image.Description.Stencil.Equals(StencilPlaneOfImage(image.Description, request.Description)))
        {
            ReleaseLeftStencilPlane(imageIdentifier, image.Description.Stencil);
        }

        SynchronizeAliases(imageIdentifier);
        if (image.HtileClear.Sequence != image.ContentSequence)
        {
            image.HtileClear = default;
        }

        MarkImageGpuWrite(image, advanceOrder: writes, by: "depth");
        image.Uses.DepthTarget = true;
        image.DepthStorageCopies = 0;
        TraceVolumeState("depth-acquire", image, request);
        var stale = NeedsRefresh(imageIdentifier, out _);
        // A registration made here can start as cleared without a fill that says so.
        var filled = false;
        SurfaceMetadata? metadata = null;
        TraceMetadataBinding(request);
        if (request.Description.HasMetadata)
        {
            image.Description.Metadata = request.Description.Metadata;
            var address = request.Description.Metadata.Range.Address;
            IncludeMetadataWriteRange(address, request.Description.Metadata.Range.Size);
            var filledBefore = false;
            if (!_surfaceMetadata.TryGetValue(address, out metadata))
            {
                metadata = new SurfaceMetadata { Kind = SurfaceMetadataKind.HTile, ClearMask = image.Description.HtileClearMask };
                _surfaceMetadata.Add(address, metadata);
                NoteMetadataChange(address);
            }
            else if (metadata.Invalidated && metadata.Kind == SurfaceMetadataKind.HTile)
            {
                metadata = new SurfaceMetadata { Kind = SurfaceMetadataKind.HTile };
                _surfaceMetadata[address] = metadata;
                NoteMetadataChange(address);
            }
            else if (metadata.Kind == SurfaceMetadataKind.PendingDcc)
            {
                // The DCC clear state of the fill says nothing here. Its words in memory are the HTile the guest cleared before this bind.
                filledBefore = true;
                metadata.Invalidated = false;
                metadata.Kind = SurfaceMetadataKind.HTile;
                metadata.ClearMask = image.Description.HtileClearMask;
                metadata.FillValue = 0xffffffff;
                metadata.FillSize = 0;
                NoteMetadataChange(address);
            }
            else if (metadata.Kind != SurfaceMetadataKind.HTile)
            {
                // A fill of native color metadata leaves its words in memory, too.
                filledBefore = metadata.NativeColorClear;
                metadata = ReplaceSurfaceMetadata(address, metadata,
                    new SurfaceMetadata { Kind = SurfaceMetadataKind.HTile, ClearMask = image.Description.HtileClearMask });
            }
            else
            {
                filled = true;
            }
            metadata.SliceCount = image.Description.Resources.Layers;
            // The bound size alone: the registration outlives the other sizes of its surface. A view of the first layers names their part.
            metadata.RangeSize = request.Description.Metadata.Range.Size / Math.Max(1u, request.Description.Resources.Layers) * image.Description.Resources.Layers;
            metadata.HasStencil = request.Description.HasStencil;
            metadata.StartsImage = request.Description.Data.Address == image.Description.Data.Address;
            // A fill tells by its size which layers it covers, also when no bind has rendered to them yet.
            if (metadata.StaleMask == 0 && request.View.BaseLevel == 0)
            {
                metadata.StaleImage = imageIdentifier;
                metadata.StaleSliceSize = request.Description.Metadata.Range.Size / Math.Max(1u, request.Description.Resources.Layers);
            }

            if (filledBefore) filled = TakeFilledHtile(address, metadata);
            ApplyMaskedHtileDepthClear(address, metadata);
            image.MetadataRegistration = metadata;
            NoteHtileRegistered(address, metadata);
        }

        if (stale)
        {
            RefreshDepth(imageIdentifier, image, request, filled && ClearsImage(metadata!, image, request) ? depthClear : null);
        }

        if (request.Description.HasStencil)
        {
            var plane = StencilPlaneOfImage(image.Description, request.Description);
            DetachMovedStencilPlane(imageIdentifier, image, plane);
            image.Description.Stencil = plane;
            // The DB reads the stencil plane only with the stencil test enabled and writes it only on a stencil write or clear.
            // A bind that does neither leaves that memory to the guest, which can keep other data there (a colour texture):
            // the image keeps the plane's range, and no record claims, uploads or owns it.
            if (use.UsesStencil)
            {
                RefreshStencilPlane(imageIdentifier, image, request.Description.Metadata.StencilCompressed);
                TakeStencilOwnership(imageIdentifier, image, use.WritesStencil);
            }
        }

        TakeGpuOwnership(image, advanceOrder: writes);
        image.HtileClear.Layers &= ~SliceBits(request.View.BaseLayer, request.View.LayerCount);
        image.HtileClear.Sequence = image.ContentSequence;
    }

    // GFX10 packs the mips smaller than half a swizzle block into one block at the start of the chain.
    // A title can write that block through a single-level view the size of the block (Unity's
    // screen-space reflection blur writes mips 3 and up that way), which the cache keeps as its own
    // image; copy each tail mip out of it before the chain is read. Every array slice holds a whole
    // mip chain, so each slice has its own tail block at the start of that slice: Unity's reflection
    // probes write the tail of one cube face at a time this way.
    private void MergeMipTailBlock(CachedImage chain)
    {
        ref var description = ref chain.Description;
        var layers = description.Resources.Layers;
        if (description.Resources.Levels <= 1 || description.IsBlock || description.IsDepth || description.Samples > 1 ||
            layers == 0 || description.IsVolume ||
            !Agc.GnmTiling.TryGetBlockElementDimensions((uint)description.TileMode, (int)description.BytesPerBlock, out var blockWidth, out var blockHeight))
        {
            return;
        }

        var layerStride = description.Data.Size / layers;
        Agc.TiledMipPlacement[]? placements = null;
        var mergedSequence = chain.MergedTailSequence;
        for (var layer = 0u; layer < layers && layer < chain.Backing.Layers; layer++)
        {
            var tailAddress = description.Data.Address + layer * layerStride;
            foreach (var candidateIdentifier in FindImagesInRange(tailAddress, 1, pageOverlap: false))
            {
                var block = _slots[candidateIdentifier];
                ref var blockDescription = ref block.Description;
                if (ReferenceEquals(block, chain) || blockDescription.Data.Address != tailAddress ||
                    blockDescription.Resources.Levels != 1 || blockDescription.Resources.Layers != 1 ||
                    blockDescription.Extent.Width != (uint)blockWidth || blockDescription.Extent.Height != (uint)blockHeight ||
                    blockDescription.BytesPerBlock != description.BytesPerBlock || !blockDescription.SameTiling(description) ||
                    !block.IsGpuModified || !block.Backing.Exists || block.GpuWriteSequence <= chain.MergedTailSequence)
                {
                    continue;
                }

                if (placements is null)
                {
                    if (!Agc.GnmTiling.TryGetMipChainPlacement(
                            (uint)description.TileMode,
                            (int)description.Extent.Width,
                            (int)description.Extent.Height,
                            (int)description.BytesPerBlock,
                            description.Resources.Levels,
                            out var chainPlacements,
                            out _))
                    {
                        return;
                    }

                    placements = chainPlacements;
                }

                for (var mip = 0; mip < placements.Length && mip < chain.Backing.MipLevels; mip++)
                {
                    var placement = placements[mip];
                    if (!placement.InMipTail ||
                        placement.TailElementX + placement.ElementsWide > blockWidth ||
                        placement.TailElementY + placement.ElementsHigh > blockHeight)
                    {
                        continue;
                    }

                    chain.CopyRegionFrom(
                        block,
                        (uint)placement.TailElementX,
                        (uint)placement.TailElementY,
                        (uint)mip,
                        layer,
                        (uint)placement.ElementsWide,
                        (uint)placement.ElementsHigh);
                }

                mergedSequence = Math.Max(mergedSequence, block.GpuWriteSequence);
                break;
            }
        }

        chain.MergedTailSequence = mergedSequence;
    }

    // A view of the first slices of a layered target names the stencil plane of those layers only. The image keeps
    // its other layers, so its stencil association covers the plane of each of them, as its depth range does.
    private static GuestSpan StencilPlaneOfImage(in ImageDescription image, in ImageDescription request)
    {
        var requestLayers = request.Resources.Layers;
        var imageLayers = image.Resources.Layers;
        if (requestLayers == 0 || imageLayers <= requestLayers || request.Stencil.Size % requestLayers != 0)
        {
            return request.Stencil;
        }

        return new GuestSpan(request.Stencil.Address, request.Stencil.Size / requestLayers * imageLayers);
    }

    private void RefreshStencilPlane(ResourceSlotIdentifier depthIdentifier, CachedImage depth, bool stencilCompressed)
    {
        var association = AssociateStencilRange(depthIdentifier, depth.Description.Stencil, restoreNativeStencil: true);
        if (stencilCompressed || depth.Description.Samples != 1)
        {
            return;
        }

        RefreshFromGuest(association, RefreshRequest(_slots[association]));
    }

    public void MarkGpuWritten(ResourceSlotIdentifier imageIdentifier)
    {
        if (SubmissionScheduler.ReadOnlyThread)
        {
            throw SubmissionScheduler.ReadOnlyViolation("gpu written");
        }

        // The depth may take its plane from another depth: that one's bytes are saved with a buffer obtained before the lock.
        _preparedStencilBuffers = PrepareStencilBuffers(imageIdentifier);
        try
        {
            using var held = _lock.Hold();
            var image = _slots[imageIdentifier];
            RecordResourceHistory("gpu-image-written", image.Description.Data.Address, image.Description.Data.Size,
                image.Description.PixelFormat, image.Description.Extent);
            if (!image.Registered || image.DepthOwner.IsValid)
            {
                throw SubmissionScheduler.Fatal($"An image that is not available cannot be marked GPU-written: address=0x{image.Description.Data.Address:X16} registered={image.Registered} proxy={image.DepthOwner.IsValid}.");
            }

            WatchImage(imageIdentifier);
            TakeGpuOwnership(image);
            if (image.Description.HasStencil)
            {
                TakeStencilOwnership(imageIdentifier, image);
            }
        }
        finally
        {
            _preparedStencilBuffers = null;
        }
    }

    // A bind that only tests stencil leaves the write order alone: another image that is ahead in it still holds the plane, unless
    // the guest or a buffer has written the plane since. This record has those bytes (RefreshStencilPlane).
    private void TakeStencilOwnership(ResourceSlotIdentifier depthIdentifier, CachedImage depth, bool writes = true)
    {
        var plane = depth.Description.Stencil;
        var association = AssociateStencilRange(depthIdentifier, plane);
        WatchImage(association);
        var record = _slots[association];
        var (newer, current) = (false, false);
        foreach (var other in FindImagesInRange(plane.Address, 1, pageOverlap: false))
        {
            var image = _slots[other];
            if (image.GpuWriteSequence > record.GpuWriteSequence && image.Description.Data.Address == plane.Address)
            {
                newer = true;
                current |= !image.IsBufferModified && !image.IsDefinitelyCpuDirty;
            }
        }

        writes |= newer && !current;
        // Reads of the plane resolve to this record from now on (TakeNewerStencilPlaneRecord), remembered ones too.
        if (writes && newer) InvalidateLookups(plane.Address, plane.Address + plane.Size);
        TakeGpuOwnership(record, advanceOrder: writes);
    }

    private void MarkImageGpuWrite(CachedImage image, bool packedAttachment = false, uint firstLayer = 0, uint layerCount = uint.MaxValue,
        bool advanceOrder = true, bool supersedesReadbacks = true, string by = "other")
    {
        // A write that makes this image the newer of a kept target pair changes what reads of the memory resolve to, in the
        // lookups and in the bindless heap elements of either image (VulkanVideoPresenter.RefreshChangedHeapImages).
        var newest = advanceOrder && image.KeptAlias is { Registered: true } alias && alias.GpuWriteSequence > image.GpuWriteSequence;
        _pageOwners.NoteGpuWrite(image.Description.Data.Address, image.Description.Data.Size);
        // So does the first write to one of two dimension twins: the other is stale from now on.
        if (image.DimensionTwin is { DimensionTwinStale: false }) InvalidateLookups(image.Description.Data.Address, image.Description.Data.End);
        image.MarkGpuModified(packedAttachment, firstLayer, layerCount, advanceOrder, by);
        if (!advanceOrder)
        {
            return;
        }

        EndStaleHtiles(image.Description.Data);
        image.GpuWriteTick = _scheduler.CurrentTick;
        if (supersedesReadbacks)
        {
            // In this order: a readback that lands in between has to find the write in the guard before it leaves out the bytes of it.
            CloseReads(image);
            _readbackLandings.NoteGpuWrite(image.Description.Data, image.GpuWriteSequence);
        }

        if (newest)
        {
            InvalidateLookups(image.Description.Data.Address, image.Description.Data.Address + image.Description.Data.Size);
            image.KeptAlias!.HeapChanged?.Invoke(image.KeptAlias);
        }
    }

    // Whether a read of this image's memory in this view format resolves to the other target of its kept pair, which the GPU
    // wrote later, and that target serves the view as it is: the depth image a depth-compatible view, the colour image a view
    // of a compatible format. Another format would need the newer bytes converted into a new image (ResolveDepthOverlap).
    internal static bool ReadsNewerKeptAlias(CachedImage image, Format viewFormat) =>
        NewerKeptAlias(ImageRole.Texture, image) is { } newer &&
        (newer.Description.IsDepth
            ? ViewFormatRules.IsSupportedSampledDepthFormat(newer.Backing.Format, viewFormat)
            : ViewFormatRules.AreImageViewFormatsCompatible(newer.Backing.Format, viewFormat, newer.Backing.Flags));

    // A packed attachment's mark keeps the proxy in step with the title: its draws write the proxy. A write to the title itself
    // (a guest upload) still invalidates it, through the write's barrier.
    private void TakeGpuOwnership(CachedImage image, bool packedAttachment = false, uint firstLayer = 0, uint layerCount = uint.MaxValue,
        bool advanceOrder = true)
    {
        if (MeshDrawTrace.Enabled) MeshDrawTrace.Range("image-take-ownership", image.Description.Data.Address, image.Description.Data.Size, $"cpuDirty={image.IsCpuDirty} bufferDirty={image.IsBufferModified} gpuDirty={image.IsGpuModified}", remember: true);
        if (!image.DepthOwner.IsValid && !image.Backing.Exists)
        {
            throw SubmissionScheduler.Fatal($"GPU ownership needs a native image or a stencil association: address=0x{image.Description.Data.Address:X16}.");
        }

        if (image.IsBufferModified || image.IsCpuDirty)
        {
            image.NoteLayersOverwritten(image.Description.Data.Address, image.Description.Data.Size);
        }

        image.ClearBufferModified();
        if (image.IsCpuDirty)
        {
            image.RefreshComplete();
        }

        MarkImageGpuWrite(image, packedAttachment, firstLayer, layerCount, advanceOrder, by: "owner");
        if (layerCount != uint.MaxValue)
        {
            image.NoteLayersDrawn(firstLayer, layerCount);
        }
    }

    private void ValidateRequest(in ImageRequest request)
    {
        request.Description.Validate();
        ref readonly var description = ref request.Description;
        var view = request.View;
        if (view.Format == Format.Undefined || view.LevelCount == 0 || view.LayerCount == 0 ||
            view.BaseLevel >= description.Resources.Levels || view.LevelCount > description.Resources.Levels - view.BaseLevel ||
            (!description.IsVolume && (view.BaseLayer >= description.Resources.Layers || view.LayerCount > description.Resources.Layers - view.BaseLayer)))
        {
            throw SubmissionScheduler.Fatal(
                $"The image view description is invalid: format={(int)view.Format} mip={view.BaseLevel}+{view.LevelCount} layer={view.BaseLayer}+{view.LayerCount} levels={description.Resources.Levels} layers={description.Resources.Layers}.");
        }

        if (request.Role == ImageRole.DepthTarget && !description.IsSupportedDepthTarget)
        {
            throw SubmissionScheduler.Fatal($"The depth image description is not supported: format={(int)description.PixelFormat} guestFormat={(uint)description.GuestFormat} bytesPerBlock={description.BytesPerBlock}.");
        }

        if (request.Role == ImageRole.DisplaySurface && !description.IsSupportedDisplayFormat)
        {
            throw SubmissionScheduler.Fatal($"The display surface description is not supported: format={(int)description.PixelFormat} guestFormat={(uint)description.GuestFormat} bytesPerBlock={description.BytesPerBlock} bgra16={description.Bgra16}.");
        }

        if (request.Role == ImageRole.DisplaySurface && description.Metadata.Compression == DisplayCompression.Unsupported)
        {
            throw SubmissionScheduler.Fatal($"The compressed display surface description is not supported: address=0x{description.Data.Address:X16} metadata=0x{description.Metadata.Range.Address:X16} control=0x{description.Metadata.Control:x}.");
        }
    }

    private ResourceSlotIdentifier GetNullImage(in ImageRequest request)
    {
        // The placeholder has the type, layers and sample count of the binding: a 1D or 3D view needs an image of that
        // type, a cube view its six faces, and a multisampled binding a multisampled image. Storage bindings get
        // placeholders of their own: the hardware drops a store through a null descriptor, so it must not reach what a
        // null texture reads.
        var type = request.Description.Type;
        var samples = Math.Max(request.Description.Samples, 1u);
        var key = NullImageKey(request);
        if (_nullImages.TryGetValue(key, out var found))
        {
            return found;
        }

        var description = ImageDescription.Create();
        description.PixelFormat = request.Description.PixelFormat;
        description.GuestFormat = request.Description.GuestFormat;
        description.Type = type;
        description.Extent = new Extent3D(1, 1, 1);
        description.Resources = new SubresourceCount(1, request.Description.Resources.Layers);
        description.Pitch = 1;
        description.BytesPerBlock = Math.Max(request.Description.BytesPerBlock, 1);
        description.Samples = samples;
        description.TileMode = GuestTileMode.Linear;
        description.MipLayout[0] = new MipLevelLayout { Offset = 0, Size = description.BytesPerBlock, Pitch = 1, Height = 1 };
        var imageIdentifier = InsertImage(description);
        _nullImages.Add(key, imageIdentifier);
        return imageIdentifier;
    }

    private static (Format, GuestImageType, uint, uint, bool) NullImageKey(in ImageRequest request) =>
        (request.Description.PixelFormat, request.Description.Type, request.Description.Resources.Layers, Math.Max(request.Description.Samples, 1u),
            request.Role == ImageRole.StorageImage);

    // The smallest texture in the placement benchmark was a 128 x 128 BC1 image.
    internal static bool SharesTextureMemoryAt(ulong deviceMemory) => deviceMemory >= 10UL << 30;

    internal static bool CanUploadWholeTexture(in ImageRequest request)
    {
        ref readonly var info = ref request.Description;
        return request.Role == ImageRole.Texture && info.Type == GuestImageType.Color2D && info.Samples == 1 &&
            !info.IsDepth && !info.HasStencil && !info.HasMetadata && info.Metadata.Compression == DisplayCompression.Uncompressed &&
            // Images of three 32-bit channels are linear. The shared allocations hold only optimal ones.
            info.BytesPerBlock != 12 && info.FirstLevel == 0 && info.Data.Size >= 8192 && ImageDescription.IsValidRange(info.Data);
    }

    private ResourceSlotIdentifier InsertImage(in ImageDescription description, ImageMemoryChunks? chunks = null,
        [System.Runtime.CompilerServices.CallerMemberName] string creationPath = "")
    {
        using var profileScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.ImageCreate);
        var imageIdentifier = _slots.Insert(new CachedImage(_device, _scheduler, _backing, description, _backingPool, _reportAllocationFailure, chunks));
        _createdImageCount++;
        if (_slots[imageIdentifier].Backing.InSystemMemory)
        {
            _systemMemoryImages.Add(imageIdentifier);
        }

        ReportLargeImageCreation(_slots[imageIdentifier], creationPath);
        ReportImageLifetime(_slots[imageIdentifier], "recreate");
        if (RenderPhaseProfile.Enabled)
        {
            _imageCreationTotals.TryGetValue(creationPath, out var totals);
            _imageCreationTotals[creationPath] = (totals.Count + 1, totals.Bytes + _slots[imageIdentifier].Backing.AllocationSize);
        }
        TraceVolumeState("create", _slots[imageIdentifier], ImageRequest.Refresh(description, ImageRole.Texture));
        if (!ImageDescription.IsEmptyRange(description.Data))
        {
            AddToIndex(imageIdentifier);
        }

        return imageIdentifier;
    }
}
