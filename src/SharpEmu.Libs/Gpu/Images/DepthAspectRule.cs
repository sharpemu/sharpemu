// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using Silk.NET.Vulkan;

namespace SharpEmu.Libs.Gpu.Images;

public readonly record struct DepthAspectUse(bool Known, ImageAspectFlags Sampled, ImageAspectFlags Written)
{
    private const ImageAspectFlags DepthAspects = ImageAspectFlags.DepthBit | ImageAspectFlags.StencilBit;

    public static DepthAspectUse Named(ImageAspectFlags sampled, ImageAspectFlags written) =>
        new(true, sampled & DepthAspects, written & DepthAspects);
}

// Only whole-image accesses in General layout can track disjoint depth and stencil use.
internal static class DepthAspectRule
{
    public const AccessFlags Accesses =
        AccessFlags.ShaderReadBit | AccessFlags.DepthStencilAttachmentReadBit | AccessFlags.DepthStencilAttachmentWriteBit;

    public static bool Names(AccessFlags access) => access != 0 && (access & ~Accesses) == 0;

    // The state's named aspects decide this access: a named state of a named kind.
    public static bool Decides(in ImageAccessState state, AccessFlags access) =>
        state.AspectsKnown && state.Layout == ImageLayout.General && Names(state.Access) && Names(access);

    public static bool Conflicts(in ImageAccessState state, in DepthAspectUse use) =>
        (use.Written & state.SampledAspects) != 0 || (use.Sampled & state.WrittenAspects) != 0 || (use.Sampled & use.Written) != 0;

    // The access joins the state: no barrier.
    public static ImageAccessState Join(in ImageAccessState state, AccessFlags access, PipelineStageFlags stage, in DepthAspectUse use) =>
        state with
        {
            Stage = state.Stage | stage,
            Access = state.Access | access,
            SampledAspects = state.SampledAspects | use.Sampled,
            WrittenAspects = state.WrittenAspects | use.Written,
        };

    // The state a barrier before the access begins: only this access's aspects.
    public static ImageAccessState Begin(in ImageAccessState state, in DepthAspectUse use) =>
        state with { AspectsKnown = true, SampledAspects = use.Sampled, WrittenAspects = use.Written };

    // An in-place draw writes its attachment without a transition. Its writes join a named state, unless they meet an aspect
    // sampled since the barrier: then the state forgets its aspects (the draw records no barrier there, as before).
    public static ImageAccessState NoteAttachmentWrites(in ImageAccessState state, ImageAspectFlags written)
    {
        written &= ImageAspectFlags.DepthBit | ImageAspectFlags.StencilBit;
        if (!state.AspectsKnown || written == 0)
        {
            return state;
        }

        if ((written & state.SampledAspects) != 0)
        {
            return state.WithoutAspects();
        }

        return state with
        {
            Access = state.Access | AccessFlags.DepthStencilAttachmentReadBit | AccessFlags.DepthStencilAttachmentWriteBit,
            WrittenAspects = state.WrittenAspects | written,
        };
    }
}
