// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Threading;

namespace SharpEmu.Libs.Ampr;

public static partial class AmprExports
{
    internal enum AmprEngine
    {
        Apr,
        Amm,
    }

    private static readonly ConcurrentDictionary<(AmprEngine Engine, uint Priority), CommandQueue> _commandQueues = new();
    private static int _aprFailureReports;

    // APR runs on the queue worker so submitting a file read does not block the caller.
    // With the opt-out an idle queue may run the buffer inline. AMM keeps its own submission policy.
    internal static bool AsyncAprBuffers { get; set; } =
        Environment.GetEnvironmentVariable("SHARPEMU_APR_ASYNC") != "0";

    // Submits a buffer to the queue of its engine and priority. The submission completes when the buffer has run.
    // onQueuedCompletion runs for a buffer that finished on the queue's thread, with that thread's context. With a
    // completionResult, where it writes the result when the buffer ends, it also runs for a buffer that finished on the
    // submitting thread, before the submit returns.
    internal static int SubmitCommandBuffer(
        CpuContext ctx,
        ulong commandBuffer,
        AmprEngine engine,
        uint priority,
        Action<CpuContext, int, uint>? onQueuedCompletion,
        out AmprSubmission? submission,
        ulong completionResult = 0)
    {
        submission = null;
        var started = _traceAmpr ? Stopwatch.GetTimestamp() : 0;
        var status = TryCaptureCommands(ctx, commandBuffer, out var captured);
        if (status != (int)OrbisGen2Result.ORBIS_GEN2_OK)
        {
            return status;
        }

        // The result of a buffer of mappings is success until the buffer ends.
        if (engine == AmprEngine.Amm && completionResult != 0 && !ctx.TryWriteUInt64(completionResult, 0))
        {
            return KernelEfault;
        }

        var queue = _commandQueues.GetOrAdd(
            (engine, priority),
            static key => new CommandQueue(key.Engine, $"SharpEmu-AMPR {key.Engine} {key.Priority}"));
        captured!.Priority = priority;
        submission = queue.Submit(ctx, captured, onQueuedCompletion, mayRunInline: engine == AmprEngine.Apr ? !AsyncAprBuffers
            : captured.AmmCommands.Length <= MaxMappingsOnSubmitter, completionResult);
        if (submission.CompletedInline && engine == AmprEngine.Apr)
        {
            ReportAprFailure(commandBuffer, submission.ExecutionResult, submission.ErrorOffset);
        }

        if (_traceAmpr)
        {
            AmprActivity.Submitted(submission.CompletedInline, Stopwatch.GetTimestamp() - started);
        }

        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    // A map or unmap takes 20 to 100 microseconds, the hand-over to the queue's thread about as long as one of them.
    private const int MaxMappingsOnSubmitter = 4;

    // A failed read stops its buffer before the address writes that report completion, so the title waits for the
    // request forever; say so once in a while.
    private static void ReportAprFailure(ulong commandBuffer, int executionResult, uint errorOffset)
    {
        if (executionResult == (int)OrbisGen2Result.ORBIS_GEN2_OK)
        {
            return;
        }

        var count = Interlocked.Increment(ref _aprFailureReports);
        if (count <= 32 || (count & 0x3FF) == 0)
        {
            Console.Error.WriteLine(
                $"[LOADER][ERROR] ampr.apr command failed: buffer=0x{commandBuffer:X16} offset=0x{errorOffset:X} " +
                $"result=0x{executionResult:X8} count={count}");
        }
    }

    // With SHARPEMU_LOG_AMPR=1, once a second: the buffers submitted and how many ran on the submitting thread, the
    // time submits took on the submitting threads, the buffers run on queue threads and their time, the file reads
    // with their bytes and host time, and how often a command waited for earlier work on its memory, with the time
    // queue threads waited.
    private static class AmprActivity
    {
        private static long _windowStart = Stopwatch.GetTimestamp();
        private static long _submits;
        private static long _inline;
        private static long _submitTicks;
        private static long _queued;
        private static long _queuedTicks;
        private static long _reads;
        private static long _readBytes;
        private static long _readTicks;
        private static long _held;
        private static long _heldTicks;

        public static void Submitted(bool inline, long ticks)
        {
            Interlocked.Increment(ref _submits);
            if (inline) Interlocked.Increment(ref _inline);
            Interlocked.Add(ref _submitTicks, ticks);
            ReportIfDue();
        }

        public static void Ran(long ticks)
        {
            Interlocked.Increment(ref _queued);
            Interlocked.Add(ref _queuedTicks, ticks);
            ReportIfDue();
        }

        public static void Read(ulong bytes, long ticks)
        {
            Interlocked.Increment(ref _reads);
            Interlocked.Add(ref _readBytes, unchecked((long)bytes));
            Interlocked.Add(ref _readTicks, ticks);
        }

        public static void Held(long ticks)
        {
            Interlocked.Increment(ref _held);
            Interlocked.Add(ref _heldTicks, ticks);
        }

        private static double Milliseconds(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

        private static void ReportIfDue()
        {
            var now = Stopwatch.GetTimestamp();
            var start = Volatile.Read(ref _windowStart);
            if (now - start < Stopwatch.Frequency || Interlocked.CompareExchange(ref _windowStart, now, start) != start)
            {
                return;
            }

            var reads = ReadPieceActivity(resetPeak: true);
            Console.Error.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"[PERF][AMPR] window_ms={Milliseconds(now - start):F0} submits={Interlocked.Exchange(ref _submits, 0)} " +
                $"inline={Interlocked.Exchange(ref _inline, 0)} submit_ms={Milliseconds(Interlocked.Exchange(ref _submitTicks, 0)):F1} " +
                $"queued={Interlocked.Exchange(ref _queued, 0)} queued_ms={Milliseconds(Interlocked.Exchange(ref _queuedTicks, 0)):F1} " +
                $"reads={Interlocked.Exchange(ref _reads, 0)} read_mb={Interlocked.Exchange(ref _readBytes, 0) / 1048576.0:F1} " +
                $"reads_in_flight={reads.Active} reads_in_flight_peak={reads.Peak} read_pieces_queued={reads.Pending} read_ms={Milliseconds(Interlocked.Exchange(ref _readTicks, 0)):F1} held={Interlocked.Exchange(ref _held, 0)} " +
                $"held_ms={Milliseconds(Interlocked.Exchange(ref _heldTicks, 0)):F1} async={(AsyncAprBuffers ? 1 : 0)}"));
        }
    }

    // Always on and cheap (a few submissions per frame): per render-profile report, the buffers submitted to each engine,
    // the time from submit to completion (average and longest), the most buffers outstanding at once, and the file reads
    // with their bytes and longest issue-to-publish time. No decompression stage exists: reads return the stored bytes.
    private static class IoStats
    {
        private static readonly object Gate = new();
        private static readonly long[] Submitted = new long[2];
        private static readonly long[] Completed = new long[2];
        private static readonly long[] LatencyTicks = new long[2];
        private static readonly long[] LongestTicks = new long[2];
        private static readonly int[] Outstanding = new int[2];
        private static readonly int[] Peak = new int[2];
        private static long _reads;
        private static long _readBytes;
        private static long _longestReadTicks;

        public static void Submit(AmprEngine engine)
        {
            var i = (int)engine;
            lock (Gate)
            {
                Submitted[i]++;
                Peak[i] = Math.Max(Peak[i], ++Outstanding[i]);
            }
        }

        public static void Complete(AmprEngine engine, long ticks)
        {
            var i = (int)engine;
            lock (Gate)
            {
                Completed[i]++;
                Outstanding[i]--;
                LatencyTicks[i] += ticks;
                LongestTicks[i] = Math.Max(LongestTicks[i], ticks);
            }
        }

        public static void Read(ulong bytes, long ticks)
        {
            lock (Gate)
            {
                _reads++;
                _readBytes += unchecked((long)bytes);
                _longestReadTicks = Math.Max(_longestReadTicks, ticks);
            }
        }

        private static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

        // Null when the window had no AMPR work at all.
        public static string? TakeReport()
        {
            var text = new System.Text.StringBuilder("[PERF][AMPR_IO]");
            lock (Gate)
            {
                if (Submitted[0] + Submitted[1] + Completed[0] + Completed[1] + Outstanding[0] + Outstanding[1] + _reads == 0)
                {
                    return null;
                }

                foreach (var engine in new[] { AmprEngine.Apr, AmprEngine.Amm })
                {
                    var i = (int)engine;
                    var name = engine == AmprEngine.Apr ? "apr" : "amm";
                    text.Append(CultureInfo.InvariantCulture,
                        $" {name}_submits={Submitted[i]} {name}_done={Completed[i]} {name}_in_flight={Outstanding[i]} " +
                        $"{name}_in_flight_peak={Peak[i]} {name}_latency_avg_ms={(Completed[i] == 0 ? 0 : Ms(LatencyTicks[i]) / Completed[i]):F1} " +
                        $"{name}_latency_max_ms={Ms(LongestTicks[i]):F1}");
                    Submitted[i] = Completed[i] = LatencyTicks[i] = LongestTicks[i] = 0;
                    Peak[i] = Outstanding[i];
                }

                text.Append(CultureInfo.InvariantCulture,
                    $" reads={_reads} read_mb={_readBytes / 1048576.0:F1} read_max_ms={Ms(_longestReadTicks):F1}");
                _reads = _readBytes = _longestReadTicks = 0;
            }

            return text.ToString();
        }
    }

    internal static string? TakeIoReport() => IoStats.TakeReport();

    internal sealed class AmprSubmission
    {
        private readonly ManualResetEventSlim _completed = new();
        private readonly AmprEngine _engine;
        private readonly long _submitted = Stopwatch.GetTimestamp();

        internal AmprSubmission(AmprEngine engine)
        {
            _engine = engine;
            IoStats.Submit(engine);
        }

        public int ExecutionResult { get; private set; }

        public uint ErrorOffset { get; private set; }

        // The buffer ran on the thread that submitted it, before the submission returned.
        public bool CompletedInline { get; private set; }

        public bool IsCompleted => _completed.IsSet;

        public void Wait() => _completed.Wait();

        public bool Wait(TimeSpan timeout) => _completed.Wait(timeout);

        internal void Complete(int executionResult, uint errorOffset, bool inline)
        {
            ExecutionResult = executionResult;
            ErrorOffset = errorOffset;
            CompletedInline = inline;
            IoStats.Complete(_engine, Stopwatch.GetTimestamp() - _submitted);
            _completed.Set();
        }
    }

    // The AMPR engine runs the buffers of one queue in order, and a buffer that waits for an address holds the queue,
    // not the thread that submitted it: titles submit reads that wait for work they submit later. A buffer that may run
    // inline runs on the submitting thread while the queue is idle and every wait it reaches is already met. From the
    // first wait that is not, the rest of it and every later buffer of the queue run in order on the queue's own thread.
    private sealed class CommandQueue(AmprEngine engine, string name)
    {
        private readonly object _gate = new();
        private readonly Queue<QueuedRun> _pending = new();
        private readonly QueueOrder _order = SubmissionOrder.Register(name);
        private Thread? _worker;

        public AmprSubmission Submit(
            CpuContext ctx,
            CapturedCommands captured,
            Action<CpuContext, int, uint>? onQueuedCompletion,
            bool mayRunInline,
            ulong completionResult)
        {
            var submission = new AmprSubmission(engine);
            lock (_gate)
            {
                // A dependency must take the same place as its buffer in this queue's execution order.
                captured.Ordered = SubmissionOrder.Admit(ctx.Memory, captured, _order, completionResult);
                var next = 0;
                if (mayRunInline && _pending.Count == 0 &&
                    RunCommands(ctx, captured, ref next, stopAtUnmetWait: true, out var executionResult, out var errorOffset))
                {
                    // A result written on completion is the buffer's last write: it lands before the buffer leaves the order.
                    if (completionResult != 0)
                    {
                        onQueuedCompletion?.Invoke(ctx, executionResult, errorOffset);
                    }

                    SubmissionOrder.Complete(captured.Ordered);
                    submission.Complete(executionResult, errorOffset, inline: true);
                    return submission;
                }

                // The submitting thread goes on using its context, so the queue's thread gets its own.
                var context = new CpuContext(ctx.Memory, ctx.TargetGeneration)
                {
                    FsBase = ctx.FsBase,
                    GsBase = ctx.GsBase,
                };
                _pending.Enqueue(new QueuedRun(context, captured, next, onQueuedCompletion, submission));
                if (_worker is null)
                {
                    _worker = new Thread(Drain) { IsBackground = true, Name = name };
                    _worker.Start();
                }
                else
                {
                    Monitor.PulseAll(_gate);
                }
            }

            return submission;
        }

        private void Drain()
        {
            while (true)
            {
                QueuedRun run;
                lock (_gate)
                {
                    while (_pending.Count == 0)
                    {
                        Monitor.Wait(_gate);
                    }

                    run = _pending.Peek();
                }

                // The run stays queued until it ends, so a buffer submitted meanwhile queues behind it.
                var next = run.Next;
                var started = _traceAmpr ? Stopwatch.GetTimestamp() : 0;
                RunCommands(run.Context, run.Commands, ref next, stopAtUnmetWait: false, out var executionResult, out var errorOffset);
                if (_traceAmpr)
                {
                    AmprActivity.Ran(Stopwatch.GetTimestamp() - started);
                }

                if (engine == AmprEngine.Apr)
                {
                    ReportAprFailure(run.Commands.CommandBuffer, executionResult, errorOffset);
                }

                // The completion's result is a pending write of the buffer until it is written.
                run.OnQueuedCompletion?.Invoke(run.Context, executionResult, errorOffset);
                SubmissionOrder.Complete(run.Commands.Ordered);
                run.Submission.Complete(executionResult, errorOffset, inline: false);
                lock (_gate)
                {
                    _pending.Dequeue();
                }
            }
        }
    }

    // The memory a submitted buffer reads into or maps, in its address space, and its place in submission order.
    private readonly record struct OrderedRange(int Record, ulong Start, ulong End, bool Mapping);

    // A write a buffer has still to make, at its record: a counter write, eight bytes at a virtual address, or (Result) the
    // result written at an address when the buffer ends, whose value is not known before.
    private readonly record struct OrderedWrite(int Record, ulong Address, ulong Value, CounterCommand? Counter, bool Result);

    // What a queue's thread waits on: a counter, or eight bytes at a virtual address of Memory.
    private readonly record struct ParkedWait(ICpuMemory? Memory, WaitAddressCommand? Address, CounterCommand? Counter);

    private sealed class OrderedWork(
        object space, long sequence, QueueOrder queue, OrderedRange[] ranges, OrderedWrite[] writes, ulong low, ulong high)
    {
        public object Space { get; } = space;
        public long Sequence { get; } = sequence;
        public QueueOrder Queue { get; } = queue;
        public OrderedRange[] Ranges { get; } = ranges;
        public OrderedWrite[] Writes { get; } = writes;
        public int FirstPending;
        // The records before it have run, so their writes are made.
        public int NextRecord;
        public ulong Low { get; } = low;
        public ulong High { get; } = high;
    }

    // A queue's state in the submission order, kept under its lock: its unfinished buffers that write, and what its
    // thread is stopped on, if anything: an unmet wait, or a command of Held waiting for earlier work on
    // [HeldStart, HeldEnd).
    private sealed class QueueOrder(string name)
    {
        public string Name { get; } = name;
        public readonly List<OrderedWork> Writers = [];
        public ParkedWait? Parked;
        public OrderedWork? Held;
        public ulong HeldStart;
        public ulong HeldEnd;
        public bool HeldUnmap;
    }

    // Two holds across engines and queues, for work on the same memory:
    // - A change that takes pages' backing away waits for an earlier buffer's pending read of them (TakenPagesOf). Titles
    //   evict pages whose reads are still queued and count on the read landing first: a read that runs after the unmap
    //   faults before its status write, and the title waits for that status forever.
    // - A read waits for an earlier pending mapping change of its pages, so a read submitted after a change the first
    //   hold delays does not pass it.
    // Earlier work holds a command only while it can finish without it (Progressing): titles submit reads that wait on a
    // counter which a later buffer writes once it has committed the reads' pages again. Earlier work that only a writer
    // no pending work shows can let finish (the guest CPU, a buffer not submitted yet) holds a command for at most
    // FloorTicks; the command then goes on as it would without the order.
    private static class SubmissionOrder
    {
        private static readonly object _gate = new();
        // Unfinished buffers that read or map, in submission order.
        private static readonly List<OrderedWork> _pending = [];
        private static readonly List<QueueOrder> _queues = [];
        private static readonly long FloorTicks = Stopwatch.Frequency;
        private static long _sequence;
        private static int _floorReports;

        // Visible: held by earlier work that pending work shows can finish. Presumed: only by earlier work that can
        // finish if a writer no pending work shows comes.
        private enum Hold { None, Visible, Presumed }

        public static QueueOrder Register(string name)
        {
            lock (_gate)
            {
                var queue = new QueueOrder(name);
                _queues.Add(queue);
                return queue;
            }
        }

        // completionResult: where the submission writes its result when the buffer ends, after its last record.
        public static OrderedWork Admit(ICpuMemory space, CapturedCommands commands, QueueOrder queue, ulong completionResult)
        {
            var ranges = new List<OrderedRange>(commands.ReadCommands.Length + commands.AmmCommands.Length);
            var writes = new List<OrderedWrite>(commands.WriteAddressCommands.Length + commands.CounterCommands.Length);
            for (var i = 0; i < commands.Order.Length; i++)
            {
                var entry = commands.Order[i];
                if (entry.Kind == 0)
                {
                    var read = commands.ReadCommands[entry.Index];
                    if (read.Size != 0)
                        ranges.Add(new(i, read.Destination, End(read.Destination, read.Size), false));
                }
                else if (entry.Kind == 4)
                {
                    var map = commands.AmmCommands[entry.Index];
                    ranges.Add(new(i, map.Address, End(map.Address, map.Size), true));
                    if (map.Kind is AmmCommandKind.Remap or AmmCommandKind.MultiMap or AmmCommandKind.RemapIntoPrt)
                        ranges.Add(new(i, map.Source, End(map.Source, map.Size), true));
                }
                else if (entry.Kind == 2)
                {
                    var write = commands.WriteAddressCommands[entry.Index];
                    writes.Add(new(i, write.Address, write.Value, null, false));
                }
                else if (entry.Kind == 5 && !commands.CounterCommands[entry.Index].IsWait)
                {
                    writes.Add(new(i, 0, 0, commands.CounterCommands[entry.Index], false));
                }
            }

            if (completionResult != 0)
                writes.Add(new(ResultRecord, completionResult, 0, null, true));

            space = Inner(space);
            var low = ulong.MaxValue;
            ulong high = 0;
            foreach (var range in ranges)
            {
                low = Math.Min(low, range.Start);
                high = Math.Max(high, range.End);
            }

            lock (_gate)
            {
                var work = new OrderedWork(space, ++_sequence, queue, ranges.ToArray(), writes.ToArray(), low, high);
                if (ranges.Count != 0)
                    _pending.Add(work);
                if (writes.Count != 0)
                {
                    // A held command looks again: the new buffer may be what its earlier work waits for.
                    queue.Writers.Add(work);
                    Monitor.PulseAll(_gate);
                }

                return work;
            }
        }

        public static ParkedWait WaitOn(ICpuMemory memory, WaitAddressCommand command) => new(Inner(memory), command, null);

        public static ParkedWait WaitOn(CounterCommand command) => new(null, null, command);

        // True when no earlier unfinished buffer holds the range: a pending mapping change of it, for a read, or a
        // pending read of it, for a change that takes its pages. With waive, earlier work that cannot finish while the
        // command waits does not hold it.
        public static bool IsClear(OrderedWork? work, int record, ulong address, ulong size, bool unmap, bool waive)
        {
            if (work is null || size == 0) return true;
            lock (_gate) return HoldOf(work, record, address, End(address, size), unmap, waive) == Hold.None;
        }

        public static void WaitUntilClear(OrderedWork? work, int record, ulong address, ulong size, bool unmap)
        {
            if (work is null || size == 0) return;
            var end = End(address, size);
            lock (_gate)
            {
                var hold = HoldOf(work, record, address, end, unmap, waive: true);
                if (hold == Hold.None) return;
                var queue = work.Queue;
                (queue.Held, queue.HeldStart, queue.HeldEnd, queue.HeldUnmap) = (work, address, end, unmap);
                Monitor.PulseAll(_gate);
                try
                {
                    // Looks again at least once per floor period: a store of the guest CPU wakes nothing here.
                    var presumedSince = 0L;
                    while (hold != Hold.None)
                    {
                        var now = Stopwatch.GetTimestamp();
                        presumedSince = hold == Hold.Visible ? 0 : presumedSince == 0 ? now : presumedSince;
                        var left = hold == Hold.Visible ? FloorTicks : FloorTicks - (now - presumedSince);
                        if (left <= 0)
                        {
                            if (Interlocked.Increment(ref _floorReports) <= 64)
                            {
                                Console.Error.WriteLine(
                                    $"[LOADER][WARN] ampr.order_floor queue='{queue.Name}' record={record} {(unmap ? "unmap" : "read")}=0x{address:X}+0x{size:X} " +
                                    $"held_ms={(now - presumedSince) * 1000 / Stopwatch.Frequency}: the earlier work it waits for is parked on a wait " +
                                    "no pending work meets; it goes on");
                            }

                            return;
                        }

                        Monitor.Wait(_gate, (int)Math.Max(1, left * 1000 / Stopwatch.Frequency));
                        hold = HoldOf(work, record, address, end, unmap, waive: true);
                    }
                }
                finally
                {
                    queue.Held = null;
                }
            }
        }

        // Both engines publish records in command order. A remap can own two ranges at this cursor.
        public static void Retire(OrderedWork? work, int record)
        {
            if (work is null) return;
            lock (_gate)
            {
                var first = work.FirstPending;
                while (work.FirstPending < work.Ranges.Length && work.Ranges[work.FirstPending].Record <= record)
                    work.FirstPending++;
                if (work.FirstPending == first) return;
                if (work.FirstPending == work.Ranges.Length) _pending.Remove(work);
                Monitor.PulseAll(_gate);
            }
        }

        // The record has run, and every record before it: their writes are made.
        public static void Ran(OrderedWork? work, int record)
        {
            if (work is not null && record >= work.NextRecord)
                Volatile.Write(ref work.NextRecord, record + 1);
        }

        // The buffer ended, whether it ran to its end or stopped at a failed command, and its completion has written its
        // result.
        public static void Complete(OrderedWork? work)
        {
            if (work is null) return;
            lock (_gate)
            {
                var removed = work.FirstPending < work.Ranges.Length && _pending.Remove(work);
                removed |= work.Writes.Length != 0 && work.Queue.Writers.Remove(work);
                if (removed) Monitor.PulseAll(_gate);
            }
        }

        // The queue's thread waits on a wait that is not met, until the scope ends: commands held behind its work look
        // again.
        public static Parking Park(OrderedWork? work, ParkedWait wait)
        {
            if (work is not null)
            {
                lock (_gate)
                {
                    work.Queue.Parked = wait;
                    Monitor.PulseAll(_gate);
                }
            }

            return new Parking(work);
        }

        public readonly struct Parking(OrderedWork? work) : IDisposable
        {
            public void Dispose()
            {
                if (work is null) return;
                lock (_gate) work.Queue.Parked = null;
            }
        }

        private static Hold HoldOf(OrderedWork work, int record, ulong start, ulong end, bool unmap, bool waive)
        {
            HashSet<QueueOrder>? visible = null, presumed = null;
            var hold = Hold.None;
            foreach (var earlier in _pending)
            {
                if (earlier.Sequence >= work.Sequence) break;
                if (!Holds(earlier, work, start, end, unmap, 0)) continue;
                if (!waive) return Hold.Visible;
                visible ??= Progressing(work, record, presume: false, null);
                if (visible.Contains(earlier.Queue)) return Hold.Visible;
                presumed ??= Progressing(work, record, presume: true, visible);
                if (presumed.Contains(earlier.Queue)) hold = Hold.Presumed;
            }

            return hold;
        }

        // The queues that can go on while the command at record of blocked waits (a least fixed point; its own queue
        // cannot): a running queue; a parked queue whose wait is met now, that pending work of a queue in the set may
        // meet, or (presume) that no pending work may meet; a held queue whose holders are all of queues in the set, or
        // records of blocked before the command, which land without it.
        private static HashSet<QueueOrder> Progressing(OrderedWork blocked, int record, bool presume, HashSet<QueueOrder>? seed)
        {
            var set = seed is null ? new HashSet<QueueOrder>() : new HashSet<QueueOrder>(seed);
            for (var changed = true; changed;)
            {
                changed = false;
                foreach (var queue in _queues)
                {
                    if (!ReferenceEquals(queue, blocked.Queue) && !set.Contains(queue) && CanProgress(queue, blocked, record, set, presume))
                    {
                        set.Add(queue);
                        changed = true;
                    }
                }
            }

            return set;
        }

        private static bool CanProgress(QueueOrder queue, OrderedWork blocked, int record, HashSet<QueueOrder> set, bool presume)
        {
            if (queue.Parked is { } wait)
            {
                if (IsMet(wait)) return true;
                var releasable = false;
                foreach (var other in _queues)
                {
                    if (ReferenceEquals(other, queue) || !MayRelease(other, wait)) continue;
                    if (set.Contains(other)) return true;
                    releasable = true;
                }

                return presume && !releasable;
            }

            if (queue.Held is not { } held) return true;
            foreach (var earlier in _pending)
            {
                if (earlier.Sequence >= held.Sequence) break;
                if (Holds(earlier, held, queue.HeldStart, queue.HeldEnd, queue.HeldUnmap, ReferenceEquals(earlier, blocked) ? record : 0) &&
                    (ReferenceEquals(earlier.Queue, blocked.Queue) || !set.Contains(earlier.Queue)))
                    return false;
            }

            return true;
        }

        // An earlier buffer holds a read with a pending mapping change of the range, and a change that takes the range's
        // pages with a pending read of it, at record from or later.
        private static bool Holds(OrderedWork earlier, OrderedWork work, ulong start, ulong end, bool unmap, int from)
        {
            if (!ReferenceEquals(earlier.Space, work.Space) || earlier.High <= start || end <= earlier.Low) return false;
            for (var i = earlier.FirstPending; i < earlier.Ranges.Length; i++)
            {
                var range = earlier.Ranges[i];
                if (range.Record >= from && range.Mapping != unmap && range.Start < end && start < range.End) return true;
            }

            return false;
        }

        // Whether the wait is met now, so its queue goes on without any write. An address that cannot be read stops the
        // queue's buffer at a fault, which ends it too.
        private static bool IsMet(ParkedWait wait)
        {
            if (wait.Counter is { } counter) return IsCounterWaitMet(counter);
            var command = wait.Address!;
            Span<byte> value = stackalloc byte[sizeof(ulong)];
            return !wait.Memory!.TryRead(command.Address, value) ||
                IsWaitConditionSatisfied(BinaryPrimitives.ReadUInt64LittleEndian(value), command.Reference, command.Compare);
        }

        // Whether pending work of the queue may meet the wait. For a counter: its pending writes of the waited field
        // applied in order to the field's value now, or one that changes part of the field. For an address: a write of a
        // meeting value to the same eight bytes, one that overlaps them in part, a result, whose value is not known
        // before, or a read into them. Addresses compare by the memory behind them now, so a write through an alias of a
        // page meets a wait on the page.
        private static bool MayRelease(QueueOrder queue, ParkedWait wait)
        {
            if (wait.Counter is { } waited)
            {
                var (start, length) = CounterBytes(waited);
                lock (_counterGate)
                {
                    var value = ReadCounterLocked(waited.Counter, waited.Access);
                    foreach (var work in queue.Writers)
                    {
                        foreach (var write in work.Writes)
                        {
                            if (write.Record < Volatile.Read(ref work.NextRecord) || write.Counter is not { } counter) continue;
                            var (writeStart, writeLength) = CounterBytes(counter);
                            if (writeStart >= start + length || start >= writeStart + writeLength) continue;
                            if (writeStart != start || writeLength != length) return true;
                            value = CounterResult(value, counter);
                            if (CounterValueMeets(value, waited)) return true;
                        }
                    }
                }

                return false;
            }

            var target = wait.Address!;
            var key = Canonical(target.Address);
            foreach (var work in queue.Writers)
            {
                if (!ReferenceEquals(work.Space, wait.Memory)) continue;
                foreach (var write in work.Writes)
                {
                    if (write.Record < Volatile.Read(ref work.NextRecord) || write.Counter is not null) continue;
                    var address = Canonical(write.Address);
                    var distance = address > key ? address - key : key - address;
                    if (distance < sizeof(ulong) &&
                        (write.Result || distance != 0 || IsWaitConditionSatisfied(write.Value, target.Reference, target.Compare)))
                        return true;
                }
            }

            foreach (var work in _pending)
            {
                if (ReferenceEquals(work.Queue, queue) && ReferenceEquals(work.Space, wait.Memory) &&
                    Holds(work, work, target.Address, End(target.Address, sizeof(ulong)), unmap: true, 0))
                    return true;
            }

            return false;
        }

        // An address the AMM maps is known by the direct memory behind it now.
        private static ulong Canonical(ulong address) =>
            TryGetAmmBacking(address, out var backing) ? backing | AmmBackingKey : address;

        // Each native guest thread has its own access tracker over the shared virtual memory.
        private static ICpuMemory Inner(ICpuMemory memory)
        {
            while (memory is ICpuMemoryWrapper wrapper && !ReferenceEquals(memory, wrapper.Inner))
                memory = wrapper.Inner;
            return memory;
        }

        public static ulong End(ulong address, ulong size) => size > ulong.MaxValue - address ? ulong.MaxValue : address + size;
    }

    // The record of the result a submission writes when its buffer ends: after every command.
    private const int ResultRecord = int.MaxValue;

    private sealed record QueuedRun(
        CpuContext Context,
        CapturedCommands Commands,
        int Next,
        Action<CpuContext, int, uint>? OnQueuedCompletion,
        AmprSubmission Submission);
}
