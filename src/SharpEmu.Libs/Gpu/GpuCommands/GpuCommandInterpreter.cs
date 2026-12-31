// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Diagnostics;
using System.Runtime.InteropServices;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Gpu.GpuCommands.Registers;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.Libs.VideoOut;

namespace SharpEmu.Libs.Gpu.GpuCommands;

// The packet a handler executes: header fields plus its position in the cursor.
public readonly record struct PacketContext(uint Header, ulong PacketAddress, uint Offset, uint Remaining, uint Total)
{
    public uint Length => PacketHeader.Length(Header);

    public uint Opcode => PacketHeader.Opcode(Header);

    public uint CustomCode => PacketHeader.CustomCode(Header);
}

public readonly record struct FlipRequest(int Handle, int Index, int FlipMode, long FlipArgument);

// Parses one queue's command stream and keeps that queue's register and packet state.
public sealed partial class GpuCommandInterpreter
{
    public const int ComputeQueueBase = 0x20;
    public const uint ConstantRamDwords = 0x3000;
    public const uint RingChunkBytes = 0x10000;

    private readonly ICommandStreamHost _host;
    private readonly RegisterBanks.CommandStampBatch _commandStamps = new();
    private PacketHandler?[] _packetHandlers = PacketDispatchTable.Opcodes;
    private readonly List<uint[]> _payloadScratchByDepth = new();
    private readonly List<PacketWindow> _packetWindowsByDepth = new();
    private long _packetWindowGeneration;
    private PendingCommandSignal _pendingCommands = PendingCommandSignal.AlwaysRaised;
    private readonly uint[] _constantRam = new uint[ConstantRamDwords];
    private PacketCursorStack? _execution;
    private bool _chainRequested;
    private ulong _packetSerial;
    private ReadOnlyMemory<byte> _submittedCommands;
    private IReadOnlyDictionary<ulong, byte[]>? _submittedRegisterTables;
    private ulong _submittedCommandAddress;
    private ulong _lastWriteAddress;
    private ulong _lastWriteValue;
    private int _lastWriteLength;
    private ulong _lastWritePacket;
    private Func<bool>? _lastWriteIsImmediate;
    // SHARPEMU_END_OF_PIPE_SOFT_WAITS: the packet whose passed wait waits softly for a release, whether the last slice
    // stopped for it, and the address of the packet whose handler runs now.
    private SoftWait? _softWait;
    private bool _suspendedForLanding;
    private ulong _packetAddress;
    // The deferred dispatch runs of the stream thread, the rollback a handler asked for, and the raw shader register
    // mirror's undo log while a run is open.
    private IDeferredDispatchRuns? _runs;
    private DeferredRewind? _rewind;
    private readonly List<(uint Offset, uint Value, bool Written)> _runUndo = new();

    public GpuCommandInterpreter(ICommandStreamHost host, int queueId, int interruptEventId)
    {
        _host = host;
        _indirectArguments = new(host);
        QueueId = queueId;
        InterruptEventId = interruptEventId;
        TypedRegisters = new RegisterBanks(host.Fatal);
    }

    private readonly IndirectArgumentWindow _indirectArguments;
    internal bool RunsNativeCommands => ReferenceEquals(_packetHandlers, PacketDispatchTable.Opcodes);
    internal IndirectArgumentWindow? IndirectArguments => RunsNativeCommands &&
        _host.IndirectArgumentWrites is not null ? _indirectArguments : null;

    public int QueueId { get; }

    public bool CompletionLabelsRequireGpu { get; set; }

    internal void SetPacketHandlers(PacketHandler?[] handlers)
    {
        if (handlers.Length != 256)
            throw new ArgumentException("A packet dispatch table must contain 256 entries.", nameof(handlers));
        _packetHandlers = handlers;
    }

    public int InterruptEventId { get; }

    public bool IsComputeQueue => InterruptEventId >= ComputeQueueBase;

    // SHARPEMU_END_OF_PIPE_SOFT_WAITS: the releases of every queue, set by the command stream queue; null when off.
    internal EndOfPipeLandings? Landings { get; set; }

    // Set by the command stream queue for each slice: another queue's head may run now, and the newest completed GPU tick.
    internal bool MayDeferForLanding { get; set; }

    internal ulong CompletedGpuTick { get; set; }

    // The release the last slice stopped for, or null, and when its soft wait began; the queue keeps such a head runnable,
    // behind the other queues, until the same deadline.
    internal EndOfPipeLanding? TakeLandingDeferral(out long since)
    {
        since = _softWait?.Since ?? 0;
        if (!_suspendedForLanding || _softWait is null)
        {
            return null;
        }

        _suspendedForLanding = false;
        return _softWait.Landing;
    }

    public CommandRegisterBanks Registers { get; } = new();

    // The typed banks the render executor reads; the dictionaries feed the translation they replace.
    public RegisterBanks TypedRegisters { get; }

    public ulong SubmitId { get; set; }

    public uint IndexTypeAndSize { get; private set; }

    public uint IndexBufferSize { get; private set; }

    public ulong IndexBaseAddress { get; private set; }

    public ulong DrawIndirectArgumentsBase { get; private set; }

    public ulong DispatchIndirectArgumentsBase { get; private set; }

    // Persistent draw state (NUM_INSTANCES). Indirect draws update it for later draws as
    // IndirectInstanceInherit says; with All, one resolved on the GPU leaves the count in
    // guest memory, read only if a later draw needs it.
    public uint InstanceCount
    {
        get
        {
            if (_deferredInstanceCountAddress != 0)
            {
                _instanceCount = ReadDword(_deferredInstanceCountAddress);
                _deferredInstanceCountAddress = 0;
            }

            return _instanceCount;
        }
        private set
        {
            _instanceCount = value;
            _deferredInstanceCountAddress = 0;
        }
    }

    private uint _instanceCount = 1;
    private ulong _deferredInstanceCountAddress;

    public uint DrawIndexOffset { get; private set; }

    public uint UserDataMarker { get; private set; }

    public bool PredicateSkip { get; private set; }

    public bool ConditionalWaitEnabled { get; private set; }

    public FlipRequest PendingFlip { get; private set; }

    public uint ConstantEngineCount { get; private set; }

    public uint DrawEngineCount { get; private set; }

    public bool ConstantEngineComplete { get; set; }

    private readonly ulong[] _syntheticOcclusionCounters = new ulong[4];
    private ulong _occlusionCounterStart;
    private int _selectedOcclusionCounter;
    private uint _occlusionDumpStrideBytes = 16;
    private uint _occlusionDumpInstanceMask = 0xFFFF;

    public ulong SyntheticOcclusionCounter => _syntheticOcclusionCounters[_selectedOcclusionCounter];

    private static long _occlusionWrites;
    private static long _pixelPipeStatControls;
    private static long _pixelPipeStatResets;
    private static long _predicationClears;
    private static long _predicationBoolWaiting;
    private static long _predicationBoolUnpredicated;

    public static string TakePredicationReport() =>
        FormattableString.Invariant($"[PERF][PREDICATION] occlusion_writes={Interlocked.Exchange(ref _occlusionWrites, 0)} clears={Interlocked.Exchange(ref _predicationClears, 0)} ") +
        FormattableString.Invariant($"bool_wait_flushes={Interlocked.Exchange(ref _predicationBoolWaiting, 0)} bool_unpredicated={Interlocked.Exchange(ref _predicationBoolUnpredicated, 0)} ") +
        FormattableString.Invariant($"stat_control={Interlocked.Exchange(ref _pixelPipeStatControls, 0)} stat_reset={Interlocked.Exchange(ref _pixelPipeStatResets, 0)} ") +
        FormattableString.Invariant($"count_control_writes={Interlocked.Exchange(ref global::SharpEmu.Libs.Gpu.GpuCommands.Registers.RegisterWriters.DbCountControlWrites, 0)} count_control_last=0x{Interlocked.Read(ref global::SharpEmu.Libs.Gpu.GpuCommands.Registers.RegisterWriters.DbCountControlLastValue):X}");

    public ulong AtomicReturnMeData { get; private set; }

    public bool AtomicReturnMeValid { get; private set; }

    public ulong AtomicReturnPfpData { get; private set; }

    public bool AtomicReturnPfpValid { get; private set; }

    public ReadOnlySpan<uint> ConstantRam => _constantRam;

    public void Reset()
    {
        var before = TypedRegisters.Context;
        _lastWriteLength = 0;
        _displayWaitAddress = 0;
        // A register reset leaves labels in memory as they are; only this queue's own soft wait ends.
        EndSoftWait();
        IndirectArguments?.Clear();
        Registers.Reset();
        TypedRegisters.Reset();
        LoadContextDefaults();
        IndexTypeAndSize = 0;
        IndexBufferSize = 0;
        UserDataMarker = 0;
        DrawIndirectArgumentsBase = 0;
        DispatchIndirectArgumentsBase = 0;
        Array.Clear(_constantRam);
        if (Rendering.ScissorTrace.Instance is { Active: true } trace)
            trace.ContextOperation(SubmitId, QueueId, 0, "Reset", TypedRegisters, before);
    }

    // The queue-reset packets also drop the index base, the instance count and the wait condition.
    public void ResetForQueueReset()
    {
        Reset();
        IndexBaseAddress = 0;
        InstanceCount = 1;
        DrawIndexOffset = 0;
        ConditionalWaitEnabled = false;
        _host.OnQueueReset(QueueId);
    }

    public void ResetCounters()
    {
        DrawEngineCount = 0;
        ConstantEngineCount = 0;
        ConstantEngineComplete = false;
    }

    public void SetFlip(FlipRequest flip) => PendingFlip = flip;

    public SubmissionProgress Process(PacketCursorStack execution, ulong address, uint dwordCount,
        ReadOnlyMemory<byte> commandBytes = default, IReadOnlyDictionary<ulong, byte[]>? registerTables = null)
    {
        if (_execution is not null)
        {
            throw _host.Fatal($"The command interpreter is already running a stream: queue={QueueId}.");
        }

        if (execution.IsEmpty && dwordCount != 0)
        {
            IndirectArguments?.Clear();
            execution.Push(new PacketCursor(address, dwordCount, ringChunkBase: address));
        }

        execution.Suspended = false;
        execution.MadeProgress = false;
        UnmetWait = null;
        HeldByHost = false;
        _suspendedForLanding = false;
        // A soft wait of a submission that will not run again (dropped, cancelled or discarded) ends here.
        if (_softWait is { } soft && !ReferenceEquals(soft.Execution, execution))
        {
            EndSoftWait();
        }
        // Forwarding is local to this slice, never a cached signal from an older submission.
        _lastWriteLength = 0;
        _pendingCommands = _host.CommandSignal;
        _packetWindowGeneration++;
        _submittedCommands = commandBytes;
        _submittedRegisterTables = registerTables;
        _submittedCommandAddress = address;
        _execution = execution;
        _runs = _host.DispatchRuns;
        _host.ComputeTickets?.NoteStreamWait();
        try
        {
            _commandStamps.Begin(TypedRegisters);
            _runsRegisterPackets = !RenderPhaseProfile.Enabled && !Diagnostics.PacketHandlerTally.Enabled &&
                !SharpEmu.HLE.Diagnostics.LiveComparison.IsActive(SharpEmu.HLE.Diagnostics.LiveComparison.NoDirectPackets);
            var direct = _runsRegisterPackets && !commandBytes.IsEmpty &&
                (ulong)commandBytes.Length == (ulong)dwordCount * sizeof(uint) && address <= ulong.MaxValue - (ulong)commandBytes.Length;
            RunPackets(execution, 0, direct ? MemoryMarshal.Cast<byte, uint>(commandBytes.Span) : default);
        }
        finally
        {
            TypedRegisters.EndCommandStamps();
            if (execution.IsEmpty) IndirectArguments?.Clear();
            _execution = null;
            _submittedCommands = default;
            _submittedRegisterTables = null;
        }

        return execution.IsEmpty ? SubmissionProgress.Complete : SubmissionProgress.Blocked;
    }

    // Runs a nested buffer to completion before the calling packet finishes.
    public void RunIndirectBuffer(ulong address, uint dwordCount)
    {
        var execution = RequireExecution();
        if (dwordCount == 0)
        {
            return;
        }

        if (execution.Depth >= PacketCursorStack.MaxDepth)
        {
            throw _host.Fatal($"The indirect buffer nesting is too deep: depth={execution.Depth} address=0x{address:X16} dwords={dwordCount}.");
        }

        var stopDepth = execution.Depth;
        ReadBehindEarlierWork(address, dwordCount);
        execution.Push(new PacketCursor(address, dwordCount, ringChunkBase: address));
        RunPackets(execution, stopDepth);
    }

    // Replaces the current buffer with another one at the same depth; the chaining packet ends its buffer.
    private void ChainToBuffer(ulong address, uint dwordCount, bool followedChunkAdvance = false)
    {
        var execution = RequireExecution();
        if (!followedChunkAdvance)
        {
            ReadBehindEarlierWork(address, dwordCount);
        }

        execution.Pop();
        execution.Push(new PacketCursor(address, dwordCount, ringChunkBase: address, followedChunkAdvance));
        _chainRequested = true;
    }

    // Earlier work in the stream can build the buffer a packet calls or chains to (a GPU pass that writes
    // a dispatch list). An operand read completes that work first, so the packets read next hold what it
    // wrote; the read names the whole buffer, so a host that waits for that work brings all of it in at once.
    // A ring chunk the guest still appends to is read as it is written.
    private void ReadBehindEarlierWork(ulong address, uint dwordCount)
    {
        Span<byte> first = stackalloc byte[sizeof(uint)];
        _ = _host.TryReadCommandSpan(address, first, CommandSpan(address, BufferEnd(address, dwordCount)), operand: true);
    }

    // The most of a command buffer one read names to the host (ICommandStreamHost.TryReadCommandSpan).
    internal const ulong MaxCommandSpanBytes = 1UL << 20;

    private static ulong BufferEnd(ulong address, uint dwordCount) => address + (ulong)dwordCount * sizeof(uint);

    // The bytes from the address to the end of its buffer, bounded; zero when the address is at or past the end.
    private static ulong CommandSpan(ulong address, ulong bufferEnd) =>
        bufferEnd > address ? Math.Min(bufferEnd - address, MaxCommandSpanBytes) : 0;

    public void Suspend() => RequireExecution().Suspended = true;

    // Stops at a packet that the host lets pass later, whatever the guest does.
    private void SuspendForHost()
    {
        HeldByHost = true;
        Suspend();
    }

    internal bool HeldByHost { get; private set; }

    // A paired wait must still observe this queue's immediate label store when the CPU
    // resets the live address for the next frame between the two packets (Dead Cells).
    private bool TryReadOwnWrite(ulong address, bool is64Bit, out ulong value)
    {
        value = 0;
        if (address != _lastWriteAddress || _packetSerial - _lastWritePacket > 2 ||
            _lastWriteLength < (is64Bit ? sizeof(ulong) : sizeof(uint)) || _lastWriteIsImmediate?.Invoke() == false)
        {
            return false;
        }
        value = is64Bit ? _lastWriteValue : (uint)_lastWriteValue;
        return true;
    }

    private PacketCursorStack RequireExecution() =>
        _execution ?? throw _host.Fatal($"No command stream is running: queue={QueueId}.");

    private void RunPackets(PacketCursorStack execution, int stopDepth, ReadOnlySpan<uint> submitted = default)
    {
        while (execution.Depth > stopDepth)
        {
            if (_pendingCommands.IsRaised)
            {
                _host.RunPendingCommands();
            }

            var cursorIndex = execution.Depth - 1;
            ref var cursor = ref execution.At(cursorIndex);
            if (cursor.Offset > cursor.DwordCount)
            {
                throw _host.Fatal($"The packet cursor is past its buffer: offset={cursor.Offset} dwords={cursor.DwordCount} address=0x{cursor.Address:X16}.");
            }

            if (cursor.DeferredAdvance != 0)
            {
                if (cursor.DeferredAdvance > cursor.Remaining)
                {
                    throw _host.Fatal($"The deferred advance is past the buffer: advance={cursor.DeferredAdvance} remaining={cursor.Remaining} address=0x{cursor.Address:X16}.");
                }

                cursor.Offset += cursor.DeferredAdvance;
                cursor.DeferredAdvance = 0;
                execution.MadeProgress = true;
                continue;
            }

            if (cursor.Offset == cursor.DwordCount)
            {
                // A run belongs to its buffer; it closes before the buffer does.
                if (_runs is { Active: true } && CloseRun(execution))
                {
                    continue;
                }

                execution.Pop();
                continue;
            }

            var packetAddress = cursor.Address + ((ulong)cursor.Offset * sizeof(uint));
            uint header;
            ReadOnlySpan<uint> words;
            // The submitted root has immutable bytes, a window its own copy. A chain can replace the cursor at the same depth.
            if (cursorIndex == 0 && cursor.DwordCount == submitted.Length && cursor.Address == _submittedCommandAddress &&
                !cursor.FollowedChunkAdvance)
            {
                words = submitted[(int)cursor.Offset..];
                if (RunRegisterPackets(execution, ref cursor, words)) continue;
                header = words[0];
            }
            else if (!cursor.FollowedChunkAdvance && !(words = SubmittedWordsAt(packetAddress, cursor.Remaining)).IsEmpty)
            {
                if (_runsRegisterPackets && RunRegisterPackets(execution, ref cursor, words)) continue;
                header = words[0];
            }
            else
            {
                using var read = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.CommandPacketRead);
                var window = ObtainPacketWindow(cursorIndex, in cursor, packetAddress);
                var index = window?.IndexOf(packetAddress) ?? 0;
                words = window is null ? default : window.Words.AsSpan(index, (int)Math.Min(window.DwordCount - (uint)index, cursor.Remaining));
                if (_runsRegisterPackets && RunRegisterPackets(execution, ref cursor, words)) continue;
                header = words.IsEmpty ? ReadDword(packetAddress, RenderPhaseProfile.CommandReadKind.Header) : words[0];
            }

            _packetSerial++;
            var total = cursor.DwordCount;
            var remaining = cursor.Remaining;
            var offset = cursor.Offset;

            if (header == PacketHeader.FillerHeader || PacketHeader.IsHeaderOnlyNop(header))
            {
                cursor.Offset++;
                execution.MadeProgress = true;
                continue;
            }

            // Ring memory the guest has not written yet; retry after it appends more.
            if (header == 0 && cursor.FollowedChunkAdvance)
            {
                if (_runs is { Active: true } && CloseRun(execution))
                {
                    continue;
                }

                execution.Suspended = true;
                return;
            }

            // The guest appends to such a chunk without a submission, after it stored what the packet reads.
            if (cursor.FollowedChunkAdvance) _host.NoteGuestOrderPoint(GuestClock.Step());
            if (PacketHeader.Length(header) > remaining && !RunsNativeCommands && TranslatedPackets is { } translated &&
                translated.DropsOverrun(header, remaining, packetAddress))
            {
                cursor.Offset = cursor.DwordCount;
                execution.MadeProgress = true;
                continue;
            }

            if (remaining < 2)
            {
                throw _host.Fatal($"The packet is shorter than two dwords: offset=0x{offset:X5} header=0x{header:X8} address=0x{packetAddress:X16}.");
            }

            var length = PacketHeader.Length(header);
            if (length > remaining)
            {
                throw _host.Fatal($"The packet is longer than the buffer: offset=0x{offset:X5} header=0x{header:X8} length={length} remaining={remaining} address=0x{packetAddress:X16}.");
            }

            if (PacketHeader.IsPredicated(header) && PredicateSkip)
            {
                TraceSkippedPackets("predicated", packetAddress, length, PacketHeader.Opcode(header));
                cursor.Offset += length;
                execution.MadeProgress = true;
                continue;
            }

            var opcode = PacketHeader.Opcode(header);
            // Only a wait or an inert NOP/marker may separate the store and its paired wait.
            // Draws, dispatches and transfers may produce a newer GPU value at the same address.
            if (opcode is not (PacketOpcode.WaitRegisterMemory or PacketOpcode.WaitRegisterMemory64) &&
                !(opcode == PacketOpcode.Nop && PacketHeader.CustomCode(header) is
                    0 or PacketCustomCode.PushMarker or PacketCustomCode.PopMarker or
                    PacketCustomCode.WaitMemory32 or PacketCustomCode.WaitMemory64))
            {
                _lastWriteLength = 0;
            }
            var handler = _packetHandlers[opcode];
            if (handler is null)
            {
                DumpUnknownPacket(cursor, offset);
                throw _host.Fatal($"The packet opcode is unknown: offset=0x{offset:X5} header=0x{header:X8} opcode=0x{opcode:X2} address=0x{packetAddress:X16}.");
            }

            ReadOnlySpan<uint> payload;
            if (length <= words.Length)
            {
                payload = words.Slice(1, (int)length - 1);
            }
            else
            {
                using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.CommandPacketRead))
                {
                    payload = ReadPayload(cursorIndex, packetAddress, length - 1,
                        cursor.FollowedChunkAdvance ? 0 : BufferEnd(cursor.Address, cursor.DwordCount));
                }
            }

            if (!KeepsPacketWindows(header, payload))
            {
                _packetWindowGeneration++;
            }

            // Any packet but a run packet closes an open run first, and breaks the chain of same-program dispatches that
            // opens one.
            if (_runs is { } runs && EndsRunChain(header, payload, _indirectArguments.HasReads))
            {
                runs.BreakChain();
                if (runs.Active && CloseRun(execution))
                {
                    continue;
                }
            }

            var packet = new PacketContext(header & ~1u, packetAddress, offset, remaining, total);
            _packetAddress = packetAddress;
            var consumed = Diagnostics.PacketHandlerTally.Enabled
                ? DispatchProfiled(handler, in packet, header, words, payload)
                : DispatchPacket(handler, in packet, header, words, payload);
            if (WaitsForMemory(header))
            {
                _host.ComputeTickets?.NoteStreamWait();
            }

            // The handler closed a run whose member was poisoned; the packets run again from the rollback point.
            if (_rewind is { } rewind)
            {
                _rewind = null;
                ApplyRewind(execution, rewind);
                continue;
            }

            if (consumed > remaining)
            {
                throw _host.Fatal($"The handler consumed more than the buffer holds: consumed={consumed} remaining={remaining} header=0x{header:X8} address=0x{packetAddress:X16}.");
            }

            if (execution.Suspended)
            {
                if (execution.Depth > cursorIndex + 1 && !_chainRequested)
                {
                    execution.At(cursorIndex).DeferredAdvance = consumed;
                }

                _chainRequested = false;
                return;
            }

            if (_chainRequested)
            {
                _chainRequested = false;
                execution.MadeProgress = true;
                continue;
            }

            if (execution.Depth != cursorIndex + 1)
            {
                throw _host.Fatal($"The cursor stack changed under a packet: depth={execution.Depth} expected={cursorIndex + 1} header=0x{header:X8}.");
            }

            execution.At(cursorIndex).Offset += consumed;
            execution.MadeProgress = true;
        }
    }

    internal static bool IsInertNop(uint customCode, uint length, ReadOnlySpan<uint> payload) => customCode switch
    {
        PacketCustomCode.Zero => !(length == 17 && payload[0] == VideoOutExports.WaitFlipPadMagic) &&
            !((payload[0] & 0xFFFF_0000u) == MarkerMagic && MarkerHasSideEffect(payload[0] & 0xFFFu)),
        PacketCustomCode.PushMarker or PacketCustomCode.PopMarker => true,
        _ => false,
    };

    private bool _runsRegisterPackets;

    // These handlers cannot change the cursor stack or suspend, and keep the packet windows. Leave predicate checks, run closure
    // and malformed packets to the general loop, including table reads that could rewind an open run.
    private bool RunRegisterPackets(PacketCursorStack execution, ref PacketCursor cursor, ReadOnlySpan<uint> words)
    {
        if (!RunsNativeCommands)
        {
            return TranslatedPackets is { } translated && RunTranslatedPackets(execution, ref cursor, words, translated);
        }

        var start = cursor.Offset;
        while (!words.IsEmpty)
        {
            var header = words[0];
            uint consumed = 1;
            if (header != PacketHeader.FillerHeader && !PacketHeader.IsHeaderOnlyNop(header))
            {
                var length = PacketHeader.Length(header);
                if (length > words.Length || PacketHeader.IsPredicated(header)) break;
                var opcode = PacketHeader.Opcode(header);
                var payload = words.Slice(1, (int)length - 1);
                if (opcode == PacketOpcode.Nop)
                {
                    if (!IsInertNop(PacketHeader.CustomCode(header), length, payload)) break;
                }
                else if (opcode is PacketOpcode.SetUserConfigRegister or PacketOpcode.SetUserConfigRegisterIndex or
                    PacketOpcode.SetShaderRegisterIndirect or PacketOpcode.SetContextRegisterIndirect or PacketOpcode.SetUserConfigRegisterIndirect)
                {
                    if (_runs is { Active: true } or { IsOpen: true }) break;
                }
                else if (opcode is not (PacketOpcode.SetShaderRegister or PacketOpcode.IndexBase or
                    PacketOpcode.IndexBufferSize or PacketOpcode.IndexType or PacketOpcode.NumInstances or PacketOpcode.SetBase)) break;

                if (_runs is { } runs && !IsRunPacket(header, payload))
                {
                    if (runs.Active) break;
                    runs.BreakChain();
                }

                if (opcode != PacketOpcode.Nop) _lastWriteLength = 0;
                _packetAddress = cursor.Address + (ulong)cursor.Offset * sizeof(uint);
                var packet = new PacketContext(header, _packetAddress, cursor.Offset, cursor.Remaining, cursor.DwordCount);
                _packetSerial++;
                consumed = opcode switch
                {
                    PacketOpcode.SetShaderRegister => SetShaderRegisterPacket(in packet, payload),
                    PacketOpcode.SetUserConfigRegister or PacketOpcode.SetUserConfigRegisterIndex => SetUserConfigRegisterPacket(in packet, payload),
                    PacketOpcode.SetShaderRegisterIndirect => SetShaderRegisterTablePacket(in packet, payload),
                    PacketOpcode.SetContextRegisterIndirect => SetContextRegisterTablePacket(in packet, payload),
                    PacketOpcode.SetUserConfigRegisterIndirect => SetUserConfigRegisterTablePacket(in packet, payload),
                    PacketOpcode.IndexBase => IndexBasePacket(in packet, payload),
                    PacketOpcode.IndexBufferSize => IndexBufferSizePacket(in packet, payload),
                    PacketOpcode.IndexType => IndexTypePacket(in packet, payload),
                    PacketOpcode.NumInstances => SetInstanceCountPacket(in packet, payload),
                    PacketOpcode.SetBase => SetBasePacket(in packet, payload),
                    _ => NopPacket(in packet, payload),
                } + 1;
                if (consumed > cursor.Remaining)
                    throw _host.Fatal($"The handler consumed more than the buffer holds: consumed={consumed} remaining={cursor.Remaining} header=0x{header:X8} address=0x{_packetAddress:X16}.");
            }
            else _packetSerial++;

            cursor.Offset += consumed;
            execution.MadeProgress = true;
            // A handler can take more words than its header says, past the end of the window.
            if (_pendingCommands.IsRaised || consumed >= words.Length) break;
            words = words[(int)consumed..];
        }

        return cursor.Offset != start;
    }

    private uint DispatchPacket(PacketHandler handler, in PacketContext packet, uint header, ReadOnlySpan<uint> words, ReadOnlySpan<uint> payload)
    {
        if (header == PacketHeader.Make(5, PacketOpcode.DrawIndexIndirect) && words.Length >= 10)
        {
            var run = TryDrawIndexedRun(in packet, words);
            if (run != 0)
            {
                _packetSerial += (uint)run - 1;
                return (uint)run * 5;
            }
        }
        return handler(this, in packet, payload) + 1;
    }

    private uint DispatchProfiled(PacketHandler handler, in PacketContext packet, uint header, ReadOnlySpan<uint> words, ReadOnlySpan<uint> payload)
    {
        var started = Stopwatch.GetTimestamp();
        var waited = Diagnostics.PacketHandlerTally.WaitedTicks;
        uint consumed;
        using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.CommandPacketHandler))
            consumed = DispatchPacket(handler, in packet, header, words, payload);
        if (started != 0)
            Diagnostics.PacketHandlerTally.Note(packet.Opcode, header, Stopwatch.GetTimestamp() - started - (Diagnostics.PacketHandlerTally.WaitedTicks - waited));
        return consumed;
    }

    internal static bool WaitsForMemory(uint header) => PacketHeader.Opcode(header) switch
    {
        PacketOpcode.WaitRegisterMemory or PacketOpcode.WaitRegisterMemory64 or PacketOpcode.MemorySemaphore or PacketOpcode.Rewind => true,
        PacketOpcode.Nop => PacketHeader.CustomCode(header) is PacketCustomCode.WaitMemory32 or PacketCustomCode.WaitMemory64 or PacketCustomCode.WaitFlipDone,
        _ => false,
    };

    private bool EndsRunChain(uint header, ReadOnlySpan<uint> payload, bool argumentsHeld) =>
        !IsRunPacket(header, payload) || (argumentsHeld && PacketHeader.Opcode(header) == PacketOpcode.EventWrite &&
            (payload[0] & 0x3Fu) is 0x07 or 0x0F or 0x10);

    // The packets a deferred dispatch run may hold: shader register writes in the compute range only (a rollback restores
    // the compute registers), shader register tables (an entry outside the compute range closes the run first), the events
    // that only queue a GPU barrier in stream order or do nothing, inert NOPs and markers but flips, and direct dispatches.
    private bool IsRunPacket(uint header, ReadOnlySpan<uint> payload)
    {
        switch (PacketHeader.Opcode(header))
        {
            case PacketOpcode.AcquireMemory:
            case PacketOpcode.Nop when PacketHeader.CustomCode(header) == PacketCustomCode.AcquireMemory:
                return RunsNativeCommands && !_indirectArguments.HasReads;
            case PacketOpcode.EventWrite:
                return !payload.IsEmpty && IsRunEvent(payload[0]);
            case PacketOpcode.SetShaderRegister:
                return !payload.IsEmpty && (payload[0] == RegisterBankLayout.ShaderRegisterNop || payload[0] >= RunComputeRangeStart);
            case PacketOpcode.SetShaderRegisterIndirect:
            case PacketOpcode.DispatchDirect:
                return true;
            case PacketOpcode.DispatchIndirect:
            case PacketOpcode.SetBase:
                return DeferredIndirectDispatch;
            case PacketOpcode.Nop:
                var custom = PacketHeader.CustomCode(header);
                return custom == PacketCustomCode.ShaderRegisterTable || IsInertNop(custom, PacketHeader.Length(header), payload);
            default:
                return false;
        }
    }

    // The cache and flush events RaiseEvent turns into a global barrier, and the ones it ignores.
    private static bool IsRunEvent(uint control)
    {
        var type = control & 0x3Fu;
        var index = (control >> 8) & 0x7u;
        return type is 0x07 or 0x0F or 0x10 or 0x0D or 0x0E or 0x12 or 0x17 or 0x18 or 0x19 or 0x1A or 0x1B ||
            (type is 0x16 or 0x31 or 0x2A or 0x2C or 0x2E && index is 0 or 7);
    }

    // COMPUTE_DISPATCH_INITIATOR, the first register of the compute range (RegisterBanks.PrepareShaderWrite).
    private const uint RunComputeRangeStart = 0x200;

    internal static readonly bool DeferredIndirectDispatch = Environment.GetEnvironmentVariable("SHARPEMU_DEFERRED_INDIRECT_DISPATCH") != "0";

    // Closes the open run; true when a poisoned member rolled the packets back (the caller continues the loop).
    private bool CloseRun(PacketCursorStack execution)
    {
        if (_runs!.Barrier() is not { } rewind)
        {
            _runUndo.Clear();
            return false;
        }

        ApplyRewind(execution, rewind);
        return true;
    }

    // Inside a handler: closes the open run; true when the handler must stop, so the loop rolls the packets back.
    private bool CloseRunInHandler()
    {
        if (_runs!.Barrier() is not { } rewind)
        {
            _runUndo.Clear();
            return false;
        }

        _rewind = rewind;
        return true;
    }

    private void ApplyRewind(PacketCursorStack execution, DeferredRewind rewind)
    {
        var depth = execution.Depth - 1;
        ref var cursor = ref execution.At(depth);
        if (depth != rewind.Depth || cursor.Address != rewind.CursorAddress)
        {
            throw _host.Fatal($"A deferred dispatch run rolled back to another buffer: depth={depth}/{rewind.Depth} address=0x{cursor.Address:X16}/0x{rewind.CursorAddress:X16}.");
        }

        for (var index = _runUndo.Count - 1; index >= rewind.RawUndoMark; index--)
        {
            var (offset, value, written) = _runUndo[index];
            Registers.Shader.Restore(offset, value, written);
        }

        _runUndo.Clear();
        const uint computeCount = RegisterBankLayout.ShaderRegisterCount - RunComputeRangeStart;
        TypedRegisters.PrepareShaderWrite(RunComputeRangeStart, computeCount);
        rewind.Compute.CopyTo(TypedRegisters.Shader.Compute);
        TypedRegisters.MarkWritten(RegisterStamps.ShaderBitsFor(RunComputeRangeStart, computeCount));
        UserDataMarker = rewind.UserDataMarker;
        if (DeferredIndirectDispatch)
        {
            DrawIndirectArgumentsBase = rewind.DrawIndirectArgumentsBase;
            DispatchIndirectArgumentsBase = rewind.DispatchIndirectArgumentsBase;
        }

        cursor.Offset = rewind.Offset;
        cursor.DeferredAdvance = 0;
        _packetWindowGeneration++;
        execution.MadeProgress = true;
    }

    // The raw mirror's register before a write inside an open run.
    private void NoteRunUndo(uint offset)
    {
        var (value, written) = Registers.Shader.Peek(offset);
        _runUndo.Add((offset, value, written));
    }

    private sealed class PacketWindow
    {
        public const int CapacityDwords = 256;

        public readonly uint[] Words = new uint[CapacityDwords];
        public ulong Address;
        public uint DwordCount;
        public long Generation = -1;

        public int IndexOf(ulong packetAddress) => (int)((packetAddress - Address) / sizeof(uint));

        public bool Covers(ulong packetAddress, long generation) =>
            Generation == generation && packetAddress >= Address && packetAddress - Address < (ulong)DwordCount * sizeof(uint);
    }

    private const ulong PacketWindowPageBytes = 0x1000;

    private PacketWindow? ObtainPacketWindow(int depth, in PacketCursor cursor, ulong packetAddress)
    {
        if (cursor.FollowedChunkAdvance)
        {
            return null;
        }

        while (_packetWindowsByDepth.Count <= depth)
        {
            _packetWindowsByDepth.Add(new PacketWindow());
        }

        var window = _packetWindowsByDepth[depth];
        if (window.Covers(packetAddress, _packetWindowGeneration))
        {
            return window;
        }

        var toPageEnd = (uint)((PacketWindowPageBytes - (packetAddress & (PacketWindowPageBytes - 1))) / sizeof(uint));
        var dwords = Math.Min(Math.Min((uint)PacketWindow.CapacityDwords, cursor.Remaining), toPageEnd);
        if (dwords < 2)
        {
            return null;
        }

        window.Generation = -1;
        var words = window.Words.AsSpan(0, (int)dwords);
        RenderPhaseProfile.RecordCommandRead(RenderPhaseProfile.CommandReadKind.Header, words.Length * sizeof(uint));
        if (!TryReadCommand(packetAddress, MemoryMarshal.AsBytes(words), BufferEnd(cursor.Address, cursor.DwordCount)))
        {
            return null;
        }

        window.Address = packetAddress;
        window.DwordCount = dwords;
        window.Generation = _packetWindowGeneration;
        return window;
    }

    private static bool KeepsPacketWindows(uint header, ReadOnlySpan<uint> payload)
    {
        var opcode = PacketHeader.Opcode(header);
        if (opcode == PacketOpcode.Nop)
        {
            return PacketHeader.CustomCode(header) switch
            {
                PacketCustomCode.Zero => payload.IsEmpty || (payload[0] & 0xFFFF_0000u) != MarkerMagic || !MarkerHasSideEffect(payload[0] & 0xFFFu),
                PacketCustomCode.PushMarker or PacketCustomCode.PopMarker or PacketCustomCode.IndexCount or PacketCustomCode.DrawIndexAuto or
                    PacketCustomCode.ShaderRegisterTable or PacketCustomCode.ContextRegisterTable or PacketCustomCode.UserConfigRegisterTable => true,
                _ => false,
            };
        }

        return opcode is PacketOpcode.SetContextRegister or PacketOpcode.SetShaderRegister or PacketOpcode.SetUserConfigRegister or
            PacketOpcode.SetUserConfigRegisterIndex or PacketOpcode.SetContextRegisterIndirect or PacketOpcode.SetShaderRegisterIndirect or
            PacketOpcode.SetUserConfigRegisterIndirect or PacketOpcode.IndexBase or PacketOpcode.IndexBufferSize or PacketOpcode.IndexType or
            PacketOpcode.NumInstances or PacketOpcode.SetBase or PacketOpcode.DrawIndex2 or PacketOpcode.DrawIndexOffset2 or
            PacketOpcode.DrawIndexAuto or PacketOpcode.DrawIndexMultiAuto or PacketOpcode.DrawIndirect or PacketOpcode.DrawIndexIndirect or
            PacketOpcode.DrawIndirectMulti or PacketOpcode.DrawIndexIndirectMulti or PacketOpcode.DispatchDirect or
            PacketOpcode.DispatchIndirect or PacketOpcode.DispatchDrawPreamble;
    }

    // The payload lives in a per-depth scratch buffer for the handler call only. bufferEnd ends the packet's buffer, or is
    // zero for a ring chunk the guest still appends to.
    private ReadOnlySpan<uint> ReadPayload(int depth, ulong packetAddress, uint payloadDwords, ulong bufferEnd)
    {
        while (_payloadScratchByDepth.Count <= depth)
        {
            _payloadScratchByDepth.Add(new uint[PacketHeader.MaxLength]);
        }

        var scratch = _payloadScratchByDepth[depth].AsSpan(0, (int)payloadDwords);
        if (payloadDwords != 0)
        {
            RenderPhaseProfile.RecordCommandRead(RenderPhaseProfile.CommandReadKind.Payload, scratch.Length * sizeof(uint));
        }
        if (payloadDwords != 0 && !TryReadCommand(packetAddress + sizeof(uint), MemoryMarshal.AsBytes(scratch), bufferEnd))
        {
            throw _host.Fatal($"The command stream cannot read a packet: address=0x{packetAddress:X16} dwords={payloadDwords + 1}.");
        }

        return scratch;
    }

    private void DumpUnknownPacket(in PacketCursor cursor, uint offset)
    {
        var begin = offset > 8 ? offset - 8 : 0;
        var end = Math.Min(cursor.DwordCount, offset + 16);
        Console.Error.WriteLine($"[GPU][FATAL] The packet stream near the unknown packet: buffer=0x{cursor.Address:X16} dwords={cursor.DwordCount} offset=0x{offset:X5}");
        Span<byte> word = stackalloc byte[sizeof(uint)];
        for (var index = begin; index < end; index++)
        {
            var text = TryReadCommand(cursor.Address + ((ulong)index * sizeof(uint)), word)
                ? BinaryPrimitives.ReadUInt32LittleEndian(word).ToString("X8")
                : "????????";
            Console.Error.WriteLine($"\t{index:X5}{(index == offset ? ":" : " ")} {text}");
        }
    }

    private ReadOnlySpan<uint> SubmittedWordsAt(ulong address, uint dwords)
    {
        if (_submittedCommands.IsEmpty || address < _submittedCommandAddress)
        {
            return default;
        }

        var offset = address - _submittedCommandAddress;
        var length = (ulong)_submittedCommands.Length;
        if (offset >= length || (length - offset) / sizeof(uint) < dwords)
        {
            return default;
        }

        return MemoryMarshal.Cast<byte, uint>(_submittedCommands.Span.Slice((int)offset, (int)dwords * sizeof(uint)));
    }

    // bufferEnd, when nonzero, ends the command buffer the read starts into: the host may bring the rest of it in with this
    // read (ICommandStreamHost.TryReadCommandSpan).
    private bool TryReadCommand(ulong address, Span<byte> destination, ulong bufferEnd = 0, bool lookAhead = false)
    {
        if (!_submittedCommands.IsEmpty && address >= _submittedCommandAddress)
        {
            var offset = address - _submittedCommandAddress;
            if (offset <= (ulong)_submittedCommands.Length && (ulong)destination.Length <= (ulong)_submittedCommands.Length - offset)
            {
                _submittedCommands.Span.Slice((int)offset, destination.Length).CopyTo(destination);
                return true;
            }
        }

        // Only the packet being executed should wait for a queued writer.
        if (lookAhead && _host.HasGpuWrittenCommandData(address, (ulong)destination.Length)) return false;
        var span = CommandSpan(address, bufferEnd);
        return span > (ulong)destination.Length
            ? _host.TryReadCommandSpan(address, destination, span, operand: false)
            : _host.TryReadGuest(address, destination);
    }

    internal uint ReadDword(ulong address, RenderPhaseProfile.CommandReadKind readKind = RenderPhaseProfile.CommandReadKind.Operand32)
    {
        RenderPhaseProfile.RecordCommandRead(readKind, sizeof(uint));
        Span<byte> bytes = stackalloc byte[sizeof(uint)];
        // The packets themselves are command data; anything else is an operand earlier work may write.
        var read = readKind is RenderPhaseProfile.CommandReadKind.Header or RenderPhaseProfile.CommandReadKind.Payload or
            RenderPhaseProfile.CommandReadKind.RegisterTable
            ? TryReadCommand(address, bytes)
            : _host.TryReadGuestOperand(address, bytes);
        if (!read)
        {
            throw _host.Fatal($"The command stream cannot read guest memory: address=0x{address:X16} size=4.");
        }

        return BinaryPrimitives.ReadUInt32LittleEndian(bytes);
    }

    internal ulong ReadQword(ulong address)
    {
        RenderPhaseProfile.RecordCommandRead(RenderPhaseProfile.CommandReadKind.Operand64, sizeof(ulong));
        Span<byte> bytes = stackalloc byte[sizeof(ulong)];
        if (!_host.TryReadGuestOperand(address, bytes))
        {
            throw _host.Fatal($"The command stream cannot read guest memory: address=0x{address:X16} size=8.");
        }

        return BinaryPrimitives.ReadUInt64LittleEndian(bytes);
    }

    private ulong ReadWaitOperand(ulong address, bool is64Bit, bool allowStale, out bool stale)
    {
        RenderPhaseProfile.RecordCommandRead(is64Bit ? RenderPhaseProfile.CommandReadKind.Operand64 : RenderPhaseProfile.CommandReadKind.Operand32,
            is64Bit ? sizeof(ulong) : sizeof(uint));
        Span<byte> bytes = stackalloc byte[sizeof(ulong)];
        var size = is64Bit ? sizeof(ulong) : sizeof(uint);
        if (!_host.TryReadGuestWaitOperand(address, bytes[..size], allowStale, out stale))
        {
            throw _host.Fatal($"The command stream cannot read guest memory: address=0x{address:X16} size={size}.");
        }

        return is64Bit ? BinaryPrimitives.ReadUInt64LittleEndian(bytes) : BinaryPrimitives.ReadUInt32LittleEndian(bytes);
    }

    internal void ReadBytes(ulong address, Span<byte> destination)
    {
        RenderPhaseProfile.RecordCommandRead(RenderPhaseProfile.CommandReadKind.Other, destination.Length);
        if (!_host.TryReadGuestOperand(address, destination))
        {
            throw _host.Fatal($"The command stream cannot read guest memory: address=0x{address:X16} size={destination.Length}.");
        }
    }

    private static long _skippedPacketTraceCount;

    // Skipped packets are silent otherwise; a skipped producer leaves its consumer with stale memory.
    internal void TraceSkippedPackets(string kind, ulong packetAddress, uint dwords, uint detail)
    {
        if (IndexedDrawTrace.Enabled)
            SkippedIndexedDrawScanner.Scan(_host.Memory.TryRead, packetAddress, dwords, IndexTypeAndSize, IndexBaseAddress,
                (count, type, address, packet) => IndexedDrawTrace.Write(
                    IndexedDrawTrace.Capture(count, type, address, _host.Memory.TryRead),
                    $"{kind}-candidate", SubmitId, packet), IndexedDrawTrace.ScanIssue);
        if (!ImageClearTrace.Enabled) return;
        _host.TraceGuestWrite($"command-skip-{kind}", packetAddress, (ulong)dwords * sizeof(uint));
        if (Interlocked.Increment(ref _skippedPacketTraceCount) > 256) return;
        var target = string.Empty;
        Span<byte> body = stackalloc byte[3 * sizeof(uint)];
        if (detail == PacketOpcode.IndirectBuffer && dwords == 4 && _host.TryReadGuest(packetAddress + sizeof(uint), body))
        {
            var words = MemoryMarshal.Cast<byte, uint>(body);
            var targetAddress = words[0] | ((ulong)(words[1] & 0xFFFFu) << 32);
            var targetDwords = words[2] & 0xFFFFFu;
            target = $" target=0x{targetAddress:X16} targetDwords={targetDwords} chain={(words[2] >> 20) & 1u}";
            TraceSkippedTargetPackets(targetAddress, targetDwords);
        }
        Console.Error.WriteLine($"[GPU][TRACE] CommandSkip kind={kind} packet=0x{packetAddress:X16} dwords={dwords} detail=0x{detail:X8}{target}");
    }

    private static readonly HashSet<ulong> _decodedSkipTargets = new();

    // Lists each packet of a skipped buffer once, so the skipped work can be identified.
    private void TraceSkippedTargetPackets(ulong address, uint dwords)
    {
        lock (_decodedSkipTargets)
        {
            if (_decodedSkipTargets.Count >= 16 || !_decodedSkipTargets.Add(address)) return;
        }
        var buffer = new byte[Math.Min(dwords, 4096u) * sizeof(uint)];
        if (buffer.Length == 0 || !_host.TryReadGuest(address, buffer)) return;
        var words = MemoryMarshal.Cast<byte, uint>(buffer);
        var packets = new List<string>();
        for (var offset = 0; offset < words.Length;)
        {
            var header = words[offset];
            if ((header >> 30) != 3)
            {
                packets.Add($"raw:0x{header:X8}");
                offset++;
                continue;
            }
            var length = (int)PacketHeader.Length(header);
            var marker = string.Empty;
            if (PacketHeader.Opcode(header) == PacketOpcode.Nop && PacketHeader.CustomCode(header) == PacketCustomCode.PushMarker &&
                offset + length <= words.Length)
            {
                var text = MemoryMarshal.AsBytes(words.Slice(offset + 1, length - 1));
                var end = text.IndexOf((byte)0);
                marker = $"\"{System.Text.Encoding.ASCII.GetString(end < 0 ? text : text[..end])}\"";
            }
            packets.Add($"0x{PacketHeader.Opcode(header):X2}/{length}{(PacketHeader.IsPredicated(header) ? "p" : "")}" +
                (PacketHeader.Opcode(header) == PacketOpcode.Nop ? $"[r=0x{PacketHeader.CustomCode(header):X2}]" : "") + marker);
            offset += Math.Max(length, 1);
        }
        Console.Error.WriteLine($"[GPU][TRACE] CommandSkipTarget target=0x{address:X16} dwords={dwords} packets={string.Join(',', packets)}");
    }

    internal void WriteDword(ulong address, uint value, [CallerMemberName] string caller = "")
    {
        Span<byte> bytes = stackalloc byte[sizeof(uint)];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);
        WriteBytes(address, bytes, caller);
    }

    internal void WriteQword(ulong address, ulong value, [CallerMemberName] string caller = "")
    {
        Span<byte> bytes = stackalloc byte[sizeof(ulong)];
        BinaryPrimitives.WriteUInt64LittleEndian(bytes, value);
        WriteBytes(address, bytes, caller);
    }

    // The caller name labels the packet handler in the image-clear trace.
    internal void WriteBytes(ulong address, ReadOnlySpan<byte> source, [CallerMemberName] string caller = "")
    {
        _host.IndirectArgumentWrites?.Invalidate(address, (ulong)source.Length);
        var isLabel = source.Length is sizeof(uint) or sizeof(ulong);
        var label = !isLabel ? 0 : source.Length == sizeof(uint)
            ? BinaryPrimitives.ReadUInt32LittleEndian(source)
            : BinaryPrimitives.ReadUInt64LittleEndian(source);
        if (isLabel) Queues?.NoteStreamStore(address, label, source.Length == sizeof(ulong));
        else Queues?.ForgetStreamStores(address, (ulong)source.Length);
        if (_host.TryDeferOrderedWrite(QueueId, address, source))
        {
            _lastWriteLength = 0;
            return;
        }
        if (!_host.Memory.TryWrite(address, source))
        {
            throw _host.Fatal($"The command stream cannot write guest memory: address=0x{address:X16} size={source.Length}.");
        }
        _lastWriteLength = 0;
        if (isLabel)
        {
            _lastWriteAddress = address;
            _lastWriteValue = label;
            _lastWriteLength = source.Length;
            _lastWritePacket = _packetSerial;
            _lastWriteIsImmediate = null;
        }
        if (ImageClearTrace.Enabled) _host.TraceGuestWrite($"command-write-{caller}", address, (ulong)source.Length);
    }

    private static ulong Address(uint low, uint high) => low | ((ulong)high << 32);
}
