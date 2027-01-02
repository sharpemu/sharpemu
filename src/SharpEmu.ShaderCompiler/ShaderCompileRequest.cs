// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections.Generic;
using System.Linq;
using SharpEmu.ShaderCompiler.Resources;

namespace SharpEmu.ShaderCompiler;

// One fixed-function vertex attribute a fetch instruction reads instead of its buffer.
public sealed record ShaderVertexInput(
    uint Pc,
    uint Location,
    uint FetchComponentCount,
    uint ComponentCount,
    uint NumberFormat,
    uint DestinationSelect,
    bool PerInstance,
    IReadOnlyList<uint> AliasPcs)
{
    public ShaderVertexInput(
        uint pc,
        uint location,
        uint componentCount,
        uint numberFormat,
        bool perInstance,
        IReadOnlyList<uint> aliasPcs)
        : this(
            pc,
            location,
            componentCount,
            componentCount,
            numberFormat,
            componentCount switch
            {
                1u => 4u,
                2u => 4u | (5u << 3),
                3u => 4u | (5u << 3) | (6u << 6),
                4u => 4u | (5u << 3) | (6u << 6) | (7u << 9),
                _ => 0u,
            },
            perInstance,
            aliasPcs)
    {
    }
}

public readonly record struct ShaderClipSpaceTransform(
    bool Enabled,
    float ScaleX,
    float ScaleY,
    float OffsetX,
    float OffsetY,
    float HalfExtentX,
    float HalfExtentY);

// One bounded runtime V# table as the emitter sees it: a contiguous run of native buffer
// candidates plus the flattened key mapping that selects among them.
public readonly record struct BufferCandidateTableUse(
    uint FirstCandidate,
    uint CandidateCount,
    uint MappingOffset,
    uint SearchIterations);

public readonly record struct MeshShaderConfiguration(
    uint OutputVertexCapacity,
    uint OutputPrimitiveCapacity,
    uint ProvokingVertex,
    uint InputPrimitiveCountPerWorkgroup,
    uint InputVertexCountPerWorkgroup,
    uint LocalDataShareDwords,
    bool InputTriangleStrip = false,
    uint DeviceSubgroupLaneCount = 0,
    bool InputPointList = false,
    bool InputLineList = false,
    // The task stage of an automatic draw launches the groups and passes the draw parameters in
    // its payload (SpirvMeshTask), in place of the shader data.
    bool TaskLaunched = false,
    // A culled primitive gets the degenerate indices (0, 0, 0), which cover no sample, instead of a
    // CullPrimitiveEXT output: chosen when that output's storage is all that keeps the program over the
    // device's output memory limit.
    bool CullsByDegenerateIndices = false,
    uint ExportRingItemSize = 4,
    bool TaskIndexed = false,
    // A draw may name the records of its groups (index size IndexGroupTag) in place of an index buffer.
    bool IndexGroups = false)
{
    public const uint IndexGroupTag = 3;

    public static uint[] ParameterLocations(Gen5ShaderProgram program, int requiredOutputCount) =>
        program.Instructions.Select(instruction => instruction.Control).OfType<Gen5ExportControl>()
            .Where(export => export.Target is >= 32 and < 64).Select(export => export.Target - 32)
            .Concat(Enumerable.Range(0, Math.Max(requiredOutputCount, 0)).Select(location => (uint)location))
            .Distinct().Order().ToArray();

    public static uint[] ParameterLocations(ShaderCompileRequest request) =>
        request.MeshOutputLocationMask is { } mask
            ? Enumerable.Range(0, 32).Where(location => (mask & (1u << location)) != 0)
                .Select(location => (uint)location).ToArray()
            : ParameterLocations(request.Program, request.RequiredVertexOutputCount);

    public ulong OutputMemoryBytes(int parameterCount, uint vertexGranularity, uint primitiveGranularity,
        uint auxiliaryVertexLocations = 0, bool layer = true) =>
        OutputMemoryBytes(parameterCount, vertexGranularity, primitiveGranularity, auxiliaryVertexLocations, layer, false);

    // The signed count of auxiliary vertex locations. It has no defaults, so a call with three arguments stays unambiguous.
    public ulong OutputMemoryBytes(int parameterCount, uint vertexGranularity, uint primitiveGranularity,
        int auxiliaryVertexLocations, bool writesLayer = true) =>
        OutputMemoryBytes(parameterCount, vertexGranularity, primitiveGranularity,
            auxiliaryVertexLocations >= 0 ? (uint)auxiliaryVertexLocations : throw new ArgumentOutOfRangeException(nameof(auxiliaryVertexLocations)),
            writesLayer, false);

    // Whether a layer is written, without auxiliary vertex locations; writesLayer has no default either.
    public ulong OutputMemoryBytes(int parameterCount, uint vertexGranularity, uint primitiveGranularity, bool writesLayer) =>
        OutputMemoryBytes(parameterCount, vertexGranularity, primitiveGranularity, 0u, writesLayer, false);

    public ulong OutputMemoryBytes(int parameterCount, uint vertexGranularity, uint primitiveGranularity,
        uint auxiliaryVertexLocations, bool layer, bool viewport)
    {
        if (vertexGranularity == 0 || primitiveGranularity == 0)
            throw new ArgumentOutOfRangeException(nameof(vertexGranularity));
        var vertices = ((ulong)OutputVertexCapacity + vertexGranularity - 1) / vertexGranularity * vertexGranularity;
        var primitives = ((ulong)OutputPrimitiveCapacity + primitiveGranularity - 1) / primitiveGranularity * primitiveGranularity;
        // The Vulkan "Mesh Shader Output" formula (VUID-RuntimeSpirv-maxMeshOutputMemorySize-08756): every output
        // built-in and attribute but the primitive indices, four 32-bit scalars per location. Position and each
        // parameter use one location per vertex; CullPrimitive (unless culled primitives are made degenerate), Layer
        // and ViewportIndex one each per primitive when declared.
        var primitiveLocations = (CullsByDegenerateIndices ? 0ul : 1ul) + (layer ? 1ul : 0ul) + (viewport ? 1ul : 0ul);
        return checked(((ulong)parameterCount + auxiliaryVertexLocations + 1) * 16 * vertices +
            primitiveLocations * 16 * primitives);
    }
}

// Everything an emitter needs to compile one permutation of a program: the decoded
// program, its resource plan applied to one specialization, and the binding layout.
public sealed class ShaderCompileRequest
{
    // Target for offline translation without a physical device. Device-backed callers supply the queried limit.
    public const uint OfflineComputeSharedMemoryBytes = 48 * 1024;
    public const uint UnboundedThreadCount = uint.MaxValue;
    public const int WrittenRangeDwordCount = 3;
    public bool TraceDeviceAddressFaults { get; init; }
    public Func<uint, (uint DataFormat, uint NumberFormat)?>? DecodeAdditionalBufferFormat { get; }

    // When the host binds a fixed page table, the shader need not query its length at each access.
    public uint? DeviceAddressPageCount { get; init; }

    public ShaderCompileRequest(ShaderResourcePlan plan, SpecializedResourceInfo resources, BindingLayout bindings)
    {
        Program = plan.Graph.Program.Held();
        Stage = plan.Stage;
        Hash = plan.Hash;
        Memory = plan.Memory;
        Resources = resources;
        Bindings = bindings;
        DecodeAdditionalBufferFormat = plan.DecodeAdditionalBufferFormat;
        UserDataBase = plan.UserDataBase;
        UserDataCount = plan.UserDataCount;
        ExcludedUserDataRegisters = plan.Graph.ExcludedUserDataRegisters;
        ConstantReach = plan.HostBoundsConstants && bindings.UsesTableBlock ? FindConstantReach(Program, Memory, resources.Info.Buffers) : [];
        UsesFlattenedTable = RequiresFlattenedTable(plan, resources);
        UsesGlobalDataShare = BindingLayout.UsesGlobalDataShare(Program);
        ReadsShaderBase = BindingLayout.ReadsShaderBase(Program);
        DynamicStorageImageIndexing = plan.ImageLimits.DynamicStorageImageIndexing;
        NonUniformStorageImageIndexing = plan.ImageLimits.NonUniformStorageImageIndexing;

        FlattenedSlotByMemoryIndex = new Dictionary<int, uint>(plan.FlattenedSlotByMemoryIndex);
        FlattenedTableReservedWords = (uint)plan.FlattenedTableReservedCount;
        var heapImages = new Dictionary<int, HeapRecordUse>();
        var heapSamplers = new Dictionary<int, HeapRecordUse>();
        foreach (var record in plan.HeapRecords)
        {
            var heap = plan.DescriptorSources[(int)record.Source].Heap!;
            var view = plan.HeapViewOf(record);
            (record.Sampler ? heapSamplers : heapImages)[record.MemoryIndex] =
                new HeapRecordUse(heap.KeyMemoryIndex, heap.Immediate, heap.RecordBytes, view);
        }

        HeapImageByMemoryIndex = heapImages;
        HeapSamplerByMemoryIndex = heapSamplers;
        (CallRecordImageByMemoryIndex, CallRecordSamplerByMemoryIndex, CallRecordCallees) = PlanCallRecordFields(plan, resources);
        var heapKeys = heapImages.Values.Concat(heapSamplers.Values).Select(use => use.KeyMemoryIndex).ToList();
        AlternateImageSlots = plan.IndirectImages.Where(access => access.AlternateDescriptorSlots is not null)
            .ToDictionary(access => access.MemoryIndex, access => access.AlternateDescriptorSlots!);
        IndirectKeyMemoryIndices = plan.IndirectImages.Where(access => access.AlternateDescriptorSlots is null)
            .Select(access => access.Key.MemoryIndex).Concat(heapKeys).ToHashSet();
        IndirectOffsetKeyMemoryIndices = plan.IndirectImages.Where(access => access.KeyIsAddressOffset)
            .Select(access => access.Key.MemoryIndex).Concat(heapKeys).ToHashSet();
        IndirectRootByMemoryIndex = plan.IndirectImages.ToDictionary(access => access.MemoryIndex, access => access.Key.MemoryIndex);

        var writtenSlots = new Dictionary<int, uint>();
        foreach (var range in plan.DeviceAddressRanges)
        {
            if (!range.Written || !plan.WrittenRangeSlotByHandle.TryGetValue(range.Handle, out var slot))
            {
                continue;
            }

            foreach (var memoryIndex in range.MemoryIndices)
            {
                writtenSlots[memoryIndex] = slot;
            }
        }

        WrittenRangeSlotByMemoryIndex = writtenSlots;

        var candidateTables = new Dictionary<int, BufferCandidateTableUse>();
        for (var index = 0; index < plan.BufferCandidateTables.Count && index < resources.Info.BufferCandidateTables.Count; index++)
        {
            var info = resources.Info.BufferCandidateTables[index];
            var use = new BufferCandidateTableUse(info.FirstCandidate, info.CandidateCount, info.MappingOffset, info.SearchIterations);
            foreach (var memoryIndex in plan.BufferCandidateTables[index].MemoryIndices)
            {
                candidateTables[memoryIndex] = use;
            }
        }

        BufferCandidateTableByMemoryIndex = candidateTables;
    }

    // The flattened table is bound when host reads, written ranges, indirect mappings or
    // bounded buffer candidate mappings fill it.
    public static bool RequiresFlattenedTable(ShaderResourcePlan plan, SpecializedResourceInfo resources) =>
        plan.TableReads.Count != 0 || plan.WrittenRangeCount != 0 ||
        plan.BufferCandidateTables.Count != 0 ||
        resources.Info.Images.Any(image => image.IndirectSearchIterations is not (0 or DescriptorConstants.DenseImageTable));

    // Whether the module names every word it reads of the flattened table. The searches for an image or a buffer candidate
    // also read behind the reserved words, as far as the host fills the table for a draw.
    public static bool NamesFlattenedWords(ShaderResourcePlan plan, SpecializedResourceInfo resources) =>
        plan.BufferCandidateTables.Count == 0 &&
        resources.Info.Images.All(static image => image.IndirectSearchIterations is 0 or DescriptorConstants.DenseImageTable);

    public const uint MaxConstantReach = 16 * 1024;

    private static uint[] FindConstantReach(Gen5ShaderProgram program, MemoryAccessTable memory, IReadOnlyList<BufferResource> buffers)
    {
        var reach = new uint[buffers.Count];
        foreach (var instruction in program.Instructions)
        {
            if (instruction.Control is not Gen5ScalarMemoryControl { DynamicOffsetRegister: null, ImmediateOffsetBytes: >= 0 } control) continue;
            for (var component = 0; component < instruction.Destinations.Count; component++)
            {
                if (!memory.TryGetIndex(instruction.Pc, (uint)component, out var index) ||
                    memory[index] is not { Kind: MemoryResourceKind.ScalarBuffer, PlanningOnly: false, DeviceDescriptor: false } entry ||
                    entry.Resource >= (uint)reach.Length || buffers[(int)entry.Resource].Written) continue;
                var end = (uint)control.ImmediateOffsetBytes / sizeof(uint) + (uint)component + 1;
                if (end <= MaxConstantReach) reach[entry.Resource] = Math.Max(reach[entry.Resource], end);
            }
        }

        return reach;
    }

    public bool DynamicStorageImageIndexing { get; }
    public bool NonUniformStorageImageIndexing { get; }

    public Gen5ShaderProgram Program { get; private set; }

    // The same request over other instructions of the planned program: the Vulkan emitter drops the
    // linked call bodies it shares, and the plan, bindings and specialization stay those of the program.
    public ShaderCompileRequest WithProgram(Gen5ShaderProgram program)
    {
        var copy = (ShaderCompileRequest)MemberwiseClone();
        copy.Program = program;
        return copy;
    }

    // The same request with another mesh output configuration.
    public ShaderCompileRequest WithMesh(MeshShaderConfiguration mesh)
    {
        var copy = (ShaderCompileRequest)MemberwiseClone();
        copy._mesh = mesh;
        return copy;
    }
    public ShaderStage Stage { get; }
    public Gen5TessellationInfo? Tessellation { get; init; }
    // Merged LS/HS workgroups can contain several independently branching waves.
    // The Vulkan lowering rendezvous all waves before an LDS phase transition.
    public Gen5TessellationHullInfo? TessellationHull { get; init; }
    public bool CooperativeWave64Workgroup { get; init; }
    public ulong Hash { get; }
    public MemoryAccessTable Memory { get; }
    public SpecializedResourceInfo Resources { get; }
    public BindingLayout Bindings { get; }
    public uint UserDataBase { get; }
    public uint UserDataCount { get; }
    public ulong ExcludedUserDataRegisters { get; }
    public uint[] ConstantReach { get; }
    public bool UsesFlattenedTable { get; }
    public bool UsesGlobalDataShare { get; }
    public bool ReadsShaderBase { get; }

    // Host-flattened scalar reads: memory index → flattened table slot.
    public IReadOnlyDictionary<int, uint> FlattenedSlotByMemoryIndex { get; }

    // The materialized flattened table always holds at least this many words (the planned table
    // reads and written ranges), so a constant slot below it needs no bounds check.
    public uint FlattenedTableReservedWords { get; }

    // Scalar reads whose loaded dword selects an indirect image at a later instruction.
    public IReadOnlySet<int> IndirectKeyMemoryIndices { get; }

    public IReadOnlySet<int> IndirectOffsetKeyMemoryIndices { get; }

    // Image accesses whose image or sampler is a bindless heap record: memory index → how the record is read.
    public IReadOnlyDictionary<int, HeapRecordUse> HeapImageByMemoryIndex { get; }

    public IReadOnlyDictionary<int, HeapRecordUse> HeapSamplerByMemoryIndex { get; }

    public bool UsesBindlessHeap => HeapImageByMemoryIndex.Count != 0 || HeapSamplerByMemoryIndex.Count != 0 ||
        CallRecordImageByMemoryIndex.Count != 0 || CallRecordSamplerByMemoryIndex.Count != 0;

    // Image accesses whose image or sampler a call record holds: memory index → its field and set-1 array.
    public IReadOnlyDictionary<int, CallRecordFieldUse> CallRecordImageByMemoryIndex { get; }

    public IReadOnlyDictionary<int, CallRecordFieldUse> CallRecordSamplerByMemoryIndex { get; }

    // What the host resolves for each record of each callee, by the callee's slot among the program's call targets; empty
    // unless the program was linked with run-time record arguments.
    public IReadOnlyList<CallRecordCallee> CallRecordCallees { get; }

    // Numbers the call record descriptors of each callee: an access belongs to the copy whose run-time entry comes before
    // it, and each callee's distinct fields are ordered by offset, kind and array.
    private static (Dictionary<int, CallRecordFieldUse>, Dictionary<int, CallRecordFieldUse>, CallRecordCallee[]) PlanCallRecordFields(
        ShaderResourcePlan plan, SpecializedResourceInfo resources)
    {
        var images = new Dictionary<int, CallRecordFieldUse>();
        var samplers = new Dictionary<int, CallRecordFieldUse>();
        if (plan.CallRecordCallees.Count == 0)
        {
            return (images, samplers, []);
        }

        var callees = CallRecordPlanner.MapCallees(plan.Graph.Program);
        var uses = new List<(int MemoryIndex, int Callee, CallRecordField Field)>();
        foreach (var access in plan.CallRecords)
        {
            var memory = plan.Memory[access.MemoryIndex];
            if (!callees.TryGetValue(memory.Pc, out var owner) || memory.Resource >= (uint)resources.Info.Images.Count)
            {
                throw new ResourcePlanException(
                    $"a call record access is outside the copies or has no image: hash=0x{plan.Hash:X16} pc=0x{memory.Pc:X}");
            }

            var image = resources.Info.Images[(int)memory.Resource];
            var slot = access.Sampler
                ? image.DepthCompare ? BindlessHeap.CompareSamplerSlot : BindlessHeap.SamplerSlot
                : ImageDescriptorBinding.ForImage(image) is { } kind ? BindlessHeap.ImageSlot(kind) : -1;
            if (slot < 0)
            {
                throw new ResourcePlanException($"a call record image has no bindless heap class: hash=0x{plan.Hash:X16} pc=0x{memory.Pc:X}");
            }

            var selector = plan.DescriptorSources[(int)access.Source].CallRecord!;
            uses.Add((access.MemoryIndex, owner.Callee, new CallRecordField(selector.Immediate, access.Sampler, slot)));
        }

        var callRecordCallees = new CallRecordCallee[plan.CallRecordCallees.Count];
        for (var callee = 0; callee < callRecordCallees.Length; callee++)
        {
            var calleePlan = plan.CallRecordCallees[callee];
            callRecordCallees[callee] = new CallRecordCallee(
                [.. uses.Where(use => use.Callee == callee).Select(use => use.Field).Distinct()
                    .OrderBy(field => field.Immediate).ThenBy(field => field.Sampler).ThenBy(field => field.Slot)],
                calleePlan.Buffers, calleePlan.ArgumentBytes);
        }

        foreach (var (memoryIndex, callee, field) in uses)
        {
            (field.Sampler ? samplers : images)[memoryIndex] =
                new CallRecordFieldUse(Array.IndexOf(callRecordCallees[callee].Fields, field), field.Slot);
        }

        return (images, samplers, callRecordCallees);
    }

    // Indirect image accesses: memory index → the memory index of the key read.
    public IReadOnlyDictionary<int, int> IndirectRootByMemoryIndex { get; }
    public IReadOnlyDictionary<int, uint[]> AlternateImageSlots { get; }

    // Bounded runtime V# accesses: memory index → the candidate run and its key mapping.
    public IReadOnlyDictionary<int, BufferCandidateTableUse> BufferCandidateTableByMemoryIndex { get; }

    // Written device-address accesses: memory index → the flattened slot of their range.
    public IReadOnlyDictionary<int, uint> WrittenRangeSlotByMemoryIndex { get; }

    public uint WaveSize { get; init; } = 32;
    // True when the pipeline runs on a 64-lane host subgroup, so one subgroup is one guest Wave64.
    public bool HostWave64Supported { get; init; }
    public bool HostComputeSubgroup32 { get; init; }
    public bool EnableWave64PrivateSpills { get; init; } = DefaultWave64PrivateSpills;

    // SHARPEMU_WAVE64_PRIVATE_SPILLS=0 keeps paired lanes for programs whose only LDS use is private per-lane spills.
    private static readonly bool DefaultWave64PrivateSpills =
        Environment.GetEnvironmentVariable("SHARPEMU_WAVE64_PRIVATE_SPILLS") != "0";

    public uint MaxComputeSharedMemoryBytes { get; init; } = OfflineComputeSharedMemoryBytes;
    public bool EnableExecGuardElision { get; init; } = true;
    public bool IeeeMode { get; init; }
    public uint ScratchDwords { get; init; }
    public bool EnableGraphicsSubgroupOperations { get; init; } = true;

    public bool FragmentSubgroupQuad { get; init; }

    public bool MipStatisticsSubgroupReduction { get; init; }

    // The host subgroup of this stage is one guest wave32 and has arithmetic operations: wave32 MIN/MAX scans then
    // become subgroup reductions (Gen5SpirvTranslator.WaveReductions).
    public bool SubgroupArithmetic { get; init; }

    // Wave-wide tests (scalar branches on VCC or EXEC) compare a subgroup ballot with zero instead of voting with
    // OpGroupNonUniformAny. Both cover exactly the active invocations; the host picks the form its driver compiles faster.
    public bool SubgroupVotesAsBallots { get; init; }

    // The device supports 64-bit integer atomics on workgroup memory
    // (VkPhysicalDeviceFeatures.shaderSharedInt64Atomics). When set, the LDS
    // 64-bit atomics are emitted as real 64-bit atomics instead of a pair of
    // 32-bit ones, which is not atomic as a pair.
    public bool SupportsSharedInt64Atomics { get; init; }

    // The device supports 64-bit integer atomics on storage buffers (shaderBufferInt64Atomics). When set, an
    // aligned X2 buffer atomic (SWAP, AND, OR) is one 64-bit atomic, as on the GPU; as two 32-bit atomics another
    // thread group can read one half of a pair from one update and the other half from another.
    public bool SupportsBufferInt64Atomics { get; init; }

    // The device supports 64-bit integer atomics on images (shaderImageInt64Atomics). Without
    // it a program that uses an atomic on a 64-bit texel is rejected at compile time.
    public bool SupportsImageInt64Atomics { get; init; }

    // The device has a shader-readable device clock (shaderDeviceClock), which S_MEMTIME and
    // S_MEMREALTIME read.
    public bool SupportsShaderDeviceClock { get; init; }

    // The device indexes arrays of sampled images with values that differ between lanes
    // (shaderSampledImageArrayNonUniformIndexing), so an access over several candidate descriptors
    // of one binding class reads its element at run time instead of testing every candidate.
    public bool SupportsNonUniformSampledImageIndexing { get; init; }
    public bool ShaderSignedZeroInfNanPreserveFloat32Supported { get; init; }

    // A module may declare round-to-nearest-even 32-bit float operations (shaderRoundingModeRTEFloat32); the native BVH
    // box planes need it.
    public bool ShaderRoundingModeRteFloat32Supported { get; init; }

    // The device bounds every storage buffer access by its descriptor's range and reads zero past it (robustBufferAccess2),
    // so a guest buffer load needs no bounds check of its own.
    public bool RobustBufferAccess2 { get; init; }

    // The device has subgroup quad operations in compute programs, where a sample that names no level takes it from its quad.
    public bool ComputeSubgroupQuad { get; init; }

    // The device keeps the lanes of a subgroup together as the source has them (VK_KHR_shader_maximal_reconvergence).
    public bool MaximalReconvergence { get; init; }

    // The device has 16-bit floats (shaderFloat16) and float controls that can give them alone round-to-nearest-even, kept
    // denormals and kept signed zero, infinity and NaN, so an f16 value widens and narrows with OpFConvert as the guest
    // converts it.
    public bool NativeFloat16Conversions { get; init; }

    // Some drivers keep half denormals by default and apply an explicit 16-bit mode to 32-bit operations too.
    public bool KeepsFloat16Denormals { get; init; }

    // The driver's 16-bit NMin and NMax put -0 below +0, as the guest does. SPIR-V leaves that open.
    public bool OrdersFloat16Zeros { get; init; }
    public bool PreserveFloat32Denormals { get; init; }

    // The guest flushes 32-bit denormals of inputs and results (the default FP_DENORM) and the device has a mode that does (DenormFlushToZero), so no
    // operand needs a flush of its own.
    public bool FlushFloat32Denormals { get; init; }

    // The device rounds an f16 multiply-add once (VK_KHR_shader_fma shaderFmaFloat16), so with NativeFloat16Conversions the
    // f16 multiply-adds are one OpFmaKHR instead of the round-to-odd sequence in f32.
    public bool SupportsFmaFloat16 { get; init; }
    public Gen5ComputeSystemRegisters? ComputeSystemRegisters { get; init; }

    public IReadOnlyList<Gen5PixelOutputBinding> PixelOutputs { get; init; } = [];
    public bool PixelStencilRefExportEnable { get; init; }
    // The device writes the stencil reference from a pixel program (VK_EXT_shader_stencil_export). Without it the program
    // exports no reference, and the draw's fixed reference applies.
    public bool SupportsShaderStencilExport { get; init; }
    // The device orders overlapping fragments (VK_EXT_fragment_shader_interlock). Without it an ordered section runs unordered.
    public bool SupportsPixelInterlock { get; init; }
    public bool PixelDepthExportEnable { get; init; }
    public bool PixelEarlyDepth { get; init; }
    // The draw's quad coverage can leave a pixel some of its samples: the program writes them as its sample mask.
    public bool PixelQuadSamples { get; init; }
    public uint PixelInputEnable { get; init; }
    // The draw's color attachments hold fewer samples than it rasterizes (mixed attachment samples), so the program shades once
    // per pixel: no sample id is read, and the sample-rate barycentrics (PERSP_SAMPLE, LINEAR_SAMPLE) read at the pixel center unless
    // PixelSampleZeroState moves them to sample 0's programmed location.
    public bool PixelPerPixelSampleInputs { get; init; }
    // The program reads its sample inputs at sample 0's programmed location (PixelSampleZero); zero is the pixel center.
    public ulong PixelSampleZeroState { get; init; }
    public bool PixelProvokingVertexLast { get; init; }
    // SPI_BARYC_CNTL.FRONT_FACE_ALL_BITS: FRONT_FACE reads as all bits for a front face and zero for a back face, else as
    // +1.0 and -1.0.
    public bool PixelFrontFaceAllBits { get; init; }
    public uint PixelCustomInterpolationMask { get; init; }

    // False when the device cannot read one vertex's value of a pixel input (PerVertexKHR).
    public bool SupportsPerVertexPixelInputs { get; init; } = true;
    public uint PixelInputAddress { get; init; }
    public IReadOnlyList<uint>? PixelInputCntl { get; init; }

    public int RequiredVertexOutputCount { get; init; }
    public uint PackedParameterMask { get; init; }
    public uint? MeshOutputLocationMask { get; init; }
    public IReadOnlyList<ShaderVertexInput> VertexInputs { get; init; } = [];
    public uint PositionExportControl { get; init; }
    public bool SupportsClipDistance { get; init; } = true;
    public bool SupportsDrawParameters { get; init; }
    public int StartInstanceUserData { get; init; } = -1;
    // The user data index an indirect draw names for its base vertex, or -1: the program then stores gl_BaseVertex there and
    // counts its vertex index from it, so the draw can leave its arguments on the GPU.
    public int BaseVertexUserData { get; init; } = -1;
    public ShaderClipSpaceTransform ClipSpace { get; init; }
    public MeshShaderConfiguration? Mesh { get => _mesh; init => _mesh = value; }
    private MeshShaderConfiguration? _mesh;

    // The LDS the dispatch allocates (COMPUTE_PGM_RSRC2.LDS_SIZE), 0 when unknown.
    public uint LocalDataShareDwords { get; init; }

    public uint LocalSizeX { get; init; } = 1;
    public uint LocalSizeY { get; init; } = 1;
    public uint LocalSizeZ { get; init; } = 1;

    // Fixed bounds for standalone modules; runtime-limit layouts read the dispatch data.
    public uint ThreadCountX { get; init; } = UnboundedThreadCount;
    public uint ThreadCountY { get; init; } = UnboundedThreadCount;
    public uint ThreadCountZ { get; init; } = UnboundedThreadCount;
}
