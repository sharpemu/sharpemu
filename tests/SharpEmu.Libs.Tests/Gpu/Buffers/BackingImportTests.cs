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

    private sealed class FakePiece(ulong size) : IBackingPiece
    {
        public bool Disposed;

        public ulong DeviceAddress => 0x1000_0000;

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

    [Fact]
    public void Feed_RequestsEveryPieceAMappedRangeCoversAndIgnoresUnmaps()
    {
        var registry = new GuestGpuMappingRegistry();
        var requested = new List<int>();
        using var worker = new BackingImportWorker((int index, out string failure) =>
        {
            failure = string.Empty;
            lock (requested) requested.Add(index);
            return new FakePiece(Piece);
        });
        // A mapping made before the feed exists is still in the registry's feed.
        registry.Map(0x20_0000_0000, 0x8000, Piece - 0x4000, GpuMappingAccess.Read);
        var feed = new BackingImportFeed(registry, worker, 3 * Piece);
        Assert.Equal(1, feed.Pump());
        Assert.True(WaitFor(() => worker.PiecesImported == 2));

        registry.Map(0x30_0000_0000, 0x4000, 2 * Piece + 0x10000, GpuMappingAccess.Read | GpuMappingAccess.Write);
        registry.Unmap(0x20_0000_0000, 0x8000);
        Assert.Equal(2, feed.Pump());
        Assert.True(WaitFor(() => worker.PiecesImported == 3));
        Assert.Equal(0, feed.Pump());
        lock (requested) Assert.Equal([0, 1, 2], requested.OrderBy(static index => index).ToArray());
    }

    [Fact]
    public void Feed_DoesNotImportAMappingWithoutGpuAccess()
    {
        var registry = new GuestGpuMappingRegistry();
        var imports = 0;
        using var worker = new BackingImportWorker((int index, out string failure) =>
        {
            Interlocked.Increment(ref imports);
            failure = string.Empty;
            return new FakePiece(Piece);
        });
        registry.Map(0x20_0000_0000, 0x4000, 0, GpuMappingAccess.None);
        var feed = new BackingImportFeed(registry, worker, Piece);
        feed.Pump();
        Thread.Sleep(30);
        Assert.Equal(0, imports);
    }
}
