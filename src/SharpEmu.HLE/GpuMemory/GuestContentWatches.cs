// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.HLE.GpuMemory;

public sealed class GuestContentWatch
{
    internal readonly ulong Begin;
    internal readonly ulong End;
    internal volatile bool Written;
    internal volatile bool Released;

    internal GuestContentWatch(ulong begin, ulong end) => (Begin, End) = (begin, end);

    public bool Holds => !Written;

    internal bool Overlaps(ulong begin, ulong end) => Begin < end && begin < End;
}

internal sealed class GuestContentWatches(PageGuard pages) : IDisposable
{
    internal const int MaxOverlaps = 64;

    private readonly object _addGate = new();
    private readonly RegionLock _lock = new();
    private GuestContentWatch[]?[]? _blocks;
    private bool _closed;

    public GuestContentWatch? Add(ulong address, ulong size)
    {
        var begin = address & ~(TrackerLayout.PageBytes - 1);
        var end = (address + size + TrackerLayout.PageBytes - 1) & ~(TrackerLayout.PageBytes - 1);
        lock (_addGate)
        {
            if (_closed) return null;
            var blocks = _blocks ?? new GuestContentWatch[]?[TrackerLayout.BlockCount];
            var first = begin / TrackerLayout.BlockBytes;
            var changed = new GuestContentWatch[(int)((end - 1) / TrackerLayout.BlockBytes - first) + 1][];
            var watch = new GuestContentWatch(begin, end);
            var overlaps = 0;
            for (var index = 0; index < changed.Length; index++)
            {
                var kept = new List<GuestContentWatch>();
                foreach (var other in blocks[first + (ulong)index] ?? [])
                {
                    if (other.Released) continue;
                    if (other.Begin == begin && other.End == end && other.Holds) return other;
                    if (other.Overlaps(begin, end) && ++overlaps >= MaxOverlaps) return null;
                    kept.Add(other);
                }

                kept.Add(watch);
                changed[index] = [.. kept];
            }

            using var held = _lock.Hold();
            for (var index = 0; index < changed.Length; index++) Volatile.Write(ref blocks[first + (ulong)index], changed[index]);
            Volatile.Write(ref _blocks, blocks);
            pages.AddWatch(begin, end - begin, blockReads: false);
            return watch;
        }
    }

    public bool NoteWrite(ulong address, ulong size)
    {
        if (Volatile.Read(ref _blocks) is not { } blocks || size == 0) return false;
        var end = address + size;
        var last = Math.Min((end - 1) / TrackerLayout.BlockBytes, (ulong)TrackerLayout.BlockCount - 1);
        var covered = false;
        for (var block = address / TrackerLayout.BlockBytes; block <= last; block++)
        {
            if (Volatile.Read(ref blocks[block]) is not { } watches) continue;
            foreach (var watch in watches)
            {
                if (watch.Released || !watch.Overlaps(address, end)) continue;
                covered = true;
                Release(watch);
            }
        }

        return covered;
    }

    private void Release(GuestContentWatch watch)
    {
        using var held = _lock.Hold();
        if (watch.Released) return;
        watch.Written = true;
        pages.RemoveWatch(watch.Begin, watch.End - watch.Begin, blockReads: false);
        watch.Released = true;
    }

    public void Dispose()
    {
        lock (_addGate)
        {
            _closed = true;
            foreach (var watches in _blocks ?? [])
                foreach (var watch in watches ?? []) Release(watch);
        }
    }
}
