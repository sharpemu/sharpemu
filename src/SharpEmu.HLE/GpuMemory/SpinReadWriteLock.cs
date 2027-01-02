// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.Host;

namespace SharpEmu.HLE.GpuMemory;

public sealed class SpinReadWriteLock(int patientTurns = SpinReadWriteLock.PatientTurns)
{
    private const int Writer = -1;
    // A few microseconds. A guest thread that stores under an image waits this long in its fault.
    private const int PatientTurns = 64;

    private int _state;
    private int _writersWaiting;
    private int _owner;

    public readonly ref struct ReadHeld
    {
        private readonly SpinReadWriteLock? _lock;

        internal ReadHeld(SpinReadWriteLock? held) => _lock = held;

        public void Dispose() => _lock?.ExitRead();
    }

    public readonly ref struct WriteHeld
    {
        private readonly SpinReadWriteLock _lock;

        internal WriteHeld(SpinReadWriteLock held)
        {
            _lock = held;
            held.EnterWrite();
        }

        public void Dispose() => _lock.ExitWrite();
    }

    public ReadHeld Read()
    {
        if (Volatile.Read(ref _owner) == Environment.CurrentManagedThreadId)
        {
            return new ReadHeld(null);
        }

        EnterRead();
        return new ReadHeld(this);
    }

    public WriteHeld Hold() => new(this);

    public bool IsWriteHeldByCurrentThread => Volatile.Read(ref _owner) == Environment.CurrentManagedThreadId;

    public void EnterRead()
    {
        for (var turns = 0; ; RegionLock.WaitTurn(ref turns))
        {
            var state = Volatile.Read(ref _state);
            if (state >= 0 && Volatile.Read(ref _writersWaiting) == 0 && Interlocked.CompareExchange(ref _state, state + 1, state) == state)
            {
                return;
            }
        }
    }

    public void ExitRead() => Interlocked.Decrement(ref _state);

    public void EnterWrite()
    {
        var thread = Environment.CurrentManagedThreadId;
        if (Volatile.Read(ref _owner) == thread)
        {
            PageGuard.OnFatal("Cannot acquire the region lock twice on the same thread.");
            return;
        }

        // Of the writers that have to wait only the render thread holds new readers back at once: the title waits for it, and it keeps its processor where one
        // is reserved. Behind any other writer the readers would stand for as long as the system runs something else in its place, so that one first looks for a
        // moment without readers. Not for long, because the title waits for it, too.
        if (Interlocked.CompareExchange(ref _state, Writer, 0) != 0)
        {
            var insists = false;
            for (var turns = 0; Volatile.Read(ref _state) != 0 || Interlocked.CompareExchange(ref _state, Writer, 0) != 0; RegionLock.WaitTurn(ref turns))
            {
                if (insists || (turns < patientTurns && !HostLaneReservation.IsRenderThread)) continue;
                insists = true;
                // The readers stand from here on, so it spins again before it gives its processor away.
                turns = 0;
                Interlocked.Increment(ref _writersWaiting);
            }

            if (insists) Interlocked.Decrement(ref _writersWaiting);
        }

        Volatile.Write(ref _owner, thread);
    }

    public void ExitWrite()
    {
        if (Volatile.Read(ref _owner) != Environment.CurrentManagedThreadId)
        {
            PageGuard.OnFatal("Only the thread that holds the region lock can release it.");
            return;
        }

        Volatile.Write(ref _owner, 0);
        Volatile.Write(ref _state, 0);
    }
}
