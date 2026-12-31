// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.InteropServices;
using SharpEmu.ShaderCompiler.Ir;
using SharpEmu.ShaderCompiler.Vulkan;
using Xunit;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.ShaderCompiler.Tests;

public sealed class Gen5VectorObservationAnalysisTests
{
    private const uint Exec = 126;

    private readonly List<Gen5ShaderInstruction> _instructions = [];
    private uint _pc;

    private uint Add(Gen5ShaderInstruction instruction)
    {
        var pc = _pc;
        _instructions.Add(instruction with { Pc = pc });
        _pc += 8;
        return pc;
    }

    private Gen5VectorObservationPlan Analyze(bool wave32 = false, IReadOnlyDictionary<uint, uint[]>? offsets = null, bool quads = true)
    {
        Add(EndProgram(0));
        var plan = Gen5VectorObservationAnalysis.Analyze(Program([.. _instructions]), wave32, offsets, quads: quads);
        Assert.NotNull(plan);
        return plan;
    }

    private void Narrow() => Add(Vopc(0, "VCmpxLeU32", Operand(40), 2));

    private void SaveExec() => Add(Sop1(0, "SMovB64", 20, Gen5Operand.Scalar(Exec)));

    private void RestoreExec() => Add(Sop1(0, "SMovB64", Exec, Gen5Operand.Scalar(20)));

    [Fact]
    public void ATemporaryOfANarrowedRegion_IsNotObserved()
    {
        SaveExec();
        Narrow();
        var temporary = Add(Vop2(0, "VAddU32", 3, Operand(1), Gen5Operand.Vector(2)));
        var result = Add(Vop2(0, "VAddU32", 4, Operand(1), Gen5Operand.Vector(3)));
        RestoreExec();
        Add(Vop2(0, "VAddU32", 5, Operand(1), Gen5Operand.Vector(4)));

        var plan = Analyze();
        Assert.True(plan.UnobservedWrites(temporary).Contains(3));
        Assert.False(plan.UnobservedWrites(result).Contains(4));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ADppReadTakesInactiveLanesOnlyWhenItFetchesThem(bool fetchInactive)
    {
        Narrow();
        var write = Add(Vop2(0, "VAddU32", 3, Operand(1), Gen5Operand.Vector(2)));
        Add(new Gen5ShaderInstruction(0, Gen5ShaderEncoding.Vop1, "VMovB32", [0u, 0u], [Gen5Operand.Vector(3)], [Gen5Operand.Vector(4)],
            new Gen5DppControl(0x111, fetchInactive, false, 0, 0, 0xF, 0xF)));

        Assert.Equal(!fetchInactive, Analyze().UnobservedWrites(write).Contains(3));
    }

    // V_PERMLANE keeps the old value where its source lane does not run, unless FI (bit 0) or BOUND_CTRL (bit 1) is set.
    [Theory]
    [InlineData("VPermlane16B32", 0u, false)]
    [InlineData("VPermlanex16B32", 0u, false)]
    [InlineData("VPermlane16B32", 1u, true)]
    [InlineData("VPermlane16B32", 2u, true)]
    [InlineData("VPermlanex16B32", 3u, true)]
    public void APermuteReplacesTheOldValueOnlyWithAFlagForLanesThatDoNotRun(string opcode, uint flags, bool replaces)
    {
        SaveExec();
        Narrow();
        var write = Add(MoveVector(0, 5, 9));
        RestoreExec();
        Add(Vop3(0, opcode, 5, Gen5Operand.Vector(1), Operand(0), Operand(0)) with { Control = new Gen5Vop3Control(0, 0, 0, false, flags, null) });
        Add(Vop2(0, "VAddU32", 4, Operand(1), Gen5Operand.Vector(5)));

        Assert.Equal(replaces, Analyze().UnobservedWrites(write).Contains(5));
    }

    [Theory]
    [InlineData("ImageStore", false)]
    [InlineData("ImageLoad", false)]
    [InlineData("ImageSample", false)]
    [InlineData("ImageStore", true)]
    public void ImageArrayLayerPreservesInactiveValuesWhenExecIsRestored(string opcode, bool nonSequential)
    {
        var layer = nonSequential ? 90u : 42u;
        SaveExec();
        Narrow();
        var write = Add(MoveVector(0, layer, 0));
        RestoreExec();
        var image = Image(0, opcode, 0, dimension: 5, vectorAddress: 40, dmask: 1);
        image = image with { Control = ((Gen5ImageControl)image.Control!) with
        {
            AddressRegisters = nonSequential ? [40, 41, layer] : [40],
        } };
        Add(image);

        Assert.False(Analyze().UnobservedWrites(write).Contains(layer));
    }

    [Fact]
    public void AMaskedDppCompareCanKeepBitsOutsideExec()
    {
        Add(Sop1(0, "SMovB64", 106, Gen5Operand.Source(193)));
        Narrow();
        var write = Add(MoveVector(0, 3, 1));
        Add(Branch(0, "SCbranchExecz", 7));
        Add(Vopc(0, "VCmpLeU32", Gen5Operand.Vector(1), 2) with { Control = new Gen5DppControl(0x111, false, false, 0, 0, 1, 15) });
        Add(Sop1(0, "SMovB64", Exec, Gen5Operand.Scalar(106)));
        Add(Vop1(0, "VMovB32", 4, Gen5Operand.Vector(3)));
        Add(Sop1(0, "SMovB64", Exec, Gen5Operand.Source(193)));
        var unguarded = Analyze().UnobservedWrites(write).Contains(3);
        Assert.Equal((false, false), (unguarded, Gen5WaveLaneLocalAnalysis.Prove(Program([.. _instructions]), new HashSet<uint>(), 0, false, true, out _, out _)));
    }

    [Fact]
    public void AFullWriteUnderAFullExecEndsTheObservation()
    {
        SaveExec();
        Narrow();
        var write = Add(Vop2(0, "VAddU32", 3, Operand(1), Gen5Operand.Vector(2)));
        RestoreExec();
        Add(MoveVector(0, 3, 9));
        Add(Vop2(0, "VAddU32", 4, Operand(1), Gen5Operand.Vector(3)));

        Assert.True(Analyze().UnobservedWrites(write).Contains(3));
    }

    [Fact]
    public void AnAccumulatingWriteReadsItsDestination()
    {
        SaveExec();
        Narrow();
        var write = Add(Vop2(0, "VAddU32", 3, Operand(1), Gen5Operand.Vector(2)));
        RestoreExec();
        Add(Vop2(0, "VMacF32", 3, Gen5Operand.Vector(1), Gen5Operand.Vector(2)));

        Assert.False(Analyze().UnobservedWrites(write).Contains(3));
    }

    private uint WriteThenRestore(uint register = 3)
    {
        SaveExec();
        Narrow();
        var write = Add(MoveVector(0, register, 1));
        RestoreExec();
        return write;
    }

    [Fact]
    public void ARelativeMoveReadsTheRegistersItCanName()
    {
        var named = WriteThenRestore(5);
        var other = WriteThenRestore(6);
        var move = Add(Vop1(0, "VMovrelsB32", 9, Gen5Operand.Vector(4)));

        var plan = Analyze(offsets: new Dictionary<uint, uint[]> { [move] = [0, 1] });
        Assert.False(plan.UnobservedWrites(named).Contains(5));
        Assert.True(plan.UnobservedWrites(other).Contains(6));
        Assert.False(Analyze().UnobservedWrites(other).Contains(6));
    }

    [Fact]
    public void TheSecondArmOfAnIfKeepsWhatTheFirstWrote()
    {
        Add(Sop1(0, "SAndSaveexecB64", 20, Gen5Operand.Scalar(106)));
        var first = Add(MoveVector(0, 3, 1));
        Add(Sop2(0, "SAndn2B64", Exec, Gen5Operand.Scalar(20), Gen5Operand.Scalar(Exec)));
        var second = Add(MoveVector(0, 3, 2));
        RestoreExec();
        Add(Vop2(0, "VAddU32", 4, Operand(1), Gen5Operand.Vector(3)));

        var plan = Analyze();
        Assert.True(plan.UnobservedWrites(first).Contains(3));
        Assert.False(plan.UnobservedWrites(second).Contains(3));
    }

    // The value is written in the first arm and in both arms of an if in the second one, each behind a skip.
    [Fact]
    public void NestedArmsThatAllWriteEndTheObservation()
    {
        uint Skip() => Add(Branch(0, "SCbranchExecz", 0));
        void Land(uint branch) => _instructions[(int)branch / 8] = Branch(branch, "SCbranchExecz", (short)((_pc - branch - 4) / 4));

        SaveExec();
        Narrow();
        var before = Add(Vop2(0, "VAddU32", 3, Operand(1), Gen5Operand.Vector(2)));
        RestoreExec();
        SaveExec();
        Narrow();
        var skip = Skip();
        Add(MoveVector(0, 3, 1));
        Land(skip);
        Add(Sop2(0, "SAndn2B64", Exec, Gen5Operand.Scalar(20), Gen5Operand.Scalar(Exec)));
        var outer = Skip();
        Add(Sop1(0, "SMovB64", 22, Gen5Operand.Scalar(Exec)));
        Narrow();
        skip = Skip();
        Add(MoveVector(0, 3, 2));
        Land(skip);
        Add(Sop2(0, "SAndn2B64", Exec, Gen5Operand.Scalar(22), Gen5Operand.Scalar(Exec)));
        skip = Skip();
        Add(MoveVector(0, 3, 3));
        Land(skip);
        Land(outer);
        RestoreExec();
        Add(Vop2(0, "VAddU32", 4, Operand(1), Gen5Operand.Vector(3)));

        Assert.True(Analyze().UnobservedWrites(before).Contains(3));
    }

    // A D16 load keeps the half it does not fill, so a value of which only the filled half is read later is not observed.
    [Theory]
    [InlineData("GlobalLoadShortD16", true)]
    [InlineData("GlobalLoadShortD16Hi", false)]
    public void AHalfThatIsReplacedEndsItsObservation(string opcode, bool unobserved)
    {
        SaveExec();
        Narrow();
        var write = Add(Vop2(0, "VAddU32", 3, Operand(1), Gen5Operand.Vector(2)));
        RestoreExec();
        Add(GlobalMemory(0, opcode, 8, 6, 3, 3));
        Add(Vop1(0, "VCvtF32F16", 4, Gen5Operand.Vector(3)));

        Assert.Equal(unobserved, Analyze().UnobservedWrites(write).Contains(3));
    }

    // The offset of a scalar base is one register; a FLAT address is two.
    [Theory]
    [InlineData(8u, true)]
    [InlineData(125u, false)]
    public void AScalarBaseTakesOneOffsetRegister(uint scalarAddress, bool unobserved)
    {
        SaveExec();
        Narrow();
        var write = Add(Vop2(0, "VAddU32", 7, Operand(1), Gen5Operand.Vector(2)));
        RestoreExec();
        Add(GlobalMemory(0, "GlobalLoadDword", scalarAddress, 6, 3, 3));

        Assert.Equal(unobserved, Analyze().UnobservedWrites(write).Contains(7));
    }

    [Fact]
    public void TheSecondArmMayStopCoveringTheOtherLanesOnALaterIteration()
    {
        SaveExec();
        var loop = _pc;
        Narrow();
        var first = Add(MoveVector(0, 3, 1));
        Add(Sop2(0, "SAndn2B64", Exec, Gen5Operand.Scalar(20), Gen5Operand.Scalar(Exec)));
        Add(MoveVector(0, 3, 2));
        Add(Sop1(0, "SMovB64", Exec, Gen5Operand.Source(193)));
        Add(Vop2(0, "VAddU32", 4, Operand(1), Gen5Operand.Vector(3)));
        Add(Sop1(0, "SMovB64", 20, Gen5Operand.Scalar(22)));
        Add(Branch(0, "SCbranchScc1", (short)((int)(loop - _pc - 4) / 4)));

        Assert.False(Analyze().UnobservedWrites(first).Contains(3));
    }

    [Fact]
    public void ALaneThatLeftALoopKeepsItsValue()
    {
        SaveExec();
        var result = Add(MoveVector(0, 3, 1));
        var temporary = Add(MoveVector(0, 5, 1));
        Add(Vop2(0, "VAddU32", 6, Operand(1), Gen5Operand.Vector(5)));
        Narrow();
        Add(Branch(0, "SCbranchExecnz", (short)((int)(result - _pc - 4) / 4)));
        RestoreExec();
        Add(Vop2(0, "VAddU32", 4, Operand(1), Gen5Operand.Vector(3)));

        var plan = Analyze();
        Assert.False(plan.UnobservedWrites(result).Contains(3));
        Assert.True(plan.UnobservedWrites(temporary).Contains(5));
    }

    [Theory]
    [InlineData(5u, false)]
    [InlineData(6u, false)]
    [InlineData(6u, true)]
    public void AMaskSpilledToAVectorLaneComesBackAsItself(uint otherLane, bool scalar)
    {
        Narrow();
        var write = Add(MoveVector(0, 3, 1));
        Add(WriteLane(0, 40, Exec, 5));
        Narrow();
        Add(WriteLane(0, 40, 21, otherLane));
        var read = ReadLane(0, 22, 40, 5);
        Add(scalar ? read with { Sources = [Gen5Operand.Scalar(40), Operand(5), Gen5Operand.Scalar(0)] } : read);
        Add(MoveScalarRegister(0, Exec, 22));
        Add(Vop2(0, "VAddU32", 4, Operand(1), Gen5Operand.Vector(3)));

        Assert.Equal(!scalar && otherLane != 5, Analyze(wave32: true).UnobservedWrites(write).Contains(3));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AFirstLaneReadTakesLaneZeroWhenNoLaneRuns(bool skipped)
    {
        Narrow();
        if (skipped)
        {
            Add(Branch(0, "SCbranchExecz", 7));
        }

        var write = Add(MoveVector(0, 3, 1));
        Add(ReadFirstLane(0, 30, 3));
        Add(Nop(0));

        Assert.Equal(skipped, Analyze().UnobservedWrites(write).Contains(3));
    }

    [Theory]
    [InlineData("SAndB32", true)]
    [InlineData("SAndB64", false)]
    public void AConditionFlagProvesALaneOfAMaskAsWideAsTheWaveOnly(string opcode, bool proven)
    {
        Add(Vopc(0, "VCmpLeU32", Operand(40), 2));
        Add(Sop2(0, opcode, 20, Gen5Operand.Scalar(106), Gen5Operand.Scalar(Exec)));
        Add(Branch(0, "SCbranchScc0", 9));
        Add(MoveScalarRegister(0, Exec, 20));
        var write = Add(MoveVector(0, 3, 1));
        Add(ReadFirstLane(0, 30, 3));
        Add(Nop(0));

        Assert.Equal(proven, Analyze(wave32: true).UnobservedWrites(write).Contains(3));
    }

    [Fact]
    public void ALoopEnteredWithoutALaneMayReadLaneZero()
    {
        // The loop's second block is only reached from its first, which is entered from the end with an EXEC that may be empty.
        Narrow();
        Add(Branch(0, "SBranch", 13));
        var first = _pc;
        Add(ReadFirstLane(0, 30, 3));
        Add(Branch(0, "SCbranchScc0", 7));
        var write = Add(MoveVector(0, 4, 1));
        Add(ReadFirstLane(0, 31, 4));
        Add(Branch(0, "SBranch", (short)((int)(first - _pc - 4) / 4)));
        Add(EndProgram(0));
        Add(Branch(0, "SBranch", (short)((int)(first - _pc - 4) / 4)));

        Assert.False(Analyze().UnobservedWrites(write).Contains(4));
    }

    [Theory]
    [InlineData("VFmacF32")]
    [InlineData("GlobalLoadDword")]
    [InlineData("ImageSampleLz")]
    public void ARegisterTheOperandsDoNotListIsRead(string opcode)
    {
        var write = WriteThenRestore();
        var after = WriteThenRestore(7);
        // Its destination, the high half of its address, and the second coordinate.
        Add(opcode switch
        {
            "VFmacF32" => Vop2(0, opcode, 3, Gen5Operand.Vector(1), Gen5Operand.Vector(2)),
            "GlobalLoadDword" => GlobalAccess(0, opcode, scalarAddress: 125, vectorAddress: 2),
            _ => Image(0, opcode, 0, dimension: 1, vectorAddress: 2),
        });

        var plan = Analyze();
        Assert.False(plan.UnobservedWrites(write).Contains(3));
        Assert.True(plan.UnobservedWrites(after).Contains(7));
    }

    [Theory]
    [InlineData("ImageSample", true, true)]
    [InlineData("ImageSample", false, false)]
    [InlineData("ImageSampleL", true, false)]
    [InlineData("ImageSampleCd", true, false)]
    [InlineData("ImageGather4CBCl", true, true)]
    public void OnlyASampleThatTakesItsLevelFromTheQuadReadsOtherLanes(string opcode, bool quads, bool reads)
    {
        Narrow();
        var write = Add(MoveVector(0, 40, 0));
        var first = opcode == "ImageGather4CBCl" ? 38u : 40u; // Bias and reference precede the coordinates.
        Add(Image(0, opcode, 0, dimension: 1, vectorAddress: first));

        Assert.Equal(!reads, Analyze(quads: quads).UnobservedWrites(write).Contains(40));
    }

    [Fact]
    public void APartialGroupKeepsTheLanesTheProgramCanEnable()
    {
        Add(Sop1(0, "SOrSaveexecB64", 20, Gen5Operand.Source(193)));
        Add(MoveVector(0, 3, 1));
        RestoreExec();
        var write = Add(MoveVector(0, 3, 2));
        Add(Sop1(0, "SMovB64", Exec, Gen5Operand.Source(193)));
        Add(Vop2(0, "VAddU32", 4, Operand(1), Gen5Operand.Vector(3)));
        Add(EndProgram(0));
        var program = Program([.. _instructions]);

        Assert.True(Gen5VectorObservationAnalysis.Analyze(program, wave32: false)!.UnobservedWrites(write).Contains(3));
        Assert.False(Gen5VectorObservationAnalysis.Analyze(program, wave32: false, launchIsFull: false)!.UnobservedWrites(write).Contains(3));
    }

    [Fact]
    public void ARegionCannotSkipALaneThatMayStillBeNeeded()
    {
        var move = MoveVector(0, 3, 1);
        var compare = Vopc(0, "VCmpLtU32", Gen5Operand.Vector(0), 1);
        bool CanSkip(Gen5ShaderInstruction body, Gen5ShaderInstruction after, Gen5ShaderInstruction? last = null)
        {
            var program = Program(compare, Sop1(8, "SAndSaveexecB32", 20, Gen5Operand.Scalar(106)),
                Branch(16, "SCbranchExecz", 5), body with { Pc = 24 }, (last ?? move) with { Pc = 32 },
                after with { Pc = 40 }, EndProgram(48));
            var guards = Gen5VectorObservationAnalysis.Analyze(program, wave32: true)!;
            return Gen5LaneSkipAnalysis.Analyze(program, guards, new Dictionary<uint, int>(), new HashSet<uint>()).ContainsKey(16);
        }

        Assert.True(CanSkip(compare, move));
        Assert.False(CanSkip(compare, MoveVectorFromScalar(0, 7, 106)));
        Assert.False(CanSkip(ReadLane(0, 30, 5, 3), move));
        Assert.False(CanSkip(move with { Control = new Gen5Dpp8Control(0, false) }, move));
        var restore = Sop1(0, "SMovB32", Exec, Gen5Operand.Scalar(20));
        Assert.False(CanSkip(restore, move));
        Assert.False(CanSkip(move, move, last: restore));
        Assert.True(CanSkip(move, restore, last: restore));
        Assert.True(CanSkip(move, move, last: Sop1(0, "SMovB32", Exec, Operand(0))));
        Assert.False(CanSkip(Sopc(0, "SCmpEqU32", Gen5Operand.Scalar(30), Operand(0)), Branch(0, "SCbranchScc1", 1)));
        Assert.False(CanSkip(Sop1(0, "SQuadmaskB32", 30, Operand(0)), Branch(0, "SCbranchScc1", 1)));
    }

    [Fact]
    public void ARegionLeftToTheRunningLanes_HasNoGuard()
    {
        static int Selects(string first, bool reconverges)
        {
            var (plan, resources, layout) = Prepare(Program(Vopc(0, "VCmpLtU32", Gen5Operand.Vector(0), 1),
                Sop1(8, "SAndSaveexecB32", 20, Gen5Operand.Scalar(106)), Branch(16, "SCbranchExecz", 5),
                Nop(24) with { Opcode = first }, MoveVector(32, 3, 1), Sop1(40, "SMovB32", Exec, Gen5Operand.Scalar(20)),
                BufferAccess(48, "BufferStoreDword", 4, vectorData: 3, offsetEnabled: true, vectorAddress: 2), EndProgram(56)));
            var request = new ShaderCompileRequest(plan, resources, layout)
            {
                LocalSizeX = 32, ThreadCountX = 32, WaveSize = 32, MaximalReconvergence = reconverges,
            };
            Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
            var words = MemoryMarshal.Cast<byte, uint>(shader.Spirv);
            var selects = 0;
            for (var offset = 5; offset < words.Length; offset += (int)(words[offset] >> 16))
            {
                selects += (words[offset] & 0xFFFF) == (uint)SpirvOp.Select ? 1 : 0;
            }

            return selects;
        }

        Assert.Equal(Selects("SBarrier", false), Selects("SNop", false));
        Assert.Equal(Selects("SBarrier", true) - 1, Selects("SNop", true));
    }
}
