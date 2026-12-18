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
    private static Gen5ShaderInstruction Select(uint pc, uint destination, uint a, uint b) =>
        new(pc, Gen5ShaderEncoding.Vop3, "VCndmaskB32", [0, 0],
            [Gen5Operand.Source(a), Gen5Operand.Source(b), Gen5Operand.Scalar(6)],
            [Gen5Operand.Vector(destination)], new Gen5Vop3Control(0, 0, 0, false, 0, null));

    private static Gen5ShaderInstruction Shift(uint pc, uint source) =>
        new(pc, Gen5ShaderEncoding.Vop2, "VLshlrevB32", [0],
            [Gen5Operand.Source(132), Gen5Operand.Vector(source)], [Gen5Operand.Vector(7)], null);

    private static Gen5ShaderInstruction Load(uint pc, uint address, uint index, int offset = -4) =>
        new(pc, Gen5ShaderEncoding.Flat, "GlobalLoadDwordx2", [0, 0],
            [Gen5Operand.Vector(index), Gen5Operand.Scalar(address)],
            [Gen5Operand.Vector(30), Gen5Operand.Vector(31)],
            new Gen5GlobalMemoryControl(2, index, 0, 30, address, offset, false, false));

    private static (ShaderProgramInfo Program, DeviceAddressRange[] Ranges, uint[] Table) Setup(
        params Gen5ShaderInstruction[] body)
    {
        var code = new List<Gen5ShaderInstruction> { ScalarLoad(0, 2, 18, count: 4) };
        code.AddRange(body);
        code.Add(EndProgram(body[^1].Pc + 8));
        var plan = Extract(Program([.. code]));
        Assert.True(plan.DeviceAddressReadsWindowed);
        var table = new uint[plan.TableReads.Count];
        var ranges = new List<DeviceAddressRange>();
        foreach (var handle in plan.DeviceAddressRanges)
        {
            Assert.Equal(ScalarValueKind.ResourceTableWord, handle.BaseLow.Kind);
            Assert.Equal(ScalarValueKind.ResourceTableWord, handle.BaseHigh.Kind);
            var low = 0x2000u + handle.Handle * 0x1000u;
            table[handle.BaseLow.Payload] = low;
            table[handle.BaseHigh.Payload] = 2;
            var start = (ulong)(0x2_0000_0000L + low + Math.Min(0, handle.FirstByte));
            ranges.Add(new(handle.Handle, start, DeviceAddressRangePlanner.MaxRangeBytes, true, false));
        }
        var program = new ShaderProgramInfo
        {
            Stage = ShaderStageKind.Compute, Bindings = new() { UsesFlattenedTable = true },
            Plan = plan, DeviceAddressReadsWindowed = true, DeviceAddressWindowBytes = plan.DeviceAddressWindowBytes,
        };
        return (program, [.. ranges], table);
    }

    [Fact]
    public void KeepBothUnsignedBandsAndTheWholeUnknownSibling()
    {
        var (program, ranges, table) = Setup(Select(8, 4, 128, 193), Shift(16, 4), Load(20, 18, 7), Load(28, 20, 1));
        List<(ulong, ulong)> windows = [];
        Assert.True(ActiveAddressWindows.TryAppend(program, ranges, table, windows, out var narrowed));
        Assert.True(narrowed);
        var b = ranges[0].Base;
        Assert.Equal((b, b + 8), windows[0]);
        Assert.Equal((b + 0xffff_fff0, b + 0xffff_fff8), windows[1]);
        Assert.Equal((ranges[1].Base, ranges[1].Base + program.DeviceAddressWindowBytes), windows[2]);
        Assert.Equal(3, windows.Count);
        // An apparently unrelated wide sibling must use the same frozen pointer.
        table[program.Plan!.DeviceAddressRanges[1].BaseLow.Payload] += 8;
        Assert.False(ActiveAddressWindows.TryAppend(program, ranges, table, windows, out _));
        Assert.Equal(3, windows.Count);

        // New active lanes or an image load naming v4 but writing through v7 invalidate the index.
        foreach (var change in new[] { Sop1(20, "SMovB64", 126, Gen5Operand.Scalar(8)), Image(20, "ImageLoad", 8) })
        {
            var next = change.Pc + (uint)change.Words.Count * sizeof(uint);
            (program, ranges, table) = Setup(Select(8, 4, 128, 193), Shift(16, 4), change, Load(next, 18, 7));
            windows.Clear();
            Assert.True(ActiveAddressWindows.TryAppend(program, ranges, table, windows, out narrowed));
            Assert.False(narrowed);
            Assert.Equal((ranges[0].Base, ranges[0].Base + program.DeviceAddressWindowBytes), Assert.Single(windows));
        }
    }

    [Fact]
    public void MixedLoadsRetainTheWholeSharedPointerAndBoundOnlyTheIndependentSibling()
    {
        var read = Vop1(16, "VReadfirstlaneB32", 9, Gen5Operand.Vector(4)) with { Destinations = [Gen5Operand.Scalar(9)] };
        var (program, ranges, table) = Setup(Load(8, 18, 1), read,
            Sop2(20, "SLshlB32", 106, Gen5Operand.Scalar(9), Gen5Operand.Source(141)),
            ScalarLoad(24, 18, 40, count: 4, immediateOffset: 7, dynamicOffsetRegister: 106),
            Select(32, 4, 128, 193), Shift(40, 4), Load(44, 20, 7));
        Assert.Equal(2, ranges.Length);
        var first = program.Plan!.DeviceAddressRanges[0];
        Assert.False(first.AlignScalarReads);
        Assert.Contains(first.MemoryIndices, k => program.Plan.Memory[k].Kind == MemoryResourceKind.ScalarAddress);
        List<(ulong, ulong)> windows = [];
        Assert.False(ActiveAddressWindows.TryAppend(program, ranges, table, windows, out _));
        Assert.Empty(windows);
        Assert.True(ActiveAddressWindows.TryAppend(program, ranges, table, windows, out var narrowed, mixed: true));
        Assert.True(narrowed);
        Assert.Equal(3, windows.Count);
        Assert.Equal((ranges[0].Base, ranges[0].Base + program.DeviceAddressWindowBytes), windows[0]);
        Assert.Equal((ranges[1].Base, ranges[1].Base + 8), windows[1]);
        Assert.Equal((ranges[1].Base + 0xffff_fff0, ranges[1].Base + 0xffff_fff8), windows[2]);
        table[first.BaseHigh.Payload]++;
        Assert.False(ActiveAddressWindows.TryAppend(program, ranges, table, windows, out _, mixed: true));
        Assert.Equal(3, windows.Count);
    }

    [Fact]
    public void NarrowALoopOnlyWhenTheTableWordReachesEveryRead()
    {
        foreach (var overwrite in new[] { false, true })
        {
            var plan = Extract(Program(ScalarLoad(0, 2, 18, count: 2),
                Select(8, 4, 128, 193), Shift(16, 4), Load(20, 18, 7, 0),
                overwrite ? MoveScalarRegister(28, 19, 5) : Nop(28),
                Branch(32, "SCbranchScc1", -7), EndProgram(36)));
            var program = new ShaderProgramInfo
            {
                Stage = ShaderStageKind.Compute, Bindings = new() { UsesFlattenedTable = true },
                Plan = plan, DeviceAddressReadsWindowed = plan.DeviceAddressReadsWindowed,
                DeviceAddressWindowBytes = plan.DeviceAddressWindowBytes,
            };
            var table = new uint[plan.TableReads.Count];
            if (plan.FlattenedSlotByMemoryIndex.TryGetValue(0, out var slot)) table[slot] = 0x6000;
            DeviceAddressRange[] ranges = [new(0, 0x6000, DeviceAddressRangePlanner.MaxRangeBytes, true, false)];
            List<(ulong, ulong)> windows = [];
            if (!overwrite)
            {
                Assert.Equal(ScalarValueKind.Phi, Assert.Single(plan.DeviceAddressRanges).BaseLow.Kind);
            }
            var eligible = ActiveAddressWindows.TryAppend(program, ranges, table, windows, out var narrowed);
            Assert.Equal(!overwrite, eligible);
            Assert.Equal(eligible, narrowed);
            if (overwrite) Assert.Empty(windows);
            else
            {
                Assert.Equal(2, windows.Count);
                Assert.Equal((0x6000ul, 0x6008ul), windows[0]);
                Assert.Equal((0x1_0000_5ff0ul, 0x1_0000_5ff8ul), windows[1]);
                table[slot]++;
                Assert.False(ActiveAddressWindows.TryAppend(program, ranges, table, windows, out _));
                Assert.Equal(2, windows.Count);
            }
        }
    }
}
