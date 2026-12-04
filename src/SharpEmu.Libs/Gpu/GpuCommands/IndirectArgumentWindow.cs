// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.InteropServices;
using SharpEmu.HLE.GpuMemory;

namespace SharpEmu.Libs.Gpu.GpuCommands;

// The CP can fetch a record again while this queue's earlier shader work still runs. When the packet that fetched a
// record overwrites it from its own shader, a later fetch of that record before any synchronization still reads the
// operand as it was before that write. Any other writer is ordered before the packets that follow it: its write ends
// the record's window, and those packets read their arguments when they execute, as without the window. Unrelated
// indirect reads stay on the normal GPU path. Only a record whose operand the CPU holds is kept: keeping one the GPU
// wrote would stall the command stream until the GPU finished and read it back, so it is read when it executes.
internal sealed class IndirectArgumentWindow(ICommandStreamHost host)
{
    internal sealed class Read(ulong address, int size)
    {
        public readonly ulong Address = address;
        public readonly int Size = size;
        public byte[]? Bytes;
        public byte[]? Backing;
        public volatile bool Invalidated;

        public bool Overlaps(ulong start, ulong length) =>
            Address >= start ? Address - start < length : start - Address < (uint)Size;
    }

    // A long window's records in key order. Appends fill the first unpublished slot. Moving an existing
    // slot also changes _markSequence, so an overlapping reader retries. Exact belongs to workers and is immutable.
    private sealed class View(Read[] items, int count)
    {
        public readonly Read[] Items = items;
        public readonly int Count = count;
        public Read[]? Exact;
    }

    private const int ShortWindow = 16;

    // The command thread owns the window: it alone fetches, notes its packets' writes and clears. Each change to the
    // records publishes them, as an exact sorted array or a View, to the other threads that read them (Invalidate,
    // Overlaps, deferred resolvers). Inserts and clears hold the index lock, as does an invalidation that reaches a
    // live record. Overlap checks retry unstable scans before falling back to the index lock. Other threads record their
    // writes in a separate locked set tagged with the generation in which they occurred.
    private readonly object _reads = new();
    private object _published = Array.Empty<Read>();
    private long _markSequence; // Odd during a range mark or a change to published slots under _reads.
    private readonly SpanSet _writes = new();
    // Most synchronization intervals end after a handful of marks. Keep those ranges directly
    // and build the sorted union only for a longer interval.
    private readonly GuestSpan[] _shortWrites = new GuestSpan[8];
    private int _shortWriteCount;
    // All pages fetched in this generation lie in this inclusive interval.
    private ulong _readStart = ulong.MaxValue;
    private ulong _readLast;
    private GuestSpan[] _targetStorage = [];
    private int _targetCount;
    private ReadOnlySpan<GuestSpan> Targets => _targetStorage.AsSpan(0, _targetCount);
    private ulong _gapStart = ulong.MaxValue, _gapLast;
    private bool _targetsWritten;
    private readonly SpanSet _otherWrites = new();
    private long _otherGeneration = -1;
    private long _generation;
    public long Generation => Volatile.Read(ref _generation);
    private bool _registered;
    public byte[]? DispatchOperand { get; set; }
    // The record the executing indirect packet fetched for itself, set by the command thread around that packet.
    public (ulong Address, int Size) Executing { get; set; }
    public bool HasReads => Volatile.Read(ref _published) is View or Read[] { Length: not 0 };
    public bool MayHaveSavedReads { get; private set; }

    // A deferred resolver works on this immutable set from its packet's position. Only a write
    // intersecting an operand still to preserve needs to come back to the command thread.
    public Read[] WorkerReads
    {
        get
        {
            if (Volatile.Read(ref _published) is Read[] exact) return exact;
            lock (_reads)
                return _published is View view ? (view.Exact ??= view.Items[..view.Count]) : (Read[])_published;
        }
    }

    public bool HasSaved(ulong address, int size)
    {
        var items = Records(_published, out int count);
        int index = Find(items, count, address, size);
        return index >= 0 && items[index].Bytes is not null && !items[index].Invalidated;
    }

    public byte[]? Fetch(ulong address, int size)
    {
        var previous = _published;
        var items = Records(previous, out int count);
        int index = count == 0 ? -1 : Find(items, count, address, size);
        if (index >= 0 && items[index] is { Invalidated: false } read)
        {
            if (read.Backing is not { } earlier) return read.Bytes;
            Span<byte> current = stackalloc byte[size];
            if (host.TryReadIndirectBacking(address, current) && current.SequenceEqual(earlier)) return read.Bytes;
            read.Invalidated = true;
        }

        if (!new GuestSpan(address, (uint)size).IsValid) return null;
        var page = address & ~(TrackerLayout.PageBytes - 1);
        var pageLast = (address + (uint)size - 1) | (TrackerLayout.PageBytes - 1);
        if (ShaderWritesOverlap(address, (uint)size) ||
            (_targetsWritten && !TargetsMiss(page, pageLast) && TargetsOverlap(address, (uint)size)) ||
            OtherWritesOverlap(address, (uint)size)) return null;
        if (host.HasGpuWrittenCommandData(address, (uint)size)) return null;

        if (!_registered)
        {
            host.IndirectArgumentWrites?.Register(this);
            _registered = true;
        }
        _readStart = Math.Min(_readStart, page);
        _readLast = Math.Max(_readLast, pageLast);
        var added = new Read(address, size);
        lock (_reads)
        {
            if (!ReferenceEquals(previous, _published))
            {
                items = Records(_published, out count);
                index = Find(items, count, address, size);
            }
            Publish(added, items, count, index);
        }
        return null;
    }

    // The CP is the only writer of membership. Use the same sorted prefix that overlap readers see.
    // Most new operands append. Equal addresses are ordered by the packet's operand size.
    private static int Find(Read[] items, int count, ulong address, int size)
    {
        if (count == 0 || address > items[count - 1].Address) return ~count;
        if (address < items[0].Address) return -1;
        int low = 0, high = count - 1;
        while (low <= high)
        {
            int mid = low + ((high - low) >> 1);
            var read = items[mid];
            if (read.Address < address || (read.Address == address && read.Size < size)) low = mid + 1;
            else if (read.Address > address || read.Size != size) high = mid - 1;
            else return mid;
        }
        return ~low;
    }

    // Short windows publish an immutable array. A long window owns its capacity and copies its exact
    // membership only for a worker. An out-of-order insert shifts initialized entries under the same
    // sequence check as invalidation. Readers with an older count always have a fully initialized prefix.
    private void Publish(Read added, Read[] items, int published, int index)
    {
        bool replacing = index >= 0;
        if (!replacing) index = ~index;
        int count = replacing ? published : published + 1;
        bool reuse = _published is View && count <= items.Length;
        var old = items;
        if (!reuse) items = new Read[count < ShortWindow ? count : 2 * old.Length];
        // Allocate before changing any visible slot. Shift only the suffix after the insertion point.
        object next = count < ShortWindow ? items : new View(items, count);
        if (!reuse)
        {
            if (index != 0) Array.Copy(old, items, index);
            int tail = count - index - 1;
            if (tail != 0) Array.Copy(old, published - tail, items, index + 1, tail);
        }
        else if (index < published)
        {
            var sequence = Interlocked.Increment(ref _markSequence);
            try
            {
                if (count > published) Array.Copy(items, index, items, index + 1, published - index);
                items[index] = added;
                Volatile.Write(ref _published, next);
            }
            finally
            {
                Volatile.Write(ref _markSequence, unchecked(sequence + 1));
            }
            return;
        }
        items[index] = added;
        Volatile.Write(ref _published, next);
    }

    private static Read[] Records(object published, out int count)
    {
        if (published is View view)
        {
            count = view.Count;
            return view.Items;
        }
        var reads = (Read[])published;
        count = reads.Length;
        return reads;
    }

    private bool OtherWritesOverlap(ulong address, ulong size)
    {
        if (Volatile.Read(ref _otherGeneration) != _generation) return false;
        lock (_otherWrites)
            return _otherGeneration == _generation && _otherWrites.Overlaps(address, size);
    }

    public bool Overlaps(ulong address, ulong size) =>
        OverlapsFromSnapshot(address, size, Volatile.Read(ref _markSequence), Volatile.Read(ref _published));

    private bool OverlapsFromSnapshot(ulong address, ulong size, long sequence, object published)
    {
        const int maxRetries = 3;
        for (int retry = 0; ; retry++)
        {
            if ((sequence & 1) == 0)
            {
                bool overlaps = Overlaps(published, address, size);
                Volatile.ReadBarrier(); // Keep all flag reads before the closing sequence check.
                if (sequence == Volatile.Read(ref _markSequence) && ReferenceEquals(published, Volatile.Read(ref _published)))
                    return overlaps;
            }

            if (retry == maxRetries) break;
            // A publication is ready to rescan immediately. Give an active mark a few cycles to finish.
            if ((sequence & 1) != 0) Thread.SpinWait(4 << retry);
            sequence = Volatile.Read(ref _markSequence);
            published = Volatile.Read(ref _published);
        }
        lock (_reads) return Overlaps(_published, address, size);
    }

    private static bool Overlaps(object published, ulong address, ulong size)
    {
        var reads = Records(published, out var count);
        for (int i = FirstOverlap(reads, count, address, size); i < count; i++)
        {
            var read = reads[i];
            if (read.Address >= address && read.Address - address >= size) break;
            if (!read.Invalidated && read.Overlaps(address, size)) return true;
        }
        return false;
    }

    public bool BeforeShaderWrite(ulong address, ulong size) => BeforeShaderWrite(address, size, Executing);

    private static bool Intersects(GuestSpan range, ulong address, ulong size) =>
        range.Size != 0 && size != 0 && (range.Address >= address ? range.Address - address < size : address - range.Address < range.Size);

    private void RememberWrite(GuestSpan range)
    {
        if (range.Size == 0 || !range.IsValid) return;
        if ((uint)_shortWriteCount < (uint)_shortWrites.Length)
        {
            _shortWrites[_shortWriteCount++] = range;
            return;
        }
        if (_shortWriteCount >= 0)
        {
            foreach (var write in _shortWrites) _writes.Add(write.Address, write.Size);
            _shortWriteCount = -1;
        }
        if (!_writes.Contains(range.Address, range.Size))
            _writes.Add(range.Address, range.Size);
    }

    private bool ShaderWritesOverlap(ulong address, ulong size)
    {
        if (_shortWriteCount < 0) return _writes.Overlaps(address, size);
        for (var i = 0; i < _shortWriteCount; i++)
            if (Intersects(_shortWrites[i], address, size)) return true;
        return false;
    }

    // Cache the gap between the nearest attachments on either side of the requested pages.
    private bool TargetsMiss(ulong start, ulong last)
    {
        if (start >= _gapStart && last <= _gapLast) return true;
        ulong below = 0, above = ulong.MaxValue;
        foreach (var target in Targets)
        {
            if (target.Size == 0) continue;
            if (target.Address > last) above = Math.Min(above, target.Address - 1);
            else if (target.Address <= start && start - target.Address >= target.Size) below = Math.Max(below, target.End);
            else return false;
        }
        _gapStart = below;
        _gapLast = above;
        return true;
    }

    private bool TargetsOverlap(ulong address, ulong size)
    {
        foreach (var target in Targets)
            if (target.IsValid && Intersects(target, address, size)) return true;
        return false;
    }

    // Retain these exact ranges for operands first fetched later in this generation. Only a layout switch before
    // a clear needs to merge the previous ranges into the window's write history.
    public bool BeforeTargetWrites(ReadOnlySpan<GuestSpan> targets, ulong groupedArgument)
    {
        if (!MemoryMarshal.AsBytes(targets).SequenceEqual(MemoryMarshal.AsBytes(Targets)))
        {
            if (_targetsWritten)
                foreach (var target in Targets) RememberWrite(target);
            if (_targetStorage.Length < targets.Length) _targetStorage = new GuestSpan[targets.Length];
            targets.CopyTo(_targetStorage);
            _targetCount = targets.Length;
            _targetsWritten = false;
            _gapStart = ulong.MaxValue;
            _gapLast = 0;
        }
        if (groupedArgument != 0)
        {
            var page = groupedArgument & ~(TrackerLayout.PageBytes - 1);
            if (!TargetsMiss(page, page | (TrackerLayout.PageBytes - 1))) return false;
        }
        _targetsWritten = true;
        if (_readStart > _readLast || TargetsMiss(_readStart, _readLast)) return true;
        foreach (var target in targets) PreserveReads(target.Address, target.Size, Executing);
        return true;
    }

    public bool BeforeShaderWrite(ulong address, ulong size, (ulong Address, int Size) writer)
    {
        var range = new GuestSpan(address, size);
        RememberWrite(range);
        if (_readStart > _readLast || !Intersects(range, _readStart, _readLast - _readStart + 1)) return false;
        return PreserveReads(address, size, writer);
    }

    // Only the executing indirect packet's own record can keep its pre-write operand.
    private bool PreserveReads(ulong address, ulong size, (ulong Address, int Size) writer)
    {
        bool overlaps = false;
        Span<byte> backing = stackalloc byte[20];
        var reads = Records(_published, out var count);
        for (int i = FirstOverlap(reads, count, address, size); i < count; i++)
        {
            var read = reads[i];
            if (read.Address >= address && read.Address - address >= size) break;
            if (read.Invalidated || !read.Overlaps(address, size)) continue;
            overlaps = true;
            if (read.Address != writer.Address || read.Size != writer.Size)
            {
                read.Invalidated = true;
                continue;
            }
            if (read.Bytes is not null) continue;
            // Another queue's GPU write can reach a fetched record; reading it now would wait for that GPU work.
            if (host.HasGpuWrittenCommandData(read.Address, (uint)read.Size))
            {
                read.Invalidated = true;
                continue;
            }
            var bytes = new byte[read.Size];
            if (!host.TryReadGuestOperand(read.Address, bytes))
            {
                read.Invalidated = true;
                continue;
            }
            read.Bytes = bytes;
            MayHaveSavedReads = true;
            // A CPU-writable page need not fault on every subsequent store. Retain the backing
            // comparison for a CPU value; an overlaid value can have different backing.
            if (host.TryReadIndirectBacking(read.Address, backing[..read.Size]) && backing[..read.Size].SequenceEqual(bytes))
                read.Backing = bytes;
        }
        return overlaps;
    }

    // Guest stores and CP writes mark the whole range under the index lock when the overlap check finds a live record.
    // Inserts and clears can occur only before or after that walk.
    public void Invalidate(ulong address, ulong size)
    {
        if (!Overlaps(address, size)) return;
        lock (_reads)
        {
            long sequence = Interlocked.Increment(ref _markSequence);
            try
            {
                var reads = Records(_published, out var count);
                for (int i = FirstOverlap(reads, count, address, size); i < count; i++)
                {
                    var read = reads[i];
                    if (read.Address >= address && read.Address - address >= size) break;
                    if (read.Overlaps(address, size)) read.Invalidated = true;
                }
            }
            finally
            {
                Volatile.Write(ref _markSequence, unchecked(sequence + 1));
            }
        }
    }

    private static int FirstOverlap(Read[] reads, int count, ulong address, ulong size)
    {
        int high = count;
        if (size == 0 || high == 0) return high;
        var first = address - Math.Min(address, 19); // the longest record is five dwords
        if (reads[high - 1].Address < first ||
            (reads[0].Address >= address && reads[0].Address - address >= size)) return high;
        int low = 0;
        while (low < high)
        {
            int mid = low + (high - low) / 2;
            if (reads[mid].Address < first) low = mid + 1;
            else high = mid;
        }
        return low;
    }

    // Other threads (deferred-run finalizers, kernel writes) publish only accepted writes belonging to the original
    // queue interval. The generation only grows: a write for an earlier one is dropped, and one that races a clear
    // stays tagged with its own generation.
    public void NoteWrite(ulong address, ulong size, long generation)
    {
        if (size == 0 || !new GuestSpan(address, size).IsValid || generation != Volatile.Read(ref _generation)) return;
        lock (_otherWrites)
        {
            if (generation != Volatile.Read(ref _generation)) return;
            if (_otherGeneration != generation)
            {
                _otherWrites.Clear();
                Volatile.Write(ref _otherGeneration, generation);
            }
            if (!_otherWrites.Contains(address, size)) _otherWrites.Add(address, size);
        }
    }

    public void Clear()
    {
        if (!_writes.IsEmpty) _writes.Clear();
        _shortWriteCount = 0;
        _readStart = ulong.MaxValue;
        _readLast = 0;
        _targetsWritten = false;
        MayHaveSavedReads = false;
        Volatile.Write(ref _generation, _generation + 1);
        if (!HasReads) return;
        lock (_reads)
        {
            Volatile.Write(ref _published, Array.Empty<Read>());
        }
    }
}

// CPU faults and explicit command-processor stores affect every guest queue.
internal sealed class IndirectArgumentWrites
{
    private IndirectArgumentWindow[] _windows = [];

    // Only the interpreter thread registers queues, once on their first indirect packet.
    public void Register(IndirectArgumentWindow window) => Volatile.Write(ref _windows, [.. _windows, window]);

    public void Invalidate(ulong address, ulong size)
    {
        foreach (var window in Volatile.Read(ref _windows)) window.Invalidate(address, size);
    }
}
