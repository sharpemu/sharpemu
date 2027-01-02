// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers;
using System.Diagnostics;
using SharpEmu.HLE;
using SharpEmu.Libs.VideoOut;

namespace SharpEmu.Libs.Gpu.Buffers;

// Copies guest bytes into mapped staging memory with a few helper threads; the calling thread copies
// too. Pieces are taken one at a time and the caller waits only for pieces a helper has taken, so a
// helper that the guest's threads keep from running costs no more than its share. One thread runs it.
// The helpers do other work in numbered pieces as well.
internal sealed unsafe class ParallelGuestCopy(ICpuMemory guest, int helperCount) : IDisposable
{
    internal readonly record struct Piece(ulong Address, nint Destination, int Length);

    internal delegate bool Reader(ulong address, Span<byte> destination);

    // One run. A helper that wakes after it ended finds every piece taken and never reads them.
    private abstract class Job(int count)
    {
        public readonly int Count = count;
        public int Next;
        public int Done;
        public volatile bool Failed;

        public abstract bool Do(int index);
    }

    private sealed class CopyJob(Piece[] pieces, int count, Reader read, Reader? retry = null) : Job(count)
    {
        public readonly Piece[] Pieces = pieces;
        public readonly Reader? Retry = retry;
        public readonly long Started = retry is not null && VideoOutExports.LogFrameRate ? Stopwatch.GetTimestamp() : 0;
        public readonly List<Piece> FailedPieces = [];

        public override bool Do(int index)
        {
            if (Read(read, Pieces[index])) return true;
            lock (FailedPieces) FailedPieces.Add(Pieces[index]);
            return false;
        }
    }

    private sealed class WorkJob(int count, Action<int> work) : Job(count)
    {
        public override bool Do(int index)
        {
            work(index);
            return true;
        }
    }

    private readonly Reader _readGuest = guest.TryRead;

    // Wakes the helpers for a job and the caller when a helper completes the last piece.
    private readonly object _gate = new();
    private Thread[]? _helpers;
    private Job? _job;
    private readonly List<CopyJob> _started = [];
    private int _nextJob;
    private enum Pending { None, Sweeps, IncludesImages }
    private volatile Pending _pending;
    internal bool HasImages => _pending == Pending.IncludesImages;
    internal Piece? FailedPiece { get; private set; }
    private long _jobs;
    private bool _stopping;

    // Copies the first count pieces, with the helpers when parallel is set. False when a read failed:
    // the caller stages those bytes again where the failure is reported. read replaces the plain read of guest memory; the
    // helpers call it too.
    public bool Run(Piece[] pieces, int count, bool parallel, Reader? read = null) =>
        Run(new CopyJob(pieces, count, read ?? _readGuest), parallel ? helperCount : 0);

    // The same for any work, given the number of the piece. False when it threw for one of them. helpers: how many threads are called.
    public bool Run(int count, int helpers, Action<int> work) => Run(new WorkJob(count, work), Math.Min(helpers, helperCount));

    private bool Run(Job job, int helpers)
    {
        if (helpers > 0 && job.Count > 1 && !Volatile.Read(ref _stopping))
        {
            lock (_gate)
            {
                StartHelpers();
                _job = job;
                _jobs++;
                for (; helpers > 0; helpers--) Monitor.Pulse(_gate);
            }
        }

        Work(job, helper: false);
        return Wait(job);
    }

    // Only the destinations must stay alive through Finish. The caller reuses its piece list at once.
    public bool TryStart(Piece[] pieces, int count, Reader read, Reader? retryImage = null)
    {
        if (helperCount == 0 || count == 0) return false;
        lock (_started)
        lock (_gate)
        {
            if (_stopping) return false;
            StartHelpers();
            var owned = ArrayPool<Piece>.Shared.Rent(count);
            pieces.AsSpan(0, count).CopyTo(owned);
            var job = new CopyJob(owned, count, read, retryImage);
            _started.Add(job);
            _pending = retryImage is not null || HasImages ? Pending.IncludesImages : Pending.Sweeps;
            if (job.Started != 0)
            {
                Interlocked.Increment(ref _images);
                Interlocked.Add(ref _bytes, (long)(owned[count - 1].Address - owned[0].Address) + owned[count - 1].Length);
            }
            if (count == 1 || retryImage is null) Monitor.Pulse(_gate);
            else Monitor.PulseAll(_gate);
            return true;
        }
    }

    internal enum Cause { Submission, Stream, Gpu, Backing, Unmap, Ring, Stop }
    private static readonly long[] _forced = new long[(int)Cause.Stop + 1];
    private static long _images, _bytes, _early, _waitTicks;

    internal static string TakeImageReport()
    {
        static long Take(Cause cause) => Interlocked.Exchange(ref _forced[(int)cause], 0);
        return $"[PERF][IMAGE_COPY] started={Interlocked.Exchange(ref _images, 0)} bytes={Interlocked.Exchange(ref _bytes, 0)} " +
            $"submission={Take(Cause.Submission)} stream={Take(Cause.Stream)} gpu={Take(Cause.Gpu)} backing={Take(Cause.Backing)} " +
            $"unmap={Take(Cause.Unmap)} ring={Take(Cause.Ring)} stop={Take(Cause.Stop)} within_2ms={Interlocked.Exchange(ref _early, 0)} " +
            FormattableString.Invariant($"wait_ms={Interlocked.Exchange(ref _waitTicks, 0) * 1000.0 / Stopwatch.Frequency:F3}");
    }

    // Take all unclaimed pieces before waiting for a slow helper. Only one waiter retries and retires jobs.
    public bool Finish(Cause cause = Cause.Stop)
    {
        if (_pending == Pending.None) return FailedPiece is null;
        lock (_started)
        {
            var now = HasImages && VideoOutExports.LogFrameRate ? Stopwatch.GetTimestamp() : 0;
            var forced = 0;
            if (now != 0)
            {
                foreach (var job in _started)
                {
                    if (job.Started == 0 || Volatile.Read(ref job.Done) == job.Count && !job.Failed) continue;
                    forced++;
                    if (now - job.Started <= Stopwatch.Frequency / 500) Interlocked.Increment(ref _early);
                }
            }
            foreach (var job in _started) Work(job, helper: false);
            foreach (var job in _started)
            {
                if (!Wait(job))
                {
                    foreach (var piece in job.FailedPieces)
                        if (job.Retry is null || !Read(job.Retry, piece)) FailedPiece ??= piece;
                }
                ArrayPool<Piece>.Shared.Return(job.Pieces);
            }
            lock (_gate)
            {
                _started.Clear();
                _nextJob = 0;
                _pending = Pending.None;
            }
            if (forced != 0)
            {
                Interlocked.Add(ref _forced[(int)cause], forced);
                Interlocked.Add(ref _waitTicks, Stopwatch.GetTimestamp() - now);
            }
            return FailedPiece is null;
        }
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

    private static bool Read(Reader read, Piece piece)
    {
        try { return read(piece.Address, new Span<byte>((void*)piece.Destination, piece.Length)); }
        catch (Exception) { return false; }
    }

    private void Work(Job job, bool helper)
    {
        int index;
        while ((index = Interlocked.Increment(ref job.Next) - 1) < job.Count)
        {
            try
            {
                if (!job.Do(index))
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
                while (true)
                {
                    if (_stopping) return;
                    if (_nextJob < _started.Count)
                    {
                        job = _started[_nextJob];
                        if (Volatile.Read(ref job.Next) < job.Count) break;
                        _nextJob++;
                        continue;
                    }
                    if (_jobs != seen)
                    {
                        seen = _jobs;
                        job = _job!;
                        break;
                    }
                    Monitor.Wait(_gate);
                }
            }

            Work(job, helper: true);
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
