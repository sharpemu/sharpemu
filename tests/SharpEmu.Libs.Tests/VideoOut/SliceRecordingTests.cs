// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using SharpEmu.GnmMode.Shaders;
using SharpEmu.HLE.Diagnostics;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Agc;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Buffers;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Vulkan;
using SharpEmu.Libs.VideoOut;
using SharpEmu.ShaderCompiler.Resources;
using Silk.NET.Vulkan;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Scheduling.SchedulingTestSupport;

namespace SharpEmu.Libs.Tests.VideoOut;

[Collection(SchedulingStateCollection.Name)]
public sealed class SliceRecordingTests : IClassFixture<HeadlessVulkanFixture>
{
    private readonly HeadlessVulkan? _vulkan;

    public SliceRecordingTests(HeadlessVulkanFixture fixture) => _vulkan = fixture.Vulkan;

    [Fact]
    public void InlineItemsLeaveRoomForTheJoin()
    {
        Assert.Equal(-1, VulkanVideoPresenter.InlineShare(3, 1, 1, 1, 1));
        Assert.Equal(12, VulkanVideoPresenter.InlineShare(32, 8, 1, 1, 1));
        // Neither the recording in front of the share nor the one behind it may be too short.
        Assert.Equal(-1, VulkanVideoPresenter.InlineShare(32, 7, 1, 1, 1));
        Assert.Equal(-1, VulkanVideoPresenter.InlineShare(12, 8, 10, 10, 1));
    }

    [Fact]
    public void AClaimedDrawReturnsOnlyAfterBothConsumersReleaseIt()
    {
        var draw = new AgcExports.DeferredDraw();
        draw.Offer();
        Assert.True(draw.TryClaim());
        Assert.False(draw.CanRecycle());
        Assert.Equal(AgcExports.DeferredDraw.QueueAction.Recycle, draw.Dequeue());
        draw.Reset();
        draw.Offer();
        Assert.True(draw.TryClaim());
        Assert.Equal(AgcExports.DeferredDraw.QueueAction.Skip, draw.Dequeue());
        Assert.False(draw.TryRelease());
        Assert.True(draw.CanRecycle());
        draw.Reset();
        draw.Offer();
        Assert.True(draw.TryClaim());
        Assert.True(draw.TryRelease());
        Assert.Equal(AgcExports.DeferredDraw.QueueAction.Resolve, draw.Dequeue());
        Assert.False(draw.TryClaim());
    }

    [Fact]
    public unsafe void StoppingWorkersKeepsSliceUploadsUntilTheirSubmissionCompletes()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan);
        presenter.Run(() =>
        {
            var scheduler = presenter.Harness.Scheduler;
            var pool = new SliceArenaPool(_vulkan.DeviceInfo, scheduler);
            presenter.SetField("_arenaPool", pool);
            // Oversized chunks are destroyed on return, making both ends of their lifetime observable.
            var chunk = pool.Rent(SliceArenaPool.ChunkBytes + 1);
            var slice = Activator.CreateInstance(SliceType, nonPublic: true)!;
            SliceType.GetField("Chunks")!.SetValue(slice, new List<SliceArenaChunk> { chunk });
            SliceType.GetField("Submitted")!.SetValue(slice, true);
            ((ManualResetEventSlim)SliceType.GetField("Done")!.GetValue(slice)!).Set();
            presenter.InvokeMethod("FinishSlice", slice);

            var gate = _vulkan.CreateTimelineSemaphore();
            var wait = new SubmitBundle();
            wait.AddWait(gate);
            var tick = scheduler.Flush(wait);
            ulong handleWhilePending;
            try
            {
                presenter.InvokeMethod("StopRenderWorkers");
                Assert.False(scheduler.IsTickComplete(tick));
                handleWhilePending = chunk.Buffer.Handle.Handle;
            }
            finally
            {
                var signal = new SemaphoreSignalInfo { SType = StructureType.SemaphoreSignalInfo, Semaphore = new(gate), Value = 1 };
                Assert.Equal(Result.Success, _vulkan.Vk.SignalSemaphore(_vulkan.Device, &signal));
                scheduler.Wait(tick);
                _vulkan.DestroySemaphore(gate);
            }

            var retirementError = Record.Exception(scheduler.RunCompletedOperations);
            Assert.NotEqual(0UL, handleWhilePending);
            Assert.Null(retirementError);
            Assert.Equal(0UL, chunk.Buffer.Handle.Handle);
        });
    }

    [Fact]
    public void SliceSurplusRetainsRentedChunksAndRecentBursts()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new ImageTestHarness(_vulkan);
        harness.Run(() =>
        {
            using var pool = new SliceArenaPool(harness.Device, harness.Scheduler);
            var held = pool.Rent(1);
            held.Buffer.Mapped[0] = 19;
            var spare = Enumerable.Range(0, 16).Select(_ => pool.Rent(1)).ToArray();
            foreach (var chunk in spare) pool.Return(chunk);
            var now = Environment.TickCount64 + 6000;
            pool.TrimSurplus(now);
            Assert.Equal(17, pool.ChunkCount);
            pool.TrimSurplus(now + 5000);
            Assert.Equal(9, pool.ChunkCount);
            Assert.Equal(19, held.Buffer.Mapped[0]);
            pool.Return(held);
        });
    }

    [Fact]
    public void LowMemoryReleasesOnlyCompletedSpareChunks()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new ImageTestHarness(_vulkan);
        harness.Run(() =>
        {
            var available = 4L << 30;
            using var pool = new SliceArenaPool(harness.Device, harness.Scheduler, () => new(-1, available, 16L << 30));
            var held = pool.Rent(1);
            var spares = Enumerable.Range(0, 12).Select(_ => pool.Rent(1)).ToArray();
            foreach (var spare in spares) pool.Return(spare);
            var now = Environment.TickCount64 + 6000;
            pool.TrimUnderPressure(now);
            Assert.Equal(13, pool.ChunkCount);
            available = 1L << 30;
            pool.TrimUnderPressure(now + 1000);
            pool.TrimUnderPressure(now + 1500);

            Assert.Equal(11, pool.ChunkCount);
            pool.TrimUnderPressure(now + 2000);
            pool.TrimUnderPressure(now + 3000);
            Assert.Equal(9, pool.ChunkCount);
            held.Buffer.Mapped[0] = 123;
            Assert.Equal(123, held.Buffer.Mapped[0]);
            pool.Return(held);
        });
    }

    [Fact]
    public void UnresolvedDrawsReachTheJoinerInOrderWithoutAllocatingRecordingBuffers()
    {
        var presenter = RuntimeHelpers.GetUninitializedObject(PresenterUnderTest.PresenterType);
        var translation = (AgcExports.CommandStreamTranslation)RuntimeHelpers.GetUninitializedObject(typeof(AgcExports.CommandStreamTranslation));
        PresenterUnderTest.PresenterType.GetField("_translation", PresenterUnderTest.InstanceMembers)!.SetValue(presenter, translation);
        var host = RuntimeHelpers.GetUninitializedObject(PresenterUnderTest.RecordingHostType);
        SetHostField(host, "_presenter", presenter);
        SetHostField(host, "_bufferCache", PresenterProbeHost.BareCache());
        SetHostField(host, "_failedSliceLookups", new List<(ulong, long)>());
        SetHostField(host, "_arena", new SliceArena(null!, 1));
        SetHostField(host, "_sliceDescriptors", new SharpEmu.Libs.Gpu.Pipelines.SliceDescriptorHeap(null!, null!));
        var slice = Activator.CreateInstance(SliceType, nonPublic: true)!;
        var items = (IList)SliceType.GetField("Items")!.GetValue(slice)!;
        var itemType = items.GetType().GetGenericArguments()[0];
        for (var index = 0; index < 32; index++)
        {
            var work = new AgcExports.DeferredDraw { SerialReason = "pending write read" };
            work.Done.Set();
            var item = Activator.CreateInstance(itemType, nonPublic: true)!;
            itemType.GetField("Work")!.SetValue(item, work);
            items.Add(item);
        }

        PresenterUnderTest.RecordingHostType.GetMethod("RecordSlice", PresenterUnderTest.InstanceMembers)!.Invoke(host, [slice]);

        var segments = SliceType.GetField("Segments")!.GetValue(slice)!;
        var dequeue = segments.GetType().GetMethod("TryDequeue")!;
        for (var index = 0; index < items.Count; index++)
        {
            object?[] result = [null];
            Assert.True((bool)dequeue.Invoke(segments, result)!);
            var segment = result[0]!;
            Assert.Equal(index, SegmentType.GetField("First")!.GetValue(segment));
            Assert.Equal(0, SegmentType.GetField("Count")!.GetValue(segment));
            Assert.Equal("unresolved draw", SegmentType.GetField("SerialReason")!.GetValue(segment));
            Assert.Null(SegmentType.GetField("Buffer")!.GetValue(segment));
            Assert.False((bool)PresenterUnderTest.PresenterType.GetMethod("JoinSegment", PresenterUnderTest.InstanceMembers)!.Invoke(presenter, [slice, segment])!);
        }

        Assert.Equal(items.Count, SliceType.GetField("Resume")!.GetValue(slice));
        Assert.Null(PresenterUnderTest.RecordingHostType.GetField("_workerBuffer", PresenterUnderTest.InstanceMembers)!.GetValue(host));
        Assert.Empty((IEnumerable)SliceType.GetField("Chunks")!.GetValue(slice)!);
        Assert.Empty((IEnumerable)segments);
    }

    [Fact]
    public void HeapReadingDrawsReachTheJoinerInOrderWithoutRecordingOnAWorker()
    {
        var presenter = RuntimeHelpers.GetUninitializedObject(PresenterUnderTest.PresenterType);
        var translation = (AgcExports.CommandStreamTranslation)RuntimeHelpers.GetUninitializedObject(typeof(AgcExports.CommandStreamTranslation));
        PresenterUnderTest.PresenterType.GetField("_translation", PresenterUnderTest.InstanceMembers)!.SetValue(presenter, translation);
        var host = RuntimeHelpers.GetUninitializedObject(PresenterUnderTest.RecordingHostType);
        SetHostField(host, "_presenter", presenter);
        SetHostField(host, "_bufferCache", PresenterProbeHost.BareCache());
        SetHostField(host, "_failedSliceLookups", new List<(ulong, long)>());
        SetHostField(host, "_arena", new SliceArena(null!, 1));
        SetHostField(host, "_sliceDescriptors", new SharpEmu.Libs.Gpu.Pipelines.SliceDescriptorHeap(null!, null!));
        var resolvedWork = typeof(AgcExports.CommandStreamTranslation).GetNestedType("ResolvedDrawWork", BindingFlags.NonPublic)!;
        var heap = new ShaderProgramInfo { Bindings = new BindingLayout { UsesBindlessHeap = true } };
        var plain = new ShaderProgramInfo { Bindings = new BindingLayout() };
        AgcExports.DeferredWork Draw(ShaderProgramInfo vertex, ShaderProgramInfo pixel, bool pixelActive = true,
            ResolvedDrawKind kind = ResolvedDrawKind.Draw, ShaderProgramInfo? hull = null)
        {
            var record = new ResolvedDraw { Kind = kind };
            record.State.PixelActive = pixelActive;
            record.State.Programs = new GraphicsPrograms(
                new VertexInputInfo { Stage = new ShaderStageResources(vertex, new ResourceSnapshot()) },
                new PixelInputInfo { Stage = new ShaderStageResources(pixel, new ResourceSnapshot()) })
            {
                Tessellation = hull is null ? null : new(default, default, new ComputeProgram { Input = new() { Stage = new(hull, new ResourceSnapshot()) } }),
            };
            return (AgcExports.DeferredWork)Activator.CreateInstance(resolvedWork, record)!;
        }

        // Only a draw that binds a heap-reading stage is refused; an inactive pixel stage or a non-draw binds nothing.
        Assert.True(AgcExports.CommandStreamTranslation.ReadsBindlessHeap(Draw(heap, plain)));
        Assert.True(AgcExports.CommandStreamTranslation.ReadsBindlessHeap(Draw(plain, heap)));
        Assert.False(AgcExports.CommandStreamTranslation.ReadsBindlessHeap(Draw(plain, plain)));
        Assert.False(AgcExports.CommandStreamTranslation.ReadsBindlessHeap(Draw(plain, heap, pixelActive: false)));
        Assert.False(AgcExports.CommandStreamTranslation.ReadsBindlessHeap(Draw(heap, heap, kind: ResolvedDrawKind.Skipped)));
        Assert.True(AgcExports.CommandStreamTranslation.ReadsBindlessHeap(Draw(heap, plain, kind: ResolvedDrawKind.Tessellation, hull: plain)));
        Assert.True(AgcExports.CommandStreamTranslation.ReadsBindlessHeap(Draw(plain, plain, kind: ResolvedDrawKind.Tessellation, hull: heap)));
        Assert.False(AgcExports.CommandStreamTranslation.ReadsBindlessHeap(Draw(plain, plain, kind: ResolvedDrawKind.Tessellation, hull: plain)));

        var slice = Activator.CreateInstance(SliceType, nonPublic: true)!;
        var items = (IList)SliceType.GetField("Items")!.GetValue(slice)!;
        var itemType = items.GetType().GetGenericArguments()[0];
        for (var index = 0; index < 8; index++)
        {
            var item = Activator.CreateInstance(itemType, nonPublic: true)!;
            itemType.GetField("Work")!.SetValue(item, Draw(index % 2 == 0 ? heap : plain, index % 2 == 0 ? plain : heap));
            items.Add(item);
        }

        PresenterUnderTest.RecordingHostType.GetMethod("RecordSlice", PresenterUnderTest.InstanceMembers)!.Invoke(host, [slice]);

        var segments = SliceType.GetField("Segments")!.GetValue(slice)!;
        var dequeue = segments.GetType().GetMethod("TryDequeue")!;
        for (var index = 0; index < items.Count; index++)
        {
            object?[] result = [null];
            Assert.True((bool)dequeue.Invoke(segments, result)!);
            var segment = result[0]!;
            Assert.Equal(index, SegmentType.GetField("First")!.GetValue(segment));
            Assert.Equal(0, SegmentType.GetField("Count")!.GetValue(segment));
            Assert.Equal("bindless heap", SegmentType.GetField("SerialReason")!.GetValue(segment));
            Assert.Null(SegmentType.GetField("Buffer")!.GetValue(segment));
            Assert.False((bool)PresenterUnderTest.PresenterType.GetMethod("JoinSegment", PresenterUnderTest.InstanceMembers)!.Invoke(presenter, [slice, segment])!);
        }

        Assert.Equal(items.Count, SliceType.GetField("Resume")!.GetValue(slice));
        Assert.Null(PresenterUnderTest.RecordingHostType.GetField("_workerBuffer", PresenterUnderTest.InstanceMembers)!.GetValue(host));
        Assert.Empty((IEnumerable)SliceType.GetField("Chunks")!.GetValue(slice)!);
        Assert.Empty((IEnumerable)segments);
    }

    [Fact]
    public void DeferredReadinessPropagatesWorkerFailures()
    {
        var translation = (AgcExports.CommandStreamTranslation)RuntimeHelpers.GetUninitializedObject(typeof(AgcExports.CommandStreamTranslation));
        var failure = new InvalidOperationException("worker failed");
        var work = new AgcExports.DeferredDraw { Failure = failure };
        work.Done.Set();

        Assert.Same(failure, Assert.Throws<InvalidOperationException>(() => translation.CanRecordDeferred(work)).InnerException);
    }

    [Fact]
    public void GnmImagePreparationRefusesARecordingWorkerBeforeTouchingGpuStateWhileATextureAwaitsItsDetile()
    {
        const ulong Source = 0x1_0000_0000, Scratch = 0x1_0000_8000;
        var host = RuntimeHelpers.GetUninitializedObject(PresenterUnderTest.RecordingHostType);
        SetHostField(host, "_worker", true);
        var frontend = new GcnShaderFrontend(new FakeCpuMemory(Source, 0x10000), _ => Scratch);
        uint[] words = [(uint)(Source >> 8), (4u << 20) | (7u << 26), 7u | (7u << 14),
            (9u << 28) | (13u << 20) | 0xFAC, 7u << 13, 0, 0, 0];
        var reserved = frontend.NormalizeImageForResolution(words, ShaderStage.Pixel, 123, "test-reserve", true);
        Assert.False(frontend.IsTexturePrepared(reserved, ordered: false, out var source, out var sourceBytes));
        Assert.Equal(Source, source);
        Assert.NotEqual(0UL, sourceBytes);
        Assert.True(frontend.IsTexturePrepared(new uint[8], ordered: false, out _, out var nullBytes));
        Assert.Equal(0UL, nullBytes);
        var program = new ShaderProgramInfo
        {
            Frontend = frontend,
            Resources = new SpecializedResourceInfo(),
            Bindings = new BindingLayout(),
        };
        var stage = new ShaderStageResources(program, new ResourceSnapshot { Images = [reserved] });

        var exception = Assert.Throws<SerialRequiredException>(() => ((IRenderHost)host).PrepareBindings(stage));

        Assert.Equal("frontend image preparation", exception.Message);
        Assert.True(exception.Resumable);
    }

    [Fact]
    public void SliceHazards_AHeapReadWaitsForWhatTheSliceWroteToImagesOfTheHeap()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new ImageTestHarness(_vulkan);
        var (held, other, target, later) = (harness.CreateImage(CachedImageTests.Color2D(16, 16)), harness.CreateImage(CachedImageTests.Color2D(16, 16)),
            harness.CreateImage(CachedImageTests.Color2D(16, 16)), harness.CreateImage(CachedImageTests.Color2D(16, 16)));
        held.HeapChanged = target.HeapChanged = later.HeapChanged = static _ => { };
        var hazards = new SliceHazards();
        List<ImageMemoryBarrier2> Write(CachedImage image) => hazards.Transition(image, AccessFlags.ShaderWriteBit, PipelineStageFlags.ComputeShaderBit, out _);
        Write(held);
        Write(other);
        Write(target);

        var barrier = Assert.Single(hazards.TransitionForHeapRead(image => image == target, out var stages));
        Assert.Equal((held.Backing.Handle.Handle, PipelineStageFlags.ComputeShaderBit), (barrier.Image.Handle, stages));
        Assert.Equal([other], hazards.OutsideHeap);
        Assert.Empty(hazards.TransitionForHeapRead(image => image == target, out _));

        hazards.AfterHeapRead = true;
        Assert.Single(Write(later));
        Assert.Single(Write(held));
        other.KeptAlias = later;
        Assert.Throws<SerialRequiredException>(() => hazards.TransitionForHeapRead(static _ => false, out _));
        held.HeapChanged = target.HeapChanged = later.HeapChanged = null;
    }

    [Fact]
    public void SliceHazards_FirstAccessNeedsNoBarrierAndRepeatedShaderWritesDo()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new ImageTestHarness(_vulkan);
        var image = harness.CreateImage(CachedImageTests.Color2D(16, 16));
        var hazards = new SliceHazards();

        var first = hazards.Transition(image, AccessFlags.ShaderWriteBit, PipelineStageFlags.ComputeShaderBit, out var firstStages);
        Assert.Empty(first);
        Assert.Equal(PipelineStageFlags.None, firstStages);

        var repeated = hazards.Transition(image, AccessFlags.ShaderWriteBit, PipelineStageFlags.ComputeShaderBit, out var repeatedStages);
        var barrier = Assert.Single(repeated);
        Assert.Equal((ImageLayout.General, ImageLayout.General), (barrier.OldLayout, barrier.NewLayout));
        Assert.Equal(image.Backing.Handle.Handle, barrier.Image.Handle);
        Assert.Equal(PipelineStageFlags.ComputeShaderBit, repeatedStages);

        var read = hazards.Transition(image, AccessFlags.ShaderReadBit, PipelineStageFlags.FragmentShaderBit, out _);
        Assert.Single(read);
        var sameRead = hazards.Transition(image, AccessFlags.ShaderReadBit, PipelineStageFlags.FragmentShaderBit, out _);
        Assert.Empty(sameRead);

        hazards.Reset();
        Assert.Empty(hazards.Transition(image, AccessFlags.ShaderReadBit, PipelineStageFlags.FragmentShaderBit, out _));
    }

    [Fact]
    public void SliceHazards_ReacquiringAKeptAttachmentNeedsNoBarrierButAnotherAccessorDoes()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new ImageTestHarness(_vulkan);
        var image = harness.CreateImage(CachedImageTests.Color2D(16, 16));
        var hazards = new SliceHazards();
        const AccessFlags Color = AccessFlags.ColorAttachmentReadBit | AccessFlags.ColorAttachmentWriteBit;

        Assert.Empty(hazards.Transition(image, Color, PipelineStageFlags.ColorAttachmentOutputBit, out _));
        Assert.Empty(hazards.Transition(image, Color, PipelineStageFlags.ColorAttachmentOutputBit, out _));
        Assert.Empty(hazards.Transition(image, Color, PipelineStageFlags.ColorAttachmentOutputBit, out _));

        var sampled = Assert.Single(hazards.Transition(image, AccessFlags.ShaderReadBit, PipelineStageFlags.FragmentShaderBit, out var sampledStages));
        Assert.Equal(PipelineStageFlags.ColorAttachmentOutputBit, sampledStages);
        Assert.Equal(AccessFlags2.ColorAttachmentReadBit | AccessFlags2.ColorAttachmentWriteBit, sampled.SrcAccessMask);

        Assert.Single(hazards.Transition(image, Color, PipelineStageFlags.ColorAttachmentOutputBit, out _));
        Assert.Single(hazards.Transition(image, AccessFlags.ShaderWriteBit | Color, PipelineStageFlags.FragmentShaderBit, out _));
        Assert.Single(hazards.Transition(image, AccessFlags.ShaderWriteBit | Color, PipelineStageFlags.FragmentShaderBit, out _));
    }

    [Fact]
    public void SliceHazards_ReadsAfterReadsMergeUntilTheNextWrite()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new ImageTestHarness(_vulkan);
        var image = harness.CreateImage(CachedImageTests.Color2D(16, 16));
        var hazards = new SliceHazards();

        Assert.Empty(hazards.Transition(image, AccessFlags.ShaderReadBit, PipelineStageFlags.FragmentShaderBit, out _));
        Assert.Empty(hazards.Transition(image, AccessFlags.TransferReadBit, PipelineStageFlags.TransferBit, out _));
        Assert.Empty(hazards.Transition(image, AccessFlags.ShaderReadBit | AccessFlags.TransferReadBit, PipelineStageFlags.ComputeShaderBit, out _));

        var write = Assert.Single(hazards.Transition(image, AccessFlags.TransferWriteBit, PipelineStageFlags.TransferBit, out var writeStages));
        Assert.Equal(PipelineStageFlags.FragmentShaderBit | PipelineStageFlags.TransferBit | PipelineStageFlags.ComputeShaderBit, writeStages);
        Assert.Equal(AccessFlags2.ShaderReadBit | AccessFlags2.TransferReadBit, write.SrcAccessMask);
        Assert.Single(hazards.Transition(image, AccessFlags.ShaderReadBit, PipelineStageFlags.FragmentShaderBit, out _));
    }

    [Fact]
    public void SliceHazards_RepeatedGuestStorageWritesNeedNoBarrier()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new ImageTestHarness(_vulkan);
        var image = harness.CreateImage(CachedImageTests.Color2D(16, 16));
        var hazards = new SliceHazards();
        const AccessFlags Storage = ImageAccessState.GuestStorageAccess;

        Assert.Empty(hazards.Transition(image, Storage, PipelineStageFlags.ComputeShaderBit, out _, guest: true));
        Assert.Empty(hazards.Transition(image, Storage, PipelineStageFlags.FragmentShaderBit, out _, guest: true));
        Assert.Single(hazards.Transition(image, AccessFlags.ShaderReadBit, PipelineStageFlags.FragmentShaderBit, out var readStages));
        Assert.Equal(PipelineStageFlags.ComputeShaderBit | PipelineStageFlags.FragmentShaderBit, readStages);

        Assert.Single(hazards.Transition(image, Storage, PipelineStageFlags.ComputeShaderBit, out _));
        Assert.Single(hazards.Transition(image, Storage, PipelineStageFlags.ComputeShaderBit, out _, guest: true));
    }

    [Fact]
    public void SliceHazards_StagesFollowTheAccess()
    {
        Assert.Equal(PipelineStageFlags.TransferBit, SliceHazards.StagesOf(AccessFlags.TransferWriteBit));
        Assert.Equal(PipelineStageFlags.AllGraphicsBit | PipelineStageFlags.ComputeShaderBit, SliceHazards.StagesOf(AccessFlags.ShaderReadBit));
        Assert.Equal(PipelineStageFlags.TransferBit | PipelineStageFlags.AllGraphicsBit | PipelineStageFlags.ComputeShaderBit,
            SliceHazards.StagesOf(AccessFlags.TransferReadBit | AccessFlags.ShaderReadBit));
    }

    [Fact]
    public void SliceTableReuseRequiresExactBytesAndStopsAtHandoff()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new ImageTestHarness(_vulkan);
        harness.Run(() =>
        {
            using var pool = new SliceArenaPool(harness.Device, harness.Scheduler);
            var arena = new SliceArena(pool, harness.Device.NonCoherentAtomSize);
            byte[] bytes = [1, 2, 3, 4];
            Assert.True(arena.TryUploadTable(bytes, 16, out var first));
            Assert.True(arena.TryUploadTable(bytes.ToArray(), 16, out var repeat));
            Assert.True(first == repeat);
            bytes[3]++;
            Assert.True(arena.TryUploadTable(bytes, 16, out var other));
            Assert.NotEqual(first.Offset, other.Offset);
            var held = arena.TakeChunks();
            Assert.True(arena.TryUploadTable(bytes, 16, out var fresh));
            Assert.NotSame(other.Chunk, fresh.Chunk);
            foreach (var chunk in held.Concat(arena.TakeChunks())) pool.Return(chunk);
        });
    }

    [Fact]
    public void SliceArenaTrimsCompletedIdleChunksAndPreservesAnOutstandingRental()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new ImageTestHarness(_vulkan);
        harness.Run(() =>
        {
            using var pool = new SliceArenaPool(harness.Device, harness.Scheduler);
            var held = pool.Rent(1);
            var first = pool.Rent(1);
            var second = pool.Rent(1);
            var third = pool.Rent(1);
            pool.Return(first, 0);
            pool.Return(second, 0);
            pool.Return(third, 0);
            pool.TrimIdle(0);
            Assert.Equal(4, pool.ChunkCount);
            pool.TrimIdle(VulkanHostBufferPool.SpillIdleMilliseconds);
            Assert.Equal(2, pool.ChunkCount);
            Assert.Equal(SliceArenaPool.ChunkBytes, (ulong)held.Buffer.Mapped.Length);
            pool.Return(held);
        });
    }

    [Fact]
    public void SliceArena_PacksAlignedReservationsAndHandsItsChunksOver()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new ImageTestHarness(_vulkan);
        harness.Run(() =>
        {
            using var pool = new SliceArenaPool(harness.Device, harness.Scheduler);
            var arena = new SliceArena(pool, harness.Device.NonCoherentAtomSize);

            Assert.True(arena.TryReserve(100, 256, out var first));
            Assert.True(arena.TryReserve(100, 256, out var second));
            Assert.Same(first.Chunk, second.Chunk);
            Assert.Equal(0UL, first.Offset);
            Assert.Equal(0UL, second.Offset % 256);
            Assert.True(second.Offset >= 100);
            Assert.Equal(100, first.Destination.Length);

            Assert.True(arena.TryUpload(new byte[] { 1, 2, 3, 4 }, 16, out var buffer, out var offset));
            Assert.Equal(first.Buffer.Handle, buffer.Handle);
            Assert.Equal(0UL, offset % 16);
            Assert.Equal(new byte[] { 1, 2, 3, 4 }, first.Chunk.Buffer.Mapped.Slice((int)offset, 4).ToArray());

            Assert.True(arena.TryReserve(SliceArenaPool.ChunkBytes, 256, out var large));
            Assert.NotSame(first.Chunk, large.Chunk);
            Assert.Equal(SliceArenaPool.ChunkBytes, large.Size);

            var chunks = arena.TakeChunks();
            Assert.Equal(2, chunks.Count);
            Assert.Empty(arena.TakeChunks());
            Assert.False(arena.TryReserve(0, 1, out _));

            var allocated = pool.ChunkCount;
            foreach (var chunk in chunks)
            {
                pool.Return(chunk);
            }

            Assert.True(arena.TryReserve(8, 1, out var again));
            Assert.Equal(0UL, again.Offset);
            Assert.True(pool.ChunkCount <= allocated);
            arena.TakeChunks().ForEach(pool.Return);
        });
        harness.AssertNoValidationMessages();
    }

    [Fact]
    public void BufferSnapshot_FindsTheContainingBufferByBinarySearch()
    {
        var snapshot = new BufferSnapshot(
            [0x1000, 0x5000, 0x9000],
            [0x3000, 0x6000, 0xA000],
            [null!, null!, null!],
            [new ResourceSlotIdentifier(1, 1), new ResourceSlotIdentifier(2, 1), new ResourceSlotIdentifier(3, 1)],
            7);

        Assert.True(snapshot.TryFind(0x1000, 0x2000, out _, out var first));
        Assert.Equal(new ResourceSlotIdentifier(1, 1), first);
        Assert.True(snapshot.TryFind(0x5800, 0x100, out _, out var second));
        Assert.Equal(new ResourceSlotIdentifier(2, 1), second);
        Assert.True(snapshot.TryFind(0x9FFF, 1, out _, out var third));
        Assert.Equal(new ResourceSlotIdentifier(3, 1), third);
        Assert.False(snapshot.TryFind(0x2FFF, 2, out _, out _));
        Assert.False(snapshot.TryFind(0x4000, 0x100, out _, out _));
        Assert.False(snapshot.TryFind(0x0100, 0x100, out _, out _));
        Assert.False(BufferSnapshot.Empty.TryFind(0x1000, 1, out _, out _));
        Assert.Equal(7, snapshot.Serial);
    }

    [Fact]
    public void SpinReadWriteLock_ReadersShareWritersExcludeAndTheWriterMayReadAgain()
    {
        var gate = new SpinReadWriteLock();
        using (gate.Read())
        using (gate.Read())
        {
            Assert.False(gate.IsWriteHeldByCurrentThread);
        }

        using (gate.Hold())
        {
            Assert.True(gate.IsWriteHeldByCurrentThread);
            using (gate.Read())
            {
                Assert.True(gate.IsWriteHeldByCurrentThread);
            }

            var entered = 0;
            var reader = new Thread(() =>
            {
                using (gate.Read())
                {
                    Volatile.Write(ref entered, 1);
                }
            });
            reader.Start();
            Assert.False(SpinWait.SpinUntil(() => Volatile.Read(ref entered) != 0, 50));
        }

        using (gate.Hold())
        {
        }
    }

    [Fact]
    public void OnlyReleasesParkWhileSlicesAreCutUntilTheyJoin()
    {
        var device = new FakeTickDevice { CompleteOnSubmit = true };
        using var scheduler = NewActiveScheduler(device);
        var ran = new List<string>();

        var generation = scheduler.BeginSliceCut();
        scheduler.QueueCompletionAction(() => ran.Add("parked"));
        scheduler.QueueCompletionAction(() => ran.Add("query"), releases: false);
        scheduler.QueueMemoryPublication(() => ran.Add("label"));
        scheduler.Flush();
        scheduler.RunCompletedOperations();
        Assert.Equal(["query", "label"], ran);
        ran.Clear();

        scheduler.NoteSliceJoined(generation);
        scheduler.RunCompletedOperations();
        Assert.Empty(ran);
        scheduler.Flush();
        scheduler.RunCompletedOperations();
        Assert.Equal(["parked"], ran);

        scheduler.QueueCompletionAction(() => ran.Add("direct"));
        scheduler.Flush();
        scheduler.RunCompletedOperations();
        Assert.Equal(["parked", "direct"], ran);
    }

    // An unjoined slice submits its own work, and nothing is recorded after it: the completion action it parked takes the tick
    // being recorded, and the publication behind it, which the guest waits for, is ready but not at the head of the queue.
    [Fact]
    public void APublicationBehindAnActionOfAnUnusedTickIsPublishedWithoutMoreGuestWork()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        var scheduler = presenter.Harness.Scheduler;
        var ran = new List<string>();
        presenter.Run(() =>
        {
            var generation = scheduler.BeginSliceCut();
            presenter.InvokeMethod("EnsureBatchedGuestCommands");
            scheduler.QueueCompletionAction(() => ran.Add("action"));
            var submitted = (ulong)presenter.InvokeMethod("FlushBatchedGuestCommands")!;
            scheduler.NoteSliceJoined(generation);
            scheduler.QueueMemoryPublication(() => ran.Add("publication"), submitted);
            scheduler.Timeline.Wait(submitted);
            scheduler.RunCompletedOperations();
            Assert.Empty(ran);

            presenter.InvokeMethod("FlushDueGuestBatch");
            scheduler.Timeline.Wait(scheduler.CurrentTick - 1);
            scheduler.RunCompletedOperations();
            Assert.Equal(["action", "publication"], ran);

            var tick = scheduler.CurrentTick;
            presenter.InvokeMethod("FlushDueGuestBatch");
            Assert.Equal(tick, scheduler.CurrentTick);
        });
        presenter.Harness.Shutdown();
    }

    [Fact]
    public void JoinSkipsBufferValidationOnlyWhileTheRegistrationsMatchTheSegmentSnapshot()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        var harness = presenter.Harness;
        var address = harness.MapBacked(0x10000, ImageCacheTestSupport.ReadWrite);
        var page = GuestBufferCache.CachingPageSize;
        var skipped = SliceCounter("_validateBuffersSkipped");
        presenter.Run(() =>
        {
            var first = harness.Cache.ObtainBuffer(address, 4, isWritten: true);
            var snapshot = harness.Cache.RefreshSnapshot();
            var (slice, segment) = NewSegment(presenter, snapshot.Serial, new BufferSliceUse(address, 4, false, false, false, first.Buffer));

            var before = skipped.Total;
            Assert.True(ValidateSegment(presenter, slice, segment));
            Assert.Equal(before + 1, skipped.Total);

            _ = harness.Cache.ObtainBuffer(address + 2 * page, 4, isWritten: true);
            Assert.NotEqual(snapshot.Serial, harness.Cache.RegistrationSerial);
            Assert.True(ValidateSegment(presenter, slice, segment));
            Assert.Equal(before + 1, skipped.Total);

            _ = harness.Cache.FindBuffer(address, 2 * page + 4);
            Assert.False(ValidateSegment(presenter, slice, segment));
            Assert.Equal(before + 1, skipped.Total);
        });
        harness.Shutdown();
    }

    // A view built from the last one and the owners that came or went since is the one built from all of them.
    [Fact]
    public void BufferSnapshotAfterChangesIsTheOneBuiltFromEveryOwner()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        var harness = presenter.Harness;
        const int pages = 128;
        var page = GuestBufferCache.CachingPageSize;
        var address = harness.MapBacked(pages * page, ImageCacheTestSupport.ReadWrite);
        var current = typeof(GuestBufferCache).GetField("_snapshot", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var random = new System.Random(5);
        presenter.Run(() =>
        {
            for (var step = 0; step < 60; step++)
            {
                // Up to 40 new owners, past what the registry remembers; a wider request merges the owners it covers.
                for (var made = random.Next(step % 10 == 9 ? 40 : 4); made > 0; made--)
                {
                    var first = random.Next(pages);
                    var size = (ulong)(random.Next(5) == 0 ? Math.Min(pages - first, 6) : 1) * page;
                    _ = harness.Cache.FindBuffer(address + (ulong)first * page, size);
                }

                var changed = harness.Cache.RefreshSnapshot();
                current.SetValue(harness.Cache, BufferSnapshot.Empty);
                var whole = harness.Cache.RefreshSnapshot();
                Assert.Equal(whole.Count, changed.Count);
                for (var index = 0; index < pages; index++)
                {
                    var at = address + (ulong)index * page;
                    Assert.Equal(whole.TryFind(at, page, out var buffer, out var identifier), changed.TryFind(at, page, out var found, out var foundIdentifier));
                    Assert.Same(buffer, found);
                    Assert.Equal(identifier, foundIdentifier);
                }

                current.SetValue(harness.Cache, changed);
            }
        });
        harness.Shutdown();
    }

    [Fact]
    public void JoinKeepsAUseBehindAMetadataWriteBesideAStoreThroughAnAddress()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        presenter.Run(() =>
        {
            using var cutter = new ShortSliceTests.Cutter(presenter);
            cutter.BindToPresenter();
            var (slice, segment) = NewSegment(presenter, presenter.Harness.Cache.RefreshSnapshot().Serial);
            var requests = SegmentType.GetField("Requests")!.GetValue(segment)!;
            var uses = requests.GetType().GetField("PendingColorMetadataUses")!;
            var pending = (IList)Activator.CreateInstance(uses.FieldType)!;
            pending.Add(Activator.CreateInstance(uses.FieldType.GetGenericArguments()[0]));
            uses.SetValue(requests, pending);
            requests.GetType().GetField("PendingMetadataWriter")!.SetValue(requests, -1L);
            requests.GetType().GetField("WritesDeviceAddresses")!.SetValue(requests, true);
            Assert.True(ValidateSegment(presenter, slice, segment));
            presenter.SetField("_commandThread", null!);
        });
        presenter.Harness.Shutdown();
    }

    [Fact]
    public void JoinLooksAtTheDrawsOnlyWhenSomethingTouchedWhatTheyRead()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        var harness = presenter.Harness;
        var address = harness.MapBacked(0x10000, ImageCacheTestSupport.ReadWrite);
        var host = (ICommandStreamHost)presenter.Instance;
        presenter.SetField("_translation", AgcExports.CreateCommandStreamTranslation(host.Memory, host));
        var skipped = SliceCounter("_validateDeferredSkipped");
        presenter.Run(() =>
        {
            var first = harness.Cache.ObtainBuffer(address, 4, isWritten: true);
            var (slice, segment) = NewSegment(presenter, harness.Cache.RefreshSnapshot().Serial, new BufferSliceUse(address, 4, false, false, false, first.Buffer));
            var requests = SegmentType.GetField("Requests")!.GetValue(segment)!;
            var requestsType = requests.GetType();

            var before = skipped.Total;
            Assert.True(ValidateSegment(presenter, slice, segment));
            Assert.Equal(before + 1, skipped.Total);

            var hostWrites = harness.Cache.HostWrites.Ordinal;
            requestsType.GetField("ReadsVersion")!.SetValue(requests, (long?)harness.Cache.GpuModifiedVersion);
            requestsType.GetField("ReadHostWrites")!.SetValue(requests, hostWrites);
            Assert.True(ValidateSegment(presenter, slice, segment));
            Assert.Equal(before + 2, skipped.Total);

            // A draw began to read before the GPU took over the buffer: only reads near it are looked at.
            requestsType.GetField("ReadsVersion")!.SetValue(requests, (long?)(harness.Cache.GpuModifiedVersion - 1));
            var pieces = (HashSet<ulong>)requestsType.GetField("ReadPieces")!.GetValue(requests)!;
            pieces.Add((address + 0x8000) >> HostWriteStamps.GranuleShift);
            Assert.True(ValidateSegment(presenter, slice, segment));
            Assert.Equal(before + 3, skipped.Total);
            pieces.Add(address >> HostWriteStamps.GranuleShift);
            Assert.True(ValidateSegment(presenter, slice, segment));
            Assert.Equal(before + 3, skipped.Total);

            // The same for bytes the host wrote.
            requestsType.GetField("ReadsVersion")!.SetValue(requests, (long?)harness.Cache.GpuModifiedVersion);
            harness.Cache.HostWrites.Note(address + 0x100, 4);
            Assert.True(ValidateSegment(presenter, slice, segment));
            Assert.Equal(before + 3, skipped.Total);
            pieces.Remove(address >> HostWriteStamps.GranuleShift);
            Assert.True(ValidateSegment(presenter, slice, segment));
            Assert.Equal(before + 4, skipped.Total);

            // Words queued for guest memory after the reads began.
            presenter.GetField<PendingGuestPublications>("_guestPublications").Add(0, address + 0x8000, 4);
            Assert.True(ValidateSegment(presenter, slice, segment));
            Assert.Equal(before + 4, skipped.Total);
        });
        harness.Shutdown();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void JoinRechecksWorkerDescriptorsAfterGuestWritesAreQueuedOrImageStateChanges(bool dispatch, bool staleImageVersion)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        var harness = presenter.Harness;
        var host = (ICommandStreamHost)presenter.Instance;
        presenter.SetField("_translation", AgcExports.CreateCommandStreamTranslation(host.Memory, host));
        var publications = presenter.GetField<PendingGuestPublications>("_guestPublications");
        var address = harness.MapBacked(0x10000, ImageCacheTestSupport.ReadWrite);
        presenter.Run(() =>
        {
            var buffer = harness.Cache.ObtainBuffer(address, 4, isWritten: false).Buffer;
            var (slice, segment) = NewSegment(presenter, harness.Cache.RegistrationSerial, new BufferSliceUse(address, 4, false, false, false, buffer));
            var requests = SegmentType.GetField("Requests")!.GetValue(segment)!;
            var items = (IList)SliceType.GetField("Items")!.GetValue(slice)!;
            var itemType = items.GetType().GetGenericArguments()[0];
            void Add(AgcExports.DeferredWork work)
            {
                var item = Activator.CreateInstance(itemType, nonPublic: true)!;
                itemType.GetField("Work")!.SetValue(item, work);
                items.Add(item);
                SegmentType.GetField("Count")!.SetValue(segment, items.Count);
                PresenterUnderTest.RecordingHostType.GetMethod("NoteReadsVersion", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [requests, work]);
            }

            var draw = new AgcExports.DeferredDraw();
            var compute = new AgcExports.DeferredDispatch();
            var reads = dispatch ? compute.Reads : draw.Reads;
            host.BeginWorkerResolve(1, reads);
            reads.Add(address, 0u);
            host.EndWorkerResolve();
            if (staleImageVersion) draw.FrontendImageVersion = compute.FrontendImageVersion = -1;
            Add(dispatch ? compute : draw);
            if (staleImageVersion)
            {
                Assert.True(host.ValidateWorkerReads(reads));
                Assert.False(ValidateSegment(presenter, slice, segment));
                return;
            }
            Assert.True(ValidateSegment(presenter, slice, segment));

            var disjoint = publications.Add(0, address + 16, 4);
            Assert.True(ValidateSegment(presenter, slice, segment));
            var overlapping = publications.AddAfterPending(0, address, 4, 7)!;
            Assert.Equal(reads.Version, harness.Cache.GpuModifiedVersion);
            Assert.False(host.ValidateWorkerReads(reads));
            Assert.False(ValidateSegment(presenter, slice, segment));

            // A later member resolving against the new publication cannot vouch for the first.
            var later = new AgcExports.DeferredDraw();
            host.BeginWorkerResolve(2, later.Reads);
            host.EndWorkerResolve();
            Add(later);
            Assert.False(ValidateSegment(presenter, slice, segment));
            publications.Publish(disjoint, static () => { });
            publications.Publish(overlapping, () => harness.Write(address, BitConverter.GetBytes(7u)));
            Assert.False(ValidateSegment(presenter, slice, segment));
            harness.Write(address, BitConverter.GetBytes(0u));
            Assert.True(ValidateSegment(presenter, slice, segment));
        });
        harness.Shutdown();
    }

    [Fact]
    public void WorkerArenaCopyChecksThePendingWriteBeforeReadingGpuOwnership()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        var harness = presenter.Harness;
        var mapped = harness.MapBacked(TrackerLayout.BlockBytes + 0x10000, ImageCacheTestSupport.ReadWrite);
        var boundary = mapped - mapped % TrackerLayout.BlockBytes + TrackerLayout.BlockBytes;
        var address = boundary - TrackerLayout.PageBytes;
        var size = GuestBufferCache.CachingPageSize + TrackerLayout.PageBytes;
        using var pool = new SliceArenaPool(harness.Vulkan.DeviceInfo, harness.Scheduler);
        var arena = new SliceArena(pool, harness.Vulkan.DeviceInfo.NonCoherentAtomSize);
        var pending = SetUpArenaCommandThread(presenter);
        presenter.Run(() =>
        {
            var cache = harness.Cache;
            var owner = cache.ObtainBuffer(address, size, false, allowStream: false).Buffer;
            for (var upload = 0; upload < 2; upload++)
            {
                Assert.True(harness.Store.MarkCpuWrite(address, size));
                _ = cache.ObtainBuffer(address, size, false, allowStream: false);
            }
            Assert.True(harness.Store.MarkCpuWrite(address, size));
            Assert.True(cache.PrefersStreamCopy(address, size, false));

            var snapshot = cache.RefreshSnapshot();
            var (_, segment) = NewSegment(presenter, snapshot.Serial);
            var host = NewArenaRecordingHost(presenter, segment, snapshot, arena);
            var tracker = (GuestPageTracker)typeof(GuestBufferCache).GetField("_tracker", PresenterUnderTest.InstanceMembers)!.GetValue(cache)!;
            var regions = (TrackedRegion?[])typeof(GuestPageTracker).GetField("_regions", PresenterUnderTest.InstanceMembers)!.GetValue(tracker)!;
            var gate = typeof(GuestPageTracker).GetField("_regionGate", PresenterUnderTest.InstanceMembers)!.GetValue(tracker)!;
            var secondBlock = (int)(boundary / TrackerLayout.BlockBytes);
            var copy = new TaskCompletionSource<GpuBuffer>();
            var worker = new Thread(() =>
            {
                try { copy.SetResult(ObtainArenaRead(host, address, size)); }
                catch (Exception error) { copy.SetException(error); }
            }) { IsBackground = true };

            pending.Mark(address, 4, 1);
            lock (gate)
            {
                // A hot-range check creates a missing second region only after the old GPU ownership check.
                // Pause there so the producer can publish ownership of the first page and release its mark.
                var region = Interlocked.Exchange(ref regions[secondBlock], null);
                try
                {
                    worker.Start();
                    Assert.True(SpinWait.SpinUntil(() => copy.Task.IsCompleted ||
                        (worker.ThreadState & ThreadState.WaitSleepJoin) != 0, TimeSpan.FromSeconds(5)));
                    _ = cache.ObtainBuffer(address, 4, true);
                    pending.Release(1);
                }
                finally
                {
                    Volatile.Write(ref regions[secondBlock], region);
                }
            }

            Assert.True(worker.Join(TimeSpan.FromSeconds(5)));
            Assert.Same(owner, copy.Task.GetAwaiter().GetResult());
        });
        harness.Shutdown();
    }

    [Theory]
    [InlineData("write")]
    [InlineData("landed")]
    [InlineData("write", 16UL)]
    [InlineData("shader")]
    [InlineData("unmap")]
    [InlineData("unmap counts")]
    public void JoinValidatesArenaBytesAfterWritesAndUnmaps(string change, ulong writeOffset = 0)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        var harness = presenter.Harness;
        var address = harness.MapBacked(0x10000, ImageCacheTestSupport.ReadWrite);
        using var pool = new SliceArenaPool(harness.Vulkan.DeviceInfo, harness.Scheduler);
        var arena = new SliceArena(pool, harness.Vulkan.DeviceInfo.NonCoherentAtomSize);
        var pending = SetUpArenaCommandThread(presenter);
        presenter.Run(() =>
        {
            var cache = harness.Cache;
            var owner = cache.ObtainBuffer(address, 4, false, allowStream: false).Buffer;
            Assert.True(harness.Store.MarkCpuWrite(address, 4));
            harness.Write(address, [1, 2, 3, 4]);
            var snapshot = cache.RefreshSnapshot();
            var (slice, segment) = NewSegment(presenter, snapshot.Serial);
            var host = NewArenaRecordingHost(presenter, segment, snapshot, arena);
            if (change == "unmap counts") Assert.True(((IRenderHost)host).TryGuardKnownIndirectDraw(address, false, 0, [], out _));
            else Assert.NotSame(owner, ObtainArenaRead(host, address, 4));
            Assert.True(ValidateSegment(presenter, slice, segment));

            if (change == "shader")
            {
                // Only the resident buffer holds the store on a page the CPU wrote.
                cache.NoteDeviceAddressWrites(address, TrackerLayout.PageBytes);
                Assert.False(cache.HasGpuDirtyBytes(address, 4));
                Assert.False(ValidateSegment(presenter, slice, segment));
                return;
            }

            if (change is "unmap" or "unmap counts")
            {
                Assert.Null(GuestGpuMemoryHook.Current);
                harness.Gpu.Unregister(address, 0x10000);
                Assert.True(harness.Memory.TryUnmapBacked(address, 0x10000));
                GuestGpuMemoryHook.Attach(harness.Gpu);
                try { Assert.False(ValidateSegment(presenter, slice, segment)); }
                finally { GuestGpuMemoryHook.Attach(null); }
                return;
            }

            var writeAddress = address + writeOffset;
            pending.Mark(writeAddress, 4, 1);
            Assert.Same(owner, cache.ObtainBuffer(writeAddress, 4, true).Buffer);
            pending.Release(1);
            if (change == "landed")
            {
                // The prediction reaches guest memory once its writer completes.
                cache.NoteKnownGpuContents(writeAddress, [0xAABBCCDD]);
                harness.Scheduler.Finish();
                Assert.False(cache.HasGpuDirtyBytes(writeAddress, 4));
            }
            Assert.Equal(snapshot.Serial, cache.RegistrationSerial);
            Assert.Equal(writeOffset != 0, ValidateSegment(presenter, slice, segment));
        });
        harness.Shutdown();
    }

    [Fact]
    public void JoinComparesAnArenaCopyOnlyAfterItsOwnGpuRangesChange()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        var harness = presenter.Harness;
        var address = harness.MapBacked(0x40000, ImageCacheTestSupport.ReadWrite);
        using var pool = new SliceArenaPool(harness.Vulkan.DeviceInfo, harness.Scheduler);
        var arena = new SliceArena(pool, harness.Vulkan.DeviceInfo.NonCoherentAtomSize);
        SetUpArenaCommandThread(presenter);
        var compared = PresenterUnderTest.PresenterType.GetProperty("ArenaReadsCompared", BindingFlags.Static | BindingFlags.NonPublic)!;
        long Compared() => (long)compared.GetValue(null)!;
        presenter.Run(() =>
        {
            var cache = harness.Cache;
            void WriteOnGpu(ulong target, uint value)
            {
                cache.ObtainBuffer(target, 4, true);
                cache.NoteKnownGpuContents(target, [value]);
                harness.Scheduler.Finish();
                Assert.False(cache.HasGpuDirtyBytes(target, 4));
            }

            WriteOnGpu(address, 0x04030201);
            WriteOnGpu(address + 0x20000, 1);
            Assert.True(cache.EverGpuWritten(address, 4));
            Assert.True(harness.Store.MarkCpuWrite(address, 4));
            var snapshot = cache.RefreshSnapshot();
            var (slice, segment) = NewSegment(presenter, snapshot.Serial);
            ObtainArenaRead(NewArenaRecordingHost(presenter, segment, snapshot, arena), address, 4);
            Compared();

            WriteOnGpu(address + 0x20000, 2);
            Assert.True(ValidateSegment(presenter, slice, segment));
            Assert.Equal(0, Compared());

            WriteOnGpu(address, 0xAABBCCDD);
            Assert.False(ValidateSegment(presenter, slice, segment));
            Assert.Equal(1, Compared());
        });
        harness.Shutdown();
    }
    [Fact]
    public void DirtyPersistentWorkerReadIsUploadedEvenWhenTheEpochStaysStillUntilJoin()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        var harness = presenter.Harness;
        presenter.SetField("_translation", AgcExports.CreateCommandStreamTranslation(harness.Memory, (ICommandStreamHost)presenter.Instance));
        var cache = harness.Cache;
        cache.ObtainMemoUse = GuestBufferCache.ObtainMemoMode.On;
        var address = harness.MapBacked(0x10000, ImageCacheTestSupport.ReadWrite);
        var size = 2 * GuestBufferCache.CachingPageSize;
        var buffer = presenter.Run(() => cache.ObtainBuffer(address, size, false, allowStream: false).Buffer);
        var bytes = Enumerable.Repeat((byte)0xAC, (int)size).ToArray();
        Assert.True(harness.Store.MarkCpuWrite(address, size));
        harness.Write(address, bytes);
        presenter.Run(() =>
        {
            var snapshot = cache.RefreshSnapshot();
            var host = RuntimeHelpers.GetUninitializedObject(PresenterUnderTest.RecordingHostType);
            SetHostField(host, "_worker", true);
            SetHostField(host, "_presenter", presenter.Instance);
            SetHostField(host, "_bufferCache", cache);
            SetHostField(host, "_buffers", snapshot);
            var segment = Activator.CreateInstance(SegmentType, true)!;
            SetHostField(host, "_segment", segment);
            var requests = SegmentType.GetField("Requests")!.GetValue(segment)!;
            var epoch = requests.GetType().GetField("CleanBufferEpoch")!;
            epoch.SetValue(requests, cache.CpuDirtyEpoch);
            var pubs = presenter.GetField<PendingGuestPublications>("_guestPublications");
            Assert.False(cache.PrefersStreamCopy(address, size, false));
            PresenterUnderTest.RecordingHostType.GetMethod("ObtainBufferRangeForSlice", PresenterUnderTest.InstanceMembers)!
                .Invoke(host, [address, size, false, false, false, false, true]);
            var uses = (List<BufferSliceUse>)requests.GetType().GetField("Buffers")!.GetValue(requests)!;
            Assert.Same(buffer, Assert.Single(uses).Buffer);
            Assert.Equal(-1L, (long)epoch.GetValue(requests)!);
            Assert.Equal(0, cache.ApplyRecordedBufferUses(uses, snapshot.Serial, (long)epoch.GetValue(requests)!, pubs));
        });
        Assert.Equal(bytes, harness.ReadBack(buffer, buffer.Offset(address), size));
        harness.Shutdown();
    }

    // The join waits for a label over a binding of the segment. That runs what else has completed: a fault scan gives the pages next to the binding a
    // buffer, which takes in the one the segment was recorded with. What the segment writes belongs in the new one, also when it is a store of the
    // command stream that nothing else of the segment binds.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ASegmentWhoseBufferIsMergedDuringItsJoinDoesNotWriteToTheOldOne(bool store)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        var harness = presenter.Harness;
        var cache = harness.Cache;
        cache.GpuMemory = harness.Gpu;
        const ulong window = GuestBufferCache.DeviceAddressFaultWindow, page = GuestBufferCache.CachingPageSize;
        var mapped = harness.MapBacked(2 * window, ImageCacheTestSupport.ReadWrite);
        var address = (mapped + window - 1) & ~(window - 1);
        var binding = store ? harness.MapBacked(0x10000, ImageCacheTestSupport.ReadWrite) : address;
        var host = RuntimeHelpers.GetUninitializedObject(PresenterUnderTest.RecordingHostType);
        SetHostField(host, "_scheduler", harness.Scheduler);
        SetHostField(host, "_spareBuffers", new System.Collections.Concurrent.ConcurrentBag<RecordingBuffer>());
        var (joined, merged) = presenter.Run(() =>
        {
            var old = cache.ObtainBuffer(address, 2 * page, isWritten: false, allowStream: false).Buffer;
            var bound = cache.ObtainBuffer(binding, 2 * page, isWritten: false, allowStream: false).Buffer;
            var fault = (address + 8 * page) / page;
            cache.FaultBuffer.Fill(fault / 32 * 4, 4, 1u << (int)(fault % 32));
            cache.ProcessFaultBuffer();
            var pending = presenter.GetField<PendingGuestPublications>("_guestPublications");
            var label = pending.AddAfterPending(0, binding + 0x100, 4, 7, requireCompletion: true)!;
            pending.Register(label, harness.Scheduler.QueueMemoryPublication(() => pending.Publish(label, static () => { }), harness.Scheduler.CurrentTick));
            harness.Scheduler.Flush();

            var (slice, segment) = NewSegment(presenter, cache.RefreshSnapshot().Serial, new BufferSliceUse(binding, 0x200, Written: true, Texel: false, InvalidateImages: false, bound));
            if (store)
            {
                var requests = SegmentType.GetField("Requests")!.GetValue(segment)!;
                var stores = (System.Collections.IList)requests.GetType().GetField("Stores")!.GetValue(requests)!;
                stores.Add(Activator.CreateInstance(stores.GetType().GetGenericArguments()[0], address, 0x40ul, old));
            }

            var worker = harness.Scheduler.CreateRecordingBuffer(new RecordingRenderingState());
            harness.Scheduler.BeginRecording(worker);
            _vulkan!.Vk.CmdFillBuffer(new CommandBuffer(worker.Handle), old.Handle, old.Offset(address), 0x40, 0xCAFEF00D);
            harness.Scheduler.EndRecording(worker);
            SliceType.GetField("Host")!.SetValue(slice, host);
            SegmentType.GetField("Count")!.SetValue(segment, 1);
            SegmentType.GetField("Buffer")!.SetValue(segment, worker);
            var submitted = (bool)presenter.InvokeMethod("JoinSegment", slice, segment)!;
            Assert.False(cache.ReportsRunLater);
            var current = cache.ObtainBuffer(address, 2 * page, isWritten: false, allowStream: false).Buffer;
            return (submitted, ReferenceEquals(old, current) ? null : current);
        });

        Assert.NotNull(merged);
        // Refused, its items are recorded again with the new buffer.
        if (joined) Assert.Equal(0xCAFEF00D, BitConverter.ToUInt32(harness.ReadBack(merged, merged.Offset(address), 4)));
        harness.Shutdown();
    }

    // The join marks the writes of the segment, then what the last of them filled.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AFillOfAWorkerIsKnownUntilItsSegmentWritesThereAgain(bool writtenAgain)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        var harness = presenter.Harness;
        var cache = harness.Cache;
        var address = harness.MapBacked(0x10000, ImageCacheTestSupport.ReadWrite);
        using var pool = new SliceArenaPool(harness.Vulkan.DeviceInfo, harness.Scheduler);
        SetUpArenaCommandThread(presenter);
        var joiner = RuntimeHelpers.GetUninitializedObject(PresenterUnderTest.RecordingHostType);
        SetHostField(joiner, "_scheduler", harness.Scheduler);
        SetHostField(joiner, "_spareBuffers", new System.Collections.Concurrent.ConcurrentBag<RecordingBuffer>());
        presenter.Run(() =>
        {
            var buffer = cache.ObtainBuffer(address, 0x4000, isWritten: true).Buffer;
            var snapshot = cache.RefreshSnapshot();
            var (slice, segment) = NewSegment(presenter, snapshot.Serial, new BufferSliceUse(address, 0x4000, Written: true, Texel: false, InvalidateImages: false, buffer, false));
            var host = NewArenaRecordingHost(presenter, segment, snapshot, new SliceArena(pool, harness.Vulkan.DeviceInfo.NonCoherentAtomSize));
            SetHostField(host, "_segmentStores", new List<(ulong, ulong, bool)>());
            ((IRenderHost)host).NoteGpuFill(address, 0x4000, 0x80808080);
            if (writtenAgain) _ = ObtainForSlice(host, address + 0x1000);
            var worker = harness.Scheduler.CreateRecordingBuffer(new RecordingRenderingState());
            harness.Scheduler.BeginRecording(worker);
            _vulkan!.Vk.CmdFillBuffer(new CommandBuffer(worker.Handle), buffer.Handle, buffer.Offset(address), 0x4000, 0x80808080);
            harness.Scheduler.EndRecording(worker);
            SliceType.GetField("Host")!.SetValue(slice, joiner);
            SegmentType.GetField("Count")!.SetValue(segment, 1);
            SegmentType.GetField("Buffer")!.SetValue(segment, worker);
            Assert.True((bool)presenter.InvokeMethod("JoinSegment", slice, segment)!);

            var tick = harness.Scheduler.CurrentTick;
            cache.ReadMemory(address + 0x2000, 0x1000);
            Assert.Equal(tick, harness.Scheduler.CurrentTick);
            Assert.Equal(!writtenAgain, buffer.Fills.TryGet(address + 0x1000, out _, out _));
        });
        Assert.All(harness.ReadBacking(address + 0x2000, 0x1000), value => Assert.Equal(0x80, value));
        harness.Shutdown();
    }

    // The join marks the images before what the segment filled, and does not know which of the two came last.
    [Fact]
    public void AnImageThatASegmentWritesIsNotOlderThanWhatTheSegmentFilled()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        var harness = presenter.Harness;
        var cache = harness.Cache;
        var address = harness.MapBacked(0x10000, ImageCacheTestSupport.ReadWrite);
        harness.Write(address, Enumerable.Repeat((byte)0x77, 0x10000).ToArray());
        var target = ImageCacheTestSupport.AsColorTarget(ImageCacheTestSupport.LinearRequest(address, 0x4000, Format.R32Uint, GuestPixelFormat.Bits32UInt,
            GuestImageType.Color2D, new Extent3D(64, 64, 1), 1, 4, 1));
        var id = harness.Acquire(ref target);
        using var pool = new SliceArenaPool(harness.Vulkan.DeviceInfo, harness.Scheduler);
        SetUpArenaCommandThread(presenter);
        var joiner = RuntimeHelpers.GetUninitializedObject(PresenterUnderTest.RecordingHostType);
        SetHostField(joiner, "_scheduler", harness.Scheduler);
        SetHostField(joiner, "_spareBuffers", new System.Collections.Concurrent.ConcurrentBag<RecordingBuffer>());
        presenter.Run(() =>
        {
            var buffer = cache.ObtainBuffer(address, 0x4000, isWritten: true).Buffer;
            var snapshot = cache.RefreshSnapshot();
            var (slice, segment) = NewSegment(presenter, snapshot.Serial, new BufferSliceUse(address, 0x4000, Written: true, Texel: false, InvalidateImages: false, buffer, false));
            var requests = SegmentType.GetField("Requests")!.GetValue(segment)!;
            ((System.Collections.IList)requests.GetType().GetField("Images")!.GetValue(requests)!).Add(new ImageSliceUse(id, harness.Image(id), target));
            var host = NewArenaRecordingHost(presenter, segment, snapshot, new SliceArena(pool, harness.Vulkan.DeviceInfo.NonCoherentAtomSize));
            ((IRenderHost)host).NoteGpuFill(address, 0x4000, 0x80808080);
            var worker = harness.Scheduler.CreateRecordingBuffer(new RecordingRenderingState());
            harness.Scheduler.BeginRecording(worker);
            _vulkan!.Vk.CmdFillBuffer(new CommandBuffer(worker.Handle), buffer.Handle, buffer.Offset(address), 0x4000, 0x80808080);
            harness.Scheduler.EndRecording(worker);
            SliceType.GetField("Host")!.SetValue(slice, joiner);
            SegmentType.GetField("Count")!.SetValue(segment, 1);
            SegmentType.GetField("Buffer")!.SetValue(segment, worker);
            Assert.True((bool)presenter.InvokeMethod("JoinSegment", slice, segment)!);

            harness.Images.PublishImagesUnderRawWrite(address + 0x2000, 0x1000);
            Assert.False(harness.Image(id).IsGpuModified);
            cache.ReadMemory(address, 0x1000);
        });
        Assert.All(harness.ReadBacking(address, 0x1000), value => Assert.Equal(0x77, value));
        harness.Shutdown();
    }

    [Fact]
    public void ABoundedWriteLeavesTheWorkerOnlyWhenAnImageMayLieUnderItsBinding()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        var harness = presenter.Harness;
        var address = harness.MapBacked(0x10000, ImageCacheTestSupport.ReadWrite);
        harness.Write(address, new byte[0x10000]);
        var host = RuntimeHelpers.GetUninitializedObject(PresenterUnderTest.RecordingHostType);
        SetHostField(host, "_worker", true);
        SetHostField(host, "_imageCache", harness.Images);
        SetHostField(host, "_segment", Activator.CreateInstance(SegmentType, nonPublic: true)!);
        var publish = PresenterUnderTest.RecordingHostType.GetMethod("PublishImagesUnderAccess", PresenterUnderTest.InstanceMembers,
            [typeof(bool), typeof(bool), typeof(ulong), typeof(ulong), typeof(bool)])!;
        Exception? Publish()
        {
            using var scope = new FormattedWriteExact.DispatchScope(1, 1, 1, 1, true, address, 0x100);
            return Record.Exception(() => publish.Invoke(host, [true, true, address, 0x8000UL, true]))?.InnerException;
        }

        Assert.Null(presenter.Run(Publish));
        var request = ImageCacheTestSupport.LinearRequest(address + 0x4000, 0x4000, Format.R32Uint, GuestPixelFormat.Bits32UInt,
            GuestImageType.Color2D, new Extent3D(64, 64, 1), 1, 4, 1);
        harness.Acquire(ref request);
        Assert.Equal("bounded write", presenter.Run(Publish)!.Message);
        harness.Shutdown();
    }

    [Fact]
    public void WorkerBufferUseCacheNeverHandsOutABufferAMergeRetired()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        var harness = presenter.Harness;
        var address = harness.MapBacked(0x10000, ImageCacheTestSupport.ReadWrite);
        var page = GuestBufferCache.CachingPageSize;
        var host = RuntimeHelpers.GetUninitializedObject(PresenterUnderTest.RecordingHostType);
        SetHostField(host, "_worker", true);
        SetHostField(host, "_bufferCache", harness.Cache);
        SetHostField(host, "_presenter", presenter.Instance);
        SetHostField(host, "_segmentStores", new List<(ulong, ulong, bool)>());
        var segment = Activator.CreateInstance(SegmentType, nonPublic: true)!;
        SetHostField(host, "_segment", segment);
        var requests = SegmentType.GetField("Requests")!.GetValue(segment)!;
        var uses = (List<BufferSliceUse>)requests.GetType().GetField("Buffers")!.GetValue(requests)!;
        var hits = HostCounter("_sliceUseHits");
        var stale = HostCounter("_sliceUseStale");
        presenter.Run(() =>
        {
            var first = harness.Cache.ObtainBuffer(address, 4, isWritten: true).Buffer;
            SetHostField(host, "_buffers", harness.Cache.RefreshSnapshot());
            Assert.Same(first, ObtainForSlice(host, address));
            var hitsBefore = hits.Total;
            Assert.Same(first, ObtainForSlice(host, address));
            Assert.Equal(hitsBefore + 1, hits.Total);

            _ = harness.Cache.ObtainBuffer(address + 2 * page, 4, isWritten: true);
            _ = harness.Cache.FindBuffer(address, 2 * page + 4);
            var merged = harness.Cache.GetBuffer(harness.Cache.FindBuffer(address, 4));
            Assert.NotSame(first, merged);
            SetHostField(host, "_buffers", harness.Cache.RefreshSnapshot());

            var staleBefore = stale.Total;
            Assert.Same(merged, ObtainForSlice(host, address));
            Assert.Equal(staleBefore + 1, stale.Total);
            Assert.Same(merged, uses[^1].Buffer);
            Assert.Same(merged, ObtainForSlice(host, address));
            Assert.Equal(hitsBefore + 2, hits.Total);

            // The next segment holds the use as well.
            segment = Activator.CreateInstance(SegmentType, nonPublic: true)!;
            SetHostField(host, "_segment", segment);
            requests = SegmentType.GetField("Requests")!.GetValue(segment)!;
            Assert.Same(merged, ObtainForSlice(host, address));
            Assert.Same(merged, Assert.Single((List<BufferSliceUse>)requests.GetType().GetField("Buffers")!.GetValue(requests)!).Buffer);

            // Work in front of the segment writes an image over the buffer while the segment is recorded.
            SetHostField(host, "_imageCache", harness.Images);
            var request = ImageCacheTestSupport.LinearRequest(address, 0x4000, Format.R32Uint, GuestPixelFormat.Bits32UInt,
                GuestImageType.Color2D, new Extent3D(64, 64, 1), 1, 4, 1);
            var image = harness.Images.FindImage(ref request);
            harness.Images.MarkGpuWritten(image);
            harness.Image(image).ClearGpuModified();
            Assert.Null(Look());
            harness.Images.MarkGpuWritten(image);
            Assert.Null(Look());
            Assert.True((bool)presenter.InvokeMethod("PublishInFront", requests)!);
            Assert.False(harness.Image(image).IsGpuModified);
            Assert.True(harness.Image(image).BufferHoldsGpuContents);
        });
        harness.Shutdown();

        string? Look() => Record.Exception(() => PresenterUnderTest.RecordingHostType.GetMethod("PublishImagesUnderAccess",
            PresenterUnderTest.InstanceMembers, [typeof(bool), typeof(bool), typeof(ulong), typeof(ulong), typeof(bool)])!
            .Invoke(host, [false, true, address, 4UL, false]))?.InnerException?.Message;
    }

    // Where the worker found no image under an access, the join looks for one again only when one has registered since, and publishes that.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void JoinLooksAgainWhereNoImageWasOnlyWhenOneRegistered(bool registers)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        var harness = presenter.Harness;
        var address = harness.MapBacked(0x10000, ImageCacheTestSupport.ReadWrite);
        harness.Write(address, new byte[0x10000]);
        var skipped = SliceCounter("_validatePublicationsSkipped");
        presenter.Run(() =>
        {
            // One that the GPU wrote was on the page of the access and has gone.
            var gone = Write(address + 0x8000);
            harness.Images.PublishImagesUnderRead(address + 0x8000, 0x4000);
            harness.Images.DeleteImageForTest(gone);
            var (_, segment) = NewSegment(presenter, harness.Cache.RefreshSnapshot().Serial);
            var requests = SegmentType.GetField("Requests")!.GetValue(segment)!;
            requests.GetType().GetField("PublishingPlaces")!.SetValue(requests, harness.Images.PublishingPlaces);
            var host = RuntimeHelpers.GetUninitializedObject(PresenterUnderTest.RecordingHostType);
            SetHostField(host, "_worker", true);
            SetHostField(host, "_imageCache", harness.Images);
            SetHostField(host, "_segment", segment);
            PresenterUnderTest.RecordingHostType.GetMethod("PublishImagesUnderAccess", PresenterUnderTest.InstanceMembers,
                [typeof(bool), typeof(bool), typeof(ulong), typeof(ulong), typeof(bool)])!.Invoke(host, [false, false, address, 4UL, false]);

            var image = registers ? harness.Image(Write(address)) : null;
            var before = skipped.Total;
            Assert.True((bool)presenter.InvokeMethod("PublishInFront", requests)!);
            Assert.Equal(before + (registers ? 0 : 1), skipped.Total);
            if (image is not null) Assert.True(image is { IsGpuModified: false, BufferHoldsGpuContents: true });
        });
        harness.Shutdown();

        ResourceSlotIdentifier Write(ulong at)
        {
            var request = ImageCacheTestSupport.LinearRequest(at, 0x4000, Format.R32Uint, GuestPixelFormat.Bits32UInt, GuestImageType.Color2D, new Extent3D(64, 64, 1), 1, 4, 1);
            var image = harness.Images.FindImage(ref request);
            harness.Images.MarkGpuWritten(image);
            return image;
        }
    }

    // The join applies a segment's image uses behind its buffer uses, so an access that takes the bytes or the ownership of an image
    // the segment wrote waits for the join, and so does a write to the bytes of an image it sampled: the join would fill the image
    // from the buffer in front of the sample. Super Meat Boy 3D writes a volume and then counts in the same memory.
    [Theory]
    [InlineData(ImageRole.StorageImage, true, true, 0x0000UL, 0x0004UL, true)]
    [InlineData(ImageRole.StorageImage, false, true, 0x1000UL, 0x0004UL, true)]
    [InlineData(ImageRole.StorageImage, false, false, 0x0000UL, 0x4000UL, true)]
    [InlineData(ImageRole.ColorTarget, false, false, 0x3000UL, 0x4000UL, true)]
    [InlineData(ImageRole.StorageImage, true, false, 0x0000UL, 0x8000UL, true)]
    [InlineData(ImageRole.StorageImage, false, true, 0x0000UL, 0x8000UL, true)]
    [InlineData(ImageRole.StorageImage, false, false, 0x0000UL, 0x8000UL, false)]
    [InlineData(ImageRole.StorageImage, true, true, 0x8000UL, 0x0004UL, false)]
    [InlineData(ImageRole.Texture, true, true, 0x0000UL, 0x0004UL, true)]
    [InlineData(ImageRole.Texture, false, true, 0x0000UL, 0x8000UL, true)]
    [InlineData(ImageRole.Texture, true, true, 0x8000UL, 0x0004UL, false)]
    [InlineData(ImageRole.Texture, true, false, 0x0000UL, 0x4000UL, false)]
    public void ABufferAccessWaitsForTheJoinOfAnImageItsSegmentUsed(ImageRole role, bool formatted, bool written, ulong offset, ulong size, bool waits)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        var harness = presenter.Harness;
        var address = harness.MapBacked(0x10000, ImageCacheTestSupport.ReadWrite);
        var request = ImageCacheTestSupport.LinearRequest(address, 0x4000, Format.R32Uint, GuestPixelFormat.Bits32UInt,
            GuestImageType.Color2D, new Extent3D(64, 64, 1), 1, 4, 1);
        var host = RuntimeHelpers.GetUninitializedObject(PresenterUnderTest.RecordingHostType);
        SetHostField(host, "_worker", true);
        SetHostField(host, "_bufferCache", harness.Cache);
        SetHostField(host, "_presenter", presenter.Instance);
        SetHostField(host, "_segmentStores", new List<(ulong, ulong, bool)>());
        SetHostField(host, "_imageCache", harness.Images);
        presenter.Run(() =>
        {
            var requests = SegmentType.GetField("Requests")!.GetValue(Begin(Activator.CreateInstance(SegmentType, nonPublic: true)!))!;
            var image = harness.Images.FindImage(ref request);
            _ = harness.Cache.ObtainBuffer(address, 0x10000, isWritten: false);
            SetHostField(host, "_buffers", harness.Cache.RefreshSnapshot());
            Assert.Null(Access());
            Assert.Null(Access());
            request.Role = role;
            var add = requests.GetType().GetMethod("AddImageUse")!;
            // An image without guest memory lies under no buffer.
            add.Invoke(requests, [new ResourceSlotIdentifier(7, 1), (CachedImage)RuntimeHelpers.GetUninitializedObject(typeof(CachedImage)), request, null]);
            Assert.Null(Access());
            add.Invoke(requests, [image, harness.Image(image), request, null]);
            Assert.Equal(!waits ? null : role == ImageRole.Texture ? "sampled image overwrite" : "image publication", Access());

            // The next segment takes the emptied lists over.
            requests.GetType().GetMethod("Reset")!.Invoke(requests, null);
            _ = Begin(Activator.CreateInstance(SegmentType, requests)!);
            Assert.Null(Access());

            // The other way round the join would fill the image in front of the write and call it current.
            request.Role = ImageRole.Texture;
            Assert.Equal(written && offset < 0x4000 ? "image over a buffer write" : null, Record.Exception(() => PresenterUnderTest.RecordingHostType
                .GetMethod("AcquireTextureViewForSlice", PresenterUnderTest.InstanceMembers)!.Invoke(host, [image, request]))?.InnerException?.Message);
        });
        harness.Shutdown();

        object Begin(object segment)
        {
            SetHostField(host, "_segment", segment);
            return segment;
        }

        string? Access() => Record.Exception(() =>
        {
            PresenterUnderTest.RecordingHostType.GetMethod("PublishImagesUnderAccess", PresenterUnderTest.InstanceMembers,
                [typeof(bool), typeof(bool), typeof(ulong), typeof(ulong), typeof(bool)])!.Invoke(host, [formatted, written, address + offset, size, true]);
            _ = PresenterUnderTest.RecordingHostType.GetMethod("ObtainBufferRangeForSlice", PresenterUnderTest.InstanceMembers)!
                .Invoke(host, [address + offset, size, written, formatted, formatted && written, false, false]);
        })?.InnerException?.Message;
    }

    // A worker passes a native color clear whose only change would be its registration; the join applies it after every
    // other check, unless the apply would now record a clear.
    [Fact]
    public void JoinAppliesARegistrationOnlyNativeColorClearUnlessItWouldNowClear() => JoinNativeColors(0x20, (presenter, target, identifier, slice, segment, requests) =>
    {
        ((List<(ResourceSlotIdentifier, ImageRequest)>)requests.GetType().GetField("NativeColorEntries")!.GetValue(requests)!).Add((identifier, target));

        // The slice holds a clear code by the join: the segment is refused and the registration stays as it was.
        Assert.False(ValidateSegment(presenter, slice, segment));
        presenter.Harness.Write(target.Description.Metadata.Range.Address, Enumerable.Repeat((byte)0xFF, 4096).ToArray());
        Assert.Equal(NativeColorClearPrediction.RegistrationOnly, presenter.Harness.Images.PredictNativeColorClear(identifier, target));

        Assert.True(ValidateSegment(presenter, slice, segment));
        Assert.Equal(NativeColorClearPrediction.Settled, presenter.Harness.Images.PredictNativeColorClear(identifier, target));
    });

    // The metadata of a surface changed since the recording. An item that used it in another way than the segment noted would refuse the segment. The item
    // that failed is none of its items.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void JoinAsksOnlyForWhatItsOwnItemsUsed(bool failed) => JoinNativeColors(0xFF, (presenter, target, identifier, slice, segment, requests) =>
    {
        var (images, type) = (presenter.Harness.Images, requests.GetType());
        images.ApplyNativeColorClear(identifier, target);
        type.GetField("MetadataGeneration")!.SetValue(requests, images.MetadataGeneration);
        var sampled = target;
        sampled.Role = ImageRole.Texture;
        ((List<ImageSliceUse>)type.GetField("Images")!.GetValue(requests)!).AddRange([new(identifier, presenter.Harness.Image(identifier), target), new(identifier, presenter.Harness.Image(identifier), sampled)]);
        ((List<(ResourceSlotIdentifier, ImageRequest)>)type.GetField("NativeColorUses")!.GetValue(requests)!).Add((identifier, target));
        if (failed) type.GetField("LeftImages")!.SetValue(requests, 1);
        images.TryAbsorbDccFill(target.Description.Metadata.Range.Address, 4096, uint.MaxValue);
        Assert.Equal(failed, ValidateSegment(presenter, slice, segment));
    });

    // A fill in front of the segment left a clear that its worker did not know of. The join makes it in front of the segment, too, but not when something in
    // front of the first item with the surface sees the surface, its keys or the image that lies over them. What the processor read for any item stays as it was.
    [Theory]
    [InlineData("nothing", "nothing", true)]
    [InlineData("nothing", "surface", true)]
    [InlineData("nothing", "addresses", true)]
    [InlineData("nothing", "heap", true)]
    [InlineData("surface", "nothing", false)]
    [InlineData("keys", "nothing", false)]
    [InlineData("addresses", "nothing", false)]
    [InlineData("heap", "nothing", false)]
    [InlineData("nothing", "read bytes", false)]
    [InlineData("another image since", "nothing", false)]
    public void JoinMakesAClearThatNoWorkerKnewOfInFrontOfTheSegment(string front, string behind, bool clears) => JoinNativeColors(0xFF, (presenter, target, identifier, slice, segment, requests) =>
    {
        var (images, cache, type) = (presenter.Harness.Images, presenter.Harness.Cache, requests.GetType());
        var keys = target.Description.Metadata.Range;
        var image = presenter.Harness.Image(identifier);
        images.ApplyNativeColorClear(identifier, target);
        var over = ImageCacheTestSupport.LinearRequest(keys.Address, 4096, Format.R32Uint, GuestPixelFormat.Bits32UInt, GuestImageType.Color2D, new Extent3D(32, 32, 1), 1, 4, 1);
        _ = images.FindImage(ref over);
        type.GetField("LookupGeneration")!.SetValue(requests, images.LookupGeneration);
        type.GetField("MetadataGeneration")!.SetValue(requests, images.MetadataGeneration);
        var heaps = (IList)type.GetField("Heaps")!.GetValue(requests)!;

        void Item(string other)
        {
            presenter.InvokeMethod("MarkItem", requests);
            if (other == "addresses") type.GetField("NeedsBdaTouch")!.SetValue(requests, true);
            else if (other == "heap") heaps.Add(Activator.CreateInstance(heaps.GetType().GetGenericArguments()[0]));
            else if (other is "surface" or "keys")
            {
                var address = other == "keys" ? keys.Address : target.Description.Data.Address;
                ((List<BufferSliceUse>)type.GetField("Buffers")!.GetValue(requests)!).Add(new(address, 8, false, false, false, cache.ObtainBuffer(address, 8, isWritten: false).Buffer));
            }
            else if (other == "read bytes")
            {
                var draw = new AgcExports.DeferredDraw();
                var host = (ICommandStreamHost)presenter.Instance;
                host.BeginWorkerResolve(1, draw.Reads);
                draw.Reads.Add(target.Description.Data.Address, 0u);
                host.EndWorkerResolve();
                var items = (IList)SliceType.GetField("Items")!.GetValue(slice)!;
                var itemType = items.GetType().GetGenericArguments()[0];
                var item = Activator.CreateInstance(itemType, nonPublic: true)!;
                itemType.GetField("Work")!.SetValue(item, draw);
                items.Add(item);
                SegmentType.GetField("Count")!.SetValue(segment, items.Count);
            }
        }

        Item(front);
        Item("nothing");
        ((List<ImageSliceUse>)type.GetField("Images")!.GetValue(requests)!).Add(new(identifier, front == "another image since" ? null! : image, target));
        ((List<(ResourceSlotIdentifier, ImageRequest)>)type.GetField("NativeColorUses")!.GetValue(requests)!).Add((identifier, target));
        Item(behind);
        // The items know what they had in front of them. The join would prepare the heap itself.
        heaps.Clear();

        cache.FillDccMetadata(keys.Address, keys.Size, 0x20202020);
        var rounds = SliceCounter("_validateDeferredSkipped");
        var before = rounds.Total;
        Assert.Equal(clears, ValidateSegment(presenter, slice, segment));
        // The checks run once, behind the clear. Another image ends them early.
        Assert.Equal(before + (front == "another image since" ? 0 : 1), rounds.Total);
        Assert.Equal(clears ? uint.MaxValue : 0x20202020u, presenter.Harness.ReadUInt32(keys.Address));
        Assert.Equal(clears ? NativeColorClearPrediction.Settled : NativeColorClearPrediction.ClearCode, images.PredictNativeColorClear(identifier, target));
    }, (harness, identifier) => Assert.Equal(clears ? [0, 0, 0, 0, 0, 0x3C, 0, 0x3C] : new byte[8], harness.ReadImageBytes(harness.Image(identifier))));

    // A lookup behind a pending write of the keys holds when the last item with the surface has no write of the segment to them in front of it.
    [Theory]
    [InlineData("buffer", false)]
    [InlineData("store", false)]
    [InlineData("copy", false)]
    [InlineData("image", false)]
    [InlineData("buffer", true)]
    [InlineData("store", true)]
    [InlineData("copy", true)]
    [InlineData("image", true)]
    public void JoinAsksOnlyForWritesOfTheKeysInFrontOfTheirLastUse(string writer, bool usedBehind) => JoinNativeColors(0xFF, (presenter, target, identifier, slice, segment, requests) =>
    {
        var (harness, type) = (presenter.Harness, requests.GetType());
        // Others than the ones that the surface has registered.
        var keys = new GuestSpan(target.Description.Metadata.Range.Address + 0x8000, 4096);
        target.Description.Metadata.Range = keys;
        using var cutter = new ShortSliceTests.Cutter(presenter);
        cutter.BindToPresenter();
        presenter.SetField("_segment", segment);
        try
        {
            Use();
            Write();
            if (usedBehind) Use();
            type.GetField("PendingMetadataWriter")!.SetValue(requests, -1L);
            Assert.Equal(!usedBehind, ValidateSegment(presenter, slice, segment));
        }
        finally
        {
            presenter.SetField("_segment", null!);
            presenter.SetField("_commandThread", null!);
        }

        void Use()
        {
            presenter.InvokeMethod("MarkItem", requests);
            Assert.Equal(true, presenter.InvokeMethod("TryDeferPendingColorMetadata", ResourceSlotIdentifier.Invalid, null, target, 0L));
        }

        void Write()
        {
            presenter.InvokeMethod("MarkItem", requests);
            switch (writer)
            {
                case "buffer":
                    ((List<BufferSliceUse>)type.GetField("Buffers")!.GetValue(requests)!).Add(new(keys.Address, 8, true, false, false, harness.Cache.ObtainBuffer(keys.Address, 8, isWritten: false).Buffer));
                    break;
                case "store":
                    var stores = (IList)type.GetField("Stores")!.GetValue(requests)!;
                    stores.Add(Activator.CreateInstance(stores.GetType().GetGenericArguments()[0], keys.Address, 8UL, null));
                    break;
                case "copy":
                    type.GetField("GpuWordCopies")!.SetValue(requests, new List<GuestSpan> { new(keys.Address, 8) });
                    break;
                default:
                    var over = ImageCacheTestSupport.AsColorTarget(ImageCacheTestSupport.LinearRequest(keys.Address, 4096, Format.R32Uint, GuestPixelFormat.Bits32UInt, GuestImageType.Color2D,
                        new Extent3D(32, 32, 1), 1, 4, 1));
                    var image = harness.Images.FindImage(ref over);
                    ((List<ImageSliceUse>)type.GetField("Images")!.GetValue(requests)!).Add(new(image, harness.Image(image), over));
                    type.GetField("LookupGeneration")!.SetValue(requests, harness.Images.LookupGeneration);
                    break;
            }

            type.GetField("BufferSerial")!.SetValue(requests, harness.Cache.RefreshSnapshot().Serial);
        }
    });

    // A surface with fast clear metadata of one value, and an empty segment behind its lookup.
    private void JoinNativeColors(byte keys, Action<PresenterUnderTest, ImageRequest, ResourceSlotIdentifier, object, object, object> join,
        Action<CacheHarness, ResourceSlotIdentifier>? after = null)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        var harness = presenter.Harness;
        var address = harness.MapBacked(0x20000, ImageCacheTestSupport.ReadWrite);
        var metadataAddress = address + 0x10000;
        var target = ImageCacheTestSupport.AsColorTarget(ImageCacheTestSupport.LinearRequest(address, 8, Format.R16G16B16A16Sfloat,
            GuestPixelFormat.Bits16_16_16_16Float, GuestImageType.Color2D, new Extent3D(1, 1, 1), 1, 8, 1));
        target.Description.Metadata.Kind = MetadataKind.Dcc;
        target.Description.Metadata.Range = new GuestSpan(metadataAddress, 4096);
        target.Description.Metadata.NativeColorClear = true;
        target.Description.Metadata.PackedColorClearSupported = true;
        target.Description.Metadata.PackedColorClear = new ClearColorValue(0f, 0f, 1f, 1f);
        harness.Write(metadataAddress, Enumerable.Repeat(keys, 4096).ToArray());
        var identifier = harness.Find(ref target);
        presenter.Run(() =>
        {
            harness.Cache.ObtainBuffer(metadataAddress, 4096, isWritten: false, allowStream: false);
            var slice = Activator.CreateInstance(SliceType, nonPublic: true)!;
            var segment = Activator.CreateInstance(SegmentType, nonPublic: true)!;
            var requests = SegmentType.GetField("Requests")!.GetValue(segment)!;
            var requestsType = requests.GetType();
            requestsType.GetField("BufferSerial")!.SetValue(requests, harness.Cache.RefreshSnapshot().Serial);
            requestsType.GetField("LookupGeneration")!.SetValue(requests, harness.Images.LookupGeneration);
            requestsType.GetField("MetadataGeneration")!.SetValue(requests, harness.Images.MetadataGeneration);
            join(presenter, target, identifier, slice, segment, requests);
        });
        after?.Invoke(harness, identifier);
        harness.Shutdown();
    }

    [Fact]
    public void JoinRegistersASettledNativeColorUseAgainWhenItsRegistrationWasRemoved()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        var harness = presenter.Harness;
        var address = harness.MapBacked(0x20000, ImageCacheTestSupport.ReadWrite);
        var metadataAddress = address + 0x10000;
        var target = ImageCacheTestSupport.AsColorTarget(ImageCacheTestSupport.LinearRequest(address, 8, Format.R16G16B16A16Sfloat,
            GuestPixelFormat.Bits16_16_16_16Float, GuestImageType.Color2D, new Extent3D(1, 1, 1), 1, 8, 1));
        target.Description.Metadata.Kind = MetadataKind.Dcc;
        target.Description.Metadata.Range = new GuestSpan(metadataAddress, 4096);
        target.Description.Metadata.NativeColorClear = true;
        target.Description.Metadata.PackedColorClearSupported = true;
        target.Description.Metadata.PackedColorClear = new ClearColorValue(0f, 0f, 1f, 1f);
        harness.Write(metadataAddress, Enumerable.Repeat((byte)0xFF, 4096).ToArray());
        var identifier = harness.Find(ref target);
        presenter.Run(() =>
        {
            var slice = Activator.CreateInstance(SliceType, nonPublic: true)!;
            var segment = Activator.CreateInstance(SegmentType, nonPublic: true)!;
            var requests = SegmentType.GetField("Requests")!.GetValue(segment)!;
            var requestsType = requests.GetType();
            requestsType.GetField("BufferSerial")!.SetValue(requests, harness.Cache.RefreshSnapshot().Serial);
            requestsType.GetField("LookupGeneration")!.SetValue(requests, harness.Images.LookupGeneration);
            requestsType.GetField("MetadataGeneration")!.SetValue(requests, harness.Images.MetadataGeneration);
            ((List<(ResourceSlotIdentifier, ImageRequest)>)requestsType.GetField("NativeColorUses")!.GetValue(requests)!).Add((identifier, target));

            Assert.Equal(NativeColorClearPrediction.RegistrationOnly, harness.Images.PredictNativeColorClear(identifier, target));

            Assert.True(ValidateSegment(presenter, slice, segment));
            Assert.Equal(NativeColorClearPrediction.Settled, harness.Images.PredictNativeColorClear(identifier, target));
        });
        harness.Shutdown();
    }

    [Fact]
    public void JoinDescribesTheDccOfAnImageAgainUnlessItsKeysNowHoldAClear()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        var harness = presenter.Harness;
        var address = harness.MapBacked(0x20000, ImageCacheTestSupport.ReadWrite);
        var metadataAddress = address + 0x10000;
        var target = ImageCacheTestSupport.AsColorTarget(ImageCacheTestSupport.LinearRequest(address, 8, Format.R16G16B16A16Sfloat,
            GuestPixelFormat.Bits16_16_16_16Float, GuestImageType.Color2D, new Extent3D(1, 1, 1), 1, 8, 1));
        target.Description.Metadata.Kind = MetadataKind.Dcc;
        target.Description.Metadata.Range = new GuestSpan(metadataAddress, 4096);
        target.Description.Metadata.NativeColorClear = true;
        harness.Write(metadataAddress, Enumerable.Repeat((byte)0xFF, 4096).ToArray());
        var identifier = harness.Find(ref target);
        presenter.Run(() =>
        {
            harness.Images.ApplyNativeColorClear(identifier, target);
            var explicitUse = target;
            explicitUse.Description.Metadata.NativeColorClear = false;
            Assert.True(harness.Images.TryFindImageForSlice(ref explicitUse, false, out var found, false, out var redescribes));
            Assert.Equal(identifier, found);
            Assert.True(redescribes);

            var slice = Activator.CreateInstance(SliceType, nonPublic: true)!;
            var segment = Activator.CreateInstance(SegmentType, nonPublic: true)!;
            var requests = SegmentType.GetField("Requests")!.GetValue(segment)!;
            var requestsType = requests.GetType();
            requestsType.GetField("BufferSerial")!.SetValue(requests, harness.Cache.RefreshSnapshot().Serial);
            requestsType.GetField("LookupGeneration")!.SetValue(requests, harness.Images.LookupGeneration);
            requestsType.GetField("MetadataGeneration")!.SetValue(requests, harness.Images.MetadataGeneration);
            ((List<(ResourceSlotIdentifier, ImageRequest, uint)>)requestsType.GetField("DccRedescriptions")!.GetValue(requests)!).Add((identifier, explicitUse, 0u));

            harness.Write(metadataAddress, new byte[4096]);
            Assert.False(ValidateSegment(presenter, slice, segment));
            harness.Write(metadataAddress, Enumerable.Repeat((byte)0xFF, 4096).ToArray());
            Assert.True(ValidateSegment(presenter, slice, segment));
            Assert.True(harness.Images.CompleteLookupIsNoopForSlice(identifier, explicitUse));
        });
        harness.Shutdown();
    }

    [Fact]
    public void JoinLeavesTheKeysToTheLastUseOfTheSlice()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        var harness = presenter.Harness;
        var address = harness.MapBacked(0x20000, ImageCacheTestSupport.ReadWrite);
        var metadataAddress = address + 0x10000;
        var target = ImageCacheTestSupport.AsColorTarget(ImageCacheTestSupport.LinearRequest(address, 8, Format.R16G16B16A16Sfloat,
            GuestPixelFormat.Bits16_16_16_16Float, GuestImageType.Color2D, new Extent3D(1, 1, 1), 1, 8, 1));
        target.Description.Metadata.Kind = MetadataKind.Dcc;
        target.Description.Metadata.Range = new GuestSpan(metadataAddress, 4096);
        target.Description.Metadata.NativeColorClear = true;
        harness.Write(metadataAddress, Enumerable.Repeat((byte)0xFF, 4096).ToArray());
        var identifier = harness.Find(ref target);
        presenter.Run(() =>
        {
            harness.Images.ApplyNativeColorClear(identifier, target);
            var explicitUse = target;
            explicitUse.Description.Metadata.NativeColorClear = false;
            Assert.True(harness.Images.TryFindImageForSlice(ref explicitUse, false, out var found, false, out var redescribes));
            Assert.Equal(identifier, found);
            Assert.True(redescribes);

            var slice = Activator.CreateInstance(SliceType, nonPublic: true)!;
            var segment = Activator.CreateInstance(SegmentType, nonPublic: true)!;
            var requests = SegmentType.GetField("Requests")!.GetValue(segment)!;
            var requestsType = requests.GetType();
            requestsType.GetField("BufferSerial")!.SetValue(requests, harness.Cache.RefreshSnapshot().Serial);
            requestsType.GetField("LookupGeneration")!.SetValue(requests, harness.Images.LookupGeneration);
            requestsType.GetField("MetadataGeneration")!.SetValue(requests, harness.Images.MetadataGeneration);
            requestsType.GetMethod("DescribeDccLast")!.Invoke(requests, [identifier, explicitUse, 0u]);
            requestsType.GetMethod("RestoreNativeDccLast")!.Invoke(requests, [identifier, target]);
            Assert.True(ValidateSegment(presenter, slice, segment));
            Assert.Equal(NativeColorClearPrediction.Settled, harness.Images.PredictNativeColorClear(identifier, target));

            requestsType.GetField("MetadataGeneration")!.SetValue(requests, harness.Images.MetadataGeneration);
            requestsType.GetMethod("DescribeDccLast")!.Invoke(requests, [identifier, explicitUse, 0u]);
            Assert.True(ValidateSegment(presenter, slice, segment));
            Assert.Equal(NativeColorClearPrediction.RegistrationOnly, harness.Images.PredictNativeColorClear(identifier, target));
        });
        harness.Shutdown();
    }

    [Fact]
    public void OnlyAUseThatNamesACmaskReadsTheCmaskOfAnImage()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        var harness = presenter.Harness;
        var address = harness.MapBacked(0x20000, ImageCacheTestSupport.ReadWrite);
        var target = ImageCacheTestSupport.AsColorTarget(ImageCacheTestSupport.LinearRequest(address, 8, Format.R16G16B16A16Sfloat,
            GuestPixelFormat.Bits16_16_16_16Float, GuestImageType.Color2D, new Extent3D(1, 1, 1), 1, 8, 1));
        target.Description.Metadata.Kind = MetadataKind.Cmask;
        target.Description.Metadata.Range = new GuestSpan(address + 0x10000, 4096);
        target.Description.Metadata.NativeColorClear = true;
        harness.Write(address + 0x10000, Enumerable.Repeat((byte)0xFF, 4096).ToArray());
        var identifier = harness.Find(ref target);
        presenter.Run(() =>
        {
            harness.Images.ApplyNativeColorClear(identifier, target);
            var image = harness.Images.PeekImage(identifier)!;
            var plain = target;
            plain.Role = ImageRole.Texture;
            plain.Description.Metadata = default;
            Assert.True(GuestImageCache.ReadsImageMetadata(target, image));
            Assert.False(GuestImageCache.ReadsImageMetadata(plain, image));
        });
        harness.Shutdown();
    }

    [Fact]
    public void JoinRegistersAColorTargetAgainThatItsSliceAlsoUsesExplicitly()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        var harness = presenter.Harness;
        var address = harness.MapBacked(0x20000, ImageCacheTestSupport.ReadWrite);
        var metadataAddress = address + 0x10000;
        var target = ImageCacheTestSupport.AsColorTarget(ImageCacheTestSupport.LinearRequest(address, 8, Format.R16G16B16A16Sfloat,
            GuestPixelFormat.Bits16_16_16_16Float, GuestImageType.Color2D, new Extent3D(1, 1, 1), 1, 8, 1));
        target.Description.Metadata.Kind = MetadataKind.Dcc;
        target.Description.Metadata.Range = new GuestSpan(metadataAddress, 4096);
        target.Description.Metadata.NativeColorClear = true;
        harness.Write(metadataAddress, Enumerable.Repeat((byte)0xFF, 4096).ToArray());
        var identifier = harness.Find(ref target);
        presenter.Run(() =>
        {
            harness.Images.ApplyNativeColorClear(identifier, target);
            var explicitUse = target;
            explicitUse.Description.Metadata.NativeColorClear = false;
            Assert.True(harness.Images.TryFindImageForSlice(ref explicitUse, false, out var found, false, out var redescribes));
            Assert.Equal(identifier, found);
            Assert.True(redescribes);

            var slice = Activator.CreateInstance(SliceType, nonPublic: true)!;
            var segment = Activator.CreateInstance(SegmentType, nonPublic: true)!;
            var requests = SegmentType.GetField("Requests")!.GetValue(segment)!;
            var requestsType = requests.GetType();
            requestsType.GetField("BufferSerial")!.SetValue(requests, harness.Cache.RefreshSnapshot().Serial);
            requestsType.GetField("LookupGeneration")!.SetValue(requests, harness.Images.LookupGeneration);
            requestsType.GetField("MetadataGeneration")!.SetValue(requests, harness.Images.MetadataGeneration);
            var images = (List<ImageSliceUse>)requestsType.GetField("Images")!.GetValue(requests)!;
            var image = harness.Images.PeekImage(identifier)!;
            images.Add(new ImageSliceUse(identifier, image, target));
            images.Add(new ImageSliceUse(identifier, image, explicitUse));
            ((List<(ResourceSlotIdentifier, ImageRequest)>)requestsType.GetField("NativeColorUses")!.GetValue(requests)!).Add((identifier, target));
            harness.Images.RedescribeDcc(identifier, explicitUse);
            requestsType.GetField("MetadataGeneration")!.SetValue(requests, harness.Images.MetadataGeneration);

            Assert.True(ValidateSegment(presenter, slice, segment));
            Assert.Equal(NativeColorClearPrediction.Settled, harness.Images.PredictNativeColorClear(identifier, target));
        });
        harness.Shutdown();
    }

    [Fact]
    public async Task DrainedItemsFinishWhileTheProducerHoldsTheHandoffLock()
    {
        var presenter = RuntimeHelpers.GetUninitializedObject(PresenterUnderTest.PresenterType);
        PresenterUnderTest.PresenterType.GetField("_bufferCache", PresenterUnderTest.InstanceMembers)!.SetValue(
            presenter, PresenterProbeHost.BareCache());
        var type = typeof(VulkanVideoPresenter).GetNestedType("CommandThread", BindingFlags.NonPublic)!;
        var thread = Activator.CreateInstance(type, [presenter, null, null, null, null])!;
        var post = type.GetMethod("Post")!.CreateDelegate<Action<Action, string>>(thread);
        var run = type.GetMethod("RunBatch")!.CreateDelegate<Func<long, int, Action, int>>(thread);
        var gate = type.GetField("_lock", PresenterUnderTest.InstanceMembers)!.GetValue(thread)!;
        var seen = new List<int>();
        void Post(int n) => PresenterUnderTest.AsCommandProducer(thread, () => post(() => seen.Add(n), "test"));
        for (int i = 0; i < 96; i++) Post(i);
        Assert.Equal(32, run(long.MaxValue, 32, static () => { }));

        using var held = new ManualResetEventSlim();
        using var drained = new ManualResetEventSlim();
        var producer = Task.Run(() =>
        {
            bool finished;
            lock (gate)
            {
                held.Set();
                finished = drained.Wait(TimeSpan.FromSeconds(5));
            }
            Post(96);
            return finished;
        });
        try
        {
            Assert.True(held.Wait(TimeSpan.FromSeconds(5)));
            Assert.Equal(64, run(long.MaxValue, 64, static () => { }));
        }
        finally { drained.Set(); }

        Assert.True(await producer);
        Assert.Equal(1, run(long.MaxValue, 64, static () => { }));
        Assert.Equal(Enumerable.Range(0, 97), seen);
    }

    [Fact]
    public void ReadyPresentationYieldsQueuedWorkButShutdownStillDrainsIt()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        var threadType = typeof(VulkanVideoPresenter).GetNestedType("CommandThread", BindingFlags.NonPublic)!;
        var thread = Activator.CreateInstance(threadType,
            presenter.Instance, presenter.GetField<SharpEmu.Libs.Gpu.GpuCommands.CommandStreamQueue>("_commandStream"),
            presenter.Harness.Memory, (Action<AgcExports.DeferredWork>)(_ => { }),
            (Func<SharpEmu.Libs.Gpu.GpuCommands.SliceResult>)(() => SharpEmu.Libs.Gpu.GpuCommands.SliceResult.NoWork))!;
        presenter.SetField("_commandThread", thread);
        presenter.SetField("_betweenCommandItems", (Action)(() => { }));
        var ran = 0;
        var post = threadType.GetMethod("Post")!;
        PresenterUnderTest.AsCommandProducer(thread, () =>
        {
            for (var index = 0; index < 513; index++)
                post.Invoke(thread, [(Action)(() => ran++), "test"]);
        });

        var latest = typeof(VulkanVideoPresenter).GetField("_latestPresentation", BindingFlags.Static | BindingFlags.NonPublic)!;
        var original = latest.GetValue(null);
        var presentationType = typeof(VulkanVideoPresenter).GetNestedType("Presentation", BindingFlags.NonPublic)!;
        try
        {
            latest.SetValue(null, Activator.CreateInstance(presentationType,
                new byte[4], 1u, 1u, 1L, SharpEmu.ShaderCompiler.GuestDrawKind.None, false, 0UL, 0L, false, 0UL, 0UL, null));
            presenter.Run(() =>
            {
                presenter.InvokeMethod("RunCommandStreamSlices", long.MaxValue, true);
                Assert.Equal(0, ran);
                presenter.InvokeMethod("RunCommandStreamSlices", long.MaxValue, false);
                Assert.Equal(513, ran);
            });
        }
        finally
        {
            latest.SetValue(null, original);
            presenter.SetField("_commandThread", null!);
        }
        presenter.Harness.Shutdown();
    }

    [Fact]
    public void WorkerReadValidation_ReusesScratchAndDetectsChangesPastTheStackBuffer()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        var harness = presenter.Harness;
        var address = harness.MapBacked(0x10000, ImageCacheTestSupport.ReadWrite);
        var bytes = new byte[4097];
        bytes[^1] = 42;
        Assert.True(harness.Memory.TryWrite(address, bytes));
        var reads = new SharpEmu.Libs.Gpu.GpuCommands.ResolveReadLog { Publications = -1 };
        reads.Add(address, bytes);
        var ranges = new[] { 0x4000UL, 2UL << 20 }.Select(size => (harness.MapBacked(size, ImageCacheTestSupport.ReadWrite), size)).ToArray();
        var host = (SharpEmu.Libs.Gpu.GpuCommands.ICommandStreamHost)presenter.Instance;
        presenter.Run(() =>
        {
            Assert.True(host.ValidateWorkerReads(reads));
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var index = 0; index < 100; index++)
                Assert.True(host.ValidateWorkerReads(reads));
            Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
            bytes[^1]++;
            Assert.True(harness.Memory.TryWrite(address, bytes));
            Assert.False(host.ValidateWorkerReads(reads));
            bytes[^1]--;
            Assert.True(harness.Memory.TryWrite(address, bytes));
            Assert.True(host.ValidateWorkerReads(reads));

            var written = address + 3 * TrackerLayout.PageBytes;
            _ = harness.Cache.ObtainBuffer(written, 4, isWritten: true, allowStream: false);
            var log = new ResolveReadLog();
            host.BeginWorkerResolve(1, log);
            for (var i = 0; i < 90; i++) log.Add(address, 0u);
            foreach (var word in new[] { written - 2, address, written }) log.Add(word, 0u);
            host.EndWorkerResolve();
            log.Version = -1;
            Assert.False(host.ValidateWorkerReads(log));
            Assert.True(harness.Cache.TryWriteOverGpuBytes(written, new byte[4]));
            Assert.True(host.ValidateWorkerReads(log));
            harness.Write(written, BitConverter.GetBytes(0x10000u));
            Assert.False(host.ValidateWorkerReads(log));

            foreach (var (taken, size) in ranges)
            {
                host.BeginWorkerResolve(1, log = new ResolveReadLog());
                log.Add(taken + size - 4, 0u);
                host.EndWorkerResolve();
                Assert.True(host.ValidateWorkerReads(log));
                _ = harness.Cache.ObtainBuffer(taken, size, isWritten: true, allowStream: false);
                Assert.False(host.ValidateWorkerReads(log));
            }
        });
        harness.Shutdown();
    }

    [Fact]
    public void SegmentImageUsesAndKeptAttachmentsCompareRequestsByValue()
    {
        var image = new ResourceSlotIdentifier(1, 1);
        var request = TracedColorTarget("descriptor");
        var equal = TracedColorTarget(new string("descriptor".AsSpan()));
        var cleared = TracedColorTarget("descriptor");
        cleared.Description.Metadata.DccClearWord = 1;

        var cached = (CachedImage)RuntimeHelpers.GetUninitializedObject(typeof(CachedImage));
        var segment = Activator.CreateInstance(SegmentType, nonPublic: true)!;
        var requests = SegmentType.GetField("Requests")!.GetValue(segment)!;
        var addImage = requests.GetType().GetMethod("AddImage")!;
        foreach (var use in new[] { request, equal, cleared, cleared, request, equal, cleared })
        {
            addImage.Invoke(requests, [new ImageSliceUse(image, cached, use)]);
        }

        Assert.Equal(2, ((List<ImageSliceUse>)requests.GetType().GetField("Images")!.GetValue(requests)!).Count);

        var host = RuntimeHelpers.GetUninitializedObject(PresenterUnderTest.RecordingHostType);
        SetHostField(host, "_attachments", new List<(ResourceSlotIdentifier, ImageRequest, ImageView, CachedImage)> { (image, request, default, null!) });
        Assert.True(KeptAttachment(host, image, equal));
        Assert.False(KeptAttachment(host, image, cleared));
        Assert.False(KeptAttachment(host, new ResourceSlotIdentifier(2, 1), equal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OrdinaryImageMetadataNeedsNoCacheOrSegment(bool worker)
    {
        var type = PresenterUnderTest.RecordingHostType;
        var host = RuntimeHelpers.GetUninitializedObject(type);
        SetHostField(host, "_worker", worker);
        var request = TracedColorTarget("ordinary");
        Assert.False(request.Description.Metadata.NativeColorClear);
        type.GetMethod("SynchronizeColorMetadata", PresenterUnderTest.InstanceMembers)!.Invoke(host, [request]);
        type.GetMethod("ApplyNativeColorClear", PresenterUnderTest.InstanceMembers)!.Invoke(host, [new ResourceSlotIdentifier(1, 1), request]);
    }

    [Fact]
    public void WarmImageUsesKeepDistinctOwnersAcrossMemoHitsAndReset()
    {
        var segment = Activator.CreateInstance(SegmentType, nonPublic: true)!;
        var requests = SegmentType.GetField("Requests")!.GetValue(segment)!;
        var type = requests.GetType();
        var add = type.GetMethod("AddImageUse")!;
        var uses = (List<ImageSliceUse>)type.GetField("Images")!.GetValue(requests)!;
        var slot = new ResourceSlotIdentifier(3, 1);
        var request = TracedColorTarget("descriptor");
        var first = (CachedImage)RuntimeHelpers.GetUninitializedObject(typeof(CachedImage));
        var second = (CachedImage)RuntimeHelpers.GetUninitializedObject(typeof(CachedImage));

        foreach (var owner in new[] { first, second, first, second })
            add.Invoke(requests, [slot, owner, request, null]);
        Assert.Equal(new[] { first, second }, uses.Select(use => use.Expected));
        type.GetMethod("Reset")!.Invoke(requests, null);
        add.Invoke(requests, [slot, second, request, null]);
        Assert.Same(second, Assert.Single(uses).Expected);
    }

    private static ImageRequest TracedColorTarget(string descriptor) =>
        new(CachedImageTests.Color2D(16, 16), ImageViewDescription.Default, ImageRole.ColorTarget) { TraceTextureDescriptor = descriptor };

    private static bool KeptAttachment(object host, ResourceSlotIdentifier image, ImageRequest request) =>
        (bool)PresenterUnderTest.RecordingHostType.GetMethod("TryKeptAttachment", PresenterUnderTest.InstanceMembers)!
            .Invoke(host, [image, request, null, null])!;

    private static void SetHostField(object host, string name, object value) =>
        PresenterUnderTest.RecordingHostType.GetField(name, PresenterUnderTest.InstanceMembers)!.SetValue(host, value);

    private static ThreadCounter HostCounter(string name) =>
        (ThreadCounter)PresenterUnderTest.RecordingHostType.GetField(name, BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;

    private static GpuBuffer ObtainForSlice(object host, ulong address)
    {
        var obtained = (ValueTuple<GpuBuffer, ulong>)PresenterUnderTest.RecordingHostType.GetMethod("ObtainBufferForSlice", PresenterUnderTest.InstanceMembers)!
            .Invoke(host, [address, 4UL, true, false, false])!;
        Assert.Equal(obtained.Item1.Offset(address), obtained.Item2);
        return obtained.Item1;
    }

    private static readonly Type SliceType = typeof(VulkanVideoPresenter).GetNestedType("RenderSlice", BindingFlags.NonPublic)!;
    private static readonly Type SegmentType = typeof(VulkanVideoPresenter).GetNestedType("SliceSegment", BindingFlags.NonPublic)!;

    private static ThreadCounter SliceCounter(string name) =>
        (ThreadCounter)typeof(VulkanVideoPresenter).GetField(name, BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;

    private static PendingGpuWrites SetUpArenaCommandThread(PresenterUnderTest presenter)
    {
        var streamHost = (ICommandStreamHost)presenter.Instance;
        var memory = presenter.Harness.Memory;
        var translation = AgcExports.CreateCommandStreamTranslation(memory, streamHost);
        presenter.SetField("_translation", translation);
        var threadType = typeof(VulkanVideoPresenter).GetNestedType("CommandThread", BindingFlags.NonPublic)!;
        var thread = Activator.CreateInstance(threadType, presenter.Instance, presenter.GetField<CommandStreamQueue>("_commandStream"),
            memory, (Action<AgcExports.DeferredWork>)(_ => { }), (Func<SliceResult>)(() => SliceResult.NoWork))!;
        presenter.SetField("_commandThread", thread);
        return translation.PendingWrites!;
    }

    private static object NewArenaRecordingHost(PresenterUnderTest presenter, object segment, BufferSnapshot snapshot, SliceArena arena)
    {
        var host = RuntimeHelpers.GetUninitializedObject(PresenterUnderTest.RecordingHostType);
        SetHostField(host, "_worker", true);
        SetHostField(host, "_presenter", presenter.Instance);
        SetHostField(host, "_bufferCache", presenter.Harness.Cache);
        SetHostField(host, "_buffers", snapshot);
        SetHostField(host, "_segment", segment);
        SetHostField(host, "_arena", arena);
        SetHostField(host, "_itemSequence", 2L);
        return host;
    }

    private static GpuBuffer ObtainArenaRead(object host, ulong address, ulong size) =>
        ((ValueTuple<GpuBuffer, ulong>)PresenterUnderTest.RecordingHostType.GetMethod("ObtainBufferForSlice", PresenterUnderTest.InstanceMembers)!
            .Invoke(host, [address, size, false, false, false])!).Item1;

    private static (object Slice, object Segment) NewSegment(PresenterUnderTest presenter, long bufferSerial, BufferSliceUse? use = null)
    {
        var slice = Activator.CreateInstance(SliceType, nonPublic: true)!;
        var segment = Activator.CreateInstance(SegmentType, nonPublic: true)!;
        var requests = SegmentType.GetField("Requests")!.GetValue(segment)!;
        var requestsType = requests.GetType();
        requestsType.GetField("BufferSerial")!.SetValue(requests, bufferSerial);
        requestsType.GetField("LookupGeneration")!.SetValue(requests, presenter.Harness.Images.LookupGeneration);
        requestsType.GetField("MetadataGeneration")!.SetValue(requests, presenter.Harness.Images.MetadataGeneration);
        if (use is { } bufferUse)
        {
            ((List<BufferSliceUse>)requestsType.GetField("Buffers")!.GetValue(requests)!).Add(bufferUse);
        }
        return (slice, segment);
    }

    private static bool ValidateSegment(PresenterUnderTest presenter, object slice, object segment) =>
        (bool)PresenterUnderTest.PresenterType.GetMethod("ValidateSegment", PresenterUnderTest.InstanceMembers)!.Invoke(presenter.Instance, [slice, segment])!;
}
