// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Scheduling;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.Scheduling;

public sealed class WorkQueueTests
{
    [Fact]
    public void SleepingConsumersWakeForEveryItemOfSeveralProducers()
    {
        var queue = new WorkQueue<object>();
        const int Producers = 3;
        const int PerProducer = 30_000;
        var seen = new int[Producers * PerProducer];
        var consumers = Enumerable.Range(0, 4).Select(_ => new Thread(() =>
        {
            foreach (var item in queue.GetConsumingEnumerable())
            {
                Interlocked.Increment(ref seen[(int)item]);
            }
        })).ToArray();
        foreach (var consumer in consumers)
        {
            consumer.Start();
        }

        Parallel.For(0, Producers, new ParallelOptions { MaxDegreeOfParallelism = Producers }, producer =>
        {
            var random = new System.Random(producer);
            for (var index = 0; index < PerProducer; index++)
            {
                queue.Add(producer * PerProducer + index);
                if (random.Next(2000) == 0)
                {
                    Thread.Sleep(2);
                }
            }
        });

        var drained = SpinWait.SpinUntil(() => seen.All(static count => count != 0), TimeSpan.FromSeconds(10));
        queue.CompleteAdding();
        foreach (var consumer in consumers)
        {
            Assert.True(consumer.Join(TimeSpan.FromSeconds(10)));
        }

        Assert.True(drained);
        Assert.All(seen, static count => Assert.Equal(1, count));
    }
}
