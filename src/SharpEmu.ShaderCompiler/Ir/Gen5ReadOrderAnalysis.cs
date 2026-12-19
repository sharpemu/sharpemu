// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.ShaderCompiler.Ir;

// The waits that order a read of another thread group's data. On the guest, S_WAITCNT with VMCNT(0) returns once every
// vector memory access of the wave has completed, so a load issued after it reads memory no earlier than a GLC load or a
// returning atomic before it: a group that polls another's status word and then loads its sums reads the sums published
// with that status. The host has no counter; such a wait must be an acquire. A wait is one when a GLC load or a returning
// atomic may still be outstanding on some path to it (no VMCNT(0) wait since) and another such read can follow it. A plain
// load after the wait may be served from the wave's cache, which the wait does not invalidate, so no guest program can read
// another group's data through it in this order.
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

        // Backward: an ordered read can follow the instruction.
        var predecessors = new List<int>[count];
        for (var index = 0; index < count; index++) predecessors[index] = [];
        for (var index = 0; index < count; index++) foreach (var next in successors[index]) predecessors[next].Add(index);
        var readAhead = new bool[count];
        for (var index = 0; index < count; index++)
        {
            if (!IsOrderedRead(instructions[index])) continue;
            foreach (var previous in predecessors[index])
            {
                if (!readAhead[previous]) { readAhead[previous] = true; work.Push(previous); }
            }
        }

        while (work.Count != 0)
        {
            var index = work.Pop();
            foreach (var previous in predecessors[index])
            {
                if (!readAhead[previous]) { readAhead[previous] = true; work.Push(previous); }
            }
        }

        for (var index = 0; index < count; index++)
        {
            if (pending[index] && readAhead[index] && IsVectorMemoryWait(instructions[index])) waits.Add(instructions[index].Pc);
        }

        return waits;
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
