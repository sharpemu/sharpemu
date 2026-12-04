// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.ShaderCompiler.Tests.Resources;
using SharpEmu.ShaderCompiler.Vulkan;
using Xunit;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.ShaderCompiler.Tests;

// A scalar branch on VCC or EXEC tests the whole wave. A request with SubgroupVotesAsBallots tests a ballot against zero
// instead of voting, so the module has no OpGroupNonUniformAny and needs no vote capability.
public sealed class Gen5SubgroupVoteTests
{
    private const uint GroupNonUniformVoteCapability = 62;

    [Theory]
    [InlineData("SCbranchVccz", false)]
    [InlineData("SCbranchVccz", true)]
    [InlineData("SCbranchVccnz", false)]
    [InlineData("SCbranchVccnz", true)]
    public void BranchesOnVccVoteOrTestABallot(string branch, bool ballots)
    {
        var module = Compile(Program(
            Vopc(0, "VCmpEqU32", Operand(5), 0),
            Branch(4, branch, 2),
            MoveVector(8, 1, 2),
            Branch(12, "SBranch", 1),
            MoveVector(16, 1, 1),
            Vop2(20, "VLshlrevB32", 2, Operand(2), Gen5Operand.Vector(0)),
            BufferAccess(24, "BufferStoreDword", 8, vectorData: 1, offsetEnabled: true, vectorAddress: 2),
            EndProgram(32)), ballots);

        AssertVoteForm(module, ballots);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BranchesOnExecVoteOrTestABallot(bool ballots)
    {
        var module = Compile(Program(
            Vopc(0, "VCmpxGtU32", Operand(5), 0),
            Branch(4, "SCbranchExecz", 2),
            MoveVector(8, 1, 2),
            Vop2(12, "VLshlrevB32", 2, Operand(2), Gen5Operand.Vector(0)),
            BufferAccess(16, "BufferStoreDword", 8, vectorData: 1, offsetEnabled: true, vectorAddress: 2),
            EndProgram(24)), ballots);

        AssertVoteForm(module, ballots);
    }

    private static void AssertVoteForm(SpirvModuleInspector module, bool ballots)
    {
        Assert.Equal(!ballots, module.Opcodes.Contains((ushort)SpirvOp.GroupNonUniformAny));
        Assert.Equal(!ballots, module.Capabilities.Contains(GroupNonUniformVoteCapability));
        if (ballots)
        {
            Assert.Contains((ushort)SpirvOp.GroupNonUniformBallot, module.Opcodes);
        }
    }

    private static SpirvModuleInspector Compile(Gen5ShaderProgram program, bool ballots)
    {
        var (plan, resources, layout) = Prepare(program);
        var request = new ShaderCompileRequest(plan, resources, layout)
        {
            LocalSizeX = 32, ThreadCountX = 32, WaveSize = 32, SubgroupVotesAsBallots = ballots,
        };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        return new SpirvModuleInspector(shader.Spirv);
    }
}
