// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.GpuMemory;
using SharpEmu.HLE.Host;
using SharpEmu.Libs.Tests.VideoOut;
using Xunit;

namespace SharpEmu.Libs.Tests.Memory.GpuMemory;

[Collection(GpuMemoryStateCollection.Name)]
public sealed class RegionLockTests
{
    private sealed class LockFailureException(string message) : Exception(message);

    [Theory]
    [InlineData(2, RegionLock.Category.MemoryTracker)]
    [InlineData(8, RegionLock.Category.MemoryTracker)]
    [InlineData(2, RegionLock.Category.ImageCache)]
    [InlineData(8, RegionLock.Category.ImageCache)]
    public async Task ContendingThreadsPublishCompleteUpdatesAndAllFinish(int workerCount, RegionLock.Category category)
    {
        GpuMemoryAccessProfile.Initialize();
        var regionLock = new RegionLock(category);
        var before = GpuMemoryAccessProfile.Snapshot();
        using var start = new ManualResetEventSlim();
        var sequence = 0;
        var complement = ~sequence;
        const int iterations = 5000;
        var workers = Enumerable.Range(0, workerCount).Select(_ => Task.Factory.StartNew(() =>
        {
            start.Wait();
            for (var iteration = 0; iteration < iterations; iteration++)
            {
                using var held = regionLock.Hold();
                Assert.Equal(~sequence, complement);
                sequence++;
                Thread.SpinWait(8);
                complement = ~sequence;
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();
        start.Set();
        await Task.WhenAll(workers).WaitAsync(TimeSpan.FromSeconds(30));
        var after = GpuMemoryAccessProfile.Snapshot();
        var holdOperation = category == RegionLock.Category.ImageCache
            ? GpuMemoryAccessProfile.Operation.ImageCacheLockHold : GpuMemoryAccessProfile.Operation.TrackerLockHold;
        var waitOperation = category == RegionLock.Category.ImageCache
            ? GpuMemoryAccessProfile.Operation.ImageCacheLockWait : GpuMemoryAccessProfile.Operation.TrackerLockWait;
        Assert.Equal(GpuMemoryAccessProfile.Enabled ? workerCount * iterations : 0,
            after[(int)holdOperation].Calls - before[(int)holdOperation].Calls);
        Assert.Equal(after[(int)waitOperation].Calls - before[(int)waitOperation].Calls,
            after[(int)GpuMemoryAccessProfile.Operation.RegionLockWait].Calls - before[(int)GpuMemoryAccessProfile.Operation.RegionLockWait].Calls);
        Assert.Equal(after[(int)waitOperation].Ticks - before[(int)waitOperation].Ticks,
            after[(int)GpuMemoryAccessProfile.Operation.RegionLockWait].Ticks - before[(int)GpuMemoryAccessProfile.Operation.RegionLockWait].Ticks);
        using var finalRead = regionLock.Hold();
        Assert.Equal(workerCount * iterations, sequence);
        Assert.Equal(~sequence, complement);
    }

    // Another thread is ready on the processor of one that waits. A waiter lets it run, as it can be the one that holds the lock. Nobody who holds a lock may
    // run on the processors of the render thread, so that one keeps its own while a holder needs some milliseconds.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnlyTheRenderThreadKeepsItsProcessorWhileItWaits(bool renderThread)
    {
        if (renderThread && !HostLaneReservation.Active) return;
        const int rounds = 8;
        int round = -1, ran = -1, kept = 0;
        // One of the two is the render thread. The number of one that has ended can come back.
        void Prepare(bool render, ThreadPriority priority)
        {
            if (render) HostLaneReservation.ApplyToRenderThread();
            PinnedRaceThreads.Pin(0);
            Thread.CurrentThread.Priority = priority;
        }

        var other = PinnedRaceThreads.Run(0, () =>
        {
            Prepare(!renderThread, ThreadPriority.AboveNormal);
            for (var next = 0; next < rounds; next++)
            {
                while (Volatile.Read(ref round) < next) Thread.SpinWait(1);
                Volatile.Write(ref ran, next);
            }
        });
        var waiter = PinnedRaceThreads.Run(0, () =>
        {
            Prepare(renderThread, ThreadPriority.Highest);
            for (var next = 0; next < rounds; next++)
            {
                do Thread.Sleep(1);
                while (Volatile.Read(ref ran) < next - 1);
                Volatile.Write(ref round, next);
                var let = false;
                for (var turns = 0; turns < 1 << 17 && !let; let = Volatile.Read(ref ran) == next) RegionLock.WaitTurn(ref turns);
                if (!let) kept++;
            }
        });
        await Task.WhenAll(other, waiter).WaitAsync(TimeSpan.FromSeconds(60));

        // In some rounds the runtime stops the thread itself.
        Assert.Equal(renderThread, kept != 0);
    }

    // Readers go on while a writer is patient. The render thread never is, and no other writer is for long.
    [Theory]
    [InlineData(false, int.MaxValue, true)]
    [InlineData(true, int.MaxValue, false)]
    [InlineData(false, null, false)]
    public void AWaitingWriterHoldsReadersBackOnceItsPatienceEnds(bool renderThread, int? patientTurns, bool readersGoOn)
    {
        var gotIn = false;
        // Once is enough: this machine can be busy, and a writer that has not run yet holds nobody back.
        for (var attempt = 0; attempt == 0 || (attempt < 5 && gotIn != readersGoOn); attempt++)
        {
            var gate = patientTurns is { } turns ? new SpinReadWriteLock(turns) : new SpinReadWriteLock();
            var (asks, written, read) = (0, 0, 0);
            gate.EnterRead();
            var writer = new Thread(() =>
            {
                if (renderThread) HostLaneReservation.ApplyToRenderThread();
                Volatile.Write(ref asks, 1);
                using (gate.Hold()) Volatile.Write(ref written, 1);
            });
            var reader = new Thread(() =>
            {
                if (!renderThread) HostLaneReservation.ApplyToRenderThread();
                while (Volatile.Read(ref asks) == 0) Thread.Yield();
                Thread.Sleep(2);
                using (gate.Read()) Volatile.Write(ref read, 1);
            });
            reader.Start();
            writer.Start();
            gotIn = SpinWait.SpinUntil(() => Volatile.Read(ref read) != 0, 500);
            Assert.Equal(0, Volatile.Read(ref written));
            gate.ExitRead();
            Assert.True(writer.Join(TimeSpan.FromSeconds(10)) && reader.Join(TimeSpan.FromSeconds(10)));
            Assert.Equal((1, 1), (written, read));
        }

        Assert.Equal(readersGoOn, gotIn);
    }

    // One of the two is always in, so the moment without readers never comes by itself.
    [Fact]
    public void AWriterGetsInThoughReadersNeverLeaveTogether()
    {
        var gate = new SpinReadWriteLock();
        var written = 0;
        var entered = new int[2];
        Thread Reader(int own) => new(() =>
        {
            for (var round = 1; Volatile.Read(ref written) == 0; round++)
            {
                using (gate.Read())
                {
                    Volatile.Write(ref entered[own], round);
                    // The first leaves behind the second of the same round, the second behind the first of the next.
                    SpinWait.SpinUntil(() => Volatile.Read(ref entered[1 - own]) >= round + own || Volatile.Read(ref written) != 0, 100);
                }

                SpinWait.SpinUntil(() => Volatile.Read(ref entered[1 - own]) >= round + own || Volatile.Read(ref written) != 0, 100);
            }
        });
        var readers = new[] { Reader(0), Reader(1) };
        foreach (var reader in readers) reader.Start();
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref entered[1]) > 2, 10_000));
        var writer = new Thread(() =>
        {
            using (gate.Hold()) Volatile.Write(ref written, 1);
        });
        writer.Start();
        var done = writer.Join(TimeSpan.FromSeconds(20));
        Volatile.Write(ref written, 1);
        Assert.True(done);
        Assert.All(readers, reader => Assert.True(reader.Join(TimeSpan.FromSeconds(10))));
    }

    [Fact]
    public void RecursionAndForeignReleaseKeepTheOriginalOwner()
    {
        var previousFatal = PageGuard.OnFatal;
        PageGuard.OnFatal = message => throw new LockFailureException(message);
        var regionLock = new RegionLock();
        try
        {
            regionLock.Enter();
            try
            {
                Assert.Throws<LockFailureException>(regionLock.Enter);
                Exception? foreignFailure = null;
                var foreignThread = new Thread(() =>
                {
                    try { regionLock.Exit(); }
                    catch (Exception failure) { foreignFailure = failure; }
                });
                foreignThread.Start();
                Assert.True(foreignThread.Join(TimeSpan.FromSeconds(5)));
                Assert.IsType<LockFailureException>(foreignFailure);
                Assert.Throws<LockFailureException>(regionLock.Enter);
            }
            finally
            {
                regionLock.Exit();
            }
            using var reacquired = regionLock.Hold();
        }
        finally
        {
            PageGuard.OnFatal = previousFatal;
        }
    }

    [Theory]
    [InlineData(RegionLock.Category.MemoryTracker)]
    [InlineData(RegionLock.Category.ImageCache)]
    public void UncontendedAcquisitionDoesNotAllocate(RegionLock.Category category)
    {
        var regionLock = new RegionLock(category);
        void Acquire(int count)
        {
            using var fault = GpuMemoryAccessProfile.MeasureFault(FaultKind.Write);
            for (var iteration = 0; iteration < count; iteration++)
            {
                using var held = regionLock.Hold();
            }
        }

        var allocated = AllocationMeasurement.SteadyState(() => Acquire(100), () => Acquire(1000));
        Assert.Equal(0, allocated);
    }
}
