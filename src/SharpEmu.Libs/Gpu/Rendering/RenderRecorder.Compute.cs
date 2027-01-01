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
    private DispatchChain Chain => _dispatchChain ??= _host.DispatchChain ?? new();

    public void BeginRecording()
    {
        _dispatchChain?.BeginRecording();
        (_hullBatch, _hullSlotsInUse) = (0, false);
    }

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

        // A program whose LDS is in device memory binds slots for its groups and runs them in chunks of that many: a
        // dispatch that needs more chunks than one records runs nothing, decided before it reserves slots or anything of it
        // is consumed or runs (the executor rejects such a dispatch before it decodes it; RenderExecutor.NeedsTooManySpillChunks).
        var spill = default(((uint X, uint Y, uint Z) Groups, uint Slots));
        if (program.Bindings?.Find(ShaderCompiler.Resources.DescriptorBindingKind.LocalDataShareSpill) is not null &&
            LocalDataShareSpillGroups(record, input) is var spillGroups and (not 0, not 0, not 0))
        {
            var groupCount = ShaderCompiler.LocalDataShareSpill.GroupCount(spillGroups.X, spillGroups.Y, spillGroups.Z);
            var slots = ShaderCompiler.LocalDataShareSpill.Slots(groupCount, _host.LocalDataShareSpillCapacity);
            if (ShaderCompiler.LocalDataShareSpill.ChunkCount(spillGroups.X, spillGroups.Y, spillGroups.Z, slots) is var chunks &&
                chunks > ShaderCompiler.LocalDataShareSpill.MaxChunks)
            {
                WarnLocalDataShareSpill($"groups {spillGroups.X}x{spillGroups.Y}x{spillGroups.Z} need {chunks} chunks of {slots} slots, " +
                    $"past {ShaderCompiler.LocalDataShareSpill.MaxChunks}, and run nothing: shader=0x{record.ShaderAddress:X16}");
                _host.ResetBindings();
                return;
            }

            spill = (spillGroups, _host.ReserveLocalDataShareSpill(groupCount));
        }

        if (record.IndirectArgumentsAddress == 0)
        {
            bool consumed;
            using (VideoOut.RenderPhaseProfile.MeasureDetail(VideoOut.RenderPhaseProfile.Phase.DispatchConsume))
            {
                consumed = !record.DeviceCopy && !record.WritesFetchedArguments && TryConsume(record, program);
            }

            if (VideoOut.RenderPhaseProfile.Enabled)
            {
                var kinds = (record.MetadataClear is not null ? 1 : 0) | (record.ConstantFill is not null ? 2 : 0) | (record.BoundedFill is not null ? 4 : 0) |
                    (record.BoundedCopy is not null ? 8 : 0) | (record.ImageClear is not null ? 16 : 0);
                if (kinds != 0)
                {
                    Diagnostics.DispatchRunTally.NoteConsume(program.Hash, kinds, consumed);
                }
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
        var mirrors = record.DeviceCopy && record.BoundedCopy is { } mirrored &&
            _host.MirrorsDeviceCopy(mirrored.Destination, mirrored.Source, mirrored.Words * sizeof(uint));
        _host.EndRendering();
        var bounded = record.IndirectArgumentsAddress == 0 ? computeProgram.BoundedWrite : null;
        using var writeScope = new SharpEmu.Libs.Gpu.Images.FormattedWriteExact.DispatchScope(program.Hash, record.GroupsX, record.GroupsY, record.GroupsZ,
            bounded is not null, bounded?.Address ?? 0, bounded?.ByteCount ?? 0);
        using var denseWrite = record.IndirectArgumentsAddress == 0 && computeProgram.KnownWrite is { Dense: true } denseKnown
            ? SharpEmu.Libs.Gpu.Images.GuestImageCache.DenseWrite(denseKnown.Address, (ulong)denseKnown.ByteCount)
            : bounded is { Dense: true, ByteCount: not 0 }
                ? SharpEmu.Libs.Gpu.Images.GuestImageCache.DenseWrite(bounded.Address, bounded.ByteCount)
                : default;
        var verified = bounded is { ByteCount: not 0 } && SharpEmu.Libs.Gpu.Images.FormattedWriteExact.Verify;
        if (record.MaskedHtileClear is { } pendingHtile)
            _host.PrepareMaskedHtileDepthClear(pendingHtile.Address, pendingHtile.Size);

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
                        if (program.TranslationRejected || RunsNoGroup(record))
                        {
                            program.SpareCompile = true;
                            _host.ResetBindings();
                            return;
                        }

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

            var replayed = !verified && TryReplayDispatch(record, computeProgram, input, in pipeline);
            if (!replayed)
            {
                RecordPreparedDispatch(record, computeProgram, input, program, in pipeline, spill.Groups, spill.Slots);
            }
        }

        if (bounded is { Dense: true, ByteCount: not 0, Fill: { } fill } && SharpEmu.Libs.Gpu.Images.FormattedWriteExact.Has(SharpEmu.Libs.Gpu.Images.FormattedWriteExact.Features.ClearFilledImages))
        {
            _host.ClearImagesUnderFill(bounded.Address, bounded.ByteCount, fill);
        }

        if (record.BoundedCopy is { } wordCopy)
        {
            _host.NoteGpuWordCopy(wordCopy.Destination, wordCopy.Words * sizeof(uint));
            if (mirrors) _host.MirrorDeviceCopy(wordCopy.Destination, wordCopy.Source, wordCopy.Words * sizeof(uint));
        }

        if (record.MaskedHtileClear is { } htile)
            _host.NoteMaskedHtileDepthClear(htile.Address, htile.Size, htile.Depth, htile.Stencil);

        _host.ResetBindings();
    }

    private bool RunsNoGroup(ResolvedDispatch record)
    {
        Span<uint> counts = stackalloc uint[3];
        var bytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes(counts);
        if (record.FetchedArguments is { } fetched) fetched.AsSpan(0, bytes.Length).CopyTo(bytes);
        else if (record.IndirectArgumentsAddress == 0 || !_host.TryReadBehindGpuWork(record.IndirectArgumentsAddress, bytes)) return false;
        return counts.Contains(0u);
    }

    private void RecordPreparedDispatch(ResolvedDispatch record, ComputeProgram computeProgram, ComputeInputInfo input, ShaderProgramInfo program,
        in PipelineHandle pipeline, (uint X, uint Y, uint Z) spillGroups, uint spillSlots)
    {
        _dispatchReplayValid = false;
        _host.TraceComputeInputs(input.Stage, record.IndirectArgumentsAddress, record.GroupsX, record.GroupsY, record.GroupsZ);
        {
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

            var chain = Chain;
            chain.NoteGuestSyncs(record.GuestSyncs);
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
            var stage = input.Stage;
            if (chain.NeedsHazardBarrier(record, in stage, _host.DeferredBarrierPromotions, argumentsGuarded: guardedDispatch.Handle != 0 || threadDispatch is not null))
            {
                _host.ShaderWriteHazardBarrier();
            }

            var verification = SharpEmu.Libs.Gpu.Images.FormattedWriteExact.Verify && record.IndirectArgumentsAddress == 0 && computeProgram.BoundedWrite is { ByteCount: not 0 } bounded ? bounded : null;
            if (verification is not null)
            {
                _host.BeginBoundedWriteVerification(program.Hash, verification.Address, verification.ByteCount, verification.Dense, verification.Fill);
            }

            _host.BeginCheckedDispatch();
            _host.BindPipeline(PipelineBindPoint.Compute, in pipeline);
            if (threadDispatch is not null)
            {
                threadDispatch.Dispatch();
            }
            else if (record.InWaveOrder && RunsGroupByGroup(record))
            {
                DispatchInWaveOrder(input, record);
            }
            else if (spillSlots != 0)
            {
                DispatchLocalDataShareSpill(spillGroups, spillSlots);
            }
            else if (guardedDispatch.Handle != 0)
            {
                _host.DispatchIndirect(guardedDispatch);
            }
            else
            {
                var (groupsX, groupsY, groupsZ) = DeviceGroups(input, record);
                _host.Dispatch(groupsX, groupsY, groupsZ);
            }

            _host.EndCheckedDispatch();
            chain.Commit(_host.TryDeferShaderAccessBarrier(), _host.DeferredBarrierPromotions);
            if (verification is not null)
            {
                _host.EndBoundedWriteVerification();
            }

            _host.EndComputeImageSnapshot(imageSnapshot, bindings);
            NoteContents(record, computeProgram);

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

        var chain = Chain;
        if (chain.NeedsHazardBarrier(record, in stage, _host.DeferredBarrierPromotions))
        {
            _host.ShaderWriteHazardBarrier();
        }

        _host.BeginCheckedDispatch();
        _host.BindPipeline(PipelineBindPoint.Compute, in pipeline);
        var (groupsX, groupsY, groupsZ) = DeviceGroups(input, record);
        _host.Dispatch(groupsX, groupsY, groupsZ);
        _host.EndCheckedDispatch();
        chain.Commit(_host.TryDeferShaderAccessBarrier(), _host.DeferredBarrierPromotions);
        NoteContents(record, computeProgram);

        _dispatchReplayStage = stage;
        _dispatchReplaySequence = sequence;
        _dispatchReplayValid = true;
        _host.SealDispatchReplay();
        _dispatchReplays.Increment();
        return true;
    }

    // What the dispatch leaves in memory, where its decode knows it.
    private void NoteContents(ResolvedDispatch record, ComputeProgram program)
    {
        if (record.IndirectArgumentsAddress != 0) return;
        if (program.KnownWrite is { } known)
        {
            _host.NoteKnownGpuContents(known.Address, known.Words);
            if (known.Dense && known.Words.IndexOfAnyExcept(known.Words[0]) < 0) _host.NoteGpuFill(known.Address, (ulong)known.ByteCount, known.Words[0]);
        }

        var (x, y, z) = PhysicalGroups(program.Input, record);
        if ((record.ConstantFill ?? record.BoundedFill) is { } fill && !ShaderCompiler.LocalDataShareSpill.ExceedsDevice(x, y, z, _host.MaxComputeWorkGroupCount))
            _host.NoteGpuFill(fill.Address, fill.Size, fill.Value);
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
        if (record.MetadataClear is { } probes &&
            TryClearMetadata(record, probes, program))
        {
            return true;
        }

        // AGC clears a depth surface's HTile with a masked fill that zeroes every tile's ZMask in place (Ghost of Yotei's
        // shadow maps, cs 0xB25B01FF1361E795; RenderExecutor.DecodeHtileDepthClear). The kernel still runs, and the host
        // records the clear for the next bind of the depth target when the buffer covers a registered HTile.
        if (record.HtileDepthClear is { } htile)
        {
            _ = _host.ClearRewrittenHtile(htile.Address, htile.Size);
        }

        if (record.ConstantFill is { } fill)
        {
            var consumed = _host.TryClearImageFromBuffer(fill.Address, fill.Size, fill.Value) ||
                           (program.Frontend is null
                               ? _host.TryAbsorbDccFill(fill.Address, fill.Size, fill.Value)
                               : _host.TryFillDccMetadata(fill.Address, fill.Size, fill.Value));
            if (consumed && record.Program.BoundedWrite is not null)
            {
                SharpEmu.Libs.Gpu.Images.FormattedWriteExact.NoteFillConsumed();
            }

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

    // The word the dispatch fills the buffer at the address with, and the bytes it fills, where its decode knows them.
    private static (uint? Word, ulong Size) FillAt(ResolvedDispatch record, ulong address)
    {
        if (record.Program.Input.Stage.Program?.Frontend is not null) return (null, 0);
        if (record.ConstantFill is { } constant && constant.Address == address) return (constant.Value, constant.Size);
        if (record.BoundedFill is { } bounded && bounded.Address == address) return (bounded.Value, bounded.Size);
        if (record.ImageClear is { } clear && clear.Descriptor.Address == address) return (clear.PackedClear, clear.Size);
        return (null, 0);
    }

    private bool TryClearMetadata(ResolvedDispatch record, MetadataBufferProbe[] probes, ShaderProgramInfo program)
    {
        var readsOnlyGuardStores = program.Frontend is not null && program.StoresUniformValues;
        foreach (var probe in probes)
        {
            if (_host.IsMetadata(probe.Address) && (!probe.Written || (probe.Read && !readsOnlyGuardStores)))
            {
                return false;
            }
        }

        if (record.MetadataClearHasExclusiveOr)
        {
            return false;
        }

        // Every buffer it writes has to be metadata: a store anywhere else is not a clear. A clear stores one value, over a
        // buffer of any size. Other values in a smaller or a larger buffer are the guest's own, where the metadata of an older
        // surface lay.
        foreach (var probe in probes)
        {
            if (!probe.Written) continue;
            var (word, size) = FillAt(record, probe.Address);
            var storesOneValue = program.StoresUniformValues || word is not null;
            if (!(storesOneValue ? _host.IsMetadata(probe.Address) || (word is not null && _host.IsHtileSlice(probe.Address, size)) : _host.IsWholeMetadata(probe.Address, probe.Size)))
            {
                return false;
            }
        }

        foreach (var probe in probes)
        {
            var (word, size) = FillAt(record, probe.Address);
            if (probe.Written && _host.ClearMetadata(probe.Address, word, size))
            {
                return true;
            }
        }

        return false;
    }

    // The physical groups of a dispatch whose program keeps its LDS in device memory. The executor gives such a dispatch
    // its group counts on the CPU (RenderExecutor.Dispatch reads GPU-written ones), so the host can bind a slot for each
    // group it runs at once.
    private (uint X, uint Y, uint Z) LocalDataShareSpillGroups(ResolvedDispatch record, ComputeInputInfo input)
    {
        if (record.IndirectArgumentsAddress != 0 || record.GpuThreadCounts)
        {
            throw _host.Fatal($"A dispatch whose LDS is in device memory has GPU-counted groups: shader=0x{record.ShaderAddress:X16}.");
        }

        return DeviceGroups(input, record);
    }

    // The physical groups a direct dispatch records. Group counts past the device's never get here (the executor runs
    // nothing for them, RenderExecutor.ExceedsDeviceGroups); groups converted from thread counts are clamped to the
    // device's group count on each axis, as the GPU thread count conversion clamps them (LocalDataShareSpill.ClampGroups,
    // SpirvDispatchThreads).
    private (uint X, uint Y, uint Z) DeviceGroups(ComputeInputInfo input, ResolvedDispatch record)
    {
        var (groupsX, groupsY, groupsZ) = PhysicalGroups(input, record);
        var groups = ShaderCompiler.LocalDataShareSpill.ClampGroups(groupsX, groupsY, groupsZ, _host.MaxComputeWorkGroupCount);
        if (groups != (groupsX, groupsY, groupsZ))
        {
            RenderExecutor.WarnDispatchLimit(
                $"Thread groups {groupsX}x{groupsY}x{groupsZ} are clamped to the device's group count, {groups.X}x{groups.Y}x{groups.Z}: shader=0x{record.ShaderAddress:X16}");
        }

        return groups;
    }

    // At most `slots` groups at once (LocalDataShareSpill.Chunks), every chunk of the dispatch (RecordDispatch checked their
    // count): the chunks after the first wait for the one before.
    private void DispatchLocalDataShareSpill((uint X, uint Y, uint Z) groups, uint slots)
    {
        var afterPrevious = false;
        foreach (var chunk in ShaderCompiler.LocalDataShareSpill.Chunks(groups.X, groups.Y, groups.Z, slots))
        {
            if (!afterPrevious && chunk == new ShaderCompiler.LocalDataShareSpill.Chunk(0, 0, 0, groups.X, groups.Y, groups.Z))
            {
                _host.Dispatch(groups.X, groups.Y, groups.Z);
                return;
            }

            _host.DispatchChunk(chunk, afterPrevious);
            afterPrevious = true;
        }

        _host.CompletePendingImageRows();
    }

    // Each group then costs a dispatch and a barrier, about two microseconds of the recording thread. A dispatch with more of them
    // runs whole, and its waves take their ranges in the order they arrive.
    private const ulong MaximumOrderedGroups = 128;

    private static bool RunsGroupByGroup(ResolvedDispatch record)
    {
        var groups = ShaderCompiler.LocalDataShareSpill.GroupCount(record.GroupsX, record.GroupsY, record.GroupsZ);
        if (groups <= MaximumOrderedGroups) return groups > 1;
        RenderExecutor.WarnDispatchLimit($"{groups} groups are too many to run in launch order: shader=0x{record.ShaderAddress:X16}");
        return false;
    }

    // The guest launches the groups over X first, then Y, then Z. Each group waits for the one before, so the waves reach
    // the ordered counter in that order.
    private void DispatchInWaveOrder(ComputeInputInfo input, ResolvedDispatch record)
    {
        for (var z = 0u; z < record.GroupsZ; z++)
            for (var y = 0u; y < record.GroupsY; y++)
                for (var x = 0u; x < record.GroupsX; x++)
                {
                    var group = PhysicalGroups(input, x, y, z);
                    _host.DispatchChunk(new(group.X, group.Y, group.Z, 1, 1, 1), afterPrevious: (x | y | z) != 0);
                }

        _host.CompletePendingImageRows();
    }

    private static int _localDataShareSpillWarnings;

    internal static void WarnLocalDataShareSpill(string message)
    {
        if (Interlocked.Increment(ref _localDataShareSpillWarnings) <= 8)
        {
            Console.Error.WriteLine($"[GPU][WARN][LDS_SPILL] A dispatch whose LDS is in device memory: {message}.");
        }
    }

    private static int[] GroupAxisOrder(ComputeInputInfo input) =>
        Gen5SpirvTranslator.ComputeGroupAxisOrder(input.ThreadsX, input.ThreadsY, input.ThreadsZ, input.GroupIdX, input.GroupIdY, input.GroupIdZ);

    private static (uint X, uint Y, uint Z) PhysicalGroups(ComputeInputInfo input, ResolvedDispatch record) =>
        PhysicalGroups(input, record.GroupsX, record.GroupsY, record.GroupsZ);

    internal static (uint X, uint Y, uint Z) PhysicalGroups(ComputeInputInfo input, uint groupsX, uint groupsY, uint groupsZ)
    {
        var axisOrder = GroupAxisOrder(input);
        Span<uint> logical = [groupsX, groupsY, groupsZ];
        Span<uint> physical = stackalloc uint[3];
        for (var axis = 0; axis < 3; axis++)
        {
            physical[axisOrder[axis]] = logical[axis];
        }

        return (physical[0], physical[1], physical[2]);
    }
}
