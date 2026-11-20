// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.ShaderCompiler.Resources;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Rendering.RenderExecutorFixtures;

namespace SharpEmu.Libs.Tests.Gpu.Rendering;

[Collection(SchedulingStateCollection.Name)]
public sealed class DispatchChainTests : IDisposable
{
    private const ulong BufferA = RecordingRenderHost.MemoryBase + 0x70_0000;
    private const ulong BufferB = RecordingRenderHost.MemoryBase + 0x71_0000;
    private const ulong ImageA = RecordingRenderHost.MemoryBase + 0x80_0000;
    private readonly RecordingRenderHost _host = new() { DeferBarriers = true };
    private readonly FakePipelineProvider _pipelines = new();
    private readonly RenderExecutor _executor;
    private readonly FatalScope _fatal = new();

    public DispatchChainTests() => _executor = new RenderExecutor(_host, _pipelines);

    public void Dispose() => _fatal.Dispose();

    private static BufferResourceInfo Written => new(false, true, false, false, false, 4);

    private static BufferResourceInfo Read => new(true, false, false, false, false, 4);

    // As the shader tracker records an atomic binding: read, written and atomic.
    private static BufferResourceInfo Atomic => new(true, true, true, false, false, 4);

    private void Dispatch(ulong submitId, BufferResourceInfo[] buffers, uint[][] descriptors)
    {
        _pipelines.Compute = ComputeProgram(Stage(Program(ShaderStageKind.Compute, buffers: buffers), buffers: descriptors));
        _executor.Dispatch(submitId, Banks(), 1, 1, 1, 0x41);
    }

    private int HazardBarriers => _host.Calls.Count(call => call == "write_hazard_barrier");

    private static ShaderStageResources RuntimeCallee()
    {
        var caller = new ShaderProgramInfo
        {
            Stage = ShaderStageKind.Compute,
            Buffers = [Written],
            UsesDeviceAddresses = true,
            CallRecordCallees = [new CallRecordCallee([], [], 16)],
        };
        return new ShaderStageResources(caller, new ResourceSnapshot
        {
            Buffers = [BufferDescriptor(BufferB, 4, 16)],
            DeviceAddressRanges = [new(1, BufferB, 64, true, true)],
        })
        {
            CallRecords = [(0x1000, BufferA)],
        };
    }

    private static ShaderStageResources BindlessHeap()
    {
        var caller = new ShaderProgramInfo
        {
            Stage = ShaderStageKind.Compute,
            Buffers = [Written],
            Bindings = new BindingLayout { UsesBindlessHeap = true },
        };
        return Stage(caller, [BufferDescriptor(BufferB, 4, 16)]);
    }

    private static ShaderStageResources ImageReader()
    {
        var program = new ShaderProgramInfo
        {
            Stage = ShaderStageKind.Compute,
            Images = [new ImageResourceInfo(SharpEmu.Libs.Gpu.Rendering.ImageResourceClass.Sampled, false)],
        };
        return new ShaderStageResources(program, new ResourceSnapshot { Images = [[(uint)(ImageA >> 8), 0, 0, 0, 0, 0, 0, 0]] });
    }

    private void DispatchPair(ShaderStageResources first, ShaderStageResources second)
    {
        _pipelines.Compute = ComputeProgram(first);
        _executor.Dispatch(1, Banks(), 1, 1, 1, 0x41);
        _pipelines.Compute = ComputeProgram(second);
        _executor.Dispatch(2, Banks(), 1, 1, 1, 0x41);
    }

    private static ShaderStageResources BufferWriter() =>
        Stage(Program(ShaderStageKind.Compute, buffers: [Written]), [BufferDescriptor(BufferA, 4, 16)]);

    // The heap or a callee may write an image the next dispatch reads, or read one a previous dispatch wrote. Neither
    // image is in the caller's explicit image list, so an image access next to them keeps the barrier.
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void HiddenAccessesKeepTheBarrierNextToAnImageAccess(bool callee, bool hiddenFirst)
    {
        var hidden = callee ? RuntimeCallee() : BindlessHeap();
        if (hiddenFirst)
        {
            DispatchPair(hidden, ImageReader());
        }
        else
        {
            DispatchPair(ImageReader(), hidden);
        }

        // A first member that writes storage starts the chain with a barrier; the image reader writes nothing.
        Assert.Equal(hiddenFirst ? 2 : 1, HazardBarriers);
        Assert.True(_host.Calls.LastIndexOf("write_hazard_barrier") > _host.Calls.IndexOf("checked_end"));
    }

    // Their buffer accesses are ordered by the guest like any other member's.
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void HiddenAccessesShareTheChainWithBufferDispatches(bool callee, bool hiddenFirst)
    {
        var hidden = callee ? RuntimeCallee() : BindlessHeap();
        if (hiddenFirst)
        {
            DispatchPair(hidden, BufferWriter());
        }
        else
        {
            DispatchPair(BufferWriter(), hidden);
        }

        Assert.Equal(1, HazardBarriers);
    }

    [Fact]
    public void DisjointDispatchesShareOneHazardBarrierAndDeferTheirAccessBarriers()
    {
        Dispatch(1, [Written], [BufferDescriptor(BufferA, 4, 16)]);
        Dispatch(2, [Written], [BufferDescriptor(BufferB, 4, 16)]);

        Assert.Equal(1, HazardBarriers);
        Assert.Equal(2, _host.Calls.Count(call => call == "defer_access_barrier"));
        Assert.DoesNotContain("access_barrier", _host.Calls);
        var window = _host.Calls.IndexOf("checked_begin");
        Assert.True(window >= 0 && _host.Calls.IndexOf("dispatch 1 1 1") > window && _host.Calls.IndexOf("checked_end") > _host.Calls.IndexOf("dispatch 1 1 1"));
    }

    [Fact]
    public void AReadOfAChainWriteTheGuestLeftUnorderedSharesOneHazardBarrier()
    {
        Dispatch(1, [Written], [BufferDescriptor(BufferA, 4, 16)]);
        Dispatch(2, [Read], [BufferDescriptor(BufferA + 0x20, 4, 4)]);
        Dispatch(3, [Written], [BufferDescriptor(BufferA, 4, 16)]);

        Assert.Equal(1, HazardBarriers);
        Assert.Equal(3, _host.Calls.Count(call => call == "defer_access_barrier"));
    }

    // Plain and atomic accesses of one or two programs over the same bytes: the guest put no ordering packet between them.
    [Theory]
    [InlineData("written", "written", false)]
    [InlineData("written", "written", true)]
    [InlineData("atomic", "atomic", false)]
    [InlineData("written", "atomic", false)]
    [InlineData("atomic", "read", false)]
    public void OverlapsTheGuestLeftUnorderedShareOneHazardBarrier(string first, string second, bool otherProgram)
    {
        static BufferResourceInfo Access(string kind) => kind switch { "atomic" => Atomic, "read" => Read, _ => Written };
        Dispatch(1, [Access(first)], [BufferDescriptor(BufferA, 4, 16)]);
        if (otherProgram)
        {
            var other = new ShaderProgramInfo { Stage = ShaderStageKind.Compute, Hash = 0x0BAD_C0DE, Buffers = [Access(second)] };
            _pipelines.Compute = ComputeProgram(Stage(other, [BufferDescriptor(BufferA + 0x20, 4, 4)]));
            _executor.Dispatch(2, Banks(), 1, 1, 1, 0x41);
        }
        else
        {
            Dispatch(2, [Access(second)], [BufferDescriptor(BufferA + 0x20, 4, 4)]);
        }

        Assert.Equal(1, HazardBarriers);
    }

    [Fact]
    public void ALongRunOverOneSpanKeepsOneBarrier()
    {
        var chain = new DispatchChain();
        var stage = Stage(Program(ShaderStageKind.Compute, buffers: [Written]), [BufferDescriptor(BufferA, 4, 16)]);
        var record = new ResolvedDispatch { HasStorageWrites = true };
        var barriers = 0;
        for (var index = 0; index < 2000; index++)
        {
            barriers += chain.NeedsHazardBarrier(record, in stage, promotions: 0) ? 1 : 0;
            chain.Commit(deferred: true, promotions: 0);
        }

        Assert.Equal(1, barriers);
    }

    [Fact]
    public void AGuestFlushBetweenOverlappingDispatchesKeepsTheHazardBarrier()
    {
        Dispatch(1, [Written], [BufferDescriptor(BufferA, 4, 16)]);
        _host.Promotions++;
        Dispatch(2, [Read, Written], [BufferDescriptor(BufferA + 0x20, 4, 4), BufferDescriptor(BufferB, 4, 4)]);

        Assert.Equal(2, HazardBarriers);
    }

    // The preparation records its own ordered native commands (uploads, copies, sweeps) and would flush a pending guest
    // barrier on its own; a hazard barrier requested before it joins that barrier instead of following it.
    [Fact]
    public void TheHazardBarrierIsRequestedBeforeThePreparation()
    {
        Dispatch(1, [Written], [BufferDescriptor(BufferA, 4, 16)]);

        var hazard = _host.Calls.IndexOf("write_hazard_barrier");
        Assert.True(hazard >= 0);
        Assert.True(hazard < _host.Calls.FindIndex(call => call.StartsWith("bind_resources", StringComparison.Ordinal)));
    }

    [Fact]
    public void APromotionOutsideTheChainStartsANewOne()
    {
        Dispatch(1, [Written], [BufferDescriptor(BufferA, 4, 16)]);
        _host.Promotions++;
        Dispatch(2, [Written], [BufferDescriptor(BufferB, 4, 16)]);

        Assert.Equal(2, HazardBarriers);
    }

    [Fact]
    public void AnUndeferredHostKeepsTheAccessBarrierAfterEveryDispatch()
    {
        _host.DeferBarriers = false;
        Dispatch(1, [Written], [BufferDescriptor(BufferA, 4, 16)]);
        Dispatch(2, [Written], [BufferDescriptor(BufferB, 4, 16)]);

        Assert.Equal(2, HazardBarriers);
        Assert.Equal(2, _host.Calls.Count(call => call == "access_barrier"));
    }
}
