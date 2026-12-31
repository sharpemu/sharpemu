// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.CompilerServices;
using SharpEmu.Libs.Gpu.GpuCommands.Registers;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Gpu.Scheduling;
using Silk.NET.Vulkan;

namespace SharpEmu.Libs.Gpu.Rendering;

internal readonly record struct DrawCall(string Name, RecordedOperation Operation, uint Count, uint InstanceCount, uint FirstInstance);

internal readonly record struct DrawEmission(bool Indexed, int VertexOffset, uint FirstVertex, uint FirstInstance, ulong IndirectArgumentsAddress = 0);

internal readonly record struct IndexSource(bool Enabled, ulong Address, byte[]? HostData, ulong Size, IndexType Type);

internal readonly record struct DebugInformation(RecordedOperation Operation, ulong SubmitId, uint Argument0, uint Argument1, uint Argument2, uint Argument3, ulong Argument4);

[InlineArray(RenderingState.ColorAttachmentCapacity)]
internal struct ColorTargetStates
{
    private ColorTargetState _element0;
}

internal struct DrawState
{
    public TargetLayoutStamp Targets;
    public ColorTargetStates Colors;
    public uint ColorCount;
    public readonly (uint Min, uint Max) ColorSampleRange()
    {
        if (ColorCount == 0) return (0, 0);
        var min = Colors[0].Resolution.Samples;
        var max = min;
        for (var i = 1; i < ColorCount; i++)
        {
            var samples = Colors[i].Resolution.Samples;
            min = Math.Min(min, samples);
            max = Math.Max(max, samples);
        }
        return (min, max);
    }

    public DepthAttachmentState Depth;
    public bool DepthResolved;
    public bool WritesStencil;
    public bool PixelActive;
    public RenderingState Rendering;
    public GraphicsPrograms Programs;
    public int StartInstanceUserData;
    public int BaseVertexUserData;

    public static DrawState Create() => new() { PixelActive = true, Programs = null!, StartInstanceUserData = -1, BaseVertexUserData = -1 };

    public void Begin(int startInstanceUserData, int baseVertexUserData = -1)
    {
        Targets = default;
        ColorCount = 0;
        Depth = default;
        DepthResolved = false;
        PixelActive = true;
        Rendering.ColorAttachmentCount = 0;
        Programs = null!;
        SetDrawOffsets(startInstanceUserData, baseVertexUserData);
    }

    // A rented draw already has its initial state. Only these two offsets come from the new packet.
    public void SetDrawOffsets(int startInstanceUserData, int baseVertexUserData)
    {
        StartInstanceUserData = startInstanceUserData;
        BaseVertexUserData = baseVertexUserData;
    }

    public static void CopyBound(ref DrawState destination, in DrawState source)
    {
        destination.Targets = source.Targets;
        var count = (int)source.ColorCount;
        ((ReadOnlySpan<ColorTargetState>)source.Colors)[..count].CopyTo((Span<ColorTargetState>)destination.Colors);
        destination.ColorCount = source.ColorCount;
        destination.Depth = source.Depth;
        destination.DepthResolved = source.DepthResolved;
        CopyPrograms(ref destination, in source);
    }

    // Rendering belongs to the recorder and is filled in when it acquires the attachments.
    public static void CopyPrograms(ref DrawState destination, in DrawState source)
    {
        destination.WritesStencil = source.WritesStencil;
        destination.PixelActive = source.PixelActive;
        destination.Programs = source.Programs;
        destination.StartInstanceUserData = source.StartInstanceUserData;
        destination.BaseVertexUserData = source.BaseVertexUserData;
    }

    public static ReadOnlySpan<ColorTargetState> BoundColors(ref DrawState state) =>
        ((ReadOnlySpan<ColorTargetState>)state.Colors)[..(int)state.ColorCount];
}

internal enum ResolvedDrawKind
{
    Skipped,
    Draw,
    ClearColorTargets,
    MultisampleResolve,
    DepthStencilCopy,
    ColorFastClearElimination,
    Tessellation,
}

internal interface IResolvedCommandSink
{
    long NextSequence();

    void Record(ResolvedDraw record);

    void Record(ResolvedDispatch record);
}

internal sealed class ResolvedDraw
{
    public long Sequence;
    public ResolvedDrawKind Kind;
    public bool Announce;
    public DebugInformation Debug;
    public bool ResetBindings;
    public bool TargetsResolved;
    public ulong SubmitId;
    public DrawCall Draw;
    public DrawState State = DrawState.Create();
    public PrimitiveTopology Topology;
    public bool PrimitiveRestart;
    public GuestPrimitiveType PrimitiveType;
    public uint ObjectId;
    public uint QuadCoverage;
    public DrawEmission Emission;
    public uint[]? IndirectOffsets;
    public uint IndirectBytes;
    public IndexSource Index;
    public ulong TessellationIndexAddress;
    public uint TessellationIndexSize;
    public int TessellationVertexOffset;
    // Set by RenderRecorder.RecordHullBatch: the batch that already holds the draw's hull dispatch, and its slots of the rings.
    public long HullBatch;
    public RenderRecorder.HullSlots HullSlots;
    public bool EndsHullBatch;
    public ContextRegisters Context = null!;
    public ulong ContextStamp;
    public ulong DynamicStamp;
    public uint TargetVersion;
    public DynamicDrawState Dynamic;
    public bool WritesMemory;
    public bool WritesGuestMemory;
    public PipelineStageFlags WriteStages;
    public bool SetBindDebug;
    public bool SetAutoDebug;
    public GpuCommands.IndexedDrawTrace.Sample? IndexedTrace;
    public ulong PacketAddress;
    public SolidColorClear Clear;
    public ColorTargetState ResolveSource;
    public ColorTargetState ResolveDestination;
    public ImageRequest CopyRead;
    public ImageRequest CopyWrite;
    public Format CopyReadFormat;
    public Format CopyWriteFormat;
    public Extent3D CopyExtent;
    public ImageAspectFlags CopyAspects;

    // An indexed indirect draw resolved on the plain path (no host index data, no strip, mesh or tessellation): the next draw
    // under the same registers can take this record with only its own arguments (RenderExecutor.TryRepeatIndexed).
    public bool RepeatableArguments;

    // The arguments were read on the CPU (DrawIndexedWithCpuArguments); a repeat reads its own the same way.
    public bool RepeatsCpuArguments;

    public void CopyFrom(ResolvedDraw source)
    {
        Sequence = source.Sequence;
        Kind = source.Kind;
        Announce = source.Announce;
        Debug = source.Debug;
        ResetBindings = source.ResetBindings;
        TargetsResolved = source.TargetsResolved;
        SubmitId = source.SubmitId;
        Draw = source.Draw;
        DrawState.CopyBound(ref State, in source.State);
        Topology = source.Topology;
        PrimitiveRestart = source.PrimitiveRestart;
        PrimitiveType = source.PrimitiveType;
        QuadCoverage = source.QuadCoverage;
        Emission = source.Emission;
        Index = source.Index;
        TessellationIndexAddress = source.TessellationIndexAddress;
        TessellationIndexSize = source.TessellationIndexSize;
        TessellationVertexOffset = source.TessellationVertexOffset;
        Context = source.Context;
        ContextStamp = source.ContextStamp;
        DynamicStamp = source.DynamicStamp;
        TargetVersion = source.TargetVersion;
        Dynamic = source.Dynamic;
        WritesMemory = source.WritesMemory;
        WritesGuestMemory = source.WritesGuestMemory;
        WriteStages = source.WriteStages;
        SetBindDebug = source.SetBindDebug;
        SetAutoDebug = source.SetAutoDebug;
        IndexedTrace = source.IndexedTrace;
        PacketAddress = source.PacketAddress;
        Clear = source.Clear;
        if (source.Kind is ResolvedDrawKind.MultisampleResolve or ResolvedDrawKind.DepthStencilCopy)
        {
            ResolveSource = source.ResolveSource;
            ResolveDestination = source.ResolveDestination;
            CopyRead = source.CopyRead;
            CopyWrite = source.CopyWrite;
        }
        CopyReadFormat = source.CopyReadFormat;
        CopyWriteFormat = source.CopyWriteFormat;
        CopyExtent = source.CopyExtent;
        CopyAspects = source.CopyAspects;
        RepeatableArguments = source.RepeatableArguments;
        RepeatsCpuArguments = source.RepeatsCpuArguments;
    }

    public void Reset()
    {
        var previous = Kind;
        RepeatableArguments = false;
        RepeatsCpuArguments = false;
        Sequence = 0;
        Kind = ResolvedDrawKind.Skipped;
        Announce = false;
        Debug = default;
        ResetBindings = false;
        TargetsResolved = false;
        SubmitId = 0;
        Draw = default;
        State.Begin(-1);
        Topology = default;
        PrimitiveRestart = false;
        PrimitiveType = default;
        ObjectId = 0;
        QuadCoverage = 0;
        Emission = default;
        IndirectOffsets = null;
        IndirectBytes = 0;
        Index = default;
        TessellationIndexAddress = 0;
        TessellationIndexSize = 0;
        TessellationVertexOffset = 0;
        HullBatch = 0;
        HullSlots = default;
        EndsHullBatch = false;
        Context = null!;
        ContextStamp = 0;
        DynamicStamp = 0;
        TargetVersion = 0;
        Dynamic = default;
        WritesMemory = false;
        WritesGuestMemory = false;
        WriteStages = default;
        SetBindDebug = false;
        SetAutoDebug = false;
        IndexedTrace = null;
        PacketAddress = 0;
        if (previous == ResolvedDrawKind.ClearColorTargets)
        {
            Clear = default;
        }

        if (previous == ResolvedDrawKind.MultisampleResolve)
        {
            ResolveSource = default;
            ResolveDestination = default;
        }

        if (previous == ResolvedDrawKind.DepthStencilCopy)
        {
            CopyRead = default;
            CopyWrite = default;
            CopyReadFormat = default;
            CopyWriteFormat = default;
            CopyExtent = default;
            CopyAspects = default;
        }
    }
}

internal readonly record struct MetadataBufferProbe(ulong Address, ulong Size, bool Written, bool Read);

internal readonly record struct ConstantFillCandidate(ulong Address, ulong Size, uint Value);
internal readonly record struct HtileDepthClear(ulong Address, ulong Size, float Depth, bool Stencil);

internal readonly record struct BoundedCopyCandidate(ulong Destination, ulong Source, ulong Modulus, ulong Words)
{
    // A copy of at least 1 MiB of distinct words between disjoint ranges runs as the guest's own dispatch: on the device
    // it is cheaper than staging the source and writing the destination through the host.
    internal bool LargeLinearCopy =>
        Words is >= 262144 and <= Buffers.GuestBufferCache.MaxHostCopyWords &&
        Modulus >= Words && Modulus <= Buffers.GuestBufferCache.MaxHostCopyWords &&
        Source != 0 && Destination != 0 && ((Source | Destination) & 3) == 0 &&
        Math.Max(Source, Destination) <= ulong.MaxValue - Words * sizeof(uint) &&
        Math.Max(Source, Destination) - Math.Min(Source, Destination) >= Words * sizeof(uint);
}

internal sealed class ResolvedDispatch
{
    public long Sequence;
    public DebugInformation Debug;
    public bool Skipped;
    public ulong SubmitId;
    public ulong ShaderAddress;
    public ComputeProgram Program = null!;
    public uint GroupsX;
    public uint GroupsY;
    public uint GroupsZ;
    public ulong IndirectArgumentsAddress;
    public byte[]? FetchedArguments;
    public bool WritesFetchedArguments;
    // The indirect arguments count threads the GPU converts to groups (IRenderHost.PrepareThreadDispatch).
    public bool GpuThreadCounts;
    // The guest numbers the waves for DS_ORDERED_COUNT (RenderExecutor.RunsInWaveOrder).
    public bool InWaveOrder;
    public MetadataBufferProbe[]? MetadataClear;
    public bool MetadataClearHasExclusiveOr;
    public ConstantFillCandidate? ConstantFill;
    public ConstantFillCandidate? BoundedFill;
    public HtileDepthClear? MaskedHtileClear;
    public BoundedCopyCandidate? BoundedCopy;
    public bool DeviceCopy;
    public ComputeImageClear? ImageClear;
    // The HTile range a masked fill clears the depth of (RenderExecutor.DecodeHtileDepthClear).
    public (ulong Address, ulong Size)? HtileDepthClear;
    public bool HasStorageWrites;
    // The guest waits and completion releases the stream passed before this dispatch (RenderExecutor.NoteGuestSync).
    public long GuestSyncs;

    public void Reset()
    {
        Sequence = 0;
        GuestSyncs = 0;
        Debug = default;
        Skipped = false;
        SubmitId = 0;
        ShaderAddress = 0;
        Program = null!;
        GroupsX = 0;
        GroupsY = 0;
        GroupsZ = 0;
        IndirectArgumentsAddress = 0;
        FetchedArguments = null;
        WritesFetchedArguments = false;
        GpuThreadCounts = false;
        InWaveOrder = false;
        MetadataClear = null;
        MetadataClearHasExclusiveOr = false;
        ConstantFill = null;
        BoundedFill = null;
        MaskedHtileClear = null;
        BoundedCopy = null;
        DeviceCopy = false;
        ImageClear = null;
        HtileDepthClear = null;
        HasStorageWrites = false;
    }
}
