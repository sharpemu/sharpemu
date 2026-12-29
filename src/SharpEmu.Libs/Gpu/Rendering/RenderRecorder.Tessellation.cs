// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.GpuCommands.Registers;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Vulkan;
using SharpEmu.Libs.VideoOut;
using Silk.NET.Vulkan;

namespace SharpEmu.Libs.Gpu.Rendering;

internal sealed partial class RenderRecorder
{
    // Consecutive tessellated draws whose hull dispatches were recorded together, in front of the first draw. Each took its
    // own slots of the guest's rings, so no hull waits for the draw in front of it. A draw whose record does not carry the
    // current batch records its own hull into the first slots, which ends the batch.
    private long _hullBatch;
    private static long _hullBatches;
    private const int MaximumHullBatch = 64;
    private readonly List<ResolvedDraw> _hullRun = [];
    // A draw of a batch was recorded without the barrier that lets the next hull reuse its slots.
    private bool _hullSlotsInUse;

    private readonly struct HullLayout
    {
        public required TessellationDrawPrograms Programs { get; init; }
        public required uint Patches { get; init; }
        public required uint TotalPatches { get; init; }
        public required uint PatchesPerGroup { get; init; }
        public required uint GroupsPerBatch { get; init; }
        public required uint PatchFactorBytes { get; init; }
        public required ulong FactorAddress { get; init; }
        public required ulong FactorSize { get; init; }
        public required uint OffchipBuffers { get; init; }
        public required uint OffchipSlotBytes { get; init; }
        public required ulong LocalDataAddress { get; init; }
        public required ulong LocalDataSize { get; init; }
        public required uint LocalDataSlotBytes { get; init; }

        public uint GroupFactorBytes => PatchesPerGroup * PatchFactorBytes;

        public uint Groups(uint patches) => (patches + PatchesPerGroup - 1) / PatchesPerGroup;
    }

    // The first slot of a draw in each ring. The off-chip ring has slots of one size; a group of another draw may use more
    // or fewer bytes of the other two, so those count in bytes.
    internal readonly record struct HullSlots(uint Offchip, ulong Factors, ulong LocalData);

    // Null for a draw without patches.
    private HullLayout? LayOutHull(ResolvedDraw record, GraphicsPrograms programs)
    {
        ref readonly var draw = ref record.Draw;
        var tessellation = programs.Tessellation ?? throw _host.Fatal("The draw has no prepared tessellation programs.");
        var input = tessellation.Hull.Input;
        var layout = tessellation.HullConfiguration;
        var patches = draw.Count / layout.InputControlPoints;
        if (patches == 0) return null;
        var factorIndex = input.Stage.Program!.TessellationFactorBuffer;
        if (factorIndex < 0 || factorIndex >= input.Stage.Resources.Buffers.Length)
            throw _host.Fatal("The tessellation factor buffer is missing from the hull resources.");
        var descriptor = BufferDescriptorWords.From(input.Stage.Resources.Buffers[factorIndex]);
        var factorSize = descriptor.Footprint() ?? throw _host.Fatal("The tessellation factor-ring footprint overflows.");
        var patchFactorBytes = Gen5TessellationBridge.FactorCount(tessellation.Configuration.Domain) * 4;
        var groupFactorBytes = layout.PatchesPerGroup * patchFactorBytes;
        var factorBytes = Math.Min(patches, layout.PatchesPerGroup) * patchFactorBytes;
        if (descriptor.Address == 0 || factorSize < factorBytes || descriptor.SwizzleEnabled || descriptor.AddThreadId)
            throw _host.Fatal("The tessellation factor ring has an invalid address, extent or addressing mode.");
        // Groups that run together take their own off-chip buffer and their own run of the
        // factor ring. Without the guest's off-chip configuration, one group runs at a time.
        var (offchipBuffers, offchipSlotBytes) = Gpu.TessellationOffchip.Configuration;
        var (ringAddress, ringBytes) = (0ul, 0ul);
        var localDataSlotBytes = 0u;
        if (input.Stage.Program!.UsesTessellationLocalDataRing)
        {
            (ringAddress, ringBytes) = input.Stage.Program.Frontend?.TessellationLocalDataRing ?? default;
            localDataSlotBytes = System.Numerics.BitOperations.RoundUpToPowerOf2(Math.Max(input.LocalDataShareDwords, 1u)) * sizeof(uint);
            if (ringAddress == 0 || ringBytes < localDataSlotBytes)
                throw _host.Fatal("The tessellation local data ring is unavailable or smaller than one hull group.");
            // A group also takes a slot of the local data ring, so the ring bounds the groups as well. It does not lift
            // the off-chip bound: a group past the guest's off-chip buffers would write its off-chip data beyond them.
            var ringSlots = (uint)Math.Min(ringBytes / localDataSlotBytes, uint.MaxValue);
            offchipBuffers = offchipBuffers == 0 ? ringSlots : Math.Min(offchipBuffers, ringSlots);
        }
        // Patches are numbered across all instances, so instances share batches; each shader
        // thread splits its patch number into an instance and a patch within it.
        var totalPatches = (ulong)draw.InstanceCount * patches;
        if (totalPatches > uint.MaxValue)
            throw _host.Fatal("The tessellated draw has more patches than one batch numbering covers.");
        return new HullLayout
        {
            Programs = tessellation,
            Patches = patches,
            TotalPatches = (uint)totalPatches,
            PatchesPerGroup = layout.PatchesPerGroup,
            GroupsPerBatch = offchipBuffers == 0 ? 1u : (uint)Math.Clamp(Math.Min(offchipBuffers, factorSize / groupFactorBytes), 1, uint.MaxValue),
            PatchFactorBytes = patchFactorBytes,
            FactorAddress = descriptor.Address,
            FactorSize = factorSize,
            OffchipBuffers = offchipBuffers,
            OffchipSlotBytes = offchipSlotBytes,
            LocalDataAddress = ringAddress,
            LocalDataSize = ringBytes,
            LocalDataSlotBytes = localDataSlotBytes,
        };
    }

    // Collects the draws of one hull batch: false ends it. Nothing lies between them in the stream.
    internal bool TryAddHull(ResolvedDraw? draw)
    {
        if (draw is not { Kind: ResolvedDrawKind.Tessellation } || (draw.HullBatch != 0 && draw.HullBatch == _hullBatch) || _hullRun.Count == MaximumHullBatch ||
            !HullRunsAgain(draw))
        {
            return false;
        }

        _hullRun.Add(draw);
        return true;
    }

    internal void RecordHullRun()
    {
        try
        {
            if (_hullRun.Count > 1) RecordHullBatch(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_hullRun));
        }
        finally
        {
            _hullRun.Clear();
        }
    }

    // Whether a second run of the draw's hull leaves what the first one left. The hull runs twice when a batch ends in front of the draw, and when a worker
    // hands the draw over to the render thread behind the hull.
    internal static bool HullRunsAgain(ResolvedDraw draw) =>
        draw.State.Programs is not { Tessellation.Hull.Input.Stage: { Program: { } hull } stage, VertexInput.Stage: var domain } ||
        (!hull.WritesDeviceAddresses && !Array.Exists(hull.Buffers, static buffer => buffer.Atomic) &&
            !Array.Exists(hull.Images, static image => image.Written) &&
            hull.Bindings?.Find(SharpEmu.ShaderCompiler.Resources.DescriptorBindingKind.GlobalDataShare) is null && !ReadsItsStores(in stage, in domain));

    // Whether the hull reads what it stores, through one descriptor or two: its second run would go on from what the first one left. A group that reads
    // its factors back has stored them before, and what the domain program reads are the off-chip outputs.
    private static bool ReadsItsStores(in ShaderStageResources hull, in ShaderStageResources domain)
    {
        var buffers = hull.Program!.Buffers;
        for (var index = 0; index < buffers.Length; index++)
        {
            if (!buffers[index].Written || index == hull.Program.TessellationFactorBuffer) continue;
            if (buffers[index].Read) return true;
            var stored = BufferDescriptorWords.From(hull.Resources.Buffers[index]);
            if (!Reads(in domain, stored.Address, 1) && Reads(in hull, stored.Address, stored.Footprint() ?? uint.MaxValue)) return true;
        }

        return false;
    }

    private static bool Reads(in ShaderStageResources stage, ulong address, ulong size)
    {
        for (var index = 0; index < (stage.Program?.Buffers.Length ?? 0); index++)
        {
            if (!stage.Program!.Buffers[index].Read) continue;
            var read = BufferDescriptorWords.From(stage.Resources.Buffers[index]);
            if (address < read.Address + (read.Footprint() ?? uint.MaxValue) && read.Address < address + size) return true;
        }

        return false;
    }

    // Records the hulls of the first draws whose slots fit into the rings together, each to run before all of the draws.
    // The caller passes draws with nothing between them in the stream: the guest left their hulls unordered against the
    // draws in front of them. Fewer than two leave everything to RecordTessellation.
    internal int RecordHullBatch(ReadOnlySpan<ResolvedDraw> draws)
    {
        if (draws.Length < 2 || !_host.IsRecording) return 0;
        var fitting = 0;
        HullSlots next = default;
        HullLayout first = default;
        foreach (var draw in draws)
        {
            if (LayOutHull(draw, draw.State.Programs) is not { } layout || layout.OffchipBuffers == 0) break;
            if (fitting == 0) first = layout;
            // One ring for all of them: ranges of different rings could overlap.
            if (layout.FactorAddress != first.FactorAddress || layout.LocalDataAddress != first.LocalDataAddress) break;
            var groups = layout.Groups(layout.TotalPatches);
            var slots = next with
            {
                LocalData = layout.LocalDataSlotBytes == 0 ? next.LocalData
                    : (next.LocalData + layout.LocalDataSlotBytes - 1) / layout.LocalDataSlotBytes * layout.LocalDataSlotBytes,
            };
            next = new HullSlots(slots.Offchip + groups, slots.Factors + (ulong)groups * layout.GroupFactorBytes,
                slots.LocalData + (ulong)groups * layout.LocalDataSlotBytes);
            if (groups > layout.OffchipBuffers || next.Offchip > layout.OffchipBuffers || next.Factors > layout.FactorSize ||
                next.LocalData > layout.LocalDataSize)
                break;
            draw.HullSlots = slots;
            fitting++;
        }

        if (fitting < 2) return 0;
        _host.RunPendingOperations();
        ReleaseHullSlots();
        // The render thread and the workers can both record one draw, so no two batches share a number.
        _hullBatch = Interlocked.Increment(ref _hullBatches);
        for (var index = 0; index < fitting; index++)
        {
            var draw = draws[index];
            var layout = LayOutHull(draw, draw.State.Programs)!.Value;
            var (data, buffers) = HullData(draw, in layout, 0, layout.TotalPatches, draw.HullSlots);
            try
            {
                DispatchHull(in layout, data, buffers, layout.Groups(layout.TotalPatches));
            }
            catch (SerialRequiredException) when (index != 0)
            {
                // The worker still records the draws in front of the one it has to hand over.
                _host.ResetBindings();
                draws[index - 1].EndsHullBatch = true;
                fitting = index;
                break;
            }

            // The images a hull sampled are no bindings of the draws behind the batch, which may render to them.
            _host.ResetBindings();
            draw.HullBatch = _hullBatch;
            draw.EndsHullBatch = index == fitting - 1;
        }

        _host.ShaderWriteBarrier(PipelineStageFlags.ComputeShaderBit);
        if (RenderPhaseProfile.Enabled) TessellationProfile.RecordHullBatch(fitting);
        return fitting;
    }

    private void ReleaseHullSlots()
    {
        if (!_hullSlotsInUse) return;
        _hullSlotsInUse = false;
        _host.EndRendering();
        _host.ShaderWriteHazardBarrier();
    }

    private void RecordTessellation(ResolvedDraw record, ref DrawState state)
    {
        if (LayOutHull(record, state.Programs) is not { } layout) { _host.ResetBindings(); return; }
        var batchCapacity = (ulong)layout.GroupsPerBatch * layout.PatchesPerGroup;
        // A worker that gives the draw up behind its first part leaves that part drawn, and the render thread draws all of them.
        if (_host.IsRecordingWorker && layout.TotalPatches > batchCapacity)
            throw new SerialRequiredException("tessellated draw in parts", resumable: true);

        if (RenderPhaseProfile.Enabled)
        {
            TessellationProfile.RecordDraw(record.Draw.InstanceCount, layout.Patches,
                (long)((layout.TotalPatches + batchCapacity - 1) / batchCapacity), layout.GroupsPerBatch == 1);
        }

        try
        {
            if (record.HullBatch != 0 && record.HullBatch == _hullBatch)
            {
                var (data, buffers) = HullData(record, in layout, 0, layout.TotalPatches, record.HullSlots);
                DrawPatches(record, ref state, in layout, data, buffers, layout.TotalPatches);
                _hullSlotsInUse = true;
                if (record.EndsHullBatch)
                {
                    _hullBatch = 0;
                    ReleaseHullSlots();
                }

                return;
            }

            _hullBatch = 0;
            ReleaseHullSlots();
            for (uint firstPatch = 0; firstPatch < layout.TotalPatches;)
            {
                var batchPatches = (uint)Math.Min(batchCapacity, layout.TotalPatches - firstPatch);
                var (data, buffers) = HullData(record, in layout, firstPatch, batchPatches, default);
                DispatchHull(in layout, data, buffers, layout.Groups(batchPatches));
                _host.ShaderWriteBarrier(PipelineStageFlags.ComputeShaderBit);
                DrawPatches(record, ref state, in layout, data, buffers, batchPatches);
                // The next batch reuses relative patch IDs in the guest rings.
                _hullSlotsInUse = true;
                ReleaseHullSlots();
                firstPatch += batchPatches;
            }
        }
        finally
        {
            _host.ResetBindings();
        }
    }

    private (uint[] Data, TessellationBufferRanges Buffers) HullData(ResolvedDraw record, in HullLayout layout, uint firstPatch, uint patches, HullSlots slots)
    {
        var data = new uint[Gen5TessellationData.DwordCount];
        data[Gen5TessellationData.FirstPatch] = firstPatch;
        data[Gen5TessellationData.PatchCount] = patches;
        data[Gen5TessellationData.VertexOffset] = unchecked((uint)record.TessellationVertexOffset);
        data[Gen5TessellationData.PatchesPerInstance] = layout.Patches;
        data[Gen5TessellationData.IndexSize] = record.TessellationIndexSize;
        data[Gen5TessellationData.FactorBytes] = patches * layout.PatchFactorBytes;
        data[Gen5TessellationData.OffchipOffset] = slots.Offchip * layout.OffchipSlotBytes;
        data[Gen5TessellationData.FactorOffset] = (uint)slots.Factors;
        data[Gen5TessellationData.GroupPatches] = layout.OffchipBuffers == 0 ? 0 : layout.PatchesPerGroup;
        data[Gen5TessellationData.OffchipSlotBytes] = layout.OffchipSlotBytes;
        data[Gen5TessellationData.FactorGroupBytes] = layout.GroupFactorBytes;
        data[Gen5TessellationData.MinimumLevel] = record.Context.ShaderInterface.MinTessellationLevel;
        data[Gen5TessellationData.MaximumLevel] = record.Context.ShaderInterface.MaxTessellationLevel;
        data[Gen5TessellationData.LocalDataSlotBytes] = layout.LocalDataSlotBytes;
        GuestSpan indices = default;
        if (record.TessellationIndexSize != 0)
        {
            var indexAddress = record.TessellationIndexAddress;
            if (indexAddress == 0) throw _host.Fatal("The tessellation indexed draw has no index buffer.");
            var bias = (uint)(indexAddress & 3);
            indices = new(indexAddress - bias, ((ulong)record.Draw.Count * record.TessellationIndexSize + bias + 3) & ~3ul);
            data[Gen5TessellationData.IndexByteOffset] = bias;
        }

        // The native control stage reads the factors from the start of its range, the hull from its descriptor (FactorOffset).
        return (data, new(new(layout.FactorAddress + slots.Factors, layout.FactorSize - slots.Factors), indices,
            new(layout.LocalDataAddress + slots.LocalData, (ulong)layout.Groups(patches) * layout.LocalDataSlotBytes)));
    }

    private void DispatchHull(in HullLayout layout, uint[] data, TessellationBufferRanges buffers, uint groups)
    {
        var hull = layout.Programs.Hull;
        var pipeline = _pipelines.CreateComputePipeline(hull.Input, hull.Program);
        Span<GuestSpan> ranges = stackalloc GuestSpan[3];
        using (_host.BeginPreparation())
        {
            _host.EndRendering();
            // Draws of two workers can share the programs: what belongs to this draw goes on a copy of the stage.
            var stage = hull.Input.Stage with { TessellationData = data, TessellationBuffers = buffers };
            var bindings = PrepareBindings(stage);
            ranges[0] = buffers.Factors;
            var rangeCount = 1;
            if (buffers.Indices.Size != 0) ranges[rangeCount++] = buffers.Indices;
            if (buffers.LocalData.Size != 0) ranges[rangeCount++] = buffers.LocalData;
            _host.PrepareBufferAllocations(ranges[..rangeCount]);
            if (stage.Program!.UsesDeviceAddresses) _host.PrepareDeviceAddresses();
            _host.BindResources(bindings);
            _host.CommitBindings(PipelineBindPoint.Compute, pipeline, [bindings]);
            _host.BindPipeline(PipelineBindPoint.Compute, pipeline);
            _host.Dispatch(groups, 1, 1);
        }
    }

    private void DrawPatches(ResolvedDraw record, ref DrawState state, in HullLayout layout, uint[] data, TessellationBufferRanges buffers, uint patches)
    {
        var draw = record.Draw;
        var programs = state.Programs;
        try
        {
            record.Draw = draw with { Count = patches * layout.Programs.HullConfiguration.InputControlPoints, InstanceCount = 1 };
            RecordDrawCommands(record, ref state, inPlace: false, out _,
                programs.VertexInput.CopyWithStage(programs.VertexInput.Stage with { TessellationData = data, TessellationBuffers = buffers }));
        }
        finally
        {
            // The hull of the next part reads all indices of the draw, and so does the render thread when it records the draw again.
            record.Draw = draw;
        }
    }
}
