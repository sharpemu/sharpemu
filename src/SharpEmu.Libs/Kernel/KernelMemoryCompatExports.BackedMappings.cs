// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.HLE.GuestMemory;
using SharpEmu.Libs.Agc;

namespace SharpEmu.Libs.Kernel;

public static partial class KernelMemoryCompatExports
{
    private const int MemoryNoSpace = unchecked((int)0x8002000C);
    private const int MemoryAccessDenied = unchecked((int)0x8002000D);
    private const int MemoryFault = unchecked((int)0x8002000E);
    private const int MemoryInvalidArgument = unchecked((int)0x80020016);
    // Titles use sceKernelReserveVirtualRange as an address-space reservation
    // primitive. Some of them ask for hundreds of GiB even though only small
    // portions are ever mapped. Windows cannot always create one contiguous
    // placeholder that large after the executable and runtime are loaded.
    private const ulong SparseReservationThreshold = 0x10_0000_0000UL;
    private const ulong SparseReservationBase = 0x40_0000_0000UL;
    private const ulong UserAddressLimit = 0xFC_0000_0000UL;
    private static bool _titleBudgetActive;
    private static FlexibleBackingPool _flexibleBacking =
        new(GuestMemoryLayout.FlexibleOffset, GuestMemoryLayout.FlexibleBytes);
    private static IGuestBackedSpace? _backingOwner;
    private static int _prtMapWarning;

    internal static bool TryReadPrtBacking(IGuestBackedSpace backing, ulong address, Span<byte> destination)
    {
        var size = (ulong)destination.Length;
        lock (_memoryGate)
        {
            if (!ReferenceEquals(backing, _backingOwner) ||
                !KernelRuntimeCompatExports.ContainsPrtRange(address, size))
                return false;

            // Keep mappings stable while copying resident bytes and clearing reserved gaps.
            var pieces = new List<SparseReadPiece>();
            var filled = 0;
            foreach (var region in GetMappingSlices(address, size))
            {
                if (region.IsReserved)
                    continue;
                if (backing.IsBackedRange(region.Address, region.Length))
                {
                    AddSparsePieces(pieces, (int)(region.Address - address), (int)region.Length, ref filled);
                    continue;
                }

                var regionEnd = region.Address + region.Length;
                for (var chunk = region.Address; chunk < regionEnd;)
                {
                    var next = Math.Min(regionEnd, (chunk & ~(PrtResidencyProbeBytes - 1)) + PrtResidencyProbeBytes);
                    if (backing.IsBackedRange(chunk, next - chunk))
                        AddSparsePieces(pieces, (int)(chunk - address), (int)(next - chunk), ref filled);
                    chunk = next;
                }
            }

            AddSparsePieces(pieces, destination.Length, 0, ref filled);
            return TryRunSparsePieces(backing, address, destination, pieces);
        }
    }

    internal static bool IsPrtBacking(IGuestBackedSpace backing, ulong address, ulong size) =>
        ReferenceEquals(backing, Volatile.Read(ref _backingOwner)) && KernelRuntimeCompatExports.ContainsPrtRange(address, size);

    internal static bool TryGetPrtMappings(IGuestBackedSpace backing, ulong address, ulong size, List<GuestSpan> mapped)
    {
        lock (_memoryGate)
        {
            if (!IsPrtBacking(backing, address, size))
                return false;

            foreach (var region in GetMappingSlices(address, size))
            {
                if (!region.IsReserved)
                    mapped.Add(new GuestSpan(region.Address, region.Length));
            }

            return true;
        }
    }

    private const int SparseReadPieceBytes = 256 * 1024;
    private const int ParallelSparseReadBytes = 1024 * 1024;
    private static readonly ParallelOptions SparseReadOptions = new()
    {
        MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 4, 1, 4),
    };

    private readonly record struct SparseReadPiece(int Offset, int Length, bool Backed);

    private static void AddSparsePieces(List<SparseReadPiece> pieces, int begin, int length, ref int filled)
    {
        Split(pieces, filled, begin, backed: false);
        Split(pieces, begin, begin + length, backed: true);
        filled = begin + length;

        static void Split(List<SparseReadPiece> pieces, int from, int to, bool backed)
        {
            for (; from < to; from += SparseReadPieceBytes)
                pieces.Add(new SparseReadPiece(from, Math.Min(SparseReadPieceBytes, to - from), backed));
        }
    }

    private static unsafe bool TryRunSparsePieces(IGuestBackedSpace backing, ulong address, Span<byte> destination, List<SparseReadPiece> pieces)
    {
        fixed (byte* pointer = destination)
        {
            if (destination.Length < ParallelSparseReadBytes)
            {
                foreach (var piece in pieces)
                {
                    if (!TryRunSparsePiece(backing, address, pointer, piece))
                        return false;
                }

                return true;
            }

            var target = (nint)pointer;
            return Parallel.For(0, pieces.Count, SparseReadOptions, (index, state) =>
            {
                if (!TryRunSparsePiece(backing, address, (byte*)target, pieces[index]))
                    state.Stop();
            }).IsCompleted;
        }
    }

    private static unsafe bool TryRunSparsePiece(IGuestBackedSpace backing, ulong address, byte* destination, SparseReadPiece piece)
    {
        var target = new Span<byte>(destination + piece.Offset, piece.Length);
        if (piece.Backed)
            return backing.TryReadBacking(address + (ulong)piece.Offset, target);

        target.Clear();
        return true;
    }

    private const ulong PrtResidencyProbeBytes = 0x4000;

    internal static bool TryWritePrtBacking(IGuestBackedSpace backing, ulong address, ReadOnlySpan<byte> source)
    {
        var size = (ulong)source.Length;
        lock (_memoryGate)
        {
            if (!ReferenceEquals(backing, _backingOwner) ||
                !KernelRuntimeCompatExports.ContainsPrtRange(address, size))
                return false;

            var regions = GetMappingSlices(address, size);
            if (regions.Any(region => !region.IsReserved && !backing.IsBackedRange(region.Address, region.Length)))
                return false;

            foreach (var region in regions)
            {
                if (region.IsReserved)
                    continue;
                if (!backing.TryWriteBacking(region.Address, source.Slice((int)(region.Address - address), (int)region.Length)))
                    return false;
            }
            return true;
        }
    }

    public static void ConfigureTitleMemory(IGuestBackedSpace? owner, TitleMemoryBudget? budget)
    {
        if (owner == null || budget == null) return;
        lock (_memoryGate)
        {
            if ((_backingOwner != null && !ReferenceEquals(_backingOwner, owner)) ||
                _directAllocations.AvailableBytes != _directAllocations.Capacity || _flexibleBacking.Used != 0)
                throw new InvalidOperationException("The previous title's memory is still active.");
            var directCapacity = checked(budget.Value.DirectBytes + budget.Value.HostDirectBytes);
            // Host section views start at the OS allocation granularity, including for custom budgets.
            var offset = (directCapacity + 0xFFFF) & ~0xFFFFUL;
            var flexible = new FlexibleBackingPool(offset, budget.Value.FlexibleBytes);
            if (!flexible.TryWire(budget.Value.WiredFlexibleBytes))
                throw new InvalidOperationException("The title's loaded images exceed its flexible memory budget.");
            _backingOwner = owner;
            _titleBudgetActive = true;
            _directAllocations = new(directCapacity);
            _guestDirectBytes = budget.Value.DirectBytes;
            _hostReserveUsed = 0;
            _flexibleBacking = flexible;
        }
    }

    public static bool TryWireFlexibleImage(ulong bytes)
    {
        lock (_memoryGate)
            return _flexibleBacking.TryWire(bytes);
    }

    internal static bool TryAllocateHostDirectMemory(ulong length, ulong alignment, out ulong offset)
    {
        lock (_memoryGate)
        {
            var reserved = HostReserveBytes != 0;
            if (!_directAllocations.TryAllocate(reserved ? _guestDirectBytes : 0, _directAllocations.Capacity, length,
                    alignment == 0 ? OrbisPageSize : alignment, 0, out offset))
                return false;
            if (reserved)
                _hostReserveUsed += length;
            return true;
        }
    }

    internal static void ReleaseHostDirectMemory(ulong offset, ulong length)
    {
        lock (_memoryGate)
        {
            _directAllocations.ReleaseRange(offset, length);
            if (offset >= _guestDirectBytes)
                _hostReserveUsed -= length;
        }
    }

    internal static FlexibleBackingPool SetFlexibleBackingForTests(FlexibleBackingPool pool)
    {
        lock (_memoryGate)
        {
            if (_flexibleBacking.Used != 0)
                throw new InvalidOperationException("Flexible mappings are still active.");
            var previous = _flexibleBacking;
            _flexibleBacking = pool;
            return previous;
        }
    }

    public static void ResetBackingMappings(IGuestBackedSpace? owner)
    {
        RunMappingTransaction(() =>
        {
            ResetBackingMappingsCore(owner);
            return 0;
        });
    }

    private static void ResetBackingMappingsCore(IGuestBackedSpace? owner)
    {
        lock (_memoryGate)
        {
            if (owner is null || !ReferenceEquals(owner, _backingOwner))
                return;
            foreach (var region in _mappedRegions.Values)
                GuestGpuMemoryHook.NoteUnmapped(region.Address, region.Length);
            _mappedRegions.Clear();
            _mappedRegionNames.Clear();
            if (_titleBudgetActive)
            {
                _directAllocations = new(GuestMemoryLayout.DirectBytes);
                _guestDirectBytes = GuestMemoryLayout.DirectBytes;
                _flexibleBacking = new(GuestMemoryLayout.FlexibleOffset, GuestMemoryLayout.FlexibleBytes);
                _titleBudgetActive = false;
            }
            else
            {
                _directAllocations.Reset();
                _flexibleBacking.Reset();
            }
            _hostReserveUsed = 0;
            _nextVirtualAddress = 0;
            _backingOwner = null;
        }
    }

    private static IGuestBackedSpace? ResolveBackingSpace(CpuContext ctx) => ResolveBackingSpace(ctx.Memory);

    private static IGuestBackedSpace? ResolveBackingSpace(ICpuMemory memory)
    {
        if (!KernelVirtualRangeAllocator.TryResolveAddressSpace(memory, out var addressSpace) ||
            addressSpace is not IGuestBackedSpace space)
            return null;
        if (_backingOwner is not null && !ReferenceEquals(_backingOwner, space))
            throw new InvalidOperationException("The previous guest address space is still active.");
        _backingOwner = space;
        return space;
    }

    private static bool TryDecodeMappedProtection(int value, out GuestPageProtection protection)
    {
        protection = GuestPageProtection.None;
        if (value != 0 && (value & 0x37) == 0)
            return false;
        if ((value & (OrbisProtCpuRead | OrbisProtGpuRead)) != 0)
            protection |= GuestPageProtection.Read;
        if ((value & (OrbisProtCpuWrite | OrbisProtGpuWrite)) != 0)
            protection |= GuestPageProtection.Read | GuestPageProtection.Write;
        if ((value & OrbisProtCpuExec) != 0)
            protection |= GuestPageProtection.Execute;
        return true;
    }

    private static bool IsValidMapRange(ulong length, ulong alignment) =>
        length != 0 && IsAligned(length, OrbisPageSize) &&
        (alignment == 0 || (alignment & (alignment - 1)) == 0 || IsAligned(alignment, OrbisPageSize));

    private static MappedRegion SliceMapping(MappedRegion region, ulong start, ulong end) => region with
    {
        Address = start,
        Length = end - start,
        DirectStart = region.IsDirect ? region.DirectStart + start - region.Address : 0,
        BackingOffset = region.IsDirect || region.IsFlexible ? region.BackingOffset + start - region.Address : 0,
    };

    // Empty or reserved-only address space that no GPU-registered span reaches.
    internal static bool IsUntouchedByGpu(ulong address, ulong size)
    {
        if (size == 0 || ulong.MaxValue - address < size)
            return false;
        lock (_memoryGate)
        {
            foreach (var region in GetMappingSlices(address, size))
            {
                if (!region.IsReserved)
                    return false;
            }
        }

        return !GuestGpuMemoryHook.OverlapsRegistered(address, size);
    }

    private static MappedRegion[] GetMappingSlices(ulong address, ulong size, bool clip = true)
    {
        var end = address + size;
        List<MappedRegion>? slices = null;
        foreach (var region in _mappedRegions.FromAddress(address))
        {
            if (region.Address >= end)
                break;
            if (address >= region.Address + region.Length)
                continue;
            (slices ??= []).Add(clip ? SliceMapping(region, Math.Max(address, region.Address),
                Math.Min(end, region.Address + region.Length)) : region);
        }
        return slices?.ToArray() ?? [];
    }

    // For a GPU read of [address, address + size) that is not mapped throughout (a buffer over a reserved range the title
    // maps in pieces): the mapped runs inside the range, and the address span the read can cover. The span joins the table
    // entries (mappings and reservations) that touch each other around the range, plus the unmapped gaps inside the range
    // itself. False when the range is mapped throughout, no page of it is mapped, or the span exceeds the limit.
    internal static bool TryResolveSparseSpan(ulong address, ulong size, ulong limit, List<GuestSpan> mapped, out ulong begin, out ulong end)
    {
        mapped.Clear();
        begin = end = 0;
        if (size == 0 || size > limit || size > ulong.MaxValue - address)
            return false;
        var requestEnd = address + size;
        lock (_memoryGate)
        {
            var slices = GetMappingSlices(address, size);
            if (MappingsCoverRange(slices, address, size) && slices.All(static region => !region.IsReserved))
                return false;

            foreach (var slice in slices)
            {
                if (slice.IsReserved)
                    continue;
                if (mapped.Count != 0 && mapped[^1].End == slice.Address)
                    mapped[^1] = new GuestSpan(mapped[^1].Address, mapped[^1].Size + slice.Length);
                else
                    mapped.Add(new GuestSpan(slice.Address, slice.Length));
            }

            if (mapped.Count == 0)
                return false;

            begin = _mappedRegions.TryFindAtOrBelow(address, out var first) && address - first.Address < first.Length ? first.Address : address;
            while (begin != 0 && _mappedRegions.TryFindAtOrBelow(begin - 1, out var previous) &&
                   previous.Address + previous.Length == begin && requestEnd - previous.Address <= limit)
                begin = previous.Address;

            end = requestEnd;
            if (_mappedRegions.TryFindAtOrBelow(requestEnd - 1, out var last) && last.Address + last.Length > end)
                end = last.Address + last.Length;
            while (end - begin <= limit && _mappedRegions.TryGetValue(end, out var next) && next.Length != 0)
                end = next.Address + next.Length;
            return end - begin <= limit;
        }
    }

    // The table entries (mappings and reservations) that touch each other around [begin, end), at most reach past either
    // end: where a title that maps a reserved range piece by piece puts the pieces to come.
    internal static GuestSpan JoinTouchingRegions(ulong begin, ulong end, ulong reach)
    {
        var floor = begin > reach ? begin - reach : 0;
        var ceiling = end + reach;
        lock (_memoryGate)
        {
            while (begin > floor && _mappedRegions.TryFindAtOrBelow(begin - 1, out var previous) && previous.Address + previous.Length >= begin)
                begin = Math.Max(previous.Address, floor);
            while (end < ceiling && _mappedRegions.TryFindAtOrBelow(end, out var next) && next.Address + next.Length > end)
                end = Math.Min(next.Address + next.Length, ceiling);
        }

        return new GuestSpan(begin, end - begin);
    }

    private static bool MappingsCoverRange(MappedRegion[] regions, ulong address, ulong size)
    {
        var current = address;
        foreach (var region in regions)
        {
            if (region.Address != current)
                return false;
            current += region.Length;
        }
        return current == address + size;
    }

    private static void RemoveMappingLocked(ulong address, ulong size)
    {
        using var removalProfile = GuestMemoryProfile.Measure(GuestMemoryProfile.Operation.KernelMappingRemoval);
        ReplaceMappedRegionRangeLocked(new MappedRegion(address, size, 0, false, false, 0, IsReserved: true));
        using (GuestMemoryProfile.Measure(GuestMemoryProfile.Operation.KernelMappingTreeRemoval))
            _mappedRegions.Remove(address);
    }

    private static void RestoreViews(IGuestBackedSpace space, IReadOnlyList<MappedRegion> regions)
    {
        for (var index = regions.Count - 1; index >= 0; index--)
        {
            var region = regions[index];
            if (!TryDecodeMappedProtection(region.Protection, out var protection) ||
                !space.TryMapBacked(region.Address, region.Length, region.BackingOffset, protection, out _))
                Environment.FailFast("Cannot restore a guest backing view.");
        }
    }

    private static void RestoreGpuMappings(IEnumerable<MappedRegion> regions)
    {
        foreach (var region in regions)
            if (!region.IsReserved && TryDecodeMappedProtection(region.Protection, out var mode))
                GuestGpuMemoryHook.NoteMapped(region.Address, region.Length, mode);
    }

    private static bool TryUnmapViews(IGuestBackedSpace space, MappedRegion[] regions)
    {
        using var viewsProfile = GuestMemoryProfile.Measure(GuestMemoryProfile.Operation.KernelUnmapViews);
        var removed = new List<MappedRegion>();
        using (GuestMemoryProfile.Measure(GuestMemoryProfile.Operation.KernelUnmapValidation))
        {
            foreach (var region in regions)
            {
                if (region.IsReserved)
                    continue;
                if ((!region.IsDirect && !region.IsFlexible) || !space.IsBackedView(region.Address))
                    return false;
            }
        }
        using (GuestMemoryProfile.Measure(GuestMemoryProfile.Operation.KernelUnmapGpuNotification))
        {
            for (var index = 0; index < regions.Length;)
            {
                var start = regions[index].Address;
                var end = start + regions[index].Length;
                var isReserved = regions[index].IsReserved;
                while (++index < regions.Length && !isReserved && !regions[index].IsReserved && regions[index].Address == end)
                    end += regions[index].Length;
                if (_directMappingTransaction) UnregisterFreeRange(start, end - start);
                else GuestGpuMemoryHook.NoteUnmapped(start, end - start);
            }
        }
        // Mappings that follow each other go in one host call: their views (one view may hold several mappings, see
        // TryMapDirectGroup) are then each unmapped once instead of cut once per mapping.
        for (var index = 0; index < regions.Length;)
        {
            if (regions[index].IsReserved)
            {
                index++;
                continue;
            }
            var first = index;
            var end = regions[index].Address + regions[index].Length;
            while (++index < regions.Length && !regions[index].IsReserved && regions[index].Address == end)
                end += regions[index].Length;
            bool unmapped;
            using (GuestMemoryProfile.Measure(GuestMemoryProfile.Operation.KernelUnmapBackingCall))
                unmapped = space.TryUnmapBacked(regions[first].Address, end - regions[first].Address);
            if (!unmapped)
            {
                using var rollbackProfile = GuestMemoryProfile.Measure(GuestMemoryProfile.Operation.KernelUnmapRollback);
                RestoreViews(space, removed);
                RestoreGpuMappings(regions);
                return false;
            }
            for (var part = first; part < index; part++)
                removed.Add(regions[part]);
        }
        return true;
    }

    private static bool TryReplaceWithHole(IGuestBackedSpace space, ulong address, ulong size, bool noOverwrite)
    {
        var regions = GetMappingSlices(address, size);
        if (noOverwrite && regions.Length != 0)
            return false;
        if (MappingsCoverRange(regions, address, size) && regions.All(region => region.IsReserved))
        {
            if (!space.TryHoldRange(address, size))
                return false;
            UnregisterFreeRange(address, size);
            return true;
        }
        if (!TryUnmapViews(space, regions))
            return false;
        if (!space.TryHoldRange(address, size))
        {
            RestoreViews(space, regions.Where(region => !region.IsReserved).ToArray());
            RestoreGpuMappings(regions);
            return false;
        }
        foreach (var region in regions)
            if (region.IsFlexible)
                _flexibleBacking.Release(region.Address, region.Length);
        ReplaceMappedRegionRangeLocked(new MappedRegion(address, size, 0, false, false, 0, IsReserved: true));
        return true;
    }

    // Free and reserved ranges are never registered with the GPU, and unregistering hands the GPU
    // worker a request to wait for. A direct transaction holds the mapping lock that GPU reads take,
    // so waiting there would deadlock; it relies on this range having nothing to unregister.
    private static void UnregisterFreeRange(ulong address, ulong size)
    {
        if (!GuestGpuMemoryHook.OverlapsRegistered(address, size))
            return;
        if (_directMappingTransaction)
            throw new InvalidOperationException(
                $"A free guest range is still registered with the GPU: address=0x{address:X16} size=0x{size:X}.");
        GuestGpuMemoryHook.NoteUnmapped(address, size);
    }

    internal static bool TrySelectDirectAddress(CpuContext ctx, IGuestBackedSpace space, ulong requested,
        ulong length, ulong alignment, ulong flags, out ulong address)
    {
        var start = GuestPlacementBase(ctx);
        // PS4 heaps can extend the first direct mapping with fixed flexible memory.
        // Prefer a contiguous host gap, leaving the tail free in the guest mapping table.
        if (ctx.TargetGeneration == Generation.Gen4 && OperatingSystem.IsWindows() &&
            requested == 0 && (flags & OrbisKernelMapFixed) == 0 && _mappedRegions.IsEmpty &&
            _flexibleBacking.Available > 0 && length <= ulong.MaxValue - _flexibleBacking.Available &&
            space.TryHoldRangeAtOrAbove(start, length + _flexibleBacking.Available, alignment, out address))
        {
            UnregisterFreeRange(address, length);
            return true;
        }
        return TrySelectBackingAddress(space, requested, length, alignment, flags, out address, searchBase: start);
    }

    private static bool TrySelectBackingAddress(IGuestBackedSpace space, ulong requested, ulong length,
        ulong alignment, ulong flags, out ulong address, bool reuseReservation = true, ulong searchBase = 0)
    {
        using var selectionProfile = GuestMemoryProfile.Measure(GuestMemoryProfile.Operation.MappingAddressSelection);
        address = 0;
        if ((flags & OrbisKernelMapFixed) != 0)
        {
            if (!TryReplaceWithHole(space, requested, length, (flags & 0x80) != 0))
            {
                if (requested >= 0x10_0000_0000UL && requested < 0xFC_0000_0000UL &&
                    Interlocked.Exchange(ref _prtMapWarning, 1) == 0)
                    Console.Error.WriteLine(
                        $"[LOADER][WARN] Shared mapping cannot replace the reserved aperture: address=0x{requested:X16} size=0x{length:X} flags=0x{flags:X} " +
                        $"regions=[{string.Join(",", GetMappingSlices(requested, length).Select(region => $"0x{region.Address:X}+0x{region.Length:X}:{(region.IsReserved ? "reserved" : region.IsDirect ? "direct" : region.IsFlexible ? "flexible" : "other")}:backed={space.IsBackedView(region.Address)}"))}].");
                return false;
            }
            address = requested;
            return true;
        }
        var desired = requested != 0 ? requested : searchBase != 0 ? searchBase : DefaultMapSearchBase;
        while (true)
        {
            var hintedRegions = reuseReservation && desired == requested && requested != 0
                ? GetMappingSlices(requested, length) : [];
            var reusableHint = hintedRegions.Length != 0 && requested % alignment == 0 &&
                MappingsCoverRange(hintedRegions, requested, length) && hintedRegions.All(region => region.IsReserved);
            if (!reusableHint)
                desired = FindAvailableMappingAddress(desired, length, alignment);
            if (desired == 0)
                return false;
            // On Windows, search lower addresses before using the startup data reservation.
            var held = requested == 0 && !OperatingSystem.IsWindows()
                ? space.TryHoldAvailableRange(desired, length, alignment, out address)
                : space.TryHoldRangeAtOrAbove(desired, length, alignment, out address);
            if (!held)
                return false;
            var overlap = GetMappingSlices(address, length, clip: false);
            if (overlap.Length == 0 || (reuseReservation && address == requested &&
                MappingsCoverRange(GetMappingSlices(address, length), address, length) && overlap.All(region => region.IsReserved)))
                break;
            // Skip the complete reservation, not only the requested slice.
            desired = overlap[^1].Address + overlap[^1].Length;
        }
        if (address == 0)
            return false;
        UnregisterFreeRange(address, length);
        return true;
    }

    // Skip kernel reservations before asking the host to reserve a candidate.
    private static ulong FindAvailableMappingAddress(ulong desired, ulong length, ulong alignment)
    {
        if (_mappedRegions.TryFindAvailableAddress(desired, length, alignment, out var available))
            return available;
        var padding = (alignment - desired % alignment) % alignment;
        if (padding > ulong.MaxValue - desired)
            return 0;
        var candidate = desired + padding;
        foreach (var region in _mappedRegions.FromAddress(candidate))
        {
            if (length > ulong.MaxValue - candidate)
                return 0;
            if (region.Address >= candidate + length)
                break;
            var regionEnd = region.Address + region.Length;
            if (regionEnd <= candidate)
                continue;
            padding = (alignment - regionEnd % alignment) % alignment;
            if (padding > ulong.MaxValue - regionEnd)
                return 0;
            candidate = regionEnd + padding;
        }
        return length <= ulong.MaxValue - candidate ? candidate : 0;
    }

    internal static int ReserveBackingRange(CpuContext ctx, ulong pointer, ulong length, ulong flags, ulong alignment)
        => RunMappingTransaction(
            () => ReserveBackingRangeCore(ctx, pointer, length, flags, alignment),
            () => (flags & OrbisKernelMapFixed) == 0 ||
                (ctx.TryReadUInt64(pointer, out var requested) && IsUntouchedByGpu(requested, length)));

    internal static bool TryReserveDriverMemory(ICpuMemory memory, ulong length, ulong alignment, out ulong address)
    {
        var reserved = 0UL;
        var result = RunMappingTransaction(() =>
        {
            if (!IsValidMapRange(length, alignment))
                return MemoryInvalidArgument;
            lock (_memoryGate)
            {
                var space = ResolveBackingSpace(memory);
                if (space is null || !TrySelectBackingAddress(space, 0, length,
                        alignment == 0 ? OrbisPageSize : alignment, 0, out reserved, reuseReservation: false))
                    return MemoryNoSpace;
                ReplaceMappedRegionRangeLocked(new MappedRegion(reserved, length, 0, false, false, 0, IsReserved: true));
                return 0;
            }
        }, static () => true);
        address = result == 0 ? reserved : 0;
        return result == 0;
    }

    // A batch wraps its entries in one transaction, so the entries must not hand off again.
    [ThreadStatic]
    private static bool _insideMappingTransaction;

    // Set while a transaction runs on the guest thread instead of the GPU worker.
    [ThreadStatic]
    private static bool _directMappingTransaction;

    // Hold the mapping ledger across both the check and application. A competing fixed map
    // must not turn a fresh commitment into an unmap while the caller holds its allocator lock.
    internal static bool TryRunNewMappings(Func<bool> onlyAdds, Func<int> apply, out int result)
    {
        lock (_memoryGate)
        {
            if (onlyAdds())
            {
                result = _insideMappingTransaction ? apply() : RunDirectMappingTransaction(apply);
                return true;
            }
        }
        result = default;
        return false;
    }

    private static int RunDirectMappingTransaction(Func<int> apply)
    {
        _insideMappingTransaction = _directMappingTransaction = true;
        try { return apply(); }
        finally { _insideMappingTransaction = _directMappingTransaction = false; }
    }

    internal static int RunMappingTransaction(Func<int> transaction, Func<bool>? onlyAddsOutsideGpuMemory = null,
        Func<GuestGpuMemory, IGpuTickScheduler, bool>? takesSettledPages = null)
    {
        if (_insideMappingTransaction) return transaction();
        // GPU handoff must precede locks needed by image and buffer reads.
        if (Monitor.IsEntered(_memoryGate))
            throw new InvalidOperationException("Cannot start a mapping transaction while holding the mapping lock.");
        if (GuestGpuMemoryHook.Current is not { } memory)
            return transaction();

        // A transaction that only places new mappings in address space the GPU has never been given
        // (kernel-chosen placements, or empty/reserved ranges outside every registered span) cannot
        // race a GPU read and unregisters nothing. It runs here instead of queueing behind the GPU
        // worker, which during loading is busy compiling pipelines: Demon's Souls spent seconds per
        // reservation waiting for a queue slot while the change itself took a millisecond.
        // The check and the transaction hold the mapping lock together: a mapping placed between them (a batch on the
        // GPU worker) could otherwise give the GPU a range the transaction then replaces.
        if (onlyAddsOutsideGpuMemory is not null && TryRunNewMappings(onlyAddsOutsideGpuMemory, transaction, out var direct))
            return direct;

        var result = MemoryFault;
        memory.RunMappingChange(() =>
        {
            _insideMappingTransaction = true;
            try
            {
                result = transaction();
            }
            finally
            {
                _insideMappingTransaction = false;
            }
        }, takesSettledPages);
        return result;
    }

    private static int ReserveBackingRangeCore(CpuContext ctx, ulong pointer, ulong length, ulong flags, ulong alignment)
    {
        if (pointer == 0 || !IsValidMapRange(length, alignment))
            return MemoryInvalidArgument;
        if (!ctx.TryReadUInt64(pointer, out var requested))
        {
            Console.Error.WriteLine($"[LOADER][WARN] reserve_virtual pointer read failed pointer=0x{pointer:X16} size=0x{length:X}");
            return MemoryFault;
        }
        alignment = alignment == 0 ? OrbisPageSize : alignment;
        if ((flags & OrbisKernelMapFixed) != 0 &&
            (requested == 0 || !IsAligned(requested, OrbisPageSize) || requested > ulong.MaxValue - length))
            return MemoryInvalidArgument;
        lock (_memoryGate)
        {
            var space = ResolveBackingSpace(ctx);
            var address = 0UL;
            var sparseSelected = (flags & OrbisKernelMapFixed) == 0 &&
                TrySelectSparseReservationAddress(requested, length, alignment, flags, out address);
            var selected = sparseSelected;
            if (!selected && space is not null)
            {
                selected = TrySelectBackingAddress(space, requested, length, alignment, flags,
                    out address, reuseReservation: false, searchBase: GuestPlacementBase(ctx));
            }

            // A sparse reservation is only a guest mapping-table entry and
            // intentionally does not need a host backing space yet. The host
            // range is acquired later when a subrange is committed or mapped.
            if (!selected || (!sparseSelected && space is null))
            {
                Console.Error.WriteLine($"[LOADER][WARN] reserve_virtual address selection failed requested=0x{requested:X16} size=0x{length:X} sparse={sparseSelected} backing={space is not null}");
                return MemoryNoSpace;
            }
            if (ShouldTraceDirectMemory())
                Console.Error.WriteLine($"[LOADER][TRACE] reserve_virtual selected address=0x{address:X16} requested=0x{requested:X16} size=0x{length:X} sparse={sparseSelected}");
            ReplaceMappedRegionRangeLocked(new MappedRegion(address, length, 0, false, false, 0, IsReserved: true));
            if (ShouldTraceDirectMemory())
                Console.Error.WriteLine($"[LOADER][TRACE] reserve_virtual address=0x{address:X} requested=0x{requested:X} size=0x{length:X} flags=0x{flags:X}");
            if (!ctx.TryWriteUInt64(pointer, address))
            {
                Console.Error.WriteLine($"[LOADER][WARN] reserve_virtual pointer write failed pointer=0x{pointer:X16} address=0x{address:X16}");
                return MemoryFault;
            }
            return 0;
        }
    }

    // Keep very large virtual reservations in the guest mapping table without
    // requiring one equally large host placeholder. Actual backed mappings still
    // reserve their individual host ranges when they are committed below this
    // reservation. Fixed reservations never take this path: they must preserve
    // the exact host address semantics of the original request.
    private static bool TrySelectSparseReservationAddress(
        ulong requested,
        ulong length,
        ulong alignment,
        ulong flags,
        out ulong address)
    {
        address = 0;
        if ((flags & OrbisKernelMapFixed) != 0 || length < SparseReservationThreshold ||
            length > UserAddressLimit || alignment == 0)
        {
            return false;
        }

        var candidate = requested == 0
            ? SparseReservationBase
            : Math.Max(requested, SparseReservationBase);
        candidate = AlignUp(candidate, alignment);
        if (candidate == 0)
        {
            return false;
        }

        // The requested address is a hint for a non-fixed reservation. If the
        // hint is too high to contain the complete range, restart from the
        // sparse aperture instead of treating the hint as a lower bound.
        if (candidate > UserAddressLimit - length)
        {
            candidate = AlignUp(SparseReservationBase, alignment);
            // A range too large for the aperture can only live at the guest's own hint.
            if (candidate > UserAddressLimit - length)
                candidate = AlignUp(requested, alignment);
            if (candidate == 0 || candidate > UserAddressLimit - length)
                return false;
        }

        foreach (var region in _mappedRegions.Values)
        {
            if (region.Address >= candidate + length)
            {
                break;
            }

            var regionEnd = region.Address + region.Length;
            if (regionEnd <= candidate)
            {
                continue;
            }

            candidate = AlignUp(regionEnd, alignment);
            if (candidate == 0 || candidate > UserAddressLimit - length)
            {
                return false;
            }
        }

        if (candidate == 0 || candidate > UserAddressLimit - length ||
            _mappedRegions.Values.Any(region =>
                region.Address < candidate + length && candidate < region.Address + region.Length))
        {
            return false;
        }

        address = candidate;
        return true;
    }

    private static bool HasPhysicalSpan(ulong start, ulong length)
        => _directAllocations.ContainsAllocatedRange(start, length);

    private static bool TryReleaseDirectMemoryRangeLocked(CpuContext ctx, ulong start, ulong length)
    {
        using var releaseProfile = GuestMemoryProfile.Measure(GuestMemoryProfile.Operation.KernelDirectRelease);
        if (!HasPhysicalSpan(start, length))
            return false;
        var end = start + length;
        MappedRegion[] aliases;
        using (GuestMemoryProfile.Measure(GuestMemoryProfile.Operation.DirectReleaseAliasSearch))
        {
            aliases = _mappedRegions.FindDirectOverlaps(start, length)
                .Select(region => SliceMapping(region,
                    region.Address + Math.Max(start, region.DirectStart) - region.DirectStart,
                    region.Address + Math.Min(end, region.DirectStart + region.Length) - region.DirectStart)).ToArray();
        }
        if (aliases.Length != 0)
        {
            var space = ResolveBackingSpace(ctx);
            if (space is null || !TryUnmapViews(space, aliases))
                return false;
        }
        foreach (var alias in aliases)
        {
            RemoveMappingLocked(alias.Address, alias.Length);
        }
        using (GuestMemoryProfile.Measure(GuestMemoryProfile.Operation.DirectAllocationRelease))
            _directAllocations.ReleaseRange(start, length);
        return true;
    }

    private static int ProtectMappedRange(CpuContext ctx, ulong address, ulong length, int protection, int? memoryType = null)
    {
        if (GuestGpuMemoryHook.Traces(address, length))
            GuestGpuMemoryHook.Trace(address, length, $"kernel-protect raw=0x{protection:X}");
        if (address == 0 || length == 0 || !TryDecodeMappedProtection(protection, out var mode) ||
            !TryNormalizeProtectRange(address, length, out var start, out var size))
            return MemoryInvalidArgument;
        lock (_memoryGate)
        {
            var regions = GetMappingSlices(start, size);
            var backed = regions.Any(region => region.IsDirect || region.IsFlexible);
            if (backed)
            {
                start = address & ~(OrbisPageSize - 1);
                if (length > ulong.MaxValue - (address - start) - (OrbisPageSize - 1))
                    return MemoryInvalidArgument;
                size = AlignUp(length + address - start, OrbisPageSize);
                regions = GetMappingSlices(start, size);
                if (!MappingsCoverRange(regions, start, size) || regions.Any(region => region.IsReserved) ||
                    !KernelVirtualRangeAllocator.TryResolveAddressSpace(ctx.Memory, out var space) ||
                    ((mode & GuestPageProtection.Execute) != 0 && !space.TryAllowExecute(start, size)) ||
                    (!GuestGpuMemoryHook.NoteProtected(start, size, mode) && !space.TryProtect(start, size, mode)))
                    return MemoryAccessDenied;
            }
            else if (!GuestGpuMemoryHook.NoteProtected(start, size, mode) && !TryProtectHostRange(start, size, protection))
                return unchecked((int)0x80020002);
            _ = TryApplyMappedRegionProtectionLocked(start, size, protection, memoryType);
            return 0;
        }
    }
}
