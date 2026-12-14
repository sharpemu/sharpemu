// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Resources;
using Xunit;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.Libs.Tests.Gpu.Buffers;

public sealed class SnapshotAddressWindowTests
{
    private static ShaderProgramInfo Module(ShaderResourcePlan plan, BindingLayout layout, Gen5ComputeSystemRegisters? system = null) =>
        new() { Stage = ShaderStageKind.Compute, Plan = plan, Bindings = layout, UserDataCount = 64,
            DeviceAddressWindowBytes = plan.DeviceAddressWindowBytes, ComputeSystemRegisters = system };

    [Fact]
    public void ReusedModuleReadsThisDispatchsPackedRegistersIncludingWrappingMath()
    {
        var plan = Extract(Program(Sop2(0, "SMulI32", 18, Gen5Operand.Scalar(4), Gen5Operand.Scalar(5)),
            ScalarLoad(4, 0, 30, immediateOffset: -12, dynamicOffsetRegister: 18), EndProgram(12)));
        Assert.True(plan.DeviceAddressReadsWindowed);
        Assert.Null(FiniteAddressWindows.ForHandle(plan, 0));
        var layout = new BindingLayout { UserDataRegisters = [5, 0, 4] };
        var module = Module(plan, layout);
        const uint pointer = 0x4057;
        var range = Assert.Single(DeviceAddressRangePlanner.Evaluate(plan, Inputs([pointer, 0])));
        foreach (var factor in new[] { 0u, 3u, 0x2000u, uint.MaxValue })
        {
            List<(ulong Start, ulong End)> windows = [];
            Assert.True(SnapshotAddressWindows.TryAppend(module, 0, range.Base, [9, pointer, factor], [], windows));
            var actual = ((ulong)pointer + unchecked(factor * 9u) - 12) & ~3ul;
            var span = Assert.Single(windows);
            Assert.True(span.Start <= actual && span.End >= actual + 4 && span.End - span.Start <= 10);
        }
        Assert.False(SnapshotAddressWindows.TryAppend(module, 0, range.Base, [9, pointer], [], []));
        Assert.False(SnapshotAddressWindows.TryAppend(Module(plan, layout, new(4, null, null, null)), 0, range.Base,
            [9, pointer, 0], [], []));
    }

    [Fact]
    public void VerifyTheRangeAgainstThePackedPointerIncludingItsUnalignedLowBits()
    {
        var plan = Extract(Program(ScalarLoad(0, 0, 30, immediateOffset: -12, dynamicOffsetRegister: 4), EndProgram(8)));
        var layout = new BindingLayout { UserDataRegisters = [4, 1, 0] };
        var module = Module(plan, layout);
        var range = Assert.Single(DeviceAddressRangePlanner.Evaluate(plan, Inputs([0x4057, 0])));
        Assert.True(SnapshotAddressWindows.MatchesBase(module, range, [0, 0, 0x4057], []));
        // Both candidate pointers are inside the same old window. Only one matches the GPU's range.
        Assert.False(SnapshotAddressWindows.MatchesBase(module, range, [0, 0, 0x9057], []));
        Assert.False(SnapshotAddressWindows.MatchesBase(module, range, [0, 0, 0x4056], []));
        Assert.False(SnapshotAddressWindows.MatchesBase(Module(plan, layout, new(0, null, null, null)), range, [0, 0, 0x4057], []));
    }
}
