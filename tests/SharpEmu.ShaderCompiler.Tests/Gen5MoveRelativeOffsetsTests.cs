// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Ir;
using Xunit;

namespace SharpEmu.ShaderCompiler.Tests;

public sealed class Gen5MoveRelativeOffsetsTests
{
    private const uint M0 = 124;
    private const uint Five = 133;
    private const uint Seven = 135;

    private readonly List<Gen5ShaderInstruction> _program = [];
    private uint _pc;

    private uint Add(string opcode, Gen5ShaderEncoding encoding, Gen5Operand[] destinations, Gen5Operand[] sources, uint word = 0)
    {
        var pc = _pc;
        _program.Add(new Gen5ShaderInstruction(pc, encoding, opcode, [word], sources, destinations, null));
        _pc += 4;
        return pc;
    }

    private uint Scalar(string opcode, uint destination, params Gen5Operand[] sources) =>
        Add(opcode, Gen5ShaderEncoding.Sop2, [Gen5Operand.Scalar(destination)], sources);

    private uint MoveRelative() =>
        Add("VMovrelsB32", Gen5ShaderEncoding.Vop1, [Gen5Operand.Vector(40)], [Gen5Operand.Vector(4), Gen5Operand.Scalar(M0)]);

    private uint Branch(string opcode, uint targetPc) =>
        Add(opcode, Gen5ShaderEncoding.Sopp, [], [], 0xBF820000u | (ushort)(short)((int)(targetPc - _pc - 4) / 4));

    private IReadOnlyDictionary<uint, uint[]> Analyze(Func<uint, uint, bool>? writeCoversRead = null) =>
        Gen5MoveRelativeOffsets.Analyze(new Gen5ShaderProgram(0x1000, _program), writeCoversRead);

    private static Gen5Operand Constant(uint encoded) => new(Gen5OperandKind.EncodedConstant, encoded);

    private const uint Two = 130;
    private const uint Three = 131;
    private const uint Four = 132;

    private uint Vector(string opcode, uint destination, params Gen5Operand[] sources) =>
        Add(opcode, sources.Length == 3 ? Gen5ShaderEncoding.Vop3 : Gen5ShaderEncoding.Vop2, [Gen5Operand.Vector(destination)], sources);

    // v11 = 3 * bfe(v5, 4, 2), then a waterfall loop: M0 = readfirstlane(v11), V_CMPX narrows EXEC to the lanes with
    // that value, the relative move runs for them, and the loop repeats while lanes remain. Returns the move's pc.
    private uint WaterfallOverAPerLaneIndex(Action? body = null)
    {
        Vector("VBfeU32", 10, Gen5Operand.Vector(5), Constant(Four), Constant(Two));
        Vector("VMulU32U24", 11, Constant(Three), Gen5Operand.Vector(10));
        Scalar("SMovB64", 2, Gen5Operand.Scalar(126));
        var head = Add("VReadfirstlaneB32", Gen5ShaderEncoding.Vop1, [Gen5Operand.Scalar(4)], [Gen5Operand.Vector(11)]);
        Add("VCmpxEqU32", Gen5ShaderEncoding.Vopc, [], [Gen5Operand.Scalar(4), Gen5Operand.Vector(11)]);
        Scalar("SMovB32", M0, Gen5Operand.Scalar(4));
        var move = MoveRelative();
        body?.Invoke();
        Scalar("SAndn2B64", 2, Gen5Operand.Scalar(2), Gen5Operand.Scalar(126));
        Scalar("SMovB64", 126, Gen5Operand.Scalar(2));
        var pc = _pc;
        Add("SCbranchScc1", Gen5ShaderEncoding.Sopp, [], [], 0xBF850000u | (ushort)(short)((int)(head - pc - 4) / 4));
        return move;
    }

    [Fact]
    public void AWaterfallOverAFullyWrittenIndex_GivesItsValues()
    {
        var move = WaterfallOverAPerLaneIndex();

        Assert.Equal(new uint[] { 0, 3, 6, 9 }, Analyze((_, _) => true)[move]);
    }

    [Fact]
    public void AnIndexWrittenWithAPartialExec_StaysUnbounded()
    {
        var move = WaterfallOverAPerLaneIndex();
        var write = _program.Single(instruction => instruction.Opcode == "VMulU32U24").Pc;

        Assert.False(Analyze((pc, _) => pc != write).ContainsKey(move));
        Assert.False(Analyze().ContainsKey(move));
    }

    [Fact]
    public void AWaterfallUnderAPartialExec_GivesItsValuesWhenTheLoopOnlyNarrowsExec()
    {
        // An earlier V_CMPX leaves EXEC partial at the index write, but the loop only narrows EXEC from there, so
        // every lane the read sees wrote the index.
        Add("VCmpxLtF32", Gen5ShaderEncoding.Vopc, [], [Gen5Operand.Vector(0), Gen5Operand.Vector(1)]);
        var move = WaterfallOverAPerLaneIndex();
        var subsets = new Gen5ExecSubsetAnalysis(new Gen5ShaderProgram(0x1000, _program), wave32: false);

        Assert.Equal(new uint[] { 0, 3, 6, 9 }, Analyze(subsets.Covers)[move]);
    }

    // Without a lane the read takes lane zero, which the index write may have missed.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnIndexReadInLanesTheMoveDoesNotRunIn_StaysUnbounded(bool restores)
    {
        Scalar("SMovB32", 2, Gen5Operand.Scalar(126));
        Scalar("SAndB32", 126, Gen5Operand.Scalar(126), Gen5Operand.Scalar(8));
        Vector("VBfeU32", 11, Gen5Operand.Vector(5), Constant(Four), Constant(Two));
        Add("VReadfirstlaneB32", Gen5ShaderEncoding.Vop1, [Gen5Operand.Scalar(4)], [Gen5Operand.Vector(11)]);
        Scalar("SMovB32", M0, Gen5Operand.Scalar(4));
        if (restores) Scalar("SMovB32", 126, Gen5Operand.Scalar(2));
        var move = MoveRelative();
        var subsets = new Gen5ExecSubsetAnalysis(new Gen5ShaderProgram(0x1000, _program), wave32: true);

        Assert.Equal(!restores, Analyze(subsets.Covers).ContainsKey(move));
    }

    [Fact]
    public void ALoopThatRewritesTheIndex_StaysUnbounded()
    {
        var move = WaterfallOverAPerLaneIndex(() => Vector("VAddU32", 11, Gen5Operand.Vector(11), Constant(Three)));

        Assert.False(Analyze((_, _) => true).ContainsKey(move));
    }

    [Fact]
    public void ARelativeWriteThatCanReachTheIndex_StaysUnbounded()
    {
        // V_MOVRELD writes v[8 + M0] with M0 in {0, 3, 6, 9}: v11 is one of them.
        var move = WaterfallOverAPerLaneIndex(() =>
            Add("VMovreldB32", Gen5ShaderEncoding.Vop1, [Gen5Operand.Vector(8)], [Gen5Operand.Vector(40)]));

        Assert.False(Analyze((_, _) => true).ContainsKey(move));
    }

    [Fact]
    public void ARelativeWriteThatMissesTheIndex_KeepsItBounded()
    {
        // V_MOVRELD writes v[20 + M0], never v11, so both moves see the index's values.
        var write = 0u;
        var move = WaterfallOverAPerLaneIndex(() =>
            write = Add("VMovreldB32", Gen5ShaderEncoding.Vop1, [Gen5Operand.Vector(20)], [Gen5Operand.Vector(40)]));

        var offsets = Analyze((_, _) => true);
        Assert.Equal(new uint[] { 0, 3, 6, 9 }, offsets[move]);
        Assert.Equal(new uint[] { 0, 3, 6, 9 }, offsets[write]);
    }

    [Fact]
    public void FirstSetBitTimesThree_SelectsOnlyItsRelativeRegisters()
    {
        Vector("VCndmaskB32", 6, Constant(Two), Constant(Four));
        _program[^1] = _program[^1] with { Control = new Gen5SdwaControl(6, 0, 6, 6, false, false, 0, 0, 0, false, null) };
        Vector("VOrB32", 7, Gen5Operand.Vector(6), Constant(Four));
        Add("VFfblB32", Gen5ShaderEncoding.Vop1, [Gen5Operand.Vector(8)], [Gen5Operand.Vector(7)]);
        Vector("VLshlAddU32", 9, Gen5Operand.Vector(8), Constant(129), Gen5Operand.Vector(8));
        Add("VReadfirstlaneB32", Gen5ShaderEncoding.Vop1, [Gen5Operand.Scalar(M0)], [Gen5Operand.Vector(9)]);
        var move = MoveRelative();

        Assert.Equal(new uint[] { 3, 6 }, Analyze((_, _) => true)[move]);
    }

    [Fact]
    public void BitFieldTimesAConstant_GivesEveryMultiple()
    {
        Scalar("SBfeU32", 106, Gen5Operand.Scalar(32), new Gen5Operand(Gen5OperandKind.LiteralConstant, 0x0003000C));
        Scalar("SMulI32", 106, Gen5Operand.Scalar(106), Constant(Five));
        Scalar("SMovB32", M0, Gen5Operand.Scalar(106));
        var move = MoveRelative();

        Assert.Equal(new uint[] { 0, 5, 10, 15, 20, 25, 30, 35 }, Analyze()[move]);
    }

    [Fact]
    public void MaskedValues_AreTheSubsetsOfTheMask()
    {
        Scalar("SAndB32", 12, Gen5Operand.Scalar(32), Constant(Seven));
        Scalar("SMovB32", M0, Gen5Operand.Scalar(12));
        var move = MoveRelative();

        Assert.Equal(new uint[] { 0, 1, 2, 3, 4, 5, 6, 7 }, Analyze()[move]);
    }

    [Fact]
    public void UserDataOrLoadedValues_StayUnbounded()
    {
        Scalar("SMovB32", M0, Gen5Operand.Scalar(30));
        var move = MoveRelative();

        Assert.False(Analyze().ContainsKey(move));
    }

    [Fact]
    public void ASaveexecInBetween_ReplacesExec()
    {
        Scalar("SMovB32", 126, Constant(Two));
        Scalar("SOrSaveexecB32", 20, Constant(Four));
        Scalar("SMovB32", M0, Gen5Operand.Scalar(126));
        var move = MoveRelative();

        Assert.False(Analyze().ContainsKey(move));
    }

    [Fact]
    public void AVectorCompareInBetween_ClobbersVcc()
    {
        Scalar("SAndB32", 106, Gen5Operand.Scalar(32), Constant(Seven));
        Add("VCmpLtF32", Gen5ShaderEncoding.Vopc, [], [Gen5Operand.Vector(0), Gen5Operand.Vector(1)]);
        Scalar("SMovB32", M0, Gen5Operand.Scalar(106));
        var move = MoveRelative();

        Assert.False(Analyze().ContainsKey(move));
    }

    [Fact]
    public void AJoinReachedFromOneBranchOnly_FollowsThatBranch()
    {
        Scalar("SAndB32", 106, Gen5Operand.Scalar(32), Constant(Seven));
        var branchIndex = _program.Count;
        Branch("SCbranchScc0", 0); // patched below
        Scalar("SMovB32", 106, Gen5Operand.Scalar(40));
        Branch("SBranch", 0); // patched below
        var join = _pc;
        Scalar("SMovB32", M0, Gen5Operand.Scalar(106));
        var move = MoveRelative();
        var original = _program[branchIndex];
        var offset = (ushort)(short)((int)(join - original.Pc - 4) / 4);
        _program[branchIndex] = original with { Opcode = "SCbranchScc0", Words = [0xBF840000u | offset] };
        // The unconditional branch skips the join, so only the conditional one reaches it.
        var skip = _program[branchIndex + 2];
        _program[branchIndex + 2] = skip with { Words = [0xBF820000u | (ushort)(short)((int)(move + 4 - skip.Pc - 4) / 4)] };

        Assert.Equal(new uint[] { 0, 1, 2, 3, 4, 5, 6, 7 }, Analyze()[move]);
    }

    [Theory]
    [InlineData(6u, false)]
    [InlineData(7u, true)]
    public void AForwardBranchKeepsTheIndexOnlyIfBothPathsDo(uint destination, bool bounded)
    {
        Vector("VAndB32", 6, Constant(Three), Gen5Operand.Vector(5));
        Branch("SCbranchExecz", _pc + 8);
        Vector("VAddU32", destination, Gen5Operand.Vector(5), Constant(Two));
        Add("VReadfirstlaneB32", Gen5ShaderEncoding.Vop1, [Gen5Operand.Scalar(M0)], [Gen5Operand.Vector(6)]);
        var move = MoveRelative();
        Assert.Equal(bounded, Analyze((_, _) => true).ContainsKey(move));
    }

    [Fact]
    public void AJoinWithAFallThrough_StaysUnbounded()
    {
        Scalar("SAndB32", 106, Gen5Operand.Scalar(32), Constant(Seven));
        var branch = _program.Count;
        Branch("SCbranchScc0", 0);
        Scalar("SMovB32", 106, Gen5Operand.Scalar(40));
        var join = _pc;
        Scalar("SMovB32", M0, Gen5Operand.Scalar(106));
        var move = MoveRelative();
        var original = _program[branch];
        _program[branch] = original with { Words = [0xBF840000u | (ushort)(short)((int)(join - original.Pc - 4) / 4)] };

        Assert.False(Analyze().ContainsKey(move));
    }
}
