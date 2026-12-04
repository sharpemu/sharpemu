// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Reflection;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.VideoOut;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.GpuCommands;

// The command thread owns the window and publishes its records to other threads. Its answers, and the host reads it makes,
// must be those of the locked window it replaces (SortedReference below), over any sequence of fetches, writes, faults and
// clears; other threads' faults and writes must reach the records and fetches they come before.
public sealed class IndirectArgumentWindowTests
{
    private const ulong Region = RecordingCommandStreamHost.MemoryBase + 0x2000;

    [Fact]
    public void ClearDropsWritesFromAnInterruptedPromotion()
    {
        const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
        var window = new IndirectArgumentWindow(new RecordingCommandStreamHost());
        var writes = (SpanSet)typeof(IndirectArgumentWindow).GetField("_writes", fields)!.GetValue(window)!;
        var spans = new SortedList<ulong, ulong>(Comparer<ulong>.Create((a, b) =>
        {
            if (a == Region + 4 * 64 || b == Region + 4 * 64)
                throw new OutOfMemoryException("Injected during fifth span insertion.");
            return a.CompareTo(b);
        }));
        typeof(SpanSet).GetField("_spans", fields)!.SetValue(writes, spans);
        for (uint i = 0; i < 8; i++) window.BeforeShaderWrite(Region + 64 * i, 4);
        var failure = Record.Exception(() => window.BeforeShaderWrite(Region + 8 * 64, 4));
        Assert.IsType<OutOfMemoryException>(failure!.GetBaseException());
        Assert.Equal(4, spans.Count);
        window.Clear();
        Assert.Empty(spans);
        for (uint i = 0; i < 9; i++) window.BeforeShaderWrite(Region + 0x1000 + 64 * i, 4);
        window.Fetch(Region, 20);
        Assert.True(window.Overlaps(Region, 1));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(8)]
    [InlineData(9)]
    public void ShaderWriteHistoryRetainsExactByteEdgesUntilClear(int count)
    {
        var window = new IndirectArgumentWindow(new RecordingCommandStreamHost());
        for (int i = 0; i < count; i++)
            window.BeforeShaderWrite(Region + (uint)i * 64, 12);
        for (int i = 0; i < count; i++)
        {
            ulong start = Region + (uint)i * 64;
            window.Fetch(start - 19, 20);
            window.Fetch(start + 11, 20);
            Assert.False(window.Overlaps(start, 12));
            window.Fetch(start + 12, 20);
            Assert.True(window.Overlaps(start + 12, 20));
        }
        window.Clear();
        window.Fetch(Region, 12);
        Assert.True(window.Overlaps(Region, 12));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void TheWindowAnswersAsTheSortedIndex(int seed)
    {
        var random = new System.Random(seed);
        var gpuWritten = new HashSet<ulong>();
        bool GpuWritten(ulong address, ulong size)
        {
            for (var block = address >> 6; block <= (address + size - 1) >> 6; block++)
                if (gpuWritten.Contains(block)) return true;
            return false;
        }

        var ownedHost = new RecordingCommandStreamHost { GpuWrittenCommandData = GpuWritten };
        var sortedHost = new RecordingCommandStreamHost { GpuWrittenCommandData = GpuWritten };
        var owned = new IndirectArgumentWindow(ownedHost);
        var sorted = new SortedReference(sortedHost);
        var fetched = new List<(ulong Address, int Size)>();
        var workerSets = new Queue<(IndirectArgumentWindow.Read[] Set, IndirectArgumentWindow.Read[] Copy)>();
        for (var step = 0; step < 4000; step++)
        {
            var address = Region + (ulong)random.Next(0x300 / 4) * 4;
            var size = new[] { 12, 16, 20 }[random.Next(3)];
            switch (random.Next(100))
            {
                case < 31:
                    fetched.Add((address, size));
                    AssertSameBytes(sorted.Fetch(address, size), owned.Fetch(address, size));
                    break;
                case < 35:
                {
                    // A multi-draw's records: one fetch per draw, at ascending addresses.
                    var stride = (ulong)new[] { 12, 16, 20, 32 }[random.Next(4)];
                    for (var draw = random.Next(2, 40); draw > 0; draw--, address += stride)
                    {
                        fetched.Add((address, size));
                        AssertSameBytes(sorted.Fetch(address, size), owned.Fetch(address, size));
                    }
                    break;
                }
                case < 55:
                {
                    var writer = fetched.Count != 0 && random.Next(3) != 0 ? fetched[random.Next(fetched.Count)] : default;
                    var start = random.Next(2) == 0 && writer != default ? writer.Address - (ulong)random.Next(8) : address;
                    var length = (ulong)(1 + random.Next(64));
                    Assert.Equal(sorted.BeforeShaderWrite(start, length, writer), owned.BeforeShaderWrite(start, length, writer));
                    break;
                }
                case < 63:
                {
                    var length = (ulong)random.Next(48);
                    sorted.Invalidate(address, length);
                    owned.Invalidate(address, length);
                    break;
                }
                case < 70:
                {
                    var length = (ulong)(1 + random.Next(32));
                    var generation = owned.Generation - random.Next(2);
                    sorted.NoteWrite(address, length, generation);
                    owned.NoteWrite(address, length, generation);
                    break;
                }
                case < 78:
                {
                    var bytes = new byte[1 + random.Next(24)];
                    random.NextBytes(bytes);
                    Assert.True(sortedHost.GuestMemory.TryWrite(address, bytes));
                    Assert.True(ownedHost.GuestMemory.TryWrite(address, bytes));
                    break;
                }
                case < 84:
                {
                    var block = address >> 6;
                    if (!gpuWritten.Remove(block)) gpuWritten.Add(block);
                    break;
                }
                case < 90:
                    sorted.Clear();
                    owned.Clear();
                    fetched.Clear();
                    break;
                case < 94:
                {
                    var set = owned.WorkerReads;
                    Assert.Equal(Describe(sorted.WorkerReads.Select(read => (read.Address, read.Size, read.Invalidated, read.Bytes))),
                        Describe(set.Select(read => (read.Address, read.Size, read.Invalidated, read.Bytes))));
                    workerSets.Enqueue((set, set.ToArray()));
                    if (workerSets.Count > 8) workerSets.Dequeue();
                    break;
                }
                default:
                {
                    var length = (ulong)random.Next(40);
                    Assert.Equal(sorted.Overlaps(address, length), owned.Overlaps(address, length));
                    break;
                }
            }

            var (probeAddress, probeSize) = fetched.Count != 0 ? fetched[random.Next(fetched.Count)] : (address, size);
            Assert.Equal(sorted.HasSaved(probeAddress, probeSize), owned.HasSaved(probeAddress, probeSize));
            Assert.Equal(sorted.HasReads, owned.HasReads);
            Assert.Equal(sorted.Generation, owned.Generation);
            Assert.Equal(sortedHost.OperandReads, ownedHost.OperandReads);
            // A deferred resolver's set never changes: later fetches and clears leave its records in place.
            foreach (var (set, copy) in workerSets) Assert.Equal(copy, set);
        }
    }

    // A count-indirect multi-draw appends records in ascending address order. Doubling the workload from
    // 1,000 to 2,000 records must cost less than three times the allocation and stay below 400 bytes per record.
    [Fact]
    public void ALongWindowPublishesInLinearTime()
    {
        static long Allocated(int records)
        {
            var window = new IndirectArgumentWindow(new RecordingCommandStreamHost());
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var record = 0; record < records; record++) Assert.Null(window.Fetch(Region + (ulong)record * 20, 20));
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Equal(records, window.WorkerReads.Length);
            return allocated;
        }

        Allocated(64);
        var thousand = Allocated(1000);
        var twoThousand = Allocated(2000);
        Assert.True(twoThousand < 400 * 2000, $"2,000 records allocated {twoThousand} bytes");
        Assert.True(twoThousand < 3 * thousand, $"1,000 records allocated {thousand} bytes and 2,000 records {twoThousand}");
    }

    [Fact]
    public void SameAddressOperandsKeepTheirSizeAndWorkerIdentityAcrossReplacement()
    {
        var window = new IndirectArgumentWindow(new RecordingCommandStreamHost());
        for (uint i = 1; i <= 20; i++) window.Fetch(Region + i * 32, 20);
        foreach (int size in new[] { 20, 4, 16, 12 }) window.Fetch(Region, size);
        var captured = window.WorkerReads;
        Assert.Equal(new[] { 4, 12, 16, 20 }, captured[..4].Select(read => read.Size));
        window.Invalidate(Region + 18, 1);
        window.Fetch(Region, 16);
        window.Fetch(Region, 20);
        var current = window.WorkerReads;
        Assert.Equal(captured.Length, current.Length);
        Assert.True(captured[3].Invalidated);
        Assert.False(current[3].Invalidated);
        Assert.NotSame(captured[3], current[3]);
        Assert.Same(captured[2], current[2]);
        Assert.Same(captured[^1], current[^1]);
        Assert.True(window.Overlaps(Region + 19, 1));
        Assert.False(window.Overlaps(Region + 20, 1));
    }

    [Fact]
    public void AnOwnershipQueryPublishingAnotherOperandKeepsBothInsertionPositions()
    {
        IndirectArgumentWindow window = null!;
        var host = new RecordingCommandStreamHost
        {
            GpuWrittenCommandData = (address, _) =>
            {
                if (address == Region + 96) window.Fetch(Region + 32, 20);
                return false;
            }
        };
        window = new IndirectArgumentWindow(host);
        window.Fetch(Region + 64, 20);
        window.Fetch(Region + 96, 20);
        Assert.Equal(new[] { Region + 32, Region + 64, Region + 96 }, window.WorkerReads.Select(read => read.Address));
    }

    [Fact]
    public void OutOfOrderInsertsKeepWorkerMembershipAndGrowPublicationStorageLinearly()
    {
        const int records = 1024;
        var host = new RecordingCommandStreamHost();
        var window = new IndirectArgumentWindow(host);
        for (int i = 0; i < 32; i++) window.Fetch(Region + (uint)(2 * i + 1) * 32, 20);
        var captured = window.WorkerReads;
        var saved = captured.ToArray();
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = records - 1; i >= 0; i--) window.Fetch(Region + (uint)(2 * i) * 32, 20);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(allocated < records * 384L, $"Allocated {allocated} bytes for {records} inserts.");
        Assert.Equal(saved, captured);
        var current = window.WorkerReads;
        Assert.Equal(records + saved.Length, current.Length);
        Assert.True(current.Zip(current.Skip(1)).All(pair => pair.First.Address < pair.Second.Address));
        var near = current[0];
        window.Invalidate(near.Address + 19, 1);
        window.Fetch(near.Address, 20);
        Assert.True(near.Invalidated);
        Assert.NotSame(near, window.WorkerReads[0]);
        Assert.True(window.Overlaps(near.Address, 1));
    }

    // A deferred resolver keeps the set it was handed: a record fetched again after its window ended, and a record
    // appended after it, leave the set's records in place.
    [Fact]
    public void AWorkerSetNeverChanges()
    {
        var window = new IndirectArgumentWindow(new RecordingCommandStreamHost());
        for (var count = 1; count <= 40; count++)
        {
            window.Clear();
            for (var record = 0; record < count; record++) Assert.Null(window.Fetch(Region + (ulong)record * 20, 20));
            var set = window.WorkerReads;
            var copy = set.ToArray();
            var last = Region + (ulong)(count - 1) * 20;
            window.Invalidate(last + 8, 4);
            Assert.Null(window.Fetch(last, 20));
            Assert.Null(window.Fetch(last + 20, 20));
            Assert.Equal(copy, set);
            Assert.Equal(count + 1, window.WorkerReads.Length);
        }
    }

    // A record the CPU set (two 72-byte argument structs) shares its page with records a GPU write is pending on: the CPU
    // records are kept and served from the window, the GPU-written ones are not kept.
    [Fact]
    public void ACpuSetRecordBesideGpuWrittenRecordsOnItsPageIsKept()
    {
        const ulong page = RecordingCommandStreamHost.MemoryBase + 0x3000;
        var host = new RecordingCommandStreamHost
        {
            GpuWrittenCommandData = (address, size) => address < page + 144 + 0x100 && page + 144 < address + size,
        };
        host.GuestMemory.TryWrite(page, Enumerable.Range(1, 144).Select(value => (byte)value).ToArray());
        var window = new IndirectArgumentWindow(host);

        Assert.Null(window.Fetch(page, 12));
        Assert.Null(window.Fetch(page + 72, 12));
        Assert.Null(window.Fetch(page + 144, 12));
        Assert.True(window.Overlaps(page, 12));
        Assert.True(window.Overlaps(page + 72, 12));
        Assert.False(window.Overlaps(page + 144, 12));

        // Each record's own packet writes it: the CPU records keep their operands.
        Assert.True(window.BeforeShaderWrite(page, 12, (page, 12)));
        Assert.True(window.BeforeShaderWrite(page + 72, 12, (page + 72, 12)));
        Assert.False(window.BeforeShaderWrite(page + 144, 12, (page + 144, 12)));
        Assert.Equal(Enumerable.Range(1, 12).Select(value => (byte)value), window.Fetch(page, 12)!);
        Assert.Equal(Enumerable.Range(73, 12).Select(value => (byte)value), window.Fetch(page + 72, 12)!);
        Assert.True(window.HasSaved(page + 72, 12));
        Assert.False(window.HasSaved(page + 144, 12));
        Assert.Null(window.Fetch(page + 144, 12));
    }

    // Another writer's write over a fetched record ends its window: the next fetch reads the record when it executes.
    [Fact]
    public void AnotherWritersWriteEndsARecordsWindow()
    {
        const ulong record = RecordingCommandStreamHost.MemoryBase + 0x3400;
        var host = new RecordingCommandStreamHost();
        var window = new IndirectArgumentWindow(host);
        Assert.Null(window.Fetch(record, 20));
        Assert.True(window.BeforeShaderWrite(record + 4, 4, (record + 0x100, 20)));
        Assert.False(window.HasSaved(record, 20));
        Assert.Null(window.Fetch(record, 20));
        Assert.Empty(host.OperandReads);
    }

    // A record the command thread fetched is visible to a guest thread at once, and a guest store over it on that thread
    // ends its window: the next fetch reads the record when it executes.
    [Fact]
    public async Task AGuestStoreOnAnotherThreadReachesEveryPublishedRecord()
    {
        var host = new RecordingCommandStreamHost();
        var window = new IndirectArgumentWindow(host);
        using var request = new SemaphoreSlim(0);
        using var done = new SemaphoreSlim(0);
        var target = 0UL;
        var seen = 0;
        var guest = Task.Factory.StartNew(() =>
        {
            for (var round = 0; round < 500; round++)
            {
                if (!request.Wait(5000)) return;
                var record = Volatile.Read(ref target);
                var visible = window.Overlaps(record, 20) && window.WorkerReads.Any(read => read.Address == record);
                Volatile.Write(ref seen, visible ? 1 : 0);
                done.Release();
                if (!request.Wait(5000)) return;
                window.Invalidate(record + 8, 4);
                done.Release();
            }
        }, TaskCreationOptions.LongRunning);

        for (var round = 0; round < 500; round++)
        {
            var record = Region + (ulong)(round % 50) * 20;
            if (round % 50 == 0) window.Clear();
            Assert.Null(window.Fetch(record, 20));
            Volatile.Write(ref target, record);
            request.Release();
            Assert.True(done.Wait(5000));
            Assert.Equal(1, Volatile.Read(ref seen));
            Assert.True(window.BeforeShaderWrite(record, 20, (record, 20)));
            Assert.NotNull(window.Fetch(record, 20));
            request.Release();
            Assert.True(done.Wait(5000));
            Assert.Null(window.Fetch(record, 20));
            Assert.False(window.HasSaved(record, 20));
        }

        await guest.WaitAsync(TimeSpan.FromSeconds(5));
    }

    // A write another thread notes in this generation (a deferred-run finalizer, a kernel write) keeps a later fetch of a
    // record under it from being kept. A write noted for an earlier generation reaches no later one, whether it comes
    // before or after one of the current generation, and a clear ends the current generation's writes.
    [Fact]
    public async Task AnotherThreadsWriteKeepsALaterFetchFromBeingKept()
    {
        var host = new RecordingCommandStreamHost();
        var window = new IndirectArgumentWindow(host);
        Task NoteOnAnotherThread(ulong address, ulong size, long generation) =>
            Task.Factory.StartNew(() => window.NoteWrite(address, size, generation), CancellationToken.None,
                TaskCreationOptions.LongRunning, TaskScheduler.Default).WaitAsync(TimeSpan.FromSeconds(5));
        for (var round = 0; round < 200; round++)
        {
            var record = Region + (ulong)(round % 40) * 20;
            if (round % 40 == 0) window.Clear();
            await NoteOnAnotherThread(record + 4, 8, window.Generation);
            Assert.Null(window.Fetch(record, 20));
            Assert.False(window.BeforeShaderWrite(record, 20, (record, 20)));
            Assert.Null(window.Fetch(record, 20));
        }

        window.Clear();
        var current = window.Generation;
        await NoteOnAnotherThread(Region + 0x104, 8, current - 1);
        await NoteOnAnotherThread(Region + 4, 8, current);
        await NoteOnAnotherThread(Region + 0x204, 8, current - 1);
        Assert.Null(window.Fetch(Region, 20));
        Assert.False(window.BeforeShaderWrite(Region, 20, (Region, 20)));
        foreach (var kept in new[] { Region + 0x100, Region + 0x200 })
        {
            Assert.Null(window.Fetch(kept, 20));
            Assert.True(window.BeforeShaderWrite(kept, 20, (kept, 20)));
            Assert.NotNull(window.Fetch(kept, 20));
        }

        window.Clear();
        Assert.Null(window.Fetch(Region, 20));
        Assert.True(window.BeforeShaderWrite(Region, 20, (Region, 20)));
        Assert.NotNull(window.Fetch(Region, 20));
    }

    // Guest stores and other threads' writes run beside the command thread's fetches, writes and clears. Records no other
    // thread reaches behave as on one thread: they register, keep their operand and serve it, and writes noted for an
    // earlier generation never reach them.
    [Fact]
    public async Task ConcurrentStoresWritesAndFetchesStayConsistent()
    {
        const ulong stores = Region, writes = Region + 0x1000, quiet = Region + 0x2000, untouched = Region + 0x8000;
        var host = new RecordingCommandStreamHost();
        var window = new IndirectArgumentWindow(host);
        var stop = 0;
        var failures = new System.Collections.Concurrent.ConcurrentQueue<string>();
        Task Run(Action<System.Random> body, int seed) => Task.Factory.StartNew(() =>
        {
            var random = new System.Random(seed);
            try
            {
                while (Volatile.Read(ref stop) == 0) body(random);
            }
            catch (Exception exception)
            {
                failures.Enqueue(exception.ToString());
            }
        }, TaskCreationOptions.LongRunning);

        var guest = Run(random =>
        {
            window.Invalidate(stores + (ulong)random.Next(0x400), (ulong)(1 + random.Next(32)));
            if (window.Overlaps(untouched, 64)) failures.Enqueue("an untouched range read as fetched");
        }, 1);
        var worker = Run(random =>
        {
            window.NoteWrite(writes + (ulong)random.Next(0x400), (ulong)(1 + random.Next(16)), window.Generation);
            window.NoteWrite(quiet + (ulong)random.Next(0x400), (ulong)(1 + random.Next(16)), window.Generation - 1);
        }, 2);

        var commands = new System.Random(3);
        var state = new int[0x400 / 20];
        var rounds = 0;
        try
        {
            var deadline = Environment.TickCount64 + 400;
            for (; Environment.TickCount64 < deadline && failures.IsEmpty; rounds++)
            {
                var record = (commands.Next(2) == 0 ? stores : writes) + (ulong)commands.Next(0x400 / 4) * 4;
                window.Fetch(record, 20);
                window.BeforeShaderWrite(record + (ulong)commands.Next(24), (ulong)(1 + commands.Next(16)),
                    commands.Next(2) == 0 ? (record, 20) : default);

                var slot = commands.Next(state.Length);
                var address = quiet + (ulong)slot * 20;
                Assert.Equal(state[slot] == 2, window.Fetch(address, 20) is not null);
                Assert.True(window.Overlaps(address, 20));
                if (state[slot] == 0) state[slot] = 1;
                else if (state[slot] == 1 && commands.Next(2) == 0)
                {
                    Assert.True(window.BeforeShaderWrite(address, 20, (address, 20)));
                    state[slot] = 2;
                }

                if (commands.Next(16) == 0)
                {
                    window.Clear();
                    Array.Clear(state);
                }
            }
        }
        finally
        {
            Volatile.Write(ref stop, 1);
            await Task.WhenAll(guest, worker);
        }

        Assert.True(failures.IsEmpty, string.Join(Environment.NewLine, failures.Take(3)));
        Assert.True(rounds > 100);
    }

    // Another thread asks whether a range holds a fetched record while the command thread fetches and clears records:
    // its walk never meets the index halfway through a change.
    [Fact]
    public async Task OverlapsOnAnotherThreadBesideFetchesAndClears()
    {
        var window = new IndirectArgumentWindow(new RecordingCommandStreamHost());
        var stop = 0;
        Exception? failure = null;
        var reader = Task.Factory.StartNew(() =>
        {
            try
            {
                for (var probe = 0; Volatile.Read(ref stop) == 0; probe++)
                    window.Overlaps(Region + (ulong)(probe % 0x400), 64);
            }
            catch (Exception exception)
            {
                Volatile.Write(ref failure, exception);
            }
        }, TaskCreationOptions.LongRunning);

        try
        {
            var deadline = Environment.TickCount64 + 300;
            for (var round = 0; Environment.TickCount64 < deadline && Volatile.Read(ref failure) is null; round++)
            {
                for (var record = 0; record < 64; record++)
                    window.Fetch(Region + (ulong)((record * 37 + round) % 0x100) * 4, 12);
                window.Clear();
            }
        }
        finally
        {
            Volatile.Write(ref stop, 1);
            await reader;
        }

        Assert.Null(failure);
    }

    // A guest store over a range with a fetched record at each end, the far one saved by its own packet. Once the
    // command thread has seen the near record's window end, the next record it registers comes after the whole store:
    // the far record's window has ended too, and it is read when it executes.
    [Fact]
    public async Task ARangeStoreEndsEveryRecordBeforeTheNextInsert()
    {
        const int between = 20000;
        const ulong near = Region, far = Region + 12 + between * 4, later = far + 0x100;
        var host = new RecordingCommandStreamHost();
        host.WriteWords(far, [72, 1, 1]);
        var window = new IndirectArgumentWindow(host);
        using var store = new SemaphoreSlim(0);
        var guest = Task.Factory.StartNew(() =>
        {
            for (var round = 0; round < 10 && store.Wait(5000); round++) window.Invalidate(near, far + 12 - near);
        }, TaskCreationOptions.LongRunning);

        for (var round = 0; round < 10; round++)
        {
            window.Clear();
            Assert.Null(window.Fetch(near, 12));
            for (var record = 0; record < between; record++) window.Fetch(near + 12 + (ulong)record * 4, 4);
            Assert.Null(window.Fetch(far, 12));
            Assert.True(window.BeforeShaderWrite(far, 12, (far, 12)));
            Assert.Equal(72u, BitConverter.ToUInt32(window.Fetch(far, 12)!));
            var first = window.WorkerReads[0];
            store.Release();
            Assert.True(SpinWait.SpinUntil(() => first.Invalidated, 5000));
            Assert.Null(window.Fetch(later, 12));
            Assert.Null(window.Fetch(far, 12));
        }

        await guest.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AStoreToTheFirstInvalidatedRecordOrdersTheLastFetch(bool commandProcessorWrite)
    {
        const int between = 20000;
        const ulong near = Region, far = near + 20 + between * 4;
        for (var round = 0; round < 10; round++)
        {
            var runner = new StreamRunner();
            runner.Host.ArgumentWrites = new();
            var window = runner.Interpreter.IndirectArguments!;
            var stream = new WindowWriteStream(window);
            runner.Host.WriteWords(far, [72, 1, 1]);
            window.Fetch(near, 20);
            for (var i = 0; i < between; i++) window.Fetch(near + 20 + (ulong)i * 4, 4);
            window.Fetch(far, 12);
            if (commandProcessorWrite)
                Assert.True(window.BeforeShaderWrite(near, 20, (near, 20)));
            else
                Assert.Equal(KernelWriteRefusal.PendingRange, KernelWritePolicy.Check(stream, near, 4));
            Assert.True(window.BeforeShaderWrite(far, 12, (far, 12)));
            Assert.Equal(72u, BitConverter.ToUInt32(window.Fetch(far, 12)!));

            // Observe the first flag directly so the observation itself does not wait for the range walk.
            var first = window.WorkerReads[0];
            var guest = Task.Factory.StartNew(() => window.Invalidate(near, far + 12 - near), TaskCreationOptions.LongRunning);
            try
            {
                var deadline = Environment.TickCount64 + 5000;
                while (!first.Invalidated && Environment.TickCount64 < deadline) Thread.SpinWait(4);
                Assert.True(first.Invalidated);
                Assert.False(window.HasSaved(near, 20));
                if (commandProcessorWrite)
                    runner.Interpreter.WriteBytes(near, [7, 0, 0, 0]);
                else
                    Assert.Equal(KernelWriteRefusal.None, KernelWritePolicy.TryPost(stream, near, [7]));
                Assert.Null(window.Fetch(far, 12));
            }
            finally
            {
                await guest.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
    }

    [Fact]
    public async Task ARangeStoreCannotMissAReplacementAfterFetchingTheFarOperand()
    {
        const int between = 32_768;
        const ulong near = Region, far = near + 12 + between * 4;
        var host = new RecordingCommandStreamHost();
        host.WriteWords(near, [3, 1, 1]);
        host.WriteWords(far, [72, 1, 1]);
        var window = new IndirectArgumentWindow(host);
        var gate = typeof(IndirectArgumentWindow).GetField("_reads", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(window)!;

        for (var round = 0; round < 10; round++)
        {
            window.Clear();
            window.Fetch(near, 12);
            for (var i = 0; i < between; i++) window.Fetch(near + 12 + (ulong)i * 4, 4);
            window.Fetch(far, 12);
            window.Invalidate(near, far - near);
            Assert.True(window.BeforeShaderWrite(far, 12, (far, 12)));

            // The guest can scan the old view while the owner replaces near. Holding the index lock until
            // after the far fetch fixes the legal order: the guest must eventually mark the new near record.
            using var started = new ManualResetEventSlim();
            Task guest;
            lock (gate)
            {
                guest = Task.Factory.StartNew(() =>
                {
                    started.Set();
                    window.Invalidate(near, far + 12 - near);
                }, TaskCreationOptions.LongRunning);
                Assert.True(started.Wait(5000));
                window.Fetch(near, 12);
                Assert.Equal(72u, BitConverter.ToUInt32(window.Fetch(far, 12)!));
                Assert.True(window.BeforeShaderWrite(far, 12, default));
            }
            await guest.WaitAsync(TimeSpan.FromSeconds(5));
            window.BeforeShaderWrite(near, 12, (near, 12));
            Assert.Null(window.Fetch(near, 12));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AChangedPublicationIsRescannedWhileTheIndexIsHeld(bool initiallyEmpty)
    {
        var window = new IndirectArgumentWindow(new RecordingCommandStreamHost());
        if (!initiallyEmpty) window.Fetch(Region, 12);
        Assert.Equal(initiallyEmpty ? 0 : 1, window.WorkerReads.Length);
        var timeout = TimeSpan.FromSeconds(10);
        const ulong target = Region + 64;
        var gate = typeof(IndirectArgumentWindow).GetField("_reads", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;
        var scan = typeof(IndirectArgumentWindow).GetMethod("OverlapsFromSnapshot", BindingFlags.Instance | BindingFlags.NonPublic)!
            .CreateDelegate<Func<ulong, ulong, long, object, bool>>(window);
        using var captured = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        var reader = Task.Factory.StartNew(() =>
        {
            // Both starting windows publish the exact array. No marks have changed the opening sequence.
            var published = window.WorkerReads;
            captured.Set();
            Assert.True(resume.Wait(timeout));
            return scan(target, 12, 0, published);
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        bool completed;
        try
        {
            Assert.True(captured.Wait(timeout));
            lock (gate)
            {
                window.Fetch(target, 12);
                resume.Set();
                completed = ((IAsyncResult)reader).AsyncWaitHandle.WaitOne(timeout);
            }
        }
        finally
        {
            resume.Set();
        }
        Assert.True(await reader.WaitAsync(timeout));
        Assert.True(completed, "The reader waited for the index lock after a single publication.");
    }

    private sealed class WindowWriteStream(IndirectArgumentWindow window) : IKernelWriteStream
    {
        public bool OnStreamThread => true;
        public bool InCrossQueueOrderWindow => false;
        public bool HasPendingPublication(ulong address, ulong size) => false;
        public bool HasPendingRange(ulong address, ulong size) => window.Overlaps(address, size);
        public bool HasPendingGpuWrite(ulong address, ulong size) => false;
        public bool HasImageBytes(ulong address, ulong size) => false;
        public bool HasSurfaceMetadata(ulong address, ulong size) => false;
        public void PostWrite(ulong address, ReadOnlySpan<byte> data) => window.NoteWrite(address, (uint)data.Length, window.Generation);
    }

    // A deferred-run finalizer that passed the generation check, then waited at the other writers' lock across a clear,
    // finds the newer generation under the lock: it neither erases the newer generation's write nor adds its own.
    [Fact]
    public void AFinalizerHeldAtTheLockCannotEraseANewerWrite()
    {
        const ulong first = Region, second = Region + 0x40;
        var window = new IndirectArgumentWindow(new RecordingCommandStreamHost());
        var gate = typeof(IndirectArgumentWindow).GetField("_otherWrites", BindingFlags.Instance | BindingFlags.NonPublic)
            ?.GetValue(window) ?? throw new MissingFieldException("the other writers' lock");
        var generation = window.Generation;
        using var entered = new ManualResetEventSlim();
        var finalizer = new Thread(() =>
        {
            entered.Set();
            window.NoteWrite(first, 12, generation);
        });
        lock (gate)
        {
            finalizer.Start();
            Assert.True(entered.Wait(5000));
            Assert.True(SpinWait.SpinUntil(() => (finalizer.ThreadState & System.Threading.ThreadState.WaitSleepJoin) != 0, 5000));
            window.Clear();
            window.NoteWrite(second, 12, window.Generation);
        }

        Assert.True(finalizer.Join(5000));
        window.Fetch(second, 12);
        Assert.False(window.Overlaps(second, 12));
        window.Fetch(first, 12);
        Assert.True(window.Overlaps(first, 12));
    }

    [Fact]
    public void DeferredTargetRangesMatchIndividualWritesAcrossPagesAndLayoutChanges()
    {
        var host = new RecordingCommandStreamHost();
        var referenceHost = new RecordingCommandStreamHost();
        var window = new IndirectArgumentWindow(host);
        var reference = new SortedReference(referenceHost);
        ulong[] operands = [Region, Region + 64, Region + 4092, Region + 4096, Region + 8192];
        var targets = new GuestSpan[2];
        var random = new System.Random(8731);
        for (int step = 0; step < 1000; step++)
        {
            var operand = operands[random.Next(operands.Length)];
            AssertSameBytes(reference.Fetch(operand, 16), window.Fetch(operand, 16));
            window.Executing = (operand, 16);
            if ((step & 3) == 0)
            {
                targets[0] = new GuestSpan(operands[random.Next(operands.Length)] + (uint)random.Next(20), 8);
                targets[1] = new GuestSpan(operands[random.Next(operands.Length)] + (uint)random.Next(20), 4);
            }

            var grouped = step % 5 == 0 ? operand : 0;
            var page = grouped & ~(TrackerLayout.PageBytes - 1);
            var accept = grouped == 0 || !targets.Any(target => target.Address < page + TrackerLayout.PageBytes && page < target.End);
            Assert.Equal(accept, window.BeforeTargetWrites(targets, grouped));
            if (accept)
                foreach (var target in targets) reference.BeforeShaderWrite(target.Address, target.Size, window.Executing);
            foreach (var address in operands)
            {
                Assert.Equal(reference.Overlaps(address, 16), window.Overlaps(address, 16));
                Assert.Equal(reference.HasSaved(address, 16), window.HasSaved(address, 16));
            }
            if (random.Next(8) == 0)
            {
                window.Clear();
                reference.Clear();
            }
        }
        Assert.Equal(referenceHost.OperandReads, host.OperandReads);
    }

    private static void AssertSameBytes(byte[]? expected, byte[]? actual)
    {
        Assert.Equal(expected is null, actual is null);
        if (expected is not null) Assert.Equal(expected, actual!);
    }

    private static string Describe(IEnumerable<(ulong Address, int Size, bool Invalidated, byte[]? Bytes)> reads) =>
        string.Join(";", reads.OrderBy(read => read.Address).ThenBy(read => read.Size)
            .Select(read => $"{read.Address:X}/{read.Size}/{read.Invalidated}/{(read.Bytes is null ? "-" : Convert.ToHexString(read.Bytes))}"));

    // The window as it was: a sorted index of records, one allocation per fetch.
    private sealed class SortedReference(ICommandStreamHost host)
    {
        public sealed class Read(ulong address, int size)
        {
            public readonly ulong Address = address;
            public readonly int Size = size;
            public byte[]? Bytes;
            public byte[]? Backing;
            public volatile bool Invalidated;

            public bool Overlaps(ulong start, ulong length) =>
                Address >= start ? Address - start < length : start - Address < (uint)Size;
        }

        private readonly SortedList<(ulong Address, int Size), Read> _reads = new();
        private readonly SpanSet _writes = new();
        private long _generation;
        public long Generation => Volatile.Read(ref _generation);
        private Read[]? _workerReads;
        private int _count;
        public bool HasReads => Volatile.Read(ref _count) != 0;
        public Read[] WorkerReads => _workerReads ??= _reads.Values.ToArray();

        public bool HasSaved(ulong address, int size) =>
            _reads.TryGetValue((address, size), out var read) && read.Bytes is not null && !read.Invalidated;

        public byte[]? Fetch(ulong address, int size)
        {
            var key = (address, size);
            if (_reads.TryGetValue(key, out var read) && !read.Invalidated)
            {
                if (read.Backing is not { } earlier) return read.Bytes;
                Span<byte> current = stackalloc byte[size];
                if (host.TryReadIndirectBacking(address, current) && current.SequenceEqual(earlier)) return read.Bytes;
                read.Invalidated = true;
            }

            if (!new GuestSpan(address, (uint)size).IsValid) return null;
            lock (_writes)
                if (_writes.Overlaps(address, (uint)size)) return null;
            if (host.HasGpuWrittenCommandData(address, (uint)size)) return null;
            lock (_reads)
            {
                _reads[key] = new Read(address, size);
                _workerReads = null;
                Volatile.Write(ref _count, _reads.Count);
            }
            return null;
        }

        public bool Overlaps(ulong address, ulong size)
        {
            for (int i = FirstOverlap(address, size); i < _reads.Count; i++)
            {
                var read = _reads.Values[i];
                if (read.Address >= address && read.Address - address >= size) break;
                if (!read.Invalidated && read.Overlaps(address, size)) return true;
            }
            return false;
        }

        public bool BeforeShaderWrite(ulong address, ulong size, (ulong Address, int Size) writer)
        {
            NoteWrite(address, size, Generation);
            bool overlaps = false;
            Span<byte> backing = stackalloc byte[20];
            for (int i = FirstOverlap(address, size); i < _reads.Count; i++)
            {
                var read = _reads.Values[i];
                if (read.Address >= address && read.Address - address >= size) break;
                if (read.Invalidated || !read.Overlaps(address, size)) continue;
                overlaps = true;
                if (read.Address != writer.Address || read.Size != writer.Size)
                {
                    read.Invalidated = true;
                    continue;
                }
                if (read.Bytes is not null) continue;
                if (host.HasGpuWrittenCommandData(read.Address, (uint)read.Size))
                {
                    read.Invalidated = true;
                    continue;
                }
                var bytes = new byte[read.Size];
                if (!host.TryReadGuestOperand(read.Address, bytes))
                {
                    read.Invalidated = true;
                    continue;
                }
                read.Bytes = bytes;
                if (host.TryReadIndirectBacking(read.Address, backing[..read.Size]) && backing[..read.Size].SequenceEqual(bytes))
                    read.Backing = bytes;
            }
            return overlaps;
        }

        public void Invalidate(ulong address, ulong size)
        {
            if (!HasReads) return;
            lock (_reads)
            {
                for (int i = FirstOverlap(address, size); i < _reads.Count; i++)
                {
                    var read = _reads.Values[i];
                    if (read.Address >= address && read.Address - address >= size) break;
                    if (read.Overlaps(address, size)) read.Invalidated = true;
                }
            }
        }

        private int FirstOverlap(ulong address, ulong size)
        {
            int high = _reads.Count;
            if (size == 0 || high == 0) return high;
            var first = address - Math.Min(address, 19);
            if (_reads.Keys[^1].Address < first ||
                (_reads.Keys[0].Address >= address && _reads.Keys[0].Address - address >= size)) return high;
            int low = 0;
            while (low < high)
            {
                int mid = low + (high - low) / 2;
                if (_reads.Keys[mid].Address < first) low = mid + 1;
                else high = mid;
            }
            return low;
        }

        public void NoteWrite(ulong address, ulong size, long generation)
        {
            if (size == 0 || !new GuestSpan(address, size).IsValid) return;
            lock (_writes)
                if (generation == _generation && !_writes.Contains(address, size)) _writes.Add(address, size);
        }

        public void Clear()
        {
            lock (_writes)
            {
                _writes.Clear();
                _generation++;
            }
            if (!HasReads) return;
            lock (_reads)
            {
                _reads.Clear();
                _workerReads = null;
                Volatile.Write(ref _count, 0);
            }
        }
    }
}
