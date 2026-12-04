// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE;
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
    // onQueuedCompletion runs only for a buffer that finished on the queue's thread, with that thread's context.
    internal static int SubmitCommandBuffer(
        CpuContext ctx,
        ulong commandBuffer,
        AmprEngine engine,
        uint priority,
        Action<CpuContext, int, uint>? onQueuedCompletion,
        out AmprSubmission? submission)
    {
        submission = null;
        var started = _traceAmpr ? Stopwatch.GetTimestamp() : 0;
        var status = TryCaptureCommands(ctx, commandBuffer, out var captured);
        if (status != (int)OrbisGen2Result.ORBIS_GEN2_OK)
        {
            return status;
        }

        var queue = _commandQueues.GetOrAdd(
            (engine, priority),
            static key => new CommandQueue(key.Engine, $"SharpEmu-AMPR {key.Engine} {key.Priority}"));
        captured!.Priority = priority;
        submission = queue.Submit(ctx, captured, onQueuedCompletion, mayRunInline: engine != AmprEngine.Apr || !AsyncAprBuffers,
            completionResult);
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
        private Thread? _worker;

        public AmprSubmission Submit(
            CpuContext ctx,
            CapturedCommands captured,
            Action<CpuContext, int, uint>? onQueuedCompletion,
            bool mayRunInline,
            ulong completionResult)
        {
            var submission = new AmprSubmission();
            lock (_gate)
            {
                var next = 0;
                if (mayRunInline && _pending.Count == 0 &&
                    RunCommands(ctx, captured, ref next, stopAtUnmetWait: true, out var executionResult, out var errorOffset))
                {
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
                    Monitor.Pulse(_gate);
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
                run.Submission.Complete(executionResult, errorOffset, inline: false);
                lock (_gate)
                {
                    _pending.Dequeue();
                }
            }
        }
    }

    private sealed record QueuedRun(
        CpuContext Context,
        CapturedCommands Commands,
        int Next,
        Action<CpuContext, int, uint>? OnQueuedCompletion,
        AmprSubmission Submission);
}
