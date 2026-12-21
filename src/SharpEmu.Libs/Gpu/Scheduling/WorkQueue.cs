// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections.Concurrent;

namespace SharpEmu.Libs.Gpu.Scheduling;

internal sealed class WorkQueue<T>
{
    private const int SpinsBeforeSleep = 35;

    private readonly ConcurrentQueue<T> _items = new();
    private readonly SemaphoreSlim _wake = new(0);
    private int _count;
    private int _sleepers;
    private volatile bool _completed;

    public int Count => Volatile.Read(ref _count);

    public void Add(T item)
    {
        if (_completed)
        {
            throw new InvalidOperationException("The work queue was marked complete.");
        }

        Interlocked.Increment(ref _count);
        _items.Enqueue(item);
        Interlocked.MemoryBarrier();
        if (Volatile.Read(ref _sleepers) != 0)
        {
            _wake.Release();
        }
    }

    public void CompleteAdding()
    {
        _completed = true;
        Interlocked.MemoryBarrier();
        _wake.Release(Math.Max(1, Volatile.Read(ref _sleepers)) + 64);
    }

    public bool TryTake(out T item)
    {
        var spinner = new SpinWait();
        for (;;)
        {
            if (_items.TryDequeue(out item!))
            {
                Interlocked.Decrement(ref _count);
                return true;
            }

            if (spinner.Count < SpinsBeforeSleep)
            {
                spinner.SpinOnce(sleep1Threshold: -1);
                continue;
            }

            Interlocked.Increment(ref _sleepers);
            if (_items.TryDequeue(out item!))
            {
                Interlocked.Decrement(ref _sleepers);
                Interlocked.Decrement(ref _count);
                return true;
            }

            if (_completed)
            {
                Interlocked.Decrement(ref _sleepers);
                if (_items.TryDequeue(out item!))
                {
                    Interlocked.Decrement(ref _count);
                    return true;
                }

                return false;
            }

            _wake.Wait();
            Interlocked.Decrement(ref _sleepers);
            spinner = default;
        }
    }

    public IEnumerable<T> GetConsumingEnumerable()
    {
        while (TryTake(out var item))
        {
            yield return item;
        }
    }
}
