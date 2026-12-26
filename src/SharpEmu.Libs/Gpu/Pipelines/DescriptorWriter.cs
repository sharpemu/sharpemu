// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Resources;
using Silk.NET.Vulkan;

namespace SharpEmu.Libs.Gpu.Pipelines;

// The native descriptor type and count of every binding kind, shared by layouts and writes.
public static class DescriptorWriter
{
    internal static unsafe ReadOnlySpan<ulong> DescriptorKey(ReadOnlySpan<WriteDescriptorSet> writes, ref ulong[]? scratch)
    {
        var length = 0;
        scratch ??= new ulong[256];
        foreach (ref readonly var write in writes)
        {
            var needed = length + 2 + (int)write.DescriptorCount * 3;
            if (scratch.Length < needed)
            {
                Array.Resize(ref scratch, Math.Max(needed, scratch.Length * 2));
            }

            var key = scratch;
            key[length++] = write.DstBinding | ((ulong)write.DescriptorType << 32);
            key[length++] = write.DescriptorCount | (write.PBufferInfo != null ? 1UL << 32 : 0) | (write.PImageInfo != null ? 1UL << 33 : 0);
            for (var index = 0; index < write.DescriptorCount; index++)
            {
                if (write.PBufferInfo != null)
                {
                    var info = write.PBufferInfo[index];
                    key[length++] = info.Buffer.Handle;
                    key[length++] = info.Offset;
                    key[length++] = info.Range;
                }
                else if (write.PImageInfo != null)
                {
                    var info = write.PImageInfo[index];
                    key[length++] = info.Sampler.Handle;
                    key[length++] = info.ImageView.Handle;
                    key[length++] = (ulong)info.ImageLayout;
                }
            }
        }

        return scratch.AsSpan(0, length);
    }

    public static DescriptorType DescriptorType(DescriptorBindingKind kind)
    {
        var imageClass = ImageDescriptorBinding.ResourceClass(kind);
        if (imageClass == ShaderCompiler.Resources.ImageResourceClass.Sampled)
        {
            return Silk.NET.Vulkan.DescriptorType.SampledImage;
        }

        if (imageClass == ShaderCompiler.Resources.ImageResourceClass.Storage)
        {
            return Silk.NET.Vulkan.DescriptorType.StorageImage;
        }

        return kind switch
        {
            DescriptorBindingKind.Samplers => Silk.NET.Vulkan.DescriptorType.Sampler,
            DescriptorBindingKind.Buffers or DescriptorBindingKind.GlobalDataShare or DescriptorBindingKind.DeviceAddressPageTable or
                DescriptorBindingKind.FaultBuffer or DescriptorBindingKind.FlattenedResourceTable or DescriptorBindingKind.ShaderData or
                DescriptorBindingKind.MipStatistics or DescriptorBindingKind.CallRecords or DescriptorBindingKind.CallMarks or
                DescriptorBindingKind.DeviceAddressFallback or DescriptorBindingKind.ImageAtomicLocks or
                DescriptorBindingKind.LocalDataShareSpill or DescriptorBindingKind.StoredPages =>
                Silk.NET.Vulkan.DescriptorType.StorageBuffer,
            _ => throw SubmissionScheduler.Fatal($"The descriptor binding kind is invalid: kind={kind}."),
        };
    }

    public static DescriptorType DescriptorType(DescriptorBinding binding) =>
        binding.Uniform ? Silk.NET.Vulkan.DescriptorType.UniformBuffer : DescriptorType(binding.Kind);

    public static uint DescriptorCount(DescriptorBinding binding) => binding.Resources.Count == 0 ? 1u : (uint)binding.Resources.Count;

    public static ShaderStageFlags ShaderStageFlag(ShaderStage stage) => stage switch
    {
        ShaderStage.Vertex => ShaderStageFlags.VertexBit,
        ShaderStage.Pixel => ShaderStageFlags.FragmentBit,
        ShaderStage.Compute => ShaderStageFlags.ComputeBit,
        ShaderStage.TessellationEvaluation => ShaderStageFlags.TessellationEvaluationBit,
        ShaderStage.Mesh => ShaderStageFlags.MeshBitExt,
        _ => throw SubmissionScheduler.Fatal($"The shader stage is unknown: stage={stage}."),
    };

    public static PipelineStageFlags PipelineStageFlag(ShaderStageFlags stages)
    {
        var result = PipelineStageFlags.None;
        if ((stages & ShaderStageFlags.TessellationControlBit) != 0)
        {
            result |= PipelineStageFlags.TessellationControlShaderBit;
        }

        if ((stages & ShaderStageFlags.TessellationEvaluationBit) != 0)
        {
            result |= PipelineStageFlags.TessellationEvaluationShaderBit;
        }

        if ((stages & ShaderStageFlags.VertexBit) != 0)
        {
            result |= PipelineStageFlags.VertexShaderBit;
        }

        if ((stages & ShaderStageFlags.FragmentBit) != 0)
        {
            result |= PipelineStageFlags.FragmentShaderBit;
        }

        if ((stages & ShaderStageFlags.ComputeBit) != 0)
        {
            result |= PipelineStageFlags.ComputeShaderBit;
        }

        if ((stages & ShaderStageFlags.MeshBitExt) != 0)
        {
            result |= PipelineStageFlags.MeshShaderBitExt;
        }

        if (result == PipelineStageFlags.None)
        {
            throw SubmissionScheduler.Fatal($"The shader stages map to no pipeline stage: stages={stages}.");
        }

        return result;
    }

    // The total descriptor count of the stages of one pipeline decides between push descriptors and a heap set.
    public static uint TotalDescriptorCount(BindingLayout layout)
    {
        var count = 0u;
        foreach (var binding in layout.Descriptors)
        {
            count += DescriptorCount(binding);
        }

        return count;
    }
}
