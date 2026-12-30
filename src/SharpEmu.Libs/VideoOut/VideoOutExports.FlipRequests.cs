// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers;
using System.Diagnostics;
using SharpEmu.HLE;
using SharpEmu.Libs.Diagnostics;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.Libs.Kernel;

namespace SharpEmu.Libs.VideoOut;

// Keep each flip until completion and presentation finish.
// Cancellation removes an abandoned request without publishing completion.
public static partial class VideoOutExports
{
    private enum FlipRequestState
    {
        Reserved,
        Completed,
    }

    internal enum FlipOutcome
    {
        Pending,
        Presented,
        Discarded,
        Cancelled,
    }

    private sealed class FlipRequest
    {
        public ulong RequestId;
        public bool RecordedEop;
        public ulong ReleaseOrder;
        public int Handle;
        public int BufferIndex;
        public int FlipMode;
        public long FlipArg;
        public ulong SubmitProcessTimeCounter;
        public long SubmittedAt;
        public bool GpuQueued;
        public long? ReadyTimestamp;
        // When a queued flip could first be presented, once the presenter has taken it; -1 before.
        public long DueTimestamp = -1;
        // When the presenter first found this queued flip rendered and first in line; -1 before.
        public long RenderedAt = -1;
        public ulong EventHint;
        public FlipEventRegistration[]? FlipEvents;
        public int FlipEventCount;
        public FlipRequestState State;
        public FlipOutcome Outcome;
    }

    private static readonly Dictionary<ulong, FlipRequest> _flipRequests = new();
    // Parser admission only. WaitFlipDone must see this buffer until capture accepts the
    // request under the same lock. Guest video-out status is published by capture.
    private static readonly Dictionary<ulong, (int Handle, int Index)> _unpublishedGpuFlips = new();
    private static readonly ulong[] _lastRecordedFlipByToken = new ulong[byte.MaxValue + 1];
    private static ulong _nextFlipRequestId;
    private static ulong _lastReleaseOrder;
    private static long _discardedFlipCount;

    // The flip target of hosts that present without a GPU tick: a completed flip is presented at once.
    private sealed class CommandStreamFlipTarget : ICommandStreamFlipTarget
    {
        public ulong Prepare(int handle, int index, int flipMode, long flipArgument)
        {
            var result = TryReserveFlipRequest(handle, index, flipMode, flipArgument, gpuQueued: true, out var requestId);
            if (result != 0)
            {
                throw SubmissionScheduler.Fatal(
                    $"Could not submit the GPU flip: result=0x{result:X8} handle={handle} index={index} mode={flipMode} arg={flipArgument}");
            }

            return requestId;
        }

        public void Complete(ulong requestId)
        {
            CompleteFlip(requestId);
            MarkFlipPresented(requestId);
        }

        public void Presented(ulong requestId) => MarkFlipPresented(requestId);

        public bool IsDone(int handle, int index) => IsFlipDone(handle, index);
    }

    internal static ICommandStreamFlipTarget HeadlessFlipTarget { get; } = new CommandStreamFlipTarget();

    internal static ulong AllocateGpuFlipId(int handle, int bufferIndex)
    {
        lock (_stateGate)
        {
            var id = ++_nextFlipRequestId;
            _unpublishedGpuFlips.Add(id, (handle, bufferIndex));
            return id;
        }
    }

    private static ulong AllocateFlipRequestIdLocked(bool recordedEop)
    {
        var id = ++_nextFlipRequestId;
        if (recordedEop)
        {
            // The packet carries only the low byte. A token becomes free on release or removal.
            // At most MaxOpenPorts * MaxDisplayBuffers recorded flips can be waiting for release.
            while (_flipRequests.TryGetValue(_lastRecordedFlipByToken[(byte)id], out var previous) &&
                previous.ReleaseOrder == 0)
            {
                id = ++_nextFlipRequestId;
            }
            _lastRecordedFlipByToken[(byte)id] = id;
        }
        return id;
    }

    // Validates the flip and takes its counters; returns a video-out error or zero.
    internal static int TryReserveFlipRequest(
        int handle,
        int bufferIndex,
        int flipMode,
        long flipArg,
        bool gpuQueued,
        out ulong requestId,
        ulong allocatedId = 0, bool recordedEop = false)
    {
        requestId = 0;
        if (bufferIndex < (recordedEop ? -2 : -1) || bufferIndex >= MaxDisplayBuffers)
        {
            return OrbisVideoOutErrorInvalidIndex;
        }

        FlipRequest request;
        lock (_stateGate)
        {
            if (allocatedId != 0 && !_unpublishedGpuFlips.Remove(allocatedId))
                throw new InvalidOperationException("The GPU flip was cancelled before capture.");

            if (!_ports.TryGetValue(handle, out var port))
            {
                return OrbisVideoOutErrorInvalidHandle;
            }

            if (bufferIndex >= 0 && port.BufferSlots[bufferIndex].GroupIndex < 0)
            {
                return OrbisVideoOutErrorInvalidIndex;
            }

            if (recordedEop)
            {
                while (port.FlipPendingCount >= MaxDisplayBuffers)
                {
                    Monitor.Wait(_stateGate);
                    if (!_ports.TryGetValue(handle, out var current) || current != port)
                        return OrbisVideoOutErrorInvalidHandle;
                    if (bufferIndex >= 0 && port.BufferSlots[bufferIndex].GroupIndex < 0)
                        return OrbisVideoOutErrorInvalidIndex;
                }
            }
            var submittedAt = Stopwatch.GetTimestamp();
            if (port.LatencyStartPoints.Remove(flipArg, out var startedAt))
            {
                port.LastLatencyFirstSectionUsec = (long)Math.Max(
                    0,
                    Math.Floor((submittedAt - startedAt) * 1_000_000d / Stopwatch.Frequency));
            }

            port.FlipPendingCount++;
            if (gpuQueued)
            {
                port.GpuQueueCount++;
            }

            port.SubmitProcessTimeCounter = KernelRuntimeCompatExports.ReadProcessTimeCounter();
            request = new FlipRequest
            {
                RequestId = allocatedId != 0 ? allocatedId : AllocateFlipRequestIdLocked(recordedEop),
                RecordedEop = recordedEop,
                Handle = handle,
                BufferIndex = bufferIndex,
                FlipMode = flipMode,
                FlipArg = flipArg,
                SubmitProcessTimeCounter = port.SubmitProcessTimeCounter,
                SubmittedAt = submittedAt,
                GpuQueued = gpuQueued,
                EventHint = SceVideoOutInternalEventFlip |
                    ((unchecked((ulong)flipArg) & 0x0000_FFFF_FFFF_FFFFUL) << 16),
                FlipEventCount = port.FlipEvents.Count,
                State = FlipRequestState.Reserved,
                Outcome = FlipOutcome.Pending,
            };
            if (request.FlipEventCount != 0)
            {
                // Reuse event storage. Trigger events outside the state lock.
                request.FlipEvents = ArrayPool<FlipEventRegistration>.Shared.Rent(request.FlipEventCount);
                port.FlipEvents.CopyTo(request.FlipEvents);
            }

            _flipRequests.Add(request.RequestId, request);
            if (!recordedEop) RefreshLabelLocked(port, bufferIndex);
        }

        if (bufferIndex >= 0 && TryGetDisplayBufferInfo(handle, bufferIndex, out var displayBuffer))
        {
            Interlocked.Exchange(ref _hdrOutputRequested, IsHdrPixelFormat(displayBuffer.PixelFormat) ? 1 : 0);
        }

        requestId = request.RequestId;
        // The CPU export and GPU capture can process the same request; count its acceptance once.
        PerfOverlay.RecordSubmit();
        ReportFrameRate(presented: false);
        return 0;
    }

    internal static bool IsFlipPresentationPending(ulong requestId)
    {
        if (requestId == 0)
        {
            return true;
        }
        lock (_stateGate)
        {
            return _flipRequests.TryGetValue(requestId, out var request) &&
                request.Outcome == FlipOutcome.Pending && _ports.ContainsKey(request.Handle);
        }
    }

    // Ordinary flips consume a refresh at presentation; multiple flips share a readiness boundary.
    internal static bool CanPresentFlip(ulong requestId, long timestamp)
    {
        if (requestId == 0)
        {
            return true;
        }
        lock (_stateGate)
        {
            if (!_flipRequests.TryGetValue(requestId, out var request) ||
                request.Outcome != FlipOutcome.Pending || !_ports.TryGetValue(request.Handle, out var port))
            {
                return false;
            }
            if (_flipPacingDisabled || !request.GpuQueued) return true;
            // The presenter asks only once the frame is rendered and first in line.
            if (request.RenderedAt < 0) request.RenderedAt = timestamp;
            if (FlipDueLocked(request, port, timestamp) is not { } due || due > timestamp) return false;
            // The next limited interval counts from when this flip could first be presented, not from when
            // the presenter noticed: the render loop wakes a little late, and in an ASAP mode the due time
            // is the moment of asking, so counting from it would add that delay to every frame.
            request.DueTimestamp = FlipDueLocked(request, port, request.RenderedAt) ?? due;
            return true;
        }
    }

    // When a queued flip that may not be presented yet becomes presentable; null when it is no longer
    // pending or waits for its readiness rather than for a time. The presenter sleeps until then.
    internal static long? FlipPresentableAt(ulong requestId, long timestamp)
    {
        lock (_stateGate)
        {
            if (requestId == 0 || !_flipRequests.TryGetValue(requestId, out var request) ||
                request.Outcome != FlipOutcome.Pending || !_ports.TryGetValue(request.Handle, out var port))
            {
                return null;
            }
            return _flipPacingDisabled || !request.GpuQueued ? timestamp : FlipDueLocked(request, port, timestamp);
        }
    }

    private static long? FlipDueLocked(FlipRequest request, VideoOutPortState port, long timestamp)
    {
        if (request.FlipMode == VideoOutDisplayClock.FlipModeVsyncMultiple && request.ReadyTimestamp is null)
            return null;
        return VideoOutDisplayClock.NextFlipTimestamp(port.OpenTimestamp, port.LastPresentationTimestamp,
            timestamp, port.RefreshRate, port.FlipRate, request.FlipMode, port.OutputHeight,
            port.WindowTop, port.WindowBottom, request.ReadyTimestamp ?? timestamp,
            VideoOutDisplayClock.FpsLimitInterval(HostVideoHost.EffectiveFpsLimit(port.RefreshRate)));
    }

    internal static bool IsRefreshAvailable(long openedAt, long lastPresentedAt, long timestamp, uint refreshRate, int flipRate)
        => VideoOutDisplayClock.NextFlipTimestamp(openedAt, lastPresentedAt, timestamp,
            refreshRate, flipRate, 1, 0, 0, 0, timestamp) <= timestamp;

    // Publish completion counters and events unless the request was cancelled.
    internal static void CompleteFlip(ulong requestId)
    {
        FlipRequest request;
        lock (_stateGate)
        {
            if (!_flipRequests.TryGetValue(requestId, out request!) || request.State != FlipRequestState.Reserved)
            {
                return;
            }

            request.State = FlipRequestState.Completed;
            if (_ports.TryGetValue(request.Handle, out var port))
            {
                port.FlipCount++;
                port.FlipProcessTime = KernelRuntimeCompatExports.ReadProcessTimeMicroseconds();
                port.FlipProcessTimeCounter = KernelRuntimeCompatExports.ReadProcessTimeCounter();
                port.SubmitProcessTimeCounter = request.SubmitProcessTimeCounter;
                port.FlipArg = request.FlipArg;
                port.CurrentBuffer = request.BufferIndex;
                port.FlipPendingCount = Math.Max(0, port.FlipPendingCount - 1);
                if (request.GpuQueued)
                {
                    port.GpuQueueCount = Math.Max(0, port.GpuQueueCount - 1);
                }

                var completedAt = Stopwatch.GetTimestamp();
                request.ReadyTimestamp = completedAt;
                port.CompletedLatencyFlipArgs[request.FlipArg] = completedAt;
                port.CompletedLatencyFlipArgOrder.Enqueue((request.FlipArg, completedAt));
                PruneTimestampHistory(port.CompletedLatencyFlipArgs, port.CompletedLatencyFlipArgOrder);
            }

            RemoveIfFinishedLocked(request);
            Monitor.PulseAll(_stateGate);
        }

        var flipEvents = request.FlipEvents;
        if (flipEvents is null)
        {
            return;
        }

        try
        {
            for (var eventIndex = 0; eventIndex < request.FlipEventCount; eventIndex++)
            {
                _ = KernelEventQueueCompatExports.TriggerDisplayEvent(
                    flipEvents[eventIndex].Equeue,
                    SceVideoOutInternalEventFlip,
                    OrbisKernelEventFilterVideoOut,
                    request.EventHint,
                    flipEvents[eventIndex].UserData, flipEvents[eventIndex].Subscription);
            }
        }
        finally
        {
            ArrayPool<FlipEventRegistration>.Shared.Return(flipEvents, clearArray: true);
            request.FlipEvents = null;
        }
    }

    // The presenter showed the frame.
    internal static void MarkFlipPresented(ulong requestId) => SetFlipOutcome(requestId, FlipOutcome.Presented);

    // The presenter will never show the frame (dropped, trimmed, device lost, window gone).
    internal static void DiscardFlip(ulong requestId)
    {
        if (SetFlipOutcome(requestId, FlipOutcome.Discarded))
        {
            Interlocked.Increment(ref _discardedFlipCount);
        }
    }

    private static bool SetFlipOutcome(ulong requestId, FlipOutcome outcome)
    {
        lock (_stateGate)
        {
            if (!_flipRequests.TryGetValue(requestId, out var request) || request.Outcome != FlipOutcome.Pending)
            {
                return false;
            }

            request.Outcome = outcome;
            if (outcome == FlipOutcome.Presented)
            {
                RecordFlipDelay(request.SubmittedAt);
            }
            if (_ports.TryGetValue(request.Handle, out var owner))
            {
                RefreshLabelLocked(owner, request.BufferIndex);
            }
            if (outcome == FlipOutcome.Presented && request.BufferIndex >= 0 &&
                _ports.TryGetValue(request.Handle, out var port))
            {
                port.LastPresentationTimestamp = VideoOutDisplayClock.FlipAnchor(Stopwatch.GetTimestamp(),
                    request.DueTimestamp >= 0 ? request.DueTimestamp : null,
                    VideoOutDisplayClock.FpsLimitInterval(HostVideoHost.EffectiveFpsLimit(port.RefreshRate)));
            }
            RemoveIfFinishedLocked(request);
            Monitor.PulseAll(_stateGate);
            return true;
        }
    }

    // Both responsibilities are done: the retirement ran and the presenter released the frame.
    private static void RemoveIfFinishedLocked(FlipRequest request)
    {
        if (request.State == FlipRequestState.Completed && request.Outcome != FlipOutcome.Pending)
        {
            _flipRequests.Remove(request.RequestId);
        }
    }

    // True when no flip still waits for the presenter on the buffer; a discarded or cancelled flip no longer does.
    internal static bool IsFlipDone(int handle, int bufferIndex)
    {
        lock (_stateGate)
        {
            if (_unpublishedGpuFlips.ContainsValue((handle, bufferIndex))) return false;
            foreach (var request in _flipRequests.Values)
            {
                if (request.Handle == handle && request.BufferIndex == bufferIndex && request.Outcome == FlipOutcome.Pending)
                {
                    return false;
                }
            }

            return true;
        }
    }

    // Teardown cancels reservations without publishing successful completion.
    internal static void CancelOutstandingFlips()
    {
        lock (_stateGate)
        {
            _unpublishedGpuFlips.Clear();
            foreach (var request in _flipRequests.Values.ToArray())
            {
                CancelFlipLocked(request);
            }

            Monitor.PulseAll(_stateGate);
        }
    }

    internal static void CancelFlip(ulong requestId)
    {
        lock (_stateGate)
        {
            _unpublishedGpuFlips.Remove(requestId);
            if (_flipRequests.TryGetValue(requestId, out var request))
            {
                CancelFlipLocked(request);
            }
            Monitor.PulseAll(_stateGate);
        }
    }

    private static void CancelFlipLocked(FlipRequest request)
    {
        if (request.State == FlipRequestState.Reserved)
        {
            if (_ports.TryGetValue(request.Handle, out var port))
            {
                port.FlipPendingCount = Math.Max(0, port.FlipPendingCount - 1);
                if (request.GpuQueued)
                {
                    port.GpuQueueCount = Math.Max(0, port.GpuQueueCount - 1);
                }
            }
            if (request.FlipEvents is { } flipEvents)
            {
                ArrayPool<FlipEventRegistration>.Shared.Return(flipEvents, clearArray: true);
                request.FlipEvents = null;
            }
        }
        // Completed requests leave event-array ownership with the completion caller.
        request.Outcome = FlipOutcome.Cancelled;
        _flipRequests.Remove(request.RequestId);
        if (_ports.TryGetValue(request.Handle, out var owner)) RefreshLabelLocked(owner, request.BufferIndex);
    }

    internal static bool TryGetAgcBufferLabel(CpuContext ctx, int handle, int index, out ulong label)
    {
        label = 0;
        if (index is < -2 or >= MaxDisplayBuffers) return false;
        if (index < 0) return true;
        lock (_stateGate)
        {
            if (!_ports.TryGetValue(handle, out var port)) return false;
            if (port.Labels == 0)
            {
                var memory = ctx.Memory;
                while (memory is ICpuMemoryWrapper wrapper) memory = wrapper.Inner;
                if (memory is not IGuestMemoryAllocator allocator ||
                    !allocator.TryAllocateGuestMemory(MaxDisplayBuffers * sizeof(ulong), 8, out var address)) return false;
                Span<byte> labels = stackalloc byte[MaxDisplayBuffers * sizeof(ulong)];
                labels.Clear();
                for (var i = 0; i < MaxDisplayBuffers; i++)
                    if (BufferHeldLocked(port, i, ulong.MaxValue, ulong.MaxValue)) labels[i * sizeof(ulong)] = 1;
                if (!memory.TryWrite(address, labels))
                {
                    allocator.TryFreeGuestMemory(address);
                    return false;
                }
                port.LabelMemory = memory;
                port.LabelAllocator = allocator;
                port.Labels = address;
            }
            label = port.Labels + (uint)(index * sizeof(ulong));
            return true;
        }
    }

    internal const uint WaitFlipPadMagic = 0x4b46574b;
    internal static ulong NextFlipRequestId { get { lock (_stateGate) return _nextFlipRequestId + 1; } }
    internal static ulong CurrentEopOrder { get { lock (_stateGate) return _lastReleaseOrder; } }

    internal static bool ReserveAgcFlip(int handle, int index, int mode, long arg, out ulong id)
    {
        id = 0;
        if (mode is < 1 or > 4) return false; // The emulator exposes independent display ports.
        return TryReserveFlipRequest(handle, index, mode, arg, true, out id, recordedEop: true) == 0;
    }

    internal static ulong FindAgcFlip(uint context, ulong label)
    {
        lock (_stateGate)
        {
            foreach (var request in _flipRequests.Values)
            {
                if (!request.RecordedEop || request.ReleaseOrder != 0 ||
                    context != (0x08000000u | (uint)(request.RequestId & 255))) continue;
                var port = _ports[request.Handle];
                var expected = request.BufferIndex < 0 ? 0 : port.Labels + (uint)(request.BufferIndex * sizeof(ulong));
                if (label == expected) return request.RequestId;
            }
            return 0;
        }
    }

    internal static bool ReleaseAgcFlip(ulong id, out FlipRequestInfo info)
    {
        lock (_stateGate)
        {
            // The reservation may have been cancelled or released while checking presenter capacity.
            info = default;
            if (!_flipRequests.TryGetValue(id, out var request) || !request.RecordedEop || request.ReleaseOrder != 0)
                return false;

            request.ReleaseOrder = ++_lastReleaseOrder;
            info = new(request.Handle, request.BufferIndex, request.FlipMode, request.FlipArg);
            RefreshLabelLocked(_ports[request.Handle], request.BufferIndex);
            return true;
        }
    }

    internal readonly record struct FlipRequestInfo(int Handle, int Index, int Mode, long Arg);

    internal static bool IsAgcBufferSafe(int handle, int index, ulong before, ulong order)
    {
        lock (_stateGate) return !_ports.TryGetValue(handle, out var port) ||
            !BufferHeldLocked(port, index, before, order);
    }

    private static bool BufferHeldLocked(VideoOutPortState port, int index, ulong before, ulong order)
    {
        // Presentation uses a captured image, so only pending flips still need the guest surface.
        foreach (var request in _flipRequests.Values)
        {
            if (request.Handle == port.Handle && request.BufferIndex == index && request.Outcome == FlipOutcome.Pending &&
                (request.RecordedEop ? request.ReleaseOrder != 0 && request.ReleaseOrder <= order : request.RequestId < before))
                return true;
        }
        foreach (var pending in _unpublishedGpuFlips)
            if (pending.Key < before && pending.Value == (port.Handle, index)) return true;
        return false;
    }

    private static void RefreshLabelLocked(VideoOutPortState port, int index)
    {
        if (port.Labels == 0 || index < 0) return;
        Span<byte> bytes = stackalloc byte[sizeof(ulong)];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(bytes,
            BufferHeldLocked(port, index, ulong.MaxValue, ulong.MaxValue) ? 1ul : 0ul);
        if (!port.LabelMemory!.TryWrite(port.Labels + (uint)(index * sizeof(ulong)), bytes))
            throw new InvalidOperationException("Cannot publish the display buffer label.");
    }

    internal static bool ReleaseNoBufferFlip(int bufferIndex, ulong requestId)
    {
        if (bufferIndex is not (-1 or -2)) return false;
        MarkFlipPresented(requestId);
        return true;
    }

    internal static int PendingFlipRequestCount
    {
        get
        {
            lock (_stateGate)
            {
                return _unpublishedGpuFlips.Count + _flipRequests.Count;
            }
        }
    }

    internal static long DiscardedFlipCount => Interlocked.Read(ref _discardedFlipCount);

    internal static FlipOutcome? GetFlipOutcomeForTests(ulong requestId)
    {
        lock (_stateGate)
        {
            return _flipRequests.TryGetValue(requestId, out var request) ? request.Outcome : null;
        }
    }

    // Diagnostics for a GPU flip; the CPU export path traces in its own body.
    internal static void TraceGpuFlip(ICpuMemory memory, int handle, int bufferIndex, int flipMode, long flipArg, ulong address, int flipEventCount)
    {
        if (_dumpVideoOut && TryGetPort(handle, out var port))
        {
            _ = TryDumpFrame(memory, port, bufferIndex, flipMode, flipArg);
        }

        TraceVideoOut(
            $"videoout.submit_flip handle={handle} index={bufferIndex} mode={flipMode} " +
            $"arg={flipArg} addr=0x{address:X16} submitted=True events={flipEventCount} ordered_completion=True");
        LoadProgressDiagnostics.TraceFlipSubmit(handle, bufferIndex, flipMode, false, true, address, flipEventCount);
        LoadProgressDiagnostics.TraceGpuWaitSnapshot(memory);
    }

    internal static int GetFlipEventCount(ulong requestId)
    {
        lock (_stateGate)
        {
            return _flipRequests.TryGetValue(requestId, out var request) ? request.FlipEventCount : 0;
        }
    }
}
