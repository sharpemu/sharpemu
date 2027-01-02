// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.InteropServices;
using SharpEmu.HLE.Host;

namespace SharpEmu.HLE.GuestMemory;

public readonly record struct ViewRecord(ulong Address, ulong Size, ulong Offset, HostPageProtection Protection)
{
    public bool WasRestored { get; init; }
}

public sealed unsafe partial class SharedBackingViews : IDisposable
{
    internal static Action<string> OnFatal = message => Environment.FailFast(message);

    private readonly IHostViewMemory _host;
    private readonly HostBackingObject? _backing;
    private readonly object _lock = new();
    private readonly ViewRecordTree _views = new();
    // Small copies stay under the metadata lock to avoid reservation overhead.
    private const ulong ConcurrentCopyMinimumBytes = 64 * 1024;
    private CopyReservation[]? _copyReservations;
    private int _activeCopies;
    private int _copyWaiters;
    private int _mappingWaiters;
    private int _copyAccessBlocked;
    private volatile bool _disposed;

    // Readers retain an immutable root. Updates copy only the affected tree branch.
    private ViewRecordTree.Node? _snapshot;
    private static readonly object EmptySnapshot = new();

    // Single-view accesses in flight; Dispose waits for them before releasing the alias.
    private int _activeAccesses;
    private const int AccessStride = 32;
    private readonly int[] _accessSlots = new int[64 * AccessStride];

    public SharedBackingViews(IHostViewMemory host, ulong size) : this(host, size, false) { }

    internal SharedBackingViews(IHostViewMemory host, ulong size, bool demandCommitted)
    {
        _host = host;
        if (demandCommitted)
            host.TryCreateDemandCommittedBacking(size, out _backing, out _);
        else
            host.TryCreateBacking(size, out _backing, out _);
    }

    public bool IsAvailable => _backing != null && !_disposed;

    public ulong AliasBase => _backing?.AliasBase ?? 0;

    public ulong Size => _backing?.Size ?? 0;

    // The host unmaps whole views only. When a part of one goes, all of the rest is mapped again.
    internal const ulong LargestView = 2UL << 20;

    // How many of the bytes from the offset on one view holds.
    public static ulong BytesOfOneView(ulong offset, ulong size) => Math.Min(size, LargestView - offset % LargestView);

    public bool Clear(ulong offset, ulong size)
    {
        lock (_lock)
        {
            WaitForCopies();
            if (!IsAvailable || !IsWithinBacking(offset, size) || !_host.CommitBacking(_backing!, offset, size))
            {
                return false;
            }

            NativeMemory.Clear((void*)(AliasBase + offset), (nuint)size);
            return true;
        }
    }

    public bool TryWriteBacking(ulong address, ReadOnlySpan<byte> data)
    {
        if (TryAccessSingleView(address, (ulong)data.Length, out var target, out var lease))
        {
            try
            {
                data.CopyTo(new Span<byte>((void*)target, data.Length));
                return true;
            }
            finally
            {
                ExitAccess(lease);
            }
        }

        lock (_lock)
            while (true)
            {
                if (IsAvailable && TryFindRecord(address, (ulong)data.Length, out var record))
                {
                    var offset = record.Offset + address - record.Address;
                    if (!IsWithinBacking(offset, (ulong)data.Length))
                    {
                        return false;
                    }

                    if (_activeCopies != 0 && WaitForBufferCopyConflict(offset, data)) continue;
                    data.CopyTo(new Span<byte>((void*)(AliasBase + offset), data.Length));
                    return true;
                }

                if (WaitForAnyCopy()) continue;
                if (!TryCollectBackingSegments(address, (ulong)data.Length, out var pieces))
                {
                    return false;
                }

                foreach (var (backing, dataOffset, bytes) in pieces)
                {
                    data.Slice(dataOffset, bytes).CopyTo(new Span<byte>((void*)backing, bytes));
                }

                return true;
            }
    }

    // The lock-free single-view read only; false (with nothing read) for anything else.
    public bool TryReadSingleView(ulong address, Span<byte> data)
    {
        if (!TryAccessSingleView(address, (ulong)data.Length, out var source, out var lease))
        {
            return false;
        }

        try
        {
            new ReadOnlySpan<byte>((void*)source, data.Length).CopyTo(data);
            return true;
        }
        finally
        {
            ExitAccess(lease);
        }
    }

    public bool TryWriteSingleView(ulong address, ReadOnlySpan<byte> data)
    {
        if (!TryAccessSingleView(address, (ulong)data.Length, out var target, out var lease))
        {
            return false;
        }

        try
        {
            data.CopyTo(new Span<byte>((void*)target, data.Length));
            return true;
        }
        finally
        {
            ExitAccess(lease);
        }
    }

    public bool TryCopySingleView(ulong destination, ulong source, ulong size)
    {
        if (size > int.MaxValue || !TryAccessSingleView(source, size, out var from, out var sourceLease))
        {
            return false;
        }

        try
        {
            if (!TryAccessSingleView(destination, size, out var to, out var destinationLease))
            {
                return false;
            }

            try
            {
                Buffer.MemoryCopy((void*)from, (void*)to, size, size);
                return true;
            }
            finally
            {
                ExitAccess(destinationLease);
            }
        }
        finally
        {
            ExitAccess(sourceLease);
        }
    }

    public bool TryReadBacking(ulong address, Span<byte> data)
    {
        if (TryAccessSingleView(address, (ulong)data.Length, out var source, out var lease))
        {
            try
            {
                new ReadOnlySpan<byte>((void*)source, data.Length).CopyTo(data);
                return true;
            }
            finally
            {
                ExitAccess(lease);
            }
        }

        lock (_lock)
            while (true)
            {
                // A read inside one mapping needs no temporary segment list.
                if (IsAvailable && TryFindRecord(address, (ulong)data.Length, out var record))
                {
                    var offset = record.Offset + address - record.Address;
                    if (!IsWithinBacking(offset, (ulong)data.Length))
                    {
                        return false;
                    }

                    if (_activeCopies != 0 && WaitForBufferCopyConflict(offset, data)) continue;
                    new ReadOnlySpan<byte>((void*)(AliasBase + offset), data.Length).CopyTo(data);
                    return true;
                }

                if (WaitForAnyCopy()) continue;
                if (!TryCollectBackingSegments(address, (ulong)data.Length, out var pieces))
                {
                    return false;
                }

                foreach (var (backing, dataOffset, bytes) in pieces)
                {
                    new ReadOnlySpan<byte>((void*)backing, bytes).CopyTo(data.Slice(dataOffset, bytes));
                }

                return true;
            }
    }

    // Use temporary storage if a copy segment can overwrite another segment's source.
    public bool TryCopyBacking(ulong destination, ulong source, ulong size)
    {
        if (size >= ConcurrentCopyMinimumBytes && size <= int.MaxValue &&
            TryReserveCopy(destination, source, size, out var reservation))
        {
            using (reservation)
            {
                new ReadOnlySpan<byte>((void*)reservation.Source, (int)size)
                    .CopyTo(new Span<byte>((void*)reservation.Destination, (int)size));
                return true;
            }
        }

        lock (_lock)
            while (true)
            {
                if (IsAvailable && size <= int.MaxValue &&
                    TryFindRecord(source, size, out var sourceRecord) &&
                    TryFindRecord(destination, size, out var destinationRecord))
                {
                    var sourceOffset = sourceRecord.Offset + source - sourceRecord.Address;
                    var destinationOffset = destinationRecord.Offset + destination - destinationRecord.Address;
                    if (!IsWithinBacking(sourceOffset, size) || !IsWithinBacking(destinationOffset, size))
                    {
                        return false;
                    }

                    if (_activeCopies != 0 && WaitForCopyConflict(sourceOffset, size, destinationOffset, size)) continue;
                    // Use the backing alias so CopyTo can detect overlap between different guest views.
                    new ReadOnlySpan<byte>((void*)(AliasBase + sourceOffset), (int)size)
                        .CopyTo(new Span<byte>((void*)(AliasBase + destinationOffset), (int)size));
                    return true;
                }

                if (WaitForAnyCopy()) continue;
                if (!TryCollectBackingSegments(source, size, out var from) || !TryCollectBackingSegments(destination, size, out var to))
                {
                    return false;
                }

                var chunks = CreateCopySegments(from, to);
                if (!HasCrossSegmentOverlap(chunks))
                {
                    foreach (var (fromPtr, toPtr, bytes) in chunks)
                    {
                        Buffer.MemoryCopy((void*)fromPtr, (void*)toPtr, bytes, bytes);
                    }

                    return true;
                }

                var staging = new byte[size];
                foreach (var (backing, dataOffset, bytes) in from)
                {
                    new ReadOnlySpan<byte>((void*)backing, bytes).CopyTo(staging.AsSpan(dataOffset, bytes));
                }

                foreach (var (backing, dataOffset, bytes) in to)
                {
                    staging.AsSpan(dataOffset, bytes).CopyTo(new Span<byte>((void*)backing, bytes));
                }

                return true;
            }
    }

    public bool TryMapReservedRange(ulong address, ulong size, ulong offset, HostPageProtection protection, out HostViewFailure failure)
        => TryMapReservedRange(address, size, offset, protection, false, out failure);

    private bool TryMapReservedRange(ulong address, ulong size, ulong offset, HostPageProtection protection,
        bool wasRestored, out HostViewFailure failure)
    {
        // Keep the mapping and its record under one lock to prevent disposal between them.
        lock (_lock)
        {
            WaitForCopies();
            if (!IsAvailable || !IsWithinBacking(offset, size))
            {
                failure = IsAvailable ? HostViewFailure.OffsetOutOfBounds : HostViewFailure.BackingUnavailable;
                return false;
            }

            if (!_host.TryMapView(_backing!, address, offset, size, protection, out failure))
            {
                return false;
            }

            if (_disposed)
            {
                _ = _host.UnmapView(address, size);
                failure = HostViewFailure.BackingUnavailable;
                return false;
            }

            if (_views.ContainsKey(address))
            {
                OnFatal($"A backing view record already exists at 0x{address:X16}.");
            }

            _views[address] = new ViewRecord(address, size, offset, protection) { WasRestored = wasRestored };
            PublishSnapshot();
        }

        failure = HostViewFailure.None;
        return true;
    }

    public bool Unmap(ulong address, ulong size, out bool holePreserved)
    {
        var lockTaken = false;
        try
        {
            using (GuestMemoryProfile.Measure(GuestMemoryProfile.Operation.SharedViewUnmapLockAcquisition))
                Monitor.Enter(_lock, ref lockTaken);
            using (GuestMemoryProfile.Measure(GuestMemoryProfile.Operation.SharedViewUnmapCopyWait))
                WaitForCopies();
            return UnmapCore(address, size, out holePreserved);
        }
        finally
        {
            if (lockTaken)
                Monitor.Exit(_lock);
        }
    }

    private bool UnmapCore(ulong address, ulong size, out bool holePreserved)
    {
        holePreserved = false;
        if (!IsAvailable || size == 0 || ulong.MaxValue - address < size)
        {
            return false;
        }

        var end = address + size;
        var targets = new List<ViewRecord>();
        using (GuestMemoryProfile.Measure(GuestMemoryProfile.Operation.SharedViewUnmapTargetLookup))
        lock (_lock)
        {
            var current = address;
            while (current < end)
            {
                if (!TryFindRecord(current, 1, out var record))
                {
                    return false;
                }

                var partSize = Math.Min(end, record.Address + record.Size) - current;
                targets.Add(new ViewRecord(current, partSize, record.Offset + current - record.Address, record.Protection));
                current += partSize;
            }
        }

        var removed = new List<ViewRecord>();
        foreach (var target in targets)
        {
            if (!TryUnmapSingleView(target.Address, target.Size, out var partPreserved))
            {
                RestoreMappingsInReverseOrder(removed);
                return false;
            }

            if (!partPreserved)
            {
                OnFatal($"The address range was not kept reserved after unmapping the view at 0x{target.Address:X16}.");
            }

            removed.Add(target);
        }

        // Each removed view leaves a reserved range. Join these ranges into one free range.
        if (removed.Count > 1 && !_host.JoinHoles(address, size))
        {
            RestoreMappingsInReverseOrder(removed);
            return false;
        }

        holePreserved = true;
        return true;
    }

    private bool TryUnmapSingleView(ulong address, ulong size, out bool holePreserved)
    {
        holePreserved = false;
        var old = default(ViewRecord);
        lock (_lock)
        {
            var record = _views.FindAtOrBelow(address);
            if (record.Size != 0)
            {
                if (address + size <= record.Address + record.Size)
                {
                    old = record;
                    using (GuestMemoryProfile.Measure(GuestMemoryProfile.Operation.SharedViewUnmapRecordRemoval))
                        _views.Remove(record);
                    PublishSnapshot();
                }
            }
        }

        if (old.Size == 0)
        {
            return false;
        }

        // The rest of a partly unmapped view is mapped again, which would drop every access change made on its pages since
        // the view was mapped (the GPU memory page watches, a guest mprotect): a write to a page whose GPU data is newer
        // would then land without a fault, and the GPU bytes would later overwrite it. The access is read before the view
        // goes and put back on each part right after it is mapped again (RestoreAccess).
        var access = address != old.Address || size != old.Size ? _host.QueryAccess(old.Address, old.Size) : [];
        using var held = CopyProtected(old, access, address, size);
        bool unmapped;
        GuestMemoryProfile.RecordUnmapSizes(size, old.Size, address - old.Address,
            old.Address + old.Size - address - size);
        using (GuestMemoryProfile.Measure(GuestMemoryProfile.Operation.SharedViewUnmapNativeCall))
            unmapped = _host.UnmapView(old.Address, old.Size);
        if (!unmapped)
        {
            RestoreViewRecord(old);
            return false;
        }

        if (address == old.Address && size == old.Size)
        {
            holePreserved = true;
            return true;
        }

        using var restorationProfile = GuestMemoryProfile.Measure(GuestMemoryProfile.Operation.SharedViewUnmapPartialRestoration);
        var leftSize = address - old.Address;
        var rightAddress = address + size;
        var rightSize = old.Address + old.Size - rightAddress;
        var ok = true;
        if (leftSize != 0 && leftSize != old.Size)
        {
            using var splitProfile = GuestMemoryProfile.Measure(GuestMemoryProfile.Operation.SharedViewRestorationSplit);
            ok = _host.SplitHole(old.Address, leftSize) && ok;
        }

        if (rightSize != 0)
        {
            using var splitProfile = GuestMemoryProfile.Measure(GuestMemoryProfile.Operation.SharedViewRestorationSplit);
            ok = _host.SplitHole(address, size) && ok;
        }

        if (leftSize != 0)
        {
            var mapped = TryMapReservedRange(old.Address, leftSize, old.Offset, old.Protection, true, out _);
            if (mapped)
            {
                RestoreAccess(access, held, old.Address, leftSize, old.Protection);
            }

            ok = mapped && ok;
        }

        if (rightSize != 0)
        {
            var mapped = TryMapReservedRange(rightAddress, rightSize, old.Offset + (rightAddress - old.Address), old.Protection, true, out _);
            if (mapped)
            {
                RestoreAccess(access, held, rightAddress, rightSize, old.Protection);
            }

            ok = mapped && ok;
        }

        if (ok)
        {
            holePreserved = true;
            return true;
        }

        if (leftSize != 0 && Contains(old.Address, leftSize) && !TryUnmapSingleView(old.Address, leftSize, out _))
        {
            OnFatal($"Could not remove the partial backing view at 0x{old.Address:X16} during recovery.");
        }

        if (rightSize != 0 && Contains(rightAddress, rightSize) && !TryUnmapSingleView(rightAddress, rightSize, out _))
        {
            OnFatal($"Could not remove the partial backing view at 0x{rightAddress:X16} during recovery.");
        }

        if (!_host.JoinHoles(old.Address, old.Size))
        {
            OnFatal($"Could not join the reserved ranges at 0x{old.Address:X16} during recovery.");
        }

        RestoreViewMapping(old);
        RestoreAccess(access, held, old.Address, old.Size, old.Protection);
        return false;
    }

    public bool TryAllowExecute(ulong address, ulong size)
    {
        if (size == 0 || ulong.MaxValue - address < size)
        {
            return false;
        }

        lock (_lock)
        {
            WaitForCopies();
            if (!IsAvailable)
            {
                return false;
            }

            var end = address + size;
            var current = address;
            while (current < end)
            {
                if (!TryFindRecord(current, 1, out var record))
                {
                    return false;
                }

                current = record.Address + record.Size;
                if (record.Protection == HostPageProtection.ReadWriteExecute)
                {
                    continue;
                }

                var access = _host.QueryAccess(record.Address, record.Size);
                using var held = CopyProtected(record, access, 0, 0);
                if (!TryUnmapSingleView(record.Address, record.Size, out var holePreserved) || !holePreserved)
                {
                    return false;
                }

                if (!TryMapReservedRange(record.Address, record.Size, record.Offset,
                        HostPageProtection.ReadWriteExecute, record.WasRestored, out _))
                {
                    RestoreViewMapping(record);
                    RestoreAccess(access, held, record.Address, record.Size, record.Protection);
                    return false;
                }

                RestoreAccess(access, held, record.Address, record.Size, HostPageProtection.ReadWriteExecute);
            }

            return true;
        }
    }

    // A view's protection without write.
    private static HostPageProtection WithoutWrite(HostPageProtection protection) => protection switch
    {
        HostPageProtection.ReadWrite => HostPageProtection.ReadOnly,
        HostPageProtection.ReadWriteExecute or HostPageProtection.ExecuteWriteCopy => HostPageProtection.ReadExecute,
        _ => protection,
    };

    private sealed class HeldPages : List<(ulong Address, nint Bytes, int Size)>, IDisposable
    {
        public void Dispose()
        {
            foreach (var pages in this) NativeMemory.Free((void*)pages.Bytes);
        }
    }

    // The bytes of a view's pages that take no store, but for the part that goes. Taken while the view still stands, so nothing of
    // the guest can change them.
    private HeldPages CopyProtected(ViewRecord view, IReadOnlyList<HostPageAccess> access, ulong goneAddress, ulong goneSize)
    {
        var held = new HeldPages();
        foreach (var run in access)
        {
            if (WithoutWrite(run.Protection) != run.Protection) continue;
            Copy(run.Address, Math.Min(run.Address + run.Size, goneAddress));
            Copy(Math.Max(run.Address, goneAddress + goneSize), run.Address + run.Size);
        }

        return held;

        void Copy(ulong start, ulong end)
        {
            if (start >= end) return;
            var bytes = NativeMemory.Alloc((nuint)(end - start));
            NativeMemory.Copy((void*)(AliasBase + view.Offset + (start - view.Address)), bytes, (nuint)(end - start));
            held.Add((start, (nint)bytes, checked((int)(end - start))));
        }
    }

    private List<(ulong Address, byte[] Bytes)>? _unseenStores;

    // The stores that landed while a view was mapped again and raised no fault. Whoever changed the views takes them before the next
    // change, and tells the page watchers once it holds no lock of the mappings any more.
    public List<(ulong Address, byte[] Bytes)>? TakeUnseenStores()
    {
        lock (_lock)
        {
            var stores = _unseenStores;
            _unseenStores = null;
            return stores;
        }
    }

    // Compared by words, the unit programs of the GPU store in: a word of the CPU may repeat some of the bytes that were there.
    private void FindUnseenStores(HeldPages held, ulong address, ulong size)
    {
        foreach (var (start, bytes, length) in held)
        {
            if (start < address || start >= address + size || !TryResolveAlias(start, (ulong)length, out var alias)) continue;
            var before = new ReadOnlySpan<uint>((void*)bytes, length / sizeof(uint));
            var now = new ReadOnlySpan<uint>((void*)alias, before.Length);
            for (var at = now.CommonPrefixLength(before); at < now.Length; at += now[at..].CommonPrefixLength(before[at..]))
            {
                var first = at;
                while (at < now.Length && now[at] != before[at]) at++;
                (_unseenStores ??= []).Add((start + (ulong)first * sizeof(uint), MemoryMarshal.AsBytes(now[first..at]).ToArray()));
            }
        }
    }

    // Gives each page of a part of a view just mapped again with the view's protection the access it had before: the access
    // the host reported for it, or the view's protection where it reported none. The part first loses write in one change
    // (a view mapped without write cannot gain it back), and read as well if a page of it had none, so nothing goes unseen
    // while the pages get their access one run at a time; held tells of the stores that landed before. Nothing changes when
    // every page already has the view's protection or the host reported nothing.
    private void RestoreAccess(IReadOnlyList<HostPageAccess> access, HeldPages held, ulong address, ulong size, HostPageProtection mapped)
    {
        var end = address + size;
        var differs = false;
        var closed = WithoutWrite(mapped);
        foreach (var run in access)
        {
            if (run.Address < end && address < run.Address + run.Size && run.Protection != mapped)
            {
                differs = true;
                if (run.Protection == HostPageProtection.NoAccess) closed = HostPageProtection.NoAccess;
            }
        }

        if (!differs)
        {
            return;
        }

        Apply(address, size, closed, mapped);
        FindUnseenStores(held, address, size);
        var cursor = address;
        foreach (var run in access)
        {
            var start = Math.Max(run.Address, address);
            var stop = Math.Min(run.Address + run.Size, end);
            if (start >= stop)
            {
                continue;
            }

            if (cursor < start)
            {
                Apply(cursor, start - cursor, mapped, closed);
            }

            Apply(start, stop - start, run.Protection, closed);
            cursor = stop;
        }

        if (cursor < end)
        {
            Apply(cursor, end - cursor, mapped, closed);
        }

        void Apply(ulong start, ulong bytes, HostPageProtection protection, HostPageProtection current)
        {
            if (protection != current && !_host.ChangeAccess(start, bytes, protection))
            {
                OnFatal($"Could not restore the page access at 0x{start:X16} after a partial unmap.");
            }
        }
    }

    internal bool IsRestoredView(ulong address)
    {
        lock (_lock)
        {
            return IsAvailable && TryFindRecord(address, 1, out var record) && record.WasRestored;
        }
    }

    // Contains over the published snapshot, without the lock: descriptor validation asks
    // this for every bound buffer, and the lock is contended by guest threads. A true answer
    // is as current as a locked one would be once the lock were released.
    public bool ContainsWithoutLock(ulong address, ulong size)
    {
        if (size == 0 || ulong.MaxValue - address < size || _disposed)
        {
            return false;
        }

        return ViewRecordTree.Covers(Volatile.Read(ref _snapshot), address, address + size);
    }

    public bool Contains(ulong address, ulong size)
    {
        // A change holds the lock over its host call. Only a no has to wait for that: the rest of a cut view is on its way back.
        if (ContainsWithoutLock(address, size))
        {
            return true;
        }

        lock (_lock)
        {
            return ContainsWithoutLock(address, size);
        }
    }

    public ulong CoveredBytes(ulong address, ulong size)
    {
        if (size == 0 || ulong.MaxValue - address < size) return 0;
        lock (_lock)
        {
            return _disposed ? 0 : Math.Min(size, ViewRecordTree.EndOfRun(_snapshot, address) - address);
        }
    }

    public bool OverlapsWithoutLock(ulong address, ulong size)
    {
        if (size == 0 || ulong.MaxValue - address < size || _disposed)
        {
            return false;
        }

        var last = ViewRecordTree.FindAtOrBelow(Volatile.Read(ref _snapshot), address + size - 1);
        return last.Size != 0 && last.Address + last.Size > address;
    }

    public bool Overlaps(ulong address, ulong size)
    {
        if (OverlapsWithoutLock(address, size))
        {
            return true;
        }

        lock (_lock)
        {
            return OverlapsWithoutLock(address, size);
        }
    }

    // The views from the address on, one behind the other, up to the end of the range.
    public List<(ulong Address, ulong Size)> ViewsIn(ulong address, ulong size)
    {
        var views = new List<(ulong, ulong)>();
        lock (_lock)
        {
            for (var view = _views.FindAtOrBelow(address); view.Size != 0 && view.Address == address && size != 0; view = _views.FindAtOrBelow(address))
            {
                views.Add((view.Address, view.Size));
                address += view.Size;
                size -= Math.Min(size, view.Size);
            }
        }

        return views;
    }

    // Whether the range cuts no view and leaves none out.
    public bool IsWholeViews(ulong address, ulong size)
    {
        lock (_lock)
        {
            var current = address;
            while (current < address + size)
            {
                var record = _views.FindAtOrBelow(current);
                if (record.Size == 0 || record.Address != current)
                {
                    return false;
                }

                current += record.Size;
            }

            return current == address + size;
        }
    }

    // Remove all recorded views before releasing the backing alias and object.
    public void Dispose()
    {
        List<ViewRecord> views;
        lock (_lock)
        {
            WaitForCopies();
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            views = new List<ViewRecord>(_views);
            _views.Clear();
            PublishSnapshot();
        }

        // A lock-free access that found a view before the snapshot emptied still copies
        // through the alias; let it finish before the alias is released.
        Interlocked.Exchange(ref _copyAccessBlocked, 1);
        WaitForAccesses();

        foreach (var view in views)
        {
            if (!_host.UnmapView(view.Address, view.Size))
            {
                OnFatal($"Could not remove the backing view at 0x{view.Address:X16} during disposal.");
            }
        }

        _backing?.Dispose();
    }

    private bool TryCollectBackingSegments(ulong address, ulong size, out List<(ulong Backing, int DataOffset, int Bytes)> pieces)
    {
        pieces = new List<(ulong, int, int)>();
        if (!IsAvailable || size == 0 || ulong.MaxValue - address < size)
        {
            return false;
        }

        var end = address + size;
        var current = address;
        while (current < end)
        {
            if (!TryFindRecord(current, 1, out var record))
            {
                return false;
            }

            var bytes = Math.Min(end, record.Address + record.Size) - current;
            var offset = record.Offset + current - record.Address;
            if (!IsWithinBacking(offset, bytes))
            {
                return false;
            }

            pieces.Add((AliasBase + offset, (int)(current - address), (int)bytes));
            current += bytes;
        }

        return true;
    }

    private static List<(ulong From, ulong To, int Bytes)> CreateCopySegments(
        List<(ulong Backing, int DataOffset, int Bytes)> from,
        List<(ulong Backing, int DataOffset, int Bytes)> to)
    {
        var chunks = new List<(ulong, ulong, int)>();
        var i = 0;
        var j = 0;
        var offset = 0;
        while (i < from.Count && j < to.Count)
        {
            var fromEnd = from[i].DataOffset + from[i].Bytes;
            var toEnd = to[j].DataOffset + to[j].Bytes;
            var end = Math.Min(fromEnd, toEnd);
            chunks.Add((
                from[i].Backing + (ulong)(offset - from[i].DataOffset),
                to[j].Backing + (ulong)(offset - to[j].DataOffset),
                end - offset));
            offset = end;
            i += fromEnd == end ? 1 : 0;
            j += toEnd == end ? 1 : 0;
        }

        return chunks;
    }

    private static bool HasCrossSegmentOverlap(List<(ulong From, ulong To, int Bytes)> chunks)
    {
        for (var a = 0; a < chunks.Count; a++)
        {
            for (var b = 0; b < chunks.Count; b++)
            {
                if (a != b && chunks[a].From < chunks[b].To + (ulong)chunks[b].Bytes &&
                    chunks[b].To < chunks[a].From + (ulong)chunks[a].Bytes)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private bool TryFindRecord(ulong address, ulong size, out ViewRecord record) => TryFindRecord(_views.Snapshot, address, size, out record);

    // Neighbours that hold neighbouring parts of the backing answer as one view.
    private static bool TryFindRecord(ViewRecordTree.Node? views, ulong address, ulong size, out ViewRecord record)
    {
        record = ViewRecordTree.FindAtOrBelow(views, address);
        if (size == 0 || ulong.MaxValue - address < size || record.Size == 0)
        {
            return false;
        }

        while (address + size > record.Address + record.Size)
        {
            var next = ViewRecordTree.FindAtOrBelow(views, record.Address + record.Size);
            if (next.Address != record.Address + record.Size || next.Offset != record.Offset + record.Size)
            {
                return false;
            }

            record = record with { Size = record.Size + next.Size };
        }

        return true;
    }

    // Must be called under _lock after every change to _views.
    private void PublishSnapshot()
    {
        Volatile.Write(ref _snapshot, _views.Snapshot);
    }

    // Resolves an access that lies inside one view to its alias address and registers
    // it as in flight. The caller returns its slot with ExitAccess. Anything
    // else (spanning views, unmapped, disposed) is left to the locked path.
    private bool TryAccessSingleView(ulong address, ulong size, out ulong target, out int lease)
    {
        lease = 0;
        target = 0;
        if (size == 0 || ulong.MaxValue - address < size)
        {
            return false;
        }

        if (Volatile.Read(ref _copyAccessBlocked) != 0) return false;
        lease = EnterAccess();
        // Register before the gate check so a reservation waits for admitted access.
        if (Volatile.Read(ref _copyAccessBlocked) != 0)
        {
            ExitAccess(lease);
            return false;
        }
        if (TryFindAlias(Volatile.Read(ref _snapshot), address, size, out target))
        {
            return true;
        }

        ExitAccess(lease);
        return false;
    }

    // Common reads and writes update separate cache lines. A slot can be shared
    // by several threads, so entry and exit still use interlocked operations.
    private int EnterAccess()
    {
        var slot = (Environment.CurrentManagedThreadId & 63) * AccessStride;
        Interlocked.Increment(ref _accessSlots[slot]);
        return slot;
    }

    private void ExitAccess(int slot) => Interlocked.Decrement(ref _accessSlots[slot]);

    private void WaitForAccesses()
    {
        var spin = new SpinWait();
        while (Volatile.Read(ref _activeAccesses) != 0) spin.SpinOnce();
        for (var i = 0; i < _accessSlots.Length; i += AccessStride)
            while (Volatile.Read(ref _accessSlots[i]) != 0) spin.SpinOnce();
    }

    public bool TryEnterAliasAccess(out int lease)
    {
        lease = EnterAccess();
        if (Volatile.Read(ref _copyAccessBlocked) == 0 && !_disposed && _backing != null) return true;
        ExitAccess(lease);
        return false;
    }

    public void ExitAliasAccess(int lease) => ExitAccess(lease);

    public object AliasSnapshot => (object?)Volatile.Read(ref _snapshot) ?? EmptySnapshot;

    public bool TryEnterAliasAccess()
    {
        if (Volatile.Read(ref _copyAccessBlocked) != 0) return false;
        Interlocked.Increment(ref _activeAccesses);
        if (Volatile.Read(ref _copyAccessBlocked) == 0 && !_disposed && _backing != null)
        {
            return true;
        }

        Interlocked.Decrement(ref _activeAccesses);
        return false;
    }

    public void ExitAliasAccess() => Interlocked.Decrement(ref _activeAccesses);

    public bool TryResolveAlias(ulong address, ulong size, out ulong target)
    {
        target = 0;
        return size != 0 && ulong.MaxValue - address >= size && TryFindAlias(Volatile.Read(ref _snapshot), address, size, out target);
    }

    private bool TryFindAlias(ViewRecordTree.Node? snapshot, ulong address, ulong size, out ulong target)
    {
        target = 0;
        if (TryFindRecord(snapshot, address, size, out var record) && !_disposed && _backing != null)
        {
            var offset = record.Offset + address - record.Address;
            if (IsWithinBacking(offset, size))
            {
                target = AliasBase + offset;
                return true;
            }
        }

        return false;
    }

    private bool IsWithinBacking(ulong offset, ulong size) =>
        size != 0 && offset < Size && size <= Size - offset;

    private void RestoreViewRecord(ViewRecord record)
    {
        lock (_lock)
        {
            _views[record.Address] = record;
            PublishSnapshot();
        }
    }

    private void RestoreViewMapping(ViewRecord record)
    {
        if (!TryMapReservedRange(record.Address, record.Size, record.Offset, record.Protection, true, out _))
        {
            OnFatal($"Could not restore the backing view at 0x{record.Address:X16}.");
        }
    }

    private void RestoreMappingsInReverseOrder(List<ViewRecord> records)
    {
        for (var index = records.Count - 1; index >= 0; index--)
        {
            RestoreViewMapping(records[index]);
        }
    }
}
