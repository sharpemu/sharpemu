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

    public int SystemMemoryImageCount => _systemMemoryImages.Count;

    // The bindless heap that sets CachedImage.HeapChanged on the images it holds; set while it exists (render thread).
    internal IHeapBackingMoves? HeapBackingMoves;

    private void ManageDeviceMemory(ulong tick)
    {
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
        $" image_bytes_mib={_totalUsedMemory / MiB} buffer_bytes_mib={_bufferCache.TotalUsedMemory / MiB}" +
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
        if (shortfall == 0 || !_scheduler.Active || _scheduler.Current.IsInvalid)
        {
            return;
        }

        var moved = 0UL;
        if (tick >= _idleTargetFrames) _recencyQueue.ForEachItemAtOrBeforeTick(tick - _idleTargetFrames, imageIdentifier =>
        {
            var image = _slots.TryGet(imageIdentifier);
            if (image is not { Registered: true, Parked: false, IsGpuModified: true, HeapChanged: null } || image.Backing.InSystemMemory ||
                image.Binding.IsBound || image.Binding.IsTarget || image.Uses.VideoOut || !CanMoveBacking(image))
            {
                return false;
            }

            moved += MoveOut(image);
            return moved >= shortfall;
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
        image.ExchangeBacking(replacement);
        image.MovedOutIdle = true;
        InvalidateLookups(image.Description.Data.Address, image.Description.Data.End);
        // A sample of the budget counts them as on their way until the GPU is done with them (ShouldScanImages).
        Interlocked.Add(ref _pendingBudgetBytes, (long)size);
        _scheduler.QueueCompletionAction(() =>
        {
            replacement.Dispose();
            Interlocked.Add(ref _pendingBudgetBytes, -(long)size);
        });
        return size;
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
