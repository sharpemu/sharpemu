// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE;
using SharpEmu.HLE.Diagnostics;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.ShaderCompiler.Vulkan;
using Silk.NET.Vulkan;

namespace SharpEmu.Libs.Gpu.Rendering;

internal sealed partial class RenderRecorder
{
    private ComputeProgram? _keptComputeProgram;
    private PipelineHandle _keptComputePipeline;
    private DispatchChain? _dispatchChain;

    public void Record(ResolvedDispatch record)
    {
        try
        {
            RecordDispatch(record);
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

    private void RecordDispatch(ResolvedDispatch record)
    {
        if (!_host.IsRecording)
        {
            throw _host.Fatal("A dispatch has no recording command buffer.");
        }

        _host.RunPendingOperations();
        SetDebugInformation(in record.Debug);
        if (record.Skipped)
        {
            return;
        }

        var computeProgram = record.Program;
        if (computeProgram.ImageCopy is { } copy)
        {
            if (_host.TryCopyImage(copy.Source, copy.Destination))
            {
                _host.ResetBindings();
                return;
            }
            computeProgram = copy.Fallback();
            record.Program = computeProgram;
            if (!computeProgram.Available || computeProgram.Consumed)
                return;
        }
        var input = computeProgram.Input;
        var program = input.Stage.Program!;
        if (DiagnosticComputeSkip.Matches(program.Hash, input.Stage.ShaderBase))
        {
            _host.ResetBindings();
            return;
        }

        if (record.IndirectArgumentsAddress == 0)
        {
            bool consumed;
            using (VideoOut.RenderPhaseProfile.MeasureDetail(VideoOut.RenderPhaseProfile.Phase.DispatchConsume))
            {
                consumed = !record.WritesFetchedArguments && TryConsume(record, program);
            }

            var kinds = (record.MetadataClear is not null ? 1 : 0) | (record.ConstantFill is not null ? 2 : 0) | (record.BoundedFill is not null ? 4 : 0) |
                (record.BoundedCopy is not null ? 8 : 0) | (record.ImageClear is not null ? 16 : 0);
            if (kinds != 0)
            {
                Diagnostics.DispatchRunTally.NoteConsume(program.Hash, kinds, consumed);
            }

            if (consumed)
            {
                _host.ResetBindings();
                return;
            }

            if (record.GroupsX == 0 || record.GroupsY == 0 || record.GroupsZ == 0)
            {
                return;
            }
        }

        NoteWholeWrites(record);
        _host.EndRendering();
        using (_host.BeginPreparation())
        {
            PipelineHandle pipeline;
            if (ReferenceEquals(computeProgram, _keptComputeProgram))
            {
                pipeline = _keptComputePipeline;
            }
            else
            {
                using (VideoOut.RenderPhaseProfile.MeasureDetail(VideoOut.RenderPhaseProfile.Phase.DispatchPipeline))
                {
                    while (!_pipelines.TryCreateComputePipeline(input, computeProgram.Program, out pipeline))
                    {
                        using var waitScope = VideoOut.RenderPhaseProfile.MeasureDetail(VideoOut.RenderPhaseProfile.Phase.ComputePipelineWait);
                        // The stream waits for a pipeline build: the guest clock stands still (GuestClockHold), and
                        // the draw waits for a host compile (HostCompileStall).
                        using var clockHold = SharpEmu.HLE.GuestClockHold.Scope.Begin();
                        using var stall = HostCompileStall.Shared.Begin();
                        if (_pipelines.GetComputePipelineCompletion(computeProgram.Program) is { } completion)
                        {
                            // On the window's thread the window keeps reading its messages meanwhile.
                            VideoOut.HostWindowPump.Wait(completion);
                            completion.GetAwaiter().GetResult();
                        }
                        else
                        {
                            Thread.Yield();
                        }
                    }
                }

                _keptComputeProgram = computeProgram;
                _keptComputePipeline = pipeline;
            }

            if (!TryReplayDispatch(record, computeProgram, input, in pipeline))
            {
                RecordPreparedDispatch(record, computeProgram, input, program, in pipeline);
            }
        }

        if (record.BoundedCopy is { } wordCopy)
            _host.NoteGpuWordCopy(wordCopy.Destination, wordCopy.Words * sizeof(uint));

        _host.ResetBindings();
    }

    private void RecordPreparedDispatch(ResolvedDispatch record, ComputeProgram computeProgram, ComputeInputInfo input, ShaderProgramInfo program,
        in PipelineHandle pipeline)
    {
        _dispatchReplayValid = false;
        _host.TraceComputeInputs(input.Stage, record.IndirectArgumentsAddress, record.GroupsX, record.GroupsY, record.GroupsZ);
        {
            // Decided before the preparation, so the hazard barrier joins a guest barrier the preparation would
            // otherwise record on its own. The native commands the preparation records order themselves.
            var chain = _dispatchChain ??= new DispatchChain();
            var stage = input.Stage;
            if (chain.NeedsHazardBarrier(record, in stage, _host.DeferredBarrierPromotions))
            {
                _host.ShaderWriteHazardBarrier();
            }

            // The indirect arguments are registered before the resources bind, so acquiring them merges no owner the
            // dispatch already bound.
            using var arguments = record.FetchedArguments is { } fetched ? _host.PrepareFetchedDispatchArguments(fetched)
                : record.IndirectArgumentsAddress != 0 ? _host.PrepareIndirectDispatchArguments(record.IndirectArgumentsAddress) : null;
            var bindings = PrepareBindings(input.Stage);
            if (program.UsesDeviceAddresses)
            {
                _host.PrepareDeviceAddresses();
            }

            _host.BindResources(bindings);
            var owners = _host.BufferOwnerGeneration;
            // Diagnostic readbacks may finish a submission. Complete them before final native bindings.
            var imageSnapshot = _host.BeginComputeImageSnapshot(bindings);
            arguments?.Rebind();
            for (var attempt = 0; _host.BufferOwnerGeneration != owners; attempt++)
            {
                if (attempt == 8)
                {
                    throw _host.Fatal("Compute buffer owners did not stabilize.");
                }

                owners = _host.BufferOwnerGeneration;
                _host.RebindBuffers(bindings);
                arguments?.Rebind();
            }

            // The groups and thread limits come from the GPU-written counts; the pass binds its own pipeline, so it is
            // recorded before this dispatch's bindings and outside its checked window.
            using var threadDispatch = record.GpuThreadCounts
                ? _host.PrepareThreadDispatch(arguments ?? throw _host.Fatal("GPU thread counts have no prepared arguments."),
                    bindings, [input.ThreadsX, input.ThreadsY, input.ThreadsZ], GroupAxisOrder(input))
                : null;
            var guardedDispatch = threadDispatch is null && record.IndirectArgumentsAddress != 0 && _host.GuardsIndirectArguments
                ? _host.GuardIndirectDispatch(arguments, record.IndirectArgumentsAddress, GroupAxisOrder(input))
                : default;
            Span<IPreparedBindings> stages = [bindings];
            _host.CommitBindings(PipelineBindPoint.Compute, in pipeline, stages);
            _host.BeginCheckedDispatch();
            _host.BindPipeline(PipelineBindPoint.Compute, in pipeline);
            if (threadDispatch is not null)
            {
                threadDispatch.Dispatch();
            }
            else if (guardedDispatch.Handle != 0)
            {
                _host.DispatchIndirect(guardedDispatch);
            }
            else if (record.IndirectArgumentsAddress == 0 || !TryDispatchIndirect(record, arguments, input))
            {
                var (groupsX, groupsY, groupsZ) = PhysicalGroups(input, record);
                _host.Dispatch(groupsX, groupsY, groupsZ);
            }

            _host.EndCheckedDispatch();
            chain.Commit(_host.TryDeferShaderAccessBarrier(), _host.DeferredBarrierPromotions);
            _host.EndComputeImageSnapshot(imageSnapshot, bindings);
            if (record.IndirectArgumentsAddress == 0 && computeProgram.KnownWrite is { } known)
            {
                _host.NoteKnownGpuContents(known.Address, known.Words);
                known.Release();
            }

            if (DispatchReplayEnabled && record.IndirectArgumentsAddress == 0 && !record.GpuThreadCounts && threadDispatch is null && imageSnapshot == 0 &&
                IsDispatchReplayable(program) && _host.CurrentItemSequence is var sequence and not 0)
            {
                _dispatchReplayStage = stage;
                _dispatchReplayPipeline = pipeline;
                _dispatchReplaySequence = sequence;
                _dispatchReplayValid = true;
                _host.SealDispatchReplay();
            }
        }
    }

    private static readonly bool DispatchReplayEnabled = Environment.GetEnvironmentVariable("SHARPEMU_DISPATCH_REPLAY") != "0";
    private bool _dispatchReplayValid;
    private long _dispatchReplaySequence;
    private ShaderStageResources _dispatchReplayStage;
    private PipelineHandle _dispatchReplayPipeline;
    private static readonly ThreadCounter _dispatchReplays = new();
    private static readonly string[] DispatchMissNames =
        ["sequence", "pipeline", "program", "images", "samplers", "buffers", "table", "extras", "ranges", "heaps", "mips", "host"];
    private static readonly ThreadCounter[] _dispatchMisses = Array.ConvertAll(DispatchMissNames, _ => new ThreadCounter());

    private static bool DispatchMiss(int reason)
    {
        _dispatchMisses[reason].Increment();
        return false;
    }

    internal static string TakeDispatchReplayReport()
    {
        var parts = new List<string>();
        for (var index = 0; index < DispatchMissNames.Length; index++)
        {
            var count = _dispatchMisses[index].Take();
            if (count != 0)
            {
                parts.Add(FormattableString.Invariant($"{DispatchMissNames[index]}:{count}"));
            }
        }

        return FormattableString.Invariant($"dispatch_replays={_dispatchReplays.Take()} dispatch_replay_miss=") +
            (parts.Count == 0 ? "none" : string.Join(",", parts));
    }

    private bool TryReplayDispatch(ResolvedDispatch record, ComputeProgram computeProgram, ComputeInputInfo input, in PipelineHandle pipeline)
    {
        if (!_dispatchReplayValid)
        {
            return false;
        }

        _dispatchReplayValid = false;
        if (!DispatchReplayEnabled || record.IndirectArgumentsAddress != 0 || record.GpuThreadCounts || MeshDrawTrace.Active)
        {
            return false;
        }

        var sequence = _host.CurrentItemSequence;
        if (sequence == 0 || sequence != _dispatchReplaySequence + 1)
        {
            return DispatchMiss(0);
        }

        if (pipeline.Pipeline != _dispatchReplayPipeline.Pipeline || pipeline.Layout != _dispatchReplayPipeline.Layout)
        {
            return DispatchMiss(1);
        }

        var stage = input.Stage;
        if (stage.GpuThreadLimits || _dispatchReplayStage.GpuThreadLimits)
        {
            return DispatchMiss(7);
        }

        var replaceTable = false;
        if (StageInputMismatch(in stage, in _dispatchReplayStage, compareThreadLimits: false) is var mismatch and >= 0)
        {
            // Only the flattened table may differ: the host uploads it again and pushes its descriptor alone.
            if (mismatch != 4)
            {
                return DispatchMiss(2 + mismatch);
            }

            if (StageInputMismatchAfterTable(in stage, in _dispatchReplayStage) is var after and >= 0)
            {
                return DispatchMiss(2 + after);
            }

            replaceTable = true;
        }

        if (!_host.TryReplayDispatch(in pipeline, in stage, replaceTable))
        {
            return DispatchMiss(11);
        }

        var chain = _dispatchChain ??= new DispatchChain();
        if (chain.NeedsHazardBarrier(record, in stage, _host.DeferredBarrierPromotions))
        {
            _host.ShaderWriteHazardBarrier();
        }

        _host.BeginCheckedDispatch();
        _host.BindPipeline(PipelineBindPoint.Compute, in pipeline);
        var (groupsX, groupsY, groupsZ) = PhysicalGroups(input, record);
        _host.Dispatch(groupsX, groupsY, groupsZ);
        _host.EndCheckedDispatch();
        chain.Commit(_host.TryDeferShaderAccessBarrier(), _host.DeferredBarrierPromotions);
        if (computeProgram.KnownWrite is { } known)
        {
            _host.NoteKnownGpuContents(known.Address, known.Words);
            known.Release();
        }

        _dispatchReplayStage = stage;
        _dispatchReplaySequence = sequence;
        _dispatchReplayValid = true;
        _host.SealDispatchReplay();
        _dispatchReplays.Increment();
        return true;
    }

    // A compute fill or copy the host did not take runs as a dispatch that writes every dword of its range. The images inside the
    // range take the written bytes, those with GPU writes of their own too, which a raw binding alone leaves them.
    private void NoteWholeWrites(ResolvedDispatch record)
    {
        if (record.BoundedFill is { } fill)
        {
            _host.NoteWholeWrite(fill.Address, fill.Size);
        }

        if (record.BoundedCopy is { } copy)
        {
            _host.NoteWholeWrite(copy.Destination, copy.Words * sizeof(uint));
        }
    }

    private bool TryConsume(ResolvedDispatch record, ShaderProgramInfo program)
    {
        if (record.MetadataClear is { } probes)
        {
            if (TryClearMetadata(probes, record.MetadataClearHasExclusiveOr, program.Frontend is not null && program.StoresUniformValues))
            {
                return true;
            }

            RecordHtileRewrite(probes, record.MetadataClearHasExclusiveOr, program);
        }

        if (record.ConstantFill is { } fill)
        {
            var consumed = _host.TryClearImageFromBuffer(fill.Address, fill.Size, fill.Value) ||
                           _host.TryAbsorbDccFill(fill.Address, fill.Size, fill.Value);
            if (RenderTrace.Enabled && RenderTrace.MetadataClear())
            {
                RenderTrace.Write($"Constant fill: shader=0x{program.Hash:X16} address=0x{fill.Address:X16} size=0x{fill.Size:X} value=0x{fill.Value:X8} consumed={consumed}");
            }

            if (consumed)
            {
                return true;
            }
        }

        if (record.BoundedFill is { } bounded)
        {
            var consumed = _host.TryFillDccMetadata(bounded.Address, bounded.Size, bounded.Value);
            if (RenderTrace.Enabled && RenderTrace.MetadataClear())
            {
                RenderTrace.Write($"Bounded fill: shader=0x{program.Hash:X16} address=0x{bounded.Address:X16} size=0x{bounded.Size:X} value=0x{bounded.Value:X8} consumed={consumed}");
            }

            if (consumed)
            {
                return true;
            }
        }

        if (record.BoundedCopy is { } copy)
        {
            var consumed = _host.TryCopyWordsOnHost(copy.Destination, copy.Source, copy.Modulus, copy.Words);
            if (RenderTrace.Enabled)
            {
                RenderTrace.Write(
                    $"Bounded copy: shader=0x{program.Hash:X16} src=0x{copy.Source:X16} dst=0x{copy.Destination:X16} words={copy.Words} modulus={copy.Modulus} consumed={consumed}");
            }

            if (consumed)
            {
                record.Program.KnownWrite?.Release();
                return true;
            }

            Diagnostics.DccWriterTrace.Refuse(program.Hash, $"copy refused by the host dst=0x{copy.Destination:X} words={copy.Words} modulus={copy.Modulus}");
        }

        if (record.ImageClear is { } clear)
        {
            var address = clear.Descriptor.Address;
            if (!_host.TryClearImageFromBuffer(address, clear.Size, clear.PackedClear))
            {
                var registered = _host.TryAbsorbDccFill(address, clear.Size, clear.PackedClear);
                var filledOnHost = !registered && _host.TryFillDccMetadata(address, clear.Size, clear.PackedClear);
                if (RenderTrace.Enabled && RenderTrace.MetadataClear())
                {
                    RenderTrace.Write(
                        $"{(registered ? "Tracked" : filledOnHost ? "Filled on the host" : "Deferred")} a metadata clear: shader=0x{program.Hash:X16} address=0x{address:X16} size=0x{clear.Size:X16} value=0x{clear.PackedClear:X8}");
                }

                return registered || filledOnHost;
            }

            if (RenderTrace.Enabled && RenderTrace.ImageClear())
            {
                RenderTrace.Write($"Consumed a compute image clear: shader=0x{program.Hash:X16} address=0x{address:X16} size=0x{clear.Size:X16} value=0x{clear.PackedClear:X8}");
            }

            return true;
        }

        return false;
    }

    private bool TryClearMetadata(MetadataBufferProbe[] probes, bool hasExclusiveOr, bool readsOnlyGuardStores)
    {
        foreach (var probe in probes)
        {
            if (_host.IsMetadata(probe.Address) && (!probe.Written || (probe.Read && !readsOnlyGuardStores)))
            {
                return false;
            }
        }

        if (hasExclusiveOr)
        {
            return false;
        }

        // Every buffer it writes has to be a whole metadata surface: a store anywhere else is not a clear, and neither
        // is a small buffer that only starts where a surface's metadata was registered.
        foreach (var probe in probes)
        {
            if (probe.Written && !_host.CoversMetadata(probe.Address, probe.Size))
            {
                return false;
            }
        }

        foreach (var probe in probes)
        {
            if (probe.Written && _host.ClearMetadata(probe.Address))
            {
                return true;
            }
        }

        return false;
    }

    // AGC clears a depth surface's HTile with a kernel that reads it and stores it back masked with constants (Ghost of
    // Yotei's water shadow maps, cs 0xB25B01FF1361E795). Such a kernel touches one buffer and nothing else; it still runs,
    // and the host records the clear for the next bind of the depth target when the buffer covers a registered HTile.
    private void RecordHtileRewrite(MetadataBufferProbe[] probes, bool hasExclusiveOr, ShaderProgramInfo program)
    {
        if (hasExclusiveOr || probes is not [{ Written: true, Read: true } probe] || program.Images.Length != 0 ||
            program.SamplerCount != 0 || program.UsesDeviceAddresses || !_host.IsMetadata(probe.Address))
        {
            return;
        }

        _ = _host.ClearRewrittenHtile(probe.Address, probe.Size);
    }

    private bool TryDispatchIndirect(ResolvedDispatch record, IIndirectDispatchArguments? arguments, ComputeInputInfo input) =>
        arguments is not null
            ? _host.TryDispatchIndirect(arguments, GroupAxisOrder(input))
            : _host.TryDispatchIndirect(record.IndirectArgumentsAddress, GroupAxisOrder(input));

    private static int[] GroupAxisOrder(ComputeInputInfo input) =>
        Gen5SpirvTranslator.ComputeGroupAxisOrder(input.ThreadsX, input.ThreadsY, input.ThreadsZ, input.GroupIdX, input.GroupIdY, input.GroupIdZ);

    private static (uint X, uint Y, uint Z) PhysicalGroups(ComputeInputInfo input, ResolvedDispatch record)
    {
        var axisOrder = GroupAxisOrder(input);
        Span<uint> logical = [record.GroupsX, record.GroupsY, record.GroupsZ];
        Span<uint> physical = stackalloc uint[3];
        for (var axis = 0; axis < 3; axis++)
        {
            physical[axisOrder[axis]] = logical[axis];
        }

        return (physical[0], physical[1], physical[2]);
    }
}
