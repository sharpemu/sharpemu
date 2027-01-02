// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.GpuMemory;
using SharpEmu.HLE.Host;

namespace SharpEmu.HLE.GuestMemory;

public enum RangeKind
{
    Backed,
    Private,
}

public readonly record struct OwnedRange(ulong Address, ulong Size, RangeKind Kind);

public sealed class GuestSpaceOwner : IDisposable
{
    internal static Action<string> OnFatal = message => Environment.FailFast(message);

    public const ulong GuestPage = 0x4000;
    private const ulong LowFixedAddressStart = 0x1_0000_0000;
    private const ulong LowFixedAddressEnd = 0x7_0000_0000;
    private const ulong UserAddressStart = 0x10_0000_0000;
    private const ulong UserAddressEnd = 0xFC_0000_0000;
    private const ulong MinimumPreReservedRange = 0x0100_0000;

    private readonly IHostViewMemory _host;
    private readonly SharedBackingViews _views;
    private readonly object _mappingLock = new();
    private long _mappingVersion;
    private sealed class ProtectionStripe
    {
        public long Version;
        public ulong Begin, End;
    }
    private readonly ProtectionStripe[] _protectionLocks = CreateProtectionLocks();
    private readonly SortedList<ulong, ulong> _free = new();
    private readonly OwnedRangeTree _mapped = new();
    private readonly SortedList<ulong, ulong> _owned = new();
    private readonly bool _preReserveGuestAddressSpace;
    private bool _disposed;
    private readonly HostAddressRange? _startupReservation;
    private bool _holdLowFixedAddresses;
    private HostAddressRange? _driverAperture;

    public GuestSpaceOwner(IHostViewMemory host, ulong backingSize, bool preReserveGuestAddressSpace = false,
        HostAddressRange? startupReservation = null) : this(host, backingSize, preReserveGuestAddressSpace, startupReservation, false) { }

    public GuestSpaceOwner(IHostViewMemory host, ulong backingSize, bool preReserveGuestAddressSpace,
        HostAddressRange? startupReservation, bool demandCommitted)
    {
        _host = host;
        Granularity = host.Granularity;
        if (startupReservation is { } reservation &&
            (!IsValidRange(reservation.Address, reservation.Size) ||
             reservation.Address % Granularity != 0 || reservation.Size % Granularity != 0))
            throw new ArgumentOutOfRangeException(nameof(startupReservation));
        _startupReservation = startupReservation;
        _preReserveGuestAddressSpace = preReserveGuestAddressSpace;
        PreReserveGuestAddressSpace();
        _views = new SharedBackingViews(host, backingSize, demandCommitted);
        if (!_views.IsAvailable)
        {
            var megabytes = backingSize / (1024 * 1024);
            OnFatal(OperatingSystem.IsWindows()
                ? $"Could not allocate {megabytes} MB for guest direct memory. Windows requires this amount of available system commit. Close other applications or increase the paging file size."
                : $"Could not allocate {megabytes} MB for guest direct memory.");
        }
    }

    public ulong Granularity { get; }

    public ulong AliasBase => _views.AliasBase;

    public void StartAliasTrim() => _views.StartAliasTrim();

    public ulong BackingSize => _views.Size;

    public bool TryClearBacking(ulong offset, ulong size) => _views.Clear(offset, size);

    public bool TryWriteBacking(ulong address, ReadOnlySpan<byte> data) => _views.TryWriteBacking(address, data);

    public bool TryReadBacking(ulong address, Span<byte> data) => _views.TryReadBacking(address, data);

    // Reads through a view that covers the whole range without any lock; false otherwise.
    public bool TryReadSingleView(ulong address, Span<byte> data) => _views.TryReadSingleView(address, data);

    public bool TryWriteSingleView(ulong address, ReadOnlySpan<byte> data) => _views.TryWriteSingleView(address, data);

    public bool TryCopySingleView(ulong destination, ulong source, ulong size) => _views.TryCopySingleView(destination, source, size);

    public object AliasSnapshot => _views.AliasSnapshot;

    public bool TryEnterAliasAccess() => _views.TryEnterAliasAccess();

    public void ExitAliasAccess() => _views.ExitAliasAccess();

    public bool TryEnterAliasAccess(out int lease) => _views.TryEnterAliasAccess(out lease);

    public void ExitAliasAccess(int lease) => _views.ExitAliasAccess(lease);

    public bool TryResolveAlias(ulong address, ulong size, out ulong alias) => _views.TryResolveAlias(address, size, out alias);

    public bool TryCopyBacking(ulong destination, ulong source, ulong size) => _views.TryCopyBacking(destination, source, size);

    public List<(ulong Address, byte[] Bytes)>? TakeUnseenStores() => _views.TakeUnseenStores();

    public bool IsBacked(ulong address, ulong size) => _views.Contains(address, size);

    public bool IsBackedWithoutLock(ulong address, ulong size) => _views.ContainsWithoutLock(address, size);

    public ulong BackedBytes(ulong address, ulong size) => _views.CoveredBytes(address, size);

    public bool OverlapsBacked(ulong address, ulong size) => _views.Overlaps(address, size);

    public bool OverlapsBackedWithoutLock(ulong address, ulong size) => _views.OverlapsWithoutLock(address, size);

    public bool IsWholeViews(ulong address, ulong size) => _views.IsWholeViews(address, size);

    public bool IsRestoredView(ulong address) => _views.IsRestoredView(address);

    public bool TryReserveAddressRange(ulong address, ulong size)
    {
        if (!IsValidRange(address, size) || address % Granularity != 0 || size % Granularity != 0)
        {
            return false;
        }

        using (EnterMappingLock())
        {
            if (_disposed || OverlapsOwnedLocked(address, size) || _host.ReserveHole(address, size) != address)
            {
                return false;
            }

            AddFreeRange(address, size);
            _owned.Add(address, size);
            return true;
        }
    }

    public bool TryReserveFreeRange(ulong address, ulong size)
    {
        using var reservationScope = GuestMemoryProfile.Measure(GuestMemoryProfile.Operation.Reservation);
        if (!IsValidAlignedRange(address, size))
            return false;
        var end = address + size;
        var reservationEnd = AlignUp(end, Granularity);
        if (reservationEnd == 0)
            return false;

        using (EnterMappingLock())
        {
            List<(ulong Address, ulong Size)> additions;
            using (GuestMemoryProfile.Measure(GuestMemoryProfile.Operation.ReservationSearch))
            {
                if (_disposed)
                    return false;
                if (FindFreeRangeIndex(address, size) >= 0)
                    return true;
                var mappedRange = FindMappedRangeAtOrBelow(end - 1);
                if (mappedRange.Size != 0 && mappedRange.Address + mappedRange.Size > address)
                {
                    ReservationDiagnostics.Record("owned-overlap", address, size, Granularity,
                        mappedRange.Address, mappedRange.Size);
                    return false;
                }

                // Keep owned placeholders. Reserve only the gaps between them.
                additions = new List<(ulong Address, ulong Size)>();
                var current = address - address % Granularity;
                var ownedIndex = Math.Max(0, RangeSearch.FindLastIndexAtOrBelow(_owned, current));
                for (; ownedIndex < _owned.Count; ownedIndex++)
                {
                    var rangeAddress = _owned.Keys[ownedIndex];
                    var rangeEnd = rangeAddress + _owned.Values[ownedIndex];
                    if (rangeEnd <= current)
                        continue;
                    if (rangeAddress >= reservationEnd)
                        break;
                    if (current < rangeAddress)
                        additions.Add((current, rangeAddress - current));
                    current = Math.Max(current, Math.Min(reservationEnd, rangeEnd));
                }
                if (current < reservationEnd)
                    additions.Add((current, reservationEnd - current));
            }

            using (GuestMemoryProfile.Measure(GuestMemoryProfile.Operation.ReservationHost))
            {
                for (var index = 0; index < additions.Count; index++)
                {
                    var range = additions[index];
                    if (_host.ReserveHole(range.Address, range.Size) == range.Address)
                        continue;
                    // No new range has joined an existing placeholder yet.
                    for (var previous = index - 1; previous >= 0; previous--)
                    {
                        var rollback = additions[previous];
                        if (!_host.FreeHole(rollback.Address, rollback.Size))
                            OnFatal($"Cannot release the new reservation at 0x{rollback.Address:X16}.");
                    }
                    return false;
                }
            }

            using (GuestMemoryProfile.Measure(GuestMemoryProfile.Operation.ReservationPublish))
            {
                foreach (var range in additions)
                {
                    _owned.Add(range.Address, range.Size);
                    AddFreeRange(range.Address, range.Size);
                }
                return FindFreeRangeIndex(address, size) >= 0;
            }
        }
    }

    public bool OwnsReservedRange(ulong address, ulong size)
    {
        if (!IsValidRange(address, size))
        {
            return false;
        }

        lock (_mappingLock)
        {
            var index = RangeSearch.FindLastIndexAtOrBelow(_owned, address);
            return index >= 0 && address + size <= _owned.Keys[index] + _owned.Values[index];
        }
    }

    public bool ContainsFreeRange(ulong address, ulong size)
    {
        if (!IsValidAlignedRange(address, size))
        {
            return false;
        }

        lock (_mappingLock)
        {
            return FindFreeRangeIndex(address, size) >= 0;
        }
    }

    public ulong FindFreeAddress(ulong searchStart, ulong searchEnd, ulong size, ulong alignment)
    {
        if (size == 0 || alignment == 0)
        {
            return 0;
        }

        alignment = Math.Max(alignment, GuestPage);
        lock (_mappingLock)
        {
            return FindAlignedFreeAddress(searchStart, searchEnd, size, alignment);
        }
    }

    public bool SetAccess(ulong address, ulong size, HostPageProtection protection)
    {
        if (!IsValidAlignedRange(address, size))
        {
            return false;
        }

        using (EnterMappingLock())
        {
            return SetAccessLocked(address, size, protection);
        }
    }

    public bool TryAllowExecute(ulong address, ulong size)
    {
        if (!IsValidAlignedRange(address, size))
        {
            return false;
        }

        using (EnterMappingLock())
        {
            var end = address + size;
            var range = FindMappedRangeAtOrBelow(address);
            if (range.Size == 0 || range.Address + range.Size <= address)
                range = _mapped.FindAtOrAbove(address);
            while (range.Size != 0 && range.Address < end)
            {
                if (range.Kind == RangeKind.Backed)
                {
                    var start = Math.Max(address, range.Address);
                    var stop = Math.Min(end, range.Address + range.Size);
                    if (!_views.TryAllowExecute(start, stop - start))
                    {
                        return false;
                    }
                }

                range = _mapped.FindAtOrAbove(range.Address + range.Size);
            }

            return true;
        }
    }

    // Page watchers protect host pages, which are smaller than the guest page.
    public bool SetTransientAccess(ulong address, ulong size, HostPageProtection protection)
    {
        if (!IsValidRange(address, size) || address % _host.PageSize != 0 || size % _host.PageSize != 0)
        {
            return false;
        }

        using var protectionScope = new ProtectionRangeScope(_protectionLocks, address, size);
        return SetAccessLocked(address, size, protection);
    }

    private MappingLockScope EnterMappingLock()
    {
        var scope = new MappingLockScope(_mappingLock, _protectionLocks);
        // Every potential view mutation holds all stripes. Readers validate under their stripe.
        _mappingVersion++;
        return scope;
    }

    // Mapping changes own every address lock before they inspect or change the range tables.
    // Transient protection needs only its address locks and does not allocate reader state.
    private ref struct MappingLockScope
    {
        private readonly object _mappingLock;
        private ProtectionRangeScope _protectionScope;

        public MappingLockScope(object mappingLock, object[] protectionLocks)
        {
            _mappingLock = mappingLock;
            var taken = false;
            try
            {
                Monitor.Enter(mappingLock, ref taken);
                _protectionScope = new ProtectionRangeScope(protectionLocks, 0,
                    (ulong)protectionLocks.Length << ProtectionBlockShift, profileWait: false);
            }
            catch
            {
                if (taken) Monitor.Exit(mappingLock);
                throw;
            }
        }

        // Lets protection of other addresses go on. The locks of the range are held already, so taking them again cannot wait.
        public void KeepRange(object[] protectionLocks, ulong address, ulong size)
        {
            var range = new ProtectionRangeScope(protectionLocks, address, size, profileWait: false);
            _protectionScope.Dispose();
            _protectionScope = range;
        }

        public void Dispose()
        {
            _protectionScope.Dispose();
            Monitor.Exit(_mappingLock);
        }
    }

    private const int ProtectionLockCount = 256;
    private const int MaxLockRefusals = 16;
    private const int ProtectionBlockShift = 22;

    private static ProtectionStripe[] CreateProtectionLocks()
    {
        var protectionLocks = new ProtectionStripe[ProtectionLockCount];
        for (var index = 0; index < protectionLocks.Length; index++) protectionLocks[index] = new ProtectionStripe();
        return protectionLocks;
    }

    // Address locks keep views alive and order overlapping protection changes.
    // Lock collisions only serialize extra ranges; every caller acquires locks in index order.
    private ref struct ProtectionRangeScope
    {
        private readonly object[] _protectionLocks;
        private readonly int _firstLockIndex;
        private readonly int _lockCount;
        private int _acquiredLockCount;

        public ProtectionRangeScope(object[] protectionLocks, ulong address, ulong size, bool profileWait = true)
        {
            _protectionLocks = protectionLocks;
            var firstBlock = address >> ProtectionBlockShift;
            var lastBlock = (address + size - 1) >> ProtectionBlockShift;
            _lockCount = (int)Math.Min((ulong)protectionLocks.Length, lastBlock - firstBlock + 1);
            _firstLockIndex = _lockCount == protectionLocks.Length ? 0 : (int)(firstBlock % (ulong)protectionLocks.Length);
            _acquiredLockCount = 0;
            using var profile = profileWait ? GpuMemoryAccessProfile.MeasureBackingProtectionWait() : default;
            try
            {
                for (var refusals = 0; _acquiredLockCount < _lockCount;)
                {
                    var stripe = protectionLocks[GetLockIndex(_acquiredLockCount)];
                    var taken = false;
                    try
                    {
                        if (_acquiredLockCount == 0 || refusals == MaxLockRefusals) Monitor.Enter(stripe, ref taken);
                        else Monitor.TryEnter(stripe, ref taken);
                    }
                    finally { if (taken) _acquiredLockCount++; }
                    if (taken) continue;
                    // Its owner can sit in the host for long. Nobody has to wait for the other locks meanwhile.
                    refusals++;
                    Dispose();
                    lock (stripe) { }
                }
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        private readonly int GetLockIndex(int acquisitionIndex)
        {
            var wrappedCount = Math.Max(0, _firstLockIndex + _lockCount - _protectionLocks.Length);
            return acquisitionIndex < wrappedCount ? acquisitionIndex : _firstLockIndex + acquisitionIndex - wrappedCount;
        }

        public void Dispose()
        {
            while (_acquiredLockCount > 0) Monitor.Exit(_protectionLocks[GetLockIndex(--_acquiredLockCount)]);
        }
    }

    public bool MapShared(ulong address, ulong size, ulong offset, HostPageProtection protection, out HostViewFailure failure)
    {
        using var mappingScope = GuestMemoryProfile.Measure(GuestMemoryProfile.Operation.BackingMap);
        failure = HostViewFailure.AddressUnavailable;
        if (!IsValidAlignedRange(address, size))
        {
            return false;
        }

        if (offset % GuestPage != 0 || offset >= BackingSize || size > BackingSize - offset)
        {
            failure = HostViewFailure.OffsetOutOfBounds;
            return false;
        }

        lock (_mappingLock)
        {
            for (ulong done = 0; done < size;)
            {
                var bytes = SharedBackingViews.BytesOfOneView(offset + done, size - done);
                if (!MapSharedView(address + done, bytes, offset + done, protection, out failure))
                {
                    if (done != 0 && !UnmapShared(address, done))
                    {
                        OnFatal($"Could not remove the first views of a mapping at 0x{address:X16}.");
                    }

                    return false;
                }

                done += bytes;
            }

            return true;
        }
    }

    // Called under _mappingLock.
    private bool MapSharedView(ulong address, ulong size, ulong offset, HostPageProtection protection, out HostViewFailure failure)
    {
        var scope = EnterMappingLock();
        try
        {
            if (!TryTakeFreeRange(address, size))
            {
                failure = HostViewFailure.AddressUnavailable;
                return false;
            }

            if (!TryAddMappedRange(address, size, RangeKind.Backed))
            {
                OnFatal($"Cannot map shared backing. A mapped range overlaps 0x{address:X16}.");
            }

            // The host call takes a while, and a title that streams maps piece after piece.
            scope.KeepRange(_protectionLocks, address, size);
            if (_views.TryMapReservedRange(address, size, offset, GetBackingProtection(protection), out failure))
            {
                return true;
            }
        }
        finally
        {
            scope.Dispose();
        }

        using (EnterMappingLock())
        {
            _ = TryRemoveMappedRanges(address, size, RangeKind.Backed);
            AddFreeRange(address, size);
            return false;
        }
    }

    public bool UnmapShared(ulong address, ulong size)
    {
        using var mappingScope = GuestMemoryProfile.Measure(GuestMemoryProfile.Operation.BackingUnmap);
        if (!IsValidAlignedRange(address, size))
        {
            return false;
        }

        lock (_mappingLock)
        {
            bool whole;
            var scope = EnterMappingLock();
            try
            {
                if (!HasOnlyRangeKind(address, size, RangeKind.Backed))
                {
                    return false;
                }

                whole = _views.IsWholeViews(address, size);
                if (whole)
                {
                    // Protection of the range waits, and finds nothing mapped then.
                    RemoveBackedRange();
                    scope.KeepRange(_protectionLocks, address, size);
                }

                bool unmapped;
                using (GuestMemoryProfile.Measure(GuestMemoryProfile.Operation.BackingUnmapHost))
                    unmapped = _views.Unmap(address, size, out var holePreserved) && holePreserved;
                if (unmapped)
                {
                    if (!whole) RemoveBackedRange();
                    AddFreeRange(address, size);
                    return true;
                }
            }
            finally
            {
                scope.Dispose();
            }

            if (whole)
            {
                // The views still stand. Each is a range of its own, as the host changes the access of one view at a time.
                using (EnterMappingLock())
                    foreach (var view in _views.ViewsIn(address, size)) _ = TryAddMappedRange(view.Address, view.Size, RangeKind.Backed);
            }

            return false;
        }

        void RemoveBackedRange()
        {
            using var bookkeepingProfile = GuestMemoryProfile.Measure(GuestMemoryProfile.Operation.BackingUnmapBookkeeping);
            if (!TryRemoveMappedRanges(address, size, RangeKind.Backed))
            {
                OnFatal($"No shared backing record exists at 0x{address:X16}.");
            }
        }
    }

    public bool AllocatePrivate(ulong address, ulong size, HostPageProtection protection)
    {
        if (!IsValidAlignedRange(address, size))
        {
            return false;
        }

        using (EnterMappingLock())
        {
            if (!TryTakeFreeRange(address, size))
            {
                return false;
            }

            if (_host.CommitPrivate(address, size, GetBackingProtection(protection)))
            {
                if (!TryAddMappedRange(address, size, RangeKind.Private))
                {
                    OnFatal($"Cannot map private memory. A mapped range overlaps 0x{address:X16}.");
                }

                return true;
            }

            AddFreeRange(address, size);
            return false;
        }
    }

    public bool FreePrivate(ulong address, ulong size)
    {
        if (!IsValidAlignedRange(address, size))
        {
            return false;
        }

        using (EnterMappingLock())
        {
            if (!HasOnlyRangeKind(address, size, RangeKind.Private))
            {
                return false;
            }

            var end = address + size;
            var current = address;
            var pieces = new List<(ulong Address, ulong Size)>();
            while (current < end)
            {
                var range = FindMappedRangeAtOrBelow(current);
                var pieceEnd = Math.Min(end, range.Address + range.Size);
                pieces.Add((current, pieceEnd - current));
                current = pieceEnd;
            }

            foreach (var piece in pieces)
            {
                if (!_host.ReleasePrivate(piece.Address, piece.Size))
                {
                    OnFatal($"Could not release private memory at 0x{piece.Address:X16}.");
                }
            }

            if (pieces.Count > 1 && !_host.JoinHoles(address, size))
            {
                OnFatal($"Could not join the free ranges after releasing private memory at 0x{address:X16}.");
            }

            if (!TryRemoveMappedRanges(address, size, RangeKind.Private))
            {
                OnFatal($"No private memory record exists at 0x{address:X16}.");
            }

            AddFreeRange(address, size);
            return true;
        }
    }

    // Keep the backing object and the startup reservation for reuse.
    public void ReleaseAddressRanges()
    {
        using (EnterMappingLock())
        {
            if (_disposed)
            {
                return;
            }

            foreach (var range in _mapped.ToArray())
            {
                var released = range.Kind == RangeKind.Backed
                    ? _views.Unmap(range.Address, range.Size, out _)
                    : _host.ReleasePrivate(range.Address, range.Size);
                if (!released)
                {
                    OnFatal($"Could not release the reserved range at 0x{range.Address:X16}.");
                }
            }

            foreach (var (address, size) in _owned)
            {
                if (_startupReservation is { } startupRange && address >= startupRange.Address &&
                    address + size <= startupRange.Address + startupRange.Size)
                {
                    if (!_host.JoinHoles(address, size))
                        OnFatal($"Could not restore the startup guest reservation at 0x{address:X16}.");
                    continue;
                }
                if (!_host.FreeOwnedRange(address, size))
                {
                    OnFatal($"Could not release the owned range at 0x{address:X16}.");
                }
            }

            _owned.Clear();
            _free.Clear();
            _mapped.Clear();
            // A new image load needs the guest address space reserved again.
            PreReserveGuestAddressSpace();
        }
    }

    internal void HoldLowFixedAddresses()
    {
        using (EnterMappingLock())
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            HoldLowFixedAddressesLocked();
        }
    }

    private void HoldLowFixedAddressesLocked()
    {
        if (_holdLowFixedAddresses)
            return;
        _holdLowFixedAddresses = true;
        ReserveFreeRanges(LowFixedAddressStart, LowFixedAddressEnd);
    }

    public bool EnableNativeGpuInterop(ulong apertureAddress, ulong apertureSize)
    {
        if (!IsValidRange(apertureAddress, apertureSize) || apertureAddress % Granularity != 0 || apertureSize % Granularity != 0)
        {
            return false;
        }

        using (EnterMappingLock())
        {
            if (_disposed)
            {
                return false;
            }

            HoldLowFixedAddressesLocked();

            if (_driverAperture is not null)
            {
                return true;
            }

            if (!TryReleaseOwnedRangeLocked(apertureAddress, apertureSize))
            {
                return false;
            }

            _driverAperture = new HostAddressRange(apertureAddress, apertureSize);
            return true;
        }
    }

    private bool TryReleaseOwnedRangeLocked(ulong address, ulong size)
    {
        var ownedIndex = RangeSearch.FindLastIndexAtOrBelow(_owned, address);
        if (ownedIndex < 0)
        {
            return false;
        }

        var ownedStart = _owned.Keys[ownedIndex];
        var ownedEnd = ownedStart + _owned.Values[ownedIndex];
        if (address + size > ownedEnd || !TryTakeFreeRange(address, size))
        {
            return false;
        }

        if (!_host.FreeHole(address, size))
        {
            AddFreeRange(address, size);
            return false;
        }

        _owned.Remove(ownedStart);
        if (address > ownedStart)
        {
            _owned.Add(ownedStart, address - ownedStart);
        }

        if (address + size < ownedEnd)
        {
            _owned.Add(address + size, ownedEnd - address - size);
        }

        return true;
    }

    private void PreReserveGuestAddressSpace()
    {
        if (_holdLowFixedAddresses)
        {
            ReserveFreeRanges(LowFixedAddressStart, LowFixedAddressEnd);
        }

        if (_startupReservation is { } retainedRange)
        {
            foreach (var (address, size) in ExcludeDriverAperture(retainedRange.Address, retainedRange.Address + retainedRange.Size))
            {
                _owned.Add(address, size);
                AddFreeRange(address, size);
            }

            return;
        }

        if (!_preReserveGuestAddressSpace)
        {
            return;
        }

        foreach (var (address, size) in ExcludeDriverAperture(UserAddressStart, UserAddressEnd))
        {
            ReserveFreeRanges(address, address + size);
        }
    }

    private IEnumerable<(ulong Address, ulong Size)> ExcludeDriverAperture(ulong start, ulong end)
    {
        if (_driverAperture is not { } aperture || aperture.Address >= end || aperture.Address + aperture.Size <= start)
        {
            yield return (start, end - start);
            yield break;
        }

        if (aperture.Address > start)
        {
            yield return (start, aperture.Address - start);
        }

        var apertureEnd = aperture.Address + aperture.Size;
        if (apertureEnd < end)
        {
            yield return (apertureEnd, end - apertureEnd);
        }
    }

    private void ReserveFreeRanges(ulong start, ulong end)
    {
        foreach (var range in _host.ReserveFreeAddressRanges(start, end, MinimumPreReservedRange))
        {
            _owned.Add(range.Address, range.Size);
            AddFreeRange(range.Address, range.Size);
        }
    }

    public void Dispose()
    {
        using (EnterMappingLock())
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _views.Dispose();
            foreach (var (address, size) in _owned)
            {
                if (!_host.FreeOwnedRange(address, size))
                {
                    OnFatal($"Could not release the owned range at 0x{address:X16}.");
                }
            }

            _owned.Clear();
            _free.Clear();
            _mapped.Clear();
        }
    }

    private static bool IsValidRange(ulong address, ulong size) =>
        address != 0 && size != 0 && size <= ulong.MaxValue - address;

    private static bool IsValidAlignedRange(ulong address, ulong size) =>
        IsValidRange(address, size) && address % GuestPage == 0 && size % GuestPage == 0;

    private static HostPageProtection GetBackingProtection(HostPageProtection protection) =>
        protection is HostPageProtection.Execute or HostPageProtection.ReadExecute
            or HostPageProtection.ReadWriteExecute or HostPageProtection.ExecuteWriteCopy
            ? HostPageProtection.ReadWriteExecute
            : HostPageProtection.ReadWrite;

    private static ulong AlignUp(ulong value, ulong alignment)
    {
        var remainder = value % alignment;
        var increment = remainder != 0 ? alignment - remainder : 0;
        return increment <= ulong.MaxValue - value ? value + increment : 0;
    }

    private bool OverlapsOwnedLocked(ulong address, ulong size)
    {
        var index = RangeSearch.FindLastIndexAtOrBelow(_owned, address + size - 1);
        return index >= 0 && _owned.Keys[index] + _owned.Values[index] > address;
    }

    private bool SetAccessLocked(ulong address, ulong size, HostPageProtection protection)
    {
        if (_disposed) return false;
        var end = address + size;
        if (size == 0) return true;
        // A transient range owns at least the stripe of its first byte. A mapping operation owns them all.
        var hint = _protectionLocks[(address >> ProtectionBlockShift) % ProtectionLockCount];
        if (hint.Version == _mappingVersion && hint.Begin <= address && end <= hint.End)
        {
            using var profile = GpuMemoryAccessProfile.MeasureHostProtectionCall(size);
            return _host.ChangeAccess(address, size, protection);
        }
        var range = FindMappedRangeAtOrBelow(address);
        if (range.Size == 0 || range.Address + range.Size <= address)
            range = _mapped.FindAtOrAbove(address);
        while (range.Size != 0 && range.Address < end)
        {
            var start = Math.Max(address, range.Address);
            var stop = Math.Min(end, range.Address + range.Size);
            if (start < stop)
            {
                using var profile = GpuMemoryAccessProfile.MeasureHostProtectionCall(stop - start);
                if (!_host.ChangeAccess(start, stop - start, protection)) return false;
                if (stop == end)
                {
                    hint.Begin = range.Address;
                    hint.End = range.Address + range.Size;
                    hint.Version = _mappingVersion;
                    return true;
                }
            }
            range = _mapped.FindAtOrAbove(range.Address + range.Size);
        }

        return true;
    }

    private bool TryTakeFreeRange(ulong address, ulong size)
    {
        var index = FindFreeRangeIndex(address, size);
        if (index < 0 || !TrySplitFreeRange(index, address, size))
        {
            return false;
        }

        if (!_free.TryGetValue(address, out var found) || found != size)
        {
            return false;
        }

        _free.Remove(address);
        return true;
    }

    private bool TrySplitFreeRange(int index, ulong address, ulong size)
    {
        var start = _free.Keys[index];
        var end = start + _free.Values[index];
        if (start == address && end == address + size)
        {
            return true;
        }

        if (start != address)
        {
            var leftSize = address - start;
            if (!_host.SplitHole(start, leftSize))
            {
                return false;
            }

            _free[start] = leftSize;
            _free[address] = end - address;
        }

        if (_free[address] != size)
        {
            if (!_host.SplitHole(address, size))
            {
                return false;
            }

            var rightStart = address + size;
            var rightSize = _free[address] - size;
            _free[address] = size;
            _free[rightStart] = rightSize;
        }

        return true;
    }

    private void AddFreeRange(ulong address, ulong size)
    {
        using var publicationProfile = GuestMemoryProfile.Measure(GuestMemoryProfile.Operation.FreeRangePublication);
        if (address == 0 || size == 0)
        {
            return;
        }

        _free[address] = size;
        var index = _free.IndexOfKey(address);
        var start = address;
        var end = address + size;
        var first = index;
        while (first > 0 && _free.Keys[first - 1] + _free.Values[first - 1] == start)
        {
            first--;
            start = _free.Keys[first];
        }

        var last = index;
        while (last + 1 < _free.Count && _free.Keys[last + 1] == end)
        {
            last++;
            end = _free.Keys[last] + _free.Values[last];
        }

        // Keep adjacent entries separate when the host cannot join their free ranges.
        var joined = false;
        if (first != index || last != index)
        {
            using var joinProfile = GuestMemoryProfile.Measure(GuestMemoryProfile.Operation.FreeRangeHostJoin);
            joined = _host.JoinHoles(start, end - start);
        }
        if (joined)
        {
            for (var remove = last; remove >= first; remove--)
            {
                _free.RemoveAt(remove);
            }

            _free[start] = end - start;
        }
    }

    private int FindFreeRangeIndex(ulong address, ulong size)
    {
        var index = RangeSearch.FindLastIndexAtOrBelow(_free, address);
        if (index < 0)
        {
            return -1;
        }

        var start = _free.Keys[index];
        var end = start + _free.Values[index];
        return address >= start && address + size <= end ? index : -1;
    }

    private ulong FindAlignedFreeAddress(ulong searchStart, ulong searchEnd, ulong size, ulong alignment)
    {
        if (searchStart >= searchEnd || size > searchEnd - searchStart)
        {
            return 0;
        }

        var index = Math.Max(0, RangeSearch.FindLastIndexAtOrBelow(_free, searchStart));
        for (; index < _free.Count; index++)
        {
            var start = _free.Keys[index];
            if (start >= searchEnd) break;
            var length = _free.Values[index];
            var candidate = AlignUp(Math.Max(start, searchStart), alignment);
            if (candidate != 0 && candidate < searchEnd && size <= searchEnd - candidate &&
                candidate >= start && candidate <= start + length && size <= start + length - candidate)
            {
                return candidate;
            }
        }

        return 0;
    }

    private OwnedRange FindMappedRangeAtOrBelow(ulong address) =>
        _mapped.FindAtOrBelow(address);

    private bool HasOnlyRangeKind(ulong address, ulong size, RangeKind kind)
    {
        var end = address + size;
        var current = address;
        while (current < end)
        {
            var range = FindMappedRangeAtOrBelow(current);
            if (range.Size == 0 || current >= range.Address + range.Size || range.Kind != kind)
            {
                return false;
            }

            current = Math.Min(end, range.Address + range.Size);
        }

        return true;
    }

    private bool TryAddMappedRange(ulong address, ulong size, RangeKind kind)
    {
        var end = address + size;
        var preceding = FindMappedRangeAtOrBelow(end - 1);
        if (preceding.Size != 0 && preceding.Address + preceding.Size > address)
        {
            return false;
        }

        return _mapped.Add(new OwnedRange(address, size, kind));
    }

    private bool TryRemoveMappedRanges(ulong address, ulong size, RangeKind kind)
    {
        using var removalProfile = GuestMemoryProfile.Measure(GuestMemoryProfile.Operation.MappedRangeRemoval);
        using (GuestMemoryProfile.Measure(GuestMemoryProfile.Operation.MappedRangeRemovalValidation))
        {
            if (!HasOnlyRangeKind(address, size, kind))
                return false;
        }

        var end = address + size;
        if (size == 0)
            return true;
        var current = address;
        while (current < end)
        {
            OwnedRange original;
            using (GuestMemoryProfile.Measure(GuestMemoryProfile.Operation.MappedRangeRemovalSearch))
                original = FindMappedRangeAtOrBelow(current);
            var partEnd = Math.Min(end, original.Address + original.Size);
            using (GuestMemoryProfile.Measure(GuestMemoryProfile.Operation.MappedRangeTreeRemoval))
                _mapped.Remove(original);
            if (original.Address < address)
            {
                using var splitProfile = GuestMemoryProfile.Measure(GuestMemoryProfile.Operation.MappedRangeSplitPublication);
                _mapped.Add(original with { Size = address - original.Address });
            }

            if (partEnd < original.Address + original.Size)
            {
                using var splitProfile = GuestMemoryProfile.Measure(GuestMemoryProfile.Operation.MappedRangeSplitPublication);
                _mapped.Add(original with { Address = partEnd, Size = original.Address + original.Size - partEnd });
            }
            current = partEnd;
        }

        return true;
    }
}
