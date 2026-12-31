// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Buffers;

namespace SharpEmu.Libs.Gpu.Images;

public sealed partial class GuestImageCache
{
    private long _nextBudgetSample;
    private bool _hasBudget;
    private bool _nearBudget;
    private ulong _roomShortfall;
    private ulong _sampledBudget;
    private ulong _sampledUsage;
    private bool _keepsWithRoom = true;
    private ulong _lastCollectionCreation;
    private long _pendingBudgetBytes;
    private List<ResourceSlotIdentifier>? _budgetCandidates;
    // The cold images found in each shared allocation, which goes back only as a whole. One scan sees only a part of the images.
    private readonly Dictionary<ImageMemoryChunks.Chunk, HashSet<ResourceSlotIdentifier>> _coldInChunks = [];

    private long _nextIdleSweep;

    internal (ulong Scratch, ulong Images) TrimExpiredPools(long now)
    {
        if (now < _nextIdleSweep) return default;
        _nextIdleSweep = now + 500;
        // Only completed returns enter these pools. Keep recent bursts.
        var cutoff = now - 10_000;
        return (_tiler.TrimIdleScratch(null, 64 * MiB, cutoff, 2),
            _backingPool?.Trim(null, 64 * MiB, cutoff, 4) ?? 0);
    }

    private bool ShouldScanImages(ulong tick, bool endsFrame)
    {
        _device.Residency?.Advance((long)tick);
        var now = Environment.TickCount64;
        var sampled = now >= _nextBudgetSample;
        if (sampled)
        {
            _nextBudgetSample = now + 500;
            var (budget, usage) = SelectBudget(_device.ReadLocalBudget(), _device.DxgiBudget?.Read() ?? default);
            _hasBudget = budget != 0;
            (_sampledBudget, _sampledUsage) = (budget, usage);
            var target = BudgetReclaimTarget(budget, usage, ref _nearBudget);
            _device.ReleaseMemoryAtOnce = _nearBudget;
            var heap = _device.LocalBudgetHeap;
            // Without a shortage no more unused targets move out.
            _idleTargetShortfall = 0;
            _idleTargetFrames = _nearBudget ? IdleTargetFrames : IdleTargetFramesWithoutShortage;
            if (target > 0)
            {
                // Completions may already cover the shortage. Recheck the driver on the next sample.
                var pending = (ulong)Volatile.Read(ref _pendingBudgetBytes) + _chunks.PendingBytes;
                target -= Math.Min(target, pending);
                var freed = target != 0 ? ReleaseIdleMemory(heap, target, now - 100, 512) : 0;
                if (freed < target)
                    freed += RetireColdTextures(heap, target - freed, tick);
                _idleTargetShortfall = target - Math.Min(target, freed);
            }

            _roomShortfall = UncoveredShortfall(RoomShortfall(budget, usage), (ulong)Volatile.Read(ref _pendingBudgetBytes));
            if (_roomShortfall != 0 && !_nearBudget && _keepsWithRoom)
            {
                _roomShortfall -= Math.Min(_roomShortfall, ReleaseIdleMemory(heap, _roomShortfall, now - 100, 512));
                _idleTargetShortfall = _roomShortfall;
                _roomShortfall = 0;
            }
        }

        return NeedsRecencyScan(_hasBudget && !_nearBudget, endsFrame, sampled, _createdImageCount, ref _lastCollectionCreation);
    }

    // Compare headroom to the near-budget watermark for each API's own usage and budget.
    internal static (ulong Budget, ulong Usage) SelectBudget((ulong Budget, ulong Usage) vk,
        (ulong Budget, ulong Usage) dxgi)
    {
        static double Headroom((ulong Budget, ulong Usage) sample) =>
            (double)(sample.Budget - Math.Min(512 * MiB, sample.Budget / 16)) - sample.Usage;
        return dxgi.Budget != 0 && (vk.Budget == 0 || Headroom(dxgi) < Headroom(vk)) ? dxgi : vk;
    }

    // Submissions in one frame have the same recency cutoff. Respond to growth even before the next flip.
    internal static bool NeedsRecencyScan(bool hasHeadroom, bool endsFrame, bool sampled, ulong created, ref ulong lastCreation)
    {
        var scan = !hasHeadroom || endsFrame || sampled || created != lastCreation;
        lastCreation = created;
        return scan;
    }

    // Well below the budget an image that is out of use costs nothing. The title that turns back to it would have it made and
    // uploaded again, with the same bytes.
    internal static bool HasRoom(ulong budget, ulong usage) => usage + 3 * Math.Min(512 * MiB, budget / 16) < budget;

    internal static ulong RoomShortfall(ulong budget, ulong usage)
    {
        var occupied = usage + 3 * Math.Min(512 * MiB, budget / 16);
        return budget != 0 && occupied > budget ? occupied - budget : 0;
    }

    internal static ulong UncoveredShortfall(ulong shortfall, ulong pending) => shortfall - Math.Min(shortfall, pending);

    internal static ulong BudgetReclaimTarget(ulong budget, ulong usage, ref bool near)
    {
        var margin = Math.Min(512 * MiB, budget / 16);
        var recoveryUsage = budget - 2 * margin;
        near = budget != 0 && usage > (near ? recoveryUsage : budget - margin);
        return near ? usage - recoveryUsage : 0;
    }

    // Allocation retries may run on other threads. These pools contain only completed GPU work.
    private ulong ReleaseIdleMemoryOnAllocationFailure(uint heap, ulong bytes) => ReleaseIdleMemory(heap, bytes, long.MaxValue);

    private ulong ReleaseIdleMemory(uint heap, ulong bytes, long returnedThrough, int limitPerPool = int.MaxValue)
    {
        var freed = _chunks.Trim(heap);
        if (freed < bytes)
            freed += _backingPool?.Trim(heap, bytes - freed, returnedThrough, limitPerPool) ?? 0;
        if (freed < bytes)
            freed += _tiler.TrimIdleScratch(heap, bytes - freed, returnedThrough, limitPerPool);
        return freed;
    }

    internal ulong RetireColdTextures(uint heap, ulong target, ulong tick, int maximumCandidates = 1000)
    {
        // A load can bring in hundreds of MiB within a few submissions, and memory over the budget pages for seconds.
        const ulong minimumAge = 4;
        if (tick < minimumAge || target == 0)
            return 0;
        _budgetCandidates ??= [];
        _budgetCandidates.Clear();
        _recencyQueue.CollectNextBudgetCandidates(tick - minimumAge, maximumCandidates, _budgetCandidates);
        ulong scheduled = 0;
        if (_coldInChunks.Count > 128)
        {
            _coldInChunks.Clear();
        }

        foreach (var id in _budgetCandidates)
        {
            if (!CanRetire(id)) continue;
            var image = _slots[id];

            // The guest or its buffer still owns the contents. Use the normal unwatch and deferred destruction.
            if (image.Backing.Block is { } block)
            {
                if (!_coldInChunks.TryGetValue(block.Chunk, out var group)) _coldInChunks.Add(block.Chunk, group = []);
                group.Add(id);
                if (group.Count < block.Chunk.Live) continue;
                // An earlier scan found some of them. They can be gone or in use again.
                group.RemoveWhere(member => !CanRetire(member) ||
                    _recencyQueue.GetLastUseTick(_slots[member].RecencyEntryIndex) > tick - minimumAge);
                if (!_chunks.TryDrain(block.Chunk, group.Count)) continue;
                _coldInChunks.Remove(block.Chunk);
                scheduled += ImageMemoryChunks.Capacity;
                foreach (var member in group) Retire(member);
            }
            else
            {
                scheduled += image.Backing.AllocationSize;
                Retire(id);
            }
            if (scheduled >= target)
                break;
        }
        return scheduled;

        bool CanRetire(ResourceSlotIdentifier id) =>
            _slots.TryGet(id) is { Registered: true, Parked: false, IsGpuModified: false, IsBufferModified: false, HeapChanged: null, DimensionTwin: null } image &&
            image.Backing.Exists && image.Backing.MemoryHeap == heap && !image.DepthOwner.IsValid &&
            !image.Description.IsDepth && !image.Description.HasStencil && !image.Description.HasMetadata &&
            image.Description.Metadata.Compression == DisplayCompression.Uncompressed && !image.Uses.Storage &&
            !image.Uses.RenderTarget && !image.Uses.DepthTarget && !image.Uses.VideoOut && !image.Binding.IsBound && !image.Binding.IsTarget &&
            _backing.IsBackedRange(image.Description.Data.Address, image.Description.Data.Size);

        void Retire(ResourceSlotIdentifier id)
        {
            ReportImageLifetime(_slots[id], "collect-budget-clean", deletion: true);
            DeleteImage(id, discardBacking: true);
        }
    }
}
