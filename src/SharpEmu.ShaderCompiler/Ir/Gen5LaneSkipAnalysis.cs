// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.ShaderCompiler.Ir;

// An EXECZ region can run per lane only when lanes that stay out cannot see its scalar writes,
// and no instruction inside needs those lanes for data, a vote on a whole word or synchronization.
public static class Gen5LaneSkipAnalysis
{
    // The high 128 bits of each register set hold private spill slots and, last, the lanes that EXEC lets run.
    public const int SpillCount = 127;
    private const uint Lanes = 255;
    private const uint Exec = 126;
    // The null register holds nothing; its place stands for SCC.
    private const uint Scc = 125;

    // Each branch maps to the instructions that run in every lane entering its region.
    public static IReadOnlyDictionary<uint, IReadOnlyList<uint>> Analyze(Gen5ShaderProgram program, Gen5VectorObservationPlan guards,
        IReadOnlyDictionary<uint, int> spills, IReadOnlySet<uint> acquires)
    {
        var instructions = program.Instructions;
        var skips = new Dictionary<uint, IReadOnlyList<uint>>();
        if (guards.Masks is not { } masks || !instructions.Any(static instruction => instruction.Opcode == "SCbranchExecz") ||
            instructions.Any(static instruction => instruction.Opcode.StartsWith("SMovreld", StringComparison.Ordinal)) ||
            Gen5VectorObservationAnalysis.BuildSuccessors(instructions) is not { } successors)
        {
            return skips;
        }

        var regions = new Regions(instructions, successors, masks, spills, acquires);
        for (var branch = 0; branch < instructions.Count; branch++)
        {
            if (instructions[branch].Opcode == "SCbranchExecz" && successors[branch] is [var end, _] && regions.CanRunAlone(branch, end))
            {
                skips[instructions[branch].Pc] = [.. Enumerable.Range(branch + 1, end - branch - 1)
                    .Where(index => masks.Covers(masks.ExecAt(index), masks.ExecAt(branch))).Select(index => instructions[index].Pc)];
            }
        }

        return skips;
    }

    private sealed class Regions
    {
        private readonly IReadOnlyList<Gen5ShaderInstruction> _instructions;
        private readonly int[][] _successors;
        // By instruction, the first and the last one that can run right before it, and right behind it.
        private readonly (int First, int Last)[] _before;
        private readonly (int First, int Last)[] _behind;
        private readonly bool[] _needsOtherLanes;
        private readonly Gen5LaneMasks _masks;
        private readonly IReadOnlyDictionary<uint, int> _spills;
        private readonly IReadOnlySet<uint> _acquires;
        // The vector registers that something other than a reload reads.
        private readonly VectorRegisterSet _readAsVectors;
        // Scalar registers and private spill slots written and live on entry.
        private readonly VectorRegisterSet[] _written;
        private readonly VectorRegisterSet[] _live;

        public Regions(IReadOnlyList<Gen5ShaderInstruction> instructions, int[][] successors, Gen5LaneMasks masks,
            IReadOnlyDictionary<uint, int> spills, IReadOnlySet<uint> acquires)
        {
            _instructions = instructions;
            _successors = successors;
            _masks = masks;
            _spills = spills;
            _acquires = acquires;
            _behind = [.. successors.Select(static next => next.Length == 0 ? (-1, int.MaxValue) : (next.Min(), next.Max()))];
            _before = new (int, int)[instructions.Count];
            Array.Fill(_before, (int.MaxValue, -1));
            for (var index = 0; index < instructions.Count; index++)
            {
                foreach (var next in successors[index])
                {
                    _before[next] = (Math.Min(_before[next].First, index), index);
                }
            }

            _readAsVectors = Gen5VectorObservationAnalysis.ReadsOutside(instructions, spills.Keys);
            _needsOtherLanes = [.. Enumerable.Range(0, instructions.Count).Select(NeedsOtherLanes)];
            _written = [.. instructions.Select(Written)];
            _live = FindLive();
        }

        public bool CanRunAlone(int branch, int end)
        {
            if (end <= branch + 1) return false;
            var written = default(VectorRegisterSet);
            for (var index = branch + 1; index < end; index++)
            {
                // Entered at the branch only, and left only for the end; EXEC never gains a lane in between.
                if (_needsOtherLanes[index] || _before[index].First < branch || _before[index].Last >= end || _behind[index].First <= branch ||
                    _behind[index].Last > end || !_masks.Covers(_masks.ExecAt(branch), _masks.ExecAt(index)))
                {
                    return false;
                }

                written = written.Union(_written[index]);
            }

            // The lanes that stayed out miss a wider EXEC. Of a narrower one they only miss the word.
            if (_masks.Covers(_masks.ExecAt(branch), _masks.ExecAt(end))) written = written.Except(default(VectorRegisterSet).With(Lanes));
            // A narrower EXEC may be widened again before the end.
            if (_masks.ExecAt(end) == _masks.ExecAt(branch)) written = written.Except(default(VectorRegisterSet).With(Exec));
            return _live[end].Except(written) == _live[end];
        }

        private bool NeedsOtherLanes(int index)
        {
            var instruction = _instructions[index];
            return _acquires.Contains(instruction.Pc) || Gen5WaveLaneLocalAnalysis.WaitsForTheWavesStores(instruction) ||
                instruction.Opcode is "SBarrier" or "SMemtime" or "SMemrealtime" or "DsAppend" or "DsConsume" ||
                instruction.Control is Gen5DataShareControl { Gds: true } or Gen5Dpp8Control ||
                // It reads the first lane that runs, and lane 0 when none does.
                (instruction.Opcode == "VReadfirstlaneB32" ? !_masks.RunsSomeLane(index)
                    : !IsSpill(instruction) && !Gen5VectorObservationAnalysis.ReadsAcrossLanes(instruction, quads: true).IsEmpty);
        }

        // A lane write reaches a lane that stayed outside too, so nothing but a reload may read the register.
        private bool IsSpill(Gen5ShaderInstruction instruction) =>
            _spills.ContainsKey(instruction.Pc) &&
            (instruction.Opcode == "VReadlaneB32" || !_readAsVectors.Contains(instruction.Destinations[0].Value));

        private VectorRegisterSet Written(Gen5ShaderInstruction instruction)
        {
            var opcode = instruction.Opcode;
            var written = new VectorRegisterSet(
                Gen5ExecFullAnalysis.WrittenScalars(instruction, Gen5ExecFullAnalysis.IsWide(opcode), wave32: true, out _), 0)
                .Except(default(VectorRegisterSet).With(Scc));
            written = opcode == "VWritelaneB32" && _spills.TryGetValue(instruction.Pc, out var slot) ? written.With((uint)(128 + slot))
                : written.Contains(Exec) ? written.With(Lanes) : written;
            return Gen5WaveLaneLocalAnalysis.WritesScc(opcode) ? written.With(Scc) : written;
        }

        private VectorRegisterSet[] FindLive()
        {
            var read = new VectorRegisterSet[_instructions.Count];
            for (var index = 0; index < read.Length; index++)
            {
                var instruction = _instructions[index];
                var ignoresExec = instruction.Encoding is <= Gen5ShaderEncoding.Smem || instruction.Opcode is "VReadlaneB32" or "VWritelaneB32";
                read[index] = instruction.Opcode == "VReadlaneB32" && _spills.TryGetValue(instruction.Pc, out var slot)
                    ? default(VectorRegisterSet).With((uint)(128 + slot))
                    : new VectorRegisterSet(Gen5WaveLaneLocalAnalysis.ReadScalars(instruction), 0);
                read[index] = ignoresExec ? read[index] : read[index].With(Lanes);
            }

            var live = new VectorRegisterSet[_instructions.Count];
            for (var changed = true; changed;)
            {
                changed = false;
                for (var index = live.Length - 1; index >= 0; index--)
                {
                    var before = default(VectorRegisterSet);
                    foreach (var successor in _successors[index])
                    {
                        before = before.Union(live[successor]);
                    }

                    // Scalar code and spills read for whatever reads their result, as every vector instruction does with EXEC.
                    var matters = _written[index].Contains(Exec) || before.Except(_written[index]) != before ||
                        !(_instructions[index].Encoding is Gen5ShaderEncoding.Sop1 or Gen5ShaderEncoding.Sop2 || IsSpill(_instructions[index]));
                    before = before.Except(_written[index]);
                    before = matters ? before.Union(read[index]) : before;
                    changed |= before != live[index];
                    live[index] = before;
                }
            }

            return live;
        }
    }
}
