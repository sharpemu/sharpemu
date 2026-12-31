// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Resources;
using Xunit;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.Libs.Tests.Gpu.Buffers;

public sealed class ActiveAddressWindowTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ABufferWithALaneComputedCountCanReachOutsideTheGlobalReads(bool constantOffset)
    {
        var plan = Extract(Program(
            Vop1(0, "VRcpIflagF32", 1, Gen5Operand.Vector(0)),
            ReadFirstLane(4, 6, 1),
            BufferAccess(8, "BufferLoadDword", 4, indexEnabled: true),
            MoveVector(16, 2, 0),
            GlobalAccess(20, "GlobalLoadDword", 0, vectorAddress: constantOffset ? 2u : 3u),
            EndProgram(28)));

        Assert.True(plan.Info.UsesDeviceAddresses);
        Assert.Empty(plan.Info.Buffers);
        Assert.Single(plan.DeviceAddressRanges);
        Assert.False(plan.DeviceAddressReadsBounded);
        Assert.False(plan.DeviceAddressReadsWindowed);
    }

    private static Gen5ShaderInstruction Select(uint pc) =>
        Vop3(pc, "VCndmaskB32", 4, Gen5Operand.Source(128), Gen5Operand.Source(193), Gen5Operand.Scalar(6));

    private static Gen5ShaderInstruction Shift(uint pc) =>
        Vop2(pc, "VLshlrevB32", 7, Gen5Operand.Source(132), Gen5Operand.Vector(4));

    private static Gen5ShaderInstruction Load(uint pc, uint address, uint index, int offset = -4) =>
        GlobalMemory(pc, "GlobalLoadDwordx2", address, index, 30, 0, offset, dwords: 2);

    private static ShaderProgramInfo Module(ShaderResourcePlan plan, uint[]? registers = null, Gen5ComputeSystemRegisters? system = null) =>
        new() { Stage = ShaderStageKind.Compute, Plan = plan, UserDataCount = 64, ComputeSystemRegisters = system,
            Bindings = new() { UsesFlattenedTable = registers is null, UserDataRegisters = registers ?? [] },
            DeviceAddressReadsWindowed = plan.DeviceAddressReadsWindowed, DeviceAddressWindowBytes = plan.DeviceAddressWindowBytes };

    [Fact]
    public void UncountedBufferKeepsBothHalvesOfAShiftedConstant()
    {
        var plan = Extract(Program(BufferLoad(0, 0), ReadFirstLane(8, 10, 4), MoveScalar(12, 11, 0),
            MoveScalar(16, 8, 0), MoveScalar(20, 9, 1),
            Sop2(24, "SLshrB64", 8, Gen5Operand.Scalar(8), Gen5Operand.Scalar(4)),
            BufferStore(28, 8), EndProgram(36)));
        var buffers = Module(plan, [4]).UncountedBuffers;
        Assert.Equal(1, buffers.Length);
        Assert.True(SnapshotAddressWindows.TryGetStart(buffers[0], [16], [], out var start));
        Assert.Equal(1ul << 16, start);
    }

    [Fact]
    public void SnapshotUsesCurrentPackedWordsAndChecksTheExactPointer()
    {
        var plan = Extract(Program(Sop2(0, "SMulI32", 18, Gen5Operand.Scalar(4), Gen5Operand.Scalar(5)),
            ScalarLoad(4, 0, 30, immediateOffset: -12, dynamicOffsetRegister: 18), EndProgram(12)));
        uint[] regs = [5, 0, 4, 1];
        var module = Module(plan, regs);
        const uint pointer = 0x4057;
        var range = Assert.Single(DeviceAddressRangePlanner.Evaluate(plan, Inputs([pointer, 0])));
        Assert.True(SnapshotAddressWindows.MatchesBase(module, range, [9, pointer, 0, 0], []));
        Assert.False(SnapshotAddressWindows.MatchesBase(module, range, [9, pointer - 1, 0, 0], []));
        foreach (var factor in new[] { 3u, uint.MaxValue })
        {
            List<(ulong Start, ulong End)> windows = [];
            Assert.True(SnapshotAddressWindows.TryAppend(module, 0, range.Base, [9, pointer, factor, 0], [], windows));
            var actual = ((ulong)pointer + unchecked(factor * 9u) - 12) & ~3ul;
            var span = Assert.Single(windows);
            Assert.True(span.Start <= actual && span.End >= actual + 4 && span.End - span.Start <= 10);
        }
        Assert.False(SnapshotAddressWindows.TryAppend(module, 0, range.Base, [9, pointer], [], []));
        Assert.False(SnapshotAddressWindows.TryAppend(Module(plan, regs, new(4, null, null, null)), 0, range.Base, [9, pointer, 0, 0], [], []));
    }

    [Fact]
    public void UncountedBufferFollowsTheCurrentShaderBase()
    {
        var plan = Extract(Program(BufferLoad(0, 0), ReadFirstLane(8, 10, 4), MoveScalar(12, 11, 0),
            new Gen5ShaderInstruction(16, Gen5ShaderEncoding.Sop1, "SGetpcB64", [0u], [], [Gen5Operand.Scalar(8)], null),
            BufferLoad(20, 8), EndProgram(28)));
        var program = new ShaderProgramInfo
        {
            Stage = ShaderStageKind.Compute, Plan = plan, Bindings = new() { ShaderBaseDword = 1 },
        };
        var buffers = program.UncountedBuffers;
        Assert.Equal(1, buffers.Length);
        Assert.True(SnapshotAddressWindows.TryGetStart(buffers[0], [0, 0x8000, 3], [], out var start));
        Assert.Equal(0x3_0000_8014ul, start);
        Assert.True(SnapshotAddressWindows.TryGetStart(buffers[0], [0, 0x9000, 4], [], out var moved));
        Assert.Equal(0x4_0000_9014ul, moved);
        Assert.False(SnapshotAddressWindows.TryGetStart(buffers[0], [0, 0x8000], [], out _));
    }

    [Fact]
    public void ExecAndOverlappingImageWritesInvalidateTheBound()
    {
        foreach (var change in new[] { Sop1(20, "SMovB64", 126, Gen5Operand.Scalar(8)), Image(20, "ImageLoad", 8) })
        {
            var next = change.Pc + (uint)change.Words.Count * sizeof(uint);
            var plan = Extract(Program(ScalarLoad(0, 2, 18, 4), Select(8), Shift(16), change, Load(next, 18, 7), EndProgram(next + 8)));
            var table = new uint[plan.TableReads.Count];
            var handle = Assert.Single(plan.DeviceAddressRanges);
            table[handle.BaseLow.Payload] = 0x6004;
            var start = (ulong)(0x6004 + Math.Min(0, handle.FirstByte));
            DeviceAddressRange[] ranges = [new(handle.Handle, start, DeviceAddressRangePlanner.MaxRangeBytes, true, false)];
            var program = Module(plan);
            List<(ulong, ulong)> windows = [];
            bool narrowed;
            Assert.True(ActiveAddressWindows.TryAppend(program, ranges, table, windows, out narrowed));
            Assert.False(narrowed);
            Assert.Equal((ranges[0].Base, ranges[0].Base + program.DeviceAddressWindowBytes), Assert.Single(windows));
        }
    }

    // A sort picks one of two arrays by a bit of its user data, and keeps sums behind a pointer of the table. Only the program knows how many
    // records each has.
    [Theory]
    [InlineData(0u, 0x1_0000_4000ul, 0x2_0000_8010ul)]
    [InlineData(1u, 0x2_0000_8010ul, 0x1_0000_4000ul)]
    public void UncountedBuffersStartWhereTheHandedWordsSay(uint pass, ulong first, ulong second)
    {
        Gen5ShaderInstruction Pick(uint pc, uint register, uint one, uint other) => Sop2(pc, "SCselectB32", register, Gen5Operand.Scalar(one), Gen5Operand.Scalar(other));
        var plan = Extract(Program(BufferLoad(0, 0), ReadFirstLane(8, 10, 4), MoveScalar(12, 11, 0), Sop2(16, "SAndB32", 12, Gen5Operand.Scalar(18), Operand(1)),
            Sopc(20, "SCmpLgU32", Gen5Operand.Scalar(12), Operand(0)), Pick(24, 8, 6, 4), Pick(28, 9, 7, 5), Pick(32, 20, 4, 6), Pick(36, 21, 5, 7),
            BufferStore(40, 8), MoveScalarRegister(48, 8, 20), MoveScalarRegister(52, 9, 21), BufferStore(56, 8),
            ScalarLoad(64, 16, 8, count: 2), Sop2(72, "SOrB32", 9, Gen5Operand.Scalar(9), Operand(1024u << 16)), BufferStore(80, 8), EndProgram(88)));
        var program = new ShaderProgramInfo
        {
            Stage = ShaderStageKind.Compute, Plan = plan, UserDataCount = 64,
            Bindings = new() { UsesFlattenedTable = true, UserDataRegisters = [18, 4, 5, 6, 7] },
        };
        uint[] data = [pass, 0x4000, 1, 0x8010, 2];
        var table = new uint[plan.TableReads.Count];
        table[^2] = 0xC348;
        table[^1] = 3;
        var starts = new List<ulong>();
        foreach (var buffer in program.UncountedBuffers)
        {
            Assert.True(SnapshotAddressWindows.TryGetStart(buffer, data, table, out var start));
            starts.Add(start);
            Assert.False(SnapshotAddressWindows.TryGetStart(buffer, [], [], out _));
        }

        Assert.Equal([first, second, 0x3_0000_C348ul], starts);
        table[^1] = 5;
        Assert.True(SnapshotAddressWindows.TryGetStart(program.UncountedBuffers[^1], data, table, out var moved));
        Assert.Equal(0x5_0000_C348ul, moved);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LaneCountKeepsAnAdjustedTablePointer(bool deviceWords)
    {
        var shader = Program(BufferLoad(0, 0), ReadFirstLane(8, 10, 4), MoveScalar(12, 11, 0),
            ScalarLoad(16, 4, 8, count: 2), Sop2(24, "SAddU32", 8, Gen5Operand.Scalar(8), Operand(32)),
            BufferStore(28, 8), EndProgram(36));
        var plan = ShaderResourcePlan.Extract(shader, ShaderStage.Compute, Hash, 0, 6,
            scalarDataOnDevice: true, deviceWords: deviceWords);
        Assert.Equal(2, plan.TableReads.Count);
        var buffers = Module(plan).UncountedBuffers;
        Assert.Equal(1, buffers.Length);
        Assert.True(SnapshotAddressWindows.TryGetStart(buffers[0], [], [0x4000, 2], out var start));
        Assert.Equal(0x2_0000_4020ul, start);
    }

    // Reads anywhere behind its first pointer, and at two places behind the second.
    internal static ShaderResourcePlan MixedLoads() => Extract(Program(ScalarLoad(0, 2, 18, count: 4), Load(8, 18, 1), ReadFirstLane(16, 9, 4),
        Sop2(20, "SLshlB32", 106, Gen5Operand.Scalar(9), Gen5Operand.Source(141)),
        ScalarLoad(24, 18, 40, count: 4, immediateOffset: 7, dynamicOffsetRegister: 106),
        Select(32), Shift(40), Load(44, 20, 7), EndProgram(52)));

    [Fact]
    public void MixedLoadsBoundOnlyTheIndependentSiblingAndRejectChangedPointers()
    {
        var plan = MixedLoads();
        var program = Module(plan);
        var table = new uint[plan.TableReads.Count];
        var ranges = plan.DeviceAddressRanges.Select(h =>
        {
            table[h.BaseLow.Payload] = 0x2000u + h.Handle * 0x1000u;
            table[h.BaseHigh.Payload] = 2;
            var start = (ulong)(0x2_0000_0000L + table[h.BaseLow.Payload] + Math.Min(0, h.FirstByte));
            return new DeviceAddressRange(h.Handle, start, DeviceAddressRangePlanner.MaxRangeBytes, true, false);
        }).ToArray();
        List<(ulong, ulong)> windows = [];
        Assert.False(ActiveAddressWindows.TryAppend(program, ranges, table, windows, out _));
        Assert.Empty(windows);
        Assert.True(ActiveAddressWindows.TryAppend(program, ranges, table, windows, out var narrowed, mixed: true));
        Assert.True(narrowed);
        var b = ranges[1].Base;
        Assert.Equal([(ranges[0].Base, ranges[0].Base + program.DeviceAddressWindowBytes),
            (b, b + 8), (b + 0xffff_fff0, b + 0xffff_fff8)], windows);
        table[plan.DeviceAddressRanges[0].BaseHigh.Payload]++;
        Assert.False(ActiveAddressWindows.TryAppend(program, ranges, table, windows, out _, mixed: true));
        Assert.Equal(3, windows.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NarrowALoopOnlyWhenTheTableWordReachesEveryRead(bool overwrite)
    {
        var plan = Extract(Program(ScalarLoad(0, 2, 18, count: 2), Select(8), Shift(16), Load(20, 18, 7, 0),
            overwrite ? MoveScalarRegister(28, 19, 5) : Nop(28), Branch(32, "SCbranchScc1", -7), EndProgram(36)));
        var table = new uint[plan.TableReads.Count];
        if (plan.FlattenedSlotByMemoryIndex.TryGetValue(0, out var slot)) table[slot] = 0x6000;
        DeviceAddressRange[] ranges = [new(0, 0x6000, DeviceAddressRangePlanner.MaxRangeBytes, true, false)];
        List<(ulong, ulong)> windows = [];
        var program = Module(plan);
        Assert.Equal(!overwrite, ActiveAddressWindows.TryAppend(program, ranges, table, windows, out var narrowed));
        Assert.Equal(!overwrite, narrowed);
        Assert.Equal(overwrite ? 0 : 2, windows.Count);
        if (overwrite) return;
        Assert.Equal([(0x6000ul, 0x6008ul), (0x1_0000_5ff0ul, 0x1_0000_5ff8ul)], windows);
        table[slot]++;
        Assert.False(ActiveAddressWindows.TryAppend(program, ranges, table, windows, out _));
        Assert.Equal(2, windows.Count);
    }
}
