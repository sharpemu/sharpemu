// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Direct;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.GpuCommands.Registers;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.ShaderCompiler.Resources;

namespace SharpEmu.Libs.Gpu.Pipelines;

internal sealed partial class ShaderPipelineCache
{
    // Only the command thread evaluates a direct table. The output belongs to it until the
    // materializer has copied the live inputs into the dispatch's immutable snapshot.
    private MaterializationProgram.Output? _dispatchOutput;
    // As many as a table can name: guarded groups keep their origins behind its registers.
    private ulong[]? _dispatchRegisters;

    internal static bool NeedsIdentityCheck(KeptComputeProgram kept) =>
        kept.RecheckDue || (kept.Rebinds + 1) % IdentityRecheckPeriod == 0;

    internal ComputeProgram? TryDirectDispatch(ICommandStreamHost host, KeptComputeProgram kept,
        ComputeStageRegisters compute, uint x, uint y, uint z, bool indirect) =>
        ResolveDirectDispatch(host, kept, compute, x, y, z, indirect) is { } program
            ? WithPrediction(program, null, kept.Stores, kept.Source, kept.SystemRegisters, compute, x, y, z, indirect) : null;

    private unsafe ComputeProgram? ResolveDirectDispatch(ICommandStreamHost host, KeptComputeProgram kept,
        ComputeStageRegisters compute, uint x, uint y, uint z, bool indirect)
    {
        if (kept.Kernel is not null) return null;
        var entry = kept.Entry!.Serving;
        var plan = entry.Plan;
        if (plan.Info.WritesDeviceAddresses && plan.WrittenRangeCount == 0) return null;
        if (!ReferenceEquals(kept.DirectPlan, plan))
        {
            kept.DirectPlan = plan;
            try
            {
                kept.Table = DirectTable.Create(plan, out _);
            }
            catch (OverflowException)
            {
                kept.Table = null;
            }
        }

        if (kept.Table is not { } table) return null;
        var output = _dispatchOutput ??= new MaterializationProgram.Output();
        if (output.Words.Length < table.WordCount) output.Words = new uint[table.WordCount];
        _dispatchRegisters ??= new ulong[ushort.MaxValue + 1];
        var scalars = compute.UserScalars.ValueSpan(compute.UserScalarCount);
        fixed (uint* words = output.Words)
        fixed (ulong* registers = _dispatchRegisters)
        {
            if (!host.TryEvaluateDirect(table, scalars, kept.Source!.Address, words, registers)) return null;
        }

        output.Offsets = table.SourceOffsets;
        output.TableLength = plan.FlattenedTableReservedCount;
        if (output.Table.Length < output.TableLength) output.Table = new uint[output.TableLength];
        output.Words.AsSpan(table.DescriptorWords, table.TableWords).CopyTo(output.Table);
        output.RangeCount = table.RangeCount;
        if (output.Ranges.Length < table.RangeCount) output.Ranges = new DeviceAddressRange[table.RangeCount];
        for (var index = 0; index < table.RangeCount; index++)
        {
            var offset = table.RangeOffset + index * 2;
            var range = plan.DeviceAddressRanges[index];
            output.Ranges[index] = DeviceAddressRangePlanner.EvaluateRange(range, range.Plannable,
                output.Words[offset], output.Words[offset + 1]);
        }

        if (!ResourceMaterializer.FinishOutput(plan, output)) return null;
        if (kept.Program is { } previous && kept.DimensionX == x && kept.DimensionY == y && kept.DimensionZ == z &&
            previous.Input.Stage.Program is { } info && ReferenceEquals(info.Plan, plan) && (indirect || !ShaderProgramCache.MayFill(info)) &&
            SameUserScalars(kept.Registers!.UserScalars, compute.UserScalars, compute.UserScalarCount) &&
            ResourceMaterializer.SameAsOutput(plan, previous.Input.Stage.Resources, output))
        {
            if (!ReferenceEquals(entry.Plan, plan)) return null;
            kept.Rebinds++;
            return previous;
        }

        var source = kept.Source.UserData.AsSpan().SequenceEqual(scalars) ? kept.Source : RebindSource(kept.Source, compute);
        var options = ComputeOptions(source, kept.SystemRegisters, kept.GpuThreadCounts, compute, kept.DispatchInitiator, x, y, z);
        var program = _programs.DirectProgram(entry, plan, source, options, ComputePushDataCursor(options.ComputeInfo!), output, indirect);
        if (program is null) return null;
        kept.Rebinds++;
        kept.Source = source;
        KeepComputeProgram(kept, program, compute, x, y, z);
        return program;
    }
}

internal sealed partial class ShaderProgramCache
{
    internal ComputeProgram? DirectProgram(ProgramSourceEntry entry, ShaderResourcePlan plan, ShaderSource source, StageCompileOptions options,
        uint cursor, MaterializationProgram.Output output, bool indirect)
    {
        ResourceSnapshot snapshot = null!;
        ResourceSpecialization specialization = null!;
        if (!ResourceMaterializer.MaterializeFromOutput(plan, InputsFor(plan, source, options), output, ref snapshot, ref specialization, out _))
            return null;

        var permutation = CurrentPermutation(entry, plan, specialization, cursor);
        if (permutation is null || (entry.ServedByHostWords && !permutation.PipelineReady) || !ReferenceEquals(entry.Plan, plan)) return null;
        var program = permutation.Program;
        if (!indirect && MayFill(program)) return null;

        var input = options.ComputeInfo!;
        input.Stage = CreateStageResources(program, snapshot, source, options, [], [], null, null);
        return new ComputeProgram { Program = permutation.Handle, Input = input };
    }

    internal static bool MayFill(ShaderProgramInfo program) =>
        program.ConstantFill is not null || program.BoundedFill is not null || program.HtileMaskShader is not null ||
        program.BoundedCopy is not null || program.HtileMaskedFill is not null;
}
