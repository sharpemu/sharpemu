// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections.Concurrent;

namespace SharpEmu.Libs.Gpu.Pipelines;

internal sealed class BackgroundPipelineBuilds<T> : IDisposable
{
    private const int DrawCompilePollMilliseconds = 20;

    private readonly BlockingCollection<T> _queue = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly Func<bool> _drawsWaitForCompiles;
    private readonly Action<T> _build;
    private readonly Thread[] _threads;

    public BackgroundPipelineBuilds(int threads, Func<bool> drawsWaitForCompiles, Action<T> build)
    {
        _drawsWaitForCompiles = drawsWaitForCompiles;
        _build = build;
        _threads = new Thread[threads];
        for (var index = 0; index < threads; index++)
        {
            _threads[index] = new Thread(Run)
            {
                IsBackground = true,
                Name = $"SharpEmu pipeline optimizer {index}",
                Priority = ThreadPriority.BelowNormal,
            };
            _threads[index].Start();
        }
    }

    public int Queued => _queue.Count;

    public void Add(T item)
    {
        if (!_stop.IsCancellationRequested)
        {
            _queue.Add(item);
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        foreach (var thread in _threads)
        {
            thread.Join();
        }
    }

    private void Run()
    {
        try
        {
            foreach (var item in _queue.GetConsumingEnumerable(_stop.Token))
            {
                while (_drawsWaitForCompiles())
                {
                    if (_stop.Token.WaitHandle.WaitOne(DrawCompilePollMilliseconds))
                    {
                        return;
                    }
                }

                _build(item);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }
}
