// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using Silk.NET.Core;
using System.Collections.Concurrent;
using SharpEmu.HLE;
using SharpEmu.Libs.Agc;
using SharpEmu.Libs.AvPlayer;
using SharpEmu.Libs.Media;
using SharpEmu.Libs.Gpu;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Psml;
using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Vulkan;
using Silk.NET.Vulkan;
using Silk.NET.Vulkan.Extensions.KHR;
using Silk.NET.Vulkan.Extensions.EXT;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using VkBuffer = Silk.NET.Vulkan.Buffer;
using VkSemaphore = Silk.NET.Vulkan.Semaphore;

namespace SharpEmu.Libs.VideoOut;

internal readonly record struct VulkanRenderTargetFormat(
    Format Format,
    Gen5PixelOutputKind OutputKind,
    Gen5ColorComponentMapping ExportMapping)
{
    public bool IsInteger => OutputKind is Gen5PixelOutputKind.Uint or Gen5PixelOutputKind.Sint;
}

internal static class VulkanGraphicsSubgroupPolicy
{
    internal static bool ShouldUseNativeGraphicsSubgroups(uint nativeSubgroupSize, ShaderStageFlags supportedShaderStages, string? overrideValue) =>
        overrideValue switch
        {
            "0" => false,
            "1" => true,
            // Both graphics translators need vertex and fragment subgroup support.
            // A subgroup size of 32 does not guarantee support in both stages.
            _ => nativeSubgroupSize == 32 &&
                (supportedShaderStages & (ShaderStageFlags.VertexBit | ShaderStageFlags.FragmentBit)) ==
                (ShaderStageFlags.VertexBit | ShaderStageFlags.FragmentBit),
        };

    // Pixel row reductions (Gen5SpirvTranslator.WaveReductions) need one host subgroup per guest wave32: a native
    // subgroup of 32 lanes, which the diagnostic override of graphics subgroups does not provide.
    internal static bool ShouldUsePixelSubgroupArithmetic(uint nativeSubgroupSize, bool graphicsSubgroups, bool fragmentArithmetic) =>
        nativeSubgroupSize == 32 && graphicsSubgroups && fragmentArithmetic;
}

internal sealed record VulkanOffscreenColorClear(
    IReadOnlyList<GuestRenderTarget> Targets,
    float Red,
    float Green,
    float Blue,
    float Alpha,
    ulong ShaderAddress);

internal sealed record VulkanGuestImageResolve(
    GuestRenderTarget Source,
    GuestRenderTarget Destination);

internal readonly record struct VulkanGuestQueueIdentity(
    string Name,
    ulong SubmissionId)
{
    public static VulkanGuestQueueIdentity Default { get; } = new("host.default", 0);
}

internal static unsafe partial class VulkanVideoPresenter
{
    private static readonly object _gate = new();
    private const string DebugUtilsExtensionName = "VK_EXT_debug_utils";
    private const string SwapchainColorspaceExtensionName = "VK_EXT_swapchain_colorspace";
    private const uint NvidiaVendorId = 0x10DE;
    private const uint AmdVendorId = 0x1002;
    private const int LastResortPenalty = 1000;
    private const string PortabilityEnumerationExtensionName = "VK_KHR_portability_enumeration";
    private const string PortabilitySubsetExtensionName = "VK_KHR_portability_subset";

    private static int _nativeSubgroupSize;
    private static int _nativeSubgroupShaderStages;
    private static int _sharedInt64AtomicsSupported;
    private static int _bufferInt64AtomicsSupported;
    private static int _imageInt64AtomicsSupported;
    private static int _shaderDeviceClockSupported;

    // True when the device supports shaderSharedInt64Atomics, so LDS 64-bit
    // atomics can be emitted as real 64-bit atomics.
    internal static bool SharedInt64AtomicsEnabled =>
        Volatile.Read(ref _sharedInt64AtomicsSupported) != 0;

    private static void SetSharedInt64AtomicsCapability(bool supported) =>
        Volatile.Write(ref _sharedInt64AtomicsSupported, supported ? 1 : 0);

    // True when the device supports shaderBufferInt64Atomics, so a 64-bit buffer atomic
    // (BUFFER_ATOMIC_*_X2) can be one 64-bit atomic instead of two 32-bit ones.
    internal static bool BufferInt64AtomicsEnabled =>
        Volatile.Read(ref _bufferInt64AtomicsSupported) != 0;

    private static void SetBufferInt64AtomicsCapability(bool supported) =>
        Volatile.Write(ref _bufferInt64AtomicsSupported, supported ? 1 : 0);

    // True when the device supports shaderImageInt64Atomics, so an atomic on a 64-bit
    // image texel can be compiled.
    internal static bool ImageInt64AtomicsEnabled =>
        Volatile.Read(ref _imageInt64AtomicsSupported) != 0;

    private static void SetImageInt64AtomicsCapability(bool supported) =>
        Volatile.Write(ref _imageInt64AtomicsSupported, supported ? 1 : 0);

    internal static bool ShaderDeviceClockEnabled =>
        Volatile.Read(ref _shaderDeviceClockSupported) != 0;

    private static void SetShaderDeviceClockCapability(bool supported) =>
        Volatile.Write(ref _shaderDeviceClockSupported, supported ? 1 : 0);

    internal static bool GraphicsSubgroupOperationsEnabled =>
        VulkanGraphicsSubgroupPolicy.ShouldUseNativeGraphicsSubgroups(
            unchecked((uint)Volatile.Read(ref _nativeSubgroupSize)),
            (ShaderStageFlags)Volatile.Read(ref _nativeSubgroupShaderStages),
            Environment.GetEnvironmentVariable("SHARPEMU_GRAPHICS_SUBGROUPS"));

    private static void SetNativeSubgroupCapabilities(uint subgroupSize, ShaderStageFlags supportedStages)
    {
        Volatile.Write(ref _nativeSubgroupShaderStages, (int)supportedStages);
        Volatile.Write(ref _nativeSubgroupSize, checked((int)subgroupSize));
    }

    // Standalone launches use a desktop-sized SDL surface unless configured.
    internal const uint Gen5DepthTileMode = 24;
    internal const uint Gen5TextureType2D = 9;
    internal const uint Gen5TextureType3D = 10;

    internal static bool IsGuestTexture3D(uint type) =>
        type == Gen5TextureType3D;

    internal static uint GetGuestTextureDepth(uint type, uint depth) =>
        IsGuestTexture3D(type) ? Math.Max(depth, 1u) : 1u;

    internal static ImageType GetGuestTextureImageType(uint type) =>
        IsGuestTexture3D(type) ? ImageType.Type3D : ImageType.Type2D;

    internal static ImageViewType GetGuestTextureViewType(
        uint type,
        bool arrayedView = false) =>
        IsGuestTexture3D(type)
            ? ImageViewType.Type3D
            : arrayedView
                ? ImageViewType.Type2DArray
                : ImageViewType.Type2D;

    // Vulkan's portable upper bound for minStorageBufferOffsetAlignment is
    // 256 bytes. Using that fixed power of two (instead of racing the render
    // thread's physical-device query) gives shader translation and descriptor
    // creation one stable aliasing contract on every conformant device.
    internal const ulong GuestStorageBufferOffsetAlignment = 256;
    private const ulong MaximumCachedHostBufferBytes = 128UL * 1024 * 1024;
    private static readonly int _maxGuestWorkPerRender =
        int.TryParse(
            Environment.GetEnvironmentVariable("SHARPEMU_MAX_GUEST_WORK_PER_RENDER"),
            out var guestWorkPerRender) && guestWorkPerRender > 0
            ? guestWorkPerRender
            : 1024;
    // Optional cap on the wall-clock time spent draining guest work per Render()
    // call; leftover work stays queued for the next frame.
    // SHARPEMU_RENDER_WORK_BUDGET_MS sets the cap; 0 (the default) disables it.
    private static readonly long _renderWorkBudgetTicks =
        (long.TryParse(
             Environment.GetEnvironmentVariable("SHARPEMU_RENDER_WORK_BUDGET_MS"),
             out var renderBudgetMs) && renderBudgetMs >= 0
            ? renderBudgetMs
            : 0L) *
        System.Diagnostics.Stopwatch.Frequency / 1000L;
    // Diagnostic: skip every compute dispatch (mistranslated compute shaders
    // run long / GPU-hang and starve the present). Isolates whether the
    // geometry+composite path renders on its own.
    private static readonly bool _skipAllCompute =
        Environment.GetEnvironmentVariable("SHARPEMU_SKIP_ALL_COMPUTE") == "1";
    // Diagnostic: skip compute dispatches whose GroupCountZ is at least this,
    // to isolate a specific tall dispatch (e.g. Demon's Souls' 27x15x72 froxel
    // shader that hangs the Metal queue) without needing its ASLR-varying
    // address. 0 disables.
    private static readonly uint _skipTallComputeZ =
        uint.TryParse(Environment.GetEnvironmentVariable("SHARPEMU_SKIP_TALL_COMPUTE_Z"), out var z)
            ? z
            : 0;
    private const uint GuestPrimitiveRectList = AgcPrimitiveHelpers.PrimitiveRectListLegacy;
    private const uint GuestPrimitiveRectListNgg = AgcPrimitiveHelpers.PrimitiveRectList;

    internal static int ScorePhysicalDevice(
        PhysicalDeviceProperties properties,
        string name,
        string? deviceOverride)
    {
        if (!string.IsNullOrWhiteSpace(deviceOverride))
        {
            return name.Contains(deviceOverride, StringComparison.OrdinalIgnoreCase) ? 1000 : -1000;
        }

        var score = properties.DeviceType switch
        {
            PhysicalDeviceType.DiscreteGpu => 300,
            PhysicalDeviceType.VirtualGpu => 100,
            PhysicalDeviceType.IntegratedGpu => 50,
            PhysicalDeviceType.Cpu => 20,
            _ => 10,
        };

        if (properties.VendorID == NvidiaVendorId)
        {
            score += 500;
        }

        score -= ComputeDevicePenalty(properties, OperatingSystem.IsWindows());

        return score;
    }

    // NVIDIA's compiler spends about 45 ms on each subgroup vote and little on a ballot; on other drivers the ballot form
    // only grows the module, so they keep the vote.
    internal static bool SubgroupVotesAsBallotsFor(DriverId driver) => driver == DriverId.NvidiaProprietary;

    internal static bool KeepsFloat16DenormalsFor(DriverId driver) => driver == DriverId.NvidiaProprietary;

    // Measured over every pair of halves (NativeFloat16ConversionDeviceTests); other drivers keep the written-out rule.
    internal static bool OrdersFloat16ZerosFor(DriverId driver) => driver == DriverId.NvidiaProprietary;

    // Gradients made from a quad need shaderResourceMinLod where the guest gives a lower level bound.
    internal static bool ComputeSubgroupQuadFor(in PhysicalDeviceSubgroupProperties subgroup, in PhysicalDeviceFeatures features) =>
        features.ShaderResourceMinLod && (subgroup.SupportedOperations & SubgroupFeatureFlags.QuadBit) != 0 &&
        (subgroup.SupportedStages & ShaderStageFlags.ComputeBit) != 0;

    internal static int ComputeDevicePenalty(PhysicalDeviceProperties properties, bool isWindows)
    {
        var penalty = 0;

        if (isWindows &&
            properties.DeviceType == PhysicalDeviceType.IntegratedGpu &&
            properties.VendorID == AmdVendorId)
        {
            penalty += LastResortPenalty;
        }

        return penalty;
    }

    internal static bool RequiresRealFormatConversion(Format from, Format to)
    {
        static bool Is10Bit(Format f) =>
            f is Format.A2R10G10B10UnormPack32 or Format.A2B10G10R10UnormPack32;
        return (from == Format.R8G8B8A8Unorm && Is10Bit(to)) ||
               (Is10Bit(from) && to == Format.R8G8B8A8Unorm);
    }

    // The host-owned resources of one recorded draw or dispatch, retired when its submission completes.
    private sealed class SubmissionUploadResources
    {
        private const int PackedTextures = 64;
        public bool Packed;
        private bool _workerPacket;

        public static SubmissionUploadResources BeginPacket(List<SubmissionUploadResources> batch, Stack<SubmissionUploadResources>? spare,
            string name, int count, bool pack, bool worker)
        {
            if (pack && batch.Count > 0 && batch[^1] is { Packed: true } last && last._workerPacket == worker &&
                count <= PackedTextures - last.TextureCount)
            {
                if (count != 0 && last.Textures.Length == 0)
                    last.Textures = System.Buffers.ArrayPool<TextureResource>.Shared.Rent(PackedTextures);
                return last;
            }
            var packet = spare is { Count: > 0 } ? spare.Pop() : new SubmissionUploadResources();
            packet.DebugName = name;
            packet.Packed = pack && count <= PackedTextures;
            packet._workerPacket = worker;
            if (packet.Packed && count > 0)
                packet.Textures = System.Buffers.ArrayPool<TextureResource>.Shared.Rent(PackedTextures);
            batch.Add(packet);
            return packet;
        }

        // The GPU needs the movie upload buffers until completion. Stage memos and preparation-local bindings
        // stay with their recording host, which can already be preparing another draw when this packet retires.
        public void Retire(TextureResource[] textures)
        {
            foreach (var texture in textures)
            {
                if (texture.StagingBuffer.Handle != 0) Textures[TextureCount++] = texture;
            }
        }

        public string DebugName = "SharpEmu translated";
        public TextureResource[] Textures = [];
        public int TextureCount;
        // Draw-local feedback copies stay alive until the GPU has consumed
        // the descriptors that reference them.
        public CachedImage[] FeedbackSnapshots = [];
        // Host buffers that took uploads the stream ring could not hold; recycled with the draw.
        public (VkBuffer Buffer, DeviceMemory Memory)[]? OverflowBuffers;
    }

    private sealed partial class Presenter : IDisposable
    {

        private long _presentedSequence;
        private long _presentNotTakenLoggedSequence = long.MinValue;
        private bool _vulkanReady;

        internal bool IsVulkanReady => _vulkanReady;
        private bool _firstFramePresented;
        private bool _firstGuestDrawPresented;
        private bool _splashPresented;
        internal bool _deviceLost;
        private bool _deviceLostLogged;
        private string _lastSubmitDebugName = string.Empty;
        private int _directPresentationCount;
        private readonly Dictionary<ulong, long> _presentedGuestImageTraceCounts = new();
        private readonly Dictionary<long, GuestImageResource> _guestImageVersions = new();

        private const ulong SwapchainAcquireTimeoutNs = 250_000_000;

        public Presenter(uint width, uint height)
        {
            _commandStream = new CommandStreamQueue(this);
            _relay = new GpuWorkerRelay(WakeRenderThreadForRelay, _commandStream.TryEnqueueControlBarrier);
            _hostBufferPool = new VulkanHostBufferPool(
                MaximumCachedHostBufferBytes,
                DestroyHostBufferAllocation);
            // Before the window: SDL loads the Vulkan driver when it creates it (DriverShaderCacheFolder).
            DriverShaderCacheFolder.ApplyForTitle();
            _window = new SdlHostWindow(
                VideoOutExports.GetWindowTitle(),
                _videoOptions,
                requestPssrCapture: PsmlExports.CaptureEnabled ? PsmlExports.RequestCaptureFromWindow : null);
        }

        public void Run()
        {
            _window.Run(
                Initialize,
                Render,
                () =>
                {
                    Console.Error.WriteLine(
                        $"[LOADER][{(_deviceLost ? "WARN" : "INFO")}] Vulkan VideoOut window closing; " +
                        $"requested={Volatile.Read(ref _presenterCloseRequested)} " +
                        $"deviceLost={_deviceLost}");
                    VideoOutExports.NotifyPresentationWindowClosed();
                    DisposeVulkan();
                    RenderPhaseProfile.WriteFrameTrace();
                    SubmissionFlowProfile.WriteTrace();
                    Gpu.Rendering.ScissorTrace.Instance?.Finish("presenter-exit");
                },
                WaitForRenderWork);
        }

        public void Dispose()
        {
            DisposeVulkan();
            _window.Dispose();
        }

        private static bool AnyTargetAddressMatches(
            IReadOnlyList<ulong>? targets,
            string environmentVariable)
        {
            if (targets is null)
            {
                return false;
            }

            foreach (var target in targets)
            {
                if (AddressListContains(environmentVariable, target))
                {
                    return true;
                }
            }

            return false;
        }

        [ThreadStatic]
        private static string? _pendingShaderModuleDumpPath;

        private void ProcessDeferredTextureDestroys()
        {
            while (_deferredGuestImageVersionDestroys.TryPeek(out var imageEntry) &&
                   imageEntry.RetireTimeline <= _completedTimeline)
            {
                _deferredGuestImageVersionDestroys.Dequeue();
                DestroyGuestImage(imageEntry.Image);
                FlipProgressTracker.RecordFlip(imageEntry.Image.FlipVersion);
                TraceVulkanShader(
                    $"vk.flip_retired version={imageEntry.Image.FlipVersion} " +
                    $"timeline={imageEntry.RetireTimeline} reason=presentation-dropped");
            }
        }

        private static void WriteUInt16(byte[] output, int offset, ushort value)
        {
            output[offset + 0] = (byte)value;
            output[offset + 1] = (byte)(value >> 8);
        }

        private static void WriteUInt32(byte[] output, int offset, uint value)
        {
            output[offset + 0] = (byte)value;
            output[offset + 1] = (byte)(value >> 8);
            output[offset + 2] = (byte)(value >> 16);
            output[offset + 3] = (byte)(value >> 24);
        }

        private static void WriteInt32(byte[] output, int offset, int value) =>
            WriteUInt32(output, offset, unchecked((uint)value));

        private VkBuffer CreateBuffer(
            ulong size,
            BufferUsageFlags usage,
            MemoryPropertyFlags memoryFlags,
            out DeviceMemory memory,
            MemoryPropertyFlags preferredMemoryFlags = 0)
        {
            var bufferInfo = new BufferCreateInfo
            {
                SType = StructureType.BufferCreateInfo,
                Size = size,
                Usage = usage,
                SharingMode = SharingMode.Exclusive,
            };
            Check(_vk.CreateBuffer(_device, &bufferInfo, null, out var buffer), "vkCreateBuffer");

            _vk.GetBufferMemoryRequirements(_device, buffer, out var requirements);
            var allocationFlags = new MemoryAllocateFlagsInfo
            {
                SType = StructureType.MemoryAllocateFlagsInfo,
                Flags = MemoryAllocateFlags.DeviceAddressBit,
            };
            var memoryInfo = new MemoryAllocateInfo
            {
                SType = StructureType.MemoryAllocateInfo,
                PNext = (usage & BufferUsageFlags.ShaderDeviceAddressBit) != 0 ? &allocationFlags : null,
                AllocationSize = requirements.Size,
                MemoryTypeIndex = FindMemoryType(
                    requirements.MemoryTypeBits,
                    memoryFlags,
                    preferredMemoryFlags),
            };
            Check(_deviceInfo.AllocateMemory(memoryInfo, out memory, Gpu.Buffers.GpuResidency.PresenterBufferRole(usage)), "vkAllocateMemory");
            Check(_vk.BindBufferMemory(_device, buffer, memory, 0), "vkBindBufferMemory");
            return buffer;
        }

        private uint FindMemoryType(
            uint typeBits,
            MemoryPropertyFlags requiredFlags,
            MemoryPropertyFlags preferredFlags = 0)
        {
            _vk.GetPhysicalDeviceMemoryProperties(_physicalDevice, out var properties);
            var memoryTypes = &properties.MemoryTypes.Element0;

            for (var pass = preferredFlags != 0 ? 0 : 1; pass < 2; pass++)
            {
                var wanted = pass == 0 ? requiredFlags | preferredFlags : requiredFlags;
                for (uint index = 0; index < properties.MemoryTypeCount; index++)
                {
                    if ((typeBits & (1u << (int)index)) != 0 &&
                        (memoryTypes[index].PropertyFlags & wanted) == wanted)
                    {
                        return index;
                    }
                }
            }

            throw new InvalidOperationException("No compatible Vulkan host-visible memory type was found.");
        }

        private static uint ClampMipLevels(
            uint width,
            uint height,
            uint depth,
            uint requestedMipLevels)
        {
            var largestDimension = Math.Max(Math.Max(width, height), depth);
            uint maximumMipLevels = 1;
            while (largestDimension > 1)
            {
                largestDimension >>= 1;
                maximumMipLevels++;
            }

            return Math.Min(Math.Max(requestedMipLevels, 1u), maximumMipLevels);
        }

        private static uint GetMipDimension(uint dimension, uint mipLevel) =>
            mipLevel >= 32
                ? 1
                : Math.Max(dimension >> (int)mipLevel, 1u);

        private void ReleaseUnsubmittedPresentationResources(
            int frameSlot,
            bool ownsPresentedGuestImageVersion,
            GuestImageResource? presentedGuestImage)
        {
            if (!ownsPresentedGuestImageVersion || presentedGuestImage is null ||
                _frameGuestImageVersions.Length <= frameSlot ||
                !ReferenceEquals(_frameGuestImageVersions[frameSlot], presentedGuestImage))
            {
                return;
            }

            _frameGuestImageVersions[frameSlot] = null;
            _deferredGuestImageVersionDestroys.Enqueue((presentedGuestImage, _submitTimeline));
        }

        // No swapchain image within the acquire timeout: the taken frame is dropped as after ErrorOutOfDateKhr.
        // Discarding its flip ends the request's wait for the presenter, so a guest queue waiting on that display
        // buffer (WaitForFlip) runs again instead of staying suspended.
        private void DropPresentationAfterAcquireTimeout(
            in Presentation presentation,
            int frameSlot,
            bool ownsPresentedGuestImageVersion,
            GuestImageResource? presentedGuestImage)
        {
            ReleaseUnsubmittedPresentationResources(
                frameSlot,
                ownsPresentedGuestImageVersion,
                presentedGuestImage);
            CompletePresentation(in presentation, presented: false);
        }

        // Metal cannot blend into integer render targets or 32-bit-per-channel
        // float targets (unsupported on Apple-family GPUs). Enabling blend on
        // one makes vkCreateGraphicsPipelines fail with ErrorInitializationFailed
        // (and trips a Metal "not blendable" validation assertion), so the draw
        // is silently dropped. Force blend off for those; blending on an integer
        // target is meaningless on real hardware anyway.
        private static bool IsBlendableFormat(Format format) =>
            format switch
            {
                Format.R8Uint or Format.R8Sint or
                Format.R8G8B8A8Uint or Format.R8G8B8A8Sint or
                Format.R16G16Uint or Format.R16G16Sint or
                Format.R16G16B16A16Uint or Format.R16G16B16A16Sint or
                Format.R32Uint or Format.R32Sint or
                Format.R32G32Uint or Format.R32G32Sint or
                Format.R32G32B32A32Uint or Format.R32G32B32A32Sint or
                Format.R32Sfloat or
                Format.R32G32Sfloat or
                Format.R32G32B32A32Sfloat => false,
                _ => true,
            };

        internal static ImageSubresourceRange ColorSubresourceRange(
            uint baseMipLevel = 0,
            uint levelCount = 1,
            uint layerCount = 1) =>
            new()
            {
                AspectMask = ImageAspectFlags.ColorBit,
                BaseMipLevel = baseMipLevel,
                LevelCount = levelCount,
                LayerCount = layerCount,
            };

        internal static void TraceVulkanShader(string message)
        {
            if (!_traceVulkanShaderEnabled)
            {
                return;
            }

            Console.Error.WriteLine($"[LOADER][TRACE] {message}");
        }
    }
}
