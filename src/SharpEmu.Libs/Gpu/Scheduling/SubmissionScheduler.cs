// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.InteropServices;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Gpu.Vulkan;
using Silk.NET.Vulkan;

namespace SharpEmu.Libs.Gpu.Scheduling;

public sealed partial class SubmissionScheduler : IGpuTickScheduler, IDisposable
{
    internal static Action<string> OnFatal = message => Environment.FailFast(message);

    [ThreadStatic]
    private static SubmissionScheduler? _callbackOwner;

    private enum OperationState
    {
        Open,
        Draining,
        Closed,
    }

    private readonly record struct TickWork(Action Callback, ulong Tick, bool MemoryPublication = false, bool Presentation = false,
        bool PriorityAction = false, long ReaderStamp = 0);
    private readonly record struct SubmissionTraceEntry(ulong Tick, uint Op, ulong SubmitId,
        uint Arg0, uint Arg1, uint Arg2, uint Arg3, ulong Arg4);
    private readonly SubmissionTraceEntry[] _submissionHistory = new SubmissionTraceEntry[32];
    private int _nextSubmissionHistoryIndex;
    private int _submissionHistoryCount;

    private readonly IGpuTickDevice _device;
    private readonly TickTimeline _timeline;
    private readonly RecordingBuffer _command;
    private readonly Action<SubmitBundle>? _prepareSubmit;
    private readonly Action<ulong>? _submitted;
    private readonly Action<ulong>? _completed;
    private readonly Queue<TickWork> _pending = new();
    private readonly Queue<TickWork> _priority = new();
    private readonly Queue<(Action Callback, long Generation)> _parked = new();
    private long _cutGeneration;
    internal readonly HandleReaders HandleReaders = new();
    private readonly SortedSet<long> _unjoinedCuts = new();
    private readonly object _operationLock = new();
    private readonly Thread _priorityThread;
    private int _presentationCompletions;
    private int _priorityActions;
    private ulong _coalescedWake;
    // Only the presenter's idempotent wake qualifies. Other completion delegates observe every tick.
    internal bool CompletionOnlyWakesRenderer { get; init; }
    // The presenter retires resource lists in this callback without observing the current recording.
    internal bool SubmissionCallbackOnlyRetiresResources { get; init; }
    private bool _priorityActive;
    private ulong _priorityActiveTick;
    private OperationState _state = OperationState.Open;
    private bool _stopRequested;
    private bool _disposeRequested;
    private bool _deviceDisposed;
    private SubmissionContext? _context;
    private readonly IRenderingState _rendering;
    private ulong _lastMemoryDrainTick;
    private bool _publishingMemory;
    internal bool PublishesMemory => _publishingMemory;
    // The submission whose publication runs, or 0.
    internal ulong PublishingTick { get; private set; }
    // Runs in front of each publication with its submission: what else of the submissions up to it belongs in guest memory goes there first.
    internal Action<ulong>? BeforeMemoryPublication { get; set; }
    private ulong _pendingTailTick;
    private ulong _enqueueSequence;
    private const int MaxDeferredSubmissions = 8;
    private static readonly long PrefixAge = (System.Diagnostics.Stopwatch.Frequency * 850L + 999_999) / 1_000_000;
    private ulong _prefixEnd;
    internal bool SubmitWorkerAvailable => _submitWorker is not { } worker || worker.HandedThrough <= _timeline.LastSubmittedTick;
    private List<nint> _deferredBuffers = new();
    private List<ulong> _deferredTicks = new();
    private readonly int[] _deferredEnds = new int[MaxDeferredSubmissions];
    // A deferred recording ended without its own host-read barrier.
    private bool _hostReadTail;
    private static long _deferredSubmissions;
    private static long _batchedSubmissions;
    private const int TickLedgerSize = 4096;
    private readonly ulong[] _ledgerTicks = new ulong[TickLedgerSize];
    private readonly long[] _reservedAt = new long[TickLedgerSize];
    private readonly long[] _submittedAt = new long[TickLedgerSize];
    private static readonly HLE.Diagnostics.ThreadCounter _heldTicks = new();
    private static readonly HLE.Diagnostics.ThreadCounter _heldTime = new();
    private static readonly HLE.Diagnostics.ThreadCounter _submitsAtLimit = new();
    private static readonly HLE.Diagnostics.ThreadCounter _submitsEnsured = new();
    private static readonly HLE.Diagnostics.ThreadCounter _submitsFolded = new();
    private static readonly HLE.Diagnostics.ThreadCounter _completions = new();
    private static readonly HLE.Diagnostics.ThreadCounter _completionAfterSubmit = new();

    public static string TakeTickLedgerReport()
    {
        var held = _heldTicks.Take();
        var completions = _completions.Take();
        return FormattableString.Invariant($"tick_hold=ticks:{held},avg_us:{Microseconds(_heldTime.Take(), held):F1} submits=limit:{_submitsAtLimit.Take()},ensure:{_submitsEnsured.Take()},fold:{_submitsFolded.Take()} ") +
            FormattableString.Invariant($"completion_callbacks={completions}/after_submit_us:{Microseconds(_completionAfterSubmit.Take(), completions):F1}");
    }

    private static double Microseconds(long ticks, long samples) =>
        samples == 0 ? 0 : ticks * 1_000_000.0 / System.Diagnostics.Stopwatch.Frequency / samples;

    public long ReservedAt(ulong tick) => Volatile.Read(ref _ledgerTicks[tick % TickLedgerSize]) == tick ? Volatile.Read(ref _reservedAt[tick % TickLedgerSize]) : 0;

    public long SubmittedAt(ulong tick) => Volatile.Read(ref _ledgerTicks[tick % TickLedgerSize]) == tick ? Volatile.Read(ref _submittedAt[tick % TickLedgerSize]) : 0;

    private void NoteReserved(ulong tick, long now, bool submitted)
    {
        var slot = tick % TickLedgerSize;
        Volatile.Write(ref _ledgerTicks[slot], 0);
        Volatile.Write(ref _reservedAt[slot], now);
        Volatile.Write(ref _submittedAt[slot], submitted ? now : 0);
        Volatile.Write(ref _ledgerTicks[slot], tick);
    }

    private void NoteDeferredSubmitted(List<ulong> ticks, long now)
    {
        foreach (var tick in ticks)
        {
            var slot = tick % TickLedgerSize;
            if (Volatile.Read(ref _ledgerTicks[slot]) != tick)
            {
                continue;
            }

            Volatile.Write(ref _submittedAt[slot], now);
            _heldTicks.Increment();
            _heldTime.Add(now - Volatile.Read(ref _reservedAt[slot]));
        }
    }

    public static string TakeDeferredReport() =>
        FormattableString.Invariant($"deferred_submits={Interlocked.Exchange(ref _deferredSubmissions, 0)} batched_submits={Interlocked.Exchange(ref _batchedSubmissions, 0)}");

    public SubmissionScheduler(
        IGpuTickDevice device,
        IRenderingState rendering,
        Action<SubmitBundle>? prepareSubmit = null,
        Action<ulong>? submitted = null,
        Action<ulong>? completed = null)
    {
        _device = device;
        _rendering = rendering;
        _prepareSubmit = prepareSubmit;
        _submitted = submitted;
        _completed = completed;
        _timeline = new TickTimeline(device, EnsureSubmitted);
        _command = new RecordingBuffer(this, device, rendering);
        _priorityThread = new Thread(RunPriorityWorker) { IsBackground = true, Name = "SharpEmu GPU priority" };
        _priorityThread.Start();
    }

    public static bool InDeferredOperation => _callbackOwner != null;

    public bool InsideTickCallback => InDeferredOperation;

    public bool Active => _context != null;

    public RecordingBuffer Current
    {
        get
        {
            RequireActiveScheduler();
            return _command;
        }
    }

    internal object QueueGate
    {
        get
        {
            WaitForHandedOffSubmissions();
            return _device.QueueGate;
        }
    }
    internal VulkanAsyncReadback? AsyncReadback { get; set; }
    public ulong CurrentTick => _timeline.CurrentTick;

    public ulong CompletedTick => _timeline.CompletedTick;

    // Polls the GPU for the latest completed tick without running any completion action.
    public ulong RefreshCompletedTick()
    {
        _timeline.RefreshCompletedTick();
        return _timeline.CompletedTick;
    }

    public Action<nint, MemoryBarrierRequest>? MemoryBarrierRecorder { get; set; }

    public TickTimeline Timeline => _timeline;

    internal bool PriorityWorkerAlive => _priorityThread.IsAlive;

    // Set on a thread that does work ahead of the render thread: there a fatal condition only
    // abandons that work, which the render thread then does itself and fails on if it is real.
    [ThreadStatic]
    internal static bool ThrowOnFatal;

    public static bool ThrowsOnFatal => ThrowOnFatal;
    [ThreadStatic]
    private static Func<string, Exception>? s_readOnlyViolation;

    public static bool ReadOnlyThread => s_readOnlyViolation is not null;

    public static void MarkReadOnlyThread(Func<string, Exception> violation) => s_readOnlyViolation = violation;

    public static Exception ReadOnlyViolation(string operation) => s_readOnlyViolation!(operation);

    public sealed class AbandonedWorkException(string message) : Exception(message);

    // Report the fatal error, then return an exception to stop the caller.
    internal static Exception Fatal(string message)
    {
        if (ThrowOnFatal)
        {
            throw new AbandonedWorkException(message);
        }

        Console.Error.WriteLine($"[GPU][FATAL] {message}");
        if (message.Contains("DeviceLost", StringComparison.Ordinal))
        {
            SharpEmu.Libs.Gpu.Vulkan.GpuHangReport.Dump(message);
            SharpEmu.Libs.Gpu.Vulkan.DeviceFaultReport.Write();
        }
        OnFatal(message);
        return new InvalidOperationException(message);
    }

    // Release the device once after shutdown. A callback leaves final disposal to the shutdown owner.
    public void Dispose()
    {
        Volatile.Write(ref _disposeRequested, true);
        try { Shutdown(); }
        finally { DisposeDeviceOnceClosed(); }
    }

    private void DisposeDeviceOnceClosed()
    {
        lock (_operationLock)
        {
            if (_state != OperationState.Closed || _deviceDisposed)
            {
                return;
            }

            _deviceDisposed = true;
        }

        // Failure abandons the rejected ticks. Only previously accepted driver work can still use the device.
        if (_deferredSubmitFailure is not null) _timeline.Wait(_timeline.LastSubmittedTick);
        _device.Dispose();
    }

    public void Shutdown()
    {
        lock (_operationLock)
        {
            if (_state == OperationState.Closed)
            {
                return;
            }

            if (_callbackOwner == this)
            {
                if (_state == OperationState.Open)
                {
                    throw Fatal("Cannot stop the scheduler from its own deferred callback.");
                }

                // Return to the shutdown owner so it can finish running the remaining callbacks.
                return;
            }

            if (_state == OperationState.Draining)
            {
                while (_state != OperationState.Closed)
                {
                    Monitor.Wait(_operationLock);
                }

                return;
            }

            _state = OperationState.Draining;
            while (_parked.Count != 0)
            {
                EnqueueCompletion(_parked.Dequeue().Callback);
            }
        }

        try
        {
            if (!_command.IsInvalid) Submit();
            else SubmitDeferred();
            _timeline.Wait(CurrentTick - 1);
            RunCompletedOperations();
            WaitForAllPriorityOperations();
        }
        catch when (_deferredSubmitFailure is not null)
        {
            CloseWorkers(abandon: true);
            throw;
        }

        CloseWorkers(abandon: false);
    }

    private void CloseWorkers(bool abandon)
    {
        lock (_operationLock)
        {
            if (abandon)
            {
                _pending.Clear();
                _parked.Clear();
                _priority.Clear();
            }
            _stopRequested = true;
            Monitor.PulseAll(_operationLock);
        }

        _submitWorker?.Stop();
        _priorityThread.Join();
        lock (_operationLock)
        {
            if (_pending.Count != 0 || _priority.Count != 0 || _priorityActive)
            {
                throw Fatal("The scheduler closed before all queued operations completed.");
            }

            _state = OperationState.Closed;
            Monitor.PulseAll(_operationLock);
        }

        if (Volatile.Read(ref _disposeRequested))
        {
            DisposeDeviceOnceClosed();
        }
    }

    public event Action? RecordingStarted;

    // Complete outstanding host writes before either queue submission or handoff to the submit worker.
    internal event Action? Submitting;

    public void Begin(SubmissionContext context)
    {
        ThrowIfDeferredSubmitFailed();
        lock (_operationLock)
        {
            if (_state != OperationState.Open)
            {
                throw Fatal("Cannot start the scheduler after shutdown.");
            }
        }

        var first = _context is null;
        _context = context;
        if (_command.IsInvalid)
        {
            BeginNextCommandBuffer();
        }
        else
        {
            BindCurrentContext();
        }

        if (first)
        {
            RecordingStarted?.Invoke();
        }
    }

    public void EndRendering()
    {
        if (Active && !_command.IsInvalid)
        {
            Current.EndRendering();
        }
    }

    public void EndRendering(Vulkan.ScopeBreak reason)
    {
        if (Active && !_command.IsInvalid && _rendering.IsRendering)
        {
            Vulkan.BarrierTally.CountScopeBreak(reason);
        }

        EndRendering();
    }

    public bool TryDeferUntilRenderingEnds(PipelineStageFlags sourceStages, PipelineStageFlags destinationStages, List<ImageMemoryBarrier2> barriers) =>
        Active && !_command.IsInvalid && _rendering.IsRendering &&
        _rendering.TryDeferUntilRenderingEnds(sourceStages, destinationStages, barriers);

    public ulong Flush() => Flush(new SubmitBundle());

    public ulong Flush(SubmitBundle bundle) => Flush(bundle, default);

    public ulong Flush(SubmitBundle bundle, ReadOnlySpan<RecordingBuffer> trailing)
    {
        var tick = Submit(bundle, trailing);
        BeginNextCommandBuffer();
        return tick;
    }

    public ulong FlushDeferred(ReadOnlySpan<RecordingBuffer> trailing)
    {
        ThrowIfDeferredSubmitFailed();
        if (_command.IsInvalid)
        {
            throw Fatal("Cannot submit without a command buffer that is recording.");
        }

        var bundle = new SubmitBundle();
        _prepareSubmit?.Invoke(bundle);
        if (bundle.WaitCount != 0 || bundle.SignalCount != 0 || AsyncReadback is { HasWriteWait: true })
        {
            return Flush(bundle, trailing);
        }

        foreach (var recording in trailing)
        {
            if (recording.IsInvalid || !recording.Ended)
            {
                throw Fatal("A trailing command buffer must be recorded and ended before it is submitted.");
            }
        }

        if (trailing.Length == 1 && ReferenceEquals(trailing[0].Owner, this) &&
            _device is Vulkan.VulkanTickDevice vk &&
            MemoryBarrierRecorder is not null && MemoryBarrierRecorder == vk.RepeatableBarrierRecorder)
        {
            _command.FoldTailRequest(trailing[0]);
        }

        // The dependency before the timeline signal of the batch covers the host reads of this recording too.
        var hostRead = _device is not Vulkan.VulkanTickDevice;
        // A barrier-only prologue can use an immutable simultaneous-use primary. An empty prologue
        // needs none when a trailing recording already gives this deferred tick a buffer.
        // The current recording stays open and has not issued any native commands.
        var staysOpen = false;
        nint barrierBuffer = 0;
        if ((_submitted is null || SubmissionCallbackOnlyRetiresResources) &&
            _device is Vulkan.VulkanTickDevice device &&
            _command.TryGetBarrierOnlyRecording(out var barrier))
        {
            var emptyPrologue = barrier is null && !trailing.IsEmpty && device.CommandProfile is null;
            if (!emptyPrologue) barrierBuffer = device.GetBarrierBuffer(barrier, hostRead, MemoryBarrierRecorder);
            staysOpen = emptyPrologue || barrierBuffer != 0;
        }
        if (!staysOpen) _command.End(hostRead);
        ulong tick;
        lock (_operationLock)
        {
            // Reservation does not touch the driver queue, which can still be submitting the previous batch.
            tick = _timeline.ReserveTick();

            // The first callback can wake the renderer for the whole batch. Only
            // coalesce idempotent wakes and never cross an explicit priority action.
            if (CompletionOnlyWakesRenderer && _deferredTicks.Count != 0 && _priorityActions == 0)
            {
                _coalescedWake = tick;
            }
            else if (_completed is { } completed)
            {
                var reserved = tick;
                _coalescedWake = 0;
                // The worker can only wait for this tick once it is submitted, and the submission wakes it.
                _priority.Enqueue(new TickWork(() => completed(reserved), reserved));
            }
        }

        if (!staysOpen) _deferredBuffers.Add(_command.Buffer);
        else if (barrierBuffer != 0) _deferredBuffers.Add(barrierBuffer);
        _hostReadTail |= !hostRead;
        foreach (var recording in trailing)
        {
            _deferredBuffers.Add(recording.Buffer);
            _hostReadTail |= recording.HostReadAtSubmit;
        }

        _deferredEnds[_deferredTicks.Count] = _deferredBuffers.Count;
        _deferredTicks.Add(tick);
        NoteReserved(tick, System.Diagnostics.Stopwatch.GetTimestamp(), submitted: false);
        if (!staysOpen) _command.Submitted(tick);
        foreach (var recording in trailing)
        {
            recording.Submitted(tick);
        }

        _submitted?.Invoke(tick);
        Interlocked.Increment(ref _deferredSubmissions);
        if (_deferredTicks.Count >= MaxDeferredSubmissions || tick == _prefixEnd)
        {
            _submitsAtLimit.Increment();
            SendDeferredBatch();
        }
        else if (CompletionOnlyWakesRenderer && _prefixEnd == 0 && _deferredTicks.Count > 1 && SubmitWorkerAvailable &&
                 CompletedTick < tick && tick - CompletedTick <= 16)
        {
            var first = _deferredTicks[0];
            var oldest = ReservedAt(first);
            if (oldest > 0 && ReservedAt(tick) - oldest >= PrefixAge)
            {
                // Keep the original batch boundary even after sending a closed prefix.
                SendDeferredBatch();
                _prefixEnd = first + MaxDeferredSubmissions - 1;
            }
        }

        if (!staysOpen)
        {
            BeginNextCommandBuffer();
        }
        else
        {
            BindCurrentContext();
            _command.ResetRecordingState();
        }
        return tick;
    }

    public void SubmitDeferred()
    {
        SendDeferredBatch();
        WaitForHandedOffSubmissions();
    }

    internal void SendBurst()
    {
        if (_deferredTicks.Count != 0 && SubmitWorkerAvailable) SendDeferredBatch();
    }

    private void SendDeferredBatch(ulong readbackTick = 0)
    {
        _prefixEnd = 0;
        ThrowIfDeferredSubmitFailed();
        if (_deferredTicks.Count == 0)
        {
            return;
        }

        var worker = _submitWorker;
        if (worker is null)
        {
            worker = new DeferredSubmitWorker(this);
            Volatile.Write(ref _submitWorker, worker);
        }
        // A waiting download can observe the end of its writer before the rest of
        // the batch. The final tick still owns all later completion notifications.
        var index = readbackTick == 0 ? -1 : _deferredTicks.IndexOf(readbackTick);
        var split = index >= 0 && index < _deferredTicks.Count - 1;
        lock (_operationLock)
        {
            if (split) QueueFinalWakeLocked();
            else _coalescedWake = 0;
        }
        var readbackEnd = split ? _deferredEnds[index] : 0;
        if (_hostReadTail)
        {
            // A device-to-host dependency covers the earlier commands on the queue. Put one
            // before each timeline signal of the batch instead of one at the end of each slice.
            var tail = ((Vulkan.VulkanTickDevice)_device).HostReadTail();
            if (split) _deferredBuffers.Insert(readbackEnd++, tail);
            _deferredBuffers.Add(tail);
            _hostReadTail = false;
        }

        Submitting?.Invoke();
        worker.HandOff(readbackEnd, readbackTick);
    }

    public void EnsureSubmitted(ulong tick)
    {
        ThrowIfDeferredSubmitFailed();
        if (tick <= _timeline.LastSubmittedTick) return;
        if (Volatile.Read(ref _submitWorker) is { } worker && tick <= worker.HandedThrough)
        {
            WaitForHandedOffSubmissions(tick);
            return;
        }
        if (_deferredTicks.Count != 0 && tick >= _deferredTicks[0])
        {
            _submitsEnsured.Increment();
            SubmitDeferred();
        }
    }

    // The submit thread sends the work up to the tick, for a reader that waits for it. This thread waits only when the driver is several batches behind.
    internal void HandOff(ulong tick)
    {
        if (tick >= CurrentTick) FlushDeferred(default);
        if (_deferredTicks.Count != 0 && tick >= _deferredTicks[0]) SendDeferredBatch(tick);
    }

    // The newest tick that is submitted or on its way there. Any thread can wait for it.
    internal ulong HandedOffTick => Math.Max(_timeline.LastSubmittedTick, Volatile.Read(ref _submitWorker)?.HandedThrough ?? 0);

    public void FlushAndWait()
    {
        var tick = Submit();
        _timeline.Wait(tick);
        BeginNextCommandBuffer();
    }

    public void Finish()
    {
        RequireActiveScheduler();
        if (!_command.IsInvalid)
        {
            Submit();
        }
        else SubmitDeferred();

        _timeline.Wait(CurrentTick - 1);
        BeginNextCommandBuffer();
        RunCompletedOperations();
    }

    public void FinishMemoryAccess()
    {
        RequireActiveScheduler();
        if (InsideTickCallback)
        {
            throw Fatal("Cannot finish memory access from a GPU completion callback.");
        }

        // The card is done with everything up to the last drain, and while nothing was recorded since, the completion actions queued
        // after it have nothing left to wait for: they run here without another submission. Parked ones wait for slices, not for the card.
        for (;;)
        {
            TickWork operation;
            lock (_operationLock)
            {
                if (_lastMemoryDrainTick != CurrentTick || _command.IsInvalid || _command.HasPendingCommands ||
                    _priority.Count != 0 || _priorityActive) break;
                if (_pending.Count == 0) return;
                if (_pending.Peek().MemoryPublication) break;
                operation = _pending.Dequeue();
            }

            HandleReaders.AwaitBefore(operation.ReaderStamp);
            RunDeferredCallback(operation.Callback);
        }

        var tick = CurrentTick;
        var nextTick = tick + (_command.IsInvalid ? 0UL : 1UL);
        Finish();
        WaitForPriorityOperations(tick);
        // A callback can record or submit more work. It must not count as part of this drain.
        _lastMemoryDrainTick = nextTick;
    }

    public void Wait(ulong tick)
    {
        if (tick > CurrentTick)
        {
            throw Fatal($"Cannot wait for a tick that has not been issued: {tick} > {CurrentTick}.");
        }

        if (tick == CurrentTick)
        {
            RequireActiveScheduler();
            var submitted = Submit();
            if (submitted != tick)
            {
                throw Fatal($"The submitted tick {submitted} does not match the requested tick {tick}.");
            }

            _timeline.Wait(tick);
            BeginNextCommandBuffer();
        }
        else
        {
            EnsureSubmitted(tick);
            _timeline.Wait(tick);
        }
    }

    public void RunCompletedOperations()
    {
        ThrowIfDeferredSubmitFailed();
        _timeline.RefreshCompletedTick();
        RunKnownCompletedOperations();
    }

    public void RunKnownCompletedOperations()
    {
        ThrowIfDeferredSubmitFailed();
        for (;;)
        {
            bool onlyWakes;
            TickWork operation;
            lock (_operationLock)
            {
                if (_pending.Count == 0 || !_timeline.IsTickComplete(_pending.Peek().Tick))
                {
                    return;
                }

                if (_publishingMemory && _pending.Peek().MemoryPublication) return;

                operation = _pending.Dequeue();
                onlyWakes = CompletionOnlyWakesRenderer && _priorityActions == 0 && !InsideTickCallback;
            }

            if (onlyWakes) ThrowIfDeferredSubmitFailed();
            else WaitForPriorityOperations(operation.Tick);
            if (operation.MemoryPublication)
            {
                if (InsideTickCallback)
                    throw Fatal("Cannot publish guest memory inside a completion callback.");
                _publishingMemory = true;
                try
                {
                    BeforeMemoryPublication?.Invoke(operation.Tick);
                    PublishingTick = operation.Tick;
                    operation.Callback();
                }
                finally
                {
                    _publishingMemory = false;
                    PublishingTick = 0;
                }
            }
            else
            {
                HandleReaders.AwaitBefore(operation.ReaderStamp);
                RunDeferredCallback(operation.Callback);
            }
        }
    }

    // Slices recorded ahead of the stream may still reference what a completion action destroys;
    // while any is unjoined the action waits until the slices cut so far have been submitted.
    public long BeginSliceCut()
    {
        lock (_operationLock)
        {
            var generation = ++_cutGeneration;
            _unjoinedCuts.Add(generation);
            return generation;
        }
    }

    public void NoteSliceJoined(long generation)
    {
        lock (_operationLock)
        {
            _unjoinedCuts.Remove(generation);
            var joined = _unjoinedCuts.Count == 0 ? _cutGeneration : _unjoinedCuts.Min - 1;
            while (_parked.Count != 0 && _parked.Peek().Generation <= joined)
            {
                EnqueueCompletion(_parked.Dequeue().Callback);
            }
        }
    }

    private void EnqueueCompletion(Action operation)
    {
        _pending.Enqueue(new TickWork(operation, CurrentTick, ReaderStamp: HandleReaders.Stamp));
        _pendingTailTick = CurrentTick;
    }

    // releases: false for results that a publication queued later depends on; they do not wait for the slices cut ahead.
    public void QueueCompletionAction(Action operation, bool releases = true)
    {
        RequireActiveScheduler();
        lock (_operationLock)
        {
            if (_state == OperationState.Open)
            {
                if (releases && _unjoinedCuts.Count != 0)
                {
                    _parked.Enqueue((operation, _cutGeneration));
                }
                else
                {
                    EnqueueCompletion(operation);
                }

                _enqueueSequence++;
                return;
            }

            if (_callbackOwner != this)
            {
                while (_state != OperationState.Closed)
                {
                    Monitor.Wait(_operationLock);
                }
            }
        }

        operation();
    }

    // Publication runs on the queue owner, outside callback scope, so memory ownership can drain.
    // Dependent guest signals must not become visible before publication succeeds.
    internal void QueueMemoryPublication(Action operation) => QueueMemoryPublication(operation, CurrentTick);

    internal ulong QueueMemoryPublication(Action operation, ulong dependencyTick) =>
        QueueMemoryPublication(operation, dependencyTick, out _);

    // A publication is queued, and the operation in front of it waits for the tick being recorded: without another submission
    // neither ever runs. A completion action takes that tick also when nothing was recorded since the last submission.
    internal bool PublicationAwaitsNextSubmission
    {
        get
        {
            lock (_operationLock)
            {
                if (_pending.Count == 0 || _pending.Peek().Tick < CurrentTick) return false;
                foreach (var operation in _pending)
                {
                    if (operation.MemoryPublication) return true;
                }

                return false;
            }
        }
    }

    // True while the publication with this sequence is still queued, nothing was queued after it,
    // and a new publication with this dependency would take the same tick, so it may join it.
    internal bool IsLastQueuedPublication(ulong sequence, ulong dependencyTick, ulong tick)
    {
        lock (_operationLock)
            return _enqueueSequence == sequence && _pending.Count != 0 && Math.Max(dependencyTick, _pendingTailTick) == tick;
    }

    internal ulong QueueMemoryPublication(Action operation, ulong dependencyTick, out ulong sequence)
    {
        RequireActiveScheduler();
        if (InsideTickCallback)
            throw Fatal("Cannot queue a memory publication from a completion callback.");
        lock (_operationLock)
        {
            if (_state != OperationState.Open)
                throw Fatal("Cannot queue a memory publication after shutdown starts.");
            if (dependencyTick > CurrentTick)
                throw Fatal("Cannot publish memory for an unknown submission tick.");
            // Keep ready results behind earlier work without attaching them to an unused future tick.
            var tick = _pending.Count == 0 ? dependencyTick : Math.Max(dependencyTick, _pendingTailTick);
            _pending.Enqueue(new TickWork(operation, tick, MemoryPublication: true));
            _pendingTailTick = tick;
            sequence = ++_enqueueSequence;
            return tick;
        }
    }

    public bool HasOnlyPresentationCompletions
    {
        get
        {
            lock (_operationLock)
                return _presentationCompletions != 0 && _state == OperationState.Open &&
                    _presentationCompletions == _priority.Count + (_priorityActive ? 1 : 0) &&
                    _pending.Count == 0 && _parked.Count == 0 && _unjoinedCuts.Count == 0 && !_publishingMemory;
        }
    }

    private void QueueFinalWakeLocked()
    {
        var tick = _coalescedWake;
        if (tick == 0) return;
        _coalescedWake = 0;
        _priority.Enqueue(new TickWork(() => _completed!(tick), tick));
    }

    public void QueuePriorityCompletionAction(Action operation) => QueuePriorityCompletionAction(operation, presentation: false);

    internal void QueuePriorityCompletionAction(Action operation, bool presentation)
    {
        RequireActiveScheduler();
        lock (_operationLock)
        {
            if (_state == OperationState.Open)
            {
                if (presentation) _presentationCompletions++;
                QueueFinalWakeLocked();
                _priorityActions++;
                _priority.Enqueue(new TickWork(operation, CurrentTick, Presentation: presentation, PriorityAction: true));
                return;
            }

            if (_callbackOwner != this)
            {
                while (_state != OperationState.Closed)
                {
                    Monitor.Wait(_operationLock);
                }
            }
        }

        operation();
    }

    public void WaitForAllPriorityOperations()
    {
        if (_callbackOwner == this)
        {
            throw Fatal("Cannot drain priority operations from the scheduler's own deferred callback.");
        }

        EnsureSubmitted(CurrentTick - 1);
        lock (_operationLock)
        {
            while (_deferredSubmitFailure is null && (_priority.Count != 0 || _priorityActive))
            {
                Monitor.Wait(_operationLock);
            }
        }
        ThrowIfDeferredSubmitFailed();
    }

    public void WaitForPriorityOperations(ulong tick)
    {
        if (_callbackOwner == this)
        {
            throw Fatal("Cannot wait for priority operations from the scheduler's own deferred callback.");
        }

        EnsureSubmitted(Math.Min(tick, CurrentTick - 1));
        lock (_operationLock)
        {
            while (_deferredSubmitFailure is null && ((_priorityActive && _priorityActiveTick <= tick) ||
                   (_priority.Count != 0 && _priority.Peek().Tick <= tick)))
            {
                Monitor.Wait(_operationLock);
            }
        }
        ThrowIfDeferredSubmitFailed();
    }

    // Uses the last completed tick read from the device; it does not query the device.
    internal bool IsTickKnownComplete(ulong tick) => _timeline.IsTickComplete(tick);

    public bool IsTickComplete(ulong tick)
    {
        if (_timeline.IsTickComplete(tick))
        {
            return true;
        }

        _timeline.RefreshCompletedTick();
        return _timeline.IsTickComplete(tick);
    }

    public void RequireActiveScheduler()
    {
        if (!Active)
        {
            throw Fatal("The scheduler must be active for this operation.");
        }
    }

    public RecordingBuffer BeginCommand()
    {
        _command.Acquire();
        return _command;
    }

    internal IGpuTickDevice RecordingDevice => _device;

    public RecordingBuffer CreateRecordingBuffer(IRenderingState rendering) => new(this, _device.CreateBufferSource(), rendering);

    public void BeginRecording(RecordingBuffer buffer)
    {
        buffer.Bind(_context ?? throw Fatal("The scheduler requires a submission context."));
        buffer.AcquireWorker();
    }

    public void EndRecording(RecordingBuffer buffer) => buffer.End();

    // Only the presenter hands its slices back, through FlushDeferred or Submit, which put a shared
    // host-read barrier before each timeline signal.
    internal void EndSliceRecording(RecordingBuffer buffer) => buffer.End(hostRead: _device is not Vulkan.VulkanTickDevice);

    public void EndDiscardedRecording(RecordingBuffer buffer) => buffer.EndDiscarded();

    public void NoteMappedMemoryWrite()
    {
        if (Active && !_command.IsInvalid)
        {
            _command.NoteMappedMemoryWrite();
        }
    }

    public void DiscardRecording(RecordingBuffer buffer) => buffer.Discard();

    // Add the timeline signal to a copy. Keep the caller's submission bundle unchanged. Trailing
    // buffers were ended by their recording threads and execute after the current buffer.
    public ulong Submit(SubmitBundle? bundle = null, ReadOnlySpan<RecordingBuffer> trailing = default)
    {
        WaitForHandedOffSubmissions();
        var submit = bundle == null ? new SubmitBundle() : new SubmitBundle(bundle);
        if (_command.IsInvalid)
        {
            throw Fatal("Cannot submit without a command buffer that is recording.");
        }

        _prepareSubmit?.Invoke(submit);
        Submitting?.Invoke();
        var readback = AsyncReadback;
        var waitsForReadback = readback is { HasWriteWait: true };
        if (waitsForReadback)
        {
            // Earlier deferred batches contain no conflicting writes. Submit them on their own,
            // so a wait on the current batch cannot stall them or a readback's producer tick.
            SubmitDeferred();
            readback!.AddWriteWait(submit);
        }

        if (submit.WaitCount > SubmitBundle.MaxSemaphores || submit.SignalCount >= SubmitBundle.MaxSemaphores)
        {
            throw Fatal($"The submission exceeds its capacity: waits={submit.WaitCount} signals={submit.SignalCount}.");
        }

        _prefixEnd = 0;
        var deferred = _deferredBuffers.Count;
        // The current buffer's host-read barrier covers the deferred buffers before it, not a slice after it.
        var release = false;
        foreach (var recording in trailing) release |= recording.HostReadAtSubmit;
        Span<nint> buffers = stackalloc nint[deferred + 1 + trailing.Length + (release ? 1 : 0)];
        if (release) buffers[^1] = ((Vulkan.VulkanTickDevice)_device).HostReadTail();
        CollectionsMarshal.AsSpan(_deferredBuffers).CopyTo(buffers);
        for (var index = 0; index < trailing.Length; index++)
        {
            if (trailing[index].IsInvalid || !trailing[index].Ended)
            {
                throw Fatal("A trailing command buffer must be recorded and ended before it is submitted.");
            }

            buffers[deferred + index + 1] = trailing[index].Buffer;
        }

        _command.End();
        buffers[deferred] = _command.Buffer;
        bool submitted;
        string failure;
        ulong tick;
        // Keep completion notifications before callbacks for the next recording tick.
        lock (_operationLock)
        {
            lock (_device.QueueGate)
            {
                tick = _timeline.ReserveTick();
                submit.AddSignal(_timeline.Handle, tick);
                submitted = _device.TrySubmit(buffers, submit, out failure);
            }

            if (submitted)
            {
                _timeline.NoteSubmitted(tick);
                if (waitsForReadback)
                {
                    readback!.NoteWriteWaitSubmitted(tick);
                }

                var now = System.Diagnostics.Stopwatch.GetTimestamp();
                NoteReserved(tick, now, submitted: true);
                if (deferred != 0)
                {
                    _submitsFolded.Increment();
                    NoteDeferredSubmitted(_deferredTicks, now);
                }
            }

            _coalescedWake = 0;
            if (submitted && _completed is { } completed)
            {
                _priority.Enqueue(new TickWork(() => completed(tick), tick));
            }
            if (submitted) Monitor.PulseAll(_operationLock);
        }

        if (submitted && deferred != 0)
        {
            Interlocked.Increment(ref _batchedSubmissions);
            _deferredBuffers.Clear();
            _deferredTicks.Clear();
            _hostReadTail = false;
        }

        if (MeshDrawTrace.Enabled) MeshDrawTrace.Submitted((ulong)buffers[deferred], tick, submitted, failure);
        if (!submitted)
        {
            Console.Error.WriteLine($"[GPU][ERROR] submission history known_completed_tick={_timeline.CompletedTick}");
            foreach (var entry in FormatRecentSubmissions())
                Console.Error.WriteLine($"[GPU][ERROR] {entry}");
            throw Fatal(
                $"vkQueueSubmit failed: {failure}, tick={tick} debug_op={_command.DebugOp} debug_submit={_command.DebugSubmitId} " +
                $"args={_command.DebugArg0},{_command.DebugArg1},{_command.DebugArg2},{_command.DebugArg3},0x{_command.DebugArg4:X16}");
        }

        _submissionHistory[_nextSubmissionHistoryIndex] = new SubmissionTraceEntry(tick, _command.DebugOp, _command.DebugSubmitId,
            _command.DebugArg0, _command.DebugArg1, _command.DebugArg2, _command.DebugArg3, _command.DebugArg4);
        _nextSubmissionHistoryIndex = (_nextSubmissionHistoryIndex + 1) % _submissionHistory.Length;
        _submissionHistoryCount = Math.Min(_submissionHistoryCount + 1, _submissionHistory.Length);
        _command.Submitted(tick);
        foreach (var recording in trailing)
        {
            recording.Submitted(tick);
        }

        _submitted?.Invoke(tick);
        return tick;
    }

    // Report the last operation in each saved submission. Earlier GPU work can cause device loss.
    internal IEnumerable<string> FormatRecentSubmissions()
    {
        for (var index = 0; index < _submissionHistoryCount; index++)
        {
            var slot = (_nextSubmissionHistoryIndex - _submissionHistoryCount + index + _submissionHistory.Length) % _submissionHistory.Length;
            var entry = _submissionHistory[slot];
            yield return $"tick={entry.Tick} op={(RecordedOperation)entry.Op} submit={entry.SubmitId} " +
                $"args={entry.Arg0},{entry.Arg1},{entry.Arg2},{entry.Arg3},0x{entry.Arg4:X16}";
        }
    }

    private void RunPriorityWorker()
    {
        SharpEmu.HLE.Host.HostLaneReservation.ApplyToHostWorkerThread();
        for (;;)
        {
            TickWork operation;
            lock (_operationLock)
            {
                // A reserved tick can still be in the owner's batch or waiting on the submit thread.
                while (!_stopRequested && _deferredSubmitFailure is null &&
                       (_priority.Count == 0 || _priority.Peek().Tick > _timeline.LastSubmittedTick))
                {
                    Monitor.Wait(_operationLock);
                }

                if (_stopRequested || _deferredSubmitFailure is not null)
                {
                    return;
                }

                operation = _priority.Dequeue();
                _priorityActive = true;
                _priorityActiveTick = operation.Tick;
            }

            _timeline.Wait(operation.Tick);
            if (SubmittedAt(operation.Tick) is var submittedAt and not 0)
            {
                _completions.Increment();
                _completionAfterSubmit.Add(System.Diagnostics.Stopwatch.GetTimestamp() - submittedAt);
            }

            if (!Volatile.Read(ref _stopRequested))
            {
                RunDeferredCallback(operation.Callback);
            }

            lock (_operationLock)
            {
                if (operation.Presentation) _presentationCompletions--;
                if (operation.PriorityAction) _priorityActions--;
                _priorityActive = false;
                _priorityActiveTick = 0;
                Monitor.PulseAll(_operationLock);
            }
        }
    }

    private void RunDeferredCallback(Action operation)
    {
        var previous = _callbackOwner;
        _callbackOwner = this;
        try
        {
            operation();
        }
        finally
        {
            _callbackOwner = previous;
        }
    }

    private void BindCurrentContext() => _command.Bind(_context ?? throw Fatal("The scheduler requires a submission context."));

    private void BeginNextCommandBuffer()
    {
        if (!_command.IsInvalid)
        {
            throw Fatal("Cannot start the next command buffer while the current buffer is recording.");
        }

        BindCurrentContext();
        BeginCommand();
    }
}
