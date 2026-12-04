// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Diagnostics;

namespace SharpEmu.Libs.Kernel;

/// <summary>
/// Runs every guest-visible timer callback on one dedicated thread. Guest timing (HR timers, pthread
/// condition timeouts, wakeups after a clock hold) must not depend on the .NET thread pool: the pool
/// also runs long shader translations, and under that load timers fired late and waits stalled.
/// Callbacks run on this thread, so they must stay short and never block on guest work.
/// </summary>
internal sealed class GuestTimerThread
{
    private static readonly Lazy<GuestTimerThread> _shared = new(() => new GuestTimerThread("SharpEmu guest timers"));

    private readonly object _gate = new();
    private readonly PriorityQueue<(GuestTimer Timer, long Generation, bool Precise), (long Deadline, long Sequence)> _due = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly Thread _thread;
    private long _sequence;
    private int _stale;
    private volatile GuestTimer? _running;

    public static GuestTimerThread Shared => _shared.Value;

    public GuestTimerThread(string name)
    {
        _thread = new Thread(Run)
        {
            IsBackground = true,
            Name = name,
            Priority = ThreadPriority.AboveNormal,
        };
        _thread.Start();
    }

    /// <summary>Creates a timer that is not armed yet; arm it with <see cref="GuestTimer.Change"/>.</summary>
    public GuestTimer Create(Action callback) => new(this, callback);

    /// <summary>Creates a timer that fires once after <paramref name="nanoseconds"/>.</summary>
    public GuestTimer Schedule(long nanoseconds, Action callback)
    {
        var timer = new GuestTimer(this, callback);
        timer.Change(nanoseconds);
        return timer;
    }

    /// <summary>Runs <paramref name="callback"/> on the timer thread as soon as possible.</summary>
    public void Post(Action callback) => Schedule(0, callback);

    // Timers shorter than this spin through their last two milliseconds (the precision short HR timers need); longer
    // ones sleep until their deadline, with the OS timer's precision.
    private const long PreciseNanoseconds = 1_200_000;

    private bool IsTimerThread => ReferenceEquals(Thread.CurrentThread, _thread);

    // nanoseconds * Frequency overflows a long past ~15 minutes at a 10 MHz counter (a pthread timeout can be 71
    // minutes), so the product is taken in 128 bits and the deadline saturates instead of wrapping into the past.
    internal static long DeadlineAfter(long nanoseconds)
    {
        var now = Stopwatch.GetTimestamp();
        var ticks = (Int128)nanoseconds * Stopwatch.Frequency / 1_000_000_000;
        return ticks >= long.MaxValue - now ? long.MaxValue : now + (long)ticks;
    }

    internal bool Arm(GuestTimer timer, long nanoseconds)
    {
        var deadline = nanoseconds < 0 ? 0 : DeadlineAfter(nanoseconds);
        bool earliest = false;
        lock (_gate)
        {
            if (timer.Cancelled)
                return false;
            Supersede(timer);
            if (nanoseconds >= 0)
            {
                timer.Pending = true;
                // Equal deadlines fire in arming order.
                earliest = !_due.TryPeek(out _, out var head) || deadline < head.Deadline;
                _due.Enqueue((timer, timer.Generation, nanoseconds < PreciseNanoseconds), (deadline, _sequence++));
            }
        }

        if (earliest)
            _wake.Set();
        return true;
    }

    internal void Disarm(GuestTimer timer, bool permanent, bool wait)
    {
        lock (_gate)
        {
            if (permanent)
                timer.Cancelled = true;
            Supersede(timer);
        }

        if (wait && !IsTimerThread)
        {
            var spin = new SpinWait();
            while (ReferenceEquals(_running, timer))
                spin.SpinOnce(sleep1Threshold: -1);
        }
    }

    // Entries stay in the queue until they come due; bumping the generation makes the old one a no-op.
    private void Supersede(GuestTimer timer)
    {
        timer.Generation++;
        if (!timer.Pending)
            return;
        timer.Pending = false;
        if (++_stale > 256 && _stale > _due.Count / 2)
            Compact();
    }

    private void Compact()
    {
        var live = new List<((GuestTimer Timer, long Generation, bool Precise) Item, (long Deadline, long Sequence) Priority)>();
        foreach (var (item, priority) in _due.UnorderedItems)
        {
            if (item.Timer.Generation == item.Generation)
                live.Add((item, priority));
        }

        _due.Clear();
        foreach (var (item, priority) in live)
            _due.Enqueue(item, priority);
        _stale = 0;
    }

    private void Run()
    {
        while (true)
        {
            GuestTimer? due = null;
            long remaining = -1;
            var precise = false;
            lock (_gate)
            {
                while (_due.TryPeek(out var item, out var head))
                {
                    if (item.Timer.Generation != item.Generation)
                    {
                        _due.Dequeue();
                        _stale--;
                        continue;
                    }

                    remaining = Math.Max(0, head.Deadline - Stopwatch.GetTimestamp());
                    precise = item.Precise;
                    if (remaining == 0)
                    {
                        _due.Dequeue();
                        item.Timer.Pending = false;
                        due = item.Timer;
                        _running = due;
                    }
                    break;
                }
            }

            if (due is not null)
            {
                // A callback that throws ends the process, as it did on the thread pool: hiding it would leave a guest
                // waiter that never wakes.
                try
                {
                    due.Callback();
                }
                finally
                {
                    _running = null;
                }
                continue;
            }

            if (remaining < 0)
            {
                _wake.WaitOne();
                continue;
            }

            var microseconds = (long)Int128.Min((Int128)remaining * 1_000_000 / Stopwatch.Frequency, long.MaxValue);
            if (!precise)
            {
                // A long timer sleeps until its deadline, rounded up; an earlier timer wakes the thread.
                _wake.WaitOne((int)Math.Min((microseconds + 999) / 1000, int.MaxValue));
            }
            else if (microseconds > 2200)
            {
                // Coarse wait for the bulk; an earlier timer wakes the thread.
                _wake.WaitOne((int)Math.Min((microseconds - 1200) / 1000, int.MaxValue));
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

/// <summary>A one-shot timer on <see cref="GuestTimerThread"/> that can be re-armed or cancelled.</summary>
internal sealed class GuestTimer
{
    private readonly GuestTimerThread _owner;

    internal GuestTimer(GuestTimerThread owner, Action callback)
    {
        _owner = owner;
        Callback = callback;
    }

    internal Action Callback { get; }

    // Guarded by the owner's gate.
    internal long Generation;
    internal bool Pending;
    internal bool Cancelled;

    /// <summary>
    /// Re-arms the timer to fire once after <paramref name="nanoseconds"/> from now, replacing any pending
    /// deadline; a negative value disarms it. Has no effect after <see cref="Cancel"/>.
    /// </summary>
    public bool Change(long nanoseconds) => _owner.Arm(this, nanoseconds);

    /// <summary>Disarms the timer for good. Does not wait for a callback that is already running.</summary>
    public void Cancel() => _owner.Disarm(this, permanent: true, wait: false);

    /// <summary>
    /// Disarms the timer for good and, unless called from the timer thread itself, waits for a callback
    /// that is already running to return.
    /// </summary>
    public void CancelAndWait() => _owner.Disarm(this, permanent: true, wait: true);
}
