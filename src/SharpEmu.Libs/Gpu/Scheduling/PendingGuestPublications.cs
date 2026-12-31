// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.GpuMemory;

namespace SharpEmu.Libs.Gpu.Scheduling;

internal sealed class PendingGuestPublications
{
    internal sealed class Entry(int queue, ulong address, ulong size)
    {
        internal readonly int Queue = queue;
        internal readonly ulong Address = address;
        internal readonly ulong Size = size;
        internal ulong End => Address + Size;
        internal ulong Tick;
        internal bool Publishing;
        internal bool Registered;
        internal volatile bool Completed;
        internal bool DeferredLabel;
        // The value is a time: that of the read of the packet, until the GPU gets there.
        internal bool Clock;
        internal uint Query;
        internal ulong Reached;
        // A slice has it in its recording.
        internal bool Stamped;
        // A clock whose label has landed with the time of the read. Nothing waits for that of the GPU but a read by the GPU.
        internal bool Time;
        // The time before it at the address, which a program in front of this clock still reads.
        internal Entry? Older;
        // A read by the GPU goes on past a label, but not past a clock: the title works out its render size from them.
        internal bool HeldFromGpu => !DeferredLabel || Clock;
        // A held-back command write: CPU reads wait for its publication; command-processor reads take Payload, as
        // they take a deferred label, and keep their order after it (ForwardHeldWrites).
        internal bool HeldWrite;
        internal byte[]? Payload;
        // The publication a held-back write lands with (none: at its place in the stream), and the writes that land with this one.
        internal Entry? After;
        internal List<Entry>? Landings;
        internal Action<ReadOnlySpan<Entry>>? Land;
        internal Entry? LandsWith => HeldWrite ? After : this;
        internal long LandingOrdinal => LandsWith?.Ordinal ?? 0;
        // The place of the item that records it among those of the command thread, 0 where that is not known.
        internal long Sequence;
        internal ulong Value;
        // A dump: one word for each bit of the mask, this far apart. The first takes Value, the samples, once they are counted.
        internal uint DumpMask;
        internal uint DumpStride;
        internal bool DumpQueued;
        internal bool Counted;
        // A dump with a GPU slot can be copied into a reading buffer instead of waited for.
        internal long GpuSlot = -1;
        // A buffer can take it before guest memory does: its count is on the card, or its bytes are known and its place in the stream has come.
        internal bool Overlays => GpuSlot >= 0 || (HeldWrite && Registered && Payload is not null);
        // Where the buffers over it stood when they took it. They hold it until the CPU writes there or another buffer takes their place.
        internal (long DirtyEpoch, long Region) OverlaidAt = (-1, -1);
        // Add order across all queues; the scheduler publishes entries in this order.
        internal long Ordinal;
        internal LinkedListNode<Entry>? Node;

        // Lays the payload over bytes read at the address.
        internal void CopyTo(ulong address, Span<byte> bytes)
        {
            var (first, end) = (Math.Max(address, Address), Math.Min(address + (ulong)bytes.Length, Address + Size));
            if (first < end) Payload.AsSpan((int)(first - Address), (int)(end - first)).CopyTo(bytes[(int)(first - address)..]);
        }

        internal static ulong DumpWord(int block, ulong samples) => 1UL << 63 | (block == 0 ? samples : 0);

        // Stores the bytes of the entry at its place in memory, every word in one piece. What lies between the words of a dump stays.
        internal unsafe void Store(byte* place)
        {
            if (Payload is { } bytes) bytes.CopyTo(new Span<byte>(place, bytes.Length));
            else if (DumpMask != 0)
                for (var mask = DumpMask; mask != 0; mask &= mask - 1)
                {
                    var block = System.Numerics.BitOperations.TrailingZeroCount(mask);
                    var offset = (ulong)block * DumpStride;
                    new GuestWordStore(Address + offset, DumpWord(block, Value), sizeof(ulong)).Land(place + offset);
                }
            else new GuestWordStore(Address, Value, (int)Size).Land(place);
        }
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
    // The newest of its own labels that each queue has read. What the queue stores from then on lands no earlier.
    private readonly Dictionary<int, Entry> _ownRead = new();
    private long _nextOrdinal;

    internal long Ordinal => Interlocked.Read(ref _nextOrdinal);
    internal bool NoPendingRanges => _failure is null && Volatile.Read(ref _rangedEntries) == 0;

    private void Track(Entry entry)
    {
        entry.Node = _entries.AddLast(entry);
        entry.Ordinal = _nextOrdinal + 1;
        _queueEntries[entry.Queue] = _queueEntries.GetValueOrDefault(entry.Queue) + 1;
        // A held-back write lands earlier than its place among the entries.
        if (!entry.HeldWrite) _queueNewest[entry.Queue] = entry.Ordinal;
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
    // The clocks among the entries, and the times beside them.
    private int _pendingClocks;
    // The pending ranged entries of each page, oldest first.
    private readonly Dictionary<ulong, List<Entry>> _entriesByPage = new();
    private readonly Stack<List<Entry>> _sparePages = new();
    private readonly List<Entry> _found = new();
    private int _pendingDumps;
    // The held-back writes the render thread has come to, in the order of the stream.
    private readonly List<Entry> _held = [];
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

    // A single-page read must account for both pending entries and additions that already retired.
    internal bool MayTouchPageSince(ulong address, long ordinal)
    {
        var slot = FilterSlot(address >> PageShift);
        return _failure is not null || Volatile.Read(ref _pageFilter[slot]) != 0 || Volatile.Read(ref _pageAdded[slot]) > ordinal;
    }

    // Descriptor and buffer lookups call this often; a range with no pending page skips the lock.
    private bool MayOverlap(ulong address, ulong size)
    {
        if (_failure is not null) return true;
        if (Volatile.Read(ref _rangedEntries) == 0 && Volatile.Read(ref _pendingClocks) == 0) return false;
        var first = address >> PageShift;
        var last = (address + size - 1) >> PageShift;
        if (last - first < 64)
        {
            // Every pending page is counted in its region too, so two clear regions answer for all the pages.
            if (last != first && Volatile.Read(ref _regionFilter[FilterSlot(address >> RegionShift)]) == 0 &&
                Volatile.Read(ref _regionFilter[FilterSlot((address + size - 1) >> RegionShift)]) == 0) return false;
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
        if (!entry.Time) Interlocked.Add(ref _rangedEntries, delta);
        if (!entry.HeldFromGpu) return;
        Interlocked.Add(ref entry.Clock ? ref _pendingClocks : ref _pendingDumps, delta);
        Interlocked.Increment(ref _dumpVersion);
    }

    internal long DumpVersion => Interlocked.Read(ref _dumpVersion);
    internal bool HasPendingDumps => Volatile.Read(ref _pendingDumps) != 0;
    private bool HoldsGpuReads => HasPendingDumps || Volatile.Read(ref _pendingClocks) != 0;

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
                    (includeLabels ? !entry.Time : entry.HeldFromGpu && !(skipGpuSlots && entry.GpuSlot >= 0))) return true;
            return false;
        }
    }

    // Under the lock: the ranged entries that overlap the range, oldest first if ordered. The list is reused by the next call.
    private List<Entry> FindOverlaps(ulong address, ulong size, bool ordered = true, bool times = false)
    {
        _found.Clear();
        var first = address >> PageShift;
        var last = (address + size - 1) >> PageShift;
        var pages = 0;
        void Collect(ulong page, List<Entry> entries)
        {
            var before = _found.Count;
            foreach (var entry in entries)
                if (address < entry.Address + entry.Size && entry.Address < address + size && (times || !entry.Time) &&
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

    // What is still to land in a range that a program reads by address, in the order of the stream. tick: the submission of the newest that no buffer can
    // take before, 0 without one.
    internal Entry[] LandingsOver(ulong address, ulong size, out ulong tick)
    {
        tick = 0;
        if (size == 0 || address > ulong.MaxValue - size || !HasPendingDumps || !MayOverlap(address, size)) return [];
        lock (_gate)
        {
            ThrowIfFailed();
            var landings = new List<Entry>();
            foreach (var entry in FindOverlaps(address, size))
            {
                if (entry.DeferredLabel) continue;
                if (entry.Overlays) landings.Add(entry);
                else if (!entry.Publishing) tick = Math.Max(tick, entry.Tick);
            }

            return [.. landings];
        }
    }

    // Whether something still lands there between the start of a group of items recorded ahead and one of them, or where the place in the stream is not known.
    // What is in front of the group the buffers take when it joins. What the stream has behind the item does not concern it.
    internal bool LandsWithin(ulong address, ulong size, long first, long item)
    {
        if (size == 0 || address > ulong.MaxValue - size) return false;
        if (!HasPendingDumps && _failure is null) return false;
        if (!MayOverlap(address, size)) return false;
        lock (_gate)
        {
            ThrowIfFailed();
            foreach (var entry in FindOverlaps(address, size, ordered: false))
            {
                var place = Volatile.Read(ref entry.Sequence);
                if (!entry.DeferredLabel && (place == 0 || (place >= first && place <= item))) return true;
            }

            return false;
        }
    }

    // For an ordinary buffer read both callbacks are no-ops if no dump overlaps, GPU slots included, which need an overlay.
    internal bool IsClearOfDumps(ulong address, ulong size, out long version)
    {
        version = DumpVersion;
        return IsClearOfDumps(address, size);
    }

    internal bool IsClearOfDumps(ulong address, ulong size) =>
        _failure is null && (!HoldsGpuReads || !HasOverlap(address, size, includeLabels: false));

    internal bool DumpsUnchangedSince(long version) => _failure is null && DumpVersion == version;

    internal bool MayNeedNewOverlay(ulong address, ulong size, long checkedVersion) =>
        DumpVersion != checkedVersion && HasOverlap(address, size, includeLabels: false);

    // GPU resource reads pass includeLabels false; a deferred label only orders later writes.
    internal bool HasOverlap(ulong address, ulong size, bool includeLabels = true, bool skipGpuSlots = false)
    {
        if (size == 0 || address > ulong.MaxValue - size) return false;
        if (!includeLabels && !HoldsGpuReads && _failure is null) return false;
        if (!MayOverlap(address, size)) return false;
        lock (_gate)
        {
            ThrowIfFailed();
            return AnyOverlap(address, size, includeLabels, skipGpuSlots);
        }
    }

    // Where the entries over a range stand for an item of a recording, the hardest to deal with last.
    internal enum Place
    {
        // None in front of the item. What the command thread has read since lands behind it.
        Clear,
        AheadOfRecording,
        InRecording,
        Unknown,
    }

    // first: the first item of the recording. A time of NoteTimeRead does not count. includeLabels as in HasOverlap.
    internal Place PlaceOf(ulong address, ulong size, long first, long sequence, bool includeLabels = true)
    {
        if (size == 0 || address > ulong.MaxValue - size || (!includeLabels && !HoldsGpuReads && _failure is null) ||
            !MayOverlap(address, size)) return Place.Clear;
        var latest = Place.Clear;
        lock (_gate)
        {
            ThrowIfFailed();
            foreach (var entry in FindOverlaps(address, size, ordered: false))
            {
                if (!includeLabels && !entry.HeldFromGpu) continue;
                var place = entry.Sequence == 0 ? Place.Unknown : entry.Sequence >= sequence ? Place.Clear
                    : entry.Sequence < first ? Place.AheadOfRecording : Place.InRecording;
                if (place > latest) latest = place;
            }
        }

        return latest;
    }

    internal int Count { get { lock (_gate) return _entries.Count; } }

    // The command processor sees deferred label bytes at once; a pending dump hides the range.
    internal bool TryOverlayLabels(ulong address, Span<byte> bytes, out int coveredMask) =>
        TryOverlayLabels(-1, address, bytes, out coveredMask, out _);

    // A held-back write lands with an older publication, so the newer of two can land first.
    private static Entry LastToLand(Entry? last, Entry entry) => last?.LandingOrdinal > entry.LandingOrdinal ? last : entry;

    // newestForeign is the used label of another queue that lands last; the reader must keep its order after it.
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

                    if (entry.Queue != readerQueue) newestForeign = LastToLand(newestForeign, entry);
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

                if (entry.Queue != readerQueue) newestForeign = LastToLand(newestForeign, entry);
                else if (!(_ownRead.GetValueOrDefault(readerQueue)?.Ordinal > entry.Ordinal)) _ownRead[readerQueue] = entry;
                var first = Math.Max(address, entry.Address);
                var last = Math.Min(address + size, entry.Address + entry.Size);
                // The render thread puts the time of the GPU in its place at any moment.
                var value = Volatile.Read(ref entry.Value);
                for (var byteAddress = first; byteAddress < last; byteAddress++)
                {
                    var index = (int)(byteAddress - address);
                    bytes[index] = (byte)(value >> (int)(8 * (byteAddress - entry.Address)));
                    coveredMask |= 1 << index;
                }
            }
            return true;
        }
    }

    internal Entry Add(int queue, ulong address, ulong size, long sequence = 0)
    {
        if (size == 0 || address > ulong.MaxValue - size)
            throw new ArgumentOutOfRangeException(nameof(size));
        lock (_gate)
        {
            ThrowIfFailed();
            var entry = new Entry(queue, address, size) { Sequence = sequence };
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

    // It lands together with the newest of what the queue follows or has read, and what is still to land in its range.
    internal Entry AddWrite(int queue, ulong address, ulong size, byte[]? payload = null, Entry? after = null, long sequence = 0)
    {
        if (size == 0 || address > ulong.MaxValue - size)
            throw new ArgumentOutOfRangeException(nameof(size));
        lock (_gate)
        {
            ThrowIfFailed();
            after = after is { Completed: false } ? after.LandsWith : null;
            if (_ownRead.GetValueOrDefault(queue) is { Completed: false } own && !(after?.Ordinal > own.Ordinal)) after = own;
            foreach (var pending in FindOverlaps(address, size))
                if (pending.LandsWith is { Completed: false } first && !(after?.Ordinal > first.Ordinal)) after = first;
            var entry = new Entry(queue, address, size) { HeldWrite = true, Payload = payload, After = after, Sequence = sequence };
            Track(entry);
            return entry;
        }
    }

    internal Entry[] HeldWrites { get { lock (_gate) return [.. _held]; } }

    // How many of them the render thread has come to since the start.
    internal long HeldWritesQueued { get; private set; }

    // False when the publication the write follows has landed: then it lands at its place in the stream.
    internal bool TryLandAfter(Entry entry, Action<ReadOnlySpan<Entry>> land)
    {
        lock (_gate)
        {
            ThrowIfFailed();
            if (entry.After is not { Completed: false } first) return false;
            (first.Landings ??= new()).Add(entry);
            first.Land = land;
            Register(entry, first.Tick);
            return true;
        }
    }

    private long _landed;
    // Moves when a publication has landed: who finds it moved between memory and the pending writes reads both again.
    internal long Landed => Volatile.Read(ref _landed);

    // Lays the held-back writes over bytes read from memory, in their order. False when bytes that are not known are pending there.
    // since: the place in the stream of the newest write that covers all of the range, 0 without one.
    internal bool TryOverlayHeldWrites(int readerQueue, ulong address, Span<byte> bytes, out long since, out Entry? newestForeign)
    {
        (since, newestForeign) = (0, null);
        var size = (ulong)bytes.Length;
        lock (_gate)
        {
            ThrowIfFailed();
            foreach (var entry in FindOverlaps(address, size))
            {
                if (entry.Payload is null) return false;
                if (entry.Queue != readerQueue) newestForeign = LastToLand(newestForeign, entry);
                if (entry.Address <= address && address + size <= entry.Address + entry.Size) since = entry.Sequence;
                entry.CopyTo(address, bytes);
            }
        }

        return true;
    }

    // The same for the render thread, with the writes it has come to.
    internal void OverlayHeldWrites(ulong address, Span<byte> bytes)
    {
        if (bytes.IsEmpty || !MayOverlap(address, (ulong)bytes.Length)) return;
        lock (_gate)
        {
            foreach (var entry in FindOverlaps(address, (ulong)bytes.Length))
                if (entry is { HeldWrite: true, Registered: true, Payload: not null }) entry.CopyTo(address, bytes);
        }
    }

    // The newest entry over the range, when it is a held-back write that covers all of it.
    internal Entry? NewestHeldWrite(ulong address, ulong size)
    {
        lock (_gate)
        {
            return FindOverlaps(address, size) is [.., { HeldWrite: true } newest] && newest.Address <= address &&
                address + size <= newest.Address + newest.Size ? newest : null;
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
            if (entry.HeldWrite)
            {
                HeldWritesQueued++;
                var place = _held.Count;
                while (place != 0 && _held[place - 1].Ordinal > entry.Ordinal) place--;
                _held.Insert(place, entry);
            }

            if (entry.Older is { } older)
            {
                ForgetTime(older);
                entry.Older = null;
            }

            if (!entry.Time && _queueEntries.ContainsKey(entry.Queue))
                _queueTicks[entry.Queue] = Math.Max(_queueTicks.GetValueOrDefault(entry.Queue), tick);
        }
    }

    internal Entry? AddAfterPending(int queue, ulong address, ulong size, ulong value = 0, bool requireCompletion = false, bool clock = false,
        long sequence = 0)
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
                Clock = clock,
                Sequence = sequence,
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
            Entry? last = null;
            foreach (var entry in _entries)
                if (entry.Queue == queue && entry.Registered) last = LastToLand(last, entry);
            return last;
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

    private const int MaximumTimes = 1024;
    private const int MaximumTimeLabels = 4096;
    private const int StoresWithoutRead = 8;
    private readonly Dictionary<ulong, Entry> _times = [];
    private readonly Entry?[] _latestTimes = new Entry?[MaximumTimes];
    private int _nextTime;
    // How often a clock has stored to each label since a program of the GPU read it. Titles take hundreds of times in a frame that no program looks at.
    private readonly Dictionary<ulong, int> _timeStores = [];
    private readonly bool[] _timePages = new bool[1 << PageFilterBits];

    // A read of the GPU, or a copy: the labels in it take the time of the GPU from their next one on. A large buffer that only has them in it does not count.
    // True if one of them waits for its time.
    internal bool NoteTimeRead(ulong address, ulong size)
    {
        var isPending = false;
        if (size == 0 || size > 1UL << PageShift || address > ulong.MaxValue - size ||
            !(Volatile.Read(ref _timePages[FilterSlot(address >> PageShift)]) || Volatile.Read(ref _timePages[FilterSlot((address + size - 1) >> PageShift)]))) return false;
        lock (_gate)
        {
            for (var label = address & ~7UL; label < address + size; label += sizeof(ulong))
            {
                if (!_timeStores.ContainsKey(label)) continue;
                _timeStores[label] = 0;
                isPending |= _times.ContainsKey(label);
            }
        }

        return isPending;
    }

    // Null for a label that no program reads. A time takes the place of the last one at the address, and of the oldest when there are many.
    internal Entry? AddTime(int queue, ulong address, ulong read)
    {
        lock (_gate)
        {
            ThrowIfFailed();
            var older = _times.GetValueOrDefault(address);
            if (!_timeStores.TryGetValue(address, out var stores))
            {
                if (_timeStores.Count == MaximumTimeLabels)
                {
                    _timeStores.Clear();
                    Array.Clear(_timePages);
                    // A kernel must still see outstanding clocks when the history rolls over.
                    foreach (var pending in _times.Keys)
                    {
                        _timeStores[pending] = StoresWithoutRead;
                        Volatile.Write(ref _timePages[FilterSlot(pending >> PageShift)], true);
                    }
                }

                _timeStores[address] = stores = StoresWithoutRead;
                Volatile.Write(ref _timePages[FilterSlot(address >> PageShift)], true);
            }

            if (stores == StoresWithoutRead)
            {
                for (; older is not null; older = older.Older) ForgetTime(older);
                return null;
            }

            _timeStores[address] = stores + 1;
            if (_latestTimes[_nextTime] is { } oldest) ForgetTime(oldest);
            var entry = new Entry(queue, address, sizeof(ulong)) { Clock = true, Time = true, Value = read, Ordinal = _nextOrdinal + 1, Older = older };
            _latestTimes[_nextTime] = _times[address] = entry;
            _nextTime = (_nextTime + 1) % MaximumTimes;
            Index(entry, 1);
            Volatile.Write(ref _nextOrdinal, entry.Ordinal);
            return entry;
        }
    }

    // Takes out the times over the range that the render thread has come to.
    internal Entry[] TakeTimes(ulong address, ulong size)
    {
        if (size == 0 || address > ulong.MaxValue - size || !MayOverlap(address, size)) return [];
        lock (_gate)
        {
            Entry[] times = [.. FindOverlaps(address, size, ordered: false, times: true).Where(static entry => entry is { Time: true, Registered: true })];
            foreach (var entry in times) ForgetTime(entry);
            return times;
        }
    }

    private void ForgetTime(Entry entry)
    {
        if (entry.Completed) return;
        entry.Completed = true;
        if (ReferenceEquals(_times.GetValueOrDefault(entry.Address), entry)) _times.Remove(entry.Address);
        Index(entry, -1);
    }

    internal ulong OverlapTick(ulong address, ulong size, bool includeLabels = true, bool skipGpuSlots = false)
    {
        if (size == 0 || address > ulong.MaxValue - size) return 0;
        if (!MayOverlap(address, size)) return 0;
        lock (_gate)
        {
            ThrowIfFailed();
            ulong tick = 0;
            foreach (var entry in FindOverlaps(address, size, ordered: false, times: !includeLabels))
            {
                if (!entry.Publishing && (includeLabels || (entry.HeldFromGpu && !(skipGpuSlots && entry.GpuSlot >= 0))))
                    tick = Math.Max(tick, entry.Tick);
            }
            return tick;
        }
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

        // Mostly the oldest one.
        if (entry is { HeldWrite: true, Registered: true }) _held.Remove(entry);
        // The label it followed can stay reachable for long.
        entry.Payload = null;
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
            Complete([entry]);
            if (entry.Landings is { } behind) entry.Land!(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(behind));
        }
        catch (Exception exception)
        {
            Fail(exception);
            throw;
        }
    }

    // The stores of the entries are in memory.
    internal void Complete(ReadOnlySpan<Entry> entries)
    {
        lock (_gate)
        {
            foreach (var entry in entries) RetireLocked(entry);
            Volatile.Write(ref _landed, _landed + 1);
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
            Volatile.Write(ref _pendingClocks, 0);
            _entriesByPage.Clear();
            _times.Clear();
            _held.Clear();
            Volatile.Write(ref _pendingDumps, 0);
            Interlocked.Increment(ref _dumpVersion);
        }
    }

    internal void ThrowIfFailed()
    {
        if (_failure is { } failure)
            throw new InvalidOperationException("Guest publication failed.", failure);
    }
}
