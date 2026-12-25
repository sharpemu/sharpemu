// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Numerics;

namespace SharpEmu.ShaderCompiler.Ir;

// The values M0 can hold at each V_MOVREL* instruction, when they follow from
// straight-line scalar code (bit-field extracts, masks, shifts, adds and multiplies by
// constants), or from V_READFIRSTLANE of a vector register that such code wrote in every
// lane the read sees (the waterfall loops compilers emit for a per-lane index). A backend that knows the
// few registers a relative move can reach selects among them with constant register
// numbers; a register file indexed at run time keeps the whole file out of hardware
// registers.
public static class Gen5MoveRelativeOffsets
{
    private const uint M0Register = 124;
    private const uint VectorRegisterCount = 512;
    private const int MaxValues = 64;
    private const int MaxDepth = 8;
    private const int MaxScanSteps = 4096;

    // The program, the branches into each target pc, whether a vector write at a pc reached every lane active at a
    // later pc (null: no vector register is resolved), and the relative move that uses the values.
    private sealed record Flow(
        IReadOnlyList<Gen5ShaderInstruction> Instructions,
        Dictionary<uint, int> Targets,
        Dictionary<uint, List<int>> Branches,
        Func<uint, uint, bool>? WriteCoversRead,
        uint MovePc = 0)
    {
        // The loops (head index, register) being checked; see IsLoopKeeping.
        public readonly HashSet<(int Head, uint Register)> Assumed = [];

        // The relative moves already analyzed in program order: their M0 values, or null when unbounded.
        public readonly Dictionary<int, uint[]?> Analyzed = [];
    }

    // Maps the pc of every resolved relative move to its sorted M0 values; a move that
    // is missing from the map could not be bounded. writeCoversRead(write pc, read pc) tells
    // whether every lane active at the read was active at the write, so a vector write set
    // the register in each lane the read sees; without it, V_READFIRSTLANE stays unresolved.
    public static IReadOnlyDictionary<uint, uint[]> Analyze(Gen5ShaderProgram program, Func<uint, uint, bool>? writeCoversRead = null)
    {
        var result = new Dictionary<uint, uint[]>();
        var instructions = program.Instructions;
        var hasRelativeMove = false;
        foreach (var instruction in instructions)
        {
            if (IsBoundedRelativeMove(instruction.Opcode))
            {
                hasRelativeMove = true;
            }

            // A computed jump can land anywhere; no straight-line reasoning holds.
            if (instruction.Opcode is "SSetpcB64" or "SSwappcB64" or "SRfeB64")
            {
                return result;
            }
        }

        if (!hasRelativeMove)
        {
            return result;
        }

        // Branch target pc -> index of the single branch reaching it, or -1 when several
        // branches do.
        var targets = new Dictionary<uint, int>();
        var branches = new Dictionary<uint, List<int>>();
        for (var index = 0; index < instructions.Count; index++)
        {
            if (Gen5IrBranchResolver.Instance.TryGetBranchTarget(instructions[index], out var target))
            {
                targets[target] = targets.ContainsKey(target) ? -1 : index;
                if (!branches.TryGetValue(target, out var sources))
                {
                    branches[target] = sources = [];
                }

                sources.Add(index);
            }
        }

        var flow = new Flow(instructions, targets, branches, writeCoversRead);

        for (var index = 0; index < instructions.Count; index++)
        {
            if (!IsBoundedRelativeMove(instructions[index].Opcode))
            {
                continue;
            }

            var values = new HashSet<uint>();
            var bounded = TryResolveRegister(flow with { MovePc = instructions[index].Pc }, index, M0Register, 0, values);
            flow.Analyzed[index] = bounded ? [.. values] : null;
            if (bounded)
            {
                var sorted = values.ToArray();
                Array.Sort(sorted);
                result[instructions[index].Pc] = sorted;
            }
        }

        return result;
    }

    private static bool IsBoundedRelativeMove(string opcode) =>
        opcode is "VMovrelsB32" or "VMovreldB32" or "VMovrelsdB32" or "VMovrelsd2B32";

    // The values the scalar register holds when the instruction at index executes.
    private static bool TryResolveRegister(
        Flow flow,
        int index,
        uint register,
        int depth,
        HashSet<uint> values)
    {
        if (depth > MaxDepth)
        {
            return false;
        }

        var instructions = flow.Instructions;
        var targets = flow.Targets;
        var steps = 0;
        for (var at = index - 1; at >= 0; at--)
        {
            if (++steps > MaxScanSteps)
            {
                return false;
            }

            // A join: follow its one predecessor, or give up when two paths meet.
            if (targets.TryGetValue(instructions[at + 1].Pc, out var branch))
            {
                var fallsThrough = !Gen5IrBranchResolver.IsUnconditionalBranch(instructions[at]) &&
                    !Gen5IrBranchResolver.IsTerminator(instructions[at]);
                if (branch < 0 || fallsThrough)
                {
                    return false;
                }

                at = branch;
                continue;
            }

            var instruction = instructions[at];
            if (!Writes(instruction, register, out var exact))
            {
                continue;
            }

            return exact && TryEvaluate(flow, at, instruction, depth, values);
        }

        return false;
    }

    // exact: the instruction's only effect on the register is its listed destination.
    private static bool Writes(Gen5ShaderInstruction instruction, uint register, out bool exact)
    {
        exact = false;
        var wide = instruction.Opcode.StartsWith('S') &&
            (instruction.Opcode.EndsWith("B64", StringComparison.Ordinal) ||
             instruction.Opcode.EndsWith("U64", StringComparison.Ordinal) ||
             instruction.Opcode.EndsWith("I64", StringComparison.Ordinal));
        foreach (var destination in instruction.Destinations)
        {
            if (destination.Kind != Gen5OperandKind.ScalarRegister)
            {
                continue;
            }

            if (destination.Value == register)
            {
                exact = !wide && instruction.Destinations.Count == 1;
                return true;
            }

            if (wide && destination.Value + 1 == register)
            {
                return true;
            }
        }

        var scalarDestination = instruction.Control switch
        {
            Gen5Vop3Control control => control.ScalarDestination,
            Gen5SdwaControl control => control.ScalarDestination,
            _ => null,
        };
        if (scalarDestination is { } written && (written == register || written + 1 == register))
        {
            return true;
        }

        // Vector compares and carries write VCC or EXEC without listing them; on gfx10 a
        // V_CMPX writes EXEC only.
        if (instruction.Opcode.StartsWith("VCmpx", StringComparison.Ordinal))
        {
            return register is 126 or 127;
        }

        if (register is 106 or 107 &&
            instruction.Opcode.StartsWith('V') &&
            (instruction.Opcode.StartsWith("VCmp", StringComparison.Ordinal) ||
             instruction.WritesCarry ||
             instruction.Opcode.Contains("Div", StringComparison.Ordinal)))
        {
            return true;
        }

        // Relative scalar moves and loads write registers picked at run time.
        return instruction.Opcode.StartsWith("SMovrel", StringComparison.Ordinal);
    }

    private static bool TryEvaluate(
        Flow flow,
        int index,
        Gen5ShaderInstruction instruction,
        int depth,
        HashSet<uint> values)
    {
        var sources = instruction.Sources;
        switch (instruction.Opcode)
        {
            case "SMovB32" when sources.Count == 1:
                return TryResolveOperand(flow, index, sources[0], depth, values);
            case "VReadfirstlaneB32" when sources.Count == 1 && sources[0].Kind == Gen5OperandKind.VectorRegister:
                // Whichever lane is first, its value is one the register holds in every lane. An empty EXEC reads lane zero;
                // then the move runs in no lane either.
                return flow.WriteCoversRead?.Invoke(instruction.Pc, flow.MovePc) == true &&
                    TryResolveVector(flow, index, sources[0].Value, depth + 1, values);
            case "SBfeU32" when sources.Count == 2 && TryConstant(sources[1], out var field):
            {
                var width = (int)((field >> 16) & 0x7F);
                if (width > 6)
                {
                    return false;
                }

                for (var value = 0u; value < 1u << width; value++)
                {
                    values.Add(value);
                }

                return true;
            }
            case "SAndB32" when sources.Count == 2:
            {
                if (!TryConstant(sources[1], out var mask) && !TryConstant(sources[0], out mask))
                {
                    return false;
                }

                if (mask >= MaxValues)
                {
                    return false;
                }

                for (var value = 0u; value <= mask; value++)
                {
                    if ((value & ~mask) == 0)
                    {
                        values.Add(value);
                    }
                }

                return true;
            }
            case "SLshlB32" when sources.Count == 2 && TryConstant(sources[1], out var shift):
                return TryCombine(flow, index, sources[0], depth, values, value => value << (int)(shift & 31));
            case "SMulI32" or "SAddU32" or "SAddI32" when sources.Count == 2:
            {
                var multiply = instruction.Opcode == "SMulI32";
                if (TryConstant(sources[1], out var right))
                {
                    return TryCombine(flow, index, sources[0], depth, values,
                        value => multiply ? value * right : value + right);
                }

                if (TryConstant(sources[0], out var left))
                {
                    return TryCombine(flow, index, sources[1], depth, values,
                        value => multiply ? value * left : value + left);
                }

                return false;
            }
            default:
                return false;
        }
    }

    // The values a vector register holds, in every lane that can run, when the instruction at index executes. The
    // nearest write must set every such lane (WriteCoversRead); a lane it skipped could keep an older value.
    private static bool TryResolveVector(Flow flow, int index, uint register, int depth, HashSet<uint> values)
    {
        if (flow.WriteCoversRead is not { } writeCoversRead || depth > MaxDepth)
        {
            return false;
        }

        var instructions = flow.Instructions;
        var steps = 0;
        for (var at = index - 1; at >= 0; at--)
        {
            if (++steps > MaxScanSteps)
            {
                return false;
            }

            if (flow.Targets.TryGetValue(instructions[at + 1].Pc, out var branch))
            {
                var fallsThrough = !Gen5IrBranchResolver.IsUnconditionalBranch(instructions[at]) &&
                    !Gen5IrBranchResolver.IsTerminator(instructions[at]);
                if (branch >= 0 && !fallsThrough)
                {
                    at = branch;
                    continue;
                }

                if (!fallsThrough || !IsLoopKeeping(flow, at + 1, register, depth))
                {
                    return false;
                }
            }

            var instruction = instructions[at];
            if (!MayWriteVector(flow, at, register, depth))
            {
                continue;
            }

            return WritesVectorExactly(instruction, register) && writeCoversRead(instruction.Pc, instructions[index].Pc) &&
                TryEvaluateVector(flow, at, instruction, depth, values);
        }

        return false;
    }

    // Whether the join at head is a loop that leaves the register alone: every branch into it comes back from a body
    // that does not write the register and that no branch from outside enters past the head. Its back edges then bring
    // the value the register had on entry, which the fall-through into the head carries.
    // While a loop is checked it is assumed to keep the register, so a relative write in its body whose M0 comes from
    // that register is bounded by the register's entry values. By induction over the iterations this holds: if the
    // register has an entry value at the head, the write misses it and the next iteration starts with the same value.
    private static bool IsLoopKeeping(Flow flow, int head, uint register, int depth)
    {
        if (!flow.Assumed.Add((head, register)))
        {
            return true;
        }

        try
        {
            return IsLoopKeepingCore(flow, head, register, depth);
        }
        finally
        {
            flow.Assumed.Remove((head, register));
        }
    }

    private static bool IsLoopKeepingCore(Flow flow, int head, uint register, int depth)
    {
        var instructions = flow.Instructions;
        var end = head;
        foreach (var source in flow.Branches[instructions[head].Pc])
        {
            if (source < head)
            {
                return false;
            }

            end = Math.Max(end, source);
        }

        for (var at = head; at <= end; at++)
        {
            if (MayWriteVector(flow, at, register, depth))
            {
                return false;
            }

            if (at > head && flow.Branches.TryGetValue(instructions[at].Pc, out var sources) &&
                sources.Any(source => source < head || source > end))
            {
                return false;
            }
        }

        return true;
    }

    // Conservative: any listed or data register that could start a write of up to 16 dwords covering the register,
    // and every relative move whose destination is picked at run time, unless its M0 values are known.
    private static bool MayWriteVector(Flow flow, int index, uint register, int depth)
    {
        var instruction = flow.Instructions[index];
        var opcode = instruction.Opcode;
        if (opcode is "VMovreldB32" or "VMovrelsdB32" && instruction.Destinations is [{ Kind: Gen5OperandKind.VectorRegister } relative])
        {
            // A move analyzed earlier keeps its own answer; one not reached yet is resolved here.
            IEnumerable<uint>? offsets;
            if (flow.Analyzed.TryGetValue(index, out var analyzed))
            {
                offsets = analyzed;
            }
            else
            {
                var resolved = new HashSet<uint>();
                offsets = TryResolveRegister(flow with { MovePc = instruction.Pc }, index, M0Register, depth + 1, resolved) ? resolved : null;
            }

            return offsets is null || offsets.Any(offset => ((relative.Value + offset) & (VectorRegisterCount - 1)) == register);
        }

        if (opcode.StartsWith("VMovrel", StringComparison.Ordinal) && opcode != "VMovrelsB32" ||
            opcode.Contains("Raw", StringComparison.Ordinal))
        {
            return true;
        }

        // An ALU result is one register, two for a 64-bit one and up to four for the multi-SAD ops; a memory result can
        // be up to 16.
        var width = instruction.Encoding is Gen5ShaderEncoding.Vop1 or Gen5ShaderEncoding.Vop2 or Gen5ShaderEncoding.Vop3 or
            Gen5ShaderEncoding.Vop3p or Gen5ShaderEncoding.Vopc or Gen5ShaderEncoding.Vintrp
            ? opcode.Contains("sad", StringComparison.Ordinal) ? 4u : opcode.Contains("64", StringComparison.Ordinal) ? 2u : 1u
            : 16u;
        bool Covers(uint first) => register >= first && register - first < width;
        foreach (var destination in instruction.Destinations)
        {
            if (destination.Kind == Gen5OperandKind.VectorRegister && Covers(destination.Value))
            {
                return true;
            }
        }

        return instruction.Control switch
        {
            Gen5ImageControl image => Covers(image.VectorData),
            Gen5RayIntersectControl ray => Covers(ray.VectorData),
            Gen5BufferMemoryControl buffer => Covers(buffer.VectorData),
            _ => false,
        };
    }

    // A 32-bit write of the whole register and nothing else: no modifier, lane selection or partial update.
    private static bool WritesVectorExactly(Gen5ShaderInstruction instruction, uint register)
    {
        var opcode = instruction.Opcode;
        return instruction.Destinations is [{ Kind: Gen5OperandKind.VectorRegister } destination] &&
            destination.Value == register &&
            instruction.Encoding is Gen5ShaderEncoding.Vop1 or Gen5ShaderEncoding.Vop2 or Gen5ShaderEncoding.Vop3 &&
            instruction.Control is null or Gen5Vop3Control
            {
                AbsoluteMask: 0, NegateMask: 0, OutputModifier: 0, Clamp: false, OperandSelect: 0,
            } or Gen5SdwaControl
            {
                DestinationSelect: 6, Source0Select: 6, Source1Select: 6,
                AbsoluteMask: 0, NegateMask: 0, OutputModifier: 0, Clamp: false,
            } &&
            !opcode.Contains("64", StringComparison.Ordinal) &&
            !opcode.Contains("16", StringComparison.Ordinal);
    }

    private static bool TryEvaluateVector(Flow flow, int index, Gen5ShaderInstruction instruction, int depth, HashSet<uint> values)
    {
        var sources = instruction.Sources;
        switch (instruction.Opcode)
        {
            case "VMovB32" when sources.Count == 1:
                return TryResolveLaneOperand(flow, index, sources[0], depth, values);
            case "VBfeU32" when sources.Count == 3 && TryConstant(sources[2], out var width):
            {
                // The field width is src2[4:0]; the result has no more bits than that.
                width &= 31;
                if (width > 6)
                {
                    return false;
                }

                for (var value = 0u; value < 1u << (int)width; value++)
                {
                    values.Add(value);
                }

                return true;
            }
            case "VAndB32" when sources.Count == 2:
            {
                if (!TryConstant(sources[0], out var mask) && !TryConstant(sources[1], out mask) || mask >= MaxValues)
                {
                    return false;
                }

                for (var value = 0u; value <= mask; value++)
                {
                    if ((value & ~mask) == 0)
                    {
                        values.Add(value);
                    }
                }

                return true;
            }
            case "VLshlrevB32" or "VLshrrevB32" when sources.Count == 2 && TryConstant(sources[0], out var shift):
            {
                var left = instruction.Opcode == "VLshlrevB32";
                return TryCombineLanes(flow, index, sources[1], depth, values,
                    value => left ? value << (int)(shift & 31) : value >> (int)(shift & 31));
            }
            case "VCndmaskB32" when sources.Count >= 2:
                return TryResolveLaneOperand(flow, index, sources[0], depth, values) &&
                    TryResolveLaneOperand(flow, index, sources[1], depth, values);
            case "VFfblB32" when sources.Count == 1:
                return TryCombineLanes(flow, index, sources[0], depth, values,
                    static value => value == 0 ? uint.MaxValue : (uint)BitOperations.TrailingZeroCount(value));
            case "VLshlAddU32" when sources.Count == 3 && sources[0] == sources[2] && TryConstant(sources[1], out var scale):
                return TryCombineLanes(flow, index, sources[0], depth, values, value => (value << (int)scale) + value);
            case "VMulU32U24" or "VMulLoU32" or "VAddU32" or "VOrB32" when sources.Count == 2:
            {
                Func<uint, uint, uint> apply = instruction.Opcode switch
                {
                    "VMulU32U24" => static (a, b) => (a & 0xFFFFFF) * (b & 0xFFFFFF),
                    "VMulLoU32" => static (a, b) => a * b,
                    "VOrB32" => static (a, b) => a | b,
                    _ => static (a, b) => a + b,
                };
                if (TryConstant(sources[0], out var left))
                {
                    return TryCombineLanes(flow, index, sources[1], depth, values, value => apply(left, value));
                }

                if (TryConstant(sources[1], out var right))
                {
                    return TryCombineLanes(flow, index, sources[0], depth, values, value => apply(value, right));
                }

                return false;
            }
            default:
                return false;
        }
    }

    private static bool TryCombineLanes(Flow flow, int index, Gen5Operand operand, int depth, HashSet<uint> values, Func<uint, uint> apply)
    {
        var inputs = new HashSet<uint>();
        if (!TryResolveLaneOperand(flow, index, operand, depth, inputs))
        {
            return false;
        }

        foreach (var input in inputs)
        {
            values.Add(unchecked(apply(input)));
        }

        return values.Count <= MaxValues;
    }

    // A vector instruction's operand: a constant, a scalar register (the same in every lane) or a vector register.
    private static bool TryResolveLaneOperand(Flow flow, int index, Gen5Operand operand, int depth, HashSet<uint> values) =>
        operand.Kind == Gen5OperandKind.VectorRegister
            ? TryResolveVector(flow, index, operand.Value, depth + 1, values) && values.Count <= MaxValues
            : TryResolveOperand(flow, index, operand, depth, values);

    private static bool TryCombine(
        Flow flow,
        int index,
        Gen5Operand operand,
        int depth,
        HashSet<uint> values,
        Func<uint, uint> apply)
    {
        var inputs = new HashSet<uint>();
        if (!TryResolveOperand(flow, index, operand, depth, inputs))
        {
            return false;
        }

        foreach (var input in inputs)
        {
            values.Add(unchecked(apply(input)));
        }

        return values.Count <= MaxValues;
    }

    private static bool TryResolveOperand(
        Flow flow,
        int index,
        Gen5Operand operand,
        int depth,
        HashSet<uint> values)
    {
        if (TryConstant(operand, out var constant))
        {
            values.Add(constant);
            return true;
        }

        return operand.Kind == Gen5OperandKind.ScalarRegister &&
            TryResolveRegister(flow, index, operand.Value, depth + 1, values) &&
            values.Count <= MaxValues;
    }

    private static bool TryConstant(Gen5Operand operand, out uint value)
    {
        value = 0;
        return operand.Kind switch
        {
            Gen5OperandKind.LiteralConstant => (value = operand.Value) == operand.Value,
            Gen5OperandKind.EncodedConstant => Gen5InlineConstants.TryDecode(operand.Value, out value),
            _ => false,
        };
    }
}
