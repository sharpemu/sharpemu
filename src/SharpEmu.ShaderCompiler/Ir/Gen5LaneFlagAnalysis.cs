// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.ShaderCompiler.Ir;

// For each mask write, keep a flag if a later instruction needs the lane's own bit.
public static class Gen5LaneFlagAnalysis
{
    private const uint Vcc = 106;
    private const uint Null = 125;
    private const uint Exec = 126;

    // By instruction, the registers it writes whose flag is read later. entry holds those that are read before any write.
    public static IReadOnlyDictionary<uint, UInt128>? Analyze(Gen5ShaderProgram program, out UInt128 entry, bool wave64 = false)
    {
        entry = 0;
        var instructions = program.Instructions;
        if (instructions.Count == 0 || Gen5VectorObservationAnalysis.BuildSuccessors(instructions) is not { } successors ||
            instructions.Any(static instruction => instruction.Opcode.StartsWith("SMovreld", StringComparison.Ordinal)))
        {
            return null;
        }

        var effects = instructions.Select(instruction => Describe(instruction, wave64)).ToArray();
        var before = new UInt128[instructions.Count];
        var flags = new Dictionary<uint, UInt128>();
        for (var changed = true; changed;)
        {
            changed = false;
            for (var index = instructions.Count - 1; index >= 0; index--)
            {
                UInt128 after = 0;
                foreach (var successor in successors[index])
                {
                    after |= before[successor];
                }

                // Liveness only grows. EXEC always needs its flag.
                var (written, read, combined) = effects[index];
                var kept = (after | Bit(Exec)) & written;
                if (kept != 0)
                {
                    flags[instructions[index].Pc] = kept;
                    read |= combined;
                }

                var needed = (after & ~written) | read;
                changed |= needed != before[index];
                before[index] = needed;
            }
        }

        entry = before[0];
        return flags;
    }

    private static UInt128 Bit(uint register) => UInt128.One << (int)register;

    // Saveexec and Wrexec take EXEC as their second operand.
    public static string? MaskOperation(string opcode, bool wave64 = false) =>
        !opcode.StartsWith('S') || !opcode.EndsWith(wave64 ? "B64" : "B32", StringComparison.Ordinal) ? null
        : opcode[1..^3].Replace("Saveexec", "", StringComparison.Ordinal).Replace("Wrexec", "", StringComparison.Ordinal) is
            "Mov" or "Not" or "And" or "Andn1" or "Andn2" or "Or" or "Orn1" or "Orn2" or "Xor" or "Nand" or "Nor" or "Xnor" or "Cselect" ? opcode[1..^3] : null;

    private static (UInt128 Written, UInt128 Read, UInt128 Combined) Describe(Gen5ShaderInstruction instruction, bool wave64)
    {
        static UInt128 Mask(Gen5Operand operand) =>
            operand.Kind == Gen5OperandKind.ScalarRegister && operand.Value != Null ? Bit(operand.Value) : 0;
        var opcode = instruction.Opcode;
        var written = Gen5ExecFullAnalysis.WrittenScalars(instruction, Gen5ExecFullAnalysis.IsWide(opcode), wave32: !wave64, out _);
        // A write to either dword changes the flag of the whole pair.
        if (wave64) written = (written | (written >> 1)) & (UInt128.MaxValue / 3);
        var combined = MaskOperation(opcode, wave64) is null ? 0
            : instruction.Sources.Aggregate(UInt128.Zero, static (all, source) => all | Mask(source));
        var read = opcode is "SCbranchVccz" or "SCbranchVccnz" ||
            (opcode.StartsWith("VCmp", StringComparison.Ordinal) && instruction.Control is Gen5DppControl or Gen5Dpp8Control) ? Bit(Vcc)
            : !instruction.ReadsLaneMask ? 0
            : instruction.Sources.Count > 2 ? Mask(instruction.Sources[2]) : Bit(Vcc);
        return (written, read, combined);
    }
}
