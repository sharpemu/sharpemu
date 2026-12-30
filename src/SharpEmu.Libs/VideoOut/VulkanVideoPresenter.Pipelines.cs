// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.Libs.VideoOut;

using System.Diagnostics;
using System.Collections.Concurrent;
using SharpEmu.HLE;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.Logging;
using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Vulkan;
using Silk.NET.Core.Native;
using Silk.NET.Vulkan;
using Silk.NET.Vulkan.Extensions.KHR;

// This partial creates the graphics and compute pipelines of the shader cache and the presentation pipeline.
internal static unsafe partial class VulkanVideoPresenter
{
    private const string PushDescriptorExtensionName = "VK_KHR_push_descriptor";

    // A burst of dispatches can queue the recording workers' next pipelines behind earlier builds. On larger
    // desktop hosts leave at least four logical processors and a quarter of the machine for other work.
    // Linked builds can be large, so keep their previous limit as well as their memory admission check.
    internal static (int Total, int Linked) ComputeCompileLimits(int processors, bool nativeDesktop)
    {
        var linked = Math.Max(2, processors / 2);
        var total = nativeDesktop ? Math.Max(linked, Math.Min(processors - 4, processors * 3 / 4)) : linked;
        return (total, linked);
    }

    internal static bool CanStartCompiler((int Total, int Linked) limits, int busy, Func<HostMemoryAvailability> readMemory) =>
        busy < limits.Linked || busy < limits.Total && !LinkedCompileAdmission.LowRam(readMemory());

    // One created pipeline with the layout it binds and the description its rectangle-list variants derive from.
    private sealed class RenderPipelineEntry
    {
        public ulong Id;
        public Pipeline Pipeline;
        public PipelineLayout Layout;
        public DescriptorSetLayout SetLayout;
        public DescriptorSetDemand Demand;
        public bool UsesPushDescriptors;
        public bool UsesBindlessHeap;
        public GraphicsPipelineDescription? Description;
        public Pipeline StripVariant;
        public Pipeline ListVariant;
        public Pipeline RectangleVariant;
        public ulong ProfileVertexHash;
        public ulong ProfilePixelHash;
        public ulong ProfileComputeHash;

        // Laid out for pipeline libraries, and linked from them unless built whole: SetLayout is the vertex stage's set 0,
        // PixelSetLayout the pixel stage's set 2.
        public bool LinkedFromLibraries;
        public bool FastLinked;
        public Pipeline FastLinkedPipeline;
        public DescriptorSetLayout PixelSetLayout;
        public DescriptorSetDemand PixelDemand;
        public string VertexSetSignature = "";
        public string PixelSetSignature = "";

        public bool RectangleList => Description is { Tessellation: null, StaticParameters.Topology: PrimitiveTopology.PatchList };
    }

    private sealed partial class Presenter : IShaderPipelineHost
    {
        internal bool _supportsTessellation;
        private const string FullscreenBarycentricVertexSpirv =
            "AwIjBwAAAQALAAgAMgAAAAAAAAARAAIAAQAAAAsABgABAAAAR0xTTC5zdGQuNDUwAAAAAA4AAwAAAAAAAQAAAA8ACAAAAAAABAAAAG1haW4AAAAADQAAABoAAAApAAAAAwADAAIAAADCAQAABQAEAAQAAABtYWluAAAAAAUABgALAAAAZ2xfUGVyVmVydGV4AAAAAAYABgALAAAAAAAAAGdsX1Bvc2l0aW9uAAYABwALAAAAAQAAAGdsX1BvaW50U2l6ZQAAAAAGAAcACwAAAAIAAABnbF9DbGlwRGlzdGFuY2UABgAHAAsAAAADAAAAZ2xfQ3VsbERpc3RhbmNlAAUAAwANAAAAAAAAAAUABgAaAAAAZ2xfVmVydGV4SW5kZXgAAAUABQAdAAAAaW5kZXhhYmxlAAAABQAFACkAAABiYXJ5Y2VudHJpYwAFAAUALwAAAGluZGV4YWJsZQAAAEcAAwALAAAAAgAAAEgABQALAAAAAAAAAAsAAAAAAAAASAAFAAsAAAABAAAACwAAAAEAAABIAAUACwAAAAIAAAALAAAAAwAAAEgABQALAAAAAwAAAAsAAAAEAAAARwAEABoAAAALAAAAKgAAAEcABAApAAAAHgAAAAAAAAATAAIAAgAAACEAAwADAAAAAgAAABYAAwAGAAAAIAAAABcABAAHAAAABgAAAAQAAAAVAAQACAAAACAAAAAAAAAAKwAEAAgAAAAJAAAAAQAAABwABAAKAAAABgAAAAkAAAAeAAYACwAAAAcAAAAGAAAACgAAAAoAAAAgAAQADAAAAAMAAAALAAAAOwAEAAwAAAANAAAAAwAAABUABAAOAAAAIAAAAAEAAAArAAQADgAAAA8AAAAAAAAAFwAEABAAAAAGAAAAAgAAACsABAAIAAAAEQAAAAMAAAAcAAQAEgAAABAAAAARAAAAKwAEAAYAAAATAAAAAACAvywABQAQAAAAFAAAABMAAAATAAAAKwAEAAYAAAAVAAAAAABAQCwABQAQAAAAFgAAABUAAAATAAAALAAFABAAAAAXAAAAEwAAABUAAAAsAAYAEgAAABgAAAAUAAAAFgAAABcAAAAgAAQAGQAAAAEAAAAOAAAAOwAEABkAAAAaAAAAAQAAACAABAAcAAAABwAAABIAAAAgAAQAHgAAAAcAAAAQAAAAKwAEAAYAAAAhAAAAAAAAACsABAAGAAAAIgAAAAAAgD8gAAQAJgAAAAMAAAAHAAAAIAAEACgAAAADAAAAEAAAADsABAAoAAAAKQAAAAMAAAAsAAUAEAAAACoAAAAiAAAAIQAAACwABQAQAAAAKwAAACEAAAAiAAAALAAFABAAAAAsAAAAIQAAACEAAAAsAAYAEgAAAC0AAAAqAAAAKwAAACwAAAA2AAUAAgAAAAQAAAAAAAAAAwAAAPgAAgAFAAAAOwAEABwAAAAdAAAABwAAADsABAAcAAAALwAAAAcAAAA9AAQADgAAABsAAAAaAAAAPgADAB0AAAAYAAAAQQAFAB4AAAAfAAAAHQAAABsAAAA9AAQAEAAAACAAAAAfAAAAUQAFAAYAAAAjAAAAIAAAAAAAAABRAAUABgAAACQAAAAgAAAAAQAAAFAABwAHAAAAJQAAACMAAAAkAAAAIQAAACIAAABBAAUAJgAAACcAAAANAAAADwAAAD4AAwAnAAAAJQAAAD0ABAAOAAAALgAAABoAAAA+AAMALwAAAC0AAABBAAUAHgAAADAAAAAvAAAALgAAAD0ABAAQAAAAMQAAADAAAAA+AAMAKQAAADEAAAD9AAEAOAABAA==";

        private const string FullscreenBarycentricFragmentSpirv =
            "AwIjBwAAAQALAAgAEgAAAAAAAAARAAIAAQAAAAsABgABAAAAR0xTTC5zdGQuNDUwAAAAAA4AAwAAAAAAAQAAAA8ABwAEAAAABAAAAG1haW4AAAAACQAAAAwAAAAQAAMABAAAAAcAAAADAAMAAgAAAMIBAAAFAAQABAAAAG1haW4AAAAABQAFAAkAAABvdXRDb2xvcgAAAAAFAAUADAAAAGJhcnljZW50cmljAEcABAAJAAAAHgAAAAAAAABHAAQADAAAAB4AAAAAAAAAEwACAAIAAAAhAAMAAwAAAAIAAAAWAAMABgAAACAAAAAXAAQABwAAAAYAAAAEAAAAIAAEAAgAAAADAAAABwAAADsABAAIAAAACQAAAAMAAAAXAAQACgAAAAYAAAACAAAAIAAEAAsAAAABAAAACgAAADsABAALAAAADAAAAAEAAAArAAQABgAAAA4AAAAAAAAANgAFAAIAAAAEAAAAAAAAAAMAAAD4AAIABQAAAD0ABAAKAAAADQAAAAwAAABRAAUABgAAAA8AAAANAAAAAAAAAFEABQAGAAAAEAAAAA0AAAABAAAAUAAHAAcAAAARAAAADwAAABAAAAAOAAAADgAAAD4AAwAJAAAAEQAAAP0AAQA4AAEA";

        private const uint PushConstantBytes = PushData.ByteSize;
        private static int _shaderModuleDumpSequence;
        private static int _vertexSwizzleLines;
        private static int _vertexOutOfBoundsLines;
        private static int _warnedFillModeNonSolid;

        // Graphics and compute resolvers can publish modules concurrently; pipeline workers read their metadata too.
        private readonly ConcurrentDictionary<ulong, ShaderModule> _shaderModules = new();
        private readonly ConcurrentDictionary<ulong, int> _shaderModuleSpirvBytes = new();
        private readonly ConcurrentDictionary<ulong, byte[]> _rectangleStageCode = new();
        private readonly ConcurrentDictionary<ulong, bool> _barycentricModules = new();
        private readonly ConcurrentDictionary<ulong, string> _shaderModuleCacheIdentities = new();
        private long _pipelineCreationMilliseconds;
        internal KhrPushDescriptor _pushDescriptorApi = null!;
        private uint _maxPushDescriptors;
        private SampleCountFlags _noAttachmentSampleCounts;
        internal DescriptorHeap _descriptorHeap = null!;
        internal SharpEmu.Libs.Gpu.Buffers.ContentUploadArena _contentUploads = null!;
        internal SharpEmu.Libs.Gpu.Rendering.MeshIndexGroupCache? _meshIndexGroups;

        uint IShaderPipelineHost.MaxPushDescriptors => _maxPushDescriptors;

        StableImageDescriptorLimits IShaderPipelineHost.ComputeImageDescriptorLimits =>
            ShaderDescriptorLimits.ComputeImageLimits(_shaderDescriptorLimits) with
            {
                FitsAlongsideBindlessHeap = _computeBindingsFitAlongsideHeap,
                DynamicStorageImageIndexing = _dynamicStorageImageIndexing,
                NonUniformStorageImageIndexing = _nonUniformStorageImageIndexing,
            };

        StableImageDescriptorLimits IShaderPipelineHost.GraphicsImageDescriptorLimits =>
            ShaderDescriptorLimits.GraphicsImageLimits(_shaderDescriptorLimits) with
            {
                FitsAlongsideBindlessHeap = _graphicsBindingsFitAlongsideHeap,
                NonUniformStorageImageIndexing = _nonUniformStorageImageIndexing,
            };

        bool IShaderPipelineHost.TryCopyImage(in ImageRequest source, in ImageRequest destination) =>
            _imageCache.TryCopyImage(source, destination);
        bool IShaderPipelineHost.TableBlocks => true;
        bool IShaderPipelineHost.ResolvesAhead => OnResolveWorker;

        uint[] IShaderPipelineHost.NormalizeImageDescriptor(IShaderFrontend frontend, ReadOnlySpan<uint> words,
            ShaderStage stage, ulong shaderHash, string source)
        {
            if (OnResolveWorker)
            {
                return frontend.NormalizeImageForResolution(words, stage, shaderHash, source, false);
            }

            if (OnCommandThread)
            {
                return NormalizeImageOnCommandThread(frontend, words, stage, shaderHash, source);
            }

            return frontend.NormalizeImageForResolution(words, stage, shaderHash, source, true);
        }

        private uint[] NormalizeImageOnCommandThread(IShaderFrontend frontend, ReadOnlySpan<uint> words,
            ShaderStage stage, ulong shaderHash, string source)
        {
            try
            {
                return frontend.NormalizeImageForResolution(words, stage, shaderHash, source, false);
            }
            catch (SerialResolveRequiredException)
            {
            }
            return NormalizeImageOnRenderThread(frontend, words.ToArray(), stage, shaderHash, source);
        }

        private uint[] NormalizeImageOnRenderThread(IShaderFrontend frontend, uint[] words, ShaderStage stage, ulong shaderHash, string source) =>
            _commandThread!.Run(() => frontend.NormalizeImageForResolution(words, stage, shaderHash, source, true), nameof(IShaderPipelineHost.NormalizeImageDescriptor));

        // Wave64 compute runs natively when the device's subgroup is that wide; smaller devices emulate it.
        bool IShaderPipelineHost.ComputeWave64SubgroupNative =>
            Volatile.Read(ref _nativeSubgroupSize) >= 64 && (_canRequireComputeSubgroup64 || Volatile.Read(ref _nativeSubgroupSize) == 64);

        bool IShaderPipelineHost.ComputeWave64Supported => Volatile.Read(ref _nativeSubgroupSize) >= 64;

        uint IShaderPipelineHost.MaxComputeSharedMemoryBytes => _deviceInfo!.MaxComputeSharedMemoryBytes;

        bool IShaderPipelineHost.ComputeRunsOn32LaneSubgroups(ComputeInputInfo input) =>
            _fixedComputeSubgroup32 || RequiresComputeSubgroup32(input);

        // Wave32 compute maps a guest wave to 32-lane host subgroups, and a 64-lane host subgroup
        // (AMD's default) left lanes 32..63 inactive, so those pipelines are pinned to 32. Wave64
        // compute is pinned to 64 instead when the host runs it natively.
        private const uint RdnaSubgroupSize = 32;
        private bool _fixedComputeSubgroup32;
        private bool _canRequireComputeSubgroup32;
        private uint _maxComputeWorkgroupSubgroups;

        private const uint Wave64SubgroupSize = 64;
        private bool _canRequireComputeSubgroup64;

        // A native wave64 translation reads one guest wave as one host subgroup, so the driver must
        // not pick 32-lane subgroups for it (RDNA drivers may do so for compute).
        private bool RequiresComputeSubgroup64(ComputeInputInfo input)
        {
            return _canRequireComputeSubgroup64 && input.WaveSize == 64 &&
                   ((IShaderPipelineHost)this).ComputeWave64SubgroupNative;
        }

        private bool RequiresComputeSubgroup32(ComputeInputInfo input)
        {
            var invocations = (ulong)Math.Max(input.ThreadsX, 1) * Math.Max(input.ThreadsY, 1) * Math.Max(input.ThreadsZ, 1);
            return _canRequireComputeSubgroup32 &&
                   !(input.WaveSize == 64 && ((IShaderPipelineHost)this).ComputeWave64SubgroupNative) &&
                   invocations <= (ulong)_maxComputeWorkgroupSubgroups * RdnaSubgroupSize;
        }

        // The subgroup width a compute pipeline must be pinned to, or 0 to leave it to the driver.
        private uint ComputeRequiredSubgroupSize(ComputeInputInfo input) =>
            RequiresComputeSubgroup64(input) ? Wave64SubgroupSize
            : RequiresComputeSubgroup32(input) ? RdnaSubgroupSize
            : 0u;

        private bool _fragmentSubgroupQuad;
        private bool _computeSubgroupQuad;

        bool IShaderPipelineHost.FragmentSubgroupQuad => _fragmentSubgroupQuad;
        bool IShaderPipelineHost.GraphicsSubgroupOperationsEnabled => GraphicsSubgroupOperationsEnabled;

        bool IShaderPipelineHost.SharedInt64AtomicsEnabled => SharedInt64AtomicsEnabled;
        bool IShaderPipelineHost.BufferInt64AtomicsEnabled => BufferInt64AtomicsEnabled;
        bool IShaderPipelineHost.ImageInt64AtomicsEnabled => ImageInt64AtomicsEnabled;
        bool IShaderPipelineHost.ShaderDeviceClockEnabled => ShaderDeviceClockEnabled;
        bool IShaderPipelineHost.ShaderSignedZeroInfNanPreserveFloat32Supported =>
            _supportsShaderSignedZeroInfNanPreserveFloat32;
        bool IShaderPipelineHost.ShaderRoundingModeRteFloat32Supported => _supportsShaderRoundingModeRteFloat32;
        bool IShaderPipelineHost.RobustBufferAccess2Enabled => _robustBufferAccess2Enabled;
        bool IShaderPipelineHost.NativeFloat16Conversions => _nativeFloat16Conversions;
        bool IShaderPipelineHost.KeepsFloat16Denormals => _keepsFloat16Denormals;
        bool IShaderPipelineHost.ShaderDenormPreserveFloat32Supported => _supportsDenormPreserveFloat32;
        bool IShaderPipelineHost.SupportsFmaFloat16 => _supportsFmaFloat16;
        bool IShaderPipelineHost.ComputeSubgroupQuad => _computeSubgroupQuad;
        bool IShaderPipelineHost.MaximalReconvergence => _maximalReconvergence;
        bool IShaderPipelineHost.SubgroupVotesAsBallots => _subgroupVotesAsBallots;

        private bool _subgroupVotesAsBallots;
        private bool _keepsFloat16Denormals;

        // NVIDIA's compiler rejects the elided-EXEC wave64 compute module with NVVM error 3.
        bool IShaderPipelineHost.ExecGuardElisionEnabled => _physicalDeviceVendorId != NvidiaVendorId;
        bool IShaderPipelineHost.PerVertexPixelInputsSupported => _supportsPerVertexPixelInputs;
        bool IShaderPipelineHost.ShaderStencilExportSupported => _supportsShaderStencilExport;
        bool IShaderPipelineHost.PixelInterlockSupported => _supportsPixelInterlock;
        bool IShaderPipelineHost.ClipDistanceEnabled => _supportsShaderClipDistance;
        bool IShaderPipelineHost.SupportsDualSourceBlend => _supportsDualSourceBlend;

        bool IShaderPipelineHost.MeshShadersSupported => _supportsMeshShader;

        bool IShaderPipelineHost.SupportsBindlessHeap => _bindlessHeapSupported;

        bool IShaderPipelineHost.NonUniformSampledImageIndexingEnabled => _nonUniformSampledImageIndexing;

        MeshShaderLimits IShaderPipelineHost.MeshLimits => _meshShaderLimits;
        uint IShaderPipelineHost.MeshSubgroupSize => checked((uint)Volatile.Read(ref _nativeSubgroupSize));
        bool IShaderPipelineHost.ShaderDrawParametersSupported => _supportsShaderDrawParameters;

        RenderHostLimits IShaderPipelineHost.Limits => _renderHostLimits;

        SampleCountFlags IShaderPipelineHost.NoAttachmentSampleCounts => _noAttachmentSampleCounts;

        long IShaderPipelineHost.GuestFlips => Volatile.Read(ref _guestFlipVersionSequence);

        public bool TryReadGuestWord(ulong address, out uint word)
        {
            var read = ReadGuestWord(address, out word);
            ResourceReadRecorder.NoteWord(address, word, read, clean: false);
            return read;
        }

        private ResourceProofReader? _proofReader;

        ResourceProofReader? IShaderPipelineHost.ProofReader => _proofReader ??= ReadForProof;

        private bool ReadForProof(ulong address, Span<byte> destination, bool clean)
        {
            if (HasPendingMemoryPublication(address, (ulong)destination.Length))
            {
                return false;
            }

            if (OnResolveWorker)
            {
                return ReadResidentBytesOnResolveWorker(address, destination, clean);
            }

            return OnCommandThread ? ReadResidentBytesOnCommandThread(address, destination, clean, wait: false) : ReadResidentGuestBytes(address, destination, clean);
        }

        // A range the GPU wrote is downloaded first, so the word is what the guest CPU would read.
        private bool ReadGuestWord(ulong address, out uint word)
        {
            if (OnResolveWorker)
            {
                return ReadWordOnResolveWorker(address, out word);
            }

            if (OnCommandThread)
            {
                return ReadWordOnCommandThread(address, out word);
            }

            using var profile = ResourceMaterializationProfile.Measure(ResourceMaterializationProfile.Phase.GuestRead);
            word = 0;
            CompletePendingPublicationsForResourceRead(address, sizeof(uint));
            var synchronized = false;
            if (IsCleanReadPage(address, sizeof(uint)))
            {
                Span<byte> cachedBytes = stackalloc byte[sizeof(uint)];
                if (TryReadAliasBytes(address, cachedBytes))
                {
                    word = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(cachedBytes);
                    return true;
                }
            }
            else
            {
                // Resource planning can inspect a dynamic descriptor before the draw has
                // supplied a valid guest address.  Do not pass an invalid range to the
                // page tracker: it treats that as an emulator invariant violation and
                // terminates the process.  A failed read lets the materializer reject or
                // specialize the source normally.
                if (!_guestMemory.CanRead(address, sizeof(uint)))
                {
                    return false;
                }

                if (_bufferCache.HasGpuDirtyBytes(address, sizeof(uint)))
                {
                    if (Diagnostics.GpuReadTrace.Enabled)
                    {
                        Diagnostics.GpuReadTrace.Record(address, ResourceMaterializationCache.ReadingTable);
                    }

                    if (!_bufferCache.TrySynchronizeCpuRead(address, sizeof(uint),
                            SharpEmu.HLE.GuestMemory.GuestMemoryProfile.ReadbackSource.ShaderResourceRead))
                    {
                        return false;
                    }

                    synchronized = true;
                }
                else
                {
                    NoteCleanReadPage(address, sizeof(uint));
                }
            }

            Span<byte> bytes = stackalloc byte[sizeof(uint)];
            if (!_guestMemory.TryRead(address, bytes))
            {
                return false;
            }

            word = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes);
            if (Diagnostics.GpuReadTrace.Enabled && synchronized)
            {
                Diagnostics.GpuReadTrace.RecordValue(address, word);
            }

            return true;
        }

        // A held-back command write or label lands in guest memory only when its publication runs; a resource
        // read behind it in the command stream must see it, as the command processor's own reads do.
        private bool CompletePendingPublicationsForResourceRead(ulong address, ulong size)
        {
            if (!HasPendingMemoryPublication(address, size)) return true;
            if (OnResolveWorker)
            {
                if (ResourceMaterializer.TryRefuseSpeculativeRead()) return false;
                throw new Gpu.GpuCommands.SerialResolveRequiredException("pending publication read");
            }
            CompleteOverlappingPublications(address, size);
            return true;
        }

        public string DescribeCleanRead(ulong address) =>
            $"readable={_guestMemory.CanRead(address, sizeof(uint))} gpu_dirty_bytes={_bufferCache.HasGpuDirtyBytes(address, sizeof(uint))} " +
            $"gpu_dirty_pages={_bufferCache.HasGpuDirtyPages(address, sizeof(uint))} image_modified={_imageCache.HasGpuModifiedImageBytes(address, sizeof(uint))} " +
            $"pending_publication={HasPendingMemoryPublication(address, sizeof(uint))} buffer={_bufferCache.IsRegionRegistered(address, sizeof(uint))}";

        private bool RefuseResourceRead(string reason)
        {
            if (TryRefuseStrictRead()) return false;
            return RefuseOnTicketWorker(reason);
        }

        private bool TryRefuseStrictRead() => ResourceMaterializer.SpeculativeReadActive && OnResolveWorker &&
            (_resolveWorker!.Ticket || _resolveWorker.Strict) && ResourceMaterializer.TryRefuseSpeculativeRead();

        public bool TryReadCleanGuestWord(ulong address, out uint word)
        {
            var read = ReadCleanGuestWord(address, out word);
            ResourceReadRecorder.NoteWord(address, word, read, clean: true);
            return read;
        }

        // Refused while a GPU buffer or image write may still own the range.
        private bool ReadCleanGuestWord(ulong address, out uint word)
        {
            using var profile = ResourceMaterializationProfile.Measure(ResourceMaterializationProfile.Phase.CleanGuestRead);
            word = 0;
            if (OnResolveWorker) _resolveWorker!.Reads.BeginRead(address, sizeof(uint), clean: true);
            Span<byte> bytes = stackalloc byte[sizeof(uint)];
            if (HasPendingMemoryPublication(address, sizeof(uint)) && TryReadHeldWrite(address, bytes))
            {
                word = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes);
                return true;
            }

            if (ResourceMaterializer.SpeculativeReadRefused || !CompletePendingPublicationsForResourceRead(address, sizeof(uint))) return false;
            if (!_guestMemory.CanRead(address, sizeof(uint)))
            {
                return RefuseResourceRead("unreadable");
            }

            if (OnResolveWorker)
            {
                if (IsGpuOwnedForWorkerCleanRead(address, sizeof(uint)))
                {
                    if (_resolveWorker!.Reads.RecordCleanMiss(address)) return false;
                    return RefuseResourceRead("gpu owned");
                }

                if (IsPendingForWorker(address, sizeof(uint)))
                {
                    if (_resolveWorker!.Reads.RecordCleanMiss(address)) return false;
                    return RefuseResourceRead("pending");
                }

                Span<byte> cleanBytes = stackalloc byte[sizeof(uint)];
                if (!_commandThread!.ReadOverlayBefore(address, cleanBytes, _resolveWorker!.Sequence))
                {
                    return RefuseResourceRead("overlay");
                }

                _resolveWorker.Reads.Add(address, cleanBytes, clean: true);
                word = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(cleanBytes);
                return true;
            }

            // Pending before owned, as in MayBeCleanReadPage.
            if ((OnCommandThread && IsPendingOnCommandThread(address, sizeof(uint))) || IsGpuOwnedForCleanRead(address, sizeof(uint)))
            {
                return false;
            }

            if (!(OnCommandThread ? _commandThread!.ReadOverlay(address, bytes) : _guestMemory.TryRead(address, bytes)))
            {
                return false;
            }

            word = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes);
            return true;
        }


        public bool TryReadBackGuestWord(ulong address, out uint word)
        {
            if (TryReadCleanGuestWord(address, out word)) return true;
            if (!_guestMemory.CanRead(address, sizeof(uint))) return false;
            if (OnCommandThread) _commandThread!.Run(BringPageBack);
            else BringPageBack();
            return TryReadCleanGuestWord(address, out word);

            // Also when the GPU owns no byte of the dword, but others of its page.
            void BringPageBack() => _ = _bufferCache.TrySynchronizeCpuRead(address, sizeof(uint),
                SharpEmu.HLE.GuestMemory.GuestMemoryProfile.ReadbackSource.ShaderResourceRead);
        }

        public bool CpuWriteNeedsGpuData(ulong address, ulong size) =>
            address != 0 && size != 0 && new SharpEmu.HLE.GpuMemory.GuestSpan(address, size).IsValid &&
            ((OnCommandThread && IsPendingOnCommandThread(address, size)) ||
             (_bufferCache.MayHaveGpuDirtyPages(address, size) && _bufferCache.HasGpuDirtyPages(address, size)) ||
             _imageCache.HasGpuModifiedImageBytes(address, size));

        internal bool TryReadDeviceCopySource(ulong address, Span<byte> destination)
        {
            var size = (ulong)destination.Length;
            return !HasPendingMemoryPublication(address, size) && _guestMemory.CanRead(address, size) &&
                !(_translation.PendingWrites is { } pending && (pending.HasUnplaced || pending.HasPending(address, size))) &&
                !IsGpuOwnedForCleanRead(address, size) && !_bufferCache.MayHoldShaderStores(address, size) &&
                _guestMemory.TryRead(address, destination);
        }

        private bool IsGpuOwnedForCleanRead(ulong address, ulong size) =>
            (_bufferCache.MayHaveGpuDirtyPages(address, size) && _bufferCache.HasGpuDirtyPages(address, size)) ||
            _bufferCache.HasGpuDirtyBytes(address, size) ||
            _imageCache.HasGpuModifiedImageBytes(address, size);

        // A clean read behind this one is refused for as long as the GPU has the page, so equal bytes are not enough here.
        private bool IsGpuOwnedForResidentRead(ulong address, ulong size, bool clean) =>
            _bufferCache.HasGpuDirtyBytes(address, size) ||
            (clean && (_bufferCache.HasGpuDirtyPages(address, size) || _imageCache.HasGpuModifiedImageBytes(address, size)));

        private bool ReadWordOnResolveWorker(ulong address, out uint word)
        {
            Span<byte> bytes = stackalloc byte[sizeof(uint)];
            var read = ResourceMaterializer.SpeculativeReadActive && (_resolveWorker!.Ticket || _resolveWorker.Strict)
                ? !ResourceMaterializer.SpeculativeReadRefused && ReadResidentBytesOnResolveWorker(address, bytes, clean: false, scalar: true)
                : ReadOnResolveWorker(address, bytes);
            if (!read)
            {
                word = 0;
                return false;
            }

            word = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes);
            return true;
        }

        private static readonly bool DirectPageReads = Environment.GetEnvironmentVariable("SHARPEMU_DIRECT_PAGE_READS") != "0";

        private bool ReadResidentBytesOnResolveWorker(ulong address, Span<byte> destination, bool clean, bool scalar = false)
        {
            if (ResourceMaterializer.SpeculativeReadRefused) return false;
            var size = (ulong)destination.Length;
            var worker = _resolveWorker!;
            worker.Reads.BeginRead(address, destination.Length, clean);
            if (!scalar && !clean && DirectPageReads && TryGetCleanReadPage(address, size, out var directPage, out _) && worker.TryFindDirectPage(directPage, out var directAlias) &&
                ReferenceEquals(_guestBacking.BackingAliasSnapshot, worker.DirectSnapshot) && _guestBacking.TryEnterBackingAliasAccess(out var lease))
            {
                try
                {
                    new ReadOnlySpan<byte>((byte*)(directAlias + (nint)(address - directPage)), destination.Length).CopyTo(destination);
                }
                finally
                {
                    _guestBacking.ExitBackingAliasAccess(lease);
                }

                worker.Reads.Add(address, destination);
                return true;
            }

            if (!CompletePendingPublicationsForResourceRead(address, size)) return false;
            if (!clean && IsCleanReadPage(address, size) && TryReadAliasBytes(address, destination))
            {
                worker.Reads.Add(address, destination);
                if (!scalar) RememberDirectPage(worker, address, size);
                return true;
            }

            if (!_guestMemory.CanRead(address, size))
            {
                return RefuseResourceRead("unreadable");
            }

            if (!clean && _commandThread!.TryReadShadowBefore(address, destination, worker.Sequence, out var shadowSequence, out var shadowSource))
            {
                if ((_translation.PendingWrites is { } pending && pending.HasPendingBetween(address, size, shadowSequence, worker.Sequence)) ||
                    _commandThread.HasPendingRangeBetween(address, size, shadowSequence, worker.Sequence) || _commandThread.HasRun(shadowSequence))
                {
                    return RefuseResourceRead("shadowed pending");
                }

                if (TryRefuseStrictRead()) return false;
                RefuseOnTicketWorker("shadow");
                SharpEmu.Libs.Agc.AgcExports.NoteWorkerShadowRead((int)shadowSource);
                return true;
            }

            if (clean ? IsGpuOwnedForWorkerCleanRead(address, size) : IsGpuOwnedForWorkerRead(address, size))
            {
                return RefuseResourceRead("gpu owned");
            }

            if (IsPendingForWorker(address, size) || IsGpuOwnedForWorkerRead(address, size))
            {
                return RefuseResourceRead("pending");
            }

            if (!_commandThread!.ReadOverlayBefore(address, destination, worker.Sequence))
            {
                return RefuseResourceRead("overlay");
            }

            worker.Reads.Add(address, destination, clean);
            if (!clean)
            {
                NoteCleanReadPage(address, size);
            }

            return true;
        }

        internal static readonly SharpEmu.HLE.Diagnostics.ThreadCounter[] CommandReadCounts =
            Enumerable.Range(0, 12).Select(_ => new SharpEmu.HLE.Diagnostics.ThreadCounter()).ToArray();

        internal static string TakeCommandReadReport()
        {
            var counts = new long[CommandReadCounts.Length];
            for (var index = 0; index < counts.Length; index++)
            {
                counts[index] = CommandReadCounts[index].Take();
            }

            return FormattableString.Invariant($"cmd_reads=resident:{counts[0]}/fast:{counts[1]}/slow:{counts[0] - counts[1]},") +
                FormattableString.Invariant($"word:{counts[3]}/fast:{counts[4]}/slow:{counts[3] - counts[4]} ") +
                FormattableString.Invariant($"unclean=untagged:{counts[6]},gpu_dirty:{counts[7]},stores:{counts[8]},pending:{counts[9]},shadow:{counts[10]},alias:{counts[11]}");
        }

        private void NoteUncleanRead(ulong address, ulong size)
        {
            if (Reads is not { } pages || !TryGetCleanReadPage(address, size, out var page, out var slot) || pages.Tags[TaggedSlot(pages, page, slot)] != page + 1)
            {
                CommandReadCounts[6].Increment();
                return;
            }

            var thread = _commandThread!;
            var reason = _bufferCache.MayHaveGpuDirtyPages(page, CleanReadPageBytes) ? 7 :
                thread.HasPendingStores(page, CleanReadPageBytes) ? 8 :
                _translation.PendingWrites is { } pending && pending.MayHavePending(page, CleanReadPageBytes) ? 9 :
                thread.HasShadow(page, CleanReadPageBytes) ? 10 : 11;
            CommandReadCounts[reason].Increment();
        }

        private bool ReadWordOnCommandThread(ulong address, out uint word)
        {
            CommandReadCounts[3].Increment();
            Span<byte> bytes = stackalloc byte[sizeof(uint)];
            if (!HasPendingMemoryPublication(address, sizeof(uint)) && IsCleanReadPage(address, sizeof(uint)) && TryReadAliasBytes(address, bytes))
            {
                CommandReadCounts[4].Increment();
                word = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes);
                return true;
            }

            NoteUncleanRead(address, sizeof(uint));
            if (!ReadOnCommandThread(address, bytes, RenderReadSource.Word))
            {
                word = 0;
                return false;
            }

            word = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes);
            return true;
        }

        // GuestBufferCache's readback window (512 KiB, aligned): the download of one word's round trip brings in the
        // GPU-written bytes of its window, so words in one window need one round trip between them.
        private const int WordReadbackWindowShift = 19;

        // The words PrepareGuestWordReads brings in, for the render thread; command thread only, one round trip at a time.
        private ulong[] _preparedWords = new ulong[64];
        private int _preparedWordCount;
        private Action? _runPreparedWordReads;

        // On the command thread, before a level of materialization word reads: the words whose reads would each make a
        // render-thread round trip (GPU-written bytes or a held-back publication under them) come in with one round trip
        // when they lie in more than one readback window, so the reads that follow find them clean. A word its read serves
        // without a round trip (a clean page, a known write, queued work it waits for) is left to that read, and words of
        // one window are left to the round trip of the first of them: no round trip is added, and the words read are the same.
        public void PrepareGuestWordReads(ReadOnlySpan<ulong> addresses)
        {
            // A run barrier can resolve a worker's member here while the renderer waits for it.
            // Worker reads must succeed locally or fall back to serial resolution.
            if (!OnCommandThread || OnResolveWorker || addresses.Length < 2)
            {
                return;
            }

            var count = 0;
            var firstWindow = 0UL;
            var severalWindows = false;
            var anyDirty = false;
            var cleanPage = ulong.MaxValue;
            foreach (var address in addresses)
            {
                var inPage = (address & (CleanReadPageBytes - 1)) <= CleanReadPageBytes - sizeof(uint);
                if (inPage && (address & ~(CleanReadPageBytes - 1)) == cleanPage)
                {
                    continue;
                }

                if (!NeedsWordRoundTrip(address, inPage, ref cleanPage, out var publication))
                {
                    continue;
                }

                if (count == _preparedWords.Length)
                {
                    Array.Resize(ref _preparedWords, count * 2);
                }

                _preparedWords[count++] = address;
                anyDirty |= !publication;
                var window = address >> WordReadbackWindowShift;
                if (count == 1)
                {
                    firstWindow = window;
                }
                else
                {
                    severalWindows |= window != firstWindow;
                }
            }

            if (!severalWindows)
            {
                return;
            }

            _preparedWordCount = count;
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            _commandThread!.Run(_runPreparedWordReads ??= RunPreparedWordReads);
            NoteReadRoundTrip(System.Diagnostics.Stopwatch.GetTimestamp() - started, _preparedWords[0], RenderReadSource.Word,
                publication: !anyDirty);
        }

        // Whether ReadWordOnCommandThread would read the word through a render-thread round trip now, and whether for a
        // publication. cleanPage becomes the word's page when no word of that page would.
        private bool NeedsWordRoundTrip(ulong address, bool inPage, ref ulong cleanPage, out bool publication)
        {
            publication = false;
            if (address > ulong.MaxValue - sizeof(uint))
            {
                return false;
            }

            if (HasPendingMemoryPublication(address, sizeof(uint)))
            {
                return publication = _guestPublications.NewestHeldWrite(address, sizeof(uint)) is null;
            }

            // A page with no GPU-written page and no publication over it: no word of it makes a round trip.
            var page = address & ~(CleanReadPageBytes - 1);
            if (inPage && page != 0 && new SharpEmu.HLE.GpuMemory.GuestSpan(page, CleanReadPageBytes).IsValid &&
                !_bufferCache.MayHaveGpuDirtyPages(page, CleanReadPageBytes))
            {
                if (!HasPendingMemoryPublication(page, CleanReadPageBytes))
                {
                    cleanPage = page;
                }

                return false;
            }

            if (!_guestMemory.CanRead(address, sizeof(uint)) || !_bufferCache.MayHaveGpuDirtyPages(address, sizeof(uint)))
            {
                return false;
            }

            var thread = _commandThread!;
            if (thread.HasShadow(address, sizeof(uint)) || thread.HasPendingRange(address, sizeof(uint)) ||
                (_translation.PendingWrites is { } pending && pending.TryGetPending(address, sizeof(uint), out _)))
            {
                return false;
            }

            return _bufferCache.HasGpuDirtyBytes(address, sizeof(uint));
        }

        // On the render thread: each prepared word as the read of its round trip would bring it in (TryReadGuest), without
        // the read.
        private void RunPreparedWordReads()
        {
            using var syncScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.CommandMemorySync);
            for (var index = 0; index < _preparedWordCount; index++)
            {
                var address = _preparedWords[index];
                if (HasPendingMemoryPublication(address, sizeof(uint)))
                {
                    CompleteOverlappingPublications(address, sizeof(uint));
                }

                if (_guestMemory.CanRead(address, sizeof(uint)))
                {
                    _ = _bufferCache.TrySynchronizeCpuRead(address, sizeof(uint),
                        SharpEmu.HLE.GuestMemory.GuestMemoryProfile.ReadbackSource.CommandMemoryRead);
                }
            }
        }

        // Without waiting, a range with pending command-thread work is refused instead.
        private bool ReadResidentBytesOnCommandThread(ulong address, Span<byte> destination, bool clean, bool wait = true)
        {
            CommandReadCounts[0].Increment();
            var size = (ulong)destination.Length;
            if (wait && HasPendingMemoryPublication(address, size))
            {
                if (TryReadHeldWrite(address, destination)) return true;
                CompletePendingPublicationsForResourceRead(address, size);
            }

            if (!clean && IsCleanReadPage(address, size) && TryReadAliasBytes(address, destination))
            {
                CommandReadCounts[1].Increment();
                return true;
            }

            if (!clean)
            {
                NoteUncleanRead(address, size);
            }

            if (!_guestMemory.CanRead(address, size))
            {
                return false;
            }

            var thread = _commandThread!;
            if (!clean && (TryReadKnownWrite(address, destination) || thread.TryReadQueuedStore(address, destination))) return true;
            if (wait)
            {
                thread.WaitForPendingRange(address, size);
            }
            else if (thread.HasPendingRange(address, size))
            {
                return false;
            }

            // No clean read follows a read that does not wait.
            if (IsPendingOnCommandThread(address, size) ||
                (wait ? IsGpuOwnedForResidentRead(address, size, clean) : IsGpuOwnedForWorkerRead(address, size)) || !thread.ReadOverlay(address, destination))
            {
                return false;
            }

            if (!clean)
            {
                NoteCleanReadPage(address, size);
            }

            return true;
        }

        // A dispatch that reads a clock runs on the GPU, once the GPU has got to the clock.
        public bool TryPeekKernelInput(ulong address, Span<byte> destination) =>
            !NoteTimeRead(address, (ulong)destination.Length) && TryPeekResidentGuestBytes(address, destination);

        public bool TryPeekResidentGuestBytes(ulong address, Span<byte> destination)
        {
            if (HasPendingMemoryPublication(address, (ulong)destination.Length))
            {
                return TryReadHeldWrite(address, destination);
            }

            if (OnResolveWorker)
            {
                return ReadResidentBytesOnResolveWorker(address, destination, clean: false);
            }

            return OnCommandThread ? ReadResidentBytesOnCommandThread(address, destination, clean: false, wait: false) : TryReadResidentGuestBytes(address, destination, clean: false);
        }

        // The same ownership rules as the two word readers, checked once for a whole range.
        public bool TryReadResidentGuestBytes(ulong address, Span<byte> destination, bool clean)
        {
            var read = OnResolveWorker ? ReadResidentBytesOnResolveWorker(address, destination, clean)
                : OnCommandThread ? ReadResidentBytesOnCommandThread(address, destination, clean)
                : ReadResidentGuestBytes(address, destination, clean);
            if (read)
            {
                ResourceReadRecorder.NoteBytes(address, destination, clean);
            }

            return read;
        }

        private bool ReadResidentGuestBytes(ulong address, Span<byte> destination, bool clean)
        {
            var size = (ulong)destination.Length;
            CompletePendingPublicationsForResourceRead(address, size);
            if (clean || !IsCleanReadPage(address, size))
            {
                if (!_guestMemory.CanRead(address, size) || IsGpuOwnedForResidentRead(address, size, clean))
                {
                    return false;
                }

                NoteCleanReadPage(address, size);
            }

            if (TryReadAliasBytes(address, destination))
            {
                return true;
            }

            return _guestMemory.TryRead(address, destination);
        }

        private const ulong CleanReadPageBytes = 0x1000;
        private const int CleanReadPageSlots = 16384;
        private CleanReadPages? _renderReads;
        private CleanReadPages? _commandReads;

        private CleanReadPages? Reads => OnResolveWorker ? _resolveWorker!.CleanReads ??= new CleanReadPages(true) : OnCommandThread ? _commandReads : _renderReads;

        private sealed class CleanReadPages(bool oneThread)
        {
            public readonly bool OneThread = oneThread;
            public ulong[] Tags = new ulong[CleanReadPageSlots];
            public ulong[] Aliases = new ulong[CleanReadPageSlots];
            public object?[] Snapshots = new object?[CleanReadPageSlots];
        }

        private bool TryReadAliasBytes(ulong address, Span<byte> destination)
        {
            if (_guestBacking is null || !_guestBacking.TryEnterBackingAliasAccess(out var lease)) return false;
            try
            {
                if (!TryGetAliasPointer(address, (ulong)destination.Length, out var pointer)) return false;
                new ReadOnlySpan<byte>(pointer, destination.Length).CopyTo(destination);
                return true;
            }
            finally
            {
                // Release the lease before a fallback can wait for a copy reservation.
                _guestBacking.ExitBackingAliasAccess(lease);
            }
        }

        private void RememberDirectPage(ResolveWorkerState worker, ulong address, ulong size)
        {
            if (!DirectPageReads || !TryGetCleanReadPage(address, size, out var page, out var slot) || Reads is not { } pages ||
                pages.Tags[slot = TaggedSlot(pages, page, slot)] != page + 1 || pages.Aliases[slot] == 0 ||
                _guestBacking.BackingAliasSnapshot is not { } snapshot || !ReferenceEquals(pages.Snapshots[slot], snapshot) ||
                HasPendingMemoryPublication(page, CleanReadPageBytes))
            {
                return;
            }

            worker.RememberDirectPage(page, (nint)pages.Aliases[slot], snapshot);
        }

        private bool TryGetAliasPointer(ulong address, ulong size, out byte* pointer)
        {
            pointer = null;
            if (Reads is not { } pages ||
                !TryGetCleanReadPage(address, size, out var page, out var slot) || pages.Tags[slot = TaggedSlot(pages, page, slot)] != page + 1 ||
                _guestBacking.BackingAliasSnapshot is not { } snapshot)
            {
                return false;
            }

            if (pages.Aliases[slot] == 0 || !ReferenceEquals(pages.Snapshots[slot], snapshot))
            {
                if (!_guestBacking.TryResolveBackingAlias(page, CleanReadPageBytes, out var resolved) || resolved == 0)
                {
                    return false;
                }

                pages.Aliases[slot] = resolved;
                pages.Snapshots[slot] = snapshot;
            }

            pointer = (byte*)(pages.Aliases[slot] + (address - page));
            return true;
        }

        private static bool TryGetCleanReadPage(ulong address, ulong size, out ulong page, out int slot)
        {
            page = address & ~(CleanReadPageBytes - 1);
            slot = (int)((page / CleanReadPageBytes) & (CleanReadPageSlots - 1));
            // Clean reads are kept per tracked page: memory outside the tracked GPU space has no page to keep.
            return size != 0 && address + size > address && ((address + size - 1) & ~(CleanReadPageBytes - 1)) == page &&
                new SharpEmu.HLE.GpuMemory.GuestSpan(page, CleanReadPageBytes).IsValid;
        }

        // A thread-local cache can keep a displaced page with its matching alias and snapshot.
        private static int SecondSlot(ulong page) => CleanReadPageSlots + (int)(((page / CleanReadPageBytes) * 0x9E3779B97F4A7C15UL) >> 50);

        // The slot that holds the page's tag, or the page's first slot when none does.
        private static int TaggedSlot(CleanReadPages pages, ulong page, int slot)
        {
            if (pages.Tags[slot] == page + 1 || pages.Tags.Length == CleanReadPageSlots)
            {
                return slot;
            }

            var second = SecondSlot(page);
            return pages.Tags[second] == page + 1 ? second : slot;
        }

        private static void MoveToSecondSlot(CleanReadPages pages, int slot)
        {
            if (pages.Tags.Length == CleanReadPageSlots)
            {
                Array.Resize(ref pages.Tags, 2 * CleanReadPageSlots);
                Array.Resize(ref pages.Aliases, 2 * CleanReadPageSlots);
                Array.Resize(ref pages.Snapshots, 2 * CleanReadPageSlots);
            }

            var second = SecondSlot(pages.Tags[slot] - 1);
            pages.Tags[second] = pages.Tags[slot];
            pages.Aliases[second] = pages.Aliases[slot];
            pages.Snapshots[second] = pages.Snapshots[slot];
        }

        private bool IsCleanReadPage(ulong address, ulong size)
        {
            if (Reads is not { } pages ||
                !TryGetCleanReadPage(address, size, out var page, out var slot) ||
                pages.Tags[TaggedSlot(pages, page, slot)] != page + 1 ||
                _bufferCache.MayHaveGpuDirtyPages(page, CleanReadPageBytes))
            {
                return false;
            }

            if (!OnCommandThread && !OnResolveWorker)
            {
                return true;
            }

            return MayBeCleanReadPage(page);
        }

        // A queued fill or copy that has not landed changes the page for every item after it in the stream, so the page reads
        // through the ordered path, which refuses the bytes or waits for the range, as it does for a queued store.
        // The render thread makes a write GPU-owned before it releases the write's pending mark or retires its queued range:
        // ownership is tested last, or a write released between the two tests would pass both and the page's old bytes be read.
        private bool MayBeCleanReadPage(ulong page)
        {
            var thread = _commandThread!;
            return !thread.HasPendingStores(page, CleanReadPageBytes) && !thread.HasPendingRange(page, CleanReadPageBytes) &&
                (_translation.PendingWrites is not { } pending || !pending.MayHavePending(page, CleanReadPageBytes)) &&
                !thread.HasShadow(page, CleanReadPageBytes) && !_bufferCache.MayHaveGpuDirtyPages(page, CleanReadPageBytes);
        }

        private void NoteCleanReadPage(ulong address, ulong size)
        {
            if (!TryGetCleanReadPage(address, size, out var page, out var slot))
            {
                return;
            }

            var command = OnCommandThread;
            var worker = OnResolveWorker;
            if ((command || worker) && !MayBeCleanReadPage(page))
            {
                return;
            }

            if (!_guestMemory.CanRead(page, CleanReadPageBytes) || _bufferCache.HasGpuDirtyBytes(page, CleanReadPageBytes) ||
                (command && IsPendingOnCommandThread(page, CleanReadPageBytes)) || (worker && IsPendingForWorker(page, CleanReadPageBytes)))
            {
                return;
            }

            var pages = worker
                ? _resolveWorker!.CleanReads ??= new CleanReadPages(true)
                : command ? _commandReads ??= new CleanReadPages(true) : _renderReads ??= new CleanReadPages(false);
            if (pages.Tags[TaggedSlot(pages, page, slot)] != page + 1)
            {
                if (pages.Tags[slot] != 0 && pages.OneThread)
                {
                    MoveToSecondSlot(pages, slot);
                }

                pages.Tags[slot] = page + 1;
                pages.Aliases[slot] = 0;
                pages.Snapshots[slot] = null;
            }
        }

        public ulong CreateShaderModule(IGuestCompiledShader shader, ShaderStage stage, ulong hash, ulong programId)
        {
            using var profileScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.ProgramCompile);
            var payload = stage == ShaderStage.Pixel && _graphicsPipelineLibraries
                ? WithDescriptorSet(shader.Payload, 0, PixelDescriptorSet)
                : shader.Payload;
            var module = CreateShaderModule(payload);
            SetDebugName(ObjectType.ShaderModule, module.Handle, $"SharpEmu {stage} 0x{hash:X16}");
            _shaderModuleSpirvBytes[module.Handle] = payload.Length;
            if (stage == ShaderStage.Pixel)
                _barycentricModules[module.Handle] = RequiresCapability(payload, SpirvCapability.FragmentBarycentricKhr);
            if (stage is ShaderStage.Vertex or ShaderStage.Pixel && !_supportsFillRectangle)
                _rectangleStageCode[module.Handle] = payload;
            var identity = VulkanPipelineCacheStorage.CompiledShaderIdentity(payload);
            _shaderModuleCacheIdentities[module.Handle] = identity;
            if (stage == ShaderStage.Compute)
            {
                NoteRuntimeComputeModule(identity);
            }
            else if (stage is ShaderStage.Pixel or ShaderStage.Vertex or ShaderStage.Mesh)
            {
                NoteRuntimeGraphicsModule(identity, stage);
            }

            // Publish the handle only after all metadata is installed. The owning resolver exposes its program next.
            if (!_shaderModules.TryAdd(programId, module))
                throw SubmissionScheduler.Fatal($"Duplicate shader program ID: {programId}.");
            return module.Handle;
        }

        // The Metal shader compiler can spend seconds on one translated program and the
        // command stream cannot advance while it does, so a slow creation is reported with
        // the SPIR-V size that produced it.
        private const long SlowPipelineCreationMilliseconds = 250;

        private int SpirvBytesOf(ulong moduleHandle) =>
            _shaderModuleSpirvBytes.TryGetValue(moduleHandle, out var bytes) ? bytes : -1;

        private void ReportPipelineCreation(long elapsedMilliseconds, string kind, string stages, string spirv)
        {
            Interlocked.Add(ref _pipelineCreationMilliseconds, elapsedMilliseconds);
            if (elapsedMilliseconds < SlowPipelineCreationMilliseconds)
            {
                return;
            }

            Console.Error.WriteLine(
                $"[GPU][INFO] Slow pipeline creation: kind={kind} {stages} spirv_bytes={spirv} " +
                $"ms={elapsedMilliseconds} total_s={Interlocked.Read(ref _pipelineCreationMilliseconds) / 1000.0:F1}");
        }

        private void CreateBarycentricPipeline()
        {
            var vertexBytes = Convert.FromBase64String(FullscreenBarycentricVertexSpirv);
            var fragmentBytes = Convert.FromBase64String(FullscreenBarycentricFragmentSpirv);
            var vertexModule = CreateShaderModule(vertexBytes);
            var fragmentModule = CreateShaderModule(fragmentBytes);
            var entryPoint = (byte*)SilkMarshal.StringToPtr("main");
            try
            {
                var shaderStages = stackalloc PipelineShaderStageCreateInfo[2];
                shaderStages[0] = new PipelineShaderStageCreateInfo
                {
                    SType = StructureType.PipelineShaderStageCreateInfo,
                    Stage = ShaderStageFlags.VertexBit,
                    Module = vertexModule,
                    PName = entryPoint,
                };
                shaderStages[1] = new PipelineShaderStageCreateInfo
                {
                    SType = StructureType.PipelineShaderStageCreateInfo,
                    Stage = ShaderStageFlags.FragmentBit,
                    Module = fragmentModule,
                    PName = entryPoint,
                };

                var vertexInput = new PipelineVertexInputStateCreateInfo
                {
                    SType = StructureType.PipelineVertexInputStateCreateInfo,
                };
                var inputAssembly = new PipelineInputAssemblyStateCreateInfo
                {
                    SType = StructureType.PipelineInputAssemblyStateCreateInfo,
                    Topology = PrimitiveTopology.TriangleList,
                };
                var viewport = new Viewport(0, 0, _extent.Width, _extent.Height, 0, 1);
                var scissor = new Rect2D(new Offset2D(0, 0), _extent);
                var viewportState = new PipelineViewportStateCreateInfo
                {
                    SType = StructureType.PipelineViewportStateCreateInfo,
                    ViewportCount = 1,
                    PViewports = &viewport,
                    ScissorCount = 1,
                    PScissors = &scissor,
                };
                var rasterization = new PipelineRasterizationStateCreateInfo
                {
                    SType = StructureType.PipelineRasterizationStateCreateInfo,
                    PolygonMode = PolygonMode.Fill,
                    CullMode = CullModeFlags.None,
                    FrontFace = FrontFace.CounterClockwise,
                    LineWidth = 1,
                };
                var multisample = new PipelineMultisampleStateCreateInfo
                {
                    SType = StructureType.PipelineMultisampleStateCreateInfo,
                    RasterizationSamples = SampleCountFlags.Count1Bit,
                };
                var colorBlendAttachment = new PipelineColorBlendAttachmentState
                {
                    ColorWriteMask =
                        ColorComponentFlags.RBit |
                        ColorComponentFlags.GBit |
                        ColorComponentFlags.BBit |
                        ColorComponentFlags.ABit,
                };
                var colorBlend = new PipelineColorBlendStateCreateInfo
                {
                    SType = StructureType.PipelineColorBlendStateCreateInfo,
                    AttachmentCount = 1,
                    PAttachments = &colorBlendAttachment,
                };
                var pipelineInfo = new GraphicsPipelineCreateInfo
                {
                    SType = StructureType.GraphicsPipelineCreateInfo,
                    StageCount = 2,
                    PStages = shaderStages,
                    PVertexInputState = &vertexInput,
                    PInputAssemblyState = &inputAssembly,
                    PViewportState = &viewportState,
                    PRasterizationState = &rasterization,
                    PMultisampleState = &multisample,
                    PColorBlendState = &colorBlend,
                    Layout = _pipelineLayout,
                    RenderPass = _renderPass,
                    Subpass = 0,
                };
                Check(
                    _vk.CreateGraphicsPipelines(
                        _device,
                        _pipelineCache,
                        1,
                        &pipelineInfo,
                        null,
                        out _barycentricPipeline),
                    "vkCreateGraphicsPipelines");
                MarkPipelineCacheDirty();
            }
            finally
            {
                SilkMarshal.Free((nint)entryPoint);
                _vk.DestroyShaderModule(_device, fragmentModule, null);
                _vk.DestroyShaderModule(_device, vertexModule, null);
            }
        }

        private ShaderModule _meshTaskModule;
        private ShaderModule _indexedMeshTaskModule;
        private static readonly object MeshTaskModuleGate = new();

        // The generic task stage of task-launched mesh pipelines; pipelines compile on worker threads.
        private ShaderModule RequireMeshTaskModule(bool indexed)
        {
            lock (MeshTaskModuleGate)
            {
                ref var module = ref indexed ? ref _indexedMeshTaskModule : ref _meshTaskModule;
                if (module.Handle == 0)
                {
                    module = CreateShaderModule(SharpEmu.ShaderCompiler.Vulkan.SpirvMeshTask.Create(indexed));
                }

                return module;
            }
        }

        // The task stage's specialization: the program's primitives per group and point list, the device's group limits.
        private void FillTaskSpecialization(MeshTaskLaunchInfo task, SpecializationMapEntry* entries, uint* values,
            ref SpecializationInfo specialization)
        {
            // The task stage divides by it, as the conversion did by its push word.
            if (task.PrimitivesPerGroup == 0)
                throw SubmissionScheduler.Fatal("A task-launched mesh program has no primitives per group.");
            values[0] = task.PrimitivesPerGroup;
            values[1] = task.PointList ? 1u : 0u;
            values[2] = _meshShaderLimits.MaxGroupCountX;
            values[3] = _meshShaderLimits.MaxGroupCountY;
            values[4] = _meshShaderLimits.MaxGroupTotalCount;
            values[5] = task.PackInstances ? 1u : 0u;
            uint[] ids =
            [
                SharpEmu.ShaderCompiler.Vulkan.SpirvMeshTask.SpecPrimitivesPerGroup,
                SharpEmu.ShaderCompiler.Vulkan.SpirvMeshTask.SpecPointList,
                SharpEmu.ShaderCompiler.Vulkan.SpirvMeshTask.SpecMaxGroupCountX,
                SharpEmu.ShaderCompiler.Vulkan.SpirvMeshTask.SpecMaxGroupCountY,
                SharpEmu.ShaderCompiler.Vulkan.SpirvMeshTask.SpecMaxGroupTotalCount,
                SharpEmu.ShaderCompiler.Vulkan.SpirvMeshTask.SpecPackInstances,
            ];
            for (var index = 0; index < ids.Length; index++)
            {
                entries[index] = new SpecializationMapEntry(ids[index], (uint)(index * sizeof(uint)), sizeof(uint));
            }

            specialization = new SpecializationInfo
            {
                MapEntryCount = (uint)ids.Length,
                PMapEntries = entries,
                DataSize = (nuint)(ids.Length * sizeof(uint)),
                PData = values,
            };
        }

        private const int TaskSpecializationValues = 6;

        // The task stage of a task-launched mesh program's pipeline or pre-rasterization part; the graphics prewarm
        // builds the same one. entries and values hold TaskSpecializationValues each and, like specialization, outlive
        // the create info.
        private PipelineShaderStageCreateInfo TaskStageInfo(MeshTaskLaunchInfo task, SpecializationMapEntry* entries, uint* values,
            SpecializationInfo* specialization, byte* entryPoint)
        {
            FillTaskSpecialization(task, entries, values, ref *specialization);
            return new PipelineShaderStageCreateInfo
            {
                SType = StructureType.PipelineShaderStageCreateInfo,
                Stage = ShaderStageFlags.TaskBitExt,
                Module = RequireMeshTaskModule(task.Indexed),
                PName = entryPoint,
                PSpecializationInfo = specialization,
            };
        }

        private ShaderModule CreateShaderModule(byte[] code)
        {
            if (!_supportsShaderClipDistance && RequiresCapability(code, SpirvCapability.ClipDistance))
            {
                throw new NotSupportedException("The shader requires the shaderClipDistance device feature.");
            }
            if (!_supportsShaderCullDistance && RequiresCapability(code, SpirvCapability.CullDistance))
            {
                throw new NotSupportedException("The shader requires the shaderCullDistance device feature.");
            }
            if (!_supportsShaderStencilExport && RequiresCapability(code, SpirvCapability.StencilExportExt))
            {
                throw new NotSupportedException("The shader requires VK_EXT_shader_stencil_export.");
            }
            if (!_supportsShaderViewportIndex && RequiresCapability(code, SpirvCapability.ShaderViewportIndex))
            {
                throw new NotSupportedException("The shader requires the shaderOutputViewportIndex device feature.");
            }
            if (!_supportsFragmentShaderBarycentric && RequiresCapability(code, SpirvCapability.FragmentBarycentricKhr))
            {
                throw new NotSupportedException(
                    "The shader requires the fragmentShaderBarycentric device feature.");
            }
            if (!_supportsShaderResourceMinLod && RequiresCapability(code, SpirvCapability.MinLod))
            {
                throw new NotSupportedException("The shader requires the shaderResourceMinLod device feature.");
            }
            if (!_supportsShaderLayer && RequiresCapability(code, SpirvCapability.ShaderLayer))
            {
                throw new NotSupportedException("The shader requires the shaderOutputLayer device feature.");
            }

            string? dumpPath = null;
            var dumpDirectory = Environment.GetEnvironmentVariable("SHARPEMU_SHADER_SPIRV_DUMP_DIR");
            if (!string.IsNullOrWhiteSpace(dumpDirectory))
            {
                Directory.CreateDirectory(dumpDirectory);

                var sequence = Interlocked.Increment(ref _shaderModuleDumpSequence);
                dumpPath = Path.Combine(dumpDirectory, $"{sequence:D4}.spv");
                File.WriteAllBytes(dumpPath, code);

                _pendingShaderModuleDumpPath = dumpPath;
            }

            try
            {
                fixed (byte* codePointer = code)
                {
                    var createInfo = new ShaderModuleCreateInfo
                    {
                        SType = StructureType.ShaderModuleCreateInfo,
                        CodeSize = (nuint)code.Length,
                        PCode = (uint*)codePointer,
                    };
                    Check(
                        _vk.CreateShaderModule(_device, &createInfo, null, out var module),
                        "vkCreateShaderModule");
                    return module;
                }
            }
            finally
            {
                _pendingShaderModuleDumpPath = null;
            }
        }

        private static bool RequiresCapability(ReadOnlySpan<byte> code, SpirvCapability capability)
        {
            for (var offset = 20; offset + 4 <= code.Length;)
            {
                var header = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(code[offset..]);
                var wordCount = (int)(header >> 16);
                if (wordCount == 0 || wordCount > (code.Length - offset) / 4)
                {
                    throw new InvalidOperationException("The shader contains an invalid SPIR-V instruction.");
                }

                if ((header & 0xFFFF) == (uint)SpirvOp.Capability && wordCount == 2 &&
                    System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(code[(offset + 4)..]) ==
                        (uint)capability)
                {
                    return true;
                }
                offset += wordCount * 4;
            }
            return false;
        }

        // One layout binding per descriptor binding of the stage, at the stage's native binding numbers.
        private static void CollectLayoutBindings(List<DescriptorSetLayoutBinding> bindings, ShaderProgramInfo program, ShaderStage stage) =>
            CollectLayoutBindings(
                bindings,
                program.Bindings ?? throw SubmissionScheduler.Fatal($"The program has no binding layout: hash=0x{program.Hash:X16}."),
                stage);

        private static bool UsesBindlessHeap(ShaderProgramInfo program) => program.Bindings?.UsesBindlessHeap == true;

        // The bindings of the stage before rasterization, collected before any other stage's.
        private static void CollectVertexStageBindings(List<DescriptorSetLayoutBinding> bindings, GraphicsPipelineDescription description)
        {
            CollectLayoutBindings(bindings, description.VertexStage,
                description.Tessellation is not null ? ShaderStage.TessellationEvaluation
                : description.VertexStage.Stage == ShaderStageKind.Mesh ? ShaderStage.Mesh : ShaderStage.Vertex);
            if (description.Tessellation is not null)
            {
                // The control bridge reads the domain stage's runtime data.
                var dataBinding = BindingLayout.NativeBindingIndex(ShaderStage.TessellationEvaluation, DescriptorBindingKind.ShaderData);
                var dataIndex = bindings.FindIndex(binding => binding.Binding == dataBinding);
                if (dataIndex < 0) throw SubmissionScheduler.Fatal("The tessellation pipeline has no runtime data binding.");
                var dataLayout = bindings[dataIndex];
                dataLayout.StageFlags |= ShaderStageFlags.TessellationControlBit;
                bindings[dataIndex] = dataLayout;
            }
        }

        private static void CollectLayoutBindings(List<DescriptorSetLayoutBinding> bindings, BindingLayout layout, ShaderStage stage)
        {
            foreach (var binding in layout.Descriptors)
            {
                bindings.Add(new DescriptorSetLayoutBinding
                {
                    Binding = BindingLayout.NativeBindingIndex(stage, binding.Kind),
                    DescriptorType = DescriptorWriter.DescriptorType(binding),
                    DescriptorCount = DescriptorWriter.DescriptorCount(binding),
                    StageFlags = DescriptorWriter.ShaderStageFlag(stage),
                });
            }
        }

        // The set is pushed when its descriptors fit the device limit, else it comes from the heap.
        private PhysicalDeviceLimits _shaderDescriptorLimits;

        private bool FitsPushDescriptors(List<DescriptorSetLayoutBinding> bindings) =>
            bindings.Sum(static binding => (long)binding.DescriptorCount) <= _maxPushDescriptors;

        private DescriptorSetLayout CreateDescriptorSetLayout(List<DescriptorSetLayoutBinding> bindings, out bool usesPushDescriptors, out DescriptorSetDemand demand) =>
            CreateDescriptorSetLayout(bindings, allowPush: true, out usesPushDescriptors, out demand);

        private DescriptorSetLayout CreateDescriptorSetLayout(List<DescriptorSetLayoutBinding> bindings, bool allowPush, out bool usesPushDescriptors,
            out DescriptorSetDemand demand)
        {
            ShaderDescriptorLimits.Validate(bindings, _shaderDescriptorLimits);
            demand = default;
            foreach (var binding in bindings)
            {
                demand = demand.Add(DescriptorSetDemand.Of(binding.DescriptorType, binding.DescriptorCount));
            }

            usesPushDescriptors = allowPush && FitsPushDescriptors(bindings);
            var bindingArray = bindings.ToArray();
            fixed (DescriptorSetLayoutBinding* bindingPointer = bindingArray)
            {
                var create = new DescriptorSetLayoutCreateInfo
                {
                    SType = StructureType.DescriptorSetLayoutCreateInfo,
                    Flags = usesPushDescriptors ? DescriptorSetLayoutCreateFlags.PushDescriptorBitKhr : 0,
                    BindingCount = (uint)bindingArray.Length,
                    PBindings = bindingArray.Length == 0 ? null : bindingPointer,
                };
                Check(_vk.CreateDescriptorSetLayout(_device, &create, null, out var layout), "vkCreateDescriptorSetLayout");
                return layout;
            }
        }

        // The task stage's own push words (SpirvMeshTask), after the shared push data: in every layout a task-launched mesh
        // pipeline can use when task launches are on.
        private static readonly PushConstantRange TaskPushRange = new()
        {
            StageFlags = ShaderStageFlags.TaskBitExt,
            Offset = SharpEmu.ShaderCompiler.Vulkan.SpirvMeshTask.PushOffsetBytes,
            Size = SharpEmu.ShaderCompiler.Vulkan.SpirvMeshTask.IndexedPushWordCount * 4u,
        };

        // A program that reads bindless heap records also binds the heap as set 1.
        private PipelineLayout CreatePipelineLayout(DescriptorSetLayout setLayout, ShaderStageFlags pushStages, bool bindlessHeap = false)
        {
            var pushRanges = stackalloc PushConstantRange[2];
            pushRanges[0] = new PushConstantRange { StageFlags = pushStages, Offset = 0, Size = PushConstantBytes };
            var pushRangeCount = 1u;
            if (_supportsTaskShader && (pushStages & ShaderStageFlags.MeshBitExt) != 0)
            {
                pushRanges[pushRangeCount++] = TaskPushRange;
            }
            var setLayouts = stackalloc DescriptorSetLayout[2];
            setLayouts[0] = setLayout;
            setLayouts[1] = bindlessHeap ? RequireHeapSetLayout() : default;
            var create = new PipelineLayoutCreateInfo
            {
                SType = StructureType.PipelineLayoutCreateInfo,
                SetLayoutCount = bindlessHeap ? 2u : 1u,
                PSetLayouts = setLayouts,
                PushConstantRangeCount = pushRangeCount,
                PPushConstantRanges = pushRanges,
            };
            Check(_vk.CreatePipelineLayout(_device, &create, null, out var layout), "vkCreatePipelineLayout");
            return layout;
        }

        private PipelineHandle RegisterPipeline(RenderPipelineEntry entry, Action? transferOwnership = null)
        {
            entry.Id = Interlocked.Increment(ref _nextPipelineId);
            _pipelineEntries.TryAdd(entry.Id, entry);
            transferOwnership?.Invoke();
            QueueOptimizedPipeline(entry);
            if (_gpuCommandProfile is not null)
            {
                Console.Error.WriteLine($"[PERF][GPU_PIPELINE] pipeline={entry.Id} vertex=0x{entry.ProfileVertexHash:X16} pixel=0x{entry.ProfilePixelHash:X16} compute=0x{entry.ProfileComputeHash:X16}");
                if (entry.Description is { } description)
                {
                    var parameters = description.StaticParameters;
                    Console.Error.WriteLine($"[PERF][GPU_GRAPHICS_STATE] pipeline={entry.Id} stage={description.VertexStage.Stage} " +
                        $"topology={parameters.Topology} samples={parameters.Samples} sample_shading={parameters.SampleShadingEnable} " +
                        $"cull_front={parameters.CullFront} cull_back={parameters.CullBack} depth_clip={parameters.DepthClipEnable} " +
                        $"color_formats={string.Join(',', description.Rendering.ColorFormats.Take((int)description.Rendering.ColorCount))} " +
                        $"depth_format={description.Rendering.DepthFormat} stencil_format={description.Rendering.StencilFormat}");
                }
            }
            return new PipelineHandle(entry.Id, entry.Layout.Handle, entry.UsesPushDescriptors);
        }

        public PipelineHandle CreateGraphicsPipeline(GraphicsPipelineDescription description)
        {
            using var profileScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.PipelineSetup);
            var entry = CreateGraphicsPipelineEntry(description);
            // Rectangle draws bind a native fill or compatibility variant at draw time.
            if (!entry.RectangleList)
            {
                entry.Pipeline = CreateRenderPipeline(description, description.StaticParameters.Topology, entry.Layout, libraries: entry);
            }

            return RegisterPipeline(entry);
        }

        // The layouts of a graphics pipeline and the entry that holds them, without its pipeline.
        private RenderPipelineEntry CreateGraphicsPipelineEntry(GraphicsPipelineDescription description)
        {
            if (description.Rendering.ColorCount > _maxColorAttachments)
            {
                throw SubmissionScheduler.Fatal($"The draw binds more color attachments than the device supports: count={description.Rendering.ColorCount} max={_maxColorAttachments}.");
            }

            if (description.StaticParameters.ProvokingVertexLast)
            {
                ValidateLastProvokingVertex(description);
            }

            // With libraries every pixel module reads its bindings from set 2 (CreateShaderModule), so every pipeline is laid
            // out for them, a tessellated one too (LinkOrBuildGraphicsPipeline).
            if (_graphicsPipelineLibraries)
            {
                return CreateLibraryPipelineEntry(description);
            }

            var bindings = new List<DescriptorSetLayoutBinding>();
            CollectVertexStageBindings(bindings, description);
            if (description.PixelStage is { } pixelStage)
            {
                CollectLayoutBindings(bindings, pixelStage, ShaderStage.Pixel);
            }

            var setLayout = CreateDescriptorSetLayout(bindings, out var usesPushDescriptors, out var demand);
            var bindlessHeap = UsesBindlessHeap(description.VertexStage) ||
                (description.PixelStage is { } heapPixelStage && UsesBindlessHeap(heapPixelStage));
            return new RenderPipelineEntry
            {
                SetLayout = setLayout,
                Demand = demand,
                Layout = CreatePipelineLayout(setLayout,
                    (description.VertexStage.Stage == ShaderStageKind.Mesh
                        ? ShaderStageFlags.MeshBitExt : ShaderStageFlags.VertexBit) |
                    ShaderStageFlags.FragmentBit |
                    (description.Tessellation is null ? 0 : ShaderStageFlags.TessellationControlBit | ShaderStageFlags.TessellationEvaluationBit), bindlessHeap),
                UsesPushDescriptors = usesPushDescriptors,
                UsesBindlessHeap = bindlessHeap,
                Description = description,
                ProfileVertexHash = description.VertexStage.Hash,
                ProfilePixelHash = description.PixelStage?.Hash ?? 0,
            };
        }

        private void ValidateLastProvokingVertex(GraphicsPipelineDescription description)
        {
            if (!_supportsLastProvokingVertex)
                throw SubmissionScheduler.Fatal("The last provoking vertex requires VK_EXT_provoking_vertex with provokingVertexLast and provokingVertexModePerPipeline.");

            var topology = description.StaticParameters.Topology;
            if (topology == PrimitiveTopology.PatchList)
                throw SubmissionScheduler.Fatal("The last provoking vertex is unsupported with guest rectangle or tessellation patches.");

            if (description.PixelInfo is not { } pixel)
                return;

            if (!_supportsPerVertexPixelInputs && pixel.CustomInterpolationMask != 0)
                throw SubmissionScheduler.Fatal("The last provoking vertex with custom pixel interpolation requires per-vertex fragment inputs.");

            // Vulkan can reorder raw inputs for strips and fans in last-vertex mode. For PS5 pixel programs
            // compiled for this mode the translator has already checked explicit flat reads.
            if (_barycentricModules.GetValueOrDefault(description.PixelProgram.Module) &&
                (topology is PrimitiveTopology.TriangleStrip or PrimitiveTopology.TriangleFan ||
                 description.VertexStage.Stage == ShaderStageKind.Mesh ||
                 (description.PixelStage?.PixelProvokingVertexLast != true && pixel.InterpolatorSettings.Any(value => (value & 0x400u) != 0))))
            {
                throw SubmissionScheduler.Fatal($"The last provoking vertex with explicit per-vertex pixel interpolation is unsupported for this draw: topology={topology}, shader=0x{description.PixelStage?.Hash ?? 0:X16}.");
            }
        }

        internal abstract class PendingPipeline
        {
            public Task<Pipeline> Compile = Task.FromResult(default(Pipeline));
            public long StartTimestamp;
            public long CompileMilliseconds;
            public volatile bool Awaited;
            public TaskCompletionSource? Slot;
        }

        // One graphics pipeline whose vkCreateGraphicsPipelines call runs on a worker thread. The command stream prepares
        // its layouts, its entry and its pipeline cache source before the compile starts, and registers the pipeline once
        // the compile is done (TryCreateGraphicsPipeline).
        internal sealed class PendingGraphicsPipeline : PendingPipeline
        {
            public required RenderPipelineEntry Entry;
            public required Lazy<PipelineCache>? CacheSource;
            public required string Stages;
            public required string SpirvBytes;
        }

        private readonly Dictionary<GraphicsPipelineDescription, PendingGraphicsPipeline> _pendingGraphicsPipelines =
            new(ReferenceEqualityComparer.Instance);

        // A host shader compiler can spend seconds on one large translated pixel shader, and a game entering a new area
        // asks for dozens. Graphics pipelines are built on worker threads, and the draw waits for its pipeline outside the
        // pipeline cache's lock (WaitForGraphicsPipeline), so the next draws' programs are translated meanwhile and their
        // pixel stage parts compile beside it (PixelProgramCreated). SHARPEMU_ASYNC_GRAPHICS_PIPELINES=0 builds them on the
        // command stream. Resolve workers create pipelines concurrently, so the pending compiles are read and changed under
        // their own lock.
        private static readonly bool _asyncGraphicsPipelines =
            Environment.GetEnvironmentVariable("SHARPEMU_ASYNC_GRAPHICS_PIPELINES") != "0";

        // The command stream waits here, outside the pipeline cache's lock, for a compile TryCreateGraphicsPipeline left
        // running; the next TryCreateGraphicsPipeline takes the pipeline.
        public void WaitForGraphicsPipeline(GraphicsPipelineDescription description)
        {
            PendingGraphicsPipeline? pending;
            lock (_pendingGraphicsPipelines)
            {
                if (!_pendingGraphicsPipelines.TryGetValue(description, out pending) || pending.Compile.IsCompleted)
                {
                    return;
                }
            }

            pending.Awaited = true;
            using var waitScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.GraphicsPipelineDriver);
            using var stall = HostCompileStall.Shared.Begin();
            // A failed compile throws when its pipeline is taken.
            HostWindowPump.Wait(pending.Compile);
        }

        public bool TryCreateGraphicsPipeline(GraphicsPipelineDescription description, out PipelineHandle handle)
        {
            lock (_pendingGraphicsPipelines)
            {
                return TryCreateGraphicsPipelineCore(description, out handle);
            }
        }

        private bool TryCreateGraphicsPipelineCore(GraphicsPipelineDescription description, out PipelineHandle handle)
        {
            if (_pendingGraphicsPipelines.TryGetValue(description, out var pending))
            {
                return TryTakeGraphicsPipeline(description, pending, out handle);
            }

            // On a device without rectangle fill or geometry expansion the direct draw's vertex count chooses a list or
            // strip, so a rectangle list builds its pipeline at draw time (BindRectangleListVariant, BindNativeRectangleList).
            // Otherwise the rectangle pipeline is known at lookahead time. Without asynchronous compiles, the draw waits for
            // this one as it waits for an asynchronous one.
            if (!_asyncGraphicsPipelines ||
                (description.Tessellation is null && description.StaticParameters.Topology == PrimitiveTopology.PatchList &&
                 !_supportsFillRectangle && !_supportsRectangleGeometry))
            {
                using var stall = HostCompileStall.Shared.Begin();
                handle = CreateGraphicsPipeline(description);
                return true;
            }

            RenderPipelineEntry entry;
            using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.PipelineSetup))
            {
                entry = CreateGraphicsPipelineEntry(description);
            }

            var vertexModule = description.VertexProgram.Module;
            var pixelModule = description.PixelStage is null ? 0 : description.PixelProgram.Module;
            var started = new PendingGraphicsPipeline
            {
                Entry = entry,
                CacheSource = GetGuestPipelineCacheSource(GraphicsCacheKey(description.VertexStage.Hash,
                    description.PixelStage?.Hash ?? 0, vertexModule, pixelModule)),
                Stages = $"vs=0x{description.VertexStage.Hash:X16} ps=0x{description.PixelStage?.Hash ?? 0:X16}",
                SpirvBytes = pixelModule == 0 ? $"{SpirvBytesOf(vertexModule)}" : $"{SpirvBytesOf(vertexModule)}/{SpirvBytesOf(pixelModule)}",
                StartTimestamp = Stopwatch.GetTimestamp(),
            };
            var topology = description.StaticParameters.Topology;
            started.Compile = TakeCompiler(started).ContinueWith(
                _ =>
                {
                    var compileStart = Stopwatch.GetTimestamp();
                    try
                    {
                        return entry.RectangleList
                            ? CreateNativeRectanglePipeline(entry, started)
                            : CreateRenderPipeline(description, topology, entry.Layout, worker: started, libraries: entry);
                    }
                    finally
                    {
                        Interlocked.Exchange(ref started.CompileMilliseconds, (long)Stopwatch.GetElapsedTime(compileStart).TotalMilliseconds);
                        ReleaseCompiler(graphics: true);
                    }
                },
                CancellationToken.None,
                TaskContinuationOptions.LongRunning,
                TaskScheduler.Default);
            _pendingGraphicsPipelines.Add(description, started);
            return TryTakeGraphicsPipeline(description, started, out handle);
        }

        // Takes a finished compile: reports and names the pipeline and registers its entry. False while the compile runs.
        private bool TryTakeGraphicsPipeline(GraphicsPipelineDescription description, PendingGraphicsPipeline pending, out PipelineHandle handle)
        {
            if (!pending.Compile.IsCompleted)
            {
                handle = default;
                return false;
            }

            var pipeline = pending.Compile.GetAwaiter().GetResult();
            ReportPipelineCreation(
                Interlocked.Read(ref pending.CompileMilliseconds),
                "graphics-async",
                $"{pending.Stages} waited_ms={(long)Stopwatch.GetElapsedTime(pending.StartTimestamp).TotalMilliseconds}",
                pending.SpirvBytes);
            MarkPipelineCacheDirty();
            Interlocked.Increment(ref _perfPipelineCreations);
            SetDebugName(ObjectType.Pipeline, pipeline.Handle,
                $"SharpEmu graphics {pending.Stages} colors={description.StaticParameters.ColorCount}");
            if (pending.Entry.RectangleList) pending.Entry.RectangleVariant = pipeline;
            else pending.Entry.Pipeline = pipeline;
            handle = RegisterPipeline(pending.Entry, () => _pendingGraphicsPipelines.Remove(description));
            return true;
        }

        internal Pipeline CreateNativeRectanglePipeline(RenderPipelineEntry entry, PendingGraphicsPipeline? worker = null) =>
            CreateRenderPipeline(entry.Description!, PrimitiveTopology.TriangleList, entry.Layout,
                _supportsFillRectangle ? PolygonMode.FillRectangleNV : PolygonMode.Fill,
                expandRectangles: !_supportsFillRectangle, worker: worker, libraries: entry);

        private static StencilOpState ToVkStencilOpState(in StencilOperations operations) => new()
        {
            FailOp = operations.FailOperation,
            PassOp = operations.PassOperation,
            DepthFailOp = operations.DepthFailOperation,
            CompareOp = operations.Compare,
        };

        // The host format of each attribute, narrowed to the components the program fetches.
        private static void BuildVertexAttributes(
            GraphicsPipelineDescription description,
            VertexInputAttributeDescription[] attributes,
            VertexInputBindingDescription[] bindings)
        {
            var vertexInput = description.VertexInput;
            var info = description.VertexInfo;
            for (var binding = 0; binding < vertexInput.BindingCount; binding++)
            {
                bindings[binding] = new VertexInputBindingDescription
                {
                    Binding = (uint)binding,
                    Stride = vertexInput.Bindings[binding].Stride,
                    InputRate = vertexInput.Bindings[binding].Instance ? VertexInputRate.Instance : VertexInputRate.Vertex,
                };
            }

            for (var index = 0; index < vertexInput.AttributeCount; index++)
            {
                var resource = info.Attributes[index];
                var descriptor = resource.Descriptor;
                var compiledComponents = description.VertexStage.VertexFetchComponents[index];
                var usedComponents = compiledComponents > 0 ? compiledComponents : (uint)resource.RegisterCount;
                var format = VertexAttributeFormats.Resolve(in descriptor, usedComponents, out var attributeSize);
                if (descriptor.OutOfBounds != 0 && Interlocked.Exchange(ref _vertexOutOfBoundsLines, 1) == 0)
                {
                    Console.Error.WriteLine($"[LOADER][INFO] vertex_input accepted the out-of-bounds mode {descriptor.OutOfBounds} of an attribute buffer");
                }

                if (descriptor.AddThreadId)
                {
                    throw SubmissionScheduler.Fatal($"A vertex attribute buffer adds the thread index: attribute={index} hash=0x{description.VertexStage.Hash:X16}.");
                }

                if (descriptor.SwizzleEnabled)
                {
                    throw SubmissionScheduler.Fatal($"A vertex attribute buffer is swizzled: attribute={index} hash=0x{description.VertexStage.Hash:X16}.");
                }

                CheckVertexSwizzle(in descriptor, (int)usedComponents, attributeSize, index);
                attributes[index] = new VertexInputAttributeDescription
                {
                    Location = (uint)index,
                    Binding = vertexInput.Attributes[index].Binding,
                    Format = format,
                    Offset = vertexInput.Attributes[index].Offset,
                };
            }
        }

        private static uint DestinationSelect(uint x, uint y = 0, uint z = 0, uint w = 0) => x | (y << 3) | (z << 6) | (w << 9);

        // A destination select the fixed-function fetch cannot apply is logged once and accepted.
        private static void CheckVertexSwizzle(in BufferDescriptorWords descriptor, int fetchedComponents, uint attributeSize, int index)
        {
            uint swizzle;
            uint expected;
            var supported = true;
            switch (fetchedComponents)
            {
                case 1:
                    swizzle = descriptor.DestinationSelectX;
                    expected = DestinationSelect(4);
                    supported = swizzle == expected;
                    break;
                case 2:
                    swizzle = descriptor.DestinationSelectXY;
                    expected = attributeSize == 1 ? DestinationSelect(4, 0) : DestinationSelect(4, 5);
                    supported = swizzle == expected;
                    break;
                case 3:
                    swizzle = descriptor.DestinationSelectXYZ;
                    expected = attributeSize switch
                    {
                        1 => DestinationSelect(4, 0, 0),
                        2 => DestinationSelect(4, 5, 0),
                        _ => DestinationSelect(4, 5, 6),
                    };
                    supported = swizzle == expected;
                    break;
                case 4:
                    swizzle = descriptor.DestinationSelectXYZW;
                    switch (attributeSize)
                    {
                        case 1:
                            expected = DestinationSelect(4, 0, 0, 1);
                            supported = swizzle == expected;
                            break;
                        case 2:
                            expected = DestinationSelect(4, 5, 0, 1);
                            supported = swizzle == expected;
                            break;
                        case 3:
                            expected = DestinationSelect(4, 5, 6, 1);
                            supported = swizzle == expected || swizzle == DestinationSelect(4, 5, 6, 0);
                            break;
                        default:
                            expected = DestinationSelect(4, 5, 6, 7);
                            supported = swizzle == expected || swizzle == DestinationSelect(4, 5, 6, 1) || swizzle == DestinationSelect(4, 5, 6, 0);
                            break;
                    }

                    break;
                default:
                    throw SubmissionScheduler.Fatal($"A vertex attribute fetch uses an invalid component count: attribute={index} components={fetchedComponents}.");
            }

            if (!supported && Interlocked.Exchange(ref _vertexSwizzleLines, 1) == 0)
            {
                Console.Error.WriteLine(
                    $"[LOADER][INFO] vertex_input accepted an unsupported destination select attribute={index} size={attributeSize} " +
                    $"components={fetchedComponents} swizzle=0x{swizzle:X3} expected=0x{expected:X3}");
            }
        }

        private PolygonMode PolygonModeOf(PipelineStaticParameters parameters)
        {
            var polygonMode = parameters.PolygonMode;
            if (polygonMode == PolygonMode.Fill || _supportsFillModeNonSolid)
            {
                return polygonMode;
            }

            if (Interlocked.Exchange(ref _warnedFillModeNonSolid, 1) == 0)
            {
                Console.Error.WriteLine(
                    $"[GPU][WARN] The device lacks fillModeNonSolid; draws with the {polygonMode} polygon mode rasterize filled.");
            }

            return PolygonMode.Fill;
        }

        private static CullModeFlags CullModeOf(PipelineStaticParameters parameters) =>
            (parameters.CullBack ? CullModeFlags.BackBit : 0) | (parameters.CullFront ? CullModeFlags.FrontBit : 0);

        private static FrontFace FrontFaceOf(PipelineStaticParameters parameters) =>
            parameters.FrontFaceClockwise ? FrontFace.Clockwise : FrontFace.CounterClockwise;

        // One graphics pipeline for dynamic rendering: the attachment formats travel in the create info.
        // With worker (a compile TryCreateGraphicsPipeline started), this runs on a compiler thread: the pipeline cache comes
        // from the source the command stream resolved, and the command stream reports and names the pipeline when it takes it.
        // A prewarm pipeline is built in the device pipeline cache and returned unreported.
        internal Pipeline CreateRenderPipeline(GraphicsPipelineDescription description, PrimitiveTopology topology, PipelineLayout layout,
            PolygonMode polygonMode = PolygonMode.Fill, bool expandRectangles = false, PendingGraphicsPipeline? worker = null,
            RenderPipelineEntry? libraries = null, bool prewarm = false)
        {
            var parameters = description.StaticParameters;
            var rendering = description.Rendering;
            var vertexModule = new ShaderModule(description.VertexProgram.Module);
            var pixelModule = description.PixelStage is null ? default : new ShaderModule(description.PixelProgram.Module);
            if (vertexModule.Handle == 0 || (description.PixelStage is not null && pixelModule.Handle == 0))
            {
                throw SubmissionScheduler.Fatal($"A graphics pipeline stage has no module: vertex=0x{vertexModule.Handle:X} pixel=0x{pixelModule.Handle:X}.");
            }

            ShaderModule rectangleModule = default;
            ShaderModule rectangleVertexModule = default;
            ShaderModule rectanglePixelModule = default;
            var entryPoint = (byte*)SilkMarshal.StringToPtr("main");
            try
            {
                if (expandRectangles)
                {
                    var geometryCode = RectangleGeometryShader.Create(_rectangleStageCode[vertexModule.Handle],
                        pixelModule.Handle == 0 ? null : _rectangleStageCode[pixelModule.Handle], out var vertexCode, out var pixelCode);
                    rectangleModule = CreateShaderModule(geometryCode);
                    rectangleVertexModule = CreateShaderModule(vertexCode);
                    if (pixelCode is not null) rectanglePixelModule = CreateShaderModule(pixelCode);
                }
                var shaderStages = stackalloc PipelineShaderStageCreateInfo[5];
                var taskEntries = stackalloc SpecializationMapEntry[TaskSpecializationValues];
                var taskValues = stackalloc uint[TaskSpecializationValues];
                var taskSpecialization = new SpecializationInfo();
                var stageCount = 1u;
                shaderStages[0] = VertexStageInfo(description.VertexStage.Stage == ShaderStageKind.Mesh,
                    expandRectangles ? rectangleVertexModule : vertexModule, entryPoint);
                var tessellationState = new PipelineTessellationStateCreateInfo
                {
                    SType = StructureType.PipelineTessellationStateCreateInfo,
                    PatchControlPoints = description.Tessellation?.InputControlPoints ?? 0,
                };
                if (description.Tessellation is { } tessellation)
                {
                    if (topology != PrimitiveTopology.PatchList || tessellation.InputControlPoints is 0 or > 32 ||
                        tessellation.Control.Module == 0 || tessellation.Evaluation.Module == 0)
                    {
                        throw SubmissionScheduler.Fatal("Invalid native tessellation pipeline stages or patch size.");
                    }

                    shaderStages[stageCount++] = new PipelineShaderStageCreateInfo
                    {
                        SType = StructureType.PipelineShaderStageCreateInfo,
                        Stage = ShaderStageFlags.TessellationControlBit,
                        Module = new ShaderModule(tessellation.Control.Module),
                        PName = entryPoint,
                    };
                    shaderStages[stageCount++] = new PipelineShaderStageCreateInfo
                    {
                        SType = StructureType.PipelineShaderStageCreateInfo,
                        Stage = ShaderStageFlags.TessellationEvaluationBit,
                        Module = new ShaderModule(tessellation.Evaluation.Module),
                        PName = entryPoint,
                    };
                }

                if (rectangleModule.Handle != 0)
                {
                    shaderStages[stageCount++] = new PipelineShaderStageCreateInfo
                    {
                        SType = StructureType.PipelineShaderStageCreateInfo,
                        Stage = ShaderStageFlags.GeometryBit,
                        Module = rectangleModule,
                        PName = entryPoint,
                    };
                }
                if (pixelModule.Handle != 0)
                {
                    shaderStages[stageCount++] = new PipelineShaderStageCreateInfo
                    {
                        SType = StructureType.PipelineShaderStageCreateInfo,
                        Stage = ShaderStageFlags.FragmentBit,
                        Module = expandRectangles ? rectanglePixelModule : pixelModule,
                        PName = entryPoint,
                    };
                }

                // A task-launched mesh program takes the generic task stage, last, specialized for this program.
                if (description.VertexStage.MeshTask is { } task)
                {
                    if (!_supportsTaskShader || expandRectangles || description.VertexStage.Stage != ShaderStageKind.Mesh)
                    {
                        throw SubmissionScheduler.Fatal("A task-launched mesh program needs task shaders and a mesh pipeline.");
                    }

                    shaderStages[stageCount++] = TaskStageInfo(task, taskEntries, taskValues, &taskSpecialization, entryPoint);
                }

                var vertexBindings = new VertexInputBindingDescription[description.VertexInput.BindingCount];
                var vertexAttributes = new VertexInputAttributeDescription[description.VertexInput.AttributeCount];
                BuildVertexAttributes(description, vertexAttributes, vertexBindings);
                var colorCount = (int)parameters.ColorCount;
                var blends = new PipelineColorBlendAttachmentState[colorCount];
                for (var index = 0; index < colorCount; index++)
                {
                    var mask = parameters.GetColorMask(index);
                    if ((mask & ~0xFu) != 0)
                    {
                        throw SubmissionScheduler.Fatal($"A color write mask has unknown bits: attachment={index} mask=0x{mask:X}.");
                    }

                    var separateAlpha = parameters.GetSeparateAlphaBlend(index);
                    var blendEnabled = parameters.BlendsAttachment(index, rendering.ColorFormats[index]);
                    var dualSource = blendEnabled &&
                        (parameters.GetColorSourceBlend(index) is >= 15 and <= 18 ||
                         parameters.GetColorDestinationBlend(index) is >= 15 and <= 18 ||
                         (separateAlpha && (parameters.GetAlphaSourceBlend(index) is >= 15 and <= 18 ||
                                            parameters.GetAlphaDestinationBlend(index) is >= 15 and <= 18)));
                    if (dualSource && (!_supportsDualSourceBlend ||
                        (uint)colorCount > _shaderDescriptorLimits.MaxFragmentDualSrcAttachments))
                    {
                        throw SubmissionScheduler.Fatal("The device cannot support the requested dual-source blend attachments.");
                    }
                    blends[index] = new PipelineColorBlendAttachmentState
                    {
                        ColorWriteMask = RecordingHost.ToVkColorWriteMask(mask),
                        BlendEnable = blendEnabled,
                        SrcColorBlendFactor = RecordingHost.ToVkBlendFactor(parameters.GetColorSourceBlend(index)),
                        DstColorBlendFactor = RecordingHost.ToVkBlendFactor(parameters.GetColorDestinationBlend(index)),
                        ColorBlendOp = RecordingHost.ToVkBlendOp(parameters.GetColorBlendFunction(index)),
                        SrcAlphaBlendFactor = RecordingHost.ToVkBlendFactor(separateAlpha ? parameters.GetAlphaSourceBlend(index) : parameters.GetColorSourceBlend(index)),
                        DstAlphaBlendFactor = RecordingHost.ToVkBlendFactor(separateAlpha ? parameters.GetAlphaDestinationBlend(index) : parameters.GetColorDestinationBlend(index)),
                        AlphaBlendOp = RecordingHost.ToVkBlendOp(separateAlpha ? parameters.GetAlphaBlendFunction(index) : parameters.GetColorBlendFunction(index)),
                    };
                }

                // A caller asking for plain fill takes the guest's polygon mode; rectangle fill stays as asked.
                if (polygonMode == PolygonMode.Fill)
                {
                    polygonMode = PolygonModeOf(parameters);
                }

                var colorFormats = new Format[colorCount];
                Array.Copy(rendering.ColorFormats, colorFormats, colorCount);
                fixed (VertexInputBindingDescription* bindingPointer = vertexBindings)
                fixed (VertexInputAttributeDescription* attributePointer = vertexAttributes)
                fixed (PipelineColorBlendAttachmentState* blendPointer = blends)
                fixed (Format* colorFormatPointer = colorFormats)
                {
                    var vertexInput = new PipelineVertexInputStateCreateInfo
                    {
                        SType = StructureType.PipelineVertexInputStateCreateInfo,
                        VertexBindingDescriptionCount = (uint)vertexBindings.Length,
                        PVertexBindingDescriptions = vertexBindings.Length == 0 ? null : bindingPointer,
                        VertexAttributeDescriptionCount = (uint)vertexAttributes.Length,
                        PVertexAttributeDescriptions = vertexAttributes.Length == 0 ? null : attributePointer,
                    };
                    var inputAssembly = new PipelineInputAssemblyStateCreateInfo
                    {
                        SType = StructureType.PipelineInputAssemblyStateCreateInfo,
                        Topology = topology,
                        PrimitiveRestartEnable = parameters.PrimitiveRestartEnable,
                    };
                    var depthClipControl = new PipelineViewportDepthClipControlCreateInfoEXT
                    {
                        SType = StructureType.PipelineViewportDepthClipControlCreateInfoExt,
                        NegativeOneToOne = parameters.NegativeOneToOne,
                    };
                    var viewportState = new PipelineViewportStateCreateInfo
                    {
                        SType = StructureType.PipelineViewportStateCreateInfo,
                        PNext = _supportsDepthClipControl ? &depthClipControl : null,
                        ViewportCount = 1,
                        ScissorCount = 1,
                    };
                    var overRasterization = new PipelineRasterizationConservativeStateCreateInfoEXT
                    {
                        SType = StructureType.PipelineRasterizationConservativeStateCreateInfoExt,
                        ConservativeRasterizationMode = ConservativeRasterizationModeEXT.OverestimateExt,
                    };
                    var overRasterize = parameters.OverRasterize && _supportsConservativeRasterization ? &overRasterization : null;
                    var provokingVertex = new PipelineRasterizationProvokingVertexStateCreateInfoEXT
                    {
                        SType = StructureType.PipelineRasterizationProvokingVertexStateCreateInfoExt,
                        PNext = overRasterize,
                        ProvokingVertexMode = ProvokingVertexModeEXT.LastVertexExt,
                    };
                    var depthClip = new PipelineRasterizationDepthClipStateCreateInfoEXT
                    {
                        SType = StructureType.PipelineRasterizationDepthClipStateCreateInfoExt,
                        PNext = parameters.ProvokingVertexLast ? &provokingVertex : overRasterize,
                        DepthClipEnable = parameters.DepthClipEnable,
                    };
                    var rasterization = new PipelineRasterizationStateCreateInfo
                    {
                        SType = StructureType.PipelineRasterizationStateCreateInfo,
                        PNext = _supportsDepthClipEnable ? &depthClip : depthClip.PNext,
                        DepthClampEnable = _supportsGuestDepthClamp,
                        PolygonMode = polygonMode,
                        CullMode = CullModeOf(parameters),
                        FrontFace = FrontFaceOf(parameters),
                        LineWidth = 1,
                    };
                    var multisample = new PipelineMultisampleStateCreateInfo
                    {
                        SType = StructureType.PipelineMultisampleStateCreateInfo,
                        SampleShadingEnable = parameters.SampleShadingEnable,
                        RasterizationSamples = PipelineStaticParameters.VulkanRasterizationSamples(parameters.Samples),
                        MinSampleShading = 1f,
                        AlphaToCoverageEnable = parameters.AlphaToCoverageEnable,
                    };
                    var colorBlend = new PipelineColorBlendStateCreateInfo
                    {
                        SType = StructureType.PipelineColorBlendStateCreateInfo,
                        LogicOp = LogicOp.Copy,
                        AttachmentCount = (uint)blends.Length,
                        PAttachments = blends.Length == 0 ? null : blendPointer,
                    };
                    var depthStencil = new PipelineDepthStencilStateCreateInfo
                    {
                        SType = StructureType.PipelineDepthStencilStateCreateInfo,
                        DepthBoundsTestEnable = _supportsDepthBounds && parameters.DepthBoundsTestEnable,
                        StencilTestEnable = parameters.StencilTestEnable,
                        Front = ToVkStencilOpState(parameters.StencilFront),
                        Back = ToVkStencilOpState(parameters.StencilBack),
                        MinDepthBounds = 0f,
                        MaxDepthBounds = 1f,
                    };
                    var baseStates = BaseDynamicStates;
                    var dynamicStates = stackalloc DynamicState[baseStates.Length + 1];
                    for (var index = 0; index < baseStates.Length; index++)
                    {
                        dynamicStates[index] = baseStates[index];
                    }

                    var dynamicStateCount = (uint)baseStates.Length;
                    var baseDynamicStateCount = dynamicStateCount;
                    // Last so a pipeline without color attachments can leave it out.
                    if (_colorWriteEnableApi is not null && colorCount != 0)
                    {
                        dynamicStates[dynamicStateCount++] = DynamicState.ColorWriteEnableExt;
                    }

                    var dynamicState = new PipelineDynamicStateCreateInfo
                    {
                        SType = StructureType.PipelineDynamicStateCreateInfo,
                        DynamicStateCount = dynamicStateCount,
                        PDynamicStates = dynamicStates,
                    };
                    var baseDynamicState = dynamicState with { DynamicStateCount = baseDynamicStateCount };
                    var renderingInfo = new PipelineRenderingCreateInfo
                    {
                        SType = StructureType.PipelineRenderingCreateInfo,
                        ColorAttachmentCount = (uint)colorCount,
                        PColorAttachmentFormats = colorCount == 0 ? null : colorFormatPointer,
                        DepthAttachmentFormat = rendering.DepthFormat,
                        StencilAttachmentFormat = rendering.StencilFormat,
                    };
                    // Color attachments with fewer samples than the depth attachment (mixed samples extensions);
                    // the library parts take the chain with renderingInfo, so the info follows it.
                    var colorSamples = stackalloc SampleCountFlags[Math.Max(colorCount, 1)];
                    var mixedSamples = parameters.ColorSamples != 0 && colorCount != 0;
                    var sampleCountInfo = default(AttachmentSampleCountInfoAMD);
                    if (mixedSamples)
                    {
                        for (var index = 0; index < colorCount; index++)
                        {
                            colorSamples[index] = ImageDescription.VulkanSampleCount(parameters.ColorSamples);
                        }

                        sampleCountInfo = new AttachmentSampleCountInfoAMD
                        {
                            SType = StructureType.AttachmentSampleCountInfoAmd,
                            ColorAttachmentCount = (uint)colorCount,
                            PColorAttachmentSamples = colorSamples,
                            // The depth attachment is bound even when this draw does not test depth.
                            DepthStencilAttachmentSamples =
                                rendering.DepthFormat != Format.Undefined || rendering.StencilFormat != Format.Undefined
                                    ? ImageDescription.VulkanSampleCount(parameters.Samples)
                                    : 0,
                        };
                        renderingInfo.PNext = &sampleCountInfo;
                    }

                    var pipelineInfo = new GraphicsPipelineCreateInfo
                    {
                        SType = StructureType.GraphicsPipelineCreateInfo,
                        PNext = &renderingInfo,
                        StageCount = stageCount,
                        PStages = shaderStages,
                        PVertexInputState = description.VertexStage.Stage == ShaderStageKind.Mesh ? null : &vertexInput,
                        PInputAssemblyState = description.VertexStage.Stage == ShaderStageKind.Mesh ? null : &inputAssembly,
                        PTessellationState = description.Tessellation is null ? null : &tessellationState,
                        PViewportState = &viewportState,
                        PRasterizationState = &rasterization,
                        PMultisampleState = &multisample,
                        PDepthStencilState = parameters.WithDepth ? &depthStencil : null,
                        PColorBlendState = &colorBlend,
                        PDynamicState = &dynamicState,
                        Layout = layout,
                    };
                    var reportStart = Stopwatch.GetTimestamp();
                    var cache = prewarm ? _pipelineCache
                        : worker is not null ? ResolveGuestPipelineCache(worker.CacheSource)
                        : GetGuestPipelineCache(GraphicsCacheKey(description.VertexStage.Hash,
                            description.PixelStage?.Hash ?? 0, vertexModule.Handle, pixelModule.Handle));
                    Result creationResult;
                    Pipeline pipeline;
                    double creationMilliseconds;
                    if (worker is not null)
                    {
                        creationResult = LinkOrBuildGraphicsPipeline(libraries, description, expandRectangles, &pipelineInfo,
                            &baseDynamicState, cache, out pipeline, out creationMilliseconds);
                    }
                    else
                    {
                        using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.GraphicsPipelineDriver))
                        {
                            creationResult = LinkOrBuildGraphicsPipeline(libraries, description, expandRectangles, &pipelineInfo,
                                &baseDynamicState, cache, out pipeline, out creationMilliseconds);
                        }
                    }
                    if (RenderPhaseProfile.Enabled && !prewarm)
                    {
                        Console.Error.WriteLine($"[PERF][PIPELINE_DRIVER] kind=graphics stage={description.VertexStage.Stage} vertex=0x{description.VertexStage.Hash:X16} pixel=0x{description.PixelStage?.Hash ?? 0:X16} topology={topology} driver_ms={creationMilliseconds:F3} result={creationResult}");
                    }
                    Check(creationResult,
                        $"vkCreateGraphicsPipelines(rendering vs=0x{description.VertexStage.Hash:X16} ps=0x{description.PixelStage?.Hash ?? 0:X16})");
                    if (worker is not null || prewarm)
                    {
                        return pipeline;
                    }

                    ReportPipelineCreation(
                        (long)Stopwatch.GetElapsedTime(reportStart).TotalMilliseconds,
                        "graphics",
                        $"vs=0x{description.VertexStage.Hash:X16} ps=0x{description.PixelStage?.Hash ?? 0:X16}",
                        string.Join(
                            '/',
                            Enumerable
                                .Range(0, (int)stageCount)
                                .Select(index => SpirvBytesOf(shaderStages[index].Module.Handle))));
                    MarkPipelineCacheDirty();
                    Interlocked.Increment(ref _perfPipelineCreations);
                    SetDebugName(
                        ObjectType.Pipeline,
                        pipeline.Handle,
                        $"SharpEmu graphics vs=0x{description.VertexStage.Hash:X16} ps=0x{description.PixelStage?.Hash ?? 0:X16} colors={colorCount}");
                    return pipeline;
                }
            }
            finally
            {
                if (rectangleModule.Handle != 0) _vk.DestroyShaderModule(_device, rectangleModule, null);
                if (rectangleVertexModule.Handle != 0) _vk.DestroyShaderModule(_device, rectangleVertexModule, null);
                if (rectanglePixelModule.Handle != 0) _vk.DestroyShaderModule(_device, rectanglePixelModule, null);
                SilkMarshal.Free((nint)entryPoint);
            }
        }

        public PipelineHandle CreateComputePipeline(ComputePipelineDescription description)
        {
            using var profileScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.PipelineSetup);
            var bindings = new List<DescriptorSetLayoutBinding>();
            CollectLayoutBindings(bindings, description.Stage, ShaderStage.Compute);
            var setLayout = CreateDescriptorSetLayout(bindings, out var usesPushDescriptors, out var demand);
            var bindlessHeap = UsesBindlessHeap(description.Stage);
            var layout = CreatePipelineLayout(setLayout, ShaderStageFlags.ComputeBit, bindlessHeap);
            var computeModule = new ShaderModule(description.Stage.ComputeModule?.Value ?? description.Program.Module);
            if (computeModule.Handle == 0)
            {
                throw SubmissionScheduler.Fatal($"The compute pipeline has no module: hash=0x{description.Stage.Hash:X16}.");
            }

            RequireComputeModule(description);

            var entryPoint = (byte*)SilkMarshal.StringToPtr("main");
            Pipeline pipeline;
            try
            {
                var pin = ComputeRequiredSubgroupSize(description.Input);
                var requiredSubgroupSize = new PipelineShaderStageRequiredSubgroupSizeCreateInfo
                {
                    SType = StructureType.PipelineShaderStageRequiredSubgroupSizeCreateInfo,
                    RequiredSubgroupSize = pin,
                };
                var stageInfo = new PipelineShaderStageCreateInfo
                {
                    SType = StructureType.PipelineShaderStageCreateInfo,
                    PNext = pin != 0 ? &requiredSubgroupSize : null,
                    Stage = ShaderStageFlags.ComputeBit,
                    Module = computeModule,
                    PName = entryPoint,
                };
                var pipelineInfo = new ComputePipelineCreateInfo
                {
                    SType = StructureType.ComputePipelineCreateInfo,
                    Flags = ComputePipelineFlags(description.Stage.Bindings),
                    Stage = stageInfo,
                    Layout = layout,
                };
                var reportStart = Stopwatch.GetTimestamp();
                var cache = GetGuestPipelineCache(ComputeCacheKey(description.Stage.Hash, computeModule.Handle));
                Result creationResult;
                double creationMilliseconds;
                using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.ComputePipelineDriver))
                {
                    creationResult = CreatePipelineWithBinaries(&pipelineInfo, &pipelineInfo.PNext, cache,
                        &CreateComputePipelineCall, out pipeline, out creationMilliseconds);
                }
                if (RenderPhaseProfile.Enabled)
                {
                    Console.Error.WriteLine($"[PERF][PIPELINE_DRIVER] kind=compute compute=0x{description.Stage.Hash:X16} driver_ms={creationMilliseconds:F3} result={creationResult}");
                }
                Check(creationResult, $"vkCreateComputePipelines(rendering) hash=0x{description.Stage.Hash:X16}");
                ReportPipelineCreation(
                    (long)Stopwatch.GetElapsedTime(reportStart).TotalMilliseconds,
                    "compute",
                    $"cs=0x{description.Stage.Hash:X16}",
                    SpirvBytesOf(computeModule.Handle).ToString());
                MarkPipelineCacheDirty();
                Interlocked.Increment(ref _perfPipelineCreations);
                SetDebugName(ObjectType.Pipeline, pipeline.Handle, $"SharpEmu compute cs=0x{description.Stage.Hash:X16}");
            }
            finally
            {
                SilkMarshal.Free((nint)entryPoint);
            }

            var entry = new RenderPipelineEntry
            {
                Pipeline = pipeline,
                Layout = layout,
                SetLayout = setLayout,
                Demand = demand,
                UsesPushDescriptors = usesPushDescriptors,
                UsesBindlessHeap = bindlessHeap,
                ProfileComputeHash = description.Stage.Hash,
            };
            return RegisterPipeline(entry);
        }

        // The pending entry owns the layouts. A worker can replace them with the prewarm's layouts before it completes.
        private sealed class PendingComputePipeline : PendingPipeline
        {
            public required DescriptorSetLayout SetLayout;
            public required PipelineLayout Layout;
            public required DescriptorSetDemand Demand;
            public required bool UsesPushDescriptors;
            public required bool UsesBindlessHeap;
            public required ShaderProgramInfo Stage;
            public ulong Hash => Stage.Hash;
            public required int SpirvBytes;
            public long GrantedTimestamp;
            public long CompletedTimestamp;

            // A linked program's own pipeline cache (CreateLinkedPipelineCache), written once its pipeline is registered.
            public DriverCacheShard? LinkedCache;

            // A linked program (Bindings.CallTargetCount != 0): its compile waits for LinkedCompileAdmission.
            public bool Linked;
            // Set when the admission first holds the compile back.
            public readonly TaskCompletionSource HeldBack = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private readonly Dictionary<ulong, PendingComputePipeline> _pendingComputePipelines = new();

        // The compile in flight for each linked guest program (Bindings.CallTargetCount != 0), by program hash.
        private readonly Dictionary<ulong, Task> _linkedComputeCompiles = new();

        public Task? GetComputePipelineCompletion(ShaderProgram program)
        {
            if (!_pendingComputePipelines.TryGetValue(program.Id, out var pending)) return null;
            pending.Awaited = true;
            return pending.Compile;
        }

        // The modules that drivers compile for minutes are larger.
        private const int SmallModuleBytes = 4 << 20;

        // Set when the presenter begins to close.
        private readonly TaskCompletionSource _closing = new(TaskCreationOptions.RunContinuationsAsynchronously);

        // Nobody waits for a module whose compile waits for memory, nor for any while the presenter closes.
        public Task? SmallModuleCompile(ShaderProgram program) =>
            _pendingComputePipelines.TryGetValue(program.Id, out var pending) && pending.SpirvBytes is > 0 and <= SmallModuleBytes &&
            !pending.HeldBack.Task.IsCompleted && !_closing.Task.IsCompleted &&
            (pending.Compile.IsCompleted || Stopwatch.GetElapsedTime(pending.StartTimestamp) < TimeSpan.FromMinutes(1))
                ? Task.WhenAny(GetComputePipelineCompletion(program)!, pending.HeldBack.Task, _closing.Task) : null;

        private static readonly (int Total, int Linked) _computeLimits =
            ComputeCompileLimits(Environment.ProcessorCount, OperatingSystem.IsWindows() || OperatingSystem.IsLinux());
        private static readonly List<PendingPipeline> _waitingCompiles = [];
        private static readonly int GraphicsLimit = Math.Max(2, Environment.ProcessorCount / 4);
        private static int _busyGraphics;
        private static int _busyCompilers;
        private static bool CompilerAvailable => CanStartCompiler(_computeLimits, _busyCompilers, HostSystemInfo.GetMemoryAvailability);

        private static Task TakeCompiler(PendingPipeline pending)
        {
            lock (_waitingCompiles)
            {
                if (CompilerAvailable && (pending is not PendingGraphicsPipeline || _busyGraphics < GraphicsLimit))
                {
                    if (pending is PendingGraphicsPipeline) _busyGraphics++;
                    _busyCompilers++;
                    return Task.CompletedTask;
                }

                _waitingCompiles.Add(pending);
                pending.Slot = new();
                return pending.Slot.Task;
            }
        }

        private static void ReleaseCompiler(bool graphics = false)
        {
            lock (_waitingCompiles)
            {
                if (graphics) _busyGraphics--;
                _busyCompilers--;
                while (_waitingCompiles.Count != 0 && CompilerAvailable)
                {
                    var next = _waitingCompiles.Where(static p => p is not PendingGraphicsPipeline || _busyGraphics < GraphicsLimit)
                        .MinBy(static p => (p.Awaited ? 0 : p is PendingComputePipeline { Stage.SpareCompile: true } ? 2 : 1, p.StartTimestamp));
                    if (next is null) break;
                    _waitingCompiles.Remove(next);
                    _busyCompilers++;
                    if (next is PendingGraphicsPipeline) _busyGraphics++;
                    if (next is PendingComputePipeline { Linked: false } compute)
                    {
                        ComputeCompileProfile.Record(ComputeCompileProfile.Part.SlotWait, next.StartTimestamp);
                        compute.GrantedTimestamp = ComputeCompileProfile.Start();
                    }
                    next.Slot!.SetResult();
                }
            }
        }

        private static readonly SemaphoreSlim? _linkedCompileSlots =
            _computeLimits.Linked < _computeLimits.Total ? new(_computeLimits.Linked) : null;

        // A linked compile starts only when LinkedCompileAdmission admits it (free commit for its estimate beside
        // the linked compiles already running, one large one at a time). Until then the fallback that serves a pending
        // linked program keeps serving it. Shutdown abandons the ones still waiting.
        private static readonly LinkedCompileAdmission _linkedCompileAdmission =
            new(HostSystemInfo.GetMemoryAvailability);
        private volatile bool _linkedAdmissionClosed;

        // Boot prewarm asks once. Demand and background work retry until admitted or shutdown closes admission.
        private bool WaitForLinkedAdmission(ulong hash, long spirvBytes, LinkedCompileAdmission.Source source = LinkedCompileAdmission.Source.Demand,
            TaskCompletionSource? heldBack = null)
        {
            var reported = false;
            var reportedRam = false;
            while (!_linkedAdmissionClosed)
            {
                var result = _linkedCompileAdmission.Admit(spirvBytes, out var memory, out var reserved, source);
                var available = memory.AvailableCommitBytes;
                if (result == LinkedCompileAdmission.Result.Admitted)
                {
                    if (reported)
                    {
                        try
                        {
                            Console.Error.WriteLine($"[GPU][LINKED_ADMISSION] admitted hash=0x{hash:X16} available_gb={available / (double)(1L << 30):F1} " +
                                $"reserved_gb={reserved / (double)(1L << 30):F1}");
                        }
                        catch
                        {
                            ReleaseLinkedAdmission(spirvBytes);
                            throw;
                        }
                    }

                    return true;
                }

                if (source == LinkedCompileAdmission.Source.BootPrewarm)
                {
                    return false;
                }

                heldBack?.TrySetResult();

                if (result == LinkedCompileAdmission.Result.WaitForRam && !reportedRam)
                {
                    reportedRam = true;
                    Console.Error.WriteLine($"[GPU][LINKED_ADMISSION] background waiting hash=0x{hash:X16} reason=low_ram " +
                        $"available_ram_mib={memory.AvailablePhysicalBytes >> 20} reserved_mib={reserved >> 20}");
                }
                else if (!reported)
                {
                    var needed = LinkedCompileAdmission.Estimate(spirvBytes) + LinkedCompileAdmission.MarginBytes;
                    Console.Error.WriteLine($"[GPU][LINKED_ADMISSION] waiting hash=0x{hash:X16} spirv_mb={spirvBytes / 1048576.0:F1} " +
                        $"needed_gb={needed / (double)(1L << 30):F1} available_gb={available / (double)(1L << 30):F1} " +
                        $"reserved_gb={reserved / (double)(1L << 30):F1}");
                }

                reported = true;
                Thread.Sleep(500);
            }

            return false;
        }

        private static void ReleaseLinkedAdmission(long spirvBytes) => _linkedCompileAdmission.Release(spirvBytes);

        // A host shader compiler can spend tens of seconds on one large translated
        // program. Running the compile on a worker thread keeps it out of the pipeline
        // cache's lock, so other queues can still create their own pipelines meanwhile;
        // SHARPEMU_ASYNC_COMPUTE_PIPELINES=0 compiles inline instead.
        private static readonly bool _asyncComputePipelines =
            !string.Equals(
                Environment.GetEnvironmentVariable("SHARPEMU_ASYNC_COMPUTE_PIPELINES"),
                "0",
                StringComparison.Ordinal);

        public bool CompilesComputePipelinesAsynchronously => _asyncComputePipelines;
        // A driver cache shard needs the module identity on the submitting thread.
        public bool TranslatesComputeOnCompiler => _asyncComputePipelines && _pipelineCacheShardDirectory is null;

        public bool TryCreateComputePipeline(ComputePipelineDescription description, out PipelineHandle handle)
        {
            lock (_pendingComputePipelines)
            {
                return TryCreateComputePipelineCore(description, out handle);
            }
        }

        private bool TryCreateComputePipelineCore(ComputePipelineDescription description, out PipelineHandle handle)
        {
            if (!_asyncComputePipelines)
            {
                handle = CreateComputePipeline(description);
                ReleaseComputeModule(description, PipelineOf(handle));
                return true;
            }

            handle = default;
            var key = description.Program.Id;
            if (_pendingComputePipelines.TryGetValue(key, out var pending))
            {
                if (!pending.Compile.IsCompleted)
                {
                    return false;
                }

                var compiled = pending.Compile.GetAwaiter().GetResult();
                if (description.Stage.TranslationRejected)
                {
                    _pendingComputePipelines.Remove(key);
                    _vk.DestroyPipelineLayout(_device, pending.Layout, null);
                    _vk.DestroyDescriptorSetLayout(_device, pending.SetLayout, null);
                    return false;
                }
                ComputeCompileProfile.Record(ComputeCompileProfile.Part.ConsumeDelay, pending.CompletedTimestamp);
                ReportPipelineCreation(
                    Interlocked.Read(ref pending.CompileMilliseconds),
                    "compute-async",
                    $"cs=0x{pending.Hash:X16} waited_ms={(long)Stopwatch.GetElapsedTime(pending.StartTimestamp).TotalMilliseconds}",
                    pending.SpirvBytes.ToString());
                MarkPipelineCacheDirty();
                Interlocked.Increment(ref _perfPipelineCreations);
                SetDebugName(ObjectType.Pipeline, compiled.Handle, $"SharpEmu compute cs=0x{pending.Hash:X16}");
                handle = RegisterPipeline(new RenderPipelineEntry
                {
                    Pipeline = compiled,
                    Layout = pending.Layout,
                    SetLayout = pending.SetLayout,
                    Demand = pending.Demand,
                    UsesPushDescriptors = pending.UsesPushDescriptors,
                    UsesBindlessHeap = pending.UsesBindlessHeap,
                    ProfileComputeHash = pending.Hash,
                }, () => _pendingComputePipelines.Remove(key));
                ReleaseLinkedPipelineCache(pending.LinkedCache, pending.Hash, save: true);
                ReleaseComputeModule(description, compiled);

                return true;
            }

            if (description.Stage.TranslationRejected) return false;

            // A linked program's module can keep the driver busy for minutes, and a game that streams callees relinks
            // the program before an earlier module is done. Each linked program compiles one module at a time, so the
            // modules of tables the game has already replaced cannot take every compiler slot from the programs its
            // queues wait for.
            var linked = description.Stage.Bindings is { CallTargetCount: not 0 };
            if (linked && _linkedComputeCompiles.TryGetValue(description.Stage.Hash, out var running) && !running.IsCompleted)
            {
                return false;
            }

            using var profileScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.PipelineSetup);
            var bindings = new List<DescriptorSetLayoutBinding>();
            CollectLayoutBindings(bindings, description.Stage, ShaderStage.Compute);
            var setLayout = CreateDescriptorSetLayout(bindings, out var usesPushDescriptors, out var demand);
            var bindlessHeap = UsesBindlessHeap(description.Stage);
            var layout = CreatePipelineLayout(setLayout, ShaderStageFlags.ComputeBit, bindlessHeap);
            var computeModule = new ShaderModule(description.Program.Module);
            if (computeModule.Handle == 0 && description.Stage.ComputeModule is null)
            {
                throw SubmissionScheduler.Fatal($"The compute pipeline has no module: hash=0x{description.Stage.Hash:X16}.");
            }

            RequireComputeModule(description);

            var device = _device;
            var linkedCache = linked ? CreateLinkedPipelineCache(description.Stage.Hash) : null;
            var vk = _vk;
            var requiredSubgroupSize = ComputeRequiredSubgroupSize(description.Input);
            var started = new PendingComputePipeline
            {
                SetLayout = setLayout,
                Layout = layout,
                Demand = demand,
                UsesPushDescriptors = usesPushDescriptors,
                UsesBindlessHeap = bindlessHeap,
                Stage = description.Stage,
                SpirvBytes = SpirvBytesOf(computeModule.Handle),
                StartTimestamp = Stopwatch.GetTimestamp(),
                LinkedCache = linkedCache,
                Linked = linked,
            };
            // A ready prewarm pipeline can be registered through the completed-compile path without a worker.
            if (!linked && TakePrewarmedComputePipeline(computeModule.Handle, bindings, usesPushDescriptors, bindlessHeap,
                    requiredSubgroupSize, out var prewarmed))
            {
                try
                {
                    AdoptPrewarmedComputeLayouts(started, prewarmed);
                    started.Compile = Task.FromResult(prewarmed.Pipeline);
                    started.CompletedTimestamp = ComputeCompileProfile.Start();
                    _pendingComputePipelines.Add(key, started);
                }
                catch
                {
                    DestroyPrewarmedComputePipeline(prewarmed);
                    throw;
                }

                return TryCreateComputePipeline(description, out handle);
            }

            var cacheSource = linkedCache?.Cache ?? GetGuestPipelineCacheSource(ComputeCacheKey(description.Stage.Hash, computeModule.Handle));
            // Ordinary compiles queue before starting a thread. Linked ones first need their narrower admission.
            var ready = linked ? Task.CompletedTask : TakeCompiler(started);
            started.Compile = ready.ContinueWith(
                _ =>
                {
                    Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
                    ComputeCompileProfile.Record(ComputeCompileProfile.Part.StartDelay,
                        started.GrantedTimestamp != 0 ? started.GrantedTimestamp : started.StartTimestamp);
                    // A linked compile first waits for its admission (LinkedCompileAdmission).
                    var linkedAdmitted = started.Linked && WaitForLinkedAdmission(started.Hash, started.SpirvBytes, heldBack: started.HeldBack);
                    if (started.Linked && !linkedAdmitted)
                    {
                        return default;
                    }

                    SemaphoreSlim? linkedSlot = null;
                    try
                    {
                        if (linkedAdmitted)
                        {
                            var slotStart = ComputeCompileProfile.Start();
                            _linkedCompileSlots?.Wait();
                            linkedSlot = _linkedCompileSlots;
                            TakeCompiler(started).GetAwaiter().GetResult();
                            ComputeCompileProfile.Record(ComputeCompileProfile.Part.SlotWait, slotStart);
                        }
                        var compileStart = Stopwatch.GetTimestamp();
                        try
                        {
                            if (description.Stage.ComputeModule is { } translation)
                            {
                                computeModule = new ShaderModule(translation.Value);
                                if (computeModule.Handle == 0) return default;
                                started.SpirvBytes = SpirvBytesOf(computeModule.Handle);
                            }

                            if (!started.Linked && JoinPrewarmedComputePipeline(computeModule.Handle, bindings, usesPushDescriptors,
                                    bindlessHeap, requiredSubgroupSize) is { } joined)
                            {
                                AdoptPrewarmedComputeLayouts(started, joined);
                                return joined.Pipeline;
                            }

                            // Importing a MoltenVK cache compiles its MSL libraries.
                            // Keep that work inside the same bounded compiler slot.
                            PipelineCache cache;
                            var cacheStart = ComputeCompileProfile.Start();
                            try { cache = ResolveGuestPipelineCache(cacheSource); }
                            finally { ComputeCompileProfile.Record(ComputeCompileProfile.Part.CacheLoad, cacheStart); }
                            var driverStart = ComputeCompileProfile.Start();
                            try { return CompileComputePipeline(vk, device, cache, computeModule, layout, description.Stage.Bindings, requiredSubgroupSize); }
                            finally { ComputeCompileProfile.Record(ComputeCompileProfile.Part.DriverCompile, driverStart); }
                        }
                        finally
                        {
                            Interlocked.Exchange(
                                ref started.CompileMilliseconds,
                                (long)Stopwatch.GetElapsedTime(compileStart).TotalMilliseconds);
                            ReleaseCompiler();
                            started.CompletedTimestamp = ComputeCompileProfile.Start();
                        }
                    }
                    finally
                    {
                        linkedSlot?.Release();
                        if (linkedAdmitted) ReleaseLinkedAdmission(started.SpirvBytes);
                    }
                }, CancellationToken.None, TaskContinuationOptions.LongRunning, TaskScheduler.Default);
            _pendingComputePipelines.Add(key, started);
            if (linked)
            {
                _linkedComputeCompiles[description.Stage.Hash] = started.Compile;
            }

            return false;
        }

        private void AdoptPrewarmedComputeLayouts(PendingComputePipeline pending, PrewarmedComputePipeline prewarmed)
        {
            // Keep the layouts used to create the pipeline alive until the pipeline is destroyed.
            _vk.DestroyPipelineLayout(_device, pending.Layout, null);
            _vk.DestroyDescriptorSetLayout(_device, pending.SetLayout, null);
            pending.Layout = prewarmed.Layout;
            pending.SetLayout = prewarmed.SetLayout;
        }

        // A compute program has one pipeline: the pipeline cache keys it by the program and never drops it, so once that
        // pipeline is published no other is made from the program's module, and the module and the driver's copy of its
        // SPIR-V go. A linked program keeps its module, since its compile can end without a pipeline.
        private void ReleaseComputeModule(ComputePipelineDescription description, Pipeline pipeline)
        {
            if (pipeline.Handle == 0 || description.Stage.Bindings is { CallTargetCount: not 0 } ||
                !_shaderModules.TryRemove(description.Program.Id, out var module))
            {
                return;
            }

            _releasedComputePrograms.TryAdd(description.Program.Id, 0);
            _shaderModuleSpirvBytes.TryRemove(module.Handle, out _);
            _shaderModuleCacheIdentities.TryRemove(module.Handle, out _);
            _vk.DestroyShaderModule(_device, module, null);
        }

        // The programs whose module ReleaseComputeModule destroyed: another pipeline of one would read a destroyed module.
        private readonly ConcurrentDictionary<ulong, byte> _releasedComputePrograms = new();

        private void RequireComputeModule(ComputePipelineDescription description)
        {
            if (_releasedComputePrograms.ContainsKey(description.Program.Id))
            {
                throw SubmissionScheduler.Fatal(
                    $"The compute program's module was released after its pipeline: program=0x{description.Program.Id:X} hash=0x{description.Stage.Hash:X16}.");
            }
        }

        private Pipeline PipelineOf(PipelineHandle handle) =>
            _pipelineEntries.TryGetValue(handle.Pipeline, out var entry) ? entry.Pipeline : default;

        // A program whose LDS is in device memory may run in chunks at a group base (DispatchLocalDataShareSpillChunk), so
        // every pipeline of it, however created, takes the dispatch base flag.
        private static PipelineCreateFlags ComputePipelineFlags(ShaderCompiler.Resources.BindingLayout? bindings) =>
            bindings?.Find(DescriptorBindingKind.LocalDataShareSpill) is not null ? PipelineCreateFlags.CreateDispatchBaseBit : 0;

        // vkCreateComputePipelines is the only call here; Vulkan synchronises host
        // access to the pipeline cache internally, so several may run at once.
        private Pipeline CompileComputePipeline(
            Vk vk,
            Device device,
            PipelineCache cache,
            ShaderModule module,
            PipelineLayout layout,
            ShaderCompiler.Resources.BindingLayout? bindings,
            uint requiredSubgroupSize)
        {
            var entryPoint = (byte*)SilkMarshal.StringToPtr("main");
            try
            {
                var subgroupInfo = new PipelineShaderStageRequiredSubgroupSizeCreateInfo
                {
                    SType = StructureType.PipelineShaderStageRequiredSubgroupSizeCreateInfo,
                    RequiredSubgroupSize = requiredSubgroupSize,
                };
                var stageInfo = new PipelineShaderStageCreateInfo
                {
                    SType = StructureType.PipelineShaderStageCreateInfo,
                    PNext = requiredSubgroupSize != 0 ? &subgroupInfo : null,
                    Stage = ShaderStageFlags.ComputeBit,
                    Module = module,
                    PName = entryPoint,
                };
                var pipelineInfo = new ComputePipelineCreateInfo
                {
                    SType = StructureType.ComputePipelineCreateInfo,
                    Flags = ComputePipelineFlags(bindings),
                    Stage = stageInfo,
                    Layout = layout,
                };
                var result = CreatePipelineWithBinaries(&pipelineInfo, &pipelineInfo.PNext, cache,
                    &CreateComputePipelineCall, out var pipeline, out _);
                if (result != Result.Success)
                {
                    throw SubmissionScheduler.Fatal($"vkCreateComputePipelines(async) failed: {result}.");
                }

                return pipeline;
            }
            finally
            {
                SilkMarshal.Free((nint)entryPoint);
            }
        }

        private void DrainPendingComputePipelines()
        {
            foreach (var pending in _pendingComputePipelines.Values)
            {
                try
                {
                    var pipeline = pending.Compile.GetAwaiter().GetResult();
                    if (pipeline.Handle != 0) _vk.DestroyPipeline(_device, pipeline, null);
                }
                catch (Exception exception)
                {
                    Console.Error.WriteLine($"[LOADER][WARN] Pending compute pipeline failed during shutdown: {exception.Message}");
                }
                ReleaseLinkedPipelineCache(pending.LinkedCache, pending.Hash, save: false);
                _vk.DestroyPipelineLayout(_device, pending.Layout, null);
                _vk.DestroyDescriptorSetLayout(_device, pending.SetLayout, null);
            }
            _pendingComputePipelines.Clear();
            _linkedComputeCompiles.Clear();
        }

        private void DrainPendingGraphicsPipelines()
        {
            foreach (var pending in _pendingGraphicsPipelines.Values)
            {
                try
                {
                    var pipeline = pending.Compile.GetAwaiter().GetResult();
                    if (pipeline.Handle != 0) _vk.DestroyPipeline(_device, pipeline, null);
                }
                catch (Exception exception)
                {
                    Console.Error.WriteLine($"[LOADER][WARN] Pending graphics pipeline failed during shutdown: {exception.Message}");
                }
                _vk.DestroyPipelineLayout(_device, pending.Entry.Layout, null);
                _vk.DestroyDescriptorSetLayout(_device, pending.Entry.SetLayout, null);
                _vk.DestroyDescriptorSetLayout(_device, pending.Entry.PixelSetLayout, null);
            }
            _pendingGraphicsPipelines.Clear();
        }

        private void DestroyRenderPipelines()
        {
            _dispatchThreadsPipeline?.Dispose();
            _dispatchThreadsPipeline = null;
            _indirectGuardPipeline?.Dispose();
            _indirectGuardPipeline = null;
            _meshIndirectPipeline?.Dispose();
            _meshIndirectPipeline = null;
            foreach (var entry in _pipelineEntries.Values)
            {
                foreach (var pipeline in new[] { entry.Pipeline, entry.FastLinkedPipeline, entry.StripVariant, entry.ListVariant, entry.RectangleVariant })
                {
                    if (pipeline.Handle != 0)
                    {
                        _vk.DestroyPipeline(_device, pipeline, null);
                    }
                }

                _vk.DestroyPipelineLayout(_device, entry.Layout, null);
                _vk.DestroyDescriptorSetLayout(_device, entry.SetLayout, null);
                _vk.DestroyDescriptorSetLayout(_device, entry.PixelSetLayout, null);
            }

            _pipelineEntries.Clear();
            DestroyGraphicsLibraries();
            foreach (var module in _shaderModules.Values)
            {
                _vk.DestroyShaderModule(_device, module, null);
            }

            _shaderModules.Clear();
            lock (MeshTaskModuleGate)
            {
                if (_meshTaskModule.Handle != 0) _vk.DestroyShaderModule(_device, _meshTaskModule, null);
                if (_indexedMeshTaskModule.Handle != 0) _vk.DestroyShaderModule(_device, _indexedMeshTaskModule, null);
                _meshTaskModule = default;
                _indexedMeshTaskModule = default;
            }

            _rectangleStageCode.Clear();
            _shaderModuleCacheIdentities.Clear();
        }
    }
}
