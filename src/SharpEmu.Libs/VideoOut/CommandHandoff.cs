// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.Libs.VideoOut;

// One producer and one consumer. The caller publishes its sequence after Add and drains only
// through an acquired sequence. Reuse blocks until the producer catches the reader's block.
internal sealed class CommandHandoff<T> where T : class
{
    private const int BlockSize = 256;

    private sealed class Block
    {
        public readonly T[] Items = new T[BlockSize];
        public Block Next = null!;
    }

    private Block _writer;
    private Block _reader;
    private int _writeOffset;
    private int _readOffset;

    public CommandHandoff()
    {
        _reader = _writer = new Block();
        _writer.Next = _writer;
    }

    public void Add(T item)
    {
        if (_writeOffset == BlockSize)
        {
            var next = _writer.Next;
            if (ReferenceEquals(next, Volatile.Read(ref _reader)))
            {
                next = new Block { Next = next };
                _writer.Next = next;
            }
            _writer = next;
            _writeOffset = 0;
        }
        _writer.Items[_writeOffset++] = item;
    }

    public void Drain(List<T> destination, int count)
    {
        while (count > 0)
        {
            if (_readOffset == BlockSize)
            {
                Volatile.Write(ref _reader, _reader.Next);
                _readOffset = 0;
            }
            var take = Math.Min(count, BlockSize - _readOffset);
            var items = _reader.Items.AsSpan(_readOffset, take);
            destination.AddRange(items);
            items.Clear();
            _readOffset += take;
            count -= take;
        }
    }
}
