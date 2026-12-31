// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.GuestMemory;

namespace SharpEmu.HLE.GpuMemory;

public interface IGpuQueueRelay
{
    bool IsGpuQueueThread { get; }

    void Post(Action work);

    bool TryPost(Action work)
    {
        Post(work);
        return true;
    }

    // Return after the work completes. Run it directly when called on the GPU worker.
    void RunOnGpuQueue(Action work);

    // Return false if the relay rejects the work. Rejected work does not run.
    bool TryRunOnGpuQueue(Action work);

    bool TryRunAfterPendingWork(Action work) => TryRunOnGpuQueue(work);
}

public sealed class GuestGpuMemory : IDisposable
{
    [ThreadStatic]
    private static ulong _lastWriteRetryPage;
    [ThreadStatic]
    private static long _lastWriteRetryVersion;

    private readonly PageGuard _pages;
    private readonly GuestContentWatches _contentWatches;
    private readonly ReaderWriterLockSlim _spansLock = new();
    private readonly AvlSpanSet _spans = new();
    // The published spans as arrays. Null while a mapping change runs that has changed them: readers walk the published tree, and
    // the change makes the arrays once at its end, not for each range it maps or unmaps.
    private SpanSnapshot? _spanSnapshot = SpanSnapshot.Empty;
    private volatile bool _disposed;
    private readonly SpanSet _lazySpans = new();
    private SpanSnapshot _lazySnapshot = SpanSnapshot.Empty;
    private static long _lazyCoveredWrites;
    private long _spanVersion;
    private long _unmapVersion;

    public long SpanVersion => Interlocked.Read(ref _spanVersion);

    private const int MappedGroupBits = 30;
    private readonly bool[] _mappedGroups = new bool[TrackerLayout.SpaceBytes >> MappedGroupBits];

    // Whether a span or a lazy range has been registered in the address's GiB, mapped or not by now.
    public bool HeldMapping(ulong address) => Volatile.Read(ref _mappedGroups[address >> MappedGroupBits]);

    private void NoteMappedGroups(ulong address, ulong size)
    {
        for (var group = address >> MappedGroupBits; group <= (address + size - 1) >> MappedGroupBits; group++)
            Volatile.Write(ref _mappedGroups[group], true);
    }

    public long UnmapVersion => Interlocked.Read(ref _unmapVersion);

    private SpanSnapshot? ReadSpans()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return Volatile.Read(ref _spanSnapshot);
    }

    // The caller holds the write lock.
    private void PublishSpans()
    {
        _spans.PublishChanges();
        Volatile.Write(ref _spanSnapshot, _changingMappings ? null : _spans.Snapshot());
    }

    private void PublishSpanArrays()
    {
        if (Volatile.Read(ref _spanSnapshot) is not null) return;
        _spansLock.EnterWriteLock();
        try
        {
            Volatile.Write(ref _spanSnapshot, _spans.Snapshot());
        }
        finally
        {
            _spansLock.ExitWriteLock();
        }
    }
    private sealed record GpuAttachment(IGpuQueueRelay? Gpu, IGpuTickScheduler? Scheduler);

    private readonly object _attachGate = new();
    private GpuAttachment? _attachment;
    private IGuestBufferStore? _buffers;
    private IGuestImageStore? _images;

    public GuestGpuMemory(IGuestAddressSpace addressSpace)
    {
        AddressSpace = addressSpace;
        _pages = new PageGuard(addressSpace);
        _contentWatches = new GuestContentWatches(_pages);
    }

    public IGuestAddressSpace AddressSpace { get; }

    public IGuestBufferStore? Buffers => Volatile.Read(ref _buffers);

    public IGuestImageStore? Images => Volatile.Read(ref _images);

    public PageGuard Pages => _pages;

    // Stores arrive once the host GPU is ready; null stores cannot perform cache recovery.
    public void AttachStores(IGuestBufferStore? buffers, IGuestImageStore? images)
    {
        Volatile.Write(ref _buffers, buffers);
        Volatile.Write(ref _images, images);
    }

    // Retry after recovery, including a watch removed before the fault reached its store.
    public bool TryResolveFault(FaultKind kind, ulong address)
    {
        using var profile = GpuMemoryAccessProfile.MeasureFault(kind);
        // The fault names a byte in the page whose protection stopped the access, so the range ends
        // with that page: a store to the last bytes of a span is still the span's, and an access
        // that reaches into the next page faults again there.
        const ulong accessBytes = 8;
        var faultSize = Math.Min(accessBytes, TrackerLayout.PageBytes - (address & (TrackerLayout.PageBytes - 1)));
        if (!CoversWrites(address, faultSize))
        {
            TraceFault("unregistered");
            return false;
        }
        if (!GuestPermits(kind, address))
        {
            TraceFault("guest-denied");
            return false;
        }

        var buffers = Buffers;
        var images = Images;
        bool handled;
        if (kind == FaultKind.Write)
        {
            // The page opens for reads, too, and the store may leave some of the bytes an image has on it: they land first.
            _ = images?.LandForCpuRead(address, faultSize);
            handled = (buffers?.MarkCpuStore(address, faultSize) ?? false) | (images?.MarkCpuWrite(address, faultSize) ?? false) |
                _contentWatches.NoteWrite(address, faultSize);
        }
        else
        {
            handled = (images?.LandForCpuRead(address, faultSize) ?? false) | (buffers?.DownloadToCpu(address, faultSize) ?? false);
        }

        if (!handled && kind == FaultKind.Write &&
            (TryRetryReleasedWrite(address, faultSize) || _contentWatches.NoteWrite(address, faultSize)))
        {
            TraceFault("write-restored");
            return true;
        }

        if (!handled && kind != FaultKind.Unknown && AddressSpace is IGuestBackedSpace backing &&
            backing.CanRetryRestoredViewAccess(address, RequiredAccess(kind)) &&
            Covers(address, faultSize) && GuestPermits(kind, address) && _pages.Allows(address, kind))
        {
            TraceFault("view-restored");
            return true;
        }

        // A new watch can follow recovery. Let the retried access fault again if necessary.
        TraceFault(handled ? "resolved" : "store-declined");
        return handled;

        void TraceFault(string result)
        {
            if (GuestGpuMemoryHook.Traces(address, faultSize))
                GuestGpuMemoryHook.Trace(address, faultSize,
                    $"fault={kind} result={result} guest={_pages.Permissions.Lookup(address)} buffers={Buffers != null} images={Images != null} {_pages.DescribeWatchers(address)}");
        }
    }

    // Only a mapped and permitted destination can bypass the faulting stores. Keep
    // the usual reservation and both image and buffer notifications for the write.
    internal unsafe bool TryWriteProtected(ulong destination, ulong argument, ulong size, bool fill)
    {
        if (size == 0 || size > int.MaxValue || AddressSpace is not IGuestBackedSpace backing ||
            !Covers(destination, size) || !GuestPermitsThroughout(destination, size, GuestPageProtection.Write))
            return false;
        if (!fill && (Overlaps(destination, argument, size) || !Covers(argument, size) ||
            !GuestPermitsThroughout(argument, size, GuestPageProtection.Read) || Buffers?.MayHoldGpuData(argument, size) == true))
            return false;
        // The copy reads past the read watches.
        if (!fill) _ = Images?.LandForCpuRead(argument, size);
        if (!backing.TryResolveBackingAlias(destination, size, out _) ||
            (!fill && !backing.TryResolveBackingAlias(argument, size, out _))) return false;

        var write = BeginManagedWrite(destination, size, emulatorWrite: true);
        var changed = t_changedRuns ??= [];
        var compared = false;
        try
        {
            if (!backing.TryEnterBackingAliasAccess(out var lease)) return false;
            try
            {
                ulong source = 0;
                if (!backing.TryResolveBackingAlias(destination, size, out var target) || target == 0 ||
                    (!fill && (!backing.TryResolveBackingAlias(argument, size, out source) || source == 0 ||
                        Overlaps(source, target, size)))) return false;

                changed.Clear();
                WriteChangedPages(destination, (byte*)source, (byte)argument, (byte*)target, size, changed);
                compared = true;
                return true;
            }
            finally
            {
                backing.ExitBackingAliasAccess(lease);
            }
        }
        finally
        {
            if (compared) write.LandChangedRuns(changed);
            else write.Dispose();
        }

        static bool Overlaps(ulong left, ulong right, ulong length) =>
            left < right ? right - left < length : left - right < length;
    }

    internal void ReleaseCopyDestination(ulong destination, ulong size)
    {
        if (size == 0 || !new GuestSpan(destination, size).IsValid) return;
        var end = destination + size;
        for (var page = destination & ~(TrackerLayout.PageBytes - 1); page < end; page += TrackerLayout.PageBytes)
        {
            if (!ReadOnlyPageMap.IsSet(page)) continue;
            TryResolveFault(FaultKind.Write, Math.Max(page, destination));
            if (ReadOnlyPageMap.IsSet(page)) ReadOnlyPageMap.Clear(page);
        }
    }

    private bool GuestPermitsThroughout(ulong address, ulong size, GuestPageProtection needed)
    {
        var end = address + size;
        for (var cursor = address; cursor < end;)
        {
            if ((_pages.Permissions.Lookup(cursor, out var validEnd) & needed) == 0 || validEnd <= cursor) return false;
            cursor = validEnd;
        }

        return true;
    }

    private bool TryRetryReleasedWrite(ulong address, ulong size)
    {
        var version = _pages.GetWriteRestorationVersion(address);
        var page = address & ~(TrackerLayout.PageBytes - 1);
        if (version == 0 || (_lastWriteRetryPage == page && _lastWriteRetryVersion == version) ||
            AddressSpace is not IGuestBackedSpace backing ||
            !backing.AllowsMappedAccess(address, GuestPageProtection.Write) ||
            !Covers(address, size) || !GuestPermits(FaultKind.Write, address) ||
            _pages.GetWriteRestorationVersion(address) != version)
        {
            return false;
        }

        // An immediate repeat needs a new restoration, not another blind retry.
        _lastWriteRetryPage = page;
        _lastWriteRetryVersion = version;
        return true;
    }

    // Both hooks execute outside admission/tracker/image locks. The reserved hook is for
    // deterministic tests only: it must never request work from the GPU queue.
    internal Action<int>? BeforeManagedWriteReservationForTest;
    internal Action? ManagedWriteReservedForTest;

    internal readonly ref struct ManagedWriteLease(GuestGpuMemory memory, ulong address, ulong size,
        GuestWriteReservations.CpuAttempt? attempt, bool emulatorWrite)
    {
        public void Dispose()
        {
            if (memory is null || attempt?.Released == true) return;
            try
            {
                // Include partial or failed copies: any page may have received new bytes.
                memory.MarkManagedWriteParts(address, size, landed: true, emulatorWrite);
            }
            finally
            {
                attempt?.Dispose();
            }
        }

        public void LandChangedRuns(List<(ulong Address, ulong Size)> changed)
        {
            if (memory is null || attempt?.Released == true) return;
            try
            {
                memory.NoteEmulatorWriteRuns(address, size, changed);
            }
            finally
            {
                attempt?.Dispose();
            }
        }
    }

    private void NoteEmulatorWriteRuns(ulong address, ulong size, List<(ulong Address, ulong Size)> changed)
    {
        if (!CoversWrites(address, size))
        {
            return;
        }

        Interlocked.MemoryBarrier();
        if (Buffers is { } buffers)
        {
            foreach (var (runAddress, runSize) in changed) _ = buffers.NoteEmulatorWrite(runAddress, runSize);
        }

        MarkContentsWritten(address, size);
    }

    private void MarkContentsWritten(ulong address, ulong size)
    {
        _ = Images?.MarkCpuWrite(address, size);
        _ = _contentWatches.NoteWrite(address, size);
    }

    [ThreadStatic] private static List<(ulong Address, ulong Size)>? t_changedRuns;

    // Compare clipped pages, treating GPU-owned bytes as unknown. Only changed
    // runs need a new buffer upload. The image store still receives the entire write.
    private unsafe void WriteChangedPages(ulong destination, byte* from, byte value, byte* to, ulong size,
        List<(ulong Address, ulong Size)> runs)
    {
        var buffers = Buffers;
        var gpuData = buffers?.MayHoldGpuData(destination, size) == true;
        ulong runStart = 0, runEnd = 0;
        for (ulong offset = 0; offset < size;)
        {
            var address = destination + offset;
            var length = Math.Min(size - offset, TrackerLayout.PageBytes - (address & (TrackerLayout.PageBytes - 1)));
            var target = new Span<byte>(to + offset, (int)length);
            var unchanged = from != null
                ? new ReadOnlySpan<byte>(from + offset, (int)length).SequenceEqual(target)
                : target.IndexOfAnyExcept(value) < 0;
            if (unchanged && !(gpuData && buffers!.MayHoldGpuData(address, length)))
            {
                if (runEnd != 0) runs.Add((runStart, runEnd - runStart));
                runEnd = 0;
            }
            else
            {
                if (from != null) new ReadOnlySpan<byte>(from + offset, (int)length).CopyTo(target);
                else target.Fill(value);
                if (runEnd == 0) runStart = address;
                runEnd = address + length;
            }

            offset += length;
        }

        if (runEnd != 0) runs.Add((runStart, runEnd - runStart));
    }

    // emulatorWrite: the write goes through one backing view, so the stores take PrepareEmulatorWrite before it and
    // NoteEmulatorWrite after it; otherwise MarkCpuWrite before and MarkCpuWriteLanded after.
    internal ManagedWriteLease BeginManagedWrite(ulong address, ulong size, bool emulatorWrite = false)
    {
        var valid = address != 0 && size != 0 && new GuestSpan(address, size).IsValid;
        for (var retry = 0; ; retry++)
        {
            GuestWriteReservations.CpuAttempt? attempt = valid ? _pages.ManagedWrites.BeginCpuAttempt(address, size) : null;
            try
            {
                // Recovery can relay to the GPU; no reservation is held yet.
                GuestImageWriteTracker.NotifyManagedWrite(address, size);
                MarkManagedWriteParts(address, size, landed: false, emulatorWrite);
                BeforeManagedWriteReservationForTest?.Invoke(retry);
                if (attempt is { } activeAttempt && !activeAttempt.TryReserve())
                {
                    activeAttempt.Dispose();
                    continue;
                }
                if (attempt is not null) ManagedWriteReservedForTest?.Invoke();
                return new ManagedWriteLease(this, address, size, attempt, emulatorWrite);
            }
            catch
            {
                attempt?.Dispose();
                throw;
            }
        }
    }

    private void MarkManagedWriteParts(ulong address, ulong size, bool landed, bool emulatorWrite)
    {
        if (size == 0 || !new GuestSpan(address, size).IsValid) return;
        var snapshot = ReadSpans();
        var lazy = Volatile.Read(ref _lazySnapshot);
        if ((snapshot is null ? _spans.PublishedContains(address, size) : snapshot.Contains(address, size)) || lazy.Contains(address, size))
        {
            MarkManagedWritePart(address, size, landed, emulatorWrite);
            return;
        }

        MarkPartialManagedWrite(snapshot, lazy, address, size, landed, emulatorWrite);
    }

    private void MarkManagedWritePart(ulong address, ulong size, bool landed, bool emulatorWrite)
    {
        if (!landed) Buffers?.NoteReplaced(address, size);
        if (emulatorWrite)
        {
            if (landed) NoteEmulatorWrite(address, size);
            else PrepareEmulatorWrite(address, size);
        }
        else if (landed)
        {
            MarkCpuWriteLanded(address, size);
        }
        else
        {
            _ = MarkCpuWrite(address, size, storeFollows: true);
        }
    }

    // Keep the callback closure off the common full-span path. Every intersection with a registered span or a lazily backed
    // range matters; a part both cover is marked twice, which repeats the same conservative mark.
    private void MarkPartialManagedWrite(SpanSnapshot? snapshot, SpanSnapshot lazy, ulong address, ulong size, bool landed,
        bool emulatorWrite)
    {
        if (snapshot is null)
        {
            foreach (var part in _spans.GetPublishedOverlappingRanges(address, size))
                MarkManagedWritePart(part.Address, part.Size, landed, emulatorWrite);
            snapshot = SpanSnapshot.Empty;
        }

        // HostCallTrims.MarkClosureFree: the same overlap walk, its state passed in by value instead of a closure allocated
        // for each call.
        if (HostCallTrims.MarkClosureFree)
        {
            var state = (Memory: this, Landed: landed, Emulator: emulatorWrite);
            snapshot.ForEachOverlap(address, size, state,
                static (part, partAddress, partSize) => part.Memory.MarkManagedWritePart(partAddress, partSize, part.Landed, part.Emulator));
            lazy.ForEachOverlap(address, size, state,
                static (part, partAddress, partSize) => part.Memory.MarkManagedWritePart(partAddress, partSize, part.Landed, part.Emulator));
            return;
        }

        MarkPartialManagedWriteWithClosure(snapshot, lazy, address, size, landed, emulatorWrite);
    }

    // A separate method: a lambda capturing a parameter allocates its closure on entry to the method that holds it.
    private void MarkPartialManagedWriteWithClosure(SpanSnapshot snapshot, SpanSnapshot lazy, ulong address, ulong size,
        bool landed, bool emulatorWrite)
    {
        void Visit(ulong partAddress, ulong partSize) => MarkManagedWritePart(partAddress, partSize, landed, emulatorWrite);
        snapshot.ForEachOverlap(address, size, Visit);
        lazy.ForEachOverlap(address, size, Visit);
    }


    public bool MarkCpuWrite(ulong address, ulong size) => MarkCpuWrite(address, size, storeFollows: false);

    private bool MarkCpuWrite(ulong address, ulong size, bool storeFollows)
    {
        if (!CoversWrites(address, size))
        {
            return false;
        }

        if (!Covers(address, size))
        {
            Interlocked.Increment(ref _lazyCoveredWrites);
        }

        _ = storeFollows ? Buffers?.MarkCpuStore(address, size) : Buffers?.MarkCpuWrite(address, size);
        MarkContentsWritten(address, size);
        return true;
    }

    // A managed write lands through a backing view that no page watch covers, so an upload on the
    // GPU thread between MarkCpuWrite and the write copies the old bytes and leaves the pages clean
    // without a fault. Both stores mark those pages again.
    public void MarkCpuWriteLanded(ulong address, ulong size)
    {
        if (!CoversWrites(address, size))
        {
            return;
        }

        // The new bytes must be visible before the store reads its page state.
        Interlocked.MemoryBarrier();
        Buffers?.MarkCpuWriteLanded(address, size);
        MarkContentsWritten(address, size);
    }

    // Stores of the guest that raised no fault because their view was being mapped again (SharedBackingViews): their pages are marked
    // now, and where the GPU copy of a page is the newer one, it takes the bytes, too.
    public void NoteUnseenStores(List<(ulong Address, byte[] Bytes)> stores)
    {
        if (Volatile.Read(ref _attachment)?.Gpu is { IsGpuQueueThread: false } gpu)
        {
            _ = gpu.TryPost(() => NoteUnseenStores(stores));
            return;
        }

        foreach (var (address, bytes) in stores)
        {
            MarkManagedWriteParts(address, (ulong)bytes.Length, landed: true, emulatorWrite: false);
            Buffers?.StoreOverGpuData(address, bytes);
        }
    }

    public void PrepareEmulatorWrite(ulong address, ulong size)
    {
        if (!CoversWrites(address, size))
        {
            return;
        }

        if (Buffers is { } buffers)
        {
            if (buffers.MayHoldGpuData(address, size)) _ = buffers.MarkCpuStore(address, size);
            else buffers.PrepareCpuStore(address, size);
        }

        MarkContentsWritten(address, size);
    }

    public void NoteEmulatorWrite(ulong address, ulong size)
    {
        if (!CoversWrites(address, size))
        {
            return;
        }

        if (!Covers(address, size))
        {
            Interlocked.Increment(ref _lazyCoveredWrites);
        }

        Interlocked.MemoryBarrier();
        _ = Buffers?.NoteEmulatorWrite(address, size);
        MarkContentsWritten(address, size);
    }

    public GuestContentWatch? WatchContents(ulong address, ulong size)
    {
        if (size == 0 || !new GuestSpan(address, size).IsValid || !Covers(address, size)) return null;
        var watch = _contentWatches.Add(address, size);
        if (watch is null || (Covers(watch.Begin, watch.End - watch.Begin) && !_pages.Stacks.Overlaps(watch.Begin, watch.End))) return watch;
        _ = _contentWatches.NoteWrite(watch.Begin, watch.End - watch.Begin);
        return null;
    }

    public bool Covers(ulong address, ulong size)
    {
        if (!new GuestSpan(address, size).IsValid)
        {
            return false;
        }

        return ReadSpans() is { } snapshot ? snapshot.Contains(address, size) : _spans.PublishedContains(address, size);
    }

    // The registered span that holds the address.
    public bool TryGetSpan(ulong address, out ulong start, out ulong end)
    {
        return ReadSpans() is { } snapshot ? snapshot.TryGetContaining(address, out start, out end)
            : _spans.PublishedTryGetContaining(address, out start, out end);
    }

    // Lazily backed guest ranges (the PRT aperture) hold GPU cache entries without a registered span.
    private bool CoversWrites(ulong address, ulong size) =>
        Covers(address, size) || (new GuestSpan(address, size).IsValid && Volatile.Read(ref _lazySnapshot).Contains(address, size));

    public static long LazyCoveredWrites => Interlocked.Read(ref _lazyCoveredWrites);

    public bool OverlapsLazyRange(ulong address, ulong size) =>
        new GuestSpan(address, size).IsValid && Volatile.Read(ref _lazySnapshot).Overlaps(address, size);

    public void RegisterLazyRange(ulong address, ulong size)
    {
        if (GuestGpuMemoryHook.Traces(address, size))
            GuestGpuMemoryHook.Trace(address, size, "lazy-range");
        _spansLock.EnterWriteLock();
        try
        {
            _lazySpans.Add(address, size);
            NoteMappedGroups(address, size);
            Volatile.Write(ref _lazySnapshot, _lazySpans.Snapshot());
        }
        finally
        {
            _spansLock.ExitWriteLock();
        }

        _pages.Permissions.Set(address, size, GuestPageProtection.Read | GuestPageProtection.Write);
    }

    public void UnregisterLazyRange(ulong address, ulong size)
    {
        _spansLock.EnterWriteLock();
        try
        {
            _lazySpans.Remove(address, size);
            Volatile.Write(ref _lazySnapshot, _lazySpans.Snapshot());
        }
        finally
        {
            _spansLock.ExitWriteLock();
        }
    }

    public void ForEachSpan(Action<ulong, ulong> visit)
    {
        _spansLock.EnterReadLock();
        try
        {
            _spans.ForEach(visit);
        }
        finally
        {
            _spansLock.ExitReadLock();
        }
    }

    // Whether any GPU-registered span intersects the range. Memory outside every span holds no GPU
    // cache entries and no tracked pages, so mapping changes there need nothing from the GPU worker.
    public bool OverlapsRegistered(ulong address, ulong size)
    {
        if (!new GuestSpan(address, size).IsValid)
        {
            return false;
        }

        return ReadSpans() is { } snapshot ? snapshot.Overlaps(address, size) : _spans.PublishedOverlaps(address, size);
    }

    private List<GuestSpan> RegisteredParts(ulong address, ulong size)
    {
        if (size == 0 || !new GuestSpan(address, size).IsValid)
        {
            return [];
        }

        _spansLock.EnterReadLock();
        try
        {
            return _spans.GetOverlappingRanges(address, size);
        }
        finally
        {
            _spansLock.ExitReadLock();
        }
    }

    // The host mapping takes the guest protection here; the views themselves are mapped read-write.
    public void Register(ulong address, ulong size, GuestPageProtection protection)
    {
        using var registerScope = GuestMemoryProfile.Measure(GuestMemoryProfile.Operation.MappingRegister);
        if (GuestGpuMemoryHook.Traces(address, size))
            GuestGpuMemoryHook.Trace(address, size, $"map guest={protection}");
        using (GuestMemoryProfile.Measure(GuestMemoryProfile.Operation.MappingRegisterSpan))
        {
            _spansLock.EnterWriteLock();
            try
            {
                _spans.Add(address, size);
                NoteMappedGroups(address, size);
                PublishSpans();
                Interlocked.Increment(ref _spanVersion);
            }
            finally
            {
                _spansLock.ExitWriteLock();
            }
        }
        using (GuestMemoryProfile.Measure(GuestMemoryProfile.Operation.MappingRegisterClearRestorations))
            _pages.ClearWriteRestorations(address, size);
        using (GuestMemoryProfile.Measure(GuestMemoryProfile.Operation.MappingRegisterPermissions))
            _pages.Permissions.Set(address, size, protection);
        using (GuestMemoryProfile.Measure(GuestMemoryProfile.Operation.MappingRegisterReapply))
            _pages.Reapply(address, size);
        InvalidateMappedContent(address, size);
    }

    private static long _mappedContentInvalidations;
    private static long _mappedContentOwned;

    public static long MappedContentInvalidations => Interlocked.Read(ref _mappedContentInvalidations);

    public static long MappedContentOwned => Interlocked.Read(ref _mappedContentOwned);

    private void InvalidateMappedContent(ulong address, ulong size)
    {
        var attachment = Volatile.Read(ref _attachment);
        if (attachment?.Gpu is { } gpu && !gpu.IsGpuQueueThread)
        {
            _ = gpu.TryPost(() => MarkMappedContent(address, size));
            return;
        }

        MarkMappedContent(address, size);
    }

    private void MarkMappedContent(ulong address, ulong size)
    {
        Interlocked.Increment(ref _mappedContentInvalidations);
        Images?.NoteMapped(address, size);
        var buffers = Buffers?.MarkCpuWrite(address, size) ?? false;
        var images = Images?.MarkCpuWrite(address, size) ?? false;
        _ = _contentWatches.NoteWrite(address, size);
        if (buffers || images)
        {
            Interlocked.Increment(ref _mappedContentOwned);
        }

        if (GuestGpuMemoryHook.Traces(address, size))
            GuestGpuMemoryHook.Trace(address, size, $"map-content buffers={buffers} images={images}");
    }

    // A range the GPU memory manager (AMM) mapped is GPU memory. Shaders reach it through device addresses they read on the
    // GPU, such as ray-tracing nodes and streamed data, before any binding names it, and a page without a buffer owner reads
    // zeros and drops stores until a fault brings it in. The range gets its owners now, posted behind the mapping's own
    // invalidation so it lands before the work the guest submits next.
    public void EnsureGpuCoverage(ulong address, ulong size)
    {
        if (address == 0 || size == 0 || !new GuestSpan(address, size).IsValid)
        {
            return;
        }

        _spansLock.EnterReadLock();
        try
        {
            if (!_spans.Contains(address, size)) return;
        }
        finally
        {
            _spansLock.ExitReadLock();
        }

        lock (_pendingCoverage)
            _pendingCoverage.Add(new GuestSpan(address, size));
        var attachment = Volatile.Read(ref _attachment);
        if (attachment?.Gpu is not { } gpu || attachment.Scheduler is not { Active: true })
        {
            // Mapped before the GPU queue records (boot): covered when it starts recording (AttachGpuQueue).
            return;
        }

        if (!gpu.IsGpuQueueThread)
        {
            // A relay that rejects the work (it is detaching) leaves the ranges waiting for the next queue.
            _ = gpu.TryPost(CoverPendingRanges);
            return;
        }

        if (!_changingMappings) CoverPendingRanges();
    }

    private readonly List<GuestSpan> _pendingCoverage = new();

    // A mapping change covers what it maps at its end: making buffers records GPU work, which each later unmap of the change
    // would have to finish.
    private bool _changingMappings;

    // While a mapping change runs that takes only pages the GPU need not finish with: its unmaps wait for nothing either.
    private bool _takesSettledPages;

    // On the GPU queue once it records, as buffers need: the ranges waiting for coverage get their owners. Ranges an unmap
    // removed since are skipped by the coverage itself (it covers mapped spans only).
    private void CoverPendingRanges()
    {
        GuestSpan[] pending;
        lock (_pendingCoverage)
        {
            if (_pendingCoverage.Count == 0) return;
            pending = [.. _pendingCoverage];
            _pendingCoverage.Clear();
        }

        foreach (var span in pending)
            Buffers?.EnsureDeviceAddressCoverage(span.Address, span.Size);
    }

    // A guest mprotect on a covered range: the ledger changes, then every page gets its derived protection.
    public bool NoteProtected(ulong address, ulong size, GuestPageProtection protection)
    {
        if (GuestGpuMemoryHook.Traces(address, size))
            GuestGpuMemoryHook.Trace(address, size, $"protect-request guest={protection}");
        if (!Covers(address, size))
        {
            return false;
        }

        _pages.Permissions.Set(address, size, protection);
        _pages.Reapply(address, size);
        return true;
    }

    // A thread runs on the range as its stack: its pages keep the guest's own access (CpuStackRanges).
    public void NoteStack(ulong owner, ulong address, ulong size)
    {
        var start = address & ~(TrackerLayout.PageBytes - 1);
        var end = (address + size + TrackerLayout.PageBytes - 1) & ~(TrackerLayout.PageBytes - 1);
        if (!_pages.Stacks.Set(owner, start, end, out var previous))
        {
            return;
        }

        if (previous is { } released)
        {
            ReleaseStack(released);
        }

        _ = _contentWatches.NoteWrite(start, end - start);
        ReapplyAccess(start, end - start);
    }

    public void NoteStackReleased(ulong owner)
    {
        if (_pages.Stacks.Remove(owner, out var range))
        {
            ReleaseStack(range);
        }
    }

    // No watch saw the CPU writes to a stack, so its range is marked written once it stops being one.
    private void ReleaseStack((ulong Start, ulong End) range)
    {
        _ = MarkCpuWrite(range.Start, range.End - range.Start);
        ReapplyAccess(range.Start, range.End - range.Start);
    }

    // Every page of the range's registered spans gets its derived protection again.
    private void ReapplyAccess(ulong address, ulong size)
    {
        var end = address + size;
        for (var cursor = address; cursor < end;)
        {
            if (TryGetSpan(cursor, out _, out var spanEnd))
            {
                var partEnd = Math.Min(spanEnd, end);
                _pages.Reapply(cursor, partEnd - cursor);
                cursor = partEnd;
            }
            else
            {
                cursor = (cursor & ~(TrackerLayout.PageBytes - 1)) + TrackerLayout.PageBytes;
            }
        }
    }

    // Whether GPU work has still to write into the guest memory of the range.
    public bool AwaitsGuestWrites(ulong address, ulong size) =>
        Buffers?.AwaitsGuestWrites(address, size) == true || Images?.AwaitsGuestWrites(address, size) == true;

    public bool HasSettledContents(ulong address, ulong size) =>
        address != 0 && size != 0 && new GuestSpan(address, size).IsValid && !AwaitsGuestWrites(address, size) &&
        Buffers?.MayTakeShaderStores(address, size) != true;

    public bool IsRangeUncached(ulong address, ulong size) =>
        address != 0 && size != 0 && new GuestSpan(address, size).IsValid && Buffers?.IsRangeUncached(address, size) == true &&
        Images?.IsRangeUncached(address, size) == true;

    public void Unregister(ulong address, ulong size)
    {
        GuestGpuMemoryHook.Trace(address, size, "unmap-request");
        for (;;)
        {
            var attachment = Volatile.Read(ref _attachment);
            if (attachment?.Scheduler?.InsideTickCallback == true)
            {
                PageGuard.OnFatal($"Cannot unmap memory from a GPU completion callback: addr=0x{address:X16} size=0x{size:X16}");
                return;
            }

            if (attachment?.Gpu is { } gpu && !gpu.IsGpuQueueThread)
            {
                if (gpu.TryRunAfterPendingWork(() => Unmap(attachment.Scheduler)))
                {
                    return;
                }

                // The relay is closed. The worker completes its GPU work and detaches first.
                WaitForDetach(attachment);
                continue;
            }

            Unmap(attachment?.Scheduler);
            return;
        }

        void Unmap(IGpuTickScheduler? scheduler)
        {
            if (scheduler is { Active: true } && !_takesSettledPages &&
                !(scheduler.HasOnlyPresentationCompletions && IsRangeUncached(address, size)))
            {
                using var drainScope = GuestMemoryProfile.Measure(GuestMemoryProfile.Operation.UnregisterDrain);
                scheduler.FinishMemoryAccess();
            }

            using (GuestMemoryProfile.Measure(GuestMemoryProfile.Operation.UnregisterBuffers))
            {
                _ = Buffers?.MarkCpuWrite(address, size);
                Buffers?.NoteUnmapped(address, size);
            }
            using (GuestMemoryProfile.Measure(GuestMemoryProfile.Operation.UnregisterImages))
            {
                if (Images is { } images)
                {
                    // Only the mapped parts lose backing: releasing a bare reservation unmaps nothing.
                    foreach (var mapped in RegisteredParts(address, size))
                    {
                        images.NoteBackingUnmapped(mapped.Address, mapped.Size);
                    }

                    images.Unregister(address, size);
                }
            }
            using (GuestMemoryProfile.Measure(GuestMemoryProfile.Operation.UnregisterSpans))
            {
                _spansLock.EnterWriteLock();
                try
                {
                    _spans.Remove(address, size);
                    PublishSpans();
                    Interlocked.Increment(ref _spanVersion);
                    Interlocked.Increment(ref _unmapVersion);
                }
                finally
                {
                    _spansLock.ExitWriteLock();
                }
            }

            _ = _contentWatches.NoteWrite(address, size);
            using (GuestMemoryProfile.Measure(GuestMemoryProfile.Operation.UnregisterPermissions))
                _pages.Permissions.Clear(address, size);
            GuestGpuMemoryHook.Trace(address, size, "unmap-complete");
        }
    }

    // Enter the GPU worker before the caller takes locks used by GPU memory reads.
    public void RunMappingChange(Action change) => RunMappingChange(change, null);

    // Whether RunMappingChange holds this thread until the GPU queue gets to the change.
    public bool ChangesWaitForGpuQueue => Volatile.Read(ref _attachment)?.Gpu is { IsGpuQueueThread: false };

    // takesSettledPages, asked on the GPU queue: whether the change takes no page that GPU work has to finish with first.
    public void RunMappingChange(Action change, Func<GuestGpuMemory, IGpuTickScheduler, bool>? takesSettledPages)
    {
        using var requestScope = GuestMemoryProfile.Measure(GuestMemoryProfile.Operation.MappingRequest);
        for (;;)
        {
            var attachment = Volatile.Read(ref _attachment);
            if (attachment?.Scheduler?.InsideTickCallback == true)
            {
                PageGuard.OnFatal("Cannot change memory mappings from a GPU completion callback.");
                return;
            }

            if (attachment?.Gpu is { } gpu && !gpu.IsGpuQueueThread)
            {
                var dispatchStarted = GuestMemoryProfile.GetTimestamp();
                long callbackStarted = 0;
                long callbackFinished = 0;
                var accepted = gpu.TryRunAfterPendingWork(() =>
                {
                    callbackStarted = GuestMemoryProfile.GetTimestamp();
                    ApplyChange(attachment.Scheduler);
                    callbackFinished = GuestMemoryProfile.GetTimestamp();
                });
                var callerResumed = GuestMemoryProfile.GetTimestamp();
                if (accepted)
                {
                    GuestMemoryProfile.RecordInterval(GuestMemoryProfile.Operation.MappingRelayDispatch,
                        dispatchStarted, callbackStarted);
                    GuestMemoryProfile.RecordInterval(GuestMemoryProfile.Operation.MappingRelayCallback,
                        callbackStarted, callbackFinished);
                    GuestMemoryProfile.RecordInterval(GuestMemoryProfile.Operation.MappingRelayCompletion,
                        callbackFinished, callerResumed);
                    return;
                }
                GuestMemoryProfile.RecordInterval(GuestMemoryProfile.Operation.MappingRelayRejected,
                    dispatchStarted, callerResumed);
                using (GuestMemoryProfile.Measure(GuestMemoryProfile.Operation.MappingDetachWait))
                    WaitForDetach(attachment);
                continue;
            }

            ApplyChange(attachment?.Scheduler);
            return;
        }

        void ApplyChange(IGpuTickScheduler? scheduler)
        {
            // Finish callbacks before the mapping transaction takes its locks.
            _takesSettledPages = scheduler is { Active: true } && takesSettledPages?.Invoke(this, scheduler) == true;
            if (scheduler is { Active: true } && !_takesSettledPages)
            {
                using var drainScope = GuestMemoryProfile.Measure(GuestMemoryProfile.Operation.MappingDrain);
                scheduler.FinishMemoryAccess();
            }
            using (GuestMemoryProfile.Measure(GuestMemoryProfile.Operation.MappingApply))
            {
                var spans = SpanVersion;
                var unmaps = UnmapVersion;
                _changingMappings = true;
                try { change(); }
                finally
                {
                    _changingMappings = _takesSettledPages = false;
                    PublishSpanArrays();
                }

                // An unmap publishes its spans before the host views go. A reader that took the version in between saw the old
                // views; a second version tells it that the change has finished since.
                if (SpanVersion != spans)
                {
                    Interlocked.Increment(ref _spanVersion);
                }

                if (UnmapVersion != unmaps)
                {
                    Interlocked.Increment(ref _unmapVersion);
                }
            }

            if (scheduler is { Active: true }) CoverPendingRanges();
        }
    }

    // Publish both references together so an unmap cannot use a mismatched pair. GPU memory mapped while no queue could
    // make buffers gets its owners as the queue starts recording, before the first work; a queue that records already
    // gives them their owners before it is attached.
    public void AttachGpuQueue(IGpuQueueRelay? gpu, IGpuTickScheduler? scheduler)
    {
        if (scheduler is not null)
        {
            scheduler.RecordingStarted -= CoverPendingRanges;
            scheduler.RecordingStarted += CoverPendingRanges;
        }

        // A queue that records covers the waiting ranges on its own thread first, and is published only while none waits:
        // a range a mapping queued meanwhile, which saw no attachment, is covered before the queue can be used. A relay that
        // rejects the work (it is detaching) is not published, and the ranges wait for the next queue.
        GpuAttachment? previous;
        while (true)
        {
            if (!CoverOnRecordingQueue(gpu, scheduler))
            {
                if (scheduler is not null && !ReferenceEquals(Volatile.Read(ref _attachment)?.Scheduler, scheduler))
                    scheduler.RecordingStarted -= CoverPendingRanges;
                return;
            }

            lock (_pendingCoverage)
            {
                if (_pendingCoverage.Count != 0 && gpu is not null && scheduler is { Active: true })
                    continue;
                lock (_attachGate)
                {
                    previous = _attachment;
                    Volatile.Write(ref _attachment, gpu == null && scheduler == null ? null : new GpuAttachment(gpu, scheduler));
                    Monitor.PulseAll(_attachGate);
                }
            }

            break;
        }

        if (previous?.Scheduler is { } detached && !ReferenceEquals(detached, scheduler))
            detached.RecordingStarted -= CoverPendingRanges;
    }

    // On the queue's own thread, finished before it returns; false when the relay rejects the work.
    private bool CoverOnRecordingQueue(IGpuQueueRelay? gpu, IGpuTickScheduler? scheduler)
    {
        if (gpu is null || scheduler is not { Active: true })
            return true;
        lock (_pendingCoverage)
        {
            if (_pendingCoverage.Count == 0)
                return true;
        }

        if (!gpu.IsGpuQueueThread)
            return gpu.TryRunOnGpuQueue(CoverPendingRanges);
        CoverPendingRanges();
        return true;
    }

    private bool GuestPermits(FaultKind kind, ulong address)
    {
        var needed = RequiredAccess(kind);
        return (_pages.Permissions.Lookup(address) & needed) != 0;
    }

    private static GuestPageProtection RequiredAccess(FaultKind kind) => kind switch
    {
        FaultKind.Write => GuestPageProtection.Write,
        FaultKind.Execute => GuestPageProtection.Execute,
        _ => GuestPageProtection.Read,
    };

    private void WaitForDetach(GpuAttachment attachment)
    {
        lock (_attachGate)
        {
            while (ReferenceEquals(Volatile.Read(ref _attachment), attachment))
            {
                Monitor.Wait(_attachGate);
            }
        }
    }

    public void Dispose()
    {
        _contentWatches.Dispose();
        _pages.Dispose();
        _spansLock.Dispose();
        _disposed = true;
    }
}
