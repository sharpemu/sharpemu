// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SharpEmu.Libs.Gpu.Scheduling;

public sealed partial class SubmissionScheduler
{
    private readonly ManualResetEventSlim _submissionTurn = new(true);
    private DeferredSubmitWorker? _submitWorker;
    private string? _deferredSubmitFailure;

    private void ThrowIfDeferredSubmitFailed()
    {
        if (Volatile.Read(ref _deferredSubmitFailure) is { } failure) throw Fatal(failure);
    }

    // Queue operations owned by the render thread must stay after work already handed to the submit thread.
    internal void WaitForHandedOffSubmissions(ulong through = ulong.MaxValue)
    {
        if (SubmissionsHeld && _timeline.LastSubmittedTick < through) ReleaseSubmissions();
        Volatile.Read(ref _submitWorker)?.Wait(through);
        ThrowIfDeferredSubmitFailed();
    }

    internal bool SubmissionsHeld => !_submissionTurn.IsSet;

    internal void HoldSubmissions() => _submissionTurn.Reset();

    internal void ReleaseSubmissions() => _submissionTurn.Set();

    internal void WaitForSubmissionTurn() => _submissionTurn.Wait();

    private sealed class DeferredSubmitWorker
    {
        private sealed class Batch
        {
            public List<nint> Buffers = new();
            public List<ulong> Ticks = new();
            public int ReadbackEnd;
            public ulong ReadbackTick;
        }

        private const int MaxBatches = 4;
        private readonly SubmissionScheduler _owner;
        private readonly object _gate = new();
        private readonly Thread _thread;
        // The first one is on its way to the driver.
        private readonly Queue<Batch> _batches = new();
        private readonly Stack<Batch> _free = new();
        private ulong _handedThrough;
        private bool _stop;

        internal DeferredSubmitWorker(SubmissionScheduler owner)
        {
            _owner = owner;
            _thread = new Thread(Run) { IsBackground = true, Name = "SharpEmu GPU submit" };
            _thread.Start();
        }

        internal ulong HandedThrough => Volatile.Read(ref _handedThrough);

        // The owner waits only while several batches are under way. The two lists
        // swap ownership, so reserving and recording the next batch need no per-submit copies.
        internal void HandOff(int readbackEnd, ulong readbackTick)
        {
            _owner._device.PrepareWorkerSubmit(CollectionsMarshal.AsSpan(_owner._deferredBuffers));
            lock (_gate)
            {
                while (_batches.Count >= MaxBatches && !_owner.SubmissionsHeld) Monitor.Wait(_gate);
                if (!_free.TryPop(out var batch)) batch = new Batch();
                // Publish coverage before removing the ticks from the owner's pending list.
                batch.ReadbackEnd = readbackEnd;
                batch.ReadbackTick = readbackTick;
                Volatile.Write(ref _handedThrough, _owner._deferredTicks[^1]);
                (batch.Buffers, _owner._deferredBuffers) = (_owner._deferredBuffers, batch.Buffers);
                (batch.Ticks, _owner._deferredTicks) = (_owner._deferredTicks, batch.Ticks);
                _batches.Enqueue(batch);
                Monitor.PulseAll(_gate);
            }
        }

        internal void Wait(ulong through)
        {
            if (_owner._timeline.LastSubmittedTick >= through) return;
            lock (_gate)
            {
                while (_batches.Count != 0 && _owner._timeline.LastSubmittedTick < through)
                    Monitor.Wait(_gate);
            }
        }

        internal void Stop()
        {
            lock (_gate)
            {
                _stop = true;
                Monitor.PulseAll(_gate);
            }
            _thread.Join();
        }

        private void Run()
        {
            SharpEmu.HLE.Host.HostLaneReservation.ApplyToHostWorkerThread();
            var bundle = new SubmitBundle();
            for (;;)
            {
                Batch? batch;
                lock (_gate)
                {
                    while (_batches.Count == 0 && !_stop) Monitor.Wait(_gate);
                    if (!_batches.TryPeek(out batch)) return;
                }

                _owner.WaitForSubmissionTurn();
                var last = batch.Ticks[^1];
                string? error = null;
                try
                {
                    bundle.Clear();
                    bundle.AddSignal(_owner._timeline.Handle, last);
                    bundle.ReadbackEnd = batch.ReadbackEnd;
                    bundle.ReadbackTick = batch.ReadbackTick;
                    lock (_owner._device.QueueGate)
                    {
                        if (!_owner._device.TrySubmitOnWorker(CollectionsMarshal.AsSpan(batch.Buffers), bundle, out var failure))
                            error = failure;
                    }
                }
                catch (Exception exception)
                {
                    error = exception.Message;
                }

                // The driver queue is released before taking the scheduler lock. The owner may
                // have used that lock meanwhile to reserve more ticks or queue callbacks.
                lock (_owner._operationLock)
                {
                    if (error is null)
                    {
                        _owner.NoteDeferredSubmitted(batch.Ticks, Stopwatch.GetTimestamp());
                        _owner._timeline.NoteSubmitted(last);
                    }
                    else
                    {
                        Volatile.Write(ref _owner._deferredSubmitFailure,
                            $"vkQueueSubmit failed for the deferred buffers: {error}, tick={last}");
                    }
                    Monitor.PulseAll(_owner._operationLock);
                }

                lock (_gate)
                {
                    batch.Ticks.Clear();
                    batch.Buffers.Clear();
                    _free.Push(_batches.Dequeue());
                    // Nothing goes behind a batch that the driver has refused.
                    while (error is not null)
                    {
                        _batches.Clear();
                        Monitor.PulseAll(_gate);
                        if (_stop) return;
                        Monitor.Wait(_gate);
                    }

                    Monitor.PulseAll(_gate);
                }
            }
        }
    }
}
