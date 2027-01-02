// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using SharpEmu.Core.Loader;
using SharpEmu.HLE;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.HLE.GuestMemory;
using SharpEmu.HLE.Host;
using SharpEmu.HLE.Host.Windows;
using SharpEmu.Logging;

namespace SharpEmu.Core.Memory;

public sealed unsafe class PhysicalVirtualMemory : IVirtualMemory, IGuestMemoryAllocator, IGuestAddressSpace, IGuestBackedSpace, IHostAddressableMemory, IDisposable
{
    private static readonly SharpEmuLogger Log = SharpEmuLog.For("VMEM");

    private readonly ReaderWriterLockSlim _gate = new(LockRecursionPolicy.SupportsRecursion);
    private readonly object _guestAllocationGate = new();
    private readonly object _allocationSearchHintGate = new();
    private readonly List<MemoryRegion> _regions = new();
    private readonly AllocationGapTree _allocationGaps = new();
    private readonly Dictionary<(ulong DesiredAddress, ulong Alignment, bool Executable), ulong> _allocationSearchHints = new();
    private readonly ConcurrentDictionary<ulong, ProgramHeaderFlags> _pageProtections = new();
    private bool _disposed;

    [ThreadStatic]
    private static CommittedRangeCache? _committedRangeCache;

    private long _mappingGeneration;
    bool IGuestBackedSpace.SupportsDisjointPageOffsetAccess => true;

    private const ulong PageSize = 0x1000;
    private const ulong HostAllocationGranularity = 0x10000;
    private const ulong GuestAllocationArenaAddress = 0x00006000_0000_0000;
    // Full C++ runtimes can route large numbers of HLE-backed heap allocations
    // through this arena. The original 16 MiB capacity could be exhausted
    // during asset setup, turning a valid allocation request into a null
    // pointer that failed later in unrelated guest code. Keep enough capacity
    // for those workloads. Adapted from foufouadi's allocator-exhaustion
    // investigation.
    private const ulong GuestAllocationArenaSize = 0x2000_0000;
    private const ulong GuestAllocationArenaStartOffset = PageSize;
    private const ulong LargeDataReserveThreshold = 0x4000_0000UL; // 1 GiB
    private const ulong FullCommitRegionLimit = 4UL << 30;
    private const ulong DefaultLazyReservePrimeBytes = 0x0400_0000UL; // 64 MiB
    private const ulong LazyReservePrimeChunkBytes = 0x0200_0000UL; // 32 MiB
    private const int CommittedRangeCacheCapacity = 4;

    private sealed class CommittedRangeCache
    {
        private readonly CommittedRange[] _ranges = new CommittedRange[CommittedRangeCacheCapacity];
        private PhysicalVirtualMemory? _owner;
        private long _generation;
        private int _count;
        private int _nextReplacement;

        public bool Contains(
            PhysicalVirtualMemory owner,
            long generation,
            ulong start,
            ulong end)
        {
            if (!ReferenceEquals(_owner, owner) || _generation != generation)
            {
                return false;
            }

            for (var index = 0; index < _count; index++)
            {
                var range = _ranges[index];
                if (start >= range.Start && end <= range.End)
                {
                    return true;
                }
            }

            return false;
        }

        public void Add(
            PhysicalVirtualMemory owner,
            long generation,
            ulong start,
            ulong end)
        {
            if (!ReferenceEquals(_owner, owner) || _generation != generation)
            {
                _owner = owner;
                _generation = generation;
                _count = 0;
                _nextReplacement = 0;
            }

            for (var index = 0; index < _count; index++)
            {
                var range = _ranges[index];
                if (start <= range.End && end >= range.Start)
                {
                    _ranges[index] = new CommittedRange(
                        Math.Min(start, range.Start),
                        Math.Max(end, range.End));
                    return;
                }
            }

            if (_count < _ranges.Length)
            {
                _ranges[_count++] = new CommittedRange(start, end);
                return;
            }

            _ranges[_nextReplacement] = new CommittedRange(start, end);
            _nextReplacement = (_nextReplacement + 1) % _ranges.Length;
        }
    }

    private readonly record struct CommittedRange(ulong Start, ulong End);

    // Raw Windows PAGE_* values retained for the internal region/protection
    // bookkeeping: regions and saved old-protection values always carry the raw
    // value of the host platform in use, and these classification helpers only
    // ever see values this class itself assigned (see IHostMemory.ProtectRaw).
    private const uint PAGE_EXECUTE_READ = 0x20;
    private const uint PAGE_EXECUTE_READWRITE = 0x40;
    private const uint PAGE_EXECUTE = 0x10;
    private const uint PAGE_EXECUTE_WRITECOPY = 0x80;
    private const uint PAGE_READWRITE = 0x04;
    private const uint PAGE_READONLY = 0x02;
    private const uint PAGE_GUARD = 0x100;

    private readonly IHostMemory _hostMemory;
    private readonly bool _ownsStartupAddressReservations;

    private readonly object _fixedAllocationGate = new();
    private readonly HashSet<ulong> _fixedGranuleReservationBases = new();
    private ulong _guestAllocationArenaBase;
    private readonly SortedDictionary<ulong, ulong> _guestAllocationFreeRanges = new();
    private readonly Dictionary<ulong, (ulong Offset, ulong Size)> _guestAllocations = new();
    private static readonly ulong LazyReservePrimeBytes = ResolveLazyReservePrimeBytes();

    private GuestSpaceOwner? _backedSpace;

    public PhysicalVirtualMemory(IHostMemory? hostMemory = null, IHostViewMemory? viewHost = null,
        ulong backingBytes = GuestMemoryLayout.BackingBytes, bool preReserveGuestAddressSpace = false,
        bool adoptStartupAddressReservations = false)
    {
        _hostMemory = hostMemory ?? CrossPlatformHostMemory.Instance;
        if (adoptStartupAddressReservations)
        {
            if (viewHost == null)
                throw new ArgumentException("Startup reservations require a memory view host.", nameof(viewHost));
            WindowsGuestAddressReservation.Validate(_hostMemory);
            _ownsStartupAddressReservations = true;
            _fixedGranuleReservationBases.Add(WindowsGuestAddressReservation.ImageStart);
        }
        if (viewHost != null)
        {
            HostAddressRange? startupReservation = adoptStartupAddressReservations
                ? new HostAddressRange(WindowsGuestAddressReservation.DataStart, WindowsGuestAddressReservation.DataSize)
                : null;
            _backedSpace = new GuestSpaceOwner(viewHost, backingBytes, preReserveGuestAddressSpace, startupReservation, demandCommitted: true);
            RunBackingSelfTest();
        }
    }

    // Run both backing self-tests during initialization. Stop if either test fails.
    private void RunBackingSelfTest()
    {
        const ulong page = GuestMemoryLayout.GuestPage;
        const ulong marker = 0x5348_5250_5345_4C46;
        var owner = _backedSpace!;
        var holeBytes = Math.Max(owner.Granularity, 2 * page);
        if (!TryHoldRangeAtOrAbove(0x2_0000_0000, holeBytes, owner.Granularity, out var address))
        {
            GuestSpaceOwner.OnFatal("The address-space self-test could not reserve its test range.");
            return;
        }

        if (!owner.AllocatePrivate(address, page, HostPageProtection.ReadWrite))
        {
            GuestSpaceOwner.OnFatal("The address-space self-test could not commit its test range.");
            return;
        }

        *(ulong*)address = marker;
        var ok = *(ulong*)address == marker;
        if (!ok || !owner.FreePrivate(address, page))
        {
            GuestSpaceOwner.OnFatal("The address-space self-test could not release its committed range.");
            return;
        }

        if (owner.Granularity < 2 * page)
        {
            return;
        }

        var alias = address + page;
        ok = owner.MapShared(alias, page, page, HostPageProtection.ReadWrite, out _);
        if (ok)
        {
            *(ulong*)alias = marker;
            ok = *(ulong*)alias == marker;
            new Span<byte>((void*)alias, (int)page).Clear();
            ok = owner.UnmapShared(alias, page) && ok;
        }

        if (!ok)
        {
            GuestSpaceOwner.OnFatal("The direct-memory self-test failed for a view smaller than 64 KiB.");
        }
    }

    private sealed class CrossPlatformHostMemory : IHostMemory
    {
        public static readonly CrossPlatformHostMemory Instance = new();
        private static readonly IHostMemory? AllocationQueryHost =
            OperatingSystem.IsWindows() ? new WindowsHostMemory() : null;

        public bool TryQueryAllocation(ulong address, out HostAddressRange range)
        {
            range = default;
            return AllocationQueryHost is not null && AllocationQueryHost.TryQueryAllocation(address, out range);
        }

        public ulong Allocate(ulong desiredAddress, ulong size, HostPageProtection protection) =>
            unchecked((ulong)HostMemory.Alloc(
                (void*)desiredAddress,
                (nuint)size,
                HostMemory.MEM_RESERVE | HostMemory.MEM_COMMIT,
                ToRawProtection(protection)));

        public ulong Reserve(ulong desiredAddress, ulong size, HostPageProtection protection) =>
            unchecked((ulong)HostMemory.Alloc(
                (void*)desiredAddress,
                (nuint)size,
                HostMemory.MEM_RESERVE,
                ToRawProtection(protection)));

        public bool Commit(ulong address, ulong size, HostPageProtection protection) =>
            HostMemory.Alloc(
                (void*)address,
                (nuint)size,
                HostMemory.MEM_COMMIT,
                ToRawProtection(protection)) != null;

        public bool Free(ulong address) =>
            HostMemory.Free((void*)address, 0, HostMemory.MEM_RELEASE);

        public bool Protect(
            ulong address,
            ulong size,
            HostPageProtection protection,
            out uint rawOldProtection) =>
            HostMemory.Protect(
                (void*)address,
                (nuint)size,
                ToRawProtection(protection),
                out rawOldProtection);

        public bool ProtectRaw(
            ulong address,
            ulong size,
            uint rawProtection,
            out uint rawOldProtection) =>
            HostMemory.Protect((void*)address, (nuint)size, rawProtection, out rawOldProtection);

        public bool Query(ulong address, out HostRegionInfo info)
        {
            if (HostMemory.Query((void*)address, out var raw) == 0)
            {
                info = default;
                return false;
            }

            var state = raw.State switch
            {
                HostMemory.MEM_FREE_STATE => HostRegionState.Free,
                HostMemory.MEM_RESERVE => HostRegionState.Reserved,
                _ => HostRegionState.Committed,
            };

            info = new HostRegionInfo(
                raw.BaseAddress,
                raw.AllocationBase,
                raw.RegionSize,
                state,
                raw.State,
                FromRawProtection(raw.Protect),
                raw.Protect,
                raw.AllocationProtect);
            return true;
        }

        public void FlushInstructionCache(ulong address, ulong size) =>
            HostMemory.FlushInstructionCache((void*)address, (nuint)size);

        private static uint ToRawProtection(HostPageProtection protection) => protection switch
        {
            HostPageProtection.NoAccess => HostMemory.PAGE_NOACCESS,
            HostPageProtection.ReadOnly => HostMemory.PAGE_READONLY,
            HostPageProtection.ReadWrite => HostMemory.PAGE_READWRITE,
            HostPageProtection.Execute => HostMemory.PAGE_EXECUTE,
            HostPageProtection.ReadExecute => HostMemory.PAGE_EXECUTE_READ,
            HostPageProtection.ReadWriteExecute => HostMemory.PAGE_EXECUTE_READWRITE,
            HostPageProtection.ExecuteWriteCopy => 0x80,
            _ => HostMemory.PAGE_NOACCESS,
        };

        private static HostPageProtection FromRawProtection(uint protection) => protection switch
        {
            HostMemory.PAGE_READONLY => HostPageProtection.ReadOnly,
            HostMemory.PAGE_READWRITE => HostPageProtection.ReadWrite,
            HostMemory.PAGE_EXECUTE => HostPageProtection.Execute,
            HostMemory.PAGE_EXECUTE_READ => HostPageProtection.ReadExecute,
            HostMemory.PAGE_EXECUTE_READWRITE => HostPageProtection.ReadWriteExecute,
            0x80 => HostPageProtection.ExecuteWriteCopy,
            _ => HostPageProtection.NoAccess,
        };
    }

    public bool TryAllocateAtExact(ulong desiredAddress, ulong size, bool executable, out ulong actualAddress)
    {
        actualAddress = 0;
        if (size == 0)
        {
            return false;
        }

        var alignedSize = (size + 0xFFF) & ~0xFFFUL;
        var protection = executable ? PAGE_EXECUTE_READWRITE : PAGE_READWRITE;
        var hostProtection = executable ? HostPageProtection.ReadWriteExecute : HostPageProtection.ReadWrite;
        var allowLazyReserve = !executable &&
            alignedSize >= LargeDataReserveThreshold &&
            alignedSize > FullCommitRegionLimit;

        // Commit first so titles that walk guest memory via raw host pointers
        // (GTA post-RenderThread workers) keep fully backed pages. Fall back to
        // reserve-only + lazy commit only when a huge non-exec commit fails —
        // that is the Poppy / large-reservation path #608 was aiming for.
        var reservedOnly = false;
        var result = TryAllocateFixedThroughGranules(desiredAddress, alignedSize, hostProtection, traceReject: false);
        if (result == 0)
        {
            result = _hostMemory.Allocate(desiredAddress, alignedSize, hostProtection);
        }

        if (result == 0 && allowLazyReserve)
        {
            result = _hostMemory.Reserve(desiredAddress, alignedSize, HostPageProtection.ReadWrite);
            reservedOnly = result != 0;
        }

        if (result == 0)
        {
            return false;
        }

        actualAddress = result;
        if (actualAddress != desiredAddress)
        {
            _hostMemory.Free(result);
            actualAddress = 0;
            return false;
        }

        var lazyPrimeState = reservedOnly ? PrimeLazyReserveRegion(actualAddress, alignedSize) : "n/a";

        _gate.EnterWriteLock();
        try
        {
            InsertRegionSorted(new MemoryRegion
            {
                VirtualAddress = actualAddress,
                Size = alignedSize,
                IsExecutable = executable,
                IsReservedOnly = reservedOnly,
                Protection = protection
            });
        }
        finally
        {
            _gate.ExitWriteLock();
        }

        var allocationKind = reservedOnly
            ? "reserved data memory (lazy commit)"
            : (executable ? "executable memory" : "data memory");
        TraceVmem(
            $"Allocated exact {allocationKind}: 0x{actualAddress:X16} - 0x{actualAddress + alignedSize:X16} " +
            $"({alignedSize} bytes) lazy_prime={lazyPrimeState}");
        return true;
    }

    // Reserves [address, address + size) on the host without committing it and marks the
    // reservation as ours, so later fixed allocations can commit sub-ranges inside it while
    // unrelated host allocations cannot take the space. Clear() releases it with the other
    // granule reservations. Windows only; false when the range is not free at exactly address.
    public bool TryReserveOwnedRange(ulong address, ulong size)
    {
        if (!OperatingSystem.IsWindows() || address == 0 || size == 0 ||
            (address & (HostAllocationGranularity - 1)) != 0)
        {
            return false;
        }

        var alignedSize = AlignUp(size, HostAllocationGranularity);
        _gate.EnterReadLock();
        try
        {
            lock (_fixedAllocationGate)
            {
                var reserved = _hostMemory.Reserve(address, alignedSize, HostPageProtection.ReadWrite);
                if (reserved == 0)
                {
                    return false;
                }

                if (reserved != address)
                {
                    _hostMemory.Free(reserved);
                    return false;
                }

                _fixedGranuleReservationBases.Add(address);
                return true;
            }
        }
        finally
        {
            _gate.ExitReadLock();
        }
    }

    // Aligned starts of the free host ranges in [low, highExclusive) that can hold size
    // bytes, from the host's own region map. The ranges are free when listed; another
    // thread may take one before the caller allocates it.
    public IEnumerable<ulong> EnumerateFreeHostRanges(ulong low, ulong highExclusive, ulong size, ulong alignment)
    {
        var address = low;
        while (address < highExclusive && _hostMemory.Query(address, out var info) && info.RegionSize != 0)
        {
            var regionEnd = info.BaseAddress + info.RegionSize;
            if (regionEnd <= address)
            {
                yield break;
            }

            if (info.State == HostRegionState.Free)
            {
                var start = (address + alignment - 1) & ~(alignment - 1);
                if (start >= address && start + size >= start && start + size <= Math.Min(regionEnd, highExclusive))
                {
                    yield return start;
                }
            }

            address = regionEnd;
        }
    }

    internal bool TryAllocateWithinRange(ulong start, ulong end, ulong size, out ulong address)
    {
        address = 0;
        if (size == 0 || size > ulong.MaxValue - (PageSize - 1) ||
            start > ulong.MaxValue - (HostAllocationGranularity - 1)) return false;
        var alignedSize = AlignUp(size, PageSize);
        var cursor = AlignUp(Math.Max(start, HostAllocationGranularity), HostAllocationGranularity);
        if (cursor >= end || alignedSize > end - cursor) return false;
        if (TryAllocateAtExact(cursor, alignedSize, executable: true, out address)) return true;
        if (cursor > ulong.MaxValue - HostAllocationGranularity) return false;
        cursor += HostAllocationGranularity;

        foreach (var candidate in EnumerateFreeHostRanges(cursor, end, alignedSize, HostAllocationGranularity))
        {
            if (TryAllocateAtExact(candidate, alignedSize, executable: true, out address)) return true;
        }

        // A host query can fail, or a listed range can be taken before allocation.
        // Keep exact-address checks for the remaining aligned candidates.
        while (cursor < end && alignedSize <= end - cursor)
        {
            // Try owned reservations before skipping occupied host regions.
            if (TryAllocateAtExact(cursor, alignedSize, executable: true, out address)) return true;
            var next = cursor + HostAllocationGranularity;
            if (next <= cursor) break;
            if (_hostMemory.Query(cursor, out var region) && region.State != HostRegionState.Free &&
                region.BaseAddress <= cursor && region.RegionSize <= ulong.MaxValue - region.BaseAddress)
            {
                var regionEnd = region.BaseAddress + region.RegionSize;
                if (regionEnd > ulong.MaxValue - (HostAllocationGranularity - 1)) break;
                next = Math.Max(next, AlignUp(regionEnd, HostAllocationGranularity));
            }
            cursor = next;
        }
        address = 0;
        return false;
    }

    public string DescribeAddressForDiagnostics(ulong address)
    {
        if (!_hostMemory.Query(address, out var info))
        {
            return "unable to query host memory at this address";
        }

        return info.State switch
        {
            HostRegionState.Free => "address reports free, but the exact-address reservation still failed",
            HostRegionState.Reserved =>
                $"already reserved by another host allocation (base=0x{info.AllocationBase:X16}, size=0x{info.RegionSize:X})",
            HostRegionState.Committed =>
                $"already committed by another host allocation (base=0x{info.AllocationBase:X16}, size=0x{info.RegionSize:X}, protect=0x{info.RawProtection:X})",
            _ => $"in an unexpected host state (raw=0x{info.RawState:X})",
        };
    }

    public ulong AllocateAt(ulong desiredAddress, ulong size, bool executable = true, bool allowAlternative = true)
    {
        if (size == 0)
            throw new ArgumentOutOfRangeException(nameof(size), "Size must be greater than zero");

        var alignedSize = (size + 0xFFF) & ~0xFFFUL;

        var protection = executable ? PAGE_EXECUTE_READWRITE : PAGE_READWRITE;
        var hostProtection = executable ? HostPageProtection.ReadWriteExecute : HostPageProtection.ReadWrite;
        var allowLazyReserve = !executable &&
            alignedSize >= LargeDataReserveThreshold &&
            alignedSize > FullCommitRegionLimit;
        var reservedOnly = false;

        // Prefer a full commit. Only fall back to reserve-only when a large
        // non-executable commit cannot be satisfied (see TryAllocateAtExact).
        ulong result = 0;
        if (desiredAddress != 0)
        {
            result = TryAllocateFixedThroughGranules(desiredAddress, alignedSize, hostProtection, traceReject: false);
        }

        if (result == 0)
        {
            result = _hostMemory.Allocate(desiredAddress, alignedSize, hostProtection);
        }

        if (result == 0)
        {
            if (!allowAlternative)
            {
                if (allowLazyReserve)
                {
                    result = _hostMemory.Reserve(desiredAddress, alignedSize, HostPageProtection.ReadWrite);
                    reservedOnly = result != 0;
                }

                if (result == 0)
                {
                    throw new InvalidOperationException($"Failed to allocate exact mapping at 0x{desiredAddress:X16} ({alignedSize} bytes)");
                }
            }
            else
            {
                TraceVmem($"Could not allocate at 0x{desiredAddress:X16}, trying any address...");
                result = _hostMemory.Allocate(0, alignedSize, hostProtection);

                if (result == 0 && allowLazyReserve)
                {
                    result = _hostMemory.Reserve(desiredAddress, alignedSize, HostPageProtection.ReadWrite);
                    if (result == 0)
                    {
                        result = _hostMemory.Reserve(0, alignedSize, HostPageProtection.ReadWrite);
                    }

                    reservedOnly = result != 0;
                }

                if (result == 0)
                {
                    throw new OutOfMemoryException($"Failed to allocate {alignedSize} bytes of virtual memory");
                }
            }
        }

        var actualAddress = result;
        var lazyPrimeState = reservedOnly ? PrimeLazyReserveRegion(actualAddress, alignedSize) : "n/a";

        _gate.EnterWriteLock();
        try
        {
            InsertRegionSorted(new MemoryRegion
            {
                VirtualAddress = actualAddress,
                Size = alignedSize,
                IsExecutable = executable,
                IsReservedOnly = reservedOnly,
                Protection = protection
            });
        }
        finally
        {
            _gate.ExitWriteLock();
        }

        var allocationKind = reservedOnly
            ? "reserved data memory (lazy commit)"
            : (executable ? "executable memory" : "data memory");
        TraceVmem($"Allocated {allocationKind}: 0x{actualAddress:X16} - 0x{actualAddress + alignedSize:X16} ({alignedSize} bytes) lazy_prime={lazyPrimeState}");

        return actualAddress;
    }

    /// <summary>
    /// Commits the leading slice of a reserve-only region so early guest touches
    /// succeed before on-demand <see cref="EnsureRangeCommitted"/> runs.
    /// </summary>
    private string PrimeLazyReserveRegion(ulong actualAddress, ulong alignedSize)
    {
        var primeBytes = Math.Min(alignedSize, LazyReservePrimeBytes);
        if (primeBytes == 0)
        {
            return "skip:0";
        }

        ulong committedBytes = 0;
        while (committedBytes < primeBytes)
        {
            var remaining = primeBytes - committedBytes;
            var chunkBytes = Math.Min(remaining, LazyReservePrimeChunkBytes);
            var commitAddress = actualAddress + committedBytes;
            if (!_hostMemory.Commit(commitAddress, chunkBytes, HostPageProtection.ReadWrite))
            {
                break;
            }

            committedBytes += chunkBytes;
        }

        if (committedBytes != 0)
        {
            var state = committedBytes == primeBytes
                ? $"ok:{committedBytes:X}"
                : $"partial:{committedBytes:X}/{primeBytes:X}";
            TraceVmem($"Primed lazy region: 0x{actualAddress:X16} - 0x{actualAddress + committedBytes:X16} ({committedBytes} bytes)");
            return state;
        }

        TraceVmem($"Failed to prime lazy region at 0x{actualAddress:X16} ({primeBytes} bytes), continuing with on-demand commit");
        return $"fail:{primeBytes:X}";
    }

    private ulong TryAllocateFixedThroughGranules(
        ulong desiredAddress,
        ulong alignedSize,
        HostPageProtection hostProtection,
        bool traceReject = true)
    {
        if (!OperatingSystem.IsWindows() || desiredAddress == 0 || alignedSize == 0)
        {
            return 0;
        }

        var requestStart = AlignDown(desiredAddress, PageSize);
        ulong requestEnd;
        ulong granuleEnd;
        try
        {
            requestEnd = AlignUp(desiredAddress + alignedSize, PageSize);
            granuleEnd = AlignUp(requestEnd, HostAllocationGranularity);
        }
        catch (OverflowException)
        {
            return 0;
        }

        var granuleStart = AlignDown(requestStart, HostAllocationGranularity);

        _gate.EnterReadLock();
        try
        {
            lock (_fixedAllocationGate)
            {
                var newReservations = new List<ulong>();

                void Reject(ulong segmentAddress, string reason)
                {
                    if (traceReject)
                    {
                        Log.Warn(
                            $"fixed-alloc reject: want=0x{desiredAddress:X16}+0x{alignedSize:X} segment=0x{segmentAddress:X16} {reason}");
                    }
                    foreach (var reservationBase in newReservations)
                    {
                        _hostMemory.Free(reservationBase);
                        _fixedGranuleReservationBases.Remove(reservationBase);
                    }
                }

                var cursor = granuleStart;
                while (cursor < granuleEnd)
                {
                    if (!_hostMemory.Query(cursor, out var info))
                    {
                        Reject(cursor, "query-failed");
                        return 0;
                    }

                    var segmentEnd = info.RegionSize > ulong.MaxValue - info.BaseAddress
                        ? ulong.MaxValue
                        : info.BaseAddress + info.RegionSize;
                    segmentEnd = Math.Min(segmentEnd, granuleEnd);
                    if (segmentEnd <= cursor)
                    {
                        Reject(cursor, "query-no-progress");
                        return 0;
                    }

                    if (info.State == HostRegionState.Free)
                    {
                        var alignedReserveBase = AlignUp(cursor, HostAllocationGranularity);
                        var unreservableEnd = Math.Min(segmentEnd, alignedReserveBase);
                        if (unreservableEnd > cursor && cursor < requestEnd && unreservableEnd > requestStart)
                        {
                            Reject(cursor, $"free-but-unreservable head (granule base 0x{AlignDown(cursor, HostAllocationGranularity):X16} owned elsewhere)");
                            return 0;
                        }

                        if (alignedReserveBase < segmentEnd)
                        {
                            var reserved = _hostMemory.Reserve(alignedReserveBase, segmentEnd - alignedReserveBase, HostPageProtection.ReadWrite);
                            if (reserved != alignedReserveBase)
                            {
                                if (reserved != 0)
                                {
                                    _hostMemory.Free(reserved);
                                }

                                Reject(alignedReserveBase, "reserve-failed");
                                return 0;
                            }

                            _fixedGranuleReservationBases.Add(alignedReserveBase);
                            newReservations.Add(alignedReserveBase);
                        }
                    }
                    else
                    {
                        // Shared reservations permit adjacent allocations, not reuse of live pages.
                        if (info.State == HostRegionState.Committed && cursor < requestEnd && segmentEnd > requestStart)
                        {
                            Reject(cursor, "already-committed pages");
                            return 0;
                        }

                        var trusted = _fixedGranuleReservationBases.Contains(info.AllocationBase) ||
                            IsTrackedRegionBase(info.AllocationBase);
                        if (!trusted && cursor < requestEnd && segmentEnd > requestStart)
                        {
                            Reject(cursor, $"foreign {info.State} allocBase=0x{info.AllocationBase:X16} prot=0x{info.RawProtection:X}");
                            return 0;
                        }
                    }

                    cursor = segmentEnd;
                }

                var commitCursor = requestStart;
                while (commitCursor < requestEnd)
                {
                    if (!_hostMemory.Query(commitCursor, out var info))
                    {
                        Reject(commitCursor, "commit-query-failed");
                        return 0;
                    }

                    var segmentEnd = info.RegionSize > ulong.MaxValue - info.BaseAddress
                        ? ulong.MaxValue
                        : info.BaseAddress + info.RegionSize;
                    segmentEnd = Math.Min(segmentEnd, requestEnd);
                    if (segmentEnd <= commitCursor)
                    {
                        Reject(commitCursor, "commit-no-progress");
                        return 0;
                    }

                    if (info.State != HostRegionState.Committed &&
                        !_hostMemory.Commit(commitCursor, segmentEnd - commitCursor, hostProtection))
                    {
                        Reject(commitCursor, "commit-failed");
                        return 0;
                    }

                    commitCursor = segmentEnd;
                }

                if (newReservations.Count == 0)
                {
                    TraceVmem($"Fixed alloc committed into existing granule reservations: 0x{desiredAddress:X16}+0x{alignedSize:X}");
                }

                return desiredAddress;
            }
        }
        finally
        {
            _gate.ExitReadLock();
        }
    }

    private bool IsTrackedRegionBase(ulong allocationBase)
    {
        _gate.EnterReadLock();
        try
        {
            var low = 0;
            var high = _regions.Count - 1;
            while (low <= high)
            {
                var middle = low + ((high - low) >> 1);
                var address = _regions[middle].VirtualAddress;
                if (address == allocationBase)
                {
                    return true;
                }

                if (address < allocationBase)
                {
                    low = middle + 1;
                }
                else
                {
                    high = middle - 1;
                }
            }

            return false;
        }
        finally
        {
            _gate.ExitReadLock();
        }
    }

    public bool TryBackFixedRange(ulong address, ulong size, bool executable)
    {
        if (size == 0)
        {
            return false;
        }

        var start = AlignDown(address, PageSize);
        var end = AlignUp(address + size, PageSize);
        if (end <= start)
        {
            return false;
        }

        var hostProtection = executable ? HostPageProtection.ReadWriteExecute : HostPageProtection.ReadWrite;

        // Walk the range page-run by page-run. VirtualQuery reports the largest run
        // of same-state pages from the queried address, so a single query advances
        // us over whole free or occupied stretches. Only free stretches get backed;
        // stretches already reserved or committed by another allocation are left as
        // they are, which is exactly what a fixed mapping does on hardware.
        //
        // Because backing may span several disjoint free runs, allocations are
        // staged: host pages are reserved/committed first, and the corresponding
        // MemoryRegions are inserted only once every gap in the range has been
        // backed. If any gap fails to back, every earlier host allocation is freed
        // and no region is inserted, so the address space is left untouched.
        var stagedAllocations = new List<(ulong Address, ulong Size, bool GranuleTracked)>();

        var cursor = start;
        while (cursor < end)
        {
            if (!_hostMemory.Query(cursor, out var info))
            {
                goto Rollback;
            }

            var queriedEnd = info.RegionSize > ulong.MaxValue - info.BaseAddress
                ? ulong.MaxValue
                : info.BaseAddress + info.RegionSize;
            var runEnd = Math.Min(end, queriedEnd);
            if (runEnd <= cursor)
            {
                goto Rollback;
            }

            var needsGranuleAwareBacking = OperatingSystem.IsWindows() &&
                (info.State == HostRegionState.Free || info.State == HostRegionState.Reserved);

            if (needsGranuleAwareBacking)
            {
                var runSize = runEnd - cursor;
                if (TryAllocateFixedThroughGranules(cursor, runSize, hostProtection, traceReject: false) != cursor)
                {
                    goto Rollback;
                }

                stagedAllocations.Add((cursor, runSize, true));
                TraceVmem($"Backed fixed range gap: 0x{cursor:X16} - 0x{runEnd:X16} ({runSize} bytes)");
            }
            else if (info.State == HostRegionState.Free)
            {
                var runSize = runEnd - cursor;
                var allocated = _hostMemory.Allocate(cursor, runSize, hostProtection);
                if (allocated != cursor)
                {
                    if (allocated != 0)
                    {
                        _hostMemory.Free(allocated);
                    }

                    goto Rollback;
                }

                stagedAllocations.Add((cursor, runSize, false));
                TraceVmem($"Backed fixed range gap: 0x{cursor:X16} - 0x{runEnd:X16} ({runSize} bytes)");
            }


            cursor = runEnd;
        }

        if (stagedAllocations.Count == 0)
        {
            return false;
        }

        // All gaps backed successfully — insert regions in one batch.
        var protection = executable ? PAGE_EXECUTE_READWRITE : PAGE_READWRITE;
        _gate.EnterWriteLock();
        try
        {
            foreach (var (gapAddress, gapSize, _) in stagedAllocations)
            {
                InsertRegionSorted(new MemoryRegion
                {
                    VirtualAddress = gapAddress,
                    Size = gapSize,
                    IsExecutable = executable,
                    IsReservedOnly = false,
                    Protection = protection
                });
            }
        }
        finally
        {
            _gate.ExitWriteLock();
        }

        return true;

    Rollback:
        foreach (var (gapAddress, _, granuleTracked) in stagedAllocations)
        {
            if (!granuleTracked)
            {
                _hostMemory.Free(gapAddress);
            }
        }

        return false;
    }

    private static int _allocationSearchTraceCount;

    public bool TryAllocateAtOrAbove(
        ulong desiredAddress,
        ulong size,
        bool executable,
        ulong alignment,
        out ulong actualAddress)
    {
        actualAddress = 0;
        if (size == 0)
        {
            return false;
        }

        var alignedSize = AlignUp(size, PageSize);
        var effectiveAlignment = Math.Max(PageSize, alignment == 0 ? PageSize : alignment);
        var requestedCursor = AlignUp(desiredAddress, effectiveAlignment);
        var cursor = GetAllocationSearchCursor(desiredAddress, requestedCursor, effectiveAlignment, executable);
        var traceSearch = Environment.GetEnvironmentVariable("SHARPEMU_LOG_VMEM") == "1" &&
            Interlocked.Increment(ref _allocationSearchTraceCount) <= 64;
        var rejectedCandidates = 0;
        if (traceSearch)
            Console.Error.WriteLine($"[VMEM][ALLOC_SEARCH] start=0x{desiredAddress:X16} cursor=0x{cursor:X16} " +
                $"size=0x{alignedSize:X} alignment=0x{effectiveAlignment:X} executable={executable}");

        for (var attempt = 0; attempt < 0x10000; attempt++)
        {
            if (cursor == 0 || ulong.MaxValue - cursor < alignedSize)
            {
                return false;
            }

            if (TryGetOverlappingRegionEnd(cursor, alignedSize, out var overlapEnd))
            {
                cursor = AlignUp(overlapEnd, effectiveAlignment);
                continue;
            }

            if (TryAllocateAtExact(cursor, alignedSize, executable, out actualAddress))
            {
                if (traceSearch)
                    Console.Error.WriteLine($"[VMEM][ALLOC_SEARCH] result=allocated address=0x{actualAddress:X16} " +
                        $"attempt={attempt} rejected={rejectedCandidates}");
                UpdateAllocationSearchCursor(desiredAddress, effectiveAlignment, executable, actualAddress + alignedSize);
                return true;
            }

            // Skip occupied host views after the ownership-aware allocation attempt fails.
            var hostRegionKnown = _hostMemory.Query(cursor, out var hostRegion);
            rejectedCandidates++;
            if (traceSearch && (rejectedCandidates <= 4 || attempt == 0xffff))
                Console.Error.WriteLine($"[VMEM][ALLOC_SEARCH] result=rejected candidate=0x{cursor:X16} attempt={attempt} " +
                    $"host_known={hostRegionKnown} state={hostRegion.State} base=0x{hostRegion.BaseAddress:X16} " +
                    $"size=0x{hostRegion.RegionSize:X} allocation_base=0x{hostRegion.AllocationBase:X16} protection=0x{hostRegion.RawProtection:X}");
            if (hostRegionKnown &&
                (hostRegion.State == HostRegionState.Committed ||
                 (hostRegion.State == HostRegionState.Reserved && !OwnsAllocationReservation(hostRegion.AllocationBase))) &&
                hostRegion.BaseAddress <= cursor &&
                hostRegion.RegionSize <= ulong.MaxValue - hostRegion.BaseAddress)
            {
                var hostRegionEnd = hostRegion.BaseAddress + hostRegion.RegionSize;
                if (hostRegionEnd > cursor)
                {
                    if (hostRegionEnd > ulong.MaxValue - (effectiveAlignment - 1))
                        return false;
                    cursor = AlignUp(hostRegionEnd, effectiveAlignment);
                    continue;
                }
            }

            cursor = AlignUp(cursor + effectiveAlignment, effectiveAlignment);
        }

        if (traceSearch)
            Console.Error.WriteLine($"[VMEM][ALLOC_SEARCH] result=exhausted start=0x{desiredAddress:X16} " +
                $"cursor=0x{cursor:X16} rejected={rejectedCandidates}");
        return false;
    }

    private bool OwnsAllocationReservation(ulong allocationBase)
    {
        _gate.EnterReadLock();
        try
        {
            lock (_fixedAllocationGate)
            {
                return _fixedGranuleReservationBases.Contains(allocationBase) || IsTrackedRegionBase(allocationBase);
            }
        }
        finally
        {
            _gate.ExitReadLock();
        }
    }

    public bool TryAllocateGuestMemory(ulong size, ulong alignment, out ulong address)
    {
        address = 0;
        if (size == 0 || alignment == 0 || (alignment & (alignment - 1)) != 0)
        {
            return false;
        }

        lock (_guestAllocationGate)
        {
            if (_guestAllocationArenaBase == 0)
            {
                try
                {
                    _guestAllocationArenaBase = AllocateAt(
                        GuestAllocationArenaAddress,
                        GuestAllocationArenaSize,
                        executable: false,
                        allowAlternative: true);
                    _guestAllocationFreeRanges.Add(
                        GuestAllocationArenaStartOffset,
                        GuestAllocationArenaSize - GuestAllocationArenaStartOffset);
                }
                catch (Exception)
                {
                    return false;
                }
            }

            ulong rangeOffset = 0;
            ulong rangeSize = 0;
            ulong alignedOffset = 0;
            var found = false;
            foreach (var range in _guestAllocationFreeRanges)
            {
                alignedOffset = AlignUp(range.Key, alignment);
                if (alignedOffset >= range.Key &&
                    alignedOffset - range.Key <= range.Value &&
                    size <= range.Value - (alignedOffset - range.Key))
                {
                    rangeOffset = range.Key;
                    rangeSize = range.Value;
                    found = true;
                    break;
                }
            }

            if (!found)
            {
                return false;
            }

            _guestAllocationFreeRanges.Remove(rangeOffset);
            if (alignedOffset > rangeOffset)
            {
                _guestAllocationFreeRanges.Add(rangeOffset, alignedOffset - rangeOffset);
            }

            var allocationEnd = alignedOffset + size;
            var rangeEnd = rangeOffset + rangeSize;
            if (allocationEnd < rangeEnd)
            {
                _guestAllocationFreeRanges.Add(allocationEnd, rangeEnd - allocationEnd);
            }

            address = _guestAllocationArenaBase + alignedOffset;
            _guestAllocations.Add(address, (alignedOffset, size));
            return true;
        }
    }

    public bool TryFreeGuestMemory(ulong address)
    {
        lock (_guestAllocationGate)
        {
            if (!_guestAllocations.Remove(address, out var allocation))
            {
                return false;
            }

            var freeOffset = allocation.Offset;
            var freeSize = allocation.Size;
            ulong? previousOffset = null;
            ulong? nextOffset = null;

            foreach (var range in _guestAllocationFreeRanges)
            {
                if (range.Key < freeOffset)
                {
                    previousOffset = range.Key;
                    continue;
                }

                nextOffset = range.Key;
                break;
            }

            if (previousOffset is { } previous &&
                previous + _guestAllocationFreeRanges[previous] == freeOffset)
            {
                freeOffset = previous;
                freeSize += _guestAllocationFreeRanges[previous];
                _guestAllocationFreeRanges.Remove(previous);
            }

            if (nextOffset is { } next && freeOffset + freeSize == next)
            {
                freeSize += _guestAllocationFreeRanges[next];
                _guestAllocationFreeRanges.Remove(next);
            }

            _guestAllocationFreeRanges.Add(freeOffset, freeSize);
            return true;
        }
    }

    public bool IsBackedView(ulong address)
    {
        // Every access fault asks this first; IsBackedRange explains the lock-free yes.
        if (_backedSpace is { } backed && !_disposed && backed.IsBackedWithoutLock(address, 1))
        {
            return true;
        }

        _gate.EnterReadLock();
        try
        {
            return FindRegion(address, 1)?.IsBackedView == true;
        }
        finally
        {
            _gate.ExitReadLock();
        }
    }

    public bool TryGetMappingBounds(ulong address, out ulong begin, out ulong end)
    {
        _gate.EnterReadLock();
        try
        {
            if (FindRegion(address, 1) is { } region)
            {
                begin = region.VirtualAddress;
                end = region.VirtualAddress + region.Size;
                return true;
            }
        }
        finally
        {
            _gate.ExitReadLock();
        }

        begin = 0;
        end = 0;
        return false;
    }

    public bool IsBackedRange(ulong address, ulong size)
    {
        // A backed range confirmed from the view snapshot needs no lock; a miss (partly
        // unbacked, or a view being remapped) takes the locked path.
        if (_backedSpace is { } backed && !_disposed && backed.IsBackedWithoutLock(address, size))
        {
            return true;
        }

        _gate.EnterReadLock();
        try
        {
            return _backedSpace?.IsBacked(address, size) == true;
        }
        finally
        {
            _gate.ExitReadLock();
        }
    }

    public bool MayHoldBackedBytes(ulong address, ulong size)
    {
        if (_backedSpace is { } backed && !_disposed && backed.OverlapsBackedWithoutLock(address, size))
        {
            return true;
        }

        _gate.EnterReadLock();
        try
        {
            return _backedSpace?.OverlapsBacked(address, size) == true;
        }
        finally
        {
            _gate.ExitReadLock();
        }
    }

    public bool CanRetryRestoredViewAccess(ulong address, GuestPageProtection access)
    {
        // The unmap holds the write lock until all surviving views are restored.
        _gate.EnterReadLock();
        try
        {
            return _backedSpace?.IsRestoredView(address) == true && AllowsMappedAccessLocked(address, access);
        }
        finally
        {
            _gate.ExitReadLock();
        }
    }

    public bool AllowsMappedAccess(ulong address, GuestPageProtection access)
    {
        _gate.EnterReadLock();
        try
        {
            return AllowsMappedAccessLocked(address, access);
        }
        finally
        {
            _gate.ExitReadLock();
        }
    }

    private bool AllowsMappedAccessLocked(ulong address, GuestPageProtection access)
    {
        if (_disposed || _backedSpace?.IsBacked(address, 1) != true ||
            !_hostMemory.Query(address, out var region) || region.State != HostRegionState.Committed ||
            (OperatingSystem.IsWindows() && (region.RawProtection & PAGE_GUARD) != 0))
        {
            return false;
        }

        return access switch
        {
            GuestPageProtection.Read => region.Protection is HostPageProtection.ReadOnly or
                HostPageProtection.ReadWrite or HostPageProtection.ReadExecute or
                HostPageProtection.ReadWriteExecute or HostPageProtection.ExecuteWriteCopy,
            GuestPageProtection.Write => region.Protection is HostPageProtection.ReadWrite or
                HostPageProtection.ReadWriteExecute or HostPageProtection.ExecuteWriteCopy,
            GuestPageProtection.Execute => region.Protection is HostPageProtection.Execute or
                HostPageProtection.ReadExecute or HostPageProtection.ReadWriteExecute or HostPageProtection.ExecuteWriteCopy,
            _ => false,
        };
    }

    public bool TryWriteBacking(ulong address, ReadOnlySpan<byte> data)
    {
        _gate.EnterReadLock();
        try
        {
            return _backedSpace?.TryWriteBacking(address, data) == true;
        }
        finally
        {
            _gate.ExitReadLock();
        }
    }

    public bool TryReadBacking(ulong address, Span<byte> data)
    {
        _gate.EnterReadLock();
        try
        {
            return _backedSpace?.TryReadBacking(address, data) == true;
        }
        finally
        {
            _gate.ExitReadLock();
        }
    }

    public object? BackingAliasSnapshot => _backedSpace?.AliasSnapshot;

    public void StartBackingAliasTrim() => _backedSpace?.StartAliasTrim();

    public bool TryEnterBackingAliasAccess() => !_disposed && _backedSpace is { } backed && backed.TryEnterAliasAccess();

    public void ExitBackingAliasAccess() => _backedSpace?.ExitAliasAccess();

    public bool TryEnterBackingAliasAccess(out int lease)
    {
        lease = 0;
        return !_disposed && _backedSpace is { } backed && backed.TryEnterAliasAccess(out lease);
    }

    public void ExitBackingAliasAccess(int lease) => _backedSpace?.ExitAliasAccess(lease);

    public bool TryResolveBackingAlias(ulong address, ulong size, out ulong alias)
    {
        alias = 0;
        return !_disposed && _backedSpace is { } backed && backed.TryResolveAlias(address, size, out alias);
    }

    private bool HasBackingOwner() => !_disposed && _backedSpace != null;

    // A span may cross adjacent view records; the owner validates full coverage.
    private bool IsBackedSpan(MemoryRegion? region, ulong address, ulong size)
    {
        if (_backedSpace == null || size == 0)
        {
            return false;
        }

        return region?.IsBackedView ?? FindRegion(address, 1)?.IsBackedView == true;
    }

    private void NotifyBackedWriteWatch(ulong address, ulong length)
    {
        if (!GuestWriteWatch.Armed)
        {
            return;
        }

        Span<byte> bytes = stackalloc byte[4096];
        for (ulong done = 0; done < length;)
        {
            var count = (int)Math.Min((ulong)bytes.Length, length - done);
            if (!_backedSpace!.TryReadBacking(address + done, bytes[..count]))
            {
                return;
            }

            GuestWriteWatch.Check(address + done, bytes[..count]);
            done += (ulong)count;
        }
    }

    // One side is private memory; move it in bounded pieces without a full-size buffer.
    private bool CopyThroughStaging(ulong destinationAddress, ulong sourceAddress, ulong length)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            for (ulong done = 0; done < length;)
            {
                var count = (int)Math.Min((ulong)buffer.Length, length - done);
                var piece = buffer.AsSpan(0, count);
                if (!TryRead(sourceAddress + done, piece) || !TryWrite(destinationAddress + done, piece))
                {
                    return false;
                }

                done += (ulong)count;
            }

            return true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public bool TryHoldRange(ulong address, ulong size)
    {
        if (address == 0 || size == 0 || size > ulong.MaxValue - address ||
            address % GuestMemoryLayout.GuestPage != 0 || size % GuestMemoryLayout.GuestPage != 0)
        {
            return false;
        }

        _gate.EnterWriteLock();
        try
        {
            return HasBackingOwner() && TryReserveBackingRange(address, size);
        }
        finally
        {
            _gate.ExitWriteLock();
        }
    }

    private bool TryReserveBackingRange(ulong address, ulong size)
    {
        return _backedSpace!.TryReserveFreeRange(address, size);
    }

    internal void HoldLowFixedAddresses() => _backedSpace!.HoldLowFixedAddresses();

    public bool PrepareForNativeGpuInterop(ulong apertureAddress, ulong apertureSize)
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        _gate.EnterWriteLock();
        try
        {
            if (!HasBackingOwner())
            {
                return false;
            }

            return _backedSpace!.EnableNativeGpuInterop(apertureAddress, apertureSize);
        }
        finally
        {
            _gate.ExitWriteLock();
        }
    }

    public bool TryHoldRangeAtOrAbove(ulong searchStart, ulong size, ulong alignment, out ulong address)
        => TrySelectBackingRange(searchStart, size, alignment, false, out address);

    public bool TryHoldAvailableRange(ulong searchStart, ulong size, ulong alignment, out ulong address)
        => TrySelectBackingRange(searchStart, size, alignment, true, out address);

    private bool TrySelectBackingRange(ulong searchStart, ulong size, ulong alignment,
        bool preferOwnedReservation, out ulong address)
    {
        using var searchProfile = GuestMemoryProfile.Measure(GuestMemoryProfile.Operation.ReservationAddressSearch);
        address = 0;
        const ulong limit = 0x0000_00FC_0000_0000;
        if (size == 0 || size % GuestMemoryLayout.GuestPage != 0 || size >= limit)
        {
            return false;
        }

        alignment = Math.Max(alignment, GuestMemoryLayout.GuestPage);
        if (alignment % GuestMemoryLayout.GuestPage != 0)
        {
            return false;
        }

        var lockStarted = GuestMemoryProfile.GetTimestamp();
        _gate.EnterWriteLock();
        var selectionStarted = GuestMemoryProfile.GetTimestamp();
        try
        {
            if (!HasBackingOwner())
            {
                return false;
            }

            var start = Math.Max(searchStart, GuestMemoryLayout.GuestPage);
            var reservedCandidate = _backedSpace!.FindFreeAddress(start, limit, size, alignment);
            if (preferOwnedReservation && reservedCandidate != 0)
            {
                address = reservedCandidate;
                return true;
            }

            while (start < limit && size <= limit - start)
            {
                var padding = (alignment - start % alignment) % alignment;
                if (padding > limit - start || size > limit - start - padding)
                {
                    break;
                }

                var candidate = _allocationGaps.Find(start + padding, size, alignment, limit);
                if (candidate == 0)
                    break;
                if (reservedCandidate != 0 && candidate >= reservedCandidate)
                {
                    address = reservedCandidate;
                    return true;
                }
                if (TryReserveBackingRange(candidate, size))
                {
                    address = candidate;
                    return true;
                }

                // POSIX cannot query foreign host mappings. The free ranges were
                // reserved at startup, so a failed candidate means the gap is taken.
                if (!OperatingSystem.IsWindows() && reservedCandidate != 0)
                {
                    address = reservedCandidate;
                    return true;
                }

                start = candidate + GuestMemoryLayout.GuestPage;
                if (OperatingSystem.IsWindows() && TryQueryReservationAllocation(candidate, out var allocation) &&
                    allocation.Address <= candidate && allocation.Size > candidate - allocation.Address &&
                    allocation.Address < limit && allocation.Size <= limit - allocation.Address)
                {
                    start = Math.Max(start, allocation.Address + allocation.Size);
                    continue;
                }
                if (OperatingSystem.IsWindows() && QueryReservationAddress(candidate, out var info) &&
                    info.BaseAddress <= candidate && info.BaseAddress < limit &&
                    info.RegionSize <= limit - info.BaseAddress)
                {
                    var regionEnd = info.BaseAddress + info.RegionSize;
                    if (regionEnd > candidate &&
                        (info.State != HostRegionState.Free || size > regionEnd - candidate))
                    {
                        start = Math.Max(start, regionEnd);
                    }
                }
            }

            address = reservedCandidate;
            return address != 0;
        }
        finally
        {
            var selectionFinished = GuestMemoryProfile.GetTimestamp();
            _gate.ExitWriteLock();
            GuestMemoryProfile.RecordInterval(GuestMemoryProfile.Operation.ReservationWriteLockAcquisition,
                lockStarted, selectionStarted);
            GuestMemoryProfile.RecordInterval(GuestMemoryProfile.Operation.ReservationLockedSelection,
                selectionStarted, selectionFinished);
        }
    }

    private bool QueryReservationAddress(ulong address, out HostRegionInfo info)
    {
        using var queryProfile = GuestMemoryProfile.Measure(GuestMemoryProfile.Operation.ReservationHostQuery);
        return _hostMemory.Query(address, out info);
    }

    private bool TryQueryReservationAllocation(ulong address, out HostAddressRange range)
    {
        using var queryProfile = GuestMemoryProfile.Measure(GuestMemoryProfile.Operation.ReservationHostQuery);
        return _hostMemory.TryQueryAllocation(address, out range);
    }

    public bool TryMapBacked(ulong address, ulong size, ulong backingOffset,
        GuestPageProtection protection, out HostViewFailure failure)
    {
        failure = HostViewFailure.AddressUnavailable;
        // Keeps other changes out. The host call takes a while, and the region is listed after it, so the readers can go on.
        using (GuestMemoryProfile.Measure(GuestMemoryProfile.Operation.VirtualMapWriteLockAcquisition))
            _gate.EnterUpgradeableReadLock();
        try
        {
            bool held;
            using (GuestMemoryProfile.Measure(GuestMemoryProfile.Operation.VirtualMapHoldRange))
                held = TryHoldRange(address, size);
            if (!held)
            {
                return false;
            }

            if (!_backedSpace!.MapShared(address, size, backingOffset, ResolveProtection(protection), out failure))
            {
                return false;
            }

            using var publicationProfile = GuestMemoryProfile.Measure(GuestMemoryProfile.Operation.VirtualMapBookkeeping);
            var executable = (protection & GuestPageProtection.Execute) != 0;
            _gate.EnterWriteLock();
            try
            {
                InsertRegionSorted(new MemoryRegion
                {
                    VirtualAddress = address,
                    Size = size,
                    IsExecutable = executable,
                    IsBackedView = true,
                    Protection = executable ? HostMemory.PAGE_EXECUTE_READWRITE : HostMemory.PAGE_READWRITE,
                });
                Interlocked.Increment(ref _mappingGeneration);
            }
            finally
            {
                _gate.ExitWriteLock();
            }

            return true;
        }
        finally
        {
            _gate.ExitUpgradeableReadLock();
        }
    }

    public bool TryUnmapBacked(ulong address, ulong size)
    {
        if (_backedSpace is not { } space)
        {
            return false;
        }

        List<(ulong Address, byte[] Bytes)>? unseen = null;
        // Keeps other changes out.
        using (GuestMemoryProfile.Measure(GuestMemoryProfile.Operation.VirtualUnmapWriteLockAcquisition))
            _gate.EnterUpgradeableReadLock();
        try
        {
            List<MemoryRegion> removed;
            _gate.EnterWriteLock();
            try
            {
                // The rest of a cut view is mapped again, and no reader may come in between.
                if (!space.IsWholeViews(address, size))
                {
                    var unmapped = space.UnmapShared(address, size);
                    unseen = space.TakeUnseenStores();
                    if (unmapped) _ = RemoveBackedRegions(address, size);
                    return unmapped;
                }

                removed = RemoveBackedRegions(address, size);
            }
            finally
            {
                _gate.ExitWriteLock();
            }

            // The readers of the range have ended, and later ones do not find it. The others go on: the host call takes a while.
            if (space.UnmapShared(address, size))
            {
                return true;
            }

            _gate.EnterWriteLock();
            try
            {
                foreach (var region in removed) InsertRegionSorted(region);
                Interlocked.Increment(ref _mappingGeneration);
            }
            finally
            {
                _gate.ExitWriteLock();
            }

            return false;
        }
        finally
        {
            _gate.ExitUpgradeableReadLock();
            GuestGpuMemoryHook.NoteUnseenStores(unseen);
        }
    }

    // Returns the parts it took off the list.
    private List<MemoryRegion> RemoveBackedRegions(ulong address, ulong size)
    {
        using var bookkeepingProfile = GuestMemoryProfile.Measure(GuestMemoryProfile.Operation.VirtualUnmapBookkeeping);
        var removed = new List<MemoryRegion>();
        var end = address + size;
        var searchStart = 0;
        var searchEnd = _regions.Count;
        while (searchStart < searchEnd)
        {
            var middle = searchStart + (searchEnd - searchStart) / 2;
            if (_regions[middle].VirtualAddress < end)
                searchStart = middle + 1;
            else
                searchEnd = middle;
        }

        // Reverse order keeps earlier indices valid when a region is split.
        for (var index = searchStart - 1; index >= 0; index--)
        {
            var region = _regions[index];
            var oldEnd = region.VirtualAddress + region.Size;
            if (oldEnd <= address)
                break;
            if (!region.IsBackedView)
                continue;
            _allocationGaps.Remove(region.VirtualAddress);
            _regions.RemoveAt(index);
            removed.Add(Part(Math.Max(address, region.VirtualAddress), Math.Min(end, oldEnd)));
            if (region.VirtualAddress < address) InsertRegionSorted(Part(region.VirtualAddress, address));
            if (end < oldEnd) InsertRegionSorted(Part(end, oldEnd));

            MemoryRegion Part(ulong start, ulong stop) => new()
            {
                VirtualAddress = start,
                Size = stop - start,
                IsBackedView = true,
                IsExecutable = region.IsExecutable,
                Protection = region.Protection,
            };
        }

        Interlocked.Increment(ref _mappingGeneration);
        return removed;
    }

    public bool TryAllowExecute(ulong address, ulong size)
    {
        if (size == 0 || size > ulong.MaxValue - address)
        {
            return false;
        }

        _gate.EnterWriteLock();
        try
        {
            if (_backedSpace is null)
            {
                return true;
            }

            var end = address + size;
            var searchStart = 0;
            var searchEnd = _regions.Count;
            while (searchStart < searchEnd)
            {
                var middle = searchStart + (searchEnd - searchStart) / 2;
                if (_regions[middle].VirtualAddress <= address)
                    searchStart = middle + 1;
                else
                    searchEnd = middle;
            }

            for (var index = Math.Max(0, searchStart - 1); index < _regions.Count; index++)
            {
                var region = _regions[index];
                if (region.VirtualAddress >= end)
                    break;
                if (!region.IsBackedView || region.IsExecutable ||
                    region.VirtualAddress + region.Size <= address)
                    continue;
                if (!_backedSpace.TryAllowExecute(region.VirtualAddress, region.Size))
                    return false;
                region.IsExecutable = true;
                region.Protection = HostMemory.PAGE_EXECUTE_READWRITE;
            }

            return true;
        }
        finally
        {
            var unseen = _backedSpace?.TakeUnseenStores();
            _gate.ExitWriteLock();
            GuestGpuMemoryHook.NoteUnseenStores(unseen);
        }
    }

    public bool TryClearBacking(ulong offset, ulong size)
    {
        _gate.EnterWriteLock();
        try
        {
            return HasBackingOwner() && _backedSpace!.TryClearBacking(offset, size);
        }
        finally
        {
            _gate.ExitWriteLock();
        }
    }

    public bool TryProtect(ulong address, ulong size, GuestPageProtection protection)
    {
        if (GuestGpuMemoryHook.Traces(address, size))
            GuestGpuMemoryHook.Trace(address, size, $"address-space-protect access={protection}");
        if (size == 0 || size > ulong.MaxValue - address)
        {
            return false;
        }

        var access = ResolveProtection(protection);
        // A range of backed views needs no other region. The owner's address locks keep its views and order this change
        // with a mapping change, as the gate would.
        if (_backedSpace is { } backed && !_disposed && backed.IsBackedWithoutLock(address, size))
        {
            return backed.SetTransientAccess(address, size, access);
        }

        using (GpuMemoryAccessProfile.MeasureAddressSpaceProtectionWait()) _gate.EnterReadLock();
        try
        {
            if (_backedSpace is not null && !_backedSpace.SetTransientAccess(address, size, access))
            {
                return false;
            }

            var end = address + size;
            var searchStart = 0;
            var searchEnd = _regions.Count;
            while (searchStart < searchEnd)
            {
                var middle = searchStart + (searchEnd - searchStart) / 2;
                if (_regions[middle].VirtualAddress <= address)
                    searchStart = middle + 1;
                else
                    searchEnd = middle;
            }

            // Regions do not overlap. Only the preceding region can contain the start.
            for (var index = Math.Max(0, searchStart - 1); index < _regions.Count; index++)
            {
                var region = _regions[index];
                if (region.VirtualAddress >= end)
                {
                    break;
                }

                if (region.IsBackedView)
                {
                    continue;
                }

                var cursor = Math.Max(address, region.VirtualAddress);
                var stop = Math.Min(end, region.VirtualAddress + region.Size);
                while (cursor < stop)
                {
                    if (!_hostMemory.Query(cursor, out var info))
                    {
                        return false;
                    }

                    var segmentEnd = Math.Min(stop, info.BaseAddress + info.RegionSize);
                    if (segmentEnd <= cursor)
                    {
                        return false;
                    }

                    if (info.State == HostRegionState.Committed)
                    {
                        using var profile = GpuMemoryAccessProfile.MeasureHostProtectionCall(segmentEnd - cursor);
                        if (!_hostMemory.Protect(cursor, segmentEnd - cursor, access, out _)) return false;
                    }

                    cursor = segmentEnd;
                }
            }

            return true;
        }
        finally
        {
            _gate.ExitReadLock();
        }
    }

    public bool TryEnsureRangeCommitted(ulong address, ulong size)
    {
        if (size == 0 || ulong.MaxValue - address < size - 1)
        {
            return false;
        }

        _gate.EnterReadLock();
        try
        {
            var region = FindRegion(address, size);
            if (region is null || !EnsureRangeCommitted(address, size, region))
            {
                return false;
            }

            if (region.IsReservedOnly)
            {
                TraceVmem(
                    $"Committed mapped guest range: 0x{address:X16} - 0x{address + size:X16} ({size} bytes)");
            }

            return true;
        }
        finally
        {
            _gate.ExitReadLock();
        }
    }

    // Reproduces the decomposition KernelMemoryCompatExports.ResolveHostProtection
    // performed before this seam existed; the Windows backend maps each case back
    // to the identical PAGE_* value.
    private static HostPageProtection ResolveProtection(GuestPageProtection protection)
    {
        var read = (protection & GuestPageProtection.Read) != 0;
        var write = (protection & GuestPageProtection.Write) != 0;
        var execute = (protection & GuestPageProtection.Execute) != 0;

        if (execute)
        {
            return write
                ? HostPageProtection.ReadWriteExecute
                : read
                    ? HostPageProtection.ReadExecute
                    : HostPageProtection.Execute;
        }

        return write
            ? HostPageProtection.ReadWrite
            : read
                ? HostPageProtection.ReadOnly
                : HostPageProtection.NoAccess;
    }

    public void Clear()
    {
        lock (_guestAllocationGate)
        {
            if (_disposed)
                return;
            _gate.EnterWriteLock();
            try
            {
                lock (_fixedAllocationGate)
                {
                    var freedBases = new HashSet<ulong>();
                    foreach (var region in _regions)
                    {
                        if (!region.IsBackedView && freedBases.Add(region.VirtualAddress))
                        {
                            if (_ownsStartupAddressReservations &&
                                WindowsGuestAddressReservation.ContainsImageRange(region.VirtualAddress, region.Size))
                                continue;
                            _hostMemory.Free(region.VirtualAddress);
                        }
                    }

                    foreach (var reservationBase in _fixedGranuleReservationBases)
                    {
                        if (_ownsStartupAddressReservations && reservationBase == WindowsGuestAddressReservation.ImageStart)
                            continue;
                        if (freedBases.Add(reservationBase))
                        {
                            _hostMemory.Free(reservationBase);
                        }
                    }

                    if (_ownsStartupAddressReservations)
                        WindowsGuestAddressReservation.DecommitImageRange(
                            WindowsGuestAddressReservation.ImageStart, WindowsGuestAddressReservation.ImageSize);
                    _fixedGranuleReservationBases.Clear();
                    if (_ownsStartupAddressReservations)
                        _fixedGranuleReservationBases.Add(WindowsGuestAddressReservation.ImageStart);
                    _backedSpace?.ReleaseAddressRanges();
                    _regions.Clear();
                    _allocationGaps.Clear();
                    _pageProtections.Clear();
                    lock (_allocationSearchHintGate)
                    {
                        _allocationSearchHints.Clear();
                    }
                    Interlocked.Increment(ref _mappingGeneration);
                }
            }
            finally
            {
                _gate.ExitWriteLock();
            }

            _guestAllocationArenaBase = 0;
            _guestAllocationFreeRanges.Clear();
            _guestAllocations.Clear();
        }
    }

    public void Map(ulong virtualAddress, ulong memorySize, ulong fileOffset, ReadOnlySpan<byte> fileData, ProgramHeaderFlags protection)
    {
        if (memorySize == 0)
            throw new ArgumentOutOfRangeException(nameof(memorySize));

        if ((ulong)fileData.Length > memorySize)
            throw new ArgumentOutOfRangeException(nameof(fileData), "File size cannot exceed memory size");

        var mapStart = AlignDown(virtualAddress, PageSize);
        var segmentEnd = checked(virtualAddress + memorySize);
        var mapEnd = AlignUp(segmentEnd, PageSize);
        var mapSize = checked(mapEnd - mapStart);
        var runs = new List<(ulong Start, ulong Size, ProgramHeaderFlags Flags)>();

        _gate.EnterWriteLock();
        try
        {
            var existingRegion = FindRegion(mapStart, mapSize);
            if (existingRegion == null)
            {
                var isExecutable = (protection & ProgramHeaderFlags.Execute) != 0;
                AllocateAt(mapStart, mapSize, isExecutable, allowAlternative: false);
            }

            var stageProtection = (protection & ProgramHeaderFlags.Execute) != 0
                ? ProgramHeaderFlags.Read | ProgramHeaderFlags.Write | ProgramHeaderFlags.Execute
                : ProgramHeaderFlags.Read | ProgramHeaderFlags.Write;
            SetProtection(mapStart, mapSize, stageProtection);

            if (!fileData.IsEmpty)
            {
                var destPtr = (void*)virtualAddress;
                fixed (byte* srcPtr = fileData)
                {
                    Buffer.MemoryCopy(srcPtr, destPtr, (nuint)memorySize, (nuint)fileData.Length);
                }
            }

            var zeroFillSize = memorySize - (ulong)fileData.Length;
            if (zeroFillSize != 0)
            {
                NativeMemory.Clear((void*)(virtualAddress + (ulong)fileData.Length), (nuint)zeroFillSize);
            }

            ApplySegmentProtection(mapStart, mapEnd, protection, runs);

            TraceVmem($"Mapped segment: 0x{virtualAddress:X16} - 0x{virtualAddress + memorySize:X16} (file: {fileData.Length} bytes, prot: {protection})");
        }
        finally
        {
            _gate.ExitWriteLock();
        }

        GuestGpuMemoryHook.NoteUnmapped(mapStart, mapSize);
        foreach (var (start, size, flags) in runs)
        {
            GuestGpuMemoryHook.NoteMapped(start, size, GuestProtection(flags));
        }
    }

    private static GuestPageProtection GuestProtection(ProgramHeaderFlags flags) =>
        ((flags & ProgramHeaderFlags.Read) != 0 ? GuestPageProtection.Read : 0) |
        ((flags & ProgramHeaderFlags.Write) != 0 ? GuestPageProtection.Write : 0) |
        ((flags & ProgramHeaderFlags.Execute) != 0 ? GuestPageProtection.Execute : 0);

    // Pages keep the union of every segment mapped over them; runs report that merged protection.
    private void ApplySegmentProtection(ulong mapStart, ulong mapEnd, ProgramHeaderFlags flags, List<(ulong Start, ulong Size, ProgramHeaderFlags Flags)> runs)
    {
        var runStart = mapStart;
        var runFlags = ProgramHeaderFlags.None;
        var hasRun = false;

        for (var pageAddress = mapStart; pageAddress < mapEnd; pageAddress += PageSize)
        {
            _pageProtections.TryGetValue(pageAddress, out var existingFlags);
            var mergedFlags = existingFlags | flags;
            _pageProtections[pageAddress] = mergedFlags;

            if (!hasRun)
            {
                runStart = pageAddress;
                runFlags = mergedFlags;
                hasRun = true;
            }
            else if (mergedFlags != runFlags)
            {
                SetProtection(runStart, pageAddress - runStart, runFlags);
                runs.Add((runStart, pageAddress - runStart, runFlags));
                runStart = pageAddress;
                runFlags = mergedFlags;
            }
        }

        if (hasRun)
        {
            SetProtection(runStart, mapEnd - runStart, runFlags);
            runs.Add((runStart, mapEnd - runStart, runFlags));
        }
    }

    private void SetProtection(ulong address, ulong size, ProgramHeaderFlags flags)
    {
        HostPageProtection protection;

        if (flags == ProgramHeaderFlags.None)
        {
            protection = HostPageProtection.NoAccess;
        }
        else if ((flags & ProgramHeaderFlags.Execute) != 0)
        {
            protection = (flags & ProgramHeaderFlags.Write) != 0
                ? HostPageProtection.ReadWriteExecute
                : HostPageProtection.ReadExecute;
        }
        else if ((flags & ProgramHeaderFlags.Write) != 0)
        {
            protection = HostPageProtection.ReadWrite;
        }
        else
        {
            protection = HostPageProtection.ReadOnly;
        }

        if (!_hostMemory.Protect(address, size, protection, out _))
        {
            throw new InvalidOperationException($"Failed to set memory protection at 0x{address:X16}");
        }

        if ((flags & ProgramHeaderFlags.Execute) != 0)
        {
            _hostMemory.FlushInstructionCache(address, size);
        }
    }

    public string DescribeReadRange(ulong address, ulong size)
    {
        if (size == 0 || size > ulong.MaxValue - address)
        {
            return "The diagnostic memory range is invalid.";
        }

        _gate.EnterReadLock();
        try
        {
            var lines = new List<string>();
            var end = address + size;
            var cursor = address;
            while (cursor < end && lines.Count < 32)
            {
                var region = FindRegion(cursor, 1);
                var stop = end;
                if (region is not null)
                {
                    stop = Math.Min(stop, region.VirtualAddress + region.Size);
                }
                else
                {
                    foreach (var next in _regions)
                    {
                        if (next.VirtualAddress > cursor)
                        {
                            stop = Math.Min(stop, next.VirtualAddress);
                            break;
                        }
                    }
                }

                var host = "unknown";
                if (_hostMemory.Query(cursor, out var info))
                {
                    var hostEnd = info.RegionSize > ulong.MaxValue - info.BaseAddress
                        ? ulong.MaxValue : info.BaseAddress + info.RegionSize;
                    stop = Math.Min(stop, hostEnd);
                    host = $"{info.State}/0x{info.RawProtection:X}";
                }

                if (stop <= cursor) break;
                var kind = region is null ? "unmapped" : region.IsBackedView ? "backed" : "private";
                var backing = _backedSpace?.IsBacked(cursor, stop - cursor) == true;
                lines.Add($"range=0x{cursor:X16}..0x{stop:X16} guest={kind} backing={backing} host={host}");
                cursor = stop;
            }

            if (cursor < end) lines.Add($"remaining=0x{cursor:X16}..0x{end:X16}");
            return string.Join(Environment.NewLine, lines);
        }
        finally
        {
            _gate.ExitReadLock();
        }
    }

    public IReadOnlyList<VirtualMemoryRegion> SnapshotRegions()
    {
        _gate.EnterReadLock();
        try
        {
            var snapshot = new VirtualMemoryRegion[_regions.Count];
            for (var i = 0; i < _regions.Count; i++)
            {
                var r = _regions[i];
                snapshot[i] = new VirtualMemoryRegion(
                    r.VirtualAddress,
                    r.Size,
                    0,
                    r.Size,
                    r.IsExecutable ? ProgramHeaderFlags.Execute | ProgramHeaderFlags.Read : ProgramHeaderFlags.Read);
            }
            return snapshot;
        }
        finally
        {
            _gate.ExitReadLock();
        }
    }

    public bool TryRead(ulong virtualAddress, Span<byte> destination)
    {
        // Backed guest memory is the shared backing itself, and the backing's view table
        // is readable without a lock; only other memory needs _gate to find its region.
        // Descriptor evaluation alone reads guest words ~40 at a time per draw here.
        if (!destination.IsEmpty && _backedSpace is { } backed && !_disposed &&
            backed.TryReadSingleView(virtualAddress, destination))
        {
            return true;
        }

        var requiresExclusiveAccess = false;
        _gate.EnterReadLock();
        try
        {
            var region = FindRegion(virtualAddress, (ulong)destination.Length);
            if (IsBackedSpan(region, virtualAddress, (ulong)destination.Length))
            {
                return _backedSpace!.TryReadBacking(virtualAddress, destination);
            }

            if (region is not null &&
                TryResolveRegionOffset(
                    virtualAddress,
                    (ulong)destination.Length,
                    region,
                    out var offset))
            {
                var srcPtr = (void*)(region.VirtualAddress + offset);
                if (destination.IsEmpty)
                {
                    return true;
                }

                if (region.IsReservedOnly)
                {
                    if (!EnsureRangeCommitted((ulong)srcPtr, (ulong)destination.Length, region))
                    {
                        return false;
                    }
                }

                if (!CanReadWithoutProtectionChange((ulong)srcPtr, (ulong)destination.Length, region))
                {
                    requiresExclusiveAccess = true;
                }
                else
                {
                    fixed (byte* destPtr = destination)
                    {
                        Buffer.MemoryCopy(srcPtr, destPtr, (nuint)destination.Length, (nuint)destination.Length);
                    }

                    return true;
                }
            }
        }
        finally
        {
            _gate.ExitReadLock();
        }

        if (!requiresExclusiveAccess)
        {
            return false;
        }

        _gate.EnterWriteLock();
        try
        {
            return TryReadExclusive(virtualAddress, destination);
        }
        finally
        {
            _gate.ExitWriteLock();
        }
    }

    public bool TryScanCString(ulong address, byte needle, bool findLast, ulong maxLength, out ulong match)
    {
        match = 0;
        _gate.EnterReadLock();
        try
        {
            // Scan page by page in place, with the same region and protection
            // checks TryRead applies before its copy. Anything TryRead would
            // handle specially (backed views, lazy commit, protection changes)
            // is left to the caller's copying path.
            ulong offset = 0;
            while (offset < maxLength)
            {
                var current = address + offset;
                if (current < address)
                {
                    return false;
                }

                var length = Math.Min(PageSize - (current & (PageSize - 1)), maxLength - offset);
                var region = FindRegion(current, length);
                if (region is null ||
                    region.IsReservedOnly ||
                    IsBackedSpan(region, current, length) ||
                    !TryResolveRegionOffset(current, length, region, out var regionOffset))
                {
                    return false;
                }

                var hostAddress = region.VirtualAddress + regionOffset;
                if (!CanReadWithoutProtectionChange(hostAddress, length, region))
                {
                    return false;
                }

                var bytes = new ReadOnlySpan<byte>((void*)hostAddress, (int)length);
                if (!findLast)
                {
                    // One pass that stops at the needle or the terminator,
                    // whichever comes first.
                    var stop = bytes.IndexOfAny(needle, (byte)0);
                    if (stop >= 0)
                    {
                        match = bytes[stop] == needle ? current + (ulong)stop : 0;
                        return true;
                    }

                    offset += length;
                    continue;
                }

                var nulIndex = bytes.IndexOf((byte)0);
                var searched = nulIndex >= 0 ? bytes[..(nulIndex + 1)] : bytes;
                var found = findLast ? searched.LastIndexOf(needle) : searched.IndexOf(needle);
                if (found >= 0)
                {
                    match = current + (ulong)found;
                    if (!findLast)
                    {
                        return true;
                    }
                }

                if (nulIndex >= 0)
                {
                    return true;
                }

                offset += length;
            }

            return true;
        }
        finally
        {
            _gate.ExitReadLock();
        }
    }

    public bool TryCompare(ulong virtualAddress, ReadOnlySpan<byte> expected) =>
        TryCompare(virtualAddress, expected, out var equal) && equal;

    public bool TryCompare(
        ulong virtualAddress,
        ReadOnlySpan<byte> expected,
        out bool equal)
    {
        equal = false;
        _gate.EnterReadLock();
        try
        {
            var region = FindRegion(virtualAddress, (ulong)expected.Length);
            if (IsBackedSpan(region, virtualAddress, (ulong)expected.Length))
            {
                Span<byte> bytes = stackalloc byte[4096];
                for (var compared = 0; compared < expected.Length;)
                {
                    var count = Math.Min(bytes.Length, expected.Length - compared);
                    if (!_backedSpace!.TryReadBacking(virtualAddress + (ulong)compared, bytes[..count]))
                    {
                        return false;
                    }

                    if (!bytes[..count].SequenceEqual(expected.Slice(compared, count)))
                    {
                        return true;
                    }

                    compared += count;
                }

                equal = true;
                return true;
            }

            if (region is null ||
                !TryResolveRegionOffset(
                    virtualAddress,
                    (ulong)expected.Length,
                    region,
                    out var offset))
            {
                return false;
            }

            if (expected.IsEmpty)
            {
                equal = true;
                return true;
            }

            var srcPtr = (void*)(region.VirtualAddress + offset);
            if (region.IsReservedOnly &&
                !EnsureRangeCommitted((ulong)srcPtr, (ulong)expected.Length, region))
            {
                return false;
            }

            if (!CanReadWithoutProtectionChange((ulong)srcPtr, (ulong)expected.Length, region))
            {
                return false;
            }

            equal = new ReadOnlySpan<byte>(srcPtr, expected.Length).SequenceEqual(expected);
            return true;
        }
        finally
        {
            _gate.ExitReadLock();
        }
    }

    public bool TryWrite(ulong virtualAddress, ReadOnlySpan<byte> source)
    {
        // A managed write into a page the guest-image write tracker has
        // protected surfaces as a fatal AccessViolation — the runtime turns
        // SIGSEGV in managed code into an exception before the resumable
        // signal bridge can restore access (native guest stores recover
        // there). Pre-visit the span so tracked pages are unprotected and
        // their owners dirtied before the copy; guest addresses are
        // host-identical, matching the tracker's fault addresses.
        if (!source.IsEmpty && _backedSpace is { } backed && !_disposed)
        {
            using var singleViewWrite = GuestGpuMemoryHook.BeginCpuWrite(virtualAddress, (ulong)source.Length, emulatorWrite: true);
            if (backed.TryWriteSingleView(virtualAddress, source))
            {
                NotifyGuestWriteWatch(virtualAddress, source);
                return true;
            }
        }

        using var write = GuestGpuMemoryHook.BeginCpuWrite(virtualAddress, (ulong)source.Length);
        var written = TryWriteCore(virtualAddress, source);

        // The lease publishes landed bytes before admitting another overlapping GPU claim.
        return written;
    }

    private bool TryWriteCore(ulong virtualAddress, ReadOnlySpan<byte> source)
    {
        var requiresExclusiveAccess = false;
        _gate.EnterReadLock();
        try
        {
            var region = FindRegion(virtualAddress, (ulong)source.Length);
            if (IsBackedSpan(region, virtualAddress, (ulong)source.Length))
            {
                var written = _backedSpace!.TryWriteBacking(virtualAddress, source);
                if (written)
                {
                    NotifyGuestWriteWatch(virtualAddress, source);
                }

                return written;
            }

            if (region is not null &&
                TryResolveRegionOffset(
                    virtualAddress,
                    (ulong)source.Length,
                    region,
                    out var offset))
            {
                var destPtr = (void*)(region.VirtualAddress + offset);
                if (source.IsEmpty)
                {
                    return true;
                }

                if (region.IsReservedOnly)
                {
                    if (!EnsureRangeCommitted((ulong)destPtr, (ulong)source.Length, region))
                    {
                        return false;
                    }
                }

                if (!CanWriteWithoutProtectionChange((ulong)destPtr, (ulong)source.Length, region))
                {
                    requiresExclusiveAccess = true;
                }
                else
                {
                    fixed (byte* srcPtr = source)
                    {
                        Buffer.MemoryCopy(srcPtr, destPtr, (nuint)source.Length, (nuint)source.Length);
                    }

                    NotifyGuestWriteWatch(virtualAddress, source);
                    return true;
                }
            }
        }
        finally
        {
            _gate.ExitReadLock();
        }

        if (!requiresExclusiveAccess)
        {
            return false;
        }

        _gate.EnterWriteLock();
        try
        {
            return TryWriteExclusive(virtualAddress, source);
        }
        finally
        {
            _gate.ExitWriteLock();
        }
    }

    private static void NotifyGuestWriteWatch(ulong virtualAddress, ReadOnlySpan<byte> source)
    {
        if (GuestWriteWatch.Armed)
        {
            GuestWriteWatch.Check(virtualAddress, source);
        }
    }

    public bool TryCopy(ulong destinationAddress, ulong sourceAddress, ulong length)
    {
        if (length == 0)
        {
            return true;
        }
        if (length > int.MaxValue)
        {
            return false;
        }

        if (_backedSpace is { } backed && !_disposed)
        {
            using var singleViewWrite = GuestGpuMemoryHook.BeginCpuWrite(destinationAddress, length, emulatorWrite: true);
            if (backed.TryCopySingleView(destinationAddress, sourceAddress, length))
            {
                NotifyBackedWriteWatch(destinationAddress, length);
                return true;
            }
        }

        bool copied, needsStaging;
        using (GuestGpuMemoryHook.BeginCpuWrite(destinationAddress, length))
        {
            copied = TryCopyCore(destinationAddress, sourceAddress, length, out needsStaging);
        }

        // Staging re-enters TryWrite, whose premark may wait on the GPU. Each piece obtains
        // its own reservation; no outer reservation may span that nested premark.
        return needsStaging ? CopyThroughStaging(destinationAddress, sourceAddress, length) : copied;
    }

    // HostCallTrims.MixedCopyDirect, under the read lock: a copy between the backing and private memory in one call,
    // when the private side resolves, is committed and needs no protection change, as the TryRead or TryWrite of each
    // staging piece would find it. The backing's read or write checks its whole span before it copies a byte, and the
    // write notification is the one TryWrite makes. False leaves both sides untouched, and the caller stages the copy.
    private bool TryCopyMixedDirect(ulong destinationAddress, ulong sourceAddress, ulong length,
        MemoryRegion? sourceRegion, MemoryRegion? destinationRegion, bool sourceBacked)
    {
        var privateAddress = sourceBacked ? destinationAddress : sourceAddress;
        var privateRegion = sourceBacked ? destinationRegion : sourceRegion;
        // Armed watches depend on the ordinary staging pieces' call boundaries and lengths.
        if (GuestWriteWatch.Armed || length > int.MaxValue || privateRegion is null || privateRegion.IsReservedOnly ||
            !TryResolveRegionOffset(privateAddress, length, privateRegion, out var offset))
        {
            return false;
        }

        var pointer = privateRegion.VirtualAddress + offset;
        if (sourceBacked)
        {
            if (!CanWriteWithoutProtectionChange(pointer, length, privateRegion))
            {
                return false;
            }

            var target = new Span<byte>((void*)pointer, (int)length);
            if (!_backedSpace!.TryReadBacking(sourceAddress, target))
            {
                return false;
            }

            NotifyGuestWriteWatch(destinationAddress, target);
            return true;
        }

        if (!CanReadWithoutProtectionChange(pointer, length, privateRegion))
        {
            return false;
        }

        var source = new ReadOnlySpan<byte>((void*)pointer, (int)length);
        if (!_backedSpace!.TryWriteBacking(destinationAddress, source))
        {
            return false;
        }

        NotifyGuestWriteWatch(destinationAddress, source);
        return true;
    }

    private bool TryCopyCore(ulong destinationAddress, ulong sourceAddress, ulong length, out bool needsStaging)
    {
        needsStaging = false;
        _gate.EnterReadLock();
        try
        {
            var sourceRegion = FindRegion(sourceAddress, length);
            var destinationRegion = FindRegion(destinationAddress, length);
            var sourceBacked = IsBackedSpan(sourceRegion, sourceAddress, length);
            var destinationBacked = IsBackedSpan(destinationRegion, destinationAddress, length);
            if (sourceBacked && destinationBacked)
            {
                var copied = _backedSpace!.TryCopyBacking(destinationAddress, sourceAddress, length);
                if (copied)
                {
                    NotifyBackedWriteWatch(destinationAddress, length);
                }

                return copied;
            }

            // The staged path re-enters TryRead/TryWrite, which may need the write lock.
            if (sourceBacked || destinationBacked)
            {
                if (global::SharpEmu.HLE.HostCallTrims.MixedCopyDirect &&
                    TryCopyMixedDirect(destinationAddress, sourceAddress, length, sourceRegion, destinationRegion, sourceBacked))
                {
                    return true;
                }

                goto staged;
            }

            if (sourceRegion is null || destinationRegion is null ||
                !TryResolveRegionOffset(sourceAddress, length, sourceRegion, out var sourceOffset) ||
                !TryResolveRegionOffset(destinationAddress, length, destinationRegion, out var destinationOffset))
            {
                return false;
            }

            var sourcePointer = sourceRegion.VirtualAddress + sourceOffset;
            var destinationPointer = destinationRegion.VirtualAddress + destinationOffset;
            if ((sourceRegion.IsReservedOnly &&
                 !EnsureRangeCommitted(sourcePointer, length, sourceRegion)) ||
                (destinationRegion.IsReservedOnly &&
                 !EnsureRangeCommitted(destinationPointer, length, destinationRegion)) ||
                !CanReadWithoutProtectionChange(sourcePointer, length, sourceRegion) ||
                !CanWriteWithoutProtectionChange(destinationPointer, length, destinationRegion))
            {
                return false;
            }

            // Span.CopyTo has memmove overlap semantics, so this allocation-free
            // path safely serves both libc memcpy and libc memmove.
            new ReadOnlySpan<byte>((void*)sourcePointer, checked((int)length)).CopyTo(
                new Span<byte>((void*)destinationPointer, checked((int)length)));
            NotifyGuestWriteWatch(
                destinationAddress,
                new ReadOnlySpan<byte>((void*)destinationPointer, checked((int)length)));
            return true;
        }
        finally
        {
            _gate.ExitReadLock();
        }

    staged:
        needsStaging = true;
        return false;
    }

    private bool TryReadExclusive(ulong virtualAddress, Span<byte> destination)
    {
        var region = FindRegion(virtualAddress, (ulong)destination.Length);
        if (region is not null &&
            TryResolveRegionOffset(
                virtualAddress,
                (ulong)destination.Length,
                region,
                out var offset))
        {
            var srcPtr = (void*)(region.VirtualAddress + offset);
            if (!EnsureRangeCommitted((ulong)srcPtr, (ulong)destination.Length, region))
            {
                return false;
            }

            if (CanReadWithoutProtectionChange((ulong)srcPtr, (ulong)destination.Length, region))
            {
                fixed (byte* destPtr = destination)
                {
                    Buffer.MemoryCopy(srcPtr, destPtr, (nuint)destination.Length, (nuint)destination.Length);
                }

                return true;
            }

            if (!TryTemporarilyProtectForRead((ulong)srcPtr, (ulong)destination.Length, region, out var touchedPages))
            {
                return false;
            }

            try
            {
                fixed (byte* destPtr = destination)
                {
                    Buffer.MemoryCopy(srcPtr, destPtr, (nuint)destination.Length, (nuint)destination.Length);
                }
            }
            finally
            {
                RestorePageProtections(touchedPages);
            }

            return true;
        }

        return false;
    }

    private bool TryWriteExclusive(ulong virtualAddress, ReadOnlySpan<byte> source)
    {
        var region = FindRegion(virtualAddress, (ulong)source.Length);
        if (region is not null &&
            TryResolveRegionOffset(
                virtualAddress,
                (ulong)source.Length,
                region,
                out var offset))
        {
            var destPtr = (void*)(region.VirtualAddress + offset);
            if (!EnsureRangeCommitted((ulong)destPtr, (ulong)source.Length, region))
            {
                return false;
            }

            if (CanWriteWithoutProtectionChange((ulong)destPtr, (ulong)source.Length, region))
            {
                fixed (byte* srcPtr = source)
                {
                    Buffer.MemoryCopy(srcPtr, destPtr, (nuint)source.Length, (nuint)source.Length);
                }

                NotifyGuestWriteWatch(virtualAddress, source);
                return true;
            }

            var writeProtection = region.IsExecutable
                ? HostPageProtection.ReadWriteExecute
                : HostPageProtection.ReadWrite;
            if (!_hostMemory.Protect((ulong)destPtr, (ulong)source.Length, writeProtection, out var oldProtect))
            {
                return false;
            }

            try
            {
                fixed (byte* srcPtr = source)
                {
                    Buffer.MemoryCopy(srcPtr, destPtr, (nuint)source.Length, (nuint)source.Length);
                }
            }
            finally
            {
                _hostMemory.ProtectRaw((ulong)destPtr, (ulong)source.Length, oldProtect, out _);
                if (IsExecutableProtection(oldProtect))
                {
                    _hostMemory.FlushInstructionCache((ulong)destPtr, (ulong)source.Length);
                }
            }

            NotifyGuestWriteWatch(virtualAddress, source);
            return true;
        }

        return false;
    }

    public bool TryWriteUInt64(ulong virtualAddress, ulong value)
    {
        Span<byte> buffer = stackalloc byte[sizeof(ulong)];
        BitConverter.TryWriteBytes(buffer, value);
        return TryWrite(virtualAddress, buffer);
    }

    public void* GetPointer(ulong virtualAddress)
    {
        _gate.EnterReadLock();
        try
        {
            var region = FindRegion(virtualAddress, 1);
            if (region is null)
            {
                return null;
            }

            // Raw host pointers are walked by native/JIT code without further
            // EnsureRangeCommitted calls. For reserve-only regions, commit a
            // leading working-set chunk from this address so the common case
            // does not immediately AV on the next page.
            if (region.IsReservedOnly)
            {
                var regionEnd = region.VirtualAddress + region.Size;
                var remaining = regionEnd > virtualAddress ? regionEnd - virtualAddress : 0;
                var commitBytes = Math.Min(remaining, LazyReservePrimeChunkBytes);
                if (commitBytes == 0 || !EnsureRangeCommitted(virtualAddress, commitBytes, region))
                {
                    return null;
                }
            }

            return (void*)virtualAddress;
        }
        finally
        {
            _gate.ExitReadLock();
        }
    }

    public bool CanRead(ulong address, ulong size) => size != 0 && (IsBackedRange(address, size) || IsAccessible(address, size));

    public ulong ReadableBytes(ulong address, ulong size)
    {
        if (size == 0) return 0;
        if (_backedSpace is { } backed && !_disposed && backed.IsBackedWithoutLock(address, size)) return size;
        _gate.EnterReadLock();
        try
        {
            var readable = _backedSpace?.BackedBytes(address, size) ?? 0;
            return readable < size && FindRegion(address, 1) is { } region
                ? Math.Max(readable, Math.Min(size, region.VirtualAddress + region.Size - address))
                : readable;
        }
        finally
        {
            _gate.ExitReadLock();
        }
    }

    public bool IsAccessible(ulong virtualAddress, ulong size)
    {
        _gate.EnterReadLock();
        try
        {
            return FindRegion(virtualAddress, size) is not null;
        }
        finally
        {
            _gate.ExitReadLock();
        }
    }

    private MemoryRegion? FindRegion(ulong address, ulong size)
    {
        var low = 0;
        var high = _regions.Count - 1;
        MemoryRegion? candidate = null;
        while (low <= high)
        {
            var middle = low + ((high - low) >> 1);
            var region = _regions[middle];
            if (region.VirtualAddress <= address)
            {
                candidate = region;
                low = middle + 1;
            }
            else
            {
                high = middle - 1;
            }
        }

        return candidate is not null &&
            TryResolveRegionOffset(address, size, candidate, out _)
                ? candidate
                : null;
    }

    private void InsertRegionSorted(MemoryRegion region)
    {
        var low = 0;
        var high = _regions.Count;
        while (low < high)
        {
            var middle = low + ((high - low) >> 1);
            if (_regions[middle].VirtualAddress < region.VirtualAddress)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        if (OperatingSystem.IsWindows() && !region.IsReservedOnly && !region.IsBackedView)
        {
            var previous = low > 0 ? _regions[low - 1] : null;
            var next = low < _regions.Count ? _regions[low] : null;
            var mergePrevious = previous is not null &&
                !previous.IsReservedOnly &&
                !previous.IsBackedView &&
                previous.IsExecutable == region.IsExecutable &&
                previous.Protection == region.Protection &&
                previous.VirtualAddress + previous.Size == region.VirtualAddress;
            var mergeNext = next is not null &&
                !next.IsReservedOnly &&
                !next.IsBackedView &&
                next.IsExecutable == region.IsExecutable &&
                next.Protection == region.Protection &&
                region.VirtualAddress + region.Size == next.VirtualAddress;

            if (mergePrevious && mergeNext)
            {
                previous!.Size += region.Size + next!.Size;
                _allocationGaps.Remove(next.VirtualAddress);
                _allocationGaps.Set(previous.VirtualAddress, previous.Size);
                _regions.RemoveAt(low);
                return;
            }

            if (mergePrevious)
            {
                previous!.Size += region.Size;
                _allocationGaps.Set(previous.VirtualAddress, previous.Size);
                return;
            }

            if (mergeNext)
            {
                _allocationGaps.Remove(next!.VirtualAddress);
                next.VirtualAddress = region.VirtualAddress;
                next.Size += region.Size;
                _allocationGaps.Set(next.VirtualAddress, next.Size);
                return;
            }
        }

        _regions.Insert(low, region);
        _allocationGaps.Set(region.VirtualAddress, region.Size);
    }

    private bool TryGetOverlappingRegionEnd(ulong address, ulong size, out ulong overlapEnd)
    {
        overlapEnd = 0;
        if (size == 0 || ulong.MaxValue - address < size - 1)
        {
            return false;
        }

        var end = address + size;
        _gate.EnterReadLock();
        try
        {
            foreach (var region in _regions)
            {
                var regionEnd = region.VirtualAddress + region.Size;
                if (region.VirtualAddress >= end)
                {
                    break;
                }

                if (regionEnd <= address)
                {
                    continue;
                }

                if (address < regionEnd && region.VirtualAddress < end)
                {
                    overlapEnd = Math.Max(overlapEnd, regionEnd);
                }
            }
        }
        finally
        {
            _gate.ExitReadLock();
        }

        return overlapEnd != 0;
    }

    private ulong GetAllocationSearchCursor(
        ulong desiredAddress,
        ulong requestedCursor,
        ulong alignment,
        bool executable)
    {
        lock (_allocationSearchHintGate)
        {
            var key = (desiredAddress, alignment, executable);
            if (_allocationSearchHints.TryGetValue(key, out var hintedCursor) &&
                hintedCursor > requestedCursor)
            {
                return AlignUp(hintedCursor, alignment);
            }
        }

        return requestedCursor;
    }

    private void UpdateAllocationSearchCursor(
        ulong desiredAddress,
        ulong alignment,
        bool executable,
        ulong nextCursor)
    {
        lock (_allocationSearchHintGate)
        {
            _allocationSearchHints[(desiredAddress, alignment, executable)] = AlignUp(nextCursor, alignment);
        }
    }

    private static bool TryResolveRegionOffset(ulong address, ulong size, MemoryRegion region, out ulong offset)
    {
        offset = 0;
        if (address < region.VirtualAddress)
        {
            return false;
        }

        offset = address - region.VirtualAddress;
        if (offset > region.Size)
        {
            return false;
        }

        if (size > region.Size - offset)
        {
            return false;
        }

        return true;
    }

    private static bool IsExecutableProtection(uint protection)
    {
        return protection is PAGE_EXECUTE or PAGE_EXECUTE_READ or PAGE_EXECUTE_READWRITE or PAGE_EXECUTE_WRITECOPY;
    }

    private bool CanReadWithoutProtectionChange(ulong address, ulong size, MemoryRegion region) =>
        CanAccessWithoutProtectionChange(address, size, region, write: false);

    private bool CanWriteWithoutProtectionChange(ulong address, ulong size, MemoryRegion region) =>
        CanAccessWithoutProtectionChange(address, size, region, write: true);

    private bool CanAccessWithoutProtectionChange(ulong address, ulong size, MemoryRegion region, bool write)
    {
        var startPage = AlignDown(address, PageSize);
        var endPage = AlignUp(address + size, PageSize);
        for (var pageAddress = startPage; pageAddress < endPage; pageAddress += PageSize)
        {
            if (_pageProtections.TryGetValue(pageAddress, out var flags))
            {
                if (write ? (flags & ProgramHeaderFlags.Write) == 0 : (flags & ProgramHeaderFlags.Read) == 0)
                {
                    return false;
                }
            }
            else if (write ? !IsWritableProtection(region.Protection) : !IsReadableProtection(region.Protection))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsReadableProtection(uint protection)
    {
        return protection is PAGE_READONLY or PAGE_READWRITE or PAGE_EXECUTE_READ or PAGE_EXECUTE_READWRITE;
    }

    private static bool IsWritableProtection(uint protection)
    {
        return protection is PAGE_READWRITE or PAGE_EXECUTE_READWRITE;
    }

    private static HostPageProtection GetCommitProtection(MemoryRegion region)
    {
        return region.IsExecutable ? HostPageProtection.ReadWriteExecute : HostPageProtection.ReadWrite;
    }

    private bool EnsureRangeCommitted(ulong address, ulong size, MemoryRegion region)
    {
        if (size == 0 || !region.IsReservedOnly)
        {
            return true;
        }

        var startPage = AlignDown(address, PageSize);
        var endPage = AlignUp(address + size, PageSize);
        var mappingGeneration = Volatile.Read(ref _mappingGeneration);
        var committedRangeCache = _committedRangeCache ??= new CommittedRangeCache();
        if (committedRangeCache.Contains(this, mappingGeneration, startPage, endPage))
        {
            return true;
        }
        var commitProtection = GetCommitProtection(region);

        var pageAddress = startPage;
        while (pageAddress < endPage)
        {
            if (!_hostMemory.Query(pageAddress, out var info))
            {
                return false;
            }

            var queriedEnd = info.RegionSize > ulong.MaxValue - info.BaseAddress
                ? ulong.MaxValue
                : info.BaseAddress + info.RegionSize;
            var rangeEnd = Math.Min(endPage, queriedEnd);
            if (rangeEnd <= pageAddress)
            {
                return false;
            }

            if (info.State == HostRegionState.Committed)
            {
                // The host query proved this whole range is committed. Retain
                // that result instead of caching only the caller's small span.
                CacheCommittedRange(info.BaseAddress, queriedEnd, mappingGeneration);
                pageAddress = rangeEnd;
                continue;
            }

            if (info.State != HostRegionState.Reserved)
            {
                return false;
            }

            var commitSize = rangeEnd - pageAddress;
            if (!_hostMemory.Commit(pageAddress, commitSize, commitProtection))
            {
                return false;
            }

            CacheCommittedRange(pageAddress, rangeEnd, mappingGeneration);
            pageAddress = rangeEnd;
        }

        CacheCommittedRange(startPage, endPage, mappingGeneration);
        return true;
    }

    private void CacheCommittedRange(ulong startPage, ulong endPage, long mappingGeneration)
    {
        (_committedRangeCache ??= new CommittedRangeCache()).Add(
            this,
            mappingGeneration,
            startPage,
            endPage);
    }

    private bool TryTemporarilyProtectForRead(
        ulong address,
        ulong size,
        MemoryRegion region,
        out List<(ulong Address, uint Protection)> touchedPages)
    {
        touchedPages = new List<(ulong Address, uint Protection)>();

        var startPage = AlignDown(address, PageSize);
        var endPage = AlignUp(address + size, PageSize);
        var temporaryProtection = region.IsExecutable ? HostPageProtection.ReadWriteExecute : HostPageProtection.ReadWrite;

        for (var pageAddress = startPage; pageAddress < endPage; pageAddress += PageSize)
        {
            if (!_hostMemory.Protect(pageAddress, PageSize, temporaryProtection, out var oldProtection))
            {
                RestorePageProtections(touchedPages);
                touchedPages.Clear();
                return false;
            }

            touchedPages.Add((pageAddress, oldProtection));
        }

        return true;
    }

    private void RestorePageProtections(List<(ulong Address, uint Protection)> touchedPages)
    {
        foreach (var (pageAddress, protection) in touchedPages)
        {
            _hostMemory.ProtectRaw(pageAddress, PageSize, protection, out _);
        }
    }

    private static ulong AlignDown(ulong value, ulong alignment)
    {
        var mask = alignment - 1;
        return value & ~mask;
    }

    private static ulong AlignUp(ulong value, ulong alignment)
    {
        var mask = alignment - 1;
        return checked((value + mask) & ~mask);
    }

    private static ulong ResolveLazyReservePrimeBytes()
    {
        var configured = Environment.GetEnvironmentVariable("SHARPEMU_LAZY_RESERVE_PRIME_MB");
        if (ulong.TryParse(configured, out var megabytes))
        {
            return megabytes == 0
                ? 0
                : checked(Math.Min(megabytes, 4096UL) * 1024UL * 1024UL);
        }

        return DefaultLazyReservePrimeBytes;
    }

    private static void TraceVmem(string message)
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("SHARPEMU_LOG_VMEM"), "1", StringComparison.Ordinal))
        {
            return;
        }

        Log.Debug(message);
    }

    public void Dispose()
    {
        if (!_disposed)
        {
            Clear();
            _backedSpace?.Dispose();
            _backedSpace = null;
            if (_ownsStartupAddressReservations && !_hostMemory.Free(WindowsGuestAddressReservation.ImageStart))
                throw new InvalidOperationException("Could not release the startup guest image reservation.");
            _disposed = true;
        }
    }

    private class MemoryRegion
    {
        public ulong VirtualAddress { get; set; }
        public ulong Size { get; set; }
        public bool IsExecutable { get; set; }
        public bool IsReservedOnly { get; set; }
        public bool IsBackedView { get; set; }
        public uint Protection { get; set; }
    }

}
