// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers;
using System.Buffers.Binary;

namespace SharpEmu.Libs.Gpu.GpuCommands;

// One immutable capture per submitted buffer, with its commands. The directory
// has a byte offset per command dword, then each table has a length and its original bytes.
// Only the submitting thread appends. Never put the storage in the previous-submission memo.
// The command stream reads it, and the geometry prepass at its own pace. The last of them returns the storage.
internal sealed class SubmittedTableBlock(ulong address, int commandBytes) : IDisposable
{
    private readonly int _commandBytes = commandBytes;
    private byte[]? _storage;
    private int _end = commandBytes;
    private int _users = 1;

    // From the pool, or none.
    internal byte[]? Commands { get; init; }

    // The words of the packets that lead the prepass out of this capture.
    internal List<int> OtherPackets { get; } = [];

    internal void AddUser() => Interlocked.Increment(ref _users);

    internal Span<byte> Reserve(int length)
    {
        var required = _end + sizeof(int) + length;
        if (_storage is null)
        {
            _storage = ArrayPool<byte>.Shared.Rent(Math.Max(required, Math.Min(_commandBytes * 4, 1024 * 1024)));
            _storage.AsSpan(0, _commandBytes).Clear();
        }
        else if (_storage.Length < required)
        {
            var larger = ArrayPool<byte>.Shared.Rent(required);
            _storage.AsSpan(0, _end).CopyTo(larger);
            ArrayPool<byte>.Shared.Return(_storage);
            _storage = larger;
        }

        return _storage.AsSpan(_end + sizeof(int), length);
    }

    // An unreadable table publishes no offset and the next read may reuse its space.
    internal void Commit(int packetWord, int length)
    {
        BinaryPrimitives.WriteInt32LittleEndian(_storage.AsSpan(packetWord * sizeof(int)), _end);
        BinaryPrimitives.WriteInt32LittleEndian(_storage.AsSpan(_end), length);
        _end += sizeof(int) + length;
    }

    internal ReadOnlySpan<byte> Find(ulong packetAddress)
    {
        var offset = unchecked(packetAddress - address);
        if (_storage is null || offset >= (ulong)_commandBytes || (offset & 3) != 0) return default;
        var position = BinaryPrimitives.ReadInt32LittleEndian(_storage.AsSpan((int)offset));
        if (position == 0) return default;
        var length = BinaryPrimitives.ReadInt32LittleEndian(_storage.AsSpan(position));
        return _storage.AsSpan(position + sizeof(int), length);
    }

    public void Dispose()
    {
        if (Interlocked.Decrement(ref _users) != 0) return;
        if (_storage is not null) ArrayPool<byte>.Shared.Return(_storage);
        if (Commands is not null) ArrayPool<byte>.Shared.Return(Commands);
        _storage = null;
    }
}
