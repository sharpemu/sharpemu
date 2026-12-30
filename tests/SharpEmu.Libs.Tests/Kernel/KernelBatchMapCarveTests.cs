// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections.Concurrent;
using SharpEmu.HLE;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Kernel;
using Xunit;

namespace SharpEmu.Libs.Tests.Kernel;

// A batch that maps pages one by one over a large direct mapping (a streaming pool) must not unmap and map again the rest
// of that mapping for every entry: a host view is only unmapped whole, so that cost grows with the mapping per entry.
[Collection(KernelMemoryCompatStateCollection.Name)]
public sealed class KernelBatchMapCarveTests
{
    private const ulong Page = 0x10000;
    private const int Pages = 64;
    private const ulong Pool = Pages * Page;

    [Fact]
    public void BatchOverALargeMappingCutsEachRunOutOnce()
    {
        using var test = new BackedKernelMemory();
        var (address, _) = Prepare(test);
        using var memory = new GuestGpuMemory(test.Memory);
        GuestGpuMemoryHook.Attach(memory);
        ulong unmapped = 0;
        try
        {
            Assert.Equal(address, test.Map(0, Pool, address));
            WriteMarkers(test, address, 0);
            Assert.True(memory.Covers(address, Pool));
            memory.AttachGpuQueue(new InlineRelay(), null);
            test.Host.AfterUnmapView = (_, size) => unmapped += size;
            // Pages 16..47 take source pages 31..0, and page 60 takes source page 40: two runs.
            var entries = Enumerable.Range(0, 32).Select(index => (16 + index, 31 - index)).Append((60, 40)).ToArray();
            Assert.Equal((0, entries.Length), Batch(test, address, Shuffle(entries)));
            test.Host.AfterUnmapView = null;

            for (var page = 0; page < Pages; page++)
            {
                var expected = page is >= 16 and < 48 ? 0xB000UL + (ulong)(47 - page) : page == 60 ? 0xB000UL + 40 : 0xA000UL + (ulong)page;
                Assert.True(test.Context.TryReadUInt64(address + (ulong)page * Page + 8, out var value), $"page {page}");
                Assert.Equal(expected, value);
            }

            Assert.True(memory.Covers(address, Pool));
            // Each run unmaps the pool's view once (and the rest of it once for the second run), never once per entry.
            Assert.True(unmapped <= 2 * Pool, $"unmapped 0x{unmapped:X} bytes for a 0x{Pool:X} pool");
        }
        finally
        {
            test.Host.AfterUnmapView = null;
            memory.AttachGpuQueue(null, null);
            GuestGpuMemoryHook.Attach(null);
        }
    }

    // A batch that will fail at an entry leaves the mappings after it as they were: nothing is cut out up front.
    [Fact]
    public void FailingBatchKeepsTheMappingsAfterTheFailedEntry()
    {
        using var test = new BackedKernelMemory();
        var (address, _) = Prepare(test);
        Assert.Equal(address, test.Map(0, Pool, address));
        WriteMarkers(test, address, 0);
        var entries = Enumerable.Range(0, 8).Select(index => (16 + index, index)).ToArray();
        // The sixth entry names direct memory past every allocation.
        var result = Batch(test, address, entries, failAt: 5);
        Assert.Equal((unchecked((int)0x8002000C), 5), result);
        for (var page = 0; page < Pages; page++)
        {
            var expected = page is >= 16 and < 21 ? 0xB000UL + (ulong)(page - 16) : 0xA000UL + (ulong)page;
            Assert.True(test.Context.TryReadUInt64(address + (ulong)page * Page + 8, out var value), $"page {page}");
            Assert.Equal(expected, value);
        }
    }

    // A host map that fails partway through a run that was cut out up front puts back what the batch did not reach: the
    // pages after the failed entry keep their bytes and their GPU coverage.
    [Fact]
    public void HostMapFailureKeepsTheMappingsTheBatchDidNotReach()
    {
        using var test = new BackedKernelMemory();
        var (address, _) = Prepare(test);
        using var memory = new GuestGpuMemory(test.Memory);
        GuestGpuMemoryHook.Attach(memory);
        try
        {
            Assert.Equal(address, test.Map(0, Pool, address));
            WriteMarkers(test, address, 0);
            memory.AttachGpuQueue(new InlineRelay(), null);
            // Pages 16..23 take source pages 7..0 (no two continue each other in direct memory); the host fails page 21.
            var failed = false;
            test.Host.FailMapViewWhen = (at, _, size) => !failed && at == address + 21 * Page && size == Page && (failed = true);
            var entries = Enumerable.Range(0, 8).Select(index => (16 + index, 7 - index)).ToArray();
            Assert.Equal((unchecked((int)0x8002000C), 5), Batch(test, address, entries));
            Assert.True(failed);
            for (var page = 0; page < Pages; page++)
            {
                var expected = page is >= 16 and < 21 ? 0xB000UL + (ulong)(23 - page) : 0xA000UL + (ulong)page;
                Assert.True(test.Context.TryReadUInt64(address + (ulong)page * Page + 8, out var value), $"page {page}");
                Assert.Equal(expected, value);
            }

            Assert.True(memory.Covers(address, Pool));
        }
        finally
        {
            test.Host.FailMapViewWhen = null;
            memory.AttachGpuQueue(null, null);
            GuestGpuMemoryHook.Attach(null);
        }
    }

    // The batch runs on the GPU worker while guest threads read the rest of the pool and map elsewhere: every read sees
    // the pool's bytes, and nothing deadlocks on the mapping locks.
    [Fact]
    public void BatchOnTheGpuWorkerRunsBesideGuestReadsAndMaps()
    {
        using var test = new BackedKernelMemory();
        var (address, _) = Prepare(test);
        var other = SharpEmu.Libs.Tests.Memory.HostViews.HostViewTestSupport.ProbeGuestAddress(test.Host, 0x2000000);
        using var memory = new GuestGpuMemory(test.Memory);
        GuestGpuMemoryHook.Attach(memory);
        using var relay = new WorkerRelay();
        try
        {
            Assert.Equal(address, test.Map(0, Pool, address));
            WriteMarkers(test, address, 0);
            memory.AttachGpuQueue(relay, null);
            using var stop = new CancellationTokenSource();
            var readFailures = 0;
            var reader = TestThread.Run(() =>
            {
                var context = new CpuContext(test.Memory, Generation.Gen5);
                while (!stop.IsCancellationRequested)
                    foreach (var page in new[] { 2, 8, 50, 63 })
                        if (!context.TryReadUInt64(address + (ulong)page * Page + 8, out var value) || value != 0xA000UL + (ulong)page)
                            Interlocked.Increment(ref readFailures);
            });
            var mapper = TestThread.Run(() =>
            {
                var mapping = new GuestMapper(test);
                for (var round = 0; round < 20 && !stop.IsCancellationRequested; round++)
                {
                    Assert.Equal(other, mapping.Map(Pool * 3, Page, other));
                    Assert.Equal(0, mapping.Unmap(other, Page));
                }
            });

            for (var round = 0; round < 4; round++)
            {
                var entries = Enumerable.Range(0, 16).Select(index => (16 + index, (index + round) % 32)).ToArray();
                var batch = TestThread.Run(() => Batch(test, address, entries));
                Assert.True(batch.Join(TimeSpan.FromSeconds(30)), "the batch did not finish");
                Assert.Equal((0, entries.Length), batch.Result);
            }

            Assert.True(mapper.Join(TimeSpan.FromSeconds(30)), "the guest mapper did not finish");
            stop.Cancel();
            Assert.True(reader.Join(TimeSpan.FromSeconds(30)));
            Assert.Equal(0, readFailures);
        }
        finally
        {
            memory.AttachGpuQueue(null, null);
            GuestGpuMemoryHook.Attach(null);
        }
    }

    // Direct memory: [0, Pool) the pool, [Pool, 2 Pool) source pages marked 0xB000 + page, both mapped once to write.
    private static (ulong Address, ulong Source) Prepare(BackedKernelMemory test)
    {
        var address = SharpEmu.Libs.Tests.Memory.HostViews.HostViewTestSupport.ProbeGuestAddress(test.Host, Pool * 2);
        test.Allocate(0, Pool * 4);
        var source = address + Pool;
        Assert.Equal(source, test.Map(Pool, Pool, source));
        WriteMarkers(test, source, 0xB000UL - 0xA000UL);
        Assert.Equal(0, test.Unmap(source, Pool));
        return (address, source);
    }

    private static void WriteMarkers(BackedKernelMemory test, ulong address, ulong bias)
    {
        for (var page = 0; page < Pages; page++)
            Assert.True(test.Context.TryWriteUInt64(address + (ulong)page * Page + 8, 0xA000UL + bias + (ulong)page));
    }

    private static (int Page, int Source)[] Shuffle((int Page, int Source)[] entries) =>
        entries.Select((entry, index) => (entry, key: index * 7 % entries.Length)).OrderBy(pair => pair.key).Select(pair => pair.entry).ToArray();

    private static (int Result, int Processed) Batch(BackedKernelMemory test, ulong address, (int Page, int Source)[] entries, int failAt = -1)
    {
        var context = new CpuContext(test.Memory, Generation.Gen5);
        var table = test.Output + 0x400;
        for (var index = 0; index < entries.Length; index++)
        {
            var entry = table + (ulong)index * 32;
            Assert.True(context.TryWriteUInt64(entry, address + (ulong)entries[index].Page * Page));
            Assert.True(context.TryWriteUInt64(entry + 8, index == failAt ? Pool * 64 : Pool + (ulong)entries[index].Source * Page));
            Assert.True(context.TryWriteUInt64(entry + 16, Page));
            Assert.True(context.TryWriteUInt64(entry + 24, 0x33));
        }

        context[CpuRegister.Rdi] = table;
        context[CpuRegister.Rsi] = (ulong)entries.Length;
        context[CpuRegister.Rdx] = test.Output + 0x3F0;
        var result = KernelMemoryCompatExports.KernelBatchMap(context);
        Assert.True(context.TryReadUInt32(test.Output + 0x3F0, out var processed));
        return (result, (int)processed);
    }

    // Maps on its own guest context and output slot, beside the batch's.
    private sealed class GuestMapper(BackedKernelMemory test)
    {
        private readonly CpuContext _context = new(test.Memory, Generation.Gen5);
        private readonly ulong _output = test.Output + 0x3000;

        public ulong Map(ulong offset, ulong size, ulong address)
        {
            Assert.True(_context.TryWriteUInt64(_output, address));
            _context[CpuRegister.Rdi] = _output;
            _context[CpuRegister.Rsi] = size;
            _context[CpuRegister.Rdx] = 0x33;
            _context[CpuRegister.Rcx] = 0x10;
            _context[CpuRegister.R8] = offset;
            _context[CpuRegister.R9] = 0;
            Assert.Equal(0, KernelMemoryCompatExports.KernelMapDirectMemory(_context));
            Assert.True(_context.TryReadUInt64(_output, out var mapped));
            return mapped;
        }

        public int Unmap(ulong address, ulong size)
        {
            _context[CpuRegister.Rdi] = address;
            _context[CpuRegister.Rsi] = size;
            return KernelMemoryCompatExports.KernelMunmap(_context);
        }
    }

    private sealed class InlineRelay : IGpuQueueRelay
    {
        public bool IsGpuQueueThread { get; private set; }
        public void Post(Action work) => RunOnGpuQueue(work);
        public void RunOnGpuQueue(Action work) => _ = TryRunOnGpuQueue(work);

        public bool TryRunOnGpuQueue(Action work)
        {
            if (IsGpuQueueThread)
            {
                work();
                return true;
            }

            IsGpuQueueThread = true;
            try { work(); }
            finally { IsGpuQueueThread = false; }
            return true;
        }
    }

    // A GPU worker thread: posted work runs there in order, as the render thread runs relayed commands.
    internal sealed class WorkerRelay : IGpuQueueRelay, IDisposable
    {
        private readonly BlockingCollection<Action> _work = new();
        private readonly Thread _thread;
        private int _workerId;

        public WorkerRelay()
        {
            _thread = new Thread(() =>
            {
                _workerId = Environment.CurrentManagedThreadId;
                foreach (var work in _work.GetConsumingEnumerable())
                    work();
            }) { IsBackground = true };
            _thread.Start();
        }

        public bool IsGpuQueueThread => Environment.CurrentManagedThreadId == Volatile.Read(ref _workerId);
        public void Post(Action work) => _work.Add(work);
        public void RunOnGpuQueue(Action work) => _ = TryRunOnGpuQueue(work);

        public bool TryRunOnGpuQueue(Action work)
        {
            if (IsGpuQueueThread)
            {
                work();
                return true;
            }

            using var done = new ManualResetEventSlim();
            Exception? failure = null;
            _work.Add(() =>
            {
                try { work(); }
                catch (Exception exception) { failure = exception; }
                finally { done.Set(); }
            });
            done.Wait();
            if (failure is not null) throw failure;
            return true;
        }

        public void Dispose()
        {
            _work.CompleteAdding();
            _thread.Join(TimeSpan.FromSeconds(10));
        }
    }
}
