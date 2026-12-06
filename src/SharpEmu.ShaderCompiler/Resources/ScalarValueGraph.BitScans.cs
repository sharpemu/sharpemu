// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.ShaderCompiler.Ir;

namespace SharpEmu.ShaderCompiler.Resources;

public sealed partial class ScalarValueGraph
{
    private readonly Dictionary<ScalarValue, uint> _bitScanInstructions = [];

    // Whether targetBlock cannot be reached with selector equal to -1 (0xFFFFFFFF), either because the bit-scan input
    // is guarded against zero before the scan or because every path from the scan to targetBlock branches away on -1.
    internal bool ExcludesNoBitScanResult(ScalarValue selector, int targetBlock)
    {
        if (HasNonZeroBitScanInput(selector))
        {
            return true;
        }

        if (targetBlock < 0 || !_bitScanInstructions.TryGetValue(selector, out var instructionAddress))
        {
            return false;
        }

        var scanBlock = ControlFlow.BlockOf(instructionAddress);
        if (scanBlock < 0 || targetBlock == scanBlock)
        {
            return false;
        }

        var instructions = Program.Instructions;
        if (instructions.Any(static instruction => instruction.Opcode is "SSetpcB64" or "SSwappcB64" or "SRfeB64" or
            "SCbranchJoin" or "SCbranchIFork" or "SCbranchGFork"))
        {
            return false;
        }

        var blockCount = ControlFlow.Blocks.Count;
        var reachableWithoutScan = new bool[blockCount];
        if (scanBlock != 0)
        {
            var entryQueue = new Queue<int>();
            reachableWithoutScan[0] = true;
            entryQueue.Enqueue(0);
            while (entryQueue.TryDequeue(out var current))
            {
                foreach (var successor in ControlFlow.Successors[current])
                {
                    if (successor == scanBlock || reachableWithoutScan[successor])
                    {
                        continue;
                    }

                    if (successor == targetBlock)
                    {
                        return false;
                    }

                    reachableWithoutScan[successor] = true;
                    entryQueue.Enqueue(successor);
                }
            }
        }

        var lastByBlock = new Gen5ShaderInstruction?[blockCount];
        var instructionPcs = new HashSet<uint>(instructions.Count);
        foreach (var instruction in instructions)
        {
            instructionPcs.Add(instruction.Pc);
            var owner = ControlFlow.BlockOf(instruction.Pc);
            if (owner >= 0)
            {
                lastByBlock[owner] = instruction;
            }
        }

        // Rewrite in ShaderResourcePlan.Extract clones loop phis and interns a sibling scan node at the same PC, while
        // BranchConditions keeps the original node built during graph construction.
        var replacements = new Dictionary<ScalarValue, ScalarValue>();
        foreach (var (scanNode, scanPc) in _bitScanInstructions)
        {
            if (scanPc == instructionAddress)
            {
                replacements[scanNode] = Constant(uint.MaxValue);
            }
        }
        var visited = new bool[blockCount];
        var pending = new Queue<int>();
        visited[scanBlock] = true;
        pending.Enqueue(scanBlock);
        var resolver = Gen5IrBranchResolver.Instance;

        while (pending.TryDequeue(out var current))
        {
            if (!reachableWithoutScan[current] && lastByBlock[current] is { } last &&
                resolver.IsConditional(last) && resolver.TryGetBranchTarget(last, out var target) &&
                instructionPcs.Contains(target) && ControlFlow.BlockByStartPc.TryGetValue(target, out var takenBlock) &&
                current + 1 < blockCount && BranchConditions.TryGetValue(last.Pc, out var condition))
            {
                var evaluated = Substitute(condition, replacements, new Dictionary<ScalarValue, ScalarValue>());
                if (evaluated.IsConstant)
                {
                    var feasible = evaluated.Payload != 0 ? takenBlock : current + 1;
                    if (feasible == targetBlock)
                    {
                        return false;
                    }

                    if (!visited[feasible])
                    {
                        visited[feasible] = true;
                        pending.Enqueue(feasible);
                    }

                    continue;
                }
            }

            foreach (var successor in ControlFlow.Successors[current])
            {
                if (successor == targetBlock)
                {
                    return false;
                }

                if (!visited[successor])
                {
                    visited[successor] = true;
                    pending.Enqueue(successor);
                }
            }
        }

        return true;
    }

    internal bool HasNonZeroBitScanInput(ScalarValue selector)
    {
        if (!_bitScanInstructions.TryGetValue(selector, out var instructionAddress) ||
            !ControlFlow.BlockByStartPc.TryGetValue(instructionAddress, out var blockIndex) || blockIndex == 0)
            return false;

        var scan = Program.Instructions.First(instruction => instruction.Pc == instructionAddress);
        if (scan.Sources.Count != 1 || scan.Sources[0].Kind != Gen5OperandKind.ScalarRegister)
            return false;

        var predecessors = ControlFlow.Predecessors[blockIndex];
        if (predecessors.Count == 0) return false;
        foreach (var predecessor in predecessors)
        {
            // The scan must be the guarded fallthrough, with no intervening register or condition write.
            if (predecessor + 1 != blockIndex || ControlFlow.Successors[predecessor].Count != 2)
                return false;
            var range = ControlFlow.Blocks[predecessor];
            var instructions = Program.Instructions
                .Where(instruction => instruction.Pc >= range.StartPc && instruction.Pc < range.EndPc)
                .TakeLast(2).ToArray();
            if (instructions.Length != 2) return false;
            var compare = instructions[0];
            var branch = instructions[1];
            var skipsZero = (compare.Opcode is "SCmpLgU32" or "SCmpLgI32" && branch.Opcode == "SCbranchScc0") ||
                (compare.Opcode is "SCmpEqU32" or "SCmpEqI32" && branch.Opcode == "SCbranchScc1");
            if (!skipsZero || compare.Sources.Count != 2 ||
                branch.Pc + (uint)branch.Words.Count * sizeof(uint) != instructionAddress)
                return false;
            var source = scan.Sources[0];
            if (!(compare.Sources[0] == source && IsZeroOperand(compare.Sources[1])) &&
                !(compare.Sources[1] == source && IsZeroOperand(compare.Sources[0])))
                return false;
        }
        return true;
    }

    private static bool IsZeroOperand(Gen5Operand operand) =>
        operand == Gen5Operand.Source(128) ||
        operand.Kind == Gen5OperandKind.LiteralConstant && operand.Value == 0;
}
