// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.VideoOut;

namespace SharpEmu.Libs.Gpu.GpuCommands;

public enum IdleOutcome
{
    Completed,
    Cancelled,
    Failed,
}

public readonly record struct BlockedSnapshot(int Outstanding, double OldestAgeMilliseconds, ulong SampleWaitAddress, int SampleQueueId);

public enum SliceResult
{
    NoWork,
    AllBlocked,
    Progressed,
    BlockedWithoutProgress,
    Completed,
}

// Submissions of every queue; one thread runs the slices, other threads enqueue and wait.
public sealed partial class CommandStreamQueue
{
    private sealed record ControlBarrier(ulong CutoffOrdinal, Action Work, Action Cancel);

    public const int ComputeQueueCount = 56;
    public const int QueueCount = 1 + ComputeQueueCount;
    public const int AllBlockedRetryMilliseconds = 100;
    // One boundary may run ahead; explicit zero keeps the synchronous diagnostic mode.
    public static readonly int DefaultBoundariesInFlight =
        Environment.GetEnvironmentVariable("SHARPEMU_SUSPEND_POINTS_IN_FLIGHT") == "0" ? 0 : 1;

    private readonly ICommandStreamHost _host;
    private readonly object _gate = new();
    private readonly LinkedList<CommandSubmission>[] _queues = new LinkedList<CommandSubmission>[QueueCount];
    private readonly GpuCommandInterpreter?[] _interpreters = new GpuCommandInterpreter?[QueueCount];
    private readonly Queue<ControlBarrier> _controlBarriers = new();
    // Per queue: the admission order before which the release at its head waits for compute work, or 0, and its checks since that
    // work last got on.
    private readonly ulong[] _waitingReleases = new ulong[QueueCount];
    private readonly int[] _releaseChecks = new int[QueueCount];
    private readonly List<CommandSubmission> _olderHeads = [];
    private int _nextQueue;
    // The queue of the last slice, or -1 when that was a flip preparation or a frame boundary.
    private int _lastListQueue = -1;
    private int _submissionCount;
    private ulong _admissionOrdinal;
    private bool _accepting = true;
    private bool _stopping;
    private bool _processing;
    private bool _graphicsDone;
    private ulong _submitId;
    private ulong _lastCompletedGpuTick;
    private int _doneCount;
    private int _pendingBoundaries;
    private IdleOutcome _outcome = IdleOutcome.Completed;
    private Thread? _processingThread;

    private readonly int _boundariesInFlight;
    private readonly Action _acknowledgeFrameBoundary;

    // SHARPEMU_END_OF_PIPE_SOFT_WAITS: every queue's releases; null when off. Tests set it before the first interpreter.
    private EndOfPipeLandings? _landings = EndOfPipeLandings.Configured ? new EndOfPipeLandings() : null;

    internal EndOfPipeLandings? Landings
    {
        get => _landings;
        set
        {
            lock (_gate)
            {
                _landings = value;
                foreach (var interpreter in _interpreters)
                {
                    if (interpreter is not null) interpreter.Landings = value;
                }
            }
        }
    }

    public CommandStreamQueue(ICommandStreamHost host) : this(host, DefaultBoundariesInFlight)
    {
    }

    public CommandStreamQueue(ICommandStreamHost host, int boundariesInFlight)
    {
        _host = host;
        _acknowledgeFrameBoundary = AcknowledgeFrameBoundary;
        _boundariesInFlight = Math.Max(0, boundariesInFlight);
        for (var index = 0; index < QueueCount; index++)
        {
            _queues[index] = new LinkedList<CommandSubmission>();
        }
    }

    public ulong SubmissionsStarted { get; private set; }

    public ulong SlicesRun { get; private set; }

    public ulong BlockedRetries { get; private set; }

    public int FrameNumber => Volatile.Read(ref _doneCount);

    public bool IsStopping
    {
        get
        {
            lock (_gate)
            {
                return _stopping;
            }
        }
    }

    public bool HasPending
    {
        get
        {
            lock (_gate)
            {
                return _submissionCount != 0 || _controlBarriers.Count != 0;
            }
        }
    }

    public int PendingSubmissionCount
    {
        get
        {
            lock (_gate)
            {
                return _submissionCount;
            }
        }
    }

    public bool HasUnblockedPending
    {
        get
        {
            lock (_gate)
            {
                return HasRunnableWorkLocked();
            }
        }
    }

    public GpuCommandInterpreter GetInterpreter(int queueId)
    {
        if (queueId < 0 || queueId >= QueueCount)
        {
            throw _host.Fatal($"The queue id is outside the queue table: queue={queueId}.");
        }

        lock (_gate)
        {
            return _interpreters[queueId] ??= new GpuCommandInterpreter(_host, queueId, queueId == 0 ? 0 : GpuCommandInterpreter.ComputeQueueBase + queueId - 1)
            {
                Landings = _landings,
            };
        }
    }

    public void EnqueueGraphics(ulong address, uint dwordCount, ulong submissionId, object? payload)
    {
        if (dwordCount == 0)
        {
            return;
        }

        lock (_gate)
        {
            var submission = new CommandSubmission(CommandSubmissionKind.Graphics, 0, address, dwordCount, submissionId, payload)
            {
                ResetInterpreter = _graphicsDone,
            };
            _graphicsDone = false;
            EnqueueLocked(submission);
        }
    }

    // Compute queues are addressed 0x20 to 0x57; queue id 1 is the first of them.
    public void EnqueueCompute(uint queue, ulong address, uint dwordCount, ulong submissionId, object? payload)
    {
        if (queue < GpuCommandInterpreter.ComputeQueueBase || queue >= GpuCommandInterpreter.ComputeQueueBase + ComputeQueueCount)
        {
            throw _host.Fatal($"The compute queue is outside the supported range: queue=0x{queue:X}.");
        }

        if (dwordCount == 0)
        {
            throw _host.Fatal($"A compute submission is empty: queue=0x{queue:X} address=0x{address:X16}.");
        }

        lock (_gate)
        {
            EnqueueLocked(new CommandSubmission(CommandSubmissionKind.Compute, (int)(queue - GpuCommandInterpreter.ComputeQueueBase) + 1, address, dwordCount, submissionId, payload));
        }
    }

    // Queues a video-out export flip behind the graphics submissions accepted before it.
    public bool TryEnqueueFlipPreparation(int handle, int index, ulong requestId)
    {
        lock (_gate)
        {
            if (!_accepting)
            {
                return false;
            }

            EnqueueLocked(new CommandSubmission(CommandSubmissionKind.FlipPreparation, 0, 0, 0, 0, null)
            {
                FlipHandle = handle,
                FlipIndex = index,
                FlipRequestId = requestId,
            });
            return true;
        }
    }

    private const int MaxStreamStores = 1024;
    // The dwords the stream stored last, each with the time of the guest by then (GuestClock). A release adds the graphics submission it lets
    // lists follow and what was there before (CommandStreamQueue.RunAhead.cs).
    private readonly Dictionary<ulong, (uint Value, long Time, uint? Before, ulong Followed)> _streamStores = [];

    // Called before the store, so that a step the guest takes because it saw the value is a later one.
    internal void NoteStreamStore(ulong address, ulong value, bool is64Bit)
    {
        ForgetStreamStores(address, is64Bit ? 8UL : 4UL);
        if ((address & 3) != 0) return;
        if (_streamStores.Count >= MaxStreamStores) _streamStores.Clear();
        var time = GuestClock.Now;
        _streamStores[address] = ((uint)value, time, null, 0);
        if (is64Bit) _streamStores[address + sizeof(uint)] = ((uint)(value >> 32), time, null, 0);
    }

    // Something else was stored there, or a wait found another value.
    internal void ForgetStreamStores(ulong address, ulong size)
    {
        if (size <= 64)
        {
            for (var dword = address & ~3UL; dword < address + size; dword += sizeof(uint)) _streamStores.Remove(dword);
            return;
        }

        foreach (var dword in _streamStores.Keys)
            if (dword < address + size && address < dword + sizeof(uint)) _streamStores.Remove(dword);
    }

    // Whether the stream stored this value after the newest step by which the guest handed over its own stores. The guest orders none of
    // them against such a label: to use one again, it takes the value back and hands that over before the stream waits for it.
    internal bool HoldsStreamStore(ulong address, ulong value, bool is64Bit, long handedOver)
    {
        return Holds(address, (uint)value) && (!is64Bit || Holds(address + sizeof(uint), (uint)(value >> 32)));

        bool Holds(ulong dword, uint word) => _streamStores.TryGetValue(dword, out var store) && store.Value == word && store.Time >= handedOver;
    }

    private void EnqueueLocked(CommandSubmission submission)
    {
        if (!_accepting)
        {
            if (_outcome != IdleOutcome.Failed)
            {
                throw new OperationCanceledException("The command stream has stopped accepting submissions.");
            }

            throw _host.Fatal($"The command stream no longer accepts submissions: queue={submission.QueueId} address=0x{submission.Address:X16}.");
        }

        submission.AdmissionOrdinal = ++_admissionOrdinal;
        submission.MadeAt = GuestClock.Step();
        _queues[submission.QueueId].AddLast(submission);
        _submissionCount++;
        if (submission.Kind is not (CommandSubmissionKind.FlipPreparation or CommandSubmissionKind.FrameBoundary))
            SubmissionFlowProfile.Record(SubmissionFlowProfile.EventKind.Enqueued, submission.QueueId,
                submission.SubmissionId, submission.Address, submission.DwordCount, _submissionCount);
        Monitor.PulseAll(_gate);
    }

    public bool TryEnqueueControlBarrier(Action work, Action cancel)
    {
        ArgumentNullException.ThrowIfNull(work);
        ArgumentNullException.ThrowIfNull(cancel);
        lock (_gate)
        {
            if (!_accepting)
            {
                return false;
            }

            _controlBarriers.Enqueue(new ControlBarrier(_admissionOrdinal, work, cancel));
            Monitor.PulseAll(_gate);
            return true;
        }
    }

    public IdleOutcome Done()
    {
        if (_processingThread == Thread.CurrentThread)
        {
            lock (_gate)
            {
                _graphicsDone = true;
                _doneCount++;
            }

            return IdleOutcome.Completed;
        }

        lock (_gate)
        {
            if (_outcome != IdleOutcome.Completed)
            {
                return _outcome;
            }

            _graphicsDone = true;
            if (!_accepting)
            {
                // Shutdown: no slice will run a queued boundary, so drain as before.
                while (_outcome == IdleOutcome.Completed && (_processing || _submissionCount != 0 || _pendingBoundaries != 0))
                {
                    Monitor.Wait(_gate);
                }

                _doneCount++;
                return _outcome;
            }

            _pendingBoundaries++;
            EnqueueLocked(new CommandSubmission(CommandSubmissionKind.FrameBoundary, 0, 0, 0, 0, null));
            while (_outcome == IdleOutcome.Completed && _pendingBoundaries > _boundariesInFlight)
            {
                Monitor.Wait(_gate);
            }

            return _outcome;
        }
    }

    // Returns once nothing is pending; a cancelled or failed queue reports that instead.
    public IdleOutcome WaitForIdle()
    {
        lock (_gate)
        {
            while (_outcome == IdleOutcome.Completed &&
                   (_processing || _submissionCount != 0 || _controlBarriers.Count != 0 || _pendingBoundaries != 0))
            {
                Monitor.Wait(_gate);
            }

            return _outcome;
        }
    }

    public void Wake()
    {
        lock (_gate)
        {
            Monitor.PulseAll(_gate);
        }
    }

    // Waits until a submission can run or the timeout passes; returns whether one can run.
    public bool WaitForWork(int timeoutMilliseconds)
    {
        lock (_gate)
        {
            if (HasRunnableWorkLocked() || _stopping)
            {
                return HasRunnableWorkLocked();
            }

            Monitor.Wait(_gate, timeoutMilliseconds);
            return HasRunnableWorkLocked();
        }
    }

    // Waits the whole interval unless a submission becomes runnable; stopping does not cut it short.
    public bool WaitForRetryInterval(int intervalMilliseconds)
    {
        lock (_gate)
        {
            var deadline = Environment.TickCount64 + intervalMilliseconds;
            while (!HasRunnableWorkLocked())
            {
                var remaining = deadline - Environment.TickCount64;
                if (remaining <= 0)
                {
                    return false;
                }

                Monitor.Wait(_gate, (int)remaining);
            }

            return true;
        }
    }

    // Publishes a failure: nothing runs any more and every waiter is released with Failed.
    public void Fail()
    {
        Action[] cancellations;
        lock (_gate)
        {
            FailLocked();
            cancellations = CancelControlBarriersLocked();
        }

        foreach (var cancel in cancellations)
            cancel();
    }

    private void FailLocked()
    {
        _outcome = IdleOutcome.Failed;
        _accepting = false;
        _stopping = true;
        DropAllLocked();
        _processing = false;
        Monitor.PulseAll(_gate);
    }

    // A completed GPU tick can make a blocked memory wait ready.
    public void NotifyCompletedGpuTick(ulong completedTick)
    {
        lock (_gate)
        {
            if (completedTick <= _lastCompletedGpuTick)
            {
                return;
            }

            _lastCompletedGpuTick = completedTick;
            RetryBlocked();
        }
    }

    // Retry notifications also cover a head temporarily removed by ProcessOne. A notification
    // between its predicate read and requeue must leave that head eligible for another read.
    private ulong _retryGeneration;

    public void NotifyPublicationCompleted()
    {
        lock (_gate)
        {
            _retryGeneration++;
            var retried = false;
            foreach (var queue in _queues)
                if (queue.First is { Value.Blocked: true } head)
                {
                    head.Value.Blocked = false;
                    retried = true;
                }
            if (retried) BlockedRetries++;
            Monitor.PulseAll(_gate);
        }
    }

    public void RetryBlocked()
    {
        lock (_gate)
        {
            _retryGeneration++;
            foreach (var queue in _queues)
            {
                if (queue.First is { } head)
                {
                    head.Value.Blocked = false;
                }
            }

            BlockedRetries++;
            Monitor.PulseAll(_gate);
        }
    }

    // A release lands after this many checks in which no work it waits for got on, even if some still looks runnable: work that keeps
    // being unblocked by other completions must not hold a release for ever.
    private const int MaxReleaseChecks = 256;

    internal ulong NextAdmissionOrdinal
    {
        get { lock (_gate) return _admissionOrdinal + 1; }
    }

    // For a release or a flip (GpuCommandInterpreter.YieldsToOlderWork) of the submission with the given order: whether compute work older
    // than it can still go on or, behind a graphics submission, a list that follows it (FindFollowers) and was admitted before the second
    // order. It runs first, without soft waits, and the release checks again. Work whose wait is unmet holds nothing up; where a look at the
    // wait cannot tell, the work runs once, and again after other work got on. What only the host holds back goes on by itself: with
    // nothing else to run, the release is blocked until something wakes the queues.
    internal bool YieldToOlderWork(int queueId, ulong admissionOrdinal, ulong admittedBefore, bool again, out bool blocked)
    {
        if (queueId == 0) FindFollowers(admissionOrdinal);
        _olderHeads.Clear();
        lock (_gate)
        {
            for (var other = 1; other < QueueCount; other++)
            {
                if (other != queueId && _queues[other].First is { } head && head.Value.AdmissionOrdinal < admittedBefore &&
                    (head.Value.AdmissionOrdinal < admissionOrdinal || head.Value.PassedOrdinal == admissionOrdinal)) _olderHeads.Add(head.Value);
            }
        }

        // Only this thread blocks a head or takes it away. A look at its wait reads the host, so the queues are not locked.
        if (!again) _releaseChecks[queueId] = 0;
        bool runs = false, held = false;
        foreach (var head in _olderHeads)
        {
            if (head.Blocked)
            {
                var interpreter = _interpreters[head.QueueId]!;
                held |= interpreter.HeldByHost;
                if (interpreter.HeldByHost || !(interpreter.MeetsWait() ?? _releaseChecks[queueId] == 0)) continue;
            }

            head.Blocked = false;
            head.Deferral = null;
            runs = true;
        }

        var waits = (runs || held) && _releaseChecks[queueId]++ < MaxReleaseChecks;
        _waitingReleases[queueId] = waits ? admittedBefore : 0;
        blocked = !runs;
        return waits;
    }

    // The queue pauses its submission until a predicate arrives (GpuCommandInterpreter.ConditionalExecutePacket). As at a release that
    // waits, the pause is ours, so what was handed in later does not run ahead of the submission (HeldByReleaseLocked).
    internal void HoldLaterWork(int queueId, ulong admissionOrdinal)
    {
        lock (_gate) _waitingReleases[queueId] = admissionOrdinal;
    }

    // A release waits for this submission (YieldToOlderWork).
    private bool ReleaseWaitsForLocked(CommandSubmission submission)
    {
        for (var queueId = 0; queueId < QueueCount; queueId++)
        {
            if (_waitingReleases[queueId] > submission.AdmissionOrdinal && _queues[queueId].First is { } head &&
                (head.Value.AdmissionOrdinal > submission.AdmissionOrdinal || head.Value.AdmissionOrdinal == submission.PassedOrdinal))
            {
                return true;
            }
        }

        return false;
    }

    // A release that waits (YieldToOlderWork) holds back the submissions admitted after its own: the pause is ours, and on the GPU the
    // releasing queue would have run on ahead of them. Only the lists that follow a graphics submission pass it. The oldest waiting release
    // is never held and waits for nothing that it holds back, so one of them always lands. While only the host holds back what a compute
    // release waits for, it is blocked itself and holds nobody: the graphics would idle behind it.
    private bool HeldByReleaseLocked(CommandSubmission submission)
    {
        for (var queueId = 0; queueId < QueueCount; queueId++)
        {
            if (_waitingReleases[queueId] != 0 && _queues[queueId].First is { } head &&
                head.Value.AdmissionOrdinal < submission.AdmissionOrdinal && head.Value.AdmissionOrdinal != submission.PassedOrdinal &&
                (queueId == 0 || !head.Value.Blocked))
            {
                return true;
            }
        }

        return false;
    }

    // Runs one slice of the next unblocked submission on the calling thread.
    public SliceResult ProcessOne()
    {
        CommandSubmission? submission = null;
        ControlBarrier? control = null;
        ulong retryGeneration;
        var mayDeferForLanding = false;
        ulong completedGpuTick = 0;
        lock (_gate)
        {
            retryGeneration = _retryGeneration;
            if (_processing)
            {
                throw _host.Fatal("The command stream queue is already processing a slice.");
            }

            if (IsControlBarrierReadyLocked())
            {
                control = _controlBarriers.Dequeue();
            }
            else
            {
                var selected = SelectQueueLocked();
                if (selected < 0)
                {
                    return _submissionCount != 0 ? SliceResult.AllBlocked : SliceResult.NoWork;
                }

                var queue = _queues[selected];
                submission = queue.First!.Value;
                queue.RemoveFirst();
                _submissionCount--;
                _nextQueue = (selected + 1) % QueueCount;
                _lastListQueue = IsMarker(submission) ? -1 : selected;
                _waitingReleases[selected] = 0;
                if (_landings is not null)
                {
                    mayDeferForLanding = HasOtherRunnableLocked(selected) && !ReleaseWaitsForLocked(submission);
                    completedGpuTick = _lastCompletedGpuTick;
                }
            }

            _processing = true;
            _processingThread = Thread.CurrentThread;
            if (submission is { Started: false } &&
                submission.Kind is not (CommandSubmissionKind.FlipPreparation or CommandSubmissionKind.FrameBoundary))
                SubmissionFlowProfile.Record(SubmissionFlowProfile.EventKind.ProcessingStarted, submission.QueueId,
                    submission.SubmissionId, submission.Address, submission.DwordCount, _submissionCount);
        }

        if (control is not null)
        {
            try
            {
                control.Work();
            }
            catch (Exception exception)
            {
                try
                {
                    Console.Error.WriteLine($"[GPU][ERROR] Command stream control barrier failed. {exception}");
                }
                catch (Exception)
                {
                }

                Fail();
                throw;
            }

            lock (_gate)
            {
                _processing = false;
                Monitor.PulseAll(_gate);
            }

            return SliceResult.Completed;
        }

        bool complete;
        // A list that no longer follows has not run a packet: it is held (HeldByReleaseLocked), not blocked on a wait.
        var held = false;
        try
        {
            held = !submission!.Started && submission.PassedOrdinal != 0 && !StillFollows(submission);
            complete = !held && RunSlice(submission, mayDeferForLanding, completedGpuTick);
        }
        catch (Exception exception)
        {
            try
            {
                // Report the cause before another submitting thread observes the failed queue.
                Console.Error.WriteLine($"[GPU][ERROR] Command stream slice failed: queue={submission!.QueueId} address=0x{submission.Address:X16}. {exception}");
            }
            catch (Exception)
            {
                // An output failure must not prevent queue failure or replace the original exception.
            }

            submission!.ReleaseCommandBytes();
            Fail();
            throw;
        }

        lock (_gate)
        {
            if (submission!.Commands.MadeProgress)
            {
                for (var release = 0; release < QueueCount; release++)
                    if (_waitingReleases[release] > submission.AdmissionOrdinal) _releaseChecks[release] = 0;
            }

            SliceResult result;
            if (!complete)
            {
                // A soft wait for a release keeps the head runnable behind the other queues (SelectQueueLocked).
                long deferredSince = 0;
                var deferral = _landings is null ? null : _interpreters[submission!.QueueId]?.TakeLandingDeferral(out deferredSince);
                submission!.Deferral = deferral;
                submission.DeferredSinceTicks = deferral is null ? 0 : deferredSince;
                // A release that waits for older work stays runnable: it checks again on its next turn.
                var yielded = _interpreters[submission.QueueId]?.TakeReleaseYield() == true;
                submission.Blocked = !held && deferral is null && !yielded && retryGeneration == _retryGeneration;
                submission.BlockedSinceTicks = System.Diagnostics.Stopwatch.GetTimestamp();
                submission.BlockedPacketAddress = submission.Commands.CurrentPacketAddress;
                _queues[submission.QueueId].AddFirst(submission);
                _submissionCount++;
                result = submission.Commands.MadeProgress ? SliceResult.Progressed : SliceResult.BlockedWithoutProgress;
            }
            else
            {
                if (submission!.Kind == CommandSubmissionKind.FrameBoundary && !submission.DeferredFrameBoundary)
                {
                    _pendingBoundaries--;
                    _doneCount++;
                }

                foreach (var queue in _queues)
                {
                    if (queue.First is { } head)
                    {
                        head.Value.Blocked = false;
                    }
                }

                result = SliceResult.Completed;
            }

            _processing = false;
            Monitor.PulseAll(_gate);
            return result;
        }
    }

    private void AcknowledgeFrameBoundary()
    {
        lock (_gate)
        {
            if (_outcome != IdleOutcome.Completed) return;
            _pendingBoundaries--;
            _doneCount++;
            Monitor.PulseAll(_gate);
        }
    }

    private bool RunSlice(CommandSubmission submission, bool mayDeferForLanding = false, ulong completedGpuTick = 0)
    {
        if (submission.Kind == CommandSubmissionKind.FlipPreparation)
        {
            if (!submission.Started)
            {
                if (!_host.HasCpuFlipSlot()) return false;
                submission.Started = true;
                SlicesRun++;
                _host.PrepareCpuFlip(submission.FlipHandle, submission.FlipIndex, submission.FlipRequestId);
                _host.Flush();
            }

            return IsStopping || !_host.IsFlipPictureWaiting(submission.FlipRequestId);
        }

        // A suspend point drains the graphics pipe: submit what the frame recorded.
        if (submission.Kind == CommandSubmissionKind.FrameBoundary)
        {
            SlicesRun++;
            submission.DeferredFrameBoundary = _host.TryDeferFrameBoundary(_acknowledgeFrameBoundary);
            if (!submission.DeferredFrameBoundary) _host.FlushFrame();
            return true;
        }

        var firstSlice = !submission.Started;
        var processor = GetInterpreter(submission.QueueId);
        if (submission.Completion?.PacketHandlers is { } handlers)
            processor.SetPacketHandlers(handlers);
        if (firstSlice && submission.ResetInterpreter)
        {
            processor.Reset();
        }

        if (firstSlice)
        {
            submission.Started = true;
            processor.SubmitId = ++_submitId;
            processor.ResetCounters();
            processor.SetFlip(default);
            SubmissionsStarted++;
            _host.NoteGuestOrderPoint(submission.MadeAt);
        }

        SlicesRun++;
        processor.MayDeferForLanding = mayDeferForLanding;
        processor.CompletedGpuTick = completedGpuTick;
        processor.Queues = this;
        _running = submission;
        processor.AdmissionOrdinal = submission.AdmissionOrdinal;
        _host.BeginSubmission(submission.QueueId, submission.SubmissionId);
        processor.ConstantEngineComplete = true;
        var complete = processor.Process(submission.Commands, submission.Address, submission.DwordCount,
            submission.CommandBytes, submission.RegisterTables) == SubmissionProgress.Complete;
        submission.CommandsComplete = complete;
        if (submission.Commands.MadeProgress)
        {
            if (complete)
            {
                _host.RunGarbageCollector();
            }

            _host.FlushSlice();
        }
        else if (complete)
        {
            _host.RunGarbageCollector();
        }

        if (complete)
        {
            if (submission.Completion is { } completion)
            {
                _host.WaitForPendingFlipCapture();
                completion.Consumed();
            }
            submission.ReleaseCommandBytes();
        }

        return complete;
    }

    public void StopAccepting()
    {
        lock (_gate)
        {
            _accepting = false;
            _stopping = true;
            Monitor.PulseAll(_gate);
        }
    }

    // Processes to empty; with the flag, heads still blocked after a full retry cycle are cancelled.
    public IdleOutcome DrainForShutdown(bool cancelBlockedOnNoProgress)
    {
        for (;;)
        {
            var result = ProcessOne();
            switch (result)
            {
                case SliceResult.NoWork:
                    return Outcome;
                case SliceResult.Progressed:
                case SliceResult.Completed:
                    continue;
                case SliceResult.BlockedWithoutProgress:
                    if (HasUnblockedPending)
                    {
                        continue;
                    }

                    goto case SliceResult.AllBlocked;
                case SliceResult.AllBlocked:
                    _ = WaitForRetryInterval(AllBlockedRetryMilliseconds);
                    RetryBlocked();
                    if (!RunRetryCycle() && cancelBlockedOnNoProgress)
                    {
                        CancelBlocked();
                    }

                    continue;
            }
        }
    }

    // One pass over every head after a retry; true when any slice made progress.
    private bool RunRetryCycle()
    {
        var progressed = false;
        while (HasUnblockedPending)
        {
            var result = ProcessOne();
            if (result is SliceResult.Progressed or SliceResult.Completed)
            {
                progressed = true;
            }

            if (result is SliceResult.NoWork or SliceResult.AllBlocked)
            {
                break;
            }
        }

        return progressed;
    }

    private void CancelBlocked()
    {
        lock (_gate)
        {
            foreach (var queue in _queues)
            {
                if (queue.First is { } head && head.Value.Blocked)
                {
                    _submissionCount -= queue.Count;
                    foreach (var dropped in queue)
                    {
                        dropped.ReleaseCommandBytes();
                        if (dropped.Kind == CommandSubmissionKind.FrameBoundary)
                        {
                            _pendingBoundaries--;
                        }
                    }

                    queue.Clear();
                    _outcome = IdleOutcome.Cancelled;
                }
            }

            Monitor.PulseAll(_gate);
        }
    }

    // Drops every submission without stopping admission; the presenter uses it after device loss.
    public void DiscardAll()
    {
        Action[] cancellations;
        lock (_gate)
        {
            _outcome = IdleOutcome.Failed;
            DropAllLocked();
            cancellations = CancelControlBarriersLocked();
            Monitor.PulseAll(_gate);
        }

        foreach (var cancel in cancellations)
            cancel();
    }

    // A diagnostic view of the blocked heads: their count, the oldest age and one sample.
    public BlockedSnapshot SnapshotBlocked()
    {
        lock (_gate)
        {
            var count = 0;
            var oldestTicks = 0L;
            var sampleAddress = 0UL;
            var sampleQueue = -1;
            var now = System.Diagnostics.Stopwatch.GetTimestamp();
            for (var queueId = 0; queueId < QueueCount; queueId++)
            {
                if (_queues[queueId].First is not { } head || !head.Value.Blocked)
                {
                    continue;
                }

                count++;
                var age = now - head.Value.BlockedSinceTicks;
                if (sampleQueue < 0 || age > oldestTicks)
                {
                    oldestTicks = age;
                    sampleAddress = head.Value.BlockedPacketAddress;
                    sampleQueue = queueId;
                }
            }

            return new BlockedSnapshot(count, oldestTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency, sampleAddress, sampleQueue);
        }
    }

    public IdleOutcome Outcome
    {
        get
        {
            lock (_gate)
            {
                return _outcome;
            }
        }
    }

    public int BlockedQueueCount
    {
        get
        {
            lock (_gate)
            {
                var count = 0;
                foreach (var queue in _queues)
                {
                    if (queue.First is { } head && head.Value.Blocked)
                    {
                        count++;
                    }
                }

                return count;
            }
        }
    }

    private int SelectQueueLocked()
    {
        if (_submissionCount == 0) return -1;
        // When every submission belongs to the previous queue, even the soft-wait fallback
        // selects its head. A hard-blocked head still prevents any progress.
        var previous = _nextQueue == 0 ? QueueCount - 1 : _nextQueue - 1;
        var queue = _queues[previous];
        if (queue.Count == _submissionCount)
            return queue.First!.Value.Blocked ? -1 : previous;

        if (_controlBarriers.TryPeek(out var control))
        {
            for (var offset = 0; offset < QueueCount; offset++)
            {
                var queueId = (_nextQueue + offset) % QueueCount;
                if (_queues[queueId].First is { } head &&
                    (head.Value.AdmissionOrdinal <= control.CutoffOrdinal || ReleaseWaitsForLocked(head.Value)) &&
                    !head.Value.Blocked && !HeldByReleaseLocked(head.Value))
                {
                    return queueId;
                }
            }
        }

        for (var offset = 0; offset < QueueCount; offset++)
        {
            var queueId = (_nextQueue + offset) % QueueCount;
            if (_queues[queueId].First is { } head && !head.Value.Blocked && DeferralReadyLocked(head.Value) &&
                !HeldByReleaseLocked(head.Value) && !OlderStartsFirstLocked(head.Value))
            {
                return queueId;
            }
        }

        // SHARPEMU_END_OF_PIPE_SOFT_WAITS: a head waiting softly for a release runs once no other head can.
        if (_landings is not null)
        {
            for (var offset = 0; offset < QueueCount; offset++)
            {
                var queueId = (_nextQueue + offset) % QueueCount;
                if (_queues[queueId].First is { } head && !head.Value.Blocked && !HeldByReleaseLocked(head.Value))
                {
                    return queueId;
                }
            }
        }

        return -1;
    }

    // Submissions of other queues start in the order the guest submitted them, so a short compute job the guest waits for does
    // not run behind a long younger submission of a lower queue. Started submissions keep the round robin, and the next
    // submission of the queue that ran last holds nobody. The older head can run itself, so one of the two always does.
    // Flip preparations and frame boundaries are ours, not the guest's: on the GPU the submission behind one starts as if the
    // one in front of it had long ended. It counts as the head, also right after the queue ran the marker.
    private bool OlderStartsFirstLocked(CommandSubmission submission)
    {
        if (!CanStart(submission))
        {
            return false;
        }

        for (var queueId = 0; queueId < QueueCount; queueId++)
        {
            var head = _queues[queueId].First;
            var older = head;
            while (older is not null && IsMarker(older.Value))
            {
                older = older.Next;
            }

            if (older is not null && (queueId != _lastListQueue || older != head) &&
                older.Value.AdmissionOrdinal < submission.AdmissionOrdinal && CanStart(older.Value) && !older.Value.Blocked &&
                !HeldByReleaseLocked(head!.Value) && !HeldByReleaseLocked(older.Value))
            {
                return true;
            }
        }

        return false;
    }

    private static bool CanStart(CommandSubmission submission) => !submission.Started && !IsMarker(submission);

    private static bool IsMarker(CommandSubmission submission) =>
        submission.Kind is CommandSubmissionKind.FlipPreparation or CommandSubmissionKind.FrameBoundary;

    // A head without a soft wait, or whose release completed on the GPU, whose deadline passed, or any head once the queue
    // stops.
    private bool DeferralReadyLocked(CommandSubmission submission) =>
        submission.Deferral is not { } landing || _landings is not { } landings || landing.IsComplete(_lastCompletedGpuTick) ||
        _stopping || !_accepting ||
        System.Diagnostics.Stopwatch.GetTimestamp() - submission.DeferredSinceTicks >= landings.CapTicks;

    // Another queue's head may run now without a soft wait of its own: a slice of the selected queue may then wait softly.
    private bool HasOtherRunnableLocked(int selected)
    {
        if (_controlBarriers.Count != 0 || _stopping || !_accepting || _submissionCount == _queues[selected].Count)
        {
            return false;
        }

        for (var queueId = 0; queueId < QueueCount; queueId++)
        {
            if (queueId != selected && _queues[queueId].First is { } head && !head.Value.Blocked &&
                DeferralReadyLocked(head.Value))
            {
                return true;
            }
        }

        return false;
    }

    private bool HasRunnableWorkLocked() => IsControlBarrierReadyLocked() || SelectQueueLocked() >= 0;

    private bool IsControlBarrierReadyLocked()
    {
        if (!_controlBarriers.TryPeek(out var control))
        {
            return false;
        }

        foreach (var queue in _queues)
        {
            if (queue.First is { } head && head.Value.AdmissionOrdinal <= control.CutoffOrdinal)
            {
                return false;
            }
        }

        return true;
    }

    private Action[] CancelControlBarriersLocked()
    {
        if (_controlBarriers.Count == 0)
        {
            return [];
        }

        var cancellations = new Action[_controlBarriers.Count];
        for (var index = 0; index < cancellations.Length; index++)
        {
            cancellations[index] = _controlBarriers.Dequeue().Cancel;
        }

        return cancellations;
    }

    private void DropAllLocked()
    {
        foreach (var queue in _queues)
        {
            foreach (var dropped in queue) dropped.ReleaseCommandBytes();
            queue.Clear();
        }

        _submissionCount = 0;
        _pendingBoundaries = 0;
    }
}
