// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.Buffers;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.Buffers;

public sealed class BackingImportTests
{
    private const ulong MiB = 1024 * 1024;
    private const ulong Piece = 256 * MiB;

    [Fact]
    public void Pieces_AreAlignedTo256MiB_AndTheLastIsClipped()
    {
        const ulong backing = 600 * MiB;
        Assert.Equal(3, BackingPieces.Count(backing));
        Assert.Equal(Piece, BackingPieces.Size(0, backing, 4096));
        Assert.Equal(Piece, BackingPieces.Size(1, backing, 4096));
        Assert.Equal(88 * MiB, BackingPieces.Size(2, backing, 4096));
        Assert.Equal(2 * Piece, BackingPieces.Offset(2));
        Assert.Equal(0UL, BackingPieces.Size(3, backing, 4096));
        Assert.Equal(0UL, BackingPieces.Size(-1, backing, 4096));
    }

    [Fact]
    public void LastPiece_IsRoundedDownToTheImportAlignment()
    {
        // 256 MiB + 10000 bytes: the tail piece must not reach past the backing.
        Assert.Equal(8192UL, BackingPieces.Size(1, Piece + 10000, 4096));
        Assert.Equal(10000UL, BackingPieces.Size(1, Piece + 10000, 1));
    }

    [Theory]
    [InlineData(0UL, 1UL, 0, 0)]
    [InlineData(Piece - 1, 1UL, 0, 0)]
    [InlineData(Piece - 1, 2UL, 0, 1)]
    [InlineData(Piece, 1UL, 1, 1)]
    [InlineData(Piece - 0x4000, 0x8000UL, 0, 1)]
    [InlineData(10 * MiB, 2 * Piece, 0, 2)]
    public void Range_ReturnsEveryPieceItTouches(ulong offset, ulong length, int first, int last)
    {
        Assert.True(BackingPieces.TryGetRange(offset, length, 3 * Piece, out var gotFirst, out var gotLast));
        Assert.Equal((first, last), (gotFirst, gotLast));
    }

    [Fact]
    public void Range_IsClippedToTheBacking_AndRejectsEmptyOrOutsideRanges()
    {
        Assert.True(BackingPieces.TryGetRange(Piece + 1, 10 * Piece, Piece + 100 * MiB, out var first, out var last));
        Assert.Equal((1, 1), (first, last));
        Assert.False(BackingPieces.TryGetRange(0, 0, Piece, out _, out _));
        Assert.False(BackingPieces.TryGetRange(Piece, 4096, Piece, out _, out _));
        Assert.False(BackingPieces.TryGetRange(ulong.MaxValue - 1, 4096, Piece, out _, out _));
    }

    private sealed class FakePiece(ulong size, ulong deviceAddress = 0x1000_0000) : IBackingPiece
    {
        public bool Disposed;

        public ulong DeviceAddress => deviceAddress;

        public ulong Size => size;

        public void Dispose() => Disposed = true;
    }

    private static bool WaitFor(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) return false;
            Thread.Sleep(1);
        }

        return true;
    }

    [Fact]
    public void Worker_ImportsARequestedPieceOnce_AndPublishesItToTheReadyQueue()
    {
        var calls = new List<int>();
        var pieces = new List<FakePiece>();
        using var worker = new BackingImportWorker((int index, out string failure) =>
        {
            failure = string.Empty;
            lock (calls) calls.Add(index);
            var piece = new FakePiece(Piece);
            lock (pieces) pieces.Add(piece);
            return piece;
        });

        for (var repeat = 0; repeat < 5; repeat++)
        {
            worker.Request(3);
        }

        Assert.True(WaitFor(() => worker.PiecesImported == 1));
        worker.Request(3);
        worker.Request(7);
        Assert.True(WaitFor(() => worker.PiecesImported == 2));
        Thread.Sleep(20);
        lock (calls) Assert.Equal([3, 7], calls.OrderBy(static index => index).ToArray());
        Assert.Equal(2 * (long)Piece, worker.BytesImported);
        Assert.Equal(0, worker.FailedImports);
        Assert.True(worker.TryGetPiece(3, out var piece));
        Assert.Equal(Piece, piece.Size);
        Assert.False(worker.TryGetPiece(5, out _));

        var ready = new List<int>();
        while (worker.TryTakeReady(out var index, out _)) ready.Add(index);
        Assert.Equal([3, 7], ready.OrderBy(static index => index).ToArray());
        Assert.False(worker.TryTakeReady(out _, out _));
        Assert.Contains("bda_import pieces=2", worker.Summary());
    }

    [Fact]
    public void Worker_CountsAFailureAndDoesNotRetryIt()
    {
        var attempts = 0;
        using var worker = new BackingImportWorker((int index, out string failure) =>
        {
            Interlocked.Increment(ref attempts);
            failure = "no memory";
            return null;
        });

        worker.Request(1);
        Assert.True(WaitFor(() => worker.FailedImports == 1));
        worker.Request(1);
        Thread.Sleep(30);
        Assert.Equal(1, attempts);
        Assert.Equal(0, worker.PiecesImported);
        Assert.False(worker.TryGetPiece(1, out _));
    }

    [Fact]
    public void Worker_FreesItsPiecesWhenDisposed()
    {
        var piece = new FakePiece(Piece);
        var worker = new BackingImportWorker((int index, out string failure) =>
        {
            failure = string.Empty;
            return piece;
        });
        worker.Request(0);
        Assert.True(WaitFor(() => worker.PiecesImported == 1));
        worker.Dispose();
        Assert.True(piece.Disposed);
        worker.Request(1);
        Assert.False(worker.IsRequested(1));
    }

    private const ulong PageSize = BackingFallback.PageBytes;

    // The device address the fake importer gives piece i: far apart, so an entry names its piece.
    private static ulong PieceAddress(int index) => 0x7000_0000_0000UL + (ulong)index * 0x1_0000_0000UL;

    private static BackingImportWorker PieceWorker(ulong backingSize, List<int>? requested = null) =>
        new((int index, out string failure) =>
        {
            failure = string.Empty;
            if (requested is not null) lock (requested) requested.Add(index);
            return new FakePiece(BackingPieces.Size(index, backingSize, 1), PieceAddress(index));
        });

    // Pumps until the worker imported the given number of pieces and every ready piece was reported.
    private static List<(ulong Address, ulong Length)> PumpUntilImported(BackingFallback fallback, long pieces)
    {
        var refreshed = new List<(ulong, ulong)>();
        Assert.True(WaitFor(() =>
        {
            var imported = fallback.Worker.PiecesImported >= pieces;
            fallback.Pump((address, length) => refreshed.Add((address, length)));
            return imported;
        }));
        return refreshed;
    }

    private static ulong[] Entries(BackingFallback fallback, ulong address, int count)
    {
        var entries = new ulong[count];
        fallback.FillEntries(address, entries, count);
        return entries;
    }

    [Fact]
    public void Fallback_RequestsEveryPieceAMappedRangeCovers_AndReportsEveryChangedRange()
    {
        var registry = new GuestGpuMappingRegistry();
        var requested = new List<int>();
        using var worker = PieceWorker(3 * Piece, requested);
        // A mapping made before the fallback exists is still in the registry's feed.
        registry.Map(0x20_0000_0000, 0x8000, Piece - 0x4000, GpuMappingAccess.Read);
        var fallback = new BackingFallback(registry, worker, 3 * Piece);
        var refreshed = new List<(ulong Address, ulong Length)>();
        Assert.Equal(1, fallback.Pump((address, length) => refreshed.Add((address, length))));
        Assert.Contains((0x20_0000_0000UL, 0x8000UL), refreshed);

        // Each finished piece reports the guest ranges that map it.
        refreshed.AddRange(PumpUntilImported(fallback, 2));
        Assert.Contains((0x20_0000_0000UL, 0x4000UL), refreshed);
        Assert.Contains((0x20_0000_4000UL, 0x4000UL), refreshed);

        registry.Map(0x30_0000_0000, 0x4000, 2 * Piece + 0x10000, GpuMappingAccess.Read | GpuMappingAccess.Write);
        registry.Unmap(0x20_0000_0000, 0x8000);
        refreshed.Clear();
        Assert.Equal(2, fallback.Pump((address, length) => refreshed.Add((address, length))));
        Assert.Contains((0x30_0000_0000UL, 0x4000UL), refreshed);
        Assert.Contains((0x20_0000_0000UL, 0x8000UL), refreshed);
        Assert.True(WaitFor(() => worker.PiecesImported == 3));
        lock (requested) Assert.Equal([0, 1, 2], requested.OrderBy(static index => index).ToArray());
    }

    [Fact]
    public void Fallback_DoesNotImportAMappingWithoutGpuAccess()
    {
        var registry = new GuestGpuMappingRegistry();
        var requested = new List<int>();
        using var worker = PieceWorker(Piece, requested);
        registry.Map(0x20_0000_0000, 0x4000, 0, GpuMappingAccess.None);
        var fallback = new BackingFallback(registry, worker, Piece);
        fallback.Pump(static (_, _) => { });
        Thread.Sleep(30);
        lock (requested) Assert.Empty(requested);
        Assert.Equal([0UL], Entries(fallback, 0x20_0000_0000, 1));
    }

    [Fact]
    public void Fallback_EntryIsTheImportedPieceAtThePageBackingOffset()
    {
        var registry = new GuestGpuMappingRegistry();
        using var worker = PieceWorker(2 * Piece);
        var fallback = new BackingFallback(registry, worker, 2 * Piece);
        registry.Map(0x20_0000_0000, 2 * PageSize, Piece + 0x8000, GpuMappingAccess.Read);

        // Until the piece is imported the page has no entry, and the page after the mapping never has one.
        Assert.Equal([0UL, 0UL, 0UL], Entries(fallback, 0x20_0000_0000, 3));
        PumpUntilImported(fallback, 1);
        Assert.Equal([PieceAddress(1) + 0x8000, PieceAddress(1) + 0x8000 + PageSize, 0UL], Entries(fallback, 0x20_0000_0000, 3));
    }

    [Fact]
    public void Fallback_AliasesOfOneBackingOffsetShareTheirEntry()
    {
        var registry = new GuestGpuMappingRegistry();
        using var worker = PieceWorker(Piece);
        var fallback = new BackingFallback(registry, worker, Piece);
        registry.Map(0x20_0000_0000, PageSize, 0x40000, GpuMappingAccess.Read);
        registry.Map(0x31_0000_0000, PageSize, 0x40000, GpuMappingAccess.Read | GpuMappingAccess.Write);
        PumpUntilImported(fallback, 1);
        Assert.Equal(PieceAddress(0) + 0x40000, Entries(fallback, 0x20_0000_0000, 1)[0]);
        Assert.Equal(PieceAddress(0) + 0x40000, Entries(fallback, 0x31_0000_0000, 1)[0]);
    }

    [Fact]
    public void Fallback_UnmapClearsTheEntry_AndARemapGivesTheNewOffset()
    {
        var registry = new GuestGpuMappingRegistry();
        using var worker = PieceWorker(2 * Piece);
        var fallback = new BackingFallback(registry, worker, 2 * Piece);
        registry.Map(0x20_0000_0000, PageSize, 0x4000, GpuMappingAccess.Read);
        PumpUntilImported(fallback, 1);
        Assert.Equal(PieceAddress(0) + 0x4000, Entries(fallback, 0x20_0000_0000, 1)[0]);

        registry.Unmap(0x20_0000_0000, PageSize);
        Assert.Equal(0UL, Entries(fallback, 0x20_0000_0000, 1)[0]);

        registry.Map(0x20_0000_0000, PageSize, Piece + 0xC000, GpuMappingAccess.Read);
        Assert.Equal(0UL, Entries(fallback, 0x20_0000_0000, 1)[0]);
        PumpUntilImported(fallback, 2);
        Assert.Equal(PieceAddress(1) + 0xC000, Entries(fallback, 0x20_0000_0000, 1)[0]);
    }

    [Fact]
    public void Fallback_APartialPageMappingExtendsItsOffsetsLinearly_AndAPageOutsideThePieceHasNoEntry()
    {
        var registry = new GuestGpuMappingRegistry();
        // The last piece is 0x6000 bytes: one whole 16 KiB page.
        var backingSize = Piece + 0x6000;
        using var worker = PieceWorker(backingSize);
        var fallback = new BackingFallback(registry, worker, backingSize);
        registry.Map(0x20_0000_1000, 0x1000, 0x5000, GpuMappingAccess.Read);
        registry.Map(0x20_0001_0000 + 0x2000, 0x1000, 0x1000, GpuMappingAccess.Read);
        registry.Map(0x20_0002_0000, PageSize, Piece, GpuMappingAccess.Read);
        registry.Map(0x20_0003_0000, PageSize, Piece + 0x4000, GpuMappingAccess.Read);
        PumpUntilImported(fallback, 2);
        Assert.Equal(PieceAddress(0) + 0x4000, Entries(fallback, 0x20_0000_0000, 1)[0]);
        // The page would start before the backing: no entry.
        Assert.Equal(0UL, Entries(fallback, 0x20_0001_0000, 1)[0]);
        Assert.Equal(PieceAddress(1), Entries(fallback, 0x20_0002_0000, 1)[0]);
        // The page would end past the last piece: no entry.
        Assert.Equal(0UL, Entries(fallback, 0x20_0003_0000, 1)[0]);
    }

    [Fact]
    public void Fallback_ClassifiesAFaultByMappingAndByWhenItsPieceWasInstalled()
    {
        var registry = new GuestGpuMappingRegistry();
        using var worker = PieceWorker(Piece);
        var fallback = new BackingFallback(registry, worker, Piece);
        registry.Map(0x20_0000_0000, PageSize, 0x8000, GpuMappingAccess.Read);
        var beforeInstall = fallback.InstallSequence;
        Assert.Equal(DeviceAddressFaultKind.Unmapped, fallback.NoteFault(0x40_0000_0000, beforeInstall));
        Assert.Equal(DeviceAddressFaultKind.Pending, fallback.NoteFault(0x20_0000_0000, beforeInstall));

        PumpUntilImported(fallback, 1);
        // Work recorded before the piece's entries were installed may still fault; work recorded after may not.
        Assert.Equal(DeviceAddressFaultKind.Pending, fallback.NoteFault(0x20_0000_0000, beforeInstall));
        Assert.Equal(DeviceAddressFaultKind.Mapped, fallback.NoteFault(0x20_0000_0000, fallback.InstallSequence));
        Assert.Equal("fault_pending=2 fault_mapped=1 fault_unmapped=1", fallback.FaultSummary());
    }
}
