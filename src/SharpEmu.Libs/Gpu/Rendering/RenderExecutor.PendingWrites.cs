// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.InteropServices;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.ShaderCompiler.Resources;

namespace SharpEmu.Libs.Gpu.Rendering;

public sealed partial class RenderExecutor
{
    public PendingGpuWrites PendingWrites { get; }

    internal GpuCommands.IndirectArgumentWindow? IndirectArguments { get; set; }
    private readonly List<PendingMark> _argumentWriteRanges = new();

    // An operand read can post work to the render thread. Take the writer's sequence only
    // after the read, and publish all its marks together.
    private long PreserveIndirectReads(out bool overlaps)
    {
        overlaps = false;
        foreach (var mark in _argumentWriteRanges)
            overlaps |= IndirectArguments!.BeforeShaderWrite(mark.Address, mark.Size);
        var sequence = _recorder.NextSequence();
        if (sequence != 0)
            PendingWrites.MarkBatch(CollectionsMarshal.AsSpan(_argumentWriteRanges), sequence);
        return sequence;
    }

    private void Record(ResolvedDraw record)
    {
        if (IndirectArguments is not null)
        {
            // A previous record can fail during collection, preservation or sequence allocation.
            _argumentWriteRanges.Clear();
            CollectDrawWrites(record, _argumentWriteRanges);
            record.Sequence = PreserveIndirectReads(out _);
        }
        else
        {
            record.Sequence = _recorder.NextSequence();
            if (record.Sequence != 0) MarkPendingWrites(record);
        }
        _recorder.Record(record);
    }

    private void Record(ResolvedDispatch record)
    {
        if (!record.Skipped && IndirectArguments is { } window)
        {
            if (record.IndirectArgumentsAddress != 0)
                record.FetchedArguments = window.DispatchOperand;
            _argumentWriteRanges.Clear();
            CollectDispatchWrites(record, _argumentWriteRanges);
            record.Sequence = PreserveIndirectReads(out record.WritesFetchedArguments);
        }
        else
        {
            record.Sequence = _recorder.NextSequence();
            if (record.Sequence != 0) MarkPendingWrites(record);
        }
        _recorder.Record(record);
    }

    [ThreadStatic]
    private static List<PendingMark>? t_markBatch;

    private static List<PendingMark> TakeMarkBatch()
    {
        var marks = t_markBatch ??= new List<PendingMark>(8);
        marks.Clear();
        return marks;
    }

    private void MarkPendingWrites(ResolvedDraw record)
    {
        var marks = TakeMarkBatch();
        CollectDrawWrites(record, marks);
        PendingWrites.MarkBatch(CollectionsMarshal.AsSpan(marks), record.Sequence);
    }

    private void MarkPendingWrites(ResolvedDispatch record)
    {
        var marks = TakeMarkBatch();
        CollectDispatchWrites(record, marks);
        PendingWrites.MarkBatch(CollectionsMarshal.AsSpan(marks), record.Sequence);
    }

    private static void CollectDrawWrites(ResolvedDraw record, List<PendingMark> into)
    {
        switch (record.Kind)
        {
            case ResolvedDrawKind.Draw:
            case ResolvedDrawKind.Tessellation:
                CollectTargets(record, into);
                CollectStageWrites(record.State.Programs.VertexInput.Stage, into);
                if (record.State.Programs.Tessellation is { } tessellation)
                {
                    CollectStageWrites(tessellation.Hull.Input.Stage, into);
                    if (tessellation.Hull.Input.Stage.Program?.Frontend?.TessellationLocalDataRing is { } ring)
                        CollectRange(ring.Address, ring.Bytes, PendingWriteKind.Buffer, into);
                }
                if (record.State.PixelActive)
                {
                    CollectStageWrites(record.State.Programs.PixelInput.Stage, into);
                }

                break;
            case ResolvedDrawKind.ClearColorTargets:
            case ResolvedDrawKind.ColorFastClearElimination:
                CollectTargets(record, into);
                break;
            case ResolvedDrawKind.MultisampleResolve:
                Collect(record.ResolveDestination.Resolution.Request.Description.Data, PendingWriteKind.Target, into);
                break;
            case ResolvedDrawKind.DepthStencilCopy:
                Collect(record.CopyWrite.Description.Data, PendingWriteKind.Target, into);
                break;
        }
    }

    internal static void CollectDrawTargets(ResolvedDraw record, List<PendingMark> into) => CollectTargets(record, into);

    internal void CollectDrawStageWrites(ResolvedDraw record, List<PendingMark> into)
    {
        if (record.Kind != ResolvedDrawKind.Draw || record.State.Programs is not { } programs) return;
        CollectStageWrites(programs.VertexInput.Stage, into);
        if (record.State.PixelActive) CollectStageWrites(programs.PixelInput.Stage, into);
    }

    internal static bool MatchesDispatchWrites(ResolvedDispatch record, List<PendingMark> published)
    {
        var marks = TakeMarkBatch();
        CollectDispatchWrites(record, marks);
        return record.Skipped || CollectionsMarshal.AsSpan(marks).SequenceEqual(CollectionsMarshal.AsSpan(published));
    }

    // The marks a dispatch record would make, collected for a deferred dispatch's finalization.
    internal static void CollectDispatchWrites(ResolvedDispatch record, List<PendingMark> into)
    {
        if (record.Skipped)
        {
            return;
        }

        if (record.Program.ImageCopy is { } imageCopy)
        {
            CollectRange(imageCopy.Destination.Description.Data.Address, imageCopy.Destination.Description.Data.Size, PendingWriteKind.Target, into);
            return;
        }
        CollectStageWrites(record.Program.Input.Stage, into);
        if (record.ConstantFill is { } fill)
        {
            CollectRange(fill.Address, fill.Size, PendingWriteKind.Fill, into);
        }

        if (record.BoundedFill is { } bounded)
        {
            CollectRange(bounded.Address, bounded.Size, PendingWriteKind.Fill, into);
        }

        if (record.BoundedCopy is { } copy)
        {
            CollectRange(copy.Destination, copy.Words * sizeof(uint), PendingWriteKind.Copy, into);
        }

        if (record.ImageClear is { } clear)
        {
            CollectRange(clear.Descriptor.Address, clear.Size, PendingWriteKind.Fill, into);
        }
    }

    private static void CollectRange(ulong address, ulong size, PendingWriteKind kind, List<PendingMark> into)
    {
        if (size != 0)
        {
            into.Add(new PendingMark(address, size, kind));
        }
    }

    private static void CollectTargets(ResolvedDraw record, List<PendingMark> into)
    {
        ref var state = ref record.State;
        for (var index = 0; index < state.ColorCount; index++)
        {
            Collect(state.Colors[index].Resolution.Request.Description.Data, PendingWriteKind.Target, into);
        }

        if (state.Depth.HasTarget)
        {
            // A read-only depth bind can still consume an HTile load clear.
            Collect(state.Depth.Target.Target.Request.Description.Data, PendingWriteKind.Target, into);
            if (state.WritesStencil)
                Collect(state.Depth.Target.Target.Request.Description.Stencil, PendingWriteKind.Target, into);
        }
    }

    private static void Collect(in GuestSpan data, PendingWriteKind kind, List<PendingMark> into) => CollectRange(data.Address, data.Size, kind, into);

    private static void CollectStageWrites(in ShaderStageResources stage, List<PendingMark> into)
    {
        if (stage.Program is not { } program)
        {
            return;
        }

        var resources = stage.Resources;
        var buffers = resources.Buffers;
        for (var index = 0; index < program.Buffers.Length && index < buffers.Length; index++)
        {
            if (!program.Buffers[index].Written || buffers[index].Length < 4)
            {
                continue;
            }

            var descriptor = BufferDescriptorWords.From(buffers[index]);
            if (descriptor.Address != 0 && descriptor.Reach(program.Resources?.Info.Buffers[index]) is { } footprint)
            {
                CollectRange(descriptor.Address, footprint, PendingWriteKind.Buffer, into);
            }
        }

        var images = resources.Images;
        var shapes = program.Resources?.Info.Images;
        for (var index = 0; index < program.Images.Length && index < images.Length; index++)
        {
            var image = program.Images[index];
            if (!image.Written || image.Class != ImageResourceClass.Storage || images[index].Length < 4)
            {
                continue;
            }

            if (shapes is not null && index < shapes.Count && TryGetImageData(program, shapes[index], images[index], index, out var data))
            {
                CollectRange(data.Address, data.Size, PendingWriteKind.Image, into);
            }
        }

        foreach (var range in resources.DeviceAddressRanges)
        {
            if (range.Written)
            {
                CollectRange(range.Base, range.Size, PendingWriteKind.Range, into);
            }
        }

        // The buffers the stage's call records name for their callees (ShaderStageResources.CallRecordRanges).
        foreach (var range in stage.CallRecordRanges ?? [])
        {
            if (range.Written)
            {
                CollectRange(range.Base, range.Size, PendingWriteKind.Range, into);
            }
        }

        // Those a record holds itself are read when the item is recorded.
        if (program.CallRecordCallees.Any(static callee => callee.Buffers.Any(static buffer => buffer.Written)))
        {
            CollectRange(0, 1, PendingWriteKind.Unplaced, into);
        }

        // The ranges leave out the stores through descriptors that the program finds at run time.
        if (program.WritesDeviceAddresses)
        {
            CollectRange(0, 1, PendingWriteKind.Unreported, into);
        }
    }

    internal static bool TryGetImageData(ShaderProgramInfo program, ImageResource image, uint[] words, int imageIndex, out GuestSpan data)
    {
        data = default;
        if (new TextureDescriptorWords(words).BaseAddress == 0)
        {
            return false;
        }

        var shape = ImageRequestBuilders.ShapeOf(image);
        var resolution = program.Frontend is { } frontend
            ? frontend.ResolveTexture(words, shape, program.Hash, imageIndex)
            : ImageRequestBuilders.Texture(words, shape, program.Hash, imageIndex);
        data = resolution.Request.Description.Data;
        return data.Size != 0;
    }
}

// One write mark a deferred dispatch publishes when it is finalized.
public readonly record struct PendingMark(ulong Address, ulong Size, PendingWriteKind Kind);
