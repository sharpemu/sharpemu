// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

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
        return Gen5WaveLaneLocalAnalysis.IsLaneLocal(Program([.. _instructions]), sharedFlatPcs.ToHashSet(), out reason);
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

    private uint Spill(uint offset = 0, bool gds = false) =>
        Add(DataShare(0, "DsWriteAddtidB32", gds, [M0, Gen5Operand.Vector(2)], [], offset & 255, offset >> 8));

    private void Reload(uint offset = 0) =>
        Add(DataShare(0, "DsReadAddtidB32", false, [M0], [4], offset & 255, offset >> 8));

    private bool AnalyzeSpills(out string reason, uint dwords = 128, params uint[] sharedFlatPcs) =>
        Gen5WaveLaneLocalAnalysis.IsLaneLocal(Program([.. _instructions, EndProgram(_pc)]), sharedFlatPcs.ToHashSet(), dwords, out reason);

    [Fact]
    public void PrivateSlotsCanRepeatAndEndAtTheDeclaredLimit()
    {
        Add(new Gen5ShaderInstruction(0, Gen5ShaderEncoding.Sopk, "SMovkI32", [0xB07C0000],
            [new Gen5Operand(Gen5OperandKind.EncodedConstant, 0)], [M0], null));
        Spill();
        Spill(256);
        Reload();
        Reload(256);

        Assert.True(AnalyzeSpills(out var reason), reason);
        Assert.False(AnalyzeSpills(out _, 127));
        AssertRefused("LDS");
    }

    [Theory]
    [InlineData(1u)]
    [InlineData(4u)]
    [InlineData(252u)]
    [InlineData(512u)]
    public void MisalignedOverlappingOrOutOfRangeSlotsAreRefused(uint offset)
    {
        Add(MoveScalar(0, 124, 0));
        Spill();
        Reload(offset);

        Assert.False(AnalyzeSpills(out _));
    }

    [Fact]
    public void ABranchCannotBypassTheBaseEvenWhenBothPathsReachTheSpill()
    {
        var branch = Add(Branch(0, "SCbranchScc0", 0));
        Add(MoveScalar(0, 124, 0));
        Point(branch, Spill());
        Reload();

        Assert.False(AnalyzeSpills(out _));
    }

    [Fact]
    public void ASecondWriteToM0IsRefusedIncludingPairAndRangeWrites()
    {
        Add(MoveScalar(0, 124, 0));
        Spill();
        var pc = Add(MoveScalarRegister(0, 124, 2));
        Reload();
        Assert.False(AnalyzeSpills(out _));
        foreach (var write in new[] { Sop1(pc, "SMovB64", 123, Operand(0)), ScalarLoad(pc, 2, 122, 4), MoveScalar(pc, 124, 0) })
        {
            _instructions[2] = write;
            Assert.False(AnalyzeSpills(out _));
        }
    }

    [Fact]
    public void OnlyAnImmediateZeroBaseIsAccepted()
    {
        Add(Nop(0));
        Spill();
        Assert.False(AnalyzeSpills(out _));
        _instructions[0] = MoveScalarRegister(0, 124, 2);
        Assert.False(AnalyzeSpills(out _));
        _instructions[0] = MoveScalar(0, 124, 256);
        Assert.False(AnalyzeSpills(out _));
    }

    [Fact]
    public void OtherSharedAccessIsRefusedAlongsidePrivateSpills()
    {
        Add(MoveScalar(0, 124, 0));
        Spill();
        Reload();
        var pc = Add(GlobalMemory(0, "FlatLoadDword", 0, 1, 3, 0));
        Assert.False(AnalyzeSpills(out _, 128, pc));
        Assert.False(AnalyzeSpills(out _));
        _instructions[^1] = DataShareWrite(pc, false);
        Assert.False(AnalyzeSpills(out _));
        _instructions[^1] = Vop1(pc, "VMovB32", 4, Gen5Operand.Source(235));
        Assert.False(AnalyzeSpills(out _));
        _instructions.RemoveAt(_instructions.Count - 1);
        Spill(gds: true);
        Assert.False(AnalyzeSpills(out _));
    }

    [Fact]
    public void SpillsDoNotMakeAnEmptyHalfSafeForReadFirstLane()
    {
        Add(MoveScalar(0, 124, 0));
        Spill();
        Reload();
        Add(Vopc(0, "VCmpxLeU32", Operand(40), 2));
        Add(ReadFirstLane(0, 20, 4));

        Assert.False(AnalyzeSpills(out var reason));
        Assert.Contains("no active lane", reason);
    }

    [Fact]
    public void ScalarStateStillCannotEscapeALaneMaskBranchAfterSpilling()
    {
        Add(MoveScalar(0, 124, 0));
        Spill();
        Reload();
        Add(MoveScalar(0, 20, 5));
        Add(Vopc(0, "VCmpxLeU32", Operand(40), 4));
        SkipUnlessActive(() => Add(MoveScalar(0, 20, 77)));
        Add(MoveVectorFromScalar(0, 4, 20));

        Assert.False(AnalyzeSpills(out var reason));
        Assert.Contains("scalar state escapes", reason);
    }

    [Fact]
    public void SpillsStillRequireTheFullLaneLocalProof()
    {
        Add(MoveScalar(0, 124, 0));
        Add(MoveVector(0, 4, 7));
        Spill();
        Reload();
        var pc = Add(ReadFirstLane(0, 20, 4));
        Assert.False(AnalyzeSpills(out var reason));
        Assert.Contains("outside a waterfall", reason);
        _instructions[^1] = ReadLane(pc, 20, 4, 45);
        Assert.False(AnalyzeSpills(out reason));
        Assert.Contains("V_READLANE", reason);
        _instructions[^1] = new Gen5ShaderInstruction(pc, Gen5ShaderEncoding.Sopp, "SBarrier", [0u], [], [], null);
        Assert.False(AnalyzeSpills(out reason));
        Assert.Contains("a barrier", reason);
    }

    [Theory]
    [InlineData(64u, 64u, false, false, true)]
    [InlineData(32u, 32u, false, false, false)]
    [InlineData(64u, 63u, false, false, false)]
    [InlineData(64u, 64u, true, false, false)]
    [InlineData(64u, 64u, false, true, false)]
    [InlineData(128u, 128u, false, false, false)]
    public void OnlyOneCompleteWaveCanUsePrivateSlots(uint size, uint threads, bool dispatchLimits, bool remapGroups, bool eligible)
    {
        Add(MoveScalar(0, 124, 0));
        Spill();
        Reload();
        Add(EndProgram(0));
        var (plan, resources, layout) = Prepare(Program([.. _instructions]), usesDispatchThreadLimits: dispatchLimits);
        byte[] Compile(bool enable)
        {
            var request = new ShaderCompileRequest(plan, resources, layout)
            {
                WaveSize = 64, HostComputeSubgroup32 = true, EnableWave64PrivateSpills = enable,
                LocalDataShareDwords = 64, LocalSizeX = size, ThreadCountX = threads,
                ComputeSystemRegisters = remapGroups ? new Gen5ComputeSystemRegisters(null, 2, null, null) : null,
            };
            Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
            return shader.Spirv;
        }

        var enabled = Environment.GetEnvironmentVariable("SHARPEMU_WAVE64_LANE_LOCAL") != "0";
        Assert.Equal(eligible && enabled, !Compile(false).AsSpan().SequenceEqual(Compile(true)));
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
