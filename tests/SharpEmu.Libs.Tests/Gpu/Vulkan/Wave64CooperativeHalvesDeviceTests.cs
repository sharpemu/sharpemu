// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.ShaderCompiler;
using Xunit;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.Libs.Tests.Gpu.Vulkan;

public sealed class Wave64CooperativeHalvesDeviceTests(HeadlessVulkanFixture fixture) : Wave64HalfMaskDeviceTests(fixture)
{
    protected override bool HostSubgroup32 => true;

    protected override bool HalvesCooperate => true;

    [Theory]
    [InlineData(5u)]
    [InlineData(45u)]
    public void ALaneOfEitherHalfReachesTheWholeWaveOnEveryIteration(uint lane)
    {
        if (!Ready()) return;
        Lane();
        Add(MoveScalar(0, 30, 0));
        Add(MoveVector(0, 4, 0));
        var loop = Add(Vop2(0, "VAddU32", 3, Gen5Operand.Scalar(30), Gen5Operand.Vector(2)));
        Add(ReadLane(0, 20, 3, lane));
        Add(Vop2(0, "VAddU32", 4, Gen5Operand.Scalar(20), Gen5Operand.Vector(4)));
        Add(Sop2(0, "SAddU32", 30, Gen5Operand.Scalar(30), Operand(1)));
        Add(Sopc(0, "SCmpLtU32", Gen5Operand.Scalar(30), Operand(3)));
        var back = Add(Branch(0, "SCbranchScc1", 0));
        Point(back, loop);

        Assert.All(Run(laneLocal: false), value => Assert.Equal(3 * lane + 3, value));
    }
}
