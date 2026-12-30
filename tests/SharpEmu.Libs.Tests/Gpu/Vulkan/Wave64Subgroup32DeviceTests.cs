// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.ShaderCompiler;
using Xunit;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.Libs.Tests.Gpu.Vulkan;

public sealed class Wave64Subgroup32DeviceTests(HeadlessVulkanFixture fixture) : Wave64HalfMaskDeviceTests(fixture)
{
    protected override bool HostSubgroup32 => true;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PrivateAddtidSpillsKeepInactiveLanesAcrossMaskedWrites(bool skipWithoutLanes)
    {
        if (!Ready()) return;
        Lane();
        var m0 = Gen5Operand.Scalar(124);
        Add(MoveScalar(0, 124, 0));
        Add(Vop2(0, "VAddU32", 3, Operand(0x10000), Gen5Operand.Vector(2)));
        Add(DataShare(0, "DsWriteAddtidB32", false, [m0, Gen5Operand.Vector(2)], []));
        Add(DataShare(0, "DsWriteAddtidB32", false, [m0, Gen5Operand.Vector(3)], [], offset1: 1));
        Add(Vopc(0, "VCmpxLeU32", Operand(37), 2));
        // The first half has no lane left and may skip the write. The reload is then in another block.
        var skip = Add(skipWithoutLanes ? Branch(0, "SCbranchExecz", 0) : Nop(0));
        Add(DataShare(0, "DsWriteAddtidB32", false, [m0, Gen5Operand.Vector(3)], []));
        var join = Add(Sop1(0, "SMovB64", Exec, AllLanes));
        if (skipWithoutLanes) Point(skip, join);
        Add(DataShare(0, "DsReadAddtidB32", false, [m0], [4]));
        Add(DataShare(0, "DsReadAddtidB32", false, [m0], [6], offset1: 1));
        Add(Vop2(0, "VAddU32", 4, Gen5Operand.Vector(6), Gen5Operand.Vector(4)));

        var halves = Run(localDataShareDwords: 128, sizeX: 64, sizeY: 1, laneLocal: true,
            needsHalfWaveSubgroups: true, privateSpills: true);
        for (uint lane = 0; lane < 64; lane++)
            Assert.Equal((lane >= 37 ? 0x20000u : 0x10000u) + 2 * lane, halves[lane]);

        // A dispatch limit can leave the wave incomplete. Both settings must use the same shared path.
        byte[] Partial(bool enabled)
        {
            byte[] module = [];
            Run(localDataShareDwords: 128, sizeX: 64, sizeY: 1, dispatchLimits: [(41, 1)],
                privateSpills: enabled, probe: bytes => module = bytes);
            return module;
        }
        Assert.Equal(Partial(false), Partial(true));
    }

    [Fact]
    public void LaneLocalArithmetic_UsesPairedLanesUnlessHalfWavesAreEnabled()
    {
        if (!Ready()) return;
        Lane(rowShift: 4);
        Add(Vop2(0, "VAddU32", 4, Operand(17), Gen5Operand.Vector(2)));

        var lanes = Run(sizeX: 16, sizeY: 16, laneLocal: true);
        for (uint index = 0; index < 256; index++)
        {
            Assert.Equal(index + 17, lanes[index]);
        }
    }

    [Theory]
    [InlineData(45u)]
    [InlineData(7u)]
    public void ReadLane_ReadsEitherHalfOfTheWave(uint lane)
    {
        if (!Ready()) return;
        Lane();
        Add(Vop2(0, "VAddU32", 3, Operand(100), Gen5Operand.Vector(2)));
        Add(ReadLane(0, 20, 3, lane));
        Add(MoveVectorFromScalar(0, 4, 20));

        Assert.All(Run(laneLocal: false), value => Assert.Equal(100 + lane, value));
    }

    [Fact]
    public void HalfWavePredicatesMatchTheSavedMaskAcrossBothHalves()
    {
        if (!Ready()) return;
        Lane();
        Add(Vopc(0, "VCmpxLeU32", Operand(13), 2));
        Add(Vopc(0, "VCmpGtU32", Operand(51), 2));
        Add(Sop1(0, "SMovB64", 20, Gen5Operand.Scalar(Vcc)));
        Add(Sop1(0, "SMovB64", Exec, AllLanes));
        Add(Vop2(0, "VCndmaskB32", 4, Operand(0), Gen5Operand.Vector(2)));
        Add(Vop3(0, "VCndmaskB32", 5, Operand(0), Operand(100), Gen5Operand.Scalar(20)));
        Add(Vop2(0, "VAddU32", 4, Gen5Operand.Vector(5), Gen5Operand.Vector(4)));

        var lanes = Run(laneLocal: true, needsHalfWaveSubgroups: true);
        for (uint lane = 0; lane < 64; lane++)
            Assert.Equal(lane is >= 13 and < 51 ? lane + 100 : 0u, lanes[lane]);
    }

    [Fact]
    public void PairedAccumulatorPreservesInactiveBitsAcrossNarrowingAndRestore()
    {
        if (!Ready()) return;
        Lane();
        Add(ReadLane(0, 18, 2, 13));
        Add(MoveVector(0, 4, 0x80000000));
        Add(MoveVector(0, 6, BitConverter.SingleToUInt32Bits(1)));
        Add(Vopc(0, "VCmpxLeU32", Gen5Operand.Scalar(18), 2));
        Add(Vop1(0, "VCvtF32U32", 4, Gen5Operand.Vector(2)));
        Add(Vopc(0, "VCmpxGtU32", Operand(51), 2));
        for (var i = 0; i < 2; i++)
            Add(Vop2(0, "VMacF32", 4, Operand(BitConverter.SingleToUInt32Bits(2)), Gen5Operand.Vector(6)));
        Add(ReadLane(0, 18, 4, 0)); // The inactive lane must still hold negative zero.
        Add(Vop2(0, "VXorB32", 4, Gen5Operand.Scalar(18), Gen5Operand.Vector(4)));
        Add(Sop1(0, "SMovB64", Exec, AllLanes));

        var lanes = Run(laneLocal: false);
        for (uint lane = 0; lane < 64; lane++)
        {
            var expected = lane < 13 ? 0x80000000u : BitConverter.SingleToUInt32Bits(lane < 51 ? lane + 4 : lane);
            if (lane is >= 13 and < 51) expected ^= 0x80000000u;
            Assert.Equal(expected, lanes[lane]);
        }
    }

    [Fact]
    public void WriteLane_WritesOneLaneOfTheUpperHalf()
    {
        if (!Ready()) return;
        Lane();
        Add(MoveVector(0, 4, 1));
        Add(MoveScalar(0, 20, 9));
        Add(WriteLane(0, 4, 20, 50));

        var lanes = Run(laneLocal: false);
        for (uint lane = 0; lane < 64; lane++)
        {
            Assert.Equal(lane == 50 ? 9u : 1u, lanes[lane]);
        }
    }

    [Fact]
    public void SuccessiveExecComparisons_PreserveSelectedLanesInBothHalves()
    {
        if (!Ready()) return;
        Lane(rowShift: 3);
        Add(MoveVector(0, 4, 0));
        Add(Vop2(0, "VAndB32", 3, Operand(1), Gen5Operand.Vector(1)));
        Add(Vop2(0, "VAndB32", 6, Operand(1), Gen5Operand.Vector(0)));
        Add(Vopc(0, "VCmpxEqU32", Operand(0), 3));
        Add(Vopc(0, "VCmpxEqU32", Operand(0), 6));
        var skip = Add(Branch(0, "SCbranchExecz", 0));
        Add(Sop1(0, "SBcnt1I32B64", 14, Gen5Operand.Scalar(Exec)));
        Add(MoveVectorFromScalar(0, 4, 14));
        var join = Add(Sop1(0, "SMovB64", Exec, AllLanes));
        Point(skip, join);

        var lanes = Run(sizeX: 8, sizeY: 8);
        for (int lane = 0; lane < lanes.Length; lane++)
        {
            bool selected = (lane % 8 & 1) == 0 && (lane / 8 & 1) == 0;
            Assert.Equal(selected ? 16u : 0u, lanes[lane]);
        }
    }

    [Fact]
    public void PairedLaunchKeepsPartialWavesAndDispatchLimits()
    {
        if (!Ready()) return;
        Lane();
        Add(Sop1(0, "SBcnt1I32B64", 14, Gen5Operand.Scalar(Exec)));
        Add(Vop2(0, "VAddU32", 4, Gen5Operand.Scalar(14), Gen5Operand.Vector(2)));
        const uint unbounded = ShaderCompileRequest.UnboundedThreadCount;
        var full = Run(sizeX: 128, sizeY: 1, laneLocal: false, fixedThreadsX: unbounded, fixedThreadsY: unbounded);
        var tail = Run(sizeX: 96, sizeY: 1, laneLocal: false, fixedThreadsX: unbounded, fixedThreadsY: unbounded);
        var bounded = Run(sizeX: 64, sizeY: 1, laneLocal: false, fixedThreadsX: unbounded, fixedThreadsY: unbounded,
            dispatchLimits: [(41, 1)]);
        for (uint i = 0; i < full.Length; i++)
        {
            Assert.Equal(i + 64, full[i]);
            if (i < tail.Length) Assert.Equal(i + (i < 64 ? 64u : 32u), tail[i]);
            if (i < bounded.Length) Assert.Equal(i < 41 ? i + 41 : 0, bounded[i]);
        }
    }

    [Fact]
    public void EveryWaveOfALargeGroup_CountsItsOwnLanes()
    {
        if (!Ready()) return;
        Lane(rowShift: 4);
        CompareTo("VCmpLtU32", 10, Gen5Operand.Vector(2), Operand(100));
        Add(Sop1(0, "SBcnt1I32B64", 14, Gen5Operand.Scalar(10)));
        Add(MoveVectorFromScalar(0, 4, 14));

        var lanes = Run(sizeX: 16, sizeY: 16, laneLocal: false);
        for (uint index = 0; index < 256; index++)
        {
            var wave = index / 64;
            Assert.Equal(wave == 0 ? 64u : wave == 1 ? 36u : 0u, lanes[index]);
        }
    }

    [Fact]
    public void APartialWave_HasOnlyItsThreadsInExec()
    {
        if (!Ready()) return;
        Lane();
        Add(Sop1(0, "SBcnt1I32B64", 14, Gen5Operand.Scalar(Exec)));
        Add(MoveVectorFromScalar(0, 4, 14));

        Assert.All(Run(sizeX: 8, sizeY: 6, laneLocal: false), value => Assert.Equal(48u, value));
    }

    [Theory]
    [InlineData("DsAppend", 17u, 81u, 0u)]
    [InlineData("DsConsume", 145u, 81u, 0u)]
    [InlineData("DsAppend", 17u, 81u, 16u)]
    [InlineData("DsConsume", 145u, 81u, 16u)]
    public void TwoWavesReserveDistinctRangesInOneLocalCounter(string opcode, uint initial, uint next, uint m0)
    {
        if (!Ready()) return;
        Lane(rowShift: 4);
        Add(MoveScalar(0, 124, m0));
        Add(MoveVector(0, 3, initial));
        Add(MoveVector(0, 6, m0 + 4));
        Add(Vopc(0, "VCmpxEqU32", Operand(0), 2));
        Add(DataShare(0, "DsWriteB32", false, [Gen5Operand.Vector(6), Gen5Operand.Vector(3)], []));
        Add(Sop1(0, "SMovB64", Exec, AllLanes));
        Add(new Gen5ShaderInstruction(0, Gen5ShaderEncoding.Sopp, "SBarrier", [0u], [], [], null));
        Add(DataShare(0, opcode, false, [Gen5Operand.Scalar(124)], [4], offset0: 5));

        var lanes = Run(localDataShareDwords: 16, sizeX: 16, sizeY: 8);
        Assert.Equal(new[] { initial, next }.Order(), new[] { lanes[0], lanes[64] }.Order());
        Assert.All(lanes[..64], value => Assert.Equal(lanes[0], value));
        Assert.All(lanes[64..], value => Assert.Equal(lanes[64], value));
    }

    [Fact]
    public void TwoWaves_ExchangeThroughSharedMemoryAfterABarrier()
    {
        if (!Ready()) return;
        Lane(rowShift: 4);
        Add(Vop2(0, "VAddU32", 3, Operand(1), Gen5Operand.Vector(2)));
        Add(Vop2(0, "VLshlrevB32", 6, Operand(2), Gen5Operand.Vector(2)));
        Add(DataShare(0, "DsWriteB32", false, [Gen5Operand.Vector(6), Gen5Operand.Vector(3)], []));
        Add(new Gen5ShaderInstruction(0, Gen5ShaderEncoding.Sopp, "SBarrier", [0u], [], [], null));
        Add(Vop2(0, "VSubU32", 7, Operand(127), Gen5Operand.Vector(2)));
        Add(Vop2(0, "VLshlrevB32", 7, Operand(2), Gen5Operand.Vector(7)));
        Add(DataShare(0, "DsReadB32", false, [Gen5Operand.Vector(7)], [4]));

        var lanes = Run(localDataShareDwords: 128, sizeX: 16, sizeY: 8);
        for (uint index = 0; index < 128; index++)
        {
            Assert.Equal(128 - index, lanes[index]);
        }
    }

    [Fact]
    public void EveryHalfOfALargeGroup_SelectsItsOwnLanes()
    {
        if (!Ready()) return;
        Lane(rowShift: 4);
        CompareTo("VCmpLtU32", 10, Gen5Operand.Vector(2), Operand(100));
        Add(Vop3(0, "VCndmaskB32", 4, Operand(0), Operand(1000), Gen5Operand.Scalar(10)));
        Add(Vop2(0, "VAddU32", 4, Gen5Operand.Vector(2), Gen5Operand.Vector(4)));

        var lanes = Run(sizeX: 16, sizeY: 16, laneLocal: true);
        for (uint index = 0; index < 256; index++)
        {
            Assert.Equal(index < 100 ? 1000 + index : index, lanes[index]);
        }
    }

    [Fact]
    public void APartialLastWave_SelectsOnlyItsThreads()
    {
        if (!Ready()) return;
        Lane(rowShift: 4);
        CompareTo("VCmpGeU32", 10, Gen5Operand.Vector(2), Operand(40));
        Add(Vop3(0, "VCndmaskB32", 4, Operand(0), Operand(2000), Gen5Operand.Scalar(10)));
        Add(Vop2(0, "VAddU32", 4, Gen5Operand.Vector(2), Gen5Operand.Vector(4)));

        var lanes = Run(sizeX: 16, sizeY: 5, laneLocal: true, needsHalfWaveSubgroups: true);
        for (uint index = 0; index < 80; index++)
        {
            Assert.Equal(index >= 40 ? 2000 + index : index, lanes[index]);
        }
    }

    [Theory]
    [InlineData(48u)]
    [InlineData(8u)]
    [InlineData(64u)]
    public void AnExecSkip_LeavesTheInactiveLanesOfEachHalf(uint firstActiveLane)
    {
        if (!Ready()) return;
        Lane();
        Add(MoveVector(0, 4, 5));
        Add(Vopc(0, "VCmpxLeU32", Operand(firstActiveLane), 2));
        var skip = Add(Branch(0, "SCbranchExecz", 0));
        Add(MoveVector(0, 4, 77));
        var join = Add(Sop1(0, "SMovB64", Exec, AllLanes));
        Point(skip, join);

        var lanes = Run(laneLocal: true);
        for (uint lane = 0; lane < 64; lane++)
        {
            Assert.Equal(lane >= firstActiveLane ? 77u : 5u, lanes[lane]);
        }
    }

    [Fact]
    public void AWaterfallLoop_VisitsEveryValueOfEveryHalf()
    {
        if (!Ready()) return;
        Lane(rowShift: 4);
        Add(Vop2(0, "VAndB32", 3, Operand(3), Gen5Operand.Vector(2)));
        Add(Sop1(0, "SMovB64", 30, Gen5Operand.Scalar(Exec)));
        var loop = Add(ReadFirstLane(0, 20, 3));
        CompareTo("VCmpEqU32", 22, Gen5Operand.Vector(3), Gen5Operand.Scalar(20));
        Add(Sop1(0, "SAndSaveexecB64", 24, Gen5Operand.Scalar(22)));
        Add(MoveVectorFromScalar(0, 4, 20));
        Add(Vop2(0, "VAddU32", 4, Operand(100), Gen5Operand.Vector(4)));
        Add(Sop2(0, "SXorB64", Exec, Gen5Operand.Scalar(24), Gen5Operand.Scalar(Exec)));
        var back = Add(Branch(0, "SCbranchExecnz", 0));
        Point(back, loop);
        Add(Sop1(0, "SMovB64", Exec, Gen5Operand.Scalar(30)));

        var lanes = Run(sizeX: 16, sizeY: 16, laneLocal: true);
        for (uint index = 0; index < 256; index++)
        {
            Assert.Equal((index & 3) + 100, lanes[index]);
        }
    }

    // The lights any lane of the wave asks for, visited one by one, the way a tiled light pass does. Lanes 3 and 45 ask for
    // a light of their own, so either half's lights must reach the other. Lane 63 then tells every lane its sum, and a
    // branch that any lane can take adds one.
    [Fact]
    public void ALightLoopOverTheWave_VisitsTheLightsOfBothHalves()
    {
        if (!Ready()) return;
        Lane();
        Add(Vop2(0, "VAndB32", 3, Operand(7), Gen5Operand.Vector(2)));
        Add(Vop2(0, "VLshlrevB32", 3, Gen5Operand.Vector(3), Operand(1)));
        foreach (var (lane, light) in new[] { (3u, 20), (45u, 24) })
        {
            CompareTo("VCmpEqU32", 10, Operand(lane), Gen5Operand.Vector(2));
            Add(Vop3(0, "VCndmaskB32", 6, Operand(0), Operand(1u << light), Gen5Operand.Scalar(10)));
            Add(Vop2(0, "VOrB32", 3, Gen5Operand.Vector(6), Gen5Operand.Vector(3)));
        }

        Add(Sop1(0, "SOrn2SaveexecB64", 12, Gen5Operand.Scalar(Exec)));
        Add(Vop3(0, "VCndmaskB32", 7, Operand(0), Gen5Operand.Vector(3), Gen5Operand.Scalar(12)));
        foreach (var shift in new uint[] { 1, 2, 4, 8 })
            Add(Vop2(0, "VOrB32", 7, Gen5Operand.Vector(7), Gen5Operand.Vector(7)) with { Control = new Gen5DppControl(0x110 + shift, false, false, 0, 0, 0xF, 0xF) });
        Add(Vop3(0, "VPermlanex16B32", 8, Gen5Operand.Vector(7), AllLanes, AllLanes));
        Add(Vop2(0, "VOrB32", 7, Gen5Operand.Vector(7), Gen5Operand.Vector(8)));
        Add(Sop1(0, "SMovB64", Exec, Gen5Operand.Scalar(12)));
        Add(ReadLane(0, 14, 7, 31));
        Add(ReadLane(0, 15, 7, 63));
        Add(Sop2(0, "SOrB32", 14, Gen5Operand.Scalar(14), Gen5Operand.Scalar(15)));
        Add(MoveVector(0, 4, 0));
        var loop = Add(Sopc(0, "SCmpLgU32", Operand(0), Gen5Operand.Scalar(14)));
        var done = Add(Branch(0, "SCbranchScc0", 0));
        Add(Sop1(0, "SFF1I32B32", 16, Gen5Operand.Scalar(14)));
        Add(Vop2(0, "VLshrrevB32", 9, Gen5Operand.Scalar(16), Gen5Operand.Vector(3)));
        Add(Vop2(0, "VAndB32", 9, Operand(1), Gen5Operand.Vector(9)));
        Add(Sop1(0, "SMovB64", 18, Gen5Operand.Scalar(Exec)));
        Add(Vopc(0, "VCmpxNeU32", Operand(0), 9));
        var skip = Add(Branch(0, "SCbranchExecz", 0));
        Add(Vop2(0, "VAddU32", 4, Gen5Operand.Scalar(16), Gen5Operand.Vector(4)));
        Point(skip, Add(Sop1(0, "SMovB64", Exec, Gen5Operand.Scalar(18))));
        Add(Sop1(0, "SBitset0B32", 14, Gen5Operand.Scalar(16)));
        Point(Add(Branch(0, "SBranch", 0)), loop);
        Point(done, Add(ReadLane(0, 17, 4, 63)));
        Add(Vop2(0, "VLshlrevB32", 4, Operand(8), Gen5Operand.Vector(4)));
        Add(Vop2(0, "VAddU32", 4, Gen5Operand.Scalar(17), Gen5Operand.Vector(4)));
        Add(Vopc(0, "VCmpEqU32", Operand(45), 2));
        var none = Add(Branch(0, "SCbranchVccz", 0));
        Add(Vop2(0, "VAddU32", 4, Operand(1), Gen5Operand.Vector(4)));
        Point(none, Add(Nop(0)));

        var lanes = Run();
        uint Lights(uint lane) => (lane & 7) + (lane == 3 ? 20u : lane == 45 ? 24u : 0);
        for (uint lane = 0; lane < 64; lane++)
            Assert.Equal((Lights(lane) << 8) + Lights(63) + 1, lanes[lane]);
    }
}
