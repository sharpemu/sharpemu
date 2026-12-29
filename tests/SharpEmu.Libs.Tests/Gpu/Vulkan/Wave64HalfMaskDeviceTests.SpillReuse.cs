// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.InteropServices;
using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Vulkan;
using Xunit;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.Libs.Tests.Gpu.Vulkan;

public partial class Wave64HalfMaskDeviceTests
{
    // V_READLANE_B32 with its lane in a scalar register (S_FF1's lane in a waterfall).
    private static Gen5ShaderInstruction ReadLaneFrom(uint pc, uint scalarDestination, uint vectorRegister, uint laneRegister) =>
        new(pc, Gen5ShaderEncoding.Vop3, "VReadlaneB32", [0u, 0u],
            [Gen5Operand.Vector(vectorRegister), Gen5Operand.Scalar(laneRegister), Gen5Operand.Scalar(0)],
            [Gen5Operand.Scalar(scalarDestination)], null);

    // A compiler spills SGPRs into every lane of a VGPR, reloads one, then reuses the VGPR for per-lane data and runs a
    // waterfall over it: S_FF1 picks the first lane left, V_READLANE reads its value, V_CMP_EQ marks the lanes holding
    // it, S_ANDN2 removes them. Reading the stale spill slot for the picked lane made the compare miss that lane, so
    // the loop never emptied. Each lane must be matched once with its own value: four passes for four distinct values,
    // and the reload before the reuse still reads the spill.
    [Fact]
    public void AWaterfallOverAReusedSpillRegisterMatchesEachLaneOnce()
    {
        if (!Ready()) return;
        Lane();
        Add(MoveScalar(0, 20, 0x5EED));
        for (uint lane = 0; lane < 32; lane++)
        {
            Add(WriteLane(0, 40, 20, lane));
        }

        Add(ReadLane(0, 21, 40, 5));
        Add(Sop2(0, "SXorB32", 22, Gen5Operand.Scalar(21), Operand(0x5EED)));
        Add(Sop2(0, "SLshlB32", 22, Gen5Operand.Scalar(22), Operand(16)));
        Add(Vop2(0, "VAndB32", 40, Operand(3), Gen5Operand.Vector(2)));
        // A lane the loop never matches keeps 0xFF.
        Add(MoveVector(0, 4, 0xFF));
        Add(Sop1(0, "SMovB32", 14, Gen5Operand.Scalar(Exec)));
        Add(MoveScalar(0, 8, 0));
        var loop = Add(Sop1(0, "SFF1I32B32", 9, Gen5Operand.Scalar(14)));
        Add(ReadLaneFrom(0, 10, 40, 9));
        CompareTo("VCmpEqU32", 12, Gen5Operand.Scalar(10), Gen5Operand.Vector(40));
        Add(Sop1(0, "SAndSaveexecB32", 13, Gen5Operand.Scalar(12)));
        Add(MoveVectorFromScalar(0, 4, 10));
        Add(Sop2(0, "SAddU32", 8, Gen5Operand.Scalar(8), Operand(1)));
        Add(Sop2(0, "SAndn2B32", 14, Gen5Operand.Scalar(14), Gen5Operand.Scalar(12)));
        Add(Sop1(0, "SMovB32", Exec, Gen5Operand.Scalar(13)));
        var done = Add(Branch(0, "SCbranchScc0", 0));
        // A loop that never empties stops after 64 passes instead of hanging the device (s4-s7 hold the output V#).
        Add(Sopc(0, "SCmpLtU32", Gen5Operand.Scalar(8), Operand(64)));
        var back = Add(Branch(0, "SCbranchScc1", 0));
        Point(back, loop);
        var after = Add(MoveVectorFromScalar(0, 6, 8));
        Point(done, after);
        Add(Vop2(0, "VLshlrevB32", 6, Operand(8), Gen5Operand.Vector(6)));
        Add(Vop2(0, "VOrB32", 4, Gen5Operand.Vector(6), Gen5Operand.Vector(4)));
        Add(Vop2(0, "VOrB32", 4, Gen5Operand.Scalar(22), Gen5Operand.Vector(4)));

        var lanes = Run(sizeX: 32, sizeY: 1, waveSize: 32);
        for (uint lane = 0; lane < 32; lane++)
        {
            Assert.Equal((4u << 8) | (lane & 3), lanes[lane]);
        }
    }

    // A spill read with its lane in a register still reads the slot for a lane that does not run (six threads run), and
    // a running lane's own register, which V_WRITELANE also filled.
    [Theory]
    [InlineData(32u)]
    [InlineData(64u)]
    public void ASpillReadThroughALaneRegisterKeepsItsSlotForALaneThatDoesNotRun(uint waveSize)
    {
        if (!Ready()) return;
        Lane();
        Add(MoveScalar(0, 20, 0x1234));
        Add(WriteLane(0, 40, 20, 20));
        Add(WriteLane(0, 40, 20, 3));
        // The reloads sit in a later block, as a spill and its reload usually do.
        var jump = Add(Branch(0, "SBranch", 0));
        var reload = Add(MoveScalar(0, 9, 20));
        Point(jump, reload);
        Add(ReadLaneFrom(0, 21, 40, 9));
        Add(MoveScalar(0, 9, 3));
        Add(ReadLaneFrom(0, 22, 40, 9));
        Add(MoveVectorFromScalar(0, 4, 21));
        Add(Vop2(0, "VAddU32", 4, Gen5Operand.Scalar(22), Gen5Operand.Vector(4)));

        var lanes = Run(sizeX: waveSize, sizeY: 1, dispatchLimits: [(6, 1)], waveSize: waveSize);
        for (uint thread = 0; thread < waveSize; thread++)
        {
            Assert.Equal(thread < 6 ? 0x2468u : 0u, lanes[thread]);
        }
    }

    // A reload by a constant lane reads a running lane's own register too: after the program writes the register again,
    // the running lane 3 reads the new value, and lane 20, which does not run (six threads run), reads its slot.
    [Theory]
    [InlineData(32u)]
    [InlineData(64u)]
    public void AConstantLaneReadsTheRegisterARunningLaneWroteAfterItsSpill(uint waveSize)
    {
        if (!Ready()) return;
        Lane();
        Add(MoveScalar(0, 20, 0x1234));
        Add(WriteLane(0, 40, 20, 20));
        Add(WriteLane(0, 40, 20, 3));
        var jump = Add(Branch(0, "SBranch", 0));
        var reuse = Add(Vop2(0, "VAddU32", 40, Operand(0x100), Gen5Operand.Vector(2)));
        Point(jump, reuse);
        Add(ReadLane(0, 21, 40, 3));
        Add(ReadLane(0, 22, 40, 20));
        Add(MoveVectorFromScalar(0, 4, 21));
        Add(Vop2(0, "VAddU32", 4, Gen5Operand.Scalar(22), Gen5Operand.Vector(4)));

        var lanes = Run(sizeX: waveSize, sizeY: 1, dispatchLimits: [(6, 1)], waveSize: waveSize);
        for (uint thread = 0; thread < waveSize; thread++)
        {
            Assert.Equal(thread < 6 ? 0x103u + 0x1234u : 0u, lanes[thread]);
        }
    }

    // A pass saves EXEC in a lane of its spill register while that lane is off, spills another value to another lane and
    // writes the register before and after its spills, then reloads both lanes in a later block and restores EXEC. Each
    // lane was last written by its spill on every path, so the reloads read the spill slots, and the restored mask lets
    // exactly the saved lanes write.
    [Theory]
    [InlineData(32u)]
    [InlineData(64u)]
    public void AnExecMaskSavedInASpillLaneIsRestoredFromItsSpill(uint waveSize)
    {
        if (!Ready()) return;
        var move = waveSize == 64 ? "SMovB64" : "SMovB32";
        Lane();
        Add(Vop2(0, "VAddU32", 40, Operand(0x100), Gen5Operand.Vector(2)));
        Add(MoveVector(0, 4, 0xFF));
        Add(Vopc(0, "VCmpxGtU32", Operand(8), 2));
        Add(WriteLane(0, 40, Exec, 18));
        if (waveSize == 64)
        {
            Add(WriteLane(0, 40, Exec + 1, 19));
        }

        Add(MoveScalar(0, 20, 0x1234));
        Add(WriteLane(0, 40, 20, 3));
        var jump = Add(Branch(0, "SBranch", 0));
        var reload = Add(Sop1(0, move, Exec, AllLanes));
        Point(jump, reload);
        Add(ReadLane(0, 8, 40, 18));
        if (waveSize == 64)
        {
            Add(ReadLane(0, 9, 40, 19));
        }

        Add(ReadLane(0, 21, 40, 3));
        Add(Sop1(0, move, Exec, Gen5Operand.Scalar(8)));
        Add(MoveVectorFromScalar(0, 4, 21));
        Add(Sop1(0, move, Exec, AllLanes));
        Add(Vop2(0, "VAddU32", 40, Operand(1), Gen5Operand.Vector(40)));

        var liveReads = new List<int>();
        var lanes = Run(sizeX: waveSize, sizeY: 1, waveSize: waveSize, probe: spirv =>
        {
            liveReads.Add(RunningLaneReads(spirv));
            liveReads.Add(Barriers(spirv));
            return spirv;
        });
        for (uint thread = 0; thread < waveSize; thread++)
        {
            Assert.Equal(thread < 8 ? 0x1234u : 0xFFu, lanes[thread]);
        }

        // The reloads read the slots alone, not the running lanes' registers. The halves of an emulated wave64 meet only for
        // the compare, independent halves never.
        Assert.Equal(new[] { 0, waveSize == 64 && !HostSubgroup32 ? 1 : 0 }, liveReads);
    }

    // In each pass every lane writes its word and reads the one of its mirror lane, which the other half wrote.
    [Fact]
    public void SharedWordsPassBetweenTheHalvesOfOneWave()
    {
        if (!Ready()) return;
        const uint passes = 8;
        Lane();
        Add(Vop2(0, "VLshlrevB32", 6, Operand(2), Gen5Operand.Vector(2)));
        Add(Vop2(0, "VXorB32", 7, Operand(63 * 4), Gen5Operand.Vector(6)));
        Add(MoveVector(0, 4, 0));
        for (uint pass = 1; pass <= passes; pass++)
        {
            Add(Vop2(0, "VAddU32", 3, Operand(pass * 100), Gen5Operand.Vector(2)));
            Add(DataShare(0, "DsWriteB32", false, [Gen5Operand.Vector(6), Gen5Operand.Vector(3)], []));
            Add(DataShare(0, "DsReadB32", false, [Gen5Operand.Vector(7)], [8]));
            Add(Vop2(0, "VAddU32", 4, Gen5Operand.Vector(8), Gen5Operand.Vector(4)));
        }

        var barriers = 0;
        var lanes = Run(localDataShareDwords: 64, sizeX: 64, sizeY: 1, probe: spirv =>
        {
            barriers = Barriers(spirv);
            return spirv;
        });
        for (uint lane = 0; lane < 64; lane++)
        {
            Assert.Equal(passes * (63 - lane) + 100 * (passes * (passes + 1) / 2), lanes[lane]);
        }

        if (HostSubgroup32)
        {
            Assert.Equal((int)(2 * passes - 1), barriers);
        }
    }

    private static int Barriers(byte[] spirv)
    {
        var words = MemoryMarshal.Cast<byte, uint>(spirv);
        var barriers = 0;
        for (var offset = 5; offset < words.Length; offset += (int)(words[offset] >> 16))
        {
            barriers += (SpirvOp)(ushort)words[offset] == SpirvOp.ControlBarrier ? 1 : 0;
        }

        return barriers;
    }

    // One path into the reload writes the register again after its spill, the other does not: the lane is the
    // register's, so the reload reads the running lane's new value.
    [Theory]
    [InlineData(32u)]
    [InlineData(64u)]
    public void AConstantLaneReadsTheRegisterWhenOnePathWroteItAfterItsSpill(uint waveSize)
    {
        if (!Ready()) return;
        Lane();
        Add(MoveScalar(0, 20, 0x1234));
        Add(WriteLane(0, 40, 20, 3));
        Add(MoveScalar(0, 21, 1));
        Add(Sopc(0, "SCmpEqU32", Gen5Operand.Scalar(21), Operand(1)));
        var skip = Add(Branch(0, "SCbranchScc0", 0));
        Add(Vop2(0, "VAddU32", 40, Operand(0x100), Gen5Operand.Vector(2)));
        var join = Add(ReadLane(0, 22, 40, 3));
        Point(skip, join);
        Add(MoveVectorFromScalar(0, 4, 22));

        var liveReads = new List<int>();
        var lanes = Run(sizeX: waveSize, sizeY: 1, waveSize: waveSize, probe: spirv =>
        {
            liveReads.Add(RunningLaneReads(spirv));
            return spirv;
        });
        for (uint thread = 0; thread < waveSize; thread++)
        {
            Assert.Equal(0x103u, lanes[thread]);
        }

        // A wave32 picks the running lane's register over the slot.
        if (waveSize == 32)
        {
            Assert.Equal(new[] { 1 }, liveReads);
        }
    }

    [Theory]
    [InlineData(32u)]
    [InlineData(64u)]
    public void ReusingOneSpillRegisterPreservesTheOtherRegistersHighLane(uint waveSize)
    {
        if (!Ready()) return;
        Lane();
        var high = waveSize - 1;
        Add(MoveScalar(0, 20, 0x1000));
        Add(WriteLane(0, 40, 20, high));
        Add(MoveScalar(0, 20, 7));
        Add(WriteLane(0, 44, 20, high));
        Add(MoveScalar(0, 20, 3));
        Add(WriteLane(0, 44, 20, 0));
        var jump = Add(Branch(0, "SBranch", 0));
        var reuse = Add(Vop2(0, "VAddU32", 40, Operand(1), Gen5Operand.Vector(2)));
        Point(jump, reuse);
        Add(ReadLane(0, 21, 40, high));
        Add(ReadLane(0, 22, 44, high));
        Add(ReadLane(0, 23, 44, 0));
        Add(MoveVectorFromScalar(0, 4, 21));
        Add(Vop2(0, "VAddU32", 4, Gen5Operand.Scalar(22), Gen5Operand.Vector(4)));
        Add(Vop2(0, "VAddU32", 4, Gen5Operand.Scalar(23), Gen5Operand.Vector(4)));

        var liveReads = new List<int>();
        var lanes = Run(sizeX: waveSize, sizeY: 1, waveSize: waveSize, probe: spirv =>
        {
            liveReads.Add(RunningLaneReads(spirv));
            return spirv;
        });
        Assert.All(lanes, value => Assert.Equal(waveSize + 10, value));
        if (waveSize == 32)
        {
            // Only v40 was overwritten. Both v44 reads must still use their spill slots.
            Assert.Equal(new[] { 1 }, liveReads);
        }
    }

    // A 32-bit mask takes the single precision bits of an inline constant: 0x3F800000 enables lanes 23 to 29.
    [Fact]
    public void AMaskFromAFloatConstantEnablesItsLanes()
    {
        if (!Ready()) return;
        Lane();
        Add(MoveVector(0, 4, 7));
        Add(Sop1(0, "SMovB32", Exec, Gen5Operand.Source(242)));
        Add(MoveVector(0, 4, 8));
        Add(Sop1(0, "SMovB32", Exec, AllLanes));
        var lanes = Run(sizeX: 32, sizeY: 1, waveSize: 32);
        for (var lane = 0; lane < lanes.Length; lane++) Assert.Equal(lane is >= 23 and <= 29 ? 8u : 7u, lanes[lane]);
    }

    // V_READFIRSTLANE takes lane zero of an empty mask, and V_FFBL wrote no lane then: the offset is 3, not 1.
    [Fact]
    public void ARelativeReadFollowsTheIndexThatNoLaneWrote()
    {
        if (!Ready()) return;
        Lane();
        Add(MoveVector(0, 6, 3));
        Add(MoveVector(0, 11, 11));
        Add(MoveVector(0, 13, 33));
        Add(MoveScalar(0, Exec, 0));
        Add(Vop1(0, "VFfblB32", 6, Operand(2)));
        Add(ReadFirstLane(0, 124, 6));
        Add(Sop1(0, "SMovB32", Exec, AllLanes));
        Add(Vop1(0, "VMovrelsB32", 4, Gen5Operand.Vector(10)));
        Assert.All(Run(sizeX: 32, sizeY: 1, waveSize: 32), value => Assert.Equal(33u, value));
    }

    // The last instruction of the region turns on the lanes that did not enter it.
    [Fact]
    public void ARegionThatEndsWithTheWholeMaskReturnsEveryLane()
    {
        if (!Ready()) return;
        Lane();
        Add(MoveVector(0, 4, 7));
        Add(Vopc(0, "VCmpEqU32", Operand(0), 2));
        Add(Sop1(0, "SAndSaveexecB32", 20, Gen5Operand.Scalar(Vcc)));
        var skip = Add(Branch(0, "SCbranchExecz", 0));
        Add(MoveVector(0, 4, 8));
        Add(Sop1(0, "SMovB32", Exec, Gen5Operand.Scalar(20)));
        Point(skip, _pc);
        var lanes = Run(sizeX: 32, sizeY: 1, waveSize: 32);
        for (var lane = 0; lane < lanes.Length; lane++) Assert.Equal(lane == 0 ? 8u : 7u, lanes[lane]);
    }

    // A lane write fills the register besides the spill, and the first lane of the wave holds it.
    [Fact]
    public void ASpilledLaneIsAlsoReadThroughItsRegister()
    {
        if (!Ready()) return;
        Lane();
        Add(MoveVector(0, 40, 5));
        Add(MoveScalar(0, 20, 9));
        Add(WriteLane(0, 40, 20, 0));
        Add(ReadLane(0, 21, 40, 0));
        Add(ReadFirstLane(0, 22, 40));
        Add(Sop2(0, "SLshlB32", 22, Gen5Operand.Scalar(22), Operand(8)));
        Add(Sop2(0, "SOrB32", 21, Gen5Operand.Scalar(21), Gen5Operand.Scalar(22)));
        Add(MoveVectorFromScalar(0, 4, 21));
        Assert.All(Run(), value => Assert.Equal(0x909u, value));
    }

    // The lane reads that pick a running lane's register over its spill slot: selects of a lane broadcast.
    private static int RunningLaneReads(byte[] spirv)
    {
        var words = MemoryMarshal.Cast<byte, uint>(spirv).ToArray();
        var broadcasts = new HashSet<uint>();
        var reads = 0;
        for (var offset = 5; offset < words.Length; offset += (int)(words[offset] >> 16))
        {
            var opcode = (SpirvOp)(words[offset] & 0xFFFF);
            if (opcode == SpirvOp.GroupNonUniformBroadcast)
            {
                broadcasts.Add(words[offset + 2]);
            }
            else if (opcode == SpirvOp.Select && (broadcasts.Contains(words[offset + 4]) || broadcasts.Contains(words[offset + 5])))
            {
                reads++;
            }
        }

        return reads;
    }
}
