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
    // rely on their order: whatever their shaders share, the second barrier is dropped.
    [Theory]
    [InlineData("write-write-same-program")]
    [InlineData("write-write-two-programs")]
    [InlineData("read-after-write")]
    [InlineData("write-after-read")]
    [InlineData("read-after-atomic")]
    [InlineData("buffer-with-no-records")]
    [InlineData("image-read-after-write")]
    public void AccessesTheGuestLeftUnorderedShareTheChain(string overlap)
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
            case "read-after-atomic":
                Dispatch(1, [Atomic], [a16]);
                Dispatch(2, [Read], [BufferDescriptor(BufferA + 0x20, 4, 4)]);
                break;
            case "image-read-after-write":
                DispatchStage(1, WithImage(Written, a16, written: true));
                DispatchStage(2, WithImage(Read, a16, written: false));
                break;
            default:
                // Same bytes as the chain write, but no records: the dispatch reaches none of them.
                Dispatch(1, [Written], [a16]);
                Dispatch(2, [Read, Written], [BufferDescriptor(BufferA, 4, 0), BufferDescriptor(BufferB, 4, 16)]);
                break;
        }

        Assert.Equal(1, HazardBarriers);
    }

    // Counters are cleared by a dispatch in front, without a wait: the counts need the clear done. That holds behind another dispatch, too, and for
    // a program with images in the heap or with callees. Counts over counts share the chain, and so does what only stores, or reads, at an unknown place.
    [Theory]
    [InlineData("the clear", 2)]
    [InlineData("other memory", 1)]
    [InlineData("the clear, behind another dispatch", 2)]
    [InlineData("the clear, with the heap", 2)]
    [InlineData("the clear, with callees", 2)]
    [InlineData("a clear anywhere", 2)]
    [InlineData("a clear anywhere, behind another dispatch", 2)]
    [InlineData("a clear by a callee", 2)]
    [InlineData("reads by a callee", 1)]
    [InlineData("the clear, from anywhere", 2)]
    [InlineData("the clear, from anywhere, behind another dispatch", 2)]
    [InlineData("stores from anywhere", 1)]
    [InlineData("counts", 1)]
    public void CountsOverAClearKeepTheirBarrier(string over, int barriers)
    {
        var (counters, other) = (BufferDescriptor(BufferA, 4, 16), BufferDescriptor(BufferB + 0x1000, 4, 16));
        if (over.StartsWith("a clear anywhere"))
            DispatchStage(1, new(new ShaderProgramInfo { Stage = ShaderStageKind.Compute, Buffers = [Written], UsesDeviceAddresses = true, WritesDeviceAddresses = true },
                new ResourceSnapshot { Buffers = [other] }));
        else if (over.EndsWith("by a callee"))
            DispatchStage(1, Stage(new ShaderProgramInfo
            {
                Stage = ShaderStageKind.Compute, Buffers = [Written], CallRecordCallees = [new([], [new(0, Written: over.StartsWith("a clear"))], 16)],
            }, [other]));
        else Dispatch(1, [over == "counts" ? Atomic : Written, Written], [counters, other]);
        if (over == "counts" || over.EndsWith("behind another dispatch")) DispatchStage(2, OtherProgram(Written, other));
        var anywhere = over.Contains("from anywhere");
        var counts = new ShaderProgramInfo
        {
            Stage = ShaderStageKind.Compute, Buffers = [anywhere ? Written : Atomic], Bindings = over.EndsWith("heap") ? new BindingLayout { UsesBindlessHeap = true } : null,
            UsesDeviceAddresses = anywhere, WritesDeviceAddresses = anywhere, CountsThroughDeviceAddresses = over.StartsWith("the clear, from anywhere"),
        };
        DispatchStage(3, Stage(counts, [over == "other memory" || anywhere ? BufferDescriptor(BufferB, 4, 16) : counters]) with
        {
            CallRecordRanges = over.EndsWith("callees") ? [new(1, BufferB, 64, true, true)] : null,
        });

        Assert.Equal(barriers, HazardBarriers);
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

    // Global data share and indirect arguments need ordering even without a guest wait.
    [Theory]
    [InlineData("shared-memory")]
    [InlineData("arguments")]
    [InlineData("argument-read")]
    [InlineData("argument-read-after-a-dropped-barrier")]
    public void ABarrierIsNotDroppedOverWhatTheEmulatorOrders(string earlier)
    {
        var a16 = BufferDescriptor(BufferA, 4, 16);
        var reader = Stage(Program(ShaderStageKind.Compute, buffers: [Read, Written]), buffers: [a16, BufferDescriptor(BufferB, 4, 16)]);
        switch (earlier)
        {
            case "shared-memory":
                Dispatch(1, [Written], [a16]);
                var layout = new BindingLayout { UsesBindlessHeap = true, Descriptors = [new(DescriptorBindingKind.GlobalDataShare, [])] };
                DispatchStage(2, Stage(Program(ShaderStageKind.Compute, [Written], bindings: layout), [a16]));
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
    public void AnImageWriteInFrontOfADroppedBarrierIsOrderedByTheNextGuestWait()
    {
        var a16 = BufferDescriptor(BufferA, 4, 16);
        DispatchStage(1, WithImage(Written, a16, written: true));
        Dispatch(2, [Read, Written], [a16, BufferDescriptor(BufferB, 4, 16)]);
        Assert.Equal(1, HazardBarriers);
        _executor.NoteGuestSync();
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

    // Two slices of a buffer, each dispatch writes its own. The V# bounds the index alone, but only a store that passes its record leaves its slice.
    [Theory]
    [InlineData(4, 1)]
    [InlineData(8, 2)]
    public void NeighbouringSlicesOfABufferNeedNoBarrierUnlessAStorePassesItsRecord(uint extent, int barriers)
    {
        for (var slice = 0UL; slice < 2; slice++)
        {
            var words = BufferDescriptor(BufferA + 64 * slice, 4, 16);
            words[3] |= 1u << 28;
            DispatchStage(slice + 1, Stage(new ShaderProgramInfo
            {
                Stage = ShaderStageKind.Compute, Hash = 0x51_1CE5, Buffers = [Written],
                Resources = new SpecializedResourceInfo { Info = new ShaderResourceInfo { Buffers = [new BufferResource { Written = true, RecordExtent = extent }] } },
            }, buffers: [words]));
            _executor.NoteGuestSync();
        }

        Assert.Equal(barriers, HazardBarriers);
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
        // The barrier in front of the pass orders the first dispatch behind it as well.
        Assert.False(chain.NeedsHazardBarrier(new ResolvedDispatch { HasStorageWrites = true }, in stage, promotions: 0));
        chain.Commit(deferred: false, promotions: 0);

        Assert.Equal(held, chain.HoldsGuardedArguments(BufferA + offset, 12));
    }

    // A range names only the stores through that address. Those through a descriptor the program finds at run time have none.
    internal static void StoreAnywhereBehindAGuardPass(DispatchChain chain, params DeviceAddressRange[] ranges)
    {
        chain.NoteGuardPass();
        var stage = new ShaderStageResources(new ShaderProgramInfo { Stage = ShaderStageKind.Compute, UsesDeviceAddresses = true, WritesDeviceAddresses = true },
            new ResourceSnapshot { DeviceAddressRanges = ranges });
        chain.NeedsHazardBarrier(new ResolvedDispatch { HasStorageWrites = true }, in stage, promotions: 0);
        chain.Commit(deferred: false, promotions: 0);
    }

    [Theory]
    [InlineData(0, false, true)]
    [InlineData(1, false, false)]
    [InlineData(0, true, true)]
    [InlineData(1, true, false)]
    public void AStoreAnywhereReachesCountsBehindAGuestWait(long waits, bool besideARange, bool held)
    {
        var chain = new DispatchChain();
        StoreAnywhereBehindAGuardPass(chain, besideARange ? [new(0, BufferB, 4, Planned: true, Written: true)] : []);
        chain.NoteGuestSyncs(waits);

        Assert.Equal(held, chain.HoldsGuardedArguments(BufferA, 12));
        Assert.Equal(held && !besideARange, chain.HoldsGuardedArguments(BufferB, 12));
    }

    // The program names a buffer it writes and a range it reads. What it stores through other addresses can be what the next dispatch reads.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AStoreAnywhereBesideARangeKeepsTheBarrierOfAGuestWaitOnly(bool wait)
    {
        DispatchStage(1, new(new ShaderProgramInfo { Stage = ShaderStageKind.Compute, Buffers = [Written], UsesDeviceAddresses = true, WritesDeviceAddresses = true },
            new ResourceSnapshot { Buffers = [BufferDescriptor(BufferB, 4, 16)], DeviceAddressRanges = [new(0, BufferB + 0x1000, 4, Planned: true, Written: false)] }));
        if (wait) _executor.NoteGuestSync();
        Dispatch(2, [Read], [BufferDescriptor(BufferA, 4, 16)]);

        Assert.Equal(wait ? 2 : 1, HazardBarriers);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnUnplannedWriteKeepsTheBarrierOfAGuestWaitOnly(bool wait)
    {
        Dispatch(1, [Written], [BufferDescriptor(BufferA, 4, 16)]);
        if (wait) _executor.NoteGuestSync();
        DispatchStage(2, new(new ShaderProgramInfo { Stage = ShaderStageKind.Compute, Buffers = [Written], UsesDeviceAddresses = true },
            new ResourceSnapshot { Buffers = [BufferDescriptor(BufferB, 4, 16)], DeviceAddressRanges = [new(1, 0, 0, false, true)] }));

        Assert.Equal(wait ? 2 : 1, HazardBarriers);
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 2)]
    public void SameProgramAtomicsShareTheChainUntilAGuestWait(bool wait, int barriers)
    {
        DispatchChain.SameProgramWrites = true;
        Dispatch(1, [Atomic], [BufferDescriptor(BufferA, 4, 16)]);
        if (wait) _executor.NoteGuestSync();
        Dispatch(2, [Atomic], [BufferDescriptor(BufferA, 4, 16)]);

        Assert.Equal(barriers, HazardBarriers);
    }

    // A cull that appends to its lists through addresses, once per batch: each dispatch counts and stores.
    [Theory]
    [InlineData(false, false, 1)]
    [InlineData(true, false, 2)]
    [InlineData(false, true, 2)]
    public void AProgramThatCountsAndStoresAnywhereIsNotOrderedAgainstItself(bool otherStoreBetween, bool wait, int barriers)
    {
        DispatchChain.SameProgramWrites = true;
        var append = Stage(new ShaderProgramInfo
        {
            Hash = 0x77, Stage = ShaderStageKind.Compute, Buffers = [Read], UsesDeviceAddresses = true, WritesDeviceAddresses = true, CountsThroughDeviceAddresses = true,
        }, [BufferDescriptor(BufferB, 4, 16)]);
        DispatchStage(1, append);
        DispatchStage(2, append);
        if (otherStoreBetween) DispatchStage(3, OtherProgram(Written, BufferDescriptor(BufferA, 4, 16)));
        if (wait) _executor.NoteGuestSync();
        DispatchStage(4, append);
        DispatchStage(5, append);

        Assert.Equal(barriers, HazardBarriers);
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
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void RuntimeCalleeAccessesKeepTheBarrierOfAGuestWaitOnly(bool calleeFirst, bool wait)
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
        DispatchWithHiddenAccesses(hidden, calleeFirst, wait);
    }

    // The heap holds sampled images only: such a program reads images nobody can name, writes none of them, and its buffers
    // are in the snapshot like any other program's. Behind a guest wait it takes a barrier for an image the other dispatch
    // writes, which may be in the heap, and for shared buffers.
    [Theory]
    [InlineData("nothing", false, 1)]
    [InlineData("nothing", true, 1)]
    [InlineData("an image", false, 2)]
    [InlineData("an image", true, 2)]
    [InlineData("a buffer", false, 2)]
    [InlineData("a buffer", true, 2)]
    public void AHeapReaderBehindAGuestWaitIsOrderedAgainstWhatItMayShare(string shared, bool heapFirst, int barriers)
    {
        var heap = Stage(new ShaderProgramInfo
        {
            Stage = ShaderStageKind.Compute, Buffers = [Written], Bindings = new BindingLayout { UsesBindlessHeap = true },
        }, [BufferDescriptor(shared == "a buffer" ? BufferA : BufferB, 4, 16)]);
        var a16 = BufferDescriptor(BufferA, 4, 16);
        var other = shared == "an image" ? WithImage(Written, a16, written: true) : Stage(Program(ShaderStageKind.Compute, buffers: [Written]), [a16]);
        DispatchStage(1, heapFirst ? heap : other);
        _executor.NoteGuestSync();
        DispatchStage(2, heapFirst ? other : heap);

        Assert.Equal(barriers, HazardBarriers);
    }

    // Only the bounded case proves that the reader cannot also read A through a raw descriptor.
    [Theory]
    [InlineData(true, true, false, 2)]
    [InlineData(false, true, false, 2)]
    [InlineData(true, false, false, 1)]
    [InlineData(false, false, false, 1)]
    [InlineData(true, true, true, 1)]
    [InlineData(false, true, true, 1)]
    public void APlannedRangeOnlyProvesDisjointReadsWhenBounded(bool readerFirst, bool wait, bool bounded, int barriers)
    {
        var reader = new ShaderStageResources(new ShaderProgramInfo
        {
            Stage = ShaderStageKind.Compute, Buffers = [Written], UsesDeviceAddresses = true, DeviceAddressReadsBounded = bounded,
        }, new ResourceSnapshot
        {
            Buffers = [BufferDescriptor(BufferB, 4, 16)],
            DeviceAddressRanges = [new(0, BufferB + 0x1000, 4, Planned: true, Written: false)],
        });
        var writer = Stage(Program(ShaderStageKind.Compute, buffers: [Written]), [BufferDescriptor(BufferA, 4, 16)]);
        DispatchStage(1, readerFirst ? reader : writer);
        if (wait) _executor.NoteGuestSync();
        DispatchStage(2, readerFirst ? writer : reader);

        Assert.Equal(barriers, HazardBarriers);
    }

    private void DispatchWithHiddenAccesses(ShaderStageResources hidden, bool hiddenFirst, bool wait)
    {
        var ordinary = Stage(Program(ShaderStageKind.Compute, buffers: [Written]), [BufferDescriptor(BufferA, 4, 16)]);
        DispatchStage(1, hiddenFirst ? hidden : ordinary);
        if (wait) _executor.NoteGuestSync();
        DispatchStage(2, hiddenFirst ? ordinary : hidden);

        Assert.Equal(wait ? 2 : 1, HazardBarriers);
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

    [Theory]
    [InlineData(true, false, BufferA, 1)]
    [InlineData(true, false, BufferB, 1)]
    [InlineData(true, true, BufferB, 2)]
    [InlineData(true, true, BufferA, 2)]
    [InlineData(false, true, BufferA, 2)]
    public void ANewChainOrdersTheFirstWriterAfterAWait(bool promote, bool wait, ulong second, int barriers)
    {
        DispatchChain.SameProgramWrites = true;
        Dispatch(1, [Written], [BufferDescriptor(BufferA, 4, 16)]);
        if (promote) _host.Promotions++;
        if (wait) _executor.NoteGuestSync();
        Dispatch(2, [Written], [BufferDescriptor(second, 4, 16)]);
        Assert.Equal(barriers, HazardBarriers);

        if (!wait) _executor.NoteGuestSync();
        Dispatch(3, [Written], [BufferDescriptor(BufferB + 0x1000, 4, 16)]);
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
