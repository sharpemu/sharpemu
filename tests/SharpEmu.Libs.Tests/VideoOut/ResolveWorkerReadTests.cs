// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Reflection;
using System.Runtime.CompilerServices;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Agc;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.GpuCommands.Registers;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Rendering;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Vulkan;
using SharpEmu.Libs.Tests.Memory.GpuMemory;
using SharpEmu.Libs.VideoOut;
using Xunit;

namespace SharpEmu.Libs.Tests.VideoOut;

[Collection(SchedulingStateCollection.Name)]
public sealed class ResolveWorkerReadTests : IClassFixture<HeadlessVulkanFixture>
{
    private readonly HeadlessVulkan? _vulkan;

    public ResolveWorkerReadTests(HeadlessVulkanFixture fixture) => _vulkan = fixture.Vulkan;

    // A render worker records draws whose resolve met arguments an earlier GPU write still owned once these have landed, or once
    // the report of the write shows that guest memory still has them. The render thread runs them when that takes too long.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public void ADrawRecordsOnceTheGpuWrittenBytesItReadsHaveLanded(bool landed, bool reported = false)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        var address = presenter.Harness.MapBacked(0x10000, ImageCacheTestSupport.ReadWrite);
        var host = (ICommandStreamHost)presenter.Instance;
        var translation = AgcExports.CreateCommandStreamTranslation(host.Memory, host);
        presenter.SetField("_translation", translation);
        // The CPU reads the arguments of an indirect quad list. A draw of no vertices needs no programs.
        var banks = new RegisterBanks(static message => new InvalidOperationException(message));
        banks.UserConfig.PrimitiveType = (uint)GuestPrimitiveType.QuadListLegacy;
        var inline = 0;
        presenter.Run(() =>
        {
            using var cutter = new ShortSliceTests.Cutter(presenter, record: work =>
            {
                inline++;
                translation.RunDeferred(work);
            });
            cutter.BindToPresenter();
            var cache = presenter.Harness.Cache;
            var (buffer, offset) = cache.ObtainBuffer(address, 16, isWritten: true);
            buffer.Fill(offset, 16, 0);
            if (reported)
            {
                Assert.True(cache.TryWriteOverGpuBytes(address, new byte[16]));
                cache.ObtainBuffer(address, 0x8000, isWritten: true, reportsPages: true);
            }

            for (var sequence = 1; sequence <= 8; sequence++)
            {
                var draw = new AgcExports.DeferredDraw
                {
                    Sequence = sequence, Banks = banks,
                    AutoArguments = new DrawAutoArguments(0, 0, 0, 0, 0, 0, DrawOffsetSource.IndirectArguments, IndirectArgumentsAddress: address),
                };
                host.BeginWorkerResolve(sequence, draw.Reads);
                draw.SerialReason = Assert.Throws<SerialResolveRequiredException>(() => host.TryReadGuest(address, new byte[16])).Message;
                host.EndWorkerResolve();
                draw.Done.Set();
                cutter.Add(draw);
            }

            if (landed && !reported) Assert.True(cache.DownloadToCpu(address, 16));
            if (landed && reported)
            {
                presenter.Harness.Scheduler.Finish();
                cache.PumpEagerReadbacks();
                Assert.True(cache.HasGpuDirtyPages(address, 16));
            }

            // Packets wait for a queued store through a device address. Tables do not: a page that had such a store is never taken for equal.
            if (reported) translation.PendingWrites!.Mark(0, 1, 100, PendingWriteKind.Unplaced);
            cutter.AsProducer(() => Assert.Equal((landed && !reported, landed),
                (!host.HasGpuWrittenCommandData(address, 16), ((IShaderPipelineHost)host).TryPeekResidentGuestBytes(address, new byte[16]))));
            cutter.AsProducer(host.FlushSlice);
            Assert.True(Assert.Single(cutter.Cut()).Done.Wait(TimeSpan.FromSeconds(10)));
            Assert.Equal((9, landed ? 0 : 8), (cutter.Run(), inline));
            presenter.SetField("_commandThread", null!);
        });
        presenter.Harness.Shutdown();
    }

    // The clean read of a resource is refused while the GPU has the page. The plain read in front of it brings the window back, also when
    // guest memory has its bytes already.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AResourceReadBringsTheWindowBackForTheCleanReadBehindIt(bool ahead)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        var address = presenter.Harness.MapBacked(0x10000, ImageCacheTestSupport.ReadWrite);
        var host = (ICommandStreamHost)presenter.Instance;
        var shader = (IShaderPipelineHost)host;
        presenter.SetField("_translation", AgcExports.CreateCommandStreamTranslation(host.Memory, host));
        presenter.Run(() =>
        {
            using var cutter = new ShortSliceTests.Cutter(presenter, record: static _ => { });
            cutter.BindToPresenter();
            var cache = presenter.Harness.Cache;
            cache.ObtainBuffer(address, 0x2000, isWritten: true);
            Assert.True(cache.TryWriteOverGpuBytes(address, new byte[0x1000]));
            cache.ObtainBuffer(address, 0x2000, isWritten: true, reportsPages: true);
            presenter.Harness.Scheduler.Finish();
            cache.PumpEagerReadbacks();
            Assert.Equal((true, false, true), (cache.HasGpuDirtyPages(address, 16), cache.HasNewerBytes(address, 0x1000), cache.HasNewerBytes(address + 0x1000, 16)));
            host.BeginWorkerResolve(1, new ResolveReadLog());
            Assert.Equal((true, false), (shader.TryReadCleanGuestWord(address, out _), shader.TryReadCleanGuestWord(address + 0x1000, out _)));
            host.EndWorkerResolve();
            void Read()
            {
                Assert.True(shader.TryReadResidentGuestBytes(address, new byte[16], clean: false) || shader.TryReadGuestWord(address, out _));
                Assert.True(shader.TryReadCleanGuestWord(address, out _));
                Assert.True(shader.TryReadCleanGuestWord(address + 0x1000, out _));
            }

            if (ahead) cutter.AsProducer(Read);
            else Read();
            presenter.SetField("_commandThread", null!);
        });
        presenter.Harness.Shutdown();
    }

    // The stream's own thread takes equal pages without the render thread. Its resource reads still get the window whole.
    [Fact]
    public void AResourceReadOnTheStreamsOwnThreadTakesTheWholeWindow()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        var address = presenter.Harness.MapBacked(0x10000, ImageCacheTestSupport.ReadWrite);
        var host = (ICommandStreamHost)presenter.Instance;
        var shader = (IShaderPipelineHost)host;
        presenter.SetField("_translation", AgcExports.CreateCommandStreamTranslation(host.Memory, host));
        presenter.Run(() =>
        {
            using var cutter = new ShortSliceTests.Cutter(presenter, record: static _ => { });
            cutter.BindToPresenter();
            var cache = presenter.Harness.Cache;
            cache.ObtainBuffer(address, 0x2000, isWritten: true);
            Assert.True(cache.TryWriteOverGpuBytes(address, new byte[0x1000]));
            cache.ObtainBuffer(address, 0x2000, isWritten: true, reportsPages: true);
            presenter.Harness.Scheduler.Finish();
            cache.PumpEagerReadbacks();
            Assert.Equal((true, false, true), (cache.HasGpuDirtyPages(address, 16), cache.HasNewerBytes(address, 16), cache.HasNewerBytes(address + 0x1000, 16)));
            var stream = Task.Run(() => cutter.AsProducer(() =>
            {
                Assert.True(shader.TryReadGuestWord(address, out _));
                Assert.True(shader.TryReadCleanGuestWord(address + 0x1000, out _));
            }));
            cutter.RunUntilDone(stream, presenter.Harness.Worker.Relay.RunPendingCommands);
            presenter.SetField("_commandThread", null!);
        });
        presenter.Harness.Shutdown();
    }

    // A write of the command stream landed: guest memory has the word, but the GPU keeps its page for the bytes around it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AReadThatNobodyRepeatsTakesThePageOfItsWordFromTheGpu(bool ahead)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        var address = presenter.Harness.MapBacked(0x10000, ImageCacheTestSupport.ReadWrite);
        var host = (ICommandStreamHost)presenter.Instance;
        var shader = (IShaderPipelineHost)host;
        presenter.SetField("_translation", AgcExports.CreateCommandStreamTranslation(host.Memory, host));
        presenter.Run(() =>
        {
            using var cutter = new ShortSliceTests.Cutter(presenter, record: static _ => { });
            cutter.BindToPresenter();
            var cache = presenter.Harness.Cache;
            cache.ObtainBuffer(address, 0x1000, isWritten: true);
            Assert.True(cache.TryWriteOverGpuBytes(address, [7, 0, 0, 0]));
            void Read()
            {
                Assert.True(shader.TryReadGuestWord(address, out _));
                Assert.False(shader.TryReadCleanGuestWord(address, out _));
                Assert.True(shader.TryReadBackGuestWord(address, out var word));
                Assert.Equal(7u, word);
            }

            if (ahead) cutter.RunUntilDone(Task.Run(() => cutter.AsProducer(Read)));
            else Read();
            presenter.SetField("_commandThread", null!);
        });
        presenter.Harness.Shutdown();
    }

    // A compute ticket's take checks again only the reads its worker logged, so a read the worker cannot serve refuses the
    // ticket; a draw's worker still reports the failed read to the resource materializer.
    [Fact]
    public void AReadAWorkerCannotServeRefusesATicketButNotADraw()
    {
        if (_vulkan is null || !OperatingSystem.IsWindows())
            return;

        using var presenter = new PresenterUnderTest(_vulkan);
        var (first, granule, _) = presenter.Harness.MapBackedSandwich();
        var hole = first + granule;
        var host = (ICommandStreamHost)presenter.Instance;
        var reader = (IShaderPipelineHost)presenter.Instance;

        var drawReads = new ResolveReadLog();
        host.BeginWorkerResolve(5, drawReads);
        try
        {
            Assert.False(reader.TryReadGuestWord(hole, out _));
        }
        finally
        {
            host.EndWorkerResolve();
        }

        var ticketReads = new ResolveReadLog();
        host.BeginWorkerResolve(long.MaxValue, ticketReads);
        try
        {
            var refusal = Assert.Throws<SerialResolveRequiredException>(() => reader.TryReadGuestWord(hole, out _));
            Assert.Equal("ticket read unreadable", refusal.Message);
        }
        finally
        {
            host.EndWorkerResolve();
        }

        Assert.Equal(0, drawReads.Count);
        Assert.Equal(0, ticketReads.Count);
    }

    // A render worker that claims a draw refuses a read that a resolve worker reports to the shader's resources. The resolve worker takes the draw back
    // while it is still queued there; once it has passed the draw by, the render worker resolves it the same way, and the render thread has no part in it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ADrawTheResolveWorkerPassedByIsStillResolvedAheadOfTheStream(bool passedBy)
    {
        if (_vulkan is null || !OperatingSystem.IsWindows())
            return;

        using var presenter = new PresenterUnderTest(_vulkan);
        var (first, granule, _) = presenter.Harness.MapBackedSandwich();
        var reader = (IShaderPipelineHost)presenter.Instance;
        var host = (ICommandStreamHost)presenter.Instance;
        var translation = AgcExports.CreateCommandStreamTranslation(host.Memory, host);
        const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
        var resolver = new AgcExports.CommandStreamTranslation.SliceResolver();
        var sink = (IResolvedCommandSink)typeof(AgcExports.CommandStreamTranslation.SliceResolver).GetField("_sink", hidden)!.GetValue(resolver)!;
        var pipelines = new FakePipelineProvider { ReadsForGraphics = () => Assert.False(reader.TryReadGuestWord(first + granule, out _)) };
        typeof(AgcExports.CommandStreamTranslation.SliceResolver).GetField("_executor", hidden)!.SetValue(resolver,
            new RenderExecutor(new RecordingRenderHost(), pipelines, sink, new PendingGpuWrites(), new RecordPool()));
        var draw = new AgcExports.DeferredDraw { Sequence = 5, Banks = RenderExecutorFixtures.Banks(), AutoArguments = RenderExecutorFixtures.Auto(3) };
        draw.Offer();
        Assert.True(draw.TryClaim());
        if (passedBy) Assert.Equal(AgcExports.DeferredDraw.QueueAction.Skip, draw.Dequeue());

        resolver.Resolve(translation, draw);

        Assert.Null(draw.SerialReason);
        Assert.Equal((passedBy, passedBy), (draw.Done.IsSet, draw.Record is not null));
        if (!passedBy) Assert.Equal(AgcExports.DeferredDraw.QueueAction.Resolve, draw.Dequeue());
    }

    // A remembered page serves later reads without the per-run publication check, so a page with a publication pending
    // anywhere on it is not remembered: a later read of the published range still sends the draw to the stream.
    [Fact]
    public void APageWithAPendingPublicationIsNotRememberedForDirectReads()
    {
        if (_vulkan is null || !OperatingSystem.IsWindows())
            return;

        using var presenter = new PresenterUnderTest(_vulkan);
        var harness = presenter.Harness;
        var address = harness.MapBacked(0x10000, ImageCacheTestSupport.ReadWrite);
        var contents = Enumerable.Range(0, 0x1000).Select(index => (byte)(index * 7)).ToArray();
        Assert.True(harness.Memory.TryWrite(address, contents));
        var threadType = typeof(VulkanVideoPresenter).GetNestedType("CommandThread", BindingFlags.NonPublic)!;
        presenter.SetField("_commandThread", Activator.CreateInstance(threadType,
            presenter.Instance, presenter.GetField<CommandStreamQueue>("_commandStream"), harness.Memory, (Action<AgcExports.DeferredWork>)(_ => { }),
            (Func<SliceResult>)(() => SliceResult.NoWork))!);
        presenter.SetField("_translation", RuntimeHelpers.GetUninitializedObject(typeof(AgcExports.CommandStreamTranslation)));
        var host = (ICommandStreamHost)presenter.Instance;
        var reader = (IShaderPipelineHost)presenter.Instance;
        var bytes = new byte[4];

        host.BeginWorkerResolve(5, new ResolveReadLog());
        try
        {
            Assert.True(reader.TryReadResidentGuestBytes(address + 0x40, bytes, false));
        }
        finally
        {
            host.EndWorkerResolve();
        }

        var pending = presenter.GetField<PendingGuestPublications>("_guestPublications");
        pending.AddWrite(33, address + 0x800, 4);
        var reads = new ResolveReadLog();
        host.BeginWorkerResolve(6, reads);
        try
        {
            Assert.True(reader.TryReadResidentGuestBytes(address + 0x40, bytes, false));
            Assert.Equal(contents.AsSpan(0x40, 4).ToArray(), bytes);
            var refusal = Assert.Throws<SerialResolveRequiredException>(() => reader.TryReadResidentGuestBytes(address + 0x800, bytes, false));
            Assert.Equal("pending publication read", refusal.Message);
        }
        finally
        {
            host.EndWorkerResolve();
        }

        Assert.Equal(1, reads.Count);
        presenter.SetField("_commandThread", null!);
        harness.Shutdown();
    }

    [Fact]
    public void AHostWriteWithoutAVersionRefusesTheWorkerReadsItChanged()
    {
        if (_vulkan is null || !OperatingSystem.IsWindows())
            return;

        using var presenter = new PresenterUnderTest(_vulkan);
        var address = StartCleanReads(presenter);
        var reads = ReadOnWorker(presenter, 5, address + 0x40, out _);
        Assert.True(((ICommandStreamHost)presenter.Instance).ValidateWorkerReads(reads));

        presenter.Harness.Cache.WriteHostMemory(address + 0x40, BitConverter.GetBytes(0xA5A5A5A5u));

        Assert.False(((ICommandStreamHost)presenter.Instance).ValidateWorkerReads(reads));
        StopCleanReads(presenter);
    }

    // A repeated draw takes the record of the draw before it, with the reads of that one: a host write since then counts for both.
    [Fact]
    public void ARepeatedDrawIsRefusedAfterAHostWriteSinceTheReadsItTakes()
    {
        if (_vulkan is null || !OperatingSystem.IsWindows())
            return;

        using var presenter = new PresenterUnderTest(_vulkan);
        var address = StartCleanReads(presenter);
        var host = (ICommandStreamHost)presenter.Instance;
        var translation = presenter.GetField<AgcExports.CommandStreamTranslation>("_translation");
        const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        translation.GetType().GetField("_host", hidden)!.SetValue(translation, host);
        var poolType = translation.GetType().GetNestedType("ResolvePool", BindingFlags.NonPublic)!;
        var workerType = poolType.GetNestedType("Worker", BindingFlags.NonPublic)!;
        var pool = RuntimeHelpers.GetUninitializedObject(poolType);
        poolType.GetField("_owner", hidden)!.SetValue(pool, translation);
        var worker = Activator.CreateInstance(workerType)!;
        var sink = workerType.GetField("Sink")!.GetValue(worker)!;
        var pipelines = new FakePipelineProvider { Graphics = RenderExecutorFixtures.Programs(vertexBuffers: [new(RenderExecutorFixtures.VertexBase, 16, 4)]) };
        var executor = new RenderExecutor(new RecordingRenderHost(), pipelines, (IResolvedCommandSink)sink, new PendingGpuWrites(), new RecordPool());
        workerType.GetField("Executor")!.SetValue(worker, executor);
        var banks = RenderExecutorFixtures.Banks();
        var arguments = RenderExecutorFixtures.Indexed(40, source: DrawOffsetSource.IndirectArguments) with { IndirectArgumentsAddress = RecordingRenderHost.MemoryBase };
        executor.DrawIndexed(7, banks, arguments);
        ((ResolvedDraw)workerType.GetField("Template")!.GetValue(worker)!).CopyFrom((ResolvedDraw)sink.GetType().GetField("Draw")!.GetValue(sink)!);
        ((ResolveReadLog)workerType.GetField("TemplateReads")!.GetValue(worker)!).CopyFrom(ReadOnWorker(presenter, 5, address + 0x40, out _));

        bool Repeat(long sequence)
        {
            var draw = new AgcExports.DeferredDraw { Sequence = sequence, Banks = banks, Indexed = true, IndexedArguments = arguments };
            Assert.True((bool)poolType.GetMethod("TryRepeat", hidden)!.Invoke(pool, [worker, draw])!);
            Assert.Equal(1, draw.Reads.Count);
            return host.ValidateWorkerReads(draw.Reads);
        }

        Assert.True(Repeat(6));
        presenter.Harness.Cache.WriteHostMemory(address + 0x40, BitConverter.GetBytes(0xA5A5A5A5u));
        Assert.False(Repeat(7));
        StopCleanReads(presenter);
    }

    [Fact]
    public void AHostWriteElsewhereKeepsTheWorkerReads()
    {
        if (_vulkan is null || !OperatingSystem.IsWindows())
            return;

        using var presenter = new PresenterUnderTest(_vulkan);
        var address = StartCleanReads(presenter);
        var other = presenter.Harness.MapBacked(0x10000, ImageCacheTestSupport.ReadWrite);
        var reads = ReadOnWorker(presenter, 5, address + 0x40, out _);

        presenter.Harness.Cache.WriteHostMemory(other + 0x40, BitConverter.GetBytes(0xA5A5A5A5u));

        Assert.True(((ICommandStreamHost)presenter.Instance).ValidateWorkerReads(reads));
        StopCleanReads(presenter);
    }

    [Fact]
    public void ResolveReadsAreSkippedUpToTheFirstTouchedPage()
    {
        using var guard = new PageGuard(new RecordingAddressSpace());
        var tracker = new GuestPageTracker(guard);
        const ulong address = 0x10000;
        var publications = new PendingGuestPublications();
        var hostWrites = new HostWriteStamps();
        var gpuChanges = new HostWriteStamps();
        var reads = new ResolveReadLog();
        foreach (var offset in new ulong[] { 0x40, 0x80, 0x1040, 0x2040, 0x2080 }) reads.Add(address + offset, 7u);
        int Skipped(int start = 0) => reads.SkipUntouchedPages(start, publications, hostWrites, gpuChanges, tracker);
        Assert.Equal(5, Skipped());

        var entry = publications.Add(0, address + 0x2800, 4);
        Assert.Equal(3, Skipped());
        reads.Publications = publications.Ordinal;
        Assert.Equal(3, Skipped());
        publications.Publish(entry, static () => { });
        Assert.Equal(5, Skipped());
        reads.Publications--;
        Assert.Equal(3, Skipped());
        reads.Publications = publications.Ordinal;

        hostWrites.Note(address + 0x100, 4);
        Assert.Equal(0, Skipped());
        reads.HostWrites = hostWrites.Ordinal;
        Assert.Equal(5, Skipped());

        tracker.ForEachUploadRange(address + 0x1000, 4, true, static (_, _) => { }, static () => { });
        gpuChanges.Note(address + 0x1000, 4);
        tracker.ClearGpuDirtyPages(address + 0x1000, 0x1000);
        tracker.UntrackMemory(address + 0x1000, 0x1000);
        Assert.Equal(2, Skipped());
        // The last read starts on a clean page but ends on the page of a new publication.
        reads.Add(address + 0x3040, 7u);
        reads.Add(address + 0x3FFC, stackalloc byte[8]);
        publications.Add(0, address + 0x4000, 4);
        Assert.Equal(6, Skipped(3));
    }

    private static ulong StartCleanReads(PresenterUnderTest presenter)
    {
        var harness = presenter.Harness;
        var address = harness.MapBacked(0x10000, ImageCacheTestSupport.ReadWrite);
        Assert.True(harness.Memory.TryWrite(address, Enumerable.Range(0, 0x1000).Select(index => (byte)(index * 7)).ToArray()));
        var threadType = typeof(VulkanVideoPresenter).GetNestedType("CommandThread", BindingFlags.NonPublic)!;
        presenter.SetField("_commandThread", Activator.CreateInstance(threadType,
            presenter.Instance, presenter.GetField<CommandStreamQueue>("_commandStream"), harness.Memory, (Action<AgcExports.DeferredWork>)(_ => { }),
            (Func<SliceResult>)(() => SliceResult.NoWork))!);
        presenter.SetField("_translation", RuntimeHelpers.GetUninitializedObject(typeof(AgcExports.CommandStreamTranslation)));
        return address;
    }

    private static void StopCleanReads(PresenterUnderTest presenter)
    {
        presenter.SetField("_commandThread", null!);
        presenter.Harness.Shutdown();
    }

    private static ResolveReadLog ReadOnWorker(PresenterUnderTest presenter, long sequence, ulong address, out byte[] bytes)
    {
        var host = (ICommandStreamHost)presenter.Instance;
        var reads = new ResolveReadLog();
        bytes = new byte[4];
        host.BeginWorkerResolve(sequence, reads);
        try
        {
            Assert.True(((IShaderPipelineHost)presenter.Instance).TryReadResidentGuestBytes(address, bytes, false));
        }
        finally
        {
            host.EndWorkerResolve();
        }

        return reads;
    }
}
