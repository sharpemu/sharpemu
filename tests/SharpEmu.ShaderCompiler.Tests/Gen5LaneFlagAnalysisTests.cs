// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.ShaderCompiler.Ir;
using Xunit;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.ShaderCompiler.Tests;

public sealed class Gen5LaneFlagAnalysisTests
{
    private const uint Vcc = 106;
    private const uint Exec = 126;

    private readonly List<Gen5ShaderInstruction> _program = [];

    private uint Add(Gen5ShaderInstruction instruction)
    {
        var pc = (uint)_program.Count * 8;
        _program.Add(instruction with { Pc = pc });
        return pc;
    }

    private uint Compare(uint destination) =>
        Add(new(0, Gen5ShaderEncoding.Vop3, "VCmpLtU32", [0u, 0u], [Gen5Operand.Vector(0), Gen5Operand.Vector(1)], [Gen5Operand.Scalar(destination)],
            new Gen5Vop3Control(0, 0, 0, false, 0, destination)));

    private uint Select(uint mask) => Add(Vop3(0, "VCndmaskB32", 2, Gen5Operand.Vector(3), Gen5Operand.Vector(4), Gen5Operand.Scalar(mask)));

    private IReadOnlyDictionary<uint, UInt128> Analyze(out UInt128 entry)
    {
        Add(EndProgram(0));
        return Gen5LaneFlagAnalysis.Analyze(Program([.. _program]), out entry)!;
    }

    private static UInt128 Flags(params uint[] registers) => registers.Aggregate(UInt128.Zero, static (all, register) => all | (UInt128.One << (int)register));

    [Fact]
    public void AMaskMadeOfOthers_KeepsTheirFlagsToo()
    {
        var left = Compare(20);
        var right = Compare(24);
        var both = Add(Sop2(0, "SAndB32", 22, Gen5Operand.Scalar(20), Gen5Operand.Scalar(24)));
        Select(22);

        var flags = Analyze(out var entry);
        Assert.Equal((Flags(), Flags(20), Flags(24), Flags(22)), (entry, flags[left], flags[right], flags[both]));
    }

    [Fact]
    public void AMaskReadAsANumber_NeedsNoFlag()
    {
        var compare = Compare(20);
        Add(Sop1(0, "SBcnt1I32B32", 30, Gen5Operand.Scalar(20)));
        Add(MoveVectorFromScalar(0, 5, 30));

        Assert.False(Analyze(out _).ContainsKey(compare));
    }

    // The mask of the last pass is read at the head of the next one, and before the first pass its launch value is.
    [Fact]
    public void AMaskReadAroundALoop_IsKeptAtItsWriteAndAtEntry()
    {
        var head = Select(20);
        var compare = Compare(20);
        var back = Add(Branch(0, "SCbranchScc1", 0));
        _program[(int)back / 8] = _program[(int)back / 8] with { Words = [unchecked((uint)(ushort)(short)(((int)head - (int)back - 4) / 4))] };

        var flags = Analyze(out var entry);
        Assert.Equal((Flags(20), Flags(20)), (entry, flags[compare]));
    }

    [Fact]
    public void ExecAlwaysKeepsItsFlag_AndASavedCopyWhereItComesBack()
    {
        Add(Vopc(0, "VCmpLtU32", Gen5Operand.Vector(0), 1));
        var save = Add(Sop1(0, "SAndSaveexecB32", 20, Gen5Operand.Scalar(Vcc)));
        var restore = Add(Sop1(0, "SMovB32", Exec, Gen5Operand.Scalar(20)));

        var flags = Analyze(out _);
        Assert.Equal((Flags(Vcc), Flags(20, Exec), Flags(Exec)), (flags[0], flags[save], flags[restore]));
    }
}
