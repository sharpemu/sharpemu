// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Upscaling;
using SharpEmu.ShaderCompiler.Vulkan;
using Silk.NET.Vulkan;
using Silk.NET.Vulkan.Extensions.KHR;

namespace SharpEmu.Libs.VideoOut.Upscaling;

internal sealed unsafe class SparseMotionResolve(Vk vk, PhysicalDevice physicalDevice, Device device, KhrPushDescriptor descriptors)
    : IDisposable
{
    public const Format MotionFormat = Format.R16G16Sfloat;
    private const uint BindingCount = 3;

    private bool _initialized;
    private DescriptorSetLayout _setLayout;
    private PipelineLayout _layout;
    private Pipeline _pipeline;

    private readonly record struct ResolveParameters(SparseClipMotion Motion, Offset2D Offset, Extent2D Size);

    public bool IsAvailable
    {
        get
        {
            if (!_initialized)
            {
                _initialized = true;
                if (!SupportsMotionFormat() || !CreatePipeline())
                {
                    Dispose();
                }
            }

            return _pipeline.Handle != 0;
        }
    }

    public void Resolve(CommandBuffer command, in SparseClipMotion motion, in SuperResolutionImage velocity,
        in SuperResolutionImage depth, ImageView destination, Offset2D offset, Extent2D size)
    {
        var images = stackalloc DescriptorImageInfo[(int)BindingCount];
        images[0] = new DescriptorImageInfo(default, new ImageView(velocity.View), ImageLayout.General);
        images[1] = new DescriptorImageInfo(default, new ImageView(depth.View), ImageLayout.General);
        images[2] = new DescriptorImageInfo(default, destination, ImageLayout.General);
        var writes = stackalloc WriteDescriptorSet[(int)BindingCount];
        for (uint binding = 0; binding < BindingCount; binding++)
        {
            writes[binding] = new WriteDescriptorSet
            {
                SType = StructureType.WriteDescriptorSet,
                DstBinding = binding,
                DescriptorCount = 1,
                DescriptorType = TypeOf(binding),
                PImageInfo = &images[binding],
            };
        }

        var parameters = new ResolveParameters(motion, offset, size);
        vk.CmdBindPipeline(command, PipelineBindPoint.Compute, _pipeline);
        descriptors.CmdPushDescriptorSet(command, PipelineBindPoint.Compute, _layout, 0, BindingCount, writes);
        vk.CmdPushConstants(command, _layout, ShaderStageFlags.ComputeBit, 0, (uint)sizeof(ResolveParameters), &parameters);
        vk.CmdDispatch(command, (size.Width + 7) / 8, (size.Height + 7) / 8, 1);
    }

    private static DescriptorType TypeOf(uint binding) =>
        binding == BindingCount - 1 ? DescriptorType.StorageImage : DescriptorType.SampledImage;

    private bool SupportsMotionFormat()
    {
        vk.GetPhysicalDeviceFeatures(physicalDevice, out var features);
        var extended = new FormatProperties3 { SType = StructureType.FormatProperties3 };
        var properties = new FormatProperties2 { SType = StructureType.FormatProperties2, PNext = &extended };
        vk.GetPhysicalDeviceFormatProperties2(physicalDevice, MotionFormat, &properties);
        const FormatFeatureFlags2 required = FormatFeatureFlags2.StorageImageBit | FormatFeatureFlags2.SampledImageBit |
            FormatFeatureFlags2.StorageWriteWithoutFormatBit;
        return features.ShaderStorageImageWriteWithoutFormat && (extended.OptimalTilingFeatures & required) == required;
    }

    private bool CreatePipeline()
    {
        var bindings = stackalloc DescriptorSetLayoutBinding[(int)BindingCount];
        for (uint binding = 0; binding < BindingCount; binding++)
        {
            bindings[binding] = new(binding, TypeOf(binding), 1, ShaderStageFlags.ComputeBit);
        }

        var setInfo = new DescriptorSetLayoutCreateInfo
        {
            SType = StructureType.DescriptorSetLayoutCreateInfo,
            Flags = DescriptorSetLayoutCreateFlags.PushDescriptorBitKhr,
            BindingCount = BindingCount,
            PBindings = bindings,
        };
        if (vk.CreateDescriptorSetLayout(device, &setInfo, null, out _setLayout) != Result.Success)
        {
            return false;
        }

        var setLayout = _setLayout;
        var range = new PushConstantRange(ShaderStageFlags.ComputeBit, 0, (uint)sizeof(ResolveParameters));
        var layoutInfo = new PipelineLayoutCreateInfo
        {
            SType = StructureType.PipelineLayoutCreateInfo,
            SetLayoutCount = 1,
            PSetLayouts = &setLayout,
            PushConstantRangeCount = 1,
            PPushConstantRanges = &range,
        };
        if (vk.CreatePipelineLayout(device, &layoutInfo, null, out _layout) != Result.Success)
        {
            return false;
        }

        var spirv = BlitShaders.CreateSparseMotionResolve();
        ShaderModule shader;
        fixed (byte* code = spirv)
        {
            var info = new ShaderModuleCreateInfo
            {
                SType = StructureType.ShaderModuleCreateInfo,
                CodeSize = (nuint)spirv.Length,
                PCode = (uint*)code,
            };
            if (vk.CreateShaderModule(device, &info, null, out shader) != Result.Success)
            {
                return false;
            }
        }

        fixed (byte* entry = "main\0"u8)
        {
            var info = new ComputePipelineCreateInfo
            {
                SType = StructureType.ComputePipelineCreateInfo,
                Stage = new PipelineShaderStageCreateInfo
                {
                    SType = StructureType.PipelineShaderStageCreateInfo,
                    Stage = ShaderStageFlags.ComputeBit,
                    Module = shader,
                    PName = entry,
                },
                Layout = _layout,
            };
            var result = vk.CreateComputePipelines(device, default, 1, &info, null, out var created);
            vk.DestroyShaderModule(device, shader, null);
            _pipeline = result == Result.Success ? created : default;
            return result == Result.Success;
        }
    }

    public void Dispose()
    {
        vk.DestroyPipeline(device, _pipeline, null);
        vk.DestroyPipelineLayout(device, _layout, null);
        vk.DestroyDescriptorSetLayout(device, _setLayout, null);
        _pipeline = default;
        _layout = default;
        _setLayout = default;
    }
}
