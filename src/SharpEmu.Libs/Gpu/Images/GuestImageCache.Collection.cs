// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Buffers;

namespace SharpEmu.Libs.Gpu.Images;

// Garbage collection by recency and memory pressure, and the scheduled readback flush.
public sealed partial class GuestImageCache
{
    public void RunGarbageCollector() => RunGarbageCollector(endsFrame: true);

    // Image ages are counted in frames. Collection also runs after guest submissions, so memory
    // pressure is relieved during long stretches without a flip, but only a frame advances the
    // age: a title submits dozens of command buffers per frame, and counting those made every
    // texture it samples once per frame look stale, so it was deleted and uploaded again.
    public void RunGarbageCollector(bool endsFrame)
    {
        RunLockedGarbageCollector(endsFrame);
        if (ReleasePendingStencilPlanes())
        {
            // The deferred depths no longer hold unsaved planes. The pass resumes the scan that deferred them, so the
            // budget's scan throttle (ShouldScanImages), which already let that scan run, does not hold it back.
            RunLockedGarbageCollector(endsFrame: false, resumesScan: true);
        }
    }

    private void RunLockedGarbageCollector(bool endsFrame, bool resumesScan = false)
    {
        using var held = _lock.Hold();
        var tick = endsFrame ? _collectionTick++ : _collectionTick;
        if (endsFrame && SharpEmu.Libs.VideoOut.RenderPhaseProfile.Enabled && tick % 300 == 0)
            ReportImageMemory("collection", true, tick);
        if (endsFrame) TrimExpiredPools(Environment.TickCount64);
        ExpireParkedImages(tick, Environment.TickCount64);
        if (endsFrame)
        {
            ManageDeviceMemory(tick);
        }

        if (!resumesScan && (_device.Residency is not null || _device.DxgiBudget is not null ||
             (_device.MemoryBudgetSupported && _device.LocalBudgetHeap != uint.MaxValue))
            && !ShouldScanImages(tick, endsFrame))
            return;
        if ((FollowsBudget && _roomShortfall == 0) || _totalUsedMemory < _collectionStartBytes)
        {
            return;
        }

        Collect(tick, allowAggressive: false);
        if (_totalUsedMemory >= _criticalMemoryBytes)
        {
            Collect(tick, allowAggressive: true);
        }
    }

    private bool FollowsBudget => _hasBudget && _keepsWithRoom;

    private void Collect(ulong tick, bool allowAggressive)
    {
        var followsBudget = FollowsBudget;
        var pressured = _totalUsedMemory >= _memoryPressureBytes;
        var aggressive = allowAggressive && _totalUsedMemory >= _criticalMemoryBytes;
        var profile = SharpEmu.Libs.VideoOut.RenderPhaseProfile.Enabled;
        var age = aggressive ? 160UL : pressured ? 80UL : 16UL;
        if (tick < age && !pressured && !aggressive)
        {
            return;
        }

        age = Math.Min(age, tick);
        var deletions = aggressive ? 40 : pressured ? 20 : 10;
        var candidates = new List<ResourceSlotIdentifier>(deletions);
        // Deleting a depth image also deletes its stencil association, so the recency walk ends first.
        _recencyQueue.CollectNextAtOrBeforeTick(tick - age, deletions, candidates);
        foreach (var imageIdentifier in candidates)
        {
            if (deletions == 0 || _totalUsedMemory < _collectionStartBytes || (followsBudget && _roomShortfall == 0))
            {
                break;
            }

            deletions--;
            if (profile) _collectionCandidates++;
            var owner = _slots.TryGet(imageIdentifier);
            // The heap retains the backing until its last descriptor changes. Collection would only force a reupload.
            if (owner == null || !owner.Registered || owner.DepthOwner.IsValid || owner.HeapChanged != null)
            {
                if (profile && owner?.DepthOwner.IsValid == true) _collectionAssociations++;
                continue;
            }

            // Its planes reach guest memory outside the lock first (the buffer cache cannot be entered here);
            // the next pass evicts it.
            if (owner.Description.HasStencil && HasUnsavedStencilPlane(imageIdentifier))
            {
                _pendingStencilReleases.Add(imageIdentifier);
                continue;
            }

            if (owner.IsGpuModified)
            {
                if (owner.IsMaybeCpuDirty)
                {
                    if (owner.NeedsMaybeCpuHash)
                        continue;
                    _ = owner.ResolveMaybeCpuHash(owner.HashGuestEdges());
                }

                // What the GPU wrote into the levels that no guest write reached is only here. It goes when memory runs out.
                if (owner.KeptLevelBytes != 0 && !aggressive)
                {
                    if (profile) _collectionTiledRetentions++;
                    continue;
                }

                var safe = CanReadBack(owner);
                // After a raw write the contents are not written back, but pressure frees the image as it frees a readable one.
                var superseded = owner.SafeToDownload && owner.RawWriteAfterGpuWrite;
                // A dirty buffer overlap does not prove that it replaces the image contents.
                if (!safe && !superseded && owner.SafeToDownload)
                {
                    if (profile) _collectionBufferOverlapRetentions++;
                    continue;
                }
                if ((safe || superseded) && owner.Description.IsTiled)
                {
                    if (profile) _collectionTiledRetentions++;
                    continue;
                }

                if ((safe || superseded) && !pressured)
                {
                    if (profile) _collectionUnpressuredRetentions++;
                    continue;
                }

                if (safe && !TryDownloadToGuest(imageIdentifier))
                {
                    if (profile) _collectionReadbackFailures++;
                    continue;
                }

                ReportImageLifetime(owner, safe ? "collect-readback-queued" : "collect-unreadable-gpu", deletion: true);
                owner.ClearGpuModified();
            }
            else
            {
                ReportImageLifetime(owner, "collect-no-gpu-ownership", deletion: true);
            }

            // An image in a shared allocation leaves only a hole there.
            if (owner.Backing.Block == null) _roomShortfall -= Math.Min(_roomShortfall, owner.Backing.AllocationSize);
            DeleteImage(imageIdentifier, discardBacking: followsBudget);
            if (profile) _collectionDeletions++;
            if (_totalUsedMemory < _criticalMemoryBytes && aggressive)
            {
                deletions >>= 2;
                aggressive = false;
            }

            if (_totalUsedMemory < _memoryPressureBytes && pressured)
            {
                deletions >>= 1;
                pressured = false;
            }
        }
    }

    // Publishes every scheduled linear GPU-written image to guest memory. An image that cannot be published now stays
    // scheduled for the next flush; only one that is gone or no longer GPU-owned leaves the list unpublished.
    // False when none was scheduled.
    public bool FlushScheduledReadbacks()
    {
        using var held = _lock.Hold();
        if (_scheduledReadbacks.Count == 0)
        {
            return false;
        }

        _retainedReadbacks.Clear();
        foreach (var imageIdentifier in _scheduledReadbacks)
        {
            if (!TryPublishScheduledReadback(imageIdentifier, out var retry) && retry)
            {
                _retainedReadbacks.Add(imageIdentifier);
            }
        }

        _scheduledReadbacks.Clear();
        _scheduledReadbacks.UnionWith(_retainedReadbacks);
        return true;
    }

    private readonly List<ResourceSlotIdentifier> _retainedReadbacks = new();

    // Caller holds the lock. retry: the image still holds GPU contents the guest has not seen.
    private bool TryPublishScheduledReadback(ResourceSlotIdentifier imageIdentifier, out bool retry)
    {
        retry = false;
        var owner = _slots.TryGet(imageIdentifier);
        if (owner is not { Registered: true, IsGpuModified: true } || HostLayoutTargets.Holds(owner.Description.Data.Address))
        {
            return false;
        }

        // A guest store beside the image on one of its edge pages leaves it maybe dirty: its edge hash says whether
        // its own bytes changed, as collection resolves it.
        if (owner.IsMaybeCpuDirty && !owner.NeedsMaybeCpuHash)
        {
            _ = owner.ResolveMaybeCpuHash(owner.HashGuestEdges());
        }

        if (!TryDownloadToGuest(imageIdentifier))
        {
            retry = true;
            return false;
        }

        ReportLinearReadback(owner);
        return true;
    }

    // The image's contents move to a replacement that becomes their newer writer, so a readback of the image queued
    // after that would be superseded: the publication it still owes runs first.
    private void PublishScheduledReadbackBeforeReplacement(ResourceSlotIdentifier imageIdentifier)
    {
        if (_scheduledReadbacks.Remove(imageIdentifier))
        {
            _ = TryPublishScheduledReadback(imageIdentifier, out _);
        }
    }

    private const int MaxReportedLinearReadbacks = 16;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<ulong, byte> ReportedLinearReadbacks = new();

    private static void ReportLinearReadback(CachedImage image)
    {
        var description = image.Description;
        if (ReportedLinearReadbacks.Count >= MaxReportedLinearReadbacks || !ReportedLinearReadbacks.TryAdd(description.Data.Address, 0))
        {
            return;
        }

        Console.Error.WriteLine(
            $"[GPU][INFO] {(description.IsTiled ? "tiled" : "linear")} image readback address=0x{description.Data.Address:X16} bytes=0x{description.Data.Size:X} " +
            $"extent={description.Extent.Width}x{description.Extent.Height}x{description.Extent.Depth} layers={description.Resources.Layers} " +
            $"levels={description.Resources.Levels} format={description.PixelFormat} guest_format={description.GuestFormat} render_target={image.Uses.RenderTarget}");
    }

    private long _pendingDestroyBytes;

    private long _destroyedImageReclaims;

    public void NoteDestroyedImageReclaim() => Interlocked.Increment(ref _destroyedImageReclaims);

    // The bytes a reclaim behind a submission could not free: slices cut ahead of the stream still name those images.
    private ulong _unreclaimedBytes;

    private ulong PendingDestroyBytes => (ulong)Math.Max(0, Volatile.Read(ref _pendingDestroyBytes));

    // They do not ask for another reclaim, or every draw until those slices join would submit and wait for the GPU.
    public void NoteUnreclaimedImages() => _unreclaimedBytes = PendingDestroyBytes;

    public bool HoldsManyDestroyedImages
    {
        get
        {
            var pending = PendingDestroyBytes;
            _unreclaimedBytes = Math.Min(_unreclaimedBytes, pending);
            return pending - _unreclaimedBytes >= (_nearBudget ? Math.Min(256 * MiB, _memoryPressureBytes) : _memoryPressureBytes);
        }
    }

    // Test seams: thresholds, the recency order and the private state the tests inspect.
    internal bool HasRoomForTest
    {
        get
        {
            var (budget, usage) = SelectBudget(_device.ReadLocalBudget(), _device.DxgiBudget?.Read() ?? default);
            return HasRoom(budget, usage);
        }
    }

    internal void CollectForBudgetForTest(ulong shortfall, ulong tick)
    {
        using var held = _lock.Hold();
        (_hasBudget, _roomShortfall) = (true, shortfall);
        Collect(tick, allowAggressive: true);
    }

    internal void SetCollectionThresholds(ulong trigger, ulong pressure, ulong critical, ulong tick, bool keepsWithRoom = false)
    {
        _collectionStartBytes = trigger;
        _memoryPressureBytes = pressure;
        _criticalMemoryBytes = critical;
        _collectionTick = tick;
        _keepsWithRoom = keepsWithRoom;
    }

    internal void ResetRecency(ReadOnlySpan<ResourceSlotIdentifier> oldest, ulong tick)
    {
        var live = new List<ResourceSlotIdentifier>();
        _recencyQueue = new RecencyQueue<ResourceSlotIdentifier>();
        _slots.ForEach((imageIdentifier, image) =>
        {
            if (image.Registered)
            {
                image.LastAccessTick = _scheduler.CurrentTick;
                live.Add(imageIdentifier);
            }
        });
        foreach (var imageIdentifier in oldest)
        {
            var owner = _slots.TryGet(imageIdentifier);
            if (owner != null && owner.Registered)
            {
                owner.LastAccessTick = 0;
                owner.RecencyEntryIndex = _recencyQueue.Insert(imageIdentifier, 0);
            }
        }

        foreach (var imageIdentifier in live)
        {
            if (oldest.IndexOf(imageIdentifier) < 0)
            {
                _slots[imageIdentifier].RecencyEntryIndex = _recencyQueue.Insert(imageIdentifier, tick);
            }
        }
    }

    internal bool Contains(ResourceSlotIdentifier imageIdentifier) => _slots.TryGet(imageIdentifier) is { Registered: true };

    internal CachedImage? Owner(ResourceSlotIdentifier imageIdentifier) => _slots.TryGet(imageIdentifier);

    internal bool IsReadbackScheduled(ResourceSlotIdentifier imageIdentifier) => _scheduledReadbacks.Contains(imageIdentifier);

    internal int NullImageCount => _nullImages.Count;

    internal void SetLinearReadback(bool enabled) => _readbackLinearImages = enabled;

    // Runs inside a readback's landing once it has decided which pages to write, before it writes them.
    internal Action? LandingDecidedForTest { get; set; }

    internal List<ResourceSlotIdentifier> FindImagesInRangeForTest(ulong address, ulong size, bool pageOverlap)
    {
        using var held = _lock.Hold();
        var result = new List<ResourceSlotIdentifier>();
        foreach (var imageIdentifier in FindImagesInRange(address, size, pageOverlap)) result.Add(imageIdentifier);
        return result;
    }

    internal int PageOwnerCount(ulong address)
    {
        using var held = _lock.Hold();
        return _pageOwners.Find(address >> ImagePageOwnerTable.PageBits)?.Count ?? 0;
    }

    internal int OwnedPageCount(ulong address, ulong size, ResourceSlotIdentifier imageIdentifier)
    {
        using var held = _lock.Hold();
        if (!ImagePageOwnerTable.TryGetPageRange(address, size, out var first, out var lastExclusive))
        {
            return 0;
        }

        var count = 0;
        for (var page = first; page < lastExclusive; page++)
        {
            count += _pageOwners.Find(page)?.Contains(imageIdentifier) == true ? 1 : 0;
        }

        return count;
    }

    internal void AddPageOwner(ulong address, ResourceSlotIdentifier imageIdentifier)
    {
        using var held = _lock.Hold();
        var page = address >> ImagePageOwnerTable.PageBits;
        InvalidateLookups(page << ImagePageOwnerTable.PageBits, (page + 1) << ImagePageOwnerTable.PageBits);
        _pageOwners.GetOrCreate(page).Add(imageIdentifier);
    }

    internal bool RemovePageOwner(ulong address, ResourceSlotIdentifier imageIdentifier)
    {
        using var held = _lock.Hold();
        var page = address >> ImagePageOwnerTable.PageBits;
        InvalidateLookups(page << ImagePageOwnerTable.PageBits, (page + 1) << ImagePageOwnerTable.PageBits);
        return _pageOwners.Find(page)?.Remove(imageIdentifier) == true;
    }

    internal uint QueryEpoch
    {
        get
        {
            using var held = _lock.Hold();
            return _queryEpoch;
        }
        set
        {
            using var held = _lock.Hold();
            _queryEpoch = value;
        }
    }

    internal ResourceSlotIdentifier InsertImageForTest(in ImageDescription description)
    {
        using var held = _lock.Hold();
        return InsertImage(description);
    }

    internal void DeleteImageForTest(ResourceSlotIdentifier imageIdentifier)
    {
        _preparedStencilBuffers = PrepareOwnedStencilBuffers(imageIdentifier);
        try
        {
            using var held = _lock.Hold();
            DeleteImage(imageIdentifier);
        }
        finally
        {
            _preparedStencilBuffers = null;
        }
    }

    internal void ScheduleReadbackForTest(ResourceSlotIdentifier imageIdentifier)
    {
        using var held = _lock.Hold();
        ScheduleReadback(imageIdentifier, _slots[imageIdentifier]);
    }

    internal void AssociateStencilForTest(ResourceSlotIdentifier depth, HLE.GpuMemory.GuestSpan stencil)
    {
        _preparedStencilBuffers = PrepareStencilBuffers(depth, stencil);
        try
        {
            using var held = _lock.Hold();
            AssociateStencilRange(depth, stencil);
        }
        finally
        {
            _preparedStencilBuffers = null;
        }
    }

    internal bool TryDownloadForTest(ResourceSlotIdentifier imageIdentifier) => TryDownloadToGuest(imageIdentifier);

    internal GpuTiler TilerForTest => _tiler;

    internal void RegisterHtileMetadataForTest(ulong address)
    {
        using var held = _lock.Hold();
        IncludeMetadataWriteRange(address, 1);
        if (!_surfaceMetadata.TryGetValue(address, out var metadata))
        {
            metadata = new SurfaceMetadata();
            _surfaceMetadata.Add(address, metadata);
        }

        metadata.Kind = SurfaceMetadataKind.HTile;
        metadata.ClearMask = 0;
        RebuildHtileRanges();
    }

    internal void RegisterDccMetadataForTest(ulong address, ulong size)
    {
        using var held = _lock.Hold();
        IncludeMetadataWriteRange(address, size);
        _surfaceMetadata[address] = new SurfaceMetadata { Kind = SurfaceMetadataKind.Dcc, Size = size };
    }

    internal RegionLockScope HoldLockForTest() => new(_lock);

    internal readonly struct RegionLockScope : IDisposable
    {
        private readonly HLE.GpuMemory.SpinReadWriteLock _lock;

        public RegionLockScope(HLE.GpuMemory.SpinReadWriteLock cacheLock)
        {
            _lock = cacheLock;
            cacheLock.EnterWrite();
        }

        public void Dispose() => _lock.ExitWrite();
    }
}
