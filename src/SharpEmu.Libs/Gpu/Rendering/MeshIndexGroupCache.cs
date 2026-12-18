// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers;
using System.Collections.Concurrent;
using System.IO.Hashing;
using System.Runtime.InteropServices;
using SharpEmu.HLE.Diagnostics;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Scheduling;

namespace SharpEmu.Libs.Gpu.Rendering;

internal interface IMeshIndexSource
{
    bool MayHaveUnpublishedWrites(ulong address, ulong size);
    MeshIndexStamp Stamp { get; }
    bool WrittenSince(ulong address, ulong size, in MeshIndexStamp stamp);
    bool TryRead(ulong address, Span<byte> destination);
}

internal readonly record struct MeshIndexStamp(long CpuWrites, long HostWrites);

// Keeps the group tables of index buffers whose contents stay the same between frames. A thread of its own builds them, so
// a draw uses the index buffer itself until its table is ready.
internal sealed class MeshIndexGroupCache : IDisposable
{
    private const ulong ChunkBytes = 16UL << 20;
    private const int MaximumChunks = 8;
    private const uint MaximumIndices = 3u << 20;
    private const int MaximumEntries = 1 << 16;
    private const long FramesBeforeReuse = 240;
    private const long FramesBeforeOverwrite = 60;
    private const int LongestRetryShift = 10;

    private sealed class Chunk(GpuBuffer buffer)
    {
        public readonly GpuBuffer Buffer = buffer;
        public ulong Used;
        public long LastUse;
        public long RetiredAt = -1;
    }

    private sealed record Table(MeshIndexGroupTable Groups, MeshIndexStamp Stamp, ulong ContentHash, Chunk Chunk);

    private sealed class Entry
    {
        public Table? Table;
        public int Queued;
        public int Builds;
        public long BuildAfter;
    }

    private static readonly ThreadCounter _hits = new();
    private static readonly ThreadCounter _misses = new();
    private static readonly ThreadCounter _built = new();
    private static readonly ThreadCounter _unchanged = new();

    private readonly IMeshIndexSource _source;
    private readonly Func<ulong, GpuBuffer> _createBuffer;
    private readonly ConcurrentDictionary<MeshIndexGroupRequest, Entry> _entries = new();
    private readonly BlockingCollection<(MeshIndexGroupRequest Request, Entry Entry)> _queue = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly object _chunkGate = new();
    private readonly List<Chunk> _chunks = [];
    private readonly Thread? _thread;
    private bool _needsChunk = true;
    private long _frame;

    public MeshIndexGroupCache(IMeshIndexSource source, Func<ulong, GpuBuffer> createBuffer, bool startThread = true)
    {
        _source = source;
        _createBuffer = createBuffer;
        if (startThread)
        {
            _thread = new Thread(Run) { IsBackground = true, Name = "SharpEmu mesh index groups", Priority = ThreadPriority.BelowNormal };
            _thread.Start();
        }
    }

    public static string TakeReport() =>
        FormattableString.Invariant($"[PERF][MESH_INDEX_GROUPS] hits={_hits.Take()} misses={_misses.Take()} built={_built.Take()} unchanged={_unchanged.Take()}");

    public bool TryGet(in MeshIndexGroupRequest request, out MeshIndexGroupTable groups)
    {
        groups = default;
        if (request.IndexCount > MaximumIndices || _source.MayHaveUnpublishedWrites(request.Address, request.ByteCount))
        {
            _misses.Increment();
            return false;
        }

        var frame = Volatile.Read(ref _frame);
        if (!_entries.TryGetValue(request, out var entry))
        {
            entry = _entries.GetOrAdd(request, new Entry { BuildAfter = frame });
        }

        if (Volatile.Read(ref entry.Table) is { } table && !_source.WrittenSince(request.Address, request.ByteCount, table.Stamp))
        {
            Volatile.Write(ref table.Chunk.LastUse, frame);
            groups = table.Groups;
            _hits.Increment();
            return true;
        }

        _misses.Increment();
        if (frame > Volatile.Read(ref entry.BuildAfter) && Interlocked.Exchange(ref entry.Queued, 1) == 0)
        {
            _queue.Add((request, entry));
        }

        return false;
    }

    // Once per frame on the render thread, which creates the buffers.
    public void Update()
    {
        var frame = Interlocked.Increment(ref _frame);
        lock (_chunkGate)
        {
            foreach (var chunk in _chunks)
            {
                if (chunk.RetiredAt >= 0 && frame - Math.Max(chunk.RetiredAt, Volatile.Read(ref chunk.LastUse)) > FramesBeforeOverwrite)
                {
                    chunk.RetiredAt = -1;
                    chunk.Used = 0;
                }
                else if (chunk.RetiredAt < 0)
                {
                    chunk.Buffer.TouchResidency();
                }
            }

            if (_entries.Count > MaximumEntries)
            {
                _entries.Clear();
            }

            if (!_needsChunk || _entries.IsEmpty)
            {
                return;
            }

            _needsChunk = false;
            if (_chunks.Count < MaximumChunks)
            {
                _chunks.Add(new Chunk(_createBuffer(ChunkBytes)) { LastUse = frame });
                return;
            }

            RetireOldestChunk(frame);
        }
    }

    internal void BuildQueued()
    {
        while (_queue.TryTake(out var item))
        {
            Build(item.Request, item.Entry);
        }
    }

    private void RetireOldestChunk(long frame)
    {
        Chunk? oldest = null;
        foreach (var chunk in _chunks)
        {
            if (chunk.RetiredAt >= 0)
            {
                return;
            }

            if (oldest is null || Volatile.Read(ref chunk.LastUse) < Volatile.Read(ref oldest.LastUse))
            {
                oldest = chunk;
            }
        }

        if (oldest is null || frame - Volatile.Read(ref oldest.LastUse) < FramesBeforeReuse)
        {
            return;
        }

        oldest.RetiredAt = frame;
        foreach (var (request, entry) in _entries)
        {
            if (ReferenceEquals(entry.Table?.Chunk, oldest))
            {
                _entries.TryRemove(request, out _);
                Volatile.Write(ref entry.Table, null);
            }
        }
    }

    private void Run()
    {
        try
        {
            foreach (var (request, entry) in _queue.GetConsumingEnumerable(_stop.Token))
            {
                Build(request, entry);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void Build(in MeshIndexGroupRequest request, Entry entry)
    {
        var byteCount = checked((int)request.ByteCount);
        var bytes = ArrayPool<byte>.Shared.Rent(byteCount);
        var rebuilt = false;
        try
        {
            var stamp = _source.Stamp;
            var contents = bytes.AsSpan(0, byteCount);
            if (!_source.MayHaveUnpublishedWrites(request.Address, request.ByteCount) && _source.TryRead(request.Address, contents) &&
                !_source.MayHaveUnpublishedWrites(request.Address, request.ByteCount))
            {
                rebuilt = Publish(in request, entry, contents, stamp);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(bytes);
            entry.Builds += rebuilt ? 1 : 0;
            Volatile.Write(ref entry.BuildAfter, Volatile.Read(ref _frame) + (1L << Math.Min(entry.Builds, LongestRetryShift)));
            Volatile.Write(ref entry.Queued, 0);
        }
    }

    private bool Publish(in MeshIndexGroupRequest request, Entry entry, ReadOnlySpan<byte> contents, MeshIndexStamp stamp)
    {
        var hash = XxHash3.HashToUInt64(contents);
        if (entry.Table is { } previous && previous.ContentHash == hash)
        {
            _unchanged.Increment();
            Volatile.Write(ref entry.Table, previous with { Stamp = stamp });
            return false;
        }

        var wordsPerGroup = MeshIndexGroups.WordsPerGroup(request.VertexCapacity, request.PrimitiveCapacity);
        var words = ArrayPool<uint>.Shared.Rent(checked((int)(MeshIndexGroups.MaximumGroups(in request) * wordsPerGroup)));
        try
        {
            var groupCount = MeshIndexGroups.Build(contents, in request, words);
            var table = MemoryMarshal.AsBytes(words.AsSpan(0, checked((int)(groupCount * wordsPerGroup))));
            if (!TryStore(table, out var chunk, out var address))
            {
                return false;
            }

            _built.Increment();
            Volatile.Write(ref entry.Table, new Table(new MeshIndexGroupTable(address, groupCount), stamp, hash, chunk));
            return true;
        }
        finally
        {
            ArrayPool<uint>.Shared.Return(words);
        }
    }

    private bool TryStore(ReadOnlySpan<byte> table, out Chunk chunk, out ulong address)
    {
        lock (_chunkGate)
        {
            foreach (var candidate in _chunks)
            {
                if (candidate.RetiredAt >= 0 || candidate.Used + (ulong)table.Length > candidate.Buffer.Size)
                {
                    continue;
                }

                table.CopyTo(candidate.Buffer.Mapped[(int)candidate.Used..]);
                candidate.Buffer.Flush(candidate.Used, (ulong)table.Length);
                address = candidate.Buffer.DeviceAddress + candidate.Used;
                candidate.Used += (ulong)table.Length;
                Volatile.Write(ref candidate.LastUse, Volatile.Read(ref _frame));
                chunk = candidate;
                return true;
            }

            _needsChunk |= (ulong)table.Length <= ChunkBytes;
        }

        chunk = null!;
        address = 0;
        return false;
    }

    public void Dispose()
    {
        _stop.Cancel();
        _thread?.Join();
        foreach (var chunk in _chunks)
        {
            chunk.Buffer.Dispose();
        }
    }
}
