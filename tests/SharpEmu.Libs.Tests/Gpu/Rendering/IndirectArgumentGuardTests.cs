// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Rendering;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.Rendering;

public sealed class IndirectArgumentGuardTests
{
    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("1", true)]
    [InlineData("true", true)]
    [InlineData("0", false)]
    public void ParseEnabled_DefaultsOnAndDisablesOnlyOnZero(string? value, bool expected)
    {
        Assert.Equal(expected, IndirectArgumentGuard.ParseEnabled(value));
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("0", false)]
    [InlineData("1", true)]
    public void ParseLogEnabled_DefaultsOffAndEnablesOnlyOnOne(string? value, bool expected)
    {
        Assert.Equal(expected, IndirectArgumentGuard.ParseLogEnabled(value));
    }

    [Fact]
    public void ClampDispatch_Poison0x81818181_ZeroesAllThreeAxes()
    {
        var result = IndirectArgumentGuard.ClampDispatch(
            0x81818181u, 0x81818181u, 0x81818181u,
            maxX: 2147483647u, maxY: 65535u, maxZ: 65535u);

        Assert.Equal((0u, 0u, 0u), (result.X, result.Y, result.Z));
        Assert.Equal(IndirectGuardReason.CountClamped, result.Reason);
    }

    [Theory]
    [InlineData(65536u, 1u, 1u, 65535u, 65535u, 65535u)]
    [InlineData(1u, 65536u, 1u, 2147483647u, 65535u, 65535u)]
    [InlineData(1u, 1u, 65536u, 2147483647u, 65535u, 65535u)]
    [InlineData(0u, 0x81818181u, 1u, 65535u, 65535u, 65535u)]
    [InlineData(uint.MaxValue, 0u, 0u, 2147483647u, 65535u, 65535u)]
    public void ClampDispatch_AnyAxisOverLimit_ZeroesAllThreeAxes(
        uint x, uint y, uint z, uint maxX, uint maxY, uint maxZ)
    {
        var result = IndirectArgumentGuard.ClampDispatch(x, y, z, maxX, maxY, maxZ);

        Assert.Equal((0u, 0u, 0u), (result.X, result.Y, result.Z));
        Assert.Equal(IndirectGuardReason.CountClamped, result.Reason);
    }

    [Theory]
    [InlineData(0u, 1u, 1u, 65535u, 65535u, 65535u)]
    [InlineData(256u, 1u, 1u, 2147483647u, 65535u, 65535u)]
    [InlineData(2147483647u, 65535u, 65535u, 2147483647u, 65535u, 65535u)]
    public void ClampDispatch_WithinLimits_PassesThroughUnchanged(
        uint x, uint y, uint z, uint maxX, uint maxY, uint maxZ)
    {
        var result = IndirectArgumentGuard.ClampDispatch(x, y, z, maxX, maxY, maxZ);

        Assert.Equal((x, y, z), (result.X, result.Y, result.Z));
        Assert.Equal(IndirectGuardReason.None, result.Reason);
    }

    [Fact]
    public void ClampDispatch_PermutedAxes_ChecksAgainstPhysicalLimitsAndPermutesOutput()
    {
        // Logical axis 0 -> physical 2 (limit 65535), logical 1 -> physical 0 (limit 100000), logical 2 -> physical 1 (limit 65535)
        var valid = IndirectArgumentGuard.ClampDispatch(
            300u, 80000u, 2u,
            maxX: 100000u, maxY: 65535u, maxZ: 65535u,
            axisX: 2, axisY: 0, axisZ: 1);
        Assert.Equal((80000u, 2u, 300u), (valid.X, valid.Y, valid.Z));
        Assert.Equal(IndirectGuardReason.None, valid.Reason);

        // Logical axis 0 = 70000 maps to physical Z (limit 65535) -> must zero all three
        var invalid = IndirectArgumentGuard.ClampDispatch(
            70000u, 1u, 1u,
            maxX: 100000u, maxY: 65535u, maxZ: 65535u,
            axisX: 2, axisY: 0, axisZ: 1);
        Assert.Equal((0u, 0u, 0u), (invalid.X, invalid.Y, invalid.Z));
        Assert.Equal(IndirectGuardReason.CountClamped, invalid.Reason);
    }

    [Fact]
    public void ClampDrawIndexed_ValidDraw_PassesThroughUnchanged()
    {
        var vertexOffset = unchecked((uint)-12);
        var result = IndirectArgumentGuard.ClampDrawIndexed(
            indexCount: 22536u, instanceCount: 1u, firstIndex: 1024u, vertexOffset: vertexOffset, firstInstance: 7u,
            boundIndexRange: 24576u);

        Assert.Equal(22536u, result.IndexCount);
        Assert.Equal(1u, result.InstanceCount);
        Assert.Equal(1024u, result.FirstIndex);
        Assert.Equal(vertexOffset, result.VertexOffset);
        Assert.Equal(7u, result.FirstInstance);
        Assert.Equal(IndirectGuardReason.None, result.Reason);
    }

    [Fact]
    public void ClampDrawIndexed_IndexCountExceedsRemainingRange_ClampsToRangeMinusFirstIndex()
    {
        var result = IndirectArgumentGuard.ClampDrawIndexed(
            indexCount: 0x81818181u, instanceCount: 2u, firstIndex: 4000u, vertexOffset: 15u, firstInstance: 3u,
            boundIndexRange: 24576u);

        Assert.Equal(20576u, result.IndexCount);
        Assert.Equal(2u, result.InstanceCount);
        Assert.Equal(4000u, result.FirstIndex);
        Assert.Equal(15u, result.VertexOffset);
        Assert.Equal(3u, result.FirstInstance);
        Assert.Equal(IndirectGuardReason.CountClamped, result.Reason);
    }

    [Theory]
    [InlineData(24576u, 24576u, 100u)]
    [InlineData(24576u, 50000u, 100u)]
    [InlineData(24576u, 0x81818181u, 0x81818181u)]
    [InlineData(24576u, uint.MaxValue, uint.MaxValue)]
    [InlineData(0u, 0u, 10u)]
    public void ClampDrawIndexed_FirstIndexAtOrPastRange_ZeroesIndexCountWithoutOverflow(
        uint boundRange, uint firstIndex, uint indexCount)
    {
        var result = IndirectArgumentGuard.ClampDrawIndexed(
            indexCount: indexCount, instanceCount: 1u, firstIndex: firstIndex, vertexOffset: 0u, firstInstance: 0u,
            boundIndexRange: boundRange);

        Assert.Equal(0u, result.IndexCount);
        Assert.Equal(0u, result.FirstIndex);
        Assert.Equal(1u, result.InstanceCount);
        Assert.Equal(IndirectGuardReason.CountClamped | IndirectGuardReason.FirstIndexOutOfRange, result.Reason);
    }

    [Fact]
    public void ClampDrawIndexed_ZeroIndexCountWithStaleFirstIndex_DoesNotFlagClamp()
    {
        var result = IndirectArgumentGuard.ClampDrawIndexed(
            indexCount: 0u, instanceCount: 1u, firstIndex: 50000u, vertexOffset: 0u, firstInstance: 0u,
            boundIndexRange: 24576u);

        Assert.Equal(0u, result.IndexCount);
        Assert.Equal(0u, result.FirstIndex);
        Assert.Equal(1u, result.InstanceCount);
        Assert.Equal(IndirectGuardReason.None, result.Reason);
    }

    [Fact]
    public void ClampDrawIndexed_InstanceCountAboveCap_ZeroesInstanceCount()
    {
        var cap = IndirectArgumentGuard.MaxInstanceCount;
        var atCap = IndirectArgumentGuard.ClampDrawIndexed(300u, cap, 0u, 0u, 0u, 1000u);
        Assert.Equal(cap, atCap.InstanceCount);
        Assert.Equal(IndirectGuardReason.None, atCap.Reason);

        var overCap = IndirectArgumentGuard.ClampDrawIndexed(300u, cap + 1u, 0u, 0u, 0u, 1000u);
        Assert.Equal(300u, overCap.IndexCount);
        Assert.Equal(0u, overCap.InstanceCount);
        Assert.Equal(IndirectGuardReason.InstanceCap, overCap.Reason);

        var poisonBoth = IndirectArgumentGuard.ClampDrawIndexed(0x81818181u, 0x3F800000u, 0u, 0u, 0u, 1000u);
        Assert.Equal(1000u, poisonBoth.IndexCount);
        Assert.Equal(0u, poisonBoth.InstanceCount);
        Assert.Equal(IndirectGuardReason.CountClamped | IndirectGuardReason.InstanceCap, poisonBoth.Reason);
    }

    [Fact]
    public void ClampDrawAuto_ValidAndOverCapCases()
    {
        var vtxCap = IndirectArgumentGuard.MaxAutoVertexCount;
        var instCap = IndirectArgumentGuard.MaxInstanceCount;

        var valid = IndirectArgumentGuard.ClampDrawAuto(vtxCap, instCap, 10u, 20u);
        Assert.Equal((vtxCap, instCap, 10u, 20u, IndirectGuardReason.None),
            (valid.VertexCount, valid.InstanceCount, valid.FirstVertex, valid.FirstInstance, valid.Reason));

        var badVtx = IndirectArgumentGuard.ClampDrawAuto(0x81818181u, 1u, 10u, 20u);
        Assert.Equal((0u, 1u, 10u, 20u, IndirectGuardReason.CountClamped),
            (badVtx.VertexCount, badVtx.InstanceCount, badVtx.FirstVertex, badVtx.FirstInstance, badVtx.Reason));

        var badInst = IndirectArgumentGuard.ClampDrawAuto(120u, instCap + 1u, 10u, 20u);
        Assert.Equal((120u, 0u, 10u, 20u, IndirectGuardReason.InstanceCap),
            (badInst.VertexCount, badInst.InstanceCount, badInst.FirstVertex, badInst.FirstInstance, badInst.Reason));

        var badBoth = IndirectArgumentGuard.ClampDrawAuto(0x81818181u, 0x81818181u, 10u, 20u);
        Assert.Equal((0u, 0u, 10u, 20u, IndirectGuardReason.CountClamped | IndirectGuardReason.InstanceCap),
            (badBoth.VertexCount, badBoth.InstanceCount, badBoth.FirstVertex, badBoth.FirstInstance, badBoth.Reason));
    }

    [Fact]
    public void LogDrainer_DecodesRecordsWaitsForIncompleteStampHandlesWrapAndRateLimits()
    {
        const uint capacity = 8;
        var ring = new uint[IndirectArgumentGuard.LogHeaderWords + capacity * IndirectArgumentGuard.LogRecordWords];
        var drainer = new IndirectGuardLogDrainer((2147483647u, 65535u, 65535u), capacity: capacity, burstLimit: 4);
        var lines = new List<string>();

        static void WriteRecord(
            uint[] buf, uint cap, uint seq, IndirectGuardKind kind, IndirectGuardReason reason,
            ulong guestAddr, ulong shaderHash, uint w0, uint w1, uint w2, uint w3, uint w4, uint limit0, bool stampReady = true)
        {
            var entry = (int)(IndirectArgumentGuard.LogHeaderWords + (seq & (cap - 1)) * IndirectArgumentGuard.LogRecordWords);
            buf[entry + 1] = (uint)kind | ((uint)reason << 16);
            buf[entry + 2] = (uint)guestAddr;
            buf[entry + 3] = (uint)(guestAddr >> 32);
            buf[entry + 4] = (uint)shaderHash;
            buf[entry + 5] = (uint)(shaderHash >> 32);
            buf[entry + 6] = w0;
            buf[entry + 7] = w1;
            buf[entry + 8] = w2;
            buf[entry + 9] = w3;
            buf[entry + 10] = w4;
            buf[entry + 11] = limit0;
            buf[entry + 0] = stampReady ? seq + 1 : 0u;
            buf[0] = seq + 1;
        }

        // Empty ring produces nothing.
        Assert.Equal(0, drainer.Drain(ring, lines.Add));
        Assert.Empty(lines);

        // Record 0 with stamp not written yet: drainer stops and does not drop it.
        WriteRecord(ring, capacity, 0, IndirectGuardKind.Dispatch, IndirectGuardReason.CountClamped,
            0x000000500CE23724ul, 0x65B99CF24AE86926ul, 0x81818181u, 0x81818181u, 0x81818181u, 0, 0, 0, stampReady: false);
        Assert.Equal(0, drainer.Drain(ring, lines.Add));
        Assert.Empty(lines);

        // Once GPU writes stamp = 1, drainer emits [GPU][IGUARD] line with all diagnostic fields.
        ring[IndirectArgumentGuard.LogHeaderWords + 0] = 1;
        Assert.Equal(1, drainer.Drain(ring, lines.Add));
        Assert.Single(lines);
        Assert.Contains("[GPU][IGUARD]", lines[0]);
        Assert.Contains("kind=dispatch", lines[0]);
        Assert.Contains("addr=0x000000500CE23724", lines[0]);
        Assert.Contains("shader=0x65B99CF24AE86926", lines[0]);
        Assert.Contains("0x81818181", lines[0]);

        // Record 1: draw_indexed with negative vertex offset.
        lines.Clear();
        WriteRecord(ring, capacity, 1, IndirectGuardKind.DrawIndexed,
            IndirectGuardReason.CountClamped | IndirectGuardReason.InstanceCap,
            0x0000005011223344ul, 0x1806C6378F627531ul, 0x81818181u, 0x3F800000u, 12u, unchecked((uint)-5), 3u, 24576u);
        Assert.Equal(1, drainer.Drain(ring, lines.Add));
        Assert.Single(lines);
        Assert.Contains("kind=draw_indexed", lines[0]);
        Assert.Contains("shader=0x1806C6378F627531", lines[0]);
        Assert.Contains("bound=24576", lines[0]);
        Assert.Contains("vtxOff=-5", lines[0]);

        // Burst rate-limiting: emit 8 more events for same (DrawAuto, hash=0xAA). Burst=4 logs hits 1,2,3,4 and power-of-two hit 8 (5 lines total).
        lines.Clear();
        for (uint seq = 2; seq < 10; seq++)
        {
            WriteRecord(ring, capacity, seq, IndirectGuardKind.DrawAuto, IndirectGuardReason.CountClamped,
                0x5000_0000ul + seq * 16, 0x0000_0000_0000_00AAul, 0x81818181u, 1u, 0u, 0u, 0u, IndirectArgumentGuard.MaxAutoVertexCount);
        }
        Assert.Equal(8, drainer.Drain(ring, lines.Add));
        Assert.Equal(5, lines.Count);
        Assert.Contains("hit=1 ", lines[0]);
        Assert.Contains("hit=4 ", lines[3]);
        Assert.Contains("hit=8 ", lines[4]);

        // Ring wrap: write 12 new records (capacity=8) -> 4 dropped, 8 drained.
        lines.Clear();
        for (uint seq = 10; seq < 22; seq++)
        {
            WriteRecord(ring, capacity, seq, IndirectGuardKind.Dispatch, IndirectGuardReason.CountClamped,
                0x6000_0000ul + seq * 16, 0x0000_0000_0000_00BBul, 0x81818181u, 1u, 1u, 0u, 0u, 0u);
        }
        var drained = drainer.Drain(ring, lines.Add);
        Assert.Equal(8, drained);
        Assert.Equal(4ul, drainer.TotalDropped);
        Assert.Contains(lines, l => l.Contains("dropped=4"));
    }

    private static ShaderProgramInfo ProgramWithHash(ShaderStageKind stage, ulong hash) =>
        new() { Stage = stage, Hash = hash, ParameterExportMask = 1, Buffers = [], Images = [] };

    [Fact]
    public void RenderRecorder_GuardsDrawIndexedBeforeCommitAndRendering()
    {
        var host = new RecordingRenderHost { GuardsIndirectArguments = true };
        var vertexProgram = ProgramWithHash(ShaderStageKind.Vertex, 0x1806C6378F627531ul);
        var pixelProgram = ProgramWithHash(ShaderStageKind.Pixel, 0xABCDul);
        var pipelines = new FakePipelineProvider
        {
            Graphics = RenderExecutorFixtures.Programs(
                vertexStage: RenderExecutorFixtures.Stage(vertexProgram),
                pixelStage: RenderExecutorFixtures.Stage(pixelProgram)),
        };
        var executor = new RenderExecutor(host, pipelines);
        var banks = RenderExecutorFixtures.Banks();
        var argsAddr = RecordingRenderHost.MemoryBase + 0x60_0000;
        var indexAddr = RecordingRenderHost.MemoryBase + 0x40_0000;
        var args = new SharpEmu.Libs.Gpu.GpuCommands.DrawIndexedArguments(
            0x1000, 0x27, 24576u, indexAddr, 0u, 1u, 0, 0,
            SharpEmu.Libs.Gpu.GpuCommands.DrawOffsetSource.IndirectArguments,
            IndirectArgumentsAddress: argsAddr);

        executor.DrawIndexed(1, banks, in args);

        var guardIndex = host.Calls.FindIndex(c => c.StartsWith("guard_indexed ", StringComparison.Ordinal));
        var commitIndex = host.Calls.FindIndex(c => c.StartsWith("commit Graphics ", StringComparison.Ordinal));
        var beginRenderIndex = host.Calls.FindIndex(c => c.StartsWith("begin_rendering ", StringComparison.Ordinal));
        var drawIndex = host.Calls.FindIndex(c => c.StartsWith("draw_indexed_indirect ", StringComparison.Ordinal));

        Assert.True(guardIndex >= 0);
        Assert.True(guardIndex < commitIndex, $"Guard must run before Graphics CommitBindings (push constants): {string.Join(" | ", host.Calls)}");
        Assert.True(guardIndex < beginRenderIndex, "Guard must run outside dynamic rendering.");
        Assert.True(beginRenderIndex < drawIndex);
        Assert.Contains("bound=24576 count=1 shader=1806C6378F627531", host.Calls[guardIndex]);
        Assert.Equal($"draw_indexed_indirect {host.GuardScratchHandle:X}:0", host.Calls[drawIndex]);
    }

    [Fact]
    public void RenderRecorder_GuardsDrawIndexedRunWithConsecutiveScratchSlots()
    {
        var host = new RecordingRenderHost { GuardsIndirectArguments = true, ShareIndexedBindings = true };
        var vertexProgram = ProgramWithHash(ShaderStageKind.Vertex, 0x1806C6378F627531ul);
        var pixelProgram = ProgramWithHash(ShaderStageKind.Pixel, 0xABCDul);
        var pipelines = new FakePipelineProvider
        {
            Graphics = RenderExecutorFixtures.Programs(
                vertexStage: RenderExecutorFixtures.Stage(vertexProgram),
                pixelStage: RenderExecutorFixtures.Stage(pixelProgram)),
        };
        var executor = new RenderExecutor(host, pipelines);
        var banks = RenderExecutorFixtures.Banks();
        var argsAddr = RecordingRenderHost.MemoryBase + 0x60_0000;
        var indexAddr = RecordingRenderHost.MemoryBase + 0x40_0000;
        var args = new SharpEmu.Libs.Gpu.GpuCommands.DrawIndexedArguments(
            0x1000, 0x27, 24576u, indexAddr, 0u, 1u, 0, 0,
            SharpEmu.Libs.Gpu.GpuCommands.DrawOffsetSource.IndirectArguments,
            IndirectArgumentsAddress: argsAddr);

        executor.DrawIndexedCore(1, banks, in args, offsets: [0u, 20u, 40u]);

        var guardCalls = host.Calls.Where(c => c.StartsWith("guard_indexed ", StringComparison.Ordinal)).ToArray();
        var drawCalls = host.Calls.Where(c => c.StartsWith("draw_indexed_indirect ", StringComparison.Ordinal)).ToArray();
        Assert.Single(guardCalls);
        Assert.Contains("count=3 ", guardCalls[0]);
        Assert.Equal(3, drawCalls.Length);
        Assert.Equal($"draw_indexed_indirect {host.GuardScratchHandle:X}:0", drawCalls[0]);
        Assert.Equal($"draw_indexed_indirect {host.GuardScratchHandle:X}:20", drawCalls[1]);
        Assert.Equal($"draw_indexed_indirect {host.GuardScratchHandle:X}:40", drawCalls[2]);
    }

    [Fact]
    public void RenderRecorder_GuardsDrawAutoAndSkipsGuardWhenDisabled()
    {
        var argsAddr = RecordingRenderHost.MemoryBase + 0x60_0000;
        var args = new SharpEmu.Libs.Gpu.GpuCommands.DrawAutoArguments(
            0x1000, 0x24, uint.MaxValue, 1u, 0u, 0u,
            SharpEmu.Libs.Gpu.GpuCommands.DrawOffsetSource.IndirectArguments,
            IndirectArgumentsAddress: argsAddr);

        var guardedHost = new RecordingRenderHost { GuardsIndirectArguments = true };
        var vertexProgram = ProgramWithHash(ShaderStageKind.Vertex, 0xDEAD0001ul);
        var pipelines = new FakePipelineProvider
        {
            Graphics = RenderExecutorFixtures.Programs(vertexStage: RenderExecutorFixtures.Stage(vertexProgram)),
        };
        new RenderExecutor(guardedHost, pipelines).DrawAuto(1, RenderExecutorFixtures.Banks(), in args);

        var guardIndex = guardedHost.Calls.FindIndex(c => c.StartsWith("guard_draw ", StringComparison.Ordinal));
        var commitIndex = guardedHost.Calls.FindIndex(c => c.StartsWith("commit Graphics ", StringComparison.Ordinal));
        var drawIndex = guardedHost.Calls.FindIndex(c => c.StartsWith("draw_indirect ", StringComparison.Ordinal));
        Assert.True(guardIndex >= 0 && guardIndex < commitIndex && commitIndex < drawIndex);
        Assert.Equal($"draw_indirect {guardedHost.GuardScratchHandle:X}:0", guardedHost.Calls[drawIndex]);

        var unguardedHost = new RecordingRenderHost { GuardsIndirectArguments = false };
        new RenderExecutor(unguardedHost, pipelines).DrawAuto(1, RenderExecutorFixtures.Banks(), in args);
        Assert.DoesNotContain(unguardedHost.Calls, c => c.StartsWith("guard_draw ", StringComparison.Ordinal));
        Assert.Contains(unguardedHost.Calls, c => c.StartsWith("draw_indirect ", StringComparison.Ordinal) && !c.Contains($"{unguardedHost.GuardScratchHandle:X}"));
    }

    [Fact]
    public void RenderRecorder_GuardsDispatchIndirectBeforeCommitAndCheckedWindow()
    {
        var host = new RecordingRenderHost { GuardsIndirectArguments = true, DeferBarriers = true };
        var computeProgram = ProgramWithHash(ShaderStageKind.Compute, 0x65B99CF24AE86926ul);
        var pipelines = new FakePipelineProvider
        {
            Compute = RenderExecutorFixtures.ComputeProgram(
                stage: RenderExecutorFixtures.Stage(computeProgram),
                threadsX: 8, threadsY: 8, threadsZ: 1),
        };
        var executor = new RenderExecutor(host, pipelines);
        var banks = RenderExecutorFixtures.Banks();
        banks.Shader.Compute.ThreadsX = 8;
        banks.Shader.Compute.ThreadsY = 8;
        banks.Shader.Compute.ThreadsZ = 1;
        var argsAddr = RecordingRenderHost.MemoryBase + 0x70_0000;

        executor.Dispatch(1, banks, 0, 0, 0, 0x01u, argsAddr);

        var guardIndex = host.Calls.FindIndex(c => c.StartsWith("guard_dispatch ", StringComparison.Ordinal));
        var commitIndex = host.Calls.FindIndex(c => c.StartsWith("commit Compute ", StringComparison.Ordinal));
        var checkedBeginIndex = host.Calls.IndexOf("checked_begin");
        var bindPipelineIndex = host.Calls.FindIndex(c => c.StartsWith("bind_pipeline Compute ", StringComparison.Ordinal));
        var dispatchIndex = host.Calls.FindIndex(c => c.StartsWith("dispatch_indirect ", StringComparison.Ordinal));
        var checkedEndIndex = host.Calls.IndexOf("checked_end");

        Assert.True(guardIndex >= 0);
        Assert.True(guardIndex < commitIndex);
        Assert.True(commitIndex < checkedBeginIndex);
        Assert.True(checkedBeginIndex < bindPipelineIndex);
        Assert.True(bindPipelineIndex < dispatchIndex);
        Assert.True(dispatchIndex < checkedEndIndex);
        Assert.Contains("shader=65B99CF24AE86926", host.Calls[guardIndex]);
        Assert.Equal($"dispatch_indirect {host.GuardScratchHandle:X}:0", host.Calls[dispatchIndex]);
    }
}
