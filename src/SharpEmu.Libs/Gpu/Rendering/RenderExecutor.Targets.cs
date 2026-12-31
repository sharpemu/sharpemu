// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.GpuCommands.Registers;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.VideoOut;
using Silk.NET.Vulkan;

namespace SharpEmu.Libs.Gpu.Rendering;

public sealed partial class RenderExecutor
{
    private const uint DrawLayerOffset = 0;
    private static int _targetVersions;

    private bool TryResolveDrawTargets(RegisterBanks banks, in DrawCall draw, ref DrawState state, ResolvedDraw record, bool indirect = false)
    {
        using var profileScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.DrawTargetResolution);
        if (Diagnostics.DccWriterTrace.Enabled)
        {
            Diagnostics.DccWriterTrace.CurrentKind = "draw";
            Diagnostics.DccWriterTrace.CurrentProgram = 0;
        }

        var context = banks.Context;
        if (TryResolveMultisampleColor(context, record))
        {
            TraceDrawDisposition(banks, in draw, "multisample-color-resolve");
            return false;
        }

        var layout = ResolveTargetLayout(banks);
        state.Targets = layout.Targets;
        for (var index = 0; index < layout.ColorCount; index++)
        {
            ref readonly var resolution = ref layout.Colors[index];
            if (MeshDrawTrace.Active) MeshDrawTrace.Write("color-request", $"slot={layout.ColorSlots[index]} address=0x{resolution.Request.Description.Data.Address:X16} size=0x{resolution.Request.Description.Data.Size:X} view={resolution.Request.View}");
            state.Colors[(int)state.ColorCount++] = new ColorTargetState(in resolution, layout.ColorSlots[index], ResourceSlotIdentifier.Invalid);
        }

        if (layout.Depth is { } depthTarget)
        {
            if (MeshDrawTrace.Active) MeshDrawTrace.Write("depth-request", $"address=0x{depthTarget.Target.Request.Description.Data.Address:X16} size=0x{depthTarget.Target.Request.Description.Data.Size:X} view={depthTarget.Target.Request.View}");
            state.Depth = new DepthAttachmentState(in depthTarget, ResourceSlotIdentifier.Invalid);
            state.DepthResolved = true;
        }

        state.WritesStencil = layout.WritesStencil;
        state.PixelActive = layout.PixelActive;
        if (state.ColorCount == 0 && !state.Depth.HasTarget && !state.PixelActive &&
            VertexStageWritesMemory(banks, record, indirect))
        {
            TraceDrawDisposition(banks, in draw, "vertex-stores-only");
            return true;
        }

        if (state.ColorCount == 0 && !state.Depth.HasTarget && !state.PixelActive)
        {
            TraceDrawDisposition(banks, in draw, "no-framebuffer");
            if (RenderTrace.Enabled && RenderTrace.FramebufferSkip())
            {
                RenderTrace.Write(
                    $"Skipping a draw without a framebuffer: name={draw.Name} count={draw.Count} targetMask=0x{context.RenderTargetMask:X8} " +
                    $"pixel=0x{banks.Shader.Pixel.Address:X16} colorShaderMask=0x{context.ShaderInterface.ColorShaderMask:X8}");
            }

            return false;
        }

        return true;
    }

    internal bool DrawHasTargets(RegisterBanks banks)
    {
        if (ConsumesColorMetadataOperation(banks.Context))
        {
            return false;
        }

        var layout = ResolveTargetLayout(banks);
        return layout.ColorCount != 0 || layout.Depth is not null;
    }

    internal (ulong Mapping, bool PixelActive, bool DepthBound) ProgramTargets(RegisterBanks banks)
    {
        var layout = ResolveTargetLayout(banks);
        var mapping = 0x0101_0101_0101_0101ul * ColorComponentMap.Identity.Packed;
        for (var index = 0; index < layout.ColorCount; index++)
        {
            var shift = (int)layout.ColorSlots[index] * 8;
            mapping = (mapping & ~(0xFFul << shift)) | ((ulong)layout.Colors[index].ExportMapping.Packed << shift);
        }

        return (mapping, layout.PixelActive, layout.Depth is not null);
    }

    private DrawResolution?[]? _priorLayouts;
    private int _evictLayout;

    // Attachments of a deferred draw count as writes
    // in this queue's interval. A grouped call declines when its own records share a target.
    internal bool PrepareDeferredTargetWrites(RegisterBanks banks, ulong argumentPage = 0)
    {
        if (IndirectArguments is not { } window) return true;
        var layout = ResolveTargetLayout(banks);
        if (layout.TargetWriteCount < 0) CacheTargetWrites(layout);
        return window.BeforeTargetWrites(layout.TargetWrites.AsSpan(0, layout.TargetWriteCount), argumentPage);
    }

    private static void CacheTargetWrites(DrawResolution layout)
    {
        var writes = layout.TargetWrites ??= new GuestSpan[RenderingState.ColorAttachmentCapacity + 2];
        var count = layout.ColorCount;
        for (var i = 0; i < count; i++) writes[i] = layout.Colors[i].Request.Description.Data;
        if (layout.Depth is { } depth)
        {
            writes[count++] = depth.Target.Request.Description.Data;
            if (layout.WritesStencil) writes[count++] = depth.Target.Request.Description.Stencil;
        }
        layout.TargetWriteCount = count;
    }

    private DrawResolution ResolveTargetLayout(RegisterBanks banks)
    {
        var resolution = _drawResolution;
        var color = banks.Stamp(RegisterStamp.ColorTargets);
        var depth = banks.Stamp(RegisterStamp.DepthTargets);
        var shaderInterface = banks.Stamp(RegisterStamp.ShaderInterface);
        var programs = banks.Stamp(RegisterStamp.ShaderPrograms);
        if (color == resolution.ColorStamp && depth == resolution.DepthStamp &&
            shaderInterface == resolution.TargetInterfaceStamp && programs == resolution.TargetProgramsStamp)
        {
            return resolution;
        }

        if (!RenderTrace.Enabled)
            return ResolveWithHistory(banks, color, depth, shaderInterface, programs);
        return RebuildTargetLayout(banks, resolution, color, depth, shaderInterface, programs);
    }

    private DrawResolution ResolveWithHistory(RegisterBanks banks, ulong color, ulong depth, ulong shaderInterface, ulong programs)
    {
        var current = _drawResolution;
        var key = new LayoutDepthInputs(banks.Context);
        if (current.ColorStamp == color && current.DepthInputsValid)
        {
            var pixel = HasActivePixelShader(banks, _host.SupportsShaderStencilExport);
            var export = _host.SupportsShaderStencilExport && banks.Context.ShaderInterface.DepthShaderControl.StencilRefExportEnable;
            var selectsSlice = banks.Context.ShaderInterface.SelectsTargetSlice;
            var prior = _priorLayouts ??= new DrawResolution?[3];
            for (var slot = -1; slot < prior.Length; slot++)
            {
                var hit = slot < 0 ? current : prior[slot];
                if (hit is null || !hit.DepthInputsValid || hit.ColorStamp != color || hit.PixelActive != pixel ||
                    hit.StencilExport != export || hit.SelectsSlice != selectsSlice || !hit.DepthInputs.Matches(in key)) continue;
                if (slot < 0 && hit.DepthStamp != depth) hit.Targets = hit.Targets.Next();
                hit.DepthStamp = depth;
                hit.TargetInterfaceStamp = shaderInterface;
                hit.TargetProgramsStamp = programs;
                if (slot >= 0) prior[slot] = current;
                return _drawResolution = hit;
            }
            // Keep the previous layout intact. On failure no entry can refer to a partially updated result.
            var victim = _evictLayout;
            _evictLayout = (victim + 1) % prior.Length;
            var next = prior[victim] ?? new DrawResolution();
            prior[victim] = current;
            _drawResolution = current = next;
        }
        RebuildTargetLayout(banks, current, color, depth, shaderInterface, programs);
        current.DepthInputs = key;
        current.DepthInputsValid = true;
        return current;
    }

    private DrawResolution RebuildTargetLayout(RegisterBanks banks, DrawResolution resolution,
        ulong color, ulong depth, ulong shaderInterface, ulong programs)
    {
        resolution.DepthInputsValid = false;
        resolution.TargetWriteCount = -1;
        var selectsSlice = banks.Context.ShaderInterface.SelectsTargetSlice;
        var resolveColors = color != resolution.ColorStamp || selectsSlice != resolution.SelectsSlice || RenderTrace.Enabled;
        var resolveDepth = depth != resolution.DepthStamp || shaderInterface != resolution.TargetInterfaceStamp || RenderTrace.Enabled;
        if (resolveColors)
        {
            // A failed resolve can partially fill Colors. Never serve that array under its previous stamp.
            resolution.ColorStamp = 0;
            ResolveColorTargets(banks.Context, resolution);
        }

        if (resolveDepth)
        {
            resolution.Depth = DepthTargetResolver.Resolve(banks.Context, _host.FormatSupport, _fatal, _host.SupportsShaderStencilExport);
            resolution.WritesStencil = resolution.Depth is { } target && target.Target.HasStencil &&
                (target.State.AttachmentWriteAspects(target.Target.Format) & ImageAspectFlags.StencilBit) != 0 &&
                target.Target.Request.Description.Stencil.Size != 0;
        }

        resolution.PixelActive = HasActivePixelShader(banks, _host.SupportsShaderStencilExport);
        resolution.StencilExport = _host.SupportsShaderStencilExport && banks.Context.ShaderInterface.DepthShaderControl.StencilRefExportEnable;
        resolution.SelectsSlice = selectsSlice;
        resolution.ColorStamp = color;
        resolution.DepthStamp = depth;
        resolution.TargetInterfaceStamp = shaderInterface;
        resolution.TargetProgramsStamp = programs;
        resolution.TargetVersion = (uint)Interlocked.Increment(ref _targetVersions);
        if (resolveColors || resolveDepth) resolution.Targets = resolution.Targets.Next();
        return resolution;
    }

    private void ResolveColorTargets(ContextRegisters context, DrawResolution resolution)
    {
        resolution.ColorCount = 0;
        for (var slot = 0u; slot < ContextRegisters.ColorTargetCount; slot++)
        {
            if (!TryResolveColorTarget(context, slot, out var attachment, out var resolvedSlot)) continue;
            resolution.Colors[resolution.ColorCount] = attachment;
            resolution.ColorSlots[resolution.ColorCount++] = resolvedSlot;
        }
    }

    private bool TryResolveColorTarget(ContextRegisters context, uint slot, out ColorTargetResolution attachment, out uint resolvedSlot)
    {
        attachment = default;
        resolvedSlot = 0;
        if (slot != 0 && (context.RenderTargetMaskForSlot(slot) == 0 || context.ColorTargets[slot].BaseAddress == 0))
        {
            return false;
        }

        if (ColorTargetResolver.Resolve(context, slot, DrawLayerOffset, ignoreTargetMask: false, out resolvedSlot) is not { } color ||
            PackedColorTarget.Select(color, _host.FormatSupport) is not { } selected)
        {
            return false;
        }

        attachment = selected;
        return true;
    }

    private bool VertexStageWritesMemory(RegisterBanks banks, ResolvedDraw record, bool indirect)
    {
        if (banks.Shader.Vertex.ExportAddress == 0)
        {
            return false;
        }

        ResolveShaderPrograms(banks, record, indirect: indirect);
        var stage = record.State.Programs.VertexInput.Stage;
        return stage.Program is { } program && (WritesStorageImage(program) || HasBufferWrites(stage));
    }

    private static bool TryResolveMultisampleColor(ContextRegisters context, ResolvedDraw record)
    {
        if (context.ColorControl.Mode != ColorModeResolve)
        {
            return false;
        }

        if (context.ColorTargets[0].BaseAddress == 0 || context.ColorTargets[1].BaseAddress == 0)
        {
            return false;
        }

        return ResolveMultisampleColor(context, record);
    }

    // Keep the two attachment temporaries off ordinary draws.
    private static bool ResolveMultisampleColor(ContextRegisters context, ResolvedDraw record)
    {
        var source = ResolveMultisampleSlot(context, 0);
        var destination = ResolveMultisampleSlot(context, 1);
        if (source is not { } from || destination is not { } to)
        {
            return false;
        }

        record.Kind = ResolvedDrawKind.MultisampleResolve;
        record.ResolveSource = from;
        record.ResolveDestination = to;
        return true;
    }

    // An eliminate-fast-clear pass writes the clear color into every tile whose CMASK still says cleared. The pass itself
    // records no draw: acquiring each bound target with a pending native clear applies that clear (ApplyNativeColorClear).
    private void ResolveColorFastClearElimination(RegisterBanks banks, ResolvedDraw record)
    {
        if (banks.Context.ColorControl.Mode != ColorModeEliminateFastClear)
        {
            return;
        }

        var context = banks.Context;
        ref var state = ref record.State;
        for (var slot = 0u; slot < ContextRegisters.ColorTargetCount; slot++)
        {
            if (!TryResolveColorTarget(context, slot, out var resolution, out var resolvedSlot) ||
                !resolution.Request.Description.Metadata.NativeColorClear)
            {
                continue;
            }

            state.Colors[(int)state.ColorCount++] = new ColorTargetState(in resolution, resolvedSlot, ResourceSlotIdentifier.Invalid);
        }

        if (state.ColorCount != 0)
        {
            record.Kind = ResolvedDrawKind.ColorFastClearElimination;
        }
    }

    private bool TryResolveDepthStencilCopy(ContextRegisters context, ResolvedDraw record)
    {
        if (context.ColorControl.Mode != 0)
        {
            return false;
        }

        ref readonly var words = ref context.DepthTarget;
        var renderOverride = context.DepthRenderOverride;
        var depthCopy =
            renderOverride.ForceZDirty &&
            renderOverride.ForceZValid &&
            words.DepthFormat != GuestDepthFormat.Invalid &&
            words.ZReadBase != 0 &&
            words.ZWriteBase != 0 &&
            words.ZReadBase != words.ZWriteBase;
        var stencilCopy =
            renderOverride.ForceStencilDirty &&
            renderOverride.ForceStencilValid &&
            words.StencilFormat != GuestStencilFormat.Invalid &&
            words.StencilReadBase != 0 &&
            words.StencilWriteBase != 0 &&
            words.StencilReadBase != words.StencilWriteBase;
        if (!depthCopy && !stencilCopy)
        {
            return false;
        }

        ResolveDepthStencilCopy(in words, record, depthCopy, stencilCopy);
        return true;
    }

    private void ResolveDepthStencilCopy(in DepthTargetWords words, ResolvedDraw record, bool depthCopy, bool stencilCopy)
    {
        var read = ImageRequestBuilders.DepthTargetCopy(in words, _host.FormatSupport, writeBuffer: false)
            ?? throw _host.Fatal("A depth/stencil copy has no readable depth target.");
        var write = ImageRequestBuilders.DepthTargetCopy(in words, _host.FormatSupport, writeBuffer: true)
            ?? throw _host.Fatal("A depth/stencil copy has no writable depth target.");
        record.Kind = ResolvedDrawKind.DepthStencilCopy;
        record.CopyRead = read.Request;
        record.CopyWrite = write.Request;
        record.CopyReadFormat = read.Format;
        record.CopyWriteFormat = write.Format;
        record.CopyExtent = new Extent3D(write.Width, write.Height, 1);
        record.CopyAspects = (depthCopy ? ImageAspectFlags.DepthBit : 0) | (stencilCopy ? ImageAspectFlags.StencilBit : 0);
    }

    private static ColorTargetState? ResolveMultisampleSlot(ContextRegisters context, uint slot)
    {
        if (ColorTargetResolver.Resolve(context, slot, DrawLayerOffset, ignoreTargetMask: true, out var resolvedSlot) is not { } resolution)
        {
            return null;
        }

        return new ColorTargetState(in resolution, resolvedSlot, ResourceSlotIdentifier.Invalid);
    }

    // A depth pass can leave a color target bound that it never writes (target mask 0, or a
    // slot the pixel program does not export). Hardware bounds such a draw only by the
    // scissor, but a host attachment also bounds the render area: a 1024x1024 color target
    // left bound by Astro Bot's depth clear kept the clear out of most of a 1080p depth buffer.
    // The pixel outputs drop the same slots (ShaderPipelineCache.ResolveBoundTargets), so host
    // locations stay dense and aligned with the remaining attachments.
    // The provider also asks for the drop when it leaves a single target for dual-source
    // alpha blending (ShaderPipelineCache.LeavesSingleDualSourceTarget).
    internal static void DropUnwrittenColorTargets(ContextRegisters context, ref DrawState state, ShaderProgramInfo? pixelProgram)
    {
        if (!state.Depth.HasTarget && !state.Programs.DropUnwrittenColorTargets)
        {
            return;
        }

        var exportMasks = pixelProgram?.PixelColorExportMasks ?? 0u;
        var kept = 0u;
        for (var i = 0; i < state.ColorCount; i++)
        {
            ref readonly var target = ref state.Colors[i];
            if (IsUnwrittenColorTarget(context, target.Slot, target.Resolution.ExportMapping, exportMasks))
            {
                continue;
            }

            if (kept != i) state.Colors[(int)kept] = target;
            kept++;
        }

        state.ColorCount = kept;
    }

    internal static uint WrittenColorTargets(ContextRegisters context, in DrawState state, ShaderProgramInfo? pixelProgram)
    {
        var all = (1u << (int)state.ColorCount) - 1;
        if (!state.Depth.HasTarget && !state.Programs.DropUnwrittenColorTargets)
        {
            return all;
        }

        var exportMasks = pixelProgram?.PixelColorExportMasks ?? 0u;
        var written = 0u;
        for (var i = 0; i < state.ColorCount; i++)
        {
            ref readonly var target = ref state.Colors[i];
            if (!IsUnwrittenColorTarget(context, target.Slot, target.Resolution.ExportMapping, exportMasks))
            {
                written |= 1u << i;
            }
        }

        return written;
    }

    // The pixel program's export masks are numbered by export, not by slot: an export compacted to
    // another slot (MRT1 to target 7, say) is found through the export that feeds the slot.
    internal static bool IsUnwrittenColorTarget(ContextRegisters context, uint slot, ColorComponentMap exportMapping, uint pixelColorExportMasks)
    {
        // The ObjPrimID write reaches its slot without an export.
        if (Pipelines.ObjectIdOutput.SlotFor(context) == (int)slot)
        {
            return false;
        }

        if (exportMapping.ApplyMask(context.RenderTargetMaskForSlot(slot)) == 0)
        {
            return true;
        }

        var export = Pipelines.PixelExportRouting.ExportForSlot(context.ShaderInterface, slot);
        return export < 0 || ((pixelColorExportMasks >> (export * 4)) & 0xFu) == 0;
    }
}
