// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.Libs.Gpu.Scheduling;

internal sealed class PendingGuestPublications
{
    internal sealed class Entry(int queue, ulong address, ulong size)
    {
        internal readonly int Queue = queue;
        internal readonly ulong Address = address;
        internal readonly ulong Size = size;
        internal ulong Tick;
        internal bool Publishing;
        internal bool Registered;
        internal volatile bool Completed;
        internal bool DeferredLabel;
        // A held-back command write: CPU reads wait for its publication; command-processor reads take Payload, as
        // they take a deferred label, and keep their order after it (ForwardHeldWrites).
        internal bool HeldWrite;
        internal byte[]? Payload;
        internal ulong Value;
        // A dump with a GPU slot can be copied into a reading buffer instead of waited for.
        internal long GpuSlot = -1;
        // Add order across all queues; the scheduler publishes entries in this order.
        internal long Ordinal;
        internal uint DumpMask;
        internal uint DumpStride;
        internal LinkedListNode<Entry>? Node;
    }

    private readonly object _gate = new();
    private const int PageShift = 12;
    private const int RegionShift = 21;
    private const int PageFilterBits = 16;
    private readonly LinkedList<Entry> _entries = new();
    // Per-queue entry count and highest registered tick; each deferred label needs both.
    private readonly Dictionary<int, int> _queueEntries = new();
    private readonly Dictionary<int, ulong> _queueTicks = new();
    private readonly Dictionary<int, long> _queueNewest = new();
    private long _nextOrdinal;

    internal long Ordinal => Interlocked.Read(ref _nextOrdinal);
    internal bool NoPendingRanges => _failure is null && Volatile.Read(ref _rangedEntries) == 0;

    private void Track(Entry entry)
    {
        entry.Node = _entries.AddLast(entry);
        entry.Ordinal = _nextOrdinal + 1;
        _queueEntries[entry.Queue] = _queueEntries.GetValueOrDefault(entry.Queue) + 1;
        _queueNewest[entry.Queue] = entry.Ordinal;
        Index(entry, 1);
        // A worker that sees this ordinal must also see the new range in the overlap filters.
        Volatile.Write(ref _nextOrdinal, entry.Ordinal);
    }

    // True when the queue has a pending entry added after the given one, so it publishes later.
    internal bool QueueFollows(int queue, long ordinal)
    {
        lock (_gate) return _queueNewest.TryGetValue(queue, out var newest) && newest > ordinal;
    }

    // Remember additions even after retirement. A collision only forces an extra comparison.
    private readonly long[] _pageAdded = new long[1 << PageFilterBits];
    private readonly int[] _pageFilter = new int[1 << PageFilterBits];
    private readonly int[] _regionFilter = new int[1 << PageFilterBits];
    private int _rangedEntries;
    // The pending ranged entries of each page, oldest first.
    private readonly Dictionary<ulong, List<Entry>> _entriesByPage = new();
    private readonly Stack<List<Entry>> _sparePages = new();
    private readonly List<Entry> _found = new();
    private int _pendingDumps;
    // Counts the dumps added and removed.
    private long _dumpVersion;
    private volatile Exception? _failure;

    private static int FilterSlot(ulong page) => (int)((page * 0x9E37_79B9_7F4A_7C15UL) >> (64 - PageFilterBits));

    internal bool AddedSince(ulong address, ulong size, long ordinal)
    {
        if (_failure is not null || size == 0 || address > ulong.MaxValue - size) return true;
        var first = address >> PageShift;
        var last = (address + size - 1) >> PageShift;
        if (last - first >= 64) return true;
        for (var page = first; page <= last; page++)
            if (Volatile.Read(ref _pageAdded[FilterSlot(page)]) > ordinal) return true;
        return false;
    }

    // Descriptor and buffer lookups call this often; a range with no pending page skips the lock.
    private bool MayOverlap(ulong address, ulong size)
    {
        if (_failure is not null) return true;
        if (Volatile.Read(ref _rangedEntries) == 0) return false;
        var first = address >> PageShift;
        var last = (address + size - 1) >> PageShift;
        if (last - first < 64)
        {
            for (var page = first; page <= last; page++)
                if (Volatile.Read(ref _pageFilter[FilterSlot(page)]) != 0) return true;
            return false;
        }
        var lastRegion = (address + size - 1) >> RegionShift;
        if (lastRegion - (address >> RegionShift) >= 256) return true;
        for (var region = address >> RegionShift; region <= lastRegion; region++)
            if (Volatile.Read(ref _regionFilter[FilterSlot(region)]) != 0) return true;
        return false;
    }

    private void Index(Entry entry, int delta)
    {
        if (entry.Size == 0) return;
        Direct.GuestChangeStamps.Note(entry.Address, entry.Size);
        var last = (entry.Address + entry.Size - 1) >> PageShift;
        for (var page = entry.Address >> PageShift; page <= last; page++)
        {
            var slot = FilterSlot(page);
            if (delta > 0) Volatile.Write(ref _pageAdded[slot], entry.Ordinal);
            Interlocked.Add(ref _pageFilter[slot], delta);
            if (delta > 0)
            {
                if (!_entriesByPage.TryGetValue(page, out var entries))
                    _entriesByPage[page] = entries = _sparePages.TryPop(out var spare) ? spare : new List<Entry>();
                entries.Add(entry);
            }
            else if (_entriesByPage.TryGetValue(page, out var entries) && entries.Remove(entry) && entries.Count == 0)
            {
                _entriesByPage.Remove(page);
                _sparePages.Push(entries);
            }
        }
        var lastRegion = (entry.Address + entry.Size - 1) >> RegionShift;
        for (var region = entry.Address >> RegionShift; region <= lastRegion; region++)
            Interlocked.Add(ref _regionFilter[FilterSlot(region)], delta);
        Interlocked.Add(ref _rangedEntries, delta);
        if (entry.DeferredLabel) return;
        Interlocked.Add(ref _pendingDumps, delta);
        Interlocked.Increment(ref _dumpVersion);
    }

    internal bool HasPendingDumps => Volatile.Read(ref _pendingDumps) != 0;

    private bool AnyOverlap(ulong address, ulong size, bool includeLabels, bool skipGpuSlots)
    {
        var first = address >> PageShift;
        var last = (address + size - 1) >> PageShift;
        if (last - first < (ulong)_entriesByPage.Count)
        {
            for (var page = first; page <= last; page++)
                if (_entriesByPage.TryGetValue(page, out var entries) && Holds(entries)) return true;
            return false;
        }

        foreach (var (page, entries) in _entriesByPage)
            if (page >= first && page <= last && Holds(entries)) return true;
        return false;

        bool Holds(List<Entry> entries)
        {
            foreach (var entry in entries)
                if (address < entry.Address + entry.Size && entry.Address < address + size &&
                    (includeLabels || !(entry.DeferredLabel || (skipGpuSlots && entry.GpuSlot >= 0)))) return true;
            return false;
        }
    }

    // Under the lock: the ranged entries that overlap the range, oldest first if ordered. The list is reused by the next call.
    private List<Entry> FindOverlaps(ulong address, ulong size, bool ordered = true)
    {
        _found.Clear();
        var first = address >> PageShift;
        var last = (address + size - 1) >> PageShift;
        var pages = 0;
        void Collect(ulong page, List<Entry> entries)
        {
            var before = _found.Count;
            foreach (var entry in entries)
                if (address < entry.Address + entry.Size && entry.Address < address + size &&
                    page == Math.Max(entry.Address >> PageShift, first)) _found.Add(entry);
            if (_found.Count != before) pages++;
        }

        if (last - first < (ulong)_entriesByPage.Count)
        {
            for (var page = first; page <= last; page++)
                if (_entriesByPage.TryGetValue(page, out var entries)) Collect(page, entries);
        }
        else
        {
            foreach (var (page, entries) in _entriesByPage)
                if (page >= first && page <= last) Collect(page, entries);
        }

        if (ordered && pages > 1) _found.Sort(static (left, right) => left.Ordinal.CompareTo(right.Ordinal));
        return _found;
    }

    internal Entry[] DumpsOver(ulong address, ulong size)
    {
        if (size == 0 || address > ulong.MaxValue - size || !MayOverlap(address, size)) return [];
        lock (_gate) return [.. FindOverlaps(address, size).Where(static entry => !entry.DeferredLabel)];
    }

    // For an ordinary buffer read both callbacks are no-ops if no dump overlaps, GPU slots included, which need an overlay.
    internal bool IsClearOfDumps(ulong address, ulong size, out long version)
    {
        version = Interlocked.Read(ref _dumpVersion);
        return _failure is null && !HasOverlap(address, size, includeLabels: false);
    }

    internal bool DumpsUnchangedSince(long version) => _failure is null && Interlocked.Read(ref _dumpVersion) == version;

    internal bool MayNeedNewOverlay(ulong address, ulong size, long checkedVersion) =>
        Interlocked.Read(ref _dumpVersion) != checkedVersion && HasOverlap(address, size, includeLabels: false);

    // GPU resource reads pass includeLabels false; a deferred label only orders later writes.
    internal bool HasOverlap(ulong address, ulong size, bool includeLabels = true, bool skipGpuSlots = false)
    {
        if (size == 0 || address > ulong.MaxValue - size) return false;
        if (!MayOverlap(address, size)) return false;
        lock (_gate)
        {
            ThrowIfFailed();
            return AnyOverlap(address, size, includeLabels, skipGpuSlots);
        }
    }

    internal int Count { get { lock (_gate) return _entries.Count; } }

    // The command processor sees deferred label bytes at once; a pending dump hides the range.
    internal bool TryOverlayLabels(ulong address, Span<byte> bytes, out int coveredMask) =>
        TryOverlayLabels(-1, address, bytes, out coveredMask, out _);

    // newestForeign is the newest used label of another queue; the reader must keep its order after it.
    internal bool TryOverlayLabels(int readerQueue, ulong address, Span<byte> bytes, out int coveredMask,
        out Entry? newestForeign)
    {
        coveredMask = 0;
        newestForeign = null;
        var size = (ulong)bytes.Length;
        if (size == 0 || address > ulong.MaxValue - size || !MayOverlap(address, size)) return true;
        lock (_gate)
        {
            ThrowIfFailed();
            if (size == 0 || address > ulong.MaxValue - size) return true;
            foreach (var entry in FindOverlaps(address, size))
            {
                if (!entry.DeferredLabel)
                {
                    // A command-processor reader may take a held write's known bytes; the CPU never does.
                    if (!(entry.HeldWrite && entry.Payload is { } payload && readerQueue >= 0 && ForwardHeldWrites))
                    {
                        return false;
                    }

                    if (entry.Queue != readerQueue) newestForeign = entry;
                    var heldFirst = Math.Max(address, entry.Address);
                    var heldLast = Math.Min(address + size, entry.Address + entry.Size);
                    for (var byteAddress = heldFirst; byteAddress < heldLast; byteAddress++)
                    {
                        var index = (int)(byteAddress - address);
                        bytes[index] = payload[byteAddress - entry.Address];
                        coveredMask |= 1 << index;
                    }

                    continue;
                }

                if (readerQueue >= 0 && entry.Queue != readerQueue) newestForeign = entry;
                var first = Math.Max(address, entry.Address);
                var last = Math.Min(address + size, entry.Address + entry.Size);
                for (var byteAddress = first; byteAddress < last; byteAddress++)
                {
                    var index = (int)(byteAddress - address);
                    bytes[index] = (byte)(entry.Value >> (int)(8 * (byteAddress - entry.Address)));
                    coveredMask |= 1 << index;
                }
            }
            return true;
        }
    }

    internal Entry Add(int queue, ulong address, ulong size)
    {
        if (size == 0 || address > ulong.MaxValue - size)
            throw new ArgumentOutOfRangeException(nameof(size));
        lock (_gate)
        {
            ThrowIfFailed();
            var entry = new Entry(queue, address, size);
            Track(entry);
            return entry;
        }
    }

    // A zero-size entry that holds a queue's later signals behind publications already queued.
    internal Entry AddOrdering(int queue)
    {
        lock (_gate)
        {
            ThrowIfFailed();
            var entry = new Entry(queue, 0, 0);
            Track(entry);
            return entry;
        }
    }

    // A held-back command-processor write; readers wait for it like a dump.
    // A command-processor label read takes a held write's bytes instead of waiting for its publication: the write was
    // held only so the CPU sees it after the foreign label it follows, and the reading queue keeps its own order after
    // it. SHARPEMU_FORWARD_HELD_WRITES=0 makes the reads wait again.
    private static readonly bool DefaultForwardHeldWrites = Environment.GetEnvironmentVariable("SHARPEMU_FORWARD_HELD_WRITES") != "0";

    internal bool ForwardHeldWrites { get; set; } = DefaultForwardHeldWrites;

    internal Entry AddWrite(int queue, ulong address, ulong size, byte[]? payload = null)
    {
        if (size == 0 || address > ulong.MaxValue - size)
            throw new ArgumentOutOfRangeException(nameof(size));
        lock (_gate)
        {
            ThrowIfFailed();
            var entry = new Entry(queue, address, size) { HeldWrite = true, Payload = payload };
            Track(entry);
            return entry;
        }
    }

    internal bool HasQueue(int queue)
    {
        lock (_gate)
        {
            ThrowIfFailed();
            return _queueEntries.ContainsKey(queue);
        }
    }

    internal void Register(Entry entry, ulong tick)
    {
        lock (_gate)
        {
            entry.Tick = tick;
            entry.Registered = true;
            if (_queueEntries.ContainsKey(entry.Queue))
                _queueTicks[entry.Queue] = Math.Max(_queueTicks.GetValueOrDefault(entry.Queue), tick);
        }
    }

    internal Entry? AddAfterPending(int queue, ulong address, ulong size, ulong value = 0, bool requireCompletion = false)
    {
        if (address > ulong.MaxValue - size) throw new ArgumentOutOfRangeException(nameof(size));
        lock (_gate)
        {
            ThrowIfFailed();
            if (!requireCompletion && !_queueEntries.ContainsKey(queue)) return null;
            var entry = new Entry(queue, address, size)
            {
                DeferredLabel = size != 0,
                Value = size == sizeof(uint) ? (uint)value : value,
            };
            Track(entry);
            return entry;
        }
    }

    internal Entry? LastRecorded(int queue)
    {
        lock (_gate)
        {
            ThrowIfFailed();
            for (var node = _entries.Last; node is not null; node = node.Previous)
                if (node.Value.Queue == queue && node.Value.Registered) return node.Value;
            return null;
        }
    }

    // Entries register in queue order, so the running maximum covers every earlier entry.
    // Published entries can raise it, but their ticks are already complete.
    internal ulong PredecessorTick(Entry target)
    {
        lock (_gate)
        {
            ThrowIfFailed();
            return _queueTicks.GetValueOrDefault(target.Queue);
        }
    }

    internal ulong OverlapTick(ulong address, ulong size, bool includeLabels = true, bool skipGpuSlots = false)
    {
        if (size == 0 || address > ulong.MaxValue - size) return 0;
        if (!MayOverlap(address, size)) return 0;
        lock (_gate)
        {
            ThrowIfFailed();
            ulong tick = 0;
            foreach (var entry in FindOverlaps(address, size, ordered: false))
            {
                if (!entry.Publishing && (includeLabels || !(entry.DeferredLabel || (skipGpuSlots && entry.GpuSlot >= 0))))
                    tick = Math.Max(tick, entry.Tick);
            }
            return tick;
        }
    }

    internal void BeginPublishing(List<Entry> entries)
    {
        lock (_gate)
        {
            ThrowIfFailed();
            foreach (var entry in entries) entry.Publishing = true;
        }
    }

    internal void FinishPublishing(List<Entry> entries)
    {
        lock (_gate)
            foreach (var entry in entries) RetireLocked(entry);
    }

    private void RetireLocked(Entry entry)
    {
        if (entry.Node is { List: not null } node)
        {
            _entries.Remove(node);
            Index(entry, -1);
            if (--_queueEntries[entry.Queue] == 0)
            {
                _queueEntries.Remove(entry.Queue);
                _queueTicks.Remove(entry.Queue);
                _queueNewest.Remove(entry.Queue);
            }
        }
        entry.Completed = true;
    }

    // Diagnostic only: names the newest unpublished entry that a wait covers.
    internal void Publish(Entry entry, Action write)
    {
        lock (_gate)
        {
            ThrowIfFailed();
            entry.Publishing = true;
        }
        try
        {
            write();
            lock (_gate) RetireLocked(entry);
        }
        catch (Exception exception)
        {
            Fail(exception);
            throw;
        }
    }

    internal void Fail(Exception exception)
    {
        lock (_gate)
        {
            _failure ??= exception;
            _entries.Clear();
            _queueEntries.Clear();
            _queueTicks.Clear();
            _queueNewest.Clear();
            Array.Clear(_pageFilter);
            Array.Clear(_regionFilter);
            Volatile.Write(ref _rangedEntries, 0);
            _entriesByPage.Clear();
            Volatile.Write(ref _pendingDumps, 0);
            Interlocked.Increment(ref _dumpVersion);
        }
    }

    private void ThrowIfFailed()
    {
        if (_failure is { } failure)
            throw new InvalidOperationException("Guest publication failed.", failure);
    }
}
