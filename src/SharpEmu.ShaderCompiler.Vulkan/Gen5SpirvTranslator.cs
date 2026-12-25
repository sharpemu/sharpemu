// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Resources;

namespace SharpEmu.ShaderCompiler.Vulkan;

public static partial class Gen5SpirvTranslator
{
    private const uint VectorRegisterCount = 512;
    private const uint LdsDwordCount = 8192;
    // Graphics stages model LDS as a per-invocation Private array rather than
    // real workgroup-shared memory. A full 32 KB Private array per vertex/pixel
    // invocation is wasteful and risks Metal compile limits, and per-invocation
    // write-then-read correctness only needs deterministic address→slot masking,
    // so a smaller array is safe.
    private const uint PrivateLdsDwordCount = 2048;
    private const uint RdnaWaveLaneCount = 32;

    internal static SpirvImageFormat DecodeStorageImageFormat(
        uint dataFormat,
        uint numberType) =>
        CompilationContext.DecodeStorageImageFormat(dataFormat, numberType);

    // Vulkan only guarantees maxComputeWorkGroupSize >= (1024, 1024, 64) and
    // maxComputeWorkGroupInvocations >= 1024, but a GNM NUM_THREAD layout can put its
    // largest axis on Z (real PS5 hardware has no such asymmetry between axes). Remap
    // logical GNM axes onto physical SPIR-V/dispatch axes so the largest logical size
    // always lands on the physical axis with the most headroom (X), and the smallest
    // lands on Z, which is the only axis with a tight guaranteed limit. This is a pure
    // function of the three thread-group sizes so the host dispatch path (which permutes
    // vkCmdDispatch's group counts the same way) can recompute it independently without
    // any shader-compiler metadata plumbing.
    //
    // Returns physicalAxisOfLogical: physicalAxisOfLogical[logical 0=X/1=Y/2=Z] is the
    // physical axis (0=X/1=Y/2=Z) that logical axis is remapped onto.
    public static int[] ComputeWorkgroupAxisOrder(uint sizeX, uint sizeY, uint sizeZ)
    {
        if (sizeZ <= 64)
        {
            return [0, 1, 2];
        }

        var sizes = new[] { sizeX, sizeY, sizeZ };
        var byDescendingSize = new[] { 0, 1, 2 };
        Array.Sort(byDescendingSize, (a, b) => sizes[b].CompareTo(sizes[a]));

        var physicalAxisOfLogical = new int[3];
        for (var physical = 0; physical < 3; physical++)
        {
            physicalAxisOfLogical[byDescendingSize[physical]] = physical;
        }

        return physicalAxisOfLogical;
    }

    public readonly record struct AuxiliaryPositionOutputs(bool PointSize, bool Layer, bool Viewport, uint ClipCount, uint CullCount)
    {
        // The output storage these take per vertex: output memory packs the clip and the cull distances four to a
        // location, as drivers do (NVIDIA accepts such programs at its 32 KiB mesh output limit).
        public uint VertexLocations => (PointSize ? 1u : 0u) + (ClipCount + 3) / 4 + (CullCount + 3) / 4;
        // The interface locations these take per vertex, which count against the output component limit: the outer vertex
        // dimension is implicit and each distance array element occupies one location, as the point size does.
        public uint InterfaceLocations => (PointSize ? 1u : 0u) + ClipCount + CullCount;
        // Mesh staging: a primitive takes its layer and viewport index from its provoking vertex, so each vertex keeps
        // that packed word in workgroup memory. The point size and distances stay private to the exporting invocation.
        public uint SharedWordsPerVertex => Layer || Viewport ? 1u : 0u;
    }

    public static AuxiliaryPositionOutputs ScanAuxPositionOutputs(Gen5ShaderProgram program, uint control) =>
        CompilationContext.ScanAuxPositionOutputs(program, control);

    // MeshAuxiliaryOutputs with the viewport index; the one-argument form keeps upstream's signature.
    public static (uint VertexLocations, bool Layer) MeshAuxiliaryOutputs(ShaderCompileRequest request, out bool viewport)
    {
        var outputs = ScanAuxPositionOutputs(request.Program, request.PositionExportControl);
        viewport = outputs.Viewport;
        return (outputs.VertexLocations, outputs.Layer);
    }

    public static int[] ComputeGroupAxisOrder(uint sizeX, uint sizeY, uint sizeZ, bool groupX, bool groupY, bool groupZ)
    {
        var order = ComputeWorkgroupAxisOrder(sizeX, sizeY, sizeZ);
        return order is [0, 1, 2] && sizeY <= 1 && sizeZ <= 1 && groupY && !groupX && !groupZ ? [1, 0, 2] : order;
    }

    private sealed partial class CompilationContext
    {
        private const int ScalarRegisterCount = 128;

        // M0. Used as the runtime index added to the register numbers encoded in
        // the V_MOVREL* instructions, and as the LDS/GDS base elsewhere.
        private const uint M0ScalarRegister = 124;

        private readonly SpirvModuleBuilder _module;
        private readonly Gen5SpirvStage _stage;
        // A tessellation evaluation stage exports positions and parameters like a vertex stage.
        private bool HasVertexOutputs => _stage is Gen5SpirvStage.Vertex or Gen5SpirvStage.TessellationEvaluation;
        private readonly IReadOnlyList<Gen5PixelOutputBinding> _pixelOutputBindings;
        private readonly bool _usesPixelValidMask;
        private readonly bool _pixelExecExcludesHelpers;

        private static readonly bool PixelLiveExec = !string.Equals(
            Environment.GetEnvironmentVariable("SHARPEMU_PS_LIVE_EXEC"), "0", StringComparison.Ordinal);
        private readonly bool _enableGraphicsSubgroupOperations;
        private readonly uint _waveLaneCount;
        private readonly IWaveLowering _waveLowering;
        private bool _guestLaneFromSubgroup;
        private readonly bool _hasIndirectControlFlow;
        private readonly Dictionary<uint, Dictionary<uint, uint>> _savedLaneValues = new();
        private readonly bool _usesBufferAtomics;
        // The program loads buffers past its wave's cache (GLC): other thread groups write what it waits for.
        private readonly bool _usesGlcBufferLoads;
        // The program walks a BVH (it has a ray intersection): a device page no buffer backs yet reads as all ones there.
        private readonly bool _walksBvh;
        private readonly bool _usesCoherentBufferPairs;
        private readonly bool _usesBufferQwordAtomics;

        // Safety valve for the PC-dispatcher loop. Each iteration executes one
        // GCN basic block; a correctly-translated shader always reaches its
        // terminal block (pc out of range -> default -> exit) well within any
        // real control flow. A mistranslated shader whose loop-exit condition is
        // wrong would otherwise spin the dispatcher forever, hanging the single
        // Metal queue and freezing every later submission (black screen, no
        // recovery). Bounding the iteration count guarantees the invocation
        // terminates instead: the effect may be wrong for that shader, but the
        // GPU never wedges. 0 disables the guard (original unbounded behaviour).
        private static readonly int _maxDispatcherSteps =
            int.TryParse(
                Environment.GetEnvironmentVariable("SHARPEMU_SHADER_MAX_STEPS"),
                out var maxSteps) && maxSteps >= 0
                ? maxSteps
                : 100_000;

        // Diagnostic coverage probe. When enabled, every selected MRT export
        // writes opaque magenta while preserving the shader's control flow,
        // EXEC mask, geometry and raster state. This separates missing
        // rasterization from valid fragments whose translated values are zero.
        private static readonly bool _forcePixelMagenta =
            string.Equals(
                Environment.GetEnvironmentVariable("SHARPEMU_FORCE_PIXEL_MAGENTA"),
                "1",
                StringComparison.Ordinal);

        // Which pixel-shader MRT export target (EXP_MRT0..7 == render-target
        // slot) is routed to the single fragment output. The offscreen draw
        // path renders one bound color target per pass, so a multi-render-target
        // (deferred G-buffer) draw compiles one pixel variant per slot, each
        // selecting that slot's export here.
        // Vertex stage only: the fragment shader paired with this vertex shader
        // declares interpolated inputs for locations 0..(this-1). Metal requires
        // every fragment input location to be written by the vertex shader, so
        // the vertex stage must export at least this many param outputs (any it
        // does not naturally export are zero-filled) or pipeline creation fails
        // with "Fragment input(s) `user(locnN)` ... not written by vertex shader".
        private readonly int _requiredVertexOutputCount;
        private readonly uint _localSizeX;
        private readonly uint _localSizeY;
        private readonly uint _localSizeZ;

        // Vulkan only guarantees maxComputeWorkGroupSize >= (1024, 1024, 64), but a GNM
        // NUM_THREAD layout can put its largest axis on Z (real hardware has no such asymmetry).
        // physicalAxisOfLogical[logical 0=X/1=Y/2=Z] gives which physical SPIR-V axis (and which
        // vkCmdDispatch group-count slot) that logical axis is remapped onto, so the largest size
        // always lands on the physical axis with the most headroom.
        private readonly int[] _physicalAxisOfLogical;
        private readonly int[] _physicalGroupAxisOfLogical;
        private readonly uint _pixelInputEnable;
        private readonly bool _pixelPerPixelSampleInputs;
        private readonly ulong _pixelSampleZero;
        private readonly uint _pixelInputAddress;
        private readonly bool _pixelFrontFaceAllBits;
        private readonly uint[] _pixelInputCntl;
        private readonly List<uint> _interfaces = [];
        private readonly Dictionary<uint, uint> _pixelInputs = [];
        private uint _pixelInputLocationMask;
        private readonly Dictionary<uint, SpirvPixelOutput> _pixelOutputs = [];
        private readonly Dictionary<uint, uint> _vertexOutputs = [];
        private readonly Dictionary<uint, SpirvVertexInput> _vertexInputsByPc = [];
        private uint _voidType;
        private uint _boolType;
        private uint _uintType;
        private uint _intType;
        private uint _longType;
        private uint _ulongType;
        private uint _steppedClock;
        private bool _fmaDeclared;
        private uint _floatType;
        private uint _vec2Type;
        private uint _vec3Type;
        private uint _vec4Type;
        private uint _uvec2Type;
        private uint _uvec3Type;
        private uint _uvec4Type;
        private uint _privateUintPointer;
        private uint _privateVec2Pointer;
        private readonly HashSet<uint> _flagVariables = [];
        private uint _runtimeBufferBiases;
        private uint _runtimeBufferStrides;
        // Individually declared registers can stay in hardware registers on hosts that spill indexed arrays.
        private readonly Dictionary<uint, uint> _scalarRegisterVariables = new();
        private readonly Dictionary<uint, uint> _vectorRegisterVariables = new();
        private uint _vectorRegisters;
        private uint _readRelativeRegister;
        private uint _readUpperRelativeRegister;
        private uint _upperRelativeVectors;
        private (uint First, uint Last) _dynamicVectorRange;
        // Only explicit diagnostic overrides synthesize export values outside the guest VGPR file.
        private readonly bool _overridePackedExport =
            Environment.GetEnvironmentVariable("SHARPEMU_FORCE_PACKED_EXPORT_STORE_ONE") == "1" ||
            Environment.GetEnvironmentVariable("SHARPEMU_FORCE_PACKED_EXPORT_ONE") == "1" ||
            Environment.GetEnvironmentVariable("SHARPEMU_FORCE_PACKED_STORE_EXEC_VALUES") == "1";
        private uint _packedHalfRegisters;
        private uint _scc;
        private uint _vcc;
        private uint _exec;
        private uint _reachedPixelExport;
        private uint _pixelDepthOutput;
        private uint _pixelStencilReference;
        // The ObjPrimID output and the fragment primitive index it adds (0 when unused).
        private SpirvPixelOutput? _objectIdOutput;
        private uint _objectIdPrimitiveInput;
        private uint _pixelValidMaskActive;
        private uint _programCounter;
        private uint _programActive;
        private readonly bool _canExpandLaunchMask;
        private bool _partialExecAtEntry;
        private bool PadPartialWave => _canExpandLaunchMask && HalfWaveThreadCount % 64 != 0 &&
            _waveLowering is (EmulatedWave64Lowering or HalfWave64Lowering) && UsesSubgroupOperations();
        private uint _iterationGuard;
        // One-lane waves only have lane 0 of each VGPR. Other lanes that the program spills
        // SGPRs into with V_WRITELANE and reads back with V_READLANE live here, keyed by
        // (VGPR, lane).
        private readonly Dictionary<(uint Register, uint Lane), uint> _laneSpillSlots = new();
        private uint _globalBuffers;
        private uint _globalBufferPairs;
        private uint _globalBufferQwords;
        private uint _gfx10BufferFormatTable;
        private uint _storageBlockPointer;
        private uint _storagePairBlockPointer;
        private uint _storageUintPointer;
        private uint _storageUvec2Pointer;
        private uint _lds;
        private uint _ldsRingBase;
        // A compute LDS larger than the device's shared memory: the slot buffer (LocalDataShareSpill) and the first dword of
        // the workgroup's slot.
        private uint _ldsSpill;
        private uint _ldsSpillBase;
        private readonly HashSet<uint> _alignedPointers = new();
        private bool _ldsPrivate;
        private uint _ldsElementPointer;
        private uint _lds64ElementPointer;
        private uint _ldsDwordMask;
        // The guest's LDS allocation in dwords (compute LDS_SIZE, mesh LDS), 0 when unknown; it excludes host padding and wave
        // exchange words. The hardware returns 0 for a DS read at or above it (a negative address too) and drops such a write.
        private uint _ldsGuestDwords;
        private uint _scratch;
        private uint _scratchElementPointer;
        private uint _scratchDwordCount;
        private uint _ldsDwordCount;
        private uint _positionOutput;
        private uint _pointSizeOutput;
        private uint _clipDistanceOutput;
        private uint _cullDistanceOutput;
        private uint _layerOutput;
        private uint _viewportIndexOutput;
        private uint _clipDistanceCount;
        private uint _invalidPositionClipDistance = uint.MaxValue;
        private uint _cullDistanceCount;
        private uint _vertexIndexInput;
        private uint _instanceIndexInput;
        private uint _baseInstanceInput;
        private uint _baseVertexInput;
        private uint _fragCoordInput;
        private uint _localInvocationIdInput;
        private uint _localInvocationIndexInput;
        private uint _workGroupIdInput;
        private uint _pushConstantUintPointer;
        private uint _subgroupInvocationIdInput;
        private uint _glsl;
        private bool _declaredImageInt64Extension;

        private enum ImageComponentKind
        {
            Float,
            Sint,
            Uint,
            // 64-bit unsigned texels, which only image atomics address.
            Uint64,
        }

        private enum VertexInputComponentKind
        {
            Float,
            Sint,
            Uint,
        }

        private readonly record struct SpirvImageResource(
            uint Variable,
            uint ImageType,
            uint ObjectType,
            uint ComponentType,
            uint VectorType,
            ImageComponentKind ComponentKind,
            bool IsStorage,
            bool Arrayed,
            bool Cube = false,
            bool Multisampled = false,
            SpirvImageDim Dimension = SpirvImageDim.Dim2D,
            uint ConversionFormat = 0,
            uint ShaderSwizzle = 0,
            int EmulatedCompareFunction = -1,
            int ResourceIndex = -1,
            // The slot of the image's store channel map in shader data (RuntimeImageSwizzle.Slot), or -1 when its stores
            // keep the select of the module.
            int SwizzleSlot = -1,
            uint CompareSampler = 0,
            uint SamplerValue = 0,
            bool NonUniformImage = false);

        private readonly record struct SpirvVertexInput(
            uint Variable,
            uint Type,
            uint ComponentType,
            uint ComponentCount,
            VertexInputComponentKind ComponentKind,
            uint NumberFormat,
            uint DestinationSelect);

        private readonly record struct SpirvPixelOutput(
            uint Variable,
            uint Type,
            Gen5PixelOutputKind Kind,
            Gen5ColorComponentMapping ComponentMapping,
            uint DualSourceAlphaVariable = 0,
            Gen5PixelExportFormat ExportFormat = Gen5PixelExportFormat.Float16);

        public bool TryCompile(out Gen5SpirvShader shader, out string error, ref ShaderTranslationProfile.Scope profile)
        {
            shader = default!;
            if (_computeSharedMemoryError is not null)
            {
                error = _computeSharedMemoryError;
                return false;
            }

            error = string.Empty;
            try
            {
                if (Environment.GetEnvironmentVariable(
                        "SHARPEMU_TRACE_TITLE_INTERFACE") == "1" &&
                    _request.Program.Address is 0x0000000500780000ul or
                        0x0000000500781200ul)
                {
                    Console.Error.WriteLine(
                        $"[AGC][TITLE-INTERFACE] stage={_stage} " +
                        $"address=0x{_request.Program.Address:X16} " +
                        $"required_vertex_outputs={_requiredVertexOutputCount} " +
                        $"ps_ena=0x{_pixelInputEnable:X8} ps_addr=0x{_pixelInputAddress:X8}");
                    foreach (var instruction in _request.Program.Instructions)
                    {
                        if (instruction.Control is Gen5ExportControl export)
                        {
                            Console.Error.WriteLine(
                                $"[AGC][TITLE-INTERFACE] pc=0x{instruction.Pc:X4} " +
                                $"export_target={export.Target} mask=0x{export.EnableMask:X} " +
                                $"compressed={export.Compressed} src=[" +
                                string.Join(',', instruction.Sources) + "]");
                        }
                        else if (instruction.Control is Gen5InterpolationControl interpolation)
                        {
                            Console.Error.WriteLine(
                                $"[AGC][TITLE-INTERFACE] pc=0x{instruction.Pc:X4} " +
                                $"attribute={interpolation.Attribute} " +
                                $"channel={interpolation.Channel} dst=[" +
                                string.Join(',', instruction.Destinations) + "]");
                        }

                    }
                }

                profile.Switch(ShaderTranslationProfile.Part.Blocks);
                var blocks = BuildBlocks(_request.Program.Instructions,
                    _stage == Gen5SpirvStage.Mesh || _request.CooperativeWave64Workgroup, _request.CooperativeWave64Workgroup);
                profile.Switch(ShaderTranslationProfile.Part.FlowAnalysis);
                ShaderTranslationProfile.RecordBlocks(_request.Program.Instructions.Count, blocks.Count);
                // Mesh blocks use their own barrier convergence path.
                var structuredForward = _stage != Gen5SpirvStage.Mesh && !_request.CooperativeWave64Workgroup && StructuredForwardBlocks &&
                    blocks.Count != 0 && TryBuildLoopRegions(blocks, out _loopLatchByHeader);
                if (blocks.Count == 0)
                {
                    error = "shader contains no executable blocks";
                    return false;
                }

                _directMeshBlocks = CanEmitDirectMeshBlocks(blocks);
                FindLocalComparisonPredicates(blocks);
                profile.Switch(ShaderTranslationProfile.Part.Declarations);
                DeclareModule();
                var functionType = _module.TypeFunction(_voidType);
                var main = _module.BeginFunction(_voidType, functionType);
                _module.AddName(main, "main");
                _module.AddLabel();
                if (_stage == Gen5SpirvStage.Pixel &&
                    Environment.GetEnvironmentVariable(
                        "SHARPEMU_FORCE_TITLE_EARLY_COLOR") == "1" &&
                    _request.Program.Address == 0x0000000500781200ul)
                {
                    var earlyOutput = _pixelOutputs
                        .OrderBy(static pair => pair.Key)
                        .Select(static pair => pair.Value)
                        .First();
                    var earlyColor = earlyOutput.Kind switch
                    {
                        Gen5PixelOutputKind.Float =>
                            _module.AddInstruction(
                                SpirvOp.CompositeConstruct,
                                earlyOutput.Type,
                                Float(1f),
                                Float(0f),
                                Float(1f),
                                Float(1f)),
                        Gen5PixelOutputKind.Sint =>
                            _module.ConstantNull(earlyOutput.Type),
                        _ => _module.ConstantNull(earlyOutput.Type),
                    };
                    Store(earlyOutput.Variable, earlyColor);
                    _module.AddStatement(SpirvOp.Return);
                    _module.AddLabel();
                }
                profile.Switch(ShaderTranslationProfile.Part.InitialState);
                InitializeStorageBlockLengths();
                InitializeDeviceAddressFallback();
                EmitInitialState();
                EmitLdsSpillBase();
                profile.Switch(ShaderTranslationProfile.Part.Emission);
                var structuredReason = "structuring off";
                var structuredBlocks = blocks;
                var mayStructure = !_request.CooperativeWave64Workgroup && !_directMeshBlocks && _stage != Gen5SpirvStage.Mesh &&
                    StructuredControlFlow && blocks.Count > 0;
                var structuredProgram = mayStructure && TryStructureProgram(blocks, emit: false, out structuredReason);
                if (mayStructure && !structuredProgram && TryReorderBlocks(blocks, out structuredBlocks))
                {
                    _anyForwardBranch = true;
                    structuredProgram = TryStructureProgram(structuredBlocks, emit: false, out structuredReason);
                }

                ShaderTranslationProfile.RecordFlow(
                    _request.CooperativeWave64Workgroup ? "cooperative" : _directMeshBlocks ? "mesh" :
                    structuredProgram ? (ReferenceEquals(structuredBlocks, blocks) ? "structured" : "reordered") :
                    structuredForward ? "forward" : "dispatcher",
                    structuredReason, _request.Program.Instructions.Count, blocks.Count);
                if (_request.CooperativeWave64Workgroup)
                {
                    // The waves of a merged hull branch independently and meet at its barriers.
                    if (!TryEmitCooperativeDispatcher(blocks, out error)) return false;
                }
                else if (_directMeshBlocks)
                {
                    if (!TryEmitDirectMeshBlocks(blocks, out error)) return false;
                }
                else if (structuredProgram)
                {
                    // As the dispatcher does before its first block: an out-of-bounds invocation runs nothing.
                    var runLabel = _module.AllocateId();
                    var doneLabel = _module.AllocateId();
                    var isActive = Load(_boolType, _programActive);
                    _module.AddStatement(SpirvOp.SelectionMerge, doneLabel, 0);
                    _module.AddStatement(SpirvOp.BranchConditional, isActive, runLabel, doneLabel);
                    _module.AddLabel(runLabel);
                    if (!TryStructureProgram(structuredBlocks, emit: true, out error))
                    {
                        return false;
                    }

                    _module.AddStatement(SpirvOp.Branch, doneLabel);
                    _module.AddLabel(doneLabel);
                }
                else if (structuredForward)
                {
                    // Keep structured control flow so the driver can promote local registers.
                    PlanOutlinedCallBodies(blocks);
                    BeginOutlinedCallBodies();
                    var structuredMerge = _module.AllocateId();
                    if (!TryEmitStructuredRange(blocks, 0, blocks.Count - 1, -1, out error))
                    {
                        return false;
                    }

                    _module.AddStatement(SpirvOp.Branch, structuredMerge);
                    _module.AddLabel(structuredMerge);
                }
                else if (!TryEmitDispatchedBlocks(blocks, out error))
                {
                    return false;
                }
                profile.Switch(ShaderTranslationProfile.Part.Finalization);
                FlushDeviceAddressFault();
                if (_stage == Gen5SpirvStage.Pixel &&
                    Environment.GetEnvironmentVariable(
                        "SHARPEMU_TRACE_TITLE_SHADER_STATE") == "1" &&
                    _request.Program.Address == 0x0000000500781200ul)
                {
                    var stateOutput = _pixelOutputs
                        .OrderBy(static pair => pair.Key)
                        .Select(static pair => pair.Value)
                        .FirstOrDefault(static output =>
                            output.Kind == Gen5PixelOutputKind.Float);
                    if (stateOutput.Variable != 0)
                    {
                        uint EncodeBool(uint condition) =>
                            _module.AddInstruction(
                                SpirvOp.Select,
                                _floatType,
                                condition,
                                Float(1f),
                                Float(0f));

                        Store(
                            stateOutput.Variable,
                            _module.AddInstruction(
                                SpirvOp.CompositeConstruct,
                                stateOutput.Type,
                                EncodeBool(Load(_boolType, _exec)),
                                EncodeBool(IsWaveMaskActive(LoadS64(52))),
                                EncodeBool(Load(_boolType, _reachedPixelExport)),
                                Float(1f)));
                    }

                    StoreS64(
                        126,
                        _module.Constant64(_ulongType, 1));
                }
                if (_stage == Gen5SpirvStage.Pixel)
                {
                    // EXP.VM publishes EXEC as the pixel-valid mask. EXEC may
                    // subsequently be restored for control-flow convergence,
                    // so the final EXEC value is not the fragment-validity
                    // decision. Programs without VM retain the old EXEC
                    // fallback so malformed shaders still fail conservatively.
                    var returnLabel = _module.AllocateId();
                    var killLabel = _module.AllocateId();
                    // Materialize the condition before SelectionMerge: SPIR-V
                    // requires the merge instruction to be immediately followed
                    // by its structured branch terminator.
                    var laneActive = Load(
                        _boolType,
                        _usesPixelValidMask ? _pixelValidMaskActive : _exec);
                    _module.AddStatement(
                        SpirvOp.SelectionMerge,
                        returnLabel,
                        0);
                    _module.AddStatement(
                        SpirvOp.BranchConditional,
                        laneActive,
                        returnLabel,
                        killLabel);
                    _module.AddLabel(killLabel);
                    _module.AddStatement(SpirvOp.Kill);
                    _module.AddLabel(returnLabel);
                }

                if (_stage == Gen5SpirvStage.Mesh)
                {
                    CommitMeshOutputs();
                }

                if (_request.TessellationHull is not null && _request.Program.TessellationRegisters.LocalDataRing)
                {
                    EmitLocalDataRingStore();
                }

                _module.AddStatement(SpirvOp.Return);
                _module.EndFunction();
                if (!TryEmitOutlinedCallBodies(blocks, out error))
                {
                    return false;
                }

                // After every function that may call it.
                EmitRayIntersectFunction();
                EmitBoxPlaneFunction();
                EmitTypedElementDecoder();
                EmitPackedF16FusedMultiplyAddFunction();
                EmitCallRecordSearch();
                EmitDeviceRangeFunctions();
                EmitDeviceDwordFunction();
                EmitRelativeRegisterReader(_readRelativeRegister, _vectorRegisterVariables);
                EmitRelativeRegisterReader(_readUpperRelativeRegister, _upperVectorRegisterVariables);
                EmitBoundFormatStoreFunctions();
                EmitBoundFormatLoadFunctions();
                EmitMaskedStoreFunctions();
                // Last: any function above may store through a device address.
                EmitDeviceWriteMarkFunction();

                var model = _stage switch
                {
                    Gen5SpirvStage.Vertex => SpirvExecutionModel.Vertex,
                    Gen5SpirvStage.TessellationEvaluation => SpirvExecutionModel.TessellationEvaluation,
                    Gen5SpirvStage.Pixel => SpirvExecutionModel.Fragment,
                    Gen5SpirvStage.Mesh => SpirvExecutionModel.MeshExt,
                    _ => SpirvExecutionModel.GLCompute,
                };
                _module.AddEntryPoint(model, main, "main", _interfaces);
                if (_stage == Gen5SpirvStage.TessellationEvaluation)
                {
                    EmitTessellationExecutionModes(main);
                }
                if (_request.ShaderSignedZeroInfNanPreserveFloat32Supported)
                {
                    _module.AddExecutionMode(
                        main,
                        SpirvExecutionMode.SignedZeroInfNanPreserve,
                        32);
                }
                if (_boxRoundingModeRte)
                {
                    _module.AddCapability(SpirvCapability.RoundingModeRte);
                    _module.AddExecutionMode(main, SpirvExecutionMode.RoundingModeRte, 32);
                }
                if (_halfType != 0)
                {
                    _module.AddExecutionMode(main, SpirvExecutionMode.RoundingModeRte, 16);
                    _module.AddExecutionMode(main, SpirvExecutionMode.DenormPreserve, 16);
                    _module.AddExecutionMode(main, SpirvExecutionMode.SignedZeroInfNanPreserve, 16);
                }
                if (_stage == Gen5SpirvStage.Pixel)
                {
                    _module.AddExecutionMode(main, SpirvExecutionMode.OriginUpperLeft);
                    // Rejected fragments must not write guest buffers or storage images.
                    if (_request.PixelEarlyDepth)
                    {
                        _module.AddExecutionMode(main, SpirvExecutionMode.EarlyFragmentTests);
                    }
                    if (_pixelStencilReference != 0)
                    {
                        _module.AddExecutionMode(main, SpirvExecutionMode.StencilRefReplacingExt);
                    }
                    if (_pixelDepthOutput != 0)
                    {
                        _module.AddExecutionMode(main, SpirvExecutionMode.DepthReplacing);
                    }
                }
                else if (_stage == Gen5SpirvStage.Compute)
                {
                    var logicalSizes = new[] { _localSizeX, _localSizeY, _localSizeZ };
                    var physicalSizes = new uint[3];
                    for (var logical = 0; logical < 3; logical++)
                    {
                        physicalSizes[_physicalAxisOfLogical[logical]] = logicalSizes[logical];
                    }

                    if (_pairedLanes)
                    {
                        _module.AddExecutionMode(main, SpirvExecutionMode.LocalSize, PairedHostThreadCount(), 1, 1);
                    }
                    else if (PadPartialWave)
                    {
                        _module.AddExecutionMode(main, SpirvExecutionMode.LocalSize, 32, 2 * ((HalfWaveThreadCount + 63) / 64), 1);
                    }
                    else if (UsesHalfWaveSubgroups && physicalSizes[0] % 32 != 0)
                    {
                        _module.AddExecutionMode(main, SpirvExecutionMode.LocalSize, 32, (HalfWaveThreadCount + 31) / 32, 1);
                    }
                    else
                    {
                        _module.AddExecutionMode(
                            main,
                            SpirvExecutionMode.LocalSize,
                            physicalSizes[0],
                            physicalSizes[1],
                            physicalSizes[2]);
                    }
                }
                else if (_stage == Gen5SpirvStage.Mesh)
                {
                    _module.AddExecutionMode(
                        main,
                        SpirvExecutionMode.LocalSize,
                        _pairedMeshLanes ? _localSizeX / 2 : _localSizeX,
                        _localSizeY,
                        _localSizeZ);
                    AddMeshExecutionModes(main);
                }

                var attributeCount = HasVertexOutputs
                    ? (uint)_vertexOutputs.Count
                    : (uint)_pixelInputs.Count;
                profile.Switch(ShaderTranslationProfile.Part.Serialization);
                shader = new Gen5SpirvShader(_module.Build(spirv16: UsesHalfWaveSubgroups || UsesFullPairedSubgroups), attributeCount)
                {
                    InputLocationMask = _stage == Gen5SpirvStage.Pixel ? _pixelInputLocationMask : null,
                };
                return true;
            }
            catch (Exception exception)
            {
                error = exception.Message;
                return false;
            }
        }

        private void DeclareModule()
        {
            _module.AddCapability(SpirvCapability.Shader);
            if (_request.ShaderSignedZeroInfNanPreserveFloat32Supported)
            {
                _module.AddExtension("SPV_KHR_float_controls");
                _module.AddCapability(SpirvCapability.SignedZeroInfNanPreserve);
            }
            if (_stage == Gen5SpirvStage.Mesh)
            {
                _module.AddExtension("SPV_EXT_mesh_shader");
                _module.AddCapability(SpirvCapability.MeshShadingExt);
            }
            _module.AddCapability(SpirvCapability.Int64);
            _module.AddCapability(SpirvCapability.ImageQuery);
            if (UsesSubgroupOperations())
            {
                _module.AddCapability(SpirvCapability.GroupNonUniform);
                _module.AddCapability(SpirvCapability.GroupNonUniformBallot);

                if (UsesSubgroupShuffle())
                {
                    _module.AddCapability(SpirvCapability.GroupNonUniformShuffle);
                }

                // With SubgroupVotesAsBallots every wave-wide test is a ballot (SubgroupVoteAny).
                if (!_request.SubgroupVotesAsBallots && (UsesWaveControl() || _stage == Gen5SpirvStage.Mesh))
                {
                    _module.AddCapability(SpirvCapability.GroupNonUniformVote);
                }

            }

            _glsl = _module.ImportExtInst("GLSL.std.450");
            _voidType = _module.TypeVoid();
            _boolType = _module.TypeBool();
            _uintType = _module.TypeInt(32, signed: false);
            _intType = _module.TypeInt(32, signed: true);
            _longType = _module.TypeInt(64, signed: true);
            _ulongType = _module.TypeInt(64, signed: false);
            _floatType = _module.TypeFloat(32);
            _vec2Type = _module.TypeVector(_floatType, 2);
            _vec3Type = _module.TypeVector(_floatType, 3);
            _vec4Type = _module.TypeVector(_floatType, 4);
            _uvec2Type = _module.TypeVector(_uintType, 2);
            _uvec3Type = _module.TypeVector(_uintType, 3);
            _uvec4Type = _module.TypeVector(_uintType, 4);
            _privateUintPointer =
                _module.TypePointer(SpirvStorageClass.Private, _uintType);
            _privateVec2Pointer =
                _module.TypePointer(SpirvStorageClass.Private, _vec2Type);

            if (_request.Program.Instructions.Any(static instruction => instruction.Opcode.StartsWith("VMovrel", StringComparison.Ordinal)))
            {
                _dynamicVectorRange = DynamicVectorRange(_request.Program);
                var dynamicMoves = _request.Program.Instructions.Where(instruction =>
                    instruction.Opcode.StartsWith("VMovrel", StringComparison.Ordinal) &&
                    !TryGetMoveRelativeOffsets(instruction.Pc, out _)).ToArray();
                if (dynamicMoves.Length != 0 && dynamicMoves.All(static move => move.Opcode == "VMovrelsB32"))
                {
                    _readRelativeRegister = _module.AllocateId();
                    if (_pairedLanes || _pairedMeshLanes) _readUpperRelativeRegister = _module.AllocateId();
                }
                else if (_stage != Gen5SpirvStage.Mesh && dynamicMoves.Length != 0)
                {
                    var array = _module.TypeArray(_uintType, _dynamicVectorRange.Last - _dynamicVectorRange.First + 1);
                    _vectorRegisters = DeclarePrivateValue(array);
                    if (_pairedLanes) _upperRelativeVectors = DeclarePrivateValue(array);
                }
            }

            // Keep scalar state in uint variables, matching upstream's flag load/store conversion.
            uint Flag(bool initialValue)
            {
                var variable = _module.AddGlobalVariable(_privateUintPointer, SpirvStorageClass.Private, UInt(initialValue ? 1u : 0u));
                _flagVariables.Add(variable);
                return variable;
            }

            _scc = Flag(false);
            _vcc = Flag(false);
            _exec = Flag(true);
            DeclarePairedLaneFlags(_vcc, _exec, Flag);
            // Only the title-shader trace reads it; elsewhere it would be a write-only Private
            // global, and AMD's driver crashes linking stages that carry an unused one.
            if (TraceTitleShaderState)
            {
                _reachedPixelExport = Flag(false);
            }

            if (_usesPixelValidMask)
            {
                _pixelValidMaskActive = Flag(true);
            }
            _programCounter = _module.AddGlobalVariable(
                _privateUintPointer,
                SpirvStorageClass.Private,
                _module.Constant(_uintType, 0));
            _programActive = Flag(true);
            _waveLowering.DeclareFunctionResources();
            foreach (var slot in FindLaneSpillSlots())
            {
                var variable = _module.AddGlobalVariable(_privateUintPointer, SpirvStorageClass.Private, _module.Constant(_uintType, 0));
                _interfaces.Add(variable);
                _module.AddName(variable, $"v{slot.Register}_lane{slot.Lane}");
                _laneSpillSlots.Add(slot, variable);
            }

            _interfaces.Add(_scc);
            _interfaces.Add(_vcc);
            _interfaces.Add(_exec);
            if (_reachedPixelExport != 0)
            {
                _interfaces.Add(_reachedPixelExport);
            }

            if (_pixelValidMaskActive != 0)
            {
                _interfaces.Add(_pixelValidMaskActive);
                _module.AddName(_pixelValidMaskActive, "pixelValidMaskActive");
            }
            _interfaces.Add(_programCounter);
            _interfaces.Add(_programActive);
            if (_request.CallRecordImageByMemoryIndex.Count != 0 || _request.CallRecordSamplerByMemoryIndex.Count != 0)
            {
                _callRecordRow = _module.AddGlobalVariable(_privateUintPointer, SpirvStorageClass.Private, _module.Constant(_uintType, uint.MaxValue));
                _module.AddName(_callRecordRow, "callRecordRow");
                _interfaces.Add(_callRecordRow);
            }

            if (_sharedCalls is not null)
            {
                _callSlot = _module.AddGlobalVariable(_privateUintPointer, SpirvStorageClass.Private, _module.Constant(_uintType, 0));
                _module.AddName(_callSlot, "callSlot");
                _interfaces.Add(_callSlot);
                if (_sharedCalls.Lookups.Count != 0)
                {
                    _callGroup = _module.AddGlobalVariable(_privateUintPointer, SpirvStorageClass.Private, _module.Constant(_uintType, 0));
                    _module.AddName(_callGroup, "callGroup");
                    _interfaces.Add(_callGroup);
                }
            }

            {
                DeclareLayoutBindings();
                DeclareScratch();
                DeclareLds();
                _waveLowering.DeclareResources();
                DeclareStageInterface();
                DeclarePairedMeshRegisters();
                return;
            }
        }

        private void DeclareScratch()
        {
            if (!_request.Program.Instructions.Any(static instruction =>
                    instruction.Opcode.StartsWith("Scratch", StringComparison.Ordinal) ||
                    instruction.Opcode.StartsWith("Flat", StringComparison.Ordinal)))
            {
                return;
            }

            _scratchDwordCount = Math.Max(_request.ScratchDwords, 1u);
            var arrayType = _module.TypeArrayDistinct(_uintType, _scratchDwordCount);
            var arrayPointer = _module.TypePointer(SpirvStorageClass.Private, arrayType);
            _scratchElementPointer = _module.TypePointer(SpirvStorageClass.Private, _uintType);
            _scratch = _module.AddGlobalVariable(
                arrayPointer,
                SpirvStorageClass.Private,
                _module.ConstantNull(arrayType));
            _interfaces.Add(_scratch);
            _module.AddName(_scratch, "scratch");
            DeclarePairedScratch(arrayPointer, arrayType);
        }

        // An allocation above 32 KB keeps its declared size, up to what the device's shared memory holds: cut to 32 KB, the
        // addresses above it wrapped onto the bottom of LDS (a flat store there was dropped and a read returned other data).
        // It is not rounded up to a power of two, so it takes the same shared memory on every device that holds it.
        private uint ComputeLdsGuestDwordCount()
        {
            var declared = _request.LocalDataShareDwords;
            if (declared == 0)
            {
                return LdsDwordCount;
            }

            if (UsesLdsSpill)
            {
                return Math.Min(System.Numerics.BitOperations.RoundUpToPowerOf2(declared), LocalDataShareSpill.SlotDwords);
            }

            return ComputeLdsSharedDwords(declared, _request.MaxComputeSharedMemoryBytes);
        }

        // The host binds the slot buffer when the declared LDS does not fit the device (LocalDataShareSpill.Required).
        private bool UsesLdsSpill =>
            _stage == Gen5SpirvStage.Compute && _request.Bindings.Find(DescriptorBindingKind.LocalDataShareSpill) is not null;

        // The storage classes an LDS barrier or atomic orders: workgroup memory, and uniform memory for an LDS in the slot buffer.
        private uint LdsMemorySemantics => _ldsSpillBase != 0 || _meshLocalDataSlot != 0 ? 0x140u : 0x100u;

        private void DeclareLds()
        {
            var ring = _request.Program.TessellationRegisters.LocalDataRing && _request.Bindings.UsesTessellationData;
            if (!UsesLds() || !ring && TryDeclareLaneLdsSlots())
            {
                return;
            }

            if (ring && _stage == Gen5SpirvStage.TessellationEvaluation)
            {
                _ldsRingBase = _module.AddGlobalVariable(_module.TypePointer(SpirvStorageClass.Private, _ulongType),
                    SpirvStorageClass.Private, _module.Constant64(_ulongType, 0));
                _module.AddName(_ldsRingBase, "ldsRingBase");
                _interfaces.Add(_ldsRingBase);
                _ldsElementPointer = _physicalUintPointer;
                _ldsPrivate = true;
                return;
            }

            if (UsesLdsSpill)
            {
                _ldsDwordCount = ComputeLdsGuestDwordCount();
                _ldsDwordMask = _ldsDwordCount - 1;
                _ldsGuestDwords = Math.Min(_request.LocalDataShareDwords, _ldsDwordCount);
                _ldsElementPointer = _storageUintPointer;
                _ldsSpillBase = _module.AddGlobalVariable(_privateUintPointer, SpirvStorageClass.Private, UInt(0));
                _module.AddName(_ldsSpillBase, "ldsSpillBase");
                _interfaces.Add(_ldsSpillBase);
                return;
            }

            // Compute and mesh share LDS across invocations. Other graphics
            // stages keep their DS scratch private to each invocation.
            var storageClass = _stage is Gen5SpirvStage.Compute or Gen5SpirvStage.Mesh
                ? SpirvStorageClass.Workgroup
                : SpirvStorageClass.Private;
            _ldsPrivate = storageClass == SpirvStorageClass.Private;
            var dwordCount = _stage == Gen5SpirvStage.Mesh
                ? _request.Mesh?.LocalDataShareDwords ?? 0
                : _stage == Gen5SpirvStage.Compute ? ComputeLdsGuestDwordCount() : PrivateLdsDwordCount;
            if (dwordCount == 0)
            {
                throw new InvalidOperationException("The mesh program uses LDS without a declared allocation.");
            }
            _ldsDwordCount = dwordCount;
            _ldsDwordMask = dwordCount - 1;
            if (_stage == Gen5SpirvStage.Mesh && _request.Bindings.UsesMeshLocalDataPool)
            {
                _ldsGuestDwords = dwordCount;
                DeclareMeshLocalDataPool();
                return;
            }

            _ldsGuestDwords = _stage switch
            {
                Gen5SpirvStage.Mesh => dwordCount,
                Gen5SpirvStage.Compute => Math.Min(_request.LocalDataShareDwords, dwordCount),
                _ => 0,
            };
            var arrayDwordCount = _stage == Gen5SpirvStage.Mesh ? dwordCount : _waveLowering.ReserveLdsDwords(dwordCount);

            var ldsArrayType = _module.TypeArray(_uintType, arrayDwordCount);
            var ldsPointer = _module.TypePointer(storageClass, ldsArrayType);
            _ldsElementPointer = _module.TypePointer(storageClass, _uintType);
            _lds64ElementPointer = _module.TypePointer(storageClass, _ulongType);
            _lds = storageClass == SpirvStorageClass.Workgroup
                ? _module.AddGlobalVariable(ldsPointer, storageClass)
                : _module.AddGlobalVariable(
                    ldsPointer,
                    storageClass,
                    _module.ConstantNull(ldsArrayType));
            _module.AddName(_lds, "lds");
            _interfaces.Add(_lds);
        }

        internal static SpirvImageFormat DecodeStorageImageFormat(
            uint dataFormat,
            uint numberType) =>
            (dataFormat, numberType) switch
            {
                (1, 0 or 9) => SpirvImageFormat.R8,
                (1, 1) => SpirvImageFormat.R8Snorm,
                (1, 4) => SpirvImageFormat.R8ui,
                (1, 5) => SpirvImageFormat.R8i,
                (2, 0) => SpirvImageFormat.R16,
                (2, 1) => SpirvImageFormat.R16Snorm,
                (2, 4) => SpirvImageFormat.R16ui,
                (2, 5) => SpirvImageFormat.R16i,
                (2, 7) => SpirvImageFormat.R16f,
                (3, 0 or 9) => SpirvImageFormat.Rg8,
                (3, 1) => SpirvImageFormat.Rg8Snorm,
                (3, 4) => SpirvImageFormat.Rg8ui,
                (3, 5) => SpirvImageFormat.Rg8i,
                (4, 4) => SpirvImageFormat.R32ui,
                (4, 5) => SpirvImageFormat.R32i,
                (4, 7) => SpirvImageFormat.R32f,
                (5, 0) => SpirvImageFormat.Rg16,
                (5, 1) => SpirvImageFormat.Rg16Snorm,
                (5, 4) => SpirvImageFormat.Rg16ui,
                (5, 5) => SpirvImageFormat.Rg16i,
                (5, 7) => SpirvImageFormat.Rg16f,
                (6 or 7, 7) => SpirvImageFormat.R11fG11fB10f,
                (8 or 9, 0) => SpirvImageFormat.Rgb10A2,
                (8 or 9, 4) => SpirvImageFormat.Rgb10A2ui,
                (10, 0 or 9) => SpirvImageFormat.Rgba8,
                (10, 1) => SpirvImageFormat.Rgba8Snorm,
                (10, 4) => SpirvImageFormat.Rgba8ui,
                (10, 5) => SpirvImageFormat.Rgba8i,
                (11, 4) => SpirvImageFormat.Rg32ui,
                (11, 5) => SpirvImageFormat.Rg32i,
                (11, 7) => SpirvImageFormat.Rg32f,
                (12, 0) => SpirvImageFormat.Rgba16,
                (12, 1) => SpirvImageFormat.Rgba16Snorm,
                (12, 4) => SpirvImageFormat.Rgba16ui,
                (12, 5) => SpirvImageFormat.Rgba16i,
                (12, 7) => SpirvImageFormat.Rgba16f,
                (13 or 14, 4) => SpirvImageFormat.Rgba32ui,
                (13 or 14, 5) => SpirvImageFormat.Rgba32i,
                (13 or 14, 7) => SpirvImageFormat.Rgba32f,
                _ => SpirvImageFormat.Unknown,
            };

        private void DeclareStageInterface()
        {
            if (UsesSubgroupOperations())
            {
                var subgroupPointer =
                    _module.TypePointer(SpirvStorageClass.Input, _uintType);
                _subgroupInvocationIdInput = _module.AddGlobalVariable(
                    subgroupPointer,
                    SpirvStorageClass.Input);
                _module.AddDecoration(
                    _subgroupInvocationIdInput,
                    SpirvDecoration.BuiltIn,
                    (uint)SpirvBuiltIn.SubgroupLocalInvocationId);
                if (_stage == Gen5SpirvStage.Pixel)
                {
                    // Vulkan requires integer fragment inputs, including subgroup
                    // built-ins, to use flat interpolation.
                    _module.AddDecoration(
                        _subgroupInvocationIdInput,
                        SpirvDecoration.Flat);
                }
                _interfaces.Add(_subgroupInvocationIdInput);

                // LocalInvocationIndex is a compute-stage built-in. Graphics
                // stages can still use native subgroup operations, but they
                // cannot combine two subgroup32 halves through a workgroup.
                if ((_stage is Gen5SpirvStage.Compute or Gen5SpirvStage.Mesh) && _waveLaneCount == 64 && !UsesHalfWaveSubgroups)
                {
                    _localInvocationIndexInput = _module.AddGlobalVariable(
                        subgroupPointer,
                        SpirvStorageClass.Input);
                    _module.AddDecoration(
                        _localInvocationIndexInput,
                        SpirvDecoration.BuiltIn,
                        (uint)SpirvBuiltIn.LocalInvocationIndex);
                    _interfaces.Add(_localInvocationIndexInput);
                }

                DeclareComputeSubgroupId();
            }

            if (HasVertexOutputs)
            {
                if (_stage == Gen5SpirvStage.Vertex)
                {
                    DeclareVertexInputs();

                    var inputPointer =
                        _module.TypePointer(SpirvStorageClass.Input, _uintType);
                    _vertexIndexInput = _module.AddGlobalVariable(
                        inputPointer,
                        SpirvStorageClass.Input);
                    _module.AddDecoration(
                        _vertexIndexInput,
                        SpirvDecoration.BuiltIn,
                        (uint)SpirvBuiltIn.VertexIndex);
                    _interfaces.Add(_vertexIndexInput);

                    _instanceIndexInput = _module.AddGlobalVariable(
                        inputPointer,
                        SpirvStorageClass.Input);
                    _module.AddDecoration(
                        _instanceIndexInput,
                        SpirvDecoration.BuiltIn,
                        (uint)SpirvBuiltIn.InstanceIndex);
                    _interfaces.Add(_instanceIndexInput);
                }
                else
                {
                    DeclareTessellationInputs();
                }

                if (_stage == Gen5SpirvStage.Vertex && _request.SupportsDrawParameters)
                {
                    _baseInstanceInput = _module.AddGlobalVariable(
                        _module.TypePointer(SpirvStorageClass.Input, _uintType),
                        SpirvStorageClass.Input);
                    _module.AddDecoration(
                        _baseInstanceInput,
                        SpirvDecoration.BuiltIn,
                        (uint)SpirvBuiltIn.BaseInstance);
                    _interfaces.Add(_baseInstanceInput);
                    _module.AddCapability(SpirvCapability.DrawParameters);
                    if (_request.BaseVertexUserData >= 0)
                    {
                        _baseVertexInput = _module.AddGlobalVariable(
                            _module.TypePointer(SpirvStorageClass.Input, _uintType),
                            SpirvStorageClass.Input);
                        _module.AddDecoration(
                            _baseVertexInput,
                            SpirvDecoration.BuiltIn,
                            (uint)SpirvBuiltIn.BaseVertex);
                        _interfaces.Add(_baseVertexInput);
                    }
                }

                var outputPointer =
                    _module.TypePointer(SpirvStorageClass.Output, _vec4Type);
                _positionOutput = _module.AddGlobalVariable(
                    outputPointer,
                    SpirvStorageClass.Output);
                _module.AddDecoration(
                    _positionOutput,
                    SpirvDecoration.BuiltIn,
                    (uint)SpirvBuiltIn.Position);
                _interfaces.Add(_positionOutput);

                DeclareAuxPositionOutputs();

                var parameters = _request.Program.Instructions
                    .Select(instruction => instruction.Control)
                    .OfType<Gen5ExportControl>()
                    .Where(export => export.Target is >= 32 and < 64)
                    .Select(export => export.Target - 32)
                    // Cover every location the paired fragment shader reads, even
                    // ones this vertex program never exports, so Metal's exact
                    // vertex-out/fragment-in interface match succeeds. Extras are
                    // zero-filled in EmitInitialState.
                    .Concat(Enumerable
                        .Range(0, Math.Max(_requiredVertexOutputCount, 0))
                        .Select(location => (uint)location))
                    .Distinct()
                    .Order()
                    .ToArray();
                foreach (var parameter in parameters)
                {
                    var variable = _module.AddGlobalVariable(
                        _module.TypePointer(SpirvStorageClass.Output, ParameterType(parameter)),
                        SpirvStorageClass.Output);
                    _module.AddDecoration(variable, SpirvDecoration.Location, parameter);
                    _vertexOutputs.Add(parameter, variable);
                    _interfaces.Add(variable);
                }
            }
            else if (_stage == Gen5SpirvStage.Pixel)
            {
                var inputVec4Pointer =
                    _module.TypePointer(SpirvStorageClass.Input, _vec4Type);
                var attributes = _request.Program.Instructions
                    .Select(instruction => instruction.Control)
                    .OfType<Gen5InterpolationControl>()
                    .Select(control => control.Attribute)
                    .Distinct()
                    .Order()
                    .ToArray();
                DeclareInterpolationParameters();
                // Several PS input slots may read one VS parameter (the guest compiler emits a
                // slot per use). Relocating a duplicate left it on a location the vertex program
                // never writes, so it read zero: Astro Bot's save-slot card normals decoded to NaN
                // and a machine's albedo came out black. A per-vertex input serves every
                // slot for that parameter. Flat slots sharing it read the provoking vertex.
                var shared = new Dictionary<uint, uint>();
                bool IsFlatSlot(uint attribute) =>
                    IsFlatPixelInput(attribute) || _flatParameterAttributes.Contains(attribute);
                foreach (var group in attributes.GroupBy(attribute => PixelInterpolatorControl(attribute) & 0x1Fu))
                {
                    uint? perVertexOwner = null;
                    foreach (var attribute in group)
                    {
                        if (_perVertexAttributes.Contains(attribute))
                        {
                            perVertexOwner = attribute;
                            break;
                        }
                    }

                    var owners = new Dictionary<bool, uint>();
                    foreach (var attribute in group)
                    {
                        if (perVertexOwner is { } perVertex)
                        {
                            if (attribute != perVertex)
                            {
                                shared.Add(attribute, perVertex);
                                if (!_perVertexAttributes.Contains(attribute))
                                {
                                    var flatSlot = IsFlatSlot(attribute);
                                    if (_request.PixelProvokingVertexLast && flatSlot)
                                        throw new NotSupportedException($"Flat attribute {attribute} shares a per-vertex input in last provoking vertex mode.");

                                    // A smooth slot interpolates the shared vertices with its own I/J, also in a pull-model shader.
                                    (flatSlot ? _perVertexFlatAttributes : _perVertexAttributes).Add(attribute);
                                }
                            }

                            continue;
                        }

                        var flat = IsFlatSlot(attribute);
                        if (owners.TryGetValue(flat, out var owner))
                        {
                            shared.Add(attribute, owner);
                        }
                        else
                        {
                            if (owners.Count != 0 && !_request.SupportsPerVertexPixelInputs &&
                                _request.Program.Instructions.Any(i => IsHalfInterpolation(i.Opcode) &&
                                    i.Control is Gen5InterpolationControl control && group.Contains(control.Attribute)))
                                throw new NotSupportedException("Sharing flat f16 and smooth inputs at one location requires per-vertex inputs.");
                            owners.Add(flat, attribute);
                        }
                    }
                }

                attributes = attributes.Where(attribute => !shared.ContainsKey(attribute)).ToArray();
                // Keep packed inputs at their guest export location even if another slot
                // needs a separate host location for a different interpolation mode.
                if (_packedPixelLocations != 0)
                    attributes = attributes.OrderByDescending(IsPackedPixelAttribute).ToArray();
                var locations = Gen5PixelInputMapping.ResolveLocations(
                    _pixelInputCntl,
                    attributes);
                for (var index = 0; index < attributes.Length; index++)
                {
                    var attribute = attributes[index];
                    // A packed location holds the dwords the vertex program exports as a uvec4 (ParameterType);
                    // its input has the same type, which an integer input reads flat when it has no per-vertex form.
                    var packed = IsPackedPixelAttribute(attribute);
                    // Software interpolation and V_INTERP_MOV read the vertices of the primitive.
                    var variable = _module.AddGlobalVariable(
                        _perVertexAttributes.Contains(attribute)
                            ? _module.TypePointer(SpirvStorageClass.Input,
                                _module.TypeArray(packed ? _uvec4Type : _vec4Type, 3))
                            : packed ? _module.TypePointer(SpirvStorageClass.Input, _uvec4Type) : inputVec4Pointer,
                        SpirvStorageClass.Input);
                    // VINTRP ATTR selects the PS input slot. SPI_PS_INPUT_CNTL
                    // maps that slot to a VS parameter export location.
                    _module.AddDecoration(
                        variable,
                        SpirvDecoration.Location,
                        locations[index]);
                    if (_perVertexAttributes.Contains(attribute))
                    {
                        _module.AddDecoration(variable, SpirvDecoration.PerVertexKhr);
                    }
                    else if (IsFlatSlot(attribute) || packed)
                    {
                        _module.AddDecoration(variable, SpirvDecoration.Flat);
                    }

                    _pixelInputs.Add(attribute, variable);
                    _pixelInputLocationMask |= 1u << (int)locations[index];
                    _interfaces.Add(variable);
                }

                foreach (var (attribute, owner) in shared)
                {
                    _pixelInputs.Add(attribute, _pixelInputs[owner]);
                }

                _fragCoordInput = _module.AddGlobalVariable(
                    inputVec4Pointer,
                    SpirvStorageClass.Input);
                _module.AddDecoration(
                    _fragCoordInput,
                    SpirvDecoration.BuiltIn,
                    (uint)SpirvBuiltIn.FragCoord);
                _interfaces.Add(_fragCoordInput);
                DeclarePixelSystemInputs();

                if (_request.PixelDepthExportEnable && _request.Program.Instructions.Any(static instruction =>
                        instruction.Control is Gen5ExportControl { Target: 8 } export && (export.EnableMask & 1) != 0))
                {
                    _pixelDepthOutput = _module.AddGlobalVariable(
                        _module.TypePointer(SpirvStorageClass.Output, _floatType), SpirvStorageClass.Output);
                    _module.AddName(_pixelDepthOutput, "gl_FragDepth");
                    _module.AddDecoration(_pixelDepthOutput, SpirvDecoration.BuiltIn, (uint)SpirvBuiltIn.FragDepth);
                    _interfaces.Add(_pixelDepthOutput);
                }

                if (_request.PixelStencilRefExportEnable && _request.SupportsShaderStencilExport &&
                    _request.Program.Instructions.Any(static instruction =>
                        instruction.Control is Gen5ExportControl { Target: 8 } export && (export.EnableMask & 2) != 0))
                {
                    _module.AddCapability(SpirvCapability.StencilExportExt);
                    _module.AddExtension("SPV_EXT_shader_stencil_export");
                    _pixelStencilReference = _module.AddGlobalVariable(
                        _module.TypePointer(SpirvStorageClass.Output, _intType), SpirvStorageClass.Output);
                    _module.AddDecoration(_pixelStencilReference, SpirvDecoration.BuiltIn, (uint)SpirvBuiltIn.FragStencilRefExt);
                    _interfaces.Add(_pixelStencilReference);
                }

                var declaredPixelOutputs =
                    Environment.GetEnvironmentVariable(
                        "SHARPEMU_FORCE_TITLE_SINGLE_MRT") == "1" &&
                    _request.Program.Address == 0x0000000500781200ul
                        ? _pixelOutputBindings.Take(1)
                        : _pixelOutputBindings;
                foreach (var binding in declaredPixelOutputs)
                {
                    var outputType = GetPixelOutputType(binding.Kind);
                    var outputPointer =
                        _module.TypePointer(SpirvStorageClass.Output, outputType);
                    var variable = _module.AddGlobalVariable(
                        outputPointer,
                        SpirvStorageClass.Output);
                    _module.AddName(variable, $"mrt{binding.GuestSlot}");
                    _module.AddDecoration(
                        variable,
                        SpirvDecoration.Location,
                        binding.HostLocation);
                    if (binding.Index != 0)
                    {
                        _module.AddDecoration(variable, SpirvDecoration.Index, binding.Index);
                    }
                    var alphaVariable = 0u;
                    if (binding.DualSourceAlpha && binding.Kind == Gen5PixelOutputKind.Float)
                    {
                        alphaVariable = _module.AddGlobalVariable(
                            outputPointer,
                            SpirvStorageClass.Output);
                        _module.AddName(alphaVariable, $"mrt{binding.GuestSlot}_alpha");
                        _module.AddDecoration(
                            alphaVariable,
                            SpirvDecoration.Location,
                            binding.HostLocation);
                        _module.AddDecoration(alphaVariable, SpirvDecoration.Index, 1);
                        _interfaces.Add(alphaVariable);
                    }

                    _pixelOutputs.Add(
                        binding.ExportTarget,
                        new SpirvPixelOutput(
                            variable,
                            outputType,
                            binding.Kind,
                            binding.ComponentMapping,
                            alphaVariable,
                            binding.ExportFormat));
                    _interfaces.Add(variable);
                    if (binding.ObjectId != Gen5PixelObjectId.None)
                    {
                        _objectIdOutput = _pixelOutputs[binding.ExportTarget];
                        if (binding.ObjectId == Gen5PixelObjectId.ObjectIdAndPrimitiveId)
                        {
                            // A fragment PrimitiveId needs the Geometry or Tessellation capability; the device enables tessellation.
                            _module.AddCapability(SpirvCapability.Tessellation);
                            _objectIdPrimitiveInput = _module.AddGlobalVariable(
                                _module.TypePointer(SpirvStorageClass.Input, _intType), SpirvStorageClass.Input);
                            _module.AddDecoration(_objectIdPrimitiveInput, SpirvDecoration.BuiltIn, (uint)SpirvBuiltIn.PrimitiveId);
                            _module.AddDecoration(_objectIdPrimitiveInput, SpirvDecoration.Flat);
                            _interfaces.Add(_objectIdPrimitiveInput);
                        }
                    }
                }
            }
            else
            {
                var inputPointer =
                    _module.TypePointer(SpirvStorageClass.Input, _uvec3Type);
                if (!UsesHalfWaveSubgroups)
                {
                    _localInvocationIdInput = _module.AddGlobalVariable(inputPointer, SpirvStorageClass.Input);
                    _module.AddDecoration(_localInvocationIdInput, SpirvDecoration.BuiltIn, (uint)SpirvBuiltIn.LocalInvocationId);
                    _interfaces.Add(_localInvocationIdInput);
                }
                _workGroupIdInput = _module.AddGlobalVariable(
                    inputPointer,
                    SpirvStorageClass.Input);
                _module.AddDecoration(
                    _workGroupIdInput,
                    SpirvDecoration.BuiltIn,
                    (uint)SpirvBuiltIn.WorkgroupId);
                _interfaces.Add(_workGroupIdInput);
                if (_stage == Gen5SpirvStage.Mesh)
                {
                    DeclareMeshOutputs();
                }
            }
        }

        private void DeclareVertexInputs()
        {
            foreach (var input in _request.VertexInputs)
            {
                var componentKind = input.NumberFormat switch
                {
                    4 => VertexInputComponentKind.Uint,
                    5 => VertexInputComponentKind.Sint,
                    _ => VertexInputComponentKind.Float,
                };
                var componentType = componentKind switch
                {
                    VertexInputComponentKind.Uint => _uintType,
                    VertexInputComponentKind.Sint => _intType,
                    _ => _floatType,
                };
                var type = input.ComponentCount switch
                {
                    1u => componentType,
                    >= 2u and <= 4u =>
                        _module.TypeVector(componentType, input.ComponentCount),
                    _ => 0u,
                };
                if (type == 0)
                {
                    continue;
                }

                var pointer = _module.TypePointer(SpirvStorageClass.Input, type);
                var variable = _module.AddGlobalVariable(
                    pointer,
                    SpirvStorageClass.Input);
                _module.AddName(variable, $"attr{input.Location}");
                _module.AddDecoration(
                    variable,
                    SpirvDecoration.Location,
                    input.Location);
                var vertexInput = new SpirvVertexInput(
                    variable,
                    type,
                    componentType,
                    input.ComponentCount,
                    componentKind,
                    input.NumberFormat,
                    input.DestinationSelect);
                _vertexInputsByPc.TryAdd(input.Pc, vertexInput);
                foreach (var aliasPc in input.AliasPcs ?? [])
                {
                    _vertexInputsByPc.TryAdd(aliasPc, vertexInput);
                }

                _interfaces.Add(variable);
            }
        }

        private void EmitInitialState()
        {
            {
                EmitLayoutInitialState();
            }

            Store(_scc, _module.ConstantBool(false));
            if (_reachedPixelExport != 0)
            {
                Store(_reachedPixelExport, _module.ConstantBool(false));
            }

            if (_pixelValidMaskActive != 0)
            {
                Store(_pixelValidMaskActive, _module.ConstantBool(true));
            }
            if (_pairedMeshLanes)
            {
                StoreS64(106, ULong(0));
                StoreS64(126, ULong(ulong.MaxValue));
            }
            else
            {
                _waveLowering.InitializeMasks();
            }
            if (_pixelExecExcludesHelpers)
            {
                _waveLowering.StoreWaveMask(126, _module.AddInstruction(SpirvOp.LogicalNot, _boolType, Load(_boolType, HelperInvocationInput())));
            }

            // Primitive (NGG) vertex programs rebuild EXEC from the merged wave info in s3:
            // vertex count in bits 0-7, primitive count in bits 8-15. Left at zero, EXEC
            // becomes all 64 lanes, and a waterfall loop then waits forever for lanes that
            // do not exist to clear their bits (Astro Bot intro_next froze the GPU this way).
            if (HasVertexOutputs && _request.UserDataBase > 3)
            {
                // Capacity must include high lane ordinals when only some lanes are active.
                StoreS(2, UInt(_waveLaneCount << 12));

                uint laneCount;
                if (_subgroupInvocationIdInput == 0)
                {
                    laneCount = UInt(1);
                }
                else
                {
                    var lanes = BooleanToWaveMask(_module.ConstantBool(true));
                    var lowLanes = Narrow(lanes);
                    var highLanes = Narrow(ShiftRightLogical64(lanes, _module.Constant64(_ulongType, 32)));
                    laneCount = _module.AddInstruction(
                        SpirvOp.Select,
                        _uintType,
                        IsNotZero(highLanes),
                        IAdd(Ext(75, _uintType, highLanes), UInt(33)),
                        IAdd(Ext(75, _uintType, lowLanes), UInt(1)));
                }

                StoreS(3, BitwiseOr(laneCount, ShiftLeftLogical(laneCount, UInt(8))));
            }

            Store(_programCounter, UInt(0));
            Store(_programActive, _module.ConstantBool(true));

            if (HasVertexOutputs)
            {
                if (_stage == Gen5SpirvStage.Vertex)
                {
                    // A base vertex the indirect draw names in user data reaches the program there, and the vertex
                    // index counts from it, as the CP's base_vtx_loc write does.
                    var vertexIndex = Load(_uintType, _vertexIndexInput);
                    if (_baseVertexInput != 0)
                    {
                        var baseVertex = Load(_uintType, _baseVertexInput);
                        vertexIndex = ISubU(vertexIndex, baseVertex);
                        StoreS(_request.UserDataBase + (uint)_request.BaseVertexUserData, baseVertex);
                    }

                    StoreV(_request.Program.VertexIndexRegister, vertexIndex, guardWithExec: false);
                    var instanceIndex = Load(_uintType, _instanceIndexInput);
                    if (_baseInstanceInput != 0)
                        instanceIndex = ISubU(instanceIndex, Load(_uintType, _baseInstanceInput));
                    foreach (var register in _request.Program.InstanceIndexRegisters)
                        StoreV(register, instanceIndex, guardWithExec: false);
                    if (_baseInstanceInput != 0 && _request.StartInstanceUserData >= 0)
                        StoreS(_request.UserDataBase + (uint)_request.StartInstanceUserData, Load(_uintType, _baseInstanceInput));
                }
                else
                {
                    EmitTessellationInputState();
                }

                // Give every declared param output a defined starting value.
                // Outputs the program actually exports overwrite this; the
                // extras that only exist to satisfy the fragment interface stay
                // zero. The explicit store also keeps SPIRV-Cross from pruning
                // an unexported output (which would re-break the interface).
                foreach (var (location, output) in _vertexOutputs)
                {
                    Store(output, _module.ConstantNull(ParameterType(location)));
                }
                if (_pointSizeOutput != 0)
                {
                    Store(_pointSizeOutput, Float(0f));
                }
                if (_layerOutput != 0)
                {
                    Store(_layerOutput, UInt(0));
                }
                if (_viewportIndexOutput != 0)
                {
                    Store(_viewportIndexOutput, UInt(0));
                }
                InitializeDistanceOutput(_clipDistanceOutput, _clipDistanceCount);
                InitializeDistanceOutput(_cullDistanceOutput, _cullDistanceCount);
            }
            else if (_stage == Gen5SpirvStage.Pixel)
            {
                var fragCoord = Load(_vec4Type, _fragCoordInput);
                EmitPixelInputState(fragCoord);
                if (_pixelDepthOutput != 0)
                {
                    // Keep raster depth on paths that do not export a replacement.
                    Store(_pixelDepthOutput, _module.AddInstruction(SpirvOp.CompositeExtract, _floatType, fragCoord, 2));
                }
                foreach (var output in _pixelOutputs.Values)
                {
                    Store(output.Variable, _module.ConstantNull(output.Type));
                }
                EmitObjectIdOutput();
            }
            else if (_pairedLanes)
            {
                EmitPairedComputeInitialState();
            }
            else
            {
                var halfWaveIndex = UsesHalfWaveSubgroups ? HalfWaveLocalIndex() :
                    PadPartialWave ? Load(_uintType, _localInvocationIndexInput) : 0;
                var localId = halfWaveIndex != 0 ? HalfWaveLocalCoordinates(halfWaveIndex) : Load(_uvec3Type, _localInvocationIdInput);
                var workGroupId = Load(_uvec3Type, _workGroupIdInput);
                var invocationInBounds = halfWaveIndex != 0 && (HalfWaveThreadCount % 32 != 0 || PadPartialWave)
                    ? _module.AddInstruction(SpirvOp.ULessThan, _boolType, halfWaveIndex, UInt(HalfWaveThreadCount))
                    : _module.ConstantBool(true);
                var peer = KeepsEmptyHalf ? BitwiseXor(halfWaveIndex, UInt(32)) : 0;
                var peerId = peer != 0 ? HalfWaveLocalCoordinates(peer) : 0;
                var peerInBounds = peer != 0 ? _module.AddInstruction(SpirvOp.ULessThan, _boolType, peer, UInt(HalfWaveThreadCount)) : 0;
                for (uint component = 0; component < 3; component++)
                {
                    // gl_LocalInvocationId/gl_WorkGroupId are indexed by the physical SPIR-V
                    // axis, which can differ from the logical GNM axis when the workgroup was
                    // remapped to respect the device's tighter Z-axis limit (see
                    // ComputeWorkgroupAxisOrder).
                    var physicalComponent = halfWaveIndex != 0 ? component : (uint)_physicalAxisOfLogical[component];
                    var localComponent = _module.AddInstruction(
                        SpirvOp.CompositeExtract,
                        _uintType,
                        localId,
                        physicalComponent);
                    StoreV(component, localComponent, guardWithExec: false);

                    var groupComponent = _module.AddInstruction(
                        SpirvOp.CompositeExtract,
                        _uintType,
                        workGroupId,
                        (uint)_physicalGroupAxisOfLogical[component]);
                    var localSize = component switch
                    {
                        0 => _localSizeX,
                        1 => _localSizeY,
                        _ => _localSizeZ,
                    };
                    var origin = _module.AddInstruction(SpirvOp.IMul, _uintType, groupComponent, UInt(localSize));
                    var globalComponent = IAdd(origin, localComponent);
                    // Keep inactive invocations masked when the final workgroup is partial.
                    var limit = ComputeThreadLimit(component);
                    var componentInBounds = _module.AddInstruction(
                        SpirvOp.ULessThan,
                        _boolType,
                        globalComponent,
                        limit);
                    invocationInBounds = _module.AddInstruction(
                        SpirvOp.LogicalAnd,
                        _boolType,
                        invocationInBounds,
                        componentInBounds);
                    if (peerId != 0)
                    {
                        var local = _module.AddInstruction(SpirvOp.CompositeExtract, _uintType, peerId, component);
                        peerInBounds = LogicalAnd(peerInBounds, _module.AddInstruction(SpirvOp.ULessThan, _boolType, IAdd(origin, local), limit));
                    }
                }

                Store(_programActive, invocationInBounds);
                if (_stage == Gen5SpirvStage.Compute && _waveLowering is EmulatedWave64Lowering emulated)
                {
                    emulated.StartWithRunningLanes(invocationInBounds);
                }
                else if (peerId != 0)
                {
                    // A scalar write to EXEC can enable lanes in an initially empty half of a live wave.
                    var either = _module.AddInstruction(SpirvOp.LogicalOr, _boolType, invocationInBounds, peerInBounds);
                    Store(_programActive, _waveLowering.SubgroupAny(either));
                    _waveLowering.StoreWaveMask(126, invocationInBounds);
                    _partialExecAtEntry = true;
                }

                if (_request.ComputeSystemRegisters is { } registers)
                {
                    StoreComputeSystemRegister(
                        registers.WorkGroupXRegister,
                        workGroupId,
                        (uint)_physicalGroupAxisOfLogical[0]);
                    StoreComputeSystemRegister(
                        registers.WorkGroupYRegister,
                        workGroupId,
                        (uint)_physicalGroupAxisOfLogical[1]);
                    StoreComputeSystemRegister(
                        registers.WorkGroupZRegister,
                        workGroupId,
                        (uint)_physicalGroupAxisOfLogical[2]);
                    if (registers.ThreadGroupSizeRegister is { } sizeRegister)
                    {
                        StoreS(
                            sizeRegister,
                            UInt(checked(_localSizeX * _localSizeY * _localSizeZ)));
                    }
                }

                if (_stage == Gen5SpirvStage.Mesh)
                {
                    InitializeMeshOutputState();
                }

                if (_request.TessellationHull is not null)
                {
                    EmitHullInputState();
                }
            }
        }

        private void EmitPixelInputState(uint fragCoord)
        {
            uint vgpr = 0;

            // Keep input registers in SPI_PS_INPUT_ADDR order, including slots
            // whose values are read through the interpolated input interface.
            AdvancePixelInput(0, 2, ref vgpr); // PERSP_SAMPLE
            AdvancePixelInput(1, 2, ref vgpr); // PERSP_CENTER
            AdvancePixelInput(2, 2, ref vgpr); // PERSP_CENTROID
            AdvancePixelInput(3, 3, ref vgpr); // PERSP_PULL_MODEL
            AdvancePixelInput(4, 2, ref vgpr); // LINEAR_SAMPLE
            AdvancePixelInput(5, 2, ref vgpr); // LINEAR_CENTER
            AdvancePixelInput(6, 2, ref vgpr); // LINEAR_CENTROID
            AdvancePixelInput(7, 1, ref vgpr); // LINE_STIPPLE

            EmitPixelPositionInput(8, 0, fragCoord, ref vgpr); // POS_X_FLOAT
            EmitPixelPositionInput(9, 1, fragCoord, ref vgpr); // POS_Y_FLOAT
            EmitPixelPositionInput(10, 2, fragCoord, ref vgpr); // POS_Z_FLOAT
            EmitPixelPositionInput(11, 3, fragCoord, ref vgpr); // POS_W_FLOAT

            // FRONT_FACE, ANCILLARY, SAMPLE_COVERAGE and POS_FIXED_PT follow
            // position inputs.
            EmitPixelSystemInput(12, _frontFacingInput == 0 ? 0 : LoadFrontFaceInput(), ref vgpr);
            EmitPixelSystemInput(13, _ancillaryLayerInput == 0 ? 0 : LoadAncillaryInput(), ref vgpr);
            EmitPixelSystemInput(14, _sampleMaskInput == 0 ? 0 : LoadSampleCoverageInput(), ref vgpr);
            EmitPixelSystemInput(15, (_pixelInputAddress & _pixelInputEnable & 0x8000u) == 0 ? 0 : LoadFixedPointPositionInput(fragCoord), ref vgpr);
        }

        private void AdvancePixelInput(int bit, uint dwordCount, ref uint vgpr)
        {
            if ((_pixelInputAddress & (1u << bit)) != 0)
            {
                // Shaders that interpolate by hand (P1/P2 on per-vertex attributes) read
                // the I/J barycentrics from these registers.
                if (_barycentricInputs.TryGetValue(bit, out var barycentricInput))
                {
                    var coordinates = LoadBarycentricCoordinates(bit, barycentricInput);
                    for (uint component = 0; component < 2; component++)
                    {
                        var coordinate = _module.AddInstruction(
                            SpirvOp.CompositeExtract, _floatType, coordinates, component + 1);
                        StoreV(vgpr + component, Bitcast(_uintType, coordinate), guardWithExec: false);
                    }
                }

                vgpr += dwordCount;
            }
        }

        private void EmitPixelPositionInput(
            int bit,
            uint component,
            uint fragCoord,
            ref uint vgpr)
        {
            var mask = 1u << bit;
            if ((_pixelInputAddress & mask) == 0)
            {
                return;
            }

            if ((_pixelInputEnable & mask) != 0)
            {
                var value = _module.AddInstruction(
                    SpirvOp.CompositeExtract,
                    _floatType,
                    fragCoord,
                    component);
                if (component < 2 && PixelSampleZero.MovesPosition(_pixelSampleZero))
                {
                    // POS_FLOAT_LOCATION asks for the iterated sample: the fragment's window position is its pixel center at
                    // the host's one sample, and sample 0 lies at the programmed offset from it.
                    value = _module.AddInstruction(SpirvOp.FAdd, _floatType, value,
                        _module.AddInstruction(SpirvOp.CompositeExtract, _floatType, EmitSampleZeroOffset(fragCoord), component));
                }

                if (component == 3)
                {
                    value = _module.AddInstruction(SpirvOp.FDiv, _floatType, Float(1f), value);
                }

                StoreV(vgpr, Bitcast(_uintType, value), guardWithExec: false);
            }

            vgpr++;
        }

        private void StoreComputeSystemRegister(
            uint? register,
            uint workGroupId,
            uint component)
        {
            if (register is null)
            {
                return;
            }

            var value = _module.AddInstruction(
                SpirvOp.CompositeExtract,
                _uintType,
                workGroupId,
                component);
            StoreS(register.Value, value);
        }

        private enum SharedMemoryPhase { None, Read, Write }

        private IReadOnlyList<ShaderBlock>? _dispatcherStartBlocks;
        private int _dispatcherStart;

        // Every block body asks for the dispatcher start of the same immutable block list: scan it once.
        private int FindComputeDispatcherStart(IReadOnlyList<ShaderBlock> blocks)
        {
            if (!ReferenceEquals(blocks, _dispatcherStartBlocks))
            {
                _dispatcherStart = ScanComputeDispatcherStart(blocks);
                _dispatcherStartBlocks = blocks;
            }

            return _dispatcherStart;
        }

        private int ScanComputeDispatcherStart(IReadOnlyList<ShaderBlock> blocks)
        {
            if (_stage != Gen5SpirvStage.Compute || _hasIndirectControlFlow) return 0;
            var start = blocks.Count;
            for (var index = 0; index < blocks.Count; index++)
            {
                var terminator = TerminatorOf(blocks[index]);
                if (!IsBranch(terminator.Opcode)) continue;
                if (!TryGetBranchTargetPc(terminator, out var target)) return 0;
                if (IsExitBranchTarget(_request.Program.Instructions, target)) continue;
                if (!TryFindOrderedBlock(blocks, target, out var destination)) return 0;
                if (destination <= index) start = Math.Min(start, destination);
            }
            return start;
        }

        private bool TryEmitComputePrefix(IReadOnlyList<ShaderBlock> blocks, int end, out string error)
        {
            error = string.Empty;
            for (var index = 0; index < end; index++)
            {
                var selected = _module.AddInstruction(SpirvOp.IEqual, _boolType,
                    Load(_uintType, _programCounter), UInt((uint)index));
                var active = LogicalAnd(Load(_boolType, _programActive), selected);
                var body = _module.AllocateId();
                var merge = _module.AllocateId();
                _module.AddStatement(SpirvOp.SelectionMerge, merge, 0);
                _module.AddStatement(SpirvOp.BranchConditional, active, body, merge);
                _module.AddLabel(body);
                if (!TryEmitBlock(blocks, index, out error)) return false;
                if (_maxDispatcherSteps > 0)
                {
                    var steps = IAdd(Load(_uintType, IterationGuard()), UInt(1));
                    Store(IterationGuard(), steps);
                    Store(_programActive, LogicalAnd(Load(_boolType, _programActive),
                        _module.AddInstruction(SpirvOp.ULessThan, _boolType, steps, UInt((uint)_maxDispatcherSteps))));
                }
                _module.AddStatement(SpirvOp.Branch, merge);
                _module.AddLabel(merge);
            }
            return true;
        }

        private bool TryEmitDispatchedBlocks(IReadOnlyList<ShaderBlock> blocks, out string error)
        {
            error = string.Empty;
            if (_stage == Gen5SpirvStage.Mesh) return TryEmitConvergedMeshDispatch(blocks, out error);

            var dispatcherStart = FindComputeDispatcherStart(blocks);
            if (!TryEmitComputePrefix(blocks, dispatcherStart, out error)) return false;
            if (dispatcherStart == blocks.Count) return true;

            var loopHeader = _module.AllocateId();
            var switchHeader = _module.AllocateId();
            var switchMerge = _module.AllocateId();
            var loopContinue = _module.AllocateId();
            var loopMerge = _module.AllocateId();
            var defaultLabel = _module.AllocateId();
            var caseLabels = new uint[blocks.Count];
            for (var index = 0; index < caseLabels.Length; index++)
            {
                caseLabels[index] = _module.AllocateId();
            }

            _module.AddStatement(SpirvOp.Branch, loopHeader);
            _module.DeclareLoopHeader(loopHeader);
            _module.AddLabel(loopHeader);
            // Check before the first block can write from an inactive invocation.
            var programIsActive = Load(_boolType, _programActive);
            _module.AddStatement(SpirvOp.LoopMerge, loopMerge, loopContinue, 0);
            _module.AddStatement(SpirvOp.BranchConditional, programIsActive, switchHeader, loopMerge);

            _module.AddLabel(switchHeader);
            var selector = Load(_uintType, _programCounter);
            _module.AddStatement(SpirvOp.SelectionMerge, switchMerge, 0);
            var switchOperands = new uint[2 + ((blocks.Count - dispatcherStart) * 2)];
            switchOperands[0] = selector;
            switchOperands[1] = defaultLabel;
            for (var index = dispatcherStart; index < blocks.Count; index++)
            {
                switchOperands[2 + ((index - dispatcherStart) * 2)] = (uint)index;
                switchOperands[3 + ((index - dispatcherStart) * 2)] = caseLabels[index];
            }

            _module.AddStatement(SpirvOp.Switch, switchOperands);
            for (var index = dispatcherStart; index < blocks.Count; index++)
            {
                _module.AddLabel(caseLabels[index]);
                if (!TryEmitBlock(blocks, index, out error))
                {
                    error = $"block=0x{blocks[index].StartPc:X}: {error}";
                    return false;
                }

                _module.AddStatement(SpirvOp.Branch, switchMerge);
            }

            _module.AddLabel(defaultLabel);
            Store(_programActive, _module.ConstantBool(false));
            _module.AddStatement(SpirvOp.Branch, switchMerge);

            _module.AddLabel(switchMerge);
            _module.AddStatement(SpirvOp.Branch, loopContinue);
            _module.AddLabel(loopContinue);
            var active = Load(_boolType, _programActive);
            if (_maxDispatcherSteps > 0)
            {
                var steps = IAdd(Load(_uintType, IterationGuard()), UInt(1));
                Store(IterationGuard(), steps);
                var withinLimit = _module.AddInstruction(
                    SpirvOp.ULessThan,
                    _boolType,
                    steps,
                    UInt((uint)_maxDispatcherSteps));
                active = _module.AddInstruction(
                    SpirvOp.LogicalAnd,
                    _boolType,
                    active,
                    withinLimit);
            }
            _module.AddStatement(
                SpirvOp.BranchConditional,
                active,
                loopHeader,
                loopMerge);
            _module.AddLabel(loopMerge);
            return true;
        }

        private bool TryEmitBlock(
            IReadOnlyList<ShaderBlock> blocks,
            int blockIndex,
            out string error)
        {
            if (!TryEmitBlockBody(blocks, blockIndex, out error))
            {
                return false;
            }

            return TryEmitBlockTerminator(blocks, blockIndex, out error);
        }

        // Every instruction of a block except its terminating branch or s_endpgm.
        private bool TryEmitBlockBody(
            IReadOnlyList<ShaderBlock> blocks,
            int blockIndex,
            out string error)
        {
            error = string.Empty;
            var block = blocks[blockIndex];
            if (_stage != Gen5SpirvStage.Mesh) _waveLowering.BeginBlock();
            _savedLaneValues.Clear();
            var lastWorkgroupBarrierIndex = -1;
            if ((_waveLaneCount != 64 || (ulong)_localSizeX * _localSizeY * _localSizeZ != 64) &&
                _stage == Gen5SpirvStage.Compute && !_hasIndirectControlFlow &&
                FindComputeDispatcherStart(blocks) == blocks.Count)
            {
                for (var index = block.StartIndex; index < block.EndIndex; index++)
                {
                    if (_request.Program.Instructions[index].Opcode == "SBarrier") lastWorkgroupBarrierIndex = index;
                }
            }
            var passedWorkgroupBarrier = false;
            var pendingSharedReads = false;
            var waveReductions = FindWaveReductions(block);
            _deferGuards = waveReductions is null && CanDeferGuards;
            for (var index = block.StartIndex; index < block.EndIndex; index++)
            {
                var instruction = _request.Program.Instructions[index];
                if (_stage != Gen5SpirvStage.Mesh) _waveLowering.BeforeInstruction(instruction);
                if (IsBranch(instruction.Opcode) || instruction.Opcode == "SEndpgm")
                {
                    continue;
                }

                if (_deferGuards && ReadsOtherLanes(instruction))
                {
                    FlushDeferredGuards();
                }

                if (lastWorkgroupBarrierIndex >= 0)
                {
                    if (instruction.Opcode == "SBarrier")
                    {
                        pendingSharedReads = false;
                        passedWorkgroupBarrier = true;
                    }
                    if (instruction.Control is Gen5DataShareControl { Gds: false })
                    {
                        if (instruction.Opcode.StartsWith("DsRead", StringComparison.Ordinal)) pendingSharedReads = true;
                        else if (instruction.Opcode.StartsWith("DsWrite", StringComparison.Ordinal))
                        {
                            // Existing convergent guest barriers bound this workgroup region.
                            // Finish its LDS reads before a write can replace their source.
                            if (passedWorkgroupBarrier && index < lastWorkgroupBarrierIndex && pendingSharedReads)
                                EmitWave64Barrier();
                            pendingSharedReads = false;
                        }
                    }
                }

                _execKnownFull = IsExecKnownFull(instruction.Pc);
                _unobservedWrites = _stage == Gen5SpirvStage.Mesh ? default : ObservationPlan()?.UnobservedWrites(instruction.Pc) ?? default;
                CombineSiteFacts(instruction.Pc);
                _glcLoad = IsGlcAccess(instruction, "Load");
                _glcStore = IsGlcAccess(instruction, "Store");
                var emitted = _pairedMeshLanes
                    ? TryEmitPairedInstruction(instruction, out error,
                        index + 1 < block.EndIndex && IsMeshSharedMemoryRead(instruction) &&
                        IsMeshSharedMemoryRead(_request.Program.Instructions[index + 1]))
                    : _pairedLanes && IsPairedLaneInstruction(instruction)
                    ? TryEmitPairedLaneInstruction(instruction, out error)
                    : TryEmitInstruction(instruction, out error);
                _execKnownFull = false;
                _unobservedWrites = default;
                _glcLoad = false;
                _glcStore = false;
                if (!emitted)
                {
                    error = $"pc=0x{instruction.Pc:X} {instruction.Opcode}: {error}";
                    return false;
                }

                if (waveReductions is not null)
                {
                    ApplyWaveReduction(waveReductions, index);
                }

                CapturePixelVgprs(instruction);
                CapturePixelVgprPoints(instruction);
                MarkPixelPath(instruction);
                CapturePixelExec(instruction);
            }

            FlushDeferredGuards();
            _deferGuards = false;
            if (_stage != Gen5SpirvStage.Mesh) _waveLowering.EndBlock();
            return true;
        }

        // Stores the next dispatcher block (or ends the program) for a block's terminator.
        private bool TryEmitBlockTerminator(
            IReadOnlyList<ShaderBlock> blocks,
            int blockIndex,
            out string error)
        {
            error = string.Empty;
            var block = blocks[blockIndex];
            var terminator = _request.Program.Instructions[block.EndIndex - 1];
            if (terminator.Opcode == "SEndpgm")
            {
                if (terminator.Control is ShaderCallFaultControl callFault) EmitShaderCallFault(callFault);
                Store(_programActive, _module.ConstantBool(false));
                return true;
            }

            var fallthrough = blockIndex + 1 < blocks.Count
                ? (uint)(blockIndex + 1)
                : uint.MaxValue;
            if (terminator.Opcode == "SBranch")
            {
                if (!TryGetBranchTargetPc(terminator, out var targetPc))
                {
                    error = "invalid scalar branch target";
                    return false;
                }

                if (terminator.Control is ShaderCallFaultControl { ReturnPc: not null } returnAtOnce)
                {
                    EmitCallMark(returnAtOnce);
                }

                if (IsExitBranchTarget(_request.Program.Instructions, targetPc))
                {
                    Store(_programActive, _module.ConstantBool(false));
                    return true;
                }

                if (!TryFindBlock(blocks, targetPc, out var targetBlock))
                {
                    error = $"invalid scalar branch target pc=0x{terminator.Pc:X} target=0x{targetPc:X} blocks={FormatBlockStarts(blocks)}";
                    return false;
                }

                Store(_programCounter, UInt((uint)targetBlock));
                return true;
            }

            if (terminator.Opcode.StartsWith("SCbranch", StringComparison.Ordinal))
            {
                var hasTarget = TryGetBranchTargetPc(terminator, out var targetPc);
                var targetBlock = -1;
                var hasTargetBlock = hasTarget && TryFindBlock(blocks, targetPc, out targetBlock);
                var targetExits = hasTarget && IsExitBranchTarget(_request.Program.Instructions, targetPc);
                var hasCondition = TryGetBranchCondition(terminator, out var condition);
                if (terminator.Control is ShaderCallMatchControl call)
                {
                    var address = Pair64(LoadS(call.AddressRegister), LoadS(call.AddressRegister + 1));
                    var argument = (LoadS(call.ArgumentRegister), LoadS(call.ArgumentRegister + 1));
                    condition = LogicalNot(LogicalAnd(
                        _module.AddInstruction(SpirvOp.IEqual, _boolType, address, CallTarget(call.Address)),
                        CallArgumentMatches(argument, call.RuntimeArgument ? AnyCallArgument : call.Argument, [])));
                    hasCondition = true;
                }
                else if (terminator.Control is ShaderCallGroupControl group)
                {
                    if (_sharedCalls is { } sites && sites.Lookups.TryGetValue(terminator.Pc, out var site))
                    {
                        EmitSiteLookup(site);
                    }

                    condition = _module.AddInstruction(SpirvOp.INotEqual, _boolType, Load(_uintType, _callGroup), UInt(group.Group));
                    hasCondition = true;
                }
                if (!hasTarget || (!hasTargetBlock && !targetExits) || !hasCondition)
                {
                    error =
                        $"invalid conditional scalar branch opcode={terminator.Opcode} " +
                        $"pc=0x{terminator.Pc:X} " +
                        $"target={(hasTarget ? $"0x{targetPc:X}" : "invalid")} " +
                        $"target_block={(hasTargetBlock ? targetBlock.ToString() : targetExits ? "exit" : "missing")} " +
                        $"fallthrough={(fallthrough == uint.MaxValue ? "end" : fallthrough.ToString())} " +
                        $"condition={hasCondition} " +
                        $"blocks={FormatBlockStarts(blocks)}";
                    return false;
                }

                var takenBlock = targetExits ? uint.MaxValue : (uint)targetBlock;
                var selected = _module.AddInstruction(
                    SpirvOp.Select,
                    _uintType,
                    condition,
                    UInt(takenBlock),
                    UInt(fallthrough));
                Store(_programCounter, selected);
                return true;
            }

            if (fallthrough == uint.MaxValue)
            {
                Store(_programActive, _module.ConstantBool(false));
            }
            else
            {
                Store(_programCounter, UInt(fallthrough));
            }

            return true;
        }

        // Forward-only, properly nested control flow is emitted as structured selections instead of
        // the PC-dispatch loop: a loop around a switch keeps every register live across iterations,
        // blocks cannot be optimized together, and the Metal compiler spills. SHARPEMU_STRUCTURED_CF=0
        // keeps the dispatcher for every program.
        private static readonly bool StructuredControlFlow =
            Environment.GetEnvironmentVariable("SHARPEMU_STRUCTURED_CF") != "0";

        private static bool IsStructuredCondition(string opcode) => opcode is
            "SCbranchScc0" or "SCbranchScc1" or "SCbranchVccz" or "SCbranchVccnz" or
            "SCbranchExecz" or "SCbranchExecnz" or
            "SCbranchCdbgsys" or "SCbranchCdbguser" or "SCbranchCdbgsysOrUser" or "SCbranchCdbgsysAndUser";

        // The block a branch continues at, or blocks.Count for a branch past the last instruction.
        private bool TryResolveBranchBlock(IReadOnlyList<ShaderBlock> blocks, Gen5ShaderInstruction branch, out int target)
        {
            target = -1;
            if (!TryGetBranchTargetPc(branch, out var targetPc))
            {
                return false;
            }

            if (IsExitBranchTarget(_request.Program.Instructions, targetPc))
            {
                target = blocks.Count;
                return true;
            }

            return TryFindOrderedBlock(blocks, targetPc, out target);
        }

        // Emits (or, without emit, only checks) blocks [begin, end). A branch from the range's last
        // block to leave falls through to the range end. Inside a loop body, latch is the block
        // whose backward branch the caller emits as the loop's continue, and a branch to end would
        // leave the loop, which a structured body cannot express.
        private bool TryStructureRange(
            IReadOnlyList<ShaderBlock> blocks,
            int begin,
            int end,
            int leave,
            bool emit,
            out string error,
            int latch = -1)
        {
            error = string.Empty;
            var index = begin;
            var skipsAtEntry = _pendingSkips.Count;
            while (index < end)
            {
                if (latch >= 0)
                {
                    LeaveLoopForPendingSkips(skipsAtEntry, latch, emit);
                }

                // A skip lands on a block this range runs in order; one from an enclosing range cannot land inside.
                var landed = false;
                for (var skip = _pendingSkips.Count - 1; skip >= skipsAtEntry; skip--)
                {
                    if (_pendingSkips[skip] == index)
                    {
                        _pendingSkips.RemoveAt(skip);
                        landed = true;
                    }
                }

                if (_pendingSkips.IndexOf(index) >= 0)
                {
                    error = $"a forward branch enters the construct at 0x{blocks[index].StartPc:X}";
                    return false;
                }

                if (landed && emit)
                {
                    // Only a skip to this block ends here. A skip taken earlier to a later block kept the blocks that set
                    // this one from running, and keeps skipping past it.
                    var pending = Load(_uintType, SkipPending());
                    Store(SkipPending(), _module.AddInstruction(SpirvOp.Select, _uintType,
                        _module.AddInstruction(SpirvOp.IEqual, _boolType, pending, UInt((uint)index + 1)), UInt(0), pending));
                }

                using var skipGuard = GuardPendingSkips(emit, skipsAtEntry);

                // A loop body starts at its own header, which must not open the loop again.
                if (!(latch >= 0 && index == begin) && index != latch &&
                    TryFindLoopLatch(blocks, index, end, out var loopLatch))
                {
                    if (!TryStructureLoop(blocks, index, loopLatch, emit, out error))
                    {
                        return false;
                    }

                    index = loopLatch + 1;
                    continue;
                }

                if (emit && !TryEmitBlockBody(blocks, index, out error))
                {
                    error = $"block=0x{blocks[index].StartPc:X}: {error}";
                    return false;
                }

                // A structured mesh prefix cannot exhaust the budget before the first
                // loop, but only blocks on the taken path count towards that loop's limit.
                if (emit && _directMeshBlocks && _meshLoopRegions.Count != 0) AdvanceMeshBlockBudget();

                if (index == latch)
                {
                    if (_pendingSkips.Count != skipsAtEntry)
                    {
                        error = $"a forward branch leaves the loop ending at 0x{blocks[latch].StartPc:X}";
                        return false;
                    }

                    return true;
                }

                var terminator = TerminatorOf(blocks[index]);
                var next = index + 1;
                if (terminator.Opcode == "SEndpgm")
                {
                    if (next != blocks.Count)
                    {
                        error = "s_endpgm before the last block";
                        return false;
                    }

                    if (emit)
                    {
                        Store(_programActive, _module.ConstantBool(false));
                    }

                    index = next;
                    continue;
                }

                if (terminator.Opcode == "SBranch")
                {
                    var resolved = TryResolveBranchBlock(blocks, terminator, out var branchTarget);
                    if (resolved && _structuredLoopHeader >= 0 && branchTarget == _structuredLoopHeader &&
                        terminator.Control is not ShaderCallFaultControl)
                    {
                        if (!TryContinueLoop(terminator, conditional: false, emit, out error))
                        {
                            return false;
                        }

                        index = next;
                        continue;
                    }

                    // break; -- out of the innermost loop from inside its body, through the loop merge.
                    if (resolved && _structuredLoopExit >= 0 && branchTarget == _structuredLoopExit &&
                        !(branchTarget == next || (next == end && branchTarget == leave)) &&
                        terminator.Control is not ShaderCallFaultControl)
                    {
                        if (emit)
                        {
                            _module.AddStatement(SpirvOp.Branch, _structuredLoopMerge);
                            // The rest of the block is unreachable; it still closes its constructs.
                            _module.AddLabel(_module.AllocateId());
                        }

                        index = next;
                        continue;
                    }

                    if (!resolved || !(branchTarget == next || (next == end && branchTarget == leave)))
                    {
                        if (branchTarget > next && (_anyForwardBranch || !(latch >= 0 && branchTarget >= end)) &&
                            terminator.Control is not ShaderCallFaultControl)
                        {
                            if (emit)
                            {
                                Store(SkipPending(), UInt((uint)branchTarget + 1));
                            }

                            _pendingSkips.Add(branchTarget);
                            index = next;
                            continue;
                        }

                        error = $"unstructured s_branch at 0x{terminator.Pc:X}";
                        return false;
                    }

                    if (emit && terminator.Control is ShaderCallFaultControl { ReturnPc: not null } returnAtOnce)
                    {
                        EmitCallMark(returnAtOnce);
                    }

                    index = next;
                    continue;
                }

                if (!terminator.Opcode.StartsWith("SCbranch", StringComparison.Ordinal))
                {
                    index = next;
                    continue;
                }

                if (IsStructuredCondition(terminator.Opcode) && _structuredLoopHeader >= 0 &&
                    TryResolveBranchBlock(blocks, terminator, out var continued) && continued == _structuredLoopHeader)
                {
                    if (!TryContinueLoop(terminator, conditional: true, emit, out error))
                    {
                        return false;
                    }

                    index = next;
                    continue;
                }

                if (!IsStructuredCondition(terminator.Opcode) ||
                    !TryResolveBranchBlock(blocks, terminator, out var target) || target <= index)
                {
                    error = $"unstructured {terminator.Opcode} at 0x{terminator.Pc:X}";
                    return false;
                }

                // if (taken) break; -- only out of the innermost loop, to the block after its latch.
                if (_structuredLoopExit >= 0 && target == _structuredLoopExit)
                {
                    if (emit)
                    {
                        TryGetBranchCondition(terminator, out var leaveLoop);
                        var breakLabel = _module.AllocateId();
                        var stayLabel = _module.AllocateId();
                        _module.AddStatement(SpirvOp.SelectionMerge, stayLabel, 0);
                        _module.AddStatement(SpirvOp.BranchConditional, leaveLoop, breakLabel, stayLabel);
                        _module.AddLabel(breakLabel);
                        _module.AddStatement(SpirvOp.Branch, _structuredLoopMerge);
                        _module.AddLabel(stayLabel);
                    }

                    index = next;
                    continue;
                }

                // Outside a loop body, the last block of a range always exits to leave, so a branch there from inside
                // the range is one past its end: if (!taken) { the rest of the range }.
                var exitsAtLeave = latch < 0 && leave != end;
                if (exitsAtLeave && target == leave && SkipLandsBefore(skipsAtEntry, index, end))
                {
                    // A skip from this range lands in its rest, at this level, so the rest cannot move into a construct
                    // of its own (if (!taken) { rest }): the branch to leave becomes a skip too.
                    if (emit)
                    {
                        TryGetBranchCondition(terminator, out var skips);
                        Store(SkipPending(), _module.AddInstruction(SpirvOp.Select, _uintType, skips,
                            UInt((uint)target + 1), UInt(0)));
                    }

                    _pendingSkips.Add(target);
                    index = next;
                    continue;
                }

                if (exitsAtLeave && target == leave)
                {
                    if (!emit)
                    {
                        if (!TryStructureRange(blocks, next, end, leave, emit: false, out error))
                        {
                            return false;
                        }
                    }
                    else
                    {
                        TryGetBranchCondition(terminator, out var skips);
                        var restLabel = _module.AllocateId();
                        var skipLabel = _module.AllocateId();
                        _module.AddStatement(SpirvOp.SelectionMerge, skipLabel, 0);
                        _module.AddStatement(SpirvOp.BranchConditional, skips, skipLabel, restLabel);
                        _module.AddLabel(restLabel);
                        if (!TryStructureRange(blocks, next, end, leave, emit: true, out error))
                        {
                            return false;
                        }

                        _module.AddStatement(SpirvOp.Branch, skipLabel);
                        _module.AddLabel(skipLabel);
                    }

                    index = end;
                    continue;
                }

                if (exitsAtLeave && target == end)
                {
                    error = $"a branch at 0x{terminator.Pc:X} enters the block after its construct";
                    return false;
                }

                if (target > end || (latch >= 0 && target == end) || (_anyForwardBranch && SkipLandsInside(index, target)))
                {
                    if (_anyForwardBranch || (latch < 0 && target > end))
                    {
                        // Past the enclosing structure: a skip, which lands where an enclosing range reaches target.
                        if (emit)
                        {
                            TryGetBranchCondition(terminator, out var skips);
                            Store(SkipPending(), _module.AddInstruction(SpirvOp.Select, _uintType, skips,
                                UInt((uint)target + 1), UInt(0)));
                        }

                        _pendingSkips.Add(target);
                        index = next;
                        continue;
                    }

                    error = $"unstructured {terminator.Opcode} at 0x{terminator.Pc:X}";
                    return false;
                }

                if (target == next)
                {
                    index = next;
                    continue;
                }

                // if/else: the skipped range ends with an s_branch over the taken range. An s_branch to leave joins
                // at the end of this range, which exits there too; the taken range then runs to that end.
                var thenLast = TerminatorOf(blocks[target - 1]);
                if (target < blocks.Count && target - 1 > index && thenLast.Opcode == "SBranch" &&
                    TryResolveBranchBlock(blocks, thenLast, out var joinTarget) &&
                    ((joinTarget > target && joinTarget <= end && !(latch >= 0 && joinTarget == end)) ||
                     (exitsAtLeave && joinTarget == leave)) &&
                    !(_anyForwardBranch && EntersElse(blocks, next, target, Math.Min(joinTarget, end))))
                {
                    var elseEnd = joinTarget <= end ? joinTarget : end;
                    if (!emit)
                    {
                        if (!TryStructureRange(blocks, next, target, joinTarget, emit: false, out error) ||
                            !TryStructureRange(blocks, target, elseEnd, joinTarget, emit: false, out error))
                        {
                            return false;
                        }
                    }
                    else
                    {
                        TryGetBranchCondition(terminator, out var taken);
                        var thenLabel = _module.AllocateId();
                        var elseLabel = _module.AllocateId();
                        var joinLabel = _module.AllocateId();
                        _module.AddStatement(SpirvOp.SelectionMerge, joinLabel, 0);
                        _module.AddStatement(SpirvOp.BranchConditional, taken, elseLabel, thenLabel);
                        _module.AddLabel(thenLabel);
                        if (!TryStructureRange(blocks, next, target, joinTarget, emit: true, out error))
                        {
                            return false;
                        }

                        _module.AddStatement(SpirvOp.Branch, joinLabel);
                        _module.AddLabel(elseLabel);
                        if (!TryStructureRange(blocks, target, elseEnd, joinTarget, emit: true, out error))
                        {
                            return false;
                        }

                        _module.AddStatement(SpirvOp.Branch, joinLabel);
                        _module.AddLabel(joinLabel);
                    }

                    index = elseEnd;
                    continue;
                }

                // if (!taken) { skipped range }
                if (!emit)
                {
                    if (!TryStructureRange(blocks, next, target, target, emit: false, out error))
                    {
                        return false;
                    }
                }
                else
                {
                    TryGetBranchCondition(terminator, out var taken);
                    var bodyLabel = _module.AllocateId();
                    var mergeLabel = _module.AllocateId();
                    _module.AddStatement(SpirvOp.SelectionMerge, mergeLabel, 0);
                    _module.AddStatement(SpirvOp.BranchConditional, taken, mergeLabel, bodyLabel);
                    _module.AddLabel(bodyLabel);
                    if (!TryStructureRange(blocks, next, target, target, emit: true, out error))
                    {
                        return false;
                    }

                    _module.AddStatement(SpirvOp.Branch, mergeLabel);
                    _module.AddLabel(mergeLabel);
                }

                index = target;
            }

            // A skip from this range that is still pending lands after it, where an enclosing range runs, unless its
            // target lies inside a construct here or it would leave a loop body.
            for (var skip = skipsAtEntry; skip < _pendingSkips.Count; skip++)
            {
                if (_pendingSkips[skip] < end || latch >= 0)
                {
                    error = _pendingSkips[skip] < blocks.Count
                        ? $"a forward branch enters the construct at 0x{blocks[_pendingSkips[skip]].StartPc:X}"
                        : "a forward branch leaves a loop";
                    return false;
                }
            }

            return true;
        }

        private bool TryStructureProgram(IReadOnlyList<ShaderBlock> blocks, bool emit, out string error)
        {
            _pendingSkips.Clear();
            return TryStructureRange(blocks, 0, blocks.Count, blocks.Count, emit, out error);
        }

        // Forward branches past the structure they are in ("skips"): the branch stores its target block (plus one)
        // in skipPending, and the blocks walked before an enclosing range reaches the target run only while it is
        // zero, which the target stores again. _pendingSkips holds the target block of each skip not landed yet.
        private readonly List<int> _pendingSkips = [];
        private uint _skipPending;

        private uint SkipPending()
        {
            if (_skipPending == 0)
            {
                _skipPending = _module.AddGlobalVariable(_privateUintPointer, SpirvStorageClass.Private, _module.Constant(_uintType, 0));
                _interfaces.Add(_skipPending);
                _module.AddName(_skipPending, "skipPending");
            }

            return _skipPending;
        }

        // Whether a skip from this range (the pending skips from skipsAtEntry on) lands after index and before end.
        private bool SkipLandsBefore(int skipsAtEntry, int index, int end)
        {
            for (var skip = skipsAtEntry; skip < _pendingSkips.Count; skip++)
            {
                if (_pendingSkips[skip] > index && _pendingSkips[skip] < end)
                {
                    return true;
                }
            }

            return false;
        }

        // Opens if (skipPending == 0) around the next block and its construct while a skip from this range is
        // pending; disposing it closes the selection.
        private SkipGuard GuardPendingSkips(bool emit, int skipsAtEntry)
        {
            if (!emit || _pendingSkips.Count == skipsAtEntry)
            {
                return default;
            }

            var runLabel = _module.AllocateId();
            var mergeLabel = _module.AllocateId();
            var none = _module.AddInstruction(SpirvOp.IEqual, _boolType, Load(_uintType, SkipPending()), UInt(0));
            _module.AddStatement(SpirvOp.SelectionMerge, mergeLabel, 0);
            _module.AddStatement(SpirvOp.BranchConditional, none, runLabel, mergeLabel);
            _module.AddLabel(runLabel);
            return new SkipGuard(_module, mergeLabel);
        }

        private readonly struct SkipGuard(SpirvModuleBuilder? module, uint mergeLabel) : IDisposable
        {
            public void Dispose()
            {
                if (module is null)
                {
                    return;
                }

                module.AddStatement(SpirvOp.Branch, mergeLabel);
                module.AddLabel(mergeLabel);
            }
        }

        // The innermost structured loop's exit block and merge label, for its breaks; -1 outside loops.
        private int _structuredLoopExit = -1;
        private uint _structuredLoopMerge;

        // The innermost structured loop's header block and continue label, for a branch back to the header before
        // its latch. Under a conditional latch such a continue sets _structuredLoopContinued, so the continue block
        // goes back to the header whatever the latch condition.
        private int _structuredLoopHeader = -1;
        private uint _structuredLoopContinue;
        private bool _structuredLoopLatchConditional;
        private uint _structuredLoopContinued;

        // continue; or if (taken) continue; -- a branch back to the innermost loop's header before its latch. With a
        // skip pending, the skip guard around its block keeps it from running while the skip is taken.
        private bool TryContinueLoop(Gen5ShaderInstruction terminator, bool conditional, bool emit, out string error)
        {
            error = string.Empty;
            if (!emit)
            {
                return true;
            }

            var stayLabel = 0u;
            if (conditional)
            {
                TryGetBranchCondition(terminator, out var taken);
                var continueLabel = _module.AllocateId();
                stayLabel = _module.AllocateId();
                _module.AddStatement(SpirvOp.SelectionMerge, stayLabel, 0);
                _module.AddStatement(SpirvOp.BranchConditional, taken, continueLabel, stayLabel);
                _module.AddLabel(continueLabel);
            }

            if (_structuredLoopLatchConditional)
            {
                if (_structuredLoopContinued == 0)
                {
                    _structuredLoopContinued = DeclarePrivateValue(_boolType);
                    _module.AddName(_structuredLoopContinued, "loopContinued");
                }

                Store(_structuredLoopContinued, _module.ConstantBool(true));
            }

            _module.AddStatement(SpirvOp.Branch, _structuredLoopContinue);
            // The rest of an unconditional continue's block is unreachable; it still closes its constructs.
            _module.AddLabel(conditional ? stayLabel : _module.AllocateId());
            return true;
        }

        // The last block in [header, end) that branches back to header, unconditionally or on a
        // wave-uniform condition.
        private bool TryFindLoopLatch(IReadOnlyList<ShaderBlock> blocks, int header, int end, out int latch)
        {
            latch = -1;
            for (var index = end - 1; index >= header; index--)
            {
                var terminator = TerminatorOf(blocks[index]);
                if ((IsStructuredCondition(terminator.Opcode) || terminator.Opcode == "SBranch") &&
                    TryResolveBranchBlock(blocks, terminator, out var target) && target == header)
                {
                    latch = index;
                    return true;
                }
            }

            return false;
        }

        // do { blocks [header, latch] } while (latch condition). Each body entry counts one
        // iteration, including an entry that leaves through an early break or continue.
        private bool TryStructureLoop(IReadOnlyList<ShaderBlock> blocks, int header, int latch, bool emit, out string error)
        {
            var outerExit = _structuredLoopExit;
            var outerMerge = _structuredLoopMerge;
            var outerHeader = _structuredLoopHeader;
            var outerContinue = _structuredLoopContinue;
            var outerLatchConditional = _structuredLoopLatchConditional;
            var outerContinued = _structuredLoopContinued;
            var outerLeaves = _structuredLoopLeaves;
            _structuredLoopLeaves = [];
            try
            {
                if (!TryStructureLoopCore(blocks, header, latch, emit, out error))
                {
                    return false;
                }

                _pendingSkips.AddRange(_structuredLoopLeaves);
                return true;
            }
            finally
            {
                _structuredLoopLeaves = outerLeaves;
                _structuredLoopExit = outerExit;
                _structuredLoopMerge = outerMerge;
                _structuredLoopHeader = outerHeader;
                _structuredLoopContinue = outerContinue;
                _structuredLoopLatchConditional = outerLatchConditional;
                _structuredLoopContinued = outerContinued;
            }
        }

        private bool TryStructureLoopCore(IReadOnlyList<ShaderBlock> blocks, int header, int latch, bool emit, out string error)
        {
            _structuredLoopExit = latch + 1;
            _structuredLoopHeader = header;
            _structuredLoopLatchConditional = TerminatorOf(blocks[latch]).Opcode != "SBranch";
            _structuredLoopContinued = 0;
            if (!emit)
            {
                _structuredLoopMerge = 0;
                _structuredLoopContinue = 0;
                return TryStructureRange(blocks, header, latch + 1, latch + 1, emit: false, out error, latch);
            }

            var headerLabel = _module.AllocateId();
            var bodyLabel = _module.AllocateId();
            var continueLabel = _module.AllocateId();
            var mergeLabel = _module.AllocateId();
            _structuredLoopMerge = mergeLabel;
            _structuredLoopContinue = continueLabel;
            var loopGuard = _maxDispatcherSteps > 0 ? NewLoopGuard() : 0u;
            if (loopGuard != 0)
            {
                Store(loopGuard, UInt(0));
            }

            _module.AddStatement(SpirvOp.Branch, headerLabel);
            _module.DeclareLoopHeader(headerLabel);
            _module.AddLabel(headerLabel);
            _module.AddStatement(SpirvOp.LoopMerge, mergeLabel, continueLabel, 0);
            _module.AddStatement(SpirvOp.Branch, bodyLabel);
            _module.AddLabel(bodyLabel);
            if (!TryStructureRange(blocks, header, latch + 1, latch + 1, emit: true, out error, latch))
            {
                return false;
            }

            _module.AddStatement(SpirvOp.Branch, continueLabel);
            _module.AddLabel(continueLabel);
            var terminator = TerminatorOf(blocks[latch]);
            var again = _module.ConstantBool(true);
            if (terminator.Opcode != "SBranch")
            {
                TryGetBranchCondition(terminator, out again);
            }

            if (_structuredLoopContinued != 0)
            {
                var continued = Load(_boolType, _structuredLoopContinued);
                Store(_structuredLoopContinued, _module.ConstantBool(false));
                again = _module.AddInstruction(SpirvOp.LogicalOr, _boolType, again, continued);
            }

            if (_maxDispatcherSteps > 0)
            {
                var steps = IAdd(Load(_uintType, loopGuard), UInt(1));
                Store(loopGuard, steps);
                var withinLimit = _module.AddInstruction(SpirvOp.ULessThan, _boolType, steps, UInt((uint)_maxDispatcherSteps));
                again = _module.AddInstruction(SpirvOp.LogicalAnd, _boolType, again, withinLimit);
            }

            _module.AddStatement(SpirvOp.BranchConditional, again, headerLabel, mergeLabel);
            _module.AddLabel(mergeLabel);
            return true;
        }

        // s_waitcnt_vscnt (SOPK 0x17) with the null register and a zero count waits until every vector store of the wave
        // has completed. Before an atomic or a GLC store that tells other waves the data is ready (a BVH refit's child
        // bounds before the parent's count), those stores must be visible first: a device-scope acquire-release over
        // uniform and image memory keeps that order. A memory barrier, not a control barrier: the dispatcher's lanes need
        // not meet. Nonzero counts leave stores in flight and order nothing.
        private void EmitVectorStoreCompletion(Gen5ShaderInstruction instruction)
        {
            var word = instruction.Words.Count == 0 ? 0u : instruction.Words[0];
            if (((word >> 23) & 0x1F) != 0x17 || ((word >> 16) & 0x7F) != 125 || (word & 0x3F) != 0)
            {
                return;
            }

            EmitDeviceMemoryBarrier();
        }

        // A device-scope acquire-release over uniform and image memory.
        private void EmitDeviceMemoryBarrier() =>
            _module.AddStatement(SpirvOp.MemoryBarrier, UInt(1), UInt(0x8 | 0x40 | 0x800));

        private IReadOnlySet<uint>? _acquireWaits;

        // The waits that are acquires (Gen5ReadOrderAnalysis).
        private IReadOnlySet<uint> AcquireWaits => _acquireWaits ??= Ir.Gen5ReadOrderAnalysis.AcquireWaits(_request.Program.Instructions);

        // Disable forward structuring to use the dispatcher fallback with a compute prefix.
        private static readonly bool StructuredForwardBlocks = !string.Equals(
            Environment.GetEnvironmentVariable("SHARPEMU_STRUCTURED_FORWARD_BLOCKS"), "0", StringComparison.Ordinal);

        // The natural loops of the program: each block targeted by a backward branch heads a
        // loop that ends at the last block branching back to it. Loops must nest; a program
        // whose loops overlap keeps the block dispatcher.
        private Dictionary<int, int> _loopLatchByHeader = [];

        private bool TryBuildLoopRegions(IReadOnlyList<ShaderBlock> blocks, out Dictionary<int, int> latchByHeader)
        {
            latchByHeader = [];
            for (var index = 0; index < blocks.Count; index++)
            {
                var terminator = _request.Program.Instructions[blocks[index].EndIndex - 1];
                if (terminator.Opcode != "SBranch" && !terminator.Opcode.StartsWith("SCbranch", StringComparison.Ordinal))
                {
                    continue;
                }

                if (!TryGetBranchTargetPc(terminator, out var targetPc))
                {
                    return false;
                }

                if (IsExitBranchTarget(_request.Program.Instructions, targetPc))
                {
                    continue;
                }

                if (!TryFindBlock(blocks, targetPc, out var target))
                {
                    return false;
                }

                if (target <= index)
                {
                    latchByHeader[target] = latchByHeader.TryGetValue(target, out var latch) ? Math.Max(latch, index) : index;
                }
            }

            foreach (var (outerHeader, outerLatch) in latchByHeader)
            {
                foreach (var (innerHeader, innerLatch) in latchByHeader)
                {
                    if (outerHeader < innerHeader && innerHeader <= outerLatch && innerLatch > outerLatch)
                    {
                        return false;
                    }
                }
            }

            return true;
        }

        // Emits blocks first..last in order; a nested loop header opens a structured loop.
        private bool TryEmitStructuredRange(IReadOnlyList<ShaderBlock> blocks, int first, int last, int enclosingHeader, out string error)
        {
            error = string.Empty;
            for (var index = first; index <= last;)
            {
                if (!_emittingOutlinedBody && _outlinedBodies.TryGetValue(index, out var outlined))
                {
                    EmitOutlinedBodyCall(index, outlined.Function);
                    index = outlined.Last + 1;
                    continue;
                }

                if (index != enclosingHeader && _loopLatchByHeader.TryGetValue(index, out var latch))
                {
                    if (!TryEmitStructuredLoop(blocks, index, latch, out error))
                    {
                        return false;
                    }

                    index = latch + 1;
                    continue;
                }

                var isNext = _module.AddInstruction(
                    SpirvOp.LogicalAnd,
                    _boolType,
                    Load(_boolType, _programActive),
                    _module.AddInstruction(SpirvOp.IEqual, _boolType, Load(_uintType, _programCounter), UInt((uint)index)));
                var blockBody = _module.AllocateId();
                var blockMerge = _module.AllocateId();
                _module.AddStatement(SpirvOp.SelectionMerge, blockMerge, 0);
                _module.AddStatement(SpirvOp.BranchConditional, isNext, blockBody, blockMerge);
                _module.AddLabel(blockBody);
                if (!TryEmitBlock(blocks, index, out error))
                {
                    error = $"block=0x{blocks[index].StartPc:X}: {error}";
                    return false;
                }

                _module.AddStatement(SpirvOp.Branch, blockMerge);
                _module.AddLabel(blockMerge);
                index++;
            }

            return true;
        }

        // One natural loop: the body runs its blocks in order and repeats while the next block
        // is the header. An exit leaves the program counter past the loop (or at an outer
        // header), so the guards after the loop pick up where the invocation continues.
        private bool TryEmitStructuredLoop(IReadOnlyList<ShaderBlock> blocks, int header, int latch, out string error)
        {
            // Once a single-block loop is entered, its back edge already proves that
            // this block is active and next. Keep its entry guard outside the loop;
            // a conditional around every iteration obstructs driver optimization.
            var singleBlock = header == latch;
            var entryMerge = singleBlock ? _module.AllocateId() : 0u;
            var skippedEntry = singleBlock ? _module.AllocateId() : 0u;
            var loopHeader = _module.AllocateId();
            var loopBody = _module.AllocateId();
            var loopContinue = _module.AllocateId();
            var loopMerge = _module.AllocateId();
            // Each loop counts its own iterations from zero, so the budget neither carries from
            // one loop to the next nor lets an inner loop reset its parent's count.
            var loopGuard = _maxDispatcherSteps > 0 ? NewLoopGuard() : 0u;
            if (singleBlock)
            {
                var enters = LogicalAnd(Load(_boolType, _programActive),
                    _module.AddInstruction(SpirvOp.IEqual, _boolType, Load(_uintType, _programCounter), UInt((uint)header)));
                var enterLabel = _module.AllocateId();
                _module.AddStatement(SpirvOp.SelectionMerge, entryMerge, 0);
                _module.AddStatement(SpirvOp.BranchConditional, enters, enterLabel, skippedEntry);
                _module.AddLabel(enterLabel);
                if (loopGuard != 0)
                {
                    Store(loopGuard, UInt(0));
                }

                _module.AddStatement(SpirvOp.Branch, loopHeader);
            }
            else
            {
                if (loopGuard != 0)
                {
                    Store(loopGuard, UInt(0));
                }

                _module.AddStatement(SpirvOp.Branch, loopHeader);
            }
            _module.DeclareLoopHeader(loopHeader);
            _module.AddLabel(loopHeader);
            // Skip inactive loop regions before the body reaches the driver optimizer.
            // Permit forward branches into any block in the loop, not only its header.
            var currentBlock = Load(_uintType, _programCounter);
            var withinLoop = LogicalAnd(
                _module.AddInstruction(SpirvOp.UGreaterThanEqual, _boolType, currentBlock, UInt((uint)header)),
                _module.AddInstruction(SpirvOp.ULessThanEqual, _boolType, currentBlock, UInt((uint)latch)));
            var enterLoop = LogicalAnd(Load(_boolType, _programActive), withinLoop);
            _module.AddStatement(SpirvOp.LoopMerge, loopMerge, loopContinue, 0);
            _module.AddStatement(SpirvOp.BranchConditional, enterLoop, loopBody, loopMerge);
            _module.AddLabel(loopBody);
            if (!(singleBlock
                    ? TryEmitBlock(blocks, header, out error)
                    : TryEmitStructuredRange(blocks, header, latch, header, out error)))
            {
                return false;
            }

            _module.AddStatement(SpirvOp.Branch, loopContinue);
            _module.AddLabel(loopContinue);
            var again = _module.AddInstruction(
                SpirvOp.LogicalAnd,
                _boolType,
                Load(_boolType, _programActive),
                _module.AddInstruction(SpirvOp.IEqual, _boolType, Load(_uintType, _programCounter), UInt((uint)header)));
            if (_maxDispatcherSteps > 0)
            {
                // The dispatcher's safety valve, counted per loop iteration: a mistranslated
                // exit ends the invocation instead of wedging the GPU queue.
                var steps = IAdd(Load(_uintType, loopGuard), UInt(1));
                Store(loopGuard, steps);
                var withinLimit = _module.AddInstruction(SpirvOp.ULessThan, _boolType, steps, UInt((uint)_maxDispatcherSteps));
                again = _module.AddInstruction(SpirvOp.LogicalAnd, _boolType, again, withinLimit);
            }

            _module.AddStatement(SpirvOp.BranchConditional, again, loopHeader, loopMerge);
            _module.AddLabel(loopMerge);
            if (singleBlock)
            {
                _module.AddStatement(SpirvOp.Branch, entryMerge);
                _module.AddLabel(skippedEntry);
                // A skipped entry never runs the loop, so its own counter has nothing to count;
                // the shared-budget increment that used to sit here is gone with the shared budget.
                _module.AddStatement(SpirvOp.Branch, entryMerge);
                _module.AddLabel(entryMerge);
            }
            return true;
        }

        private static string FormatBlockStarts(IReadOnlyList<ShaderBlock> blocks)
        {
            const int maxBlocks = 32;
            var count = Math.Min(blocks.Count, maxBlocks);
            var starts = new string[count];
            for (var index = 0; index < count; index++)
            {
                starts[index] = $"0x{blocks[index].StartPc:X}";
            }

            return blocks.Count <= maxBlocks
                ? string.Join(",", starts)
                : string.Join(",", starts) + $",...({blocks.Count})";
        }

        private static bool IsExitBranchTarget(
            IReadOnlyList<Gen5ShaderInstruction> instructions,
            uint targetPc)
        {
            if (instructions.Count == 0)
            {
                return false;
            }

            var last = instructions[^1];
            var lastEndPc = last.Pc + (uint)(last.Words.Count * sizeof(uint));
            return targetPc >= lastEndPc;
        }

        private bool TryGetBranchCondition(Gen5ShaderInstruction terminator, out uint condition)
        {
            _halfWaveBranchPc = terminator.Pc;
            condition = terminator.Opcode switch
            {
                "SCbranchScc0" => LogicalNot(Load(_boolType, _scc)),
                "SCbranchScc1" => Load(_boolType, _scc),
                "SCbranchVccz" => LogicalNot(WaveMaskHasLanes(106)),
                "SCbranchVccnz" => WaveMaskHasLanes(106),
                "SCbranchExecz" => LogicalNot(WaveMaskHasLanes(126)),
                "SCbranchExecnz" => WaveMaskHasLanes(126),
                // The emulator does not expose a shader debug session.
                "SCbranchCdbgsys" or
                "SCbranchCdbguser" or
                "SCbranchCdbgsysOrUser" or
                "SCbranchCdbgsysAndUser" => _module.ConstantBool(false),
                _ => 0,
            };
            _halfWaveBranchPc = NoBranchPc;
            return condition != 0;
        }

        private bool TryEmitInstruction(
            Gen5ShaderInstruction instruction,
            out string error)
        {
            error = string.Empty;
            if (instruction.Control is SharedBodyCallControl sharedCall)
            {
                return TryEmitSharedBodyCall(sharedCall, out error);
            }

            // No shader trap handler is installed, so S_TRAP has no effect.
            if (instruction.Control is ShaderCallEntryControl call)
            {
                var returnAddress = ProgramAddress(call.ReturnAddress);
                StoreS(call.ReturnRegister, Narrow(returnAddress));
                StoreS(call.ReturnRegister + 1, Narrow(ShiftRightLogical64(returnAddress, ULong(32))));
                if (_sharedCalls is { } entries && entries.SlotByEntryPc.TryGetValue(instruction.Pc, out var slot))
                {
                    Store(_callSlot, UInt(slot));
                }

                if (call.RuntimeArgument)
                {
                    EmitCallRecordLookup(call);
                }

                return true;
            }

            if (_sharedCalls is { } shared && !_emittingCallRecord && shared.TryGetRecordPcs(instruction.Pc, out var recordPcs) &&
                _request.Memory.TryGetIndex(instruction.Pc, 0, out _))
            {
                return TryEmitSharedCallInstruction(instruction, recordPcs, out error);
            }
            if (instruction.Opcode == "STrap")
            {
                return true;
            }
            if (instruction.Opcode == "SSendmsg" && _stage == Gen5SpirvStage.Mesh)
            {
                return TryEmitMeshAllocation(instruction, out error);
            }
            if (instruction.Opcode == "SWaitcnt" && AcquireWaits.Contains(instruction.Pc))
            {
                // A read that this wait orders after a GLC load or a returning atomic (Gen5ReadOrderAnalysis): an acquire.
                EmitDeviceMemoryBarrier();
            }

            if (instruction.Opcode == "SWaitcnt" && instruction.Encoding == Gen5ShaderEncoding.Sopk)
            {
                EmitVectorStoreCompletion(instruction);
                return true;
            }

            if (instruction.Opcode is
                "SNop" or
                "SSetregB32" or
                "SWaitcnt" or
                "SInstPrefetch" or
                "STtraceData" or
                "STtraceDataImm" or
                // Wave scheduling priority hint; no effect on results.
                "SSetprio" or
                // NGG shaders bracket their exports with s_sendmsg
                // (GS_ALLOC_REQ/DEALLOC) to reserve hardware export space;
                // exports are translated directly, so the message is moot.
                "SSendmsg")
            {
                return true;
            }

            if (instruction.Opcode == "SBarrier")
            {
                if (_stage == Gen5SpirvStage.Mesh)
                {
                    if (!_directMeshBlocks) Store(_meshBarrierWaiting, _module.ConstantBool(true));
                    return true;
                }
                if (_stage is Gen5SpirvStage.Compute or Gen5SpirvStage.Mesh)
                {
                    // s_waitcnt vmcnt(0) + s_barrier also publishes buffer and image
                    // stores to the workgroup: AcquireRelease over uniform, workgroup
                    // and image memory.
                    var workgroup = UInt(2);
                    var semantics = UInt(0x8 | 0x40 | 0x100 | 0x800);
                    _module.AddStatement(
                        SpirvOp.ControlBarrier,
                        workgroup,
                        workgroup,
                        semantics);
                }
                return true;
            }

            if (instruction.Control is Gen5ScalarMemoryControl scalarMemory)
            {
                return TryEmitScalarMemory(instruction, scalarMemory, out error);
            }

            if (instruction.Control is Gen5InterpolationControl interpolation)
            {
                return TryEmitInterpolation(instruction, interpolation, out error);
            }

            if (instruction.Control is Gen5ImageControl image)
            {
                return TryEmitImage(instruction, image, out error);
            }

            if (instruction.Control is Gen5RayIntersectControl rayIntersect)
            {
                _deviceAddressInstructionPc = instruction.Pc;
                if (rayIntersect.Bvh8)
                    EmitExecConditional(() => EmitBvh8(rayIntersect));
                else
                    EmitRayIntersect(rayIntersect, instruction.Opcode == "ImageBvh64IntersectRay");
                return true;
            }

            if (instruction.Control is Gen5GlobalMemoryControl globalMemory)
            {
                return TryEmitGlobalMemory(instruction, globalMemory, out error);
            }

            if (instruction.Control is Gen5BufferMemoryControl bufferMemory)
            {
                return TryEmitBufferMemory(instruction, bufferMemory, out error);
            }

            if (instruction.Control is Gen5ExportControl export)
            {
                return TryEmitExport(instruction, export, out error);
            }

            if (instruction.Control is Gen5DataShareControl)
            {
                return TryEmitDataShare(instruction, out error);
            }

            if (instruction.Encoding is
                Gen5ShaderEncoding.Sop1 or
                Gen5ShaderEncoding.Sop2 or
                Gen5ShaderEncoding.Sopc or
                Gen5ShaderEncoding.Sopk)
            {
                return TryEmitScalarAlu(instruction, out error);
            }

            if (instruction.Opcode == "SDcacheInv")
            {
                // The host has no scalar data cache: a scalar read that follows already observes memory.
                return true;
            }

            if (instruction.Opcode is "SMemtime" or "SMemrealtime")
            {
                var clock = ReadShaderClock();
                StoreS(instruction.Destinations[0].Value, Narrow(clock));
                StoreS(instruction.Destinations[1].Value, Narrow(ShiftRightLogical64(clock, ULong(32))));
                return true;
            }

            if (instruction.Encoding is
                Gen5ShaderEncoding.Sopp or
                Gen5ShaderEncoding.Smrd or
                Gen5ShaderEncoding.Smem)
            {
                return true;
            }

            return TryEmitVectorAlu(instruction, out error);
        }

        private bool TryEmitDataShare(
            Gen5ShaderInstruction instruction,
            out string error)
        {
            error = string.Empty;
            if (instruction.Control is Gen5DataShareControl { Gds: true } globalShare)
            {
                return TryEmitGlobalDataShare(instruction, globalShare, out error);
            }

            if (instruction.Control is not Gen5DataShareControl control)
            {
                error = "invalid LDS instruction";
                return false;
            }

            switch (instruction.Opcode)
            {
                case "DsSwizzleB32":
                    return TryEmitDataShareSwizzle(instruction, control, out error);
                case "DsBpermuteB32":
                    return TryEmitDataShareBpermute(instruction, control, out error);
            }

            if ((_lds == 0 && _ldsRingBase == 0 && _ldsSpillBase == 0 || _ldsElementPointer == 0) && _laneLdsSlotByPc?.ContainsKey(instruction.Pc) != true)
            {
                error = "invalid LDS instruction";
                return false;
            }

            switch (instruction.Opcode)
            {
                case "DsAppend":
                case "DsConsume":
                    return TryEmitDataShareWaveCounter(instruction, control, out error);
                case "DsBvhStackPush8Pop1RtnB32":
                    EmitExecConditional(() => EmitBvhStack(instruction, control.SingleOffsetBytes));
                    return true;
                case "DsMskorB32":
                    return TryEmitDataShareAtomic(instruction, control, out error);
                case "DsWriteB32":
                case "DsWriteAddtidB32":
                {
                    if (instruction.Sources.Count < 2)
                    {
                        error = "missing LDS write source";
                        return false;
                    }

                    if (_laneLdsSlotByPc is { } writeSlots && writeSlots.TryGetValue(instruction.Pc, out var writeSlot))
                    {
                        var value = GetRawSource(instruction, 1);
                        EmitConditional(Load(_boolType, _exec), () => Store(writeSlot, value));
                        return true;
                    }

                    var address = GetRawSource(instruction, 0);
                    if (instruction.Opcode == "DsWriteAddtidB32")
                    {
                        address = IAdd(BitwiseAnd(address, UInt(0xFFFF)), ShiftLeftLogical(GuestWaveLane(), UInt(2)));
                    }
                    StoreLds(
                        LdsIndex(address, control.SingleOffsetBytes),
                        GetRawSource(instruction, 1));
                    return true;
                }
                case "DsWriteB8":
                case "DsWriteB16":
                case "DsWriteB8D16Hi":
                case "DsWriteB16D16Hi":
                {
                    if (instruction.Sources.Count < 2)
                    {
                        error = "missing LDS sub-dword write source";
                        return false;
                    }

                    // The LDS is an array of dwords: replace the byte or half-word the address selects. Lanes of
                    // a compute or mesh workgroup write neighbouring bytes of one dword, so the shared array is
                    // updated with an AND that clears the field and an OR that sets it (EmitLdsAtomic is a plain
                    // read-modify-write on the Private array of a vertex or pixel stage).
                    var halfWord = instruction.Opcode is "DsWriteB16" or "DsWriteB16D16Hi";
                    var writeAddress = GetRawSource(instruction, 0);
                    var writeByteAddress = control.SingleOffsetBytes == 0
                        ? writeAddress
                        : IAdd(writeAddress, UInt(control.SingleOffsetBytes));
                    var field = halfWord ? 0xFFFFu : 0xFFu;
                    var writeShift = ShiftLeftLogical(BitwiseAnd(writeByteAddress, UInt(halfWord ? 2u : 3u)), UInt(3));
                    var clearMask = _module.AddInstruction(
                        SpirvOp.Not,
                        _uintType,
                        ShiftLeftLogical(UInt(field), writeShift));
                    // The D16_HI forms store the field the data register's upper half holds.
                    var writeData = GetRawSource(instruction, 1);
                    if (instruction.Opcode.EndsWith("D16Hi", StringComparison.Ordinal))
                    {
                        writeData = ShiftRightLogical(writeData, UInt(16));
                    }

                    var fieldValue = ShiftLeftLogical(BitwiseAnd(writeData, UInt(field)), writeShift);
                    var fieldIndex = LdsIndex(writeAddress, control.SingleOffsetBytes);
                    EmitExecConditional(() =>
                    {
                        var fieldPointer = LdsPointer(fieldIndex);
                        uint Merge(uint observed) => BitwiseOr(BitwiseAnd(observed, clearMask), fieldValue);
                        if (_ldsPrivate)
                        {
                            Store(fieldPointer, Merge(Load(_uintType, fieldPointer)));
                            return;
                        }

                        // One compare-exchange per lane replaces the whole field: two lanes that store into the same
                        // field leave one of their values, as on the hardware, not the OR of both.
                        EmitAtomicWordUpdate(fieldPointer, Merge, scope: 2);
                    }, LdsInRange(fieldIndex));
                    return true;
                }
                case "DsWriteB64":
                {
                    if (instruction.Sources.Count < 3)
                    {
                        error = "missing LDS write64 source";
                        return false;
                    }

                    var address = GetRawSource(instruction, 0);
                    var offset = control.SingleOffsetBytes;
                    StoreLds(LdsIndex(address, offset), GetRawSource(instruction, 1), GetRawSource(instruction, 2));
                    return true;
                }
                case "DsAddU64":
                case "DsOrB64":
                {
                    if (instruction.Sources.Count < 3)
                    {
                        error = "missing LDS 64-bit atomic source";
                        return false;
                    }

                    var atomicAddress = GetRawSource(instruction, 0);
                    var isOr = instruction.Opcode == "DsOrB64";
                    // The LDS allocation is a uint array. Reinterpreting its
                    // pointer as ulong with OpBitcast is invalid SPIR-V, so use
                    // the dword fallback even when native 64-bit atomics exist.
                    // The pair is not atomic against concurrent 64-bit use.
                    var index = LdsIndex(atomicAddress, control.SingleOffsetBytes);
                    EmitExecConditional(() =>
                    {
                        var lowPointer = LdsPointer(index);
                        var highPointer = LdsPointer(index, 1);
                        var lowValue = GetRawSource(instruction, 1);
                        var highValue = GetRawSource(instruction, 2);
                        if (isOr)
                        {
                            // OR is bitwise-independent: no dword influences the
                            // other, so two 32-bit ORs are the 64-bit OR.
                            EmitLdsAtomic(
                                SpirvOp.AtomicOr,
                                lowPointer,
                                value: () => lowValue,
                                comparator: () => lowValue);
                            EmitLdsAtomic(
                                SpirvOp.AtomicOr,
                                highPointer,
                                value: () => highValue,
                                comparator: () => highValue);
                            return;
                        }

                        // ADD needs the carry out of the low dword folded into
                        // the high one. Each lane detects its own wrap from the
                        // pre-add value its atomic returned and adds exactly one
                        // carry, so the high dword ends up with the true count of
                        // wraps however the lanes interleave.
                        var originalLow = EmitLdsAtomic(
                            SpirvOp.AtomicIAdd,
                            lowPointer,
                            value: () => lowValue,
                            comparator: () => lowValue);
                        var sumLow = IAdd(originalLow, lowValue);
                        var wrapped = _module.AddInstruction(
                            SpirvOp.ULessThan,
                            _boolType,
                            sumLow,
                            originalLow);
                        var carry = _module.AddInstruction(
                            SpirvOp.Select,
                            _uintType,
                            wrapped,
                            UInt(1),
                            UInt(0));
                        var highWithCarry = IAdd(highValue, carry);
                        EmitLdsAtomic(
                            SpirvOp.AtomicIAdd,
                            highPointer,
                            value: () => highWithCarry,
                            comparator: () => highWithCarry);
                    }, LdsInRange(index, 2));

                    return true;
                }
                case "DsWriteB96":
                case "DsWriteB128":
                {
                    // ds_write_b96 stores 3 consecutive dwords, ds_write_b128
                    // stores 4, from data0..data0+N at the address's offset.
                    var dwordCount = instruction.Opcode == "DsWriteB128" ? 4 : 3;
                    if (instruction.Sources.Count < 1 + dwordCount)
                    {
                        error = "missing LDS write128 source";
                        return false;
                    }

                    var values = Enumerable.Range(1, dwordCount).Select(source => GetRawSource(instruction, source)).ToArray();
                    StoreLds(LdsIndex(GetRawSource(instruction, 0), control.SingleOffsetBytes), values);
                    return true;
                }
                case "DsWrite2B64":
                case "DsWrite2St64B64":
                    return TryEmitDataShareWritePair64(instruction, control, out error);
                case "DsWrite2B32":
                case "DsWrite2St64B32":
                {
                    if (instruction.Sources.Count < 3)
                    {
                        error = "missing LDS write2 source";
                        return false;
                    }

                    var st64 = instruction.Opcode == "DsWrite2St64B32";
                    var address = GetRawSource(instruction, 0);
                    StoreLds(
                        LdsIndex(
                            address,
                            EffectiveDsPairOffsetBytes(control.Offset0, st64)),
                        GetRawSource(instruction, 1));
                    StoreLds(
                        LdsIndex(
                            address,
                            EffectiveDsPairOffsetBytes(control.Offset1, st64)),
                        GetRawSource(instruction, 2));
                    return true;
                }
                case "DsReadB32":
                case "DsReadAddtidB32":
                {
                    if (instruction.Destinations.Count < 1 ||
                        instruction.Sources.Count < 1)
                    {
                        error = "missing LDS read operand";
                        return false;
                    }

                    if (_laneLdsSlotByPc is { } readSlots && readSlots.TryGetValue(instruction.Pc, out var readSlot))
                    {
                        StoreV(instruction.Destinations[0].Value, Load(_uintType, readSlot));
                        return true;
                    }

                    var address = GetRawSource(instruction, 0);
                    if (instruction.Opcode == "DsReadAddtidB32")
                    {
                        address = IAdd(BitwiseAnd(address, UInt(0xFFFF)), ShiftLeftLogical(GuestWaveLane(), UInt(2)));
                    }
                    var value = LoadLds(LdsIndex(address, control.SingleOffsetBytes))[0];
                    StoreV(instruction.Destinations[0].Value, value);
                    return true;
                }
                case "DsReadI8":
                {
                    if (instruction.Destinations.Count < 1 || instruction.Sources.Count < 1)
                    {
                        error = "missing LDS signed byte read operand";
                        return false;
                    }

                    var address = GetRawSource(instruction, 0);
                    var byteAddress = control.SingleOffsetBytes == 0
                        ? address
                        : IAdd(address, UInt(control.SingleOffsetBytes));
                    var word = LoadLds(LdsIndex(address, control.SingleOffsetBytes))[0];
                    var shift = ShiftLeftLogical(BitwiseAnd(byteAddress, UInt(3)), UInt(3));
                    var packed = ShiftRightLogical(word, shift);
                    var signedByte = _module.AddInstruction(
                        SpirvOp.BitFieldSExtract,
                        _intType,
                        Bitcast(_intType, packed),
                        UInt(0),
                        UInt(8));
                    StoreV(instruction.Destinations[0].Value, Bitcast(_uintType, signedByte));
                    return true;
                }
                case "DsReadU8":
                case "DsReadI16":
                case "DsReadU16":
                case "DsReadU8D16":
                case "DsReadU8D16Hi":
                case "DsReadI8D16":
                case "DsReadI8D16Hi":
                case "DsReadU16D16":
                case "DsReadU16D16Hi":
                {
                    if (instruction.Destinations.Count < 1 || instruction.Sources.Count < 1)
                    {
                        error = "missing LDS sub-dword read operand";
                        return false;
                    }

                    var address = GetRawSource(instruction, 0);
                    var byteAddress = control.SingleOffsetBytes == 0
                        ? address
                        : IAdd(address, UInt(control.SingleOffsetBytes));
                    var word = LoadLds(LdsIndex(address, control.SingleOffsetBytes))[0];
                    var byteRead = instruction.Opcode.StartsWith("DsReadU8", StringComparison.Ordinal) ||
                        instruction.Opcode.StartsWith("DsReadI8", StringComparison.Ordinal);
                    var signedRead = instruction.Opcode.StartsWith("DsReadI", StringComparison.Ordinal);
                    var shift = ShiftLeftLogical(BitwiseAnd(byteAddress, UInt(byteRead ? 3u : 2u)), UInt(3));
                    var packed = ShiftRightLogical(word, shift);
                    var value = signedRead
                        ? Bitcast(
                            _uintType,
                            _module.AddInstruction(SpirvOp.BitFieldSExtract, _intType, Bitcast(_intType, packed), UInt(0), UInt(byteRead ? 8u : 16u)))
                        : BitwiseAnd(packed, UInt(byteRead ? 0xFFu : 0xFFFFu));
                    if (instruction.Opcode.Contains("D16", StringComparison.Ordinal))
                    {
                        // The D16 forms return a 16-bit value into one half of the destination and keep the other half.
                        var half = BitwiseAnd(value, UInt(0xFFFF));
                        var current = LoadV(instruction.Destinations[0].Value);
                        value = instruction.Opcode.EndsWith("D16Hi", StringComparison.Ordinal)
                            ? BitwiseOr(BitwiseAnd(current, UInt(0x0000_FFFF)), ShiftLeftLogical(half, UInt(16)))
                            : BitwiseOr(BitwiseAnd(current, UInt(0xFFFF_0000)), half);
                    }

                    StoreV(instruction.Destinations[0].Value, value);
                    return true;
                }
                case "DsReadB64":
                case "DsReadB96":
                case "DsReadB128":
                {
                    var dwordCount = instruction.Opcode switch { "DsReadB64" => 2, "DsReadB96" => 3, _ => 4 };
                    if (instruction.Destinations.Count < dwordCount ||
                        instruction.Sources.Count < 1)
                    {
                        error = "missing LDS read operand";
                        return false;
                    }

                    var values = LoadLds(LdsIndex(GetRawSource(instruction, 0), control.SingleOffsetBytes), dwordCount);
                    for (var dword = 0; dword < dwordCount; dword++)
                    {
                        StoreV(instruction.Destinations[dword].Value, values[dword]);
                    }

                    return true;
                }
                case "DsRead2B64":
                case "DsRead2St64B64":
                    return TryEmitDataShareReadPair64(instruction, control, out error);
                case "DsRead2B32":
                case "DsRead2St64B32":
                {
                    if (instruction.Destinations.Count < 2 ||
                        instruction.Sources.Count < 1)
                    {
                        error = "missing LDS read2 operand";
                        return false;
                    }

                    var st64 = instruction.Opcode == "DsRead2St64B32";
                    var address = GetRawSource(instruction, 0);
                    // Each address of a pair is its own access, checked on its own.
                    var first = LoadLds(LdsIndex(address, EffectiveDsPairOffsetBytes(control.Offset0, st64)))[0];
                    var second = LoadLds(LdsIndex(address, EffectiveDsPairOffsetBytes(control.Offset1, st64)))[0];
                    StoreV(instruction.Destinations[0].Value, first);
                    StoreV(instruction.Destinations[1].Value, second);
                    return true;
                }
                default:
                    if (Gen5ShaderTranslator.IsDataShareAtomic(instruction.Opcode))
                    {
                        return TryEmitDataShareAtomic(instruction, control, out error);
                    }

                    error = $"unsupported LDS opcode {instruction.Opcode}";
                    return false;
            }
        }

        private static uint EffectiveDsPairOffsetBytes(uint offset, bool st64 = false) =>
            offset * (st64 ? 256u : sizeof(uint));

        private bool TryEmitDataShareWaveCounter(
            Gen5ShaderInstruction instruction,
            Gen5DataShareControl control,
            out string error)
        {
            error = string.Empty;
            if (instruction.Sources.Count < 1 || instruction.Destinations.Count < 1)
            {
                error = $"missing {instruction.Opcode} operand";
                return false;
            }

            var offset = control.SingleOffsetBytes;
            var m0 = GetRawSource(instruction, 0);
            var baseAddress = ShiftRightLogical(m0, UInt(16));
            var sizeBytes = BitwiseAnd(m0, UInt(0xFFFF));
            var inBounds = _module.AddInstruction(
                SpirvOp.ULessThan,
                _boolType,
                UInt(offset + 3),
                sizeBytes);
            var index = LdsIndex(baseAddress, offset);
            var ldsInRange = LdsInRange(index);
            if (ldsInRange != 0)
            {
                inBounds = LogicalAnd(inBounds, ldsInRange);
            }
            var destination = instruction.Destinations[0].Value;
            if (_pairedLanes)
            {
                EmitPairedWaveCounter(destination, inBounds, count => EmitAtomic(
                    instruction.Opcode == "DsAppend" ? SpirvOp.AtomicIAdd : SpirvOp.AtomicISub,
                    _uintType,
                    LdsPointer(index),
                    scope: 2,
                    semantics: 0x8 | LdsMemorySemantics,
                    value: () => count,
                    comparator: () => UInt(0)));
                return true;
            }

            var active = Load(_boolType, _exec);

            var activeMask = BooleanToWaveMask(active);
            var activeLow = _module.AddInstruction(
                SpirvOp.UConvert,
                _uintType,
                activeMask);
            var activeHigh = _module.AddInstruction(
                SpirvOp.UConvert,
                _uintType,
                ShiftRightLogical64(
                    activeMask,
                    _module.Constant64(_ulongType, 32)));
            // OpBitCount needs a 32-bit operand without maintenance9.
            var activeCount = IAdd(
                _module.AddInstruction(SpirvOp.BitCount, _uintType, activeLow),
                _module.AddInstruction(SpirvOp.BitCount, _uintType, activeHigh));
            var firstLane = _module.AddInstruction(
                SpirvOp.Select,
                _uintType,
                IsNotZero(activeLow),
                Ext(73, _uintType, activeLow),
                IAdd(Ext(73, _uintType, activeHigh), UInt(32)));
            var isFirstActive = _module.AddInstruction(
                SpirvOp.LogicalAnd,
                _boolType,
                inBounds,
                _module.AddInstruction(
                    SpirvOp.LogicalAnd,
                    _boolType,
                    active,
                    _module.AddInstruction(
                        SpirvOp.IEqual,
                        _boolType,
                        GuestWaveLane(),
                        firstLane)));

            EmitConditional(isFirstActive, () =>
            {
                var pointer = LdsPointer(index);
                uint original;
                if (_stage is Gen5SpirvStage.Compute or Gen5SpirvStage.Mesh)
                {
                    original = EmitAtomic(
                        instruction.Opcode == "DsAppend"
                            ? SpirvOp.AtomicIAdd
                            : SpirvOp.AtomicISub,
                        _uintType,
                        pointer,
                        scope: 2,
                        semantics: 0x8 | LdsMemorySemantics,
                        value: () => activeCount,
                        comparator: () => UInt(0));
                }
                else
                {
                    // Vulkan graphics stages cannot use Workgroup storage.
                    // Keep the counter in the first active lane's private LDS
                    // model, but preserve the RDNA2 wave operation: change it
                    // by the active-lane count and broadcast the old value.
                    original = Load(_uintType, pointer);
                    var changed = instruction.Opcode == "DsAppend"
                        ? IAdd(original, activeCount)
                        : _module.AddInstruction(
                            SpirvOp.ISub,
                            _uintType,
                            original,
                            activeCount);
                    Store(pointer, changed);
                }

                StoreV(destination, original);
            });

            var firstValue = LoadV(destination);
            var broadcast = BroadcastWaveValue(isFirstActive, firstValue, firstLane);

            var validResult = _module.AddInstruction(
                SpirvOp.LogicalAnd,
                _boolType,
                inBounds,
                IsNotZero64(activeMask));
            StoreV(
                destination,
                _module.AddInstruction(
                    SpirvOp.Select,
                    _uintType,
                    validResult,
                    broadcast,
                    UInt(0)));
            return true;
        }

        // The dword index of a DS address plus the instruction's byte offset.
        private uint LdsIndex(uint address, uint offsetBytes) =>
            ShiftRightLogical(offsetBytes == 0 ? address : IAdd(address, UInt(offsetBytes)), UInt(2));

        // Whether all of the dwords [index, index + dwords) lie inside the guest allocation; 0 when the allocation is unknown.
        // One unsigned compare: a negative address is a huge index and fails it.
        private uint LdsInRange(uint index, uint dwords = 1) => LdsInRange(index, dwords, _ldsGuestDwords);

        private uint LdsInRange(uint index, uint dwords, uint count) =>
            count == 0 ? 0
            : count < dwords ? _module.ConstantBool(false)
            : UCmp(SpirvOp.ULessThan, index, UInt(count - dwords + 1));

        // The index wraps onto the array (mesh LDS need not be a power of two). With a known allocation every access is behind
        // LdsInRange, so the wrap changes no address there, but it stays: paired wave64 lanes exchange words through the LDS with
        // no memory barrier between a write and the read of another lane's word, and with the raw index the NVIDIA compiler
        // moved such a read above the write (Wave64Subgroup32DeviceTests.AMinimumFoldedThroughSharedMemory_SeesEveryLane, RTX
        // 4070: minimum 8 instead of 5; passes with the wrap, as before the bound check).
        private uint LdsPointer(uint index)
        {
            if (_ldsRingBase != 0 && _meshLocalDataSlot == 0) return LocalDataRingPointer(index);
            index = (_ldsDwordCount & _ldsDwordMask) == 0
                ? BitwiseAnd(index, UInt(_ldsDwordMask))
                : _module.AddInstruction(SpirvOp.UMod, _uintType, index, UInt(_ldsDwordCount));
            if (_meshLocalDataSlot != 0) return MeshLocalDataPointer(index);
            return _ldsSpillBase != 0
                ? BlockWordPointer(_ldsSpill, IAdd(Load(_uintType, _ldsSpillBase), index))
                : _module.AddInstruction(SpirvOp.AccessChain, _ldsElementPointer, _lds, index);
        }

        private uint LdsPointer(uint index, int dword) => LdsPointer(dword == 0 ? index : IAdd(index, UInt((uint)dword)));

        // The pool has exactly _ldsGuestDwords words. Inside a whole-operand range check
        // each component already fits. Keep wrapping for unchecked and workgroup accesses.
        private uint LdsOperandPointer(uint index, int dword) =>
            _pairedMeshLanes && _meshLocalDataSlot != 0
                ? MeshLocalDataPointer(dword == 0 ? index : IAdd(index, UInt((uint)dword)))
                : LdsPointer(index, dword);

        // A DS read of `dwords` consecutive words: 0 outside the guest allocation, as on the hardware (a negative address too).
        // A multi-dword access (B64/B96/B128, each address of a READ2_B64/WRITE2_B64) is checked as one operand: if any of its
        // dwords is outside, the read returns 0 in all of them and the write stores none. AMD's RDNA3 ISA (3.3.4.1) specifies
        // the whole-result zero for a partially out-of-range read; the GCN3 and RDNA2 texts do not cover the split case, and no
        // text covers the write, so that half is the simplest choice that never touches a word outside the allocation. A
        // naturally aligned operand (B64 at 8 bytes, B96/B128 at 16) cannot straddle an allocation that is a multiple of
        // 512 bytes: per-dword and whole-operand checks differ only for an under-aligned access. One compare per operand.
        private uint[] LoadLds(uint index, int dwords = 1) => LoadLdsWhen(index, dwords, LdsInRange(index, (uint)dwords));

        private uint[] LoadLdsWhen(uint index, int dwords, uint inRange)
        {
            uint[] Emit() => [.. Enumerable.Range(0, dwords).Select(dword => Load(_uintType, LdsOperandPointer(index, dword)))];
            return inRange == 0 ? Emit() : LdsValuesOrZero(inRange, Emit);
        }

        // The values `emit` produces where `condition` holds, 0 elsewhere. The access is inside the branch: a load followed by
        // a select would still read the wrapped word and race with a valid write to it from another wave.
        private uint[] LdsValuesOrZero(uint condition, Func<uint[]> emit)
        {
            var skippedBlock = _module.CurrentBlock;
            uint[] values = [];
            uint accessedBlock = 0;
            EmitConditional(condition, () =>
            {
                values = emit();
                accessedBlock = _module.CurrentBlock;
            });
            return [.. values.Select(value => _module.AddInstruction(SpirvOp.Phi, _uintType, UInt(0), skippedBlock, value, accessedBlock))];
        }

        // A DS write of consecutive words, dropped as a whole when any of them is outside the guest allocation (see LoadLds).
        private void StoreLds(uint index, params uint[] values)
        {
            var inRange = LdsInRange(index, (uint)values.Length);
            // A wrapped pointer (unknown allocation) is formed before the branch, as it always was; a bounded one only behind it.
            var pointers = inRange == 0 ? values.Select((_, dword) => LdsPointer(index, dword)).ToArray() : null;
            var active = Load(_boolType, _exec);
            if (inRange != 0) active = LogicalAnd(active, inRange);
            // Inactive lanes must not read and write back another lane's shared value.
            EmitConditional(active, () =>
            {
                for (var dword = 0; dword < values.Length; dword++)
                    Store(pointers?[dword] ?? LdsOperandPointer(index, dword), values[dword]);
            });
        }

        private void StoreLdsWords(uint index, uint[] values)
        {
            for (var dword = 0; dword < values.Length; dword++)
                Store(LdsPointer(index, dword), values[dword]);
        }

        private bool TryEmitDataShareAtomic(
            Gen5ShaderInstruction instruction,
            Gen5DataShareControl control,
            out string error)
        {
            error = string.Empty;
            if (instruction.Opcode == "DsMskorB32")
            {
                if (instruction.Sources.Count < 3)
                {
                    error = "missing LDS masked-OR source";
                    return false;
                }

                var index = LdsIndex(
                    GetRawSource(instruction, 0),
                    control.SingleOffsetBytes);
                EmitExecConditional(() =>
                {
                    var maskedPointer = LdsPointer(index);
                    var keep = _module.AddInstruction(SpirvOp.Not, _uintType, GetRawSource(instruction, 1));
                    var data = GetRawSource(instruction, 2);
                    uint Merge(uint observed) => BitwiseOr(BitwiseAnd(observed, keep), data);
                    if (_ldsPrivate)
                    {
                        Store(maskedPointer, Merge(Load(_uintType, maskedPointer)));
                        return;
                    }

                    // One compare-exchange loop per lane: lanes that mask the same word each keep their update.
                    EmitAtomicWordUpdate(maskedPointer, Merge, scope: 2);
                }, LdsInRange(index));
                return true;
            }

            if (instruction.Opcode is "DsMinF32" or "DsMaxF32")
            {
                if (instruction.Sources.Count < 2)
                {
                    error = $"missing LDS operands for {instruction.Opcode}";
                    return false;
                }

                var floatAddress = GetRawSource(instruction, 0);
                var index = LdsIndex(floatAddress, control.SingleOffsetBytes);
                EmitExecConditional(() =>
                    EmitDataShareFloatAtomic(
                        LdsPointer(index),
                        GetRawSource(instruction, 1),
                        instruction.Opcode == "DsMaxF32",
                        scope: 2,
                        semantics: 0x8 | LdsMemorySemantics,
                        privateMemory: _ldsPrivate), LdsInRange(index));
                return true;
            }

            var atomicOp = instruction.Opcode switch
            {
                "DsAddU32" or "DsAddRtnU32" => SpirvOp.AtomicIAdd,
                "DsSubU32" or "DsSubRtnU32" => SpirvOp.AtomicISub,
                "DsIncU32" or "DsIncRtnU32" => SpirvOp.AtomicIIncrement,
                "DsDecU32" or "DsDecRtnU32" => SpirvOp.AtomicIDecrement,
                "DsMinI32" or "DsMinRtnI32" => SpirvOp.AtomicSMin,
                "DsMaxI32" or "DsMaxRtnI32" => SpirvOp.AtomicSMax,
                "DsMinU32" or "DsMinRtnU32" => SpirvOp.AtomicUMin,
                "DsMaxU32" or "DsMaxRtnU32" => SpirvOp.AtomicUMax,
                "DsAndB32" or "DsAndRtnB32" => SpirvOp.AtomicAnd,
                "DsOrB32" or "DsOrRtnB32" => SpirvOp.AtomicOr,
                "DsXorB32" or "DsXorRtnB32" => SpirvOp.AtomicXor,
                "DsWrxchgRtnB32" => SpirvOp.AtomicExchange,
                "DsCmpstB32" or "DsCmpstRtnB32" => SpirvOp.AtomicCompareExchange,
                _ => SpirvOp.Nop,
            };
            if (atomicOp == SpirvOp.Nop)
            {
                error = $"unsupported LDS opcode {instruction.Opcode}";
                return false;
            }

            var address = GetRawSource(instruction, 0);
            var atomicIndex = LdsIndex(address, control.SingleOffsetBytes);
            var inRange = LdsInRange(atomicIndex);
            uint Atomic() => EmitLdsAtomic(
                atomicOp,
                LdsPointer(atomicIndex),
                // DS_CMPST sources: DATA0 is the comparator, DATA1 the new value.
                value: () => GetRawSource(instruction, atomicOp == SpirvOp.AtomicCompareExchange ? 2 : 1),
                comparator: () => GetRawSource(instruction, 1));
            if (instruction.Destinations.Count == 0)
            {
                EmitExecConditional(() => Atomic(), inRange);
            }
            else if (inRange == 0)
            {
                EmitExecConditional(() => StoreV(instruction.Destinations[0].Value, Atomic()));
            }
            else
            {
                // An out-of-range atomic changes nothing and returns 0, as an out-of-range read does.
                StoreV(instruction.Destinations[0].Value, LdsValuesOrZero(ExecCondition(inRange), () => [Atomic()])[0]);
            }

            return true;
        }

        // ds_min_f32 and ds_max_f32 have one data register, as LLVM's ds_min_f32 (atomic fmin)
        // has: the stored value becomes the smaller or the larger of itself and DATA0. The DATA1
        // field is 0 in compiled code, so reading it compares against whatever v0 holds.
        private uint DataShareFloatReplaces(uint observed, uint data, bool maxValue) =>
            _module.AddInstruction(
                maxValue ? SpirvOp.FOrdGreaterThan : SpirvOp.FOrdLessThan,
                _boolType,
                Bitcast(_floatType, data),
                Bitcast(_floatType, observed));

        private void EmitDataShareFloatAtomic(
            uint pointer,
            uint data,
            bool maxValue,
            uint scope,
            uint semantics,
            bool privateMemory)
        {
            // Atomics are invalid on a Private LDS array (see EmitLdsAtomic); the GDS is shared in every stage.
            if (privateMemory)
            {
                var current = Load(_uintType, pointer);
                Store(
                    pointer,
                    _module.AddInstruction(
                        SpirvOp.Select,
                        _uintType,
                        DataShareFloatReplaces(current, data, maxValue),
                        data,
                        current));
                return;
            }

            var preheader = _module.AllocateId();
            var header = _module.AllocateId();
            var continueLabel = _module.AllocateId();
            var mergeLabel = _module.AllocateId();
            var exchanged = _module.AllocateId();

            _module.AddStatement(SpirvOp.Branch, preheader);
            _module.AddLabel(preheader);
            var initial = _module.AddInstruction(
                SpirvOp.AtomicLoad,
                _uintType,
                pointer,
                UInt(scope),
                UInt((semantics & ~0xCu) | 0x2u));
            _module.AddStatement(SpirvOp.Branch, header);

            _module.AddLabel(header);
            var observed = _module.AddInstruction(
                SpirvOp.Phi,
                _uintType,
                initial,
                preheader,
                exchanged,
                continueLabel);
            var replace = DataShareFloatReplaces(observed, data, maxValue);
            var next = _module.AddInstruction(SpirvOp.Select, _uintType, replace, data, observed);

            _module.AddStatement(
                SpirvOp.AtomicCompareExchange,
                _uintType,
                exchanged,
                pointer,
                UInt(scope),
                UInt(semantics),
                UInt((semantics & ~0x8u) | 0x2u),
                next,
                observed);
            var success = _module.AddInstruction(SpirvOp.IEqual, _boolType, exchanged, observed);
            _module.AddStatement(SpirvOp.LoopMerge, mergeLabel, continueLabel, 0);
            _module.AddStatement(SpirvOp.BranchConditional, success, mergeLabel, continueLabel);
            _module.AddLabel(continueLabel);
            _module.AddStatement(SpirvOp.Branch, header);
            _module.AddLabel(mergeLabel);
        }

        private uint EmitBufferFloatAtomic(
            uint pointer,
            uint value,
            bool maxValue,
            uint scope,
            uint semantics)
        {
            var preheader = _module.AllocateId();
            var header = _module.AllocateId();
            var continueLabel = _module.AllocateId();
            var mergeLabel = _module.AllocateId();
            var exchanged = _module.AllocateId();

            _module.AddStatement(SpirvOp.Branch, preheader);
            _module.AddLabel(preheader);
            var initial = _module.AddInstruction(
                SpirvOp.AtomicLoad,
                _uintType,
                pointer,
                UInt(scope),
                UInt((semantics & ~0xCu) | 0x2u));
            _module.AddStatement(SpirvOp.Branch, header);

            _module.AddLabel(header);
            var observed = _module.AddInstruction(
                SpirvOp.Phi,
                _uintType,
                initial,
                preheader,
                exchanged,
                continueLabel);
            var observedFloat = Bitcast(_floatType, observed);
            var valueFloat = Bitcast(_floatType, value);
            var replace = _module.AddInstruction(
                maxValue ? SpirvOp.FOrdGreaterThan : SpirvOp.FOrdLessThan,
                _boolType,
                valueFloat,
                observedFloat);
            var next = _module.AddInstruction(SpirvOp.Select, _uintType, replace, value, observed);

            _module.AddStatement(
                SpirvOp.AtomicCompareExchange,
                _uintType,
                exchanged,
                pointer,
                UInt(scope),
                UInt(semantics),
                UInt((semantics & ~0x8u) | 0x2u),
                next,
                observed);
            var success = _module.AddInstruction(SpirvOp.IEqual, _boolType, exchanged, observed);
            _module.AddStatement(SpirvOp.LoopMerge, mergeLabel, continueLabel, 0);
            _module.AddStatement(SpirvOp.BranchConditional, success, mergeLabel, continueLabel);
            _module.AddLabel(continueLabel);
            _module.AddStatement(SpirvOp.Branch, header);
            _module.AddLabel(mergeLabel);
            return observed;
        }

        // A buffer atomic outside its range is dropped; with glc its data registers read zero, as an
        // out-of-range load does, instead of keeping the operand.
        private void EmitBufferAtomicInRange(uint inRange, bool glc, uint dataRegister, uint dataDwords, Action atomic)
        {
            if (!glc)
            {
                EmitConditional(inRange, atomic);
                return;
            }

            EmitConditional(inRange, atomic, () =>
            {
                for (uint index = 0; index < dataDwords; index++)
                {
                    StoreV(dataRegister + index, UInt(0));
                }
            });
        }

        // An X2 buffer atomic (SWAP, AND, OR) as one 64-bit atomic on the pair in the data registers, low dword first; with
        // glc the registers take the pair from before it.
        private void EmitQwordAtomic(SpirvOp op, uint pointer, Gen5BufferMemoryControl control)
        {
            _module.AddCapability(SpirvCapability.Int64Atomics);
            var original = EmitAtomic(
                op,
                _ulongType,
                pointer,
                scope: 1,
                semantics: 0x48,
                value: () => Pair64(LoadV(control.VectorData), LoadV(control.VectorData + 1)),
                comparator: () => ULong(0));
            if (control.Glc)
            {
                StoreV(control.VectorData, Narrow(original));
                StoreV(control.VectorData + 1, Narrow(ShiftRightLogical64(original, ULong(32))));
            }
        }

        // The X2 atomics whose 64-bit result is not two independent dword results: a carry or a comparison crosses the
        // halves, so they need one 64-bit atomic.
        private static bool TryGetQwordOnlyAtomicOp(string name, out SpirvOp op)
        {
            op = name switch
            {
                "AddX2" => SpirvOp.AtomicIAdd,
                "SubX2" => SpirvOp.AtomicISub,
                "SminX2" => SpirvOp.AtomicSMin,
                "UminX2" => SpirvOp.AtomicUMin,
                "SmaxX2" => SpirvOp.AtomicSMax,
                "UmaxX2" => SpirvOp.AtomicUMax,
                _ => default,
            };
            return op != default;
        }

        // Maps the AMD atomic-op name suffix shared by buffer/image atomics to a SPIR-V opcode.
        // Inc/Dec approximate the AMD wrap-clamp semantics (MEM = tmp >= DATA ? 0 : tmp + 1),
        // which is exact for the common 0xFFFFFFFF clamp operand.
        private static bool TryGetAtomicOp(string name, out SpirvOp op)
        {
            op = name switch
            {
                "Swap" => SpirvOp.AtomicExchange,
                "Cmpswap" => SpirvOp.AtomicCompareExchange,
                "Add" => SpirvOp.AtomicIAdd,
                "Sub" => SpirvOp.AtomicISub,
                "Smin" => SpirvOp.AtomicSMin,
                "Umin" => SpirvOp.AtomicUMin,
                "Smax" => SpirvOp.AtomicSMax,
                "Umax" or "UMax" => SpirvOp.AtomicUMax,
                "And" => SpirvOp.AtomicAnd,
                "Or" => SpirvOp.AtomicOr,
                "Xor" => SpirvOp.AtomicXor,
                "Inc" => SpirvOp.AtomicIIncrement,
                "Dec" => SpirvOp.AtomicIDecrement,
                _ => SpirvOp.Nop,
            };
            return op != SpirvOp.Nop;
        }

        private uint EmitAtomic(
            SpirvOp op,
            uint type,
            uint pointer,
            uint scope,
            uint semantics,
            Func<uint> value,
            Func<uint> comparator)
        {
            if (op is SpirvOp.AtomicIIncrement or SpirvOp.AtomicIDecrement)
            {
                return _module.AddInstruction(
                    op,
                    type,
                    pointer,
                    UInt(scope),
                    UInt(semantics));
            }

            if (op == SpirvOp.AtomicCompareExchange)
            {
                // The unequal semantics must not contain Release; downgrade it to Acquire.
                return _module.AddInstruction(
                    op,
                    type,
                    pointer,
                    UInt(scope),
                    UInt(semantics),
                    UInt((semantics & ~0x8u) | 0x2u),
                    value(),
                    comparator());
            }

            return _module.AddInstruction(
                op,
                type,
                pointer,
                UInt(scope),
                UInt(semantics),
                value());
        }

        // IMAGE_ATOMIC_* on two data dwords (compare-swap: four) is an atomic on a 64-bit texel: the data registers
        // hold the low and the high dword, the value that comes back with glc likewise.
        private bool TryEmitWideImageAtomic(
            Gen5ShaderInstruction instruction,
            Gen5ImageControl image,
            SpirvImageResource resource,
            out string error)
        {
            error = string.Empty;
            if (!_request.SupportsImageInt64Atomics)
            {
                error = "64-bit image atomics need the device feature shaderImageInt64Atomics";
                return false;
            }

            if (!TryGetAtomicOp(instruction.Opcode["ImageAtomic".Length..], out var atomicOp))
            {
                error = $"unsupported storage image opcode {instruction.Opcode}";
                return false;
            }

            var coordinates = BuildIntegerCoordinates(image, 0, ImageCoordinateComponentCount(resource));
            EmitExecConditional(() =>
            {
                var pointer = _module.AddInstruction(
                    SpirvOp.ImageTexelPointer,
                    _module.TypePointer(SpirvStorageClass.Image, _ulongType),
                    resource.Variable,
                    coordinates,
                    UInt(0));
                uint LoadWide(uint register) => BitwiseOr64(
                    Widen(LoadV(register)),
                    ShiftLeftLogical64(Widen(LoadV(register + 1)), ULong(32)));
                var original = EmitAtomic(
                    atomicOp,
                    _ulongType,
                    pointer,
                    scope: 1,
                    semantics: 0x808,
                    value: () => LoadWide(image.VectorData),
                    comparator: () => LoadWide(image.VectorData + 2));
                if (image.Glc)
                {
                    StoreV(image.VectorData, Narrow(original));
                    StoreV(image.VectorData + 1, Narrow(ShiftRightLogical64(original, ULong(32))));
                }
            });

            return true;
        }

        // A store to a 32_32 UINT texel bound through an R64 view: the enabled data dwords are its low and high halves,
        // and a half without one is written as zero.
        private void EmitWideImageStore(Gen5ImageControl image, SpirvImageResource resource, uint imageObject, uint coordinates)
        {
            var halves = new uint[2];
            var next = 0u;
            for (var component = 0; component < halves.Length; component++)
            {
                halves[component] = (image.Dmask & (1u << component)) != 0
                    ? LoadV(image.VectorData + next++)
                    : UInt(0);
            }

            var value = BitwiseOr64(Widen(halves[0]), ShiftLeftLogical64(Widen(halves[1]), ULong(32)));
            var zero = ULong(0);
            var texel = _module.AddInstruction(SpirvOp.CompositeConstruct, resource.VectorType, value, zero, zero, zero);
            EmitExecConditional(() => _module.AddStatement(SpirvOp.ImageWrite, imageObject, coordinates, texel));
        }

        // The LDS of a vertex or pixel stage is a per-invocation Private array (see DeclareLds). SPIR-V atomics are invalid on
        // Private memory and the driver's pipeline compiler can crash on them. Nothing else can reach that array, so there the
        // operation is a plain read-modify-write that returns the original value. Compute and mesh lanes share theirs.
        private uint EmitLdsAtomic(
            SpirvOp op,
            uint pointer,
            Func<uint> value,
            Func<uint> comparator)
        {
            if (!_ldsPrivate)
            {
                return EmitAtomic(op, _uintType, pointer, scope: 2, semantics: 0x8 | LdsMemorySemantics, value, comparator);
            }

            var original = Load(_uintType, pointer);
            uint Choose(SpirvOp comparison, uint operand) =>
                _module.AddInstruction(
                    SpirvOp.Select,
                    _uintType,
                    _module.AddInstruction(comparison, _boolType, original, operand),
                    original,
                    operand);

            uint updated;
            switch (op)
            {
                case SpirvOp.AtomicIIncrement:
                    updated = IAdd(original, UInt(1));
                    break;
                case SpirvOp.AtomicIDecrement:
                    updated = ISubU(original, UInt(1));
                    break;
                case SpirvOp.AtomicCompareExchange:
                {
                    var matches = _module.AddInstruction(SpirvOp.IEqual, _boolType, original, comparator());
                    updated = _module.AddInstruction(SpirvOp.Select, _uintType, matches, value(), original);
                    break;
                }
                default:
                {
                    var operand = value();
                    updated = op switch
                    {
                        SpirvOp.AtomicIAdd => IAdd(original, operand),
                        SpirvOp.AtomicISub => ISubU(original, operand),
                        SpirvOp.AtomicAnd => BitwiseAnd(original, operand),
                        SpirvOp.AtomicOr => BitwiseOr(original, operand),
                        SpirvOp.AtomicXor => BitwiseXor(original, operand),
                        SpirvOp.AtomicExchange => operand,
                        SpirvOp.AtomicSMin => Choose(SpirvOp.SLessThan, operand),
                        SpirvOp.AtomicUMin => Choose(SpirvOp.ULessThan, operand),
                        SpirvOp.AtomicSMax => Choose(SpirvOp.SGreaterThan, operand),
                        SpirvOp.AtomicUMax => Choose(SpirvOp.UGreaterThan, operand),
                        _ => throw new InvalidOperationException($"unsupported LDS atomic {op}"),
                    };
                    break;
                }
            }

            Store(pointer, updated);
            return original;
        }

        // V_INTERP_P2_F16 writes one half of its destination (OPSEL[3]) and keeps the other. Every
        // interpolation path below produces an f32 in the destination; narrow it afterwards.
        private bool TryEmitInterpolation(
            Gen5ShaderInstruction instruction,
            Gen5InterpolationControl interpolation,
            out string error)
        {
            if (instruction.Opcode != "VInterpP2F16" || !TryGetVectorDestination(instruction, out var halfDestination))
            {
                return TryEmitInterpolationCore(instruction, interpolation, out error);
            }

            var original = LoadV(halfDestination);
            if (!TryEmitInterpolationCore(instruction, interpolation, out error))
            {
                return false;
            }

            var half = BitwiseAnd(EmitFloatToHalf(LoadV(halfDestination)), UInt(0xFFFF));
            StoreV(halfDestination, interpolation.HighDestination
                ? BitwiseOr(BitwiseAnd(original, UInt(0xFFFF)), ShiftLeftLogical(half, UInt(16)))
                : BitwiseOr(BitwiseAnd(original, UInt(0xFFFF_0000)), half));
            return true;
        }

        private bool TryEmitInterpolationCore(
            Gen5ShaderInstruction instruction,
            Gen5InterpolationControl interpolation,
            out string error)
        {
            error = string.Empty;
            if (_stage != Gen5SpirvStage.Pixel ||
                !_pixelInputs.TryGetValue(interpolation.Attribute, out var input) ||
                !TryGetVectorDestination(instruction, out var destination))
            {
                error = "invalid interpolated attribute";
                return false;
            }

            if (_perVertexAttributes.Contains(interpolation.Attribute) ||
                _perVertexFlatAttributes.Contains(interpolation.Attribute) || IsHalfInterpolation(instruction.Opcode))
            {
                return TryEmitPerVertexSourcedInterpolation(instruction, interpolation, input, destination, out error);
            }

            if (IsPackedPixelAttribute(interpolation.Attribute))
            {
                // Only a flat slot reads a packed location without per-vertex inputs (DeclareInterpolationParameters):
                // its uvec4 input holds the provoking vertex's dwords, P0. A flat slot's vertex deltas are zero, as in
                // TryEmitPerVertexSourcedInterpolation: P10 and P20 read zero, P1 gives P0 and P2 keeps the value it adds to.
                uint ProvokingDword() => _module.AddInstruction(SpirvOp.CompositeExtract, _uintType,
                    Load(_uvec4Type, input), interpolation.Channel);
                switch (instruction.Opcode)
                {
                    case "VInterpMovF32":
                        var selector = instruction.Words[0] & 0xFFu;
                        if (selector >= 3)
                        {
                            error = "reserved interpolation parameter selector";
                            return false;
                        }

                        StoreV(destination, selector == 2 ? ProvokingDword() : UInt(0));
                        return true;
                    case "VInterpP1F32":
                        StoreV(destination, ProvokingDword());
                        return true;
                    case "VInterpP2F32":
                        return true;
                    default:
                        error = $"unsupported interpolation opcode {instruction.Opcode}";
                        return false;
                }
            }

            var vector = Load(_vec4Type, input);
            var component = _module.AddInstruction(
                SpirvOp.CompositeExtract,
                _floatType,
                vector,
                interpolation.Channel);
            StoreV(destination, Bitcast(_uintType, component));
            return true;
        }

        private bool TryEmitScalarMemory(
            Gen5ShaderInstruction instruction,
            Gen5ScalarMemoryControl control,
            out string error)
        {
            error = string.Empty;
            {
                return TryEmitLayoutScalarMemory(instruction, control, out error);
            }
        }

        private bool TryEmitGlobalMemory(
            Gen5ShaderInstruction instruction,
            Gen5GlobalMemoryControl control,
            out string error)
        {
            error = string.Empty;
            {
                return TryEmitLayoutGlobalMemory(instruction, control, out error);
            }
        }

        private bool TryEmitBufferMemory(
            Gen5ShaderInstruction instruction,
            Gen5BufferMemoryControl control,
            out string error)
        {
            error = string.Empty;
            if (instruction.Opcode is "BufferWbinvl1" or "BufferWbinvl1Vol" or "BufferGl0Inv" or "BufferGl1Inv")
            {
                // The host storage path is already coherent; the guest instruction
                // invalidates a cache level and does not access the buffer itself.
                return true;
            }

            if (control.Typed && instruction.Opcode.Contains("D16", StringComparison.Ordinal))
            {
                error = $"unsupported buffer opcode {instruction.Opcode}";
                return false;
            }

            if (_stage == Gen5SpirvStage.Vertex &&
                _vertexInputsByPc.TryGetValue(instruction.Pc, out var vertexInput))
            {
                return TryEmitVertexInputFetch(control, vertexInput, out error);
            }

            if (_request.Memory.Find(instruction.Pc) is { DeviceDescriptor: true })
            {
                return TryEmitDeviceDescriptorBufferMemory(instruction, control, out error);
            }

            if (_request.Memory.TryGetIndex(instruction.Pc, 0, out var accessMemoryIndex))
            {
                var accessMemory = _request.Memory[accessMemoryIndex];
                if (accessMemory.PlanningOnly)
                {
                    // The access belongs to the linearized tail of a fused
                    // shader.  Its descriptor is supplied by the continuation
                    // object and is intentionally absent from this plan; keep
                    // the dead linear instruction side-effect free.
                    return true;
                }

                var strategy = accessMemory.BufferDescriptor?.ChooseStrategy(
                        control.Typed,
                        accessMemory.Formatted,
                        accessMemory.Access == MemoryAccess.Atomic)
                    ?? BufferLoweringStrategy.NativeBinding;
                if (strategy == BufferLoweringStrategy.PhysicalStorageBuffer)
                {
                    return TryEmitPhysicalStorageBufferMemory(instruction, control, out error);
                }

                if (strategy == BufferLoweringStrategy.BoundedCandidateTable)
                {
                    return TryEmitBoundedCandidateTableMemory(instruction, control, accessMemoryIndex, out error);
                }
            }

            if (!TryResolveLayoutBuffer(instruction.Pc, out var bindingIndex, out _))
            {
                error = "missing buffer-memory binding";
                return false;
            }

            return EmitResolvedBufferMemory(instruction, control, bindingIndex, out error);
        }

        // One buffer operation against a resolved candidate binding: the dense binding path
        // and every arm of a bounded candidate table share it, so the operation itself
        // stays independent of how its descriptor was selected.
        private bool EmitResolvedBufferMemory(
            Gen5ShaderInstruction instruction,
            Gen5BufferMemoryControl control,
            int bindingIndex,
            out string error)
        {
            error = string.Empty;
            var info = _request.Resources.Info;
            if (bindingIndex < 0 || bindingIndex >= info.Buffers.Count)
            {
                error = $"buffer binding {bindingIndex} is out of range";
                return false;
            }

            var specialized = info.Buffers[bindingIndex];
            var descriptorFormat = specialized.DescriptorFormat;
            var descriptorSwizzle = specialized.DescriptorSwizzle;
            var runtimeFormat = specialized.FormatSlot >= 0 && descriptorFormat == DescriptorConstants.InvalidFormat;
            var descriptorWord3 = runtimeFormat && (IsFormatBufferLoad(instruction.Opcode) || instruction.Opcode.Contains("StoreFormat", StringComparison.Ordinal))
                ? LoadShaderDataDwordAtEntry(_request.Bindings.BufferFormatsDword + (uint)specialized.FormatSlot)
                : UInt((specialized.DescriptorFormat << 12) | (specialized.DescriptorSwizzle & 0xFFF));

            var scalarOffset = instruction.Sources.Count > 2
                ? GetRawSource(instruction, 2)
                : UInt(0);
            var vectorIndex = control.IndexEnabled
                ? LoadV(control.VectorAddress)
                : UInt(0);
            var vectorOffset = control.OffsetEnabled
                ? LoadV(control.VectorAddress + (control.IndexEnabled ? 1u : 0u))
                : UInt(0);
            var byteAddress = IAdd(
                UInt(unchecked((uint)control.OffsetBytes)),
                scalarOffset);
            byteAddress = IAdd(byteAddress, vectorOffset);
            if (control.IndexEnabled)
            {
                byteAddress = IAdd(byteAddress, _module.AddInstruction(SpirvOp.IMul, _uintType, vectorIndex, RuntimeBufferStride(bindingIndex)));
            }

            byteAddress = ApplyGuestBufferByteBias(bindingIndex, byteAddress);
            var dwordAddress = ShiftRightLogical(byteAddress, UInt(2));

            if (instruction.Opcode.StartsWith("BufferAtomic", StringComparison.Ordinal) &&
                TryGetQwordOnlyAtomicOp(instruction.Opcode["BufferAtomic".Length..], out var qwordOp))
            {
                if (!_usesBufferQwordAtomics)
                {
                    error = $"{instruction.Opcode} needs the device feature shaderBufferInt64Atomics";
                    return false;
                }

                EmitExecConditional(() =>
                {
                    var inRange = LogicalAnd(
                        IsBufferWordInRange(bindingIndex, dwordAddress),
                        IsBufferWordInRange(bindingIndex, IAdd(dwordAddress, UInt(1))));
                    EmitBufferAtomicInRange(inRange, control.Glc, control.VectorData, 2, () =>
                    {
                        // The atomic addresses the naturally aligned qword that holds the pair.
                        var pointer = _request.Bindings.UsesTableBlock
                            ? _module.AddInstruction(
                                SpirvOp.ConvertUToPtr,
                                _module.TypePointer(SpirvStorageClass.PhysicalStorageBuffer, _ulongType),
                                And64(TableBufferByteAddress(bindingIndex, dwordAddress), ULong(~7ul)))
                            : _module.AddInstruction(
                                SpirvOp.AccessChain,
                                _storageUlongPointer,
                                _globalBufferQwords,
                                UInt((uint)bindingIndex),
                                UInt(0),
                                ShiftRightLogical(dwordAddress, UInt(1)));
                        EmitQwordAtomic(qwordOp, pointer, control);
                    });
                });
                return true;
            }

            if (instruction.Opcode is "BufferAtomicSwapX2" or "BufferAtomicAndX2" or "BufferAtomicOrX2" or "BufferAtomicXorX2")
            {
                var atomicOp = instruction.Opcode switch
                {
                    "BufferAtomicSwapX2" => SpirvOp.AtomicExchange,
                    "BufferAtomicAndX2" => SpirvOp.AtomicAnd,
                    "BufferAtomicXorX2" => SpirvOp.AtomicXor,
                    _ => SpirvOp.AtomicOr,
                };
                EmitExecConditional(() =>
                {
                    var firstInRange = IsBufferWordInRange(bindingIndex, dwordAddress);
                    var secondAddress = IAdd(dwordAddress, UInt(1));
                    var secondInRange = IsBufferWordInRange(bindingIndex, secondAddress);
                    EmitBufferAtomicInRange(LogicalAnd(firstInRange, secondInRange), control.Glc, control.VectorData, 2, () =>
                    {
                        void EmitDwordAtomics()
                        {
                            var first = EmitAtomic(
                                atomicOp,
                                _uintType,
                                BufferWordPointer(bindingIndex, dwordAddress),
                                scope: 1,
                                semantics: 0x48,
                                value: () => LoadV(control.VectorData),
                                comparator: () => UInt(0));
                            var second = EmitAtomic(
                                atomicOp,
                                _uintType,
                                BufferWordPointer(bindingIndex, secondAddress),
                                scope: 1,
                                semantics: 0x48,
                                value: () => LoadV(control.VectorData + 1),
                                comparator: () => UInt(0));
                            if (control.Glc)
                            {
                                StoreV(control.VectorData, first);
                                StoreV(control.VectorData + 1, second);
                            }
                        }

                        if (!_usesBufferQwordAtomics)
                        {
                            EmitDwordAtomics();
                            return;
                        }

                        // An 8-byte aligned pair is one 64-bit word; any other address names none, so it stays two dword atomics.
                        if (_request.Bindings.UsesTableBlock)
                        {
                            // A table-block buffer is addressed through its device address, so the pair is aligned when that is.
                            var address = TableBufferByteAddress(bindingIndex, dwordAddress);
                            EmitConditional(
                                LogicalAnd(
                                    _module.AddInstruction(SpirvOp.IEqual, _boolType, BitwiseAnd(byteAddress, UInt(3)), UInt(0)),
                                    _module.AddInstruction(SpirvOp.IEqual, _boolType, And64(address, ULong(7)), ULong(0))),
                                () => EmitQwordAtomic(
                                    atomicOp,
                                    _module.AddInstruction(
                                        SpirvOp.ConvertUToPtr,
                                        _module.TypePointer(SpirvStorageClass.PhysicalStorageBuffer, _ulongType),
                                        address),
                                    control),
                                EmitDwordAtomics);
                            return;
                        }

                        EmitConditional(
                            _module.AddInstruction(SpirvOp.IEqual, _boolType, BitwiseAnd(byteAddress, UInt(7)), UInt(0)),
                            () => EmitQwordAtomic(
                                atomicOp,
                                _module.AddInstruction(
                                    SpirvOp.AccessChain,
                                    _storageUlongPointer,
                                    _globalBufferQwords,
                                    UInt((uint)bindingIndex),
                                    UInt(0),
                                    ShiftRightLogical(dwordAddress, UInt(1))),
                                control),
                            EmitDwordAtomics);
                    });
                });
                return true;
            }

            if (instruction.Opcode.StartsWith("BufferAtomic", StringComparison.Ordinal))
            {
                var atomicSuffix = instruction.Opcode["BufferAtomic".Length..];

                if (atomicSuffix is "Fmin" or "Fmax")
                {
                    EmitExecConditional(() =>
                    {
                        var inRange = IsBufferWordInRange(bindingIndex, dwordAddress);
                        EmitBufferAtomicInRange(inRange, control.Glc, control.VectorData, 1, () =>
                        {
                            var original = EmitBufferFloatAtomic(
                                BufferWordPointer(bindingIndex, dwordAddress),
                                LoadV(control.VectorData),
                                maxValue: atomicSuffix == "Fmax",
                                scope: 1,
                                semantics: 0x48);
                            if (control.Glc)
                            {
                                StoreV(control.VectorData, original);
                            }
                        });
                    });

                    return true;
                }

                if (!TryGetAtomicOp(atomicSuffix, out var atomicOp))
                {
                    error = $"unsupported buffer opcode {instruction.Opcode}";
                    return false;
                }

                EmitExecConditional(() =>
                {
                    var inRange = IsBufferWordInRange(bindingIndex, dwordAddress);
                    EmitBufferAtomicInRange(inRange, control.Glc, control.VectorData, 1, () =>
                    {
                        var original = EmitAtomic(
                            atomicOp,
                            _uintType,
                            BufferWordPointer(bindingIndex, dwordAddress),
                            scope: 1,
                            semantics: 0x48,
                            value: () => LoadV(control.VectorData),
                            comparator: () => LoadV(control.VectorData + 1));
                        if (control.Glc)
                        {
                            StoreV(control.VectorData, original);
                        }
                    });
                });

                return true;
            }

            if (FormatD16Components(instruction.Opcode) is var storedHalves and not 0 &&
                instruction.Opcode.StartsWith("BufferStoreFormat", StringComparison.Ordinal))
            {
                if (runtimeFormat)
                {
                    EmitExecConditional(() => EmitRuntimeBoundFormatStore(bindingIndex, byteAddress, descriptorWord3,
                        control, storedHalves, IsFormatD16High(instruction.Opcode)));
                    return true;
                }
                if (descriptorFormat == 0)
                {
                    return true;
                }

                if (!Gfx10UnifiedFormat.TryDecodeBuffer(descriptorFormat, out _, out var storedNumberFormat))
                {
                    error = $"unsupported buffer store format {descriptorFormat}";
                    return false;
                }

                EmitExecConditional(() => TryEmitBufferFormatStore(bindingIndex, byteAddress, control, descriptorWord3, descriptorFormat,
                    storedHalves, component => LoadBufferD16Component(control.VectorData,
                        component + (IsFormatD16High(instruction.Opcode) ? 1u : 0u), storedNumberFormat)));
                return true;
            }

            if (instruction.Opcode is "BufferStoreFormatX" or "BufferStoreFormatXy" or
                "BufferStoreFormatXyz" or "BufferStoreFormatXyzw")
            {
                if (runtimeFormat)
                {
                    EmitExecConditional(() => EmitRuntimeBoundFormatStore(bindingIndex, byteAddress, descriptorWord3, control));
                    return true;
                }
                if (descriptorFormat == 0)
                {
                    return true;
                }

                if (!Gfx10UnifiedFormat.TryDecodeBuffer(descriptorFormat, out _, out _))
                {
                    error = $"unsupported buffer store format {descriptorFormat}";
                    return false;
                }

                EmitExecConditional(() => TryEmitBufferFormatStore(
                    bindingIndex, byteAddress, control, descriptorWord3, descriptorFormat));
                return true;
            }

            if (instruction.Opcode.StartsWith("BufferStoreDword", StringComparison.Ordinal) ||
                instruction.Opcode.StartsWith("BufferStoreFormat", StringComparison.Ordinal) ||
                instruction.Opcode.StartsWith("TBufferStoreFormat", StringComparison.Ordinal) ||
                instruction.Opcode.StartsWith("BufferStoreByte", StringComparison.Ordinal) ||
                instruction.Opcode.StartsWith("BufferStoreShort", StringComparison.Ordinal))
            {
                EmitExecConditional(() =>
                {
                    if (control.Typed && TryEmitBufferFormatStore(bindingIndex, byteAddress, control, descriptorWord3, control.TypedFormat))
                    {
                        return;
                    }

                    if (TryGetSubdwordStoreInfo(
                            instruction.Opcode,
                            out var byteCount,
                            out var sourceShift))
                    {
                        StoreBufferBytes(
                            bindingIndex,
                            byteAddress,
                            LoadV(control.VectorData),
                            byteCount,
                            sourceShift);
                        return;
                    }

                    if (instruction.Opcode == "BufferStoreDwordx2" && control.Glc && (_globalBufferPairs != 0 || UsesTablePairs))
                    {
                        StoreBufferPair(bindingIndex, dwordAddress, LoadV(control.VectorData), LoadV(control.VectorData + 1));
                        return;
                    }

                    // BUFFER_STORE/LOAD_DWORD(x2/x3/x4) are dword-aligned by the GCN ISA, same as the GLOBAL case above — no per-byte reassembly needed.
                    for (uint index = 0; index < control.DwordCount; index++)
                    {
                        var indexedDwordAddress = index == 0
                            ? dwordAddress
                            : IAdd(dwordAddress, UInt(index));
                        StoreBufferWord(
                            bindingIndex,
                            indexedDwordAddress,
                            LoadV(control.VectorData + index));
                    }
                });

                return true;
            }

            if (TryGetSubdwordLoadInfo(
                    instruction.Opcode,
                    out var loadByteCount,
                    out var signExtend,
                    out var d16,
                    out var d16High))
            {
                StoreV(
                    control.VectorData,
                    LoadSubdwordBufferValue(
                        bindingIndex,
                        byteAddress,
                        LoadV(control.VectorData),
                        loadByteCount,
                        signExtend,
                        d16,
                        d16High));
                return true;
            }

            if (!instruction.Opcode.StartsWith("BufferLoad", StringComparison.Ordinal) &&
                !instruction.Opcode.StartsWith("TBufferLoad", StringComparison.Ordinal))
            {
                error = $"unsupported buffer opcode {instruction.Opcode}";
                return false;
            }

            if (FormatD16Components(instruction.Opcode) is var loadedHalves and not 0 && !control.Typed)
            {
                var (_, loadedNumberFormat) = DecodeGfx10BufferFormat(
                    BitwiseAnd(ShiftRightLogical(descriptorWord3, UInt(12)), UInt(0x7F)));
                StoreBufferD16Components(control.VectorData,
                    BufferFormatLoadValues(bindingIndex, byteAddress, descriptorWord3, loadedHalves), loadedNumberFormat,
                    IsFormatD16High(instruction.Opcode));
                return true;
            }

            // A typed load converts with the instruction format, a formatted untyped load
            // with the descriptor format and swizzle; raw dword loads take the path below.
            if (IsFormatBufferLoad(instruction.Opcode))
            {
                if (!control.Typed)
                {
                    if (_stage == Gen5SpirvStage.Mesh && TryEmitSpecializedMeshBufferLoad(bindingIndex,
                        byteAddress, descriptorFormat, descriptorSwizzle, control.VectorData, control.DwordCount))
                        return true;
                    EmitBufferFormatLoad(
                        bindingIndex,
                        byteAddress,
                        descriptorWord3,
                        control.VectorData,
                        control.DwordCount);
                    return true;
                }

                if (TryEmitTypedBufferFormatLoad(bindingIndex, byteAddress, control, descriptorWord3))
                {
                    return true;
                }
            }

            if (instruction.Opcode == "BufferLoadDwordx2" && control.Glc && (_globalBufferPairs != 0 || UsesTablePairs))
            {
                LoadBufferPair(bindingIndex, dwordAddress, control.VectorData);
                return true;
            }

            for (uint index = 0; index < control.DwordCount; index++)
            {
                var indexedDwordAddress = index == 0
                    ? dwordAddress
                    : IAdd(dwordAddress, UInt(index));
                StoreV(
                    control.VectorData + index,
                    LoadBufferWord(bindingIndex, indexedDwordAddress, control.Glc));
            }

            return true;
        }

        // BufferLoweringStrategy.BoundedCandidateTable: a runtime V# whose descriptors cannot
        // be reconstructed from its raw words. The runtime V# sits in the scalar resource
        // registers; its base-address dword is the probe key into the flattened candidate
        // mapping, and each arm binds a native candidate and runs the ordinary buffer op.
        private bool TryEmitBoundedCandidateTableMemory(
            Gen5ShaderInstruction instruction,
            Gen5BufferMemoryControl control,
            int memoryIndex,
            out string error)
        {
            error = string.Empty;
            if (!_request.BufferCandidateTableByMemoryIndex.TryGetValue(memoryIndex, out var table))
            {
                // A formatted load needs a statically known Vulkan view format.  Most
                // runtime V#s prove a bounded SRT candidate set above, but a few Yotei
                // material-lookup paths merge descriptors through control flow and have
                // no finite, safe candidate table.  Do not reinterpret an arbitrary
                // device address with a guessed format: a null read is the defined
                // fallback, matching the bindless-image fallback in ResourceTracker.
                if (instruction.Opcode.StartsWith("BufferLoadFormat", StringComparison.Ordinal))
                {
                    for (uint index = 0; index < control.DwordCount; index++)
                    {
                        StoreV(control.VectorData + index, UInt(0));
                    }

                    return true;
                }

                // A formatted store has no such fallback. The runtime V# sits in its SGPRs when the store runs, as on
                // the hardware, so the store reads it there and goes through the device-address table, which every
                // runtime descriptor's program binds.
                if (instruction.Opcode.StartsWith("BufferStoreFormat", StringComparison.Ordinal) &&
                    !instruction.Opcode.Contains("D16", StringComparison.Ordinal) && _pageTable != 0)
                {
                    return TryEmitDeviceDescriptorBufferMemory(instruction, control, out error);
                }

                error = $"runtime buffer descriptor has no candidate table for {instruction.Opcode}";
                return false;
            }

            if (table.CandidateCount == 0)
            {
                error = "runtime buffer descriptor candidate table is empty";
                return false;
            }

            if (table.CandidateCount == 1)
            {
                return EmitResolvedBufferMemory(instruction, control, (int)table.FirstCandidate, out error);
            }

            if (!HasFlattenedTable)
            {
                error = "runtime buffer descriptor candidate table without a flattened table binding";
                return false;
            }

            if (instruction.Sources.Count < 2 || instruction.Sources[1].Kind != Gen5OperandKind.ScalarRegister)
            {
                error = "runtime buffer descriptor has no scalar resource base";
                return false;
            }

            var probeKey = LoadS(instruction.Sources[1].Value);
            var selector = SelectBufferCandidate(table, probeKey);
            var emitted = true;
            var caseError = string.Empty;
            for (uint index = 0; index < table.CandidateCount && emitted; index++)
            {
                var candidate = table.FirstCandidate + index;
                EmitConditional(_module.AddInstruction(SpirvOp.IEqual, _boolType, selector, UInt(index)), () =>
                {
                    if (!EmitResolvedBufferMemory(instruction, control, (int)candidate, out caseError))
                    {
                        emitted = false;
                    }
                });
            }

            error = caseError;
            return emitted;
        }

        // Searches the sorted base-address mapping of a candidate table for the runtime V#'s
        // probe key; the result is the candidate-local index, candidate 0 when absent.
        private uint SelectBufferCandidate(BufferCandidateTableUse table, uint key)
        {
            var mapping = UInt(table.MappingOffset);
            var count = LoadFlattenedWord(mapping);
            var low = UInt(0);
            var high = count;
            for (uint iteration = 0; iteration < table.SearchIterations; iteration++)
            {
                var span = _module.AddInstruction(SpirvOp.ISub, _uintType, high, low);
                var middle = IAdd(low, ShiftRightLogical(span, UInt(1)));
                var probeSlot = IAdd(IAdd(mapping, UInt(1)), ShiftLeftLogical(middle, UInt(1)));
                var probeKey = LoadFlattenedWord(probeSlot);
                var moveUp = LogicalAnd(
                    _module.AddInstruction(SpirvOp.ULessThan, _boolType, probeKey, key),
                    _module.AddInstruction(SpirvOp.ULessThan, _boolType, low, high));
                low = _module.AddInstruction(SpirvOp.Select, _uintType, moveUp, IAdd(middle, UInt(1)), low);
                high = _module.AddInstruction(SpirvOp.Select, _uintType, moveUp, high, middle);
            }

            var foundSlot = IAdd(IAdd(mapping, UInt(1)), ShiftLeftLogical(low, UInt(1)));
            var found = LogicalAnd(
                _module.AddInstruction(SpirvOp.ULessThan, _boolType, low, count),
                _module.AddInstruction(SpirvOp.IEqual, _boolType, LoadFlattenedWord(foundSlot), key));
            var mapped = LoadFlattenedWord(IAdd(foundSlot, UInt(1)));
            var inRange = LogicalAnd(
                found,
                _module.AddInstruction(SpirvOp.ULessThan, _boolType, mapped, UInt(table.CandidateCount)));
            return _module.AddInstruction(SpirvOp.Select, _uintType, inRange, mapped, UInt(0));
        }

        // The word 3 a typed load converts with: the instruction format, and DST_SEL SQ_SEL_X (4), SQ_SEL_Y (5), SQ_SEL_Z (6),
        // SQ_SEL_W (7) in order for the components the format has, SQ_SEL_0 past them.
        private static uint TypedLoadWord3(uint typedFormat)
        {
            Gfx10UnifiedFormat.TryDecodeBuffer(typedFormat, out var dataFormat, out _);
            var swizzle = 0u;
            for (var destination = 0u; destination < Gfx10UnifiedFormat.ComponentCount(dataFormat); destination++)
                swizzle |= (4u + destination) << (int)(destination * 3);
            return (typedFormat << 12) | swizzle;
        }

        private bool TryEmitDeviceDescriptorBufferMemory(
            Gen5ShaderInstruction instruction,
            Gen5BufferMemoryControl control,
            out string error)
        {
            error = string.Empty;
            // Addresses come from VGPRs, as on the physical storage buffer path: inactive lanes must hold their own values.
            FlushDeferredGuards();
            var typed = control.Typed || instruction.Opcode.StartsWith("TBuffer", StringComparison.Ordinal);
            if (typed && (!control.Typed || !IsFormatBufferLoad(instruction.Opcode) ||
                FormatD16Components(instruction.Opcode) != 0 ||
                !Gfx10UnifiedFormat.TryDecodeBuffer(control.TypedFormat, out _, out _)))
            {
                error = $"device buffer descriptor operation {instruction.Opcode} is not supported";
                return false;
            }

            _deviceAddressInstructionPc = instruction.Pc;
            var (baseAddress, size, stride, descriptorWord3) = LoadDeviceBufferDescriptor(control.ScalarResource);
            if (typed)
            {
                // A typed load converts with the instruction format instead of the descriptor's: destination i reads
                // memory component i, and a destination past the format's components reads zero, as through a binding
                // (TryEmitTypedBufferFormatLoad). The V#'s own format still says whether it is bound; an unbound one
                // reads nothing, so every destination is zero.
                size = _module.AddInstruction(SpirvOp.Select, _ulongType,
                    IsDescriptorBound(descriptorWord3, control.SplitDescriptorFormat), size, ULong(0));
                descriptorWord3 = UInt(TypedLoadWord3(control.TypedFormat));
            }
            var scalarOffset = instruction.Sources.Count > 2
                ? GetRawSource(instruction, 2)
                : UInt(0);
            var vectorIndex = control.IndexEnabled
                ? LoadV(control.VectorAddress)
                : UInt(0);
            var vectorOffset = control.OffsetEnabled
                ? LoadV(control.VectorAddress + (control.IndexEnabled ? 1u : 0u))
                : UInt(0);
            var byteAddress = IAdd(UInt(unchecked((uint)control.OffsetBytes)), scalarOffset);
            byteAddress = IAdd(byteAddress, vectorOffset);
            byteAddress = IAdd(byteAddress, _module.AddInstruction(SpirvOp.IMul, _uintType, vectorIndex, stride));

            if (FormatD16Components(instruction.Opcode) is var deviceHalves and not 0)
            {
                if (!instruction.Opcode.StartsWith("BufferLoadFormat", StringComparison.Ordinal))
                {
                    error = $"device buffer descriptor operation {instruction.Opcode} is not supported";
                    return false;
                }

                var (_, deviceNumberFormat) = DecodeGfx10BufferFormat(
                    BitwiseAnd(ShiftRightLogical(descriptorWord3, UInt(12)), UInt(0x7F)));
                StoreBufferD16Components(control.VectorData,
                    DeviceBufferFormatLoadValues(baseAddress, size, byteAddress, descriptorWord3, deviceHalves), deviceNumberFormat,
                    IsFormatD16High(instruction.Opcode));
                return true;
            }

            if (IsFormatBufferLoad(instruction.Opcode))
            {
                EmitDeviceBufferFormatLoad(
                    baseAddress,
                    size,
                    byteAddress,
                    descriptorWord3,
                    control.VectorData,
                    control.DwordCount,
                    !typed && control.SplitDescriptorFormat);
                return true;
            }

            if (instruction.Opcode.StartsWith("BufferStoreFormat", StringComparison.Ordinal) &&
                !instruction.Opcode.Contains("D16", StringComparison.Ordinal))
            {
                EmitExecConditional(() => EmitDeviceBufferFormatStore(baseAddress, size, byteAddress, descriptorWord3, control));
                return true;
            }

            if (instruction.Opcode.Contains("Format", StringComparison.Ordinal))
            {
                error = $"device buffer descriptor operation {instruction.Opcode} is not supported";
                return false;
            }

            if (instruction.Opcode.StartsWith("BufferAtomic", StringComparison.Ordinal))
            {
                return TryEmitDeviceDescriptorBufferAtomic(instruction, control, baseAddress, size, byteAddress, out error);
            }

            if (TryGetSubdwordStoreInfo(instruction.Opcode, out var storeByteCount, out var sourceShift))
            {
                EmitExecConditional(() =>
                {
                    var inRange = IsDeviceBufferByteRangeInRange(size, byteAddress, storeByteCount);
                    var address = And64(IAdd64(baseAddress, Widen(byteAddress)), ULong(DeviceAddressMask));
                    EmitConditional(inRange, () =>
                        StoreDeviceBytes(address, LoadV(control.VectorData), storeByteCount, sourceShift, _module.ConstantBool(true)));
                });
                return true;
            }

            if (instruction.Opcode.StartsWith("BufferStoreDword", StringComparison.Ordinal))
            {
                EmitExecConditional(() =>
                {
                    for (uint index = 0; index < control.DwordCount; index++)
                    {
                        var componentAddress = index == 0
                            ? byteAddress
                            : IAdd(byteAddress, UInt(index * sizeof(uint)));
                        StoreDeviceBufferWord(
                            baseAddress,
                            size,
                            componentAddress,
                            LoadV(control.VectorData + index));
                    }
                });
                return true;
            }

            if (TryGetSubdwordLoadInfo(
                    instruction.Opcode,
                    out var loadByteCount,
                    out var signExtend,
                    out var d16,
                    out var d16High))
            {
                var inRange = IsDeviceBufferByteRangeInRange(size, byteAddress, loadByteCount);
                var address = And64(IAdd64(baseAddress, Widen(byteAddress)), ULong(DeviceAddressMask));
                Store(_deviceBufferWordScratch, UInt(0));
                EmitConditional(inRange, () => Store(
                    _deviceBufferWordScratch,
                    LoadSubdwordDeviceValue(
                        address,
                        LoadV(control.VectorData),
                        loadByteCount,
                        signExtend,
                        d16,
                        d16High)));
                StoreV(control.VectorData, Load(_uintType, _deviceBufferWordScratch));
                return true;
            }

            if (instruction.Opcode.StartsWith("BufferLoadDword", StringComparison.Ordinal))
            {
                // The shared compact helpers emit ordinary loads. A GLC access must stay at the guest instruction.
                if (_compactMemoryAccess && !control.Glc)
                {
                    var words = LoadDeviceBufferWords(baseAddress, size, byteAddress, (int)control.DwordCount);
                    for (uint index = 0; index < control.DwordCount; index++)
                    {
                        StoreV(control.VectorData + index, words[index]);
                    }

                    return true;
                }

                for (uint index = 0; index < control.DwordCount; index++)
                {
                    var componentAddress = index == 0
                        ? byteAddress
                        : IAdd(byteAddress, UInt(index * sizeof(uint)));
                    StoreV(
                        control.VectorData + index,
                        LoadDeviceBufferWord(baseAddress, size, componentAddress, volatileAccess: control.Glc));
                }

                return true;
            }

            error = $"unsupported device buffer descriptor opcode {instruction.Opcode}";
            return false;
        }

        private bool TryEmitDeviceDescriptorBufferAtomic(
            Gen5ShaderInstruction instruction,
            Gen5BufferMemoryControl control,
            uint baseAddress,
            uint size,
            uint byteAddress,
            out string error)
        {
            error = string.Empty;
            var atomicSuffix = instruction.Opcode["BufferAtomic".Length..];
            if (TryGetQwordOnlyAtomicOp(atomicSuffix, out var qwordOp))
            {
                if (!_request.SupportsBufferInt64Atomics)
                {
                    error = $"{instruction.Opcode} needs the device feature shaderBufferInt64Atomics";
                    return false;
                }

                EmitExecConditional(() =>
                {
                    var valid = IsDeviceBufferByteRangeInRange(size, byteAddress, 2 * sizeof(uint));
                    // The atomic addresses the naturally aligned qword that holds the pair.
                    var address = And64(IAdd64(baseAddress, Widen(byteAddress)), ULong(DeviceAddressMask & ~7ul));
                    EmitBufferAtomicInRange(valid, control.Glc, control.VectorData, 2, () =>
                    {
                        var (pointer, mapped) = ResolveDeviceAddress(address);
                        EmitBufferAtomicInRange(mapped, control.Glc, control.VectorData, 2, () =>
                        {
                            EmitQwordAtomic(
                                qwordOp,
                                _module.AddInstruction(
                                    SpirvOp.ConvertUToPtr,
                                    _module.TypePointer(SpirvStorageClass.PhysicalStorageBuffer, _ulongType),
                                    pointer),
                                control);
                            MarkDeviceAddressWrite(address);
                        });
                    });
                });
                return true;
            }

            if (atomicSuffix is "SwapX2" or "AndX2" or "OrX2" or "XorX2")
            {
                var atomicOp = atomicSuffix switch
                {
                    "SwapX2" => SpirvOp.AtomicExchange,
                    "AndX2" => SpirvOp.AtomicAnd,
                    "XorX2" => SpirvOp.AtomicXor,
                    _ => SpirvOp.AtomicOr,
                };
                EmitExecConditional(() =>
                {
                    var valid = IsDeviceBufferByteRangeInRange(size, byteAddress, 2 * sizeof(uint));
                    var firstAddress = And64(IAdd64(baseAddress, Widen(byteAddress)), ULong(DeviceAddressMask & ~3ul));
                    var secondAddress = And64(IAdd64(baseAddress, Widen(IAdd(byteAddress, UInt(sizeof(uint))))), ULong(DeviceAddressMask & ~3ul));
                    EmitBufferAtomicInRange(valid, control.Glc, control.VectorData, 2, () =>
                    {
                        void EmitDwordAtomics()
                        {
                            var (firstPointer, firstMapped) = ResolveDeviceAddress(firstAddress);
                            var (secondPointer, secondMapped) = ResolveDeviceAddress(secondAddress);
                            var bothMapped = LogicalAnd(firstMapped, secondMapped);
                            EmitBufferAtomicInRange(bothMapped, control.Glc, control.VectorData, 2, () =>
                            {
                                var originalLow = EmitAtomic(
                                    atomicOp, _uintType, DeviceWordPointer(firstPointer), 1, 0x48,
                                    () => LoadV(control.VectorData), () => UInt(0));
                                var originalHigh = EmitAtomic(
                                    atomicOp, _uintType, DeviceWordPointer(secondPointer), 1, 0x48,
                                    () => LoadV(control.VectorData + 1), () => UInt(0));
                                MarkDeviceAddressWrite(firstAddress);
                                MarkDeviceAddressWrite(secondAddress);
                                if (control.Glc)
                                {
                                    StoreV(control.VectorData, originalLow);
                                    StoreV(control.VectorData + 1, originalHigh);
                                }
                            });
                        }

                        if (!_request.SupportsBufferInt64Atomics)
                        {
                            EmitDwordAtomics();
                            return;
                        }

                        // An 8-byte aligned pair is one 64-bit word on one page; any other address names none.
                        var aligned = _module.AddInstruction(
                            SpirvOp.IEqual,
                            _boolType,
                            And64(IAdd64(baseAddress, Widen(byteAddress)), ULong(7)),
                            ULong(0));
                        EmitConditional(aligned, () =>
                        {
                            var (pointer, mapped) = ResolveDeviceAddress(firstAddress);
                            EmitBufferAtomicInRange(mapped, control.Glc, control.VectorData, 2, () =>
                            {
                                EmitQwordAtomic(
                                    atomicOp,
                                    _module.AddInstruction(
                                        SpirvOp.ConvertUToPtr,
                                        _module.TypePointer(SpirvStorageClass.PhysicalStorageBuffer, _ulongType),
                                        pointer),
                                    control);
                                MarkDeviceAddressWrite(firstAddress);
                            });
                        }, EmitDwordAtomics);
                    });
                });
                return true;
            }

            if (atomicSuffix is "Fmin" or "Fmax")
            {
                EmitExecConditional(() =>
                {
                    var valid = IsDeviceBufferByteRangeInRange(size, byteAddress, sizeof(uint));
                    var address = And64(IAdd64(baseAddress, Widen(byteAddress)), ULong(DeviceAddressMask & ~3ul));
                    EmitBufferAtomicInRange(valid, control.Glc, control.VectorData, 1, () =>
                    {
                        var (pointer, mapped) = ResolveDeviceAddress(address);
                        EmitBufferAtomicInRange(mapped, control.Glc, control.VectorData, 1, () =>
                        {
                            var original = EmitBufferFloatAtomic(
                                DeviceWordPointer(pointer),
                                LoadV(control.VectorData),
                                maxValue: atomicSuffix == "Fmax",
                                scope: 1,
                                semantics: 0x48);
                            MarkDeviceAddressWrite(address);
                            if (control.Glc)
                                StoreV(control.VectorData, original);
                        });
                    });
                });
                return true;
            }

            if (!TryGetAtomicOp(atomicSuffix, out var atomicOperation))
            {
                error = $"unsupported buffer atomic opcode {instruction.Opcode}";
                return false;
            }

            EmitExecConditional(() =>
            {
                var valid = IsDeviceBufferByteRangeInRange(size, byteAddress, sizeof(uint));
                var address = And64(IAdd64(baseAddress, Widen(byteAddress)), ULong(DeviceAddressMask & ~3ul));
                EmitBufferAtomicInRange(valid, control.Glc, control.VectorData, 1, () =>
                {
                    var (pointer, mapped) = ResolveDeviceAddress(address);
                    EmitBufferAtomicInRange(mapped, control.Glc, control.VectorData, 1, () =>
                    {
                        var original = EmitAtomic(
                            atomicOperation,
                            _uintType,
                            DeviceWordPointer(pointer),
                            1,
                            0x48,
                            () => LoadV(control.VectorData),
                            () => LoadV(control.VectorData + 1));
                        MarkDeviceAddressWrite(address);
                        if (control.Glc)
                            StoreV(control.VectorData, original);
                    });
                });
            });
            return true;
        }

        private void EmitDeviceBufferFormatLoad(
            uint baseAddress,
            uint size,
            uint byteAddress,
            uint descriptorWord3,
            uint vectorData,
            uint componentCount,
            bool splitDescriptorFormat)
        {
            DeviceBufferFormatLoadValues(baseAddress, size, byteAddress, descriptorWord3, componentCount,
                (destination, value) => StoreV(vectorData + destination, value), splitDescriptorFormat);
        }

        // The destination registers of a formatted load through a device-address V#; store, when given, writes each one as
        // soon as it is known.
        private uint[] DeviceBufferFormatLoadValues(
            uint baseAddress,
            uint size,
            uint byteAddress,
            uint descriptorWord3,
            uint componentCount,
            Action<uint, uint>? store = null,
            bool splitDescriptorFormat = false)
        {
            if (!splitDescriptorFormat)
            {
                var element = ElementDeviceBufferFormatLoadValues(baseAddress, size, byteAddress, descriptorWord3, componentCount);
                for (uint destination = 0; destination < componentCount; destination++)
                {
                    store?.Invoke(destination, element[destination]);
                }

                return element;
            }

            var unifiedFormat = BitwiseAnd(
                ShiftRightLogical(descriptorWord3, UInt(12)),
                UInt(0x7F));
            var (dataFormat, numberFormat) = splitDescriptorFormat
                ? (ShiftRightLogical(unifiedFormat, UInt(3)), BitwiseAnd(unifiedFormat, UInt(7)))
                : DecodeGfx10BufferFormat(unifiedFormat);

            var canonical = new uint[4];
            var componentBounds = new uint[4];
            for (var component = 0; component < canonical.Length; component++)
            {
                canonical[component] = LoadGfx10DeviceBufferFormatComponent(
                    baseAddress,
                    size,
                    byteAddress,
                    dataFormat,
                    numberFormat,
                    component,
                    out componentBounds[component]);
            }

            var selectors = new uint[componentCount];
            var inBounds = _module.ConstantBool(true);
            for (uint destination = 0; destination < componentCount; destination++)
            {
                var selector = BitwiseAnd(
                    ShiftRightLogical(descriptorWord3, UInt(destination * 3)),
                    UInt(7));
                selectors[destination] = selector;
                var selectedInBounds = _module.ConstantBool(true);
                for (uint component = 0; component < 4; component++)
                {
                    selectedInBounds = _module.AddInstruction(
                        SpirvOp.Select,
                        _boolType,
                        _module.AddInstruction(SpirvOp.IEqual, _boolType, selector, UInt(component + 4)),
                        componentBounds[component],
                        selectedInBounds);
                }

                inBounds = _module.AddInstruction(SpirvOp.LogicalAnd, _boolType, inBounds, selectedInBounds);
            }

            var one = Gfx10FormatOne(numberFormat);
            var values = new uint[componentCount];
            for (uint destination = 0; destination < componentCount; destination++)
            {
                var selector = selectors[destination];
                var constant = SelectUInt(selector, 1, one, UInt(0));
                var value = constant;
                value = SelectUInt(selector, 4, canonical[0], value);
                value = SelectUInt(selector, 5, canonical[1], value);
                value = SelectUInt(selector, 6, canonical[2], value);
                value = SelectUInt(selector, 7, canonical[3], value);
                values[destination] = _module.AddInstruction(SpirvOp.Select, _uintType, inBounds, value, constant);
                store?.Invoke(destination, values[destination]);
            }

            return values;
        }

        private uint LoadGfx10DeviceBufferFormatComponent(
            uint baseAddress,
            uint size,
            uint elementAddress,
            uint dataFormat,
            uint numberFormat,
            int component,
            out uint componentInBounds)
        {
            var byteOffset = UInt(0);
            var bitOffset = UInt(0);
            var bitCount = UInt(0);

            void SetLayout(uint format, uint bytes, uint bits, uint count)
            {
                var matches = _module.AddInstruction(SpirvOp.IEqual, _boolType, dataFormat, UInt(format));
                byteOffset = _module.AddInstruction(SpirvOp.Select, _uintType, matches, UInt(bytes), byteOffset);
                bitOffset = _module.AddInstruction(SpirvOp.Select, _uintType, matches, UInt(bits), bitOffset);
                bitCount = _module.AddInstruction(SpirvOp.Select, _uintType, matches, UInt(count), bitCount);
            }

            foreach (var layout in Gfx10UnifiedFormat.ComponentLayouts)
            {
                if (layout.Component == (uint)component)
                    SetLayout(layout.DataFormat, layout.ByteOffset, layout.BitOffset, layout.BitCount);
            }

            var componentAddress = IAdd(elementAddress, byteOffset);
            var componentBytes = ShiftRightLogical(IAdd(IAdd(bitOffset, bitCount), UInt(7)), UInt(3));
            var lastByteOffset = _module.AddInstruction(SpirvOp.ISub, _uintType, componentBytes, UInt(1));
            var hasComponent = _module.AddInstruction(SpirvOp.INotEqual, _boolType, bitCount, UInt(0));
            var inRange = IsDeviceBufferElementInRange(size, componentAddress, lastByteOffset);
            var accessAllowed = LogicalAnd(hasComponent, inRange);
            componentInBounds = _module.AddInstruction(
                SpirvOp.LogicalOr,
                _boolType,
                LogicalNot(hasComponent),
                inRange);
            var packed = SpliceUnalignedWord(
                componentAddress,
                LoadDeviceBufferWord(baseAddress, size, componentAddress, accessAllowed, bytesInRange: 1),
                LoadDeviceBufferWord(baseAddress, size, IAdd(componentAddress, UInt(sizeof(uint))), accessAllowed, bytesInRange: 1));

            var raw = _module.AddInstruction(SpirvOp.BitFieldUExtract, _uintType, packed, bitOffset, bitCount);
            var converted = ConvertGfx10BufferComponent(raw, bitCount, numberFormat, dataFormat);
            var valid = _module.AddInstruction(SpirvOp.INotEqual, _boolType, bitCount, UInt(0));
            return _module.AddInstruction(
                SpirvOp.Select,
                _uintType,
                valid,
                converted,
                component == 3 ? Gfx10FormatOne(numberFormat) : UInt(0));
        }

        // A formatted device-buffer load: the element's dwords are read once, as one range.
        private uint[] ElementDeviceBufferFormatLoadValues(
            uint baseAddress,
            uint size,
            uint byteAddress,
            uint descriptorWord3,
            uint componentCount)
        {
            var unifiedFormat = BitwiseAnd(
                ShiftRightLogical(descriptorWord3, UInt(12)),
                UInt(0x7F));
            var (dataFormat, _) = DecodeGfx10BufferFormat(unifiedFormat);

            // Every component of every format lies in the 16 bytes from the element's first byte, so the element's
            // first five dwords hold all of them. They are read once, each with its own bounds check; a dword past
            // the element's last byte is not read.
            var elementBytes = ShiftRightLogical(LoadGfx10ComponentLayout(dataFormat, UInt(0)), UInt(24));
            var elementEnd = IAdd(BitwiseAnd(byteAddress, UInt(3)), elementBytes);
            var needed = new uint[5];
            for (var index = 0; index < needed.Length; index++)
            {
                needed[index] = _module.AddInstruction(SpirvOp.ULessThan, _boolType, UInt((uint)index * sizeof(uint)), elementEnd);
            }

            var words = LoadDeviceBufferWords(baseAddress, size, byteAddress, needed.Length, needed, bytesInRange: 1);
            uint[] values;
            if (_module.TryGetConstantValue(descriptorWord3, out _))
            {
                values = DecodeTypedElement(words, byteAddress, size, descriptorWord3, UInt(componentCount), (int)componentCount);
            }
            else
            {
                // A run-time V# decodes in the shared function (EmitTypedElementDecoder).
                if (_typedElementDecoder == 0)
                {
                    _typedElementDecoder = _module.AllocateId();
                }

                var decoded = _module.AddInstruction(SpirvOp.FunctionCall, _uvec4Type, _typedElementDecoder,
                    words[0], words[1], words[2], words[3], words[4], byteAddress, size, descriptorWord3, UInt(componentCount));
                values = new uint[componentCount];
                for (uint destination = 0; destination < componentCount; destination++)
                {
                    values[destination] = _module.AddInstruction(SpirvOp.CompositeExtract, _uintType, decoded, destination);
                }
            }

            return values;
        }

        // The destinations of a typed element from its first five dwords. Each destination decodes the component its
        // selector names (4-7); selector 1 is one and the rest zero. Only the first componentCount destinations take
        // part in the bounds check, and the first destinations of them are returned.
        private uint[] DecodeTypedElement(uint[] words, uint byteAddress, uint size, uint descriptorWord3, uint componentCount, int destinations)
        {
            var unifiedFormat = BitwiseAnd(
                ShiftRightLogical(descriptorWord3, UInt(12)),
                UInt(0x7F));
            var (dataFormat, numberFormat) = DecodeGfx10BufferFormat(unifiedFormat);
            var one = Gfx10FormatOne(numberFormat);
            var values = new uint[destinations];
            var constants = new uint[destinations];
            var inBounds = _module.ConstantBool(true);
            for (uint destination = 0; destination < destinations; destination++)
            {
                var selector = BitwiseAnd(
                    ShiftRightLogical(descriptorWord3, UInt(destination * 3)),
                    UInt(7));
                var selectsComponent = _module.AddInstruction(SpirvOp.UGreaterThanEqual, _boolType, selector, UInt(4));
                var component = LoadCompactGfx10DeviceBufferFormatComponent(
                    size,
                    byteAddress,
                    words,
                    dataFormat,
                    numberFormat,
                    BitwiseAnd(selector, UInt(3)),
                    out var componentInBounds);
                constants[destination] = SelectUInt(selector, 1, one, UInt(0));
                values[destination] = _module.AddInstruction(SpirvOp.Select, _uintType, selectsComponent, component, constants[destination]);
                var written = _module.AddInstruction(SpirvOp.ULessThan, _boolType, UInt(destination), componentCount);
                inBounds = LogicalAnd(
                    inBounds,
                    _module.AddInstruction(SpirvOp.LogicalOr, _boolType,
                        LogicalNot(LogicalAnd(written, selectsComponent)), componentInBounds));
            }

            for (var destination = 0; destination < destinations; destination++)
            {
                values[destination] = _module.AddInstruction(SpirvOp.Select, _uintType, inBounds, values[destination], constants[destination]);
            }

            return values;
        }

        private uint _typedElementDecoder;

        // The run-time format decode of a typed device-buffer load as one DontInline function for every such load: the
        // driver compiles it once. Inline, these decodes held half the selects of a large ray-tracing program.
        private void EmitTypedElementDecoder()
        {
            if (_typedElementDecoder == 0)
            {
                return;
            }

            const uint dontInline = 2;
            var functionType = _module.TypeFunction(_uvec4Type,
                _uintType, _uintType, _uintType, _uintType, _uintType, _uintType, _ulongType, _uintType, _uintType);
            _module.BeginFunction(_uvec4Type, functionType, dontInline, _typedElementDecoder);
            _module.AddName(_typedElementDecoder, "decodeTypedElement");
            var words = new uint[5];
            for (var index = 0; index < words.Length; index++)
            {
                words[index] = _module.AddFunctionParameter(_uintType);
            }

            var byteAddress = _module.AddFunctionParameter(_uintType);
            var size = _module.AddFunctionParameter(_ulongType);
            var descriptorWord3 = _module.AddFunctionParameter(_uintType);
            var componentCount = _module.AddFunctionParameter(_uintType);
            _module.AddLabel();
            var values = DecodeTypedElement(words, byteAddress, size, descriptorWord3, componentCount, 4);
            _module.AddStatement(SpirvOp.ReturnValue, _module.AddInstruction(SpirvOp.CompositeConstruct, _uvec4Type, values));
            _module.EndFunction();
        }

        // One component (a run-time index 0-3) of a typed element, picked out of the element's dwords.
        private uint LoadCompactGfx10DeviceBufferFormatComponent(
            uint size,
            uint elementAddress,
            uint[] words,
            uint dataFormat,
            uint numberFormat,
            uint component,
            out uint componentInBounds)
        {
            var layout = LoadGfx10ComponentLayout(dataFormat, component);
            var byteOffset = BitwiseAnd(layout, UInt(0xFF));
            var bitOffset = BitwiseAnd(ShiftRightLogical(layout, UInt(8)), UInt(0xFF));
            var bitCount = BitwiseAnd(ShiftRightLogical(layout, UInt(16)), UInt(0xFF));
            var componentAddress = IAdd(elementAddress, byteOffset);
            var componentBytes = ShiftRightLogical(IAdd(IAdd(bitOffset, bitCount), UInt(7)), UInt(3));
            var lastByteOffset = _module.AddInstruction(SpirvOp.ISub, _uintType, componentBytes, UInt(1));
            var hasComponent = _module.AddInstruction(SpirvOp.INotEqual, _boolType, bitCount, UInt(0));
            var inRange = IsDeviceBufferElementInRange(size, componentAddress, lastByteOffset);
            componentInBounds = _module.AddInstruction(
                SpirvOp.LogicalOr,
                _boolType,
                LogicalNot(hasComponent),
                inRange);

            // The four bytes from the component's first byte; a component outside the buffer reads zero.
            var start = IAdd(BitwiseAnd(elementAddress, UInt(3)), byteOffset);
            var first = ShiftRightLogical(start, UInt(2));
            var shift = ShiftLeftLogical(BitwiseAnd(start, UInt(3)), UInt(3));
            var low = SelectWord(words, first);
            var high = SelectWord(words, IAdd(first, UInt(1)));
            var packed = BitwiseOr(
                ShiftRightLogical(low, shift),
                _module.AddInstruction(
                    SpirvOp.Select,
                    _uintType,
                    _module.AddInstruction(SpirvOp.IEqual, _boolType, shift, UInt(0)),
                    UInt(0),
                    ShiftLeftLogical(high, _module.AddInstruction(SpirvOp.ISub, _uintType, UInt(32), shift))));
            packed = _module.AddInstruction(SpirvOp.Select, _uintType, LogicalAnd(hasComponent, inRange), packed, UInt(0));

            var raw = _module.AddInstruction(SpirvOp.BitFieldUExtract, _uintType, packed, bitOffset, bitCount);
            var converted = ConvertGfx10BufferComponent(raw, bitCount, numberFormat, dataFormat);
            var absent = _module.AddInstruction(
                SpirvOp.Select,
                _uintType,
                _module.AddInstruction(SpirvOp.IEqual, _boolType, component, UInt(3)),
                Gfx10FormatOne(numberFormat),
                UInt(0));
            return _module.AddInstruction(SpirvOp.Select, _uintType, hasComponent, converted, absent);
        }

        // The word at a run-time index of a short array.
        private uint SelectWord(uint[] words, uint index)
        {
            var value = words[0];
            for (var candidate = 1; candidate < words.Length; candidate++)
            {
                value = _module.AddInstruction(
                    SpirvOp.Select,
                    _uintType,
                    _module.AddInstruction(SpirvOp.IEqual, _boolType, index, UInt((uint)candidate)),
                    words[candidate],
                    value);
            }

            return value;
        }

        private uint _gfx10ComponentLayoutTable;

        // A component's byteOffset | bitOffset << 8 | bitCount << 16, with its format's element size << 24, for the
        // 16 legacy data formats (zero past them), from Gfx10UnifiedFormat.ComponentLayouts. A run-time format reads
        // a module-level table, as DecodeGfx10BufferFormat does; a known one folds to a constant.
        private uint LoadGfx10ComponentLayout(uint dataFormat, uint component)
        {
            const uint formats = 16;
            if (_module.TryGetConstantValue(dataFormat, out var knownFormat) &&
                _module.TryGetConstantValue(component, out var knownComponent))
            {
                return UInt(knownFormat < formats ? Gfx10ComponentLayoutWord(knownFormat, knownComponent & 3) : 0);
            }

            if (_gfx10ComponentLayoutTable == 0)
            {
                var entries = new uint[formats * 4];
                for (uint format = 0; format < formats; format++)
                {
                    for (uint part = 0; part < 4; part++)
                    {
                        entries[format * 4 + part] = UInt(Gfx10ComponentLayoutWord(format, part));
                    }
                }

                var tableType = _module.TypeArray(_uintType, formats * 4);
                _gfx10ComponentLayoutTable = _module.AddGlobalVariable(
                    _module.TypePointer(SpirvStorageClass.Private, tableType),
                    SpirvStorageClass.Private,
                    _module.ConstantComposite(tableType, entries));
                _module.AddName(_gfx10ComponentLayoutTable, "gfx10ComponentLayouts");
                _interfaces.Add(_gfx10ComponentLayoutTable);
            }

            var known = _module.AddInstruction(SpirvOp.ULessThan, _boolType, dataFormat, UInt(formats));
            var index = IAdd(
                ShiftLeftLogical(_module.AddInstruction(SpirvOp.Select, _uintType, known, dataFormat, UInt(0)), UInt(2)),
                BitwiseAnd(component, UInt(3)));
            var entry = Load(_uintType, _module.AddInstruction(SpirvOp.AccessChain, _privateUintPointer, _gfx10ComponentLayoutTable, index));
            return _module.AddInstruction(SpirvOp.Select, _uintType, known, entry, UInt(0));
        }

        private static uint Gfx10ComponentLayoutWord(uint dataFormat, uint component)
        {
            var elementBytes = Gfx10UnifiedFormat.GetAccessByteSize(dataFormat, 4);
            return Gfx10UnifiedFormat.TryGetComponentLayout(dataFormat, component, out var byteOffset, out var bitOffset, out var bitCount)
                ? byteOffset | bitOffset << 8 | bitCount << 16 | elementBytes << 24
                : elementBytes << 24;
        }

        private void EmitBufferFormatLoad(
            int bindingIndex,
            uint byteAddress,
            uint descriptorWord3,
            uint vectorData,
            uint componentCount)
        {
            BufferFormatLoadValues(bindingIndex, byteAddress, descriptorWord3, componentCount,
                (destination, value) => StoreV(vectorData + destination, value));
        }

        // A scalar formatted load needs only the component selected by DST_SEL_X.
        private uint LoadSelectedBufferComponent(int binding, uint address, uint word3, uint dataFormat, uint numberFormat)
        {
            var selector = BitwiseAnd(word3, UInt(7));
            var layout = LoadGfx10ComponentLayout(dataFormat, selector);
            var componentAddress = IAdd(address, BitwiseAnd(layout, UInt(0xFF)));
            var bitOffset = BitwiseAnd(ShiftRightLogical(layout, UInt(8)), UInt(0xFF));
            var bitCount = BitwiseAnd(ShiftRightLogical(layout, UInt(16)), UInt(0xFF));
            var packed = LoadUnalignedBufferWord(binding, componentAddress);
            var raw = _module.AddInstruction(SpirvOp.BitFieldUExtract, _uintType, packed, bitOffset, bitCount);
            var converted = ConvertGfx10BufferComponent(raw, bitCount, numberFormat, dataFormat);
            var bytes = ShiftRightLogical(IAdd(IAdd(bitOffset, bitCount), UInt(7)), UInt(3));
            var inRange = IsBufferElementInRange(binding, componentAddress, _module.AddInstruction(SpirvOp.ISub, _uintType, bytes, UInt(1)));
            var value = _module.AddInstruction(SpirvOp.Select, _uintType, inRange, converted, UInt(0));
            var one = Gfx10FormatOne(numberFormat);
            var absent = SelectUInt(selector, 7, one, UInt(0));
            value = _module.AddInstruction(SpirvOp.Select, _uintType, IsNotZero(bitCount), value, absent);
            return _module.AddInstruction(SpirvOp.Select, _uintType,
                _module.AddInstruction(SpirvOp.UGreaterThanEqual, _boolType, selector, UInt(4)),
                value, SelectUInt(selector, 1, one, UInt(0)));
        }

        private readonly Dictionary<(int Binding, uint Components), uint> _boundFormatLoads = [];

        // A run-time format decode is one function per binding and component count, so the module holds each decode once.
        // The functions, like the masked stores, leave inlining to the driver: NVIDIA compiles a large compute program
        // that calls no function about twice as fast as one with DontInline calls (the cloth programs, 54 -> 28 s).
        private uint[] BufferFormatLoadValues(int bindingIndex, uint byteAddress, uint descriptorWord3,
            uint componentCount, Action<uint, uint>? store = null)
        {
            if (_request.Bindings.UsesTableBlock || _request.Bindings.UsesBufferLengths ||
                _module.TryGetConstantValue(descriptorWord3, out _))
            {
                return EmitBoundFormatLoadBody(bindingIndex, byteAddress, descriptorWord3, componentCount, store);
            }

            if (!_boundFormatLoads.TryGetValue((bindingIndex, componentCount), out var function))
            {
                function = _module.AllocateId();
                _boundFormatLoads.Add((bindingIndex, componentCount), function);
            }

            if (componentCount == 1)
            {
                var value = _module.AddInstruction(SpirvOp.FunctionCall, _uintType, function, byteAddress, descriptorWord3);
                store?.Invoke(0, value);
                return [value];
            }

            var vector = _module.AddInstruction(SpirvOp.FunctionCall, _uvec4Type, function, byteAddress, descriptorWord3);
            var values = new uint[componentCount];
            for (uint destination = 0; destination < componentCount; destination++)
            {
                values[destination] = _module.AddInstruction(SpirvOp.CompositeExtract, _uintType, vector, destination);
                store?.Invoke(destination, values[destination]);
            }

            return values;
        }

        private void EmitBoundFormatLoadFunctions()
        {
            foreach (var ((binding, components), function) in _boundFormatLoads)
            {
                var returnType = components == 1 ? _uintType : _uvec4Type;
                _module.BeginFunction(returnType, _module.TypeFunction(returnType, _uintType, _uintType), 0, function);
                _module.AddName(function, components == 1 ? $"loadFormatX{binding}" : $"loadFormat{components}x{binding}");
                var address = _module.AddFunctionParameter(_uintType);
                var word3 = _module.AddFunctionParameter(_uintType);
                _module.AddLabel();
                var words = EmitBoundFormatLoadBody(binding, address, word3, components);
                var result = components == 1
                    ? words[0]
                    : _module.AddInstruction(SpirvOp.CompositeConstruct, _uvec4Type,
                        [.. words, .. Enumerable.Repeat(UInt(0), 4 - words.Length)]);
                _module.AddStatement(SpirvOp.ReturnValue, result);
                _module.EndFunction();
            }
        }

        // Convert each component with the descriptor's format and swizzle, then store it if requested.
        private uint[] EmitBoundFormatLoadBody(
            int bindingIndex,
            uint byteAddress,
            uint descriptorWord3,
            uint componentCount,
            Action<uint, uint>? store = null)
        {
            var unifiedFormat = BitwiseAnd(
                ShiftRightLogical(descriptorWord3, UInt(12)),
                UInt(0x7F));
            var (dataFormat, numberFormat) = DecodeGfx10BufferFormat(unifiedFormat);

            if (componentCount == 1 && !_module.TryGetConstantValue(descriptorWord3, out _))
            {
                var selected = LoadSelectedBufferComponent(bindingIndex, byteAddress, descriptorWord3, dataFormat, numberFormat);
                store?.Invoke(0, selected);
                return [selected];
            }

            var canonical = new uint[4];
            var componentBounds = new uint[4];
            var elementWords = new Dictionary<uint, uint>();
            for (var component = 0; component < canonical.Length; component++)
            {
                canonical[component] = LoadGfx10BufferFormatComponent(
                    bindingIndex,
                    byteAddress,
                    dataFormat,
                    numberFormat,
                    component,
                    out componentBounds[component],
                    elementWords);
            }

            // Only selected memory components contribute to the shared bounds check.
            var selectors = new uint[componentCount];
            var inBounds = _module.ConstantBool(true);
            for (uint destination = 0; destination < componentCount; destination++)
            {
                var selector = BitwiseAnd(
                    ShiftRightLogical(descriptorWord3, UInt(destination * 3)), UInt(7));
                selectors[destination] = selector;
                var selectedInBounds = _module.ConstantBool(true);
                for (uint component = 0; component < 4; component++)
                {
                    selectedInBounds = _module.AddInstruction(
                        SpirvOp.Select, _boolType,
                        _module.AddInstruction(SpirvOp.IEqual, _boolType, selector, UInt(component + 4)),
                        componentBounds[component], selectedInBounds);
                }

                inBounds = _module.AddInstruction(SpirvOp.LogicalAnd, _boolType, inBounds, selectedInBounds);
            }

            var one = Gfx10FormatOne(numberFormat);
            var values = new uint[componentCount];
            for (uint destination = 0; destination < componentCount; destination++)
            {
                var selector = selectors[destination];
                var constant = SelectUInt(selector, 1, one, UInt(0));
                var value = constant;
                value = SelectUInt(selector, 4, canonical[0], value);
                value = SelectUInt(selector, 5, canonical[1], value);
                value = SelectUInt(selector, 6, canonical[2], value);
                value = SelectUInt(selector, 7, canonical[3], value);
                values[destination] = _module.AddInstruction(SpirvOp.Select, _uintType, inBounds, value, constant);
                store?.Invoke(destination, values[destination]);
            }

            return values;
        }

        // The components a D16 format operation transfers (X to XYZW), or 0 for any other operation.
        private static uint FormatD16Components(string opcode) => opcode switch
        {
            "BufferLoadFormatD16X" or "BufferStoreFormatD16X" or "BufferLoadFormatD16HiX" or "BufferStoreFormatD16HiX" => 1u,
            "BufferLoadFormatD16Xy" or "BufferStoreFormatD16Xy" => 2u,
            "BufferLoadFormatD16Xyz" or "BufferStoreFormatD16Xyz" => 3u,
            "BufferLoadFormatD16Xyzw" or "BufferStoreFormatD16Xyzw" => 4u,
            _ => 0u,
        };

        // A D16 load returns its components as 16-bit values, two to a register with the first in the low half: halves for
        // the float and normalized formats, the low 16 bits for UINT and SINT (number formats 4 and 5). An odd last
        // component leaves the high half zero. The D16_HI form (highHalf) writes its one component to bits 16..31 and keeps
        // bits 0..15 of the register.
        private void StoreBufferD16Components(uint vectorData, uint[] values, uint numberFormat, bool highHalf = false)
        {
            var integer = _module.AddInstruction(SpirvOp.LogicalOr, _boolType,
                _module.AddInstruction(SpirvOp.IEqual, _boolType, numberFormat, UInt(4)),
                _module.AddInstruction(SpirvOp.IEqual, _boolType, numberFormat, UInt(5)));
            for (var index = 0; index < values.Length; index += 2)
            {
                var low = values[index];
                var high = index + 1 < values.Length ? values[index + 1] : UInt(0);
                var halves = Ext(58, _uintType, _module.AddInstruction(SpirvOp.CompositeConstruct, _vec2Type,
                    Bitcast(_floatType, low), Bitcast(_floatType, high)));
                var integers = BitwiseOr(BitwiseAnd(low, UInt(0xFFFF)), ShiftLeftLogical(BitwiseAnd(high, UInt(0xFFFF)), UInt(16)));
                var packed = _module.AddInstruction(SpirvOp.Select, _uintType, integer, integers, halves);
                if (highHalf)
                {
                    packed = BitwiseOr(BitwiseAnd(LoadV(vectorData), UInt(0xFFFF)), ShiftLeftLogical(packed, UInt(16)));
                }

                StoreV(vectorData + (uint)(index / 2), packed);
            }
        }

        // BUFFER_LOAD_FORMAT_D16_HI_X and BUFFER_STORE_FORMAT_D16_HI_X move their one component through bits 16..31.
        private static bool IsFormatD16High(string opcode) =>
            opcode is "BufferLoadFormatD16HiX" or "BufferStoreFormatD16HiX";

        // The 32-bit register value one component of a D16 store stands for: its half widened to a float for the float and
        // normalized formats, its 16 bits (sign-extended for SINT) for the integer ones.
        private uint LoadBufferD16Component(uint vectorData, uint component, uint numberFormat)
        {
            var packed = LoadV(vectorData + component / 2);
            if (numberFormat is not (4 or 5))
            {
                return Bitcast(_uintType, _module.AddInstruction(SpirvOp.CompositeExtract, _floatType, Ext(62, _vec2Type, packed), component & 1));
            }

            var half = BitwiseAnd(ShiftRightLogical(packed, UInt((component & 1) * 16)), UInt(0xFFFF));
            return numberFormat == 4
                ? half
                : Bitcast(_uintType, _module.AddInstruction(SpirvOp.BitFieldSExtract, _intType, Bitcast(_intType, half), UInt(0), UInt(16)));
        }

        // Check the first and last dwords of the required range together.
        private uint IsBufferElementInRange(int bindingIndex, uint byteAddress, uint lastByteOffset)
        {
            var first = IsBufferWordInRange(bindingIndex, ShiftRightLogical(byteAddress, UInt(2)));
            var last = IsBufferWordInRange(
                bindingIndex,
                ShiftRightLogical(IAdd(byteAddress, lastByteOffset), UInt(2)));
            return _module.AddInstruction(SpirvOp.LogicalAnd, _boolType, first, last);
        }

        // Component i of a typed load comes from memory component i; components the
        // format does not have read as zero. An unbound descriptor reads as zero.
        private bool TryEmitTypedBufferFormatLoad(
            int bindingIndex,
            uint byteAddress,
            Gen5BufferMemoryControl control,
            uint descriptorWord3)
        {
            if (!Gfx10UnifiedFormat.TryDecodeBuffer(control.TypedFormat, out var dataFormat, out var numberFormat))
            {
                return false;
            }

            var componentCount = Gfx10UnifiedFormat.ComponentCount(dataFormat);
            if (componentCount == 0)
            {
                return false;
            }

            // All transferred components must be bound and inside the binding.
            var valid = _module.AddInstruction(
                SpirvOp.LogicalAnd,
                _boolType,
                IsDescriptorBound(descriptorWord3),
                IsBufferElementInRange(
                    bindingIndex,
                    byteAddress,
                    UInt(Gfx10UnifiedFormat.GetAccessByteSize(dataFormat, control.DwordCount) - 1)));
            var dataFormatId = UInt(dataFormat);
            var numberFormatId = UInt(numberFormat);
            var elementWords = new Dictionary<uint, uint>();
            for (uint destination = 0; destination < control.DwordCount; destination++)
            {
                var value = destination < componentCount
                    ? LoadGfx10BufferFormatComponent(
                        bindingIndex,
                        byteAddress,
                        dataFormatId,
                        numberFormatId,
                        (int)destination,
                        out _,
                        elementWords)
                    : UInt(0);
                StoreV(
                    control.VectorData + destination,
                    _module.AddInstruction(SpirvOp.Select, _uintType, valid, value, UInt(0)));
            }

            return true;
        }

        // A formatted store converts each register with the selected number format and places
        // the bits at the component's offset; all transferred components are stored or dropped.
        private bool TryEmitBufferFormatStore(
            int bindingIndex,
            uint byteAddress,
            Gen5BufferMemoryControl control,
            uint descriptorWord3,
            uint unifiedFormat,
            uint components = 0,
            Func<uint, uint>? componentValue = null) =>
            TryEmitBufferFormatStore(bindingIndex, byteAddress, descriptorWord3, unifiedFormat,
                components != 0 ? components : control.DwordCount, componentValue ?? (component => LoadV(control.VectorData + component)));

        private bool TryEmitBufferFormatStore(int bindingIndex, uint byteAddress, uint descriptorWord3, uint unifiedFormat,
            uint components, Func<uint, uint> componentValue)
        {
            if (!Gfx10UnifiedFormat.TryDecodeBuffer(unifiedFormat, out var dataFormat, out var numberFormat))
            {
                return false;
            }

            var componentCount = Math.Min(components, Gfx10UnifiedFormat.ComponentCount(dataFormat));
            if (componentCount == 0)
            {
                return false;
            }

            var elementBytes = Gfx10UnifiedFormat.GetAccessByteSize(dataFormat, componentCount);
            var allowed = _module.AddInstruction(
                SpirvOp.LogicalAnd,
                _boolType,
                IsDescriptorBound(descriptorWord3),
                IsBufferElementInRange(bindingIndex, byteAddress, UInt(elementBytes - 1)));
            EmitConditional(allowed, () =>
            {
                if (Gfx10UnifiedFormat.HasWholeDwordComponents(dataFormat))
                {
                    // Dword components are dword aligned and keep their register bits.
                    var dwordAddress = ShiftRightLogical(byteAddress, UInt(2));
                    for (uint component = 0; component < componentCount; component++)
                    {
                        Gfx10UnifiedFormat.TryGetComponentLayout(dataFormat, component, out var byteOffset, out _, out _);
                        StoreBufferWord(
                            bindingIndex,
                            byteOffset == 0 ? dwordAddress : IAdd(dwordAddress, UInt(byteOffset / 4)),
                            componentValue(component));
                    }

                    return;
                }

                var element = new (uint Value, uint Mask)[(elementBytes + 3) / 4];
                for (var index = 0; index < element.Length; index++)
                {
                    element[index] = (UInt(0), 0);
                }

                for (uint component = 0; component < componentCount; component++)
                {
                    Gfx10UnifiedFormat.TryGetComponentLayout(dataFormat, component, out var byteOffset, out var bitOffset, out var bitCount);
                    var encoded = EncodeGfx10BufferComponent(
                        componentValue(component),
                        bitCount,
                        numberFormat,
                        IsUnsignedMiniFloat(numberFormat, dataFormat));
                    var dword = (int)(byteOffset / 4);
                    var bit = ((byteOffset & 3) * 8) + bitOffset;
                    var (value, mask) = element[dword];
                    element[dword] = (
                        BitwiseOr(value, bit == 0 ? encoded : ShiftLeftLogical(encoded, UInt(bit))),
                        mask | (((1u << (int)bitCount) - 1) << (int)bit));
                }

                StoreBufferElementBits(bindingIndex, byteAddress, element);
            });
            return true;
        }

        // The store shapes (DeviceFormatStoreShape) of a runtime V#'s formats, each with the format field values that select it
        // and the unified format it stores as. A split (GCN) word 3 names its format through SplitDescriptorFormats; a field
        // without a format, or with one that stores nothing, selects no shape.
        private static List<(DeviceFormatStoreShape Shape, List<uint> Fields, uint Unified)> RuntimeFormatStoreShapes(
            uint components, bool packedHalves, bool splitDescriptorFormat)
        {
            var shapes = new List<(DeviceFormatStoreShape Shape, List<uint> Fields, uint Unified)>();
            for (uint field = 1; field <= 0x7F; field++)
            {
                var format = splitDescriptorFormat ? SplitDescriptorFormats[field] : field;
                if (format == 0 || !TryGetDeviceFormatStoreShape(format, components, out var shape, packedHalves))
                {
                    continue;
                }

                var known = shapes.FindIndex(entry => entry.Shape.Equals(shape));
                if (known < 0)
                {
                    shapes.Add((shape, [field], format));
                }
                else
                {
                    shapes[known].Fields.Add(field);
                }
            }

            return shapes;
        }

        // A runtime V# names its format only when the shader runs, so a bound buffer's store converts through one branch per
        // store shape, as a formatted store through a bound buffer does. Each branch is selected by the value of word 3's
        // format field and emitted with the unified format that value names.
        private void EmitFormatStoreCases(uint descriptorWord3, uint components, bool packedHalves,
            Action<DeviceFormatStoreShape, uint> emit, bool splitDescriptorFormat = false)
        {
            var formatField = BitwiseAnd(ShiftRightLogical(descriptorWord3, UInt(12)), UInt(0x7F));
            var shapes = RuntimeFormatStoreShapes(components, packedHalves, splitDescriptorFormat);

            // Outlined guest calls require lane-derived branch predicates for NVIDIA reconvergence.
            if (_divergentConditions)
            {
                foreach (var (shape, fields, unified) in shapes)
                {
                    var matches = _module.AddInstruction(SpirvOp.IEqual, _boolType, formatField, UInt(fields[0]));
                    for (var index = 1; index < fields.Count; index++)
                    {
                        var match = _module.AddInstruction(SpirvOp.IEqual, _boolType, formatField, UInt(fields[index]));
                        matches = _module.AddInstruction(SpirvOp.LogicalOr, _boolType, matches, match);
                    }
                    EmitConditional(matches, () => emit(shape, unified));
                }
                return;
            }

            // Disjoint field values choose exactly one conversion. Unsupported formats
            // branch directly to the merge, leaving the buffer untouched.
            var merge = _module.AllocateId();
            var labels = shapes.Select(_ => _module.AllocateId()).ToArray();
            var operands = new List<uint> { formatField, merge };
            for (var index = 0; index < shapes.Count; index++)
            {
                foreach (var field in shapes[index].Fields)
                {
                    operands.Add(field);
                    operands.Add(labels[index]);
                }
            }
            _module.AddStatement(SpirvOp.SelectionMerge, merge, 0);
            _module.AddStatement(SpirvOp.Switch, operands.ToArray());
            for (var index = 0; index < shapes.Count; index++)
            {
                _module.AddLabel(labels[index]);
                var (shape, _, unified) = shapes[index];
                emit(shape, unified);
                _module.AddStatement(SpirvOp.Branch, merge);
            }
            _module.AddLabel(merge);
        }

        private void EmitRuntimeBoundFormatStore(int binding, uint address, uint word3, Gen5BufferMemoryControl control,
            uint halves = 0, bool highHalf = false)
        {
            if (halves == 0)
            {
                var key = (binding, control.DwordCount);
                if (!_boundFormatStores.TryGetValue(key, out var function))
                {
                    function = _module.AllocateId();
                    _boundFormatStores.Add(key, function);
                }
                var values = new uint[4];
                for (uint i = 0; i < values.Length; i++)
                    values[i] = i < control.DwordCount ? LoadV(control.VectorData + i) : UInt(0);
                _module.AddInstruction(SpirvOp.FunctionCall, _voidType, function, address, word3,
                    _module.AddInstruction(SpirvOp.CompositeConstruct, _uvec4Type, values));
                return;
            }

            EmitFormatStoreCases(word3, halves, true, (shape, format) =>
            {
                Gfx10UnifiedFormat.TryDecodeBuffer(format, out _, out var number);
                TryEmitBufferFormatStore(binding, address, word3, format, halves,
                    component => LoadBufferD16Component(control.VectorData, component + (highHalf ? 1u : 0u), number));
            });
        }

        // The binding fixes the destination and the component count fixes the conversion.
        // Each store supplies its own byte address, descriptor format and register values under EXEC.
        private readonly Dictionary<(int Binding, uint Components), uint> _boundFormatStores = [];

        private void EmitBoundFormatStoreFunctions()
        {
            const uint dontInline = 2;
            foreach (var (key, function) in _boundFormatStores)
            {
                _module.BeginFunction(_voidType, _module.TypeFunction(_voidType, _uintType, _uintType, _uvec4Type), dontInline, function);
                _module.AddName(function, $"storeFormat{key.Components}x{key.Binding}");
                var address = _module.AddFunctionParameter(_uintType);
                var word3 = _module.AddFunctionParameter(_uintType);
                var data = _module.AddFunctionParameter(_uvec4Type);
                _module.AddLabel();
                EmitFormatStoreCases(word3, key.Components, false, (shape, format) =>
                    TryEmitBufferFormatStore(key.Binding, address, word3, format, key.Components,
                        i => _module.AddInstruction(SpirvOp.CompositeExtract, _uintType, data, i)));
                _module.AddStatement(SpirvOp.Return);
                _module.EndFunction();
            }
        }

        // A split (GCN) word 3, which the device reads unconverted, keeps DATA_FORMAT << 3 | NUM_FORMAT in the format field.
        // Each pair stores as the unified format GCN descriptor normalization maps it to; a pair without one, or with
        // DATA_FORMAT INVALID, maps to zero and stores nothing.
        private static readonly uint[] SplitDescriptorFormats = BuildSplitDescriptorFormats();

        private static uint[] BuildSplitDescriptorFormats()
        {
            var formats = new uint[0x80];
            for (var unified = 1u; unified <= 77; unified++)
            {
                if (Gfx10UnifiedFormat.TryDecodeBuffer(unified, out var dataFormat, out var numberFormat))
                    formats[(dataFormat << 3) | numberFormat] = unified;
            }

            return formats;
        }

        // A runtime V# names its format only when the shader runs, so the registers are converted for every store shape
        // (DeviceFormatStoreShape) as a formatted store through a bound buffer does, and the shape of the V#'s format selects
        // the bits and mask of each dword. The formats are disjoint, so at most one shape is selected; with none, every mask
        // is zero and nothing is stored. One masked store per dword then serves every format.
        private void EmitDeviceBufferFormatStore(
            uint baseAddress,
            uint size,
            uint byteAddress,
            uint descriptorWord3,
            Gen5BufferMemoryControl control)
        {
            var formatField = BitwiseAnd(ShiftRightLogical(descriptorWord3, UInt(12)), UInt(0x7F));
            var shapes = RuntimeFormatStoreShapes(control.DwordCount, packedHalves: false, control.SplitDescriptorFormat);
            var dwords = 0u;
            foreach (var (shape, _, _) in shapes)
            {
                dwords = Math.Max(dwords, (shape.ElementBytes + 3) / 4);
            }

            var stored = new (uint Value, uint Mask)[dwords];
            for (var index = 0; index < stored.Length; index++)
            {
                stored[index] = (UInt(0), UInt(0));
            }

            foreach (var (shape, fields, _) in shapes)
            {
                uint matches = 0;
                foreach (var field in fields)
                {
                    var match = _module.AddInstruction(SpirvOp.IEqual, _boolType, formatField, UInt(field));
                    matches = matches == 0 ? match : _module.AddInstruction(SpirvOp.LogicalOr, _boolType, matches, match);
                }

                var selected = LogicalAnd(matches, IsDeviceBufferByteRangeInRange(size, byteAddress, shape.ElementBytes));
                var element = new (uint Value, uint Mask)[(shape.ElementBytes + 3) / 4];
                for (var index = 0; index < element.Length; index++)
                {
                    element[index] = (UInt(0), 0);
                }

                for (var component = 0; component < shape.Components.Length; component++)
                {
                    var (byteOffset, bitOffset, bitCount, numberFormat, miniFloat) = shape.Components[component];
                    var register = LoadV(control.VectorData + (uint)component);
                    var dword = (int)(byteOffset / 4);
                    if (bitCount == 32)
                    {
                        // Dword components keep their register bits.
                        element[dword] = (register, uint.MaxValue);
                        continue;
                    }

                    var encoded = EncodeGfx10BufferComponent(register, bitCount, numberFormat, miniFloat);
                    var bit = ((byteOffset & 3) * 8) + bitOffset;
                    var (value, mask) = element[dword];
                    element[dword] = (
                        BitwiseOr(value, bit == 0 ? encoded : ShiftLeftLogical(encoded, UInt(bit))),
                        mask | (((1u << (int)bitCount) - 1) << (int)bit));
                }

                for (var index = 0; index < element.Length; index++)
                {
                    var (value, mask) = element[index];
                    if (mask == 0)
                    {
                        continue;
                    }

                    stored[index] = (
                        _module.AddInstruction(SpirvOp.Select, _uintType, selected, BitwiseAnd(value, UInt(mask)), stored[index].Value),
                        _module.AddInstruction(SpirvOp.Select, _uintType, selected, UInt(mask), stored[index].Mask));
                }
            }

            StoreDeviceElementBits(baseAddress, byteAddress, stored);
        }

        // What a device store's branch for one format depends on: the bytes its element spans, and for each stored component
        // its layout and encoding (EncodeGfx10BufferComponent's inputs; a 32-bit component keeps its register bits, so it has
        // no encoding).
        private readonly record struct DeviceFormatStoreComponent(uint ByteOffset, uint BitOffset, uint BitCount, uint NumberFormat, bool MiniFloat);

        private sealed record DeviceFormatStoreShape(uint ElementBytes, DeviceFormatStoreComponent[] Components)
        {
            public bool Equals(DeviceFormatStoreShape? other) =>
                other is not null && ElementBytes == other.ElementBytes && Components.AsSpan().SequenceEqual(other.Components);

            public override int GetHashCode() => HashCode.Combine(ElementBytes, Components.Length);
        }

        private static bool TryGetDeviceFormatStoreShape(uint format, uint dwordCount, out DeviceFormatStoreShape shape, bool packedHalves)
        {
            shape = null!;
            if (!Gfx10UnifiedFormat.TryDecodeBuffer(format, out var dataFormat, out var numberFormat))
            {
                return false;
            }

            var componentCount = Math.Min(dwordCount, Gfx10UnifiedFormat.ComponentCount(dataFormat));
            if (componentCount == 0)
            {
                return false;
            }

            var components = new DeviceFormatStoreComponent[componentCount];
            for (uint component = 0; component < componentCount; component++)
            {
                Gfx10UnifiedFormat.TryGetComponentLayout(dataFormat, component, out var byteOffset, out var bitOffset, out var bitCount);
                components[component] = bitCount == 32 && !packedHalves
                    ? new(byteOffset, bitOffset, bitCount, 0, false)
                    : new(byteOffset, bitOffset, bitCount, numberFormat, IsUnsignedMiniFloat(numberFormat, dataFormat));
            }

            shape = new(Gfx10UnifiedFormat.GetAccessByteSize(dataFormat, componentCount), components);
            return true;
        }

        // The device form of StoreBufferElementBits: each dword the element touches takes its masked bits. Each value
        // holds only its mask's bits; values and masks are ids.
        private void StoreDeviceElementBits(uint baseAddress, uint byteAddress, IReadOnlyList<(uint Value, uint Mask)> element)
        {
            var alignment = BitwiseAnd(byteAddress, UInt(3));
            var shift = ShiftLeftLogical(alignment, UInt(3));
            var aligned = _module.AddInstruction(SpirvOp.IEqual, _boolType, alignment, UInt(0));
            var carryShift = _module.AddInstruction(SpirvOp.ISub, _uintType, UInt(32), shift);
            var firstAddress = And64(
                IAdd64(baseAddress, Widen(BitwiseAnd(byteAddress, UInt(~3u)))),
                ULong(DeviceAddressMask & ~3ul));
            for (var index = 0; index <= element.Count; index++)
            {
                var value = UInt(0);
                var mask = UInt(0);
                if (index < element.Count)
                {
                    var (elementValue, elementMask) = element[index];
                    value = ShiftLeftLogical(elementValue, shift);
                    mask = ShiftLeftLogical(elementMask, shift);
                }

                if (index > 0)
                {
                    // An unaligned element carries its high bits into the next dword.
                    var (previousValue, previousMask) = element[index - 1];
                    value = BitwiseOr(
                        value,
                        _module.AddInstruction(
                            SpirvOp.Select,
                            _uintType,
                            aligned,
                            UInt(0),
                            ShiftRightLogical(previousValue, carryShift)));
                    mask = BitwiseOr(
                        mask,
                        _module.AddInstruction(
                            SpirvOp.Select,
                            _uintType,
                            aligned,
                            UInt(0),
                            ShiftRightLogical(previousMask, carryShift)));
                }

                StoreDeviceMaskedWord(
                    index == 0 ? firstAddress : IAdd64(firstAddress, ULong((ulong)index * sizeof(uint))),
                    value,
                    mask,
                    _module.ConstantBool(true));
            }
        }

        // The 10_11_11 and 11_11_10 float formats store unsigned mini-floats.
        private static bool IsUnsignedMiniFloat(uint numberFormat, uint dataFormat) => numberFormat == 7 && dataFormat is 6 or 7;

        // Converts one register to the bits its component stores, per the number format.
        private uint EncodeGfx10BufferComponent(uint value, uint bitCount, uint numberFormat, bool miniFloat)
        {
            if (bitCount == 32)
            {
                return value;
            }

            var mask = (1u << (int)bitCount) - 1;
            var signedMaximum = mask >> 1;
            var signedMinimum = -(int)signedMaximum - 1;
            switch (numberFormat)
            {
                case 0:
                    return SpirvNormalized.Encode(_module, _glsl, value, bitCount, signed: false);
                case 1:
                    return SpirvNormalized.Encode(_module, _glsl, value, bitCount, signed: true);
                case 2:
                    return RoundedFloatToUnsigned(value, 0f, mask, 1f);
                case 3:
                    return BitwiseAnd(RoundedFloatToSigned(value, signedMinimum, signedMaximum, 1f), UInt(mask));
                case 4:
                    return Ext(38, _uintType, value, UInt(mask));
                case 5:
                    return BitwiseAnd(
                        Bitcast(
                            _uintType,
                            Ext(
                                45,
                                _intType,
                                Bitcast(_intType, value),
                                _module.Constant(_intType, unchecked((uint)signedMinimum)),
                                _module.Constant(_intType, signedMaximum))),
                        UInt(mask));
                case 7:
                    if (miniFloat)
                    {
                        return EncodeUnsignedMiniFloat(value, bitCount);
                    }

                    if (bitCount == 16)
                    {
                        var pair = _module.AddInstruction(
                            SpirvOp.CompositeConstruct,
                            _vec2Type,
                            Bitcast(_floatType, SaturateToHalfRange(value)),
                            Float(0f));
                        return BitwiseAnd(Ext(58, _uintType, pair), UInt(0xFFFF));
                    }

                    return BitwiseAnd(value, UInt(mask));
                default:
                    return BitwiseAnd(value, UInt(mask));
            }
        }

        // NaN stores as zero; the value is clamped, scaled and rounded to nearest even.
        private uint ClampedScaledFloat(uint value, float minimum, float maximum, float scale)
        {
            var input = Bitcast(_floatType, value);
            input = _module.AddInstruction(
                SpirvOp.Select,
                _floatType,
                _module.AddInstruction(SpirvOp.IsNan, _boolType, input),
                Float(0f),
                input);
            var clamped = Ext(43, _floatType, input, Float(minimum), Float(maximum));
            if (scale != 1f)
            {
                clamped = _module.AddInstruction(SpirvOp.FMul, _floatType, clamped, Float(scale));
            }

            return Ext(2, _floatType, clamped);
        }

        private uint RoundedFloatToUnsigned(uint value, float minimum, float maximum, float scale) =>
            _module.AddInstruction(
                SpirvOp.ConvertFToU,
                _uintType,
                ClampedScaledFloat(value, minimum, maximum, scale));

        private uint RoundedFloatToSigned(uint value, float minimum, float maximum, float scale) =>
            Bitcast(
                _uintType,
                _module.AddInstruction(
                    SpirvOp.ConvertFToS,
                    _intType,
                    ClampedScaledFloat(value, minimum, maximum, scale)));

        // Encodes a float as an unsigned 10 or 11 bit mini-float, rounding to nearest even.
        private uint EncodeUnsignedMiniFloat(uint value, uint bitCount)
        {
            var mantissaBits = (int)bitCount - 5;
            var shift = 23 - mantissaBits;
            var mantissaMask = (1u << mantissaBits) - 1;
            var input = Bitcast(_floatType, value);
            var isNan = _module.AddInstruction(SpirvOp.IsNan, _boolType, input);
            var positive = _module.AddInstruction(SpirvOp.FOrdGreaterThan, _boolType, input, Float(0f));
            var exponent = BitwiseAnd(ShiftRightLogical(value, UInt(23)), UInt(0xFF));

            // Below 2^-14 the result is a denormal: the mantissa alone scales the value.
            var denormal = _module.AddInstruction(
                SpirvOp.ConvertFToU,
                _uintType,
                Ext(
                    2,
                    _floatType,
                    _module.AddInstruction(
                        SpirvOp.FMul,
                        _floatType,
                        input,
                        Float(1u << (14 + mantissaBits)))));

            // Rounding the dropped mantissa bits may carry into the exponent.
            var roundBias = IAdd(
                UInt((1u << (shift - 1)) - 1),
                BitwiseAnd(ShiftRightLogical(value, UInt((uint)shift)), UInt(1)));
            var rounded = IAdd(value, roundBias);
            var roundedExponent = BitwiseAnd(ShiftRightLogical(rounded, UInt(23)), UInt(0xFF));
            var normal = BitwiseOr(
                ShiftLeftLogical(
                    _module.AddInstruction(SpirvOp.ISub, _uintType, roundedExponent, UInt(112)),
                    UInt((uint)mantissaBits)),
                BitwiseAnd(ShiftRightLogical(rounded, UInt((uint)shift)), UInt(mantissaMask)));
            var overflow = _module.AddInstruction(
                SpirvOp.UGreaterThanEqual,
                _boolType,
                roundedExponent,
                UInt(143));
            var result = _module.AddInstruction(
                SpirvOp.Select,
                _uintType,
                overflow,
                UInt(31u << mantissaBits),
                normal);
            result = _module.AddInstruction(
                SpirvOp.Select,
                _uintType,
                _module.AddInstruction(SpirvOp.ULessThan, _boolType, exponent, UInt(113)),
                denormal,
                result);
            result = _module.AddInstruction(SpirvOp.Select, _uintType, positive, result, UInt(0));
            return _module.AddInstruction(
                SpirvOp.Select,
                _uintType,
                isNan,
                UInt((1u << (int)bitCount) - 1),
                result);
        }

        // A descriptor whose format field is INVALID is not bound.
        private uint IsDescriptorBound(uint descriptorWord3)
        {
            var descriptorFormat = BitwiseAnd(
                ShiftRightLogical(descriptorWord3, UInt(12)),
                UInt(0x7F));
            return _module.AddInstruction(SpirvOp.INotEqual, _boolType, descriptorFormat, UInt(0));
        }

        // A split (GCN) word 3 holds DATA_FORMAT << 3 | NUM_FORMAT in the format field: its DATA_FORMAT INVALID leaves it
        // unbound whatever the number format, as the GCN descriptor normalization reads it.
        private uint IsDescriptorBound(uint descriptorWord3, bool splitDescriptorFormat) =>
            splitDescriptorFormat
                ? _module.AddInstruction(SpirvOp.INotEqual, _boolType,
                    BitwiseAnd(ShiftRightLogical(descriptorWord3, UInt(15)), UInt(0xF)), UInt(0))
                : IsDescriptorBound(descriptorWord3);

        private (uint DataFormat, uint NumberFormat) DecodeGfx10BufferFormat(
            uint unifiedFormat)
        {
            // A specialized descriptor makes the format a translation-time constant.
            if (_module.TryGetConstantValue(unifiedFormat, out var knownFormat) && knownFormat < 128)
            {
                Gfx10UnifiedFormat.TryDecodeBuffer(knownFormat, out var knownDataFormat, out var knownNumberFormat);
                return (UInt(knownDataFormat), UInt(knownNumberFormat));
            }

            // The descriptor is loaded at execution time, so format decoding
            // must remain dynamic too. Generate one module-level lookup table
            // from the same authoritative decoder used by descriptor
            // evaluation rather than specializing the shader to the SRD seen
            // at compile time (compiled compute shaders may be reused with new
            // SRDs). A table also avoids emitting 77 compares at every format
            // load site, which matters in buffer-heavy compute kernels.
            if (_gfx10BufferFormatTable == 0)
            {
                const uint formatCount = 128;
                var entries = new uint[formatCount];
                for (uint format = 0; format < formatCount; format++)
                {
                    Gfx10UnifiedFormat.TryDecodeBuffer(
                        format,
                        out var decodedDataFormat,
                        out var decodedNumberFormat);
                    entries[format] = UInt(
                        decodedDataFormat | (decodedNumberFormat << 8));
                }

                var tableType = _module.TypeArray(_uintType, formatCount);
                var tablePointer = _module.TypePointer(
                    SpirvStorageClass.Private,
                    tableType);
                _gfx10BufferFormatTable = _module.AddGlobalVariable(
                    tablePointer,
                    SpirvStorageClass.Private,
                    _module.ConstantComposite(tableType, entries));
                _module.AddName(_gfx10BufferFormatTable, "gfx10BufferFormats");
                _interfaces.Add(_gfx10BufferFormatTable);
            }

            var entryPointer = _module.AddInstruction(
                SpirvOp.AccessChain,
                _privateUintPointer,
                _gfx10BufferFormatTable,
                unifiedFormat);
            var entry = Load(_uintType, entryPointer);
            return (
                BitwiseAnd(entry, UInt(0xFF)),
                BitwiseAnd(
                    ShiftRightLogical(entry, UInt(8)),
                    UInt(0xFF)));
        }

        // elementWords, when given, holds the dwords of this element already read, by their index from the element's first
        // dword. A known component at a dword offset takes its two dwords from there, so neighbouring components share
        // their reads: a 32_32_32_32 element reads 5 dwords instead of 8.
        private uint LoadGfx10BufferFormatComponent(
            int bindingIndex,
            uint elementAddress,
            uint dataFormat,
            uint numberFormat,
            int component,
            out uint componentInBounds,
            Dictionary<uint, uint>? elementWords = null)
        {
            var byteOffset = UInt(0);
            var bitOffset = UInt(0);
            var bitCount = UInt(0);

            void SetLayout(uint format, uint bytes, uint bits, uint count)
            {
                var matches = _module.AddInstruction(
                    SpirvOp.IEqual,
                    _boolType,
                    dataFormat,
                    UInt(format));
                byteOffset = _module.AddInstruction(
                    SpirvOp.Select,
                    _uintType,
                    matches,
                    UInt(bytes),
                    byteOffset);
                bitOffset = _module.AddInstruction(
                    SpirvOp.Select,
                    _uintType,
                    matches,
                    UInt(bits),
                    bitOffset);
                bitCount = _module.AddInstruction(
                    SpirvOp.Select,
                    _uintType,
                    matches,
                    UInt(count),
                    bitCount);
            }

            // The layout is selected at run time from the descriptor's data format.
            foreach (var layout in Gfx10UnifiedFormat.ComponentLayouts)
            {
                if (layout.Component == (uint)component)
                {
                    SetLayout(layout.DataFormat, layout.ByteOffset, layout.BitOffset, layout.BitCount);
                }
            }

            var knownLayout = _module.TryGetConstantValue(byteOffset, out var knownByteOffset) &
                _module.TryGetConstantValue(bitOffset, out var knownBitOffset) &
                _module.TryGetConstantValue(bitCount, out var knownBitCount);
            if (knownLayout && knownBitCount == 0)
            {
                // The format has no such component: it reads as zero (one for W), and nothing is loaded.
                componentInBounds = _module.ConstantBool(true);
                return component == 3 ? Gfx10FormatOne(numberFormat) : UInt(0);
            }

            uint packed;
            if (elementWords is not null && knownLayout && (knownByteOffset & 3) == 0)
            {
                // The component's bytes start in the element's dword knownByteOffset / 4 and end in that dword or the
                // next, as the element's own byte offset carries; those are the dwords whose bounds it needs. A field in
                // one byte never reaches the next dword. Dword i is the one (elementAddress + 4 * i) >> 2 names in 32 bits,
                // so the index wraps at 2^30.
                var elementDword = ShiftRightLogical(elementAddress, UInt(2));
                uint ElementDword(uint index) => index == 0 ? elementDword : BitwiseAnd(IAdd(elementDword, UInt(index)), UInt(0x3FFF_FFFF));
                uint ElementWord(uint index)
                {
                    if (!elementWords.TryGetValue(index, out var word))
                    {
                        word = LoadBufferWord(bindingIndex, ElementDword(index));
                        elementWords[index] = word;
                    }

                    return word;
                }

                var first = knownByteOffset / 4;
                var lastByte = (knownBitOffset + knownBitCount + 7) / 8 - 1;
                var firstInRange = IsBufferWordInRange(bindingIndex, ElementDword(first));
                if (lastByte == 0)
                {
                    packed = ShiftRightLogical(ElementWord(first), ShiftLeftLogical(BitwiseAnd(elementAddress, UInt(3)), UInt(3)));
                    componentInBounds = firstInRange;
                }
                else
                {
                    packed = SpliceUnalignedWord(elementAddress, ElementWord(first), ElementWord(first + 1));
                    var endsInNext = _module.AddInstruction(SpirvOp.UGreaterThan, _boolType,
                        IAdd(BitwiseAnd(elementAddress, UInt(3)), UInt(lastByte)), UInt(3));
                    componentInBounds = LogicalAnd(firstInRange, _module.AddInstruction(SpirvOp.Select, _boolType, endsInNext,
                        IsBufferWordInRange(bindingIndex, ElementDword(first + 1)), firstInRange));
                }
            }
            else
            {
                packed = LoadUnalignedBufferWord(
                    bindingIndex,
                    IAdd(elementAddress, byteOffset));
                var componentBytes = ShiftRightLogical(IAdd(IAdd(bitOffset, bitCount), UInt(7)), UInt(3));
                componentInBounds = _module.AddInstruction(
                    SpirvOp.LogicalOr, _boolType,
                    _module.AddInstruction(SpirvOp.IEqual, _boolType, bitCount, UInt(0)),
                    IsBufferElementInRange(bindingIndex, IAdd(elementAddress, byteOffset),
                        _module.AddInstruction(SpirvOp.ISub, _uintType, componentBytes, UInt(1))));
            }

            var raw = _module.AddInstruction(
                SpirvOp.BitFieldUExtract,
                _uintType,
                packed,
                bitOffset,
                bitCount);
            var converted = ConvertGfx10BufferComponent(
                raw,
                bitCount,
                numberFormat,
                dataFormat);
            var valid = _module.AddInstruction(
                SpirvOp.INotEqual,
                _boolType,
                bitCount,
                UInt(0));
            return _module.AddInstruction(
                SpirvOp.Select,
                _uintType,
                valid,
                converted,
                component == 3 ? Gfx10FormatOne(numberFormat) : UInt(0));
        }

        private uint ConvertGfx10BufferComponent(
            uint raw,
            uint bitCount,
            uint numberFormat,
            uint dataFormat)
        {
            var widthIs32 = _module.AddInstruction(
                SpirvOp.IEqual,
                _boolType,
                bitCount,
                UInt(32));
            var lowMask = _module.AddInstruction(
                SpirvOp.ISub,
                _uintType,
                ShiftLeftLogical(UInt(1), bitCount),
                UInt(1));
            lowMask = _module.AddInstruction(
                SpirvOp.Select,
                _uintType,
                widthIs32,
                UInt(uint.MaxValue),
                lowMask);

            var signedRaw = _module.AddInstruction(
                SpirvOp.BitFieldSExtract,
                _intType,
                Bitcast(_intType, raw),
                UInt(0),
                bitCount);
            var signedBits = Bitcast(_uintType, signedRaw);
            var unsignedFloat = _module.AddInstruction(
                SpirvOp.ConvertUToF,
                _floatType,
                raw);
            var signedFloat = _module.AddInstruction(
                SpirvOp.ConvertSToF,
                _floatType,
                signedRaw);

            var mayNormalize = !_module.TryGetConstantValue(numberFormat, out var knownFormat) || knownFormat <= 1;
            var normalized = raw;
            if (mayNormalize)
            {
                var signed = Equal(numberFormat, 1);
                var negative = _module.AddInstruction(SpirvOp.LogicalAnd, _boolType, signed,
                    IsNotZero(BitwiseAnd(signedBits, UInt(0x80000000))));
                var magnitude = SelectU(negative, Ext(38, _uintType, ISubU(UInt(0), signedBits),
                    ShiftRightLogical(lowMask, UInt(1))), raw);
                var width = SelectU(signed, ISubU(bitCount, UInt(1)), bitCount);
                normalized = BitwiseOr(SpirvNormalized.DecodeMagnitude(_module, _glsl, magnitude, width), SelectU(negative, UInt(0x80000000), UInt(0)));
            }
            var uscaled = Bitcast(_uintType, unsignedFloat);
            var sscaled = Bitcast(_uintType, signedFloat);

            var unpackedHalf = Ext(62, _vec2Type, BitwiseAnd(raw, UInt(0xFFFF)));
            var half = Bitcast(
                _uintType,
                _module.AddInstruction(
                    SpirvOp.CompositeExtract,
                    _floatType,
                    unpackedHalf,
                    0));
            var floating = _module.AddInstruction(
                SpirvOp.Select,
                _uintType,
                _module.AddInstruction(
                    SpirvOp.IEqual,
                    _boolType,
                    bitCount,
                    UInt(16)),
                half,
                raw);

            // DATA_FORMAT 10_11_11 and 11_11_10 use unsigned mini-floats
            // when NUM_FORMAT is FLOAT, not ordinary integer bit patterns.
            var isPackedFloat = _module.AddInstruction(
                SpirvOp.LogicalOr,
                _boolType,
                _module.AddInstruction(
                    SpirvOp.IEqual,
                    _boolType,
                    dataFormat,
                    UInt(6)),
                _module.AddInstruction(
                    SpirvOp.IEqual,
                    _boolType,
                    dataFormat,
                    UInt(7)));
            floating = _module.AddInstruction(
                SpirvOp.Select,
                _uintType,
                isPackedFloat,
                DecodeUnsignedMiniFloat(raw, bitCount),
                floating);

            var result = raw;
            result = SelectU(UCmp(SpirvOp.ULessThanEqual, numberFormat, UInt(1)), normalized, result);
            result = SelectUInt(numberFormat, 2, uscaled, result);
            result = SelectUInt(numberFormat, 3, sscaled, result);
            result = SelectUInt(numberFormat, 4, raw, result);
            result = SelectUInt(numberFormat, 5, signedBits, result);
            result = SelectUInt(numberFormat, 7, floating, result);
            return result;
        }

        private uint DecodeUnsignedMiniFloat(uint raw, uint bitCount)
        {
            var mantissaBits = _module.AddInstruction(
                SpirvOp.ISub,
                _uintType,
                bitCount,
                UInt(5));
            var mantissaMask = _module.AddInstruction(
                SpirvOp.ISub,
                _uintType,
                ShiftLeftLogical(UInt(1), mantissaBits),
                UInt(1));
            var mantissa = BitwiseAnd(raw, mantissaMask);
            var exponent = BitwiseAnd(
                ShiftRightLogical(raw, mantissaBits),
                UInt(0x1F));
            var mantissaShift = _module.AddInstruction(
                SpirvOp.ISub,
                _uintType,
                UInt(23),
                mantissaBits);
            var normalBits = BitwiseOr(
                ShiftLeftLogical(IAdd(exponent, UInt(112)), UInt(23)),
                ShiftLeftLogical(mantissa, mantissaShift));
            var subnormal = Bitcast(
                _uintType,
                _module.AddInstruction(
                    SpirvOp.FMul,
                    _floatType,
                    _module.AddInstruction(
                        SpirvOp.ConvertUToF,
                        _floatType,
                        mantissa),
                    _module.AddInstruction(
                        SpirvOp.Select,
                        _floatType,
                        _module.AddInstruction(
                            SpirvOp.IEqual,
                            _boolType,
                            mantissaBits,
                            UInt(6)),
                        Float(1f / 1_048_576f), // 2^-20 for 11-bit UFLOAT
                        Float(1f / 524_288f)))); // 2^-19 for 10-bit UFLOAT
            var special = BitwiseOr(
                UInt(0x7F800000),
                ShiftLeftLogical(mantissa, mantissaShift));
            var result = _module.AddInstruction(
                SpirvOp.Select,
                _uintType,
                _module.AddInstruction(
                    SpirvOp.IEqual,
                    _boolType,
                    exponent,
                    UInt(0)),
                subnormal,
                normalBits);
            return _module.AddInstruction(
                SpirvOp.Select,
                _uintType,
                _module.AddInstruction(
                    SpirvOp.IEqual,
                    _boolType,
                    exponent,
                    UInt(31)),
                special,
                result);
        }

        private uint Gfx10FormatOne(uint numberFormat)
        {
            var isUint = _module.AddInstruction(
                SpirvOp.IEqual,
                _boolType,
                numberFormat,
                UInt(4));
            var isSint = _module.AddInstruction(
                SpirvOp.IEqual,
                _boolType,
                numberFormat,
                UInt(5));
            return _module.AddInstruction(
                SpirvOp.Select,
                _uintType,
                _module.AddInstruction(
                    SpirvOp.LogicalOr,
                    _boolType,
                    isUint,
                    isSint),
                UInt(1),
                UInt(0x3F800000));
        }

        private uint SelectUInt(
            uint selector,
            uint expected,
            uint whenTrue,
            uint whenFalse) =>
            _module.AddInstruction(
                SpirvOp.Select,
                _uintType,
                _module.AddInstruction(
                    SpirvOp.IEqual,
                    _boolType,
                    selector,
                    UInt(expected)),
                whenTrue,
                whenFalse);

        private uint LoadUnalignedBufferWord(int bindingIndex, uint byteAddress, uint byteCount = sizeof(uint))
        {
            var dwordAddress = ShiftRightLogical(byteAddress, UInt(2));
            var low = LoadBufferWord(bindingIndex, dwordAddress);
            if (byteCount == 1)
            {
                return ShiftRightLogical(low, ShiftLeftLogical(BitwiseAnd(byteAddress, UInt(3)), UInt(3)));
            }

            return SpliceUnalignedWord(byteAddress, low, LoadBufferWord(bindingIndex, IAdd(dwordAddress, UInt(1))));
        }

        private uint SpliceUnalignedWord(uint byteAddress, uint low, uint high)
        {
            var bitOffset = ShiftLeftLogical(BitwiseAnd(byteAddress, UInt(3)), UInt(3));
            var spliced = BitwiseOr(
                ShiftRightLogical(low, bitOffset),
                ShiftLeftLogical(high, _module.AddInstruction(SpirvOp.ISub, _uintType, UInt(32), bitOffset)));
            return _module.AddInstruction(
                SpirvOp.Select,
                _uintType,
                _module.AddInstruction(SpirvOp.IEqual, _boolType, bitOffset, UInt(0)),
                low,
                spliced);
        }

        private uint LoadSubdwordBufferValue(
            int bindingIndex,
            uint byteAddress,
            uint previous,
            uint byteCount,
            bool signExtend,
            bool d16,
            bool d16High)
        {
            var width = byteCount * 8;
            var raw = BitwiseAnd(
                LoadUnalignedBufferWord(bindingIndex, byteAddress, byteCount),
                UInt(byteCount == 1 ? 0xFFu : 0xFFFFu));
            if (signExtend)
            {
                raw = Bitcast(
                    _uintType,
                    _module.AddInstruction(
                        SpirvOp.BitFieldSExtract,
                        _intType,
                        Bitcast(_intType, raw),
                        UInt(0),
                        UInt(width)));
            }

            if (!d16)
            {
                return raw;
            }

            var half = BitwiseAnd(raw, UInt(0xFFFF));
            return d16High
                ? BitwiseOr(
                    BitwiseAnd(previous, UInt(0x0000_FFFF)),
                    ShiftLeftLogical(half, UInt(16)))
                : BitwiseOr(
                    BitwiseAnd(previous, UInt(0xFFFF_0000)),
                    half);
        }

        // A byte or short store merges into its dword atomically, so neighbouring
        // sub-word stores from other invocations keep their bytes.
        private void StoreBufferBytes(
            int bindingIndex,
            uint byteAddress,
            uint value,
            uint byteCount,
            uint sourceShift)
        {
            if (sourceShift != 0)
            {
                value = ShiftRightLogical(value, UInt(sourceShift));
            }

            StoreBufferElementBits(
                bindingIndex,
                byteAddress,
                [(value, byteCount == 1 ? 0xFFu : 0xFFFFu)]);
        }

        // Stores an element of up to four dwords at any byte alignment. Each touched
        // dword keeps the bits outside the element's mask.
        private void StoreBufferElementBits(
            int bindingIndex,
            uint byteAddress,
            IReadOnlyList<(uint Value, uint Mask)> element)
        {
            var alignment = BitwiseAnd(byteAddress, UInt(3));
            var shift = ShiftLeftLogical(alignment, UInt(3));
            var aligned = _module.AddInstruction(SpirvOp.IEqual, _boolType, alignment, UInt(0));
            var carryShift = _module.AddInstruction(SpirvOp.ISub, _uintType, UInt(32), shift);
            var firstDword = ShiftRightLogical(byteAddress, UInt(2));
            for (var index = 0; index <= element.Count; index++)
            {
                var value = UInt(0);
                var mask = UInt(0);
                if (index < element.Count)
                {
                    var (elementValue, elementMask) = element[index];
                    value = ShiftLeftLogical(BitwiseAnd(elementValue, UInt(elementMask)), shift);
                    mask = ShiftLeftLogical(UInt(elementMask), shift);
                }

                if (index > 0)
                {
                    // An unaligned element carries its high bits into the next dword.
                    var (previousValue, previousMask) = element[index - 1];
                    value = BitwiseOr(
                        value,
                        _module.AddInstruction(
                            SpirvOp.Select,
                            _uintType,
                            aligned,
                            UInt(0),
                            ShiftRightLogical(BitwiseAnd(previousValue, UInt(previousMask)), carryShift)));
                    mask = BitwiseOr(
                        mask,
                        _module.AddInstruction(
                            SpirvOp.Select,
                            _uintType,
                            aligned,
                            UInt(0),
                            ShiftRightLogical(UInt(previousMask), carryShift)));
                }

                StoreBufferMaskedWord(
                    bindingIndex,
                    index == 0 ? firstDword : IAdd(firstDword, UInt((uint)index)),
                    value,
                    mask);
            }
        }

        private readonly Dictionary<int, uint> _maskedStoreFunctions = [];

        // Runtime formats and unaligned elements can touch the same binding from many branches.
        // Share its bounds check and atomic retry loop across those call sites.
        private void StoreBufferMaskedWord(int bindingIndex, uint dwordAddress, uint value, uint mask)
        {
            if (_module.TryGetConstantValue(mask, out _))
            {
                EmitBufferMaskedWord(bindingIndex, dwordAddress, value, mask);
                return;
            }

            if (!_maskedStoreFunctions.TryGetValue(bindingIndex, out var function))
            {
                function = _module.AllocateId();
                _maskedStoreFunctions.Add(bindingIndex, function);
            }

            _module.AddInstruction(SpirvOp.FunctionCall, _voidType, function, dwordAddress, value, mask);
        }

        private void EmitMaskedStoreFunctions()
        {
            foreach (var (binding, function) in _maskedStoreFunctions)
            {
                // The driver may inline it (see EmitBoundFormatLoadFunctions).
                _module.BeginFunction(_voidType, _module.TypeFunction(_voidType, _uintType, _uintType, _uintType), 0, function);
                _module.AddName(function, $"storeMaskedWord{binding}");
                var address = _module.AddFunctionParameter(_uintType);
                var value = _module.AddFunctionParameter(_uintType);
                var mask = _module.AddFunctionParameter(_uintType);
                _module.AddLabel();
                EmitBufferMaskedWord(binding, address, value, mask);
                _module.AddStatement(SpirvOp.Return);
                _module.EndFunction();
            }
        }

        // Writes the masked bits of one dword: a plain store for a full mask, else an
        // atomic read-modify-write that keeps the other bits.
        private void EmitBufferMaskedWord(int bindingIndex, uint dwordAddress, uint value, uint mask)
        {
            var touched = _module.AddInstruction(
                SpirvOp.LogicalAnd,
                _boolType,
                _module.AddInstruction(SpirvOp.INotEqual, _boolType, mask, UInt(0)),
                IsBufferWordInRange(bindingIndex, dwordAddress));
            EmitConditional(touched, () =>
            {
                var pointer = BufferWordPointer(bindingIndex, dwordAddress);
                var full = _module.AddInstruction(SpirvOp.IEqual, _boolType, mask, UInt(uint.MaxValue));
                EmitConditional(
                    full,
                    () => Store(pointer, value),
                    () => EmitMaskedWordExchange(pointer, value, mask));
            });
        }

        // The masked bits of one word, kept with the other lanes' bits by a compare-exchange loop that retries until its
        // exchange succeeds: a store that stopped early would lose its bytes (EmitAtomicWordUpdate). A fragment helper
        // invocation stores nothing, and its atomics have no effect and return undefined values, so its exchange might
        // never succeed: helpers skip the loop, on the buffer and the device-address paths alike.
        private void EmitMaskedWordExchange(uint pointer, uint value, uint mask)
        {
            void Exchange() => EmitAtomicWordUpdate(pointer, observed => BitwiseOr(
                BitwiseAnd(observed, _module.AddInstruction(SpirvOp.Not, _uintType, mask)), value));
            if (_stage == Gen5SpirvStage.Pixel)
                EmitConditional(LogicalNot(Load(_boolType, HelperInvocationInput())), Exchange);
            else
                Exchange();
        }

        // Compare-exchange loop: the merge runs on the observed word until the
        // exchange succeeds. Returns the observed (pre-exchange) word at the
        // point the loop exits, which is a valid use here because it is
        // defined by the OpPhi in `header`, and `header` dominates `mergeLabel`.
        // It ends without a bound: a failed exchange returns the word as another writer left it, which becomes the next
        // comparand, so a lane fails again only after another write to the word succeeded in between. Among the lanes that
        // contend for a word one succeeds in each round, and every guest loop that keeps writing it is bounded
        // (_maxDispatcherSteps), so the retries are too.
        private uint EmitAtomicWordUpdate(uint pointer, Func<uint, uint> merge, uint scope = 1)
        {
            var preheader = _module.AllocateId();
            var header = _module.AllocateId();
            var continueLabel = _module.AllocateId();
            var mergeLabel = _module.AllocateId();
            var exchanged = _module.AllocateId();
            _module.AddStatement(SpirvOp.Branch, preheader);
            _module.AddLabel(preheader);
            var initial = _module.AddInstruction(SpirvOp.AtomicLoad, _uintType, pointer, UInt(scope), UInt(0));
            _module.AddStatement(SpirvOp.Branch, header);
            _module.AddLabel(header);
            var observed = _module.AddInstruction(
                SpirvOp.Phi,
                _uintType,
                initial,
                preheader,
                exchanged,
                continueLabel);
            var next = merge(observed);
            // The phi above names this result before it is emitted.
            _module.AddStatement(
                SpirvOp.AtomicCompareExchange,
                _uintType,
                exchanged,
                pointer,
                UInt(scope),
                UInt(0),
                UInt(0),
                next,
                observed);
            var success = _module.AddInstruction(SpirvOp.IEqual, _boolType, exchanged, observed);
            _module.AddStatement(SpirvOp.LoopMerge, mergeLabel, continueLabel, 0);
            _module.AddStatement(SpirvOp.BranchConditional, success, mergeLabel, continueLabel);
            _module.AddLabel(continueLabel);
            _module.AddStatement(SpirvOp.Branch, header);
            _module.AddLabel(mergeLabel);
            return observed;
        }

        private static bool TryGetSubdwordLoadInfo(
            string opcode,
            out uint byteCount,
            out bool signExtend,
            out bool d16,
            out bool d16High)
        {
            byteCount = opcode.Contains("byte", StringComparison.OrdinalIgnoreCase) ? 1u : 2u;
            signExtend = opcode.Contains("Sbyte", StringComparison.Ordinal) ||
                opcode.Contains("Sshort", StringComparison.Ordinal);
            d16 = opcode.Contains("D16", StringComparison.Ordinal);
            d16High = opcode.EndsWith("D16Hi", StringComparison.Ordinal);
            return opcode.Contains("LoadUbyte", StringComparison.Ordinal) ||
                opcode.Contains("LoadSbyte", StringComparison.Ordinal) ||
                opcode.Contains("LoadUshort", StringComparison.Ordinal) ||
                opcode.Contains("LoadSshort", StringComparison.Ordinal) ||
                opcode.Contains("LoadShortD16", StringComparison.Ordinal);
        }

        private static bool TryGetSubdwordStoreInfo(
            string opcode,
            out uint byteCount,
            out uint sourceShift)
        {
            byteCount = opcode.Contains("StoreByte", StringComparison.Ordinal) ? 1u : 2u;
            sourceShift = opcode.EndsWith("D16Hi", StringComparison.Ordinal) ? 16u : 0u;
            return opcode.Contains("StoreByte", StringComparison.Ordinal) ||
                opcode.Contains("StoreShort", StringComparison.Ordinal);
        }

        private static bool IsFormatBufferLoad(string opcode) =>
            opcode.StartsWith("BufferLoadFormat", StringComparison.Ordinal) ||
            opcode.StartsWith("TBufferLoadFormat", StringComparison.Ordinal);

        private static bool UsesSampler(string opcode) =>
            opcode.StartsWith("ImageSample", StringComparison.Ordinal) ||
            opcode.StartsWith("ImageGather", StringComparison.Ordinal) ||
            opcode == "ImageGetLod";

        private bool TryEmitVertexInputFetch(
            Gen5BufferMemoryControl control,
            SpirvVertexInput input,
            out string error)
        {
            error = string.Empty;
            if (control.DwordCount == 0)
            {
                error =
                    $"invalid vertex input fetch components={control.DwordCount}";
                return false;
            }

            var loaded = Load(input.Type, input.Variable);
            for (uint component = 0; component < control.DwordCount; component++)
            {
                uint raw;
                var selector = (input.DestinationSelect >> (int)(component * 3)) & 0x7u;
                if (selector == 0)
                {
                    raw = UInt(0);
                }
                else if (selector == 1)
                {
                    raw = UInt(input.NumberFormat is 4u or 5u ? 1u : 0x3F80_0000u);
                }
                else if (selector is >= 4u and <= 7u)
                {
                    var sourceComponent = selector - 4u;
                    if (sourceComponent >= input.ComponentCount)
                    {
                        error =
                            $"vertex input destination selector exceeds source components: selector={selector} components={input.ComponentCount}";
                        return false;
                    }

                    var value = input.ComponentCount == 1
                        ? loaded
                        : _module.AddInstruction(
                            SpirvOp.CompositeExtract,
                            input.ComponentType,
                            loaded,
                            sourceComponent);
                    raw = input.ComponentKind == VertexInputComponentKind.Uint
                        ? value
                        : Bitcast(_uintType, value);
                }
                else
                {
                    error = $"unsupported vertex input destination selector={selector}";
                    return false;
                }

                StoreV(control.VectorData + component, raw);
            }

            return true;
        }

        private bool TryEmitImage(
            Gen5ShaderInstruction instruction,
            Gen5ImageControl image,
            out string error)
        {
            error = string.Empty;
            SpirvImageResource resource;
            uint imageObject;
            uint dstSelect;
            uint mipLevel;
            {
                if (_request.Memory.TryGetIndex(instruction.Pc, 0, out var compareMemory) &&
                    _request.Memory[compareMemory].Resource is var view && view < _request.Resources.Info.Images.Count &&
                    _request.Resources.Info.Images[(int)view].ColorCompareView is var color && color >= 0)
                {
                    var mask = LoadShaderDataDwordAtEntry(_request.Bindings.CompareImagesDword + view / 32);
                    var useColor = _module.AddInstruction(SpirvOp.INotEqual, _boolType, BitwiseAnd(mask, UInt(1u << (int)(view % 32))), UInt(0));
                    var success = true;
                    var failure = string.Empty;
                    void SampleView(int selected)
                    {
                        if (!success) return;
                        success = TryResolveLayoutImage(instruction, image, out var binding, out var sampled, out var swizzle, out failure, compareView: selected) &&
                            EmitImageOperation(instruction, image, binding, sampled, swizzle, UInt(0), out failure);
                    }
                    EmitConditional(useColor, () => SampleView(color), () => SampleView((int)view));
                    error = failure;
                    return success;
                }
                if (TryGetImageElementCases(instruction, image, out var selector, out var elements, out var uniformStorageIndex, out error))
                {
                    // A run of compatible candidates uses one indexed image operation.
                    var emitted = true;
                    var caseError = string.Empty;
                    for (var first = 0; first < elements.Count && emitted;)
                    {
                        var count = ImageCandidateRun(elements, first, uniformStorageIndex);
                        var offset = count == 1 || first == 0 ? selector
                            : _module.AddInstruction(SpirvOp.ISub, _uintType, selector, UInt((uint)first));
                        void EmitCase()
                        {
                            uint element = 0;
                            var nonUniform = false;
                            if (count > 1)
                            {
                                // A storage key the whole workgroup shares needs only dynamic indexing; any other key is NonUniform.
                                var storage = _request.Resources.Info.Images[(int)elements[first].Resource].ResourceClass == ImageResourceClass.Storage;
                                nonUniform = !storage || !uniformStorageIndex;
                                if (nonUniform) _module.AddCapability(SpirvCapability.ShaderNonUniform);
                                _module.AddCapability(storage
                                    ? nonUniform ? SpirvCapability.StorageImageArrayNonUniformIndexing : SpirvCapability.StorageImageArrayDynamicIndexing
                                    : SpirvCapability.SampledImageArrayNonUniformIndexing);
                                element = ImageCandidateElement(elements, first, count, offset);
                            }
                            if (!TryResolveLayoutImage(instruction, image, out var binding, out var sampled, out var swizzle,
                                    out caseError, elements[first], dynamicElement: element, nonUniformElement: nonUniform))
                            {
                                emitted = false;
                                return;
                            }
                            var mip = Gen5ShaderTranslator.IsImageLoadMipOperation(instruction.Opcode) && !binding.IsStorage
                                ? LoadImageIntegerAddress(image, (int)ImageCoordinateComponentCount(binding))
                                : UInt(0);
                            emitted = EmitImageOperation(instruction, image, binding, sampled, swizzle, mip, out caseError);
                        }

                        // The indirect lookup clamps a missing or invalid index to zero. Storage mip
                        // selectors are unchecked and must still match a case even for a singleton.
                        if (count > 1 && count == elements.Count) EmitCase();
                        else if (count == 1) EmitConditional(_module.AddInstruction(SpirvOp.IEqual, _boolType, selector, UInt((uint)first)), EmitCase);
                        else EmitConditional(_module.AddInstruction(SpirvOp.ULessThan, _boolType, offset, UInt((uint)count)), EmitCase);
                        first += count;
                    }

                    error = caseError;
                    return emitted;
                }

                if (error.Length != 0)
                {
                    return false;
                }

                if (IsHeapLoad(instruction, out var heapLoad))
                {
                    return TryEmitHeapLoad(instruction, image, heapLoad, out error);
                }

                if (IsHeapVolumeRead(instruction, out var heapVolume, out var volumeType))
                {
                    return TryEmitHeapVolumeRead(instruction, image, heapVolume, volumeType, out error);
                }

                if (!TryResolveLayoutImage(instruction, image, out resource, out imageObject, out dstSelect, out error))
                {
                    return false;
                }

                // A sampled mip load reads its level from the address operand after the coordinates.
                mipLevel = Gen5ShaderTranslator.IsImageLoadMipOperation(instruction.Opcode)
                    ? LoadImageIntegerAddress(image, (int)ImageCoordinateComponentCount(resource))
                    : UInt(0);
            }

            return EmitImageOperation(instruction, image, resource, imageObject, dstSelect, mipLevel, out error);
        }

        // A heap record can hold an integer texture, which shaders read with loads and size queries: the instruction is the
        // same whatever the format, and its result is the texel's bits. A load of a class with integer forms reads the
        // record through the declaration of the element's numeric class.
        private bool IsHeapLoad(Gen5ShaderInstruction instruction, out HeapRecordUse heapImage)
        {
            heapImage = default;
            if ((!Gen5ShaderTranslator.IsImageLoadOperation(instruction.Opcode) && instruction.Opcode != "ImageGetResinfo") ||
                !_request.Memory.TryGetIndex(instruction.Pc, 0, out var memoryIndex) ||
                !_request.HeapImageByMemoryIndex.TryGetValue(memoryIndex, out heapImage))
            {
                return false;
            }

            var entry = _request.Memory[memoryIndex];
            var info = _request.Resources.Info;
            return entry.Resource < (uint)info.Images.Count &&
                ImageDescriptorBinding.ForImage(info.Images[(int)entry.Resource]) is { } kind &&
                BindlessHeap.HoldsIntegers(BindlessHeap.ImageSlot(kind));
        }

        private bool TryEmitHeapLoad(Gen5ShaderInstruction instruction, Gen5ImageControl image, HeapRecordUse heapImage, out string error)
        {
            var elementClass = HeapElementClass(HeapRecordIndex(heapImage));
            var emitted = true;
            var branchError = string.Empty;
            foreach (var numericClass in new[] { ImageNumericClass.Float, ImageNumericClass.Uint, ImageNumericClass.Sint })
            {
                if (!emitted)
                {
                    break;
                }

                EmitConditional(_module.AddInstruction(SpirvOp.IEqual, _boolType, elementClass, UInt(BindlessHeap.ClassCode(numericClass))), () =>
                {
                    if (numericClass == ImageNumericClass.Float && IsHeapVolumeRead(instruction, out var heapVolume, out var volumeType))
                    {
                        emitted = TryEmitHeapVolumeRead(instruction, image, heapVolume, volumeType, out branchError);
                        return;
                    }

                    emitted = TryResolveLayoutImage(instruction, image, out var resource, out var imageObject, out var dstSelect, out branchError,
                            heapNumericClass: numericClass) &&
                        EmitImageOperation(instruction, image, resource, imageObject, dstSelect,
                            HeapReadMipLevel(instruction, image, resource), out branchError);
                });
            }

            error = branchError;
            return emitted;
        }

        // A heap record a 3D read picks can hold a 2D texture, whose 3D element stays null; the hardware then takes the
        // third coordinate as the array layer. Reads that place their operands alike in both shapes (no gradients) try
        // the 3D element and, when it is null, the record's 2D-array element.
        private bool IsHeapVolumeRead(Gen5ShaderInstruction instruction, out HeapRecordUse heapImage, out uint volumeType)
        {
            heapImage = default;
            volumeType = 0;
            var opcode = instruction.Opcode;
            var sameOperands = Gen5ShaderTranslator.IsImageLoadOperation(opcode) || opcode.StartsWith("ImageGather4", StringComparison.Ordinal) ||
                (opcode.StartsWith("ImageSample", StringComparison.Ordinal) && !opcode.Contains("SampleD", StringComparison.Ordinal) &&
                 !opcode.Contains("SampleCD", StringComparison.Ordinal) && !opcode.Contains("SampleCd", StringComparison.Ordinal) &&
                 !opcode.Contains("SampleCCd", StringComparison.Ordinal));
            if (!sameOperands || !_request.Memory.TryGetIndex(instruction.Pc, 0, out var memoryIndex) ||
                !_request.HeapImageByMemoryIndex.TryGetValue(memoryIndex, out heapImage))
            {
                return false;
            }

            var entry = _request.Memory[memoryIndex];
            var info = _request.Resources.Info;
            if (entry.Resource >= (uint)info.Images.Count ||
                ImageDescriptorBinding.ForImage(info.Images[(int)entry.Resource]) is not { } kind ||
                BindlessHeap.ImageSlot(kind) != BindlessHeap.VolumeSlot || !_imageClasses.TryGetValue(kind, out var volumeClass))
            {
                return false;
            }

            volumeType = volumeClass.ImageType;
            return true;
        }

        private bool TryEmitHeapVolumeRead(Gen5ShaderInstruction instruction, Gen5ImageControl image, HeapRecordUse heapImage,
            uint volumeType, out string error)
        {
            // A null descriptor reports a zero size. Each branch builds its sampled image in the block that samples it, so the
            // query loads the 3D element on its own. The size of level 0 is queried instead of the level count: NVIDIA's
            // compiler crashes in vkCreateComputePipelines on a level query of a 3D image read from the heap.
            _module.AddCapability(SpirvCapability.ImageQuery);
            var (_, volumeImage) = LoadHeapElement(BindlessHeap.VolumeSlot, volumeType, HeapImageIndex(heapImage, BindlessHeap.VolumeSlot));
            var size = _module.AddInstruction(SpirvOp.ImageQuerySizeLod, ImageIntegerCoordinateType(3), volumeImage, UInt(0));
            _module.AddDecoration(size, SpirvDecoration.NonUniform);
            var width = _module.AddInstruction(SpirvOp.CompositeExtract, _intType, size, 0);
            var isVolume = _module.AddInstruction(SpirvOp.INotEqual, _boolType, Bitcast(_uintType, width), UInt(0));
            var emitted = true;
            var branchError = string.Empty;
            EmitConditional(isVolume, () =>
                emitted = TryResolveLayoutImage(instruction, image, out var volume, out var volumeObject, out var volumeSelect, out branchError) &&
                    EmitImageOperation(instruction, image, volume, volumeObject, volumeSelect,
                        HeapReadMipLevel(instruction, image, volume), out branchError));
            if (!emitted)
            {
                error = branchError;
                return false;
            }

            EmitConditional(_module.AddInstruction(SpirvOp.LogicalNot, _boolType, isVolume), () =>
                emitted = TryResolveLayoutImage(instruction, image, out var layers, out var layersObject, out var layersSelect, out branchError,
                    heapVolumeLayers: true) &&
                    EmitImageOperation(instruction, image, layers, layersObject, layersSelect,
                        HeapReadMipLevel(instruction, image, layers), out branchError));
            error = branchError;
            return emitted;
        }

        private uint HeapReadMipLevel(Gen5ShaderInstruction instruction, Gen5ImageControl image, SpirvImageResource resource) =>
            Gen5ShaderTranslator.IsImageLoadMipOperation(instruction.Opcode)
                ? LoadImageIntegerAddress(image, (int)ImageCoordinateComponentCount(resource))
                : UInt(0);

        // One image operation over a resolved image object; its results are register writes.
        private bool EmitImageOperation(
            Gen5ShaderInstruction instruction,
            Gen5ImageControl image,
            SpirvImageResource resource,
            uint imageObject,
            uint dstSelect,
            uint mipLevel,
            out string error)
        {
            error = string.Empty;
            // A 32_32 texel that a 64-bit atomic uses is bound through an R64 view; a store to the same image writes its
            // two dwords, the low one first.
            if (resource.ComponentKind == ImageComponentKind.Uint64 &&
                !instruction.Opcode.StartsWith("ImageAtomic", StringComparison.Ordinal))
            {
                if (!resource.IsStorage || image.D16 || instruction.Opcode is not ("ImageStore" or "ImageStoreMip"))
                {
                    error = $"{instruction.Opcode} addresses an image that only 64-bit atomics use";
                    return false;
                }

                if (!_request.SupportsImageInt64Atomics)
                {
                    error = "64-bit images need the device feature shaderImageInt64Atomics";
                    return false;
                }
            }

            if (instruction.Opcode == "ImageGetResinfo")
            {
                var sizeComponentCount = ImageCoordinateComponentCount(resource);
                var queryImage = imageObject;
                var size = _module.AddInstruction(
                    resource.IsStorage || resource.Multisampled
                        ? SpirvOp.ImageQuerySize
                        : SpirvOp.ImageQuerySizeLod,
                    ImageIntegerCoordinateType(sizeComponentCount),
                    resource.IsStorage || resource.Multisampled
                        ? [queryImage]
                        : [queryImage, LoadImageIntegerAddress(image, 0)]);
                // NVIDIA's compiler crashes on an unused level query of a 3D image.
                var levels = (image.Dmask & 0x8u) != 0 && !resource.IsStorage && !resource.Multisampled
                    ? _module.AddInstruction(
                        SpirvOp.ImageQueryLevels,
                        _uintType,
                        queryImage)
                    : UInt(1);
                uint outputIndex = 0;
                for (uint component = 0; component < 4; component++)
                {
                    if ((image.Dmask & (1u << (int)component)) == 0)
                    {
                        continue;
                    }

                    uint value;
                    if (component < sizeComponentCount)
                    {
                        var signedValue = sizeComponentCount == 1
                            ? size
                            : _module.AddInstruction(
                                SpirvOp.CompositeExtract,
                                _intType,
                                size,
                                component);
                        value = Bitcast(_uintType, signedValue);
                    }
                    else if (component == 3)
                    {
                        value = levels;
                    }
                    else
                    {
                        value = UInt(0);
                    }

                    StoreV(image.VectorData + outputIndex++, value);
                }

                return true;
            }

            if (instruction.Opcode == "ImageGetLod")
            {
                var coordinateComponentCount = ImageSpatialComponentCount(resource);
                var coordinates = BuildFloatCoordinates(
                    image,
                    0,
                    coordinateComponentCount,
                    resource.Cube);
                var queried = _module.AddInstruction(
                    SpirvOp.ImageQueryLod,
                    _vec2Type,
                    imageObject,
                    coordinates);
                uint outputIndex = 0;
                var mask = image.Dmask != 0 ? image.Dmask : 1u;
                for (uint component = 0; component < 2; component++)
                {
                    if ((mask & (1u << (int)component)) == 0)
                    {
                        continue;
                    }

                    var value = _module.AddInstruction(
                        SpirvOp.CompositeExtract,
                        _floatType,
                        queried,
                        component);
                    StoreV(image.VectorData + outputIndex++, Bitcast(_uintType, value));
                }

                return true;
            }

            if (instruction.Opcode is "ImageStore" or "ImageStoreMip")
            {
                if (!resource.IsStorage)
                {
                    error = "image store is not bound as storage";
                    return false;
                }

                var coordinateComponentCount =
                    ImageCoordinateComponentCount(resource);
                var coordinates = BuildIntegerCoordinates(
                    image,
                    0,
                    coordinateComponentCount);
                if (resource.ComponentKind == ImageComponentKind.Uint64)
                {
                    EmitWideImageStore(image, resource, imageObject, coordinates);
                    return true;
                }

                if (resource.SwizzleSlot >= 0)
                {
                    var mapped = PackImageTexel(resource, RuntimeSwizzleStoreTexel(image, resource));
                    EmitExecConditional(() => _module.AddStatement(SpirvOp.ImageWrite, imageObject, coordinates, mapped));
                    return true;
                }

                var components = new uint[4];
                for (var component = 0; component < components.Length; component++)
                {
                    var sourceIndex = Gen5ShaderTranslator.GetImageStoreSourceIndex(
                        dstSelect,
                        image.Dmask,
                        component);
                    if (sourceIndex >= 0)
                    {
                        var raw = LoadImageStoreComponent(
                            image,
                            resource,
                            (uint)sourceIndex);
                        components[component] = resource.ComponentKind switch
                        {
                            ImageComponentKind.Sint => Bitcast(_intType, raw),
                            ImageComponentKind.Uint => raw,
                            _ => Bitcast(_floatType, raw),
                        };
                    }
                    else
                    {
                        components[component] = resource.ComponentKind switch
                        {
                            ImageComponentKind.Sint =>
                                _module.Constant(_intType, 0),
                            ImageComponentKind.Uint => UInt(0),
                            _ => Float(0),
                        };
                    }
                }

                var texel = _module.AddInstruction(
                    SpirvOp.CompositeConstruct,
                    resource.VectorType,
                    components);
                texel = PackImageTexel(resource, texel);
                EmitExecConditional(() =>
                    _module.AddStatement(
                        SpirvOp.ImageWrite,
                        imageObject,
                        coordinates,
                        texel));

                return true;
            }

            if (instruction.Opcode.StartsWith("ImageAtomic", StringComparison.Ordinal))
            {
                if (!resource.IsStorage)
                {
                    error = "image atomic is not bound as storage";
                    return false;
                }

                if (resource.ConversionFormat == GuestImageFormat.Format8Uint)
                {
                    if (!TryGetAtomicOp(instruction.Opcode["ImageAtomic".Length..], out var op))
                    {
                        error = $"unsupported byte image atomic {instruction.Opcode}";
                        return false;
                    }
                    EmitByteImageAtomic(image, resource, imageObject, op);
                    return true;
                }

                if (resource.ComponentKind == ImageComponentKind.Uint64)
                {
                    return TryEmitWideImageAtomic(instruction, image, resource, out error);
                }

                // IMAGE_ATOMIC_FMIN/FMAX target float-format storage images and
                // have no native SPIR-V storage-image atomic without pulling in
                // SPV_EXT_shader_atomic_float_min_max. Lower them as a
                // compare-and-swap loop on the underlying bit pattern instead
                // (same technique used by other float-atomic emulations that
                // avoid that extension dependency).
                if (instruction.Opcode is "ImageAtomicFmax" or "ImageAtomicFmin")
                {
                    var isMax = instruction.Opcode == "ImageAtomicFmax";
                    var floatCoordinateCount = ImageCoordinateComponentCount(resource);
                    var floatCoordinates = BuildIntegerCoordinates(
                        image,
                        0,
                        floatCoordinateCount);
                    EmitExecConditional(() =>
                    {
                        var pointer = _module.AddInstruction(
                            SpirvOp.ImageTexelPointer,
                            _module.TypePointer(SpirvStorageClass.Image, _uintType),
                            resource.Variable,
                            floatCoordinates,
                            UInt(0));
                        var srcBits = Bitcast(_uintType, LoadV(image.VectorData));
                        var old = EmitAtomicWordUpdate(pointer, observed =>
                        {
                            var oldFloat = Bitcast(_floatType, observed);
                            var srcFloat = Bitcast(_floatType, srcBits);
                            var pickSrc = _module.AddInstruction(
                                isMax ? SpirvOp.FOrdLessThan : SpirvOp.FOrdGreaterThan,
                                _boolType,
                                oldFloat,
                                srcFloat);
                            var chosen = _module.AddInstruction(
                                SpirvOp.Select, _floatType, pickSrc, srcFloat, oldFloat);
                            return Bitcast(_uintType, chosen);
                        });
                        if (image.Glc)
                        {
                            StoreV(image.VectorData, old);
                        }
                    });
                    return true;
                }

                if (resource.ComponentKind == ImageComponentKind.Float ||
                    !TryGetAtomicOp(instruction.Opcode["ImageAtomic".Length..], out var atomicOp))
                {
                    error = $"unsupported storage image opcode {instruction.Opcode}";
                    return false;
                }

                var signed = resource.ComponentKind == ImageComponentKind.Sint;
                var coordinateComponentCount =
                    ImageCoordinateComponentCount(resource);
                var coordinates = BuildIntegerCoordinates(
                    image,
                    0,
                    coordinateComponentCount);
                EmitExecConditional(() =>
                {
                    var pointer = _module.AddInstruction(
                        SpirvOp.ImageTexelPointer,
                        _module.TypePointer(SpirvStorageClass.Image, resource.ComponentType),
                        resource.Variable,
                        coordinates,
                        UInt(0));
                    uint LoadData(uint register) => signed
                        ? Bitcast(_intType, LoadV(register))
                        : LoadV(register);
                    var original = EmitAtomic(
                        atomicOp,
                        resource.ComponentType,
                        pointer,
                        scope: 1,
                        semantics: 0x808,
                        value: () => LoadData(image.VectorData),
                        comparator: () => LoadData(image.VectorData + 1));
                    if (image.Glc)
                    {
                        StoreV(
                            image.VectorData,
                            signed ? Bitcast(_uintType, original) : original);
                    }
                });

                return true;
            }

            if (resource.IsStorage &&
                !Gen5ShaderTranslator.IsImageLoadOperation(instruction.Opcode))
            {
                error = $"unsupported storage image opcode {instruction.Opcode}";
                return false;
            }

            uint sampled;
            var writeAllComponents = false;
            // A PCK load's texel is already four unsigned integers of raw component bits.
            var rawLoad = false;
            if (Gen5ShaderTranslator.IsImageLoadOperation(instruction.Opcode))
            {
                if (resource.IsStorage)
                {
                    var coordinateComponentCount =
                        ImageCoordinateComponentCount(resource);
                    var coordinates = BuildIntegerCoordinates(
                        image,
                        0,
                        coordinateComponentCount);
                    sampled = _module.AddInstruction(
                        SpirvOp.ImageRead,
                        resource.VectorType,
                        imageObject,
                        coordinates);
                }
                else
                {
                    // A sampled image is fetched through its image type; a request has no sampler here.
                    var fetchedImage = imageObject;
                    var coordinateComponentCount =
                        ImageCoordinateComponentCount(resource);
                    var coordinates = BuildIntegerCoordinates(
                        image,
                        0,
                        coordinateComponentCount);
                    if (resource.Arrayed)
                    {
                        coordinates = ClampFetchLayer(resource, fetchedImage, coordinates, coordinateComponentCount);
                    }
                    if (resource.Multisampled)
                    {
                        var sample = LoadImageIntegerAddress(
                            image,
                            (int)coordinateComponentCount);
                        sampled = _module.AddInstruction(
                            SpirvOp.ImageFetch,
                            resource.VectorType,
                            fetchedImage,
                            coordinates,
                            0x40,
                            sample);
                    }
                    else
                    {
                        sampled = _module.AddInstruction(
                            SpirvOp.ImageFetch,
                            resource.VectorType,
                            fetchedImage,
                            coordinates,
                            2,
                            mipLevel);
                    }
                }

                sampled = UnpackImageTexel(resource, sampled);
                if (Gen5ShaderTranslator.IsImageLoadPackedOperation(instruction.Opcode))
                {
                    var rawFormat = (uint)resource.ResourceIndex < (uint)_request.Resources.Info.Images.Count
                        ? _request.Resources.Info.Images[resource.ResourceIndex].RawFormat
                        : 0u;
                    if (!TryRawImageTexel(
                            resource,
                            rawFormat,
                            sampled,
                            image.Dmask,
                            Gen5ShaderTranslator.IsImageLoadPackedSignedOperation(instruction.Opcode),
                            out sampled,
                            out error))
                    {
                        return false;
                    }

                    rawLoad = true;
                }
            }
            else if (instruction.Opcode.StartsWith(
                         "ImageSample",
                         StringComparison.Ordinal))
            {
                var hasOffset =
                    instruction.Opcode.EndsWith("O", StringComparison.Ordinal) || instruction.Opcode.EndsWith("OG16", StringComparison.Ordinal);
                var hasCompare = MemoryAccessTable.IsImageComparison(instruction.Opcode);
                var hasMinLod = instruction.Opcode.Contains("Cl", StringComparison.Ordinal);
                var hasGradients =
                    instruction.Opcode.Contains("SampleD", StringComparison.Ordinal) ||
                    instruction.Opcode.Contains("SampleCD", StringComparison.Ordinal) ||
                    instruction.Opcode.Contains("SampleCd", StringComparison.Ordinal) ||
                    instruction.Opcode.Contains("SampleCCd", StringComparison.Ordinal);
                var hasZeroLod =
                    instruction.Opcode.Contains("Lz", StringComparison.Ordinal);
                var hasLod = !hasZeroLod &&
                    (instruction.Opcode.Contains("SampleL", StringComparison.Ordinal) || instruction.Opcode.Contains("SampleCL", StringComparison.Ordinal));
                var hasBias =
                    instruction.Opcode.Contains("SampleB", StringComparison.Ordinal) || instruction.Opcode.Contains("SampleCB", StringComparison.Ordinal);

                if (hasCompare && resource.ConversionFormat != GuestImageFormat.Invalid)
                {
                    error = "image sample uses depth comparison with a packed integer image";
                    return false;
                }

                // RDNA MIMG address operands are ordered as
                // {offset}{bias/lod}{z-compare}{derivatives}{body}.  The old
                // lowering treated SAMPLE_D as body-first and consequently
                // sampled gradients as coordinates in every captured
                // derivative operation.
                var spatialComponentCount =
                    ImageSpatialComponentCount(resource);
                var coordinateComponentCount =
                    ImageCoordinateComponentCount(resource);
                var addressCursor = 0;
                var offset = 0u;
                var constantOffset = 0u;
                if (hasOffset)
                {
                    addressCursor = AlignFullImageAddress(image, addressCursor);
                    constantOffset = ConstantSampleOffset(image, addressCursor, spatialComponentCount);
                    if (constantOffset == 0)
                        offset = BuildImageOffset(image, addressCursor, spatialComponentCount);
                    addressCursor += ImageFullAddressSlots(image);
                }

                // SAMPLE_B prefixes the body with a bias. SAMPLE_L instead
                // carries LOD as the final body component (x, y, lod for 2D),
                // per the RDNA image-address table.
                var lodOrBias = hasBias ? LoadImageFloatAddress(image, addressCursor) : 0u;
                if (hasBias) addressCursor += ImageFullAddressSlots(image);
                var reference = 0u;
                if (hasCompare)
                {
                    // PCF references remain full-width even when A16 packs the
                    // ordinary address components two per VGPR.
                    addressCursor = AlignFullImageAddress(image, addressCursor);
                    reference = Bitcast(
                        _floatType,
                        LoadV(image.GetAddressRegister(
                            ImageAddressRegister(image, addressCursor))));
                    addressCursor += ImageFullAddressSlots(image);
                }

                var gradientX = 0u;
                var gradientY = 0u;
                if (hasGradients)
                {
                    // G16 selects the derivative width independently of A16. Each direction starts a new register.
                    var gradientImage = image with { A16 = instruction.Opcode.EndsWith("G16", StringComparison.Ordinal) };
                    var firstRegister = ImageAddressRegister(image, addressCursor);
                    var firstSlot = firstRegister * ImageFullAddressSlots(gradientImage);
                    var stride = AlignFullImageAddress(gradientImage, (int)spatialComponentCount);
                    gradientX = BuildFloatCoordinates(gradientImage, firstSlot, spatialComponentCount, cubeFaceCoordinates: false);
                    gradientY = BuildFloatCoordinates(gradientImage, firstSlot + stride, spatialComponentCount, cubeFaceCoordinates: false);
                    addressCursor += 2 * ImageAddressRegister(gradientImage, stride) * ImageFullAddressSlots(image);
                }

                var coordinates = BuildFloatCoordinates(
                    image,
                    addressCursor,
                    coordinateComponentCount,
                    resource.Cube);
                // Non-pixel samples require explicit derivatives or a level of detail.
                // Use level zero when the instruction supplies neither.
                var explicitLod = hasGradients || hasZeroLod || hasLod ||
                    _stage != Gen5SpirvStage.Pixel;
                var lod = hasZeroLod
                    ? Float(0)
                    : hasLod
                        ? LoadImageFloatAddress(
                            image,
                            addressCursor + (int)coordinateComponentCount)
                        : explicitLod
                            ? Float(0)
                            : lodOrBias;
                var minLod = hasMinLod ? LoadImageFloatAddress(image, addressCursor + (int)coordinateComponentCount) : 0u;
                if (hasMinLod && explicitLod && !hasGradients)
                {
                    lod = Ext(40, _floatType, lod, minLod);
                    minLod = 0;
                }
                if (hasOffset && constantOffset == 0)
                {
                    // Dynamic offsets cannot be image operands on pre-maintenance8 devices.
                    var offsetLod = explicitLod && !hasGradients
                        ? lod
                        : Float(0);
                    coordinates = ApplyDynamicSampleOffset(
                        resource,
                        imageObject,
                        coordinates,
                        offset,
                        offsetLod);
                }

                var imageOperands =
                    hasGradients ? 4u : explicitLod ? 2u : hasBias ? 1u : 0u;
                if (constantOffset != 0) imageOperands |= 8; // ConstOffset
                if (minLod != 0)
                {
                    _module.AddCapability(SpirvCapability.MinLod);
                    imageOperands |= 0x80;
                }
                var operands = new List<uint> { imageObject, coordinates };

                if (imageOperands != 0)
                {
                    operands.Add(imageOperands);
                    if (hasGradients)
                    {
                        operands.Add(gradientX);
                        operands.Add(gradientY);
                    }
                    else if (explicitLod)
                    {
                        operands.Add(lod);
                    }
                    else if (hasBias)
                    {
                        operands.Add(lodOrBias);
                    }
                    if (constantOffset != 0) operands.Add(constantOffset);
                    if (minLod != 0) operands.Add(minLod);
                }

                if (hasCompare && resource.EmulatedCompareFunction >= 0)
                {
                    // A color format cannot back a Vulkan depth-compare view; compare
                    // the sampled first channel like RDNA does for such formats.
                    uint CompareSample(uint combined)
                    {
                        operands[0] = combined;
                        var texel = _module.AddInstruction(
                            explicitLod ? SpirvOp.ImageSampleExplicitLod : SpirvOp.ImageSampleImplicitLod,
                            resource.VectorType, [.. operands]);
                        return EmulatedDepthCompare(reference, _module.AddInstruction(
                            SpirvOp.CompositeExtract, _floatType, texel, 0u), resource.EmulatedCompareFunction, resource.CompareSampler);
                    }

                    var depth = hasZeroLod && resource.Dimension == SpirvImageDim.Dim2D && !resource.Cube &&
                        resource.EmulatedCompareFunction == RuntimeDepthCompare.SamplerFunction
                        ? CompareColorAtZeroLod(resource, imageObject, coordinates, constantOffset, reference, CompareSample)
                        : CompareSample(imageObject);
                    sampled = _module.AddInstruction(
                        SpirvOp.CompositeConstruct,
                        resource.VectorType,
                        depth,
                        depth,
                        depth,
                        Float(1f));
                }
                else if (hasCompare)
                {
                    // The sampler carries the compare; the depth result fills x, y, z.
                    var drefOperands = new List<uint> { imageObject, coordinates, reference };
                    drefOperands.AddRange(operands.Skip(2));
                    var depth = _module.AddInstruction(
                        explicitLod ? SpirvOp.ImageSampleDrefExplicitLod : SpirvOp.ImageSampleDrefImplicitLod,
                        _floatType,
                        [.. drefOperands]);
                    sampled = _module.AddInstruction(
                        SpirvOp.CompositeConstruct,
                        resource.VectorType,
                        depth,
                        depth,
                        depth,
                        Float(1f));
                }
                else
                {
                    sampled = _module.AddInstruction(
                        explicitLod
                            ? SpirvOp.ImageSampleExplicitLod
                            : SpirvOp.ImageSampleImplicitLod,
                        resource.VectorType,
                        [.. operands]);
                    sampled = UnpackImageTexel(resource, sampled);
                }

                RecordMipStatistics(
                    resource,
                    imageObject,
                    coordinates,
                    hasZeroLod || hasLod ? lod : null,
                    hasBias ? lodOrBias : Float(0));
            }
            else if (instruction.Opcode.StartsWith(
                         "ImageGather4",
                         StringComparison.Ordinal))
            {
                var hasOffset =
                    instruction.Opcode.EndsWith("O", StringComparison.Ordinal);
                var hasCompare =
                    instruction.Opcode.Contains("Gather4C", StringComparison.Ordinal);
                var gatherHorizontal =
                    instruction.Opcode == "ImageGather4H";

                if (hasCompare && resource.ConversionFormat != GuestImageFormat.Invalid)
                {
                    error = "image gather uses depth comparison with a packed integer image";
                    return false;
                }
                var spatialComponentCount =
                    ImageSpatialComponentCount(resource);
                var coordinateComponentCount =
                    ImageCoordinateComponentCount(resource);
                var addressCursor = 0;
                var offset = 0u;
                if (hasOffset)
                {
                    offset = BuildImageOffset(
                        image,
                        addressCursor,
                        spatialComponentCount);
                    addressCursor += ImageFullAddressSlots(image);
                }

                var bias = 0u;
                if (instruction.Opcode == "ImageGather4CBCl")
                {
                    bias = LoadImageFloatAddress(image, addressCursor);
                    addressCursor += ImageFullAddressSlots(image);
                }

                var reference = 0u;
                if (hasCompare)
                {
                    addressCursor = AlignFullImageAddress(image, addressCursor);
                    reference = Bitcast(
                        _floatType,
                        LoadV(image.GetAddressRegister(
                            ImageAddressRegister(image, addressCursor))));
                    addressCursor += ImageFullAddressSlots(image);
                }

                var coordinates = BuildFloatCoordinates(
                    image,
                    addressCursor,
                    coordinateComponentCount,
                    resource.Cube);

                if (resource.Dimension == SpirvImageDim.Dim1D)
                {
                    var levelZero =
                        instruction.Opcode.Contains("Lz", StringComparison.Ordinal);
                    if (resource.Arrayed ||
                        hasCompare ||
                        hasOffset ||
                        gatherHorizontal ||
                        !levelZero)
                    {
                        error = resource.Arrayed
                            ? "unsupported 1D-array image gather"
                            : "unsupported 1D image gather variant";
                        return false;
                    }

                    sampled = EmitOneDimensionalGatherLz(
                        image,
                        resource,
                        imageObject,
                        coordinates);
                    sampled = UnpackImageGather(resource, image.Dmask, sampled);
                    writeAllComponents = true;
                    goto GatherComplete;
                }

                if (bias != 0)
                {
                    if (resource.Dimension != SpirvImageDim.Dim2D)
                    {
                        error = "biased comparison gather requires a 2D or 2D-array view";
                        return false;
                    }

                    var lod = bias;
                    if (_stage == Gen5SpirvStage.Pixel)
                    {
                        var queried = _module.AddInstruction(SpirvOp.ImageQueryLod, _vec2Type, imageObject, SpatialCoordinates(resource, coordinates));
                        var implicitLod = _module.AddInstruction(SpirvOp.CompositeExtract, _floatType, queried, 1u);
                        lod = _module.AddInstruction(SpirvOp.FAdd, _floatType, implicitLod, bias);
                    }
                    var minimum = LoadImageFloatAddress(image, addressCursor + (int)coordinateComponentCount);
                    sampled = EmitGatherAtLevel(image, resource, imageObject, coordinates, Ext(40, _floatType, lod, minimum),
                        reference, resource.EmulatedCompareFunction);
                    writeAllComponents = true;
                    goto GatherComplete;
                }

                if (instruction.Opcode is "ImageGather4L" or "ImageGather4LO" &&
                    resource.Dimension == SpirvImageDim.Dim2D)
                {
                    // OpImageGather has no level operand and reads the base level.
                    sampled = EmitGatherAtLevel(
                        image,
                        resource,
                        imageObject,
                        coordinates,
                        LoadImageFloatAddress(
                            image,
                            addressCursor + (int)coordinateComponentCount),
                        texelOffset: offset);
                    sampled = UnpackImageGather(resource, image.Dmask, sampled);
                    writeAllComponents = true;
                    goto GatherComplete;
                }

                if (GatherCompareLod &&
                    instruction.Opcode == "ImageGather4CL" &&
                    resource.Dimension == SpirvImageDim.Dim2D)
                {
                    // OpImageDrefGather has no level operand either; compare the four texels at the requested level.
                    sampled = EmitGatherAtLevel(
                        image,
                        resource,
                        imageObject,
                        coordinates,
                        LoadImageFloatAddress(
                            image,
                            addressCursor + (int)coordinateComponentCount),
                        reference,
                        resource.EmulatedCompareFunction);
                    writeAllComponents = true;
                    goto GatherComplete;
                }

                if (resource.Dimension == SpirvImageDim.Dim3D)
                {
                    // Vulkan only allows OpImageGather on 2D, Cube and Rect images (VUID-StandaloneSpirv-OpImage-04777),
                    // and NVIDIA's shader compiler aborts on a 3D one. Fetch the 2x2 footprint of the sampled slice instead.
                    if (gatherHorizontal)
                    {
                        error = "unsupported 3D horizontal image gather";
                        return false;
                    }

                    if (hasCompare && resource.EmulatedCompareFunction < 0)
                    {
                        error = "unsupported 3D image gather with a hardware depth comparison";
                        return false;
                    }

                    sampled = EmitVolumeGather(
                        image,
                        resource,
                        imageObject,
                        coordinates,
                        offset,
                        hasCompare ? reference : 0u,
                        resource.EmulatedCompareFunction);
                    if (!hasCompare)
                    {
                        sampled = UnpackImageGather(resource, image.Dmask, sampled);
                    }

                    writeAllComponents = true;
                    goto GatherComplete;
                }

                var operands = new List<uint>
                {
                    imageObject,
                    coordinates,
                };
                var emulatedCompare = hasCompare && resource.EmulatedCompareFunction >= 0;
                if (emulatedCompare)
                {
                    // Gather the first channel and compare each texel in the shader.
                    operands.Add(UInt(0));
                }
                else if (hasCompare)
                {
                    operands.Add(reference);
                }
                else
                {
                    uint component = 0;
                    if (resource.ConversionFormat == GuestImageFormat.Invalid)
                    {
                        while (component < 3 &&
                               (image.Dmask & (1u << (int)component)) == 0)
                        {
                            component++;
                        }
                    }

                    operands.Add(UInt(component));
                }

                if (hasOffset)
                {
                    operands.Add(0x10u);
                    operands.Add(offset);
                }
                else if (gatherHorizontal)
                {
                    if (resource.Dimension == SpirvImageDim.Dim1D)
                    {
                        error = "unsupported 1D horizontal image gather";
                        return false;
                    }

                    operands.Add(0x20u);
                    operands.Add(BuildHorizontalGatherOffsets());
                }

                sampled = _module.AddInstruction(
                    hasCompare && !emulatedCompare ? SpirvOp.ImageDrefGather : SpirvOp.ImageGather,
                    resource.VectorType,
                    [.. operands]);
                if (emulatedCompare)
                {
                    var gathered = sampled;
                    var compared = new uint[4];
                    for (var texel = 0u; texel < 4; texel++)
                    {
                        compared[texel] = EmulatedDepthCompare(
                            reference,
                            _module.AddInstruction(SpirvOp.CompositeExtract, _floatType, gathered, texel),
                            resource.EmulatedCompareFunction, resource.CompareSampler);
                    }

                    sampled = _module.AddInstruction(SpirvOp.CompositeConstruct, resource.VectorType, compared);
                }
                else if (!hasCompare)
                {
                    sampled = UnpackImageGather(resource, image.Dmask, sampled);
                }

                writeAllComponents = true;
            GatherComplete:;
            }
            else
            {
                error = $"unsupported image opcode {instruction.Opcode}";
                return false;
            }

            var outputValues = new List<uint>(4);
            for (uint component = 0; component < 4; component++)
            {
                if (!writeAllComponents &&
                    (image.Dmask & (1u << (int)component)) == 0)
                {
                    continue;
                }

                var value = _module.AddInstruction(
                    SpirvOp.CompositeExtract,
                    rawLoad ? _uintType : resource.ComponentType,
                    sampled,
                    component);
                var raw = (rawLoad ? ImageComponentKind.Uint : resource.ComponentKind) switch
                {
                    ImageComponentKind.Uint => value,
                    _ => Bitcast(_uintType, value),
                };
                outputValues.Add(raw);
            }

            if (_stage == Gen5SpirvStage.Pixel &&
                PixelImageCaptureAddressMatches() &&
                uint.TryParse(
                    Environment.GetEnvironmentVariable(
                        "SHARPEMU_CAPTURE_PIXEL_IMAGE_PC"),
                    out var captureImagePc) &&
                instruction.Pc == captureImagePc)
            {
                var captureBase = 248u;
                if (uint.TryParse(
                        Environment.GetEnvironmentVariable(
                            "SHARPEMU_CAPTURE_PIXEL_IMAGE_VGPR_BASE"),
                        out var requestedCaptureBase))
                {
                    captureBase = requestedCaptureBase;
                }
                captureBase = captureBase <= 252 ? captureBase : 248u;
                for (var component = 0; component < 4; component++)
                {
                    StoreV(
                        captureBase + (uint)component,
                        component < outputValues.Count
                            ? outputValues[component]
                            : Bitcast(_uintType, Float(1)));
                }
            }

            if (image.D16)
            {
                for (var index = 0; index < outputValues.Count; index += 2)
                {
                    var low = outputValues[index];
                    var high = index + 1 < outputValues.Count
                        ? outputValues[index + 1]
                        : UInt(0);
                    StoreV(
                        image.VectorData + (uint)(index / 2),
                        PackImageD16(rawLoad ? resource with { ComponentKind = ImageComponentKind.Uint } : resource, low, high));
                }
            }
            else
            {
                for (var index = 0; index < outputValues.Count; index++)
                {
                    StoreV(image.VectorData + (uint)index, outputValues[index]);
                }
            }

            return true;
        }

        private uint EmitOneDimensionalGatherLz(
            Gen5ImageControl image,
            SpirvImageResource resource,
            uint sampledImage,
            uint coordinate)
        {
            var imageValue = Load(resource.ImageType, resource.Variable);
            var width = _module.AddInstruction(
                SpirvOp.ImageQuerySizeLod,
                _intType,
                imageValue,
                _module.Constant(_intType, 0));
            var widthFloat = _module.AddInstruction(
                SpirvOp.ConvertSToF,
                _floatType,
                width);
            var centered = _module.AddInstruction(
                SpirvOp.FSub,
                _floatType,
                _module.AddInstruction(
                    SpirvOp.FMul,
                    _floatType,
                    coordinate,
                    widthFloat),
                Float(0.5f));
            var left = Ext(8, _floatType, centered);

            uint component = 0;
            if (resource.ConversionFormat == GuestImageFormat.Invalid)
            {
                while (component < 3 &&
                       (image.Dmask & (1u << (int)component)) == 0)
                {
                    component++;
                }
            }

            var values = new uint[2];
            for (var index = 0; index < values.Length; index++)
            {
                var sampleCoordinate = _module.AddInstruction(
                    SpirvOp.FDiv,
                    _floatType,
                    _module.AddInstruction(
                        SpirvOp.FAdd,
                        _floatType,
                        left,
                        Float(index == 0 ? 0.5f : 1.5f)),
                    widthFloat);
                var texel = _module.AddInstruction(
                    SpirvOp.ImageSampleExplicitLod,
                    resource.VectorType,
                    sampledImage,
                    sampleCoordinate,
                    2u,
                    Float(0));
                values[index] = _module.AddInstruction(
                    SpirvOp.CompositeExtract,
                    resource.ComponentType,
                    texel,
                    component);
            }

            return _module.AddInstruction(
                SpirvOp.CompositeConstruct,
                resource.VectorType,
                values[0],
                values[1],
                values[1],
                values[0]);
        }

        // GATHER4 on a 3D image: the 2x2 footprint at the nearest slice, in gather order (x0,y1), (x1,y1), (x1,y0),
        // (x0,y0). Each texel is sampled at its centre from level 0 through the sampled image, with the coordinates
        // left unclamped: a centre returns its own texel under nearest and linear filtering, and the sampler applies its
        // own wrap, clamp or border mode to a footprint that crosses an edge. (Only gathers without a level operand
        // reach here, so level 0 is the instruction's level.)
        private uint EmitVolumeGather(
            Gen5ImageControl image,
            SpirvImageResource resource,
            uint sampledImage,
            uint coordinates,
            uint texelOffset,
            uint reference,
            int emulatedCompare)
        {
            if (SharpEmu.HLE.BranchPathCounters.Enabled)
                SharpEmu.HLE.BranchPathCounters.Add(SharpEmu.HLE.BranchPathCounters.Path.VolumeGathers);
            var imageValue = ExtractImage(resource, sampledImage);
            var vec3Int = _module.TypeVector(_intType, 3);
            var vec3Float = _module.TypeVector(_floatType, 3);
            var size = _module.AddInstruction(
                SpirvOp.ImageQuerySizeLod,
                vec3Int,
                imageValue,
                _module.Constant(_intType, 0));
            var sizeFloat = _module.AddInstruction(SpirvOp.ConvertSToF, vec3Float, size);
            var scaled = _module.AddInstruction(SpirvOp.FMul, vec3Float, coordinates, sizeFloat);
            var half = _module.AddInstruction(
                SpirvOp.CompositeConstruct, vec3Float, Float(0.5f), Float(0.5f), Float(0f));
            var cornerInt = _module.AddInstruction(
                SpirvOp.ConvertFToS,
                vec3Int,
                Ext(8, vec3Float, _module.AddInstruction(SpirvOp.FSub, vec3Float, scaled, half)));

            uint Scalar(uint vector, uint index) =>
                _module.AddInstruction(SpirvOp.CompositeExtract, _intType, vector, index);
            var x0 = Scalar(cornerInt, 0);
            var y0 = Scalar(cornerInt, 1);
            var z = Scalar(cornerInt, 2);
            if (texelOffset != 0)
            {
                x0 = _module.AddInstruction(SpirvOp.IAdd, _intType, x0, Scalar(texelOffset, 0));
                y0 = _module.AddInstruction(SpirvOp.IAdd, _intType, y0, Scalar(texelOffset, 1));
            }

            var one = _module.Constant(_intType, 1);
            var x1 = _module.AddInstruction(SpirvOp.IAdd, _intType, x0, one);
            var y1 = _module.AddInstruction(SpirvOp.IAdd, _intType, y0, one);
            var centreOffset = _module.AddInstruction(
                SpirvOp.CompositeConstruct, vec3Float, Float(0.5f), Float(0.5f), Float(0.5f));

            uint component = 0;
            if (resource.ConversionFormat == GuestImageFormat.Invalid)
            {
                while (component < 3 &&
                       (image.Dmask & (1u << (int)component)) == 0)
                {
                    component++;
                }
            }

            (uint X, uint Y)[] taps = [(x0, y1), (x1, y1), (x1, y0), (x0, y0)];
            var values = new uint[4];
            for (var index = 0; index < values.Length; index++)
            {
                var position = _module.AddInstruction(
                    SpirvOp.CompositeConstruct, vec3Int, taps[index].X, taps[index].Y, z);
                var centre = _module.AddInstruction(
                    SpirvOp.FDiv,
                    vec3Float,
                    _module.AddInstruction(
                        SpirvOp.FAdd,
                        vec3Float,
                        _module.AddInstruction(SpirvOp.ConvertSToF, vec3Float, position),
                        centreOffset),
                    sizeFloat);
                var texel = _module.AddInstruction(
                    SpirvOp.ImageSampleExplicitLod,
                    resource.VectorType,
                    sampledImage,
                    centre,
                    2u,
                    Float(0f));
                values[index] = _module.AddInstruction(
                    SpirvOp.CompositeExtract,
                    resource.ComponentType,
                    texel,
                    component);
                if (reference != 0)
                {
                    values[index] = EmulatedDepthCompare(reference, values[index], emulatedCompare, resource.CompareSampler);
                }
            }

            return _module.AddInstruction(SpirvOp.CompositeConstruct, resource.VectorType, values);
        }

        // The four texels a gather reads, (i, j+1), (i+1, j+1), (i+1, j) and (i, j), taken from one level of
        // detail. Each is sampled at its centre, so the sampler still applies its addressing and its level clamp.
        // image_gather4_c_l gathers at its LOD instead of the base level (SHARPEMU_GATHER_COMPARE_LOD=0 reads the base level,
        // for bisecting). A terrain occlusion test gathers its HiZ pyramid at the patch's footprint level; at the base
        // level it tests a 2x2-texel corner of the footprint, so patches behind a thin occluder (a character's legs) drop out of the list.
        private static readonly bool GatherCompareLod = Environment.GetEnvironmentVariable("SHARPEMU_GATHER_COMPARE_LOD") != "0";

        // The image of a sampled image. One a lane picked among candidates (NonUniformImage) stays NonUniform, so the
        // size and level queries that read it see each lane's own descriptor.
        private uint ExtractImage(SpirvImageResource resource, uint sampledImage)
        {
            var image = _module.AddInstruction(SpirvOp.Image, resource.ImageType, sampledImage);
            if (resource.NonUniformImage) _module.AddDecoration(image, SpirvDecoration.NonUniform);
            return image;
        }

        // reference != 0: each texel is the depth comparison against it (in the sampler, or emulated when
        // emulatedCompare >= 0), as image_gather4_c* returns.
        private uint EmitGatherAtLevel(
            Gen5ImageControl image,
            SpirvImageResource resource,
            uint sampledImage,
            uint coordinates,
            uint lod,
            uint reference = 0,
            int emulatedCompare = -1,
            uint texelOffset = 0)
        {
            var imageValue = ExtractImage(resource, sampledImage);
            var lastLevel = _module.AddInstruction(
                SpirvOp.ISub,
                _intType,
                _module.AddInstruction(SpirvOp.ImageQueryLevels, _intType, imageValue),
                _module.Constant(_intType, 1));
            var nearestLevel = _module.AddInstruction(
                SpirvOp.ConvertFToS,
                _intType,
                Ext(8, _floatType, _module.AddInstruction(SpirvOp.FAdd, _floatType, lod, Float(0.5f))));
            var level = Ext(45, _intType, nearestLevel, _module.Constant(_intType, 0), lastLevel);
            var levelFloat = _module.AddInstruction(SpirvOp.ConvertSToF, _floatType, level);

            var vec2Int = _module.TypeVector(_intType, 2);
            var size = _module.AddInstruction(
                SpirvOp.ImageQuerySizeLod,
                resource.Arrayed ? _module.TypeVector(_intType, 3) : vec2Int,
                imageValue,
                level);
            var texelPosition = coordinates;
            var layer = 0u;
            if (resource.Arrayed)
            {
                size = _module.AddInstruction(SpirvOp.VectorShuffle, vec2Int, size, size, 0u, 1u);
                texelPosition = _module.AddInstruction(SpirvOp.VectorShuffle, _vec2Type, coordinates, coordinates, 0u, 1u);
                layer = _module.AddInstruction(SpirvOp.CompositeExtract, _floatType, coordinates, 2u);
            }

            var sizeFloat = _module.AddInstruction(SpirvOp.ConvertSToF, _vec2Type, size);
            var half = _module.AddInstruction(SpirvOp.CompositeConstruct, _vec2Type, Float(0.5f), Float(0.5f));
            var corner = Ext(
                8,
                _vec2Type,
                _module.AddInstruction(
                    SpirvOp.FSub,
                    _vec2Type,
                    _module.AddInstruction(SpirvOp.FMul, _vec2Type, texelPosition, sizeFloat),
                    half));
            if (texelOffset != 0)
            {
                // The signed texel offset applies at the sampled level.
                corner = _module.AddInstruction(
                    SpirvOp.FAdd,
                    _vec2Type,
                    corner,
                    _module.AddInstruction(SpirvOp.ConvertSToF, _vec2Type, texelOffset));
            }

            uint component = 0;
            if (resource.ConversionFormat == GuestImageFormat.Invalid)
            {
                while (component < 3 &&
                       (image.Dmask & (1u << (int)component)) == 0)
                {
                    component++;
                }
            }

            ReadOnlySpan<(float X, float Y)> centres = [(0.5f, 1.5f), (1.5f, 1.5f), (1.5f, 0.5f), (0.5f, 0.5f)];
            var values = new uint[4];
            for (var index = 0; index < values.Length; index++)
            {
                var centre = _module.AddInstruction(
                    SpirvOp.FDiv,
                    _vec2Type,
                    _module.AddInstruction(
                        SpirvOp.FAdd,
                        _vec2Type,
                        corner,
                        _module.AddInstruction(
                            SpirvOp.CompositeConstruct,
                            _vec2Type,
                            Float(centres[index].X),
                            Float(centres[index].Y))),
                    sizeFloat);
                if (resource.Arrayed)
                {
                    centre = _module.AddInstruction(
                        SpirvOp.CompositeConstruct,
                        _module.TypeVector(_floatType, 3),
                        centre,
                        layer);
                }

                if (reference != 0 && emulatedCompare < 0)
                {
                    values[index] = _module.AddInstruction(
                        SpirvOp.ImageSampleDrefExplicitLod,
                        _floatType,
                        sampledImage,
                        centre,
                        reference,
                        2u,
                        levelFloat);
                    continue;
                }

                var texel = _module.AddInstruction(
                    SpirvOp.ImageSampleExplicitLod,
                    resource.VectorType,
                    sampledImage,
                    centre,
                    2u,
                    levelFloat);
                values[index] = _module.AddInstruction(
                    SpirvOp.CompositeExtract,
                    resource.ComponentType,
                    texel,
                    component);
                if (reference != 0)
                {
                    values[index] = EmulatedDepthCompare(reference, values[index], emulatedCompare, resource.CompareSampler);
                }
            }

            return _module.AddInstruction(
                SpirvOp.CompositeConstruct,
                resource.VectorType,
                values);
        }

        private static bool TryGetPackedImageConversion(
            SpirvImageResource resource,
            out int componentCount,
            out ReadOnlySpan<uint> componentBits,
            out ReadOnlySpan<uint> componentOffsets) =>
            TryGetPackedImageConversion(resource, out componentCount, out componentBits, out componentOffsets, out _);

        private static bool TryGetPackedImageConversion(
            SpirvImageResource resource,
            out int componentCount,
            out ReadOnlySpan<uint> componentBits,
            out ReadOnlySpan<uint> componentOffsets,
            out bool normalized)
        {
            normalized = false;
            switch (resource.ConversionFormat)
            {
                case GuestImageFormat.Format11x2x10Uint:
                    componentCount = 3;
                    componentBits = [11u, 11u, 10u];
                    componentOffsets = [0u, 11u, 22u];
                    return true;
                case GuestImageFormat.Format5x6x5Unorm:
                    normalized = true;
                    componentCount = 3;
                    componentBits = [5u, 6u, 5u];
                    componentOffsets = [0u, 5u, 11u];
                    return true;
                case GuestImageFormat.Format5x3x1Unorm:
                    normalized = true;
                    componentCount = 4;
                    componentBits = [5u, 5u, 5u, 1u];
                    componentOffsets = [0u, 5u, 10u, 15u];
                    return true;
                case GuestImageFormat.Format1x5x3Unorm:
                    normalized = true;
                    componentCount = 4;
                    componentBits = [1u, 5u, 5u, 5u];
                    componentOffsets = [0u, 1u, 6u, 11u];
                    return true;
                case GuestImageFormat.Format4x4Unorm:
                    normalized = true;
                    componentCount = 4;
                    componentBits = [4u, 4u, 4u, 4u];
                    componentOffsets = [0u, 4u, 8u, 12u];
                    return true;
            }

            componentCount = 0;
            componentBits = default;
            componentOffsets = default;
            return false;
        }

        private uint UnpackNormalizedImageTexel(
            SpirvImageResource resource,
            uint texel,
            int componentCount,
            ReadOnlySpan<uint> componentBits,
            ReadOnlySpan<uint> componentOffsets)
        {
            var packed = _module.AddInstruction(SpirvOp.CompositeExtract, _uintType, texel, 0u);
            var channels = new uint[4];
            for (var component = 0; component < channels.Length; component++)
            {
                if (component >= componentCount)
                {
                    channels[component] = UInt(component == 3 ? BitConverter.SingleToUInt32Bits(1f) : 0u);
                    continue;
                }

                var bits = _module.AddInstruction(
                    SpirvOp.BitFieldUExtract,
                    _uintType,
                    packed,
                    UInt(componentOffsets[component]),
                    UInt(componentBits[component]));
                channels[component] = SpirvNormalized.DecodeMagnitude(_module, _glsl, bits, UInt(componentBits[component]));
            }

            return _module.AddInstruction(SpirvOp.CompositeConstruct, resource.VectorType, channels);
        }

        private uint PackNormalizedImageTexel(
            SpirvImageResource resource,
            uint texel,
            int componentCount,
            ReadOnlySpan<uint> componentBits,
            ReadOnlySpan<uint> componentOffsets)
        {
            var packed = UInt(0);
            for (var component = 0; component < componentCount; component++)
            {
                var value = _module.AddInstruction(SpirvOp.CompositeExtract, _uintType, texel, (uint)component);
                var quantized = SpirvNormalized.Encode(_module, _glsl, value, componentBits[component], signed: false);
                var shifted = componentOffsets[component] == 0
                    ? quantized
                    : ShiftLeftLogical(quantized, UInt(componentOffsets[component]));
                packed = BitwiseOr(packed, shifted);
            }

            return _module.AddInstruction(SpirvOp.CompositeConstruct, resource.VectorType, packed, UInt(0), UInt(0), UInt(0));
        }

        // The width and number format (legacy NUM_FORMAT codes: 0 unorm, 1 snorm, 2 uscaled, 3 sscaled, 4 uint, 5 sint,
        // 7 float, 9 srgb) of each component the texel a PCK load reads is made of.
        private static bool TryGetRawImageComponents(
            SpirvImageResource resource,
            uint rawFormat,
            out (uint Bits, uint NumberFormat)[] components,
            out string error)
        {
            error = string.Empty;
            components = [];
            if (resource.ConversionFormat is GuestImageFormat.Format8Uscaled or GuestImageFormat.Format8x2Uscaled)
            {
                var count = resource.ConversionFormat == GuestImageFormat.Format8Uscaled ? 1 : 2;
                components = new (uint, uint)[count];
                Array.Fill(components, (8u, 2u));
                return true;
            }

            if (TryGetPackedImageConversion(resource, out var packedCount, out var packedBits, out _, out var normalized))
            {
                components = new (uint, uint)[packedCount];
                for (var component = 0; component < packedCount; component++)
                {
                    components[component] = (packedBits[component], normalized ? 0u : 4u);
                }

                return true;
            }

            if (rawFormat == 0)
            {
                // The format of the descriptor is unknown: an integer view already holds the texel's bits.
                if (resource.ComponentKind == ImageComponentKind.Float)
                {
                    error = "image load with raw component bits reads a float view of a descriptor whose format is unknown";
                    return false;
                }

                components = [(32u, resource.ComponentKind == ImageComponentKind.Sint ? 5u : 4u), (32u, 4u), (32u, 4u), (32u, 4u)];
                return true;
            }

            if (!Gfx10UnifiedFormat.TryDecode(rawFormat, out var dataFormat, out var numberFormat) || dataFormat == 0)
            {
                error = $"image load with raw component bits reads unsupported image format {rawFormat}";
                return false;
            }

            var list = new List<(uint, uint)>(4);
            for (uint component = 0; component < 4 &&
                 Gfx10UnifiedFormat.TryGetComponentLayout(dataFormat, component, out _, out _, out var bits); component++)
            {
                list.Add((bits, numberFormat));
            }

            if (list.Count == 0)
            {
                error = $"image load with raw component bits reads image format {rawFormat} (data format {dataFormat}) with no known layout";
                return false;
            }

            components = [.. list];
            return true;
        }

        // IMAGE_LOAD_PCK*: the texel's components as the raw bits of their stored form, zero-extended (signExtend: sign-extended).
        // The fetch returned the converted values (unorm, snorm and float as floats, integers as themselves), so each
        // component is converted back to the code its n-bit field holds.
        private bool TryRawImageTexel(
            SpirvImageResource resource,
            uint rawFormat,
            uint texel,
            uint dmask,
            bool signExtend,
            out uint raw,
            out string error)
        {
            raw = 0;
            if (!TryGetRawImageComponents(resource, rawFormat, out var components, out error))
            {
                return false;
            }

            var isFloat = resource.ComponentKind == ImageComponentKind.Float;
            var channels = new uint[4];
            for (uint component = 0; component < 4; component++)
            {
                if ((dmask & (1u << (int)component)) == 0 || component >= components.Length)
                {
                    channels[component] = UInt(0);
                    continue;
                }

                var (width, numberFormat) = components[component];
                var value = _module.AddInstruction(SpirvOp.CompositeExtract, resource.ComponentType, texel, component);
                var integerView = !isFloat || numberFormat is 4 or 5;
                uint bits;
                if (integerView)
                {
                    bits = resource.ComponentKind == ImageComponentKind.Uint ? value : Bitcast(_uintType, value);
                }
                else
                {
                    switch (numberFormat)
                    {
                        case 0 or 1 when width <= 16:
                            bits = SpirvNormalized.Encode(_module, _glsl, Bitcast(_uintType, value), width, numberFormat == 1);
                            break;
                        case 2 or 3:
                            bits = Bitcast(_uintType, _module.AddInstruction(
                                SpirvOp.ConvertFToS, _intType, Ext(1, _floatType, value)));
                            break;
                        case 7 when width == 32:
                            bits = Bitcast(_uintType, value);
                            break;
                        case 7 when width == 16:
                            bits = BitwiseAnd(
                                Ext(58, _uintType, _module.AddInstruction(SpirvOp.CompositeConstruct, _vec2Type, value, Float(0))),
                                UInt(0xFFFF));
                            break;
                        case 7 when width is 10 or 11:
                            // Unsigned 10/11-bit floats share half's 5-bit exponent; their 5/6-bit mantissa is the top of
                            // half's 10-bit one, so a value fetched from such a texel converts back exactly.
                            bits = _module.AddInstruction(
                                SpirvOp.ShiftRightLogical,
                                _uintType,
                                Ext(58, _uintType, _module.AddInstruction(
                                    SpirvOp.CompositeConstruct, _vec2Type, Ext(40, _floatType, value, Float(0)), Float(0))),
                                UInt(16 - width));
                            break;
                        default:
                            error = $"image load with raw component bits reads a {width}-bit component of number format {numberFormat} " +
                                $"(image format {rawFormat}), which has no conversion back to its bits";
                            return false;
                    }
                }

                if (width < 32)
                {
                    bits = signExtend
                        ? Bitcast(_uintType, _module.AddInstruction(
                            SpirvOp.BitFieldSExtract, _intType, Bitcast(_intType, bits), UInt(0), UInt(width)))
                        : BitwiseAnd(bits, UInt((1u << (int)width) - 1));
                }

                channels[component] = bits;
            }

            raw = _module.AddInstruction(SpirvOp.CompositeConstruct, _uvec4Type, channels);
            return true;
        }

        private uint UnpackImageTexel(
            SpirvImageResource resource,
            uint texel)
        {
            if (resource.ConversionFormat is GuestImageFormat.Format8Uscaled or GuestImageFormat.Format8x2Uscaled)
            {
                var scaled = _module.AddInstruction(SpirvOp.FMul, resource.VectorType, texel,
                    _module.AddInstruction(SpirvOp.CompositeConstruct, resource.VectorType,
                        Float(255), Float(255), Float(1), Float(1)));
                var channels = new uint[4];
                for (var component = 0; component < channels.Length; component++)
                {
                    var selector = (resource.ShaderSwizzle >> (component * 3)) & 7u;
                    channels[component] = selector switch
                    {
                        1u => Float(1),
                        >= 4u => _module.AddInstruction(SpirvOp.CompositeExtract, _floatType, scaled, selector - 4u),
                        _ => Float(0),
                    };
                }
                return _module.AddInstruction(SpirvOp.CompositeConstruct, resource.VectorType, channels);
            }

            if (!TryGetPackedImageConversion(
                    resource,
                    out var componentCount,
                    out var componentBits,
                    out var componentOffsets,
                    out var normalized))
            {
                return texel;
            }

            if (normalized)
            {
                return UnpackNormalizedImageTexel(resource, texel, componentCount, componentBits, componentOffsets);
            }

            var packed = _module.AddInstruction(
                SpirvOp.CompositeExtract,
                _uintType,
                texel,
                0u);
            var components = new uint[4];
            for (var component = 0; component < componentCount; component++)
            {
                components[component] = _module.AddInstruction(
                    SpirvOp.BitFieldUExtract,
                    _uintType,
                    packed,
                    UInt(componentOffsets[component]),
                    UInt(componentBits[component]));
            }

            for (var component = componentCount; component < components.Length; component++)
            {
                components[component] = components[component % componentCount];
            }

            var selected = new uint[4];
            for (var component = 0; component < selected.Length; component++)
            {
                var selector = (resource.ShaderSwizzle >> (component * 3)) & 7u;
                selected[component] = selector switch
                {
                    1u => UInt(1),
                    >= 4u => components[(selector - 4u) % (uint)componentCount],
                    _ => UInt(0),
                };
            }

            return _module.AddInstruction(
                SpirvOp.CompositeConstruct,
                resource.VectorType,
                selected);
        }

        private uint UnpackImageGather(
            SpirvImageResource resource,
            uint dmask,
            uint gathered)
        {
            if (!TryGetPackedImageConversion(
                    resource,
                    out var componentCount,
                    out var componentBits,
                    out var componentOffsets))
            {
                return gathered;
            }

            uint component = 0;
            while (component < 3 && (dmask & (1u << (int)component)) == 0)
            {
                component++;
            }

            var selector = (resource.ShaderSwizzle >> ((int)component * 3)) & 7u;
            if (selector < 4u)
            {
                var value = selector == 1u ? UInt(1) : UInt(0);
                return _module.AddInstruction(
                    SpirvOp.CompositeConstruct,
                    resource.VectorType,
                    value,
                    value,
                    value,
                    value);
            }

            var physical = (selector - 4u) % (uint)componentCount;
            var values = new uint[4];
            for (var lane = 0; lane < values.Length; lane++)
            {
                var packed = _module.AddInstruction(
                    SpirvOp.CompositeExtract,
                    _uintType,
                    gathered,
                    (uint)lane);
                values[lane] = _module.AddInstruction(
                    SpirvOp.BitFieldUExtract,
                    _uintType,
                    packed,
                    UInt(componentOffsets[(int)physical]),
                    UInt(componentBits[(int)physical]));
            }

            return _module.AddInstruction(
                SpirvOp.CompositeConstruct,
                resource.VectorType,
                values);
        }

        private uint PackImageTexel(
            SpirvImageResource resource,
            uint texel)
        {
            if (!TryGetPackedImageConversion(
                    resource,
                    out var componentCount,
                    out var componentBits,
                    out var componentOffsets,
                    out var normalized))
            {
                return texel;
            }

            if (normalized)
            {
                return PackNormalizedImageTexel(resource, texel, componentCount, componentBits, componentOffsets);
            }

            var packed = UInt(0);
            for (var component = 0; component < componentCount; component++)
            {
                var value = _module.AddInstruction(
                    SpirvOp.CompositeExtract,
                    _uintType,
                    texel,
                    (uint)component);
                var maximum = (1u << (int)componentBits[component]) - 1u;
                var within = _module.AddInstruction(
                    SpirvOp.ULessThan,
                    _boolType,
                    value,
                    UInt(maximum));
                var clamped = _module.AddInstruction(
                    SpirvOp.Select,
                    _uintType,
                    within,
                    value,
                    UInt(maximum));
                var shifted = componentOffsets[component] == 0
                    ? clamped
                    : ShiftLeftLogical(clamped, UInt(componentOffsets[component]));
                packed = BitwiseOr(packed, shifted);
            }

            return _module.AddInstruction(
                SpirvOp.CompositeConstruct,
                resource.VectorType,
                packed,
                UInt(0),
                UInt(0),
                UInt(0));
        }

        private uint BuildHorizontalGatherOffsets()
        {
            var vec2Int = _module.TypeVector(_intType, 2);
            var offsets = new uint[4];
            for (var index = 0; index < offsets.Length; index++)
            {
                offsets[index] = _module.ConstantComposite(
                    vec2Int,
                    _module.Constant(_intType, unchecked((uint)(index - 1))),
                    _module.Constant(_intType, 0));
            }

            return _module.ConstantComposite(
                _module.TypeArray(vec2Int, 4),
                offsets);
        }

        private static uint ImageSpatialComponentCount(
            SpirvImageResource resource) =>
            ImageSpatialComponentCountOf(resource.Dimension);

        private static uint ImageCoordinateComponentCount(
            SpirvImageResource resource) =>
            ImageSpatialComponentCount(resource) + (resource.Arrayed ? 1u : 0u);

        private uint ImageIntegerCoordinateType(uint componentCount) =>
            componentCount == 1
                ? _intType
                : _module.TypeVector(_intType, componentCount);

        private uint IntegerTypeForComponents(uint componentCount) =>
            componentCount == 1 ? _intType : _module.TypeVector(_intType, componentCount);

        private uint FloatTypeForComponents(uint componentCount) =>
            componentCount == 1 ? _floatType : _module.TypeVector(_floatType, componentCount);

        private uint BuildFloatCoordinates(
            Gen5ImageControl image,
            int start,
            uint componentCount,
            bool cubeFaceCoordinates)
        {
            var components = new uint[checked((int)componentCount)];
            for (var component = 0; component < components.Length; component++)
            {
                components[component] = LoadImageFloatAddress(
                    image,
                    start + component);
            }

            // The face origin shifts the coordinates by one. Its derivative is zero.
            if (cubeFaceCoordinates && components.Length >= 2)
            {
                components[0] = _module.AddInstruction(SpirvOp.FSub, _floatType, components[0], Float(1));
                components[1] = _module.AddInstruction(SpirvOp.FSub, _floatType, components[1], Float(1));
                if (components.Length >= 3)
                {
                    var guestLayer = _module.AddInstruction(SpirvOp.ConvertFToU, _uintType, components[2]);
                    var padding = ShiftLeftLogical(ShiftRightLogical(guestLayer, UInt(3)), UInt(1));
                    var hostLayer = _module.AddInstruction(SpirvOp.ISub, _uintType, guestLayer, padding);
                    components[2] = _module.AddInstruction(SpirvOp.ConvertUToF, _floatType, hostLayer);
                }
            }

            if (componentCount == 1)
            {
                return components[0];
            }

            return _module.AddInstruction(
                SpirvOp.CompositeConstruct,
                _module.TypeVector(_floatType, componentCount),
                components);
        }

        private static int ImageAddressRegister(
            Gen5ImageControl image,
            int component) => image.A16 ? component / 2 : component;

        private static int ImageFullAddressSlots(Gen5ImageControl image) =>
            image.A16 ? 2 : 1;

        private static int AlignFullImageAddress(
            Gen5ImageControl image,
            int component) => image.A16 ? (component + 1) & ~1 : component;

        private uint LoadImageFloatAddress(Gen5ImageControl image, int component)
        {
            var raw = LoadV(image.GetAddressRegister(
                ImageAddressRegister(image, component)));
            if (!image.A16)
            {
                return Bitcast(_floatType, raw);
            }

            var unpacked = Ext(62, _vec2Type, raw);
            return _module.AddInstruction(
                SpirvOp.CompositeExtract,
                _floatType,
                unpacked,
                (uint)(component & 1));
        }

        private uint LoadImageIntegerAddress(Gen5ImageControl image, int component)
        {
            var raw = LoadV(image.GetAddressRegister(
                ImageAddressRegister(image, component)));
            if (!image.A16)
            {
                return raw;
            }

            return BitwiseAnd(
                ShiftRightLogical(raw, UInt((uint)((component & 1) * 16))),
                UInt(0xFFFF));
        }

        // A store's texel when the image's select is shader data (RuntimeImageSwizzle): the words of the components the
        // dmask enables, in data-register order (zero for the others), each moved to the physical channel its slot's map names
        // (a code xor its channel; 4 stores zero), as GetImageStoreSourceIndex places them for a select baked into the module.
        // The map's decode is of an entry load and constants, so it runs once per function; a store adds a pick and a select
        // per channel. The words are the bits the baked store writes, cast once.
        private static readonly uint HalfFloatStoreBitOffset =
            (uint)System.Numerics.BitOperations.TrailingZeroCount(RuntimeImageSwizzle.HalfFloatStoreBit);

        // The bits of a float bound for a 16-bit float format, as the console stores them: a finite value beyond the half
        // range becomes the largest half of its sign (65504) instead of the infinity a host conversion makes; infinity and
        // NaN pass unchanged.
        private uint SaturateToHalfRange(uint bits)
        {
            var magnitude = BitwiseAnd(bits, UInt(0x7FFF_FFFF));
            var beyond = LogicalAnd(
                UCmp(SpirvOp.UGreaterThan, magnitude, UInt(0x477F_E000)),
                UCmp(SpirvOp.ULessThan, magnitude, UInt(0x7F80_0000)));
            return SelectU(beyond, BitwiseOr(BitwiseAnd(bits, UInt(0x8000_0000)), UInt(0x477F_E000)), bits);
        }

        private uint RuntimeSwizzleStoreTexel(Gen5ImageControl image, SpirvImageResource resource)
        {
            var dmask = (image.Dmask & 0xFu) == 0 ? 1u : image.Dmask & 0xFu;
            var logical = new uint[4];
            var source = 0u;
            for (var component = 0; component < logical.Length; component++)
            {
                logical[component] = (dmask & (1u << component)) != 0 ? LoadImageStoreComponent(image, resource, source++) : UInt(0);
            }

            var words = _module.AddInstruction(SpirvOp.CompositeConstruct, _uvec4Type, logical);
            var slot = (uint)resource.SwizzleSlot;
            var map = LoadShaderDataDwordAtEntry(_request.Bindings.StorageImageSwizzlesDword + slot / 2);
            var physical = new uint[4];
            for (var channel = 0u; channel < 4; channel++)
            {
                var code = _module.AddInstruction(SpirvOp.BitFieldUExtract, _uintType, map, UInt(slot % 2 * 16 + channel * 3), UInt(3));
                if (channel != 0)
                {
                    code = _module.AddInstruction(SpirvOp.BitwiseXor, _uintType, code, UInt(channel));
                }

                var stored = _module.AddInstruction(SpirvOp.ULessThan, _boolType, code, UInt(4));
                var picked = _module.AddInstruction(SpirvOp.VectorExtractDynamic, _uintType, words, BitwiseAnd(code, UInt(3)));
                physical[channel] = _module.AddInstruction(SpirvOp.Select, _uintType, stored, picked, UInt(0));
            }

            if (resource.ComponentKind == ImageComponentKind.Float)
            {
                // The bound image has a 16-bit float format (RuntimeImageSwizzle.HalfFloatStoreBit): keep the console's range.
                var halfFloat = IsNotZero(_module.AddInstruction(SpirvOp.BitFieldUExtract, _uintType, map,
                    UInt(slot % 2 * 16 + HalfFloatStoreBitOffset), UInt(1)));
                for (var channel = 0; channel < physical.Length; channel++)
                {
                    physical[channel] = SelectU(halfFloat, SaturateToHalfRange(physical[channel]), physical[channel]);
                }
            }

            var texel = _module.AddInstruction(SpirvOp.CompositeConstruct, _uvec4Type, physical);
            return resource.ComponentKind == ImageComponentKind.Uint ? texel : Bitcast(resource.VectorType, texel);
        }

        private uint LoadImageStoreComponent(
            Gen5ImageControl image,
            SpirvImageResource resource,
            uint component)
        {
            if (!image.D16)
            {
                return LoadV(image.VectorData + component);
            }

            var packed = LoadV(image.VectorData + component / 2);
            if (resource.ComponentKind == ImageComponentKind.Float)
            {
                var unpacked = Ext(62, _vec2Type, packed);
                return Bitcast(
                    _uintType,
                    _module.AddInstruction(
                        SpirvOp.CompositeExtract,
                        _floatType,
                        unpacked,
                        component & 1));
            }

            var shifted = ShiftRightLogical(packed, UInt((component & 1) * 16));
            var low = BitwiseAnd(shifted, UInt(0xFFFF));
            if (resource.ComponentKind != ImageComponentKind.Sint)
            {
                return low;
            }

            return Bitcast(
                _uintType,
                _module.AddInstruction(
                    SpirvOp.BitFieldSExtract,
                    _intType,
                    Bitcast(_intType, low),
                    UInt(0),
                    UInt(16)));
        }

        private uint PackImageD16(
            SpirvImageResource resource,
            uint low,
            uint high)
        {
            if (resource.ComponentKind == ImageComponentKind.Float)
            {
                var pair = _module.AddInstruction(
                    SpirvOp.CompositeConstruct,
                    _vec2Type,
                    Bitcast(_floatType, low),
                    Bitcast(_floatType, high));
                return Ext(58, _uintType, pair);
            }

            return BitwiseOr(
                BitwiseAnd(low, UInt(0xFFFF)),
                ShiftLeftLogical(BitwiseAnd(high, UInt(0xFFFF)), UInt(16)));
        }

        private uint BuildIntegerCoordinates(
            Gen5ImageControl image,
            int start,
            uint componentCount)
        {
            var components = new uint[checked((int)componentCount)];
            for (var component = 0; component < components.Length; component++)
            {
                components[component] = Bitcast(
                    _intType,
                    LoadImageIntegerAddress(image, start + component));
            }

            if (componentCount == 1)
            {
                return components[0];
            }

            return _module.AddInstruction(
                SpirvOp.CompositeConstruct,
                ImageIntegerCoordinateType(componentCount),
                components);
        }

        // The hardware clamps the slice of an image read to the T#'s last layer, while Vulkan fetches zero past a view's
        // last layer. A 2D texture an array read is bound to (ResourceMaterializer.SampledArrayRead) is a one-layer view,
        // so a fetch with a nonzero slice reads its only layer, as on the hardware.
        private uint ClampFetchLayer(SpirvImageResource resource, uint image, uint coordinates, uint componentCount)
        {
            var vectorType = ImageIntegerCoordinateType(componentCount);
            var size = resource.Multisampled
                ? _module.AddInstruction(SpirvOp.ImageQuerySize, vectorType, image)
                : _module.AddInstruction(SpirvOp.ImageQuerySizeLod, vectorType, image, UInt(0));
            var layerComponent = componentCount - 1;
            var layers = Bitcast(_uintType, _module.AddInstruction(SpirvOp.CompositeExtract, _intType, size, layerComponent));
            var layer = Bitcast(_uintType, _module.AddInstruction(SpirvOp.CompositeExtract, _intType, coordinates, layerComponent));
            var lastLayer = _module.AddInstruction(SpirvOp.ISub, _uintType, layers, UInt(1));
            var clamped = Ext(38, _uintType, layer, lastLayer);
            return _module.AddInstruction(SpirvOp.CompositeInsert, vectorType, Bitcast(_intType, clamped), coordinates, layerComponent);
        }

        private uint ConstantSampleOffset(Gen5ImageControl image, int component, uint count)
        {
            var packed = LoadV(image.GetAddressRegister(ImageAddressRegister(image, component)));
            if (!_module.TryGetConstantValue(packed, out var word)) return 0;
            var values = new uint[count];
            for (int i = 0; i < values.Length; i++)
            {
                var offset = (int)(word >> (8 * i) << 26) >> 26;
                if (offset is < -8 or > 7) return 0; // Vulkan's guaranteed texel offset range.
                values[i] = _module.Constant(_intType, unchecked((uint)offset));
            }
            return count == 1 ? values[0] : _module.ConstantComposite(_module.TypeVector(_intType, count), values);
        }

        private uint BuildImageOffset(
            Gen5ImageControl image,
            int component,
            uint componentCount)
        {
            var packed = Bitcast(
                _intType,
                LoadV(image.GetAddressRegister(
                    ImageAddressRegister(image, component))));
            var components = new uint[checked((int)componentCount)];
            for (var index = 0; index < components.Length; index++)
            {
                components[index] = _module.AddInstruction(
                    SpirvOp.BitFieldSExtract,
                    _intType,
                    packed,
                    UInt((uint)(index * 8)),
                    UInt(6));
            }

            if (componentCount == 1)
            {
                return components[0];
            }

            return _module.AddInstruction(
                SpirvOp.CompositeConstruct,
                _module.TypeVector(_intType, componentCount),
                components);
        }

        private uint ApplyDynamicSampleOffset(
            SpirvImageResource resource,
            uint sampledImage,
            uint coordinates,
            uint texelOffset,
            uint lod)
        {
            var spatialComponentCount = ImageSpatialComponentCount(resource);
            var coordinateComponentCount =
                ImageCoordinateComponentCount(resource);
            var spatialIntegerType =
                spatialComponentCount == 1
                    ? _intType
                    : _module.TypeVector(_intType, spatialComponentCount);
            var spatialFloatType =
                spatialComponentCount == 1
                    ? _floatType
                    : _module.TypeVector(_floatType, spatialComponentCount);
            var queryComponentCount = resource.Arrayed
                ? coordinateComponentCount
                : spatialComponentCount;
            var queryIntegerType =
                queryComponentCount == 1
                    ? _intType
                    : _module.TypeVector(_intType, queryComponentCount);
            var image = ExtractImage(resource, sampledImage);
            var signedLod = _module.AddInstruction(
                SpirvOp.ConvertFToS,
                _intType,
                lod);
            var lodIsNegative = _module.AddInstruction(
                SpirvOp.SLessThan,
                _boolType,
                signedLod,
                _module.Constant(_intType, 0));
            var clampedLod = _module.AddInstruction(
                SpirvOp.Select,
                _intType,
                lodIsNegative,
                _module.Constant(_intType, 0),
                signedLod);
            var size = _module.AddInstruction(
                SpirvOp.ImageQuerySizeLod,
                queryIntegerType,
                image,
                clampedLod);
            if (resource.Arrayed)
            {
                if (spatialComponentCount == 1)
                {
                    size = _module.AddInstruction(
                        SpirvOp.CompositeExtract,
                        _intType,
                        size,
                        0u);
                }
                else
                {
                    var spatialSizeComponents =
                        new uint[checked((int)spatialComponentCount)];
                    for (uint component = 0;
                         component < spatialComponentCount;
                         component++)
                    {
                        spatialSizeComponents[component] = component;
                    }

                    size = _module.AddInstruction(
                        SpirvOp.VectorShuffle,
                        spatialIntegerType,
                        [size, size, .. spatialSizeComponents]);
                }
            }

            var sizeFloat = _module.AddInstruction(
                SpirvOp.ConvertSToF,
                spatialFloatType,
                size);
            var offsetFloat = _module.AddInstruction(
                SpirvOp.ConvertSToF,
                spatialFloatType,
                texelOffset);
            var normalizedOffset = _module.AddInstruction(
                SpirvOp.FDiv,
                spatialFloatType,
                offsetFloat,
                sizeFloat);
            if (!resource.Arrayed)
            {
                return _module.AddInstruction(
                    SpirvOp.FAdd,
                    spatialFloatType,
                    coordinates,
                    normalizedOffset);
            }

            var arrayOffsetComponents =
                new uint[checked((int)coordinateComponentCount)];
            for (uint component = 0;
                 component < spatialComponentCount;
                 component++)
            {
                arrayOffsetComponents[component] =
                    spatialComponentCount == 1
                        ? normalizedOffset
                        : _module.AddInstruction(
                            SpirvOp.CompositeExtract,
                            _floatType,
                            normalizedOffset,
                            component);
            }
            arrayOffsetComponents[coordinateComponentCount - 1] = Float(0);
            var arrayOffset = _module.AddInstruction(
                SpirvOp.CompositeConstruct,
                _module.TypeVector(_floatType, coordinateComponentCount),
                arrayOffsetComponents);
            return _module.AddInstruction(
                SpirvOp.FAdd,
                _module.TypeVector(_floatType, coordinateComponentCount),
                coordinates,
                arrayOffset);
        }

        private bool TryEmitExport(
            Gen5ShaderInstruction instruction,
            Gen5ExportControl export,
            out string error)
        {
            error = string.Empty;
            if (instruction.Sources.Count < 4)
            {
                error = "missing export sources";
                return false;
            }

            if (_stage == Gen5SpirvStage.Pixel)
            {
                // RDNA2 EXP.VM communicates the current EXEC mask even for a
                // NULL export or an MRT not bound by this host pass. Record it
                // before resolving the data target; the final VM export wins.
                if (export.ValidMask && _pixelValidMaskActive != 0)
                {
                    Store(_pixelValidMaskActive, Load(_boolType, _exec));
                }

                if (export.Target == 8)
                {
                    if (_pixelStencilReference != 0 && (export.EnableMask & 2) != 0)
                    {
                        EmitExecConditional(() =>
                        {
                            var reference = export.Compressed
                                ? ShiftRightLogical(LoadV(instruction.Sources[0].Value), UInt(16))
                                : LoadV(instruction.Sources[1].Value);
                            Store(_pixelStencilReference, Bitcast(_intType, BitwiseAnd(reference, UInt(255))));
                        });
                    }
                    if (_pixelDepthOutput != 0 && (export.EnableMask & 1) != 0)
                    {
                        var depth = Bitcast(_floatType, LoadV(instruction.Sources[0].Value));
                        Store(_pixelDepthOutput, _module.AddInstruction(SpirvOp.Select, _floatType,
                            Load(_boolType, _exec), depth, Load(_floatType, _pixelDepthOutput)));
                    }
                    return true;
                }

                if (!_pixelOutputs.TryGetValue(export.Target, out var output))
                {
                    return true;
                }

                if (_reachedPixelExport != 0)
                {
                    Store(_reachedPixelExport, _module.ConstantBool(true));
                }

                var values = new uint[4];
                for (var component = 0; component < 4; component++)
                {
                    var enabled = (export.EnableMask & (1u << component)) != 0;
                    if (!enabled)
                    {
                        var outputComponent = (uint)component;
                        if (!output.ComponentMapping.IsIdentity)
                        {
                            for (var physicalComponent = 0u; physicalComponent < 4; physicalComponent++)
                            {
                                if (output.ComponentMapping.Map(physicalComponent) == component)
                                {
                                    outputComponent = physicalComponent;
                                    break;
                                }
                            }
                        }

                        values[component] = _module.AddInstruction(
                            SpirvOp.CompositeExtract,
                            output.Kind switch
                            {
                                Gen5PixelOutputKind.Uint => _uintType,
                                Gen5PixelOutputKind.Sint => _intType,
                                _ => _floatType,
                            },
                            Load(output.Type, output.Variable),
                            outputComponent);
                        continue;
                    }

                    if (export.Compressed)
                    {
                        if (output.Kind == Gen5PixelOutputKind.Float)
                        {
                            values[component] = output.ExportFormat is Gen5PixelExportFormat.Unorm16 or Gen5PixelExportFormat.Snorm16
                                ? LoadNormalizedExportComponent(instruction, component, output.ExportFormat == Gen5PixelExportFormat.Snorm16)
                                : LoadCompressedExportComponent(instruction, component);
                        }
                        else
                        {
                            var packed = LoadV(instruction.Sources[component >> 1].Value);
                            var signed = output.Kind == Gen5PixelOutputKind.Sint;
                            values[component] = _module.AddInstruction(
                                signed ? SpirvOp.BitFieldSExtract : SpirvOp.BitFieldUExtract,
                                signed ? _intType : _uintType,
                                signed ? Bitcast(_intType, packed) : packed,
                                UInt((uint)(component & 1) * 16),
                                UInt(16));
                        }
                        continue;
                    }

                    var raw = LoadV(instruction.Sources[component].Value);
                    values[component] = output.Kind switch
                    {
                        Gen5PixelOutputKind.Uint => raw,
                        Gen5PixelOutputKind.Sint => Bitcast(_intType, raw),
                        _ => Bitcast(_floatType, raw),
                    };
                }

                var vector = _module.AddInstruction(
                    SpirvOp.CompositeConstruct,
                    output.Type,
                    values);
                if (output.Kind == Gen5PixelOutputKind.Float &&
                    PixelExportVgprAddressMatches() &&
                    uint.TryParse(
                        Environment.GetEnvironmentVariable(
                            "SHARPEMU_FORCE_PIXEL_EXPORT_VGPR_BASE"),
                        out var debugVgprBase))
                {
                    var registerBase = debugVgprBase + export.Target * 4;
                    vector = _module.AddInstruction(
                        SpirvOp.CompositeConstruct,
                        output.Type,
                        Bitcast(_floatType, LoadV(registerBase)),
                        Bitcast(_floatType, LoadV(registerBase + 1)),
                        Bitcast(_floatType, LoadV(registerBase + 2)),
                        Bitcast(_floatType, LoadV(registerBase + 3)));
                }
                if (output.Kind == Gen5PixelOutputKind.Float &&
                    PixelExportVgprAddressMatches() &&
                    uint.TryParse(
                        Environment.GetEnvironmentVariable(
                            "SHARPEMU_FORCE_PIXEL_EXPORT_PACK_VGPR_BASE"),
                        out var debugPackVgprBase))
                {
                    var registerBase = debugPackVgprBase + export.Target * 4;
                    var lowPair = _module.AddInstruction(
                        SpirvOp.CompositeConstruct,
                        _vec2Type,
                        TruncateFloat32ForPack(Bitcast(_floatType, LoadV(registerBase))),
                        TruncateFloat32ForPack(Bitcast(_floatType, LoadV(registerBase + 1))));
                    var highPair = _module.AddInstruction(
                        SpirvOp.CompositeConstruct,
                        _vec2Type,
                        TruncateFloat32ForPack(Bitcast(_floatType, LoadV(registerBase + 2))),
                        TruncateFloat32ForPack(Bitcast(_floatType, LoadV(registerBase + 3))));
                    var unpackedLow = Ext(62, _vec2Type, Ext(58, _uintType, lowPair));
                    var unpackedHigh = Ext(62, _vec2Type, Ext(58, _uintType, highPair));
                    vector = _module.AddInstruction(
                        SpirvOp.CompositeConstruct,
                        output.Type,
                        _module.AddInstruction(
                            SpirvOp.CompositeExtract,
                            _floatType,
                            unpackedLow,
                            0),
                        _module.AddInstruction(
                            SpirvOp.CompositeExtract,
                            _floatType,
                            unpackedLow,
                            1),
                        _module.AddInstruction(
                            SpirvOp.CompositeExtract,
                            _floatType,
                            unpackedHigh,
                            0),
                        _module.AddInstruction(
                            SpirvOp.CompositeExtract,
                            _floatType,
                            unpackedHigh,
                            1));
                }
                if (_forcePixelMagenta && PixelExportDebugAddressMatches())
                {
                    vector = output.Kind switch
                    {
                        Gen5PixelOutputKind.Float =>
                            _module.AddInstruction(
                                SpirvOp.CompositeConstruct,
                                output.Type,
                                Float(1f),
                                Float(0f),
                                Float(1f),
                                Float(1f)),
                        Gen5PixelOutputKind.Sint =>
                            _module.AddInstruction(
                                SpirvOp.CompositeConstruct,
                                output.Type,
                                Bitcast(_intType, UInt(1)),
                                Bitcast(_intType, UInt(0)),
                                Bitcast(_intType, UInt(1)),
                                Bitcast(_intType, UInt(1))),
                        _ =>
                            _module.AddInstruction(
                                SpirvOp.CompositeConstruct,
                                output.Type,
                                UInt(1),
                                UInt(0),
                                UInt(1),
                                UInt(1)),
                    };
                }
                var logicalVector = vector;
                if (output.ComponentMapping != Gen5ColorComponentMapping.Identity)
                {
                    vector = _module.AddInstruction(
                        SpirvOp.VectorShuffle,
                        output.Type,
                        vector,
                        vector,
                        output.ComponentMapping.Map(0),
                        output.ComponentMapping.Map(1),
                        output.ComponentMapping.Map(2),
                        output.ComponentMapping.Map(3));
                }
                if (Environment.GetEnvironmentVariable(
                        "SHARPEMU_FORCE_TITLE_EXPORT_EXEC") == "1" &&
                    _request.Program.Address == 0x0000000500781200ul)
                {
                    Store(_exec, _module.ConstantBool(true));
                    StoreS64(
                        126,
                        _module.Constant64(_ulongType, 1));
                }
                vector = _module.AddInstruction(
                    SpirvOp.Select,
                    output.Type,
                    Load(_boolType, _exec),
                    vector,
                    Load(output.Type, output.Variable));
                Store(output.Variable, vector);
                if (output.DualSourceAlphaVariable != 0)
                {
                    var alpha = _module.AddInstruction(
                        SpirvOp.VectorShuffle,
                        output.Type,
                        logicalVector,
                        logicalVector,
                        3,
                        3,
                        3,
                        3);
                    alpha = _module.AddInstruction(
                        SpirvOp.Select,
                        output.Type,
                        Load(_boolType, _exec),
                        alpha,
                        Load(output.Type, output.DualSourceAlphaVariable));
                    Store(output.DualSourceAlphaVariable, alpha);
                }

                return true;
            }

            if (_stage == Gen5SpirvStage.Mesh)
            {
                return TryEmitMeshExport(instruction, export, out error);
            }

            if (!HasVertexOutputs)
            {
                return true;
            }

            uint outputVariable;
            if (export.Target is >= 12 and < 16)
            {
                if (export.Target != 12)
                {
                    EmitAuxPositionExport(instruction, export);
                    return true;
                }

                outputVariable = _positionOutput;
            }
            else if (export.Target is >= 32 and < 64 &&
                     _vertexOutputs.TryGetValue(export.Target - 32, out var parameter))
            {
                outputVariable = parameter;
            }
            else
            {
                return true;
            }

            if (export.Target >= 32 && IsPackedParameter(export.Target - 32))
                return TryEmitPackedParameterExport(instruction, export, outputVariable, out error);

            var components = new uint[4];
            for (var component = 0; component < 4; component++)
            {
                components[component] = (export.EnableMask & (1u << component)) != 0
                    ? export.Compressed
                        ? LoadCompressedExportComponent(instruction, component)
                        : Bitcast(
                            _floatType,
                            LoadV(instruction.Sources[component].Value))
                    : Float(component == 3 ? 1f : 0f);
            }

            var outputValue = _module.AddInstruction(
                SpirvOp.CompositeConstruct,
                _vec4Type,
                components);
            if (export.Target == 12 && _request.ClipSpace.Enabled)
            {
                outputValue = ConvertPositionToClipSpace(outputValue);
            }
            if (_request.Program.Address == 0x0000000500780000ul &&
                export.Target is >= 32 and < 36 &&
                Environment.GetEnvironmentVariable(
                    "SHARPEMU_FORCE_TITLE_VERTEX_OUTPUTS_ONE") == "1")
            {
                outputValue = _module.AddInstruction(
                    SpirvOp.CompositeConstruct,
                    _vec4Type,
                    Float(1f),
                    Float(1f),
                    Float(1f),
                    Float(1f));
            }
            outputValue = _module.AddInstruction(
                SpirvOp.Select,
                _vec4Type,
                Load(_boolType, _exec),
                outputValue,
                Load(_vec4Type, outputVariable));
            Store(outputVariable, outputValue);
            if (export.Target == 12 && _invalidPositionClipDistance != uint.MaxValue)
            {
                var equal = _module.AddInstruction(
                    SpirvOp.FOrdEqual,
                    _module.TypeVector(_boolType, 4),
                    outputValue,
                    _module.ConstantNull(_vec4Type));
                var invalid = _module.AddInstruction(SpirvOp.All, _boolType, equal);
                // A zero position has an undefined perspective divide. Collapse its primitive
                // to the remaining edge, as the guest's clipping-error cull does.
                var distance = _module.AddInstruction(
                    SpirvOp.Select, _floatType, invalid, Float(-1f), Float(0f));
                StoreDistanceConditional(_clipDistanceOutput, _invalidPositionClipDistance, distance);
            }
            return true;
        }

        private readonly record struct PositionExportComponent(
            uint ClipDistance,
            uint CullDistance,
            bool PointSize,
            bool Layer,
            bool Viewport);

        private static PositionExportComponent DecodePositionExportComponent(
            uint control,
            uint positionIndex,
            uint component)
        {
            if (positionIndex == 0 || component >= 4)
            {
                return new(uint.MaxValue, uint.MaxValue, false, false, false);
            }

            var slot = positionIndex - 1;
            var vector = 3u;
            for (var index = 0u; index < 3; index++)
            {
                if ((control & (1u << (int)(21 + index))) == 0)
                {
                    continue;
                }

                if (slot == 0)
                {
                    vector = index;
                    break;
                }

                slot--;
            }

            if (vector == 3)
            {
                return new(uint.MaxValue, uint.MaxValue, false, false, false);
            }

            if (vector == 0)
            {
                return new(
                    uint.MaxValue,
                    uint.MaxValue,
                    component == 0 && (control & (1u << 16)) != 0,
                    component == 2 && (control & (1u << 18)) != 0,
                    component == 2 && (control & (1u << 19)) != 0);
            }

            var scalar = (vector - 1) * 4 + component;
            var lower = scalar == 0 ? 0u : (1u << (int)scalar) - 1u;
            var clip = control & 0xffu;
            var cull = (control >> 8) & 0xffu;
            return new(
                (clip & (1u << (int)scalar)) != 0
                    ? (uint)System.Numerics.BitOperations.PopCount(clip & lower)
                    : uint.MaxValue,
                (cull & (1u << (int)scalar)) != 0
                    ? (uint)System.Numerics.BitOperations.PopCount(cull & lower)
                    : uint.MaxValue,
                false,
                false,
                false);
        }

        private void DeclareAuxPositionOutputs()
        {
            var (needPointSize, needLayer, needViewport, clipCount, cullCount) = ScanAuxPositionOutputs(_request.Program, _request.PositionExportControl);
            if (_request.SupportsClipDistance && clipCount + cullCount < 8 &&
                _request.Program.Instructions.Any(static instruction =>
                    instruction.Control is Gen5ExportControl { Target: 12, EnableMask: not 0 }))
            {
                // Use a separate plane so auxiliary position exports keep their own distances.
                _invalidPositionClipDistance = clipCount++;
            }

            if (needPointSize)
            {
                _pointSizeOutput = DeclareBuiltInOutput(
                    _floatType,
                    SpirvBuiltIn.PointSize,
                    "gl_PointSize");
            }
            if (needLayer || needViewport)
            {
                _module.AddExtension("SPV_EXT_shader_viewport_index_layer");
                _module.AddCapability(SpirvCapability.ShaderViewportIndexLayerExt);
            }
            if (needLayer)
            {
                _layerOutput = DeclareBuiltInOutput(
                    _uintType,
                    SpirvBuiltIn.Layer,
                    "gl_Layer");
            }
            if (needViewport)
            {
                _viewportIndexOutput = DeclareBuiltInOutput(
                    _uintType,
                    SpirvBuiltIn.ViewportIndex,
                    "gl_ViewportIndex");
            }
            if (clipCount != 0)
            {
                _module.AddCapability(SpirvCapability.ClipDistance);
                _clipDistanceCount = clipCount;
                _clipDistanceOutput = DeclareBuiltInOutput(
                    _module.TypeArray(_floatType, clipCount),
                    SpirvBuiltIn.ClipDistance,
                    "gl_ClipDistance");
            }
            if (cullCount != 0)
            {
                _module.AddCapability(SpirvCapability.CullDistance);
                _cullDistanceCount = cullCount;
                _cullDistanceOutput = DeclareBuiltInOutput(
                    _module.TypeArray(_floatType, cullCount),
                    SpirvBuiltIn.CullDistance,
                    "gl_CullDistance");
            }
        }

        // The outputs the program's exports to the auxiliary position targets (13 to 15) write.
        internal static AuxiliaryPositionOutputs ScanAuxPositionOutputs(Gen5ShaderProgram program, uint control)
        {
            var needPointSize = false;
            var needLayer = false;
            var needViewport = false;
            var clipCount = 0u;
            var cullCount = 0u;

            foreach (var export in program.Instructions
                         .Select(static instruction => instruction.Control)
                         .OfType<Gen5ExportControl>()
                         .Where(static export => export.Target is >= 13 and < 16))
            {
                var positionIndex = export.Target - 12;
                for (var component = 0u; component < 4; component++)
                {
                    if ((export.EnableMask & (1u << (int)component)) == 0)
                    {
                        continue;
                    }

                    var output = DecodePositionExportComponent(
                        control,
                        positionIndex,
                        component);
                    needPointSize |= output.PointSize;
                    needLayer |= output.Layer;
                    needViewport |= output.Viewport;
                    if (output.ClipDistance != uint.MaxValue)
                    {
                        clipCount = Math.Max(clipCount, output.ClipDistance + 1);
                    }
                    if (output.CullDistance != uint.MaxValue)
                    {
                        cullCount = Math.Max(cullCount, output.CullDistance + 1);
                    }
                }
            }

            return new(needPointSize, needLayer, needViewport, clipCount, cullCount);
        }

        private uint DeclareBuiltInOutput(
            uint type,
            SpirvBuiltIn builtIn,
            string name)
        {
            var pointer = _module.TypePointer(SpirvStorageClass.Output, type);
            var variable = _module.AddGlobalVariable(pointer, SpirvStorageClass.Output);
            _module.AddName(variable, name);
            _module.AddDecoration(
                variable,
                SpirvDecoration.BuiltIn,
                (uint)builtIn);
            _interfaces.Add(variable);
            return variable;
        }

        private void InitializeDistanceOutput(uint variable, uint count)
        {
            if (variable == 0)
            {
                return;
            }

            var pointerType = _module.TypePointer(SpirvStorageClass.Output, _floatType);
            for (var index = 0u; index < count; index++)
            {
                var pointer = _module.AddInstruction(
                    SpirvOp.AccessChain,
                    pointerType,
                    variable,
                    UInt(index));
                Store(pointer, Float(0f));
            }
        }

        private uint ExtractViewportIndex(uint miscZ) =>
            _module.AddInstruction(SpirvOp.BitFieldUExtract, _uintType, miscZ, UInt(16), UInt(4));

        private void EmitAuxPositionExport(
            Gen5ShaderInstruction instruction,
            Gen5ExportControl export)
        {
            var positionIndex = export.Target - 12;
            for (var component = 0u; component < 4; component++)
            {
                if ((export.EnableMask & (1u << (int)component)) == 0)
                {
                    continue;
                }

                var output = DecodePositionExportComponent(
                    _request.PositionExportControl,
                    positionIndex,
                    component);
                if (!output.PointSize &&
                    !output.Layer &&
                    !output.Viewport &&
                    output.ClipDistance == uint.MaxValue &&
                    output.CullDistance == uint.MaxValue)
                {
                    continue;
                }

                var raw = export.Compressed
                    ? Bitcast(
                        _uintType,
                        LoadCompressedExportComponent(instruction, (int)component))
                    : LoadV(instruction.Sources[(int)component].Value);
                if (output.Layer && _layerOutput != 0)
                {
                    StoreConditional(
                        _layerOutput,
                        BitwiseAnd(raw, UInt(0x7ff)),
                        _uintType);
                }
                if (output.Viewport && _viewportIndexOutput != 0)
                {
                    StoreConditional(_viewportIndexOutput, ExtractViewportIndex(raw), _uintType);
                }

                var value = Bitcast(_floatType, raw);
                if (output.PointSize && _pointSizeOutput != 0)
                {
                    StoreConditional(_pointSizeOutput, value, _floatType);
                }
                StoreDistanceConditional(
                    _clipDistanceOutput,
                    output.ClipDistance,
                    value);
                StoreDistanceConditional(
                    _cullDistanceOutput,
                    output.CullDistance,
                    value);
            }
        }

        private void StoreDistanceConditional(
            uint variable,
            uint index,
            uint value)
        {
            if (variable == 0 || index == uint.MaxValue)
            {
                return;
            }

            var pointer = _module.AddInstruction(
                SpirvOp.AccessChain,
                _module.TypePointer(SpirvStorageClass.Output, _floatType),
                variable,
                UInt(index));
            StoreConditional(pointer, value, _floatType);
        }

        private void StoreConditional(uint variable, uint value, uint type)
        {
            var selected = _module.AddInstruction(
                SpirvOp.Select,
                type,
                Load(_boolType, _exec),
                value,
                Load(type, variable));
            Store(variable, selected);
        }

        private uint ConvertPositionToClipSpace(uint position)
        {
            var transform = _request.ClipSpace;
            var components = new uint[4];
            for (var component = 0u; component < 4; component++)
            {
                components[component] = _module.AddInstruction(
                    SpirvOp.CompositeExtract,
                    _floatType,
                    position,
                    component);
            }

            components[0] = ConvertClipCoordinate(
                components[0],
                transform.ScaleX,
                transform.OffsetX,
                transform.HalfExtentX);
            components[1] = ConvertClipCoordinate(
                components[1],
                transform.ScaleY,
                transform.OffsetY,
                transform.HalfExtentY);
            return _module.AddInstruction(
                SpirvOp.CompositeConstruct,
                _vec4Type,
                components);
        }

        private uint ConvertClipCoordinate(
            uint coordinate,
            float scale,
            float offset,
            float halfExtent)
        {
            var window = _module.AddInstruction(
                SpirvOp.FMul,
                _floatType,
                coordinate,
                Float(scale));
            var biased = _module.AddInstruction(
                SpirvOp.FAdd,
                _floatType,
                window,
                Float(offset));
            var divided = _module.AddInstruction(
                SpirvOp.FDiv,
                _floatType,
                biased,
                Float(halfExtent));
            return _module.AddInstruction(
                SpirvOp.FSub,
                _floatType,
                divided,
                Float(1f));
        }

        private bool PixelExportDebugAddressMatches()
        {
            var addressFilter = Environment.GetEnvironmentVariable(
                "SHARPEMU_FORCE_PIXEL_EXPORT_ADDRESS");
            if (string.IsNullOrWhiteSpace(addressFilter))
            {
                return true;
            }

            var span = addressFilter.AsSpan();
            if (span.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                span = span[2..];
            }

            return ulong.TryParse(
                       span,
                       System.Globalization.NumberStyles.HexNumber,
                       System.Globalization.CultureInfo.InvariantCulture,
                       out var address) &&
                   _request.Program.Address == address;
        }

        private bool PixelImageCaptureAddressMatches()
        {
            var addressFilter = Environment.GetEnvironmentVariable(
                "SHARPEMU_CAPTURE_PIXEL_IMAGE_ADDRESS");
            if (string.IsNullOrWhiteSpace(addressFilter))
            {
                return false;
            }

            var span = addressFilter.AsSpan();
            if (span.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                span = span[2..];
            }

            return ulong.TryParse(
                       span,
                       System.Globalization.NumberStyles.HexNumber,
                       System.Globalization.CultureInfo.InvariantCulture,
                       out var address) &&
                   _request.Program.Address == address;
        }

        private void CapturePixelVgprs(Gen5ShaderInstruction instruction)
        {
            if (_stage != Gen5SpirvStage.Pixel ||
                !PixelVgprCaptureAddressMatches() ||
                !uint.TryParse(
                    Environment.GetEnvironmentVariable(
                        "SHARPEMU_CAPTURE_PIXEL_VGPR_PC"),
                    out var capturePc) ||
                instruction.Pc != capturePc)
            {
                return;
            }

            var sourceText = Environment.GetEnvironmentVariable(
                "SHARPEMU_CAPTURE_PIXEL_VGPR_SOURCES");
            if (string.IsNullOrWhiteSpace(sourceText))
            {
                return;
            }

            var destinationBase = 248u;
            if (uint.TryParse(
                    Environment.GetEnvironmentVariable(
                        "SHARPEMU_CAPTURE_PIXEL_VGPR_DEST_BASE"),
                    out var requestedDestinationBase))
            {
                destinationBase = requestedDestinationBase;
            }

            var sources = sourceText.Split(
                ',',
                StringSplitOptions.RemoveEmptyEntries |
                StringSplitOptions.TrimEntries);
            if (sources.Length is 0 or > 4 ||
                destinationBase > 252 ||
                destinationBase + (uint)sources.Length > 256)
            {
                return;
            }

            for (var index = 0; index < sources.Length; index++)
            {
                if (!uint.TryParse(sources[index], out var source) ||
                    source >= 256)
                {
                    return;
                }
            }

            for (var index = 0; index < sources.Length; index++)
            {
                _ = uint.TryParse(sources[index], out var source);
                StoreV(
                    destinationBase + (uint)index,
                    LoadV(source),
                    guardWithExec:
                        Environment.GetEnvironmentVariable(
                            "SHARPEMU_CAPTURE_PIXEL_VGPR_IGNORE_EXEC") != "1");
            }
        }

        private bool PixelVgprCaptureAddressMatches()
        {
            var addressFilter = Environment.GetEnvironmentVariable(
                "SHARPEMU_CAPTURE_PIXEL_VGPR_ADDRESS");
            if (string.IsNullOrWhiteSpace(addressFilter))
            {
                return false;
            }

            var span = addressFilter.AsSpan();
            if (span.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                span = span[2..];
            }

            return ulong.TryParse(
                       span,
                       System.Globalization.NumberStyles.HexNumber,
                       System.Globalization.CultureInfo.InvariantCulture,
                       out var address) &&
                   _request.Program.Address == address;
        }

        private void CapturePixelVgprPoints(Gen5ShaderInstruction instruction)
        {
            if (_stage != Gen5SpirvStage.Pixel ||
                !PixelVgprCaptureAddressMatches())
            {
                return;
            }

            var captureText = Environment.GetEnvironmentVariable(
                "SHARPEMU_CAPTURE_PIXEL_VGPR_POINTS");
            if (string.IsNullOrWhiteSpace(captureText))
            {
                return;
            }

            foreach (var capture in captureText.Split(
                         ',',
                         StringSplitOptions.RemoveEmptyEntries |
                         StringSplitOptions.TrimEntries))
            {
                var fields = capture.Split(':');
                if (fields.Length != 3 ||
                    !uint.TryParse(fields[0], out var pc) ||
                    !uint.TryParse(fields[1], out var source) ||
                    !uint.TryParse(fields[2], out var destination) ||
                    pc != instruction.Pc || source >= 256 || destination >= 256)
                {
                    continue;
                }

                StoreV(
                    destination,
                    LoadV(source),
                    guardWithExec:
                        Environment.GetEnvironmentVariable(
                            "SHARPEMU_CAPTURE_PIXEL_VGPR_IGNORE_EXEC") != "1");
            }
        }

        private void MarkPixelPath(Gen5ShaderInstruction instruction)
        {
            if (_stage != Gen5SpirvStage.Pixel ||
                !PixelVgprCaptureAddressMatches())
            {
                return;
            }

            var markerText = Environment.GetEnvironmentVariable(
                "SHARPEMU_MARK_PIXEL_PCS");
            if (string.IsNullOrWhiteSpace(markerText))
            {
                return;
            }

            foreach (var marker in markerText.Split(
                         ',',
                         StringSplitOptions.RemoveEmptyEntries |
                         StringSplitOptions.TrimEntries))
            {
                var separator = marker.IndexOf(':');
                if (separator <= 0 || separator == marker.Length - 1 ||
                    !uint.TryParse(marker.AsSpan(0, separator), out var pc) ||
                    !uint.TryParse(marker.AsSpan(separator + 1), out var register) ||
                    pc != instruction.Pc || register >= 256)
                {
                    continue;
                }

                StoreV(
                    register,
                    Bitcast(_uintType, Float(1)),
                    guardWithExec: false);
            }
        }

        private void CapturePixelExec(Gen5ShaderInstruction instruction)
        {
            if (_stage != Gen5SpirvStage.Pixel ||
                !PixelVgprCaptureAddressMatches())
            {
                return;
            }

            var captureText = Environment.GetEnvironmentVariable(
                "SHARPEMU_CAPTURE_PIXEL_EXEC_PCS");
            if (string.IsNullOrWhiteSpace(captureText))
            {
                return;
            }

            foreach (var capture in captureText.Split(
                         ',',
                         StringSplitOptions.RemoveEmptyEntries |
                         StringSplitOptions.TrimEntries))
            {
                var separator = capture.IndexOf(':');
                if (separator <= 0 || separator == capture.Length - 1 ||
                    !uint.TryParse(capture.AsSpan(0, separator), out var pc) ||
                    !uint.TryParse(capture.AsSpan(separator + 1), out var register) ||
                    pc != instruction.Pc || register >= 256)
                {
                    continue;
                }

                var value = _module.AddInstruction(
                    SpirvOp.Select,
                    _floatType,
                    Load(_boolType, _exec),
                    Float(1),
                    Float(0));
                StoreV(
                    register,
                    Bitcast(_uintType, value),
                    guardWithExec: false);
            }
        }

        private bool PixelExportVgprAddressMatches()
        {
            var addressFilter = Environment.GetEnvironmentVariable(
                "SHARPEMU_FORCE_PIXEL_EXPORT_VGPR_ADDRESS");
            if (string.IsNullOrWhiteSpace(addressFilter))
            {
                return PixelExportDebugAddressMatches();
            }

            var span = addressFilter.AsSpan();
            if (span.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                span = span[2..];
            }

            return ulong.TryParse(
                       span,
                       System.Globalization.NumberStyles.HexNumber,
                       System.Globalization.CultureInfo.InvariantCulture,
                       out var address) &&
                   _request.Program.Address == address;
        }

        // A compressed export to a UNORM16 or SNORM16 format carries two normalized 16-bit values per register.
        private uint LoadNormalizedExportComponent(Gen5ShaderInstruction instruction, int component, bool signed)
        {
            var packed = LoadV(instruction.Sources[component >> 1].Value);
            var code = _module.AddInstruction(SpirvOp.BitFieldUExtract, _uintType, packed, UInt((uint)(component & 1) * 16), UInt(16));
            if (!signed)
                return Bitcast(_floatType, SpirvNormalized.DecodeMagnitude(_module, _glsl, code, UInt(16)));

            var negative = IsNotZero(BitwiseAnd(code, UInt(0x8000)));
            var absolute = SelectU(negative, Ext(38, _uintType, ISubU(UInt(0x10000), code), UInt(32767)), code);
            var magnitude = SpirvNormalized.DecodeMagnitude(_module, _glsl, absolute, UInt(15));
            return Bitcast(_floatType, BitwiseOr(magnitude, SelectU(negative, UInt(0x80000000), UInt(0))));
        }

        private uint LoadCompressedExportComponent(
            Gen5ShaderInstruction instruction,
            int component)
        {
            // The last lexical pack can be skipped or masked. The VGPR contains the value
            // selected by the executed path, including writes that did not come from a pack.
            if ((_overridePackedExport || Environment.GetEnvironmentVariable("SHARPEMU_TRACE_PACKED_EXPORT") == "1") &&
                TryLoadPackedHalfExportComponent(
                    instruction,
                    component,
                    out var shadowValue))
            {
                return shadowValue;
            }

            var packed = LoadV(instruction.Sources[component >> 1].Value);
            var unpacked = Ext(62, _vec2Type, packed);
            return _module.AddInstruction(
                SpirvOp.CompositeExtract,
                _floatType,
                unpacked,
                (uint)(component & 1));
        }

        private bool TryLoadPackedHalfExportComponent(
            Gen5ShaderInstruction exportInstruction,
            int component,
            out uint value)
        {
            value = 0;
            var packedSource = exportInstruction.Sources[component >> 1];
            var tracePackedExport =
                Environment.GetEnvironmentVariable("SHARPEMU_TRACE_PACKED_EXPORT") == "1" &&
                TraceShaderAddressMatches("SHARPEMU_TRACE_PACKED_EXPORT_ADDRESS");
            if (tracePackedExport)
            {
                Console.Error.WriteLine(
                    $"[AGC][PACKED-EXPORT] exp_pc=0x{exportInstruction.Pc:X} " +
                    $"component={component} source={packedSource.Kind}:" +
                    $"{packedSource.Value}");
                if (component == 0 && exportInstruction.Pc == 0x630)
                {
                    foreach (var decoded in _request.Program.Instructions.Where(
                                 static decoded => decoded.Pc <= 0x640))
                    {
                        Console.Error.WriteLine(
                            $"[AGC][TITLE-IR] 0x{decoded.Pc:X4} " +
                            $"{decoded.Opcode} dst=[" +
                            string.Join(',', decoded.Destinations) +
                            "] src=[" +
                            string.Join(',', decoded.Sources) + "] words=[" +
                            string.Join(',', decoded.Words.Select(static word => $"{word:X8}")) +
                            "] ctrl=" + decoded.Control);
                    }
                }
            }
            if (packedSource.Kind != Gen5OperandKind.VectorRegister)
            {
                if (tracePackedExport)
                {
                    Console.Error.WriteLine(
                        "[AGC][PACKED-EXPORT] rejected: source is not a VGPR");
                }
                return false;
            }

            for (var index = _request.Program.Instructions.Count - 1; index >= 0; index--)
            {
                var candidate = _request.Program.Instructions[index];
                if (candidate.Pc >= exportInstruction.Pc)
                {
                    continue;
                }

                if (exportInstruction.Pc - candidate.Pc > 128)
                {
                    break;
                }

                if (!candidate.Destinations.Any(destination =>
                        destination.Kind == Gen5OperandKind.VectorRegister &&
                        destination.Value == packedSource.Value))
                {
                    continue;
                }

                if (tracePackedExport)
                {
                    Console.Error.WriteLine(
                        $"[AGC][PACKED-EXPORT] nearest_pc=0x{candidate.Pc:X} " +
                        $"opcode={candidate.Opcode} distance=" +
                        $"{exportInstruction.Pc - candidate.Pc}");
                }

                if (candidate.Opcode != "VCvtPkrtzF16F32" ||
                    candidate.Sources.Count < 2)
                {
                    if (tracePackedExport)
                    {
                        Console.Error.WriteLine(
                            "[AGC][PACKED-EXPORT] rejected: nearest writer is " +
                            candidate.Opcode);
                    }
                    return false;
                }

                if (!_overridePackedExport)
                {
                    return false;
                }
                var packedPointer = PackedHalfPointer(packedSource.Value);
                if (Environment.GetEnvironmentVariable(
                        "SHARPEMU_FORCE_PACKED_EXPORT_STORE_ONE") == "1" &&
                    _request.Program.Address == 0x0000000500781200ul)
                {
                    Store(
                        packedPointer,
                        _module.AddInstruction(
                            SpirvOp.CompositeConstruct,
                            _vec2Type,
                            Float(1f),
                            Float(1f)));
                }

                var packedPair = Load(
                    _vec2Type,
                    packedPointer);
                value = _module.AddInstruction(
                    SpirvOp.CompositeExtract,
                    _floatType,
                    packedPair,
                    (uint)(component & 1));
                if (Environment.GetEnvironmentVariable(
                        "SHARPEMU_FORCE_PACKED_EXPORT_ONE") == "1")
                {
                    value = Float(1f);
                }
                if (tracePackedExport)
                {
                    Console.Error.WriteLine(
                        "[AGC][PACKED-EXPORT] selected shadow pair");
                }
                return true;
            }

            if (tracePackedExport)
            {
                Console.Error.WriteLine(
                    "[AGC][PACKED-EXPORT] rejected: no nearby writer");
            }
            return false;
        }

        private bool TraceShaderAddressMatches(string environmentVariable)
        {
            var filter = Environment.GetEnvironmentVariable(environmentVariable);
            if (string.IsNullOrWhiteSpace(filter))
            {
                return true;
            }

            var span = filter.AsSpan();
            if (span.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                span = span[2..];
            }

            return ulong.TryParse(
                       span,
                       System.Globalization.NumberStyles.HexNumber,
                       System.Globalization.CultureInfo.InvariantCulture,
                       out var address) &&
                   _request.Program.Address == address;
        }

        // The ObjPrimID write: VGT_OBJECT_ID (shader data) plus the primitive index when asked. It is stored at entry,
        // so a fragment the program discards writes nothing, like any color output.
        private void EmitObjectIdOutput()
        {
            if (_objectIdOutput is not { } output)
            {
                return;
            }

            var value = LoadShaderDataDword(UInt(_request.Bindings.ObjectIdDword));
            if (_objectIdPrimitiveInput != 0)
            {
                value = IAdd(value, Bitcast(_uintType, Load(_intType, _objectIdPrimitiveInput)));
            }

            var vector = output.Kind switch
            {
                Gen5PixelOutputKind.Float => _module.AddInstruction(SpirvOp.CompositeConstruct, output.Type,
                    Bitcast(_floatType, value), Float(0f), Float(0f), Float(0f)),
                Gen5PixelOutputKind.Sint => _module.AddInstruction(SpirvOp.CompositeConstruct, output.Type,
                    Bitcast(_intType, value), Bitcast(_intType, UInt(0)), Bitcast(_intType, UInt(0)), Bitcast(_intType, UInt(0))),
                _ => _module.AddInstruction(SpirvOp.CompositeConstruct, output.Type, value, UInt(0), UInt(0), UInt(0)),
            };
            Store(output.Variable, vector);
        }

        private uint GetPixelOutputType(Gen5PixelOutputKind kind) =>
            kind switch
            {
                Gen5PixelOutputKind.Uint => _uvec4Type,
                Gen5PixelOutputKind.Sint => _module.TypeVector(_intType, 4),
                _ => _vec4Type,
            };

        private uint LoadBufferWord(int binding, uint dwordAddress, bool volatileAccess = false)
        {
            // robustBufferAccess2 reads zero past the view's range, as the selects below do. A view ends on a whole dword
            // (StorageBufferViewRange), so the device bounds the load where ArrayLength does; a length of zero leaves both
            // unbounded. A table-block buffer is read through its device address, which robust access does not bound.
            if (_request.RobustBufferAccess2 && !_request.Bindings.UsesTableBlock)
            {
                return Load(_uintType, BufferWordPointer(binding, RobustDwordIndex(dwordAddress)), volatileAccess);
            }

            var inRange = IsBufferWordInRange(binding, dwordAddress);
            var safeAddress = _module.AddInstruction(
                SpirvOp.Select,
                _uintType,
                inRange,
                dwordAddress,
                UInt(0));
            var value = Load(_uintType, BufferWordPointer(binding, safeAddress), volatileAccess);
            return _module.AddInstruction(
                SpirvOp.Select,
                _uintType,
                inRange,
                value,
                UInt(0));
        }

        // A robust load's dword index stays below 2^30: NVIDIA's robust access takes the byte offset modulo 2^32, so a larger
        // index would read the view's start instead of zero. From 0x3FFFFFFF on an index is past every view (at most 2^32 - 1
        // bytes), so the clamp changes no result, and it folds away when the index cannot pass it (a byte address >> 2).
        private uint RobustDwordIndex(uint dwordIndex) => Ext(38, _uintType, dwordIndex, UInt(0x3FFF_FFFF));

        // The packed memory-offset byte of this buffer, loaded at entry.
        private uint ApplyGuestBufferByteBias(int binding, uint byteAddress) =>
            IAdd(byteAddress, CapturedBufferValue(_bufferBiasValues, binding) ?? Load(_uintType, RuntimeBufferBiasPointer(binding)));

        private void StoreBufferWord(int binding, uint dwordAddress, uint value)
        {
            if (_request.RobustBufferAccess2 && !_request.Bindings.UsesTableBlock && !_request.Bindings.UsesBufferLengths)
                Store(BufferWordPointer(binding, RobustDwordIndex(dwordAddress)), value);
            else
                EmitConditional(IsBufferWordInRange(binding, dwordAddress), () => Store(BufferWordPointer(binding, dwordAddress), value));
        }

        // A GLC DWORDX2 access: one 64-bit access when it is aligned and inside the pair view, else two dword accesses.
        private void LoadBufferPair(int binding, uint dwordAddress, uint register)
        {
            if (_request.Bindings.UsesTableBlock)
            {
                var address = TableBufferByteAddress(binding, dwordAddress);
                EmitConditional(
                    IsTablePairInRange(binding, dwordAddress, address),
                    () =>
                    {
                        var pair = _module.AddInstruction(SpirvOp.Load, _uvec2Type, TablePairPointer(address), 2u, 8u);
                        StoreV(register, _module.AddInstruction(SpirvOp.CompositeExtract, _uintType, pair, 0));
                        StoreV(register + 1, _module.AddInstruction(SpirvOp.CompositeExtract, _uintType, pair, 1));
                    },
                    () =>
                    {
                        StoreV(register, LoadBufferWord(binding, dwordAddress));
                        StoreV(register + 1, LoadBufferWord(binding, IAdd(dwordAddress, UInt(1))));
                    });
                return;
            }

            var pairIndex = ShiftRightLogical(dwordAddress, UInt(1));
            EmitConditional(
                IsBufferPairInRange(binding, dwordAddress, pairIndex),
                () =>
                {
                    var pair = Load(_uvec2Type, BufferPairPointer(binding, pairIndex), volatileAccess: true);
                    StoreV(register, _module.AddInstruction(SpirvOp.CompositeExtract, _uintType, pair, 0));
                    StoreV(register + 1, _module.AddInstruction(SpirvOp.CompositeExtract, _uintType, pair, 1));
                },
                () =>
                {
                    StoreV(register, LoadBufferWord(binding, dwordAddress, volatileAccess: true));
                    StoreV(register + 1, LoadBufferWord(binding, IAdd(dwordAddress, UInt(1)), volatileAccess: true));
                });
        }

        private void StoreBufferPair(int binding, uint dwordAddress, uint low, uint high)
        {
            if (_request.Bindings.UsesTableBlock)
            {
                var address = TableBufferByteAddress(binding, dwordAddress);
                EmitConditional(
                    IsTablePairInRange(binding, dwordAddress, address),
                    () =>
                    {
                        _module.AddStatement(SpirvOp.Store, TablePairPointer(address),
                            _module.AddInstruction(SpirvOp.CompositeConstruct, _uvec2Type, low, high), 2u, 8u);
                    },
                    () =>
                    {
                        StoreBufferWord(binding, dwordAddress, low);
                        StoreBufferWord(binding, IAdd(dwordAddress, UInt(1)), high);
                    });
                return;
            }

            var pairIndex = ShiftRightLogical(dwordAddress, UInt(1));
            EmitConditional(
                IsBufferPairInRange(binding, dwordAddress, pairIndex),
                () =>
                {
                    Store(
                        BufferPairPointer(binding, pairIndex),
                        _module.AddInstruction(SpirvOp.CompositeConstruct, _uvec2Type, low, high));
                },
                () =>
                {
                    StoreBufferWord(binding, dwordAddress, low);
                    StoreBufferWord(binding, IAdd(dwordAddress, UInt(1)), high);
                });
        }

        private uint IsBufferPairInRange(int binding, uint dwordAddress, uint pairIndex)
        {
            var buffer = _module.AddInstruction(
                SpirvOp.AccessChain,
                _storagePairBlockPointer,
                _globalBufferPairs,
                UInt((uint)binding));
            var length = _module.AddInstruction(SpirvOp.ArrayLength, _uintType, buffer, 0);
            return LogicalAnd(
                _module.AddInstruction(SpirvOp.IEqual, _boolType, BitwiseAnd(dwordAddress, UInt(1)), UInt(0)),
                _module.AddInstruction(SpirvOp.ULessThan, _boolType, pairIndex, length));
        }

        private uint BufferPairPointer(int binding, uint pairIndex) =>
            _module.AddInstruction(
                SpirvOp.AccessChain,
                _storageUvec2Pointer,
                _globalBufferPairs,
                UInt((uint)binding),
                UInt(0),
                pairIndex);

        private uint IsBufferWordInRange(int binding, uint dwordAddress)
        {
            if (_request.Bindings.UsesTableBlock)
            {
                return _module.AddInstruction(SpirvOp.ULessThan, _boolType, dwordAddress, TableBufferLength(binding));
            }

            // Large sparse GNM bindings can exceed 2 GiB. Some drivers return zero
            // for OpArrayLength on them; retain bounds checks using the bound view's size.
            if (_request.Bindings.UsesBufferLengths)
                return _module.AddInstruction(SpirvOp.ULessThan, _boolType, dwordAddress,
                    LoadShaderDataDword(UInt(_request.Bindings.BufferLengthsDword + (uint)binding)));
            var buffer = _module.AddInstruction(
                SpirvOp.AccessChain,
                _storageBlockPointer,
                _globalBuffers,
                UInt((uint)binding));
            var length = _module.AddInstruction(
                SpirvOp.ArrayLength,
                _uintType,
                buffer,
                0);
            // NVIDIA's driver reports a length of zero for a storage binding over 2 GiB, though its loads read the
            // memory. A bound view holds at least a dword, so zero is an unknown length: robust buffer access bounds
            // those accesses.
            return LogicalOr(
                _module.AddInstruction(SpirvOp.IEqual, _boolType, length, UInt(0)),
                _module.AddInstruction(
                    SpirvOp.ULessThan,
                    _boolType,
                    dwordAddress,
                    length));
        }

        // The device address of a dword of a table-block buffer.
        private uint TableBufferByteAddress(int binding, uint dwordAddress) =>
            IAdd64(
                CapturedBufferValue(_bufferBaseValues, binding) ?? Load(_ulongType, TableBufferBasePointer(binding)),
                ShiftLeftLogical64(Widen(dwordAddress), ULong(2)));

        private uint BufferWordPointer(int binding, uint dwordAddress) =>
            _request.Bindings.UsesTableBlock ? TableBufferWordPointer(binding, dwordAddress) :
            _module.AddInstruction(
                SpirvOp.AccessChain,
                _storageUintPointer,
                _globalBuffers,
                UInt((uint)binding),
                UInt(0),
                dwordAddress);

        private uint DeclareFunctionUint(uint initializer)
        {
            var variable = _module.AddGlobalVariable(_privateUintPointer, SpirvStorageClass.Private, initializer);
            _interfaces.Add(variable);
            return variable;
        }

        // Without subgroup operations each invocation is a one-lane wave, so a V_WRITELANE to
        // lane N > 0 used to be dropped and V_READLANE returned lane 0. Compilers spill SGPRs
        // (EXEC included) to VGPR lanes like this; restoring the wrong EXEC made waterfall
        // loops spin until the dispatcher guard. Only VGPRs that are also read back get slots.
        private List<(uint Register, uint Lane)> FindLaneSpillSlots()
        {
            var slots = new List<(uint Register, uint Lane)>();
            var ownsLaneZero = !UsesSubgroupOperations();
            var readRegisters = _request.Program.Instructions
                .Where(static instruction => instruction.Opcode == "VReadlaneB32" &&
                    instruction.Sources.Count > 0 &&
                    instruction.Sources[0].Kind == Gen5OperandKind.VectorRegister)
                .Select(static instruction => instruction.Sources[0].Value)
                .ToHashSet();
            foreach (var instruction in _request.Program.Instructions)
            {
                if (instruction.Opcode == "VWritelaneB32" &&
                    TryGetVectorDestination(instruction, out var register) &&
                    readRegisters.Contains(register) &&
                    TryGetConstantLane(instruction, out var lane) &&
                    (lane != 0 || !ownsLaneZero) &&
                    !slots.Contains((register, lane)))
                {
                    slots.Add((register, lane));
                }
            }

            return slots;
        }

        private HashSet<uint>? _spillReloads;

        // Whether the constant-lane V_READLANE at pc reads a lane that its V_WRITELANE spill wrote last on every path to it;
        // a body that serves several sites needs that at every site's copy.
        private bool ReloadsItsSpill(uint pc)
        {
            _spillReloads ??= FindSpillReloads();
            return _spillReloads.Contains(pc) &&
                (_sharedCalls is not { } shared || !shared.TryGetSitePcs(pc, out var sitePcs) || sitePcs.All(_spillReloads.Contains));
        }

        // The constant-lane V_READLANEs of spill slots whose lane, on every path from the entry, was last written by a
        // constant-lane V_WRITELANE to that lane. Any other write that may reach the register (an ALU or memory result, a
        // V_WRITELANE through a lane register, a relative move) and every call or computed jump leave the lane to the
        // register, as does a block the graph reaches only through such a jump.
        private HashSet<uint> FindSpillReloads()
        {
            var reloads = new HashSet<uint>();
            if (_laneSpillSlots.Count == 0)
            {
                return reloads;
            }

            // A vector write can invalidate every spill in its register. Track the lanes as bits so the
            // instruction's destinations are checked once per spill register, even when it holds many spills.
            var registers = _laneSpillSlots.Keys.Select(static slot => slot.Register).Distinct().ToArray();
            var tracked = new ulong[registers.Length];
            foreach (var (register, lane) in _laneSpillSlots.Keys)
            {
                tracked[Array.IndexOf(registers, register)] |= 1UL << (int)lane;
            }
            var instructions = AnalysisProgram.Instructions;
            var graph = Ir.IrControlFlowGraph.Build(instructions, Ir.Gen5IrBranchResolver.Instance);
            var blocks = new List<Gen5ShaderInstruction>[graph.Blocks.Count];
            for (var block = 0; block < blocks.Length; block++)
            {
                blocks[block] = [];
            }

            foreach (var instruction in instructions)
            {
                if (graph.BlockOf(instruction.Pc) is var block and >= 0)
                {
                    blocks[block].Add(instruction);
                }
            }

            // Per block, the slots whose spill is the last write on every path out of it; every slot until shown otherwise.
            var leaving = new ulong[blocks.Length][];
            for (var block = 0; block < blocks.Length; block++)
            {
                leaving[block] = tracked.ToArray();
            }

            for (var changed = true; changed;)
            {
                changed = false;
                for (var block = 0; block < blocks.Length; block++)
                {
                    var state = Entering(block);
                    foreach (var instruction in blocks[block])
                    {
                        Apply(instruction, state, null);
                    }

                    if (!state.AsSpan().SequenceEqual(leaving[block]))
                    {
                        leaving[block] = state;
                        changed = true;
                    }
                }
            }

            for (var block = 0; block < blocks.Length; block++)
            {
                var state = Entering(block);
                foreach (var instruction in blocks[block])
                {
                    Apply(instruction, state, reloads);
                }
            }

            return reloads;

            ulong[] Entering(int block)
            {
                var state = new ulong[registers.Length];
                var predecessors = graph.Predecessors[block];
                if (block == 0 || predecessors.Count == 0)
                {
                    return state;
                }

                tracked.CopyTo(state, 0);
                foreach (var predecessor in predecessors)
                {
                    for (var index = 0; index < state.Length; index++)
                    {
                        state[index] &= leaving[predecessor][index];
                    }
                }

                return state;
            }

            void Apply(Gen5ShaderInstruction instruction, ulong[] state, HashSet<uint>? found)
            {
                if (instruction.Opcode == "VReadlaneB32")
                {
                    if (found is not null && instruction.Sources is [{ Kind: Gen5OperandKind.VectorRegister } source, ..] &&
                        TryGetConstantLane(instruction, out var readLane) && Array.IndexOf(registers, source.Value) is var read and >= 0 &&
                        (state[read] & (1UL << (int)readLane)) != 0)
                    {
                        found.Add(instruction.Pc);
                    }

                    return;
                }

                if (instruction.Opcode is "SSetpcB64" or "SSwappcB64" or "SCbranchCallMismatch" ||
                    instruction.Control is ShaderCallMatchControl or ShaderCallEntryControl or ShaderCallFaultControl or
                        ShaderCallGroupControl or ShaderLinkedBranchControl)
                {
                    Array.Clear(state);
                    return;
                }

                var spill = instruction.Opcode == "VWritelaneB32" && TryGetVectorDestination(instruction, out var register) &&
                    TryGetConstantLane(instruction, out var lane) ? (register, lane) : ((uint Register, uint Lane)?)null;
                for (var index = 0; index < registers.Length; index++)
                {
                    if (spill is { } written && written.Register == registers[index])
                    {
                        state[index] |= tracked[index] & (1UL << (int)written.Lane);
                    }
                    else if (state[index] != 0 && MayWriteVectorRegister(instruction, registers[index]))
                    {
                        state[index] = 0;
                    }
                }
            }
        }

        // Conservative: an ALU result is one register, two for a 64-bit one and up to four for the multi-SAD ops; a memory
        // result can be up to 16; a relative move may write any register.
        private static bool MayWriteVectorRegister(Gen5ShaderInstruction instruction, uint register)
        {
            var opcode = instruction.Opcode;
            if (opcode.StartsWith("VMovrel", StringComparison.Ordinal) && opcode != "VMovrelsB32" ||
                opcode.Contains("Raw", StringComparison.Ordinal))
            {
                return true;
            }

            var width = instruction.Encoding is Gen5ShaderEncoding.Vop1 or Gen5ShaderEncoding.Vop2 or Gen5ShaderEncoding.Vop3 or
                Gen5ShaderEncoding.Vop3p or Gen5ShaderEncoding.Vopc or Gen5ShaderEncoding.Vintrp
                ? opcode.Contains("sad", StringComparison.Ordinal) ? 4u : opcode.Contains("64", StringComparison.Ordinal) ? 2u : 1u
                : 16u;
            bool Covers(uint first) => register >= first && register - first < width;
            for (var index = 0; index < instruction.Destinations.Count; index++)
            {
                var destination = instruction.Destinations[index];
                if (destination.Kind == Gen5OperandKind.VectorRegister && Covers(destination.Value))
                    return true;
            }
            return instruction.Control switch
            {
                Gen5ImageControl image => Covers(image.VectorData),
                Gen5RayIntersectControl ray => Covers(ray.VectorData),
                Gen5BufferMemoryControl buffer => Covers(buffer.VectorData),
                Gen5GlobalMemoryControl global => Covers(global.DestinationVectorRegister),
                _ => false,
            };
        }

        // The lane select operand (source 1) of V_READLANE/V_WRITELANE when it is a constant.
        private bool TryGetConstantLane(Gen5ShaderInstruction instruction, out uint lane)
        {
            lane = 0;
            if (instruction.Sources.Count < 2)
            {
                return false;
            }

            var operand = instruction.Sources[1];
            uint value;
            if (operand.Kind == Gen5OperandKind.LiteralConstant)
            {
                value = operand.Value;
            }
            else if (operand.Kind != Gen5OperandKind.EncodedConstant ||
                     !TryDecodeInlineConstant(operand.Value, out value))
            {
                return false;
            }

            lane = value & SpillLaneMask;
            return true;
        }

        // RDNA wave32 decodes only lane bits [4:0], so lane 63 names lane 31 there.
        private uint LaneSelectMask => _waveLaneCount - 1;

        // A spill slot is named by the guest lane. A graphics request is built as wave32 even for a wave64 program, whose
        // compiler spills to lanes past 31: folding them would put lane 52 in lane 20's slot (Ghost of Yotei's eye shader
        // spills its WQM EXEC to lane 20 and a compare mask to lane 52, and the reload of the first read the second).
        private uint SpillLaneMask => _stage is Gen5SpirvStage.Compute or Gen5SpirvStage.Mesh ? LaneSelectMask : 63u;

        private uint ReadLaneSpillSlot(Gen5ShaderInstruction instruction, uint selectedLane, uint value)
        {
            if (instruction.Sources[0].Kind != Gen5OperandKind.VectorRegister)
            {
                return value;
            }

            var register = instruction.Sources[0].Value;
            if (TryGetConstantLane(instruction, out var lane))
            {
                return _laneSpillSlots.TryGetValue((register, lane), out var slot) ? Load(_uintType, slot) : value;
            }

            // A graphics read folds its lane to the host wave; the slot keeps the guest lane.
            var guestLane = SpillLaneMask == LaneSelectMask
                ? selectedLane
                : BitwiseAnd(GetRawSource(instruction, 1), UInt(SpillLaneMask));
            return SelectLaneSpillSlot(register, guestLane, value);
        }

        // Folds the spill slots of register into value: selected lane == slot lane reads the slot.
        private uint SelectLaneSpillSlot(uint register, uint selectedLane, uint value)
        {
            foreach (var ((slotRegister, slotLane), variable) in _laneSpillSlots)
            {
                if (slotRegister != register)
                {
                    continue;
                }

                var isSlotLane = _module.AddInstruction(SpirvOp.IEqual, _boolType, selectedLane, UInt(slotLane));
                value = _module.AddInstruction(SpirvOp.Select, _uintType, isSlotLane, Load(_uintType, variable), value);
            }

            return value;
        }

        private uint ScalarPointer(uint register)
        {
            if (register >= ScalarRegisterCount)
            {
                throw new InvalidOperationException($"Scalar register s{register} is outside the register file.");
            }

            return RegisterVariable(_scalarRegisterVariables, register, "s");
        }

        private uint RegisterVariable(Dictionary<uint, uint> variables, uint register, string prefix)
        {
            if (!variables.TryGetValue(register, out var variable))
            {
                variable = _module.AddGlobalVariable(_privateUintPointer, SpirvStorageClass.Private, _module.ConstantNull(_uintType));
                _interfaces.Add(variable);
                _module.AddName(variable, $"{prefix}{register}");
                variables.Add(register, variable);
            }

            return variable;
        }

        private uint RuntimeBufferBiasPointer(int binding) =>
            _module.AddInstruction(
                SpirvOp.AccessChain,
                _privateUintPointer,
                _runtimeBufferBiases,
                UInt(checked((uint)binding)));

        // The stride an indexed access multiplies its index by, from the binding's V# at run time.
        private uint RuntimeBufferStride(int binding) =>
            _runtimeBufferStrides != 0 && (uint)binding < _request.Bindings.BufferStrideCount
                ? CapturedBufferValue(_bufferStrideValues, binding) ?? Load(_uintType, RuntimeBufferStridePointer(binding))
                : throw new ResourcePlanException(
                    $"buffer binding {binding} is indexed, but the layout carries {_request.Bindings.BufferStrideCount} buffer strides");

        private uint RuntimeBufferStridePointer(int binding) =>
            _module.AddInstruction(
                SpirvOp.AccessChain,
                _privateUintPointer,
                _runtimeBufferStrides,
                UInt(checked((uint)binding)));

        private uint VectorPointer(uint register)
        {
            if (_vectorRegisters != 0 && (_stage == Gen5SpirvStage.Mesh || InRelativeRange(register)))
                return VectorArrayElement(UInt(_stage == Gen5SpirvStage.Mesh ? register : register - _dynamicVectorRange.First));

            if (register >= VectorRegisterCount)
            {
                throw new InvalidOperationException($"Vector register v{register} is outside the register file.");
            }

            return RegisterVariable(CurrentVectorRegisterVariables(), register, CurrentVectorRegisterPrefix());
        }

        private bool InRelativeRange(uint register) =>
            register >= _dynamicVectorRange.First && register <= _dynamicVectorRange.Last;

        private uint VectorArrayElement(uint index) => _module.AddInstruction(SpirvOp.AccessChain, _privateUintPointer,
            _pairedLanes && _laneHalf == 1 ? _upperRelativeVectors : _vectorRegisters, index);

        // Every register a relative access can reach: from the lowest V_MOVREL* base to past the
        // highest register the program names (a multi-dword result may extend beyond its listed
        // first register). An index outside it reads zero and writes nothing.
        private static (uint First, uint Last) DynamicVectorRange(Gen5ShaderProgram program)
        {
            var first = VectorRegisterCount - 1;
            var last = 0u;
            foreach (var instruction in program.Instructions)
            {
                foreach (var operand in instruction.Sources.Concat(instruction.Destinations))
                {
                    if (operand.Kind == Gen5OperandKind.VectorRegister)
                    {
                        last = Math.Max(last, operand.Value);
                        if (instruction.Opcode.StartsWith("VMovrel", StringComparison.Ordinal))
                        {
                            first = Math.Min(first, operand.Value);
                        }
                    }
                }
            }

            last = Math.Min(last + 8, VectorRegisterCount - 1);
            return (Math.Min(first, last), last);
        }

        private uint RelativeVectorPointer(uint registerIndex, out uint inRange)
        {
            var offset = ISubU(registerIndex, UInt(_dynamicVectorRange.First));
            inRange = _module.AddInstruction(SpirvOp.ULessThan, _boolType, offset,
                UInt(_dynamicVectorRange.Last - _dynamicVectorRange.First + 1));
            // Keep even the discarded load or unchanged store inside the private array.
            var index = _stage == Gen5SpirvStage.Mesh ? registerIndex : offset;
            return VectorArrayElement(_module.AddInstruction(SpirvOp.Select, _uintType, inRange, index, UInt(0)));
        }

        private uint LoadVDynamic(uint registerIndex)
        {
            if (_readRelativeRegister != 0)
            {
                var reader = UsesUpperVectorRegisters ? _readUpperRelativeRegister : _readRelativeRegister;
                return _module.AddInstruction(SpirvOp.FunctionCall, _uintType, reader, registerIndex);
            }
            var pointer = RelativeVectorPointer(registerIndex, out var inRange);
            return _module.AddInstruction(SpirvOp.Select, _uintType, inRange, Load(_uintType, pointer), UInt(0));
        }

        // With only indexed reads, every written register still has a fixed location. Keep them
        // independent and share one indexed read across all callers, including outlined guest calls.
        private void EmitRelativeRegisterReader(uint reader, Dictionary<uint, uint> registers)
        {
            if (reader == 0) return;
            const uint dontInline = 2;
            _module.BeginFunction(_uintType, _module.TypeFunction(_uintType, _uintType), dontInline, reader);
            _module.AddName(reader, reader == _readRelativeRegister ? "readRelativeRegister" : "readUpperRelativeRegister");
            var index = _module.AddFunctionParameter(_uintType);
            _module.AddLabel();
            var fallback = _module.AllocateId();
            var cases = registers.Where(entry => InRelativeRange(entry.Key))
                .Select(entry => (Register: entry.Key, Pointer: entry.Value, Label: _module.AllocateId())).ToArray();
            var operands = new List<uint> { index, fallback };
            foreach (var entry in cases)
            {
                operands.Add(entry.Register);
                operands.Add(entry.Label);
            }
            _module.AddStatement(SpirvOp.SelectionMerge, fallback, 0);
            _module.AddStatement(SpirvOp.Switch, operands.ToArray());
            foreach (var entry in cases)
            {
                _module.AddLabel(entry.Label);
                _module.AddStatement(SpirvOp.ReturnValue, Load(_uintType, entry.Pointer));
            }
            _module.AddLabel(fallback);
            _module.AddStatement(SpirvOp.ReturnValue, UInt(0));
            _module.EndFunction();
        }

        private void StoreVDynamic(uint registerIndex, uint value)
        {
            _savedLaneValues.Clear();
            var pointer = RelativeVectorPointer(registerIndex, out var active);
            if (!_execKnownFull) active = LogicalAnd(active, Load(_boolType, _exec));
            if (_executingWave != 0) active = LogicalAnd(active, _executingWave);
            // A branch, not a select between the value and the element's old value: NVIDIA's compiler (610.88) loses other
            // constant-index elements of the array after that read-modify-write through a selected index.
            EmitConditional(active, () => Store(pointer, value));
        }

        private uint PackedHalfPointer(uint register) =>
            _module.AddInstruction(
                SpirvOp.AccessChain,
                _privateVec2Pointer,
                PackedHalfRegisters(),
                UInt(register));

        // Declared on first use when Private. AMD's compiler keeps an unused 4 KiB private
        // array as a named .bss global: two stages then fail to link, and the driver copies
        // the NOBITS section as file data and reads past the end of the ELF.
        private uint IterationGuard()
        {
            if (_iterationGuard == 0)
            {
                _iterationGuard = _module.AddGlobalVariable(
                    _privateUintPointer,
                    SpirvStorageClass.Private,
                    _module.Constant(_uintType, 0));
                _interfaces.Add(_iterationGuard);
                _module.AddName(_iterationGuard, "pcGuard");
            }

            return _iterationGuard;
        }

        // One counter per loop, declared on first use and stored 0 on entry by the caller.
        private uint NewLoopGuard()
        {
            var guard = _module.AddGlobalVariable(
                _privateUintPointer,
                SpirvStorageClass.Private,
                _module.Constant(_uintType, 0));
            _interfaces.Add(guard);
            _module.AddName(guard, $"pcGuard{_loopGuardCount++}");
            return guard;
        }

        private int _loopGuardCount;

        private static readonly bool TraceTitleShaderState =
            Environment.GetEnvironmentVariable("SHARPEMU_TRACE_TITLE_SHADER_STATE") == "1";

        private uint PackedHalfRegisters()
        {
            if (_packedHalfRegisters != 0)
            {
                return _packedHalfRegisters;
            }

            var arrayType = _module.TypeArray(_vec2Type, VectorRegisterCount);
            _packedHalfRegisters = _module.AddGlobalVariable(
                _module.TypePointer(SpirvStorageClass.Private, arrayType),
                SpirvStorageClass.Private,
                _module.ConstantNull(arrayType));
            _interfaces.Add(_packedHalfRegisters);
            _module.AddName(_packedHalfRegisters, "vgprPackedHalf");
            if (_pairedMeshLanes)
                _meshLaneRegisters[_logicalHalf] = _meshLaneRegisters[_logicalHalf] with
                {
                    PackedHalves = _packedHalfRegisters,
                };
            return _packedHalfRegisters;
        }

        // Programs wait on these counters, so they must run. Without a device clock each read moves a
        // per-invocation counter 2^32 ahead, which ends any wait for a 32-bit number of ticks.
        private uint ReadShaderClock()
        {
            if (_request.SupportsShaderDeviceClock)
            {
                _module.AddCapability(SpirvCapability.ShaderClockKhr);
                _module.AddExtension("SPV_KHR_shader_clock");
                return _module.AddInstruction(SpirvOp.ReadClockKhr, _ulongType, UInt(1));
            }

            if (_steppedClock == 0)
            {
                _steppedClock = _module.AddGlobalVariable(
                    _module.TypePointer(SpirvStorageClass.Private, _ulongType), SpirvStorageClass.Private, ULong(0));
                _module.AddName(_steppedClock, "steppedClock");
                _interfaces.Add(_steppedClock);
            }

            var value = Load(_ulongType, _steppedClock);
            Store(_steppedClock, IAdd64(value, ULong(1UL << 32)));
            return value;
        }

        private uint LoadS(uint register) =>
            _scalarSnapshot is { } snapshot && snapshot.TryGetValue(register, out var value)
                ? value
                : Load(_uintType, ScalarPointer(register));

        private uint LoadV(uint register) => Load(_uintType, VectorPointer(register));

        private void StoreS(uint register, uint value)
        {
            if (_executingWave != 0) value = GuardCooperativeUint(value, LoadS(register));
            Store(ScalarPointer(register), value);
            if (_pairedMeshLanes && register is 106 or 107 or 126 or 127)
            {
                UpdatePairedMeshPredicate(register, value);
            }
            else if (register is 106 or 107)
            {
                if (_waveLaneCount != 32 || register == 106)
                {
                    UpdateLaneMaskFlag(106);
                }
            }
            else if (register is 126 or 127)
            {
                if (_waveLaneCount != 32 || register == 126)
                {
                    UpdateLaneMaskFlag(126);
                }
            }
        }

        // In wave32 a lane mask is its low register alone (VCC_HI and EXEC_HI are ordinary SGPRs),
        // so the lane's bit is tested on one dword instead of a composed 64-bit mask.
        private uint IsLaneSetInMaskRegisters(uint lowRegister)
        {
            var low = Load(_uintType, ScalarPointer(lowRegister));
            if (_waveLaneCount != 32)
            {
                var high = Load(_uintType, ScalarPointer(lowRegister + 1));
                return IsWaveMaskActive(BitwiseOr64(
                    _module.AddInstruction(SpirvOp.UConvert, _ulongType, low),
                    ShiftLeftLogical64(
                        _module.AddInstruction(SpirvOp.UConvert, _ulongType, high),
                        _module.Constant64(_ulongType, 32))));
            }

            var laneBit = _subgroupInvocationIdInput == 0
                ? UInt(1)
                : ShiftLeftLogical(UInt(1), GuestWaveLane());
            return IsNotZero(BitwiseAnd(low, laneBit));
        }

        // SHARPEMU_EXEC_GUARD_ELISION=0 guards every vector register write with EXEC again.
        private static readonly bool ExecGuardElision = !string.Equals(
            Environment.GetEnvironmentVariable("SHARPEMU_EXEC_GUARD_ELISION"), "0", StringComparison.Ordinal);

        private IReadOnlySet<uint>? _execFullPcs;

        // Set while an instruction that starts with every EXEC lane set is emitted: its vector
        // register writes need no EXEC guard, so the old values need not stay live until them.
        private bool _execKnownFull;

        // Set while a GLC load or store is emitted. A GLC load reads past the wave's cache, so every dword it reads, on each
        // path (bound or device-address buffer, raw, sub-dword or formatted), is a volatile load made where the guest makes
        // it: the word may be one another thread group writes (a look-back over other groups' status and sums). A GLC
        // access through a device address uses a Coherent word (DeviceWordPointer).
        private bool _glcLoad;
        private bool _glcStore;

        private static bool IsGlcAccess(Gen5ShaderInstruction instruction, string kind) =>
            instruction.Control is Gen5BufferMemoryControl { Glc: true } or Gen5GlobalMemoryControl { Glc: true } &&
            instruction.Opcode.Contains(kind, StringComparison.Ordinal);

        private bool IsExecKnownFull(uint pc)
        {
            if (!ExecGuardElision || !_request.EnableExecGuardElision || _pairedLanes || _pixelExecExcludesHelpers || _partialExecAtEntry)
            {
                return false;
            }

            _execFullPcs ??= Ir.Gen5ExecFullAnalysis.Analyze(AnalysisProgram, wave32: _waveLaneCount == 32);
            return _execFullPcs.Contains(pc);
        }

        private Ir.Gen5ExecSubsetAnalysis? _execSubsets;

        // Whether a vector register write at writePc set the register in every lane active at readPc: EXEC is full at the
        // write, or EXEC at the read is a subset of EXEC at the write, and no lane outside EXEC (a paired half or a pixel
        // helper) can become active. Unlike IsExecKnownFull it does not depend on guard elision being enabled.
        private bool VectorWriteCoversRead(uint writePc, uint readPc)
        {
            if (_pairedLanes || _pixelExecExcludesHelpers)
            {
                return false;
            }

            // Gen5ExecFullAnalysis takes EXEC as full at entry. In a partial group whose program writes EXEC
            // (_canExpandLaunchMask, fixed before DeclareModule asks for the relative-move offsets), "full" is only the
            // launch mask: a lane off at launch can be enabled later without having seen the write. The subset proof,
            // which compares with the EXEC the write ran with, still holds.
            if (!_canExpandLaunchMask)
            {
                _execFullPcs ??= Ir.Gen5ExecFullAnalysis.Analyze(AnalysisProgram, wave32: _waveLaneCount == 32);
                if (_execFullPcs.Contains(writePc))
                {
                    return true;
                }
            }

            _execSubsets ??= new Ir.Gen5ExecSubsetAnalysis(AnalysisProgram, wave32: _waveLaneCount == 32);
            return _execSubsets.Covers(writePc, readPc);
        }

        private static readonly bool ExecSelectElimination = !string.Equals(
            Environment.GetEnvironmentVariable("SHARPEMU_EXEC_SELECT_ELIMINATION"), "0", StringComparison.Ordinal);

        private Ir.VectorRegisterSet _unobservedWrites;
        private Ir.Gen5VectorObservationPlan? _observationPlan;
        private bool _observationPlanBuilt;

        private Ir.Gen5VectorObservationPlan? ObservationPlan()
        {
            if (!_observationPlanBuilt)
            {
                _observationPlanBuilt = true;
                _observationPlan = ExecSelectElimination && !_pixelExecExcludesHelpers
                    ? Ir.Gen5VectorObservationAnalysis.Analyze(AnalysisProgram, wave32: _waveLaneCount == 32)
                    : null;
            }

            return _observationPlan;
        }

        private void StoreV(uint register, uint value, bool guardWithExec = true, bool preserveSavedLanes = false)
        {
            if (!preserveSavedLanes) _savedLaneValues.Remove(register);
            if (guardWithExec && !_execKnownFull && !_unobservedWrites.Contains(register))
            {
                if (TryDeferGuard(register, value))
                {
                    return;
                }

                var active = Load(_boolType, _exec);
                var oldValue = LoadV(register);
                value = _module.AddInstruction(
                    SpirvOp.Select,
                    _uintType,
                    active,
                    value,
                    oldValue);
            }

            if (_executingWave != 0) value = GuardCooperativeUint(value, LoadV(register));
            Store(VectorPointer(register), value);
        }

        private void StorePackedHalf(uint register, uint value)
        {
            if (_executingWave != 0)
            {
                value = _module.AddInstruction(SpirvOp.Select, _vec2Type,
                    _executingWave, value, Load(_vec2Type, PackedHalfPointer(register)));
            }

            if (_execKnownFull)
            {
                Store(PackedHalfPointer(register), value);
                return;
            }

            var active = Load(_boolType, _exec);
            if (Environment.GetEnvironmentVariable(
                    "SHARPEMU_FORCE_PACKED_STORE_EXEC_VALUES") == "1" &&
                _request.Program.Address == 0x0000000500781200ul)
            {
                var activePair = _module.AddInstruction(
                    SpirvOp.CompositeConstruct,
                    _vec2Type,
                    Float(1f),
                    Float(1f));
                var inactivePair = _module.AddInstruction(
                    SpirvOp.CompositeConstruct,
                    _vec2Type,
                    Float(0.5f),
                    Float(0.5f));
                value = _module.AddInstruction(
                    SpirvOp.Select,
                    _vec2Type,
                    active,
                    activePair,
                    inactivePair);
                Store(PackedHalfPointer(register), value);
                return;
            }

            value = _module.AddInstruction(
                SpirvOp.Select,
                _vec2Type,
                active,
                value,
                Load(_vec2Type, PackedHalfPointer(register)));
            Store(PackedHalfPointer(register), value);
        }

        private uint Load(uint type, uint pointer, bool volatileAccess = false)
        {
            if (pointer == 0)
            {
                throw new InvalidOperationException(
                    "SPIR-V generator attempted OpLoad from id 0.");
            }

            if (_flagVariables.Contains(pointer))
            {
                return _module.AddInstruction(
                    SpirvOp.INotEqual,
                    _boolType,
                    _module.AddInstruction(SpirvOp.Load, _uintType, pointer),
                    UInt(0));
            }

            // A volatile load (memory access 0x1) is made each time it runs: a guest load past the wave's cache can poll a
            // word another thread group writes, and a copy merged with an earlier read or hoisted out of the loop that
            // waits for the word would never see the write.
            var access = volatileAccess ? 1u : 0u;
            return _physicalPointers.Contains(pointer) || _alignedPointers.Contains(pointer)
                ? _module.AddInstruction(SpirvOp.Load, type, pointer, access | 2u, 4u)
                : volatileAccess
                    ? _module.AddInstruction(SpirvOp.Load, type, pointer, access)
                    : _module.AddInstruction(SpirvOp.Load, type, pointer);
        }

        private void Store(uint pointer, uint value)
        {
            if (pointer == _exec && _deferredGuards.Count != 0)
            {
                // The region of the current EXEC ends.
                FlushDeferredGuards();
            }

            if (_executingWave != 0 && pointer == _exec) value = LogicalAnd(value, _executingWave);
            if (_executingWave != 0 && (pointer == _scc || pointer == _programActive))
            {
                value = _module.AddInstruction(SpirvOp.Select, _boolType, _executingWave, value, Load(_boolType, pointer));
            }

            if (_executingWave != 0 && pointer == _programCounter)
            {
                value = GuardCooperativeUint(value, Load(_uintType, pointer));
            }

            if (_flagVariables.Contains(pointer))
            {
                value = _module.AddInstruction(
                    SpirvOp.Select,
                    _uintType,
                    value,
                    UInt(1),
                    UInt(0));
            }

            if (_physicalPointers.Contains(pointer) || _alignedPointers.Contains(pointer))
            {
                _module.AddStatement(SpirvOp.Store, pointer, value, 2u, 4u);
                return;
            }

            _module.AddStatement(SpirvOp.Store, pointer, value);
        }

        private uint UInt(uint value) => _module.Constant(_uintType, value);

        private uint Float(float value) => _module.ConstantFloat(_floatType, value);

        private uint Bitcast(uint type, uint value) =>
            _module.AddInstruction(SpirvOp.Bitcast, type, value);

        private uint IAdd(uint left, uint right) =>
            _module.AddInstruction(SpirvOp.IAdd, _uintType, left, right);

        private uint ShiftLeftLogical(uint left, uint right) =>
            _module.AddInstruction(
                SpirvOp.ShiftLeftLogical,
                _uintType,
                left,
                BitwiseAnd(right, UInt(31)));

        private uint ShiftRightLogical(uint left, uint right) =>
            _module.AddInstruction(
                SpirvOp.ShiftRightLogical,
                _uintType,
                left,
                BitwiseAnd(right, UInt(31)));

        private uint ShiftRightArithmetic(uint left, uint right) =>
            Bitcast(
                _uintType,
                _module.AddInstruction(
                    SpirvOp.ShiftRightArithmetic,
                    _intType,
                    Bitcast(_intType, left),
                    BitwiseAnd(right, UInt(31))));

        private uint _uintPairType;
        private uint _intPairType;

        private (uint Low, uint High) MultiplyExtended(uint left, uint right, bool signed)
        {
            var elementType = signed ? _intType : _uintType;
            if (signed && _intPairType == 0)
            {
                _intPairType = _module.TypeStruct(_intType, _intType);
            }
            else if (!signed && _uintPairType == 0)
            {
                _uintPairType = _module.TypeStruct(_uintType, _uintType);
            }

            var product = _module.AddInstruction(
                signed ? SpirvOp.SMulExtended : SpirvOp.UMulExtended,
                signed ? _intPairType : _uintPairType,
                left,
                right);
            return (
                _module.AddInstruction(SpirvOp.CompositeExtract, elementType, product, 0),
                _module.AddInstruction(SpirvOp.CompositeExtract, elementType, product, 1));
        }

        private uint ShiftLeftLogical64(uint left, uint right) =>
            _module.AddInstruction(
                SpirvOp.ShiftLeftLogical,
                _ulongType,
                left,
                BitwiseAnd64(right, _module.Constant64(_ulongType, 63)));

        private uint ShiftRightLogical64(uint left, uint right) =>
            _module.AddInstruction(
                SpirvOp.ShiftRightLogical,
                _ulongType,
                left,
                BitwiseAnd64(right, _module.Constant64(_ulongType, 63)));

        private uint ShiftRightArithmetic64(uint left, uint right) =>
            Bitcast(
                _ulongType,
                _module.AddInstruction(
                    SpirvOp.ShiftRightArithmetic,
                    _longType,
                    Bitcast(_longType, left),
                    BitwiseAnd64(right, _module.Constant64(_ulongType, 63))));

        private uint BitwiseAnd(uint left, uint right) =>
            _module.AddInstruction(SpirvOp.BitwiseAnd, _uintType, left, right);

        private uint BitwiseAnd64(uint left, uint right) =>
            _module.AddInstruction(SpirvOp.BitwiseAnd, _ulongType, left, right);

        private uint BitwiseOr64(uint left, uint right) =>
            _module.AddInstruction(SpirvOp.BitwiseOr, _ulongType, left, right);

        private uint BitwiseOr(uint left, uint right) =>
            _module.AddInstruction(SpirvOp.BitwiseOr, _uintType, left, right);

        private uint BitwiseXor(uint left, uint right) =>
            _module.AddInstruction(SpirvOp.BitwiseXor, _uintType, left, right);

        private uint LogicalNot(uint value) =>
            _module.AddInstruction(SpirvOp.LogicalNot, _boolType, value);

        private uint SubgroupAny(uint condition) =>
            _waveLowering.SubgroupAny(condition);

        // Whether the condition holds in any active invocation of the host subgroup. A ballot has a bit for exactly the
        // active invocations whose condition is true, the set OpGroupNonUniformAny covers, so all four words compared with
        // zero give the vote for any subgroup size. NVIDIA's compiler spends about 45 ms on each vote and little on a ballot;
        // the host chooses the form (SubgroupVotesAsBallots).
        private uint SubgroupVoteAny(uint condition)
        {
            if (!_request.SubgroupVotesAsBallots)
            {
                return _module.AddInstruction(SpirvOp.GroupNonUniformAny, _boolType, UInt(3), condition);
            }

            var ballot = _module.AddInstruction(SpirvOp.GroupNonUniformBallot, _uvec4Type, UInt(3), condition);
            uint Word(uint index) => _module.AddInstruction(SpirvOp.CompositeExtract, _uintType, ballot, index);
            return IsNotZero(BitwiseOr(BitwiseOr(Word(0), Word(1)), BitwiseOr(Word(2), Word(3))));
        }

        private uint GuestWaveLane()
        {
            if (_stage == Gen5SpirvStage.Mesh && _meshSubgroupInput != 0)
                return BitwiseAnd(MeshInvocationIndex(), UInt(_waveLaneCount - 1));
            if (_pairedLanes)
            {
                return PairedGuestLane();
            }
            if (_waveLowering is HalfWave64Lowering && _subgroupIdInput != 0)
            {
                return BitwiseAnd(HalfWaveLocalIndex(), UInt(63));
            }

            // A native wave64 is one host subgroup: its lane is the subgroup lane, the same one
            // ballot and shuffle address, whatever order the driver gave the invocations.
            if (_waveLaneCount == 64 && _guestLaneFromSubgroup && _subgroupInvocationIdInput != 0)
            {
                return BitwiseAnd(
                    Load(_uintType, _subgroupInvocationIdInput),
                    UInt(63));
            }
            if (_waveLaneCount == 64 && _localInvocationIndexInput != 0)
            {
                return BitwiseAnd(
                    Load(_uintType, _localInvocationIndexInput),
                    UInt(63));
            }

            if (_subgroupInvocationIdInput != 0)
            {
                return BitwiseAnd(
                    Load(_uintType, _subgroupInvocationIdInput),
                    UInt(31));
            }

            // Graphics stages without subgroup support have one logical lane;
            // they must not emit OpLoad for absent SPIR-V input ID zero.
            return UInt(0);
        }

        private uint CompareColorAtZeroLod(SpirvImageResource resource, uint sampledImage, uint coordinates,
            uint offset, uint reference, Func<uint, uint> compareSample)
        {
            var packed = LoadShaderDataDwordAtEntry(_request.Bindings.CompareSamplersDword + resource.CompareSampler / 8);
            var linear = BitwiseAnd(packed, UInt(8u << (int)(resource.CompareSampler % 8 * 4)));
            var image = ExtractImage(resource, sampledImage);
            var levels = _module.AddInstruction(SpirvOp.ImageQueryLevels, _intType, image);
            // A single exposed mip has the same footprint regardless of sampler and view LOD clamps.
            var useGather = _module.AddInstruction(SpirvOp.LogicalAnd, _boolType,
                _module.AddInstruction(SpirvOp.INotEqual, _boolType, linear, UInt(0)),
                _module.AddInstruction(SpirvOp.IEqual, _boolType, levels, _module.Constant(_intType, 1)));
            uint Combine()
            {
                // A sampled-image ID must be constructed in the block that consumes it.
                var combined = _module.AddInstruction(SpirvOp.SampledImage, resource.ObjectType, image, resource.SamplerValue);
                if (resource.NonUniformImage) _module.AddDecoration(combined, SpirvDecoration.NonUniform);
                return combined;
            }
            var filterLabel = _module.AllocateId();
            var sampleLabel = _module.AllocateId();
            var done = _module.AllocateId();
            _module.AddStatement(SpirvOp.SelectionMerge, done, 0);
            _module.AddStatement(SpirvOp.BranchConditional, useGather, filterLabel, sampleLabel);
            _module.AddLabel(filterLabel);
            var combined = Combine();
            if (offset != 0) _module.AddCapability(SpirvCapability.ImageGatherExtended);
            var gathered = offset == 0
                ? _module.AddInstruction(SpirvOp.ImageGather, resource.VectorType, combined, coordinates, UInt(0))
                : _module.AddInstruction(SpirvOp.ImageGather, resource.VectorType, combined, coordinates, UInt(0), 8u, offset);
            var sizeType = _module.TypeVector(_intType, resource.Arrayed ? 3u : 2u);
            var size = _module.AddInstruction(SpirvOp.ImageQuerySizeLod, sizeType, image, UInt(0));
            uint Weight(uint axis)
            {
                var extent = _module.AddInstruction(SpirvOp.ConvertSToF, _floatType,
                    _module.AddInstruction(SpirvOp.CompositeExtract, _intType, size, axis));
                var coord = _module.AddInstruction(SpirvOp.CompositeExtract, _floatType, coordinates, axis);
                return Ext(10, _floatType, _module.AddInstruction(SpirvOp.FSub, _floatType,
                    _module.AddInstruction(SpirvOp.FMul, _floatType, coord, extent), Float(0.5f)));
            }
            uint Tap(uint index) => EmulatedDepthCompare(reference,
                _module.AddInstruction(SpirvOp.CompositeExtract, _floatType, gathered, index),
                resource.EmulatedCompareFunction, resource.CompareSampler);
            var x = Weight(0);
            // Gather orders the lower row as w,z and the upper row as x,y.
            var lower = Ext(46, _floatType, Tap(3), Tap(2), x);
            var upper = Ext(46, _floatType, Tap(0), Tap(1), x);
            var filtered = Ext(46, _floatType, lower, upper, Weight(1));
            _module.AddStatement(SpirvOp.Branch, done);
            _module.AddLabel(sampleLabel);
            var sampled = compareSample(Combine());
            _module.AddStatement(SpirvOp.Branch, done);
            _module.AddLabel(done);
            return _module.AddInstruction(SpirvOp.Phi, _floatType, filtered, filterLabel, sampled, sampleLabel);
        }

        // 1.0 when "reference <function> texel" holds, else 0.0. The function is the
        // guest sampler's depth compare field, which uses VkCompareOp's order.
        private uint EmulatedDepthCompare(uint reference, uint texel, int function, uint sampler)
        {
            if (function == RuntimeDepthCompare.SamplerFunction)
            {
                var packed = LoadShaderDataDwordAtEntry(_request.Bindings.CompareSamplersDword + sampler / 8);
                var compare = BitwiseAnd(ShiftRightLogical(packed, UInt(sampler % 8 * 4)), UInt(7));
                // Each bit names a compare function. Unordered passes NOT_EQUAL and ALWAYS.
                var mask = UInt(0xA0);
                mask = _module.AddInstruction(SpirvOp.Select, _uintType, _module.AddInstruction(SpirvOp.FOrdGreaterThan, _boolType, reference, texel), UInt(0xF0), mask);
                mask = _module.AddInstruction(SpirvOp.Select, _uintType, _module.AddInstruction(SpirvOp.FOrdEqual, _boolType, reference, texel), UInt(0xCC), mask);
                mask = _module.AddInstruction(SpirvOp.Select, _uintType, _module.AddInstruction(SpirvOp.FOrdLessThan, _boolType, reference, texel), UInt(0xAA), mask);
                return _module.AddInstruction(SpirvOp.ConvertUToF, _floatType, BitwiseAnd(ShiftRightLogical(mask, compare), UInt(1)));
            }
            SpirvOp op;
            switch (function)
            {
                case 0: return Float(0f);
                case 7: return Float(1f);
                case 1: op = SpirvOp.FOrdLessThan; break;
                case 2: op = SpirvOp.FOrdEqual; break;
                case 3: op = SpirvOp.FOrdLessThanEqual; break;
                case 4: op = SpirvOp.FOrdGreaterThan; break;
                case 5: op = SpirvOp.FUnordNotEqual; break;
                case 6: op = SpirvOp.FOrdGreaterThanEqual; break;
                default: throw new InvalidOperationException($"invalid depth compare function {function}");
            }

            var passed = _module.AddInstruction(op, _boolType, reference, texel);
            return _module.AddInstruction(SpirvOp.Select, _floatType, passed, Float(1f), Float(0f));
        }

        private uint ShuffleLane(uint value, uint lane) =>
            _subgroupInvocationIdInput == 0
                ? value
                : _module.AddInstruction(
                    SpirvOp.GroupNonUniformShuffle,
                    _uintType,
                    UInt(3),
                    value,
                    _pairedLanes || _waveLowering is HalfWave64Lowering || HalvesRunOnOwnSubgroups
                        ? BitwiseAnd(lane, UInt(PairedHalfLaneCount - 1))
                        : lane);

        private bool HalvesRunOnOwnSubgroups =>
            _waveLowering is EmulatedWave64Lowering && _stage == Gen5SpirvStage.Compute && _request.HostComputeSubgroup32;

        // A graphics host subgroup (a fragment one above all) can be partly empty: the lanes past the quads
        // the rasterizer packed into it were never launched. The PS5 wave behind it still has those lanes,
        // dead but with registers, and whole-wave code (S_ORN2_SAVEEXEC/S_OR_SAVEEXEC of EXEC) turns them on
        // after filling them with a reduction's identity. A shuffle from an invocation that does not exist is
        // undefined, so DPP, DPP8, PERMLANE and V_READLANE reads of such a lane go through ReadGraphicsLane.
        // Compute and mesh subgroups are full.
        private bool HostSubgroupMayBePartial =>
            _subgroupInvocationIdInput != 0 && !_pairedLanes && !_pairedMeshLanes &&
            _stage is not (Gen5SpirvStage.Compute or Gen5SpirvStage.Mesh);

        // The host invocation of a guest lane of a graphics wave. A graphics wave is one group of up to 32
        // host lanes (GuestWaveLane), so the lane is at its position within the reading invocation's group;
        // the upper half of an emulated wave64 has no host lanes and maps onto the same positions. A native
        // wave64 is its subgroup.
        private uint GraphicsHostLane(uint guestLane)
        {
            if (_guestLaneFromSubgroup)
            {
                return BitwiseAnd(guestLane, UInt(63));
            }

            var group = BitwiseAnd(Load(_uintType, _subgroupInvocationIdInput), UInt(~31u));
            return BitwiseOr(group, BitwiseAnd(guestLane, UInt(31)));
        }

        // Whether the host invocation exists: its bit in a ballot of true.
        private uint IsHostLanePresent(uint hostLane)
        {
            _module.AddCapability(SpirvCapability.GroupNonUniformBallot);
            var ballot = _module.AddInstruction(
                SpirvOp.GroupNonUniformBallot, _uvec4Type, UInt(3), _module.ConstantBool(true));
            var word = _module.AddInstruction(
                SpirvOp.VectorExtractDynamic, _uintType, ballot, ShiftRightLogical(hostLane, UInt(5)));
            return IsNotZero(BitwiseAnd(ShiftRightLogical(word, BitwiseAnd(hostLane, UInt(31))), UInt(1)));
        }

        // A guest lane's bit in the guest EXEC mask, which keeps the bits of the lanes the host never launched.
        private uint IsGuestLaneExecSet(uint guestLane)
        {
            uint word;
            uint bit;
            if (_waveLaneCount == 32)
            {
                word = LoadS(126);
                bit = BitwiseAnd(guestLane, UInt(31));
            }
            else
            {
                var lane = BitwiseAnd(guestLane, UInt(63));
                word = _module.AddInstruction(
                    SpirvOp.Select,
                    _uintType,
                    _module.AddInstruction(SpirvOp.ULessThan, _boolType, lane, UInt(32)),
                    LoadS(126),
                    LoadS(127));
                bit = BitwiseAnd(lane, UInt(31));
            }

            return IsNotZero(BitwiseAnd(ShiftRightLogical(word, bit), UInt(1)));
        }

        // Reads a guest lane's register in a graphics wave whatever its EXEC state. present reports whether
        // the lane's host invocation exists. An absent lane has no register on the host and no value is
        // right; it reads as the caller's own value, which keeps the min/max/and/or reductions that
        // whole-wave code runs across dead lanes exact (a wave-minimum loop).
        private uint ReadGraphicsLane(uint value, uint guestLane, out uint present)
        {
            var hostLane = GraphicsHostLane(guestLane);
            present = IsHostLanePresent(hostLane);
            var sourceLane = _module.AddInstruction(
                SpirvOp.Select,
                _uintType,
                present,
                hostLane,
                Load(_uintType, _subgroupInvocationIdInput));
            return ShuffleLane(value, sourceLane);
        }

        // The fetch-inactive-off read of a graphics lane: usable is the source lane's EXEC state, judged by
        // the guest EXEC bit for a lane the host never launched (set means whole-wave code turned the dead
        // lane on). The caller applies the ISA's invalid-source result where usable is false.
        private uint ReadGraphicsLaneIfActive(uint value, uint guestLane, out uint usable)
        {
            usable = IsGraphicsLaneUsable(guestLane);
            return ReadGraphicsLane(value, guestLane, out _);
        }

        private uint IsGraphicsLaneUsable(uint guestLane)
        {
            var activeWord = _module.AddInstruction(
                SpirvOp.Select, _uintType, Load(_boolType, _exec), UInt(1), UInt(0));
            var hostActive = IsNotZero(ReadGraphicsLane(activeWord, guestLane, out var present));
            return _module.AddInstruction(
                SpirvOp.Select, _boolType, present, hostActive, IsGuestLaneExecSet(guestLane));
        }

        private uint CurrentLaneBit() =>
            _waveLowering.CurrentLaneBit();

        private uint IsCurrentLaneInRdnaWave() =>
            _module.AddInstruction(
                SpirvOp.ULessThan,
                _boolType,
                Load(_uintType, _subgroupInvocationIdInput),
                UInt(_stage == Gen5SpirvStage.Mesh ? _waveLaneCount : 32));

        private uint BooleanToLaneMask(uint condition) =>
            _module.AddInstruction(
                SpirvOp.Select,
                _ulongType,
                condition,
                CurrentLaneBit(),
                _module.Constant64(_ulongType, 0));

        private uint BooleanToWaveMask(uint condition) =>
            _waveLowering.BooleanToWaveMask(condition);

        private uint WaveMaskAny(uint register, uint laneActive) =>
            _waveLowering.WaveMaskAny(register, laneActive);

        // A wave-mask SGPR (VCC/EXEC) consumed as a per-lane predicate — the
        // condition of VCndmask, a VCC/EXEC branch, or the derived _vcc/_exec
        // bool — must be tested at the CURRENT lane's bit, exactly as the
        // hardware does, not as "the 64-bit value is non-zero". The two coincide
        // for comparison results (only the lane's own bit is ever set), so the
        // single-lane path historically used a cheaper whole-word non-zero test.
        // But bitwise-complement wave-mask idioms (S_NOT/S_ORN2/S_ANDN2/S_NAND/
        // S_NOR on a 64-bit mask) set the unused upper 63 bits; a whole-word test
        // then reports "lane active" even when this lane's bit is clear. Unity's
        // PostProcessing NaN killer does exactly this (`anyNaN | ~allFinite`),
        // which made every valid pixel read as NaN and get replaced with 0 —
        // zeroing the whole scene before tonemap. Extract the lane bit always.
        private uint IsWaveMaskActive(uint mask) =>
            IsCurrentLaneSet(mask);

        private uint IsCurrentLaneSet(uint mask) =>
            IsNotZero64(
                _module.AddInstruction(
                    SpirvOp.BitwiseAnd,
                    _ulongType,
                    mask,
                    CurrentLaneBit()));

        // In wave32 a lane mask fills its register alone and the next one keeps its value.
        // That includes VCC and EXEC: compilers use VCC_HI (s107) as an ordinary SGPR.
        private void StoreWaveMask(uint register, uint condition)
        {
            if (_collectWaveMasks)
            {
                if (!_pendingWaveMasks.TryGetValue(register, out var conditions))
                    _pendingWaveMasks.Add(register, conditions = new uint[2]);
                conditions[_logicalHalf] = condition;
                return;
            }
            _waveLowering.StoreWaveMask(register, condition);
        }

        private void EmitWave64Barrier() =>
            _module.AddStatement(SpirvOp.ControlBarrier, UInt(2), UInt(2), UInt(0x8 | LdsMemorySemantics));

        private uint ExecCondition(uint condition = 0)
        {
            var active = Load(_boolType, _exec);
            if (_executingWave != 0) active = LogicalAnd(active, _executingWave);
            return condition == 0 ? active : LogicalAnd(active, condition);
        }

        private void EmitExecConditional(Action emit, uint condition = 0) =>
            EmitConditional(ExecCondition(condition), emit);

        private void EmitConditional(uint condition, Action emit)
        {
            condition = DivergentCondition(condition);
            var activeLabel = _module.AllocateId();
            var mergeLabel = _module.AllocateId();
            _module.AddStatement(SpirvOp.SelectionMerge, mergeLabel, 0);
            _module.AddStatement(
                SpirvOp.BranchConditional,
                condition,
                activeLabel,
                mergeLabel);
            _module.AddLabel(activeLabel);
            emit();
            _module.AddStatement(SpirvOp.Branch, mergeLabel);
            _module.AddLabel(mergeLabel);
        }

        private void EmitConditional(uint condition, Action whenTrue, Action whenFalse)
        {
            condition = DivergentCondition(condition);
            var trueLabel = _module.AllocateId();
            var falseLabel = _module.AllocateId();
            var mergeLabel = _module.AllocateId();
            _module.AddStatement(SpirvOp.SelectionMerge, mergeLabel, 0);
            _module.AddStatement(SpirvOp.BranchConditional, condition, trueLabel, falseLabel);
            _module.AddLabel(trueLabel);
            whenTrue();
            _module.AddStatement(SpirvOp.Branch, mergeLabel);
            _module.AddLabel(falseLabel);
            whenFalse();
            _module.AddStatement(SpirvOp.Branch, mergeLabel);
            _module.AddLabel(mergeLabel);
        }

        // Allocate LDS for direct or FLAT access, but not for lane-only or GDS operations.
        private bool UsesLds() =>
            _request.Program.Instructions.Any(static instruction =>
                (instruction.Control is Gen5DataShareControl { Gds: false } &&
                 instruction.Opcode is not ("DsSwizzleB32" or "DsBpermuteB32")) ||
                instruction.Control is Gen5GlobalMemoryControl { UsesFlatAddress: true } ||
                instruction.Sources.Any(source => source.Kind == Gen5OperandKind.EncodedConstant && source.Value is 235 or 236)) ||
            _request.Memory.Entries.Any(static memory =>
                memory.AddressSpace is FlatAddressSpace.Shared or FlatAddressSpace.SharedOrPrivate);

        private bool UsesSubgroupShuffle() =>
            _pairedMeshLanes || _request.Program.Instructions.Any(instruction =>
                instruction.Control is Gen5DppControl or Gen5Dpp8Control ||
                instruction.Opcode is "VPermlane16B32" or "VPermlanex16B32" or "VReadlaneB32" or
                    "DsAppend" or "DsConsume" or "DsOrderedCount" or "DsSwizzleB32" or "DsBpermuteB32");

        private bool UsesSubgroupBroadcast() =>
            _request.Program.Instructions.Any(instruction =>
                instruction.Opcode == "VReadfirstlaneB32");

        private bool UsesWaveControl() =>
            _request.Program.Instructions.Any(instruction =>
                instruction.Opcode.Contains("Saveexec", StringComparison.Ordinal) ||
                instruction.Opcode.StartsWith("SCbranchExec", StringComparison.Ordinal) ||
                instruction.Opcode.StartsWith("SCbranchVcc", StringComparison.Ordinal) ||
                instruction.Opcode.StartsWith("VCmp", StringComparison.Ordinal) ||
                instruction.Sources.Any(IsWaveMaskOperand) ||
                instruction.Destinations.Any(IsWaveMaskOperand));

        private bool UsesSubgroupOperations() =>
            _pairedLanes ||
            _enableGraphicsSubgroupOperations &&
            ((_stage == Gen5SpirvStage.Mesh && _request.Mesh?.DeviceSubgroupLaneCount > 0) ||
             _request.CooperativeWave64Workgroup ||
             _waveLowering is EmulatedWave64Lowering { NeedsBarrierParticipants: true } or HalfWave64Lowering { Cooperates: true } ||
             UsesSubgroupShuffle() ||
             UsesSubgroupBroadcast() ||
             UsesWaveControl() ||
             // These need the invocation's lane in the guest wave. V_WRITELANE picks its lane by it: without the lane
             // inputs every invocation is lane 0, and a write to any other lane was dropped.
             _request.Program.Instructions.Any(static instruction =>
                 instruction.Opcode is "VMbcntLoU32B32" or "VMbcntHiU32B32" or "DsWriteAddtidB32" or "DsReadAddtidB32" or
                     "VWritelaneB32"));

        private static bool IsWaveMaskOperand(Gen5Operand operand) =>
            operand.Kind == Gen5OperandKind.ScalarRegister &&
            operand.Value is 106 or 107 or 126 or 127;

        private static bool TryGetVectorDestination(
            Gen5ShaderInstruction instruction,
            out uint destination)
        {
            if (instruction.Destinations.Count != 0 &&
                instruction.Destinations[0].Kind == Gen5OperandKind.VectorRegister)
            {
                destination = instruction.Destinations[0].Value;
                return true;
            }

            destination = 0;
            return false;
        }

        private static bool IsBranch(string opcode) =>
            opcode == "SBranch" ||
            opcode.StartsWith("SCbranch", StringComparison.Ordinal);

        private static bool TryGetBranchTargetPc(
            Gen5ShaderInstruction instruction,
            out uint targetPc)
        {
            targetPc = 0;
            if (instruction.Control is ShaderLinkedBranchControl linked)
            {
                targetPc = linked.TargetPc;
                return true;
            }
            if (instruction.Control is ShaderCallMatchControl call)
            {
                targetPc = call.TargetPc;
                return true;
            }
            if (instruction.Control is ShaderCallGroupControl group)
            {
                targetPc = group.TargetPc;
                return true;
            }
            if (instruction.Control is ShaderCallFaultControl { ReturnPc: { } returnPc })
            {
                targetPc = returnPc;
                return true;
            }
            if (instruction.Encoding != Gen5ShaderEncoding.Sopp ||
                instruction.Words.Count == 0)
            {
                return false;
            }

            var offset = unchecked((short)(instruction.Words[0] & 0xFFFF));
            var nextPc = (long)instruction.Pc +
                (instruction.Words.Count * sizeof(uint));
            var target = nextPc + (offset * sizeof(uint));
            if (target < 0 || target > uint.MaxValue)
            {
                return false;
            }

            targetPc = (uint)target;
            return true;
        }

        private static IReadOnlyList<ShaderBlock> BuildBasicBlocks(
            IReadOnlyList<Gen5ShaderInstruction> instructions, bool splitBarriers = false) =>
            BuildBlocks(instructions, splitBarriers, false);

        // isolateBarriers also starts a block at every barrier, so a barrier is a block of its own.
        private static IReadOnlyList<ShaderBlock> BuildBlocks(
            IReadOnlyList<Gen5ShaderInstruction> instructions, bool splitBarriers, bool isolateBarriers)
        {
            if (instructions.Count == 0)
            {
                return [];
            }

            var leaders = new SortedSet<uint> { instructions[0].Pc };
            for (var index = 0; index < instructions.Count; index++)
            {
                var instruction = instructions[index];
                if (isolateBarriers && instruction.Opcode == "SBarrier")
                {
                    leaders.Add(instruction.Pc);
                }

                if (IsBranch(instruction.Opcode) &&
                    TryGetBranchTargetPc(instruction, out var targetPc))
                {
                    leaders.Add(targetPc);
                }

                if ((IsBranch(instruction.Opcode) || instruction.Opcode == "SEndpgm" ||
                     instruction.Control is ShaderCallEntryControl ||
                     (splitBarriers && instruction.Opcode == "SBarrier")) &&
                    index + 1 < instructions.Count)
                {
                    leaders.Add(instructions[index + 1].Pc);
                }
            }

            Dictionary<uint, int>? instructionIndices = null;
            if (leaders.Count > 4)
            {
                instructionIndices = new Dictionary<uint, int>(instructions.Count);
                for (var index = 0; index < instructions.Count; index++)
                    instructionIndices.TryAdd(instructions[index].Pc, index);
            }

            // Keep first-occurrence indices and sorted leaders, including for linked programs.
            var starts = leaders
                .Where(pc => instructionIndices is not null
                    ? instructionIndices.ContainsKey(pc)
                    : instructions.Any(instruction => instruction.Pc == pc))
                .ToArray();
            var blocks = new List<ShaderBlock>(starts.Length);
            for (var index = 0; index < starts.Length; index++)
            {
                var startIndex = instructionIndices is not null
                    ? instructionIndices[starts[index]] : FindInstructionIndex(instructions, starts[index]);
                var endIndex = index + 1 < starts.Length
                    ? instructionIndices is not null
                        ? instructionIndices[starts[index + 1]] : FindInstructionIndex(instructions, starts[index + 1])
                    : instructions.Count;
                if (startIndex >= 0 && endIndex > startIndex)
                {
                    blocks.Add(new ShaderBlock(starts[index], startIndex, endIndex));
                }
            }

            return blocks;
        }

        private static int FindInstructionIndex(
            IReadOnlyList<Gen5ShaderInstruction> instructions,
            uint pc)
        {
            for (var index = 0; index < instructions.Count; index++)
            {
                if (instructions[index].Pc == pc)
                {
                    return index;
                }
            }

            return -1;
        }

        private static bool TryFindBlock(
            IReadOnlyList<ShaderBlock> blocks,
            uint pc,
            out int block)
        {
            if (blocks.Count <= 4)
            {
                for (var index = 0; index < blocks.Count; index++)
                {
                    if (blocks[index].StartPc == pc)
                    {
                        block = index;
                        return true;
                    }
                }
            }
            else
            {
                var low = 0;
                var high = blocks.Count - 1;
                while (low <= high)
                {
                    var index = low + ((high - low) >> 1);
                    var startPc = blocks[index].StartPc;
                    if (startPc == pc)
                    {
                        block = index;
                        return true;
                    }
                    if (startPc < pc) low = index + 1;
                    else high = index - 1;
                }
            }

            block = -1;
            return false;
        }

        private readonly record struct ShaderBlock(
            uint StartPc,
            int StartIndex,
            int EndIndex)
        {
            public Gen5ShaderInstruction? Jump { get; init; }
        }
    }
}
