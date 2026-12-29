// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Ir;
using Xunit;

namespace SharpEmu.ShaderCompiler.Tests;

public sealed class Gen5ExecSubsetAnalysisTests
{
    private const uint Exec = 126;

    private readonly List<Gen5ShaderInstruction> _program = [];
    private uint _pc;

    private uint Add(string opcode, Gen5ShaderEncoding encoding, Gen5Operand[] destinations, Gen5Operand[] sources, uint word = 0)
    {
        var pc = _pc;
        _program.Add(new Gen5ShaderInstruction(pc, encoding, opcode, [word], sources, destinations, null));
        _pc += 4;
        return pc;
    }

    private uint VectorAdd() =>
        Add("VAddF32", Gen5ShaderEncoding.Vop2, [Gen5Operand.Vector(1)], [Gen5Operand.Vector(2), Gen5Operand.Vector(3)]);

    private uint Scalar(string opcode, uint destination, params Gen5Operand[] sources) =>
        Add(opcode, Gen5ShaderEncoding.Sop2, [Gen5Operand.Scalar(destination)], sources);

    private uint Kill() => Add("VCmpxLtF32", Gen5ShaderEncoding.Vopc, [], [Gen5Operand.Vector(0), Gen5Operand.Vector(1)]);

    private uint BranchBack(uint targetPc) =>
        Add("SCbranchScc1", Gen5ShaderEncoding.Sopp, [], [], 0xBF850000u | (ushort)(short)((int)(targetPc - _pc - 4) / 4));

    private bool Covers(uint earlier, uint later, bool wave32 = false) =>
        new Gen5ExecSubsetAnalysis(new Gen5ShaderProgram(0x1000, _program), wave32).Covers(earlier, later);

    [Fact]
    public void ACompareThatRetainsVccCanEnableLanesOutsideTheWrite()
    {
        Scalar("SMovB32", 106, Gen5Operand.Source(193));
        Kill();
        var write = VectorAdd();
        Kill();
        _program[^1] = _program[^1] with { Control = new Gen5DppControl(0x111, false, false, 0, 0, 1, 15) };
        Assert.False(Covers(write, VectorAdd(), wave32: true));
    }

    [Fact]
    public void Wave32CompareAndCarryPreserveExecSavedInVccHi()
    {
        Kill();
        Scalar("SMovB32", 107, Gen5Operand.Scalar(Exec));
        Add("SCmpkEqU32", Gen5ShaderEncoding.Sopk, [Gen5Operand.Scalar(107)], [Gen5Operand.Source(129)]);
        var write = VectorAdd();
        Add("VCmpLtF32", Gen5ShaderEncoding.Vopc, [], [Gen5Operand.Vector(0), Gen5Operand.Vector(1)]);
        Add("VAddcU32", Gen5ShaderEncoding.Vop2, [Gen5Operand.Vector(5)], [Gen5Operand.Vector(6), Gen5Operand.Vector(7)]);
        Kill();
        Scalar("SMovB32", Exec, Gen5Operand.Scalar(107));
        Assert.True(Covers(write, VectorAdd(), wave32: true));
    }

    [Fact]
    public void AWaterfallLoopUnderAPartialExec_OnlyNarrowsIt()
    {
        // EXEC is partial at the write and saved before it; the loop narrows it and the exit restores the saved copy.
        Kill();
        Scalar("SMovB64", 0, Gen5Operand.Scalar(Exec));
        Scalar("SMovB64", 2, Gen5Operand.Scalar(Exec));
        var write = VectorAdd();
        var head = VectorAdd();
        Kill();
        Scalar("SAndn2B64", 2, Gen5Operand.Scalar(2), Gen5Operand.Scalar(Exec));
        Scalar("SMovB64", Exec, Gen5Operand.Scalar(2));
        BranchBack(head);
        Scalar("SMovB64", Exec, Gen5Operand.Scalar(0));
        var after = VectorAdd();

        Assert.True(Covers(write, head));
        Assert.True(Covers(write, after));
    }

    [Fact]
    public void RestoringAnExecSavedBeforeItNarrowed_IsNotASubset()
    {
        Scalar("SMovB64", 0, Gen5Operand.Scalar(Exec));
        Kill();
        var write = VectorAdd();
        Scalar("SMovB64", Exec, Gen5Operand.Scalar(0));
        var after = VectorAdd();

        Assert.False(Covers(write, after));
    }

    [Fact]
    public void InvertingExec_IsNotASubset()
    {
        Kill();
        var write = VectorAdd();
        Scalar("SNotB64", Exec, Gen5Operand.Scalar(Exec));
        var after = VectorAdd();

        Assert.False(Covers(write, after));
    }

    [Fact]
    public void ASavedExecFromAnIfBody_RestoresASubset()
    {
        // S_AND_SAVEEXEC narrows EXEC and saves the old one, which the end of the if restores.
        Kill();
        var write = VectorAdd();
        Scalar("SAndSaveexecB64", 4, Gen5Operand.Scalar(106));
        var inside = VectorAdd();
        Scalar("SMovB64", Exec, Gen5Operand.Scalar(4));
        var after = VectorAdd();

        Assert.True(Covers(write, inside));
        Assert.True(Covers(write, after));
    }

    [Fact]
    public void A32BitExecWriteInWave64_IsNotASubset()
    {
        Kill();
        var write = VectorAdd();
        Scalar("SMovB32", 4, Gen5Operand.Scalar(Exec));
        Scalar("SMovB32", Exec, Gen5Operand.Scalar(4));
        var after = VectorAdd();

        Assert.False(Covers(write, after));
        Assert.True(Covers(write, after, wave32: true));
    }

    [Fact]
    public void AnInstructionNotReachedFromTheWrite_IsNotCovered()
    {
        var before = VectorAdd();
        var write = VectorAdd();

        Assert.False(Covers(write, before));
    }
}
