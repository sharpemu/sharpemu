// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;

namespace SharpEmu.ShaderCompiler.Evaluation;

public enum Gen5WriteExtentRefusal
{
    None,
    NotEvaluable,
    DispatchShape,
    ControlFlow,
    ExecWrite,
    Descriptor,
    StoreNotAffine,
    ReadsDestination,
    Disjoint,
    Count,
}

public enum Gen5WriteExtentLoss
{
    None,
    BoundNotVisible,
    BoundShape,
    Sparse,
    OutOfBounds,
    Count,
}

public readonly record struct Gen5WriteExtent(Gen5WriteExtentRefusal Refusal, ulong Address, ulong ByteCount, uint[]? Fill, Gen5WriteExtentLoss Loss = Gen5WriteExtentLoss.None)
{
    public bool Bounded => Refusal == Gen5WriteExtentRefusal.None;

    public bool Dense => Bounded && Loss == Gen5WriteExtentLoss.None;

    public static Gen5WriteExtent Refused(Gen5WriteExtentRefusal refusal) => new(refusal, 0, 0, null);
}

public static class Gen5WriteExtentAnalysis
{
    private const int ShapeUnknown = 0;
    private const int ShapeBounded = 1;
    private const int ShapeOther = 2;

    private enum Form : byte
    {
        Unknown,
        Hidden,
        Linear,
        LowBit,
        Alternating,
    }

    private readonly record struct Value(Form Form, uint Group, uint Lane, uint Constant, uint Odd = 0)
    {
        public bool Known => Form == Form.Linear;

        public bool Unreadable => Form == Form.Hidden;

        public bool IsConstant => Known && Group == 0 && Lane == 0;

        public static Value Of(uint constant) => new(Form.Linear, 0, 0, constant);

        public static Value Linear(uint group, uint lane, uint constant) => new(Form.Linear, group, lane, constant);

        public static readonly Value Unknown = default;

        public static readonly Value Hidden = new(Form.Hidden, 0, 0, 0);
    }

    private readonly record struct Written(ulong Begin, ulong End, uint[]? Fill);

    private readonly record struct GroupRun(ulong Begin, ulong Size, uint Period, uint Element, ulong Limit, uint[]? Fill);

    private sealed class State
    {
        public readonly Value[] Scalars = new Value[128];
        public readonly Value[] Vectors = new Value[256];
        public readonly List<Written> Stores = [];
        public readonly List<GroupRun> GroupRuns = [];
        public readonly List<(ulong Begin, ulong End)> StoreWindows = [];
        public readonly List<(ulong Begin, ulong End)> ReadWindows = [];
        public bool UnknownReadWindow;
        public Gen5WriteExtentLoss Loss;

        public void Reset()
        {
            Array.Clear(Scalars);
            Array.Clear(Vectors);
            Stores.Clear();
            GroupRuns.Clear();
            StoreWindows.Clear();
            ReadWindows.Clear();
            UnknownReadWindow = false;
            Loss = Gen5WriteExtentLoss.None;
        }

        public void Note(Gen5WriteExtentLoss loss)
        {
            if (Loss == Gen5WriteExtentLoss.None)
            {
                Loss = loss;
            }
        }
    }

    [ThreadStatic]
    private static State? _state;

    public static bool MayBound(Gen5EvaluableProgram program)
    {
        var shape = Volatile.Read(ref program.WriteExtentShape);
        if (shape == ShapeUnknown)
        {
            shape = program.HasStores && StructureRefusal(program.Instructions) == Gen5WriteExtentRefusal.None ? ShapeBounded : ShapeOther;
            Volatile.Write(ref program.WriteExtentShape, shape);
        }

        return shape == ShapeBounded;
    }

    private static Gen5WriteExtentRefusal StructureRefusal(Gen5EvalInstruction[] instructions)
    {
        var bounded = false;
        for (var index = 0; index < instructions.Length; index++)
        {
            var instruction = instructions[index];
            if (instruction.Op == Gen5EvalOp.End)
            {
                return Gen5WriteExtentRefusal.None;
            }

            if (instruction.Op == Gen5EvalOp.VectorCompare && instruction.WritesExec)
            {
                if (bounded || index + 1 >= instructions.Length || instructions[index + 1] is not { Op: Gen5EvalOp.BranchExecZero } branch ||
                    branch.Target <= index + 1 || branch.Target >= instructions.Length || instructions[branch.Target].Op != Gen5EvalOp.End)
                {
                    return Gen5WriteExtentRefusal.ExecWrite;
                }

                bounded = true;
                index++;
                continue;
            }

            if (instruction.Op is >= Gen5EvalOp.Branch and <= Gen5EvalOp.BranchExecNonZero)
            {
                return Gen5WriteExtentRefusal.ControlFlow;
            }

            if (instruction.Op == Gen5EvalOp.ScalarAndSaveExec || WritesExec(instruction))
            {
                return Gen5WriteExtentRefusal.ExecWrite;
            }
        }

        return Gen5WriteExtentRefusal.ControlFlow;
    }

    private static bool IsWide(Gen5EvalOp op) =>
        op is Gen5EvalOp.ScalarMove64 or Gen5EvalOp.ScalarNot64 or Gen5EvalOp.ScalarSelect64 or Gen5EvalOp.ScalarAnd64 or Gen5EvalOp.ScalarAndNot64 or
            Gen5EvalOp.ScalarAndSaveExec;

    private static (uint First, uint Count) ScalarWrites(Gen5EvalInstruction instruction) => instruction.Op switch
    {
        Gen5EvalOp.ScalarCompare or Gen5EvalOp.ScalarCompareK => (0, 0),
        >= Gen5EvalOp.ScalarMove and <= Gen5EvalOp.ScalarAndSaveExec => (instruction.Destination, IsWide(instruction.Op) ? 2u : 1u),
        Gen5EvalOp.ScalarBufferLoad or Gen5EvalOp.ScalarLoad => (instruction.Destination, instruction.DwordCount),
        Gen5EvalOp.VectorReadFirstLane => (instruction.Destination, 1),
        >= Gen5EvalOp.VectorMove and <= Gen5EvalOp.VectorReciprocalF32 => (instruction.MaskDestination, 2),
        _ => (0, 0),
    };

    private static bool WritesExec(Gen5EvalInstruction instruction)
    {
        var (first, count) = ScalarWrites(instruction);
        return count != 0 && first <= Gen5WaveState.Exec + 1 && first + count > Gen5WaveState.Exec;
    }

    public static Gen5WriteExtent Resolve(Gen5EvaluableProgram program, Gen5DispatchRequest request, IGen5EvaluationMemory memory)
    {
        if (!program.HasStores)
        {
            return Gen5WriteExtent.Refused(Gen5WriteExtentRefusal.NotEvaluable);
        }

        if (request.ThreadsY != 1 || request.ThreadsZ != 1 || request.GroupsY != 1 || request.GroupsZ != 1 || request.ThreadsX == 0)
        {
            return Gen5WriteExtent.Refused(Gen5WriteExtentRefusal.DispatchShape);
        }

        var instructions = program.Instructions;
        var structure = StructureRefusal(instructions);
        if (structure != Gen5WriteExtentRefusal.None)
        {
            return Gen5WriteExtent.Refused(structure);
        }

        var lanes = (ulong)request.GroupsX * request.ThreadsX;
        if (request.LimitsThreads)
        {
            lanes = request.ThreadLimitY == 0 || request.ThreadLimitZ == 0 ? 0 : Math.Min(lanes, request.ThreadLimitX);
        }

        var state = _state ??= new State();
        state.Reset();
        var scalars = state.Scalars;
        var vectors = state.Vectors;
        var userData = request.UserData;
        for (var register = 0; register < Math.Min(userData.Length, 106); register++)
        {
            scalars[register] = Value.Of(userData[register]);
        }

        var system = request.SystemRegisters;
        if (system.WorkGroupXRegister is { } groupX && groupX < 128) scalars[groupX] = Value.Linear(1, 0, 0);
        if (system.WorkGroupYRegister is { } groupY && groupY < 128) scalars[groupY] = Value.Of(0);
        if (system.WorkGroupZRegister is { } groupZ && groupZ < 128) scalars[groupZ] = Value.Of(0);
        if (system.ThreadGroupSizeRegister is { } size && size < 128) scalars[size] = Value.Of(request.ThreadsX);
        scalars[Gen5WaveState.Null] = Value.Unknown;
        scalars[Gen5WaveState.Exec] = scalars[Gen5WaveState.Exec + 1] = Value.Unknown;
        scalars[Gen5WaveState.Vcc] = scalars[Gen5WaveState.Vcc + 1] = Value.Unknown;
        vectors[0] = Value.Linear(0, 1, 0);
        vectors[1] = Value.Of(0);
        vectors[2] = Value.Of(0);

        for (var index = 0; index < instructions.Length; index++)
        {
            var instruction = instructions[index];
            if (instruction.Op == Gen5EvalOp.End || lanes == 0)
            {
                break;
            }

            var a = Read(state, instruction.Source0);
            var b = Read(state, instruction.Source1);
            var c = Read(state, instruction.Source2);
            switch (instruction.Op)
            {
                case Gen5EvalOp.Nop:
                    continue;
                case Gen5EvalOp.VectorCompare when instruction.WritesExec:
                {
                    state.Note(Bound(request, instruction, a, b, ref lanes));
                    index++;
                    continue;
                }
                case Gen5EvalOp.BufferStore:
                {
                    var refusal = Store(state, request, instruction, c, lanes);
                    if (refusal != Gen5WriteExtentRefusal.None)
                    {
                        return Gen5WriteExtent.Refused(refusal);
                    }

                    continue;
                }
                case Gen5EvalOp.BufferLoad:
                    Load(state, request, instruction, c, memory);
                    continue;
                case Gen5EvalOp.ScalarBufferLoad:
                case Gen5EvalOp.ScalarLoad:
                    ScalarLoad(state, request, instruction, memory);
                    continue;
            }

            var (first, count) = ScalarWrites(instruction);
            for (var word = 0u; word < count; word++)
            {
                WriteScalar(scalars, first + word, Value.Unknown);
            }

            switch (instruction.Op)
            {
                case Gen5EvalOp.ScalarMoveK:
                    WriteScalar(scalars, instruction.Destination, Value.Of(instruction.Source0.Bits));
                    break;
                case Gen5EvalOp.ScalarMove:
                    WriteScalar(scalars, instruction.Destination, a);
                    break;
                case Gen5EvalOp.ScalarAddI:
                    WriteScalar(scalars, instruction.Destination, Add(a, b));
                    break;
                case Gen5EvalOp.ScalarSubI:
                case Gen5EvalOp.ScalarSubU:
                    WriteScalar(scalars, instruction.Destination, Subtract(a, b));
                    break;
                case Gen5EvalOp.ScalarMul:
                    WriteScalar(scalars, instruction.Destination, Multiply(a, b));
                    break;
                case Gen5EvalOp.ScalarAnd:
                    WriteScalar(scalars, instruction.Destination, And(request, a, b));
                    break;
                case Gen5EvalOp.ScalarShiftLeft:
                    WriteScalar(scalars, instruction.Destination, ShiftLeft(a, b));
                    break;
                case Gen5EvalOp.ScalarShiftLeftAdd:
                    WriteScalar(scalars, instruction.Destination, Add(ShiftLeft(a, Value.Of((uint)instruction.Parameter)), b));
                    break;
                case Gen5EvalOp.VectorMove:
                    vectors[instruction.Destination] = a;
                    break;
                case Gen5EvalOp.VectorAdd:
                    vectors[instruction.Destination] = Add(a, b);
                    break;
                case Gen5EvalOp.VectorAdd3:
                    vectors[instruction.Destination] = Add(Add(a, b), c);
                    break;
                case Gen5EvalOp.VectorSub:
                    vectors[instruction.Destination] = Subtract(a, b);
                    break;
                case Gen5EvalOp.VectorSubReverse:
                    vectors[instruction.Destination] = Subtract(b, a);
                    break;
                case Gen5EvalOp.VectorMulLo:
                    vectors[instruction.Destination] = Multiply(a, b);
                    break;
                case Gen5EvalOp.VectorShiftLeftReverse:
                    vectors[instruction.Destination] = ShiftLeft(b, a);
                    break;
                case Gen5EvalOp.VectorShiftRightReverse:
                    vectors[instruction.Destination] = ShiftRight(request, b, a);
                    break;
                case Gen5EvalOp.VectorShiftLeftAdd:
                    vectors[instruction.Destination] = Add(ShiftLeft(a, b), c);
                    break;
                case Gen5EvalOp.VectorAnd:
                    vectors[instruction.Destination] = And(request, a, b);
                    break;
                case Gen5EvalOp.VectorMadU64U32:
                    vectors[instruction.Destination] = Value.Unknown;
                    vectors[instruction.Destination + 1] = Value.Unknown;
                    break;
                case >= Gen5EvalOp.VectorMove and <= Gen5EvalOp.VectorReciprocalF32 when instruction.Op is not (Gen5EvalOp.VectorReadFirstLane or Gen5EvalOp.VectorCompare):
                    vectors[instruction.Destination] = Value.Unknown;
                    break;
            }
        }

        return JoinGroupRuns(state, request) ? Build(state) : Gen5WriteExtent.Refused(Gen5WriteExtentRefusal.StoreNotAffine);
    }

    public static Gen5DispatchPrediction? PredictFill(Gen5EvaluableProgram program, Gen5DispatchRequest request, IGen5EvaluationMemory memory)
    {
        if (!MayBound(program) || Resolve(program, request, memory) is not { Dense: true, ByteCount: not 0, Fill: { } pattern } extent ||
            extent.ByteCount > (ulong)request.OutputDwordBudget * sizeof(uint))
        {
            return null;
        }

        var count = (int)(extent.ByteCount / sizeof(uint));
        var pooled = Gen5EvaluationWrites.IsPooled(count);
        var buffer = pooled ? System.Buffers.ArrayPool<uint>.Shared.Rent(count) : new uint[count];
        var words = buffer.AsSpan(0, count);
        if (pattern.Length == 1)
        {
            words.Fill(pattern[0]);
        }
        else
        {
            for (var index = 0; index < count; index++)
            {
                words[index] = pattern[index % pattern.Length];
            }
        }

        return new Gen5DispatchPrediction(extent.Address, buffer, count, count, pooled);
    }

    private static Gen5WriteExtent Build(State state)
    {
        var stores = state.Stores;
        if (stores.Count == 0)
        {
            return new Gen5WriteExtent(Gen5WriteExtentRefusal.None, 0, 0, null);
        }

        if (state.UnknownReadWindow)
        {
            return Gen5WriteExtent.Refused(Gen5WriteExtentRefusal.ReadsDestination);
        }

        foreach (var window in state.StoreWindows)
        {
            foreach (var read in state.ReadWindows)
            {
                if (read.Begin < window.End && window.Begin < read.End)
                {
                    return Gen5WriteExtent.Refused(Gen5WriteExtentRefusal.ReadsDestination);
                }
            }
        }

        stores.Sort(static (left, right) => left.Begin.CompareTo(right.Begin));
        var begin = stores[0].Begin;
        var end = stores[0].End;
        var fill = stores[0].Fill;
        for (var index = 1; index < stores.Count; index++)
        {
            var store = stores[index];
            if (store.Begin > end)
            {
                return Gen5WriteExtent.Refused(Gen5WriteExtentRefusal.Disjoint);
            }

            fill = SameFill(fill, store.Fill, store.Begin - begin);
            end = Math.Max(end, store.End);
        }

        return new Gen5WriteExtent(Gen5WriteExtentRefusal.None, begin, end - begin, state.Loss == Gen5WriteExtentLoss.None ? fill : null, state.Loss);
    }

    private static uint[]? SameFill(uint[]? fill, uint[]? other, ulong distance) =>
        fill is not null && other is not null && distance % ((ulong)fill.Length * sizeof(uint)) == 0 && fill.AsSpan().SequenceEqual(other) ? fill : null;

    private static bool JoinGroupRuns(State state, Gen5DispatchRequest request)
    {
        var runs = state.GroupRuns;
        if (runs.Count == 0)
        {
            return true;
        }

        runs.Sort(static (left, right) => left.Begin.CompareTo(right.Begin));
        var first = runs[0];
        var end = first.Begin;
        var fill = first.Fill;
        foreach (var run in runs)
        {
            if (run.Begin != end || run.Period != first.Period || run.Element != first.Element || run.Limit != first.Limit)
            {
                return false;
            }

            fill = SameFill(fill, run.Fill, run.Begin - first.Begin);
            end += run.Size;
        }

        var size = end - first.Begin;
        if (size > first.Period)
        {
            return false;
        }

        if (size < first.Period)
        {
            state.Note(Gen5WriteExtentLoss.Sparse);
        }

        var begin = first.Begin;
        var last = begin + (ulong)first.Period * (request.GroupsX - 1) + size;
        ClipToRecords(state, request, first.Limit, first.Element, dense: size == first.Period, ref begin, ref last);
        if (((begin | last) & 3) != 0)
        {
            return false;
        }

        if (last > begin)
        {
            state.Stores.Add(new Written(begin, last, fill));
        }

        return true;
    }

    private static void ClipToRecords(State state, Gen5DispatchRequest request, ulong limit, uint element, bool dense, ref ulong begin, ref ulong end)
    {
        if (end <= limit)
        {
            return;
        }

        if (!request.ExactBufferBounds || !dense || begin > limit || (limit - begin) % element != 0)
        {
            state.Note(Gen5WriteExtentLoss.OutOfBounds);
        }

        begin = Math.Min(begin, limit);
        end = limit;
    }

    private static Value Read(State state, in Gen5EvalOperand operand) => operand.Kind switch
    {
        Gen5EvalOperandKind.Constant => Value.Of(operand.Bits),
        Gen5EvalOperandKind.Scalar => operand.Register < 128 ? state.Scalars[operand.Register] : Value.Unknown,
        Gen5EvalOperandKind.Vector => operand.Register < 256 ? state.Vectors[operand.Register] : Value.Unknown,
        _ => Value.Unknown,
    };

    private static void WriteScalar(Value[] scalars, uint register, Value value)
    {
        if (register < 128 && register != Gen5WaveState.Null)
        {
            scalars[register] = value;
        }
    }

    private static bool InThreadIndex(Gen5DispatchRequest request, Value value) =>
        request.GroupsX == 1 || value.Group == unchecked(value.Lane * request.ThreadsX);

    private static Gen5WriteExtentLoss Bound(Gen5DispatchRequest request, Gen5EvalInstruction compare, Value a, Value b, ref ulong lanes)
    {
        if (a.Unreadable || b.Unreadable)
        {
            return Gen5WriteExtentLoss.BoundNotVisible;
        }

        if (compare.Type != Gen5EvalType.U32 || !a.Known || !b.Known)
        {
            return Gen5WriteExtentLoss.BoundShape;
        }

        var indexIsSource0 = b.IsConstant;
        if (!indexIsSource0 && !a.IsConstant)
        {
            return Gen5WriteExtentLoss.BoundShape;
        }

        var index = indexIsSource0 ? a : b;
        var bound = indexIsSource0 ? b : a;
        ulong limit;
        switch (compare.Compare)
        {
            case Gen5EvalCompare.Less when indexIsSource0:
            case Gen5EvalCompare.Greater when !indexIsSource0:
                limit = bound.Constant;
                break;
            case Gen5EvalCompare.LessEqual when indexIsSource0:
            case Gen5EvalCompare.GreaterEqual when !indexIsSource0:
                limit = (ulong)bound.Constant + 1;
                break;
            default:
                return Gen5WriteExtentLoss.BoundShape;
        }

        if (!InThreadIndex(request, index) || (ulong)index.Lane * (lanes - 1) + index.Constant > uint.MaxValue)
        {
            return Gen5WriteExtentLoss.BoundShape;
        }

        if (index.Constant >= limit)
        {
            lanes = 0;
        }
        else if (index.Lane != 0)
        {
            lanes = Math.Min(lanes, (limit - index.Constant + index.Lane - 1) / index.Lane);
        }

        return Gen5WriteExtentLoss.None;
    }

    private static bool TryDescriptor(State state, Gen5DispatchRequest request, uint register, out ulong address, out uint stride, out ulong footprint, out uint word3)
    {
        address = 0;
        stride = 0;
        footprint = 0;
        word3 = 0;
        if (register + 3 > 127)
        {
            return false;
        }

        var scalars = state.Scalars;
        Span<uint> words = stackalloc uint[4];
        for (var word = 0; word < words.Length; word++)
        {
            var scalar = scalars[register + (uint)word];
            if (!scalar.IsConstant)
            {
                return false;
            }

            words[word] = scalar.Constant;
        }

        if (request.NormalizeBuffer is { } normalize && !normalize(words))
        {
            return false;
        }

        var word1 = words[1];
        var records = words[2];
        word3 = words[3];
        address = words[0] | ((ulong)(word1 & 0xFFFF) << 32);
        stride = (word1 >> 16) & 0x3FFF;
        footprint = stride == 0 ? records : (ulong)stride * records;
        return word1 >> 30 == 0 && ((word3 >> 23) & 1) == 0 && word3 >> 30 == 0 && (address & 3) == 0;
    }

    private static bool TryRecordAddress(State state, Gen5EvalInstruction instruction, Value scalarOffset, uint stride, out Value address)
    {
        address = Value.Unknown;
        if (!scalarOffset.IsConstant)
        {
            return false;
        }

        address = Value.Of(unchecked((uint)instruction.OffsetBytes + scalarOffset.Constant));
        if (instruction.IndexEnabled)
        {
            address = Add(address, Multiply(state.Vectors[instruction.VectorAddress], Value.Of(stride)));
        }

        if (instruction.OffsetEnabled)
        {
            address = Add(address, state.Vectors[instruction.VectorAddress + (instruction.IndexEnabled ? 1u : 0u)]);
        }

        return address.Known;
    }

    // This mode bounds the index alone: a store can reach memory behind the records.
    private static bool BoundsIndexOnly(uint word3) => (word3 >> 28 & 3) == 1;

    private static Gen5WriteExtentRefusal Store(State state, Gen5DispatchRequest request, Gen5EvalInstruction instruction, Value scalarOffset, ulong lanes)
    {
        if (!TryDescriptor(state, request, instruction.ScalarResource, out var baseAddress, out var stride, out var footprint, out var word3))
        {
            return Gen5WriteExtentRefusal.Descriptor;
        }

        var format = (word3 >> 12) & 0x7F;
        if (instruction.Formatted && format == 0)
        {
            return Gen5WriteExtentRefusal.None;
        }

        var span = instruction.Formatted ? Gen5StoredElement.WholeBytes(format, instruction.DwordCount) : instruction.DwordCount * sizeof(uint);
        if (span == 0)
        {
            return Gen5WriteExtentRefusal.Descriptor;
        }

        if (!TryRecordAddress(state, instruction, scalarOffset, stride, out var address) ||
            (span < sizeof(uint) ? address.Lane != span || address.Constant % span != 0 : ((address.Lane | address.Constant) & 3) != 0))
        {
            return Gen5WriteExtentRefusal.StoreNotAffine;
        }

        var limit = baseAddress + footprint;
        var fill = StoredWords(state, request, instruction, format, span, address);
        state.StoreWindows.Add((baseAddress, limit));
        if (!InThreadIndex(request, address))
        {
            var run = (ulong)span * request.ThreadsX;
            var last = (ulong)address.Group * (request.GroupsX - 1) + address.Constant + run;
            if (address.Lane != span || lanes != (ulong)request.GroupsX * request.ThreadsX || ((address.Group | (uint)run) & 3) != 0 ||
                last > (ulong)uint.MaxValue + 1)
            {
                return Gen5WriteExtentRefusal.StoreNotAffine;
            }

            if (last > footprint && BoundsIndexOnly(word3))
            {
                return Gen5WriteExtentRefusal.Descriptor;
            }

            state.GroupRuns.Add(new GroupRun(baseAddress + address.Constant, run, address.Group, span, limit, fill));
            return Gen5WriteExtentRefusal.None;
        }

        if (address.Lane > span)
        {
            state.Note(Gen5WriteExtentLoss.Sparse);
        }

        var begin = baseAddress + address.Constant;
        var end = begin + (ulong)address.Lane * (lanes - 1) + span;
        if ((end > limit || end - baseAddress > (ulong)uint.MaxValue + 1) && BoundsIndexOnly(word3))
        {
            return Gen5WriteExtentRefusal.Descriptor;
        }

        if (end - baseAddress > (ulong)uint.MaxValue + 1)
        {
            state.Note(Gen5WriteExtentLoss.OutOfBounds);
            (begin, end) = (baseAddress, limit);
        }

        ClipToRecords(state, request, limit, span, dense: address.Lane == span, ref begin, ref end);
        if (((begin | end) & 3) != 0)
        {
            return Gen5WriteExtentRefusal.StoreNotAffine;
        }

        if (end > begin)
        {
            state.Stores.Add(new Written(begin, end, fill));
        }

        return Gen5WriteExtentRefusal.None;
    }

    private static uint[]? StoredWords(State state, Gen5DispatchRequest request, Gen5EvalInstruction instruction, uint format, uint span, Value address)
    {
        var data = state.Vectors.AsSpan((int)instruction.VectorData, (int)instruction.DwordCount);
        if (data is [{ Form: Form.Alternating, Lane: 1 } alternating] && address.Lane == span && span == sizeof(uint) &&
            InThreadIndex(request, address) && InThreadIndex(request, alternating))
        {
            return Gen5StoredElement.Pattern([alternating.Constant, alternating.Odd]);
        }

        Span<uint> registers = stackalloc uint[data.Length];
        for (var component = 0; component < data.Length; component++)
        {
            if (!data[component].IsConstant)
            {
                return null;
            }

            registers[component] = data[component].Constant;
        }

        var words = instruction.Formatted ? Gen5StoredElement.Pattern(format, registers) : Gen5StoredElement.Pattern(registers);
        return words is { Length: > 1 } && address.Lane != span && address.Lane != 0 ? null : words;
    }

    private static void Load(State state, Gen5DispatchRequest request, Gen5EvalInstruction instruction, Value scalarOffset, IGen5EvaluationMemory memory)
    {
        var vectors = state.Vectors;
        var known = TryDescriptor(state, request, instruction.ScalarResource, out var baseAddress, out var stride, out var footprint, out var word3);
        if (known)
        {
            state.ReadWindows.Add((baseAddress, baseAddress + footprint));
        }
        else
        {
            state.UnknownReadWindow = true;
        }

        var readable = known && (!instruction.Formatted || (instruction.DwordCount == 1 && ((word3 >> 12) & 0x7F) == 20 && (word3 & 7) == 4));
        var index = instruction.IndexEnabled ? vectors[instruction.VectorAddress] : Value.Of(0);
        var offset = instruction.OffsetEnabled ? vectors[instruction.VectorAddress + (instruction.IndexEnabled ? 1u : 0u)] : Value.Of(0);
        var first = unchecked((uint)instruction.OffsetBytes + scalarOffset.Constant + offset.Constant);
        readable &= scalarOffset.IsConstant && offset.IsConstant;
        for (var component = 0u; component < instruction.DwordCount; component++)
        {
            vectors[instruction.VectorData + component] = Value.Unknown;
        }

        if (!readable)
        {
            return;
        }

        if (index.IsConstant)
        {
            for (var component = 0u; component < instruction.DwordCount; component++)
            {
                if (TryReadWord(memory, baseAddress, footprint, unchecked(first + index.Constant * stride) + (ulong)component * sizeof(uint), out var word))
                {
                    vectors[instruction.VectorData + component] = Value.Of(word);
                }
            }
        }
        else if (index.Form == Form.LowBit && instruction.DwordCount == 1 && TryReadWord(memory, baseAddress, footprint, first, out var zero) &&
                 TryReadWord(memory, baseAddress, footprint, unchecked(first + stride), out var one))
        {
            var odd = (index.Constant & 1) != 0;
            vectors[instruction.VectorData] = new Value(Form.Alternating, index.Group, index.Lane, odd ? one : zero, odd ? zero : one);
        }
    }

    private static bool TryReadWord(IGen5EvaluationMemory memory, ulong baseAddress, ulong footprint, ulong offset, out uint word)
    {
        word = 0;
        Span<byte> bytes = stackalloc byte[sizeof(uint)];
        if ((offset & 3) != 0 || offset + sizeof(uint) > footprint || !memory.TryRead(baseAddress + offset, bytes))
        {
            return false;
        }

        word = BinaryPrimitives.ReadUInt32LittleEndian(bytes);
        return true;
    }

    private static void ScalarLoad(State state, Gen5DispatchRequest request, Gen5EvalInstruction instruction, IGen5EvaluationMemory memory)
    {
        var scalars = state.Scalars;
        var dynamic = Value.Of(0);
        if (instruction.DynamicOffsetRegister is { } offsetRegister)
        {
            dynamic = offsetRegister < 128 ? scalars[offsetRegister] : Value.Unknown;
        }

        var count = instruction.DwordCount;
        var address = 0ul;
        var readable = false;
        if (instruction.Op == Gen5EvalOp.ScalarBufferLoad)
        {
            if (TryDescriptor(state, request, instruction.ScalarResource, out var baseAddress, out _, out var size, out _))
            {
                state.ReadWindows.Add((baseAddress, baseAddress + size));
                var start = unchecked(dynamic.Constant + (uint)instruction.OffsetBytes);
                address = baseAddress + start;
                readable = dynamic.IsConstant && (start & 3) == 0 && (ulong)start + (ulong)count * sizeof(uint) <= size;
            }
            else
            {
                state.UnknownReadWindow = true;
            }
        }
        else if (instruction.ScalarResource + 1 < 128 && scalars[instruction.ScalarResource].IsConstant && scalars[instruction.ScalarResource + 1].IsConstant &&
                 dynamic.IsConstant)
        {
            address = (scalars[instruction.ScalarResource].Constant | ((ulong)scalars[instruction.ScalarResource + 1].Constant << 32)) + dynamic.Constant +
                unchecked((ulong)(long)instruction.OffsetBytes);
            readable = (address & 3) == 0 && address >> 48 == 0;
            state.ReadWindows.Add((address, address + (ulong)count * sizeof(uint)));
        }
        else
        {
            state.UnknownReadWindow = true;
        }

        Span<byte> bytes = stackalloc byte[sizeof(uint)];
        for (var component = 0u; component < count; component++)
        {
            var value = !readable ? Value.Unknown
                : memory.TryRead(address + component * sizeof(uint), bytes) ? Value.Of(BinaryPrimitives.ReadUInt32LittleEndian(bytes))
                : Value.Hidden;
            WriteScalar(scalars, instruction.Destination + component, value);
        }
    }

    private static Value Add(Value a, Value b) =>
        a.Known && b.Known ? Value.Linear(unchecked(a.Group + b.Group), unchecked(a.Lane + b.Lane), unchecked(a.Constant + b.Constant)) : Value.Unknown;

    private static Value Subtract(Value a, Value b) =>
        a.Known && b.Known ? Value.Linear(unchecked(a.Group - b.Group), unchecked(a.Lane - b.Lane), unchecked(a.Constant - b.Constant)) : Value.Unknown;

    private static Value Multiply(Value a, Value b)
    {
        if (!a.Known || !b.Known || (!a.IsConstant && !b.IsConstant))
        {
            return Value.Unknown;
        }

        var (linear, factor) = b.IsConstant ? (a, b.Constant) : (b, a.Constant);
        return Value.Linear(unchecked(linear.Group * factor), unchecked(linear.Lane * factor), unchecked(linear.Constant * factor));
    }

    private static Value ShiftLeft(Value value, Value amount) =>
        value.Known && amount.IsConstant ? Multiply(value, Value.Of(1u << (int)(amount.Constant & 31))) : Value.Unknown;

    private static Value ShiftRight(Gen5DispatchRequest request, Value value, Value amount)
    {
        if (!value.Known || !amount.IsConstant)
        {
            return Value.Unknown;
        }

        var shift = (int)(amount.Constant & 31);
        var low = (1u << shift) - 1;
        var lanes = (ulong)value.Lane * (request.ThreadsX - 1);
        if ((value.Group & low) != 0 || (ulong)value.Group * (request.GroupsX - 1) + lanes + value.Constant > uint.MaxValue)
        {
            return Value.Unknown;
        }

        return (value.Lane & low) == 0 ? Value.Linear(value.Group >> shift, value.Lane >> shift, value.Constant >> shift)
            : lanes + (value.Constant & low) <= low ? Value.Linear(value.Group >> shift, 0, value.Constant >> shift)
            : Value.Unknown;
    }

    private static Value And(Gen5DispatchRequest request, Value a, Value b)
    {
        if ((a.IsConstant && a.Constant == 0) || (b.IsConstant && b.Constant == 0))
        {
            return Value.Of(0);
        }

        if (a.IsConstant && b.IsConstant)
        {
            return Value.Of(a.Constant & b.Constant);
        }

        var (linear, mask) = b.IsConstant ? (a, b) : (b, a);
        if (!linear.Known || !mask.IsConstant)
        {
            return Value.Unknown;
        }

        if (mask.Constant == 1)
        {
            return linear with { Form = Form.LowBit };
        }

        var low = mask.Constant;
        return (low & unchecked(low + 1)) == 0 && (linear.Group & low) == 0 && (ulong)linear.Lane * (request.ThreadsX - 1) + (linear.Constant & low) <= low
            ? Value.Linear(0, linear.Lane, linear.Constant & low)
            : Value.Unknown;
    }
}
