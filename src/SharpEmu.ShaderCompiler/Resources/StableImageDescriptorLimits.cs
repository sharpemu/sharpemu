// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.ShaderCompiler.Resources;

// Zero limits preserve compact bindings. Admission depends only on the immutable plan and host
// limits, never on descriptor equality or the current image formats. Samplers still coalesce.
public readonly record struct StableImageDescriptorLimits(
    uint SampledImages, uint StorageImages, uint Samplers, uint StorageBuffers, uint Resources)
{
    public bool FitsAlongsideBindlessHeap { get; init; }
    public bool DynamicStorageImageIndexing { get; init; }
    public bool NonUniformStorageImageIndexing { get; init; }

    internal bool FitsDenseStorageTables(ShaderResourcePlan plan)
    {
        var info = plan.Info;
        if (plan.Stage != ShaderStage.Compute || Resources == 0 || plan.IndirectImages.Count == 0 ||
            info.UsesBindlessHeap && !FitsAlongsideBindlessHeap || info.UsesCallRecords || info.UsesCallMarks ||
            Gen5ShaderCallLinker.IsLinked(plan.Graph.Program) || plan.BufferCandidateTables.Count != 0)
            return false;

        ulong sampled = 0, storage = 0;
        foreach (var image in info.Images)
        {
            var selector = plan.DescriptorSources[(int)image.Source].IndirectImage;
            if (image.ResourceClass == ImageResourceClass.Sampled && selector is null) sampled++;
            else if (image.ResourceClass != ImageResourceClass.Storage || image.MipMode == ImageMipMode.DynamicStorage)
                return false;
            else if (selector is null) storage++;
            else if (selector is { Dense: true, WaveIndexed: null, KeyBound: > 1 } && !image.Atomic && !image.RawLoad)
                storage += selector.KeyBound;
            else return false;
        }

        var buffers = (ulong)info.Buffers.Count + 8;
        var samplers = (ulong)info.Samplers.Count * 4;
        return sampled <= SampledImages && storage <= StorageImages && samplers <= Samplers &&
            buffers <= StorageBuffers && sampled + storage + buffers <= Resources;
    }

    internal bool Fits(ShaderResourcePlan plan, bool pairedCompare = false)
    {
        var info = plan.Info;
        // The caller passes the stage's own budget: graphics stages share a set when a pipeline is built whole
        // (ShaderDescriptorLimits.GraphicsImageLimits). Linked, heap and candidate layouts need a separate
        // bound on their full demand; dynamic storage images can add a descriptor for every mip.
        if (Resources == 0 || info.Images.Count == 0 ||
            plan.RequiresSpecializationMemory || plan.IndirectImages.Count != 0 || plan.BufferCandidateTables.Count != 0 ||
            info.UsesBindlessHeap || info.UsesCallRecords || info.UsesCallMarks ||
            Gen5ShaderCallLinker.IsLinked(plan.Graph.Program) ||
            plan.Graph.Program.Instructions.Any(instruction => instruction.Opcode is "SSwappcB64" or "SCallB64") ||
            plan.DescriptorSources.Any(source => source.IndirectImage is not null) ||
            info.Images.Any(image => image.IndirectRoot != DescriptorConstants.NoIndex ||
                image.MipMode != ImageMipMode.None || image.MipCount != 1 ||
                image.ResourceClass is not (ImageResourceClass.Sampled or ImageResourceClass.Storage)))
            return false;

        ulong sampled = (ulong)info.Images.Count(image => image.ResourceClass == ImageResourceClass.Sampled);
        ulong storage = (ulong)info.Images.Count - sampled;
        if (pairedCompare) sampled += (ulong)info.Images.Count(RuntimeDepthCompare.CanPair);
        // Point-filter copies and then depth-compare copies can each double the sampler count.
        ulong samplers = (ulong)info.Samplers.Count * 4;
        // Reserve all optional ordinary helpers: flattened table, shader data and mip statistics.
        ulong buffers = (ulong)info.Buffers.Count + 3;
        if (info.UsesDeviceAddresses) buffers += 2; // Page table and fault buffer.
        if (info.UsesDeviceAddressFallback) buffers++;
        if (info.Images.Any(image => image.Atomic && !image.Atomic64)) buffers++;
        if (BindingLayout.UsesGlobalDataShare(plan.Graph.Program)) buffers++;
        return sampled <= SampledImages && storage <= StorageImages && samplers <= Samplers &&
            buffers <= StorageBuffers && sampled + storage + buffers <= Resources;
    }

    // Materialization supplies the actual number of candidates, mip views and buffer slots.
    // The host already reserved the other graphics stage's share when it supplied these limits.
    internal bool FitsMaterialized(ShaderResourcePlan plan, ResourceSpecialization specialization)
    {
        var info = plan.Info;
        if (Resources == 0 || (info.UsesBindlessHeap && !FitsAlongsideBindlessHeap) ||
            info.UsesCallRecords || info.UsesCallMarks || specialization.Images.Count < info.Images.Count)
            return false;
        ulong sampled = 0, storage = 0;
        for (var i = 0; i < specialization.Images.Count; i++)
        {
            var image = specialization.Images[i];
            var index = i < info.Images.Count ? (uint)i : image.IndirectRoot;
            if (index >= info.Images.Count) return false;
            if (info.Images[(int)index].ResourceClass == ImageResourceClass.Sampled) sampled++;
            else storage += image.MipCount;
        }
        var buffers = (ulong)specialization.Buffers.Count + 7; // table, shader data, GDS, address helpers and mip statistics
        if (specialization.Images.Any(image => image.ConversionFormat == GuestImageFormat.Format8Uint)) buffers++;
        var samplers = (ulong)info.Samplers.Count * 4;
        return sampled <= SampledImages && storage <= StorageImages && samplers <= Samplers &&
            buffers <= StorageBuffers && sampled + storage + buffers <= Resources;
    }
}
