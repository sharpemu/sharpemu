// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.CompilerServices;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Tests.Gpu.Rendering;
using SharpEmu.Libs.Tests.Memory.GpuMemory;
using Xunit;

namespace SharpEmu.Libs.Tests.VideoOut;

// The ticket validator against writes that change state while it runs, on the production presenter, command thread and
// pending tracker. A write retires from pending or queued to GPU-owned, and a deferred draw's write becomes pending when a
// resolve worker marks it; each schedule stops the validation between two of its tests while the write changes state.
[Collection(GpuMemoryStateCollection.Name)]
public sealed class TicketWriteHandoffTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private static void Set(object owner, string name, object? value) =>
        owner.GetType().GetField(name, PresenterProbeHost.Fields)!.SetValue(owner, value);

    [Fact]
    public async Task OrderedCopyMustInvalidateTicketEvenWhenItRetiresDuringValidation()
    {
        const ulong destination = 0x1200_0000, operand = destination + 128, copyBytes = 16384;
        int staleAcceptances = 0;
        const int rounds = 8;
        for (int round = 1; round <= rounds; round++)
        {
            using var guard = new PageGuard(new RecordingAddressSpace());
            var pages = new GuestPageTracker(guard);
            var dirty = new AvlSpanSet();
            var pending = new PendingGpuWrites();
            var host = PresenterProbeHost.Create(pages, dirty, pending);
            var memory = new FakeCpuMemory(operand, sizeof(int));
            var oldCount = BitConverter.GetBytes(round);
            Assert.True(memory.TryWrite(operand, oldCount));
            Set(host, "_guestMemory", memory);
            var reads = new ResolveReadLog();
            reads.Add(operand, oldCount);
            Assert.True(host.ValidateTicketReads(reads));

            // An unrelated pending write in the same coverage bucket makes the validator take the exact read lock.
            // Holding that lock here selects an interleaving without changing the outcome of the overlap query.
            pending.Mark(operand + 64, 4, 1);
            Assert.True(pending.MayHavePending(operand, 4));
            Assert.False(pending.HasPendingBetween(operand, 4, 0, long.MaxValue));
            var gate = (ReaderWriterLockSlim)typeof(PendingGpuWrites).GetField("_gate", PresenterProbeHost.Fields)!.GetValue(pending)!;
            var command = PresenterProbeHost.AttachCommandThread(host);
            var post = command.GetType().GetMethod("PostRange")!;
            var copy = Enum.Parse(post.GetParameters()[3].ParameterType, "Copy");
            var run = command.GetType().GetMethod("RunBatch")!.CreateDelegate<Func<long, int, Action, int>>(command);
            using var locked = new ManualResetEventSlim();
            using var posted = new ManualResetEventSlim();
            Action record = () =>
            {
                // A device-side copy leaves CPU backing unchanged until readback.
                pages.MarkGpuDirtyPages(destination, copyBytes);
                dirty.Add(destination, copyBytes);
                dirty.PublishChanges();
            };
            pages.ForEachUploadRange(destination, copyBytes, true, (_, _) => { }, () => { });
            try
            {
                var renderer = PinnedRaceThreads.Run(1, () =>
                {
                    gate.EnterWriteLock();
                    try
                    {
                        // Match the writer's fast-reader exclusion before allowing validation to start.
                        Set(pending, "_writing", 1);
                        locked.Set();
                        Assert.True(posted.Wait(Timeout));
                        Assert.True(SpinWait.SpinUntil(() => gate.WaitingReadCount != 0, Timeout));
                        Assert.Equal(1, run(long.MaxValue, 1, static () => { }));
                    }
                    finally
                    {
                        Set(pending, "_writing", 0);
                        gate.ExitWriteLock();
                    }
                });
                var producer = PinnedRaceThreads.Run(0, () =>
                {
                    PresenterProbeHost.BecomeProducer(command);
                    Assert.True(locked.Wait(Timeout));
                    post.Invoke(command, [record, destination, copyBytes, copy, null]);
                    posted.Set();
                    if (host.ValidateTicketReads(reads)) staleAcceptances++;
                    Assert.True(host.HasGpuWrittenCommandData(operand, 4));
                    Assert.False(host.ValidateTicketReads(reads));
                });
                await JoinLanes(renderer, producer);
            }
            finally
            {
                pages.ClearGpuDirtyPages(destination, copyBytes);
                pages.UntrackMemory(destination, copyBytes);
            }
        }
        Assert.True(staleAcceptances == 0, $"Accepted stale ticket reads in {staleAcceptances}/{rounds} ordered copies.");
    }

    [Fact]
    public void TrackedPagesHoldUntilTheStreamWritesThem()
    {
        const ulong address = 0x1200_0000;
        using var guard = new PageGuard(new RecordingAddressSpace());
        var pages = new GuestPageTracker(guard);
        var pending = new PendingGpuWrites();
        var host = PresenterProbeHost.Create(pages, new AvlSpanSet(), pending);
        var memory = new FakeCpuMemory(address, 1024);
        byte[] word = [1, 0, 0, 0];
        Assert.True(memory.TryWrite(address, word));
        Set(host, "_guestMemory", memory);
        ResolveReadLog Read(bool tracked)
        {
            var reads = new ResolveReadLog();
            if (tracked)
            {
                reads.TrackPages(0);
                reads.BeginRead(address, word.Length);
            }

            reads.Add(address, word);
            return reads;
        }

        var tracked = Read(tracked: true);
        var compared = Read(tracked: false);
        Assert.True(memory.TryWrite(address, [2, 0, 0, 0]));
        Assert.True(host.ValidateTicketReads(tracked));
        Assert.False(host.ValidateTicketReads(compared));
        PresenterProbeHost.Cache(host).HostWrites.Note(address + 0x1_0000, 4);
        Assert.True(host.ValidateTicketReads(tracked));
        PresenterProbeHost.Cache(host).HostWrites.Note(address, 4);
        Assert.False(host.ValidateTicketReads(tracked));
        tracked.HostWrites = PresenterProbeHost.Cache(host).HostWrites.Ordinal;
        Assert.True(host.ValidateTicketReads(tracked));

        pending.Mark(address + 512, 4, 1);
        Assert.False(host.ValidateTicketReads(tracked));
        Assert.True(memory.TryWrite(address, word));
        Assert.True(host.ValidateTicketReads(tracked));
        var again = Read(tracked: true);
        pending.Mark(address, 4, 2, PendingWriteKind.Target);
        Assert.False(host.ValidateTicketReads(again));
    }

    // A clean read of a word that an earlier draw's color target covers. The draw's resolve worker marks the target while
    // the validation waits in its image ownership test, before the pending test: the validation must find the mark, as the
    // serial clean read does.
    [Fact]
    public async Task ATargetMarkedWhileValidationTestsImageOwnershipRefusesTheTicket()
    {
        const ulong address = RenderExecutorFixtures.ColorBase;
        using var guard = new PageGuard(new RecordingAddressSpace());
        var pages = new GuestPageTracker(guard);
        var pending = new PendingGpuWrites();
        var host = PresenterProbeHost.Create(pages, new AvlSpanSet(), pending);
        var memory = new FakeCpuMemory(address, 1024);
        byte[] word = [1, 0, 0, 0];
        Assert.True(memory.TryWrite(address, word));
        Set(host, "_guestMemory", memory);
        // One clean image owns the page, so the clean ownership test takes the image cache's lock.
        var images = (GuestImageCache)RuntimeHelpers.GetUninitializedObject(typeof(GuestImageCache));
        var owners = new ImagePageOwnerTable();
        var imageLock = new SpinReadWriteLock();
        var slots = new SlotTable<CachedImage>();
        Set(images, "_pageOwners", owners);
        Set(images, "_lock", imageLock);
        Set(images, "_slots", slots);
        Set(host, "_imageCache", images);
        var page = owners.GetOrCreate(address >> ImagePageOwnerTable.PageBits);
        page.Add(slots.Insert((CachedImage)RuntimeHelpers.GetUninitializedObject(typeof(CachedImage))));
        page.Blocks = ulong.MaxValue;
        pages.ForEachUploadRange(address, sizeof(uint), false, (_, _) => { }, () => { });
        var reads = new ResolveReadLog();
        reads.Add(address, word, clean: true);
        try
        {
            Assert.True(host.ValidateTicketReads(reads));
            var resolved = new CapturedDraw();
            var resolver = new RenderExecutor(new RecordingRenderHost(),
                new FakePipelineProvider { Graphics = RenderExecutorFixtures.Programs() }, resolved, pending);
            var banks = RenderExecutorFixtures.Banks();
            Thread? validator = null;
            Task<(bool Ticket, bool Serial)>? validation = null;
            imageLock.EnterWrite();
            try
            {
                validation = Task.Factory.StartNew(() =>
                {
                    var command = PresenterProbeHost.AttachCommandThread(host);
                    Set(command, "_memory", memory);
                    PresenterProbeHost.BecomeProducer(command);
                    Volatile.Write(ref validator, Thread.CurrentThread);
                    var ticket = host.ValidateTicketReads(reads);
                    return (ticket, ((IShaderPipelineHost)host).TryReadCleanGuestWord(address, out _));
                }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                // Who waits for the lock sleeps now and then.
                Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref validator)?.ThreadState.HasFlag(ThreadState.WaitSleepJoin) == true, Timeout));
                resolver.DrawIndexed(1, banks.Snapshot(), RenderExecutorFixtures.Indexed(3));
                Assert.NotNull(resolved.Draw);
                Assert.Equal(PendingWriteKind.Target, pending.KindBetween(address, sizeof(uint), 0, long.MaxValue));
            }
            finally
            {
                imageLock.ExitWrite();
                // The validation reads this test's trackers: it finishes before they go.
                if (validation is not null) await validation.ContinueWith(static _ => { }, TaskScheduler.Default).WaitAsync(Timeout);
            }

            var (ticket, serial) = await validation!;
            Assert.False(serial);
            Assert.False(ticket);
        }
        finally
        {
            pages.UntrackMemory(address, sizeof(uint));
        }
    }

    // Waits for every lane of a schedule, including after a failure or a timeout, so none outlives the round's trackers;
    // the first failure is reported.
    private static async Task JoinLanes(params Task[] lanes)
    {
        var all = Task.WhenAll(lanes);
        try
        {
            await all.WaitAsync(Timeout * 3);
        }
        catch
        {
            await all.ContinueWith(static _ => { }, TaskScheduler.Default);
            throw;
        }
    }

    private sealed class CapturedDraw : IResolvedCommandSink
    {
        public ResolvedDraw? Draw;
        public long NextSequence() => 7;
        public void Record(ResolvedDraw record) => Draw = record;
        public void Record(ResolvedDispatch record) => throw new InvalidOperationException("A dispatch reached the draw sink.");
    }
}
