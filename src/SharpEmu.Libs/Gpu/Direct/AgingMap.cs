// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;

namespace SharpEmu.Libs.Gpu.Direct;

internal sealed class AgingMap<TKey, TValue>(int capacity, int agingCount = int.MaxValue, long agingMilliseconds = 0) where TKey : notnull where TValue : class
{
    private sealed record Halves(ConcurrentDictionary<TKey, TValue> Recent, ConcurrentDictionary<TKey, TValue> Older);

    private readonly object _gate = new();
    private Halves _halves = new(new(), new());
    private int _recentCount;
    private long _rotatedAt = Environment.TickCount64;

    internal bool TryGet(TKey key, [NotNullWhen(true)] out TValue? value)
    {
        var halves = Volatile.Read(ref _halves);
        if (halves.Recent.TryGetValue(key, out value)) return true;
        if (!halves.Older.TryGetValue(key, out value)) return false;
        Add(key, value);
        return true;
    }

    internal void Add(TKey key, TValue value)
    {
        lock (_gate)
        {
            if (_recentCount >= capacity || (_recentCount >= agingCount && Environment.TickCount64 - _rotatedAt >= agingMilliseconds))
            {
                Volatile.Write(ref _halves, new Halves(new(), _halves.Recent));
                _recentCount = 0;
                _rotatedAt = Environment.TickCount64;
            }

            if (_halves.Recent.TryAdd(key, value)) _recentCount++;
        }
    }

    internal void Replace(TKey key, TValue value)
    {
        lock (_gate)
        {
            _halves.Older.TryRemove(key, out _);
            if (!_halves.Recent.ContainsKey(key)) _recentCount++;
            _halves.Recent[key] = value;
        }
    }

    internal void Clear()
    {
        lock (_gate)
        {
            Volatile.Write(ref _halves, new Halves(new(), new()));
            _recentCount = 0;
        }
    }
}
