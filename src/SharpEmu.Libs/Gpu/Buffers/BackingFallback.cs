// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.GpuMemory;

namespace SharpEmu.Libs.Gpu.Buffers;

public enum DeviceAddressFaultKind : byte
{
    Pending,
    Mapped,
    Unmapped,
}

// What the device-address page table holds for a GPU-mapped guest page that no cache buffer covers: the
// imported backing piece the page maps, at the page's backing offset. On PS5 memory is unified, so a page
// mapped with a GPU protection bit is readable by the GPU from the moment it is mapped; the imported
// backing gives the same, reading the guest's own bytes in place.
//
// Pump turns the registry's mapping feed into import requests and into the guest ranges whose entries
// changed: a mapping, an unmap, or a piece the worker finished importing. FillEntries computes the entries
// of a run of pages from the registry's current state, so a range reported twice is written twice with the
// same result. Both run on the thread that writes the page table (the render thread).
// The registry feed holds changes from process start, so mappings made before the device came up are seen
// by the first Pump.
public sealed class BackingFallback
{
    public const ulong PageBytes = GuestBufferCache.CachingPageSize;

    private readonly GuestGpuMappingRegistry _registry;
    private readonly BackingImportWorker _worker;
    private readonly ulong _backingSize;
    private readonly List<GpuMappingChange> _changes = [];
    // Install sequence of each piece whose entries are written; read by fault completions.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, long> _installedAt = new();
    private long _seenGeneration = -1;
    private long _installSequence;
    private long _pendingFaults;
    private long _mappedFaults;
    private long _unmappedFaults;

    public BackingFallback(GuestGpuMappingRegistry registry, BackingImportWorker worker, ulong backingSize)
    {
        _registry = registry;
        _worker = worker;
        _backingSize = backingSize;
    }

    public BackingImportWorker Worker => _worker;

    // Requests the pieces of new mappings and reports every guest range whose entries may have changed.
    // Returns how many mapping changes it drained.
    public int Pump(Action<ulong, ulong> refresh)
    {
        var drained = 0;
        var generation = _registry.Generation;
        if (generation != _seenGeneration)
        {
            _seenGeneration = generation;
            _changes.Clear();
            drained = _registry.DrainChanges(_changes);
            foreach (var change in _changes)
            {
                // An unmap leaves the pieces as they are: the backing lives for the session.
                if (change.Kind == GpuMappingChangeKind.Mapped &&
                    BackingPieces.TryGetRange(change.BackingOffset, change.Length, _backingSize, out var first, out var last))
                {
                    for (var piece = first; piece <= last; piece++)
                    {
                        _worker.Request(piece);
                    }
                }

                refresh(change.GuestAddress, change.Length);
            }
        }

        while (_worker.TryTakeReady(out var index, out var ready))
        {
            _registry.ForEachGuestRangeInBacking(BackingPieces.Offset(index), ready.Size, (address, length, _) => refresh(address, length));
            // Work recorded from now on sees the piece's entries.
            _installedAt[index] = Interlocked.Increment(ref _installSequence);
        }

        return drained;
    }

    // How many pieces have their entries installed; a fault scan records it to date the work it covers.
    public long InstallSequence => Volatile.Read(ref _installSequence);

    public long PendingFaults => Volatile.Read(ref _pendingFaults);

    public long MappedFaults => Volatile.Read(ref _mappedFaults);

    public long UnmappedFaults => Volatile.Read(ref _unmappedFaults);

    // Classifies a device-address fault on the page at address, raised by work recorded after the install
    // sequence was windowStart, and counts it:
    // - Pending: the page is GPU-mapped and its piece was not installed yet: the import window, tolerated.
    // - Mapped: the page is GPU-mapped and its piece was installed before the work was recorded. The entry
    //   should have been there; this is a bug of the fallback.
    // - Unmapped: no GPU mapping covers the page: the guest or the shader translation used a wrong address.
    public DeviceAddressFaultKind NoteFault(ulong address, long windowStart)
    {
        DeviceAddressFaultKind kind;
        if (!_registry.TryGetBackingOffset(address, out var offset))
        {
            kind = DeviceAddressFaultKind.Unmapped;
            Interlocked.Increment(ref _unmappedFaults);
        }
        else if (offset < _backingSize &&
            _installedAt.TryGetValue((int)(offset / BackingPieces.PieceBytes), out var installed) && installed <= windowStart &&
            Entry(offset) != 0)
        {
            kind = DeviceAddressFaultKind.Mapped;
            Interlocked.Increment(ref _mappedFaults);
        }
        else
        {
            kind = DeviceAddressFaultKind.Pending;
            Interlocked.Increment(ref _pendingFaults);
        }

        return kind;
    }

    public string FaultSummary() =>
        FormattableString.Invariant($"fault_pending={PendingFaults} fault_mapped={MappedFaults} fault_unmapped={UnmappedFaults}");

    // Writes in entries[0, count) the fallback entry of each page from address (a page boundary): the
    // imported piece's device address at the page's backing offset, or 0 when no GPU mapping covers the page
    // or its piece is not imported yet. A mapping that covers part of a page gives the whole page the linear
    // extension of its backing offsets; PS5 maps 16 KiB pages, so that only happens on a guest that maps
    // smaller, and a shader reading the rest of such a page reads outside every mapping anyway.
    public void FillEntries(ulong address, ulong[] entries, int count)
    {
        Array.Clear(entries, 0, count);
        _registry.ForEachIntervalInGuestRange(address, (ulong)count * PageBytes, (start, length, offset) =>
        {
            var firstPage = (start - address) / PageBytes;
            var endPage = (start + length - address + PageBytes - 1) / PageBytes;
            for (var page = firstPage; page < endPage; page++)
            {
                if (entries[page] != 0)
                {
                    continue;
                }

                var pageAddress = address + page * PageBytes;
                if (pageAddress < start && offset < start - pageAddress)
                {
                    continue;
                }

                var pageOffset = pageAddress >= start ? offset + (pageAddress - start) : offset - (start - pageAddress);
                entries[page] = Entry(pageOffset);
            }
        });
    }

    // The device address of the backing page at backingOffset, if its piece is imported and holds the whole page.
    public ulong Entry(ulong backingOffset)
    {
        if (backingOffset >= _backingSize)
        {
            return 0;
        }

        var index = (int)(backingOffset / BackingPieces.PieceBytes);
        var within = backingOffset - BackingPieces.Offset(index);
        if (!_worker.TryGetPiece(index, out var piece) || within + PageBytes > piece.Size)
        {
            return 0;
        }

        return piece.DeviceAddress + within;
    }
}
