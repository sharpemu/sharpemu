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
    // One batch pass guards up to this many draw records, whose words the host writes before the submission.
    public const int BatchRecords = 64;
    public const ulong BatchWordBytes = (SpirvIndirectGuard.BatchHeaderWords + BatchRecords * SpirvIndirectGuard.PushWordCount) * sizeof(uint);

    private readonly GpuDeviceInfo _device;
    private readonly KhrPushDescriptor _pushDescriptors;
    // The device was created with drawIndirectFirstInstance: an indirect draw may start at a nonzero instance.
    private readonly bool _drawIndirectFirstInstance;
    private readonly object _scratchGate = new();
    private DescriptorSetLayout _setLayout;
    private PipelineLayout _layout;
    private Pipeline _pipeline;
    private Pipeline _batchPipeline;
    private GpuBuffer? _scratch;
    private int _nextScratchSlot;

    public IndirectGuardPipeline(GpuDeviceInfo device, SubmissionScheduler scheduler, KhrPushDescriptor pushDescriptors,
        bool drawIndirectFirstInstance)
    {
        _device = device;
        _pushDescriptors = pushDescriptors;
        _drawIndirectFirstInstance = drawIndirectFirstInstance;
        try
        {
            // Binding 2 (the records of a batch) is read only by the batch pipeline.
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

            _pipeline = CreatePipeline(SpirvIndirectGuard.Create());
            _batchPipeline = CreatePipeline(SpirvIndirectGuard.Create(batch: true));

            _scratch = new GpuBuffer(device, scheduler, GpuBufferUsage.DeviceLocal, 0, GpuBuffer.AllFlags, ScratchBufferBytes);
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
    }

    private Pipeline CreatePipeline(byte[] spirv)
    {
        ShaderModule module;
        fixed (byte* code = spirv)
        {
            var moduleInfo = new ShaderModuleCreateInfo
            {
                SType = StructureType.ShaderModuleCreateInfo,
                CodeSize = (nuint)spirv.Length,
                PCode = (uint*)code,
            };
            Check(_device.Vk.CreateShaderModule(_device.Device, &moduleInfo, null, out module));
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
            var result = _device.Vk.CreateComputePipelines(_device.Device, default, 1, &pipelineInfo, null, out var pipeline);
            _device.Vk.DestroyShaderModule(_device.Device, module, null);
            Check(result);
            return pipeline;
        }
    }

    public BufferBinding RecordDispatch(
        CommandBuffer command, BufferBinding src, ReadOnlySpan<int> physicalAxisOfLogical, bool argumentsOrdered = false)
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

        var firstSlot = AllocateScratchSlots(1);
        var scratchOffset = (ulong)firstSlot * SlotBytes;

        var srcBuffer = new VkBuffer(src.Handle);
        var alignment = _device.MinStorageBufferOffsetAlignment;
        var srcBase = src.Offset / alignment * alignment;
        var srcPrefixBytes = src.Offset - srcBase;
        var srcRange = srcPrefixBytes + 12ul;

        if (!argumentsOrdered)
        {
            EmitPreBarrier(command, srcBuffer, src.Offset, 12ul, scratchOffset, SlotBytes);
        }

        BindAndPushDescriptors(command, srcBuffer, srcBase, srcRange);

        var push = stackalloc uint[(int)SpirvIndirectGuard.PushWordCount];
        WriteDispatchRecord(new Span<uint>(push, (int)SpirvIndirectGuard.PushWordCount), checked((uint)(srcPrefixBytes / sizeof(uint))), firstSlot,
            physicalAxisOfLogical);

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
        var words = new Span<uint>(push, (int)SpirvIndirectGuard.PushWordCount);
        NativeBindingEpoch.Advance();
        for (var index = 0; index < count; index++)
        {
            var entryOffset = offsets.IsEmpty ? 0u : offsets[index];
            WriteDrawRecord(words, indexed: true, checked((uint)((srcPrefixBytes + entryOffset) / sizeof(uint))), firstSlot + index, boundIndexRange);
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
        WriteDrawRecord(new Span<uint>(push, (int)SpirvIndirectGuard.PushWordCount), indexed: false,
            checked((uint)(srcPrefixBytes / sizeof(uint))), firstSlot, 0);

        _device.Vk.CmdPushConstants(command, _layout, ShaderStageFlags.ComputeBit, 0, SpirvIndirectGuard.PushWordCount * sizeof(uint), push);
        NativeBindingEpoch.Advance();
        _device.Vk.CmdDispatch(command, 1, 1, 1);

        EmitPostBarrier(command, scratchOffset, SlotBytes);
        return new BufferBinding(_scratch!.Handle.Handle, scratchOffset);
    }

    // One pass for the draw records of a rendering scope, behind the same two barriers as a single pass. The host writes
    // the record count and their words (WriteDrawRecord) at `words` before the submission; every record reads src inside
    // [src.Offset, src.Offset + srcRange). Returns the first slot: record i writes slot first + i.
    public int RecordDrawBatch(CommandBuffer command, BufferBinding src, ulong srcRange, BufferBinding words) =>
        RecordBatch(command, src, srcRange, words, PipelineStageFlags.DrawIndirectBit);

    public int RecordDispatchBatch(CommandBuffer command, BufferBinding src, ulong srcRange, BufferBinding words) =>
        RecordBatch(command, src, srcRange, words, PipelineStageFlags.DrawIndirectBit | PipelineStageFlags.ComputeShaderBit);

    private int RecordBatch(CommandBuffer command, BufferBinding src, ulong srcRange, BufferBinding words, PipelineStageFlags orderedStages)
    {
        var firstSlot = AllocateScratchSlots(BatchRecords);
        var scratchOffset = (ulong)firstSlot * SlotBytes;
        const ulong scratchBytes = BatchRecords * SlotBytes;
        var srcBuffer = new VkBuffer(src.Handle);
        EmitPreBarrier(command, srcBuffer, src.Offset, srcRange, scratchOffset, scratchBytes);
        BindAndPushDescriptors(command, srcBuffer, src.Offset, srcRange, words);
        NativeBindingEpoch.Advance();
        _device.Vk.CmdDispatch(command, BatchRecords, 1, 1);
        EmitPostBarrier(command, scratchOffset, scratchBytes, orderedStages);
        return firstSlot;
    }

    // The words of one draw record: the push constants of a single pass or a batch job; srcWord counts from the source's
    // descriptor base.
    public void WriteDrawRecord(Span<uint> words, bool indexed, uint srcWord, int slot, uint boundIndexRange)
    {
        words[0] = indexed ? SpirvIndirectGuard.KindDrawIndexed : SpirvIndirectGuard.KindDrawAuto;
        words[1] = srcWord;
        words[2] = checked((uint)(slot * IndirectArgumentGuard.SlotWords));
        words[3] = indexed ? boundIndexRange : IndirectArgumentGuard.MaxAutoVertexCount;
        words[4] = IndirectArgumentGuard.MaxInstanceCount;
        words[5] = _drawIndirectFirstInstance ? 1u : 0u;
        words[6] = 0;
        words[7] = 1;
        words[8] = 2;
    }

    public void WriteDispatchRecord(Span<uint> words, uint srcWord, int slot, ReadOnlySpan<int> physicalAxisOfLogical)
    {
        var max = _device.MaxComputeWorkGroupCount;
        ReadOnlySpan<uint> physicalLimits = [max.X, max.Y, max.Z];
        words[0] = SpirvIndirectGuard.KindDispatch;
        words[1] = srcWord;
        words[2] = checked((uint)(slot * IndirectArgumentGuard.SlotWords));
        for (var axis = 0; axis < 3; axis++)
        {
            words[3 + axis] = physicalLimits[physicalAxisOfLogical[axis]];
            words[6 + axis] = (uint)physicalAxisOfLogical[axis];
        }
    }

    public BufferBinding ScratchSlot(int slot) => new(_scratch!.Handle.Handle, (ulong)slot * SlotBytes);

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

    private void BindAndPushDescriptors(CommandBuffer command, VkBuffer srcBuffer, ulong srcBase, ulong srcRange,
        BufferBinding? batchWords = null)
    {
        if (srcRange > _device.MaxStorageBufferRange)
        {
            throw SubmissionScheduler.Fatal($"The indirect argument descriptor exceeds the device range limit: range={srcRange}.");
        }

        var scratch = _scratch!;

        _device.Vk.CmdBindPipeline(command, PipelineBindPoint.Compute, batchWords is null ? _pipeline : _batchPipeline);
        var infos = stackalloc DescriptorBufferInfo[3];
        infos[0] = new DescriptorBufferInfo(srcBuffer, srcBase, srcRange);
        infos[1] = new DescriptorBufferInfo(scratch.Handle, 0, scratch.Size);
        var count = 2u;
        if (batchWords is { } batch)
        {
            infos[count++] = new DescriptorBufferInfo(new VkBuffer(batch.Handle), batch.Offset, BatchWordBytes);
        }

        var writes = stackalloc WriteDescriptorSet[3];
        for (uint index = 0; index < count; index++)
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

        _pushDescriptors.CmdPushDescriptorSet(command, PipelineBindPoint.Compute, _layout, 0, count, writes);
    }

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

    private void EmitPostBarrier(CommandBuffer command, ulong scratchOffset, ulong scratchSize,
        PipelineStageFlags orderedStages = PipelineStageFlags.DrawIndirectBit)
    {
        // Guard compute shader write -> Vulkan indirect command processor read.
        var barrier = new BufferMemoryBarrier2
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
        VulkanSynchronization.PipelineBarrier(
            _device.Vk,
            command,
            PipelineStageFlags.ComputeShaderBit,
            orderedStages,
            0,
            0,
            null,
            1,
            &barrier,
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
        if (_pipeline.Handle != 0) _device.Vk.DestroyPipeline(_device.Device, _pipeline, null);
        if (_batchPipeline.Handle != 0) _device.Vk.DestroyPipeline(_device.Device, _batchPipeline, null);
        if (_layout.Handle != 0) _device.Vk.DestroyPipelineLayout(_device.Device, _layout, null);
        if (_setLayout.Handle != 0) _device.Vk.DestroyDescriptorSetLayout(_device.Device, _setLayout, null);
        _pipeline = default;
        _batchPipeline = default;
        _layout = default;
        _setLayout = default;
    }
}
