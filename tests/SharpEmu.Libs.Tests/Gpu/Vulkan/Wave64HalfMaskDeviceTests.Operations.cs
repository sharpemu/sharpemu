// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.ShaderCompiler;
using Xunit;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.Libs.Tests.Gpu.Vulkan;

public partial class Wave64HalfMaskDeviceTests
{
    [Theory]
    [InlineData("SAndn1WrexecB64", 4u, 4u)]
    [InlineData("SAndn2WrexecB64", 2u, 2u)]
    [InlineData("SAndn1WrexecB32", 4u, 5u)]
    [InlineData("SAndn2WrexecB32", 2u, 5u)]
    public void WrexecUpdatesTheDestinationExecutionMaskAndScc(string opcode, uint lowMask, uint highMask)
    {
        if (!Ready()) return;
        Lane(rowShift: 6);
        Add(MoveVector(0, 4, 0));
        Add(MoveScalar(0, 20, 5));
        Add(MoveScalar(0, 21, 5));
        Add(MoveScalar(0, 24, 3));
        Add(MoveScalar(0, 25, 3));
        Add(Sopc(0, "SCmpEqU32", Operand(0), Operand(1)));
        Add(Sop1(0, "SMovB64", Exec, Gen5Operand.Scalar(20)));
        Add(Sop1(0, opcode, 24, Gen5Operand.Scalar(24)));
        Add(Sop2(0, "SCselectB32", 26, Gen5Operand.Scalar(24), Operand(0)));
        Add(Vop1(0, "VMovB32", 4, Gen5Operand.Scalar(26)));
        Add(Sop1(0, "SMovB64", Exec, AllLanes));

        var result = Run(sizeX: 64, sizeY: 1);
        for (var lane = 0; lane < 64; lane++)
        {
            var mask = lane < 32 ? lowMask : highMask;
            Assert.Equal((mask & (1u << (lane % 32))) != 0 ? lowMask : 0u, result[lane]);
        }
    }

    [Fact]
    public void ComplementaryLaneMasksAppendAtOppositeEndsOfAList()
    {
        if (!Ready()) return;
        Lane(rowShift: 4);
        // Reserve the first 16 dwords for counters. The 112 participating threads span two waves.
        Add(Vopc(0, "VCmpxLeU32", Operand(16), 2));
        Add(Sop1(0, "SMovB64", 20, Gen5Operand.Scalar(Exec)));
        Add(Vop2(0, "VAndB32", 3, Operand(3), Gen5Operand.Vector(2)));
        Add(Vopc(0, "VCmpxEqU32", Operand(0), 3));
        Append(32);
        Add(Vop2(0, "VSubI32", 4, Operand(111), Gen5Operand.Vector(4)));
        Add(Sop2(0, "SAndn2B64", Exec, Gen5Operand.Scalar(20), Gen5Operand.Scalar(Exec)));
        Append(0);
        Add(Sop1(0, "SMovB64", Exec, Gen5Operand.Scalar(20)));
        Add(Vop2(0, "VLshlrevB32", 5, Operand(2), Gen5Operand.Vector(4)));
        Add(BufferAccess(0, "BufferStoreDword", 4, offset: 64, vectorData: 2, offsetEnabled: true, vectorAddress: 5));
        Add(Sop1(0, "SMovB64", Exec, Operand(0)));

        var words = Run(sizeX: 16, sizeY: 8);
        Assert.Equal(84u, words[0]);
        Assert.Equal(28u, words[8]);
        var threads = Enumerable.Range(16, 112).Select(i => (uint)i).ToArray();
        Assert.Equal(threads.Where(i => i % 4 != 0), words[16..100].Order());
        Assert.Equal(threads.Where(i => i % 4 == 0), words[100..].Order());

        void Append(int counterOffset)
        {
            Add(MoveVector(0, 4, 1));
            var atomic = BufferAtomicAdd(0, 4, counterOffset);
            Add(atomic with
            {
                Destinations = [Gen5Operand.Vector(4)],
                Control = ((Gen5BufferMemoryControl)atomic.Control!) with { Glc = true },
            });
        }
    }

    [Theory]
    [InlineData(128u, 40u)]
    [InlineData(128u, 100u)]
    [InlineData(33u, 32u)]
    [InlineData(40u, 50u)]
    [InlineData(0u, 5u)]
    public void CascadeGateCombinesTheFailingLanesOfEachWave(uint bound, uint failing)
    {
        if (!Ready()) return;
        Lane(rowShift: 7);
        Add(MoveVector(0, 4, 0));
        Add(Vopc(0, "VCmpxGtU32", Operand(bound), 2));
        var empty = Add(Branch(0, "SCbranchExecz", 0));
        CompareTo("VCmpEqU32", 10, Gen5Operand.Vector(2), Operand(failing));
        Add(Sop1(0, "SBcnt1I32B64", 12, Gen5Operand.Scalar(10)));
        Add(Vop2(0, "VAddU32", 4, Operand(1), Gen5Operand.Scalar(12)));
        var join = Add(Sop1(0, "SMovB64", Exec, AllLanes));
        Point(empty, join);
        var values = Run(sizeX: 128, sizeY: 1);
        for (uint i = 0; i < values.Length; i++)
            Assert.Equal(i >= bound ? 0u : failing < bound && failing / 64 == i / 64 ? 2u : 1u, values[i]);
    }

    [Fact]
    public void FirstLaneReadsEachWavesValueInsideItsScalarLoop()
    {
        if (!Ready()) return;
        Lane(rowShift: 8);
        Add(Vop2(0, "VLshrrevB32", 3, Operand(6), Gen5Operand.Vector(2)));
        Add(ReadFirstLane(0, 12, 3));
        Add(MoveScalar(0, 13, 0));
        Add(MoveVector(0, 4, 0));
        var loop = Add(ReadFirstLane(0, 14, 3));
        Add(Vop2(0, "VAddU32", 4, Gen5Operand.Scalar(14), Gen5Operand.Vector(4)));
        Add(Sop2(0, "SAddU32", 13, Gen5Operand.Scalar(13), Operand(1)));
        Add(Sopc(0, "SCmpLeU32", Gen5Operand.Scalar(13), Gen5Operand.Scalar(12)));
        Point(Add(Branch(0, "SCbranchScc1", 0)), loop);
        var values = Run(sizeX: 256, sizeY: 1);
        for (uint i = 0; i < values.Length; i++)
            Assert.Equal(i / 64 * (1 + i / 64), values[i]);
    }

    // A group of four guest waves whose program declares all 32 KiB of LDS and clears it, as
    // vfx_triangleClip:CS_CollectTriangles_Meshlets does, keeps its waves' rendezvous: the two-warp exchange lies past
    // the guest's LDS. In the guest's last dwords the clear reset the arrival counters and the next rendezvous never
    // ended (a GPU hang). The guest's own dwords keep what it wrote across the exchanges.
    [Fact]
    public void AProgramClearingAllOfItsLdsKeepsTheWaveRendezvousAndItsData()
    {
        if (!Ready()) return;
        Lane(rowShift: 8);
        Add(Vop2(0, "VAddU32", 6, Operand(7936), Gen5Operand.Vector(2)));
        Add(Vop2(0, "VLshlrevB32", 6, Operand(2), Gen5Operand.Vector(6)));
        Add(MoveVector(0, 3, 0));
        Add(DataShare(0, "DsWriteB32", false, [Gen5Operand.Vector(6), Gen5Operand.Vector(3)], []));
        Add(ReadFirstLane(0, 12, 2));
        Add(Vop2(0, "VAddU32", 3, Operand(5), Gen5Operand.Vector(2)));
        Add(DataShare(0, "DsWriteB32", false, [Gen5Operand.Vector(6), Gen5Operand.Vector(3)], []));
        Add(ReadFirstLane(0, 14, 2));
        Add(DataShare(0, "DsReadB32", false, [Gen5Operand.Vector(6)], [7]));
        Add(Vop2(0, "VAddU32", 4, Gen5Operand.Scalar(12), Gen5Operand.Vector(7)));
        Add(Vop2(0, "VAddU32", 4, Gen5Operand.Scalar(14), Gen5Operand.Vector(4)));
        var lanes = Run(localDataShareDwords: 8192, sizeX: 256, sizeY: 1, probe: ExchangePastTheGuestLds);
        for (uint lane = 0; lane < lanes.Length; lane++)
            Assert.Equal(lane / 64 * 64 * 2 + lane + 5, lanes[lane]);
    }

    // With one guest lane per invocation (the two-warp lowering), the LDS array holds the guest's 8192 dwords and, past
    // them, four waves' exchange slots and arrival counters. The paired lowering (two lanes per invocation) has none.
    private static byte[] ExchangePastTheGuestLds(byte[] spirv)
    {
        if (LocalSize(spirv).X != 256) return spirv;
        var words = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(spirv).ToArray();
        var constants = new Dictionary<uint, uint>();
        var lengths = new List<uint>();
        for (var i = 5; i < words.Length;)
        {
            var count = (int)(words[i] >> 16);
            var op = (SharpEmu.ShaderCompiler.Vulkan.SpirvOp)(ushort)words[i];
            if (op == SharpEmu.ShaderCompiler.Vulkan.SpirvOp.Constant && count == 4) constants[words[i + 2]] = words[i + 3];
            if (op == SharpEmu.ShaderCompiler.Vulkan.SpirvOp.TypeArray) lengths.Add(words[i + 3]);
            i += Math.Max(count, 1);
        }

        Assert.Contains(lengths, length => constants.TryGetValue(length, out var value) && value == 8192 + 4 * 9);
        return spirv;
    }

    [Fact]
    public void UpperHalfRaisesAnLdsFlagReadAfterReconvergence()
    {
        if (!Ready()) return;
        Lane();
        Add(MoveVector(0, 5, 0));
        Add(MoveVector(0, 6, 1));
        Add(Vopc(0, "VCmpxEqU32", Operand(0), 2));
        Add(DataShare(0, "DsWriteB32", false, [Gen5Operand.Vector(5), Gen5Operand.Vector(5)], []));
        Add(Sop1(0, "SMovB64", Exec, AllLanes));
        Add(Vopc(0, "VCmpxEqU32", Operand(47), 2));
        var skip = Add(Branch(0, "SCbranchExecz", 0));
        Add(DataShare(0, "DsReadB32", false, [Gen5Operand.Vector(5)], [7]));
        Add(DataShare(0, "DsWriteB32", false, [Gen5Operand.Vector(5), Gen5Operand.Vector(6)], []));
        var join = Add(Sop1(0, "SMovB64", Exec, AllLanes));
        Point(skip, join);
        Add(DataShare(0, "DsReadB32", false, [Gen5Operand.Vector(5)], [4]));
        Assert.All(Run(localDataShareDwords: 64), value => Assert.Equal(1u, value));
    }

    [Fact]
    public void ParkedMaskSurvivesARelativeReadAndSeparatedLaneReloads()
    {
        if (!Ready()) return;
        Lane();
        CompareTo("VCmpLtU32", 20, Gen5Operand.Vector(2), Operand(41));
        Add(WriteLane(0, 40, 20, 3));
        Add(WriteLane(0, 40, 21, 53));
        Add(MoveScalar(0, 124, 1));
        Add(Vop1(0, "VMovrelsB32", 8, Gen5Operand.Vector(39)));
        Add(ReadLane(0, 30, 8, 3));
        Add(MoveScalar(0, 22, 7));
        Add(ReadLane(0, 31, 8, 53));
        Add(Sop1(0, "SBcnt1I32B64", 24, Gen5Operand.Scalar(30)));
        Add(MoveVectorFromScalar(0, 4, 24));
        Assert.All(Run(), value => Assert.Equal(41u, value));
    }

    [Fact]
    public void RowGatherDoubleReductionSurvivesScalarWordCopies()
    {
        if (!Ready(doublePrecision: true)) return;
        Lane();
        Add(MoveVector(0, 8, 0));
        CompareTo("VCmpGeU32", 20, Gen5Operand.Vector(2), Operand(33));
        Add(Vop3(0, "VCndmaskB32", 9, Operand(0), Operand(0x3FF80000), Gen5Operand.Scalar(20)));
        for (uint distance = 1; distance <= 16; distance *= 2)
        {
            ulong selectors = 0;
            for (var lane = 0; lane < 16; lane++) selectors |= (ulong)((lane ^ distance) & 15) << (4 * lane);
            var op = distance == 16 ? "VPermlanex16B32" : "VPermlane16B32";
            foreach (var word in new uint[] { 8, 9 })
                Add(Vop3(0, op, word + 2, Gen5Operand.Vector(word), Operand((uint)selectors), Operand((uint)(selectors >> 32))));
            Add(Vop3(0, "VAddF64", 8, Gen5Operand.Vector(8), Gen5Operand.Vector(10)));
        }
        Add(ReadLane(0, 20, 8, 0));
        Add(ReadLane(0, 21, 9, 0));
        Add(ReadLane(0, 22, 8, 32));
        Add(ReadLane(0, 23, 9, 32));
        Add(MoveScalarRegister(0, 24, 22));
        Add(MoveScalarRegister(0, 25, 23));
        Add(Vop3(0, "VAddF64", 10, Gen5Operand.Scalar(20), Gen5Operand.Scalar(24)));
        Add(Vop1(0, "VCvtF32F64", 4, Gen5Operand.Vector(10)));
        Assert.All(Run(), value => Assert.Equal(BitConverter.SingleToUInt32Bits(46.5f), value));
    }

    [Fact]
    public void WholeWaveFp32SumKeepsTheGuestsRowOrder()
    {
        if (!Ready()) return;
        Lane();
        Add(Vop2(0, "VAndB32", 5, Operand(3), Gen5Operand.Vector(2)));
        Add(MoveVector(0, 8, BitConverter.SingleToUInt32Bits(1f)));
        foreach (var (index, value) in new[] { (0u, 16_777_216f), (2u, -16_777_216f) })
        {
            CompareTo("VCmpEqU32", 20, Gen5Operand.Vector(5), Operand(index));
            Add(Vop3(0, "VCndmaskB32", 8, Gen5Operand.Vector(8), Operand(BitConverter.SingleToUInt32Bits(value)), Gen5Operand.Scalar(20)));
        }
        for (uint distance = 1; distance <= 16; distance *= 2)
        {
            ulong selectors = 0;
            for (var lane = 0; lane < 16; lane++) selectors |= (ulong)((lane ^ distance) & 15) << (4 * lane);
            Add(Vop3(0, distance == 16 ? "VPermlanex16B32" : "VPermlane16B32", 9,
                Gen5Operand.Vector(8), Operand((uint)selectors), Operand((uint)(selectors >> 32))));
            Add(Vop2(0, "VAddF32", 8, Gen5Operand.Vector(8), Gen5Operand.Vector(9)));
        }
        Add(ReadLane(0, 20, 8, 0));
        Add(ReadLane(0, 21, 8, 32));
        Add(Vop2(0, "VAddF32", 4, Gen5Operand.Scalar(20), Gen5Operand.Scalar(21)));
        // Each four-lane tree first rounds (+2^24 + 1) and exactly represents (-2^24 + 1).
        Assert.All(Run(), value => Assert.Equal(BitConverter.SingleToUInt32Bits(16f), value));
    }

    [Theory]
    [InlineData(32u, 2u, 5u)]
    [InlineData(16u, 8u, 4u)]
    public void TwoDimensionalGroupsGiveEachGuestLaneItsOwnThread(uint x, uint y, uint shift)
    {
        if (!Ready()) return;
        Lane(shift);
        Add(Vop3(0, "VMbcntLoU32B32", 4, AllLanes, Operand(0)));
        Add(Vop3(0, "VMbcntHiU32B32", 4, AllLanes, Gen5Operand.Vector(4)));
        Add(Vop2(0, "VAddU32", 4, Operand(1), Gen5Operand.Vector(4)));
        var words = Run(sizeX: x, sizeY: y);
        for (uint i = 0; i < words.Length; i++) Assert.Equal(1 + i % 64, words[i]);
    }

    [Theory]
    [InlineData(32u, 4u, 5u)]
    [InlineData(8u, 16u, 3u)]
    public void TwoDimensionalWavesReadBothHalvesOfTheirOwnThreads(uint x, uint y, uint shift)
    {
        if (!Ready()) return;
        Lane(shift);
        Add(ReadLane(0, 20, 2, 17));
        Add(ReadLane(0, 21, 2, 51));
        Add(MoveVectorFromScalar(0, 4, 20));
        Add(Vop2(0, "VLshlrevB32", 4, Operand(16), Gen5Operand.Vector(4)));
        Add(Vop2(0, "VOrB32", 4, Gen5Operand.Scalar(21), Gen5Operand.Vector(4)));
        var words = Run(sizeX: x, sizeY: y);
        for (uint index = 0; index < words.Length; index++)
        {
            var first = index & ~63u;
            Assert.Equal(((first + 17) << 16) | (first + 51), words[index]);
        }
    }

    // A wave32 program's lanes are its group's threads in row order, as on the console: lane = flat thread id % 32. The
    // host may place a two-dimensional group's threads in its subgroups otherwise (NVIDIA fills 2-D compute groups
    // from 16 x 2 tiles), so a lane taken from the subgroup and a thread id taken from the group can disagree.
    [Theory]
    [InlineData(32u, 2u, 5u)]
    [InlineData(8u, 4u, 3u)]
    [InlineData(8u, 8u, 3u)]
    [InlineData(16u, 16u, 4u)]
    public void TwoDimensionalWave32GroupsKeepTheConsoleLaneOrder(uint x, uint y, uint shift)
    {
        if (!Ready()) return;
        Lane(shift);
        Add(Vop3(0, "VMbcntLoU32B32", 4, AllLanes, Operand(0)));
        Add(Vop2(0, "VAddU32", 4, Operand(1), Gen5Operand.Vector(4)));
        var words = Run(sizeX: x, sizeY: y, waveSize: 32);
        for (uint i = 0; i < words.Length; i++) Assert.Equal(1 + i % 32, words[i]);
    }
}
