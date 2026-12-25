// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.GpuCommands;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.GpuCommands;

// A release or a flip the CPU can observe lands after the compute submissions handed in before the stream reached it that can
// still run, a soft wait included, and never waits for one that is blocked. For a compute queue only older ones count.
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
}
