// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.GpuCommands;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.GpuCommands;

// A release or a flip the CPU can observe lands after the older compute submissions that can still run, a soft wait included, and never
// waits for one that is blocked. Behind a graphics submission the younger lists it kicked with a label count too; other younger work
// stays behind the release.
[Collection(CommandStreamQueueStateCollection.Name)]
public sealed class ReleaseOrderTests
{
    private const ulong Label = StreamRunner.LabelAddress;
    private const ulong SecondLabel = StreamRunner.LabelAddress + 0x10;
    private const ulong Graphics = StreamRunner.CommandAddress;
    private const ulong SecondGraphics = StreamRunner.CommandAddress + 0x400;
    private const ulong Compute = StreamRunner.DataAddress;
    private const uint FirstCompute = 0x20;

    private static uint[] Release32(ulong label, uint value) =>
        StreamRunner.Packet(PacketOpcode.ReleaseMemory, 0x28u | (5u << 8), 1u << 29,
            StreamRunner.Low(label), StreamRunner.High(label), value, 0, 0);

    private static uint[] Wait32(uint function, ulong address, uint reference) =>
        StreamRunner.Packet(PacketOpcode.WaitRegisterMemory, function | 0x10u,
            StreamRunner.Low(address), StreamRunner.High(address), reference, 0xFFFF_FFFFu, 0);

    private static uint[] Instances(uint count) => StreamRunner.Packet(PacketOpcode.NumInstances, count);

    private static (RecordingCommandStreamHost Host, CommandStreamQueue Queue) NewQueue(bool softWaits = false)
    {
        var host = new RecordingCommandStreamHost();
        var queue = new CommandStreamQueue(host)
        {
            Landings = softWaits ? new EndOfPipeLandings { CapTicks = long.MaxValue } : null,
        };
        return (host, queue);
    }

    private static void Enqueue(RecordingCommandStreamHost host, CommandStreamQueue queue, uint? computeQueue, ulong address,
        ulong submission, params uint[][] packets)
    {
        var words = StreamRunner.Concat(packets);
        host.WriteWords(address, words);
        if (computeQueue is { } compute)
        {
            queue.EnqueueCompute(compute, address, (uint)words.Length, submission, null);
        }
        else
        {
            queue.EnqueueGraphics(address, (uint)words.Length, submission, null);
        }
    }

    // The queue that ran last holds no other queue back, so a younger graphics submission can start before its next one.
    private static void RunOnFirstCompute(RecordingCommandStreamHost host, CommandStreamQueue queue)
    {
        Enqueue(host, queue, FirstCompute, Compute + 0x200, 9, Instances(1));
        Assert.Equal(SliceResult.Completed, queue.ProcessOne());
    }

    [Fact]
    public void GraphicsReleaseLandsAfterAnOlderRunnableComputeSubmission()
    {
        var (host, queue) = NewQueue();
        RunOnFirstCompute(host, queue);
        Enqueue(host, queue, FirstCompute, Compute, 1, Instances(5));
        Enqueue(host, queue, null, Graphics, 2, Release32(Label, 1));

        // The round robin reaches the graphics queue first; its release lets the older compute submission run.
        Assert.Equal(SliceResult.BlockedWithoutProgress, queue.ProcessOne());
        Assert.Equal(0u, host.ReadDword(Label));

        Assert.Equal(SliceResult.Completed, queue.ProcessOne());
        Assert.Equal(5u, queue.GetInterpreter(1).InstanceCount);
        Assert.Equal(0u, host.ReadDword(Label));

        Assert.Equal(SliceResult.Completed, queue.ProcessOne());
        Assert.Equal(1u, host.ReadDword(Label));
        Assert.Equal(SliceResult.NoWork, queue.ProcessOne());
    }

    [Fact]
    public void YoungerComputeSubmissionDoesNotOvertakeAWaitingRelease()
    {
        // The next frame's cull was submitted without a wait and ran while this frame's graphics submission waited at a
        // release: it overwrote the flags that submission had not read yet.
        var (host, queue) = NewQueue();
        RunOnFirstCompute(host, queue);
        Enqueue(host, queue, FirstCompute, Compute, 1, Instances(5));
        Enqueue(host, queue, null, Graphics, 2, Release32(Label, 1), Instances(3));
        Enqueue(host, queue, FirstCompute + 1, Compute + 0x100, 3, Instances(7));

        Assert.Equal(SliceResult.BlockedWithoutProgress, queue.ProcessOne());
        Assert.Equal(SliceResult.Completed, queue.ProcessOne());
        Assert.Equal(5u, queue.GetInterpreter(1).InstanceCount);

        Assert.Equal(SliceResult.Completed, queue.ProcessOne());
        Assert.Equal(1u, host.ReadDword(Label));
        Assert.Equal(3u, queue.GetInterpreter(0).InstanceCount);
        Assert.Equal(1u, queue.GetInterpreter(2).InstanceCount);

        Assert.Equal(SliceResult.Completed, queue.ProcessOne());
        Assert.Equal(7u, queue.GetInterpreter(2).InstanceCount);
        Assert.Equal(SliceResult.NoWork, queue.ProcessOne());
    }

    // A graphics submission that starts with a block of one wait, on a predicate the GPU still writes. Returns its readback.
    private static TaskCompletionSource EnqueueConditionalWait(RecordingCommandStreamHost host, CommandStreamQueue queue, ulong label)
    {
        const ulong predicate = StreamRunner.DataAddress + 0x800;
        var readback = new TaskCompletionSource();
        host.GpuWrittenCommandData = (address, size) => !readback.Task.IsCompleted && address < predicate + 4 && predicate < address + size;
        host.GuestReadback = _ => readback.Task;
        var wait = Wait32(3, label, 1);
        Enqueue(host, queue, null, Graphics, 2,
            StreamRunner.Packet(PacketOpcode.ConditionalExecute, StreamRunner.Low(predicate), StreamRunner.High(predicate), 0, (uint)wait.Length),
            wait, Instances(3));
        return readback;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OlderComputeSubmissionMeetsAConditionalWaitBeforeItsPredicateArrives(bool softWaits)
    {
        var (host, queue) = NewQueue(softWaits);
        RunOnFirstCompute(host, queue);
        Enqueue(host, queue, FirstCompute, Compute, 1, Release32(Label, 1));
        EnqueueConditionalWait(host, queue, Label);

        Assert.Equal(SliceResult.BlockedWithoutProgress, queue.ProcessOne());
        Assert.Equal(SliceResult.Completed, queue.ProcessOne());
        Assert.Equal(1u, host.ReadDword(Label));

        Assert.Equal(SliceResult.Completed, queue.ProcessOne());
        Assert.Equal(3u, queue.GetInterpreter(0).InstanceCount);
        Assert.Empty(host.OperandReads);
        Assert.Equal(SliceResult.NoWork, queue.ProcessOne());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void YoungerComputeSubmissionDoesNotOvertakeAPauseForAPredicate(bool softWaits)
    {
        // The GPU would have run on past the block, whose predicate is zero.
        var (host, queue) = NewQueue(softWaits);
        RunOnFirstCompute(host, queue);
        var readback = EnqueueConditionalWait(host, queue, Label);
        Enqueue(host, queue, FirstCompute + 1, Compute + 0x100, 3, Instances(7));

        Assert.Equal(SliceResult.BlockedWithoutProgress, queue.ProcessOne());
        Assert.Equal(SliceResult.AllBlocked, queue.ProcessOne());
        Assert.Equal(1u, queue.GetInterpreter(2).InstanceCount);

        readback.SetResult();
        queue.NotifyPublicationCompleted();
        Assert.Equal(SliceResult.Completed, queue.ProcessOne());
        Assert.Equal(3u, queue.GetInterpreter(0).InstanceCount);
        Assert.Equal(1u, queue.GetInterpreter(2).InstanceCount);
        Assert.Equal(SliceResult.Completed, queue.ProcessOne());
        Assert.Equal(7u, queue.GetInterpreter(2).InstanceCount);
        Assert.Equal(SliceResult.NoWork, queue.ProcessOne());
    }

    [Fact]
    public void ShutdownReadsThePredicateInsteadOfPausingForIt()
    {
        // The render thread drains the queue then, and the readback needs that thread.
        var (host, queue) = NewQueue();
        _ = EnqueueConditionalWait(host, queue, Label);
        Assert.Equal(SliceResult.BlockedWithoutProgress, queue.ProcessOne());

        queue.StopAccepting();
        Assert.Equal(IdleOutcome.Completed, queue.DrainForShutdown(cancelBlockedOnNoProgress: true));
        Assert.Equal(3u, queue.GetInterpreter(0).InstanceCount);
    }

    [Fact]
    public void ReleaseLandsWhileAnOlderComputeSubmissionWaitsForIt()
    {
        var (host, queue) = NewQueue();
        RunOnFirstCompute(host, queue);
        Enqueue(host, queue, FirstCompute, Compute, 1, Wait32(3, Label, 1), Instances(5));
        Enqueue(host, queue, null, Graphics, 2, Release32(Label, 1));

        Assert.Equal(SliceResult.BlockedWithoutProgress, queue.ProcessOne());
        // The compute wait is unmet and blocks; the release then lands instead of waiting for it.
        Assert.Equal(SliceResult.BlockedWithoutProgress, queue.ProcessOne());
        Assert.Equal(1u, queue.GetInterpreter(1).InstanceCount);

        Assert.Equal(SliceResult.Completed, queue.ProcessOne());
        Assert.Equal(1u, host.ReadDword(Label));

        Assert.Equal(SliceResult.Completed, queue.ProcessOne());
        Assert.Equal(5u, queue.GetInterpreter(1).InstanceCount);
        Assert.Equal(SliceResult.NoWork, queue.ProcessOne());
    }

    [Fact]
    public void OlderComputeSubmissionStopsWaitingSoftlyForTheRelease()
    {
        var (host, queue) = NewQueue(softWaits: true);
        Enqueue(host, queue, null, Graphics, 1, Release32(Label, 1));
        Assert.Equal(SliceResult.Completed, queue.ProcessOne());
        Assert.Equal(1u, host.ReadDword(Label));
        Enqueue(host, queue, FirstCompute, Compute, 2, Wait32(3, Label, 1), Instances(5));
        Enqueue(host, queue, null, SecondGraphics, 3, Release32(SecondLabel, 1));

        // The compute wait the first release has met is soft while that release has not completed on the GPU and the graphics
        // queue can run.
        Assert.Equal(SliceResult.BlockedWithoutProgress, queue.ProcessOne());
        Assert.Equal(1u, queue.GetInterpreter(1).InstanceCount);

        // The second release waits for the older compute submission, which then runs without its soft wait.
        Assert.Equal(SliceResult.BlockedWithoutProgress, queue.ProcessOne());
        Assert.Equal(0u, host.ReadDword(SecondLabel));
        Assert.Equal(SliceResult.Completed, queue.ProcessOne());
        Assert.Equal(5u, queue.GetInterpreter(1).InstanceCount);
        Assert.Equal(0u, host.ReadDword(SecondLabel));

        Assert.Equal(SliceResult.Completed, queue.ProcessOne());
        Assert.Equal(1u, host.ReadDword(SecondLabel));
        Assert.Equal(SliceResult.NoWork, queue.ProcessOne());
    }

    [Fact]
    public void TwoReleasesWaitingForOlderBlockedWorkBothLand()
    {
        // Round-robin order: release, older blocked work, release, older blocked work. A retry from each waiting release
        // used to unblock the work the other one checks next, so neither release ever landed.
        var (host, queue) = NewQueue();
        const ulong neverWritten = Label + 0x40;
        Enqueue(host, queue, FirstCompute + 1, Compute + 0x100, 1, Wait32(3, neverWritten, 1));
        Enqueue(host, queue, FirstCompute + 3, Compute + 0x200, 2, Wait32(3, neverWritten + 0x10, 1));
        Enqueue(host, queue, FirstCompute, Compute, 3, Release32(Label, 1));
        Enqueue(host, queue, FirstCompute + 2, Compute + 0x300, 4, Release32(SecondLabel, 1));

        var slices = 0;
        while ((host.ReadDword(Label) == 0 || host.ReadDword(SecondLabel) == 0) && slices < 24)
        {
            queue.ProcessOne();
            slices++;
        }

        Assert.Equal((1u, 1u), (host.ReadDword(Label), host.ReadDword(SecondLabel)));
        Assert.True(slices < 24, $"the releases took {slices} slices");

        // The last completion retries the two waits once each; then the queue rests instead of spinning.
        var settle = 0;
        while (queue.ProcessOne() != SliceResult.AllBlocked && settle < 4)
        {
            settle++;
        }

        Assert.True(settle < 4, $"the queue did not settle after {settle} slices");
    }

    // The graphics queue kicks compute work with a label and ends the frame with a label or a flip. The CPU waits for that end alone
    // and then gives the memory of the compute work away.
    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(true, true, true)]
    [InlineData(true, false, false, true)]
    [InlineData(true, true, true, true)]
    public void TheEndOfAFrameLandsAfterTheComputeWorkItKicked(bool graphicsFirst, bool flips, bool peeks, bool request = false)
    {
        var (host, queue) = NewQueue();
        host.PeeksWaits = peeks;
        void Kicked() => Enqueue(host, queue, FirstCompute, Compute, 1, Wait32(3, SecondLabel, 7), Instances(5));
        if (!graphicsFirst)
        {
            Kicked();
            queue.ProcessOne();
        }

        Enqueue(host, queue, null, Graphics, 2, Release32(SecondLabel, 7), Instances(2),
            flips ? StreamRunner.CustomPacket(PacketOpcode.Nop, PacketCustomCode.Flip, 1, 0, 1, 0, 0) : Release32(Label, 7));
        // What another CPU thread asks for in between runs behind the graphics commands alone.
        var asked = 0;
        if (request) Assert.True(queue.TryEnqueueControlBarrier(() => asked++, static () => { }));
        if (graphicsFirst) Kicked();
        bool Ended() => flips ? host.Calls.Any(static call => call.StartsWith("prepare_flip")) : host.ReadDword(Label) == 7;

        for (var slice = 0; slice < 24 && !Ended(); slice++) queue.ProcessOne();
        Assert.Equal((true, 5u, 0), (Ended(), queue.GetInterpreter(1).InstanceCount, asked));
        while (queue.ProcessOne() != SliceResult.NoWork) { }
        Assert.Equal(request ? 1 : 0, asked);
    }

    // Two older submissions meet each other's waits in turns, more often than a release checks without anything getting on.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReleaseLandsAfterOlderWorkThatTakesManyTurns(bool peeks)
    {
        const uint turns = 400;
        var (host, queue) = NewQueue();
        host.PeeksWaits = peeks;
        List<uint[]> ping = [], pong = [];
        for (uint turn = 1; turn <= turns; turn++)
        {
            ping.AddRange([Release32(SecondLabel, turn), Wait32(3, SecondLabel + 4, turn)]);
            pong.AddRange([Wait32(3, SecondLabel, turn), Release32(SecondLabel + 4, turn)]);
        }

        Enqueue(host, queue, FirstCompute, Graphics + 0x2_0000, 1, [.. ping]);
        Enqueue(host, queue, FirstCompute + 1, Graphics + 0x4_0000, 2, [.. pong, Instances(5)]);
        Enqueue(host, queue, null, Graphics, 3, Release32(Label, 1));

        for (var slice = 0; slice < 16 * turns && host.ReadDword(Label) == 0; slice++) queue.ProcessOne();
        Assert.Equal((1u, 5u), (host.ReadDword(Label), queue.GetInterpreter(2).InstanceCount));
    }

    // Work the host holds back goes on once the host lets it. The release stays blocked until then instead of landing or spinning.
    [Fact]
    public void ReleaseWaitsForWorkTheHostHoldsBack()
    {
        var (host, queue) = NewQueue();
        var held = true;
        host.DeferredLabelRead = (int _, ulong address, ulong _, out bool deferred, out ulong value) =>
        {
            (deferred, value) = (false, 0);
            return !held || address != SecondLabel;
        };
        Enqueue(host, queue, FirstCompute, Compute, 1, Wait32(3, SecondLabel, 0), Instances(5));
        Enqueue(host, queue, null, Graphics, 2, Release32(Label, 1));

        for (var slice = 0; slice < 24 && queue.ProcessOne() != SliceResult.AllBlocked; slice++) { }
        Assert.Equal((SliceResult.AllBlocked, 0u), (queue.ProcessOne(), host.ReadDword(Label)));
        held = false;
        queue.NotifyPublicationCompleted();
        for (var slice = 0; slice < 24 && host.ReadDword(Label) == 0; slice++) queue.ProcessOne();
        Assert.Equal((1u, 5u), (host.ReadDword(Label), queue.GetInterpreter(1).InstanceCount));
    }

    // A CPU that hands in the next compute work whenever the last is done does not hold a release up.
    [Fact]
    public void ReleaseLandsWhileTheCpuGoesOnHandingInComputeWork()
    {
        var (host, queue) = NewQueue();
        uint handedIn = 5;
        Enqueue(host, queue, FirstCompute, Compute, handedIn, Instances(handedIn));
        Enqueue(host, queue, null, Graphics, 100, Release32(Label, 1));
        for (var slice = 0; slice < 24 && host.ReadDword(Label) == 0; slice++)
        {
            queue.ProcessOne();
            if (queue.GetInterpreter(1).InstanceCount == handedIn) Enqueue(host, queue, FirstCompute, Compute, ++handedIn, Instances(handedIn));
        }

        Assert.Equal(1u, host.ReadDword(Label));
    }

    // Two compute queues must not wait for each other.
    [Fact]
    public void ComputeReleaseWithoutOlderComputeWorkLandsAtOnce()
    {
        var (host, queue) = NewQueue();
        Enqueue(host, queue, FirstCompute, Graphics, 1, Release32(Label, 1));
        Enqueue(host, queue, FirstCompute + 1, Compute, 2, Instances(5));

        Assert.Equal(SliceResult.Completed, queue.ProcessOne());
        Assert.Equal(1u, host.ReadDword(Label));
        Assert.Equal(SliceResult.Completed, queue.ProcessOne());
        Assert.Equal(SliceResult.NoWork, queue.ProcessOne());
    }

    // CommandStreamQueue.RunAhead.cs. The first release writes Label, which most of the younger lists here wait for, and lets the older
    // compute submission go on, for which the graphics submission pauses again at its second release. As in the game, the lists are
    // submitted without a copy of their commands.
    private static (RecordingCommandStreamHost Host, CommandStreamQueue Queue) GraphicsPausesAtTwoReleases(bool softWaits = false, bool wide = false)
    {
        var (host, queue) = NewQueue(softWaits);
        EnqueuePausingGraphics(host, queue, wide);
        return (host, queue);
    }

    private static void EnqueuePausingGraphics(RecordingCommandStreamHost host, CommandStreamQueue queue, bool wide = false)
    {
        Enqueue(host, queue, FirstCompute, Compute, 1, Wait32(3, Label, 1));
        Enqueue(host, queue, null, Graphics, 2, wide ? Release64(Label, 1) : Release32(Label, 1), Instances(3), Release32(SecondLabel, 1), Instances(4));
    }

    private static uint[] Release64(ulong label, ulong value) =>
        StreamRunner.Packet(PacketOpcode.ReleaseMemory, 0x28u | (5u << 8), 2u << 29,
            StreamRunner.Low(label), StreamRunner.High(label), StreamRunner.Low(value), StreamRunner.High(value), 0);

    // The instance counts of two queues before the slice in which the second release lands.
    private static (uint, uint) InstancesBeforeTheSecondRelease(RecordingCommandStreamHost host, CommandStreamQueue queue)
    {
        var seen = (0u, 0u);
        for (var slices = 0; slices < 32 && host.ReadDword(SecondLabel) == 0; slices++)
        {
            seen = (queue.GetInterpreter(2).InstanceCount, queue.GetInterpreter(3).InstanceCount);
            queue.ProcessOne();
        }

        Assert.Equal((1u, 4u), (host.ReadDword(SecondLabel), queue.GetInterpreter(0).InstanceCount));
        return seen;
    }

    private static void RunUntilNothingCanRun(CommandStreamQueue queue)
    {
        var slices = 0;
        while (queue.ProcessOne() is not (SliceResult.AllBlocked or SliceResult.NoWork)) Assert.True(++slices < 32, "the queue did not settle");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ListsThatFollowAPausedSubmissionRunInItsPause(bool softWaits)
    {
        var (host, queue) = GraphicsPausesAtTwoReleases(softWaits);
        const ulong own = Label + 0x80;
        // The first list starts with work, waits for the graphics label and releases its own; the second waits for that one.
        Enqueue(host, queue, FirstCompute + 1, Compute + 0x100, 3, Instances(6), Wait32(3, Label, 1), Instances(7), Release32(own, 9));
        Enqueue(host, queue, FirstCompute + 2, Compute + 0x200, 4, Wait32(3, own, 9), Instances(8));

        Assert.Equal((7u, 8u), InstancesBeforeTheSecondRelease(host, queue));
        Assert.Equal(9u, host.ReadDword(own));
    }

    private static uint[] FirstWaitForm(string form) => form switch
    {
        "native 32 equal" => Wait32(3, Label, 1),
        "native 32 at least" => Wait32(5, Label, 1),
        "native 64 equal" => StreamRunner.Packet(PacketOpcode.WaitRegisterMemory64, 0x13, Low, High, 1, 0, uint.MaxValue, uint.MaxValue, 0),
        "native 64 at least" => StreamRunner.Packet(PacketOpcode.WaitRegisterMemory64, 0x15, Low, High, 1, 0, uint.MaxValue, uint.MaxValue, 0),
        "wrapped 32, six dwords" => StreamRunner.CustomPacket(PacketOpcode.Nop, PacketCustomCode.WaitMemory32, Low, High, uint.MaxValue, 0x13, 1),
        "wrapped 32, seven dwords" => StreamRunner.CustomPacket(PacketOpcode.Nop, PacketCustomCode.WaitMemory32, Low, High, uint.MaxValue, 1, 0x115, 0x19),
        "wrapped 64" => StreamRunner.CustomPacket(PacketOpcode.Nop, PacketCustomCode.WaitMemory64, Low, High, uint.MaxValue, uint.MaxValue, 1, 0, 0x13, 0),
        "partial mask" => StreamRunner.Packet(PacketOpcode.WaitRegisterMemory, 0x13, Low, High, 1, 0xFFFF, 0),
        "not equal" => Wait32(4, Label, 0),
        "conditional wait" => Wait32(3 | 0x40, Label, 1),
        "behind an indirect buffer" => StreamRunner.Concat(
            StreamRunner.Packet(PacketOpcode.IndirectBuffer, StreamRunner.Low(Compute + 0x800), StreamRunner.High(Compute + 0x800), 2), Wait32(3, Label, 1)),
        "behind a conditional execution" => StreamRunner.Concat(
            StreamRunner.Packet(PacketOpcode.ConditionalExecute, Low, High, 0, 0), Wait32(3, Label, 1)),
        "behind a rewind" => StreamRunner.Concat(StreamRunner.Packet(PacketOpcode.Rewind, 1u << 31), Wait32(3, Label, 1)),
        _ => throw new ArgumentOutOfRangeException(nameof(form)),
    };

    private static uint Low => StreamRunner.Low(Label);

    private static uint High => StreamRunner.High(Label);

    [Theory]
    [InlineData("native 32 equal", true)]
    [InlineData("native 32 at least", true)]
    [InlineData("native 64 equal", true)]
    [InlineData("native 64 at least", true)]
    [InlineData("wrapped 32, six dwords", true)]
    [InlineData("wrapped 32, seven dwords", true)]
    [InlineData("wrapped 64", true)]
    [InlineData("partial mask", true)]
    [InlineData("not equal", true)]
    [InlineData("conditional wait", false)]
    [InlineData("behind an indirect buffer", false)]
    [InlineData("behind a conditional execution", false)]
    [InlineData("behind a rewind", false)]
    public void EveryFormOfAnUnconditionalFirstWaitIsReadAndAnythingElseStaysHeld(string form, bool ahead)
    {
        // The other 64-bit waits read a label that a 32-bit release wrote.
        var (host, queue) = GraphicsPausesAtTwoReleases(wide: form == "native 64 at least");
        host.WriteWords(Compute + 0x800, StreamRunner.Packet(PacketOpcode.Nop, 0));
        Enqueue(host, queue, FirstCompute + 1, Compute + 0x100, 3, FirstWaitForm(form), Instances(7));

        Assert.Equal(ahead ? 7u : 1u, InstancesBeforeTheSecondRelease(host, queue).Item1);
        RunUntilNothingCanRun(queue);
        Assert.Equal(7u, queue.GetInterpreter(2).InstanceCount);
    }

    [Theory]
    [InlineData("no wait")]
    [InlineData("own label")]
    [InlineData("nobody wrote the value")]
    [InlineData("the previous frame wrote the value")]
    [InlineData("the label had the value before")]
    public void ListThatDoesNotFollowThePausedSubmissionStaysHeld(string list)
    {
        // The cull at a camera cut has no wait. The other lists wait for a value this frame's graphics submission did not bring.
        const ulong other = Label + 0x80;
        var (host, queue) = NewQueue();
        if (list == "nobody wrote the value") host.WriteDword(other, 5);
        if (list == "the label had the value before") host.WriteDword(Label, 1);
        if (list == "the previous frame wrote the value")
        {
            Enqueue(host, queue, null, SecondGraphics, 1, Release32(other, 5));
            Assert.Equal(SliceResult.Completed, queue.ProcessOne());
        }

        EnqueuePausingGraphics(host, queue);
        Enqueue(host, queue, FirstCompute + 1, Compute + 0x100, 3, list switch
        {
            "no wait" => Instances(6),
            "own label" => StreamRunner.Concat(Release32(Label, 1), Wait32(3, Label, 1)),
            "the label had the value before" => Wait32(3, Label, 1),
            _ => Wait32(3, other, 5),
        }, Instances(7));

        Assert.Equal(1u, InstancesBeforeTheSecondRelease(host, queue).Item1);
        RunUntilNothingCanRun(queue);
        Assert.Equal(7u, queue.GetInterpreter(2).InstanceCount);
    }

    // The graphics queue posted a flip that the host has not decided about yet, which hides every label from a look. The first release
    // waits for the decision and then sees that its label had the value before.
    [Fact]
    public void AReleaseBehindAPostedFlipKnowsWhatItsLabelHeldBefore()
    {
        var (host, queue) = NewQueue();
        host.WriteDword(Label, 1);
        host.PeeksWaits = false;
        host.PendingPublications = queueId =>
        {
            if (queueId == 0) host.PeeksWaits = true;
            return false;
        };
        EnqueuePausingGraphics(host, queue);
        Enqueue(host, queue, FirstCompute + 1, Compute + 0x100, 3, Wait32(3, Label, 1), Instances(7));

        Assert.Equal(1u, InstancesBeforeTheSecondRelease(host, queue).Item1);
        RunUntilNothingCanRun(queue);
        Assert.Equal(7u, queue.GetInterpreter(2).InstanceCount);
    }

    [Theory]
    [InlineData(false, 1u)]
    [InlineData(true, 6u)]
    public void AnOlderHeldListIsNotPassed(bool behindAListThatRunsAhead, uint olderQueue)
    {
        var (host, queue) = GraphicsPausesAtTwoReleases();
        if (behindAListThatRunsAhead) Enqueue(host, queue, FirstCompute + 1, Compute + 0x100, 3, Wait32(3, Label, 1), Instances(6));
        Enqueue(host, queue, FirstCompute + 1, Compute + 0x200, 4, Instances(9));
        Enqueue(host, queue, FirstCompute + 2, Compute + 0x300, 5, Wait32(3, Label, 1), Instances(7));

        Assert.Equal((olderQueue, 1u), InstancesBeforeTheSecondRelease(host, queue));
        RunUntilNothingCanRun(queue);
        Assert.Equal((9u, 7u), (queue.GetInterpreter(2).InstanceCount, queue.GetInterpreter(3).InstanceCount));
    }

    [Fact]
    public void AListThatRunsAheadMayBlockAgainOnTheSubmissionItPassed()
    {
        var (host, queue) = GraphicsPausesAtTwoReleases();
        Enqueue(host, queue, FirstCompute + 1, Compute + 0x100, 3, Wait32(3, Label, 1), Instances(6), Wait32(3, SecondLabel, 1), Instances(7));

        Assert.Equal(6u, InstancesBeforeTheSecondRelease(host, queue).Item1);
        RunUntilNothingCanRun(queue);
        Assert.Equal(7u, queue.GetInterpreter(2).InstanceCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AListIsReadAgainBeforeItRunsAhead(bool resetLabel)
    {
        var (host, queue) = GraphicsPausesAtTwoReleases();
        Enqueue(host, queue, FirstCompute + 1, Compute + 0x100, 3, Instances(6), Wait32(3, Label, 1), Instances(7));
        for (var slices = 0; slices < 16 && queue.GetInterpreter(0).InstanceCount != 3; slices++) queue.ProcessOne();
        Assert.Equal((3u, 0u), (queue.GetInterpreter(0).InstanceCount, host.ReadDword(SecondLabel)));

        // The list was read in the first pause. Now the guest resets the label, or replaces the wait by a NOP.
        if (resetLabel) host.WriteDword(Label, 0);
        else host.WriteWords(Compute + 0x108, StreamRunner.Packet(PacketOpcode.Nop, 0, 0, 0, 0, 0, 0));

        Assert.Equal(1u, InstancesBeforeTheSecondRelease(host, queue).Item1);
        RunUntilNothingCanRun(queue);
        Assert.Equal(resetLabel ? 6u : 7u, queue.GetInterpreter(2).InstanceCount);
        host.WriteDword(Label, 1);
        queue.RetryBlocked();
        RunUntilNothingCanRun(queue);
        Assert.Equal(7u, queue.GetInterpreter(2).InstanceCount);
    }

    // The list behind a list that no longer follows would pass it as well.
    [Fact]
    public void AListIsNotPassedOnceItNoLongerFollows()
    {
        var (host, queue) = GraphicsPausesAtTwoReleases();
        Enqueue(host, queue, FirstCompute + 1, Compute + 0x100, 3, Wait32(3, Label, 1), Instances(6));
        Enqueue(host, queue, FirstCompute + 2, Compute + 0x200, 4, Wait32(3, Label, 1), Instances(7));
        for (var slices = 0; slices < 16 && queue.GetInterpreter(0).InstanceCount != 3; slices++) queue.ProcessOne();
        Assert.Equal((3u, 0u), (queue.GetInterpreter(0).InstanceCount, host.ReadDword(SecondLabel)));

        // Both lists were read in the first pause. Now the guest replaces the wait of the older one by a NOP.
        host.WriteWords(Compute + 0x100, StreamRunner.Packet(PacketOpcode.Nop, 0, 0, 0, 0, 0, 0));

        Assert.Equal((1u, 1u), InstancesBeforeTheSecondRelease(host, queue));
        RunUntilNothingCanRun(queue);
        Assert.Equal((6u, 7u), (queue.GetInterpreter(2).InstanceCount, queue.GetInterpreter(3).InstanceCount));
    }

    // A label holds the same value in every frame. In the second one the list is read while the note of the first frame is still the
    // newest: it names a submission that has ended, and must not stick.
    [Fact]
    public void AListFollowsTheNewestReleaseOfALabelThatRepeats()
    {
        var (host, queue) = GraphicsPausesAtTwoReleases();
        InstancesBeforeTheSecondRelease(host, queue);
        RunUntilNothingCanRun(queue);
        host.WriteDword(Label, 0);
        host.WriteDword(SecondLabel, 0);
        Enqueue(host, queue, null, Graphics + 0x100, 3, Release32(Label + 0x80, 1), Instances(5), Release32(Label, 1), Instances(6),
            Release32(SecondLabel, 1), Instances(7));
        Enqueue(host, queue, FirstCompute + 1, Compute + 0x100, 4, Wait32(3, Label, 1), Instances(8));

        for (var slices = 0; slices < 48 && host.ReadDword(SecondLabel) == 0 && queue.GetInterpreter(2).InstanceCount != 8; slices++) queue.ProcessOne();
        Assert.Equal((8u, 0u), (queue.GetInterpreter(2).InstanceCount, host.ReadDword(SecondLabel)));
    }

    [Fact]
    public void AListTheGpuMayStillWriteStaysHeld()
    {
        var (host, queue) = GraphicsPausesAtTwoReleases();
        host.GpuWrittenCommandData = static (address, _) => address == Compute + 0x100;
        Enqueue(host, queue, FirstCompute + 1, Compute + 0x100, 3, Wait32(3, Label, 1), Instances(7));

        Assert.Equal(1u, InstancesBeforeTheSecondRelease(host, queue).Item1);
    }

    // A list that started while the graphics submission waited for the CPU follows it by the wait it stands at, or by one it has passed
    // since. The end of the frame waits for it as for one that has not started.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheEndOfAFrameLandsAfterAKickedListThatHadStarted(bool passedItsWait)
    {
        const ulong graphicsGo = Label + 0x80;
        const ulong computeGo = Label + 0x90;
        var (host, queue) = NewQueue();
        var (kick, stop) = (Release32(SecondLabel, 7), Wait32(3, graphicsGo, 1));
        Enqueue(host, queue, null, Graphics, 1, passedItsWait ? kick : stop, passedItsWait ? stop : kick, Release32(Label, 7));
        Enqueue(host, queue, FirstCompute, Compute, 2, Wait32(3, SecondLabel, 7), passedItsWait ? Wait32(3, computeGo, 1) : Instances(1), Instances(5));
        RunUntilNothingCanRun(queue);
        Assert.Equal((0u, 1u), (host.ReadDword(Label), queue.GetInterpreter(1).InstanceCount));

        host.WriteDword(graphicsGo, 1);
        host.WriteDword(computeGo, 1);
        queue.RetryBlocked();
        for (var slices = 0; slices < 24 && host.ReadDword(Label) == 0; slices++) queue.ProcessOne();
        Assert.Equal((7u, 5u), (host.ReadDword(Label), queue.GetInterpreter(1).InstanceCount));
    }

    // While only the host holds the older work back, the release is blocked and the younger list still behind it.
    [Fact]
    public void YoungerListStaysHeldWhileTheHostHoldsTheOlderWorkBack()
    {
        var (host, queue) = NewQueue();
        var held = true;
        host.DeferredLabelRead = (int _, ulong address, ulong _, out bool deferred, out ulong value) =>
        {
            (deferred, value) = (false, 0);
            return !held || address != SecondLabel;
        };
        Enqueue(host, queue, FirstCompute, Compute, 1, Wait32(3, SecondLabel, 0), Instances(5));
        Enqueue(host, queue, null, Graphics, 2, Release32(Label, 1), Instances(3));
        Enqueue(host, queue, FirstCompute + 1, Compute + 0x100, 3, Instances(7));

        RunUntilNothingCanRun(queue);
        Assert.Equal((0u, 1u), (host.ReadDword(Label), queue.GetInterpreter(2).InstanceCount));
        held = false;
        queue.NotifyPublicationCompleted();
        for (var slices = 0; slices < 24 && host.ReadDword(Label) == 0; slices++) queue.ProcessOne();
        Assert.Equal((5u, 3u, 1u), (queue.GetInterpreter(1).InstanceCount, queue.GetInterpreter(0).InstanceCount, queue.GetInterpreter(2).InstanceCount));
        RunUntilNothingCanRun(queue);
        Assert.Equal(7u, queue.GetInterpreter(2).InstanceCount);
    }
}
