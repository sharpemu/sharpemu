// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Scheduling;
using Silk.NET.Vulkan;

namespace SharpEmu.Libs.Gpu.Vulkan;

// Sums the same query results on the GPU in stream order, so GPU readers of a dump need no CPU round trip.
internal sealed unsafe partial class VulkanOcclusionQueries
{
    private const uint DumpSlots = 8192;
    internal const ulong ReadySlotOffset = DumpSlots * sizeof(ulong);

    private GpuDeviceInfo? _gpuDevice;
    private SubmissionScheduler? _gpuScheduler;
    private readonly Dictionary<int, GpuBuffer> _gpuCounters = new();
    private GpuBuffer? _queryResults;
    private GpuBuffer? _dumpValues;
    private OcclusionSumPipeline? _sumPipeline;
    private uint _nextDumpSlot;
    private readonly HashSet<Block> _unreduced = new();

    public bool HasGpuResults => _gpuDevice is not null;

    internal bool DumpsInsideScopes => !HasGpuResults || (LazyGpuDumps && _nextDumpSlot != 0);

    // Slot values for pending dumps, followed by one slot that holds only the ready bit.
    public GpuBuffer DumpValues => _dumpValues ?? throw SubmissionScheduler.Fatal("Occlusion GPU results are not enabled.");

    public void EnableGpuResults(GpuDeviceInfo device, SubmissionScheduler scheduler)
    {
        if (_gpuDevice is not null) return;
        _gpuDevice = device;
        _gpuScheduler = scheduler;
        _sumPipeline = new OcclusionSumPipeline(device);
        _queryResults = new GpuBuffer(device, scheduler, GpuBufferUsage.DeviceLocal, 0, GpuBuffer.AllFlags, Capacity * sizeof(ulong));
        _dumpValues = new GpuBuffer(device, scheduler, GpuBufferUsage.DeviceLocal, 0, GpuBuffer.AllFlags, ReadySlotOffset + sizeof(ulong));
    }

    private GpuBuffer CounterBuffer(int queueId)
    {
        if (_gpuCounters.TryGetValue(queueId, out var existing)) return existing;
        var buffer = new GpuBuffer(_gpuDevice!, _gpuScheduler!, GpuBufferUsage.DeviceLocal, 0, GpuBuffer.AllFlags, sizeof(ulong));
        try { _gpuCounters.Add(queueId, buffer); }
        catch { buffer.Dispose(); throw; }
        buffer.Fill(0, sizeof(ulong), 0);
        return buffer;
    }

    // Each recorded query adds to the counter of the group that was current when it began.
    private void ReduceRecordedQueries()
    {
        if (_gpuDevice is null) return;
        if (_active) throw SubmissionScheduler.Fatal("An occlusion query must end before reduction.");
        foreach (var block in _recorded) ReduceBlock(block);
    }

    private void ReduceBlock(Block block)
    {
        if (block.ReducedCount == block.Count) return;
        var first = block.ReducedCount;
        var command = new CommandBuffer(_gpuScheduler!.Current.Handle);
        vulkan.CmdCopyQueryPoolResults(command, block.Pool, block.First + first, block.Count - first, _queryResults!.Handle,
            first * sizeof(ulong), sizeof(ulong), QueryResultFlags.Result64Bit | QueryResultFlags.ResultWaitBit);
        while (first < block.Count)
        {
            var end = first + 1;
            while (end < block.Count && block.Queues[end] == block.Queues[first]) end++;
            _sumPipeline!.Record(_gpuScheduler, _queryResults, first * 2, end - first,
                CounterBuffer(block.Queues[first]), 0, accumulate: true);
            first = end;
        }
        block.ReducedCount = block.Count;
    }

    // Before a reset or snapshot, put still-live pools into their original queue counters.
    // Pools already retired contributed to their own group's HostOnlySum at CPU collection.
    private void ReduceThroughObservation()
    {
        if (_unreduced is { Count: > 0 } blocks)
        {
            foreach (var block in blocks)
            {
                ReduceBlock(block);
                KeepForLaterReader(block);
            }
            blocks.Clear();
        }
        ReduceRecordedQueries();
    }

    private void KeepForLaterReader(Block block)
    {
        block.LaterReaders++;
        _gpuScheduler!.QueueCompletionAction(() => ReleaseQueryReader(block));
    }

    private void ResetGpuCounter(int queueId)
    {
        if (_gpuDevice is null || LazyGpuDumps) return;
        ReduceThroughObservation();
        CounterBuffer(queueId).Fill(0, sizeof(ulong), 0);
    }

    // Writes the ready bit and the group sum to a slot and returns its offset in DumpValues.
    public ulong RecordGpuDump(int queueId, long recorded)
    {
        if (_gpuDevice is null) throw SubmissionScheduler.Fatal("Occlusion GPU results are not enabled.");
        if (!LazyGpuDumps) ReduceThroughObservation();
        if (_nextDumpSlot == 0)
        {
            _dumpValues!.Fill(ReadySlotOffset, sizeof(uint), 0);
            _dumpValues.Fill(ReadySlotOffset + sizeof(uint), sizeof(uint), 0x8000_0000u);
        }
        var slot = (ulong)(_nextDumpSlot++ % DumpSlots) * sizeof(ulong);
        if (LazyGpuDumps)
        {
            var group = GroupOf(queueId);
            _lazyDumps[slot] = new LazyDump(group, recorded);
            _lazyDeferred.Increment();
            return slot;
        }

        // The shader subtracts resetBase modulo 2^64, then sets the ready bit.
        _sumPipeline!.Record(_gpuScheduler!, CounterBuffer(queueId), 0, 1, _dumpValues!, slot,
            accumulate: false, resetBase: unchecked(0UL - GroupOf(queueId).HostOnlySum), ready: true);
        return slot;
    }

    internal static bool LazyGpuDumps { get; set; } =
        !string.Equals(Environment.GetEnvironmentVariable("SHARPEMU_OCCLUSION_LAZY_GPU_DUMPS"), "0", StringComparison.Ordinal);

    private sealed class LazyDump(Group group, long mark)
    {
        public readonly Group Group = group;
        public readonly long Mark = mark;
        public ulong? Value;
        public bool Written;
    }

    private readonly Dictionary<ulong, LazyDump> _lazyDumps = new();
    private static readonly HLE.Diagnostics.ThreadCounter _lazyDeferred = new();
    private static readonly HLE.Diagnostics.ThreadCounter _lazyWritten = new();

    public void NoteDumpValue(ulong slot, ulong value)
    {
        if (_lazyDumps.TryGetValue(slot, out var dump))
        {
            dump.Value = value;
        }
    }

    public void EnsureDumpWritten(ulong slot)
    {
        if (!LazyGpuDumps || !_lazyDumps.TryGetValue(slot, out var dump) || dump.Written)
        {
            return;
        }

        dump.Written = true;
        _lazyWritten.Increment();
        _gpuScheduler!.Current.EndRendering();
        if (dump.Value is { } known)
        {
            WriteDumpConstant(slot, known);
            return;
        }

        var group = dump.Group;
        var runs = new List<(Block Block, uint First, uint Count)>();
        foreach (var block in _inFlight.Concat(_recorded))
        {
            var start = -1;
            for (var index = 0; index <= (int)block.Count; index++)
            {
                var member = index < block.Count && ReferenceEquals(block.Groups[index], group) && block.Sequences[index] <= dump.Mark;
                if (member && start < 0)
                {
                    start = index;
                }
                else if (!member && start >= 0)
                {
                    runs.Add((block, (uint)start, (uint)(index - start)));
                    start = -1;
                }
            }
        }

        if (runs.Count == 0)
        {
            WriteDumpConstant(slot, group.Sum);
            return;
        }

        foreach (var block in _inFlight)
        {
            if (runs.Exists(run => ReferenceEquals(run.Block, block)))
            {
                KeepForLaterReader(block);
            }
        }

        var resetBase = unchecked(0UL - group.Sum);
        for (var index = 0; index < runs.Count; index++)
        {
            var (block, first, count) = runs[index];
            var command = new CommandBuffer(_gpuScheduler.Current.Handle);
            vulkan.CmdCopyQueryPoolResults(command, block.Pool, block.First + first, count, _queryResults!.Handle,
                (ulong)first * sizeof(ulong), sizeof(ulong), QueryResultFlags.Result64Bit | QueryResultFlags.ResultWaitBit);
            _sumPipeline!.Record(_gpuScheduler, _queryResults, first * 2, count, _dumpValues!, slot, accumulate: index != 0,
                resetBase: index == 0 ? resetBase : 0, ready: index == runs.Count - 1);
        }
    }

    private void WriteDumpConstant(ulong slot, ulong value)
    {
        _dumpValues!.Fill(slot, sizeof(uint), (uint)value);
        _dumpValues.Fill(slot + sizeof(uint), sizeof(uint), (uint)(value >> 32) | 0x8000_0000u);
    }

    private void DisposeGpuResults()
    {
        foreach (var buffer in _gpuCounters.Values) buffer.Dispose();
        _gpuCounters.Clear();
        _queryResults?.Dispose();
        _dumpValues?.Dispose();
        _sumPipeline?.Dispose();
        _queryResults = null;
        _dumpValues = null;
        _sumPipeline = null;
        _gpuDevice = null;
    }
}
