// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.InteropServices;
using SharpEmu.GnmMode.Shaders;
using SharpEmu.HLE;
using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Ir;
using Xunit;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.Libs.Tests.Gpu.Vulkan;

public sealed class Wave64Subgroup32DeviceTests(HeadlessVulkanFixture fixture) : Wave64HalfMaskDeviceTests(fixture)
{
    protected override bool HostSubgroup32 => true;

    [Fact]
    public void OrdinaryDsAddressingIsRefusedForBothDecoders()
    {
        // Zero M0 before an ordinary ds_write_b32 v0, v1.
        uint[] words = [0xB07C0000, 0xD8340000, 0x00000100, 0xBF810000];
        var bytes = MemoryMarshal.AsBytes(words.AsSpan());
        var memory = new FakeCpuMemory(0x1000, bytes.Length);
        Assert.True(memory.TryWrite(0x1000, bytes));
        Assert.True(GcnShaderDecoder.TryDecode(memory, 0x1000, (uint)bytes.Length, out var gcn, out var error), error);
        Assert.True(Gen5ShaderTranslator.TryDecodeProgram(new CpuContext(memory, Generation.Gen5), 0x1000, out var gen5, out error), error);
        foreach (var program in new[] { gcn, gen5 })
        {
            Assert.Equal("DsWriteB32", program.Instructions[1].Opcode);
            Assert.False(Gen5WaveLaneLocalAnalysis.IsLaneLocal(program, new HashSet<uint>(), 64, out var reason));
            Assert.Contains("LDS", reason);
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
    public void PrivateAddtidSpillsMatchPairedLanesAcrossMaskedWrites()
    {
        if (!Ready()) return;
        Lane();
        var m0 = Gen5Operand.Scalar(124);
        Add(MoveScalar(0, 124, 0));
        Add(Vop2(0, "VAddU32", 3, Operand(0x10000), Gen5Operand.Vector(2)));
        Add(DataShare(0, "DsWriteAddtidB32", false, [m0, Gen5Operand.Vector(2)], []));
        Add(DataShare(0, "DsWriteAddtidB32", false, [m0, Gen5Operand.Vector(3)], [], offset1: 1));
        Add(Vopc(0, "VCmpxLeU32", Operand(37), 2));
        Add(DataShare(0, "DsWriteAddtidB32", false, [m0, Gen5Operand.Vector(3)], []));
        Add(Sop1(0, "SMovB64", Exec, AllLanes));
        Add(DataShare(0, "DsReadAddtidB32", false, [m0], [4]));
        Add(DataShare(0, "DsReadAddtidB32", false, [m0], [6], offset1: 1));
        Add(Vop2(0, "VAddU32", 4, Gen5Operand.Vector(6), Gen5Operand.Vector(4)));

        var paired = Run(localDataShareDwords: 128, sizeX: 64, sizeY: 1, laneLocal: false);
        var halves = Run(localDataShareDwords: 128, sizeX: 64, sizeY: 1, laneLocal: true,
            needsHalfWaveSubgroups: true, privateSpills: true);
        Assert.Equal(paired, halves);
        for (uint lane = 0; lane < 64; lane++)
        {
            Assert.Equal((lane >= 37 ? 0x20000u : 0x10000u) + 2 * lane, halves[lane]);
        }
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
    public void PairedAluKeepsInactiveValuesForOtherLanesAndRestoredExec()
    {
        if (!Ready()) return;
        Lane();
        Add(MoveVector(0, 4, 83));
        Add(Vopc(0, "VCmpxLeU32", Operand(13), 2));
        Add(Vop2(0, "VXorB32", 4, Operand(37), Gen5Operand.Vector(2)));
        Add(Vopc(0, "VCmpxGtU32", Operand(51), 2));
        Add(ReadLane(0, 18, 4, 0));
        Add(Vop2(0, "VAddU32", 4, Gen5Operand.Scalar(18), Gen5Operand.Vector(4)));
        Add(Sop1(0, "SMovB64", Exec, AllLanes));
        Add(Vop2(0, "VAddU32", 4, Operand(1), Gen5Operand.Vector(4)));

        var lanes = Run(laneLocal: false);
        for (uint lane = 0; lane < 64; lane++)
        {
            var first = lane < 13 ? 83u : lane ^ 37u;
            Assert.Equal(first + (lane is >= 13 and < 51 ? 83u : 0u) + 1, lanes[lane]);
        }
    }

    [Theory]
    [InlineData("VMacF32")]
    [InlineData("VFmacF32")]
    [InlineData("VFmacLegacyF32")]
    [InlineData("VDot2cF32F16")]
    public void PairedAccumulatorPreservesInactiveBitsAcrossNarrowingAndRestore(string opcode)
    {
        if (!Ready()) return;
        Lane();
        Add(ReadLane(0, 18, 2, 13));
        Add(MoveVector(0, 4, 0x80000000));
        Add(MoveVector(0, 6, opcode == "VDot2cF32F16" ? 0x3C003C00u : BitConverter.SingleToUInt32Bits(1)));
        Add(Vopc(0, "VCmpxLeU32", Gen5Operand.Scalar(18), 2));
        Add(Vop1(0, "VCvtF32U32", 4, Gen5Operand.Vector(2)));
        Add(Vopc(0, "VCmpxGtU32", Operand(51), 2));
        var factor = opcode == "VDot2cF32F16" ? 0x3C003C00u : BitConverter.SingleToUInt32Bits(2);
        Add(Vop2(0, opcode, 4, Operand(factor), Gen5Operand.Vector(6)));
        Add(Vop2(0, opcode, 4, Operand(factor), Gen5Operand.Vector(6)));
        Add(Sop1(0, "SMovB64", Exec, AllLanes));

        var lanes = Run(laneLocal: false);
        for (uint lane = 0; lane < 64; lane++)
        {
            var expected = lane < 13 ? 0x80000000u : BitConverter.SingleToUInt32Bits(lane < 51 ? lane + 4 : lane);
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

        var lanes = Run(localDataShareDwords: 128, sizeX: 16, sizeY: 8, laneLocal: false);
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
}
