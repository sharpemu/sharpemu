// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.ShaderCompiler.Ir;
using Xunit;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.ShaderCompiler.Tests;

public sealed class Gen5TexelBitUseTests
{
    private const uint Texel = 1;
    private static readonly Gen5Operand Mask = new(Gen5OperandKind.LiteralConstant, 0x3C);

    private static Gen5ShaderInstruction Load(uint dmask = 2, bool d16 = false)
    {
        var load = Image(0, "ImageLoadMip", 0, dmask: dmask, vectorAddress: 8);
        var components = System.Numerics.BitOperations.PopCount(dmask);
        return load with
        {
            Destinations = [.. Enumerable.Range(0, components).Select(static index => Gen5Operand.Vector(Texel + (uint)index))],
            Control = ((Gen5ImageControl)load.Control!) with { VectorData = Texel, D16 = d16 },
        };
    }

    private static uint Unread(params Gen5ShaderInstruction[] instructions)
    {
        var program = Program([.. instructions.Append(EndProgram(0)).Select(static (instruction, index) => instruction with { Pc = (uint)index * 8 })]);
        return Gen5TexelBitUse.UnreadBits(program, 0);
    }

    [Fact]
    public void AMaskedTexel_LeavesTheOtherBitsUnread() =>
        Assert.Equal(~0x3Cu, Unread(Load(), Vop2(0, "VAddF32", 5, Gen5Operand.Vector(6), Gen5Operand.Vector(7)), Vop2(0, "VAndB32", Texel, Mask, Gen5Operand.Vector(Texel))));

    [Fact]
    public void EveryMaskedUseCounts() =>
        Assert.Equal(~0x3Fu, Unread(Load(),
            Vop3(0, "VBfeU32", 5, Gen5Operand.Vector(Texel), new(Gen5OperandKind.LiteralConstant, 0), new(Gen5OperandKind.LiteralConstant, 2)),
            Vop2(0, "VAndB32", Texel, Mask, Gen5Operand.Vector(Texel))));

    [Fact]
    public void EveryLoadedComponentMustBeMasked()
    {
        var first = Vop2(0, "VAndB32", Texel, Mask, Gen5Operand.Vector(Texel));
        Assert.Equal(0u, Unread(Load(dmask: 3), first));
        Assert.Equal(~0x3Cu, Unread(Load(dmask: 3), first, Vop2(0, "VAndB32", Texel + 1, Mask, Gen5Operand.Vector(Texel + 1))));
    }

    [Fact]
    public void AnUnmaskedUseReadsEveryBit() =>
        Assert.Equal(0u, Unread(Load(), Vop1(0, "VMovB32", 5, Gen5Operand.Vector(Texel)), Vop2(0, "VAndB32", Texel, Mask, Gen5Operand.Vector(Texel))));

    [Fact]
    public void ATexelThatOutlivesItsMask_ReadsEveryBit() =>
        Assert.Equal(0u, Unread(Load(), Vop2(0, "VAndB32", 5, Mask, Gen5Operand.Vector(Texel))));

    [Fact]
    public void AMaskBehindABranchOrAnExecChange_ProvesNothing()
    {
        var mask = Vop2(0, "VAndB32", Texel, Mask, Gen5Operand.Vector(Texel));
        Assert.Equal(0u, Unread(Load(), Branch(0, "SCbranchExecz", 1), mask));
        Assert.Equal(0u, Unread(Load(), Sop1(0, "SMovB64", 126, Gen5Operand.Scalar(20)), mask));
    }

    [Fact]
    public void AMaskInARegisterOrAHalfTexel_ProvesNothing()
    {
        Assert.Equal(0u, Unread(Load(), Vop2(0, "VAndB32", Texel, Gen5Operand.Scalar(4), Gen5Operand.Vector(Texel))));
        Assert.Equal(0u, Unread(Load(d16: true), Vop2(0, "VAndB32", Texel, Mask, Gen5Operand.Vector(Texel))));
    }
}
