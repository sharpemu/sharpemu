// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Numerics;

namespace SharpEmu.ShaderCompiler.Ir;

public static class Gen5TexelBitUse
{
    public static uint UnreadBits(Gen5ShaderProgram program, uint loadPc)
    {
        var instructions = program.Instructions;
        for (var index = 0; index < instructions.Count; index++)
        {
            if (instructions[index].Pc != loadPc) continue;
            if (instructions[index] is not { Opcode: "ImageLoad" or "ImageLoadMip", Control: Gen5ImageControl { D16: false } load } ||
                instructions[index].Destinations.Count != 1 && instructions[index].Destinations.Count != BitOperations.PopCount(load.Dmask))
            {
                return 0;
            }

            var read = 0u;
            for (var component = 0u; component < BitOperations.PopCount(load.Dmask); component++)
            {
                if (!TryFollow(instructions, index + 1, load.VectorData + component, ref read)) return 0;
            }

            return ~read;
        }

        return 0;
    }

    private static bool TryFollow(IReadOnlyList<Gen5ShaderInstruction> instructions, int first, uint register, ref uint read)
    {
        for (var index = first; index < instructions.Count; index++)
        {
            var instruction = instructions[index];
            if (Gen5VectorObservationAnalysis.PreservesUnreadVector(instruction, register)) continue;
            if (!TryReadMask(instruction, Gen5Operand.Vector(register), out var mask)) return false;
            read |= mask;
            if (instruction.Destinations is [{ Kind: Gen5OperandKind.VectorRegister } destination] && destination.Value == register) return true;
        }

        return false;
    }

    private static bool TryReadMask(Gen5ShaderInstruction instruction, Gen5Operand register, out uint mask)
    {
        mask = 0;
        if (instruction.Control is not (null or Gen5Vop3Control { AbsoluteMask: 0, NegateMask: 0, OutputModifier: 0, Clamp: false, OperandSelect: 0 })) return false;
        var sources = instruction.Sources;
        switch (instruction.Opcode)
        {
            case "VAndB32" when sources.Count == 2:
                return sources[1] == register && TryConstant(sources[0], out mask) || sources[0] == register && TryConstant(sources[1], out mask);
            case "VBfeU32" when sources.Count == 3 && sources[0] == register && TryConstant(sources[1], out var offset) && TryConstant(sources[2], out var width):
                mask = ((1u << (int)(width & 31)) - 1) << (int)(offset & 31);
                return true;
            default:
                return false;
        }
    }

    private static bool TryConstant(Gen5Operand operand, out uint value)
    {
        value = operand.Value;
        return operand.Kind == Gen5OperandKind.LiteralConstant ||
            operand.Kind == Gen5OperandKind.EncodedConstant && Gen5InlineConstants.TryDecode(operand.Value, out value);
    }
}
