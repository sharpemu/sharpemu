// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.ShaderCompiler.Ir;
using Xunit;

namespace SharpEmu.ShaderCompiler.Tests;

// A switch lowered to s_getpc / s_load_dword from a table / s_sub / s_swappc_b64 null.
public sealed class Gen5JumpTableTests
{
    private const uint MoveSelector = 0xBEEA0385;   // s_mov_b32 s106, 5
    private const uint ClampSelector = 0x83EA826A;  // s_min_u32 s106, s106, 2
    private const uint GetPc = 0xBE821F00;          // s_getpc_b64 s[2:3]
    private const uint AddLiteral = 0x800202FF;     // s_add_u32 s2, literal, s2
    private const uint AddCarry = 0x82030380;       // s_addc_u32 s3, 0, s3
    private const uint ScaleSelector = 0x8F6A826A;  // s_lshl_b32 s106, s106, 2
    private const uint LoadLow = 0xF4000301;        // s_load_dword s12, s[2:3], s106
    private const uint LoadHigh = 0xD4000000;
    private const uint Wait = 0xBF8CC07F;           // s_waitcnt lgkmcnt(0)
    private const uint Subtract = 0x80820C02;       // s_sub_u32 s2, s2, s12
    private const uint SubtractBorrow = 0x82838003; // s_subb_u32 s3, s3, 0
    private const uint SwapNull = 0xBEFD2102;       // s_swappc_b64 null, s[2:3]
    private const uint Case1 = 0xBE800381;          // s_mov_b32 s0, 1
    private const uint Case2 = 0xBE800382;
    private const uint Case3 = 0xBE800383;
    private const uint EndProgram = 0xBF810000;

    // pc 0x00..0x30 prologue, cases at 0x34/0x3C/0x44, join at 0x4C, table at 0x50.
    private static uint[] Switch(bool clamped) =>
    [
        MoveSelector,
        clamped ? ClampSelector : MoveSelector,
        GetPc,
        AddLiteral, 0x44,
        AddCarry,
        ScaleSelector,
        LoadLow, LoadHigh,
        Wait,
        Subtract,
        SubtractBorrow,
        SwapNull,
        Case1, 0xBF820004,
        Case2, 0xBF820002,
        Case3, 0xBF820000,
        EndProgram,
        0x1C, 0x14, 0x0C,
    ];

    [Fact]
    public void JumpTableDecodesTheCasesAndLinksTheJumpToACompareChain()
    {
        var program = DecodeHarness.Decode(Switch(clamped: true));
        var instructions = program.Instructions;

        Assert.DoesNotContain(instructions, static instruction => instruction.Opcode == "SSwappcB64");
        Assert.Equal(3, instructions.Count(static instruction => instruction.Opcode == "SMovB32" && instruction.Pc >= 0x34));
        Assert.Contains(instructions, static instruction => instruction.Pc == 0x4C && instruction.Opcode == "SEndpgm");
        Assert.True(instructions.Zip(instructions.Skip(1)).All(static pair => pair.First.Pc < pair.Second.Pc));

        var jump = instructions.Single(static instruction => instruction.Pc == 0x30);
        Assert.Equal("SBranch", jump.Opcode);
        var chainPc = Assert.IsType<ShaderLinkedBranchControl>(jump.Control).TargetPc;
        var chain = instructions.Where(instruction => instruction.Pc >= chainPc).ToList();
        Assert.Equal(7, chain.Count);

        uint[] values = [0x1C, 0x14, 0x0C];
        uint[] targets = [0x34, 0x3C, 0x44];
        for (var index = 0; index < 3; index++)
        {
            var compare = chain[index * 2];
            Assert.Equal("SCmpEqU32", compare.Opcode);
            Assert.Equal(Gen5Operand.Scalar(12), compare.Sources[0]);
            Assert.Equal(new Gen5Operand(Gen5OperandKind.LiteralConstant, values[index]), compare.Sources[1]);
            var branch = chain[index * 2 + 1];
            Assert.Equal("SCbranchScc1", branch.Opcode);
            Assert.Equal(targets[index], Assert.IsType<ShaderLinkedBranchControl>(branch.Control).TargetPc);
        }

        Assert.Equal("SBranch", chain[^1].Opcode);
        Assert.Equal(0x44u, Assert.IsType<ShaderLinkedBranchControl>(chain[^1].Control).TargetPc);

        // The IR must see every case block and the join as reachable blocks.
        var cfg = IrControlFlowGraph.Build(instructions, Gen5IrBranchResolver.Instance);
        Assert.True(cfg.HasControlFlow);
        foreach (var pc in new uint[] { 0x34, 0x3C, 0x44, 0x4C })
        {
            Assert.Contains(cfg.Blocks, block => block.StartPc == pc);
        }
    }

    [Fact]
    public void JumpWithoutTheSelectorClampStopsTheDecode()
    {
        var program = DecodeHarness.Decode(Switch(clamped: false));

        Assert.Equal("SSwappcB64", program.Instructions[^1].Opcode);
        Assert.Equal(0x30u, program.Instructions[^1].Pc);
        Assert.DoesNotContain(program.Instructions, static instruction => instruction.Pc >= 0x34);
    }
}
