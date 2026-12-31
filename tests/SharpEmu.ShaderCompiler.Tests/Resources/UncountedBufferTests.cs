// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.ShaderCompiler.Resources;
using Xunit;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.ShaderCompiler.Tests.Resources;

// The plan keeps where a V# starts when only the running program knows how many records it has.
public sealed class UncountedBufferTests
{
    // Stores through s[8:11]. Their count is loaded into v4.
    private static ShaderResourcePlan Plan(Gen5ShaderInstruction count, params Gen5ShaderInstruction[] start)
    {
        var next = start[^1].Pc + 8;
        var plan = Extract(Program([BufferLoad(0, 0), count, MoveScalar(12, 11, 0), .. start, BufferStore(next, 8), EndProgram(next + 8)]), userDataCount: 8);
        plan.ReleaseAccesses();
        return plan;
    }

    [Fact]
    public void AStartInTheUserDataOrTheTableIsKept()
    {
        var counted = ReadFirstLane(8, 10, 4);
        var user = Plan(counted, MoveScalarRegister(16, 8, 4), Sop2(20, "SOrB32", 9, Gen5Operand.Scalar(5), Operand(16u << 16)));
        var (low, _) = Assert.Single(user.UncountedBuffers);
        Assert.Equal((ScalarValueKind.UserData, 4u), (low.Kind, low.UserDataRegister));
        Assert.True(user.Info.WritesDeviceAddresses);

        var table = Plan(counted, ScalarLoad(16, 6, 8, count: 2, immediateOffset: 32));
        Assert.Equal(ScalarValueKind.ResourceTableWord, Assert.Single(table.UncountedBuffers).Low.Kind);
    }

    [Fact]
    public void ABoundBufferAndAStartFromALaneAreNot()
    {
        Assert.Empty(Plan(MoveScalar(8, 10, 64), MoveScalarRegister(16, 8, 4), MoveScalarRegister(20, 9, 5)).UncountedBuffers);
        var lane = Plan(ReadFirstLane(8, 10, 4), ReadFirstLane(16, 8, 4), ReadFirstLane(20, 9, 4));
        Assert.True(lane.Info.WritesDeviceAddresses);
        Assert.Empty(lane.UncountedBuffers);
    }
}
