// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.GpuMemory;

namespace SharpEmu.Libs.Gpu.Buffers;

// Turns the registry's mapping feed into import requests: every new GPU mapping asks for the backing
// pieces its range covers. Pump is called from a thread that runs regularly (the command thread); it
// drains the feed in one step and does nothing, without taking the registry lock, when nothing changed.
// The registry feed holds changes from process start, so mappings made before the device came up are
// requested by the first Pump.
public sealed class BackingImportFeed
{
    private readonly GuestGpuMappingRegistry _registry;
    private readonly BackingImportWorker _worker;
    private readonly ulong _backingSize;
    private readonly List<GpuMappingChange> _changes = [];
    private long _seenGeneration = -1;

    public BackingImportFeed(GuestGpuMappingRegistry registry, BackingImportWorker worker, ulong backingSize)
    {
        _registry = registry;
        _worker = worker;
        _backingSize = backingSize;
    }

    // Returns how many changes it drained.
    public int Pump()
    {
        var generation = _registry.Generation;
        if (generation == _seenGeneration)
        {
            return 0;
        }

        _seenGeneration = generation;
        _changes.Clear();
        var count = _registry.DrainChanges(_changes);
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
        }

        return count;
    }
}
