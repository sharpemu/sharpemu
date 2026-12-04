// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.ShaderCompiler.Resources;
using Silk.NET.Vulkan;

namespace SharpEmu.Libs.Gpu.Pipelines;

internal static class ShaderDescriptorLimits
{
    // Compute owns its set. A larger layout can use an allocated set instead of push descriptors,
    // but must fit one pool as well as the per-stage and per-set device limits.
    public static StableImageDescriptorLimits ComputeImageLimits(PhysicalDeviceLimits limits)
    {
        var pool = DescriptorHeap.PoolCapacity;
        return new(
            Math.Min(Math.Min(limits.MaxPerStageDescriptorSampledImages, limits.MaxDescriptorSetSampledImages), pool.SampledImages),
            Math.Min(Math.Min(limits.MaxPerStageDescriptorStorageImages, limits.MaxDescriptorSetStorageImages), pool.StorageImages),
            Math.Min(Math.Min(limits.MaxPerStageDescriptorSamplers, limits.MaxDescriptorSetSamplers), pool.Samplers),
            Math.Min(Math.Min(limits.MaxPerStageDescriptorStorageBuffers, limits.MaxDescriptorSetStorageBuffers), pool.StorageBuffers),
            limits.MaxPerStageResources);
    }

    // Set 1 is a pool of native descriptors addressed through the feedback map. Its size is independent
    // of the guest record numbers. Leave room for set 0 before assigning capacity to those pools.
    internal static (uint Images, uint Samplers, bool FitsOrdinary) SizeBindlessHeap(StableImageDescriptorLimits ordinary,
        PhysicalDeviceDescriptorIndexingProperties limits, uint requestedImages, uint requestedSamplers)
    {
        var imageLimit = Math.Min(limits.MaxDescriptorSetUpdateAfterBindSampledImages, limits.MaxPerStageDescriptorUpdateAfterBindSampledImages);
        var samplerLimit = Math.Min(limits.MaxDescriptorSetUpdateAfterBindSamplers, limits.MaxPerStageDescriptorUpdateAfterBindSamplers);
        var images = Math.Min(requestedImages, imageLimit - Math.Min(imageLimit, ordinary.SampledImages));
        var samplers = Math.Min(requestedSamplers, samplerLimit - Math.Min(samplerLimit, ordinary.Samplers));
        if (images >= 2 && samplers >= 2 && FitsAlongsideHeap(ordinary, limits, images, samplers))
            return (images, samplers, true);

        // A device that cannot reserve the ordinary budget still uses compact set-zero bindings.
        return (requestedImages, requestedSamplers, false);
    }

    // Update-after-bind pipeline limits count both the heap and ordinary set. Reserve the whole ordinary
    // compute budget so the compiler can admit its concrete candidate table without knowing the heap layout.
    internal static bool FitsAlongsideHeap(StableImageDescriptorLimits ordinary, PhysicalDeviceDescriptorIndexingProperties limits,
        ulong heapImages, ulong heapSamplers, uint ordinaryStages = 1)
    {
        var sampled = heapImages + ordinary.SampledImages;
        var samplers = heapSamplers + ordinary.Samplers;
        var buffers = 1UL + ordinary.StorageBuffers; // The heap feedback buffer.
        var ordinaryResources = Math.Min(ordinary.Resources, (ulong)ordinary.SampledImages + ordinary.StorageImages + ordinary.StorageBuffers);
        // Per-stage limits see that stage's ordinary bindings. Per-set limits count all sets in the pipeline layout.
        return sampled <= limits.MaxPerStageDescriptorUpdateAfterBindSampledImages &&
            heapImages + (ulong)ordinaryStages * ordinary.SampledImages <= limits.MaxDescriptorSetUpdateAfterBindSampledImages &&
            samplers <= limits.MaxPerStageDescriptorUpdateAfterBindSamplers &&
            heapSamplers + (ulong)ordinaryStages * ordinary.Samplers <= limits.MaxDescriptorSetUpdateAfterBindSamplers &&
            buffers <= limits.MaxPerStageDescriptorUpdateAfterBindStorageBuffers &&
            1 + (ulong)ordinaryStages * ordinary.StorageBuffers <= limits.MaxDescriptorSetUpdateAfterBindStorageBuffers &&
            ordinary.StorageImages <= limits.MaxPerStageDescriptorUpdateAfterBindStorageImages &&
            (ulong)ordinaryStages * ordinary.StorageImages <= limits.MaxDescriptorSetUpdateAfterBindStorageImages &&
            heapImages + heapSamplers + 1 + ordinaryResources + ordinary.Samplers <= limits.MaxPerStageUpdateAfterBindResources;
    }

    // A graphics stage shares its set and pool with the pipeline's other stage when the pipeline is built whole, so each
    // stage takes at most half the per-set and pool budget (and its per-stage limits): any two stages then fit together.
    public static StableImageDescriptorLimits GraphicsImageLimits(PhysicalDeviceLimits limits)
    {
        var pool = DescriptorHeap.PoolCapacity;
        return new(
            Math.Min(limits.MaxPerStageDescriptorSampledImages, Math.Min(limits.MaxDescriptorSetSampledImages, pool.SampledImages) / 2),
            Math.Min(limits.MaxPerStageDescriptorStorageImages, Math.Min(limits.MaxDescriptorSetStorageImages, pool.StorageImages) / 2),
            Math.Min(limits.MaxPerStageDescriptorSamplers, Math.Min(limits.MaxDescriptorSetSamplers, pool.Samplers) / 2),
            Math.Min(limits.MaxPerStageDescriptorStorageBuffers,
                Math.Min(limits.MaxDescriptorSetStorageBuffers, pool.StorageBuffers) / 2),
            limits.MaxPerStageResources);
    }

    public static void Validate(IReadOnlyList<DescriptorSetLayoutBinding> bindings, PhysicalDeviceLimits limits)
    {
        ValidateScope(bindings, 0, limits, false);
        foreach (var stage in new[] { ShaderStageFlags.VertexBit, ShaderStageFlags.FragmentBit,
            ShaderStageFlags.ComputeBit, ShaderStageFlags.MeshBitExt })
            ValidateScope(bindings, stage, limits, true);
    }

    private static void ValidateScope(IReadOnlyList<DescriptorSetLayoutBinding> bindings,
        ShaderStageFlags stage, PhysicalDeviceLimits limits, bool perStage)
    {
        ulong sampled = 0, storage = 0, samplers = 0, buffers = 0, uniforms = 0;
        foreach (var binding in bindings)
        {
            if (perStage && (binding.StageFlags & stage) == 0) continue;
            switch (binding.DescriptorType)
            {
                case DescriptorType.SampledImage: sampled += binding.DescriptorCount; break;
                case DescriptorType.StorageImage: storage += binding.DescriptorCount; break;
                case DescriptorType.Sampler: samplers += binding.DescriptorCount; break;
                case DescriptorType.StorageBuffer: buffers += binding.DescriptorCount; break;
                case DescriptorType.UniformBuffer: uniforms += binding.DescriptorCount; break;
                default: throw new InvalidOperationException($"The shader descriptor type is not supported: {binding.DescriptorType}.");
            }
        }

        void Check(string kind, ulong count, uint limit)
        {
            if (count > limit)
                throw new InvalidOperationException($"The shader descriptor count exceeds the device limit: scope={(perStage ? stage.ToString() : "pipeline")} kind={kind} count={count} limit={limit}.");
        }

        Check("sampled images", sampled, perStage ? limits.MaxPerStageDescriptorSampledImages : limits.MaxDescriptorSetSampledImages);
        Check("storage images", storage, perStage ? limits.MaxPerStageDescriptorStorageImages : limits.MaxDescriptorSetStorageImages);
        Check("samplers", samplers, perStage ? limits.MaxPerStageDescriptorSamplers : limits.MaxDescriptorSetSamplers);
        Check("storage buffers", buffers, perStage ? limits.MaxPerStageDescriptorStorageBuffers : limits.MaxDescriptorSetStorageBuffers);
        Check("uniform buffers", uniforms, perStage ? limits.MaxPerStageDescriptorUniformBuffers : limits.MaxDescriptorSetUniformBuffers);
        if (perStage) Check("resources", sampled + storage + buffers + uniforms, limits.MaxPerStageResources);
    }
}
