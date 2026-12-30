// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.GpuMemory;
using static SharpEmu.HLE.GpuMemory.TrackerLayout;

namespace SharpEmu.Libs.Gpu.Buffers;

// Protected by the report gate. Uploads usually cover whole pages. Only a partly covered page needs a bit per byte.
internal sealed class ReadBackSet
{
    private sealed class Block
    {
        public PageMask Full;
        public PageMask Partial;
    }

    private readonly Block?[] _blocks = new Block?[BlockCount];
    private readonly Dictionary<ulong, ulong[]> _bytes = [];

    public void Clear()
    {
        Array.Clear(_blocks);
        _bytes.Clear();
    }

    public void Add(ulong address, ulong size) => Set(address, size, true);

    public void Remove(ulong address, ulong size) => Set(address, size, false);

    private void Set(ulong address, ulong size, bool add)
    {
        var end = Math.Min(address + size, SpaceBytes);
        for (var page = address & ~(PageBytes - 1); page < end; page += PageBytes)
        {
            ref var block = ref _blocks[page / BlockBytes];
            if (block is null)
            {
                if (!add) continue;
                block = new Block();
            }

            var index = (int)(page % BlockBytes / PageBytes);
            var full = block.Full.Get(index);
            var partial = block.Partial.Get(index);
            if (!partial && full == add) continue;
            if (page < address || page + PageBytes > end)
            {
                if (!partial)
                {
                    var bits = new ulong[PageBytes / 64];
                    if (full) Array.Fill(bits, ulong.MaxValue);
                    _bytes.Add(page, bits);
                    block.Partial.Set(index);
                    block.Full.Unset(index);
                }

                var bytes = _bytes[page];
                var first = (int)(Math.Max(page, address) - page);
                var stop = (int)Math.Min(end - page, PageBytes);
                for (var word = first / 64; word <= (stop - 1) / 64; word++)
                {
                    var mask = Mask(word, first, stop);
                    if (add) bytes[word] |= mask;
                    else bytes[word] &= ~mask;
                }

                if (bytes.AsSpan().ContainsAnyExcept(add ? ulong.MaxValue : 0UL)) continue;
            }

            if (block.Partial.Get(index))
            {
                _bytes.Remove(page);
                block.Partial.Unset(index);
            }
            if (add) block.Full.Set(index);
            else block.Full.Unset(index);
        }
    }

    private static ulong Mask(int word, int first, int stop) =>
        (ulong.MaxValue << Math.Max(0, first - word * 64)) & (ulong.MaxValue >> Math.Max(0, (word + 1) * 64 - stop));

    public bool Contains(ulong address, ulong size) => address < SpaceBytes && size <= SpaceBytes - address && Test(address, size, all: true);

    public bool Overlaps(ulong address, ulong size) => Test(address, size, all: false);

    private bool Test(ulong address, ulong size, bool all)
    {
        var end = Math.Min(address + size, SpaceBytes);
        for (var start = address; start < end;)
        {
            var blockBase = start & ~(BlockBytes - 1);
            var next = Math.Min(end, blockBase + BlockBytes);
            var block = _blocks[start / BlockBytes];
            if (block is null)
            {
                if (all) return false;
                start = next;
                continue;
            }

            var first = (int)((start - blockBase) / PageBytes);
            var stop = (int)((next - blockBase + PageBytes - 1) / PageBytes);
            if (!all && block.Full.AnyInRange(first, stop)) return true;
            if (all ? !block.Full.AllInRange(first, stop) : block.Partial.AnyInRange(first, stop))
            {
                for (var index = first; index < stop; index++)
                {
                    if (block.Full.Get(index)) continue;
                    if (!block.Partial.Get(index))
                    {
                        if (all) return false;
                        continue;
                    }

                    var page = blockBase + (ulong)index * PageBytes;
                    var from = (int)(Math.Max(page, start) - page);
                    var to = (int)Math.Min(next - page, PageBytes);
                    if (from == 0 && to == (int)PageBytes) return !all;
                    var bytes = _bytes[page];
                    for (var word = from / 64; word <= (to - 1) / 64; word++)
                    {
                        var mask = Mask(word, from, to);
                        if (all ? (bytes[word] & mask) != mask : (bytes[word] & mask) != 0) return !all;
                    }
                }
            }
            start = next;
        }

        return all;
    }

    // Readback windows are aligned and fit in one tracker block. Only whole pages can go back to the CPU.
    public PageMask FullPages(ulong window, ulong size)
    {
        if (window >= SpaceBytes || _blocks[window / BlockBytes] is not { } block) return default;
        var first = (int)(window % BlockBytes / PageBytes);
        return new PageMask(block.Full, first, first + (int)(size / PageBytes));
    }
}
