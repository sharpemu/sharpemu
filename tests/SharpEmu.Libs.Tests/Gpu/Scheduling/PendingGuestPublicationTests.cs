// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.GpuCommands;
using SharpEmu.Libs.Tests.VideoOut;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Scheduling.SchedulingTestSupport;

namespace SharpEmu.Libs.Tests.Gpu.Scheduling;

[Collection(SchedulingStateCollection.Name)]
public sealed class PendingGuestPublicationTests
{
    [Fact]
    public void RetiredPublicationsInvalidateBothTouchedPages()
    {
        var pending = new PendingGuestPublications();
        var before = pending.Ordinal;
        var entry = pending.Add(1, 0x1FFC, 8);
        pending.Publish(entry, static () => { });
        Assert.True(pending.AddedSince(0x1000, 4, before));
        Assert.True(pending.AddedSince(0x2000, 4, before));
        Assert.False(pending.AddedSince(0x3000, 4, before));
        Assert.False(pending.AddedSince(0x2000, 4, pending.Ordinal));
    }

    // The item at 10 of a recording that begins at 5: the hardest of the entries over its range counts, and none behind it does.
    [Fact]
    public void APublicationStandsWhereItsItemDoes()
    {
        var pending = new PendingGuestPublications();
        PendingGuestPublications.Place Place(ulong address) => pending.PlaceOf(address, 0x10, first: 5, sequence: 10);
        Assert.Equal(PendingGuestPublications.Place.Clear, Place(0x1000));
        var behind = pending.AddAfterPending(1, 0x1004, 4, requireCompletion: true, sequence: 12)!;
        Assert.Equal(PendingGuestPublications.Place.Clear, Place(0x1000));
        var ahead = pending.Add(1, 0x1008, 8, sequence: 4);
        Assert.Equal(PendingGuestPublications.Place.AheadOfRecording, Place(0x1000));
        var inside = pending.AddWrite(1, 0x1000, 4, sequence: 5);
        Assert.Equal(PendingGuestPublications.Place.InRecording, Place(0x1000));
        var unknown = pending.Add(1, 0x1000, 4);
        Assert.Equal(PendingGuestPublications.Place.Unknown, Place(0x1000));
        Assert.Equal(PendingGuestPublications.Place.Clear, Place(0x1010));
        foreach (var entry in new[] { unknown, inside, ahead, behind }) pending.Publish(entry, static () => { });
        Assert.Equal(PendingGuestPublications.Place.Clear, Place(0x1000));
    }

    // A read by the GPU goes on past a deferred label, but not past a held-back store or a dump.
    [Fact]
    public void ADeferredLabelStandsInTheWayOfWritesAlone()
    {
        var pending = new PendingGuestPublications();
        PendingGuestPublications.Place Place(bool labels) => pending.PlaceOf(0x1000, 0x10, first: 5, sequence: 10, labels);
        var label = pending.AddAfterPending(1, 0x1004, 4, requireCompletion: true, sequence: 4)!;
        Assert.Equal((PendingGuestPublications.Place.AheadOfRecording, PendingGuestPublications.Place.Clear), (Place(true), Place(false)));
        var store = pending.AddWrite(1, 0x1000, 4, sequence: 3);
        Assert.Equal((PendingGuestPublications.Place.AheadOfRecording, PendingGuestPublications.Place.AheadOfRecording), (Place(true), Place(false)));
        var inside = pending.AddAfterPending(1, 0x1008, 4, requireCompletion: true, sequence: 7)!;
        Assert.Equal((PendingGuestPublications.Place.InRecording, PendingGuestPublications.Place.AheadOfRecording), (Place(true), Place(false)));
        foreach (var entry in new[] { label, store, inside }) pending.Publish(entry, static () => { });
    }

    [Fact]
    public void PlainBufferReadTracksLateGpuOverlaysAndPropagatesPublicationFailure()
    {
        var publications = new PendingGuestPublications();
        const ulong address = 0x10000;
        var label = publications.AddAfterPending(1, address, 4, 1, requireCompletion: true)!;
        Assert.True(publications.IsClearOfDumps(address, 16, out var version));
        Assert.False(publications.MayNeedNewOverlay(address, 16, version));
        var disjoint = publications.Add(1, address + 16, 8);
        Assert.True(publications.IsClearOfDumps(address, 16, out version));
        var dump = publications.Add(1, address, 4);
        dump.GpuSlot = 3;
        Assert.True(publications.MayNeedNewOverlay(address, 16, version));
        Assert.False(publications.IsClearOfDumps(address, 16, out _));
        publications.Publish(dump, static () => { });
        publications.Publish(disjoint, static () => { });
        Assert.False(publications.MayNeedNewOverlay(address, 16, version));
        publications.Publish(label, static () => { });
        publications.Fail(new InvalidOperationException("Device lost."));
        Assert.False(publications.IsClearOfDumps(address, 16, out _));
        Assert.Throws<InvalidOperationException>(() => publications.OverlapTick(address, 16, includeLabels: false));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DeferredCompletionReadsPublishedCountWithoutStoppingPackets(bool flip)
    {
        for (var iteration = 0; iteration < 16; iteration++)
        {
            using var harness = new DeferredSignalHarness();
            var runner = harness.Runner;
            harness.AddDump();
            harness.Scheduler.Flush();
            var packet = flip
                ? StreamRunner.CustomPacket(PacketOpcode.Nop, PacketCustomCode.Flip, 1, 0, 0, 0, 0)
                : StreamRunner.Packet(PacketOpcode.ReleaseMemory, 0x528, 2u << 24, 0, 0, 0, 0, 0);
            Assert.Equal(SubmissionProgress.Complete, runner.Run(packet));
            Assert.Empty(harness.Observed);
            harness.Scheduler.Flush();
            harness.Device.Complete(2);
            harness.Scheduler.RunCompletedOperations();
            Assert.Equal([(1UL << 63) | 37], harness.Observed);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void DelayedDumpHoldsLabelsInterruptsAndFlipsBeforeTheirStores(int kind)
    {
        for (var iteration = 0; iteration < 16; iteration++)
        {
            using var harness = new DeferredSignalHarness();
            var runner = harness.Runner;
            harness.AddDump();
            harness.Scheduler.Flush();
            var label = StreamRunner.LabelAddress;
            var packet = kind switch
            {
                2 => StreamRunner.CustomPacket(PacketOpcode.Nop, PacketCustomCode.Flip, 1, 0, 0, 0, 0),
                3 => StreamRunner.CustomPacket(PacketOpcode.Nop, 0, 0x6875_0778,
                    StreamRunner.Low(label), StreamRunner.High(label), 7),
                _ => StreamRunner.Packet(PacketOpcode.ReleaseMemory, 0x528,
                    (1u << 29) | (kind == 1 ? 2u << 24 : 0),
                    StreamRunner.Low(label), StreamRunner.High(label), 7, 0, 0),
            };
            var wait = StreamRunner.Packet(PacketOpcode.WaitRegisterMemory, 0x13,
                StreamRunner.Low(label), StreamRunner.High(label), 7, uint.MaxValue, 0);
            runner.Load(kind == 2 ? [packet] : [packet, wait]);
            Assert.Equal(SubmissionProgress.Complete, runner.Run());
            Assert.Empty(runner.Host.EndOfPipeWrites);
            Assert.Equal(0u, runner.Host.ReadDword(label));
            harness.Scheduler.Flush();
            harness.Device.Complete(2);
            harness.Scheduler.RunCompletedOperations();
            Assert.Equal(kind == 2 ? 0u : 7u, runner.Host.ReadDword(label));
            Assert.Equal(0, harness.Pending.Count);
            Assert.Equal((1UL << 63) | 37, runner.Host.ReadQword(StreamRunner.DataAddress));
        }
    }

    [Fact]
    public void CommandProcessorReadsPartOfDeferredLabelButNotPendingDump()
    {
        var pending = new PendingGuestPublications();
        pending.Add(0, 0x2000, 8);
        Assert.NotNull(pending.AddAfterPending(0, 0x1000, 8, 0x1122_3344_5566_7788));
        Span<byte> bytes = stackalloc byte[4];
        Assert.True(pending.TryOverlayLabels(0x1004, bytes, out var covered));
        Assert.Equal(0xF, covered);
        Assert.Equal(0x1122_3344u, System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes));
        Assert.True(pending.TryOverlayLabels(0x0FFC, bytes.ToArray(), out covered));
        Assert.Equal(0x0, covered);
        Assert.True(pending.TryOverlayLabels(0x0FFE, bytes, out covered));
        Assert.Equal(0xC, covered);
        Assert.False(pending.TryOverlayLabels(0x2004, bytes, out _));
    }

    // A held write is visible to command-processor reads at once, which keep their order after it when it belongs to
    // another queue; a CPU read (no queue) and any read over a pending dump still wait.
    [Fact]
    public void CommandProcessorReadsHeldWriteButCpuReadsWait()
    {
        var pending = new PendingGuestPublications();
        var held = pending.AddWrite(1, 0x1000, 4, [0x44, 0x33, 0x22, 0x11]);
        var bytes = new byte[4];
        Assert.True(pending.TryOverlayLabels(0, 0x1000, bytes, out var covered, out var foreign));
        Assert.Equal(0xF, covered);
        Assert.Equal(0x1122_3344u, System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes));
        Assert.Same(held, foreign);
        Assert.True(pending.TryOverlayLabels(1, 0x1002, new byte[4], out covered, out foreign));
        Assert.Equal(0x3, covered);
        Assert.Null(foreign);
        Assert.False(pending.TryOverlayLabels(0x1000, new byte[4], out _));
        pending.Add(2, 0x1000, 8);
        Assert.False(pending.TryOverlayLabels(0, 0x1000, new byte[4], out _, out _));
    }

    // A buffer takes the held-back writes the render thread has come to, in the order of the stream, until they land.
    [Fact]
    public void AnOverlayHoldsTheRecordedWritesInTheOrderOfTheStream()
    {
        var pending = new PendingGuestPublications();
        var label = pending.AddOrdering(0);
        var first = pending.AddWrite(1, 0x1000, 2, [1, 2], label);
        var second = pending.AddWrite(2, 0x1001, 1, [3], label);
        Assert.Empty(pending.HeldWrites);
        void Land(ReadOnlySpan<PendingGuestPublications.Entry> writes) => pending.Complete(writes);
        var bytes = new byte[2];
        Assert.True(pending.TryLandAfter(second, Land));
        pending.OverlayHeldWrites(0x1000, bytes);
        Assert.Equal([0, 3], bytes);
        Assert.True(pending.TryLandAfter(first, Land));
        Assert.Equal([first, second], pending.HeldWrites);
        pending.OverlayHeldWrites(0x1000, bytes);
        Assert.Equal([1, 3], bytes);
        pending.Publish(label, static () => { });
        Assert.Empty(pending.HeldWrites);
        Assert.Equal(0, pending.Count);
        // The label still names the writes that landed with it. Their bytes are free.
        Assert.Equal<byte[]?>([null, null], [first.Payload, second.Payload]);
    }

    // A held write lands right behind the newest of what its queue follows and what is still to land in its range. A label of the queue itself
    // counts once the queue has read it.
    [Fact]
    public void AHeldWriteLandsWithTheNewestPublicationItFollows()
    {
        var pending = new PendingGuestPublications();
        var label = pending.AddAfterPending(1, 0x1000, 4, requireCompletion: true)!;
        var dump = pending.Add(2, 0x2000, 8);
        var own = pending.AddAfterPending(0, 0x3000, 4, requireCompletion: true)!;
        pending.Register(own, 1);
        var landed = new List<string>();
        var names = new Dictionary<PendingGuestPublications.Entry, string>();
        void Land(ReadOnlySpan<PendingGuestPublications.Entry> writes)
        {
            foreach (var write in writes) pending.Publish(write, () => landed.Add(names[write]));
        }

        PendingGuestPublications.Entry Hold(string name, ulong address, PendingGuestPublications.Entry after)
        {
            var write = pending.AddWrite(0, address, 4, new byte[4], after);
            names[write] = name;
            if (!pending.TryLandAfter(write, Land)) Land([write]);
            return write;
        }

        var first = Hold("behind the label", 0x5000, label);
        Hold("behind the store over the dump", 0x6000, Hold("over the dump", 0x2004, first));
        Assert.False(pending.QueueFollows(0, own.Ordinal));
        Assert.Same(own, pending.LastRecorded(0));
        pending.Publish(label, () => landed.Add("label"));
        Hold("late", 0x7000, first);
        Assert.True(pending.TryOverlayLabels(0, 0x3000, new byte[4], out _, out var foreign));
        Assert.Null(foreign);
        Hold("behind the own label", 0x8000, first);
        pending.Publish(dump, () => landed.Add("dump"));
        pending.Publish(own, () => landed.Add("own label"));
        Assert.Equal(["label", "behind the label", "late", "dump", "over the dump", "behind the store over the dump", "own label", "behind the own label"], landed);
        Assert.False(pending.HasQueue(0));
    }

    // Another queue makes both halves of a value. The newer half lands first, with an older label that its queue follows, so the reader follows the other.
    [Fact]
    public void AReaderFollowsTheForeignHalfThatLandsLast()
    {
        var pending = new PendingGuestPublications { ForwardHeldWrites = true };
        var older = pending.AddAfterPending(0, 0x2000, 4, 1, requireCompletion: true)!;
        var high = pending.AddAfterPending(1, 0x1004, 4, 7, requireCompletion: true)!;
        pending.AddWrite(1, 0x1000, 4, [5, 0, 0, 0], older);
        var bytes = new byte[8];
        Assert.True(pending.TryOverlayLabels(0, 0x1000, bytes, out var covered, out var foreign));
        Assert.Equal((0xFF, 0x7_0000_0005UL), (covered, BitConverter.ToUInt64(bytes)));
        Assert.Same(high, foreign);

        var last = pending.AddWrite(1, 0x3000, 4, new byte[4], high);
        pending.AddWrite(1, 0x3004, 4, new byte[4], older);
        Assert.True(pending.TryOverlayHeldWrites(0, 0x3000, bytes, out _, out foreign));
        Assert.Same(last, foreign);
    }

    [Fact]
    public void PageIndexFindsEntryAcrossPagesUntilPublished()
    {
        var pending = new PendingGuestPublications();
        var entry = pending.Add(0, 0x1FFC, 8);
        pending.Register(entry, 5);
        Assert.True(pending.HasOverlap(0x2000, 4));
        Assert.True(pending.HasOverlap(0x0, 0x10_0000));
        Assert.False(pending.HasOverlap(0x3000, 4));
        Assert.Equal(5UL, pending.OverlapTick(0x1000, 0x1000));
        pending.Publish(entry, static () => { });
        Assert.False(pending.HasOverlap(0x2000, 4));
        Assert.Equal(0UL, pending.OverlapTick(0x0, 0x10_0000));
    }

    // The page, region and dump counts only skip the search: every answer is the one of a walk over the pending entries.
    [Fact]
    public void OverlapsMatchAWalkOverThePendingEntries()
    {
        var pending = new PendingGuestPublications();
        var entries = new List<PendingGuestPublications.Entry>();
        var random = new System.Random(7);
        const int space = 0x80_0000;
        for (var operation = 0; operation < 4000; operation++)
        {
            if (entries.Count > 6 || (entries.Count != 0 && random.Next(3) == 0))
            {
                var retired = entries[random.Next(entries.Count)];
                pending.Publish(retired, static () => { });
                entries.Remove(retired);
            }
            else
            {
                var at = (ulong)random.Next(1, space);
                var bytes = (ulong)random.Next(1, random.Next(4) == 0 ? 0x4_0000 : 64);
                entries.Add(random.Next(3) == 0 ? pending.Add(0, at, bytes) : pending.AddAfterPending(1, at, bytes, 0, requireCompletion: true)!);
            }

            var near = entries.Count != 0 && random.Next(2) == 0 ? entries[random.Next(entries.Count)].Address : (ulong)random.Next(1, space);
            var address = near - Math.Min(near - 1, (ulong)random.Next(0x3000));
            var size = (ulong)random.Next(1, random.Next(3) switch { 0 => 64, 1 => 0x8000, _ => 0x4_0000 });
            bool Touches(PendingGuestPublications.Entry entry) => address < entry.Address + entry.Size && entry.Address < address + size;
            Assert.Equal(entries.Exists(Touches), pending.HasOverlap(address, size));
            Assert.Equal(entries.Exists(entry => !entry.DeferredLabel && Touches(entry)), pending.HasOverlap(address, size, includeLabels: false));
        }
    }

    [Fact]
    public void ResourceReadsWaitForDumpsButNotDeferredLabels()
    {
        var pending = new PendingGuestPublications();
        var dump = pending.Add(0, 0x2000, 8);
        pending.Register(dump, 3);
        var label = pending.AddAfterPending(0, 0x5000, 4, 7)!;
        pending.Register(label, 4);
        Assert.Equal(0UL, pending.OverlapTick(0x5000, 0x100, includeLabels: false));
        Assert.Equal(4UL, pending.OverlapTick(0x5000, 0x100));
        Assert.Equal(3UL, pending.OverlapTick(0x2000, 0x100, includeLabels: false));
        Assert.True(pending.HasOverlap(0x0, 0x10_0000, includeLabels: false));
        pending.Publish(dump, static () => { });
        Assert.False(pending.HasOverlap(0x0, 0x10_0000, includeLabels: false));
        Assert.True(pending.HasOverlap(0x0, 0x10_0000));
    }

    [Fact]
    public void OverlaidReadsSkipOnlyDumpsWithGpuSlots()
    {
        var pending = new PendingGuestPublications();
        var shadowed = pending.Add(0, 0x2000, 8);
        pending.Register(shadowed, 3);
        shadowed.GpuSlot = 0;
        var plain = pending.Add(0, 0x3000, 8);
        pending.Register(plain, 4);
        Assert.Equal(0UL, pending.OverlapTick(0x2000, 0x100, includeLabels: false, skipGpuSlots: true));
        Assert.Equal(3UL, pending.OverlapTick(0x2000, 0x100, includeLabels: false));
        Assert.Equal(4UL, pending.OverlapTick(0x2000, 0x1100, includeLabels: false, skipGpuSlots: true));
        Assert.Equal(4UL, pending.OverlapTick(0x2000, 0x1100));
        Assert.Contains(shadowed, pending.DumpsOver(0x2000, 8));
    }

    [Fact]
    public void OtherQueueLabelsStayImmediate()
    {
        var runner = new StreamRunner(1);
        var pending = new PendingGuestPublications();
        pending.Add(0, StreamRunner.DataAddress, 8);
        runner.Host.PendingPublications = pending.HasQueue;
        var label = StreamRunner.LabelAddress;
        Assert.Equal(SubmissionProgress.Complete, runner.Run(StreamRunner.Packet(PacketOpcode.ReleaseMemory,
            0x528, 1u << 29, StreamRunner.Low(label), StreamRunner.High(label), 7, 0, 0)));
        Assert.Equal(7u, runner.Host.ReadDword(label));
    }

    [Fact]
    public void PublicationUsesItsRegisteredTickAndRunsOutsideCallbackScope()
    {
        var device = new FakeTickDevice();
        using var scheduler = NewActiveScheduler(device);
        var pending = new PendingGuestPublications();
        var entry = pending.Add(0, 0x1000, 8);
        pending.Register(entry, scheduler.CurrentTick);
        var result = 0;
        scheduler.QueueCompletionAction(() => result = 37);
        scheduler.QueueMemoryPublication(() => pending.Publish(entry, () =>
        {
            Assert.False(SubmissionScheduler.InDeferredOperation);
            Assert.Equal(37, result);
        }));
        scheduler.Flush();
        scheduler.RunCompletedOperations();
        Assert.True(pending.HasQueue(0));
        device.Complete(1);
        scheduler.RunCompletedOperations();
        Assert.False(pending.HasQueue(0));
        Assert.Equal(2UL, scheduler.CurrentTick);
        device.CompleteOnSubmit = true;
    }

    [Fact]
    public void ReentrantCollectionDoesNotPublishLaterWritesFirst()
    {
        var device = new FakeTickDevice { CompleteOnSubmit = true };
        using var scheduler = NewActiveScheduler(device);
        var order = new List<int>();
        scheduler.QueueMemoryPublication(() =>
        {
            scheduler.RunCompletedOperations();
            order.Add(1);
        });
        scheduler.QueueMemoryPublication(() => order.Add(2));
        scheduler.Flush();
        scheduler.RunCompletedOperations();
        Assert.Equal([1, 2], order);
    }

    [Fact]
    public void MappingDrainIncludesPublicationAndAllowsRequiredMemoryDrain()
    {
        var device = new FakeTickDevice { CompleteOnSubmit = true };
        using var scheduler = NewActiveScheduler(device);
        var published = false;
        scheduler.QueueMemoryPublication(() =>
        {
            Assert.False(scheduler.InsideTickCallback);
            scheduler.FinishMemoryAccess();
            published = true;
        });
        scheduler.FinishMemoryAccess();
        Assert.True(published);
    }

    [Fact]
    public void LaterOverlappingStoreRunsAfterPublication()
    {
        var device = new FakeTickDevice { CompleteOnSubmit = true };
        using var scheduler = NewActiveScheduler(device);
        var pending = new PendingGuestPublications();
        var entry = pending.Add(0, 0x1000, 8);
        pending.Register(entry, scheduler.CurrentTick);
        ulong value = 0;
        scheduler.QueueMemoryPublication(() => pending.Publish(entry, () => value = (1UL << 63) | 37));
        scheduler.Flush();
        scheduler.Wait(pending.OverlapTick(0x1000, 8));
        scheduler.RunCompletedOperations();
        Assert.Equal((1UL << 63) | 37, value);
        value = 5;
        scheduler.RunCompletedOperations();
        Assert.Equal(5UL, value);
        Assert.Equal(0, pending.Count);
    }

    [Fact]
    public void OverlapTracksOnlyRecordedWorkAndFailureClearsPendingEntries()
    {
        var pending = new PendingGuestPublications();
        var entry = pending.Add(0, 0x1000, 8);
        Assert.True(pending.HasOverlap(0x1004, 8));
        Assert.False(pending.HasOverlap(0x1008, 8));
        Assert.Equal(0UL, pending.OverlapTick(0x1000, 8));
        pending.Register(entry, 3);
        Assert.Equal(3UL, pending.OverlapTick(0x1004, 8));
        Assert.Throws<IOException>(() => pending.Publish(entry, () => throw new IOException("write failed")));
        Assert.Equal(0, pending.Count);
        Assert.Throws<InvalidOperationException>(() => pending.HasQueue(0));
    }
}
