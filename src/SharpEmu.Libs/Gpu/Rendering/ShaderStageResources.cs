// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Numerics;
using System.Runtime.InteropServices;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.GpuCommands.Registers;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Resources;
using ResourceSnapshot = SharpEmu.ShaderCompiler.Resources.ResourceSnapshot;

namespace SharpEmu.Libs.Gpu.Rendering;

public enum ShaderStageKind
{
    Unknown,
    Vertex,
    Pixel,
    Compute,
    Mesh,
    TessellationEvaluation,
}

public enum ImageResourceClass : byte
{
    None,
    Sampled,
    Storage,
}

// How a compiled program uses one buffer resource.
public readonly record struct BufferResourceInfo(
    bool Read,
    bool Written,
    bool Atomic,
    bool Formatted,
    bool Scalar,
    uint MaxByteExtent,
    uint ConstantReach = 0);

// How a compiled program uses one image resource.
public readonly record struct ImageResourceInfo(ImageResourceClass Class, bool Written);

// The immutable part of a compiled program the executor and the hosts read.
public class ShaderProgramInfo
{
    public const int NoScalarRegister = -1;

    public ShaderStageKind Stage { get; init; }
    public int TessellationFactorBuffer { get; init; } = -1;
    public bool UsesTessellationLocalDataRing { get; init; }
    public ulong Hash { get; init; }
    public Pipelines.IShaderFrontend? Frontend { get; init; }
    public uint UserDataBase { get; init; }
    public uint UserDataCount { get; init; }
    internal Gen5ComputeSystemRegisters? ComputeSystemRegisters { get; init; }
    internal ShaderResourcePlan? Plan { get; init; }
    private SnapshotAddressWindows.AddressBase[]? _uncountedBuffers;
    // Where the V#s start whose record count only the running program knows (ShaderResourcePlan.UncountedBuffers).
    internal ReadOnlySpan<SnapshotAddressWindows.AddressBase> UncountedBuffers =>
        _uncountedBuffers ??= SnapshotAddressWindows.FindUncountedBuffers(this);
    public uint ParameterExportMask { get; init; }
    public uint? InputLocationMask { get; init; }

    internal volatile bool SpareCompile;
    internal Lazy<ulong>? ComputeModule { get; set; }
    internal bool TranslationRejected => ComputeModule?.IsValueCreated == true && ComputeModule.Value == 0;
    internal bool PixelProvokingVertexLast { get; init; }
    // Four component bits per color target (MRT0 in the low nibble) the pixel program exports.
    public uint PixelColorExportMasks { get; init; } = uint.MaxValue;
    public int VertexOffsetScalarRegister { get; init; } = NoScalarRegister;
    public int InstanceOffsetScalarRegister { get; init; } = NoScalarRegister;
    public bool UsesDeviceAddresses { get; init; }
    public bool WritesDeviceAddresses { get; init; }
    // Its stores through addresses are those of a binding whose record count the host lacked.
    internal bool StoresForBindings => WritesDeviceAddresses && !UncountedBuffers.IsEmpty;
    public bool CountsThroughDeviceAddresses { get; init; }
    public bool IsLinked { get; init; }
    // A draw or dispatch of it has stored through addresses before.
    internal bool HasStored { get; set; }
    public bool DeviceAddressReadsBounded { get; init; }

    // See ShaderResourcePlan.DeviceAddressReadsWindowed.
    public bool DeviceAddressReadsWindowed { get; init; }

    public ulong DeviceAddressWindowBytes { get; init; }

    // The dword every invocation stores when the whole program is 'index, v_mov constant, one
    // buffer store, end' (AGC's constant fill kernels); null for any other program.
    public uint? ConstantStoreValue { get; init; }
    public bool HasBitwiseExclusiveOr { get; init; }
    public Pipelines.ConstantFill? ConstantFill { get; init; }
    public Pipelines.BoundedFill? BoundedFill { get; init; }
    internal Pipelines.HtileMaskShader? HtileMaskShader { get; init; }
    public Pipelines.BoundedCopy? BoundedCopy { get; init; }
    public Pipelines.HtileMaskedFill? HtileMaskedFill { get; init; }
    public bool StoresUniformValues { get; init; }
    public BufferResourceInfo[] Buffers { get; init; } = [];
    public ImageResourceInfo[] Images { get; init; } = [];
    public int SamplerCount { get; init; }
    public uint WaveSize { get; init; } = 64;
    public uint ScratchDwords { get; init; }

    // The components the vertex program fetches per attribute location; zero when it fetches none.
    public byte[] VertexFetchComponents { get; init; } = new byte[VertexInputInfo.MaxBuffers];

    // The specialized resources and the binding layout the module was compiled against.
    public SpecializedResourceInfo? Resources { get; init; }
    public BindingLayout? Bindings { get; init; }

    // What the host resolves for each record of each callee, by callee slot, when the program reads its records'
    // descriptors at run time (ShaderCompileRequest.CallRecordCallees).
    public IReadOnlyList<CallRecordCallee> CallRecordCallees { get; init; } = [];

    // A task-launched mesh program: its pipelines take the task stage, specialized with these values.
    public MeshTaskLaunchInfo? MeshTask { get; init; }
}

// Null RequestedGeneration means the requested link is still pending: its exact layout identity is known, but no
// linked generation exists yet. "link", "permutation" and "pipeline" name the work that forced the fallback.
public sealed record LinkedCompileFallback(ulong CallerHash, long? RequestedGeneration, long ServedGeneration,
    string RequestedLibrary, string ServedLibrary, string Reason);

internal sealed record TessellationBufferRanges(GuestSpan Factors, GuestSpan Indices, GuestSpan LocalData);

// One shader stage bound to a draw or dispatch: its program, the resources it reads and its code base.
public readonly record struct ShaderStageResources(ShaderProgramInfo? Program, ResourceSnapshot Resources, ulong ShaderBase = 0)
{
    public bool IsValid => Program is not null;

    // Per-resolution provenance of a compile fallback (ShaderProgramCache). It is never stored on a shared module.
    public LinkedCompileFallback? CompileFallback { get; init; }

    public DispatchThreadLimits? ThreadLimits { get; init; }

    // The thread limits come from GPU memory (ComputeInputInfo.IndirectThreadCounts); the host writes none.
    public bool GpuThreadLimits { get; init; }

    public MeshDrawParameters? MeshDraw { get; init; }

    // The draw's VGT_OBJECT_ID, for a pixel program that writes the ObjPrimID output.
    public uint ObjectId { get; init; }

    // The draw's ContextRegisters.QuadCoverage, for a pixel program that drops the pixels it leaves out.
    public uint QuadCoverage { get; init; }

    public uint[]? TessellationData { get; init; }
    public Vector4[]? PositionClipPlanes { get; init; }

    public void WritePositionClipPlanes(Span<uint> shaderData)
    {
        if (Program?.Bindings is not { PositionClipPlaneCount: > 0 } layout) return;
        if (PositionClipPlanes is not { } planes || planes.Length != layout.PositionClipPlaneCount ||
            shaderData.Length != layout.ShaderDataDwordCount)
            throw SubmissionScheduler.Fatal("The vertex stage has missing clip planes or invalid shader data.");

        MemoryMarshal.Cast<Vector4, uint>(planes.AsSpan()).CopyTo(shaderData[(int)layout.PositionClipPlanesDword..]);
    }

    internal TessellationBufferRanges? TessellationBuffers { get; init; }

    public void WriteTessellationData(Span<uint> shaderData)
    {
        if (Program?.Bindings is not { UsesTessellationData: true } layout) return;
        if (TessellationData is not { Length: (int)Gen5TessellationData.DwordCount } data ||
            shaderData.Length != layout.ShaderDataDwordCount)
        {
            throw SubmissionScheduler.Fatal("The tessellation stage has missing runtime data or invalid shader data.");
        }

        data.CopyTo(shaderData[(int)layout.TessellationDataDword..]);
    }

    // The distinct nonzero arguments of this dispatch's call records (ShaderCallLibrary.Arguments): the module compares a
    // site's argument relative to them, so one module serves every position of the tables.
    public ulong[]? CallArguments { get; init; }

    // The addresses of this dispatch's callees (Gen5ShaderCallLinker.CallTargets): the module tests records against them,
    // so one module serves every placement of the functions.
    public ulong[]? CallTargets { get; init; }

    // Every (target, argument) record of this dispatch's call tables when its program reads its records' descriptors at
    // run time (ShaderProgramInfo.CallRecordCallees).
    public (ulong Target, ulong Argument)[]? CallRecords { get; init; }

    // The buffers those records' callees compute V#s for from their arguments (CallRecordBufferWords), which the host makes
    // resident with the dispatch's other device-address ranges.
    public DeviceAddressRange[]? CallRecordRanges { get; init; }

    public void WriteDispatchThreadLimits(Span<uint> shaderData)
    {
        if (Program?.Bindings is not { UsesDispatchThreadLimits: true } layout || GpuThreadLimits) return;
        if (ThreadLimits is not { } limits || shaderData.Length != layout.ShaderDataDwordCount)
        {
            throw SubmissionScheduler.Fatal("The compute dispatch has missing thread limits or invalid shader data.");
        }

        var offset = (int)layout.DispatchThreadLimitsDword;
        shaderData[offset] = limits.X;
        shaderData[offset + 1] = limits.Y;
        shaderData[offset + 2] = limits.Z;
    }

    public void WriteCallData(Span<uint> shaderData)
    {
        if (Program?.Bindings is not { } layout || layout.CallArgumentCount == 0 && layout.CallTargetCount == 0) return;
        if (shaderData.Length != layout.ShaderDataDwordCount || (CallArguments?.Length ?? 0) != layout.CallArgumentCount ||
            (CallTargets?.Length ?? 0) != layout.CallTargetCount)
        {
            throw SubmissionScheduler.Fatal("The linked shader call has invalid shader data.");
        }

        WriteAddresses(shaderData, (int)layout.CallArgumentsDword, CallArguments);
        WriteAddresses(shaderData, (int)layout.CallTargetsDword, CallTargets);

        static void WriteAddresses(Span<uint> data, int offset, ReadOnlySpan<ulong> addresses)
        {
            foreach (var address in addresses)
            {
                data[offset++] = (uint)address;
                data[offset++] = (uint)(address >> 32);
            }
        }
    }

    public void WriteObjectId(Span<uint> shaderData)
    {
        if (Program?.Bindings is not { UsesObjectId: true } layout) return;
        if (shaderData.Length != layout.ShaderDataDwordCount)
        {
            throw SubmissionScheduler.Fatal("The pixel stage has invalid shader data for its object id.");
        }

        shaderData[(int)layout.ObjectIdDword] = ObjectId;
    }

    public void WriteQuadCoverage(Span<uint> shaderData)
    {
        if (Program?.Bindings is { UsesQuadCoverage: true } layout) shaderData[(int)layout.QuadCoverageDword] = QuadCoverage;
    }

    public void WriteMeshDrawParameters(Span<uint> shaderData)
    {
        if (Program?.Bindings is not { UsesMeshDrawParameters: true } layout) return;
        if (MeshDraw is not { } draw || shaderData.Length != layout.ShaderDataDwordCount)
        {
            throw SubmissionScheduler.Fatal("The mesh draw has missing parameters or invalid shader data.");
        }

        var offset = (int)layout.MeshDrawParametersDword;
        shaderData[offset] = draw.VertexCount;
        shaderData[offset + 1] = draw.FirstVertex;
        shaderData[offset + 2] = draw.FirstInstance;
        shaderData[offset + 3] = draw.IndexElementSize;
        shaderData[offset + 4] = (uint)draw.IndexAddress;
        shaderData[offset + 5] = (uint)(draw.IndexAddress >> 32);
        shaderData[offset + 6] = draw.PackedInstanceCount;
        if (layout.UsesMeshLocalDataPool) shaderData[(int)layout.MeshLocalDataPoolDword] = draw.LocalDataPool;
    }
}

public readonly record struct DispatchThreadLimits(uint X, uint Y, uint Z);

public readonly record struct MeshDrawParameters(
    uint VertexCount,
    uint FirstVertex,
    uint FirstInstance,
    uint IndexElementSize,
    ulong IndexAddress,
    uint PackedInstanceCount = 0)
{
    public uint LocalDataPool { get; init; }
}

// The vertex buffer words of one fetch slot as the vertex program declares them.
public readonly record struct VertexInputBuffer(ulong Address, uint Stride, uint RecordCount, bool PerInstance = false)
{
    public ulong Size => Stride != 0 ? (ulong)Stride * RecordCount : RecordCount;
}

// One attribute of the vertex tables: its buffer words, the registers it fills and its buffer slot.
public readonly record struct VertexAttributeResource(
    BufferDescriptorWords Descriptor,
    int RegisterStart,
    int RegisterCount,
    int AttributeId,
    uint FetchIndex,
    int BufferIndex,
    uint OffsetBytes);

// The viewport transform a vertex program applies when clipping is off.
public readonly record struct ClipSpaceTransform(
    bool Enabled,
    float ScaleX,
    float ScaleY,
    float OffsetX,
    float OffsetY,
    float HalfExtentX,
    float HalfExtentY);

// Keep the old IEEE byte in prewarm records and static keys. Bit 1 distinguishes FP_DENORM32 = 3, bit 2 the modes that flush
// only the results (1) or only the inputs (2), for which the host has no mode.
internal readonly record struct ShaderFloatMode(bool Ieee, bool Preserve32, bool FlushOneSide32 = false)
{
    public ShaderFloatMode(bool ieee, byte floatMode) : this(ieee, (floatMode & 0x30) == 0x30, (floatMode & 0x30) is 0x10 or 0x20) { }

    public bool Flush32 => !Preserve32 && !FlushOneSide32;
    public byte Packed => (byte)((Ieee ? 1 : 0) | (Preserve32 ? 2 : 0) | (FlushOneSide32 ? 4 : 0));
    public static ShaderFloatMode Unpack(byte bits) => new((bits & 1) != 0, (bits & 2) != 0, (bits & 4) != 0);
}

public sealed class VertexInputInfo
{
    public Pipelines.TessellationPipelineStages? Tessellation { get; init; }
    public const int MaxBuffers = 32;

    public VertexInputBuffer[] Buffers { get; init; } = [];
    public VertexAttributeResource[] Attributes { get; init; } = [];
    public bool FetchEmbedded { get; init; }
    public int FetchAttributeRegister { get; init; }
    public int FetchBufferRegister { get; init; }
    internal ShaderFloatMode FloatMode { get; set; }
    public bool IeeeMode { get => FloatMode.Ieee; set => FloatMode = FloatMode with { Ieee = value }; }
    public uint ScratchDwords { get; init; }
    public uint PositionExportControl { get; init; }
    public ClipSpaceTransform ClipSpace { get; init; }
    public int StartInstanceUserData { get; set; } = -1;
    public int BaseVertexUserData { get; set; } = -1;
    public ShaderStageResources Stage { get; set; }

    public VertexInputInfo WithoutStage()
    {
        var copy = (VertexInputInfo)MemberwiseClone();
        copy.Stage = default;
        return copy;
    }

    // Initialize the refreshed input once, without cloning the old stage over it first.
    internal VertexInputInfo CopyWithStage(in ShaderStageResources stage) => CopyWithStage(in stage, Buffers, Attributes);

    internal VertexInputInfo CopyWithStage(in ShaderStageResources stage, VertexInputBuffer[] buffers, VertexAttributeResource[] attributes) => new()
    {
        Tessellation = Tessellation, Buffers = buffers, Attributes = attributes, FetchEmbedded = FetchEmbedded,
        FetchAttributeRegister = FetchAttributeRegister, FetchBufferRegister = FetchBufferRegister, FloatMode = FloatMode,
        ScratchDwords = ScratchDwords, PositionExportControl = PositionExportControl, ClipSpace = ClipSpace,
        StartInstanceUserData = StartInstanceUserData, BaseVertexUserData = BaseVertexUserData, Stage = stage,
    };
}

public sealed record MeshDrawConfiguration
{
    public GuestGeometryConfiguration Geometry { get; init; } = new();
    public MeshExecutionLimits Execution { get; init; } = new();
}

public readonly record struct MeshExecutionLimits
{
    public uint DeviceSubgroupLaneCount { get; init; }
    public uint MaxGroupCountX { get; init; }
    public uint MaxGroupCountY { get; init; }
    public uint MaxGroupTotalCount { get; init; }
}

public readonly record struct GuestGeometryConfiguration
{
    public uint ThreadsPerGroup { get; init; }
    public bool InputTriangleStrip { get; init; }
    public bool InputPointList { get; init; }
    public bool InputLineList { get; init; }
    public uint InputPrimitiveCountPerWorkgroup { get; init; }
    public uint InputVertexCountPerWorkgroup { get; init; }
    public uint OutputVertexCapacity { get; init; }
    public uint OutputPrimitiveCapacity { get; init; }
    public uint ProvokingVertex { get; init; }
    public uint WaveSize { get; init; }
    internal ShaderFloatMode FloatMode { get; init; }
    public bool IeeeMode { get => FloatMode.Ieee; init => FloatMode = FloatMode with { Ieee = value }; }
    public uint ScratchDwords { get; init; }
    public uint LocalDataShareDwords { get; init; }
    public uint? ExportRingItemSize { get; init; }
    public uint PositionExportControl { get; init; }
    public ClipSpaceTransform ClipSpace { get; init; }
    // The program is launched by the task stage (MeshTaskLaunch): it reads its draw parameters from the task payload.
    public bool TaskLaunched { get; init; }
    public bool TaskIndexed { get; init; }
    // The vertices and primitives of a group whose triangles share vertices; 0 when sharing does not make groups larger.
    public uint SharedVertexCapacity { get; init; }
    public uint SharedPrimitiveCapacity { get; init; }
}

// What the task stage of a task-launched mesh program is specialized with.
public readonly record struct MeshTaskLaunchInfo(uint PrimitivesPerGroup, bool PointList, bool PackInstances = false, bool Indexed = false);

public sealed class PixelInputInfo
{
    public const int InterpolatorCount = 32;
    public const int TargetCount = 8;
    public const uint NoPerspectiveCenterRegister = uint.MaxValue;

    public uint InputCount { get; init; }
    public uint SystemInputBase { get; init; }
    public uint CustomInterpolationMask { get; init; }
    public uint PerspectiveCenterRegister { get; init; } = NoPerspectiveCenterRegister;
    public uint[] InterpolatorSettings { get; init; }
    public byte[] TargetOutputModes { get; init; }
    // SPI_SHADER_COL_FORMAT of each EXP target.
    public byte[] TargetExportFormats { get; init; }
    public ColorComponentMap[] TargetExportMappings { get; init; }
    internal ShaderFloatMode FloatMode { get; set; }
    public bool IeeeMode { get => FloatMode.Ieee; set => FloatMode = FloatMode with { Ieee = value }; }
    public uint ScratchDwords { get; init; }
    public bool PositionX { get; init; }
    public bool PositionY { get; init; }
    public bool PositionZ { get; init; }
    public bool PositionW { get; init; }
    public bool FrontFace { get; init; }
    // SPI_BARYC_CNTL.FRONT_FACE_ALL_BITS for a program that reads FRONT_FACE: the register holds an integer mask (all bits
    // for a front face, zero for a back face) instead of +1.0 or -1.0.
    public bool FrontFaceAllBits { get; init; }
    // Both front-face settings occupy the historical front-face byte of a prewarm record and one static key word.
    internal byte FrontFaceFlags
    {
        get => (byte)((FrontFace ? 1 : 0) | (FrontFaceAllBits ? 2 : 0));
        init
        {
            FrontFace = (value & 1) != 0;
            FrontFaceAllBits = (value & 2) != 0;
        }
    }
    public bool NoPerspective { get; init; }
    public bool KillEnable { get; init; }
    public bool DepthExportEnable { get; init; }
    public bool StencilRefExportEnable { get; init; }
    // Kept in the byte of the export enables, so saved records keep their form.
    internal QuadDrop QuadDrop { get; init; }
    internal byte DepthStencilExportFlags
    {
        get => (byte)((DepthExportEnable ? 1 : 0) | (StencilRefExportEnable ? 2 : 0) | (int)QuadDrop << 2);
        init
        {
            DepthExportEnable = (value & 1) != 0;
            StencilRefExportEnable = (value & 2) != 0;
            QuadDrop = (QuadDrop)(value >> 2);
        }
    }
    public bool SampleMaskExportEnable { get; init; }
    public bool SampleShading { get; init; }
    public bool EarlyDepth { get; init; }
    public bool ExecuteOnNoop { get; init; }
    public ShaderStageResources Stage { get; set; }

    public bool PositionXY => PositionX && PositionY;

    // A default input owns fresh arrays. A refreshed input shares the template's arrays
    // and writes only its new stage.
    public PixelInputInfo()
    {
        InterpolatorSettings = new uint[InterpolatorCount];
        TargetOutputModes = new byte[TargetCount];
        TargetExportFormats = new byte[TargetCount];
        TargetExportMappings = new ColorComponentMap[TargetCount];
    }

    private PixelInputInfo(PixelInputInfo source, in ShaderStageResources stage)
    {
        InputCount = source.InputCount;
        SystemInputBase = source.SystemInputBase;
        CustomInterpolationMask = source.CustomInterpolationMask;
        PerspectiveCenterRegister = source.PerspectiveCenterRegister;
        InterpolatorSettings = source.InterpolatorSettings;
        TargetOutputModes = source.TargetOutputModes;
        TargetExportFormats = source.TargetExportFormats;
        TargetExportMappings = source.TargetExportMappings;
        FloatMode = source.FloatMode;
        ScratchDwords = source.ScratchDwords;
        PositionX = source.PositionX;
        PositionY = source.PositionY;
        PositionZ = source.PositionZ;
        PositionW = source.PositionW;
        FrontFaceFlags = source.FrontFaceFlags;
        NoPerspective = source.NoPerspective;
        KillEnable = source.KillEnable;
        DepthStencilExportFlags = source.DepthStencilExportFlags;
        SampleMaskExportEnable = source.SampleMaskExportEnable;
        SampleShading = source.SampleShading;
        EarlyDepth = source.EarlyDepth;
        ExecuteOnNoop = source.ExecuteOnNoop;
        Stage = stage;
    }

    public PixelInputInfo WithoutStage()
    {
        var copy = (PixelInputInfo)MemberwiseClone();
        copy.Stage = default;
        return copy;
    }

    internal PixelInputInfo CopyWithStage(in ShaderStageResources stage) => new(this, in stage);
}

public sealed class ComputeInputInfo
{
    public uint ThreadsX { get; init; }
    public uint ThreadsY { get; init; }
    public uint ThreadsZ { get; init; }
    public bool DispatchThreadDimensions { get; init; }
    // The thread counts are in GPU memory: the GPU writes the thread limits (IRenderHost.PrepareThreadDispatch).
    public bool IndirectThreadCounts { get; init; }
    public uint DispatchThreadsX { get; set; }
    public uint DispatchThreadsY { get; set; }
    public uint DispatchThreadsZ { get; set; }
    public bool GroupIdX { get; init; }
    public bool GroupIdY { get; init; }
    public bool GroupIdZ { get; init; }
    public int ThreadIdCount { get; init; }
    public bool ThreadGroupSizeEnabled { get; init; }
    public uint WaveSize { get; init; } = 64;
    public uint LocalDataShareDwords { get; init; }
    internal ShaderFloatMode FloatMode { get; set; }
    public bool IeeeMode { get => FloatMode.Ieee; set => FloatMode = FloatMode with { Ieee = value }; }
    public uint ScratchDwords { get; init; }
    public bool NeedsLocalDataShareBarriers { get; init; }
    public int WorkgroupRegister { get; init; }
    public ShaderStageResources Stage { get; set; }
}

// The four buffer resource words as the guest writes them.
public readonly record struct BufferDescriptorWords(uint Word0, uint Word1, uint Word2, uint Word3)
{
    public const uint Format32UInt = 20;
    public const uint Format32x4UInt = 75;

    public static BufferDescriptorWords From(ReadOnlySpan<uint> words) => new(words[0], words[1], words[2], words[3]);

    public ulong Address => (Word0 | ((ulong)Word1 << 32)) & 0xFFFF_FFFF_FFFFul;
    public uint Stride => (Word1 >> 16) & 0x3FFF;
    public bool SwizzleEnabled => (Word1 >> 31) != 0;
    public uint RecordCount => Word2;
    public byte DestinationSelectX => (byte)(Word3 & 0x7);
    public byte DestinationSelectY => (byte)((Word3 >> 3) & 0x7);
    public byte DestinationSelectZ => (byte)((Word3 >> 6) & 0x7);
    public byte DestinationSelectW => (byte)((Word3 >> 9) & 0x7);
    public uint DestinationSelectXY => Word3 & 0x3F;
    public uint DestinationSelectXYZ => Word3 & 0x1FF;
    public uint DestinationSelectXYZW => Word3 & 0xFFF;
    public uint IndexStride => (Word3 >> 21) & 0x3;
    public bool AddThreadId => ((Word3 >> 23) & 0x1) != 0;
    public uint Format => (Word3 >> 12) & 0x7F;
    public uint OutOfBounds => (Word3 >> 28) & 0x3;
    public uint Type => (Word3 >> 30) & 0x3;

    public uint PackedStride =>
        Stride | ((SwizzleEnabled ? 1u : 0u) << 14) | (IndexStride << 16) | ((AddThreadId ? 1u : 0u) << 20);

    // The words with the 48-bit base replaced; the high address bits keep their other fields.
    public BufferDescriptorWords WithAddress(ulong address) =>
        this with { Word0 = (uint)address, Word1 = (Word1 & 0xFFFF_0000u) | (uint)((address >> 32) & 0xFFFFu) };

    public void CopyTo(Span<uint> words)
    {
        words[0] = Word0;
        words[1] = Word1;
        words[2] = Word2;
        words[3] = Word3;
    }

    // The byte footprint the records cover; null when it overflows.
    public ulong? Footprint()
    {
        ulong records = RecordCount;
        ulong stride = Stride;
        if (stride != 0 && records > ulong.MaxValue / stride)
        {
            return null;
        }

        return stride == 0 ? records : records * stride;
    }

    // With this mode the GPU checks the index alone, so an offset can run past the last record. Memory this far behind it is followed.
    private const uint RecordOverrun = 256;

    // The bytes the accesses of the buffer can reach. Those that end in their record end in the last one, too; without a buffer that is not known.
    public ulong? Reach(ShaderCompiler.Resources.BufferResource? buffer) => Footprint() is { } size
        ? size != 0 && Stride != 0 && OutOfBounds == 1 && !(buffer?.RecordExtent <= Stride) ? size + RecordOverrun : size : null;
}
