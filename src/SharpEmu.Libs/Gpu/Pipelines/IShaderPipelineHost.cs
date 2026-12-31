// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Resources;
using Silk.NET.Vulkan;

namespace SharpEmu.Libs.Gpu.Pipelines;

// Everything a host pipeline creation reads for one graphics pipeline.
public sealed class GraphicsPipelineDescription
{
    public TessellationPipelineStages? Tessellation { get; init; }
    public required PipelineRenderingState Rendering { get; init; }
    public required PipelineVertexInputState VertexInput { get; init; }
    public required VertexInputInfo VertexInfo { get; init; }
    public required ShaderProgram VertexProgram { get; init; }
    public required ShaderProgramInfo VertexStage { get; init; }
    public PixelInputInfo? PixelInfo { get; init; }
    public ShaderProgram PixelProgram { get; init; }
    public ShaderProgramInfo? PixelStage { get; init; }
    public required PipelineStaticParameters StaticParameters { get; init; }
}

public sealed record TessellationPipelineStages(ShaderProgram Control, ShaderProgram Evaluation, uint InputControlPoints);
// Why a dispatch the CPU evaluated still runs on the GPU instead of landing as a store of the stream.
internal enum KernelWriteRefusal
{
    None,
    Unsupported,
    Sparse,
    Thread,
    CrossQueue,
    Publication,
    PendingRange,
    PendingWrite,
    Image,
    Metadata,
    Input,
    Count,
}

public sealed class ComputePipelineDescription
{
    public required ComputeInputInfo Input { get; init; }
    public required ShaderProgram Program { get; init; }
    public required ShaderProgramInfo Stage { get; init; }
}

public readonly record struct MeshShaderLimits(
    uint MaxInvocations,
    uint OutputVertexCapacity,
    uint OutputPrimitiveCapacity,
    uint MaxSharedMemoryBytes,
    uint MaxGroupCountX,
    uint MaxGroupCountY,
    uint MaxGroupTotalCount,
    uint MaxWorkGroupSizeX,
    uint MaxOutputMemoryBytes,
    uint MaxPayloadAndOutputMemoryBytes,
    uint OutputPerVertexGranularity,
    uint OutputPerPrimitiveGranularity,
    uint MaxOutputComponents)
{
    public uint MaxClipDistances { get; init; }
    public uint MaxCullDistances { get; init; }
    public uint MaxCombinedClipAndCullDistances { get; init; }
    public uint MaxPayloadAndSharedMemoryBytes { get; init; } = MaxSharedMemoryBytes;

    // More shared memory than this slows the device down; 0 when the amount does not matter.
    public uint FastSharedMemoryBytes { get; init; }
}

// The host objects the shader and pipeline caches need: modules, pipelines, limits and guest readers.
internal interface IShaderPipelineHost
{
    SharpEmu.Libs.Gpu.Buffers.IImageFormatSupport? ColorTargetFormatSupport => null;
    uint MaxPushDescriptors { get; }

    StableImageDescriptorLimits ComputeImageDescriptorLimits => default;

    StableImageDescriptorLimits GraphicsImageDescriptorLimits => default;

    bool ComputeWave64Supported { get; }

    // True when a 64-invocation wave64 compute workgroup runs as one 64-lane host subgroup.
    bool ComputeWave64SubgroupNative => false;

    bool ComputeRunsOn32LaneSubgroups(ComputeInputInfo input) => false;
    uint MaxComputeSharedMemoryBytes => ShaderCompileRequest.OfflineComputeSharedMemoryBytes;

    bool MipStatisticsSubgroupReduction => false;

    // The host subgroup of a pixel shader is one guest wave32 and has arithmetic operations.
    bool PixelSubgroupArithmetic => false;
    bool FragmentSubgroupQuad => false;

    // Whether the host reads a linked program's call records at run time, through descriptor set 1.
    bool RuntimeCallRecordsSupported => false;

    // The call marks of programs linked with run-time call records (CallMarks): whether the host binds and reads them, how
    // many mark snapshots it has read, and the snapshot that last held a bit (0 when none did).
    bool CallMarksSupported => false;
    long CallMarkSnapshots => 0;
    long CallMarkedAt(uint bit) => 0;

    bool TableBlocks => false;

    // How many frames the guest has flipped.
    long GuestFlips => 0;

    bool GraphicsSubgroupOperationsEnabled { get; }

    // The device supports shaderSharedInt64Atomics, so LDS 64-bit atomics can be
    // emitted as real 64-bit atomics instead of a non-atomic 32-bit pair.
    bool SharedInt64AtomicsEnabled { get; }

    // The device supports shaderBufferInt64Atomics, so a 64-bit buffer atomic (BUFFER_ATOMIC_*_X2) is
    // one 64-bit atomic instead of a pair of 32-bit ones, which is not atomic as a pair.
    bool BufferInt64AtomicsEnabled => false;

    // The device supports shaderImageInt64Atomics, so an atomic on a 64-bit image texel
    // (a 32_32 UINT image) can be compiled; without it such a program is rejected.
    bool ImageInt64AtomicsEnabled => false;

    // The device supports shaderDeviceClock, so a program can read a running clock.
    bool ShaderDeviceClockEnabled => false;
    bool ShaderSignedZeroInfNanPreserveFloat32Supported => false;

    // The device's shaderRoundingModeRTEFloat32 (ShaderCompileRequest.ShaderRoundingModeRteFloat32Supported).
    bool ShaderRoundingModeRteFloat32Supported => false;

    // The device was created with robustBufferAccess2: a storage buffer access past its descriptor's range reads zero and
    // writes nothing.
    bool RobustBufferAccess2Enabled => false;

    // The device was created with shaderFloat16 and converts f16 exactly under float controls (NativeFloat16Conversions).
    bool NativeFloat16Conversions => false;
    bool KeepsFloat16Denormals => false;
    bool OrdersFloat16Zeros => false;
    bool ShaderDenormPreserveFloat32Supported => false;
    bool ShaderDenormFlushFloat32Supported => false;
    // The device was created with VK_KHR_shader_fma shaderFmaFloat16 (ShaderCompileRequest.SupportsFmaFloat16).
    bool SupportsFmaFloat16 => false;

    // Subgroup quad operations in compute programs (ShaderCompileRequest.ComputeSubgroupQuad).
    bool ComputeSubgroupQuad => false;

    // The device was created with VK_KHR_shader_maximal_reconvergence (ShaderCompileRequest.MaximalReconvergence).
    bool MaximalReconvergence => false;

    // Wave-wide tests compile as ballot compares instead of subgroup votes (ShaderCompileRequest.SubgroupVotesAsBallots).
    bool SubgroupVotesAsBallots => false;
    bool ExecGuardElisionEnabled => true;
    ShaderPrewarmList? ShaderPrewarm => null;
    string? HeapRecordPath => null;
    bool PerVertexPixelInputsSupported => true;
    // The device writes the stencil reference from a pixel program (VK_EXT_shader_stencil_export).
    bool ShaderStencilExportSupported => false;
    bool PixelInterlockSupported => false;
    bool ClipDistanceEnabled => false;
    bool ShaderDrawParametersSupported => false;

    bool MeshShadersSupported => false;

    MeshShaderLimits MeshLimits => default;
    uint MeshSubgroupSize => ComputeWave64Supported ? 64u : 32u;

    RenderHostLimits Limits { get; }

    // The device can blend with a second fragment output (dualSrcBlend).
    bool SupportsDualSourceBlend => false;

    // The device has the bindless heap set (descriptor indexing with update-after-bind and partially bound arrays, and
    // null descriptors): an image or sampler read from one heap V# at an index the host cannot evaluate becomes a heap
    // record instead of rejecting the program.
    bool SupportsBindlessHeap => false;

    // The device has shaderSampledImageArrayNonUniformIndexing enabled, so a program can read an element of a sampled
    // image array at an index that differs between lanes.
    bool NonUniformSampledImageIndexingEnabled => false;

    // The sample counts a pipeline without attachments can rasterize at.
    SampleCountFlags NoAttachmentSampleCounts { get; }

    bool TryResolveColorOutput(uint dataFormat, uint numberType, uint componentSwap, out Gen5PixelOutputKind outputKind, out Gen5ColorComponentMapping componentMapping);

    // Reads one guest dword the CPU may see; a range the GPU wrote is downloaded first.
    bool TryReadGuestWord(ulong address, out uint word);

    // The words TryReadGuestWord is about to read for one level of a materialization program: a host that waits for
    // GPU-written memory per read may bring several of them in at once. The words read are the same.
    void PrepareGuestWordReads(ReadOnlySpan<ulong> addresses)
    {
    }

    bool ResolvesAhead => false;

    // Reads one guest dword only when no GPU work may still own the range.
    bool TryReadCleanGuestWord(ulong address, out uint word);

    // As TryReadCleanGuestWord, for a caller that nobody resolves again: a refused dword is read once more behind all earlier
    // GPU work, when its page has come back.
    bool TryReadBackGuestWord(ulong address, out uint word) => TryReadCleanGuestWord(address, out word);

    // For an error report: why a clean read of the dword can fail (mapping and GPU ownership).
    string DescribeCleanRead(ulong address) => "";

    ResourceProofReader? ProofReader => null;

    // Copies guest bytes the CPU already holds, without synchronizing. False when the GPU
    // may own the range (or, for a clean read, when a clean word read would be refused);
    // the resource cache then re-materializes instead of trusting a stale copy.
    bool TryReadResidentGuestBytes(ulong address, Span<byte> destination, bool clean) => false;

    bool TryCopyImage(in ImageRequest source, in ImageRequest destination) => false;

    uint[] NormalizeImageDescriptor(IShaderFrontend frontend, ReadOnlySpan<uint> words,
        ShaderStage stage, ulong shaderHash, string source) => frontend.NormalizeImageForResolution(words, stage, shaderHash, source, true);
    // A resident read that refuses instead of waiting for pending command-thread work.
    bool TryPeekResidentGuestBytes(ulong address, Span<byte> destination) => false;

    // For a kernel that is evaluated in place of a dispatch.
    bool TryPeekKernelInput(ulong address, Span<byte> destination) => TryPeekResidentGuestBytes(address, destination);

    bool CpuWriteNeedsGpuData(ulong address, ulong size) => false;

    // Queues the words as a store at the current stream position when no earlier work may still touch the range.
    KernelWriteRefusal TryPostKernelWrite(ulong address, ReadOnlySpan<uint> words) => KernelWriteRefusal.Unsupported;

    // Creates the host module of one compiled permutation and returns its handle.
    ulong CreateShaderModule(IGuestCompiledShader shader, ShaderStage stage, ulong hash, ulong programId);

    PipelineHandle CreateGraphicsPipeline(GraphicsPipelineDescription description);

    // Creates the graphics pipeline without blocking the command stream on the host shader compiler: false means the
    // compile is still running and the caller should ask again with the same description, true hands over the finished
    // pipeline. A backend that compiles cheaply keeps the blocking behaviour.
    bool TryCreateGraphicsPipeline(GraphicsPipelineDescription description, out PipelineHandle handle)
    {
        handle = CreateGraphicsPipeline(description);
        return true;
    }

    // Blocks until the compile TryCreateGraphicsPipeline left running for this description is done. The caller holds no
    // pipeline cache lock, so programs of later draws resolve meanwhile.
    void WaitForGraphicsPipeline(GraphicsPipelineDescription description)
    {
    }

    // A pixel program was created; the host can start compiling what depends on the program alone.
    void PixelProgramCreated(ShaderProgramInfo program, ulong module)
    {
    }

    // The first draw of a vertex or mesh program is resolved; the host can start compiling what depends on the program and on
    // the rasterization state in these parameters (ShaderPipelineCache.FillRasterization) alone.
    void VertexProgramResolved(ShaderProgramInfo program, ulong module, PipelineStaticParameters parameters)
    {
    }

    // A vertex or mesh program was recorded for the prewarm under prewarmIdentity (ShaderPrewarmList.Identity); the host
    // records the states it compiles the program's pre-rasterization libraries with.
    void VertexProgramRecorded(ulong module, ulong prewarmIdentity)
    {
    }

    PipelineHandle CreateComputePipeline(ComputePipelineDescription description);

    Task? GetComputePipelineCompletion(ShaderProgram program) => null;

    // See IShaderPipelineProvider.SmallModuleCompile.
    Task? SmallModuleCompile(ShaderProgram program) => null;

    // Creates the compute pipeline without blocking the command stream on the host
    // shader compiler: false means the compile is still running and the caller should ask
    // again, true hands over the finished pipeline. A backend that compiles cheaply keeps
    // the blocking behaviour.
    bool TryCreateComputePipeline(ComputePipelineDescription description, out PipelineHandle handle)
    {
        handle = CreateComputePipeline(description);
        return true;
    }

    // Whether TryCreateComputePipeline returns while the compile runs on another thread.
    bool CompilesComputePipelinesAsynchronously => false;
    bool TranslatesComputeOnCompiler => false;
}
