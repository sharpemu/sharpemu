// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.ShaderCompiler.Vulkan;
using Silk.NET.Vulkan;

namespace SharpEmu.Libs.Gpu.Vulkan;

internal sealed unsafe class DeviceTimePipeline : IDisposable
{
    private readonly GpuDeviceInfo _device;
    private DescriptorSetLayout _setLayout;
    private PipelineLayout _layout;
    private Pipeline _pipeline;
    private RecycledDescriptorSets? _sets;
    private readonly DescriptorSet _set;

    public DeviceTimePipeline(GpuDeviceInfo device, GpuBuffer times)
    {
        _device = device;
        ShaderModule module = default;
        try
        {
            var binding = new DescriptorSetLayoutBinding(0, DescriptorType.StorageBuffer, 1, ShaderStageFlags.ComputeBit);
            var setInfo = new DescriptorSetLayoutCreateInfo
            {
                SType = StructureType.DescriptorSetLayoutCreateInfo, BindingCount = 1, PBindings = &binding,
            };
            Check(device.Vk.CreateDescriptorSetLayout(device.Device, &setInfo, null, out _setLayout));
            _sets = new RecycledDescriptorSets(device, _setLayout, 1);
            _set = _sets.Rent();
            var buffer = new DescriptorBufferInfo(times.Handle, 0, times.Size);
            var write = new WriteDescriptorSet
            {
                SType = StructureType.WriteDescriptorSet, DstSet = _set, DescriptorCount = 1,
                DescriptorType = DescriptorType.StorageBuffer, PBufferInfo = &buffer,
            };
            device.Vk.UpdateDescriptorSets(device.Device, 1, &write, 0, null);
            var setLayout = _setLayout;
            var push = new PushConstantRange(ShaderStageFlags.ComputeBit, 0, SpirvDeviceTime.PushWords * sizeof(uint));
            var layoutInfo = new PipelineLayoutCreateInfo
            {
                SType = StructureType.PipelineLayoutCreateInfo, SetLayoutCount = 1, PSetLayouts = &setLayout,
                PushConstantRangeCount = 1, PPushConstantRanges = &push,
            };
            Check(device.Vk.CreatePipelineLayout(device.Device, &layoutInfo, null, out _layout));
            var spirv = SpirvDeviceTime.Create();
            fixed (byte* code = spirv)
            {
                var info = new ShaderModuleCreateInfo
                {
                    SType = StructureType.ShaderModuleCreateInfo, CodeSize = (nuint)spirv.Length, PCode = (uint*)code,
                };
                Check(device.Vk.CreateShaderModule(device.Device, &info, null, out module));
            }
            fixed (byte* entry = "main\0"u8)
            {
                var info = new ComputePipelineCreateInfo
                {
                    SType = StructureType.ComputePipelineCreateInfo, Layout = _layout,
                    Stage = new PipelineShaderStageCreateInfo
                    {
                        SType = StructureType.PipelineShaderStageCreateInfo, Stage = ShaderStageFlags.ComputeBit,
                        Module = module, PName = entry,
                    },
                };
                Check(device.Vk.CreateComputePipelines(device.Device, default, 1, &info, null, out _pipeline));
            }
        }
        catch { Dispose(); throw; }
        finally { if (module.Handle != 0) device.Vk.DestroyShaderModule(device.Device, module, null); }
    }

    public void Record(CommandBuffer command, DeviceTimeScale scale, ulong offset)
    {
        var push = stackalloc uint[(int)SpirvDeviceTime.PushWords];
        var next = 0;
        foreach (ref readonly var line in scale.Lines)
        {
            foreach (var value in (ReadOnlySpan<ulong>)[line.Start, line.Value, line.Rate])
            {
                push[next++] = (uint)value;
                push[next++] = (uint)(value >> 32);
            }
        }

        push[next++] = checked((uint)(offset / sizeof(uint)));
        push[next] = (uint)scale.UnusedBits;
        var set = _set;
        _device.Vk.CmdBindPipeline(command, PipelineBindPoint.Compute, _pipeline);
        _device.Vk.CmdBindDescriptorSets(command, PipelineBindPoint.Compute, _layout, 0, 1, &set, 0, null);
        _device.Vk.CmdPushConstants(command, _layout, ShaderStageFlags.ComputeBit, 0, SpirvDeviceTime.PushWords * sizeof(uint), push);
        NativeBindingEpoch.Advance();
        _device.Vk.CmdDispatch(command, 1, 1, 1);
    }

    private static void Check(Result result)
    {
        if (result != Result.Success) throw SubmissionScheduler.Fatal($"Cannot create the conversion of device times: {result}.");
    }

    public void Dispose()
    {
        _sets?.Dispose();
        _sets = null;
        if (_pipeline.Handle != 0) _device.Vk.DestroyPipeline(_device.Device, _pipeline, null);
        if (_layout.Handle != 0) _device.Vk.DestroyPipelineLayout(_device.Device, _layout, null);
        if (_setLayout.Handle != 0) _device.Vk.DestroyDescriptorSetLayout(_device.Device, _setLayout, null);
        _pipeline = default;
        _layout = default;
        _setLayout = default;
    }
}
