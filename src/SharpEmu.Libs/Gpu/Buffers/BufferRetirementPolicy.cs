// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.Libs.Gpu.Buffers;

internal readonly record struct BufferRetirementPlan(
    ulong LatestEligibleTick, int MaximumBufferCount, bool DownloadDirtyBuffers);

internal sealed class BufferRetirementPolicy
{
    internal const long IdleMilliseconds = 30_000;
    internal const ulong MinimumIdleFrames = 120;
    internal const ulong MaximumIdleFrames = 1800;
    internal const long IdleScanMilliseconds = 250;
    private const ulong GiB = 1024UL * 1024 * 1024;
    private const ulong BudgetWindow = 8 * GiB;
    private const ulong FrameTimeCount = 2048;

    private readonly long[] _frameTimes = new long[FrameTimeCount];
    private ulong _collectionThreshold = GiB;
    private ulong _criticalThreshold = 2 * GiB;
    private long _nextIdleScan;

    public ulong CurrentTick { get; private set; }

    public void SetThresholds(ulong collectionThreshold, ulong criticalThreshold)
    {
        _collectionThreshold = collectionThreshold;
        _criticalThreshold = criticalThreshold;
    }

    internal static (ulong Collection, ulong Critical) ThresholdsFor(ulong budget)
    {
        var window = Math.Min(budget, BudgetWindow);
        var collection = budget - Math.Max(window / 10 * 6, Math.Min(budget, GiB));
        var critical = budget - Math.Max(window / 10 * 2, Math.Min(budget, GiB / 2));
        return (Math.Max(collection, GiB), Math.Max(critical, 2 * GiB));
    }

    public bool TryBeginCollection(ulong usedMemory, out BufferRetirementPlan plan, bool endsFrame = true, long now = 0)
    {
        var tick = CurrentTick;
        if (endsFrame)
        {
            _frameTimes[tick % FrameTimeCount] = now;
            CurrentTick++;
        }

        plan = default;
        if (usedMemory < _collectionThreshold)
        {
            return endsFrame && TryFindIdle(tick, now, out plan);
        }

        var downloadDirtyBuffers = usedMemory >= _criticalThreshold;
        if (!endsFrame && !downloadDirtyBuffers)
        {
            return false;
        }

        var minimumAge = downloadDirtyBuffers ? 80UL : 160UL;
        plan = new BufferRetirementPlan(
            tick - Math.Min(minimumAge, tick), downloadDirtyBuffers ? 64 : 32, downloadDirtyBuffers);
        return true;
    }

    private bool TryFindIdle(ulong tick, long now, out BufferRetirementPlan plan)
    {
        plan = default;
        if (tick <= MinimumIdleFrames || now < _nextIdleScan)
        {
            return false;
        }

        _nextIdleScan = now + IdleScanMilliseconds;
        var horizon = now - IdleMilliseconds;
        var idle = tick - Math.Min(tick, MaximumIdleFrames);
        if (tick < MaximumIdleFrames && _frameTimes[idle] > horizon)
        {
            return false;
        }

        for (var newest = tick - MinimumIdleFrames; idle < newest;)
        {
            var middle = idle + (newest - idle + 1) / 2;
            if (_frameTimes[middle % FrameTimeCount] <= horizon) idle = middle;
            else newest = middle - 1;
        }

        plan = new BufferRetirementPlan(idle, 64, false);
        return true;
    }
}
