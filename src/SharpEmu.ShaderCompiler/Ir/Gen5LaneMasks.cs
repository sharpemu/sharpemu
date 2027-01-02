// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.ShaderCompiler.Ir;

// A mask value names a set of lanes. Narrowing EXEC makes a child of its old value.
// At a join, the parent must cover the values from every incoming edge.
internal sealed class Gen5LaneMasks
{
    public const int Every = 0;
    public const int Empty = 1;

    private const int Launch = 2;
    private const int Unknown = -1;

    // Registers by key: the SGPRs, then the VGPR lanes. A step names those that can reach EXEC by their place in a state.
    private const int ExecKey = 126;
    private const int SpillKeys = 128;
    private const int Exec = 0;
    private const int Zeros = -2;
    private const int Ones = -3;
    private const int MaxSweeps = 64;

    private enum Operation : byte
    {
        Overwrite,
        Narrow,
        Compare,
        Move,
        Not,
        Wqm,
        And,
        AndNot,
        Or,
        OrNot,
        Xor,
        Either,
        SaveAnd,
        SaveAndNot,
        SaveNotAnd,
        SaveOr,
        SaveOrNot,
        SaveNotOr,
        SaveXor,
        Save,
    }

    private readonly record struct Step(int Index, Operation Operation, int Destination, int Left, int Right, int[] Written);

    private readonly bool _wave32;
    private readonly int[] _entry;
    private readonly int[] _starts;
    private readonly int[] _blockOf;
    private readonly int[][] _blockSuccessors;
    private readonly List<int>[] _blockPredecessors;
    // Per block: the successor its branch only takes while a mask holds a lane or -1, the instruction whose SCC says so or
    // -1 for EXEC itself, and that mask.
    private readonly int[] _laneBranches;
    private readonly int[] _tests;
    private readonly int[] _tested;
    private readonly List<Step>[] _steps;
    private readonly int[]?[] _outs;
    private readonly int[] _exec;
    // The register that selects per lane in a V_CNDMASK, then the mask in it.
    private readonly Dictionary<int, int> _selectors = [];
    private readonly bool[] _makes;
    private readonly Dictionary<(int Value, int Block), bool> _nonEmpty = [];
    private readonly List<(int Value, int Block)> _asked = [];
    // Per value: its parent, the instruction that made it or -1 - block for a join, and the register a join merges.
    private readonly List<int> _parents = [Every, Every, Every];
    private readonly List<int> _origins = [int.MinValue, int.MinValue, int.MinValue];
    private readonly List<int> _joinRegisters = [Unknown, Unknown, Unknown];
    private readonly Dictionary<(int Origin, int Slot), int> _values = [];
    // A value that is its parent without another value: that other value.
    private readonly Dictionary<int, int> _rests = [];
    private readonly List<int> _joins = [];
    private int[] _marks = new int[64];
    private int _mark;
    private bool _changed;
    private bool _cyclic;

    private Gen5LaneMasks(IReadOnlyList<Gen5ShaderInstruction> instructions, int[][] successors,
        Func<int, VectorRegisterSet> vectorWrites, bool wave32, bool launchIsFull)
    {
        _wave32 = wave32;
        var leads = new bool[instructions.Count + 1];
        leads[0] = true;
        for (var index = 0; index < instructions.Count; index++)
        {
            if (Gen5IrBranchResolver.Instance.IsBranch(instructions[index]) || successors[index] is not [var next] || next != index + 1)
            {
                leads[index + 1] = true;
                foreach (var target in successors[index])
                {
                    leads[target] = true;
                }
            }
        }

        var starts = new List<int>();
        _blockOf = new int[instructions.Count];
        for (var index = 0; index < instructions.Count; index++)
        {
            if (leads[index]) starts.Add(index);

            _blockOf[index] = starts.Count - 1;
        }

        _starts = [.. starts, instructions.Count];
        _blockSuccessors = new int[BlockCount][];
        _blockPredecessors = new List<int>[BlockCount];
        _steps = new List<Step>[BlockCount];
        _laneBranches = new int[BlockCount];
        _tests = new int[BlockCount];
        _tested = new int[BlockCount];
        for (var block = 0; block < BlockCount; block++)
        {
            _blockPredecessors[block] = [];
            _steps[block] = [];
        }

        for (var block = 0; block < BlockCount; block++)
        {
            _blockSuccessors[block] = [.. successors[BlockEnd(block) - 1].Select(target => _blockOf[target]).Distinct()];
            foreach (var successor in _blockSuccessors[block])
            {
                _blockPredecessors[successor].Add(block);
            }

            // A conditional branch lists its target, then the next instruction.
            _laneBranches[block] = _blockSuccessors[block] is not [var taken, var next] ? -1
                : instructions[BlockEnd(block) - 1].Opcode switch
                {
                    "SCbranchExecnz" or "SCbranchScc1" => taken,
                    "SCbranchExecz" or "SCbranchScc0" => next,
                    _ => -1,
                };
            _tests[block] = -1;
            _tested[block] = Unknown;
            if (instructions[BlockEnd(block) - 1].Opcode.StartsWith("SCbranchScc", StringComparison.Ordinal))
            {
                var test = BlockEnd(block) - 2;
                while (test > BlockStart(block) && KeepsScc(instructions[test].Opcode))
                {
                    test--;
                }

                _tests[block] = Math.Max(test, BlockStart(block));
            }
        }

        _entry = new int[PlanSteps(instructions, vectorWrites)];
        Array.Fill(_entry, Unknown);
        _entry[Exec] = launchIsFull ? Every : Launch;
        _outs = new int[]?[BlockCount];
        _exec = new int[instructions.Count];
        _makes = new bool[instructions.Count];
    }

    public int BlockCount => _starts.Length - 1;

    public int BlockStart(int block) => _starts[block];

    public int BlockEnd(int block) => _starts[block + 1];

    public IReadOnlyList<int> Successors(int block) => _blockSuccessors[block];

    // The blocks a run can reach, each after the blocks it is reached through, loops aside.
    public IReadOnlyList<int> Order { get; private set; } = [];

    public int ExecAt(int instruction) => _exec[instruction];

    // The lanes that run a V_CNDMASK and take its second source; EXEC when that is all that is known.
    public int SelectedAt(int instruction) =>
        _selectors.TryGetValue(instruction, out var mask) && mask != Unknown && Covers(_exec[instruction], mask) ? mask : _exec[instruction];

    // A first-lane read can use lane zero unless every path proves a nonempty EXEC.
    public bool RunsSomeLane(int instruction)
    {
        _asked.Clear();
        if (NonEmpty(_exec[instruction], _blockOf[instruction], 0))
        {
            return true;
        }

        // What was found by assuming the failed question's answer is unknown again.
        foreach (var question in _asked)
        {
            if (_nonEmpty[question]) _nonEmpty.Remove(question);
        }

        return false;
    }

    private bool NonEmpty(int value, int block, int depth)
    {
        const int maxDepth = 400;
        if (value is Every or Launch)
        {
            return true;
        }

        var origin = _origins[value];
        if (value == Empty || block == 0 || depth == maxDepth || (origin >= BlockStart(block) && origin < BlockEnd(block)))
        {
            return false;
        }

        if (_nonEmpty.TryGetValue((value, block), out var known))
        {
            return known;
        }

        _nonEmpty[(value, block)] = true;
        _asked.Add((value, block));
        foreach (var predecessor in _blockPredecessors[block])
        {
            if (_outs[predecessor] is null)
            {
                continue;
            }

            var before = BeforeJoin(predecessor, block, value);
            if (!(_laneBranches[predecessor] == block && _tested[predecessor] != Unknown && Covers(before, _tested[predecessor])) &&
                !NonEmpty(before, predecessor, depth + 1))
            {
                return _nonEmpty[(value, block)] = false;
            }
        }

        return true;
    }

    // The mask that a branch found empty when it goes to a successor, or Empty.
    public int EmptyOnEdge(int block, int successor) =>
        _laneBranches[block] >= 0 && _laneBranches[block] != successor && _tested[block] != Unknown ? _tested[block] : Empty;

    public bool Makes(int instruction) => _makes[instruction];

    // vectorWrites: the vector registers an instruction may write. launchIsFull: whether no lane that EXEC leaves out at
    // entry can run later. Null when the masks of the program do not settle.
    public static Gen5LaneMasks? Build(IReadOnlyList<Gen5ShaderInstruction> instructions, int[][] successors,
        Func<int, VectorRegisterSet> vectorWrites, bool wave32, bool launchIsFull)
    {
        var masks = new Gen5LaneMasks(instructions, successors, vectorWrites, wave32, launchIsFull);
        return masks.Solve() ? masks : null;
    }

    public bool Covers(int outer, int inner)
    {
        if (outer == Every || inner == Empty)
        {
            return true;
        }

        if (_sets.TryGetValue(inner, out var parts))
        {
            return parts.All(part => Covers(outer, part));
        }

        if (_sets.TryGetValue(outer, out var held))
        {
            return held.Any(part => Covers(part, inner));
        }

        for (var steps = 0; inner != outer; inner = _parents[inner])
        {
            if (inner == Every)
            {
                return false;
            }

            if (++steps > _parents.Count)
            {
                _cyclic = true;
                return false;
            }
        }

        return true;
    }

    // The nearest value in scope that holds the lanes of both.
    public int Union(int left, int right)
    {
        if (left == right || right == Empty) return left;
        if (left == Empty) return right;
        if (_sets.ContainsKey(left) || _sets.ContainsKey(right))
        {
            return SetOf([.. Parts(left), .. Parts(right)]);
        }

        if (_marks.Length < _parents.Count)
        {
            Array.Resize(ref _marks, _parents.Count * 2);
        }

        _mark++;
        for (var steps = 0; left != Every && steps <= _parents.Count; left = _parents[left], steps++)
        {
            _marks[left] = _mark;
        }

        for (var steps = 0; right != Every && steps <= _parents.Count; right = _parents[right], steps++)
        {
            if (_marks[right] == _mark)
            {
                return right;
            }
        }

        return Every;
    }

    // The second arm of an if leaves exactly the lanes of the first arm, and so on through the ifs around it.
    public int Without(int wanted, int mask)
    {
        if (_sets.TryGetValue(wanted, out var parts))
        {
            return SetOf([.. parts.SelectMany(part => Parts(Without(part, mask)))]);
        }

        if (Covers(mask, wanted)) return Empty;

        var left = new List<int>();
        for (var arm = mask; _rests.TryGetValue(arm, out var rest); arm = _parents[arm])
        {
            left.Add(rest);
            if (Covers(_parents[arm], wanted)) return SetOf([.. left]);
        }

        return wanted;
    }

    // Values that name the lanes of several others, for the arms of nested ifs that are still wanted.
    private const int MaxParts = 6;
    private readonly Dictionary<int, int[]> _sets = [];
    private readonly Dictionary<string, int> _setValues = [];

    private int[] Parts(int value) => value == Empty ? [] : _sets.TryGetValue(value, out var parts) ? parts : [value];

    private int SetOf(int[] parts)
    {
        // Both arms of an if are the lanes before it.
        for (var joined = true; joined;)
        {
            parts = [.. parts.Distinct().Where((part, at) => !parts.Distinct().Where((_, other) => other != at)
                .Any(other => Covers(other, part) && !(Covers(part, other) && other > part))).Order()];
            joined = false;
            foreach (var part in parts)
            {
                if (!_rests.TryGetValue(part, out var rest) || !parts.Contains(rest)) continue;
                parts = [.. parts.Where(other => other != part && other != rest), _parents[part]];
                joined = true;
                break;
            }
        }

        if (parts.Length < 2) return parts.Length == 0 ? Empty : parts[0];
        var ancestor = parts.Aggregate(Union);
        if (parts.Length > MaxParts) return ancestor;
        var key = string.Join(',', parts);
        if (!_setValues.TryGetValue(key, out var value))
        {
            value = _parents.Count;
            _setValues.Add(key, value);
            _parents.Add(ancestor);
            _origins.Add(int.MinValue);
            _joinRegisters.Add(Unknown);
            _sets.Add(value, parts);
        }

        return value;
    }

    public int BeforeInstruction(int instruction, int value)
    {
        if (_sets.TryGetValue(value, out var parts))
        {
            return SetOf([.. parts.Select(part => BeforeInstruction(instruction, part))]);
        }

        while (_origins[value] == instruction)
        {
            value = _parents[value];
        }

        return value;
    }

    // Follow a joined value back along the incoming edge.
    public int BeforeJoin(int predecessor, int block, int value) =>
        _sets.TryGetValue(value, out var parts) ? SetOf([.. parts.Select(part => BeforeJoin(predecessor, block, part))])
        : _origins[value] == -1 - block ? _outs[predecessor]![_joinRegisters[value]] : value;

    private bool Solve()
    {
        Order = ReversePostorder();
        for (var sweep = 0; sweep < MaxSweeps && !_cyclic; sweep++)
        {
            _changed = false;
            foreach (var block in Order)
            {
                var state = Enter(block);
                foreach (var step in _steps[block])
                {
                    Run(step, state);
                }

                if (_outs[block] is not { } known || !state.AsSpan().SequenceEqual(known))
                {
                    _outs[block] = state;
                    _changed = true;
                }
            }

            foreach (var join in _joins)
            {
                SetParent(join, JoinParent(join));
            }

            if (!_changed)
            {
                // A loop backedge can disprove an earlier complement.
                _rests.Clear();
                foreach (var block in Order)
                {
                    FillExec(block);
                }

                return !_changed && !_cyclic;
            }
        }

        return false;
    }

    private List<int> ReversePostorder()
    {
        var order = new List<int>(BlockCount);
        var visited = new bool[BlockCount];
        var pending = new Stack<(int Block, int Next)>();
        visited[0] = true;
        pending.Push((0, 0));
        while (pending.TryPop(out var top))
        {
            if (top.Next == _blockSuccessors[top.Block].Length)
            {
                order.Add(top.Block);
                continue;
            }

            pending.Push((top.Block, top.Next + 1));
            var successor = _blockSuccessors[top.Block][top.Next];
            if (!visited[successor])
            {
                visited[successor] = true;
                pending.Push((successor, 0));
            }
        }

        order.Reverse();
        return order;
    }

    private void FillExec(int block)
    {
        var state = Enter(block);
        var steps = _steps[block];
        var next = 0;
        for (var index = BlockStart(block); index < BlockEnd(block); index++)
        {
            _exec[index] = state[Exec];
            if (_selectors.TryGetValue(index, out var selector))
            {
                _selectors[index] = selector == Unknown ? Unknown : state[selector];
            }

            if (next < steps.Count && steps[next].Index == index)
            {
                var step = steps[next++];
                Run(step, state);
                if (_tests[block] == index)
                {
                    // These set SCC when their result holds a lane; the SAVEEXEC forms when the new EXEC does.
                    _tested[block] = step.Operation is >= Operation.SaveAnd ? state[Exec]
                        : step.Operation is >= Operation.Not and <= Operation.Xor && step.Destination >= 0 ? state[step.Destination]
                        : Unknown;
                }
            }
        }

        if (_tests[block] < 0)
        {
            _tested[block] = state[Exec];
        }
    }

    private static bool KeepsScc(string opcode) =>
        opcode.StartsWith('V') || opcode.StartsWith("SMov", StringComparison.Ordinal) || opcode.StartsWith("SLoad", StringComparison.Ordinal) ||
        opcode is "SNop" or "SWaitcnt";

    // What each register holds as the block starts: the value every edge brings, or the join of different ones.
    private int[] Enter(int block)
    {
        if (block != 0 && _blockPredecessors[block] is [var previous] && _outs[previous] is { } incoming)
        {
            return (int[])incoming.Clone();
        }

        var state = new int[_entry.Length];
        var edges = Edges(block);
        for (var register = 0; register < state.Length; register++)
        {
            var join = _values.GetValueOrDefault((-1 - block, register), Unknown);
            int? merged = null;
            var differs = false;
            foreach (var edge in edges)
            {
                var value = edge[register];
                if (value == Unknown)
                {
                    merged = Unknown;
                    break;
                }

                if (value != join)
                {
                    differs |= merged is { } other && other != value;
                    merged = value;
                }
            }

            state[register] = merged is null or Unknown || (join == Unknown && !differs) ? merged ?? join
                : join != Unknown ? join : Make(-1 - block, register, Every);
        }

        return state;
    }

    private List<int[]> Edges(int block)
    {
        var edges = new List<int[]>(_blockPredecessors[block].Count + 1);
        if (block == 0)
        {
            edges.Add(_entry);
        }

        foreach (var predecessor in _blockPredecessors[block])
        {
            if (_outs[predecessor] is { } state)
            {
                edges.Add(state);
            }
        }

        return edges;
    }

    // A loop edge that only narrows this join adds no lanes.
    private int JoinParent(int join)
    {
        var parent = Empty;
        foreach (var edge in Edges(-1 - _origins[join]))
        {
            var value = edge[_joinRegisters[join]];
            if (value == Unknown)
            {
                return Every;
            }

            if (value == Empty || !Covers(join, value))
            {
                parent = Union(parent, value);
            }
        }

        return parent == Empty ? Every : parent;
    }

    private int Make(int origin, int slot, int parent)
    {
        if (!_values.TryGetValue((origin, slot), out var value))
        {
            value = _parents.Count;
            _values.Add((origin, slot), value);
            _parents.Add(parent);
            _origins.Add(origin);
            _joinRegisters.Add(slot);
            _changed = true;
            if (origin < 0) _joins.Add(value);
            else _makes[origin] = true;
        }
        else if (origin >= 0)
        {
            SetParent(value, parent);
        }

        return value;
    }

    private void SetParent(int value, int parent)
    {
        if (_parents[value] != parent)
        {
            _parents[value] = parent;
            _changed = true;
        }
    }

    private void Run(in Step step, int[] state)
    {
        int Value(int operand) => operand switch { >= 0 => state[operand], Zeros => Empty, Ones => Every, _ => Unknown };
        var exec = state[Exec];
        var (index, left, right) = (step.Index, Value(step.Left), Value(step.Right));
        // Slot 0 names a new EXEC, slot 1 a mask in another register.
        var slot = step.Destination == Exec ? 0 : 1;
        var (result, newExec) = step.Operation switch
        {
            Operation.Narrow => (Unknown, Make(index, 0, exec)),
            Operation.Compare => (Make(index, slot, exec), Unknown),
            Operation.Move => (left, Unknown),
            Operation.Not => (AndNot(index, slot, left == Unknown ? Unknown : Every, left), Unknown),
            Operation.Wqm => (left is Every or Empty ? left : Unknown, Unknown),
            Operation.And => (And(index, slot, left, right, exec), Unknown),
            Operation.AndNot => (AndNot(index, slot, left, right), Unknown),
            Operation.Or => (Or(index, slot, left, right), Unknown),
            Operation.OrNot => (OrNot(left, right), Unknown),
            Operation.Xor => (Xor(index, slot, left, right), Unknown),
            Operation.Either => (left == right ? left : OneOf(index, slot, left, right), Unknown),
            Operation.SaveAnd => (exec, And(index, 0, left, exec, exec)),
            Operation.SaveAndNot => (exec, AndNot(index, 0, left, exec)),
            Operation.SaveNotAnd => (exec, AndNot(index, 0, exec, left)),
            Operation.SaveOr => (exec, Or(index, 0, left, exec)),
            Operation.SaveOrNot => (exec, OrNot(left, exec)),
            Operation.SaveNotOr => (exec, OrNot(exec, left)),
            Operation.SaveXor => (exec, Xor(index, 0, left, exec)),
            Operation.Save => (exec, Unknown),
            _ => (Unknown, Unknown),
        };

        foreach (var register in step.Written)
        {
            state[register] = register == Exec ? newExec : Unknown;
        }

        if (step.Destination >= 0)
        {
            state[step.Destination] = result;
        }

        if (state[Exec] == Unknown)
        {
            // Nothing is known about it but its name, which the register it came from shares.
            state[Exec] = Make(index, 0, Every);
            if (step is { Operation: Operation.Move, Left: >= 0 })
            {
                state[step.Left] = state[Exec];
            }
        }
    }

    private int And(int index, int slot, int left, int right, int exec)
    {
        if (left == Unknown || right == Unknown)
        {
            var known = Math.Max(left, right);
            return known is Unknown or Empty ? known : Make(index, slot, known);
        }

        // Of two unrelated masks, the one that holds the running lanes is a saved EXEC: later code returns to it.
        return Covers(left, right) ? right : Covers(right, left) ? left : Make(index, slot, Covers(right, exec) ? right : left);
    }

    private int AndNot(int index, int slot, int left, int right)
    {
        if (left is Unknown or Empty || right == Empty)
        {
            return left;
        }

        if (right != Unknown && Covers(right, left))
        {
            return Empty;
        }

        var value = Make(index, slot, left);
        if (right != Unknown && Covers(left, right))
        {
            _rests[value] = right;
        }

        return value;
    }

    private int Or(int index, int slot, int left, int right) =>
        left == Every || right == Every ? Every
        : left == Unknown || right == Unknown ? Unknown
        : Covers(left, right) ? left
        : Covers(right, left) ? right
        : Make(index, slot, Union(left, right));

    private int OrNot(int left, int right) =>
        left == Every || (left != Unknown && right != Unknown && Covers(left, right)) ? Every : Unknown;

    private int Xor(int index, int slot, int left, int right) =>
        left == Unknown || right == Unknown ? Unknown
        : Covers(left, right) ? AndNot(index, slot, left, right)
        : Covers(right, left) ? AndNot(index, slot, right, left)
        : Make(index, slot, Union(left, right));

    private int OneOf(int index, int slot, int left, int right) =>
        left == Unknown || right == Unknown ? Unknown : Make(index, slot, Union(left, right));

    // Collects the steps of each block. Only the registers whose masks can reach EXEC get a place in a state.
    private int PlanSteps(IReadOnlyList<Gen5ShaderInstruction> instructions, Func<int, VectorRegisterSet> vectorWrites)
    {
        var places = new Dictionary<int, int> { [ExecKey] = Exec };
        var raw = new List<(Step Step, UInt128 Scalars, VectorRegisterSet Vectors)>();
        for (var index = 0; index < instructions.Count; index++)
        {
            var instruction = instructions[index];
            var step = Classify(instruction, index, out var scalars);
            if (instruction.Opcode == "VCndmaskB32")
            {
                var key = instruction.Sources.Count > 2 ? Operand(instruction.Sources[2]) : 106;
                Place(key);
                _selectors[index] = places.GetValueOrDefault(key, Unknown);
            }

            var vectors = _wave32 && step.Destination < SpillKeys ? vectorWrites(index) : default;
            if (scalars != 0 || step.Destination >= 0 || !vectors.IsEmpty)
            {
                raw.Add((step, scalars, vectors));
            }
        }

        void Place(int key)
        {
            if (key >= 0)
            {
                places.TryAdd(key, places.Count);
            }
        }

        for (var known = 0; known != places.Count;)
        {
            known = places.Count;
            for (var at = raw.Count - 1; at >= 0; at--)
            {
                var (step, scalars, _) = raw[at];
                if ((step.Destination >= 0 && places.ContainsKey(step.Destination)) || (scalars >> ExecKey & 1) != 0)
                {
                    Place(step.Left);
                    Place(step.Right);
                }
            }
        }

        var scalarKeys = places.Keys.Where(static key => key < SpillKeys).ToArray();
        var spillKeys = places.Keys.Where(static key => key >= SpillKeys).ToArray();
        foreach (var (step, scalars, vectors) in raw)
        {
            var written = new List<int>();
            foreach (var key in scalars != 0 ? scalarKeys : [])
            {
                if ((scalars >> key & 1) != 0 || (!_wave32 && (scalars >> (key + 1) & 1) != 0))
                {
                    written.Add(places[key]);
                }
            }

            foreach (var key in vectors.IsEmpty ? [] : spillKeys)
            {
                if (vectors.Contains((uint)(key - SpillKeys) / 32))
                {
                    written.Add(places[key]);
                }
            }

            int PlaceOf(int key) => key < 0 ? key : places.GetValueOrDefault(key, Unknown);
            var destination = PlaceOf(step.Destination);
            if (destination >= 0 || written.Count != 0)
            {
                _steps[_blockOf[step.Index]].Add(step with
                {
                    Destination = destination, Left = PlaceOf(step.Left), Right = PlaceOf(step.Right), Written = [.. written],
                });
            }
        }

        return places.Count;
    }

    // What an instruction does to masks, by register key; scalars are the SGPRs it writes.
    private Step Classify(Gen5ShaderInstruction instruction, int index, out UInt128 scalars)
    {
        var opcode = instruction.Opcode;
        var step = new Step(index, Operation.Overwrite, Unknown, Unknown, Unknown, []);
        if (opcode.StartsWith("SMovrel", StringComparison.Ordinal))
        {
            // It writes registers chosen at run time.
            scalars = UInt128.MaxValue;
            return step;
        }

        var wide = Gen5ExecFullAnalysis.IsWide(opcode);
        scalars = Gen5ExecFullAnalysis.WrittenScalars(instruction, wide, _wave32, out var scalarDestination);
        if (instruction.IsDppCompare) return step;
        var sources = instruction.Sources;
        var destination = instruction.Destinations is [{ Kind: Gen5OperandKind.ScalarRegister } listed, ..] ? Key(listed.Value)
            : scalarDestination is { } control ? Key(control) : Unknown;
        if (opcode.StartsWith("VCmpx", StringComparison.Ordinal))
        {
            return step with { Operation = Operation.Narrow };
        }

        if (opcode.StartsWith("VCmp", StringComparison.Ordinal))
        {
            // A compare writes zero to the lanes that do not run it.
            return step with { Operation = Operation.Compare, Destination = instruction.Destinations.Count == 0 && scalarDestination is null ? 106 : destination };
        }

        if (_wave32 && opcode is "VReadlaneB32" or "VWritelaneB32" && sources.Count > 1 &&
            (opcode == "VWritelaneB32" || sources[0].Kind == Gen5OperandKind.VectorRegister) &&
            sources[1] is { Kind: Gen5OperandKind.EncodedConstant, Value: >= 128 and < 160 } lane)
        {
            // An SGPR spilled to a lane, or read back from it.
            int Spill(uint register) => SpillKeys + (int)(register * 32 + lane.Value - 128);
            return opcode == "VWritelaneB32"
                ? step with { Operation = Operation.Move, Destination = Spill(instruction.Destinations[0].Value), Left = Operand(sources[0]) }
                : step with { Operation = Operation.Move, Destination = destination, Left = Spill(sources[0].Value) };
        }

        // A 64-bit operation of a wave32 program works on two registers, and its SCC tells of both: only a move is followed.
        if (scalars == 0 || !opcode.StartsWith('S') || (wide == _wave32 && opcode != "SMovB64") || opcode.Length <= 3 ||
            Mask(opcode[..^3]) is not { } operation)
        {
            return step;
        }

        return step with
        {
            Operation = operation, Destination = destination, Left = Operand(sources[0]), Right = sources.Count > 1 ? Operand(sources[1]) : Unknown,
        };
    }

    private static Operation? Mask(string name) => name switch
    {
        "SMov" => Operation.Move,
        "SNot" => Operation.Not,
        "SWqm" => Operation.Wqm,
        "SAnd" => Operation.And,
        "SAndn2" => Operation.AndNot,
        "SOr" => Operation.Or,
        "SOrn2" => Operation.OrNot,
        "SXor" => Operation.Xor,
        "SCselect" => Operation.Either,
        "SAndSaveexec" => Operation.SaveAnd,
        "SAndn2Saveexec" => Operation.SaveAndNot,
        "SAndn1Saveexec" => Operation.SaveNotAnd,
        "SOrSaveexec" => Operation.SaveOr,
        "SOrn2Saveexec" => Operation.SaveOrNot,
        "SOrn1Saveexec" => Operation.SaveNotOr,
        "SXorSaveexec" => Operation.SaveXor,
        _ when name.EndsWith("Saveexec", StringComparison.Ordinal) => Operation.Save,
        _ => null,
    };

    // An SGPR that can hold a mask, or start the pair of a wave64 mask, which M0 cannot be part of.
    private int Key(uint register) => register == ExecKey || register < (_wave32 ? 124 : 123) ? (int)register : Unknown;

    private int Operand(Gen5Operand operand) => operand switch
    {
        { Kind: Gen5OperandKind.ScalarRegister } => Key(operand.Value),
        { Kind: Gen5OperandKind.EncodedConstant, Value: 128 } => Zeros,
        { Kind: Gen5OperandKind.EncodedConstant, Value: 193 } => Ones,
        _ => Unknown,
    };
}
