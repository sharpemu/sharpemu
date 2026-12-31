// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.ShaderCompiler.Resources;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Rendering.RenderExecutorFixtures;
using ResourceSnapshot = SharpEmu.ShaderCompiler.Resources.ResourceSnapshot;

namespace SharpEmu.Libs.Tests.Gpu.Rendering;

// An ordered append dispatch (initiator bit 3) hands out the ranges of its counter in launch order, so each of its groups is
// a dispatch of its own that waits for the one before.
[Collection(SchedulingStateCollection.Name)]
public sealed class OrderedDispatchTests : IDisposable
{
    private const ulong Arguments = RecordingRenderHost.MemoryBase + 0x1000;
    private readonly FatalScope _fatal = new();

    public void Dispose() => _fatal.Dispose();

    private static ComputeProgram Counting(bool globalDataShare, bool spill = false)
    {
        var info = new ShaderResourceInfo();
        return ComputeProgram(new ShaderStageResources(new ShaderProgramInfo
        {
            Stage = ShaderStageKind.Compute,
            Resources = new SpecializedResourceInfo { Info = info },
            Bindings = BindingLayout.Allocate(info, [], globalDataShare, usesFlattenedTable: false, usesShaderBase: false, usesLocalDataShareSpill: spill),
        }, new ResourceSnapshot()));
    }

    private static IEnumerable<string> Dispatches(uint initiator, bool globalDataShare, uint x, uint y, uint z, bool indirect = false, bool spill = false)
    {
        var host = new RecordingRenderHost { GuardsIndirectArguments = true };
        Assert.True(host.GuestMemory.TryWrite(Arguments, [(byte)x, 0, 0, 0, (byte)y, 0, 0, 0, (byte)z, 0, 0, 0]));
        var executor = new RenderExecutor(host, new FakePipelineProvider { Compute = Counting(globalDataShare, spill) });
        if (indirect) executor.Dispatch(1, Banks(), 0, 0, 0, initiator, Arguments);
        else executor.Dispatch(1, Banks(), x, y, z, initiator);
        return host.Calls.Where(static call => call.StartsWith("dispatch", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheGroupsOfAnOrderedDispatchRunOneAfterAnotherOverXThenYThenZ(bool indirect) =>
        Assert.Equal(
            ["dispatch_base 0 0 0 1 1 1", "dispatch_base 1 0 0 1 1 1 after", "dispatch_base 0 1 0 1 1 1 after", "dispatch_base 1 1 0 1 1 1 after",
             "dispatch_base 0 0 1 1 1 1 after", "dispatch_base 1 0 1 1 1 1 after", "dispatch_base 0 1 1 1 1 1 after", "dispatch_base 1 1 1 1 1 1 after"],
            Dispatches(0x49, globalDataShare: true, 2, 2, 2, indirect));

    [Theory]
    [InlineData(0x41u, true, 2u)]
    [InlineData(0x49u, false, 2u)]
    [InlineData(0x49u, true, 1u)]
    public void ADispatchWithoutAnOrderToKeepRunsWhole(uint initiator, bool globalDataShare, uint groups) =>
        Assert.Equal([$"dispatch {groups} 1 1"], Dispatches(initiator, globalDataShare, groups, 1, 1));

    [Fact]
    public void AnOrderedDispatchWhoseLdsIsInDeviceMemoryKeepsTheOrder() =>
        Assert.Equal(["dispatch_base 0 0 0 1 1 1", "dispatch_base 1 0 0 1 1 1 after"], Dispatches(0x49, globalDataShare: true, 2, 1, 1, spill: true));

    // So many groups run whole. Thread counts (bit 5) are held to the device's group count there.
    [Theory]
    [InlineData(0x49u, 1025u, 1u, "dispatch 1025 1 1")]
    [InlineData(0x49u, 65535u, 2u, "dispatch 65535 2 1")]
    [InlineData(0x69u, 64u * 70000u, 1u, "dispatch 65535 1 1")]
    public void AnOrderedDispatchOfTooManyGroupsRunsWhole(uint initiator, uint x, uint y, string whole) =>
        Assert.Equal([whole], Dispatches(initiator, globalDataShare: true, x, y, 1));

    // A worker cannot read the counts the GPU wrote, so it leaves such a dispatch to the command thread.
    [Theory]
    [InlineData(0x49u, false)]
    [InlineData(0x41u, true)]
    public void AWorkerLeavesAnOrderedIndirectDispatchToTheCommandThread(uint initiator, bool resolves)
    {
        var compute = Counting(globalDataShare: true);
        var executor = new RenderExecutor(new RecordingRenderHost(), new FakePipelineProvider { Compute = compute });

        Assert.Equal(resolves, executor.ResolveDeferredDispatch(1, Banks().Shader.Compute, 0, 0, 0, initiator, compute, serialOnly: false, Arguments) is not null);
    }
}
