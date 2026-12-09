// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.InteropServices;
using Silk.NET.Core;
using Silk.NET.Vulkan;
using VkBuffer = Silk.NET.Vulkan.Buffer;

namespace SharpEmu.Libs.Gpu.Vulkan;

// The staged Vulkan commands. Each thunk has the driver's signature: on the staged command buffer it copies its
// arguments and everything they point to into a record, otherwise it calls the driver. Replay makes the same call from
// the record. A command that is not listed here cannot be staged: resolving it fails (a test keeps
// this table in step with the vkCmd* calls in the source). A structure with a pNext chain the thunk cannot copy is made
// on the calling thread once the stream has drained.
internal static unsafe partial class StagedRecording
{
    private enum Op
    {
        Begin,
        End,
        Callback,
        BindPipeline,
        SetViewport,
        SetScissor,
        SetLineWidth,
        SetDepthBias,
        SetBlendConstants,
        SetDepthBounds,
        SetStencilCompareMask,
        SetStencilWriteMask,
        SetStencilReference,
        BindDescriptorSets,
        BindIndexBuffer,
        BindVertexBuffers,
        Draw,
        DrawIndexed,
        DrawIndirect,
        DrawIndexedIndirect,
        Dispatch,
        DispatchIndirect,
        CopyBuffer,
        CopyImage,
        BlitImage,
        CopyBufferToImage,
        CopyImageToBuffer,
        UpdateBuffer,
        FillBuffer,
        ClearColorImage,
        ClearDepthStencilImage,
        ClearAttachments,
        ResolveImage,
        PipelineBarrier,
        BeginQuery,
        EndQuery,
        ResetQueryPool,
        CopyQueryPoolResults,
        PushConstants,
        BeginRenderPass,
        EndRenderPass,
        PipelineBarrier2,
        WriteTimestamp2,
        BeginRendering,
        EndRendering,
        SetDepthTestEnable,
        SetDepthWriteEnable,
        SetDepthCompareOp,
        SetDepthBiasEnable,
        PushDescriptorSet,
        SetColorWriteEnable,
        DrawMeshTasks,
        DrawMeshTasksIndirect,
        BeginConditionalRendering,
        EndConditionalRendering,
        BeginDebugLabel,
        InsertDebugLabel,
        EndDebugLabel,
        SetCheckpoint,
        SetDepthBoundsTestEnable,
        SetStencilTestEnable,
        SetStencilOp,
        SetDepthClampRange,
        Count,
    }

    // Vulkan name and thunk per op. Begin and End are made through BeginBuffer/EndBuffer and have no thunk.
    private static readonly (Op Op, string Name, nint Thunk)[] Entries =
    [
        (Op.Begin, "vkBeginCommandBuffer", 0),
        (Op.End, "vkEndCommandBuffer", 0),
        (Op.BindPipeline, "vkCmdBindPipeline", (nint)(delegate* unmanaged<CommandBuffer, PipelineBindPoint, Pipeline, void>)&CmdBindPipeline),
        (Op.SetViewport, "vkCmdSetViewport", (nint)(delegate* unmanaged<CommandBuffer, uint, uint, Viewport*, void>)&CmdSetViewport),
        (Op.SetScissor, "vkCmdSetScissor", (nint)(delegate* unmanaged<CommandBuffer, uint, uint, Rect2D*, void>)&CmdSetScissor),
        (Op.SetLineWidth, "vkCmdSetLineWidth", (nint)(delegate* unmanaged<CommandBuffer, float, void>)&CmdSetLineWidth),
        (Op.SetDepthBias, "vkCmdSetDepthBias", (nint)(delegate* unmanaged<CommandBuffer, float, float, float, void>)&CmdSetDepthBias),
        (Op.SetBlendConstants, "vkCmdSetBlendConstants", (nint)(delegate* unmanaged<CommandBuffer, float*, void>)&CmdSetBlendConstants),
        (Op.SetDepthBounds, "vkCmdSetDepthBounds", (nint)(delegate* unmanaged<CommandBuffer, float, float, void>)&CmdSetDepthBounds),
        (Op.SetStencilCompareMask, "vkCmdSetStencilCompareMask", (nint)(delegate* unmanaged<CommandBuffer, StencilFaceFlags, uint, void>)&CmdSetStencilCompareMask),
        (Op.SetStencilWriteMask, "vkCmdSetStencilWriteMask", (nint)(delegate* unmanaged<CommandBuffer, StencilFaceFlags, uint, void>)&CmdSetStencilWriteMask),
        (Op.SetStencilReference, "vkCmdSetStencilReference", (nint)(delegate* unmanaged<CommandBuffer, StencilFaceFlags, uint, void>)&CmdSetStencilReference),
        (Op.BindDescriptorSets, "vkCmdBindDescriptorSets", (nint)(delegate* unmanaged<CommandBuffer, PipelineBindPoint, PipelineLayout, uint, uint, DescriptorSet*, uint, uint*, void>)&CmdBindDescriptorSets),
        (Op.BindIndexBuffer, "vkCmdBindIndexBuffer", (nint)(delegate* unmanaged<CommandBuffer, VkBuffer, ulong, IndexType, void>)&CmdBindIndexBuffer),
        (Op.BindVertexBuffers, "vkCmdBindVertexBuffers", (nint)(delegate* unmanaged<CommandBuffer, uint, uint, VkBuffer*, ulong*, void>)&CmdBindVertexBuffers),
        (Op.Draw, "vkCmdDraw", (nint)(delegate* unmanaged<CommandBuffer, uint, uint, uint, uint, void>)&CmdDraw),
        (Op.DrawIndexed, "vkCmdDrawIndexed", (nint)(delegate* unmanaged<CommandBuffer, uint, uint, uint, int, uint, void>)&CmdDrawIndexed),
        (Op.DrawIndirect, "vkCmdDrawIndirect", (nint)(delegate* unmanaged<CommandBuffer, VkBuffer, ulong, uint, uint, void>)&CmdDrawIndirect),
        (Op.DrawIndexedIndirect, "vkCmdDrawIndexedIndirect", (nint)(delegate* unmanaged<CommandBuffer, VkBuffer, ulong, uint, uint, void>)&CmdDrawIndexedIndirect),
        (Op.Dispatch, "vkCmdDispatch", (nint)(delegate* unmanaged<CommandBuffer, uint, uint, uint, void>)&CmdDispatch),
        (Op.DispatchIndirect, "vkCmdDispatchIndirect", (nint)(delegate* unmanaged<CommandBuffer, VkBuffer, ulong, void>)&CmdDispatchIndirect),
        (Op.CopyBuffer, "vkCmdCopyBuffer", (nint)(delegate* unmanaged<CommandBuffer, VkBuffer, VkBuffer, uint, BufferCopy*, void>)&CmdCopyBuffer),
        (Op.CopyImage, "vkCmdCopyImage", (nint)(delegate* unmanaged<CommandBuffer, Image, ImageLayout, Image, ImageLayout, uint, ImageCopy*, void>)&CmdCopyImage),
        (Op.BlitImage, "vkCmdBlitImage", (nint)(delegate* unmanaged<CommandBuffer, Image, ImageLayout, Image, ImageLayout, uint, ImageBlit*, Filter, void>)&CmdBlitImage),
        (Op.CopyBufferToImage, "vkCmdCopyBufferToImage", (nint)(delegate* unmanaged<CommandBuffer, VkBuffer, Image, ImageLayout, uint, BufferImageCopy*, void>)&CmdCopyBufferToImage),
        (Op.CopyImageToBuffer, "vkCmdCopyImageToBuffer", (nint)(delegate* unmanaged<CommandBuffer, Image, ImageLayout, VkBuffer, uint, BufferImageCopy*, void>)&CmdCopyImageToBuffer),
        (Op.UpdateBuffer, "vkCmdUpdateBuffer", (nint)(delegate* unmanaged<CommandBuffer, VkBuffer, ulong, ulong, void*, void>)&CmdUpdateBuffer),
        (Op.FillBuffer, "vkCmdFillBuffer", (nint)(delegate* unmanaged<CommandBuffer, VkBuffer, ulong, ulong, uint, void>)&CmdFillBuffer),
        (Op.ClearColorImage, "vkCmdClearColorImage", (nint)(delegate* unmanaged<CommandBuffer, Image, ImageLayout, ClearColorValue*, uint, ImageSubresourceRange*, void>)&CmdClearColorImage),
        (Op.ClearDepthStencilImage, "vkCmdClearDepthStencilImage", (nint)(delegate* unmanaged<CommandBuffer, Image, ImageLayout, ClearDepthStencilValue*, uint, ImageSubresourceRange*, void>)&CmdClearDepthStencilImage),
        (Op.ClearAttachments, "vkCmdClearAttachments", (nint)(delegate* unmanaged<CommandBuffer, uint, ClearAttachment*, uint, ClearRect*, void>)&CmdClearAttachments),
        (Op.ResolveImage, "vkCmdResolveImage", (nint)(delegate* unmanaged<CommandBuffer, Image, ImageLayout, Image, ImageLayout, uint, ImageResolve*, void>)&CmdResolveImage),
        (Op.PipelineBarrier, "vkCmdPipelineBarrier", (nint)(delegate* unmanaged<CommandBuffer, PipelineStageFlags, PipelineStageFlags, DependencyFlags, uint, MemoryBarrier*, uint, BufferMemoryBarrier*, uint, ImageMemoryBarrier*, void>)&CmdPipelineBarrier),
        (Op.BeginQuery, "vkCmdBeginQuery", (nint)(delegate* unmanaged<CommandBuffer, QueryPool, uint, QueryControlFlags, void>)&CmdBeginQuery),
        (Op.EndQuery, "vkCmdEndQuery", (nint)(delegate* unmanaged<CommandBuffer, QueryPool, uint, void>)&CmdEndQuery),
        (Op.ResetQueryPool, "vkCmdResetQueryPool", (nint)(delegate* unmanaged<CommandBuffer, QueryPool, uint, uint, void>)&CmdResetQueryPool),
        (Op.CopyQueryPoolResults, "vkCmdCopyQueryPoolResults", (nint)(delegate* unmanaged<CommandBuffer, QueryPool, uint, uint, VkBuffer, ulong, ulong, QueryResultFlags, void>)&CmdCopyQueryPoolResults),
        (Op.PushConstants, "vkCmdPushConstants", (nint)(delegate* unmanaged<CommandBuffer, PipelineLayout, ShaderStageFlags, uint, uint, void*, void>)&CmdPushConstants),
        (Op.BeginRenderPass, "vkCmdBeginRenderPass", (nint)(delegate* unmanaged<CommandBuffer, RenderPassBeginInfo*, SubpassContents, void>)&CmdBeginRenderPass),
        (Op.EndRenderPass, "vkCmdEndRenderPass", (nint)(delegate* unmanaged<CommandBuffer, void>)&CmdEndRenderPass),
        (Op.PipelineBarrier2, "vkCmdPipelineBarrier2", (nint)(delegate* unmanaged<CommandBuffer, DependencyInfo*, void>)&CmdPipelineBarrier2),
        (Op.WriteTimestamp2, "vkCmdWriteTimestamp2", (nint)(delegate* unmanaged<CommandBuffer, PipelineStageFlags2, QueryPool, uint, void>)&CmdWriteTimestamp2),
        (Op.BeginRendering, "vkCmdBeginRendering", (nint)(delegate* unmanaged<CommandBuffer, RenderingInfo*, void>)&CmdBeginRendering),
        (Op.EndRendering, "vkCmdEndRendering", (nint)(delegate* unmanaged<CommandBuffer, void>)&CmdEndRendering),
        (Op.SetDepthTestEnable, "vkCmdSetDepthTestEnable", (nint)(delegate* unmanaged<CommandBuffer, Bool32, void>)&CmdSetDepthTestEnable),
        (Op.SetDepthWriteEnable, "vkCmdSetDepthWriteEnable", (nint)(delegate* unmanaged<CommandBuffer, Bool32, void>)&CmdSetDepthWriteEnable),
        (Op.SetDepthCompareOp, "vkCmdSetDepthCompareOp", (nint)(delegate* unmanaged<CommandBuffer, CompareOp, void>)&CmdSetDepthCompareOp),
        (Op.SetDepthBiasEnable, "vkCmdSetDepthBiasEnable", (nint)(delegate* unmanaged<CommandBuffer, Bool32, void>)&CmdSetDepthBiasEnable),
        (Op.PushDescriptorSet, "vkCmdPushDescriptorSetKHR", (nint)(delegate* unmanaged<CommandBuffer, PipelineBindPoint, PipelineLayout, uint, uint, WriteDescriptorSet*, void>)&CmdPushDescriptorSet),
        (Op.SetColorWriteEnable, "vkCmdSetColorWriteEnableEXT", (nint)(delegate* unmanaged<CommandBuffer, uint, Bool32*, void>)&CmdSetColorWriteEnable),
        (Op.DrawMeshTasks, "vkCmdDrawMeshTasksEXT", (nint)(delegate* unmanaged<CommandBuffer, uint, uint, uint, void>)&CmdDrawMeshTasks),
        (Op.DrawMeshTasksIndirect, "vkCmdDrawMeshTasksIndirectEXT", (nint)(delegate* unmanaged<CommandBuffer, VkBuffer, ulong, uint, uint, void>)&CmdDrawMeshTasksIndirect),
        (Op.BeginConditionalRendering, "vkCmdBeginConditionalRenderingEXT", (nint)(delegate* unmanaged<CommandBuffer, ConditionalRenderingBeginInfoEXT*, void>)&CmdBeginConditionalRendering),
        (Op.EndConditionalRendering, "vkCmdEndConditionalRenderingEXT", (nint)(delegate* unmanaged<CommandBuffer, void>)&CmdEndConditionalRendering),
        (Op.BeginDebugLabel, "vkCmdBeginDebugUtilsLabelEXT", (nint)(delegate* unmanaged<CommandBuffer, DebugUtilsLabelEXT*, void>)&CmdBeginDebugLabel),
        (Op.InsertDebugLabel, "vkCmdInsertDebugUtilsLabelEXT", (nint)(delegate* unmanaged<CommandBuffer, DebugUtilsLabelEXT*, void>)&CmdInsertDebugLabel),
        (Op.EndDebugLabel, "vkCmdEndDebugUtilsLabelEXT", (nint)(delegate* unmanaged<CommandBuffer, void>)&CmdEndDebugLabel),
        (Op.SetCheckpoint, "vkCmdSetCheckpointNV", (nint)(delegate* unmanaged<CommandBuffer, void*, void>)&CmdSetCheckpoint),
        (Op.SetDepthBoundsTestEnable, "vkCmdSetDepthBoundsTestEnable", (nint)(delegate* unmanaged<CommandBuffer, Bool32, void>)&CmdSetDepthBoundsTestEnable),
        (Op.SetStencilTestEnable, "vkCmdSetStencilTestEnable", (nint)(delegate* unmanaged<CommandBuffer, Bool32, void>)&CmdSetStencilTestEnable),
        (Op.SetStencilOp, "vkCmdSetStencilOp", (nint)(delegate* unmanaged<CommandBuffer, StencilFaceFlags, StencilOp, StencilOp, StencilOp, CompareOp, void>)&CmdSetStencilOp),
        (Op.SetDepthClampRange, "vkCmdSetDepthClampRangeEXT", (nint)(delegate* unmanaged<CommandBuffer, DepthClampModeEXT, DepthClampRangeEXT*, void>)&CmdSetDepthClampRange),
    ];

    private static readonly Dictionary<string, Op> OpsByName = Entries.ToDictionary(entry => entry.Name, entry => entry.Op);
    private static readonly nint[] Thunks = BuildThunks();
    private static readonly nint[] s_real = new nint[(int)Op.Count];
    private static nint s_realGetDeviceProcAddr;
    private static int _boundCommands;

    // The Vulkan command names the stream stages (tests compare them with the calls in the source).
    internal static IEnumerable<string> StagedCommandNames => Entries.Where(entry => entry.Thunk != 0).Select(entry => entry.Name);

    private static nint[] BuildThunks()
    {
        var thunks = new nint[(int)Op.Count];
        foreach (var entry in Entries)
        {
            thunks[(int)entry.Op] = entry.Thunk;
        }

        return thunks;
    }

    private static void Bind(Func<string, nint> realCommand, nint realGetDeviceProcAddr)
    {
        var bound = 0;
        foreach (var entry in Entries)
        {
            var address = realCommand(entry.Name);
            s_real[(int)entry.Op] = address;
            if (address != 0 && entry.Thunk != 0)
            {
                bound++;
            }
        }

        if (s_real[(int)Op.Begin] == 0 || s_real[(int)Op.End] == 0)
        {
            throw new InvalidOperationException("Staged recording: the driver has no vkBeginCommandBuffer/vkEndCommandBuffer.");
        }

        s_realGetDeviceProcAddr = realGetDeviceProcAddr;
        _boundCommands = bound;
    }

    private enum Resolution
    {
        NotStaged,
        Resolved,
        Unsupported,
    }

    private static Resolution Resolve(string name, out nint address)
    {
        address = 0;
        if (name == "vkGetDeviceProcAddr" && s_realGetDeviceProcAddr != 0)
        {
            address = (nint)(delegate* unmanaged<Device, byte*, nint>)&GetDeviceProcAddr;
            return Resolution.Resolved;
        }

        if (OpsByName.TryGetValue(name, out var op) && Thunks[(int)op] != 0)
        {
            // A command the device does not have resolves to nothing, as it would without the stream.
            if (s_real[(int)op] == 0)
            {
                return Resolution.NotStaged;
            }

            address = Thunks[(int)op];
            return Resolution.Resolved;
        }

        return name.StartsWith("vkCmd", StringComparison.Ordinal) ? Resolution.Unsupported : Resolution.NotStaged;
    }

    private static string UnsupportedMessage(string name) =>
        $"Staged recording cannot stage {name}: add it to StagedRecording.Commands.cs.";

    private static bool TryResolve(string name, out nint address) => Resolve(name, out address) switch
    {
        Resolution.Resolved => true,
        Resolution.Unsupported => throw new InvalidOperationException(UnsupportedMessage(name)),
        _ => false,
    };

    [UnmanagedCallersOnly]
    private static nint GetDeviceProcAddr(Device device, byte* name)
    {
        var text = Marshal.PtrToStringUTF8((nint)name) ?? string.Empty;
        switch (Resolve(text, out var address))
        {
            case Resolution.Resolved:
                return address;
            case Resolution.Unsupported:
                Environment.FailFast(UnsupportedMessage(text));
                return 0;
            default:
                return ((delegate* unmanaged<Device, byte*, nint>)s_realGetDeviceProcAddr)(device, name);
        }
    }

    private static bool Staged(CommandBuffer command) => command.Handle == s_staged;

    private static ulong* Args(Op op, CommandBuffer command, int count, int arrayBytes = 0) =>
        s_recorder!.Write(op, command.Handle, count, arrayBytes);

    private static void Publish() => s_recorder!.Publish(urgent: false);

    private static int Bytes<T>(uint count) where T : unmanaged => (int)(((ulong)sizeof(T) * count + 7) & ~7UL);

    // Copies arrays into the record after its arguments.
    private ref struct Arrays(ulong* args, int argumentCount)
    {
        private byte* _next = (byte*)(args + argumentCount);

        public T* Copy<T>(T* source, uint count) where T : unmanaged
        {
            if (source == null || count == 0)
            {
                return null;
            }

            var target = (T*)_next;
            // Most arrays hold one to a few elements: element copies cost less than a memmove call.
            if (count <= 8)
            {
                for (var index = 0u; index < count; index++)
                {
                    target[index] = source[index];
                }
            }
            else
            {
                var bytes = (long)sizeof(T) * count;
                System.Buffer.MemoryCopy(source, target, bytes, bytes);
            }

            _next += Bytes<T>(count);
            return target;
        }
    }

    // A call the stream cannot hold: it is made here once the record thread has made every earlier one.
    private static void Drain()
    {
        s_recorder!.WaitIdle();
    }

    [UnmanagedCallersOnly]
    private static void CmdBindPipeline(CommandBuffer command, PipelineBindPoint bindPoint, Pipeline pipeline)
    {
        if (!Staged(command))
        {
            ((delegate* unmanaged<CommandBuffer, PipelineBindPoint, Pipeline, void>)s_real[(int)Op.BindPipeline])(command, bindPoint, pipeline);
            return;
        }

        var args = Args(Op.BindPipeline, command, 2);
        args[0] = (ulong)bindPoint;
        args[1] = pipeline.Handle;
        Publish();
    }

    [UnmanagedCallersOnly]
    private static void CmdSetViewport(CommandBuffer command, uint first, uint count, Viewport* viewports)
    {
        if (!Staged(command))
        {
            ((delegate* unmanaged<CommandBuffer, uint, uint, Viewport*, void>)s_real[(int)Op.SetViewport])(command, first, count, viewports);
            return;
        }

        var args = Args(Op.SetViewport, command, 3, Bytes<Viewport>(count));
        var arrays = new Arrays(args, 3);
        args[0] = first;
        args[1] = count;
        args[2] = (ulong)arrays.Copy(viewports, count);
        Publish();
    }

    [UnmanagedCallersOnly]
    private static void CmdSetScissor(CommandBuffer command, uint first, uint count, Rect2D* scissors)
    {
        if (!Staged(command))
        {
            ((delegate* unmanaged<CommandBuffer, uint, uint, Rect2D*, void>)s_real[(int)Op.SetScissor])(command, first, count, scissors);
            return;
        }

        var args = Args(Op.SetScissor, command, 3, Bytes<Rect2D>(count));
        var arrays = new Arrays(args, 3);
        args[0] = first;
        args[1] = count;
        args[2] = (ulong)arrays.Copy(scissors, count);
        Publish();
    }

    [UnmanagedCallersOnly]
    private static void CmdSetLineWidth(CommandBuffer command, float width)
    {
        if (!Staged(command))
        {
            ((delegate* unmanaged<CommandBuffer, float, void>)s_real[(int)Op.SetLineWidth])(command, width);
            return;
        }

        var args = Args(Op.SetLineWidth, command, 1);
        args[0] = BitConverter.SingleToUInt32Bits(width);
        Publish();
    }

    [UnmanagedCallersOnly]
    private static void CmdSetDepthBias(CommandBuffer command, float constantFactor, float clamp, float slopeFactor)
    {
        if (!Staged(command))
        {
            ((delegate* unmanaged<CommandBuffer, float, float, float, void>)s_real[(int)Op.SetDepthBias])(command, constantFactor, clamp, slopeFactor);
            return;
        }

        var args = Args(Op.SetDepthBias, command, 3);
        args[0] = BitConverter.SingleToUInt32Bits(constantFactor);
        args[1] = BitConverter.SingleToUInt32Bits(clamp);
        args[2] = BitConverter.SingleToUInt32Bits(slopeFactor);
        Publish();
    }

    [UnmanagedCallersOnly]
    private static void CmdSetBlendConstants(CommandBuffer command, float* constants)
    {
        if (!Staged(command))
        {
            ((delegate* unmanaged<CommandBuffer, float*, void>)s_real[(int)Op.SetBlendConstants])(command, constants);
            return;
        }

        var args = Args(Op.SetBlendConstants, command, 1, Bytes<float>(4));
        var arrays = new Arrays(args, 1);
        args[0] = (ulong)arrays.Copy(constants, 4);
        Publish();
    }

    [UnmanagedCallersOnly]
    private static void CmdSetDepthBounds(CommandBuffer command, float minimum, float maximum)
    {
        if (!Staged(command))
        {
            ((delegate* unmanaged<CommandBuffer, float, float, void>)s_real[(int)Op.SetDepthBounds])(command, minimum, maximum);
            return;
        }

        var args = Args(Op.SetDepthBounds, command, 2);
        args[0] = BitConverter.SingleToUInt32Bits(minimum);
        args[1] = BitConverter.SingleToUInt32Bits(maximum);
        Publish();
    }

    private static void StencilValue(Op op, CommandBuffer command, StencilFaceFlags faces, uint value)
    {
        if (!Staged(command))
        {
            ((delegate* unmanaged<CommandBuffer, StencilFaceFlags, uint, void>)s_real[(int)op])(command, faces, value);
            return;
        }

        var args = Args(op, command, 2);
        args[0] = (ulong)faces;
        args[1] = value;
        Publish();
    }

    [UnmanagedCallersOnly]
    private static void CmdSetStencilCompareMask(CommandBuffer command, StencilFaceFlags faces, uint mask) =>
        StencilValue(Op.SetStencilCompareMask, command, faces, mask);

    [UnmanagedCallersOnly]
    private static void CmdSetStencilWriteMask(CommandBuffer command, StencilFaceFlags faces, uint mask) =>
        StencilValue(Op.SetStencilWriteMask, command, faces, mask);

    [UnmanagedCallersOnly]
    private static void CmdSetStencilReference(CommandBuffer command, StencilFaceFlags faces, uint reference) =>
        StencilValue(Op.SetStencilReference, command, faces, reference);

    [UnmanagedCallersOnly]
    private static void CmdBindDescriptorSets(CommandBuffer command, PipelineBindPoint bindPoint, PipelineLayout layout, uint firstSet, uint setCount,
        DescriptorSet* sets, uint dynamicOffsetCount, uint* dynamicOffsets)
    {
        if (!Staged(command))
        {
            ((delegate* unmanaged<CommandBuffer, PipelineBindPoint, PipelineLayout, uint, uint, DescriptorSet*, uint, uint*, void>)s_real[(int)Op.BindDescriptorSets])(
                command, bindPoint, layout, firstSet, setCount, sets, dynamicOffsetCount, dynamicOffsets);
            return;
        }

        var args = Args(Op.BindDescriptorSets, command, 7, Bytes<DescriptorSet>(setCount) + Bytes<uint>(dynamicOffsetCount));
        var arrays = new Arrays(args, 7);
        args[0] = (ulong)bindPoint;
        args[1] = layout.Handle;
        args[2] = firstSet;
        args[3] = setCount;
        args[4] = (ulong)arrays.Copy(sets, setCount);
        args[5] = dynamicOffsetCount;
        args[6] = (ulong)arrays.Copy(dynamicOffsets, dynamicOffsetCount);
        Publish();
    }

    [UnmanagedCallersOnly]
    private static void CmdBindIndexBuffer(CommandBuffer command, VkBuffer buffer, ulong offset, IndexType indexType)
    {
        if (!Staged(command))
        {
            ((delegate* unmanaged<CommandBuffer, VkBuffer, ulong, IndexType, void>)s_real[(int)Op.BindIndexBuffer])(command, buffer, offset, indexType);
            return;
        }

        var args = Args(Op.BindIndexBuffer, command, 3);
        args[0] = buffer.Handle;
        args[1] = offset;
        args[2] = (ulong)indexType;
        Publish();
    }

    [UnmanagedCallersOnly]
    private static void CmdBindVertexBuffers(CommandBuffer command, uint firstBinding, uint bindingCount, VkBuffer* buffers, ulong* offsets)
    {
        if (!Staged(command))
        {
            ((delegate* unmanaged<CommandBuffer, uint, uint, VkBuffer*, ulong*, void>)s_real[(int)Op.BindVertexBuffers])(command, firstBinding, bindingCount, buffers, offsets);
            return;
        }

        var args = Args(Op.BindVertexBuffers, command, 4, Bytes<VkBuffer>(bindingCount) + Bytes<ulong>(bindingCount));
        var arrays = new Arrays(args, 4);
        args[0] = firstBinding;
        args[1] = bindingCount;
        args[2] = (ulong)arrays.Copy(buffers, bindingCount);
        args[3] = (ulong)arrays.Copy(offsets, bindingCount);
        Publish();
    }

    [UnmanagedCallersOnly]
    private static void CmdDraw(CommandBuffer command, uint vertexCount, uint instanceCount, uint firstVertex, uint firstInstance)
    {
        if (!Staged(command))
        {
            ((delegate* unmanaged<CommandBuffer, uint, uint, uint, uint, void>)s_real[(int)Op.Draw])(command, vertexCount, instanceCount, firstVertex, firstInstance);
            return;
        }

        var args = Args(Op.Draw, command, 4);
        args[0] = vertexCount;
        args[1] = instanceCount;
        args[2] = firstVertex;
        args[3] = firstInstance;
        Publish();
    }

    [UnmanagedCallersOnly]
    private static void CmdDrawIndexed(CommandBuffer command, uint indexCount, uint instanceCount, uint firstIndex, int vertexOffset, uint firstInstance)
    {
        if (!Staged(command))
        {
            ((delegate* unmanaged<CommandBuffer, uint, uint, uint, int, uint, void>)s_real[(int)Op.DrawIndexed])(command, indexCount, instanceCount, firstIndex, vertexOffset, firstInstance);
            return;
        }

        var args = Args(Op.DrawIndexed, command, 5);
        args[0] = indexCount;
        args[1] = instanceCount;
        args[2] = firstIndex;
        args[3] = unchecked((uint)vertexOffset);
        args[4] = firstInstance;
        Publish();
    }

    // vkCmdDrawIndirect, vkCmdDrawIndexedIndirect and vkCmdDrawMeshTasksIndirectEXT share a signature.
    private static void BufferDraw(Op op, CommandBuffer command, VkBuffer buffer, ulong offset, uint drawCount, uint stride)
    {
        if (!Staged(command))
        {
            ((delegate* unmanaged<CommandBuffer, VkBuffer, ulong, uint, uint, void>)s_real[(int)op])(command, buffer, offset, drawCount, stride);
            return;
        }

        var args = Args(op, command, 4);
        args[0] = buffer.Handle;
        args[1] = offset;
        args[2] = drawCount;
        args[3] = stride;
        Publish();
    }

    [UnmanagedCallersOnly]
    private static void CmdDrawIndirect(CommandBuffer command, VkBuffer buffer, ulong offset, uint drawCount, uint stride) =>
        BufferDraw(Op.DrawIndirect, command, buffer, offset, drawCount, stride);

    [UnmanagedCallersOnly]
    private static void CmdDrawIndexedIndirect(CommandBuffer command, VkBuffer buffer, ulong offset, uint drawCount, uint stride) =>
        BufferDraw(Op.DrawIndexedIndirect, command, buffer, offset, drawCount, stride);

    [UnmanagedCallersOnly]
    private static void CmdDrawMeshTasksIndirect(CommandBuffer command, VkBuffer buffer, ulong offset, uint drawCount, uint stride) =>
        BufferDraw(Op.DrawMeshTasksIndirect, command, buffer, offset, drawCount, stride);

    // vkCmdDispatch and vkCmdDrawMeshTasksEXT share a signature.
    private static void Groups(Op op, CommandBuffer command, uint x, uint y, uint z)
    {
        if (!Staged(command))
        {
            ((delegate* unmanaged<CommandBuffer, uint, uint, uint, void>)s_real[(int)op])(command, x, y, z);
            return;
        }

        var args = Args(op, command, 3);
        args[0] = x;
        args[1] = y;
        args[2] = z;
        Publish();
    }

    [UnmanagedCallersOnly]
    private static void CmdDispatch(CommandBuffer command, uint x, uint y, uint z) => Groups(Op.Dispatch, command, x, y, z);

    [UnmanagedCallersOnly]
    private static void CmdDrawMeshTasks(CommandBuffer command, uint x, uint y, uint z) => Groups(Op.DrawMeshTasks, command, x, y, z);

    [UnmanagedCallersOnly]
    private static void CmdDispatchIndirect(CommandBuffer command, VkBuffer buffer, ulong offset)
    {
        if (!Staged(command))
        {
            ((delegate* unmanaged<CommandBuffer, VkBuffer, ulong, void>)s_real[(int)Op.DispatchIndirect])(command, buffer, offset);
            return;
        }

        var args = Args(Op.DispatchIndirect, command, 2);
        args[0] = buffer.Handle;
        args[1] = offset;
        Publish();
    }

    [UnmanagedCallersOnly]
    private static void CmdCopyBuffer(CommandBuffer command, VkBuffer source, VkBuffer destination, uint regionCount, BufferCopy* regions)
    {
        if (!Staged(command))
        {
            ((delegate* unmanaged<CommandBuffer, VkBuffer, VkBuffer, uint, BufferCopy*, void>)s_real[(int)Op.CopyBuffer])(command, source, destination, regionCount, regions);
            return;
        }

        var args = Args(Op.CopyBuffer, command, 4, Bytes<BufferCopy>(regionCount));
        var arrays = new Arrays(args, 4);
        args[0] = source.Handle;
        args[1] = destination.Handle;
        args[2] = regionCount;
        args[3] = (ulong)arrays.Copy(regions, regionCount);
        Publish();
    }

    // vkCmdCopyImage and vkCmdResolveImage share a shape: two images, two layouts and a region array.
    private static void ImageToImage<T>(Op op, CommandBuffer command, Image source, ImageLayout sourceLayout, Image destination,
        ImageLayout destinationLayout, uint regionCount, T* regions) where T : unmanaged
    {
        if (!Staged(command))
        {
            ((delegate* unmanaged<CommandBuffer, Image, ImageLayout, Image, ImageLayout, uint, T*, void>)s_real[(int)op])(
                command, source, sourceLayout, destination, destinationLayout, regionCount, regions);
            return;
        }

        var args = Args(op, command, 6, Bytes<T>(regionCount));
        var arrays = new Arrays(args, 6);
        args[0] = source.Handle;
        args[1] = (ulong)sourceLayout;
        args[2] = destination.Handle;
        args[3] = (ulong)destinationLayout;
        args[4] = regionCount;
        args[5] = (ulong)arrays.Copy(regions, regionCount);
        Publish();
    }

    [UnmanagedCallersOnly]
    private static void CmdCopyImage(CommandBuffer command, Image source, ImageLayout sourceLayout, Image destination, ImageLayout destinationLayout,
        uint regionCount, ImageCopy* regions) =>
        ImageToImage(Op.CopyImage, command, source, sourceLayout, destination, destinationLayout, regionCount, regions);

    [UnmanagedCallersOnly]
    private static void CmdResolveImage(CommandBuffer command, Image source, ImageLayout sourceLayout, Image destination, ImageLayout destinationLayout,
        uint regionCount, ImageResolve* regions) =>
        ImageToImage(Op.ResolveImage, command, source, sourceLayout, destination, destinationLayout, regionCount, regions);

    [UnmanagedCallersOnly]
    private static void CmdBlitImage(CommandBuffer command, Image source, ImageLayout sourceLayout, Image destination, ImageLayout destinationLayout,
        uint regionCount, ImageBlit* regions, Filter filter)
    {
        if (!Staged(command))
        {
            ((delegate* unmanaged<CommandBuffer, Image, ImageLayout, Image, ImageLayout, uint, ImageBlit*, Filter, void>)s_real[(int)Op.BlitImage])(
                command, source, sourceLayout, destination, destinationLayout, regionCount, regions, filter);
            return;
        }

        var args = Args(Op.BlitImage, command, 7, Bytes<ImageBlit>(regionCount));
        var arrays = new Arrays(args, 7);
        args[0] = source.Handle;
        args[1] = (ulong)sourceLayout;
        args[2] = destination.Handle;
        args[3] = (ulong)destinationLayout;
        args[4] = regionCount;
        args[5] = (ulong)arrays.Copy(regions, regionCount);
        args[6] = (ulong)filter;
        Publish();
    }

    [UnmanagedCallersOnly]
    private static void CmdCopyBufferToImage(CommandBuffer command, VkBuffer source, Image destination, ImageLayout layout, uint regionCount, BufferImageCopy* regions)
    {
        if (!Staged(command))
        {
            ((delegate* unmanaged<CommandBuffer, VkBuffer, Image, ImageLayout, uint, BufferImageCopy*, void>)s_real[(int)Op.CopyBufferToImage])(
                command, source, destination, layout, regionCount, regions);
            return;
        }

        var args = Args(Op.CopyBufferToImage, command, 5, Bytes<BufferImageCopy>(regionCount));
        var arrays = new Arrays(args, 5);
        args[0] = source.Handle;
        args[1] = destination.Handle;
        args[2] = (ulong)layout;
        args[3] = regionCount;
        args[4] = (ulong)arrays.Copy(regions, regionCount);
        Publish();
    }

    [UnmanagedCallersOnly]
    private static void CmdCopyImageToBuffer(CommandBuffer command, Image source, ImageLayout layout, VkBuffer destination, uint regionCount, BufferImageCopy* regions)
    {
        if (!Staged(command))
        {
            ((delegate* unmanaged<CommandBuffer, Image, ImageLayout, VkBuffer, uint, BufferImageCopy*, void>)s_real[(int)Op.CopyImageToBuffer])(
                command, source, layout, destination, regionCount, regions);
            return;
        }

        var args = Args(Op.CopyImageToBuffer, command, 5, Bytes<BufferImageCopy>(regionCount));
        var arrays = new Arrays(args, 5);
        args[0] = source.Handle;
        args[1] = (ulong)layout;
        args[2] = destination.Handle;
        args[3] = regionCount;
        args[4] = (ulong)arrays.Copy(regions, regionCount);
        Publish();
    }

    [UnmanagedCallersOnly]
    private static void CmdUpdateBuffer(CommandBuffer command, VkBuffer buffer, ulong offset, ulong size, void* data)
    {
        if (!Staged(command))
        {
            ((delegate* unmanaged<CommandBuffer, VkBuffer, ulong, ulong, void*, void>)s_real[(int)Op.UpdateBuffer])(command, buffer, offset, size, data);
            return;
        }

        // vkCmdUpdateBuffer takes at most 65536 bytes.
        var args = Args(Op.UpdateBuffer, command, 4, Bytes<byte>((uint)size));
        var arrays = new Arrays(args, 4);
        args[0] = buffer.Handle;
        args[1] = offset;
        args[2] = size;
        args[3] = (ulong)arrays.Copy((byte*)data, (uint)size);
        Publish();
    }

    [UnmanagedCallersOnly]
    private static void CmdFillBuffer(CommandBuffer command, VkBuffer buffer, ulong offset, ulong size, uint data)
    {
        if (!Staged(command))
        {
            ((delegate* unmanaged<CommandBuffer, VkBuffer, ulong, ulong, uint, void>)s_real[(int)Op.FillBuffer])(command, buffer, offset, size, data);
            return;
        }

        var args = Args(Op.FillBuffer, command, 4);
        args[0] = buffer.Handle;
        args[1] = offset;
        args[2] = size;
        args[3] = data;
        Publish();
    }

    // vkCmdClearColorImage and vkCmdClearDepthStencilImage: one value and the ranges it clears.
    private static void ClearImage<T>(Op op, CommandBuffer command, Image image, ImageLayout layout, T* value, uint rangeCount, ImageSubresourceRange* ranges)
        where T : unmanaged
    {
        if (!Staged(command))
        {
            ((delegate* unmanaged<CommandBuffer, Image, ImageLayout, T*, uint, ImageSubresourceRange*, void>)s_real[(int)op])(command, image, layout, value, rangeCount, ranges);
            return;
        }

        var args = Args(op, command, 5, Bytes<T>(1) + Bytes<ImageSubresourceRange>(rangeCount));
        var arrays = new Arrays(args, 5);
        args[0] = image.Handle;
        args[1] = (ulong)layout;
        args[2] = (ulong)arrays.Copy(value, 1);
        args[3] = rangeCount;
        args[4] = (ulong)arrays.Copy(ranges, rangeCount);
        Publish();
    }

    [UnmanagedCallersOnly]
    private static void CmdClearColorImage(CommandBuffer command, Image image, ImageLayout layout, ClearColorValue* color, uint rangeCount, ImageSubresourceRange* ranges) =>
        ClearImage(Op.ClearColorImage, command, image, layout, color, rangeCount, ranges);

    [UnmanagedCallersOnly]
    private static void CmdClearDepthStencilImage(CommandBuffer command, Image image, ImageLayout layout, ClearDepthStencilValue* value, uint rangeCount,
        ImageSubresourceRange* ranges) =>
        ClearImage(Op.ClearDepthStencilImage, command, image, layout, value, rangeCount, ranges);

    [UnmanagedCallersOnly]
    private static void CmdClearAttachments(CommandBuffer command, uint attachmentCount, ClearAttachment* attachments, uint rectCount, ClearRect* rects)
    {
        if (!Staged(command))
        {
            ((delegate* unmanaged<CommandBuffer, uint, ClearAttachment*, uint, ClearRect*, void>)s_real[(int)Op.ClearAttachments])(command, attachmentCount, attachments, rectCount, rects);
            return;
        }

        var args = Args(Op.ClearAttachments, command, 4, Bytes<ClearAttachment>(attachmentCount) + Bytes<ClearRect>(rectCount));
        var arrays = new Arrays(args, 4);
        args[0] = attachmentCount;
        args[1] = (ulong)arrays.Copy(attachments, attachmentCount);
        args[2] = rectCount;
        args[3] = (ulong)arrays.Copy(rects, rectCount);
        Publish();
    }

    // Every extensible Vulkan structure starts with sType and pNext, so pNext is the pointer at offset 8.
    private static bool AnyNext<T>(T* items, uint count) where T : unmanaged
    {
        for (var index = 0u; items != null && index < count; index++)
        {
            if (*(void**)((byte*)(items + index) + sizeof(nint)) != null)
            {
                return true;
            }
        }

        return false;
    }

    [UnmanagedCallersOnly]
    private static void CmdPipelineBarrier(CommandBuffer command, PipelineStageFlags sourceStages, PipelineStageFlags destinationStages, DependencyFlags dependencyFlags,
        uint memoryBarrierCount, MemoryBarrier* memoryBarriers, uint bufferBarrierCount, BufferMemoryBarrier* bufferBarriers,
        uint imageBarrierCount, ImageMemoryBarrier* imageBarriers)
    {
        var staged = Staged(command);
        if (staged &&
            (AnyNext(memoryBarriers, memoryBarrierCount) || AnyNext(bufferBarriers, bufferBarrierCount) || AnyNext(imageBarriers, imageBarrierCount)))
        {
            Drain();
            staged = false;
        }

        if (!staged)
        {
            ((delegate* unmanaged<CommandBuffer, PipelineStageFlags, PipelineStageFlags, DependencyFlags, uint, MemoryBarrier*, uint, BufferMemoryBarrier*, uint, ImageMemoryBarrier*, void>)
                s_real[(int)Op.PipelineBarrier])(command, sourceStages, destinationStages, dependencyFlags, memoryBarrierCount, memoryBarriers,
                bufferBarrierCount, bufferBarriers, imageBarrierCount, imageBarriers);
            return;
        }

        var args = Args(Op.PipelineBarrier, command, 9,
            Bytes<MemoryBarrier>(memoryBarrierCount) + Bytes<BufferMemoryBarrier>(bufferBarrierCount) + Bytes<ImageMemoryBarrier>(imageBarrierCount));
        var arrays = new Arrays(args, 9);
        args[0] = (ulong)sourceStages;
        args[1] = (ulong)destinationStages;
        args[2] = (ulong)dependencyFlags;
        args[3] = memoryBarrierCount;
        args[4] = (ulong)arrays.Copy(memoryBarriers, memoryBarrierCount);
        args[5] = bufferBarrierCount;
        args[6] = (ulong)arrays.Copy(bufferBarriers, bufferBarrierCount);
        args[7] = imageBarrierCount;
        args[8] = (ulong)arrays.Copy(imageBarriers, imageBarrierCount);
        Publish();
    }

    [UnmanagedCallersOnly]
    private static void CmdBeginQuery(CommandBuffer command, QueryPool pool, uint query, QueryControlFlags flags)
    {
        if (!Staged(command))
        {
            ((delegate* unmanaged<CommandBuffer, QueryPool, uint, QueryControlFlags, void>)s_real[(int)Op.BeginQuery])(command, pool, query, flags);
            return;
        }

        var args = Args(Op.BeginQuery, command, 3);
        args[0] = pool.Handle;
        args[1] = query;
        args[2] = (ulong)flags;
        Publish();
    }

    [UnmanagedCallersOnly]
    private static void CmdEndQuery(CommandBuffer command, QueryPool pool, uint query)
    {
        if (!Staged(command))
        {
            ((delegate* unmanaged<CommandBuffer, QueryPool, uint, void>)s_real[(int)Op.EndQuery])(command, pool, query);
            return;
        }

        var args = Args(Op.EndQuery, command, 2);
        args[0] = pool.Handle;
        args[1] = query;
        Publish();
    }

    [UnmanagedCallersOnly]
    private static void CmdResetQueryPool(CommandBuffer command, QueryPool pool, uint firstQuery, uint queryCount)
    {
        if (!Staged(command))
        {
            ((delegate* unmanaged<CommandBuffer, QueryPool, uint, uint, void>)s_real[(int)Op.ResetQueryPool])(command, pool, firstQuery, queryCount);
            return;
        }

        var args = Args(Op.ResetQueryPool, command, 3);
        args[0] = pool.Handle;
        args[1] = firstQuery;
        args[2] = queryCount;
        Publish();
    }

    [UnmanagedCallersOnly]
    private static void CmdCopyQueryPoolResults(CommandBuffer command, QueryPool pool, uint firstQuery, uint queryCount, VkBuffer destination, ulong offset,
        ulong stride, QueryResultFlags flags)
    {
        if (!Staged(command))
        {
            ((delegate* unmanaged<CommandBuffer, QueryPool, uint, uint, VkBuffer, ulong, ulong, QueryResultFlags, void>)s_real[(int)Op.CopyQueryPoolResults])(
                command, pool, firstQuery, queryCount, destination, offset, stride, flags);
            return;
        }

        var args = Args(Op.CopyQueryPoolResults, command, 7);
        args[0] = pool.Handle;
        args[1] = firstQuery;
        args[2] = queryCount;
        args[3] = destination.Handle;
        args[4] = offset;
        args[5] = stride;
        args[6] = (ulong)flags;
        Publish();
    }

    [UnmanagedCallersOnly]
    private static void CmdPushConstants(CommandBuffer command, PipelineLayout layout, ShaderStageFlags stages, uint offset, uint size, void* values)
    {
        if (!Staged(command))
        {
            ((delegate* unmanaged<CommandBuffer, PipelineLayout, ShaderStageFlags, uint, uint, void*, void>)s_real[(int)Op.PushConstants])(command, layout, stages, offset, size, values);
            return;
        }

        var args = Args(Op.PushConstants, command, 5, Bytes<byte>(size));
        var arrays = new Arrays(args, 5);
        args[0] = layout.Handle;
        args[1] = (ulong)stages;
        args[2] = offset;
        args[3] = size;
        args[4] = (ulong)arrays.Copy((byte*)values, size);
        Publish();
    }

    [UnmanagedCallersOnly]
    private static void CmdBeginRenderPass(CommandBuffer command, RenderPassBeginInfo* info, SubpassContents contents)
    {
        var staged = Staged(command);
        if (staged && info->PNext != null)
        {
            Drain();
            staged = false;
        }

        if (!staged)
        {
            ((delegate* unmanaged<CommandBuffer, RenderPassBeginInfo*, SubpassContents, void>)s_real[(int)Op.BeginRenderPass])(command, info, contents);
            return;
        }

        var args = Args(Op.BeginRenderPass, command, 2, Bytes<RenderPassBeginInfo>(1) + Bytes<ClearValue>(info->ClearValueCount));
        var arrays = new Arrays(args, 2);
        var copy = arrays.Copy(info, 1);
        copy->PClearValues = arrays.Copy(info->PClearValues, info->ClearValueCount);
        args[0] = (ulong)copy;
        args[1] = (ulong)contents;
        Publish();
    }

    // vkCmdEndRenderPass, vkCmdEndRendering, vkCmdEndConditionalRenderingEXT and vkCmdEndDebugUtilsLabelEXT take only the buffer.
    private static void Bare(Op op, CommandBuffer command)
    {
        if (!Staged(command))
        {
            ((delegate* unmanaged<CommandBuffer, void>)s_real[(int)op])(command);
            return;
        }

        Args(op, command, 0);
        Publish();
    }

    [UnmanagedCallersOnly]
    private static void CmdEndRenderPass(CommandBuffer command) => Bare(Op.EndRenderPass, command);

    [UnmanagedCallersOnly]
    private static void CmdEndRendering(CommandBuffer command) => Bare(Op.EndRendering, command);

    [UnmanagedCallersOnly]
    private static void CmdEndConditionalRendering(CommandBuffer command) => Bare(Op.EndConditionalRendering, command);

    [UnmanagedCallersOnly]
    private static void CmdEndDebugLabel(CommandBuffer command) => Bare(Op.EndDebugLabel, command);

    [UnmanagedCallersOnly]
    private static void CmdPipelineBarrier2(CommandBuffer command, DependencyInfo* info)
    {
        var staged = Staged(command);
        if (staged && (info->PNext != null || AnyNext(info->PMemoryBarriers, info->MemoryBarrierCount) ||
            AnyNext(info->PBufferMemoryBarriers, info->BufferMemoryBarrierCount) || AnyNext(info->PImageMemoryBarriers, info->ImageMemoryBarrierCount)))
        {
            Drain();
            staged = false;
        }

        if (!staged)
        {
            ((delegate* unmanaged<CommandBuffer, DependencyInfo*, void>)s_real[(int)Op.PipelineBarrier2])(command, info);
            return;
        }

        var args = Args(Op.PipelineBarrier2, command, 1, Bytes<DependencyInfo>(1) + Bytes<MemoryBarrier2>(info->MemoryBarrierCount) +
            Bytes<BufferMemoryBarrier2>(info->BufferMemoryBarrierCount) + Bytes<ImageMemoryBarrier2>(info->ImageMemoryBarrierCount));
        var arrays = new Arrays(args, 1);
        var copy = arrays.Copy(info, 1);
        copy->PMemoryBarriers = arrays.Copy(info->PMemoryBarriers, info->MemoryBarrierCount);
        copy->PBufferMemoryBarriers = arrays.Copy(info->PBufferMemoryBarriers, info->BufferMemoryBarrierCount);
        copy->PImageMemoryBarriers = arrays.Copy(info->PImageMemoryBarriers, info->ImageMemoryBarrierCount);
        args[0] = (ulong)copy;
        Publish();
    }

    [UnmanagedCallersOnly]
    private static void CmdWriteTimestamp2(CommandBuffer command, PipelineStageFlags2 stage, QueryPool pool, uint query)
    {
        if (!Staged(command))
        {
            ((delegate* unmanaged<CommandBuffer, PipelineStageFlags2, QueryPool, uint, void>)s_real[(int)Op.WriteTimestamp2])(command, stage, pool, query);
            return;
        }

        var args = Args(Op.WriteTimestamp2, command, 3);
        args[0] = (ulong)stage;
        args[1] = pool.Handle;
        args[2] = query;
        Publish();
    }

    [UnmanagedCallersOnly]
    private static void CmdBeginRendering(CommandBuffer command, RenderingInfo* info)
    {
        var staged = Staged(command);
        if (staged && (info->PNext != null || AnyNext(info->PColorAttachments, info->ColorAttachmentCount) ||
            AnyNext(info->PDepthAttachment, 1) || AnyNext(info->PStencilAttachment, 1)))
        {
            Drain();
            staged = false;
        }

        if (!staged)
        {
            ((delegate* unmanaged<CommandBuffer, RenderingInfo*, void>)s_real[(int)Op.BeginRendering])(command, info);
            return;
        }

        var args = Args(Op.BeginRendering, command, 1, Bytes<RenderingInfo>(1) + Bytes<RenderingAttachmentInfo>(info->ColorAttachmentCount) +
            Bytes<RenderingAttachmentInfo>(info->PDepthAttachment != null ? 1u : 0u) + Bytes<RenderingAttachmentInfo>(info->PStencilAttachment != null ? 1u : 0u));
        var arrays = new Arrays(args, 1);
        var copy = arrays.Copy(info, 1);
        copy->PColorAttachments = arrays.Copy(info->PColorAttachments, info->ColorAttachmentCount);
        copy->PDepthAttachment = arrays.Copy(info->PDepthAttachment, 1);
        copy->PStencilAttachment = arrays.Copy(info->PStencilAttachment, 1);
        args[0] = (ulong)copy;
        Publish();
    }

    // vkCmdSetDepthTestEnable, vkCmdSetDepthWriteEnable, vkCmdSetDepthBiasEnable and vkCmdSetDepthCompareOp take one 32-bit value.
    private static void Value32<T>(Op op, CommandBuffer command, T value) where T : unmanaged
    {
        if (!Staged(command))
        {
            ((delegate* unmanaged<CommandBuffer, T, void>)s_real[(int)op])(command, value);
            return;
        }

        var args = Args(op, command, 1);
        args[0] = *(uint*)&value;
        Publish();
    }

    [UnmanagedCallersOnly]
    private static void CmdSetDepthTestEnable(CommandBuffer command, Bool32 enable) => Value32(Op.SetDepthTestEnable, command, enable);

    [UnmanagedCallersOnly]
    private static void CmdSetDepthWriteEnable(CommandBuffer command, Bool32 enable) => Value32(Op.SetDepthWriteEnable, command, enable);

    [UnmanagedCallersOnly]
    private static void CmdSetDepthBiasEnable(CommandBuffer command, Bool32 enable) => Value32(Op.SetDepthBiasEnable, command, enable);

    [UnmanagedCallersOnly]
    private static void CmdSetDepthCompareOp(CommandBuffer command, CompareOp compare) => Value32(Op.SetDepthCompareOp, command, compare);

    [UnmanagedCallersOnly]
    private static void CmdSetDepthBoundsTestEnable(CommandBuffer command, Bool32 enable) => Value32(Op.SetDepthBoundsTestEnable, command, enable);

    [UnmanagedCallersOnly]
    private static void CmdSetStencilTestEnable(CommandBuffer command, Bool32 enable) => Value32(Op.SetStencilTestEnable, command, enable);

    [UnmanagedCallersOnly]
    private static void CmdSetDepthClampRange(CommandBuffer command, DepthClampModeEXT mode, DepthClampRangeEXT* range)
    {
        if (!Staged(command))
        {
            ((delegate* unmanaged<CommandBuffer, DepthClampModeEXT, DepthClampRangeEXT*, void>)s_real[(int)Op.SetDepthClampRange])(command, mode, range);
            return;
        }

        // The range is optional: a null pointer stays null.
        var args = Args(Op.SetDepthClampRange, command, 2, range == null ? 0 : Bytes<DepthClampRangeEXT>(1));
        var arrays = new Arrays(args, 2);
        args[0] = (ulong)mode;
        args[1] = (ulong)arrays.Copy(range, 1);
        Publish();
    }

    [UnmanagedCallersOnly]
    private static void CmdSetStencilOp(CommandBuffer command, StencilFaceFlags faces, StencilOp fail, StencilOp pass, StencilOp depthFail, CompareOp compare)
    {
        if (!Staged(command))
        {
            ((delegate* unmanaged<CommandBuffer, StencilFaceFlags, StencilOp, StencilOp, StencilOp, CompareOp, void>)s_real[(int)Op.SetStencilOp])(
                command, faces, fail, pass, depthFail, compare);
            return;
        }

        var args = Args(Op.SetStencilOp, command, 5);
        args[0] = (ulong)faces;
        args[1] = (ulong)fail;
        args[2] = (ulong)pass;
        args[3] = (ulong)depthFail;
        args[4] = (ulong)compare;
        Publish();
    }

    // The array a descriptor write reads, by its type: images, texel buffer views or buffers. Types that carry their data
    // in pNext (inline uniform blocks, acceleration structures) are not staged.
    private static int InfoBytes(WriteDescriptorSet* write) => write->DescriptorType switch
    {
        DescriptorType.Sampler or DescriptorType.CombinedImageSampler or DescriptorType.SampledImage or DescriptorType.StorageImage or
            DescriptorType.InputAttachment => Bytes<DescriptorImageInfo>(write->DescriptorCount),
        DescriptorType.UniformTexelBuffer or DescriptorType.StorageTexelBuffer => Bytes<BufferView>(write->DescriptorCount),
        DescriptorType.UniformBuffer or DescriptorType.StorageBuffer or DescriptorType.UniformBufferDynamic or
            DescriptorType.StorageBufferDynamic => Bytes<DescriptorBufferInfo>(write->DescriptorCount),
        _ => -1,
    };

    [UnmanagedCallersOnly]
    private static void CmdPushDescriptorSet(CommandBuffer command, PipelineBindPoint bindPoint, PipelineLayout layout, uint set, uint writeCount, WriteDescriptorSet* writes)
    {
        var staged = Staged(command);
        var infoBytes = 0;
        if (staged)
        {
            for (var index = 0u; index < writeCount; index++)
            {
                var bytes = InfoBytes(writes + index);
                if (bytes < 0 || writes[index].PNext != null)
                {
                    Drain();
                    staged = false;
                    break;
                }

                infoBytes += bytes;
            }
        }

        if (!staged)
        {
            ((delegate* unmanaged<CommandBuffer, PipelineBindPoint, PipelineLayout, uint, uint, WriteDescriptorSet*, void>)s_real[(int)Op.PushDescriptorSet])(
                command, bindPoint, layout, set, writeCount, writes);
            return;
        }

        var args = Args(Op.PushDescriptorSet, command, 5, Bytes<WriteDescriptorSet>(writeCount) + infoBytes);
        var arrays = new Arrays(args, 5);
        var copies = arrays.Copy(writes, writeCount);
        for (var index = 0u; index < writeCount; index++)
        {
            var write = copies + index;
            var count = write->DescriptorCount;
            var images = write->PImageInfo;
            var views = write->PTexelBufferView;
            var buffers = write->PBufferInfo;
            write->PImageInfo = null;
            write->PTexelBufferView = null;
            write->PBufferInfo = null;
            switch (write->DescriptorType)
            {
                case DescriptorType.Sampler or DescriptorType.CombinedImageSampler or DescriptorType.SampledImage or DescriptorType.StorageImage or
                    DescriptorType.InputAttachment:
                    write->PImageInfo = arrays.Copy(images, count);
                    break;
                case DescriptorType.UniformTexelBuffer or DescriptorType.StorageTexelBuffer:
                    write->PTexelBufferView = arrays.Copy(views, count);
                    break;
                default:
                    write->PBufferInfo = arrays.Copy(buffers, count);
                    break;
            }
        }

        args[0] = (ulong)bindPoint;
        args[1] = layout.Handle;
        args[2] = set;
        args[3] = writeCount;
        args[4] = (ulong)copies;
        Publish();
    }

    [UnmanagedCallersOnly]
    private static void CmdSetColorWriteEnable(CommandBuffer command, uint attachmentCount, Bool32* enables)
    {
        if (!Staged(command))
        {
            ((delegate* unmanaged<CommandBuffer, uint, Bool32*, void>)s_real[(int)Op.SetColorWriteEnable])(command, attachmentCount, enables);
            return;
        }

        var args = Args(Op.SetColorWriteEnable, command, 2, Bytes<Bool32>(attachmentCount));
        var arrays = new Arrays(args, 2);
        args[0] = attachmentCount;
        args[1] = (ulong)arrays.Copy(enables, attachmentCount);
        Publish();
    }

    [UnmanagedCallersOnly]
    private static void CmdBeginConditionalRendering(CommandBuffer command, ConditionalRenderingBeginInfoEXT* info)
    {
        var staged = Staged(command);
        if (staged && info->PNext != null)
        {
            Drain();
            staged = false;
        }

        if (!staged)
        {
            ((delegate* unmanaged<CommandBuffer, ConditionalRenderingBeginInfoEXT*, void>)s_real[(int)Op.BeginConditionalRendering])(command, info);
            return;
        }

        var args = Args(Op.BeginConditionalRendering, command, 1, Bytes<ConditionalRenderingBeginInfoEXT>(1));
        var arrays = new Arrays(args, 1);
        args[0] = (ulong)arrays.Copy(info, 1);
        Publish();
    }

    private static void DebugLabel(Op op, CommandBuffer command, DebugUtilsLabelEXT* label)
    {
        var staged = Staged(command);
        if (staged && label->PNext != null)
        {
            Drain();
            staged = false;
        }

        if (!staged)
        {
            ((delegate* unmanaged<CommandBuffer, DebugUtilsLabelEXT*, void>)s_real[(int)op])(command, label);
            return;
        }

        var nameBytes = label->PLabelName == null ? 0u : (uint)MemoryMarshal.CreateReadOnlySpanFromNullTerminated(label->PLabelName).Length + 1;
        var args = Args(op, command, 1, Bytes<DebugUtilsLabelEXT>(1) + Bytes<byte>(nameBytes));
        var arrays = new Arrays(args, 1);
        var copy = arrays.Copy(label, 1);
        copy->PLabelName = arrays.Copy(label->PLabelName, nameBytes);
        args[0] = (ulong)copy;
        Publish();
    }

    [UnmanagedCallersOnly]
    private static void CmdBeginDebugLabel(CommandBuffer command, DebugUtilsLabelEXT* label) => DebugLabel(Op.BeginDebugLabel, command, label);

    [UnmanagedCallersOnly]
    private static void CmdInsertDebugLabel(CommandBuffer command, DebugUtilsLabelEXT* label) => DebugLabel(Op.InsertDebugLabel, command, label);

    [UnmanagedCallersOnly]
    private static void CmdSetCheckpoint(CommandBuffer command, void* marker)
    {
        if (!Staged(command))
        {
            ((delegate* unmanaged<CommandBuffer, void*, void>)s_real[(int)Op.SetCheckpoint])(command, marker);
            return;
        }

        // The marker is an opaque value the driver reports back; it is not read through.
        var args = Args(Op.SetCheckpoint, command, 1);
        args[0] = (ulong)marker;
        Publish();
    }

    // Makes the call a record holds, with the arguments and arrays it copied.
    private static void Replay(Header* header)
    {
        var command = new CommandBuffer(header->Command);
        var a = (ulong*)(header + 1);
        var real = s_real[(int)header->Op];
        switch (header->Op)
        {
            case Op.BindPipeline:
                ((delegate* unmanaged<CommandBuffer, PipelineBindPoint, Pipeline, void>)real)(command, (PipelineBindPoint)a[0], new Pipeline(a[1]));
                break;
            case Op.SetViewport:
                ((delegate* unmanaged<CommandBuffer, uint, uint, Viewport*, void>)real)(command, (uint)a[0], (uint)a[1], (Viewport*)a[2]);
                break;
            case Op.SetScissor:
                ((delegate* unmanaged<CommandBuffer, uint, uint, Rect2D*, void>)real)(command, (uint)a[0], (uint)a[1], (Rect2D*)a[2]);
                break;
            case Op.SetLineWidth:
                ((delegate* unmanaged<CommandBuffer, float, void>)real)(command, BitConverter.UInt32BitsToSingle((uint)a[0]));
                break;
            case Op.SetDepthBias:
                ((delegate* unmanaged<CommandBuffer, float, float, float, void>)real)(command, BitConverter.UInt32BitsToSingle((uint)a[0]),
                    BitConverter.UInt32BitsToSingle((uint)a[1]), BitConverter.UInt32BitsToSingle((uint)a[2]));
                break;
            case Op.SetBlendConstants:
                ((delegate* unmanaged<CommandBuffer, float*, void>)real)(command, (float*)a[0]);
                break;
            case Op.SetDepthBounds:
                ((delegate* unmanaged<CommandBuffer, float, float, void>)real)(command, BitConverter.UInt32BitsToSingle((uint)a[0]), BitConverter.UInt32BitsToSingle((uint)a[1]));
                break;
            case Op.SetStencilCompareMask or Op.SetStencilWriteMask or Op.SetStencilReference:
                ((delegate* unmanaged<CommandBuffer, StencilFaceFlags, uint, void>)real)(command, (StencilFaceFlags)a[0], (uint)a[1]);
                break;
            case Op.BindDescriptorSets:
                ((delegate* unmanaged<CommandBuffer, PipelineBindPoint, PipelineLayout, uint, uint, DescriptorSet*, uint, uint*, void>)real)(
                    command, (PipelineBindPoint)a[0], new PipelineLayout(a[1]), (uint)a[2], (uint)a[3], (DescriptorSet*)a[4], (uint)a[5], (uint*)a[6]);
                break;
            case Op.BindIndexBuffer:
                ((delegate* unmanaged<CommandBuffer, VkBuffer, ulong, IndexType, void>)real)(command, new VkBuffer(a[0]), a[1], (IndexType)a[2]);
                break;
            case Op.BindVertexBuffers:
                ((delegate* unmanaged<CommandBuffer, uint, uint, VkBuffer*, ulong*, void>)real)(command, (uint)a[0], (uint)a[1], (VkBuffer*)a[2], (ulong*)a[3]);
                break;
            case Op.Draw:
                ((delegate* unmanaged<CommandBuffer, uint, uint, uint, uint, void>)real)(command, (uint)a[0], (uint)a[1], (uint)a[2], (uint)a[3]);
                break;
            case Op.DrawIndexed:
                ((delegate* unmanaged<CommandBuffer, uint, uint, uint, int, uint, void>)real)(command, (uint)a[0], (uint)a[1], (uint)a[2], unchecked((int)(uint)a[3]), (uint)a[4]);
                break;
            case Op.DrawIndirect or Op.DrawIndexedIndirect or Op.DrawMeshTasksIndirect:
                ((delegate* unmanaged<CommandBuffer, VkBuffer, ulong, uint, uint, void>)real)(command, new VkBuffer(a[0]), a[1], (uint)a[2], (uint)a[3]);
                break;
            case Op.Dispatch or Op.DrawMeshTasks:
                ((delegate* unmanaged<CommandBuffer, uint, uint, uint, void>)real)(command, (uint)a[0], (uint)a[1], (uint)a[2]);
                break;
            case Op.DispatchIndirect:
                ((delegate* unmanaged<CommandBuffer, VkBuffer, ulong, void>)real)(command, new VkBuffer(a[0]), a[1]);
                break;
            case Op.CopyBuffer:
                ((delegate* unmanaged<CommandBuffer, VkBuffer, VkBuffer, uint, BufferCopy*, void>)real)(command, new VkBuffer(a[0]), new VkBuffer(a[1]), (uint)a[2], (BufferCopy*)a[3]);
                break;
            case Op.CopyImage or Op.ResolveImage:
                // Both take a region array of their own type; the pointer passes through unchanged.
                ((delegate* unmanaged<CommandBuffer, Image, ImageLayout, Image, ImageLayout, uint, void*, void>)real)(
                    command, new Image(a[0]), (ImageLayout)a[1], new Image(a[2]), (ImageLayout)a[3], (uint)a[4], (void*)a[5]);
                break;
            case Op.BlitImage:
                ((delegate* unmanaged<CommandBuffer, Image, ImageLayout, Image, ImageLayout, uint, ImageBlit*, Filter, void>)real)(
                    command, new Image(a[0]), (ImageLayout)a[1], new Image(a[2]), (ImageLayout)a[3], (uint)a[4], (ImageBlit*)a[5], (Filter)a[6]);
                break;
            case Op.CopyBufferToImage:
                ((delegate* unmanaged<CommandBuffer, VkBuffer, Image, ImageLayout, uint, BufferImageCopy*, void>)real)(
                    command, new VkBuffer(a[0]), new Image(a[1]), (ImageLayout)a[2], (uint)a[3], (BufferImageCopy*)a[4]);
                break;
            case Op.CopyImageToBuffer:
                ((delegate* unmanaged<CommandBuffer, Image, ImageLayout, VkBuffer, uint, BufferImageCopy*, void>)real)(
                    command, new Image(a[0]), (ImageLayout)a[1], new VkBuffer(a[2]), (uint)a[3], (BufferImageCopy*)a[4]);
                break;
            case Op.UpdateBuffer:
                ((delegate* unmanaged<CommandBuffer, VkBuffer, ulong, ulong, void*, void>)real)(command, new VkBuffer(a[0]), a[1], a[2], (void*)a[3]);
                break;
            case Op.FillBuffer:
                ((delegate* unmanaged<CommandBuffer, VkBuffer, ulong, ulong, uint, void>)real)(command, new VkBuffer(a[0]), a[1], a[2], (uint)a[3]);
                break;
            case Op.ClearColorImage or Op.ClearDepthStencilImage:
                ((delegate* unmanaged<CommandBuffer, Image, ImageLayout, void*, uint, ImageSubresourceRange*, void>)real)(
                    command, new Image(a[0]), (ImageLayout)a[1], (void*)a[2], (uint)a[3], (ImageSubresourceRange*)a[4]);
                break;
            case Op.ClearAttachments:
                ((delegate* unmanaged<CommandBuffer, uint, ClearAttachment*, uint, ClearRect*, void>)real)(command, (uint)a[0], (ClearAttachment*)a[1], (uint)a[2], (ClearRect*)a[3]);
                break;
            case Op.PipelineBarrier:
                ((delegate* unmanaged<CommandBuffer, PipelineStageFlags, PipelineStageFlags, DependencyFlags, uint, MemoryBarrier*, uint, BufferMemoryBarrier*, uint, ImageMemoryBarrier*, void>)real)(
                    command, (PipelineStageFlags)a[0], (PipelineStageFlags)a[1], (DependencyFlags)a[2], (uint)a[3], (MemoryBarrier*)a[4],
                    (uint)a[5], (BufferMemoryBarrier*)a[6], (uint)a[7], (ImageMemoryBarrier*)a[8]);
                break;
            case Op.BeginQuery:
                ((delegate* unmanaged<CommandBuffer, QueryPool, uint, QueryControlFlags, void>)real)(command, new QueryPool(a[0]), (uint)a[1], (QueryControlFlags)a[2]);
                break;
            case Op.EndQuery:
                ((delegate* unmanaged<CommandBuffer, QueryPool, uint, void>)real)(command, new QueryPool(a[0]), (uint)a[1]);
                break;
            case Op.ResetQueryPool:
                ((delegate* unmanaged<CommandBuffer, QueryPool, uint, uint, void>)real)(command, new QueryPool(a[0]), (uint)a[1], (uint)a[2]);
                break;
            case Op.CopyQueryPoolResults:
                ((delegate* unmanaged<CommandBuffer, QueryPool, uint, uint, VkBuffer, ulong, ulong, QueryResultFlags, void>)real)(
                    command, new QueryPool(a[0]), (uint)a[1], (uint)a[2], new VkBuffer(a[3]), a[4], a[5], (QueryResultFlags)a[6]);
                break;
            case Op.PushConstants:
                ((delegate* unmanaged<CommandBuffer, PipelineLayout, ShaderStageFlags, uint, uint, void*, void>)real)(
                    command, new PipelineLayout(a[0]), (ShaderStageFlags)a[1], (uint)a[2], (uint)a[3], (void*)a[4]);
                break;
            case Op.BeginRenderPass:
                ((delegate* unmanaged<CommandBuffer, RenderPassBeginInfo*, SubpassContents, void>)real)(command, (RenderPassBeginInfo*)a[0], (SubpassContents)a[1]);
                break;
            case Op.EndRenderPass or Op.EndRendering or Op.EndConditionalRendering or Op.EndDebugLabel:
                ((delegate* unmanaged<CommandBuffer, void>)real)(command);
                break;
            case Op.PipelineBarrier2:
                ((delegate* unmanaged<CommandBuffer, DependencyInfo*, void>)real)(command, (DependencyInfo*)a[0]);
                break;
            case Op.WriteTimestamp2:
                ((delegate* unmanaged<CommandBuffer, PipelineStageFlags2, QueryPool, uint, void>)real)(command, (PipelineStageFlags2)a[0], new QueryPool(a[1]), (uint)a[2]);
                break;
            case Op.BeginRendering:
                ((delegate* unmanaged<CommandBuffer, RenderingInfo*, void>)real)(command, (RenderingInfo*)a[0]);
                break;
            case Op.SetDepthTestEnable or Op.SetDepthWriteEnable or Op.SetDepthBiasEnable or Op.SetDepthCompareOp or
                Op.SetDepthBoundsTestEnable or Op.SetStencilTestEnable:
                ((delegate* unmanaged<CommandBuffer, uint, void>)real)(command, (uint)a[0]);
                break;
            case Op.SetStencilOp:
                ((delegate* unmanaged<CommandBuffer, StencilFaceFlags, StencilOp, StencilOp, StencilOp, CompareOp, void>)real)(
                    command, (StencilFaceFlags)a[0], (StencilOp)a[1], (StencilOp)a[2], (StencilOp)a[3], (CompareOp)a[4]);
                break;
            case Op.SetDepthClampRange:
                ((delegate* unmanaged<CommandBuffer, DepthClampModeEXT, DepthClampRangeEXT*, void>)real)(
                    command, (DepthClampModeEXT)a[0], (DepthClampRangeEXT*)a[1]);
                break;
            case Op.PushDescriptorSet:
                ((delegate* unmanaged<CommandBuffer, PipelineBindPoint, PipelineLayout, uint, uint, WriteDescriptorSet*, void>)real)(
                    command, (PipelineBindPoint)a[0], new PipelineLayout(a[1]), (uint)a[2], (uint)a[3], (WriteDescriptorSet*)a[4]);
                break;
            case Op.SetColorWriteEnable:
                ((delegate* unmanaged<CommandBuffer, uint, Bool32*, void>)real)(command, (uint)a[0], (Bool32*)a[1]);
                break;
            case Op.BeginConditionalRendering:
                ((delegate* unmanaged<CommandBuffer, ConditionalRenderingBeginInfoEXT*, void>)real)(command, (ConditionalRenderingBeginInfoEXT*)a[0]);
                break;
            case Op.BeginDebugLabel or Op.InsertDebugLabel:
                ((delegate* unmanaged<CommandBuffer, DebugUtilsLabelEXT*, void>)real)(command, (DebugUtilsLabelEXT*)a[0]);
                break;
            case Op.SetCheckpoint:
                ((delegate* unmanaged<CommandBuffer, void*, void>)real)(command, (void*)a[0]);
                break;
            default:
                throw new InvalidOperationException($"A staged record has no replay: {header->Op}.");
        }
    }
}
