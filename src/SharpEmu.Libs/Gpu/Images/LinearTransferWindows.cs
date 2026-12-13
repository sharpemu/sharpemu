// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using Silk.NET.Vulkan;

namespace SharpEmu.Libs.Gpu.Images;

// A part of a tiled transfer whose linear bytes lie together. Its offsets start at the window's own scratch.
internal readonly record struct LinearTransferWindow(List<BufferImageCopy> Regions, List<TileTransfer> Tiles, ulong Size);

// Splits a tiled transfer by its linear bytes, so the linear scratch holds one window at a time instead of the whole image.
internal static class LinearTransferWindows
{
    // Covers the texel sizes and the offset alignment of the buffer copies.
    private const ulong BaseAlignment = 16;

    // Tiles whose linear ranges interleave (the levels of one volume slab) stay together, whatever the limit.
    public static List<LinearTransferWindow> Split(List<BufferImageCopy> regions, List<TileTransfer> tiles, ulong limit)
    {
        var orderedTiles = tiles.OrderBy(static tile => tile.LinearOffset).ToList();
        var orderedRegions = regions.OrderBy(static region => region.BufferOffset).ToList();
        var windows = new List<LinearTransferWindow>();
        var region = 0;
        for (var first = 0; first < orderedTiles.Count;)
        {
            var start = orderedTiles[first].LinearOffset & ~(BaseAlignment - 1);
            var end = start;
            var next = first;
            while (next < orderedTiles.Count)
            {
                // The next group of interleaved tiles.
                var groupEnd = orderedTiles[next].LinearOffset + orderedTiles[next].LinearSize;
                var group = next + 1;
                while (group < orderedTiles.Count && orderedTiles[group].LinearOffset < groupEnd)
                {
                    groupEnd = Math.Max(groupEnd, orderedTiles[group].LinearOffset + orderedTiles[group].LinearSize);
                    group++;
                }

                if (next != first && groupEnd - start > limit)
                {
                    break;
                }

                end = groupEnd;
                next = group;
            }

            var windowTiles = new List<TileTransfer>(next - first);
            for (var index = first; index < next; index++)
            {
                var tile = orderedTiles[index];
                tile.LinearOffset -= start;
                windowTiles.Add(tile);
            }

            var windowRegions = new List<BufferImageCopy>();
            for (; region < orderedRegions.Count &&
                (next == orderedTiles.Count || orderedRegions[region].BufferOffset < orderedTiles[next].LinearOffset); region++)
            {
                var copy = orderedRegions[region];
                copy.BufferOffset -= start;
                windowRegions.Add(copy);
            }

            windows.Add(new LinearTransferWindow(windowRegions, windowTiles, end - start));
            first = next;
        }

        return windows;
    }
}
