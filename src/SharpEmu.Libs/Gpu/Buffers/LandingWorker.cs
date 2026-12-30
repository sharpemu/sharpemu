// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.Libs.Gpu.Buffers;

// One thread for copies that nobody waits for. It starts with the first one.
internal sealed class LandingWorker : IDisposable
{
    private readonly object _gate = new();
    private readonly Queue<Action> _work = new();
    private Thread? _thread;
    private bool _stopping;

    // False once stopped: the work is the caller's.
    public bool TryPost(Action work)
    {
        lock (_gate)
        {
            if (_stopping) return false;
            _work.Enqueue(work);
            if (_thread is null)
            {
                _thread = new Thread(Run) { IsBackground = true, Name = "SharpEmu readback landing" };
                _thread.Start();
            }
            else
            {
                Monitor.Pulse(_gate);
            }

            return true;
        }
    }

    private void Run()
    {
        while (true)
        {
            Action work;
            lock (_gate)
            {
                while (_work.Count == 0)
                {
                    if (_stopping) return;
                    Monitor.Wait(_gate);
                }

                work = _work.Dequeue();
            }

            work();
        }
    }

    // Ends behind the work posted so far.
    public void Dispose()
    {
        Thread? thread;
        lock (_gate)
        {
            _stopping = true;
            thread = _thread;
            Monitor.PulseAll(_gate);
        }

        thread?.Join();
    }
}
