// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Direct;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.Images;

namespace SharpEmu.Libs.Gpu.Rendering;

internal sealed partial class RenderRecorder
{
    private DrawState _directTargets = DrawState.Create();

    // Binds the targets. The images of the draw are prepared between this and AcquireDirectTargets, as in RecordDrawCommands.
    internal void FindDirectTargets(ResolvedDraw template)
    {
        ref var state = ref _directTargets;
        DrawState.CopyBound(ref state, in template.State);
        state.Programs = template.State.Programs;
        _inPlace.Valid = false;
        _replayValid = false;
        FindTargets(ref state);
        NoteFoundTargets(in template.State, ref state);
        RenderExecutor.DropUnwrittenColorTargets(template.Context, ref state, state.PixelActive ? state.Programs.PixelInput.Stage.Program : null);
    }

    internal void AcquireDirectTargets(out RenderingState rendering)
    {
        _directTargets.Rendering = AcquireAttachments(ref _directTargets);
        rendering = _directTargets.Rendering;
    }

    internal bool HoldsDirectColor(in ColorTargetState target, int index, out ResourceSlotIdentifier image)
    {
        var kept = _inPlace;
        image = kept.Found[index];
        return kept.Valid && kept.Token == _host.DrawScope && index < kept.FoundCount && kept.FoundSlots[index] == target.Slot &&
            (kept.AdjustedTargets & (1u << index)) == 0 && SameColorTarget(in target.Resolution, in kept.RequestedColors[index]);
    }

    internal void KeepDirectTargets(ResolvedDraw template) => KeepTargets(template, ref _directTargets, reusedAttachments: false);

    // The targets a draw writes as its registers name them: its depth target with the shape of the pass, then its colors. Draws of equal names find the
    // same images, whatever images those are.
    internal static DirectKey[] TargetNames(ResolvedDraw template, in RenderingState rendering)
    {
        var state = DrawState.Create();
        DrawState.CopyBound(ref state, in template.State);
        RenderExecutor.DropUnwrittenColorTargets(template.Context, ref state, state.PixelActive ? state.Programs.PixelInput.Stage.Program : null);
        var names = new DirectKey[state.ColorCount + 1];
        var depth = new DirectDigest(new DirectKey((ulong)rendering.Width << 32 | rendering.Height, (ulong)rendering.Layers << 32 | rendering.Samples));
        depth.Add((ulong)rendering.ColorSamples << 32 | rendering.SubstitutedColorSamples, (ulong)rendering.DepthFormat << 32 | (uint)rendering.StencilFormat);
        if (state.DepthResolved) AddRequest(ref depth, state.Depth.Target.Target.Request);
        names[0] = depth.Key;
        for (var index = 0; index < state.ColorCount; index++)
        {
            var color = new DirectDigest(new DirectKey(state.Colors[index].Slot, (ulong)rendering.ColorAttachments[index].Format));
            AddRequest(ref color, state.Colors[index].Resolution.Request);
            names[index + 1] = color.Key;
        }

        return names;
    }

    private static unsafe void AddRequest(ref DirectDigest digest, in ImageRequest request)
    {
        digest.Add((ulong)request.Role, request.ReachedLayers);
        fixed (ImageDescription* description = &request.Description) digest.Add((byte*)description, sizeof(ImageDescription));
        fixed (ImageViewDescription* view = &request.View) digest.Add((byte*)view, sizeof(ImageViewDescription));
    }
}
