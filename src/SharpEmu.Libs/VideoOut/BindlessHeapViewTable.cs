// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.ShaderCompiler.Resources;

namespace SharpEmu.Libs.VideoOut;

// The runs of set-1 elements the heap views of the draws hold (see BindlessHeap, HeapView): one run per heap V# and
// descriptor offset (BindlessHeapDescriptor.ViewKey), at least as long as its records. A view that is read again keeps its run, so the elements the
// shaders marked stay resolved. A new view takes over a run long enough for it of a view of its shape that no pending command reads any more: a
// table the guest allocates for each frame is the same records at another address, and most of its elements stay as they are, even when the
// frame's table has a few records more or less (a terrain's tile list grows and shrinks while the camera moves). A view longer than every run of
// its shape gets a longer run, so the counts that follow fit in it. A packed heap is one view at any count (a texture heap the guest
// streams more textures into): when it outgrows its run it takes a longer one, and the old run stays for the commands that read it.
// Otherwise it takes free elements, then the elements of neighboring views no pending command reads, least recently used first,
// when those are enough, and at last shares the run of a view of its shape that is still read, as one heap that moved (a title's whole texture
// heap, kept in two copies, is larger than half of set 1).
internal sealed class BindlessHeapViewTable(uint capacity)
{
    internal sealed class Region
    {
        // The heap whose records the run's elements hold now, with the largest V# bound acquired for a pointer run.
        public required BindlessHeapDescriptor Heap { get; set; }
        // The view the run serves now: its records are the run's first elements.
        public required HeapView View { get; set; }
        // The elements the run holds, its view's records and the ones it keeps for a longer view of its shape.
        public required uint Length { get; set; }
        // The set-1 arrays (BindlessHeap slots, one bit each) the shaders have read the run's records through. A new run
        // starts with those of the latest run of its shape: the caller resolves a small view's records in these arrays
        // before its first read instead of waiting for the shader's marks.
        public uint Slots;
        // The records and arrays the caller has resolved every record of (a small view): it adds the missing entries again
        // only when either grows.
        public uint ResolvedRecords;
        public uint ResolvedSlots;
        // The table and the epoch of guest memory in which its samplers were too many to resolve whole.
        public (BindlessHeapDescriptor Heap, long Epoch) Scattered;
        // Set by Acquire: a command not yet completed read the run before this use, so its elements must not change
        // (Fork gives the view another run instead).
        public bool ReadByPending;
        // The program view (BindlessHeapDescriptor.Demand) that last read through the run, whose requests it reports.
        public ulong Demand { get; set; }
        public ulong LastUsedTick;
        // The heap whose turn the run waits for (Reserve), and the completed tick it began to wait at.
        public BindlessHeapDescriptor? ReservedFor;
        public ulong ReservedTick;
        public long LastUsedFrame;
        // Largest valid raw V# count watched for stream writes at this region's current base.
        public uint StreamWriteRecords;

        public bool Holds(uint element) => element >= View.First && element - View.First < View.Records;

        // The run's descriptors as a heap of their own, for reading them in guest memory: the first one's address, a
        // stride apart, each of the size its heap reads (an R128 view's are 16 bytes).
        public BindlessHeapDescriptor Descriptors =>
            Heap with { Base = View.DescriptorAddress(Heap, 0), Records = View.Records, Stride = View.Stride, Immediate = 0 };
    }

    // Sorted by first element; runs never overlap.
    private readonly List<Region> _regions = [];
    private readonly Dictionary<BindlessHeapDescriptor, Region> _byHeap = [];

    // The most records each program view (BindlessHeapDescriptor.Demand) has read, which its views hold beyond what the draws
    // name. They are the program's, not the heap's: a table the guest writes at another address each frame is read the same
    // way, and its view at a new address holds them from its first draw.
    private readonly Dictionary<ulong, uint> _requested = [];

    private readonly Dictionary<BindlessHeapDescriptor, Region> _reserved = [];

    // A frame can take hundreds of submissions. A heap whose turn does not come for a few frames gives the run back.
    private const ulong ReservationTicks = 1024;

    // Render workers look views up (ViewOf) while the render thread changes the table.
    private readonly Lock _gate = new();

    // The run positions FindReleasable queues, kept from one search to the next.
    private int[] _releasableQueue = [];

    public IReadOnlyList<Region> Regions => _regions;

    // Records that the shader of a program view (BindlessHeapDescriptor.Demand) read at a record its view had no element
    // for: its next views hold at least that many, as far as the table and the guest heap records (below
    // BindlessHeap.CallRecordFirstIndex) allow.
    public void Request(ulong demand, uint records)
    {
        using var held = _gate.EnterScope();
        if (demand != 0 && records != 0 && (!_requested.TryGetValue(demand, out var known) || records > known))
        {
            _requested[demand] = records;
        }
    }

    // The run of the heap view. A view without one takes over a run long enough for it of a view of its shape last used at or
    // before completedTick (moved: the run holds this heap's records from now on, and its elements are to be compared with them),
    // or free elements, or those of neighboring views no pending command reads when they are enough (released sees each one before
    // its elements are taken), or shares the run of a view of its shape that is still read (moved). Null when the view has
    // no records or the table has no room for it.
    public Region? Acquire(in BindlessHeapDescriptor descriptor, ulong tick, ulong completedTick, Action<Region> released, out bool moved, long frame = 0) =>
        Acquire(descriptor, tick, completedTick, released, out moved, out _, frame);

    // grownFrom is the run a packed heap outgrew: the view's new run holds the same records from the same first record on,
    // so the caller can give it that run's elements at once.
    public Region? Acquire(in BindlessHeapDescriptor descriptor, ulong tick, ulong completedTick, Action<Region> released, out bool moved,
        out Region? grownFrom, long frame = 0)
    {
        using var held = _gate.EnterScope();
        var region = AcquireKey(descriptor, RecordsOf(descriptor), tick, completedTick, released, out moved, out grownFrom, frame);
        if (region is not null && descriptor.Demand != 0)
        {
            region.Demand = descriptor.Demand;
        }

        return region;
    }

    // A shader that read past the view's records asked for the ones it needs (Request); the view holds them from its next draw on.
    private uint RecordsOf(in BindlessHeapDescriptor heap)
    {
        var wanted = heap.PointeeOffset is null && _requested.TryGetValue(heap.Demand, out var requested) ? Math.Min(requested, BindlessHeap.CallRecordFirstIndex) : 0;
        return Math.Min(Math.Max(heap.ViewRecords, wanted), capacity);
    }

    private static BindlessHeapDescriptor HeldHeapOf(in BindlessHeapDescriptor descriptor, in BindlessHeapDescriptor key) =>
        key.PointeeOffset is null ? key : key with { Records = descriptor.Records };

    // The view for an item that is recorded ahead of its turn, also of a heap that has no run yet, as a table the guest writes at another address each frame.
    // Such a heap reserves the idle run of its shape that it is to take over. The run holds its former heap until the turn of the first item that reads the
    // new one, when Acquire moves it. It is lost to the new heap when an item in front of that one reads the former heap again.
    public HeapView? Reserve(in BindlessHeapDescriptor heap, ulong completedTick)
    {
        using var held = _gate.EnterScope();
        if (ViewOf(heap) is { } known) return known;
        var key = heap.ViewKey;
        if (_byHeap.ContainsKey(key)) return null;
        var records = RecordsOf(heap);
        if (!_reserved.TryGetValue(key, out var region) || region.Length < records)
        {
            var next = HeldHeapOf(heap, key);
            region = FindShape(next, HeapView.Of(next, 0, records), ulong.MaxValue, completedTick, unreserved: true);
            if (region is null) return null;
            Unreserve(region);
            if (_reserved.Remove(key, out var shorter)) shorter.ReservedFor = null;
            (region.ReservedFor, region.ReservedTick) = (key, completedTick);
            _reserved.Add(key, region);
        }

        return (region.View with { Records = records }).ForAccess(heap);
    }

    private void Unreserve(Region region)
    {
        if (region.ReservedFor is not { } key) return;
        region.ReservedFor = null;
        _reserved.Remove(key);
    }

    // The view of a heap that has its run.
    public HeapView? ViewOf(in BindlessHeapDescriptor heap)
    {
        using var held = _gate.EnterScope();
        return heap.Base == 0 || heap.ViewRecords == 0 ? HeapView.None
            : _byHeap.TryGetValue(heap.ViewKey, out var region) && region.View.Records >= Math.Min(heap.ViewRecords, capacity)
                ? region.View.ForAccess(heap) : null;
    }

    // Whether the view that an item recorded ahead of its turn names still serves it: the same elements, up to every record it can read. Those are the
    // ones its V# names and those its shaders have asked for since (Request). A view that only grew for other draws serves it as before.
    public bool Holds(in BindlessHeapDescriptor heap, HeapView recorded)
    {
        using var held = _gate.EnterScope();
        return ViewOf(heap) is { } view && view with { Records = recorded.Records } == recorded &&
            (view.Records == recorded.Records || (view.Records > recorded.Records && recorded.Records >= RecordsOf(heap)));
    }

    // A command of this tick reads the heap's run.
    public void NoteUse(in BindlessHeapDescriptor heap, ulong tick)
    {
        if (_byHeap.TryGetValue(heap.ViewKey, out var region)) region.LastUsedTick = tick;
    }

    // A view whose records changed while commands not yet completed still read its run: the view gets another run (a free
    // one, or that of an idle view of its shape, moved), and the old run keeps its elements for those commands until it is
    // idle; it is then taken over or released like any other. Null when no other run can be had: the caller updates the
    // run in place.
    public Region? Fork(Region region, ulong tick, ulong completedTick, Action<Region> released, out bool moved, long frame = 0)
    {
        using var held = _gate.EnterScope();
        moved = false;
        var heap = region.Heap;
        var key = heap.ViewKey;
        if (!_byHeap.TryGetValue(key, out var keyed) || !ReferenceEquals(keyed, region))
        {
            return null;
        }

        _byHeap.Remove(key);
        var fork = AcquireKey(heap, region.View.Records, tick, completedTick, released, out moved, out _, frame);
        if (fork is null || ReferenceEquals(fork, region))
        {
            _byHeap[key] = region;
            moved = false;
            return null;
        }

        fork.Demand = region.Demand;
        return fork;
    }

    private Region? AcquireKey(in BindlessHeapDescriptor descriptor, uint records, ulong tick, ulong completedTick, Action<Region> released,
        out bool moved, out Region? grownFrom, long frame)
    {
        moved = false;
        grownFrom = null;
        var key = descriptor.ViewKey;
        var heap = HeldHeapOf(descriptor, key);
        if (_byHeap.TryGetValue(key, out var region))
        {
            Unreserve(region);
            if (region.Length >= records || (heap.PointeeOffset is not null && TryExtendPointerRun(region, records)))
            {
                if (heap.Records > region.Heap.Records)
                {
                    region.Heap = heap;
                }

                // A heap that grew within its run's room: the shader reads its new records from now on.
                if (records > region.View.Records)
                {
                    region.View = region.View with { Records = records };
                }

                region.ReadByPending = region.LastUsedTick > completedTick;
                region.LastUsedTick = tick;
                region.LastUsedFrame = frame;
                return region;
            }

            // The guest grew a packed heap past the run (a texture heap it streams more textures into). The run stays for
            // the commands that read it until it is idle; the view takes a run with room to grow again.
            grownFrom = region;
            _byHeap.Remove(key);
        }

        if (heap.Base == 0 || records == 0)
        {
            return null;
        }

        var shape = HeapView.Of(heap, 0, records);
        if (_reserved.TryGetValue(key, out var reserved))
        {
            Unreserve(reserved);
            if (grownFrom is null && reserved.Length >= records && reserved.LastUsedTick <= completedTick && reserved.LastUsedTick < tick)
            {
                moved = true;
                reserved.ReadByPending = false;
                return Move(reserved, heap, records, tick, frame);
            }
        }

        if (grownFrom is null && (FindShape(heap, shape, tick, completedTick, unreserved: true) ?? FindShape(heap, shape, tick, completedTick)) is { } idle)
        {
            moved = true;
            idle.ReadByPending = false;
            return Move(idle, heap, records, tick, frame);
        }

        // The room to grow is taken from free elements only: no view gives its elements up for it.
        var length = grownFrom is null ? RunLength(heap, shape) : GrownLength(records);
        if (length > records && !TryFindGap(length, out _, out _))
        {
            length = records;
        }

        var slots = grownFrom?.Slots ?? LatestShape(heap, shape)?.Slots ?? 0;
        int position;
        uint first;
        if (!TryFindGap(length, out position, out first))
        {
            if (FindReleasable(length, tick, completedTick, grownFrom) is not { } idleRuns)
            {
                if (grownFrom is not null)
                {
                    // No room for a longer run: the view keeps the one it has.
                    _byHeap.Add(key, grownFrom);
                    grownFrom.ReadByPending = grownFrom.LastUsedTick > completedTick;
                    grownFrom.LastUsedTick = tick;
                    grownFrom.LastUsedFrame = frame;
                    var kept = grownFrom;
                    grownFrom = null;
                    return kept;
                }

                if (FindShape(heap, shape, ulong.MaxValue, ulong.MaxValue, sharingPending: true) is not { } shared)
                {
                    return null;
                }

                moved = true;
                shared.ReadByPending = true;
                return Move(shared, heap, records, tick, frame);
            }

            foreach (var idleRun in idleRuns)
            {
                Release(idleRun, released);
            }

            _ = TryFindGap(length, out position, out first);
        }

        region = new Region { Heap = heap, View = HeapView.Of(heap, first, records), Length = length, Slots = slots, LastUsedTick = tick, LastUsedFrame = frame };
        _regions.Insert(position, region);
        _byHeap.Add(key, region);
        return region;
    }

    private bool TryExtendPointerRun(Region region, uint records)
    {
        var next = _regions.IndexOf(region) + 1;
        var end = next < _regions.Count ? _regions[next].View.First : capacity;
        if (records > end - region.View.First)
        {
            return false;
        }

        // A compatible pointer view only adds records. The published prefix stays at the same indices, so pending
        // commands can keep reading it. Requiring space for a second run can clip the longer view even with a free tail.
        region.Length = records;
        return true;
    }

    // The neighboring runs no pending command reads that make room for this many elements when they are released, the
    // least recently used ones; null when no such runs do (no view gives its elements up for nothing). Of the windows of
    // such runs that make the room, the one whose most recent use is oldest wins, then the one of fewest runs, then the
    // first. Only the shortest window from each first run can win, and it ends no earlier than the one from the run before,
    // so one pass finds it: the window's most recent use heads a queue of its runs whose uses get older toward the tail.
    private Region[]? FindReleasable(uint records, ulong tick, ulong completedTick, Region? kept)
    {
        var count = _regions.Count;
        if (_releasableQueue.Length < count)
        {
            _releasableQueue = new int[count];
        }

        var queue = _releasableQueue;
        int head = 0, tail = 0, end = 0, foundStart = -1, foundLength = 0;
        var foundNewest = ulong.MaxValue;
        for (var start = 0; start < count; start++)
        {
            if (!Releasable(_regions[start], tick, completedTick, kept))
            {
                // No window holds this run: the next one starts after it.
                head = tail = 0;
                end = start + 1;
                continue;
            }

            while (head < tail && queue[head] < start)
            {
                head++;
            }

            var first = start == 0 ? 0 : _regions[start - 1].View.First + _regions[start - 1].Length;
            while ((end == start || RunEnd(end) - first < records) && end < count && Releasable(_regions[end], tick, completedTick, kept))
            {
                while (head < tail && _regions[queue[tail - 1]].LastUsedTick <= _regions[end].LastUsedTick)
                {
                    tail--;
                }

                queue[tail++] = end++;
            }

            if (RunEnd(end) - first < records)
            {
                continue;
            }

            var newest = _regions[queue[head]].LastUsedTick;
            if (foundStart < 0 || newest < foundNewest || (newest == foundNewest && end - start < foundLength))
            {
                foundStart = start;
                foundLength = end - start;
                foundNewest = newest;
            }
        }

        return foundStart < 0 ? null : [.. _regions[foundStart..(foundStart + foundLength)]];
    }

    // Where the room before the run at this position ends: at the run's first element, or at the end of the table.
    private uint RunEnd(int position) => position < _regions.Count ? _regions[position].View.First : capacity;

    private static bool Releasable(Region region, ulong tick, ulong completedTick, Region? kept) =>
        region != kept && region.LastUsedTick <= completedTick && region.LastUsedTick < tick;

    // The least recently used run long enough for a view of this shape last used before tick and at or before completedTick.
    private Region? FindShape(in BindlessHeapDescriptor heap, HeapView shape, ulong tick, ulong completedTick, bool sharingPending = false, bool unreserved = false)
    {
        Region? found = null;
        foreach (var candidate in _regions)
        {
            if (SameShape(candidate, heap, shape) && candidate.Length >= shape.Records && ComparableCounts(candidate.Length, shape.Records) &&
                candidate.LastUsedTick <= completedTick && candidate.LastUsedTick < tick &&
                (!unreserved || candidate.ReservedFor is null || completedTick > candidate.ReservedTick + ReservationTicks) &&
                // The same pointer table can have incompatible bounds at its partial tail. Keep both live runs intact.
                (!sharingPending || heap.PointeeOffset is null || candidate.Heap.Base != heap.Base) &&
                (found is null || candidate.LastUsedTick < found.LastUsedTick))
            {
                found = candidate;
            }
        }

        return found;
    }

    // The most recently used run of a view of this shape, whatever its length.
    private Region? LatestShape(in BindlessHeapDescriptor heap, HeapView shape)
    {
        Region? found = null;
        foreach (var candidate in _regions)
        {
            if (SameShape(candidate, heap, shape) && (found is null || candidate.LastUsedTick > found.LastUsedTick))
            {
                found = candidate;
            }
        }

        return found;
    }

    // Records of the same stride, field and descriptor size: a view's record count is not part of its shape.
    private static bool SameShape(Region candidate, in BindlessHeapDescriptor heap, HeapView shape) =>
        candidate.Heap.Sampler == heap.Sampler && candidate.Heap.R128 == heap.R128 &&
        candidate.Heap.PointeeOffset == heap.PointeeOffset &&
        candidate.View with { First = 0, Records = 0 } == shape with { Records = 0 };

    // Whether a table whose record count changes can have had both counts. A few packed descriptors are not a title's whole
    // texture heap at another address, though their shape is the same: in the heap's run they would leave it without its
    // elements.
    private static bool ComparableCounts(uint length, uint records) =>
        Math.Max(length, records) <= MaximumCountedRecords || Math.Max(length, records) / CountRatio <= Math.Min(length, records);

    private const uint MaximumCountedRecords = 1024;
    private const uint CountRatio = 4;

    // A view's first run is as long as its records. A view longer than a run of its shape belongs to a table whose count
    // changes from frame to frame: its run gets a quarter more, rounded up to RunGranularity, when free elements allow,
    // so the next counts fit in it instead of taking a new run each time the count grows.
    private const uint RunGranularity = 32;

    private uint RunLength(in BindlessHeapDescriptor heap, HeapView shape)
    {
        var records = shape.Records;
        foreach (var candidate in _regions)
        {
            if (SameShape(candidate, heap, shape) && candidate.Length < records && ComparableCounts(candidate.Length, records))
            {
                var grown = ((ulong)records + records / 4 + RunGranularity - 1) / RunGranularity * RunGranularity;
                return (uint)Math.Min(grown, capacity);
            }
        }

        return records;
    }

    // A packed heap that outgrew its run: an eighth more.
    private uint GrownLength(uint records) => (uint)Math.Min((ulong)records + records / 8, capacity);

    // A run forked away from its view, or one a grown heap left behind, is no longer the one its heap names.
    private void Unkey(Region region)
    {
        var key = region.Heap.ViewKey;
        if (_byHeap.TryGetValue(key, out var keyed) && ReferenceEquals(keyed, region))
        {
            _byHeap.Remove(key);
        }
    }

    private Region Move(Region region, in BindlessHeapDescriptor heap, uint records, ulong tick, long frame)
    {
        Unkey(region);
        Unreserve(region);
        region.View = region.View with { Records = Math.Min(records, region.Length) };
        region.Heap = heap;
        region.LastUsedTick = tick;
        region.LastUsedFrame = frame;
        _byHeap.Add(heap.ViewKey, region);
        return region;
    }

    // The run that holds the element, or null.
    public Region? Find(uint element)
    {
        var low = 0;
        var high = _regions.Count - 1;
        while (low <= high)
        {
            var middle = (low + high) >> 1;
            var region = _regions[middle];
            if (element < region.View.First)
            {
                high = middle - 1;
            }
            else if (element - region.View.First >= region.Length)
            {
                low = middle + 1;
            }
            else
            {
                return region;
            }
        }

        return null;
    }

    // Gives up runs idle in both submission ticks and guest frames, once no pending command reads them.
    public void ReleaseIdle(ulong idleBefore, ulong completedTick, Action<Region> released, long idleBeforeFrame = long.MaxValue)
    {
        using var held = _gate.EnterScope();
        for (var index = _regions.Count - 1; index >= 0; index--)
        {
            var region = _regions[index];
            if (region.LastUsedTick < idleBefore && region.LastUsedTick <= completedTick && region.LastUsedFrame < idleBeforeFrame)
            {
                Release(region, released);
            }
        }
    }

    private void Release(Region region, Action<Region> released)
    {
        released(region);
        Unreserve(region);
        _regions.Remove(region);
        Unkey(region);
    }

    private bool TryFindGap(uint records, out int position, out uint first)
    {
        first = 0;
        for (position = 0; position < _regions.Count; position++)
        {
            var region = _regions[position];
            if (region.View.First - first >= records)
            {
                return true;
            }

            first = region.View.First + region.Length;
        }

        return capacity - first >= records;
    }
}
