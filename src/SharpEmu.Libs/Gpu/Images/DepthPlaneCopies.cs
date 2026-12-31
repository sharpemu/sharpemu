// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.ShaderCompiler.Vulkan;
using Silk.NET.Vulkan;

namespace SharpEmu.Libs.Gpu.Images;

// Copies the depth plane of a depth-stencil image to a color or depth image and back. The driver's own copy of one plane of the
// interleaved format took 0.27 ms (out) and 0.33 ms (in) for 1920x1080 on an RTX 4070 Laptop, a depth image without stencil
// 0.02 ms: a compute pass reads the plane and a depth draw writes it, which leaves the stencil plane as it is.
internal sealed unsafe class DepthPlaneCopies : IDisposable
{
    private const uint SetsPerPool = 64;
    private readonly GpuDeviceInfo _device;
    private readonly SubmissionScheduler _scheduler;
    private readonly ColorToMultisampleDepthBlit _blit;
    private readonly TickDescriptorPools _pools;
    private DescriptorSetLayout _setLayout;
    private PipelineLayout _layout;
    private Pipeline _pipeline;

    internal DepthPlaneCopies(GpuDeviceInfo device, SubmissionScheduler scheduler, ColorToMultisampleDepthBlit blit)
    {
        _device = device;
        _scheduler = scheduler;
        _blit = blit;
        _pools = new TickDescriptorPools(device, scheduler,
            [new DescriptorPoolSize(DescriptorType.SampledImage, SetsPerPool), new DescriptorPoolSize(DescriptorType.StorageImage, SetsPerPool)], SetsPerPool);
    }

    // False when the images need the driver's copy.
    internal bool TryCopy(CachedImage source, CachedImage destination)
    {
        // A device need not sample the depth-stencil format.
        var reads = source.Backing.Format == Format.D32SfloatS8Uint && destination.Backing.Format == Format.R32Sfloat &&
                    (source.Backing.Usage & ImageUsageFlags.SampledBit) != 0 && (destination.Backing.Usage & ImageUsageFlags.StorageBit) != 0;
        var writes = (source.Backing.Format, destination.Backing.Format) is (Format.R32Sfloat, Format.D32SfloatS8Uint) or
                         (Format.D32SfloatS8Uint, Format.D32Sfloat) or (Format.D32Sfloat, Format.D32SfloatS8Uint) &&
                     (source.Backing.Usage & ImageUsageFlags.SampledBit) != 0;
        if ((!reads && !writes) || !IsSinglePlane(source) || !IsSinglePlane(destination) ||
            source.Backing.Extent.Width != destination.Backing.Extent.Width || source.Backing.Extent.Height != destination.Backing.Extent.Height)
        {
            return false;
        }

        if (reads)
        {
            ReadDepth(source, destination);
        }
        else
        {
            _blit.Blit(source, destination, source.Backing.Format);
        }

        // As after the driver's copy (CachedImage.CopyFrom).
        destination.Transition(AccessFlags.ShaderReadBit | AccessFlags.TransferReadBit, null, new CommandBuffer(_scheduler.Current.Handle));
        return true;
    }

    private static bool IsSinglePlane(CachedImage image) =>
        image.Backing.ImageType == ImageType.Type2D && image.Backing.Samples == 1 && image.Backing.MipLevels == 1 && image.Backing.Layers == 1 &&
        image.Description.PixelFormat == image.Backing.Format && image.Description.Samples == 1 &&
        image.Description.Extent.Width == image.Backing.Extent.Width && image.Description.Extent.Height == image.Backing.Extent.Height;

    private void ReadDepth(CachedImage source, CachedImage destination)
    {
        _scheduler.EndRendering();
        var vk = _device.Vk;
        var command = new CommandBuffer(_scheduler.Current.Handle);
        source.Transition(AccessFlags.ShaderReadBit, null, command);
        destination.Transition(AccessFlags.ShaderWriteBit, null, command);
        var pipeline = GetPipeline();
        var set = _pools.Allocate(_setLayout);
        var images = stackalloc DescriptorImageInfo[2];
        images[0] = new DescriptorImageInfo(default, source.GetOrCreateView(ImageViewDescription.Default with
        {
            Format = source.Backing.Format,
            Aspect = ImageAspectFlags.DepthBit,
            Usage = ImageUsageFlags.SampledBit,
        }), ImageLayout.General);
        images[1] = new DescriptorImageInfo(default, destination.GetOrCreateView(ImageViewDescription.Default with
        {
            Format = destination.Backing.Format,
            Aspect = ImageAspectFlags.ColorBit,
            Usage = ImageUsageFlags.StorageBit,
        }), ImageLayout.General);
        var writes = stackalloc WriteDescriptorSet[2];
        for (uint binding = 0; binding < 2; binding++)
        {
            writes[binding] = new WriteDescriptorSet
            {
                SType = StructureType.WriteDescriptorSet,
                DstSet = set,
                DstBinding = binding,
                DescriptorCount = 1,
                DescriptorType = binding == 0 ? DescriptorType.SampledImage : DescriptorType.StorageImage,
                PImageInfo = images + binding,
            };
        }

        vk.UpdateDescriptorSets(_device.Device, 2, writes, 0, null);
        vk.CmdBindPipeline(command, PipelineBindPoint.Compute, pipeline);
        vk.CmdBindDescriptorSets(command, PipelineBindPoint.Compute, _layout, 0, 1, &set, 0, null);
        Vulkan.NativeBindingEpoch.Advance();
        vk.CmdDispatch(command, (source.Backing.Extent.Width + 7) / 8, (source.Backing.Extent.Height + 7) / 8, 1);
    }

    private Pipeline GetPipeline()
    {
        if (_pipeline.Handle != 0)
        {
            return _pipeline;
        }

        var vk = _device.Vk;
        var bindings = stackalloc DescriptorSetLayoutBinding[2];
        bindings[0] = new DescriptorSetLayoutBinding(0, DescriptorType.SampledImage, 1, ShaderStageFlags.ComputeBit);
        bindings[1] = new DescriptorSetLayoutBinding(1, DescriptorType.StorageImage, 1, ShaderStageFlags.ComputeBit);
        var setInfo = new DescriptorSetLayoutCreateInfo { SType = StructureType.DescriptorSetLayoutCreateInfo, BindingCount = 2, PBindings = bindings };
        Require(vk.CreateDescriptorSetLayout(_device.Device, &setInfo, null, out _setLayout), "vkCreateDescriptorSetLayout");
        var setLayout = _setLayout;
        var layoutInfo = new PipelineLayoutCreateInfo { SType = StructureType.PipelineLayoutCreateInfo, SetLayoutCount = 1, PSetLayouts = &setLayout };
        Require(vk.CreatePipelineLayout(_device.Device, &layoutInfo, null, out _layout), "vkCreatePipelineLayout");
        var spirv = BlitShaders.CreateDepthToColorCopy();
        ShaderModule module;
        fixed (byte* code = spirv)
        {
            var moduleInfo = new ShaderModuleCreateInfo { SType = StructureType.ShaderModuleCreateInfo, CodeSize = (nuint)spirv.Length, PCode = (uint*)code };
            Require(vk.CreateShaderModule(_device.Device, &moduleInfo, null, out module), "vkCreateShaderModule");
        }

        Result created;
        fixed (byte* entry = "main\0"u8)
        {
            var info = new ComputePipelineCreateInfo
            {
                SType = StructureType.ComputePipelineCreateInfo,
                Layout = _layout,
                Stage = new PipelineShaderStageCreateInfo
                {
                    SType = StructureType.PipelineShaderStageCreateInfo,
                    Stage = ShaderStageFlags.ComputeBit,
                    Module = module,
                    PName = entry,
                },
            };
            created = vk.CreateComputePipelines(_device.Device, default, 1, &info, null, out _pipeline);
        }

        vk.DestroyShaderModule(_device.Device, module, null);
        Require(created, "vkCreateComputePipelines");
        return _pipeline;
    }

    private static void Require(Result result, string operation)
    {
        if (result != Result.Success)
        {
            throw SubmissionScheduler.Fatal($"{operation}(depth plane copy) failed: result={result}.");
        }
    }

    public void Dispose()
    {
        _pools.Dispose();
        _device.Vk.DestroyPipeline(_device.Device, _pipeline, null);
        _device.Vk.DestroyPipelineLayout(_device.Device, _layout, null);
        _device.Vk.DestroyDescriptorSetLayout(_device.Device, _setLayout, null);
    }
}
