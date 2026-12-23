// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.ShaderCompiler.Resources;
using Xunit;
using ImageResourceClass = SharpEmu.Libs.Gpu.Rendering.ImageResourceClass;
using static SharpEmu.Libs.Tests.Gpu.Rendering.RenderExecutorFixtures;

namespace SharpEmu.Libs.Tests.Gpu.Rendering;

[Collection(SchedulingStateCollection.Name)]
public sealed class DispatchChainTests : IDisposable
{
    private const ulong BufferA = RecordingRenderHost.MemoryBase + 0x70_0000;
    private const ulong BufferB = RecordingRenderHost.MemoryBase + 0x71_0000;
    private readonly RecordingRenderHost _host = new() { DeferBarriers = true };
    private readonly FakePipelineProvider _pipelines = new();
    private readonly RenderExecutor _executor;
    private readonly FatalScope _fatal = new();
    private readonly bool _sameProgramWrites = DispatchChain.SameProgramWrites;

    public DispatchChainTests() => _executor = new RenderExecutor(_host, _pipelines);

    public void Dispose()
    {
        DispatchChain.SameProgramWrites = _sameProgramWrites;
        _fatal.Dispose();
    }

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

    private void DispatchStage(ulong submitId, ShaderStageResources stage)
    {
        _pipelines.Compute = ComputeProgram(stage);
        _executor.Dispatch(submitId, Banks(), 1, 1, 1, 0x41);
    }

    private static ShaderStageResources OtherProgram(BufferResourceInfo access, uint[] descriptor) =>
        Stage(new ShaderProgramInfo { Stage = ShaderStageKind.Compute, Hash = 0x0BAD_C0DE, Buffers = [access] }, [descriptor]);

    private void DispatchIndirect(ulong submitId, ShaderStageResources stage, ulong arguments)
    {
        _pipelines.Compute = ComputeProgram(stage);
        _executor.Dispatch(submitId, Banks(), 1, 1, 1, 0x41, indirectArgumentsAddress: arguments);
    }

    // The guest put no wait or cache event between these dispatches, so on the GPU they run concurrently and it does not
    // rely on their order: whatever their buffers share, the second barrier is dropped.
    [Theory]
    [InlineData("write-write-same-program")]
    [InlineData("write-write-two-programs")]
    [InlineData("read-after-write")]
    [InlineData("write-after-read")]
    [InlineData("atomic-after-write")]
    [InlineData("read-after-atomic")]
    [InlineData("buffer-with-no-records")]
    public void BufferAccessesTheGuestLeftUnorderedShareTheChain(string overlap)
    {
        var a16 = BufferDescriptor(BufferA, 4, 16);
        switch (overlap)
        {
            case "write-write-same-program":
                Dispatch(1, [Written], [a16]);
                Dispatch(2, [Written], [a16]);
                break;
            case "write-write-two-programs":
                Dispatch(1, [Written], [a16]);
                DispatchStage(2, OtherProgram(Written, a16));
                break;
            case "read-after-write":
                Dispatch(1, [Written], [a16]);
                Dispatch(2, [Read], [BufferDescriptor(BufferA + 0x20, 4, 4)]);
                break;
            case "write-after-read":
                Dispatch(1, [Read, Written], [a16, BufferDescriptor(BufferB, 4, 16)]);
                Dispatch(2, [Written], [BufferDescriptor(BufferA + 0x10, 4, 4)]);
                break;
            case "atomic-after-write":
                Dispatch(1, [Written], [a16]);
                Dispatch(2, [Atomic], [a16]);
                break;
            case "read-after-atomic":
                Dispatch(1, [Atomic], [a16]);
                Dispatch(2, [Read], [BufferDescriptor(BufferA + 0x20, 4, 4)]);
                break;
            default:
                // Same bytes as the chain write, but no records: the dispatch reaches none of them.
                Dispatch(1, [Written], [a16]);
                Dispatch(2, [Read, Written], [BufferDescriptor(BufferA, 4, 0), BufferDescriptor(BufferB, 4, 16)]);
                break;
        }

        Assert.Equal(1, HazardBarriers);
    }

    // The guest waited or released a completion between the dispatches: it may rely on their order, so the barrier stays.
    // The wait itself takes none: dispatches that share nothing still run together.
    [Theory]
    [InlineData(true, 2)]
    [InlineData(false, 1)]
    public void ABarrierIsNotDroppedAcrossAGuestWait(bool overlapping, int barriers)
    {
        Dispatch(1, [Written], [BufferDescriptor(BufferA, 4, 16)]);
        _executor.NoteGuestSync();
        Dispatch(2, [Read], [BufferDescriptor(overlapping ? BufferA + 0x20 : BufferB, 4, 4)]);

        Assert.Equal(barriers, HazardBarriers);
    }

    // A barrier was dropped and the guest then waited: the first dispatch behind the wait takes the barrier, whatever it
    // touches, so everything left unordered is ordered there. Without the wait nothing does.
    [Theory]
    [InlineData(true, 2)]
    [InlineData(false, 1)]
    public void ABarrierDroppedInFrontOfAGuestWaitIsTakenBehindIt(bool wait, int barriers)
    {
        Dispatch(1, [Written], [BufferDescriptor(BufferA, 4, 16)]);
        Dispatch(2, [Read, Written], [BufferDescriptor(BufferA + 0x20, 4, 4), BufferDescriptor(BufferB, 4, 16)]);
        Assert.Equal(1, HazardBarriers);
        if (wait)
        {
            _executor.NoteGuestSync();
        }

        var third = OtherProgram(Written, BufferDescriptor(BufferB + 0x1000, 4, 16));
        DispatchStage(3, third);
        DispatchStage(4, third);

        Assert.Equal(barriers, HazardBarriers);
    }

    // The emulator itself orders written images and the indirect arguments it reads before a dispatch's shaders run: the
    // barrier stays when both dispatches use an image and one of them writes it, when an earlier dispatch of the chain read
    // unguarded arguments, and when the dispatch reads its arguments from bytes written in the chain, also in front of a
    // dropped barrier.
    [Theory]
    [InlineData("image")]
    [InlineData("arguments")]
    [InlineData("argument-read")]
    [InlineData("argument-read-after-a-dropped-barrier")]
    public void ABarrierIsNotDroppedOverWhatTheEmulatorOrders(string earlier)
    {
        var a16 = BufferDescriptor(BufferA, 4, 16);
        var reader = Stage(Program(ShaderStageKind.Compute, buffers: [Read, Written]), buffers: [a16, BufferDescriptor(BufferB, 4, 16)]);
        switch (earlier)
        {
            case "image":
                DispatchStage(1, WithImage(Written, a16, written: true));
                DispatchStage(2, WithImage(Read, a16, written: false));
                break;
            case "arguments":
                DispatchIndirect(1, Stage(Program(ShaderStageKind.Compute, buffers: [Written]), buffers: [a16]), BufferB + 0x1000);
                DispatchStage(2, reader);
                break;
            case "argument-read":
                Dispatch(1, [Written], [a16]);
                DispatchIndirect(2, reader, BufferA + 0x10);
                break;
            default:
                Dispatch(1, [Written], [a16]);
                DispatchStage(2, reader);
                DispatchIndirect(3, Stage(Program(ShaderStageKind.Compute, buffers: [Read]), buffers: [BufferDescriptor(BufferB, 4, 16)]), BufferA + 0x10);
                break;
        }

        Assert.Equal(2, HazardBarriers);
    }

    private static ShaderStageResources WithImage(BufferResourceInfo access, uint[] descriptor, bool written) =>
        new(Program(ShaderStageKind.Compute, buffers: [access], images: [new ImageResourceInfo(ImageResourceClass.Sampled, written)]),
            new ResourceSnapshot { Buffers = [descriptor], Images = [[0x0012_3400, 0, 0, 0, 0, 0, 0, 0]] });

    [Fact]
    public void ImagesTheChainOnlyReadsDoNotKeepTheBarrier()
    {
        var a16 = BufferDescriptor(BufferA, 4, 16);
        DispatchStage(1, WithImage(Written, a16, written: false));
        DispatchStage(2, WithImage(Read, a16, written: false));

        Assert.Equal(1, HazardBarriers);
    }

    [Fact]
    public void AnImageWriteInFrontOfADroppedBarrierKeepsTheNextImageBarrier()
    {
        var a16 = BufferDescriptor(BufferA, 4, 16);
        DispatchStage(1, WithImage(Written, a16, written: true));
        Dispatch(2, [Read, Written], [a16, BufferDescriptor(BufferB, 4, 16)]);
        Assert.Equal(1, HazardBarriers);
        DispatchStage(3, WithImage(Read, BufferDescriptor(BufferB + 0x1000, 4, 16), written: false));

        Assert.Equal(2, HazardBarriers);
    }

    [Fact]
    public void GuardedArgumentsDoNotKeepTheBarrier()
    {
        _host.GuardsIndirectArguments = true;
        var a16 = BufferDescriptor(BufferA, 4, 16);
        DispatchIndirect(1, Stage(Program(ShaderStageKind.Compute, buffers: [Written]), buffers: [a16]), BufferB + 0x1000);
        Dispatch(2, [Read, Written], [a16, BufferDescriptor(BufferB, 4, 16)]);

        Assert.Equal(1, HazardBarriers);
    }

    [Theory]
    [InlineData(0x40, true)]
    [InlineData(0x3C, false)]
    [InlineData(0x10, false)]
    public void AGuardPassHoldsArgumentsNoLaterDispatchWrote(uint offset, bool held)
    {
        var chain = new DispatchChain();
        Assert.False(chain.HoldsGuardedArguments(BufferA + offset, 12));
        chain.NoteGuardPass();
        Assert.True(chain.HoldsGuardedArguments(BufferA + offset, 12));
        var stage = Stage(Program(ShaderStageKind.Compute, buffers: [Written]), buffers: [BufferDescriptor(BufferA, 4, 16)]);
        chain.NeedsHazardBarrier(new ResolvedDispatch { HasStorageWrites = true }, in stage, promotions: 0);
        chain.Commit(deferred: false, promotions: 0);

        Assert.Equal(held, chain.HoldsGuardedArguments(BufferA + offset, 12));
    }

    // A write of unknown extent may reach anything, indirect arguments included.
    [Fact]
    public void AnUnplannedWriteKeepsTheBarrier()
    {
        Dispatch(1, [Written], [BufferDescriptor(BufferA, 4, 16)]);
        DispatchStage(2, new(new ShaderProgramInfo { Stage = ShaderStageKind.Compute, Buffers = [Written], UsesDeviceAddresses = true },
            new ResourceSnapshot { Buffers = [BufferDescriptor(BufferB, 4, 16)], DeviceAddressRanges = [new(1, 0, 0, false, true)] }));

        Assert.Equal(2, HazardBarriers);
    }

    [Fact]
    public void SameProgramAtomicsOverOneSpanShareTheChain()
    {
        DispatchChain.SameProgramWrites = true;
        Dispatch(1, [Atomic], [BufferDescriptor(BufferA, 4, 16)]);
        Dispatch(2, [Atomic], [BufferDescriptor(BufferA, 4, 16)]);

        Assert.Equal(1, HazardBarriers);
    }

    [Fact]
    public void APromotionBetweenSameProgramWritersStartsANewChain()
    {
        DispatchChain.SameProgramWrites = true;
        Dispatch(1, [Written], [BufferDescriptor(BufferA, 4, 16)]);
        _host.Promotions++;
        Dispatch(2, [Written], [BufferDescriptor(BufferA, 4, 16)]);

        Assert.Equal(2, HazardBarriers);
    }

    [Fact]
    public void ALongSameProgramRunOverOneSpanKeepsOneBarrierAndShortLists()
    {
        DispatchChain.SameProgramWrites = true;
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
        Assert.True(chain.SpanCount <= 2, $"spans {chain.SpanCount}");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RuntimeCalleeAccessesKeepTheBarrierOnEitherSideOfTheChain(bool calleeFirst)
    {
        var caller = new ShaderProgramInfo
        {
            Stage = ShaderStageKind.Compute,
            Buffers = [Written],
            UsesDeviceAddresses = true,
            CallRecordCallees = [new CallRecordCallee([], [], 16)],
        };
        var hidden = new ShaderStageResources(caller, new ResourceSnapshot
        {
            Buffers = [BufferDescriptor(BufferB, 4, 16)],
            // A nonempty ordinary range list must not hide the missing callee accesses.
            DeviceAddressRanges = [new(1, BufferB, 64, true, true)],
        })
        {
            CallRecords = [(0x1000, BufferA)],
        };
        DispatchWithHiddenAccesses(hidden, calleeFirst);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BindlessImageAccessesKeepTheBarrierOnEitherSideOfTheChain(bool heapFirst)
    {
        // The heap may read an image written by a previous dispatch, or write an image
        // the next dispatch reads. Neither image is in the caller's explicit image list.
        var caller = new ShaderProgramInfo
        {
            Stage = ShaderStageKind.Compute,
            Buffers = [Written],
            Bindings = new BindingLayout { UsesBindlessHeap = true },
        };
        DispatchWithHiddenAccesses(Stage(caller, [BufferDescriptor(BufferB, 4, 16)]), heapFirst);
    }

    private void DispatchWithHiddenAccesses(ShaderStageResources hidden, bool hiddenFirst)
    {
        var ordinary = Stage(Program(ShaderStageKind.Compute, buffers: [Written]), [BufferDescriptor(BufferA, 4, 16)]);
        _pipelines.Compute = ComputeProgram(hiddenFirst ? hidden : ordinary);
        _executor.Dispatch(1, Banks(), 1, 1, 1, 0x41);
        _pipelines.Compute = ComputeProgram(hiddenFirst ? ordinary : hidden);
        _executor.Dispatch(2, Banks(), 1, 1, 1, 0x41);

        Assert.Equal(2, HazardBarriers);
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
