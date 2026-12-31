// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE;
using SharpEmu.HLE.GpuMemory;
using Xunit;

namespace SharpEmu.Libs.Tests.Memory.GpuMemory;

[Collection(GpuMemoryStateCollection.Name)]
public sealed class GuestContentWatchTests : IDisposable
{
    private const GuestPageProtection ReadWrite = GuestPageProtection.Read | GuestPageProtection.Write;
    private const ulong Mapping = 0x10000;
    private const ulong MappingBytes = 0x10000;

    private readonly Action<string> _previousFatal = PageGuard.OnFatal;
    private readonly List<string> _fatals = new();
    private readonly RecordingAddressSpace _space = new();
    private readonly GuestGpuMemory _memory;

    public GuestContentWatchTests()
    {
        PageGuard.OnFatal = _fatals.Add;
        _memory = new GuestGpuMemory(_space);
        _memory.Register(Mapping, MappingBytes, ReadWrite);
    }

    public void Dispose()
    {
        _memory.Dispose();
        PageGuard.OnFatal = _previousFatal;
        Assert.Empty(_fatals);
    }

    private GuestContentWatch Watch(ulong address, ulong size) => Assert.IsType<GuestContentWatch>(_memory.WatchContents(address, size));

    [Fact]
    public void AStoreEndsTheWatchAndOpensAllItsPages()
    {
        var watch = Watch(Mapping + 0x100, 0x1800);
        Assert.True(watch.Holds);
        Assert.Equal((Mapping, 0x2000UL, GuestPageProtection.Read), _space.Protects[^1]);

        Assert.True(_memory.TryResolveFault(FaultKind.Write, Mapping + 0x1FF8));

        Assert.False(watch.Holds);
        Assert.Equal((Mapping, 0x2000UL, ReadWrite), _space.Protects[^1]);
        Assert.True(Watch(Mapping + 0x100, 0x1800).Holds);
        Assert.False(watch.Holds);
    }

    [Fact]
    public void AStoreBesideTheWatchedPagesLeavesIt()
    {
        var watch = Watch(Mapping + 0x1000, 0x1000);

        Assert.False(_memory.TryResolveFault(FaultKind.Write, Mapping + 0x2000));
        _memory.MarkCpuWrite(Mapping + 0xFF8, 8);
        _memory.NoteEmulatorWrite(Mapping + 0x2000, 0x100);

        Assert.True(watch.Holds);
    }

    [Fact]
    public void EveryWriteTheEmulatorReportsEndsTheWatch()
    {
        Action<ulong, ulong>[] writes =
        [
            (address, size) => _memory.MarkCpuWrite(address, size),
            _memory.MarkCpuWriteLanded,
            _memory.PrepareEmulatorWrite,
            _memory.NoteEmulatorWrite,
            (address, size) => _memory.BeginManagedWrite(address, size).Dispose(),
            (address, size) => _memory.BeginManagedWrite(address, size, emulatorWrite: true).Dispose(),
            (address, size) => _memory.Register(address & ~0x3FFFUL, 0x4000, ReadWrite),
            (address, size) => _memory.NoteStack(7, address, size),
        ];
        foreach (var write in writes)
        {
            _memory.NoteStackReleased(7);
            var watch = Watch(Mapping + 0x4000, 0x3000);
            write(Mapping + 0x5010, 0x20);
            Assert.False(watch.Holds);
        }
    }

    [Fact]
    public void AnUnmapEndsTheWatchAndItsPagesCannotBeWatchedAgain()
    {
        var watch = Watch(Mapping + 0x3000, 0x2000);

        _memory.Unregister(Mapping + 0x4000, 0x4000);

        Assert.False(watch.Holds);
        Assert.Null(_memory.WatchContents(Mapping + 0x4000, 0x1000));
        Assert.Null(_memory.WatchContents(Mapping + 0x3000, 0x2000));
        Assert.True(Watch(Mapping + 0x3000, 0x1000).Holds);
    }

    [Fact]
    public void OnlyMappedMemoryIsWatched()
    {
        Assert.Null(_memory.WatchContents(Mapping, 0));
        Assert.Null(_memory.WatchContents(Mapping - 0x1000, 0x2000));
        Assert.Null(_memory.WatchContents(Mapping + MappingBytes - 0x10, 0x20));
        Assert.Null(_memory.WatchContents(ulong.MaxValue - 8, 0x20));
        Assert.True(Watch(Mapping, MappingBytes).Holds);
    }

    [Fact]
    public void AStackIsNotWatched()
    {
        _memory.NoteStack(3, Mapping + 0x2000, 0x1000);

        Assert.Null(_memory.WatchContents(Mapping + 0x1000, 0x3000));

        _memory.NoteStackReleased(3);
        Assert.True(Watch(Mapping + 0x1000, 0x3000).Holds);
    }

    [Fact]
    public void EqualRangesShareOneWatchUntilItEnds()
    {
        var first = Watch(Mapping + 0x10, 0x800);
        Assert.Same(first, Watch(Mapping + 0x20, 0x900));
        Assert.NotSame(first, Watch(Mapping + 0x10, 0x1800));

        _memory.MarkCpuWrite(Mapping, 8);

        Assert.NotSame(first, Watch(Mapping + 0x10, 0x800));
    }

    [Fact]
    public void AWatchAcrossTrackedBlocksEndsWithAStoreToEither()
    {
        const ulong block = TrackerLayout.BlockBytes;
        _memory.Register(3 * block, 2 * block, ReadWrite);
        foreach (var store in new[] { 4 * block - 8, 4 * block + 8 })
        {
            var watch = Watch(4 * block - 0x1000, 0x2000);
            Assert.True(_memory.TryResolveFault(FaultKind.Write, store));
            Assert.False(watch.Holds);
        }
    }

    [Fact]
    public void PagesTakeALimitedNumberOfWatches()
    {
        var refused = new List<(ulong Address, ulong Size)>();
        for (var pages = 1UL; pages <= 16; pages++)
            for (var first = 0UL; first + pages <= 16; first++)
                if (_memory.WatchContents(Mapping + first * 0x1000, pages * 0x1000) is null)
                    refused.Add((Mapping + first * 0x1000, pages * 0x1000));

        Assert.NotEmpty(refused);
        for (var page = 0UL; page < 16; page++)
            Assert.InRange(int.Parse(_memory.Pages.DescribeWatchers(Mapping + page * 0x1000).Split('=')[^1]), 1, GuestContentWatches.MaxOverlaps);

        _memory.MarkCpuWrite(Mapping, MappingBytes);

        Assert.All(refused.Take(GuestContentWatches.MaxOverlaps), range => Assert.True(Watch(range.Address, range.Size).Holds));
    }
}
