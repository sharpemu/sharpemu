// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.VideoOut;
using Silk.NET.Vulkan;

namespace SharpEmu.Libs.Gpu.Vulkan;

internal static unsafe class VulkanSynchronization
{
    public static AccessFlags2 Access(AccessFlags access) => (AccessFlags2)(ulong)access;

    // IndirectGuardPipeline orders its own command reads.
    internal const AccessFlags LaterReads = AccessFlags.ShaderReadBit | AccessFlags.UniformReadBit |
        AccessFlags.VertexAttributeReadBit | AccessFlags.IndexReadBit | AccessFlags.TransferReadBit |
        AccessFlags.ColorAttachmentReadBit | AccessFlags.DepthStencilAttachmentReadBit;

    // Not every single stage takes all of these reads.
    private static AccessFlags2 LaterAccess(AccessFlags2 access, PipelineStageFlags stages) =>
        (access & AccessFlags2.MemoryReadBit) == 0 || (stages & PipelineStageFlags.AllCommandsBit) == 0 ? access :
        access & ~AccessFlags2.MemoryReadBit | (AccessFlags2)LaterReads;

    public static void PipelineBarrier(
        Vk vk,
        CommandBuffer command,
        PipelineStageFlags sourceStages,
        PipelineStageFlags destinationStages,
        DependencyFlags dependencyFlags,
        uint memoryBarrierCount,
        MemoryBarrier2* memoryBarriers,
        uint bufferMemoryBarrierCount,
        BufferMemoryBarrier2* bufferMemoryBarriers,
        uint imageMemoryBarrierCount,
        ImageMemoryBarrier2* imageMemoryBarriers,
        BarrierSource source = BarrierSource.Other)
    {
        if (GpuSyncProfile.Enabled)
        {
            GpuSyncProfile.CountBarrier(sourceStages, destinationStages, memoryBarrierCount, bufferMemoryBarrierCount, imageMemoryBarrierCount);
            BarrierTally.Count(source, sourceStages, destinationStages);
        }

        var sourceStages2 = (PipelineStageFlags2)(ulong)sourceStages;
        var destinationStages2 = (PipelineStageFlags2)(ulong)destinationStages;
        for (var index = 0u; index < memoryBarrierCount; index++)
        {
            memoryBarriers[index].SrcStageMask = sourceStages2;
            memoryBarriers[index].DstStageMask = destinationStages2;
            memoryBarriers[index].DstAccessMask = LaterAccess(memoryBarriers[index].DstAccessMask, destinationStages);
        }
        for (var index = 0u; index < bufferMemoryBarrierCount; index++)
        {
            bufferMemoryBarriers[index].SrcStageMask = sourceStages2;
            bufferMemoryBarriers[index].DstStageMask = destinationStages2;
            bufferMemoryBarriers[index].DstAccessMask = LaterAccess(bufferMemoryBarriers[index].DstAccessMask, destinationStages);
        }
        for (var index = 0u; index < imageMemoryBarrierCount; index++)
        {
            imageMemoryBarriers[index].SrcStageMask = sourceStages2;
            imageMemoryBarriers[index].DstStageMask = destinationStages2;
        }

        var dependencyInfo = new DependencyInfo
        {
            SType = StructureType.DependencyInfo,
            DependencyFlags = dependencyFlags,
            MemoryBarrierCount = memoryBarrierCount,
            PMemoryBarriers = memoryBarriers,
            BufferMemoryBarrierCount = bufferMemoryBarrierCount,
            PBufferMemoryBarriers = bufferMemoryBarriers,
            ImageMemoryBarrierCount = imageMemoryBarrierCount,
            PImageMemoryBarriers = imageMemoryBarriers,
        };
        using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
        {
            vk.CmdPipelineBarrier2(command, &dependencyInfo);
        }
    }
}
