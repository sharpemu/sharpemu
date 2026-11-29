// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using Iced.Intel;
using SharpEmu.Libs.Kernel;
using static Iced.Intel.AssemblerRegisters;

namespace SharpEmu.Core.Loader;

internal static class RdtscRewrite
{
    internal static ulong Multiplier { get; } =
        KernelRuntimeCompatExports.HostTscIsRdtsc ? KernelRuntimeCompatExports.GuestTscMultiplier : 0;

    internal static bool IsRequired => Multiplier != 0;

    internal const int MaximumExpansionBytes = 64;

    internal static bool CanRewrite(in Instruction instruction) =>
        instruction.Code is Code.Rdtsc or Code.Rdtscp;

    internal static IList<Instruction> Expand(IList<Instruction> instructions) => Expand(instructions, Multiplier);

    internal static IList<Instruction> Expand(IList<Instruction> instructions, ulong multiplier)
    {
        var expanded = new List<Instruction>(instructions.Count);
        foreach (var instruction in instructions)
        {
            if (!CanRewrite(instruction))
            {
                expanded.Add(instruction);
                continue;
            }

            var assembler = new Assembler(64);
            EmitExpansion(assembler, instruction, multiplier);
            var first = true;
            ulong generatedIp = 0xFFFB_0000_0000_0000UL + ((instruction.IP & 0xFFFF_FFFF) << 12);
            foreach (var generated in assembler.Instructions)
            {
                var copy = generated;
                copy.IP = first ? instruction.IP : generatedIp++;
                first = false;
                expanded.Add(copy);
            }
        }

        return expanded;
    }

    internal static void EmitExpansion(Assembler a, in Instruction instruction, ulong multiplier)
    {
        if (instruction.Code == Code.Rdtscp)
        {
            a.rdtscp();
        }
        else
        {
            a.rdtsc();
        }

        a.rorx(rdx, rdx, 32);
        a.lea(rax, __[rax + rdx]);
        a.mov(rdx, multiplier);
        a.mulx(rdx, rax, rax);
        a.rorx(rax, rax, 32);
        a.mov(eax, eax);
        a.mov(edx, edx);
    }
}
