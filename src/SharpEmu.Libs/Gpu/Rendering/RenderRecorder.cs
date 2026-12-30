// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SharpEmu.HLE.Diagnostics;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.Libs.VideoOut;
using Silk.NET.Vulkan;

namespace SharpEmu.Libs.Gpu.Rendering;

internal sealed partial class RenderRecorder : IResolvedCommandSink
{
    private const uint TransientIndexAlignment = 16;

    private readonly IRenderHost _host;
    private readonly IShaderPipelineProvider _pipelines;
    private readonly bool _strictDrawResources;
    private readonly RecordPool _pool;
    private readonly PendingGpuWrites? _pendingWrites;
    private readonly bool _returnsRecords;
    private readonly HashSet<(ulong ShaderHash, ImageType ImageType, ImageViewType ViewType)> _reportedDrawImageTypeMismatches = [];
    private readonly BufferBinding[] _vertexBindings = new BufferBinding[VertexInputInfo.MaxBuffers];
    private readonly VertexBufferRange[] _vertexRanges = new VertexBufferRange[VertexInputInfo.MaxBuffers];
    private readonly KeptPipeline _pipeline = new();
    private readonly InPlaceDraw _inPlace = new();
    private DrawState _scratchState = DrawState.Create();
    // Direct draws can replace the kept targets without updating the scratch draw.
    private bool _scratchHasFoundTargets;
    private bool _scratchHasRendering;
    private long _sequence;
    private static int _meshDrawsOverLimits;
    private static readonly ThreadCounter _inPlaceDraws = new();
    private static readonly ThreadCounter _inPlaceRefused = new();

    private static readonly ThreadCounter _drawReplays = new();
    private static readonly ThreadCounter _drawReplayMisses = new();
    private static readonly bool DrawReplayEnabled = Environment.GetEnvironmentVariable("SHARPEMU_DRAW_REPLAY") != "0";
    private readonly Dictionary<ShaderProgramInfo, bool> _replayablePrograms = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<ShaderProgramInfo, bool> _tableReplayablePrograms = new(ReferenceEqualityComparer.Instance);
    private bool _replayValid;
    private long _replaySequence;
    // The place of the draw in its batch, which is one item of the stream.
    private int _batchDraw;
    private int _replayBatchDraw;
    private ShaderStageResources _replayVertex;
    private ShaderStageResources _replayPixel;
    private VertexInputBuffer[] _replayVertexBuffers = [];
    private VertexAttributeResource[] _replayVertexAttributes = [];
    private bool _replayPixelActive;
    private bool _replayCanShareRun;

    private static bool OnlyTableInputsDiffer(int mismatch, in ShaderStageResources current, in ShaderStageResources kept) =>
        mismatch is 3 or 4 && current.Program?.Bindings is { UsesTableBlock: true, UsesPushData: true } &&
        StageInputMismatchAfterTable(in current, in kept) < 0;

    private static readonly string[] ReplayMissNames =
        ["sequence", "pixel_active", "vertex_program", "vertex_images", "vertex_samplers", "vertex_buffers", "vertex_table", "vertex_extras",
         "vertex_ranges", "vertex_heaps", "vertex_mips",
         "pixel_program", "pixel_images", "pixel_samplers", "pixel_buffers", "pixel_table", "pixel_extras", "pixel_ranges", "pixel_heaps", "pixel_mips",
         "vertex_input", "targets", "host", "guard"];
    private static readonly ThreadCounter[] _replayMisses = Array.ConvertAll(ReplayMissNames, _ => new ThreadCounter());

    private static bool ReplayMiss(int reason)
    {
        _replayMisses[reason].Increment();
        _drawReplayMisses.Increment();
        return false;
    }

    private static string TakeReplayMisses()
    {
        var parts = new List<string>();
        for (var index = 0; index < ReplayMissNames.Length; index++)
        {
            var count = _replayMisses[index].Take();
            if (count != 0)
            {
                parts.Add(FormattableString.Invariant($"{ReplayMissNames[index]}:{count}"));
            }
        }

        return parts.Count == 0 ? "none" : string.Join(",", parts);
    }

    private static readonly string[] SealRefusalNames = ["kind", "writes", "trace", "tessellation", "targets", "vertex", "pixel", "sequence"];
    private static readonly ThreadCounter[] _sealRefusals = Array.ConvertAll(SealRefusalNames, _ => new ThreadCounter());
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _unreplayablePrograms = new();

    private static string TakeSealRefusals()
    {
        var parts = new List<string>();
        for (var index = 0; index < SealRefusalNames.Length; index++)
        {
            var count = _sealRefusals[index].Take();
            if (count != 0)
            {
                parts.Add(FormattableString.Invariant($"{SealRefusalNames[index]}:{count}"));
            }
        }

        return parts.Count == 0 ? "none" : string.Join(",", parts);
    }

    private static string DescribeUnreplayablePrograms() =>
        _unreplayablePrograms.IsEmpty ? "none" : string.Join(",", _unreplayablePrograms.Select(pair => FormattableString.Invariant($"{pair.Key}:{pair.Value}")));

    public static string TakeInPlaceReport() => FormattableString.Invariant(
        $"in_place={_inPlaceDraws.Take()} in_place_refused={_inPlaceRefused.Take()} draw_replays={_drawReplays.Take()} draw_replay_misses={_drawReplayMisses.Take()} ") +
        "replay_seal_refused=" + TakeSealRefusals() + " replay_miss=" + TakeReplayMisses() + " unreplayable_programs=" + DescribeUnreplayablePrograms() +
        " " + TakeDispatchReplayReport();

    private const uint DepthTargetBit = 1u << RenderingState.ColorAttachmentCapacity;

    private sealed class InPlaceDraw
    {
        public bool Valid;
        public DrawScopeToken Token;
        public ulong ContextStamp;
        public ulong DynamicStamp;
        public uint TargetVersion;
        public ulong VertexProgram;
        public ulong PixelProgram;
        public bool PixelActive;
        public uint FoundCount;
        public TargetLayoutStamp FoundLayout;
        public uint AdjustedTargets;
        public bool DepthResolved;
        public readonly ResourceSlotIdentifier[] Found = new ResourceSlotIdentifier[RenderingState.ColorAttachmentCapacity];
        public ResourceSlotIdentifier FoundDepth;
        public readonly ColorTargetResolution[] RequestedColors = new ColorTargetResolution[RenderingState.ColorAttachmentCapacity];
        public readonly ColorTargetResolution[] FoundResolutions = new ColorTargetResolution[RenderingState.ColorAttachmentCapacity];
        public readonly uint[] FoundSlots = new uint[RenderingState.ColorAttachmentCapacity];
        public bool FoundDepthTarget;
        public DepthTargetState RequestedDepth;
        public DepthTargetState FoundDepthState;
        public uint AcquiredCount;
        public readonly ImageView[] Views = new ImageView[RenderingState.ColorAttachmentCapacity];
        public readonly uint[] Slots = new uint[RenderingState.ColorAttachmentCapacity];
        public ImageView DepthView;
        public RenderingState Rendering;
    }

    private static readonly bool InPlaceByTargets = Environment.GetEnvironmentVariable("SHARPEMU_INPLACE_BY_TARGETS") != "0";

    private bool RepeatsPreviousTargets(ResolvedDraw record, in DrawState state, DrawScopeToken token, out uint restoreMask)
    {
        restoreMask = uint.MaxValue;
        var kept = _inPlace;
        if (!kept.Valid || !token.IsActive || token != kept.Token || ImageClearTrace.Enabled ||
            state.ColorCount != kept.FoundCount || state.DepthResolved != kept.DepthResolved)
        {
            return false;
        }

        if (!InPlaceByTargets)
        {
            return state.PixelActive == kept.PixelActive &&
                record.ContextStamp == kept.ContextStamp && record.DynamicStamp == kept.DynamicStamp && record.TargetVersion == kept.TargetVersion &&
                state.Programs.Vertex.Id == kept.VertexProgram && state.Programs.Pixel.Id == kept.PixelProgram;
        }

        var sameLayout = state.Targets.Matches(kept.FoundLayout);
        for (var index = 0; index < state.ColorCount; index++)
        {
            if (state.Colors[index].Slot != kept.FoundSlots[index] ||
                (!sameLayout && !SameColorTarget(in state.Colors[index].Resolution, in kept.RequestedColors[index])))
            {
                return false;
            }
        }

        if (sameLayout)
        {
            restoreMask = kept.AdjustedTargets;
            return true;
        }

        return state.Depth.HasTarget == kept.FoundDepthTarget && (!state.Depth.HasTarget || SameDepthAttachment(in state.Depth.Target, in kept.RequestedDepth));
    }

    internal static bool SameColor(in ColorTargetState current, in ColorTargetState kept) => current.Slot == kept.Slot && SameColorTarget(in current.Resolution, in kept.Resolution);

    private static bool SameColorTarget(in ColorTargetResolution current, in ColorTargetResolution kept) =>
        current.BaseAddress == kept.BaseAddress && current.BackingSize == kept.BackingSize &&
        current.Extent.Width == kept.Extent.Width && current.Extent.Height == kept.Extent.Height &&
        current.BaseMipLevel == kept.BaseMipLevel && current.BaseArrayLayer == kept.BaseArrayLayer && current.Samples == kept.Samples &&
        current.ExportMapping.Packed == kept.ExportMapping.Packed && current.MetadataClearSupported == kept.MetadataClearSupported &&
        current.MetadataFixedClearSupported == kept.MetadataFixedClearSupported &&
        current.ColorClearValue.Uint32_0 == kept.ColorClearValue.Uint32_0 && current.ColorClearValue.Uint32_1 == kept.ColorClearValue.Uint32_1 &&
        current.ColorClearValue.Uint32_2 == kept.ColorClearValue.Uint32_2 && current.ColorClearValue.Uint32_3 == kept.ColorClearValue.Uint32_3 &&
        GuestImageCache.SameRequest(current.Request, kept.Request);

    private static bool SameDepthTarget(in DepthTargetResolution current, in DepthTargetResolution kept) =>
        current.Format == kept.Format && current.Width == kept.Width && current.Height == kept.Height && current.Samples == kept.Samples &&
        current.HasStencil == kept.HasStencil && current.HasHtile == kept.HasHtile && current.DepthAddress == kept.DepthAddress &&
        current.DepthSize == kept.DepthSize && current.StencilAddress == kept.StencilAddress && current.StencilSize == kept.StencilSize &&
        current.HtileAddress == kept.HtileAddress && current.HtileSize == kept.HtileSize && current.DepthClearEnabled == kept.DepthClearEnabled &&
        current.StencilClearEnabled == kept.StencilClearEnabled && current.DepthWriteDisabled == kept.DepthWriteDisabled &&
        current.StencilWriteDisabled == kept.StencilWriteDisabled && GuestImageCache.SameRequest(current.Request, kept.Request);

    private static bool SameDepthAttachment(in DepthTargetState current, in DepthTargetState kept)
    {
        var format = current.Target.Format;
        return SameDepthTarget(current.Target, kept.Target) &&
            current.State.AttachmentWriteAspects(format) == kept.State.AttachmentWriteAspects(format) &&
            // Only an acquisition for a stencil test brought the stencil plane into the image (GuestImageCache.AcquireDepthTargetCore).
            (kept.State.StencilTestEnabled || !current.State.StencilTestEnabled) &&
            current.State.DepthClearEnabled == kept.State.DepthClearEnabled &&
            current.State.DepthClearValue.Equals(kept.State.DepthClearValue) &&
            current.State.StencilClearEnabled == kept.State.StencilClearEnabled &&
            current.State.StencilClearValue == kept.State.StencilClearValue;
    }

    private void BindFoundTarget(ref ResourceSlotIdentifier image, ResourceSlotIdentifier found)
    {
        image = found;
        _host.BindRenderTarget(found);
    }

    private void RestoreFoundTargets(ref DrawState state, uint restoreMask)
    {
        if (restoreMask != 0)
        {
            RestoreAdjustedTargets(ref state, restoreMask);
            return;
        }

        var kept = _inPlace;
        for (var index = 0; index < state.ColorCount; index++)
            BindFoundTarget(ref state.Colors[index].Image, kept.Found[index]);
        if (state.DepthResolved) BindFoundTarget(ref state.Depth.Image, kept.FoundDepth);
    }

    // Keep large resolution temporaries off the bind-only path.
    private void RestoreAdjustedTargets(ref DrawState state, uint restoreMask)
    {
        var kept = _inPlace;
        for (var index = 0; index < state.ColorCount; index++)
        {
            if ((restoreMask & (1u << index)) != 0)
                state.Colors[index].Resolution = kept.FoundResolutions[index];
            BindFoundTarget(ref state.Colors[index].Image, kept.Found[index]);
        }

        if (state.DepthResolved)
        {
            if ((restoreMask & DepthTargetBit) != 0)
                state.Depth.Target = state.Depth.Target with { Target = kept.FoundDepthState.Target };
            BindFoundTarget(ref state.Depth.Image, kept.FoundDepth);
        }
    }

    private bool TryRestoreAttachments(ref DrawState state)
    {
        var kept = _inPlace;
        if (state.ColorCount != kept.AcquiredCount || _host.DrawScope != kept.Token)
        {
            return false;
        }

        for (var index = 0; index < state.ColorCount; index++)
        {
            if (state.Colors[index].Slot != kept.Slots[index])
            {
                return false;
            }
        }

        for (var index = 0; index < state.ColorCount; index++)
        {
            state.Colors[index].View = kept.Views[index];
        }

        if (state.Depth.HasTarget)
        {
            state.Depth.View = kept.DepthView;
            state.Depth.MetadataClear = state.Depth.StencilMetadataClear = false;
            _host.KeepDepthAttachment(in state.Depth);
        }

        if (!_scratchHasRendering) state.Rendering = kept.Rendering;
        _scratchHasRendering = true;
        return true;
    }

    private void NoteFoundTargets(in DrawState requested, ref DrawState state)
    {
        var kept = _inPlace;
        _scratchHasFoundTargets = false;
        kept.FoundCount = state.ColorCount;
        kept.FoundLayout = requested.Targets;
        kept.AdjustedTargets = 0;
        for (var index = 0; index < state.ColorCount; index++)
        {
            kept.Found[index] = state.Colors[index].Image;
            kept.RequestedColors[index] = requested.Colors[index].Resolution;
            kept.FoundResolutions[index] = state.Colors[index].Resolution;
            kept.FoundSlots[index] = state.Colors[index].Slot;
            ref readonly var original = ref kept.RequestedColors[index];
            ref readonly var found = ref kept.FoundResolutions[index];
            // View equality uses floating-point == and rejects a NaN even against itself.
            if (float.IsNaN(original.Request.View.MinLod)) kept.FoundLayout = default;
            if (original.Extent.Width != found.Extent.Width || original.Extent.Height != found.Extent.Height ||
                original.BaseMipLevel != found.BaseMipLevel || original.BaseArrayLayer != found.BaseArrayLayer ||
                !IdenticalAttachmentRequest(original.Request, found.Request))
                kept.AdjustedTargets |= 1u << index;
        }

        kept.FoundDepthTarget = state.Depth.HasTarget;
        kept.RequestedDepth = requested.Depth.Target;
        kept.FoundDepthState = state.Depth.Target;
        if (requested.Depth.HasTarget && float.IsNaN(kept.RequestedDepth.Target.Request.View.MinLod)) kept.FoundLayout = default;
        if (state.DepthResolved && (kept.RequestedDepth.Target.Width != kept.FoundDepthState.Target.Width ||
            kept.RequestedDepth.Target.Height != kept.FoundDepthState.Target.Height ||
            !IdenticalAttachmentRequest(kept.RequestedDepth.Target.Request, kept.FoundDepthState.Target.Request)))
            kept.AdjustedTargets |= DepthTargetBit;

        kept.DepthResolved = state.DepthResolved;
        kept.FoundDepth = state.DepthResolved ? state.Depth.Image : default;
    }

    // FindAttachment takes a request by reference. Any difference, including padding or an equal but
    // distinct trace string, conservatively keeps the complete restore for this slot.
    private static bool IdenticalAttachmentRequest(in ImageRequest left, in ImageRequest right) =>
        left.Role == right.Role && ReferenceEquals(left.TraceTextureDescriptor, right.TraceTextureDescriptor) &&
        left.TraceTextureMetadataAddress == right.TraceTextureMetadataAddress &&
        left.TraceMetadataCompress == right.TraceMetadataCompress && left.TraceWriteCompress == right.TraceWriteCompress &&
        IdenticalBytes(left.View, right.View) && IdenticalBytes(left.Description, right.Description);

    private static bool IdenticalBytes<T>(in T left, in T right) where T : unmanaged =>
        MemoryMarshal.AsBytes(new ReadOnlySpan<T>(in left)).SequenceEqual(MemoryMarshal.AsBytes(new ReadOnlySpan<T>(in right)));

    private void KeepTargets(ResolvedDraw record, ref DrawState state, bool reusedAttachments)
    {
        var kept = _inPlace;
        var token = _host.DrawScope;
        kept.Valid = token.IsActive && (token == kept.Token || HoldsFoundTargets());
        kept.Token = token;
        kept.ContextStamp = record.ContextStamp;
        kept.DynamicStamp = record.DynamicStamp;
        kept.TargetVersion = record.TargetVersion;
        kept.VertexProgram = state.Programs.Vertex.Id;
        kept.PixelProgram = state.Programs.Pixel.Id;
        kept.PixelActive = state.PixelActive;
        if (reusedAttachments) return;

        kept.AcquiredCount = state.ColorCount;
        for (var index = 0; index < state.ColorCount; index++)
        {
            kept.Views[index] = state.Colors[index].View;
            kept.Slots[index] = state.Colors[index].Slot;
        }

        kept.DepthView = state.Depth.View;
        kept.Rendering = state.Rendering;
        _scratchHasRendering = Unsafe.AreSame(ref state, ref _scratchState);
    }

    private bool HoldsFoundTargets()
    {
        var kept = _inPlace;
        for (var index = 0; index < kept.FoundCount; index++)
        {
            if (!_host.HoldsImage(kept.Found[index])) return false;
        }

        return !kept.DepthResolved || _host.HoldsImage(kept.FoundDepth);
    }

    private void BeginDrawRendering(ref DrawState state, bool reusedAttachments)
    {
        // Binding resources can end the scope after attachment reuse. Its metadata load clears
        // already ran, so reopening the scope must preserve the pixels drawn since then.
        if (reusedAttachments && _host.DrawScope.Scope != _inPlace.Token.Scope)
        {
            for (var index = 0; index < state.Rendering.ColorAttachmentCount; index++)
            {
                ref var color = ref state.Rendering.ColorAttachments[index];
                color = color with { IsClear = false };
            }

            ref var depth = ref state.Rendering.DepthStencilAttachment;
            depth = depth with { DepthClear = state.Depth.Target.State.DepthClearEnabled, StencilClear = state.Depth.Target.State.StencilClearEnabled };
            _inPlace.Rendering = state.Rendering;
        }

        _host.BeginRendering(in state.Rendering);
    }

    private struct VertexBufferRange
    {
        public ulong BaseAddress;
        public ulong RequestedEnd;
        public ulong AcquiredEnd;
        public BufferBinding Binding;

        public readonly ulong RequestedSize => RequestedEnd - BaseAddress;
    }

    private readonly record struct PreparedIndexBuffer(BufferBinding Binding, ulong Size, IndexType Type);

    public RenderRecorder(IRenderHost host, IShaderPipelineProvider pipelines, bool strictDrawResources, PendingGpuWrites? pendingWrites = null, RecordPool? pool = null,
        bool returnsRecords = true)
    {
        _host = host;
        _returnsRecords = returnsRecords;
        _pipelines = pipelines;
        _strictDrawResources = strictDrawResources;
        _pendingWrites = pendingWrites;
        _pool = pool ?? new RecordPool();
    }

    public long NextSequence() => ++_sequence;

    public void Record(ResolvedDraw record)
    {
        try
        {
            RecordDraw(record);
        }
        finally
        {
            _pendingWrites?.Release(record.Sequence);
            if (_returnsRecords)
            {
                _pool.Return(record);
            }
        }
    }

    internal void RecordBatchDraw(ResolvedDraw record, int index)
    {
        _batchDraw = index;
        try { RecordDraw(record); }
        finally { _batchDraw = 0; }
    }

    private void RecordDraw(ResolvedDraw record)
    {
        var offsets = record.IndirectOffsets;
        RecordDraw(record, out var issuedRun);
        if (issuedRun || offsets is null) return;

        var first = record.Emission;
        try
        {
            record.IndirectOffsets = null;
            foreach (var offset in offsets.AsSpan(1))
            {
                record.Emission = first with { IndirectArgumentsAddress = first.IndirectArgumentsAddress + offset };
                RecordDraw(record, out _);
            }
        }
        finally
        {
            record.IndirectOffsets = offsets;
            record.Emission = first;
        }
    }

    private void RecordDraw(ResolvedDraw record, out bool issuedRun)
    {
        issuedRun = false;
        if (record.Announce)
        {
            if (!_host.IsRecording)
            {
                throw _host.Fatal(record.Debug.Operation == RecordedOperation.DrawIndex
                    ? "An indexed draw has no recording command buffer."
                    : "An automatic draw has no recording command buffer.");
            }

            _host.RunPendingOperations();
            SetDebugInformation(in record.Debug);
        }

        ref var state = ref _scratchState;
        var restoreMask = 0u;
        var inPlace = record.Kind == ResolvedDrawKind.Draw && RepeatsPreviousTargets(record, in record.State, _host.DrawScope, out restoreMask);
        if (inPlace && _scratchHasFoundTargets && InPlaceByTargets && record.State.Targets.Matches(_inPlace.FoundLayout))
        {
            // RestoreFoundTargets will bind the images again. The next acquisition supplies views and pending clears.
            DrawState.CopyPrograms(ref state, in record.State);
            for (var index = 0; index < state.ColorCount; index++) state.Colors[index].View = default;
            state.Depth.View = default;
            state.Depth.MetadataClear = state.Depth.StencilMetadataClear = false;
            restoreMask = 0;
        }
        else
        {
            DrawState.CopyBound(ref state, in record.State);
        }

        _scratchHasFoundTargets = false;
        if (record.Kind != ResolvedDrawKind.Draw)
        {
            _inPlace.Valid = false;
        }

        switch (record.Kind)
        {
            case ResolvedDrawKind.Skipped:
                if (record.TargetsResolved)
                {
                    FindTargets(ref state);
                }

                break;
            case ResolvedDrawKind.MultisampleResolve:
                ResolveMultisample(record);
                break;
            case ResolvedDrawKind.DepthStencilCopy:
                CopyDepthStencil(record);
                break;
            case ResolvedDrawKind.ColorFastClearElimination:
                // Acquiring a color target applies its pending native fast clear.
                FindTargets(ref state);
                break;
            case ResolvedDrawKind.Tessellation:
                FindTargets(ref state);
                RecordTessellation(record, ref state);
                _inPlace.Valid = false;
                break;
            case ResolvedDrawKind.ClearColorTargets:
                FindTargets(ref state);
                _host.ClearColorTargets(DrawState.BoundColors(ref state), record.Clear);
                break;
            case ResolvedDrawKind.Draw:
            {
                if (inPlace)
                {
                    RestoreFoundTargets(ref state, restoreMask);
                }
                else
                {
                    _inPlace.Valid = false;
                    FindTargets(ref state);
                    NoteFoundTargets(record.State, ref state);
                }

                RecordDrawCommands(record, ref state, inPlace, out issuedRun);
                // Dropping a color compacts the slots. Acquiring depth can also narrow its view to the color layers.
                _scratchHasFoundTargets = state.ColorCount == _inPlace.FoundCount && record.State.Targets.Matches(_inPlace.FoundLayout) &&
                    (!state.DepthResolved || state.Depth.Target.Target.Request.View.LayerCount == _inPlace.FoundDepthState.Target.Request.View.LayerCount);
                break;
            }
        }

        if (record.ResetBindings)
        {
            _host.ResetBindings();
        }
    }

    private void SetDebugInformation(in DebugInformation debug) =>
        _host.SetDebugInformation(debug.Operation, debug.SubmitId, debug.Argument0, debug.Argument1, debug.Argument2, debug.Argument3, debug.Argument4);

    private void FindTargets(ref DrawState state)
    {
        for (var index = 0; index < state.ColorCount; index++)
        {
            FindColorTarget(ref state.Colors[index], exactFormat: false);
        }

        if (state.DepthResolved)
        {
            ref var depth = ref state.Depth;
            var target = depth.Target.Target;
            var request = target.Request;
            var extent = new Extent2D(target.Width, target.Height);
            depth.Image = _host.FindAttachment(ref request, ref extent, exactFormat: false);
            depth.Target = depth.Target with { Target = target with { Request = request, Width = extent.Width, Height = extent.Height } };
            _host.BindRenderTarget(depth.Image);
        }
    }

    private void FindColorTarget(ref ColorTargetState target, bool exactFormat)
    {
        var request = target.Resolution.Request;
        var extent = target.Resolution.Extent;
        target.Image = _host.FindAttachment(ref request, ref extent, exactFormat);
        target.Resolution = target.Resolution with
        {
            Request = request, Extent = extent, BaseMipLevel = request.View.BaseLevel, BaseArrayLayer = request.View.BaseLayer,
        };
        _host.BindRenderTarget(target.Image);
    }

    private void ResolveMultisample(ResolvedDraw record)
    {
        var from = record.ResolveSource;
        var to = record.ResolveDestination;
        FindColorTarget(ref from, exactFormat: true);
        FindColorTarget(ref to, exactFormat: true);
        if (!from.Image.IsValid || !to.Image.IsValid)
        {
            return;
        }

        if (from.Resolution.BaseAddress == to.Resolution.BaseAddress &&
            from.Resolution.BaseMipLevel == to.Resolution.BaseMipLevel &&
            from.Resolution.BaseArrayLayer == to.Resolution.BaseArrayLayer)
        {
            return;
        }

        _host.MarkGpuWritten(to.Image);
        _host.ResolveImage(from.Image, from.Resolution.BaseMipLevel, from.Resolution.BaseArrayLayer, to.Image, to.Resolution.BaseMipLevel, to.Resolution.BaseArrayLayer);
    }

    private void CopyDepthStencil(ResolvedDraw record)
    {
        var readRequest = record.CopyRead;
        var writeRequest = record.CopyWrite;
        var source = _host.FindImage(ref readRequest, exactFormat: true);
        var destination = _host.FindImage(ref writeRequest, exactFormat: true);
        _host.BindRenderTarget(source);
        _host.BindRenderTarget(destination);
        if (source == destination || record.CopyReadFormat != record.CopyWriteFormat)
        {
            throw _host.Fatal(
                $"A depth/stencil copy must use distinct images with the same format: source={source.Index} destination={destination.Index} readFormat={(int)record.CopyReadFormat} writeFormat={(int)record.CopyWriteFormat}.");
        }

        var range = new SubresourceRange(
            readRequest.View.BaseLevel,
            readRequest.View.LevelCount,
            readRequest.View.BaseLayer,
            readRequest.View.LayerCount);
        _host.MarkGpuWritten(destination);
        _host.CopyDepthStencilImage(source, destination, in range, in record.CopyExtent, record.CopyAspects);
    }

    private void SetDrawDebugPhase(ulong submitId, in DrawCall draw, uint phase) =>
        _host.SetDebugInformation(draw.Operation, submitId, phase, draw.Count, 0, draw.InstanceCount, draw.FirstInstance);

    private IPreparedBindings PrepareBindings(in ShaderStageResources stage)
    {
        var bindings = _host.PrepareBindings(stage);
        NoteSampledTextures(stage);
        return bindings;
    }

    private static void NoteSampledTextures(in ShaderStageResources stage)
    {
        if (stage.Program is not { } program)
        {
            return;
        }

        var descriptors = stage.Resources.Images;
        var statistics = stage.Resources.MipStatistics;
        for (var index = 0; index < program.Images.Length && index < descriptors.Length; index++)
        {
            if (program.Images[index].Class == ImageResourceClass.Sampled)
            {
                MipStatistics.Shared.NoteSampled(
                    new TextureDescriptorWords(descriptors[index]),
                    statistics is not null && index < statistics.Length ? statistics[index] : ShaderCompiler.Resources.ResourceSnapshot.NoMipStatistics);
            }
        }
    }

    // Per-draw multisample diagnostics build strings on every draw: opt-in only.
    private static readonly bool TraceMultisampleDraws =
        Environment.GetEnvironmentVariable("SHARPEMU_TRACE_MULTISAMPLE_DRAWS") == "1";
    private static int _mixedSampleFallbackLogged;

    private static void NoteMixedSampleFallback(uint colorSamples, uint depthSamples)
    {
        if (Interlocked.Exchange(ref _mixedSampleFallbackLogged, 1) == 0)
        {
            Console.Error.WriteLine(
                "[GPU][INFO] Mixed color and depth sample counts without VK_NV_framebuffer_mixed_samples or VK_AMD_mixed_attachment_samples: " +
                $"such draws use the temporary-multisample fallback (color={colorSamples} depth={depthSamples}): the color attachments are " +
                "drawn through host temporaries of the depth sample count and resolved back when the rendering scope ends.");
        }
    }
    private static readonly HashSet<string> _multisampleDrawsLogged = new();

    private void RecordDrawCommands(ResolvedDraw record, ref DrawState state, bool inPlace, out bool issuedRun, VertexInputInfo? domain = null)
    {
        issuedRun = false;
        using var profileScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.DrawResourcePreparation);
        var submitId = record.SubmitId;
        ref readonly var draw = ref record.Draw;
        var context = record.Context;
        var vertexInput = domain ?? state.Programs.VertexInput;
        var pixelInput = state.Programs.PixelInput;
        var meshInput = state.Programs.MeshInput;
        var topology = record.Topology;
        ref readonly var emission = ref record.Emission;
        ref readonly var indexSource = ref record.Index;
        using var preparation = _host.BeginPreparation();
        using var indirectMesh = meshInput is not null && emission.IndirectArgumentsAddress != 0
            ? _host.PrepareIndirectMeshDraw((emission.Indexed
                ? new IndirectMeshDrawRequest(emission.IndirectArgumentsAddress,
                    indexSource.Address, draw.Count, indexSource.Type == IndexType.Uint16 ? 2u : 4u,
                    topology == PrimitiveTopology.PointList, meshInput.Geometry.InputPrimitiveCountPerWorkgroup, meshInput.Execution)
                : IndirectMeshDrawRequest.ForAutomaticDraw(emission.IndirectArgumentsAddress,
                    topology == PrimitiveTopology.PointList, meshInput.Geometry.InputPrimitiveCountPerWorkgroup, meshInput.Execution)) with
                {
                    TaskLaunched = meshInput.Geometry.TaskLaunched,
                    PackInstances = MeshInstancePacking.Enabled && topology is PrimitiveTopology.PointList or PrimitiveTopology.TriangleList,
                })
            : null;
        // Only an indirect draw resolves a task-launched program; anything else is a broken join.
        if (meshInput is { Geometry.TaskLaunched: true } &&
            (emission.IndirectArgumentsAddress == 0 || emission.Indexed != meshInput.Geometry.TaskIndexed))
        {
            throw _host.Fatal("A task-launched mesh program reached a draw of another kind.");
        }

        if (meshInput is null && indirectMesh is null && TryReplayDraw(record, ref state, inPlace, vertexInput, pixelInput, in indexSource, in emission, in draw))
        {
            issuedRun = record.IndirectOffsets is not null;
            return;
        }

        _replayValid = false;
        var meshVertexCount = draw.Count;
        var sharedGroupCount = 0u;
        if (MeshDrawTrace.Active)
            MeshDrawTrace.Write("programs", $"mesh={meshInput is not null} vertexHash=0x{vertexInput.Stage.Program?.Hash:X16} pixelHash=0x{pixelInput.Stage.Program?.Hash:X16} pixelActive={state.PixelActive}");
        if (meshInput is not null)
        {
            if (topology is not (PrimitiveTopology.PointList or PrimitiveTopology.LineList or PrimitiveTopology.TriangleList or PrimitiveTopology.TriangleStrip))
            {
                throw _host.Fatal("The mesh draw input topology is not supported.");
            }

            ulong indexAddress = 0;
            MeshIndexGroupTable indexGroups = default;
            var indexElementSize = emission.Indexed ? 4u : 0u;
            var firstVertex = emission.Indexed ? 0 : emission.FirstVertex;
            if (emission.Indexed && indirectMesh is null)
            {
                var byteCount = checked((int)indexSource.Size);
                var elementSize = indexSource.Type == IndexType.Uint16 ? 2u : 4u;
                var triangleStrip = topology == PrimitiveTopology.TriangleStrip;
                var lineList = topology == PrimitiveTopology.LineList;
                var pointList = lineList || topology == PrimitiveTopology.PointList;
                var capacity = pointList ? byteCount / (int)elementSize
                    : MeshIndexAssembly.GetMaximumCount(byteCount, elementSize, triangleStrip);
                if (capacity == 0)
                {
                    IndexedDrawTrace.Write(record.IndexedTrace, "no-primitives", submitId, record.PacketAddress);
                    return;
                }

                if (DirectMeshIndices && !triangleStrip && !record.PrimitiveRestart && indexSource.HostData is null &&
                    indexSource.Address % elementSize == 0 &&
                    _host.TryGetMeshIndexAddress(indexSource.Address, indexSource.Size, out indexAddress))
                {
                    indexElementSize = elementSize;
                    firstVertex = unchecked((uint)emission.VertexOffset);
                    meshVertexCount = (uint)(lineList ? capacity & ~1 : capacity);
                    if (TryGetIndexGroups(in indexSource, meshInput.Geometry, topology, meshVertexCount, elementSize, out indexGroups))
                    {
                        indexElementSize = ShaderCompiler.MeshShaderConfiguration.IndexGroupTag;
                        indexAddress = indexGroups.Address;
                        sharedGroupCount = indexGroups.GroupCount;
                    }
                }
                else
                {
                    indexAddress = ExpandMeshIndices(record, in indexSource, in emission, elementSize, byteCount, capacity, pointList, lineList, triangleStrip,
                        out meshVertexCount);
                }

                if (meshVertexCount == 0)
                {
                    IndexedDrawTrace.Write(record.IndexedTrace, "no-primitives", submitId, record.PacketAddress);
                    return;
                }
            }

            // The programs may be kept for other draws: the mesh parameters of this draw go on a copy.
            var localDataPool = vertexInput.Stage.Program is { Bindings.UsesMeshLocalDataPool: true } ? _host.GetMeshLocalDataPool() : 0;
            var meshStage = vertexInput.Stage with
            {
                MeshDraw = (indirectMesh is null
                    ? new MeshDrawParameters(indexGroups.GroupCount != 0 ? meshInput.Geometry.SharedVertexCapacity | (meshInput.Geometry.SharedPrimitiveCapacity << 16) : meshVertexCount,
                        firstVertex, emission.FirstInstance, indexElementSize, indexAddress,
                        MeshInstancePacking.InstancesPerGroup(meshInput.Geometry, meshVertexCount, draw.InstanceCount) > 1 ? draw.InstanceCount : 0)
                    : new MeshDrawParameters(0, 0, 0, uint.MaxValue, indirectMesh.ParametersAddress)) with { LocalDataPool = localDataPool },
            };
            vertexInput = vertexInput.WithoutStage();
            vertexInput.Stage = meshStage;
        }

        // The kept programs serve other draws: this draw's object id and quad coverage go on a copy of the stage.
        if (state.PixelActive && pixelInput.Stage.Program?.Bindings is { UsesObjectId: true } or { UsesQuadCoverage: true })
        {
            var drawStage = pixelInput.Stage with { ObjectId = record.ObjectId, QuadCoverage = record.QuadCoverage };
            pixelInput = pixelInput.WithoutStage();
            pixelInput.Stage = drawStage;
        }

        IPreparedBindings vertexBindings;
        IPreparedBindings? pixelBindings;
        try
        {
            vertexBindings = PrepareBindings(vertexInput.Stage);
            pixelBindings = state.PixelActive ? PrepareBindings(pixelInput.Stage) : null;
        }
        catch (DrawImageTypeMismatchException rejection)
        {
            if (MeshDrawTrace.Active) MeshDrawTrace.Write("resource-rejected", rejection.Message);
            IndexedDrawTrace.Write(record.IndexedTrace, "resource-rejected", submitId, record.PacketAddress);
            if (_strictDrawResources)
            {
                throw _host.Fatal(rejection.Message);
            }

            if (_reportedDrawImageTypeMismatches.Add(rejection.WarningKey))
            {
                Console.Error.WriteLine($"[GPU][WARN][DRAW_SKIPPED] {rejection.Message} " +
                    "The draw was not executed. Images and FPS can be incorrect. Set SHARPEMU_STRICT_COMPUTE=1 to stop on this failure.");
            }

            return;
        }

        var vertexProgram = vertexInput.Stage.Program ?? throw _host.Fatal("The vertex stage has no program.");
        var pixelProgram = pixelBindings is null ? null : pixelInput.Stage.Program ?? throw _host.Fatal("The pixel stage has no program.");
        if (vertexProgram.UsesDeviceAddresses || (pixelProgram?.UsesDeviceAddresses ?? false))
        {
            _host.PrepareDeviceAddresses();
        }

        var owners = _host.BufferOwnerGeneration;
        _host.BindResources(vertexBindings);
        if (pixelBindings is not null)
        {
            _host.BindResources(pixelBindings);
        }

        var vertexBuffers = meshInput is null ? AcquireVertexBuffers(vertexInput) : default;
        var indexBuffer = meshInput is null ? AcquireIndexBuffer(in indexSource) : default;
        var indirectBytes = record.IndirectOffsets is not null ? record.IndirectBytes :
            emission.Indexed ? RenderExecutor.IndexedIndirectArgumentsSize : RenderExecutor.AutoIndirectArgumentsSize;
        var indirectArguments = meshInput is null && emission.IndirectArgumentsAddress != 0
            ? _host.ObtainBuffer(emission.IndirectArgumentsAddress,
                indirectBytes, isWritten: false)
            : default;
        RenderExecutor.DropUnwrittenColorTargets(context, ref state, pixelProgram);
        var reusedAttachments = inPlace && TryRestoreAttachments(ref state);
        if (reusedAttachments)
        {
            _inPlaceDraws.Increment();
        }
        else
        {
            if (inPlace)
            {
                _inPlaceRefused.Increment();
            }

            _scratchHasRendering = false;
            state.Rendering = AcquireAttachments(ref state);
        }

        // An owner bound above can be merged by a later stage or acquisition; bind and acquire the buffers again
        // until none changes, so the draw records no retired owner.
        for (var attempt = 0; _host.BufferOwnerGeneration != owners; attempt++)
        {
            if (attempt == 8)
            {
                throw _host.Fatal("Buffer owners kept changing while a draw was prepared.");
            }

            owners = _host.BufferOwnerGeneration;
            _host.RebindBuffers(vertexBindings);
            if (pixelBindings is not null)
            {
                _host.RebindBuffers(pixelBindings);
            }

            if (meshInput is null)
            {
                vertexBuffers = AcquireVertexBuffers(vertexInput);
                indexBuffer = AcquireIndexBuffer(in indexSource);
                if (emission.IndirectArgumentsAddress != 0)
                {
                    indirectArguments = _host.ObtainBuffer(emission.IndirectArgumentsAddress,
                        indirectBytes, isWritten: false);
                }
            }
        }

        // Diagnostic: every distinct multisampled draw setup, with the registers that decide per-sample shading and
        // where the samples lie (DB_EQAA.PS_ITER_SAMPLES, PA_SC_AA_CONFIG, PA_SC_AA_SAMPLE_LOCS).
        if (TraceMultisampleDraws && (state.Rendering.Samples > 1 || context.AntialiasingConfig.SampleCountLog2 != 0))
        {
            var eqaa = context.EnhancedQualityAntialiasing;
            var aa = context.AntialiasingConfig;
            var setup =
                $"raster={state.Rendering.Samples} color={(state.Rendering.ColorSamples != 0 ? state.Rendering.ColorSamples : state.Rendering.SubstitutedColorSamples != 0 ? state.Rendering.SubstitutedColorSamples : state.Rendering.Samples)} " +
                $"colors={state.ColorCount} depth={state.Depth.HasTarget} extent={state.Rendering.Width}x{state.Rendering.Height} " +
                $"ps=0x{(state.PixelActive ? pixelInput.Stage.Program?.Hash ?? 0 : 0):X16} " +
                $"ps.sampleInputs={(state.PixelActive && pixelInput.SampleShading)} " +
                $"eqaa.psIterLog2={eqaa.PixelShaderIterationSamples} eqaa.maxAnchorLog2={eqaa.MaxAnchorSamples} eqaa.maskExportLog2={eqaa.MaskExportSamples} " +
                $"aa.samplesLog2={aa.SampleCountLog2} aa.exposedLog2={aa.ExposedSamplesLog2} " +
                $"scModeCntl1=0x{context.ScanModeControl1:X8} psIterSample={(context.ScanModeControl1 >> 16) & 1} " +
                $"spiPsInputEna=0x{context.ShaderInterface.PixelInputEnable:X8} spiBarycCntl=0x{context.ShaderInterface.BarycentricControl:X8} " +
                $"sampleLocs={string.Join(",", context.SampleLocations.Locations.Select(word => word.ToString("X8")))}";
            lock (_multisampleDrawsLogged)
            {
                if (_multisampleDrawsLogged.Add(setup))
                    Console.Error.WriteLine($"[GPU][INFO] multisample draw setup: {setup}");
            }
        }

        if (SharpEmu.HLE.BranchPathCounters.Enabled)
        {
            if (state.Rendering.ColorSamples != 0)
                SharpEmu.HLE.BranchPathCounters.Add(SharpEmu.HLE.BranchPathCounters.Path.MixedSampleDraws);
            if (state.Rendering.SubstitutedColorSamples != 0)
                SharpEmu.HLE.BranchPathCounters.Add(SharpEmu.HLE.BranchPathCounters.Path.MixedSampleFallbackDraws);
        }

        if (TraceMultisampleDraws && (state.Rendering.ColorSamples != 0 || state.Rendering.SubstitutedColorSamples != 0))
        {
            var mixedDraw =
                $"mixed-sample draw: color={Math.Max(state.Rendering.ColorSamples, state.Rendering.SubstitutedColorSamples)} raster={state.Rendering.Samples} " +
                $"vs=0x{vertexInput.Stage.Program?.Hash ?? 0:X16} ps=0x{(state.PixelActive ? pixelInput.Stage.Program?.Hash ?? 0 : 0):X16} " +
                $"colors={state.ColorCount} extent={state.Rendering.Width}x{state.Rendering.Height} " +
                $"topology={record.Topology} indexed={emission.Indexed} " +
                $"depthTest={state.Depth.HasTarget} " +
                (state.PixelActive
                    ? $"ps.sampleShading={pixelInput.SampleShading} ps.kill={pixelInput.KillEnable} ps.depthExport={pixelInput.DepthExportEnable} " +
                      $"ps.sampleMaskExport={pixelInput.SampleMaskExportEnable} ps.stencilExport={pixelInput.StencilRefExportEnable} " +
                      $"ps.earlyDepth={pixelInput.EarlyDepth} ps.inputs={pixelInput.InputCount} ps.scratch={pixelInput.ScratchDwords}"
                    : "ps=inactive") +
                $" eqaa.psIterSamplesLog2={context.EnhancedQualityAntialiasing.PixelShaderIterationSamples}" +
                $" eqaa.maxAnchorLog2={context.EnhancedQualityAntialiasing.MaxAnchorSamples}" +
                $" eqaa.staticAnchor={context.EnhancedQualityAntialiasing.StaticAnchorAssociations}" +
                $" aa.samplesLog2={context.AntialiasingConfig.SampleCountLog2} aa.exposedLog2={context.AntialiasingConfig.ExposedSamplesLog2}" +
                $" aa.maxDistance={context.AntialiasingConfig.MaxSampleDistance}" +
                $" sampleLocs={string.Join(",", context.SampleLocations.Locations.Select(word => word.ToString("X8")))}" +
                $" centroid=0x{context.SampleLocations.CentroidPriority:X16}";
            lock (_multisampleDrawsLogged)
            {
                if (_multisampleDrawsLogged.Add(mixedDraw))
                    Console.Error.WriteLine($"[GPU][INFO] {mixedDraw}");
            }
        }

        var pipeline = ResolvePipeline(record, ref state, vertexInput, state.PixelActive ? pixelInput : null);
        // Guard GPU-read indirect draw arguments before binding Graphics state or opening dynamic rendering,
        // because the clamp pass executes a compute dispatch with its own push constants outside rendering.
        // The guard covers every record of a run (IndirectOffsets, one slot each). Whether the run is drawn whole is
        // decided once, where it is drawn: the guard ends the rendering scope, which publishes a packed or mixed-sample
        // attachment, so CanShareIndexedBindings can answer differently here than there.
        var guarded = false;
        var drawIndirectArguments = indirectArguments;
        if (meshInput is null && emission.IndirectArgumentsAddress != 0 && _host.GuardsIndirectArguments)
        {
            guarded = true;
            if (!_host.TryGuardKnownIndirectDraw(emission.IndirectArgumentsAddress, emission.Indexed, draw.Count,
                    emission.Indexed ? record.IndirectOffsets : null, out drawIndirectArguments))
            {
                drawIndirectArguments = emission.Indexed
                    ? _host.GuardIndirectIndexedDraw(indirectArguments, draw.Count, record.IndirectOffsets)
                    : _host.GuardIndirectDraw(indirectArguments);
            }
        }

        if (record.SetBindDebug)
        {
            SetDrawDebugPhase(submitId, in draw, 0x100);
        }

        if (record.SetAutoDebug)
        {
            SetDrawDebugPhase(submitId, in draw, 0x200);
        }

        if (meshInput is null)
        {
            _host.BindVertexBuffers(vertexBuffers, vertexInput);
        }

        if (pixelBindings is not null && record.SetAutoDebug)
        {
            SetDrawDebugPhase(submitId, in draw, 0x300);
        }

        Span<IPreparedBindings> stages = pixelBindings is null ? [vertexBindings] : [vertexBindings, pixelBindings];
        _host.CommitBindings(PipelineBindPoint.Graphics, in pipeline, stages);
        if (indexBuffer.Size != 0)
        {
            _host.BindIndexBuffer(indexBuffer.Binding, indexBuffer.Type);
        }

        _host.SetDynamicState(in record.Dynamic);
        if (record.SetAutoDebug)
        {
            SetDrawDebugPhase(submitId, in draw, 0x400);
        }

        if (record.WritesGuestMemory)
        {
            _host.PrepareMemoryWritingDraw();
        }

        var imageSnapshot = _host.BeginImageSnapshot(pixelBindings);
        indirectMesh?.Prepare();
        BeginDrawRendering(ref state, reusedAttachments);
        if (MeshDrawTrace.Active) MeshDrawTrace.Write("rendering", $"width={state.Rendering.Width} height={state.Rendering.Height} layers={state.Rendering.Layers} colors={state.ColorCount}");
        _host.BindPipeline(PipelineBindPoint.Graphics, in pipeline);
        if (record.SetAutoDebug)
        {
            SetDrawDebugPhase(submitId, in draw, 0x500);
        }

        if (record.IndexedTrace is { } trace)
        {
            _host.InsertDrawTraceMarker(IndexedDrawTrace.CreateLabel(trace, submitId, record.PacketAddress));
        }

        if (indirectMesh is not null)
        {
            indirectMesh.Draw();
            if (MeshDrawTrace.Active) MeshDrawTrace.Recorded();
        }
        else if (meshInput is { } mesh)
        {
            DrawMeshTasks(record, mesh, meshVertexCount, sharedGroupCount);
        }
        else if (emission.IndirectArgumentsAddress != 0 && emission.Indexed)
        {
            var targets = DrawState.BoundColors(ref state);
            issuedRun = imageSnapshot == 0 && record.IndirectOffsets is not null && _host.CanShareIndexedBindings(vertexBindings, targets, in state.Depth) &&
                (pixelBindings is null || _host.CanShareIndexedBindings(pixelBindings, targets, in state.Depth));
            if (issuedRun)
            {
                // A guarded run draws the guard's slots; only a host without the guard draws the guest's records.
                for (var index = 0; index < record.IndirectOffsets!.Length; index++)
                {
                    _host.DrawIndexedIndirect(guarded
                        ? drawIndirectArguments with { Offset = drawIndirectArguments.Offset + (ulong)index * IndirectArgumentGuard.SlotBytes }
                        : indirectArguments with { Offset = indirectArguments.Offset + record.IndirectOffsets[index] });
                }
            }
            else
            {
                // The first record (offset 0), from its guarded slot; RecordDraw records the others one at a time.
                _host.DrawIndexedIndirect(drawIndirectArguments);
            }
        }
        else if (emission.IndirectArgumentsAddress != 0)
        {
            _host.DrawIndirect(drawIndirectArguments);
        }
        else if (record.Kind == ResolvedDrawKind.Tessellation)
        {
            _host.Draw(draw.Count, 1, 0, 0);
        }
        else
        {
            EmitDraw(record.PrimitiveType, vertexInput, in draw, in emission);
        }

        _host.EndImageSnapshot(imageSnapshot, DrawState.BoundColors(ref state));
        IndexedDrawTrace.Write(record.IndexedTrace, "emitted", submitId, record.PacketAddress);
        if (record.SetAutoDebug)
        {
            SetDrawDebugPhase(submitId, in draw, 0x600);
        }

        // The next flush or wait of the guest orders what a draw stores, unless the guest orders the pixels of its draws without one.
        if (record.WriteStages != PipelineStageFlags.None && (record.Context.ShaderInterface.DepthShaderControl.OrdersPixels ||
            vertexInput.Stage.Program?.Frontend is not null || (state.PixelActive && pixelInput.Stage.Program?.Frontend is not null)))
        {
            if (MeshDrawTrace.Active) MeshDrawTrace.Write("write-barrier", $"sourceStages={record.WriteStages}");
            _inPlace.Valid = false;
            _host.EndRendering(Vulkan.ScopeBreak.StoringDraw);
            _host.ShaderWriteBarrier(record.WriteStages);
        }
        else
        {
            KeepTargets(record, ref state, reusedAttachments);
            if (meshInput is null && indirectMesh is null && imageSnapshot == 0)
            {
                var canShareRun = issuedRun || (record.IndirectOffsets is null && _host.IsRecordingWorker &&
                    _host.CanShareIndexedBindings(vertexBindings, DrawState.BoundColors(ref state), in state.Depth) &&
                    (pixelBindings is null || _host.CanShareIndexedBindings(pixelBindings, DrawState.BoundColors(ref state), in state.Depth)));
                SealReplay(record, in state, vertexInput, pixelInput, canShareRun);
            }
        }

        if (record.SetAutoDebug)
        {
            SetDrawDebugPhase(submitId, in draw, 0x700);
        }
    }

    private bool IsReplayable(ShaderProgramInfo? program)
    {
        if (program is null)
        {
            return false;
        }

        if (_replayablePrograms.TryGetValue(program, out var known))
        {
            return known;
        }

        var reason = UnreplayableReason(program);
        var replayable = reason is null;
        if (!replayable)
        {
            _unreplayablePrograms.AddOrUpdate(reason!, 1, static (_, count) => count + 1);
        }

        _replayablePrograms[program] = replayable;
        return replayable;
    }

    // A compute program whose one replay refusal is its flattened table seals a replay basis too: a dispatch whose table
    // alone differs replays with the table uploaded again and only that descriptor pushed.
    private bool IsDispatchReplayable(ShaderProgramInfo? program)
    {
        if (IsReplayable(program))
        {
            return true;
        }

        if (program is null)
        {
            return false;
        }

        if (_tableReplayablePrograms.TryGetValue(program, out var known))
        {
            return known;
        }

        var replayable = program.Bindings?.Find(ShaderCompiler.Resources.DescriptorBindingKind.FlattenedResourceTable) is not null &&
            UnreplayableReason(program, ignoreFlattenedTable: true) is null;
        _tableReplayablePrograms[program] = replayable;
        return replayable;
    }

    // Why a program cannot seal a replay basis, or null.
    private static string? UnreplayableReason(ShaderProgramInfo program, bool ignoreFlattenedTable = false)
    {
        var layout = program.Bindings;
        return layout is null ? "no_layout"
            : layout.UsesBindlessHeap ? "bindless"
            : program.UsesDeviceAddresses ? "device_addresses"
            : program.CallRecordCallees.Count != 0 || layout.CallTargetCount != 0 || layout.CallArgumentCount != 0 ? "calls"
            : layout.UsesTessellationData ? "tessellation"
            : layout.UsesObjectId ? "object_id"
            : layout.UsesQuadCoverage ? "quad_coverage"
            : program.Frontend is { RequiresOrderedImagePreparation: true } ? "frontend"
            : layout.Find(ShaderCompiler.Resources.DescriptorBindingKind.ShaderData) is not null ? "shader_data"
            : !ignoreFlattenedTable && layout.Find(ShaderCompiler.Resources.DescriptorBindingKind.FlattenedResourceTable) is not null ? "flattened_table"
            : layout.Find(ShaderCompiler.Resources.DescriptorBindingKind.CallRecords) is not null ||
              layout.Find(ShaderCompiler.Resources.DescriptorBindingKind.CallMarks) is not null ? "call_records"
            : layout.Find(ShaderCompiler.Resources.DescriptorBindingKind.GlobalDataShare) is not null ? "gds"
            : layout.Find(ShaderCompiler.Resources.DescriptorBindingKind.LocalDataShareSpill) is not null ? "lds_spill"
            : layout.Find(ShaderCompiler.Resources.DescriptorBindingKind.DeviceAddressFallback) is not null ? "device_address_fallback"
            : null;
    }

    // StageInputMismatch's checks after the flattened table, for a stage whose table differs.
    private static int StageInputMismatchAfterTable(in ShaderStageResources current, in ShaderStageResources kept)
    {
        var resources = current.Resources;
        var keptResources = kept.Resources;
        if (!ReferenceEquals(resources.DeviceAddressRanges, keptResources.DeviceAddressRanges) &&
            !resources.DeviceAddressRanges.AsSpan().SequenceEqual(keptResources.DeviceAddressRanges))
        {
            return 6;
        }

        if (resources.Heaps.Length != 0 || keptResources.Heaps.Length != 0)
        {
            return 7;
        }

        return ReferenceEquals(resources.MipStatistics, keptResources.MipStatistics) ||
            (resources.MipStatistics ?? []).AsSpan().SequenceEqual(keptResources.MipStatistics ?? [])
            ? -1
            : 8;
    }

    private static bool SameWordSets(uint[][] current, uint[][] kept)
    {
        if (ReferenceEquals(current, kept))
        {
            return true;
        }

        if (current.Length != kept.Length)
        {
            return false;
        }

        for (var index = 0; index < current.Length; index++)
        {
            if (!ReferenceEquals(current[index], kept[index]) && !current[index].AsSpan().SequenceEqual(kept[index]))
            {
                return false;
            }
        }

        return true;
    }

    private static int StageInputMismatch(in ShaderStageResources current, in ShaderStageResources kept, bool compareThreadLimits = true)
    {
        if (!ReferenceEquals(current.Program, kept.Program) || current.ShaderBase != kept.ShaderBase)
        {
            return 0;
        }

        if ((compareThreadLimits && current.ThreadLimits != kept.ThreadLimits) || current.MeshDraw != kept.MeshDraw || current.ObjectId != kept.ObjectId || current.TessellationData is { Length: > 0 } ||
            kept.TessellationData is { Length: > 0 } ||
            !(current.CallArguments ?? []).AsSpan().SequenceEqual(kept.CallArguments ?? []))
        {
            return 5;
        }

        var resources = current.Resources;
        var keptResources = kept.Resources;
        if (ReferenceEquals(resources, keptResources))
        {
            return -1;
        }

        if (!SameWordSets(resources.Images, keptResources.Images))
        {
            return 1;
        }

        if (!SameWordSets(resources.Samplers, keptResources.Samplers))
        {
            return 2;
        }

        if (!SameWordSets(resources.Buffers, keptResources.Buffers))
        {
            return 3;
        }

        if (!resources.FlattenedResourceTable.AsSpan().SequenceEqual(keptResources.FlattenedResourceTable))
        {
            return 4;
        }

        if (!ReferenceEquals(resources.DeviceAddressRanges, keptResources.DeviceAddressRanges) &&
            !resources.DeviceAddressRanges.AsSpan().SequenceEqual(keptResources.DeviceAddressRanges))
        {
            return 6;
        }

        if (resources.Heaps.Length != 0 || keptResources.Heaps.Length != 0)
        {
            return 7;
        }

        return ReferenceEquals(resources.MipStatistics, keptResources.MipStatistics) ||
            (resources.MipStatistics ?? []).AsSpan().SequenceEqual(keptResources.MipStatistics ?? [])
            ? -1
            : 8;
    }

    private bool SameVertexInput(VertexInputInfo vertexInput) =>
        vertexInput.Tessellation is null &&
        (ReferenceEquals(vertexInput.Buffers, _replayVertexBuffers) || vertexInput.Buffers.AsSpan().SequenceEqual(_replayVertexBuffers)) &&
        (ReferenceEquals(vertexInput.Attributes, _replayVertexAttributes) || vertexInput.Attributes.AsSpan().SequenceEqual(_replayVertexAttributes));

    private void SealReplay(ResolvedDraw record, in DrawState state, VertexInputInfo vertexInput, PixelInputInfo pixelInput, bool canShareRun = false)
    {
        _replayValid = false;
        _replayCanShareRun = false;
        if (!DrawReplayEnabled)
        {
            return;
        }

        var refusal = record.Kind != ResolvedDrawKind.Draw ? 0
            : record.WritesMemory ? 1
            : record.IndexedTrace is not null ? 2
            : vertexInput.Tessellation is not null ? 3
            : !_inPlace.Valid ? 4
            : !IsReplayable(vertexInput.Stage.Program) ? 5
            : state.PixelActive && !IsReplayable(pixelInput.Stage.Program) ? 6
            : -1;
        var sequence = _host.CurrentItemSequence;
        if (refusal < 0 && sequence == 0)
        {
            refusal = 7;
        }

        if (refusal >= 0)
        {
            _sealRefusals[refusal].Increment();
            return;
        }

        _replayVertex = vertexInput.Stage;
        _replayPixel = state.PixelActive ? pixelInput.Stage : default;
        _replayVertexBuffers = vertexInput.Buffers;
        _replayVertexAttributes = vertexInput.Attributes;
        _replayPixelActive = state.PixelActive;
        (_replaySequence, _replayBatchDraw) = (sequence, _batchDraw);
        _replayCanShareRun = canShareRun;
        _replayValid = true;
        _host.SealDrawReplay();
    }

    private bool TryReplayDraw(ResolvedDraw record, ref DrawState state, bool inPlace, VertexInputInfo vertexInput, PixelInputInfo pixelInput,
        in IndexSource indexSource, in DrawEmission emission, in DrawCall draw)
    {
        var tables = _host.IsRecordingWorker;
        var offsets = record.IndirectOffsets;
        if ((offsets is not null && !tables) || !DrawReplayEnabled || !_replayValid || !inPlace || record.Kind != ResolvedDrawKind.Draw || record.WritesMemory ||
            record.WriteStages != PipelineStageFlags.None || record.IndexedTrace is not null || MeshDrawTrace.Active)
        {
            return false;
        }

        if (offsets is not null && (!_replayCanShareRun || emission.IndirectArgumentsAddress == 0 || !emission.Indexed))
        {
            return false;
        }

        var sequence = _host.CurrentItemSequence;
        if (sequence == 0 || (_batchDraw == 0 ? sequence != _replaySequence + 1 : sequence != _replaySequence || _batchDraw != _replayBatchDraw + 1))
        {
            return ReplayMiss(0);
        }

        if (state.PixelActive != _replayPixelActive)
        {
            return ReplayMiss(1);
        }

        var vertexTable = false;
        if (StageInputMismatch(vertexInput.Stage, _replayVertex) is var vertexMismatch and >= 0)
        {
            if (!tables || !OnlyTableInputsDiffer(vertexMismatch, vertexInput.Stage, _replayVertex))
                return ReplayMiss(2 + vertexMismatch);
            vertexTable = true;
        }

        var pixelTable = false;
        if (state.PixelActive && StageInputMismatch(pixelInput.Stage, _replayPixel) is var pixelMismatch and >= 0)
        {
            if (!tables || !OnlyTableInputsDiffer(pixelMismatch, pixelInput.Stage, _replayPixel))
            {
                return ReplayMiss(11 + pixelMismatch);
            }

            pixelTable = true;
        }

        if (!SameVertexInput(vertexInput))
        {
            return ReplayMiss(20);
        }

        RenderExecutor.DropUnwrittenColorTargets(record.Context, ref state, state.PixelActive ? pixelInput.Stage.Program : null);
        if (!TryRestoreAttachments(ref state))
        {
            return ReplayMiss(21);
        }

        var indexBuffer = AcquireIndexBuffer(in indexSource);
        var indirectArguments = emission.IndirectArgumentsAddress != 0
            ? _host.ObtainBuffer(emission.IndirectArgumentsAddress,
                offsets is not null ? record.IndirectBytes :
                emission.Indexed ? RenderExecutor.IndexedIndirectArgumentsSize : RenderExecutor.AutoIndirectArgumentsSize, isWritten: false)
            : default;
        // A guard pass of its own would end the scope whose bindings the replay keeps.
        var guarded = emission.IndirectArgumentsAddress != 0 && _host.GuardsIndirectArguments;
        if (guarded && _host.TryGuardKnownIndirectDraw(emission.IndirectArgumentsAddress, emission.Indexed, draw.Count, offsets, out var knownArguments))
        {
            indirectArguments = knownArguments;
        }
        else if (guarded && !_host.TryGuardIndirectDrawInScope(indirectArguments, emission.Indexed, draw.Count, offsets, out indirectArguments))
        {
            return ReplayMiss(23);
        }

        var pipeline = ResolvePipeline(record, ref state, vertexInput, state.PixelActive ? pixelInput : null);
        var replayed = vertexTable || pixelTable
            ? _host.TryReplayDrawTables(in pipeline, vertexInput.Stage, state.PixelActive ? pixelInput.Stage : default,
                state.PixelActive, vertexTable, pixelTable)
            : _host.TryReplayDraw(in pipeline, vertexInput.Stage.Resources.UserData,
                state.PixelActive ? pixelInput.Stage.Resources.UserData : ReadOnlySpan<uint>.Empty);
        if (!replayed)
        {
            return ReplayMiss(22);
        }

        NoteSampledTextures(vertexInput.Stage);
        if (state.PixelActive)
        {
            NoteSampledTextures(pixelInput.Stage);
        }

        var submitId = record.SubmitId;
        if (record.SetBindDebug)
        {
            SetDrawDebugPhase(submitId, in draw, 0x100);
        }

        if (record.SetAutoDebug)
        {
            SetDrawDebugPhase(submitId, in draw, 0x400);
        }

        if (indexBuffer.Size != 0)
        {
            _host.BindIndexBuffer(indexBuffer.Binding, indexBuffer.Type);
        }

        _host.SetDynamicState(in record.Dynamic);
        BeginDrawRendering(ref state, reusedAttachments: true);
        _host.BindPipeline(PipelineBindPoint.Graphics, in pipeline);
        if (record.SetAutoDebug)
        {
            SetDrawDebugPhase(submitId, in draw, 0x500);
        }

        if (offsets is not null)
        {
            for (var index = 0; index < offsets.Length; index++)
                _host.DrawIndexedIndirect(indirectArguments with { Offset = indirectArguments.Offset + (guarded ? (ulong)index * IndirectArgumentGuard.SlotBytes : offsets[index]) });
        }
        else if (emission.IndirectArgumentsAddress != 0 && emission.Indexed)
        {
            _host.DrawIndexedIndirect(indirectArguments);
        }
        else if (emission.IndirectArgumentsAddress != 0)
        {
            _host.DrawIndirect(indirectArguments);
        }
        else
        {
            EmitDraw(record.PrimitiveType, vertexInput, in draw, in emission);
        }

        if (record.SetAutoDebug)
        {
            SetDrawDebugPhase(submitId, in draw, 0x600);
        }

        KeepTargets(record, ref state, reusedAttachments: true);
        if (record.SetAutoDebug)
        {
            SetDrawDebugPhase(submitId, in draw, 0x700);
        }

        (_replaySequence, _replayBatchDraw) = (sequence, _batchDraw);
        _host.SealDrawReplay();
        _drawReplays.Increment();
        return true;
    }

    private static readonly bool DirectMeshIndices = Environment.GetEnvironmentVariable("SHARPEMU_DIRECT_MESH_INDICES") != "0";

    private ulong ExpandMeshIndices(ResolvedDraw record, in IndexSource indexSource, in DrawEmission emission, uint elementSize, int byteCount,
        int capacity, bool pointList, bool lineList, bool triangleStrip, out uint vertexCount)
    {
        byte[]? rentedBytes = null;
        uint[]? rentedIndices = null;
        try
        {
            var bytes = indexSource.HostData is { } hostData ? hostData.AsSpan(0, byteCount)
                : (rentedBytes = System.Buffers.ArrayPool<byte>.Shared.Rent(byteCount)).AsSpan(0, byteCount);
            if (indexSource.HostData is null && !_host.TryReadGuest(indexSource.Address, bytes))
                throw _host.Fatal("The mesh index buffer cannot be read.");
            rentedIndices = System.Buffers.ArrayPool<uint>.Shared.Rent(capacity);
            var restartIndex = elementSize == 2 ? ushort.MaxValue : uint.MaxValue;
            var written = pointList
                ? MeshIndexAssembly.ExpandPoints(bytes, rentedIndices.AsSpan(0, capacity), elementSize,
                    emission.VertexOffset, record.PrimitiveRestart, restartIndex)
                : MeshIndexAssembly.ExpandTriangles(bytes, rentedIndices.AsSpan(0, capacity), elementSize, emission.VertexOffset,
                    triangleStrip, record.PrimitiveRestart, restartIndex, record.Context.RasterMode.ProvokingVertexLast);
            if (lineList) written &= ~1;
            vertexCount = checked((uint)written);
            return written == 0 ? 0 : _host.UploadMeshVertexIndices(rentedIndices.AsSpan(0, written));
        }
        finally
        {
            if (rentedIndices is not null) System.Buffers.ArrayPool<uint>.Shared.Return(rentedIndices);
            if (rentedBytes is not null) System.Buffers.ArrayPool<byte>.Shared.Return(rentedBytes);
        }
    }

    private bool TryGetIndexGroups(in IndexSource source, in GuestGeometryConfiguration geometry, PrimitiveTopology topology, uint indexCount,
        uint elementSize, out MeshIndexGroupTable groups)
    {
        groups = default;
        if (topology != PrimitiveTopology.TriangleList || geometry.SharedPrimitiveCapacity == 0 || geometry.TaskLaunched ||
            indexCount / 3 <= geometry.InputPrimitiveCountPerWorkgroup)
        {
            return false;
        }

        return _host.TryGetMeshIndexGroups(new MeshIndexGroupRequest(source.Address, indexCount, elementSize,
            geometry.SharedVertexCapacity, geometry.SharedPrimitiveCapacity), out groups);
    }

    internal static bool TryCountMeshGroups(MeshDrawConfiguration mesh, uint meshVertexCount, uint instanceCount, uint sharedGroupCount,
        out uint groupCount, out uint instanceGroupCount)
    {
        var primitiveCount = MeshInstancePacking.PrimitiveCount(mesh.Geometry, meshVertexCount);
        var instancesPerGroup = MeshInstancePacking.InstancesPerGroup(mesh.Geometry, meshVertexCount, instanceCount);
        instanceGroupCount = (uint)(((ulong)instanceCount + instancesPerGroup - 1) / instancesPerGroup);
        groupCount = sharedGroupCount != 0 ? sharedGroupCount
            : (uint)(((ulong)primitiveCount + mesh.Geometry.InputPrimitiveCountPerWorkgroup - 1) / mesh.Geometry.InputPrimitiveCountPerWorkgroup);
        return groupCount <= mesh.Execution.MaxGroupCountX && instanceGroupCount <= mesh.Execution.MaxGroupCountY &&
            (ulong)groupCount * instanceGroupCount <= mesh.Execution.MaxGroupTotalCount;
    }

    private void DrawMeshTasks(ResolvedDraw record, MeshDrawConfiguration mesh, uint meshVertexCount, uint sharedGroupCount)
    {
        ref readonly var draw = ref record.Draw;
        ref readonly var emission = ref record.Emission;
        if (!TryCountMeshGroups(mesh, meshVertexCount, draw.InstanceCount, sharedGroupCount, out var groupCount, out var instanceGroupCount))
        {
            // Left out, as the GPU preparation leaves out an indirect draw over the limits.
            var left = Interlocked.Increment(ref _meshDrawsOverLimits);
            if ((left & (left - 1)) == 0)
            {
                Console.Error.WriteLine($"[GPU][WARN] A mesh draw over the device group limits was left out ({left} so far): " +
                    $"groups={groupCount}/{mesh.Execution.MaxGroupCountX} instances={draw.InstanceCount} instance_groups={instanceGroupCount}/{mesh.Execution.MaxGroupCountY} " +
                    $"total={(ulong)groupCount * instanceGroupCount}/{mesh.Execution.MaxGroupTotalCount} vertices={draw.Count} " +
                    $"hash=0x{(record.State.Programs.VertexInput.Stage.Program?.Hash ?? 0ul):X16}.");
            }

            return;
        }

        if (RenderTrace.Enabled)
        {
            RenderTrace.Write($"MeshDraw vertices={draw.Count} instances={draw.InstanceCount} groups={groupCount} " +
                $"threads={mesh.Geometry.ThreadsPerGroup} ldsDwords={mesh.Geometry.LocalDataShareDwords}");
        }

        _host.DrawMeshTasks(groupCount, instanceGroupCount, 1);
        if (MeshDrawTrace.Active)
        {
            MeshDrawTrace.Write("command-recorded", $"groups={groupCount}/{instanceGroupCount}/1 threads={mesh.Geometry.ThreadsPerGroup} wave={mesh.Geometry.WaveSize} lds={mesh.Geometry.LocalDataShareDwords} firstVertex={emission.FirstVertex} firstInstance={emission.FirstInstance}");
            MeshDrawTrace.Recorded();
        }
    }

    [SkipLocalsInit]
    private ReadOnlySpan<BufferBinding> AcquireVertexBuffers(VertexInputInfo vertexInput)
    {
        using var profileScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.DrawVertexBufferAcquisition);
        var buffers = vertexInput.Buffers;
        if (buffers.Length > VertexInputInfo.MaxBuffers)
        {
            throw _host.Fatal($"The vertex input has too many buffers: count={buffers.Length} max={VertexInputInfo.MaxBuffers}.");
        }

        Span<VertexBufferRange> ranges = stackalloc VertexBufferRange[VertexInputInfo.MaxBuffers];
        Span<ulong> sizes = stackalloc ulong[buffers.Length];
        for (var slot = 0; slot < buffers.Length; slot++)
        {
            sizes[slot] = buffers[slot].Size;
        }

        foreach (var attribute in vertexInput.Attributes)
        {
            var slot = attribute.BufferIndex;
            var descriptor = attribute.Descriptor;
            if (buffers[slot].Stride != 0 || descriptor.RecordCount == 0 || descriptor.OutOfBounds != 2)
            {
                continue;
            }

            // This bounds mode tests only whether the record count is nonzero.
            // Constant attributes still need the full format extent.
            sizes[slot] = Math.Max(sizes[slot], (ulong)attribute.OffsetBytes + VertexAttributeFormats.StorageByteSize(descriptor));
        }

        var rangeCount = 0;
        for (var slot = 0; slot < buffers.Length; slot++)
        {
            ref readonly var vertex = ref buffers[slot];
            var size = sizes[slot];
            if (size == 0)
            {
                continue;
            }

            if (vertex.Address == 0 || size > ulong.MaxValue - vertex.Address)
            {
                throw _host.Fatal($"The vertex buffer range is invalid: address=0x{vertex.Address:X16} size=0x{size:X16}.");
            }

            ranges[rangeCount++] = new VertexBufferRange { BaseAddress = vertex.Address, RequestedEnd = vertex.Address + size };
        }

        ranges[..rangeCount].Sort(static (left, right) => left.BaseAddress.CompareTo(right.BaseAddress));
        Span<VertexBufferRange> merged = _vertexRanges;
        var mergedCount = 0;
        for (var i = 0; i < rangeCount; i++)
        {
            ref readonly var range = ref ranges[i];
            if (mergedCount != 0 && merged[mergedCount - 1].RequestedEnd >= range.BaseAddress)
            {
                merged[mergedCount - 1].RequestedEnd = Math.Max(merged[mergedCount - 1].RequestedEnd, range.RequestedEnd);
                continue;
            }

            merged[mergedCount++] = new VertexBufferRange { BaseAddress = range.BaseAddress, RequestedEnd = range.RequestedEnd };
        }

        for (var i = 0; i < mergedCount; i++)
        {
            ref var range = ref merged[i];
            var size = _host.ClampMappedSize(range.BaseAddress, range.RequestedSize);
            range.AcquiredEnd = range.BaseAddress + size;
            range.Binding = _host.ObtainBuffer(range.BaseAddress, size, isWritten: false);
        }

        var prepared = _vertexBindings.AsSpan(0, buffers.Length);
        BufferBinding? nullBuffer = null;
        Span<ulong> acquiredBytes = stackalloc ulong[buffers.Length];
        acquiredBytes.Clear();
        for (var slot = 0; slot < buffers.Length; slot++)
        {
            ref readonly var vertex = ref buffers[slot];
            if (sizes[slot] == 0)
            {
                nullBuffer ??= _host.NullBuffer;
                prepared[slot] = nullBuffer.Value;
                continue;
            }

            var found = -1;
            for (var i = 0; i < mergedCount; i++)
            {
                if (vertex.Address >= merged[i].BaseAddress && vertex.Address < merged[i].AcquiredEnd)
                {
                    found = i;
                    break;
                }
            }

            if (found < 0)
            {
                throw _host.Fatal($"The vertex buffer address is outside the acquired range: address=0x{vertex.Address:X16}.");
            }

            ref readonly var owner = ref merged[found];
            prepared[slot] = new BufferBinding(owner.Binding.Handle, owner.Binding.Offset + vertex.Address - owner.BaseAddress);
            acquiredBytes[slot] = owner.AcquiredEnd - vertex.Address;
        }

        foreach (var attribute in vertexInput.Attributes)
        {
            var slot = attribute.BufferIndex;
            _host.TraceVertexBuffer(vertexInput.Stage.Program?.Hash ?? 0, attribute, buffers[slot],
                prepared[slot], sizes[slot], acquiredBytes[slot]);
        }

        return prepared;
    }

    private PreparedIndexBuffer AcquireIndexBuffer(in IndexSource source)
    {
        using var profileScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.DrawIndexBufferAcquisition);
        if (!source.Enabled)
        {
            return default;
        }

        if (source.Size == 0)
        {
            throw _host.Fatal($"The index buffer is empty: address=0x{source.Address:X16} type={(int)source.Type}.");
        }

        var binding = source.HostData is { } hostData
            ? _host.UploadTransient(hostData, TransientIndexAlignment)
            : _host.ObtainBuffer(source.Address, source.Size, isWritten: false);
        return new PreparedIndexBuffer(binding, source.Size, source.Type);
    }

    private static bool IsSupportedSampleCount(uint samples) => samples is 1 or 2 or 4 or 8;

    private RenderingState AcquireAttachments(ref DrawState state)
    {
        using var profileScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.DrawAttachmentPreparation);
        var rendering = new RenderingState
        {
            Width = uint.MaxValue,
            Height = uint.MaxValue,
            Layers = uint.MaxValue,
            ColorAttachmentCount = state.ColorCount,
        };
        var attachmentSamples = 0u;
        var substitute = state.ColorCount != 0 && state.Depth.HasTarget &&
            MixedSampleColorResolver.NeedsSubstitution(_host.SupportsMixedAttachmentSamples, state.Colors[0].Resolution.Samples,
                state.Depth.Target.Target.Samples);
        if (substitute)
        {
            _host.PrepareMixedSampleFallback();
            NoteMixedSampleFallback(state.Colors[0].Resolution.Samples, state.Depth.Target.Target.Samples);
        }

        for (var i = 0; i < state.ColorCount; i++)
        {
            ref var target = ref state.Colors[i];
            if (!target.Image.IsValid)
            {
                throw _host.Fatal($"A color target has no image: slot={target.Slot} address=0x{target.Resolution.BaseAddress:X16}.");
            }

            var acquired = _host.AcquireColorAttachment(in target);
            target.Image = acquired.Image;
            target.View = acquired.View;
            var samples = target.Resolution.Samples;
            if (acquired.Samples != samples || acquired.View.Handle == 0)
            {
                throw _host.Fatal($"The color attachment does not match its target: slot={target.Slot} imageSamples={acquired.Samples} targetSamples={samples} view=0x{acquired.View.Handle:X}.");
            }

            if (attachmentSamples == 0)
            {
                attachmentSamples = samples;
            }
            else if (attachmentSamples != samples)
            {
                throw _host.Fatal($"Mixed color attachment sample counts are not supported: first={attachmentSamples} next={samples}.");
            }

            if (substitute && acquired.Packed is not null)
            {
                throw _host.Fatal($"A packed color target cannot be drawn through a multisample temporary: slot={target.Slot} " +
                    $"address=0x{target.Resolution.BaseAddress:X16} colorSamples={samples} depthSamples={state.Depth.Target.Target.Samples}.");
            }

            var view = target.Resolution.Request.View;
            rendering.Width = Math.Min(rendering.Width, target.Resolution.Extent.Width);
            rendering.Height = Math.Min(rendering.Height, target.Resolution.Extent.Height);
            rendering.Layers = Math.Min(rendering.Layers, view.LayerCount);
            var clear = acquired.MetadataClear ? acquired.MetadataClearValue : target.Resolution.ColorClearValue;
            if (acquired.Packed is { } binding) clear = binding.Encoding.ConvertClear(clear);
            rendering.ColorAttachments[i] = new RenderingAttachment(
                acquired.View,
                target.Resolution.AttachmentFormat,
                clear.Uint32_0,
                clear.Uint32_1,
                clear.Uint32_2,
                clear.Uint32_3,
                acquired.MetadataClear,
                HasDepth: false,
                DepthClear: false,
                HasStencil: false,
                StencilClear: false) {
                    Packed = acquired.Packed,
                    Backing = substitute ? acquired.Backing : null,
                    BackingRange = new SubresourceRange(view.BaseLevel, 1, view.BaseLayer, view.LayerCount),
                };
        }

        if (state.Depth.HasTarget)
        {
            ref var depth = ref state.Depth;
            var target = depth.Target.Target;
            // The pass renders the layers all its targets have, so its depth view has no others: a driver can clear every layer of the
            // view (AMD's does), and the depth and the pending clear of a layer the color targets lack stay as they are.
            if (rendering.Layers < target.Request.View.LayerCount)
            {
                var request = target.Request;
                request.View = request.View with { LayerCount = rendering.Layers };
                target = target with { Request = request };
                depth.Target = depth.Target with { Target = target };
            }

            var acquired = _host.AcquireDepthAttachment(in depth);
            depth.View = acquired.View;
            depth.MetadataClear = acquired.MetadataClear;
            depth.StencilMetadataClear = acquired.StencilMetadataClear;
            if (acquired.View.Handle == 0 || acquired.Samples != target.Samples)
            {
                throw _host.Fatal($"The depth attachment does not match its target: imageSamples={acquired.Samples} targetSamples={target.Samples} view=0x{acquired.View.Handle:X}.");
            }

            if (attachmentSamples == 0)
            {
                attachmentSamples = target.Samples;
            }
            else if (attachmentSamples != target.Samples)
            {
                // Rasterization runs at the depth sample count. The color attachments keep theirs with the mixed-samples
                // extensions; without them the host draws through temporaries of the depth sample count and resolves back.
                if (attachmentSamples > target.Samples)
                {
                    throw _host.Fatal($"Mixed color and depth sample counts are not supported: color={attachmentSamples} depth={target.Samples}.");
                }

                if (_host.SupportsMixedAttachmentSamples)
                {
                    rendering.ColorSamples = attachmentSamples;
                }
                else
                {
                    rendering.SubstitutedColorSamples = attachmentSamples;
                }

                attachmentSamples = target.Samples;
            }

            var loadState = depth.LoadState;
            _host.TransitionDepthAttachment(in depth, loadState.AttachmentWriteAspects(target.Format));
            var view = target.Request.View;
            rendering.Width = Math.Min(rendering.Width, target.Width);
            rendering.Height = Math.Min(rendering.Height, target.Height);
            rendering.Layers = Math.Min(rendering.Layers, view.LayerCount);
            var aspects = ViewFormatRules.DepthAspects(target.Format);
            rendering.DepthStencilAttachment = new RenderingAttachment(
                acquired.View,
                view.Format,
                BitConverter.SingleToUInt32Bits(depth.Target.State.DepthClearValue),
                depth.Target.State.StencilClearValue,
                0,
                0,
                IsClear: false,
                HasDepth: (aspects & ImageAspectFlags.DepthBit) != 0,
                DepthClear: depth.LoadClear,
                HasStencil: (aspects & ImageAspectFlags.StencilBit) != 0,
                StencilClear: depth.LoadStencilClear);
        }

        if (state.ColorCount == 0 && !state.Depth.HasTarget)
        {
            rendering.Width = _host.Limits.MaxFramebufferWidth;
            rendering.Height = _host.Limits.MaxFramebufferHeight;
        }
        else if (!IsSupportedSampleCount(attachmentSamples))
        {
            throw _host.Fatal($"The render state has no valid attachments: samples={attachmentSamples} colors={state.ColorCount} depth={state.Depth.HasTarget}.");
        }

        if (rendering.Layers == uint.MaxValue)
        {
            rendering.Layers = 1;
        }

        if (rendering.Width == 0 || rendering.Height == 0 || rendering.Layers == 0 || rendering.Width == uint.MaxValue || rendering.Height == uint.MaxValue)
        {
            throw _host.Fatal($"The rendering area is invalid: width={rendering.Width} height={rendering.Height} layers={rendering.Layers}.");
        }

        rendering.Samples = attachmentSamples == 0 ? 1 : attachmentSamples;
        return rendering;
    }

    private PipelineHandle ResolvePipeline(ResolvedDraw record, ref DrawState state, VertexInputInfo vertexInput, PixelInputInfo? pixelInput)
    {
        var boundSlots = 0u;
        for (var index = 0; index < state.ColorCount; index++)
        {
            boundSlots |= 1u << (int)state.Colors[index].Slot;
        }

        var key = new PipelineKey(
            record.ContextStamp,
            record.DynamicStamp,
            record.TargetVersion,
            state.ColorCount,
            boundSlots,
            state.Depth.HasTarget,
            vertexInput.Attributes,
            vertexInput.Buffers,
            pixelInput?.InterpolatorSettings,
            state.Programs.Vertex.Id,
            state.Programs.Pixel.Id,
            (int)record.Topology,
            record.PrimitiveRestart,
            state.Programs.DisableBlending);
        var kept = _pipeline;
        if (kept.Valid && kept.Key == key && kept.Rendering.Matches(in state.Rendering))
        {
            return kept.Handle;
        }

        var pipeline = _pipelines.CreateGraphicsPipeline(
            DrawState.BoundColors(ref state),
            in state.Depth,
            vertexInput,
            pixelInput,
            record.Context,
            in state.Rendering,
            record.Topology,
            record.PrimitiveRestart,
            state.Programs.DisableBlending,
            state.Programs.Vertex,
            state.Programs.Pixel);
        kept.Key = key;
        kept.Rendering = state.Rendering;
        kept.Handle = pipeline;
        kept.Valid = true;
        return pipeline;
    }

    private void EmitDraw(GuestPrimitiveType primitiveType, VertexInputInfo vertexInput, in DrawCall draw, in DrawEmission emission)
    {
        switch (primitiveType)
        {
            case GuestPrimitiveType.PointList:
            case GuestPrimitiveType.LineList:
            case GuestPrimitiveType.LineStrip:
            case GuestPrimitiveType.TriangleList:
            case GuestPrimitiveType.TriangleFan:
            case GuestPrimitiveType.TriangleStrip:
            case GuestPrimitiveType.Polygon:
            case GuestPrimitiveType.RectangleList:
                if (emission.Indexed)
                {
                    _host.DrawIndexed(draw.Count, draw.InstanceCount, 0, emission.VertexOffset, emission.FirstInstance);
                }
                else
                {
                    _host.Draw(draw.Count, draw.InstanceCount, emission.FirstVertex, emission.FirstInstance);
                }

                break;
            case GuestPrimitiveType.RectangleListLegacy:
                if (emission.Indexed)
                {
                    throw _host.Fatal($"The primitive type is unknown for an indexed draw: primitiveType={(uint)primitiveType}.");
                }

                if (_host.SupportsNativeRectangles)
                {
                    // Keep guest vertex IDs unchanged; the host fills each three-vertex rectangle.
                    _host.Draw(draw.Count, draw.InstanceCount, emission.FirstVertex, emission.FirstInstance);
                    break;
                }

                if (draw.Count != 3 || vertexInput.Buffers.Length != 0)
                {
                    throw _host.Fatal($"A legacy rectangle list needs three vertices and no vertex buffers: count={draw.Count} buffers={vertexInput.Buffers.Length}.");
                }

                _host.Draw(4, draw.InstanceCount, emission.FirstVertex, emission.FirstInstance);
                break;
            case GuestPrimitiveType.QuadListLegacy:
                if ((draw.Count & 0x3) != 0)
                {
                    throw _host.Fatal($"A legacy quad list count is not a multiple of four: count={draw.Count}.");
                }

                for (var i = 0u; i < draw.Count; i += 4)
                {
                    if (emission.Indexed)
                    {
                        _host.DrawIndexed(4, draw.InstanceCount, i, emission.VertexOffset, emission.FirstInstance);
                    }
                    else
                    {
                        _host.Draw(4, draw.InstanceCount, i + emission.FirstVertex, emission.FirstInstance);
                    }
                }

                break;
            default:
                throw _host.Fatal($"The primitive type is unknown: primitiveType={(uint)primitiveType}.");
        }
    }
}
