// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections.Generic;

namespace SharpEmu.ShaderCompiler.Resources;

// Reads one dword of guest memory; false when the address cannot be read.
public delegate bool GuestWordReader(ulong address, out uint word);

// Told the addresses a set of word reads is about to read, so a host whose reader waits for GPU-written memory can bring
// several of them in at once. It changes no word the reads return.
public delegate void GuestWordReadsPreparer(ReadOnlySpan<ulong> addresses);

// What one draw supplies to materialise a plan: its user data, the shader base and
// the two memory readers. The clean reader refuses memory the GPU may still own.
public sealed class ResourceRuntimeInputs
{
    // An unmodified set of program inputs can also identify the plan to revalidate.
    internal ShaderResourcePlan? OriginPlan { get; init; }
    public IReadOnlyList<uint> UserData { get; init; } = [];
    public ulong ShaderBase { get; init; }
    public GuestWordReader? ReadMemory { get; init; }
    public GuestWordReader? ReadCleanMemory { get; init; }
    public ComputeSelectorState? ComputeState { get; init; }
    // Metadata-only mapping query. It must not read the buffer or wait for GPU writes.
    public Func<ulong, ulong, bool>? IsRangeMapped { get; init; }
    public Action<uint, uint, ulong, ulong, ReadOnlyMemory<uint>>? TraceImageCandidate { get; init; }

    // Told true before the flattened table's words are evaluated and false after, so a reader
    // wrapper can tell the words only the table reads from those the descriptors depend on.
    public Action<bool>? TablePhase { get; init; }

    public ResidentGuestBytesReader? ReadResidentMemory { get; init; }

    public bool ReadsClean { get; init; }

    public ResourceProofReader? ProveReads { get; init; }

    // Told the words a level of a materialization program reads through ReadMemory before it reads them; it belongs to
    // that reader, so inputs with another reader drop it.
    public GuestWordReadsPreparer? PrepareWordReads { get; init; }

    internal ResourceRuntimeInputs WithComputeState(ComputeSelectorState state) => new()
    {
        UserData = UserData, ShaderBase = ShaderBase, ReadMemory = ReadMemory, ReadCleanMemory = ReadCleanMemory,
        ComputeState = state, IsRangeMapped = IsRangeMapped, TraceImageCandidate = TraceImageCandidate,
        TablePhase = TablePhase, ReadResidentMemory = ReadResidentMemory, ReadsClean = ReadsClean, ProveReads = ProveReads, PrepareWordReads = PrepareWordReads,
    };

    public ResourceRuntimeInputs WithReader(GuestWordReader? reader) => new()
    {
        UserData = UserData,
        ShaderBase = ShaderBase,
        ReadMemory = reader,
        ReadCleanMemory = ReadCleanMemory,
        ComputeState = ComputeState,
        IsRangeMapped = IsRangeMapped,
        TraceImageCandidate = TraceImageCandidate,
        TablePhase = TablePhase,
        ReadResidentMemory = ReadResidentMemory,
        ReadsClean = ReadsClean || ReferenceEquals(reader, ReadCleanMemory),
        ProveReads = ProveReads,
        PrepareWordReads = ReferenceEquals(reader, ReadMemory) ? PrepareWordReads : null,
    };

    public ResourceRuntimeInputs WithCleanReader(GuestWordReader reader) => new()
    {
        UserData = UserData,
        ShaderBase = ShaderBase,
        ReadMemory = ReadMemory,
        ReadCleanMemory = reader,
        ComputeState = ComputeState,
        IsRangeMapped = IsRangeMapped,
        TraceImageCandidate = TraceImageCandidate,
        TablePhase = TablePhase,
        ReadResidentMemory = ReadResidentMemory,
        ReadsClean = ReadsClean,
        ProveReads = ProveReads,
        PrepareWordReads = PrepareWordReads,
    };

    // The inputs of a linked plan whose call entries read their arguments from user data
    // (ScalarValueGraph.CallArgumentRegisterBase): this draw's user data, then two registers per argument.
    public ResourceRuntimeInputs WithCallArguments(uint userDataBase, IReadOnlyList<ulong> arguments)
    {
        if (userDataBase > ScalarValueGraph.CallArgumentRegisterBase ||
            UserData.Count > ScalarValueGraph.CallArgumentRegisterBase - userDataBase)
        {
            throw new ArgumentOutOfRangeException(nameof(userDataBase), "The user data reaches the call argument registers.");
        }

        var first = (int)(ScalarValueGraph.CallArgumentRegisterBase - userDataBase);
        var userData = new uint[first + arguments.Count * 2];
        for (var index = 0; index < UserData.Count; index++)
        {
            userData[index] = UserData[index];
        }

        var offset = first;
        foreach (var argument in arguments)
        {
            userData[offset++] = (uint)argument;
            userData[offset++] = (uint)(argument >> 32);
        }

        return new()
        {
            UserData = userData,
            ShaderBase = ShaderBase,
            ReadMemory = ReadMemory,
            ReadCleanMemory = ReadCleanMemory,
            ComputeState = ComputeState,
            IsRangeMapped = IsRangeMapped,
            TraceImageCandidate = TraceImageCandidate,
            TablePhase = TablePhase,
            ReadResidentMemory = ReadResidentMemory,
            ReadsClean = ReadsClean,
            ProveReads = ProveReads,
            PrepareWordReads = PrepareWordReads,
        };
    }
}

public readonly record struct ComputeSelectorState(uint WaveSize, uint ThreadsX, uint ThreadsY, uint ThreadsZ,
    bool HasPartialWorkgroups, uint LocalDataShareDwords, int LocalInvocationIdComponents)
{
    public DispatchBufferFootprint.Dispatch? Dispatch { get; init; }
    public bool DeviceCountProof { get; init; }
    internal long DeviceCountProofRevision { get; init; }
}
