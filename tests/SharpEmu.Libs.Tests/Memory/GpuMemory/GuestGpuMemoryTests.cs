// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using Xunit;

namespace SharpEmu.Libs.Tests.Memory.GpuMemory;

[Collection(GpuMemoryStateCollection.Name)]
public sealed class GuestGpuMemoryTests
{
    private const GuestPageProtection ReadWrite = GuestPageProtection.Read | GuestPageProtection.Write;

    private sealed class RecordingStores : IGuestBufferStore, IGuestImageStore
    {
        public List<string> Calls { get; } = new();

        public bool BufferHandles { get; set; }

        public bool ImageHandles { get; set; }

        public Action? Recover { get; set; }

        bool IGuestBufferStore.MarkCpuWrite(ulong address, ulong size)
        {
            Calls.Add($"buffer.write {address:X}+{size:X}");
            Recover?.Invoke();
            return BufferHandles;
        }

        public bool DownloadToCpu(ulong address, ulong size)
        {
            Calls.Add($"buffer.pull {address:X}+{size:X}");
            Recover?.Invoke();
            return BufferHandles;
        }

        bool IGuestImageStore.MarkCpuWrite(ulong address, ulong size)
        {
            Calls.Add($"image.write {address:X}+{size:X}");
            return ImageHandles;
        }

        public void Unregister(ulong address, ulong size) => Calls.Add($"image.unregister {address:X}+{size:X}");

        void IGuestBufferStore.EnsureDeviceAddressCoverage(ulong address, ulong size) =>
            Calls.Add($"buffer.cover {address:X}+{size:X}");
    }

    // A relay that is detaching: it rejects all work.
    private sealed class RejectingQueue : IGpuQueueRelay
    {
        public bool IsGpuQueueThread => false;

        public void Post(Action work) => throw new InvalidOperationException("rejected");

        public bool TryPost(Action work) => false;

        public void RunOnGpuQueue(Action work) => throw new InvalidOperationException("rejected");

        public bool TryRunOnGpuQueue(Action work) => false;
    }

    // Runs posted work only when asked (never, here), and work it must finish on a thread of its own after a delay.
    private sealed class DeferringQueue : IGpuQueueRelay
    {
        private readonly List<Action> _posted = [];

        public bool IsGpuQueueThread => false;

        public void Post(Action work)
        {
            lock (_posted) _posted.Add(work);
        }

        public void RunOnGpuQueue(Action work) => _ = TryRunOnGpuQueue(work);

        public bool TryRunOnGpuQueue(Action work)
        {
            var worker = new Thread(() =>
            {
                Thread.Sleep(50);
                work();
            }) { IsBackground = true };
            worker.Start();
            worker.Join();
            return true;
        }
    }

    private sealed class InlineQueue : IGpuQueueRelay
    {
        public int Runs { get; private set; }

        public bool IsGpuQueueThread { get; set; } = true;

        public bool Accepting { get; set; } = true;

        public int Posts { get; private set; }

        public void Post(Action work)
        {
            Posts++;
            work();
        }

        public void RunOnGpuQueue(Action work)
        {
            Runs++;
            work();
        }

        public bool TryRunOnGpuQueue(Action work)
        {
            if (!Accepting)
            {
                return false;
            }

            RunOnGpuQueue(work);
            return true;
        }
    }

    private sealed class RecordingScheduler : IGpuTickScheduler
    {
        public List<string> Calls { get; } = new();

        public bool Active { get; set; }

        public ulong CurrentTick { get; set; } = 7;

        public bool InsideTickCallback { get; set; }

        public void Finish()
        {
            Calls.Add("finish");
            CurrentTick++;
        }

        public void WaitForPriorityOperations(ulong tick) => Calls.Add($"wait_priority {tick}");

        public void FinishMemoryAccess()
        {
            var tick = CurrentTick;
            Finish();
            WaitForPriorityOperations(tick);
        }

        public event Action? RecordingStarted;

        // The first recording, as the submission scheduler starts it: what runs on the event is done before the recording is
        // handed out.
        public void StartRecording()
        {
            Active = true;
            RecordingStarted?.Invoke();
        }
    }

    private readonly RecordingStores _stores = new();
    private readonly GuestGpuMemory _memory;

    public GuestGpuMemoryTests()
    {
        _memory = new GuestGpuMemory(new RecordingAddressSpace());
        _memory.AttachStores(_stores, _stores);
    }

    private void RegisterQuietly(ulong address, ulong size, GuestPageProtection protection)
    {
        _memory.Register(address, size, protection);
        _stores.Calls.Clear();
    }

    [Fact]
    public void Register_ThenCoversSubSpansOnly()
    {
        _memory.Register(0x10000, 0x4000, ReadWrite);

        Assert.True(_memory.Covers(0x10000, 0x4000));
        Assert.True(_memory.Covers(0x11000, 0x8));
        Assert.False(_memory.Covers(0x13FF8, 0x10));
        Assert.False(_memory.Covers(1UL << 40, 0x8));
        Assert.Equal(new[] { "buffer.write 10000+4000", "image.write 10000+4000" }, _stores.Calls);

        _stores.Calls.Clear();
        _memory.Unregister(0x10000, 0x4000);
        Assert.False(_memory.Covers(0x11000, 0x8));
        Assert.Equal(new[] { "buffer.write 10000+4000", "image.unregister 10000+4000" }, _stores.Calls);
        _memory.Dispose();
    }

    private static string[] Covered(RecordingStores stores) =>
        stores.Calls.Where(call => call.StartsWith("buffer.cover", StringComparison.Ordinal)).ToArray();

    // GPU memory mapped before the queue records waits for its owners: buffers need a recording command buffer. The first
    // recording covers it before any work is recorded, with no later mapping to bring it in.
    [Fact]
    public void TheFirstRecordingCoversEarlierMappingsBeforeItRecords()
    {
        using var memory = new GuestGpuMemory(new RecordingAddressSpace());
        var stores = new RecordingStores();
        memory.AttachStores(stores, stores);
        memory.Register(0x10000, 0x4000, ReadWrite);
        memory.EnsureGpuCoverage(0x10000, 0x4000);
        var scheduler = new RecordingScheduler();
        memory.AttachGpuQueue(new InlineQueue(), scheduler);
        Assert.Empty(Covered(stores));

        scheduler.StartRecording();
        Assert.Equal(new[] { "buffer.cover 10000+4000" }, Covered(stores));
    }

    // A queue that records already when it attaches covers what was mapped before it at once.
    [Fact]
    public void AttachingARecordingQueueCoversEarlierMappings()
    {
        using var memory = new GuestGpuMemory(new RecordingAddressSpace());
        var stores = new RecordingStores();
        memory.AttachStores(stores, stores);
        memory.Register(0x10000, 0x4000, ReadWrite);
        memory.EnsureGpuCoverage(0x10000, 0x4000);
        memory.AttachGpuQueue(new InlineQueue { IsGpuQueueThread = false }, new RecordingScheduler { Active = true });
        Assert.Equal(new[] { "buffer.cover 10000+4000" }, Covered(stores));
    }

    // Attached from another thread while it records, a queue that runs posted work later still gives the waiting ranges
    // their owners on its own thread before the attachment returns.
    [Fact]
    public void AttachingARecordingQueueFromAnotherThreadCoversBeforeItReturns()
    {
        using var memory = new GuestGpuMemory(new RecordingAddressSpace());
        var stores = new RecordingStores();
        memory.AttachStores(stores, stores);
        memory.Register(0x10000, 0x4000, ReadWrite);
        memory.EnsureGpuCoverage(0x10000, 0x4000);
        memory.AttachGpuQueue(new DeferringQueue(), new RecordingScheduler { Active = true });
        Assert.Equal(new[] { "buffer.cover 10000+4000" }, Covered(stores));
    }

    // A relay that rejects the coverage work (it is detaching) leaves the range waiting, and the next queue covers it.
    [Fact]
    public void RejectedCoverageWaitsForTheNextQueue()
    {
        using var memory = new GuestGpuMemory(new RecordingAddressSpace());
        var stores = new RecordingStores();
        memory.AttachStores(stores, stores);
        memory.Register(0x10000, 0x4000, ReadWrite);
        var scheduler = new RecordingScheduler { Active = true };
        memory.AttachGpuQueue(new RejectingQueue(), scheduler);
        memory.EnsureGpuCoverage(0x10000, 0x4000);
        Assert.Empty(Covered(stores));

        memory.AttachGpuQueue(new InlineQueue { IsGpuQueueThread = false }, scheduler);
        memory.Register(0x20000, 0x4000, ReadWrite);
        memory.EnsureGpuCoverage(0x20000, 0x4000);
        Assert.Equal(new[] { "buffer.cover 10000+4000", "buffer.cover 20000+4000" }, Covered(stores));
    }

    // A mapping that queues its range while the attaching queue covers the waiting ones sees no attachment: the queue
    // covers that range too before it is attached, so no use of the attachment finds a range still waiting.
    [Fact]
    public void ARangeQueuedDuringTheAttachIsCoveredBeforeTheQueueIsUsed()
    {
        using var memory = new GuestGpuMemory(new RecordingAddressSpace());
        var stores = new RecordingStores();
        memory.AttachStores(stores, stores);
        foreach (var address in new ulong[] { 0x10000, 0x20000, 0x30000 })
            memory.Register(address, 0x4000, ReadWrite);
        memory.EnsureGpuCoverage(0x10000, 0x4000);
        var queue = new RacingQueue(memory, stores);

        memory.AttachGpuQueue(queue, new RecordingScheduler { Active = true });

        Assert.Empty(queue.EarlyUses);
        Assert.Contains("buffer.cover 20000+4000", Covered(stores));
    }

    // A relay that rejects the coverage of the waiting ranges (it is detaching) is not attached: the queue attached before
    // goes on covering mappings, the waiting range first.
    [Fact]
    public void ARelayThatRejectsTheWaitingCoverageIsNotAttached()
    {
        using var memory = new GuestGpuMemory(new RecordingAddressSpace());
        var stores = new RecordingStores();
        memory.AttachStores(stores, stores);
        memory.Register(0x10000, 0x4000, ReadWrite);
        memory.Register(0x20000, 0x4000, ReadWrite);
        var scheduler = new RecordingScheduler();
        memory.AttachGpuQueue(new InlineQueue { IsGpuQueueThread = false }, scheduler);
        memory.EnsureGpuCoverage(0x10000, 0x4000);
        scheduler.Active = true;

        memory.AttachGpuQueue(new RejectingQueue(), scheduler);
        memory.EnsureGpuCoverage(0x20000, 0x4000);

        Assert.Equal(new[] { "buffer.cover 10000+4000", "buffer.cover 20000+4000" }, Covered(stores));
    }

    // Covers on another thread. Its first run races a mapping that queues 0x20000 once the run has taken the waiting
    // ranges; each run first maps 0x30000 again, which posts its coverage once the queue is attached.
    private sealed class RacingQueue(GuestGpuMemory memory, RecordingStores stores) : IGpuQueueRelay
    {
        private int _runs;

        public List<string> EarlyUses { get; } = [];

        public bool IsGpuQueueThread => false;

        public void Post(Action work)
        {
            if (!Covered(stores).Contains("buffer.cover 20000+4000"))
                EarlyUses.Add("the attachment was used while 0x20000 waited");
            work();
        }

        public void RunOnGpuQueue(Action work) => _ = TryRunOnGpuQueue(work);

        public bool TryRunOnGpuQueue(Action work)
        {
            memory.EnsureGpuCoverage(0x30000, 0x4000);
            work();
            if (++_runs == 1)
                memory.EnsureGpuCoverage(0x20000, 0x4000);
            return true;
        }
    }

    [Fact]
    public void CoverageQueryRejectsDisposedMemory()
    {
        var memory = new GuestGpuMemory(new RecordingAddressSpace());
        memory.Register(0x10000, 0x1000, ReadWrite);
        memory.Dispose();

        Assert.Throws<ObjectDisposedException>(() => memory.Covers(0x10000, 8));
        Assert.Throws<ObjectDisposedException>(() => memory.OverlapsRegistered(0x10000, 8));
    }

    // An unmap publishes its spans before the host views go. A reader that took the version during the change must see a
    // newer version once the change has finished; a change that leaves the spans alone keeps the version.
    [Fact]
    public void ReadersSeeEachStepOfAMappingChange()
    {
        const ulong Block = 0x4000;
        const int Blocks = 64;
        using var memory = new GuestGpuMemory(new RecordingAddressSpace());
        var expected = new SpanSet();
        var random = new System.Random(1230);
        for (var round = 0; round < 40; round++)
        {
            memory.RunMappingChange(() =>
            {
                for (var step = 0; step < 8; step++) Step();
            });
            Compare();
        }

        void Step()
        {
            var first = random.Next(Blocks);
            var (address, size) = (Block * (ulong)(1 + first), Block * (ulong)random.Next(1, Blocks - first + 1));
            if (random.Next(2) == 0)
            {
                memory.Register(address, size, ReadWrite);
                expected.Add(address, size);
            }
            else
            {
                memory.Unregister(address, size);
                expected.Remove(address, size);
            }

            Compare();
        }

        void Compare()
        {
            for (var block = 0; block < Blocks; block++)
            {
                var address = Block * (ulong)(1 + block);
                Assert.Equal(expected.Contains(address, Block), memory.Covers(address, Block));
                Assert.Equal(expected.Overlaps(address, Block * 3), memory.OverlapsRegistered(address, Block * 3));
                var holds = memory.TryGetSpan(address + 8, out var start, out var end);
                Assert.Equal(expected.Contains(address + 8, 1), holds);
                if (holds) Assert.True(start <= address && end >= address + Block && expected.Contains(start, end - start));
            }
        }
    }

    [Fact]
    public void AMappingChangePublishesANewVersionAfterItFinishes()
    {
        using var memory = new GuestGpuMemory(new RecordingAddressSpace());
        memory.Register(0x10000, 0x4000, ReadWrite);
        var during = 0L;
        memory.RunMappingChange(() =>
        {
            memory.Unregister(0x10000, 0x4000);
            during = memory.SpanVersion;
        });
        Assert.True(memory.SpanVersion > during);

        var unchanged = memory.SpanVersion;
        memory.RunMappingChange(() => { });
        Assert.Equal(unchanged, memory.SpanVersion);
    }

    [Fact]
    public void CoveragePublicationPreservesSplitRangesAndVersions()
    {
        using var memory = new GuestGpuMemory(new RecordingAddressSpace());
        memory.Register(0x10000, 0x4000, ReadWrite);
        var version = memory.SpanVersion;
        memory.Unregister(0x11000, 0x2000);
        Assert.True(memory.SpanVersion > version);
        Assert.True(memory.Covers(0x10000, 0x1000));
        Assert.True(memory.Covers(0x13000, 0x1000));
        Assert.False(memory.Covers(0x10fff, 2));
        Assert.False(memory.Covers(0x12000, 8));
        memory.Register(0x11000, 0x2000, ReadWrite);
        Assert.True(memory.Covers(0x10000, 0x4000));
        memory.Unregister(0x10000, 0x4000);
        Assert.False(memory.Covers(0x10000, 8));
    }

    [Fact]
    public async Task ReadersObserveCompletedCoveragePublications()
    {
        using var memory = new GuestGpuMemory(new RecordingAddressSpace());
        using var phases = new Barrier(5);
        var failures = 0;
        var readers = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            for (var iteration = 0; iteration < 100; iteration++)
            {
                for (var phase = 0; phase < 2; phase++)
                {
                    Assert.True(phases.SignalAndWait(TimeSpan.FromSeconds(10)));
                    for (var read = 0; read < 100; read++)
                        if (memory.Covers(0x10000, 0x1000) != (phase == 0)) Interlocked.Increment(ref failures);
                    Assert.True(phases.SignalAndWait(TimeSpan.FromSeconds(10)));
                }
            }
        })).ToArray();
        for (var iteration = 0; iteration < 100; iteration++)
        {
            memory.Register(0x10000, 0x1000, ReadWrite);
            Assert.True(phases.SignalAndWait(TimeSpan.FromSeconds(10)));
            Assert.True(phases.SignalAndWait(TimeSpan.FromSeconds(10)));
            memory.Unregister(0x10000, 0x1000);
            Assert.True(phases.SignalAndWait(TimeSpan.FromSeconds(10)));
            Assert.True(phases.SignalAndWait(TimeSpan.FromSeconds(10)));
        }
        await Task.WhenAll(readers).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(0, failures);
    }

    [Fact]
    public async Task CoverageReadersKeepStableRangesDuringMappingChanges()
    {
        using var memory = new GuestGpuMemory(new RecordingAddressSpace());
        memory.Register(0x10000, 0x1000, ReadWrite);
        using var ready = new CountdownEvent(4);
        var stop = 0;
        var failures = 0;
        var readers = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            ready.Signal();
            while (Volatile.Read(ref stop) == 0)
            {
                if (!memory.Covers(0x10000, 0x1000) || memory.Covers(0x12000, 8))
                    Interlocked.Increment(ref failures);
                memory.Covers(0x14000, 8);
            }
        })).ToArray();
        try
        {
            Assert.True(ready.Wait(TimeSpan.FromSeconds(10)));
            for (var iteration = 0; iteration < 500; iteration++)
            {
                memory.Register(0x14000, 0x2000, ReadWrite);
                memory.Unregister(0x14000, 0x1000);
                memory.Unregister(0x15000, 0x1000);
            }
        }
        finally
        {
            Volatile.Write(ref stop, 1);
            await Task.WhenAll(readers).WaitAsync(TimeSpan.FromSeconds(10));
        }
        Assert.Equal(0, failures);
        Assert.False(memory.Covers(0x14000, 0x2000));
        memory.Unregister(0x10000, 0x1000);
    }

    [Fact]
    public void RegisterLazyRange_CoversWritesAndFaultsWithoutRegisteringSpans()
    {
        _memory.RegisterLazyRange(0x100000, 0x10000);

        Assert.False(_memory.Covers(0x104000, 0x2000));
        Assert.False(_memory.OverlapsRegistered(0x104000, 0x2000));
        Assert.True(_memory.MarkCpuWrite(0x104000, 0x2000));
        Assert.Equal(new[] { "buffer.write 104000+2000", "image.write 104000+2000" }, _stores.Calls);

        _stores.Calls.Clear();
        _stores.ImageHandles = true;
        Assert.True(_memory.TryResolveFault(FaultKind.Write, 0x104010));
        Assert.Equal(new[] { "buffer.write 104010+8", "image.write 104010+8" }, _stores.Calls);

        _stores.Calls.Clear();
        _memory.UnregisterLazyRange(0x100000, 0x10000);
        Assert.False(_memory.MarkCpuWrite(0x104000, 0x2000));
        Assert.False(_memory.TryResolveFault(FaultKind.Write, 0x104010));
        Assert.Empty(_stores.Calls);
        _memory.Dispose();
    }

    [Fact]
    public void Register_MarksTheMappedContentWrittenOnTheGpuQueue()
    {
        var queue = new InlineQueue { IsGpuQueueThread = false };
        var scheduler = new RecordingScheduler();
        _memory.AttachGpuQueue(queue, scheduler);

        _memory.Register(0x20000, 0x2000, ReadWrite);

        Assert.Equal(1, queue.Posts);
        Assert.Equal(new[] { "buffer.write 20000+2000", "image.write 20000+2000" }, _stores.Calls);
        Assert.Empty(scheduler.Calls);
        _memory.AttachGpuQueue(null, null);
        _memory.Dispose();
    }

    [Theory]
    [InlineData(FaultKind.Write, "buffer.write 10010+8", "image.write 10010+8")]
    [InlineData(FaultKind.Read, "buffer.pull 10010+8")]
    [InlineData(FaultKind.Execute)]
    [InlineData(FaultKind.Unknown, "buffer.pull 10010+8")]
    public void TryResolveFault_NotifiesStoresButDeclinesWhenNoneRecovers(FaultKind kind, params string[] expected)
    {
        RegisterQuietly(0x10000, 0x1000, ReadWrite);

        Assert.False(_memory.TryResolveFault(kind, 0x10010));
        Assert.Equal(expected, _stores.Calls);

        _memory.Unregister(0x10000, 0x1000);
        _memory.Dispose();
    }

    [Theory]
    [InlineData(FaultKind.Write, true, false)]
    [InlineData(FaultKind.Write, false, true)]
    [InlineData(FaultKind.Read, true, false)]
    public void TryResolveFault_ClaimsWhenAStoreRecovers(FaultKind kind, bool buffer, bool image)
    {
        _stores.BufferHandles = buffer;
        _stores.ImageHandles = image;
        RegisterQuietly(0x10000, 0x1000, ReadWrite);

        Assert.True(_memory.TryResolveFault(kind, 0x10010));

        _memory.Unregister(0x10000, 0x1000);
        _memory.Dispose();
    }

    [Fact]
    public void TryResolveFault_WriteNotifiesBothStoresEvenWhenTheFirstRecovers()
    {
        _stores.BufferHandles = true;
        RegisterQuietly(0x10000, 0x1000, ReadWrite);

        Assert.True(_memory.TryResolveFault(FaultKind.Write, 0x10010));
        Assert.Equal(new[] { "buffer.write 10010+8", "image.write 10010+8" }, _stores.Calls);

        _memory.Unregister(0x10000, 0x1000);
        _memory.Dispose();
    }

    [Theory]
    [InlineData(FaultKind.Read, true)]
    [InlineData(FaultKind.Write, false)]
    public void TryResolveFault_RetriesAfterRecoveryWhenAWatchIsRearmed(FaultKind kind, bool blockReads)
    {
        _stores.BufferHandles = true;
        RegisterQuietly(0x10000, 0x1000, ReadWrite);
        _memory.Pages.AddWatch(0x10000, 0x1000, blockReads);
        var rearm = true;
        _stores.Recover = () =>
        {
            _memory.Pages.RemoveWatch(0x10000, 0x1000, blockReads);
            if (rearm)
                _memory.Pages.AddWatch(0x10000, 0x1000, blockReads);
        };

        Assert.True(_memory.TryResolveFault(kind, 0x10010));
        Assert.False(_memory.Pages.Allows(0x10010, kind));
        rearm = false;
        Assert.True(_memory.TryResolveFault(kind, 0x10010));
        Assert.True(_memory.Pages.Allows(0x10010, kind));
        Assert.Equal(2, _stores.Calls.Count(call => call.StartsWith("buffer.", StringComparison.Ordinal)));
        _stores.Recover = null;

        _memory.Unregister(0x10000, 0x1000);
        _memory.Dispose();
    }

    [Fact]
    public void TryResolveFault_OutsideMappedSpansIsDeclined()
    {
        _stores.BufferHandles = true;
        RegisterQuietly(0x10000, 0x1000, ReadWrite);

        Assert.False(_memory.TryResolveFault(FaultKind.Write, 0x20000));
        Assert.False(_memory.MarkCpuWrite(0x20000, 0x10));
        Assert.Empty(_stores.Calls);

        Assert.True(_memory.MarkCpuWrite(0x10100, 0x10));
        Assert.Equal(new[] { "buffer.write 10100+10", "image.write 10100+10" }, _stores.Calls);

        _memory.Unregister(0x10000, 0x1000);
        _memory.Dispose();
    }

    // The fault address lies in the page whose protection stopped the access; a store to the last
    // bytes of a span is resolved there, and an access that also reaches the next page faults again on it.
    [Fact]
    public void TryResolveFault_ResolvesAccessesToTheLastBytesOfASpan()
    {
        _stores.BufferHandles = true;
        RegisterQuietly(0x10000, 0x1000, ReadWrite);

        Assert.True(_memory.TryResolveFault(FaultKind.Write, 0x10FFC));
        Assert.True(_memory.TryResolveFault(FaultKind.Read, 0x10FFC));
        Assert.Equal(new[] { "buffer.write 10FFC+4", "image.write 10FFC+4", "buffer.pull 10FFC+4" }, _stores.Calls);

        _memory.Unregister(0x10000, 0x1000);
        _memory.Dispose();
    }

    [Fact]
    public void TryResolveFault_DeclinesWhatTheGuestForbidsBeforeAnyStore()
    {
        _stores.BufferHandles = true;
        _stores.ImageHandles = true;
        RegisterQuietly(0x10000, 0x1000, GuestPageProtection.Read);
        RegisterQuietly(0x11000, 0x1000, GuestPageProtection.None);

        Assert.False(_memory.TryResolveFault(FaultKind.Write, 0x10010));
        Assert.False(_memory.TryResolveFault(FaultKind.Execute, 0x10010));
        Assert.False(_memory.TryResolveFault(FaultKind.Read, 0x11010));
        Assert.Empty(_stores.Calls);
        Assert.True(_memory.TryResolveFault(FaultKind.Read, 0x10010));
        Assert.Equal(new[] { "buffer.pull 10010+8" }, _stores.Calls);

        _memory.Unregister(0x10000, 0x2000);
        _memory.Dispose();
    }

    [Fact]
    public void NoteProtected_AppliesTheDerivedProtectionOnCoveredRangesOnly()
    {
        var space = new RecordingAddressSpace();
        using var memory = new GuestGpuMemory(space);
        memory.AttachStores(_stores, _stores);
        memory.Register(0x10000, 0x2000, ReadWrite);
        Assert.Equal(new[] { (0x10000UL, 0x2000UL, ReadWrite) }, space.Protects);

        Assert.False(memory.NoteProtected(0x20000, 0x1000, GuestPageProtection.Read));
        Assert.Single(space.Protects);

        Assert.True(memory.NoteProtected(0x10000, 0x1000, GuestPageProtection.Read));
        Assert.Equal((0x10000UL, 0x1000UL, GuestPageProtection.Read), space.Protects[1]);
        Assert.Equal(GuestPageProtection.Read, memory.Pages.Permissions.Lookup(0x10000));
        Assert.Equal(ReadWrite, memory.Pages.Permissions.Lookup(0x11000));

        memory.Unregister(0x10000, 0x2000);
        Assert.Equal(ReadWrite, memory.Pages.Permissions.Lookup(0x10000));
    }

    [Fact]
    public void AttachStores_NullStoresDeclineEveryFault()
    {
        _memory.AttachStores(null, null);
        RegisterQuietly(0x10000, 0x1000, ReadWrite);

        Assert.False(_memory.TryResolveFault(FaultKind.Write, 0x10010));
        Assert.False(_memory.TryResolveFault(FaultKind.Read, 0x10010));
        Assert.True(_memory.MarkCpuWrite(0x10010, 8));
        Assert.Empty(_stores.Calls);

        _memory.Unregister(0x10000, 0x1000);
        _memory.Dispose();
    }

    [Fact]
    public void Unregister_RunsOnTheGpuQueueWhenAttached()
    {
        var queue = new InlineQueue { IsGpuQueueThread = false };
        RegisterQuietly(0x10000, 0x1000, ReadWrite);
        _memory.AttachGpuQueue(queue, null);

        _memory.Unregister(0x10000, 0x1000);

        Assert.Equal(1, queue.Runs);
        Assert.False(_memory.Covers(0x10000, 0x1000));
        _memory.Dispose();
    }

    [Fact]
    public void MappingChangeFinishesGpuWorkBeforeRunningTheTransaction()
    {
        var scheduler = new RecordingScheduler { Active = true };
        var queue = new InlineQueue { IsGpuQueueThread = false };
        _memory.AttachGpuQueue(queue, scheduler);
        _memory.RunMappingChange(() => scheduler.Calls.Add("change"));
        Assert.Equal(new[] { "finish", "wait_priority 7", "change" }, scheduler.Calls);
        Assert.Equal(1, queue.Runs);
        _memory.AttachGpuQueue(null, null);
        _memory.Dispose();
    }

    [Fact]
    public void AMappingChangeOfSettledPagesWaitsForNothing()
    {
        var scheduler = new RecordingScheduler { Active = true };
        RegisterQuietly(0x10000, 0x1000, ReadWrite);
        RegisterQuietly(0x20000, 0x1000, ReadWrite);
        _memory.AttachGpuQueue(new InlineQueue(), scheduler);
        _memory.RunMappingChange(() => _memory.Unregister(0x10000, 0x1000), (_, _) => true);
        Assert.Empty(scheduler.Calls);
        _memory.Unregister(0x20000, 0x1000);
        Assert.Equal(new[] { "finish", "wait_priority 7" }, scheduler.Calls);
        _memory.AttachGpuQueue(null, null);
        _memory.Dispose();
    }

    [Fact]
    public async Task MappingChangeWaitsForDetachWhenTheRelayCloses()
    {
        var queue = new InlineQueue { IsGpuQueueThread = false, Accepting = false };
        var scheduler = new RecordingScheduler { Active = true };
        _memory.AttachGpuQueue(queue, scheduler);
        var changes = 0;
        var completion = Task.Run(() => _memory.RunMappingChange(() => Interlocked.Increment(ref changes)));
        try
        {
            Assert.False(await SchedulingTestSupport.CompletesWithin(completion, 100));
            Assert.Equal(0, Volatile.Read(ref changes));
        }
        finally
        {
            _memory.AttachGpuQueue(null, null);
        }
        Assert.True(await SchedulingTestSupport.CompletesWithin(completion, 5000));
        Assert.Equal(1, changes);
        Assert.Empty(scheduler.Calls);
        _memory.Dispose();
    }

    [Fact]
    public void MappingChangeRejectsCompletionCallbacks()
    {
        var previous = PageGuard.OnFatal;
        var fatals = new List<string>();
        PageGuard.OnFatal = fatals.Add;
        try
        {
            _memory.AttachGpuQueue(new InlineQueue(), new RecordingScheduler { InsideTickCallback = true });
            var changed = false;
            _memory.RunMappingChange(() => changed = true);
            Assert.False(changed);
            Assert.Single(fatals);
        }
        finally
        {
            PageGuard.OnFatal = previous;
            _memory.AttachGpuQueue(null, null);
            _memory.Dispose();
        }
    }

    [Fact]
    public void Unregister_DrainsTheSchedulerThroughTheTickItCaptured()
    {
        var scheduler = new RecordingScheduler { Active = true };
        RegisterQuietly(0x10000, 0x1000, ReadWrite);
        _memory.AttachGpuQueue(new InlineQueue(), scheduler);

        _memory.Unregister(0x10000, 0x1000);

        Assert.Equal(new[] { "finish", "wait_priority 7" }, scheduler.Calls);
        Assert.Equal(new[] { "buffer.write 10000+1000", "image.unregister 10000+1000" }, _stores.Calls);
        Assert.False(_memory.Covers(0x10000, 0x1000));

        scheduler.Active = false;
        RegisterQuietly(0x20000, 0x1000, ReadWrite);
        _memory.Unregister(0x20000, 0x1000);
        Assert.Equal(2, scheduler.Calls.Count);
        _memory.Dispose();
    }

    [Fact]
    public async Task Unregister_AfterClosureWaitsForDetachAndRunsWithoutTheScheduler()
    {
        var scheduler = new RecordingScheduler { Active = true };
        var queue = new InlineQueue { IsGpuQueueThread = false, Accepting = false };
        RegisterQuietly(0x10000, 0x1000, ReadWrite);
        _memory.AttachGpuQueue(queue, scheduler);

        var unregister = Task.Run(() => _memory.Unregister(0x10000, 0x1000));
        Assert.False(await SchedulingTestSupport.CompletesWithin(unregister, 100));
        Assert.Empty(_stores.Calls);

        _memory.AttachGpuQueue(null, null);

        Assert.True(await SchedulingTestSupport.CompletesWithin(unregister, 5000));
        Assert.Equal(0, queue.Runs);
        Assert.Empty(scheduler.Calls);
        Assert.Equal(new[] { "buffer.write 10000+1000", "image.unregister 10000+1000" }, _stores.Calls);
        Assert.False(_memory.Covers(0x10000, 0x1000));
        _memory.Dispose();
    }

    [Fact]
    public void Unregister_RefusesToRunFromATickCallbackBeforeDispatch()
    {
        var previous = PageGuard.OnFatal;
        var fatals = new List<string>();
        PageGuard.OnFatal = fatals.Add;
        try
        {
            var queue = new InlineQueue();
            RegisterQuietly(0x10000, 0x1000, ReadWrite);
            _memory.AttachGpuQueue(queue, new RecordingScheduler { Active = true, InsideTickCallback = true });

            _memory.Unregister(0x10000, 0x1000);

            Assert.Single(fatals);
            Assert.Contains("addr=0x0000000000010000", fatals[0]);
            Assert.Equal(0, queue.Runs);
            Assert.True(_memory.Covers(0x10000, 0x1000));
            _memory.AttachGpuQueue(null, null);
            _memory.Unregister(0x10000, 0x1000);
        }
        finally
        {
            PageGuard.OnFatal = previous;
        }

        _memory.Dispose();
    }
}
