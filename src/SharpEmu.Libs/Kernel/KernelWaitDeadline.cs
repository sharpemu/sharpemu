// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Diagnostics;
using SharpEmu.HLE;

namespace SharpEmu.Libs.Kernel;

// The original host timeout controls an uninterrupted wait, including its host timer resolution.
internal readonly struct KernelWaitDeadline(long guestEnd, long generation)
{
    private const int ClockMonotonic = 4;
    private const ulong NanosecondsPerSecond = 1_000_000_000;

    public static KernelWaitDeadline Absolute(int clock, long seconds, long nanoseconds, out uint hostMicroseconds)
    {
        var initialGeneration = GuestClockHold.Generation;
        KernelRuntimeCompatExports.GetClockTime(clock, out var nowSeconds, out var nowNanoseconds);
        var deltaSeconds = seconds - nowSeconds;
        if (deltaSeconds < 0)
            hostMicroseconds = 0;
        else if (deltaSeconds > uint.MaxValue / 1_000_000L + 1)
            hostMicroseconds = uint.MaxValue;
        else
        {
            var remaining = deltaSeconds * (long)NanosecondsPerSecond + nanoseconds - nowNanoseconds;
            hostMicroseconds = remaining <= 0 ? 0 : (uint)Math.Min((remaining + 999) / 1000, uint.MaxValue);
        }

        if (clock != ClockMonotonic) return default; // CLOCK_REALTIME keeps its host deadline through a hold.
        var ticks = (UInt128)(ulong)seconds * (ulong)Stopwatch.Frequency + TicksFromNanoseconds(nanoseconds);
        var end = (UInt128)(ulong)KernelRuntimeCompatExports.MonotonicClockOrigin + ticks;
        return new((long)UInt128.Min(end, (ulong)long.MaxValue), initialGeneration);
    }

    public static KernelWaitDeadline AfterMicroseconds(uint duration, out long hostDeadline)
    {
        var ticks = GuestThreadExecution.TimeoutStopwatchTicks(TimeSpan.FromMicroseconds(duration));
        var start = GuestClockHold.ReadWaitStart(out var hostStart, out var initialGeneration);
        hostDeadline = AddTicks(hostStart, ticks);
        return new(AddTicks(start, ticks), initialGeneration);
    }

    public static KernelWaitDeadline AfterNanoseconds(long duration)
    {
        var ticks = (long)UInt128.Min(TicksFromNanoseconds(duration), (ulong)long.MaxValue);
        var start = GuestClockHold.ReadWaitStart(out _, out var initialGeneration);
        return new(AddTicks(start, ticks), initialGeneration);
    }

    private static UInt128 TicksFromNanoseconds(long ns) =>
        ((UInt128)(ulong)ns * (ulong)Stopwatch.Frequency + NanosecondsPerSecond - 1) / NanosecondsPerSecond;

    private static long AddTicks(long start, long ticks) => start + Math.Min(ticks, long.MaxValue - start);

    // While held, even the initial host estimate has to be checked at expiry.
    public long InitialClockGeneration => guestEnd == 0 ? IGuestThreadBlockWaiter.NoGuestClockDeadline : generation & ~1L;

    public bool OverlappedHold => OverlappedHoldAt(GuestClockHold.Generation);

    // Each outer pause begins an odd generation and ends in the following even generation.
    public bool OverlappedHoldAt(long observed) => guestEnd != 0 && ((generation & 1) != 0 || generation != observed);

    public long RemainingTicks => Math.Max(0, guestEnd - GuestClockHold.GuestStopwatchTicks());

    public uint RemainingMicroseconds()
    {
        var frequency = (ulong)Stopwatch.Frequency;
        var microseconds = ((UInt128)(ulong)RemainingTicks * 1_000_000 + frequency - 1) / frequency;
        return (uint)UInt128.Min(microseconds, uint.MaxValue);
    }

    public uint RemainingAfterHostTimeout() => OverlappedHold ? RemainingMicroseconds() : 0;
}
