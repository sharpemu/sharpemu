// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE;

namespace SharpEmu.Libs.Gpu.Buffers;

// Copies guest bytes into mapped staging memory with a few helper threads; the calling thread copies
// too. Pieces are taken one at a time and the caller waits only for pieces a helper has taken, so a
// helper that the guest's threads keep from running costs no more than its share. One thread runs it.
internal sealed unsafe class ParallelGuestCopy(ICpuMemory guest, int helperCount) : IDisposable
{
    internal readonly record struct Piece(ulong Address, nint Destination, int Length);

    internal delegate bool Reader(ulong address, Span<byte> destination);

    // One run. A helper that wakes after it ended finds every piece taken and never reads them.
    private sealed class Job(Piece[] pieces, int count, Reader read)
    {
        public readonly Reader Read = read;
        public readonly Piece[] Pieces = pieces;
        public readonly int Count = count;
        public int Next;
        public int Done;
        public volatile bool Failed;
    }

    private readonly Reader _readGuest = guest.TryRead;

    // Wakes the helpers for a job and the caller when a helper completes the last piece.
    private readonly object _gate = new();
    private Thread[]? _helpers;
    private Job? _job;
    private Job? _started;
    private long _jobs;
    private bool _stopping;

    // Copies the first count pieces, with the helpers when parallel is set. False when a read failed:
    // the caller stages those bytes again where the failure is reported. read replaces the plain read of guest memory; the
    // helpers call it too.
    public bool Run(Piece[] pieces, int count, bool parallel, Reader? read = null)
    {
        var job = new Job(pieces, count, read ?? _readGuest);
        if (parallel && helperCount > 0 && count > 1 && !Volatile.Read(ref _stopping))
        {
            lock (_gate)
            {
                StartHelpers();
                _job = job;
                _jobs++;
                Monitor.PulseAll(_gate);
            }
        }

        Copy(job, helper: false);
        return Wait(job);
    }

    // The caller keeps the pieces and their destinations alive through Finish. Wake one helper for a sweep.
    public bool TryStart(Piece[] pieces, int count, Reader read)
    {
        if (helperCount == 0) return false;
        lock (_gate)
        {
            if (_stopping) return false;
            StartHelpers();
            _job = new Job(pieces, count, read);
            Volatile.Write(ref _started, _job);
            _jobs++;
            Monitor.Pulse(_gate);
            return true;
        }
    }

    // Any waiter can take pieces the helper has not reached. A failed job stays failed for every later submission.
    public bool Finish()
    {
        if (Volatile.Read(ref _started) is not { } job) return true;
        Copy(job, helper: true);
        if (!Wait(job)) return false;
        Interlocked.CompareExchange(ref _started, null, job);
        return true;
    }

    private bool Wait(Job job)
    {
        var count = job.Count;
        if (Volatile.Read(ref job.Done) != count)
        {
            var spinner = new SpinWait();
            while (Volatile.Read(ref job.Done) != count && !spinner.NextSpinWillYield)
            {
                spinner.SpinOnce(sleep1Threshold: -1);
            }

            lock (_gate)
            {
                while (Volatile.Read(ref job.Done) != count)
                {
                    Monitor.Wait(_gate);
                }
            }
        }

        return !job.Failed;
    }

    private void StartHelpers()
    {
        if (_helpers is not null)
        {
            return;
        }

        _helpers = new Thread[helperCount];
        for (var index = 0; index < helperCount; index++)
        {
            _helpers[index] = new Thread(HelperLoop) { IsBackground = true, Name = $"SharpEmu staging copy {index}" };
            _helpers[index].Start();
        }
    }

    private void Copy(Job job, bool helper)
    {
        int index;
        while ((index = Interlocked.Increment(ref job.Next) - 1) < job.Count)
        {
            var piece = job.Pieces[index];
            try
            {
                if (!job.Read(piece.Address, new Span<byte>((void*)piece.Destination, piece.Length)))
                {
                    job.Failed = true;
                }
            }
            catch (Exception)
            {
                job.Failed = true;
            }

            // A locked increment: the piece's stores into the staging memory are visible before the
            // caller, seeing the count, records the copies that read them.
            if (Interlocked.Increment(ref job.Done) == job.Count && helper)
            {
                lock (_gate)
                {
                    Monitor.PulseAll(_gate);
                }
            }
        }
    }

    private void HelperLoop()
    {
        SharpEmu.HLE.Host.HostLaneReservation.ApplyToHostWorkerThread();
        var seen = 0L;
        while (true)
        {
            Job job;
            lock (_gate)
            {
                while (!_stopping && _jobs == seen)
                {
                    Monitor.Wait(_gate);
                }

                if (_stopping)
                {
                    return;
                }

                seen = _jobs;
                job = _job!;
            }

            Copy(job, helper: true);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _stopping = true;
            Monitor.PulseAll(_gate);
        }

        _ = Finish();
        if (_helpers is not null)
            foreach (var thread in _helpers) thread.Join();
    }
}
