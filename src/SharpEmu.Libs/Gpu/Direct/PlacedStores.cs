// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.InteropServices;

namespace SharpEmu.Libs.Gpu.Direct;

internal sealed class PlacedStores
{
    internal const int BlockShift = 16;
    internal const int MostBlocks = 1024;
    internal const int RepeatedStores = 4;
    internal const int KeptFrames = 8;
    private readonly Dictionary<ulong, long> _blocks = [];
    private readonly Dictionary<ulong, int> _stores = [];
    private long _frame;

    internal long Count { get; private set; }

    internal void EnterFrame(long frame)
    {
        if (_frame == frame) return;
        _frame = frame;
        foreach (var (block, repeated) in _blocks)
            if (frame - repeated > KeptFrames) _blocks.Remove(block);
        _stores.Clear();
    }

    internal bool Note(ulong address, ulong size)
    {
        if (size == 0) return false;
        Count++;
        var first = address >> BlockShift;
        var last = (address + size - 1) >> BlockShift;
        if (last - first >= MostBlocks) return true;
        var unproven = false;
        for (var block = first; block <= last; block++)
        {
            var stores = ++CollectionsMarshal.GetValueRefOrAddDefault(_stores, block, out _);
            var followed = _blocks.ContainsKey(block);
            unproven |= !followed;
            if (stores != RepeatedStores) continue;
            if (!followed && _blocks.Count == MostBlocks) _blocks.Clear();
            _blocks[block] = _frame;
        }

        return unproven;
    }

    internal bool Reach(ulong address, ulong size)
    {
        if (_blocks.Count == 0 || size == 0) return false;
        var first = address >> BlockShift;
        var last = (address + size - 1) >> BlockShift;
        if (last - first < (ulong)_blocks.Count)
        {
            for (var block = first; block <= last; block++)
                if (_blocks.ContainsKey(block)) return true;
            return false;
        }

        foreach (var block in _blocks.Keys)
            if (block >= first && block <= last) return true;
        return false;
    }
}
