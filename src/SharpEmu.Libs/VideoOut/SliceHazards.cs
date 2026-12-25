// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Gpu.Vulkan;
using Silk.NET.Vulkan;

namespace SharpEmu.Libs.VideoOut;

// The image accesses one slice recorded so far; the barrier before the slice covers everything
// earlier, so only accesses inside the slice need barriers against each other.
internal sealed class SliceHazards
{
    private const AccessFlags WriteAccess = AccessFlags.TransferWriteBit | AccessFlags.ShaderWriteBit | AccessFlags.MemoryWriteBit |
                                            AccessFlags.ColorAttachmentWriteBit | AccessFlags.DepthStencilAttachmentWriteBit;
    private const AccessFlags TransferAccess = AccessFlags.TransferReadBit | AccessFlags.TransferWriteBit;

    private readonly Dictionary<CachedImage, ImageAccessState> _states = new(ReferenceEqualityComparer.Instance);
    private readonly List<ImageMemoryBarrier2> _barriers = new();

    public void Reset() => _states.Clear();

    public static PipelineStageFlags StagesOf(AccessFlags access)
    {
        PipelineStageFlags stage = 0;
        if ((access & TransferAccess) != 0)
        {
            stage |= PipelineStageFlags.TransferBit;
        }

        if (access == 0 || (access & ~TransferAccess) != 0)
        {
            stage |= PipelineStageFlags.AllGraphicsBit | PipelineStageFlags.ComputeShaderBit;
        }

        return stage;
    }

    // The barriers the access needs against this slice's earlier accesses of the image; empty on the
    // first access. The returned list is reused by the next call.
    public List<ImageMemoryBarrier2> Transition(CachedImage image, AccessFlags access, PipelineStageFlags stage, out PipelineStageFlags sourceStages, bool guest = false,
        DepthAspectUse depth = default)
    {
        _barriers.Clear();
        sourceStages = 0;
        var next = new ImageAccessState(stage, access, ImageLayout.General, guest);
        // the slice's accesses are whole-image ones. One that names its aspects
        // starts a named state (after the slice's leading barrier, or a barrier below); one that does not makes the state forget.
        var named = depth.Known && DepthAspectRule.Names(access);
        if (named)
        {
            next = DepthAspectRule.Begin(next, depth);
        }

        if (_states.TryGetValue(image, out var state))
        {
            if (state.AspectsKnown && !named)
            {
                state = state.WithoutAspects();
            }
            else if (named && DepthAspectRule.Decides(state, access))
            {
                if (!DepthAspectRule.Conflicts(state, depth))
                {
                    ImageAccessState.BarriersElided.Increment();
                    _states[image] = DepthAspectRule.Join(state, access, stage, depth);
                    return _barriers;
                }

                // Named aspects conflict: a barrier even where the access masks alone would take none.
                AddBarrier(image, state, access);
                sourceStages = state.Stage;
                _states[image] = next;
                return _barriers;
            }

            if (state.RepeatsGuestStorageAccess(access, guest))
            {
                ImageAccessState.BarriersElided.Increment();
                _states[image] = state with { Stage = state.Stage | stage };
                return _barriers;
            }

            var repeatedWrite = (state.Access & WriteAccess) != 0;
            if ((state.Access != access || repeatedWrite) && (state.RepeatsAttachmentAccess(access) || state.ReadsAfterRead(access) || state.CoversRead(access, stage)))
            {
                if (GpuSyncProfile.Enabled)
                {
                    BarrierTally.CountAvoidableImageBarrier(in state, access);
                }

                ImageAccessState.BarriersElided.Increment();
                _states[image] = state with { Stage = state.Stage | stage, Access = state.Access | access };
                return _barriers;
            }

            if (state.Access != access || repeatedWrite)
            {
                AddBarrier(image, state, access);
                sourceStages = state.Stage;
            }
            else
            {
                next = state with { Stage = state.Stage | stage };
            }
        }

        _states[image] = next;
        return _barriers;
    }

    private void AddBarrier(CachedImage image, in ImageAccessState state, AccessFlags access)
    {
        _barriers.Add(new ImageMemoryBarrier2
        {
            SType = StructureType.ImageMemoryBarrier2,
            SrcAccessMask = VulkanSynchronization.Access(state.Access),
            DstAccessMask = VulkanSynchronization.Access(access),
            OldLayout = ImageLayout.General,
            NewLayout = ImageLayout.General,
            SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
            DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
            Image = image.Backing.Handle,
            SubresourceRange = new ImageSubresourceRange(ViewFormatRules.FullAspects(image.Backing.Format), 0, Vk.RemainingMipLevels, 0, Vk.RemainingArrayLayers),
        });
        ImageAccessState.Barriers.Increment();
    }

    // an in-place draw's attachment writes, recorded without a transition (DepthAspectRule).
    public void NoteAttachmentWrites(CachedImage image, ImageAspectFlags written)
    {
        if (_states.TryGetValue(image, out var state) && state.AspectsKnown)
        {
            _states[image] = DepthAspectRule.NoteAttachmentWrites(state, written);
        }
    }
}
