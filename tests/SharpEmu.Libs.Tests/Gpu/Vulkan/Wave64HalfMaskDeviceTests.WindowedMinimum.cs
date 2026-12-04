// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.ShaderCompiler;
using Xunit;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.Libs.Tests.Gpu.Vulkan;

public partial class Wave64HalfMaskDeviceTests
{
    // A spherical-harmonics de-ringing loop takes the minimum of a value over all 64 lanes once per step:
    // S_ORN2_SAVEEXEC_B64 of EXEC, +inf for the lanes the wave did not start with, V_MIN_F32 DPP row_shr:1/2/4/8,
    // V_PERMLANEX16 with BOUND_CTRL, V_READLANE 31 and 63 and a final V_MIN_F32 of the two. Each step plants its
    // minimum in a different lane, in either half.
    [Fact]
    public void LoopedWaveMinimum_FindsEachStepsMinimumInEitherHalf()
    {
        if (!Ready()) return;
        var minusOne = Gen5Operand.Source(193);
        Lane();
        Add(Vop1(0, "VCvtF32U32", 8, Gen5Operand.Vector(2)));
        Add(MoveVector(0, 4, 0));
        Add(MoveScalar(0, 16, 0));
        var top = Add(Sop2(0, "SMulI32", 21, Gen5Operand.Scalar(16), Operand(23)));
        Add(Sop2(0, "SAddU32", 21, Gen5Operand.Scalar(21), Operand(40)));
        Add(Sop2(0, "SAndB32", 21, Gen5Operand.Scalar(21), Operand(63)));
        Add(Sop2(0, "SAddU32", 23, Gen5Operand.Scalar(16), Operand(1)));
        Add(Vop1(0, "VCvtF32I32", 10, Gen5Operand.Scalar(23)));
        Add(Vop2(0, "VMulF32", 10, Operand(0xC47A0000), Gen5Operand.Vector(10)));
        Add(Vopc(0, "VCmpEqU32", Gen5Operand.Scalar(21), 2));
        Add(Vop2(0, "VCndmaskB32", 51, Gen5Operand.Vector(8), Gen5Operand.Vector(10)));
        Add(Sop1(0, "SOrn2SaveexecB64", Vcc, Gen5Operand.Scalar(Exec)));
        Add(Vop2(0, "VCndmaskB32", 53, Operand(0x7F800000), Gen5Operand.Vector(51)));
        foreach (var shift in new uint[] { 1, 2, 4, 8 })
        {
            Add(Vop2(0, "VMinF32", 53, Gen5Operand.Vector(53), Gen5Operand.Vector(53)) with
            {
                Control = new Gen5DppControl(0x110 | shift, false, false, 0, 0, 15, 15),
            });
        }
        Add(Vop3(0, "VPermlanex16B32", 52, Gen5Operand.Vector(53), minusOne, minusOne) with
        {
            Control = new Gen5Vop3Control(0, 0, 0, false, 2, null),
        });
        Add(Vop2(0, "VMinF32", 53, Gen5Operand.Vector(53), Gen5Operand.Vector(52)));
        Add(Sop1(0, "SMovB64", Exec, Gen5Operand.Scalar(Vcc)));
        Add(ReadLane(0, 40, 53, 31));
        Add(ReadLane(0, 41, 53, 63));
        Add(Vop3(0, "VMinF32", 51, Gen5Operand.Scalar(40), Gen5Operand.Scalar(41)));
        Add(ReadFirstLane(0, 42, 51));
        Add(new Gen5ShaderInstruction(0, Gen5ShaderEncoding.Vop3, "VWritelaneB32", [0u, 0u],
            [Gen5Operand.Scalar(42), Gen5Operand.Scalar(16), Gen5Operand.Scalar(0)], [Gen5Operand.Vector(4)], null));
        Add(Sop2(0, "SAddI32", 16, Gen5Operand.Scalar(16), Operand(1)));
        Add(Sopc(0, "SCmpLtI32", Gen5Operand.Scalar(16), Operand(3)));
        var back = Add(Branch(0, "SCbranchScc1", 0));
        Point(back, top);

        var lanes = Run(laneLocal: false);
        for (uint lane = 0; lane < 64; lane++)
        {
            var expected = lane < 3 ? BitConverter.SingleToUInt32Bits(-1000f * (lane + 1)) : 0u;
            Assert.True(expected == lanes[lane],
                $"lane {lane}: {BitConverter.UInt32BitsToSingle(lanes[lane])} ({lanes[lane]:X8}), expected {BitConverter.UInt32BitsToSingle(expected)}");
        }
    }

    // VCC as two plain scalar registers in a wave64 program: a window width in VCC_LO and 1/pi in VCC_HI feed VALU
    // operands, as the de-ringing step does.
    [Fact]
    public void VccHalvesAsScalarData_FeedVectorOperandsInBothHalves()
    {
        if (!Ready()) return;
        Lane();
        Add(MoveScalar(0, Vcc + 1, 0x3EA2F983));
        Add(MoveScalar(0, Vcc, 0x4185999A));
        Add(Vop1(0, "VRcpF32", 53, Gen5Operand.Scalar(Vcc)));
        Add(Vop3(0, "VMulF32", 52, Gen5Operand.Scalar(Vcc + 1), Gen5Operand.Scalar(Vcc)));
        Add(Vop2(0, "VMulF32", 4, Gen5Operand.Vector(53), Gen5Operand.Vector(52)));

        var lanes = Run();
        var expected = BitConverter.SingleToUInt32Bits(1f / 16.7f * (16.7f * 0.31830987f));
        for (uint lane = 0; lane < 64; lane++)
        {
            Assert.True(Math.Abs(BitConverter.UInt32BitsToSingle(lanes[lane]) - 0.31830987f) < 1e-5f,
                $"lane {lane}: {BitConverter.UInt32BitsToSingle(lanes[lane])} ({lanes[lane]:X8}), expected {BitConverter.UInt32BitsToSingle(expected)}");
        }
    }

    // VCC is a lane mask for one instruction and two data registers for the next: V_READLANE into VCC_LO and
    // VCC_HI, then a VALU operation of both, in a program that is not lane-local.
    [Theory]
    [InlineData(5u, 50u)]
    [InlineData(50u, 5u)]
    public void VccHalvesReadFromLanes_KeepTheirDataInBothHalves(uint lowLane, uint highLane)
    {
        if (!Ready()) return;
        Lane();
        Add(Vop2(0, "VAddU32", 3, Operand(100), Gen5Operand.Vector(2)));
        Add(Vopc(0, "VCmpLtU32", Operand(40), 2));
        Add(Vop2(0, "VCndmaskB32", 5, Gen5Operand.Vector(3), Operand(7)));
        Add(ReadLane(0, Vcc, 3, lowLane));
        Add(ReadLane(0, Vcc + 1, 3, highLane));
        Add(Vop3(0, "VAddU32", 4, Gen5Operand.Scalar(Vcc), Gen5Operand.Scalar(Vcc + 1)));
        Add(Vop3(0, "VLshlAddU32", 4, Gen5Operand.Vector(4), Operand(8), Gen5Operand.Vector(5)));

        var lanes = Run(laneLocal: false);
        for (uint lane = 0; lane < 64; lane++)
        {
            var expected = ((200 + lowLane + highLane) << 8) + (lane > 40 ? 7 : lane + 100);
            Assert.True(expected == lanes[lane], $"lane {lane}: {lanes[lane]:X8}, expected {expected:X8}");
        }
    }
}
