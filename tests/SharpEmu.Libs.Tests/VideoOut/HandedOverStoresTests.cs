// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Reflection;
using System.Runtime.InteropServices;
using SharpEmu.HLE;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Agc;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.Libs.Gpu.Vulkan;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Vulkan;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;

namespace SharpEmu.Libs.Tests.VideoOut;

[Collection(SchedulingStateCollection.Name)]
public sealed class HandedOverStoresTests(HeadlessVulkanFixture fixture) : IClassFixture<HeadlessVulkanFixture>, IEndOfPipeSink, IFlipSubmitter
{
    private const ulong Millisecond = EndOfPipe.ReferenceClockFrequency / 1000;
    private const uint Untouched = 0xEEEE_EEEE;
    private const ulong Range = 0x40;
    private Stage _stage = null!;
    private ulong _seenByInterrupt;

    private sealed class Stage(PresenterUnderTest presenter, EndOfPipeClock clock, ulong label)
    {
        internal readonly PresenterUnderTest Presenter = presenter;
        internal readonly EndOfPipeClock Clock = clock;
        internal readonly ulong Label = label;
        internal readonly ICommandStreamHost Host = (ICommandStreamHost)presenter.Instance;
        internal readonly GpuCommandInterpreter Parser = new((ICommandStreamHost)presenter.Instance, 0, 0);

        internal GuestBufferCache Cache => Presenter.Harness.Cache;
        internal SubmissionScheduler Scheduler => Presenter.Harness.Scheduler;
        internal PendingGuestPublications Pending => Presenter.GetField<PendingGuestPublications>("_guestPublications");

        internal uint Raw(ulong offset) => BitConverter.ToUInt32(Presenter.Harness.ReadBacking(Label + offset, 4));
        internal ulong RawTime(ulong offset) => BitConverter.ToUInt64(Presenter.Harness.ReadBacking(Label + offset, 8));

        internal uint[] GuestWords(ulong offset, int count)
        {
            Assert.True(Cache.TrySynchronizeCpuRead(Label + offset, (ulong)count * 4));
            return MemoryMarshal.Cast<byte, uint>(Presenter.Harness.ReadBacking(Label + offset, count * 4)).ToArray();
        }

        internal (GpuBuffer Buffer, ulong Offset) Bind(bool isWritten, ulong offset = 0, ulong size = Range, bool allowStream = true) =>
            Cache.ObtainBuffer(Label + offset, size, isWritten, allowStream: allowStream);

        internal uint[] Seen((GpuBuffer Buffer, ulong Offset) bound, int count) =>
            MemoryMarshal.Cast<byte, uint>(Presenter.Harness.ReadBackOnWorker(bound.Buffer, bound.Offset, (ulong)count * 4)).ToArray();

        internal void Time(ulong offset, bool withInterrupt = false) => Parser.WriteEndOfPipe(true, 0, 0, 4, 0, 5, 4, Label + offset, 0, withInterrupt ? 2u : 0u, 0);
        internal void Store(ulong offset, uint value) => Parser.WriteEndOfPipe(true, 0, 0, 4, 0, 5, 1, Label + offset, value, 0, 0);

        internal void TellOfReader(ulong offset)
        {
            Time(offset);
            _ = Bind(false, offset, 8);
            Complete();
        }

        internal void KeepQueueBusy() =>
            Assert.True(Host.TryDeferEndOfPipe(0, new EndOfPipeWrite(EndOfPipeWriteKind.Write32, 1, Label + 0x8000, 1, WaitForGpu: true)));

        internal void Complete()
        {
            Scheduler.Finish();
            Scheduler.RunCompletedOperations();
            Assert.Equal(0, Pending.Count);
        }
    }

    private static ulong Joined(ReadOnlySpan<uint> words, int first = 0) => words[first] | (ulong)words[first + 1] << 32;

    private static ulong Later()
    {
        Thread.Sleep(3);
        return EndOfPipe.ReadReferenceClock();
    }

    [Theory]
    [InlineData(false, true, false)]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, true, true)]
    [InlineData(false, false, true)]
    [InlineData(true, true, true)]
    public void AProgramFindsTheTimeAtWhichTheGpuGotThereWithoutWaitingForIt(bool isWritten, bool allowStream, bool queueIsBusy) => Run(stage =>
    {
        stage.TellOfReader(0);
        if (queueIsBusy) stage.KeepQueueBusy();
        var before = stage.RawTime(0);
        stage.Time(0);
        var known = stage.RawTime(0);
        Assert.Equal(queueIsBusy, before == known);
        var submitted = Later();
        var tick = stage.Scheduler.CurrentTick;
        var bound = stage.Bind(isWritten, allowStream: allowStream);
        Assert.Equal(tick, stage.Scheduler.CurrentTick);
        Assert.Equal(known, stage.RawTime(0));
        var seen = Joined(stage.Seen(bound, 2));
        stage.Complete();
        Assert.InRange(seen, submitted - Millisecond, EndOfPipe.ReadReferenceClock() + Millisecond);
        Assert.Equal(seen, Joined(stage.GuestWords(0, 2)));
        Assert.Equal(seen, Joined(stage.Seen(stage.Bind(false), 2)));
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AllThatIsStillToLandIsInTheBufferOfAProgramThatReadsATime(bool isWritten) => Run(stage =>
    {
        stage.TellOfReader(0);
        stage.KeepQueueBusy();
        stage.Store(0x10, 7);
        stage.Time(0);
        Assert.True(stage.Host.TryReadDeferredLabel(5, stage.Label + 0x10, 4, out _, out _));
        Assert.True(stage.Host.TryDeferOrderedWrite(5, stage.Label + 0x20, [1, 0, 0, 0, 2, 0, 0, 0, 3, 0, 0, 0]));
        Assert.True(stage.Host.TryDeferEndOfPipe(5, new EndOfPipeWrite(EndOfPipeWriteKind.Write32, 1, stage.Label + 0x24, 9)));
        stage.Time(8);
        var submitted = Later();
        var tick = stage.Scheduler.CurrentTick;
        var bound = stage.Bind(isWritten);
        Assert.Equal(tick, stage.Scheduler.CurrentTick);
        uint[] memory = [stage.Raw(0x10), stage.Raw(0x20), stage.Raw(0x24), stage.Raw(0x28)];
        Assert.Equal([Untouched, Untouched, Untouched, Untouched], memory);
        var seen = stage.Seen(bound, 16);
        stage.Complete();
        Assert.InRange(Joined(seen), submitted - Millisecond, EndOfPipe.ReadReferenceClock() + Millisecond);
        Assert.Equal([7u, Untouched, Untouched, Untouched, 1u, 9u, 3u, Untouched], seen[4..12]);
        Assert.Equal(seen[..2], stage.GuestWords(0, 2));
        Assert.Equal(seen[4..], stage.GuestWords(0x10, 12));
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WhatAProgramWritesOverATimeStays(bool landsBeforeTheProgramRuns) => Run(stage =>
    {
        stage.TellOfReader(0);
        stage.KeepQueueBusy();
        stage.Store(0x10, 7);
        stage.Time(0);
        if (landsBeforeTheProgramRuns) stage.Scheduler.Flush();
        var tick = stage.Scheduler.CurrentTick;
        var (buffer, offset) = stage.Bind(true);
        Assert.Equal(tick, stage.Scheduler.CurrentTick);
        buffer.Fill(offset, 8, 0x1234_5678);
        buffer.Fill(offset + 0x10, 4, 0x55);
        if (landsBeforeTheProgramRuns)
        {
            stage.Scheduler.Wait(tick - 1);
            stage.Scheduler.RunCompletedOperations();
            Assert.Equal(tick, stage.Scheduler.CurrentTick);
            Assert.Equal(7u, stage.Raw(0x10));
        }

        stage.Complete();
        Assert.Equal([0x1234_5678u, 0x1234_5678u, Untouched, Untouched, 0x55u, Untouched], stage.GuestWords(0, 6));
        stage.Store(0x10, 8);
        stage.Complete();
        Assert.Equal([0x1234_5678u, 0x1234_5678u, Untouched, Untouched, 8u, Untouched], stage.GuestWords(0, 6));
        Assert.Equal([0x1234_5678u, 0x1234_5678u, Untouched, Untouched, 8u, Untouched], stage.Seen(stage.Bind(false), 6));
    });

    [Fact]
    public void GuestMemoryHasWhatAProgramTookOverBeforeALaterLabelOfTheQueue() => Run(stage =>
    {
        stage.TellOfReader(0);
        stage.KeepQueueBusy();
        stage.Store(0x10, 7);
        stage.Time(0);
        stage.Store(0x4000, 5);
        stage.Scheduler.Flush();
        var tick = stage.Scheduler.CurrentTick;
        var bound = stage.Bind(true);
        Assert.Equal(tick, stage.Scheduler.CurrentTick);
        stage.Scheduler.Wait(tick - 1);
        stage.Scheduler.RunCompletedOperations();
        Assert.Equal(tick, stage.Scheduler.CurrentTick);
        Assert.Equal((5u, 7u), (stage.Raw(0x4000), stage.Raw(0x10)));
        var landed = stage.RawTime(0);
        Assert.Equal(landed, Joined(stage.Seen(bound, 2)));
        stage.Complete();
        Assert.Equal(landed, Joined(stage.GuestWords(0, 2)));
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AClockWithAnInterruptTellsTheGuestWhatTheProgramFound(bool isWritten) => Run(stage =>
    {
        stage.TellOfReader(0);
        _seenByInterrupt = 0;
        stage.Time(0, withInterrupt: true);
        var submitted = Later();
        var tick = stage.Scheduler.CurrentTick;
        var bound = stage.Bind(isWritten);
        Assert.Equal((tick, 0ul), (stage.Scheduler.CurrentTick, _seenByInterrupt));
        var seen = Joined(stage.Seen(bound, 2));
        stage.Complete();
        Assert.InRange(seen, submitted - Millisecond, EndOfPipe.ReadReferenceClock() + Millisecond);
        Assert.Equal((seen, seen), (_seenByInterrupt, Joined(stage.GuestWords(0, 2))));
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ALabelThatTheGuestHasWrittenSinceStaysAsItIs(bool isWritten) => Run(stage =>
    {
        stage.TellOfReader(0);
        stage.Time(0);
        Assert.True(stage.Presenter.Harness.Memory.TryWrite(stage.Label, BitConverter.GetBytes(0x5_0000_0005ul)));
        var seen = stage.Seen(stage.Bind(isWritten), 2);
        stage.Complete();
        Assert.Equal([5u, 5u], seen);
        Assert.Equal([5u, 5u], stage.GuestWords(0, 2));
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TwoTimesOfAProgramAreInOrderOverACalibration(bool isWritten) => Run(stage =>
    {
        var reference = typeof(EndOfPipeClock).GetField("_referenceTime", BindingFlags.Instance | BindingFlags.NonPublic)!;
        stage.TellOfReader(0);
        stage.TellOfReader(8);
        var last = 0ul;
        for (var round = 0; round < 60; round++)
        {
            if (round % 4 == 1) stage.KeepQueueBusy();
            stage.Time(0);
            if (round % 3 == 0) reference.SetValue(stage.Clock, 0ul);
            stage.Time(8);
            if (round % 5 == 0) reference.SetValue(stage.Clock, 0ul);
            var tick = stage.Scheduler.CurrentTick;
            var bound = stage.Bind(isWritten);
            Assert.Equal(tick, stage.Scheduler.CurrentTick);
            var seen = stage.Seen(bound, 4);
            stage.Complete();
            Assert.InRange(Joined(seen), last, Joined(seen, 2));
            Assert.Equal(seen, stage.GuestWords(0, 4));
            last = Joined(seen, 2);
        }
    });

    [Fact]
    public void ManyProgramsThatReadATimeLetItLand() => Run(stage =>
    {
        stage.TellOfReader(0);
        stage.Time(0);
        var read = stage.RawTime(0);
        var tick = stage.Scheduler.CurrentTick;
        for (var program = 0; program < 16; program++) _ = stage.Bind(false, allowStream: false);
        Assert.Equal((tick, read), (stage.Scheduler.CurrentTick, stage.RawTime(0)));
        _ = stage.Bind(false, allowStream: false);
        Assert.NotEqual(read, stage.RawTime(0));
        var landed = stage.RawTime(0);
        Assert.Equal(landed, Joined(stage.Seen(stage.Bind(false, allowStream: false), 2)));
        stage.Complete();
        Assert.Equal(landed, stage.RawTime(0));
    });

    [Fact]
    public void AStoreThatReachesOutOfWhatAProgramWritesIsWaitedFor() => Run(stage =>
    {
        stage.TellOfReader(0);
        stage.KeepQueueBusy();
        stage.Store(0x10, 7);
        Assert.True(stage.Host.TryReadDeferredLabel(5, stage.Label + 0x10, 4, out _, out _));
        Assert.True(stage.Host.TryDeferOrderedWrite(5, stage.Label + 0x20, [1, 0, 0, 0, 2, 0, 0, 0]));
        stage.Time(0);
        var tick = stage.Scheduler.CurrentTick;
        var bound = stage.Bind(true, size: 0x24);
        Assert.NotEqual(tick, stage.Scheduler.CurrentTick);
        Assert.Equal((7u, 1u, 2u), (stage.Raw(0x10), stage.Raw(0x20), stage.Raw(0x24)));
        Assert.Equal(stage.RawTime(0), Joined(stage.Seen(bound, 2)));
        stage.Complete();
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ALabelThatAProgramMayHaveWrittenHoldsTheQueueUntilItLands(bool isWritten) => Run(stage =>
    {
        stage.TellOfReader(0);
        stage.KeepQueueBusy();
        stage.Store(0x10, 7);
        stage.Time(0);
        var (buffer, offset) = stage.Bind(isWritten);
        Assert.Equal(!isWritten, stage.Host.TryReadDeferredLabel(0, stage.Label + 0x10, 4, out var deferred, out var value));
        if (!isWritten) Assert.Equal((true, 7ul), (deferred, value));
        else buffer.Fill(offset + 0x10, 4, 6);
        stage.Store(0x10, 8);
        Assert.True(stage.Host.TryReadDeferredLabel(0, stage.Label + 0x10, 4, out deferred, out value));
        Assert.Equal((true, 8ul), (deferred, value));
        var stream = stage.Presenter.GetField<CommandStreamQueue>("_commandStream");
        var retries = typeof(CommandStreamQueue).GetField("_retryGeneration", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var before = Convert.ToInt64(retries.GetValue(stream));
        stage.Complete();
        Assert.NotEqual(before, Convert.ToInt64(retries.GetValue(stream)));
        Assert.True(stage.Host.TryReadDeferredLabel(0, stage.Label + 0x10, 4, out deferred, out _));
        Assert.False(deferred);
        Assert.Equal([8u], stage.GuestWords(0x10, 1));
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AWorkerGoesOnOverWhatAProgramTookOver(bool isWritten) => Run(stage =>
    {
        stage.TellOfReader(0);
        stage.KeepQueueBusy();
        stage.Store(0x10, 7);
        stage.Time(0);
        _ = stage.Bind(isWritten);
        Assert.Equal(!isWritten, stage.Pending.HasOverlap(stage.Label, Range, includeLabels: true, skipGpuSlots: true));
        Assert.Equal(!isWritten, stage.Pending.NoteTimeRead(stage.Label, Range));
        Assert.True(stage.Pending.HasOverlap(stage.Label, Range));
        Assert.Equal(!isWritten, stage.Pending.HasOverlap(stage.Label, Range, includeLabels: false, skipGpuSlots: true));
        var tick = stage.Scheduler.CurrentTick;
        var seen = stage.Bind(false);
        Assert.Equal(tick, stage.Scheduler.CurrentTick);
        Assert.Equal(7u, stage.Seen(seen, 5)[4]);
        stage.Complete();
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AKernelThatReadsATimeIsNotEvaluatedWhileOnlyTheBufferHasIt(bool isWritten) => Run(stage =>
    {
        var kernels = (IShaderPipelineHost)stage.Presenter.Instance;
        var bytes = new byte[8];
        stage.TellOfReader(0);
        stage.Time(0);
        var bound = stage.Bind(isWritten);
        Assert.False(kernels.TryPeekKernelInput(stage.Label, bytes));
        var seen = Joined(stage.Seen(bound, 2));
        stage.Complete();
        _ = stage.GuestWords(0, 2);
        Assert.True(kernels.TryPeekKernelInput(stage.Label, bytes));
        Assert.Equal(seen, BitConverter.ToUInt64(bytes));
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ACopyOfTheBytesFromBeforeATimeIsNotSharedBehindIt(bool isWritten) => Run(stage =>
    {
        stage.Cache.ObservationGated = true;
        stage.TellOfReader(0);
        var older = stage.RawTime(0);
        using var cutter = new ShortSliceTests.Cutter(stage.Presenter, record: static _ => { });
        cutter.BindToPresenter();
        try
        {
            var read = 0ul;
            (GpuBuffer Buffer, ulong Offset) first = default, second = default;
            using var log = new GpuBuffer(fixture.Vulkan!.DeviceInfo, stage.Scheduler, GpuBufferUsage.Download, 0, GpuBuffer.AllFlags, 0x100);
            void Log((GpuBuffer Buffer, ulong Offset) bound, ulong place) => log.CopyFrom(stage.Scheduler.Current, bound.Buffer, bound.Offset, place, 8);
            cutter.Call(() => Log(first = stage.Bind(false), 0));
            cutter.AsProducer(() =>
            {
                read = EndOfPipe.ReadReferenceClock();
                Assert.True(stage.Host.Memory.TryWrite(stage.Label, BitConverter.GetBytes(read)));
                stage.Host.TakeTime(0, stage.Label, read);
            });
            cutter.Call(() => Log(second = stage.Bind(isWritten), 8));
            cutter.Call(() => Log(stage.Bind(false), 16));
            cutter.Call(() => { });
            cutter.Run();
            stage.Complete();
            log.Invalidate(0, 24);
            var seen = MemoryMarshal.Cast<byte, ulong>(log.Mapped[..24]).ToArray();
            Assert.Equal(older, seen[0]);
            Assert.NotEqual(first, second);
            Assert.InRange(seen[1], read, EndOfPipe.ReadReferenceClock());
            Assert.NotEqual(read, seen[1]);
            Assert.Equal(seen[1], seen[2]);
            Assert.Equal(seen[1], Joined(stage.GuestWords(0, 2)));
        }
        finally { stage.Presenter.SetField("_commandThread", null!); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ATimeThatTheCpuHasReadIsInMemoryForAProgramThatReadsItBesidePendingOnes(bool isWritten) => Run(stage =>
    {
        for (ulong offset = 0; offset < 0x20; offset += 8) stage.TellOfReader(offset);
        for (var round = 0; round < 40; round++)
        {
            var start = EndOfPipe.ReadReferenceClock();
            stage.Time(0);
            stage.Complete();
            var reached = EndOfPipe.ReadReferenceClock();
            for (ulong offset = 8; offset < 0x20; offset += 8) stage.Time(offset);
            var tick = stage.Scheduler.CurrentTick;
            var bound = stage.Bind(isWritten);
            Assert.Equal(tick, stage.Scheduler.CurrentTick);
            var seen = stage.Seen(bound, 8);
            stage.Complete();
            Assert.InRange(Joined(seen), start - Millisecond, reached);
            for (var time = 2; time < 8; time += 2) Assert.InRange(Joined(seen, time), Joined(seen, time - 2), EndOfPipe.ReadReferenceClock());
            Assert.Equal(seen, stage.GuestWords(0, 8));
        }
    }, queries: 16);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ProgramsThatReadOldTimesBesidePendingOnesUseUpNoQueries(bool isWritten) => Run(stage =>
    {
        for (ulong offset = 0; offset < 0x20; offset += 8) stage.TellOfReader(offset);
        for (var round = 0; round < 40; round++)
        {
            stage.Time(0);
            stage.Complete();
            for (ulong offset = 8; offset < 0x20; offset += 8) stage.Time(offset);
            _ = stage.Bind(isWritten);
            stage.Complete();
        }

        stage.Time(0);
        var tick = stage.Scheduler.CurrentTick;
        stage.Scheduler.Flush();
        stage.Scheduler.Wait(tick);
        for (ulong offset = 8; offset < 0x20; offset += 8) stage.Time(offset);
        stage.Scheduler.RunCompletedOperations();
        stage.Complete();
        Assert.InRange(Enumerable.Range(0, 16).Select(_ => stage.Clock.Take()).Distinct().Count(), 16 - 3, 16);
    }, queries: 16);

    private void Run(Action<Stage> test, uint queries = 4096)
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan, shaderInt64: true) || fixture.Vulkan!.EndOfPipeClockExtension is not { } extension) return;
        var vulkan = fixture.Vulkan;
        using var fatal = new FatalScope();
        using var clock = EndOfPipeClock.Create(vulkan.Vk, vulkan.Physical, vulkan.Device, vulkan.QueueFamily, extension, queries)!;
        using var presenter = new PresenterUnderTest(vulkan);
        var harness = presenter.Harness;
        clock.EnableGpuTimes(vulkan.DeviceInfo, harness.Scheduler);
        presenter.SetField("_endOfPipeClock", clock);
        presenter.SetField("_endOfPipe", new EndOfPipe(this, this));
        var label = harness.MapBacked(0x10000, ReadWrite);
        harness.Write(label, [.. Enumerable.Repeat((byte)0xEE, 0x100)]);
        var previous = GuestGpuMemoryHook.Current;
        GuestGpuMemoryHook.Attach(harness.Gpu);
        try
        {
            presenter.Run(() =>
            {
                presenter.LoadRenderingCommands();
                var host = (ICommandStreamHost)presenter.Instance;
                presenter.SetField("_translation", AgcExports.CreateCommandStreamTranslation(host.Memory, host));
                test(_stage = new Stage(presenter, clock, label));
            });
        }
        finally
        {
            GuestGpuMemoryHook.Attach(previous);
        }

        harness.Shutdown();
    }

    void IEndOfPipeSink.TriggerInterrupt(int eventId, uint contextId) => _seenByInterrupt = _stage.RawTime(0);
    void IFlipSubmitter.CompleteFlip(ulong requestId) => throw new NotSupportedException();
    void IFlipSubmitter.WaitForSubmitSlot() => throw new NotSupportedException();
    int IFlipSubmitter.SubmitFlipFromGpu(RecordingBuffer buffer, int handle, int index, int flipMode, long flipArg, out ulong requestId) => throw new NotSupportedException();
}
