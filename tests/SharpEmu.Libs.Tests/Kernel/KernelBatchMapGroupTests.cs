// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Kernel;
using SharpEmu.Libs.Tests.Memory.GuestMemory;
using Xunit;

namespace SharpEmu.Libs.Tests.Kernel;

// With little free host memory each native view map or unmap waits on paging for a millisecond or more (Yotei camera
// cuts: ~40k such calls, 88 s per run). A streaming batch maps runs of pages that continue each other in guest and direct
// memory; such a run must cost one host view, and unmapping it one native call, while every page keeps the bytes and the
// mapping semantics it would have if each entry were mapped alone.
[Collection(KernelMemoryCompatStateCollection.Name)]
public sealed class KernelBatchMapGroupTests
{
    private const ulong Page = 0x10000;
    private const int Pages = 64;
    private const ulong Pool = Pages * Page;
    private const int MapDirect = 0;
    private const int Unmap = 1;

    [Fact]
    public void ContinuousRunMapsAsOneHostViewAndUnmapsInOneCall()
    {
        using var test = new BackedKernelMemory();
        var address = Prepare(test);
        var maps = 0;
        var unmaps = 0;
        test.Host.AfterMapView = () => maps++;
        test.Host.AfterUnmapView = (_, _) => unmaps++;
        try
        {
            // Pages 8..23 take source pages 0..15 (one run), page 30 takes source page 40 (alone).
            var entries = Enumerable.Range(0, 16).Select(index => (MapDirect, 8 + index, index)).Append((MapDirect, 30, 40)).ToArray();
            Assert.Equal((0, entries.Length), Batch(test, address, entries));
            Assert.Equal(2, maps);
            ExpectPages(test, address, page => page is >= 8 and < 24 ? 0xB000UL + (ulong)(page - 8) : page == 30 ? 0xB000UL + 40 : null);

            // Each entry is still its own mapping.
            Assert.Equal((address + 9 * Page, address + 10 * Page), test.Query(address + 9 * Page + 0x100));

            maps = 0;
            Assert.Equal(0, test.Unmap(address + 8 * Page, 16 * Page));
            Assert.Equal(1, unmaps);
            Assert.Equal(0, maps);
            ExpectPages(test, address, page => page == 30 ? 0xB000UL + 40 : null);
        }
        finally
        {
            test.Host.AfterMapView = null;
            test.Host.AfterUnmapView = null;
        }
    }

    // Parts of a run's view behave as separate mappings: one entry is unmapped and mapped again to other memory, a write
    // through one alias of direct memory shows through another mapping of the same direct memory, and the rest of the
    // run keeps its bytes.
    [Fact]
    public void PartsOfARunKeepPerEntrySemanticsAndAliasing()
    {
        using var test = new BackedKernelMemory();
        var address = Prepare(test);
        var entries = Enumerable.Range(0, 8).Select(index => (MapDirect, 8 + index, index)).ToArray();
        Assert.Equal((0, entries.Length), Batch(test, address, entries));

        Assert.Equal(0, test.Unmap(address + 11 * Page, Page));
        Assert.False(test.Context.TryReadUInt64(address + 11 * Page + 8, out _));
        Assert.Equal(address + 11 * Page, test.Map(Pool + 50 * Page, Page, address + 11 * Page));
        ExpectPages(test, address, page => page is >= 8 and < 16 ? 0xB000UL + (page == 11 ? 50UL : (ulong)(page - 8)) : null);

        // Source page 2 is mapped by the run at page 10; map it again at page 40 and write through each alias.
        Assert.Equal(address + 40 * Page, test.Map(Pool + 2 * Page, Page, address + 40 * Page));
        Assert.True(test.Context.TryWriteUInt64(address + 40 * Page + 16, 0x1234));
        Assert.True(test.Context.TryReadUInt64(address + 10 * Page + 16, out var seen));
        Assert.Equal(0x1234UL, seen);
        Assert.True(test.Context.TryWriteUInt64(address + 12 * Page + 16, 0x5678));
        Assert.True(test.Context.TryReadUInt64(address + 12 * Page + 16, out seen));
        Assert.Equal(0x5678UL, seen);

        // Unmapping across the cut view and the remapped page removes all of them.
        Assert.Equal(0, test.Unmap(address + 8 * Page, 8 * Page));
        ExpectPages(test, address, page => page == 40 ? 0xB000UL + 2 : null);
    }

    // A batch that unmaps part of a run and maps it again in later entries sees each entry in order: the run does not
    // swallow entries past an unmap.
    [Fact]
    public void MixedBatchKeepsEntryOrder()
    {
        using var test = new BackedKernelMemory();
        var address = Prepare(test);
        var entries = Enumerable.Range(0, 4).Select(index => (MapDirect, 8 + index, index))
            .Append((Unmap, 9, 0)).Append((MapDirect, 9, 20)).Append((MapDirect, 10, 21))
            .Append((MapDirect, 12, 5)).Append((MapDirect, 13, 6)).ToArray();
        Assert.Equal((0, entries.Length), Batch(test, address, entries));
        ExpectPages(test, address, page => page switch
        {
            8 => 0xB000UL,
            9 => 0xB000UL + 20,
            10 => 0xB000UL + 21,
            11 => 0xB000UL + 3,
            12 => 0xB000UL + 5,
            13 => 0xB000UL + 6,
            _ => null,
        });
    }

    // An entry past the end of direct memory fails at its own index, with the entries before it mapped.
    [Fact]
    public void RunWithAnEntryPastDirectMemoryFailsAtThatEntry()
    {
        using var test = new BackedKernelMemory();
        var address = Prepare(test);
        // Direct memory ends at 4 Pool; sources 2 Pool + 62..67 pages run past it at the third entry.
        var entries = Enumerable.Range(0, 6).Select(index => (MapDirect, 8 + index, Pages * 2 + 62 + index)).ToArray();
        var result = Batch(test, address, entries, sourceBase: Pool);
        Assert.Equal((unchecked((int)0x8002000C), 2), result);
        Assert.True(test.Context.TryReadUInt64(address + 9 * Page + 8, out _));
        Assert.False(test.Context.TryReadUInt64(address + 10 * Page + 8, out _));
    }

    // When the run's host view cannot be mapped, the entries map one by one as before.
    [Fact]
    public void RunFallsBackToEntriesWhenItsViewFails()
    {
        using var test = new BackedKernelMemory();
        var address = Prepare(test);
        test.Host.FailNext(FailingHostViews.Op.MapView);
        var entries = Enumerable.Range(0, 8).Select(index => (MapDirect, 8 + index, index)).ToArray();
        Assert.Equal((0, entries.Length), Batch(test, address, entries));
        ExpectPages(test, address, page => page is >= 8 and < 16 ? 0xB000UL + (ulong)(page - 8) : null);
        Assert.Equal(0, test.Unmap(address + 8 * Page, 8 * Page));
        ExpectPages(test, address, _ => null);
    }

    // Runs mapped on a GPU worker while a guest thread reads one run and unmaps and maps single entries of another:
    // reads see the right bytes, and nothing deadlocks on the mapping locks.
    [Fact]
    public void RunsOnTheGpuWorkerBesideGuestUnmapsOfSingleEntries()
    {
        using var test = new BackedKernelMemory();
        var address = Prepare(test);
        using var memory = new GuestGpuMemory(test.Memory);
        GuestGpuMemoryHook.Attach(memory);
        using var relay = new KernelBatchMapCarveTests.WorkerRelay();
        try
        {
            // Pages 0..7 hold a run of sources 0..7 that the guest thread reads throughout.
            Assert.Equal((0, 8), Batch(test, address, Enumerable.Range(0, 8).Select(index => (MapDirect, index, index)).ToArray()));
            memory.AttachGpuQueue(relay, null);
            using var stop = new CancellationTokenSource();
            var failures = 0;
            var guest = Task.Run(() =>
            {
                var context = new CpuContext(test.Memory, Generation.Gen5);
                var output = test.Output + 0x3000;
                var round = 0;
                while (!stop.IsCancellationRequested)
                {
                    for (var page = 0; page < 8; page++)
                        if (!context.TryReadUInt64(address + (ulong)page * Page + 8, out var value) || value != 0xB000UL + (ulong)page)
                            Interlocked.Increment(ref failures);
                    // Single entries of the far run 48..55 go and come back.
                    var target = address + (ulong)(48 + round++ % 8) * Page;
                    context[CpuRegister.Rdi] = target;
                    context[CpuRegister.Rsi] = Page;
                    if (KernelMemoryCompatExports.KernelMunmap(context) == 0)
                    {
                        Assert.True(context.TryWriteUInt64(output, target));
                        context[CpuRegister.Rdi] = output;
                        context[CpuRegister.Rsi] = Page;
                        context[CpuRegister.Rdx] = 0x33;
                        context[CpuRegister.Rcx] = 0x10;
                        context[CpuRegister.R8] = Pool + 30 * Page;
                        context[CpuRegister.R9] = 0;
                        if (KernelMemoryCompatExports.KernelMapDirectMemory(context) != 0)
                            Interlocked.Increment(ref failures);
                    }
                }
            });

            for (var round = 0; round < 8; round++)
            {
                var entries = Enumerable.Range(0, 8).Select(index => (MapDirect, 48 + index, 8 + round + index)).ToArray();
                var batch = Task.Run(() => Batch(test, address, entries));
                Assert.True(batch.Wait(TimeSpan.FromSeconds(30)), "the batch did not finish");
                Assert.Equal(0, batch.Result.Result);
            }

            stop.Cancel();
            Assert.True(guest.Wait(TimeSpan.FromSeconds(30)), "the guest thread did not finish");
            Assert.Equal(0, failures);
        }
        finally
        {
            memory.AttachGpuQueue(null, null);
            GuestGpuMemoryHook.Attach(null);
        }
    }

    // Direct memory: [0, Pool) spare, [Pool, 2 Pool) source pages marked 0xB000 + page, [2 Pool, 4 Pool) spare.
    // Returns an empty guest range of Pool bytes.
    private static ulong Prepare(BackedKernelMemory test)
    {
        var address = SharpEmu.Libs.Tests.Memory.HostViews.HostViewTestSupport.ProbeGuestAddress(test.Host, Pool * 2);
        test.Allocate(0, Pool * 4);
        var source = address + Pool;
        Assert.Equal(source, test.Map(Pool, Pool, source));
        for (var page = 0; page < Pages; page++)
            Assert.True(test.Context.TryWriteUInt64(source + (ulong)page * Page + 8, 0xB000UL + (ulong)page));
        Assert.Equal(0, test.Unmap(source, Pool));
        return address;
    }

    private static void ExpectPages(BackedKernelMemory test, ulong address, Func<int, ulong?> expected)
    {
        for (var page = 0; page < Pages; page++)
        {
            var value = expected(page);
            var read = test.Context.TryReadUInt64(address + (ulong)page * Page + 8, out var actual);
            Assert.True(read == value.HasValue, $"page {page} readable={read}");
            if (value is { } bytes)
                Assert.True(bytes == actual, $"page {page}: 0x{actual:X} != 0x{bytes:X}");
        }
    }

    private static (int Result, int Processed) Batch(BackedKernelMemory test, ulong address,
        (int Op, int Page, int Source)[] entries, ulong sourceBase = Pool)
    {
        var context = new CpuContext(test.Memory, Generation.Gen5);
        var table = test.Output + 0x400;
        for (var index = 0; index < entries.Length; index++)
        {
            var entry = table + (ulong)index * 32;
            Assert.True(context.TryWriteUInt64(entry, address + (ulong)entries[index].Page * Page));
            Assert.True(context.TryWriteUInt64(entry + 8, entries[index].Op == MapDirect ? sourceBase + (ulong)entries[index].Source * Page : 0));
            Assert.True(context.TryWriteUInt64(entry + 16, Page));
            Assert.True(context.TryWriteUInt64(entry + 24, 0x33 | ((ulong)(uint)entries[index].Op << 32)));
        }

        context[CpuRegister.Rdi] = table;
        context[CpuRegister.Rsi] = (ulong)entries.Length;
        context[CpuRegister.Rdx] = test.Output + 0x3F0;
        var result = KernelMemoryCompatExports.KernelBatchMap(context);
        Assert.True(context.TryReadUInt32(test.Output + 0x3F0, out var processed));
        return (result, (int)processed);
    }
}
