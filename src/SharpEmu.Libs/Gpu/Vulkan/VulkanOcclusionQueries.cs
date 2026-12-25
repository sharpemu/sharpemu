// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.Libs.Gpu.GpuCommands;
using Silk.NET.Vulkan;

namespace SharpEmu.Libs.Gpu.Vulkan;

internal sealed unsafe partial class VulkanOcclusionQueries(Vk vulkan, Device device) : IDisposable
{
    private const uint Capacity = 256;
    internal sealed class Group
    {
        public ulong Sum;
        public ulong HostOnlySum;
        public long Recorded;
        public long Completed;
        public ulong SubmittedTick;
        public readonly Queue<(long Needed, Action<ulong> Publish)> Dumps = new();
    }

    internal sealed class Block(QueryPool pool)
    {
        public readonly QueryPool Pool = pool;
        public readonly int[] Queues = new int[Capacity];
        public readonly Group?[] Groups = new Group?[Capacity];
        public readonly long[] Sequences = new long[Capacity];
        public readonly long[] TraceIds = VisibilityResultTrace.Enabled ? new long[Capacity] : [];
        // Only native pool indices move. Queues, groups, trace IDs and reduction buffers stay zero-based.
        public uint First;
        public uint Count;
        public uint Next => First + Count;

        // A canceled recording may never have executed its reset. Only a submitted, retired
        // block has an unused suffix known to be reset. Leave room for a short burst.
        internal uint ReusableStart => SubmittedTick != 0 && Count != 0 && Next <= Capacity - 16 ? Next : 0;
        public uint ReducedCount;
        public int LaterReaders;
        // For the fatal report of a result that is not ready: the tick the block's results were read at and whether a
        // render worker recorded it.
        public ulong SubmittedTick;
        public bool Adopted;
    }

    private readonly List<Block> _blocks = new();
    private readonly Stack<Block> _available = new();
    private readonly Lock _blockGate = new();
    private readonly List<Block> _recorded = new();
    private readonly List<Block> _inFlight = new();
    private readonly Dictionary<int, ulong> _samples = new();
    private readonly Dictionary<int, Group> _groups = new();
    private Block? _current;
    private bool _active;
    private long _traceId;
    private int _traceDraws;
    private int _traceSelectedDraws;

    public ulong Read(int queueId) => _samples.GetValueOrDefault(queueId);

    public bool HasUnsubmitted => _recorded.Count != 0;

    internal bool IsActive => _active;

    internal bool HasRoom => _current is { } block && !IsFull(block);

    internal long RecordedCount(int queueId) => GroupOf(queueId).Recorded;

    internal ulong SubmittedTick(int queueId) => GroupOf(queueId).SubmittedTick;

    private Group GroupOf(int queueId)
    {
        if (!_groups.TryGetValue(queueId, out var group))
            _groups[queueId] = group = new Group();
        return group;
    }

    public void Reset(int queueId)
    {
        if (_active)
            throw SubmissionScheduler.Fatal("An occlusion query must end before the counter resets.");
        ResetGpuCounter(queueId);
        _groups[queueId] = new Group();
    }

    public bool Dump(int queueId, Action<ulong> publish) => Dump(queueId, GroupOf(queueId).Recorded, publish);

    // The dump counts the first recorded queries of the queue's group.
    public bool Dump(int queueId, long recorded, Action<ulong> publish)
    {
        if (_active)
            throw SubmissionScheduler.Fatal("An occlusion query must end before the counter is dumped.");
        var group = GroupOf(queueId);
        if (group.Completed > recorded)
            throw SubmissionScheduler.Fatal("A query after an occlusion dump completed before the dump was queued.");
        if (group.Completed == recorded && group.Dumps.Count == 0)
        {
            publish(group.Sum);
            return true;
        }

        group.Dumps.Enqueue((recorded, publish));
        return false;
    }

    public void PrepareScope(CommandBuffer command, ulong tick)
    {
        if (_active)
            throw SubmissionScheduler.Fatal("An occlusion query is already active.");
        if (_current is { } block && !IsFull(block) && (block.SubmittedTick == 0 || block.SubmittedTick == tick)) return;
        _current = RentBlock(command);
    }

    public void Begin(CommandBuffer command, int queueId, uint depthCountControl = 0)
    {
        if (_active)
            throw SubmissionScheduler.Fatal("An occlusion query is already active.");
        if (!HasRoom)
            throw SubmissionScheduler.Fatal("An occlusion query began in a scope that has no query left.");

        if (_current!.Count == 0) _recorded.Add(_current);
        _current.Queues[_current.Count] = queueId;
        var group = GroupOf(queueId);
        group.Recorded++;
        if (_current.SubmittedTick != 0) group.SubmittedTick = _current.SubmittedTick;
        _current.Groups[_current.Count] = group;
        _current.Sequences[_current.Count] = group.Recorded;
        vulkan.CmdBeginQuery(command, _current.Pool, _current.Next, QueryControlFlags.PreciseBit);
        _active = true;
        if (VisibilityResultTrace.Enabled)
        {
            _current.TraceIds[_current.Count] = ++_traceId;
            _traceDraws = 0;
            _traceSelectedDraws = 0;
            VisibilityResultTrace.Occlusion($"begin query={_traceId} queue={queueId} control=0x{depthCountControl:X8}");
        }
    }

    // A render worker records its queries in blocks of its own and the render thread adopts them in stream order.
    internal Block RentBlock(CommandBuffer command)
    {
        Block? block;
        lock (_blockGate)
        {
            _available.TryPop(out block);
        }

        if (block is null)
        {
            var info = new QueryPoolCreateInfo
            {
                SType = StructureType.QueryPoolCreateInfo,
                QueryType = QueryType.Occlusion,
                QueryCount = Capacity,
            };
            var result = vulkan.CreateQueryPool(device, &info, null, out var pool);
            if (result != Result.Success)
                throw SubmissionScheduler.Fatal($"Cannot create an occlusion query pool: {result}.");
            block = new Block(pool);
            lock (_blockGate)
            {
                _blocks.Add(block);
            }
        }

        block.First = block.ReusableStart;
        block.Count = 0;
        block.ReducedCount = 0;
        block.SubmittedTick = 0;
        block.Adopted = false;
        if (block.First == 0)
            vulkan.CmdResetQueryPool(command, block.Pool, 0, Capacity);
        return block;
    }

    internal static bool IsFull(Block block) => block.Next == Capacity;

    internal void BeginInBlock(CommandBuffer command, Block block) =>
        vulkan.CmdBeginQuery(command, block.Pool, block.Next, QueryControlFlags.PreciseBit);

    internal void EndInBlock(CommandBuffer command, Block block) => vulkan.CmdEndQuery(command, block.Pool, block.First + block.Count++);

    internal void Adopt(Block block, int queueId)
    {
        if (block.Count == 0)
        {
            ReturnBlock(block);
            return;
        }

        var group = GroupOf(queueId);
        for (var index = 0; index < block.Count; index++)
        {
            block.Queues[index] = queueId;
            block.Groups[index] = group;
            group.Recorded++;
            block.Sequences[index] = group.Recorded;
            if (VisibilityResultTrace.Enabled)
                block.TraceIds[index] = ++_traceId;
        }

        block.Adopted = true;
        _recorded.Add(block);
        if (_current is { Count: not 0 }) _current = null;
    }

    internal void ReturnBlock(Block block)
    {
        lock (_blockGate)
        {
            _available.Push(block);
        }
    }

    // Which of the block's queries have no result, for the report of a block read before its queries ran.
    // Every tick is reserved before the work that signals it is submitted, so a completed tick past the last reserved
    // one was not signaled by that work: a driver that has lost the device can report its timeline so without an error.
    internal static string DescribeTimeline(ulong completed, ulong current) => completed >= current
        ? $"The timeline passed its last reserved tick (completed={completed} current={current}): the device is lost ({nameof(Result.ErrorDeviceLost)})."
        : $"completed_tick={completed} current_tick={current}";

    private string DescribeUnavailable(Block block)
    {
        Span<ulong> pairs = stackalloc ulong[(int)block.Count * 2];
        fixed (ulong* data = pairs)
        {
            _ = vulkan.GetQueryPoolResults(device, block.Pool, block.First, block.Count, (nuint)(pairs.Length * sizeof(ulong)), data,
                2 * sizeof(ulong), QueryResultFlags.Result64Bit | QueryResultFlags.ResultWithAvailabilityBit);
        }

        var unavailable = 0;
        var first = -1;
        for (var index = 0; index < block.Count; index++)
        {
            if (pairs[index * 2 + 1] == 0)
            {
                unavailable++;
                if (first < 0) first = index;
            }
        }

        return $"queries={block.Count} unavailable={unavailable} first_unavailable={first} adopted={block.Adopted} " +
               $"read_at_tick={block.SubmittedTick}";
    }

    public void TraceDraw(uint? indexCount = null)
    {
        if (!VisibilityResultTrace.Enabled || !_active) return;
        _traceDraws++;
        if (IndexedDrawTrace.Enabled && indexCount == IndexedDrawTrace.SelectedCount) _traceSelectedDraws++;
    }

    public void End(CommandBuffer command)
    {
        if (!_active) return;
        if (VisibilityResultTrace.Enabled)
            VisibilityResultTrace.Occlusion($"end query={_traceId} draws={_traceDraws} selectedIndexCount={IndexedDrawTrace.SelectedCount} selectedDraws={_traceSelectedDraws}");
        EndInBlock(command, _current!);
        _active = false;
    }

    public void Submit(SubmissionScheduler scheduler)
    {
        if (_active)
            throw SubmissionScheduler.Fatal("An occlusion query must end before submission.");

        foreach (var block in _recorded)
        {
            if (HasGpuResults && !LazyGpuDumps && block.ReducedCount < block.Count)
            {
                _unreduced.Add(block);
            }
            for (var index = 0; index < block.Count; index++)
                if (block.Groups[index] is { } group) group.SubmittedTick = scheduler.CurrentTick;
            var submitted = block;
            _inFlight.Add(block);
            block.SubmittedTick = scheduler.CurrentTick;
            scheduler.QueueCompletionAction(() => Complete(submitted, scheduler), releases: false);
        }
        _recorded.Clear();
        if (HasGpuResults && !LazyGpuDumps) _current = null;
    }

    private void Complete(Block block, SubmissionScheduler scheduler)
    {
        if (ReferenceEquals(_current, block)) _current = null;
        Span<ulong> results = stackalloc ulong[(int)block.Count];
        fixed (ulong* data = results)
        {
            var status = vulkan.GetQueryPoolResults(device, block.Pool, block.First, block.Count,
                (nuint)(results.Length * sizeof(ulong)), data, sizeof(ulong), QueryResultFlags.Result64Bit);
            if (status == Result.NotReady)
                GpuHangReport.DumpIfDeviceLost("occlusion query NotReady after its tick completed");
            if (status != Result.Success)
                throw SubmissionScheduler.Fatal($"Cannot read a completed occlusion query: {status}. {DescribeUnavailable(block)} " +
                    DescribeTimeline(scheduler.CompletedTick, scheduler.CurrentTick));
        }

        // A guest publication below can run other callbacks. Account for the entire omitted
        // suffix before publishing any result or letting the block return to the worker pool.
        if (_unreduced.Remove(block))
        {
            for (var index = block.ReducedCount; index < block.Count; index++)
            {
                var group = block.Groups[index]!;
                group.HostOnlySum = unchecked(group.HostOnlySum + results[(int)index]);
            }
        }

        for (var index = 0; index < results.Length; index++)
        {
            var queueId = block.Queues[index];
            _samples[queueId] = unchecked(_samples.GetValueOrDefault(queueId) + results[index]);
            if (block.Groups[index] is { } group)
            {
                block.Groups[index] = null;
                group.Sum = unchecked(group.Sum + results[index]);
                group.Completed++;
                while (group.Dumps.TryPeek(out var dump) && dump.Needed <= group.Completed)
                {
                    group.Dumps.Dequeue();
                    dump.Publish(group.Sum);
                }
            }
            if (VisibilityResultTrace.Enabled)
                VisibilityResultTrace.Occlusion($"complete query={block.TraceIds[index]} queue={queueId} samples={results[index]} cumulative={_samples[queueId]}");
        }
        _inFlight.Remove(block);
        // The timeline callback runs after all uses of this pool have completed.
        ReleaseQueryReader(block);
    }

    // Both callbacks run on the queue owner. The pool may be reset by a worker as soon as it is returned.
    private void ReleaseQueryReader(Block block)
    {
        if (block.LaterReaders != 0) block.LaterReaders--;
        else ReturnBlock(block);
    }

    public void Dispose()
    {
        DisposeGpuResults();
        foreach (var block in _blocks)
            vulkan.DestroyQueryPool(device, block.Pool, null);
        _blocks.Clear();
        _available.Clear();
        _inFlight.Clear();
        _recorded.Clear();
    }
}
