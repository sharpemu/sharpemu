// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Diagnostics;

namespace SharpEmu.Libs.Kernel;

/// <summary>
/// Runs sub-millisecond callbacks on one dedicated thread. Each short guest timer used to hold a
/// thread-pool worker in a yield-spin until its deadline; a game that arms such timers faster than
/// they expire piled up one worker per timer and starved the rest of the pool.
/// </summary>
internal sealed class ShortTimerThread
{
    private readonly object _gate = new();
    private readonly PriorityQueue<Action, (long Deadline, long Sequence)> _due = new();
    private readonly AutoResetEvent _wake = new(false);
    private long _sequence;

    public ShortTimerThread(string name)
    {
        var thread = new Thread(Run)
        {
            IsBackground = true,
            Name = name,
            Priority = ThreadPriority.AboveNormal,
        };
        thread.Start();
    }

    public void Schedule(long nanoseconds, Action callback)
    {
        var deadline = Stopwatch.GetTimestamp() +
            Math.Max(0, nanoseconds) * Stopwatch.Frequency / 1_000_000_000;
        bool earliest;
        lock (_gate)
        {
            // Equal deadlines fire in arming order.
            earliest = !_due.TryPeek(out _, out var head) || deadline < head.Deadline;
            _due.Enqueue(callback, (deadline, _sequence++));
        }

        if (earliest)
        {
            _wake.Set();
        }
    }

    private void Run()
    {
        while (true)
        {
            Action? callback = null;
            long remaining = -1;
            lock (_gate)
            {
                if (_due.TryPeek(out _, out var head))
                {
                    remaining = Math.Max(0, head.Deadline - Stopwatch.GetTimestamp());
                    if (remaining == 0)
                    {
                        callback = _due.Dequeue();
                    }
                }
            }

            if (callback is not null)
            {
                callback();
                continue;
            }

            if (remaining < 0)
            {
                _wake.WaitOne();
                continue;
            }

            var microseconds = remaining * 1_000_000 / Stopwatch.Frequency;
            if (microseconds > 2200)
            {
                // Coarse wait for the bulk; an earlier timer wakes the thread.
                _wake.WaitOne((int)((microseconds - 1200) / 1000));
            }
            else if (microseconds > 100)
            {
                // Only this thread yields, however many timers are pending.
                Thread.Sleep(0);
            }
            else
            {
                Thread.SpinWait(64);
            }
        }
    }
}
