// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Diagnostics;
using Microsoft.Win32.SafeHandles;
using SharpEmu.Libs.Kernel;

namespace SharpEmu.Core.Cpu.Native;

internal sealed class IdleThreadMonitor(
    Func<IReadOnlyList<IdleThreadMonitor.GuestThread>> snapshotThreads,
    Func<IReadOnlyList<(ulong Start, ulong End)>> snapshotGuestCode,
    ulong threadPointerSlot)
{
    internal readonly record struct GuestThread(int HostThreadId, ulong ThreadPointer, ulong StackStart, ulong StackEnd, string Name)
    {
        private const ulong UnknownStackBytes = 0x10000;

        internal (ulong Start, ulong End) StackAround(ulong stackPointer) =>
            stackPointer >= StackStart && stackPointer < StackEnd
                ? (StackStart, StackEnd)
                : (stackPointer - UnknownStackBytes, stackPointer + UnknownStackBytes);
    }

    private const double SuspiciousShare = 0.4;
    private const int LongestBackoffPeriods = 100;

    private sealed class Suspect
    {
        public ulong Cycles;
        public long Seen;
        public int Backoff = 1;
        public long NextProof;
    }

    private readonly Dictionary<int, Suspect> _suspects = [];
    private readonly HashSet<ulong> _provenOnce = [];
    private volatile bool _stopping;

    internal void Start() =>
        new Thread(Run) { IsBackground = true, Name = "SharpEmu idle loop monitor" }.Start();

    internal void Stop() => _stopping = true;

    private void Run()
    {
        var guard = new IdleSleepGuard(CreateMachine);
        IReadOnlyList<GuestThread> threads = [];
        for (var period = 0L; !_stopping; period++)
        {
            guard.WatchForOnePeriod(threads);
            threads = snapshotThreads();
            foreach (var thread in threads)
            {
                Inspect(thread, period);
            }

            if (_suspects.Count > threads.Count * 2)
            {
                var running = threads.Select(static thread => thread.HostThreadId).ToHashSet();
                foreach (var gone in _suspects.Keys.Where(id => !running.Contains(id)).ToArray())
                {
                    _suspects.Remove(gone);
                }
            }
        }
    }

    private void Inspect(in GuestThread thread, long period)
    {
        using var handle = DirectExecutionBackend.OpenThreadForContext((uint)thread.HostThreadId);
        if (handle is null || !DirectExecutionBackend.TryReadThreadCycles(handle, out var cycles))
        {
            return;
        }

        var now = Stopwatch.GetTimestamp();
        if (!_suspects.TryGetValue(thread.HostThreadId, out var suspect))
        {
            _suspects.Add(thread.HostThreadId, new Suspect { Cycles = cycles, Seen = now });
            return;
        }

        var elapsed = (double)(now - suspect.Seen) / Stopwatch.Frequency * KernelRuntimeCompatExports.HostTscFrequency;
        var share = (cycles - suspect.Cycles) / elapsed;
        suspect.Cycles = cycles;
        suspect.Seen = now;
        if (share < SuspiciousShare || period < suspect.NextProof)
        {
            return;
        }

        if (TryHandle(thread, handle))
        {
            suspect.Backoff = LongestBackoffPeriods;
        }

        suspect.NextProof = period + suspect.Backoff;
        suspect.Backoff = Math.Min(suspect.Backoff * 2, LongestBackoffPeriods);
    }

    private bool TryHandle(in GuestThread thread, SafeWaitHandle handle)
    {
        var state = new GuestMachineState();
        if (!DirectExecutionBackend.TryCaptureGuestState(handle, state) || !IsGuestCode(state.InstructionPointer))
        {
            return false;
        }

        var stack = thread.StackAround(state.StackPointer);
        var loop = IdleLoopProver.Prove(CreateMachine(thread, state), stack.Start, stack.End, out _);
        if (loop is null)
        {
            return false;
        }

        if (IdleWaitHooks.IsInstalled(loop))
        {
            return true;
        }

        if (_provenOnce.Add(loop.WaitCalls[0]))
        {
            return false;
        }

        var installed = IdleWaitHooks.TryInstall(loop, IdleWaitHooks.SingleWaiter);
        Console.Error.WriteLine(
            $"[LOADER][INFO] Idle guest loop at 0x{loop.WaitCalls[0]:X} {(installed ? "waits without spinning" : "keeps spinning")}: " +
            $"thread='{thread.Name}' round={loop.Instructions} instructions work_calls={loop.WorkCalls.Length}");
        return installed;
    }

    private GuestCodeInterpreter CreateMachine(GuestThread thread, GuestMachineState state) => new(
        state,
        DirectExecutionBackend.TryReadGuestBytes,
        IsGuestCode,
        IdleWaitHooks.ResolveTarget,
        thread.ThreadPointer,
        threadPointerSlot,
        KernelRuntimeCompatExports.TryReadHostTsc(out var clock) ? clock : 0);

    private bool IsGuestCode(ulong address)
    {
        foreach (var (start, end) in snapshotGuestCode())
        {
            if (address >= start && address < end) return true;
        }

        return false;
    }
}
