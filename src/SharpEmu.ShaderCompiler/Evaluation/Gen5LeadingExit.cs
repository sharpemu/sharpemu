// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.ShaderCompiler.Evaluation;

// A program that starts by retiring every lane whose linear thread index reaches a bound the whole
// dispatch shares: the compare that writes exec, followed by an exec-zero branch to the end, with
// nothing before it that stores, loads per lane or branches. The index is groupCoefficient * group
// + laneCoefficient * local thread + a value the first lane shows, so the groups past the bound
// retire every lane before touching memory and need not run.
internal sealed record Gen5LeadingExit(int CompareIndex, bool IndexIsSource0, bool Inclusive, long GroupCoefficient, long LaneCoefficient)
{
    private readonly record struct Linear(long Group, long Lane, bool Known, uint Value)
    {
        public bool Uniform => Group == 0 && Lane == 0;

        public static Linear Constant(uint value) => new(0, 0, true, value);

        public static readonly Linear UniformUnknown = new(0, 0, false, 0);
    }

    internal sealed record Memo(uint GroupX, uint? GroupY, uint? GroupZ, Gen5LeadingExit? Exit);

    public static Gen5LeadingExit? Find(Gen5EvaluableProgram program, Gen5DispatchRequest request)
    {
        if (request.GroupsY != 1 || request.GroupsZ != 1 || request.ThreadsY != 1 || request.ThreadsZ != 1 ||
            request.SystemRegisters.WorkGroupXRegister is not { } groupRegister)
        {
            return null;
        }

        var groupYRegister = request.SystemRegisters.WorkGroupYRegister;
        var groupZRegister = request.SystemRegisters.WorkGroupZRegister;
        if (Volatile.Read(ref program.LeadingExit) is { } memo && memo.GroupX == groupRegister &&
            memo.GroupY == groupYRegister && memo.GroupZ == groupZRegister)
        {
            return memo.Exit;
        }

        var exit = Analyze(program, groupRegister, groupYRegister, groupZRegister);
        Volatile.Write(ref program.LeadingExit, new Memo(groupRegister, groupYRegister, groupZRegister, exit));
        return exit;
    }

    private static Gen5LeadingExit? Analyze(Gen5EvaluableProgram program, uint groupRegister, uint? groupYRegister, uint? groupZRegister)
    {
        var scalars = new Linear?[128];
        for (var register = 0; register < scalars.Length; register++)
        {
            scalars[register] = Linear.UniformUnknown;
        }

        scalars[Gen5WaveState.Exec] = null;
        scalars[Gen5WaveState.Exec + 1] = null;
        scalars[Gen5WaveState.Vcc] = null;
        scalars[Gen5WaveState.Vcc + 1] = null;
        scalars[groupRegister] = new Linear(1, 0, false, 0);
        if (groupYRegister is { } groupY) scalars[groupY] = Linear.Constant(0);
        if (groupZRegister is { } groupZ) scalars[groupZ] = Linear.Constant(0);
        var vectors = new Dictionary<uint, Linear>
        {
            [0] = new Linear(0, 1, false, 0),
            [1] = Linear.Constant(0),
            [2] = Linear.Constant(0),
        };

        Linear? Read(in Gen5EvalOperand operand) => operand.Kind switch
        {
            Gen5EvalOperandKind.Constant => Linear.Constant(operand.Bits),
            Gen5EvalOperandKind.Scalar => operand.Register < 128 ? scalars[operand.Register] : null,
            Gen5EvalOperandKind.Vector => vectors.TryGetValue(operand.Register, out var value) ? value : null,
            _ => null,
        };

        void WriteScalar(uint register, Linear? value)
        {
            if (register < 128)
            {
                scalars[register] = value;
            }
        }

        var instructions = program.Instructions;
        for (var index = 0; index < instructions.Length - 1; index++)
        {
            var instruction = instructions[index];
            var a = Read(instruction.Source0);
            var b = Read(instruction.Source1);
            var c = Read(instruction.Source2);
            switch (instruction.Op)
            {
                case Gen5EvalOp.Nop:
                    continue;
                case Gen5EvalOp.ScalarMoveK:
                    WriteScalar(instruction.Destination, Linear.Constant(instruction.Source0.Bits));
                    continue;
                case Gen5EvalOp.ScalarMove:
                    WriteScalar(instruction.Destination, a);
                    continue;
                case Gen5EvalOp.ScalarAddI:
                    WriteScalar(instruction.Destination, Add(a, b));
                    continue;
                case Gen5EvalOp.ScalarSubI:
                case Gen5EvalOp.ScalarSubU:
                    WriteScalar(instruction.Destination, Subtract(a, b));
                    continue;
                case Gen5EvalOp.ScalarMul:
                    WriteScalar(instruction.Destination, Multiply(a, b));
                    continue;
                case Gen5EvalOp.ScalarShiftLeft:
                    WriteScalar(instruction.Destination, ShiftLeft(a, b));
                    continue;
                case Gen5EvalOp.ScalarShiftLeftAdd:
                    WriteScalar(instruction.Destination, Add(ShiftLeft(a, Linear.Constant((uint)instruction.Parameter)), b));
                    continue;
                case Gen5EvalOp.ScalarCompare:
                case Gen5EvalOp.ScalarCompareK:
                    continue;
                case Gen5EvalOp.ScalarAndSaveExec:
                    return null;
                case >= Gen5EvalOp.ScalarMove64 and <= Gen5EvalOp.ScalarBitfieldMask:
                {
                    var wide = instruction.Op is Gen5EvalOp.ScalarMove64 or Gen5EvalOp.ScalarNot64 or Gen5EvalOp.ScalarSelect64 or
                        Gen5EvalOp.ScalarAnd64 or Gen5EvalOp.ScalarAndNot64;
                    if (instruction.Destination is >= Gen5WaveState.Vcc and <= Gen5WaveState.Exec + 1 ||
                        (wide && instruction.Destination + 1 is >= Gen5WaveState.Vcc and <= Gen5WaveState.Exec + 1))
                    {
                        return null;
                    }

                    var value = AllUniform(instruction, a, b, c) && (!wide || AllUniform(instruction, Read(Upper(instruction.Source0)), Read(Upper(instruction.Source1)), c))
                        ? Linear.UniformUnknown
                        : (Linear?)null;
                    WriteScalar(instruction.Destination, value);
                    if (wide)
                    {
                        WriteScalar(instruction.Destination + 1, value);
                    }

                    continue;
                }
                case Gen5EvalOp.ScalarBufferLoad:
                case Gen5EvalOp.ScalarLoad:
                {
                    var resourceUniform = true;
                    for (var word = 0u; word < (instruction.Op == Gen5EvalOp.ScalarBufferLoad ? 4u : 2u); word++)
                    {
                        resourceUniform &= instruction.ScalarResource + word < 128 && scalars[instruction.ScalarResource + word] is { Uniform: true };
                    }

                    if (instruction.DynamicOffsetRegister is { } offset)
                    {
                        resourceUniform &= offset < 128 && scalars[offset] is { Uniform: true };
                    }

                    for (var word = 0u; word < instruction.DwordCount; word++)
                    {
                        WriteScalar(instruction.Destination + word, resourceUniform ? Linear.UniformUnknown : null);
                    }

                    continue;
                }
                case Gen5EvalOp.VectorMove:
                    vectors[instruction.Destination] = a ?? default;
                    if (a is null) vectors.Remove(instruction.Destination);
                    continue;
                case Gen5EvalOp.VectorAdd:
                    SetVector(vectors, instruction.Destination, Add(a, b));
                    continue;
                case Gen5EvalOp.VectorAdd3:
                    SetVector(vectors, instruction.Destination, Add(Add(a, b), c));
                    continue;
                case Gen5EvalOp.VectorSub:
                    SetVector(vectors, instruction.Destination, Subtract(a, b));
                    continue;
                case Gen5EvalOp.VectorSubReverse:
                    SetVector(vectors, instruction.Destination, Subtract(b, a));
                    continue;
                case Gen5EvalOp.VectorMulLo:
                    SetVector(vectors, instruction.Destination, Multiply(a, b));
                    continue;
                case Gen5EvalOp.VectorShiftLeftReverse:
                    SetVector(vectors, instruction.Destination, ShiftLeft(b, a));
                    continue;
                case Gen5EvalOp.VectorShiftLeftAdd:
                    SetVector(vectors, instruction.Destination, Add(ShiftLeft(a, b), c));
                    continue;
                case Gen5EvalOp.VectorCompare when instruction.WritesExec:
                    return Exit(instructions, index, instruction, a, b);
                case Gen5EvalOp.VectorCompare:
                    WriteScalar(instruction.MaskDestination, null);
                    WriteScalar(instruction.MaskDestination + 1, null);
                    continue;
                case >= Gen5EvalOp.VectorMove and <= Gen5EvalOp.VectorReciprocalF32 when instruction.Op != Gen5EvalOp.VectorReadFirstLane:
                    SetVector(vectors, instruction.Destination, AllUniform(instruction, a, b, c) ? Linear.UniformUnknown : null);
                    if (instruction.Op is Gen5EvalOp.VectorAddCarry or Gen5EvalOp.VectorMadU64U32)
                    {
                        WriteScalar(instruction.MaskDestination, null);
                        WriteScalar(instruction.MaskDestination + 1, null);
                        if (instruction.Op == Gen5EvalOp.VectorMadU64U32)
                        {
                            vectors.Remove(instruction.Destination + 1);
                        }
                    }

                    continue;
                default:
                    return null;
            }
        }

        return null;
    }

    private static Gen5EvalOperand Upper(in Gen5EvalOperand operand) =>
        operand.Kind == Gen5EvalOperandKind.Scalar ? operand with { Register = operand.Register + 1 } : operand;

    private static bool AllUniform(Gen5EvalInstruction instruction, Linear? a, Linear? b, Linear? c) =>
        (instruction.Source0.Kind == Gen5EvalOperandKind.None || a is { Uniform: true }) &&
        (instruction.Source1.Kind == Gen5EvalOperandKind.None || b is { Uniform: true }) &&
        (instruction.Source2.Kind == Gen5EvalOperandKind.None || c is { Uniform: true });

    private static void SetVector(Dictionary<uint, Linear> vectors, uint register, Linear? value)
    {
        if (value is { } known)
        {
            vectors[register] = known;
        }
        else
        {
            vectors.Remove(register);
        }
    }

    private static Gen5LeadingExit? Exit(Gen5EvalInstruction[] instructions, int index, Gen5EvalInstruction compare, Linear? a, Linear? b)
    {
        if (compare.Type != Gen5EvalType.U32 || a is not { } left || b is not { } right ||
            instructions[index + 1] is not { Op: Gen5EvalOp.BranchExecZero } branch ||
            branch.Target < 0 || branch.Target >= instructions.Length || instructions[branch.Target].Op != Gen5EvalOp.End)
        {
            return null;
        }

        var indexIsSource0 = !left.Uniform && right.Uniform;
        if (!indexIsSource0 && !(left.Uniform && !right.Uniform))
        {
            return null;
        }

        var linear = indexIsSource0 ? left : right;
        if (linear.Group <= 0 || linear.Lane < 0)
        {
            return null;
        }

        var operation = indexIsSource0 ? compare.Compare : Mirror(compare.Compare);
        return operation switch
        {
            Gen5EvalCompare.Less => new Gen5LeadingExit(index, indexIsSource0, false, linear.Group, linear.Lane),
            Gen5EvalCompare.LessEqual => new Gen5LeadingExit(index, indexIsSource0, true, linear.Group, linear.Lane),
            _ => null,
        };
    }

    private static Gen5EvalCompare Mirror(Gen5EvalCompare compare) => compare switch
    {
        Gen5EvalCompare.Less => Gen5EvalCompare.Greater,
        Gen5EvalCompare.LessEqual => Gen5EvalCompare.GreaterEqual,
        Gen5EvalCompare.Greater => Gen5EvalCompare.Less,
        Gen5EvalCompare.GreaterEqual => Gen5EvalCompare.LessEqual,
        _ => compare,
    };

    private static Linear? Add(Linear? a, Linear? b) =>
        a is { } left && b is { } right
            ? new Linear(left.Group + right.Group, left.Lane + right.Lane, left.Known && right.Known, unchecked(left.Value + right.Value))
            : null;

    private static Linear? Subtract(Linear? a, Linear? b) =>
        a is { } left && b is { } right
            ? new Linear(left.Group - right.Group, left.Lane - right.Lane, left.Known && right.Known, unchecked(left.Value - right.Value))
            : null;

    private static Linear? Multiply(Linear? a, Linear? b)
    {
        if (a is not { } left || b is not { } right)
        {
            return null;
        }

        if (left.Uniform && right.Uniform)
        {
            return new Linear(0, 0, left.Known && right.Known, unchecked(left.Value * right.Value));
        }

        if (right is { Uniform: true, Known: true })
        {
            return new Linear(left.Group * right.Value, left.Lane * right.Value, false, 0);
        }

        return left is { Uniform: true, Known: true } ? new Linear(right.Group * left.Value, right.Lane * left.Value, false, 0) : null;
    }

    private static Linear? ShiftLeft(Linear? value, Linear? amount)
    {
        if (value is not { } shifted || amount is not { } by)
        {
            return null;
        }

        if (shifted.Uniform)
        {
            return by.Uniform ? new Linear(0, 0, shifted.Known && by.Known, by.Known ? shifted.Value << (int)(by.Value & 31) : 0) : null;
        }

        if (!by.Known)
        {
            return null;
        }

        var factor = 1L << (int)(by.Value & 31);
        return new Linear(shifted.Group * factor, shifted.Lane * factor, false, 0);
    }

    // Groups whose first lane already reaches the bound retire all their lanes; the result counts the groups before it.
    public uint ActiveGroups(uint firstLaneIndex, uint bound, uint groups, uint groupThreads)
    {
        var last = (ulong)firstLaneIndex + (ulong)GroupCoefficient * (groups - 1) + (ulong)LaneCoefficient * (groupThreads - 1);
        if (GroupCoefficient <= 0 || last > uint.MaxValue)
        {
            return groups;
        }

        var limit = Inclusive ? (ulong)bound + 1 : bound;
        if (firstLaneIndex >= limit)
        {
            return 1;
        }

        var span = limit - firstLaneIndex;
        var active = (span + (ulong)GroupCoefficient - 1) / (ulong)GroupCoefficient;
        return (uint)Math.Min(active, groups);
    }
}
