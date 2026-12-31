// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.Libs.Gpu.Vulkan;
using Silk.NET.Core.Native;
using Silk.NET.Vulkan;
using Silk.NET.Vulkan.Extensions.EXT;
using Xunit;
using VkSemaphore = Silk.NET.Vulkan.Semaphore;

namespace SharpEmu.Libs.Tests.Gpu.Vulkan;

// A window-less Vulkan 1.2 device with timeline semaphores and buffer device addresses; null when the host has none.
internal sealed unsafe class HeadlessVulkan : IDisposable
{
    // Set SHARPEMU_TEST_VK_VALIDATION=1 to load the validation layer and print its messages.
    private const string ValidationVariable = "SHARPEMU_TEST_VK_VALIDATION";
    private static readonly PfnDebugUtilsMessengerCallbackEXT DebugCallbackPointer = new(DebugCallback);
    private static readonly List<string> ValidationMessages = new();

    private GpuDeviceInfo? _deviceInfo;
    private ExtDebugUtils? _debugUtils;
    private DebugUtilsMessengerEXT _debugMessenger;

    private HeadlessVulkan(Vk vk, Instance instance, PhysicalDevice physical, Device device, Queue queue, uint queueFamily, uint apiVersion, in PhysicalDeviceFeatures features, bool dynamicRendering)
    {
        Vk = vk;
        Instance = instance;
        Physical = physical;
        Device = device;
        Queue = queue;
        QueueFamily = queueFamily;
        ApiVersion = apiVersion;
        SampleRateShading = features.SampleRateShading;
        SamplerAnisotropy = features.SamplerAnisotropy;
        StorageImageExtendedFormats = features.ShaderStorageImageExtendedFormats;
        StorageImageMultisample = features.ShaderStorageImageMultisample;
        ShaderInt64 = features.ShaderInt64;
        ShaderFloat64 = features.ShaderFloat64;
        SupportsClipDistance = features.ShaderClipDistance;
        SupportsCullDistance = features.ShaderCullDistance;
        SupportsTessellation = features.TessellationShader;
        SupportsDynamicRendering = dynamicRendering;
    }

    // Dynamic rendering support required by the presenter's render host.
    public bool SupportsDynamicRendering { get; }
    public bool SupportsClipDistance { get; }
    public bool SupportsCullDistance { get; }
    public bool SupportsTessellation { get; }
    public bool SupportsFragmentShaderBarycentric { get; private init; }
    public bool SupportsPixelInterlock { get; private init; }
    public bool SupportsStencilExport { get; private init; }
    public bool SupportsFillRectangle { get; private init; }
    public bool SupportsConservativeRasterization { get; private init; }
    public bool SupportsMeshShaders { get; private init; }
    public bool SupportsTaskShaders { get; private init; }
    public bool SupportsUnusedAttachments { get; private init; }
    public bool SupportsSecondaryScopes { get; private init; }
    public bool CanRequireComputeSubgroup32 { get; private init; }
    public uint SubgroupSize
    {
        get
        {
            var subgroup = new PhysicalDeviceSubgroupProperties { SType = StructureType.PhysicalDeviceSubgroupProperties };
            var properties = new PhysicalDeviceProperties2 { SType = StructureType.PhysicalDeviceProperties2, PNext = &subgroup };
            Vk.GetPhysicalDeviceProperties2(Physical, &properties);
            return subgroup.SubgroupSize;
        }
    }

    // As on the presenter's device (ShaderCompileRequest.ComputeSubgroupQuad).
    public bool ComputeSubgroupQuad
    {
        get
        {
            var subgroup = new PhysicalDeviceSubgroupProperties { SType = StructureType.PhysicalDeviceSubgroupProperties };
            var properties = new PhysicalDeviceProperties2 { SType = StructureType.PhysicalDeviceProperties2, PNext = &subgroup };
            Vk.GetPhysicalDeviceProperties2(Physical, &properties);
            return SharpEmu.Libs.VideoOut.VulkanVideoPresenter.ComputeSubgroupQuadFor(subgroup, Vk.GetPhysicalDeviceFeatures(Physical));
        }
    }

    public bool SupportsImageInt64Atomics { get; private init; }
    public bool SupportsBufferInt64Atomics { get; private init; }

    // As on the presenter's device: a storage buffer access past its descriptor's range reads zero and writes nothing.
    public bool RobustBufferAccess2 { get; private init; }

    public bool SupportsNullDescriptor { get; private init; }

    // As on the presenter's device: shaderFloat16 is enabled and the 16-bit float controls of
    // ShaderCompileRequest.NativeFloat16Conversions are available.
    public bool NativeFloat16Conversions { get; private init; }
    public bool KeepsFloat16Denormals { get; private init; }
    public bool OrdersFloat16Zeros { get; private init; }
    public bool ShaderDenormPreserveFloat32 { get; private init; }
    public bool ShaderDenormFlushFloat32 { get; private init; }

    // As on the presenter's device: VK_KHR_shader_fma shaderFmaFloat16 with NativeFloat16Conversions
    // (ShaderCompileRequest.SupportsFmaFloat16).
    public bool SupportsFmaFloat16 { get; private init; }

    // As on the presenter's device (ShaderCompileRequest.MaximalReconvergence).
    public bool MaximalReconvergence { get; private init; }

    // As on the presenter's device: shaderRoundingModeRTEFloat32 (ShaderCompileRequest.ShaderRoundingModeRteFloat32Supported).
    public bool ShaderRoundingModeRteFloat32 { get; private init; }

    public bool SupportsGraphicsPipelineLibrary { get; private init; }

    private static readonly string[] RenderingExtensionNames =
    [
        "VK_KHR_push_descriptor",
    ];

    // The push descriptor limit the render host may use on this device.
    public uint MaxPushDescriptors
    {
        get
        {
            var pushDescriptors = new PhysicalDevicePushDescriptorPropertiesKHR { SType = StructureType.PhysicalDevicePushDescriptorPropertiesKhr };
            var properties = new PhysicalDeviceProperties2 { SType = StructureType.PhysicalDeviceProperties2, PNext = &pushDescriptors };
            Vk.GetPhysicalDeviceProperties2(Physical, &properties);
            return pushDescriptors.MaxPushDescriptors;
        }
    }

    public Vk Vk { get; }

    public Instance Instance { get; }

    public PhysicalDevice Physical { get; }

    public Device Device { get; }

    public Queue Queue { get; }
    public Queue ReadbackQueue { get; private init; }

    public uint QueueFamily { get; }

    public object QueueGate { get; } = new();

    // The device API version. The production renderer requires Vulkan 1.3.
    public uint ApiVersion { get; }

    // SPIR-V 1.6 modules (the compiled reference blobs) need a Vulkan 1.3 device.
    public bool SupportsSpirv16 => ApiVersion >= Vk.Version13;

    // True when the device was created with the sample-rate-shading feature the blit needs.
    public bool SampleRateShading { get; }

    public bool SamplerAnisotropy { get; }

    public bool StorageImageExtendedFormats { get; }

    public bool ShaderInt64 { get; }
    public bool ShaderFloat64 { get; }

    public bool ValidationEnabled => _debugUtils is not null;

    // The validation messages collected since the last call; empty when the layer is off.
    public string[] TakeValidationMessages()
    {
        lock (ValidationMessages)
        {
            var messages = ValidationMessages.ToArray();
            ValidationMessages.Clear();
            return messages;
        }
    }

    public void AssertNoValidationMessages()
    {
        var messages = TakeValidationMessages();
        Assert.True(messages.Length == 0, "Validation layer messages:" + Environment.NewLine + string.Join(Environment.NewLine, messages));
    }

    // One shared instance so the live allocation counter spans every buffer and image of a test.
    private bool MemoryBudgetSupported { get; init; }
    public bool StorageImageMultisample { get; }
    // Minimum and maximum sampler reductions (VK_EXT_sampler_filter_minmax) are enabled.
    public bool SamplerFilterMinmax { get; private init; }
    // Depth and color images of one texel size copy into each other directly (VK_KHR_maintenance8).
    public bool DepthColorCopy { get; private init; }
    public string? EndOfPipeClockExtension { get; private init; }
    public GpuDeviceInfo DeviceInfo => _deviceInfo ??= new GpuDeviceInfo(Vk, Physical, Device)
    {
        MemoryBudgetSupported = MemoryBudgetSupported, StorageImageMultisampleSupported = StorageImageMultisample,
        StorageImageExtendedFormatsSupported = StorageImageExtendedFormats,
        SamplerFilterMinmaxSupported = SamplerFilterMinmax, DepthColorCopySupported = DepthColorCopy,
    };

    public string DeviceName
    {
        get
        {
            Vk.GetPhysicalDeviceProperties(Physical, out var properties);
            return Silk.NET.Core.Native.SilkMarshal.PtrToString((nint)properties.DeviceName) ?? "unknown";
        }
    }

    public static HeadlessVulkan? TryCreate(bool pipelineBinaries = false, bool bindlessHeap = false)
    {
        try
        {
            return Create(pipelineBinaries, bindlessHeap);
        }
        catch (Exception)
        {
            return null;
        }
    }

    public VulkanTickDevice NewTickDevice() => new(Vk, Device, Queue, QueueFamily, QueueGate);

    public ulong CreateTimelineSemaphore()
    {
        var typeInfo = new SemaphoreTypeCreateInfo
        {
            SType = StructureType.SemaphoreTypeCreateInfo,
            SemaphoreType = SemaphoreType.Timeline,
            InitialValue = 0,
        };
        var createInfo = new SemaphoreCreateInfo { SType = StructureType.SemaphoreCreateInfo, PNext = &typeInfo };
        Require(Vk.CreateSemaphore(Device, &createInfo, null, out VkSemaphore semaphore), "vkCreateSemaphore");
        return semaphore.Handle;
    }

    public ulong ReadSemaphore(ulong handle)
    {
        ulong value;
        Require(Vk.GetSemaphoreCounterValue(Device, new VkSemaphore(handle), &value), "vkGetSemaphoreCounterValue");
        return value;
    }

    public void DestroySemaphore(ulong handle) => Vk.DestroySemaphore(Device, new VkSemaphore(handle), null);

    public void Dispose()
    {
        Vk.DeviceWaitIdle(Device);
        _deviceInfo?.Slabs.Destroy();
        _deviceInfo?.FinishReleases();
        _deviceInfo?.DxgiBudget?.Dispose();
        Vk.DestroyDevice(Device, null);
        if (_debugUtils is { } debugUtils)
        {
            debugUtils.DestroyDebugUtilsMessenger(Instance, _debugMessenger, null);
        }

        Vk.DestroyInstance(Instance, null);
    }

    private static uint DebugCallback(DebugUtilsMessageSeverityFlagsEXT severity, DebugUtilsMessageTypeFlagsEXT type, DebugUtilsMessengerCallbackDataEXT* data, void* userData)
    {
        var message = $"[VULKAN][{severity}] {SilkMarshal.PtrToString((nint)data->PMessage)}";
        Console.Error.WriteLine(message);
        lock (ValidationMessages)
        {
            ValidationMessages.Add(message);
        }

        return 0;
    }

    private void RegisterDebugMessenger()
    {
        if (!Vk.TryGetInstanceExtension(Instance, out ExtDebugUtils debugUtils))
        {
            return;
        }

        var info = new DebugUtilsMessengerCreateInfoEXT
        {
            SType = StructureType.DebugUtilsMessengerCreateInfoExt,
            MessageSeverity = DebugUtilsMessageSeverityFlagsEXT.WarningBitExt | DebugUtilsMessageSeverityFlagsEXT.ErrorBitExt,
            MessageType = DebugUtilsMessageTypeFlagsEXT.ValidationBitExt | DebugUtilsMessageTypeFlagsEXT.GeneralBitExt,
            PfnUserCallback = DebugCallbackPointer,
        };
        if (debugUtils.CreateDebugUtilsMessenger(Instance, &info, null, out _debugMessenger) == Result.Success)
        {
            _debugUtils = debugUtils;
        }
    }

    private static HeadlessVulkan? Create(bool pipelineBinaries, bool bindlessHeap)
    {
        var vk = Vk.GetApi();
        uint instanceVersion = Vk.Version10;
        vk.EnumerateInstanceVersion(ref instanceVersion);
        if (instanceVersion < Vk.Version13)
        {
            return null;
        }
        var apiVersion = Vk.Version13;
        var appInfo = new ApplicationInfo { SType = StructureType.ApplicationInfo, ApiVersion = apiVersion };
        var validation = Environment.GetEnvironmentVariable(ValidationVariable) == "1";
        var layers = validation ? SilkMarshal.StringArrayToPtr(new[] { "VK_LAYER_KHRONOS_validation" }) : 0;
        var extensions = validation ? SilkMarshal.StringArrayToPtr(new[] { ExtDebugUtils.ExtensionName }) : 0;
        var instanceInfo = new InstanceCreateInfo
        {
            SType = StructureType.InstanceCreateInfo,
            PApplicationInfo = &appInfo,
            EnabledLayerCount = validation ? 1u : 0u,
            PpEnabledLayerNames = (byte**)layers,
            EnabledExtensionCount = validation ? 1u : 0u,
            PpEnabledExtensionNames = (byte**)extensions,
        };
        var created = vk.CreateInstance(&instanceInfo, null, out var instance);
        if (validation)
        {
            SilkMarshal.Free(layers);
            SilkMarshal.Free(extensions);
        }

        if (created != Result.Success)
        {
            return null;
        }

        uint deviceCount = 0;
        vk.EnumeratePhysicalDevices(instance, &deviceCount, null);
        if (deviceCount == 0)
        {
            vk.DestroyInstance(instance, null);
            return null;
        }

        var devices = new PhysicalDevice[deviceCount];
        fixed (PhysicalDevice* pointer = devices)
        {
            vk.EnumeratePhysicalDevices(instance, &deviceCount, pointer);
        }

        var physical = devices[0];
        foreach (var candidate in devices)
        {
            vk.GetPhysicalDeviceProperties(candidate, out var properties);
            if (properties.DeviceType == PhysicalDeviceType.DiscreteGpu)
            {
                physical = candidate;
                break;
            }
        }

        vk.GetPhysicalDeviceProperties(physical, out var physicalProperties);
        if (physicalProperties.ApiVersion < Vk.Version13)
        {
            vk.DestroyInstance(instance, null);
            return null;
        }

        uint familyCount = 0;
        vk.GetPhysicalDeviceQueueFamilyProperties(physical, &familyCount, null);
        var families = new QueueFamilyProperties[familyCount];
        fixed (QueueFamilyProperties* pointer = families)
        {
            vk.GetPhysicalDeviceQueueFamilyProperties(physical, &familyCount, pointer);
        }

        var family = uint.MaxValue;
        for (uint index = 0; index < familyCount; index++)
        {
            if ((families[index].QueueFlags & (QueueFlags.GraphicsBit | QueueFlags.ComputeBit)) ==
                (QueueFlags.GraphicsBit | QueueFlags.ComputeBit))
            {
                family = index;
                break;
            }
        }

        const string barycentricExtension = "VK_KHR_fragment_shader_barycentric";
        var barycentricFeatures = new PhysicalDeviceFragmentShaderBarycentricFeaturesKHR
        {
            SType = StructureType.PhysicalDeviceFragmentShaderBarycentricFeaturesKhr,
        };
        if (HasDeviceExtensions(vk, physical, [barycentricExtension]))
        {
            var query = new PhysicalDeviceFeatures2
            {
                SType = StructureType.PhysicalDeviceFeatures2,
                PNext = &barycentricFeatures,
            };
            vk.GetPhysicalDeviceFeatures2(physical, &query);
        }
        var barycentric = (bool)barycentricFeatures.FragmentShaderBarycentric;
        const string meshExtension = "VK_EXT_mesh_shader";
        var meshFeatures = new PhysicalDeviceMeshShaderFeaturesEXT { SType = StructureType.PhysicalDeviceMeshShaderFeaturesExt };
        if (HasDeviceExtensions(vk, physical, [meshExtension]))
        {
            var query = new PhysicalDeviceFeatures2 { SType = StructureType.PhysicalDeviceFeatures2, PNext = &meshFeatures };
            vk.GetPhysicalDeviceFeatures2(physical, &query);
        }

        const string imageAtomicInt64Extension = "VK_EXT_shader_image_atomic_int64";
        var imageAtomicInt64Features = new PhysicalDeviceShaderImageAtomicInt64FeaturesEXT
        {
            SType = StructureType.PhysicalDeviceShaderImageAtomicInt64FeaturesExt,
        };
        if (HasDeviceExtensions(vk, physical, [imageAtomicInt64Extension]))
        {
            var query = new PhysicalDeviceFeatures2
            {
                SType = StructureType.PhysicalDeviceFeatures2,
                PNext = &imageAtomicInt64Features,
            };
            vk.GetPhysicalDeviceFeatures2(physical, &query);
        }
        var imageAtomicInt64 = (bool)imageAtomicInt64Features.ShaderImageInt64Atomics;
        const string robustness2Extension = "VK_EXT_robustness2";
        var robustness2Features = new PhysicalDeviceRobustness2FeaturesEXT { SType = StructureType.PhysicalDeviceRobustness2FeaturesExt };
        if (HasDeviceExtensions(vk, physical, [robustness2Extension]))
        {
            var query = new PhysicalDeviceFeatures2 { SType = StructureType.PhysicalDeviceFeatures2, PNext = &robustness2Features };
            vk.GetPhysicalDeviceFeatures2(physical, &query);
        }
        var atomicInt64Features = new PhysicalDeviceShaderAtomicInt64Features
        {
            SType = StructureType.PhysicalDeviceShaderAtomicInt64Features,
        };
        var atomicInt64Query = new PhysicalDeviceFeatures2 { SType = StructureType.PhysicalDeviceFeatures2, PNext = &atomicInt64Features };
        vk.GetPhysicalDeviceFeatures2(physical, &atomicInt64Query);
        var float16Features = new PhysicalDeviceShaderFloat16Int8Features { SType = StructureType.PhysicalDeviceShaderFloat16Int8Features };
        var float16Query = new PhysicalDeviceFeatures2 { SType = StructureType.PhysicalDeviceFeatures2, PNext = &float16Features };
        vk.GetPhysicalDeviceFeatures2(physical, &float16Query);
        var driver = new PhysicalDeviceDriverProperties { SType = StructureType.PhysicalDeviceDriverProperties };
        var floatControls = new PhysicalDeviceFloatControlsProperties { SType = StructureType.PhysicalDeviceFloatControlsProperties, PNext = &driver };
        var floatControlsQuery = new PhysicalDeviceProperties2 { SType = StructureType.PhysicalDeviceProperties2, PNext = &floatControls };
        vk.GetPhysicalDeviceProperties2(physical, &floatControlsQuery);
        var nativeFloat16 = float16Features.ShaderFloat16 && floatControls.ShaderRoundingModeRtefloat16 &&
            floatControls.ShaderDenormPreserveFloat16 && floatControls.ShaderSignedZeroInfNanPreserveFloat16 &&
            floatControls.RoundingModeIndependence == ShaderFloatControlsIndependence.IndependenceAll &&
            floatControls.DenormBehaviorIndependence == ShaderFloatControlsIndependence.IndependenceAll;
        const string shaderFmaExtension = "VK_KHR_shader_fma";
        var shaderFmaFeatures = new PhysicalDeviceShaderFmaFeaturesKHR { SType = StructureType.PhysicalDeviceShaderFmaFeaturesKhr };
        if (nativeFloat16 && HasDeviceExtensions(vk, physical, [shaderFmaExtension]))
        {
            var query = new PhysicalDeviceFeatures2 { SType = StructureType.PhysicalDeviceFeatures2, PNext = &shaderFmaFeatures };
            vk.GetPhysicalDeviceFeatures2(physical, &query);
        }
        var fmaFloat16 = nativeFloat16 && (bool)shaderFmaFeatures.ShaderFmaFloat16;
        const string maximalReconvergenceExtension = "VK_KHR_shader_maximal_reconvergence";
        var maximalReconvergenceFeatures = new PhysicalDeviceShaderMaximalReconvergenceFeaturesKHR
        {
            SType = StructureType.PhysicalDeviceShaderMaximalReconvergenceFeaturesKhr,
        };
        if (HasDeviceExtensions(vk, physical, [maximalReconvergenceExtension]))
        {
            var query = new PhysicalDeviceFeatures2 { SType = StructureType.PhysicalDeviceFeatures2, PNext = &maximalReconvergenceFeatures };
            vk.GetPhysicalDeviceFeatures2(physical, &query);
        }
        var maximalReconvergence = (bool)maximalReconvergenceFeatures.ShaderMaximalReconvergence;
        const string pipelineLibraryExtension = "VK_KHR_pipeline_library";
        const string graphicsPipelineLibraryExtension = "VK_EXT_graphics_pipeline_library";
        var graphicsPipelineLibraryFeatures = new PhysicalDeviceGraphicsPipelineLibraryFeaturesEXT
        {
            SType = StructureType.PhysicalDeviceGraphicsPipelineLibraryFeaturesExt,
        };
        if (HasDeviceExtensions(vk, physical, [pipelineLibraryExtension, graphicsPipelineLibraryExtension]))
        {
            var query = new PhysicalDeviceFeatures2 { SType = StructureType.PhysicalDeviceFeatures2, PNext = &graphicsPipelineLibraryFeatures };
            vk.GetPhysicalDeviceFeatures2(physical, &query);
        }

        var graphicsPipelineLibrary = (bool)graphicsPipelineLibraryFeatures.GraphicsPipelineLibrary;
        const string unusedExtension = "VK_EXT_dynamic_rendering_unused_attachments";
        var unused = new PhysicalDeviceDynamicRenderingUnusedAttachmentsFeaturesEXT { SType = StructureType.PhysicalDeviceDynamicRenderingUnusedAttachmentsFeaturesExt };
        if (HasDeviceExtensions(vk, physical, [unusedExtension]))
        {
            var query = new PhysicalDeviceFeatures2 { SType = StructureType.PhysicalDeviceFeatures2, PNext = &unused };
            vk.GetPhysicalDeviceFeatures2(physical, &query);
        }
        const string maintenance7Extension = "VK_KHR_maintenance7";
        var maintenance7Features = new PhysicalDeviceMaintenance7FeaturesKHR { SType = StructureType.PhysicalDeviceMaintenance7FeaturesKhr };
        if (HasDeviceExtensions(vk, physical, [maintenance7Extension]))
        {
            var query = new PhysicalDeviceFeatures2 { SType = StructureType.PhysicalDeviceFeatures2, PNext = &maintenance7Features };
            vk.GetPhysicalDeviceFeatures2(physical, &query);
        }

        var vulkan13Features = new PhysicalDeviceVulkan13Features
        {
            SType = StructureType.PhysicalDeviceVulkan13Features,
        };
        var addressFeatures = new PhysicalDeviceBufferDeviceAddressFeatures
        {
            SType = StructureType.PhysicalDeviceBufferDeviceAddressFeatures,
            PNext = &vulkan13Features,
        };
        var timelineFeatures = new PhysicalDeviceTimelineSemaphoreFeatures
        {
            SType = StructureType.PhysicalDeviceTimelineSemaphoreFeatures,
            PNext = &addressFeatures,
        };
        var features = new PhysicalDeviceFeatures2 { SType = StructureType.PhysicalDeviceFeatures2, PNext = &timelineFeatures };
        vk.GetPhysicalDeviceFeatures2(physical, &features);
        var dynamicRendering = vulkan13Features.DynamicRendering && vulkan13Features.Synchronization2 &&
            HasDeviceExtensions(vk, physical, RenderingExtensionNames);
        if (family == uint.MaxValue || !timelineFeatures.TimelineSemaphore || !addressFeatures.BufferDeviceAddress ||
            !vulkan13Features.Synchronization2)
        {
            vk.DestroyInstance(instance, null);
            return null;
        }

        vk.GetPhysicalDeviceFeatures(physical, out var baseFeatures);
        var meshShaders = meshFeatures.MeshShader && vulkan13Features.ComputeFullSubgroups && dynamicRendering;
        var taskShaders = meshShaders && meshFeatures.TaskShader;
        var sizeControlProperties = new PhysicalDeviceSubgroupSizeControlProperties
        {
            SType = StructureType.PhysicalDeviceSubgroupSizeControlProperties,
        };
        var sizeControlQuery = new PhysicalDeviceProperties2 { SType = StructureType.PhysicalDeviceProperties2, PNext = &sizeControlProperties };
        vk.GetPhysicalDeviceProperties2(physical, &sizeControlQuery);
        var computeSubgroup32 = vulkan13Features.SubgroupSizeControl &&
            (sizeControlProperties.RequiredSubgroupSizeStages & ShaderStageFlags.ComputeBit) != 0 &&
            sizeControlProperties.MinSubgroupSize <= 32 && sizeControlProperties.MaxSubgroupSize >= 32;
        var sparseTable = SparseAddressTable.CanEnable(vk, physical, family, baseFeatures);
        var enabledFeatures = new PhysicalDeviceFeatures
        {
            SparseBinding = sparseTable,
            SparseResidencyBuffer = sparseTable,
            TessellationShader = baseFeatures.TessellationShader,
            GeometryShader = baseFeatures.GeometryShader,
            ImageCubeArray = baseFeatures.ImageCubeArray,
            OcclusionQueryPrecise = baseFeatures.OcclusionQueryPrecise,
            InheritedQueries = baseFeatures.InheritedQueries,
            SampleRateShading = baseFeatures.SampleRateShading,
            SamplerAnisotropy = baseFeatures.SamplerAnisotropy,
            ShaderStorageImageMultisample = baseFeatures.ShaderStorageImageMultisample,
            ShaderStorageImageExtendedFormats = baseFeatures.ShaderStorageImageExtendedFormats,
            ShaderStorageImageWriteWithoutFormat = baseFeatures.ShaderStorageImageWriteWithoutFormat,
            ShaderResourceMinLod = baseFeatures.ShaderResourceMinLod,
            ShaderImageGatherExtended = baseFeatures.ShaderImageGatherExtended,
            ShaderSampledImageArrayDynamicIndexing = baseFeatures.ShaderSampledImageArrayDynamicIndexing,
            ShaderInt64 = baseFeatures.ShaderInt64,
            ShaderFloat64 = baseFeatures.ShaderFloat64,
            ShaderClipDistance = baseFeatures.ShaderClipDistance,
            ShaderCullDistance = baseFeatures.ShaderCullDistance,
            RobustBufferAccess = baseFeatures.RobustBufferAccess,
            VertexPipelineStoresAndAtomics = baseFeatures.VertexPipelineStoresAndAtomics,
            FragmentStoresAndAtomics = baseFeatures.FragmentStoresAndAtomics,
        };
        var priorities = stackalloc float[2] { 1f, 1f };
        var queueCount = Math.Min(families[family].QueueCount, 2u);
        var queueInfo = new DeviceQueueCreateInfo
        {
            SType = StructureType.DeviceQueueCreateInfo,
            QueueFamilyIndex = family,
            QueueCount = queueCount,
            PQueuePriorities = priorities,
        };
        timelineFeatures.TimelineSemaphore = true;
        vulkan13Features = new PhysicalDeviceVulkan13Features
        {
            SType = StructureType.PhysicalDeviceVulkan13Features,
            DynamicRendering = dynamicRendering,
            Synchronization2 = true,
            ComputeFullSubgroups = meshShaders,
            SubgroupSizeControl = computeSubgroup32,
            ShaderDemoteToHelperInvocation = true,
        };
        addressFeatures = new PhysicalDeviceBufferDeviceAddressFeatures
        {
            SType = StructureType.PhysicalDeviceBufferDeviceAddressFeatures,
            BufferDeviceAddress = true,
            PNext = &vulkan13Features,
        };
        timelineFeatures.PNext = &addressFeatures;
        if (barycentric)
        {
            barycentricFeatures.PNext = vulkan13Features.PNext;
            vulkan13Features.PNext = &barycentricFeatures;
        }
        var bufferInt64Atomics = (bool)atomicInt64Features.ShaderBufferInt64Atomics && baseFeatures.ShaderInt64;
        if (bufferInt64Atomics)
        {
            atomicInt64Features = new PhysicalDeviceShaderAtomicInt64Features
            {
                SType = StructureType.PhysicalDeviceShaderAtomicInt64Features,
                ShaderBufferInt64Atomics = true,
                PNext = vulkan13Features.PNext,
            };
            vulkan13Features.PNext = &atomicInt64Features;
        }
        imageAtomicInt64 &= baseFeatures.ShaderInt64;
        if (imageAtomicInt64)
        {
            imageAtomicInt64Features.ShaderImageInt64Atomics = true;
            imageAtomicInt64Features.PNext = vulkan13Features.PNext;
            vulkan13Features.PNext = &imageAtomicInt64Features;
        }
        if (nativeFloat16)
        {
            float16Features = new PhysicalDeviceShaderFloat16Int8Features
            {
                SType = StructureType.PhysicalDeviceShaderFloat16Int8Features,
                ShaderFloat16 = true,
                PNext = vulkan13Features.PNext,
            };
            vulkan13Features.PNext = &float16Features;
        }
        if (fmaFloat16)
        {
            shaderFmaFeatures = new PhysicalDeviceShaderFmaFeaturesKHR
            {
                SType = StructureType.PhysicalDeviceShaderFmaFeaturesKhr,
                ShaderFmaFloat16 = true,
                PNext = vulkan13Features.PNext,
            };
            vulkan13Features.PNext = &shaderFmaFeatures;
        }
        if (maximalReconvergence)
        {
            maximalReconvergenceFeatures.PNext = vulkan13Features.PNext;
            vulkan13Features.PNext = &maximalReconvergenceFeatures;
        }
        var robustBufferAccess2 = (bool)robustness2Features.RobustBufferAccess2 && baseFeatures.RobustBufferAccess;
        var indexing = new PhysicalDeviceDescriptorIndexingFeatures { SType = StructureType.PhysicalDeviceDescriptorIndexingFeatures };
        if (bindlessHeap)
        {
            var probe = new PhysicalDeviceFeatures2 { SType = StructureType.PhysicalDeviceFeatures2, PNext = &indexing };
            vk.GetPhysicalDeviceFeatures2(physical, &probe);
            if (!robustness2Features.NullDescriptor || !indexing.DescriptorBindingUpdateUnusedWhilePending ||
                !indexing.DescriptorBindingSampledImageUpdateAfterBind || !indexing.DescriptorBindingPartiallyBound ||
                !indexing.RuntimeDescriptorArray || !indexing.ShaderSampledImageArrayNonUniformIndexing)
            {
                vk.DestroyInstance(instance, null);
                return null;
            }
            indexing = new PhysicalDeviceDescriptorIndexingFeatures
            {
                SType = StructureType.PhysicalDeviceDescriptorIndexingFeatures,
                DescriptorBindingUpdateUnusedWhilePending = true,
                DescriptorBindingSampledImageUpdateAfterBind = true,
                DescriptorBindingPartiallyBound = true,
                RuntimeDescriptorArray = true,
                ShaderSampledImageArrayNonUniformIndexing = true,
                PNext = vulkan13Features.PNext,
            };
            vulkan13Features.PNext = &indexing;
        }
        // As on the presenter's device: null descriptors whenever the device has them (the bindless heap requires them).
        var nullDescriptor = (bool)robustness2Features.NullDescriptor;
        if (robustBufferAccess2 || nullDescriptor)
        {
            robustness2Features = new PhysicalDeviceRobustness2FeaturesEXT
            {
                SType = StructureType.PhysicalDeviceRobustness2FeaturesExt,
                RobustBufferAccess2 = robustBufferAccess2,
                NullDescriptor = nullDescriptor,
                PNext = vulkan13Features.PNext,
            };
            vulkan13Features.PNext = &robustness2Features;
        }
        var extensionNames = new List<string>();
        var hostQueryReset = new PhysicalDeviceHostQueryResetFeatures { SType = StructureType.PhysicalDeviceHostQueryResetFeatures };
        var hostQueryResetQuery = new PhysicalDeviceFeatures2 { SType = StructureType.PhysicalDeviceFeatures2, PNext = &hostQueryReset };
        vk.GetPhysicalDeviceFeatures2(physical, &hostQueryResetQuery);
        var endOfPipeClock = hostQueryReset.HostQueryReset ? Array.Find(EndOfPipeClock.Extensions, name => HasDeviceExtensions(vk, physical, [name])) : null;
        if (endOfPipeClock is not null)
        {
            hostQueryReset.PNext = vulkan13Features.PNext;
            vulkan13Features.PNext = &hostQueryReset;
            extensionNames.Add(endOfPipeClock);
        }
        const string maintenance8Extension = "VK_KHR_maintenance8";
        var maintenance8 = new PhysicalDeviceMaintenance8FeaturesKHR { SType = StructureType.PhysicalDeviceMaintenance8FeaturesKhr };
        if (HasDeviceExtensions(vk, physical, [maintenance8Extension]))
        {
            var maintenance8Query = new PhysicalDeviceFeatures2 { SType = StructureType.PhysicalDeviceFeatures2, PNext = &maintenance8 };
            vk.GetPhysicalDeviceFeatures2(physical, &maintenance8Query);
        }
        var depthColorCopy = (bool)maintenance8.Maintenance8;
        if (depthColorCopy)
        {
            maintenance8 = new PhysicalDeviceMaintenance8FeaturesKHR
            {
                SType = StructureType.PhysicalDeviceMaintenance8FeaturesKhr,
                Maintenance8 = true,
                PNext = vulkan13Features.PNext,
            };
            vulkan13Features.PNext = &maintenance8;
            extensionNames.Add(maintenance8Extension);
        }
        const string stencilExport = "VK_EXT_shader_stencil_export";
        var useStencilExport = HasDeviceExtensions(vk, physical, [stencilExport]);
        if (useStencilExport) extensionNames.Add(stencilExport);
        const string memoryBudget = "VK_EXT_memory_budget";
        var useMemoryBudget = HasDeviceExtensions(vk, physical, [memoryBudget]);
        if (useMemoryBudget) extensionNames.Add(memoryBudget);
        if (meshShaders)
        {
            meshFeatures = new PhysicalDeviceMeshShaderFeaturesEXT
            {
                SType = StructureType.PhysicalDeviceMeshShaderFeaturesExt,
                MeshShader = true,
                TaskShader = taskShaders,
                PNext = vulkan13Features.PNext,
            };
            vulkan13Features.PNext = &meshFeatures;
            extensionNames.Add(meshExtension);
        }
        if (imageAtomicInt64) extensionNames.Add(imageAtomicInt64Extension);
        if (fmaFloat16) extensionNames.Add(shaderFmaExtension);
        if (maximalReconvergence) extensionNames.Add(maximalReconvergenceExtension);
        if (robustBufferAccess2 || nullDescriptor) extensionNames.Add(robustness2Extension);
        if (graphicsPipelineLibrary)
        {
            graphicsPipelineLibraryFeatures = new PhysicalDeviceGraphicsPipelineLibraryFeaturesEXT
            {
                SType = StructureType.PhysicalDeviceGraphicsPipelineLibraryFeaturesExt,
                GraphicsPipelineLibrary = true,
                PNext = vulkan13Features.PNext,
            };
            vulkan13Features.PNext = &graphicsPipelineLibraryFeatures;
            extensionNames.Add(pipelineLibraryExtension);
            extensionNames.Add(graphicsPipelineLibraryExtension);
        }
        if (dynamicRendering) extensionNames.AddRange(RenderingExtensionNames);
        if (barycentric) extensionNames.Add(barycentricExtension);
        const string fillRectangleExtension = "VK_NV_fill_rectangle";
        var fillRectangle = HasDeviceExtensions(vk, physical, [fillRectangleExtension]);
        if (fillRectangle) extensionNames.Add(fillRectangleExtension);
        const string conservativeExtension = "VK_EXT_conservative_rasterization";
        var conservativeRasterization = HasDeviceExtensions(vk, physical, [conservativeExtension]);
        if (conservativeRasterization) extensionNames.Add(conservativeExtension);
        // The extension carries samplerFilterMinmax without the Vulkan 1.2 feature block, which the promoted feature
        // structures chained here exclude.
        const string samplerFilterMinmaxExtension = "VK_EXT_sampler_filter_minmax";
        var samplerFilterMinmax = HasDeviceExtensions(vk, physical, [samplerFilterMinmaxExtension]);
        if (samplerFilterMinmax) extensionNames.Add(samplerFilterMinmaxExtension);
        PhysicalDevicePageableDeviceLocalMemoryFeaturesEXT pageable = default;
        PhysicalDeviceMemoryPriorityFeaturesEXT memoryPriority = default;
        var usePriority = HasDeviceExtensions(vk, physical, [GpuResidency.PriorityExtension, GpuResidency.PageableExtension]) &&
            GpuResidency.QueryFeatures(vk, physical, &memoryPriority, &pageable);
        if (usePriority)
        {
            pageable.PNext = vulkan13Features.PNext;
            vulkan13Features.PNext = &memoryPriority;
            extensionNames.Add(GpuResidency.PriorityExtension);
            extensionNames.Add(GpuResidency.PageableExtension);
        }
        if (dynamicRendering && unused.DynamicRenderingUnusedAttachments)
        {
            unused.PNext = vulkan13Features.PNext;
            vulkan13Features.PNext = &unused;
            extensionNames.Add(unusedExtension);
        }
        if (maintenance7Features.Maintenance7)
        {
            maintenance7Features.PNext = vulkan13Features.PNext;
            vulkan13Features.PNext = &maintenance7Features;
            extensionNames.Add(maintenance7Extension);
        }
        var binary = new PhysicalDevicePipelineBinaryFeaturesKHR { SType = StructureType.PhysicalDevicePipelineBinaryFeaturesKhr };
        var maintenance = new PhysicalDeviceMaintenance5FeaturesKHR { SType = StructureType.PhysicalDeviceMaintenance5FeaturesKhr, PNext = &binary };
        if (pipelineBinaries)
        {
            string[] names = ["VK_KHR_pipeline_binary", "VK_KHR_maintenance5"];
            if (HasDeviceExtensions(vk, physical, names))
            {
                var query = new PhysicalDeviceFeatures2 { SType = StructureType.PhysicalDeviceFeatures2, PNext = &maintenance };
                vk.GetPhysicalDeviceFeatures2(physical, &query);
            }
            if (!binary.PipelineBinaries || !maintenance.Maintenance5)
            {
                vk.DestroyInstance(instance, null);
                return null;
            }
            binary.PNext = vulkan13Features.PNext;
            vulkan13Features.PNext = &maintenance;
            extensionNames.AddRange(names);
        }
        const string interlockExtension = "VK_EXT_fragment_shader_interlock";
        var interlock = new PhysicalDeviceFragmentShaderInterlockFeaturesEXT { SType = StructureType.PhysicalDeviceFragmentShaderInterlockFeaturesExt };
        if (HasDeviceExtensions(vk, physical, [interlockExtension]))
        {
            var query = new PhysicalDeviceFeatures2 { SType = StructureType.PhysicalDeviceFeatures2, PNext = &interlock };
            vk.GetPhysicalDeviceFeatures2(physical, &query);
            if (interlock.FragmentShaderPixelInterlock)
            {
                interlock.PNext = vulkan13Features.PNext;
                vulkan13Features.PNext = &interlock;
                extensionNames.Add(interlockExtension);
            }
        }

        var deviceExtensions = extensionNames.Count > 0 ? SilkMarshal.StringArrayToPtr(extensionNames.ToArray()) : 0;
        var deviceInfo = new DeviceCreateInfo
        {
            SType = StructureType.DeviceCreateInfo,
            PNext = &timelineFeatures,
            QueueCreateInfoCount = 1,
            PQueueCreateInfos = &queueInfo,
            PEnabledFeatures = &enabledFeatures,
            EnabledExtensionCount = (uint)extensionNames.Count,
            PpEnabledExtensionNames = (byte**)deviceExtensions,
        };
        var deviceCreated = vk.CreateDevice(physical, &deviceInfo, null, out var device);
        if (deviceExtensions != 0)
        {
            SilkMarshal.Free(deviceExtensions);
        }

        if (deviceCreated != Result.Success)
        {
            vk.DestroyInstance(instance, null);
            return null;
        }

        vk.GetDeviceQueue(device, family, 0, out var queue);
        vk.GetDeviceQueue(device, family, queueCount - 1, out var readbackQueue);
        var result = new HeadlessVulkan(vk, instance, physical, device, queue, family, apiVersion, enabledFeatures, dynamicRendering)
        {
            ReadbackQueue = readbackQueue,
            MemoryBudgetSupported = useMemoryBudget,
            SupportsFragmentShaderBarycentric = barycentric,
            SupportsPixelInterlock = interlock.FragmentShaderPixelInterlock,
            SupportsStencilExport = useStencilExport,
            SupportsFillRectangle = fillRectangle,
            SupportsConservativeRasterization = conservativeRasterization,
            SupportsMeshShaders = meshShaders,
            SupportsTaskShaders = taskShaders,
            SupportsUnusedAttachments = dynamicRendering && unused.DynamicRenderingUnusedAttachments,
            SupportsSecondaryScopes = maintenance7Features.Maintenance7,
            CanRequireComputeSubgroup32 = computeSubgroup32,
            SupportsImageInt64Atomics = imageAtomicInt64,
            SupportsBufferInt64Atomics = bufferInt64Atomics,
            SupportsGraphicsPipelineLibrary = graphicsPipelineLibrary,
            RobustBufferAccess2 = robustBufferAccess2,
            SupportsNullDescriptor = nullDescriptor,
            NativeFloat16Conversions = nativeFloat16,
            KeepsFloat16Denormals = SharpEmu.Libs.VideoOut.VulkanVideoPresenter.KeepsFloat16DenormalsFor(driver.DriverID),
            OrdersFloat16Zeros = SharpEmu.Libs.VideoOut.VulkanVideoPresenter.OrdersFloat16ZerosFor(driver.DriverID),
            SupportsFmaFloat16 = fmaFloat16,
            MaximalReconvergence = maximalReconvergence,
            ShaderRoundingModeRteFloat32 = floatControls.ShaderRoundingModeRtefloat32,
            ShaderDenormPreserveFloat32 = floatControls.ShaderDenormPreserveFloat32,
            ShaderDenormFlushFloat32 = floatControls.ShaderDenormFlushToZeroFloat32 &&
                floatControls.DenormBehaviorIndependence != ShaderFloatControlsIndependence.IndependenceNone,
            SamplerFilterMinmax = samplerFilterMinmax,
            DepthColorCopy = depthColorCopy,
            EndOfPipeClockExtension = endOfPipeClock,
        };
        if (sparseTable)
        {
            result.DeviceInfo.SparseQueue = queue;
            result.DeviceInfo.SparseQueueFamily = family;
        }
        result.DeviceInfo.ConfigureResidency(usePriority);
        if (validation)
        {
            result.RegisterDebugMessenger();
        }

        return result;
    }

    private static bool HasDeviceExtensions(Vk vk, PhysicalDevice physical, IReadOnlyList<string> names)
    {
        uint count = 0;
        if (vk.EnumerateDeviceExtensionProperties(physical, (byte*)null, &count, null) != Result.Success || count == 0)
        {
            return false;
        }

        var properties = new ExtensionProperties[count];
        fixed (ExtensionProperties* pointer = properties)
        {
            if (vk.EnumerateDeviceExtensionProperties(physical, (byte*)null, &count, pointer) != Result.Success)
            {
                return false;
            }
        }

        var available = new HashSet<string>();
        for (var index = 0; index < count; index++)
        {
            var property = properties[index];
            available.Add(SilkMarshal.PtrToString((nint)property.ExtensionName) ?? string.Empty);
        }

        return names.All(available.Contains);
    }

    private static void Require(Result result, string operation)
    {
        if (result != Result.Success)
        {
            throw new InvalidOperationException($"{operation} failed with {result}");
        }
    }
}

public sealed class HeadlessVulkanFixture : IDisposable
{
    internal HeadlessVulkan? Vulkan { get; } = HeadlessVulkan.TryCreate();

    public void Dispose() => Vulkan?.Dispose();
}

// Records the scheduler's device calls around a real device so tests can see waits and submits.
internal sealed class LoggingTickDevice : IGpuTickDevice
{
    private readonly IGpuTickDevice _inner;
    private readonly List<string> _log = new();

    public LoggingTickDevice(IGpuTickDevice inner) => _inner = inner;

    public object QueueGate => _inner.QueueGate;

    public ulong TimelineHandle => _inner.TimelineHandle;

    public ulong[] LastSubmitWaitTicks { get; private set; } = [];

    public string[] Log
    {
        get
        {
            lock (_log)
            {
                return _log.ToArray();
            }
        }
    }

    public ulong ReadTimeline() => _inner.ReadTimeline();

    public bool TryWaitTimeline(ulong tick, out string failure)
    {
        Note($"wait {tick}");
        return _inner.TryWaitTimeline(tick, out failure);
    }

    public nint[] AllocateBuffers(int count) => _inner.AllocateBuffers(count);

    public void BeginBuffer(nint buffer) => _inner.BeginBuffer(buffer);

    public void EndBuffer(nint buffer, bool hostRead) => _inner.EndBuffer(buffer, hostRead);

    public IGpuCommandBufferSource CreateBufferSource() => _inner.CreateBufferSource();

    public void ReleaseBufferSource(IGpuCommandBufferSource source) => _inner.ReleaseBufferSource(source);

    public bool TrySubmit(ReadOnlySpan<nint> buffers, SubmitBundle bundle, out string failure)
    {
        LastSubmitWaitTicks = bundle.WaitTicks.AsSpan(0, bundle.WaitCount).ToArray();
        for (var i = 0; i < bundle.SignalCount; i++)
        {
            if (bundle.SignalSemaphores[i] == TimelineHandle)
            {
                Note($"submit {bundle.SignalTicks[i]}");
            }
        }

        return _inner.TrySubmit(buffers, bundle, out failure);
    }

    public void Dispose() => _inner.Dispose();

    private void Note(string entry)
    {
        lock (_log)
        {
            _log.Add(entry);
        }
    }
}
