// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Diagnostics;

namespace SharpEmu.Libs.VideoOut;

// The window's thread also records the command stream (VulkanVideoPresenter.Render), so a draw or dispatch that waits
// there for a host compile kept the window's messages unread for the whole compile, and Windows marks a window that
// reads none for 5 s "Not responding" (a 2.3 MB compute module compiled for 30 to 85 s in session 7359). A wait on the
// thread that registered the window's event pump runs that pump between slices of the wait; a wait on any other thread,
// or inside the pump itself, only waits.
internal static class HostWindowPump
{
    private static readonly TimeSpan DefaultInterval = TimeSpan.FromMilliseconds(50);
    private static Registration? _current;
    [ThreadStatic]
    private static bool _pumping;

    // Registers the calling thread's event pump until the result is disposed.
    public static IDisposable Register(Action pump, TimeSpan interval = default)
    {
        var registration = new Registration(pump, interval > TimeSpan.Zero ? interval : DefaultInterval, Environment.CurrentManagedThreadId);
        Volatile.Write(ref _current, registration);
        return registration;
    }

    // Waits until the task completes, faulted or not; a failure surfaces where its result is taken.
    public static void Wait(Task task) => Wait(task, Timeout.InfiniteTimeSpan);

    // Waits at most bound (Timeout.InfiniteTimeSpan: no bound) and reports whether the task completed.
    public static bool Wait(Task task, TimeSpan bound) => Wait(slice => Task.WaitAny([task], slice) >= 0, bound);

    public static void Wait(ManualResetEventSlim done) => Wait(done.Wait, Timeout.InfiniteTimeSpan);

    private static bool Wait(Func<TimeSpan, bool> wait, TimeSpan bound)
    {
        var registration = Volatile.Read(ref _current);
        if (registration is null || registration.ThreadId != Environment.CurrentManagedThreadId || _pumping)
        {
            return wait(bound);
        }

        var bounded = bound != Timeout.InfiniteTimeSpan;
        var started = Stopwatch.GetTimestamp();
        var pumps = 0;
        try
        {
            while (true)
            {
                var slice = registration.Interval;
                if (bounded)
                {
                    var left = bound - Stopwatch.GetElapsedTime(started);
                    if (left <= TimeSpan.Zero)
                    {
                        return wait(TimeSpan.Zero);
                    }

                    if (left < slice) slice = left;
                }

                if (wait(slice))
                {
                    return true;
                }

                pumps++;
                _pumping = true;
                try
                {
                    registration.Pump();
                }
                finally
                {
                    _pumping = false;
                }
            }
        }
        finally
        {
            var waited = Stopwatch.GetElapsedTime(started);
            if (waited >= ReportedWait)
            {
                Console.Error.WriteLine(
                    $"[GPU][INFO][WINDOW_PUMP] The window's thread waited {waited.TotalMilliseconds:F0} ms for host work and read its events {pumps} times.");
            }
        }
    }

    // Windows marks a window "Not responding" once it has read no message for 5 s.
    private static readonly TimeSpan ReportedWait = TimeSpan.FromSeconds(5);

    private sealed class Registration(Action pump, TimeSpan interval, int threadId) : IDisposable
    {
        public Action Pump { get; } = pump;
        public TimeSpan Interval { get; } = interval;
        public int ThreadId { get; } = threadId;

        public void Dispose() => Interlocked.CompareExchange(ref _current, null, this);
    }
}
