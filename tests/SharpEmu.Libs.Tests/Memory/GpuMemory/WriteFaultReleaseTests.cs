// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Diagnostics;
using SharpEmu.HLE;
using SharpEmu.HLE.GpuMemory;
using Xunit;

namespace SharpEmu.Libs.Tests.Memory.GpuMemory;

// The write-fault release changes only one page group and leaves the state of the full mark.
[Collection(GpuMemoryStateCollection.Name)]
public sealed class WriteFaultReleaseTests : IDisposable
{
    private const ulong Page = TrackerLayout.PageBytes;
    private const ulong Block = TrackerLayout.BlockBytes;
    private const int Pages = TrackerLayout.PagesPerBlock;
    private const GuestPageProtection ReadWrite = GuestPageProtection.Read | GuestPageProtection.Write;

    private sealed class FatalException(string message) : Exception(message);

    // Keeps each page's host access as the protection calls leave it.
    private sealed class PageAccessSpace : IGuestAddressSpace
    {
        private readonly int[] _access = Enumerable.Repeat((int)ReadWrite, Pages).ToArray();

        public ulong ProtectionPageSize => Page;

        public GuestPageProtection AccessOf(ulong address) =>
            (GuestPageProtection)Volatile.Read(ref _access[address % Block / Page]);

        public bool TryProtect(ulong address, ulong size, GuestPageProtection protection)
        {
            for (var page = address % Block / Page; page < (address % Block + size) / Page; page++)
                Volatile.Write(ref _access[page], (int)protection);
            return true;
        }

        public ulong AllocateAt(ulong desiredAddress, ulong size, bool executable = true, bool allowAlternative = true) => throw new NotSupportedException();

        public bool TryBackFixedRange(ulong address, ulong size, bool executable) => throw new NotSupportedException();

        public bool TryAllocateAtOrAbove(ulong desiredAddress, ulong size, bool executable, ulong alignment, out ulong actualAddress) => throw new NotSupportedException();

        public bool TryEnsureRangeCommitted(ulong address, ulong size) => throw new NotSupportedException();

        public bool TryAllocateGuestMemory(ulong size, ulong alignment, out ulong address) => throw new NotSupportedException();

        public bool TryFreeGuestMemory(ulong address) => throw new NotSupportedException();
    }

    private sealed class Side
    {
        public readonly PageAccessSpace Space = new();
        public readonly CpuDirtySummary Summary = new();
        public readonly PageGuard Guard;
        public readonly TrackedRegion Region;

        public Side(bool prearm)
        {
            Guard = new PageGuard(Space);
            Region = new TrackedRegion(Guard, Block, Summary, new GuestPageTracker(Guard) { PrearmTracking = prearm, HasUnreportedStores = true });
        }

        public void Upload(ulong address, ulong size, bool preserveHotPages) =>
            Region.ForEachCpuUploadRange(preserveHotPages, address, size, [], static (_, _) => { });
    }

    private readonly Action<string> _previousFatal = PageGuard.OnFatal;

    public WriteFaultReleaseTests() => PageGuard.OnFatal = message => throw new FatalException(message);

    public void Dispose() => PageGuard.OnFatal = _previousFatal;

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(3, true)]
    [InlineData(4, true)]
    public void MarkingOneGroupLeavesTheStateOfTheFullMark(int seed, bool prearm)
    {
        var random = new System.Random(seed);
        var full = new Side(prearm);
        var group = new Side(prearm);
        for (var step = 0; step < 4000; step++)
        {
            // A few pages of three groups, so that the operations meet each other often.
            var start = random.Next(3) * 64 + random.Next(24);
            var end = start + random.Next(1, 9);
            var address = Block + (ulong)start * Page;
            var size = (ulong)(end - start) * Page;
            var gpuOwned = full.Region.IsModified(WriteOrigin.Gpu, address - Block, size);
            switch (random.Next(7))
            {
                case 0 or 1 or 2 when !gpuOwned:
                    full.Region.MarkCpuWrite(address, size);
                    group.Region.BeginCpuWrite(address, size, goesOn: true).Finish();
                    break;
                case 3:
                    var hot = random.Next(2) == 0;
                    full.Upload(address, size, hot);
                    group.Upload(address, size, hot);
                    break;
                case 4 when !gpuOwned:
                    full.Region.MarkCpuWriteKeepingProtection(address, size);
                    group.Region.MarkCpuWriteKeepingProtection(address, size);
                    break;
                case 5 when !full.Region.IsModified(WriteOrigin.Cpu, address - Block, size):
                    var enable = !gpuOwned;
                    full.Region.ChangeState(WriteOrigin.Gpu, enable, address, size);
                    group.Region.ChangeState(WriteOrigin.Gpu, enable, address, size);
                    break;
                case 6:
                    var now = Stopwatch.GetTimestamp();
                    Assert.Equal(full.Region.ArmQuietPages(now, 0), group.Region.ArmQuietPages(now, 0));
                    break;
            }

            for (var page = 0; page < 192; page++)
            {
                var offset = (ulong)page * Page;
                Assert.Equal(StateOf(full, offset), StateOf(group, offset));
            }

            var checkedAt = Stopwatch.GetTimestamp();
            Assert.Equal(full.Region.MayArmQuietPages(checkedAt, 0), group.Region.MayArmQuietPages(checkedAt, 0));
            Assert.Equal(full.Summary.Epoch, group.Summary.Epoch);
            Assert.Equal(full.Summary.IsDirty(1), group.Summary.IsDirty(1));
        }

        static (bool, bool, bool, bool, GuestPageProtection, string) StateOf(Side side, ulong offset) => (
            side.Region.IsModified(WriteOrigin.Cpu, offset, Page), side.Region.IsCpuWritableThroughout(offset, Page),
            side.Region.IsCpuWriteHot(offset, Page), side.Region.CpuDirtiedSince(offset, Page, side.Summary.Epoch - 1),
            side.Space.AccessOf(offset), side.Guard.DescribeWatchers(Block + offset));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void AStoreOnReturnedPagesReleasesBothWatchesAndKeepsTheOldBytesFirst(int count)
    {
        var space = new PageAccessSpace();
        var guard = new PageGuard(space);
        var tracker = new GuestPageTracker(guard);
        var start = Block + 65 * Page;
        var size = (ulong)count * Page;
        tracker.ForEachUploadRange(start, size, true, static (_, _) => { }, static () => { });
        tracker.GiveBackGpuPages(start, size);
        var kept = new List<ulong>();
        tracker.BeforeCpuStore = address =>
        {
            Assert.Equal(GuestPageProtection.None, space.AccessOf(address));
            kept.Add(address);
        };

        Assert.True(tracker.InvalidateRegion(start, size, out var needsGpuFlush, storeFollows: true));
        Assert.False(needsGpuFlush);
        Assert.Equal(count, kept.Count);
        for (var index = 0; index < count; index++)
        {
            var page = start + (ulong)index * Page;
            Assert.Equal(page, kept[index]);
            Assert.Equal(ReadWrite, space.AccessOf(page));
            Assert.Equal("read_watch=0 write_watch=0", guard.DescribeWatchers(page));
        }
    }

    [Fact]
    public void MarkingAGpuOwnedPageOfTheGroupIsFatal()
    {
        var side = new Side(prearm: false);
        side.Upload(Block, 2 * Page, preserveHotPages: false);
        side.Region.ChangeState(WriteOrigin.Gpu, enable: true, Block + Page, Page);
        Assert.Throws<FatalException>(() => side.Region.BeginCpuWrite(Block, 2 * Page, goesOn: true).Finish());
        side.Region.BeginCpuWrite(Block, Page, goesOn: true).Finish();
        Assert.Equal(ReadWrite, side.Space.AccessOf(0));
    }

    // Threads fault on the same few pages while uploads take them back. An upload must find every page it reads read-only.
    [Fact]
    public async Task ConcurrentFaultsNeverLeaveAnUploadedPageWritable()
    {
        const int pages = 96;
        var space = new PageAccessSpace();
        var guard = new PageGuard(space);
        var tracker = new GuestPageTracker(guard);
        Assert.True(tracker.HasCpuDirtyPages(Block, pages * Page));
        var stop = false;
        var writers = Enumerable.Range(0, 3).Select(seed => Task.Factory.StartNew(() =>
        {
            var random = new System.Random(seed);
            while (!Volatile.Read(ref stop))
            {
                var address = Block + (ulong)random.Next(pages) * Page + 8;
                Assert.True(tracker.InvalidateRegion(address, 8, out var needsGpuFlush));
                Assert.False(needsGpuFlush);
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();
        var writable = 0;
        for (var upload = 0; upload < 20_000; upload++)
        {
            tracker.ForEachUploadRange(Block, pages * Page, isWritten: false, (address, size) =>
            {
                for (var page = address; page < address + size; page += Page)
                    if ((space.AccessOf(page) & GuestPageProtection.Write) != 0) writable++;
            }, static () => { }, preserveCpuWriteHotPages: false);
        }

        Volatile.Write(ref stop, true);
        await Task.WhenAll(writers).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(0, writable);
        for (var page = 0UL; page < pages; page++)
        {
            var address = Block + page * Page;
            var dirty = tracker.HasCpuDirtyPages(address, Page);
            Assert.Equal(dirty ? ReadWrite : GuestPageProtection.Read, space.AccessOf(address));
            Assert.Equal($"read_watch=0 write_watch={(dirty ? 0 : 1)}", guard.DescribeWatchers(address));
        }
    }
}
