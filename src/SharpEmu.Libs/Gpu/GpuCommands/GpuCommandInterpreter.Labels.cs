// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Scheduling;

namespace SharpEmu.Libs.Gpu.GpuCommands;

public sealed partial class GpuCommandInterpreter
{
    private const uint GcrGl2MetadataInvalidate = 1u << 1;
    private const uint GcrGl0VectorInvalidate = 1u << 2;
    private const uint GcrGl1Invalidate = 1u << 3;
    private const uint GcrGl2Unshared = 1u << 4;
    private const uint GcrGl2Invalidate = 1u << 8;
    private const uint GcrGl2Writeback = 1u << 9;
    private const uint GcrOrder012 = 1u << 10;
    private const uint GcrOrder210 = 2u << 10;
    private const uint GcrKnownMask = GcrGl2MetadataInvalidate | GcrGl0VectorInvalidate | GcrGl1Invalidate |
        GcrGl2Unshared | GcrGl2Invalidate | GcrGl2Writeback | GcrOrder012 | GcrOrder210;

    private static int _unknownGcrWarnings;

    private bool WaitForPublication()
    {
        if (!_host.HasPendingPublications(QueueId)) return false;
        SuspendForHost();
        return true;
    }

    // Set by the command stream queue for each slice: the queue table and the admission order of the submission.
    internal CommandStreamQueue? Queues { get; set; }

    internal ulong AdmissionOrdinal { get; set; }

    private PacketCursorStack? _yieldedExecution;
    private ulong _yieldedPacket;
    private ulong _yieldedBefore;
    private bool _suspendedForYield;

    // Whether the last slice suspended at a release waiting for older work, taken by the command stream queue.
    internal bool TakeReleaseYield()
    {
        var yielded = _suspendedForYield;
        _suspendedForYield = false;
        return yielded;
    }

    // The GPU runs every queue at once, so by the time a release or a flip lands, the compute work handed in before its submission,
    // and the lists that submission itself has kicked with a label, have run as far as their own waits let them, and the CPU may
    // reuse that work's memory as soon as it sees the label. The command stream runs one queue at a time and can reach the release
    // first. A release the CPU can observe therefore lets that work run first, without soft waits, and lands once none of it can.
    // Other work handed in later stays behind the release (CommandStreamQueue.HeldByReleaseLocked). A release of a compute queue
    // waits for what was admitted before its own submission only, so that no two of them wait for each other.
    private bool YieldsToOlderWork()
    {
        if (Queues is not { } queues || _execution is not { } execution)
        {
            return false;
        }

        var again = ReferenceEquals(_yieldedExecution, execution) && _yieldedPacket == _packetAddress;
        if (!again) _yieldedBefore = IsComputeQueue ? AdmissionOrdinal : queues.NextAdmissionOrdinal;
        if (!queues.YieldToOlderWork(QueueId, AdmissionOrdinal, _yieldedBefore, again, out var blocked))
        {
            _yieldedExecution = null;
            return false;
        }

        _yieldedExecution = execution;
        _yieldedPacket = _packetAddress;
        _suspendedForYield = !blocked;
        Suspend();
        return true;
    }

    // Labels stay immediate unless an earlier result must be published first.
    internal void WriteEndOfPipe(
        bool is64Bit,
        uint cachePolicy,
        uint eventWriteDestination,
        uint eopEventType,
        uint cacheAction,
        uint eventIndex,
        uint eventWriteSource,
        ulong destination,
        ulong value,
        uint interruptSelector,
        uint interruptContextId)
    {
        IndirectArguments?.Clear();
        _host.NoteGuestSync();
        if (cachePolicy != 0)
        {
            throw _host.Fatal($"The end-of-pipe cache policy is not supported: policy={cachePolicy} destination=0x{destination:X16}.");
        }

        if (eventWriteDestination != 0)
        {
            throw _host.Fatal($"The end-of-pipe write destination is not supported: destination={eventWriteDestination} address=0x{destination:X16}.");
        }

        var withInterrupt = false;
        switch (interruptSelector)
        {
            case 0:
            case 3:
                break;
            case 1:
                if (!IsComputeQueue)
                {
                    QueueInterrupt(interruptContextId);
                    return;
                }

                withInterrupt = true;
                break;
            case 2:
                withInterrupt = true;
                break;
            default:
                throw _host.Fatal($"The end-of-pipe interrupt selector is unknown: selector={interruptSelector} destination=0x{destination:X16}.");
        }

        var eventId = InterruptEventId;
        switch (eventWriteSource)
        {
            case 1:
                if (!is64Bit)
                {
                    if (eopEventType == 0x2F && cacheAction == 0x00 && eventIndex == 0x06)
                    {
                        WriteGdsWords(destination, value, withInterrupt, interruptContextId);
                        return;
                    }
                }
                else if (eopEventType == 0x04 && cacheAction == 0x00 && eventIndex == 0x05)
                {
                    Write32(destination, (uint)value, withWriteBack: false, withInterrupt, eventId, interruptContextId);
                    return;
                }

                break;
            case 2:
                if (!is64Bit)
                {
                    if (eopEventType == 0x2F && eventIndex == 0x06)
                    {
                        switch (cacheAction)
                        {
                            case 0x00:
                                Write32(destination, (uint)value, withWriteBack: false, withInterrupt, eventId, interruptContextId);
                                return;
                            case 0x38:
                                Write32(destination, (uint)value, withWriteBack: true, withInterrupt, eventId, interruptContextId);
                                return;
                        }
                    }
                }
                else
                {
                    switch (cacheAction)
                    {
                        case 0x00:
                            switch (eopEventType)
                            {
                                case 0x04:
                                    if (eventIndex == 0x05)
                                    {
                                        Write64(destination, value, withWriteBack: false, withInterrupt, eventId, interruptContextId);
                                        return;
                                    }

                                    break;
                                case 0x14:
                                case 0x28:
                                case 0x2F:
                                    if (eventIndex == 0x00)
                                    {
                                        Write64(destination, value, withWriteBack: false, withInterrupt, eventId, interruptContextId);
                                        return;
                                    }

                                    break;
                                case 0x2B:
                                case 0x2D:
                                case 0x30:
                                    if (eventIndex == 0x00 && !withInterrupt)
                                    {
                                        Write64(destination, value, withWriteBack: false, withInterrupt, eventId, interruptContextId);
                                        return;
                                    }

                                    break;
                            }

                            break;
                        case 0x38:
                            switch (eopEventType)
                            {
                                case 0x04:
                                case 0x14:
                                case 0x28:
                                    if (((eopEventType is 0x04 or 0x28) && eventIndex == 0x05 && !withInterrupt) || eventIndex == 0x00)
                                    {
                                        Write64(destination, value, withWriteBack: true, withInterrupt, eventId, interruptContextId);
                                        return;
                                    }

                                    break;
                                case 0x2B:
                                case 0x2D:
                                    if (eventIndex == 0x00 && !withInterrupt)
                                    {
                                        Write64(destination, value, withWriteBack: true, withInterrupt, eventId, interruptContextId);
                                        return;
                                    }

                                    break;
                                case 0x2F:
                                    if (eventIndex == 0x06 && !withInterrupt)
                                    {
                                        Write64(destination, value, withWriteBack: true, withInterrupt, eventId, interruptContextId);
                                        return;
                                    }

                                    break;
                            }

                            break;
                        case 0x3B:
                            if (eopEventType == 0x04 && eventIndex == 0x05 && withInterrupt)
                            {
                                Write64(destination, value, withWriteBack: true, withInterrupt, eventId, interruptContextId);
                                return;
                            }

                            break;
                    }
                }

                break;
            case 4:
                if (is64Bit)
                {
                    var clock = EndOfPipe.ReadReferenceClock();
                    switch (cacheAction)
                    {
                        case 0x00:
                            if ((eopEventType == 0x04 && eventIndex == 0x05) || (eopEventType == 0x28 && eventIndex == 0x00))
                            {
                                RecordClock(destination, clock, withWriteBack: false, withInterrupt, eventId, interruptContextId);
                                return;
                            }

                            break;
                        case 0x38:
                            if ((eopEventType == 0x04 && eventIndex is 0x00 or 0x05) || (eopEventType == 0x28 && eventIndex == 0x00))
                            {
                                RecordClock(destination, clock, withWriteBack: true, withInterrupt, eventId, interruptContextId);
                                return;
                            }

                            break;
                    }
                }

                break;
        }

        throw _host.Fatal(
            $"The end-of-pipe event type is unknown: source={eventWriteSource} type=0x{eopEventType:X2} action=0x{cacheAction:X2} " +
            $"index={eventIndex} bits={(is64Bit ? 64 : 32)} interrupt={interruptSelector} destination=0x{destination:X16}.");
    }

    private void Write32(ulong destination, uint value, bool withWriteBack, bool withInterrupt, int eventId, uint contextId)
    {
        var kind = withInterrupt
            ? (withWriteBack ? EndOfPipeWriteKind.InterruptWriteBack32 : EndOfPipeWriteKind.Interrupt32)
            : (withWriteBack ? EndOfPipeWriteKind.WriteBack32 : EndOfPipeWriteKind.Write32);
        PublishLabel(new EndOfPipeWrite(kind, SubmitId, destination, value, eventId, contextId), false);
    }

    private void Write64(ulong destination, ulong value, bool withWriteBack, bool withInterrupt, int eventId, uint contextId)
    {
        var kind = withInterrupt
            ? (withWriteBack ? EndOfPipeWriteKind.InterruptWriteBack64 : EndOfPipeWriteKind.Interrupt64)
            : (withWriteBack ? EndOfPipeWriteKind.WriteBack64 : EndOfPipeWriteKind.Write64);
        PublishLabel(new EndOfPipeWrite(kind, SubmitId, destination, value, eventId, contextId), true);
    }

    private void RecordClock(ulong destination, ulong clock, bool withWriteBack, bool withInterrupt, int eventId, uint contextId)
    {
        var kind = withInterrupt
            ? (withWriteBack ? EndOfPipeWriteKind.InterruptWriteBack64 : EndOfPipeWriteKind.Interrupt64)
            : (withWriteBack ? EndOfPipeWriteKind.ClockWriteBack : EndOfPipeWriteKind.ClockWrite);
        PublishLabel(new EndOfPipeWrite(kind, SubmitId, destination, clock, eventId, contextId, IsClock: withInterrupt), true);
        if (!withInterrupt) _host.TakeTime(QueueId, destination, clock);
    }

    // One-based while the interpreter posts the label store on this thread.
    [ThreadStatic] internal static int PostingLabelQueue;

    private void PublishLabel(in EndOfPipeWrite write, bool is64Bit)
    {
        var completion = write with { WaitForGpu = CompletionLabelsRequireGpu };
        ulong? before = null;
        if (Queues is { } queues)
        {
            // While the host has not decided about a flip this queue posted, a look tells nothing. The release waits for that decision
            // in any case (TryDeferEndOfPipe), so wait before the look.
            _ = _host.HasPendingPublications(QueueId);
            // Nobody's look (-1): as a read of this queue, its later stores would land no earlier than its own label of the frame before.
            before = LabelWait.Peek(_host, -1, write.Destination, is64Bit);
            queues.NoteStreamStore(write.Destination, write.Value, is64Bit);
        }

        if (_host.TryDeferEndOfPipe(QueueId, in completion))
        {
            Queues?.NoteRelease(write.Destination, before, is64Bit);
            _lastWriteLength = 0;
            // SHARPEMU_END_OF_PIPE_SOFT_WAITS: a deferred label replaces any earlier hint for its address.
            Landings?.Forget(write.Destination);
            return;
        }
        if (completion.WaitForGpu) _host.SynchronizeGpu();
        var previous = PostingLabelQueue;
        PostingLabelQueue = QueueId + 1;
        try
        {
            if (is64Bit) WriteQword(write.Destination, write.Value);
            else WriteDword(write.Destination, (uint)write.Value);
        }
        finally
        {
            PostingLabelQueue = previous;
        }
        Queues?.NoteRelease(write.Destination, before, is64Bit);
        // SHARPEMU_END_OF_PIPE_SOFT_WAITS: the label is visible now; the host names the tick its release completes at.
        if (Landings is { } landings && landings.Publish(QueueId, in write) is { } landing)
        {
            _host.RecordEndOfPipe(write with { Landing = landing });
            return;
        }

        _host.RecordEndOfPipe(in write);
    }

    // GDS contents are only valid after the GPU finished, so this variant waits first.
    private void WriteGdsWords(ulong destination, ulong value, bool withInterrupt, uint contextId)
    {
        if (WaitForPublication()) return;
        var wordOffset = (uint)(value & 0xFFFFu);
        var wordCount = (uint)(value >> 16);
        _host.SynchronizeGpu();
        var words = new uint[wordCount];
        _host.ReadGds(words, wordOffset, wordCount);
        WriteBytes(destination, System.Runtime.InteropServices.MemoryMarshal.AsBytes<uint>(words));
        _host.RecordEndOfPipe(new EndOfPipeWrite(EndOfPipeWriteKind.GdsWrite32, SubmitId, destination, GdsWordOffset: wordOffset, GdsWordCount: wordCount));
        if (withInterrupt)
        {
            _host.TriggerInterrupt(InterruptEventId, contextId);
        }
    }

    // RunSlice submits completions at a slice boundary or a real consumer wait.
    // SHARPEMU_DEFER_RELEASE_FLUSH=0 restores the per-packet submit.
    private static readonly bool DeferReleaseFlush = !string.Equals(
        Environment.GetEnvironmentVariable("SHARPEMU_DEFER_RELEASE_FLUSH"), "0", StringComparison.Ordinal);

    private void FlushReleaseMemory()
    {
        if (!DeferReleaseFlush)
        {
            _host.Flush();
        }
    }

    internal void QueueInterrupt(uint interruptContextId)
    {
        var write = new EndOfPipeWrite(EndOfPipeWriteKind.InterruptOnly, SubmitId, EventId: InterruptEventId, ContextId: interruptContextId);
        if (!_host.TryDeferEndOfPipe(QueueId, in write)) _host.RecordEndOfPipe(in write);
    }

    private static bool ReleaseMemGcrNeedsBarrier(uint eopEventType, uint gcrControl) =>
        eopEventType != 0x28 ||
        (gcrControl & (GcrGl2MetadataInvalidate | GcrGl0VectorInvalidate | GcrGl1Invalidate | GcrGl2Invalidate | GcrGl2Writeback)) != 0;

    private static uint ReleaseMemCacheActionFromGcr(uint gcrControl) =>
        (gcrControl & GcrGl2Writeback) != 0 ? 0x38u : 0x00u;

    private static void WarnUnknownReleaseMemGcr(uint gcrControl)
    {
        var unknown = gcrControl & ~GcrKnownMask;
        if (unknown != 0 && Interlocked.Increment(ref _unknownGcrWarnings) <= 16)
        {
            Console.Error.WriteLine($"[LOADER][WARN] command_stream.release_mem_unknown_gcr bits=0x{unknown:X4}");
        }
    }

    // Native and wrapped packets use the same release-memory operation.
    internal void ReleaseMemory(
        uint cachePolicy,
        uint eopEventType,
        uint eventIndex,
        uint gcrControl,
        uint releaseDestination,
        uint dataSelection,
        uint interruptSelector,
        ulong destination,
        ulong value,
        uint interruptContextId)
    {
        if (releaseDestination > 1)
        {
            throw _host.Fatal($"The release-memory destination is not supported: destination={releaseDestination} address=0x{destination:X16}.");
        }

        if (dataSelection is not (0 or 1 or 2 or 3 or 5))
        {
            throw _host.Fatal($"The release-memory data selection is not supported: selection={dataSelection} address=0x{destination:X16}.");
        }

        if ((interruptSelector != 0 || (dataSelection != 0 && destination != 0)) && YieldsToOlderWork())
        {
            return;
        }

        IndirectArguments?.Clear();
        WarnUnknownReleaseMemGcr(gcrControl);
        var gl2WriteBack = (gcrControl & GcrGl2Writeback) != 0;

        if (dataSelection == 0 || interruptSelector == 4 || (releaseDestination == 0 && destination == 0))
        {
            if (eopEventType != 0x28 || gcrControl != 0)
            {
                Diagnostics.DispatchRunTally.NoteSync();
                _host.EmitGlobalBarrier();
            }

            _host.NoteGuestSync();
            TriggerReleaseInterrupt(interruptSelector, interruptContextId);
            return;
        }

        if (ReleaseMemGcrNeedsBarrier(eopEventType, gcrControl))
        {
            Diagnostics.DispatchRunTally.NoteSync();
            _host.EmitGlobalBarrier();
        }

        var cacheAction = ReleaseMemCacheActionFromGcr(gcrControl);
        cachePolicy = 0;

        if (dataSelection == 1)
        {
            WriteEndOfPipe(false, cachePolicy, 0, 0x2F, cacheAction, 6, 2, destination, (uint)value, interruptSelector, interruptContextId);
            FlushReleaseMemory();
            return;
        }

        if (dataSelection == 5)
        {
            if (gl2WriteBack)
            {
                cacheAction = 0;
            }

            WriteEndOfPipe(false, cachePolicy, 0, 0x2F, cacheAction, 6, 1, destination, (uint)value, interruptSelector, interruptContextId);
            if (interruptSelector == 1)
            {
                FlushReleaseMemory();
            }

            return;
        }

        var keepNativeEventIndex =
            (eopEventType == 0x04 && cacheAction == 0x00) ||
            (eopEventType == 0x2F && eventIndex == 0x06 && cacheAction == 0x38);
        if (!keepNativeEventIndex)
        {
            eventIndex = 0;
        }

        // Data selection 3 samples the reference clock at the release point.
        var source = dataSelection == 3 ? 4u : 2u;
        WriteEndOfPipe(true, cachePolicy, 0, eopEventType, cacheAction, eventIndex, source, destination, value, interruptSelector, interruptContextId);
    }

    private void TriggerReleaseInterrupt(uint interruptSelector, uint interruptContextId)
    {
        switch (interruptSelector)
        {
            case 0:
            case 3:
                return;
            case 1:
            case 2:
            case 4:
                QueueInterrupt(interruptContextId);
                FlushReleaseMemory();
                return;
            default:
                throw _host.Fatal($"The release-memory interrupt selector is unknown: selector={interruptSelector}.");
        }
    }

    internal void RaiseEvent(uint eventType, uint eventIndex, ulong eventAddress)
    {
        var validCacheEventIndex = eventIndex is 0 or 7;
        switch (eventType)
        {
            case 0x07:
            case 0x0F:
            case 0x10:
                IndirectArguments?.Clear();
                Diagnostics.DispatchRunTally.NoteSync();
                _host.EmitGlobalBarrier();
                break;
            case 0x16:
            case 0x31:
            case 0x2A:
            case 0x2C:
            case 0x2E:
                if (!validCacheEventIndex)
                {
                    throw _host.Fatal($"The event type is unknown: type=0x{eventType:X8} index=0x{eventIndex:X8}.");
                }

                // The global barrier orders every earlier write before later work, the indirect operands included.
                IndirectArguments?.Clear();
                Diagnostics.DispatchRunTally.NoteSync();
                _host.EmitGlobalBarrier();
                break;
            case 0x0D:
            case 0x0E:
            case 0x12:
            case 0x17:
            case 0x18:
            case 0x19:
            case 0x1A:
            case 0x1B:
            case 0x24:
            case 0x26:
                break;
            case 0x38:
            {
                var counterId = (eventAddress >> 3) & 0x3Fu;
                if (eventIndex != 1 || counterId >= (ulong)_syntheticOcclusionCounters.Length)
                {
                    throw _host.Fatal($"The occlusion-counter selection is not supported: index=0x{eventIndex:X8} counter={counterId}.");
                }

                // The address field holds packed control data, not a guest pointer.
                _selectedOcclusionCounter = (int)counterId;
                _occlusionDumpStrideBytes = 4u << (int)((eventAddress >> 9) & 0x3u);
                _occlusionDumpInstanceMask = (uint)((eventAddress >> 11) & 0xFF_FFFFu);
                Interlocked.Increment(ref _pixelPipeStatControls);
                break;
            }
            case 0x3A:
                if (eventIndex != 0)
                {
                    throw _host.Fatal($"The occlusion-counter reset index is invalid: index=0x{eventIndex:X8}.");
                }

                _syntheticOcclusionCounters[_selectedOcclusionCounter] = 0;
                if (_selectedOcclusionCounter == 0 && !_host.ResetOcclusionCounter(QueueId) &&
                    _host.TryReadOcclusionCounter(QueueId, out var resetCount))
                {
                    _occlusionCounterStart = resetCount;
                }
                Interlocked.Increment(ref _pixelPipeStatResets);
                break;
            case 0x39:
            {
                if (eventIndex != 1 || eventAddress == 0 || (eventAddress & 0x7u) != 0)
                {
                    throw _host.Fatal($"The occlusion-counter dump is invalid: index=0x{eventIndex:X8} address=0x{eventAddress:X16}.");
                }

                if (_selectedOcclusionCounter == 0 &&
                    _host.DumpOcclusionCounter(QueueId, eventAddress, _occlusionDumpInstanceMask, _occlusionDumpStrideBytes))
                {
                    if (VisibilityResultTrace.Enabled)
                        VisibilityResultTrace.Occlusion($"dump queue={QueueId} submit={SubmitId} address=0x{eventAddress:X16} counter=0 deferred=True mask=0x{_occlusionDumpInstanceMask:X6} stride={_occlusionDumpStrideBytes}");
                    break;
                }

                const ulong readyBit = 1UL << 63;
                var hostCount = 0UL;
                var aggregate = _selectedOcclusionCounter == 0 && _host.TryReadOcclusionCounter(QueueId, out hostCount);
                var count = aggregate ? (hostCount - _occlusionCounterStart) & (readyBit - 1) : SyntheticOcclusionCounter;
                var result = readyBit | count;
                if (VisibilityResultTrace.Enabled)
                    VisibilityResultTrace.Occlusion($"dump queue={QueueId} submit={SubmitId} address=0x{eventAddress:X16} counter={_selectedOcclusionCounter} aggregate={aggregate} host={hostCount} resetBase={_occlusionCounterStart} value={count} mask=0x{_occlusionDumpInstanceMask:X6} stride={_occlusionDumpStrideBytes}");
                for (var depthBlock = 0u; depthBlock < 24u; depthBlock++)
                {
                    if ((_occlusionDumpInstanceMask & (1u << (int)depthBlock)) != 0)
                    {
                        var destination = eventAddress + ((ulong)depthBlock * _occlusionDumpStrideBytes);
                        // One virtual depth block holds the host sum. The other blocks are empty.
                        WriteQword(destination, aggregate && depthBlock != 0 ? readyBit : result);
                    }
                }

                if (_occlusionDumpInstanceMask != 0 && VisibilityResultTrace.Enabled)
                    VisibilityResultTrace.Published(QueueId, SubmitId, eventAddress, result,
                        _occlusionDumpInstanceMask, _occlusionDumpStrideBytes, _host.Memory as SharpEmu.HLE.IGuestBackedSpace, aggregate);
                if (!aggregate)
                    _syntheticOcclusionCounters[_selectedOcclusionCounter] = (SyntheticOcclusionCounter + 1) & (readyBit - 1);
                Interlocked.Increment(ref _occlusionWrites);
                break;
            }

            default:
                throw _host.Fatal($"The event type is unknown: type=0x{eventType:X8} index=0x{eventIndex:X8}.");
        }
    }

    // Flip packets first need a queue slot; without one the submission retries later.
    private bool TryReserveFlipSlot()
    {
        if (_host.HasFlipSlot())
        {
            return !YieldsToOlderWork();
        }

        Suspend();
        return false;
    }

    internal void SubmitFlip()
    {
        if (!TryReserveFlipSlot())
        {
            return;
        }

        var flip = PendingFlip;
        FinishFlip(new(EndOfPipeWriteKind.Flip, SubmitId, FlipHandle: flip.Handle, FlipIndex: flip.Index,
            FlipMode: flip.FlipMode, FlipArgument: flip.FlipArgument), deferred: true);
    }

    internal void SubmitFlipWithLabel(ulong destination, uint value)
    {
        if (!TryReserveFlipSlot())
        {
            return;
        }

        var deferred = _host.HasPendingPublications(QueueId);
        if (!deferred) WriteDword(destination, value);
        var flip = PendingFlip;
        FinishFlip(new(EndOfPipeWriteKind.FlipWithWrite32, SubmitId, destination, value, FlipHandle: flip.Handle,
            FlipIndex: flip.Index, FlipMode: flip.FlipMode, FlipArgument: flip.FlipArgument), deferred);
    }

    internal void SubmitFlipWithInterrupt(uint eopEventType, uint cacheAction, ulong destination, uint value)
    {
        if (eopEventType != 0x04 || cacheAction != 0x38)
        {
            throw _host.Fatal($"The flip event type is unknown: type=0x{eopEventType:X8} action=0x{cacheAction:X8} destination=0x{destination:X16}.");
        }

        if (!TryReserveFlipSlot())
        {
            return;
        }

        var deferred = _host.HasPendingPublications(QueueId);
        if (!deferred) WriteDword(destination, value);
        var flip = PendingFlip;
        FinishFlip(new(EndOfPipeWriteKind.FlipWithInterruptWriteBack32, SubmitId, destination, value, InterruptEventId,
            FlipHandle: flip.Handle, FlipIndex: flip.Index, FlipMode: flip.FlipMode, FlipArgument: flip.FlipArgument), deferred);
    }

    private void FinishFlip(EndOfPipeWrite write, bool deferred)
    {
        IndirectArguments?.Clear();
        _host.NoteGuestSync();
        var hasLabel = write.Kind != EndOfPipeWriteKind.Flip;
        if (deferred && _host.TryPostPublicationFlip(QueueId,
            write with { WaitForGpu = hasLabel && CompletionLabelsRequireGpu }, out var immediate))
        {
            if (hasLabel)
            {
                // Both PublishLabel paths forget an older soft wait at this address. Only an
                // ordinary store can satisfy a paired wait after the CPU has reset the label.
                Landings?.Forget(write.Destination);
                _lastWriteAddress = write.Destination;
                _lastWriteValue = write.Value;
                _lastWritePacket = _packetSerial;
                _lastWriteLength = sizeof(uint);
                _lastWriteIsImmediate = immediate;
            }
        }
        else
        {
            var request = _host.PrepareFlip(QueueId, write.FlipHandle, write.FlipIndex, write.FlipMode, write.FlipArgument);
            write = write with { FlipRequestId = request };
            if (hasLabel && deferred) PublishLabel(in write, false);
            else if (hasLabel || !_host.TryDeferEndOfPipe(QueueId, in write)) _host.RecordEndOfPipe(in write);
        }
        _host.Flush();
    }

    internal void WaitForFlip(uint videoOutHandle, uint displayBufferIndex)
    {
        IndirectArguments?.Clear();
        _host.Flush();
        if (!_host.IsFlipDone((int)videoOutHandle, (int)displayBufferIndex))
        {
            Suspend();
            return;
        }

        _host.NoteGuestOrderPoint(GuestClock.Step());
        _host.NoteGuestSync();
    }
}
