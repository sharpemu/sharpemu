// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later


using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.Libs.Gpu.Vulkan;
using SharpEmu.ShaderCompiler.Vulkan;
using Silk.NET.Vulkan;

namespace SharpEmu.Libs.Gpu.Images;

internal sealed unsafe class PackedColorConverter : IDisposable
{
    private readonly GpuDeviceInfo _device;
    private readonly TickDescriptorPools _sets;
    private DescriptorSetLayout _setLayout;
    private PipelineLayout _layout;
    private readonly Dictionary<(PackedColorLayout, SpirvImageDim, uint, bool), Pipeline> _pipelines = new();

    // Pack and unpack dispatches recorded so far (tests count the commits of a scope and the refills of its proxy).
    internal long Packs;
    internal long Unpacks;

    internal PackedColorConverter(GpuDeviceInfo device, SubmissionScheduler scheduler)
    {
        _device = device;
        _sets = new(device, scheduler, [new(DescriptorType.StorageImage, 128)], 64);
        var bindings = stackalloc DescriptorSetLayoutBinding[2];
        for (uint i = 0; i < 2; i++) bindings[i] = new(i, DescriptorType.StorageImage, 1, ShaderStageFlags.ComputeBit);
        var info = new DescriptorSetLayoutCreateInfo { SType = StructureType.DescriptorSetLayoutCreateInfo, BindingCount = 2, PBindings = bindings };
        Check(device.Vk.CreateDescriptorSetLayout(device.Device, &info, null, out _setLayout));
        var setLayout = _setLayout;
        var push = new PushConstantRange(ShaderStageFlags.ComputeBit, 0, 16);
        var layout = new PipelineLayoutCreateInfo
        {
            SType = StructureType.PipelineLayoutCreateInfo, SetLayoutCount = 1, PSetLayouts = &setLayout,
            PushConstantRangeCount = 1, PPushConstantRanges = &push,
        };
        try { Check(device.Vk.CreatePipelineLayout(device.Device, &layout, null, out _layout)); }
        catch { Dispose(); throw; }
    }

    private Pipeline Pipeline(PackedColorBinding binding, bool pack)
    {
        var key = (binding.Encoding.Layout, binding.Dimension, binding.Title.Backing.Samples, pack);
        if (_pipelines.TryGetValue(key, out var pipeline)) return pipeline;
        var bytes = PackedColorShaders.Create(key.Item1, key.Item2, key.Item3, pack);
        ShaderModule module;
        fixed (byte* code = bytes)
        {
            var info = new ShaderModuleCreateInfo { SType = StructureType.ShaderModuleCreateInfo, CodeSize = (nuint)bytes.Length, PCode = (uint*)code };
            Check(_device.Vk.CreateShaderModule(_device.Device, &info, null, out module));
        }
        try
        {
            fixed (byte* entry = "main\0"u8)
            {
                var info = new ComputePipelineCreateInfo
                {
                    SType = StructureType.ComputePipelineCreateInfo, Layout = _layout,
                    Stage = new PipelineShaderStageCreateInfo { SType = StructureType.PipelineShaderStageCreateInfo,
                        Stage = ShaderStageFlags.ComputeBit, Module = module, PName = entry },
                };
                Check(_device.Vk.CreateComputePipelines(_device.Device, default, 1, &info, null, out pipeline));
            }
            _pipelines.Add(key, pipeline);
            return pipeline;
        }
        finally { _device.Vk.DestroyShaderModule(_device.Device, module, null); }
    }

    internal void Prepare(CommandBuffer command, PackedColorBinding binding, uint width, uint height, uint layers, bool clear)
    {
        var valid = binding.Title.SyncedColorExtent;
        if (!clear && (!ReferenceEquals(binding.Title.SyncedColor, binding) ||
            width > valid.Width || height > valid.Height || layers > valid.Depth))
            Convert(command, binding, width, height, layers, pack: false);
        binding.Proxy.Transition(AccessFlags.ColorAttachmentReadBit | AccessFlags.ColorAttachmentWriteBit, binding.Range, command);
    }

    internal void Convert(CommandBuffer command, PackedColorBinding binding, uint width, uint height, uint layers, bool pack, bool preserveEncoding = true)
    {
        // A store to RGB9E5 also reads the original exponent for unchanged texels.
        binding.Title.Transition(pack ? AccessFlags.ShaderReadBit | AccessFlags.ShaderWriteBit : AccessFlags.ShaderReadBit, binding.Range, command);
        binding.Proxy.Transition(pack ? AccessFlags.ShaderReadBit | AccessFlags.ShaderWriteBit : AccessFlags.ShaderWriteBit, binding.Range, command);
        var pipeline = Pipeline(binding, pack);
        var set = _sets.Allocate(_setLayout);
        var infos = stackalloc DescriptorImageInfo[2];
        infos[0] = new(default, binding.PackedStorage, ImageLayout.General);
        infos[1] = new(default, binding.ProxyStorage, ImageLayout.General);
        var writes = stackalloc WriteDescriptorSet[2];
        for (uint i = 0; i < 2; i++)
            writes[i] = new WriteDescriptorSet { SType = StructureType.WriteDescriptorSet, DstSet = set, DstBinding = i,
                DescriptorCount = 1, DescriptorType = DescriptorType.StorageImage, PImageInfo = infos + i };
        var vk = _device.Vk;
        vk.UpdateDescriptorSets(_device.Device, 2, writes, 0, null);
        vk.CmdBindPipeline(command, PipelineBindPoint.Compute, pipeline);
        vk.CmdBindDescriptorSets(command, PipelineBindPoint.Compute, _layout, 0, 1, &set, 0, null);
        uint* size = stackalloc uint[4] { width, height, binding.FirstSlice, preserveEncoding ? 1u : 0u };
        vk.CmdPushConstants(command, _layout, ShaderStageFlags.ComputeBit, 0, 16, size);
        vk.CmdDispatch(command, (width + 7) / 8, (height + 7) / 8, layers);
        if (pack) Interlocked.Increment(ref Packs);
        else Interlocked.Increment(ref Unpacks);
        NativeBindingEpoch.Advance();
        binding.Title.SyncedColor = binding;
        binding.Title.SyncedColorExtent = new(width, height, layers);
    }

    private static void Check(Result result)
    {
        if (result != Result.Success) throw SubmissionScheduler.Fatal($"Cannot create packed color conversion resources: {result}.");
    }

    public void Dispose()
    {
        _sets.Dispose();
        foreach (var pipeline in _pipelines.Values) _device.Vk.DestroyPipeline(_device.Device, pipeline, null);
        if (_layout.Handle != 0) _device.Vk.DestroyPipelineLayout(_device.Device, _layout, null);
        if (_setLayout.Handle != 0) _device.Vk.DestroyDescriptorSetLayout(_device.Device, _setLayout, null);
    }
}
