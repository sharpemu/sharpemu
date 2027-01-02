// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.Libs.VideoOut;

using SharpEmu.HLE;
using SharpEmu.Libs.Agc;
using SharpEmu.ShaderCompiler;
using SharpEmu.Libs.Gpu;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.GpuCommands.Registers;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Gpu.Vulkan;
using SharpEmu.Libs.Gpu.Scheduling;
using Silk.NET.Core;
using Silk.NET.Core.Native;
using Silk.NET.Vulkan;
using Silk.NET.Vulkan.Extensions.EXT;
using Silk.NET.Vulkan.Extensions.KHR;
using VkBuffer = Silk.NET.Vulkan.Buffer;

// This partial is the render host: it records what the executor resolved with dynamic rendering.
internal static unsafe partial class VulkanVideoPresenter
{
    private const string ColorWriteEnableExtensionName = "VK_EXT_color_write_enable";
    private const string DepthClampControlExtensionName = "VK_EXT_depth_clamp_control";
    private const string DepthClipControlExtensionName = "VK_EXT_depth_clip_control";
    private const string DepthClipEnableExtensionName = "VK_EXT_depth_clip_enable";
    private const string ProvokingVertexExtensionName = "VK_EXT_provoking_vertex";
    private const string ConservativeRasterizationExtensionName = "VK_EXT_conservative_rasterization";
    private const string ShaderObjectExtensionName = "VK_EXT_shader_object";
    private const string DepthRangeUnrestrictedExtensionName = "VK_EXT_depth_range_unrestricted";
    private const int DrawsPerBatch = 64;
    // A full batch does not split an open render pass: ending it there flushed and
    // restarted Demon's Souls' 1440p G-buffer pass (five targets + depth) every 64 draws.
    // The pass still ends at this cap so a long pass cannot hold the batch forever.
    private const int DrawsPerBatchInRenderPass = 512;
    private const uint SingleRectangleVertexCount = 4;

    private static void RequireRenderingFeature(bool supported, string feature, string deviceName)
    {
        if (!supported)
        {
            throw SubmissionScheduler.Fatal($"The device lacks a required rendering feature: device={deviceName} feature={feature}.");
        }
    }

    private sealed partial class Presenter
    {
        internal ExtColorWriteEnable? _colorWriteEnableApi;
        internal bool _supportsDepthClipControl;
        internal bool _supportsDepthClipEnable;
        internal bool _supportsLastProvokingVertex;
        internal bool _supportsConservativeRasterization;
        internal bool _supportsDepthRangeUnrestricted;
        internal bool _supportsGuestDepthClamp;
        internal ExtDepthClampControl? _depthClampControlApi;
        internal bool _supportsDepthBounds;
        internal bool _supportsShaderDrawParameters;
        internal bool _supportsFillRectangle;
        internal bool _supportsFillModeNonSolid;
        internal bool _supportsRectangleGeometry;
        internal RenderHostLimits _renderHostLimits;
        internal IGuestBackedSpace _guestBacking = null!;

        internal readonly System.Collections.Concurrent.ConcurrentDictionary<ulong, RenderPipelineEntry> _pipelineEntries = new();
        private ulong _nextPipelineId;

        private void LoadRenderingCommands(bool supportsColorWriteEnable, string deviceName)
        {
            if (!_vk.TryGetDeviceExtension(_instance, _device, out _pushDescriptorApi))
            {
                throw SubmissionScheduler.Fatal($"The device extension commands are unavailable: device={deviceName} extension={PushDescriptorExtensionName}.");
            }

            if (supportsColorWriteEnable)
            {
                if (!_vk.TryGetDeviceExtension(_instance, _device, out ExtColorWriteEnable colorWriteEnable))
                {
                    throw SubmissionScheduler.Fatal($"The device extension commands are unavailable: device={deviceName} extension={ColorWriteEnableExtensionName}.");
                }

                _colorWriteEnableApi = colorWriteEnable;
            }

            // A driver may enable the extension and still not give its command.
            _supportsGuestDepthClamp = _supportsGuestDepthClamp && _vk.GetDeviceProcAddr(_device, "vkCmdSetDepthClampRangeEXT").Handle != null;
            if (_supportsGuestDepthClamp && !_vk.TryGetDeviceExtension(_instance, _device, out _depthClampControlApi))
            {
                throw SubmissionScheduler.Fatal($"The device extension commands are unavailable: device={deviceName} extension={DepthClampControlExtensionName}.");
            }

            Console.Error.WriteLine(
                $"[LOADER][INFO] Vulkan rendering extensions color_write_enable={(supportsColorWriteEnable ? 1 : 0)} " +
                $"depth_clip_control={(_supportsDepthClipControl ? 1 : 0)} depth_clip_enable={(_supportsDepthClipEnable ? 1 : 0)} " +
                $"depth_range_unrestricted={(_supportsDepthRangeUnrestricted ? 1 : 0)} " +
                $"guest_depth_clamp={(_supportsGuestDepthClamp ? 1 : 0)} " +
                $"depth_bounds={(_supportsDepthBounds ? 1 : 0)} fill_rectangle={(_supportsFillRectangle ? 1 : 0)} fill_mode_non_solid={(_supportsFillModeNonSolid ? 1 : 0)}");
        }

        public IImageFormatSupport ColorTargetFormatSupport => _deviceInfo;

        public bool TryResolveColorOutput(
            uint dataFormat,
            uint numberType,
            uint componentSwap,
            out Gen5PixelOutputKind outputKind,
            out Gen5ColorComponentMapping componentMapping)
        {
            if (VulkanVideoPresenter.TryDecodeRenderTargetFormat(
                    dataFormat,
                    numberType,
                    componentSwap,
                    out var format))
            {
                outputKind = format.OutputKind;
                componentMapping = format.ExportMapping;
                return true;
            }

            outputKind = default;
            componentMapping = default;
            return false;
        }
    }

    // Shader writes reach every later consumer, including the argument read of an indirect draw whose
    // arguments a graphics or compute stage wrote (GPU-driven culling).
    internal static MemoryBarrierRequest ShaderWriteBarrierRequest(
        PipelineStageFlags sourceStages, bool meshShader, bool taskShader, bool tessellation) => new(
        sourceStages,
        PipelineStageFlags.DrawIndirectBit | PipelineStageFlags.ComputeShaderBit | PipelineStageFlags.VertexInputBit |
        PipelineStageFlags.VertexShaderBit | PipelineStageFlags.FragmentShaderBit | PipelineStageFlags.TransferBit |
        PipelineStageFlags.ColorAttachmentOutputBit |
        (meshShader ? PipelineStageFlags.MeshShaderBitExt : PipelineStageFlags.None) |
        (taskShader ? PipelineStageFlags.TaskShaderBitExt : PipelineStageFlags.None) |
        (tessellation
            ? PipelineStageFlags.TessellationControlShaderBit | PipelineStageFlags.TessellationEvaluationShaderBit
            : PipelineStageFlags.None),
        AccessFlags.ShaderWriteBit,
        AccessFlags.IndirectCommandReadBit | AccessFlags.ShaderReadBit | AccessFlags.ShaderWriteBit |
        AccessFlags.VertexAttributeReadBit | AccessFlags.IndexReadBit | AccessFlags.UniformReadBit |
        AccessFlags.TransferReadBit | AccessFlags.TransferWriteBit |
        AccessFlags.ColorAttachmentReadBit | AccessFlags.ColorAttachmentWriteBit);

    private sealed partial class RecordingHost : IRenderHost
    {
        // Keep each new stream allocation intact until the draw is recorded.
        private sealed class RenderPreparation(RecordingHost owner) : IResourcePreparation
        {
            private IDisposable? streamRetention;

            public RenderPreparation Open(IDisposable? retention)
            {
                streamRetention = retention;
                StencilStorageImages = null;
                StencilStorageWriteBackImages = null;
                DepthStorageImages = null;
                UsesStencilCopy = false;
                FeedbackSnapshots = null;
                Committed = false;
                CommandsRecorded = false;
                WritesDeviceAddresses = false;
                GpuCountedDispatch = false;
                BindTick = owner._scheduler.CurrentTick;
                return this;
            }

            public List<PreparedStageBindings> Stages { get; } = new();
            public List<(GpuBuffer Buffer, ulong Address, ulong Size, bool ReportsPages)> WritableBuffers { get; } = [];
            public ulong BindTick { get; set; }

            // Host buffers that took an upload the ring could not hold; the committed draw owns them.
            public List<(VkBuffer Buffer, DeviceMemory Memory)> OverflowBuffers { get; } = new();

            public Dictionary<CachedImage, CachedImage>? StencilStorageImages { get; set; }

            public HashSet<CachedImage>? StencilStorageWriteBackImages { get; set; }

            // The color copies the shader stores to, copied back to their depth images once its commands are recorded.
            public Dictionary<CachedImage, CachedImage>? DepthStorageImages { get; set; }

            public bool UsesStencilCopy { get; set; }

            public bool HasWorkingImages => StencilStorageImages is not null || DepthStorageImages is not null || UsesStencilCopy;

            public List<CachedImage>? FeedbackSnapshots { get; set; }

            public bool Committed { get; set; }

            public bool CommandsRecorded { get; set; }
            public bool WritesDeviceAddresses { get; set; }

            // The dispatch reads group or thread counts only the GPU knows (PrepareIndirectDispatchArguments): it may run no
            // group, so a device-address range that starts unmapped binds nothing (ObtainDeviceAddressRanges).
            public bool GpuCountedDispatch { get; set; }

            public void Dispose()
            {
                if (!ReferenceEquals(owner._preparation, this))
                {
                    return;
                }

                owner._preparation = null;
                WritableBuffers.Clear();
                if (!owner._worker)
                {
                    owner._contentUploads?.EndPreparation();
                    owner._bufferCache.EndPreparation();
                }

                owner._preparedTextures.Clear();
                try
                {
                    streamRetention?.Dispose();
                    if (StencilStorageImages is { } stencilImages)
                    {
                        foreach (var (attachment, storage) in stencilImages)
                        {
                            try
                            {
                                if (CommandsRecorded && StencilStorageWriteBackImages is not null &&
                                    StencilStorageWriteBackImages.Contains(attachment))
                                    attachment.CopyStencilStorage(storage, owner._bufferCache.GetTransferRing(GpuBufferUsage.DeviceLocal, storage.Description.Data.Size), writeBack: true);
                            }
                            finally
                            {
                                owner._scheduler.QueueCompletionAction(storage.RetireStencilStorage);
                            }
                        }
                    }

                    if (DepthStorageImages is { } depthImages)
                    {
                        foreach (var (depth, storage) in depthImages)
                        {
                            try
                            {
                                if (CommandsRecorded) owner._imageCache.CopyImage(storage, depth);
                            }
                            finally
                            {
                                owner._scheduler.QueueCompletionAction(storage.Dispose);
                            }
                        }
                    }

                    if (!Committed && FeedbackSnapshots is { } feedbackSnapshots)
                    {
                        foreach (var snapshot in feedbackSnapshots)
                        {
                            snapshot.Dispose();
                        }
                    }

                    if (Committed)
                    {
                        return;
                    }

                    foreach (var stage in Stages)
                    {
                        owner.DestroyStageBindings(stage);
                    }

                    foreach (var (buffer, memory) in OverflowBuffers)
                    {
                        owner._presenter.RecycleHostBuffer(buffer, memory, spill: true);
                    }
                }
                finally
                {
                    foreach (var stage in Stages) owner.ReturnStageScratch(stage);
                    Stages.Clear();
                    OverflowBuffers.Clear();
                    streamRetention = null;
                }
            }
        }

        private RenderPreparation? _preparation;
        internal bool IsPreparing => _preparation is { CommandsRecorded: false };
        private RenderPreparation? _sparePreparation;
        private RenderPipelineEntry? _boundGraphicsPipeline;
        private ulong _profileComputePipeline;
        internal ulong _profileComputeHash;

        // SHARPEMU_GPU_CHECKPOINTS=1 only; disabled, each call is one static readonly bool test.
        internal void MarkGraphicsCheckpoint(CommandBuffer command, GpuHangReport.RecordKind kind)
        {
            if (!GpuHangReport.Enabled) return;
            var entry = _boundGraphicsPipeline;
            GpuHangReport.Mark(command, kind, entry?.ProfileVertexHash ?? 0, entry?.ProfilePixelHash ?? 0, entry?.Id ?? 0);
        }

        internal void MarkComputeCheckpoint(CommandBuffer command, GpuHangReport.RecordKind kind)
        {
            if (!GpuHangReport.Enabled) return;
            GpuHangReport.Mark(command, kind, _profileComputeHash, 0, _profileComputePipeline);
        }

        internal bool _renderingActive;
        private RenderingState _renderingState;
        private VulkanCommandProfile.MeshDrawState _profileMeshDrawState;
        private long _renderingScopesBegun;
        // SHARPEMU_DEFER_GLOBAL_BARRIERS=0 ends the rendering scope at every guest cache flush again.
        internal static readonly bool DeferGlobalBarriers =
            Environment.GetEnvironmentVariable("SHARPEMU_DEFER_GLOBAL_BARRIERS") != "0";
        internal bool _renderingWritesMemory;
        private bool _nextDrawWritesMemory;
        internal bool _globalBarrierAfterRendering;
        // A graphics worker segment: see BeginRendering.
        private bool _writerScopes;
        // Attachment barriers that order this rendering scope before later work; see TryDeferUntilRenderingEnds.
        private readonly List<ImageMemoryBarrier2> _barriersAfterRendering = new();
        private PipelineStageFlags _afterRenderingSourceStages;
        private PipelineStageFlags _afterRenderingDestinationStages;
        private bool _hasBoundDepth;
        private DepthAttachmentState _boundDepth;
        private DepthStencilState _boundDepthLoadState;
        // A sampled depth target was cleared with a transfer; the rendering scope loads it instead.
        private bool _depthClearRecordedSeparately;

        RenderHostLimits IRenderHost.Limits => _renderHostLimits;

        bool IRenderHost.SupportsNativeRectangles => _presenter._supportsFillRectangle || _presenter._supportsRectangleGeometry;
        bool IRenderHost.SupportsTessellation => _presenter._supportsTessellation;
        bool IRenderHost.SupportsLastProvokingVertex => _presenter._supportsLastProvokingVertex;
        bool IRenderHost.SupportsShaderStencilExport => _presenter._supportsShaderStencilExport;
        bool IRenderHost.SupportsMixedAttachmentSamples => _presenter._supportsMixedAttachmentSamples;

        bool IRenderHost.TryCopyImage(in ImageRequest source, in ImageRequest destination)
        {
            if (_worker)
                throw Serial("frontend image copy");
            return _imageCache.TryCopyImage(source, destination);
        }

        IImageFormatSupport IRenderHost.FormatSupport => _deviceInfo;

        public bool IsRecordingWorker => _worker;

        public bool IsRecording
        {
            get
            {
                if (_presenter._deviceLost)
                {
                    return false;
                }

                if (_worker)
                {
                    return true;
                }

                EnsureBatchedGuestCommands();
                return _scheduler.Active;
            }
        }

        public void CompletePendingImageRows()
        {
            if (!_worker && _imageCache.HasPendingRows)
            {
                _imageCache.CompletePendingRows();
            }
        }

        public void RunPendingOperations()
        {
            if (_worker)
            {
                return;
            }

            CompletePendingImageRows();
            _presenter.RunPendingCommands();
        }

        public void SetDebugInformation(RecordedOperation operation, ulong submitId, uint argument0, uint argument1, uint argument2, uint argument3, ulong argument4)
        {
            var recording = CurrentRecording();
            recording.SetDebugInfo((uint)operation, submitId, argument0, argument1, argument2, argument3, argument4);
        }

        public ulong ClampMappedSize(ulong address, ulong size)
            => ClampMappedSize(address, size, null, -1, out _);

        ulong IRenderHost.ClampMappedIndexSize(ulong address, ulong size)
        {
            var mapped = ClampMappedSize(address, size, null, -1, out _, allowUnmappedStart: true);
            // CanRead can stop at a region boundary even when the next region is mapped.
            // Extend through adjacent regions until the first actual gap.
            while (mapped != 0 && mapped < size)
            {
                var next = ClampMappedSize(address + mapped, size - mapped, null, -1, out _, allowUnmappedStart: true);
                if (next == 0) break;
                mapped += next;
            }
            return mapped;
        }

        private struct ClampedRange
        {
            public ulong Address;
            public ulong Requested;
            public ulong Mapped;
            public long Spans;
            public bool Candidate;
            public bool Sparse;
        }

        private sealed class ClampedRanges(SharpEmu.HLE.GpuMemory.GuestGpuMemory memory)
        {
            public const int Bits = 12;
            public readonly SharpEmu.HLE.GpuMemory.GuestGpuMemory Memory = memory;
            public readonly ClampedRange[] Entries = new ClampedRange[1 << Bits];
        }

        [ThreadStatic]
        private static ClampedRanges? t_clampedRanges;

        // sparse: the range was kept whole over unmapped pages and binds through a sparse arena (see GuestBufferCache.SparseSpans).
        private ulong ClampMappedSize(ulong address, ulong size, PreparedStageBindings? prepared, int bufferIndex, out bool sparse,
            bool allowUnmappedStart = false)
        {
            var candidate = prepared is not null && IsSparseCandidate(prepared.Resources.Info.Buffers[bufferIndex]);
            if (SharpEmu.HLE.GpuMemory.GuestGpuMemoryHook.Current is not { } memory)
            {
                return FindMappedSize(address, size, prepared, bufferIndex, candidate, out sparse, allowUnmappedStart);
            }

            var ranges = t_clampedRanges;
            if (!ReferenceEquals(ranges?.Memory, memory)) t_clampedRanges = ranges = new ClampedRanges(memory);
            var spans = memory.SpanVersion;
            var slot = (address * 0x9E37_79B9_7F4A_7C15ul ^ size * 0xC2B2_AE3D_27D4_EB4Ful ^ (candidate ? 1ul << 63 : 0)) >> (64 - ClampedRanges.Bits);
            ref var known = ref ranges!.Entries[slot];
            if (known.Mapped != 0 && known.Address == address && known.Requested == size && known.Spans == spans && known.Candidate == candidate &&
                !(known.Sparse && _worker))
            {
                sparse = known.Sparse;
                return known.Mapped;
            }

            var mapped = FindMappedSize(address, size, prepared, bufferIndex, candidate, out sparse, allowUnmappedStart);
            known = new ClampedRange { Address = address, Requested = size, Mapped = mapped, Spans = spans, Candidate = candidate, Sparse = sparse };
            return mapped;
        }

        private ulong FindMappedSize(ulong address, ulong size, PreparedStageBindings? prepared, int bufferIndex, bool candidate, out bool sparse,
            bool allowUnmappedStart)
        {
            sparse = false;
            candidate &= size <= GuestBufferCache.SparseSpanLimit;
            using var profileScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.BufferMappedRangeValidation);
            // A whole readable range is the common case and answers for its start too.
            var valid = address != 0 && size != 0 && size <= ulong.MaxValue - address;
            var prefix = valid ? _guestMemory.ReadableBytes(address, size) : 0;
            if (valid && prefix == size)
            {
                return size;
            }

            if (prefix == 0)
            {
                if (valid && candidate && !_worker && _guestBacking.MayHoldBackedBytes(address, size) &&
                    _bufferCache.SparseBindingSize(address, size) is var pieces and not 0)
                {
                    sparse = true;
                    return pieces;
                }

                if (allowUnmappedStart)
                {
                    return 0;
                }

                // The render thread can unmap a PRT page after a worker's earlier read found it mapped. The render thread
                // then records the item again, in order; a range that is really invalid stays fatal there.
                if (valid && _worker)
                {
                    _ = IsUnresidentPrtPage(address);
                }

                var context = string.Empty;
                if (prepared is not null)
                {
                    var resource = prepared.Resources.Info.Buffers[bufferIndex];
                    var words = prepared.Stage.Resources.Buffers[bufferIndex];
                    context = $" stage={prepared.Program.Stage} hash=0x{prepared.Program.Hash:X16} shader=0x{prepared.Stage.ShaderBase:X16} " +
                        $"buffer={bufferIndex} source={resource.Source} pc=0x{resource.FirstUsePc:X} " +
                        $"descriptor=[{string.Join(",", words.Select(word => $"{word:X8}"))}] " +
                        $"user_data=[{string.Join(",", prepared.Stage.Resources.UserData.Select(word => $"{word:X8}"))}]";
                }
                throw SubmissionScheduler.Fatal($"The buffer range starts in unmapped memory: address=0x{address:X16} size=0x{size:X16}.{context}");
            }

            if (RenderTrace.Enabled)
            {
                RenderTrace.Write($"Clamped a buffer range to its mapped part: address=0x{address:X16} size=0x{size:X16} clamped=0x{prefix:X16}");
            }

            if (prepared is null || !_guestBacking.MayHoldBackedBytes(address + prefix, size - prefix))
            {
                return prefix;
            }

            // A read binding over a range mapped in pieces keeps its whole size: it binds one sparse arena where the
            // mapped pages read their data and the pages between them read zeros (see GuestBufferCache.SparseSpans).
            // The span comes from the kernel's mapping table, whose lock the render thread takes already; a recording worker
            // leaves the range to it.
            if (candidate && _worker)
            {
                throw Serial("partly mapped buffer range", resumable: true);
            }

            if (candidate && _bufferCache.SparseBindingSize(address, size) is var kept and not 0)
            {
                if (RenderTrace.Enabled)
                {
                    RenderTrace.Write($"Kept a buffer range over unmapped pages in a sparse arena: address=0x{address:X16} size=0x{size:X16}");
                }

                sparse = true;
                return kept;
            }

            if (!candidate) NoteBufferCutAtGap(prepared, bufferIndex, address, size, prefix);
            return prefix;
        }

        // Only a storage buffer the shader reads: a written range would need its writes tracked across the unmapped pages.
        private static bool IsSparseCandidate(SharpEmu.ShaderCompiler.Resources.BufferResource resource) => !resource.Written;

        public ResourceSlotIdentifier FindAttachment(ref ImageRequest request, ref Extent2D extent, bool exactFormat)
        {
            _imageCache.LeaveOutUnreachedLayers(ref request);
            var id = FindImage(ref request, exactFormat);
            var image = Image(id);
            var backing = image.Backing;
            var view = CachedImage.ClampToHostLevels(request.View, backing.MipLevels, image.Description.Resources.Levels);
            if (view.BaseLevel >= backing.MipLevels)
                throw SubmissionScheduler.Fatal($"Attachment mip {view.BaseLevel} exceeds its backing's {backing.MipLevels} levels.");
            var level = (int)view.BaseLevel;
            var logical = image.Description.HostExtent;
            var layers = backing.ImageType == ImageType.Type3D
                ? Math.Max(1u, Math.Min(backing.Extent.Depth, logical.Depth) >> level)
                : Math.Min(backing.Layers, image.Description.Resources.Layers);
            if (view.BaseLayer >= layers || view.LayerCount == 0)
                throw SubmissionScheduler.Fatal($"Attachment layers {view.BaseLayer}+{view.LayerCount} exceed the backing mip's {layers} layers.");
            extent.Width = Math.Min(extent.Width, Math.Max(1u, Math.Min(backing.Extent.Width, logical.Width) >> level));
            extent.Height = Math.Min(extent.Height, Math.Max(1u, Math.Min(backing.Extent.Height, logical.Height) >> level));
            request.View = view with
            {
                Format = request.Role == ImageRole.DepthTarget ? backing.Format : view.Format,
                LayerCount = Math.Min(view.LayerCount, layers - view.BaseLayer),
            };
            return id;
        }

        public ResourceSlotIdentifier FindImage(ref ImageRequest request, bool exactFormat)
        {
            _imageCache.TraceNativeColorMetadata(request);
            _imageCache.TraceTextureMetadata(request);
            SynchronizeColorMetadata(request);
            if (_worker)
            {
                if (request.Description.Metadata.NativeColorClear)
                {
                    var found = LookUpImage(ref request, exactFormat, nativeClearFollows: true);
                    ApplyNativeColorClear(found, request);
                    return found;
                }
                return LookUpImage(ref request, exactFormat);
            }

            EnsureBatchedGuestCommands();
            if (request.Role == ImageRole.ColorTarget && !request.Description.Metadata.NativeColorClear &&
                request.Description.DccSliceSize is var sliceSize and not 0)
            {
                _imageCache.SynchronizeGuestDccMetadata(request.Description.Metadata.Range.Address, sliceSize,
                    request.View.BaseLayer, request.View.LayerCount);
            }

            var imageIdentifier = _imageCache.FindImage(ref request, exactFormat);
            ApplyNativeColorClear(imageIdentifier, request);
            return imageIdentifier;
        }

        private ResourceSlotIdentifier LookUpImage(ref ImageRequest request, bool exactFormat = false, bool nativeClearFollows = false)
        {
            if (!_worker)
            {
                return _imageCache.FindImage(ref request, exactFormat);
            }

            var metadataBaseLayer = request.View.BaseLayer;
            if (_imageCache.TryFindImageForSlice(ref request, exactFormat, out var found, nativeClearFollows, out var redescribes))
            {
                if (redescribes || FollowsNativeKeys(in request)) NoteDccRedescription(found, in request, metadataBaseLayer);
                return found;
            }

            throw FailedLookup(request.Description.Data.Address, "image lookup", "repeated image lookup");
        }

        private SerialRequiredException FailedLookup(ulong address, string reason, string repeatedReason)
        {
            if (StopRepeatedLookupFailures)
            {
                foreach (var (failed, sequence) in _failedSliceLookups)
                {
                    if (failed == address)
                    {
                        return new SerialRequiredException(repeatedReason, resumable: false, restAfter: sequence);
                    }
                }
            }

            _failedSliceLookups.Add((address, _itemSequence));
            return Serial(reason, resumable: true);
        }

        private static readonly bool StopRepeatedLookupFailures = Environment.GetEnvironmentVariable("SHARPEMU_STOP_REPEATED_LOOKUP_FAILURES") != "0";
        private readonly List<(ulong Address, long Sequence)> _failedSliceLookups = new();

        public void ResetBindings()
        {
            ResetImageBindings();
            _hasBoundDepth = false;
            _depthClearRecordedSeparately = false;
            _boundGraphicsPipeline = null;
        }

        // The acquisition below reads the attachment back into its result and keeps no reference to it,
        // so one render-thread instance serves every draw.
        private ColorAttachment? _colorAttachmentScratch;

        ColorAttachmentAcquisition IRenderHost.AcquireColorAttachment(in ColorTargetState target)
        {
            var attachment = _colorAttachmentScratch ??= new ColorAttachment();
            attachment.ImageIdentifier = target.Image;
            attachment.Request = target.Resolution.Request;
            attachment.Resolution = target.Resolution;
            attachment.Image = null!;
            attachment.View = default;
            attachment.Packed = null;
            attachment.Clear = false;
            attachment.ClearValue = default;
            AcquireColorAttachment(attachment);
            return new ColorAttachmentAcquisition(
                attachment.ImageIdentifier,
                attachment.View,
                attachment.Image.Backing.Samples,
                attachment.Clear,
                attachment.ClearValue) { Packed = attachment.Packed, Backing = attachment.Image };
        }

        void IRenderHost.PrepareMixedSampleFallback()
        {
            if (_worker)
            {
                throw Serial("mixed sample fallback");
            }

            if (!_deviceInfo.StorageImageMultisampleSupported)
            {
                throw SubmissionScheduler.Fatal(
                    "Mixed sample counts require temporary attachments but the device lacks shaderStorageImageMultisample.");
            }
        }

        // What the bind does to each aspect, from the draw's depth and stencil state: the stencil plane is claimed only by a bind that
        // tests or writes stencil.
        private static DepthTargetUse DepthUseOf(in DepthAttachmentState depth) =>
            new(depth.Target.State.AttachmentWriteAspects(depth.Target.Target.Format), depth.Target.State.StencilTestEnabled);

        // The clear a pass loads covers every layer it renders, so none of them keeps an HTile clear for its next bind.
        private void ConsumeHtileClears(ulong htile, uint firstLayer, uint layerCount)
        {
            for (var layer = firstLayer; layer < firstLayer + layerCount; layer++)
            {
                if (_imageCache.IsMetadataCleared(htile, layer) && !_imageCache.SetMetadataSlice(htile, layer, false))
                {
                    throw SubmissionScheduler.Fatal($"The HTile clear state could not be consumed: htile=0x{htile:X16} layer={layer}.");
                }
            }
        }

        // A load clears every layer of its view. Layers that differ in their pending clears get them here, those with the same planes together.
        private ImageAspectFlags ClearPendingLayers(CachedImage image, ulong htile, ImageViewDescription view, Extent2D area, ClearDepthStencilValue value,
            ImageAspectFlags planes, bool onlyMixed)
        {
            Span<ImageAspectFlags> layers = stackalloc ImageAspectFlags[(int)view.LayerCount];
            var pending = _imageCache.PendingHtileClears(htile, view.BaseLayer, view.LayerCount, layers) & planes;
            foreach (ref var layer in layers) layer &= planes;
            float DepthOf(int layer) => _imageCache.FixedHtileClear(htile, view.BaseLayer + (uint)layer) ?? value.Depth;
            if (pending == 0 || (onlyMixed && !layers.ContainsAnyExcept(layers[0]))) return 0;

            EndRendering();
            var command = BeginBatchedGuestCommands();
            TransitionImage(image, AccessFlags.DepthStencilAttachmentReadBit | AccessFlags.DepthStencilAttachmentWriteBit,
                new SubresourceRange(view.BaseLevel, view.LevelCount, view.BaseLayer, view.LayerCount), command);
            NoteDepthAspectWrites(pending);
            if ((pending & ImageAspectFlags.StencilBit) != 0) NoteStencilWrites(image, StencilCopy.EveryBit);
            for (int first = 0, end; first < layers.Length; first = end)
            {
                var cleared = layers[first];
                var depth = DepthOf(first);
                for (end = first + 1; end < layers.Length && layers[end] == cleared && DepthOf(end) == depth;) end++;
                if (cleared == 0) continue;
                var part = view with { BaseLayer = view.BaseLayer + (uint)first, LayerCount = (uint)(end - first) };
                if ((cleared & ImageAspectFlags.DepthBit) != 0) ConsumeHtileClears(htile, part.BaseLayer, part.LayerCount);
                if ((cleared & ImageAspectFlags.StencilBit) != 0) _imageCache.ConsumeStencilClear(htile, part.BaseLayer, part.LayerCount);
                var attachment = new RenderingAttachmentInfo
                {
                    SType = StructureType.RenderingAttachmentInfo,
                    ImageView = image.GetOrCreateView(part),
                    ImageLayout = ImageLayout.General,
                    LoadOp = AttachmentLoadOp.Clear,
                    StoreOp = AttachmentStoreOp.Store,
                    ClearValue = new ClearValue { DepthStencil = value with { Depth = depth } },
                };
                var rendering = new RenderingInfo
                {
                    SType = StructureType.RenderingInfo,
                    RenderArea = new Rect2D(new Offset2D(0, 0), area),
                    LayerCount = part.LayerCount,
                    PDepthAttachment = (cleared & ImageAspectFlags.DepthBit) != 0 ? &attachment : null,
                    PStencilAttachment = (cleared & ImageAspectFlags.StencilBit) != 0 ? &attachment : null,
                };
                using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
                {
                    _vk.CmdBeginRendering(command, &rendering);
                    _vk.CmdEndRendering(command);
                }
            }

            return pending;
        }

        DepthAttachmentAcquisition IRenderHost.AcquireDepthAttachment(in DepthAttachmentState depth)
        {
            if (_worker)
            {
                return AcquireDepthAttachmentForSlice(in depth);
            }

            ref readonly var resolution = ref depth.Target.Target;
            if (IsStaleImage(depth.Image, out _))
            {
                throw SubmissionScheduler.Fatal($"The depth target changed after render-state discovery: address=0x{resolution.DepthAddress:X16}.");
            }

            // The registers tell before the view whether the bind writes, the HTile clear state only after it (the view registers
            // the metadata). A bind that writes neither aspect leaves the write order alone (GuestImageCache.NewerKeptAlias).
            var use = DepthUseOf(in depth);
            var writes = use.WritesAnyAspect;
            var view = _imageCache.AcquireDepthTargetView(depth.Image, resolution.Request, use);
            EnsureBatchedGuestCommands();
            var layer = resolution.Request.View.BaseLayer;
            var layers = resolution.Request.View.LayerCount;
            // The stencil clear waits for a bind that uses stencil: only that one claims the plane.
            var loadsStencil = LoadsHtileStencil(in depth);
            // The pass loads one register value for all its layers; a depth that the HTile words name is cleared ahead of it.
            var fixedDepth = false;
            for (var index = layer; resolution.HasHtile && !fixedDepth && index < layer + layers; index++)
            {
                fixedDepth = _imageCache.FixedHtileClear(resolution.HtileAddress, index) is not null;
            }

            var mixedClear = resolution.HasHtile && (layers > 1 || fixedDepth) ? ClearPendingLayers(_imageCache.GetImage(depth.Image), resolution.HtileAddress,
                resolution.Request.View, new Extent2D(resolution.Width, resolution.Height),
                new ClearDepthStencilValue(depth.Target.State.DepthClearValue, depth.Target.State.StencilClearValue),
                loadsStencil ? ImageAspectFlags.DepthBit | ImageAspectFlags.StencilBit : ImageAspectFlags.DepthBit, onlyMixed: !fixedDepth) : 0;
            var metadataClear = resolution.HasHtile && _imageCache.IsMetadataCleared(resolution.HtileAddress, layer);
            if (metadataClear || resolution.HasHtile && depth.Target.State.DepthClearEnabled)
            {
                ConsumeHtileClears(resolution.HtileAddress, layer, layers);
            }

            var stencilClear = loadsStencil && _imageCache.ConsumeStencilClear(resolution.HtileAddress, layer, layers);
            var writesPlane = (stencilClear || (mixedClear & ImageAspectFlags.StencilBit) != 0) && !use.WritesStencil;
            if (((mixedClear != 0 || metadataClear || stencilClear) && !writes) || writesPlane)
            {
                _imageCache.MarkDepthTargetCleared(depth.Image, writesPlane);
            }

            if (resolution.HasHtile)
            {
                _imageCache.NoteDepthClearValue(resolution.HtileAddress, depth.Target.State.DepthClearValue);
            }

            if (HtileMarkOf(in depth, writes, out var mark))
            {
                _imageCache.MarkHtileStale(mark.Htile, mark.FirstLayer, mark.LayerCount, mark.Image, mark.SliceSize, mark.RangeSize,
                    mark.DepthClear, mark.StencilClear);
            }

            var image = _imageCache.GetImage(depth.Image);
            return new DepthAttachmentAcquisition(view, image.Backing.Samples, metadataClear, stencilClear);
        }

        // Whether the bind reads stencil through an HTile that holds it (DB_STENCIL_INFO.TILE_STENCIL_DISABLE 0).
        private static bool LoadsHtileStencil(in DepthAttachmentState depth) =>
            depth.Target.Target.HasHtile && depth.Target.Target.Request.Description.Metadata.StencilCompressed && DepthUseOf(in depth).UsesStencil;

        // The host keeps depth uncompressed and writes no HTile; the words of a depth target it renders to are generated from the
        // image when the guest reads them (GuestImageCache.PublishStaleHtiles). Multisampled targets and mips above 0 are not
        // maintained and keep whatever the guest left in them.
        private static bool HtileIsMaintained(in DepthTargetResolution resolution) =>
            GuestImageCache.HtileIsMaintained(resolution.Samples, resolution.Request.View.BaseLevel) && resolution.HtileSize != 0;

        private static ulong HtileSliceSize(in DepthTargetResolution resolution) =>
            resolution.HtileSize / Math.Max(1u, resolution.Request.Description.Resources.Layers);

        // What a bind that writes depth leaves stale. The render thread marks it as it records the bind, a worker records the
        // mark for its segment's join (SliceRequests.HtileMarks): which slices are stale at the worker's time says nothing about
        // the stream order, so a worker never consults the live state.
        internal static bool HtileMarkOf(in DepthAttachmentState depth, bool writes, out SliceHtileMark mark)
        {
            ref readonly var resolution = ref depth.Target.Target;
            if (!resolution.HasHtile || !writes || !HtileIsMaintained(in resolution))
            {
                mark = default;
                return false;
            }

            var view = resolution.Request.View;
            mark = new SliceHtileMark(resolution.HtileAddress, view.BaseLayer, view.LayerCount, depth.Image, HtileSliceSize(in resolution),
                resolution.HtileSize, depth.Target.State.DepthClearValue, depth.Target.State.StencilClearValue);
            return true;
        }

        // The image transition ends the scope only when it records a barrier.
        public DrawScopeToken DrawScope =>
            _renderingActive ? new DrawScopeToken(_renderingScopesBegun, _imageCache.LookupGeneration, _imageCache.MetadataGeneration) : default;

        public void KeepDepthAttachment(in DepthAttachmentState depth)
        {
            _hasBoundDepth = true;
            _boundDepth = depth;
            _boundDepthLoadState = depth.LoadState;
            if (_imageCache.PeekImage(depth.Image) is { } image)
            {
                var written = depth.LoadState.AttachmentWriteAspects(depth.Target.Target.Format);
                NoteDepthAspectWrites(written);
                NoteStencilWrites(image, depth.LoadState.StencilWriteBits);
                if (_worker)
                {
                    _hazards!.NoteAttachmentWrites(image, written);
                }
                else if (image.Backing.SubresourceStates is null)
                {
                    image.Backing.State = DepthAspectRule.NoteAttachmentWrites(image.Backing.State, written);
                }
            }
        }

        private readonly StagePreparationMemo?[] _keptTextureSets = new StagePreparationMemo?[2];
        private readonly StagePreparationMemo?[] _committedTextureSets = new StagePreparationMemo?[2];
        private DrawScopeToken _keptTextureScope;
        private static readonly SharpEmu.HLE.Diagnostics.ThreadCounter _texturesKept = new();

        internal static long TakeTexturesKept() => _texturesKept.Take();

        private static int TextureSetSlot(ShaderProgramInfo program) => program.Stage switch
        {
            ShaderStageKind.Vertex => 0,
            ShaderStageKind.Pixel => 1,
            _ => -1,
        };

        private bool KeepsTextureSet(PreparedStageBindings stage)
        {
            var slot = TextureSetSlot(stage.Program);
            return slot >= 0 && stage.Memoized && stage.Memo is { Valid: true } memo &&
                ReferenceEquals(_keptTextureSets[slot], memo) && _keptTextureScope.IsActive && DrawScope == _keptTextureScope &&
                _presenter._hostMovieFramePixels is null;
        }

        // An observation on the render thread: the images of a committed or kept set may hold guest CPU stores made before
        // it, so the draws after it bind and refresh them again. A worker's segment refreshes its images in the prologue.
        internal void ForgetTextureSets()
        {
            _keptTextureSets[0] = null;
            _keptTextureSets[1] = null;
            _committedTextureSets[0] = null;
            _committedTextureSets[1] = null;
        }

        public void TransitionDepthAttachment(in DepthAttachmentState depth, ImageAspectFlags writeAspects)
        {
            var command = BeginBatchedGuestStateCommands();
            var image = Image(depth.Image);
            var view = depth.Target.Target.Request.View;
            var access = AccessFlags.DepthStencilAttachmentReadBit | (writeAspects != 0 ? AccessFlags.DepthStencilAttachmentWriteBit : 0);
            // The aspect rule records sampling, not attachment tests: an earlier scope's depth writes still order this scope.
            TransitionImage(image, access, new SubresourceRange(view.BaseLevel, view.LevelCount, view.BaseLayer, view.LayerCount), command);
            _hasBoundDepth = true;
            _boundDepth = depth;
            _boundDepthLoadState = depth.LoadState;
            NoteDepthAspectWrites(writeAspects);
            NoteStencilWrites(image, _boundDepthLoadState.StencilWriteBits);
        }

        public BufferBinding NullBuffer => new(NullBufferHandle.Handle, 0);

        public ulong UploadMeshVertexIndices(ReadOnlySpan<uint> indices)
        {
            if (_worker)
            {
                throw Serial("mesh index upload", resumable: true);
            }

            return UploadHostBufferAddress(System.Runtime.InteropServices.MemoryMarshal.AsBytes(indices), "mesh index buffer");
        }

        public bool TryGetMeshIndexAddress(ulong address, ulong size, out ulong deviceAddress)
        {
            var (buffer, offset) = _worker
                ? ObtainBufferForSlice(address, size, isWritten: false, isTexelBuffer: false)
                : _bufferCache.ObtainBuffer(address, size, false, requiresDeviceAddress: true);
            deviceAddress = buffer.HasDeviceAddress ? checked(buffer.DeviceAddress + offset) : 0;
            return deviceAddress != 0;
        }

        // The caller obtained the index buffer itself first, which completes the writes a table cannot take part in.
        public bool TryGetMeshIndexGroups(in MeshIndexGroupRequest request, out MeshIndexGroupTable groups)
        {
            groups = default;
            return _presenter._meshIndexGroups is { } cache && !(_worker && HasEarlierWrites(request.Address, request.ByteCount)) &&
                cache.TryGet(in request, out groups);
        }

        private bool HasEarlierWrites(ulong address, ulong size) =>
            _presenter._translation.PendingWrites is not { } pending || pending.MayHavePending(address, size) ||
            _presenter._commandThread!.HasPendingRange(address, size);

        // A host buffer of the open preparation holds bytes that a shader reads through their device address; the draw
        // that consumes them retires it.
        private ulong UploadHostBufferAddress(ReadOnlySpan<byte> bytes, string label) => UploadHostBufferAddress(bytes, label, 0, out _);

        private ulong UploadHostBufferAddress(ReadOnlySpan<byte> bytes, string label, BufferUsageFlags usage, out VkBuffer buffer)
        {
            var preparation = RequirePreparation();
            buffer = _presenter.CreateHostBuffer(bytes,
                BufferUsageFlags.StorageBufferBit | BufferUsageFlags.ShaderDeviceAddressBit | usage,
                out var memory, out _);
            preparation.OverflowBuffers.Add((buffer, memory));
            var addressInfo = new BufferDeviceAddressInfo
            {
                SType = StructureType.BufferDeviceAddressInfo,
                Buffer = buffer,
            };
            var address = _vk.GetBufferDeviceAddress(_device, &addressInfo);
            if (address == 0) throw new InvalidOperationException($"The {label} has no device address.");
            return address;
        }

        public ulong ObtainBufferDeviceAddress(ulong address, ulong size, bool isWritten)
        {
            if (_worker)
            {
                // Never a copy: a shader of the draw can write the range behind the pointer that another one reads.
                var (sliceBuffer, sliceOffset, _) = ObtainBufferRangeForSlice(address, size, isWritten, isTexelBuffer: false, mayCopy: false);
                return checked(sliceBuffer.DeviceAddress + sliceOffset);
            }

            var (buffer, offset) = _bufferCache.ObtainBuffer(address, size, isWritten, requiresDeviceAddress: true);
            if (isWritten) _preparation?.WritableBuffers.Add((buffer, address, size, false));
            return checked(buffer.DeviceAddress + offset);
        }

        public void PrepareBufferAllocations(ReadOnlySpan<SharpEmu.HLE.GpuMemory.GuestSpan> ranges)
        {
            // A worker allocates nothing: it finds each range in a buffer that exists, or hands the draw over in front of its hull.
            if (_worker) return;
            _bufferCache.PrepareBufferAllocations(ranges);
        }

        public BufferBinding ObtainBuffer(ulong address, ulong size, bool isWritten)
        {
            if (_worker)
            {
                var (sliceBuffer, sliceOffset) = ObtainBufferForSlice(address, size, isWritten, isTexelBuffer: false);
                _lastObtainedBuffer = sliceBuffer;
                return new BufferBinding(sliceBuffer.Handle.Handle, sliceOffset);
            }

            var (buffer, offset) = _bufferCache.ObtainBuffer(address, size, isWritten);
            _lastObtainedBuffer = buffer;
            return new BufferBinding(buffer.Handle.Handle, offset);
        }

        // The ring takes the bytes unless it would wrap over a prepared binding; then a host buffer of the draw takes them.
        public BufferBinding UploadTransient(ReadOnlySpan<byte> data, uint alignment)
        {
            if (_worker)
            {
                return _arena!.TryUpload(data, alignment, out var arenaBuffer, out var arenaOffset) ? new BufferBinding(arenaBuffer.Handle, arenaOffset) : throw Serial("arena", resumable: true);
            }

            var preparation = RequirePreparation();
            var stream = _bufferCache.GetTransferRing(GpuBufferUsage.Stream, (ulong)data.Length);
            if (stream.TryMap((ulong)data.Length, out var offset, alignment))
            {
                data.CopyTo(stream.Mapped[(int)offset..]);
                stream.Commit();
                return new BufferBinding(stream.Handle.Handle, offset);
            }

            // Transient uploads also back storage-buffer descriptors, so match the ring's usage.
            var buffer = _presenter.CreateHostBuffer(data, GpuBuffer.AllFlags, out var memory, out _);
            preparation.OverflowBuffers.Add((buffer, memory));
            if (RenderTrace.Enabled)
            {
                RenderTrace.Write($"The stream ring could not take an upload inside a preparation; a host buffer holds it: bytes={data.Length} alignment={alignment}");
            }

            return new BufferBinding(buffer.Handle, 0);
        }

        public void BindVertexBuffers(ReadOnlySpan<BufferBinding> bindings, VertexInputInfo input)
        {
            if (bindings.IsEmpty) return;
            var command = BeginBatchedGuestStateCommands();
            if (VertexBuffersAlreadyBound(command, bindings))
            {
                return;
            }

            var buffers = stackalloc VkBuffer[bindings.Length];
            var offsets = stackalloc ulong[bindings.Length];
            for (var index = 0; index < bindings.Length; index++)
            {
                buffers[index] = new VkBuffer(bindings[index].Handle);
                offsets[index] = bindings[index].Offset;
            }

            using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
            {
                _vk.CmdBindVertexBuffers(command, 0, (uint)bindings.Length, buffers, offsets);
            }
        }

        public void BindIndexBuffer(BufferBinding binding, IndexType type)
        {
            var command = BeginBatchedGuestStateCommands();
            if (!IndexBufferAlreadyBound(command, new VkBuffer(binding.Handle), binding.Offset, type))
            {
                using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
                {
                    _vk.CmdBindIndexBuffer(command, new VkBuffer(binding.Handle), binding.Offset, type);
                }
            }
        }

        public IResourcePreparation BeginPreparation()
        {
            if (_preparation is not null)
            {
                throw SubmissionScheduler.Fatal("A resource preparation is already open.");
            }

            _preparationStreamCopied = false;
            _preparationBoundUnreadable = false;
            if (_worker)
            {
                _preparation = (_sparePreparation ??= new RenderPreparation(this)).Open(null);
                return _preparation;
            }

            // Acquire the decoded frame before any stage selects its movie texture planes.
            _presenter.PumpHostMovieFrame();

            if (_presenter._batchDrawCount >= (_renderingActive ? DrawsPerBatchInRenderPass : DrawsPerBatch))
            {
                if (GpuSyncProfile.Enabled)
                {
                    GpuSyncProfile.CountBatchFlush();
                }

                EndRendering();
                FlushBatchedGuestCommands();
            }

            // A replaced image keeps its memory until its batch completes. A load can replace more than the card holds in one batch.
            if (_imageCache.HoldsManyDestroyedImages && _presenter._batchDrawCount != 0 && !_scheduler.InsideTickCallback)
            {
                EndRendering();
                FlushBatchedGuestCommands();
                _presenter.ReclaimDestroyedImages();
                _imageCache.NoteUnreclaimedImages();
            }

            EnsureGuestSubmissionCapacity();
            EnsureBatchedGuestCommands();
            _preparation = (_sparePreparation ??= new RenderPreparation(this)).Open(_bufferCache.GetTransferRing(GpuBufferUsage.Stream, 0).RetainUpcomingAllocations());
            // An owner merged while the scope is open retires only after it closes: the scope's bindings may still name it.
            _bufferCache.BeginPreparation();
            _contentUploads?.BeginPreparation();
            return _preparation;
        }

        private RenderPreparation RequirePreparation() =>
            _preparation ?? throw SubmissionScheduler.Fatal("The resource preparation is not open.");

        private RenderPipelineEntry? _lastPipelineEntry;

        // A draw asks for its pipeline when it binds it and again when it commits its bindings; an id is never used twice.
        private RenderPipelineEntry RequirePipelineEntry(in PipelineHandle pipeline) =>
            _lastPipelineEntry is { } last && last.Id == pipeline.Pipeline
                ? last
                : _presenter._pipelineEntries.TryGetValue(pipeline.Pipeline, out var entry)
                ? _lastPipelineEntry = entry
                : throw SubmissionScheduler.Fatal($"The pipeline handle is unknown: pipeline={pipeline.Pipeline} layout={pipeline.Layout}.");

        // Vulkan cannot sample a stencil aspect while the same aspect is attached for writes.
        // Use a per-draw storage copy for read-only stencil feedback and keep the attachment authoritative.
        private void PrepareStencilFeedback(TextureResource[] bindings)
        {
            foreach (var binding in bindings)
            {
                if (binding.StencilCopy is not { } kept || kept.Holds(~binding.UnreadTexelBits)) continue;
                if (Image(binding.ImageIdentifier) is var attachment && ReferenceEquals(attachment.StencilCopy, kept)) _ = AcquireStencilCopy(binding, attachment);
            }

            if (!_hasBoundDepth)
            {
                return;
            }

            var depthImage = Image(_boundDepth.Image);
            var attachmentView = _boundDepth.Target.Target.Request.View;
            var writes = _boundDepthLoadState.AttachmentWriteAspects(_boundDepth.Target.Target.Format);
            if ((writes & ImageAspectFlags.StencilBit) == 0)
            {
                return;
            }

            foreach (var binding in bindings)
            {
                if (binding.IsHostMovie || binding.CachedImage is not { } image ||
                    !ReferenceEquals(image, depthImage) || !ViewFormatRules.IsStencilViewFormat(binding.Request.View.Format) ||
                    !ViewsOverlap(binding.Request.View, attachmentView) || !FitsStencilPlane(binding.Request.Description, image))
                {
                    continue;
                }

                if (!_worker && SamplesStencilAspect(binding, image)) binding.StencilCopy = AcquireStencilCopy(binding, image);
                var storage = binding.StencilCopy?.Storage ?? AcquireStencilStorage(binding, image, writeBack: false);
                binding.Preparation?.Invalidate();
                binding.CachedImage = storage;
                binding.Image = storage.Backing.Handle;
                binding.View = storage.GetOrCreateView(binding.Request.View with { Aspect = ImageAspectFlags.ColorBit });
                binding.MipViews = [];
            }
        }


        // A draw that samples or stores to memory a packed attachment of the open scope holds needs that scope's draws in the
        // title image first, and they reach it only when the scope ends (EndRendering). The texture transitions end the scope
        // when they need a barrier, but a texture set kept from an earlier draw of the scope skips them.
        private void EndPackedScopeBeforeReading(TextureResource[] bindings)
        {
            if (ReadsPackedAttachment(bindings))
            {
                EndRendering();
            }
        }

        // Whether a binding reads memory a packed attachment of the open scope holds. A replayed draw and a grouped indexed run
        // skip the descriptor commit that would end the scope, so they ask too.
        private bool ReadsPackedAttachment(TextureResource[]? bindings)
        {
            if ((!_packAfterDraw && _mixedScope is null) || bindings is null)
            {
                return false;
            }

            foreach (var binding in bindings)
            {
                // Host-only fallback images have no guest bytes to alias an attachment.
                if (!binding.IsHostMovie && binding.CachedImage is { } image && image.Description.Data.Size != 0 &&
                    (OverlapsPackedAttachment(image.Description.Data.Address, image.Description.Data.Size) ||
                     (_mixedScope is { } mixed && MixedSampleColorResolver.Overlaps(mixed, image.Description.Data.Address, image.Description.Data.Size))))
                {
                    return true;
                }
            }

            return false;
        }

        private bool OverlapsPackedAttachment(ulong address, ulong size)
        {
            for (var index = 0; index < _renderingState.ColorAttachmentCount; index++)
            {
                if (_renderingState.ColorAttachments[index].Packed is { } packed && packed.Title.Overlaps(address, size))
                {
                    return true;
                }
            }

            return false;
        }

        private static int _packedStorageAliasReported;

        // A draw that stores to a packed attachment's title through a storage image while it renders into the proxy: the pack at
        // the end of its scope writes the proxy over those stores inside the render area. Not supported; reported once.
        private void ReportPackedStorageAlias(PackedColorBinding packed)
        {
            if (Volatile.Read(ref _packedStorageAliasReported) != 0 || _preparation is not { } preparation)
            {
                return;
            }

            var range = packed.Title.Description.Data;
            foreach (var stage in preparation.Stages)
            {
                foreach (var texture in stage.Textures)
                {
                    if (texture.IsStorage && texture.CachedImage is { } image && image.Overlaps(range.Address, range.Size) &&
                        Interlocked.Exchange(ref _packedStorageAliasReported, 1) == 0)
                    {
                        Console.Error.WriteLine($"[GPU][WARN] A draw stores to the packed color target at 0x{range.Address:X16} through a storage " +
                            "image while it renders into it; the pack at the end of its scope writes the rendered proxy over those stores " +
                            "inside the render area. Reported once.");
                        return;
                    }
                }
            }
        }

        // A repeated slot (repeats) binds its earlier slot's image and view, which this pass already transitioned.
        private void TransitionStageTextures(TextureResource[] bindings, int[]? repeats)
        {
            using var profileScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.ImageTransitions);
            CachedImage? depthImage = null;
            var depthFormat = Format.Undefined;
            if (_hasBoundDepth)
            {
                depthImage = Image(_boundDepth.Image);
                var depthView = _boundDepth.Target.Target.Request.View;
                depthFormat = _boundDepth.Target.Target.Format;
                if (_boundDepthLoadState.DepthClearEnabled || _boundDepthLoadState.StencilClearEnabled)
                {
                    foreach (var binding in bindings)
                    {
                        if (binding.IsHostMovie || !ReferenceEquals(binding.CachedImage, depthImage) || !ViewsOverlap(binding.Request.View, depthView))
                        {
                            continue;
                        }

                        if (_worker)
                        {
                            throw Serial("sampled depth clear");
                        }

                        // Complete the load clears before the shader reads, then restore the attachment for the draw.
                        RecordSampledDepthClear(depthImage, depthView, depthFormat);
                        _boundDepthLoadState = _boundDepthLoadState with { DepthClearEnabled = false, StencilClearEnabled = false };
                        _depthClearRecordedSeparately = true;
                        var remainingWrites = _boundDepthLoadState.AttachmentWriteAspects(depthFormat);
                        TransitionImage(depthImage,
                            AccessFlags.DepthStencilAttachmentReadBit | (remainingWrites != 0 ? AccessFlags.DepthStencilAttachmentWriteBit : 0),
                            new SubresourceRange(depthView.BaseLevel, depthView.LevelCount, depthView.BaseLayer, depthView.LayerCount),
                            BeginBatchedGuestTransferCommands());
                        break;
                    }
                }
            }

            RecordSampledColorMetadataClears(bindings);

            // Create feedback copies after load clears have been materialized;
            // otherwise a shader would sample the pre-clear contents.
            PrepareDepthFeedback(bindings);
            PrepareStencilFeedback(bindings);

            // The loop records image barriers only.
            var command = BeginBatchedGuestStateCommands();
            for (var index = 0; index < bindings.Length; index++)
            {
                var binding = bindings[index];
                if (binding.IsHostMovie || binding.CachedImage is not { } image || (repeats is not null && repeats[index] >= 0))
                {
                    continue;
                }

                var view = binding.Request.View;
                var range = new SubresourceRange(view.BaseLevel, view.LevelCount, view.BaseLayer, view.LayerCount);
                var storage = binding.IsStorage;
                ref var imageBinding = ref BindingOf(image);
                if (ImageDescription.IsEmptyRange(image.Description.Data))
                {
                    var writes = storage || imageBinding.ShaderWrite;
                    TransitionImage(image, writes ? ImageAccessState.GuestStorageAccess : AccessFlags.ShaderReadBit, range, command, guest: writes);
                }
                else if (depthImage is not null && ReferenceEquals(image, depthImage))
                {
                    var sampledAspects = ViewFormatRules.IsStencilViewFormat(view.Format) ? ImageAspectFlags.StencilBit : ImageAspectFlags.DepthBit;
                    var writes = _boundDepthLoadState.AttachmentWriteAspects(depthFormat);
                    var attachmentView = _boundDepth.Target.Target.Request.View;
                    var overlaps = ViewsOverlap(view, attachmentView);
                    if (overlaps && (sampledAspects & writes) != 0)
                    {
                        throw SubmissionScheduler.Fatal(
                            "A draw cannot sample and write the same depth or stencil aspect without feedback-loop support: " +
                            $"image=0x{image.Description.Data.Address:X16} sampledAspects={sampledAspects} writeAspects={writes} viewFormat={view.Format} viewAspect={view.Aspect} " +
                            $"sampleMip={view.BaseLevel}+{view.LevelCount} sampleLayer={view.BaseLayer}+{view.LayerCount} " +
                            $"targetMip={attachmentView.BaseLevel}+{attachmentView.LevelCount} targetLayer={attachmentView.BaseLayer}+{attachmentView.LayerCount} " +
                            $"clearDepth={_boundDepthLoadState.DepthClearEnabled} clearStencil={_boundDepthLoadState.StencilClearEnabled} depthState={_boundDepthLoadState}.");
                    }

                    var attachmentAccess = overlaps
                        ? AccessFlags.DepthStencilAttachmentReadBit | (writes != 0 ? AccessFlags.DepthStencilAttachmentWriteBit : 0)
                        : 0;
                    TransitionImage(image, AccessFlags.ShaderReadBit | attachmentAccess, range, command,
                        depth: overlaps ? DepthAspectUse.Named(sampledAspects, writes) : default);
                }
                else if (imageBinding.ShaderWrite && imageBinding.ForceGeneral && !imageBinding.IsTarget && !image.Description.IsDepth)
                {
                    TransitionImage(image, ImageAccessState.GuestStorageAccess, null, command, guest: true);
                }
                else if ((imageBinding.ForceGeneral || imageBinding.IsTarget) && !image.Description.IsDepth)
                {
                    var storageAccess = imageBinding.ShaderWrite ? AccessFlags.ShaderWriteBit : 0;
                    TransitionImage(image,
                        AccessFlags.ShaderReadBit | storageAccess | AccessFlags.ColorAttachmentReadBit | AccessFlags.ColorAttachmentWriteBit,
                        null,
                        command);
                }
                else if (storage)
                {
                    TransitionImage(image, ImageAccessState.GuestStorageAccess, range, command, guest: true);
                }
                else
                {
                    TransitionImage(image, AccessFlags.ShaderReadBit, range, command);
                }
            }
        }

        private static bool ViewsOverlap(in ImageViewDescription sampled, in ImageViewDescription attachment) =>
            (ulong)sampled.BaseLevel < (ulong)attachment.BaseLevel + attachment.LevelCount &&
            (ulong)attachment.BaseLevel < (ulong)sampled.BaseLevel + sampled.LevelCount &&
            (ulong)sampled.BaseLayer < (ulong)attachment.BaseLayer + attachment.LayerCount &&
            (ulong)attachment.BaseLayer < (ulong)sampled.BaseLayer + sampled.LayerCount;

        // Clears the depth view with a transfer so the draw can sample the cleared image.
        // A DCC fast clear stays pending until the surface binds as a color target. A shader that
        // samples or writes the surface first must see the cleared contents, and the later bind must
        // not clear over its writes: Astro Bot's save-slot cards were drawn by compute into a
        // fast-cleared target, then wiped black by the deferred clear. The register clear color is
        // known only when the surface is a target.
        private void RecordSampledColorMetadataClears(TextureResource[] bindings)
        {
            const byte DccClearToZero = 0x00;
            foreach (var binding in bindings)
            {
                if (binding.IsHostMovie || binding.CachedImage is not { } image || image.Description.Metadata.Kind != MetadataKind.Dcc ||
                    image.Description.Metadata.Range.Size != 0 || image.Description.Metadata.NativeColorClear)
                {
                    continue;
                }

                var metadataAddress = image.Description.Metadata.Range.Address;
                var sliceSize = image.Description.DccSliceSize;
                var fixedClearSupported = ImageRequestBuilders.SupportsDccFixedClear(image.Description.PixelFormat);
                var view = binding.Request.View;
                for (var layer = view.BaseLayer; layer < view.BaseLayer + view.LayerCount; layer++)
                {
                    if (ImageClearTrace.Enabled) _imageCache.TraceVolumeClear("before-sampled-decision", binding.Request, image, $"layer={layer}");
                    // Every fixed clear code carries its own colour; only the register code (0x20) needs
                    // the CB clear word, which is known when the surface binds as a target. A target
                    // fast-cleared to (0,0,0,1) and only sampled must still read that clear, not stale zeros.
                    var clearValue = default(ClearColorValue);
                    var tracked = _imageCache.IsMetadataCleared(metadataAddress, layer, out var metadataValue) &&
                        TryDecodeDccClear((byte)metadataValue, false, (byte)metadataValue == DccClearToZero || fixedClearSupported, default, out clearValue);
                    ulong guestSlice = 0;
                    if (!tracked &&
                        (sliceSize == 0 || !_imageCache.TryReadGuestDccClear(metadataAddress, sliceSize, layer, out guestSlice, out var code) ||
                         !TryDecodeDccClear(code, false, fixedClearSupported, default, out clearValue)))
                    {
                        if (ImageClearTrace.Enabled) _imageCache.TraceVolumeClear("sampled-skip", binding.Request, image, $"layer={layer}");
                        continue;
                    }

                    if (_worker)
                    {
                        throw Serial("sampled dcc clear");
                    }

                    EndRendering();
                    var command = BeginBatchedGuestCommands();
                    var range = new SubresourceRange(0, 1, layer, 1);
                    TransitionImage(image, AccessFlags.TransferWriteBit, range, command);
                    var vkRange = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, layer, 1);
                    using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
                    {
                        _vk.CmdClearColorImage(command, image.Backing.Handle, ImageLayout.General, &clearValue, 1, &vkRange);
                    }

                    if (ImageClearTrace.Enabled) _imageCache.TraceVolumeClear("sampled-clear-recorded", binding.Request, image,
                        $"layer={layer} tracked={tracked} rgbaBits={clearValue.Uint32_0:X8},{clearValue.Uint32_1:X8},{clearValue.Uint32_2:X8},{clearValue.Uint32_3:X8} scope=whole-mip-for-volume");
                    if (!tracked)
                    {
                        _bufferCache.FillDccMetadata(guestSlice, sliceSize, uint.MaxValue);
                        if (ImageClearTrace.Enabled) _imageCache.TraceVolumeClear("sampled-consumed", binding.Request, image, $"address=0x{guestSlice:X} size=0x{sliceSize:X}");
                        if (RenderTrace.Enabled && RenderTrace.MetadataClear())
                        {
                            RenderTrace.Write(
                                $"Materialized a guest DCC clear on a sampled image: metadata=0x{metadataAddress:X16} layer={layer} " +
                                $"slice=0x{sliceSize:X} format={image.Description.PixelFormat}");
                        }

                        continue;
                    }

                    if (!_imageCache.SetMetadataSlice(metadataAddress, layer, false))
                    {
                        throw SubmissionScheduler.Fatal($"The DCC clear state could not be consumed: metadata=0x{metadataAddress:X16} layer={layer}.");
                    }

                    ConsumeGuestDccClears(image.Description, layer, 1);
                    if (ImageClearTrace.Enabled) _imageCache.TraceVolumeClear("sampled-tracked-consumed", binding.Request, image, $"layer={layer}");
                }
            }
        }

        private void RecordSampledDepthClear(CachedImage image, in ImageViewDescription view, Format format)
        {
            var aspects = (_boundDepthLoadState.DepthClearEnabled ? ImageAspectFlags.DepthBit : 0) |
                (_boundDepthLoadState.StencilClearEnabled ? ImageAspectFlags.StencilBit : 0);
            aspects &= ViewFormatRules.DepthAspects(format);
            if (aspects == 0)
            {
                return;
            }

            EndRendering();
            var command = BeginBatchedGuestCommands();
            var range = new SubresourceRange(view.BaseLevel, view.LevelCount, view.BaseLayer, view.LayerCount);
            TransitionImage(image, AccessFlags.TransferWriteBit, range, command);
            var vkRange = new ImageSubresourceRange(aspects, view.BaseLevel, view.LevelCount, view.BaseLayer, view.LayerCount);
            var value = new ClearDepthStencilValue(_boundDepthLoadState.DepthClearValue, _boundDepthLoadState.StencilClearValue);
            using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
            {
                _vk.CmdClearDepthStencilImage(command, image.Backing.Handle, ImageLayout.General, &value, 1, &vkRange);
            }
        }

        // The dynamic state the last guest draw set, and where it holds: the command buffer and its
        // tick (a new command buffer starts without state), and no other graphics pipeline since.
        private DynamicDrawState _lastDynamicState;
        private CommandBuffer _lastDynamicStateBuffer;
        private long _lastDynamicStateTick;
        private long _lastDynamicStateEpoch = -1;

        public void SetDynamicState(in DynamicDrawState state)
        {
            SetOcclusionCounting(state.DepthCountControl);
            using var profileScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.DrawDynamicStateRecording);
            var command = BeginBatchedGuestStateCommands();
            if (_gpuCommandProfile is not null)
            {
                _profileMeshDrawState = new(0, 0, state.ViewportWidth, state.ViewportHeight,
                    (uint)(state.Scissor.Right - state.Scissor.Left), (uint)(state.Scissor.Bottom - state.Scissor.Top),
                    state.DepthTestEnabled, state.DepthWriteEnabled);
            }
            // Every guest pipeline keeps these states dynamic, so they persist across its binds;
            // only what changed since the last draw in this command buffer is set again.
            var known = command.Handle == _lastDynamicStateBuffer.Handle && CurrentRecording().Generation == _lastDynamicStateTick &&
                GraphicsDynamicStateEpoch.Value == _lastDynamicStateEpoch;
            EmitDynamicState(command, in state, in _lastDynamicState, known);
            _lastDynamicState = state;
            _lastDynamicStateBuffer = command;
            _lastDynamicStateTick = CurrentRecording().Generation;
            _lastDynamicStateEpoch = GraphicsDynamicStateEpoch.Value;
        }

        private void EmitDynamicState(CommandBuffer command, in DynamicDrawState state, in DynamicDrawState last, bool known)
        {
            if (!known || state.ViewportX != last.ViewportX || state.ViewportY != last.ViewportY ||
                state.ViewportWidth != last.ViewportWidth || state.ViewportHeight != last.ViewportHeight ||
                state.ViewportMinDepth != last.ViewportMinDepth || state.ViewportMaxDepth != last.ViewportMaxDepth)
            {
                var viewport = new Viewport(state.ViewportX, state.ViewportY, state.ViewportWidth, state.ViewportHeight, state.ViewportMinDepth, state.ViewportMaxDepth);
                using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
                {
                    _vk.CmdSetViewport(command, 0, 1, &viewport);
                }
            }

            if (_presenter._supportsGuestDepthClamp && (!known || state.DepthClampMin != last.DepthClampMin || state.DepthClampMax != last.DepthClampMax))
            {
                var range = new DepthClampRangeEXT(state.DepthClampMin, state.DepthClampMax);
                using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
                {
                    _presenter._depthClampControlApi!.CmdSetDepthClampRange(command, DepthClampModeEXT.UserDefinedRangeExt, &range);
                }
            }

            if (!known || state.Scissor != last.Scissor)
            {
                var scissor = new Rect2D(
                    new Offset2D(state.Scissor.Left, state.Scissor.Top),
                    new Extent2D((uint)(state.Scissor.Right - state.Scissor.Left), (uint)(state.Scissor.Bottom - state.Scissor.Top)));
                using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
                {
                    _vk.CmdSetScissor(command, 0, 1, &scissor);
                }
            }

            if (!known || state.LineWidth != last.LineWidth)
            {
                using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
                {
                    _vk.CmdSetLineWidth(command, state.LineWidth);
                }
            }

            if (!known || state.BlendRed != last.BlendRed || state.BlendGreen != last.BlendGreen ||
                state.BlendBlue != last.BlendBlue || state.BlendAlpha != last.BlendAlpha)
            {
                var blendConstants = stackalloc float[4] { state.BlendRed, state.BlendGreen, state.BlendBlue, state.BlendAlpha };
                using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
                {
                    _vk.CmdSetBlendConstants(command, blendConstants);
                }
            }

            if (!known || state.DepthTestEnabled != last.DepthTestEnabled)
            {
                using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
                {
                    _vk.CmdSetDepthTestEnable(command, state.DepthTestEnabled);
                }
            }

            if (!known || state.DepthWriteEnabled != last.DepthWriteEnabled)
            {
                using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
                {
                    _vk.CmdSetDepthWriteEnable(command, state.DepthWriteEnabled);
                }
            }

            if (!known || state.DepthCompare != last.DepthCompare)
            {
                using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
                {
                    _vk.CmdSetDepthCompareOp(command, state.DepthCompare);
                }
            }

            if (!known || state.DepthBiasEnabled != last.DepthBiasEnabled)
            {
                using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
                {
                    _vk.CmdSetDepthBiasEnable(command, state.DepthBiasEnabled);
                }
            }

            // The factors only matter while the bias is on; they are set when it turns on or changes.
            if (state.DepthBiasEnabled && (!known || !last.DepthBiasEnabled ||
                state.DepthBiasConstantFactor != last.DepthBiasConstantFactor || state.DepthBiasClamp != last.DepthBiasClamp ||
                state.DepthBiasSlopeFactor != last.DepthBiasSlopeFactor))
            {
                using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
                {
                    _vk.CmdSetDepthBias(command, state.DepthBiasConstantFactor, _presenter._supportsDepthBiasClamp ? state.DepthBiasClamp : 0f, state.DepthBiasSlopeFactor);
                }
            }

            if (state.StencilTestEnabled && (!known || !last.StencilTestEnabled ||
                state.FrontStencil != last.FrontStencil || state.BackStencil != last.BackStencil))
            {
                using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
                {
                    _vk.CmdSetStencilCompareMask(command, StencilFaceFlags.FaceFrontBit, state.FrontStencil.CompareMask);
                }
                using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
                {
                    _vk.CmdSetStencilCompareMask(command, StencilFaceFlags.FaceBackBit, state.BackStencil.CompareMask);
                }
                using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
                {
                    _vk.CmdSetStencilWriteMask(command, StencilFaceFlags.FaceFrontBit, state.FrontStencil.WriteMask);
                }
                using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
                {
                    _vk.CmdSetStencilWriteMask(command, StencilFaceFlags.FaceBackBit, state.BackStencil.WriteMask);
                }
                using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
                {
                    _vk.CmdSetStencilReference(command, StencilFaceFlags.FaceFrontBit, state.FrontStencil.Reference);
                }
                using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
                {
                    _vk.CmdSetStencilReference(command, StencilFaceFlags.FaceBackBit, state.BackStencil.Reference);
                }
            }

            // Pipelines built from libraries keep the stencil test, the stencil operations and the depth bounds test dynamic.
            if (!known || state.StencilTestEnabled != last.StencilTestEnabled)
            {
                using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
                {
                    _vk.CmdSetStencilTestEnable(command, state.StencilTestEnabled);
                }
            }

            if (!known || state.FrontStencilOperations != last.FrontStencilOperations)
            {
                var front = state.FrontStencilOperations;
                using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
                {
                    _vk.CmdSetStencilOp(command, StencilFaceFlags.FaceFrontBit, front.FailOperation, front.PassOperation, front.DepthFailOperation, front.Compare);
                }
            }

            if (!known || state.BackStencilOperations != last.BackStencilOperations)
            {
                var back = state.BackStencilOperations;
                using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
                {
                    _vk.CmdSetStencilOp(command, StencilFaceFlags.FaceBackBit, back.FailOperation, back.PassOperation, back.DepthFailOperation, back.Compare);
                }
            }

            if (_presenter._supportsDepthBounds)
            {
                if (!known || state.DepthBoundsTestEnabled != last.DepthBoundsTestEnabled)
                {
                    using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
                    {
                        _vk.CmdSetDepthBoundsTestEnable(command, state.DepthBoundsTestEnabled);
                    }
                }

                // The bounds only matter while the test is on.
                if (state.DepthBoundsTestEnabled && (!known || !last.DepthBoundsTestEnabled ||
                    state.DepthMinBounds != last.DepthMinBounds || state.DepthMaxBounds != last.DepthMaxBounds))
                {
                    using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
                    {
                        _vk.CmdSetDepthBounds(command, Math.Clamp(state.DepthMinBounds, 0f, 1f), Math.Clamp(state.DepthMaxBounds, 0f, 1f));
                    }
                }
            }

            if (_presenter._colorWriteEnableApi is { } colorWriteEnable && state.ColorWriteCount != 0)
            {
                var enables = stackalloc Bool32[RenderingState.ColorAttachmentCapacity];
                for (var index = 0; index < state.ColorWriteCount; index++)
                {
                    enables[index] = ((state.ColorWriteEnableMask >> index) & 1) != 0;
                }

                using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
                {
                    colorWriteEnable.CmdSetColorWriteEnable(command, state.ColorWriteCount, enables);
                }
            }
        }



        internal static BlendFactor ToVkBlendFactor(uint factor) =>
            factor switch
            {
                0 => BlendFactor.Zero,
                1 => BlendFactor.One,
                2 => BlendFactor.SrcColor,
                3 => BlendFactor.OneMinusSrcColor,
                4 => BlendFactor.SrcAlpha,
                5 => BlendFactor.OneMinusSrcAlpha,
                6 => BlendFactor.DstAlpha,
                7 => BlendFactor.OneMinusDstAlpha,
                8 => BlendFactor.DstColor,
                9 => BlendFactor.OneMinusDstColor,
                10 => BlendFactor.SrcAlphaSaturate,
                13 => BlendFactor.ConstantColor,
                14 => BlendFactor.OneMinusConstantColor,
                15 => BlendFactor.Src1Color,
                16 => BlendFactor.OneMinusSrc1Color,
                17 => BlendFactor.Src1Alpha,
                18 => BlendFactor.OneMinusSrc1Alpha,
                19 => BlendFactor.ConstantAlpha,
                20 => BlendFactor.OneMinusConstantAlpha,
                _ => BlendFactor.One,
            };


        internal static BlendOp ToVkBlendOp(uint function) =>
            function switch
            {
                0 => BlendOp.Add,
                1 => BlendOp.Subtract,
                2 => BlendOp.Min,
                3 => BlendOp.Max,
                4 => BlendOp.ReverseSubtract,
                _ => BlendOp.Add,
            };


        internal static ColorComponentFlags ToVkColorWriteMask(uint mask)
        {
            var flags = default(ColorComponentFlags);
            if ((mask & 1u) != 0)
            {
                flags |= ColorComponentFlags.RBit;
            }

            if ((mask & 2u) != 0)
            {
                flags |= ColorComponentFlags.GBit;
            }

            if ((mask & 4u) != 0)
            {
                flags |= ColorComponentFlags.BBit;
            }

            if ((mask & 8u) != 0)
            {
                flags |= ColorComponentFlags.ABit;
            }

            return flags;
        }

        private bool _packAfterDraw;

        // The open rendering scope's temporaries while it draws mixed color and depth sample counts through them.
        private MixedSampleColorResolver.Scope? _mixedScope;

        // Replaces the real attachments of a mixed-sample scope by multisample temporaries holding their content, recorded
        // before the scope's occlusion query begins so the copies count no samples.
        private MixedSampleColorResolver.Scope BeginMixedSamples(CommandBuffer command, in RenderingState state)
        {
            var targets = new MixedSampleTarget[state.ColorAttachmentCount];
            var count = 0;
            for (var index = 0; index < targets.Length; index++)
            {
                var attachment = state.ColorAttachments[index];
                if (!attachment.Substituted) continue;
                if (attachment.Backing is not { } real || attachment.Packed is not null)
                {
                    throw SubmissionScheduler.Fatal(
                        $"A mixed-sample scope has no plain color image to substitute: attachment={index} packed={attachment.Packed is not null}.");
                }

                targets[count++] = new MixedSampleTarget(real, attachment.Format, attachment.BackingRange, attachment.IsClear,
                    new ClearColorValue { Uint32_0 = attachment.ClearWord0, Uint32_1 = attachment.ClearWord1,
                        Uint32_2 = attachment.ClearWord2, Uint32_3 = attachment.ClearWord3 });
            }

            return _imageCache.MixedSamples.Begin(command, targets.AsSpan(0, count), state.Width, state.Height, state.Layers, state.Samples,
                allowLoadClear: true);
        }

        private bool HoldsFewerTargets(in RenderingState state) =>
            _presenter._supportsUnusedAttachments && !_packAfterDraw && _mixedScope is null &&
            SameTargets(in _renderingState, in state, fewer: true);

        public void BeginRendering(in RenderingState state)
        {
            using var profileScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.DrawRenderingSetup);
            if (_worker && _segment is { Requests.DepthClears.Count: > 0 } segment)
            {
                NoteDepthClearArea(segment.Requests, in state);
            }

            var depthUse = _hasBoundDepth
                ? new DepthTargetUse(_boundDepthLoadState.AttachmentWriteAspects(_boundDepth.Target.Target.Format), _boundDepthLoadState.StencilTestEnabled)
                : default;
            // A recipe inherits the draw's attachments even when the open scope has more.
            if (_directCapturing is { } recipe)
            {
                recipe.Rendering = WithoutClears(in state, keepWords: true);
                recipe.Targets = DirectId(_directTargetIds, WithoutClears(in state, keepWords: false));
            }

            if (_renderingActive && (_renderingState == state || HoldsFewerTargets(in state)))
            {
                _scopeDepthUse = _scopeDepthUse.With(depthUse);
                _renderingWritesMemory |= _nextDrawWritesMemory;
                _nextDrawWritesMemory = false;
                KeepCommittedTextureSets();
                return;
            }

            EndRendering();
            // A scope whose first draw writes memory never defers a guest flush: a flush inside it ends the scope
            // and orders all preceding draws. After the segment entry barrier it needs no speculative barrier.
            if (DeferGlobalBarriers && BatchBarriers &&
                !(_writerScopes && _nextDrawWritesMemory && _workerBuffer!.CanOmitScopeRequest))
            {
                // A guest cache flush inside this scope may be deferred to its end; this keeps
                // everything recorded before the scope ordered before its draws either way.
                RequestGuestMemoryBarrier(GlobalMemoryBarrier);
            }

            var command = BeginImageCommands();
            _commandBuffer = command;
            if (DeferGlobalBarriers && !BatchBarriers)
            {
                _presenter.RecordGlobalBarrier(command);
            }

            _renderingWritesMemory = _nextDrawWritesMemory;
            _nextDrawWritesMemory = false;
            var colors = stackalloc RenderingAttachmentInfo[RenderingState.ColorAttachmentCapacity];
            var mixed = state.SubstitutedColorSamples != 0 ? BeginMixedSamples(command, in state) : null;
            var temporaryIndex = 0;
            for (var index = 0; index < state.ColorAttachmentCount; index++)
            {
                var attachment = state.ColorAttachments[index];
                if (attachment.Packed is { } packed)
                {
                    _imageCache.PackedColors.Prepare(command, packed, state.Width, state.Height, state.Layers, attachment.IsClear);
                    _packAfterDraw = true;
                    ReportPackedStorageAlias(packed);
                }
                var temporary = attachment.Substituted ? mixed!.Items[temporaryIndex++] : null;
                colors[index] = new RenderingAttachmentInfo
                {
                    SType = StructureType.RenderingAttachmentInfo,
                    ImageView = temporary?.Attachment ?? attachment.View,
                    ImageLayout = ImageLayout.General,
                    LoadOp = (temporary?.ClearOnLoad ?? attachment.IsClear) ? AttachmentLoadOp.Clear : AttachmentLoadOp.Load,
                    StoreOp = AttachmentStoreOp.Store,
                    ClearValue = new ClearValue
                    {
                        Color = new ClearColorValue
                        {
                            Uint32_0 = attachment.ClearWord0,
                            Uint32_1 = attachment.ClearWord1,
                            Uint32_2 = attachment.ClearWord2,
                            Uint32_3 = attachment.ClearWord3,
                        },
                    },
                };
            }

            var depthStencil = state.DepthStencilAttachment;
            var depthClear = depthStencil.DepthClear;
            var stencilClear = depthStencil.StencilClear;
            if (_depthClearRecordedSeparately)
            {
                depthClear = false;
                stencilClear = false;
            }

            var depth = new RenderingAttachmentInfo
            {
                SType = StructureType.RenderingAttachmentInfo,
                ImageView = depthStencil.View,
                ImageLayout = ImageLayout.General,
                LoadOp = depthClear ? AttachmentLoadOp.Clear : AttachmentLoadOp.Load,
                StoreOp = AttachmentStoreOp.Store,
                ClearValue = new ClearValue { DepthStencil = new ClearDepthStencilValue(BitConverter.UInt32BitsToSingle(depthStencil.ClearWord0), 0) },
            };
            var stencil = new RenderingAttachmentInfo
            {
                SType = StructureType.RenderingAttachmentInfo,
                ImageView = depthStencil.View,
                ImageLayout = ImageLayout.General,
                LoadOp = stencilClear ? AttachmentLoadOp.Clear : AttachmentLoadOp.Load,
                StoreOp = AttachmentStoreOp.Store,
                ClearValue = new ClearValue { DepthStencil = new ClearDepthStencilValue(0f, depthStencil.ClearWord1) },
            };
            var rendering = new RenderingInfo
            {
                SType = StructureType.RenderingInfo,
                Flags = _worker ? 0 : _presenter.ScopeContents,
                RenderArea = new Rect2D(new Offset2D(0, 0), new Extent2D(state.Width, state.Height)),
                LayerCount = state.Layers,
                ColorAttachmentCount = state.ColorAttachmentCount,
                PColorAttachments = colors,
                PDepthAttachment = depthStencil.HasDepth ? &depth : null,
                PStencilAttachment = depthStencil.HasStencil ? &stencil : null,
            };
            if (_occlusionCounting && _worker)
                PrepareWorkerQueries(command);
            else if (_occlusionCounting)
                _presenter._occlusionQueries?.PrepareScope(command, _scheduler.CurrentTick);
            using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
            {
                _vk.CmdBeginRendering(command, &rendering);
            }
            _renderingScopesBegun++;

            _keptTextureSets[0] = null;
            _keptTextureSets[1] = null;
            if (GpuSyncProfile.Enabled)
            {
                GpuSyncProfile.CountRenderingScope();
            }

            _renderingActive = true;
            _renderingState = state;
            _scopeDepthUse = depthUse;
            _mixedScope = mixed;
            KeepCommittedTextureSets();
        }

        private void KeepCommittedTextureSets()
        {
            _keptTextureSets[0] = _committedTextureSets[0];
            _keptTextureSets[1] = _committedTextureSets[1];
            _committedTextureSets[0] = null;
            _committedTextureSets[1] = null;
            _keptTextureScope = DrawScope;
        }

        public void EndRendering()
        {
            if (!_renderingActive)
            {
                return;
            }

            _renderingActive = false;
            var completed = _renderingState;
            _renderingState = default;
            var command = new CommandBuffer(CurrentRecording().RenderingHandle);
            EndWorkerQuery(command);
            if (!_worker)
            {
                _presenter._occlusionQueries?.End(command);
            }

            using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
            {
                _vk.CmdEndRendering(command);
            }

            // A mixed-sample scope rendered into multisample temporaries: the pixels its draws covered reach the real images here,
            // before anything else reads or writes them (every reader ends the scope first, as for a packed target below).
            if (_mixedScope is { } mixedScope)
            {
                _mixedScope = null;
                _imageCache.MixedSamples.End(command, mixedScope);
            }

            // A packed color target renders into its proxy for the whole scope, and the scope's draws reach the title image
            // here, in one pack per attachment. Draws inside one scope therefore blend at the proxy's precision (RGBA8 for the
            // 4- and 5-bit formats); the packed precision is committed only when the scope ends, not after each draw. Every reader of the title ends the scope first: transfers, tiling, compute
            // and clears through the scheduler, and a draw's own bindings through EndPackedScopeBeforeReading.
            if (_packAfterDraw)
            {
                _packAfterDraw = false;
                for (var i = 0; i < completed.ColorAttachmentCount; i++)
                    if (completed.ColorAttachments[i].Packed is { } packed)
                        _imageCache.PackedColors.Convert(command, packed, completed.Width, completed.Height, completed.Layers,
                            pack: true, preserveEncoding: !completed.ColorAttachments[i].IsClear);
            }

            if (_barriersAfterRendering.Count != 0)
            {
                if (GpuSyncProfile.Enabled)
                {
                    BarrierTally.ScopeEnds.Increment();
                    BarrierTally.ScopeEndCalls.Increment();
                    BarrierTally.ScopeEndImages.Add(_barriersAfterRendering.Count);
                }

                fixed (ImageMemoryBarrier2* pointer = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_barriersAfterRendering))
                {
                    VulkanSynchronization.PipelineBarrier(_vk,
                        command, _afterRenderingSourceStages, _afterRenderingDestinationStages, DependencyFlags.ByRegionBit,
                        0, null, 0, null, (uint)_barriersAfterRendering.Count, pointer, BarrierSource.ScopeEnd);
                }

                _barriersAfterRendering.Clear();
                _afterRenderingSourceStages = 0;
                _afterRenderingDestinationStages = 0;
            }

            if (_renderingWritesMemory) _chain.NoteUnknownStore();
            if (_globalBarrierAfterRendering || _renderingWritesMemory)
            {
                _globalBarrierAfterRendering = false;
                if (BatchBarriers)
                {
                    RequestGuestMemoryBarrier(GlobalMemoryBarrier);
                }
                else
                {
                    _presenter.RecordGlobalBarrier(command);
                }
            }

            _renderingWritesMemory = false;
        }

        internal void EndRendering(ScopeBreak reason)
        {
            if (_renderingActive)
            {
                BarrierTally.CountScopeBreak(reason);
            }

            EndRendering();
        }

        void IRenderHost.EndRendering(ScopeBreak reason) => EndRendering(reason);

        void IRenderHost.PrepareMemoryWritingDraw()
        {
            // The store must not move ahead of a cache flush deferred inside this scope.
            if (_globalBarrierAfterRendering)
            {
                EndRendering(ScopeBreak.DeferredFlush);
            }

            _nextDrawWritesMemory = true;
            NoteShaderMayWriteMappedMemory();
        }

        private void NoteShaderMayWriteMappedMemory()
        {
            if (_bufferCache.HasMappedBuffers)
            {
                CurrentRecording().NoteMappedMemoryWrite();
            }
        }

        public void BindPipeline(PipelineBindPoint bindPoint, in PipelineHandle pipeline)
        {
            var entry = RequirePipelineEntry(in pipeline);
            var command = BeginBatchedGuestStateCommands();
            if (bindPoint == PipelineBindPoint.Graphics)
            {
                _boundGraphicsPipeline = entry;
                if (!entry.RectangleList)
                {
                    BindPipelineShadowed(command, bindPoint, entry.Pipeline);
                }

                return;
            }

            BindPipelineShadowed(command, bindPoint, entry.Pipeline);
            _profileComputePipeline = entry.Id;
            _profileComputeHash = entry.ProfileComputeHash;
        }

        private void CountDraw()
        {
            if (!_worker && _preparation is { } prepared && prepared.BindTick != _scheduler.CurrentTick)
            {
                foreach (var (buffer, address, size, reportsPages) in prepared.WritableBuffers)
                    _bufferCache.NoteShaderWriteAfterSubmit(buffer, address, size, reportsPages);
                prepared.BindTick = _scheduler.CurrentTick;
            }

            if (_preparation is { } preparation)
            {
                preparation.CommandsRecorded = true;
                if (preparation.WritesDeviceAddresses)
                {
                    if (_worker) Requests.WritesDeviceAddresses = true;
                    else _bufferCache.NoteDeviceAddressWriter();
                }
            }
            _perfDrawCount.Increment();
            PerfOverlay.RecordDraw();
            if (_worker)
            {
                _sliceDrawCount++;
                return;
            }

            if (_presenter._batchDrawCount++ == 0)
            {
                _presenter._batchOpenedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            }
        }

        // Existing strip compatibility path when native rectangle fill cannot be used.
        private static bool IsSingleRectangle(uint vertexCount) => vertexCount is 1 or 3 or 4;

        private void BindRectangleListVariant(RenderPipelineEntry entry, bool strip, CommandBuffer command)
        {
            Pipeline variant;
            lock (entry)
            {
                ref var slot = ref strip ? ref entry.StripVariant : ref entry.ListVariant;
                if (slot.Handle == 0)
                {
                    // The draw waits for this compile as it waits for an asynchronous one.
                    using var stall = HostCompileStall.Shared.Begin();
                    slot = _presenter.CreateRenderPipeline(entry.Description!, strip ? PrimitiveTopology.TriangleStrip : PrimitiveTopology.TriangleList,
                        entry.Layout, libraries: entry);
                }

                variant = slot;
            }

            BindPipelineShadowed(command, PipelineBindPoint.Graphics, variant);
        }

        private void BindNativeRectangleList(RenderPipelineEntry entry, CommandBuffer command)
        {
            Pipeline variant;
            lock (entry)
            {
                if (entry.RectangleVariant.Handle == 0)
                {
                    // The draw waits for this compile as it waits for an asynchronous one.
                    using var stall = HostCompileStall.Shared.Begin();
                    entry.RectangleVariant = _presenter.CreateNativeRectanglePipeline(entry);
                }

                variant = entry.RectangleVariant;
            }

            BindPipelineShadowed(command, PipelineBindPoint.Graphics, variant);
        }

        // Rectangle assembly consumes groups of three and discards incomplete trailing groups.
        private bool CanDrawNativeRectangles => _presenter._supportsFillRectangle || _presenter._supportsRectangleGeometry;

        public void Draw(uint vertexCount, uint instanceCount, uint firstVertex, uint firstInstance)
        {
            using var profileScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.DrawRecording);
            var command = BeginBatchedGuestCommands();
            var count = vertexCount;
            if (_boundGraphicsPipeline is { RectangleList: true } entry)
            {
                if (CanDrawNativeRectangles)
                {
                    BindNativeRectangleList(entry, command);
                }
                else
                {
                    var strip = IsSingleRectangle(vertexCount);
                    BindRectangleListVariant(entry, strip, command);
                    if (strip)
                    {
                        count = SingleRectangleVertexCount;
                    }
                }
            }

            _gpuCommandProfile?.WriteMarker(command, VulkanCommandProfile.IntervalKind.Preparation);
            using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
            {
                MarkGraphicsCheckpoint(command, GpuHangReport.RecordKind.Draw);
                CountSamples(command);
                _vk.CmdDraw(command, count, instanceCount, firstVertex, firstInstance);
            }
            TraceOcclusionDraw();
            _gpuCommandProfile?.WriteMarker(command, VulkanCommandProfile.IntervalKind.Draw,
                _boundGraphicsPipeline?.Id ?? 0, count, instanceCount);
            CountDraw();
        }

        void IRenderHost.InsertDrawTraceMarker(string label)
        {
            var command = BeginBatchedGuestCommands();
            _presenter.InsertDebugLabel(command, label);
        }

        void IRenderHost.DrawIndexed(uint indexCount, uint instanceCount, uint firstIndex, int vertexOffset, uint firstInstance)
        {
            using var profileScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.DrawRecording);
            var command = BeginBatchedGuestCommands();
            if (_boundGraphicsPipeline is { RectangleList: true } entry)
            {
                if (CanDrawNativeRectangles)
                {
                    BindNativeRectangleList(entry, command);
                }
                else
                {
                    BindRectangleListVariant(entry, strip: false, command);
                }
            }

            _gpuCommandProfile?.WriteMarker(command, VulkanCommandProfile.IntervalKind.Preparation);
            using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
            {
                MarkGraphicsCheckpoint(command, GpuHangReport.RecordKind.DrawIndexed);
                CountSamples(command);
                _vk.CmdDrawIndexed(command, indexCount, instanceCount, firstIndex, vertexOffset, firstInstance);
            }
            TraceOcclusionDraw(indexCount);
            _gpuCommandProfile?.WriteMarker(command, VulkanCommandProfile.IntervalKind.DrawIndexed,
                _boundGraphicsPipeline?.Id ?? 0, indexCount, instanceCount);
            CountDraw();
        }

        bool IRenderHost.CanShareIndexedBindings(IPreparedBindings stage, ReadOnlySpan<ColorTargetState> colors, in DepthAttachmentState depth)
        {
            if (_preparation is { HasWorkingImages: true } || _preparation?.FeedbackSnapshots is not null || _snapshotPixelHash != 0)
                return false;
            var textures = ((PreparedStageBindings)stage).Textures;
            // A packed attachment's draws reach its title only when the scope ends: a run that reads its bytes shares no bindings.
            if (ReadsPackedAttachment(textures))
                return false;
            foreach (var texture in textures)
            {
                if (texture.IsHostMovie || texture.IsFeedbackSnapshot || texture.IsStorage) return false;
                if (depth.HasTarget && texture.ImageIdentifier == depth.Image) return false;
                foreach (ref readonly var color in colors)
                    if (texture.ImageIdentifier == color.Image) return false;
            }
            return true;
        }

        void IRenderHost.DrawIndexedIndirect(BufferBinding arguments)
        {
            using var profileScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.DrawRecording);
            var command = BeginBatchedGuestCommands();
            if (_boundGraphicsPipeline is { RectangleList: true } entry)
            {
                if (CanDrawNativeRectangles)
                {
                    BindNativeRectangleList(entry, command);
                }
                else
                {
                    BindRectangleListVariant(entry, strip: false, command);
                }
            }

            _gpuCommandProfile?.WriteMarker(command, VulkanCommandProfile.IntervalKind.Preparation);
            using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
            {
                MarkGraphicsCheckpoint(command, GpuHangReport.RecordKind.DrawIndexedIndirect);
                CountSamples(command);
                _vk.CmdDrawIndexedIndirect(command, new VkBuffer(arguments.Handle), arguments.Offset, 1, 20);
            }
            TraceOcclusionDraw();
            _gpuCommandProfile?.WriteMarker(command, VulkanCommandProfile.IntervalKind.DrawIndexed,
                _boundGraphicsPipeline?.Id ?? 0, 0, 0);
            CountDraw();
        }

        void IRenderHost.DrawIndirect(BufferBinding arguments)
        {
            using var profileScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.DrawRecording);
            var command = BeginBatchedGuestCommands();
            if (_boundGraphicsPipeline is { RectangleList: true } entry)
            {
                if (CanDrawNativeRectangles)
                {
                    BindNativeRectangleList(entry, command);
                }
                else
                {
                    BindRectangleListVariant(entry, strip: false, command);
                }
            }

            _gpuCommandProfile?.WriteMarker(command, VulkanCommandProfile.IntervalKind.Preparation);
            using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
            {
                MarkGraphicsCheckpoint(command, GpuHangReport.RecordKind.DrawIndirect);
                CountSamples(command);
                _vk.CmdDrawIndirect(command, new VkBuffer(arguments.Handle), arguments.Offset, 1, 16);
            }
            TraceOcclusionDraw();
            _gpuCommandProfile?.WriteMarker(command, VulkanCommandProfile.IntervalKind.Draw,
                _boundGraphicsPipeline?.Id ?? 0, 0, 0);
            CountDraw();
        }

        void IRenderHost.DrawMeshTasks(uint groupCountX, uint groupCountY, uint groupCountZ)
        {
            if (_presenter._cmdDrawMeshTasks is null)
            {
                throw SubmissionScheduler.Fatal("The Vulkan device has no mesh shader draw command.");
            }

            using var profileScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.DrawRecording);
            var command = BeginBatchedGuestCommands();
            _gpuCommandProfile?.WriteMarker(command, VulkanCommandProfile.IntervalKind.Preparation);
            MarkGraphicsCheckpoint(command, GpuHangReport.RecordKind.MeshDraw);
            CountSamples(command);
            _presenter._cmdDrawMeshTasks(command, groupCountX, groupCountY, groupCountZ);
            TraceOcclusionDraw();
            if (MeshDrawTrace.Active) MeshDrawTrace.RecordedCommand((ulong)command.Handle);
            _gpuCommandProfile?.WriteMarker(command, VulkanCommandProfile.IntervalKind.MeshDraw,
                _boundGraphicsPipeline?.Id ?? 0, groupCountX, groupCountY, groupCountZ,
                _profileMeshDrawState with { Width = _renderingState.Width, Height = _renderingState.Height });
            CountDraw();
        }

        public void Dispatch(uint groupsX, uint groupsY, uint groupsZ)
        {
            using var profileScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.DrawRecording);
            var command = BeginBatchedGuestCommands();
            _gpuCommandProfile?.WriteMarker(command, VulkanCommandProfile.IntervalKind.Preparation);
            using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
            {
                MarkComputeCheckpoint(command, GpuHangReport.RecordKind.Dispatch);
                _vk.CmdDispatch(command, groupsX, groupsY, groupsZ);
            }
            CompletePendingImageRows();
            _gpuCommandProfile?.WriteMarker(command, VulkanCommandProfile.IntervalKind.Dispatch,
                _profileComputePipeline, groupsX, groupsY, groupsZ);
            CountDraw();
            NoteShaderMayWriteMappedMemory();
        }

        // Growing the buffer happens on the render thread; a worker records with a buffer that already holds the slots. One
        // binding holds at most maxStorageBufferRange bytes (LocalDataShareSpill.Capacity).
        public uint LocalDataShareSpillCapacity => ShaderCompiler.LocalDataShareSpill.Capacity(_deviceInfo.MaxStorageBufferRange);

        public uint ReserveLocalDataShareSpill(ulong groups)
        {
            var slots = ShaderCompiler.LocalDataShareSpill.Slots(groups, LocalDataShareSpillCapacity);
            if (_bufferCache.HasLocalDataShareSpill(slots))
            {
                return slots;
            }

            if (_worker)
            {
                throw Serial("LDS slots", resumable: true);
            }

            _bufferCache.ReserveLocalDataShareSpill(slots);
            return slots;
        }

        public (uint X, uint Y, uint Z) MaxComputeWorkGroupCount => _deviceInfo.MaxComputeWorkGroupCount;

        public void DispatchLocalDataShareSpillChunk(in ShaderCompiler.LocalDataShareSpill.Chunk chunk, bool afterPrevious)
        {
            using var profileScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.DrawRecording);
            if (afterPrevious)
            {
                RecordMemoryBarrier(PipelineStageFlags.ComputeShaderBit, PipelineStageFlags.ComputeShaderBit,
                    AccessFlags.ShaderReadBit | AccessFlags.ShaderWriteBit, AccessFlags.ShaderReadBit | AccessFlags.ShaderWriteBit);
            }

            var command = BeginBatchedGuestCommands();
            using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
            {
                MarkComputeCheckpoint(command, GpuHangReport.RecordKind.Dispatch);
                _vk.CmdDispatchBase(command, chunk.BaseX, chunk.BaseY, chunk.BaseZ, chunk.GroupsX, chunk.GroupsY, chunk.GroupsZ);
            }

            CountDraw();
            NoteShaderMayWriteMappedMemory();
        }

        internal static readonly bool BatchBarriers =
            Environment.GetEnvironmentVariable("SHARPEMU_BATCH_BARRIERS") != "0";

        internal static readonly MemoryBarrierRequest GlobalMemoryBarrier = new(
            PipelineStageFlags.AllCommandsBit,
            PipelineStageFlags.AllCommandsBit,
            AccessFlags.MemoryWriteBit,
            AccessFlags.MemoryReadBit | AccessFlags.MemoryWriteBit);

        private void RecordMemoryBarrier(PipelineStageFlags sourceStages, PipelineStageFlags destinationStages, AccessFlags sourceAccess, AccessFlags destinationAccess)
        {
            EndRendering();
            if (BatchBarriers)
            {
                RequestGuestMemoryBarrier(new MemoryBarrierRequest(sourceStages, destinationStages, sourceAccess, destinationAccess));
                return;
            }

            var command = BeginBatchedGuestCommands();
            var barrier = new MemoryBarrier2
            {
                SType = StructureType.MemoryBarrier2,
                SrcAccessMask = VulkanSynchronization.Access(sourceAccess),
                DstAccessMask = VulkanSynchronization.Access(destinationAccess),
            };
            VulkanSynchronization.PipelineBarrier(_vk,command, sourceStages, destinationStages, 0, 1, &barrier, 0, null, 0, null, BarrierSource.Requested);
        }

        // A task stage reads the automatic indirect arguments of task-launched mesh draws (MeshTaskLaunch).
        public void ShaderWriteBarrier(PipelineStageFlags sourceStages)
        {
            NoteShaderMayWriteMappedMemory();
            var request = ShaderWriteBarrierRequest(
                sourceStages, _presenter._supportsMeshShader, _presenter._supportsTaskShader, _presenter._supportsTessellation);
            RecordMemoryBarrier(request.SourceStages, request.DestinationStages, request.SourceAccess, request.DestinationAccess);
        }

        private static readonly MemoryBarrierRequest ShaderWriteHazardRequest = new(
            PipelineStageFlags.AllCommandsBit,
            PipelineStageFlags.ComputeShaderBit,
            AccessFlags.MemoryReadBit | AccessFlags.MemoryWriteBit,
            AccessFlags.ShaderReadBit | AccessFlags.ShaderWriteBit);

        public void ShaderWriteHazardBarrier()
        {
            if (!BatchBarriers)
            {
                RecordMemoryBarrier(
                    PipelineStageFlags.AllCommandsBit,
                    PipelineStageFlags.ComputeShaderBit,
                    AccessFlags.MemoryReadBit | AccessFlags.MemoryWriteBit,
                    AccessFlags.ShaderReadBit | AccessFlags.ShaderWriteBit);
                return;
            }

            EndRendering();
            RequestGuestMemoryBarrier(ShaderWriteHazardRequest);
        }

        public void ShaderAccessBarrier() =>
            RecordMemoryBarrier(
                PipelineStageFlags.ComputeShaderBit,
                PipelineStageFlags.AllCommandsBit,
                AccessFlags.ShaderReadBit | AccessFlags.ShaderWriteBit,
                AccessFlags.MemoryReadBit | AccessFlags.MemoryWriteBit);

        private static readonly MemoryBarrierRequest ShaderAccessRequest = new(
            PipelineStageFlags.ComputeShaderBit,
            PipelineStageFlags.AllCommandsBit,
            AccessFlags.ShaderReadBit | AccessFlags.ShaderWriteBit,
            AccessFlags.MemoryReadBit | AccessFlags.MemoryWriteBit);

        public bool TryDeferShaderAccessBarrier()
        {
            EndRendering();
            if (!BatchBarriers)
            {
                ShaderAccessBarrier();
                return false;
            }

            var recording = CurrentRecording();
            if (!_worker)
            {
                _presenter.OpenGuestBatch();
            }

            _scheduler.MemoryBarrierRecorder ??= _presenter.RecordRequestedMemoryBarrier;
            recording.DeferMemoryBarrier(ShaderAccessRequest);
            return true;
        }

        public void BeginCheckedDispatch() => CurrentRecording().EnterCheckedWindow();

        public void EndCheckedDispatch() => CurrentRecording().ExitCheckedWindow();

        public long DeferredBarrierPromotions => CurrentRecording().DeferredPromotions;

        // Clears the bound targets on the GPU in place of the draw; the store owns the result.
        public void ClearColorTargets(ReadOnlySpan<ColorTargetState> targets, SolidColorClear clear)
        {
            if (_worker)
            {
                throw Serial("clear color targets");
            }

            EndRendering();
            var logicalClear = stackalloc float[4] { clear.Red, clear.Green, clear.Blue, clear.Alpha };
            foreach (ref readonly var target in targets)
            {
                var attachment = new ColorAttachment
                {
                    ImageIdentifier = target.Image,
                    Request = target.Resolution.Request,
                    Resolution = target.Resolution,
                };
                AcquireColorAttachment(attachment);
                var command = BeginBatchedGuestCommands();
                var mapping = target.Resolution.ExportMapping;
                if (target.Resolution.Proxy is { } encoding) mapping = encoding.NativeToLow.Then(mapping);
                var clearValue = new ClearColorValue(
                    logicalClear[mapping.Map(0)], logicalClear[mapping.Map(1)], logicalClear[mapping.Map(2)], logicalClear[mapping.Map(3)]);
                var view = attachment.Request.View;
                var range = new SubresourceRange(view.BaseLevel, view.LevelCount, view.BaseLayer, view.LayerCount);
                TransitionImage(attachment.Image, AccessFlags.TransferWriteBit, range, command);
                var vkRange = new ImageSubresourceRange(ImageAspectFlags.ColorBit, view.BaseLevel, view.LevelCount, view.BaseLayer, view.LayerCount);
                using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
                {
                    _vk.CmdClearColorImage(command, attachment.Image.Backing.Handle, ImageLayout.General, &clearValue, 1, &vkRange);
                }
            }

            CountDraw();
            if (Presenter._traceVulkanShaderEnabled)
            {
                Presenter.TraceVulkanShader($"vk.offscreen_color_clear mrt={targets.Length} rgba=({clear.Red:0.###},{clear.Green:0.###},{clear.Blue:0.###},{clear.Alpha:0.###})");
            }
        }

        public bool TryRetainTargetlessDraw(RegisterBanks banks, GraphicsPrograms programs, in TargetlessDrawArguments arguments)
        {
            _ = programs;
            return _presenter._translation.TryRetainTargetlessDraw(banks, in arguments);
        }

        public void MarkGpuWritten(ResourceSlotIdentifier image)
        {
            if (_worker)
            {
                throw Serial("mark gpu written");
            }

            _imageCache.MarkGpuWritten(image);
        }

        public void NoteKnownGpuContents(ulong address, ReadOnlySpan<uint> words)
        {
            // A worker segment merges buffer uses from multiple dispatches. Its last writer
            // is known only on the GPU, so keep its result GPU-owned for ordinary readback.
            if (_worker) return;
            _bufferCache.NoteKnownGpuContents(address, words);
        }

        public void NoteGpuFill(ulong address, ulong size, uint value)
        {
            if (_worker) Requests.Fills.Add(address, size, value);
            else _bufferCache.NoteGpuFill(address, size, value);
        }

        public void ResolveImage(ResourceSlotIdentifier source, uint sourceMip, uint sourceLayer, ResourceSlotIdentifier destination, uint destinationMip, uint destinationLayer)
        {
            if (_worker)
            {
                throw Serial("resolve image");
            }

            EndRendering();
            var sourceImage = _imageCache.GetImage(source);
            var destinationImage = _imageCache.GetImage(destination);
            destinationImage.ResolveFrom(
                sourceImage,
                new SubresourceRange(sourceMip, 1, sourceLayer, 1),
                new SubresourceRange(destinationMip, 1, destinationLayer, 1));
            EnsureBatchedGuestCommands();
        }

        public void CopyDepthStencilImage(ResourceSlotIdentifier source, ResourceSlotIdentifier destination, in SubresourceRange range, in Extent3D extent, ImageAspectFlags aspects)
        {
            if (_worker)
            {
                throw Serial("depth copy");
            }

            EndRendering();
            _imageCache.RefreshImage(source);
            _imageCache.RefreshImage(destination);
            var sourceImage = _imageCache.GetImage(source);
            var destinationImage = _imageCache.GetImage(destination);
            destinationImage.CopyDepthStencilFrom(sourceImage, in range, in extent, aspects);
            EnsureBatchedGuestCommands();
        }

        public bool IsMetadata(ulong address) => _imageCache.IsMetadata(address);

        public bool IsWholeMetadata(ulong address, ulong size) => _imageCache.IsWholeMetadata(address, size);

        public bool IsHtileSlice(ulong address, ulong size) => _imageCache.IsHtileSlice(address, size);

        public bool ClearMetadata(ulong address, uint? word, ulong size)
        {
            if (_worker)
            {
                return _imageCache.PeekSurfaceMetadataKind(address) is null or SurfaceMetadataKind.PendingDcc or SurfaceMetadataKind.Dcc && !IsHtileSlice(address, size) ? false : throw HandBackMetadataWrite("metadata clear");
            }

            EnsureBatchedGuestCommands();
            return _imageCache.ClearMetadata(address, word, size);
        }

        public bool ClearRewrittenHtile(ulong address, ulong size)
        {
            if (_worker)
            {
                return _imageCache.PeekSurfaceMetadataKind(address) == SurfaceMetadataKind.HTile ? throw Serial("htile rewrite clear") : false;
            }

            EnsureBatchedGuestCommands();
            return _imageCache.ClearRewrittenHtile(address, size);
        }

        public bool TryClearImageFromBuffer(ulong address, ulong size, uint packedClear)
        {
            if (_worker)
            {
                return _imageCache.WouldClearImageFromBuffer(address, size, packedClear) ? throw Serial("image clear") : false;
            }

            EnsureBatchedGuestCommands();
            return _imageCache.TryClearImageFromBuffer(address, size, packedClear);
        }

        public void ClearImagesUnderFill(ulong address, ulong size, uint[] fill)
        {
            if (!_worker)
            {
                EnsureBatchedGuestCommands();
                _imageCache.ClearImagesUnderFill(address, size, fill);
            }
        }

        public void BeginBoundedWriteVerification(ulong program, ulong address, ulong size, bool dense, uint[]? fill)
        {
            if (!_worker)
            {
                _imageCache.BeginBoundedWriteVerification(program, address, size, dense, fill);
            }
        }

        public void EndBoundedWriteVerification()
        {
            if (!_worker)
            {
                _imageCache.EndBoundedWriteVerification();
            }
        }

        public bool TryAbsorbDccFill(ulong address, ulong size, uint fillValue)
        {
            if (_worker)
            {
                return _imageCache.PeekSurfaceMetadataKind(address) is null or SurfaceMetadataKind.PendingDcc or SurfaceMetadataKind.Dcc ? throw HandBackMetadataWrite("dcc fill") : false;
            }

            return _imageCache.TryAbsorbDccFill(address, size, fillValue);
        }

        public bool TryFillDccMetadata(ulong address, ulong size, uint fillValue)
        {
            if (!_imageCache.OverlapsDccMetadata(address, size) && !IsMetadataShapedFill(address, size, fillValue))
            {
                return false;
            }

            if (_worker)
            {
                throw HandBackMetadataWrite("metadata fill");
            }

            _bufferCache.FillDccMetadata(address, size, fillValue);
            return true;
        }

        private bool IsMetadataShapedFill(ulong address, ulong size, uint fillValue)
        {
            const ulong metadataBlockSize = 0x1000;
            const ulong maxMetadataFill = 0x100000;
            return address != 0 && size != 0 && size <= maxMetadataFill &&
                   address % metadataBlockSize == 0 && size % metadataBlockSize == 0 &&
                   fillValue == (fillValue & 0xFF) * 0x01010101u &&
                   !_imageCache.QueryRegion(address, size).ImageBytes;
        }

        public bool TryCopyWordsOnHost(ulong destination, ulong source, ulong sourceWords, ulong words)
        {
            if (_worker)
            {
                return _bufferCache.WouldCopyWordsOnHost(destination, source, sourceWords, words, _buffers, Requests.WritesDeviceAddresses)
                    ? throw Serial("host copy", resumable: true) : false;
            }

            return _bufferCache.TryCopyWordsOnHost(destination, source, sourceWords, words);
        }

        public bool TryPostWordCopy(ulong destination, ulong source, ulong sourceWords, ulong words) =>
            !_worker && _presenter.TryPostWordCopy(destination, source, sourceWords, words);

        public uint[]? ReadWordCopy(ulong destination, ulong source, ulong sourceWords, ulong words) =>
            _worker ? null : _presenter.ReadWordCopy(destination, source, sourceWords, words);

        public bool MirrorsDeviceCopy(ulong destination, ulong source, ulong size)
        {
            if (_presenter.HasPendingMemoryPublication(source, size))
            {
                return false;
            }

            if (_worker)
            {
                return _bufferCache.MirrorsDeviceCopy(destination, source, size, _buffers, Requests.WritesDeviceAddresses)
                    ? throw Serial("device copy", resumable: true) : false;
            }

            return _bufferCache.MirrorsDeviceCopy(destination, source, size);
        }

        public void MirrorDeviceCopy(ulong destination, ulong source, ulong size) => _bufferCache.MirrorDeviceCopy(destination, source, size);

        public void NoteGpuWordCopy(ulong destination, ulong size)
        {
            if (_worker)
                (Requests.GpuWordCopies ??= []).Add(new(destination, size));
            else if (_imageCache.MayOverlapMetadata(destination, size))
                _imageCache.NoteMetadataBytesWritten(destination, size);
        }

        public void PrepareMaskedHtileDepthClear(ulong address, ulong size)
        {
            if (_worker)
                throw Serial("masked HTile clear");

            // The shader reads the old HTile words before replacing the depth bits.
            _imageCache.PublishStaleHtiles(address, size);
        }

        public void NoteMaskedHtileDepthClear(ulong address, ulong size, float depth, bool stencil)
        {
            if (_worker)
                throw Serial("masked HTile clear");

            _imageCache.NoteMaskedHtileDepthClear(address, size, depth, stencil);
        }

        public void NoteWholeWrite(ulong address, ulong size)
        {
            if (_worker)
            {
                if (_imageCache.WouldTakeGpuImagesInsideWholeWrite(address, size))
                {
                    throw Serial("whole write");
                }

                return;
            }

            _imageCache.TakeImagesInsideWholeWrite(address, size);
        }
    }
}
