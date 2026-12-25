// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.Libs.Gpu.Rendering;

internal sealed class SharedObjectPool<T>(int capacity, int batch) where T : class
{
    private readonly Lock _gate = new();
    private readonly Stack<T> _items = new();

    public int Count
    {
        get
        {
            lock (_gate) return _items.Count;
        }
    }

    public void TakeBatch(Stack<T> local)
    {
        lock (_gate)
        {
            for (var index = 0; index < batch && _items.TryPop(out var item); index++)
            {
                local.Push(item);
            }
        }
    }

    public bool Return(T item)
    {
        lock (_gate)
        {
            if (_items.Count >= capacity)
            {
                return false;
            }

            _items.Push(item);
            return true;
        }
    }
}
