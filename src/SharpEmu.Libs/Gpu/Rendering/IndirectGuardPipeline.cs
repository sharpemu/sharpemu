// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.Libs.Gpu.Vulkan;
using SharpEmu.ShaderCompiler.Vulkan;
using Silk.NET.Vulkan;
using Silk.NET.Vulkan.Extensions.KHR;
using VkBuffer = Silk.NET.Vulkan.Buffer;

namespace SharpEmu.Libs.Gpu.Rendering;

// Copies and clamps GPU-read indirect arguments into device-local scratch before Vulkan executes the command.
internal sealed unsafe class IndirectGuardPipeline : IDisposable
{
    public const int ScratchSlotCount = 16384;
    public const ulong SlotBytes = IndirectArgumentGuard.SlotBytes;
    private const ulong ScratchBufferBytes = ScratchSlotCount * SlotBytes;

    private readonly GpuDeviceInfo _device;
    private readonly KhrPushDescriptor _pushDescriptors;
    // The device was created with drawIndirectFirstInstance: an indirect draw may start at a nonzero instance.
    private readonly bool _drawIndirectFirstInstance;
    private readonly object _scratchGate = new();
    private DescriptorSetLayout _setLayout;
    private PipelineLayout _layout;
    private Pipeline _pipeline;
    private GpuBuffer? _scratch;
    // The guard's counts of the records it ran nothing for (SpirvIndirectGuard.Counter*), host-visible: the CPU reads them
    // when it records the next guard pass, without waiting for the GPU, and reports what grew since (rate-limited).
    private GpuBuffer? _counters;
    private int _nextScratchSlot;
    private uint _reportedDispatches;
    private uint _reportedFirstInstanceDraws;
    private long _dispatchReports;
    private long _firstInstanceReports;

    public IndirectGuardPipeline(GpuDeviceInfo device, SubmissionScheduler scheduler, KhrPushDescriptor pushDescriptors,
        bool drawIndirectFirstInstance)
    {
        _device = device;
        _pushDescriptors = pushDescriptors;
        _drawIndirectFirstInstance = drawIndirectFirstInstance;
        ShaderModule module = default;
        try
        {
            var bindings = stackalloc DescriptorSetLayoutBinding[3];
            for (uint index = 0; index < 3; index++)
            {
                bindings[index] = new DescriptorSetLayoutBinding(index, DescriptorType.StorageBuffer, 1, ShaderStageFlags.ComputeBit);
            }

            var setInfo = new DescriptorSetLayoutCreateInfo
            {
                SType = StructureType.DescriptorSetLayoutCreateInfo,
                Flags = DescriptorSetLayoutCreateFlags.PushDescriptorBitKhr,
                BindingCount = 3,
                PBindings = bindings,
            };
            Check(device.Vk.CreateDescriptorSetLayout(device.Device, &setInfo, null, out _setLayout));

            var setLayout = _setLayout;
            var pushRange = new PushConstantRange(ShaderStageFlags.ComputeBit, 0, SpirvIndirectGuard.PushWordCount * sizeof(uint));
            var layoutInfo = new PipelineLayoutCreateInfo
            {
                SType = StructureType.PipelineLayoutCreateInfo,
                SetLayoutCount = 1,
                PSetLayouts = &setLayout,
                PushConstantRangeCount = 1,
                PPushConstantRanges = &pushRange,
            };
            Check(device.Vk.CreatePipelineLayout(device.Device, &layoutInfo, null, out _layout));

            var spirv = SpirvIndirectGuard.Create();
            fixed (byte* code = spirv)
            {
                var moduleInfo = new ShaderModuleCreateInfo
                {
                    SType = StructureType.ShaderModuleCreateInfo,
                    CodeSize = (nuint)spirv.Length,
                    PCode = (uint*)code,
                };
                Check(device.Vk.CreateShaderModule(device.Device, &moduleInfo, null, out module));
            }

            fixed (byte* entry = "main\0"u8)
            {
                var pipelineInfo = new ComputePipelineCreateInfo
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
                Check(device.Vk.CreateComputePipelines(device.Device, default, 1, &pipelineInfo, null, out _pipeline));
            }

            _scratch = new GpuBuffer(device, scheduler, GpuBufferUsage.DeviceLocal, 0, GpuBuffer.AllFlags, ScratchBufferBytes);
            _counters = new GpuBuffer(device, scheduler, GpuBufferUsage.Download, 0, GpuBuffer.AllFlags, SpirvIndirectGuard.CounterWords * sizeof(uint));
            _counters.Write(0, new byte[SpirvIndirectGuard.CounterWords * sizeof(uint)]);
            if (!drawIndirectFirstInstance)
            {
                Console.Error.WriteLine("[GPU][WARN][INDIRECT_GUARD] The device lacks drawIndirectFirstInstance: an indirect draw the GPU reads " +
                    "that starts at a nonzero instance draws nothing.");
            }
        }
        catch
        {
            Dispose();
            throw;
        }
        finally
        {
            if (module.Handle != 0)
            {
                device.Vk.DestroyShaderModule(device.Device, module, null);
            }
        }
    }

    public BufferBinding RecordDispatch(
        CommandBuffer command, BufferBinding src, ReadOnlySpan<int> physicalAxisOfLogical)
    {
        if ((src.Offset & 3) != 0)
        {
            throw SubmissionScheduler.Fatal($"The indirect dispatch arguments offset is not dword aligned: offset=0x{src.Offset:X}.");
        }

        if (physicalAxisOfLogical.Length != 3 ||
            (uint)physicalAxisOfLogical[0] > 2 || (uint)physicalAxisOfLogical[1] > 2 || (uint)physicalAxisOfLogical[2] > 2)
        {
            throw SubmissionScheduler.Fatal("The indirect dispatch guard axis mapping is invalid.");
        }

        var max = _device.MaxComputeWorkGroupCount;
        ReadOnlySpan<uint> physicalLimits = [max.X, max.Y, max.Z];
        var firstSlot = AllocateScratchSlots(1);
        var scratchOffset = (ulong)firstSlot * SlotBytes;

        var srcBuffer = new VkBuffer(src.Handle);
        var alignment = _device.MinStorageBufferOffsetAlignment;
        var srcBase = src.Offset / alignment * alignment;
        var srcPrefixBytes = src.Offset - srcBase;
        var srcRange = srcPrefixBytes + 12ul;

        EmitPreBarrier(command, srcBuffer, src.Offset, 12ul, scratchOffset, SlotBytes);
        BindAndPushDescriptors(command, srcBuffer, srcBase, srcRange);

        var push = stackalloc uint[(int)SpirvIndirectGuard.PushWordCount];
        push[0] = SpirvIndirectGuard.KindDispatch;
        push[1] = checked((uint)(srcPrefixBytes / sizeof(uint)));
        push[2] = checked((uint)(firstSlot * IndirectArgumentGuard.SlotWords));
        push[3] = physicalLimits[physicalAxisOfLogical[0]];
        push[4] = physicalLimits[physicalAxisOfLogical[1]];
        push[5] = physicalLimits[physicalAxisOfLogical[2]];
        push[6] = (uint)physicalAxisOfLogical[0];
        push[7] = (uint)physicalAxisOfLogical[1];
        push[8] = (uint)physicalAxisOfLogical[2];

        _device.Vk.CmdPushConstants(command, _layout, ShaderStageFlags.ComputeBit, 0, SpirvIndirectGuard.PushWordCount * sizeof(uint), push);
        NativeBindingEpoch.Advance();
        _device.Vk.CmdDispatch(command, 1, 1, 1);

        EmitPostBarrier(command, scratchOffset, SlotBytes);
        return new BufferBinding(_scratch!.Handle.Handle, scratchOffset);
    }

    public BufferBinding RecordDrawIndexed(
        CommandBuffer command, BufferBinding src, uint boundIndexRange, ReadOnlySpan<uint> offsets)
    {
        if ((src.Offset & 3) != 0)
        {
            throw SubmissionScheduler.Fatal($"The indexed indirect draw arguments offset is not dword aligned: offset=0x{src.Offset:X}.");
        }

        var count = offsets.IsEmpty ? 1 : offsets.Length;
        ulong spanBytes = 20ul;
        if (!offsets.IsEmpty)
        {
            spanBytes = 0;
            foreach (var offset in offsets)
            {
                if ((offset & 3) != 0)
                {
                    throw SubmissionScheduler.Fatal($"An indexed indirect run offset is not dword aligned: offset=0x{offset:X}.");
                }
                spanBytes = Math.Max(spanBytes, (ulong)offset + 20ul);
            }
        }

        var firstSlot = AllocateScratchSlots(count);
        var scratchOffset = (ulong)firstSlot * SlotBytes;
        var scratchBytes = (ulong)count * SlotBytes;

        var srcBuffer = new VkBuffer(src.Handle);
        var alignment = _device.MinStorageBufferOffsetAlignment;
        var srcBase = src.Offset / alignment * alignment;
        var srcPrefixBytes = src.Offset - srcBase;
        var srcRange = srcPrefixBytes + spanBytes;

        EmitPreBarrier(command, srcBuffer, src.Offset, spanBytes, scratchOffset, scratchBytes);
        BindAndPushDescriptors(command, srcBuffer, srcBase, srcRange);

        var push = stackalloc uint[(int)SpirvIndirectGuard.PushWordCount];
        push[0] = SpirvIndirectGuard.KindDrawIndexed;
        push[3] = boundIndexRange;
        push[4] = IndirectArgumentGuard.MaxInstanceCount;
        push[5] = _drawIndirectFirstInstance ? 1u : 0u;
        push[6] = 0;
        push[7] = 1;
        push[8] = 2;

        NativeBindingEpoch.Advance();
        for (var index = 0; index < count; index++)
        {
            var entryOffset = offsets.IsEmpty ? 0u : offsets[index];
            push[1] = checked((uint)((srcPrefixBytes + entryOffset) / sizeof(uint)));
            push[2] = checked((uint)((firstSlot + index) * IndirectArgumentGuard.SlotWords));
            _device.Vk.CmdPushConstants(command, _layout, ShaderStageFlags.ComputeBit, 0, SpirvIndirectGuard.PushWordCount * sizeof(uint), push);
            _device.Vk.CmdDispatch(command, 1, 1, 1);
        }

        EmitPostBarrier(command, scratchOffset, scratchBytes);
        return new BufferBinding(_scratch!.Handle.Handle, scratchOffset);
    }

    public BufferBinding RecordDrawAuto(CommandBuffer command, BufferBinding src)
    {
        if ((src.Offset & 3) != 0)
        {
            throw SubmissionScheduler.Fatal($"The indirect draw arguments offset is not dword aligned: offset=0x{src.Offset:X}.");
        }

        var firstSlot = AllocateScratchSlots(1);
        var scratchOffset = (ulong)firstSlot * SlotBytes;

        var srcBuffer = new VkBuffer(src.Handle);
        var alignment = _device.MinStorageBufferOffsetAlignment;
        var srcBase = src.Offset / alignment * alignment;
        var srcPrefixBytes = src.Offset - srcBase;
        var srcRange = srcPrefixBytes + 16ul;

        EmitPreBarrier(command, srcBuffer, src.Offset, 16ul, scratchOffset, SlotBytes);
        BindAndPushDescriptors(command, srcBuffer, srcBase, srcRange);

        var push = stackalloc uint[(int)SpirvIndirectGuard.PushWordCount];
        push[0] = SpirvIndirectGuard.KindDrawAuto;
        push[1] = checked((uint)(srcPrefixBytes / sizeof(uint)));
        push[2] = checked((uint)(firstSlot * IndirectArgumentGuard.SlotWords));
        push[3] = IndirectArgumentGuard.MaxAutoVertexCount;
        push[4] = IndirectArgumentGuard.MaxInstanceCount;
        push[5] = _drawIndirectFirstInstance ? 1u : 0u;
        push[6] = 0;
        push[7] = 1;
        push[8] = 2;

        _device.Vk.CmdPushConstants(command, _layout, ShaderStageFlags.ComputeBit, 0, SpirvIndirectGuard.PushWordCount * sizeof(uint), push);
        NativeBindingEpoch.Advance();
        _device.Vk.CmdDispatch(command, 1, 1, 1);

        EmitPostBarrier(command, scratchOffset, SlotBytes);
        return new BufferBinding(_scratch!.Handle.Handle, scratchOffset);
    }

    private int AllocateScratchSlots(int count)
    {
        if (count <= 0 || count > ScratchSlotCount)
        {
            throw SubmissionScheduler.Fatal($"Indirect guard scratch reservation is out of range: count={count}.");
        }

        lock (_scratchGate)
        {
            if (_nextScratchSlot + count > ScratchSlotCount)
            {
                _nextScratchSlot = 0;
            }

            var first = _nextScratchSlot;
            _nextScratchSlot += count;
            return first;
        }
    }

    private void BindAndPushDescriptors(CommandBuffer command, VkBuffer srcBuffer, ulong srcBase, ulong srcRange)
    {
        if (srcRange > _device.MaxStorageBufferRange)
        {
            throw SubmissionScheduler.Fatal($"The indirect argument descriptor exceeds the device range limit: range={srcRange}.");
        }

        var scratch = _scratch!;
        ReportRejections();

        _device.Vk.CmdBindPipeline(command, PipelineBindPoint.Compute, _pipeline);
        var infos = stackalloc DescriptorBufferInfo[3];
        infos[0] = new DescriptorBufferInfo(srcBuffer, srcBase, srcRange);
        infos[1] = new DescriptorBufferInfo(scratch.Handle, 0, scratch.Size);
        infos[2] = new DescriptorBufferInfo(_counters!.Handle, 0, _counters.Size);

        var writes = stackalloc WriteDescriptorSet[3];
        for (uint index = 0; index < 3; index++)
        {
            writes[index] = new WriteDescriptorSet
            {
                SType = StructureType.WriteDescriptorSet,
                DstBinding = index,
                DescriptorCount = 1,
                DescriptorType = DescriptorType.StorageBuffer,
                PBufferInfo = infos + index,
            };
        }

        _pushDescriptors.CmdPushDescriptorSet(command, PipelineBindPoint.Compute, _layout, 0, 3, writes);
    }

    // The counts the GPU has written so far (the guard passes of completed submissions; later ones may not show yet).
    internal (uint Dispatches, uint FirstInstanceDraws) ReadRejections()
    {
        var words = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(
            _counters!.ReadMapped(0, SpirvIndirectGuard.CounterWords * sizeof(uint)));
        return (words[(int)SpirvIndirectGuard.CounterDispatches], words[(int)SpirvIndirectGuard.CounterFirstInstanceDraws]);
    }

    // Reports the records the guard ran nothing for since the last report: the first time each count grows, then each
    // time it has at least doubled since the last report.
    private void ReportRejections()
    {
        var (dispatches, firstInstanceDraws) = ReadRejections();
        Report(dispatches, ref _reportedDispatches, ref _dispatchReports,
            "indirect dispatches whose group counts are past the device's group count ran nothing");
        Report(firstInstanceDraws, ref _reportedFirstInstanceDraws, ref _firstInstanceReports,
            "indirect draws that start at a nonzero instance drew nothing (the device lacks drawIndirectFirstInstance)");

        static void Report(uint total, ref uint reported, ref long reports, string what)
        {
            var last = Volatile.Read(ref reported);
            if (total <= last || (last != 0 && total < 2ul * last) || Interlocked.CompareExchange(ref reported, total, last) != last)
            {
                return;
            }

            Interlocked.Increment(ref reports);
            Console.Error.WriteLine($"[GPU][WARN][INDIRECT_GUARD] {total} {what}.");
        }
    }

    // How many reports the guard wrote (tests).
    internal long RejectionReports => Interlocked.Read(ref _dispatchReports) + Interlocked.Read(ref _firstInstanceReports);

    private void EmitPreBarrier(CommandBuffer command, VkBuffer srcBuffer, ulong srcOffset, ulong srcSize, ulong scratchOffset, ulong scratchSize)
    {
        var barriers = stackalloc BufferMemoryBarrier2[2];
        // Producer writes (compute/graphics shader, transfer, or host upload) -> guard compute shader read.
        barriers[0] = new BufferMemoryBarrier2
        {
            SType = StructureType.BufferMemoryBarrier2,
            SrcAccessMask = AccessFlags2.MemoryWriteBit | AccessFlags2.HostWriteBit,
            DstAccessMask = AccessFlags2.ShaderReadBit,
            SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
            DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
            Buffer = srcBuffer,
            Offset = srcOffset,
            Size = srcSize,
        };
        // Previous DrawIndirect read / earlier guard write on recycled scratch slot -> guard compute shader write.
        barriers[1] = new BufferMemoryBarrier2
        {
            SType = StructureType.BufferMemoryBarrier2,
            SrcAccessMask = AccessFlags2.ShaderWriteBit,
            DstAccessMask = AccessFlags2.ShaderWriteBit,
            SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
            DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
            Buffer = _scratch!.Handle,
            Offset = scratchOffset,
            Size = scratchSize,
        };

        VulkanSynchronization.PipelineBarrier(
            _device.Vk,
            command,
            PipelineStageFlags.AllCommandsBit | PipelineStageFlags.HostBit,
            PipelineStageFlags.ComputeShaderBit,
            0,
            0,
            null,
            2,
            barriers,
            0,
            null);
    }

    private void EmitPostBarrier(CommandBuffer command, ulong scratchOffset, ulong scratchSize)
    {
        var barriers = stackalloc BufferMemoryBarrier2[2];
        // Guard compute shader write -> Vulkan indirect command processor read.
        barriers[0] = new BufferMemoryBarrier2
        {
            SType = StructureType.BufferMemoryBarrier2,
            SrcAccessMask = AccessFlags2.ShaderWriteBit,
            DstAccessMask = AccessFlags2.IndirectCommandReadBit,
            SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
            DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
            Buffer = _scratch!.Handle,
            Offset = scratchOffset,
            Size = scratchSize,
        };
        // Guard counter adds -> host reads once the submission completes.
        barriers[1] = new BufferMemoryBarrier2
        {
            SType = StructureType.BufferMemoryBarrier2,
            SrcAccessMask = AccessFlags2.ShaderWriteBit,
            DstAccessMask = AccessFlags2.HostReadBit,
            SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
            DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
            Buffer = _counters!.Handle,
            Offset = 0,
            Size = _counters.Size,
        };

        VulkanSynchronization.PipelineBarrier(
            _device.Vk,
            command,
            PipelineStageFlags.ComputeShaderBit,
            PipelineStageFlags.DrawIndirectBit | PipelineStageFlags.HostBit,
            0,
            0,
            null,
            2,
            barriers,
            0,
            null);
    }

    private static void Check(Result result)
    {
        if (result != Result.Success)
        {
            throw SubmissionScheduler.Fatal($"The indirect argument guard resource could not be created: result={result}.");
        }
    }

    public void Dispose()
    {
        _scratch?.Dispose();
        _scratch = null;
        _counters?.Dispose();
        _counters = null;
        if (_pipeline.Handle != 0) _device.Vk.DestroyPipeline(_device.Device, _pipeline, null);
        if (_layout.Handle != 0) _device.Vk.DestroyPipelineLayout(_device.Device, _layout, null);
        if (_setLayout.Handle != 0) _device.Vk.DestroyDescriptorSetLayout(_device.Device, _setLayout, null);
        _pipeline = default;
        _layout = default;
        _setLayout = default;
    }
}
