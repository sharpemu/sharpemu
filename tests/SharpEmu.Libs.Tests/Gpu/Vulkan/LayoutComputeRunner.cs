// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.InteropServices;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Gpu.Vulkan;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Vulkan;
using Silk.NET.Vulkan;
using VkBuffer = Silk.NET.Vulkan.Buffer;

namespace SharpEmu.Libs.Tests.Gpu.Vulkan;

// Runs one compute module compiled through a compile request: the descriptor set follows
// the request's binding layout and push data carries the user-data registers.
internal sealed unsafe class LayoutComputeRunner : IDisposable
{
    private readonly ImageTestHarness _harness;
    private readonly ShaderCompileRequest _request;
    private readonly DescriptorSetLayout _setLayout;
    private readonly PipelineLayout _pipelineLayout;
    private readonly DescriptorPool _pool;
    private readonly Pipeline _pipeline;
    private readonly List<GpuBuffer> _buffers = [];
    private readonly List<Sampler> _samplers = [];
    private bool IsMesh => _request.Stage == ShaderStage.Mesh;
    private ShaderStageFlags StageFlags => IsMesh ? ShaderStageFlags.MeshBitExt : ShaderStageFlags.ComputeBit;
    private PipelineStageFlags PipelineStages => IsMesh ? PipelineStageFlags.MeshShaderBitExt : PipelineStageFlags.ComputeShaderBit;

    public LayoutComputeRunner(ImageTestHarness harness, ShaderCompileRequest request, byte[] spirv,
        Func<ShaderModule, PipelineLayout, uint, Pipeline>? createCompute = null)
    {
        _harness = harness;
        _request = request;
        var vk = harness.Vk;
        var device = harness.Device.Device;
        var descriptors = request.Bindings.Descriptors;
        var bindings = stackalloc DescriptorSetLayoutBinding[Math.Max(descriptors.Count, 1)];
        for (var index = 0; index < descriptors.Count; index++)
        {
            var descriptor = descriptors[index];
            bindings[index] = new DescriptorSetLayoutBinding(
                BindingLayout.NativeBindingIndex(request.Stage, descriptor.Kind),
                DescriptorWriter.DescriptorType(descriptor),
                (uint)Math.Max(descriptor.Resources.Count, 1),
                StageFlags);
        }

        var layoutInfo = new DescriptorSetLayoutCreateInfo
        {
            SType = StructureType.DescriptorSetLayoutCreateInfo,
            BindingCount = (uint)descriptors.Count,
            PBindings = bindings,
        };
        Require(vk.CreateDescriptorSetLayout(device, &layoutInfo, null, out _setLayout), "vkCreateDescriptorSetLayout");
        var push = new PushConstantRange(StageFlags, 0, PushData.ByteSize);
        fixed (DescriptorSetLayout* layout = &_setLayout)
        {
            var pipelineLayoutInfo = new PipelineLayoutCreateInfo
            {
                SType = StructureType.PipelineLayoutCreateInfo,
                SetLayoutCount = 1,
                PSetLayouts = layout,
                PushConstantRangeCount = request.Bindings.UsesPushData ? 1u : 0u,
                PPushConstantRanges = &push,
            };
            Require(vk.CreatePipelineLayout(device, &pipelineLayoutInfo, null, out _pipelineLayout), "vkCreatePipelineLayout");
        }

        var sizes = stackalloc DescriptorPoolSize[5];
        sizes[0] = new DescriptorPoolSize(DescriptorType.StorageBuffer, 256);
        sizes[1] = new DescriptorPoolSize(DescriptorType.SampledImage, 128);
        sizes[2] = new DescriptorPoolSize(DescriptorType.StorageImage, 64);
        sizes[3] = new DescriptorPoolSize(DescriptorType.Sampler, 64);
        sizes[4] = new DescriptorPoolSize(DescriptorType.UniformBuffer, 128);
        var poolInfo = new DescriptorPoolCreateInfo { SType = StructureType.DescriptorPoolCreateInfo, MaxSets = 64, PoolSizeCount = 5, PPoolSizes = sizes };
        Require(vk.CreateDescriptorPool(device, &poolInfo, null, out _pool), "vkCreateDescriptorPool");

        ShaderModule module;
        fixed (byte* code = spirv)
        {
            var moduleInfo = new ShaderModuleCreateInfo { SType = StructureType.ShaderModuleCreateInfo, CodeSize = (nuint)spirv.Length, PCode = (uint*)code };
            Require(vk.CreateShaderModule(device, &moduleInfo, null, out module), "vkCreateShaderModule");
        }

        var entry = (byte*)Marshal.StringToHGlobalAnsi("main");
        try
        {
            var requiredSubgroupSize = new PipelineShaderStageRequiredSubgroupSizeCreateInfo
            {
                SType = StructureType.PipelineShaderStageRequiredSubgroupSizeCreateInfo,
                RequiredSubgroupSize = 32,
            };
            // As the presenter does (ComputeRequiredSubgroupSize): a guest wave32 maps to one 32-lane host
            // subgroup (NativeWave32Lowering), so its pipeline is pinned to 32 lanes whatever the request asks
            // of a wave64; a driver left to choose runs compute in 64-lane subgroups on RDNA.
            var pinSubgroup32 = !IsMesh && (request.WaveSize == 32 || request.HostComputeSubgroup32) &&
                harness.Vulkan.CanRequireComputeSubgroup32;
            var stage = new PipelineShaderStageCreateInfo
            {
                SType = StructureType.PipelineShaderStageCreateInfo,
                PNext = pinSubgroup32 ? &requiredSubgroupSize : null,
                Stage = StageFlags,
                Module = module,
                PName = entry,
                Flags = IsMesh ? PipelineShaderStageCreateFlags.RequireFullSubgroupsBit : 0,
            };
            if (IsMesh)
            {
                var rasterization = new PipelineRasterizationStateCreateInfo
                {
                    SType = StructureType.PipelineRasterizationStateCreateInfo,
                    RasterizerDiscardEnable = true,
                    LineWidth = 1,
                };
                var rendering = new PipelineRenderingCreateInfo { SType = StructureType.PipelineRenderingCreateInfo };
                var graphics = new GraphicsPipelineCreateInfo
                {
                    SType = StructureType.GraphicsPipelineCreateInfo, PNext = &rendering,
                    StageCount = 1, PStages = &stage, Layout = _pipelineLayout,
                    PRasterizationState = &rasterization,
                };
                Require(vk.CreateGraphicsPipelines(device, default, 1, &graphics, null, out _pipeline), "vkCreateGraphicsPipelines");
            }
            else if (createCompute is not null)
            {
                _pipeline = createCompute(module, _pipelineLayout, pinSubgroup32 ? 32u : 0u);
            }
            else
            {
                var info = new ComputePipelineCreateInfo
                {
                    SType = StructureType.ComputePipelineCreateInfo,
                    // As the presenter does: a program whose LDS is in device memory may run in chunks at a group base.
                    Flags = request.Bindings.Find(DescriptorBindingKind.LocalDataShareSpill) is not null
                        ? PipelineCreateFlags.CreateDispatchBaseBit : 0,
                    Stage = stage,
                    Layout = _pipelineLayout,
                };
                Require(vk.CreateComputePipelines(device, default, 1, &info, null, out _pipeline), "vkCreateComputePipelines");
            }
        }
        finally
        {
            Marshal.FreeHGlobal((nint)entry);
            vk.DestroyShaderModule(device, module, null);
        }
    }

    private static void Require(Result result, string operation)
    {
        if (result != Result.Success)
        {
            throw new InvalidOperationException($"{operation} failed with {result}");
        }
    }

    // A host-visible storage buffer with a device address, kept until the runner is disposed.
    public GpuBuffer CreateBuffer(ReadOnlySpan<byte> data, ulong minimumSize = 4)
    {
        var size = Math.Max((ulong)data.Length, minimumSize);
        size = Math.Max((size + 3) & ~3UL, 4);
        var buffer = new GpuBuffer(
            _harness.Device,
            _harness.Scheduler,
            GpuBufferUsage.Upload,
            0,
            GpuBuffer.AllFlags | BufferUsageFlags.ShaderDeviceAddressBit,
            size);
        buffer.Mapped.Clear();
        buffer.Write(0, data);
        _buffers.Add(buffer);
        return buffer;
    }

    public GpuBuffer CreateBuffer(ulong size) => CreateBuffer([], size);

    // A clamp-to-edge sampler with one filter for both directions, kept until the runner is disposed.
    public Sampler CreateSampler(Filter filter, SamplerAddressMode addressMode = SamplerAddressMode.ClampToEdge, float maxLod = 1,
        CompareOp? compare = null)
    {
        var info = new SamplerCreateInfo
        {
            SType = StructureType.SamplerCreateInfo,
            MagFilter = filter,
            MinFilter = filter,
            MipmapMode = SamplerMipmapMode.Nearest,
            AddressModeU = addressMode,
            AddressModeV = addressMode,
            AddressModeW = addressMode,
            MaxLod = maxLod,
            CompareEnable = compare.HasValue,
            CompareOp = compare ?? CompareOp.Never,
        };
        Require(_harness.Vk.CreateSampler(_harness.Device.Device, &info, null, out var sampler), "vkCreateSampler");
        _samplers.Add(sampler);
        return sampler;
    }

    // The page table entries for guest pages that map onto a buffer's device address.
    public GpuBuffer CreatePageTable(ulong entryCount, IEnumerable<(ulong GuestAddress, GpuBuffer Buffer, ulong BufferOffset)> pages)
    {
        var table = new ulong[entryCount];
        foreach (var (guestAddress, buffer, bufferOffset) in pages)
        {
            table[guestAddress >> Gen5SpirvTranslator.DeviceAddressPageBits] = buffer.DeviceAddress + bufferOffset;
        }

        return CreateBuffer(MemoryMarshal.AsBytes<ulong>(table), (ulong)table.Length * sizeof(ulong));
    }

    // Records one dispatch: user data from the register file, buffers per binding kind, and
    // image views or samplers per image or sampler kind.
    public void Dispatch(
        uint[] scalarRegisters,
        IReadOnlyDictionary<DescriptorBindingKind, GpuBuffer[]> boundBuffers,
        uint groupsX,
        uint groupsY = 1,
        uint groupsZ = 1,
        uint[]? flattenedTable = null,
        IReadOnlyDictionary<DescriptorBindingKind, DescriptorImageInfo[]>? boundImages = null,
        ulong shaderBase = 0,
        uint[]? dispatchThreadLimits = null,
        uint[]? meshDrawParameters = null,
        ulong[]? bufferRanges = null,
        uint[]? memoryOffsets = null,
        ulong[]? callArguments = null,
        ulong[]? callTargets = null,
        uint[]? bufferStrides = null,
        IReadOnlyList<uint[]>? imageDescriptors = null,
        uint[]? tessellationData = null, IReadOnlyList<uint[]>? samplerDescriptors = null, IReadOnlyList<uint[]>? bufferDescriptors = null,
        IReadOnlyList<LocalDataShareSpill.Chunk>? chunks = null)
    {
        var vk = _harness.Vk;
        var device = _harness.Device.Device;
        var layout = _request.Bindings;
        var shaderData = new uint[layout.ShaderDataDwordCount];
        layout.WriteBufferFormats(shaderData, _request.Resources.Info.Buffers, bufferDescriptors ?? []);
        if (layout.UsesBufferLengths && boundBuffers.TryGetValue(DescriptorBindingKind.Buffers, out var bounded))
            for (var index = 0; index < bounded.Length; index++)
                shaderData[layout.BufferLengthsDword + (uint)index] = checked((uint)(
                    (bufferRanges is not null && index < bufferRanges.Length ? bufferRanges[index] : bounded[index].Size) / sizeof(uint)));
        if (layout.UsesTessellationData)
        {
            if (tessellationData is not { Length: (int)Gen5TessellationData.DwordCount })
            {
                throw new InvalidOperationException("The tessellation kernel requires its runtime data.");
            }

            tessellationData.CopyTo(shaderData, (int)layout.TessellationDataDword);
        }
        for (var index = 0; index < layout.UserDataRegisters.Count; index++)
        {
            var register = layout.UserDataRegisters[index];
            shaderData[index] = register < scalarRegisters.Length ? scalarRegisters[register] : 0;
        }

        if (layout.UsesShaderBase)
        {
            shaderData[layout.ShaderBaseDword] = (uint)shaderBase;
            shaderData[layout.ShaderBaseDword + 1] = (uint)(shaderBase >> 32);
        }

        if (memoryOffsets is not null)
        {
            for (var index = 0; index < memoryOffsets.Length; index++)
                shaderData[layout.MemoryOffsetDword + (uint)index / 4] |= (memoryOffsets[index] & 0xFF) << (index % 4 * 8);
        }

        // The V# stride of each buffer binding, as BindBuffers writes it, for indexed buffer accesses.
        if (layout.BufferStrideCount != 0)
        {
            if (bufferStrides?.Length != layout.BufferStrideCount) throw new InvalidOperationException("The dispatch requires its buffer strides.");
            for (var index = 0; index < bufferStrides.Length; index++)
                shaderData[layout.BufferStridesDword + (uint)index / 2] |= (bufferStrides[index] & 0x3FFF) << (index % 2 * 16);
        }

        // Each written image's store channel map, as BindBuffers writes it from the bound T#s.
        if (imageDescriptors is not null)
        {
            RuntimeImageSwizzle.WriteStoreMaps(shaderData, layout, _request.Resources.Info.Images, imageDescriptors);
            if (samplerDescriptors != null)
                RuntimeDepthCompare.Write(shaderData, layout, _request.Resources.Info.Images, imageDescriptors, samplerDescriptors);
        }

        if (layout.UsesDispatchThreadLimits)
        {
            if (dispatchThreadLimits is not { Length: 3 }) throw new InvalidOperationException("The dispatch requires three thread limits.");
            dispatchThreadLimits.CopyTo(shaderData, (int)layout.DispatchThreadLimitsDword);
        }
        if (layout.UsesMeshDrawParameters)
        {
            if (meshDrawParameters is not { Length: >= 6 }) throw new InvalidOperationException("The mesh draw requires its parameters.");
            meshDrawParameters.CopyTo(shaderData, (int)layout.MeshDrawParametersDword);
        }
        if (layout.CallArgumentCount != 0)
        {
            if (callArguments?.Length != layout.CallArgumentCount) throw new InvalidOperationException("The dispatch requires its call arguments.");
            for (var index = 0; index < callArguments.Length; index++)
            {
                shaderData[layout.CallArgumentsDword + index * 2] = (uint)callArguments[index];
                shaderData[layout.CallArgumentsDword + index * 2 + 1] = (uint)(callArguments[index] >> 32);
            }
        }
        if (layout.CallTargetCount != 0)
        {
            if (callTargets?.Length != layout.CallTargetCount) throw new InvalidOperationException("The dispatch requires its call targets.");
            for (var index = 0; index < callTargets.Length; index++)
            {
                shaderData[layout.CallTargetsDword + index * 2] = (uint)callTargets[index];
                shaderData[layout.CallTargetsDword + index * 2 + 1] = (uint)(callTargets[index] >> 32);
            }
        }

        if (layout.UsesTableBlock)
        {
            var bound = boundBuffers.TryGetValue(DescriptorBindingKind.Buffers, out var tableBuffers) ? tableBuffers : [];
            var table = flattenedTable ?? [];
            var block = new uint[layout.TableFlattenedDword + table.Length];
            BindingLayout.WriteTableHeader(block, (uint)table.Length);
            for (var index = 0; index < layout.BufferCount; index++)
            {
                var buffer = index < bound.Length ? bound[index] : CreateBuffer(16);
                var record = (int)(BindingLayout.TableBlockHeaderDwords + (uint)index * BindingLayout.TableBufferDwords);
                var range = bufferRanges is not null && index < bufferRanges.Length ? bufferRanges[index] : buffer.Size;
                block[record] = (uint)buffer.DeviceAddress;
                block[record + 1] = (uint)(buffer.DeviceAddress >> 32);
                block[record + 2] = (uint)(range >> 2);
                block[record + 3] = memoryOffsets is not null && index < memoryOffsets.Length ? memoryOffsets[index] & 0xFF : 0;
            }

            table.CopyTo(block, (int)layout.TableFlattenedDword);
            var blockAddress = CreateBuffer(MemoryMarshal.AsBytes<uint>(block)).DeviceAddress;
            shaderData[layout.TableBlockDword] = (uint)blockAddress;
            shaderData[layout.TableBlockDword + 1] = (uint)(blockAddress >> 32);
        }
        else if (layout.UsesTableAddress)
        {
            var address = CreateBuffer(MemoryMarshal.AsBytes<uint>(flattenedTable!)).DeviceAddress;
            shaderData[layout.TableAddressDword] = (uint)address;
            shaderData[layout.TableAddressDword + 1] = (uint)(address >> 32);
            shaderData[layout.TableAddressDword + 2] = (uint)flattenedTable!.Length;
        }

        var setLayout = _setLayout;
        var allocateInfo = new DescriptorSetAllocateInfo { SType = StructureType.DescriptorSetAllocateInfo, DescriptorPool = _pool, DescriptorSetCount = 1, PSetLayouts = &setLayout };
        Require(vk.AllocateDescriptorSets(device, &allocateInfo, out var set), "vkAllocateDescriptorSets");

        var infos = new List<DescriptorBufferInfo>();
        var imageInfos = new List<DescriptorImageInfo>();
        var writes = new List<(uint Binding, DescriptorType Type, int First, int Count)>();
        foreach (var descriptor in layout.Descriptors)
        {
            var count = Math.Max(descriptor.Resources.Count, 1);
            var type = DescriptorWriter.DescriptorType(descriptor);
            var binding = BindingLayout.NativeBindingIndex(_request.Stage, descriptor.Kind);
            if (type is not (DescriptorType.StorageBuffer or DescriptorType.UniformBuffer))
            {
                if (boundImages is null || !boundImages.TryGetValue(descriptor.Kind, out var images) || images.Length != count)
                {
                    throw new InvalidOperationException($"binding {descriptor.Kind} needs {count} image or sampler entries");
                }

                writes.Add((binding, type, imageInfos.Count, count));
                imageInfos.AddRange(images);
                continue;
            }

            GpuBuffer[] buffers;
            if (descriptor.Kind == DescriptorBindingKind.FlattenedResourceTable && !boundBuffers.ContainsKey(descriptor.Kind))
            {
                buffers = [CreateBuffer(MemoryMarshal.AsBytes<uint>(flattenedTable ?? new uint[1]))];
            }
            else if (descriptor.Kind == DescriptorBindingKind.ShaderData && !boundBuffers.ContainsKey(descriptor.Kind))
            {
                buffers = [CreateBuffer(MemoryMarshal.AsBytes<uint>(shaderData))];
            }
            else if (descriptor.Kind == DescriptorBindingKind.DeviceAddressFallback && !boundBuffers.ContainsKey(descriptor.Kind))
            {
                var pages = new byte[2 * DeviceAddressPaging.PageSize];
                pages.AsSpan((int)DeviceAddressPaging.PageSize).Fill(0xFF);
                ulong[] fallback = [CreateBuffer(pages).DeviceAddress, 0];
                buffers = [CreateBuffer(MemoryMarshal.AsBytes<ulong>(fallback))];
            }
            else if (!boundBuffers.TryGetValue(descriptor.Kind, out buffers!))
            {
                buffers = [CreateBuffer(16)];
            }

            if (buffers.Length != count)
            {
                throw new InvalidOperationException($"binding {descriptor.Kind} needs {count} buffers, got {buffers.Length}");
            }

            writes.Add((binding, type, infos.Count, count));
            var first = infos.Count;
            foreach (var buffer in buffers)
            {
                var range = descriptor.Kind == DescriptorBindingKind.Buffers && bufferRanges is not null && infos.Count - first < bufferRanges.Length
                    ? bufferRanges[infos.Count - first] : buffer.Size;
                infos.Add(new DescriptorBufferInfo(buffer.Handle, 0, range));
            }
        }

        var infoArray = infos.ToArray();
        var imageInfoArray = imageInfos.ToArray();
        var writeArray = new WriteDescriptorSet[writes.Count];
        fixed (DescriptorBufferInfo* infoPointer = infoArray)
        fixed (DescriptorImageInfo* imageInfoPointer = imageInfoArray)
        {
            for (var index = 0; index < writes.Count; index++)
            {
                var (binding, type, first, count) = writes[index];
                writeArray[index] = new WriteDescriptorSet
                {
                    SType = StructureType.WriteDescriptorSet,
                    DstSet = set,
                    DstBinding = binding,
                    DescriptorCount = (uint)count,
                    DescriptorType = type,
                    PBufferInfo = type is DescriptorType.StorageBuffer or DescriptorType.UniformBuffer ? infoPointer + first : null,
                    PImageInfo = type is DescriptorType.StorageBuffer or DescriptorType.UniformBuffer ? null : imageInfoPointer + first,
                };
            }

            fixed (WriteDescriptorSet* writePointer = writeArray)
            {
                vk.UpdateDescriptorSets(device, (uint)writeArray.Length, writePointer, 0, null);
            }
        }

        var pushData = new uint[PushData.DwordCount];
        if (layout.UsesPushData)
        {
            shaderData.CopyTo(pushData, (int)layout.PushDataStartDword);
        }

        var command = new CommandBuffer(_harness.Scheduler.Current.Handle);
        var barrier = new MemoryBarrier2
        {
            SType = StructureType.MemoryBarrier2,
            SrcAccessMask = AccessFlags2.HostWriteBit | AccessFlags2.MemoryWriteBit,
            DstAccessMask = AccessFlags2.ShaderReadBit | AccessFlags2.ShaderWriteBit,
        };
        VulkanSynchronization.PipelineBarrier(vk, command, PipelineStageFlags.AllCommandsBit | PipelineStageFlags.HostBit, PipelineStages, 0, 1, &barrier, 0, null, 0, null);
        var bindPoint = IsMesh ? PipelineBindPoint.Graphics : PipelineBindPoint.Compute;
        vk.CmdBindPipeline(command, bindPoint, _pipeline);
        vk.CmdBindDescriptorSets(command, bindPoint, _pipelineLayout, 0, 1, &set, 0, null);
        if (layout.UsesPushData)
        {
            fixed (uint* pointer = pushData)
            {
                vk.CmdPushConstants(command, _pipelineLayout, StageFlags, 0, PushData.ByteSize, pointer);
            }
        }

        if (IsMesh)
        {
            var rendering = new RenderingInfo
            {
                SType = StructureType.RenderingInfo,
                RenderArea = new Rect2D(new Offset2D(0, 0), new Extent2D(1, 1)),
                LayerCount = 1,
            };
            vk.CmdBeginRendering(command, &rendering);
            var drawMesh = (delegate* unmanaged<CommandBuffer, uint, uint, uint, void>)
                vk.GetDeviceProcAddr(device, "vkCmdDrawMeshTasksEXT").Handle;
            if (drawMesh is null)
                throw new InvalidOperationException("The mesh extension is unavailable.");
            drawMesh(command, groupsX, groupsY, groupsZ);
            vk.CmdEndRendering(command);
        }
        else if (chunks is not null)
        {
            // As RenderRecorder.DispatchLocalDataShareSpill: each chunk after the first waits for the one before.
            for (var index = 0; index < chunks.Count; index++)
            {
                if (index != 0)
                {
                    var between = new MemoryBarrier2
                    {
                        SType = StructureType.MemoryBarrier2,
                        SrcAccessMask = AccessFlags2.ShaderReadBit | AccessFlags2.ShaderWriteBit,
                        DstAccessMask = AccessFlags2.ShaderReadBit | AccessFlags2.ShaderWriteBit,
                    };
                    VulkanSynchronization.PipelineBarrier(vk, command, PipelineStages, PipelineStages, 0, 1, &between, 0, null, 0, null);
                }

                var chunk = chunks[index];
                vk.CmdDispatchBase(command, chunk.BaseX, chunk.BaseY, chunk.BaseZ, chunk.GroupsX, chunk.GroupsY, chunk.GroupsZ);
            }
        }
        else vk.CmdDispatch(command, groupsX, groupsY, groupsZ);
        var after = new MemoryBarrier2
        {
            SType = StructureType.MemoryBarrier2,
            SrcAccessMask = AccessFlags2.ShaderWriteBit,
            DstAccessMask = AccessFlags2.TransferReadBit | AccessFlags2.MemoryReadBit | AccessFlags2.HostReadBit,
        };
        VulkanSynchronization.PipelineBarrier(vk, command, PipelineStages, PipelineStageFlags.AllCommandsBit | PipelineStageFlags.HostBit, 0, 1, &after, 0, null, 0, null);
    }

    public byte[] ReadBack(GpuBuffer buffer, ulong offset, ulong size) => _harness.ReadBack(buffer.Handle, offset, size);

    public void Dispose()
    {
        var vk = _harness.Vk;
        var device = _harness.Device.Device;
        _harness.Run(() =>
        {
            _harness.Scheduler.Finish();
            foreach (var buffer in _buffers)
            {
                buffer.Dispose();
            }
        });
        foreach (var sampler in _samplers)
        {
            vk.DestroySampler(device, sampler, null);
        }

        vk.DestroyPipeline(device, _pipeline, null);
        vk.DestroyDescriptorPool(device, _pool, null);
        vk.DestroyPipelineLayout(device, _pipelineLayout, null);
        vk.DestroyDescriptorSetLayout(device, _setLayout, null);
    }
}
