// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.Libs.VideoOut;

using System.Text;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.Libs.Gpu.Vulkan;
using SharpEmu.Libs.VideoOut.Upscaling;
using SharpEmu.Libs.VideoOut.Upscaling.Fsr;
using SharpEmu.Libs.VideoOut.Upscaling.Streamline;
using SharpEmu.Libs.VideoOut.Upscaling.Xess;
using Silk.NET.Core;
using Silk.NET.Core.Native;
using Silk.NET.Vulkan;
using Silk.NET.Vulkan.Extensions.EXT;
using Silk.NET.Vulkan.Extensions.KHR;
using VkSemaphore = Silk.NET.Vulkan.Semaphore;

internal static unsafe partial class VulkanVideoPresenter
{
    private sealed partial class Presenter
    {
        // This partial initializes Vulkan host infrastructure.

        private readonly SdlHostWindow _window;

        internal Vk _vk = null!;
        private KhrSurface _surfaceApi = null!;
        private KhrSwapchain _swapchainApi = null!;
        private delegate* unmanaged<Device, DebugUtilsObjectNameInfoEXT*, Result> _setDebugUtilsObjectName;
        private delegate* unmanaged<CommandBuffer, DebugUtilsLabelEXT*, void> _cmdBeginDebugUtilsLabel;
        private delegate* unmanaged<CommandBuffer, DebugUtilsLabelEXT*, void> _cmdInsertDebugUtilsLabel;
        private delegate* unmanaged<CommandBuffer, void> _cmdEndDebugUtilsLabel;
        public string? HeapRecordPath { get; private set; }
        private Instance _instance;
        private SurfaceKHR _surface;
        private DebugUtilsMessengerEXT _debugMessenger;
        private ExtDebugUtils? _debugUtils;
        private PhysicalDevice _physicalDevice;
        private uint _physicalDeviceVendorId;
        private uint _maxComputeWorkGroupCountX;
        private uint _maxComputeWorkGroupCountY;
        private uint _maxComputeWorkGroupCountZ;
        private uint _maxComputeWorkGroupSizeX;
        private uint _maxComputeWorkGroupSizeY;
        private uint _maxComputeWorkGroupSizeZ;
        private uint _maxComputeWorkGroupInvocations;
        internal ulong _minStorageBufferOffsetAlignment = 1;
        private bool _supportsIndependentBlend;
        private bool _supportsDualSourceBlend;
        internal bool _supportsDepthBiasClamp;
        private bool _supportsShaderSignedZeroInfNanPreserveFloat32;
        private bool _supportsShaderRoundingModeRteFloat32;
        private bool _supportsDenormPreserveFloat32;
        private bool _supportsDenormFlushFloat32;
        internal bool _robustBufferAccess2Enabled;
        internal bool _nullDescriptorEnabled;
        private bool _nativeFloat16Conversions;
        // VK_KHR_shader_fma shaderFmaFloat16, enabled with NativeFloat16Conversions (ShaderCompileRequest.SupportsFmaFloat16).
        private bool _supportsFmaFloat16;
        // VK_KHR_shader_maximal_reconvergence (ShaderCompileRequest.MaximalReconvergence).
        private bool _maximalReconvergence;
        private bool _supportsPipelineBinaries;
        private uint _maxColorAttachments;
        private bool _storageImageMultisample;
        private bool _storageImageExtendedFormats;
        // drawIndirectFirstInstance is enabled: the indirect argument guard keeps a nonzero firstInstance.
        private bool _drawIndirectFirstInstance;
        internal Device _device;
        private PipelineCache _pipelineCache;
        private string? _pipelineCachePath;
        private long _pipelineCacheChanges;
        private long _pipelineCacheSavedChanges;
        private long _lastPipelineCreationTick;
        private const long PipelineCacheQuietMs = 5_000;
        private long _lastPipelineCacheSaveTick;
        // Reading a mature driver cache can itself take several seconds. Keep the
        // render thread focused on pipeline warm-up; teardown still saves eagerly.
        private const long PipelineCacheCheckpointIntervalMs = 300_000;
        private const long PipelineCacheRetryMs = 1_000;
        private long _pipelineCacheRetryTick;
        private Task? _pipelineCacheCheckpoint;
        // Past this size the next launch starts a fresh cache, so every pipeline only it keeps compiles again (pipeline
        // library parts never become binaries). A large title's cache passes 256 MiB within a few sessions.
        private const ulong MaxPipelineCacheBytes = 1024UL * 1024 * 1024;
        private System.Collections.Concurrent.ConcurrentDictionary<string, byte>? _resetPipelineCachePaths;
        private nuint _pipelineCacheSavedBytes;
        private Queue _queue;
        private uint _queueFamilyIndex;

        private CommandPool _commandPool;
        private CommandBuffer _commandBuffer;
        // Scratch buffer of the synchronous readback path; each use waits for the queue.
        private CommandBuffer _syncCommandBuffer;

        private void Initialize()
        {
            _relay.BindCurrentThread();
            WaitForRenderDocAttachIfRequested();
            DriverShaderCacheFolder.ApplyForTitle();
            _vk = Vk.GetApi();
            uint loaderVersion = Vk.Version10;
            Check(_vk.EnumerateInstanceVersion(ref loaderVersion), "vkEnumerateInstanceVersion");
            if (loaderVersion < Vk.Version13)
            {
                throw new InvalidOperationException(
                    $"SharpEmu requires Vulkan 1.3; loader exposes {loaderVersion >> 22}.{(loaderVersion >> 12) & 0x3ff}.");
            }

            _streamline = StartStreamline();
            if (SuperResolutionSettings.Enabled && SuperResolutionSettings.Backend == SuperResolutionBackend.Xess)
            {
                _xess = XessRuntime.Load(_vk, XessRuntimeFiles.DefaultDirectory, IsInstanceExtensionAvailable);
            }
            CreateInstance();
            CreateSurface();
            SelectPhysicalDevice();
            if (_streamline is not null && !_streamline.SupportsAdapter(_physicalDevice))
            {
                _streamline.Dispose();
                _streamline = null;
            }
            if (_xess is not null && !_xess.SelectDevice(_instance, _physicalDevice, IsDeviceExtensionAvailable))
            {
                _xess.Dispose();
                _xess = null;
            }

            CreateDevice();
            CreatePipelineCache();
            // The translation disk cache keeps this game's entries beside its pipeline cache.
            var gameCache = VulkanPipelineCacheStorage.ResolvePath(
                VideoOutExports.GetApplicationTitleId(),
                Environment.GetEnvironmentVariable("SHARPEMU_VK_PIPELINE_CACHE_PATH"));
            HeapRecordPath = gameCache + ".heap-plans";
            // Its entries are the translator's output for their requests, so every build with the same translator shares
            // them (TranslationDiskCache.Translator); the device's features are request fields, part of each key.
            TranslationDiskCache.UseGameFolder(gameCache + ".translations", typeof(SharpEmu.Libs.Gpu.Vulkan.VulkanGuestGpuBackend).FullName);
            if (_supportsPipelineBinaries)
            {
                InitializePipelineBinaries(VulkanPipelineCacheStorage.ResolvePath(
                    VideoOutExports.GetApplicationTitleId(),
                    Environment.GetEnvironmentVariable("SHARPEMU_VK_PIPELINE_CACHE_PATH")) + ".binaries");
            }

            // The program cache reads the heap preferences and driver cache mode when the stream is created.
            CreateCommandStream();
            FinishStreamlineAttach();
            var fsr = WantsFsr
                ? FsrRuntime.Start(_vk, _instance, _physicalDevice, _device, FsrRuntimeFiles.DefaultDirectory)
                : null;
            _xess?.Attach(_device);
            _superResolution = new SuperResolutionService(_vk, _physicalDevice, _device, _pushDescriptorApi, _streamline, fsr, _xess);
            CreateSwapchain();
            CreateCommandResources();
            CreateGuestDrawResources();
            _vulkanReady = true;
            AttachGuestGpuMemory();
            Console.Error.WriteLine(
                $"[LOADER][INFO] Vulkan VideoOut ready: {_extent.Width}x{_extent.Height}, format={_swapchainFormat}");
            StartCompileWorkers(_graphicsPipelineLibraries);
            StartOptimizedPipelines();
            StartShaderPrewarm();
        }

        private SharpEmu.Libs.VideoOut.Upscaling.Streamline.StreamlineRuntime? _streamline;
        private XessRuntime? _xess;
        private Task<bool>? _streamlineAttach;
        internal SharpEmu.Libs.VideoOut.Upscaling.SuperResolutionService? _superResolution;

        private static bool WantsFsr => SuperResolutionSettings.Enabled && SuperResolutionSettings.WantsFsr;
        internal bool FsrSeparateDepthStencilLayouts { get; private set; }

        private void BeginStreamlineAttach()
        {
            if (_streamline is not { } streamline)
            {
                return;
            }

            var instance = _instance;
            var physicalDevice = _physicalDevice;
            var device = _device;
            var queueFamily = _queueFamilyIndex;
            _streamlineAttach = Task.Run(() => streamline.AttachDevice(instance, physicalDevice, device, queueFamily));
        }

        private void FinishStreamlineAttach()
        {
            if (_streamlineAttach is not { } attach)
            {
                return;
            }

            _streamlineAttach = null;
            bool attached;
            try
            {
                attached = attach.GetAwaiter().GetResult();
            }
            catch (Exception exception)
            {
                Console.Error.WriteLine($"[DLSS][WARN] DLSS is off: attaching Streamline failed ({exception.Message}).");
                attached = false;
            }

            if (!attached)
            {
                _streamline?.Dispose();
                _streamline = null;
            }
        }

        private static SharpEmu.Libs.VideoOut.Upscaling.Streamline.StreamlineRuntime? StartStreamline()
        {
            if (!SuperResolutionSettings.Enabled || !SuperResolutionSettings.WantsDlss)
            {
                return null;
            }

            try
            {
                return SharpEmu.Libs.VideoOut.Upscaling.Streamline.StreamlineRuntime.Start(
                    SharpEmu.Libs.VideoOut.Upscaling.DlssRuntimeFiles.DefaultDirectory);
            }
            catch (Exception exception) when (exception is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
            {
                Console.Error.WriteLine($"[DLSS][WARN] DLSS is off: {exception.Message}");
                return null;
            }
        }

        private static void WaitForRenderDocAttachIfRequested()
        {
            var value = Environment.GetEnvironmentVariable("SHARPEMU_RENDERDOC_WAIT");
            if (string.IsNullOrWhiteSpace(value))
            {
                return;
            }

            if (string.Equals(value, "enter", StringComparison.OrdinalIgnoreCase))
            {
                Console.Error.WriteLine(
                    $"[LOADER][INFO] Waiting for RenderDoc attach before Vulkan init. pid={Environment.ProcessId}. Press Enter to continue.");
                _ = Console.ReadLine();
                return;
            }

            var seconds = 15;
            if (int.TryParse(value, out var parsedSeconds))
            {
                seconds = Math.Clamp(parsedSeconds, 1, 300);
            }

            Console.Error.WriteLine(
                $"[LOADER][INFO] Waiting {seconds}s for RenderDoc attach before Vulkan init. pid={Environment.ProcessId}");
            Thread.Sleep(TimeSpan.FromSeconds(seconds));
        }

        private bool IsInstanceExtensionAvailable(string extensionName)
        {
            uint extensionCount = 0;
            if (_vk.EnumerateInstanceExtensionProperties((byte*)null, &extensionCount, null) != Result.Success ||
                extensionCount == 0)
            {
                return false;
            }

            var properties = new ExtensionProperties[extensionCount];
            fixed (ExtensionProperties* propertyPointer = properties)
            {
                if (_vk.EnumerateInstanceExtensionProperties(
                        (byte*)null,
                        &extensionCount,
                        propertyPointer) != Result.Success)
                {
                    return false;
                }

                var expected = Encoding.UTF8.GetBytes(extensionName);
                for (var index = 0; index < extensionCount; index++)
                {
                    if (Utf8NullTerminatedEquals(propertyPointer[index].ExtensionName, expected))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private static bool Utf8NullTerminatedEquals(byte* actual, ReadOnlySpan<byte> expected)
        {
            for (var index = 0; index < expected.Length; index++)
            {
                if (actual[index] != expected[index])
                {
                    return false;
                }
            }

            return actual[expected.Length] == 0;
        }

        private void LoadDebugUtilsCommands()
        {
            if (!_vulkanDebugUtilsEnabled)
            {
                return;
            }

            var setObjectName = _vk.GetDeviceProcAddr(_device, "vkSetDebugUtilsObjectNameEXT");
            var beginLabel = _vk.GetDeviceProcAddr(_device, "vkCmdBeginDebugUtilsLabelEXT");
            var insertLabel = _vk.GetDeviceProcAddr(_device, "vkCmdInsertDebugUtilsLabelEXT");
            var endLabel = _vk.GetDeviceProcAddr(_device, "vkCmdEndDebugUtilsLabelEXT");
            _setDebugUtilsObjectName =
                (delegate* unmanaged<Device, DebugUtilsObjectNameInfoEXT*, Result>)
                setObjectName.Handle;
            _cmdBeginDebugUtilsLabel =
                (delegate* unmanaged<CommandBuffer, DebugUtilsLabelEXT*, void>)
                beginLabel.Handle;
            _cmdInsertDebugUtilsLabel =
                (delegate* unmanaged<CommandBuffer, DebugUtilsLabelEXT*, void>)
                insertLabel.Handle;
            _cmdEndDebugUtilsLabel =
                (delegate* unmanaged<CommandBuffer, void>)
                endLabel.Handle;

            if (_setDebugUtilsObjectName is not null)
            {
                Console.Error.WriteLine("[LOADER][INFO] Vulkan debug labels enabled.");
            }
        }

        internal void SetDebugName(ObjectType objectType, ulong objectHandle, string name)
        {
            if (_setDebugUtilsObjectName is null ||
                _device.Handle == 0 ||
                objectHandle == 0)
            {
                return;
            }

            var bytes = NullTerminatedUtf8(name);
            fixed (byte* namePointer = bytes)
            {
                var info = new DebugUtilsObjectNameInfoEXT
                {
                    SType = StructureType.DebugUtilsObjectNameInfoExt,
                    ObjectType = objectType,
                    ObjectHandle = objectHandle,
                    PObjectName = namePointer,
                };
                _ = _setDebugUtilsObjectName(_device, &info);
            }
        }

        internal void InsertDebugLabel(CommandBuffer commandBuffer, string name)
        {
            if (_cmdInsertDebugUtilsLabel is null || commandBuffer.Handle == 0) return;
            var bytes = NullTerminatedUtf8(name);
            fixed (byte* namePointer = bytes)
            {
                var label = new DebugUtilsLabelEXT
                {
                    SType = StructureType.DebugUtilsLabelExt,
                    PLabelName = namePointer,
                };
                _cmdInsertDebugUtilsLabel(commandBuffer, &label);
            }
        }

        private void BeginDebugLabel(CommandBuffer commandBuffer, string name)
        {
            if (_cmdBeginDebugUtilsLabel is null ||
                commandBuffer.Handle == 0)
            {
                return;
            }

            var bytes = NullTerminatedUtf8(name);
            fixed (byte* namePointer = bytes)
            {
                var label = new DebugUtilsLabelEXT
                {
                    SType = StructureType.DebugUtilsLabelExt,
                    PLabelName = namePointer,
                };
                label.Color[0] = 0.20f;
                label.Color[1] = 0.60f;
                label.Color[2] = 1.00f;
                label.Color[3] = 1.00f;
                _cmdBeginDebugUtilsLabel(commandBuffer, &label);
            }
        }

        private void EndDebugLabel(CommandBuffer commandBuffer)
        {
            if (_cmdEndDebugUtilsLabel is not null &&
                commandBuffer.Handle != 0)
            {
                _cmdEndDebugUtilsLabel(commandBuffer);
            }
        }

        private static byte[] NullTerminatedUtf8(string value)
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            Array.Resize(ref bytes, bytes.Length + 1);
            return bytes;
        }

        private void CreateInstance()
        {
            var applicationName = (byte*)SilkMarshal.StringToPtr("SharpEmu");
            byte* validationLayerName = null;

            try
            {
                var applicationInfo = new ApplicationInfo
                {
                    SType = StructureType.ApplicationInfo,
                    PApplicationName = applicationName,
                    ApplicationVersion = Vk.MakeVersion(0, 0, 1),
                    PEngineName = applicationName,
                    EngineVersion = Vk.MakeVersion(0, 0, 1),
                    ApiVersion = Vk.Version13,
                };

                var extensions = _window.GetRequiredVulkanInstanceExtensions(out var extensionCount);

                byte* debugUtilsExtension = null;
                byte* portabilityExtension = null;
                byte* swapchainColorspaceExtension = null;
                var instanceCreateFlags = InstanceCreateFlags.None;
                var enabledExtensionCount = (int)extensionCount;
                var upscalerExtensions = _streamline?.InstanceExtensions ?? _xess?.InstanceExtensions ?? [];
                var enabledExtensions = stackalloc byte*[(int)extensionCount + 3 + upscalerExtensions.Count];
                var enabledNames = new HashSet<string>(StringComparer.Ordinal);
                var upscalerExtensionPointers = new List<nint>();
                for (var index = 0; index < (int)extensionCount; index++)
                {
                    enabledExtensions[index] = extensions[index];
                    if (SilkMarshal.PtrToString((nint)extensions[index]) is { } enabledName)
                    {
                        enabledNames.Add(enabledName);
                    }
                }

                if (_vulkanDebugUtilsEnabled &&
                    IsInstanceExtensionAvailable(DebugUtilsExtensionName))
                {
                    debugUtilsExtension = (byte*)SilkMarshal.StringToPtr(DebugUtilsExtensionName);
                    enabledExtensions[enabledExtensionCount++] = debugUtilsExtension;
                }

                if (IsInstanceExtensionAvailable(PortabilityEnumerationExtensionName))
                {
                    // Portability (non-conformant) implementations are hidden by
                    // the loader unless this flag + extension are requested.
                    portabilityExtension = (byte*)SilkMarshal.StringToPtr(PortabilityEnumerationExtensionName);
                    enabledExtensions[enabledExtensionCount++] = portabilityExtension;
                    instanceCreateFlags |= InstanceCreateFlags.EnumeratePortabilityBitKhr;
                }

                if (IsInstanceExtensionAvailable(SwapchainColorspaceExtensionName))
                {
                    swapchainColorspaceExtension =
                        (byte*)SilkMarshal.StringToPtr(SwapchainColorspaceExtensionName);
                    enabledExtensions[enabledExtensionCount++] = swapchainColorspaceExtension;
                }

                enabledNames.Add(DebugUtilsExtensionName);
                enabledNames.Add(PortabilityEnumerationExtensionName);
                enabledNames.Add(SwapchainColorspaceExtensionName);
                foreach (var name in upscalerExtensions)
                {
                    if (enabledNames.Add(name) && IsInstanceExtensionAvailable(name))
                    {
                        var pointer = SilkMarshal.StringToPtr(name);
                        upscalerExtensionPointers.Add(pointer);
                        enabledExtensions[enabledExtensionCount++] = (byte*)pointer;
                    }
                }

                if (_vulkanValidationEnabled &&
                    IsInstanceLayerAvailable("VK_LAYER_KHRONOS_validation"))
                {
                    validationLayerName = (byte*)SilkMarshal.StringToPtr("VK_LAYER_KHRONOS_validation");
                }
                else if (_vulkanValidationEnabled)
                {
                    Console.Error.WriteLine("[LOADER][WARN] SHARPEMU_VK_VALIDATION=1 but VK_LAYER_KHRONOS_validation not found (Vulkan SDK installed?).");
                }

                var layers = stackalloc byte*[1];
                if (validationLayerName is not null)
                {
                    layers[0] = validationLayerName;
                }

                var createInfo = new InstanceCreateInfo
                {
                    SType = StructureType.InstanceCreateInfo,
                    Flags = instanceCreateFlags,
                    PApplicationInfo = &applicationInfo,
                    EnabledExtensionCount = (uint)enabledExtensionCount,
                    PpEnabledExtensionNames = enabledExtensions,
                    EnabledLayerCount = validationLayerName is not null ? 1u : 0u,
                    PpEnabledLayerNames = validationLayerName is not null ? layers : null,
                };

                try
                {
                    Check(_vk.CreateInstance(&createInfo, null, out _instance), "vkCreateInstance");
                    if (!_vk.TryGetInstanceExtension(_instance, out _surfaceApi))
                    {
                        throw new InvalidOperationException("VK_KHR_surface is unavailable.");
                    }

                    if (validationLayerName is not null && _vk.TryGetInstanceExtension(_instance, out ExtDebugUtils debugUtils))
                    {
                        _debugUtils = debugUtils;
                        RegisterDebugMessenger(debugUtils);
                        Console.Error.WriteLine("[LOADER][INFO] Vulkan Validation Layers active (SHARPEMU_VK_VALIDATION=1).");
                    }
                }
                finally
                {
                    if (debugUtilsExtension is not null)
                    {
                        SilkMarshal.Free((nint)debugUtilsExtension);
                    }
                    if (portabilityExtension is not null)
                    {
                        SilkMarshal.Free((nint)portabilityExtension);
                    }
                    if (swapchainColorspaceExtension is not null)
                    {
                        SilkMarshal.Free((nint)swapchainColorspaceExtension);
                    }

                    foreach (var pointer in upscalerExtensionPointers)
                    {
                        SilkMarshal.Free(pointer);
                    }
                }
            }
            finally
            {
                SilkMarshal.Free((nint)applicationName);
                if (validationLayerName is not null)
                {
                    SilkMarshal.Free((nint)validationLayerName);
                }
            }
        }

        private bool IsDeviceExtensionAvailable(string extensionName)
        {
            uint extensionCount = 0;
            if (_vk.EnumerateDeviceExtensionProperties(_physicalDevice, (byte*)null, &extensionCount, null) != Result.Success ||
                extensionCount == 0)
            {
                return false;
            }

            var properties = new ExtensionProperties[extensionCount];
            fixed (ExtensionProperties* propertyPointer = properties)
            {
                if (_vk.EnumerateDeviceExtensionProperties(
                        _physicalDevice,
                        (byte*)null,
                        &extensionCount,
                        propertyPointer) != Result.Success)
                {
                    return false;
                }

                var expected = Encoding.UTF8.GetBytes(extensionName);
                for (var index = 0; index < extensionCount; index++)
                {
                    if (Utf8NullTerminatedEquals(propertyPointer[index].ExtensionName, expected))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private bool IsInstanceLayerAvailable(string layerName)
        {
            uint layerCount = 0;
            if (_vk.EnumerateInstanceLayerProperties(&layerCount, null) != Result.Success || layerCount == 0)
            {
                return false;
            }

            var properties = new LayerProperties[layerCount];
            fixed (LayerProperties* propertyPointer = properties)
            {
                if (_vk.EnumerateInstanceLayerProperties(&layerCount, propertyPointer) != Result.Success)
                {
                    return false;
                }

                var expected = Encoding.UTF8.GetBytes(layerName);
                for (var index = 0; index < layerCount; index++)
                {
                    if (Utf8NullTerminatedEquals(propertyPointer[index].LayerName, expected))
                    {
                        return true;
                    }
                }
            }

            return false;
        }
        private void RegisterDebugMessenger(ExtDebugUtils debugUtils)
        {
            var messengerInfo = new DebugUtilsMessengerCreateInfoEXT
            {
                SType = StructureType.DebugUtilsMessengerCreateInfoExt,
                MessageSeverity = DebugUtilsMessageSeverityFlagsEXT.ErrorBitExt
                                  | DebugUtilsMessageSeverityFlagsEXT.WarningBitExt,
                MessageType = DebugUtilsMessageTypeFlagsEXT.ValidationBitExt
                              | DebugUtilsMessageTypeFlagsEXT.PerformanceBitExt
                              | DebugUtilsMessageTypeFlagsEXT.GeneralBitExt,
                PfnUserCallback = new PfnDebugUtilsMessengerCallbackEXT(DebugCallback),
            };

            Check(debugUtils.CreateDebugUtilsMessenger(_instance, &messengerInfo, null, out _debugMessenger),
                "vkCreateDebugUtilsMessengerEXT");
        }

        private static unsafe uint DebugCallback(
            DebugUtilsMessageSeverityFlagsEXT severity,
            DebugUtilsMessageTypeFlagsEXT type,
            DebugUtilsMessengerCallbackDataEXT* callbackData,
            void* userData)
        {
            var message = SilkMarshal.PtrToString((nint)callbackData->PMessage);
            var prefix = severity switch
            {
                DebugUtilsMessageSeverityFlagsEXT.ErrorBitExt => "[VULKAN][ERROR]",
                DebugUtilsMessageSeverityFlagsEXT.WarningBitExt => "[VULKAN][WARN]",
                _ => "[VULKAN][INFO]",
            };
            Console.Error.WriteLine($"{prefix} {message}");

            if (severity == DebugUtilsMessageSeverityFlagsEXT.ErrorBitExt &&
                message is not null &&
                message.Contains("vkCreateShaderModule", StringComparison.Ordinal))
            {
                var dumpPath = _pendingShaderModuleDumpPath;
                var dumpHint = dumpPath is null
                    ? "Set SHARPEMU_SHADER_SPIRV_DUMP_DIR to a directory to "
                        + "capture every module's .spv bytes for offline "
                        + "spirv-dis/spirv-val analysis."
                    : $"Dumped module for this failure: {dumpPath}";

                Console.Error.WriteLine(
                    "[SHARPEMU][ERROR] A guest shader compiled to invalid SPIR-V."
                    + $"The shader module was created without an API-level error. {dumpHint}");
            }

            return Vk.False;
        }
        private void CreateSurface()
        {
            _surface = _window.CreateVulkanSurface(_instance);
        }

        private void SelectPhysicalDevice()
        {
            uint deviceCount = 0;
            Check(_vk.EnumeratePhysicalDevices(_instance, &deviceCount, null), "vkEnumeratePhysicalDevices");
            if (deviceCount == 0)
            {
                throw new InvalidOperationException("No Vulkan physical device was found.");
            }

            var devices = new PhysicalDevice[deviceCount];
            fixed (PhysicalDevice* devicePointer = devices)
            {
                Check(_vk.EnumeratePhysicalDevices(_instance, &deviceCount, devicePointer), "vkEnumeratePhysicalDevices");
            }

            var deviceOverride = Environment.GetEnvironmentVariable("SHARPEMU_VK_DEVICE");
            var bestScore = int.MinValue;
            var found = false;
            foreach (var device in devices)
            {
                uint queueCount = 0;
                _vk.GetPhysicalDeviceQueueFamilyProperties(device, &queueCount, null);
                var queues = new QueueFamilyProperties[queueCount];
                fixed (QueueFamilyProperties* queuePointer = queues)
                {
                    _vk.GetPhysicalDeviceQueueFamilyProperties(device, &queueCount, queuePointer);
                }

                for (uint index = 0; index < queueCount; index++)
                {
                    var supportsGraphics = (queues[index].QueueFlags & QueueFlags.GraphicsBit) != 0;
                    _surfaceApi.GetPhysicalDeviceSurfaceSupport(device, index, _surface, out var supportsPresent);
                    if (!supportsGraphics || !supportsPresent)
                    {
                        continue;
                    }

                    _vk.GetPhysicalDeviceProperties(device, out var properties);
                    if (properties.ApiVersion < Vk.Version13)
                    {
                        var unsupportedName = SilkMarshal.PtrToString((nint)properties.DeviceName) ?? string.Empty;
                        Console.Error.WriteLine(
                            $"[LOADER][INFO] Vulkan candidate skipped: {unsupportedName} api={properties.ApiVersion >> 22}.{(properties.ApiVersion >> 12) & 0x3ff} requires=1.3");
                        break;
                    }

                    var name = SilkMarshal.PtrToString((nint)properties.DeviceName) ?? string.Empty;
                    var score = ScorePhysicalDevice(properties, name, deviceOverride);
                    Console.Error.WriteLine(
                        $"[LOADER][INFO] Vulkan candidate: {name} ({properties.DeviceType}) score={score}");
                    if (score > bestScore)
                    {
                        bestScore = score;
                        _physicalDevice = device;
                        _queueFamilyIndex = index;
                        found = true;
                    }

                    break;
                }
            }

            if (!found)
            {
                throw new InvalidOperationException("No Vulkan graphics/present queue was found.");
            }

            _vk.GetPhysicalDeviceProperties(_physicalDevice, out var selected);
            _physicalDeviceVendorId = selected.VendorID;
            LoadComputeDeviceLimits();
            _maxColorAttachments = selected.Limits.MaxColorAttachments;
            var selectedName = SilkMarshal.PtrToString((nint)selected.DeviceName) ?? "unknown";
            Console.Error.WriteLine(
                $"[LOADER][INFO] Vulkan device: {selectedName} ({selected.DeviceType})");
            VideoOutExports.SetSelectedGpuName(selectedName);
            if (_window is not null)
            {
                _window.SetTitle(VideoOutExports.GetWindowTitle());
            }
        }

        private void LoadComputeDeviceLimits()
        {
            _vk.GetPhysicalDeviceProperties(_physicalDevice, out var properties);
            var meshProperties = new PhysicalDeviceMeshShaderPropertiesEXT
            {
                SType = StructureType.PhysicalDeviceMeshShaderPropertiesExt,
            };
            var pushDescriptorProperties = new PhysicalDevicePushDescriptorPropertiesKHR
            {
                SType = StructureType.PhysicalDevicePushDescriptorPropertiesKhr,
            };
            var floatControls = new PhysicalDeviceFloatControlsProperties
            {
                SType = StructureType.PhysicalDeviceFloatControlsProperties,
                PNext = &pushDescriptorProperties,
            };
            var subgroupSizeControl = new PhysicalDeviceSubgroupSizeControlProperties
            {
                SType = StructureType.PhysicalDeviceSubgroupSizeControlProperties,
                PNext = &floatControls,
            };
            var subgroup = new PhysicalDeviceSubgroupProperties
            {
                SType = StructureType.PhysicalDeviceSubgroupProperties,
                PNext = &subgroupSizeControl,
            };
            var driver = new PhysicalDeviceDriverProperties
            {
                SType = StructureType.PhysicalDeviceDriverProperties,
                PNext = &subgroup,
            };
            var properties2 = new PhysicalDeviceProperties2
            {
                SType = StructureType.PhysicalDeviceProperties2,
                PNext = &driver,
            };
            if (IsDeviceExtensionAvailable(MeshShaderExtensionName))
            {
                pushDescriptorProperties.PNext = &meshProperties;
            }
            _vk.GetPhysicalDeviceProperties2(_physicalDevice, &properties2);
            _subgroupVotesAsBallots = SubgroupVotesAsBallotsFor(driver.DriverID);
            _keepsFloat16Denormals = KeepsFloat16DenormalsFor(driver.DriverID);
            _ordersFloat16Zeros = OrdersFloat16ZerosFor(driver.DriverID);
            _supportsShaderSignedZeroInfNanPreserveFloat32 =
                floatControls.ShaderSignedZeroInfNanPreserveFloat32;
            _supportsShaderRoundingModeRteFloat32 = floatControls.ShaderRoundingModeRtefloat32;
            _supportsDenormPreserveFloat32 = floatControls.ShaderDenormPreserveFloat32 &&
                floatControls.DenormBehaviorIndependence != ShaderFloatControlsIndependence.IndependenceNone;
            _supportsDenormFlushFloat32 = floatControls.ShaderDenormFlushToZeroFloat32 &&
                floatControls.DenormBehaviorIndependence != ShaderFloatControlsIndependence.IndependenceNone;
            // The 16-bit float controls of NativeFloat16Conversions, which must not need the same modes for 32 or 64 bits;
            // CreateDevice adds shaderFloat16. SHARPEMU_NATIVE_FLOAT16=0 keeps the integer conversions.
            _nativeFloat16Conversions = floatControls.ShaderRoundingModeRtefloat16 && floatControls.ShaderDenormPreserveFloat16 &&
                floatControls.ShaderSignedZeroInfNanPreserveFloat16 &&
                floatControls.RoundingModeIndependence == ShaderFloatControlsIndependence.IndependenceAll &&
                floatControls.DenormBehaviorIndependence == ShaderFloatControlsIndependence.IndependenceAll &&
                Environment.GetEnvironmentVariable("SHARPEMU_NATIVE_FLOAT16") != "0";
            if (pushDescriptorProperties.PNext != null)
            {
                var ignoreMeshGranularity = _physicalDeviceVendorId == AmdVendorId;
                _meshShaderLimits = new MeshShaderLimits(
                    meshProperties.MaxMeshWorkGroupInvocations,
                    meshProperties.MaxMeshOutputVertices,
                    meshProperties.MaxMeshOutputPrimitives,
                    Math.Min(meshProperties.MaxMeshSharedMemorySize, meshProperties.MaxMeshPayloadAndSharedMemorySize),
                    meshProperties.MaxMeshWorkGroupCount[0],
                    meshProperties.MaxMeshWorkGroupCount[1],
                    meshProperties.MaxMeshWorkGroupTotalCount,
                    meshProperties.MaxMeshWorkGroupSize[0],
                    meshProperties.MaxMeshOutputMemorySize,
                    meshProperties.MaxMeshPayloadAndOutputMemorySize,
                    ignoreMeshGranularity ? 1u : meshProperties.MeshOutputPerVertexGranularity,
                    ignoreMeshGranularity ? 1u : meshProperties.MeshOutputPerPrimitiveGranularity,
                    meshProperties.MaxMeshOutputComponents)
                {
                    MaxPayloadAndSharedMemoryBytes = meshProperties.MaxMeshPayloadAndSharedMemorySize,
                    FastSharedMemoryBytes = MeshLocalDataPools && _physicalDeviceVendorId == NvidiaVendorId ? NvidiaFastMeshSharedMemoryBytes : 0,
                    MaxClipDistances = properties.Limits.MaxClipDistances,
                    MaxCullDistances = properties.Limits.MaxCullDistances,
                    MaxCombinedClipAndCullDistances = properties.Limits.MaxCombinedClipAndCullDistances,
                };
            }
            _fragmentSubgroupQuad = (subgroup.SupportedOperations & SubgroupFeatureFlags.QuadBit) != 0 &&
                (subgroup.SupportedStages & ShaderStageFlags.FragmentBit) != 0;
            _computeSubgroupQuad = ComputeSubgroupQuadFor(subgroup, _vk.GetPhysicalDeviceFeatures(_physicalDevice));
            SetNativeSubgroupCapabilities(subgroup.SubgroupSize, subgroup.SupportedStages);
            SetMipStatisticsCapabilities(true, subgroup.SupportedOperations, subgroup.SupportedStages);
            _fixedComputeSubgroup32 = subgroup.SubgroupSize == RdnaSubgroupSize &&
                subgroupSizeControl.MinSubgroupSize == RdnaSubgroupSize && subgroupSizeControl.MaxSubgroupSize == RdnaSubgroupSize &&
                (subgroup.SupportedStages & ShaderStageFlags.ComputeBit) != 0;
            _canRequireComputeSubgroup32 =
                !_fixedComputeSubgroup32 &&
                subgroupSizeControl.MinSubgroupSize <= RdnaSubgroupSize &&
                subgroupSizeControl.MaxSubgroupSize >= RdnaSubgroupSize &&
                (subgroupSizeControl.RequiredSubgroupSizeStages & ShaderStageFlags.ComputeBit) != 0;
            _canRequireComputeSubgroup64 =
                subgroupSizeControl.MinSubgroupSize <= Wave64SubgroupSize &&
                subgroupSizeControl.MaxSubgroupSize >= Wave64SubgroupSize &&
                (subgroupSizeControl.RequiredSubgroupSizeStages & ShaderStageFlags.ComputeBit) != 0;
            _maxComputeWorkgroupSubgroups = subgroupSizeControl.MaxComputeWorkgroupSubgroups;
            _maxPushDescriptors = pushDescriptorProperties.MaxPushDescriptors;
            _shaderDescriptorLimits = properties.Limits;
            _noAttachmentSampleCounts = properties.Limits.FramebufferNoAttachmentsSampleCounts;
            _maxComputeWorkGroupCountX = properties.Limits.MaxComputeWorkGroupCount[0];
            _maxComputeWorkGroupCountY = properties.Limits.MaxComputeWorkGroupCount[1];
            _maxComputeWorkGroupCountZ = properties.Limits.MaxComputeWorkGroupCount[2];
            _maxComputeWorkGroupSizeX = properties.Limits.MaxComputeWorkGroupSize[0];
            _maxComputeWorkGroupSizeY = properties.Limits.MaxComputeWorkGroupSize[1];
            _maxComputeWorkGroupSizeZ = properties.Limits.MaxComputeWorkGroupSize[2];
            _maxComputeWorkGroupInvocations = properties.Limits.MaxComputeWorkGroupInvocations;
            _renderHostLimits = new RenderHostLimits(
                properties.Limits.MaxFramebufferWidth,
                properties.Limits.MaxFramebufferHeight,
                properties.Limits.MaxViewportDimensions[0],
                properties.Limits.MaxViewportDimensions[1]);
            _minStorageBufferOffsetAlignment = Math.Max(
                properties.Limits.MinStorageBufferOffsetAlignment,
                1UL);
            if (GuestStorageBufferOffsetAlignment %
                _minStorageBufferOffsetAlignment != 0)
            {
                throw new InvalidOperationException(
                    $"Vulkan storage-buffer alignment " +
                    $"{_minStorageBufferOffsetAlignment} is not compatible with " +
                    $"the portable alias alignment " +
                    $"{GuestStorageBufferOffsetAlignment}");
            }
            Console.Error.WriteLine(
                $"[LOADER][INFO] Vulkan compute limits groups=" +
                $"{_maxComputeWorkGroupCountX}x{_maxComputeWorkGroupCountY}x{_maxComputeWorkGroupCountZ} " +
                $"local={_maxComputeWorkGroupSizeX}x{_maxComputeWorkGroupSizeY}x" +
                $"{_maxComputeWorkGroupSizeZ} invocations={_maxComputeWorkGroupInvocations} " +
                $"storage_alignment={_minStorageBufferOffsetAlignment}");
            Console.Error.WriteLine(
                $"[LOADER][INFO] Vulkan subgroup default={subgroup.SubgroupSize} " +
                $"stages={subgroup.SupportedStages} ops={subgroup.SupportedOperations} " +
                $"size_control={subgroupSizeControl.MinSubgroupSize}-" +
                $"{subgroupSizeControl.MaxSubgroupSize} " +
                $"required_stages={subgroupSizeControl.RequiredSubgroupSizeStages} " +
                $"max_compute_subgroups=" +
                $"{subgroupSizeControl.MaxComputeWorkgroupSubgroups}");
            var graphicsSubgroupOverride =
                Environment.GetEnvironmentVariable("SHARPEMU_GRAPHICS_SUBGROUPS");
            var graphicsSubgroupMode = graphicsSubgroupOverride switch
            {
                "0" => "forced-off",
                "1" => "forced-on",
                _ when GraphicsSubgroupOperationsEnabled => "auto-native-wave32",
                _ => "auto-fallback",
            };
            Console.Error.WriteLine(
                $"[LOADER][INFO] Vulkan shaderSignedZeroInfNanPreserveFloat32 " +
                $"enabled={_supportsShaderSignedZeroInfNanPreserveFloat32}");
            Console.Error.WriteLine(
                $"[LOADER][INFO] Vulkan graphics subgroup operations " +
                $"enabled={GraphicsSubgroupOperationsEnabled} " +
                $"mode={graphicsSubgroupMode} compute_subgroups=unchanged");
        }

        // A second queue family for buffer readbacks (see VulkanAsyncReadback): a transfer-only
        // family first, then a compute family. SHARPEMU_ASYNC_READBACK=0 keeps one queue.
        private uint? _readbackQueueFamilyIndex;
        private Queue _readbackQueue;

        private bool SupportsPresentQueue()
        {
            if (!OperatingSystem.IsWindows() || _streamline is not null)
            {
                return false;
            }

            uint count = 0;
            _vk.GetPhysicalDeviceQueueFamilyProperties(_physicalDevice, &count, null);
            var families = stackalloc QueueFamilyProperties[(int)count];
            _vk.GetPhysicalDeviceQueueFamilyProperties(_physicalDevice, &count, families);
            return families[_queueFamilyIndex].QueueCount > 1;
        }

        private uint? SelectReadbackQueueFamily()
        {
            if (string.Equals(Environment.GetEnvironmentVariable("SHARPEMU_ASYNC_READBACK"), "0", StringComparison.Ordinal))
            {
                return null;
            }

            uint count = 0;
            _vk.GetPhysicalDeviceQueueFamilyProperties(_physicalDevice, &count, null);
            var families = new QueueFamilyProperties[count];
            fixed (QueueFamilyProperties* pointer = families)
            {
                _vk.GetPhysicalDeviceQueueFamilyProperties(_physicalDevice, &count, pointer);
            }

            uint? compute = null;
            for (uint index = 0; index < count; index++)
            {
                var flags = families[index].QueueFlags;
                if (index == _queueFamilyIndex || families[index].QueueCount == 0)
                {
                    continue;
                }

                if ((flags & QueueFlags.TransferBit) != 0 && (flags & (QueueFlags.GraphicsBit | QueueFlags.ComputeBit)) == 0)
                {
                    return index;
                }

                if ((flags & QueueFlags.ComputeBit) != 0 && (flags & QueueFlags.GraphicsBit) == 0)
                {
                    compute ??= index;
                }
            }

            return compute;
        }

        private bool _supportsFragmentShaderBarycentric;
        private bool _supportsPixelInterlock;
        private bool _supportsPerVertexPixelInputs;
        private bool _supportsShaderLayer;
        private bool _supportsShaderResourceMinLod;
        private bool _supportsShaderViewportIndex;
        internal bool _supportsShaderStencilExport;
        internal bool _supportsShaderClipDistance;
        private bool _supportsShaderCullDistance;
        internal bool _supportsMeshShader;
        // Task shaders for task-launched mesh draws (MeshTaskLaunch), off with SHARPEMU_MESH_TASK_LAUNCH=0.
        internal bool _supportsTaskShader;
        internal MeshShaderLimits _meshShaderLimits;
        internal delegate* unmanaged<CommandBuffer, uint, uint, uint, void> _cmdDrawMeshTasks;
        private const string FragmentShaderBarycentricExtensionName = "VK_KHR_fragment_shader_barycentric";
        private const string Maintenance5ExtensionName = "VK_KHR_maintenance5";
        private const string Maintenance7ExtensionName = "VK_KHR_maintenance7";
        private const string NestedCommandBufferExtensionName = "VK_EXT_nested_command_buffer";
        private const string UnusedAttachmentsExtensionName = "VK_EXT_dynamic_rendering_unused_attachments";
        internal bool _supportsSecondaryScopes;
        internal bool _supportsUnusedAttachments;
        // SHARPEMU_GPU_CHECKPOINTS=1: see GpuHangReport.
        private const string DeviceCheckpointsExtensionName = "VK_NV_device_diagnostic_checkpoints";
        private const string ImageViewMinLodExtensionName = "VK_EXT_image_view_min_lod";
        private const string FillRectangleExtensionName = "VK_NV_fill_rectangle";
        private const string NvMixedSamplesExtensionName = "VK_NV_framebuffer_mixed_samples";
        private const string AmdMixedSamplesExtensionName = "VK_AMD_mixed_attachment_samples";
        // Color attachments may have fewer samples than the depth attachment (AMD hardware allows it).
        internal bool _supportsMixedAttachmentSamples;
        private string? _mixedSamplesExtensionName;
        private const string ShaderImageAtomicInt64ExtensionName = "VK_EXT_shader_image_atomic_int64";
        private const string ShaderClockExtensionName = "VK_KHR_shader_clock";
        private const string ShaderFmaExtensionName = "VK_KHR_shader_fma";
        private const string MaximalReconvergenceExtensionName = "VK_KHR_shader_maximal_reconvergence";
        private const string UnifiedImageLayoutsExtensionName = "VK_KHR_unified_image_layouts";
        private bool _supportsImageViewMinLod;
        private bool _supportsMaintenance8;
        // Minimum and maximum sampler reductions (the sampler descriptor's FILTER_MODE).
        private bool _supportsSamplerFilterMinmax;
        private string _deviceConfigurationSignature = "";
        // The clock extension of a device that can tell when it gets to an end-of-pipe clock write.
        private string? _endOfPipeClockExtension;
        private bool _dynamicStorageImageIndexing;
        private bool _nonUniformStorageImageIndexing;

        private static string DeviceConfigurationSignature(byte** extensions, uint count, StreamlineRuntime? streamline)
        {
            var names = new List<string>();
            for (var index = 0; index < count; index++)
            {
                if (SilkMarshal.PtrToString((nint)extensions[index]) is { } name and not (Maintenance7ExtensionName or NestedCommandBufferExtensionName or UnusedAttachmentsExtensionName) &&
                    !EndOfPipeClock.Extensions.Contains(name))
                {
                    names.Add(name);
                }
            }

            names.Sort(StringComparer.Ordinal);
            var signature = "ext:" + string.Join(',', names);
            return streamline is null
                ? signature
                : $"{signature};sl12:{string.Join(',', streamline.Features12)};sl13:{string.Join(',', streamline.Features13)}";
        }
        private const string MeshShaderExtensionName = "VK_EXT_mesh_shader";
        private bool _supportsUnifiedImageLayouts;

        private void CreateDevice()
        {
            var priority = 1.0f;
            var graphicsPriorities = stackalloc float[2] { 1.0f, 1.0f };
            var presentsOnOwnQueue = SupportsPresentQueue();
            var queueInfos = stackalloc DeviceQueueCreateInfo[2];
            queueInfos[0] = new DeviceQueueCreateInfo
            {
                SType = StructureType.DeviceQueueCreateInfo,
                QueueFamilyIndex = _queueFamilyIndex,
                QueueCount = presentsOnOwnQueue ? 2u : 1u,
                PQueuePriorities = graphicsPriorities,
            };
            var queueInfoCount = 1u;
            _readbackQueueFamilyIndex = SelectReadbackQueueFamily();
            if (_readbackQueueFamilyIndex is { } readbackFamily)
            {
                queueInfos[1] = new DeviceQueueCreateInfo
                {
                    SType = StructureType.DeviceQueueCreateInfo,
                    QueueFamilyIndex = readbackFamily,
                    QueueCount = 1,
                    PQueuePriorities = &priority,
                };
                queueInfoCount = 2;
            }
            _vk.GetPhysicalDeviceFeatures(_physicalDevice, out var supportedFeatures);
            if (!supportedFeatures.FragmentStoresAndAtomics)
            {
                ShaderCompiler.Resources.ResourceMaterializer.RecordMipStatistics = false;
            }

            _supportsIndependentBlend = supportedFeatures.IndependentBlend;
            _supportsDualSourceBlend = supportedFeatures.DualSrcBlend;
            _supportsDepthBiasClamp = supportedFeatures.DepthBiasClamp;
            _supportsDepthBounds = supportedFeatures.DepthBounds;
            _supportsShaderClipDistance = supportedFeatures.ShaderClipDistance;
            _supportsShaderCullDistance = supportedFeatures.ShaderCullDistance;
            _supportsFillRectangle = IsDeviceExtensionAvailable(FillRectangleExtensionName);
            _mixedSamplesExtensionName = IsDeviceExtensionAvailable(NvMixedSamplesExtensionName) ? NvMixedSamplesExtensionName
                : IsDeviceExtensionAvailable(AmdMixedSamplesExtensionName) ? AmdMixedSamplesExtensionName : null;
            _supportsMixedAttachmentSamples = _mixedSamplesExtensionName is not null;
            Console.Error.WriteLine(
                $"[LOADER][INFO] Mixed color and depth sample counts: {_mixedSamplesExtensionName ?? "unsupported"}");
            _supportsRectangleGeometry = supportedFeatures.GeometryShader;
            _supportsFillModeNonSolid = supportedFeatures.FillModeNonSolid;
            _supportsTessellation = supportedFeatures.TessellationShader;
            _supportsPreciseOcclusion = supportedFeatures.OcclusionQueryPrecise;
            var recordsStrands = Agc.AgcExports.DirectDrawsEnabled && supportedFeatures.InheritedQueries;
            var sparseTable = SparseAddressTable.CanEnable(_vk, _physicalDevice, _queueFamilyIndex, supportedFeatures);
            var enabledFeatures = new PhysicalDeviceFeatures
            {
                SparseBinding = sparseTable,
                SparseResidencyBuffer = sparseTable,
                TessellationShader = supportedFeatures.TessellationShader,
                DepthBounds = supportedFeatures.DepthBounds,
                FillModeNonSolid = supportedFeatures.FillModeNonSolid,
                GeometryShader = supportedFeatures.GeometryShader,
                OcclusionQueryPrecise = supportedFeatures.OcclusionQueryPrecise,
                InheritedQueries = recordsStrands,
                IndependentBlend = supportedFeatures.IndependentBlend,
                ImageCubeArray = supportedFeatures.ImageCubeArray,
                DualSrcBlend = supportedFeatures.DualSrcBlend,
                VertexPipelineStoresAndAtomics = supportedFeatures.VertexPipelineStoresAndAtomics,
                FragmentStoresAndAtomics = supportedFeatures.FragmentStoresAndAtomics,
                ShaderInt64 = supportedFeatures.ShaderInt64,
                ShaderFloat64 = supportedFeatures.ShaderFloat64,
                ShaderClipDistance = supportedFeatures.ShaderClipDistance,
                ShaderCullDistance = supportedFeatures.ShaderCullDistance,
                ShaderImageGatherExtended = supportedFeatures.ShaderImageGatherExtended,
                ShaderResourceMinLod = supportedFeatures.ShaderResourceMinLod,
                ShaderStorageImageMultisample = _storageImageMultisample = supportedFeatures.ShaderStorageImageMultisample,
                ShaderStorageImageArrayDynamicIndexing = _dynamicStorageImageIndexing = supportedFeatures.ShaderStorageImageArrayDynamicIndexing,
                ShaderSampledImageArrayDynamicIndexing = supportedFeatures.ShaderSampledImageArrayDynamicIndexing,
                ShaderStorageImageExtendedFormats = _storageImageExtendedFormats = supportedFeatures.ShaderStorageImageExtendedFormats,
                ShaderStorageImageReadWithoutFormat = supportedFeatures.ShaderStorageImageReadWithoutFormat,
                ShaderStorageImageWriteWithoutFormat = supportedFeatures.ShaderStorageImageWriteWithoutFormat,
                TextureCompressionBC = supportedFeatures.TextureCompressionBC,
                RobustBufferAccess = supportedFeatures.RobustBufferAccess,
                DepthBiasClamp = supportedFeatures.DepthBiasClamp,
                DepthClamp = supportedFeatures.DepthClamp,
                SampleRateShading = supportedFeatures.SampleRateShading,
                SamplerAnisotropy = supportedFeatures.SamplerAnisotropy,
                DrawIndirectFirstInstance = _drawIndirectFirstInstance = supportedFeatures.DrawIndirectFirstInstance,
            };

            if (!supportedFeatures.SampleRateShading)
            {
                throw new InvalidOperationException(
                    "The GPU does not support sampleRateShading, which the multisample depth conversion needs.");
            }

            if (!supportedFeatures.RobustBufferAccess)
            {
                Console.Error.WriteLine(
                    "[LOADER][WARN] GPU does not support robustBufferAccess " +
                    "translated shaders performing out-of-bounds buffer access may cause device loss.");
            }

            if (!supportedFeatures.ShaderInt64)
            {
                throw SubmissionScheduler.Fatal(
                    "The device lacks the shaderInt64 feature, which the device-address programs need.");
            }

            if (!supportedFeatures.ShaderFloat64)
            {
                Console.Error.WriteLine(
                    "[LOADER][WARN] GPU does not support shaderFloat64 " +
                    "translated shaders using double precision will fail.");
            }



            if (!supportedFeatures.VertexPipelineStoresAndAtomics || !supportedFeatures.FragmentStoresAndAtomics)
            {
                Console.Error.WriteLine(
                    "[LOADER][WARN] GPU does not support vertexPipelineStoresAndAtomics/fragmentStoresAndAtomics " +
                    "translated shaders using storage buffers in vertex/fragment stages may fail.");
            }

            if (!supportedFeatures.DualSrcBlend)
            {
                Console.Error.WriteLine(
                    "[LOADER][WARN] GPU does not support dualSrcBlend " +
                    "blends that read SRC1 factors fall back to a single source.");
            }

            _supportsShaderResourceMinLod = supportedFeatures.ShaderResourceMinLod;

            if (!supportedFeatures.ShaderImageGatherExtended)
            {
                Console.Error.WriteLine(
                    "[LOADER][WARN] GPU does not support shaderImageGatherExtended " +
                    "translated shaders using image gather with offsets/LOD/bias will fail.");
            }

            if (!supportedFeatures.ShaderStorageImageReadWithoutFormat ||
                !supportedFeatures.ShaderStorageImageWriteWithoutFormat)
            {
                Console.Error.WriteLine(
                    "[LOADER][WARN] GPU does not support shaderStorageImage(Read|Write)WithoutFormat " +
                    "translated shaders using unformatted storage image load/store will fail.");
            }

            if (!supportedFeatures.TextureCompressionBC)
            {
                Console.Error.WriteLine(
                    "[LOADER][WARN] GPU does not support textureCompressionBC " +
                    "guest BC1-BC7 textures cannot be sampled directly.");
            }

            var barycentricFeatures = new PhysicalDeviceFragmentShaderBarycentricFeaturesKHR
            {
                SType = StructureType.PhysicalDeviceFragmentShaderBarycentricFeaturesKhr,
            };
            if (IsDeviceExtensionAvailable(FragmentShaderBarycentricExtensionName))
            {
                var barycentricQuery = new PhysicalDeviceFeatures2
                {
                    SType = StructureType.PhysicalDeviceFeatures2,
                    PNext = &barycentricFeatures,
                };
                _vk.GetPhysicalDeviceFeatures2(_physicalDevice, &barycentricQuery);
                _supportsFragmentShaderBarycentric = barycentricFeatures.FragmentShaderBarycentric;
            }

            // With maintenance5 a vertex program that writes no PointSize draws 1-pixel points. The
            // guest sizes points from PA_SU_POINT_SIZE, which is not modelled; without the feature a
            // point-list pipeline whose program does not export a size is invalid.
            var maintenance5Features = new PhysicalDeviceMaintenance5FeaturesKHR
            {
                SType = StructureType.PhysicalDeviceMaintenance5FeaturesKhr,
            };
            var supportsMaintenance5 = false;
            if (IsDeviceExtensionAvailable(Maintenance5ExtensionName))
            {
                var maintenance5Query = new PhysicalDeviceFeatures2
                {
                    SType = StructureType.PhysicalDeviceFeatures2,
                    PNext = &maintenance5Features,
                };
                _vk.GetPhysicalDeviceFeatures2(_physicalDevice, &maintenance5Query);
                supportsMaintenance5 = maintenance5Features.Maintenance5;
            }

            var maintenance7Features = new PhysicalDeviceMaintenance7FeaturesKHR
            {
                SType = StructureType.PhysicalDeviceMaintenance7FeaturesKhr,
            };
            var nestedCommandBufferFeatures = new PhysicalDeviceNestedCommandBufferFeaturesEXT
            {
                SType = StructureType.PhysicalDeviceNestedCommandBufferFeaturesExt,
            };
            string? secondaryScopesName = null;
            if (recordsStrands && IsDeviceExtensionAvailable(Maintenance7ExtensionName))
            {
                var maintenance7Query = new PhysicalDeviceFeatures2 { SType = StructureType.PhysicalDeviceFeatures2, PNext = &maintenance7Features };
                _vk.GetPhysicalDeviceFeatures2(_physicalDevice, &maintenance7Query);
                if (maintenance7Features.Maintenance7) secondaryScopesName = Maintenance7ExtensionName;
            }

            if (recordsStrands && secondaryScopesName is null && IsDeviceExtensionAvailable(NestedCommandBufferExtensionName))
            {
                var nestedQuery = new PhysicalDeviceFeatures2 { SType = StructureType.PhysicalDeviceFeatures2, PNext = &nestedCommandBufferFeatures };
                _vk.GetPhysicalDeviceFeatures2(_physicalDevice, &nestedQuery);
                if (nestedCommandBufferFeatures.NestedCommandBufferRendering) secondaryScopesName = NestedCommandBufferExtensionName;
            }

            _supportsSecondaryScopes = secondaryScopesName is not null;

            var unusedAttachmentFeatures = new PhysicalDeviceDynamicRenderingUnusedAttachmentsFeaturesEXT
            {
                SType = StructureType.PhysicalDeviceDynamicRenderingUnusedAttachmentsFeaturesExt,
            };
            if (IsDeviceExtensionAvailable(UnusedAttachmentsExtensionName))
            {
                var unusedAttachmentQuery = new PhysicalDeviceFeatures2 { SType = StructureType.PhysicalDeviceFeatures2, PNext = &unusedAttachmentFeatures };
                _vk.GetPhysicalDeviceFeatures2(_physicalDevice, &unusedAttachmentQuery);
                _supportsUnusedAttachments = unusedAttachmentFeatures.DynamicRenderingUnusedAttachments;
            }

            var pipelineBinaryFeatures = new PhysicalDevicePipelineBinaryFeaturesKHR
            {
                SType = StructureType.PhysicalDevicePipelineBinaryFeaturesKhr,
            };
            if (supportsMaintenance5 && PipelineBinariesRequested() && IsDeviceExtensionAvailable(PipelineBinaryExtensionName))
            {
                var pipelineBinaryQuery = new PhysicalDeviceFeatures2
                {
                    SType = StructureType.PhysicalDeviceFeatures2,
                    PNext = &pipelineBinaryFeatures,
                };
                _vk.GetPhysicalDeviceFeatures2(_physicalDevice, &pipelineBinaryQuery);
                _supportsPipelineBinaries = pipelineBinaryFeatures.PipelineBinaries;
            }

            var graphicsPipelineLibraryFeatures = new PhysicalDeviceGraphicsPipelineLibraryFeaturesEXT
            {
                SType = StructureType.PhysicalDeviceGraphicsPipelineLibraryFeaturesExt,
            };
            if (GraphicsPipelineLibrariesRequested() && IsDeviceExtensionAvailable(PipelineLibraryExtensionName) &&
                IsDeviceExtensionAvailable(GraphicsPipelineLibraryExtensionName))
            {
                var libraryProperties = new PhysicalDeviceGraphicsPipelineLibraryPropertiesEXT
                {
                    SType = StructureType.PhysicalDeviceGraphicsPipelineLibraryPropertiesExt,
                };
                var libraryPropertiesQuery = new PhysicalDeviceProperties2
                {
                    SType = StructureType.PhysicalDeviceProperties2,
                    PNext = &libraryProperties,
                };
                _vk.GetPhysicalDeviceProperties2(_physicalDevice, &libraryPropertiesQuery);
                var libraryQuery = new PhysicalDeviceFeatures2
                {
                    SType = StructureType.PhysicalDeviceFeatures2,
                    PNext = &graphicsPipelineLibraryFeatures,
                };
                _vk.GetPhysicalDeviceFeatures2(_physicalDevice, &libraryQuery);
                _graphicsPipelineLibraries = (bool)graphicsPipelineLibraryFeatures.GraphicsPipelineLibrary &&
                    (bool)libraryProperties.GraphicsPipelineLibraryFastLinking;
            }

            var imageViewMinLodFeatures = new PhysicalDeviceImageViewMinLodFeaturesEXT
            {
                SType = StructureType.PhysicalDeviceImageViewMinLodFeaturesExt,
            };
            if (IsDeviceExtensionAvailable(ImageViewMinLodExtensionName))
            {
                var imageViewMinLodQuery = new PhysicalDeviceFeatures2
                {
                    SType = StructureType.PhysicalDeviceFeatures2,
                    PNext = &imageViewMinLodFeatures,
                };
                _vk.GetPhysicalDeviceFeatures2(_physicalDevice, &imageViewMinLodQuery);
                _supportsImageViewMinLod = imageViewMinLodFeatures.MinLod;
            }

            var imageAtomicInt64Features = new PhysicalDeviceShaderImageAtomicInt64FeaturesEXT
            {
                SType = StructureType.PhysicalDeviceShaderImageAtomicInt64FeaturesExt,
            };
            var supportsImageInt64Atomics = false;
            if (supportedFeatures.ShaderInt64 && IsDeviceExtensionAvailable(ShaderImageAtomicInt64ExtensionName))
            {
                var imageAtomicInt64Query = new PhysicalDeviceFeatures2
                {
                    SType = StructureType.PhysicalDeviceFeatures2,
                    PNext = &imageAtomicInt64Features,
                };
                _vk.GetPhysicalDeviceFeatures2(_physicalDevice, &imageAtomicInt64Query);
                supportsImageInt64Atomics = imageAtomicInt64Features.ShaderImageInt64Atomics;
            }

            SetImageInt64AtomicsCapability(supportsImageInt64Atomics);

            var shaderClockFeatures = new PhysicalDeviceShaderClockFeaturesKHR
            {
                SType = StructureType.PhysicalDeviceShaderClockFeaturesKhr,
            };
            var supportsShaderDeviceClock = false;
            if (supportedFeatures.ShaderInt64 && IsDeviceExtensionAvailable(ShaderClockExtensionName))
            {
                var shaderClockQuery = new PhysicalDeviceFeatures2
                {
                    SType = StructureType.PhysicalDeviceFeatures2,
                    PNext = &shaderClockFeatures,
                };
                _vk.GetPhysicalDeviceFeatures2(_physicalDevice, &shaderClockQuery);
                supportsShaderDeviceClock = shaderClockFeatures.ShaderDeviceClock;
            }

            SetShaderDeviceClockCapability(supportsShaderDeviceClock);

            var shaderFmaFeatures = new PhysicalDeviceShaderFmaFeaturesKHR
            {
                SType = StructureType.PhysicalDeviceShaderFmaFeaturesKhr,
            };
            if (IsDeviceExtensionAvailable(ShaderFmaExtensionName))
            {
                var shaderFmaQuery = new PhysicalDeviceFeatures2
                {
                    SType = StructureType.PhysicalDeviceFeatures2,
                    PNext = &shaderFmaFeatures,
                };
                _vk.GetPhysicalDeviceFeatures2(_physicalDevice, &shaderFmaQuery);
                _supportsFmaFloat16 = shaderFmaFeatures.ShaderFmaFloat16;
            }

            var maximalReconvergenceFeatures = new PhysicalDeviceShaderMaximalReconvergenceFeaturesKHR
            {
                SType = StructureType.PhysicalDeviceShaderMaximalReconvergenceFeaturesKhr,
            };
            if (IsDeviceExtensionAvailable(MaximalReconvergenceExtensionName))
            {
                var maximalReconvergenceQuery = new PhysicalDeviceFeatures2
                {
                    SType = StructureType.PhysicalDeviceFeatures2,
                    PNext = &maximalReconvergenceFeatures,
                };
                _vk.GetPhysicalDeviceFeatures2(_physicalDevice, &maximalReconvergenceQuery);
                _maximalReconvergence = maximalReconvergenceFeatures.ShaderMaximalReconvergence;
            }
            if (!supportsImageInt64Atomics)
            {
                Console.Error.WriteLine(
                    "[LOADER][WARN] GPU does not support shaderImageInt64Atomics " +
                    "translated shaders using an atomic on a 64-bit image texel will fail to compile.");
            }

            var unifiedImageLayoutsFeatures = new PhysicalDeviceUnifiedImageLayoutsFeaturesKHR
            {
                SType = StructureType.PhysicalDeviceUnifiedImageLayoutsFeaturesKhr,
            };
            if (IsDeviceExtensionAvailable(UnifiedImageLayoutsExtensionName))
            {
                var unifiedImageLayoutsQuery = new PhysicalDeviceFeatures2
                {
                    SType = StructureType.PhysicalDeviceFeatures2,
                    PNext = &unifiedImageLayoutsFeatures,
                };
                _vk.GetPhysicalDeviceFeatures2(_physicalDevice, &unifiedImageLayoutsQuery);
                _supportsUnifiedImageLayouts = unifiedImageLayoutsFeatures.UnifiedImageLayouts;
            }

            _supportsPerVertexPixelInputs = _supportsFragmentShaderBarycentric;

            var provokingVertexFeatures = new PhysicalDeviceProvokingVertexFeaturesEXT
            {
                SType = StructureType.PhysicalDeviceProvokingVertexFeaturesExt,
            };
            if (IsDeviceExtensionAvailable(ProvokingVertexExtensionName))
            {
                var query = new PhysicalDeviceFeatures2
                {
                    SType = StructureType.PhysicalDeviceFeatures2,
                    PNext = &provokingVertexFeatures,
                };
                _vk.GetPhysicalDeviceFeatures2(_physicalDevice, &query);
                var provokingVertexProperties = new PhysicalDeviceProvokingVertexPropertiesEXT
                {
                    SType = StructureType.PhysicalDeviceProvokingVertexPropertiesExt,
                };
                var properties = new PhysicalDeviceProperties2
                {
                    SType = StructureType.PhysicalDeviceProperties2,
                    PNext = &provokingVertexProperties,
                };
                _vk.GetPhysicalDeviceProperties2(_physicalDevice, &properties);
                // Recording may bind both modes while the same rendering scope is open.
                _supportsLastProvokingVertex = provokingVertexFeatures.ProvokingVertexLast && provokingVertexProperties.ProvokingVertexModePerPipeline;
            }

            var depthClipEnableFeatures = new PhysicalDeviceDepthClipEnableFeaturesEXT
            {
                SType = StructureType.PhysicalDeviceDepthClipEnableFeaturesExt,
            };
            var shaderObjectFeatures = new PhysicalDeviceShaderObjectFeaturesEXT
            {
                SType = StructureType.PhysicalDeviceShaderObjectFeaturesExt,
                PNext = &depthClipEnableFeatures,
            };
            var depthClampControlFeatures = new PhysicalDeviceDepthClampControlFeaturesEXT
            {
                SType = StructureType.PhysicalDeviceDepthClampControlFeaturesExt,
                PNext = &shaderObjectFeatures,
            };
            var depthClipControlFeatures = new PhysicalDeviceDepthClipControlFeaturesEXT
            {
                SType = StructureType.PhysicalDeviceDepthClipControlFeaturesExt,
                PNext = &depthClampControlFeatures,
            };
            var colorWriteEnableFeatures = new PhysicalDeviceColorWriteEnableFeaturesEXT
            {
                SType = StructureType.PhysicalDeviceColorWriteEnableFeaturesExt,
                PNext = &depthClipControlFeatures,
            };
            var vulkan13Features = new PhysicalDeviceVulkan13Features
            {
                SType = StructureType.PhysicalDeviceVulkan13Features,
                PNext = &colorWriteEnableFeatures,
            };
            const string interlockExtension = "VK_EXT_fragment_shader_interlock";
            var interlock = new PhysicalDeviceFragmentShaderInterlockFeaturesEXT
            {
                SType = StructureType.PhysicalDeviceFragmentShaderInterlockFeaturesExt,
                PNext = &vulkan13Features,
            };
            var maintenance8Features = new PhysicalDeviceMaintenance8FeaturesKHR
            {
                SType = StructureType.PhysicalDeviceMaintenance8FeaturesKhr,
                PNext = &interlock,
            };
            var robustness2Features = new PhysicalDeviceRobustness2FeaturesEXT
            {
                SType = StructureType.PhysicalDeviceRobustness2FeaturesExt,
                PNext = &maintenance8Features,
            };
            var vulkan12Features = new PhysicalDeviceVulkan12Features
            {
                SType = StructureType.PhysicalDeviceVulkan12Features,
                PNext = &robustness2Features,
            };
            var meshFeatures = new PhysicalDeviceMeshShaderFeaturesEXT
            {
                SType = StructureType.PhysicalDeviceMeshShaderFeaturesExt,
                PNext = &vulkan12Features,
            };
            var meshExtensionAvailable = IsDeviceExtensionAvailable(MeshShaderExtensionName);
            var drawParametersFeatures = new PhysicalDeviceShaderDrawParametersFeatures
            {
                SType = StructureType.PhysicalDeviceShaderDrawParametersFeatures,
                PNext = meshExtensionAvailable ? &meshFeatures : &vulkan12Features,
            };
            var featuresQuery = new PhysicalDeviceFeatures2
            {
                SType = StructureType.PhysicalDeviceFeatures2,
                PNext = &drawParametersFeatures,
            };
            _vk.GetPhysicalDeviceFeatures2(_physicalDevice, &featuresQuery);
            var supportedVulkan12Features = vulkan12Features;
            _endOfPipeClockExtension = vulkan12Features.HostQueryReset ? Array.Find(EndOfPipeClock.Extensions, IsDeviceExtensionAvailable) : null;
            var supportedVulkan13Features = vulkan13Features;
            _supportsMeshShader = meshExtensionAvailable && meshFeatures.MeshShader &&
                vulkan13Features.ComputeFullSubgroups &&
                ((ShaderStageFlags)Volatile.Read(ref _nativeSubgroupShaderStages) & ShaderStageFlags.MeshBitExt) != 0;
            _vk.GetPhysicalDeviceProperties(_physicalDevice, out var taskLimitProperties);
            _supportsTaskShader = MeshTaskLaunch.Configured && _supportsMeshShader && meshFeatures.TaskShader &&
                taskLimitProperties.Limits.MaxPushConstantsSize >=
                    SharpEmu.ShaderCompiler.Vulkan.SpirvMeshTask.PushOffsetBytes + SharpEmu.ShaderCompiler.Vulkan.SpirvMeshTask.IndexedPushWordCount * 4u;
            MeshTaskLaunch.DeviceSupported = _supportsTaskShader;
            if (MeshTaskLaunch.Configured)
            {
                Console.Error.WriteLine($"[GPU][INFO] Task-launched mesh draws: {(_supportsTaskShader ? "on" : "off")} " +
                    $"(task_shader={(bool)meshFeatures.TaskShader} max_push={taskLimitProperties.Limits.MaxPushConstantsSize}).");
            }
            var supportsTimelineSemaphore = vulkan12Features.TimelineSemaphore;
            var supportsBufferDeviceAddress = vulkan12Features.BufferDeviceAddress;
            var supportsSharedInt64Atomics = vulkan12Features.ShaderSharedInt64Atomics;
            var supportsBufferInt64Atomics = vulkan12Features.ShaderBufferInt64Atomics;
            _nativeFloat16Conversions &= vulkan12Features.ShaderFloat16;
            _supportsFmaFloat16 &= _nativeFloat16Conversions;
            Console.Error.WriteLine($"[LOADER][INFO] Vulkan native f16 conversions: {(_nativeFloat16Conversions ? "on" : "off")}");
            _supportsShaderLayer = vulkan12Features.ShaderOutputLayer;
            _supportsShaderViewportIndex = vulkan12Features.ShaderOutputViewportIndex;
            _supportsSamplerFilterMinmax = vulkan12Features.SamplerFilterMinmax;
            _supportsShaderStencilExport = IsDeviceExtensionAvailable("VK_EXT_shader_stencil_export");
            var supportsViewportIndexLayer = IsDeviceExtensionAvailable("VK_EXT_shader_viewport_index_layer") &&
                vulkan12Features.ShaderOutputViewportIndex && vulkan12Features.ShaderOutputLayer;
            _supportsShaderDrawParameters = drawParametersFeatures.ShaderDrawParameters;
            _supportsPixelInterlock = interlock.FragmentShaderPixelInterlock && IsDeviceExtensionAvailable(interlockExtension);
            var supportsMaintenance8 = maintenance8Features.Maintenance8;
            _supportsMaintenance8 = supportsMaintenance8;
            var supportsRobustBufferAccess2 = robustness2Features.RobustBufferAccess2;
            var supportsRobustImageAccess2 = robustness2Features.RobustImageAccess2;
            var supportsNullDescriptor = robustness2Features.NullDescriptor;
            _bindlessHeapSupported = BindlessHeapSupported(in vulkan12Features, supportsNullDescriptor);
            _nonUniformSampledImageIndexing = _bindlessHeapSupported;
            _nonUniformStorageImageIndexing = vulkan12Features.ShaderStorageImageArrayNonUniformIndexing;
            var supportsRobustness2 = supportsRobustImageAccess2 || supportsNullDescriptor;
            _canRequireComputeSubgroup32 &= vulkan13Features.SubgroupSizeControl;
            _canRequireComputeSubgroup64 &= vulkan13Features.SubgroupSizeControl;
            SetSharedInt64AtomicsCapability(supportsSharedInt64Atomics);
            SetBufferInt64AtomicsCapability(supportsBufferInt64Atomics);
            if (!supportsBufferInt64Atomics)
            {
                Console.Error.WriteLine(
                    "[LOADER][WARN] GPU does not support shaderBufferInt64Atomics: " +
                    "64-bit buffer atomics fall back to a non-atomic pair of 32-bit atomics.");
            }
            if (!supportsSharedInt64Atomics)
            {
                Console.Error.WriteLine(
                    "[LOADER][WARN] GPU does not support shaderSharedInt64Atomics " +
                    "64-bit LDS atomics fall back to a non-atomic pair of 32-bit atomics.");
            }

            _vk.GetPhysicalDeviceProperties(_physicalDevice, out var deviceProperties);
            var deviceName = SilkMarshal.PtrToString((nint)deviceProperties.DeviceName) ?? "unknown";
            RequireRenderingFeature(supportedFeatures.ImageCubeArray, "imageCubeArray", deviceName);
            RequireRenderingFeature(vulkan13Features.DynamicRendering, "Vulkan 1.3 dynamicRendering", deviceName);
            RequireRenderingFeature(vulkan13Features.Synchronization2, "Vulkan 1.3 synchronization2", deviceName);
            var supportsColorWriteEnable = colorWriteEnableFeatures.ColorWriteEnable;
            _supportsDepthClipControl = depthClipControlFeatures.DepthClipControl;
            _supportsDepthClipEnable = depthClipEnableFeatures.DepthClipEnable;
            if (!supportsMaintenance8)
            {
                Console.Error.WriteLine(
                    "[LOADER][WARN] GPU does not support VK_KHR_maintenance8 " +
                    "translated shaders using a dynamic texel offset on non-gather image samples will fail.");
            }

            if (!supportsRobustImageAccess2)
            {
                Console.Error.WriteLine(
                    "[LOADER][WARN] GPU does not support VK_EXT_robustness2 robustImageAccess2 " +
                    "translated shaders performing out-of-bounds image access may cause device loss.");
            }

            if (!IsDeviceExtensionAvailable(PushDescriptorExtensionName))
            {
                throw SubmissionScheduler.Fatal($"The device lacks a required rendering feature: device={deviceName} extension={PushDescriptorExtensionName}.");
            }

            var swapchainExtension = (byte*)SilkMarshal.StringToPtr("VK_KHR_swapchain");
            const string memoryBudgetName = "VK_EXT_memory_budget";
            var useMemoryBudget = IsDeviceExtensionAvailable(memoryBudgetName);
            PhysicalDevicePageableDeviceLocalMemoryFeaturesEXT pageable = default;
            PhysicalDeviceMemoryPriorityFeaturesEXT memoryPriority = default;
            var usePriority = IsDeviceExtensionAvailable(GpuResidency.PriorityExtension) &&
                IsDeviceExtensionAvailable(GpuResidency.PageableExtension) && GpuResidency.QueryFeatures(_vk, _physicalDevice, &memoryPriority, &pageable);
            var priorityExtension = usePriority ? (byte*)SilkMarshal.StringToPtr(GpuResidency.PriorityExtension) : null;
            var pageableExtension = usePriority ? (byte*)SilkMarshal.StringToPtr(GpuResidency.PageableExtension) : null;
            var memoryBudgetExtension = useMemoryBudget ? (byte*)SilkMarshal.StringToPtr(memoryBudgetName) : null;
            var pushDescriptorExtension = (byte*)SilkMarshal.StringToPtr(PushDescriptorExtensionName);
            var maintenance8Extension = (byte*)SilkMarshal.StringToPtr("VK_KHR_maintenance8");
            var robustness2Extension = (byte*)SilkMarshal.StringToPtr("VK_EXT_robustness2");
            var portabilitySubsetExtension = (byte*)SilkMarshal.StringToPtr(PortabilitySubsetExtensionName);
            var colorWriteEnableExtension = (byte*)SilkMarshal.StringToPtr(ColorWriteEnableExtensionName);
            var depthClipControlExtension = (byte*)SilkMarshal.StringToPtr(DepthClipControlExtensionName);
            var depthClipEnableExtension = (byte*)SilkMarshal.StringToPtr(DepthClipEnableExtensionName);
            var provokingVertexExtension = (byte*)SilkMarshal.StringToPtr(ProvokingVertexExtensionName);
            _supportsConservativeRasterization = IsDeviceExtensionAvailable(ConservativeRasterizationExtensionName);
            if (!_supportsConservativeRasterization)
                Console.Error.WriteLine($"[LOADER][WARN] GPU does not support {ConservativeRasterizationExtensionName}: draws that ask for it cover fewer pixels.");
            var conservativeRasterizationExtension = (byte*)SilkMarshal.StringToPtr(ConservativeRasterizationExtensionName);
            // The guest viewport may map depth outside [0, 1], and a float depth buffer keeps those values.
            _supportsDepthRangeUnrestricted = IsDeviceExtensionAvailable(DepthRangeUnrestrictedExtensionName);
            var depthRangeUnrestrictedExtension = (byte*)SilkMarshal.StringToPtr(DepthRangeUnrestrictedExtensionName);
            // Clamping to the guest's bounds needs clipping to stay a separate state, and bounds outside [0, 1].
            _supportsGuestDepthClamp = depthClampControlFeatures.DepthClampControl && supportedFeatures.DepthClamp &&
                _supportsDepthClipEnable && _supportsDepthRangeUnrestricted && IsDeviceExtensionAvailable(DepthClampControlExtensionName);
            var depthClampControlExtension = (byte*)SilkMarshal.StringToPtr(DepthClampControlExtensionName);
            // NVIDIA gives vkCmdSetDepthClampRangeEXT only when shader objects are enabled too.
            var enableShaderObject = _supportsGuestDepthClamp && shaderObjectFeatures.ShaderObject && IsDeviceExtensionAvailable(ShaderObjectExtensionName);
            var shaderObjectExtension = (byte*)SilkMarshal.StringToPtr(ShaderObjectExtensionName);
            var barycentricExtension = (byte*)SilkMarshal.StringToPtr(FragmentShaderBarycentricExtensionName);
            var stencilExportExtension = (byte*)SilkMarshal.StringToPtr("VK_EXT_shader_stencil_export");
            var viewportIndexLayerExtension = (byte*)SilkMarshal.StringToPtr("VK_EXT_shader_viewport_index_layer");
            var maintenance5Extension = (byte*)SilkMarshal.StringToPtr(Maintenance5ExtensionName);
            var secondaryScopesExtension = secondaryScopesName is null ? null : (byte*)SilkMarshal.StringToPtr(secondaryScopesName);
            var unusedAttachmentsExtension = _supportsUnusedAttachments ? (byte*)SilkMarshal.StringToPtr(UnusedAttachmentsExtensionName) : null;
            var imageViewMinLodExtension = (byte*)SilkMarshal.StringToPtr(ImageViewMinLodExtensionName);
            var fillRectangleExtension = (byte*)SilkMarshal.StringToPtr(FillRectangleExtensionName);
            var mixedSamplesExtension = _mixedSamplesExtensionName is null ? null : (byte*)SilkMarshal.StringToPtr(_mixedSamplesExtensionName);
            var meshExtension = (byte*)SilkMarshal.StringToPtr(MeshShaderExtensionName);
            var imageAtomicInt64Extension = (byte*)SilkMarshal.StringToPtr(ShaderImageAtomicInt64ExtensionName);
            var unifiedImageLayoutsExtension = (byte*)SilkMarshal.StringToPtr(UnifiedImageLayoutsExtensionName);
            var shaderClockExtension = (byte*)SilkMarshal.StringToPtr(ShaderClockExtensionName);
            var shaderFmaExtension = (byte*)SilkMarshal.StringToPtr(ShaderFmaExtensionName);
            var maximalReconvergenceExtension = (byte*)SilkMarshal.StringToPtr(MaximalReconvergenceExtensionName);
            var pipelineBinaryExtension = (byte*)SilkMarshal.StringToPtr(PipelineBinaryExtensionName);
            var pipelineLibraryExtension = (byte*)SilkMarshal.StringToPtr(PipelineLibraryExtensionName);
            var graphicsPipelineLibraryExtension = (byte*)SilkMarshal.StringToPtr(GraphicsPipelineLibraryExtensionName);
            var deviceFaultExtension = (byte*)SilkMarshal.StringToPtr("VK_EXT_device_fault");
            var enableCheckpoints = SharpEmu.Libs.Gpu.Vulkan.GpuHangReport.Enabled && IsDeviceExtensionAvailable(DeviceCheckpointsExtensionName);
            var deviceCheckpointsExtension = (byte*)SilkMarshal.StringToPtr(DeviceCheckpointsExtensionName);
            var deviceFaultEnabled = false;
            var streamlineDeviceExtensions = _streamline?.DeviceExtensions ?? [];
            var dynamicExtensionPointers = new List<nint>();
            try
            {
                var extensions = stackalloc byte*[40 + FsrDeviceFeatures.ExtensionCount + streamlineDeviceExtensions.Count + (_xess?.DeviceExtensions.Count ?? 0)];
                var extensionCount = 0u;
                extensions[extensionCount++] = swapchainExtension;
                if (enableCheckpoints)
                {
                    extensions[extensionCount++] = deviceCheckpointsExtension;
                }
                if (_supportsShaderStencilExport)
                    extensions[extensionCount++] = stencilExportExtension;
                if (useMemoryBudget)
                    extensions[extensionCount++] = memoryBudgetExtension;
                if (usePriority)
                {
                    extensions[extensionCount++] = priorityExtension;
                    extensions[extensionCount++] = pageableExtension;
                }
                extensions[extensionCount++] = pushDescriptorExtension;
                if (_endOfPipeClockExtension is not null)
                {
                    var pointer = SilkMarshal.StringToPtr(_endOfPipeClockExtension);
                    dynamicExtensionPointers.Add(pointer);
                    extensions[extensionCount++] = (byte*)pointer;
                }
                if (supportsViewportIndexLayer)
                {
                    extensions[extensionCount++] = viewportIndexLayerExtension;
                }
                if (_supportsFragmentShaderBarycentric)
                {
                    extensions[extensionCount++] = barycentricExtension;
                }
                if (_supportsMeshShader)
                {
                    extensions[extensionCount++] = meshExtension;
                }
                if (supportsColorWriteEnable)
                {
                    extensions[extensionCount++] = colorWriteEnableExtension;
                }

                if (_supportsDepthClipControl)
                {
                    extensions[extensionCount++] = depthClipControlExtension;
                }

                if (_supportsDepthClipEnable)
                {
                    extensions[extensionCount++] = depthClipEnableExtension;
                }

                if (_supportsLastProvokingVertex)
                {
                    extensions[extensionCount++] = provokingVertexExtension;
                }

                if (_supportsConservativeRasterization)
                {
                    extensions[extensionCount++] = conservativeRasterizationExtension;
                }

                if (_supportsDepthRangeUnrestricted)
                {
                    extensions[extensionCount++] = depthRangeUnrestrictedExtension;
                }

                if (_supportsGuestDepthClamp)
                {
                    extensions[extensionCount++] = depthClampControlExtension;
                }

                if (enableShaderObject)
                {
                    extensions[extensionCount++] = shaderObjectExtension;
                }

                if (supportsMaintenance8)
                {
                    extensions[extensionCount++] = maintenance8Extension;
                }

                if (supportsMaintenance5)
                {
                    extensions[extensionCount++] = maintenance5Extension;
                }

                if (secondaryScopesExtension is not null)
                {
                    extensions[extensionCount++] = secondaryScopesExtension;
                }

                if (unusedAttachmentsExtension is not null)
                {
                    extensions[extensionCount++] = unusedAttachmentsExtension;
                }

                if (_supportsPipelineBinaries)
                {
                    extensions[extensionCount++] = pipelineBinaryExtension;
                }

                if (_supportsImageViewMinLod)
                {
                    extensions[extensionCount++] = imageViewMinLodExtension;
                }

                if (_supportsUnifiedImageLayouts)
                {
                    extensions[extensionCount++] = unifiedImageLayoutsExtension;
                }

                if (_supportsFillRectangle)
                {
                    extensions[extensionCount++] = fillRectangleExtension;
                }

                if (mixedSamplesExtension is not null)
                {
                    extensions[extensionCount++] = mixedSamplesExtension;
                }

                if (supportsImageInt64Atomics)
                {
                    extensions[extensionCount++] = imageAtomicInt64Extension;
                }

                if (supportsShaderDeviceClock)
                {
                    extensions[extensionCount++] = shaderClockExtension;
                }

                if (_supportsFmaFloat16)
                {
                    extensions[extensionCount++] = shaderFmaExtension;
                }

                if (_maximalReconvergence)
                {
                    extensions[extensionCount++] = maximalReconvergenceExtension;
                }

                if (supportsRobustness2)
                {
                    extensions[extensionCount++] = robustness2Extension;
                }

                if (IsDeviceExtensionAvailable(PortabilitySubsetExtensionName))
                {
                    // The spec requires enabling this when the device advertises it.
                    extensions[extensionCount++] = portabilitySubsetExtension;
                }

                maintenance8Features.Maintenance8 = supportsMaintenance8;
                maintenance8Features.PNext = null;
                robustness2Features.RobustBufferAccess2 =
                    supportsRobustBufferAccess2 && supportedFeatures.RobustBufferAccess;
                _robustBufferAccess2Enabled = supportsRobustness2 && (bool)robustness2Features.RobustBufferAccess2;
                robustness2Features.RobustImageAccess2 = supportsRobustImageAccess2;
                robustness2Features.NullDescriptor = supportsNullDescriptor;
                _nullDescriptorEnabled = supportsNullDescriptor;
                ShaderCompiler.Resources.ResourceMaterializer.PredictNullBufferFormats = supportsNullDescriptor;
                robustness2Features.PNext = supportsMaintenance8 ? &maintenance8Features : null;
                if (!supportsTimelineSemaphore)
                {
                    throw SubmissionScheduler.Fatal(
                        "the submission scheduler needs timeline semaphores, which this device lacks");
                }

                if (!supportsBufferDeviceAddress)
                {
                    throw SubmissionScheduler.Fatal(
                        "the buffer store needs bufferDeviceAddress, which this device lacks");
                }

                vulkan12Features = new PhysicalDeviceVulkan12Features
                {
                    SType = StructureType.PhysicalDeviceVulkan12Features,
                    TimelineSemaphore = true,
                    BufferDeviceAddress = true,
                    HostQueryReset = _endOfPipeClockExtension is not null,
                    ShaderSharedInt64Atomics = supportsSharedInt64Atomics,
                    ShaderBufferInt64Atomics = supportsBufferInt64Atomics,
                    ShaderFloat16 = _nativeFloat16Conversions,
                    ShaderOutputLayer = _supportsShaderLayer,
                    ShaderOutputViewportIndex = _supportsShaderViewportIndex,
                    SamplerFilterMinmax = _supportsSamplerFilterMinmax,
                    DescriptorIndexing = _bindlessHeapSupported,
                    RuntimeDescriptorArray = _bindlessHeapSupported,
                    ShaderSampledImageArrayNonUniformIndexing = _bindlessHeapSupported,
                    ShaderStorageImageArrayNonUniformIndexing = _nonUniformStorageImageIndexing,
                    DescriptorBindingSampledImageUpdateAfterBind = _bindlessHeapSupported,
                    DescriptorBindingPartiallyBound = _bindlessHeapSupported,
                    DescriptorBindingUpdateUnusedWhilePending = _bindlessHeapSupported,
                    PNext = supportsRobustness2
                        ? &robustness2Features
                        : (supportsMaintenance8 ? &maintenance8Features : null),
                };
                void* renderingChain = &vulkan12Features;
                if (_supportsPixelInterlock)
                {
                    var pointer = SilkMarshal.StringToPtr(interlockExtension);
                    dynamicExtensionPointers.Add(pointer);
                    extensions[extensionCount++] = (byte*)pointer;
                    interlock.FragmentShaderSampleInterlock = interlock.FragmentShaderShadingRateInterlock = false;
                    interlock.PNext = renderingChain;
                    renderingChain = &interlock;
                }
                if (_supportsMeshShader)
                {
                    meshFeatures = new PhysicalDeviceMeshShaderFeaturesEXT
                    {
                        SType = StructureType.PhysicalDeviceMeshShaderFeaturesExt,
                        MeshShader = true,
                        TaskShader = _supportsTaskShader,
                        PNext = renderingChain,
                    };
                    renderingChain = &meshFeatures;
                }

                if (_supportsShaderDrawParameters)
                {
                    drawParametersFeatures = new PhysicalDeviceShaderDrawParametersFeatures
                    {
                        SType = StructureType.PhysicalDeviceShaderDrawParametersFeatures,
                        ShaderDrawParameters = true,
                        PNext = renderingChain,
                    };
                    renderingChain = &drawParametersFeatures;
                }

                if (_supportsFragmentShaderBarycentric)
                {
                    barycentricFeatures.PNext = renderingChain;
                    renderingChain = &barycentricFeatures;
                }
                if (supportsMaintenance5)
                {
                    maintenance5Features = new PhysicalDeviceMaintenance5FeaturesKHR
                    {
                        SType = StructureType.PhysicalDeviceMaintenance5FeaturesKhr,
                        Maintenance5 = true,
                        PNext = renderingChain,
                    };
                    renderingChain = &maintenance5Features;
                }
                if (secondaryScopesName == Maintenance7ExtensionName)
                {
                    maintenance7Features.PNext = renderingChain;
                    renderingChain = &maintenance7Features;
                }
                else if (secondaryScopesName is not null)
                {
                    nestedCommandBufferFeatures = new PhysicalDeviceNestedCommandBufferFeaturesEXT
                    {
                        SType = StructureType.PhysicalDeviceNestedCommandBufferFeaturesExt,
                        NestedCommandBuffer = nestedCommandBufferFeatures.NestedCommandBuffer,
                        NestedCommandBufferRendering = true,
                        PNext = renderingChain,
                    };
                    renderingChain = &nestedCommandBufferFeatures;
                }
                if (_supportsUnusedAttachments)
                {
                    unusedAttachmentFeatures.PNext = renderingChain;
                    renderingChain = &unusedAttachmentFeatures;
                }
                if (_supportsPipelineBinaries)
                {
                    pipelineBinaryFeatures = new PhysicalDevicePipelineBinaryFeaturesKHR
                    {
                        SType = StructureType.PhysicalDevicePipelineBinaryFeaturesKhr,
                        PipelineBinaries = true,
                        PNext = renderingChain,
                    };
                    renderingChain = &pipelineBinaryFeatures;
                }
                if (_supportsImageViewMinLod)
                {
                    imageViewMinLodFeatures = new PhysicalDeviceImageViewMinLodFeaturesEXT
                    {
                        SType = StructureType.PhysicalDeviceImageViewMinLodFeaturesExt,
                        MinLod = true,
                        PNext = renderingChain,
                    };
                    renderingChain = &imageViewMinLodFeatures;
                }

                if (supportsImageInt64Atomics)
                {
                    imageAtomicInt64Features = new PhysicalDeviceShaderImageAtomicInt64FeaturesEXT
                    {
                        SType = StructureType.PhysicalDeviceShaderImageAtomicInt64FeaturesExt,
                        ShaderImageInt64Atomics = true,
                        PNext = renderingChain,
                    };
                    renderingChain = &imageAtomicInt64Features;
                }

                if (_supportsUnifiedImageLayouts)
                {
                    unifiedImageLayoutsFeatures = new PhysicalDeviceUnifiedImageLayoutsFeaturesKHR
                    {
                        SType = StructureType.PhysicalDeviceUnifiedImageLayoutsFeaturesKhr,
                        UnifiedImageLayouts = true,
                        PNext = renderingChain,
                    };
                    renderingChain = &unifiedImageLayoutsFeatures;
                }
                if (supportsShaderDeviceClock)
                {
                    shaderClockFeatures = new PhysicalDeviceShaderClockFeaturesKHR
                    {
                        SType = StructureType.PhysicalDeviceShaderClockFeaturesKhr,
                        ShaderDeviceClock = true,
                        PNext = renderingChain,
                    };
                    renderingChain = &shaderClockFeatures;
                }
                if (_supportsFmaFloat16)
                {
                    shaderFmaFeatures = new PhysicalDeviceShaderFmaFeaturesKHR
                    {
                        SType = StructureType.PhysicalDeviceShaderFmaFeaturesKhr,
                        ShaderFmaFloat16 = true,
                        PNext = renderingChain,
                    };
                    renderingChain = &shaderFmaFeatures;
                }
                if (_maximalReconvergence)
                {
                    maximalReconvergenceFeatures.PNext = renderingChain;
                    renderingChain = &maximalReconvergenceFeatures;
                }
                if (_supportsDepthClipEnable)
                {
                    depthClipEnableFeatures = new PhysicalDeviceDepthClipEnableFeaturesEXT
                    {
                        SType = StructureType.PhysicalDeviceDepthClipEnableFeaturesExt,
                        DepthClipEnable = true,
                        PNext = renderingChain,
                    };
                    renderingChain = &depthClipEnableFeatures;
                }

                if (_supportsLastProvokingVertex)
                {
                    provokingVertexFeatures = new PhysicalDeviceProvokingVertexFeaturesEXT
                    {
                        SType = StructureType.PhysicalDeviceProvokingVertexFeaturesExt,
                        ProvokingVertexLast = true,
                        PNext = renderingChain,
                    };
                    renderingChain = &provokingVertexFeatures;
                }

                if (_supportsGuestDepthClamp)
                {
                    depthClampControlFeatures = new PhysicalDeviceDepthClampControlFeaturesEXT
                    {
                        SType = StructureType.PhysicalDeviceDepthClampControlFeaturesExt,
                        DepthClampControl = true,
                        PNext = renderingChain,
                    };
                    renderingChain = &depthClampControlFeatures;
                }

                if (enableShaderObject)
                {
                    shaderObjectFeatures = new PhysicalDeviceShaderObjectFeaturesEXT
                    {
                        SType = StructureType.PhysicalDeviceShaderObjectFeaturesExt,
                        ShaderObject = true,
                        PNext = renderingChain,
                    };
                    renderingChain = &shaderObjectFeatures;
                }

                if (_supportsDepthClipControl)
                {
                    depthClipControlFeatures = new PhysicalDeviceDepthClipControlFeaturesEXT
                    {
                        SType = StructureType.PhysicalDeviceDepthClipControlFeaturesExt,
                        DepthClipControl = true,
                        PNext = renderingChain,
                    };
                    renderingChain = &depthClipControlFeatures;
                }

                if (supportsColorWriteEnable)
                {
                    colorWriteEnableFeatures = new PhysicalDeviceColorWriteEnableFeaturesEXT
                    {
                        SType = StructureType.PhysicalDeviceColorWriteEnableFeaturesExt,
                        ColorWriteEnable = true,
                        PNext = renderingChain,
                    };
                    renderingChain = &colorWriteEnableFeatures;
                }

                if (_graphicsPipelineLibraries)
                {
                    extensions[extensionCount++] = pipelineLibraryExtension;
                    extensions[extensionCount++] = graphicsPipelineLibraryExtension;
                    graphicsPipelineLibraryFeatures = new PhysicalDeviceGraphicsPipelineLibraryFeaturesEXT
                    {
                        SType = StructureType.PhysicalDeviceGraphicsPipelineLibraryFeaturesExt,
                        GraphicsPipelineLibrary = true,
                        PNext = renderingChain,
                    };
                    renderingChain = &graphicsPipelineLibraryFeatures;
                }
                var faultFeatures = new PhysicalDeviceFaultFeaturesEXT { SType = StructureType.PhysicalDeviceFaultFeaturesExt };
                if (usePriority)
                {
                    pageable.PNext = renderingChain;
                    renderingChain = &memoryPriority;
                }
                var reportDeviceFaults = false;
                if ((SharpEmu.Libs.Gpu.Vulkan.DeviceFaultReport.Requested || SharpEmu.Libs.Gpu.Vulkan.GpuHangReport.Enabled) && IsDeviceExtensionAvailable("VK_EXT_device_fault"))
                {
                    var faultSupport = new PhysicalDeviceFeatures2
                    {
                        SType = StructureType.PhysicalDeviceFeatures2,
                        PNext = &faultFeatures,
                    };
                    _vk.GetPhysicalDeviceFeatures2(_physicalDevice, &faultSupport);
                    reportDeviceFaults = faultFeatures.DeviceFault;
                    deviceFaultEnabled = reportDeviceFaults;
                    if (reportDeviceFaults)
                    {
                        // VendorBinary is a separate feature; retain only the capabilities the driver reported.
                        extensions[extensionCount++] = deviceFaultExtension;
                        faultFeatures.PNext = renderingChain;
                        renderingChain = &faultFeatures;
                    }
                }

                vulkan13Features = new PhysicalDeviceVulkan13Features
                {
                    SType = StructureType.PhysicalDeviceVulkan13Features,
                    DynamicRendering = true,
                    Synchronization2 = true,
                    SubgroupSizeControl = _canRequireComputeSubgroup32 || _canRequireComputeSubgroup64,
                    ComputeFullSubgroups = _supportsMeshShader,
                    ShaderDemoteToHelperInvocation = true,
                    PNext = renderingChain,
                };
                FsrDeviceFeatures fsrFeatures = default;
                if (WantsFsr)
                {
                    FsrDeviceFeatures.Enable(&fsrFeatures, _vk, _physicalDevice, IsDeviceExtensionAvailable, ref enabledFeatures,
                        ref vulkan12Features, ref vulkan13Features, extensions, ref extensionCount, dynamicExtensionPointers);
                    FsrSeparateDepthStencilLayouts = vulkan12Features.SeparateDepthStencilLayouts;
                }
                if (_streamline is not null)
                {
                    StreamlineDeviceFeatures.Enable(ref vulkan12Features, in supportedVulkan12Features, _streamline.Features12);
                    StreamlineDeviceFeatures.Enable(ref vulkan13Features, in supportedVulkan13Features, _streamline.Features13);
                    var enabledNames = new HashSet<string>(StringComparer.Ordinal);
                    for (var index = 0; index < extensionCount; index++)
                    {
                        if (SilkMarshal.PtrToString((nint)extensions[index]) is { } enabledName)
                        {
                            enabledNames.Add(enabledName);
                        }
                    }

                    foreach (var name in streamlineDeviceExtensions)
                    {
                        if (enabledNames.Add(name) && IsDeviceExtensionAvailable(name))
                        {
                            var pointer = SilkMarshal.StringToPtr(name);
                            dynamicExtensionPointers.Add(pointer);
                            extensions[extensionCount++] = (byte*)pointer;
                        }
                        else if (!IsDeviceExtensionAvailable(name))
                        {
                            Console.Error.WriteLine($"[DLSS][WARN] The GPU lacks {name}, which DLSS asked for.");
                        }
                    }
                }
                PhysicalDeviceMutableDescriptorTypeFeaturesEXT xessMutableDescriptors;
                if (_xess is not null)
                {
                    if (_xess.EnableDeviceFeatures(ref enabledFeatures, ref vulkan12Features, ref vulkan13Features, &xessMutableDescriptors))
                    {
                        var enabledNames = new HashSet<string>(StringComparer.Ordinal);
                        for (var index = 0; index < extensionCount; index++)
                        {
                            if (SilkMarshal.PtrToString((nint)extensions[index]) is { } name)
                            {
                                enabledNames.Add(name);
                            }
                        }
                        foreach (var name in _xess.DeviceExtensions)
                        {
                            if (enabledNames.Add(name))
                            {
                                var pointer = SilkMarshal.StringToPtr(name);
                                dynamicExtensionPointers.Add(pointer);
                                extensions[extensionCount++] = (byte*)pointer;
                            }
                        }
                    }
                    else
                    {
                        _xess.Dispose();
                        _xess = null;
                    }
                }
                var features2 = new PhysicalDeviceFeatures2
                {
                    SType = StructureType.PhysicalDeviceFeatures2,
                    PNext = &vulkan13Features,
                    Features = enabledFeatures,
                };
                var createInfo = new DeviceCreateInfo
                {
                    SType = StructureType.DeviceCreateInfo,
                    PNext = &features2,
                    QueueCreateInfoCount = queueInfoCount,
                    PQueueCreateInfos = queueInfos,
                    EnabledExtensionCount = extensionCount,
                    PpEnabledExtensionNames = extensions,
                };

                _deviceConfigurationSignature = DeviceConfigurationSignature(extensions, extensionCount, _streamline);
                Check(_vk.CreateDevice(_physicalDevice, &createInfo, null, out _device), "vkCreateDevice");
                if (reportDeviceFaults)
                    SharpEmu.Libs.Gpu.Vulkan.DeviceFaultReport.Attach(_vk, _device, faultFeatures.DeviceFaultVendorBinary);
                else if (SharpEmu.Libs.Gpu.Vulkan.DeviceFaultReport.Requested || SharpEmu.Libs.Gpu.Vulkan.GpuHangReport.Enabled)
                    Console.Error.WriteLine("[GPU][FAULT] VK_EXT_device_fault requested but unsupported");
                Console.Error.WriteLine(_graphicsPipelineLibraries
                    ? "[LOADER][INFO] Vulkan graphics pipeline libraries: on (SHARPEMU_GRAPHICS_PIPELINE_LIBRARY=0 builds whole pipelines)"
                    : "[LOADER][INFO] Vulkan graphics pipeline libraries: off");
                if (_supportsMeshShader)
                {
                    _cmdDrawMeshTasks = (delegate* unmanaged<CommandBuffer, uint, uint, uint, void>)
                        _vk.GetDeviceProcAddr(_device, "vkCmdDrawMeshTasksEXT").Handle;
                    _cmdDrawMeshTasksIndirect = (delegate* unmanaged<CommandBuffer, Silk.NET.Vulkan.Buffer, ulong, uint, uint, void>)
                        _vk.GetDeviceProcAddr(_device, "vkCmdDrawMeshTasksIndirectEXT").Handle;
                    if (_cmdDrawMeshTasks is null)
                    {
                        throw SubmissionScheduler.Fatal("The mesh shader command is unavailable after enabling VK_EXT_mesh_shader.");
                    }
                }
            }
            finally
            {
                SilkMarshal.Free((nint)swapchainExtension);
                if (useMemoryBudget)
                    SilkMarshal.Free((nint)memoryBudgetExtension);
                if (usePriority)
                {
                    SilkMarshal.Free((nint)priorityExtension);
                    SilkMarshal.Free((nint)pageableExtension);
                }
                SilkMarshal.Free((nint)maintenance8Extension);
                SilkMarshal.Free((nint)maintenance5Extension);
                SilkMarshal.Free((nint)secondaryScopesExtension);
                SilkMarshal.Free((nint)unusedAttachmentsExtension);
                SilkMarshal.Free((nint)imageViewMinLodExtension);
                SilkMarshal.Free((nint)unifiedImageLayoutsExtension);
                SilkMarshal.Free((nint)fillRectangleExtension);
                SilkMarshal.Free((nint)mixedSamplesExtension);
                SilkMarshal.Free((nint)imageAtomicInt64Extension);
                SilkMarshal.Free((nint)shaderClockExtension);
                SilkMarshal.Free((nint)shaderFmaExtension);
                SilkMarshal.Free((nint)maximalReconvergenceExtension);
                SilkMarshal.Free((nint)pipelineBinaryExtension);
                SilkMarshal.Free((nint)pipelineLibraryExtension);
                SilkMarshal.Free((nint)graphicsPipelineLibraryExtension);
                SilkMarshal.Free((nint)deviceFaultExtension);
                SilkMarshal.Free((nint)deviceCheckpointsExtension);
                SilkMarshal.Free((nint)robustness2Extension);
                SilkMarshal.Free((nint)portabilitySubsetExtension);
                SilkMarshal.Free((nint)colorWriteEnableExtension);
                SilkMarshal.Free((nint)depthClipControlExtension);
                SilkMarshal.Free((nint)depthClipEnableExtension);
                SilkMarshal.Free((nint)provokingVertexExtension);
                SilkMarshal.Free((nint)conservativeRasterizationExtension);
                SilkMarshal.Free((nint)depthRangeUnrestrictedExtension);
                SilkMarshal.Free((nint)depthClampControlExtension);
                SilkMarshal.Free((nint)shaderObjectExtension);
                SilkMarshal.Free((nint)pushDescriptorExtension);
                SilkMarshal.Free((nint)barycentricExtension);
                SilkMarshal.Free((nint)stencilExportExtension);
                SilkMarshal.Free((nint)viewportIndexLayerExtension);
                SilkMarshal.Free((nint)meshExtension);
                foreach (var pointer in dynamicExtensionPointers)
                {
                    SilkMarshal.Free(pointer);
                }
            }

            _vk.GetDeviceQueue(_device, _queueFamilyIndex, 0, out _queue);
            if (presentsOnOwnQueue)
            {
                _vk.GetDeviceQueue(_device, _queueFamilyIndex, 1, out _presentQueue);
            }

            BeginStreamlineAttach();
            _deviceInfo = new GpuDeviceInfo(_vk, _physicalDevice, _device)
            {
                StorageImageMultisampleSupported = _storageImageMultisample,
                StorageImageExtendedFormatsSupported = _storageImageExtendedFormats,
                ImageViewMinLodSupported = _supportsImageViewMinLod,
                DepthColorCopySupported = _supportsMaintenance8,
                SamplerFilterMinmaxSupported = _supportsSamplerFilterMinmax,
                MemoryBudgetSupported = useMemoryBudget,
                SparseQueueFamily = _queueFamilyIndex,
                SparseQueue = sparseTable ? _queue : default,
            };
            _deviceInfo.ConfigureResidency(usePriority);
            _deviceInfo.Residency?.Start();
            if (_readbackQueueFamilyIndex is { } readbackQueueFamily)
            {
                _vk.GetDeviceQueue(_device, readbackQueueFamily, 0, out _readbackQueue);
                _deviceInfo.SharedQueueFamilies = [_queueFamilyIndex, readbackQueueFamily];
                Console.Error.WriteLine($"[LOADER][INFO] Vulkan async readback queue: family={readbackQueueFamily} (main family={_queueFamilyIndex})");
            }

            if (SharpEmu.Libs.Gpu.Vulkan.GpuHangReport.Enabled)
            {
                var hangQueues = new List<(string, Queue)> { ("graphics", _queue) };
                if (_readbackQueueFamilyIndex is not null)
                {
                    hangQueues.Add(("readback", _readbackQueue));
                }

                SharpEmu.Libs.Gpu.Vulkan.GpuHangReport.Register(_vk, _device, enableCheckpoints, hangQueues.ToArray());
                Console.Error.WriteLine(
                    $"[LOADER][INFO] GPU hang diagnostics (SHARPEMU_GPU_CHECKPOINTS=1): checkpoints={(enableCheckpoints ? 1 : 0)} " +
                    $"device_fault={(deviceFaultEnabled ? 1 : 0)} queues={hangQueues.Count}");
            }

            CreateScheduler();
            CreateBufferCache();
            CreateImageCache();
            _descriptorHeap = new DescriptorHeap(_deviceInfo, _scheduler);
            _contentUploads = new ContentUploadArena(_deviceInfo, _scheduler);
            if (_supportsMeshShader && MeshIndexGroups.Enabled)
            {
                _meshIndexGroups = new MeshIndexGroupCache(_bufferCache, bytes =>
                    new GpuBuffer(_deviceInfo, _scheduler, GpuMemoryPlacement.StreamRing, 0, GpuBuffer.AddressedFlags, bytes));
            }

            CreateBindlessHeapLayout();
            LoadDebugUtilsCommands();
            if (!_vk.TryGetDeviceExtension(_instance, _device, out _swapchainApi))
            {
                throw new InvalidOperationException("VK_KHR_swapchain is unavailable.");
            }

            LoadRenderingCommands(supportsColorWriteEnable, deviceName);
        }

        private void CreatePipelineCache()
        {
            _loadedPrewarmCache = [];
            var cacheMode = Environment.GetEnvironmentVariable("SHARPEMU_VK_PIPELINE_CACHE");
            // SHARPEMU_VK_PIPELINE_CACHE_SHARDS=1 loads shader groups on demand
            // so a mature cache cannot hold startup behind unrelated scenes.
            var useShards = Environment.GetEnvironmentVariable("SHARPEMU_VK_PIPELINE_CACHE_SHARDS") == "1";
            // Vulkan cache blobs carry the implementation's compatibility
            // header and are rejected/rebuilt below when the device or driver
            // changes. Compiling a large translated shader can take
            // seconds, so discarding a valid cache at every launch is
            // much more harmful than using Vulkan's normal persistence path.
            // Keep an explicit opt-out for diagnostics and read-only systems.
            var persistentCacheEnabled =
                !string.Equals(cacheMode, "0", StringComparison.Ordinal) &&
                (useShards || !OperatingSystem.IsWindows() || cacheMode is "1" or "file");
            _pipelineCachePath = persistentCacheEnabled ? GetPipelineCachePath() : null;
            _linkedPipelineCacheDirectory = cacheMode != "0"
                ? VulkanPipelineCacheStorage.LinkedDirectory(VideoOutExports.GetApplicationTitleId(),
                    Environment.GetEnvironmentVariable("SHARPEMU_VK_PIPELINE_CACHE_PATH"))
                : null;
            if (_pipelineCachePath is not null &&
                useShards)
            {
                var singleFilePath = _pipelineCachePath;
                _pipelineCacheShardDirectory = _pipelineCachePath + ".shards";
                _pipelineCachePath = Path.Combine(_pipelineCacheShardDirectory, "present.bin");
                if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("SHARPEMU_VK_PIPELINE_CACHE_PATH")))
                {
                    RemoveSingleFilePipelineCache(singleFilePath);
                }
            }
            byte[] initialData = [];
            try
            {
                if (_pipelineCachePath is not null && File.Exists(_pipelineCachePath))
                {
                    if (!PipelineCacheSignature.TryUnwrap(DriverCacheSignature(), File.ReadAllBytes(_pipelineCachePath), out initialData))
                    {
                        Console.Error.WriteLine(
                            $"[LOADER][INFO] Vulkan pipeline cache invalidated: path={_pipelineCachePath} reason=signature-or-hash-mismatch");
                        initialData = [];
                    }
                }
            }
            catch (Exception exception)
            {
                Console.Error.WriteLine(
                    $"[LOADER][WARN] Vulkan pipeline cache read failed: {exception.Message}");
            }

            var result = TryCreatePipelineCache(initialData, out _pipelineCache);
            if (result != Result.Success && initialData.Length != 0)
            {
                Console.Error.WriteLine(
                    $"[LOADER][WARN] Vulkan pipeline cache rejected ({result}); rebuilding it.");
                initialData = [];
                result = TryCreatePipelineCache([], out _pipelineCache);
            }

            if (result != Result.Success)
            {
                _pipelineCache = default;
                _pipelineCachePath = null;
                Console.Error.WriteLine(
                    $"[LOADER][WARN] Vulkan pipeline cache unavailable: {result}");
                return;
            }

            _loadedPrewarmCache = initialData;
            if (initialData.Length != 0 && QueryPipelineCacheSize(_pipelineCache) is { } loadedBytes)
            {
                _pipelineCacheSavedBytes = loadedBytes;
            }

            SetDebugName(
                ObjectType.PipelineCache,
                _pipelineCache.Handle,
                _pipelineCachePath is null
                    ? "SharpEmu in-memory pipeline cache"
                    : "SharpEmu persistent pipeline cache");
            _lastPipelineCacheSaveTick = Environment.TickCount64;
            if (_pipelineCachePath is null)
            {
                Console.Error.WriteLine(
                    string.Equals(cacheMode, "0", StringComparison.Ordinal)
                        ? "[LOADER][INFO] Vulkan pipeline cache ready: memory-only " +
                          "(persistence disabled with SHARPEMU_VK_PIPELINE_CACHE=0)."
                        : "[LOADER][INFO] Vulkan pipeline cache ready: memory-only " +
                          "(the driver shader cache and the shader prewarm list replace the cache file; " +
                          "SHARPEMU_VK_PIPELINE_CACHE=file keeps one).");
            }
            else
            {
                Console.Error.WriteLine(
                    $"[LOADER][INFO] Vulkan pipeline cache ready: path={_pipelineCachePath} initial={initialData.Length} bytes");
            }
        }

        // The build and device the saved cache belongs to; a different one invalidates the file.
        private string DriverCacheSignature()
        {
            _vk.GetPhysicalDeviceProperties(_physicalDevice, out var properties);
            var uuid = new byte[PipelineCacheSignature.UuidSize];
            for (var index = 0; index < uuid.Length; index++)
            {
                uuid[index] = properties.PipelineCacheUuid[index];
            }

            return PipelineCacheSignature.Build(properties.VendorID, properties.DeviceID, properties.DriverVersion, uuid);
        }

        private Result TryCreatePipelineCache(byte[] initialData, out PipelineCache pipelineCache)
        {
            fixed (byte* initialDataPointer = initialData)
            {
                var createInfo = new PipelineCacheCreateInfo
                {
                    SType = StructureType.PipelineCacheCreateInfo,
                    InitialDataSize = (nuint)initialData.Length,
                    PInitialData = initialData.Length == 0 ? null : initialDataPointer,
                };
                return _vk.CreatePipelineCache(
                    _device,
                    &createInfo,
                    null,
                    out pipelineCache);
            }
        }

        private static string GetPipelineCachePath()
        {
            var configured = Environment.GetEnvironmentVariable("SHARPEMU_VK_PIPELINE_CACHE_PATH");
            var cachePath = VulkanPipelineCacheStorage.ResolvePath(
                VideoOutExports.GetApplicationTitleId(),
                configured);
            if (string.IsNullOrWhiteSpace(configured))
            {
                try
                {
                    var legacyPath = VulkanPipelineCacheStorage.GetLegacyPath();
                    if (VulkanPipelineCacheStorage.ImportLegacyCache(legacyPath, cachePath))
                    {
                        Console.Error.WriteLine(
                            $"[LOADER][INFO] Imported legacy Vulkan pipeline cache: source={legacyPath} destination={cachePath}");
                    }
                }
                catch (Exception exception)
                {
                    Console.Error.WriteLine(
                        $"[LOADER][WARN] Vulkan pipeline cache migration failed: {exception.Message}");
                }
            }

            return cachePath;
        }

        private static void RemoveSingleFilePipelineCache(string path)
        {
            try
            {
                if (!File.Exists(path))
                {
                    return;
                }

                var bytes = new FileInfo(path).Length;
                File.Delete(path);
                Console.Error.WriteLine(
                    $"[LOADER][INFO] Vulkan pipeline cache now keeps one file per shader; removed the single-file cache: path={path} bytes={bytes}");
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine(
                    $"[LOADER][WARN] Vulkan single-file pipeline cache removal failed: {exception.Message}");
            }
        }

        private void MarkPipelineCacheDirty()
        {
            if (_pipelineCachePath is null) return;
            Volatile.Write(ref _lastPipelineCreationTick, Environment.TickCount64);
            Interlocked.Increment(ref _pipelineCacheChanges);
        }

        private void CheckpointPipelineCache()
        {
            if (_pipelineCacheCheckpoint is { } writing)
            {
                if (!writing.IsCompleted) return;
                FinishPipelineCacheCheckpoint();
            }
            if (_pipelineCachePath is null || Volatile.Read(ref _pipelineCacheChanges) == _pipelineCacheSavedChanges)
            {
                return;
            }

            var now = Environment.TickCount64;
            var burstFinished = _pipelineCacheShardDirectory is null && now - Volatile.Read(ref _lastPipelineCreationTick) >= PipelineCacheQuietMs;
            if ((!burstFinished && now - _lastPipelineCacheSaveTick < PipelineCacheCheckpointIntervalMs) || now < _pipelineCacheRetryTick)
            {
                return;
            }

            _pipelineCacheRetryTick = now + PipelineCacheRetryMs;
            if (_pipelineCacheShardDirectory is null)
                _pipelineCacheCheckpoint = Task.Run(() => SavePipelineCache(force: false));
            else
                SavePipelineCache(force: false);
        }

        private void FinishPipelineCacheCheckpoint()
        {
            _pipelineCacheCheckpoint?.GetAwaiter().GetResult();
            _pipelineCacheCheckpoint = null;
        }

        // Compiles start under these locks (TryCreateComputePipeline, TryCreateGraphicsPipeline), from the command stream and
        // the resolve workers.
        private bool AnyPipelineCompiling()
        {
            lock (_pendingComputePipelines)
            {
                if (_pendingComputePipelines.Values.Any(pending => !pending.Compile.IsCompleted))
                {
                    return true;
                }
            }

            lock (_pendingGraphicsPipelines)
            {
                return _pendingGraphicsPipelines.Values.Any(pending => !pending.Compile.IsCompleted);
            }
        }

        private void SavePipelineCache(bool force)
        {
            // Cache export must not race asynchronous pipeline creation.
            if (AnyPipelineCompiling()) return;
            _lastPipelineCacheSaveTick = Environment.TickCount64;
            SaveGuestPipelineCaches();
            if (_pipelineCache.Handle == 0 || string.IsNullOrWhiteSpace(_pipelineCachePath))
            {
                return;
            }

            var changes = Volatile.Read(ref _pipelineCacheChanges);
            if (!force && changes == _pipelineCacheSavedChanges)
            {
                return;
            }

            if (changes == _pipelineCacheSavedChanges && Volatile.Read(ref _shaderPrewarmCompletion) is null &&
                QueryPipelineCacheSize(_pipelineCache) is { } size && size == _pipelineCacheSavedBytes)
            {
                return;
            }

            if (SaveDriverPipelineCache(_pipelineCache, _pipelineCachePath, MaxPipelineCacheBytes, out var savedBytes))
            {
                _pipelineCacheSavedChanges = changes;
                _pipelineCacheSavedBytes = savedBytes;
                Console.Error.WriteLine(
                    $"[LOADER][INFO] Vulkan pipeline cache saved: path={_pipelineCachePath} bytes={savedBytes}");
            }
            else if (!force && changes == Volatile.Read(ref _pipelineCacheChanges))
            {
                _pipelineCacheRetryTick = Environment.TickCount64 + PipelineCacheCheckpointIntervalMs;
            }
        }

        private nuint? QueryPipelineCacheSize(PipelineCache cache)
        {
            nuint size = 0;
            return _vk.GetPipelineCacheData(_device, cache, &size, null) == Result.Success ? size : null;
        }

        private bool SaveDriverPipelineCache(PipelineCache cache, string path, ulong byteLimit, out nuint savedBytes)
        {
            // Only certify work that completed before this cache export began.
            var completion = path == _pipelineCachePath ? Volatile.Read(ref _shaderPrewarmCompletion) : null;
            savedBytes = 0;
            try
            {
                nuint size = 0;
                var result = _vk.GetPipelineCacheData(
                    _device,
                    cache,
                    &size,
                    null);
                if (result != Result.Success || size == 0)
                {
                    Console.Error.WriteLine(
                        $"[LOADER][WARN] Vulkan pipeline cache query failed: result={result} size={size}");
                    return false;
                }

                if (size > byteLimit)
                {
                    if (LazyInitializer.EnsureInitialized(ref _resetPipelineCachePaths,
                            static () => new System.Collections.Concurrent.ConcurrentDictionary<string, byte>(StringComparer.Ordinal)).TryAdd(path, 0))
                    {
                        WritePipelineCacheFile(path, []);
                        Console.Error.WriteLine(
                            $"[LOADER][INFO] Vulkan pipeline cache outgrew its limit; the next launch starts a fresh cache: path={path} bytes={size} limit={byteLimit}");
                    }

                    savedBytes = size;
                    return true;
                }

                // Native memory, freed after the write: a large title's cache is hundreds of MiB, and a managed copy per
                // checkpoint was a large-object array that only a full collection returns.
                var exported = (byte*)System.Runtime.InteropServices.NativeMemory.Alloc(size);
                try
                {
                    result = _vk.GetPipelineCacheData(
                        _device,
                        cache,
                        &size,
                        exported);
                    if (result != Result.Success)
                    {
                        Console.Error.WriteLine(
                            $"[LOADER][WARN] Vulkan pipeline cache export failed: {result}");
                        return false;
                    }

                    var data = new ReadOnlySpan<byte>(exported, checked((int)size));
                    WritePipelineCacheFile(path, data);
                    if (completion is not null && data.Length != 0)
                    {
                        ShaderPrewarmList.WriteStamp(completion.StampPath,
                            ShaderPrewarmList.CacheStamp(completion.CoverageStamp, data));
                    }
                }
                finally
                {
                    System.Runtime.InteropServices.NativeMemory.Free(exported);
                }

                savedBytes = size;
                return true;
            }
            catch (Exception exception)
            {
                Console.Error.WriteLine(
                    $"[LOADER][WARN] Vulkan pipeline cache save failed: {exception.Message}");
                return false;
            }
        }

        private void WritePipelineCacheFile(string path, ReadOnlySpan<byte> data)
        {
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var temporaryPath = path + $".{Environment.ProcessId}.{Environment.CurrentManagedThreadId}.tmp";
            using (var stream = new FileStream(temporaryPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
            {
                PipelineCacheSignature.WriteTo(stream, DriverCacheSignature(), data);
            }

            File.Move(temporaryPath, path, overwrite: true);
        }

        private void CreateCommandResources()
        {
            var poolInfo = new CommandPoolCreateInfo
            {
                SType = StructureType.CommandPoolCreateInfo,
                Flags = CommandPoolCreateFlags.ResetCommandBufferBit,
                QueueFamilyIndex = _queueFamilyIndex,
            };
            Check(_vk.CreateCommandPool(_device, &poolInfo, null, out _commandPool), "vkCreateCommandPool");

            var allocateInfo = new CommandBufferAllocateInfo
            {
                SType = StructureType.CommandBufferAllocateInfo,
                CommandPool = _commandPool,
                Level = CommandBufferLevel.Primary,
                CommandBufferCount = 1,
            };
            Check(
                _vk.AllocateCommandBuffers(_device, &allocateInfo, out _syncCommandBuffer),
                "vkAllocateCommandBuffers(sync)");

            var semaphoreInfo = new SemaphoreCreateInfo
            {
                SType = StructureType.SemaphoreCreateInfo,
            };
            _frameImageAvailable = new VkSemaphore[MaxFramesInFlight];
            _frameInFlight = new bool[MaxFramesInFlight];
            _frameTimelines = new ulong[MaxFramesInFlight];
            _frameGuestImageVersions = new GuestImageResource?[MaxFramesInFlight];
            for (var slot = 0; slot < MaxFramesInFlight; slot++)
            {
                Check(
                    _vk.CreateSemaphore(_device, &semaphoreInfo, null, out _frameImageAvailable[slot]),
                    "vkCreateSemaphore");
            }

            _renderFinishedPerImage = new VkSemaphore[_swapchainImages.Length];
            for (var image = 0; image < _renderFinishedPerImage.Length; image++)
            {
                Check(
                    _vk.CreateSemaphore(_device, &semaphoreInfo, null, out _renderFinishedPerImage[image]),
                    "vkCreateSemaphore");
            }

            _currentFrameSlot = 0;

            CreateStagingBuffer((ulong)_extent.Width * _extent.Height * 4);
            CreateFrameUploadBuffers(_stagingSize);
            CreateOverlayResources();
        }
    }
}
