// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using SharpEmu.Libs.Gpu.Vulkan;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using Silk.NET.Core;
using Silk.NET.Core.Contexts;
using Silk.NET.Vulkan;
using Xunit;
using VkBuffer = Silk.NET.Vulkan.Buffer;

namespace SharpEmu.Libs.Tests.Gpu.Vulkan;

// Every staged command reaches the driver on the record thread with the arguments and arrays of the call: each probe
// below has the command's native signature and writes what it received as a list of numbers.
[Collection(SchedulingStateCollection.Name)]
public sealed unsafe class StagedRecordingReplayTests : IDisposable
{
    private const nint Staged = 0x6100;
    private readonly int _previousMode = StagedRecording.Mode;

    public void Dispose()
    {
        StagedRecording.Stop();
        StagedRecording.Mode = _previousMode;
    }

    [Fact]
    public void EveryStagedCommandIsReplayedWithItsArguments()
    {
        StagedRecording.Stop();
        StagedRecording.Mode = 1;
        Probe.Calls.Clear();
        var vk = StagedRecording.Create(new NoContext(), Probe.Resolve);
        var command = new CommandBuffer(Staged);
        var expected = new List<(string Name, ulong[] Values)>();
        void Expect(string name, params ulong[] values) => expected.Add((name, values));
        nint Thunk(string name) => vk.Context.GetProcAddress(name);

        Assert.True(StagedRecording.BeginBuffer(Staged, CommandBufferUsageFlags.OneTimeSubmitBit));
        Expect("vkBeginCommandBuffer", (ulong)CommandBufferUsageFlags.OneTimeSubmitBit);

        var viewports = stackalloc Viewport[] { new(1, 2, 3, 4, 0.25f, 0.75f), new(5, 6, 7, 8, 0, 1) };
        vk.CmdSetViewport(command, 1, 2, viewports);
        Expect("vkCmdSetViewport", 1, 2, Bits(1), Bits(2), Bits(3), Bits(4), Bits(0.25f), Bits(0.75f), Bits(5), Bits(6), Bits(7), Bits(8), Bits(0), Bits(1));

        var scissor = new Rect2D(new Offset2D(-3, 4), new Extent2D(50, 60));
        vk.CmdSetScissor(command, 0, 1, &scissor);
        Expect("vkCmdSetScissor", 0, 1, unchecked((ulong)(long)-3), 4, 50, 60);

        vk.CmdSetLineWidth(command, 1.5f);
        Expect("vkCmdSetLineWidth", Bits(1.5f));
        vk.CmdSetDepthBias(command, 0.5f, -1.25f, 2f);
        Expect("vkCmdSetDepthBias", Bits(0.5f), Bits(-1.25f), Bits(2f));
        var blend = stackalloc float[] { 0.1f, 0.2f, 0.3f, 0.4f };
        vk.CmdSetBlendConstants(command, blend);
        Expect("vkCmdSetBlendConstants", Bits(0.1f), Bits(0.2f), Bits(0.3f), Bits(0.4f));
        vk.CmdSetDepthBounds(command, 0.125f, 0.875f);
        Expect("vkCmdSetDepthBounds", Bits(0.125f), Bits(0.875f));
        vk.CmdSetStencilCompareMask(command, StencilFaceFlags.FaceFrontBit, 0x11);
        Expect("vkCmdSetStencilCompareMask", (ulong)StencilFaceFlags.FaceFrontBit, 0x11);
        vk.CmdSetStencilWriteMask(command, StencilFaceFlags.FaceBackBit, 0x22);
        Expect("vkCmdSetStencilWriteMask", (ulong)StencilFaceFlags.FaceBackBit, 0x22);
        vk.CmdSetStencilReference(command, StencilFaceFlags.FrontAndBack, 0x33);
        Expect("vkCmdSetStencilReference", (ulong)StencilFaceFlags.FrontAndBack, 0x33);

        var sets = stackalloc DescriptorSet[] { new(0x71), new(0x72) };
        var dynamicOffsets = stackalloc uint[] { 16, 32, 48 };
        vk.CmdBindDescriptorSets(command, PipelineBindPoint.Graphics, new PipelineLayout(0x73), 1, 2, sets, 3, dynamicOffsets);
        Expect("vkCmdBindDescriptorSets", (ulong)PipelineBindPoint.Graphics, 0x73, 1, 2, 0x71, 0x72, 3, 16, 32, 48);
        vk.CmdBindIndexBuffer(command, new VkBuffer(0x74), 64, IndexType.Uint16);
        Expect("vkCmdBindIndexBuffer", 0x74, 64, (ulong)IndexType.Uint16);
        var vertexBuffers = stackalloc VkBuffer[] { new(0x75), new(0x76) };
        var vertexOffsets = stackalloc ulong[] { 8, 24 };
        vk.CmdBindVertexBuffers(command, 3, 2, vertexBuffers, vertexOffsets);
        Expect("vkCmdBindVertexBuffers", 3, 2, 0x75, 0x76, 8, 24);

        vk.CmdDraw(command, 3, 4, 5, 6);
        Expect("vkCmdDraw", 3, 4, 5, 6);
        vk.CmdDrawIndexed(command, 7, 8, 9, -10, 11);
        Expect("vkCmdDrawIndexed", 7, 8, 9, unchecked((ulong)(long)-10), 11);
        vk.CmdDrawIndirect(command, new VkBuffer(0x77), 128, 2, 16);
        Expect("vkCmdDrawIndirect", 0x77, 128, 2, 16);
        vk.CmdDrawIndexedIndirect(command, new VkBuffer(0x78), 256, 1, 20);
        Expect("vkCmdDrawIndexedIndirect", 0x78, 256, 1, 20);
        vk.CmdDispatchIndirect(command, new VkBuffer(0x79), 512);
        Expect("vkCmdDispatchIndirect", 0x79, 512);

        var imageCopy = new ImageCopy(Subresource(1, 2), new Offset3D(1, 2, 3), Subresource(3, 4), new Offset3D(4, 5, 6), new Extent3D(7, 8, 9));
        vk.CmdCopyImage(command, new Image(0x7A), ImageLayout.TransferSrcOptimal, new Image(0x7B), ImageLayout.TransferDstOptimal, 1, &imageCopy);
        Expect("vkCmdCopyImage", 0x7A, (ulong)ImageLayout.TransferSrcOptimal, 0x7B, (ulong)ImageLayout.TransferDstOptimal, 1, 1, 2, 1, 2, 3, 3, 4, 4, 5, 6, 7, 8, 9);
        var blit = new ImageBlit { SrcSubresource = Subresource(5, 6), DstSubresource = Subresource(7, 8) };
        blit.SrcOffsets[1] = new Offset3D(10, 11, 1);
        blit.DstOffsets[1] = new Offset3D(12, 13, 1);
        vk.CmdBlitImage(command, new Image(0x7C), ImageLayout.General, new Image(0x7D), ImageLayout.General, 1, &blit, Filter.Linear);
        Expect("vkCmdBlitImage", 0x7C, (ulong)ImageLayout.General, 0x7D, (ulong)ImageLayout.General, 1, 5, 6, 10, 11, 7, 8, 12, 13, (ulong)Filter.Linear);
        var bufferImage = new BufferImageCopy(64, 16, 8, Subresource(9, 10), new Offset3D(1, 1, 0), new Extent3D(4, 4, 1));
        vk.CmdCopyBufferToImage(command, new VkBuffer(0x7E), new Image(0x7F), ImageLayout.TransferDstOptimal, 1, &bufferImage);
        Expect("vkCmdCopyBufferToImage", 0x7E, 0x7F, (ulong)ImageLayout.TransferDstOptimal, 1, 64, 16, 8, 9, 10, 4, 4);
        vk.CmdCopyImageToBuffer(command, new Image(0x80), ImageLayout.TransferSrcOptimal, new VkBuffer(0x81), 1, &bufferImage);
        Expect("vkCmdCopyImageToBuffer", 0x80, (ulong)ImageLayout.TransferSrcOptimal, 0x81, 1, 64, 16, 8, 9, 10, 4, 4);
        var update = stackalloc uint[] { 0xA1, 0xA2, 0xA3 };
        vk.CmdUpdateBuffer(command, new VkBuffer(0x82), 4, 12, update);
        Expect("vkCmdUpdateBuffer", 0x82, 4, 12, 0xA1, 0xA2, 0xA3);
        vk.CmdFillBuffer(command, new VkBuffer(0x83), 8, 40, 0xDEADBEEF);
        Expect("vkCmdFillBuffer", 0x83, 8, 40, 0xDEADBEEF);
        var depthValue = new ClearDepthStencilValue(0.5f, 7);
        var range = new ImageSubresourceRange(ImageAspectFlags.DepthBit, 1, 2, 3, 4);
        vk.CmdClearDepthStencilImage(command, new Image(0x84), ImageLayout.General, &depthValue, 1, &range);
        Expect("vkCmdClearDepthStencilImage", 0x84, (ulong)ImageLayout.General, Bits(0.5f), 7, 1, (ulong)ImageAspectFlags.DepthBit, 1, 2, 3, 4);
        var attachment = new ClearAttachment(ImageAspectFlags.ColorBit, 2, new ClearValue(new ClearColorValue(1f, 0f, 0f, 1f)));
        var rect = new ClearRect(new Rect2D(new Offset2D(1, 2), new Extent2D(3, 4)), 5, 6);
        vk.CmdClearAttachments(command, 1, &attachment, 1, &rect);
        Expect("vkCmdClearAttachments", 1, (ulong)ImageAspectFlags.ColorBit, 2, Bits(1f), 1, 1, 2, 3, 4, 5, 6);
        var resolve = new ImageResolve(Subresource(11, 12), new Offset3D(0, 0, 0), Subresource(13, 14), new Offset3D(1, 1, 0), new Extent3D(32, 16, 1));
        vk.CmdResolveImage(command, new Image(0x85), ImageLayout.General, new Image(0x86), ImageLayout.General, 1, &resolve);
        Expect("vkCmdResolveImage", 0x85, (ulong)ImageLayout.General, 0x86, (ulong)ImageLayout.General, 1, 11, 12, 13, 14, 32, 16);

        var memoryBarrier = new MemoryBarrier { SType = StructureType.MemoryBarrier, SrcAccessMask = AccessFlags.ShaderWriteBit, DstAccessMask = AccessFlags.ShaderReadBit };
        var imageBarrier = new ImageMemoryBarrier { SType = StructureType.ImageMemoryBarrier, Image = new Image(0x87), NewLayout = ImageLayout.General };
        vk.CmdPipelineBarrier(command, PipelineStageFlags.ComputeShaderBit, PipelineStageFlags.FragmentShaderBit, DependencyFlags.ByRegionBit, 1, &memoryBarrier, 0, null, 1, &imageBarrier);
        Expect("vkCmdPipelineBarrier", (ulong)PipelineStageFlags.ComputeShaderBit, (ulong)PipelineStageFlags.FragmentShaderBit, (ulong)DependencyFlags.ByRegionBit,
            1, (ulong)AccessFlags.ShaderWriteBit, (ulong)AccessFlags.ShaderReadBit, 0, 1, 0x87, (ulong)ImageLayout.General);

        vk.CmdResetQueryPool(command, new QueryPool(0x88), 2, 3);
        Expect("vkCmdResetQueryPool", 0x88, 2, 3);
        vk.CmdBeginQuery(command, new QueryPool(0x88), 2, QueryControlFlags.PreciseBit);
        Expect("vkCmdBeginQuery", 0x88, 2, (ulong)QueryControlFlags.PreciseBit);
        vk.CmdEndQuery(command, new QueryPool(0x88), 2);
        Expect("vkCmdEndQuery", 0x88, 2);
        vk.CmdCopyQueryPoolResults(command, new QueryPool(0x88), 2, 3, new VkBuffer(0x89), 16, 8, QueryResultFlags.Result64Bit);
        Expect("vkCmdCopyQueryPoolResults", 0x88, 2, 3, 0x89, 16, 8, (ulong)QueryResultFlags.Result64Bit);
        vk.CmdWriteTimestamp2(command, PipelineStageFlags2.AllCommandsBit, new QueryPool(0x8A), 5);
        Expect("vkCmdWriteTimestamp2", (ulong)PipelineStageFlags2.AllCommandsBit, 0x8A, 5);

        var clearValues = stackalloc ClearValue[] { new(new ClearColorValue(0.5f, 0f, 0f, 0f)), new(depthStencil: new ClearDepthStencilValue(1f, 3)) };
        var renderPass = new RenderPassBeginInfo
        {
            SType = StructureType.RenderPassBeginInfo,
            RenderPass = new RenderPass(0x8B),
            Framebuffer = new Framebuffer(0x8C),
            RenderArea = new Rect2D(new Offset2D(0, 0), new Extent2D(640, 360)),
            ClearValueCount = 2,
            PClearValues = clearValues,
        };
        vk.CmdBeginRenderPass(command, &renderPass, SubpassContents.Inline);
        Expect("vkCmdBeginRenderPass", 0x8B, 0x8C, 640, 360, 2, Bits(0.5f), Bits(1f), 3, (ulong)SubpassContents.Inline);
        vk.CmdEndRenderPass(command);
        Expect("vkCmdEndRenderPass");
        vk.CmdEndRendering(command);
        Expect("vkCmdEndRendering");
        vk.CmdSetDepthWriteEnable(command, true);
        Expect("vkCmdSetDepthWriteEnable", 1);
        vk.CmdSetDepthBiasEnable(command, false);
        Expect("vkCmdSetDepthBiasEnable", 0);
        vk.CmdSetDepthBoundsTestEnable(command, true);
        Expect("vkCmdSetDepthBoundsTestEnable", 1);
        vk.CmdSetStencilTestEnable(command, true);
        Expect("vkCmdSetStencilTestEnable", 1);
        vk.CmdSetStencilOp(command, StencilFaceFlags.FaceBackBit, StencilOp.Replace, StencilOp.IncrementAndWrap, StencilOp.Invert, CompareOp.GreaterOrEqual);
        Expect("vkCmdSetStencilOp", (ulong)StencilFaceFlags.FaceBackBit, (ulong)StencilOp.Replace, (ulong)StencilOp.IncrementAndWrap,
            (ulong)StencilOp.Invert, (ulong)CompareOp.GreaterOrEqual);

        var clampRange = new DepthClampRangeEXT(0.25f, 0.75f);
        var setDepthClampRange = (delegate* unmanaged<CommandBuffer, DepthClampModeEXT, DepthClampRangeEXT*, void>)Thunk("vkCmdSetDepthClampRangeEXT");
        setDepthClampRange(command, DepthClampModeEXT.UserDefinedRangeExt, &clampRange);
        Expect("vkCmdSetDepthClampRangeEXT", (ulong)DepthClampModeEXT.UserDefinedRangeExt, Bits(0.25f), Bits(0.75f));
        setDepthClampRange(command, DepthClampModeEXT.ViewportRangeExt, null);
        Expect("vkCmdSetDepthClampRangeEXT", (ulong)DepthClampModeEXT.ViewportRangeExt);

        var enables = stackalloc Bool32[] { true, false, true };
        ((delegate* unmanaged<CommandBuffer, uint, Bool32*, void>)Thunk("vkCmdSetColorWriteEnableEXT"))(command, 3, enables);
        Expect("vkCmdSetColorWriteEnableEXT", 3, 1, 0, 1);
        ((delegate* unmanaged<CommandBuffer, uint, uint, uint, void>)Thunk("vkCmdDrawMeshTasksEXT"))(command, 12, 13, 14);
        Expect("vkCmdDrawMeshTasksEXT", 12, 13, 14);
        ((delegate* unmanaged<CommandBuffer, VkBuffer, ulong, uint, uint, void>)Thunk("vkCmdDrawMeshTasksIndirectEXT"))(command, new VkBuffer(0x8D), 32, 1, 12);
        Expect("vkCmdDrawMeshTasksIndirectEXT", 0x8D, 32, 1, 12);
        var conditional = new ConditionalRenderingBeginInfoEXT { SType = StructureType.ConditionalRenderingBeginInfoExt, Buffer = new VkBuffer(0x8E), Offset = 4 };
        ((delegate* unmanaged<CommandBuffer, ConditionalRenderingBeginInfoEXT*, void>)Thunk("vkCmdBeginConditionalRenderingEXT"))(command, &conditional);
        Expect("vkCmdBeginConditionalRenderingEXT", 0x8E, 4);
        ((delegate* unmanaged<CommandBuffer, void>)Thunk("vkCmdEndConditionalRenderingEXT"))(command);
        Expect("vkCmdEndConditionalRenderingEXT");
        var name = stackalloc byte[] { (byte)'d', (byte)'r', (byte)'a', (byte)'w', 0 };
        var label = new DebugUtilsLabelEXT { SType = StructureType.DebugUtilsLabelExt, PLabelName = name };
        label.Color[2] = 0.5f;
        ((delegate* unmanaged<CommandBuffer, DebugUtilsLabelEXT*, void>)Thunk("vkCmdBeginDebugUtilsLabelEXT"))(command, &label);
        Expect("vkCmdBeginDebugUtilsLabelEXT", 'd', 'r', 'a', 'w', Bits(0.5f));
        ((delegate* unmanaged<CommandBuffer, DebugUtilsLabelEXT*, void>)Thunk("vkCmdInsertDebugUtilsLabelEXT"))(command, &label);
        Expect("vkCmdInsertDebugUtilsLabelEXT", 'd', 'r', 'a', 'w', Bits(0.5f));
        ((delegate* unmanaged<CommandBuffer, void>)Thunk("vkCmdEndDebugUtilsLabelEXT"))(command);
        Expect("vkCmdEndDebugUtilsLabelEXT");
        ((delegate* unmanaged<CommandBuffer, void*, void>)Thunk("vkCmdSetCheckpointNV"))(command, (void*)0x8F);
        Expect("vkCmdSetCheckpointNV", 0x8F);

        // What the calls pointed to changes before the record thread may have made them.
        viewports[0].X = 99;
        blend[0] = 99;
        clampRange.MinDepthClamp = 99;
        sets[0] = new DescriptorSet(0x99);
        update[0] = 0x99;
        name[0] = (byte)'x';
        clearValues[0] = default;

        Assert.True(StagedRecording.EndBuffer(Staged));
        Expect("vkEndCommandBuffer");
        StagedRecording.WaitIdle();

        var calls = Probe.Calls.ToArray();
        Assert.Equal(expected.Select(call => call.Name), calls.Select(call => call.Name));
        for (var index = 0; index < expected.Count; index++)
        {
            Assert.True(expected[index].Values.SequenceEqual(calls[index].Values),
                $"{expected[index].Name}: expected {string.Join(",", expected[index].Values)} got {string.Join(",", calls[index].Values)}");
            Assert.Equal(Staged, calls[index].Command);
            Assert.NotEqual(Environment.CurrentManagedThreadId, calls[index].Thread);
        }

        Assert.Null(StagedRecording.Failure);
    }

    private static ulong Bits(float value) => BitConverter.SingleToUInt32Bits(value);

    private static ImageSubresourceLayers Subresource(uint level, uint layer) => new(ImageAspectFlags.ColorBit, level, layer, 1);

    private sealed class NoContext : INativeContext
    {
        public nint GetProcAddress(string proc, int? slot = null) => 0;

        public bool TryGetProcAddress(string proc, out nint addr, int? slot = null)
        {
            addr = 0;
            return false;
        }

        public void Dispose()
        {
        }
    }

    private static class Probe
    {
        public sealed record Call(string Name, nint Command, int Thread, ulong[] Values);

        public static readonly ConcurrentQueue<Call> Calls = new();

        private static void Note(string name, CommandBuffer command, params ulong[] values) =>
            Calls.Enqueue(new Call(name, command.Handle, Environment.CurrentManagedThreadId, values));

        private static ulong[] Layers(ImageSubresourceLayers layers) => [layers.MipLevel, layers.BaseArrayLayer];

        public static nint Resolve(string name) => name switch
        {
            "vkBeginCommandBuffer" => (nint)(delegate* unmanaged<CommandBuffer, CommandBufferBeginInfo*, Result>)&Begin,
            "vkEndCommandBuffer" => (nint)(delegate* unmanaged<CommandBuffer, Result>)&End,
            "vkCmdSetViewport" => (nint)(delegate* unmanaged<CommandBuffer, uint, uint, Viewport*, void>)&SetViewport,
            "vkCmdSetScissor" => (nint)(delegate* unmanaged<CommandBuffer, uint, uint, Rect2D*, void>)&SetScissor,
            "vkCmdSetLineWidth" => (nint)(delegate* unmanaged<CommandBuffer, float, void>)&SetLineWidth,
            "vkCmdSetDepthBias" => (nint)(delegate* unmanaged<CommandBuffer, float, float, float, void>)&SetDepthBias,
            "vkCmdSetBlendConstants" => (nint)(delegate* unmanaged<CommandBuffer, float*, void>)&SetBlendConstants,
            "vkCmdSetDepthBounds" => (nint)(delegate* unmanaged<CommandBuffer, float, float, void>)&SetDepthBounds,
            "vkCmdSetStencilCompareMask" => (nint)(delegate* unmanaged<CommandBuffer, StencilFaceFlags, uint, void>)&SetStencilCompareMask,
            "vkCmdSetStencilWriteMask" => (nint)(delegate* unmanaged<CommandBuffer, StencilFaceFlags, uint, void>)&SetStencilWriteMask,
            "vkCmdSetStencilReference" => (nint)(delegate* unmanaged<CommandBuffer, StencilFaceFlags, uint, void>)&SetStencilReference,
            "vkCmdBindDescriptorSets" => (nint)(delegate* unmanaged<CommandBuffer, PipelineBindPoint, PipelineLayout, uint, uint, DescriptorSet*, uint, uint*, void>)&BindDescriptorSets,
            "vkCmdBindIndexBuffer" => (nint)(delegate* unmanaged<CommandBuffer, VkBuffer, ulong, IndexType, void>)&BindIndexBuffer,
            "vkCmdBindVertexBuffers" => (nint)(delegate* unmanaged<CommandBuffer, uint, uint, VkBuffer*, ulong*, void>)&BindVertexBuffers,
            "vkCmdDraw" => (nint)(delegate* unmanaged<CommandBuffer, uint, uint, uint, uint, void>)&Draw,
            "vkCmdDrawIndexed" => (nint)(delegate* unmanaged<CommandBuffer, uint, uint, uint, int, uint, void>)&DrawIndexed,
            "vkCmdDrawIndirect" => (nint)(delegate* unmanaged<CommandBuffer, VkBuffer, ulong, uint, uint, void>)&DrawIndirect,
            "vkCmdDrawIndexedIndirect" => (nint)(delegate* unmanaged<CommandBuffer, VkBuffer, ulong, uint, uint, void>)&DrawIndexedIndirect,
            "vkCmdDispatchIndirect" => (nint)(delegate* unmanaged<CommandBuffer, VkBuffer, ulong, void>)&DispatchIndirect,
            "vkCmdCopyImage" => (nint)(delegate* unmanaged<CommandBuffer, Image, ImageLayout, Image, ImageLayout, uint, ImageCopy*, void>)&CopyImage,
            "vkCmdBlitImage" => (nint)(delegate* unmanaged<CommandBuffer, Image, ImageLayout, Image, ImageLayout, uint, ImageBlit*, Filter, void>)&BlitImage,
            "vkCmdCopyBufferToImage" => (nint)(delegate* unmanaged<CommandBuffer, VkBuffer, Image, ImageLayout, uint, BufferImageCopy*, void>)&CopyBufferToImage,
            "vkCmdCopyImageToBuffer" => (nint)(delegate* unmanaged<CommandBuffer, Image, ImageLayout, VkBuffer, uint, BufferImageCopy*, void>)&CopyImageToBuffer,
            "vkCmdUpdateBuffer" => (nint)(delegate* unmanaged<CommandBuffer, VkBuffer, ulong, ulong, void*, void>)&UpdateBuffer,
            "vkCmdFillBuffer" => (nint)(delegate* unmanaged<CommandBuffer, VkBuffer, ulong, ulong, uint, void>)&FillBuffer,
            "vkCmdClearDepthStencilImage" => (nint)(delegate* unmanaged<CommandBuffer, Image, ImageLayout, ClearDepthStencilValue*, uint, ImageSubresourceRange*, void>)&ClearDepthStencilImage,
            "vkCmdClearAttachments" => (nint)(delegate* unmanaged<CommandBuffer, uint, ClearAttachment*, uint, ClearRect*, void>)&ClearAttachments,
            "vkCmdResolveImage" => (nint)(delegate* unmanaged<CommandBuffer, Image, ImageLayout, Image, ImageLayout, uint, ImageResolve*, void>)&ResolveImage,
            "vkCmdPipelineBarrier" => (nint)(delegate* unmanaged<CommandBuffer, PipelineStageFlags, PipelineStageFlags, DependencyFlags, uint, MemoryBarrier*, uint, BufferMemoryBarrier*, uint, ImageMemoryBarrier*, void>)&PipelineBarrier,
            "vkCmdResetQueryPool" => (nint)(delegate* unmanaged<CommandBuffer, QueryPool, uint, uint, void>)&ResetQueryPool,
            "vkCmdBeginQuery" => (nint)(delegate* unmanaged<CommandBuffer, QueryPool, uint, QueryControlFlags, void>)&BeginQuery,
            "vkCmdEndQuery" => (nint)(delegate* unmanaged<CommandBuffer, QueryPool, uint, void>)&EndQuery,
            "vkCmdCopyQueryPoolResults" => (nint)(delegate* unmanaged<CommandBuffer, QueryPool, uint, uint, VkBuffer, ulong, ulong, QueryResultFlags, void>)&CopyQueryPoolResults,
            "vkCmdWriteTimestamp2" => (nint)(delegate* unmanaged<CommandBuffer, PipelineStageFlags2, QueryPool, uint, void>)&WriteTimestamp2,
            "vkCmdBeginRenderPass" => (nint)(delegate* unmanaged<CommandBuffer, RenderPassBeginInfo*, SubpassContents, void>)&BeginRenderPass,
            "vkCmdEndRenderPass" => (nint)(delegate* unmanaged<CommandBuffer, void>)&EndRenderPass,
            "vkCmdEndRendering" => (nint)(delegate* unmanaged<CommandBuffer, void>)&EndRendering,
            "vkCmdSetDepthWriteEnable" => (nint)(delegate* unmanaged<CommandBuffer, Bool32, void>)&SetDepthWriteEnable,
            "vkCmdSetDepthBiasEnable" => (nint)(delegate* unmanaged<CommandBuffer, Bool32, void>)&SetDepthBiasEnable,
            "vkCmdSetDepthBoundsTestEnable" => (nint)(delegate* unmanaged<CommandBuffer, Bool32, void>)&SetDepthBoundsTestEnable,
            "vkCmdSetStencilTestEnable" => (nint)(delegate* unmanaged<CommandBuffer, Bool32, void>)&SetStencilTestEnable,
            "vkCmdSetStencilOp" => (nint)(delegate* unmanaged<CommandBuffer, StencilFaceFlags, StencilOp, StencilOp, StencilOp, CompareOp, void>)&SetStencilOp,
            "vkCmdSetDepthClampRangeEXT" => (nint)(delegate* unmanaged<CommandBuffer, DepthClampModeEXT, DepthClampRangeEXT*, void>)&SetDepthClampRange,
            "vkCmdSetColorWriteEnableEXT" => (nint)(delegate* unmanaged<CommandBuffer, uint, Bool32*, void>)&SetColorWriteEnable,
            "vkCmdDrawMeshTasksEXT" => (nint)(delegate* unmanaged<CommandBuffer, uint, uint, uint, void>)&DrawMeshTasks,
            "vkCmdDrawMeshTasksIndirectEXT" => (nint)(delegate* unmanaged<CommandBuffer, VkBuffer, ulong, uint, uint, void>)&DrawMeshTasksIndirect,
            "vkCmdBeginConditionalRenderingEXT" => (nint)(delegate* unmanaged<CommandBuffer, ConditionalRenderingBeginInfoEXT*, void>)&BeginConditionalRendering,
            "vkCmdEndConditionalRenderingEXT" => (nint)(delegate* unmanaged<CommandBuffer, void>)&EndConditionalRendering,
            "vkCmdBeginDebugUtilsLabelEXT" => (nint)(delegate* unmanaged<CommandBuffer, DebugUtilsLabelEXT*, void>)&BeginDebugLabel,
            "vkCmdInsertDebugUtilsLabelEXT" => (nint)(delegate* unmanaged<CommandBuffer, DebugUtilsLabelEXT*, void>)&InsertDebugLabel,
            "vkCmdEndDebugUtilsLabelEXT" => (nint)(delegate* unmanaged<CommandBuffer, void>)&EndDebugLabel,
            "vkCmdSetCheckpointNV" => (nint)(delegate* unmanaged<CommandBuffer, void*, void>)&SetCheckpoint,
            _ => 0,
        };

        [UnmanagedCallersOnly]
        private static Result Begin(CommandBuffer command, CommandBufferBeginInfo* info)
        {
            Note("vkBeginCommandBuffer", command, (ulong)info->Flags);
            return Result.Success;
        }

        [UnmanagedCallersOnly]
        private static Result End(CommandBuffer command)
        {
            Note("vkEndCommandBuffer", command);
            return Result.Success;
        }

        [UnmanagedCallersOnly]
        private static void SetViewport(CommandBuffer command, uint first, uint count, Viewport* viewports)
        {
            var values = new List<ulong> { first, count };
            for (var index = 0; index < count; index++)
            {
                var viewport = viewports[index];
                values.AddRange([Bits(viewport.X), Bits(viewport.Y), Bits(viewport.Width), Bits(viewport.Height), Bits(viewport.MinDepth), Bits(viewport.MaxDepth)]);
            }

            Note("vkCmdSetViewport", command, [.. values]);
        }

        [UnmanagedCallersOnly]
        private static void SetScissor(CommandBuffer command, uint first, uint count, Rect2D* scissors) =>
            Note("vkCmdSetScissor", command, first, count, unchecked((ulong)(long)scissors->Offset.X), unchecked((ulong)(long)scissors->Offset.Y),
                scissors->Extent.Width, scissors->Extent.Height);

        [UnmanagedCallersOnly]
        private static void SetLineWidth(CommandBuffer command, float width) => Note("vkCmdSetLineWidth", command, Bits(width));

        [UnmanagedCallersOnly]
        private static void SetDepthBias(CommandBuffer command, float constant, float clamp, float slope) =>
            Note("vkCmdSetDepthBias", command, Bits(constant), Bits(clamp), Bits(slope));

        [UnmanagedCallersOnly]
        private static void SetBlendConstants(CommandBuffer command, float* constants) =>
            Note("vkCmdSetBlendConstants", command, Bits(constants[0]), Bits(constants[1]), Bits(constants[2]), Bits(constants[3]));

        [UnmanagedCallersOnly]
        private static void SetDepthBounds(CommandBuffer command, float minimum, float maximum) =>
            Note("vkCmdSetDepthBounds", command, Bits(minimum), Bits(maximum));

        [UnmanagedCallersOnly]
        private static void SetStencilCompareMask(CommandBuffer command, StencilFaceFlags faces, uint value) =>
            Note("vkCmdSetStencilCompareMask", command, (ulong)faces, value);

        [UnmanagedCallersOnly]
        private static void SetStencilWriteMask(CommandBuffer command, StencilFaceFlags faces, uint value) =>
            Note("vkCmdSetStencilWriteMask", command, (ulong)faces, value);

        [UnmanagedCallersOnly]
        private static void SetStencilReference(CommandBuffer command, StencilFaceFlags faces, uint value) =>
            Note("vkCmdSetStencilReference", command, (ulong)faces, value);

        [UnmanagedCallersOnly]
        private static void BindDescriptorSets(CommandBuffer command, PipelineBindPoint bindPoint, PipelineLayout layout, uint first, uint count, DescriptorSet* sets,
            uint dynamicCount, uint* dynamicOffsets)
        {
            var values = new List<ulong> { (ulong)bindPoint, layout.Handle, first, count };
            for (var index = 0; index < count; index++) values.Add(sets[index].Handle);
            values.Add(dynamicCount);
            for (var index = 0; index < dynamicCount; index++) values.Add(dynamicOffsets[index]);
            Note("vkCmdBindDescriptorSets", command, [.. values]);
        }

        [UnmanagedCallersOnly]
        private static void BindIndexBuffer(CommandBuffer command, VkBuffer buffer, ulong offset, IndexType type) =>
            Note("vkCmdBindIndexBuffer", command, buffer.Handle, offset, (ulong)type);

        [UnmanagedCallersOnly]
        private static void BindVertexBuffers(CommandBuffer command, uint first, uint count, VkBuffer* buffers, ulong* offsets)
        {
            var values = new List<ulong> { first, count };
            for (var index = 0; index < count; index++) values.Add(buffers[index].Handle);
            for (var index = 0; index < count; index++) values.Add(offsets[index]);
            Note("vkCmdBindVertexBuffers", command, [.. values]);
        }

        [UnmanagedCallersOnly]
        private static void Draw(CommandBuffer command, uint a, uint b, uint c, uint d) => Note("vkCmdDraw", command, a, b, c, d);

        [UnmanagedCallersOnly]
        private static void DrawIndexed(CommandBuffer command, uint a, uint b, uint c, int d, uint e) =>
            Note("vkCmdDrawIndexed", command, a, b, c, unchecked((ulong)(long)d), e);

        [UnmanagedCallersOnly]
        private static void DrawIndirect(CommandBuffer command, VkBuffer buffer, ulong offset, uint count, uint stride) =>
            Note("vkCmdDrawIndirect", command, buffer.Handle, offset, count, stride);

        [UnmanagedCallersOnly]
        private static void DrawIndexedIndirect(CommandBuffer command, VkBuffer buffer, ulong offset, uint count, uint stride) =>
            Note("vkCmdDrawIndexedIndirect", command, buffer.Handle, offset, count, stride);

        [UnmanagedCallersOnly]
        private static void DispatchIndirect(CommandBuffer command, VkBuffer buffer, ulong offset) => Note("vkCmdDispatchIndirect", command, buffer.Handle, offset);

        [UnmanagedCallersOnly]
        private static void CopyImage(CommandBuffer command, Image source, ImageLayout sourceLayout, Image destination, ImageLayout destinationLayout, uint count, ImageCopy* regions)
        {
            var region = regions[0];
            Note("vkCmdCopyImage", command, [source.Handle, (ulong)sourceLayout, destination.Handle, (ulong)destinationLayout, count, .. Layers(region.SrcSubresource),
                (ulong)region.SrcOffset.X, (ulong)region.SrcOffset.Y, (ulong)region.SrcOffset.Z, .. Layers(region.DstSubresource),
                (ulong)region.DstOffset.X, (ulong)region.DstOffset.Y, (ulong)region.DstOffset.Z, region.Extent.Width, region.Extent.Height, region.Extent.Depth]);
        }

        [UnmanagedCallersOnly]
        private static void BlitImage(CommandBuffer command, Image source, ImageLayout sourceLayout, Image destination, ImageLayout destinationLayout, uint count, ImageBlit* regions,
            Filter filter)
        {
            var region = regions[0];
            Note("vkCmdBlitImage", command, [source.Handle, (ulong)sourceLayout, destination.Handle, (ulong)destinationLayout, count, .. Layers(region.SrcSubresource),
                (ulong)region.SrcOffsets[1].X, (ulong)region.SrcOffsets[1].Y, .. Layers(region.DstSubresource), (ulong)region.DstOffsets[1].X, (ulong)region.DstOffsets[1].Y,
                (ulong)filter]);
        }

        private static ulong[] BufferImage(BufferImageCopy region) =>
            [region.BufferOffset, region.BufferRowLength, region.BufferImageHeight, .. Layers(region.ImageSubresource), region.ImageExtent.Width, region.ImageExtent.Height];

        [UnmanagedCallersOnly]
        private static void CopyBufferToImage(CommandBuffer command, VkBuffer source, Image destination, ImageLayout layout, uint count, BufferImageCopy* regions) =>
            Note("vkCmdCopyBufferToImage", command, [source.Handle, destination.Handle, (ulong)layout, count, .. BufferImage(regions[0])]);

        [UnmanagedCallersOnly]
        private static void CopyImageToBuffer(CommandBuffer command, Image source, ImageLayout layout, VkBuffer destination, uint count, BufferImageCopy* regions) =>
            Note("vkCmdCopyImageToBuffer", command, [source.Handle, (ulong)layout, destination.Handle, count, .. BufferImage(regions[0])]);

        [UnmanagedCallersOnly]
        private static void UpdateBuffer(CommandBuffer command, VkBuffer buffer, ulong offset, ulong size, void* data)
        {
            var words = new ReadOnlySpan<uint>(data, (int)size / 4).ToArray().Select(word => (ulong)word);
            Note("vkCmdUpdateBuffer", command, [buffer.Handle, offset, size, .. words]);
        }

        [UnmanagedCallersOnly]
        private static void FillBuffer(CommandBuffer command, VkBuffer buffer, ulong offset, ulong size, uint data) =>
            Note("vkCmdFillBuffer", command, buffer.Handle, offset, size, data);

        [UnmanagedCallersOnly]
        private static void ClearDepthStencilImage(CommandBuffer command, Image image, ImageLayout layout, ClearDepthStencilValue* value, uint count, ImageSubresourceRange* ranges) =>
            Note("vkCmdClearDepthStencilImage", command, image.Handle, (ulong)layout, Bits(value->Depth), value->Stencil, count, (ulong)ranges->AspectMask,
                ranges->BaseMipLevel, ranges->LevelCount, ranges->BaseArrayLayer, ranges->LayerCount);

        [UnmanagedCallersOnly]
        private static void ClearAttachments(CommandBuffer command, uint count, ClearAttachment* attachments, uint rectCount, ClearRect* rects) =>
            Note("vkCmdClearAttachments", command, count, (ulong)attachments->AspectMask, attachments->ColorAttachment, Bits(attachments->ClearValue.Color.Float32_0),
                rectCount, (ulong)rects->Rect.Offset.X, (ulong)rects->Rect.Offset.Y, rects->Rect.Extent.Width, rects->Rect.Extent.Height, rects->BaseArrayLayer, rects->LayerCount);

        [UnmanagedCallersOnly]
        private static void ResolveImage(CommandBuffer command, Image source, ImageLayout sourceLayout, Image destination, ImageLayout destinationLayout, uint count,
            ImageResolve* regions) =>
            Note("vkCmdResolveImage", command, [source.Handle, (ulong)sourceLayout, destination.Handle, (ulong)destinationLayout, count, .. Layers(regions->SrcSubresource),
                .. Layers(regions->DstSubresource), regions->Extent.Width, regions->Extent.Height]);

        [UnmanagedCallersOnly]
        private static void PipelineBarrier(CommandBuffer command, PipelineStageFlags source, PipelineStageFlags destination, DependencyFlags flags, uint memoryCount,
            MemoryBarrier* memory, uint bufferCount, BufferMemoryBarrier* buffers, uint imageCount, ImageMemoryBarrier* images) =>
            Note("vkCmdPipelineBarrier", command, (ulong)source, (ulong)destination, (ulong)flags, memoryCount, (ulong)memory->SrcAccessMask, (ulong)memory->DstAccessMask,
                bufferCount, imageCount, images->Image.Handle, (ulong)images->NewLayout);

        [UnmanagedCallersOnly]
        private static void ResetQueryPool(CommandBuffer command, QueryPool pool, uint first, uint count) => Note("vkCmdResetQueryPool", command, pool.Handle, first, count);

        [UnmanagedCallersOnly]
        private static void BeginQuery(CommandBuffer command, QueryPool pool, uint query, QueryControlFlags flags) =>
            Note("vkCmdBeginQuery", command, pool.Handle, query, (ulong)flags);

        [UnmanagedCallersOnly]
        private static void EndQuery(CommandBuffer command, QueryPool pool, uint query) => Note("vkCmdEndQuery", command, pool.Handle, query);

        [UnmanagedCallersOnly]
        private static void CopyQueryPoolResults(CommandBuffer command, QueryPool pool, uint first, uint count, VkBuffer destination, ulong offset, ulong stride,
            QueryResultFlags flags) =>
            Note("vkCmdCopyQueryPoolResults", command, pool.Handle, first, count, destination.Handle, offset, stride, (ulong)flags);

        [UnmanagedCallersOnly]
        private static void WriteTimestamp2(CommandBuffer command, PipelineStageFlags2 stage, QueryPool pool, uint query) =>
            Note("vkCmdWriteTimestamp2", command, (ulong)stage, pool.Handle, query);

        [UnmanagedCallersOnly]
        private static void BeginRenderPass(CommandBuffer command, RenderPassBeginInfo* info, SubpassContents contents) =>
            Note("vkCmdBeginRenderPass", command, info->RenderPass.Handle, info->Framebuffer.Handle, info->RenderArea.Extent.Width, info->RenderArea.Extent.Height,
                info->ClearValueCount, Bits(info->PClearValues[0].Color.Float32_0), Bits(info->PClearValues[1].DepthStencil.Depth), info->PClearValues[1].DepthStencil.Stencil,
                (ulong)contents);

        [UnmanagedCallersOnly]
        private static void EndRenderPass(CommandBuffer command) => Note("vkCmdEndRenderPass", command);

        [UnmanagedCallersOnly]
        private static void EndRendering(CommandBuffer command) => Note("vkCmdEndRendering", command);

        [UnmanagedCallersOnly]
        private static void SetDepthWriteEnable(CommandBuffer command, Bool32 enable) => Note("vkCmdSetDepthWriteEnable", command, enable.Value);

        [UnmanagedCallersOnly]
        private static void SetDepthBiasEnable(CommandBuffer command, Bool32 enable) => Note("vkCmdSetDepthBiasEnable", command, enable.Value);

        [UnmanagedCallersOnly]
        private static void SetDepthBoundsTestEnable(CommandBuffer command, Bool32 enable) => Note("vkCmdSetDepthBoundsTestEnable", command, enable.Value);

        [UnmanagedCallersOnly]
        private static void SetStencilTestEnable(CommandBuffer command, Bool32 enable) => Note("vkCmdSetStencilTestEnable", command, enable.Value);

        [UnmanagedCallersOnly]
        private static void SetStencilOp(CommandBuffer command, StencilFaceFlags faces, StencilOp fail, StencilOp pass, StencilOp depthFail, CompareOp compare) =>
            Note("vkCmdSetStencilOp", command, (ulong)faces, (ulong)fail, (ulong)pass, (ulong)depthFail, (ulong)compare);

        [UnmanagedCallersOnly]
        private static void SetDepthClampRange(CommandBuffer command, DepthClampModeEXT mode, DepthClampRangeEXT* range) =>
            Note("vkCmdSetDepthClampRangeEXT", command, range == null
                ? [(ulong)mode]
                : [(ulong)mode, Bits(range->MinDepthClamp), Bits(range->MaxDepthClamp)]);

        [UnmanagedCallersOnly]
        private static void SetColorWriteEnable(CommandBuffer command, uint count, Bool32* enables)
        {
            var values = new List<ulong> { count };
            for (var index = 0; index < count; index++) values.Add(enables[index].Value);
            Note("vkCmdSetColorWriteEnableEXT", command, [.. values]);
        }

        [UnmanagedCallersOnly]
        private static void DrawMeshTasks(CommandBuffer command, uint x, uint y, uint z) => Note("vkCmdDrawMeshTasksEXT", command, x, y, z);

        [UnmanagedCallersOnly]
        private static void DrawMeshTasksIndirect(CommandBuffer command, VkBuffer buffer, ulong offset, uint count, uint stride) =>
            Note("vkCmdDrawMeshTasksIndirectEXT", command, buffer.Handle, offset, count, stride);

        [UnmanagedCallersOnly]
        private static void BeginConditionalRendering(CommandBuffer command, ConditionalRenderingBeginInfoEXT* info) =>
            Note("vkCmdBeginConditionalRenderingEXT", command, info->Buffer.Handle, info->Offset);

        [UnmanagedCallersOnly]
        private static void EndConditionalRendering(CommandBuffer command) => Note("vkCmdEndConditionalRenderingEXT", command);

        private static ulong[] Label(DebugUtilsLabelEXT* label)
        {
            var text = MemoryMarshal.CreateReadOnlySpanFromNullTerminated(label->PLabelName).ToArray().Select(character => (ulong)character);
            return [.. text, Bits(label->Color[2])];
        }

        [UnmanagedCallersOnly]
        private static void BeginDebugLabel(CommandBuffer command, DebugUtilsLabelEXT* label) => Note("vkCmdBeginDebugUtilsLabelEXT", command, Label(label));

        [UnmanagedCallersOnly]
        private static void InsertDebugLabel(CommandBuffer command, DebugUtilsLabelEXT* label) => Note("vkCmdInsertDebugUtilsLabelEXT", command, Label(label));

        [UnmanagedCallersOnly]
        private static void EndDebugLabel(CommandBuffer command) => Note("vkCmdEndDebugUtilsLabelEXT", command);

        [UnmanagedCallersOnly]
        private static void SetCheckpoint(CommandBuffer command, void* marker) => Note("vkCmdSetCheckpointNV", command, (ulong)marker);
    }
}
