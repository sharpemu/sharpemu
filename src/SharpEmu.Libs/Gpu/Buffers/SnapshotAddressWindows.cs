// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.CompilerServices;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Resources;

namespace SharpEmu.Libs.Gpu.Buffers;

// Cache only the expression and the locations of its inputs in the compiled layout.
// A dispatch supplies the words it will push/upload, including any CP DMA updates.
internal static class SnapshotAddressWindows
{
    private const int MaxSteps = 32;
    private const int MaxSettledSteps = 4 * MaxSteps;
    internal readonly record struct Step(ScalarValueKind Kind, ulong Word, ScalarOperation Operation, int Arity);
    private sealed record Access(Step[] Steps, long Displacement, uint Width);
    internal sealed record AddressBase(Step[] Low, Step[] High);
    private static readonly ConditionalWeakTable<ShaderProgramInfo, Access[]?[]> Cache = new();
    private static readonly ConditionalWeakTable<ShaderProgramInfo, AddressBase?[]> Bases = new();

    // The old planner can construct a handle by reading guest memory on the CPU. If the GPU
    // rereads that pointer it could still land inside the old wide window but outside ours.
    // Verify the actual frozen shader inputs even for siblings that keep their wide window.
    internal static bool MatchesBase(ShaderProgramInfo program, DeviceAddressRange range, ReadOnlySpan<uint> data, ReadOnlySpan<uint> table) =>
        TryGetBase(program, range, data, table, out var start, out var size) && (range.Base, range.Size) == (start, size);

    // The range from the pointer that the program was handed.
    internal static bool TryGetBase(ShaderProgramInfo program, DeviceAddressRange range, ReadOnlySpan<uint> data, ReadOnlySpan<uint> table,
        out ulong start, out ulong size)
    {
        start = size = 0;
        if (!range.Planned || range.Written || program.Plan is not { } plan || range.Handle >= plan.DeviceAddressRanges.Count ||
            Bases.GetValue(program, BuildBases)[range.Handle] is not { } source) return false;
        Span<ulong> stack = stackalloc ulong[MaxSteps];
        if (!Evaluate(source.Low, stack, data, table, out var low) || !Evaluate(source.High, stack, data, table, out var high)) return false;
        var handle = plan.DeviceAddressRanges[(int)range.Handle];
        // Reproduce EvaluateRange's 48-bit pointer, signed displacement and scalar alignment
        // without incrementing its materialization counters a second time.
        var first = handle.Bounded ? handle.FirstByte : Math.Min(handle.FirstByte, 0);
        start = unchecked((low | ((ulong)high << 32)) + (ulong)first) & 0xFFFF_FFFF_FFFFul;
        var pad = handle.AlignScalarReads ? start & 3ul : 0;
        start -= pad;
        size = (handle.Bounded ? handle.Extent : DeviceAddressRangePlanner.MaxRangeBytes) + pad;
        return true;
    }

    private static AddressBase?[] BuildBases(ShaderProgramInfo program)
    {
        var plan = program.Plan!;
        var result = new AddressBase?[plan.DeviceAddressRanges.Count];
        if (program.Stage is not (ShaderStageKind.Compute or ShaderStageKind.Pixel) ||
            program.TessellationFactorBuffer >= 0 || program.CallRecordCallees.Count != 0 ||
            program.Bindings is null || !FiniteAddressWindows.KnowsRegisters(plan)) return result;
        var usable = FiniteAddressWindows.CanUseGraph(plan);
        // The lanes that the mask left out can hold an older pointer in their vector registers.
        var masked = usable ? [] : plan.Graph.Program.Instructions.Where(static i => i.Control is Gen5GlobalMemoryControl { ScalarAddress: >= 106 })
            .Select(static i => i.Pc).ToHashSet();
        foreach (var range in plan.DeviceAddressRanges)
        {
            var low = new List<Step>();
            var high = new List<Step>();
            if (range.Plannable && !range.MemoryIndices.Any(index => masked.Contains(plan.Memory[index].Pc)) &&
                (HandedWord(range.BaseLow) ?? (usable ? range.BaseLow : null)) is { } baseLow &&
                (HandedWord(range.BaseHigh) ?? (usable ? range.BaseHigh : null)) is { } baseHigh &&
                Compile(program, baseLow, low, 0) && Compile(program, baseHigh, high, 0))
                result[range.Handle] = new(low.ToArray(), high.ToArray());
        }
        return result;
    }

    // The plan's uncounted buffers whose start follows from the words handed to the program.
    internal static AddressBase[] FindUncountedBuffers(ShaderProgramInfo program)
    {
        if (program is not { Plan.UncountedBuffers: { Count: not 0 } buffers, Bindings: not null }) return [];
        var found = new List<AddressBase>();
        foreach (var (baseLow, baseHigh) in buffers)
        {
            List<Step> low = [], high = [];
            if (Compile(program, baseLow, low, 0, settles: true) && Compile(program, baseHigh, high, 0, settles: true) &&
                !found.Exists(other => other.Low.SequenceEqual(low) && other.High.SequenceEqual(high)))
                found.Add(new([.. low], [.. high]));
        }

        return [.. found];
    }

    internal static bool TryGetStart(AddressBase buffer, ReadOnlySpan<uint> data, ReadOnlySpan<uint> table, out ulong start)
    {
        Span<ulong> stack = stackalloc ulong[MaxSettledSteps];
        start = 0;
        if (!Evaluate(buffer.Low, stack, data, table, out var low) || !Evaluate(buffer.High, stack, data, table, out var high)) return false;
        start = low | ((ulong)(high & 0xFFFF) << 32);
        return true;
    }

    // The word handed to the program that the value is on every path, or null. In a scalar register the mask has no part in it.
    private static ScalarValue? HandedWord(ScalarValue value)
    {
        ScalarValue? word = null;
        var seen = new HashSet<ScalarValue>();
        var open = new Stack<ScalarValue>([value]);
        while (open.TryPop(out var next))
        {
            if (!seen.Add(next)) continue;
            if (next.Kind == ScalarValueKind.Phi)
                foreach (var operand in next.Operands) open.Push(operand);
            else if (next.Kind is ScalarValueKind.UserData or ScalarValueKind.ResourceTableWord &&
                (word is null || (word.Kind, word.Payload) == (next.Kind, next.Payload))) word = next;
            else return null;
        }

        return word;
    }

    internal static bool TryAppend(ShaderProgramInfo program, uint handle, ulong address,
        ReadOnlySpan<uint> shaderData, ReadOnlySpan<uint> table, List<(ulong Start, ulong End)> windows)
    {
        if (program.Plan is not { DeviceAddressReadsWindowed: true } plan ||
            handle >= plan.DeviceAddressRanges.Count || program.Stage != ShaderStageKind.Compute ||
            program.TessellationFactorBuffer >= 0 || program.CallRecordCallees.Count != 0 ||
            program.DeviceAddressWindowBytes != plan.DeviceAddressWindowBytes ||
            address > ulong.MaxValue - plan.DeviceAddressWindowBytes ||
            Cache.GetValue(program, Build)[handle] is not { } accesses) return false;

        var start = windows.Count;
        Span<ulong> stack = stackalloc ulong[MaxSteps];
        foreach (var access in accesses)
        {
            if (!Evaluate(access.Steps, stack, shaderData, table, out var offset)) break;
            // Same scalar dword rounding margins and window origin as the static proof.
            var first = Math.Max(0, access.Displacement + offset - 3);
            var end = access.Displacement + offset + access.Width + 3;
            if (end <= first || (ulong)end > plan.DeviceAddressWindowBytes) break;
            windows.Add((address + (ulong)first, address + (ulong)end));
        }
        if (windows.Count - start == accesses.Length) return true;
        windows.RemoveRange(start, windows.Count - start);
        return false;
    }

    private static Access[]?[] Build(ShaderProgramInfo program)
    {
        var plan = program.Plan!;
        var result = new Access[]?[plan.DeviceAddressRanges.Count];
        if (program.Bindings is null || !FiniteAddressWindows.CanUseGraph(plan)) return result;
        var steadyExec = FiniteAddressWindows.HasSteadyExec(plan);
        foreach (var range in plan.DeviceAddressRanges)
        {
            if (range.Written || range.Bounded || !range.Plannable || range.MemoryIndices.Count is 0 or > 32) continue;
            var accesses = new List<Access>();
            foreach (var index in range.MemoryIndices)
            {
                var memory = plan.Memory[index];
                var value = FiniteAddressWindows.OffsetOf(plan, range, index, steadyExec);
                var steps = new List<Step>();
                if (memory.Access != MemoryAccess.Read || value is null || !Compile(program, value, steps, 0)) break;
                var displacement = (long)unchecked((int)memory.Offset) - Math.Min(0, range.FirstByte);
                var width = Math.Max((memory.DataBits + 7) / 8, 1u) * Math.Max(memory.DataDwords, 1u);
                accesses.Add(new(steps.ToArray(), displacement, width));
            }
            if (accesses.Count == range.MemoryIndices.Count) result[range.Handle] = accesses.ToArray();
        }
        return result;
    }

    // settles: the value as a lane that runs has it, so what a loop keeps and what comes from the first lane compile, too. active: the mask of
    // that first lane.
    private static bool Compile(ShaderProgramInfo program, ScalarValue value, List<Step> steps, int depth, bool settles = false, ScalarValue? active = null)
    {
        var maxSteps = settles ? MaxSettledSteps : MaxSteps;
        if (depth > (settles ? 24 : 12) || steps.Count == maxSteps || (value.Type != ScalarValueType.U32 && !settles)) return false;
        // An address word may be extracted from a computation on a 64-bit constant.
        var word = value.Payload;
        var plan = program.Plan!;
        var layout = program.Bindings!;
        switch (value.Kind)
        {
            case ScalarValueKind.Constant:
                break;
            // S_GETPC uses the current stage address. Linked functions have separate call targets.
            case ScalarValueKind.ShaderBase when settles && layout.UsesShaderBase && !Gen5ShaderCallLinker.IsLinked(plan.Graph.Program):
                word = layout.ShaderBaseDword;
                break;
            case ScalarValueKind.UserData:
                // Workgroup IDs and sizes are installed by the GPU after the packed user SGPRs.
                var reg = value.UserDataRegister;
                var system = program.ComputeSystemRegisters;
                if (reg >= 102 || reg < program.UserDataBase || reg - program.UserDataBase >= program.UserDataCount ||
                    reg == system?.WorkGroupXRegister || reg == system?.WorkGroupYRegister ||
                    reg == system?.WorkGroupZRegister || reg == system?.ThreadGroupSizeRegister) return false;
                var index = 0;
                while (index < layout.UserDataRegisters.Count && layout.UserDataRegisters[index] != reg) index++;
                if (index == layout.UserDataRegisters.Count) return false;
                word = (uint)index;
                break;
            case ScalarValueKind.ResourceTableWord:
                if (!layout.UsesFlattenedTable || word >= (ulong)plan.TableReads.Count) return false;
                var memory = plan.TableReads[(int)word].Value.MemoryIndex;
                if ((uint)memory >= plan.Memory.Count || !plan.Memory[memory].PlanningOnly ||
                    !plan.FlattenedSlotByMemoryIndex.TryGetValue(memory, out var slot) || slot != word) return false;
                break;
            case ScalarValueKind.Phi when settles:
                return plan.Graph.ResolveInvariantPhi(value) is { } settled && Compile(program, settled, steps, depth + 1, settles, active);
            case ScalarValueKind.FirstLane when settles:
                return Compile(program, value.Operands[0], steps, depth + 1, settles, value.Operands[1]);
            case ScalarValueKind.Select when settles && ReferenceEquals(value.Operands[0], active):
                return Compile(program, value.Operands[1], steps, depth + 1, settles, active);
            case ScalarValueKind.Select or ScalarValueKind.Operation when settles:
                if (value.Kind == ScalarValueKind.Operation && !RuntimeValueValidator.IsUniformOperation(value.Operation)) return false;
                foreach (var operand in value.Operands)
                    if (!Compile(program, operand, steps, depth + 1, settles, active)) return false;
                if (steps.Count == maxSteps) return false;
                break;
            case ScalarValueKind.Operation:
                if (value.Operation is not (ScalarOperation.IAdd32 or ScalarOperation.ISub32 or ScalarOperation.IMul32 or
                    ScalarOperation.UMin32 or ScalarOperation.UMax32 or ScalarOperation.SMin32 or ScalarOperation.SMax32 or
                    ScalarOperation.And32 or ScalarOperation.Or32 or ScalarOperation.Xor32 or ScalarOperation.Not32 or
                    ScalarOperation.ShiftLeft32 or ScalarOperation.ShiftRightLogical32 or ScalarOperation.ShiftRightArithmetic32 or
                    ScalarOperation.BitCount32 or ScalarOperation.FindLowestBit32 or ScalarOperation.FindHighestBit32) ||
                    value.Operands.Length is < 1 or > 2) return false;
                foreach (var operand in value.Operands)
                    if (!Compile(program, operand, steps, depth + 1)) return false;
                if (steps.Count == MaxSteps) return false;
                break;
            default:
                return false;
        }
        steps.Add(new(value.Kind, word, value.Operation, value.Operands.Length));
        return true;
    }

    private static bool Evaluate(Step[] steps, Span<ulong> stack, ReadOnlySpan<uint> data, ReadOnlySpan<uint> table, out uint offset)
    {
        var top = 0;
        offset = 0;
        foreach (var step in steps)
        {
            switch (step.Kind)
            {
                case ScalarValueKind.Constant: stack[top++] = step.Word; break;
                case ScalarValueKind.UserData when step.Word < (ulong)data.Length: stack[top++] = data[(int)step.Word]; break;
                case ScalarValueKind.ResourceTableWord when step.Word < (ulong)table.Length: stack[top++] = table[(int)step.Word]; break;
                case ScalarValueKind.Operation:
                    top -= step.Arity;
                    if (!ScalarOperationSemantics.TryEvaluate(step.Operation, stack.Slice(top, step.Arity), out var result)) return false;
                    stack[top++] = result;
                    break;
                case ScalarValueKind.Select:
                    top -= 2;
                    stack[top - 1] = stack[top - 1] != 0 ? stack[top] : stack[top + 1];
                    break;
                case ScalarValueKind.ShaderBase when step.Word + 1 < (ulong)data.Length:
                    stack[top++] = data[(int)step.Word] | ((ulong)data[(int)step.Word + 1] << 32);
                    break;
                default: return false;
            }
        }
        offset = (uint)stack[0];
        return true;
    }
}
