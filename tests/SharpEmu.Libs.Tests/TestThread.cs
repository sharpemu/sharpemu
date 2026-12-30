// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.ExceptionServices;

namespace SharpEmu.Libs.Tests;

internal sealed class TestThread<T>
{
    private readonly Thread _thread;
    private ExceptionDispatchInfo? _failure;
    private T _result = default!;

    public TestThread(Func<T> body)
    {
        _thread = new Thread(() =>
        {
            try
            {
                _result = body();
            }
            catch (Exception exception)
            {
                _failure = ExceptionDispatchInfo.Capture(exception);
            }
        }) { IsBackground = true };
        _thread.Start();
    }

    public T Result
    {
        get
        {
            Join();
            return _result;
        }
    }

    public void Join() => Join(Timeout.InfiniteTimeSpan);

    public bool Join(TimeSpan timeout)
    {
        if (!_thread.Join(timeout)) return false;
        _failure?.Throw();
        return true;
    }
}

internal static class TestThread
{
    public static TestThread<T> Run<T>(Func<T> body) => new(body);

    public static TestThread<bool> Run(Action body) => new(() =>
    {
        body();
        return true;
    });
}
