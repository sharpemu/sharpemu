// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Diagnostics;

namespace SharpEmu.Core.Cpu.Native;

internal sealed class IdleSleepGuard(Func<IdleThreadMonitor.GuestThread, GuestMachineState, GuestCodeInterpreter> createMachine)
{
    private const int PeriodMilliseconds = 100;
    private const int DoubtMilliseconds = 10;
    private const int DoubtsPerStep = 2;
    private const int SleepersPerPeriod = 3;
    private const int WorkerPoolSleepers = 4;
    private const int MissedWorkLimit = 24;
    private const int WaitingCredit = 3;
    private const int AwakeCredit = 1;
    private const int ShortestAwakePeriods = 100;

    private readonly record struct Doubt(ulong WaitCall, long Sleep, int Missed);

    private readonly Dictionary<int, Doubt> _doubts = [];
    private readonly Dictionary<(int Index, ulong WaitCall), (long End, int Periods)> _awake = [];
    private readonly HashSet<ulong> _workerPools = [];
    private int _lastSleeper = -1;
    private long _period;

    internal void WatchForOnePeriod(IReadOnlyList<IdleThreadMonitor.GuestThread> threads)
    {
        _period++;
        foreach (var ((index, waitCall), awake) in _awake)
        {
            if (awake.End == _period) IdleWaitHooks.AllowSleep(index, waitCall, true);
        }

        var started = Stopwatch.GetTimestamp();
        do
        {
            Thread.Sleep(_doubts.Count == 0 ? PeriodMilliseconds : DoubtMilliseconds);
            if (!IdleWaitHooks.IsInUse)
            {
                return;
            }

            LeaveTimerTick();
            foreach (var index in _doubts.OrderByDescending(static doubt => doubt.Value.Missed).Take(DoubtsPerStep).Select(static doubt => doubt.Key).ToArray())
            {
                Check(index, threads);
            }
        }
        while (Stopwatch.GetElapsedTime(started).TotalMilliseconds < PeriodMilliseconds);

        for (var count = 0; count < SleepersPerPeriod && IdleWaitHooks.TryFindSleeper(ref _lastSleeper); count++)
        {
            Check(_lastSleeper, threads);
        }
    }

    private static void LeaveTimerTick()
    {
        var end = Stopwatch.GetTimestamp() + Random.Shared.NextInt64(Stopwatch.Frequency / 1000);
        while (Stopwatch.GetTimestamp() < end)
        {
            Thread.SpinWait(16);
        }
    }

    private void Check(int index, IReadOnlyList<IdleThreadMonitor.GuestThread> threads)
    {
        var doubt = _doubts.GetValueOrDefault(index);
        var state = new GuestMachineState();
        var change = -AwakeCredit;
        if (IdleWaitHooks.TryReadSleeper(index, state, out var sleeper))
        {
            if (sleeper.Sleep == doubt.Sleep)
            {
                return;
            }

            AllowLongSleepsInWorkerPool(sleeper.WaitCall);
            change = MissesWork(sleeper, state, threads) ? 1 : -WaitingCredit;
            doubt = new Doubt(sleeper.WaitCall, sleeper.Sleep, sleeper.WaitCall == doubt.WaitCall ? doubt.Missed : 0);
        }

        doubt = doubt with { Missed = doubt.Missed + change };
        if (doubt.Missed >= MissedWorkLimit)
        {
            KeepAwake(sleeper);
            doubt = default;
        }

        if (doubt.Missed > 0)
        {
            _doubts[index] = doubt;
        }
        else
        {
            _doubts.Remove(index);
        }
    }

    private void AllowLongSleepsInWorkerPool(ulong waitCall)
    {
        if (!_workerPools.Contains(waitCall) && IdleWaitHooks.CountSleepers(waitCall) >= WorkerPoolSleepers)
        {
            _workerPools.Add(waitCall);
            IdleWaitHooks.SetPolicy(waitCall, IdleWaitHooks.WorkerPool);
            Console.Error.WriteLine($"[LOADER][INFO] Idle guest loop at 0x{waitCall:X} belongs to a worker pool.");
        }
    }

    private bool MissesWork(in IdleWaitHooks.Sleeper sleeper, GuestMachineState state, IReadOnlyList<IdleThreadMonitor.GuestThread> threads)
    {
        foreach (var thread in threads)
        {
            if (thread.HostThreadId == sleeper.HostThreadId)
            {
                var stack = thread.StackAround(state.StackPointer);
                return !IdleLoopProver.StillWaits(createMachine(thread, state), sleeper.Instructions, stack.Start, stack.End);
            }
        }

        return false;
    }

    private void KeepAwake(in IdleWaitHooks.Sleeper sleeper)
    {
        var key = (sleeper.Index, sleeper.WaitCall);
        var periods = _awake.TryGetValue(key, out var earlier) ? earlier.Periods * 2 : ShortestAwakePeriods;
        _awake[key] = (_period + periods, periods);
        IdleWaitHooks.AllowSleep(sleeper.Index, sleeper.WaitCall, false);
        Console.Error.WriteLine(
            $"[LOADER][INFO] Idle guest loop at 0x{sleeper.WaitCall:X} spins for {periods * PeriodMilliseconds / 1000} s: host thread {sleeper.HostThreadId} had work waiting while it slept.");
    }
}
