// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.Libs.Gpu.GpuCommands;

public enum CommandSubmissionKind
{
    Graphics,
    Compute,
    // A video-out export flip queued behind the graphics submissions before it.
    FlipPreparation,
    // A suspend point queued behind the graphics submissions of the frame it ends.
    FrameBoundary,
}

public enum SubmissionProgress
{
    Complete,
    Blocked,
}

// One command buffer view; the words are read from guest memory when each packet executes.
public struct PacketCursor
{
    public ulong Address;
    public uint DwordCount;
    public uint Offset;
    public uint DeferredAdvance;

    // Base of the ring chunk this buffer belongs to; the chunk-advance sentinel needs it.
    public ulong RingChunkBase;
    public bool FollowedChunkAdvance;

    public PacketCursor(ulong address, uint dwordCount, ulong ringChunkBase = 0, bool followedChunkAdvance = false)
    {
        Address = address;
        DwordCount = dwordCount;
        Offset = 0;
        DeferredAdvance = 0;
        RingChunkBase = ringChunkBase;
        FollowedChunkAdvance = followedChunkAdvance;
    }

    public readonly uint Remaining => DwordCount - Offset;
}

// The cursor stack of one command stream, kept across suspensions.
public sealed class PacketCursorStack
{
    public const int MaxDepth = 64;

    private PacketCursor _root;
    private List<PacketCursor>? _nested;
    internal SubmittedTableBlock? TableBlock;

    public bool Suspended { get; internal set; }

    public bool MadeProgress { get; internal set; }

    public int Depth { get; private set; }

    public bool IsEmpty => Depth == 0;

    // The packet the top cursor points at, or zero when no cursor is loaded.
    public ulong CurrentPacketAddress => IsEmpty ? 0 : Top.Address + ((ulong)Top.Offset * sizeof(uint));

    internal ref PacketCursor Top => ref At(Depth - 1);

    internal ref PacketCursor At(int index)
    {
        if (index == 0 && Depth != 0) return ref _root;
        return ref System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_nested)[index - 1];
    }

    internal void Push(PacketCursor cursor)
    {
        if (IsEmpty) _root = cursor;
        else (_nested ??= new()).Add(cursor);
        Depth++;
    }

    internal void Pop()
    {
        if (Depth != 1)
        {
            ArgumentOutOfRangeException.ThrowIfZero(Depth);
            _nested!.RemoveAt(Depth - 2);
        }
        Depth--;
    }

    internal void Clear()
    {
        _nested?.Clear();
        Depth = 0;
        Suspended = false;
        MadeProgress = false;
    }
}

public sealed record CommandStreamCompletion(Action Consumed, PacketHandler?[]? PacketHandlers = null);

internal sealed record SubmittedCommandBuffer(byte[] Commands, object? GeometrySnapshots,
    IReadOnlyDictionary<ulong, byte[]>? RegisterTables = null)
{
    public int Length { get; init; } = Commands.Length;

    public bool Pooled { get; init; }
    internal SubmittedTableBlock? TableBlock { get; init; }
}

public sealed class CommandSubmission
{
    public CommandSubmission(CommandSubmissionKind kind, int queueId, ulong address, uint dwordCount, ulong submissionId, object? geometrySnapshots)
    {
        Kind = kind;
        QueueId = queueId;
        Address = address;
        DwordCount = dwordCount;
        SubmissionId = submissionId;
        if (geometrySnapshots is SubmittedCommandBuffer submitted)
        {
            CommandBytes = submitted.Commands.AsMemory(0, submitted.Length);
            _pooledCommands = submitted.Pooled ? submitted.Commands : null;
            RegisterTables = submitted.RegisterTables;
            Commands.TableBlock = submitted.TableBlock;
            geometrySnapshots = submitted.GeometrySnapshots;
        }
        GeometrySnapshots = geometrySnapshots is CommandStreamCompletion ? null : geometrySnapshots;
        Completion = geometrySnapshots as CommandStreamCompletion;
    }

    public CommandSubmissionKind Kind { get; }

    internal bool DeferredFrameBoundary { get; set; }

    public int QueueId { get; }

    public ulong Address { get; }

    public uint DwordCount { get; }

    internal ReadOnlyMemory<byte> CommandBytes { get; private set; }

    internal IReadOnlyDictionary<ulong, byte[]>? RegisterTables { get; private set; }

    private byte[]? _pooledCommands;

    internal void ReleaseCommandBytes()
    {
        CommandBytes = default;
        RegisterTables = null;
        Interlocked.Exchange(ref Commands.TableBlock, null)?.Dispose();
        if (Interlocked.Exchange(ref _pooledCommands, null) is { } pooled)
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(pooled);
        }
    }

    // The submitter's own sequence number, kept for diagnostics and the translation state.
    public ulong SubmissionId { get; }

    internal ulong AdmissionOrdinal { get; set; }

    // CommandStreamQueue.RunAhead.cs: the first label a compute list waits for, once read, the newest graphics submission it follows by a
    // wait, and the one whose releases it may pass (0 when there is none).
    internal LabelWait? FirstWait { get; set; }

    internal bool FirstWaitRead { get; set; }

    internal ulong FollowedOrdinal { get; set; }

    internal ulong PassedOrdinal { get; set; }

    // When the guest made it (GuestClock).
    internal long MadeAt { get; set; }

    // Snapshots captured at submit time; the processor never reads them.
    public object? GeometrySnapshots { get; }

    internal CommandStreamCompletion? Completion { get; }

    public int FlipHandle { get; init; }

    public int FlipIndex { get; init; }

    public ulong FlipRequestId { get; init; }

    public PacketCursorStack Commands { get; } = new();

    // Its place in the order every queue was fed; the frame run-ahead waits by it.

    public bool ResetInterpreter { get; internal set; }

    public bool Started { get; internal set; }

    public bool CommandsComplete { get; internal set; }

    public bool Blocked { get; internal set; }

    // SHARPEMU_END_OF_PIPE_SOFT_WAITS: the slice stopped at a wait whose release has not completed on the GPU; the head
    // stays runnable behind every other head until the release completes or the cap passes.
    internal EndOfPipeLanding? Deferral { get; set; }

    internal long DeferredSinceTicks { get; set; }

    // Host timestamp of the slice that left this submission blocked; diagnostics only.
    public long BlockedSinceTicks { get; internal set; }

    // Address of the packet the blocked slice stopped on; diagnostics only.
    public ulong BlockedPacketAddress { get; internal set; }
}

// One order of the steps by which the guest hands over its stores (a submission, a wait it meets, a rewind it makes valid) and of
// the looks the emulator takes at guest memory: a look at a time not before a step finds every store in front of that step.
internal static class GuestClock
{
    private static long _now;

    public static long Now => Volatile.Read(ref _now);

    public static long Step() => Interlocked.Increment(ref _now);
}
