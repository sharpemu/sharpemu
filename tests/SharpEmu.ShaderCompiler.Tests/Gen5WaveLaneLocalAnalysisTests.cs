// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.InteropServices;
using SharpEmu.ShaderCompiler.Ir;
using SharpEmu.ShaderCompiler.Vulkan;
using Xunit;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.ShaderCompiler.Tests;

public sealed class Gen5WaveLaneLocalAnalysisTests
{
    private const uint Exec = 126;
    private static readonly Gen5Operand M0 = Gen5Operand.Scalar(124);
    private static readonly Gen5Operand AllLanes = Gen5Operand.Source(193);

    private readonly List<Gen5ShaderInstruction> _instructions = [];
    private uint _pc;

    private uint Add(Gen5ShaderInstruction instruction)
    {
        var pc = _pc;
        _instructions.Add(instruction with { Pc = pc });
        _pc += 8;
        return pc;
    }

    private void Point(uint branchPc, uint targetPc)
    {
        var index = _instructions.FindIndex(instruction => instruction.Pc == branchPc);
        var offset = (short)(((int)targetPc - (int)branchPc - 4) / 4);
        _instructions[index] = _instructions[index] with { Words = [unchecked((uint)(ushort)offset)] };
    }

    private void Lane()
    {
        Add(Vop2(0, "VLshlrevB32", 2, Operand(3), Gen5Operand.Vector(1)));
        Add(Vop2(0, "VAddI32", 2, Gen5Operand.Vector(0), Gen5Operand.Vector(2)));
    }

    private void CompareTo(string opcode, uint destination, Gen5Operand left, Gen5Operand right) =>
        Add(new Gen5ShaderInstruction(0, Gen5ShaderEncoding.Vop3, opcode, [0u, 0u], [left, right], [Gen5Operand.Scalar(destination)],
            new Gen5Vop3Control(0, 0, 0, false, 0, destination)));

    private void SkipUnlessActive(Action body)
    {
        var skip = Add(Branch(0, "SCbranchExecz", 0));
        body();
        var join = Add(Sop1(0, "SMovB64", Exec, AllLanes));
        Point(skip, join);
    }

    private bool Analyze(out string reason, params uint[] sharedFlatPcs)
    {
        Add(Vop2(0, "VLshlrevB32", 5, Operand(2), Gen5Operand.Vector(2)));
        Add(BufferAccess(0, "BufferStoreDword", 4, vectorData: 4, offsetEnabled: true, vectorAddress: 5));
        Add(EndProgram(0));
        return Gen5WaveLaneLocalAnalysis.Prove(Program([.. _instructions]), sharedFlatPcs.ToHashSet(), 0, false, true, out _, out reason);
    }

    // Every lane write and read of the program is a proven spill or its reload, as the translator reports them.
    private bool AnalyzeSpills(out string reason)
    {
        Add(EndProgram(0));
        var spills = _instructions.Where(static instruction => instruction.Opcode is "VWritelaneB32" or "VReadlaneB32")
            .ToDictionary(static instruction => instruction.Pc, static instruction =>
                ((instruction.Opcode == "VReadlaneB32" ? instruction.Sources[0] : instruction.Destinations[0]).Value, instruction.Sources[1].Value));
        return Gen5WaveLaneLocalAnalysis.Prove(Program([.. _instructions]), new HashSet<uint>(), 0, false, true, out _, out reason, laneSpills: spills);
    }

    [Fact]
    public void ASwapGivesTheSecondRegisterTheValuesOfTheLanes()
    {
        Add(MoveVector(0, 3, 0));
        Add(Vop1(0, "VSwapB32", 0, Gen5Operand.Vector(3)) with
        {
            Sources = [Gen5Operand.Vector(3), Gen5Operand.Vector(0)], Destinations = [Gen5Operand.Vector(0), Gen5Operand.Vector(3)],
        });
        Add(ReadFirstLane(0, 20, 3));
        Add(MoveVectorFromScalar(0, 4, 20));

        Assert.False(Analyze(out _));
    }

    // The lane write changes the register itself, in the half that holds the lane and even where that half has no lane left.
    [Theory]
    [InlineData("none", false, true)]
    [InlineData("none", true, true)]
    [InlineData("vector", false, true)]
    [InlineData("vector", true, false)]
    [InlineData("first lane", false, false)]
    public void ASpillReadThroughItsRegister_KeepsTheHalvesTogether(string read, bool skipped, bool apart)
    {
        Lane();
        Add(MoveVector(0, 40, 5));
        Add(MoveScalar(0, 20, 9));
        Add(Vopc(0, "VCmpxGtU32", Operand(8), 2));
        void Spill()
        {
            Add(WriteLane(0, 40, 20, 0));
            Add(ReadLane(0, 21, 40, 0));
        }

        if (skipped) SkipUnlessActive(Spill);
        else Spill();
        if (read != "none") Add(read == "vector" ? Vop2(0, "VAddU32", 4, Operand(1), Gen5Operand.Vector(40)) : ReadFirstLane(0, 22, 40));

        Assert.Equal(apart, AnalyzeSpills(out _));
    }

    // The instructions at which the halves of a one-wave workgroup exchange something, or null where they cannot run apart.
    private uint[]? Exchanges(out string reason, uint waves = 1)
    {
        Add(Vop2(0, "VLshlrevB32", 5, Operand(2), Gen5Operand.Vector(2)));
        Add(BufferAccess(0, "BufferStoreDword", 4, vectorData: 4, offsetEnabled: true, vectorAddress: 5));
        Add(EndProgram(0));
        return Gen5WaveLaneLocalAnalysis.Prove(Program([.. _instructions]), new HashSet<uint>(), 0, waves == 1, true,
            out var plan, out reason, waves) ? [.. plan.WaveReads.Concat(plan.WaveBranches).Concat(plan.MaskReads.Keys).Order()] : null;
    }

    // An OR over the wave: each half reduces its own lanes, and the results come from lanes 31 and 63.
    [Theory]
    [InlineData(1u, true)]
    [InlineData(2u, false)]
    public void AReductionOverTheWave_ExchangesOnlyItsLaneReads(uint waves, bool laneLocal)
    {
        Lane();
        Add(Sop1(0, "SOrn2SaveexecB64", 52, Gen5Operand.Scalar(Exec)));
        Add(Vop3(0, "VCndmaskB32", 32, Operand(0), Gen5Operand.Vector(2), Gen5Operand.Scalar(52)));
        Add(Vop3(0, "VPermlanex16B32", 33, Gen5Operand.Vector(32), AllLanes, AllLanes));
        Add(Vop2(0, "VOrB32", 32, Gen5Operand.Vector(32), Gen5Operand.Vector(33)));
        Add(Sop1(0, "SMovB64", Exec, Gen5Operand.Scalar(52)));
        var low = Add(ReadLane(0, 20, 32, 31));
        var high = Add(ReadLane(0, 21, 32, 63));
        Add(Sop2(0, "SOrB32", 20, Gen5Operand.Scalar(20), Gen5Operand.Scalar(21)));
        Add(MoveVectorFromScalar(0, 4, 20));

        var exchanges = Exchanges(out var reason, waves);
        Assert.Equal(laneLocal ? new[] { low, high } : null, exchanges);
        Assert.True(laneLocal || reason.Contains("V_READLANE", StringComparison.Ordinal), reason);
    }

    // The words of a mask come from the two halves; a mask moved word by word has no such words.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AMaskUsedAsAValue_IsPutTogetherFromItsHalves(bool movedByWord)
    {
        Lane();
        CompareTo("VCmpLtU32", 10, Gen5Operand.Vector(2), Operand(40));
        if (movedByWord) Add(MoveScalarRegister(0, 10, 11));
        var count = Add(Sop1(0, "SBcnt1I32B64", 14, Gen5Operand.Scalar(10)));
        Add(MoveVectorFromScalar(0, 4, 14));

        Assert.Equal(movedByWord ? null : new[] { count }, Exchanges(out var reason));
        Assert.True(!movedByWord || reason.Contains("a lane mask used as a scalar value", StringComparison.Ordinal), reason);
    }

    [Fact]
    public void ABranchByAnyLane_IsDecidedByBothHalves()
    {
        Lane();
        Add(MoveVector(0, 4, 0));
        Add(Vopc(0, "VCmpGtU32", Operand(40), 2));
        var skip = Add(Branch(0, "SCbranchVccz", 0));
        Add(MoveVector(0, 4, 1));
        Point(skip, Add(Nop(0)));

        Assert.Equal(new[] { skip }, Exchanges(out _));
    }

    // One half may have no lane left and would skip the exchange, so the halves decide the branch around it together.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnExchangeInAnExecSkip_TakesTheBranchWithIt(bool firstLane)
    {
        Lane();
        Add(MoveScalar(0, 20, 0));
        Add(MoveVector(0, 4, 0));
        Add(Vopc(0, "VCmpxGtU32", Operand(20), 2));
        var skip = Add(Branch(0, "SCbranchExecz", 0));
        var read = Add(firstLane ? ReadFirstLane(0, 21, 2) : ReadLane(0, 21, 2, 45));
        Add(MoveVectorFromScalar(0, 4, 21));
        Point(skip, Add(Sop1(0, "SMovB64", Exec, AllLanes)));

        Assert.Equal(new[] { skip, read }, Exchanges(out _));
    }

    // A scalar written in the skipped code is read behind it: the half that skips would miss it.
    [Fact]
    public void AnExecSkipThatAScalarEscapes_IsDecidedByBothHalves()
    {
        Lane();
        Add(MoveScalar(0, 20, 3));
        Add(Vopc(0, "VCmpxGtU32", Operand(20), 2));
        var skip = Add(Branch(0, "SCbranchExecz", 0));
        Add(MoveScalar(0, 20, 5));
        Point(skip, Add(Sop1(0, "SMovB64", Exec, AllLanes)));
        Add(MoveVectorFromScalar(0, 4, 20));

        Assert.Equal(new[] { skip }, Exchanges(out _));
    }

    // A lane's own number needs nothing of the other half; its rank among the active lanes needs the whole mask, once.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CountingTheLanesBelow_ExchangesOnlyAMask(bool active)
    {
        Lane();
        var low = Add(Vop3(0, "VMbcntLoU32B32", 3, active ? Gen5Operand.Scalar(Exec) : AllLanes, Operand(0)));
        Add(Vop3(0, "VMbcntHiU32B32", 3, active ? Gen5Operand.Scalar(Exec + 1) : AllLanes, Gen5Operand.Vector(3)));
        Add(Vop1(0, "VMovB32", 4, Gen5Operand.Vector(3)));

        Assert.Equal(active ? new[] { low } : [], Exchanges(out _));
    }

    [Fact]
    public void TheProgramCounter_IsTheSameInBothHalves()
    {
        Lane();
        Add(Sop1(0, "SGetpcB64", 20, Gen5Operand.Scalar(0)));
        Add(MoveVectorFromScalar(0, 4, 20));

        Assert.True(Analyze(out _));
    }

    [Fact]
    public void ExecMadeOfANumber_NeedsNoExchange()
    {
        Lane();
        Add(MoveVector(0, 4, 0));
        Add(Sop2(0, "SBfmB64", Exec, Operand(40), Operand(0)));
        Add(MoveVector(0, 4, 1));
        Add(Sop1(0, "SMovB64", Exec, AllLanes));

        Assert.Equal(Array.Empty<uint>(), Exchanges(out _));
    }

    [Fact]
    public void AnExecSkipWithoutAnExchange_StaysWithEachHalf()
    {
        Lane();
        Add(MoveVector(0, 4, 0));
        Add(Vopc(0, "VCmpxGtU32", Operand(20), 2));
        SkipUnlessActive(() => Add(MoveVector(0, 4, 1)));
        var read = Add(ReadLane(0, 21, 2, 45));
        Add(Vop2(0, "VAddU32", 4, Gen5Operand.Scalar(21), Gen5Operand.Vector(4)));

        Assert.Equal(new[] { read }, Exchanges(out _));
    }

    private void AssertRefused(string expected)
    {
        Assert.False(Analyze(out var reason));
        Assert.Contains(expected, reason, StringComparison.Ordinal);
    }

    [Fact]
    public void LaneArithmetic_IsLaneLocal()
    {
        Lane();
        Add(Vop2(0, "VAddU32", 4, Operand(100), Gen5Operand.Vector(2)));

        Assert.True(Analyze(out _));
    }

    [Fact]
    public void ACompareSelectingLanes_IsLaneLocal()
    {
        Lane();
        CompareTo("VCmpLtU32", 10, Gen5Operand.Vector(2), Operand(40));
        Add(Vop3(0, "VCndmaskB32", 4, Operand(0), Operand(1000), Gen5Operand.Scalar(10)));

        Assert.True(Analyze(out _));
    }

    [Fact]
    public void ReadingAnotherLane_IsRefused()
    {
        Lane();
        Add(ReadLane(0, 20, 2, 45));
        Add(MoveVectorFromScalar(0, 4, 20));

        AssertRefused("V_READLANE");
    }

    [Fact]
    public void CountingTheLanesOfAMask_IsRefused()
    {
        Lane();
        Add(Sop1(0, "SBcnt1I32B64", 14, Gen5Operand.Scalar(Exec)));
        Add(MoveVectorFromScalar(0, 4, 14));

        AssertRefused("a lane mask used as a scalar value");
    }

    [Fact]
    public void BroadcastingAMaskToTheLanes_IsRefused()
    {
        Lane();
        CompareTo("VCmpLtU32", 10, Gen5Operand.Vector(2), Operand(40));
        Add(MoveVectorFromScalar(0, 4, 10));

        AssertRefused("a lane mask broadcast to the lanes");
    }

    [Fact]
    public void SharedMemory_IsRefused()
    {
        Lane();
        Add(DataShare(0, "DsWriteB32", false, [Gen5Operand.Vector(2), Gen5Operand.Vector(2)], []));

        AssertRefused("LDS");
    }

    private static readonly Gen5ShaderInstruction SharedWrite = DataShare(0, "DsWriteB32", false, [Gen5Operand.Vector(2), Gen5Operand.Vector(2)], []);
    private static readonly Gen5ShaderInstruction SharedRead = DataShare(0, "DsReadB32", false, [Gen5Operand.Vector(2)], [4]);
    private static readonly Gen5ShaderInstruction Barrier = new(0, Gen5ShaderEncoding.Sopp, "SBarrier", [0u], [], [], null);

    // The refusal, or the instructions before which the halves of a complete workgroup of that many waves meet, and those at
    // which they exchange something.
    private (string Refused, uint[] Meetings, uint[] Exchanges) Share(uint completeWaves)
    {
        Add(EndProgram(0));
        var shared = Gen5WaveLaneLocalAnalysis.Prove(Program([.. _instructions]), new HashSet<uint>(), 0, completeWaves == 1, true,
            out var plan, out var reason, completeWaves);
        return shared ? ("", [.. plan.Meetings.Order()], [.. plan.WaveBranches.Order()]) : (reason[..reason.IndexOf(" (", StringComparison.Ordinal)], [], []);
    }

    [Theory]
    [InlineData(0u, false, "LDS")]
    [InlineData(1u, false, "")]
    [InlineData(1u, true, "")]
    [InlineData(2u, false, "LDS order")]
    [InlineData(2u, true, "")]
    public void AReadBehindASharedWrite_NeedsTheHalvesToMeet(uint completeWaves, bool barrier, string refused)
    {
        Lane();
        Add(SharedWrite);
        if (barrier)
        {
            Add(Barrier);
        }

        var read = Add(SharedRead);
        Add(SharedRead);

        var result = Share(completeWaves);
        Assert.Equal(refused, result.Refused);
        Assert.Equal(refused.Length != 0 || barrier ? [] : new[] { read }, result.Meetings);
    }

    // The halves cannot meet inside a region that one of them may skip: they meet before it, or enter it together.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ASharedAccessInAnExecSkip_IsSettledBeforeIt(bool readsItsOwnWrite)
    {
        Lane();
        Add(SharedRead);
        Add(Vopc(0, "VCmpxGtU32", Operand(40), 2));
        var skip = _pc;
        var read = 0u;
        SkipUnlessActive(() =>
        {
            Add(SharedWrite);
            if (readsItsOwnWrite)
            {
                read = Add(SharedRead);
            }
        });
        var behind = Add(SharedRead);

        var result = Share(1);
        Assert.Empty(result.Refused);
        Assert.Equal(readsItsOwnWrite ? new[] { read } : new[] { skip, behind }, result.Meetings);
        Assert.Equal(readsItsOwnWrite ? new[] { skip } : [], result.Exchanges);
    }

    [Fact]
    public void ASharedWriteInALoop_MeetsTheReadsOfThePassBefore()
    {
        Lane();
        Add(MoveScalar(0, 20, 4));
        var loop = Add(SharedWrite);
        var read = Add(SharedRead);
        Add(Sop2(0, "SAddU32", 20, Gen5Operand.Scalar(20), Gen5Operand.Source(193)));
        Add(Sopc(0, "SCmpLgU32", Gen5Operand.Scalar(20), Operand(0)));
        var back = Add(Branch(0, "SCbranchScc1", 0));
        Point(back, loop);

        var result = Share(1);
        Assert.Empty(result.Refused);
        Assert.Equal(new[] { loop, read }, result.Meetings);
    }

    private static Gen5ShaderInstruction Spill(uint pc, uint offset = 0, bool gds = false) =>
        DataShare(pc, "DsWriteAddtidB32", gds, [M0, Gen5Operand.Vector(2)], [], offset & 255, offset >> 8);

    private static Gen5ShaderInstruction Reload(uint pc, uint offset = 0) =>
        DataShare(pc, "DsReadAddtidB32", false, [M0], [4], offset & 255, offset >> 8);

    private static bool PrivateSlots(Gen5ShaderProgram program, uint dwords = 128, params uint[] shared) =>
        Gen5WaveLaneLocalAnalysis.Prove(program, shared.ToHashSet(), dwords, false, true, out _, out _);

    [Theory]
    [InlineData(64u, false, true)]
    [InlineData(64u, true, false)]
    [InlineData(128u, false, false)]
    public void OnlyOneCompleteUnremappedWaveCanUsePrivateSlots(uint threads, bool remapGroups, bool eligible)
    {
        var (plan, resources, layout) = Prepare(Program(MoveScalar(0, 124, 0), Spill(8), Reload(16), EndProgram(24)));
        byte[] Compile(bool enable)
        {
            var request = new ShaderCompileRequest(plan, resources, layout)
            {
                WaveSize = 64, HostComputeSubgroup32 = true, EnableWave64PrivateSpills = enable,
                LocalDataShareDwords = 64, LocalSizeX = threads, ThreadCountX = threads,
                ComputeSystemRegisters = remapGroups ? new Gen5ComputeSystemRegisters(null, 2, null, null) : null,
            };
            Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
            return shader.Spirv;
        }

        var enabled = Environment.GetEnvironmentVariable("SHARPEMU_WAVE64_LANE_LOCAL") != "0";
        Assert.Equal(eligible && enabled, !Compile(false).AsSpan().SequenceEqual(Compile(true)));
    }

    [Fact]
    public void PrivateSlotsRequireAnUnclobberedBaseAndDisjointInRangeWords()
    {
        var zero = MoveScalar(0, 124, 0);
        var full = Program(zero, Spill(8), Spill(16, 256), Reload(24), Reload(32, 256), EndProgram(40));
        Assert.True(PrivateSlots(full));
        Assert.False(PrivateSlots(full, 127));
        foreach (uint offset in new uint[] { 1, 4, 512 })
            Assert.False(PrivateSlots(Program(zero, Spill(8), Reload(16, offset), EndProgram(24))));
        foreach (var first in new[] { Nop(0), MoveScalarRegister(0, 124, 2), MoveScalar(0, 124, 256) })
            Assert.False(PrivateSlots(Program(first, Spill(8), EndProgram(16))));
        Assert.False(PrivateSlots(Program(Branch(0, "SCbranchScc0", 3), MoveScalar(8, 124, 0), Spill(16), EndProgram(24))));
        foreach (var write in new[] { Sop1(16, "SMovB64", 123, Operand(0)), ScalarLoad(16, 2, 122, 4), MoveScalar(16, 124, 256) })
            Assert.False(PrivateSlots(Program(zero, Spill(8), write, Reload(24), EndProgram(32))));
        Assert.True(PrivateSlots(Program(zero, Spill(8), MoveScalar(16, 124, 0), Reload(24), EndProgram(32))));
    }

    [Fact]
    public void PrivateSlotsFollowTheirZeroBaseThroughEveryPath()
    {
        var zero = MoveScalar(0, 124, 0);
        // A reload behind a branch, a spill in a loop and a base set on both arms.
        Assert.True(PrivateSlots(Program(zero, Spill(8), Branch(16, "SCbranchScc0", 3), Nop(24), Reload(32), EndProgram(40))));
        Assert.True(PrivateSlots(Program(zero, Spill(8), Reload(16), Branch(24, "SCbranchScc0", -5), EndProgram(32))));
        Assert.True(PrivateSlots(Program(Branch(0, "SCbranchScc0", 5), MoveScalar(8, 124, 0), Branch(16, "SBranch", 3),
            MoveScalar(24, 124, 0), Spill(32), EndProgram(40))));

        // A half without lanes skips a block that sets the zero base again.
        Assert.True(PrivateSlots(Program(zero, Spill(8), Branch(16, "SCbranchExecz", 3), MoveScalar(24, 124, 0), Reload(32), EndProgram(40))));

        // Another base arrives over one arm or the back edge, unless that path restores zero.
        Assert.False(PrivateSlots(Program(zero, Spill(8), Branch(16, "SCbranchScc0", 3), MoveScalar(24, 124, 256), Reload(32), EndProgram(40))));
        Assert.False(PrivateSlots(Program(zero, Spill(8), MoveScalar(16, 124, 256), Branch(24, "SCbranchScc0", -5), EndProgram(32))));
        Assert.True(PrivateSlots(Program(zero, Spill(8), MoveScalar(16, 124, 256), MoveScalar(24, 124, 0),
            Branch(32, "SCbranchScc0", -7), EndProgram(40))));
    }

    [Fact]
    public void PrivateSpillsStillRequireIndependentHalves()
    {
        static Gen5ShaderProgram With(params Gen5ShaderInstruction[] tail) =>
            Program([MoveScalar(0, 124, 0), Spill(8), Reload(16), .. tail, EndProgram(tail[^1].Pc + 8)]);
        var flat = With(GlobalMemory(24, "FlatLoadDword", 0, 1, 3, 0));
        Assert.False(PrivateSlots(flat, 128, 24));
        Assert.False(PrivateSlots(With(DataShareWrite(24, false))));
        Assert.False(PrivateSlots(With(Spill(24, gds: true))));
        Assert.False(PrivateSlots(With(ReadLane(24, 20, 4, 45))));
        Assert.False(PrivateSlots(With(Vopc(24, "VCmpxLeU32", Operand(40), 2), ReadFirstLane(32, 20, 4))));
        Assert.False(PrivateSlots(With(MoveScalar(24, 20, 5), Vopc(32, "VCmpxLeU32", Operand(40), 4),
            Branch(40, "SCbranchExecz", 3), MoveScalar(48, 20, 77), Sop1(56, "SMovB64", Exec, AllLanes), MoveVectorFromScalar(64, 4, 20))));
    }

    [Fact]
    public void ExecFromALiteralMask_IsRefused()
    {
        Lane();
        Add(Sop1(0, "SMovB64", Exec, Operand(0xFFFF)));

        AssertRefused("EXEC set from the wave's layout");
    }

    [Fact]
    public void AnExecSkipAroundLaneWork_IsLaneLocal()
    {
        Lane();
        Add(Vopc(0, "VCmpxLeU32", Operand(40), 2));
        SkipUnlessActive(() => Add(MoveVector(0, 4, 77)));

        Assert.True(Analyze(out _));
    }

    [Fact]
    public void ScalarStateWrittenInAnExecSkip_IsRefused()
    {
        Lane();
        Add(MoveScalar(0, 20, 5));
        Add(Vopc(0, "VCmpxLeU32", Operand(40), 2));
        SkipUnlessActive(() => Add(MoveScalar(0, 20, 77)));
        Add(MoveVectorFromScalar(0, 4, 20));

        AssertRefused("scalar state escapes a lane-mask branch");
    }

    // v_movrels_b32 v4, v10 reads M0 in its short and in its long form.
    [Theory]
    [InlineData(0x7E08_870Au, null)]
    [InlineData(0xD5C3_0004u, 0x0000_010Au)]
    public void AnM0WrittenInAnExecSkip_IsRefusedBeforeARelativeRead(uint word, uint? extra)
    {
        uint[] words = extra is { } second ? [word, second, 0xBF81_0000u] : [word, 0xBF81_0000u];
        var move = DecodeHarness.Decode(words).Instructions[0];
        Assert.Equal("VMovrelsB32", move.Opcode);
        Lane();
        Add(MoveScalar(0, 124, 0));
        Add(Vopc(0, "VCmpxLeU32", Operand(40), 2));
        SkipUnlessActive(() => Add(MoveScalar(0, 124, 1)));
        Add(move);

        AssertRefused("scalar state escapes a lane-mask branch");
    }

    [Fact]
    public void AMaskKeptThroughItsComplementInAnExecSkip_IsLaneLocal()
    {
        Lane();
        Add(Sop1(0, "SMovB64", 2, Gen5Operand.Scalar(Exec)));
        Add(Vopc(0, "VCmpxLeU32", Operand(40), 2));
        var skip = Add(Branch(0, "SCbranchExecz", 0));
        Add(Sop1(0, "SMovB64", 8, Gen5Operand.Scalar(Exec)));
        Add(Vopc(0, "VCmpNeU32", Operand(0), 2));
        Add(Sop2(0, "SOrn2B64", 106, Gen5Operand.Scalar(106), Gen5Operand.Scalar(8)));
        Add(Sop2(0, "SAndB64", 2, Gen5Operand.Scalar(2), Gen5Operand.Scalar(106)));
        var join = Add(Sop1(0, "SMovB64", Exec, Gen5Operand.Scalar(2)));
        Point(skip, join);

        Assert.True(Analyze(out var reason), reason);
    }

    [Fact]
    public void AMaskChangedInAnExecSkip_IsRefused()
    {
        Lane();
        Add(Sop1(0, "SMovB64", 2, Gen5Operand.Scalar(Exec)));
        Add(Vopc(0, "VCmpxLeU32", Operand(40), 2));
        var skip = Add(Branch(0, "SCbranchExecz", 0));
        Add(Sop1(0, "SMovB64", 8, Gen5Operand.Scalar(Exec)));
        Add(Sop2(0, "SOrB64", 2, Gen5Operand.Scalar(2), Gen5Operand.Scalar(8)));
        Add(Sop1(0, "SNotB64", 2, Gen5Operand.Scalar(2)));
        var join = Add(Sop1(0, "SMovB64", Exec, AllLanes));
        Point(skip, join);
        Add(Sop1(0, "SMovB64", Exec, Gen5Operand.Scalar(2)));

        AssertRefused("scalar state escapes a lane-mask branch");
    }

    [Fact]
    public void AWideMultiplyOfAScalarBesideAMask_IsLaneLocal()
    {
        Lane();
        Add(Sop2(0, "SCselectB64", 10, Gen5Operand.Scalar(Exec), Operand(0)));
        Add(Vop3(0, "VMadU64U32", 4, Gen5Operand.Scalar(9), Gen5Operand.Vector(2), Operand(0)));

        Assert.True(Analyze(out var reason), reason);
    }

    [Fact]
    public void ABarrierInAnExecSkip_IsRefused()
    {
        Lane();
        Add(Vopc(0, "VCmpxLeU32", Operand(40), 2));
        SkipUnlessActive(() => Add(new Gen5ShaderInstruction(0, Gen5ShaderEncoding.Sopp, "SBarrier", [0u], [], [], null)));

        AssertRefused("a barrier");
    }

    private void StoreWaitLoad(uint waitWord)
    {
        Lane();
        Add(BufferAccess(0, "BufferStoreDword", 4, vectorData: 2, offsetEnabled: true, vectorAddress: 0));
        Add(new Gen5ShaderInstruction(0, Gen5ShaderEncoding.Sopk, "SWaitcnt", [waitWord], [Gen5Operand.Source(0)], [], null));
        Add(BufferAccess(0, "BufferLoadDword", 4, vectorData: 4, offsetEnabled: true, vectorAddress: 2));
    }

    // A merge sort's pass stores one element per lane, waits for the wave's stores (s_waitcnt_vscnt null, 0) and loads
    // what the other lanes stored in its next pass. A count of 1 still waits for all stores but the newest.
    [Theory]
    [InlineData(0xBBFD0000u)]
    [InlineData(0xBBFD0001u)]
    public void AWaitForTheWavesStores_IsRefused(uint word)
    {
        StoreWaitLoad(word);

        AssertRefused("a wait for the wave's stores");
    }

    // s_waitcnt (SOPP) and a store count of 63 (the counter's maximum: no wait) order nothing between the lanes.
    [Theory]
    [InlineData(Gen5ShaderEncoding.Sopp, 0xBF8CC07Fu)]
    [InlineData(Gen5ShaderEncoding.Sopk, 0xBBFD003Fu)]
    public void AWaitThatLeavesStoresInFlight_IsLaneLocal(Gen5ShaderEncoding encoding, uint word)
    {
        Lane();
        Add(new Gen5ShaderInstruction(0, encoding, "SWaitcnt", [word], [], [], null));

        Assert.True(Analyze(out var reason), reason);
    }

    // On a host with 32-lane subgroups the translator runs a lane-local wave64 kernel as two halves that never meet
    // (an invocation per guest lane). With a wait for the wave's stores it keeps each wave in one host subgroup (two guest
    // lanes per invocation), also in a one-wave group, whose halves otherwise run side by side.
    [Theory]
    [InlineData(0xBBFD003Fu, 128u, 128u)]
    [InlineData(0xBBFD0000u, 128u, 64u)]
    [InlineData(0xBBFD003Fu, 64u, 64u)]
    [InlineData(0xBBFD0000u, 64u, 32u)]
    public void AWaitForTheWavesStores_LeavesTheHalfWaveLowering(uint word, uint groupThreads, uint localSizeX)
    {
        StoreWaitLoad(word);
        Add(Vop2(0, "VLshlrevB32", 5, Operand(2), Gen5Operand.Vector(2)));
        Add(BufferAccess(0, "BufferStoreDword", 4, vectorData: 4, offsetEnabled: true, vectorAddress: 5));
        Add(EndProgram(0));
        var (plan, resources, layout) = Prepare(Program([.. _instructions]));
        var request = new ShaderCompileRequest(plan, resources, layout)
        {
            LocalSizeX = groupThreads, ThreadCountX = groupThreads, WaveSize = 64, HostComputeSubgroup32 = true, HostWave64Supported = false,
        };

        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        var words = MemoryMarshal.Cast<byte, uint>(shader.Spirv);
        var offset = 5;
        while ((words[offset] & 0xFFFF) != (uint)SpirvOp.ExecutionMode || words[offset + 2] != (uint)SpirvExecutionMode.LocalSize)
        {
            offset += (int)(words[offset] >> 16);
        }

        Assert.Equal(localSizeX, words[offset + 3]);
    }

    [Fact]
    public void AWorkgroupBarrier_IsRefusedEvenOutsideAnExecSkip()
    {
        Add(new Gen5ShaderInstruction(0, Gen5ShaderEncoding.Sopp, "SBarrier", [0u], [], [], null));

        AssertRefused("a barrier");
    }

    [Fact]
    public void ReadFirstLaneOfAUniformValue_IsLaneLocal()
    {
        Lane();
        Add(MoveScalar(0, 20, 9));
        Add(MoveVectorFromScalar(0, 3, 20));
        Add(ReadFirstLane(0, 21, 3));
        Add(MoveVectorFromScalar(0, 4, 21));

        Assert.True(Analyze(out _));
    }

    [Fact]
    public void ReadFirstLaneOfALaneValue_IsRefused()
    {
        Lane();
        Add(ReadFirstLane(0, 21, 2));
        Add(MoveVectorFromScalar(0, 4, 21));

        AssertRefused("outside a waterfall loop");
    }

    // v3 is s20 or 7, picked by a scalar compare or by one of the lanes.
    [Theory]
    [InlineData(20u, true)]
    [InlineData(2u, false)]
    public void ASelectBetweenSharedValues_IsSharedWithAWaveWideMask(uint compared, bool laneLocal)
    {
        Lane();
        Add(MoveScalar(0, 20, 9));
        Add(MoveVectorFromScalar(0, 3, 20));
        CompareTo("VCmpLtU32", 106, compared == 2 ? Gen5Operand.Vector(2) : Gen5Operand.Scalar(compared), Gen5Operand.Vector(3));
        Add(Vop2(0, "VCndmaskB32", 3, Operand(7), Gen5Operand.Vector(3)));
        Add(ReadFirstLane(0, 21, 3));
        Add(MoveVectorFromScalar(0, 4, 21));

        Assert.Equal(laneLocal, Analyze(out var reason));
        Assert.True(laneLocal || reason.Contains("outside a waterfall loop", StringComparison.Ordinal), reason);
    }

    [Theory]
    [InlineData(10u, 11u, false, true)]
    [InlineData(11u, 10u, false, false)]
    [InlineData(10u, 11u, true, false)]
    public void AnExecMaskReloadedFromItsLanes_IsLaneLocal(uint lowLane, uint highLane, bool changeBetweenWords, bool laneLocal)
    {
        Lane();
        Add(WriteLane(0, 40, Exec + 1, 11));
        var low = WriteLane(0, 40, Exec, 10);
        if (!changeBetweenWords) Add(low);
        Add(Vopc(0, "VCmpxGtU32", Operand(40), 2));
        if (changeBetweenWords) Add(low);
        Add(ReadLane(0, 20, 40, lowLane));
        Add(ReadLane(0, 21, 40, highLane));
        Add(Sop1(0, "SMovB64", Exec, Gen5Operand.Scalar(20)));

        Assert.Equal(laneLocal, AnalyzeSpills(out var reason));
        Assert.True(laneLocal || reason.Contains("EXEC set from the wave's layout", StringComparison.Ordinal), reason);
    }

    // A region that a half without lanes skips saves s20 in a lane or a register, uses s20 and may put it back.
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void AScalarReusedInAnExecSkip_MustBePutBack(bool inLane, bool putBack)
    {
        Lane();
        Add(MoveScalar(0, 20, 9));
        SkipUnlessActive(() =>
        {
            Add(inLane ? WriteLane(0, 40, 20, 3) : MoveScalarRegister(0, 22, 20));
            Add(MoveScalar(0, 20, 7));
            Add(MoveVectorFromScalar(0, 4, 20));
            if (putBack)
            {
                Add(inLane ? ReadLane(0, 20, 40, 3) : MoveScalarRegister(0, 20, 22));
            }
        });
        Add(MoveVectorFromScalar(0, 3, 20));

        Assert.Equal(putBack, AnalyzeSpills(out var reason));
        Assert.True(putBack || reason.Contains("scalar state escapes a lane-mask branch", StringComparison.Ordinal), reason);
    }

    [Fact]
    public void ASpillWrittenInAnExecSkip_CannotBeReadBehindIt()
    {
        Lane();
        Add(MoveScalar(0, 20, 9));
        Add(WriteLane(0, 40, 20, 3));
        Add(MoveScalar(0, 20, 7));
        SkipUnlessActive(() => Add(WriteLane(0, 40, 20, 3)));
        Add(ReadLane(0, 21, 40, 3));
        Add(MoveVectorFromScalar(0, 4, 21));

        Assert.False(AnalyzeSpills(out var reason));
        Assert.Contains("scalar state escapes a lane-mask branch", reason, StringComparison.Ordinal);
    }

    [Fact]
    public void ReadFirstLaneOfAnAccumulatedLaneValue_IsRefused()
    {
        Lane();
        Add(Vop2(0, "VFmacF32", 2, Operand(2), Operand(3)));
        Add(ReadFirstLane(0, 21, 2));
        Add(MoveVectorFromScalar(0, 4, 21));

        AssertRefused("outside a waterfall loop");
    }

    [Fact]
    public void UnreachableLaneReadIsChecked()
    {
        Lane();
        var jump = Add(Branch(0, "SBranch", 0));
        Add(ReadLane(0, 20, 2, 45));
        Point(jump, Add(MoveVector(0, 4, 7)));

        AssertRefused("V_READLANE");
    }

    private Gen5CooperativeHalvesPlan? Cooperate(bool launchesEveryLane = true)
    {
        Add(Vop2(0, "VLshlrevB32", 5, Operand(2), Gen5Operand.Vector(2)));
        Add(BufferAccess(0, "BufferStoreDword", 4, vectorData: 4, offsetEnabled: true, vectorAddress: 5));
        Add(EndProgram(0));
        return Gen5WaveLaneLocalAnalysis.Prove(Program([.. _instructions]), new HashSet<uint>(), 0, true, launchesEveryLane,
            out var plan, out _) ? plan : null;
    }

    [Fact]
    public void HalvesExchangeOnlyTheLaneReadsThatNeedTheWave()
    {
        Lane();
        var other = Add(ReadLane(0, 20, 2, 45));
        Add(MoveVectorFromScalar(0, 4, 20));
        Add(MoveScalar(0, 22, 9));
        Add(MoveVectorFromScalar(0, 3, 22));
        Add(ReadFirstLane(0, 23, 3));
        var first = Add(ReadFirstLane(0, 21, 2));
        Add(MoveVectorFromScalar(0, 4, 21));

        var plan = Cooperate();
        Assert.NotNull(plan);
        Assert.Equal([other, first], plan.WaveReads.Order());
        Assert.Empty(plan.WaveBranches);
    }

    [Fact]
    public void AHalfThatMayStartEmptyTakesTheFirstLaneFromTheWave()
    {
        Lane();
        Add(MoveScalar(0, 20, 9));
        Add(MoveVectorFromScalar(0, 3, 20));
        var read = Add(ReadFirstLane(0, 21, 3));
        Add(MoveVectorFromScalar(0, 4, 21));

        var plan = Cooperate(launchesEveryLane: false);
        Assert.NotNull(plan);
        Assert.Equal([read], plan.WaveReads);
    }

    [Theory]
    [InlineData("count")]
    [InlineData("broadcast")]
    [InlineData("share")]
    public void HalvesThatNeedTheWholeMaskOrSharedMemoryAreRefused(string shape)
    {
        Lane();
        switch (shape)
        {
            case "count":
                Add(Sop1(0, "SBcnt1I32B64", 14, Gen5Operand.Scalar(Exec)));
                Add(MoveVectorFromScalar(0, 4, 14));
                break;
            case "broadcast":
                CompareTo("VCmpLtU32", 10, Gen5Operand.Vector(2), Operand(40));
                Add(MoveVectorFromScalar(0, 4, 10));
                break;
            default:
                Add(DataShare(0, "DsWriteB32", false, [Gen5Operand.Vector(2), Gen5Operand.Vector(2)], []));
                break;
        }

        Assert.Null(Cooperate());
    }

    [Fact]
    public void ASkipAroundAnExchangeIsDecidedForTheWave()
    {
        Lane();
        CompareTo("VCmpLtU32", 10, Gen5Operand.Vector(2), Operand(40));
        Add(Sop1(0, "SAndSaveexecB64", 24, Gen5Operand.Scalar(10)));
        var skip = Add(Branch(0, "SCbranchExecz", 0));
        var read = Add(ReadLane(0, 20, 2, 45));
        Add(MoveVectorFromScalar(0, 4, 20));
        Point(skip, Add(Sop1(0, "SMovB64", Exec, AllLanes)));

        var plan = Cooperate();
        Assert.NotNull(plan);
        Assert.Equal([read], plan.WaveReads);
        Assert.Equal([skip], plan.WaveBranches);
    }

    // S_ANDN2_B64 leaves the lanes a loop has not served, and S_CBRANCH_SCC1 asks whether the wave has any. The halves ask that
    // together, each with its own word. A mask joined with bits that are not the lanes', another reader of that SCC, and a
    // group that can end inside its wave keep them in one piece.
    [Theory]
    [InlineData("lanes", 1u, true)]
    [InlineData("lanes", 0u, false)]
    [InlineData("layout", 1u, false)]
    [InlineData("select", 1u, false)]
    public void ALoopOverTheLanesLeftIsDecidedForTheWave(string shape, uint completeWaves, bool together)
    {
        Lane();
        Add(MoveScalar(0, 40, 0xFFFF));
        Add(MoveScalar(0, 41, 0));
        Add(Sop1(0, "SMovB64", 20, Gen5Operand.Scalar(Exec)));
        var loop = Add(MoveVector(0, 6, 0));
        CompareTo("VCmpLtU32", 24, Gen5Operand.Vector(2), Operand(40));
        var left = Add(Sop2(0, "SAndn2B64", 20, Gen5Operand.Scalar(20), Gen5Operand.Scalar(shape == "layout" ? 40u : 24u)));
        if (shape == "select") Add(Sop2(0, "SCselectB32", 42, Operand(1), Operand(2)));
        var back = Add(Branch(0, "SCbranchScc1", 0));
        Point(back, loop);
        Add(EndProgram(0));

        Assert.Equal(together, Gen5WaveLaneLocalAnalysis.Prove(Program([.. _instructions]), new HashSet<uint>(), 0, true, true,
            out var plan, out _, completeWaves));
        if (!together) return;
        Assert.Equal([back], plan.WaveBranches);
        Assert.Contains(left, plan.LaneConditions);
    }

    // V_MBCNT and S_BCNT1 of the same lanes: the halves exchange the mask once, a copy of it is whole too, and a new mask is not.
    [Fact]
    public void AMaskIsExchangedOnce()
    {
        Lane();
        var high = Add(Vop3(0, "VMbcntHiU32B32", 6, Gen5Operand.Scalar(Exec + 1), Operand(0)));
        Add(Sop1(0, "SMovB64", 20, Gen5Operand.Scalar(Exec)));
        Add(Vop3(0, "VMbcntLoU32B32", 6, Gen5Operand.Scalar(Exec), Gen5Operand.Vector(6)));
        Add(Sop1(0, "SBcnt1I32B64", 30, Gen5Operand.Scalar(20)));
        CompareTo("VCmpLtU32", 24, Gen5Operand.Vector(2), Operand(40));
        Add(Sop2(0, "SAndB64", 26, Gen5Operand.Scalar(20), Gen5Operand.Scalar(24)));
        var count = Add(Sop1(0, "SBcnt1I32B64", 31, Gen5Operand.Scalar(26)));
        Add(EndProgram(0));

        Assert.True(Gen5WaveLaneLocalAnalysis.Prove(Program([.. _instructions]), new HashSet<uint>(), 0, true, true, out var plan, out var reason, 1), reason);
        Assert.Equal([high, count], plan.MaskReads.Keys.Order());
        Assert.Equal([26u], plan.MaskReads[count]);
    }

    [Fact]
    public void AWaterfallLoop_IsLaneLocal()
    {
        Lane();
        Add(Vop2(0, "VAndB32", 3, Operand(3), Gen5Operand.Vector(2)));
        Add(Sop1(0, "SMovB64", 30, Gen5Operand.Scalar(Exec)));
        var loop = Add(ReadFirstLane(0, 20, 3));
        CompareTo("VCmpEqU32", 22, Gen5Operand.Vector(3), Gen5Operand.Scalar(20));
        Add(Sop1(0, "SAndSaveexecB64", 24, Gen5Operand.Scalar(22)));
        Add(MoveVectorFromScalar(0, 4, 20));
        Add(Sop2(0, "SXorB64", Exec, Gen5Operand.Scalar(24), Gen5Operand.Scalar(Exec)));
        var back = Add(Branch(0, "SCbranchExecnz", 0));
        Point(back, loop);
        Add(Sop1(0, "SMovB64", Exec, Gen5Operand.Scalar(30)));

        Assert.True(Analyze(out var reason), reason);
    }

    [Theory]
    [InlineData(0x111u, true)]
    [InlineData(0x141u, true)]
    [InlineData(0x142u, false)]
    [InlineData(0x143u, false)]
    public void Dpp_IsLaneLocalOnlyWithinARow(uint control, bool laneLocal)
    {
        Lane();
        Add(new Gen5ShaderInstruction(0, Gen5ShaderEncoding.Vop1, "VMovB32", [0u, 0u], [Gen5Operand.Vector(2)], [Gen5Operand.Vector(4)],
            new Gen5DppControl(control, false, false, 0, 0, 0xF, 0xF)));

        Assert.Equal(laneLocal, Analyze(out var reason));
        Assert.True(laneLocal || reason.Contains("cross-row DPP", StringComparison.Ordinal));
    }
}
