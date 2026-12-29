// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.GpuCommands.Registers;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.Libs.VideoOut;
using SharpEmu.ShaderCompiler;
using Silk.NET.Vulkan;
using ResourceSnapshot = SharpEmu.ShaderCompiler.Resources.ResourceSnapshot;

namespace SharpEmu.Libs.Gpu.Rendering;

public enum GuestPrimitiveType : uint
{
    None = 0,
    PointList = 1,
    LineList = 2,
    LineStrip = 3,
    TriangleList = 4,
    TriangleFan = 5,
    TriangleStrip = 6,
    RectangleList = 7,
    RectangleListLegacy = 17,
    QuadListLegacy = 19,
    Polygon = 21,
}

public enum GuestIndexType : uint
{
    Index16 = 0,
    Index32 = 1,
    Index8 = 2,
}

// Resolves draw and dispatch state from the register banks and records it through the host.
public sealed partial class RenderExecutor
{
    // Prospero uses both the full NGG mask and compact primitive-shader masks
    // when the task/mesh front end has already folded the upper enable bits
    // away. Little Nightmares also emits 0x2030 for a primitive path with no
    // geometry shader; the remaining bits describe the fixed NGG setup.
    // GS_W32_EN (bit 22) and VS_W32_EN (bit 23) only select the wave size;
    // graphics stages always compile as wave32, so they do not change the path.
    private const uint VgtShaderStagesWaveSizeBits = (1u << 22) | (1u << 23);
    private const uint VgtShaderStagesMaxPrimitiveGroupsInWaveMask = 0xFu << 15;
    private const uint VgtShaderStagesExportStageReal = 2u << 3;
    private const uint VgtShaderStagesPrimitiveGeneration = 1u << 13;
    private const uint VgtShaderStagesNggPassthrough = (1u << 25) | VgtShaderStagesPrimitiveGeneration;

    private static bool IsPrimitiveShaderStageMask(uint stages)
    {
        var mode = stages & ~VgtShaderStagesWaveSizeBits;
        // Passthrough assembles the draw's primitives after running its vertex program as the ES.
        // MAX_PRIMGRP_IN_WAVE controls hardware grouping without changing the shader stages.
        var passthroughMode = mode & ~VgtShaderStagesMaxPrimitiveGroupsInWaveMask;
        return mode is 0x00002000 or 0x00002030 ||
            passthroughMode == VgtShaderStagesNggPassthrough ||
            passthroughMode == (VgtShaderStagesNggPassthrough | VgtShaderStagesExportStageReal);
    }
    private const uint MaxOutputPerSubgroupLimit = 0x40;
    private static int _geometryWarningShown;
    private static int _tessellationWarningShown;
    private const int MaxUnmappedIndexReports = 8;
    private static int _unmappedIndexReports;

    private readonly IRenderHost _host;
    private DrawResolution _drawResolution = new();
    private readonly IShaderPipelineProvider _pipelines;
    private readonly IResolvedCommandSink _recorder;
    private readonly RecordPool _pool;
    private readonly Func<string, Exception> _fatal;

    public RenderExecutor(IRenderHost host, IShaderPipelineProvider pipelines)
        : this(host, pipelines, DefaultStrictDrawResources)
    {
    }

    internal RenderExecutor(IRenderHost host, IShaderPipelineProvider pipelines, bool strictDrawResources)
        : this(host, pipelines, new PendingGpuWrites(), new RecordPool(), strictDrawResources)
    {
    }

    private RenderExecutor(IRenderHost host, IShaderPipelineProvider pipelines, PendingGpuWrites pendingWrites, RecordPool pool, bool strictDrawResources)
        : this(host, pipelines, new RenderRecorder(host, pipelines, strictDrawResources, pendingWrites, pool), pendingWrites, pool)
    {
    }

    internal RenderExecutor(IRenderHost host, IShaderPipelineProvider pipelines, IResolvedCommandSink recorder, PendingGpuWrites? pendingWrites = null, RecordPool? pool = null)
    {
        _host = host;
        _fatal = host.Fatal;
        _pipelines = pipelines;
        _recorder = recorder;
        PendingWrites = pendingWrites ?? new PendingGpuWrites();
        _pool = pool ?? new RecordPool();
    }

    internal static bool DefaultStrictDrawResources => Environment.GetEnvironmentVariable("SHARPEMU_STRICT_COMPUTE") != "0";

    public void DrawIndexed(ulong submitId, RegisterBanks banks, in DrawIndexedArguments arguments)
    {
        using var meshTrace = MeshDrawTrace.Begin(submitId, banks.Shader.Vertex.ExportAddress, banks.Context.ShaderStages);
        try
        {
            if (arguments.IndirectArgumentsAddress != 0 &&
                (UsesMeshExecution(banks) ? !CanDrawMeshIndirectOnGpu(banks, in arguments) : !CanDrawIndirectOnGpu(banks, in arguments)))
            {
                DrawIndexedWithCpuArguments(submitId, banks, in arguments);
                return;
            }

            DrawIndexedCore(submitId, banks, in arguments);
        }
        catch (Exception exception) when (meshTrace is not null)
        {
            meshTrace?.Complete("failed");
            if (MeshDrawTrace.Active) MeshDrawTrace.Write("failure", $"type={exception.GetType().Name} message={exception.Message}");
            throw;
        }
    }

    // The GPU reads the arguments of an indirect draw unless the draw is emulated from
    // its counts: strips (metadata clear quads), legacy primitives, 8-bit indices and
    // restart indices converted on the CPU.
    private static bool CanDrawIndirectOnGpu(RegisterBanks banks, in DrawIndexedArguments arguments)
    {
        switch ((GuestPrimitiveType)banks.UserConfig.PrimitiveType)
        {
            case GuestPrimitiveType.PointList:
            case GuestPrimitiveType.LineList:
            case GuestPrimitiveType.LineStrip:
            case GuestPrimitiveType.TriangleList:
            case GuestPrimitiveType.TriangleFan:
            case GuestPrimitiveType.Polygon:
            case GuestPrimitiveType.RectangleList:
                break;
            default:
                return false;
        }

        var index32 = (GuestIndexType)arguments.IndexTypeAndSize == GuestIndexType.Index32;
        if (!index32 && (GuestIndexType)arguments.IndexTypeAndSize != GuestIndexType.Index16)
        {
            return false;
        }

        if ((banks.UserConfig.PrimitiveResetControl & 0x1) != 0)
        {
            var indexMask = index32 ? uint.MaxValue : 0xFFFFu;
            if ((banks.Context.PrimitiveResetIndex & indexMask) != indexMask)
            {
                return false;
            }
        }

        return (ulong)arguments.IndexCount * (index32 ? 4ul : 2ul) <= MaxIndirectIndexBufferBytes;
    }

    // A declared index buffer is bound whole, so an indirect draw needs no argument read to bound its indices. Past
    // this, its draws read their arguments on the CPU.
    internal const ulong MaxIndirectIndexBufferBytes = 256ul << 20;

    // List inputs ignore restart and use the learned index extent as their capacity.
    // Other mesh inputs keep the CPU path.
    private bool CanDrawMeshIndirectOnGpu(RegisterBanks banks, in DrawIndexedArguments arguments)
    {
        if (!_host.SupportsIndirectMeshDraw ||
            arguments.IndexCount is 0 or > IndirectMeshDrawRequest.MaximumIndexCapacity ||
            (GuestPrimitiveType)banks.UserConfig.PrimitiveType is not (GuestPrimitiveType.PointList or GuestPrimitiveType.TriangleList) ||
            (GuestIndexType)arguments.IndexTypeAndSize is not (GuestIndexType.Index16 or GuestIndexType.Index32))
            return false;
        var elementSize = (GuestIndexType)arguments.IndexTypeAndSize == GuestIndexType.Index16 ? 2ul : 4ul;
        var start = arguments.IndexAddress & ~3ul;
        var size = ((arguments.IndexAddress - start + arguments.IndexCount * elementSize) + 3) & ~3ul;
        if ((arguments.IndirectArgumentsAddress & 3) != 0 || (arguments.IndexAddress & (elementSize - 1)) != 0 ||
            start > ulong.MaxValue - size || arguments.IndirectArgumentsAddress > ulong.MaxValue - IndexedIndirectArgumentsSize)
            return false;
        return _host.ClampMappedIndexSize(start, size) == size &&
            _host.ClampMappedSize(arguments.IndirectArgumentsAddress, IndexedIndirectArgumentsSize) == IndexedIndirectArgumentsSize;
    }

    // Reads the indirect arguments now and draws from them, as the interpreter would have. The draw then checks the index
    // window its record selects, [firstIndex, firstIndex + count), against the mapping (DrawIndexedCore).
    private void DrawIndexedWithCpuArguments(ulong submitId, RegisterBanks banks, in DrawIndexedArguments arguments)
    {
        if (!TryReadCpuArguments(in arguments, out var resolved))
        {
            throw _host.Fatal($"The indirect draw arguments are unreadable: address=0x{arguments.IndirectArgumentsAddress:X16}.");
        }

        if (resolved.IndexCount == 0 || resolved.InstanceCount == 0)
        {
            var skipped = _pool.RentDraw();
            skipped.ResetBindings = true;
            Record(skipped);
            return;
        }

        DrawIndexedCore(submitId, banks, in resolved);
    }

    // Whether an indirect draw has a zero among its two counts, and the CPU knows it. A store is queued, then reported, then the memory holds a
    // GPU write: asked in this order, none is missed.
    internal bool DrawsNothing(ulong argumentsAddress)
    {
        Span<uint> counts = stackalloc uint[2];
        var bytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes(counts);
        return !PendingWrites.HasUnplaced && !_host.HasUnreportedStores && !_host.MayHoldGpuWrites(argumentsAddress, (ulong)bytes.Length) &&
            _host.TryReadGuest(argumentsAddress, bytes) && counts.Contains(0u);
    }

    // The draw the indirect arguments in guest memory describe.
    private bool TryReadCpuArguments(in DrawIndexedArguments arguments, out DrawIndexedArguments resolved)
    {
        Span<byte> bytes = stackalloc byte[(int)IndexedIndirectArgumentsSize];
        if (!_host.TryReadGuest(arguments.IndirectArgumentsAddress, bytes))
        {
            resolved = default;
            return false;
        }

        var words = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(bytes);
        var elementSize = (GuestIndexType)arguments.IndexTypeAndSize switch
        {
            GuestIndexType.Index16 => 2ul,
            GuestIndexType.Index32 => 4ul,
            _ => 1ul,
        };
        // A record read on the CPU gets the clamps the GPU argument guard gives one the GPU reads.
        var guarded = IndirectArgumentGuard.ClampDrawIndexed(words, arguments.UnboundedIndexBuffer ? uint.MaxValue : arguments.IndexCount);
        resolved = arguments with
        {
            IndexCount = guarded.IndexCount,
            InstanceCount = guarded.InstanceCount,
            IndexAddress = arguments.IndexAddress + (guarded.FirstIndex * elementSize),
            FirstIndex = guarded.FirstIndex,
            BaseVertex = unchecked((int)words[3]),
            FirstInstance = words[4],
            IndirectArgumentsAddress = 0,
            UnboundedIndexBuffer = false,
        };
        return true;
    }

    private uint ClampIndexCount(in DrawIndexedArguments arguments, ulong elementSize, bool report = true)
    {
        var mappedSize = _host.ClampMappedIndexSize(arguments.IndexAddress, elementSize * arguments.IndexCount);
        if (mappedSize == 0 && report)
        {
            ReportUnmappedIndices(in arguments);
        }

        return (uint)(mappedSize / elementSize);
    }

    private static void ReportUnmappedIndices(in DrawIndexedArguments arguments)
    {
        if (Volatile.Read(ref _unmappedIndexReports) < MaxUnmappedIndexReports &&
            Interlocked.Increment(ref _unmappedIndexReports) <= MaxUnmappedIndexReports)
        {
            Console.Error.WriteLine(
                $"[GPU][WARN] Skipping indexed draw with an unmapped index start: opcode=0x{arguments.Opcode:X2} " +
                $"packet=0x{arguments.PacketAddress:X16} indirectArguments=0x{arguments.IndirectArgumentsAddress:X16} " +
                $"indexCount={arguments.IndexCount} indexAddress=0x{arguments.IndexAddress:X16}");
        }
    }

    internal bool CanGroupIndexed(RegisterBanks banks, in DrawIndexedArguments first) =>
        CanDrawIndirectOnGpu(banks, in first) && DrawHasTargets(banks) && !MeshDrawTrace.Active;

    internal static bool SafeForRun(ShaderProgramInfo? program) =>
        program is { UsesDeviceAddresses: false } && StoresNothing(program) && program.Frontend?.RequiresOrderedImagePreparation != true &&
        program.Bindings?.UsesBindlessHeap != true;

    internal static bool StoresNothing(ShaderProgramInfo program) =>
        !StoresToNonBufferMemory(program) && !Array.Exists(program.Buffers, static buffer => buffer.Written) &&
        program.Bindings?.Find(SharpEmu.ShaderCompiler.Resources.DescriptorBindingKind.GlobalDataShare) is null;

    internal void DrawIndexedCore(ulong submitId, RegisterBanks banks, in DrawIndexedArguments arguments, uint[]? offsets = null)
    {
        if (MeshDrawTrace.Active) MeshDrawTrace.Write("selection", $"indexed=true count={arguments.IndexCount}");
        using var profileScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.DrawExecutor);
        var record = _pool.RentDraw();
        record.Announce = true;
        record.Debug = new DebugInformation(RecordedOperation.DrawIndex, submitId, arguments.IndexCount, 0, 1, arguments.InstanceCount, arguments.IndexAddress);
        record.SubmitId = submitId;
        var traceSample = IndexedDrawTrace.Enabled && _host is ICommandStreamHost traceHost
            ? IndexedDrawTrace.Capture(arguments.IndexCount, arguments.IndexTypeAndSize, arguments.IndexAddress, traceHost.Memory.TryRead)
            : null;
        var tracePacket = arguments.PacketAddress;
        void TraceDisposition(string disposition)
        {
            IndexedDrawTrace.Write(traceSample, disposition == "recorded" ? "record-path-returned" : disposition, submitId, tracePacket);
            TraceDrawTargets(banks, disposition);
        }
        IndexedDrawTrace.Write(traceSample, "executor", submitId, tracePacket);
        if (arguments.OffsetSource == DrawOffsetSource.Packet && arguments.FirstInstance != 0)
        {
            throw _host.Fatal($"A packet indexed draw carries a first instance: firstInstance={arguments.FirstInstance}.");
        }

        var userConfig = banks.UserConfig;
        var shader = banks.Shader;
        if (arguments.IndexCount == 0 || arguments.InstanceCount == 0)
        {
            TraceDisposition("zero-count");
            Record(record);
            return;
        }

        if (ConsumesColorMetadataOperation(banks.Context) || TryResolveDepthStencilCopy(banks.Context, record))
        {
            ResolveColorFastClearElimination(banks, record);
            TraceDisposition("metadata-operation");
            record.ResetBindings = true;
            Record(record);
            return;
        }

        if (Pipelines.ShaderPipelineCache.IsMergedTessellationMask(banks.Context.ShaderStages))
        {
            if (IsSupportedTessellation(banks))
            {
                DrawTessellationIndexed(submitId, banks, arguments, record);
            }
            else Record(record);

            TraceDisposition("tessellation");
            return;
        }

        if (!HasValidVertexShader(shader))
        {
            TraceDisposition("missing-vertex-shader");
            Record(record);
            return;
        }

        if (IsUnsupportedGeometryStage(banks, autoDraw: false))
        {
            TraceDisposition("unsupported-geometry-stage");
            Record(record);
            return;
        }

        if (RenderTrace.Enabled)
        {
            RenderTrace.Write(
                $"DrawIndexed submit={submitId} indexTypeAndSize=0x{arguments.IndexTypeAndSize:X8} count=0x{arguments.IndexCount:X8} " +
                $"indexAddress=0x{arguments.IndexAddress:X16} instances=0x{arguments.InstanceCount:X8} baseVertex=0x{(uint)arguments.BaseVertex:X8} firstInstance=0x{arguments.FirstInstance:X8}");
        }

        ValidateChangedDrawRegisters(banks);
        if (!ResolveTopology(userConfig, autoDraw: false, out var topology))
        {
            TraceDisposition("no-topology");
            Record(record);
            return;
        }

        var primitiveRestart = ResolvePrimitiveRestart(banks, topology, arguments.IndexTypeAndSize);
        IndexType indexType;
        ulong elementSize;
        var expandIndex8 = false;
        switch ((GuestIndexType)arguments.IndexTypeAndSize)
        {
            case GuestIndexType.Index16:
                indexType = IndexType.Uint16;
                elementSize = 2;
                break;
            case GuestIndexType.Index32:
                indexType = IndexType.Uint32;
                elementSize = 4;
                break;
            case GuestIndexType.Index8:
                indexType = IndexType.Uint16;
                elementSize = 1;
                expandIndex8 = true;
                break;
            default:
                throw _host.Fatal($"The index type and size is unknown: indexTypeAndSize={arguments.IndexTypeAndSize}.");
        }

        var draw = new DrawCall("DrawIndexed", RecordedOperation.DrawIndex, arguments.IndexCount, arguments.InstanceCount, arguments.FirstInstance);
        ref var state = ref record.State;
        state.Begin(arguments.StartInstanceUserData, arguments.BaseVertexUserData);
        if (!TryResolveDrawTargets(banks, in draw, ref state, record))
        {
            TraceDisposition("no-targets");
            record.ResetBindings = true;
            Record(record);
            return;
        }

        if (arguments.IndirectArgumentsAddress != 0 && state.ColorCount == 0 && !state.Depth.HasTarget)
        {
            record.TargetsResolved = true;
            Record(record);
            DrawIndexedWithCpuArguments(submitId, banks, in arguments);
            return;
        }

        // An indirect draw binds its index buffer from the base: when that range is not mapped throughout, the record's
        // own window can still be (a mapped span past a gap). A record whose bytes the CPU knows now is read here and
        // draws its own window, checked against the mapping. A record the GPU writes keeps the mapped prefix as its
        // bound in the argument guard (a window past a gap draws nothing); without a guard it is read on the CPU too.
        var indexCount = ClampIndexCount(in arguments, elementSize, report: false);
        if (indexCount != arguments.IndexCount && arguments.IndirectArgumentsAddress != 0 && !UsesMeshExecution(banks) &&
            (!_host.GuardsIndirectArguments || !_host.MayHoldGpuWrites(arguments.IndirectArgumentsAddress, IndexedIndirectArgumentsSize)))
        {
            _pool.Return(record);
            DrawIndexedWithCpuArguments(submitId, banks, in arguments);
            return;
        }

        if (indexCount == 0)
        {
            ReportUnmappedIndices(in arguments);
            TraceDisposition("no-mapped-indices");
            Record(record);
            return;
        }

        draw = draw with { Count = indexCount };
        byte[]? expandedIndices = null;
        if (expandIndex8)
        {
            expandedIndices = ExpandIndex8(arguments.IndexAddress, indexCount, primitiveRestart, banks.Context.PrimitiveResetIndex);
        }
        else if (primitiveRestart)
        {
            var indexMask = indexType == IndexType.Uint16 ? 0xFFFFu : uint.MaxValue;
            var restartIndex = banks.Context.PrimitiveResetIndex & indexMask;
            if (restartIndex != indexMask)
            {
                expandedIndices = ConvertRestartIndices(arguments.IndexAddress, indexCount, indexType, restartIndex);
                indexType = IndexType.Uint32;
            }
        }

        var indexSource = new IndexSource(
            true,
            arguments.IndexAddress,
            expandedIndices,
            expandedIndices is null ? elementSize * indexCount : (ulong)expandedIndices.Length,
            indexType);
        record.TargetsResolved = true;

        ResolveShaderPrograms(banks, record, indexed: true, indirect: arguments.IndirectArgumentsAddress != 0);
        if (!ApplyProgramAdaptations(banks, in draw, ref state, new TargetlessDrawArguments(submitId, true, arguments, default), record))
        {
            TraceDisposition("adapted");
            record.ResetBindings = true;
            Record(record);
            return;
        }

        TraceDrawState(submitId, banks, in draw, in state);
        var indirect = arguments.OffsetSource == DrawOffsetSource.IndirectArguments;
        // An offset the indirect packet passes in a named register is 0 in the arguments; a fetch the host replaced adds it
        // from that register (ResolveVertexOffset(0, ...) and ResolveInstanceOffset are 0 for a program that fetches itself).
        var vertexOffset = indirect
            ? arguments.BaseVertex + (arguments.BaseVertexInRegister ? ResolveVertexOffset(0, state.Programs.VertexInput) : 0)
            : ResolveVertexOffset(userConfig.IndexOffset, state.Programs.VertexInput) + arguments.BaseVertex;
        var emission = new DrawEmission(
            true,
            vertexOffset,
            0,
            indirect
                ? arguments.FirstInstance + (arguments.FirstInstanceInRegister ? ResolveInstanceOffset(state.Programs.VertexInput) : 0)
                : ResolveInstanceOffset(state.Programs.VertexInput),
            arguments.IndirectArgumentsAddress);
        record.IndexedTrace = traceSample;
        record.PacketAddress = tracePacket;
        FillDraw(record, banks, in draw, ref state, topology, in emission, in indexSource, primitiveRestart, setBindDebug: true, setAutoDebug: false);
        // An indirect draw arrives here with its arguments address when the GPU reads them, and without it once
        // DrawIndexedWithCpuArguments read them.
        record.RepeatableArguments = indirect && expandedIndices is null && traceSample is null && !RenderTrace.Enabled && !MeshDrawTrace.Active &&
            state.Programs.MeshInput is null && state.Programs.VertexInput.Tessellation is null &&
            (GuestPrimitiveType)userConfig.PrimitiveType != GuestPrimitiveType.TriangleStrip &&
            (GuestIndexType)arguments.IndexTypeAndSize is GuestIndexType.Index16 or GuestIndexType.Index32;
        record.RepeatsCpuArguments = record.RepeatableArguments && arguments.IndirectArgumentsAddress == 0;
        if (offsets is not null && !record.WritesMemory && record.WriteStages == PipelineStageFlags.None && record.State.Programs.MeshInput is null &&
            SafeForRun(state.Programs.VertexInput.Stage.Program) &&
            (!state.PixelActive || SafeForRun(state.Programs.PixelInput.Stage.Program)))
        {
            record.IndirectOffsets = offsets;
            foreach (uint offset in offsets)
                record.IndirectBytes = Math.Max(record.IndirectBytes, offset + (uint)IndexedIndirectArgumentsSize);
        }
        TraceDisposition("recorded");
        Record(record);
    }

    // A draw issued right after the template's draw under the same registers records the template's record with its own
    // arguments: index range, counts, offsets and indirect arguments address. Everything else a resolve derives from the
    // registers and from guest bytes the template's read log covers. False when the draw would leave the path the template
    // took; the caller then resolves it in full. A draw whose arguments the CPU reads reads its own here, as
    // DrawIndexedWithCpuArguments does, and records a skipped draw when they draw nothing.
    internal bool TryRepeatIndexed(ResolvedDraw template, ulong submitId, RegisterBanks banks, in DrawIndexedArguments arguments)
    {
        if (!template.RepeatableArguments || template.Kind != ResolvedDrawKind.Draw || template.Index.HostData is not null ||
            arguments.IndirectArgumentsAddress == 0 || arguments.OffsetSource != DrawOffsetSource.IndirectArguments ||
            RenderTrace.Enabled || MeshDrawTrace.Active || IndexedDrawTrace.Enabled ||
            arguments.StartInstanceUserData != template.State.StartInstanceUserData ||
            arguments.BaseVertexUserData != template.State.BaseVertexUserData || UsesMeshExecution(banks))
        {
            return false;
        }

        IndexType indexType;
        ulong elementSize;
        switch ((GuestIndexType)arguments.IndexTypeAndSize)
        {
            case GuestIndexType.Index16:
                indexType = IndexType.Uint16;
                elementSize = 2;
                break;
            case GuestIndexType.Index32:
                indexType = IndexType.Uint32;
                elementSize = 4;
                break;
            default:
                return false;
        }

        if (indexType != template.Index.Type)
        {
            return false;
        }

        var drawn = arguments;
        if (CanDrawIndirectOnGpu(banks, in arguments))
        {
            if (template.RepeatsCpuArguments || arguments.IndexCount == 0 || arguments.InstanceCount == 0)
            {
                return false;
            }
        }
        else
        {
            if (!template.RepeatsCpuArguments || !TryReadCpuArguments(in arguments, out drawn))
            {
                return false;
            }
        }

        var indexCount = drawn.IndexCount == 0 || drawn.InstanceCount == 0 ? 0 : ClampIndexCount(in drawn, elementSize, report: false);
        // A GPU-read record over an index range not mapped throughout resolves in full (DrawIndexedCore), which reads a
        // record the CPU knows and draws its own window.
        if (indexCount != drawn.IndexCount && drawn.IndirectArgumentsAddress != 0 &&
            (!_host.GuardsIndirectArguments || !_host.MayHoldGpuWrites(drawn.IndirectArgumentsAddress, IndexedIndirectArgumentsSize)))
        {
            return false;
        }

        if (indexCount == 0)
        {
            if (drawn.IndexCount != 0 && drawn.InstanceCount != 0)
            {
                ReportUnmappedIndices(in drawn);
            }

            var skipped = _pool.RentDraw();
            skipped.ResetBindings = true;
            Record(skipped);
            return true;
        }

        var vertexInput = template.State.Programs.VertexInput;
        var record = _pool.RentDraw();
        record.CopyFrom(template);
        record.Debug = new DebugInformation(RecordedOperation.DrawIndex, submitId, drawn.IndexCount, 0, 1, drawn.InstanceCount, drawn.IndexAddress);
        record.SubmitId = submitId;
        record.Draw = new DrawCall("DrawIndexed", RecordedOperation.DrawIndex, indexCount, drawn.InstanceCount, drawn.FirstInstance);
        record.Index = new IndexSource(true, drawn.IndexAddress, null, elementSize * indexCount, indexType);
        record.Emission = new DrawEmission(
            true,
            drawn.BaseVertex + (drawn.BaseVertexInRegister ? ResolveVertexOffset(0, vertexInput) : 0),
            0,
            drawn.FirstInstance + (drawn.FirstInstanceInRegister ? ResolveInstanceOffset(vertexInput) : 0),
            drawn.IndirectArgumentsAddress);
        record.PacketAddress = drawn.PacketAddress;
        Record(record);
        return true;
    }

    public void DrawAuto(ulong submitId, RegisterBanks banks, in DrawAutoArguments arguments)
    {
        using var meshTrace = MeshDrawTrace.Begin(submitId, banks.Shader.Vertex.ExportAddress, banks.Context.ShaderStages);
        try
        {
            if (arguments.IndirectArgumentsAddress != 0 && !CanDrawAutoIndirectOnGpu(banks, arguments.IndirectArgumentsAddress))
            {
                DrawAutoWithCpuArguments(submitId, banks, in arguments);
                return;
            }

            DrawAutoCore(submitId, banks, arguments);
        }
        catch (Exception exception) when (meshTrace is not null)
        {
            meshTrace?.Complete("failed");
            if (MeshDrawTrace.Active) MeshDrawTrace.Write("failure", $"type={exception.GetType().Name} message={exception.Message}");
            throw;
        }
    }

    private bool CanDrawAutoIndirectOnGpu(RegisterBanks banks, ulong argumentsAddress)
    {
        if (UsesMeshExecution(banks))
        {
            return CanDrawMeshAutoIndirectOnGpu(banks, argumentsAddress);
        }

        if (Pipelines.ShaderPipelineCache.IsMergedTessellationMask(banks.Context.ShaderStages) ||
            (argumentsAddress & 3) != 0 || argumentsAddress > ulong.MaxValue - AutoIndirectArgumentsSize ||
            _host.ClampMappedSize(argumentsAddress, AutoIndirectArgumentsSize) != AutoIndirectArgumentsSize)
        {
            return false;
        }

        return (GuestPrimitiveType)banks.UserConfig.PrimitiveType is GuestPrimitiveType.PointList or GuestPrimitiveType.LineList or
            GuestPrimitiveType.LineStrip or GuestPrimitiveType.TriangleList or GuestPrimitiveType.TriangleStrip or
            GuestPrimitiveType.TriangleFan or GuestPrimitiveType.Polygon or GuestPrimitiveType.RectangleList;
    }

    // A mesh program of a point or triangle list reads the arguments of an automatic indirect
    // draw on the GPU, which derives its workgroup counts; every other mesh draw reads them here.
    private bool CanDrawMeshAutoIndirectOnGpu(RegisterBanks banks, ulong argumentsAddress)
    {
        if (!_host.SupportsIndirectMeshDraw ||
            (GuestPrimitiveType)banks.UserConfig.PrimitiveType is not (GuestPrimitiveType.PointList or GuestPrimitiveType.TriangleList) ||
            (argumentsAddress & 3) != 0 || argumentsAddress > ulong.MaxValue - AutoIndirectArgumentsSize)
        {
            return false;
        }

        return _host.ClampMappedSize(argumentsAddress, AutoIndirectArgumentsSize) == AutoIndirectArgumentsSize;
    }

    private void DrawAutoWithCpuArguments(ulong submitId, RegisterBanks banks, in DrawAutoArguments arguments)
    {
        Span<byte> bytes = stackalloc byte[(int)AutoIndirectArgumentsSize];
        if (!_host.TryReadGuest(arguments.IndirectArgumentsAddress, bytes))
        {
            throw _host.Fatal($"The indirect draw arguments are unreadable: address=0x{arguments.IndirectArgumentsAddress:X16}.");
        }

        var words = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(bytes);
        DrawAutoCore(submitId, banks, arguments with
        {
            VertexCount = words[0],
            InstanceCount = words[1],
            FirstVertex = words[2],
            FirstInstance = words[3],
            IndirectArgumentsAddress = 0,
        });
    }

    private void DrawAutoCore(ulong submitId, RegisterBanks banks, in DrawAutoArguments arguments)
    {
        if (MeshDrawTrace.Active)
            MeshDrawTrace.Write("selection", $"count={arguments.VertexCount} instances={arguments.InstanceCount} firstVertex={arguments.FirstVertex} firstInstance={arguments.FirstInstance} primitive={banks.UserConfig.PrimitiveType} geometry=0x{banks.Shader.Vertex.GeometryAddress:X16} hull=0x{banks.Shader.Vertex.HullAddress:X16} local=0x{banks.Shader.Vertex.LocalAddress:X16}");
        using var profileScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.DrawExecutor);
        var record = _pool.RentDraw();
        record.Announce = true;
        record.Debug = new DebugInformation(RecordedOperation.DrawIndexAuto, submitId, arguments.VertexCount, 0, arguments.FirstVertex, arguments.InstanceCount, arguments.FirstInstance);
        record.SubmitId = submitId;
        if (arguments.OffsetSource == DrawOffsetSource.Packet && arguments.FirstInstance != 0)
        {
            throw _host.Fatal($"A packet automatic draw carries a first instance: firstInstance={arguments.FirstInstance}.");
        }

        var userConfig = banks.UserConfig;
        var shader = banks.Shader;
        // An indirect draw's counts are still on the GPU.
        if (arguments.IndirectArgumentsAddress == 0 && (arguments.VertexCount == 0 || arguments.InstanceCount == 0))
        {
            TraceDrawTargets(banks, "zero-count");
            Record(record);
            return;
        }

        if (ConsumesColorMetadataOperation(banks.Context) || TryResolveDepthStencilCopy(banks.Context, record))
        {
            ResolveColorFastClearElimination(banks, record);
            TraceDrawTargets(banks, "metadata-operation");
            record.ResetBindings = true;
            Record(record);
            return;
        }

        if (Pipelines.ShaderPipelineCache.IsMergedTessellationMask(banks.Context.ShaderStages))
        {
            var tessellationVertexOffset = unchecked((int)arguments.FirstVertex +
                (arguments.OffsetSource == DrawOffsetSource.IndirectArguments ? 0 : (int)userConfig.IndexOffset));
            if (IsSupportedTessellation(banks))
            {
                DrawTessellation(submitId, banks, arguments.VertexCount, arguments.InstanceCount, 0, 0, tessellationVertexOffset, arguments.FirstInstance, record);
            }
            else Record(record);

            TraceDrawTargets(banks, "tessellation");
            return;
        }

        if (!HasValidVertexShader(shader))
        {
            TraceDrawTargets(banks, "missing-vertex-shader");
            Record(record);
            return;
        }

        if (IsUnsupportedGeometryStage(banks, autoDraw: true))
        {
            TraceDrawTargets(banks, "unsupported-geometry-stage");
            Record(record);
            return;
        }

        if (RenderTrace.Enabled)
        {
            RenderTrace.Write(
                $"DrawAuto submit={submitId} count=0x{arguments.VertexCount:X8} instances=0x{arguments.InstanceCount:X8} " +
                $"firstVertex=0x{arguments.FirstVertex:X8} firstInstance=0x{arguments.FirstInstance:X8}");
        }

        ValidateChangedDrawRegisters(banks);
        var draw = new DrawCall("DrawAuto", RecordedOperation.DrawIndexAuto, arguments.VertexCount, arguments.InstanceCount, arguments.FirstInstance);
        ref var state = ref record.State;
        state.SetDrawOffsets(arguments.StartInstanceUserData, arguments.BaseVertexUserData);
        if (!TryResolveDrawTargets(banks, in draw, ref state, record, indirect: arguments.IndirectArgumentsAddress != 0))
        {
            TraceDrawTargets(banks, "no-targets");
            record.ResetBindings = true;
            Record(record);
            return;
        }

        record.TargetsResolved = true;
        if (!ResolveTopology(userConfig, autoDraw: true, out var topology))
        {
            TraceDrawDisposition(banks, in draw, "no-primitive-topology");
            TraceDrawTargets(banks, "no-topology");
            record.ResetBindings = true;
            Record(record);
            return;
        }

        ResolveShaderPrograms(banks, record, indirect: arguments.IndirectArgumentsAddress != 0);
        if (arguments.IndirectArgumentsAddress != 0 &&
            (state.Programs.SolidClear is not null || MayBeRetained(in state) || (state.Programs.Available && MayBeMetadataClearQuad(banks, ref state))))
        {
            // A clear program stands in for the draw only when the draw has something to draw, a metadata clear quad is
            // recognized from its count and positions, and the flip replays a retained draw with the counts it had here.
            Record(record);
            DrawAutoWithCpuArguments(submitId, banks, in arguments);
            return;
        }

        var vertexInput = state.Programs.VertexInput;
        var pixelInput = state.Programs.PixelInput;
        var rectangleList = topology == PrimitiveTopology.PatchList;
        if (rectangleList && vertexInput.Buffers.Length == 0 && vertexInput.Stage.Program?.ParameterExportMask == 0 && pixelInput.InputCount != 0)
        {
            if (RenderTrace.Enabled)
            {
                RenderTrace.Write(
                    $"DrawAuto skipped a rectangle list with no vertex parameter exports and pixel inputs: pixelInputs={pixelInput.InputCount} " +
                    $"pixel=0x{shader.Pixel.Address:X16} export=0x{shader.Vertex.ExportAddress:X16} geometry=0x{shader.Vertex.GeometryAddress:X16}");
            }

            TraceDrawTargets(banks, "rectangle-list-without-exports");
            record.ResetBindings = true;
            Record(record);
            return;
        }

        if (!ApplyProgramAdaptations(banks, in draw, ref state, new TargetlessDrawArguments(submitId, false, default, arguments), record))
        {
            TraceDrawTargets(banks, "adapted");
            record.ResetBindings = true;
            Record(record);
            return;
        }

        TraceDrawState(submitId, banks, in draw, in state);
        var indirect = arguments.OffsetSource == DrawOffsetSource.IndirectArguments;
        // As for indexed draws: a named register's offset reaches a fetch the host replaced.
        var vertexOffset = indirect
            ? (int)arguments.FirstVertex + (arguments.FirstVertexInRegister ? ResolveVertexOffset(0, vertexInput) : 0)
            : ResolveVertexOffset(userConfig.IndexOffset, vertexInput) + (int)arguments.FirstVertex;
        var emission = new DrawEmission(
            false,
            0,
            (uint)vertexOffset,
            indirect
                ? arguments.FirstInstance + (arguments.FirstInstanceInRegister ? ResolveInstanceOffset(vertexInput) : 0)
                : ResolveInstanceOffset(vertexInput),
            arguments.IndirectArgumentsAddress);
        record.PacketAddress = arguments.PacketAddress;
        FillDraw(record, banks, in draw, ref state, topology, in emission, default, primitiveRestart: false, setBindDebug: false, setAutoDebug: true);
        TraceDrawTargets(banks, "recorded");
        Record(record);
    }

    private void FillDraw(ResolvedDraw record, RegisterBanks banks, in DrawCall draw, ref DrawState state, PrimitiveTopology topology,
        in DrawEmission emission, in IndexSource indexSource, bool primitiveRestart, bool setBindDebug, bool setAutoDebug)
    {
        record.Kind = ResolvedDrawKind.Draw;
        var context = banks.ShareContext();
        var vertexInput = state.Programs.VertexInput;
        var pixelInput = state.Programs.PixelInput;
        // A draw without a pixel stage takes one that only drops pixels.
        state.PixelActive |= pixelInput.QuadDrop != QuadDrop.None;
        var pixelProgram = state.PixelActive ? pixelInput.Stage.Program : null;
        var writeStages = PipelineStageFlags.None;
        if (HasBufferWrites(vertexInput.Stage))
        {
            writeStages |= state.Programs.MeshInput is not null ? PipelineStageFlags.MeshShaderBitExt
                : vertexInput.Tessellation is not null ? PipelineStageFlags.TessellationEvaluationShaderBit : PipelineStageFlags.VertexShaderBit;
        }

        if (state.PixelActive && HasBufferWrites(pixelInput.Stage))
        {
            writeStages |= PipelineStageFlags.FragmentShaderBit;
        }

        record.Draw = draw;
        record.Topology = topology;
        record.PrimitiveRestart = primitiveRestart;
        record.PrimitiveType = (GuestPrimitiveType)banks.UserConfig.PrimitiveType;
        record.ObjectId = banks.UserConfig.ObjectId;
        record.QuadCoverage = context.QuadCoverage;
        record.Emission = emission;
        record.Index = indexSource;
        record.Context = context;
        record.ContextStamp = banks.ContextStamp;
        record.DynamicStamp = banks.Stamp(RegisterStamp.ContextDynamic);
        record.TargetVersion = _drawResolution.TargetVersion;
        record.Dynamic = ResolveDynamicState(banks, in state, WrittenColorTargets(context, in state, pixelProgram), record.SubmitId, record.PacketAddress);
        // The buffer descriptors of both active stages were validated above for WriteStages.
        record.WritesMemory = writeStages != PipelineStageFlags.None ||
            UsesNonBufferMemory(vertexInput.Stage.Program!) || (pixelProgram is not null && UsesNonBufferMemory(pixelProgram));
        record.WritesGuestMemory = writeStages != PipelineStageFlags.None ||
            StoresToNonBufferMemory(vertexInput.Stage.Program!) || (pixelProgram is not null && StoresToNonBufferMemory(pixelProgram));
        record.WriteStages = writeStages;
        record.SetBindDebug = setBindDebug;
        record.SetAutoDebug = setAutoDebug;
        record.ResetBindings = true;
    }

    private byte[] ConvertRestartIndices(ulong indexAddress, uint indexCount, IndexType indexType, uint restartIndex)
    {
        var sourceStride = indexType == IndexType.Uint16 ? sizeof(ushort) : sizeof(uint);
        var source = new byte[checked((int)indexCount * sourceStride)];
        if (indexAddress == 0 || !_host.TryReadGuest(indexAddress, source))
        {
            throw _host.Fatal($"The restart index data is unreadable: address=0x{indexAddress:X16} count={indexCount}.");
        }

        // Widen 16-bit indices so their maximum value remains an ordinary vertex.
        var converted = new byte[checked((int)indexCount * sizeof(uint))];
        for (var index = 0; index < (int)indexCount; index++)
        {
            var value = sourceStride == sizeof(ushort)
                ? BinaryPrimitives.ReadUInt16LittleEndian(source.AsSpan(index * sourceStride))
                : BinaryPrimitives.ReadUInt32LittleEndian(source.AsSpan(index * sourceStride));
            if (value == uint.MaxValue)
            {
                throw _host.Fatal("A custom restart index conflicts with a 32-bit vertex index of 0xFFFFFFFF.");
            }

            BinaryPrimitives.WriteUInt32LittleEndian(converted.AsSpan(index * sizeof(uint)),
                value == restartIndex ? uint.MaxValue : value);
        }

        return converted;
    }

    private byte[] ExpandIndex8(ulong indexAddress, uint indexCount, bool primitiveRestart, uint restartIndex)
    {
        if (indexAddress == 0)
        {
            throw _host.Fatal($"An 8-bit index draw has no index address: count={indexCount}.");
        }

        var source = new byte[indexCount];
        if (!_host.TryReadGuest(indexAddress, source))
        {
            throw _host.Fatal($"The 8-bit index data is unreadable: address=0x{indexAddress:X16} count={indexCount}.");
        }

        var expanded = new byte[indexCount * 2];
        for (var i = 0; i < indexCount; i++)
        {
            var value = source[i];
            ushort index = primitiveRestart && value == (restartIndex & 0xFF) ? (ushort)0xFFFF : value;
            expanded[i * 2] = (byte)index;
            expanded[(i * 2) + 1] = (byte)(index >> 8);
        }

        return expanded;
    }

    // Vertex offset: the index offset register, or the embedded fetch scalar when that register is zero.
    public static int ResolveVertexOffset(uint indexOffset, VertexInputInfo vertexInput)
    {
        if (indexOffset != 0 || !vertexInput.FetchEmbedded)
        {
            return (int)indexOffset;
        }

        var program = vertexInput.Stage.Program ?? throw SubmissionScheduler.Fatal("The embedded fetch vertex input has no program.");
        return (int)ReadUserDataScalar(program, vertexInput.Stage.Resources, program.VertexOffsetScalarRegister);
    }

    public static uint ResolveInstanceOffset(VertexInputInfo vertexInput)
    {
        if (!vertexInput.FetchEmbedded)
        {
            return 0;
        }

        var program = vertexInput.Stage.Program ?? throw SubmissionScheduler.Fatal("The embedded fetch vertex input has no program.");
        return ReadUserDataScalar(program, vertexInput.Stage.Resources, program.InstanceOffsetScalarRegister);
    }

    private static uint ReadUserDataScalar(ShaderProgramInfo program, ResourceSnapshot resources, int scalarRegister)
    {
        if (scalarRegister >= (int)program.UserDataBase)
        {
            var index = (uint)scalarRegister - program.UserDataBase;
            if (index < resources.UserData.Length)
            {
                return resources.UserData[index];
            }
        }

        return 0;
    }

    private static bool HasValidVertexShader(ShaderProgramRegisters shader) => shader.Vertex.ExportAddress != 0;

    // Records active color-target bases with the draw's outcome for the image-clear trace.
    private void TraceDrawTargets(RegisterBanks banks, string disposition)
    {
        if (!Images.ImageClearTrace.Enabled) return;
        var context = banks.Context;
        for (var slot = 0u; slot < ContextRegisters.ColorTargetCount; slot++)
        {
            if (context.RenderTargetMaskForSlot(slot) == 0) continue;
            var address = context.ColorTargets[slot].BaseAddress;
            if (address != 0)
                _host.TraceDrawTarget(disposition, address, banks.Shader.Pixel.Address, banks.Shader.Vertex.ExportAddress);
        }
    }

    private static bool IsKnownGeometryOutputPrimitiveType(uint value) => value <= 4;

    // A tessellation configuration the bridge cannot express skips the draw, as an
    // unsupported geometry stage does, instead of stopping the emulator.
    private bool IsSupportedTessellation(RegisterBanks banks)
    {
        var shaderInterface = banks.Context.ShaderInterface;
        string? error = null;
        if (!_host.SupportsTessellation)
        {
            error = "the render host does not support native tessellation";
        }
        else if (!Gen5TessellationInfo.TryDecode(shaderInterface.TessellationFactorParameter, out var tessellation, out var factorError))
        {
            error = factorError;
        }
        else if (tessellation.Spacing == Gen5TessellationSpacing.PowerOfTwo)
        {
            error = "power-of-two partitioning needs factor conversion";
        }
        else if (!Gen5TessellationHullInfo.TryDecode(shaderInterface.LocalHullConfiguration, 0, out _, out var hullError))
        {
            error = hullError;
        }

        if (error is null)
        {
            return true;
        }

        if (Interlocked.Exchange(ref _tessellationWarningShown, 1) == 0)
        {
            Console.Error.WriteLine(
                $"Warning: the title uses an unsupported tessellation configuration; those draw calls are skipped. {error} " +
                $"tf_param=0x{shaderInterface.TessellationFactorParameter:X8} ls_hs_config=0x{shaderInterface.LocalHullConfiguration:X8}");
        }

        return false;
    }

    private bool IsUnsupportedGeometryStage(RegisterBanks banks, bool autoDraw)
    {
        var context = banks.Context;
        var shaderInterface = context.ShaderInterface;
        var vertex = banks.Shader.Vertex;
        var stages = context.ShaderStages;
        if (UsesMeshExecution(banks))
        {
            if (MeshDrawTrace.Active) MeshDrawTrace.Write("gate", "accepted=true");
            return false;
        }
        var primitiveShaderVertexPath =
            IsPrimitiveShaderStageMask(stages) && vertex.ExportAddress != 0 &&
            (vertex.GeometryAddress == 0 ||
             (shaderInterface.GeometryMaxVerticesOut == 0 && IsKnownGeometryOutputPrimitiveType(shaderInterface.GeometryOutputPrimitiveType)));
        var unsupportedStageMask = stages != 0 && !IsPrimitiveShaderStageMask(stages);
        var unsupportedGeometryStage = vertex.ExportAddress != 0 && vertex.GeometryAddress != 0 && !primitiveShaderVertexPath;
        var geometryRegisters = !primitiveShaderVertexPath &&
            ((shaderInterface.PrimitiveShaderSubgroupControl != 0 && shaderInterface.PrimitiveShaderSubgroupControl != 1) ||
             shaderInterface.GeometryMaxVerticesOut != 0 ||
             !IsKnownGeometryOutputPrimitiveType(shaderInterface.GeometryOutputPrimitiveType) ||
             shaderInterface.MaxOutputPerSubgroup > MaxOutputPerSubgroupLimit);
        if (!unsupportedStageMask && !unsupportedGeometryStage && !geometryRegisters)
        {
            return false;
        }

        _pipelines.DumpRejectedGraphics(banks, autoDraw);
        if (Interlocked.Exchange(ref _geometryWarningShown, 1) == 0)
        {
            Console.Error.WriteLine(
                "Warning: the title uses unsupported graphics pipelines; some draw calls were skipped. " +
                $"autoDraw={autoDraw} meshSupported={_pipelines.MeshShadersSupported} " +
                $"stages=0x{stages:X8} subgroup=0x{shaderInterface.PrimitiveShaderSubgroupControl:X8} " +
                $"maxOutput=0x{shaderInterface.MaxOutputPerSubgroup:X8} " +
                $"maxVerticesOut=0x{shaderInterface.GeometryMaxVerticesOut:X8} " +
                $"outputPrimitive=0x{shaderInterface.GeometryOutputPrimitiveType:X8} " +
                $"export=0x{vertex.ExportAddress:X16} geometry=0x{vertex.GeometryAddress:X16} " +
                $"hull=0x{vertex.HullAddress:X16} local=0x{vertex.LocalAddress:X16} " +
                $"unsupportedMask={unsupportedStageMask} unsupportedGeometry={unsupportedGeometryStage} " +
                $"unsupportedRegisters={geometryRegisters}.");
        }

        if (RenderTrace.Enabled && RenderTrace.GeometryStageSkip())
        {
            var geometryControl = banks.UserConfig.GeometryEngineControl;
            RenderTrace.Write(
                $"Skipping an unsupported geometry stage draw: stages=0x{stages:X8} primitiveGroup=0x{geometryControl.PrimitiveGroupSize:X4} " +
                $"vertexGroup=0x{geometryControl.VertexGroupSize:X4} subgroupControl=0x{shaderInterface.PrimitiveShaderSubgroupControl:X8} " +
                $"maxOutput=0x{shaderInterface.MaxOutputPerSubgroup:X8} maxVerticesOut=0x{shaderInterface.GeometryMaxVerticesOut:X8} " +
                $"outputPrimitive=0x{shaderInterface.GeometryOutputPrimitiveType:X8} export=0x{vertex.ExportAddress:X16} geometry=0x{vertex.GeometryAddress:X16}");
        }

        if (MeshDrawTrace.Active) MeshDrawTrace.Write("gate", $"accepted=false auto={autoDraw} supported={_pipelines.MeshShadersSupported}");
        return true;
    }

    private static bool PixelShaderHasDepthOrCoverageSideEffects(ShaderInterfaceRegisters shaderInterface, bool shaderStencilExport)
    {
        var control = shaderInterface.DepthShaderControl;
        // The export format describes data; it does not enable shader execution. Without shader stencil export the program
        // exports no stencil reference.
        return control.KillEnable || control.DepthExportEnable || (shaderStencilExport && control.StencilRefExportEnable) ||
               control.MaskExportEnable || control.DualExportEnable || control.ExecuteOnNoop || shaderInterface.AlphaToMask;
    }

    private static bool HasActivePixelShader(RegisterBanks banks, bool shaderStencilExport)
    {
        var context = banks.Context;
        var shaderInterface = context.ShaderInterface;
        var hasColorOutput = (context.RenderTargetMask & shaderInterface.ColorShaderMask) != 0 ||
            Pipelines.ObjectIdOutput.SlotFor(context) != Pipelines.ObjectIdOutput.NoSlot;
        return banks.Shader.Pixel.Address != 0 &&
            (hasColorOutput || PixelShaderHasDepthOrCoverageSideEffects(shaderInterface, shaderStencilExport));
    }

    private const byte ColorModeEliminateFastClear = 2;
    private const byte ColorModeResolve = 3;
    private const byte ColorModeFmaskDecompress = 5;
    private const byte ColorModeDccDecompress = 6;

    // These modes run color metadata operations; the shader output is not a normal draw.
    public static bool ConsumesColorMetadataOperation(ContextRegisters context)
    {
        var mode = context.ColorControl.Mode;
        return mode is ColorModeEliminateFastClear or ColorModeFmaskDecompress or ColorModeDccDecompress;
    }

    public bool ResolveTopology(UserConfigRegisters userConfig, bool autoDraw, out PrimitiveTopology topology)
    {
        topology = PrimitiveTopology.PointList;
        switch ((GuestPrimitiveType)userConfig.PrimitiveType)
        {
            case GuestPrimitiveType.None:
                return false;
            case GuestPrimitiveType.PointList:
                topology = PrimitiveTopology.PointList;
                break;
            case GuestPrimitiveType.LineList:
                topology = PrimitiveTopology.LineList;
                break;
            case GuestPrimitiveType.LineStrip:
                topology = PrimitiveTopology.LineStrip;
                break;
            case GuestPrimitiveType.TriangleList:
                topology = PrimitiveTopology.TriangleList;
                break;
            case GuestPrimitiveType.TriangleFan:
            case GuestPrimitiveType.Polygon:
                topology = PrimitiveTopology.TriangleFan;
                break;
            case GuestPrimitiveType.TriangleStrip:
                topology = PrimitiveTopology.TriangleStrip;
                break;
            case GuestPrimitiveType.RectangleList:
                topology = PrimitiveTopology.PatchList;
                break;
            case GuestPrimitiveType.RectangleListLegacy:
                if (!autoDraw)
                {
                    throw _host.Fatal($"The primitive type is unknown for an indexed draw: primitiveType={userConfig.PrimitiveType}.");
                }

                topology = _host.SupportsNativeRectangles ? PrimitiveTopology.PatchList : PrimitiveTopology.TriangleStrip;
                break;
            case GuestPrimitiveType.QuadListLegacy:
                topology = PrimitiveTopology.TriangleFan;
                break;
            default:
                throw _host.Fatal($"The primitive type is unknown: primitiveType={userConfig.PrimitiveType}.");
        }

        return true;
    }

    public bool ResolvePrimitiveRestart(RegisterBanks banks, PrimitiveTopology topology, uint indexTypeAndSize)
    {
        var userConfig = banks.UserConfig;
        var control = userConfig.PrimitiveResetControl;
        if ((control & ~0x3u) != 0)
        {
            throw _host.Fatal($"The primitive reset control has unsupported bits: control=0x{control:X8}.");
        }

        if ((control & 0x1) == 0)
        {
            return false;
        }

        switch ((GuestPrimitiveType)userConfig.PrimitiveType)
        {
            case GuestPrimitiveType.LineStrip:
            case GuestPrimitiveType.TriangleFan:
            case GuestPrimitiveType.TriangleStrip:
                break;
            default:
                return false;
        }

        if (topology is not (PrimitiveTopology.LineStrip or PrimitiveTopology.TriangleStrip or PrimitiveTopology.TriangleFan))
        {
            return false;
        }

        var indexMask = (GuestIndexType)indexTypeAndSize switch
        {
            GuestIndexType.Index8 => 0xFFu,
            GuestIndexType.Index16 => 0xFFFFu,
            GuestIndexType.Index32 => 0xFFFF_FFFFu,
            _ => throw _host.Fatal($"The index type and size is unknown: indexTypeAndSize={indexTypeAndSize}."),
        };
        var resetIndex = banks.Context.PrimitiveResetIndex;
        if ((control & 0x2) != 0 && (resetIndex & ~indexMask) != 0)
        {
            return false;
        }

        return true;
    }

    private static bool RequiresMeshExecution(uint stages) =>
        (stages & 0x20u) != 0 || (stages & 0x0200203Fu) == 0x2000u || IsNggExportPrimitiveShader(stages);

    internal static bool IsNggExportPrimitiveShader(uint stages) =>
        (stages & ~(VgtShaderStagesWaveSizeBits | VgtShaderStagesMaxPrimitiveGroupsInWaveMask)) ==
        (VgtShaderStagesPrimitiveGeneration | VgtShaderStagesExportStageReal);

    private const uint TessellationStageBits = 0x7u;

    // Whether the draw's vertex stage is a vertex program of its own: no tessellation, and no mesh stage the guest asks for.
    internal static bool RunsPlainVertexProgram(uint stages) =>
        (stages & TessellationStageBits) == 0 && !RequiresMeshExecution(stages);

    private bool UsesMeshExecution(RegisterBanks banks) =>
        _pipelines.MeshShadersSupported && RequiresMeshExecution(banks.Context.ShaderStages) &&
        banks.Shader.Vertex.ExportAddress != 0 &&
        (banks.Context.ShaderStages & TessellationStageBits) == 0;

    private void ValidateChangedDrawRegisters(RegisterBanks banks)
    {
        var resolution = _drawResolution;
        var contextStamp = banks.ContextStamp;
        var userConfigStamp = banks.Stamp(RegisterStamp.UserConfig);
        if (resolution.ValidatedContextStamp == contextStamp && resolution.ValidatedUserConfigStamp == userConfigStamp)
        {
            return;
        }

        ValidateDrawRegisters(banks);
        resolution.ValidatedContextStamp = contextStamp;
        resolution.ValidatedUserConfigStamp = userConfigStamp;
    }

    private void ResolveShaderPrograms(RegisterBanks banks, ResolvedDraw record, bool indexed = false, bool indirect = false)
    {
        try
        {
            ResolveShaderPrograms(banks, ref record.State, indexed, indirect);
        }
        catch (SerialResolveRequiredException)
        {
            // The record has not reached the sink. The in-order retry rents its own.
            _pool.Return(record);
            throw;
        }
    }

    private void ResolveShaderPrograms(RegisterBanks banks, ref DrawState state, bool indexed, bool indirect)
    {
        if (state.Programs is not null)
        {
            return;
        }

        using var profileScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.DrawProgramResolution);
        Span<ColorComponentMapArray> mappingStorage = stackalloc ColorComponentMapArray[1];
        Span<ColorComponentMap> targetExportMapping = mappingStorage[0];
        targetExportMapping.Fill(ColorComponentMap.Identity);
        foreach (ref readonly var color in DrawState.BoundColors(ref state))
        {
            targetExportMapping[(int)color.Slot] = color.Resolution.ExportMapping;
        }

        if (UsesMeshExecution(banks))
        {
            var userConfig = banks.UserConfig;
            if (indexed && userConfig.PrimitiveType is
                (uint)GuestPrimitiveType.TriangleList or (uint)GuestPrimitiveType.TriangleStrip)
            {
                userConfig = userConfig.Copy();
                userConfig.PrimitiveType = (uint)GuestPrimitiveType.TriangleList;
            }

            var taskLaunch = indirect && MeshTaskLaunch.Launches(indexed);
            state.Programs = _pipelines.GetMeshGraphicsPrograms(banks, userConfig, targetExportMapping, state.PixelActive, state.Depth.HasTarget,
                taskLaunch, taskLaunch && indexed);
            return;
        }

        state.Programs = _pipelines.GetGraphicsPrograms(banks, targetExportMapping, state.PixelActive, state.Depth.HasTarget, state.StartInstanceUserData,
            state.BaseVertexUserData, SampleShadingOf(banks, ref state));
    }

    // The color attachments hold fewer samples than the depth attachment (RenderRecorder.AcquireAttachments sets ColorSamples
    // for the same case): the draw shades once per pixel, so its pixel program must not read the sample id.
    private static DrawSampleShading SampleShadingOf(RegisterBanks banks, ref DrawState state)
    {
        var mixed = HasMixedSamples(ref state);
        var context = banks.Context;
        var rasterSamples = 1u;
        if (state.ColorCount != 0) rasterSamples = Math.Max(rasterSamples, state.Colors[0].Resolution.Samples);
        if (state.Depth.HasTarget) rasterSamples = Math.Max(rasterSamples, state.Depth.Target.Target.Samples);
        // PA_SC_MODE_CNTL_1.PS_ITER_SAMPLE is bit 16; PA_SC_AA_CONFIG.MSAA_NUM_SAMPLES is a log2.
        var aaSamples = 1u << Math.Min((int)context.AntialiasingConfig.SampleCountLog2, 4);
        var readsSampleZero = PixelSampleZero.ReadsSampleZero(aaSamples, rasterSamples, mixed, ((context.ScanModeControl1 >> 16) & 1) != 0);
        var shaderInterface = context.ShaderInterface;
        var sampleZero = PixelSampleZero.Create(readsSampleZero, context.SampleLocations.Locations,
            shaderInterface.PixelInputAddress, shaderInterface.PixelInputEnable, shaderInterface.BarycentricControl);
        if (sampleZero != 0 && SharpEmu.HLE.BranchPathCounters.Enabled)
            SharpEmu.HLE.BranchPathCounters.Add(SharpEmu.HLE.BranchPathCounters.Path.SampleZeroDraws);
        return new DrawSampleShading(mixed, sampleZero);
    }

    private static bool HasMixedSamples(ref DrawState state)
    {
        if (state.ColorCount == 0 || !state.Depth.HasTarget)
        {
            return false;
        }

        var colorSamples = state.Colors[0].Resolution.Samples;
        return colorSamples != 0 && colorSamples < state.Depth.Target.Target.Samples;
    }

    [System.Runtime.CompilerServices.InlineArray(RenderingState.ColorAttachmentCapacity)]
    private struct ColorComponentMapArray
    {
        private ColorComponentMap _element0;
    }

    private static void TraceDrawState(ulong submitId, RegisterBanks banks, in DrawCall draw, in DrawState state)
    {
        if (!RenderTrace.Enabled)
        {
            return;
        }

        var shader = banks.Shader;
        var colorAddress = state.ColorCount != 0 ? state.Colors[0].Resolution.BaseAddress : 0;
        var colorWidth = state.ColorCount != 0 ? state.Colors[0].Resolution.Extent.Width : 0;
        var colorHeight = state.ColorCount != 0 ? state.Colors[0].Resolution.Extent.Height : 0;
        var depth = state.Depth.HasTarget ? state.Depth.Target : default;
        ref readonly var viewport = ref banks.Context.ScreenViewport.Primary;
        var clip = banks.Context.Clip;
        RenderTrace.Write(
            $"DrawState seq={RenderTrace.NextSequence()} submit={submitId} name={draw.Name} export=0x{shader.Vertex.ExportAddress:X16} " +
            $"pixel=0x{shader.Pixel.Address:X16} pixelActive={state.PixelActive} count={draw.Count} instances={draw.InstanceCount} " +
            $"colors={state.ColorCount} color=0x{colorAddress:X10}:{colorWidth}x{colorHeight} targetMask=0x{banks.Context.RenderTargetMask:X8} " +
            $"depth=0x{depth.Target.DepthAddress:X10}:{depth.Target.Width}x{depth.Target.Height}:{(int)depth.Target.Format} " +
            $"depthState={(depth.State.DepthTestEnabled ? 1 : 0)}/{(depth.State.DepthWriteEnabled ? 1 : 0)}/{(int)depth.State.DepthCompare} " +
            $"viewportTransform=0x{banks.Context.ScreenViewport.TransformControl:X8} directXClip={clip.DirectXClipSpace} " +
            $"clipDisabled={clip.ClipDisable} nearClipDisabled={clip.NearZClipDisable} farClipDisabled={clip.FarZClipDisable} " +
            $"zScale={viewport.ZScale:R} zOffset={viewport.ZOffset:R} zBounds={viewport.MinDepth:R}/{viewport.MaxDepth:R} " +
            $"hostDepthRange={viewport.ZOffset - (clip.DirectXClipSpace ? 0f : viewport.ZScale):R}/{viewport.ZScale + viewport.ZOffset:R}");
    }
}
