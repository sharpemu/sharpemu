// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Vulkan;
using Xunit;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.ShaderCompiler.Tests.Resources;

public sealed class ScalarDataReadPolicyTests
{
    private static Gen5ShaderProgram BoundsProgram() => Program(
        ScalarLoad(0, 0, 16, 4), ScalarLoad(8, 0, 106, 2, immediateOffset: 16),
        Vop3(16, "VSubF32", 0, Gen5Operand.Scalar(106), Gen5Operand.Scalar(17)),
        Vop3(24, "VSubF32", 1, Gen5Operand.Scalar(107), Gen5Operand.Scalar(18)),
        Vop3(32, "VSubF32", 2, Gen5Operand.Scalar(19), Gen5Operand.Scalar(16)), EndProgram(40));

    private static ShaderResourcePlan Plan(Gen5ShaderProgram program, bool enabled, ShaderStage stage = ShaderStage.Compute, uint userDataCount = 2,
        bool bindlessHeap = false, bool deviceWords = true) =>
        ShaderResourcePlan.Extract(program, stage, Hash, 0, userDataCount, bindlessHeap: bindlessHeap, scalarDataOnDevice: enabled,
            deviceWords: deviceWords);

    [Fact]
    public void SixBoundsWordsUseOneExactGpuRangeWithoutHostDataReads()
    {
        var program = BoundsProgram();
        var ordinary = Plan(program, false);
        Assert.Equal(6, ordinary.TableReads.Count);
        var plan = Plan(program, true);
        Assert.Empty(plan.TableReads);
        Assert.Empty(plan.FlattenedSlotByMemoryIndex);
        Assert.True(plan.Info.UsesDeviceAddresses);
        var range = Assert.Single(plan.DeviceAddressRanges);
        Assert.True(range.Bounded);
        Assert.True(range.Plannable);
        Assert.False(range.Written);
        Assert.Equal(0, range.FirstByte);
        Assert.Equal(24, range.EndByte);
        Assert.All(plan.Memory.Entries, memory => Assert.False(memory.PlanningOnly));

        static bool UnexpectedRead(ulong address, out uint value) => throw new InvalidOperationException($"Host read at {address:X}");
        var snapshot = new ResourceSnapshot();
        var specialization = new ResourceSpecialization();
        Assert.True(ResourceMaterializer.Materialize(plan, Inputs([0x1000, 0], UnexpectedRead, UnexpectedRead),
            ref snapshot, ref specialization));
        var actual = Assert.Single(snapshot.DeviceAddressRanges);
        Assert.Equal(0x1000ul, actual.Base);
        Assert.Equal(24ul, actual.Size);
        Assert.True(actual.Planned);
        Assert.False(actual.Written);

        var resources = ResourceMaterializer.ApplyTo(plan, specialization);
        var layout = BindingLayout.Allocate(resources.Info, BindingLayout.CollectUserDataRegisters(program, 0, 2),
            false, ShaderCompileRequest.RequiresFlattenedTable(plan, resources), false, 0);
        var request = new ShaderCompileRequest(plan, resources, layout) { WaveSize = 32 };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        Gen5MipStatisticsTests.ValidateWhenAvailable(shader.Spirv);
    }

    [Fact]
    public void DescriptorWordsStillUseTheHostPlan()
    {
        var program = Program(ScalarLoad(0, 0, 4, 4), BufferLoad(8, 4), EndProgram(16));
        var plan = Plan(program, true);
        Assert.Equal(4, plan.TableReads.Count);
        Assert.Empty(plan.DeviceAddressRanges);
        Assert.False(plan.Info.UsesDeviceAddresses);
        Assert.Single(plan.Info.Buffers);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LaneAddressInputsStayOnTheDeviceUnlessAHostBindingAlsoNeedsThem(bool shared)
    {
        var program = Program(
            ScalarLoad(0, 4, 16), Vop2(8, "VAddI32", 4, Gen5Operand.Scalar(16), Gen5Operand.Vector(0)), MoveVectorFromScalar(12, 5, 1),
            ReadFirstLane(16, 8, 4), ReadFirstLane(20, 9, 5),
            MoveScalar(24, 10, 64), MoveScalar(32, 11, 0x16204), BufferStore(36, 8),
            MoveScalarRegister(44, 12, 4), MoveScalarRegister(48, 13, 5),
            shared ? MoveScalarRegister(52, 14, 16) : MoveScalar(52, 14, 1),
            MoveScalar(56, 15, 0x16204), BufferLoad(60, 12), EndProgram(68));
        var host = Plan(program, true, userDataCount: 6, deviceWords: false);
        Assert.Single(host.TableReads);
        var plan = Plan(program, true, userDataCount: 6);
        Assert.Equal(shared ? 1 : 0, plan.TableReads.Count);
        Assert.Equal(!shared, plan.Memory.Find(0)!.DeviceOnly);
        Assert.True(plan.Memory.Find(36)!.DeviceDescriptor);
        Assert.True(plan.Info.WritesDeviceAddresses);
        Assert.Single(plan.Info.Buffers);
        Assert.False(plan.DeviceAddressReadsBounded);
    }

    [Fact]
    public void LaneCountLeavesALoadedStartOfARawStoreToTheHost()
    {
        var program = Program(
            BufferLoad(0, 0), ReadFirstLane(8, 12, 4),
            Sop2(12, "SLshrB32", 10, Gen5Operand.Scalar(12), Operand(2)),
            ScalarLoad(16, 4, 8, 2, immediateOffset: 16), MoveScalar(24, 11, 0x16204),
            BufferStore(28, 8), EndProgram(36));
        var host = Plan(program, true, userDataCount: 6, deviceWords: false);
        Assert.Equal(2, host.TableReads.Count);
        Assert.True(host.Memory.Find(28)!.DeviceDescriptor);

        var plan = Plan(program, true, userDataCount: 6);
        Assert.Equal(2, plan.TableReads.Count);
        Assert.True(plan.Memory.Find(28)!.DeviceDescriptor);
        Assert.True(plan.Info.WritesDeviceAddresses);
        Assert.Empty(plan.DeviceAddressRanges);
        Assert.Single(plan.UncountedBuffers);

        var resources = ResourceMaterializer.ApplyTo(plan, ResourceSpecialization.Default(plan.Info));
        var layout = BindingLayout.Allocate(resources.Info, BindingLayout.CollectUserDataRegisters(program, 0, 6),
            false, ShaderCompileRequest.RequiresFlattenedTable(plan, resources), false, 0);
        var request = new ShaderCompileRequest(plan, resources, layout) { WaveSize = 32 };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        Gen5MipStatisticsTests.ValidateWhenAvailable(shader.Spirv);
    }

    [Fact]
    public void BranchPredicatesStillUseTheHostPlan()
    {
        var program = Program(ScalarLoad(0, 0, 4), Sopc(8, "SCmpEqU32", Gen5Operand.Scalar(4), Operand(0)),
            Branch(12, "SCbranchScc1", 1), Vop1(16, "VMovB32", 0, Gen5Operand.Scalar(4)), EndProgram(20));
        var plan = Plan(program, true, deviceWords: false);
        Assert.Single(plan.TableReads);
        Assert.Empty(plan.DeviceAddressRanges);
    }

    [Fact]
    public void MemoryDependentPointersStillUseTheHostPlan()
    {
        var program = Program(ScalarLoad(0, 0, 4, 2), ScalarLoad(8, 4, 16),
            Vop1(16, "VMovB32", 0, Gen5Operand.Scalar(16)), EndProgram(20));
        var plan = Plan(program, true, deviceWords: false);
        Assert.Equal(3, plan.TableReads.Count);
        Assert.Empty(plan.DeviceAddressRanges);
    }

    [Fact]
    public void GraphicsKeepsTheOrdinaryPolicy()
    {
        var plan = Plan(BoundsProgram(), true, ShaderStage.Pixel);
        Assert.Equal(6, plan.TableReads.Count);
        Assert.Empty(plan.DeviceAddressRanges);
    }

    [Fact]
    public void ASeparateScalarOffsetKeepsTheOrdinaryPolicy()
    {
        // The existing range planner bounds the instruction's immediate offset, not an extra SGPR offset.
        var program = Program(Sop1(0, "SMovB32", 4, Operand(16)),
            ScalarLoad(4, 0, 16, dynamicOffsetRegister: 4), Vop1(12, "VMovB32", 0, Gen5Operand.Scalar(16)), EndProgram(16));
        var plan = Plan(program, true);
        Assert.Single(plan.TableReads);
        Assert.Empty(plan.DeviceAddressRanges);
    }

    [Fact]
    public void ResidencyIncludesTheFirstDwordOfAnUnalignedScalarRead()
    {
        var plan = Plan(BoundsProgram(), true);
        var range = Assert.Single(DeviceAddressRangePlanner.EvaluateInterpreted(plan, Inputs([0x1003, 0])));
        Assert.Equal(0x1000ul, range.Base);
        Assert.Equal(27ul, range.Size);
        plan.CompileEvaluatorNow();
        Assert.Equal(range, Assert.Single(DeviceAddressRangePlanner.Evaluate(plan, Inputs([0x1003, 0]))));
    }

    [Fact]
    public void DataBehindALoadedPointerStaysOnTheDeviceWithARangeFromItsPointer()
    {
        var plan = Plan(Program(ScalarLoad(0, 0, 4, 2, immediateOffset: 8), ScalarLoad(8, 4, 16, 3),
            Vop1(16, "VMovB32", 0, Gen5Operand.Scalar(16)), ScalarLoad(20, 0, 20, immediateOffset: 64),
            Vop1(28, "VMovB32", 1, Gen5Operand.Scalar(20)), EndProgram(32)), true);
        Assert.Equal([8u, 12u], plan.TableReads.Select(read => plan.Memory[read.Value.MemoryIndex].Offset));
        Assert.Contains(plan.DeviceAddressRanges, range => range is { Plannable: true, Bounded: true, FirstByte: 0, EndByte: 12 });
        Assert.True(plan.DeviceAddressReadsBounded);
    }

    [Fact]
    public void DataBehindALoadedPointerStaysWithTheHostUntilTheCallerAsksForDeviceWords()
    {
        var program = Program(ScalarLoad(0, 0, 4, 2, immediateOffset: 8), ScalarLoad(8, 4, 16, 3),
            Vop1(16, "VMovB32", 0, Gen5Operand.Scalar(16)), ScalarLoad(20, 0, 20, immediateOffset: 64),
            Vop1(28, "VMovB32", 1, Gen5Operand.Scalar(20)), EndProgram(32));
        var host = Plan(program, true, deviceWords: false);
        Assert.Equal(5, host.TableReads.Count);
        Assert.True(host is { CanUseDeviceWords: true, DeviceWords: false });
        var device = Plan(program, true);
        Assert.Equal(2, device.TableReads.Count);
        Assert.True(device is { CanUseDeviceWords: false, DeviceWords: true });
    }

    [Fact]
    public void AProgramThatCanReplayKeepsItsHostWordsUntilTheCallerAsks()
    {
        // Nothing but the data behind the pointer: no device address and no heap, so a dispatch can replay its recording.
        var program = Program(ScalarLoad(0, 0, 4, 2, immediateOffset: 8), ScalarLoad(8, 4, 16, 3),
            Vop1(16, "VMovB32", 0, Gen5Operand.Scalar(16)), EndProgram(20));
        var host = Plan(program, true, deviceWords: false);
        Assert.Equal(5, host.TableReads.Count);
        Assert.True(host is { CanUseDeviceWords: true, DeviceWords: false, Info.UsesDeviceAddresses: false });
        var device = Plan(program, true);
        Assert.Equal(2, device.TableReads.Count);
        Assert.True(device is { DeviceWords: true, Info.UsesDeviceAddresses: true });
    }

    [Fact]
    public void ABranchOnAWordTheShaderReadsIsUndecidedOnTheHost()
    {
        var plan = Plan(Program(ScalarLoad(0, 0, 4), Sopc(8, "SCmpEqU32", Gen5Operand.Scalar(4), Operand(0)),
            Branch(12, "SCbranchScc1", 1), Vop1(16, "VMovB32", 0, Gen5Operand.Scalar(4)), ScalarLoad(20, 0, 20, immediateOffset: 64),
            Vop1(28, "VMovB32", 1, Gen5Operand.Scalar(20)), EndProgram(32)), true);
        Assert.Empty(plan.TableReads);
        Assert.Empty(plan.ResourceBranches);
    }

    [Fact]
    public void ACountInAGlobalAccessOffsetStaysOnTheDevice()
    {
        // The host uses an address access's base alone; its offset is bounded without a value.
        var plan = Plan(Program(ScalarLoad(0, 0, 4, immediateOffset: 216), MoveVectorFromScalar(8, 0, 4),
            GlobalAccess(12, "GlobalLoadDword", 0), EndProgram(20)), true);
        Assert.Empty(plan.TableReads);
    }

    [Fact]
    public void WordsInAnAddressTheHostCannotEvaluateStayOnTheDevice()
    {
        // s8:s9 is a pointer lane 0 chose from data: neither the word nor the V# word it adds is a base the host reads.
        var program = Program(ScalarLoad(0, 0, 4, immediateOffset: 216), ScalarLoad(8, 0, 12, 4, immediateOffset: 40),
            ScalarBufferLoad(16, 12, 5), ReadFirstLane(24, 6, 20),
            Sop2(28, "SAddU32", 8, Gen5Operand.Scalar(6), Gen5Operand.Scalar(4)),
            Sop2(32, "SAddU32", 9, Gen5Operand.Scalar(6), Gen5Operand.Scalar(5)),
            MoveVector(36, 0, 0), GlobalAccess(40, "GlobalLoadDword", 8), EndProgram(48));
        var plan = Plan(program, true);
        Assert.Equal([40u, 44u, 48u, 52u], plan.TableReads.Select(read => plan.Memory[read.Value.MemoryIndex].Offset).Order());
        Assert.DoesNotContain(plan.TableReads, read => read.Value.Kind == ScalarValueKind.ScalarBufferWord);
        Assert.Contains(plan.DeviceAddressRanges, range => !range.Plannable);
    }

    [Fact]
    public void ABaseTheHostEvaluatesAndDescriptorWordsStillUseTheHostPlan()
    {
        var plan = Plan(Program(ScalarLoad(0, 0, 4, 2), MoveVector(8, 0, 0), GlobalAccess(12, "GlobalLoadDword", 4),
            ScalarLoad(20, 0, 8, 4, immediateOffset: 16), BufferLoad(28, 8), EndProgram(36)), true);
        Assert.Equal(6, plan.TableReads.Count);
        Assert.All(plan.DeviceAddressRanges, range => Assert.True(range.Plannable));
    }

    [Fact]
    public void DataBehindAPointerALoopKeepsStaysOnTheDevice()
    {
        // The loop header merges the pointer with itself.
        var plan = Plan(Program(ScalarLoad(0, 0, 4, 2, immediateOffset: 8), ScalarLoad(8, 0, 20, immediateOffset: 64),
            Vop1(16, "VMovB32", 1, Gen5Operand.Scalar(20)), MoveScalar(20, 7, 0),
            Sop2(24, "SAddU32", 7, Gen5Operand.Scalar(7), Operand(1)), ScalarLoad(28, 4, 16, immediateOffset: 36),
            Vop1(36, "VMovB32", 0, Gen5Operand.Scalar(16)), Sopc(40, "SCmpLtU32", Gen5Operand.Scalar(7), Operand(4)),
            Branch(44, "SCbranchScc1", -6), EndProgram(48)), true);
        Assert.Equal([8u, 12u], plan.TableReads.Select(read => plan.Memory[read.Value.MemoryIndex].Offset));
        Assert.Contains(plan.DeviceAddressRanges, range => range is { Plannable: true, FirstByte: 36, EndByte: 40 });
    }

    [Fact]
    public void AWordInTheIndexOfAHeapRecordStaysOnTheDevice()
    {
        // s8:s9 points at a base added to the lane's record index; the host resolves the records from the heap's V# alone.
        var lane = ResourceTrackerTests.LaneIndexedImageProgram().Instructions;
        var program = Program([.. lane.TakeWhile(instruction => instruction.Pc < 40),
            ScalarLoad(40, 8, 5, immediateOffset: 52), Sop2(48, "SAddU32", 106, Gen5Operand.Scalar(106), Gen5Operand.Scalar(5)),
            ScalarBufferLoad(52, 16, destination: 0, count: 8, dynamicOffsetRegister: 106), Image(60, "ImageSample", 0, 24),
            EndProgram(68)]);
        var plan = Plan(program, true, userDataCount: 10, bindlessHeap: true);
        Assert.Single(plan.HeapRecords);
        Assert.Empty(plan.TableReads);
        Assert.True(Assert.Single(plan.DeviceAddressRanges) is { Plannable: true, FirstByte: 52, EndByte: 56 });
    }
}
