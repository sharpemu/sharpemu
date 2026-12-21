// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.GpuMemory;

namespace SharpEmu.Libs.Gpu.Images;

// A game streams a texture out by unmapping its largest levels while its descriptor still names the whole chain; it
// keeps the GPU off those levels itself. The tiled chain puts the largest levels last, so their pages are the end of
// the range. Such a level is not resident: the upload leaves its bytes out (the host level reads zero), and the game
// mapping the pages again marks the image written, so the next use uploads the whole chain.
public sealed partial class GuestImageCache
{
    private const ulong UnmappedLevelPage = 1UL << 12;

    // Guest ranges the guest unmapped and has not mapped again. Held under its own gate: unmaps and maps change it on
    // the GPU queue, and an upload reads it there.
    private readonly SpanSet _guestUnmapped = new();
    private readonly object _guestUnmappedGate = new();

    // A registered (mapped) range the guest unmaps. The kernel notifies before it removes the views, so its pages backed
    // now are the ones losing their backing. Releasing a reservation or unmapping pages that were never backed reaches
    // no registered range and removes nothing: those stay unknown holes.
    void IGuestImageStore.NoteBackingUnmapped(ulong address, ulong size)
    {
        if (!IsValidRange(address, size))
        {
            return;
        }

        var end = address + size;
        lock (_guestUnmappedGate)
        {
            if (_backing.IsBackedRange(address, size))
            {
                _guestUnmapped.Add(address, size);
                return;
            }

            for (var page = address; page < end;)
            {
                var next = Math.Min((page & ~(UnmappedLevelPage - 1)) + UnmappedLevelPage, end);
                if (_backing.IsBackedRange(page, next - page))
                {
                    _guestUnmapped.Add(page, next - page);
                }

                page = next;
            }
        }
    }

    void IGuestImageStore.NoteMapped(ulong address, ulong size)
    {
        if (!IsValidRange(address, size))
        {
            return;
        }

        lock (_guestUnmappedGate)
            _guestUnmapped.Remove(address, size);
    }

    // Every unbacked page of the range is one the guest unmapped.
    private bool HolesWereUnmappedByGuest(ulong address, ulong size)
    {
        var end = address + size;
        lock (_guestUnmappedGate)
        {
            for (var page = address & ~(UnmappedLevelPage - 1); page < end; page += UnmappedLevelPage)
            {
                var begin = Math.Max(page, address);
                var length = Math.Min(page + UnmappedLevelPage, end) - begin;
                if (!_backing.IsBackedRange(begin, length) && !_guestUnmapped.Contains(begin, length))
                {
                    return false;
                }
            }
        }

        return true;
    }

    // Pages of the range the guest mapped again whose mapping invalidation is still queued (backed, still in the unmap
    // history; a fixed map on a guest thread posts it): a buffer that covered them while they were unmapped zero-filled
    // them, so its bytes there predate the mapping. They are marked CPU-written in the buffer cache, as the queued
    // invalidation will, before an upload takes the image's bytes from such a buffer; a buffer's GPU ownership of them is
    // dropped, never downloaded over the new bytes (GuestBufferCache.MarkRemappedWithoutDownload).
    private void MarkRemappedPagesWritten(ulong address, ulong size)
    {
        List<GuestSpan> remapped;
        lock (_guestUnmappedGate)
        {
            remapped = _guestUnmapped.GetOverlappingRanges(address, size);
        }

        foreach (var range in remapped)
        {
            var end = range.Address + range.Size;
            for (var page = range.Address; page < end;)
            {
                var next = Math.Min((page & ~(UnmappedLevelPage - 1)) + UnmappedLevelPage, end);
                if (_backing.IsBackedRange(page, next - page))
                {
                    _ = _bufferCache.MarkRemappedWithoutDownload(page, next - page);
                }

                page = next;
            }
        }
    }

    // The left-out levels of a read range that is not fully backed; null when it is backed or the holes are not that.
    private List<GuestSpan>? SortUnmappedLevels(CachedImage image, in ImageRequest request, ulong readSize, uint firstLayer, out ulong heldEnd)
    {
        heldEnd = 0;
        return _backing.IsBackedRange(image.Description.Data.Address, readSize)
            ? null
            : FindUnmappedLevels(image, request, firstLayer, out heldEnd);
    }

    // The guest ranges (offsets in the image data) of the levels the guest streamed out, or null when the unbacked bytes
    // are not that: a level or layer is left out only as a whole tile transfer whose unbacked pages the guest unmapped,
    // and in every layer the left-out levels are larger than every held level. Anything else stays an upload error.
    private List<GuestSpan>? FindUnmappedLevels(CachedImage image, in ImageRequest request, uint firstLayer, out ulong heldEnd)
    {
        heldEnd = 0;
        if (firstLayer != 0 || request.Role == ImageRole.DepthTarget || image.DepthOwner.IsValid)
        {
            return null;
        }

        return FindUnmappedLevels(image.Description.Data.Address, PlanColorTransfer(image, request.Role, TransferDirection.Upload), out heldEnd);
    }

    // Whether a texture from level 0 whose range is not fully backed is one the guest streamed out: its upload leaves the
    // unmapped levels out (FindUnmappedLevels) and holds the rest.
    private bool HoldsStreamedOutLevels(in ImageDescription description)
    {
        if (description.TileMode == GuestTileMode.Linear || !HolesWereUnmappedByGuest(description.Data.Address, description.Data.Size))
        {
            return false;
        }

        var hostType = description.Type == GuestImageType.Color3D ? Silk.NET.Vulkan.ImageType.Type3D : Silk.NET.Vulkan.ImageType.Type2D;
        var hostLevels = Math.Min(description.Resources.Levels, CachedImage.MipChainLevels(hostType, description.HostExtent));
        var plan = PlanColorTransfer(description, ImageRole.Texture, TransferDirection.Upload, description.Samples, hostLevels);
        return FindUnmappedLevels(description.Data.Address, plan, out _) != null;
    }

    private List<GuestSpan>? FindUnmappedLevels(ulong address, ColorTransferPlan plan, out ulong heldEnd)
    {
        heldEnd = 0;
        if (!plan.Valid || !plan.Tiled)
        {
            return null;
        }

        var left = new List<TileTransfer>();
        foreach (var tile in plan.Tiles)
        {
            if (_backing.IsBackedRange(address + tile.TiledOffset, tile.TiledSize))
            {
                continue;
            }

            if (!HolesWereUnmappedByGuest(address + tile.TiledOffset, tile.TiledSize))
            {
                return null;
            }

            left.Add(tile);
        }

        if (left.Count == 0)
        {
            return null;
        }

        // Per layer, every left-out level must be a larger level (smaller number) than every held level.
        var lowestHeld = new Dictionary<uint, uint>();
        var highestLeft = new Dictionary<uint, uint>();
        foreach (var region in plan.Regions)
        {
            var layer = region.ImageSubresource.BaseArrayLayer;
            var level = region.ImageSubresource.MipLevel;
            var isLeft = left.Exists(tile => region.BufferOffset >= tile.LinearOffset && region.BufferOffset - tile.LinearOffset < tile.LinearSize);
            var levels = isLeft ? highestLeft : lowestHeld;
            if (!levels.TryGetValue(layer, out var current) || (isLeft ? level > current : level < current))
            {
                levels[layer] = level;
            }
        }

        if (lowestHeld.Count == 0)
        {
            return null;
        }

        foreach (var (layer, level) in highestLeft)
        {
            if (!lowestHeld.TryGetValue(layer, out var held) || level >= held)
            {
                return null;
            }
        }

        var ranges = new List<GuestSpan>(left.Count);
        heldEnd = ulong.MaxValue;
        foreach (var tile in left)
        {
            ranges.Add(new GuestSpan(tile.TiledOffset, tile.TiledSize));
            heldEnd = Math.Min(heldEnd, tile.TiledOffset);
        }

        return heldEnd == 0 ? null : ranges;
    }
}
