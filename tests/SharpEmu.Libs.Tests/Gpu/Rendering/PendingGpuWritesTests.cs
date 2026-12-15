// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Reflection;
using SharpEmu.Libs.Gpu.Rendering;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.Rendering;

public sealed class PendingGpuWritesTests
{
    [Fact]
    public void ConcurrentRenewalsKeepEverySequenceAndItsGaps()
    {
        const ulong address = 0x10000;
        var pending = new PendingGpuWrites();
        pending.Mark(address, 16, 2);
        Parallel.For(2, 129, i => pending.Mark(address, 16, 2 * i));
        pending.Release(101);
        pending.Mark(address, 16, 258);
        for (var i = 102; i < 259; i++)
            Assert.Equal(i % 2 == 0, pending.HasPendingBetween(address, 4, i - 1, i + 1));
    }

    [Fact]
    public void ATargetBatchRenewsLiveEntriesAndMarksSweptOnesAgain()
    {
        var pending = new PendingGpuWrites();
        var batch = new PendingGpuWrites.PairTargets(pending);
        batch.Marks.Add(new PendingMark(0x1000, 4, PendingWriteKind.Target));
        batch.Marks.Add(new PendingMark(0x2000, 4, PendingWriteKind.Target));
        batch.Publish(1);
        batch.Publish(2);
        pending.Release(1);
        Assert.True(pending.HasPending(0x1000, 4));
        Assert.True(pending.HasPending(0x2000, 4));

        pending.Release(2);
        for (uint i = 0; i < 513; i++) pending.Mark(0x4000 + i * 4, 4, 2);
        Assert.False(pending.HasPending(0x1000, 4));
        batch.Publish(3);
        Assert.True(pending.HasPending(0x1000, 4));
        Assert.True(pending.HasPending(0x2000, 4));
        Assert.True(pending.HasPendingBetween(0x2000, 4, 2, 4));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnUnrelatedPositiveLookupOrdersBothEndsOfANewMark(bool coarse)
    {
        const ulong cached = 0x4000, first = 0x4000_0000;
        const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
        int shift = coarse ? 20 : 14;
        ulong block = 1UL << shift, start = coarse ? first : first + block - 2;
        ulong size = coarse ? 2 * block : 4, tail = start + size - 1;
        var pending = new PendingGpuWrites();
        int lastBucket = (int)typeof(PendingGpuWrites).GetMethod("Bucket", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [tail >> shift])!;
        var level = typeof(PendingGpuWrites).GetField(coarse ? "_coarse" : "_fine", fields)!.GetValue(pending)!;
        var buckets = level.GetType().GetField("ByBucket")!;
        using var stop = new IndexUpdatePause();
        var comparer = EqualityComparer<int>.Create((a, b) => a == b, key =>
        {
            if (key == lastBucket) stop.PauseIfArmed();
            return key;
        });
        buckets.SetValue(level, Activator.CreateInstance(buckets.FieldType, [comparer]));
        pending.Mark(cached, 4, 1);
        Assert.True(pending.HasPending(cached, 1));

        var result = await stop.ReadDuringUpdate(pending, () => pending.Mark(start, size, 2), () =>
        {
            Assert.True(pending.MayHavePending(start, 1));
            Assert.False(pending.MayHavePending(tail, 1));
        }, () => (pending.HasPending(cached, 1), pending.HasPending(tail, 1)));
        Assert.Equal((true, true), result);
    }

    [Fact]
    public async Task ASelectedWriterCannotReappearWhileSweepRemovesAnotherWriter()
    {
        const ulong prior = 0x4000, address = 0x8000, other = 0x100000;
        const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
        var pending = new PendingGpuWrites();
        var entries = typeof(PendingGpuWrites).GetField("_entries", fields)!;
        using var stop = new IndexUpdatePause();
        var comparer = EqualityComparer<(ulong Address, ulong Size)>.Create((a, b) => a == b, key =>
        {
            if (key.Address == prior) stop.PauseIfArmed();
            return key.GetHashCode();
        });
        entries.SetValue(pending, Activator.CreateInstance(entries.FieldType, [comparer]));
        pending.Mark(prior, 4, 4);
        pending.Mark(address, 4, 5);
        Assert.True(pending.HasPending(address, 1));
        for (uint i = 0; i < 510; i++) pending.Mark(other + 8 * i, 4, 11);
        pending.Release(10);
        Assert.False(pending.TryGetPending(address, 1, out _));

        bool result = await stop.ReadDuringUpdate(pending, () => pending.Mark(other + 8 * 510, 4, 11), () =>
        {
            // Sweep selected both stale entries at 10. Complete Release(3)'s already-approved store.
            typeof(PendingGpuWrites).GetField("_released", fields)!.SetValue(pending, 3L);
        }, () => pending.HasPending(address, 1));
        Assert.False(result);
        Assert.False(pending.HasPending(address, 1));
    }

    private sealed class IndexUpdatePause : IDisposable
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);
        private readonly ManualResetEventSlim _paused = new(), _resume = new();
        private int _armed;

        public void PauseIfArmed()
        {
            if (Interlocked.Exchange(ref _armed, 0) == 0) return;
            _paused.Set();
            if (!_resume.Wait(Timeout)) throw new TimeoutException("Index update was not resumed.");
        }

        public async Task<T> ReadDuringUpdate<T>(PendingGpuWrites pending, Action update, Action whilePaused, Func<T> read)
        {
            var gate = (ReaderWriterLockSlim)typeof(PendingGpuWrites)
                .GetField("_gate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(pending)!;
            Volatile.Write(ref _armed, 1);
            var writer = Task.Factory.StartNew(update, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            Task<T>? reader = null;
            try
            {
                Assert.True(_paused.Wait(Timeout));
                whilePaused();
                reader = Task.Factory.StartNew(read, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                Assert.True(SpinWait.SpinUntil(() => reader.IsCompleted || gate.WaitingReadCount != 0, Timeout));
                _resume.Set();
                return await reader.WaitAsync(Timeout);
            }
            finally
            {
                _resume.Set();
                await writer.WaitAsync(Timeout);
                if (reader is not null) await reader.WaitAsync(Timeout);
            }
        }

        public void Dispose()
        {
            _paused.Dispose();
            _resume.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnObservableRenewalSurvivesASecondProducer(bool held)
    {
        const ulong address = 0x4000_0000, size = 8UL << 30;
        var timeout = TimeSpan.FromSeconds(10);
        var pending = new PendingGpuWrites();
        pending.Mark(address, size, 1, PendingWriteKind.Buffer);
        for (long released = 1; released < 129; released += 2)
        {
            long first = released + 1, second = released + 2;
            pending.Release(released);
            if (held)
            {
                pending.HoldFrom(first);
                pending.Release(second);
            }
            Assert.False(pending.MayHavePending(address, 1));
            var producer = Task.Factory.StartNew(() => pending.Mark(address, size, first, PendingWriteKind.Buffer),
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            try
            {
                // The first bucket becomes visible while the producer is still updating the other buckets.
                long deadline = Environment.TickCount64 + 10_000;
                while (!pending.MayHavePending(address, 1))
                {
                    if (Environment.TickCount64 >= deadline) throw new TimeoutException("First bucket was never renewed.");
                    Thread.SpinWait(1);
                }
                Assert.True(pending.TryGetPending(address, 1, out var newest));
                Assert.Equal(first, newest);
                pending.Mark(address, size, second, PendingWriteKind.Buffer);
            }
            finally
            {
                await producer.WaitAsync(timeout);
            }
            Assert.True(pending.HasPendingBetween(address, 1, released, second));
            Assert.Equal(PendingWriteKind.Buffer, pending.KindBetween(address, 1, released, second));
            if (held) pending.EndHold();
        }
    }

    [Fact]
    public void AReaderResumingAfterSweepAndALateReleaseRejectsItsOldWitness()
    {
        const ulong address = 0x4000;
        const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
        var pending = new PendingGpuWrites();
        pending.Mark(address, 4, 5);
        Assert.True(pending.HasPending(address, 1));
        var entry = typeof(PendingGpuWrites).GetField("_lastPending", fields)!.GetValue(pending)!;
        var observed = (long)entry.GetType().GetField("WitnessSequence")!.GetValue(entry)!;
        var resume = typeof(PendingGpuWrites).GetMethod("IsPendingWitness", fields)!;

        pending.Release(10);
        for (uint i = 0; i < 512; i++) pending.Mark(0x100000UL + 8 * i, 4, 11);
        // Finish Release(3)'s store after its comparison against zero, then resume the paused reader.
        typeof(PendingGpuWrites).GetField("_released", fields)!.SetValue(pending, 3L);
        Assert.False(pending.TryGetPending(address, 1, out _));
        Assert.False((bool)resume.Invoke(pending, [entry, observed])!);
    }

    [Fact]
    public void APartiallyIndexedMarkCannotProveOwnershipInAnotherBucket()
    {
        const ulong first = 0x10000, block = 0x4000;
        var pending = new PendingGpuWrites();
        var level = typeof(PendingGpuWrites).GetField("_fine", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(pending)!;
        var buckets = level.GetType().GetField("ByBucket")!;
        int? firstBucket = null;
        var comparer = EqualityComparer<int>.Create((a, b) => a == b, bucket =>
        {
            firstBucket ??= bucket;
            if (bucket != firstBucket) throw new OutOfMemoryException("Injected during second bucket insertion.");
            return bucket;
        });
        buckets.SetValue(level, Activator.CreateInstance(buckets.FieldType, [comparer]));
        Assert.Throws<OutOfMemoryException>(() => pending.Mark(first, 2 * block, 1));
        for (long sequence = 1; sequence <= 2; sequence++)
        {
            if (sequence == 2) pending.Mark(first, 2 * block, sequence);
            Assert.True(pending.HasPending(first, 1));
            Assert.False(pending.TryGetPending(first + block, 1, out _));
            Assert.False(pending.HasPending(first + block, 1));
        }
    }

    [Theory]
    [InlineData(64)]
    [InlineData(4096)]
    public async Task ARemarkStaysVisibleAfterEvictingItsCachedEntry(int mebibytes)
    {
        const ulong start = 0x4000_0000, other = 0x80_0000;
        const int rounds = 256;
        ulong size = (ulong)mebibytes << 20;
        ulong tail = start + size - 1;
        var pending = new PendingGpuWrites();
        pending.Mark(other, 4, rounds + 5);
        pending.Mark(start, size, 1);
        using var begin = new AutoResetEvent(false);
        using var done = new AutoResetEvent(false);
        bool stop = false;
        var writer = Task.Factory.StartNew(() =>
        {
            for (int sequence = 2; ; sequence++)
            {
                begin.WaitOne();
                if (Volatile.Read(ref stop)) return;
                pending.Mark(start, size, sequence);
                done.Set();
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            for (int sequence = 1; sequence <= rounds; sequence++)
            {
                Assert.True(pending.HasPending(tail, 1));
                pending.Release(sequence);
                Assert.False(pending.HasPending(tail, 1));
                begin.Set();
                long deadline = Environment.TickCount64 + 10_000;
                while (!pending.HasPending(tail, 1))
                {
                    if (Environment.TickCount64 >= deadline) throw new TimeoutException("The renewed mark never became visible.");
                    Thread.SpinWait(1);
                }
                // The next tail query must go through the last bucket, even if the writer is still running.
                Assert.True(pending.HasPending(other, 1));
                Assert.True(pending.HasPending(tail, 1));
                Assert.True(done.WaitOne(TimeSpan.FromSeconds(10)));
            }
        }
        finally
        {
            Volatile.Write(ref stop, true);
            begin.Set();
            await writer.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Theory]
    [InlineData(0x40ul)]
    [InlineData(0x200000ul)]
    public void BooleanLookupsRespectByteEdgesReleaseAndOverlappingNewerWriters(ulong size)
    {
        const ulong start = 0x10_3FFB;
        var pending = new PendingGpuWrites();
        pending.Mark(start, size, 5);
        Assert.True(pending.HasPending(start, 12));
        Assert.False(pending.HasPending(start - 20, 20));
        Assert.True(pending.HasPending(start - 19, 20));
        Assert.False(pending.HasPending(start + 3, 0));
        Assert.True(pending.HasPending(start + size - 1, 20));
        Assert.False(pending.HasPending(start + size, 4));

        pending.Mark(start + 4, 8, 8);
        Assert.True(pending.HasPending(start + 4, 4));
        Assert.True(pending.TryGetPending(start + 4, 4, out var latest));
        Assert.Equal(8, latest);
        pending.HoldFrom(8);
        pending.Release(8);
        Assert.False(pending.HasPending(start, 4));
        Assert.True(pending.HasPending(start + 4, 4));
        pending.EndHold();
        Assert.False(pending.HasPending(start + 4, 4));
        pending.MarkEverything(9);
        Assert.True(pending.HasPending(start + size, 20));
        pending.Release(9);
        Assert.False(pending.HasPending(start + 4, 4));
    }

    [Fact]
    public void BooleanLookupsFollowSweptAndRemarkedRanges()
    {
        var pending = new PendingGpuWrites();
        pending.Mark(0x4000, 20, 1);
        Assert.True(pending.HasPending(0x4004, 4));
        pending.Release(1);
        for (uint i = 0; i < 600; i++)
            pending.Mark(0x100000 + i * 32, 20, i + 2);
        Assert.False(pending.HasPending(0x4004, 4));
        pending.Mark(0x4000, 20, 603);
        Assert.True(pending.HasPending(0x400C, 12));
        Assert.False(pending.HasPending(0x4014, 4));
    }

    [Fact]
    public void OutOfOrderMarksAndGapsSurviveConcurrentPromotion()
    {
        var pending = new PendingGpuWrites();
        const ulong address = 0x10000;
        pending.Mark(address, 4, 100);
        Parallel.ForEach(new long[] { 102, 120, 110, 120, 162, 164 }, sequence => pending.Mark(address, 4, sequence));
        foreach (var value in new long[] { 100, 102, 110, 120, 162, 164 })
            Assert.True(pending.HasPendingBetween(address, 4, value - 1, value + 1));
        Assert.False(pending.HasPendingBetween(address, 4, 120, 162));
        pending.Release(162);
        pending.Mark(address, 4, 165);
        Assert.True(pending.HasPendingBetween(address, 4, 163, 165));
        Assert.False(pending.HasPendingBetween(address, 4, 162, 164));
    }

    [Theory]
    [InlineData(0x4000UL, 8UL)]
    [InlineData(0x100000UL, 0x50000UL)]
    public void NarrowReadsSkipDisjointPartsButSeeBothEndsOfACrossBlockWrite(ulong blockSize, ulong length)
    {
        const ulong block = 0x1000000;
        var boundary = block + blockSize;
        var pending = new PendingGpuWrites();
        pending.Mark(boundary - 4, length, 7);
        Assert.False(pending.MayHavePending(block, 20));
        Assert.False(pending.MayHavePending(boundary + blockSize - 20, 20));
        foreach (var address in new[] { boundary - 22, boundary, boundary - 5 + length })
        {
            Assert.True(pending.MayHavePending(address, 20));
            Assert.True(pending.TryGetPending(address, 20, out var sequence));
            Assert.Equal(7, sequence);
        }

        pending.Release(7);
        Assert.False(pending.MayHavePending(boundary, 20));
        pending.Mark(boundary - 4, length, 9);
        Assert.True(pending.TryGetPending(boundary, 20, out var renewed));
        Assert.Equal(9, renewed);
        pending.MarkEverything(10);
        Assert.True(pending.TryGetPending(block, 20, out var global));
        Assert.Equal(10, global);
    }

    [Fact]
    public void SweepingOneAliasedBlockKeepsTheOtherBlocksCoverage()
    {
        const ulong first = 0x200;
        const ulong alias = (514229UL << 14) + 0x1800; // Same fine-index bucket, different subrange.
        var pending = new PendingGpuWrites();
        pending.Mark(first, 8, 1);
        pending.Mark(alias, 8, 3);
        Assert.True(pending.TryGetPending(first, 8, out _));
        pending.Release(1);
        for (uint i = 1; i <= 520; i++) pending.Mark((ulong)i << 14, 4, 2);
        Assert.True(pending.TryGetPending(alias, 8, out var sequence));
        Assert.Equal(3, sequence);
        Assert.False(pending.TryGetPending(first, 8, out _));
        pending.Mark(first, 8, 4);
        Assert.True(pending.TryGetPending(first, 8, out sequence));
        Assert.Equal(4, sequence);
        Assert.True(pending.TryGetPending(alias, 8, out sequence));
        Assert.Equal(3, sequence);
        Assert.False(pending.TryGetPending(alias - 0x1800 + first, 8, out _));
    }

    [Fact]
    public void AMarkedRangeIsPendingForOverlappingReadsOnly()
    {
        var pending = new PendingGpuWrites();
        pending.Mark(0x1_0000_1000, 0x100, sequence: 5);

        Assert.True(pending.TryGetPending(0x1_0000_1080, 4, out var sequence));
        Assert.Equal(5, sequence);
        Assert.True(pending.TryGetPending(0x1_0000_0FF0, 0x20, out _));
        Assert.True(pending.TryGetPending(0x1_0000_10FC, 8, out _));
        Assert.False(pending.TryGetPending(0x1_0000_1100, 4, out _));
        Assert.False(pending.TryGetPending(0x1_0000_0FF0, 0x10, out _));
        Assert.False(pending.TryGetPending(0x2_0000_1080, 4, out _));
    }

    [Fact]
    public void ReleasingASequenceDropsEveryMarkUpToIt()
    {
        var pending = new PendingGpuWrites();
        pending.Mark(0x1000, 0x10, sequence: 1);
        pending.Mark(0x2000, 0x10, sequence: 2);
        pending.Mark(0x1000, 0x10, sequence: 3);

        Assert.True(pending.TryGetPending(0x1000, 4, out var sequence));
        Assert.Equal(3, sequence);
        pending.Release(2);
        Assert.True(pending.TryGetPending(0x1000, 4, out sequence));
        Assert.Equal(3, sequence);
        Assert.False(pending.TryGetPending(0x2000, 4, out _));
        Assert.Equal(2, pending.Released);
        pending.Release(3);
        Assert.False(pending.TryGetPending(0x1000, 4, out _));
        Assert.Equal(3, pending.Released);
    }

    [Fact]
    public void AHoldKeepsReleasesBelowItsFirstSequenceUntilItEnds()
    {
        var pending = new PendingGpuWrites();
        pending.Mark(0x1000, 0x10, sequence: 4);
        pending.Mark(0x2000, 0x10, sequence: 6);
        pending.HoldFrom(5);

        pending.Release(3);
        Assert.Equal(3, pending.Released);
        pending.Release(7);
        Assert.Equal(4, pending.Released);
        Assert.False(pending.TryGetPending(0x1000, 4, out _));
        Assert.True(pending.TryGetPending(0x2000, 4, out var sequence));
        Assert.Equal(6, sequence);

        pending.EndHold();
        Assert.Equal(7, pending.Released);
        Assert.False(pending.TryGetPending(0x2000, 4, out _));
        pending.Release(8);
        Assert.Equal(8, pending.Released);
    }

    [Fact]
    public void AMarkOfEverythingMakesEveryReadPendingUntilItIsReleased()
    {
        var pending = new PendingGpuWrites();
        pending.Mark(0x1000, 0x10, sequence: 1);
        pending.MarkEverything(sequence: 2);

        Assert.True(pending.TryGetPending(0x9_0000_0000, 4, out var sequence));
        Assert.Equal(2, sequence);
        pending.Release(2);
        Assert.False(pending.TryGetPending(0x9_0000_0000, 4, out _));
        Assert.False(pending.TryGetPending(0x1000, 4, out _));
    }

    [Fact]
    public void ARangeAcrossManyBlocksIsPendingInEachOfThem()
    {
        var pending = new PendingGpuWrites();
        pending.Mark(0x4000_0000, 0x40_0000, sequence: 7);

        Assert.True(pending.TryGetPending(0x4000_0000, 4, out _));
        Assert.True(pending.TryGetPending(0x4020_1234, 4, out _));
        Assert.True(pending.TryGetPending(0x403F_FFFC, 4, out _));
        Assert.False(pending.TryGetPending(0x4040_0000, 4, out _));
        pending.Release(7);
        Assert.False(pending.TryGetPending(0x4020_1234, 4, out _));
    }

    [Fact]
    public void ReadsSeeMarksMadeByAnotherThread()
    {
        var pending = new PendingGpuWrites();
        var stop = false;
        var reader = new Thread(() =>
        {
            while (!Volatile.Read(ref stop))
            {
                _ = pending.TryGetPending(0x5000, 4, out _);
            }
        });
        reader.Start();
        for (var sequence = 1; sequence <= 2000; sequence++)
        {
            pending.Mark(0x5000, 0x10, sequence);
            pending.Mark(0x7000, 0x10, sequence);
            pending.Release(sequence - 1);
        }

        Volatile.Write(ref stop, true);
        Assert.True(reader.Join(TimeSpan.FromSeconds(10)));
        Assert.True(pending.TryGetPending(0x5000, 4, out var last));
        Assert.Equal(2000, last);
        pending.Release(2000);
        Assert.False(pending.TryGetPending(0x5000, 4, out _));
        Assert.False(pending.TryGetPending(0x7000, 4, out _));
    }

    [Fact]
    public void SmallAndLargeWritesAreFoundByNarrowAndWideReads()
    {
        var pending = new PendingGpuWrites();
        pending.Mark(0x1_0004_2000, 0x40, sequence: 7);
        pending.Mark(0x1_0100_0000, 0x200_0000, sequence: 9);

        Assert.True(pending.TryGetPending(0x1_0004_2020, 4, out var sequence));
        Assert.Equal(7, sequence);
        Assert.False(pending.TryGetPending(0x1_0004_6000, 4, out _));
        Assert.True(pending.TryGetPending(0x1_0000_0000, 0x10_0000, out sequence));
        Assert.Equal(7, sequence);
        Assert.True(pending.TryGetPending(0x1_0180_0000, 4, out sequence));
        Assert.Equal(9, sequence);
        Assert.True(pending.TryGetPending(0x1_0000_0000, 0x400_0000, out sequence));
        Assert.Equal(9, sequence);
        Assert.False(pending.TryGetPending(0x1_0010_0000, 0x10_0000, out _));
        pending.Release(8);
        Assert.False(pending.TryGetPending(0x1_0004_2020, 4, out _));
        Assert.False(pending.TryGetPending(0x1_0000_0000, 0x10_0000, out _));
        Assert.True(pending.TryGetPending(0x1_0180_0000, 4, out _));
    }

    [Fact]
    public void ARemarkedWriteIsPendingAgainAfterItsOldSequenceWasReleased()
    {
        var pending = new PendingGpuWrites();
        pending.Mark(0x3000, 0x10, sequence: 1);
        pending.Release(1);
        Assert.False(pending.TryGetPending(0x3000, 4, out _));
        pending.Mark(0x3000, 0x10, sequence: 4);
        Assert.True(pending.TryGetPending(0x3000, 4, out var sequence));
        Assert.Equal(4, sequence);
    }

    [Fact]
    public void RemarkingAWriteTheSweepRemovedMakesItPendingAgain()
    {
        var pending = new PendingGpuWrites();
        pending.Mark(0x9000, 0x10, sequence: 1);
        pending.Release(1);
        for (var index = 0; index < 600; index++)
        {
            pending.Mark(0x10_0000 + (ulong)index * 0x100, 0x10, sequence: 2 + index);
        }

        Assert.False(pending.TryGetPending(0x9000, 4, out _));
        pending.Mark(0x9000, 0x10, sequence: 1000);
        Assert.True(pending.TryGetPending(0x9000, 4, out var sequence));
        Assert.Equal(1000, sequence);
        pending.Mark(0x9000, 0x10, sequence: 1001);
        Assert.True(pending.TryGetPending(0x9000, 4, out sequence));
        Assert.Equal(1001, sequence);
    }

    [Fact]
    public void ARemarkAfterAReaderKeepsTheEarlierUnreleasedWritePendingForIt()
    {
        var pending = new PendingGpuWrites();
        pending.Mark(0x1000, 0x10, sequence: 10);
        pending.Mark(0x1000, 0x10, sequence: 30);

        Assert.True(pending.HasPendingBetween(0x1000, 4, pending.Released, 20));
        Assert.True(pending.TryGetPending(0x1000, 4, out var newest));
        Assert.Equal(30, newest);
        pending.Release(30);
        Assert.False(pending.HasPendingBetween(0x1000, 4, pending.Released, 40));
    }

    [Fact]
    public void AnEarlierMarkArrivingAfterALaterOneStillCountsForReadersBetweenThem()
    {
        var pending = new PendingGpuWrites();
        pending.Mark(0x1000, 0x10, sequence: 30);
        pending.Mark(0x1000, 0x10, sequence: 10);

        Assert.True(pending.HasPendingBetween(0x1000, 4, pending.Released, 20));
        Assert.True(pending.TryGetPending(0x1000, 4, out var newest));
        Assert.Equal(30, newest);
    }

    [Fact]
    public void ARemarkAfterEverythingWasReleasedStartsAFreshSpan()
    {
        var pending = new PendingGpuWrites();
        pending.Mark(0x1000, 0x10, sequence: 10);
        pending.Release(15);
        pending.Mark(0x1000, 0x10, sequence: 30);

        Assert.False(pending.HasPendingBetween(0x1000, 4, pending.Released, 20));
        Assert.True(pending.HasPendingBetween(0x1000, 4, pending.Released, 31));
    }

    [Fact]
    public void EveryMarkAdvancesTheGeneration()
    {
        var pending = new PendingGpuWrites();
        var generation = pending.Generation;
        pending.Mark(0x1000, 0x10, sequence: 1);
        Assert.True(pending.Generation > generation);
        generation = pending.Generation;
        pending.Mark(0x1000, 0x10, sequence: 2);
        Assert.True(pending.Generation > generation);
        generation = pending.Generation;
        pending.Mark(0x1000, 0, sequence: 3);
        Assert.Equal(generation, pending.Generation);
    }

    [Theory]
    [InlineData(0x10ul)]
    [InlineData(0x10_0000ul)]
    [InlineData(0x80_0000ul)]
    public void ReleasedAndFutureWritesDoNotMakeAnEmptySequenceGapPending(ulong size)
    {
        var pending = new PendingGpuWrites();
        pending.Mark(0x1000, size, sequence: 10);
        pending.Mark(0x1000, size, sequence: 30);
        pending.Release(15);

        Assert.False(pending.HasPendingBetween(0x1000, 4, 15, 20));
        Assert.False(pending.HasPendingBetween(0x1000, size, 15, 30));
        Assert.True(pending.HasPendingBetween(0x1000, size, 15, 31));
        pending.Mark(0x1000, size, sequence: 18);
        Assert.True(pending.HasPendingBetween(0x1000, 4, 15, 20));
        Assert.False(pending.HasPendingBetween(0x1000, size, 18, 30));
    }

    [Fact]
    public void SequencePruningPreservesUnreleasedWritersAndConservativeHistoricalQueries()
    {
        var pending = new PendingGpuWrites();
        pending.Mark(0x1000, 16, sequence: 10);
        pending.Mark(0x1000, 16, sequence: 20);
        pending.Mark(0x1000, 16, sequence: 30);
        pending.Release(15);
        pending.Mark(0x1000, 16, sequence: 40);

        Assert.True(pending.HasPendingBetween(0x1000, 4, 15, 21));
        Assert.True(pending.HasPendingBetween(0x1000, 4, 0, 15));
        Assert.False(pending.HasPendingBetween(0x1000, 4, 20, 30));
        pending.Release(35);
        pending.Mark(0x1000, 16, sequence: 50);
        Assert.False(pending.HasPendingBetween(0x1000, 4, 35, 40));
        Assert.True(pending.HasPendingBetween(0x1000, 4, 35, 41));
    }

    [Fact]
    public void ConcurrentOutOfOrderMarksPreserveEachActualSequence()
    {
        var pending = new PendingGpuWrites();
        Parallel.For(1, 128, index => pending.Mark(0x1000, 16, sequence: index * 2));
        pending.Release(101);
        pending.Mark(0x1000, 16, sequence: 256);

        for (var after = 101; after < 255; after++)
        {
            var expected = (after + 1) % 2 == 0;
            Assert.Equal(expected, pending.HasPendingBetween(0x1000, 4, after, after + 2));
        }
    }
}
