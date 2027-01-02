// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Core.Memory;
using SharpEmu.HLE;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.HLE.Host;
using SharpEmu.Libs.Tests.Memory.HostViews;
using Xunit;

namespace SharpEmu.Libs.Tests.Memory.GpuMemory;

// The tracker over real host memory: host protection is read back with the platform query.
[Collection(GpuMemoryStateCollection.Name)]
public sealed class GuestPageTrackerTests : IDisposable
{
    private const ulong Page = TrackerLayout.PageBytes;
    private const ulong Region = TrackerLayout.BlockBytes;
    private const GuestPageProtection Read = GuestPageProtection.Read;
    private const GuestPageProtection ReadWrite = GuestPageProtection.Read | GuestPageProtection.Write;

    private sealed class TrackerFatalException(string message) : Exception(message);

    // Forwards to the real address space and records every protection call.
    private sealed class LoggingSpace(PhysicalVirtualMemory memory) : IGuestAddressSpace
    {
        public List<(ulong Address, ulong Size, GuestPageProtection Protection)> Protects { get; } = new();
        public ulong? FailGpuProtectionAt { get; set; }
        public Action? BeforeProtect { get; set; }

        public bool TryProtect(ulong address, ulong size, GuestPageProtection protection)
        {
            BeforeProtect?.Invoke();
            if (FailGpuProtectionAt == address && protection == GuestPageProtection.None)
            {
                FailGpuProtectionAt = null;
                throw new InvalidOperationException("ownership publication");
            }
            lock (Protects)
            {
                Protects.Add((address, size, protection));
            }

            return memory.TryProtect(address, size, protection);
        }

        public ulong AllocateAt(ulong desiredAddress, ulong size, bool executable = true, bool allowAlternative = true) =>
            memory.AllocateAt(desiredAddress, size, executable, allowAlternative);

        public bool TryBackFixedRange(ulong address, ulong size, bool executable) => memory.TryBackFixedRange(address, size, executable);

        public bool TryAllocateAtOrAbove(ulong desiredAddress, ulong size, bool executable, ulong alignment, out ulong actualAddress) =>
            memory.TryAllocateAtOrAbove(desiredAddress, size, executable, alignment, out actualAddress);

        public bool TryEnsureRangeCommitted(ulong address, ulong size) => memory.TryEnsureRangeCommitted(address, size);

        public bool TryAllocateGuestMemory(ulong size, ulong alignment, out ulong address) => memory.TryAllocateGuestMemory(size, alignment, out address);

        public bool TryFreeGuestMemory(ulong address) => memory.TryFreeGuestMemory(address);
    }

    private readonly Action<string> _previousFatal = PageGuard.OnFatal;
    private readonly IHostMemory _host = HostViewTestSupport.PlatformMemory;
    private readonly PhysicalVirtualMemory _memory;
    private readonly LoggingSpace _space;
    private readonly GuestGpuMemory _gpu;
    private readonly GuestPageTracker _tracker;

    public GuestPageTrackerTests()
    {
        PageGuard.OnFatal = message => throw new TrackerFatalException(message);
        _memory = new PhysicalVirtualMemory(hostMemory: _host);
        _space = new LoggingSpace(_memory);
        _gpu = new GuestGpuMemory(_space);
        _tracker = new GuestPageTracker(_gpu.Pages);
    }

    public void Dispose()
    {
        try
        {
            _gpu.Dispose();
        }
        finally
        {
            try { _memory.Dispose(); }
            finally { PageGuard.OnFatal = _previousFatal; }
        }
    }

    [NativePageProtectionFact]
    public void DeviceAddressPublicationOnlyReturnsCleanIntersectingBytes()
    {
        var address = AllocateAligned(4 * Page, Region);
        _tracker.ForEachUploadRange(address, 4 * Page, false, (_, _) => { }, () => { });
        _tracker.MarkCpuDirtyPages(address + Page, 4);
        var runs = new List<GuestSpan>();
        _tracker.MarkGpuDirtyUnlessCpuDirty(address + 4, 4 * Page - 8, runs);
        Assert.Equal(new GuestSpan[] { new(address + 4, Page - 4), new(address + 2 * Page, 2 * Page - 4) }, runs);
        Assert.True(_tracker.HasCpuDirtyPages(address + Page, 4));
        Assert.False(_tracker.HasGpuDirtyPages(address + Page, 4));
        _tracker.ClearGpuDirtyPages(address, 4 * Page);
        _tracker.UntrackMemory(address, 4 * Page);
        Release(address, 4 * Page);
    }

    [NativePageProtectionFact]
    public void QueriesDoNotRequireMappedOwnership()
    {
        const ulong address = 0x2_0300_0000;

        Assert.Equal(0ul, _tracker.CountCpuWriteHotBytes(address, Page));
        Assert.False(_tracker.HasRegion(address, Page));
        Assert.True(_tracker.HasCpuDirtyPages(address, Page));
        Assert.False(_tracker.HasGpuDirtyPages(address, Page));
        Assert.True(_tracker.HasRegion(address, Page));
        Assert.False(_tracker.HasRegion(address + Region, Page));
    }

    [NativePageProtectionFact]
    public void ConcurrentRegionPublicationKeepsInitialCpuOwnership()
    {
        var address = Allocate(1);
        var results = 0;
        using var start = new ManualResetEventSlim();
        var threads = new[] { Query(), Query() };
        foreach (var thread in threads)
        {
            thread.Start();
        }

        start.Set();
        foreach (var thread in threads)
        {
            thread.Join();
        }

        _tracker.UntrackMemory(address, Page);
        Release(address, Page);
        Assert.Equal(2, results);

        Thread Query() => new(() =>
        {
            start.Wait();
            if (_tracker.HasCpuDirtyPages(address, Page))
            {
                Interlocked.Increment(ref results);
            }
        });
    }

    [NativePageProtectionFact]
    public void CpuDirtyUploadArmsWriteProtectionAndExplicitDirtinessReleasesIt()
    {
        var address = Allocate(2);
        Assert.True(_tracker.HasCpuDirtyPages(address + 16, 32));

        var ranges = 0;
        var uploaded = false;
        _tracker.ForEachUploadRange(address + 16, 32, false, (uploadAddress, uploadSize) =>
        {
            Assert.Equal(address, uploadAddress);
            Assert.Equal(Page, uploadSize);
            ranges++;
        }, () => uploaded = true);

        Assert.Equal(1, ranges);
        Assert.True(uploaded);
        Assert.False(_tracker.HasCpuDirtyPages(address, Page));
        Assert.Equal(HostPageProtection.ReadOnly, Protection(address));

        _tracker.MarkCpuDirtyPages(address + 16, 32);
        Assert.True(_tracker.HasCpuDirtyPages(address, Page));
        Assert.True(IsWritable(address));

        _tracker.UntrackMemory(address, Page * 2);
        Release(address, Page * 2);
    }

    [NativePageProtectionFact]
    public void ADirtyRunExtendsAroundTheRequestWithinTheBoundsAndTheBudget()
    {
        var address = Allocate(8);
        Assert.True(_tracker.HasCpuDirtyPages(address, Page * 8));
        _tracker.ForEachUploadRange(address + Page * 6, Page * 2, false, NoRange, NoUpload, preserveCpuWriteHotPages: false);

        Assert.Equal((address, Page * 6), _tracker.ExtendCpuDirtyRun(address + Page * 2, Page, address, address + Page * 8, false, 64));
        Assert.Equal((address + Page, Page * 5), _tracker.ExtendCpuDirtyRun(address + Page * 2, Page, address + Page, address + Page * 8, false, 64));
        Assert.Equal((address, Page * 3), _tracker.ExtendCpuDirtyRun(address + Page * 2, Page, address, address + Page * 8, false, 2));
        Assert.Equal((address + Page * 7, Page), _tracker.ExtendCpuDirtyRun(address + Page * 7, Page, address + Page * 6, address + Page * 8, false, 64));

        _space.BeforeProtect = () =>
        {
            Assert.False(_tracker.IsCpuWriteHotRange(address, Page));
            Assert.Equal((address, Page * 7), _tracker.ExtendCpuDirtyRun(address, Page, address, address + Page * 8, true, 64));
        };
        _tracker.MarkCpuDirtyPages(address + Page * 6, Page);
        _space.BeforeProtect = null;

        _tracker.UntrackMemory(address, Page * 8);
        Release(address, Page * 8);
    }

    [NativePageProtectionFact]
    public void LockFreeCpuDirtyQueryAgreesWithTheLockedQuery()
    {
        var address = Allocate(2);
        Assert.True(_tracker.MayHaveCpuDirtyPages(address, Page * 2));

        _tracker.ForEachUploadRange(address, Page * 2, false, NoRange, NoUpload, preserveCpuWriteHotPages: false);
        Assert.False(_tracker.HasCpuDirtyPages(address, Page * 2));
        Assert.False(_tracker.MayHaveCpuDirtyPages(address, Page * 2));

        _tracker.MarkCpuDirtyPages(address + Page + 16, 32);
        Assert.False(_tracker.MayHaveCpuDirtyPages(address, Page));
        Assert.True(_tracker.MayHaveCpuDirtyPages(address, Page * 2));
        Assert.True(_tracker.MayHaveCpuDirtyPages(address + Page + 64, 4));

        _tracker.UntrackMemory(address, Page * 2);
        Release(address, Page * 2);
    }

    // The lock-free block summary must agree with the precise page masks through every
    // CPU-dirty transition: upload, explicit mark, write-fault invalidation and GPU writes.
    [NativePageProtectionFact]
    public void CpuDirtySummaryFollowsEveryTransitionOfTheBlock()
    {
        var address = AllocateAligned(Region, Region);
        Assert.True(_tracker.HasCpuDirtyPages(address, Region));

        _tracker.ForEachUploadRange(address, Region, false, NoRange, NoUpload, preserveCpuWriteHotPages: false);
        Assert.False(_tracker.HasCpuDirtyPages(address, Region));
        Assert.False(_tracker.HasCpuDirtyPages(address + Region / 2, Page));

        _tracker.MarkCpuDirtyPages(address + Page * 3, 8);
        Assert.True(_tracker.HasCpuDirtyPages(address, Region));
        Assert.True(_tracker.HasCpuDirtyPages(address + Page * 3, Page));
        // A clean page inside a block that has a dirty page takes the precise path.
        Assert.False(_tracker.HasCpuDirtyPages(address + Page * 9, Page));

        _tracker.ForEachUploadRange(address, Region, false, NoRange, NoUpload, preserveCpuWriteHotPages: false);
        Assert.False(_tracker.HasCpuDirtyPages(address, Region));

        Assert.True(_tracker.InvalidateRegion(address + Page * 5, 4, () => { }));
        Assert.True(_tracker.HasCpuDirtyPages(address + Page * 5, Page));

        _tracker.ForEachUploadRange(address, Region, false, NoRange, NoUpload, preserveCpuWriteHotPages: false);
        _tracker.ForEachUploadRange(address + Page, Page, true, NoRange, NoUpload);
        Assert.False(_tracker.HasCpuDirtyPages(address, Region));
        Assert.True(_tracker.HasGpuDirtyPages(address + Page, Page));
        _tracker.ForEachDownloadRange(address + Page, Page, clear: true, null, NoRange);

        _tracker.UntrackMemory(address, Region);
        Assert.True(_tracker.HasCpuDirtyPages(address, Region));
        Release(address, Region);
    }

    // The lock-free query over several blocks: clean blocks pass on their summary bits, a dirty page in any one block is
    // found, and a block without a region (here the last block of the summary word below) is never known clean.
    [NativePageProtectionFact]
    public void LockFreeCpuDirtyQuerySpansBlocksAndSummaryWords()
    {
        var address = AllocateAligned(Region * 3, Region * 64);
        _tracker.ForEachUploadRange(address, Region * 3, false, NoRange, NoUpload, preserveCpuWriteHotPages: false);
        Assert.False(_tracker.MayHaveCpuDirtyPages(address, Region * 3));
        Assert.True(_tracker.MayHaveCpuDirtyPages(address - Region + Page, Region));

        _tracker.MarkCpuDirtyPages(address + Region * 2 + Page * 7, 8);
        Assert.True(_tracker.MayHaveCpuDirtyPages(address, Region * 3));
        Assert.False(_tracker.MayHaveCpuDirtyPages(address, Region * 2));
        Assert.False(_tracker.MayHaveCpuDirtyPages(address + Region * 2, Page * 7));
        Assert.True(_tracker.MayHaveCpuDirtyPages(address + Region, Region + Page * 8));

        _tracker.ForEachUploadRange(address, Region * 3, false, NoRange, NoUpload, preserveCpuWriteHotPages: false);
        _tracker.MarkCpuDirtyPages(address + 16, 8);
        Assert.True(_tracker.MayHaveCpuDirtyPages(address, Region * 3));
        Assert.False(_tracker.MayHaveCpuDirtyPages(address + Page, Region * 3 - Page));

        _tracker.UntrackMemory(address, Region * 3);
        Release(address, Region * 3);
    }

    [NativePageProtectionFact]
    public void PossiblyCpuDirtyRangesSkipOnlyBlocksKnownClean()
    {
        var address = AllocateAligned(Region * 3, Region);
        List<(ulong Address, ulong Size)> Runs(ulong start, ulong size)
        {
            var runs = new List<(ulong Address, ulong Size)>();
            _tracker.ForEachPossiblyCpuDirtyRange(start, size, (runAddress, runSize) => runs.Add((runAddress, runSize)));
            return runs;
        }

        // Blocks without a region start all dirty.
        Assert.Equal([(address, Region * 3)], Runs(address, Region * 3));

        _tracker.ForEachUploadRange(address, Region * 3, false, NoRange, NoUpload, preserveCpuWriteHotPages: false);
        Assert.Empty(Runs(address, Region * 3));

        _tracker.MarkCpuDirtyPages(address + Region + Page * 2, 8);
        Assert.Equal([(address + Region, Region)], Runs(address, Region * 3));
        // A run is clipped to the requested range.
        Assert.Equal([(address + Region + Page, Region - Page)], Runs(address + Region + Page, Region * 2 - Page));

        _tracker.MarkCpuDirtyPages(address + Region * 2, 8);
        Assert.Equal([(address + Region, Region * 2)], Runs(address, Region * 3));

        _tracker.ForEachUploadRange(address, Region * 3, false, NoRange, NoUpload, preserveCpuWriteHotPages: false);
        Assert.Empty(Runs(address, Region * 3));
        _tracker.UntrackMemory(address, Region * 3);
        Release(address, Region * 3);
    }

    [NativePageProtectionFact]
    public void PossiblyCpuDirtyRangesCrossSummaryWords()
    {
        var address = AllocateAligned(Region * 2, Region * 64);
        List<(ulong Address, ulong Size)> Runs(ulong start, ulong size)
        {
            var runs = new List<(ulong Address, ulong Size)>();
            _tracker.ForEachPossiblyCpuDirtyRange(start, size, (runAddress, runSize) => runs.Add((runAddress, runSize)));
            return runs;
        }

        _tracker.ForEachUploadRange(address, Region * 2, false, NoRange, NoUpload, preserveCpuWriteHotPages: false);
        Assert.Equal([(address - Region * 2 + Page, Region * 2 - Page)], Runs(address - Region * 2 + Page, Region * 4 - Page * 2));

        _tracker.MarkCpuDirtyPages(address + Region + Page, 8);
        Assert.Equal([(address - Region * 2, Region * 2), (address + Region, Region - Page)], Runs(address - Region * 2, Region * 4 - Page));
        Assert.Equal([(address + Region, Region)], Runs(address, Region * 2));
        Assert.Equal([(address + Region, Region * 64)], Runs(address, Region * 65));

        _tracker.ForEachUploadRange(address, Region * 2, false, NoRange, NoUpload, preserveCpuWriteHotPages: false);
        Assert.Empty(Runs(address, Region * 2));
        Assert.Equal([(address + Region * 2, Region * 63)], Runs(address, Region * 65));
        _tracker.UntrackMemory(address, Region * 2);
        Release(address, Region * 2);
    }

    [NativePageProtectionFact]
    public void TheCoveredPageRunWalkVisitsTheDirtyPagesTheCoverageHolds()
    {
        const ulong size = Region * 6;
        var address = AllocateAligned(size, Region);
        GuestSpan[] spans =
        [
            new(address + Page, Page * 3),
            new(address + Page * 8, Region - Page * 8),
            new(address + Region, Region * 2 + Page),
            new(address + Region * 3 + Page * 4, Page),
            new(address + Region * 3 + Page * 9, Page * 2),
            new(address + Region * 4 + Page, Region + Page * 5),
        ];
        var plan = GuestPageTracker.PlanSweep(spans);
        Assert.NotNull(plan);
        var covered = new List<(ulong Address, ulong Size)>
        {
            (address + Page * 2, Page * 4),
            (address + Page * 8, Page * 8),
            (address + Region - Page * 2, Page * 4),
            (address + Region * 3, Page * 16),
            (address + Region * 4 + Page * 3, Region),
        };
        var coverage = new PageCoverage();
        foreach (var (start, bytes) in covered)
        {
            coverage.Set(start, bytes, covered: true);
        }

        List<(ulong Page, int Span)> Walk()
        {
            var pages = new List<(ulong Page, int Span)>();
            var epoch = _tracker.CpuDirtyEpoch;
            _tracker.ForEachCoveredCpuDirtyPageRun(plan, coverage, (runAddress, runSize) =>
            {
                var span = Array.FindIndex(spans, candidate => runAddress >= candidate.Address && runAddress < candidate.End);
                Assert.True(span >= 0);
                Assert.True(runAddress >= spans[span].Address && runAddress + runSize <= spans[span].End);
                for (var page = runAddress; page < runAddress + runSize; page += Page)
                {
                    pages.Add((page, span));
                }
            });
            plan.SweptEpoch = epoch;
            return pages;
        }

        List<(ulong Page, int Span)> Expected()
        {
            var pages = new List<(ulong Page, int Span)>();
            for (var page = address; page < address + size; page += Page)
            {
                var span = Array.FindIndex(spans, candidate => page >= candidate.Address && page < candidate.End);
                if (span >= 0 && covered.Any(range => page >= range.Address && page < range.Address + range.Size) &&
                    _tracker.MayHaveCpuDirtyPages(page, Page))
                {
                    pages.Add((page, span));
                }
            }

            return pages;
        }

        // No block has a region yet, so every covered page inside a span is visited.
        Assert.NotEmpty(Expected());
        Assert.Equal(Expected(), Walk());

        _tracker.ForEachUploadRange(address, size, false, NoRange, NoUpload, preserveCpuWriteHotPages: false);
        Assert.Empty(Walk());
        Assert.Empty(Walk());

        // A covered page in a span, an uncovered page, and a covered page outside every span.
        _tracker.MarkCpuDirtyPages(address + Page * 9, 8);
        _tracker.MarkCpuDirtyPages(address + Page * 6, 8);
        _tracker.MarkCpuDirtyPages(address + Page * 5, 8);
        _tracker.MarkCpuDirtyPages(address + Region * 4 + Page * 4, 8);
        Assert.Equal([(address + Page * 9, 1), (address + Region * 4 + Page * 4, 5)], Walk());
        Assert.Equal(Expected(), Walk());

        _tracker.ForEachUploadRange(address, size, false, NoRange, NoUpload, preserveCpuWriteHotPages: false);
        Assert.Empty(Walk());

        // A block found clean is looked at again once one of its pages turns dirty.
        _tracker.MarkCpuDirtyPages(address + Region * 5 + Page * 2, 8);
        Assert.Equal([(address + Region * 5 + Page * 2, 5)], Walk());

        // A dirty page the coverage does not hold is skipped until the coverage gains it.
        _tracker.ForEachUploadRange(address, size, false, NoRange, NoUpload, preserveCpuWriteHotPages: false);
        _tracker.MarkCpuDirtyPages(address + Region * 5 + Page * 4, 8);
        Assert.Empty(Walk());
        coverage.Set(address + Region * 5 + Page * 4, Page, covered: true);
        _tracker.NoteCovered(address + Region * 5 + Page * 4, Page);
        covered.Add((address + Region * 5 + Page * 4, Page));
        Assert.Equal([(address + Region * 5 + Page * 4, 5)], Walk());
        Assert.Equal(Expected(), Walk());
        coverage.Set(address + Region * 5 + Page * 4, Page, covered: false);
        Assert.Empty(Walk());

        Assert.True(coverage.Complete);
        coverage.Set(TrackerLayout.SpaceBytes, Page, covered: true);
        Assert.False(coverage.Complete);
        _tracker.UntrackMemory(address, size);
        Release(address, size);
    }

    // Before each write a sweep has found the block clean. One that sees the write's epoch and an old clean bit would keep it so.
    [Fact]
    public async Task AWriteNotedDuringASweepIsFoundByItOrTheNext()
    {
        const ulong address = 0x10_0000_0000;
        var tracker = new GuestPageTracker(new PageGuard(new RecordingAddressSpace()));
        var coverage = new PageCoverage();
        coverage.Set(address, Page, covered: true);
        var plan = GuestPageTracker.PlanSweep([new(address, Region)])!;
        tracker.MarkCpuDirtyPages(address, Region);
        long sweeps = 0, taken = 0, done = 0;
        var sweeper = Task.Factory.StartNew(() =>
        {
            for (; Volatile.Read(ref done) == 0; Volatile.Write(ref sweeps, sweeps + 1))
            {
                var epoch = tracker.CpuDirtyEpoch;
                tracker.ForEachCoveredCpuDirtyPageRun(plan, coverage, (_, _) => Volatile.Write(ref taken, taken + 1));
                plan.SweptEpoch = epoch;
            }
        }, TaskCreationOptions.LongRunning);
        var found = SpinWait.SpinUntil(() => Volatile.Read(ref taken) == 1, 5000);
        for (var write = 1; found && write <= 20_000; write++)
        {
            tracker.NoteCovered(address, Page);
            var before = Volatile.Read(ref sweeps);
            found = SpinWait.SpinUntil(() => Volatile.Read(ref sweeps) > before + 1, 5000);
            tracker.MarkCpuDirtyPages(address, 8);
            found = found && SpinWait.SpinUntil(() => Volatile.Read(ref taken) > write, 5000);
        }

        Volatile.Write(ref done, 1);
        await sweeper;
        Assert.True(found);
    }

    [NativePageProtectionFact]
    public void ASweepFindsTheDirtyPagesOfMappingsThatLieFarApart()
    {
        var low = AllocateAligned(Region * 2, Region);
        Assert.True(_memory.TryAllocateAtOrAbove(0x20_0000_0000, Region, executable: false, Region, out var high));
        _gpu.Register(high, Region, ReadWrite);
        var plan = GuestPageTracker.PlanSweep([new(low, Page * 2), new(low + Region, Page), new(high + Page, Page * 2)]);
        Assert.NotNull(plan);
        var coverage = new PageCoverage();
        coverage.Set(low, Region * 2, covered: true);
        coverage.Set(high, Region, covered: true);
        var runs = new List<(ulong Address, ulong Size)>();
        void Sweep() => _tracker.ForEachCoveredCpuDirtyPageRun(plan, coverage, (address, size) => runs.Add((address, size)));

        Sweep();
        Assert.Equal([(low, Page * 2), (low + Region, Page), (high + Page, Page * 2)], runs);
        runs.Clear();
        _tracker.MarkCpuDirtyPages(high + Page * 2, 8);
        Sweep();
        Assert.Equal([(high + Page * 2, Page)], runs);

        _tracker.UntrackMemory(low, Region * 2);
        _tracker.UntrackMemory(high, Region);
        Release(low, Region * 2);
        Release(high, Region);
    }

    [NativePageProtectionFact]
    public void RangesClearedTogetherChangeTheAccessOfTheirBlockOnce()
    {
        var address = AllocateAligned(Region * 2, Region);
        _tracker.ForEachUploadRange(address, Region * 2, false, NoRange, NoUpload, preserveCpuWriteHotPages: false);
        _tracker.MarkGpuDirtyPages(address, Region * 2);
        ResetLog();

        _tracker.ClearGpuDirtyPages([new(address, Page), new(address + Page, Page * 2), new(address + Region - Page, Page * 2)]);

        Assert.Equal([(address, Page * 3, Read), (address + Region - Page, Page, Read), (address + Region, Page, Read)], _space.Protects);
        Assert.False(_tracker.HasGpuDirtyPages(address, Page * 3));
        Assert.True(_tracker.HasGpuDirtyPages(address + Page * 3, Page));
        Assert.False(_tracker.HasGpuDirtyPages(address + Region - Page, Page * 2));
        Assert.True(_tracker.HasGpuDirtyPages(address + Region + Page, Page));

        _tracker.ClearGpuDirtyPages(address, Region * 2);
        _tracker.UntrackMemory(address, Region * 2);
        Release(address, Region * 2);
    }

    [Fact]
    public void ASweepPlanNeedsSortedDisjointSpansInsideTheTrackedSpace()
    {
        Assert.NotNull(GuestPageTracker.PlanSweep([]));
        Assert.NotNull(GuestPageTracker.PlanSweep([new GuestSpan(Region, Page), new GuestSpan(Region + Page, Page)]));
        Assert.Null(GuestPageTracker.PlanSweep([new GuestSpan(Region * 2, Page), new GuestSpan(Region, Page)]));
        Assert.Null(GuestPageTracker.PlanSweep([new GuestSpan(Region, Page * 2), new GuestSpan(Region + Page, Page)]));
        Assert.Null(GuestPageTracker.PlanSweep([new GuestSpan(Region, 0)]));
        Assert.Null(GuestPageTracker.PlanSweep([new GuestSpan(TrackerLayout.SpaceBytes, Page)]));
    }

    [NativePageProtectionFact]
    public void RangeInvalidationBatchesOwnershipTransferAcrossRegions()
    {
        const ulong size = Region * 2;
        var address = AllocateAligned(size, Region);
        _tracker.ForEachUploadRange(address, size, true, NoRange, NoUpload);
        Assert.True(_tracker.HasGpuDirtyPages(address, size));
        Assert.False(IsWritable(address));

        var flushes = 0;
        _tracker.InvalidateRegion(address + 16, size - 32, () =>
        {
            flushes++;
            _tracker.ForEachDownloadRange(address + 16, size - 32, clear: true, null, NoRange);
            _tracker.MarkCpuDirtyPages(address + 16, size - 32);
        });

        Assert.Equal(1, flushes);
        Assert.False(_tracker.HasGpuDirtyPages(address, size));
        Assert.True(_tracker.HasCpuDirtyPages(address, size));
        Assert.True(IsWritable(address));
        Assert.True(IsWritable(address + size - 1));

        _tracker.InvalidateRegion(address + 16, size - 32, () => flushes++);
        Assert.Equal(1, flushes);

        _tracker.UntrackMemory(address, size);
        Release(address, size);
    }

    [NativePageProtectionFact]
    public void InvalidationAcceptsANewGenerationOfGpuOwnership()
    {
        var address = Allocate(1);
        _tracker.ForEachUploadRange(address, Page, true, NoRange, NoUpload);
        Assert.True(_tracker.HasGpuDirtyPages(address, Page));
        Assert.False(_tracker.HasCpuDirtyPages(address, Page));

        var flushes = 0;
        var uploads = 0;
        using var reacquire = new SemaphoreSlim(0);
        using var reacquired = new SemaphoreSlim(0);
        var publisher = new Thread(() =>
        {
            reacquire.Wait();
            _tracker.ForEachUploadRange(address + 16, 32, true, (_, _) => uploads++, NoUpload);
            reacquired.Release();
        });
        publisher.Start();
        _tracker.InvalidateRegion(address + 16, 32, () =>
        {
            flushes++;
            _tracker.ForEachDownloadRange(address + 16, 32, clear: true, null, NoRange);
            _tracker.MarkCpuDirtyPages(address + 16, 32);
            reacquire.Release();
            reacquired.Wait();
        });
        publisher.Join();

        Assert.Equal(1, flushes);
        Assert.Equal(1, uploads);
        Assert.True(_tracker.HasGpuDirtyPages(address, Page));
        Assert.False(_tracker.HasCpuDirtyPages(address, Page));
        Assert.False(IsWritable(address));

        _tracker.ClearGpuDirtyPages(address, Page);
        _tracker.MarkCpuDirtyPages(address, Page);
        _tracker.UntrackMemory(address, Page);
        Release(address, Page);
    }

    [NativePageProtectionFact]
    public void GpuDirtyBitsStayInsideTheRequestedRange()
    {
        var address = Allocate(2);
        _tracker.ForEachUploadRange(address, Page, true, NoRange, NoUpload);

        Assert.True(_tracker.HasGpuDirtyPages(address, Page));
        Assert.False(_tracker.HasGpuDirtyPages(address + Page, Page));
        Assert.Equal(HostPageProtection.NoAccess, Protection(address));

        _tracker.ClearGpuDirtyPages(address, Page);
        Assert.False(_tracker.HasGpuDirtyPages(address, Page));
        Assert.Equal(HostPageProtection.ReadOnly, Protection(address));

        _tracker.MarkCpuDirtyPages(address, Page);
        _tracker.UntrackMemory(address, Page * 2);
        Release(address, Page * 2);
    }

    [NativePageProtectionFact]
    public void ExactDirtyIntervalsShareOneTrackerPage()
    {
        var address = Allocate(1);
        _tracker.ForEachUploadRange(address, Page, false, NoRange, NoUpload);
        var exactDirty = new SpanSet();
        exactDirty.Add(address + 64, 16);
        exactDirty.Add(address + 192, 32);

        ResetLog();
        _tracker.MarkGpuDirtyPages(address + 64, 16);
        _tracker.MarkGpuDirtyPages(address + 192, 32);
        Assert.Single(_space.Protects);
        Assert.True(_tracker.HasGpuDirtyPages(address, Page));
        Assert.Equal(HostPageProtection.NoAccess, Protection(address));

        exactDirty.Remove(address + 64, 16);
        if (!exactDirty.Overlaps(address, Page))
        {
            _tracker.ClearGpuDirtyPages(address, Page);
        }

        Assert.Single(_space.Protects);
        Assert.True(_tracker.HasGpuDirtyPages(address, Page));
        Assert.Equal(HostPageProtection.NoAccess, Protection(address));

        exactDirty.Remove(address + 192, 32);
        if (!exactDirty.Overlaps(address, Page))
        {
            _tracker.ClearGpuDirtyPages(address, Page);
        }

        Assert.Equal(2, _space.Protects.Count);
        Assert.False(_tracker.HasGpuDirtyPages(address, Page));
        Assert.Equal(HostPageProtection.ReadOnly, Protection(address));

        _tracker.UntrackMemory(address, Page);
        Release(address, Page);
    }

    [NativePageProtectionFact]
    public void DownloadsMirrorTheProtectionOfEachSide()
    {
        var address = Allocate(4);
        _tracker.ForEachUploadRange(address, Page * 4, false, NoRange, NoUpload);
        _tracker.MarkGpuDirtyPages(address + 16, 32);
        _tracker.MarkGpuDirtyPages(address + Page * 2 + 16, 32);

        var visited = new List<(ulong Address, ulong Size)>();
        ResetLog();
        _tracker.ForEachDownloadRange(address, Page * 3, clear: false, null, (rangeAddress, rangeSize) => visited.Add((rangeAddress, rangeSize)));
        Assert.Equal(new[] { (address, Page), (address + Page * 2, Page) }, visited);
        Assert.Empty(_space.Protects);
        Assert.True(_tracker.HasGpuDirtyPages(address, Page * 3));

        visited.Clear();
        _tracker.ForEachDownloadRange(address + 16, 32, clear: true, null, (rangeAddress, rangeSize) => visited.Add((rangeAddress, rangeSize)));
        Assert.Equal(new[] { (address, Page) }, visited);
        Assert.Equal(new[] { (address, Page, Read) }, _space.Protects);
        Assert.False(_tracker.HasGpuDirtyPages(address, Page));
        Assert.True(_tracker.HasGpuDirtyPages(address + Page * 2, Page));
        Assert.Equal(HostPageProtection.ReadOnly, Protection(address));
        Assert.Equal(HostPageProtection.NoAccess, Protection(address + Page * 2));

        visited.Clear();
        ResetLog();
        _tracker.ForEachDownloadRange(address + 16, 32, clear: true, null, (rangeAddress, rangeSize) => visited.Add((rangeAddress, rangeSize)));
        Assert.Empty(visited);
        Assert.Empty(_space.Protects);
        Assert.True(_tracker.HasGpuDirtyPages(address + Page * 2, Page));

        _tracker.ClearGpuDirtyPages(address, Page * 3);
        Assert.False(_tracker.HasGpuDirtyPages(address, Page * 3));
        Assert.Equal(HostPageProtection.ReadOnly, Protection(address + Page * 2));

        ResetLog();
        _tracker.MarkCpuDirtyPages(address + 16, 32);
        Assert.Equal(new[] { (address, Page, ReadWrite) }, _space.Protects);
        Assert.True(IsWritable(address));
        Assert.False(IsWritable(address + Page));

        _tracker.UntrackMemory(address, Page * 4);
        Release(address, Page * 4);
    }

    [NativePageProtectionFact]
    public void CrossRegionUploadClearsAndProtectsBothRegions()
    {
        var address = AllocateAligned(Region * 2, Region);
        var boundary = address + Region;
        var ranges = 0;
        _tracker.ForEachUploadRange(boundary - Page, Page * 2, false, (_, _) => ranges++, NoUpload);

        Assert.Equal(2, ranges);
        Assert.False(_tracker.HasCpuDirtyPages(boundary - Page, Page * 2));
        Assert.False(IsWritable(boundary - Page));
        Assert.False(IsWritable(boundary));

        _tracker.MarkCpuDirtyPages(boundary - Page, Page * 2);
        _tracker.UntrackMemory(address, Region * 2);
        Release(address, Region * 2);
    }

    [NativePageProtectionFact]
    public void UploadDoesNotSerializeADisjointRegion()
    {
        var address = AllocateAligned(Region * 2, Region);
        var secondRegion = address + Region;
        Assert.True(_tracker.HasCpuDirtyPages(address, Page));
        Assert.True(_tracker.HasCpuDirtyPages(secondRegion, Page));

        using var uploadEntered = new SemaphoreSlim(0);
        using var finishUpload = new SemaphoreSlim(0);
        using var queryFinished = new SemaphoreSlim(0);
        var queryResult = false;
        var uploader = new Thread(() => _tracker.ForEachUploadRange(address, Page, true, NoRange, () =>
        {
            uploadEntered.Release();
            finishUpload.Wait();
        }));
        uploader.Start();
        uploadEntered.Wait();
        var query = new Thread(() =>
        {
            queryResult = _tracker.HasCpuDirtyPages(secondRegion, Page);
            queryFinished.Release();
        });
        query.Start();

        var completedWhileUploadBlocked = queryFinished.Wait(TimeSpan.FromSeconds(5));
        finishUpload.Release();
        uploader.Join();
        query.Join();

        _tracker.ClearGpuDirtyPages(address, Page);
        _tracker.MarkCpuDirtyPages(address, Page);
        _tracker.UntrackMemory(address, Region * 2);
        Release(address, Region * 2);
        Assert.True(completedWhileUploadBlocked);
        Assert.True(queryResult);
    }

    [NativePageProtectionFact]
    public void DownloadDoesNotSerializeADisjointRegion()
    {
        var address = AllocateAligned(Region * 2, Region);
        var secondRegion = address + Region;
        _tracker.ForEachUploadRange(address, Page, true, NoRange, NoUpload);
        _tracker.ForEachUploadRange(secondRegion, Page, false, NoRange, NoUpload);

        using var downloadEntered = new SemaphoreSlim(0);
        using var finishDownload = new SemaphoreSlim(0);
        using var mutationFinished = new SemaphoreSlim(0);
        var downloader = new Thread(() => _tracker.ForEachDownloadRange(address, Page, clear: false, null, (_, _) =>
        {
            downloadEntered.Release();
            finishDownload.Wait();
        }));
        downloader.Start();
        downloadEntered.Wait();
        var mutation = new Thread(() =>
        {
            _tracker.MarkGpuDirtyPages(secondRegion, Page);
            mutationFinished.Release();
        });
        mutation.Start();

        var completedWhileDownloadBlocked = mutationFinished.Wait(TimeSpan.FromSeconds(5));
        finishDownload.Release();
        downloader.Join();
        mutation.Join();

        var bothGpuOwned = _tracker.HasGpuDirtyPages(address, Page) && _tracker.HasGpuDirtyPages(secondRegion, Page);
        _tracker.ClearGpuDirtyPages(address, Page);
        _tracker.ClearGpuDirtyPages(secondRegion, Page);
        _tracker.MarkCpuDirtyPages(address, Page);
        _tracker.MarkCpuDirtyPages(secondRegion, Page);
        _tracker.UntrackMemory(address, Region * 2);
        Release(address, Region * 2);
        Assert.True(completedWhileDownloadBlocked);
        Assert.True(bothGpuOwned);
    }

    [NativePageProtectionFact]
    public void GpuUnmarkUsesOneRegionMaskPerRegion()
    {
        var address = AllocateAligned(Region * 2, Region);
        var sparseBegin = address + Page;
        _tracker.ForEachUploadRange(sparseBegin, Page * 3, false, NoRange, NoUpload);
        _tracker.MarkGpuDirtyPages(sparseBegin, Page);
        _tracker.MarkGpuDirtyPages(sparseBegin + Page * 2, Page);

        ResetLog();
        _tracker.ClearGpuDirtyPages(sparseBegin, Page * 3);
        Assert.Equal(new[] { (sparseBegin, Page * 3, Read) }, _space.Protects);
        Assert.False(_tracker.HasGpuDirtyPages(sparseBegin, Page * 3));
        Assert.Equal(HostPageProtection.ReadOnly, Protection(sparseBegin));
        Assert.Equal(HostPageProtection.ReadOnly, Protection(sparseBegin + Page));
        Assert.Equal(HostPageProtection.ReadOnly, Protection(sparseBegin + Page * 2));

        ResetLog();
        _tracker.ClearGpuDirtyPages(sparseBegin, Page * 3);
        Assert.Empty(_space.Protects);

        var boundary = address + Region;
        var crossBegin = boundary - Page;
        _tracker.ForEachUploadRange(crossBegin, Page * 2, false, NoRange, NoUpload);
        _tracker.MarkGpuDirtyPages(crossBegin, Page * 2);
        ResetLog();
        _tracker.ClearGpuDirtyPages(crossBegin, Page * 2);
        Assert.Equal(new[] { (crossBegin, Page, Read), (boundary, Page, Read) }, _space.Protects);
        Assert.False(_tracker.HasGpuDirtyPages(crossBegin, Page * 2));

        _tracker.UntrackMemory(address, Region * 2);
        Release(address, Region * 2);
    }

    [NativePageProtectionFact]
    public void FullRegionGpuUnmarkUsesOneProtectionRequest()
    {
        var address = AllocateAligned(Region, Region);
        _tracker.ForEachUploadRange(address, Region, false, NoRange, NoUpload);
        _tracker.MarkGpuDirtyPages(address, Region);
        Assert.True(_tracker.HasGpuDirtyPages(address, Region));
        Assert.Equal(HostPageProtection.NoAccess, Protection(address));
        Assert.Equal(HostPageProtection.NoAccess, Protection(address + Region - Page));

        ResetLog();
        _tracker.ClearGpuDirtyPages(address, Region);
        Assert.Equal(new[] { (address, Region, Read) }, _space.Protects);
        Assert.False(_tracker.HasGpuDirtyPages(address, Region));
        Assert.Equal(HostPageProtection.ReadOnly, Protection(address));
        Assert.Equal(HostPageProtection.ReadOnly, Protection(address + Region - Page));

        _tracker.UntrackMemory(address, Region);
        Release(address, Region);
    }

    [NativePageProtectionFact]
    public void AGivenBackPageStaysClosedUntilItIsReadOrWritten()
    {
        var address = Allocate(4);
        _tracker.ForEachUploadRange(address, Page * 4, true, NoRange, NoUpload);
        ResetLog();
        _tracker.GiveBackGpuPages(address, Page * 4);
        Assert.False(_tracker.HasGpuDirtyPages(address, Page * 4));
        _tracker.MarkGpuDirtyPages(address, Page * 4);
        _tracker.GiveBackGpuPages(address, Page * 4);
        Assert.Empty(_space.Protects);

        _tracker.OpenForReads(address, Page);
        Assert.Equal([(address, Page, Read)], _space.Protects);
        ResetLog();
        _tracker.MarkCpuDirtyPages(address + Page, Page);
        Assert.Equal([(address + Page, Page, ReadWrite)], _space.Protects);
        ResetLog();
        // The other pages of the region stay as they are when one of them changes hands.
        _tracker.MarkGpuDirtyPages(address + Page * 2, Page);
        _tracker.ClearGpuDirtyPages(address + Page * 2, Page);
        Assert.Equal([(address + Page * 2, Page, Read)], _space.Protects);
        Assert.Equal(HostPageProtection.NoAccess, Protection(address + Page * 3));
        _tracker.UntrackMemory(address, Page * 4);
        Assert.True(IsWritable(address) && IsWritable(address + Page * 3));
        Release(address, Page * 4);
    }

    [NativePageProtectionFact]
    public void ExplicitCpuDirtinessOnGpuDirtyMemoryIsFatal()
    {
        var address = Allocate(1);
        _tracker.ForEachUploadRange(address, Page, true, NoRange, NoUpload);

        var fatal = Assert.Throws<TrackerFatalException>(() => _tracker.MarkCpuDirtyPages(address, Page));
        Assert.Equal("Cannot mark GPU-dirty pages as CPU-dirty.", fatal.Message);

        _tracker.ClearGpuDirtyPages(address, Page);
        _tracker.MarkCpuDirtyPages(address, Page);
        _tracker.UntrackMemory(address, Page);
        Release(address, Page);
    }

    [NativePageProtectionFact]
    public void CleanUploadStillRunsCallbackAndTransfersWritableOwnership()
    {
        var address = Allocate(1);
        _tracker.ForEachUploadRange(address, Page, false, NoRange, NoUpload);
        var callbacks = 0;
        var ranges = 0;
        _tracker.ForEachUploadRange(address, Page, false, (_, _) => ranges++, () => callbacks++);
        Assert.False(_tracker.HasGpuDirtyPages(address, Page));
        _tracker.ForEachUploadRange(address, Page, true, (_, _) => ranges++, () => callbacks++);
        Assert.Equal(0, ranges);
        Assert.Equal(2, callbacks);
        Assert.True(_tracker.HasGpuDirtyPages(address, Page));
        Assert.False(_tracker.HasCpuDirtyPages(address, Page));

        _tracker.ClearGpuDirtyPages(address, Page);
        _tracker.UntrackMemory(address, Page);
        Release(address, Page);
    }

    [NativePageProtectionFact]
    public void AWrittenUploadLeavesBlocksTheGpuOwnsAloneAndStillMarksTheRest()
    {
        var address = AllocateAligned(Region * 2, Region);
        var range = Region + Page * 4;
        Assert.False(_tracker.IsGpuOwned(address, range));
        _tracker.ForEachUploadRange(address, range, true, NoRange, NoUpload);
        Assert.True(_tracker.IsGpuOwned(address, range));
        Assert.False(_tracker.IsGpuOwned(address, range + Page));

        // Nothing is reported or re-marked while the GPU owns every page.
        var ranges = 0;
        var callbacks = 0;
        ResetLog();
        _tracker.ForEachUploadRange(address, range, true, (_, _) => ranges++, () => callbacks++);
        Assert.Equal(0, ranges);
        Assert.Equal(1, callbacks);
        Assert.Empty(_space.Protects);

        // One page of the second block goes back to the CPU and is written there: only that
        // block is walked again, the page is uploaded and the GPU owns the range once more.
        var returned = address + Region + Page;
        _tracker.ClearGpuDirtyPages(returned, Page);
        Assert.False(_tracker.IsGpuOwned(address, range));
        _tracker.MarkCpuDirtyPages(returned, Page);
        var uploaded = new List<(ulong Address, ulong Size)>();
        _tracker.ForEachUploadRange(address, range, true, (start, bytes) => uploaded.Add((start, bytes)), NoUpload);
        Assert.Equal([(returned, Page)], uploaded);
        Assert.True(_tracker.IsGpuOwned(address, range));
        Assert.False(_tracker.HasCpuDirtyPages(address, range));

        _tracker.ClearGpuDirtyPages(address, Region * 2);
        _tracker.UntrackMemory(address, Region * 2);
        Release(address, Region * 2);
    }

    [NativePageProtectionFact]
    public void RepeatedCpuWritesKeepReadOnlyHotPagesWritableAndDirty()
    {
        var address = Allocate(1);
        _tracker.ForEachUploadRange(address, Page, false, NoRange, NoUpload);
        _tracker.MarkCpuDirtyPages(address, Page);
        Assert.False(_tracker.IsCpuWriteHotRange(address, Page));

        _tracker.ForEachUploadRange(address, Page, false, NoRange, NoUpload);
        _tracker.MarkCpuDirtyPages(address, Page);
        Assert.True(_tracker.IsCpuWriteHotRange(address, Page));
        Assert.Equal(Page, _tracker.CountCpuWriteHotBytes(address, Page));
        Assert.Equal(123ul, _tracker.CountCpuWriteHotBytes(address + 7, 123));

        var uploads = 0;
        _tracker.ForEachUploadRange(address, Page, false, (_, _) => uploads++, NoUpload);
        _tracker.ForEachUploadRange(address, Page, false, (_, _) => uploads++, NoUpload);
        Assert.Equal(2, uploads);
        Assert.True(_tracker.HasCpuDirtyPages(address, Page));
        Assert.True(IsWritable(address));

        _tracker.ForEachUploadRange(address, Page, true, (_, _) => uploads++, NoUpload);
        Assert.Equal(3, uploads);
        Assert.False(_tracker.IsCpuWriteHotRange(address, Page));
        Assert.False(_tracker.HasCpuDirtyPages(address, Page));
        Assert.Equal(0ul, _tracker.CountCpuWriteHotBytes(address, Page));
        Assert.True(_tracker.HasGpuDirtyPages(address, Page));

        _tracker.ClearGpuDirtyPages(address, Page);
        _tracker.UntrackMemory(address, Page);
        Release(address, Page);
    }

    [NativePageProtectionTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void TrackedReadOnlyUploadRearmsHotPagesAndRetriesFailures(bool failUpload)
    {
        var address = Allocate(1);
        _tracker.ForEachUploadRange(address, Page, false, NoRange, NoUpload);
        _tracker.MarkCpuDirtyPages(address, Page);
        _tracker.ForEachUploadRange(address, Page, false, NoRange, NoUpload);
        _tracker.MarkCpuDirtyPages(address, Page);
        Assert.True(_tracker.IsCpuWriteHotRange(address, Page));

        if (failUpload)
        {
            Assert.Throws<InvalidOperationException>(() => _tracker.ForEachUploadRange(
                address, Page, false, NoRange, () => throw new InvalidOperationException(),
                preserveCpuWriteHotPages: false));
            Assert.True(_tracker.HasCpuDirtyPages(address, Page));
            Assert.True(IsWritable(address));
        }

        var uploads = 0;
        for (var repeat = 0; repeat < 3; repeat++)
            _tracker.ForEachUploadRange(address, Page, false, (_, _) => uploads++, NoUpload,
                preserveCpuWriteHotPages: false);
        Assert.Equal(1, uploads);
        Assert.False(_tracker.HasCpuDirtyPages(address, Page));
        Assert.False(_tracker.HasGpuDirtyPages(address, Page));
        Assert.False(IsWritable(address));
        Assert.True(_tracker.IsCpuWriteHotRange(address, Page));

        _tracker.MarkCpuDirtyPages(address, Page);
        _tracker.ForEachUploadRange(address, Page, false, (_, _) => uploads++, NoUpload,
            preserveCpuWriteHotPages: false);
        Assert.Equal(2, uploads);
        Assert.False(IsWritable(address));

        _tracker.UntrackMemory(address, Page);
        Release(address, Page);
    }

    [NativePageProtectionFact]
    public void ReadOnlyUploadClearsColdPagesAndPreservesHotPages()
    {
        var address = Allocate(2);
        _tracker.ForEachUploadRange(address, Page * 2, false, NoRange, NoUpload);
        _tracker.MarkCpuDirtyPages(address, Page);
        _tracker.ForEachUploadRange(address, Page, false, NoRange, NoUpload);
        _tracker.MarkCpuDirtyPages(address, Page);

        var uploads = new List<(ulong Address, ulong Size)>();
        _tracker.ForEachUploadRange(address, Page * 2, false, (rangeAddress, rangeSize) => uploads.Add((rangeAddress, rangeSize)), NoUpload);
        Assert.Single(uploads);
        Assert.Equal((address, Page), uploads[0]);
        Assert.True(_tracker.HasCpuDirtyPages(address, Page));
        Assert.False(_tracker.HasCpuDirtyPages(address + Page, Page));
        Assert.Equal(Page, _tracker.CountCpuWriteHotBytes(address, Page * 2));
        Assert.Equal(7ul, _tracker.CountCpuWriteHotBytes(address + Page - 7, 14));
        Assert.True(IsWritable(address));
        Assert.False(IsWritable(address + Page));

        _tracker.UntrackMemory(address, Page * 2);
        Release(address, Page * 2);
    }

    [NativePageProtectionFact]
    public void ReenteringTheTrackerFromAnUploadCallbackIsFatal()
    {
        var address = Allocate(1);

        var fatal = Assert.Throws<TrackerFatalException>(() =>
            _tracker.ForEachUploadRange(address, Page, false, NoRange, () => _tracker.HasCpuDirtyPages(address, Page)));
        Assert.Equal("Cannot enter the memory tracker from its upload callback.", fatal.Message);

        _tracker.MarkCpuDirtyPages(address, Page);
        _tracker.UntrackMemory(address, Page);
        Release(address, Page);
    }

    [NativePageProtectionFact]
    public void NestedTrackerUploadKeepsSeparateRollbackStorage()
    {
        using var inner = new GuestPageTrackerTests();
        var address = Allocate(1);
        var innerAddress = inner.Allocate(1);

        Assert.Throws<InvalidOperationException>(() => _tracker.ForEachUploadRange(
            address, Page, true, NoRange, () =>
            {
                inner._tracker.ForEachUploadRange(innerAddress, Page, true, NoRange, NoUpload);
                throw new InvalidOperationException("outer upload");
            }));

        Assert.True(_tracker.HasCpuDirtyPages(address, Page));
        Assert.False(_tracker.HasGpuDirtyPages(address, Page));
        Assert.True(IsWritable(address));
        Assert.False(inner._tracker.HasCpuDirtyPages(innerAddress, Page));
        Assert.True(inner._tracker.HasGpuDirtyPages(innerAddress, Page));
        _tracker.ForEachUploadRange(address, Page, true, NoRange, NoUpload);
        Assert.True(_tracker.HasGpuDirtyPages(address, Page));

        _tracker.ClearGpuDirtyPages(address, Page);
        _tracker.MarkCpuDirtyPages(address, Page);
        _tracker.UntrackMemory(address, Page);
        Release(address, Page);
        inner._tracker.ClearGpuDirtyPages(innerAddress, Page);
        inner._tracker.MarkCpuDirtyPages(innerAddress, Page);
        inner._tracker.UntrackMemory(innerAddress, Page);
        inner.Release(innerAddress, Page);
    }

    [NativePageProtectionTheory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public void FailedUploadReturnsTheRunsToTheCpuAndReleasesEveryLock(bool isWritten, bool failInRange)
    {
        var address = AllocateAligned(Region * 2, Region);
        var boundary = address + Region;
        var ranges = 0;

        // The second region has already been cleared when the callback fails.
        var failure = Assert.Throws<InvalidOperationException>(() => _tracker.ForEachUploadRange(
            boundary - Page, Page * 2, isWritten,
            (_, _) =>
            {
                if (failInRange && ++ranges == 2)
                {
                    throw new InvalidOperationException("range");
                }
            },
            () => throw new InvalidOperationException("upload")));
        Assert.Equal(failInRange ? "range" : "upload", failure.Message);

        Assert.True(_tracker.HasCpuDirtyPages(boundary - Page, Page * 2));
        Assert.False(_tracker.HasGpuDirtyPages(boundary - Page, Page * 2));
        Assert.True(IsWritable(boundary - Page));
        Assert.True(IsWritable(boundary));

        // Both region locks are free again: the same thread can upload the range once more.
        var retried = 0;
        _tracker.ForEachUploadRange(boundary - Page, Page * 2, false, (_, _) => retried++, NoUpload);
        Assert.Equal(2, retried);
        _tracker.MarkCpuDirtyPages(boundary - Page, Page * 2);

        _tracker.UntrackMemory(address, Region * 2);
        Release(address, Region * 2);
    }

    [NativePageProtectionFact]
    public void FailedReadOnlyUploadKeepsAnOwnershipInstalledAfterItsLockOpened()
    {
        var address = Allocate(2);
        using var released = new SemaphoreSlim(0);
        using var proceed = new SemaphoreSlim(0);
        var writer = new Thread(() =>
        {
            released.Wait();
            _tracker.ForEachUploadRange(address, Page, true, NoRange, NoUpload);
            proceed.Release();
        });
        writer.Start();

        // The read-only upload has released its region lock when uploadFunc runs; the writer
        // takes only the first of the two cleared pages.
        Assert.Throws<InvalidOperationException>(() => _tracker.ForEachUploadRange(address, Page * 2, false, NoRange, () =>
        {
            released.Release();
            proceed.Wait();
            throw new InvalidOperationException("upload");
        }));
        writer.Join();

        Assert.True(_tracker.HasGpuDirtyPages(address, Page));
        Assert.False(_tracker.HasCpuDirtyPages(address, Page));
        Assert.Equal(HostPageProtection.NoAccess, Protection(address));
        Assert.False(_tracker.HasGpuDirtyPages(address + Page, Page));
        Assert.True(_tracker.HasCpuDirtyPages(address + Page, Page));
        Assert.True(IsWritable(address + Page));

        _tracker.ClearGpuDirtyPages(address, Page);
        _tracker.MarkCpuDirtyPages(address, Page);
        _tracker.UntrackMemory(address, Page * 2);
        Release(address, Page * 2);
    }

    [NativePageProtectionFact]
    public void FailedOwnershipPublicationPreservesReleasedRegionsAndUnlocksTheRest()
    {
        var address = AllocateAligned(Region * 2, Region);
        var boundary = address + Region;
        _space.FailGpuProtectionAt = boundary;
        var failure = Assert.Throws<InvalidOperationException>(() =>
            _tracker.ForEachUploadRange(boundary - Page, Page * 2, true, NoRange, NoUpload));
        Assert.Equal("ownership publication", failure.Message);
        Assert.True(_tracker.HasGpuDirtyPages(boundary - Page, Page));
        Assert.False(_tracker.HasCpuDirtyPages(boundary - Page, Page));
        Assert.False(_tracker.HasGpuDirtyPages(boundary, Page));
        Assert.True(_tracker.HasCpuDirtyPages(boundary, Page));
        Assert.True(IsWritable(boundary));

        _tracker.ClearGpuDirtyPages(boundary - Page, Page);
        _tracker.MarkCpuDirtyPages(boundary - Page, Page);
        var retried = 0;
        _tracker.ForEachUploadRange(boundary - Page, Page * 2, true, (_, _) => retried++, NoUpload);
        Assert.Equal(2, retried);
        _tracker.ClearGpuDirtyPages(boundary - Page, Page * 2);
        _tracker.MarkCpuDirtyPages(boundary - Page, Page * 2);
        _tracker.UntrackMemory(address, Region * 2);
        Release(address, Region * 2);
    }

    [NativePageProtectionFact]
    public void UntrackingGpuDirtyMemoryIsFatal()
    {
        var address = Allocate(1);
        _tracker.ForEachUploadRange(address, Page, true, NoRange, NoUpload);

        var fatal = Assert.Throws<TrackerFatalException>(() => _tracker.UntrackMemory(address, Page));
        Assert.Equal("Cannot remove tracking while the memory is GPU-dirty.", fatal.Message);

        _tracker.ClearGpuDirtyPages(address, Page);
        _tracker.MarkCpuDirtyPages(address, Page);
        _tracker.UntrackMemory(address, Page);
        Release(address, Page);
    }

    [NativePageProtectionFact]
    public void AnEmulatorWriteKeepsTheWriteWatchUntilTheGuestWritesThePage()
    {
        var address = Allocate(2);
        _tracker.ForEachUploadRange(address, Page * 2, false, NoRange, NoUpload, preserveCpuWriteHotPages: false);
        ResetLog();

        Assert.True(_tracker.MarkCpuWriteKeepingProtection(address + 16, 8, out var needsGpuFlush));
        Assert.False(needsGpuFlush);
        Assert.Empty(_space.Protects);
        Assert.True(_tracker.HasCpuDirtyPages(address, Page));
        Assert.True(_tracker.MayHaveCpuDirtyPages(address, Page));
        Assert.False(_tracker.HasCpuDirtyPages(address + Page, Page));
        Assert.Equal(HostPageProtection.ReadOnly, Protection(address));

        Assert.True(_tracker.InvalidateRegion(address + 16, 8, out needsGpuFlush));
        Assert.False(needsGpuFlush);
        Assert.True(IsWritable(address));
        Assert.Equal(HostPageProtection.ReadOnly, Protection(address + Page));

        _tracker.ForEachUploadRange(address, Page * 2, false, NoRange, NoUpload, preserveCpuWriteHotPages: false);
        Assert.Equal(HostPageProtection.ReadOnly, Protection(address));
        ResetLog();
        var ranges = 0;
        Assert.True(_tracker.MarkCpuWriteKeepingProtection(address, Page * 2, out _));
        _tracker.ForEachUploadRange(address, Page * 2, false, (_, _) => ranges++, NoUpload, preserveCpuWriteHotPages: false);
        Assert.Equal(1, ranges);
        Assert.Empty(_space.Protects);
        Assert.False(_tracker.HasCpuDirtyPages(address, Page * 2));

        Assert.True(_tracker.MarkCpuWriteKeepingProtection(address, Page, out _));
        _tracker.UntrackMemory(address, Page * 2);
        Assert.True(IsWritable(address));
        Assert.True(IsWritable(address + Page));
        Release(address, Page * 2);
    }

    [NativePageProtectionFact]
    public void AnEmulatorWriteToAWritablePageLeavesItWritable()
    {
        var address = Allocate(1);
        Assert.True(_tracker.HasCpuDirtyPages(address, Page));
        Assert.True(IsWritable(address));
        ResetLog();

        Assert.True(_tracker.MarkCpuWriteKeepingProtection(address, 8, out _));
        Assert.True(IsWritable(address));
        Assert.Empty(_space.Protects);
        _tracker.UntrackMemory(address, Page);
        Release(address, Page);
    }

    [NativePageProtectionFact]
    public void AnEmulatorWriteOverGpuDataAsksForTheDownloadFirst()
    {
        var address = Allocate(2);
        _tracker.ForEachUploadRange(address, Page, true, NoRange, NoUpload);
        _tracker.ForEachUploadRange(address + Page, Page, false, NoRange, NoUpload, preserveCpuWriteHotPages: false);

        Assert.True(_tracker.MarkCpuWriteKeepingProtection(address, Page * 2, out var needsGpuFlush));
        Assert.True(needsGpuFlush);
        Assert.True(_tracker.HasGpuDirtyPages(address, Page));
        Assert.False(_tracker.HasCpuDirtyPages(address, Page));
        Assert.False(_tracker.MarkCpuWriteKeepingProtection(Region * 7, Page, out needsGpuFlush));
        Assert.False(needsGpuFlush);

        _tracker.ClearGpuDirtyPages(address, Page);
        _tracker.UntrackMemory(address, Page * 2);
        Release(address, Page * 2);
    }

    [NativePageProtectionFact]
    public void TheSweepSeesAnEmulatorWriteToABlockItFoundClean()
    {
        var address = AllocateAligned(Region, Region);
        var plan = GuestPageTracker.PlanSweep([new GuestSpan(address, Region)]);
        Assert.NotNull(plan);
        var coverage = new PageCoverage();
        coverage.Set(address, Region, covered: true);
        _tracker.ForEachUploadRange(address, Region, false, NoRange, NoUpload, preserveCpuWriteHotPages: false);
        var visited = new List<(ulong Address, ulong Size)>();
        _tracker.ForEachCoveredCpuDirtyPageRun(plan, coverage, (runAddress, runSize) => visited.Add((runAddress, runSize)));
        Assert.Empty(visited);

        Assert.True(_tracker.MarkCpuWriteKeepingProtection(address + Page * 7 + 4, 4, out _));
        _tracker.ForEachCoveredCpuDirtyPageRun(plan, coverage, (runAddress, runSize) => visited.Add((runAddress, runSize)));
        Assert.Equal([(address + Page * 7, Page)], visited);

        _tracker.UntrackMemory(address, Region);
        Release(address, Region);
    }

    // The sweep remembers a block it found clean without looking at it again. A write that lands while the sweep decides that
    // must not be forgotten: the next sweep takes its page.
    [NativePageProtectionFact]
    public void AWriteThatRacesTheSweepsCleanCheckIsTakenByTheNextSweep()
    {
        var address = AllocateAligned(Region, Region);
        var plan = GuestPageTracker.PlanSweep([new GuestSpan(address, Region)])!;
        var coverage = new PageCoverage();
        coverage.Set(address, Region, covered: true);
        _tracker.ForEachUploadRange(address, Region, false, NoRange, NoUpload, preserveCpuWriteHotPages: false);
        const int rounds = 5_000;
        using var barrier = new Barrier(2);
        var writer = new Thread(() =>
        {
            for (var round = 0; round < rounds; round++)
            {
                barrier.SignalAndWait();
                Thread.SpinWait(round % 32);
                _tracker.MarkCpuDirtyPages(address + Page * (ulong)(round % 512), 8);
                barrier.SignalAndWait();
            }
        });
        writer.Start();
        var missed = 0;
        for (var round = 0; round < rounds; round++)
        {
            barrier.SignalAndWait();
            var taken = 0;
            _tracker.ForEachCoveredCpuDirtyPageRun(plan, coverage, (_, _) => taken++);
            _tracker.ForEachCoveredCpuDirtyPageRun(plan, coverage, (_, _) => taken++);
            barrier.SignalAndWait();
            _tracker.ForEachCoveredCpuDirtyPageRun(plan, coverage, (_, _) => taken++);
            if (taken != 1) missed++;
        }

        writer.Join();
        Assert.Equal(0, missed);
        Assert.False(_tracker.HasCpuDirtyPages(address, Region));
        _tracker.UntrackMemory(address, Region);
        Release(address, Region);
    }

    [NativePageProtectionFact]
    public void QuietProtectionKeepsDirtyBytesAndBacksOffAfterAnotherWrite()
    {
        var address = AllocateAligned(Region, Region);
        _tracker.PrearmTracking = true;
        _tracker.ForEachUploadRange(address, Page, false, NoRange, NoUpload, preserveCpuWriteHotPages: false);
        _tracker.MarkCpuDirtyPages(address, 8);
        Assert.Equal(1, _tracker.ArmQuietPages(0, 1));
        Assert.True(_tracker.HasCpuDirtyPages(address, Page));
        Assert.False(IsWritable(address));
        _tracker.MarkCpuDirtyPages(address, 8);
        Assert.True(IsWritable(address));
        Assert.Equal(0, _tracker.ArmQuietPages(0, 1));
        _tracker.UntrackMemory(address, Region);
        Release(address, Region);
    }

    // A page the CPU has never stored to between two uploads stays closed, and so does one a shader stored to since.
    [NativePageProtectionFact]
    public void AStoreBehindDirtyPagesOpensAsManyAgainInItsStamp()
    {
        var address = AllocateAligned(Region, Region);
        void Upload() => _tracker.ForEachUploadRange(address, Region, false, NoRange, NoUpload, preserveCpuWriteHotPages: false);
        Upload();
        foreach (var page in Enumerable.Range(0, 64).Where(static page => page != 20))
        {
            _tracker.InvalidateRegion(address + (ulong)page * Page, 8, out _);
            Assert.False(IsWritable(address + (ulong)(page + 1) * Page));
        }

        Upload();
        _tracker.MarkGpuDirtyPages(address + 36 * Page, Page);
        _tracker.ClearGpuDirtyPages(address + 36 * Page, Page);
        foreach (var (page, end) in new[] { (0UL, 1UL), (1UL, 3UL), (3UL, 7UL), (7UL, 15UL), (15UL, 16UL), (16UL, 20UL), (32UL, 33UL), (33UL, 35UL), (35UL, 36UL), (48UL, 49UL) })
        {
            _tracker.InvalidateRegion(address + page * Page, 8, out _);
            Assert.True(IsWritable(address + (end - 1) * Page));
            Assert.False(IsWritable(address + end * Page));
        }

        _tracker.UntrackMemory(address, Region);
        Release(address, Region);
    }

    // One number for each block: its dirty pages, and the block that begins a part. A part is at least 64 pages.
    [NativePageProtectionTheory]
    [InlineData(new[] { 200, 200, 200, 200 }, new ulong[] { 0, 1, 2, 3 })]
    [InlineData(new[] { 10, 10, 10, 1000, 10, 10, 300, 90 }, new ulong[] { 0, 4, 7 })]
    [InlineData(new[] { 700, 20, 20, 20, 20, 20 }, new ulong[] { 0, 1 })]
    [InlineData(new[] { 0, 64, 0, 64 }, new ulong[] { 1, 3 })]
    [InlineData(new[] { 30, 30, 30, 30 }, new ulong[] { 0 })]
    public void ASweepIsCutBetweenBlocksIntoPartsWorthAThread(int[] dirtyPages, ulong[] firstBlocks)
    {
        var size = (ulong)dirtyPages.Length * Region;
        var address = AllocateAligned(size, Region);
        for (var block = 0; block < dirtyPages.Length; block++)
        {
            var start = address + (ulong)block * Region;
            _tracker.ForEachUploadRange(start, Region, false, NoRange, NoUpload, preserveCpuWriteHotPages: false);
            if (dirtyPages[block] != 0) _tracker.MarkCpuDirtyPages(start + Page, (ulong)dirtyPages[block] * Page);
        }

        var coverage = new PageCoverage();
        coverage.Set(address, size, covered: true);
        var parts = new List<ulong>();
        _tracker.FindSweepParts(GuestPageTracker.PlanSweep([new GuestSpan(address, size)])!, coverage, parts);
        Assert.Equal(firstBlocks, parts.Select(block => block - address / Region));
        _tracker.UntrackMemory(address, size);
        Release(address, size);
    }

    // Every block is a part of its own. Without helpers the last one is still open while the first is visited.
    [NativePageProtectionTheory]
    [InlineData(1, true, 0)]
    [InlineData(2, true, 1)]
    [InlineData(GuestPageTracker.SharedSweep.ManyParts - 1, true, 1)]
    [InlineData(GuestPageTracker.SharedSweep.ManyParts, true, 3)]
    [InlineData(GuestPageTracker.SharedSweep.ManyParts - 1, false, 0)]
    [InlineData(GuestPageTracker.SharedSweep.ManyParts, false, 3)]
    public void OnlyABigSweepCallsEveryHelper(int blocks, bool onHelper, int helpers)
    {
        var size = (ulong)blocks * Region;
        var address = AllocateAligned(size, Region);
        var plan = GuestPageTracker.PlanSweep([new GuestSpan(address, size)])!;
        var coverage = new PageCoverage();
        coverage.Set(address, size, covered: true);
        var called = 0;
        var sweep = new GuestPageTracker.SharedSweep(_tracker, 3, (count, asked, work) =>
        {
            called = asked;
            for (var part = 0; part < count; part++) work(part);
            return true;
        });
        var lastIsOpen = new List<bool>();
        sweep.Sweep(plan, coverage, (_, _) => lastIsOpen.Add(IsWritable(address + size - Region)), null, onHelper);

        Assert.Equal(helpers, called);
        Assert.Equal(blocks, lastIsOpen.Count);
        Assert.Equal(helpers == 0 && blocks > 1, lastIsOpen[0]);
        Assert.False(_tracker.HasCpuDirtyPages(address, size));
        _tracker.UntrackMemory(address, size);
        Release(address, size);
    }

    [NativePageProtectionFact]
    public void SplitProtectionReturnsUnvisitedBlocksAfterUploadFailure()
    {
        var address = AllocateAligned(2 * Region, Region);
        var plan = GuestPageTracker.PlanSweep([new GuestSpan(address, 2 * Region)])!;
        var coverage = new PageCoverage();
        coverage.Set(address, 2 * Region, covered: true);
        var sweep = new GuestPageTracker.SharedSweep(_tracker, 1, static (count, _, work) => Parallel.For(0, count, work).IsCompleted);
        var parts = new List<ulong>();
        _tracker.FindSweepParts(plan, coverage, parts);
        Assert.Equal([address / Region, address / Region + 1], parts);
        Assert.Throws<InvalidOperationException>(() => sweep.Sweep(plan, coverage, (_, _) =>
        {
            Assert.False(IsWritable(address + Region));
            throw new InvalidOperationException("upload failed");
        }, null, onHelper: true));
        Assert.True(_tracker.HasCpuDirtyPages(address, Region));
        Assert.True(_tracker.HasCpuDirtyPages(address + Region, Region));
        _tracker.UntrackMemory(address, 2 * Region);
        Release(address, 2 * Region);
    }

    [NativePageProtectionFact]
    public void TheSweepTakesTheDirtyPagesOfABlockAndProtectsThemBeforeItVisitsThem()
    {
        var address = AllocateAligned(Region, Region);
        var plan = GuestPageTracker.PlanSweep([new GuestSpan(address, Page * 64)]);
        Assert.NotNull(plan);
        var coverage = new PageCoverage();
        coverage.Set(address, Page * 32, covered: true);
        coverage.Set(address + Page * 40, Page * 32, covered: true);
        _tracker.ForEachUploadRange(address, Region, false, NoRange, NoUpload, preserveCpuWriteHotPages: false);
        foreach (var page in new ulong[] { 1, 5, 9, 33, 41, 50, 70 })
        {
            _tracker.MarkCpuDirtyPages(address + Page * page, 8);
        }

        var visited = new List<(ulong Address, ulong Size)>();
        _tracker.ForEachCoveredCpuDirtyPageRun(plan, coverage, (runAddress, runSize) =>
        {
            Assert.False(_tracker.MayHaveCpuDirtyPages(runAddress, runSize));
            Assert.Equal(HostPageProtection.ReadOnly, Protection(runAddress));
            visited.Add((runAddress, runSize));
        });

        Assert.Equal([(address + Page, Page), (address + Page * 5, Page), (address + Page * 9, Page), (address + Page * 41, Page), (address + Page * 50, Page)], visited);
        Assert.True(_tracker.HasCpuDirtyPages(address + Page * 33, Page));
        Assert.True(_tracker.HasCpuDirtyPages(address + Page * 70, Page));
        Assert.True(IsWritable(address + Page * 70));

        _tracker.MarkCpuDirtyPages(address + Page * 5, 8);
        _tracker.MarkCpuDirtyPages(address + Page * 9, 8);
        var calls = 0;
        Assert.Throws<InvalidOperationException>(() => _tracker.ForEachCoveredCpuDirtyPageRun(plan, coverage, (_, _) =>
        {
            if (++calls == 2)
            {
                throw new InvalidOperationException("upload failed");
            }
        }));
        Assert.True(_tracker.HasCpuDirtyPages(address + Page * 5, Page));
        Assert.True(_tracker.HasCpuDirtyPages(address + Page * 9, Page));
        Assert.True(IsWritable(address + Page * 5));
        Assert.True(IsWritable(address + Page * 9));

        _tracker.UntrackMemory(address, Region);
        Release(address, Region);
    }

    [NativePageProtectionFact]
    public void DeferredGpuWriteProtectionAppliesAtTheFlushAndReleasesImmediately()
    {
        var address = Allocate(3);
        _tracker.DefersGpuWriteProtection = true;
        _tracker.ForEachUploadRange(address, Page, true, NoRange, NoUpload);
        _tracker.ForEachUploadRange(address + Page, Page, true, NoRange, NoUpload);
        Assert.True(_tracker.HasGpuDirtyPages(address, Page * 2));
        Assert.Equal(HostPageProtection.ReadOnly, Protection(address));
        Assert.Equal(HostPageProtection.ReadOnly, Protection(address + Page));

        _tracker.ForEachDownloadRange(address + Page, Page, clear: true, null, NoRange);
        Assert.Equal(HostPageProtection.ReadOnly, Protection(address + Page));
        ResetLog();
        _tracker.ApplyPendingGpuProtections();
        Assert.Equal(new[] { (address, Page, GuestPageProtection.None) }, _space.Protects);
        Assert.Equal(HostPageProtection.NoAccess, Protection(address));
        Assert.Equal(HostPageProtection.ReadOnly, Protection(address + Page));
        ResetLog();
        _tracker.ApplyPendingGpuProtections();
        Assert.Empty(_space.Protects);

        _tracker.ClearGpuDirtyPages(address, Page);
        Assert.Equal(HostPageProtection.ReadOnly, Protection(address));
        _tracker.ForEachUploadRange(address + Page * 2, Page, true, NoRange, NoUpload);
        Assert.Equal(HostPageProtection.ReadOnly, Protection(address + Page * 2));
        _tracker.ClearGpuDirtyPages(address + Page * 2, Page);
        _tracker.ForEachUploadRange(address + Page * 2, Page, true, NoRange, NoUpload);
        _tracker.ClearGpuDirtyPages(address + Page * 2, Page);
        _tracker.UntrackMemory(address, Page * 3);
        Assert.True(IsWritable(address));
        Assert.True(IsWritable(address + Page * 2));
        Release(address, Page * 3);
    }

    [NativePageProtectionFact]
    public void UploadOfACleanRangeAllocatesNothingAndStillRunsTheUploadCallback()
    {
        var address = Allocate(2);
        _tracker.ForEachUploadRange(address, Page * 2, false, NoRange, NoUpload, preserveCpuWriteHotPages: false);
        var uploads = 0;
        var ranges = 0;
        Action<ulong, ulong> countRange = (_, _) => ranges++;
        Action countUpload = () => uploads++;

        var allocated = AllocationMeasurement.SteadyState(
            () => _tracker.ForEachUploadRange(address, Page * 2, false, countRange, countUpload),
            () => _tracker.ForEachUploadRange(address, Page * 2, false, countRange, countUpload));

        Assert.Equal(0, allocated);
        Assert.Equal(0, ranges);
        Assert.True(uploads >= 2);
        _tracker.UntrackMemory(address, Page * 2);
        Release(address, Page * 2);
    }

    [NativePageProtectionFact]
    public void UploadOfDirtyPagesAllocatesNothingBeyondTheCallbacks()
    {
        var address = Allocate(2);
        _tracker.ForEachUploadRange(address, Page * 2, false, NoRange, NoUpload, preserveCpuWriteHotPages: false);
        var least = long.MaxValue;
        var ranges = 0;
        Action<ulong, ulong> countRange = (_, _) => ranges++;
        var thread = new Thread(() =>
        {
            for (var round = 0; round < 6; round++)
            {
                _tracker.MarkCpuDirtyPages(address, Page * 2);
                var before = GC.GetAllocatedBytesForCurrentThread();
                _tracker.ForEachUploadRange(address, Page * 2, false, countRange, NoUpload, preserveCpuWriteHotPages: false);
                least = Math.Min(least, GC.GetAllocatedBytesForCurrentThread() - before);
            }
        });
        thread.Start();
        thread.Join();

        Assert.Equal(0, least);
        Assert.Equal(6, ranges);
        Assert.False(_tracker.HasCpuDirtyPages(address, Page * 2));
        _tracker.UntrackMemory(address, Page * 2);
        Release(address, Page * 2);
    }

    private static void NoRange(ulong address, ulong size)
    {
    }

    private static void NoUpload()
    {
    }

    private ulong Allocate(ulong pages) => AllocateAligned(pages * Page, Page);

    // Allocate inside the low 2^40 bytes covered by the tracker.
    private ulong AllocateAligned(ulong size, ulong alignment)
    {
        Assert.True(_memory.TryAllocateAtOrAbove(0x2_0000_0000, size, executable: false, alignment, out var address));
        Assert.True(address % alignment == 0 && address + size < TrackerLayout.SpaceBytes);
        _gpu.Register(address, size, ReadWrite);
        return address;
    }

    private void Release(ulong address, ulong size) => _gpu.Unregister(address, size);

    private HostPageProtection Protection(ulong address)
    {
        Assert.True(_host.Query(address, out var info));
        return info.Protection;
    }

    private bool IsWritable(ulong address) => Protection(address) == HostPageProtection.ReadWrite;

    private void ResetLog()
    {
        lock (_space.Protects)
        {
            _space.Protects.Clear();
        }
    }
}
