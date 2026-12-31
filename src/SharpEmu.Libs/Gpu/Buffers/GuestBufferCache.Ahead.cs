// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.Diagnostics;
using SharpEmu.HLE.GpuMemory;

namespace SharpEmu.Libs.Gpu.Buffers;

// What the published view of the registered buffers (Snapshot) lacks: the buffers that recording threads made for memory without one, and those registered
// since. A buffer made ahead has no owner and no bytes until the render thread comes to its first use in stream order (OwnBuffersAhead, FindBuffer).
public sealed unsafe partial class GuestBufferCache
{
    // Sequence: the last item of the stream that uses it.
    private readonly record struct AheadBuffer(GpuBuffer Buffer, long Sequence, bool Registered);

    private readonly Lock _aheadGate = new();
    private readonly SortedList<ulong, AheadBuffer> _ahead = [];
    // Of the render thread. Segments that are not joined yet can name them; the join refuses those.
    private readonly List<GpuBuffer> _lostAhead = [];
    private static readonly ThreadCounter _madeAhead = new();
    private static readonly ThreadCounter _droppedAhead = new();

    internal static string TakeAheadReport() => FormattableString.Invariant($"buffers_ahead=made:{_madeAhead.Take()},dropped:{_droppedAhead.Take()}");

    // Under the gate. The first entry over a part of the range, or -1.
    private int FirstAhead(ulong address, ulong size)
    {
        int low = 0, high = _ahead.Count;
        while (low < high)
        {
            var middle = (low + high) >>> 1;
            if (_ahead.Values[middle].Buffer.RangeEnd <= address) low = middle + 1;
            else high = middle;
        }

        return low < _ahead.Count && _ahead.Keys[low] < address + size ? low : -1;
    }

    // Under the gate. An entry leaves behind the publication of a view that has its buffer, so the view is asked last.
    private GpuBuffer? FindAhead(ulong address, ulong size, out bool overlaps)
    {
        overlaps = true;
        if (FirstAhead(address, size) is >= 0 and var index) return _ahead.Values[index].Buffer is var buffer && buffer.IsInBounds(address, size) ? buffer : null;
        var view = Snapshot;
        if (view.TryFind(address, size, out var registered, out _)) return registered;
        overlaps = view.Overlaps(address, size);
        return null;
    }

    // For a recording thread, whose own view has no buffer that holds the range.
    internal GpuBuffer? FindBufferAhead(ulong address, ulong size, out bool overlaps)
    {
        lock (_aheadGate) return FindAhead(address, size, out overlaps);
    }

    // The same, but makes the buffer that CreateBuffer would make. Null where that would merge others or take an arena, which only the render thread does.
    internal GpuBuffer? MakeBufferAhead(ulong address, ulong size, long sequence)
    {
        if (!IsValidRange(address, size) || !PageOwnerTable.TryGetPageRange(address, size, out var first, out var end)) return null;
        var (begin, length) = (first * CachingPageSize, (end - first) * CachingPageSize);
        GpuBuffer? made = null;
        while (true)
        {
            lock (_aheadGate)
            {
                var found = FindAhead(begin, length, out var overlaps);
                if (found is not null || overlaps || length >= PiecedRangeSize)
                {
                    made?.Dispose();
                    if (found is not null && _ahead.TryGetValue(found.RangeBegin, out var entry) && entry.Sequence < sequence)
                        _ahead[found.RangeBegin] = entry with { Sequence = sequence };
                    return found;
                }

                if (made is not null)
                {
                    _ahead.Add(begin, new AheadBuffer(made, sequence, false));
                    _madeAhead.Increment();
                    return made;
                }
            }

            // Not under the gate: the driver can take its time, and a full heap releases idle memory of other owners.
            made = NewStandaloneBuffer(begin, length, AllocatesMappedBuffers && FitsMappedBudget(length), clearLater: true);
        }
    }

    // For a recording thread: HoldDeviceAddressWindow with buffers made ahead. False where one cannot be made.
    internal bool HoldDeviceAddressWindowAhead(ulong address, long sequence, List<GpuBuffer> buffers)
    {
        for (var end = DeviceAddressWindowEnd(address); address < end;)
        {
            var stop = Math.Min(end, (address & ~(DeviceAddressFaultWindow - 1)) + DeviceAddressFaultWindow);
            GpuBuffer? owner;
            lock (_aheadGate)
            {
                owner = FindAhead(address, 1, out _);
                if (FirstAhead(address, stop - address) is >= 0 and var next) stop = _ahead.Keys[next];
                stop = Snapshot.NextStart(address, stop);
            }

            var pageEnd = (address | (CachingPageSize - 1)) + 1;
            if (owner is null && _guest.CanRead(address, 1))
            {
                if (stop > pageEnd && !_guest.CanRead(address, stop - address)) stop = pageEnd;
                if ((owner = MakeBufferAhead(address, stop - address, sequence)) is null) return false;
            }

            if (owner is not null) buffers.Add(owner);
            address = owner?.RangeEnd ?? pageEnd;
        }

        return true;
    }

    private GpuBuffer NewStandaloneBuffer(ulong begin, ulong size, bool mapped, bool clearLater = false) => new(
        _device, _scheduler, mapped ? GpuBufferUsage.MappedDeviceLocal : GpuBufferUsage.DeviceLocal, begin,
        GpuBuffer.AllFlags | Silk.NET.Vulkan.BufferUsageFlags.ShaderDeviceAddressBit, size, allowSlab: !mapped || AllocatesMappedBuffers, clearLater);

    private bool OverlapsAhead(ulong address, ulong size)
    {
        lock (_aheadGate) return FirstAhead(address, size) >= 0 || Snapshot.Overlaps(address, size);
    }

    // In front of the segment that uses them. False when one has lost its range to a buffer that the render thread made since.
    internal bool OwnBuffersAhead(List<GpuBuffer> buffers)
    {
        foreach (var buffer in buffers)
            if (!buffer.CacheIdentifier.IsValid && !TryOwnAhead(buffer)) return false;
        return true;
    }

    // For the render thread, which finds no registered buffer that holds the range.
    private ResourceSlotIdentifier OwnBufferAhead(ulong address, ulong size)
    {
        GpuBuffer? buffer;
        lock (_aheadGate) buffer = FirstAhead(address, size) is >= 0 and var index ? _ahead.Values[index].Buffer : null;
        return buffer is not null && buffer.IsInBounds(address, size) && TryOwnAhead(buffer) ? buffer.CacheIdentifier : default;
    }

    // In front of a search for gaps between the owners.
    private void OwnBuffersAheadIn(ulong address, ulong end)
    {
        while (address < end)
        {
            GpuBuffer? buffer;
            lock (_aheadGate) buffer = FirstAhead(address, end - address) is >= 0 and var index ? _ahead.Values[index].Buffer : null;
            if (buffer is null) return;
            if (!buffer.CacheIdentifier.IsValid) TryOwnAhead(buffer);
            address = buffer.RangeEnd;
        }
    }

    private bool TryOwnAhead(GpuBuffer buffer)
    {
        lock (_aheadGate)
        {
            if (!_ahead.TryGetValue(buffer.RangeBegin, out var entry) || !ReferenceEquals(entry.Buffer, buffer)) return false;
            _ahead[buffer.RangeBegin] = entry with { Registered = true };
        }

        buffer.ClearReusedMemory();
        Register(_registry.AllocateBuffer(buffer, buffer.RangeBegin, buffer.RangeSize));
        if (buffer.IsMapped) NotePromotion(buffer, atCreation: true);
        return true;
    }

    private void NoteRegisteredAhead(GpuBuffer buffer)
    {
        // Without a view nobody looks here.
        if (_snapshot.Serial < 0) return;
        lock (_aheadGate)
        {
            while (FirstAhead(buffer.RangeBegin, buffer.RangeSize) is >= 0 and var index)
            {
                if (ReferenceEquals(_ahead.Values[index].Buffer, buffer)) return;
                DropAhead(index);
            }

            _ahead.Add(buffer.RangeBegin, new AheadBuffer(buffer, 0, true));
        }

        RetireLostAhead();
    }

    private void NoteUnregisteredAhead(GpuBuffer buffer)
    {
        lock (_aheadGate)
            if (_ahead.TryGetValue(buffer.RangeBegin, out var entry) && ReferenceEquals(entry.Buffer, buffer)) _ahead.Remove(buffer.RangeBegin);
    }

    // Under the gate.
    private void DropAhead(int index)
    {
        if (_ahead.Values[index] is { Registered: false } entry) _lostAhead.Add(entry.Buffer);
        _ahead.RemoveAt(index);
    }

    private void RetireLostAhead()
    {
        if (_lostAhead.Count == 0) return;
        _droppedAhead.Add(_lostAhead.Count);
        foreach (var buffer in _lostAhead) QueueResourceRetirement(buffer.Dispose);
        _lostAhead.Clear();
    }

    private void ForgetPublishedAhead()
    {
        lock (_aheadGate)
            for (var index = _ahead.Count - 1; index >= 0; index--)
                if (_ahead.Values[index].Registered) _ahead.RemoveAt(index);
    }

    // The items that a buffer was made for have run, and none took it.
    internal void DropUnusedBuffersAhead(long executed)
    {
        lock (_aheadGate)
            for (var index = _ahead.Count - 1; index >= 0; index--)
                if (_ahead.Values[index] is { Registered: false } entry && entry.Sequence <= executed) DropAhead(index);
        RetireLostAhead();
    }

    private void DisposeBuffersAhead()
    {
        lock (_aheadGate)
        {
            foreach (var entry in _ahead.Values)
                if (!entry.Registered) entry.Buffer.Dispose();
            _ahead.Clear();
        }
    }
}
