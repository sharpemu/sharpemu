// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SharpEmu.Libs.Gpu.Scheduling;

public sealed partial class SubmissionScheduler
{
    private DeferredSubmitWorker? _submitWorker;
    private string? _deferredSubmitFailure;

    private void ThrowIfDeferredSubmitFailed()
    {
        if (Volatile.Read(ref _deferredSubmitFailure) is { } failure) throw Fatal(failure);
    }

    // Queue operations owned by the render thread must stay after work already handed to the submit thread.
    internal void WaitForHandedOffSubmissions(ulong through = ulong.MaxValue)
    {
        Volatile.Read(ref _submitWorker)?.Wait(through);
        ThrowIfDeferredSubmitFailed();
    }

    private sealed class DeferredSubmitWorker
    {
        private readonly SubmissionScheduler _owner;
        private readonly object _gate = new();
        private readonly Thread _thread;
        private List<nint> _buffers = new();
        private List<ulong> _ticks = new();
        private ulong _handedThrough;
        private int _readbackEnd;
        private ulong _readbackTick;
        private bool _stop;

        internal DeferredSubmitWorker(SubmissionScheduler owner)
        {
            _owner = owner;
            _thread = new Thread(Run) { IsBackground = true, Name = "SharpEmu GPU submit" };
            _thread.Start();
        }

        internal ulong HandedThrough => Volatile.Read(ref _handedThrough);

        // The owner finishes the previous handoff before reusing the single slot. The two lists
        // swap ownership, so reserving and recording the next batch need no per-submit copies.
        internal void HandOff(int readbackEnd, ulong readbackTick)
        {
            _owner._device.PrepareWorkerSubmit(CollectionsMarshal.AsSpan(_owner._deferredBuffers));
            lock (_gate)
            {
                // Publish coverage before removing the ticks from the owner's pending list.
                _readbackEnd = readbackEnd;
                _readbackTick = readbackTick;
                Volatile.Write(ref _handedThrough, _owner._deferredTicks[^1]);
                (_buffers, _owner._deferredBuffers) = (_owner._deferredBuffers, _buffers);
                (_ticks, _owner._deferredTicks) = (_owner._deferredTicks, _ticks);
                Monitor.PulseAll(_gate);
            }
        }

        internal void Wait(ulong through)
        {
            if (_owner._timeline.LastSubmittedTick >= through) return;
            lock (_gate)
            {
                if (_ticks.Count == 0 || _owner._timeline.LastSubmittedTick >= through) return;
                while (_ticks.Count != 0 && _owner._timeline.LastSubmittedTick < through)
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
                ulong last;
                lock (_gate)
                {
                    while (_ticks.Count == 0 && !_stop) Monitor.Wait(_gate);
                    if (_ticks.Count == 0) return;
                    last = _ticks[^1];
                }

                string? error = null;
                try
                {
                    bundle.Clear();
                    bundle.AddSignal(_owner._timeline.Handle, last);
                    bundle.ReadbackEnd = _readbackEnd;
                    bundle.ReadbackTick = _readbackTick;
                    lock (_owner._device.QueueGate)
                    {
                        if (!_owner._device.TrySubmitOnWorker(CollectionsMarshal.AsSpan(_buffers), bundle, out var failure))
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
                        _owner.NoteDeferredSubmitted(_ticks, Stopwatch.GetTimestamp());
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
                    _ticks.Clear();
                    _buffers.Clear();
                    Monitor.PulseAll(_gate);
                }
                if (error is not null) return;
            }
        }
    }
}
