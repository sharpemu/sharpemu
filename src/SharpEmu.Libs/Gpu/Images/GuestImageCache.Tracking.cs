// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Scheduling;

using SharpEmu.Libs.VideoOut;

namespace SharpEmu.Libs.Gpu.Images;

// Registration in the page owner index, page watches, CPU-write invalidation and unmapping.
public sealed partial class GuestImageCache
{
    private readonly Dictionary<ulong, int> _registeredStarts = new();
    private readonly HashSet<ulong> _leftPages = [];

    private void AddToIndex(ResourceSlotIdentifier imageIdentifier)
    {
        var image = _slots[imageIdentifier];
        if (image.Registered || ImageDescription.IsEmptyRange(image.Description.Data))
        {
            throw SubmissionScheduler.Fatal($"The image registration is invalid: address=0x{image.Description.Data.Address:X16} size=0x{image.Description.Data.Size:X} registered={image.Registered}.");
        }

        if (!ImagePageOwnerTable.TryGetPageRange(image.Description.Data.Address, image.Description.Data.Size, out var first, out var lastExclusive))
        {
            throw SubmissionScheduler.Fatal($"The image registration is outside the guest address space: address=0x{image.Description.Data.Address:X16} size=0x{image.Description.Data.Size:X}.");
        }

        for (var page = first; page < lastExclusive; page++)
        {
            var owners = _pageOwners.GetOrCreate(page);
            owners.Add(imageIdentifier);
            owners.Blocks |= ImagePageOwnerTable.BlocksOn(page, image.Description.Data.Address, image.Description.Data.Size);
        }

        _registeredStarts[image.Description.Data.Address] = _registeredStarts.GetValueOrDefault(image.Description.Data.Address) + 1;
        image.RegistrationCache = this;
        image.RegistrationSlot = imageIdentifier;
        image.Registered = true;
        InvalidateLookups(image.Description.Data.Address, image.Description.Data.End);
        image.RecencyEntryIndex = _recencyQueue.Insert(imageIdentifier, _collectionTick);
        image.PreviousUseTick = ulong.MaxValue;
        _totalUsedMemory += image.AccountedSize;
    }

    // Once a frame, not as an image leaves: another can take its place under the same hold, and a look without the lock must not miss both.
    private void UnmarkLeftBlocks()
    {
        foreach (var page in _leftPages)
        {
            var owners = _pageOwners.Find(page)!;
            var blocks = 0UL;
            for (var index = 0; index < owners.Count; index++)
            {
                if (_slots.TryGet(owners[index]) is { Description.Data: var data }) blocks |= ImagePageOwnerTable.BlocksOn(page, data.Address, data.Size);
            }

            owners.Blocks = blocks;
        }

        _leftPages.Clear();
    }

    private void RemoveFromIndex(ResourceSlotIdentifier imageIdentifier)
    {
        var image = _slots[imageIdentifier];
        if (!image.Registered)
        {
            return;
        }

        UnwatchImage(imageIdentifier);
        if (!ImagePageOwnerTable.TryGetPageRange(image.Description.Data.Address, image.Description.Data.Size, out var first, out var lastExclusive))
        {
            throw SubmissionScheduler.Fatal($"The registered image is outside the guest address space: address=0x{image.Description.Data.Address:X16} size=0x{image.Description.Data.Size:X}.");
        }

        for (var page = first; page < lastExclusive; page++)
        {
            var owners = _pageOwners.Find(page);
            if (owners == null || !owners.Remove(imageIdentifier))
            {
                throw SubmissionScheduler.Fatal($"The image is missing from the page owner index: address=0x{image.Description.Data.Address:X16} page={page}.");
            }

            _leftPages.Add(page);
        }

        var start = image.Description.Data.Address;
        if (!_registeredStarts.TryGetValue(start, out var registeredAtStart))
        {
            throw SubmissionScheduler.Fatal($"The image is missing from the start address index: address=0x{start:X16}.");
        }

        if (registeredAtStart == 1) _registeredStarts.Remove(start);
        else _registeredStarts[start] = registeredAtStart - 1;

        _recencyQueue.Free(image.RecencyEntryIndex);
        var accounted = image.AccountedSize;
        if (accounted > _totalUsedMemory)
        {
            throw SubmissionScheduler.Fatal($"The image memory accounting underflows: accounted=0x{accounted:X} total=0x{_totalUsedMemory:X}.");
        }

        _totalUsedMemory -= accounted;
        image.Registered = false;
        Volatile.Write(ref _removals, _removals + 1);
        BumpStateEpoch();
        image.HeapChanged?.Invoke(image);
    }

    // Removes the image and its stencil associations; the slot is freed after the current tick, or for an image the bindless
    // heap names, after the tick in which the heap lets go of it.
    private void DeleteImage(ResourceSlotIdentifier imageIdentifier, bool discardBacking = false)
    {
        using var profileScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.ImageDelete);
        var image = _slots.TryGet(imageIdentifier);
        if (image == null || !image.Registered)
        {
            return;
        }

        if (image.Parked)
        {
            image.Parked = false;
            RemoveParked(ParkedIndexOf(imageIdentifier));
        }

        if (image.DimensionTwin is { } twin)
        {
            twin.DimensionTwin = null;
            image.DimensionTwin = null;
        }

        if (!image.DepthOwner.IsValid)
        {
            foreach (var association in StencilProxiesOf(imageIdentifier))
            {
                ReportImageLifetime(_slots[association], "delete-depth-association", deletion: true);
                // Saves the plane when the caller prepared its buffer; otherwise its bytes are lost like an evicted image's.
                ReleaseStencilProxy(association, StencilProxyFate.Delete);
            }
        }

        _stencilProxiesByDepth.Remove(imageIdentifier);

        if (image.IsGpuModified)
        {
            throw SubmissionScheduler.Fatal($"A GPU-modified image cannot be deleted before its contents are resolved: address=0x{image.Description.Data.Address:X16} size=0x{image.Description.Data.Size:X}.");
        }

        _scheduledReadbacks.Remove(imageIdentifier);
        DropReads(image);
        // A color image that took over a depth holds its HTile record without describing it (MoveHtileRegistration).
        var registration = image.MetadataRegistration;
        var metadata = image.Description.HasMetadata ? image.Description.Metadata.Range : registration?.DepthDescription.Range ?? default;
        image.MetadataRegistration = null;
        // Another size of the surface, or a depth made beside this image, goes on with the record: without it, its next bind
        // would clear what it has drawn.
        if (registration is { ImageCount: 0 } && _surfaceMetadata.TryGetValue(metadata.Address, out var registeredMetadata) &&
            ReferenceEquals(registeredMetadata, registration))
        {
            RecordMetadataEvent("remove-image-metadata", metadata.Address, metadata.Size);
            _surfaceMetadata.Remove(metadata.Address);
            NoteMetadataChange(metadata.Address);
            RefreshHtileRanges(metadata.Address);
        }

        // A replaced heap view can outlive its registration for many submissions. Under pressure return its
        // allocation to the driver once the last descriptor and GPU use have retired. The size of the cache
        // stands in for the card's budget where the driver reports none.
        discardBacking |= image.HeapChanged != null && (_nearBudget || (!_hasBudget && _totalUsedMemory >= _memoryPressureBytes));
        RemoveFromIndex(imageIdentifier);
        if (discardBacking)
            image.DiscardBackingOnRetirement();
        // A submission makes blocks reusable. Only whole draining chunks count towards the budget.
        var bytes = (long)image.Backing.AllocationSize;
        var returnsMemory = discardBacking && image.Backing.Block == null;
        // Descriptor set 1 still names a view of this image until the heap rewrites the element. A wait before that
        // can complete this tick and run its erase, and a draw recorded after it would read a destroyed view.
        if (image.HeapChanged is not null)
        {
            image.DeferredErase = () => EraseAfterCurrentTick(imageIdentifier, bytes, callerHoldsLock: false, returnsMemory);
            return;
        }

        EraseAfterCurrentTick(imageIdentifier, bytes, callerHoldsLock: true, returnsMemory);
    }

    // An open preparation can still commit the image's view after a submission advances the tick.
    private void EraseAfterCurrentTick(ResourceSlotIdentifier imageIdentifier, long bytes, bool callerHoldsLock, bool returnsMemory)
    {
        if (_scheduler.Active)
        {
            Interlocked.Add(ref _pendingDestroyBytes, bytes);
            if (returnsMemory) Interlocked.Add(ref _pendingBudgetBytes, bytes);
            _bufferCache.QueueResourceRetirement(() =>
            {
                _slots.Erase(imageIdentifier);
                BumpStateEpoch();
                if (returnsMemory) Interlocked.Add(ref _pendingBudgetBytes, -bytes);
                Interlocked.Add(ref _pendingDestroyBytes, -bytes);
            });
        }
        else if (callerHoldsLock)
        {
            _slots.Erase(imageIdentifier);
                BumpStateEpoch();
        }
        else
        {
            using var held = _lock.Hold();
            _slots.Erase(imageIdentifier);
                BumpStateEpoch();
        }
    }

    private void ReleaseImage(ResourceSlotIdentifier imageIdentifier, bool discardBacking = false)
    {
        var image = _slots[imageIdentifier];
        TraceVolumeState("release", image, ImageRequest.Refresh(image.Description, ImageRole.Texture));
        KeepStencilPlanesInProxies(imageIdentifier);
        if (image.IsGpuModified)
        {
            image.ClearGpuModified();
        }

        DeleteImage(imageIdentifier, discardBacking);
    }

    private readonly record struct ParkedImage(ResourceSlotIdentifier Image, ulong Address, ulong End, ulong Bytes);

    private static bool CanPark(CachedImage image) => !image.DepthOwner.IsValid && image.Description.Samples <= 1;

    private void ParkOrReleaseImage(ResourceSlotIdentifier imageIdentifier)
    {
        var image = _slots[imageIdentifier];
        if (image.Parked || !CanPark(image))
        {
            Interlocked.Increment(ref _parkReleases);
            ReleaseImage(imageIdentifier);
            return;
        }

        Interlocked.Increment(ref _parks);
        image.Parked = true;
        BumpStateEpoch();
        image.ParkedTick = _collectionTick;
        image.ParkedAtMilliseconds = Environment.TickCount64;
        var parked = new ParkedImage(imageIdentifier, image.Description.Data.Address, image.Description.Data.End, image.Backing.AllocationSize);
        _parked.Add(parked);
        _parkedBytes += parked.Bytes;
        _uncheckedParks++;
    }

    private int ParkedIndexOf(ResourceSlotIdentifier imageIdentifier) => _parked.FindIndex(parked => parked.Image == imageIdentifier);

    private void RemoveParked(int index)
    {
        if (index >= _parked.Count - _uncheckedParks) _uncheckedParks--;
        _parkedBytes -= _parked[index].Bytes;
        _parked.RemoveAt(index);
    }

    private bool ServesParked(CachedImage image, in ImageRequest request, bool exactFormat) =>
        HasSameBacking(image.Description, request.Description, exactFormat) && image.Description.Resources == request.Description.Resources &&
        image.Description.Type == request.Description.Type && image.Description.FirstLevel == request.Description.FirstLevel &&
        (image.Description.PixelFormat == request.Description.PixelFormat ||
            (image.SupportsViewType(request.View) && (request.Role != ImageRole.ColorTarget || !ColorTargetNeedsNewBacking(image, request))));

    private ResourceSlotIdentifier FindParkedImage(in ImageRequest request, bool exactFormat)
    {
        var found = ResourceSlotIdentifier.Invalid;
        for (var index = _parked.Count - 1; index >= 0; index--)
        {
            var parked = _parked[index];
            if (parked.Address != request.Description.Data.Address || parked.End != request.Description.Data.End ||
                _slots.TryGet(parked.Image) is not { Registered: true, Parked: true } image || !ServesParked(image, request, exactFormat))
            {
                continue;
            }

            if (image.Description.PixelFormat == request.Description.PixelFormat) return parked.Image;
            if (!found.IsValid) found = parked.Image;
        }

        return found;
    }

    private bool TryUnparkImage(in ImageRequest request, bool exactFormat, out ResourceSlotIdentifier result)
    {
        result = FindParkedImage(in request, exactFormat);
        if (!result.IsValid) return false;
        var alone = ServesAlone(in request, result);
        var image = Unpark(result);
        if (!alone) InvalidateLookups(image.Description.Data.Address, image.Description.Data.End);
        return true;
    }

    private CachedImage Unpark(ResourceSlotIdentifier imageIdentifier)
    {
        var image = _slots[imageIdentifier];
        RemoveParked(ParkedIndexOf(imageIdentifier));
        Interlocked.Increment(ref _unparks);
        image.Parked = false;
        BumpStateEpoch();
        image.LastAccessTick = _scheduler.CurrentTick;
        TouchImage(image);
        return image;
    }

    internal void ExpireParkedImagesForTest(ulong tick, long now, bool nearBudget)
    {
        using var held = _lock.Hold();
        _nearBudget = nearBudget;
        ExpireParkedImages(tick, now);
    }

    private ulong ParkedBytesAllowed => Math.Min(ParkedBytesLimit, _hasBudget ? _sampledBudget / (_nearBudget ? 12u : 6u) : _collectionStartBytes / 4);

    private void ExpireParkedImages(ulong tick, long now)
    {
        var frames = _nearBudget ? ParkedFramesNearBudget : ParkedFramesBeforeRemoval;
        while (_parked.Count != 0)
        {
            var oldest = _slots[_parked[0].Image];
            if (tick - Math.Min(tick, oldest.ParkedTick) <= frames && _parked.Count <= ParkedImageLimit && _parkedBytes <= ParkedBytesAllowed &&
                !(_nearBudget && now - oldest.ParkedAtMilliseconds >= ParkedMillisecondsNearBudget))
            {
                break;
            }

            ReleaseParked(0);
        }

        LimitParkedOverlaps();
    }

    private void LimitParkedOverlaps()
    {
        while (_uncheckedParks != 0)
        {
            var latest = _parked[^_uncheckedParks--];
            var over = 0;
            for (var index = _parked.Count - 1; index >= 0; index--)
            {
                var parked = _parked[index];
                if (parked.Address < latest.End && latest.Address < parked.End && ++over > ParkedOverlapLimit) ReleaseParked(index);
            }
        }
    }

    private void ReleaseParked(int index)
    {
        var imageIdentifier = _parked[index].Image;
        RemoveParked(index);
        Interlocked.Increment(ref _parkExpiries);
        _slots[imageIdentifier].Parked = false;
        ReleaseImage(imageIdentifier, discardBacking: _nearBudget);
    }

    // A replaced image can still occupy its slot until the last heap descriptor retires.
    internal bool HoldsHeapImage(ResourceSlotIdentifier slot, CachedImage image) =>
        (image.Registered && image.RegistrationSlot == slot && ReferenceEquals(image.RegistrationCache, this)) ||
        (TryGetImage(slot, out var current) && ReferenceEquals(current, image));

    internal void TouchHeapImage(ResourceSlotIdentifier slot, CachedImage image)
    {
        if (HoldsHeapImage(slot, image)) TouchImage(image);
    }

    private void TouchImage(CachedImage image)
    {
        image.TouchResidency();
        if (image.Registered)
        {
            if (image.MovedOutIdle && _systemMemoryImages.Add(image.RegistrationSlot))
            {
                _nextMigrationTick = 0;
            }

            // The first use in a frame keeps the frame of the use before it: an image used in each of the two frames before
            // the current one is a recurring alias (UsedThisFrameForOverlap).
            var lastUse = _recencyQueue.GetLastUseTick(image.RecencyEntryIndex);
            if (lastUse < _collectionTick)
            {
                image.PreviousUseTick = lastUse;
            }

            _recencyQueue.Touch(image.RecencyEntryIndex, _collectionTick);
        }
    }

    private void MarkMaybeCpuDirty(ResourceSlotIdentifier imageIdentifier, CachedImage image)
    {
        image.MarkMaybeCpuDirty();
        if (image.NeedsMaybeCpuHash)
        {
            image.SetMaybeCpuHash(image.HashGuestEdges());
        }

        UnwatchImage(imageIdentifier);
    }

    private void WatchImage(ResourceSlotIdentifier imageIdentifier)
    {
        using var profileScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.ImageTracking);
        var image = _slots[imageIdentifier];
        if (!image.Registered)
        {
            return;
        }

        if (image.UnwatchedLayers is { Any: true } unwatched)
        {
            WatchLayers(image, unwatched);
        }

        var imageBegin = image.WatchedRange.Address;
        var imageEnd = image.WatchedRange.End;
        if (imageBegin == image.WatchBegin && imageEnd == image.WatchEnd)
        {
            return;
        }

        if (!image.IsWatched)
        {
            image.WatchBegin = imageBegin;
            image.WatchEnd = imageEnd;
            _pages.AddWatch(imageBegin, image.WatchedRange.Size, blockReads: false);
            return;
        }

        if (imageBegin < image.WatchBegin)
        {
            WatchImageHead(imageIdentifier);
        }

        if (image.WatchEnd < imageEnd)
        {
            WatchImageTail(imageIdentifier);
        }
    }

    private void WatchImageHead(ResourceSlotIdentifier imageIdentifier)
    {
        var image = _slots[imageIdentifier];
        if (!image.Registered)
        {
            return;
        }

        var imageBegin = image.WatchedRange.Address;
        if (imageBegin == image.WatchBegin)
        {
            return;
        }

        if (!image.IsWatched || imageBegin > image.WatchBegin)
        {
            throw SubmissionScheduler.Fatal($"The image head watch range is invalid: address=0x{imageBegin:X16} watchBegin=0x{image.WatchBegin:X16} watchEnd=0x{image.WatchEnd:X16}.");
        }

        var size = image.WatchBegin - imageBegin;
        image.WatchBegin = imageBegin;
        _pages.AddWatch(imageBegin, size, blockReads: false);
    }

    private void WatchImageTail(ResourceSlotIdentifier imageIdentifier)
    {
        var image = _slots[imageIdentifier];
        if (!image.Registered)
        {
            return;
        }

        var imageEnd = image.WatchedRange.End;
        if (imageEnd == image.WatchEnd)
        {
            return;
        }

        if (!image.IsWatched || image.WatchEnd > imageEnd)
        {
            throw SubmissionScheduler.Fatal($"The image tail watch range is invalid: end=0x{imageEnd:X16} watchBegin=0x{image.WatchBegin:X16} watchEnd=0x{image.WatchEnd:X16}.");
        }

        var address = image.WatchEnd;
        var size = imageEnd - address;
        image.WatchEnd = imageEnd;
        _pages.AddWatch(address, size, blockReads: false);
    }

    private void UnwatchImage(ResourceSlotIdentifier imageIdentifier)
    {
        using var profileScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.ImageTracking);
        var image = _slots[imageIdentifier];
        if (!image.IsWatched)
        {
            return;
        }

        var address = image.WatchBegin;
        var size = image.WatchEnd - image.WatchBegin;
        image.WatchBegin = 0;
        image.WatchEnd = 0;
        if (image.UnwatchedLayers is { Any: true } unwatched)
        {
            UnwatchRemainingLayers(image, unwatched);
        }
        else if (size != 0)
        {
            _pages.RemoveWatch(address, size, blockReads: false);
        }
    }

    private void UnwatchImageHead(ResourceSlotIdentifier imageIdentifier)
    {
        var image = _slots[imageIdentifier];
        var begin = image.WatchedRange.Address;
        if (!image.IsWatched || begin < image.WatchBegin)
        {
            return;
        }

        var address = (begin + TrackerLayout.PageBytes) & ~(TrackerLayout.PageBytes - 1);
        var size = address - begin;
        image.WatchBegin = address;
        if (image.WatchBegin == image.WatchEnd)
        {
            MarkMaybeCpuDirty(imageIdentifier, image);
        }

        if (size != 0)
        {
            _pages.RemoveWatch(begin, size, blockReads: false);
        }
    }

    private void UnwatchImageTail(ResourceSlotIdentifier imageIdentifier)
    {
        var image = _slots[imageIdentifier];
        var end = image.WatchedRange.End;
        if (!image.IsWatched || image.WatchEnd < end)
        {
            return;
        }

        var address = end & ~(TrackerLayout.PageBytes - 1);
        var size = end - address;
        image.WatchEnd = address;
        if (image.WatchBegin == image.WatchEnd)
        {
            MarkMaybeCpuDirty(imageIdentifier, image);
        }

        if (size != 0)
        {
            _pages.RemoveWatch(address, size, blockReads: false);
        }
    }

    private const ulong CpuReadbackFrames = 1;
    private const ulong SmallReadbackBytes = 256;
    // Longer than the pause of a bank in a ring of per-frame banks, which writes on.
    private const ulong ReadbackRestartFrames = 3;

    // A thread of the guest reads a linear image as it lies. Of the tiled ones it reads the few texels of a result, such as the light of a captured sky.
    private static bool MayReadOnCpu(CachedImage image)
    {
        ref readonly var info = ref image.Description;
        return !info.IsTiled || (image.Uses.RenderTarget && !info.IsDepth && info.Resources is { Levels: 1, Layers: 1 } &&
            (ulong)info.Extent.Width * info.Extent.Height * info.Extent.Depth * info.BytesPerBlock <= SmallReadbackBytes);
    }

    private void ScheduleReadbackAfterCpuWrite(ResourceSlotIdentifier imageIdentifier, CachedImage image, bool cpuWritten)
    {
        if (!_readbackLinearImages || !MayReadOnCpu(image))
        {
            return;
        }

        // An image the GPU takes up again after a pause starts over like a new one: the guest must not read the bytes
        // from before the pause.
        if (cpuWritten || !image.HasReadbackWindow || _collectionTick - image.LastLinearWriteFrame > ReadbackRestartFrames)
        {
            image.ReadbackUntilFrame = _collectionTick + CpuReadbackFrames;
        }

        image.LastLinearWriteFrame = _collectionTick;

        if (image.Description.IsTiled || image.Description.Data.Size <= SmallReadbackBytes || _collectionTick <= image.ReadbackUntilFrame)
        {
            ScheduleReadback(imageIdentifier, image);
        }
    }

    private void ScheduleReadback(ResourceSlotIdentifier imageIdentifier, CachedImage image)
    {
        if (_readbackLinearImages && MayReadOnCpu(image) && !ImageDescription.IsEmptyRange(image.Description.Data) &&
            !HostLayoutTargets.Holds(image.Description.Data.Address))
        {
            if (!image.IsGpuModified)
            {
                throw SubmissionScheduler.Fatal($"An image the GPU does not own cannot be scheduled for readback: address=0x{image.Description.Data.Address:X16}.");
            }

            _scheduledReadbacks.Add(imageIdentifier);
        }
    }

    // Caller holds the lock, also shared: a query changes nothing.
    private ImageQueryResults FindImagesInRange(ulong address, ulong size, bool pageOverlap, bool includeParked = false)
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
                // Behind the first page an image that begins on another one has had its turn.
                if (image == null || (page != first && image.Description.Data.Address >> ImagePageOwnerTable.PageBits != page) ||
                    (image.Parked && !includeParked) || !image.Overlaps(address, size, pageOverlap))
                {
                    continue;
                }

                result.Add(imageIdentifier);
            }
        }

        return result;
    }

    // A CPU write on the faulting thread: true when an image page covers the range.
    bool IGuestImageStore.MarkCpuWrite(ulong address, ulong size)
    {
        GpuMemoryAccessProfile.CountImageCpuWrite();
        if (!IsValidRange(address, size))
        {
            return false;
        }

        // Readbacks still to land keep the stored pages. An evicted image owns no pages, so they hear of the
        // store before the owner checks, and outside the image lock.
        _readbackLandings.NoteGuestStore(address, size);
        var opened = OpenReadsForStore(address, size);

        // Skip the lock only when neither image pages, metadata nor recorded DCC keys can cover the write.
        if (!MayOwnPages(address, size) && !MayOverlapMetadata(address, size) && !MayHoldDccKeyFills(address, size))
        {
            return opened;
        }

        using var held = _lock.Hold();
        if (!_pageOwners.MayHaveOwners(address, size))
        {
            // Metadata can occupy a page with no image data owner.
            InvalidateMetadataForCpuWrite(address, size);
            return opened;
        }

        return InvalidateAliases(address, size) || opened;
    }

    internal bool IgnoresCpuWrites(ulong address, ulong size) =>
        _readbackLandings.Pending.Length == 0 && !MayOwnPages(address, size) && !MayOverlapMetadata(address, size) && !MayHoldDccKeyFills(address, size);

    private const ulong MaxLockFreeOwnerPages = 64;

    private bool MayOwnPages(ulong address, ulong size)
    {
        if (!ImagePageOwnerTable.TryGetPageRange(address, size, out var first, out var lastExclusive) ||
            lastExclusive - first > MaxLockFreeOwnerPages)
        {
            return true;
        }

        for (var page = first; page < lastExclusive; page++)
        {
            if (_pageOwners.Find(page) is { } owners && (owners.Blocks & ImagePageOwnerTable.BlocksOn(page, address, size)) != 0)
            {
                return true;
            }
        }

        return false;
    }

    public void InvalidateMemory(ulong address, ulong size)
    {
        GpuMemoryAccessProfile.CountImageCpuWrite();
        if (!IsValidRange(address, size))
        {
            throw SubmissionScheduler.Fatal($"The memory invalidation range is invalid: address=0x{address:X16} size=0x{size:X16}.");
        }

        _readbackLandings.NoteGuestStore(address, size);
        using var held = _lock.Hold();
        InvalidateAliases(address, size);
    }

    // A stream store the GPU thread is about to write into guest memory itself, past the write watches. No image in use holds
    // its bytes (QueryRegion), but as with any guest store the readbacks still to land keep them, one landing now finishes
    // first, and an image parked over them reads them again when it is next used.
    public void NoteStoreIntoBacking(ulong address, ulong size)
    {
        _readbackLandings.NoteGuestStore(address, size);
        if (!MayOwnPages(address, size))
        {
            return;
        }

        using var held = _lock.Hold();
        if (_parked.Count == 0)
        {
            return;
        }

        foreach (var imageIdentifier in FindImagesInRange(address, size, pageOverlap: false, includeParked: true))
        {
            if (_slots.TryGet(imageIdentifier) is { Parked: true } image && image.WatchedOverlaps(address, size))
            {
                InvalidateWrittenBytes(imageIdentifier, image, address, size);
            }
        }
    }

    private void InvalidateWrittenBytes(ResourceSlotIdentifier imageIdentifier, CachedImage image, ulong address, ulong size)
    {
        if (TryInvalidateLayers(image, address, size) || TryInvalidateLevels(image, address, size))
        {
            return;
        }

        image.InvalidateCpuWrite(address, size);
        UnwatchImage(imageIdentifier);
    }

    // A byte overlap makes an image definitely dirty; a page-only overlap unwatches an edge page
    // or makes the image maybe dirty. Returns whether any image shares a page with the range.
    private bool InvalidateAliases(ulong address, ulong size)
    {
        RecordResourceHistory("cpu-write-notification", address, size);
        if (ImageClearTrace.Enabled)
            _metadataHistory.RecordRange(CreateMetadataEvent("cpu-write-notification", address, size, guestCpuWrite: true));
        InvalidateMetadataForCpuWrite(address, size);
        var pageBegin = address & ~(TrackerLayout.PageBytes - 1);
        var pageEnd = (address + size + TrackerLayout.PageBytes - 1) & ~(TrackerLayout.PageBytes - 1);
        var covered = false;
        foreach (var imageIdentifier in FindImagesInRange(address, size, pageOverlap: true, includeParked: true))
        {
            var owner = _slots.TryGet(imageIdentifier);
            if (owner == null)
            {
                continue;
            }

            // The image shares a page with the write through its whole chain; only the levels it holds matter.
            if (!owner.WatchedOverlaps(address, size, pages: true))
            {
                continue;
            }

            covered = true;
            if (owner.WatchedOverlaps(address, size))
            {
                InvalidateWrittenBytes(imageIdentifier, owner, address, size);
                continue;
            }

            var imageBegin = owner.WatchedRange.Address;
            var imageEnd = owner.WatchedRange.End;
            if (pageEnd < imageEnd)
            {
                UnwatchImageHead(imageIdentifier);
            }
            else if (imageBegin < pageBegin)
            {
                UnwatchImageTail(imageIdentifier);
            }
            else
            {
                MarkMaybeCpuDirty(imageIdentifier, owner);
            }
        }

        return covered;
    }

    public void InvalidateMemoryFromGpu(ulong address, ulong size) => InvalidateMemoryFromGpu(address, size, publish: true);

    // A formatted shader write whose images were published when its stage was prepared: the images under it
    // lose their ownership only after its buffer took the contents of an image it starts at.
    public void InvalidateMemoryFromGpuAfterPublish(ulong address, ulong size) => InvalidateMemoryFromGpu(address, size, publish: false);

    public void InvalidateMemoryFromGpuFill(ulong address, ulong size)
    {
        if ((PartialPublishMode & PartialPublishFeatures.DenseFills) == 0 || !PartialPublish)
        {
            InvalidateMemoryFromGpu(address, size, publish: true);
            return;
        }

        using var dense = DenseWrite(address, size);
        InvalidateMemoryFromGpu(address, size, publish: true, rows: true);
    }

    void IGuestImageCache.CompleteFilledRows() => CompletePendingRows();

    private void InvalidateMemoryFromGpu(ulong address, ulong size, bool publish, bool rows = false)
    {
        if (SubmissionScheduler.ReadOnlyThread)
        {
            throw SubmissionScheduler.ReadOnlyViolation("image invalidate");
        }

        if (!IsValidRange(address, size) || (!ImageClearTrace.Enabled && !MayOwnPages(address, size)))
        {
            return;
        }

        if (publish)
        {
            PublishPartlyWrittenImages(address, size, rows: rows, dense: rows ? DenseCover(address, size) : default);
        }

        using var held = _lock.Hold();
        if (ImageClearTrace.Enabled)
            _metadataHistory.RecordRange(CreateMetadataEvent("gpu-write-notification", address, size));
        RecordResourceHistory("gpu-buffer-write-notification", address, size);
        var found = new List<ResourceSlotIdentifier>();
        foreach (var imageIdentifier in FindImagesInRange(address, size, pageOverlap: true, includeParked: true))
        {
            found.Add(imageIdentifier);
        }

        foreach (var imageIdentifier in found)
        {
            var image = _slots[imageIdentifier];
            if (!image.Overlaps(address, size) || ((!publish || rows) && image.IsGpuModified && IsPendingRows(imageIdentifier)))
            {
                continue;
            }

            if (image.IsGpuModified && IsNestedAliasWrite(image, found, address, size))
            {
                image.NoteLayersOverwritten(address, size);
                continue;
            }

            if (image.IsGpuModified)
            {
                image.ClearGpuModified();
                image.MarkBufferWritesWhole();
            }

            image.NoteBufferBytesChanged(address, size);
            image.MarkBufferModified(ranged: true);
        }
    }

    // A write over part of a GPU-modified image leaves the image's other bytes in memory: its GPU-only
    // contents move into the buffer over its range first, so its next upload, or another image over those
    // bytes, starts from them instead of stale guest memory. Buffer bytes the GPU wrote under the image
    // before it are older than its contents: a buffer write after it over part of it published it then.
    // A raw binding over the whole image leaves it GPU-modified; its bytes may be newer than the image,
    // so such an image is not published, unless a raw binding about to be written is exactly the image's
    // range. A formatted write takes the ownership of the whole images under it too, which then publish as
    // well. The buffer is obtained outside the lock; contents that cannot be copied are lost as before.
    [ThreadStatic]
    private static long _lastPublishedBytes;

    private bool IsPublishedBy(ResourceSlotIdentifier imageIdentifier, CachedImage image, ulong address, ulong size, bool wholeImages, bool exactImages) =>
        image.IsGpuModified && ReachesImage(image, address, size, wholeImages, exactImages) &&
        image.SafeToDownload && !image.RawWriteAfterGpuWrite && !HasNewerHandedOverImage(imageIdentifier, image);

    internal static bool ReachesImage(CachedImage image, ulong address, ulong size, bool wholeImages, bool exactImages)
    {
        var range = image.Description.Data;
        return image.Overlaps(address, size) &&
            (wholeImages || (exactImages && address == range.Address && size == range.Size) || address > range.Address || address + size < range.End);
    }

    private bool PublishPartlyWrittenImages(ulong address, ulong size, bool wholeImages = false, bool exactImages = false, bool rows = false,
        (ulong Begin, ulong End) dense = default, bool isRead = false, [System.Runtime.CompilerServices.CallerMemberName] string caller = "")
    {
        if (!_pageOwners.MayHaveGpuWrites(address, size) || !MayOwnPages(address, size))
        {
            return false;
        }

        var published = false;
        var publishedBytes = 0L;
        List<ResourceSlotIdentifier>? partlyWritten = null;
        using (var held = _lock.Read())
        {
            foreach (var imageIdentifier in FindImagesInRange(address, size, pageOverlap: false))
            {
                if (IsPublishedBy(imageIdentifier, _slots[imageIdentifier], address, size, wholeImages, exactImages))
                {
                    (partlyWritten ??= []).Add(imageIdentifier);
                }
            }

            // Images over the same bytes publish in the order the GPU wrote them, so the buffer ends with
            // the newest contents whichever image the owner table lists first.
            partlyWritten?.Sort((left, right) => _slots[left].GpuWriteSequence.CompareTo(_slots[right].GpuWriteSequence));
            if (SharpEmu.HLE.BranchPathCounters.Enabled)
                TraceSelection(caller, address, size, wholeImages, exactImages, partlyWritten);
        }

        foreach (var imageIdentifier in partlyWritten ?? [])
        {
            GuestSpan range;
            long written;
            using (var held = _lock.Read())
            {
                if (_slots.TryGet(imageIdentifier) is not { IsGpuModified: true } image)
                {
                    if (SharpEmu.HLE.BranchPathCounters.Enabled)
                        TracePublishRefused(caller, address, size, imageIdentifier, _slots.TryGet(imageIdentifier), "vanished or no longer GpuModified at the second lock");
                    continue;
                }

                (range, written) = (image.Description.Data, image.GpuWriteSequence);
            }

            var partial = address > range.Address || address + size < range.Address + range.Size;
            if (rows && partial && PrefersRowsUnderDenseWrite(range, dense) && TryPublishRows(imageIdentifier, address, size, dense))
            {
                published = true;
                continue;
            }

            if (dense.End > dense.Begin && TryPublishOutsideDenseWrite(imageIdentifier, range, dense))
            {
                published = true;
                continue;
            }

            if (rows && partial && TryPublishRows(imageIdentifier, address, size, dense, isRead))
            {
                published = true;
                continue;
            }

            if (SharpEmu.HLE.BranchPathCounters.Enabled)
                GuestBufferCache.LastWriteBackRefusal = null;
            if (_bufferCache.ObtainBufferForImageWriteBack(range.Address, range.Size, written) is not { } buffer)
            {
                if (SharpEmu.HLE.BranchPathCounters.Enabled)
                {
                    using var traced = _lock.Hold();
                    TracePublishRefused(caller, address, size, imageIdentifier, _slots.TryGet(imageIdentifier),
                        "ObtainBufferForImageWriteBack returned null: " + (GuestBufferCache.LastWriteBackRefusal ?? "unknown"));
                }

                continue;
            }

            using (var held = _lock.Hold())
            {
                if (SharpEmu.HLE.BranchPathCounters.Enabled)
                    _downloadRefusal = null;
                // The buffer was obtained outside the lock, which can land held writes and run completed work:
                // the image must still be safe to download and the newest owner of its bytes.
                if (_slots.TryGet(imageIdentifier) is { IsGpuModified: true, SafeToDownload: true, RawWriteAfterGpuWrite: false } image &&
                    !HasNewerHandedOverImage(imageIdentifier, image) && TryDownloadImageToBuffer(image, buffer))
                {
                    image.ClearGpuModified();
                    MarkOlderOverlappingImagesOverwritten(imageIdentifier, image);
                    published = true;
                    publishedBytes += (long)range.Size;
                }
                else if (SharpEmu.HLE.BranchPathCounters.Enabled)
                {
                    var current = _slots.TryGet(imageIdentifier);
                    TracePublishRefused(caller, address, size, imageIdentifier, current,
                        RecheckRefusal(current, current != null && HasNewerHandedOverImage(imageIdentifier, current)));
                }
            }
        }

        _lastPublishedBytes = publishedBytes;
        return published;
    }

    private void NoteBytesChangedUnderOtherImages(CachedImage image, ulong address, ulong size)
    {
        foreach (var otherIdentifier in FindImagesInRange(address, size, pageOverlap: false, includeParked: true))
        {
            if (_slots.TryGet(otherIdentifier) is { } other && !ReferenceEquals(other, image))
            {
                other.NoteBufferBytesChanged(address, size);
                other.NoteLayersOverwritten(address, size);
            }
        }
    }

    // A newer GPU-written image over the same memory that has already handed its bytes to the buffer (or lost
    // them to a CPU write): publishing this older image would put its stale contents over them. Newer images
    // that still hold their bytes publish after this one, oldest first. The caller holds the lock.
    private bool HasNewerHandedOverImage(ResourceSlotIdentifier imageIdentifier, CachedImage image)
    {
        var range = image.Description.Data;
        foreach (var otherIdentifier in FindImagesInRange(range.Address, range.Size, pageOverlap: false))
        {
            if (otherIdentifier != imageIdentifier && _slots.TryGet(otherIdentifier) is { IsGpuModified: false } other &&
                other.DepthOwner != imageIdentifier && other.GpuWriteSequence > image.GpuWriteSequence && other.Overlaps(range.Address, range.Size))
            {
                return true;
            }
        }

        return false;
    }

    // After a publish the buffer holds this image's bytes over its whole range; an older GPU-written image
    // over the same memory must not publish its contents over them later. The caller holds the lock.
    private void MarkOlderOverlappingImagesOverwritten(ResourceSlotIdentifier imageIdentifier, CachedImage image)
    {
        var range = image.Description.Data;
        foreach (var otherIdentifier in FindImagesInRange(range.Address, range.Size, pageOverlap: false))
        {
            if (otherIdentifier != imageIdentifier && _slots.TryGet(otherIdentifier) is { IsGpuModified: true } other &&
                other.GpuWriteSequence < image.GpuWriteSequence && other.Overlaps(range.Address, range.Size))
            {
                other.MarkRawWriteAfterGpuWrite();
            }
        }
    }

    // A raw binding that covers only part of a GPU-modified image names memory the guest gave to a buffer.
    // Before the shader writes it, the image's contents move into the buffer, so no later publish of the
    // image can put them over the shader's bytes. A binding that covers an image whole may be a window
    // that never writes there; the image keeps its bytes. A binding of exactly the image's range names the
    // image and publishes it as well.
    public void PublishImagesUnderRawWrite(ulong address, ulong size)
    {
        PublishStaleHtiles(address, size);
        if (IsValidRange(address, size))
        {
            if (PublishPartlyWrittenImages(address, size, exactImages: true) && SharpEmu.HLE.BranchPathCounters.Enabled)
            {
                SharpEmu.HLE.BranchPathCounters.Add(SharpEmu.HLE.BranchPathCounters.Path.RawWritePublishes);
            }
        }
    }

    // A raw binding the shader only reads has the same need: the shader reads the image's bytes from the
    // buffer, so a binding over part of a GPU-modified image, or exactly its range, takes its GPU contents
    // first. A window covering the image whole and more (a heap binding) does not prove it reads the image,
    // and publishing it would download the image every frame. A read of a small part takes the rows it covers, and
    // the image keeps its contents: a title can place a buffer in the memory of a large target it is done with.
    public void PublishImagesUnderRawRead(ulong address, ulong size)
    {
        PublishStaleHtiles(address, size);
        if (IsValidRange(address, size))
        {
            if (PublishPartlyWrittenImages(address, size, exactImages: true, rows: (PartialPublishMode & PartialPublishFeatures.RawReads) != 0, isRead: true) &&
                SharpEmu.HLE.BranchPathCounters.Enabled)
            {
                SharpEmu.HLE.BranchPathCounters.Add(SharpEmu.HLE.BranchPathCounters.Path.RawReadPublishes);
                SharpEmu.HLE.BranchPathCounters.Add(SharpEmu.HLE.BranchPathCounters.Path.RawReadPublishBytes, _lastPublishedBytes);
            }
        }
    }

    // A formatted binding takes the ownership of every image under it once its buffer is obtained, while its
    // shader may write only part of the window. The images it covers whole move their contents into the
    // buffer first as well, so the bytes the shader leaves keep them.
    public void PublishImagesUnderFormattedWrite(ulong address, ulong size, bool computeStage = false)
    {
        PublishStaleHtiles(address, size);
        if (IsValidRange(address, size))
        {
            PublishPartlyWrittenImages(address, size, wholeImages: true, rows: computeStage && PartialPublish, dense: DenseCover(address, size));
        }
    }

    public void PublishImagesUnderRead(ulong address, ulong size)
    {
        PublishStaleHtiles(address, size);
        if (IsValidRange(address, size))
        {
            PublishPartlyWrittenImages(address, size, wholeImages: true);
        }
    }

    // A GPU-modified image owns its bytes; a raw binding can overlap it without writing there.
    public void InvalidateMemoryCopiesFromGpu(ulong address, ulong size)
    {
        if (!IsValidRange(address, size) || (!ImageClearTrace.Enabled && !MayOwnPages(address, size)))
        {
            return;
        }

        using var held = _lock.Hold();
        RecordResourceHistory("gpu-buffer-write-notification", address, size);
        foreach (var imageIdentifier in FindImagesInRange(address, size, pageOverlap: true, includeParked: true))
        {
            var image = _slots[imageIdentifier];
            if (!image.Overlaps(address, size))
            {
                continue;
            }

            // A stencil plane too: its depth hands the plane over when it lets go of it, by then behind this write.
            if (image.IsGpuModified)
            {
                image.MarkRawWriteAfterGpuWrite();
                image.NoteLayersOverwritten(address, size);
                continue;
            }

            if (image.DepthOwner.IsValid)
            {
                continue;
            }

            image.NoteBufferBytesChanged(address, size);
            image.MarkBufferModified(ranged: true);
        }
    }

    // A device-address store the write scan reported: the scan names 16 KiB pages, so it cannot tell a store into an image from
    // one into a neighbour on the same page. Images that copy memory take the new bytes on their next use; a GPU-modified image
    // (a render target, a 1x1 exposure or luminance target) keeps its contents, as before device-address writes were reported.
    public void InvalidateMemoryCopiesFromDeviceWrite(ulong address, ulong size)
    {
        if (!IsValidRange(address, size))
        {
            return;
        }

        using var held = _lock.Hold();
        RecordResourceHistory("device-address-write-notification", address, size);
        foreach (var imageIdentifier in FindImagesInRange(address, size, pageOverlap: true, includeParked: true))
        {
            var image = _slots[imageIdentifier];
            if (image.DepthOwner.IsValid || !image.Overlaps(address, size))
            {
                continue;
            }

            if (image.IsGpuModified)
            {
                image.NoteLayersOverwritten(address, size);
                continue;
            }

            image.MarkBufferWritesWhole();
            image.NoteBufferBytesChanged(address, size);
            image.MarkBufferModified(ranged: true);
        }
    }

    // A write proven to cover every byte of the range (a compute fill or copy) is newer than the GPU writes of the images entirely
    // inside the range, so they take its bytes on their next use, though a raw binding alone leaves a GPU-written image its
    // contents. Images the range covers in part are left to the raw binding's rule, which publishes them before the write.
    public void TakeImagesInsideWholeWrite(ulong address, ulong size)
    {
        if (!IsValidRange(address, size))
        {
            return;
        }

        using var held = _lock.Hold();
        RecordResourceHistory("gpu-whole-write-notification", address, size);
        foreach (var imageIdentifier in FindImagesInRange(address, size, pageOverlap: false, includeParked: true))
        {
            var image = _slots[imageIdentifier];
            if (image.DepthOwner.IsValid || !IsInside(image.Description.Data, address, size))
            {
                continue;
            }

            image.ClearGpuModified();
            image.MarkBufferModified();
        }
    }

    // Whether a whole write over the range would take the contents of a GPU-written image: a worker leaves such a write to
    // the serial path.
    public bool WouldTakeGpuImagesInsideWholeWrite(ulong address, ulong size)
    {
        if (!IsValidRange(address, size))
        {
            return false;
        }

        using var held = _lock.Read();
        foreach (var imageIdentifier in FindImagesInRange(address, size, pageOverlap: false, includeParked: true))
        {
            if (_slots.TryGet(imageIdentifier) is { IsGpuModified: true } image && !image.DepthOwner.IsValid &&
                IsInside(image.Description.Data, address, size))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsInside(GuestSpan range, ulong address, ulong size) =>
        range.Address >= address && range.Address - address <= size && range.Size <= size - (range.Address - address);

    private bool IsNestedAliasWrite(CachedImage image, List<ResourceSlotIdentifier> found, ulong address, ulong size)
    {
        var outer = image.Description.Data;
        foreach (var otherIdentifier in found)
        {
            var other = _slots[otherIdentifier];
            if (ReferenceEquals(other, image))
            {
                continue;
            }

            var inner = other.Description.Data;
            if (inner.Size < outer.Size && inner.Address >= outer.Address && inner.Address + inner.Size <= outer.Address + outer.Size &&
                address >= inner.Address && address + size <= inner.Address + inner.Size)
            {
                return true;
            }
        }

        return false;
    }

    public ImageRegionInfo QueryRegion(ulong address, ulong size)
    {
        GpuMemoryAccessProfile.CountImageQuery(gpuDirtyOnly: false);
        if (!IsValidRange(address, size) || !MayOwnPages(address, size))
        {
            return default;
        }

        using var held = _lock.Read();
        var imagePages = false;
        var imageBytes = false;
        var gpuImageBytes = false;
        foreach (var imageIdentifier in FindImagesInRange(address, size, pageOverlap: true))
        {
            var image = _slots[imageIdentifier];
            imagePages = true;
            imageBytes |= image.Overlaps(address, size);
            gpuImageBytes |= !image.DepthOwner.IsValid && image.GpuOverlaps(address, size);
        }

        return new ImageRegionInfo(imagePages, imageBytes, gpuImageBytes);
    }

    // Only byte overlap with a GPU-owned image can make a clean backing read unsafe.
    public bool HasGpuModifiedImageBytes(ulong address, ulong size)
    {
        GpuMemoryAccessProfile.CountImageQuery(gpuDirtyOnly: true);
        if (!IsValidRange(address, size) || !_pageOwners.MayHaveOwners(address, size) || !MayOwnPages(address, size)) return false;

        using var held = _lock.Read();
        if (!ImagePageOwnerTable.TryGetPageRange(address, size, out var first, out var lastExclusive)) return false;
        for (var page = first; page < lastExclusive; page++)
        {
            var owners = _pageOwners.Find(page);
            if (owners is null) continue;
            for (var ownerIndex = 0; ownerIndex < owners.Count; ownerIndex++)
            {
                var image = _slots.TryGet(owners[ownerIndex]);
                if (image is not null && !image.DepthOwner.IsValid && image.GpuOverlaps(address, size)) return true;
            }
        }
        return false;
    }

    public bool AwaitsGuestWrites(ulong address, ulong size) =>
        Array.Exists(_readbackLandings.Pending, landing => landing.Overlaps(address, size));

    bool IGuestImageStore.IsRangeUncached(ulong address, ulong size)
    {
        using var held = _lock.Hold();
        return !MayOverlapMetadata(address, size) &&
            FindImagesInRange(address, size, pageOverlap: false, includeParked: true).Count == 0;
    }

    // The guest unmapped the range: drop its metadata and every image in it without a readback. A sparse array that still has
    // other layers mapped stays, and only the layers in the range are read again.
    void IGuestImageStore.Unregister(ulong address, ulong size)
    {
        if (!IsValidRange(address, size))
        {
            throw SubmissionScheduler.Fatal($"The unmap range is invalid: address=0x{address:X16} size=0x{size:X16}.");
        }

        using var held = _lock.Hold();
        if (ImageClearTrace.Enabled)
            _metadataHistory.RecordRange(CreateMetadataEvent("unmap", address, size));
        RecordResourceHistory("unmap", address, size);
        Interlocked.Increment(ref _unmapGeneration);
        var end = address + size;
        var stale = new List<ulong>();
        foreach (var metadataAddress in _surfaceMetadata.Keys)
        {
            if (metadataAddress >= address && metadataAddress < end)
            {
                stale.Add(metadataAddress);
            }
        }

        foreach (var metadataAddress in stale)
        {
            _surfaceMetadata.Remove(metadataAddress);
            NoteMetadataChange(metadataAddress);
        }

        if (stale.Count != 0)
        {
            RebuildHtileRanges();
        }

        _dccKeyFills.Forget(address, size);
        ForgetMaskedHtileDepthClears(address, size);
        foreach (var imageIdentifier in FindImagesInRange(address, size, pageOverlap: false, includeParked: true))
        {
            var owner = _slots.TryGet(imageIdentifier);
            if (owner == null || TryKeepOtherLayers(owner, address, size))
            {
                continue;
            }

            if (owner.IsGpuModified)
            {
                owner.ClearGpuModified();
            }

            DeleteImage(imageIdentifier);
        }
    }
}
