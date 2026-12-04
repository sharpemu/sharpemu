// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Tests.Memory.GpuMemory;
using Xunit;
using Xunit.Abstractions;

namespace SharpEmu.Libs.Tests.VideoOut;

// The free-running form of TicketWriteHandoffTests. Every round queues a fresh GPU write over a range a ticket read, at its
// own address and sequence in one set of trackers, and then the command thread validates the ticket again and again while
// the render thread retires the write. A third thread marks a bounded number of unrelated writes: their write lock stalls the
// validation's pending-write query at random points, as preemption stalls a busy command thread. Each thread is pinned to a
// processor, its own where the runner has three. Before the write retires a validation must refuse because the write is
// queued or pending, afterwards because its bytes are GPU-dirty; no validation may accept the guest bytes the write replaces.
// The command thread's GPU-written data probe, asked between validations, must report the range as GPU-written throughout.
// SHARPEMU_STRESS_SCALE multiplies the rounds for a longer local run.
[Collection(GpuMemoryStateCollection.Name)]
public sealed class TicketWriteHandoffStressTests(ITestOutputHelper output)
{
    private static readonly int Rounds = PinnedRaceThreads.Scaled(400);
    private const int MaxDelaySpins = 1024;
    private const int ContendedMarksPerRound = 64;
    // Each round writes one of these slots, so a slot's dirty bytes, pages and queued range are gone before it is reused.
    private const int Slots = 16;
    private const ulong DestinationBase = 0x1200_0000, SlotBytes = 0x1_0000, OperandOffset = 128, WriteBytes = 16384;
    // Another block: the contending marks never overlap an operand.
    private const ulong ContendedBase = 0x1400_0000;
    // An unrelated write in the operand's coverage part keeps the locked pending-write query on the validation path. It is
    // never released; the contending marks of a round are released with the round.
    private const long NeighbourSequence = long.MaxValue / 2;
    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(2);

    private enum Handoff
    {
        // A fill or copy the command thread posted: the render thread runs it, publishes its dirty bytes, then retires it.
        QueuedCopy,
        // A dispatch or draw write the resolve marked: the render thread records it, publishes its dirty bytes, then releases it.
        PendingWrite,
    }

    [Fact]
    public Task AQueuedCopyRetiringDuringValidationIsNeverAccepted() => Stress(Handoff.QueuedCopy);

    [Fact]
    public Task AReleasedPendingWriteRetiringDuringValidationIsNeverAccepted() => Stress(Handoff.PendingWrite);

    private sealed class Round
    {
        public required int Number;
        public required int DelaySpins;
        public required ulong Destination;
        public volatile bool Retiring;
        public volatile bool Retired;
        public volatile bool RendererDone;
        public volatile bool ContenderDone;
    }

    private async Task Stress(Handoff handoff)
    {
        using var guard = new PageGuard(new RecordingAddressSpace());
        var pages = new GuestPageTracker(guard);
        var dirty = new AvlSpanSet();
        var pending = new PendingGpuWrites();
        var host = PresenterProbeHost.Create(pages, dirty, pending);
        var memory = new FakeCpuMemory(DestinationBase, (int)(Slots * SlotBytes));
        host.GetType().GetField("_guestMemory", PresenterProbeHost.Fields)!.SetValue(host, memory);
        var thread = PresenterProbeHost.AttachCommandThread(host);
        var post = thread.GetType().GetMethod("PostRange")!;
        var copy = Enum.Parse(post.GetParameters()[3].ParameterType, "Copy");
        var runBatch = thread.GetType().GetMethod("RunBatch")!.CreateDelegate<Func<long, int, Action, int>>(thread);

        Round? current = null;
        var stop = false;
        bool renderExited = false, contenderExited = false;
        long validations = 0, stale = 0, finalAccepts = 0, probes = 0, probeMisses = 0, contendedMarks = 0, overlapRounds = 0;
        var random = new System.Random(0x5EED + (int)handoff);

        bool Stopped() => Volatile.Read(ref stop);
        void Stop() => Volatile.Write(ref stop, true);

        Round? NextRound(int last)
        {
            var spinner = new SpinWait();
            while (!Stopped())
            {
                var round = Volatile.Read(ref current);
                if (round is not null && round.Number > last)
                {
                    return round;
                }

                spinner.SpinOnce(sleep1Threshold: -1);
            }

            return null;
        }

        void Await(Func<bool> done)
        {
            var spinner = new SpinWait();
            while (!done())
            {
                spinner.SpinOnce(sleep1Threshold: -1);
            }
        }

        void PublishDirty(ulong destination)
        {
            pages.MarkGpuDirtyPages(destination, WriteBytes);
            dirty.Add(destination, WriteBytes);
            dirty.PublishChanges();
        }

        var command = PinnedRaceThreads.Run(0, () =>
        {
            PresenterProbeHost.BecomeProducer(thread);
            for (var number = 1; number <= Rounds && !Stopped(); number++)
            {
                var destination = DestinationBase + (ulong)(number % Slots) * SlotBytes;
                var operand = destination + OperandOffset;
                var replaced = BitConverter.GetBytes(number);
                Assert.True(memory.TryWrite(operand, replaced));
                var reads = new ResolveReadLog();
                reads.Add(operand, replaced);
                var round = new Round { Number = number, DelaySpins = random.Next(MaxDelaySpins), Destination = destination };
                var published = false;
                pages.ForEachUploadRange(destination, WriteBytes, true, (_, _) => { }, () => { });
                try
                {
                    Assert.True(host.ValidateTicketReads(reads));
                    pending.Mark(operand + 64, 4, NeighbourSequence);
                    if (handoff == Handoff.QueuedCopy)
                    {
                        // A device-side copy leaves the guest backing unchanged until a readback.
                        Action record = () => PublishDirty(destination);
                        post.Invoke(thread, [record, destination, WriteBytes, copy]);
                    }
                    else
                    {
                        pending.Mark(destination, WriteBytes, number, PendingWriteKind.Buffer);
                    }

                    Assert.False(host.ValidateTicketReads(reads));
                    Volatile.Write(ref current, round);
                    published = true;
                    var overlapped = false;
                    while (!round.Retired && !Stopped())
                    {
                        var retiredBefore = round.Retired;
                        validations++;
                        if (host.ValidateTicketReads(reads))
                        {
                            stale++;
                        }

                        // This validation began before the write retired and ended after the render thread began to retire it.
                        overlapped |= !retiredBefore && round.Retiring;
                        if ((validations & 3) == 0)
                        {
                            probes++;
                            if (!host.HasGpuWrittenCommandData(operand, sizeof(int)))
                            {
                                probeMisses++;
                            }
                        }
                    }

                    overlapRounds += overlapped ? 1 : 0;
                    if (host.ValidateTicketReads(reads))
                    {
                        finalAccepts++;
                    }

                    if (!host.HasGpuWrittenCommandData(operand, sizeof(int)))
                    {
                        probeMisses++;
                    }
                }
                finally
                {
                    // The other threads finish with a published round, or exit, before its slot is cleared, also when the
                    // test is stopping.
                    if (published)
                    {
                        Await(() => (round.RendererDone || Volatile.Read(ref renderExited)) &&
                            (round.ContenderDone || Volatile.Read(ref contenderExited)));
                    }

                    pending.Release(number);
                    dirty.Remove(destination, WriteBytes);
                    dirty.PublishChanges();
                    pages.ClearGpuDirtyPages(destination, WriteBytes);
                    pages.UntrackMemory(destination, WriteBytes);
                }
            }
        }, Stop);

        var render = PinnedRaceThreads.Run(1, () =>
        {
            try
            {
                RenderRounds();
            }
            finally
            {
                Volatile.Write(ref renderExited, true);
            }
        }, () => { Volatile.Write(ref renderExited, true); Stop(); });

        void RenderRounds()
        {
            for (var last = 0; last < Rounds && NextRound(last) is { } round; last = round.Number)
            {
                try
                {
                    for (var spin = 0; spin < round.DelaySpins; spin++)
                    {
                        Thread.SpinWait(1);
                    }

                    round.Retiring = true;
                    if (handoff == Handoff.QueuedCopy)
                    {
                        Assert.Equal(1, runBatch(long.MaxValue, 1, static () => { }));
                    }
                    else
                    {
                        PublishDirty(round.Destination);
                        pending.Release(round.Number);
                    }

                    round.Retired = true;
                }
                finally
                {
                    round.RendererDone = true;
                }
            }
        }

        var contender = PinnedRaceThreads.Run(2, () =>
        {
            try
            {
                ContendRounds();
            }
            finally
            {
                Volatile.Write(ref contenderExited, true);
            }
        }, () => { Volatile.Write(ref contenderExited, true); Stop(); });

        void ContendRounds()
        {
            for (var last = 0; last < Rounds && NextRound(last) is { } round; last = round.Number)
            {
                try
                {
                    // New ranges take the write lock that the validation's pending-write query shares. The yields hand the
                    // processor back where this thread shares one with the command thread.
                    var slot = ContendedBase + (ulong)(round.Number % Slots) * SlotBytes;
                    for (var index = 0; index < ContendedMarksPerRound && !round.Retired && !Stopped(); index++)
                    {
                        pending.Mark(slot + (ulong)index * 64, 4, round.Number);
                        contendedMarks++;
                        if ((index & 7) == 7)
                        {
                            Thread.Yield();
                        }
                    }
                }
                finally
                {
                    round.ContenderDone = true;
                }
            }
        }

        var lanes = Task.WhenAll(command, render, contender);
        try
        {
            await lanes.WaitAsync(Limit);
        }
        catch
        {
            // A failed or timed-out schedule stops every thread and waits for all of them before the trackers go.
            Stop();
            await lanes.ContinueWith(static _ => { }, TaskScheduler.Default);
            throw;
        }

        output.WriteLine($"{handoff}: rounds={Rounds} validations={validations} stale={stale} final_accepts={finalAccepts} " +
            $"probes={probes} probe_misses={probeMisses} contended_marks={contendedMarks} overlap_rounds={overlapRounds}");
        Assert.True(stale == 0, $"{handoff}: accepted the replaced bytes in {stale} of {validations} validations.");
        Assert.Equal(0, finalAccepts);
        Assert.True(probeMisses == 0, $"{handoff}: the GPU-written data probe missed the write {probeMisses} times.");
        Assert.True(overlapRounds >= Rounds / 4, $"{handoff}: validation overlapped the hand-off in only {overlapRounds} of {Rounds} rounds.");
    }
}
