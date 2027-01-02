// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Core.Memory;
using SharpEmu.HLE;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.HLE.Host;
using SharpEmu.Libs.Kernel;
using SharpEmu.Libs.Tests.Gpu.Buffers;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Vulkan;
using SharpEmu.Libs.Gpu.Images;
using Silk.NET.Vulkan;
using SharpEmu.Libs.Tests.Memory.GuestMemory;
using Xunit;

namespace SharpEmu.Libs.Tests.Kernel;

[Collection(KernelMemoryCompatStateCollection.Name)]
public sealed class KernelBackedMemoryTests
{
    [Theory]
    [InlineData(2UL, false)]
    [InlineData(298UL, false)]
    [InlineData(298UL, true)]
    public void ConfiguredFlexibleMemoryLimitsTheAllocatorAndBothSizeQueries(ulong flexibleMiB, bool pro)
    {
        using var test = new BackedKernelMemory(GuestMemoryLayout.BackingBytes);
        var size = flexibleMiB << 20;
        var budget = TitleMemoryBudget.ForPs5(size, pro: pro);
        if (pro)
            Assert.Equal(TitleMemoryBudget.ForPs5(size).DirectBytes + (1216UL << 20), budget.DirectBytes);
        KernelMemoryCompatExports.ConfigureTitleMemory(test.Memory, budget);
        var ctx = test.Context;

        ulong Query(Func<CpuContext, int> export)
        {
            ctx[CpuRegister.Rdi] = test.Output;
            Assert.Equal(0, export(ctx));
            Assert.True(ctx.TryReadUInt64(test.Output, out var value));
            return value;
        }

        _ = KernelMemoryCompatExports.KernelGetDirectMemorySize(ctx);
        Assert.Equal(budget.DirectBytes, ctx[CpuRegister.Rax]);
        Assert.Equal(size, Query(KernelMemoryCompatExports.KernelConfiguredFlexibleMemorySize));
        Assert.Equal(size, Query(KernelMemoryCompatExports.KernelAvailableFlexibleMemorySize));
        test.Allocate(budget.DirectBytes - 0x4000, 0x4000);
        var address = test.Flexible(0x4000);
        Assert.Equal(size - 0x4000, Query(KernelMemoryCompatExports.KernelAvailableFlexibleMemorySize));
        Assert.True(ctx.TryWriteUInt64(test.Output, 0));
        ctx[CpuRegister.Rdi] = test.Output;
        ctx[CpuRegister.Rsi] = size;
        ctx[CpuRegister.Rdx] = 0x33;
        ctx[CpuRegister.Rcx] = 0;
        Assert.Equal(unchecked((int)0x8002000C), KernelMemoryCompatExports.KernelMapFlexibleMemory(ctx));
        Assert.Equal(0, test.Unmap(address, 0x4000));
        Assert.Equal(size, Query(KernelMemoryCompatExports.KernelAvailableFlexibleMemorySize));
    }

    [Fact]
    public void WiredImagesReduceOnlyTheAvailableFlexibleMemory()
    {
        const ulong MiB = 1UL << 20;
        using var test = new BackedKernelMemory(GuestMemoryLayout.BackingBytes);
        KernelMemoryCompatExports.ConfigureTitleMemory(test.Memory, new TitleMemoryBudget(4978 * MiB, 206 * MiB, 70 * MiB));
        var ctx = test.Context;

        ulong Query(Func<CpuContext, int> export)
        {
            ctx[CpuRegister.Rdi] = test.Output;
            Assert.Equal(0, export(ctx));
            Assert.True(ctx.TryReadUInt64(test.Output, out var value));
            return value;
        }

        Assert.Equal(206 * MiB, Query(KernelMemoryCompatExports.KernelConfiguredFlexibleMemorySize));
        Assert.Equal(136 * MiB, Query(KernelMemoryCompatExports.KernelAvailableFlexibleMemorySize));
        Assert.True(KernelMemoryCompatExports.TryWireFlexibleImage(4 * MiB));
        Assert.False(KernelMemoryCompatExports.TryWireFlexibleImage(133 * MiB));
        Assert.Equal(132 * MiB, Query(KernelMemoryCompatExports.KernelAvailableFlexibleMemorySize));
        Assert.True(ctx.TryWriteUInt64(test.Output, 0));
        ctx[CpuRegister.Rdi] = test.Output;
        ctx[CpuRegister.Rsi] = 133 * MiB;
        ctx[CpuRegister.Rdx] = 0x33;
        ctx[CpuRegister.Rcx] = 0;
        Assert.Equal(unchecked((int)0x8002000C), KernelMemoryCompatExports.KernelMapFlexibleMemory(ctx));
    }

    [Fact]
    public void HostDirectReserveStaysOutsideTheGuestDirectMemory()
    {
        const ulong MiB = 1UL << 20;
        const ulong Guest = 64 * MiB;
        using var test = new BackedKernelMemory(GuestMemoryLayout.BackingBytes);
        KernelMemoryCompatExports.ConfigureTitleMemory(test.Memory, new TitleMemoryBudget(Guest, 206 * MiB, 0, 32 * MiB));
        var ctx = test.Context;

        ulong AvailableDirect()
        {
            ctx[CpuRegister.Rdi] = test.Output;
            ctx[CpuRegister.Rsi] = ctx[CpuRegister.Rdx] = ctx[CpuRegister.Rcx] = ctx[CpuRegister.R8] = 0;
            Assert.Equal(0, KernelMemoryCompatExports.KernelAvailableDirectMemorySize(ctx));
            Assert.True(ctx.TryReadUInt64(test.Output, out var value));
            return value;
        }

        _ = KernelMemoryCompatExports.KernelGetDirectMemorySize(ctx);
        Assert.Equal(Guest, ctx[CpuRegister.Rax]);
        Assert.Equal(Guest, AvailableDirect());
        Assert.True(KernelMemoryCompatExports.TryAllocateHostDirectMemory(16 * MiB, 0x10000, out var host));
        Assert.True(host >= Guest);
        Assert.Equal(Guest, AvailableDirect());

        test.Allocate(0, Guest);
        Assert.Equal(0UL, AvailableDirect());
        Assert.True(ctx.TryWriteUInt64(test.Output, 0));
        ctx[CpuRegister.Rdi] = 0x4000;
        ctx[CpuRegister.Rsi] = 0;
        ctx[CpuRegister.Rdx] = 0;
        ctx[CpuRegister.Rcx] = test.Output;
        Assert.Equal((int)OrbisGen2Result.ORBIS_GEN2_ERROR_TRY_AGAIN, KernelMemoryCompatExports.KernelAllocateMainDirectMemory(ctx));

        ctx[CpuRegister.Rdi] = 0;
        ctx[CpuRegister.Rsi] = 1;
        ctx[CpuRegister.Rdx] = test.Output;
        ctx[CpuRegister.Rcx] = 24;
        Assert.Equal(0, KernelMemoryCompatExports.KernelDirectMemoryQuery(ctx));
        Assert.True(ctx.TryReadUInt64(test.Output + 8, out var end));
        Assert.Equal(Guest, end);
        ctx[CpuRegister.Rdi] = host;
        Assert.NotEqual(0, KernelMemoryCompatExports.KernelDirectMemoryQuery(ctx));

        KernelMemoryCompatExports.ReleaseHostDirectMemory(host, 16 * MiB);
        Assert.True(KernelMemoryCompatExports.TryAllocateHostDirectMemory(32 * MiB, 0x10000, out _));
        Assert.False(KernelMemoryCompatExports.TryAllocateHostDirectMemory(0x4000, 0x4000, out _));
    }

    [Fact]
    public void ImagesLargerThanTheFlexibleBudgetAreRejected()
    {
        const ulong MiB = 1UL << 20;
        using var test = new BackedKernelMemory(GuestMemoryLayout.BackingBytes);
        Assert.Throws<InvalidOperationException>(() =>
            KernelMemoryCompatExports.ConfigureTitleMemory(test.Memory, new TitleMemoryBudget(4978 * MiB, 206 * MiB, 207 * MiB)));
    }

    [Fact]
    public void ProTitlePageTablesAreCheckedAgainstTheProBudget()
    {
        const ulong MiB = 1UL << 20;
        Assert.Equal(TitleMemoryBudget.ForPs5(), TitleMemoryBudget.ForPs5(448 * MiB, ammTableMiB: 12352));
        var budget = TitleMemoryBudget.ForPs5(448 * MiB, ammTableMiB: 12352, pro: true);
        Assert.Equal(1216 * MiB, budget.DirectBytes);
        Assert.Equal(448 * MiB, budget.FlexibleBytes);
    }

    [Fact]
    public void BatchRemapCanExtendAnUnmappedReservationWithoutOverwritingMappings()
    {
        using var test = new BackedKernelMemory();
        var address = SharpEmu.Libs.Tests.Memory.HostViews.HostViewTestSupport.ProbeGuestAddress(test.Host, 0x420000);
        test.Allocate(0, 0x410000);
        test.Map(0, 0x200000, address);
        test.Map(0x200000, 0x10000, address + 0x200000);
        Assert.Equal(0, test.Unmap(address, 0x210000));

        var entriesAddress = test.Output + 0x200;
        for (var index = 0; index < 3; index++)
        {
            var entryAddress = entriesAddress + (ulong)index * 32;
            var offset = (ulong)index * 0x200000;
            Assert.True(test.Context.TryWriteUInt64(entryAddress, address + offset));
            Assert.True(test.Context.TryWriteUInt64(entryAddress + 8, offset));
            Assert.True(test.Context.TryWriteUInt64(entryAddress + 16, index == 2 ? 0x10000UL : 0x200000UL));
            Assert.True(test.Context.TryWriteUInt64(entryAddress + 24, 0xF2));
        }
        test.Context[CpuRegister.Rdi] = entriesAddress;
        test.Context[CpuRegister.Rsi] = 3;
        test.Context[CpuRegister.Rdx] = test.Output + 0x300;
        test.Context[CpuRegister.Rcx] = 0x90;
        Assert.Equal(0, KernelMemoryCompatExports.KernelBatchMap2(test.Context));
        Assert.True(test.Context.TryReadUInt32(test.Output + 0x300, out var processed));
        Assert.Equal(3u, processed);
        Assert.True(test.Memory.IsBackedRange(address, 0x410000));
        Assert.True(test.Context.TryWriteUInt64(address, 0x123456789ABCDEF0));

        Assert.Equal(unchecked((int)0x8002000C), KernelMemoryCompatExports.KernelBatchMap2(test.Context));
        Assert.True(test.Context.TryReadUInt32(test.Output + 0x300, out processed));
        Assert.Equal(0u, processed);
        Assert.True(test.Context.TryReadUInt64(address, out var value));
        Assert.Equal(0x123456789ABCDEF0UL, value);
    }

    [NativePageProtectionTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReservationLetsPendingGpuReadsFinishBeforeTakingMappingLocks(bool replaceMapping)
    {
        using var test = new BackedKernelMemory();
        // A free PRT-area address: a fixed one can already be taken by the runtime's own reservations.
        var address = SharpEmu.Libs.Tests.Memory.HostViews.HostViewTestSupport.ProbeGuestAddress(test.Host, 0x10000);
        test.Reserve(0x10000, address);
        SetPrtAperture(test, address, 0x10000);
        using var memory = new GuestGpuMemory(test.Memory);
        GuestGpuMemoryHook.Attach(memory);
        try
        {
            test.Allocate(0, 0x4000);
            test.Map(0, 0x4000, address);
            Assert.True(memory.Covers(address, 0x4000));
            var relay = new PendingReadRelay(() =>
            {
                var bytes = new byte[0x10000];
                Assert.True(KernelMemoryCompatExports.TryReadPrtBacking(test.Memory, address, bytes));
            });
            memory.AttachGpuQueue(relay, null);
            var reserved = test.Reserve(0x10000, replaceMapping ? address : 0);
            // Replacing a GPU-registered mapping goes through the GPU queue so the pending read
            // finishes first. A kernel-placed reservation lands in free address space the GPU
            // cannot be reading, so it does not wait for the queue.
            Assert.Equal(replaceMapping ? 1 : 0, relay.DispatchCount);
            if (replaceMapping)
                Assert.Equal(address, reserved);
            else
                Assert.NotEqual(address, reserved);
            Assert.Equal(!replaceMapping, memory.Covers(address, 0x4000));
            Assert.Equal((reserved, reserved + 0x10000), test.Query(reserved));
        }
        finally
        {
            memory.AttachGpuQueue(null, null);
            GuestGpuMemoryHook.Attach(null);
            SetPrtAperture(test, address, 0);
        }
    }

    private sealed class PendingReadRelay(Action readPendingImage) : IGpuQueueRelay
    {
        public bool IsGpuQueueThread { get; private set; }
        public int DispatchCount { get; private set; }
        public void Post(Action work) => RunOnGpuQueue(work);
        public void RunOnGpuQueue(Action work) => _ = TryRunOnGpuQueue(work);

        public bool TryRunOnGpuQueue(Action work)
        {
            DispatchCount++;
            // A blocked read must fail the test, not leave its host waiting forever.
            Task.Run(readPendingImage).WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            IsGpuQueueThread = true;
            try { work(); }
            finally { IsGpuQueueThread = false; }
            return true;
        }
    }

    [NativePageProtectionTheory]
    [InlineData("direct")]
    [InlineData("flexible")]
    [InlineData("unmap")]
    [InlineData("release")]
    [InlineData("checked-release")]
    [InlineData("reset")]
    [InlineData("batch")]
    public void MappingChangesLetPendingGpuReadsFinish(string operation)
    {
        using var test = new BackedKernelMemory();
        var previousPool = KernelMemoryCompatExports.SetFlexibleBackingForTests(new FlexibleBackingPool(0x4000000, 0x4000000));
        // A free PRT-area address: a fixed one can already be taken by the runtime's own reservations.
        var address = SharpEmu.Libs.Tests.Memory.HostViews.HostViewTestSupport.ProbeGuestAddress(test.Host, 0x10000);
        test.Reserve(0x10000, address);
        SetPrtAperture(test, address, 0x10000);
        using var memory = new GuestGpuMemory(test.Memory);
        GuestGpuMemoryHook.Attach(memory);
        try
        {
            test.Allocate(0, 0x8000);
            test.Map(0, 0x4000, address);
            var relay = new PendingReadRelay(() =>
                Assert.True(KernelMemoryCompatExports.TryReadPrtBacking(test.Memory, address, new byte[0x10000])));
            memory.AttachGpuQueue(relay, null);
            switch (operation)
            {
                case "direct":
                    Assert.Equal(address, test.Map(0x4000, 0x4000, address));
                    break;
                case "flexible":
                    Assert.Equal(address, test.Flexible(0x4000, address));
                    break;
                case "unmap":
                    Assert.Equal(0, test.Unmap(address, 0x4000));
                    break;
                case "release":
                    test.Context[CpuRegister.Rdi] = 0;
                    test.Context[CpuRegister.Rsi] = 0x8000;
                    Assert.Equal(0, KernelMemoryCompatExports.KernelReleaseDirectMemory(test.Context));
                    break;
                case "checked-release":
                    Assert.Equal(0, test.Release(0, 0x8000));
                    break;
                case "reset":
                    KernelMemoryCompatExports.ResetBackingMappings(test.Memory);
                    break;
                case "batch":
                    var entryAddress = test.Output + 0x200;
                    Assert.True(test.Context.TryWriteUInt64(entryAddress, address));
                    Assert.True(test.Context.TryWriteUInt64(entryAddress + 8, 0x4000));
                    Assert.True(test.Context.TryWriteUInt64(entryAddress + 16, 0x4000));
                    Assert.True(test.Context.TryWriteUInt64(entryAddress + 24, 0x33));
                    test.Context[CpuRegister.Rdi] = entryAddress;
                    test.Context[CpuRegister.Rsi] = 1;
                    test.Context[CpuRegister.Rdx] = test.Output + 0x240;
                    Assert.Equal(0, KernelMemoryCompatExports.KernelBatchMap(test.Context));
                    Assert.True(test.Context.TryReadUInt32(test.Output + 0x240, out var processed));
                    Assert.Equal(1u, processed);
                    break;
            }
            Assert.Equal(1, relay.DispatchCount);
            Assert.Equal(operation is "direct" or "flexible" or "batch", memory.Covers(address, 0x4000));
        }
        finally
        {
            memory.AttachGpuQueue(null, null);
            GuestGpuMemoryHook.Attach(null);
            SetPrtAperture(test, address, 0);
            KernelMemoryCompatExports.ResetBackingMappings(test.Memory);
            KernelMemoryCompatExports.SetFlexibleBackingForTests(previousPool);
        }
    }

    [NativePageProtectionFact]
    public void MunmapReportsTouchingMappingsToTheGpuOnce()
    {
        const ulong Piece = 0x10000;
        const int Pieces = 8;
        using var test = new BackedKernelMemory();
        var address = SharpEmu.Libs.Tests.Memory.HostViews.HostViewTestSupport.ProbeGuestAddress(test.Host, Pieces * Piece);
        using var memory = new GuestGpuMemory(test.Memory);
        GuestGpuMemoryHook.Attach(memory);
        try
        {
            test.Allocate(0, Pieces * Piece);
            Assert.Equal(address, test.Map(0, Piece, address));
            var before = memory.UnmapVersion;
            Assert.Equal(0, test.Unmap(address, Piece));
            var single = memory.UnmapVersion - before;

            for (var index = 0; index < Pieces; index++)
                Assert.Equal(address + (ulong)index * Piece, test.Map((ulong)(Pieces - 1 - index) * Piece, Piece, address + (ulong)index * Piece));
            Assert.True(memory.Covers(address, Pieces * Piece));
            before = memory.UnmapVersion;
            Assert.Equal(0, test.Unmap(address, Pieces * Piece));

            Assert.Equal(single, memory.UnmapVersion - before);
            Assert.False(memory.OverlapsRegistered(address, Pieces * Piece));
            Assert.False(test.Memory.IsBackedView(address));
        }
        finally
        {
            GuestGpuMemoryHook.Attach(null);
        }
    }

    private sealed class SettlingStores(bool awaitsWrites, bool mayTakeStores) : IGuestBufferStore, IGuestImageStore
    {
        bool IGuestBufferStore.MarkCpuWrite(ulong address, ulong size) => false;
        bool IGuestImageStore.MarkCpuWrite(ulong address, ulong size) => false;
        public bool DownloadToCpu(ulong address, ulong size) => false;
        public void Unregister(ulong address, ulong size) { }
        bool IGuestBufferStore.AwaitsGuestWrites(ulong address, ulong size) => false;
        bool IGuestImageStore.AwaitsGuestWrites(ulong address, ulong size) => awaitsWrites;
        bool IGuestBufferStore.MayTakeShaderStores(ulong address, ulong size) => mayTakeStores;
    }

    private sealed class DrainCountingScheduler : IGpuTickScheduler
    {
        public int Drains { get; private set; }
        public bool Active => true;
        public ulong CurrentTick => 1;
        public bool InsideTickCallback => false;
        public void Finish() { }
        public void WaitForPriorityOperations(ulong tick) { }
        public void FinishMemoryAccess() => Drains++;
    }

    [NativePageProtectionTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void MunmapWaitsForTheGpuOnlyWhereItHasStillToWrite(bool awaitsWrites, bool mayTakeStores)
    {
        using var test = new BackedKernelMemory();
        var address = SharpEmu.Libs.Tests.Memory.HostViews.HostViewTestSupport.ProbeGuestAddress(test.Host, 0x10000);
        using var memory = new GuestGpuMemory(test.Memory);
        GuestGpuMemoryHook.Attach(memory);
        var stores = new SettlingStores(awaitsWrites, mayTakeStores);
        var scheduler = new DrainCountingScheduler();
        try
        {
            test.Allocate(0, 0x10000);
            Assert.Equal(address, test.Map(0, 0x10000, address));
            memory.AttachStores(stores, stores);
            memory.AttachGpuQueue(new PendingReadRelay(static () => { }), scheduler);
            Assert.Equal(0, test.Unmap(address, 0x10000));
            Assert.Equal(awaitsWrites || mayTakeStores, scheduler.Drains != 0);
            Assert.False(test.Memory.IsBackedView(address));
        }
        finally
        {
            memory.AttachGpuQueue(null, null);
            GuestGpuMemoryHook.Attach(null);
        }
    }

    // A guest munmap of a piece of a larger direct mapping maps the rest of its view again. The pages on both sides of the
    // hole keep the protection the GPU memory gave them, so a CPU store to a page the GPU owns still faults.
    [NativePageProtectionFact]
    public void PartialMunmapKeepsTheGpuWatchesOfTheRestOfTheMapping()
    {
        using var test = new BackedKernelMemory();
        var address = SharpEmu.Libs.Tests.Memory.HostViews.HostViewTestSupport.ProbeGuestAddress(test.Host, 0x30000);
        using var memory = new GuestGpuMemory(test.Memory);
        GuestGpuMemoryHook.Attach(memory);
        var below = address + 0xF000;
        var above = address + 0x20000;
        var watching = false;
        try
        {
            test.Allocate(0, 0x30000);
            Assert.Equal(address, test.Map(0, 0x30000, address));
            Assert.True(memory.Covers(address, 0x30000));
            memory.Pages.AddWatch(below, 0x1000, blockReads: false);
            memory.Pages.AddWatch(above, 0x1000, blockReads: true);
            watching = true;
            ExpectAccess("before the munmap");
            Assert.Equal(0, test.Unmap(address + 0x10000, 0x10000));
            Assert.False(memory.Covers(address + 0x10000, 0x10000));
            ExpectAccess("after the munmap");
        }
        finally
        {
            if (watching)
            {
                memory.Pages.RemoveWatch(below, 0x1000, blockReads: false);
                memory.Pages.RemoveWatch(above, 0x1000, blockReads: true);
            }

            GuestGpuMemoryHook.Attach(null);
        }

        void ExpectAccess(string step)
        {
            SharpEmu.Libs.Tests.Memory.NativePageProtection.Expect(HostMemory.PAGE_READONLY, below, $"write-watched page below the hole {step}");
            SharpEmu.Libs.Tests.Memory.NativePageProtection.Expect(HostMemory.PAGE_NOACCESS, above, $"read-watched page above the hole {step}");
            SharpEmu.Libs.Tests.Memory.NativePageProtection.Expect(HostMemory.PAGE_READWRITE, address, $"unwatched page {step}");
        }
    }

    [Fact]
    public void SparseImageReadCopiesResidentRangesAndClearsReservedGaps()
    {
        using var test = new BackedKernelMemory();
        const int size = 0x10000;
        var address = SharpEmu.Libs.Tests.Memory.HostViews.HostViewTestSupport.ProbeGuestAddress(test.Host, size);
        test.Reserve(size, address);
        test.Allocate(0, 0x8000);
        test.Map(0, 0x4000, address);
        test.Map(0x4000, 0x4000, address + 0xC000);
        SetPrtAperture(test, address, size);
        try
        {
            Assert.True(test.Memory.TryWriteBacking(address, Enumerable.Repeat((byte)0x35, 0x4000).ToArray()));
            Assert.True(test.Memory.TryWriteBacking(address + 0xC000, Enumerable.Repeat((byte)0x72, 0x4000).ToArray()));
            var result = Enumerable.Repeat((byte)0xFF, size).ToArray();
            Assert.False(test.Memory.TryReadBacking(address, result));
            Assert.True(KernelMemoryCompatExports.TryReadPrtBacking(test.Memory, address, result));
            Assert.All(result[..0x4000], value => Assert.Equal(0x35, value));
            Assert.All(result[0x4000..0xC000], value => Assert.Equal(0, value));
            Assert.All(result[0xC000..], value => Assert.Equal(0x72, value));
            Assert.True(KernelMemoryCompatExports.TryReadPrtBacking(test.Memory, address + 0x3FF0, result.AsSpan(0, 32)));
            Assert.All(result[..16], value => Assert.Equal(0x35, value));
            Assert.All(result[16..32], value => Assert.Equal(0, value));
        }
        finally
        {
            SetPrtAperture(test, address, 0);
        }
    }

    [Fact]
    public void LargeSparseImageReadPlacesEveryPieceAndClearsTheGaps()
    {
        using var test = new BackedKernelMemory();
        const int size = 0x400000;
        const int first = 0xD0000;
        const int second = 0x2B0000;
        var address = SharpEmu.Libs.Tests.Memory.HostViews.HostViewTestSupport.ProbeGuestAddress(test.Host, size);
        test.Reserve(size, address);
        test.Allocate(0, first + 0x90000);
        test.Map(0, first, address);
        test.Map(first, 0x90000, address + second);
        SetPrtAperture(test, address, size);
        try
        {
            var expected = new byte[size];
            new System.Random(5).NextBytes(expected.AsSpan(0, first));
            new System.Random(6).NextBytes(expected.AsSpan(second, 0x90000));
            Assert.True(test.Memory.TryWriteBacking(address, expected.AsSpan(0, first)));
            Assert.True(test.Memory.TryWriteBacking(address + second, expected.AsSpan(second, 0x90000)));
            var result = Enumerable.Repeat((byte)0xFF, size).ToArray();

            Assert.True(KernelMemoryCompatExports.TryReadPrtBacking(test.Memory, address, result));

            Assert.True(expected.AsSpan().SequenceEqual(result));
        }
        finally
        {
            SetPrtAperture(test, address, 0);
        }
    }

    [Fact]
    public void SparseImageReadZeroesUnresidentApertureRangesAndRejectsOutsideIt()
    {
        using var test = new BackedKernelMemory();
        var address = SharpEmu.Libs.Tests.Memory.HostViews.HostViewTestSupport.ProbeGuestAddress(test.Host, 0x20000);
        test.Reserve(0x10000, address);
        SetPrtAperture(test, address, 0x20000);
        try
        {
            var result = Enumerable.Repeat((byte)0xAB, 0x20000).ToArray();
            Assert.True(KernelMemoryCompatExports.TryReadPrtBacking(test.Memory, address, result));
            Assert.All(result, value => Assert.Equal(0, value));
            var untouched = Enumerable.Repeat((byte)0xAB, 0x4000).ToArray();
            Assert.False(KernelMemoryCompatExports.TryReadPrtBacking(test.Memory, ulong.MaxValue, untouched));
            Assert.False(KernelMemoryCompatExports.TryReadPrtBacking(test.Memory, address, Span<byte>.Empty));
            SetPrtAperture(test, address, 0);
            Assert.False(KernelMemoryCompatExports.TryReadPrtBacking(test.Memory, address, untouched));
            Assert.All(untouched, value => Assert.Equal(0xAB, value));
        }
        finally
        {
            SetPrtAperture(test, address, 0);
        }
    }

    [Fact]
    public void PrtWriteLandsOnlyInMappedSlices()
    {
        using var test = new BackedKernelMemory();
        var address = SharpEmu.Libs.Tests.Memory.HostViews.HostViewTestSupport.ProbeGuestAddress(test.Host, 0x10000);
        test.Reserve(0x10000, address);
        SetPrtAperture(test, address, 0x10000);
        try
        {
            test.Allocate(0, 0x8000);
            test.Map(0, 0x4000, address);
            test.Map(0x4000, 0x4000, address + 0xC000);
            var payload = Enumerable.Repeat((byte)0x66, 0x10000).ToArray();
            Assert.True(KernelMemoryCompatExports.TryWritePrtBacking(test.Memory, address, payload));
            var actual = new byte[0x10000];
            Assert.True(KernelMemoryCompatExports.TryReadPrtBacking(test.Memory, address, actual));
            Assert.All(actual.Take(0x4000), value => Assert.Equal((byte)0x66, value));
            Assert.All(actual.Skip(0x4000).Take(0x8000), value => Assert.Equal((byte)0, value));
            Assert.All(actual.Skip(0xC000), value => Assert.Equal((byte)0x66, value));
        }
        finally { SetPrtAperture(test, address, 0); }
    }

    [Fact]
    public void SparseImageLandingKeepsANewerPublishedPageWhenAnotherPageIsUnmapped()
    {
        using var device = new HeadlessVulkanFixture();
        if (device.Vulkan is not { } vulkan) return;
        using var test = new BackedKernelMemory();
        using var harness = new CacheHarness(vulkan, memory: test.Memory);
        const uint size = 0x10000;
        var address = SharpEmu.Libs.Tests.Memory.HostViews.HostViewTestSupport.ProbeGuestAddress(test.Host, size);
        test.Allocate(0, size);
        test.Reserve(size, address);
        SetPrtAperture(test, address, size);
        try
        {
            test.Map(0, size, address);
            harness.Gpu.Register(address, size, ImageCacheTestSupport.ReadWrite);
            var request = ImageCacheTestSupport.LinearRequest(address, size, Format.R32Uint,
                GuestPixelFormat.Bits32UInt, GuestImageType.Color2D, new Extent3D(128, 128, 1), 1, 4, 1);
            var image = harness.Acquire(ref request);
            harness.Worker.Run(() =>
            {
                harness.Scheduler.Finish();
                Assert.True(harness.Images.TryClearImageFromBuffer(address, size, 0x11111111));
                Assert.True(harness.Images.TryDownloadForTest(image));
                harness.Scheduler.Wait(harness.Scheduler.CurrentTick - 1);
                Assert.Equal(0u, harness.ReadUInt32(address));
                // The old backing was fully resident when the GPU copy was recorded.
                Assert.Equal(0, test.Unmap(address + 0x4000, 0x4000));
                Assert.True(test.Memory.TryWriteBacking(address + 0x8000, BitConverter.GetBytes(0x22222222u)));
                harness.Scheduler.Finish();
                harness.Scheduler.WaitForAllPriorityOperations();
            });

            var all = new byte[size];
            Assert.True(KernelMemoryCompatExports.TryReadPrtBacking(test.Memory, address, all));
            Assert.Equal(0x11111111u, BitConverter.ToUInt32(all, 0));
            Assert.Equal(0u, BitConverter.ToUInt32(all, 0x4000));
            Assert.Equal(0x22222222u, BitConverter.ToUInt32(all, 0x8000));
            Assert.Equal(0x11111111u, BitConverter.ToUInt32(all, 0xC000));
            harness.Shutdown();
            vulkan.AssertNoValidationMessages();
        }
        finally { SetPrtAperture(test, address, 0); }
    }

    [Fact]
    public void ThePrtApertureReadsBackWhatWasSet()
    {
        using var test = new BackedKernelMemory();
        var address = SharpEmu.Libs.Tests.Memory.HostViews.HostViewTestSupport.ProbeGuestAddress(test.Host, 0x10000);
        SetPrtAperture(test, address, 0x10000);
        try
        {
            test.Context[CpuRegister.Rdi] = 0;
            test.Context[CpuRegister.Rsi] = test.Output;
            test.Context[CpuRegister.Rdx] = test.Output + 8;
            Assert.Equal(0, KernelRuntimeCompatExports.KernelGetPrtAperture(test.Context));
            Assert.True(test.Context.TryReadUInt64(test.Output, out var start));
            Assert.True(test.Context.TryReadUInt64(test.Output + 8, out var size));
            Assert.Equal((address, 0x10000UL), (start, size));
            test.Context[CpuRegister.Rdi] = 3;
            Assert.NotEqual(0, KernelRuntimeCompatExports.KernelGetPrtAperture(test.Context));
        }
        finally
        {
            SetPrtAperture(test, address, 0);
        }
    }

    private static void SetPrtAperture(BackedKernelMemory test, ulong address, ulong size)
    {
        test.Context[CpuRegister.Rdi] = 0;
        test.Context[CpuRegister.Rsi] = address;
        test.Context[CpuRegister.Rdx] = size;
        Assert.Equal(0, KernelRuntimeCompatExports.KernelSetPrtAperture(test.Context));
    }

    [Fact]
    public void NonFixedReservationHintDoesNotReuseAnExistingReservation()
    {
        using var test = new BackedKernelMemory();
        const ulong size = 0x4000000;
        var first = test.Reserve(size);
        Assert.True(test.Context.TryWriteUInt64(test.Output, first));
        test.Context[CpuRegister.Rdi] = test.Output;
        test.Context[CpuRegister.Rsi] = 0x10000;
        test.Context[CpuRegister.Rdx] = 0;
        test.Context[CpuRegister.Rcx] = 0;

        Assert.Equal(0, KernelRuntimeCompatExports.KernelReserveVirtualRange(test.Context));
        Assert.True(test.Context.TryReadUInt64(test.Output, out var second));
        Assert.True(second >= first + size);
        Assert.Equal((first, first + size), test.Query(first));
        Assert.Equal((second, second + 0x10000), test.Query(second));
    }

    [Fact]
    public void LargeVirtualReservationFallsBackToSparseGuestRange()
    {
        using var test = new BackedKernelMemory();
        const ulong size = 0x8000000000;
        test.Host.FailReserveHoleWhen = (_, requestedSize) => requestedSize >= size;

        var address = test.Reserve(size);
        Assert.NotEqual(0UL, address);
        Assert.Equal((address, address + size), test.Query(address));

        test.Allocate(0, 0x4000);
        Assert.Equal(address, test.Map(0, 0x4000, address));
        Assert.Equal((address, address + 0x4000), test.Query(address));
    }

    [Fact]
    public void ReservationTooLargeForTheSparseApertureKeepsTheGuestHint()
    {
        using var test = new BackedKernelMemory();
        const ulong hint = 0x1000000000;
        const ulong size = 0xC000000000;
        test.Host.FailReserveHoleWhen = (_, requestedSize) => requestedSize >= size;
        Assert.True(test.Context.TryWriteUInt64(test.Output, hint));
        test.Context[CpuRegister.Rdi] = test.Output;
        test.Context[CpuRegister.Rsi] = size;
        test.Context[CpuRegister.Rdx] = 0;
        test.Context[CpuRegister.Rcx] = 0x200000;

        Assert.Equal(0, KernelRuntimeCompatExports.KernelReserveVirtualRange(test.Context));
        Assert.True(test.Context.TryReadUInt64(test.Output, out var address));
        Assert.Equal(hint, address);
        Assert.Equal((hint, hint + size), test.Query(hint));
    }

    [Fact]
    public void SparseSpanCoversTheReservationAroundMappedPieces()
    {
        using var test = new BackedKernelMemory();
        const ulong size = 0x400000;
        var start = test.Reserve(size);
        test.Allocate(0, 0x20000);
        Assert.Equal(start, test.Map(0, 0x10000, start));
        Assert.Equal(start + 0x30000, test.Map(0x10000, 0x10000, start + 0x30000));

        var runs = new List<GuestSpan>();
        Assert.True(KernelMemoryCompatExports.TryResolveSparseSpan(start, 0x40000, 1UL << 34, runs, out var begin, out var end));
        Assert.Equal([new GuestSpan(start, 0x10000), new GuestSpan(start + 0x30000, 0x10000)], runs);
        Assert.True(begin <= start);
        Assert.True(end >= start + size);

        // A range that starts in a hole finds the pieces after it.
        Assert.True(KernelMemoryCompatExports.TryResolveSparseSpan(start + 0x10000, 0x30000, 1UL << 34, runs, out begin, out end));
        Assert.Equal([new GuestSpan(start + 0x30000, 0x10000)], runs);
        Assert.True(begin <= start + 0x10000);
        Assert.True(end >= start + size);

        // A range mapped throughout, one without a mapped page, and a span over the limit keep their mapped prefix.
        Assert.False(KernelMemoryCompatExports.TryResolveSparseSpan(start, 0x40000, 0x3FFFF, runs, out _, out _));
        Assert.Empty(runs);
        Assert.False(KernelMemoryCompatExports.TryResolveSparseSpan(start, 0xF_FFFF_FFF0, 1UL << 34, runs, out _, out _));
        Assert.Empty(runs);
        Assert.False(KernelMemoryCompatExports.TryResolveSparseSpan(start, 0x10000, 1UL << 34, runs, out _, out _));
        Assert.False(KernelMemoryCompatExports.TryResolveSparseSpan(start + 0x10000, 0x20000, 1UL << 34, runs, out _, out _));
        Assert.False(KernelMemoryCompatExports.TryResolveSparseSpan(start, 0x40000, 0x100000, runs, out _, out _));
    }

    [Fact]
    public void TouchingRegionsJoinPiecesAndTheReservationUpToTheReach()
    {
        using var test = new BackedKernelMemory();
        const ulong size = 0x400000;
        var start = test.Reserve(size);
        test.Allocate(0, 0x20000);
        Assert.Equal(start + 0x100000, test.Map(0, 0x10000, start + 0x100000));
        Assert.Equal(start + 0x110000, test.Map(0x10000, 0x10000, start + 0x110000));

        var whole = KernelMemoryCompatExports.JoinTouchingRegions(start + 0x100000, start + 0x120000, 1UL << 34);
        Assert.True(whole.Address <= start && whole.End >= start + size);
        Assert.Equal(new GuestSpan(start + 0xF0000, 0x40000), KernelMemoryCompatExports.JoinTouchingRegions(start + 0x100000, start + 0x120000, 0x10000));
    }

    [Fact]
    public void AddressSearchUsesTheFullReservationExtent()
    {
        using var test = new BackedKernelMemory();
        const ulong size = 0x40000000;
        var start = test.Reserve(size);
        var query = typeof(KernelMemoryCompatExports).GetMethod("GetMappingSlices",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        var regions = (Array)query.Invoke(null, [start + 0x10000, 0x10000UL, false])!;
        var region = Assert.Single(regions.Cast<object>());
        Assert.Equal(start, (ulong)region.GetType().GetProperty("Address")!.GetValue(region)!);
        Assert.Equal(size, (ulong)region.GetType().GetProperty("Length")!.GetValue(region)!);
        test.Allocate(0, 0x10000);
        // The search runs over the shared host address space, so a range another test
        // frees below the reservation may be picked; only a pick inside it is wrong.
        var mapped = test.Map(0, 0x10000);
        Assert.True(mapped >= start + size || mapped + 0x10000 <= start);
    }

    [Fact]
    public void AddressSearchSkipsReservationsBeforeCallingTheBackingStore()
    {
        using var test = new BackedKernelMemory();
        const ulong pageSize = 0x4000;
        var start = test.Reserve(64 * pageSize);
        for (var index = 0UL; index < 64; index++)
            test.Reserve(pageSize, start + index * pageSize);
        var backing = new AddressSearchRecorder();
        var method = typeof(KernelMemoryCompatExports).GetMethod("TrySelectBackingAddress",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        object[] arguments = [backing, start, pageSize, pageSize, 0UL, 0UL, false, 0UL];

        Assert.True((bool)method.Invoke(null, arguments)!);

        Assert.Equal(start + 64 * pageSize, (ulong)arguments[5]);
        Assert.Equal(new[] { start + 64 * pageSize }, backing.SearchStarts);
    }

    [Fact]
    public void AddressSearchKeepsTheFirstAlignedGap()
    {
        using var test = new BackedKernelMemory();
        const ulong alignment = 0x10000;
        var start = test.Reserve(8 * alignment);
        Assert.Equal(0, test.Unmap(start + alignment, 3 * alignment));
        var method = typeof(KernelMemoryCompatExports).GetMethod("FindAvailableMappingAddress",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;

        Assert.Equal(start + alignment,
            (ulong)method.Invoke(null, [start + 0x4000, 2 * alignment, alignment])!);
        Assert.Equal(start + 8 * alignment,
            (ulong)method.Invoke(null, [start, 4 * alignment, alignment])!);
        Assert.Equal(0UL,
            (ulong)method.Invoke(null, [ulong.MaxValue - 0x3FFF, alignment, alignment])!);
    }

    [Fact]
    public void UnhintedAddressSearchPreservesPlatformAllocationOrder()
    {
        using var test = new BackedKernelMemory();
        var backing = new AddressSearchRecorder();
        var method = typeof(KernelMemoryCompatExports).GetMethod("TrySelectBackingAddress",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        object[] arguments = [backing, 0UL, 0x4000UL, 0x4000UL, 0UL, 0UL, false, 0UL];

        Assert.True((bool)method.Invoke(null, arguments)!);
        Assert.Equal(!OperatingSystem.IsWindows(), backing.PreferredOwnedReservation);
        Assert.Single(backing.SearchStarts);
    }

    [Theory]
    [InlineData(Generation.Gen4, true)]
    [InlineData(Generation.Gen4, false)]
    [InlineData(Generation.Gen5, true)]
    public void InitialDirectMappingPrefersRoomForFixedFlexibleExtension(Generation generation, bool hasLargerGap)
    {
        using var test = new BackedKernelMemory();
        var ctx = new CpuContext(test.Memory, generation);
        const ulong length = 0x20000;
        const ulong largerGap = 0x30_0000_0000;
        var backing = new AddressSearchRecorder
        {
            Select = (start, size) => size == length ? start : hasLargerGap ? largerGap : 0
        };

        Assert.True(KernelMemoryCompatExports.TrySelectDirectAddress(ctx, backing, 0, length, 0x4000, 0, out var address));
        var preferExtension = generation == Generation.Gen4 && OperatingSystem.IsWindows();
        Assert.Equal(preferExtension && hasLargerGap ? largerGap : backing.SearchStarts[0], address);
        Assert.Equal(preferExtension && !hasLargerGap ? 2 : 1, backing.SearchStarts.Count);
    }

    private sealed class AddressSearchRecorder : IGuestBackedSpace
    {
        public Func<ulong, ulong, ulong>? Select { get; init; }
        public bool PreferredOwnedReservation { get; private set; }
        public List<ulong> SearchStarts { get; } = [];
        public bool TryHoldAvailableRange(ulong searchStart, ulong size, ulong alignment, out ulong address)
        {
            PreferredOwnedReservation = true;
            return TryHoldRangeAtOrAbove(searchStart, size, alignment, out address);
        }
        public bool TryHoldRangeAtOrAbove(ulong searchStart, ulong size, ulong alignment, out ulong address)
        {
            SearchStarts.Add(searchStart);
            address = Select?.Invoke(searchStart, size) ?? searchStart;
            return address != 0;
        }
        public bool TryHoldRange(ulong address, ulong size) => throw new NotSupportedException();
        public bool TryMapBacked(ulong address, ulong size, ulong backingOffset, GuestPageProtection protection,
            out HostViewFailure failure) => throw new NotSupportedException();
        public bool TryUnmapBacked(ulong address, ulong size) => throw new NotSupportedException();
        public bool IsBackedRange(ulong address, ulong size) => false;
        public bool IsBackedView(ulong address) => false;
        public bool TryWriteBacking(ulong address, ReadOnlySpan<byte> data) => throw new NotSupportedException();
        public bool TryReadBacking(ulong address, Span<byte> data) => throw new NotSupportedException();
        public bool TryClearBacking(ulong offset, ulong size) => throw new NotSupportedException();
    }

    [Theory]
    [InlineData(0UL, 0UL)]
    [InlineData(0x4000UL, 0UL)]
    [InlineData(0UL, 0x8000UL)]
    public void NonFixedDirectMappingReusesAReservedHint(ulong hintOffset, ulong splitOffset)
    {
        using var test = new BackedKernelMemory();
        var start = test.Reserve(0x40000);
        if (splitOffset != 0)
            test.Reserve(splitOffset, start);
        test.Allocate(0, 0x10000);
        Assert.True(test.Context.TryWriteUInt64(test.Output, start + hintOffset));
        test.Context[CpuRegister.Rdi] = test.Output;
        test.Context[CpuRegister.Rsi] = 0x10000;
        test.Context[CpuRegister.Rdx] = 0x33;
        test.Context[CpuRegister.Rcx] = 0;
        test.Context[CpuRegister.R8] = 0;
        test.Context[CpuRegister.R9] = 0;

        Assert.Equal(0, KernelMemoryCompatExports.KernelMapDirectMemory(test.Context));
        Assert.True(test.Context.TryReadUInt64(test.Output, out var address));
        Assert.Equal(start + hintOffset, address);
        Assert.True(test.Memory.IsBackedRange(address, 0x10000));
    }

    [Fact]
    public void NonFixedDirectMappingSkipsAllReservationsTouchedByACandidate()
    {
        using var test = new BackedKernelMemory();
        var start = test.Reserve(0x40000);
        Assert.Equal(0, test.Unmap(start, 0x40000));
        test.Reserve(0x4000, start);
        test.Reserve(0x4000, start + 0x8000);
        test.Allocate(0, 0x10000);
        Assert.True(test.Context.TryWriteUInt64(test.Output, start));
        test.Context[CpuRegister.Rdi] = test.Output;
        test.Context[CpuRegister.Rsi] = 0x10000;
        test.Context[CpuRegister.Rdx] = 0x33;
        test.Context[CpuRegister.Rcx] = 0;
        test.Context[CpuRegister.R8] = 0;
        test.Context[CpuRegister.R9] = 0;

        Assert.Equal(0, KernelMemoryCompatExports.KernelMapDirectMemory(test.Context));
        Assert.True(test.Context.TryReadUInt64(test.Output, out var address));
        Assert.Equal(start + 0xC000, address);
        Assert.Equal((start, start + 0x4000), test.Query(start));
        Assert.Equal((start + 0x8000, start + 0xC000), test.Query(start + 0x8000));
    }

    [Fact]
    public void ReadRangeDiagnosticsReportViewsAndReservedGaps()
    {
        using var test = new BackedKernelMemory();
        test.Allocate(0, 0x8000);
        var address = test.Reserve(0x10000);
        test.Map(0, 0x4000, address);
        test.Map(0x4000, 0x4000, address + 0xC000);

        var result = test.Memory.DescribeReadRange(address, 0x10000);
        Assert.Contains("guest=backed backing=True host=Committed", result);
        Assert.Contains("guest=unmapped backing=False host=Reserved", result);
        Assert.Contains($"0x{address + 0x4000:X16}..0x{address + 0xC000:X16}", result);
        Assert.False(test.Memory.CanRead(address, 0x10000));
        Assert.True(test.Memory.IsBackedRange(address, 0x4000));
        Assert.True(test.Memory.IsBackedRange(address + 0xC000, 0x4000));
        Assert.Contains("guest=private", test.Memory.DescribeReadRange(test.Output, 16));
        Assert.Equal("The diagnostic memory range is invalid.", test.Memory.DescribeReadRange(ulong.MaxValue, 2));
    }

    [Fact]
    public void TransientProtectionSkipsReservedGapsBetweenViews()
    {
        using var test = new BackedKernelMemory();
        test.Allocate(0, 0x8000);
        var address = test.Reserve(0x10000);
        test.Map(0, 0x4000, address);
        test.Map(0x4000, 0x4000, address + 0xC000);

        Assert.True(test.Memory.TryProtect(address, 0x10000, GuestPageProtection.Read));
        Assert.True(test.Memory.TryProtect(address + 0x4000, 0x8000, GuestPageProtection.Read));
        Assert.True(test.Memory.TryProtect(address, 0x10000, GuestPageProtection.Read | GuestPageProtection.Write));
    }

    [Fact]
    public void TransientProtectionReportsMappedViewFailure()
    {
        using var test = new BackedKernelMemory();
        test.Allocate(0, 0x4000);
        var address = test.Map(0, 0x4000);
        test.Host.FailNext(FailingHostViews.Op.ChangeAccess);
        Assert.False(test.Memory.TryProtect(address, 0x4000, GuestPageProtection.Read));
    }

    [Fact]
    public void DirectAliasesKeepContentsAcrossUnmapAndReleaseTogether()
    {
        using var test = new BackedKernelMemory();
        test.Allocate(0, 0xC000);
        var first = test.Map(0, 0xC000);
        var second = test.Map(0, 0xC000);
        Assert.True(test.Context.TryWriteUInt64(first + 0x4000, 0x12345678));
        Assert.True(test.Context.TryReadUInt64(second + 0x4000, out var value));
        Assert.Equal(0x12345678UL, value);
        Assert.Equal(0, test.Unmap(first + 0x4000, 0x4000));
        Assert.False(test.Memory.IsBackedView(first + 0x4000));
        Assert.Equal(first + 0x4000, test.Map(0x4000, 0x4000, first + 0x4000));
        Assert.True(test.Context.TryReadUInt64(first + 0x4000, out value));
        Assert.Equal(0x12345678UL, value);
        Assert.Equal(0, test.Release(0, 0xC000));
        Assert.False(test.Memory.IsBackedView(first));
        Assert.False(test.Memory.IsBackedView(second));
    }

    [NativePageProtectionFact]
    public void FailedSecondAliasUnmapRestoresViewsAndGpuRegistration()
    {
        using var test = new BackedKernelMemory();
        using var gpu = new GuestGpuMemory(test.Memory);
        GuestGpuMemoryHook.Attach(gpu);
        try
        {
            test.Allocate(0, 0x4000);
            var first = test.Map(0, 0x4000);
            var second = test.Map(0, 0x4000);
            Assert.True(test.Context.TryWriteUInt64(first, 99));
            test.Host.FailNext(FailingHostViews.Op.UnmapView, afterCalls: 1);
            Assert.Equal(unchecked((int)0x80020002), test.Release(0, 0x4000));
            Assert.True(test.Memory.IsBackedView(first));
            Assert.True(test.Memory.IsBackedView(second));
            Assert.True(gpu.Covers(first, 0x4000));
            Assert.True(gpu.Covers(second, 0x4000));
            Assert.True(test.Context.TryReadUInt64(first, out var value));
            Assert.Equal(99UL, value);
            Assert.Equal(0, test.Release(0, 0x4000));
            Assert.False(gpu.Covers(first, 0x4000));
        }
        finally
        {
            GuestGpuMemoryHook.Attach(null);
        }
    }

    [Fact]
    public void FailedMapKeepsReservationAndUnmapKeepsHole()
    {
        using var test = new BackedKernelMemory();
        test.Allocate(0, 0x4000);
        var address = test.Reserve(0x10000);
        test.Host.FailNext(FailingHostViews.Op.MapView);
        Assert.Equal(unchecked((int)0x8002000C), test.MapResult(0, 0x4000, address));
        Assert.True(test.Memory.TryHoldRange(address, 0x10000));
        Assert.Equal((address, address + 0x10000), test.Query(address));
        Assert.Equal(address, test.Map(0, 0x4000, address));
        Assert.Equal(0, test.Unmap(address, 0x4000));
        Assert.Equal(address, test.Reserve(0x10000, address));
    }

    [Fact]
    public void VirtualQueryReportsTheApertureAtTheQueriedByte()
    {
        using var test = new BackedKernelMemory();
        var address = SharpEmu.Libs.Tests.Memory.HostViews.HostViewTestSupport.ProbeGuestAddress(test.Host, 0x20000);
        test.Reserve(0x20000, address);
        SetPrtAperture(test, address, 0x10000);
        try
        {
            Assert.Equal(0x20u, test.QueryStateFlags(address + 0xFFFF) & 0x20u);
            Assert.Equal(0u, test.QueryStateFlags(address + 0x10000) & 0x20u);
            test.Context[CpuRegister.Rsi] = 2;
            Assert.Equal(unchecked((int)0x80020016), KernelMemoryCompatExports.KernelVirtualQuery(test.Context));
            test.Context[CpuRegister.Rsi] = 0;
            test.Context[CpuRegister.Rcx] = 73;
            Assert.Equal(unchecked((int)0x80020016), KernelMemoryCompatExports.KernelVirtualQuery(test.Context));
            test.Context[CpuRegister.Rcx] = 72;
            test.Context[CpuRegister.Rdi] = ulong.MaxValue;
            Assert.Equal(unchecked((int)0x8002000D), KernelMemoryCompatExports.KernelVirtualQuery(test.Context));
        }
        finally
        {
            SetPrtAperture(test, address, 0);
        }
        Assert.Equal(0u, test.QueryStateFlags(address) & 0x20u);
    }

    [Fact]
    public void VirtualQueryDistinguishesCommittedMappingFromReservedTail()
    {
        using var test = new BackedKernelMemory();
        var address = test.Reserve(0x10000);
        Assert.Equal(0u, test.QueryStateFlags(address) & 0x10u);

        test.Allocate(0, 0x4000);
        Assert.Equal(address, test.Map(0, 0x4000, address));
        Assert.Equal(0x10u, test.QueryStateFlags(address) & 0x10u);
        Assert.Equal(0u, test.QueryStateFlags(address + 0x4000) & 0x10u);
    }

    [Fact]
    public void FixedReplacementRestoresOldViewsWhenUnmapFails()
    {
        using var test = new BackedKernelMemory();
        test.Allocate(0, 0x8000);
        var address = test.Map(0, 0x4000);
        Assert.True(test.Context.TryWriteUInt64(address, 77));
        test.Host.FailNext(FailingHostViews.Op.UnmapView);
        Assert.Equal(unchecked((int)0x8002000C), test.MapResult(0x4000, 0x4000, address));
        Assert.True(test.Context.TryReadUInt64(address, out var value));
        Assert.Equal(77UL, value);
        Assert.Equal(address, test.Map(0x4000, 0x4000, address));
        Assert.True(test.Context.TryReadUInt64(address, out value));
        Assert.Equal(0UL, value);
    }

    [Fact]
    public void ProtectionUsesTheViewOwnerAndLeavesAliasWritable()
    {
        using var test = new BackedKernelMemory();
        test.Allocate(0, 0x4000);
        var address = test.Map(0, 0x4000);
        test.Context[CpuRegister.Rdi] = address;
        test.Context[CpuRegister.Rsi] = 0x4000;
        test.Context[CpuRegister.Rdx] = 0;
        Assert.Equal(0, KernelMemoryCompatExports.KernelMprotect(test.Context));
        Assert.Contains(FailingHostViews.Op.ChangeAccess, test.Host.Log);
        Assert.True(test.Context.TryWriteUInt64(address, 100));
        Assert.True(test.Context.TryReadUInt64(address, out var value));
        Assert.Equal(100UL, value);
        test.Context[CpuRegister.Rdx] = 0x20;
        Assert.Equal(0, KernelMemoryCompatExports.KernelMprotect(test.Context));
    }

    [Fact]
    public void ClearResetsPhysicalStateBeforeTheSameMemoryMapsAgain()
    {
        using var test = new BackedKernelMemory();
        test.Allocate(0, 0x4000);
        var address = test.Map(0, 0x4000);
        Assert.True(test.Context.TryWriteUInt64(address, 55));
        KernelMemoryCompatExports.ResetBackingMappings(test.Memory);
        test.Memory.Clear();
        test.ResetOutput();
        test.Allocate(0, 0x4000);
        Assert.Equal(address, test.Map(0, 0x4000, address));
        Assert.True(test.Context.TryReadUInt64(address, out var value));
        Assert.Equal(55UL, value);
    }

    [Fact]
    public void UnalignedUnmapIsRefusedByTheOwnerAsAccessDenied()
    {
        using var test = new BackedKernelMemory();
        test.Allocate(0, 0x4000);
        var address = test.Map(0, 0x4000);
        Assert.Equal(unchecked((int)0x8002000D), test.Unmap(address + 0x1000, 0x2000));
        Assert.True(test.Memory.IsBackedView(address));
        Assert.Equal(0, test.Unmap(address, 0x4000));
    }

    [Fact]
    public void ReleaseCanCrossContiguousPhysicalAllocations()
    {
        using var test = new BackedKernelMemory();
        test.Allocate(0, 0x4000);
        test.Allocate(0x4000, 0x4000);
        var address = test.Map(0, 0x8000);
        Assert.Equal(0, test.Release(0, 0x8000));
        Assert.False(test.Memory.IsBackedView(address));
    }

    [Fact]
    public void PartialPhysicalReleaseRemovesBothAliasesAndReusesOnlyTheReleasedRange()
    {
        using var test = new BackedKernelMemory();
        test.Allocate(0, 0xC000);
        var first = test.Map(0, 0xC000);
        var second = test.Map(0, 0xC000);
        Assert.True(test.Context.TryWriteUInt64(first, 123));
        Assert.True(test.Context.TryWriteUInt64(first + 0x8000, 456));
        Assert.Equal(0, test.Release(0x4000, 0x4000));
        foreach (var address in new[] { first, second })
        {
            Assert.True(test.Memory.IsBackedView(address));
            Assert.False(test.Memory.IsBackedView(address + 0x4000));
            Assert.True(test.Memory.IsBackedView(address + 0x8000));
        }
        Assert.Equal(unchecked((int)0x8002000C), test.MapResult(0x4000, 0x4000));
        test.Allocate(0x4000, 0x4000);
        Assert.Equal(first + 0x4000, test.Map(0x4000, 0x4000, first + 0x4000));
        Assert.False(test.Memory.IsBackedView(second + 0x4000));
        Assert.True(test.Context.TryReadUInt64(second, out var left));
        Assert.True(test.Context.TryReadUInt64(second + 0x8000, out var right));
        Assert.Equal(123UL, left);
        Assert.Equal(456UL, right);
    }

    [Fact]
    public void PhysicalQueryKeepsContainingAndNextRulesAfterPartialRelease()
    {
        using var test = new BackedKernelMemory();
        test.Allocate(0, 0xC000);
        Assert.Equal(0, test.Release(0x4000, 0x4000));

        int Query(ulong offset, ulong flags)
        {
            test.Context[CpuRegister.Rdi] = offset;
            test.Context[CpuRegister.Rsi] = flags;
            test.Context[CpuRegister.Rdx] = test.Output;
            test.Context[CpuRegister.Rcx] = 24;
            return KernelMemoryCompatExports.KernelDirectMemoryQuery(test.Context);
        }

        Assert.Equal(unchecked((int)0x8002000D), Query(0x4000, 0));
        Assert.Equal(0, Query(0x4000, 1));
        Assert.True(test.Context.TryReadUInt64(test.Output, out var start));
        Assert.True(test.Context.TryReadUInt64(test.Output + 8, out var end));
        Assert.Equal((0x8000UL, 0xC000UL), (start, end));
        Assert.Equal(0, Query(0x1000, 1));
        Assert.True(test.Context.TryReadUInt64(test.Output, out start));
        Assert.True(test.Context.TryReadUInt64(test.Output + 8, out end));
        Assert.Equal((0UL, 0x4000UL), (start, end));
        Assert.Equal(unchecked((int)0x8002000D), Query(0xC000, 1));
    }

    [Fact]
    // Adjacent pieces are unmapped in one host call, which puts back the first piece when the second fails.
    public void FailedMultiPieceUnmapKeepsEveryPieceMapped()
    {
        using var test = new BackedKernelMemory();
        test.Allocate(0, 0x8000);
        var address = test.Reserve(0x8000);
        test.Map(0, 0x4000, address);
        test.Map(0x4000, 0x4000, address + 0x4000);
        test.Host.FailNext(FailingHostViews.Op.UnmapView, afterCalls: 1);
        Assert.Equal(unchecked((int)0x8002000D), test.Unmap(address, 0x8000));
        Assert.True(test.Memory.IsBackedView(address));
        Assert.Equal((address, address + 0x4000), test.Query(address));
        Assert.True(test.Memory.IsBackedView(address + 0x4000));
        Assert.Equal((address + 0x4000, address + 0x8000), test.Query(address + 0x4000));
        Assert.Equal(0, test.Release(0, 0x8000));
    }

    [Fact]
    public void ClearAlsoResetsAllocatedButUnmappedPhysicalMemory()
    {
        using var test = new BackedKernelMemory();
        test.Allocate(0, 0x4000);
        KernelMemoryCompatExports.ResetBackingMappings(test.Memory);
        test.Memory.Clear();
        test.ResetOutput();
        test.Allocate(0, 0x4000);
    }

    [Fact]
    public void MissingPhysicalAllocationAndUnalignedReleaseHaveDistinctErrors()
    {
        using var test = new BackedKernelMemory();
        Assert.Equal(unchecked((int)0x8002000C), test.MapResult(0, 0x4000));
        Assert.Equal(unchecked((int)0x80020016), test.Release(1, 0x4000));
        Assert.Equal(unchecked((int)0x80020002), test.Release(0, 0x4000));
        test.Context[CpuRegister.Rdi] = 0;
        test.Context[CpuRegister.Rsi] = 0x4000;
        Assert.Equal(0, KernelMemoryCompatExports.KernelReleaseDirectMemory(test.Context));
    }

    [Fact]
    public void MemoryWithoutBackingCannotUseThePrivateAllocationFallback()
    {
        using var memory = new PhysicalVirtualMemory();
        try
        {
            var context = new CpuContext(memory, Generation.Gen5);
            var output = memory.AllocateAt(0, 0x4000, false);
            Assert.True(context.TryWriteUInt64(output, 0));
            context[CpuRegister.Rdi] = output;
            context[CpuRegister.Rsi] = 0x4000;
            context[CpuRegister.Rdx] = 3;
            Assert.Equal(unchecked((int)0x8002000C), KernelMemoryCompatExports.KernelMapFlexibleMemory(context));
        }
        finally
        {
            KernelMemoryCompatExports.ResetBackingMappings(memory);
        }
    }

    [Fact]
    public void OccupiedApertureFailsWithoutReplacingPrivateMemory()
    {
        using var test = new BackedKernelMemory();
        var address = SharpEmu.Libs.Tests.Memory.HostViews.HostViewTestSupport.ProbeGuestAddress(test.Host, 0x10000);
        Assert.Equal(address, test.Memory.AllocateAt(address, 0x10000, false, false));
        Assert.True(test.Context.TryWriteUInt64(address, 321));
        test.Allocate(0, 0x4000);
        Assert.Equal(unchecked((int)0x8002000C), test.MapResult(0, 0x4000, address));
        Assert.True(test.Context.TryReadUInt64(address, out var value));
        Assert.Equal(321UL, value);
    }

    [Fact]
    public void FlexibleMappingsAreZeroedOnEveryAllocation()
    {
        var previous = KernelMemoryCompatExports.SetFlexibleBackingForTests(new FlexibleBackingPool(0x4000000, 0x4000000));
        try
        {
            using var test = new BackedKernelMemory();
            var address = test.Flexible(0x8000);
            Assert.True(test.Context.TryWriteUInt64(address, 123));
            Assert.Equal(0, test.Unmap(address, 0x8000));
            Assert.Equal(address, test.Flexible(0x8000, address));
            Assert.True(test.Context.TryReadUInt64(address, out var value));
            Assert.Equal(0UL, value);
        }
        finally
        {
            KernelMemoryCompatExports.SetFlexibleBackingForTests(previous);
        }
    }
}

internal sealed class BackedKernelMemory : IDisposable
{
    public FailingHostViews Host { get; } = new(HostViewMemory.Create());
    public PhysicalVirtualMemory Memory { get; }
    public CpuContext Context { get; }
    public ulong Output { get; private set; }

    public BackedKernelMemory(ulong bytes = 128UL * 1024 * 1024)
    {
        Memory = new PhysicalVirtualMemory(viewHost: Host, backingBytes: bytes);
        Context = new CpuContext(Memory, Generation.Gen5);
        ResetOutput();
    }

    public void ResetOutput() => Output = Memory.AllocateAt(0, 0x4000, false);

    public void Allocate(ulong start, ulong size)
    {
        Context[CpuRegister.Rdi] = start;
        Context[CpuRegister.Rsi] = start + size;
        Context[CpuRegister.Rdx] = size;
        Context[CpuRegister.Rcx] = 0x4000;
        Context[CpuRegister.R8] = 0;
        Context[CpuRegister.R9] = Output;
        Assert.Equal(0, KernelMemoryCompatExports.KernelAllocateDirectMemory(Context));
        Assert.True(Context.TryReadUInt64(Output, out var result));
        Assert.Equal(start, result);
    }

    public int MapResult(ulong offset, ulong size, ulong address = 0)
    {
        Assert.True(Context.TryWriteUInt64(Output, address));
        Context[CpuRegister.Rdi] = Output;
        Context[CpuRegister.Rsi] = size;
        Context[CpuRegister.Rdx] = 0x33;
        Context[CpuRegister.Rcx] = address == 0 ? 0UL : 0x10UL;
        Context[CpuRegister.R8] = offset;
        Context[CpuRegister.R9] = 0;
        return KernelMemoryCompatExports.KernelMapDirectMemory(Context);
    }

    public ulong Map(ulong offset, ulong size, ulong address = 0)
    {
        Assert.Equal(0, MapResult(offset, size, address));
        Assert.True(Context.TryReadUInt64(Output, out var result));
        return result;
    }

    public ulong Reserve(ulong size, ulong address = 0)
    {
        Assert.True(Context.TryWriteUInt64(Output, address));
        Context[CpuRegister.Rdi] = Output;
        Context[CpuRegister.Rsi] = size;
        Context[CpuRegister.Rdx] = address == 0 ? 0UL : 0x10UL;
        Context[CpuRegister.Rcx] = 0;
        Assert.Equal(0, KernelRuntimeCompatExports.KernelReserveVirtualRange(Context));
        Assert.True(Context.TryReadUInt64(Output, out var result));
        return result;
    }

    public ulong Flexible(ulong size, ulong address = 0)
    {
        Assert.True(Context.TryWriteUInt64(Output, address));
        Context[CpuRegister.Rdi] = Output;
        Context[CpuRegister.Rsi] = size;
        Context[CpuRegister.Rdx] = 0x33;
        Context[CpuRegister.Rcx] = address == 0 ? 0UL : 0x10UL;
        Assert.Equal(0, KernelMemoryCompatExports.KernelMapFlexibleMemory(Context));
        Assert.True(Context.TryReadUInt64(Output, out var result));
        return result;
    }

    public int Unmap(ulong address, ulong size)
    {
        Context[CpuRegister.Rdi] = address;
        Context[CpuRegister.Rsi] = size;
        return KernelMemoryCompatExports.KernelMunmap(Context);
    }

    public int Release(ulong offset, ulong size)
    {
        Context[CpuRegister.Rdi] = offset;
        Context[CpuRegister.Rsi] = size;
        return KernelMemoryCompatExports.KernelCheckedReleaseDirectMemory(Context);
    }

    public (ulong Start, ulong End) Query(ulong address)
    {
        Context[CpuRegister.Rdi] = address;
        Context[CpuRegister.Rsi] = 0;
        Context[CpuRegister.Rdx] = Output + 0x100;
        Context[CpuRegister.Rcx] = 0x48;
        Assert.Equal(0, KernelMemoryCompatExports.KernelVirtualQuery(Context));
        Assert.True(Context.TryReadUInt64(Output + 0x100, out var start));
        Assert.True(Context.TryReadUInt64(Output + 0x108, out var end));
        return (start, end);
    }

    public uint QueryStateFlags(ulong address)
    {
        Context[CpuRegister.Rdi] = address;
        Context[CpuRegister.Rsi] = 0;
        Context[CpuRegister.Rdx] = Output + 0x100;
        Context[CpuRegister.Rcx] = 0x48;
        Assert.Equal(0, KernelMemoryCompatExports.KernelVirtualQuery(Context));
        Assert.True(Context.TryReadUInt32(Output + 0x120, out var stateFlags));
        return stateFlags;
    }

    public void Dispose()
    {
        KernelMemoryCompatExports.ResetBackingMappings(Memory);
        Memory.Dispose();
    }
}
