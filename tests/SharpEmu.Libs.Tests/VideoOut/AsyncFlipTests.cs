// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using SharpEmu.HLE;
using SharpEmu.Libs.Agc;
using SharpEmu.Libs.Gpu.Direct;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.GpuCommands.Registers;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.Libs.Kernel;
using SharpEmu.Libs.Tests.Gpu.GpuCommands;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Vulkan;
using SharpEmu.Libs.VideoOut;
using Xunit;

namespace SharpEmu.Libs.Tests.VideoOut;

[Collection(SchedulingStateCollection.Name)]
public sealed class AsyncFlipTests(HeadlessVulkanFixture fixture) : IClassFixture<HeadlessVulkanFixture>
{
    private static (Action<RegisterBanks> Record, Dictionary<ulong, ColorTargetWords> Words) TargetHistory(
        IEqualityComparer<ulong>? comparer = null)
    {
        var type = typeof(AgcExports).GetNestedType("SubmittedDcbState", BindingFlags.NonPublic)!;
        var state = Activator.CreateInstance(type, nonPublic: true)!;
        var field = type.GetField("<KnownColorTargets>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!;
        if (comparer is not null) field.SetValue(state, new Dictionary<ulong, ColorTargetWords>(comparer));
        var record = typeof(AgcExports.CommandStreamTranslation).GetMethod("RecordKnownColorTargets",
            BindingFlags.Static | BindingFlags.NonPublic)!.CreateDelegate<Action<RegisterBanks>>(state);
        return (record, (Dictionary<ulong, ColorTargetWords>)field.GetValue(state)!);
    }

    [Fact]
    public void DirectBatchesReuseTheirArenasAcrossBursts()
    {
        if (fixture.Vulkan is null) return;
        using var stream = new FlipStream(fixture.Vulkan);
        var producer = new AgcExports.CommandStreamTranslation.DirectDrawProducer(stream.Translation);
        var batches = new DirectBatch[96];
        void Burst()
        {
            for (var i = 0; i < batches.Length; i++) batches[i] = producer.NextBatch(64, continues: true);
            foreach (var batch in batches) producer.Recycle(batch, 0, reusable: true);
        }

        Burst();
        var start = GC.GetAllocatedBytesForCurrentThread();
        Burst();
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - start, 0, 4096);
    }

    [Fact]
    public void KnownColorTargetsFollowMasksAliasesAndQueueHistory()
    {
        var banks = new RegisterBanks(message => new InvalidOperationException(message));
        var first = RegisterWords.Color(0x10000, 16, 16);
        var alias = first with { ClearWord0 = 7 };
        var third = RegisterWords.Color(0x20000, 32, 32);
        banks.Context.ColorTargets[0] = first;
        banks.Context.ColorTargets[1] = alias;
        banks.Context.ColorTargets[3] = first with { ClearWord0 = 9 };
        banks.Context.ColorTargets[7] = third;
        banks.Context.RenderTargetMask = 0x800000ff;
        banks.MarkWritten(1u << (int)RegisterStamp.ColorTargets);
        var history = TargetHistory();
        history.Record(banks);
        Assert.Equal(alias, history.Words[first.BaseAddress]);
        Assert.Equal(third, history.Words[third.BaseAddress]);
        banks.Context.RenderTargetMask = 0xf;
        banks.MarkWritten(1u << (int)RegisterStamp.ColorTargets);
        history.Record(banks);
        history.Record(banks);
        Assert.Equal(first, history.Words[first.BaseAddress]);
        Assert.Equal(third, history.Words[third.BaseAddress]);
        var other = TargetHistory();
        other.Record(banks);
        Assert.Single(other.Words);
        Assert.Equal(first, other.Words[first.BaseAddress]);
    }

    private sealed class FailOneHash(ulong address) : IEqualityComparer<ulong>
    {
        public bool Armed;
        public bool Equals(ulong x, ulong y) => x == y;
        public int GetHashCode(ulong key)
        {
            if (Armed && key == address)
            {
                Armed = false;
                throw new InvalidOperationException("Injected target table failure");
            }
            return key.GetHashCode();
        }
    }

    [Fact]
    public void PriorColorSnapshotRestoresWordsAfterPartialTableUpdate()
    {
        var banks = new RegisterBanks(message => new InvalidOperationException(message));
        var original = RegisterWords.Color(0x10000, 16, 16);
        var next = RegisterWords.Color(0x20000, 32, 32);
        var comparer = new FailOneHash(next.BaseAddress);
        var history = TargetHistory(comparer);
        banks.Context.RenderTargetMask = 0xff;
        banks.Context.ColorTargets[0] = original;
        banks.MarkWritten(1u << (int)RegisterStamp.ColorTargets);
        var prior = banks.Clone();
        history.Record(prior);
        banks.Context.ColorTargets[0] = original with { ClearWord0 = 7 };
        banks.Context.ColorTargets[1] = next;
        banks.MarkWritten(1u << (int)RegisterStamp.ColorTargets);
        comparer.Armed = true;
        Assert.Throws<InvalidOperationException>(() => history.Record(banks));
        Assert.Equal(7u, history.Words[original.BaseAddress].ClearWord0);
        history.Record(prior);
        Assert.Equal(original, history.Words[original.BaseAddress]);
        history.Record(banks);
        Assert.Equal(next, history.Words[next.BaseAddress]);
    }

    [Fact]
    public void DisplaySurfaceFlipKeepsPriorBudgetThroughCaptureEntry()
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var stream = new FlipStream(fixture.Vulkan!);
        using var surface = new FlipSurface(stream);
        using var pacer = new GuestFramePacer(() => true, minGuestFps: 4);
        stream.Presenter.SetField("_framePacer", pacer);
        Assert.True(SpinWait.SpinUntil(() => pacer.Holding, 2000));
        bool? held = null;
        stream.Presenter.SetField("FlipCaptureStartedForTest", (Action)(() => held = pacer.Holding));
        ulong request = 0;
        stream.Run(() =>
        {
            request = stream.Host.PrepareFlip(0, stream.Handle, 0, 0, 5);
            stream.Host.RecordEndOfPipe(new(EndOfPipeWriteKind.Flip, 1, FlipIndex: 0, FlipRequestId: request));
            stream.Host.Flush();
        }, _ => { });
        Assert.Equal(request, surface.Dequeue());
        VideoOutExports.MarkFlipPresented(request);
        Assert.True(held);
    }

    [Fact]
    public void PublicPendingCountWaitsForOrderedCapture()
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var stream = new FlipStream(fixture.Vulkan!);
        using var surface = new FlipSurface(stream);
        var cpu = new CpuContext(stream.Presenter.Harness.Memory, Generation.Gen5);
        cpu[CpuRegister.Rdi] = (ulong)stream.Handle;
        var beforeDrain = -1;
        stream.Run(() =>
        {
            Assert.True(stream.Host.Memory.TryWrite(surface.Address, new byte[] { 7, 0, 0, 0 }));
            var id = stream.Host.PrepareFlip(stream.Handle, -1, 0, 29);
            stream.Host.RecordEndOfPipe(new(EndOfPipeWriteKind.Flip, 1, FlipIndex: -1, FlipRequestId: id));
            stream.Host.Flush();
        }, _ => beforeDrain = VideoOutExports.VideoOutIsFlipPending(cpu));
        Assert.Equal(0, beforeDrain);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task WaitForIdleIncludesDeferredBoundaryAcknowledgement(bool shutdown, bool failBeforeCapture)
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var stream = new FlipStream(fixture.Vulkan!);
        var queue = new CommandStreamQueue(stream.Host, boundariesInFlight: 0);
        var guest = Task.Run(queue.Done);
        Assert.True(SpinWait.SpinUntil(() => queue.HasPending, 5000));
        var returnedBeforeCapture = false;
        var expected = IdleOutcome.Completed;
        using var enteringIdle = new ManualResetEventSlim();
        using var exitedIdle = new ManualResetEventSlim();
        Task<IdleOutcome>? idle = null;
        try
        {
            stream.Run(() =>
            {
                var id = stream.Host.PrepareFlip(stream.Handle, -1, 0, 7);
                Assert.Equal(SliceResult.Completed, queue.ProcessOne());
                stream.Host.RecordEndOfPipe(new(EndOfPipeWriteKind.Flip, 1, FlipIndex: -1, FlipRequestId: id));
            }, waiting =>
            {
                if (shutdown) queue.StopAccepting();
                idle = Task.Run(() =>
                {
                    enteringIdle.Set();
                    var result = shutdown ? queue.Done() : queue.WaitForIdle();
                    exitedIdle.Set();
                    return result;
                });
                Assert.True(enteringIdle.Wait(TimeSpan.FromSeconds(5)));
                returnedBeforeCapture = exitedIdle.Wait(TimeSpan.FromMilliseconds(150));
                if (failBeforeCapture && !waiting)
                {
                    expected = IdleOutcome.Failed;
                    queue.Fail();
                    Assert.True(exitedIdle.Wait(TimeSpan.FromSeconds(5)));
                }
            });
            Assert.Equal(expected, await guest.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(expected, await idle!.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.False(returnedBeforeCapture);
        }
        finally { queue.Fail(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FlipSnapshotsEventsAndSubmissionTimeAtCapture(bool orderedPublication)
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var stream = new FlipStream(fixture.Vulkan!);
        const ulong address = 0x100000000;
        const ulong userData = 0x1234;
        var memory = new FakeCpuMemory(address, 0x1000);
        var cpu = new CpuContext(memory, Generation.Gen5);
        cpu[CpuRegister.Rdi] = address;
        Assert.Equal(0, KernelEventQueueCompatExports.KernelCreateEqueue(cpu));
        Assert.True(cpu.TryReadUInt64(address, out var queue));
        try
        {
            var publications = stream.Presenter.GetField<PendingGuestPublications>("_guestPublications");
            var older = orderedPublication ? publications.AddOrdering(0) : null;
            const ulong status = address + 0x100;
            ulong ReadSubmitTime(uint pending)
            {
                cpu[CpuRegister.Rdi] = (ulong)stream.Handle;
                cpu[CpuRegister.Rsi] = status;
                Assert.Equal(0, VideoOutExports.VideoOutGetFlipStatus(cpu));
                Assert.True(cpu.TryReadUInt64(status + 0x30, out var counts));
                Assert.Equal(((ulong)pending << 32) | pending, counts);
                Assert.True(cpu.TryReadUInt64(status + 0x40, out var time));
                return time;
            }

            var before = ReadSubmitTime(0);
            ulong registeredAt = 0;
            stream.Presenter.SetField("FlipCaptureStartedForTest", (Action)(() =>
                Assert.True(ReadSubmitTime(1) >= registeredAt)));
            stream.Run(() =>
            {
                stream.Interpreter.SetFlip(new(stream.Handle, -1, 0, 29));
                stream.Interpreter.SubmitFlip();
            }, waiting =>
            {
                Assert.False(waiting);
                Assert.Equal(before, ReadSubmitTime(0));
                cpu[CpuRegister.Rdi] = queue;
                cpu[CpuRegister.Rsi] = (ulong)stream.Handle;
                cpu[CpuRegister.Rdx] = userData;
                Assert.Equal(0, VideoOutExports.VideoOutAddFlipEvent(cpu));
                registeredAt = KernelRuntimeCompatExports.ReadProcessTimeCounter();
                if (older is not null) publications.Publish(older, static () => { });
            });
            Assert.True(ReadSubmitTime(0) >= registeredAt);
            cpu[CpuRegister.Rdi] = queue;
            cpu[CpuRegister.Rsi] = address + 0x200;
            cpu[CpuRegister.Rdx] = 1;
            cpu[CpuRegister.Rcx] = address + 0x300;
            cpu[CpuRegister.R8] = address + 0x400; // Poll with a zero timeout.
            Assert.Equal(0, KernelEventQueueCompatExports.KernelWaitEqueue(cpu));
            Assert.True(cpu.TryReadUInt64(address + 0x200 + 24, out var delivered));
            Assert.Equal(userData, delivered);
        }
        finally
        {
            cpu[CpuRegister.Rdi] = queue;
            Assert.Equal(0, KernelEventQueueCompatExports.KernelDeleteEqueue(cpu));
        }
    }

    [Fact]
    public void FourReservationsPrecedeCaptureAndNextFrameDrawSurvivesTheDrain()
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var stream = new FlipStream(fixture.Vulkan!);
        using var surface = new FlipSurface(stream);
        var requests = new List<ulong>();

        var wait = StreamRunner.CustomPacket(PacketOpcode.Nop, PacketCustomCode.WaitFlipDone, (uint)stream.Handle, 0, 0, 0, 0, 0);
        var bytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes(wait.AsSpan()).ToArray();
        var cursor = new PacketCursorStack();
        SubmissionProgress Wait() => stream.Interpreter.Process(cursor, surface.Address, (uint)wait.Length, bytes);
        stream.Run(() =>
        {
            for (var frame = 0; frame < 4; frame++)
            {
                Assert.True(stream.Host.HasFlipSlot());
                stream.Host.DrawIndexed(1, default);
                Assert.True(stream.SawIndexedDraw);
                var id = stream.Host.PrepareFlip(0, stream.Handle, 0, 0, frame);
                Assert.False(stream.SawIndexedDraw);
                requests.Add(id);
                stream.Host.RecordEndOfPipe(new(EndOfPipeWriteKind.Flip, 1, FlipIndex: 0, FlipRequestId: id));
                stream.Host.Flush();
            }
            stream.Host.DrawIndexed(2, default);
            Assert.Equal(SubmissionProgress.Blocked, Wait());
        }, waiting =>
        {
            Assert.False(waiting);
            Assert.False(stream.Host.IsFlipDone(stream.Handle, 0));
            Assert.False(stream.Host.HasFlipSlot());
            Assert.Equal(4, requests.Count);
        });
        Assert.Equal(4, requests.Count);
        Assert.True(requests.Zip(requests.Skip(1)).All(pair => pair.First < pair.Second));
        Assert.True(stream.SawIndexedDraw);
        Assert.False(stream.Host.IsFlipDone(stream.Handle, 0));
        Assert.False(stream.Host.HasFlipSlot());
        foreach (var request in requests)
        {
            Assert.Equal(request, surface.Dequeue());
            VideoOutExports.MarkFlipPresented(request);
            Assert.True(stream.Host.HasFlipSlot());
        }
        Assert.Equal(SubmissionProgress.Complete, stream.Presenter.Run(Wait));
        Assert.True(stream.Host.HasFlipSlot());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void FlipPacketsPublishLabelsBeforeInterruptAndFlush(int kind)
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var stream = new FlipStream(fixture.Vulkan!);
        var memory = stream.Presenter.Harness;
        var label = memory.MapBacked(0x10000, GuestPageProtection.Read | GuestPageProtection.Write);
        const uint value = 0x12345678;
        var interrupts = new List<uint>();
        stream.Interrupt = () => interrupts.Add(BitConverter.ToUInt32(memory.Read(label, 4)));
        stream.Run(() =>
        {
            stream.Interpreter.SetFlip(new(stream.Handle, -1, 0, 17));
            if (kind == 0) stream.Interpreter.SubmitFlip();
            else if (kind == 1) stream.Interpreter.SubmitFlipWithLabel(label, value);
            else stream.Interpreter.SubmitFlipWithInterrupt(4, 0x38, label, value);
        }, waiting =>
        {
            Assert.False(waiting);
            Assert.Equal(0u, BitConverter.ToUInt32(memory.Read(label, 4)));
        });
        Assert.Equal(kind == 0 ? 0u : value, BitConverter.ToUInt32(memory.Read(label, 4)));
        Assert.Equal(kind == 2 ? new[] { value } : [], interrupts);
        Assert.True(stream.Host.IsFlipDone(stream.Handle, -1));
    }

    [Fact]
    public void FailedCaptureCancelsAlsoTheLaterUncapturedRequest()
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var stream = new FlipStream(fixture.Vulkan!);
        // The slot passes admission but its surface is unavailable at capture.
        var slot = stream.Slot;
        slot.GetType().GetProperty("GroupIndex")!.SetValue(slot, 0);
        var baseline = VideoOutExports.PendingFlipRequestCount;
        ulong first = 0, second = 0;
        var failure = Record.Exception(() => stream.Run(() =>
        {
            first = stream.Host.PrepareFlip(stream.Handle, 0, 0, 1);
            second = stream.Host.PrepareFlip(stream.Handle, -1, 0, 2);
        }, waiting =>
        {
            Assert.False(waiting);
            Assert.False(stream.Host.IsFlipDone(stream.Handle, -1));
        }));

        Assert.Contains("display buffer that is not registered", Assert.IsType<SchedulerFatalException>(failure).Message);
        Assert.Equal(baseline, VideoOutExports.PendingFlipRequestCount);
        Assert.Null(VideoOutExports.GetFlipOutcomeForTests(first));
        Assert.Null(VideoOutExports.GetFlipOutcomeForTests(second));
        Assert.True(stream.Host.HasFlipSlot());
    }

    [Fact]
    public void RenderFailureBeforeCaptureCancelsTheOutstandingReservation()
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var stream = new FlipStream(fixture.Vulkan!);

        var baseline = VideoOutExports.PendingFlipRequestCount;
        var failure = Record.Exception(() => stream.Run(() =>
        {
            stream.Interpreter.SetFlip(new(stream.Handle, -1, 0, 19));
            stream.Interpreter.SubmitFlip();
        }, waiting =>
        {
            Assert.False(waiting);
            Assert.Equal(baseline + 1, VideoOutExports.PendingFlipRequestCount);
            stream.Presenter.InvokeMethod("AbortPendingFlipCaptures", new Exception("render failure before capture"));
            Assert.True(stream.Host.IsFlipDone(stream.Handle, -1));
        }));
        Assert.Equal("render failure before capture", Assert.IsType<InvalidOperationException>(failure).InnerException!.Message);
        Assert.Equal(baseline, VideoOutExports.PendingFlipRequestCount);
    }

    [Theory]
    [InlineData(-1, true)]
    [InlineData(0, false)]
    [InlineData(0, true)]
    public void RetainedReplayConsumesItsOriginalTargetBeforeParsingOn(int index, bool known)
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var stream = new FlipStream(fixture.Vulkan!);
        using var surface = new FlipSurface(stream);
        var state = typeof(AgcExports.CommandStreamTranslation).GetField("_current", PresenterUnderTest.InstanceMembers)!.GetValue(stream.Translation)!;
        var targets = (IDictionary)state.GetType().GetProperty("KnownColorTargets")!.GetValue(state)!;
        if (known) targets.Add(surface.Address, RegisterWords.Color(surface.Address, 64, 64));
        var emptyReplay = index < 0 || !known;
        var asynchronous = emptyReplay;
        stream.Run(() =>
        {
            Assert.True(stream.Translation.TryRetainTargetlessDraw(stream.Interpreter.TypedRegisters, default));
            stream.Interpreter.SetFlip(new(stream.Handle, index, 0, 11));
            stream.Interpreter.SubmitFlip();
        }, waiting => Assert.Equal(!asynchronous, waiting));
        Assert.Null(state.GetType().GetProperty("RetainedTargetlessDraw")!.GetValue(state));
        if (index >= 0) VideoOutExports.MarkFlipPresented(surface.Dequeue());
        Assert.True(stream.Host.IsFlipDone(stream.Handle, index));
    }

    [Theory]
    [InlineData(0, false, false)]
    [InlineData(0, true, false)]
    [InlineData(1, false, false)]
    [InlineData(1, true, false)]
    [InlineData(2, false, false)]
    [InlineData(2, true, false)]
    [InlineData(2, true, true)]
    public void FlipChoosesItsPublicationAtCapture(int kind, bool retireBefore, bool requireGpu)
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var stream = new FlipStream(fixture.Vulkan!);
        using var surface = new FlipSurface(stream);
        var publications = stream.Presenter.GetField<PendingGuestPublications>("_guestPublications");
        var older = publications.AddOrdering(0); // May still be unregistered when the parser sees the flip.
        var memory = stream.Presenter.Harness;
        var label = memory.MapBacked(0x10000, GuestPageProtection.Read | GuestPageProtection.Write);
        const uint value = 42;
        var captured = false;
        var interrupts = 0;
        stream.Interpreter.CompletionLabelsRequireGpu = requireGpu;
        var gate = default(PendingGuestPublications.Entry);
        stream.Presenter.SetField("FlipCaptureStartedForTest", (Action)(() =>
        {
            captured = true;
            gate = stream.Presenter.GetField<PendingGuestPublications.Entry?>("_capturePublication");
            Assert.Equal(retireBefore, gate is null);
            Assert.Equal(0u, BitConverter.ToUInt32(memory.Read(label, 4)));
            if (!retireBefore) publications.Publish(older, static () => { });
        }));
        stream.Interrupt = () =>
        {
            Assert.True(captured);
            Assert.Equal(value, BitConverter.ToUInt32(memory.Read(label, 4)));
            Assert.False(gate?.Completed ?? false);
            interrupts++;
        };
        stream.Run(() =>
        {
            stream.Interpreter.SetFlip(new(stream.Handle, 0, 0, 11));
            if (kind == 0) stream.Interpreter.SubmitFlip();
            else if (kind == 1) stream.Interpreter.SubmitFlipWithLabel(label, value);
            else stream.Interpreter.SubmitFlipWithInterrupt(4, 0x38, label, value);
            stream.Host.DrawIndexed(2, default);
        }, waiting =>
        {
            Assert.False(waiting);
            Assert.False(captured);
            Assert.True(stream.SawIndexedDraw);
            publications.Register(older, memory.Scheduler.CurrentTick);
            if (retireBefore) publications.Publish(older, static () => { });
        });
        Assert.True(captured);
        Assert.True(stream.SawIndexedDraw);
        Assert.Equal(0, publications.Count);
        Assert.Equal(kind == 2 ? 1 : 0, interrupts);
        Assert.Equal(kind == 0 ? 0u : value, BitConverter.ToUInt32(memory.Read(label, 4)));
        Assert.Equal(!retireBefore, gate?.Completed ?? false);
        Assert.Same(gate, surface.PeekPublication());
        Assert.False(stream.Host.IsFlipDone(stream.Handle, 0));
        VideoOutExports.MarkFlipPresented(surface.Dequeue());
        Assert.True(stream.Host.IsFlipDone(stream.Handle, 0));
        if (kind == 0) return;

        // The guest resets the live dword. A paired wait can still use an immediate
        // store, while a label published at GPU completion has no own-write hint.
        Assert.True(memory.Memory.TryWrite(label, new byte[4]));
        var execution = new PacketCursorStack();
        var active = typeof(GpuCommandInterpreter).GetField("_execution", PresenterUnderTest.InstanceMembers)!;
        active.SetValue(stream.Interpreter, execution);
        try { stream.Presenter.Run(() => stream.Interpreter.WaitOnMemory(3, label, value, uint.MaxValue, 0, false)); }
        finally { active.SetValue(stream.Interpreter, null); }
        Assert.Equal(!retireBefore || requireGpu, execution.Suspended);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RecordedFlipCapturesOnlyThePrecedingGraphicsPublication(bool retireBeforeCapture)
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var stream = new FlipStream(fixture.Vulkan!);
        using var surface = new FlipSurface(stream);
        var publications = stream.Presenter.GetField<PendingGuestPublications>("_guestPublications");
        var older = publications.AddOrdering(0);
        Assert.True(VideoOutExports.ReserveAgcFlip(stream.Handle, 0, 1, 11, out var request));
        var label = (ulong)stream.Port.GetType().GetField("Labels")!.GetValue(stream.Port)!;
        var packet = new PacketContext(PacketHeader.Make(8, PacketOpcode.ReleaseMemory), 0, 0, 8, 8);
        stream.Presenter.SetField("FlipCaptureStartedForTest", (Action)(() =>
        {
            if (!retireBeforeCapture) publications.Publish(older, static () => { });
        }));
        stream.Run(() =>
        {
            stream.Interpreter.ReleaseMemoryNativePacket(packet,
                [0x06200504, 0x02010000, (uint)label, (uint)(label >> 32), 0, 0, 0x08000000 | (uint)(request & 255)]);
            stream.Host.DrawIndexed(2, default);
        }, waiting =>
        {
            Assert.False(waiting);
            Assert.True(stream.SawIndexedDraw);
            publications.Register(older, stream.Presenter.Harness.Scheduler.CurrentTick);
            if (retireBeforeCapture) publications.Publish(older, static () => { });
        });
        Assert.Same(retireBeforeCapture ? null : older, surface.PeekPublication());
        Assert.Equal(0, publications.Count);
        Assert.Equal(request, surface.Dequeue());
        VideoOutExports.MarkFlipPresented(request);
        Assert.True(stream.Host.IsFlipDone(stream.Handle, 0));
    }

    [Fact]
    public void UnrelatedPublicationOnAnotherQueueDoesNotGateTheFlip()
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var stream = new FlipStream(fixture.Vulkan!);
        var publications = stream.Presenter.GetField<PendingGuestPublications>("_guestPublications");
        var other = publications.AddOrdering(GpuCommandInterpreter.ComputeQueueBase);
        publications.Register(other, stream.Presenter.Harness.Scheduler.CurrentTick);
        stream.Run(() =>
        {
            stream.Interpreter.SetFlip(new(stream.Handle, -1, 0, 12));
            stream.Interpreter.SubmitFlip();
        }, waiting => Assert.False(waiting));
        Assert.True(stream.Host.IsFlipDone(stream.Handle, -1));
        Assert.False(other.Completed);
        publications.Publish(other, static () => { });
        Assert.Equal(0, publications.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ForeignWaitAndInterruptObserveTheNoBufferFlipAtItsRelease(bool retireBefore)
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var stream = new FlipStream(fixture.Vulkan!);
        var memory = stream.Presenter.Harness;
        var label = memory.MapBacked(0x10000, GuestPageProtection.Read | GuestPageProtection.Write);
        var publications = stream.Presenter.GetField<PendingGuestPublications>("_guestPublications");
        var older = publications.AddOrdering(0);
        publications.Register(older, memory.Scheduler.CurrentTick);
        if (!retireBefore)
            stream.Presenter.SetField("FlipCaptureStartedForTest", (Action)(() => publications.Publish(older, static () => { })));
        var passedFlip = false;
        bool? doneAtInterrupt = null;
        stream.Interrupt = () =>
        {
            Assert.Equal(19u, BitConverter.ToUInt32(memory.Read(label, 4)));
            doneAtInterrupt = stream.Host.IsFlipDone(stream.Handle, -1);
        };
        stream.Run(() =>
        {
            stream.Interpreter.SetFlip(new(stream.Handle, -1, 0, 13));
            stream.Interpreter.SubmitFlipWithInterrupt(4, 0x38, label, 19);
            passedFlip = true;
            Assert.True(stream.Host.TryReadDeferredLabel(GpuCommandInterpreter.ComputeQueueBase, label, 4, out var forwarded, out var value));
            if (retireBefore) Assert.False(forwarded);
            if (!forwarded)
            {
                Span<byte> bytes = stackalloc byte[4];
                Assert.True(stream.Host.TryReadGuestWaitOperand(label, bytes));
                value = BitConverter.ToUInt32(bytes);
            }
            Assert.Equal(19UL, value);
        }, waiting =>
        {
            Assert.True(waiting);
            Assert.True(passedFlip);
            if (retireBefore) publications.Publish(older, static () => { });
        });
        Assert.Equal(retireBefore, doneAtInterrupt);
        Assert.True(stream.Host.IsFlipDone(stream.Handle, -1));
        Assert.Equal(0, publications.Count);
    }

    [Fact]
    public void CaptureFailureDropsTheReservedPublicationAndItsInterrupt()
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var stream = new FlipStream(fixture.Vulkan!);
        var memory = stream.Presenter.Harness;
        var label = memory.MapBacked(0x10000, GuestPageProtection.Read | GuestPageProtection.Write);
        var publications = stream.Presenter.GetField<PendingGuestPublications>("_guestPublications");
        var older = publications.AddOrdering(0);
        publications.Register(older, memory.Scheduler.CurrentTick);
        stream.Slot.GetType().GetProperty("GroupIndex")!.SetValue(stream.Slot, 0);
        var before = VideoOutExports.PendingFlipRequestCount;
        var interrupts = 0;
        stream.Interrupt = () => interrupts++;
        var failure = Record.Exception(() => stream.Run(() =>
        {
            stream.Interpreter.SetFlip(new(stream.Handle, 0, 0, 9));
            stream.Interpreter.SubmitFlipWithInterrupt(4, 0x38, label, 7);
        }, waiting => Assert.False(waiting)));
        Assert.Contains("display buffer that is not registered", Assert.IsType<SchedulerFatalException>(failure).Message);
        Assert.Equal(0, publications.Count);
        Assert.Equal(0, interrupts);
        Assert.Equal(0u, BitConverter.ToUInt32(memory.Read(label, 4)));
        Assert.Equal(before, VideoOutExports.PendingFlipRequestCount);
        Assert.True(stream.Host.HasFlipSlot());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NextLabelAndInterruptObserveTheFlipDecision(bool retireBefore)
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var stream = new FlipStream(fixture.Vulkan!);
        var memory = stream.Presenter.Harness;
        var label = memory.MapBacked(0x10000, GuestPageProtection.Read | GuestPageProtection.Write);
        var publications = stream.Presenter.GetField<PendingGuestPublications>("_guestPublications");
        var older = publications.AddOrdering(0);
        publications.Register(older, memory.Scheduler.CurrentTick);
        var passedFlip = false;
        var signals = new List<uint>();
        stream.Interrupt = () => signals.Add(BitConverter.ToUInt32(memory.Read(label, 4)));
        if (!retireBefore)
            stream.Presenter.SetField("FlipCaptureStartedForTest", (Action)(() => publications.Publish(older, static () => { })));
        stream.Run(() =>
        {
            stream.Interpreter.SetFlip(new(stream.Handle, -1, 0, 8));
            stream.Interpreter.SubmitFlip();
            passedFlip = true;
            var next = new EndOfPipeWrite(EndOfPipeWriteKind.InterruptWriteBack32, 1, label, 17, 3);
            if (!stream.Host.TryDeferEndOfPipe(0, next))
            {
                stream.Interpreter.WriteDword(label, 17);
                stream.Host.RecordEndOfPipe(next);
            }
            stream.Host.Flush();
        }, waiting =>
        {
            Assert.True(waiting);
            Assert.True(passedFlip);
            Assert.Empty(signals);
            if (retireBefore) publications.Publish(older, static () => { });
        });
        Assert.Equal(new uint[] { 17 }, signals);
        Assert.Equal(0, publications.Count);
        Assert.True(stream.Host.IsFlipDone(stream.Handle, -1));
    }

    [Fact]
    public void AFlipFollowsTheWriteHeldBehindAnotherQueuesLabel()
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var stream = new FlipStream(fixture.Vulkan!);
        using var surface = new FlipSurface(stream);
        var memory = stream.Presenter.Harness;
        var label = memory.MapBacked(0x10000, GuestPageProtection.Read | GuestPageProtection.Write);
        var host = stream.Host;
        ulong atInterrupt = 0;
        stream.Interrupt = () => atInterrupt = BitConverter.ToUInt64(memory.Read(label, 8));
        Assert.Equal(0, VideoOutExports.TryReserveFlipRequest(stream.Handle, 0, 0, 5, true, out var request));
        stream.Presenter.Run(() =>
        {
            using var cutter = new ShortSliceTests.Cutter(stream.Presenter, record: _ => host.EmitGlobalBarrier());
            cutter.BindToPresenter();
            try
            {
                cutter.AsProducer(() =>
                {
                    Assert.True(host.TryDeferEndOfPipe(1, new(EndOfPipeWriteKind.Write32, 1, label, 7, WaitForGpu: true)));
                    Assert.True(host.TryReadDeferredLabel(0, label, 4, out _, out _));
                });
                for (var i = 0; i < 8; i++) cutter.Add(AgcExports.GlobalBarrierWork.Instance);
                cutter.AsProducer(() => Assert.True(host.TryDeferOrderedWrite(0, label + 4, [9, 0, 0, 0])));
                for (var i = 0; i < 8; i++) cutter.Add(AgcExports.GlobalBarrierWork.Instance);
                cutter.AsProducer(() =>
                {
                    host.PrepareRecordedGpuFlip(0, stream.Handle, 0, request, 0, 5);
                    Assert.True(host.TryDeferEndOfPipe(0, new(EndOfPipeWriteKind.FlipWithInterruptWriteBack32, 1,
                        label + 8, 11, 3, FlipIndex: 0, FlipRequestId: request)));
                });
                Assert.True(Assert.Single(cutter.Cut()).Done.Wait(TimeSpan.FromSeconds(10)));
                Assert.Equal(0UL, BitConverter.ToUInt64(memory.Read(label, 8)));
                cutter.Run();
                memory.Scheduler.Finish();
                memory.Scheduler.WaitForAllPriorityOperations();
            }
            finally { stream.Presenter.SetField("_commandThread", null!); }
        });
        Assert.Equal(request, surface.Dequeue());
        Assert.Equal((9UL << 32) | 7, atInterrupt);
        VideoOutExports.MarkFlipPresented(request);
    }

    [Fact]
    public void ParserPassesARecordedFlipWhileALabelIsOpen()
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var stream = new FlipStream(fixture.Vulkan!);
        using var surface = new FlipSurface(stream);
        var publications = stream.Presenter.GetField<PendingGuestPublications>("_guestPublications");
        var older = publications.AddOrdering(0);
        publications.Register(older, stream.Presenter.Harness.Scheduler.CurrentTick);
        Assert.Equal(0, VideoOutExports.TryReserveFlipRequest(stream.Handle, 0, 0, 5, true, out var request));
        stream.Run(() =>
        {
            stream.Host.PrepareRecordedGpuFlip(0, stream.Handle, 0, request, 0, 5);
            Assert.True(stream.Host.TryDeferEndOfPipe(0, new(EndOfPipeWriteKind.Flip, 1, FlipIndex: 0, FlipRequestId: request)));
            stream.Host.Flush();
        }, waiting =>
        {
            Assert.False(waiting);
            Assert.False(stream.Host.IsFlipDone(stream.Handle, 0));
            publications.Publish(older, static () => { });
        });
        Assert.Equal(request, surface.Dequeue());
        VideoOutExports.MarkFlipPresented(request);
    }

    [Fact]
    public async Task ParserPassesTheFrameBoundaryWhileGuestWaitsForCapture()
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var stream = new FlipStream(fixture.Vulkan!);
        var queue = new CommandStreamQueue(stream.Host, boundariesInFlight: 0);
        var guest = Task.Run(queue.Done);
        Assert.True(SpinWait.SpinUntil(() => queue.HasPending, 5000));
        try
        {
            stream.Run(() =>
            {
                var request = stream.Host.PrepareFlip(stream.Handle, -1, 0, 7);
                Assert.Equal(SliceResult.Completed, queue.ProcessOne());
                stream.Host.RecordEndOfPipe(new(EndOfPipeWriteKind.Flip, 1, FlipIndex: -1, FlipRequestId: request));
            }, waiting =>
            {
                Assert.False(waiting);
                Assert.False(guest.IsCompleted);
            });
            Assert.Equal(IdleOutcome.Completed, await guest.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally { queue.Fail(); }
    }

    [Fact]
    public void CpuFlipStillWaitsForItsRenderItem()
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var stream = new FlipStream(fixture.Vulkan!);
        Assert.Equal(0, VideoOutExports.TryReserveFlipRequest(stream.Handle, -1, 0, 5, false, out var request));
        stream.Run(() => stream.Host.PrepareCpuFlip(stream.Handle, -1, request), waiting =>
        {
            Assert.True(waiting);
            Assert.False(stream.Host.IsFlipDone(stream.Handle, -1));
        });
        Assert.True(stream.Host.IsFlipDone(stream.Handle, -1));
        VideoOutExports.CompleteFlip(request);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OnlyACpuFlipShowsItsPictureWithoutWaitingForTheCapture(bool gpuQueued)
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var stream = new FlipStream(fixture.Vulkan!);
        using var surface = new FlipSurface(stream);
        ulong request = 0;
        stream.Run(() =>
        {
            if (gpuQueued)
            {
                request = stream.Host.PrepareFlip(0, stream.Handle, 0, 0, 5);
                stream.Host.RecordEndOfPipe(new(EndOfPipeWriteKind.Flip, 1, FlipIndex: 0, FlipRequestId: request));
                stream.Host.Flush();
                return;
            }

            Assert.Equal(0, VideoOutExports.TryReserveFlipRequest(stream.Handle, 0, 0, 5, false, out request));
            stream.Host.PrepareCpuFlip(stream.Handle, 0, request);
        }, _ => { });
        Assert.Equal(gpuQueued, surface.PeekRequiredTick() != 0);
        Assert.Equal(gpuQueued, stream.Presenter.GetField<ulong>("_cpuFlipTick") == 0);
        stream.Presenter.SetField("_window", RuntimeHelpers.GetUninitializedObject(typeof(SdlHostWindow)));
        Assert.True(stream.Host.IsFlipPictureWaiting(request));
        Assert.Equal(request, surface.Dequeue());
        Assert.False(stream.Host.IsFlipPictureWaiting(request));
        VideoOutExports.MarkFlipPresented(request);
    }

    [Fact]
    public void OrderedPortChangeWaitsForAnAdmittedFlip()
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var stream = new FlipStream(fixture.Vulkan!);
        var changed = false;
        stream.Run(() =>
        {
            var id = stream.Host.PrepareFlip(stream.Handle, -1, 0, 23);
            stream.Presenter.InvokeMethod("RunOrderedVideoOutChange", (Action)(() =>
            {
                Assert.True(stream.Host.IsFlipDone(stream.Handle, -1));
                changed = true;
            }));
            stream.Host.RecordEndOfPipe(new(EndOfPipeWriteKind.Flip, 1, FlipIndex: -1, FlipRequestId: id));
        }, waiting =>
        {
            Assert.True(waiting);
            Assert.False(changed);
            Assert.False(stream.Host.IsFlipDone(stream.Handle, -1));
        });
        Assert.True(changed);
    }

    // Register a small display surface without starting a window. Capture still uses
    // the real image cache, device allocation, barriers, Vulkan copy and presentation FIFO.
    private sealed class FlipSurface : IDisposable
    {
        private const BindingFlags Static = BindingFlags.Static | BindingFlags.NonPublic;
        private readonly FlipStream _stream;
        private readonly IDictionary _snapshots;
        private readonly object _queue = typeof(VulkanVideoPresenter).GetField("_pendingGuestImagePresentations", Static)!.GetValue(null)!;
        private readonly FieldInfo _latest = typeof(VulkanVideoPresenter).GetField("_latestPresentation", Static)!;
        private readonly object? _previousLatest;
        internal readonly ulong Address;

        internal FlipSurface(FlipStream stream)
        {
            _stream = stream;
            Assert.Empty((IEnumerable)_queue);
            _previousLatest = _latest.GetValue(null);
            Address = stream.Presenter.Harness.MapBacked(0x10000, GuestPageProtection.Read | GuestPageProtection.Write);
            var groups = (Array)stream.Port.GetType().GetProperty("Groups")!.GetValue(stream.Port)!;
            var group = Activator.CreateInstance(groups.GetType().GetElementType()!)!;
            var attribute = group.GetType().GetProperty("Attribute")!;
            attribute.SetValue(group, Activator.CreateInstance(attribute.PropertyType, [0x8000000022000000UL, 0u, 0u, 64u, 64u, 64u, 0UL]));
            groups.SetValue(group, 0);
            stream.Slot.GetType().GetProperty("GroupIndex")!.SetValue(stream.Slot, 0);
            stream.Slot.GetType().GetProperty("AddressLeft")!.SetValue(stream.Slot, Address);
            var versions = PresenterUnderTest.PresenterType.GetField("_guestImageVersions", PresenterUnderTest.InstanceMembers)!;
            _snapshots = (IDictionary)Activator.CreateInstance(versions.FieldType)!;
            stream.Presenter.SetField("_guestImageVersions", _snapshots);
            stream.Presenter.SetField("_flipSnapshotPoolGate", new object());
        }

        internal PendingGuestPublications.Entry? PeekPublication()
        {
            var frame = _queue.GetType().GetMethod("Peek")!.Invoke(_queue, null)!;
            return (PendingGuestPublications.Entry?)frame.GetType().GetProperty("Publication")!.GetValue(frame);
        }

        internal ulong PeekRequiredTick()
        {
            var frame = _queue.GetType().GetMethod("Peek")!.Invoke(_queue, null)!;
            return (ulong)frame.GetType().GetProperty("RequiredTick")!.GetValue(frame)!;
        }

        internal ulong Dequeue()
        {
            var frame = _queue.GetType().GetMethod("Dequeue")!.Invoke(_queue, null)!;
            Assert.Equal(Address, frame.GetType().GetProperty("GuestImageAddress")!.GetValue(frame));
            Assert.True(_snapshots.Contains(frame.GetType().GetProperty("GuestImageVersion")!.GetValue(frame)!));
            return (ulong)frame.GetType().GetProperty("FlipRequestId")!.GetValue(frame)!;
        }

        public void Dispose()
        {
            _queue.GetType().GetMethod("Clear")!.Invoke(_queue, null);
            _latest.SetValue(null, _previousLatest);
            _stream.Presenter.Run(() =>
            {
                _stream.Presenter.Harness.Scheduler.Finish();
                foreach (var snapshot in _snapshots.Values) _stream.Presenter.InvokeMethod("DestroyGuestImage", snapshot);
                _snapshots.Clear();
            });
        }
    }

    private delegate bool EarlyReader(ulong address, Span<byte> bytes);

    // The words in front of a queued store are read at once, but not behind stores that the card has still to report.
    [Fact]
    public void AnEarlyReadIsRefusedBehindUnreportedStores()
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan, shaderInt64: true)) return;
        using var stream = new FlipStream(fixture.Vulkan!);
        // Atomically add one through a descriptor in s[0:3].
        var header = stream.RegisterCompute([0x7E000281, 0xE0C80000, 0x80000000, 0xBF810000]);
        var output = header + 0x4000;
        stream.Write(output, 17);
        stream.Run(() =>
        {
            var compute = stream.Interpreter.TypedRegisters.Shader.Compute;
            compute.Address = header + 0x1000;
            compute.ThreadsX = compute.ThreadsY = compute.ThreadsZ = 1;
            compute.UserScalarCount = 4;
            compute.UserScalars.SetRange(0, [(uint)output, (uint)(output >> 32), 4, 0], UserScalarKind.Unknown);
            stream.Translation.Dispatch(1, 1, 1, 1, 0x8041);
            Assert.True(stream.Translation.PendingWrites!.HasPending(output, 4));

            var read = PresenterUnderTest.PresenterType.GetMethods(PresenterUnderTest.InstanceMembers)
                .Single(static method => method.Name.EndsWith(".TryReadBeforeDispatch")).CreateDelegate<EarlyReader>(stream.Presenter.Instance);
            var word = new byte[4];
            Assert.True(read(output, word));
            Assert.Equal(17u, BitConverter.ToUInt32(word));
            stream.Presenter.Harness.Cache.NoteDeviceAddressWriter();
            Assert.False(read(output, word));
        }, static _ => { });
    }

    // The V# bounds the index alone. The program stays in its record, so the bytes behind the last one do not wait for its dispatches. The second one
    // loads another format, for which no module is there yet, so a worker resolves it.
    [Theory]
    [InlineData(20u)]
    [InlineData(22u)]
    public void ADeferredWriterLeavesTheBytesBehindItsRecords(uint format)
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan, shaderInt64: true)) return;
        using var stream = new FlipStream(fixture.Vulkan!);
        // Load a value through s[4:7] and atomically add one through s[0:3].
        var header = stream.RegisterCompute([0x7E000281, 0xE0000000, 0x80010100, 0xE0C80000, 0x80000000, 0xBF810000]);
        var (first, second, loaded) = (header + 0x4000, header + 0x6000, header + 0x8000);
        stream.Run(() =>
        {
            var compute = stream.Interpreter.TypedRegisters.Shader.Compute;
            compute.Address = header + 0x1000;
            compute.ThreadsX = compute.ThreadsY = compute.ThreadsZ = 1;
            compute.UserScalarCount = 8;
            compute.UserScalars.SetRange(0, [(uint)first, (uint)(first >> 32) | 4u << 16, 16, 1u << 28,
                (uint)loaded, (uint)(loaded >> 32) | 4u << 16, 1, 20u << 12 | 4], UserScalarKind.Unknown);
            stream.Translation.Dispatch(1, 1, 1, 1, 0x8041);
            var runs = stream.Translation.DispatchRuns!;
            compute.UserScalars.Set(0, (uint)second, UserScalarKind.Unknown);
            compute.UserScalars.Set(7, format << 12 | 4, UserScalarKind.Unknown);
            Assert.Equal(DeferredIssue.Issued, runs.TryIssue(new DeferredIssueSite(), 1, 1, 1, 0x8041, 0));
            Assert.False(runs.IsOpen);
            var pending = stream.Translation.PendingWrites!;
            foreach (var output in new[] { first, second })
                Assert.Equal((true, false), (pending.HasPending(output + 60, 4), pending.HasPending(output + 64, 4)));
            Assert.Null(runs.Barrier());
        }, static _ => { });
    }

    [Theory]
    [InlineData(false, 0x8041u)]
    [InlineData(true, 0x8041u)]
    [InlineData(true, 0x8061u)]
    [InlineData(false, 0x8041u, true)]
    [InlineData(false, 0x8041u, false, true)]
    [InlineData(true, 0x8061u, false, true)]
    [InlineData(false, 0x8041u, false, false, true)]
    [InlineData(false, 0x8041u, false, false, false, true)]
    [InlineData(true, 0x8061u, false, false, false, true)]
    [InlineData(false, 0x8041u, false, false, false, true, true)]
    [InlineData(true, 0x8061u, false, false, false, true, false, 1)]
    [InlineData(false, 0x8041u, false, false, true, true)]
    public void TheFirstDeferredWriterPublishesItsFullRangeBeforeTheFollowingLabel(bool indirect, uint initiator, bool ordered = false, bool registers = false, bool retry = false, bool repeat = false, bool storeBeside = false, int queueId = 0)
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan, shaderInt64: true)) return;
        using var stream = new FlipStream(fixture.Vulkan!, queueId);
        // Atomically add one through a descriptor in s[0:3] or loaded through s[0:1].
        var header = stream.RegisterCompute(registers ? [0x7E000281, 0xE0C80000, 0x80000000, 0xBF810000]
            : [0xF4080100, 0xFA000000, 0x7E000281, 0xE0C80000, 0x80010000, 0xBF810000]);
        var presenter = stream.Presenter;
        var memory = presenter.Harness;
        var (code, table) = (header + 0x1000, header + 0x2000);
        var (output, next, label) = (header + 0x4000, header + 0x6000, header + 0x8000);
        stream.Write(table, (uint)output, (uint)(output >> 32), 4, 0, (uint)output, (uint)(output >> 32), 64, 0);
        stream.Write(table + 32, 2, 1, 1, 1, 1, 1);
        stream.Write(output + 16, (uint)next, (uint)(next >> 32), 64, 0);
        var gate = new RenderHostDeviceTests.PausingMemory(memory.Memory, table + 16, 1, "SharpEmu deferred dispatch");
        if (!repeat) presenter.SetField("_guestMemory", gate);
        stream.Run(() =>
        {
            var compute = stream.Interpreter.TypedRegisters.Shader.Compute;
            compute.Address = code;
            compute.ThreadsX = compute.ThreadsY = compute.ThreadsZ = 1;
            var address = registers ? output : table;
            compute.UserScalarCount = registers ? (byte)4 : (byte)2;
            compute.UserScalars.SetRange(0, [(uint)address, (uint)(address >> 32)], UserScalarKind.Unknown);
            if (registers) compute.UserScalars.Set(2, 4, UserScalarKind.Unknown);
            var groups = indirect ? 0u : 1u;
            void Dispatch() => stream.Translation.Dispatch(1, groups, groups, groups, initiator, indirect ? table + 44 : 0);
            Dispatch();
            var runs = stream.Translation.DispatchRuns!;
            var arguments = indirect ? table + 32 : 0;
            if (indirect && registers)
            {
                var window = stream.Interpreter.IndirectArguments!;
                window.Fetch(table + 32, 12);
                Assert.True(window.Overlaps(table + 32, 12));
            }
            void Issue(ulong counts) => Assert.Equal(DeferredIssue.Issued, runs.TryIssue(new DeferredIssueSite(), groups, groups, groups, initiator, counts));
            if (retry)
            {
                // The previous dispatch still owns this descriptor. The following table is readable.
                compute.UserScalars.Set(0, (uint)output, UserScalarKind.Unknown);
                Issue(arguments);
                Assert.NotNull(runs.Barrier());
                if (repeat) compute.UserScalars.Set(0, (uint)table, UserScalarKind.Unknown);
                else Assert.Null(runs.Barrier());
            }
            if (registers) compute.UserScalars.Set(2, 64, UserScalarKind.Unknown);
            else if (repeat)
            {
                stream.Write(table + 8, 64);
                // Something queued over the page, but not over the descriptor.
                if (storeBeside) stream.Host.TryDeferEndOfPipe(0, new(EndOfPipeWriteKind.Write32, 1, table + 0x800, 1, WaitForGpu: true));
            }
            else compute.UserScalars.Set(0, (uint)table + 16, UserScalarKind.Unknown);
            Issue(arguments);
            var published = registers || repeat;
            try
            {
                if (!published) Assert.True(gate.Paused.Wait(TimeSpan.FromSeconds(3)));
                Assert.Equal(!published, runs.IsOpen);
                Assert.Equal(published, stream.Translation.PendingWrites!.HasPending(output + 60, 4));
            }
            finally { gate.Resume.Set(); }
            Assert.Null(runs.Barrier());
            Assert.True(stream.Translation.PendingWrites!.HasPending(output + 60, 4));
            if (ordered)
            {
                stream.Host.NoteGuestSync();
                // A later writer to the same range must not hide the ordered one.
                stream.Translation.Dispatch(1, 1, 1, 1, initiator);
            }
            compute.UserScalars.Set(0, registers ? (uint)next : (uint)output + 16, UserScalarKind.Unknown);
            Dispatch();
            if (!ordered) Assert.True(stream.Translation.PendingWrites.HasPending(next + 60, 4));
            compute.UserScalars.Set(0, registers ? (uint)output : (uint)table + 16, UserScalarKind.Unknown);
            if (indirect)
            {
                if (repeat) presenter.SetField("_guestMemory", gate);
                Issue(output + 16);
                Assert.NotNull(runs.Barrier());
            }
            Assert.True(stream.Host.TryDeferEndOfPipe(0, new(EndOfPipeWriteKind.Write32, 1, label, 17, WaitForGpu: true)));
        }, waiting =>
        {
            Assert.Equal(ordered, waiting);
            Assert.Equal(0u, memory.ReadUInt32(label));
        });
        Assert.Equal(17u, memory.ReadUInt32(label));
        var buffer = memory.Cache.GetBuffer(memory.Cache.FindBuffer(output, 4));
        Assert.Equal(indirect || ordered ? 3u : 2u, BitConverter.ToUInt32(memory.ReadBack(buffer, buffer.Offset(output), 4)));
        buffer = memory.Cache.GetBuffer(memory.Cache.FindBuffer(next, 4));
        Assert.Equal(1u, BitConverter.ToUInt32(memory.ReadBack(buffer, buffer.Offset(next), 4)));
    }

    // Two dispatches in a row read their counts from one record, and the program overwrites the record. The second one still runs the
    // counts the command processor had fetched, also when the program is known already.
    [Fact]
    public void ARepeatedDispatchLeavesTheCountsItOverwritesToTheNextOne()
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan, shaderInt64: true)) return;
        using var stream = new FlipStream(fixture.Vulkan!);
        // Each group adds one behind the counts and stores 7 over the first of them.
        var header = stream.RegisterCompute([0x7E000281, 0x7E020287, 0xE0C8000C, 0x80000000, 0xE0700000, 0x80000100, 0xBF810000]);
        var memory = stream.Presenter.Harness;
        var (code, elsewhere, record, packets) = (header + 0x1000, header + 0x2000, header + 0x4000, header + 0x8000);
        const uint initiator = 0x8041;
        stream.Write(record, 72, 1, 1, 0);
        uint[] dispatch = [PacketHeader.Make(4, PacketOpcode.DispatchIndirect), (uint)record, (uint)(record >> 32), initiator];
        uint[] words = [.. dispatch, .. dispatch];
        stream.Write(packets, words);
        stream.Run(() =>
        {
            var compute = stream.Interpreter.TypedRegisters.Shader.Compute;
            compute.Address = code;
            compute.ThreadsX = compute.ThreadsY = compute.ThreadsZ = 1;
            compute.UserScalarCount = 4;
            compute.UserScalars.SetRange(0, [(uint)elsewhere, (uint)(elsewhere >> 32)], UserScalarKind.Unknown);
            compute.UserScalars.Set(2, 16, UserScalarKind.Unknown);
            stream.Translation.Dispatch(1, 1, 1, 1, initiator);
            compute.UserScalars.Set(0, (uint)record, UserScalarKind.Unknown);
            stream.Interpreter.Process(new PacketCursorStack(), packets, (uint)words.Length, System.Runtime.InteropServices.MemoryMarshal.AsBytes(words.AsSpan()).ToArray());
        }, static _ => { });
        var buffer = memory.Cache.GetBuffer(memory.Cache.FindBuffer(record, 16));
        var result = memory.ReadBack(buffer, buffer.Offset(record), 16);
        Assert.Equal((7u, 144u), (BitConverter.ToUInt32(result), BitConverter.ToUInt32(result, 12)));
    }

    private sealed class FlipStream : IDisposable, IEndOfPipeSink
    {
        private static readonly Type ThreadType = typeof(VulkanVideoPresenter).GetNestedType("CommandThread", BindingFlags.NonPublic)!;
        internal readonly PresenterUnderTest Presenter;
        internal ICommandStreamHost Host => (ICommandStreamHost)Presenter.Instance;
        internal readonly GpuCommandInterpreter Interpreter;
        internal readonly AgcExports.CommandStreamTranslation Translation;
        private readonly CpuContext _context;
        private readonly FatalScope _fatal = new();
        internal readonly int Handle;
        internal object Port => ((IDictionary)typeof(VideoOutExports).GetField("_ports", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!)[Handle]!;
        internal object Slot => ((Array)Port.GetType().GetProperty("BufferSlots")!.GetValue(Port)!).GetValue(0)!;
        internal Action? Interrupt;

        internal void Write(ulong address, params uint[] words) =>
            Presenter.Harness.Write(address, System.Runtime.InteropServices.MemoryMarshal.AsBytes(words.AsSpan()).ToArray());

        internal ulong RegisterCompute(uint[] program)
        {
            Presenter.LoadRenderingCommands();
            Presenter.SetField("_minStorageBufferOffsetAlignment", 256UL);
            var header = Presenter.Harness.MapBacked(0x10000, ImageCacheTestSupport.ReadWrite);
            Write(header + 0x1000, program);
            Write(header, 0x34333231, 0x18);
            Write(header + 0x20, 0xE0);
            Write(header + 0x44, (uint)program.Length * sizeof(uint));
            Write(header + 0x5C, 2);
            Write(header + 0x100, 0x20C, 0, 0x20D, 0);
            Assert.Equal(0, AgcExports.CreateShader(new CpuContext(Presenter.Harness.Memory, Generation.Gen5)
                { [CpuRegister.Rsi] = header, [CpuRegister.Rdx] = header + 0x1000 }));
            return header;
        }

        internal FlipStream(HeadlessVulkan vulkan, int queueId = 0)
        {
            Presenter = new(vulkan);
            _context = new CpuContext(Presenter.Harness.Memory, Generation.Gen5);
            Handle = VideoOutExports.VideoOutOpen(_context);
            Assert.True(Handle > 0);
            Interpreter = Presenter.GetField<CommandStreamQueue>("_commandStream").GetInterpreter(queueId);
            Translation = AgcExports.CreateCommandStreamTranslation(Host.Memory, Host);
            Presenter.SetField("_translation", Translation);
            Presenter.SetField("_endOfPipe", new EndOfPipe(this, (IFlipSubmitter)Presenter.Instance));
            Translation.BeginSubmission(queueId, 1, Interpreter);
        }

        internal bool SawIndexedDraw
        {
            get
            {
                var state = typeof(AgcExports.CommandStreamTranslation).GetField("_current", PresenterUnderTest.InstanceMembers)!.GetValue(Translation)!;
                return (bool)state.GetType().GetProperty("SawIndexedDraw")!.GetValue(state)!;
            }
        }

        public void TriggerInterrupt(int eventId, uint contextId) => Interrupt?.Invoke();

        // Release the render consumer only after the parser finishes or parks in a synchronous
        // call. Both sides use the real command-thread FIFO and the presenter submission scheduler.
        internal void Run(Action parse, Action<bool> beforeDrain)
        {
            using var parsed = new ManualResetEventSlim();
            ExceptionDispatchInfo? failure = null;
            Func<SliceResult> produce = () =>
            {
                if (parsed.IsSet) return SliceResult.NoWork;
                try { parse(); }
                catch (Exception e) { failure = ExceptionDispatchInfo.Capture(e); }
                finally { parsed.Set(); }
                return SliceResult.Completed;
            };
            var thread = Activator.CreateInstance(ThreadType, [Presenter.Instance, Presenter.GetField<CommandStreamQueue>("_commandStream"),
                Presenter.Harness.Memory, (Action<AgcExports.DeferredWork>)Translation.RunDeferred, produce])!;
            Presenter.SetField("_commandThread", thread);
            Translation.Sink = (AgcExports.IDeferredWorkSink)thread;
            var batch = ThreadType.GetMethod("RunBatch")!.CreateDelegate<Func<long, int, Action, int>>(thread);
            var stop = ThreadType.GetMethod("Stop")!.CreateDelegate<Action<Action>>(thread);
            void Drain() => Presenter.Run(() => batch(long.MaxValue, int.MaxValue, static () => { }));
            var parked = ThreadType.GetField("_waitingForSync", PresenterUnderTest.InstanceMembers)!;
            var waitingSequence = ThreadType.GetField("_waitingForSequence", PresenterUnderTest.InstanceMembers)!;
            ThreadType.GetMethod("Start")!.Invoke(thread, null);
            try
            {
                Assert.True(SpinWait.SpinUntil(() => parsed.IsSet || (bool)parked.GetValue(thread)! ||
                    (long)waitingSequence.GetValue(thread)! != long.MaxValue, 5000));
                failure?.Throw();
                beforeDrain(!parsed.IsSet);
                Assert.True(SpinWait.SpinUntil(() => { Drain(); return parsed.IsSet; }, 5000));
                failure?.Throw();
                Drain();
                Presenter.Run(() =>
                {
                    Presenter.Harness.Scheduler.Finish();
                    Presenter.Harness.Scheduler.WaitForAllPriorityOperations();
                });
            }
            finally
            {
                stop(parsed.IsSet ? static () => { } : Drain);
                Translation.Sink = null;
                Presenter.SetField("_commandThread", null!);
            }
        }

        public void Dispose()
        {
            _context[CpuRegister.Rdi] = (ulong)Handle;
            VideoOutExports.VideoOutClose(_context);
            Presenter.Dispose();
            _fatal.Dispose();
        }
    }
}
