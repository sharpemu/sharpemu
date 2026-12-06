// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections.Concurrent;
using SharpEmu.Libs.VideoOut;
using Xunit;

namespace SharpEmu.Libs.Tests.VideoOut;

// The prewarm's threads serve both lanes, the item that must start first first, and each lane finishes once.
public sealed class PrewarmPoolTests
{
    // A lane over named items with their starts; it logs each item it runs and counts its finishes.
    private sealed class TestLane(string name, ConcurrentQueue<string> log, params float[] starts)
    {
        private readonly ConcurrentQueue<float> _items = new(starts);
        private readonly int _total = starts.Length;

        public int Finishes;
        public bool EmptyWhenFinished = true;

        public PrewarmPool.Lane Lane => new(_total,
            (out float start) => _items.TryPeek(out start),
            _ =>
            {
                if (!_items.TryDequeue(out var start))
                {
                    return false;
                }

                log.Enqueue($"{name}{start}");
                return true;
            },
            () =>
            {
                EmptyWhenFinished &= _items.IsEmpty;
                Interlocked.Increment(ref Finishes);
            });
    }

    [Fact]
    public void AWorkerRunsTheItemThatMustStartFirst()
    {
        var log = new ConcurrentQueue<string>();
        var compute = new TestLane("c", log, 0, 5, 10);
        var graphics = new TestLane("g", log, 3, 4, 20);
        var pool = new PrewarmPool(static () => false);
        // One thread, which begins at Start and so sees both lanes from its first turn.
        pool.Add(graphics.Lane, 1, "test graphics");
        pool.Add(compute.Lane, 0, "test compute");
        pool.Start();
        pool.Stop();
        Assert.Equal(new[] { "c0", "g3", "g4", "c5", "c10", "g20" }, log);
        Assert.Equal(1, compute.Finishes);
        Assert.Equal(1, graphics.Finishes);
        Assert.True(compute.EmptyWhenFinished && graphics.EmptyWhenFinished);
    }

    // The threads added with one lane serve the other once theirs is empty.
    [Fact]
    public void ALanesThreadsServeTheOtherLane()
    {
        var log = new ConcurrentQueue<string>();
        var compute = new TestLane("c", log, Enumerable.Range(0, 50).Select(static index => (float)index).ToArray());
        var graphics = new TestLane("g", log, 100);
        var pool = new PrewarmPool(static () => false);
        pool.Add(compute.Lane, 0, "test compute");
        pool.Add(graphics.Lane, 3, "test graphics");
        pool.Start();
        pool.Stop();
        Assert.Equal(51, log.Count);
        Assert.Contains("g100", log);
        Assert.Equal(1, compute.Finishes);
        Assert.Equal(1, graphics.Finishes);
        Assert.True(compute.EmptyWhenFinished && graphics.EmptyWhenFinished);
    }

    // A lane whose items wait on a busy caller lets the other lane run; it waits for the caller only when the other is empty.
    [Fact]
    public void ALaneThatMustWaitLetsTheOtherRun()
    {
        var log = new ConcurrentQueue<string>();
        var released = false;
        var waits = 0;
        var blocked = new PrewarmPool.Lane(1,
            (out float start) =>
            {
                start = 0;
                return !Volatile.Read(ref released) || log.All(static entry => entry != "blocked");
            },
            mayWait =>
            {
                if (!mayWait)
                {
                    return false;
                }

                Interlocked.Increment(ref waits);
                Volatile.Write(ref released, true);
                log.Enqueue("blocked");
                return true;
            },
            static () => { });
        var other = new TestLane("g", log, 1, 2);
        var pool = new PrewarmPool(static () => false);
        pool.Add(blocked, 0, "test blocked");
        pool.Add(other.Lane, 1, "test other");
        pool.Start();
        pool.Stop();
        Assert.Equal(new[] { "g1", "g2", "blocked" }, log);
        Assert.Equal(1, waits);
    }

    // Stopping ends the threads before the lanes' last items; Stop then finishes those lanes once, also for a pool that never
    // started.
    [Fact]
    public void StopFinishesTheLanesItStoppedBefore()
    {
        var never = 0;
        var unstarted = new PrewarmPool(static () => false);
        unstarted.Add(new PrewarmPool.Lane(1, (out float start) => { start = 0; return true; }, static _ => true,
            () => Interlocked.Increment(ref never)), 2, "test unstarted");
        unstarted.Stop();
        Assert.Equal(1, never);

        var log = new ConcurrentQueue<string>();
        var compute = new TestLane("c", log);
        var finished = 0;
        var pool = new PrewarmPool(static () => true);
        var unfinished = new PrewarmPool.Lane(1, (out float start) => { start = 0; return true; }, static _ => true,
            () => Interlocked.Increment(ref finished));
        pool.Add(unfinished, 2, "test unfinished");
        pool.Add(compute.Lane, 0, "test compute");
        pool.Start();
        pool.Stop();
        pool.Stop();
        Assert.Equal(1, finished);
        Assert.Equal(1, compute.Finishes);
        Assert.Empty(log);
    }

    // A queue looks empty while a worker puts a busy caller's record back, so a lane finishes on the run of its last
    // item, not when its queue looks empty with no run in progress.
    [Fact]
    public void ALaneFinishesOnItsLastItemNotWhenItsQueueLooksEmpty()
    {
        var finishes = 0;
        var queued = 1;
        var lane = new PrewarmPool.Lane(2,
            (out float start) =>
            {
                start = 0;
                return queued > 0;
            },
            _ =>
            {
                if (queued == 0)
                {
                    return false;
                }

                queued--;
                return true;
            },
            () => finishes++);
        Assert.True(lane.Run(mayWait: false));
        // The second item is out of the queue while a worker puts it back: the lane looks empty, with no run in progress.
        Assert.False(lane.TryPeek(out _));
        Assert.False(lane.Run(mayWait: false));
        Assert.Equal(0, finishes);
        queued = 1;
        Assert.True(lane.Run(mayWait: false));
        Assert.Equal(1, finishes);
        Assert.True(lane.Done);
    }

    // After the game is released (ShaderPrewarmHoldBudget) the prewarm goes on beside the running game, and one big driver
    // compile can take gigabytes: four at once beside the game ran India out of memory (7757/7758). Then one item at a time.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void InTheBackgroundOneItemRunsAtATime(bool background)
    {
        var running = 0;
        var max = 0;
        var left = 12;
        var gate = new object();
        var lane = new PrewarmPool.Lane(12,
            (out float start) => { start = 0; return Volatile.Read(ref left) > 0; },
            _ =>
            {
                if (Interlocked.Decrement(ref left) < 0) return false;
                var now = Interlocked.Increment(ref running);
                lock (gate) max = Math.Max(max, now);
                Thread.Sleep(30);
                Interlocked.Decrement(ref running);
                return true;
            },
            static () => { });
        var pool = new PrewarmPool(static () => false, () => background);
        pool.Add(lane, 4, "test background");
        pool.Start();
        pool.Stop();
        if (background) Assert.Equal(1, max);
        else Assert.True(max > 1, $"max {max}");
    }

    // The pool stops once its stop condition holds (teardown, or the background budget spent): the item running ends, no
    // other starts, and Stop finishes the lane.
    [Fact]
    public void AStoppedPoolStartsNoFurtherItem()
    {
        var ran = 0;
        var stop = false;
        var finished = 0;
        var lane = new PrewarmPool.Lane(12,
            (out float start) => { start = 0; return true; },
            _ =>
            {
                if (Interlocked.Increment(ref ran) == 3) Volatile.Write(ref stop, true);
                return true;
            },
            () => Interlocked.Increment(ref finished));
        var pool = new PrewarmPool(() => Volatile.Read(ref stop), static () => true);
        pool.Add(lane, 4, "test stop");
        pool.Start();
        pool.Stop();
        Assert.Equal(3, ran);
        Assert.Equal(1, finished);
        Assert.False(lane.Done);
    }

    // While the hold waits for the records due before the world, an item due later waits without a worker: one started then
    // would still be compiling beside the game after the release (India 7771-7773). The lane checks the item it takes (as
    // the prewarm's lanes do), the pool keeps a worker whose next item is deferred from spinning.
    [Fact]
    public void ADeferredItemStartsOnlyOnceTheDeferralEnds()
    {
        var log = new ConcurrentQueue<string>();
        var items = new ConcurrentQueue<float>([0, 5, 200, 300]);
        var defer = true;
        bool Defers(float start) => Volatile.Read(ref defer) && start > 120;
        var finishes = 0;
        var lane = new PrewarmPool.Lane(4,
            (out float start) => items.TryPeek(out start),
            _ =>
            {
                float start;
                lock (items)
                {
                    if (!items.TryPeek(out start) || Defers(start) || !items.TryDequeue(out start))
                    {
                        return false;
                    }
                }

                Thread.Sleep(20);
                log.Enqueue($"c{start}");
                return true;
            },
            () => Interlocked.Increment(ref finishes));
        var pool = new PrewarmPool(static () => false, null, Defers);
        pool.Add(lane, 3, "test defer");
        pool.Start();
        Assert.True(SpinWait.SpinUntil(() => log.Count >= 2, 5000));
        Thread.Sleep(300);
        Assert.Equal(new[] { "c0", "c5" }, log.Order());
        Assert.Equal(0, Volatile.Read(ref finishes));
        Volatile.Write(ref defer, false);
        pool.Stop();
        Assert.Equal(new[] { "c0", "c200", "c300", "c5" }, log.Order());
        Assert.Equal(1, finishes);
    }
}
