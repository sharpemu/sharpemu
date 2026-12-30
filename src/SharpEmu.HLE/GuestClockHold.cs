// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SharpEmu.HLE;

// The guest clock stands still while the GPU command stream waits for a shader program to be planned, translated or
// built: a console prepares no programs, so that time is not the game's. Without the hold, a frame that first uses a
// thousand programs lasts many guest seconds, and a title whose scenes run on the clock (a cutscene's shots, a streamer's
// per-frame budget, a watchdog) moves on while nothing was drawn or requested. While held, the process time and the
// monotonic clocks do not move, guest sleeps last until the guest time they asked for has passed, and blocking audio
// outputs wait. The wall clock and the TSC keep running: the TSC follows the host on every path, as guest code reads it
// without the kernel (its import and its RDTSC instructions run natively) and a TSC the kernel held would disagree with
// those reads. Holding the native reads too is left for later. Nested and concurrent holds share one pause.
// SHARPEMU_PAUSE_ON_COMPILE=0 turns off the holds for shader programs (Scope); other holders, such as the frame pacer,
// pause the clock all the same.
public static unsafe class GuestClockHold
{
    internal const int NativeSequenceOffset = 0;
    internal const int NativePausedOffset = 8;
    internal const int NativeHeldStopwatchOffset = 16;
    internal const int NativeHeldTscOffset = 24;
    private const int NativeStateSize = 64;

    public static bool CompileHolds { get; internal set; } =
        Environment.GetEnvironmentVariable("SHARPEMU_PAUSE_ON_COMPILE") != "0";

    private static readonly object Gate = new();
    private static int _depth;
    // Odd while a pause begins or ends: readers retry.
    private static int _sequence;
    private static int _paused;
    // Gate serializes writers. Acquire/release accesses publish each outer clock transition.
    private static long _generation;
    private static long _pausedAtStopwatch;
    private static long _heldStopwatch;
    // A display boundary is at most one refresh interval (at most one second) behind its poll.
    private static readonly List<(long Start, long End)> RecentPauses = [];
    private static long _nextTrim;
    private static long _discardedThrough;
    private static ulong _pausedAtTsc;
    private static ulong _heldTsc;
    // Guest reads of the process time counter in the current pause, one tick each. Resume keeps them on the guest clock, so
    // it never steps back.
    private static long _heldTscReads;
    private static Func<ulong> _rawTsc = static () => unchecked((ulong)Stopwatch.GetTimestamp());

    internal static readonly nint NativeState = AllocateNativeState();

    private static nint AllocateNativeState()
    {
        var state = NativeMemory.AlignedAlloc(NativeStateSize, NativeStateSize);
        NativeMemory.Clear(state, NativeStateSize);
        return (nint)state;
    }

    private static void PublishNativeState()
    {
        var state = (byte*)NativeState;
        Volatile.Write(ref *(long*)(state + NativePausedOffset), Volatile.Read(ref _paused));
        Volatile.Write(ref *(long*)(state + NativeHeldStopwatchOffset), Volatile.Read(ref _heldStopwatch));
        Volatile.Write(ref *(ulong*)(state + NativeHeldTscOffset), Volatile.Read(ref _heldTsc));
        Volatile.Write(ref *(long*)(state + NativeSequenceOffset), Volatile.Read(ref _sequence));
    }

    // The host counter the guest TSC is read from. Set once by the kernel before the first pause.
    public static void SetTscSource(Func<ulong> rawTsc)
    {
        lock (Gate)
        {
            if (_depth != 0 || _heldTsc != 0)
                return;
            _rawTsc = rawTsc;
        }
    }

    public static bool Paused => Volatile.Read(ref _paused) != 0;

    // Counts the pauses that began and the holds that ended: a sleeper compares it before and after its host sleep, so a
    // sleep that a hold began or ended in checks the guest time that passed (one that began held and outlasted the hold
    // would otherwise return as soon as it is no longer paused).
    public static long Generation => Volatile.Read(ref _generation);

    // The generation and whether a pause is on, read together: a pause that begins or ends between two separate reads
    // could pair the generation from before it with the pause state after it.
    private static (long Generation, bool Paused) PauseState()
    {
        for (;;)
        {
            var sequence = Volatile.Read(ref _sequence);
            if ((sequence & 1) != 0) continue;
            var generation = Interlocked.Read(ref _generation);
            var paused = Volatile.Read(ref _paused) != 0;
            if (Volatile.Read(ref _sequence) == sequence) return (generation, paused);
        }
    }

    public static void Pause()
    {
        lock (Gate)
        {
            if (_depth++ != 0) return;
            Interlocked.Increment(ref _sequence);
            PublishNativeState();
            // Publish the hold before sampling its start. An expiring wait then either precedes the
            // pause or checks guest time through the sequence, even if sampling the host counter stalls.
            Interlocked.Increment(ref _generation);
            Volatile.Write(ref _pausedAtStopwatch, Stopwatch.GetTimestamp());
            Volatile.Write(ref _pausedAtTsc, _rawTsc());
            Volatile.Write(ref _heldTscReads, 0);
            Volatile.Write(ref _paused, 1);
            Interlocked.Increment(ref _sequence);
            PublishNativeState();
        }
    }

    internal static event Action? Resumed;

    public static void Resume()
    {
        lock (Gate)
        {
            if (_depth == 0 || --_depth != 0) return;
            var nowStopwatch = Stopwatch.GetTimestamp();
            var nowTsc = _rawTsc();
            Interlocked.Increment(ref _sequence);
            PublishNativeState();
            var pausedAt = Volatile.Read(ref _pausedAtStopwatch);
            Volatile.Write(ref _heldStopwatch, Volatile.Read(ref _heldStopwatch) + Math.Max(0, nowStopwatch - pausedAt));
            var passedTsc = Volatile.Read(ref _pausedAtTsc) + (ulong)Volatile.Read(ref _heldTscReads);
            Volatile.Write(ref _heldTsc, Volatile.Read(ref _heldTsc) + (nowTsc > passedTsc ? nowTsc - passedTsc : 0));
            Volatile.Write(ref _paused, 0);
            Volatile.Write(ref _generation, unchecked(_generation + 1));
            Interlocked.Increment(ref _sequence);
            PublishNativeState();

            if (nowStopwatch >= _nextTrim)
            {
                var expired = 0;
                while (expired < RecentPauses.Count && RecentPauses[expired].End <= nowStopwatch - Stopwatch.Frequency)
                    expired++;
                if (expired != 0)
                {
                    _discardedThrough = RecentPauses[expired - 1].End;
                    RecentPauses.RemoveRange(0, expired);
                }
                _nextTrim = nowStopwatch + Stopwatch.Frequency;
            }
            RecentPauses.Add((pausedAt, nowStopwatch));
        }
        Resumed?.Invoke();
    }

    // Holds the guest clock for the scope's lifetime, while the command stream waits for a shader program.
    public readonly struct Scope : IDisposable
    {
        private readonly bool _held;

        private Scope(bool held) => _held = held;

        public static Scope Begin()
        {
            if (!CompileHolds) return default;
            Pause();
            return new Scope(true);
        }

        public void Dispose()
        {
            if (_held) Resume();
        }
    }

    // Stopwatch.GetTimestamp() on the guest clock.
    public static long GuestStopwatchTicks()
    {
        for (;;)
        {
            var sequence = Volatile.Read(ref _sequence);
            if ((sequence & 1) != 0) continue;
            var paused = Volatile.Read(ref _paused) != 0;
            var value = paused ? Volatile.Read(ref _pausedAtStopwatch) : Stopwatch.GetTimestamp();
            var held = Volatile.Read(ref _heldStopwatch);
            if (Volatile.Read(ref _sequence) != sequence) continue;
            return value - held;
        }
    }

    // An armed relative wait needs the host deadline and the guest deadline at the same instant.
    internal static long ReadWaitStart(out long host, out long generation)
    {
        for (;;)
        {
            var sequence = Volatile.Read(ref _sequence);
            if ((sequence & 1) != 0) continue;
            host = Stopwatch.GetTimestamp();
            generation = Generation;
            var guest = (generation & 1) != 0 ? Volatile.Read(ref _pausedAtStopwatch) : host;
            guest -= Volatile.Read(ref _heldStopwatch);
            if (Volatile.Read(ref _sequence) == sequence) return guest;
        }
    }

    // Counts the part of the interval covered by the recent pause history and the current pause.
    internal static long HeldStopwatchTicks(long from, long to, out bool complete)
    {
        lock (Gate)
        {
            complete = from >= _discardedThrough;
            var held = _paused != 0 ? Math.Max(0, to - Math.Max(from, _pausedAtStopwatch)) : 0;
            for (var i = RecentPauses.Count - 1; i >= 0; i--)
            {
                var pause = RecentPauses[i];
                if (pause.End <= from) break;
                held += Math.Max(0, Math.Min(to, pause.End) - Math.Max(from, pause.Start));
            }
            return held;
        }
    }

    // The raw TSC reading on the guest clock: the process time counts it.
    public static ulong GuestTsc() => GuestTsc(guestRead: false);

    // The same reading for a guest call. A console never returns one counter value twice, and a title that divides by the
    // difference of two reads faults on it, so each guest read in a pause moves the clock one tick.
    public static ulong ReadGuestTsc() => GuestTsc(guestRead: true);

    private static ulong GuestTsc(bool guestRead)
    {
        for (;;)
        {
            var sequence = Volatile.Read(ref _sequence);
            if ((sequence & 1) != 0) continue;
            var paused = Volatile.Read(ref _paused) != 0;
            var value = _rawTsc();
            if (paused)
            {
                var reads = guestRead ? Interlocked.Increment(ref _heldTscReads) : Volatile.Read(ref _heldTscReads);
                value = Volatile.Read(ref _pausedAtTsc) + (ulong)reads;
            }

            var held = Volatile.Read(ref _heldTsc);
            if (Volatile.Read(ref _sequence) != sequence) continue;
            return value > held ? value - held : 0;
        }
    }

    // After a host sleep that began at guest Stopwatch time `start` (and pause generation `generation`): a sleep a hold
    // overlapped lasts until `duration` Stopwatch ticks of guest time have passed, so the sleeper does not wake while the
    // guest clock stands still.
    public static void FinishSleep(long start, long generation, long duration)
    {
        var (current, paused) = PauseState();
        if (current == generation && !paused) return;
        var end = start > long.MaxValue - duration ? long.MaxValue : start + duration;
        for (;;)
        {
            var remaining = end - GuestStopwatchTicks();
            if (remaining <= 0 && !Paused) return;
            var milliseconds = remaining <= 0 ? 1 : (int)Math.Clamp(remaining * 1000 / Stopwatch.Frequency, 1, 10);
            Thread.Sleep(milliseconds);
        }
    }

    // The end of a guest sleep after its host sleep, for both holds. The compile stall holds a long sleep first, while a
    // frame waits on the host, with its own threshold, grace, cap and report, the cap counted from the end of the host
    // sleep. This hold then keeps the sleep until the guest time it asked for has passed. Each waits only while its own
    // condition holds, so a sleep both would hold returns when the later of the two lets it go, never after the one and
    // then the other in full. With either off, the other's hold is the whole of it.
    internal static void FinishSleep(HostCompileStall stall, TimeSpan requested, long start, long generation, long duration)
    {
        stall.HoldLongSleep(requested);
        FinishSleep(start, generation, duration);
    }

    // Blocks while the guest clock stands still: an output that blocks on the device does not let blocks through during a
    // hold, nor build a debt to catch up on afterwards.
    public static void WaitWhilePaused()
    {
        while (Paused)
            Thread.Sleep(1);
    }
}
