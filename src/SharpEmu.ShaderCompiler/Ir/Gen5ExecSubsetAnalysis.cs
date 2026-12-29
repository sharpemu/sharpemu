// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.ShaderCompiler.Ir;

// Whether every lane that runs an instruction also ran an earlier one: on every path from the earlier instruction's
// last run, EXEC stays a subset of the EXEC the earlier one ran with. A vector register the earlier instruction wrote
// then holds that value in every lane the later one can read, even when EXEC was partial at the write.
// EXEC stays a subset through V_CMPX, S_AND/S_ANDN2 with a subset as the kept operand, S_OR of two subsets,
// S_AND_SAVEEXEC and S_ANDN1_SAVEEXEC, and moves of an SGPR that holds a subset; any other EXEC write loses it. An
// SGPR holds a subset when it was copied from a subset after the earlier instruction, or from EXEC before it while
// EXEC did not change since: a waterfall loop that restores EXEC from such a copy keeps the relation.
public sealed class Gen5ExecSubsetAnalysis
{
    private const uint ExecLow = 126;
    private const uint M0 = 124;

    private readonly struct State(bool reached, bool holds, UInt128 copies)
    {
        public readonly bool Reached = reached;
        // EXEC is a subset of the earlier instruction's EXEC (equal to the current EXEC for the copy analysis).
        public readonly bool Holds = holds;
        // SGPRs 0..123 holding such a subset (an exact copy of the current EXEC for the copy analysis).
        public readonly UInt128 Copies = copies;

        public static State Meet(State left, State right) =>
            !left.Reached ? right
            : !right.Reached ? left
            : new State(true, left.Holds && right.Holds, left.Copies & right.Copies);

        public bool SameAs(State other) => Reached == other.Reached && Holds == other.Holds && Copies == other.Copies;
    }

    private readonly IReadOnlyList<Gen5ShaderInstruction> _instructions;
    private readonly Dictionary<uint, int> _indexByPc = [];
    private readonly bool _wave32;
    private readonly bool _valid = true;
    // The SGPRs that equal EXEC when each instruction starts, or null when the program cannot be followed.
    private State[]? _equal;
    private bool _equalSolved;
    // Earlier instruction index -> whether each instruction starts with EXEC a subset of its EXEC.
    private readonly Dictionary<int, bool[]?> _subsets = [];

    public Gen5ExecSubsetAnalysis(Gen5ShaderProgram program, bool wave32)
    {
        _instructions = program.Instructions;
        _wave32 = wave32;
        for (var index = 0; index < _instructions.Count; index++)
        {
            if (_instructions[index].Opcode is "SSetpcB64" or "SSwappcB64" or "SRfeB64")
            {
                _valid = false;
                return;
            }

            _indexByPc[_instructions[index].Pc] = index;
        }
    }

    // True when every lane active as the instruction at laterPc starts was active when the one at earlierPc last ran.
    public bool Covers(uint earlierPc, uint laterPc)
    {
        if (!_valid || !_indexByPc.TryGetValue(earlierPc, out var earlier) || !_indexByPc.TryGetValue(laterPc, out var later))
        {
            return false;
        }

        if (!_equalSolved)
        {
            _equal = Solve(0, new State(true, true, 0), pinSeed: false, TransferEqual);
            _equalSolved = true;
        }

        if (_equal is null || !_equal[earlier].Reached)
        {
            return false;
        }

        if (!_subsets.TryGetValue(earlier, out var subsets))
        {
            var states = Solve(earlier, new State(true, true, _equal[earlier].Copies), pinSeed: true, TransferSubset);
            subsets = states?.Select(state => state.Reached && state.Holds).ToArray();
            _subsets[earlier] = subsets;
        }

        return subsets is not null && subsets[later];
    }

    // The state each instruction starts with. A pinned seed keeps its state: a path back to it starts a new run, whose
    // EXEC the later instructions compare against.
    private State[]? Solve(int seed, State seedState, bool pinSeed, Func<Gen5ShaderInstruction, State, State> transfer)
    {
        var states = new State[_instructions.Count];
        states[seed] = seedState;
        var pending = new Queue<int>();
        var queued = new bool[_instructions.Count];
        pending.Enqueue(seed);
        queued[seed] = true;
        while (pending.TryDequeue(out var index))
        {
            queued[index] = false;
            var instruction = _instructions[index];
            var output = transfer(instruction, states[index]);
            if (Gen5IrBranchResolver.IsTerminator(instruction))
            {
                continue;
            }

            if (Gen5IrBranchResolver.Instance.TryGetBranchTarget(instruction, out var targetPc))
            {
                if (!_indexByPc.TryGetValue(targetPc, out var target))
                {
                    // A branch out of the decoded range.
                    return null;
                }

                Flow(target, output);
                if (Gen5IrBranchResolver.IsUnconditionalBranch(instruction))
                {
                    continue;
                }
            }

            if (index + 1 < _instructions.Count)
            {
                Flow(index + 1, output);
            }
        }

        return states;

        void Flow(int successor, State output)
        {
            if (pinSeed && successor == seed)
            {
                return;
            }

            var merged = State.Meet(states[successor], output);
            if (!merged.SameAs(states[successor]))
            {
                states[successor] = merged;
                if (!queued[successor])
                {
                    queued[successor] = true;
                    pending.Enqueue(successor);
                }
            }
        }
    }

    // Tracks the SGPRs that hold an exact copy of the current EXEC.
    private State TransferEqual(Gen5ShaderInstruction instruction, State input)
    {
        if (!input.Reached)
        {
            return input;
        }

        var opcode = instruction.Opcode;
        if (opcode.StartsWith("SMovrel", StringComparison.Ordinal))
        {
            return new State(true, true, 0);
        }

        var wide = Gen5ExecFullAnalysis.IsWide(opcode);
        var written = Gen5ExecFullAnalysis.WrittenScalars(instruction, wide, _wave32, out var scalarDestination);
        var copies = input.Copies & ~written;
        if (WritesExec(written))
        {
            // S_MOV EXEC, s: s now holds EXEC.
            copies = 0;
            if (IsOnlyExecDestination(instruction, scalarDestination) && Fits(wide) && opcode is "SMovB64" or "SMovB32" &&
                instruction.Sources is [{ Kind: Gen5OperandKind.ScalarRegister } source] && CanHold(source.Value))
            {
                copies = Mask(source.Value);
            }
        }
        else if (opcode is "SMovB64" or "SMovB32" && Fits(wide) && scalarDestination is null &&
                 instruction.Destinations is [{ Kind: Gen5OperandKind.ScalarRegister } destination] && CanHold(destination.Value) &&
                 instruction.Sources.Count == 1 && IsCopy(instruction.Sources[0], input.Copies, execHolds: true))
        {
            copies |= Mask(destination.Value);
        }

        return new State(true, true, copies);
    }

    // Tracks whether EXEC, and which SGPRs, hold a subset of the earlier instruction's EXEC.
    private State TransferSubset(Gen5ShaderInstruction instruction, State input)
    {
        if (!input.Reached)
        {
            return input;
        }

        var opcode = instruction.Opcode;
        if (opcode.StartsWith("SMovrel", StringComparison.Ordinal))
        {
            return new State(true, false, 0);
        }

        var holds = input.Holds;
        var wide = Gen5ExecFullAnalysis.IsWide(opcode);
        var written = Gen5ExecFullAnalysis.WrittenScalars(instruction, wide, _wave32, out var scalarDestination);
        var copies = input.Copies & ~written;
        var sources = instruction.Sources;
        bool Subset(int source) => source < sources.Count && IsCopy(sources[source], input.Copies, holds);
        if (WritesExec(written))
        {
            if (opcode.StartsWith("VCmpx", StringComparison.Ordinal) && !instruction.IsDppCompare)
            {
                // The compare writes zero to the lanes that were inactive.
                return new State(true, holds, copies);
            }

            if (opcode.Contains("Saveexec", StringComparison.Ordinal))
            {
                // The destination receives EXEC from before the instruction.
                if (holds && Fits(wide) && instruction.Destinations is [{ Kind: Gen5OperandKind.ScalarRegister } saved, ..] &&
                    CanHold(saved.Value))
                {
                    copies |= Mask(saved.Value);
                }

                var keeps = Fits(wide) && opcode switch
                {
                    "SAndSaveexecB64" or "SAndSaveexecB32" => holds || Subset(0),
                    "SAndn1SaveexecB64" or "SAndn1SaveexecB32" => holds,
                    "SAndn2SaveexecB64" or "SAndn2SaveexecB32" => Subset(0),
                    _ => false,
                };
                return new State(true, keeps, copies);
            }

            var moved = IsOnlyExecDestination(instruction, scalarDestination) && Fits(wide) && opcode switch
            {
                "SMovB64" or "SMovB32" when sources.Count == 1 => Subset(0),
                "SAndB64" or "SAndB32" when sources.Count == 2 => Subset(0) || Subset(1),
                "SAndn2B64" or "SAndn2B32" when sources.Count == 2 => Subset(0),
                "SOrB64" or "SOrB32" when sources.Count == 2 => Subset(0) && Subset(1),
                _ => false,
            };
            return new State(true, moved, copies);
        }

        if (Fits(wide) && scalarDestination is null &&
            instruction.Destinations is [{ Kind: Gen5OperandKind.ScalarRegister } destination] && CanHold(destination.Value))
        {
            var copied = opcode switch
            {
                "SMovB64" or "SMovB32" when sources.Count == 1 => Subset(0),
                "SAndB64" or "SAndB32" when sources.Count == 2 => Subset(0) || Subset(1),
                "SAndn2B64" or "SAndn2B32" when sources.Count == 2 => Subset(0),
                _ => false,
            };
            if (copied)
            {
                copies |= Mask(destination.Value);
            }
        }

        return new State(true, holds, copies);
    }

    private static bool WritesExec(UInt128 written) =>
        (written & (Gen5ExecFullAnalysis.Bit(ExecLow) | Gen5ExecFullAnalysis.Bit(ExecLow + 1))) != 0;

    private static bool IsOnlyExecDestination(Gen5ShaderInstruction instruction, uint? scalarDestination) =>
        scalarDestination is null && instruction.Destinations is [{ Kind: Gen5OperandKind.ScalarRegister, Value: ExecLow }];

    // A wave64 EXEC spans an SGPR pair, which only 64-bit operations move whole; a wave32 EXEC is the low SGPR.
    private bool Fits(bool wide) => _wave32 || wide;

    private bool CanHold(uint register) => _wave32 ? register < M0 : register + 1 < M0;

    private UInt128 Mask(uint register) =>
        _wave32 ? Gen5ExecFullAnalysis.Bit(register) : Gen5ExecFullAnalysis.Bit(register) | Gen5ExecFullAnalysis.Bit(register + 1);

    // True when the operand is EXEC while execHolds, or an SGPR (pair) recorded in copies.
    private bool IsCopy(Gen5Operand operand, UInt128 copies, bool execHolds)
    {
        if (operand.Kind != Gen5OperandKind.ScalarRegister)
        {
            return false;
        }

        if (operand.Value == ExecLow)
        {
            return execHolds;
        }

        if (!CanHold(operand.Value))
        {
            return false;
        }

        var mask = Mask(operand.Value);
        return (copies & mask) == mask;
    }
}
