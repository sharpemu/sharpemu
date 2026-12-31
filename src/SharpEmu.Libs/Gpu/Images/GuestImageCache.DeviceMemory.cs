// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Buffers;
using Silk.NET.Vulkan;

namespace SharpEmu.Libs.Gpu.Images;

public sealed partial class GuestImageCache
{
    private const ulong BudgetQueryInterval = 30;
    private const long MigrationHeadroomBytes = 1024 * (long)MiB;
    private const ulong MigrationBytesPerFrame = 128 * MiB;
    private const ulong MigrationDelayFrames = 4;
    private const ulong MigrationRetryFrames = 30;
    private const int MaxDeviceMemoryReports = 24;
    private const ulong IdleTargetFrames = 30;
    private const ulong IdleTargetFramesWithoutShortage = 600;
    private const ulong IdleTargetBytesPerFrame = 256 * MiB;

    private enum MigrationOutcome
    {
        Done,
        Progress,
        Waiting,
        Blocked,
    }

    private readonly HashSet<ResourceSlotIdentifier> _systemMemoryImages = new();
    private long _observedExhaustions;
    private bool _reportedExhaustion;
    private ulong _nextMigrationTick;
    private int _deviceMemoryReports;
    private ulong _migratedImages;
    private ulong _migratedBytes;
    private ulong _nextBudgetQueryTick;
    private bool _haveBudget;
    private ulong _budgetUsage;
    private ulong _budget;
    private ulong _migratedSinceBudget;
    private ulong _idleTargetShortfall;
    private ulong _idleTargetFrames = IdleTargetFrames;
    private ulong _movedOutBytes;
    private StagedMove? _stagedMove;
    internal ulong StagedMoveBytes = 32 * MiB;

    private sealed class StagedMove(ResourceSlotIdentifier slot, CachedImage image, CachedImage replacement, ulong lastUse)
    {
        internal readonly ResourceSlotIdentifier Slot = slot;
        internal readonly CachedImage Image = image;
        internal readonly CachedImage Replacement = replacement;
        internal readonly ulong LastUse = lastUse;
        internal readonly ulong LastWrite = image.GpuWriteTick;
        internal readonly int Generation = image.BackingGeneration;
        internal readonly ulong Size = image.Backing.AllocationSize;
        internal ImageAccessState State = image.Backing.State;
        internal uint Row;
    }

    public int SystemMemoryImageCount => _systemMemoryImages.Count;

    // The bindless heap that sets CachedImage.HeapChanged on the images it holds; set while it exists (render thread).
    internal IHeapBackingMoves? HeapBackingMoves;

    private void ManageDeviceMemory(ulong tick)
    {
        ContinueStagedMove();
        MoveIdleTargetsOut(tick);
        var exhaustions = _device.DeviceLocalExhaustions;
        if (exhaustions != _observedExhaustions)
        {
            _observedExhaustions = exhaustions;
            RefreshBudget(tick, force: true);
            if (!_reportedExhaustion)
            {
                _reportedExhaustion = true;
                ReportImageMemory("device-local-exhausted", includeLargest: true);
            }

            _nextMigrationTick = tick + MigrationDelayFrames;
            return;
        }

        if (_systemMemoryImages.Count == 0 || tick < _nextMigrationTick)
        {
            return;
        }

        RefreshBudget(tick, force: false);
        var free = FreeDeviceMemory();
        var migratedBefore = _migratedBytes;
        var outcome = MigrateSystemMemoryImages(free);
        _migratedSinceBudget += _migratedBytes - migratedBefore;
        switch (outcome)
        {
            case MigrationOutcome.Progress:
                _nextMigrationTick = tick + 1;
                break;
            case MigrationOutcome.Waiting:
            case MigrationOutcome.Blocked:
                _nextMigrationTick = tick + MigrationRetryFrames;
                break;
            default:
                if (_migratedImages != 0)
                {
                    ReportDeviceMemory($"Images that were placed in system memory are back in device-local memory: moved={_migratedImages} bytes={_migratedBytes}" +
                        DescribeDeviceMemory());
                }

                break;
        }
    }

    private void RefreshBudget(ulong tick, bool force)
    {
        if (!force && tick < _nextBudgetQueryTick)
        {
            return;
        }

        (_budget, _budgetUsage) = SelectBudget(_device.ReadLocalBudget(), _device.DxgiBudget?.Read() ?? default);
        _haveBudget = _budget != 0;
        _nextBudgetQueryTick = tick + BudgetQueryInterval;
        _migratedSinceBudget = 0;
    }

    private long FreeDeviceMemory() =>
        _haveBudget ? (long)_budget - (long)_budgetUsage - (long)_migratedSinceBudget : long.MaxValue;

    private string DescribeDeviceMemory() =>
        (_haveBudget ? $" vram_usage_mib={_budgetUsage / MiB} vram_budget_mib={_budget / MiB}" : string.Empty) +
        $" image_bytes_mib={TotalUsedMemory / MiB} image_chunk_unused_bytes={_chunks.UnusedBytes} buffer_bytes_mib={_bufferCache.TotalUsedMemory / MiB}" +
        $" system_memory_images={_systemMemoryImages.Count} system_memory_buffers={_device.SystemMemoryBuffers}" +
        $" system_memory_buffer_mib={_device.SystemMemoryBufferBytes / MiB}";

    private MigrationOutcome MigrateSystemMemoryImages(long free)
    {
        if (!_scheduler.Active || _scheduler.Current.IsInvalid)
        {
            return MigrationOutcome.Progress;
        }

        var moved = 0UL;
        var waiting = false;
        foreach (var imageIdentifier in _systemMemoryImages.ToArray())
        {
            var image = _slots.TryGet(imageIdentifier);
            if (image is not { Registered: true } || !image.Backing.InSystemMemory || !CanMoveBacking(image))
            {
                _systemMemoryImages.Remove(imageIdentifier);
                continue;
            }

            if (image.Parked)
            {
                waiting = true;
                continue;
            }

            var size = image.Backing.AllocationSize;
            if (moved != 0 && moved + size > MigrationBytesPerFrame)
            {
                return MigrationOutcome.Progress;
            }

            // A moved-out target is in use again: it comes back even near the budget, which then moves an unused one.
            if (!image.MovedOutIdle && free != long.MaxValue && free - (long)size < MigrationHeadroomBytes)
            {
                waiting = true;
                continue;
            }

            switch (MoveToDeviceMemory(imageIdentifier, image))
            {
                case MigrationOutcome.Waiting:
                    waiting = true;
                    continue;
                case MigrationOutcome.Blocked:
                    return MigrationOutcome.Blocked;
            }

            moved += size;
            if (free != long.MaxValue)
            {
                free -= (long)size;
            }
        }

        return _systemMemoryImages.Count == 0 ? MigrationOutcome.Done
            : waiting && moved == 0 ? MigrationOutcome.Waiting
            : MigrationOutcome.Progress;
    }

    // A pass that writes or samples an image in system memory runs at the speed of the bus: the first frames of a world load,
    // whose full-screen passes use targets that were idle on the loading screen, ran past the operating system's GPU time limit.
    // So the lookup of a moved-out target brings it back before the use; at the end of the frame would be too late.
    private void BringBackMovedOutTarget(ResourceSlotIdentifier imageIdentifier, CachedImage image)
    {
        if (image is { MovedOutIdle: true, Backing.InSystemMemory: true, Parked: false, Binding.IsBound: false, Binding.IsTarget: false } &&
            _scheduler.Active && !_scheduler.Current.IsInvalid && CanMoveBacking(image) &&
            MoveToDeviceMemory(imageIdentifier, image) == MigrationOutcome.Blocked)
        {
            // The card has no room: the uses run on system memory, without a new try each, until the migration finds some.
            image.MovedOutIdle = false;
            _nextMigrationTick = _collectionTick + MigrationRetryFrames;
        }
    }

    // Done, Waiting while the heap cannot take the new views, or Blocked without device-local memory for it.
    private MigrationOutcome MoveToDeviceMemory(ResourceSlotIdentifier imageIdentifier, CachedImage image)
    {
        var size = image.Backing.AllocationSize;
        // Descriptor set 1 can name views of the old backing in elements no draw rebinds. The heap writes them again with
        // views of the new backing before its next use and frees the old backing once none names it
        // (CachedImage.DeferredBackingRelease), after the GPU work that read it. The descriptors that rewrite takes are
        // reserved first: while the heap has no room for them the image stays where it is.
        var heap = image.HeapChanged is not null ? HeapBackingMoves : null;
        if (heap is not null && !heap.TryReserveRewrite(image))
        {
            return MigrationOutcome.Waiting;
        }

        var replacement = new CachedImage(_device, _scheduler, _backing, image.Description, _backingPool, deviceLocalOnly: true);
        if (!replacement.Backing.Exists)
        {
            replacement.Dispose();
            heap?.CancelRewrite(image);
            return MigrationOutcome.Blocked;
        }

        replacement.CopyFrom(image);
        image.ExchangeBacking(replacement);
        if (image.Binding.IsBound || image.Binding.IsTarget)
        {
            image.Binding.NeedsRebind = true;
            BumpStateEpoch();
        }

        InvalidateLookups(image.Description.Data.Address, image.Description.Data.End);
        if (image.HeapChanged is not null)
        {
            image.DeferredBackingRelease += () => RetireAfterCurrentTick(replacement);
        }
        else
        {
            RetireAfterCurrentTick(replacement);
        }

        image.MovedOutIdle = false;
        _systemMemoryImages.Remove(imageIdentifier);
        _migratedImages++;
        _migratedBytes += size;
        return MigrationOutcome.Done;
    }

    // Near the budget Windows moves memory to system memory by itself, often textures the frame reads, and brings it back late.
    // Render targets the title stopped using cannot be deleted (only the GPU has their contents), so they make room instead.
    private void MoveIdleTargetsOut(ulong tick)
    {
        var shortfall = Math.Min(_idleTargetShortfall, IdleTargetBytesPerFrame);
        if (shortfall == 0 || !_scheduler.Active || _scheduler.Current.IsInvalid || (_stagedMove is not null && !_nearBudget))
        {
            return;
        }

        var moved = 0UL;
        if (tick >= _idleTargetFrames) _recencyQueue.ForEachItemAtOrBeforeTick(tick - _idleTargetFrames, imageIdentifier =>
        {
            var image = _slots.TryGet(imageIdentifier);
            if (image is not { Registered: true, Parked: false, IsGpuModified: true, HeapChanged: null } || image.Backing.InSystemMemory ||
                image.Backing.Block != null ||
                image.Binding.IsBound || image.Binding.IsTarget || image.Uses.VideoOut || !CanMoveBacking(image) || ReferenceEquals(_stagedMove?.Image, image))
            {
                return false;
            }

            if (!_nearBudget && image.Backing.AllocationSize > 2 * StagedMoveBytes)
            {
                if (moved != 0) return true;
                moved = StartStagedMove(imageIdentifier, image);
                return moved != 0;
            }

            moved += MoveOut(image);
            return moved >= (_nearBudget ? shortfall : Math.Min(shortfall, 2 * StagedMoveBytes));
        });

        if (moved == 0 && !_nearBudget)
        {
            _roomShortfall = _idleTargetShortfall;
        }

        _idleTargetShortfall -= Math.Min(_idleTargetShortfall, moved == 0 ? _idleTargetShortfall : moved);
        if (moved != 0)
        {
            _movedOutBytes += moved;
            ReportDeviceMemory($"Unused render targets moved to system memory: bytes={moved} total={_movedOutBytes}" + DescribeDeviceMemory());
        }
    }

    private static bool CanStage(CachedImage image) =>
        image.Backing is { ImageType: ImageType.Type2D, MipLevels: 1, Layers: 1, Samples: 1, SubresourceStates: null or { Count: 0 } } &&
        CachedImage.CompressedBlockSide(image.Backing.Format) == 1;

    private ulong StartStagedMove(ResourceSlotIdentifier imageIdentifier, CachedImage image)
    {
        if (!CanStage(image)) return 0;
        var replacement = new CachedImage(_device, _scheduler, _backing, image.Description, systemMemoryOnly: true);
        if (!replacement.Backing.Exists)
        {
            replacement.Dispose();
            return 0;
        }

        _stagedMove = new StagedMove(imageIdentifier, image, replacement, _recencyQueue.GetLastUseTick(image.RecencyEntryIndex));
        Interlocked.Add(ref _pendingBudgetBytes, (long)_stagedMove.Size);
        ContinueStagedMove();
        return image.Backing.AllocationSize;
    }

    private void ContinueStagedMove()
    {
        if (_stagedMove is not { } move || !_scheduler.Active || _scheduler.Current.IsInvalid) return;
        var image = move.Image;
        if (!IsUntouched(move))
        {
            _stagedMove = null;
            Interlocked.Add(ref _pendingBudgetBytes, -(long)move.Size);
            RetireAfterCurrentTick(move.Replacement);
            if (image.Registered && ReferenceEquals(_slots.TryGet(move.Slot), image)) _recencyQueue.Touch(image.RecencyEntryIndex, _collectionTick);
            return;
        }

        var height = image.Backing.Extent.Height;
        var rows = (uint)Math.Clamp(StagedMoveBytes * height / move.Size, 1, height - move.Row);
        move.Replacement.CopyRowsFrom(image, move.Row, rows);
        move.Row += rows;
        move.State = image.Backing.State;
        if (move.Row < height) return;
        _stagedMove = null;
        FinishMoveOut(image, move.Replacement, move.Size);
    }

    private bool IsUntouched(StagedMove move)
    {
        var image = move.Image;
        return ReferenceEquals(_slots.TryGet(move.Slot), image) && image is { Registered: true, Parked: false, IsGpuModified: true, HeapChanged: null } &&
            !image.Binding.IsBound && !image.Binding.IsTarget && !image.Uses.VideoOut && image.Backing.SubresourceStates is null or { Count: 0 } &&
            image.BackingGeneration == move.Generation && image.GpuWriteTick == move.LastWrite && image.Backing.State == move.State &&
            _recencyQueue.GetLastUseTick(image.RecencyEntryIndex) == move.LastUse;
    }

    private void DisposeStagedMove()
    {
        if (_stagedMove is not { } move) return;
        _stagedMove = null;
        move.Replacement.Dispose();
    }

    // Returns the device-local bytes that are free once the GPU has copied the contents.
    private ulong MoveOut(CachedImage image)
    {
        var replacement = new CachedImage(_device, _scheduler, _backing, image.Description, systemMemoryOnly: true);
        if (!replacement.Backing.Exists)
        {
            replacement.Dispose();
            return 0;
        }

        var size = image.Backing.AllocationSize;
        replacement.CopyFrom(image);
        // A sample of the budget counts them as on their way until the GPU is done with them (ShouldScanImages).
        Interlocked.Add(ref _pendingBudgetBytes, (long)size);
        FinishMoveOut(image, replacement, size);
        return size;
    }

    private void FinishMoveOut(CachedImage image, CachedImage replacement, ulong size)
    {
        image.ExchangeBacking(replacement);
        image.MovedOutIdle = true;
        InvalidateLookups(image.Description.Data.Address, image.Description.Data.End);
        _scheduler.QueueCompletionAction(() =>
        {
            replacement.Dispose();
            Interlocked.Add(ref _pendingBudgetBytes, -(long)size);
        });
    }

    // Moves the image to a new device-local backing as the budget moves an image placed in system memory.
    internal void MoveToDeviceMemoryForTest(ResourceSlotIdentifier imageIdentifier)
    {
        using var held = _lock.Hold();
        _slots[imageIdentifier].Backing.InSystemMemory = true;
        _systemMemoryImages.Add(imageIdentifier);
        _ = MigrateSystemMemoryImages(long.MaxValue);
    }

    internal void MoveIdleTargetsOutForTest(ulong shortfall, ulong tick)
    {
        using var held = _lock.Hold();
        _idleTargetShortfall = shortfall;
        MoveIdleTargetsOut(tick);
    }

    internal bool ContinueStagedMoveForTest()
    {
        using var held = _lock.Hold();
        ContinueStagedMove();
        return _stagedMove is not null;
    }

    internal void ManageDeviceMemoryForTest(ulong tick)
    {
        using var held = _lock.Hold();
        ManageDeviceMemory(tick);
    }

    private static bool CanMoveBacking(CachedImage image) =>
        image.Backing.Exists && (ViewFormatRules.FullAspects(image.Backing.Format) & ImageAspectFlags.StencilBit) == 0;

    private void RetireAfterCurrentTick(CachedImage retired)
    {
        if (_scheduler.Active)
        {
            _scheduler.QueueCompletionAction(retired.Dispose);
        }
        else
        {
            retired.Dispose();
        }
    }

    private void ReportDeviceMemory(string message)
    {
        if (_deviceMemoryReports < MaxDeviceMemoryReports)
        {
            _deviceMemoryReports++;
            Console.Error.WriteLine($"[GPU][INFO] {message}");
        }
    }
}

// The bindless heap's side of moving the backing of an image it holds: each element that names the image takes a new
// descriptor for a view of the new backing, which the heap reserves before the exchange.
internal interface IHeapBackingMoves
{
    // Reserves a descriptor for each element that names the image; false postpones the move.
    bool TryReserveRewrite(CachedImage image);

    // Gives back what TryReserveRewrite reserved when the exchange did not happen.
    void CancelRewrite(CachedImage image);
}
