// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.ShaderCompiler;

namespace SharpEmu.ShaderCompiler.Vulkan;

public static partial class Gen5SpirvTranslator
{
    private sealed partial class CompilationContext
    {
        // A row reduction (MIN, MAX, OR, AND, XOR or ADD) computed with a DPP scan and read at the end of a row:
        //   S_AND_B32 mask, x, entry            entry holds a subset of the entry EXEC (IsEntryExecSubset), or the entry
        //                                       EXEC read back from where the shader spilled it (IsSpilledEntryExec)
        //   S_ORN2_SAVEEXEC_B32 saved, x        EXEC = x | ~EXEC, every lane (x holds EXEC)
        //   V_CNDMASK_B32 v, identity, value, mask   (VOP3)
        //   V_<op> v, v, v                      DPP row_shr:1, 2, 4 and 8, full masks, FI and BOUND_CTRL clear
        //   [S_MOV_B32 exec_lo, saved]
        //   V_READLANE_B32 s, v, 15 and/or V_READLANE_B32 s, v, 31
        // The wave64 form (the _B64 scalar operations) may combine the two rows of each half before the reads,
        //   V_PERMLANEX16_B32 t, v, -1, -1      every lane reads lane 15 of the other row of its half
        //   V_<op> v, v, t
        // and then reads lanes 31 and 63: the operation over lanes 0-31 and over lanes 32-63.
        // On the PS5 every lane of the wave exists, and V_CNDMASK gives each lane outside mask the identity, so lane 15 (31)
        // holds the operation over row 0 (1). A host subgroup can lack invocations (a fragment warp that is not full), and
        // a scan step that reads a missing lane also loses what that lane carries from the step before (row_shr:2 of
        // lane 5 reads lane 3, which holds lanes 2 and 3 after row_shr:1). Each read is replaced by a subgroup reduction
        // of the V_CNDMASK result over the rows it covers, the other rows taking the identity. mask selects only lanes of
        // the entry EXEC, so a lane missing from the host subgroup takes the identity on the PS5 too and leaving it out
        // changes nothing. A wave64 translated as wave32 has no lanes 32-63: a read of that half is the identity.
        // The scan itself is emitted unchanged.
        private readonly record struct WaveReduction(int CndmaskIndex, uint Vector, SpirvOp Operation, uint Identity, uint Rows);

        // VCC_LO: SGPRs from here on (VCC, trap registers, M0, NULL, EXEC) are written by instructions that do not name them.
        private const uint FirstSpecialScalarRegister = 106;

        private readonly Dictionary<int, uint> _waveReductionValues = new();

        // The reductions of a block by instruction index: the V_CNDMASK (Row -1) and each replaced V_READLANE. Null when the
        // block has none or the host subgroup cannot compute them (one host subgroup must be one guest wave32).
        private Dictionary<int, WaveReduction>? FindWaveReductions(ShaderBlock block)
        {
            if (!_request.SubgroupArithmetic || _waveLaneCount != 32 || _pairedLanes || _pairedMeshLanes ||
                _subgroupInvocationIdInput == 0 || _waveLowering is not NativeWave32Lowering)
            {
                return null;
            }

            Dictionary<int, WaveReduction>? found = null;
            for (var index = block.StartIndex; index < block.EndIndex; index++)
            {
                TryMatchWaveReduction(block, index, ref found);
            }

            return found;
        }

        // After the instruction at index was emitted: keeps a V_CNDMASK result, or replaces a row read.
        private void ApplyWaveReduction(Dictionary<int, WaveReduction> reductions, int index)
        {
            if (!reductions.TryGetValue(index, out var reduction))
            {
                return;
            }

            if (reduction.Rows == 0)
            {
                _waveReductionValues[reduction.CndmaskIndex] = LoadV(reduction.Vector);
                return;
            }

            if (!_waveReductionValues.TryGetValue(reduction.CndmaskIndex, out var value))
            {
                return;
            }

            var destination = _request.Program.Instructions[index].Destinations[0].Value;
            if ((reduction.Rows & 3) == 0)
            {
                StoreS(destination, UInt(reduction.Identity));
                return;
            }

            var inRows = IsNotZero(BitwiseAnd(
                ShiftLeftLogical(UInt(1), ShiftRightLogical(GuestWaveLane(), UInt(4))),
                UInt(reduction.Rows)));
            var contribution = _module.AddInstruction(SpirvOp.Select, _uintType, inRows, value, UInt(reduction.Identity));
            _module.AddCapability(SpirvCapability.GroupNonUniform);
            _module.AddCapability(SpirvCapability.GroupNonUniformArithmetic);
            StoreS(destination, _module.AddInstruction(reduction.Operation, _uintType, UInt(3), 0u, contribution));
        }

        // index names the S_ORN2_SAVEEXEC_B32 (_B64) of a reduction.
        private void TryMatchWaveReduction(ShaderBlock block, int index, ref Dictionary<int, WaveReduction>? found)
        {
            var instructions = _request.Program.Instructions;
            var saveexec = instructions[index];
            var wave64 = saveexec.Opcode == "SOrn2SaveexecB64";
            if (saveexec.Opcode is not ("SOrn2SaveexecB32" or "SOrn2SaveexecB64") ||
                saveexec.Destinations is not [{ Kind: Gen5OperandKind.ScalarRegister } saved] ||
                saveexec.Sources is not [{ Kind: Gen5OperandKind.ScalarRegister } execSource] ||
                !HoldsExec(block, index, execSource.Value))
            {
                return;
            }

            var at = index + 1;
            while (at < block.EndIndex && instructions[at].Opcode is "SWaitcnt" or "SNop") at++;
            // The VOP3 form, whose mask is a named SGPR: the VOP2 form reads VCC, which compares and carries write unnamed.
            if (at >= block.EndIndex ||
                instructions[at] is not { Opcode: "VCndmaskB32" } cndmask ||
                cndmask.Destinations is not [{ Kind: Gen5OperandKind.VectorRegister } scanned] ||
                cndmask.Sources is not [var identitySource, _, { Kind: Gen5OperandKind.ScalarRegister } mask] ||
                cndmask.Control is not Gen5Vop3Control { AbsoluteMask: 0, NegateMask: 0, OutputModifier: 0, Clamp: false } ||
                !TryGetConstantOperand(identitySource, out var identity) ||
                !SelectsEntryLanes(block, at, mask.Value))
            {
                return;
            }

            var cndmaskIndex = at;
            var vector = scanned.Value;
            string? scan = null;
            foreach (var shift in new uint[] { 1, 2, 4, 8 })
            {
                if (++at >= block.EndIndex ||
                    instructions[at] is not { Control: Gen5DppControl dpp } step ||
                    dpp is not { FetchInactive: false, BoundControl: false, AbsoluteMask: 0, NegateMask: 0, BankMask: 15, RowMask: 15 } ||
                    dpp.Control != 0x110 + shift ||
                    step.Destinations is not [{ Kind: Gen5OperandKind.VectorRegister } written] || written.Value != vector ||
                    step.Sources is not [{ Kind: Gen5OperandKind.VectorRegister } left, { Kind: Gen5OperandKind.VectorRegister } right] ||
                    left.Value != vector || right.Value != vector ||
                    (scan ??= step.Opcode) != step.Opcode)
                {
                    return;
                }
            }

            var (operation, expectedIdentity) = scan switch
            {
                "VMaxU32" => (SpirvOp.GroupNonUniformUMax, 0u),
                "VMinU32" => (SpirvOp.GroupNonUniformUMin, uint.MaxValue),
                "VMaxI32" => (SpirvOp.GroupNonUniformSMax, 0x8000_0000u),
                "VMinI32" => (SpirvOp.GroupNonUniformSMin, 0x7FFF_FFFFu),
                "VOrB32" => (SpirvOp.GroupNonUniformBitwiseOr, 0u),
                "VAndB32" => (SpirvOp.GroupNonUniformBitwiseAnd, uint.MaxValue),
                "VXorB32" => (SpirvOp.GroupNonUniformBitwiseXor, 0u),
                "VAddU32" => (SpirvOp.GroupNonUniformIAdd, 0u),
                _ => (default(SpirvOp), 1u),
            };
            if (operation == default || identity != expectedIdentity)
            {
                return;
            }

            at++;
            var halves = wave64 && IsRowExchange(block, at, vector, scan!);
            if (halves)
            {
                at += 2;
            }

            if (at < block.EndIndex && instructions[at] is { Opcode: "SMovB32" or "SMovB64" } restore &&
                restore.Destinations is [{ Kind: Gen5OperandKind.ScalarRegister, Value: 126 }] &&
                restore.Sources is [{ Kind: Gen5OperandKind.ScalarRegister } restored] && restored.Value == saved.Value)
            {
                at++;
            }

            // Each read covers its row (a bit per row of 16 lanes), or its half once the rows of each half are combined.
            var reads = new List<(int Index, uint Rows)>();
            for (; at < block.EndIndex && reads.Count < (wave64 ? 4 : 2); at++)
            {
                if (instructions[at] is not { Opcode: "VReadlaneB32" } readlane ||
                    readlane.Destinations is not [{ Kind: Gen5OperandKind.ScalarRegister }] ||
                    readlane.Sources.Count < 2 ||
                    readlane.Sources[0] is not { Kind: Gen5OperandKind.VectorRegister } source || source.Value != vector ||
                    !TryGetGuestLane(readlane.Sources[1], out var lane) || (lane & 15) != 15 || lane >= (wave64 ? 64u : 32u))
                {
                    break;
                }

                var rows = halves ? 3u << (int)(lane >> 5 << 1) : 1u << (int)(lane >> 4);
                if (reads.Exists(read => read.Rows == rows))
                {
                    break;
                }

                reads.Add((at, rows));
            }

            if (reads.Count == 0)
            {
                return;
            }

            found ??= new Dictionary<int, WaveReduction>();
            found[cndmaskIndex] = new WaveReduction(cndmaskIndex, vector, operation, identity, 0);
            foreach (var (readIndex, rows) in reads)
            {
                found[readIndex] = new WaveReduction(cndmaskIndex, vector, operation, identity, rows);
            }
        }

        // V_PERMLANEX16_B32 t, v, -1, -1 (every lane reads lane 15 of the other row of its half; FI and BOUND_CTRL do
        // not matter with every lane on) followed by V_<scan> v, v, t in either order.
        private bool IsRowExchange(ShaderBlock block, int at, uint vector, string scan)
        {
            var instructions = _request.Program.Instructions;
            if (at + 1 >= block.EndIndex ||
                instructions[at] is not { Opcode: "VPermlanex16B32" } exchange ||
                exchange.Destinations is not [{ Kind: Gen5OperandKind.VectorRegister } exchanged] || exchanged.Value == vector ||
                exchange.Sources is not [{ Kind: Gen5OperandKind.VectorRegister } exchangeSource, var low, var high] ||
                exchangeSource.Value != vector ||
                !TryGetConstantOperand(low, out var lowSelect) || lowSelect != uint.MaxValue ||
                !TryGetConstantOperand(high, out var highSelect) || highSelect != uint.MaxValue ||
                exchange.Control is not Gen5Vop3Control { AbsoluteMask: 0, NegateMask: 0, OutputModifier: 0, Clamp: false } ||
                instructions[at + 1] is not { Control: null } combine || combine.Opcode != scan ||
                combine.Destinations is not [{ Kind: Gen5OperandKind.VectorRegister } combined] || combined.Value != vector ||
                combine.Sources is not [{ Kind: Gen5OperandKind.VectorRegister } left, { Kind: Gen5OperandKind.VectorRegister } right])
            {
                return false;
            }

            return left.Value == vector && right.Value == exchanged.Value ||
                   left.Value == exchanged.Value && right.Value == vector;
        }

        // The lane a V_READLANE selects, 0-63 (TryGetFixedLane folds it into the translated wave size).
        private static bool TryGetGuestLane(Gen5Operand operand, out uint lane)
        {
            lane = operand.Value;
            if (operand.Kind == Gen5OperandKind.EncodedConstant && operand.Value is >= 128 and <= 192)
            {
                lane -= 128;
            }
            else if (operand.Kind == Gen5OperandKind.EncodedConstant && operand.Value is >= 193 and <= 208)
            {
                lane = unchecked(192u - operand.Value);
            }
            else if (operand.Kind != Gen5OperandKind.LiteralConstant)
            {
                return false;
            }

            lane &= 63;
            return true;
        }

        // Whether the scalar register holds EXEC when the instruction at index runs: it is EXEC itself, or the last
        // instruction of the block that may write EXEC before it is S_MOV_B32 exec_lo, register and nothing between them
        // writes the register.
        private bool HoldsExec(ShaderBlock block, int index, uint register)
        {
            if (register == 126)
            {
                return true;
            }

            if (register >= FirstSpecialScalarRegister)
            {
                return false;
            }

            var instructions = _request.Program.Instructions;
            for (var at = index - 1; at >= block.StartIndex; at--)
            {
                var instruction = instructions[at];
                if (instruction is { Opcode: "SMovB32", Sources: [{ Kind: Gen5OperandKind.ScalarRegister } source] } &&
                    instruction.Destinations is [{ Kind: Gen5OperandKind.ScalarRegister, Value: 126 }] &&
                    source.Value == register)
                {
                    return true;
                }

                if (MayWriteExec(instruction) || MayWriteScalar(instruction, register))
                {
                    return false;
                }
            }

            return false;
        }

        // Whether the SGPR mask that V_CNDMASK reads at cndmaskIndex selects only lanes of the wave's entry EXEC: its last
        // write in the block is S_AND_B32 (_B64) mask, x, entry (in either order), entry holding a subset of the entry EXEC
        // or (both registers of a _B64 entry) the entry EXEC restored from a lane spill.
        private bool SelectsEntryLanes(ShaderBlock block, int cndmaskIndex, uint mask)
        {
            if (mask >= FirstSpecialScalarRegister)
            {
                return false;
            }

            var instructions = _request.Program.Instructions;
            for (var at = cndmaskIndex - 1; at >= block.StartIndex; at--)
            {
                var instruction = instructions[at];
                if (MayWriteScalar(instruction, mask))
                {
                    return instruction is { Opcode: "SAndB32" or "SAndB64", Sources: [var left, var right] } &&
                        (IsEntryExec(block, left, at, instruction.Opcode == "SAndB64") ||
                         IsEntryExec(block, right, at, instruction.Opcode == "SAndB64"));
                }
            }

            return false;
        }

        private bool IsEntryExec(ShaderBlock block, Gen5Operand operand, int useIndex, bool pair) =>
            IsEntryExecSubset(operand, useIndex) ||
            operand.Kind == Gen5OperandKind.ScalarRegister &&
            IsSpilledEntryExec(block, operand.Value, useIndex, 0) &&
            (!pair || IsSpilledEntryExec(block, operand.Value + 1, useIndex, 1));

        // Whether the operand is an SGPR that holds a subset of the wave's entry EXEC when the instruction at useIndex runs.
        // Its one copy S_MOV_B32 register, exec_lo (S_MOV_B64 register, exec) comes before useIndex, in the entry block
        // (which no branch reaches) and before any EXEC write; every other write of it is S_AND_B32 or S_ANDN2_B32 of
        // itself, which keeps a subset.
        private bool IsEntryExecSubset(Gen5Operand operand, int useIndex)
        {
            if (operand.Kind != Gen5OperandKind.ScalarRegister || operand.Value >= FirstSpecialScalarRegister)
            {
                return false;
            }

            var register = operand.Value;
            var instructions = _request.Program.Instructions;
            var copy = -1;
            var execWritten = false;
            for (var at = 0; at < instructions.Count; at++)
            {
                var instruction = instructions[at];
                if (instruction is { Opcode: "SMovB32" or "SMovB64", Sources: [{ Kind: Gen5OperandKind.ScalarRegister, Value: 126 }] } &&
                    instruction.Destinations is [{ Kind: Gen5OperandKind.ScalarRegister } destination] &&
                    destination.Value == register)
                {
                    if (copy >= 0 || execWritten)
                    {
                        return false;
                    }

                    copy = at;
                }
                else if (MayWriteScalar(instruction, register) && !KeepsSubset(instruction, register))
                {
                    return false;
                }

                execWritten |= MayWriteExec(instruction);
            }

            return copy >= 0 && copy < useIndex && RunsOnceAtEntry(copy);
        }

        // Whether the SGPR holds half (0 exec_lo, 1 exec_hi) of the entry EXEC when the instruction at useIndex runs, read
        // back from a lane spill: its last write in the block is V_READLANE_B32 register, v, lane with a constant lane, so
        // it reads the spill slot of (v, lane), which only V_WRITELANE_B32 v, s, lane writes. The one such write runs once
        // at entry, before the read, and stores s, whose last write before it is S_MOV_B64 (S_MOV_B32 for exec_lo) of
        // EXEC with no EXEC write before that copy. No other V_WRITELANE of v selects that lane or a lane chosen at run
        // time.
        private bool IsSpilledEntryExec(ShaderBlock block, uint register, int useIndex, uint half)
        {
            if (register >= FirstSpecialScalarRegister)
            {
                return false;
            }

            var instructions = _request.Program.Instructions;
            var read = LastScalarWrite(block.StartIndex, useIndex, register);
            if (read < 0 || instructions[read] is not { Opcode: "VReadlaneB32" } readlane ||
                readlane.Sources is not [{ Kind: Gen5OperandKind.VectorRegister } slot, ..] ||
                !TryGetConstantLane(readlane, out var lane) || !_laneSpillSlots.ContainsKey((slot.Value, lane)) ||
                !ReloadsItsSpill(readlane.Pc))
            {
                return false;
            }

            var spill = -1;
            for (var at = 0; at < instructions.Count; at++)
            {
                var instruction = instructions[at];
                if (instruction.Opcode != "VWritelaneB32" || !TryGetVectorDestination(instruction, out var written) ||
                    written != slot.Value)
                {
                    continue;
                }

                if (!TryGetConstantLane(instruction, out var writtenLane) || writtenLane == lane && spill >= 0)
                {
                    return false;
                }

                if (writtenLane == lane)
                {
                    spill = at;
                }
            }

            if (spill < 0 || spill >= read || !RunsOnceAtEntry(spill) ||
                instructions[spill].Sources is not [{ Kind: Gen5OperandKind.ScalarRegister } stored, ..])
            {
                return false;
            }

            var copy = LastScalarWrite(0, spill, stored.Value);
            if (copy < 0 ||
                instructions[copy] is not { Sources: [{ Kind: Gen5OperandKind.ScalarRegister, Value: 126 }] } move ||
                move.Destinations is not [{ Kind: Gen5OperandKind.ScalarRegister } destination] ||
                !(move.Opcode == "SMovB64" && stored.Value == destination.Value + half ||
                  move.Opcode == "SMovB32" && half == 0 && stored.Value == destination.Value))
            {
                return false;
            }

            for (var at = 0; at < copy; at++)
            {
                if (MayWriteExec(instructions[at]))
                {
                    return false;
                }
            }

            return true;
        }

        // The index of the last instruction in [start, end) that may write the SGPR register, or -1.
        private int LastScalarWrite(int start, int end, uint register)
        {
            for (var at = end - 1; at >= start; at--)
            {
                if (MayWriteScalar(_request.Program.Instructions[at], register))
                {
                    return at;
                }
            }

            return -1;
        }

        // Whether the instructions 0 to index run once, in order, before any other: none before index branches, ends the
        // program, waits at a barrier or is a call entry, and no branch reaches one of them.
        private bool RunsOnceAtEntry(int index)
        {
            var instructions = _request.Program.Instructions;
            for (var at = 0; at < index; at++)
            {
                if (EndsEntryBlock(instructions[at]))
                {
                    return false;
                }
            }

            for (var at = 0; at < instructions.Count; at++)
            {
                if (!IsBranch(instructions[at].Opcode) || !TryGetBranchTargetPc(instructions[at], out var target))
                {
                    continue;
                }

                for (var entry = 0; entry <= index; entry++)
                {
                    if (instructions[entry].Pc == target)
                    {
                        return false;
                    }
                }
            }

            return true;
        }

        private static bool EndsEntryBlock(Gen5ShaderInstruction instruction) =>
            IsBranch(instruction.Opcode) || instruction.Opcode is "SEndpgm" or "SBarrier" ||
            instruction.Control is ShaderCallEntryControl;

        // S_AND_B32 register, register, x (either order) and S_ANDN2_B32 register, register, x (and the _B64 forms) keep a
        // subset of register.
        private static bool KeepsSubset(Gen5ShaderInstruction instruction, uint register) =>
            instruction.Destinations is [{ Kind: Gen5OperandKind.ScalarRegister } destination] &&
            destination.Value == register &&
            instruction switch
            {
                { Opcode: "SAndB32" or "SAndB64", Sources: [var left, var right] } => IsScalar(left, register) || IsScalar(right, register),
                { Opcode: "SAndn2B32" or "SAndn2B64", Sources: [var left, _] } => IsScalar(left, register),
                _ => false,
            };

        private static bool IsScalar(Gen5Operand operand, uint register) =>
            operand.Kind == Gen5OperandKind.ScalarRegister && operand.Value == register;

        // Whether the instruction may write EXEC: a named write of exec_lo or exec_hi, a SAVEEXEC/WREXEC form, or V_CMPX.
        private static bool MayWriteExec(Gen5ShaderInstruction instruction) =>
            MayWriteScalar(instruction, 126) || MayWriteScalar(instruction, 127) ||
            instruction.Opcode.Contains("exec", StringComparison.OrdinalIgnoreCase) ||
            instruction.Opcode.StartsWith("VCmpx", StringComparison.Ordinal);

        // Whether the instruction may write the SGPR register. A 64-bit scalar result writes a register pair, of which
        // SOP1, SOP2 and SOPK name only the first; a VOP3 or SDWA scalar destination is a pair in wave64. A relative move
        // writes an SGPR chosen at run time, and a call entry sets registers it does not name.
        private static bool MayWriteScalar(Gen5ShaderInstruction instruction, uint register)
        {
            if (instruction.Opcode.StartsWith("SMovrel", StringComparison.Ordinal) ||
                instruction.Control is ShaderCallEntryControl or ShaderCallMatchControl or ShaderCallGroupControl or ShaderCallFaultControl)
            {
                return true;
            }

            var pair = instruction.Opcode.Contains("64", StringComparison.Ordinal);
            foreach (var destination in instruction.Destinations)
            {
                if (destination.Kind == Gen5OperandKind.ScalarRegister &&
                    (destination.Value == register || pair && destination.Value + 1 == register))
                {
                    return true;
                }
            }

            var secondary = instruction.Control switch
            {
                Gen5Vop3Control { ScalarDestination: { } vop3 } => vop3,
                Gen5SdwaControl { ScalarDestination: { } sdwa } => sdwa,
                _ => (uint?)null,
            };
            return secondary is { } value && (value == register || value + 1 == register);
        }

        private static bool TryGetConstantOperand(Gen5Operand operand, out uint value)
        {
            value = operand.Value;
            return operand.Kind == Gen5OperandKind.LiteralConstant ||
                   operand.Kind == Gen5OperandKind.EncodedConstant && TryDecodeInlineConstant(operand.Value, out value);
        }
    }
}
