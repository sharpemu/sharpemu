// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using Silk.NET.Vulkan;

namespace SharpEmu.Libs.Gpu.Images;

public sealed unsafe partial class CachedImage
{
    private static long _identities;

    internal readonly long Identity = Interlocked.Increment(ref _identities);
    internal ulong DirectUseFrame = ulong.MaxValue;

    private static long _writer;
    private static long _writerFirst;

    private void NoteWriter()
    {
        if (_writer == Identity) return;
        _writer = Identity;
        _writerFirst = GpuWriteSequence;
    }

    internal bool IsOnlyWriterSince(long sequence) => _writer == Identity && _writerFirst <= sequence + 1;

    internal bool KeepsBacking(int backingGeneration) => BackingGeneration == backingGeneration && (Registered || ImageDescription.IsEmptyRange(Description.Data));

    internal bool IsReadyToStore(int backingGeneration, ulong tick)
    {
        if (!_gpuModified || GpuWriteTick != tick || _cpuDirty || _maybeCpuDirty || _bufferModified || _bufferHoldsGpuContents || RawWriteAfterGpuWrite || HasReadbackWindow ||
            _readbackOwnership is not null || SyncedColor is not null || DimensionTwin is not null || KeptAlias is not null ||
            Parked || Binding.NeedsRebind || DepthOwner.IsValid || !Registered)
        {
            return false;
        }

        var backing = Backing;
        return BackingGeneration == backingGeneration && backing.SubresourceStates is null && backing.State.RepeatsGuestStorageAccess(ImageAccessState.GuestStorageAccess, guest: true);
    }

    // Whether a sample may find a depth clear pending (GuestImageCache.SampleClearsDepth).
    internal bool MayClearDepthBeforeSample =>
        Description.IsDepth && MetadataRegistration is { Kind: SurfaceMetadataKind.HTile, Invalidated: false } metadata &&
        (metadata.HasDepthClearValue || metadata.MaskedDepthClear) &&
        (Description.Resources.Layers == 1 ? metadata.IsSliceClear(0) : (HtileClear.Layers & SampledLayers) != 0 && HtileClear.Sequence == ContentSequence);

    private bool HoldsSampledContents(int backingGeneration) =>
        !_cpuDirty && !_maybeCpuDirty && !_bufferModified && !Parked && !Binding.NeedsRebind && !DepthOwner.IsValid &&
        (Registered || ImageDescription.IsEmptyRange(Description.Data)) && !MayClearDepthBeforeSample &&
        BackingGeneration == backingGeneration && Backing.SubresourceStates is null;

    internal bool IsReadyToSample(int backingGeneration) => HoldsSampledContents(backingGeneration) && Backing.State.SamplesWithoutBarrier;

    internal bool IsReadyToSampleAttached(int backingGeneration, ImageAspectFlags sampled, ImageAspectFlags written)
    {
        if (!HoldsSampledContents(backingGeneration)) return false;
        const PipelineStageFlags stages = PipelineStageFlags.AllGraphicsBit | PipelineStageFlags.ComputeShaderBit;
        var access = AccessFlags.ShaderReadBit | AccessFlags.DepthStencilAttachmentReadBit | (written != 0 ? AccessFlags.DepthStencilAttachmentWriteBit : 0);
        ref readonly var state = ref Backing.State;
        return DepthAspectRule.Decides(in state, access) && !DepthAspectRule.Conflicts(in state, DepthAspectUse.Named(sampled, written)) &&
            (state.Access & access) == access && (state.Stage & stages) == stages &&
            (state.SampledAspects & sampled) == sampled && (state.WrittenAspects & written) == written;
    }
}
