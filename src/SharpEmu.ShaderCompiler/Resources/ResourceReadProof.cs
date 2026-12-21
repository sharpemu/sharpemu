// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers;
using System.Collections.Generic;

namespace SharpEmu.ShaderCompiler.Resources;

public delegate bool ResourceProofReader(ulong address, Span<byte> destination, bool clean);

public sealed class ResourceReadSet
{
    internal const ulong PageBytes = 0x1000;

    private readonly ulong[] _addresses;
    private readonly int[] _offsets;
    private readonly bool[] _clean;
    private readonly byte[] _bytes;

    internal ResourceReadSet(ulong[] addresses, int[] offsets, bool[] clean, byte[] bytes)
    {
        _addresses = addresses;
        _offsets = offsets;
        _clean = clean;
        _bytes = bytes;
    }

    public int RunCount => _addresses.Length;

    public bool Holds(ResourceProofReader read)
    {
        Span<byte> scratch = stackalloc byte[256];
        for (var run = 0; run < _addresses.Length; run++)
        {
            var expected = _bytes.AsSpan(_offsets[run], _offsets[run + 1] - _offsets[run]);
            var rented = expected.Length > scratch.Length ? ArrayPool<byte>.Shared.Rent(expected.Length) : null;
            try
            {
                var current = rented is null ? scratch[..expected.Length] : rented.AsSpan(0, expected.Length);
                if (!read(_addresses[run], current, _clean[run]) || !current.SequenceEqual(expected))
                {
                    return false;
                }
            }
            finally
            {
                if (rented is not null) ArrayPool<byte>.Shared.Return(rented);
            }
        }

        return true;
    }
}

public static class ResourceReadRecorder
{
    private sealed class Recording
    {
        public readonly List<ulong> Addresses = [];
        public readonly List<int> Ends = [];
        public readonly List<bool> Clean = [];
        public byte[] Bytes = new byte[256];
        public int Length;
        public bool Failed;

        public void Reset()
        {
            Addresses.Clear();
            Ends.Clear();
            Clean.Clear();
            Length = 0;
            Failed = false;
        }
    }

    [ThreadStatic]
    private static Recording? _active;

    [ThreadStatic]
    private static Recording? _spare;

    public static bool Active => _active is not null;

    public static object? Begin()
    {
        var previous = _active;
        var recording = _spare ?? new Recording();
        _spare = null;
        recording.Reset();
        _active = recording;
        return previous;
    }

    public static ResourceReadSet? End(object? previous)
    {
        var recording = _active;
        _active = (Recording?)previous;
        if (recording is null)
        {
            return null;
        }

        ResourceReadSet? set = null;
        if (!recording.Failed)
        {
            var count = recording.Addresses.Count;
            var offsets = new int[count + 1];
            for (var run = 0; run < count; run++)
            {
                offsets[run + 1] = recording.Ends[run];
            }

            set = new ResourceReadSet(recording.Addresses.ToArray(), offsets, recording.Clean.ToArray(), recording.Bytes.AsSpan(0, recording.Length).ToArray());
        }

        _spare = recording;
        return set;
    }

    public static void NoteWord(ulong address, uint word, bool read, bool clean)
    {
        if (_active is not { } recording)
        {
            return;
        }

        if (!read)
        {
            recording.Failed = true;
            return;
        }

        Span<byte> bytes = stackalloc byte[sizeof(uint)];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes, word);
        Note(recording, address, bytes, clean);
    }

    public static void NoteBytes(ulong address, ReadOnlySpan<byte> bytes, bool clean)
    {
        if (_active is { } recording && !bytes.IsEmpty)
        {
            Note(recording, address, bytes, clean);
        }
    }

    private static void Note(Recording recording, ulong address, ReadOnlySpan<byte> bytes, bool clean)
    {
        while (!bytes.IsEmpty)
        {
            var pageEnd = (address & ~(ResourceReadSet.PageBytes - 1)) + ResourceReadSet.PageBytes;
            var length = pageEnd <= address ? bytes.Length : (int)Math.Min((ulong)bytes.Length, pageEnd - address);
            Append(recording, address, bytes[..length], clean);
            bytes = bytes[length..];
            address += (ulong)length;
        }
    }

    private static void Append(Recording recording, ulong address, ReadOnlySpan<byte> bytes, bool clean)
    {
        if (recording.Length + bytes.Length > recording.Bytes.Length)
        {
            Array.Resize(ref recording.Bytes, Math.Max(recording.Length + bytes.Length, recording.Bytes.Length * 2));
        }

        bytes.CopyTo(recording.Bytes.AsSpan(recording.Length));
        recording.Length += bytes.Length;
        var last = recording.Addresses.Count - 1;
        if (last >= 0 && recording.Clean[last] == clean)
        {
            var start = recording.Addresses[last];
            var runLength = recording.Ends[last] - (last == 0 ? 0 : recording.Ends[last - 1]);
            if (start + (ulong)runLength == address && (start & ~(ResourceReadSet.PageBytes - 1)) == (address & ~(ResourceReadSet.PageBytes - 1)))
            {
                recording.Ends[last] = recording.Length;
                return;
            }
        }

        recording.Addresses.Add(address);
        recording.Ends.Add(recording.Length);
        recording.Clean.Add(clean);
    }
}
