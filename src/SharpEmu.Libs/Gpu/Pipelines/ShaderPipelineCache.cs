// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.InteropServices;
using SharpEmu.HLE;
using SharpEmu.HLE.Diagnostics;
using SharpEmu.Libs.Gpu.GpuCommands.Registers;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.Libs.VideoOut;
using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Resources;
using Silk.NET.Vulkan;

namespace SharpEmu.Libs.Gpu.Pipelines;

// The pipeline provider behind the executor: programs by identity, pipelines by their full static state.
internal sealed partial class ShaderPipelineCache : IShaderPipelineProvider
{
    internal bool SupportsParallelResolution => _registry.SupportsParallelResolution;
    internal long? KnownFrontendImageVersion => _registry.FrontendImageVersion;
    internal long FrontendImageVersion => KnownFrontendImageVersion ?? 0;

    private const uint VertexUserDataBase = 8;
    private const uint MaxPixelInputs = 32;
    private const uint MaxViewportDimension = 16384;

    private readonly CpuContext _context;
    private readonly IShaderPipelineHost _host;
    private readonly ShaderHeaderRegistry _registry;
    private readonly ShaderProgramCache _programs;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<GraphicsPipelineKey, PipelineHandle> _graphicsPipelines = new();
    // The pipelines the host is still compiling (IShaderPipelineHost.TryCreateGraphicsPipeline), each with the key and the
    // description that started its compile; under _pipelineGate.
    private readonly Dictionary<GraphicsPipelineKey, (GraphicsPipelineKey Key, GraphicsPipelineDescription Description)> _pendingGraphicsPipelines = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<ComputePipelineKey, PipelineHandle> _computePipelines = new();
    private readonly Dictionary<Gen5ShaderProgram, bool> _rayTracingComputePrograms = new();
    private readonly object _pipelineGate = new();
    private readonly bool _strictShaders = Environment.GetEnvironmentVariable("SHARPEMU_STRICT_COMPUTE") != "0";
    private readonly bool _skipRayTracing = Environment.GetEnvironmentVariable("SHARPEMU_SKIP_RT") == "1";
    private readonly HashSet<(ShaderStage Stage, ulong Hash, uint CodeSize)> _reportedShaderSkips = [];
    private readonly HashSet<(uint Stages, uint PrimitiveType, uint MaxOutput, uint MaxVerticesOut)> _reportedMeshSkips = [];
    [ThreadStatic]
    private static uint[]? _vertexTableScratch;

    public ShaderPipelineCache(CpuContext context, IShaderPipelineHost host, IGuestGpuBackend compiler, ShaderHeaderRegistry registry)
    {
        _context = context;
        _host = host;
        _registry = registry;
        _programs = new ShaderProgramCache(context, compiler, host) { DeferLinking = true };
        if (host.TranslatesComputeOnCompiler)
            _programs.ComputeTranslationFailed = (source, error) =>
            {
                if (_strictShaders) throw SubmissionScheduler.Fatal(error);
                ReportShaderSkip(source, error);
            };
        _programs.TryComputePipeline = (program, stage, input) =>
        {
            input.Stage = stage;
            return TryCreateComputePipeline(input, program, out _);
        };
        _programs.SmallModuleCompile = SmallModuleCompile;
    }

    public ShaderProgramCache Programs => _programs;

    public bool MeshShadersSupported => _host.MeshShadersSupported;
    public bool SupportsPositionClipState(ClipControlRegisters clip, uint primitiveType) =>
        _host.ClipDistanceEnabled && _registry.Frontend?.SupportsPositionClipState(clip, primitiveType) == true;

    public int GraphicsPipelineCount => _graphicsPipelines.Count;

    public int ComputePipelineCount => _computePipelines.Count;

    // The user data of one stage: the count from its resource register, else the registers the guest wrote.
    private static ReadOnlySpan<uint> UserData(UserScalarRegisters registers, uint declaredCount, bool probeWrittenRegisters, ulong shaderAddress, string label)
    {
        var count = declaredCount;
        if (count == 0 && probeWrittenRegisters)
        {
            count = registers.Count;
        }

        if (count > UserScalarRegisters.Capacity)
        {
            throw SubmissionScheduler.Fatal($"The shader declares more user registers than the bank holds: label={label} shader=0x{shaderAddress:X16} count={count}.");
        }

        return registers.ValueSpan((int)count);
    }

    private uint[] KeptUserData(KeptUserData kept, ulong userDataStamp, ulong programsStamp, UserScalarRegisters registers, uint declaredCount,
        ulong shaderAddress, string label)
    {
        bool frontend = _registry.HasFrontend;
        if (!frontend && kept.Words is { } words && kept.UserDataStamp == userDataStamp && kept.ProgramsStamp == programsStamp)
        {
            return words;
        }

        var current = UserData(registers, declaredCount, probeWrittenRegisters: true, shaderAddress, label);
        if (kept.Words is null || !current.SequenceEqual(kept.Words))
        {
            kept.Words = current.ToArray();
        }

        kept.UserDataStamp = userDataStamp;
        kept.ProgramsStamp = programsStamp;
        return kept.Words;
    }

    private ShaderSource PrepareSource(ulong codeAddress, ShaderStage stage, string label, uint[] userData, uint userDataBase, out ShaderHeaderEntry header,
        ulong geometryPointer = 0, bool allowRawCode = false, uint rawScratchDwords = 0)
    {
        using var profileScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.ProgramSourceRead);
        header = _registry.RequireEntry(codeAddress, label, userData, allowRawCode, rawScratchDwords);
        return SourceOf(header, IdentityOf(header, codeAddress, label), stage, userData, userDataBase, geometryPointer);
    }

    private static uint RawScratchDwords(bool scratchEnable, uint scratchRingSize) =>
        scratchEnable ? ((scratchRingSize >> 12) & 0x1FFFu) * 256u / 32u : 0u;

    private static bool RawScratchKnown(bool scratchEnable, uint scratchRingSize) =>
        !scratchEnable || RawScratchDwords(true, scratchRingSize) != 0;

    internal static ShaderSource SourceOf(ShaderHeaderEntry header, ulong hash, ShaderStage stage, uint[] userData, uint userDataBase, ulong geometryPointer)
    {
        if (header.Shader.Frontend is { } frontend && userDataBase == VertexUserDataBase)
            userDataBase = frontend.VertexUserDataBase;
        if (stage == ShaderStage.Mesh && header.Shader.IsFused)
        {
            if (Volatile.Read(ref header.LastSource) is { Stage: ShaderStage.Mesh } mesh &&
                mesh.Hash == hash && mesh.UserDataBase == 0 && mesh.UserData.Length == VertexUserDataBase + userData.Length &&
                mesh.UserData[0] == (uint)geometryPointer && mesh.UserData[1] == (uint)(geometryPointer >> 32) &&
                mesh.UserData.AsSpan(2, (int)VertexUserDataBase - 2).IndexOfAnyExcept(0u) == -1 &&
                userData.AsSpan().SequenceEqual(mesh.UserData.AsSpan((int)VertexUserDataBase)))
                return mesh;
            var withPointer = new uint[VertexUserDataBase + userData.Length];
            userData.CopyTo(withPointer.AsSpan((int)VertexUserDataBase));
            withPointer[0] = (uint)geometryPointer;
            withPointer[1] = (uint)(geometryPointer >> 32);
            var meshSource = new ShaderSource(header.Shader, hash, withPointer, 0, stage);
            Volatile.Write(ref header.LastSource, meshSource);
            return meshSource;
        }

        if (Volatile.Read(ref header.LastSource) is { } previous && previous.Stage == stage &&
            previous.Hash == hash && previous.UserDataBase == userDataBase && ReferenceEquals(previous.UserData, userData))
            return previous;
        var source = new ShaderSource(header.Shader, hash, userData, userDataBase, stage);
        Volatile.Write(ref header.LastSource, source);
        return source;
    }

    // The header a pair found last stays its header while no shader was registered since.
    private ShaderSource PrepareSource(ulong codeAddress, ShaderStage stage, string label, uint[] userData, uint userDataBase, ref ShaderHeaderEntry? cached,
        out ShaderHeaderEntry header, ulong geometryPointer = 0, bool allowRawCode = false, uint rawScratchDwords = 0)
    {
        if (_registry.HasFrontend || cached is not { RawCode: null } known || known.Registrations != ShaderHeaderRegistry.Registrations)
        {
            var source = PrepareSource(codeAddress, stage, label, userData, userDataBase, out header, geometryPointer, allowRawCode, rawScratchDwords);
            cached = header;
            return source;
        }

        using var profileScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.ProgramSourceRead);
        header = known;
        return SourceOf(header, IdentityOf(header, codeAddress, label), stage, userData, userDataBase, geometryPointer);
    }

    private const int IdentityRecheckPeriod = 64;
    private static readonly ThreadCounter _identityMemoHits = new();

    internal ulong IdentityOf(ShaderHeaderEntry header, ulong codeAddress, string label)
    {
        if (header.RawCode is not null)
            return header.IdentityHash;
        if (header.Shader.Frontend is { } frontend)
            return ShaderIdentity.ComputeContent(_context.Memory, header.CodeRanges, label) ^ frontend.CacheDomain;
        var uses = header.IdentityUses;
        if (uses > 0 && uses % IdentityRecheckPeriod != 0)
        {
            header.IdentityUses = uses + 1;
            _identityMemoHits.Increment();
            return header.IdentityHash;
        }

        var hash = ShaderIdentity.Compute(_context.Memory, codeAddress, header.CodeRanges, label);
        header.IdentityHash = hash;
        header.IdentityUses = uses + 1;
        return hash;
    }

    public static string TakeFastPathReport() =>
        FormattableString.Invariant($"[PERF][FAST_PATHS] zero_group_skips={Interlocked.Exchange(ref Rendering.RenderExecutor.ZeroGroupSkips, 0)} shader_hash_memo={_identityMemoHits.Take()} ") +
        FormattableString.Invariant($"stream_cleaned={Interlocked.Exchange(ref Buffers.GuestBufferCache.StreamCleaned, 0)} stream_uses={Interlocked.Exchange(ref Buffers.GuestBufferCache.StreamUses, 0)} ") +
        FormattableString.Invariant($"times_on_gpu={Interlocked.Exchange(ref Vulkan.EndOfPipeClock.TimesStored, 0)} stores_in_stream={Interlocked.Exchange(ref Buffers.GuestBufferCache.StoresInStream, 0)} overlaid_reads={Interlocked.Exchange(ref Buffers.GuestBufferCache.OverlaidReads, 0)} ") +
        Buffers.GuestBufferCache.TakeObtainMemoReport();

    // Whether the code of a draw's programs alone shows that neither stores to guest memory, without a plan of either. False too
    // where only their resolve can tell: a tessellated draw, a shader the guest did not register, a call into another one.
    internal bool CodeStoresNothing(RegisterBanks banks, bool pixelActive) =>
        !IsMergedTessellationMask(banks.Context.ShaderStages) &&
        CodeStoresNothing(banks.Shader.Vertex.ExportAddress, ShaderStage.Vertex, "vertex") &&
        (!pixelActive || CodeStoresNothing(banks.Shader.Pixel.Address, ShaderStage.Pixel, "pixel"));

    private bool CodeStoresNothing(ulong codeAddress, ShaderStage stage, string label)
    {
        if (codeAddress == 0 || !_registry.IsRegistered(codeAddress)) return false;
        var header = _registry.RequireEntry(codeAddress, label);
        var program = _programs.Decode(new ShaderSource(header.Shader, IdentityOf(header, codeAddress, label), [], 0, stage));
        return !(bool)CodeStores.GetValue(program, static program => program.Instructions.Any(MayStore));
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Gen5ShaderProgram, object> CodeStores = new();

    private static bool MayStore(Gen5ShaderInstruction instruction) =>
        instruction.Opcode.Contains("Store", StringComparison.Ordinal) || instruction.Opcode.Contains("Atomic", StringComparison.Ordinal) ||
        instruction.Opcode == "SSwappcB64" || instruction.Control is Gen5DataShareControl { Gds: true };

    private uint[]? InputSemantics(ShaderHeaderEntry header)
    {
        if (!header.InputSemanticsRead)
        {
            header.InputSemanticsRead = true;
            header.InputSemantics = ReadInputSemantics(header.Shader);
        }

        return header.InputSemantics;
    }

    private uint[]? ReadInputSemantics(RegisteredShader shader)
    {
        var count = (int)Math.Min(shader.InputSemanticsCount, (uint)PixelInputInfo.InterpolatorCount);
        return count == 0 ? [] : count <= shader.InputSemantics.Length ? shader.InputSemantics.AsSpan(0, count).ToArray() : null;
    }

    public GraphicsPrograms GetGraphicsPrograms(
        RegisterBanks banks,
        ReadOnlySpan<ColorComponentMap> targetExportMapping,
        bool pixelActive,
        bool depthBound) =>
        GetGraphicsProgramsCore(banks, targetExportMapping, pixelActive, depthBound, -1, -1);

    public GraphicsPrograms GetGraphicsPrograms(
        RegisterBanks banks,
        ReadOnlySpan<ColorComponentMap> targetExportMapping,
        bool pixelActive,
        bool depthBound,
        int startInstanceUserData,
        int baseVertexUserData = -1) =>
        GetGraphicsProgramsCore(banks, targetExportMapping, pixelActive, depthBound, startInstanceUserData, baseVertexUserData);

    // sampleShading: how the draw's pixel program reads its sample inputs (DrawSampleShading).
    public GraphicsPrograms GetGraphicsPrograms(
        RegisterBanks banks,
        ReadOnlySpan<ColorComponentMap> targetExportMapping,
        bool pixelActive,
        bool depthBound,
        int startInstanceUserData,
        int baseVertexUserData,
        DrawSampleShading sampleShading) =>
        GetGraphicsProgramsCore(banks, targetExportMapping, pixelActive, depthBound, startInstanceUserData, baseVertexUserData, sampleShading);

    public GraphicsPrograms GetMeshGraphicsPrograms(
        RegisterBanks banks,
        UserConfigRegisters userConfig,
        ReadOnlySpan<ColorComponentMap> targetExportMapping,
        bool pixelActive,
        bool depthBound) =>
        GetMeshGraphicsPrograms(banks, userConfig, targetExportMapping, pixelActive, depthBound, taskLaunch: false);

    // taskLaunch: an indirect draw launched by the task stage (MeshTaskLaunch).
    public GraphicsPrograms GetMeshGraphicsPrograms(
        RegisterBanks banks,
        UserConfigRegisters userConfig,
        ReadOnlySpan<ColorComponentMap> targetExportMapping,
        bool pixelActive,
        bool depthBound,
        bool taskLaunch,
        bool taskIndexed = false)
    {
        var vertex = banks.Shader.Vertex;
        var context = banks.Context;
        var shaderInterface = context.ShaderInterface;
        var mesh = PrepareMeshInput(vertex, shaderInterface, context, userConfig, taskLaunch, taskIndexed);
        if (MeshDrawTrace.Active)
        {
            var group = userConfig.GeometryEngineControl;
            MeshDrawTrace.Write("plan", $"accepted={mesh is not null} primitive={userConfig.PrimitiveType} outputPrimitive={shaderInterface.GeometryOutputPrimitiveType} maxOutput={shaderInterface.MaxOutputPerSubgroup} maxVerticesOut={shaderInterface.GeometryMaxVerticesOut} group={group.PrimitiveGroupSize}/{group.VertexGroupSize} lds={vertex.GeometryResource2.LocalDataShareSize * 128} configuration={mesh}");
        }
        if (mesh is null)
        {
            var key = (context.ShaderStages, userConfig.PrimitiveType,
                shaderInterface.MaxOutputPerSubgroup, shaderInterface.GeometryMaxVerticesOut);
            lock (_reportedMeshSkips)
            {
                if (_reportedMeshSkips.Add(key))
                {
                    var group = userConfig.GeometryEngineControl;
                    Console.Error.WriteLine($"[GPU][WARN][DRAW_SKIPPED] The mesh draw has an unsupported configuration: " +
                        $"shader=0x{vertex.ExportAddress:X16} primitive={userConfig.PrimitiveType} " +
                        $"outputPrimitive={shaderInterface.GeometryOutputPrimitiveType} " +
                        $"maxOutput={shaderInterface.MaxOutputPerSubgroup} " +
                        $"maxVerticesOut={shaderInterface.GeometryMaxVerticesOut} " +
                        $"group={group.PrimitiveGroupSize}/{group.VertexGroupSize} " +
                        $"ldsDwords={(uint)vertex.GeometryResource2.LocalDataShareSize * 128}.");
                }
            }
            return new GraphicsPrograms { Available = false };
        }

        return ResolveGraphicsPrograms(banks, targetExportMapping, pixelActive, depthBound, -1, -1,
            banks.Stamp(RegisterStamp.ShaderPrograms), banks.Stamp(RegisterStamp.VertexUserData), banks.Stamp(RegisterStamp.PixelUserData),
            banks.Stamp(RegisterStamp.ColorTargets, RegisterStamp.ShaderInterface), null, mesh);
    }

    [ThreadStatic]
    private static KeptUserData? _vertexUserData;
    [ThreadStatic]
    private static KeptVertexInput? _vertexInput;
    [ThreadStatic]
    private static KeptGraphicsPrograms? _keptGraphics;
    [ThreadStatic]
    private static Dictionary<(ulong Vertex, ulong Pixel), GraphicsPair>? _pairs;
    private const int MaxPairs = 4096;
    private static readonly ThreadCounter _pairEntryHits = new();
    private static readonly ThreadCounter _pairEntryMisses = new();

    public static string TakePairReport() => FormattableString.Invariant(
        $"pair_entry_hits={_pairEntryHits.Take()} pair_entry_misses={_pairEntryMisses.Take()}");

    private static GraphicsPair PairOf(ulong vertex, ulong pixel)
    {
        var pairs = _pairs ??= new Dictionary<(ulong Vertex, ulong Pixel), GraphicsPair>();
        if (pairs.TryGetValue((vertex, pixel), out var pair))
        {
            return pair;
        }

        if (pairs.Count >= MaxPairs)
        {
            pairs.Clear();
        }

        pair = new GraphicsPair();
        pairs.Add((vertex, pixel), pair);
        return pair;
    }
    [ThreadStatic]
    private static Dictionary<ulong, List<KeptComputeProgram>>? _keptComputes;
    private const int KeptComputesPerShader = 4;

    private static readonly ThreadCounter _graphicsKept = new();
    private static readonly ThreadCounter _graphicsResolved = new();
    private static readonly ThreadCounter _computeKept = new();
    private static readonly ThreadCounter _computeRebound = new();
    private static readonly ThreadCounter _computeResolved = new();

    public static string TakeKeptProgramsReport() =>
        FormattableString.Invariant($"[PERF][KEPT_PROGRAMS] graphics_kept={_graphicsKept.Take()} graphics_resolved={_graphicsResolved.Take()} ") +
        FormattableString.Invariant($"compute_kept={_computeKept.Take()} compute_rebound={_computeRebound.Take()} compute_resolved={_computeResolved.Take()}");


    private bool TryKeepGraphicsPrograms(RegisterBanks banks, KeptGraphicsPrograms kept, ulong programsStamp, ulong vertexUserDataStamp, ulong pixelUserDataStamp, ulong interfaceStamp,
        ReadOnlySpan<ColorComponentMap> targetExportMapping, bool pixelActive, bool depthBound, int startInstanceUserData, int baseVertexUserData,
        DrawSampleShading sampleShading, out GraphicsPrograms programs)
    {
        programs = null!;
        if (_registry.HasFrontend)
            return false;
        if (kept.Programs is not { } previous || kept.ProgramsStamp != programsStamp || kept.VertexUserDataStamp != vertexUserDataStamp ||
            kept.PixelUserDataStamp != pixelUserDataStamp || kept.InterfaceStamp != interfaceStamp || kept.PixelActive != pixelActive ||
            previous.PixelInput.QuadDrop != banks.Context.QuadDrop ||
            kept.DepthBound != depthBound || kept.SampleShading != sampleShading || kept.StartInstanceUserData != startInstanceUserData || kept.BaseVertexUserData != baseVertexUserData ||
            kept.Registrations != ShaderHeaderRegistry.Registrations || kept.ExportMappingCount != targetExportMapping.Length ||
            !targetExportMapping.SequenceEqual(kept.ExportMapping.AsSpan(0, kept.ExportMappingCount)))
        {
            return false;
        }

        if ((kept.PipelineStateStamp != 0 && kept.PipelineStateStamp != banks.Stamp(RegisterStamp.PipelineState)) ||
            (pixelActive && kept.OutputBlend != PixelOutputBlend(banks.Context)) ||
            (previous.VertexInput.ClipSpace.Enabled && !SameClipViewport(previous.VertexInput.ClipSpace, in banks.Context.ScreenViewport.Primary)))
        {
            return false;
        }

        var keptInput = _vertexInput;
        if (keptInput?.Header?.VertexTables is { } tables && _vertexUserData?.Words is { } words && !SameVertexTables(keptInput, tables, words))
        {
            return false;
        }

        if (!_programs.Revalidate(previous.VertexInput.Stage) || (pixelActive && !_programs.Revalidate(previous.PixelInput.Stage)))
        {
            return false;
        }

        programs = previous;
        return true;
    }

    private static bool SameClipViewport(in ClipSpaceTransform clipSpace, in ViewportRegisters viewport) =>
        BitConverter.SingleToInt32Bits(clipSpace.ScaleX) == BitConverter.SingleToInt32Bits(viewport.XScale) &&
        BitConverter.SingleToInt32Bits(clipSpace.ScaleY) == BitConverter.SingleToInt32Bits(viewport.YScale) &&
        BitConverter.SingleToInt32Bits(clipSpace.OffsetX) == BitConverter.SingleToInt32Bits(viewport.XOffset) &&
        BitConverter.SingleToInt32Bits(clipSpace.OffsetY) == BitConverter.SingleToInt32Bits(viewport.YOffset);

    private static void KeepGraphicsPrograms(KeptGraphicsPrograms kept, GraphicsPrograms programs, ulong programsStamp, ulong vertexUserDataStamp,
        ulong pixelUserDataStamp, ulong interfaceStamp, ulong pipelineStateStamp, uint outputBlend, ReadOnlySpan<ColorComponentMap> targetExportMapping, bool pixelActive,
        bool depthBound, int startInstanceUserData, int baseVertexUserData, long registrations)
    {
        kept.Programs = programs.Available ? programs : null;
        kept.StartInstanceUserData = startInstanceUserData;
        kept.BaseVertexUserData = baseVertexUserData;
        kept.ProgramsStamp = programsStamp;
        kept.VertexUserDataStamp = vertexUserDataStamp;
        kept.PixelUserDataStamp = pixelUserDataStamp;
        kept.InterfaceStamp = interfaceStamp;
        kept.PipelineStateStamp = pipelineStateStamp;
        kept.OutputBlend = outputBlend;
        kept.PixelActive = pixelActive;
        kept.DepthBound = depthBound;
        kept.Registrations = registrations;
        kept.ExportMappingCount = targetExportMapping.Length;
        targetExportMapping.CopyTo(kept.ExportMapping);
    }

    private GraphicsPrograms GetGraphicsProgramsCore(
        RegisterBanks banks,
        ReadOnlySpan<ColorComponentMap> targetExportMapping,
        bool pixelActive,
        bool depthBound,
        int startInstanceUserData,
        int baseVertexUserData,
        DrawSampleShading sampleShading = default)
    {
        var programsStamp = banks.Stamp(RegisterStamp.ShaderPrograms);
        var vertexUserDataStamp = banks.Stamp(RegisterStamp.VertexUserData);
        var pixelUserDataStamp = banks.Stamp(RegisterStamp.PixelUserData);
        var interfaceStamp = banks.Stamp(RegisterStamp.ColorTargets, RegisterStamp.ShaderInterface);
        var keptGraphics = _keptGraphics ??= new KeptGraphicsPrograms();
        if (TryKeepGraphicsPrograms(banks, keptGraphics, programsStamp, vertexUserDataStamp, pixelUserDataStamp, interfaceStamp, targetExportMapping, pixelActive, depthBound, startInstanceUserData,
            baseVertexUserData, sampleShading, out var keptPrograms))
        {
            _graphicsKept.Increment();
            return keptPrograms;
        }

        return ResolveGraphicsPrograms(banks, targetExportMapping, pixelActive, depthBound, startInstanceUserData, baseVertexUserData,
            programsStamp, vertexUserDataStamp, pixelUserDataStamp, interfaceStamp, keptGraphics, null, sampleShading);
    }

    private GraphicsPrograms ResolveGraphicsPrograms(
        RegisterBanks banks,
        ReadOnlySpan<ColorComponentMap> targetExportMapping,
        bool pixelActive,
        bool depthBound,
        int startInstanceUserData,
        int baseVertexUserData,
        ulong programsStamp,
        ulong vertexUserDataStamp,
        ulong pixelUserDataStamp,
        ulong interfaceStamp,
        KeptGraphicsPrograms? keptGraphics,
        MeshDrawConfiguration? mesh,
        DrawSampleShading sampleShading = default)
    {
        using var profileScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.ProgramPreparation);
        var vertex = banks.Shader.Vertex;
        var pixel = banks.Shader.Pixel;
        var context = banks.Context;
        var shaderInterface = context.ShaderInterface;
        _graphicsResolved.Increment();
        if (keptGraphics is not null)
        {
            keptGraphics.Programs = null;
        }

        var tessellated = mesh is null && IsMergedTessellationMask(context.ShaderStages);
        Gen5TessellationInfo? tessellation = null;
        if (tessellated)
        {
            if (!Gen5TessellationInfo.TryDecode(shaderInterface.TessellationFactorParameter, out var configuration, out var tessellationError))
                throw SubmissionScheduler.Fatal(tessellationError);
            tessellation = configuration;
        }
        var vertexLabel = tessellated ? "domain" : mesh is null ? "vertex" : "mesh";
        // A pixel program that drops pixels keeps its own entries beside the plain one's.
        var pair = PairOf(vertex.ExportAddress, (pixelActive ? pixel.Address : 0) | (ulong)context.QuadDrop << 56);
        var vertexUserData = KeptUserData(_vertexUserData = pair.VertexUserData, vertexUserDataStamp, programsStamp,
            vertex.GeometryUserScalars, vertex.GeometryResource2.UserScalarCount, vertex.ExportAddress, vertexLabel);
        var vertexSource = PrepareSource(vertex.ExportAddress, tessellated ? ShaderStage.TessellationEvaluation : mesh is null ? ShaderStage.Vertex : ShaderStage.Mesh, vertexLabel, vertexUserData,
            VertexUserDataBase, ref pair.VertexHeader, out var vertexHeader, vertex.GeometryUserDataAddress,
            allowRawCode: !tessellated && RawScratchKnown(vertex.GeometryResource2.ScratchEnable, shaderInterface.ScratchRingSize) &&
                (mesh is null || RenderExecutor.IsNggExportPrimitiveShader(context.ShaderStages)),
            rawScratchDwords: RawScratchDwords(vertex.GeometryResource2.ScratchEnable, shaderInterface.ScratchRingSize));
        var clipPlanes = vertexSource.Registered.Frontend?.PositionClipPlanes(context);
        var clipPlaneCount = (uint)(clipPlanes?.Length ?? 0);
        if (clipPlaneCount != 0 && mesh is not null)
            throw SubmissionScheduler.Fatal("Fixed-function user clip planes are not supported on mesh draws.");
        if (mesh is { Geometry.TaskLaunched: true } && !MeshTaskPayloadFits(mesh.Geometry, vertexSource))
            mesh = mesh with { Geometry = mesh.Geometry with { TaskLaunched = false, TaskIndexed = false } };
        var vertexMode = new ShaderFloatMode(vertex.GeometryResource1.IeeeMode, vertex.GeometryResource1.FloatMode);
        bool borrowedVertex = false, borrowedPixel = false;
        var vertexInfo = tessellated ? new VertexInputInfo { PositionExportControl = shaderInterface.VertexOutputControl }
            : mesh is null
            ? PrepareVertexInput(vertexSource, vertexHeader, shaderInterface, context, _vertexInput = pair.VertexInput, startInstanceUserData,
                baseVertexUserData, vertexMode, out borrowedVertex)
            : new VertexInputInfo();
        if (!borrowedVertex) vertexInfo.FloatMode = vertexMode;
        ShaderSource? pixelSource = null;
        PixelInputInfo? pixelInfo = null;
        Gen5PixelOutputBinding[] pixelOutputs = [];
        var dropUnwritten = false;
        var attributeCount = 0u;
        if (pixelActive)
        {
            var pixelUserData = KeptUserData(pair.PixelUserData, pixelUserDataStamp, programsStamp,
                pixel.UserScalars, pixel.Resource2.UserScalarCount, pixel.Address, "pixel");
            pixelSource = PrepareSource(pixel.Address, ShaderStage.Pixel, "pixel", pixelUserData, userDataBase: 0, ref pair.PixelHeader, out var pixelHeader,
                allowRawCode: RawScratchKnown(pixel.Resource2.ScratchEnable, shaderInterface.ScratchRingSize),
                rawScratchDwords: RawScratchDwords(pixel.Resource2.ScratchEnable, shaderInterface.ScratchRingSize));
            if (RenderTrace.Enabled)
                RenderTrace.Write($"PixelDrawState shader=0x{pixelSource.Address:X16} hash=0x{pixelSource.Hash:X16} " +
                    $"user_data=[{string.Join(",", pixelSource.UserData.Select(word => $"{word:X8}"))}]");
            using var pixelProfile = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.PixelInputResolution);
            var pixelMode = new ShaderFloatMode(pixel.Resource1.IeeeMode, pixel.Resource1.FloatMode);
            pixelInfo = PreparePixelInput(banks, pixelSource, pixelHeader, targetExportMapping, depthBound, pair.PixelInput,
                out pixelOutputs, out attributeCount, out dropUnwritten, pixelMode, out borrowedPixel);
            if (!borrowedPixel) pixelInfo.FloatMode = pixelMode;
        }
        else if (context.QuadDrop != QuadDrop.None)
        {
            pixelSource = ShaderProgramCache.EmptyPixel;
            pixelInfo = pair.PixelInput.Info ??= new PixelInputInfo { QuadDrop = context.QuadDrop };
            borrowedPixel = true;
        }

        ShaderProgram vertexProgram;
        ShaderProgram pixelProgramHandle = default;
        ShaderStageResources vertexStage;
        ShaderStageResources pixelStage = default;
        profileScope.SwitchPhase(RenderPhaseProfile.Phase.ProgramPreparation);
        var pushDataCursor = 0u;
        if (pixelSource is not null)
        {
            var provokingVertexLast = _context.TargetGeneration == Generation.Gen5 && context.RasterMode.ProvokingVertexLast;
            var pixelOptions = pixelActive
                ? pair.PixelInput.OptionsFor(pixelInfo!, pixelOutputs, shaderInterface, borrowedPixel, sampleShading, provokingVertexLast)
                : pair.PixelInput.CompileOptions ??= new StageCompileOptions { PixelInfo = pixelInfo };
            if (!TryPreparePairProgram(pixelSource, pixelOptions, pair.Pixel, pair.PixelInput.Info, 0, ref pushDataCursor, out pixelProgramHandle, out pixelStage))
                return new GraphicsPrograms { Available = false };
        }

        if (!TryPreparePairProgram(
            vertexSource,
            mesh is null
                ? pair.VertexInput.OptionsFor(vertexInfo, (int)attributeCount, tessellation, borrowedVertex,
                    pixelSource is null ? 0u : pair.PixelInput.PackedParameterMask, clipPlaneCount)
                : new StageCompileOptions
                {
                    MeshInfo = mesh, RequiredVertexOutputCount = (int)attributeCount,
                    MeshOutputLocationMask = pixelSource is null ? 0u : pixelStage.Program?.InputLocationMask,
                    PackedParameterMask = pixelSource is null ? 0u : pair.PixelInput.PackedParameterMask,
                },
            pair.Vertex,
            mesh is not null ? null : tessellated ? vertexInfo : pair.VertexInput.Info,
            (int)attributeCount,
            ref pushDataCursor,
            out vertexProgram,
            out vertexStage))
            return new GraphicsPrograms { Available = false };

        // Workers can refuse either stage. Only a successful draw needs writable wrappers.
        if (clipPlanes is not null) vertexStage = vertexStage with { PositionClipPlanes = clipPlanes };
        if (borrowedVertex) vertexInfo = vertexInfo.CopyWithStage(in vertexStage);
        else vertexInfo.Stage = vertexStage;
        if (pixelInfo is not null)
        {
            if (borrowedPixel) pixelInfo = pixelInfo.CopyWithStage(in pixelStage);
            else pixelInfo.Stage = pixelStage;
        }

        TessellationDrawPrograms? tessellationPrograms = null;
        if (tessellated)
        {
            // Outside the gate, as the other stages: reading the hull's words can wait for the render thread, which takes the gate
            // to create a pipeline.
            tessellationPrograms = PrepareTessellationHull(vertex, shaderInterface, tessellation!.Value);
            (ShaderProgram Vertex, ShaderProgram Control) bridge;
            lock (_pipelineGate)
            {
                bridge = _programs.GetTessellationBridge(vertexStage.Program!.Bindings!, tessellation.Value.Domain);
            }

            vertexInfo = new VertexInputInfo
            {
                PositionExportControl = vertexInfo.PositionExportControl,
                FloatMode = vertexInfo.FloatMode,
                Stage = vertexStage,
                Tessellation = new(bridge.Control, vertexProgram, tessellationPrograms.HullConfiguration.InputControlPoints),
            };
            vertexProgram = bridge.Vertex;
        }

        SolidColorClear? solidClear = null;
        var disableBlending = false;
        var blendDependent = false;
        if (mesh is null && !tessellated && clipPlaneCount == 0 && pixelActive && vertexInfo.Attributes.Length == 0 && HasNoImagesOrBuffers(vertexStage) && HasNoImagesOrBuffers(pixelStage))
        {
            var vertexProgramWords = _programs.Decode(vertexSource);
            var pixelProgramWords = _programs.Decode(pixelSource!);
            // Under alpha to mask the exported alpha decides the coverage, which a clear would ignore, as it would the quad's.
            if (!shaderInterface.AlphaToMask && context.QuadDrop == QuadDrop.None &&
                IsProceduralFullscreenClearPair(vertexProgramWords, vertexInfo, vertexStage, pixelProgramWords, pixelStage))
            {
                var color = DecodeSolidClearColor(pixelStage.Resources.UserData);
                solidClear = new SolidColorClear(color.Red, color.Green, color.Blue, color.Alpha);
            }
            else
            {
                blendDependent = true;
                disableBlending = IsTransparentPremultipliedFill(context, pixelOutputs, vertexInfo, vertexStage, pixelStage);
            }
        }

        var programs = new GraphicsPrograms(vertexInfo, pixelInfo ?? new PixelInputInfo())
        {
            Vertex = vertexProgram,
            Tessellation = tessellationPrograms,
            Pixel = pixelProgramHandle,
            MeshInput = mesh,
            SolidClear = solidClear,
            DisableBlending = disableBlending,
            DropUnwrittenColorTargets = dropUnwritten,
            PositionStream = mesh is null ? FindPositionStream(vertexInfo) : null,
        };
        // A program with shader calls reads its call tables at every draw: its call records, targets and ready fallback can
        // change while its registers and resources stay the same.
        if (keptGraphics is not null && !vertexSource.Registered.IsRawProgram && pixelSource?.Registered.IsRawProgram != true &&
            pair.Vertex.Entry is not { HasShaderCalls: true } &&
            (pixelSource is null || pair.Pixel.Entry is not { HasShaderCalls: true }))
        {
            KeepGraphicsPrograms(keptGraphics, programs, programsStamp, vertexUserDataStamp, pixelUserDataStamp, interfaceStamp,
                blendDependent ? banks.Stamp(RegisterStamp.PipelineState) : 0, pixelActive ? PixelOutputBlend(context) : 0, targetExportMapping, pixelActive,
                depthBound, startInstanceUserData, baseVertexUserData, ShaderHeaderRegistry.Registrations);
            keptGraphics.SampleShading = sampleShading;
        }

        return programs;
    }

    private bool MeshTaskPayloadFits(GuestGeometryConfiguration geometry, ShaderSource source)
    {
        var payloadBytes = geometry.TaskIndexed ? 32u : 16u;
        var limit = _host.MeshLimits.MaxPayloadAndSharedMemoryBytes;
        // At most the packed layer/viewport word needs staging (AuxiliaryPositionOutputs.SharedWordsPerVertex).
        var words = geometry.PositionExportControl == 0 ? 0u : 1u;
        uint SharedBytes(uint perVertex) => MeshDrawPlanner.SharedMemoryBytes(
            geometry.LocalDataShareDwords, geometry.OutputVertexCapacity, perVertex);
        if (SharedBytes(words) + payloadBytes <= limit) return true;
        if (words == 0) return false;
        var outputs = SharpEmu.ShaderCompiler.Vulkan.Gen5SpirvTranslator.ScanAuxPositionOutputs(
            _programs.Decode(source), geometry.PositionExportControl);
        return SharedBytes(outputs.SharedWordsPerVertex) + payloadBytes <= limit;
    }

    private MeshDrawConfiguration? PrepareMeshInput(VertexStageRegisters vertex,
        ShaderInterfaceRegisters shaderInterface, ContextRegisters context,
        UserConfigRegisters userConfig, bool taskLaunch = false, bool taskIndexed = false)
    {
        var planned = MeshDrawPlanner.Create(vertex, shaderInterface, context, userConfig,
            _host.MeshLimits, _host.MeshSubgroupSize);
        if (planned is not { } configuration) return null;
        var registered = _registry.RequireEntry(vertex.ExportAddress, "mesh",
            allowRawCode: RawScratchKnown(vertex.GeometryResource2.ScratchEnable, shaderInterface.ScratchRingSize) &&
                RenderExecutor.IsNggExportPrimitiveShader(context.ShaderStages),
            rawScratchDwords: RawScratchDwords(vertex.GeometryResource2.ScratchEnable, shaderInterface.ScratchRingSize)).Shader;
        return new MeshDrawConfiguration
        {
            Execution = configuration.Execution,
            Geometry = configuration.Geometry with
            {
                FloatMode = new(vertex.GeometryResource1.IeeeMode, vertex.GeometryResource1.FloatMode),
                ScratchDwords = Math.Max(registered.ScratchDwords, registered.ContinuationScratchDwords),
                ClipSpace = ResolveClipSpace(context),
                TaskLaunched = taskLaunch,
                TaskIndexed = taskIndexed,
            },
        };
    }

    private ClipSpaceTransform ResolveClipSpace(ContextRegisters context)
    {
        if (!context.Clip.ClipDisable) return default;
        ref readonly var viewport = ref context.ScreenViewport.Primary;
        var limits = _host.Limits;
        return new ClipSpaceTransform(true, viewport.XScale, viewport.YScale,
            viewport.XOffset, viewport.YOffset,
            Math.Min(limits.MaxViewportWidth, MaxViewportDimension) * 0.5f,
            Math.Min(limits.MaxViewportHeight, MaxViewportDimension) * 0.5f);
    }

    private static bool HasNoImagesOrBuffers(in ShaderStageResources stage) =>
        stage.Program?.Resources?.Info is { } info && info.Images.Count == 0 && info.Buffers.Count == 0;

    // The program entry a pair's stage used stays its entry while the stage's static inputs are the
    // same memoized object: the entry's key is built from them alone.
    private bool TryPreparePairProgram(ShaderSource source, StageCompileOptions options, GraphicsPairStage kept, object? staticInputs, int requiredOutputs,
        ref uint pushDataCursor, out ShaderProgram program, out ShaderStageResources stage)
    {
        var startInstance = options.VertexInfo?.StartInstanceUserData ?? -1;
        var baseVertex = options.VertexInfo?.BaseVertexUserData ?? -1;
        var floatMode = options.VertexInfo?.FloatMode ?? options.PixelInfo?.FloatMode ?? default;
        if (kept.Entry is { } entry && staticInputs is not null && ReferenceEquals(kept.StaticInputs, staticInputs) && kept.Hash == source.Hash &&
            kept.UserDataCount == source.UserData.Length && kept.RequiredOutputs == requiredOutputs && kept.StartInstance == startInstance && kept.BaseVertex == baseVertex &&
            kept.FloatMode == floatMode && kept.PackedParameterMask == options.PackedParameterMask && kept.PositionClipPlaneCount == options.PositionClipPlaneCount &&
            kept.PerPixelSamples == options.PixelPerPixelSampleInputs && kept.SampleZeroState == options.PixelSampleZeroState &&
            kept.ProvokingVertexLast == options.PixelProvokingVertexLast && kept.Registrations == ShaderHeaderRegistry.Registrations)
        {
            _pairEntryHits.Increment();
            if (_programs.TryGetProgramForEntryForOperation(entry, source, options, _strictShaders, ref pushDataCursor, out program, out stage, out var rejection))
            {
                return true;
            }

            // A speculative rebind of a kept entry refuses where the full lookup below throws. Read as missing
            // programs, the refusal would record the draw as skipped: ask for the serial resolve instead.
            if (ShaderProgramCache.SpeculativeResolve)
            {
                throw new GpuCommands.SerialResolveRequiredException("speculative graphics rebind");
            }

            ReportShaderSkip(source, rejection);
            return false;
        }

        _pairEntryMisses.Increment();
        if (!TryPrepareProgram(source, options, ref pushDataCursor, out program, out stage))
        {
            kept.Entry = null;
            return false;
        }

        kept.Entry = ShaderProgramCache.LastEntry;
        kept.StaticInputs = staticInputs;
        kept.Hash = source.Hash;
        kept.UserDataCount = source.UserData.Length;
        kept.RequiredOutputs = requiredOutputs;
        kept.PackedParameterMask = options.PackedParameterMask;
        kept.PositionClipPlaneCount = options.PositionClipPlaneCount;
        kept.StartInstance = startInstance;
        kept.BaseVertex = baseVertex;
        kept.FloatMode = floatMode;
        kept.PerPixelSamples = options.PixelPerPixelSampleInputs;
        kept.SampleZeroState = options.PixelSampleZeroState;
        kept.ProvokingVertexLast = options.PixelProvokingVertexLast;
        kept.Registrations = ShaderHeaderRegistry.Registrations;
        return true;
    }

    // Borrow the pixel input template only when the program, interface and bound targets agree.
    private PixelInputInfo PreparePixelInput(RegisterBanks banks, ShaderSource source, ShaderHeaderEntry header,
        ReadOnlySpan<ColorComponentMap> targetExportMapping, bool depthBound, KeptPixelInput kept, out Gen5PixelOutputBinding[] outputs,
        out uint attributeCount, out bool dropUnwritten, ShaderFloatMode floatMode, out bool borrowed)
    {
        borrowed = false;
        // Headerless frontends reread each draw's shader; that wrapper is not pixel input state.
        object headerKey = header.Shader is { HeaderAddress: 0, Frontend: not null, InputSemanticsCount: 0 } ? _registry : header;
        var stencilBound = depthBound && banks.Context.ShaderInterface.DepthShaderControl.StencilRefExportEnable &&
            DepthTargetResolver.UsesPixelStencilReference(banks.Context, _host.ShaderStencilExportSupported);
        var key = new PixelInputKey(banks.Stamp(RegisterStamp.ColorTargets, RegisterStamp.ShaderInterface), PixelOutputBlend(banks.Context), headerKey,
            header.Registrations, header.Shader.ScratchDwords, source.Hash,
            Pack(targetExportMapping), targetExportMapping.Length, depthBound, stencilBound);
        if (kept.Info is { } info && kept.Key == key)
        {
            outputs = kept.Outputs;
            attributeCount = kept.AttributeCount;
            dropUnwritten = kept.DropUnwritten;
            borrowed = info.FloatMode == floatMode;
            return borrowed ? info : info.WithoutStage();
        }

        // A changed interface stamp can describe the same static inputs. Resolve the targets again and
        // check the interpolators and controls before borrowing the kept template.
        var prior = kept.Info?.FloatMode == floatMode && kept.InputEnable == banks.Context.ShaderInterface.PixelInputEnable &&
            (kept.Key with { InterfaceStamp = key.InterfaceStamp }) == key ? kept.Info : null;
        var resolved = ResolvePixelInput(banks.Context, source, header, targetExportMapping, depthBound, stencilBound, out outputs, out attributeCount,
            out dropUnwritten, out kept.PackedParameterMask, kept.Outputs, prior);
        borrowed = ReferenceEquals(resolved, kept.Info);
        kept.InputEnable = banks.Context.ShaderInterface.PixelInputEnable;
        kept.Key = key;
        if (!borrowed) kept.CompileOptions = null;
        kept.Info = resolved;
        kept.Outputs = outputs;
        kept.AttributeCount = attributeCount;
        kept.DropUnwritten = dropUnwritten;
        return resolved;
    }

    private PixelInputInfo ResolvePixelInput(ContextRegisters context, ShaderSource source, ShaderHeaderEntry header,
        ReadOnlySpan<ColorComponentMap> targetExportMapping, bool depthBound, bool stencilBound, out Gen5PixelOutputBinding[] outputs, out uint attributeCount,
        out bool dropUnwritten, out uint packedParameterMask, Gen5PixelOutputBinding[] priorOutputs, PixelInputInfo? prior)
    {
        var shaderInterface = context.ShaderInterface;
        var pixelProgram = _programs.Decode(source);
        var inputs = InterpolatedAttributeCache.GetValue(pixelProgram, CollectPixelInputs);
        var attributes = inputs.Attributes;
        attributeCount = attributes.Length == 0 ? 0 : attributes[^1] + 1;
        var inputCount = shaderInterface.PixelInputControl & 0x3Fu;
        if (inputCount == 0)
        {
            inputCount = Math.Min(attributeCount, MaxPixelInputs);
        }

        if (inputCount > MaxPixelInputs)
        {
            throw SubmissionScheduler.Fatal($"The pixel program declares too many interpolators: shader=0x{source.Address:X16} count={inputCount}.");
        }

        dropUnwritten = depthBound ||
            LeavesSingleDualSourceTarget(context, targetExportMapping, pixelProgram.PixelColorExportMasks) ||
            UnwrittenTargetBoundsRenderArea(context, targetExportMapping, pixelProgram.PixelColorExportMasks);
        Span<byte> outputModes = stackalloc byte[PixelInputInfo.TargetCount];
        Span<ColorComponentMap> outputMappings = stackalloc ColorComponentMap[PixelInputInfo.TargetCount];
        outputs = ResolveBoundTargets(context, targetExportMapping, dropUnwritten ? pixelProgram.PixelColorExportMasks : null, outputModes, outputMappings, priorOutputs);
        var info = PixelStageInputResolver.ResolveWithPrior(_context, source.Registered, shaderInterface, outputModes, outputMappings, inputCount,
            InputSemantics(header), stencilBound, ReferenceEquals(outputs, priorOutputs) ? prior : null, context.QuadDrop);
        packedParameterMask = inputs.HalfInterpolations is { } halves
            ? Gen5PixelInputMapping.PackedLocations(halves, info.InterpolatorSettings.AsSpan(0, (int)info.InputCount))
            : 0;
        // SPI_PS_INPUT_CNTL can map an input to any parameter export, beyond the input count;
        // the vertex program must declare every location the pixel program reads.
        attributeCount = Math.Max(attributeCount, ReadVertexOutputCount(attributes, info));
        return info;
    }

    private static ulong Pack(ReadOnlySpan<ColorComponentMap> mappings)
    {
        var packed = 0ul;
        for (var index = 0; index < mappings.Length && index < sizeof(ulong); index++)
        {
            packed |= (ulong)mappings[index].Packed << (index * 8);
        }

        return packed;
    }

    private VertexInputInfo PrepareVertexInput(ShaderSource source, ShaderHeaderEntry header, ShaderInterfaceRegisters shaderInterface,
        ContextRegisters context, KeptVertexInput kept, int startInstanceUserData, int baseVertexUserData,
        ShaderFloatMode floatMode, out bool borrowed)
    {
        borrowed = false;
        using var profileScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VertexInputResolution);
        var clipSpace = ResolveClipSpace(context);
        var tables = header.VertexTables ??= VertexInputResolver.RequireTables(_context, header.Shader);
        var control = shaderInterface.VertexOutputControl;
        if (ReferenceEquals(kept.Header, header) && kept.Info is { } info && kept.PositionExportControl == control &&
            SameBits(kept.ClipSpace, clipSpace) && SameVertexTables(kept, tables, source.UserData))
        {
            if (info.StartInstanceUserData == startInstanceUserData &&
                info.BaseVertexUserData == baseVertexUserData && info.FloatMode == floatMode)
            {
                borrowed = true;
                return info;
            }
            var copy = info.WithoutStage();
            copy.StartInstanceUserData = startInstanceUserData;
            copy.BaseVertexUserData = baseVertexUserData;
            return copy;
        }

        var resolved = VertexInputResolver.ResolveVertexInputs(_context, header.Shader, tables, source.UserData, control, clipSpace, out var words);
        resolved.StartInstanceUserData = startInstanceUserData;
        resolved.BaseVertexUserData = baseVertexUserData;
        kept.Header = header;
        kept.Words = words;
        kept.PositionExportControl = control;
        kept.ClipSpace = clipSpace;
        kept.CompileOptions = null;
        kept.Info = resolved;
        return resolved;
    }

    // The decoded program fixes which attributes it reads; SPI_PS_INPUT_CNTL can still change their locations per draw.
    private sealed record PixelInputs(uint[] Attributes, Gen5ShaderProgram? HalfInterpolations);
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Gen5ShaderProgram, PixelInputs> InterpolatedAttributeCache = new();

    private static PixelInputs CollectPixelInputs(Gen5ShaderProgram program)
    {
        SortedSet<uint>? attributes = null;
        List<Gen5ShaderInstruction>? halves = null;
        foreach (var instruction in program.Instructions)
        {
            if (instruction.Control is not Gen5InterpolationControl interpolation) continue;
            (attributes ??= new()).Add(interpolation.Attribute);
            if (Gen5PixelInputMapping.IsHalfInterpolation(instruction.Opcode)) (halves ??= []).Add(instruction);
        }
        return new(attributes?.ToArray() ?? [], halves is null ? null : new(program.Address, halves));
    }

    internal uint[] GetPixelAttributes(Gen5ShaderProgram program) =>
        InterpolatedAttributeCache.GetValue(program, CollectPixelInputs).Attributes;

    private bool SameVertexTables(KeptVertexInput kept, VertexTableMetadata tables, uint[] userData)
    {
        if (kept.Words is not { } words)
        {
            return true;
        }

        var attributeTable = VertexInputResolver.ReadTablePointer(userData, tables.VertexAttributeRegister);
        var bufferTable = VertexInputResolver.ReadTablePointer(userData, tables.VertexBufferRegister);
        return attributeTable != 0 && bufferTable != 0 &&
            VertexInputResolver.SameTableWords(_context, words, attributeTable, bufferTable, _vertexTableScratch ??= new uint[VertexTableWords.MaxWords]);
    }

    private static bool SameBits(in ClipSpaceTransform left, in ClipSpaceTransform right) =>
        left.Enabled == right.Enabled &&
        BitConverter.SingleToUInt32Bits(left.ScaleX) == BitConverter.SingleToUInt32Bits(right.ScaleX) &&
        BitConverter.SingleToUInt32Bits(left.ScaleY) == BitConverter.SingleToUInt32Bits(right.ScaleY) &&
        BitConverter.SingleToUInt32Bits(left.OffsetX) == BitConverter.SingleToUInt32Bits(right.OffsetX) &&
        BitConverter.SingleToUInt32Bits(left.OffsetY) == BitConverter.SingleToUInt32Bits(right.OffsetY) &&
        BitConverter.SingleToUInt32Bits(left.HalfExtentX) == BitConverter.SingleToUInt32Bits(right.HalfExtentX) &&
        BitConverter.SingleToUInt32Bits(left.HalfExtentY) == BitConverter.SingleToUInt32Bits(right.HalfExtentY);

    // One past the highest parameter location the pixel program reads, resolved as its translator does.
    internal static uint ReadVertexOutputCount(ReadOnlySpan<uint> attributes, PixelInputInfo info)
    {
        if (attributes.Length == 0)
        {
            return 0;
        }

        Span<uint> controls = stackalloc uint[32];
        for (var index = 0u; index < (uint)controls.Length; index++)
        {
            controls[(int)index] = index < info.InputCount && index < (uint)info.InterpolatorSettings.Length
                ? info.InterpolatorSettings[index]
                : (uint)index;
        }

        // Attributes are distinct and below 32, so a program never has more than 32 of them.
        Span<uint> locations = attributes.Length <= 32 ? stackalloc uint[attributes.Length] : new uint[attributes.Length];
        Gen5PixelInputMapping.ResolveLocations(controls, attributes, locations);
        var highest = 0u;
        foreach (var location in locations)
        {
            highest = Math.Max(highest, location);
        }

        return highest + 1;
    }


    // The bound colour slots in order; each output mode names the kind the pixel program exports.
    // With a depth target bound, a slot the draw never writes is dropped here and from the
    // attachments alike (RenderExecutor.DropUnwrittenColorTargets): unwrittenExportMasks is the
    // pixel program's export mask then, null otherwise.
    private Gen5PixelOutputBinding[] ResolveBoundTargets(ContextRegisters context, ReadOnlySpan<ColorComponentMap> targetExportMapping,
        uint? unwrittenExportMasks, Span<byte> outputModes, Span<ColorComponentMap> outputMappings, Gen5PixelOutputBinding[] priorOutputs)
    {
        Span<Gen5PixelOutputBinding> outputs = stackalloc Gen5PixelOutputBinding[ContextRegisters.ColorTargetCount];
        var objectIdSlot = ObjectIdOutput.SlotFor(context);
        var objectId = ObjectIdOutput.AddsPrimitiveId(context) ? Gen5PixelObjectId.ObjectIdAndPrimitiveId : Gen5PixelObjectId.ObjectId;
        var outputCount = 0;
        var location = 0u;
        for (var slot = 0u; slot < ContextRegisters.ColorTargetCount; slot++)
        {
            if (slot != 0 && (context.RenderTargetMaskForSlot(slot) == 0 || context.ColorTargets[slot].BaseAddress == 0))
            {
                continue;
            }

            if (ColorTargetResolver.Resolve(context, slot, 0, ignoreTargetMask: false, out _) is not { } color ||
                !PackedColorTarget.TrySelect(ref color, _host.ColorTargetFormatSupport))
            {
                continue;
            }

            if (unwrittenExportMasks is { } exportMasks &&
                RenderExecutor.IsUnwrittenColorTarget(context, slot, targetExportMapping[(int)slot], exportMasks))
            {
                continue;
            }

            var words = context.ColorTargets[slot];
            if (!_host.TryResolveColorOutput((uint)words.Layout, (uint)words.NumberType, (uint)words.Order, out var kind, out var mapping))
            {
                throw SubmissionScheduler.Fatal($"The color target format has no pixel output kind: slot={slot} layout={(uint)words.Layout} numberType={(uint)words.NumberType} order={(uint)words.Order}.");
            }

            if (color.Proxy.HasValue) mapping = new Gen5ColorComponentMapping(color.ExportMapping.Packed);

            // A bound slot that no export reaches keeps its contents: its color write mask is zero.
            var exportTarget = PixelExportRouting.ExportForSlot(context.ShaderInterface, slot);
            // The high nibble keys the compiled program by the export that feeds the slot.
            outputModes[(int)slot] = (byte)(((uint)kind + 1) | (uint)((exportTarget + 1) << 4));
            outputMappings[(int)slot] = new ColorComponentMap(mapping.Packed);
            // No EXP target reaches 8 and above, so an unfed slot is declared but never written.
            // The ObjPrimID slot has no export: the program stores its value at entry.
            var isObjectId = slot == objectIdSlot;
            outputs[outputCount++] = new Gen5PixelOutputBinding(slot, location++, kind, mapping)
            {
                ExportTarget = exportTarget >= 0 && !isObjectId ? (uint)exportTarget : ContextRegisters.ColorTargetCount + slot,
                ExportFormat = ExportFormatOf(context.ShaderInterface, exportTarget),
                ObjectId = isObjectId ? objectId : Gen5PixelObjectId.None,
            };
        }

        if (context.BlendControls[0].UsesSecondarySource && (context.ColorTargets[0].Info & (1u << 16)) == 0 &&
            outputCount != 0 && outputs[0].GuestSlot == 0)
        {
            if (outputCount != 1 || outputs[0].Kind != Gen5PixelOutputKind.Float)
            {
                throw SubmissionScheduler.Fatal("Dual-source blending requires one floating-point color output.");
            }
            if (NeedsDualSourceAlpha(context, 0, outputMappings[0]))
            {
                throw SubmissionScheduler.Fatal("Dual-source blending cannot also export an unmapped source alpha.");
            }

            // EXP1 supplies the second source for target zero, not a second attachment.
            outputs[0] = outputs[0] with { ExportTarget = 0, ExportFormat = ExportFormatOf(context.ShaderInterface, 0) };
            outputs[outputCount++] = outputs[0] with { GuestSlot = 1, ExportTarget = 1, Index = 1, ExportFormat = ExportFormatOf(context.ShaderInterface, 1) };
            outputModes[0] = (byte)(((uint)outputs[0].Kind + 1) | 0x10u);
            outputModes[1] = DualSourceOutputMode;
        }

        // Dual-source blending is limited to a single attachment.
        if (outputCount == 1 &&
            _host.SupportsDualSourceBlend &&
            outputs[0].Kind == Gen5PixelOutputKind.Float &&
            NeedsDualSourceAlpha(context, outputs[0].GuestSlot, outputMappings[(int)outputs[0].GuestSlot]))
        {
            outputs[0] = outputs[0] with { DualSourceAlpha = true };
            outputModes[(int)outputs[0].GuestSlot] |= DualSourceAlphaOutputMode;
        }

        // Alpha to mask takes MRT0's alpha, which Vulkan's alpha to coverage reads from location 0: a draw without a
        // color target (a depth-only cutout) keeps that export as an output no attachment receives.
        if (outputCount == 0 && context.ShaderInterface.AlphaToMask)
        {
            outputModes[0] = (byte)(((uint)Gen5PixelOutputKind.Float + 1) | (1u << 4));
            outputMappings[0] = ColorComponentMap.Identity;
            outputs[outputCount++] = new Gen5PixelOutputBinding(0, 0, Gen5PixelOutputKind.Float)
            {
                ExportTarget = 0,
                ExportFormat = ExportFormatOf(context.ShaderInterface, 0),
            };
        }

        var bound = outputs[..outputCount];
        return bound.SequenceEqual(priorOutputs) ? priorOutputs : bound.ToArray();
    }

    private const byte DualSourceOutputMode = 0xFF;

    // SPI_SHADER_COL_FORMAT of an EXP target; a slot no export feeds keeps the default.
    private static Gen5PixelExportFormat ExportFormatOf(ShaderInterfaceRegisters shaderInterface, int exportTarget) =>
        exportTarget >= 0 && exportTarget < shaderInterface.TargetOutputModes.Length
            ? (Gen5PixelExportFormat)shaderInterface.TargetOutputModes[exportTarget]
            : Gen5PixelExportFormat.Float16;

    // BLEND_SRC1_COLOR, BLEND_ONE_MINUS_SRC1_COLOR, BLEND_SRC1_ALPHA, BLEND_ONE_MINUS_SRC1_ALPHA.
    internal static bool UsesSecondBlendSource(in BlendRegisters blend)
    {
        return blend.UsesSecondarySource;
    }

    // Marks a pixel output mode whose program also writes its alpha to the dual-source output.
    internal const byte DualSourceAlphaOutputMode = 0x08;

    // The hardware blends in shader component order before the component swap lays the result out in memory,
    // but the host image keeps the memory layout and the program writes the swapped vector.
    // When that swap moves the shader's alpha out of host alpha (ABGR and ARGBorders),
    // SRC_ALPHA would read the wrong channel; the program exports the real alpha as the second source and
    // the blend uses SRC1_ALPHA instead.
    private static bool NeedsDualSourceAlpha(ContextRegisters context, uint slot, ColorComponentMap mapping) =>
        mapping.Map(3) != 3 && BlendsWithSourceAlpha(context, slot);

    // The mapping-independent half of NeedsDualSourceAlpha:
    // an enabled, not bypassed blend that reads the source alpha.
    private static bool BlendsWithSourceAlpha(ContextRegisters context, uint slot)
    {
        var blend = context.BlendControls[slot];
        if (!blend.Enable || ((context.ColorTargets[slot].Info >> 16) & 0x1) != 0)
        {
            return false;
        }

        var separate = blend.SeparateAlpha;
        var alphaSource = separate ? blend.AlphaSourceFactor : blend.ColorSourceFactor;
        var alphaDestination = separate ? blend.AlphaDestinationFactor : blend.ColorDestinationFactor;
        return UsesSourceAlpha(blend.ColorSourceFactor) || UsesSourceAlpha(blend.ColorDestinationFactor) ||
            UsesSourceAlpha(alphaSource) || UsesSourceAlpha(alphaDestination);
    }

    private static bool UsesSourceAlpha(byte factor) => factor is 4 or 5;

    private static uint PixelOutputBlend(ContextRegisters context)
    {
        var bits = context.BlendControls[0].UsesSecondarySource ? 1u : 0u;
        for (var slot = 0u; slot < ContextRegisters.ColorTargetCount; slot++)
        {
            if (BlendsWithSourceAlpha(context, slot))
            {
                bits |= 2u << (int)slot;
            }
        }

        return bits;
    }

    // Dual-source blending allows a single attachment,
    // but post passes often keep another target bound that the program never writes.
    // Dropping such targets (as depth passes already do) is invisible to the guest and
    // lets the remaining target blend correctly. The executor drops the same targets through
    // GraphicsPrograms.DropUnwrittenColorTargets.
    private bool LeavesSingleDualSourceTarget(
        ContextRegisters context,
        ReadOnlySpan<ColorComponentMap> mappingBySlot,
        uint pixelColorExportMasks)
    {
        // Most draws blend no target with source alpha; skip resolving their targets.
        if (!_host.SupportsDualSourceBlend || !AnyTargetBlendsWithSourceAlpha(context))
        {
            return false;
        }

        Span<uint> boundSlots = stackalloc uint[(int)ContextRegisters.ColorTargetCount];
        boundSlots = boundSlots[..BoundColorSlots(context, boundSlots)];
        if (boundSlots.Length < 2)
        {
            return false;
        }

        var written = 0;
        var writtenSlot = 0u;
        foreach (var slot in boundSlots)
        {
            if (!RenderExecutor.IsUnwrittenColorTarget(context, slot, mappingBySlot[(int)slot], pixelColorExportMasks))
            {
                written++;
                writtenSlot = slot;
            }
        }

        return written == 1 && NeedsDualSourceAlpha(context, writtenSlot, mappingBySlot[(int)writtenSlot]);
    }

    private static bool AnyTargetBlendsWithSourceAlpha(ContextRegisters context)
    {
        for (var slot = 0u; slot < ContextRegisters.ColorTargetCount; slot++)
        {
            if (BlendsWithSourceAlpha(context, slot))
            {
                return true;
            }
        }

        return false;
    }

    private static bool UnwrittenTargetBoundsRenderArea(
        ContextRegisters context,
        ReadOnlySpan<ColorComponentMap> mappingBySlot,
        uint pixelColorExportMasks)
    {
        Span<uint> boundSlots = stackalloc uint[(int)ContextRegisters.ColorTargetCount];
        boundSlots = boundSlots[..BoundColorSlots(context, boundSlots)];
        if (boundSlots.Length < 2)
        {
            return false;
        }

        uint writtenWidth = 0, writtenHeight = 0;
        uint unwrittenWidth = uint.MaxValue, unwrittenHeight = uint.MaxValue;
        foreach (var slot in boundSlots)
        {
            if (ColorTargetResolver.Resolve(context, slot, 0, ignoreTargetMask: false, out _) is not { } resolution)
            {
                continue;
            }

            var extent = resolution.Extent;
            if (RenderExecutor.IsUnwrittenColorTarget(context, slot, mappingBySlot[(int)slot], pixelColorExportMasks))
            {
                unwrittenWidth = Math.Min(unwrittenWidth, extent.Width);
                unwrittenHeight = Math.Min(unwrittenHeight, extent.Height);
            }
            else
            {
                writtenWidth = Math.Max(writtenWidth, extent.Width);
                writtenHeight = Math.Max(writtenHeight, extent.Height);
            }
        }

        return writtenWidth > unwrittenWidth || writtenHeight > unwrittenHeight;
    }

    // The slots ResolveBoundTargets considers bound, before any are dropped as unwritten.
    private static int BoundColorSlots(ContextRegisters context, Span<uint> slots)
    {
        var count = 0;
        for (var slot = 0u; slot < ContextRegisters.ColorTargetCount; slot++)
        {
            if (slot != 0 && (context.RenderTargetMaskForSlot(slot) == 0 || context.ColorTargets[slot].BaseAddress == 0))
            {
                continue;
            }

            if (ColorTargetResolver.Resolve(context, slot, 0, ignoreTargetMask: false, out _) is null)
            {
                continue;
            }

            slots[count++] = slot;
        }

        return count;
    }

    // The polygon mode a draw rasterizes with. The hardware ignores the polygon types while the dual mode is off, and only
    // triangles have a polygon mode, so rectangle lists and point or line topologies stay filled. Vulkan has one mode for
    // both faces: with one face culled the other face's type decides (the validation rejects differing types with neither
    // face culled).
    internal static PolygonMode ResolvePolygonMode(in RasterModeRegisters mode, PrimitiveTopology topology, bool rectangleList)
    {
        if (mode.PolygonMode == 0 || rectangleList || topology is PrimitiveTopology.PointList or PrimitiveTopology.LineList or
            PrimitiveTopology.LineStrip or PrimitiveTopology.LineListWithAdjacency or PrimitiveTopology.LineStripWithAdjacency)
        {
            return PolygonMode.Fill;
        }

        if (mode.CullFront && mode.CullBack)
        {
            return PolygonMode.Fill;
        }

        var type = mode.CullFront ? mode.BackPolygonType : mode.FrontPolygonType;
        return type switch
        {
            0 => PolygonMode.Point,
            1 => PolygonMode.Line,
            _ => PolygonMode.Fill,
        };
    }

    // SRC_ALPHA / ONE_MINUS_SRC_ALPHA read the dual-source alpha instead.
    private static byte ToDualSourceFactor(byte factor) => factor switch
    {
        4 => 17,
        5 => 18,
        _ => factor,
    };

    private static VertexPositionStream? FindPositionStream(VertexInputInfo info)
    {
        foreach (var attribute in info.Attributes)
        {
            if (Gfx10UnifiedFormat.TryDecodeBuffer(attribute.Descriptor.Format, out var dataFormat, out var numberFormat) &&
                dataFormat == PositionDataFormat && numberFormat == PositionNumberFormat && attribute.BufferIndex >= 0)
            {
                var buffer = info.Buffers[attribute.BufferIndex];
                return new VertexPositionStream(buffer.Address, buffer.Stride, attribute.OffsetBytes);
            }
        }

        return null;
    }

    // SHARPEMU_COMPUTE_TICKETS: worker rebinds that direct dispatches take ahead of the command thread, or null.
    internal ComputeTickets? Tickets { get; set; }

    public ComputeProgram GetComputeProgram(RegisterBanks banks, uint dispatchInitiator, uint dimensionX, uint dimensionY, uint dimensionZ) =>
        GetComputeProgram(banks, dispatchInitiator, dimensionX, dimensionY, dimensionZ, indirect: false);

    public ComputeProgram GetComputeProgram(RegisterBanks banks, uint dispatchInitiator, uint dimensionX, uint dimensionY, uint dimensionZ, bool indirect) =>
        GetComputeProgram(banks, dispatchInitiator, dimensionX, dimensionY, dimensionZ, indirect, gpuThreadCounts: false);

    // gpuThreadCounts: the thread counts are in GPU memory (zero here); the program reads its thread limits from shader data
    // the GPU writes (ComputeInputInfo.IndirectThreadCounts).
    public ComputeProgram GetComputeProgram(RegisterBanks banks, uint dispatchInitiator, uint dimensionX, uint dimensionY, uint dimensionZ, bool indirect,
        bool gpuThreadCounts)
    {
        indirect |= gpuThreadCounts;
        var compute = banks.Shader.Compute;
        var registrations = ShaderHeaderRegistry.Registrations;
        var all = _keptComputes ??= new Dictionary<ulong, List<KeptComputeProgram>>();
        if (!all.TryGetValue(compute.Address, out var keptList))
        {
            keptList = new List<KeptComputeProgram>(KeptComputesPerShader);
            all.Add(compute.Address, keptList);
        }

        KeptComputeProgram? kept = null;
        foreach (var candidate in keptList)
        {
            if (candidate.Registrations == registrations && candidate.DispatchInitiator == dispatchInitiator &&
                candidate.GpuThreadCounts == gpuThreadCounts && SameComputeShape(candidate.Registers, compute))
            {
                kept = candidate;
                break;
            }
        }

        if (kept is not null && !_registry.HasFrontend)
        {
            var gpuWaits = ShaderProgramCache.GpuWaits;
            if (!kept.WaitedForWords && kept.Program is { } previous && kept.Registers is { } previousRegisters && kept.DimensionX == dimensionX && kept.DimensionY == dimensionY && kept.DimensionZ == dimensionZ &&
                SameUserScalars(previousRegisters.UserScalars, compute.UserScalars, compute.UserScalarCount) && _programs.Revalidate(previous.Input.Stage))
            {
                NoteWordWait(kept, gpuWaits);
                _computeKept.Increment();
                return WithPrediction(previous, kept.Kernel, kept.Stores, kept.Source, kept.SystemRegisters, compute, dimensionX, dimensionY, dimensionZ, indirect);
            }

            if (kept.Entry is { } entry && !kept.RecheckDue && ++kept.Rebinds % IdentityRecheckPeriod != 0)
            {
                _computeRebound.Increment();
                // A dispatch takes the rebind a compute ticket worker made ahead of it, while the ticket still holds.
                var rebound = (!indirect || ComputeTickets.CoversIndirect) && Tickets is { } tickets &&
                    tickets.TryTake(kept, compute, dispatchInitiator, dimensionX, dimensionY, dimensionZ) is { } ticket
                    ? TakeComputeTicket(tickets, ticket, kept, entry, compute, dispatchInitiator, dimensionX, dimensionY, dimensionZ, indirect)
                    : RebindComputeProgram(kept, entry, compute, dispatchInitiator, dimensionX, dimensionY, dimensionZ);
                KeepComputeProgram(kept, rebound, compute, dimensionX, dimensionY, dimensionZ);
                NoteWordWait(kept, gpuWaits);
                return WithPrediction(rebound, kept.Kernel, kept.Stores, kept.Source, kept.SystemRegisters, compute, dimensionX, dimensionY, dimensionZ, indirect);
            }
        }

        _computeResolved.Increment();
        var program = ResolveComputeProgram(compute, dispatchInitiator, dimensionX, dimensionY, dimensionZ, gpuThreadCounts, out var source,
            out var systemRegisters, out var decoded);
        if (program.ImageCopy is not null)
            return program;
        if (source is { Registered.IsRawProgram: true })
        {
            var rawKernel = decoded is not null && program.Available && !program.Consumed ? KernelFor(decoded) : null;
            var rawStores = rawKernel is null && decoded is not null && program.Available && !program.Consumed ? StoresFor(decoded) : null;
            return WithPrediction(program, rawKernel, rawStores, source, systemRegisters, compute, dimensionX, dimensionY, dimensionZ, indirect);
        }
        if (kept is null)
        {
            if (keptList.Count == KeptComputesPerShader)
            {
                keptList.RemoveAt(0);
            }

            kept = new KeptComputeProgram { Registrations = registrations, DispatchInitiator = dispatchInitiator, GpuThreadCounts = gpuThreadCounts };
            keptList.Add(kept);
        }

        var resolvedEntry = program.Available && !program.Consumed && source is not null ? ShaderProgramCache.LastEntry : null;
        VerifyDeferredRecheck(kept, source, systemRegisters, resolvedEntry);
        kept.Source = source;
        kept.RecheckDue = false;
        kept.SystemRegisters = systemRegisters;
        kept.Kernel = decoded is not null && program.Available && !program.Consumed ? KernelFor(decoded) : null;
        kept.Stores = kept.Kernel is null && decoded is not null && program.Available && !program.Consumed ? StoresFor(decoded) : null;
        kept.Entry = resolvedEntry;
        KeepComputeProgram(kept, program, compute, dimensionX, dimensionY, dimensionZ);
        return WithPrediction(program, kept.Kernel, kept.Stores, source, systemRegisters, compute, dimensionX, dimensionY, dimensionZ, indirect);
    }

    private static void KeepComputeProgram(KeptComputeProgram kept, ComputeProgram program, ComputeStageRegisters compute, uint dimensionX, uint dimensionY, uint dimensionZ)
    {
        // A program with shader calls reads its call tables at every dispatch (its entry rebinds instead).
        kept.Program = program.Available && !program.Consumed && kept.Entry is not { HasShaderCalls: true } ? program : null;
        if (kept.Registers is { } registers && SameComputeShape(registers, compute))
        {
            registers.UserScalars.CopyFrom(compute.UserScalars, compute.UserScalarCount);
        }
        else
        {
            kept.Registers = compute.Copy();
        }
        kept.DimensionX = dimensionX;
        kept.DimensionY = dimensionY;
        kept.DimensionZ = dimensionZ;
    }

    // Counts a frame in which the comparison or the rebind of a kept dispatch waited for the GPU to write a word.
    private void NoteWordWait(KeptComputeProgram kept, int waitsBefore)
    {
        kept.WaitedForWords = ShaderProgramCache.GpuWaits != waitsBefore;
        if (kept.WaitedForWords && kept.Entry is { } entry) _programs.NoteWaitingFrame(entry);
    }

    private ComputeProgram RebindComputeProgram(KeptComputeProgram kept, ProgramSourceEntry entry, ComputeStageRegisters compute, uint dispatchInitiator,
        uint dimensionX, uint dimensionY, uint dimensionZ)
    {
        using var profileScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.ProgramPreparation);
        var source = RebindSource(kept.Source!, compute);
        kept.Source = source;
        if (!TryRebindProgram(entry, source, kept.SystemRegisters, kept.GpuThreadCounts, compute, dispatchInitiator, dimensionX, dimensionY, dimensionZ,
            out var program, out var rejection))
        {
            ReportShaderSkip(source, rejection);
            return new ComputeProgram { Available = false };
        }

        return program;
    }

    private static ShaderSource RebindSource(ShaderSource kept, ComputeStageRegisters compute)
    {
        var userData = UserData(compute.UserScalars, compute.UserScalarCount, probeWrittenRegisters: false, compute.Address, "compute");
        return userData.SequenceEqual(kept.UserData) ? kept : kept with { UserData = userData.ToArray() };
    }

    // The rebind of a kept program's entry for new user data and dimensions. It touches no kept state, so a ticket worker runs
    // it as well (reads recorded between BeginWorkerResolve and EndWorkerResolve).
    private bool TryRebindProgram(ProgramSourceEntry entry, ShaderSource source, Gen5ComputeSystemRegisters systemRegisters, bool gpuThreadCounts,
        ComputeStageRegisters compute, uint dispatchInitiator, uint dimensionX, uint dimensionY, uint dimensionZ, out ComputeProgram program,
        out string rejection)
    {
        var options = ComputeOptions(source, systemRegisters, gpuThreadCounts, compute, dispatchInitiator, dimensionX, dimensionY, dimensionZ);
        var input = options.ComputeInfo!;
        var pushDataCursor = ComputePushDataCursor(input);
        if (!_programs.TryGetProgramForEntryForOperation(entry, source, options, _strictShaders, ref pushDataCursor, out var handle, out var stage, out rejection))
        {
            program = null!;
            return false;
        }

        input.Stage = stage;
        program = new ComputeProgram { Program = handle, Input = input };
        return true;
    }

    private StageCompileOptions ComputeOptions(ShaderSource source, Gen5ComputeSystemRegisters systemRegisters, bool gpuThreadCounts,
        ComputeStageRegisters compute, uint dispatchInitiator, uint dimensionX, uint dimensionY, uint dimensionZ)
    {
        var input = ComputeStageInputResolver.Resolve(compute, source.Registered, dispatchInitiator, !_host.ComputeWave64Supported, dimensionX, dimensionY, dimensionZ,
            gpuThreadCounts);
        return new StageCompileOptions
        {
            ComputeInfo = input, ComputeSystemRegisters = systemRegisters,
            ComputeDispatch = CountedDispatch(input, systemRegisters, dimensionX, dimensionY, dimensionZ, gpuThreadCounts),
        };
    }

    // On a ticket worker, between BeginWorkerResolve and EndWorkerResolve.
    internal void RunComputeTicket(ComputeTickets.Ticket ticket)
    {
        var source = RebindSource(ticket.BaseSource!, ticket.Compute);
        if (!TryRebindProgram(ticket.Entry!, source, ticket.SystemRegisters, ticket.GpuThreadCounts, ticket.Compute, ticket.Initiator,
            ticket.GroupsX, ticket.GroupsY, ticket.GroupsZ, out var program, out _))
        {
            ticket.Refused = true;
            return;
        }

        ticket.Program = program;
        ticket.Source = source;
    }

    // On the command thread: the kept program a dispatch would rebind, when a ticket worker may rebind it, or null.
    // Tickets can supply the rebind of a predicted kernel. A deferred run must leave the kernel
    // prediction itself on the command thread (CanDefer).
    internal KeptComputeProgram? FindWorkerRebind(ComputeStageRegisters compute, uint dispatchInitiator, bool gpuThreadCounts = false)
    {
        return _registry.HasFrontend ? null : FindKeptCompute(compute, dispatchInitiator, gpuThreadCounts);
    }

    private static KeptComputeProgram? FindKeptCompute(ComputeStageRegisters compute, uint dispatchInitiator, bool gpuThreadCounts)
    {
        if (_keptComputes is not { } all || !all.TryGetValue(compute.Address, out var keptList))
        {
            return null;
        }

        var registrations = ShaderHeaderRegistry.Registrations;
        KeptComputeProgram? kept = null;
        foreach (var candidate in keptList)
        {
            if (candidate.Registrations == registrations && candidate.DispatchInitiator == dispatchInitiator &&
                candidate.GpuThreadCounts == gpuThreadCounts && SameComputeShape(candidate.Registers, compute))
            {
                kept = candidate;
                break;
            }
        }

        if (kept is not { Entry: { } entry, Source: not null } || entry.HasShaderCalls ||
            !SharpEmu.ShaderCompiler.Resources.ResourceMaterializer.CanMaterializeFast(entry.Plan))
        {
            return null;
        }

        return kept;
    }

    // A device-address store can escape the ranges checked against later tables and indirect operands.
    internal static bool CanDefer(KeptComputeProgram kept) =>
        kept.Kernel is not { CanDefer: false } && !kept.WorkerRefused && kept.Entry is { Plan.Info.WritesDeviceAddresses: false };

    internal Diagnostics.DispatchRunTally.Deferral DeferralBlocker(ComputeStageRegisters compute, uint dispatchInitiator)
    {
        if (_registry.HasFrontend || _keptComputes is not { } all || !all.TryGetValue(compute.Address, out var keptList))
        {
            return Diagnostics.DispatchRunTally.Deferral.NoKept;
        }

        var registrations = ShaderHeaderRegistry.Registrations;
        KeptComputeProgram? kept = null;
        var gpuThreadCounts = false;
        foreach (var candidate in keptList)
        {
            if (candidate.Registrations != registrations || candidate.DispatchInitiator != dispatchInitiator ||
                !SameComputeShape(candidate.Registers, compute))
            {
                continue;
            }

            if (candidate.GpuThreadCounts)
            {
                gpuThreadCounts = true;
                continue;
            }

            kept = candidate;
            break;
        }

        if (kept is not { Entry: { } entry, Source: not null })
        {
            return gpuThreadCounts ? Diagnostics.DispatchRunTally.Deferral.GpuThreadCounts : Diagnostics.DispatchRunTally.Deferral.NoKept;
        }

        return entry.HasShaderCalls ? Diagnostics.DispatchRunTally.Deferral.ShaderCalls
            : kept.Kernel is { CanDefer: false } ? Diagnostics.DispatchRunTally.Deferral.Kernel
            : !SharpEmu.ShaderCompiler.Resources.ResourceMaterializer.CanMaterializeFast(entry.Plan) ? Diagnostics.DispatchRunTally.Deferral.NotFast
            : Diagnostics.DispatchRunTally.Deferral.NoKept;
    }

    // On the command thread: takes a dispatch for a deferred dispatch worker. The kept state is left as the rebind
    // path leaves it, but for the program, which the worker resolves: the program's next dispatch on the command thread
    // rebinds. A pending identity check covers the deferred uses up to the next boundary, which refuses the
    // deferral so that dispatch resolves on the command thread and runs the check.
    internal bool ClaimDeferral(KeptComputeProgram kept, ComputeStageRegisters compute, uint dimensionX, uint dimensionY, uint dimensionZ,
        uint dispatchInitiator, DeferredDispatchInputs inputs, ulong indirectArgumentsAddress = 0)
    {
        if ((kept.Rebinds + 1) % IdentityRecheckPeriod == 0)
        {
            if (DeferredRecheck == DeferredRecheckMode.Off)
            {
                if (kept.RecheckDue)
                {
                    return false;
                }

                kept.RecheckDue = true;
            }
            else if (!RecheckDeferredIdentity(kept, compute))
            {
                return false;
            }
        }

        // Count a deferred use toward the next kernel prediction.
        if (kept.Kernel?.ShouldEvaluate() == true) return false;
        kept.Rebinds++;
        _computeRebound.Increment();
        inputs.Entry = kept.Entry;
        inputs.BaseSource = kept.Source;
        inputs.SystemRegisters = kept.SystemRegisters;
        inputs.GpuThreadCounts = kept.GpuThreadCounts;
        inputs.GroupsX = dimensionX;
        inputs.GroupsY = dimensionY;
        inputs.GroupsZ = dimensionZ;
        inputs.Initiator = dispatchInitiator;
        inputs.IndirectArgumentsAddress = indirectArgumentsAddress;
        compute.CopyTo(inputs.Compute);
        // Only a kept Program reads the last dispatch's user scalars and dimensions. The next
        // synchronous resolve refreshes them together in KeepComputeProgram.
        kept.Program = null;
        return true;
    }

    internal enum DeferredRecheckMode
    {
        Off,
        On,
        Verify,
    }

    internal static readonly DeferredRecheckMode DeferredRecheck = Environment.GetEnvironmentVariable("SHARPEMU_DEFERRED_RECHECK") switch
    {
        "0" => DeferredRecheckMode.Off,
        "verify" => DeferredRecheckMode.Verify,
        _ => DeferredRecheckMode.On,
    };

    private static readonly SharpEmu.Logging.SharpEmuLogger RecheckLog = SharpEmu.Logging.SharpEmuLog.For("Perf");
    private static long _deferredRechecks;
    private static long _deferredRecheckChanges;
    private static long _deferredRecheckDifferences;

    private bool RecheckDeferredIdentity(KeptComputeProgram kept, ComputeStageRegisters compute)
    {
        if (kept.RecheckDue)
        {
            return false;
        }

        _deferredRechecks++;
        var header = _registry.RequireEntry(compute.Address, "compute");
        var holds = kept.Source is { } source && EqualityComparer<RegisteredShader>.Default.Equals(header.Shader, source.Registered) &&
            IdentityOf(header, compute.Address, "compute") == source.Hash;
        if (holds && DeferredRecheck == DeferredRecheckMode.On)
        {
            return true;
        }

        if (!holds)
        {
            _deferredRecheckChanges++;
        }

        kept.Rebinds++;
        kept.RecheckDue = true;
        kept.VerifiedEntry = holds ? kept.Entry : null;
        kept.VerifiedSource = holds ? kept.Source : null;
        return false;
    }

    private static void VerifyDeferredRecheck(KeptComputeProgram kept, ShaderSource? source, Gen5ComputeSystemRegisters systemRegisters, ProgramSourceEntry? entry)
    {
        if (kept.VerifiedSource is not { } verified)
        {
            return;
        }

        var sameSource = source is not null && SameSourceButUserData(verified, source);
        var sameEntry = ReferenceEquals(kept.VerifiedEntry, entry);
        var sameRegisters = kept.SystemRegisters == systemRegisters;
        if (!(sameSource && sameEntry && sameRegisters) && Interlocked.Increment(ref _deferredRecheckDifferences) <= 8)
        {
            RecheckLog.Warn(FormattableString.Invariant($"[PERF][RECHECK] a rechecked compute program resolved differently: hash=0x{verified.Hash:X16} ") +
                FormattableString.Invariant($"source={sameSource} entry={sameEntry} registers={sameRegisters}"));
        }

        kept.VerifiedSource = null;
        kept.VerifiedEntry = null;
    }

    // A deferred member's rebind: on a worker between BeginWorkerResolve and EndWorkerResolve, or on the render thread.
    internal bool RunDeferredRebind(DeferredDispatchInputs inputs, out ComputeProgram program)
    {
        var source = RebindSource(inputs.BaseSource!, inputs.Compute);
        return TryRebindProgram(inputs.Entry!, source, inputs.SystemRegisters, inputs.GpuThreadCounts, inputs.Compute, inputs.Initiator,
            inputs.GroupsX, inputs.GroupsY, inputs.GroupsZ, out program, out _);
    }

    internal static bool TicketMatches(ComputeTickets.Ticket ticket, KeptComputeProgram kept, ComputeStageRegisters compute, uint dispatchInitiator,
        uint dimensionX, uint dimensionY, uint dimensionZ) =>
        ReferenceEquals(ticket.Kept, kept) && ReferenceEquals(ticket.Entry, kept.Entry) && ticket.Registrations == ShaderHeaderRegistry.Registrations &&
        ticket.Initiator == dispatchInitiator && ticket.GroupsX == dimensionX && ticket.GroupsY == dimensionY && ticket.GroupsZ == dimensionZ &&
        ticket.GpuThreadCounts == kept.GpuThreadCounts && ticket.SystemRegisters == kept.SystemRegisters &&
        kept.Source is { } source && ticket.BaseSource is { } baseSource && SameSourceButUserData(baseSource, source) &&
        SameComputeShape(ticket.Compute, compute) && SameUserScalars(ticket.Compute.UserScalars, compute.UserScalars, compute.UserScalarCount);

    private static bool SameSourceButUserData(ShaderSource left, ShaderSource right) =>
        ReferenceEquals(left, right) ||
        (EqualityComparer<RegisteredShader>.Default.Equals(left.Registered, right.Registered) && left.Hash == right.Hash &&
            left.UserDataBase == right.UserDataBase && left.Stage == right.Stage);

    private ComputeProgram TakeComputeTicket(ComputeTickets tickets, ComputeTickets.Ticket ticket, KeptComputeProgram kept, ProgramSourceEntry entry,
        ComputeStageRegisters compute, uint dispatchInitiator, uint dimensionX, uint dimensionY, uint dimensionZ, bool indirect)
    {
        var program = ticket.Program!;
        var source = ticket.Source!;
        tickets.Recycle(ticket);
        if (indirect) Interlocked.Increment(ref tickets.ServedIndirect);
        if (!tickets.Verify)
        {
            kept.Source = source;
            return program;
        }

        var serial = RebindComputeProgram(kept, entry, compute, dispatchInitiator, dimensionX, dimensionY, dimensionZ);
        tickets.NoteVerify(SameRebind(program, source, serial, kept.Source!));
        return serial;
    }

    internal static bool SameRebind(ComputeProgram ticket, ShaderSource ticketSource, ComputeProgram serial, ShaderSource serialSource)
    {
        if (ticket.Available != serial.Available || ticket.Program != serial.Program || !ticketSource.UserData.AsSpan().SequenceEqual(serialSource.UserData))
        {
            return false;
        }

        var left = ticket.Input.Stage;
        var right = serial.Input.Stage;
        if (left.Program?.Hash != right.Program?.Hash)
        {
            return false;
        }

        var a = left.Resources;
        var b = right.Resources;
        if (a is null || b is null)
        {
            return ReferenceEquals(a, b);
        }

        return SameWords(a.Buffers, b.Buffers) && SameWords(a.Images, b.Images) && SameWords(a.Samplers, b.Samplers) &&
            a.FlattenedResourceTable.AsSpan().SequenceEqual(b.FlattenedResourceTable) && a.UserData.AsSpan().SequenceEqual(b.UserData) &&
            a.DeviceAddressRanges.AsSpan().SequenceEqual(b.DeviceAddressRanges);
    }

    private static bool SameWords(uint[][] left, uint[][] right)
    {
        if (left.Length != right.Length)
        {
            return false;
        }

        for (var index = 0; index < left.Length; index++)
        {
            if (!left[index].AsSpan().SequenceEqual(right[index]))
            {
                return false;
            }
        }

        return true;
    }

    private static bool SameUserScalars(UserScalarRegisters kept, UserScalarRegisters current, int count) =>
        kept.ValueSpan(count).SequenceEqual(current.ValueSpan(count)) &&
        kept.KindSpan(count).SequenceEqual(current.KindSpan(count));

    private static bool SameComputeShape(ComputeStageRegisters? kept, ComputeStageRegisters current) =>
        kept is not null &&
        kept.Address == current.Address && kept.ProgramChecksum == current.ProgramChecksum &&
        kept.ThreadsX == current.ThreadsX && kept.ThreadsY == current.ThreadsY && kept.ThreadsZ == current.ThreadsZ &&
        kept.VectorRegisterCount == current.VectorRegisterCount && kept.Priority == current.Priority && kept.FloatMode == current.FloatMode &&
        kept.Dx10Clamp == current.Dx10Clamp && kept.DebugMode == current.DebugMode && kept.IeeeMode == current.IeeeMode &&
        kept.RequireForwardProgress == current.RequireForwardProgress && kept.HalfPrecisionOverflow == current.HalfPrecisionOverflow &&
        kept.ThreadgroupConfiguration == current.ThreadgroupConfiguration && kept.WaveSize == current.WaveSize && kept.ScratchEnable == current.ScratchEnable &&
        kept.UserScalarCount == current.UserScalarCount && kept.ThreadGroupIdXEnable == current.ThreadGroupIdXEnable &&
        kept.ThreadGroupIdYEnable == current.ThreadGroupIdYEnable && kept.ThreadGroupIdZEnable == current.ThreadGroupIdZEnable &&
        kept.ThreadGroupSizeEnable == current.ThreadGroupSizeEnable && kept.ThreadIdComponentCount == current.ThreadIdComponentCount &&
        kept.LocalDataShareSize == current.LocalDataShareSize && kept.SharedVectorRegisters == current.SharedVectorRegisters;

    public ComputeProgram GetComputeProgram(
        ComputeStageRegisters compute,
        ShaderInterfaceRegisters shaderInterface,
        uint dispatchInitiator,
        uint dimensionX,
        uint dimensionY,
        uint dimensionZ)
    {
        var program = ResolveComputeProgram(compute, dispatchInitiator, dimensionX, dimensionY, dimensionZ, gpuThreadCounts: false, out var source,
            out var systemRegisters, out var decoded);
        var kernel = decoded is not null && program.Available && !program.Consumed ? KernelFor(decoded) : null;
        var stores = kernel is null && decoded is not null && program.Available && !program.Consumed ? StoresFor(decoded) : null;
        return WithPrediction(program, kernel, stores, source, systemRegisters, compute, dimensionX, dimensionY, dimensionZ, indirect: false);
    }

    private ComputeProgram ResolveComputeProgram(ComputeStageRegisters compute, uint dispatchInitiator, uint dimensionX, uint dimensionY, uint dimensionZ,
        bool gpuThreadCounts, out ShaderSource? resolvedSource, out Gen5ComputeSystemRegisters resolvedSystemRegisters, out Gen5ShaderProgram? decoded)
    {
        using var profileScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.ProgramPreparation);
        var userData = UserData(compute.UserScalars, compute.UserScalarCount, probeWrittenRegisters: false, compute.Address, "compute").ToArray();
        var source = PrepareSource(compute.Address, ShaderStage.Compute, "compute", userData, userDataBase: 0, out _,
            allowRawCode: RawScratchKnown(compute.ScratchEnable, compute.ScratchRingSize),
            rawScratchDwords: RawScratchDwords(compute.ScratchEnable, compute.ScratchRingSize));
        var program = _programs.Decode(source);
        var systemRegisters = DecodeComputeSystemRegisters(compute);
        resolvedSource = source;
        resolvedSystemRegisters = systemRegisters;
        decoded = program;
        if (_skipRayTracing)
        {
            lock (_rayTracingComputePrograms)
            {
                if (!_rayTracingComputePrograms.TryGetValue(program, out var usesRayTracing))
                {
                    usesRayTracing = program.Instructions.Any(instruction =>
                        instruction.Opcode is "ImageBvhIntersectRay" or "ImageBvh64IntersectRay" or "ImageBvh8IntersectRay");
                    _rayTracingComputePrograms.Add(program, usesRayTracing);
                    if (usesRayTracing)
                        Console.Error.WriteLine($"[GPU][WARN][RAY_TRACING_SKIPPED] Compute dispatch skipped: hash=0x{source.Hash:X16}. " +
                            "The shader contains BVH ray-intersection instructions. Ray-traced effects can be missing or incorrect. " +
                            "Set SHARPEMU_SKIP_RT=0 before launch to disable this skip.");
                }
                if (usesRayTracing) return new ComputeProgram { Available = false };
            }
        }
        var input = ComputeStageInputResolver.Resolve(compute, source.Registered, dispatchInitiator, !_host.ComputeWave64Supported, dimensionX, dimensionY, dimensionZ,
            gpuThreadCounts);
        var dispatch = CountedDispatch(input, systemRegisters, dimensionX, dimensionY, dimensionZ, gpuThreadCounts);
        if (source.Registered.Frontend is { } frontend &&
            frontend.TryResolveImageCopy(_context, source.Registered, source.UserData, input, systemRegisters, dimensionX, dimensionY, dimensionZ,
                out var copySource, out var copyDestination))
        {
            return new ComputeProgram
            {
                Input = input,
                ImageCopy = new(copySource, copyDestination, () => CompileComputeProgram(source, input, systemRegisters, dispatch)),
            };
        }
        return CompileComputeProgram(source, input, systemRegisters, dispatch);
    }

    private ComputeProgram CompileComputeProgram(ShaderSource source, ComputeInputInfo input, Gen5ComputeSystemRegisters systemRegisters,
        DispatchBufferFootprint.Dispatch? dispatch)
    {
        using var profileScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.ProgramPreparation);
        var pushDataCursor = ComputePushDataCursor(input);
        if (!TryPrepareProgram(
            source,
            new StageCompileOptions { ComputeInfo = input, ComputeSystemRegisters = systemRegisters, ComputeDispatch = dispatch },
            ref pushDataCursor,
            out var handle,
            out var stage))
        {
            return new ComputeProgram { Available = false };
        }

        input.Stage = stage;
        return new ComputeProgram { Program = handle, Input = input };
    }

    // Thread limits the GPU writes need shader data in a buffer: a cursor at the end of the push range keeps it out.
    private static uint ComputePushDataCursor(ComputeInputInfo input) => input.IndirectThreadCounts ? PushData.DwordCount : 0u;

    // The dispatch whose GPU-loaded record counts a footprint proof bounds (DeviceRecordCountPlan); none when the thread
    // counts are in GPU memory or the initiator counts threads.
    private static DispatchBufferFootprint.Dispatch? CountedDispatch(ComputeInputInfo input, Gen5ComputeSystemRegisters systemRegisters,
        uint dimensionX, uint dimensionY, uint dimensionZ, bool gpuThreadCounts) =>
        DeviceRecordCountPlan.Enabled && !gpuThreadCounts && !input.DispatchThreadDimensions
            ? new(dimensionX, dimensionY, dimensionZ, Math.Max(input.ThreadsX, 1), Math.Max(input.ThreadsY, 1), Math.Max(input.ThreadsZ, 1),
                input.WaveSize, input.ThreadIdCount, systemRegisters)
            : null;

    private bool TryPrepareProgram(ShaderSource source, StageCompileOptions options, ref uint pushDataCursor,
        out ShaderProgram program, out ShaderStageResources stage)
    {
        if (_programs.TryGetProgramForOperation(source, options, _strictShaders, ref pushDataCursor, out program, out stage, out var rejection))
            return true;

        ReportShaderSkip(source, rejection);
        return false;
    }

    private void ReportShaderSkip(ShaderSource source, string rejection)
    {
        // No rejection: the program is still linking or translating on a worker (DeferLinking).
        UnavailableProgramTally.Note(source.Stage, source.Hash, pending: rejection.Length == 0);
        if (rejection.Length == 0)
        {
            return;
        }

        bool reported;
        lock (_reportedShaderSkips)
        {
            reported = _reportedShaderSkips.Add((source.Stage, source.Hash, source.CodeSize));
        }

        if (reported)
        {
            var tag = source.Stage == ShaderStage.Compute ? "COMPUTE_SKIPPED" : "DRAW_SKIPPED";
            Console.Error.WriteLine($"[GPU][WARN][{tag}] {rejection} " +
                "The operation was not executed. Images and FPS can be incorrect. Set SHARPEMU_STRICT_COMPUTE=1 to stop on this failure.");
        }
    }

    // The system registers that follow the user data, in the order the resource register enables them.
    public static Gen5ComputeSystemRegisters DecodeComputeSystemRegisters(ComputeStageRegisters compute)
    {
        var nextRegister = (uint)compute.UserScalarCount;
        uint? workGroupX = null;
        uint? workGroupY = null;
        uint? workGroupZ = null;
        uint? threadGroupSize = null;
        if (compute.ThreadGroupIdXEnable)
        {
            workGroupX = nextRegister++;
        }

        if (compute.ThreadGroupIdYEnable)
        {
            workGroupY = nextRegister++;
        }

        if (compute.ThreadGroupIdZEnable)
        {
            workGroupZ = nextRegister++;
        }

        if (compute.ThreadGroupSizeEnable)
        {
            threadGroupSize = nextRegister;
        }

        return new Gen5ComputeSystemRegisters(workGroupX, workGroupY, workGroupZ, threadGroupSize);
    }

    public PipelineHandle CreateGraphicsPipeline(
        ReadOnlySpan<ColorTargetState> colors,
        in DepthAttachmentState depth,
        VertexInputInfo vertexInput,
        PixelInputInfo? pixelInput,
        ContextRegisters context,
        in RenderingState rendering,
        PrimitiveTopology topology,
        bool primitiveRestartEnabled,
        bool disableBlending,
        ShaderProgram vertexProgram,
        ShaderProgram pixelProgram)
    {
        // A draw waits for a compile the host runs off this thread, outside the cache's lock: programs and pipelines of
        // other draws resolve meanwhile.
        PipelineHandle handle;
        while (!TryCreateGraphicsPipeline(colors, in depth, vertexInput, pixelInput, context, in rendering, topology,
            primitiveRestartEnabled, disableBlending, vertexProgram, pixelProgram, out handle, out var compiling))
        {
            if (compiling is null)
            {
                Thread.Sleep(1);
                continue;
            }

            _host.WaitForGraphicsPipeline(compiling);
        }

        return handle;
    }

    // compiling: the description of the compile the host still runs when this returns false.
    private bool TryCreateGraphicsPipeline(
        ReadOnlySpan<ColorTargetState> colors,
        in DepthAttachmentState depth,
        VertexInputInfo vertexInput,
        PixelInputInfo? pixelInput,
        ContextRegisters context,
        in RenderingState rendering,
        PrimitiveTopology topology,
        bool primitiveRestartEnabled,
        bool disableBlending,
        ShaderProgram vertexProgram,
        ShaderProgram pixelProgram,
        out PipelineHandle handle,
        out GraphicsPipelineDescription? compiling)
    {
        compiling = null;
        using var profileScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.PipelineCreation);
        // The lookup fills objects this thread reuses for every draw; only a new pipeline gets its own.
        var lookup = _graphicsLookup ??= new GraphicsPipelineKey
        {
            Rendering = new PipelineRenderingState(),
            VertexInput = new PipelineVertexInputState(),
            StaticParameters = new PipelineStaticParameters(),
        };
        lookup.Rendering.Reset();
        lookup.VertexInput.Reset();
        lookup.StaticParameters.Reset();
        FillGraphicsState(colors, in depth, vertexInput, pixelInput, context, in rendering, topology, primitiveRestartEnabled, disableBlending,
            vertexProgram, pixelProgram, _host.NoAttachmentSampleCounts, lookup.Rendering, lookup.StaticParameters, lookup.VertexInput);
        lookup.VertexProgramId = vertexProgram.Id;
        lookup.PixelProgramId = pixelInput is not null ? pixelProgram.Id : 0;
        lookup.Tessellation = vertexInput.Tessellation;
        if (_graphicsPipelines.TryGetValue(lookup, out handle))
        {
            return true;
        }

        profileScope.SwitchPhase(RenderPhaseProfile.Phase.PipelineSharedGateWait);
        lock (_pipelineGate)
        {
            profileScope.SwitchPhase(RenderPhaseProfile.Phase.PipelineCreation);
            if (_graphicsPipelines.TryGetValue(lookup, out handle))
            {
                return true;
            }

            // A pipeline the host is still compiling is asked for with the description that started its compile.
            if (_pendingGraphicsPipelines.TryGetValue(lookup, out var pending))
            {
                if (!_host.TryCreateGraphicsPipeline(pending.Description, out handle))
                {
                    compiling = pending.Description;
                    return false;
                }

                _pendingGraphicsPipelines.Remove(pending.Key);
                AddGraphicsPipeline(pending.Key, pending.Description, handle);
                return true;
            }

            var description = BuildGraphicsDescription(
                colors, in depth, vertexInput, pixelInput, context, in rendering, topology, primitiveRestartEnabled, disableBlending,
                vertexProgram, pixelProgram, _host.NoAttachmentSampleCounts);
            var key = KeyOf(description);
            if (RenderTrace.Enabled && RenderTrace.Pipeline())
            {
                RenderTrace.Write(
                    $"PipelineCache create graphics vertex=0x{vertexProgram.Id:X16} pixel=0x{key.PixelProgramId:X16} colors={key.Rendering.ColorCount} " +
                    $"depth={description.StaticParameters.WithDepth} samples={description.StaticParameters.Samples}");

            }

            if (!_host.TryCreateGraphicsPipeline(description, out handle))
            {
                _pendingGraphicsPipelines.Add(key, (key, description));
                compiling = description;
                return false;
            }

            AddGraphicsPipeline(key, description, handle);
            return true;
        }
    }

    // Caller holds _pipelineGate.
    private void AddGraphicsPipeline(GraphicsPipelineKey key, GraphicsPipelineDescription description, PipelineHandle handle)
    {
        _graphicsPipelines.TryAdd(key, handle);
        if (_host.ShaderPrewarm is { } prewarm && description.Tessellation is null &&
            description.VertexStage.Stage == ShaderStageKind.Vertex)
        {
            prewarm.RecordGraphics(description);
        }

        ShaderCacheCounters.CountGraphicsPipeline();
    }

    [ThreadStatic]
    private static GraphicsPipelineKey? _graphicsLookup;

    // The full static state of one graphics pipeline from the draw's targets, registers and programs.
    internal static GraphicsPipelineDescription BuildGraphicsDescription(
        ReadOnlySpan<ColorTargetState> colors,
        in DepthAttachmentState depth,
        VertexInputInfo vertexInput,
        PixelInputInfo? pixelInput,
        ContextRegisters context,
        in RenderingState rendering,
        PrimitiveTopology topology,
        bool primitiveRestartEnabled,
        bool disableBlending,
        ShaderProgram vertexProgram,
        ShaderProgram pixelProgram,
        SampleCountFlags noAttachmentSampleCounts)
    {
        var renderingState = new PipelineRenderingState();
        var parameters = new PipelineStaticParameters();
        var vertexState = new PipelineVertexInputState();
        var (vertexStage, pixelStage) = FillGraphicsState(colors, in depth, vertexInput, pixelInput, context, in rendering, topology,
            primitiveRestartEnabled, disableBlending, vertexProgram, pixelProgram, noAttachmentSampleCounts, renderingState, parameters, vertexState);
        return new GraphicsPipelineDescription
        {
            Tessellation = vertexInput.Tessellation,
            Rendering = renderingState,
            VertexInput = vertexState,
            VertexInfo = vertexInput,
            VertexProgram = vertexProgram,
            VertexStage = vertexStage,
            PixelInfo = pixelInput,
            PixelProgram = pixelProgram,
            PixelStage = pixelStage,
            StaticParameters = parameters,
        };
    }

    // Writes the pipeline state into objects in their initial state; returns the stage programs.
    private static (ShaderProgramInfo VertexStage, ShaderProgramInfo? PixelStage) FillGraphicsState(
        ReadOnlySpan<ColorTargetState> colors,
        in DepthAttachmentState depth,
        VertexInputInfo vertexInput,
        PixelInputInfo? pixelInput,
        ContextRegisters context,
        in RenderingState rendering,
        PrimitiveTopology topology,
        bool primitiveRestartEnabled,
        bool disableBlending,
        ShaderProgram vertexProgram,
        ShaderProgram pixelProgram,
        SampleCountFlags noAttachmentSampleCounts,
        PipelineRenderingState renderingState,
        PipelineStaticParameters parameters,
        PipelineVertexInputState vertexState)
    {
        if (colors.Length > PipelineStaticParameters.ColorAttachmentCount)
        {
            throw SubmissionScheduler.Fatal($"The draw binds more color attachments than a pipeline holds: count={colors.Length}.");
        }

        if (!vertexProgram.IsValid)
        {
            throw SubmissionScheduler.Fatal("The draw has no vertex program.");
        }

        var pixelActive = pixelInput is not null;
        if (pixelActive && !pixelProgram.IsValid)
        {
            throw SubmissionScheduler.Fatal("The draw has an active pixel stage without a pixel program.");
        }

        var vertexStage = vertexInput.Stage.Program ?? throw SubmissionScheduler.Fatal("The vertex stage has no program.");
        var pixelStage = pixelActive ? pixelInput!.Stage.Program ?? throw SubmissionScheduler.Fatal("The pixel stage has no program.") : null;
        var colorCount = (uint)colors.Length;
        parameters.ColorCount = colorCount;
        renderingState.ColorCount = colorCount;
        for (var index = 0; index < colors.Length; index++)
        {
            ref readonly var color = ref colors[index];
            var format = rendering.ColorAttachments[index].Format;
            if (!color.Image.IsValid || format == Format.Undefined)
            {
                throw SubmissionScheduler.Fatal($"A color attachment has no image or format: slot={color.Slot} format={format}.");
            }

            renderingState.ColorFormats[index] = format;
            // A target the pixel program never exports keeps its contents, as on hardware; the
            // host output would otherwise write an undefined value (e.g. depth-only passes that
            // leave a color target bound and export only to the null target).
            var exported = PixelExportRouting.IsSlotExported(context, color.Slot, pixelStage?.PixelColorExportMasks ?? 0, out var exportTarget) ||
                pixelStage is not null && color.Slot == ObjectIdOutput.SlotFor(context);
            var colorMask = exported ? color.Resolution.ExportMapping.ApplyMask(context.RenderTargetMaskForSlot(color.Slot)) : 0;
            parameters.SetColorMask(index, colorMask);
            if (RenderTrace.Enabled && RenderTrace.Pipeline())
            {
                RenderTrace.Write(
                    $"PipelineCache output slot={color.Slot} export={exportTarget} " +
                    $"guestMask=0x{context.RenderTargetMaskForSlot(color.Slot):X} " +
                    $"exported={(exported ? 1 : 0)} shaderMask=0x{pixelStage?.PixelColorExportMasks ?? 0:X8} " +
                    $"mapping=0x{color.Resolution.ExportMapping.Packed:X2} hostMask=0x{colorMask:X} format={(int)format}");
            }
        }

        var withDepth = depth.HasTarget;
        if (withDepth)
        {
            renderingState.DepthFormat = rendering.DepthFormat;
            renderingState.StencilFormat = rendering.StencilFormat;
        }

        var samples = rendering.Samples;
        if (colorCount == 0 && !withDepth)
        {
            samples = 1u << context.AntialiasingConfig.SampleCountLog2;
            var flag = PipelineStaticParameters.VulkanRasterizationSamples(samples);
            if (flag == 0 || (noAttachmentSampleCounts & flag) == 0)
            {
                throw SubmissionScheduler.Fatal($"The device cannot rasterize without attachments at the draw's sample count: samples={samples}.");
            }
        }
        else if (samples == 0 || ImageDescription.VulkanSampleCount(samples) == 0)
        {
            throw SubmissionScheduler.Fatal($"The draw's sample count is invalid: samples={samples}.");
        }

        var depthState = withDepth ? depth.Target.State : default;
        FillRasterization(context, topology, vertexInput.Tessellation is not null, parameters);
        parameters.PrimitiveRestartEnable = primitiveRestartEnabled;
        parameters.Samples = samples;
        // Mixed attachments: the pixel program runs per pixel into the smaller color attachments.
        parameters.ColorSamples = rendering.ColorSamples;
        parameters.SampleShadingEnable = pixelActive && samples > 1 && rendering.ColorSamples == 0 && rendering.SubstitutedColorSamples == 0 && pixelInput!.SampleShading;
        parameters.AlphaToCoverageEnable = pixelActive && context.ShaderInterface.AlphaToMask;
        parameters.WithDepth = withDepth;
        parameters.DepthBoundsTestEnable = depthState.DepthBoundsTestEnabled;
        parameters.StencilTestEnable = depthState.StencilTestEnabled;
        parameters.StencilFront = withDepth ? depthState.FrontOperations : StencilOperations.Default;
        parameters.StencilBack = withDepth ? depthState.BackOperations : StencilOperations.Default;
        for (var index = 0; index < colors.Length; index++)
        {
            var slot = colors[index].Slot;
            var blend = context.BlendControls[slot];
            var dualSource = colors.Length == 1 && pixelActive &&
                (pixelInput!.TargetOutputModes[slot] & DualSourceAlphaOutputMode) != 0;
            byte Factor(byte factor) => dualSource ? ToDualSourceFactor(factor) : factor;
            parameters.SetColorSourceBlend(index, Factor(blend.ColorSourceFactor));
            parameters.SetColorBlendFunction(index, (byte)blend.ColorFunction);
            parameters.SetColorDestinationBlend(index, Factor(blend.ColorDestinationFactor));
            parameters.SetAlphaSourceBlend(index, Factor(blend.AlphaSourceFactor));
            parameters.SetAlphaBlendFunction(index, (byte)blend.AlphaFunction);
            parameters.SetAlphaDestinationBlend(index, Factor(blend.AlphaDestinationFactor));
            parameters.SetSeparateAlphaBlend(index, blend.SeparateAlpha);
            parameters.SetBlendEnable(index, blend.Enable && !disableBlending);
            parameters.SetBlendBypass(index, ((context.ColorTargets[slot].Info >> 16) & 0x1) != 0);
        }

        FillVertexInputState(vertexInput, vertexState);
        return (vertexStage, pixelStage);
    }

    // The state a pipeline's vertex part takes besides its program: it comes from the registers, not from the draw's targets.
    private static void FillRasterization(ContextRegisters context, PrimitiveTopology topology, bool tessellated, PipelineStaticParameters parameters)
    {
        // A patch list without tessellation stages carries legacy rectangles, which are never
        // culled. Tessellated patches rasterize as ordinary triangles and keep the guest's culling.
        var rectangleList = topology == PrimitiveTopology.PatchList && !tessellated;
        var mode = context.RasterMode;
        parameters.NegativeOneToOne = !context.Clip.DirectXClipSpace;
        parameters.DepthClipEnable = context.Clip.IsZClipEnabled;
        parameters.ProvokingVertexLast = mode.ProvokingVertexLast;
        parameters.Topology = topology;
        parameters.CullBack = !rectangleList && mode.CullBack;
        parameters.CullFront = !rectangleList && mode.CullFront;
        parameters.FrontFaceClockwise = mode.FrontFaceClockwise;
        parameters.PolygonMode = ResolvePolygonMode(in mode, topology, rectangleList);
        parameters.OverRasterize = mode.OverRasterize && parameters.PolygonMode == PolygonMode.Fill &&
            topology is not (PrimitiveTopology.PointList or PrimitiveTopology.LineList or PrimitiveTopology.LineStrip);
    }

    // Lets the host compile the vertex part of a resolved draw's pipeline before the draw is recorded, beside the parts of the
    // other draws a scene brings. Rectangles and tessellated patches build theirs with the pipeline.
    internal static void StartVertexPart(IShaderPipelineHost host, ResolvedDraw record)
    {
        var programs = record.State.Programs;
        if (record.Topology == PrimitiveTopology.PatchList || programs.VertexInput.Stage.Program is not { } program) return;
        var parameters = new PipelineStaticParameters();
        FillRasterization(record.Context, record.Topology, tessellated: false, parameters);
        host.VertexProgramResolved(program, programs.Vertex.Module, parameters);
    }

    internal void StartVertexPart(ResolvedDraw record) => StartVertexPart(_host, record);

    internal static GraphicsPipelineKey KeyOf(GraphicsPipelineDescription description) => new()
    {
        Rendering = description.Rendering,
        VertexProgramId = description.VertexProgram.Id,
        PixelProgramId = description.PixelInfo is not null ? description.PixelProgram.Id : 0,
        Tessellation = description.Tessellation,
        VertexInput = description.VertexInput,
        StaticParameters = description.StaticParameters,
    };

    private static void FillVertexInputState(VertexInputInfo info, PipelineVertexInputState state)
    {
        if (info.Buffers.Length > VertexInputInfo.MaxBuffers || info.Attributes.Length > VertexInputInfo.MaxBuffers)
        {
            throw SubmissionScheduler.Fatal($"The vertex input is too large: buffers={info.Buffers.Length} attributes={info.Attributes.Length}.");
        }

        state.BindingCount = (byte)info.Buffers.Length;
        state.AttributeCount = (byte)info.Attributes.Length;
        for (var binding = 0; binding < info.Buffers.Length; binding++)
        {
            var buffer = info.Buffers[binding];
            state.Bindings[binding] = new PipelineVertexBinding(buffer.Stride, buffer.PerInstance);
        }

        for (var index = 0; index < info.Attributes.Length; index++)
        {
            var attribute = info.Attributes[index];
            if (attribute.BufferIndex < 0 || attribute.BufferIndex >= info.Buffers.Length)
            {
                throw SubmissionScheduler.Fatal($"The vertex attribute names a buffer outside the input: attribute={index} buffer={attribute.BufferIndex} buffers={info.Buffers.Length}.");
            }

            state.Attributes[index] = new PipelineVertexAttribute(attribute.OffsetBytes, (byte)attribute.BufferIndex);
        }
    }

    public PipelineHandle CreateComputePipeline(ComputeInputInfo input, ShaderProgram program)
    {
        using var profileScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.PipelineCreation);
        if (!program.IsValid)
        {
            throw SubmissionScheduler.Fatal("The dispatch has no compute program.");
        }

        var stage = input.Stage.Program ?? throw SubmissionScheduler.Fatal("The compute stage has no program.");
        var key = new ComputePipelineKey(program.Id);
        if (_computePipelines.TryGetValue(key, out var known))
        {
            return known;
        }

        profileScope.SwitchPhase(RenderPhaseProfile.Phase.PipelineSharedGateWait);
        lock (_pipelineGate)
        {
            profileScope.SwitchPhase(RenderPhaseProfile.Phase.PipelineCreation);
            if (_computePipelines.TryGetValue(key, out var cached))
            {
                return cached;
            }

            if (RenderTrace.Enabled && RenderTrace.Pipeline())
            {
                RenderTrace.Write($"PipelineCache create compute program=0x{program.Id:X16} hash=0x{stage.Hash:X16}");
            }

            var created = _host.CreateComputePipeline(new ComputePipelineDescription { Input = input, Program = program, Stage = stage });
            lock (_pipelineGate)
            {
                _computePipelines.TryAdd(key, created);
            }

            ShaderCacheCounters.CountComputePipeline();
            return created;
        }
    }

    public bool TryCreateComputePipeline(ComputeInputInfo input, ShaderProgram program, out PipelineHandle handle)
    {
        using var profileScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.PipelineCreation);
        handle = default;
        if (!program.IsValid)
        {
            throw SubmissionScheduler.Fatal("The dispatch has no compute program.");
        }

        var stage = input.Stage.Program ?? throw SubmissionScheduler.Fatal("The compute stage has no program.");
        var key = new ComputePipelineKey(program.Id);
        if (_computePipelines.TryGetValue(key, out var known))
        {
            handle = known;
            return true;
        }

        profileScope.SwitchPhase(RenderPhaseProfile.Phase.PipelineSharedGateWait);
        lock (_pipelineGate)
        {
            profileScope.SwitchPhase(RenderPhaseProfile.Phase.PipelineCreation);
            if (_computePipelines.TryGetValue(key, out var cached))
            {
                handle = cached;
                return true;
            }

            if (!_host.TryCreateComputePipeline(
                    new ComputePipelineDescription { Input = input, Program = program, Stage = stage },
                    out var created))
            {
                return false;
            }

            lock (_pipelineGate)
            {
                _computePipelines.TryAdd(key, created);
            }

            ShaderCacheCounters.CountComputePipeline();
            handle = created;
            return true;
        }
    }

    public void StartComputePipeline(ComputeInputInfo input, ShaderProgram program)
    {
        if (_host.CompilesComputePipelinesAsynchronously)
        {
            TryCreateComputePipeline(input, program, out _);
        }
    }

    public Task? GetComputePipelineCompletion(ShaderProgram program)
    {
        lock (_pipelineGate)
        {
            return _host.GetComputePipelineCompletion(program);
        }
    }

    public Task? SmallModuleCompile(ShaderProgram program)
    {
        lock (_pipelineGate)
        {
            return _host.SmallModuleCompile(program);
        }
    }

    public bool IsSlowLinkedCompile(ulong hash) => _host.ShaderPrewarm?.IsSlowLinkedCompile(hash) ?? false;

    public void RecordLinkedCompile(ulong hash, bool slow, long milliseconds) =>
        _host.ShaderPrewarm?.RecordLinkedCompile(hash, slow, milliseconds);
}

internal sealed class KeptGraphicsPrograms
{
    public GraphicsPrograms? Programs;
    public ulong ProgramsStamp;
    public ulong VertexUserDataStamp;
    public ulong PixelUserDataStamp;
    public ulong InterfaceStamp;
    public ulong PipelineStateStamp;
    public uint OutputBlend;
    public long Registrations;
    public bool PixelActive;
    public bool DepthBound;
    public DrawSampleShading SampleShading;
    public int StartInstanceUserData;
    public int BaseVertexUserData;
    public int ExportMappingCount;
    public readonly ColorComponentMap[] ExportMapping = new ColorComponentMap[RenderingState.ColorAttachmentCapacity];
}

internal sealed class KeptComputeProgram
{
    public ShaderResourcePlan? DirectPlan;
    public Direct.DirectTable? Table;
    public RegisteredShader? CodeShader;
    public (ulong Address, uint SizeBytes)[] CodeRanges = [];
    public long CodeOrder = long.MinValue;
    public int CodeStamp;
    public ComputeProgram? Program;
    public ComputeStageRegisters? Registers;
    public ShaderSource? Source;
    public Gen5ComputeSystemRegisters SystemRegisters;
    public ProgramSourceEntry? Entry;
    public ShaderPipelineCache.KernelDemand? Kernel;
    public SharpEmu.ShaderCompiler.Evaluation.Gen5EvaluableProgram? Stores;
    public long Rebinds;
    // The identity recheck turn came while one of the program's dispatches was deferred: its next dispatch on the command
    // thread resolves it from scratch.
    public bool RecheckDue;
    // The last dispatch waited for the GPU to write a word. The next one rebinds instead of comparing the kept words: only a
    // rebind serves the version whose shader reads its words itself.
    public bool WaitedForWords;
    public ProgramSourceEntry? VerifiedEntry;
    public ShaderSource? VerifiedSource;
    public volatile bool WorkerRefused;
    public long Registrations;
    public uint DispatchInitiator;
    public bool GpuThreadCounts;
    public uint DimensionX;
    public uint DimensionY;
    public uint DimensionZ;
}

internal sealed class GraphicsPairStage
{
    public uint PackedParameterMask;
    public uint PositionClipPlaneCount;
    public ProgramSourceEntry? Entry;
    public object? StaticInputs;
    public ulong Hash;
    public int UserDataCount;
    public int RequiredOutputs;
    public int StartInstance;
    public int BaseVertex;
    public ShaderFloatMode FloatMode;
    public bool PerPixelSamples;
    public ulong SampleZeroState;
    public bool ProvokingVertexLast;
    public long Registrations;
}

// One vertex/pixel program pair's memos, so pairs that alternate keep theirs.
internal sealed class GraphicsPair
{
    public readonly KeptUserData VertexUserData = new();
    public readonly KeptUserData PixelUserData = new();
    public readonly KeptVertexInput VertexInput = new();
    public readonly KeptPixelInput PixelInput = new();
    public readonly GraphicsPairStage Vertex = new();
    public readonly GraphicsPairStage Pixel = new();
    public ShaderHeaderEntry? VertexHeader;
    public ShaderHeaderEntry? PixelHeader;
}

internal sealed class KeptUserData
{
    public ulong UserDataStamp;
    public ulong ProgramsStamp;
    public uint[]? Words;
}

internal sealed class KeptVertexInput
{
    internal StageCompileOptions? CompileOptions;

    internal StageCompileOptions OptionsFor(VertexInputInfo draw, int outputs, Gen5TessellationInfo? tessellation,
        bool borrowed = false, uint packedParameterMask = 0, uint positionClipPlaneCount = 0)
    {
        // A table or clip change invalidates CompileOptions. A borrowed input is read-only
        // and can already carry a stage from a completed draw.
        if (tessellation.HasValue || Info is null || !borrowed)
            return new StageCompileOptions
            {
                VertexInfo = draw, RequiredVertexOutputCount = outputs, Tessellation = tessellation,
                PackedParameterMask = packedParameterMask, PositionClipPlaneCount = positionClipPlaneCount,
            };
        if (CompileOptions is { VertexInfo: { } previous } options && options.RequiredVertexOutputCount == outputs &&
            previous.StartInstanceUserData == draw.StartInstanceUserData && previous.BaseVertexUserData == draw.BaseVertexUserData &&
            previous.FloatMode == draw.FloatMode && options.PackedParameterMask == packedParameterMask &&
            options.PositionClipPlaneCount == positionClipPlaneCount)
            return options;
        return CompileOptions = new StageCompileOptions
        {
            VertexInfo = draw.WithoutStage(), RequiredVertexOutputCount = outputs, PackedParameterMask = packedParameterMask,
            PositionClipPlaneCount = positionClipPlaneCount,
        };
    }

    public ShaderHeaderEntry? Header;
    public VertexTableWords? Words;
    public uint PositionExportControl;
    public ClipSpaceTransform ClipSpace;
    public VertexInputInfo? Info;
}

internal sealed class KeptPixelInput
{
    public uint PackedParameterMask;
    internal StageCompileOptions? CompileOptions;

    internal StageCompileOptions OptionsFor(PixelInputInfo draw, Gen5PixelOutputBinding[] outputs, ShaderInterfaceRegisters registers,
        bool borrowed = false, DrawSampleShading sampleShading = default, bool provokingVertexLast = false)
    {
        var reuse = Info is not null && borrowed;
        if (reuse && CompileOptions is { PixelInfo: { } previous } options && previous.FloatMode == draw.FloatMode &&
            ReferenceEquals(options.PixelOutputs, outputs) && options.PixelInputEnable == registers.PixelInputEnable &&
            options.PixelInputAddress == registers.PixelInputAddress && options.PixelPerPixelSampleInputs == sampleShading.Mixed &&
            options.PixelSampleZeroState == sampleShading.SampleZero && options.PixelProvokingVertexLast == provokingVertexLast)
            return options;
        var result = new StageCompileOptions
        {
            PixelInfo = reuse ? draw.WithoutStage() : draw, PixelOutputs = outputs,
            PixelInputEnable = registers.PixelInputEnable, PixelInputAddress = registers.PixelInputAddress,
            PixelPerPixelSampleInputs = sampleShading.Mixed, PixelSampleZeroState = sampleShading.SampleZero,
            PixelProvokingVertexLast = provokingVertexLast,
        };
        if (reuse) CompileOptions = result;
        return result;
    }

    public PixelInputKey Key;
    public PixelInputInfo? Info;
    public uint InputEnable;
    public Gen5PixelOutputBinding[] Outputs = [];
    public uint AttributeCount;
    public bool DropUnwritten;
}

internal readonly record struct PixelInputKey(
    ulong InterfaceStamp,
    uint OutputBlend,
    object Header,
    long Registrations,
    uint ScratchDwords,
    ulong Hash,
    ulong ExportMappings,
    int ExportMappingCount,
    bool DepthBound,
    bool StencilBound);
