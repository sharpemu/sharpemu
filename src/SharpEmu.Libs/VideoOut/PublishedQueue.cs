// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections;

namespace SharpEmu.Libs.VideoOut;

internal sealed class PublishedQueue<T> : IEnumerable<T> where T : class
{
    private T?[] _slots = new T?[4];
    private long _head;
    private long _tail;

    public int Count => (int)(Volatile.Read(ref _tail) - Volatile.Read(ref _head));

    public void Enqueue(T item)
    {
        var slots = _slots;
        if (_tail - _head == slots.Length)
        {
            var grown = new T?[slots.Length * 2];
            for (var position = _head; position < _tail; position++)
            {
                grown[position & (grown.Length - 1)] = slots[position & (slots.Length - 1)];
            }

            Volatile.Write(ref _slots, grown);
            slots = grown;
        }

        Volatile.Write(ref slots[_tail & (slots.Length - 1)], item);
        Volatile.Write(ref _tail, _tail + 1);
    }

    public T Peek() =>
        _head == _tail ? throw new InvalidOperationException("Queue empty.") : _slots[_head & (_slots.Length - 1)]!;

    public T Dequeue()
    {
        if (_head == _tail)
        {
            throw new InvalidOperationException("Queue empty.");
        }

        var slots = _slots;
        var index = (int)(_head & (slots.Length - 1));
        var item = slots[index]!;
        Volatile.Write(ref slots[index], null);
        Volatile.Write(ref _head, _head + 1);
        return item;
    }

    public View Read()
    {
        var head = Volatile.Read(ref _head);
        var tail = Volatile.Read(ref _tail);
        return new View(head, tail, Volatile.Read(ref _slots));
    }

    public readonly struct View(long head, long tail, T?[] slots)
    {
        public long Head => head;

        public long Tail => tail;

        public bool Consistent => head <= tail && tail - head <= slots.Length;

        public T? At(long position) => Volatile.Read(ref slots[position & (slots.Length - 1)]);
    }

    public Enumerator GetEnumerator() => new(this);

    IEnumerator<T> IEnumerable<T>.GetEnumerator() => GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public struct Enumerator(PublishedQueue<T> queue) : IEnumerator<T>
    {
        private long _position = queue._head - 1;

        public readonly T Current => queue._slots[_position & (queue._slots.Length - 1)]!;

        readonly object IEnumerator.Current => Current;

        public bool MoveNext() => ++_position < queue._tail;

        public void Reset() => _position = queue._head - 1;

        public readonly void Dispose()
        {
        }
    }
}
