// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Ir;
using Xunit;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.ShaderCompiler.Tests;

// How the poll's value is followed to the branch that leaves the poll loop. Each program polls a status word GLC at pc 0
// (into v8), waits for it at pc 8 and loops back to pc 0 while it reads zero; the wait at pc 8 is the acquire when the
// branch reads the polled value and a GLC read follows the loop.
public sealed class Gen5ReadOrderAnalysisTests
{
    private const uint Resource = 4;
    private const uint VmWait = 0xBF8C3F70;

    // A scalar move between the compare and the branch keeps SCC.
    [Fact]
    public void AScalarMoveBetweenTheCompareAndTheBranchKeepsTheDecision()
    {
        Assert.Equal([8u], Waits([
            Poll(0, "BufferLoadDword"),
            Wait(8),
            ReadFirstLane(12, 30, 8),
            Sopc(16, "SCmpEqU32", Gen5Operand.Scalar(30), Operand(0)),
            MoveScalar(20, 40, 5),
            Branch(24, "SCbranchScc1", -7),
            .. Sums(28)]));
    }

    // A two-component D16 load fills both halves of its register: the branch decides on the high half.
    [Fact]
    public void APackedD16LoadIsFollowedInBothHalves()
    {
        Assert.Equal([8u], Waits([
            Poll(0, "BufferLoadFormatD16Xy"),
            Wait(8),
            // v9 = v8's high half (SDWA src0_sel WORD_1).
            new Gen5ShaderInstruction(12, Gen5ShaderEncoding.Vop1, "VMovB32", [0u, 0u], [Gen5Operand.Vector(8)],
                [Gen5Operand.Vector(9)], new Gen5SdwaControl(6, 0, 5, 6, false, false, 0, 0, 0, false, null)),
            ReadFirstLane(20, 30, 9),
            Sopc(24, "SCmpEqU32", Gen5Operand.Scalar(30), Operand(0)),
            Branch(28, "SCbranchScc1", -8),
            .. Sums(32)]));
    }

    // A buffer store's data and a non-returning atomic's operand are read, not written (the decoder lists them as
    // destinations): the polled value they pass on is still in v8 for the compare.
    [Theory]
    [InlineData("BufferStoreDword")]
    [InlineData("BufferAtomicAdd")]
    public void AStoreOfThePolledValueKeepsIt(string opcode)
    {
        var store = BufferAccess(12, opcode, Resource, offset: 32, offsetEnabled: true, vectorData: 8) with
        {
            Destinations = [Gen5Operand.Vector(8)],
        };
        Assert.Equal([8u], Waits([
            Poll(0, "BufferLoadDword"),
            Wait(8),
            store,
            ReadFirstLane(20, 30, 8),
            Sopc(24, "SCmpEqU32", Gen5Operand.Scalar(30), Operand(0)),
            Branch(28, "SCbranchScc1", -8),
            .. Sums(32)]));
    }

    // A DPP move keeps the old value in the lanes whose source row is off: v8 still holds the polled value there.
    [Fact]
    public void ADppWriteKeepsThePolledValue()
    {
        Assert.Equal([8u], Waits([
            Poll(0, "BufferLoadDword"),
            Wait(8),
            new Gen5ShaderInstruction(12, Gen5ShaderEncoding.Vop1, "VMovB32", [0u, 0u], [Gen5Operand.Vector(20)],
                [Gen5Operand.Vector(8)], new Gen5DppControl(0x111, false, false, 0, 0, 0xF, 0x5)),
            ReadFirstLane(20, 30, 8),
            Sopc(24, "SCmpEqU32", Gen5Operand.Scalar(30), Operand(0)),
            Branch(28, "SCbranchScc1", -8),
            .. Sums(32)]));
    }

    // A poll loop with no GLC read after it: only the next iteration's poll follows the branch, and that poll makes its
    // own decision, so the wait inside the loop stays free.
    [Fact]
    public void APollWithNothingReadBehindItsLoopGetsNoAcquire()
    {
        Assert.Empty(Waits([
            Poll(0, "BufferLoadDword"),
            Wait(8),
            ReadFirstLane(12, 30, 8),
            Sopc(16, "SCmpEqU32", Gen5Operand.Scalar(30), Operand(0)),
            Branch(20, "SCbranchScc1", -6),
            BufferAccess(24, "BufferStoreDword", Resource, offset: 64, offsetEnabled: true, vectorData: 8),
            EndProgram(32)]));

        // The same loop with the sums read behind it keeps its acquire.
        Assert.Equal([8u], Waits([
            Poll(0, "BufferLoadDword"),
            Wait(8),
            ReadFirstLane(12, 30, 8),
            Sopc(16, "SCmpEqU32", Gen5Operand.Scalar(30), Operand(0)),
            Branch(20, "SCbranchScc1", -6),
            .. Sums(24)]));
    }

    private static uint[] Waits(Gen5ShaderInstruction[] instructions) =>
        Gen5ReadOrderAnalysis.AcquireWaits(instructions).Order().ToArray();

    private static Gen5ShaderInstruction Poll(uint pc, string opcode) =>
        Glc(BufferAccess(pc, opcode, Resource, offset: 16, offsetEnabled: true, vectorData: 8));

    // The sums (GLC, x4), a wait and a store of what was read.
    private static Gen5ShaderInstruction[] Sums(uint pc) =>
    [
        Glc(BufferAccess(pc, "BufferLoadDwordx4", Resource, offsetEnabled: true, vectorData: 12, dwords: 4)),
        Wait(pc + 8),
        BufferAccess(pc + 12, "BufferStoreDwordx4", Resource, offset: 64, offsetEnabled: true, vectorData: 12, dwords: 4),
        EndProgram(pc + 20),
    ];

    private static Gen5ShaderInstruction Glc(Gen5ShaderInstruction instruction) =>
        instruction with { Control = ((Gen5BufferMemoryControl)instruction.Control!) with { Glc = true } };

    private static Gen5ShaderInstruction Wait(uint pc) => new(pc, Gen5ShaderEncoding.Sopp, "SWaitcnt", [VmWait], [], [], null);
}
