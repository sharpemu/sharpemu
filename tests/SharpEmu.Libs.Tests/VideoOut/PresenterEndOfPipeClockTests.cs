// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.Host;
using SharpEmu.Libs.Agc;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.Libs.Gpu.Vulkan;
using SharpEmu.Libs.Tests.Gpu.GpuCommands;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Vulkan;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;

namespace SharpEmu.Libs.Tests.VideoOut;

// An end-of-pipe clock write samples the clock when the GPU is done with the work in front of it, not when its packet is read.
[Collection(SchedulingStateCollection.Name)]
public sealed class PresenterEndOfPipeClockTests(HeadlessVulkanFixture fixture) : IClassFixture<HeadlessVulkanFixture>, IEndOfPipeSink, IFlipSubmitter
{
    private const ulong Millisecond = EndOfPipe.ReferenceClockFrequency / 1000;
    private Func<ulong, ulong> _word = null!;
    private ulong _label;
    private readonly byte[] _bytes = new byte[sizeof(ulong)];
    private ulong _seenByInterrupt;

    [Fact]
    public void AClockWrite_WithAnInterruptHoldsTheTimeAtWhichTheGpuGotThere()
    {
        Run((presenter, host, label) =>
        {
            Assert.True(host.TryDeferEndOfPipe(0, new EndOfPipeWrite(EndOfPipeWriteKind.InterruptWriteBack64, 1, label, EndOfPipe.ReadReferenceClock(), IsClock: true)));
            var submitted = Later();
            Assert.Equal(0ul, Word(label));
            Complete(presenter);
            Assert.InRange(Word(label), submitted - Millisecond, EndOfPipe.ReadReferenceClock() + Millisecond);
            Assert.Equal(Word(label), _seenByInterrupt);
        });
    }

    // The label has not landed yet when the program comes, and there is nothing else in it to read.
    [Fact]
    public void AReadOfTheGpu_WaitsForAClockWithAnInterrupt()
    {
        Run((presenter, host, label) =>
        {
            Assert.True(host.TryDeferEndOfPipe(0, new EndOfPipeWrite(EndOfPipeWriteKind.InterruptWriteBack64, 1, label, EndOfPipe.ReadReferenceClock(), IsClock: true)));
            var submitted = Later();
            _ = presenter.Harness.Cache.ObtainBuffer(label, 0x40, isWritten: false);
            Assert.InRange(Word(label), submitted - Millisecond, EndOfPipe.ReadReferenceClock() + Millisecond);
            Assert.Equal(Word(label), _seenByInterrupt);
        });
    }

    // A program works out the length of a frame from two of them. The label holds the time of the read until then, and nothing else waits.
    // The first read tells that a program looks at the label at all. One that also writes the buffer reads it, too.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AReadOfTheGpu_FindsTheTimeAtWhichTheGpuGotThere(bool isWritten)
    {
        Run((presenter, host, label) =>
        {
            var read = Clock(host, label);
            _ = presenter.Harness.Cache.ObtainBuffer(label, 0x40, isWritten);
            Assert.Equal(read, Word(label));
            read = Clock(host, label);
            Assert.False(host.TryDeferEndOfPipe(0, new EndOfPipeWrite(EndOfPipeWriteKind.Write64, 1, label + 8, 7)));
            var submitted = Later();
            _ = presenter.Harness.Cache.ObtainBuffer(label + 8, 8, isWritten: false);
            Assert.Equal(read, Word(label));
            _ = presenter.Harness.Cache.ObtainBuffer(label, 0x40, isWritten);
            Assert.InRange(Word(label), submitted - Millisecond, EndOfPipe.ReadReferenceClock() + Millisecond);
        });
    }

    // The emulator evaluates small kernels when it reads their dispatch, long before the GPU gets to the clock they read.
    [Fact]
    public void AKernelThatReadsAClock_IsNotEvaluatedBeforeTheGpuGotThere()
    {
        Run((presenter, host, label) =>
        {
            var kernels = (SharpEmu.Libs.Gpu.Pipelines.IShaderPipelineHost)presenter.Instance;
            var bytes = new byte[0x10];
            var read = Clock(host, label);
            Assert.True(kernels.TryPeekKernelInput(label, bytes));
            Assert.Equal(read, BitConverter.ToUInt64(bytes));
            _ = Clock(host, label);
            var submitted = Later();
            Assert.False(kernels.TryPeekKernelInput(label, bytes));
            Assert.True(kernels.TryPeekKernelInput(label + 0x20, bytes));
            _ = presenter.Harness.Cache.ObtainBuffer(label, 0x10, isWritten: false);
            Assert.True(kernels.TryPeekKernelInput(label, bytes));
            Assert.InRange(BitConverter.ToUInt64(bytes), submitted - Millisecond, EndOfPipe.ReadReferenceClock() + Millisecond);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AClockWrite_LeavesALabelAloneThatHasBeenWrittenSince(bool byTheGpu)
    {
        Run((presenter, host, label) =>
        {
            ReadBefore(presenter, host, label);
            _ = Clock(host, label);
            if (byTheGpu) presenter.Harness.Cache.FillBuffer(label, 8, 5, isGds: false);
            else Assert.True(presenter.Harness.Memory.TryWrite(label, BitConverter.GetBytes(0x500000005ul)));
            _ = presenter.Harness.Cache.ObtainBuffer(label, 8, isWritten: false);
            Assert.Equal(0x500000005ul, Word(label));
        });
    }

    // It does not cut the recording that a worker makes ahead: the worker takes the time at the place of the packet.
    [Fact]
    public void AClockWrite_StaysInTheSliceAroundIt()
    {
        Run((presenter, host, label) =>
        {
            presenter.LoadRenderingCommands();
            presenter.SetField("_translation", AgcExports.CreateCommandStreamTranslation(host.Memory, host));
            for (var index = 0ul; index < 4; index++) ReadBefore(presenter, host, label + index * 8);
            var inline = 0;
            using var cutter = new ShortSliceTests.Cutter(presenter, record: _ => inline++);
            cutter.BindToPresenter();
            try
            {
                for (var index = 0; index < 4; index++)
                {
                    for (var work = 0; work < 6; work++) cutter.Add(AgcExports.GlobalBarrierWork.Instance);
                    var address = label + (ulong)index * 8;
                    cutter.AsProducer(() => Clock(host, address));
                }

                for (var work = 0; work < 6; work++) cutter.Add(AgcExports.GlobalBarrierWork.Instance);
                cutter.Call(() => { });
                var slice = Assert.Single(cutter.Cut());
                var workers = presenter.GetField<object?>("_workers") is not null;
                if (workers) Assert.True(slice.Done.Wait(TimeSpan.FromSeconds(10)));
                Thread.Sleep(20);
                var last = EndOfPipe.ReadReferenceClock();
                cutter.Run();
                Assert.Equal(workers ? 0 : 30, inline);
                _ = presenter.Harness.Cache.ObtainBuffer(label, 0x20, isWritten: false);
                // The store of the label and the clock.
                Assert.Equal(30 + 2 * 4, slice.Count);
                for (var index = 0; index < 4; index++)
                {
                    var time = Word(label + (ulong)index * 8);
                    Assert.InRange(time, last, EndOfPipe.ReadReferenceClock());
                    last = time;
                }
            }
            finally { presenter.SetField("_commandThread", null!); }
        });
    }

    // The packet completes nothing on the host: a pass between two of them is recorded with the passes around it.
    [Theory]
    [InlineData(0x00u)]
    [InlineData(0x38u)]
    public void TheClockPacket_StaysInTheSliceAroundIt(uint cacheAction)
    {
        Run((presenter, host, label) =>
        {
            presenter.LoadRenderingCommands();
            presenter.SetField("_translation", AgcExports.CreateCommandStreamTranslation(host.Memory, host));
            var inline = 0;
            using var cutter = new ShortSliceTests.Cutter(presenter, record: _ => inline++);
            cutter.BindToPresenter();
            try
            {
                var cp = new GpuCommandInterpreter(host, 0, 0);
                for (var index = 0ul; index < 4; index++)
                {
                    for (var work = 0; work < 3; work++) cutter.Add(AgcExports.GlobalBarrierWork.Instance);
                    var address = label + index * 8;
                    cutter.AsProducer(() => cp.WriteEndOfPipe(true, 0, 0, 4, cacheAction, 5, 4, address, 0, 0, 0));
                }

                cutter.Add(AgcExports.GlobalBarrierWork.Instance);
                cutter.Call(() => { });
                var slices = cutter.Cut();
                var workers = presenter.GetField<object?>("_workers") is not null;
                // The store of the label and the packet's note.
                Assert.Equal(workers ? [13 + 2 * 4] : [], slices.Select(slice => slice.Count));
                foreach (var slice in slices) Assert.True(slice.Done.Wait(TimeSpan.FromSeconds(10)));
                Assert.All(Enumerable.Range(0, 4), index => Assert.Equal(0ul, Word(label + (ulong)index * 8)));
                cutter.Run();
                Assert.Equal(workers ? 0 : 13, inline);
                var times = Enumerable.Range(0, 4).Select(index => Word(label + (ulong)index * 8)).ToArray();
                Assert.All(times, time => Assert.NotEqual(0ul, time));
                Assert.Equal(times.Order(), times);
            }
            finally { presenter.SetField("_commandThread", null!); }
        });
    }

    // A title stores hundreds of times in a frame that no program reads, and each would cost a query.
    [Fact]
    public void ALabelThatNoProgramReads_TakesNoTimeOfTheGpu()
    {
        var publications = new PendingGuestPublications();
        for (var store = 0; store < 3; store++) Assert.Null(publications.AddTime(0, 0x1008, 1));
        publications.NoteTimeRead(0x1010, 8);
        publications.NoteTimeRead(0, 0x100000);
        Assert.Null(publications.AddTime(0, 0x1008, 1));
        publications.NoteTimeRead(0x1000, 0x40);
        for (var store = 0; store < 8; store++) Assert.NotNull(publications.AddTime(0, 0x1008, 1));
        Assert.True(publications.HasOverlap(0x1008, 8, includeLabels: false));
        Assert.Null(publications.AddTime(0, 0x1008, 1));
        Assert.False(publications.HasOverlap(0x1008, 8, includeLabels: false));
    }

    [Fact]
    public void AClockWithAnInterrupt_HoldsTheReadsOfTheGpu()
    {
        var publications = new PendingGuestPublications();
        Assert.True(publications.IsClearOfDumps(0x1000, 0x40, out var version));
        Assert.NotNull(publications.AddAfterPending(0, 0x1008, sizeof(ulong), 1, requireCompletion: true, clock: true));
        Assert.False(publications.IsClearOfDumps(0x1000, 0x40));
        Assert.True(publications.MayNeedNewOverlay(0x1000, 0x40, version));
    }

    // Two of them are never in the wrong order: the guest takes the difference without a sign.
    [Fact]
    public void ATimeReadAfterACalibration_IsNotBeforeTheOneInFrontOfIt()
    {
        Run((presenter, _, _) =>
        {
            var clock = presenter.GetField<EndOfPipeClock>("_endOfPipeClock");
            var reference = typeof(EndOfPipeClock).GetField("_referenceTime", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            for (var pair = 0; pair < 300; pair++)
            {
                var (first, second) = (clock.Take(), clock.Take());
                clock.Record(presenter.Harness.Scheduler.Current, first);
                clock.Record(presenter.Harness.Scheduler.Current, second);
                presenter.Harness.Scheduler.Finish();
                var time = clock.Read(first);
                reference.SetValue(clock, 0ul);
                Assert.InRange(clock.Read(second), time, EndOfPipe.ReadReferenceClock());
            }
        });
    }

    // The guest takes the difference of the two kinds.
    [Fact]
    public void AClockOfCopyData_HoldsTheTimeOfTheGpuToo()
    {
        Run((presenter, host, label) =>
        {
            presenter.LoadRenderingCommands();
            presenter.SetField("_translation", AgcExports.CreateCommandStreamTranslation(host.Memory, host));
            ReadBefore(presenter, host, label);
            var packet = StreamRunner.Packet(PacketOpcode.CopyData, 9u | 2u << 8 | 1u << 16, 0, 0, StreamRunner.Low(label), StreamRunner.High(label));
            Assert.True(presenter.Harness.Memory.TryWrite(label + 0x1000, System.Runtime.InteropServices.MemoryMarshal.AsBytes<uint>(packet)));
            Assert.Equal(SubmissionProgress.Complete, new GpuCommandInterpreter(host, 0, 0).Process(new PacketCursorStack(), label + 0x1000, (uint)packet.Length));
            var submitted = Later();
            Assert.True(Word(label) < submitted);
            _ = presenter.Harness.Cache.ObtainBuffer(label, 8, isWritten: false);
            Assert.InRange(Word(label), submitted - Millisecond, EndOfPipe.ReadReferenceClock() + Millisecond);
        });
    }

    [Fact]
    public void WithoutCalibrationThePacketTimeSurvivesTheInterrupt()
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var presenter = new PresenterUnderTest(fixture.Vulkan);
        presenter.SetField("_endOfPipe", new EndOfPipe(this, this));
        _label = presenter.Harness.MapBacked(0x10000, ReadWrite);
        _word = address => BitConverter.ToUInt64(presenter.Harness.ReadBacking(address, 8));
        presenter.Run(() =>
        {
            var host = (ICommandStreamHost)presenter.Instance;
            Assert.True(host.TryDeferEndOfPipe(0, new EndOfPipeWrite(EndOfPipeWriteKind.Interrupt64, 1, _label, 1234, IsClock: true)));
            Complete(presenter);
            Assert.Equal(1234ul, _seenByInterrupt);
        });
        presenter.Harness.Shutdown();
    }

    [Fact]
    public void ReadingTheEndBeforeTheStartPreservesTheElapsedTime()
    {
        Run((presenter, host, label) =>
        {
            presenter.LoadRenderingCommands();
            presenter.SetField("_translation", AgcExports.CreateCommandStreamTranslation(host.Memory, host));
            var cp = new GpuCommandInterpreter(host, 0, 0);
            void Stamp(ulong address) => cp.WriteEndOfPipe(true, 0, 0, 4, 0, 5, 4, address, 0, 0, 0);
            Stamp(label);
            Stamp(label + 8);
            _ = presenter.Harness.Cache.ObtainBuffer(label, 16, isWritten: false);
            Stamp(label);
            Complete(presenter);
            Later();
            Stamp(label + 8);
            Complete(presenter);
            _ = presenter.Harness.Cache.ObtainBuffer(label + 8, 8, isWritten: false);
            _ = presenter.Harness.Cache.ObtainBuffer(label, 8, isWritten: false);
            Assert.True(Word(label + 8) >= Word(label) + 10 * Millisecond,
                $"Elapsed ticks {Word(label + 8) - Word(label)} after a 20 ms gap");
        });
    }

    [Fact]
    public void FillingUnreadClockLabelsDoesNotFlushTheQueue()
    {
        Run((presenter, host, label) =>
        {
            presenter.LoadRenderingCommands();
            presenter.SetField("_translation", AgcExports.CreateCommandStreamTranslation(host.Memory, host));
            var cp = new GpuCommandInterpreter(host, 0, 0);
            void Stamp(ulong address) => cp.WriteEndOfPipe(true, 0, 0, 4, 0, 5, 4, address, 0, 0, 0);
            var scheduler = presenter.Harness.Scheduler;
            var before = scheduler.CurrentTick;
            for (var i = 0; i < 256; i++)
            {
                Stamp(label);
                host.FillBuffer(label, 256, 0, false);
            }
            var submissions = scheduler.CurrentTick - before;
            Complete(presenter);
            Assert.Equal(0ul, submissions);
        }, capacity: 256);
    }

    [Fact]
    public void ADelayedReadRetainsItsTimestampAcrossQueryReuse()
    {
        Run((presenter, host, label) =>
        {
            presenter.LoadRenderingCommands();
            presenter.SetField("_translation", AgcExports.CreateCommandStreamTranslation(host.Memory, host));
            var cp = new GpuCommandInterpreter(host, 0, 0);
            void Stamp(ulong address) => cp.WriteEndOfPipe(true, 0, 0, 4, 0, 5, 4, address, 0, 0, 0);
            Stamp(label);
            _ = presenter.Harness.Cache.ObtainBuffer(label, 8, isWritten: false);
            Stamp(label);
            Complete(presenter);
            var latest = EndOfPipe.ReadReferenceClock() + Millisecond;
            Later();
            // Each batch completes before any query slot is reused.
            for (var batch = 0; batch < 32; batch++)
            {
                for (var i = 0; i < 128; i++)
                    cp.WriteEndOfPipe(true, 0, 0, 4, 0, 5, 4, label + 8, 0, 2, 0);
                Complete(presenter);
            }
            _ = presenter.Harness.Cache.ObtainBuffer(label, 8, isWritten: false);
            Assert.True(Word(label) <= latest, "The first label took a later query's time.");
        }, capacity: 4096);
    }

    [Fact]
    public void AReadOfAPendingClockSurvivesUnrelatedLabels()
    {
        Run((presenter, host, label) =>
        {
            var kernels = (SharpEmu.Libs.Gpu.Pipelines.IShaderPipelineHost)presenter.Instance;
            ReadBefore(presenter, host, label);
            Clock(host, label);
            for (ulong i = 1; i <= 4096; i++) Clock(host, label + i * 8);
            var early = kernels.TryPeekKernelInput(label, new byte[8]);
            Complete(presenter);
            Assert.False(early);
        });
    }

    // The command thread is ahead: it can have read the clock of the next frame before the render thread comes to the program of this one.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AReadOfTheGpu_FindsItsTimeWhenTheNextClockIsKnownAlready(bool next)
    {
        RunStream((presenter, host, label, cutter) =>
        {
            ReadBefore(presenter, host, label);
            ulong seen = 0, submitted = 0;
            cutter.AsProducer(() => Clock(host, label));
            cutter.Call(() =>
            {
                submitted = Later();
                _ = presenter.Harness.Cache.ObtainBuffer(label, 8, isWritten: false);
                seen = Word(label);
            });
            if (next) cutter.AsProducer(() => Clock(host, label));
            cutter.Call(() => { });
            cutter.Run();
            Assert.InRange(seen, submitted - Millisecond, EndOfPipe.ReadReferenceClock() + Millisecond);
        });
    }

    // The command thread carries out the copies of small kernels itself.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AKernelThatCopiesAClock_CopiesTheTimeAtWhichTheGpuGotThere(bool pending)
    {
        RunStream((presenter, host, label, cutter) =>
        {
            var target = label + 0x4000;
            ulong submitted = 0, read = 0;
            ReadBefore(presenter, host, label);
            Complete(presenter);
            var posted = false;
            cutter.AsProducer(() =>
            {
                if (pending) read = Clock(host, label);
                else Assert.True(host.Memory.TryWrite(label, BitConverter.GetBytes(read = 7)));
            });
            cutter.Call(() => submitted = Later());
            cutter.Run();
            cutter.AsProducer(() => posted = presenter.RenderHost.TryPostWordCopy(target, label, 2, 2));
            // What the render thread does with the dispatch otherwise.
            if (!posted) cutter.Call(() => Assert.True(presenter.Harness.Cache.TryCopyWordsOnHost(target, label, 2, 2)));
            cutter.Call(() => { });
            cutter.Run();
            if (pending) Assert.InRange(Word(target), submitted - Millisecond, EndOfPipe.ReadReferenceClock() + Millisecond);
            else Assert.Equal((true, read), (posted, Word(target)));
        });
    }

    // The words of a small copy are known before the render thread gets to it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AKernelThatReadsTheCopyOfAClock_IsNotEvaluatedBeforeTheGpuGotThere(bool pending)
    {
        RunStream((presenter, host, label, cutter) =>
        {
            var kernels = (SharpEmu.Libs.Gpu.Pipelines.IShaderPipelineHost)presenter.Instance;
            var target = label + 0x4000;
            ReadBefore(presenter, host, label);
            Complete(presenter);
            cutter.AsProducer(() =>
            {
                if (pending) Clock(host, label);
                else Assert.True(host.Memory.TryWrite(label, BitConverter.GetBytes(7ul)));
            });
            cutter.Call(() => { });
            cutter.Run();
            var evaluated = false;
            var bytes = new byte[8];
            cutter.AsProducer(() =>
            {
                host.CopyBuffer(target, label, 8, false, false);
                evaluated = kernels.TryPeekKernelInput(target, bytes);
            });
            cutter.Call(() => { });
            cutter.Run();
            Complete(presenter);
            Assert.True(!evaluated || BitConverter.ToUInt64(bytes) == Word(target), $"The kernel read {BitConverter.ToUInt64(bytes)}, the copy brought {Word(target)}.");
            if (!pending) Assert.True(evaluated);
        });
    }

    private void RunStream(Action<PresenterUnderTest, ICommandStreamHost, ulong, ShortSliceTests.Cutter> test) => Run((presenter, host, label) =>
    {
        presenter.LoadRenderingCommands();
        presenter.SetField("_translation", AgcExports.CreateCommandStreamTranslation(host.Memory, host));
        using var cutter = new ShortSliceTests.Cutter(presenter, record: static _ => { });
        cutter.BindToPresenter();
        try { test(presenter, host, label, cutter); }
        finally { presenter.SetField("_commandThread", null!); }
    });

    private void Run(Action<PresenterUnderTest, ICommandStreamHost, ulong> test, uint capacity = 4)
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan) || fixture.Vulkan!.EndOfPipeClockExtension is not { } extension) return;
        var vulkan = fixture.Vulkan;
        // Goes after the presenter, which still submits what a failed test has recorded.
        using var clock = EndOfPipeClock.Create(vulkan.Vk, vulkan.Physical, vulkan.Device, vulkan.QueueFamily, extension, capacity)!;
        using var presenter = new PresenterUnderTest(vulkan);
        presenter.SetField("_endOfPipeClock", clock);
        presenter.SetField("_endOfPipe", new EndOfPipe(this, this));
        var memory = presenter.Harness.Memory;
        var label = presenter.Harness.MapBacked(0x10000, ReadWrite);
        _label = label;
        _word = address =>
        {
            Assert.True(memory.TryRead(address, _bytes));
            return BitConverter.ToUInt64(_bytes);
        };
        presenter.Run(() => test(presenter, (ICommandStreamHost)presenter.Instance, label));
        presenter.Harness.Shutdown();
    }

    private ulong Word(ulong address) => _word(address);

    private static ulong Later()
    {
        Thread.Sleep(20);
        return EndOfPipe.ReadReferenceClock();
    }

    // What the interpreter makes of the packet.
    private static ulong Clock(ICommandStreamHost host, ulong address)
    {
        var read = EndOfPipe.ReadReferenceClock();
        Assert.True(host.Memory.TryWrite(address, BitConverter.GetBytes(read)));
        host.TakeTime(0, address, read);
        return read;
    }

    private static void ReadBefore(PresenterUnderTest presenter, ICommandStreamHost host, ulong label)
    {
        _ = Clock(host, label);
        _ = presenter.Harness.Cache.ObtainBuffer(label, 8, isWritten: false);
    }

    private static void Complete(PresenterUnderTest presenter)
    {
        var scheduler = presenter.Harness.Scheduler;
        scheduler.Finish();
        scheduler.RunCompletedOperations();
    }

    void IEndOfPipeSink.TriggerInterrupt(int eventId, uint contextId) => _seenByInterrupt = Word(_label);
    void IFlipSubmitter.CompleteFlip(ulong requestId) => throw new NotSupportedException();
    void IFlipSubmitter.WaitForSubmitSlot() => throw new NotSupportedException();
    int IFlipSubmitter.SubmitFlipFromGpu(RecordingBuffer buffer, int handle, int index, int flipMode, long flipArg, out ulong requestId) => throw new NotSupportedException();
}
