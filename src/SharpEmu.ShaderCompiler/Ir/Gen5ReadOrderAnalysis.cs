// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.ShaderCompiler.Ir;

// The waits that order a read of another thread group's data. On the guest, S_WAITCNT with VMCNT(0) returns once every
// vector memory access of the wave has completed, so a load issued after it reads memory no earlier than a GLC load or a
// returning atomic before it: a group that polls another's status word and then loads its sums reads the sums published
// with that status. The host has no counter; such a wait must be an acquire. Only a hand-over needs it: the value of such a
// read decides a branch with another such read behind it, where the branch leaves a loop that holds the read (a poll that
// spins until the status is set, a walk up a tree that stops at the first arrival) or the value is a returning atomic's
// (a ticket: the last group reads what the others published). A GLC value that only feeds arithmetic, or a word that is
// read, checked and written back, hands nothing over, and its waits stay free. The read may be outstanding on some path
// to the wait (no VMCNT(0) wait since).
// A plain load after the wait may be served from the wave's cache, which the wait does not invalidate, so no guest program
// can read another group's data through it in this order.
public static class Gen5ReadOrderAnalysis
{
    public static IReadOnlySet<uint> AcquireWaits(IReadOnlyList<Gen5ShaderInstruction> instructions)
    {
        var waits = new HashSet<uint>();
        if (instructions.Count == 0 || !instructions.Any(IsOrderedRead))
        {
            return waits;
        }

        if (Gen5VectorObservationAnalysis.BuildSuccessors(instructions) is not { } successors)
        {
            // Without a control-flow graph every vector memory wait may follow such a read.
            foreach (var instruction in instructions.Where(IsVectorMemoryWait)) waits.Add(instruction.Pc);
            return waits;
        }

        // Forward: an ordered read may be outstanding on entry to the instruction.
        var count = instructions.Count;
        var pending = new bool[count];
        var work = new Stack<int>();
        void Reach(int index)
        {
            if (!pending[index]) { pending[index] = true; work.Push(index); }
        }

        for (var index = 0; index < count; index++)
        {
            if (IsOrderedRead(instructions[index])) foreach (var next in successors[index]) Reach(next);
        }

        while (work.Count != 0)
        {
            var index = work.Pop();
            if (IsVectorMemoryWait(instructions[index])) continue;
            foreach (var next in successors[index]) Reach(next);
        }

        // Backward: an ordered read can follow the instruction in the same pass through each loop that holds it (a path
        // without a loop's back edge). The next iteration's poll is not behind a decision: it makes the next one.
        var predecessors = new List<int>[count];
        for (var index = 0; index < count; index++) predecessors[index] = [];
        for (var index = 0; index < count; index++) foreach (var next in successors[index]) predecessors[next].Add(index);
        var backEdges = BackEdges(successors);
        var readAhead = new bool[count];
        for (var index = 0; index < count; index++) if (IsOrderedRead(instructions[index])) work.Push(index);
        while (work.Count != 0)
        {
            var index = work.Pop();
            foreach (var previous in predecessors[index])
            {
                if (readAhead[previous] || backEdges.Contains((previous, index))) continue;
                readAhead[previous] = true;
                work.Push(previous);
            }
        }

        // Forward: the registers (vector registers by byte) that may hold a value derived from an ordered read's result, on
        // entry to each instruction. An instruction that reads such a register passes it on to what it writes; one that reads
        // none clears what it overwrites. A memory read's result is the memory's value, not its address's: only an ordered
        // read's result starts one.
        const int Words = RegisterKeys / 64;
        var reads = new ulong[count * Words];
        var gen = new ulong[count * Words];
        var kill = new ulong[count * Words];
        var ordered = new bool[count];
        var memory = new bool[count];
        for (var index = 0; index < count; index++)
        {
            var instruction = instructions[index];
            foreach (var key in Read(instruction)) reads[index * Words + key / 64] |= 1UL << (key % 64);
            var (generated, killed) = Effects(instruction);
            foreach (var key in generated) gen[index * Words + key / 64] |= 1UL << (key % 64);
            foreach (var key in killed) kill[index * Words + key / 64] |= 1UL << (key % 64);
            ordered[index] = IsOrderedRead(instruction);
            memory[index] = instruction.Encoding is Gen5ShaderEncoding.Mubuf or Gen5ShaderEncoding.Mtbuf or
                Gen5ShaderEncoding.Flat or Gen5ShaderEncoding.Mimg or Gen5ShaderEncoding.Ds or Gen5ShaderEncoding.Smem or
                Gen5ShaderEncoding.Smrd;
        }

        bool Tainted(int index, ReadOnlySpan<ulong> state)
        {
            for (var word = 0; word < Words; word++) if ((state[word] & reads[index * Words + word]) != 0) return true;
            return false;
        }

        ulong[] Flow(Func<int, bool> seed)
        {
            var taint = new ulong[count * Words];
            var queued = new bool[count];
            var output = new ulong[Words];
            for (var index = 0; index < count; index++) if (seed(index)) { queued[index] = true; work.Push(index); }
            while (work.Count != 0)
            {
                var index = work.Pop();
                queued[index] = false;
                var state = taint.AsSpan(index * Words, Words);
                var passes = seed(index) || (!memory[index] && Tainted(index, state));
                for (var word = 0; word < Words; word++)
                {
                    output[word] = passes ? state[word] | gen[index * Words + word] : state[word] & ~kill[index * Words + word];
                }

                foreach (var next in successors[index])
                {
                    var target = taint.AsSpan(next * Words, Words);
                    var grew = false;
                    for (var word = 0; word < Words; word++)
                    {
                        if ((output[word] & ~target[word]) != 0) { target[word] |= output[word]; grew = true; }
                    }

                    if (grew && !queued[next]) { queued[next] = true; work.Push(next); }
                }
            }

            return taint;
        }

        var taint = Flow(index => ordered[index]);
        var atomicTaint = Flow(index => ordered[index] && instructions[index].Opcode.Contains("Atomic", StringComparison.Ordinal));

        // A decision: a branch that reads such a value and has another ordered read after it, where the value is either a
        // returning atomic's (the last group to arrive reads what the others published) or an ordered read's and the branch
        // leaves a loop holding an ordered read (a poll that spins until another group's status is set, or a walk up a tree
        // that stops at the first arrival). The waits before it (back to the nearest VMCNT(0) wait on each path) that an
        // ordered read may still be outstanding at are the acquires: the guest reads behind the decision no earlier than the
        // read that made it. A load's value that decides a branch inside a loop body or after straight-line code (a word read,
        // checked and written back) hands nothing over between groups.
        var component = Components(successors);
        var polls = new HashSet<int>();
        for (var index = 0; index < count; index++)
        {
            if (ordered[index] && successors[index].Any(next => component[next] == component[index])) polls.Add(component[index]);
        }

        var seen = new bool[count];
        for (var index = 0; index < count; index++)
        {
            var next = successors[index];
            var loopExit = polls.Contains(component[index]) && next.Any(target => component[target] != component[index]) &&
                Tainted(index, taint.AsSpan(index * Words, Words));
            var atomicDecision = Tainted(index, atomicTaint.AsSpan(index * Words, Words));
            if (next.Length < 2 || !readAhead[index] || !(loopExit || atomicDecision))
            {
                continue;
            }

            work.Push(index);
            while (work.Count != 0)
            {
                var at = work.Pop();
                foreach (var previous in predecessors[at])
                {
                    if (seen[previous]) continue;
                    seen[previous] = true;
                    if (IsVectorMemoryWait(instructions[previous]))
                    {
                        if (pending[previous]) waits.Add(instructions[previous].Pc);
                        continue;
                    }

                    work.Push(previous);
                }
            }
        }

        return waits;
    }

    // Each group takes a ticket (a returning atomic), publishes GLC words and reads the GLC words of the groups before it:
    // a look-back over packed status words (flag and value in one word, so no read waits on another and no wait is an
    // acquire). What it stores must still reach its other groups.
    public static bool ReadsWhatItPublishes(IReadOnlyList<Gen5ShaderInstruction> instructions) =>
        instructions.Any(static instruction => IsOrderedRead(instruction) && instruction.Opcode.Contains("Atomic", StringComparison.Ordinal)) &&
        instructions.Any(static instruction => IsOrderedRead(instruction) && instruction.Opcode.Contains("Load", StringComparison.Ordinal)) &&
        instructions.Any(static instruction =>
            instruction.Control is Gen5BufferMemoryControl { Glc: true } or Gen5GlobalMemoryControl { Glc: true } &&
            instruction.Opcode.Contains("Store", StringComparison.Ordinal));

    // Strongly connected components of the control-flow graph (iterative Tarjan): instructions of one loop share a number.
    private static int[] Components(int[][] successors)
    {
        var count = successors.Length;
        var component = new int[count];
        var order = new int[count];
        var low = new int[count];
        var onStack = new bool[count];
        Array.Fill(order, -1);
        var stack = new Stack<int>();
        var frames = new Stack<(int Node, int Edge)>();
        var counter = 0;
        var components = 0;
        for (var root = 0; root < count; root++)
        {
            if (order[root] >= 0) continue;
            frames.Push((root, 0));
            order[root] = low[root] = counter++;
            stack.Push(root);
            onStack[root] = true;
            while (frames.Count != 0)
            {
                var (node, edge) = frames.Pop();
                if (edge < successors[node].Length)
                {
                    frames.Push((node, edge + 1));
                    var next = successors[node][edge];
                    if (order[next] < 0)
                    {
                        order[next] = low[next] = counter++;
                        stack.Push(next);
                        onStack[next] = true;
                        frames.Push((next, 0));
                    }
                    else if (onStack[next])
                    {
                        low[node] = Math.Min(low[node], order[next]);
                    }

                    continue;
                }

                if (low[node] == order[node])
                {
                    int member;
                    do
                    {
                        member = stack.Pop();
                        onStack[member] = false;
                        component[member] = components;
                    }
                    while (member != node);
                    components++;
                }

                if (frames.Count != 0)
                {
                    var parent = frames.Peek().Node;
                    low[parent] = Math.Min(low[parent], low[node]);
                }
            }
        }

        return component;
    }

    // The edges that return to an instruction on the depth-first path (a loop's back edges), from every root.
    private static HashSet<(int From, int To)> BackEdges(int[][] successors)
    {
        var count = successors.Length;
        var state = new byte[count]; // 0 unvisited, 1 on the path, 2 done
        var edges = new HashSet<(int, int)>();
        var frames = new Stack<(int Node, int Edge)>();
        for (var root = 0; root < count; root++)
        {
            if (state[root] != 0) continue;
            state[root] = 1;
            frames.Push((root, 0));
            while (frames.Count != 0)
            {
                var (node, edge) = frames.Pop();
                if (edge == successors[node].Length)
                {
                    state[node] = 2;
                    continue;
                }

                frames.Push((node, edge + 1));
                var next = successors[node][edge];
                if (state[next] == 1) edges.Add((node, next));
                else if (state[next] == 0)
                {
                    state[next] = 1;
                    frames.Push((next, 0));
                }
            }
        }

        return edges;
    }

    // Registers as keys: scalar 0-127, SCC, the four bytes of each vector register from 256.
    private const int SccKey = 128;
    private const int VectorKey = 256;
    private const int RegisterKeys = VectorKey + 256 * 4;
    private const int VccLow = 106;
    private const int ExecLow = 126;

    private static readonly HashSet<string> LaneMaskOperations = new(StringComparer.Ordinal)
    {
        "VCndmaskB32", "VAddcU32", "VAddCoCiU32", "VSubbU32", "VSubCoCiU32", "VSubbrevU32", "VSubrevCoCiU32",
    };

    private static void AddScalar(List<int> keys, uint register, uint width)
    {
        for (var offset = 0u; offset < width && register + offset < 128; offset++) keys.Add((int)(register + offset));
    }

    // Bytes [first, first + bytes) of a run of vector registers.
    private static void AddVector(List<int> keys, uint register, uint registers, int first = 0, int bytes = 4)
    {
        for (var offset = 0u; offset < registers && register + offset < 256; offset++)
        {
            for (var b = first; b < first + bytes; b++) keys.Add(VectorKey + (int)(register + offset) * 4 + b);
        }
    }

    // The bytes an SDWA operand select names: BYTE_0-3, WORD_0-1, DWORD.
    private static (int First, int Bytes) SdwaBytes(uint select) =>
        select switch { < 4 => ((int)select, 1), 4 => (0, 2), 5 => (2, 2), _ => (0, 4) };

    private static List<int> Read(Gen5ShaderInstruction instruction)
    {
        var keys = new List<int>();
        var opcode = instruction.Opcode;
        var wide = opcode.Contains("64", StringComparison.Ordinal);
        for (var index = 0; index < instruction.Sources.Count; index++)
        {
            var source = instruction.Sources[index];
            switch (source.Kind)
            {
                case Gen5OperandKind.ScalarRegister:
                    // A lane mask (the select or carry operand of a VALU op) is a register pair.
                    AddScalar(keys, source.Value, wide || (index == 2 && LaneMaskOperations.Contains(opcode)) ? 2u : 1u);
                    break;
                case Gen5OperandKind.VectorRegister:
                    var (first, bytes) = instruction.Control is Gen5SdwaControl sdwa && index < 2
                        ? SdwaBytes(index == 0 ? sdwa.Source0Select : sdwa.Source1Select)
                        : (0, 4);
                    AddVector(keys, source.Value, wide ? 2u : 1u, first, bytes);
                    break;
                case Gen5OperandKind.EncodedConstant when source.Value == 253:
                    keys.Add(SccKey);
                    break;
                case Gen5OperandKind.EncodedConstant when source.Value == 251:
                    AddScalar(keys, VccLow, 2);
                    break;
                case Gen5OperandKind.EncodedConstant when source.Value == 252:
                    AddScalar(keys, ExecLow, 2);
                    break;
            }
        }

        if (opcode is "SCbranchScc0" or "SCbranchScc1" or "SCselectB32" or "SCselectB64" or "SAddcU32" or "SSubbU32")
        {
            keys.Add(SccKey);
        }
        else if (opcode is "SCbranchVccz" or "SCbranchVccnz" ||
                 (instruction.Encoding == Gen5ShaderEncoding.Vop2 && LaneMaskOperations.Contains(opcode)))
        {
            AddScalar(keys, VccLow, 2);
        }
        else if (opcode is "SCbranchExecz" or "SCbranchExecnz")
        {
            AddScalar(keys, ExecLow, 2);
        }

        return keys;
    }

    // What an instruction writes when it reads a tainted value (generated), and what it overwrites in full (killed): an
    // SDWA write that keeps the unselected bytes, a one-component D16 load or a SBitset kills only what it replaces, a
    // 16-bit VALU op (which half it writes is not tracked) kills nothing, a DPP write (which keeps the old value in the
    // lanes whose source row, bank or lane is off) kills no vector register. A write under a partial EXEC still counts as
    // a full overwrite: the lanes it keeps are not followed (see NOTES, ushade1 round 11).
    private static (List<int> Generated, List<int> Killed) Effects(Gen5ShaderInstruction instruction)
    {
        var generated = new List<int>();
        var opcode = instruction.Opcode;
        var killsAll = true;
        var vectorFirst = 0;
        var vectorBytes = 4;
        if (instruction.Control is Gen5SdwaControl { DestinationSelect: not 6, DestinationUnused: 2 } sdwaWrite)
        {
            (vectorFirst, vectorBytes) = SdwaBytes(sdwaWrite.DestinationSelect);
        }
        else if (opcode.Contains("D16", StringComparison.Ordinal) && !opcode.Contains("D16Xy", StringComparison.Ordinal))
        {
            (vectorFirst, vectorBytes) = opcode.Contains("Hi", StringComparison.Ordinal) ? (2, 2) : (0, 2);
        }
        else if (opcode[0] == 'V' && (opcode.Contains("16", StringComparison.Ordinal) || opcode.Contains("Mix", StringComparison.Ordinal)) &&
                 instruction.Control is not Gen5SdwaControl)
        {
            killsAll = false;
        }
        else if (opcode.StartsWith("SBitset", StringComparison.Ordinal))
        {
            killsAll = false;
        }

        // A buffer store's data and a non-returning atomic's operand are listed as destinations but not written.
        var writesVectors = instruction.Control is not Gen5BufferMemoryControl buffer ||
            (!opcode.Contains("Store", StringComparison.Ordinal) && (buffer.Glc || !opcode.Contains("Atomic", StringComparison.Ordinal)));
        var width = instruction.DestinationWidth;
        foreach (var destination in instruction.Destinations)
        {
            if (destination.Kind == Gen5OperandKind.ScalarRegister) AddScalar(generated, destination.Value, width);
            else if (destination.Kind == Gen5OperandKind.VectorRegister && writesVectors)
            {
                AddVector(generated, destination.Value, opcode[0] == 'V' ? width : 1, vectorFirst, vectorBytes);
            }
        }

        if (instruction.Control is Gen5BufferMemoryControl memory && writesVectors)
        {
            AddVector(generated, memory.VectorData, Math.Max(memory.DwordCount, 1), vectorFirst, vectorBytes);
        }

        var scalarDestination = instruction.Control switch
        {
            Gen5Vop3Control { ScalarDestination: { } vop3 } => vop3,
            Gen5SdwaControl { ScalarDestination: { } sdwa } => sdwa,
            _ => instruction.Encoding == Gen5ShaderEncoding.Vopc ||
                 (instruction.Encoding == Gen5ShaderEncoding.Vop2 && (opcode.Contains("Co", StringComparison.Ordinal) ||
                     opcode is "VAddcU32" or "VSubbU32" or "VSubbrevU32"))
                ? (uint)VccLow
                : uint.MaxValue,
        };
        if (opcode.StartsWith("VCmpx", StringComparison.Ordinal)) scalarDestination = ExecLow;
        AddScalar(generated, scalarDestination, 2);
        if (opcode.EndsWith("SaveexecB64", StringComparison.Ordinal) || opcode.EndsWith("SaveexecB32", StringComparison.Ordinal))
        {
            AddScalar(generated, ExecLow, 2);
        }

        if (WritesScc(instruction))
        {
            generated.Add(SccKey);
        }

        return (generated, !killsAll ? []
            : instruction.Control is Gen5DppControl ? generated.Where(key => key < VectorKey).ToList()
            : generated);
    }

    // The scalar ALU ops that set SCC: every compare, most SOP2 ops, and of SOP1 and SOPK only the ones listed. A move, a
    // select, a bit-field mask or a multiply keeps it.
    private static bool WritesScc(Gen5ShaderInstruction instruction)
    {
        var opcode = instruction.Opcode;
        return instruction.Encoding switch
        {
            Gen5ShaderEncoding.Sopc => true,
            Gen5ShaderEncoding.Sop2 => !(opcode.StartsWith("SCselect", StringComparison.Ordinal) ||
                opcode.StartsWith("SBfm", StringComparison.Ordinal) || opcode.StartsWith("SMul", StringComparison.Ordinal) ||
                opcode.StartsWith("SPack", StringComparison.Ordinal) || opcode is "SAddF32" or "SSubF32"),
            Gen5ShaderEncoding.Sop1 => opcode.StartsWith("SNot", StringComparison.Ordinal) ||
                opcode.StartsWith("SWqm", StringComparison.Ordinal) || opcode.StartsWith("SBcnt", StringComparison.Ordinal) ||
                opcode.StartsWith("SQuadmask", StringComparison.Ordinal) || opcode == "SAbsI32" ||
                opcode.Contains("Saveexec", StringComparison.Ordinal),
            Gen5ShaderEncoding.Sopk => opcode.StartsWith("SCmpk", StringComparison.Ordinal) || opcode == "SAddkI32",
            _ => false,
        };
    }

    // A GLC load, or an atomic that returns the value before it (GLC), of a buffer or a global address.
    private static bool IsOrderedRead(Gen5ShaderInstruction instruction) =>
        instruction.Control is Gen5BufferMemoryControl { Glc: true } or Gen5GlobalMemoryControl { Glc: true } &&
        (instruction.Opcode.Contains("Load", StringComparison.Ordinal) ||
         instruction.Opcode.Contains("Atomic", StringComparison.Ordinal));

    // S_WAITCNT with VMCNT(0) (SIMM16 bits 3:0 and 15:14), or S_WAITCNT_VMCNT null, 0.
    private static bool IsVectorMemoryWait(Gen5ShaderInstruction instruction)
    {
        if (instruction.Opcode != "SWaitcnt" || instruction.Words.Count == 0) return false;
        var word = instruction.Words[0];
        return instruction.Encoding switch
        {
            Gen5ShaderEncoding.Sopp => (word & 0xC00F) == 0,
            Gen5ShaderEncoding.Sopk => ((word >> 23) & 0x1F) == 0x18 && ((word >> 16) & 0x7F) == 125 && (word & 0xFFFF) == 0,
            _ => false,
        };
    }
}
