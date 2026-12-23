// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.GpuCommands;

namespace SharpEmu.Libs.Gpu.Rendering;

internal sealed partial class RenderRecorder
{
    private DrawState _directTargets = DrawState.Create();

    internal void AcquireDirectTargets(ResolvedDraw template, out RenderingState rendering)
    {
        ref var state = ref _directTargets;
        DrawState.CopyBound(ref state, in template.State);
        state.Programs = template.State.Programs;
        _inPlace.Valid = false;
        _replayValid = false;
        FindTargets(ref state);
        NoteFoundTargets(in template.State, ref state);
        RenderExecutor.DropUnwrittenColorTargets(template.Context, ref state, state.PixelActive ? state.Programs.PixelInput.Stage.Program : null);
        state.Rendering = AcquireAttachments(ref state);
        rendering = state.Rendering;
    }

    internal void KeepDirectTargets(ResolvedDraw template) => KeepTargets(template, ref _directTargets);
}
