// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.GpuCommands;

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

    internal void KeepDirectTargets(ResolvedDraw template) => KeepTargets(template, ref _directTargets);
}
