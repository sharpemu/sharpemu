// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Gpu.Scheduling;
using Silk.NET.Vulkan;

namespace SharpEmu.Libs.Gpu.Rendering;

// A host buffer and the byte offset a guest address maps to inside it.
public readonly record struct BufferBinding(ulong Handle, ulong Offset);

// A dispatch whose groups the GPU computes from guest arguments that count threads (IRenderHost.PrepareThreadDispatch).
public interface IThreadDispatch : IDisposable
{
    void Dispatch();
}

// Registers indirect arguments before resource binding. Rebind acquires the current native view
// after resource preparation and is permitted only before GPU use;
// disposal retains a used allocation through the submission that last consumed it.
public interface IIndirectDispatchArguments : IDisposable
{
    void Rebind();
}

// The packet arguments of a draw the host keeps until the next flip.
public readonly record struct TargetlessDrawArguments(ulong SubmitId, bool Indexed, GpuCommands.DrawIndexedArguments Indexed_, GpuCommands.DrawAutoArguments Auto);

public readonly record struct RenderHostLimits(uint MaxFramebufferWidth, uint MaxFramebufferHeight, uint MaxViewportWidth, uint MaxViewportHeight);

public readonly record struct ColorAttachmentAcquisition(
    ResourceSlotIdentifier Image,
    ImageView View,
    uint Samples,
    bool MetadataClear,
    ClearColorValue MetadataClearValue)
{
    internal PackedColorBinding? Packed { get; init; }

    // The image the view belongs to.
    internal CachedImage? Backing { get; init; }
}

public readonly record struct DepthAttachmentAcquisition(ImageView View, uint Samples, bool MetadataClear, bool StencilMetadataClear = false);

public readonly record struct ScissorRectangle(int Left, int Top, int Right, int Bottom)
{
    public bool IsSet => Left != 0 || Top != 0 || Right != 0 || Bottom != 0;

    public bool IsValid => Right > Left && Bottom > Top;

    public ScissorRectangle Offset(int x, int y) => new(Left + x, Top + y, Right + x, Bottom + y);

    public ScissorRectangle Intersect(in ScissorRectangle other) =>
        new(Math.Max(Left, other.Left), Math.Max(Top, other.Top), Math.Min(Right, other.Right), Math.Min(Bottom, other.Bottom));
}

// The state the host records before every draw.
public readonly record struct DynamicDrawState(
    float ViewportX,
    float ViewportY,
    float ViewportWidth,
    float ViewportHeight,
    float ViewportMinDepth,
    float ViewportMaxDepth,
    ScissorRectangle Scissor,
    float LineWidth,
    float BlendRed,
    float BlendGreen,
    float BlendBlue,
    float BlendAlpha,
    bool DepthTestEnabled,
    bool DepthWriteEnabled,
    CompareOp DepthCompare,
    bool DepthBiasEnabled,
    float DepthBiasConstantFactor,
    float DepthBiasClamp,
    float DepthBiasSlopeFactor,
    bool StencilTestEnabled,
    StencilMasks FrontStencil,
    StencilMasks BackStencil,
    uint ColorWriteCount,
    byte ColorWriteEnableMask,
    uint DepthCountControl = 0,
    StencilOperations FrontStencilOperations = default,
    StencilOperations BackStencilOperations = default,
    bool DepthBoundsTestEnabled = false,
    float DepthMinBounds = 0f,
    float DepthMaxBounds = 1f,
    float DepthClampMin = 0f,
    float DepthClampMax = 1f);

// The host-side descriptors of one shader stage, prepared before the draw or dispatch records.
public interface IPreparedBindings
{
    ShaderStageResources Stage { get; }
}

// Keeps every prepared binding and the stream ring contents intact until the draw or dispatch is recorded.
public interface IResourcePreparation : IDisposable
{
}

public readonly record struct DrawScopeToken(long Scope, ulong Lookups, long Metadata)
{
    public bool IsActive => Scope != 0;
}

// Everything the executor needs from the renderer, the caches and the pipeline objects.
public interface IRenderHost
{
    bool TryCopyImage(in ImageRequest source, in ImageRequest destination) => false;
    int BeginImageSnapshot(IPreparedBindings? pixelBindings) => 0;

    int BeginComputeImageSnapshot(IPreparedBindings bindings) => 0;

    void EndComputeImageSnapshot(int sequence, IPreparedBindings bindings) { }

    void TraceComputeInputs(in ShaderStageResources stage, ulong indirectArguments, uint groupsX, uint groupsY, uint groupsZ) { }

    void EndImageSnapshot(int sequence, ReadOnlySpan<ColorTargetState> targets) { }

    // Records a draw's color-target base for the image-clear trace; see docs/image-clear-tracing.md.
    void TraceDrawTarget(string disposition, ulong address, ulong pixelShaderAddress, ulong vertexShaderAddress) { }

    DrawScopeToken DrawScope => default;

    void KeepDepthAttachment(in DepthAttachmentState depth)
    {
    }

    RenderHostLimits Limits { get; }

    bool SupportsNativeRectangles => false;

    bool SupportsTessellation => false;

    bool SupportsLastProvokingVertex => false;

    // The device writes the stencil reference from a pixel program (VK_EXT_shader_stencil_export).
    bool SupportsShaderStencilExport => false;

    // A draw may bind color attachments with fewer samples than its depth attachment
    // (VK_NV_framebuffer_mixed_samples or VK_AMD_mixed_attachment_samples).
    bool SupportsMixedAttachmentSamples => false;

    // Called before the attachments of a draw whose one-sample color attachments pair with a multisample depth attachment on a
    // device without SupportsMixedAttachmentSamples: the host draws the scope through multisample temporaries
    // (RenderingState.SubstitutedColorSamples). A host that cannot refuses here, before the draw consumes any state.
    void PrepareMixedSampleFallback() { }

    IImageFormatSupport FormatSupport { get; }

    // True while a command buffer is recording.
    bool IsRecording { get; }

    bool IsRecordingWorker => false;

    void RunPendingOperations();

    void SetDebugInformation(RecordedOperation operation, ulong submitId, uint argument0, uint argument1, uint argument2, uint argument3, ulong argument4);

    bool TryReadGuest(ulong address, Span<byte> destination);

    // What a command recorded next would read there: the GPU finishes the work recorded so far first.
    bool TryReadBehindGpuWork(ulong address, Span<byte> destination) => TryReadGuest(address, destination);

    // The part of the range that is mapped from its start.
    ulong ClampMappedSize(ulong address, ulong size);

    // Index fetches may be skipped when there is no mapping at the start.
    internal ulong ClampMappedIndexSize(ulong address, ulong size) => ClampMappedSize(address, size);

    // Whether GPU work may have written the range (or may still write it before the reader runs): false only when its
    // guest bytes are the ones the GPU would read, so the CPU can read them now without waiting for the GPU.
    bool MayHoldGpuWrites(ulong address, ulong size) => true;

    // Whether a recorded program stored through addresses that the GPU has yet to report.
    bool HasUnreportedStores => false;

    ResourceSlotIdentifier FindImage(ref ImageRequest request, bool exactFormat);
    ResourceSlotIdentifier FindAttachment(ref ImageRequest request, ref Extent2D extent, bool exactFormat);

    void BindRenderTarget(ResourceSlotIdentifier image);

    bool HoldsImage(ResourceSlotIdentifier image) => true;

    void ResetBindings();

    // Finds the image again when it changed, makes the view and resolves a metadata clear.
    ColorAttachmentAcquisition AcquireColorAttachment(in ColorTargetState target);

    // Makes the view and consumes the metadata clear state of its layers; the transition follows in a second call.
    DepthAttachmentAcquisition AcquireDepthAttachment(in DepthAttachmentState depth);

    void TransitionDepthAttachment(in DepthAttachmentState depth, ImageAspectFlags writeAspects);

    BufferBinding NullBuffer { get; }

    BufferBinding ObtainBuffer(ulong address, ulong size, bool isWritten);

    void PrepareBufferAllocations(ReadOnlySpan<SharpEmu.HLE.GpuMemory.GuestSpan> ranges) =>
        throw new NotSupportedException("The render host does not support tessellation buffer preparation.");

    // The device address of a guest range's cached buffer, for shaders that read it through a physical pointer.
    ulong ObtainBufferDeviceAddress(ulong address, ulong size, bool isWritten) =>
        throw new NotSupportedException("The render host does not expose buffer addresses for tessellation.");

    void TraceVertexBuffer(ulong shaderHash, VertexAttributeResource attribute, VertexInputBuffer input,
        BufferBinding binding, ulong requestedBytes, ulong acquiredBytes) { }

    // Copies host bytes into the stream ring for the current recording.
    BufferBinding UploadTransient(ReadOnlySpan<byte> data, uint alignment);

    ulong UploadMeshVertexIndices(ReadOnlySpan<uint> indices) =>
        throw new NotSupportedException("The renderer does not support indexed mesh inputs.");

    bool TryGetMeshIndexAddress(ulong address, ulong size, out ulong deviceAddress)
    {
        deviceAddress = 0;
        return false;
    }

    bool TryGetMeshIndexGroups(in MeshIndexGroupRequest request, out MeshIndexGroupTable groups)
    {
        groups = default;
        return false;
    }

    // The address of the MeshLocalDataPool buffer, in units of its alignment.
    uint GetMeshLocalDataPool() => throw new NotSupportedException("The renderer has no local data pool for mesh programs.");

    bool SupportsIndirectMeshDraw => false;

    IIndirectMeshDraw PrepareIndirectMeshDraw(in IndirectMeshDrawRequest request) =>
        throw new NotSupportedException("The renderer does not support indirect mesh inputs.");

    void BindVertexBuffers(ReadOnlySpan<BufferBinding> bindings, VertexInputInfo input);

    void BindIndexBuffer(BufferBinding binding, IndexType type);

    // Opens the preparation scope; a ring wrap inside it is refused, and disposal releases it on every path.
    IResourcePreparation BeginPreparation();

    // Changes whenever a buffer owner is unregistered; buffers bound before a change are bound again (RebindBuffers).
    long BufferOwnerGeneration => 0;

    long CurrentItemSequence => 0;

    void SealDrawReplay()
    {
    }

    bool TryReplayDraw(in PipelineHandle pipeline, ReadOnlySpan<uint> vertexUserData, ReadOnlySpan<uint> pixelUserData) => false;

    void SealDispatchReplay()
    {
    }

    // replaceTable: the stage differs from the sealed dispatch only in its flattened resource table, which the replay
    // uploads again and binds by pushing that one descriptor.
    bool TryReplayDispatch(in PipelineHandle pipeline, in ShaderStageResources stage, bool replaceTable) => false;

    bool TryReplayDrawTables(in PipelineHandle pipeline, in ShaderStageResources vertex, in ShaderStageResources pixel, bool pixelActive,
        bool vertexTable, bool pixelTable) => false;

    void RebindBuffers(IPreparedBindings prepared)
    {
    }

    IPreparedBindings PrepareBindings(ShaderStageResources stage);

    void UpdateTessellationData(IPreparedBindings prepared, uint[] data) =>
        throw new NotSupportedException("The render host does not support tessellation runtime data.");

    void PrepareDeviceAddresses();

    void BindResources(IPreparedBindings prepared);

    void CommitBindings(PipelineBindPoint bindPoint, in PipelineHandle pipeline, ReadOnlySpan<IPreparedBindings> stages);

    void SetDynamicState(in DynamicDrawState state);

    void BeginRendering(in RenderingState state);

    void EndRendering();

    void EndRendering(Vulkan.ScopeBreak reason) => EndRendering();

    // The next draw stores to buffers or storage images; called before its BeginRendering.
    void PrepareMemoryWritingDraw() { }

    void BindPipeline(PipelineBindPoint bindPoint, in PipelineHandle pipeline);

    void Draw(uint vertexCount, uint instanceCount, uint firstVertex, uint firstInstance);

    void DrawIndexed(uint indexCount, uint instanceCount, uint firstIndex, int vertexOffset, uint firstInstance);

    // One indexed draw whose counts the GPU reads from the buffer (VkDrawIndexedIndirectCommand layout).
    bool CanShareIndexedBindings(IPreparedBindings stage, ReadOnlySpan<ColorTargetState> colors, in DepthAttachmentState depth) => false;

    // True when the host guards GPU-read indirect draw/dispatch arguments via a compute clamp pass.
    bool GuardsIndirectArguments => false;

    // Clamps and copies one or more GPU-read indexed indirect draw argument structs into scratch slots before Graphics bindings commit.
    BufferBinding GuardIndirectIndexedDraw(BufferBinding arguments, uint boundIndexRange, ReadOnlySpan<uint> offsets) => arguments;

    // Clamps and copies one GPU-read non-indexed indirect draw argument struct into a scratch slot before Graphics bindings commit.
    BufferBinding GuardIndirectDraw(BufferBinding arguments) => arguments;

    // Guards the records of one draw without leaving the open rendering scope; false when that needs its own guard pass.
    bool TryGuardIndirectDrawInScope(BufferBinding arguments, bool indexed, uint boundIndexRange, ReadOnlySpan<uint> offsets,
        out BufferBinding guarded)
    {
        guarded = default;
        return false;
    }

    bool TryGuardKnownIndirectDraw(ulong address, bool indexed, uint boundIndexRange, ReadOnlySpan<uint> offsets, out BufferBinding guarded)
    {
        guarded = default;
        return false;
    }

    void DrawIndexedIndirect(BufferBinding arguments) =>
        throw new NotSupportedException("The render host does not draw from indirect arguments.");

    // One draw whose counts the GPU reads from the buffer (VkDrawIndirectCommand layout).
    void DrawIndirect(BufferBinding arguments) =>
        throw new NotSupportedException("The render host does not draw from indirect arguments.");

    void InsertDrawTraceMarker(string label) { }

    void DrawMeshTasks(uint groupCountX, uint groupCountY, uint groupCountZ) =>
        throw new NotSupportedException("The render host does not support mesh shaders.");

    void Dispatch(uint groupsX, uint groupsY, uint groupsZ);

    // Clamps and copies GPU-read indirect dispatch arguments into a scratch slot before Compute bindings commit.
    BufferBinding GuardIndirectDispatch(IIndirectDispatchArguments? arguments, ulong argumentsAddress,
        ReadOnlySpan<int> physicalAxisOfLogical) => default;

    internal DispatchChain? DispatchChain => null;

    // Executes vkCmdDispatchIndirect from pre-guarded scratch arguments.
    void DispatchIndirect(BufferBinding arguments) =>
        throw new NotSupportedException("The render host does not dispatch from indirect arguments.");

    // Before the bindings of a dispatch of a program whose LDS is in device memory (ShaderCompiler.LocalDataShareSpill): the
    // slots it binds, for its groups up to what one binding holds; the dispatch runs in chunks of at most that many groups.
    uint ReserveLocalDataShareSpill(ulong groups);

    // The slots one binding of the device holds (LocalDataShareSpill.Capacity of maxStorageBufferRange): a dispatch of a
    // given group count reserves LocalDataShareSpill.Slots(groups, this), so its chunks are known before it reserves.
    uint LocalDataShareSpillCapacity { get; }

    // One chunk of such a dispatch, at its group base (vkCmdDispatchBase). A chunk after another of the same dispatch uses
    // the same slots, so it first waits for the one before.
    void DispatchLocalDataShareSpillChunk(in ShaderCompiler.LocalDataShareSpill.Chunk chunk, bool afterPrevious);

    void CompletePendingImageRows()
    {
    }

    // The device's maxComputeWorkGroupCount per physical axis: a chunk's base plus its groups stays within it.
    (uint X, uint Y, uint Z) MaxComputeWorkGroupCount { get; }

    // Registers three uint32 argument words before binding; call Rebind after resource preparation. A backend that
    // returns null takes the dispatch through GuardIndirectDispatch or the direct dispatch fallback. Only the GPU
    // knows these counts (fetched ones go through PrepareFetchedDispatchArguments), so the dispatch may run no group: the
    // resource preparation that follows does not fail on a range that starts in unmapped memory.
    IIndirectDispatchArguments? PrepareIndirectDispatchArguments(ulong argumentsAddress) => null;

    internal IIndirectDispatchArguments PrepareFetchedDispatchArguments(byte[] words) =>
        throw new NotSupportedException("The render host cannot bind fetched indirect arguments.");

    // True when an indirect dispatch whose guest arguments count threads keeps the counts on the GPU (PrepareThreadDispatch),
    // so the interpreter need not read them back first.
    bool ResolvesIndirectThreadDispatchOnGpu => false;

    // Records the groups (in the pipeline's physical axis order) and the thread limits of such a dispatch from its arguments,
    // after final owner stabilization and before bindings are committed. Dispose the result even if the consumer fails.
    // groupSize and physicalAxis are per logical axis.
    IThreadDispatch PrepareThreadDispatch(IIndirectDispatchArguments arguments, IPreparedBindings bindings, ReadOnlySpan<uint> groupSize,
        ReadOnlySpan<int> physicalAxis) =>
        throw new NotSupportedException("The render host does not compute thread dispatch groups on the GPU.");

    // Orders the buffer writes of the given shader stages before every later access.
    void ShaderWriteBarrier(PipelineStageFlags sourceStages);

    void ShaderWriteHazardBarrier();

    void ShaderAccessBarrier();

    // False when the host recorded the barrier at once; true when it waits for the next native
    // command outside a checked dispatch or the next barrier request.
    bool TryDeferShaderAccessBarrier()
    {
        ShaderAccessBarrier();
        return false;
    }

    void BeginCheckedDispatch()
    {
    }

    void EndCheckedDispatch()
    {
    }

    long DeferredBarrierPromotions => 0;

    void NoteKnownGpuContents(ulong address, ReadOnlySpan<uint> words)
    {
    }

    // The dispatch recorded last fills the range with the word.
    void NoteGpuFill(ulong address, ulong size, uint value)
    {
    }

    // Clears the bound color targets to one colour in place of the draw.
    void ClearColorTargets(ReadOnlySpan<ColorTargetState> targets, SolidColorClear clear);

    // Keeps a draw without targets for the next flip; false leaves the draw to run as it is.
    bool TryRetainTargetlessDraw(GpuCommands.Registers.RegisterBanks banks, GraphicsPrograms programs, in TargetlessDrawArguments arguments);

    void MarkGpuWritten(ResourceSlotIdentifier image);

    void ResolveImage(ResourceSlotIdentifier source, uint sourceMip, uint sourceLayer, ResourceSlotIdentifier destination, uint destinationMip, uint destinationLayer);

    void CopyDepthStencilImage(ResourceSlotIdentifier source, ResourceSlotIdentifier destination, in SubresourceRange range, in Extent3D extent, ImageAspectFlags aspects);

    bool IsMetadata(ulong address);

    // Whether a buffer binding of this size at the address is the metadata surface registered there, no less and no more. A buffer
    // that merely starts where a surface's metadata once lived is not.
    bool IsWholeMetadata(ulong address, ulong size);

    // The word and the size are those of the fill, when they are known. False when the fill is no clear, and has to be made.
    bool ClearMetadata(ulong address, uint? word = null, ulong size = 0);

    // Whether the range is whole layers of the HTile of a depth array, behind its first one.
    bool IsHtileSlice(ulong address, ulong size) => false;

    // A dispatch read and rewrote these bytes in place: a registered HTile they cover is cleared.
    bool ClearRewrittenHtile(ulong address, ulong size);

    bool TryClearImageFromBuffer(ulong address, ulong size, uint packedClear);

    void ClearImagesUnderFill(ulong address, ulong size, uint[] fill) { }

    void BeginBoundedWriteVerification(ulong program, ulong address, ulong size, bool dense, uint[]? fill) { }

    void EndBoundedWriteVerification() { }

    bool TryAbsorbDccFill(ulong address, ulong size, uint fillValue);

    bool TryFillDccMetadata(ulong address, ulong size, uint fillValue);

    bool TryCopyWordsOnHost(ulong destination, ulong source, ulong sourceWords, ulong words);

    bool TryPostWordCopy(ulong destination, ulong source, ulong sourceWords, ulong words) => false;

    uint[]? ReadWordCopy(ulong destination, ulong source, ulong sourceWords, ulong words) => null;

    void NoteGpuWordCopy(ulong destination, ulong size) { }
    bool MirrorsDeviceCopy(ulong destination, ulong source, ulong size) => false;
    void MirrorDeviceCopy(ulong destination, ulong source, ulong size) { }
    void PrepareMaskedHtileDepthClear(ulong address, ulong size) { }
    void NoteMaskedHtileDepthClear(ulong address, ulong size, float depth, bool stencil) { }

    // A dispatch proven to write every byte of the range (a compute fill or copy the host did not take) is about to run: the
    // images entirely inside the range take its bytes, those with GPU writes of their own too.
    void NoteWholeWrite(ulong address, ulong size)
    {
    }

    Exception Fatal(string message);
}
