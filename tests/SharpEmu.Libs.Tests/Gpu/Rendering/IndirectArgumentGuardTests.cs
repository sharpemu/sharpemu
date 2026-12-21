// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Rendering;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.Rendering;

public sealed class IndirectArgumentGuardTests
{
    [Fact]
    public void RenderRecorder_GuardsDrawIndexedBeforeCommitAndRendering()
    {
        var host = new RecordingRenderHost { GuardsIndirectArguments = true };
        var pipelines = new FakePipelineProvider
        {
            Graphics = RenderExecutorFixtures.Programs(),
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
        Assert.Contains("bound=24576 count=1 ", host.Calls[guardIndex]);
        Assert.Equal($"draw_indexed_indirect {host.GuardScratchHandle:X}:0", host.Calls[drawIndex]);
    }

    [Fact]
    public void RenderRecorder_GuardsDrawIndexedRunWithConsecutiveScratchSlots()
    {
        var host = new RecordingRenderHost { GuardsIndirectArguments = true, ShareIndexedBindings = true };
        var pipelines = new FakePipelineProvider
        {
            Graphics = RenderExecutorFixtures.Programs(),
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

    // A repeated draw keeps its bindings and draws from a guarded slot when the guard fits the open scope; otherwise it is
    // recorded in full behind its own guard pass. The guest's record never reaches the draw.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RenderRecorder_ReplaysAGuardedDrawOnlyFromASlotOfTheOpenScope(bool guardsInScope)
    {
        var host = new RecordingRenderHost { GuardsIndirectArguments = true, GuardsInScope = guardsInScope, ReplaysDraws = true, Scope = new DrawScopeToken(1, 1, 1) };
        ShaderStageResources Stage(ShaderStageKind kind) =>
            RenderExecutorFixtures.Stage(RenderExecutorFixtures.Program(kind, bindings: new SharpEmu.ShaderCompiler.Resources.BindingLayout()));
        var executor = new RenderExecutor(host, new FakePipelineProvider
        {
            Graphics = RenderExecutorFixtures.Programs(vertexStage: Stage(ShaderStageKind.Vertex), pixelStage: Stage(ShaderStageKind.Pixel)),
        });
        var banks = RenderExecutorFixtures.Banks();
        var args = new SharpEmu.Libs.Gpu.GpuCommands.DrawIndexedArguments(
            0x1000, 0x27, 24576u, RecordingRenderHost.MemoryBase + 0x40_0000, 0u, 1u, 0, 0,
            SharpEmu.Libs.Gpu.GpuCommands.DrawOffsetSource.IndirectArguments,
            IndirectArgumentsAddress: RecordingRenderHost.MemoryBase + 0x60_0000);

        host.ItemSequence = 1;
        executor.DrawIndexed(1, banks, in args);
        host.Calls.Clear();
        host.ItemSequence = 2;
        executor.DrawIndexed(1, banks, in args);

        Assert.Equal(guardsInScope ? 1 : 0, host.Calls.Count(c => c.StartsWith("guard_in_scope bound=24576 ", StringComparison.Ordinal)));
        Assert.Equal(guardsInScope ? 0 : 1, host.Calls.Count(c => c.StartsWith("guard_indexed ", StringComparison.Ordinal)));
        Assert.Equal(guardsInScope ? 0 : 1, host.Calls.Count(c => c.StartsWith("commit Graphics ", StringComparison.Ordinal)));
        Assert.Equal($"draw_indexed_indirect {host.GuardScratchHandle:X}:20",
            Assert.Single(host.Calls, c => c.StartsWith("draw_indexed_indirect ", StringComparison.Ordinal)));
    }

    // The guard ends the rendering scope, so the presenter's CanShareIndexedBindings can answer differently before and
    // after it (a packed or mixed-sample attachment the run reads is published). Whichever way the answer changes, every
    // record reaches the draw from the slot the guard wrote for it, once.
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void RenderRecorder_DrawsEveryRecordOfARunFromItsGuardedSlotWhenTheGuardChangesTheGroupingAnswer(bool before, bool after)
    {
        var host = new RecordingRenderHost
        {
            GuardsIndirectArguments = true,
            ShareIndexedBindings = before,
            ShareIndexedBindingsAfterGuard = after,
        };
        var pipelines = new FakePipelineProvider
        {
            Graphics = RenderExecutorFixtures.Programs(),
        };
        var executor = new RenderExecutor(host, pipelines);
        var argsAddr = RecordingRenderHost.MemoryBase + 0x60_0000;
        var indexAddr = RecordingRenderHost.MemoryBase + 0x40_0000;
        var args = new SharpEmu.Libs.Gpu.GpuCommands.DrawIndexedArguments(
            0x1000, 0x27, 24576u, indexAddr, 0u, 1u, 0, 0,
            SharpEmu.Libs.Gpu.GpuCommands.DrawOffsetSource.IndirectArguments,
            IndirectArgumentsAddress: argsAddr);
        uint[] offsets = [0u, 20u, 40u];

        executor.DrawIndexedCore(1, RenderExecutorFixtures.Banks(), in args, offsets);

        // Each guard pass: its first scratch slot, its slot count and the guest offset of the record in its first slot.
        var guards = host.Calls.Where(c => c.StartsWith("guard_indexed ", StringComparison.Ordinal))
            .Select(c => (Slot: HexAfter(c, $"-> {host.GuardScratchHandle:X}:"), Count: int.Parse(Between(c, "count=", " ")),
                Source: Convert.ToUInt64(Between(c, "src=", " ").Split(':')[1], 16)))
            .ToArray();
        var firstSource = guards[0].Source;
        var drawn = new List<ulong>();
        foreach (var call in host.Calls.Where(c => c.StartsWith("draw_indexed_indirect ", StringComparison.Ordinal)))
        {
            Assert.StartsWith($"draw_indexed_indirect {host.GuardScratchHandle:X}:", call);
            var slot = HexAfter(call, $"{host.GuardScratchHandle:X}:");
            var guard = guards.Single(g => slot >= g.Slot && slot < g.Slot + (ulong)g.Count * IndirectArgumentGuard.SlotBytes);
            var index = (int)((slot - guard.Slot) / IndirectArgumentGuard.SlotBytes);
            drawn.Add(guard.Source - firstSource + (guard.Count > 1 ? offsets[index] : 0u));
        }

        Assert.Equal(new ulong[] { 0, 20, 40 }, drawn.Order().ToArray());

        static string Between(string text, string start, string end)
        {
            var from = text.IndexOf(start, StringComparison.Ordinal) + start.Length;
            return text[from..text.IndexOf(end, from, StringComparison.Ordinal)];
        }

        static ulong HexAfter(string text, string start)
        {
            var from = text.IndexOf(start, StringComparison.Ordinal) + start.Length;
            var to = text.IndexOf(' ', from);
            return Convert.ToUInt64(to < 0 ? text[from..] : text[from..to], 16);
        }
    }

    [Fact]
    public void RenderRecorder_GuardsDrawAutoAndUsesOriginalArgumentsOnHostsWithoutGuardSupport()
    {
        var argsAddr = RecordingRenderHost.MemoryBase + 0x60_0000;
        var args = new SharpEmu.Libs.Gpu.GpuCommands.DrawAutoArguments(
            0x1000, 0x24, uint.MaxValue, 1u, 0u, 0u,
            SharpEmu.Libs.Gpu.GpuCommands.DrawOffsetSource.IndirectArguments,
            IndirectArgumentsAddress: argsAddr);

        var guardedHost = new RecordingRenderHost { GuardsIndirectArguments = true };
        var pipelines = new FakePipelineProvider
        {
            Graphics = RenderExecutorFixtures.Programs(),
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
        var pipelines = new FakePipelineProvider
        {
            Compute = RenderExecutorFixtures.ComputeProgram(threadsX: 8, threadsY: 8, threadsZ: 1),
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
        Assert.Contains("axes=0,1,2 ", host.Calls[guardIndex]);
        Assert.Equal($"dispatch_indirect {host.GuardScratchHandle:X}:0", host.Calls[dispatchIndex]);
    }

    [Fact]
    public void GuardDrawRecord_GivesTheRecordsTheGpuGuardWrites()
    {
        const uint vertexLimit = IndirectArgumentGuard.MaxAutoVertexCount;
        const uint instanceLimit = IndirectArgumentGuard.MaxInstanceCount;
        uint[][] indexed =
        [
            [23576u, instanceLimit, 1000u, unchecked((uint)-7), 2u],
            [0x81818181u, 3u, 4000u, 11u, 5u],
            [500u, 0x3F800000u, 30000u, 0u, 0u],
            [100u, 1u, 24576u, 6u, 3u],
        ];
        uint[][] indexedGuarded =
        [
            [23576u, instanceLimit, 1000u, unchecked((uint)-7), 2u],
            [20576u, 3u, 4000u, 11u, 5u],
            [0u, 0u, 0u, 0u, 0u],
            [0u, 1u, 0u, 6u, 3u],
        ];
        for (var index = 0; index < indexed.Length; index++)
        {
            Assert.Equal(indexedGuarded[index], GuardDraw(indexed[index], indexed: true, 24576u, firstInstanceAllowed: true)[..5]);
        }

        Assert.Equal([vertexLimit, instanceLimit, 12u, 1u], GuardDraw([vertexLimit, instanceLimit, 12u, 1u], indexed: false, 0, true)[..4]);
        Assert.Equal([0u, 4u, 9u, 2u], GuardDraw([vertexLimit + 1, 4u, 9u, 2u], indexed: false, 0, true)[..4]);
        Assert.Equal([120u, 0u, 10u, 20u], GuardDraw([120u, instanceLimit + 1, 10u, 20u], indexed: false, 0, true)[..4]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GuardDrawRecord_KeepsANonzeroFirstInstanceOnlyWithTheFeature(bool feature)
    {
        Assert.Equal(feature ? [36u, 2u, 0u, 0u, 5u] : [36u, 0u, 0u, 0u, 0u], GuardDraw([36u, 2u, 0u, 0u, 5u], true, 1024u, feature)[..5]);
        Assert.Equal([36u, 2u, 0u, 0u, 0u], GuardDraw([36u, 2u, 0u, 0u, 0u], true, 1024u, feature)[..5]);
        Assert.Equal(feature ? [3u, 4u, 0u, 7u] : [3u, 0u, 0u, 0u], GuardDraw([3u, 4u, 0u, 7u], false, 0, feature)[..4]);
        Assert.Equal([3u, 4u, 0u, 0u], GuardDraw([3u, 4u, 0u, 0u], false, 0, feature)[..4]);
    }

    [Fact]
    public void GuardDispatchRecord_PermutesTheAxesAndRunsNothingPastALimit()
    {
        uint[] limits = [65535u, 65535u, 65535u];
        var physical = new uint[3];
        IndirectArgumentGuard.GuardDispatchRecord([10u, 20u, 3u], physical, [2, 0, 1], limits);
        Assert.Equal([20u, 3u, 10u], physical);
        IndirectArgumentGuard.GuardDispatchRecord([65536u, 1u, 1u], physical, [2, 0, 1], limits);
        Assert.Equal([0u, 0u, 0u], physical);
    }

    private static uint[] GuardDraw(uint[] words, bool indexed, uint boundIndexRange, bool firstInstanceAllowed)
    {
        var slot = new uint[IndirectArgumentGuard.SlotWords];
        IndirectArgumentGuard.GuardDrawRecord(words, slot, indexed, boundIndexRange, firstInstanceAllowed);
        return slot;
    }
}
