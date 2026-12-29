// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.GpuCommands.Packets;

namespace SharpEmu.Libs.Gpu.GpuCommands;

public sealed partial class GpuCommandInterpreter
{
    internal static long RelaxedWaitHits;
    internal static long RelaxedWaitFallbacks;
    private const uint RewindValidBit = 1u << 31;
    private const uint RewindKnownBits = 0x8100_0000u;

    // Polls the label once; an unmet condition suspends the submission at this packet.
    internal void WaitOnMemory(uint compareFunction, ulong address, ulong reference, ulong mask, uint waitOperation, bool is64Bit)
    {
        if (address == 0)
        {
            throw _host.Fatal($"The wait address is zero: compare={compareFunction} reference=0x{reference:X16}.");
        }

        if (!WaitOperation.IsValid(waitOperation))
        {
            throw _host.Fatal($"The wait operation is not supported: operation=0x{waitOperation:X8} address=0x{address:X16}.");
        }

        if (!WaitOperation.ShouldExecute(waitOperation, ConditionalWaitEnabled))
        {
            return;
        }

        IndirectArguments?.Clear();
        // SHARPEMU_END_OF_PIPE_SOFT_WAITS: this packet's wait already passed on an earlier try. Only its advisory delay
        // resumes: the label is not read or compared again, so a later change of the label cannot undo the pass.
        if (_softWait is { } soft)
        {
            if (soft.Is(_execution, _packetAddress))
            {
                ResumeSoftWait(soft);
                return;
            }

            EndSoftWait();
        }

        // A deferred label is visible here at once; guest CPU threads see it after the dump before it.
        if (!_host.TryReadDeferredLabel(QueueId, address, is64Bit ? 8UL : 4UL, out var deferred, out var value))
        {
            SuspendForHost();
            return;
        }
        var stale = false;
        if (!deferred) value = ReadWaitOperand(address, is64Bit, allowStale: true, out stale);
        if (!WaitOperation.TryCompare(value, reference, mask, compareFunction, out var satisfied))
        {
            throw _host.Fatal($"The wait compare function is unknown: function={compareFunction} address=0x{address:X16}.");
        }

        if (stale)
        {
            if (satisfied)
            {
                Interlocked.Increment(ref RelaxedWaitHits);
            }
            else
            {
                Interlocked.Increment(ref RelaxedWaitFallbacks);
                value = ReadWaitOperand(address, is64Bit, allowStale: false, out _);
                _ = WaitOperation.TryCompare(value, reference, mask, compareFunction, out satisfied);
            }
        }

        if (!satisfied && TryReadOwnWrite(address, is64Bit, out var ownValue))
        {
            _ = WaitOperation.TryCompare(ownValue, reference, mask, compareFunction, out satisfied);
            if (satisfied)
            {
                _host.NoteGuestSync();
                return;
            }
        }

        if (!satisfied)
        {
            if (!deferred) Queues?.ForgetStreamStores(address, is64Bit ? 8UL : 4UL);
            UnmetWait = new LabelWait(compareFunction, address, reference, mask, is64Bit);
            Suspend();
            return;
        }

        var wait = new LabelWait(compareFunction, address, reference, mask, is64Bit);
        Queues?.NoteMetWait(in wait);
        OrderBehindLabel(in wait, deferred, value);
        // Met by the label bytes in guest memory, not a deferred label or this queue's own write.
        if (!deferred && Landings is { } landings && _execution is { } execution &&
            landings.Admit(QueueId, address, is64Bit ? 8 : 4, compareFunction, reference, mask, value, CompletedGpuTick) is { } landing)
        {
            ResumeSoftWait(new SoftWait(execution, execution.Depth, _packetAddress, landing, System.Diagnostics.Stopwatch.GetTimestamp()));
        }
    }

    // A label in guest memory met the wait: the CPU or the APR writes it after the data the commands behind it read, unless the
    // stream stored it itself.
    private void OrderBehindLabel(in LabelWait wait, bool deferred, ulong value)
    {
        if (!deferred && Queues?.HoldsStreamStore(wait.Address, value, wait.Is64Bit, _host.NewestGuestOrderPoint) != true)
        {
            _host.NoteGuestOrderPoint(GuestClock.Step());
        }

        _host.NoteGuestSync();
    }

    // The wait that stopped the last slice of this queue.
    internal LabelWait? UnmetWait { get; private set; }

    // Whether the label the queue stopped at meets its wait by now. Null when a look cannot tell.
    internal bool? MeetsWait() => UnmetWait?.IsMet(_host, QueueId);

    // SHARPEMU_END_OF_PIPE_SOFT_WAITS: the wait of this packet passed, on a label another queue's release wrote, but the
    // work in front of that release has not completed on the GPU. While another queue's head may run, the packet suspends
    // as an unmet wait does and runs again later, resuming only this delay; the wait then passes once that work completed,
    // once no other head may run, or at the deadline counted from the first suspension. A release
    // is used by one soft wait once.
    private void ResumeSoftWait(SoftWait soft)
    {
        var elapsed = System.Diagnostics.Stopwatch.GetTimestamp() - soft.Since;
        var landings = Landings;
        EndOfPipeLandings.Release? release =
            landings is null ? EndOfPipeLandings.Release.Off
            : soft.Landing.IsComplete(CompletedGpuTick) ? EndOfPipeLandings.Release.Complete
            : elapsed >= landings.CapTicks ? EndOfPipeLandings.Release.Cap
            : !MayDeferForLanding ? EndOfPipeLandings.Release.Idle
            : null;
        if (release is { } reason)
        {
            soft.Landing.ReleasedBy = reason;
            soft.Landing.Consume();
            _softWait = null;
            return;
        }

        _softWait = soft;
        _suspendedForLanding = true;
        Suspend();
    }

    // Ends a soft wait that no longer belongs to the packet running now (its submission was dropped or the queue reset).
    private void EndSoftWait()
    {
        if (_softWait is not { } soft)
        {
            return;
        }

        soft.Landing.Consume();
        _softWait = null;
        _suspendedForLanding = false;
    }

    // The packet a soft wait suspended: its submission's cursor stack, the depth and the packet address. Only the retry of
    // that packet resumes it; any other packet ends it.
    private sealed class SoftWait(PacketCursorStack execution, int depth, ulong packetAddress, EndOfPipeLanding landing, long since)
    {
        internal PacketCursorStack Execution { get; } = execution;

        internal EndOfPipeLanding Landing { get; } = landing;

        internal long Since { get; } = since;

        internal bool Is(PacketCursorStack? current, ulong currentPacket) =>
            ReferenceEquals(Execution, current) && current!.Depth == depth && currentPacket == packetAddress;
    }

    // The wait bit is PredicationZPassWaitOp: 0 (kWaitForQueryResults) stalls the command
    // processor until the results arrive, 1 (kDoNotPredicateIfQueryResultsNotReady) never
    // stalls and leaves the tagged packets unpredicated while the results are outstanding.
    internal void SetPredication(uint condition, uint operation, uint waitOperation, ulong address)
    {
        switch (operation)
        {
            case 0:
                // Clearing predication reads no memory, so no GPU result can be outstanding.
                PredicateSkip = false;
                Interlocked.Increment(ref _predicationClears);
                break;
            case 3:
            {
                if (address == 0)
                {
                    throw _host.Fatal("The predication address is zero.");
                }

                if (waitOperation != 0)
                {
                    // The results are outstanding while work is queued behind this packet, and
                    // the game asked for the packets to run unpredicated in that case.
                    PredicateSkip = false;
                    Interlocked.Increment(ref _predicationBoolUnpredicated);
                    break;
                }

                Interlocked.Increment(ref _predicationBoolWaiting);
                _host.FlushAndWait();
                var value = ReadQword(address);
                PredicateSkip = condition switch
                {
                    0 => value != 0,
                    1 => value == 0,
                    _ => throw _host.Fatal($"The predication condition is unknown: condition=0x{condition:X8} address=0x{address:X16}."),
                };
                TracePredication(condition, waitOperation, address, value);
                VisibilityResultTrace.Predicate(QueueId, SubmitId, address, value, condition, waitOperation, PredicateSkip);
                break;
            }

            default:
                throw _host.Fatal($"The predication operation is unknown: operation=0x{operation:X8} address=0x{address:X16}.");
        }
    }

    private static long _predicationTraceCount;
    private readonly Queue<(ulong Address, ulong Value, long Evaluation, long Timestamp)> _skippedPredicates = new();

    // Each evaluation decides which later predicated packets run; see docs/image-clear-tracing.md.
    private void TracePredication(uint condition, uint waitOperation, ulong address, ulong value)
    {
        if (!Images.ImageClearTrace.Enabled) return;
        var evaluation = Interlocked.Increment(ref _predicationTraceCount);
        RecheckSkippedPredicates(evaluation);
        if (evaluation > 256) return;
        Console.Error.WriteLine($"[GPU][TRACE] Predication address=0x{address:X16} value=0x{value:X16} condition={condition} " +
            $"wait={waitOperation} skip={PredicateSkip} evaluation={evaluation}");
        if (evaluation <= 32) _host.TraceWritersOf($"predicate=0x{address:X16}", address, sizeof(ulong));
        if (PredicateSkip && _skippedPredicates.Count < 64)
            _skippedPredicates.Enqueue((address, value, evaluation, System.Diagnostics.Stopwatch.GetTimestamp()));
    }

    // A value that changes after its evaluation shows a writer that ran too late for the skip decision.
    private void RecheckSkippedPredicates(long evaluation)
    {
        Span<byte> bytes = stackalloc byte[sizeof(ulong)];
        for (var remaining = _skippedPredicates.Count; remaining > 0; remaining--)
        {
            var entry = _skippedPredicates.Dequeue();
            var current = _host.TryReadGuest(entry.Address, bytes) ? System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(bytes) : entry.Value;
            if (current != entry.Value)
            {
                var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(entry.Timestamp).TotalMilliseconds;
                Console.Error.WriteLine($"[GPU][TRACE] PredicationChanged address=0x{entry.Address:X16} evaluated=0x{entry.Value:X16} " +
                    $"now=0x{current:X16} evaluation={entry.Evaluation} laterEvaluations={evaluation - entry.Evaluation} elapsedMs={elapsed:F3}");
                continue;
            }
            if (evaluation - entry.Evaluation < 64) _skippedPredicates.Enqueue(entry);
        }
    }

    internal void WaitForConstantEngine()
    {
        if (ConstantEngineCount <= DrawEngineCount && !ConstantEngineComplete)
        {
            Suspend();
        }
    }

    internal void WaitForDrawEngineDifference(uint difference)
    {
        if (DrawEngineCount > ConstantEngineCount)
        {
            throw _host.Fatal($"The DE counter is ahead of the CE counter: de={DrawEngineCount} ce={ConstantEngineCount}.");
        }

        if (ConstantEngineCount - DrawEngineCount >= difference)
        {
            Suspend();
        }
    }

    private const int MaxValidRewinds = 4096;
    // When the guest made a rewind valid through our library (GuestClock), by the address of its packet.
    private static readonly Dictionary<ulong, long> _validRewinds = [];

    // Called before the packet is written, so that whoever sees the valid bit finds the time.
    internal static void NoteRewind(ulong packetAddress, bool valid)
    {
        lock (_validRewinds)
        {
            if (_validRewinds.Count >= MaxValidRewinds) _validRewinds.Clear();
            if (valid) _validRewinds[packetAddress] = GuestClock.Step();
            else _validRewinds.Remove(packetAddress);
        }
    }

    internal void WaitForRewind(bool valid, ulong packetAddress)
    {
        if (!valid)
        {
            NoteRewind(packetAddress, valid: false);
            Suspend();
            return;
        }

        // The CPU sets the valid bit after it wrote the rest of the buffer and the memory its commands read. The time holds for one pass:
        // the guest may write the next packet at this address without us.
        long madeAt;
        lock (_validRewinds)
        {
            if (!_validRewinds.Remove(packetAddress, out madeAt)) madeAt = GuestClock.Step();
        }

        _host.NoteGuestOrderPoint(madeAt);
        _host.NoteGuestSync();
    }

    internal uint WaitRegisterMemory32Packet(in PacketContext packet, ReadOnlySpan<uint> payload) =>
        WaitRegisterMemoryPacket(packet, payload, is64Bit: false);

    internal uint WaitRegisterMemory64Packet(in PacketContext packet, ReadOnlySpan<uint> payload) =>
        WaitRegisterMemoryPacket(packet, payload, is64Bit: true);

    private uint WaitRegisterMemoryPacket(in PacketContext packet, ReadOnlySpan<uint> payload, bool is64Bit)
    {
        Diagnostics.DispatchRunTally.NoteWait();
        var valueDwords = is64Bit ? 2u : 1u;
        var payloadDwords = 4u + (valueDwords * 2u);
        var opcode = is64Bit ? PacketOpcode.WaitRegisterMemory64 : PacketOpcode.WaitRegisterMemory;
        if (packet.Opcode != opcode || packet.CustomCode != 0 || packet.Length != payloadDwords + 1)
        {
            throw _host.Fatal($"The wait packet header is not supported: header=0x{packet.Header:X8} address=0x{packet.PacketAddress:X16}.");
        }

        var alignmentMask = is64Bit ? 0x7u : 0x3u;
        var control = payload[0];
        var address = (payload[1] & ~alignmentMask) | ((ulong)(payload[2] & 0x3FFFFu) << 32);
        var reference = ReadValue(payload, 3, is64Bit);
        var mask = ReadValue(payload, 3 + (int)valueDwords, is64Bit);
        if ((control & 0x10u) == 0)
        {
            throw _host.Fatal($"A register-space wait is not supported: control=0x{control:X8} address=0x{packet.PacketAddress:X16}.");
        }

        // A driver display wait carries a bounded queue-order wait in its padding. A plain
        // poll here could block on the same frame's later flip after the CPU recorded it.
        if (is64Bit && control == 0x06000113 && reference == 0 && mask == ulong.MaxValue &&
            packet.Remaining >= 29)
        {
            Span<uint> tail = stackalloc uint[5];
            if (TryReadCommand(packet.PacketAddress + 9 * sizeof(uint), System.Runtime.InteropServices.MemoryMarshal.AsBytes(tail)) &&
                tail[0] == 0xc0017904 && tail[1] == 0x342 && (tail[2] & 0xffffffe0) == 0xcb000020 &&
                tail[3] == PacketHeader.Make(17, PacketOpcode.Nop) && tail[4] == VideoOut.VideoOutExports.WaitFlipPadMagic)
                return payloadDwords;
        }
        WaitOnMemory(control & 0x7u, address, reference, mask, WaitOperation.Decode(control, is64Bit), is64Bit);
        return payloadDwords;
    }

    private static ulong ReadValue(ReadOnlySpan<uint> payload, int index, bool is64Bit) =>
        is64Bit ? payload[index] | ((ulong)payload[index + 1] << 32) : payload[index];

    internal uint ConditionalExecutePacket(in PacketContext packet, ReadOnlySpan<uint> payload)
    {
        var payloadDwords = packet.Length - 1;
        if (payloadDwords < 4)
        {
            throw _host.Fatal($"The conditional-execute packet is too short: length={packet.Length} address=0x{packet.PacketAddress:X16}.");
        }

        var address = ((ulong)payload[1] << 32) | (payload[0] & 0xFFFF_FFFCu);
        var control = payload[0] & 0x3u;
        var executeCount = payload[3] & 0x3FFFu;
        if (control != 0 || payload[2] != 0 || address == 0 || payloadDwords + executeCount >= packet.Remaining)
        {
            throw _host.Fatal(
                $"The conditional-execute packet is not supported: control={control} reserved=0x{payload[2]:X8} " +
                $"address=0x{address:X16} count={executeCount} remaining={packet.Remaining}.");
        }

        // What is done whatever the predicate says needs no predicate.
        var paused = _conditionalBlock is { } last && last.SubmitId == SubmitId && last.PacketAddress == packet.PacketAddress ? last : default;
        _conditionalBlock = null;
        var settled = paused.SettledDwords;
        if (!_host.TryPeekGuest(address, stackalloc byte[sizeof(uint)]))
        {
            settled = SettleConditionalBlock(packet.PacketAddress + (payloadDwords + 1) * sizeof(uint), executeCount, settled, out var waits);
            if (settled == executeCount) return payloadDwords + executeCount;

            // Another queue may meet the wait while the predicate is on its way. Lists of compute queues stay in order without a pause.
            // At shutdown the thread that has to land the predicate drains the queues itself.
            if (waits && !IsComputeQueue && Queues?.IsStopping != true &&
                (paused.Predicate ?? _host.BeginGuestReadback(address, sizeof(uint))) is { IsCompleted: false } predicate)
            {
                _conditionalBlock = new ConditionalBlock(SubmitId, packet.PacketAddress, settled, predicate);
                Queues?.HoldLaterWork(QueueId, AdmissionOrdinal);
                Suspend();
                return payloadDwords;
            }
        }

        if (ReadDword(address) != 0) return payloadDwords + settled;
        TraceSkippedPackets("conditional-execute", packet.PacketAddress + (payloadDwords + 1) * sizeof(uint), executeCount, (uint)address);
        return payloadDwords + executeCount;
    }

    internal uint SetPredicationPacket(in PacketContext packet, ReadOnlySpan<uint> payload)
    {
        var payloadDwords = packet.Length - 1;
        if (payloadDwords < 2)
        {
            throw _host.Fatal($"The predication packet is too short: length={packet.Length} address=0x{packet.PacketAddress:X16}.");
        }

        const uint flagsMask = 0x0007_1100u;
        uint flags;
        ulong address;
        if (payloadDwords >= 3 && (payload[0] & ~flagsMask) == 0 && payload[2] <= 0xFFFFu)
        {
            flags = payload[0];
            address = ((ulong)payload[2] << 32) | (payload[1] & 0xFFFF_FFF0u);
        }
        else
        {
            flags = payload[1];
            address = (payload[0] & 0xFFFF_FFF0u) | ((ulong)(payload[1] & 0xFFu) << 32);
        }

        SetPredication((flags >> 8) & 0x1u, (flags >> 16) & 0x7u, (flags >> 12) & 0x1u, address);
        return payloadDwords;
    }

    internal uint RewindPacket(in PacketContext packet, ReadOnlySpan<uint> payload)
    {
        if (packet.Header != PacketHeader.Make(2, PacketOpcode.Rewind) || (payload[0] & ~RewindKnownBits) != 0)
        {
            throw _host.Fatal($"The rewind packet is not supported: header=0x{packet.Header:X8} body=0x{payload[0]:X8} address=0x{packet.PacketAddress:X16}.");
        }

        WaitForRewind((payload[0] & RewindValidBit) != 0, packet.PacketAddress);
        return 1;
    }

    internal uint IncrementCeCounterPacket(in PacketContext packet, ReadOnlySpan<uint> payload)
    {
        RequireExactPacket(packet, PacketHeader.Make(2, PacketOpcode.IncrementCeCounter), payload[0], 1);
        ConstantEngineCount++;
        return 1;
    }

    internal uint IncrementDeCounterPacket(in PacketContext packet, ReadOnlySpan<uint> payload)
    {
        RequireExactPacket(packet, PacketHeader.Make(2, PacketOpcode.IncrementDeCounter), payload[0], 0);
        DrawEngineCount++;
        return 1;
    }

    internal uint WaitOnCeCounterPacket(in PacketContext packet, ReadOnlySpan<uint> payload)
    {
        RequireExactPacket(packet, PacketHeader.Make(2, PacketOpcode.WaitOnCeCounter), payload[0], 1);
        WaitForConstantEngine();
        return 1;
    }

    internal uint WaitOnDeCounterDiffPacket(in PacketContext packet, ReadOnlySpan<uint> payload)
    {
        if (packet.Header != PacketHeader.Make(2, PacketOpcode.WaitOnDeCounterDiff))
        {
            throw _host.Fatal($"The DE counter wait header is not supported: header=0x{packet.Header:X8}.");
        }

        WaitForDrawEngineDifference(payload[0]);
        return 1;
    }

    private void RequireExactPacket(in PacketContext packet, uint header, uint body, uint expectedBody)
    {
        if (packet.Header != header || body != expectedBody)
        {
            throw _host.Fatal($"The packet is not supported: header=0x{packet.Header:X8} body=0x{body:X8} address=0x{packet.PacketAddress:X16}.");
        }
    }
}
