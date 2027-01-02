// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.GpuMemory;

namespace SharpEmu.Libs.Gpu.Images;

// A title can fill the small levels of a texture with a shader and read the large ones from disk into guest memory. What the
// GPU wrote is only in the image, so a guest write into one level must not make the image take the others from memory.
public sealed partial class GuestImageCache
{
    // The levels that lie before the written one stay valid and watched; it and those after it are taken from memory again.
    private bool TryInvalidateLevels(CachedImage image, ulong address, ulong size)
    {
        ref readonly var info = ref image.Description;
        var data = info.Data;
        if (!image.IsGpuModified || image.RawWriteAfterGpuWrite || image.IsBufferModified || image.IsMaybeCpuDirty || image.DepthOwner.IsValid ||
            info.Resources is not { Levels: > 1, Layers: 1 } || info.FirstLevel != 0 || !info.IsTiled || info.IsDepth || info.IsVolume ||
            info.Metadata.Compression != DisplayCompression.Uncompressed || image.WatchBegin != data.Address || address < data.Address)
        {
            return false;
        }

        var levels = (int)Math.Min(info.Resources.Levels, ImageDescription.MaxLevels);
        var start = 0ul;
        for (var level = 0; level < levels; level++)
        {
            var offset = info.MipLayout[level].Offset;
            if (offset <= address - data.Address)
            {
                start = Math.Max(start, offset);
            }
        }

        if (start == 0 || start % TrackerLayout.PageBytes != 0)
        {
            return false;
        }

        for (var level = 0; level < levels; level++)
        {
            var layout = info.MipLayout[level];
            if (layout.Offset < start && layout.Offset + layout.Size > start)
            {
                return false;
            }
        }

        image.InvalidateLevelsFrom(start, address, size);
        var unwatched = data.Address + start;
        if (unwatched < image.WatchEnd)
        {
            var watchEnd = image.WatchEnd;
            image.WatchEnd = unwatched;
            _pages.RemoveWatch(unwatched, watchEnd - unwatched, blockReads: false);
        }

        return true;
    }

    private bool TryUploadLevels(CachedImage image, in ImageRequest request)
    {
        var kept = image.KeptLevelBytes;
        var data = image.Description.Data;
        if (kept == 0 || image.IsBufferModified || !_backing.IsBackedRange(data.Address + kept, data.Size - kept))
        {
            return false;
        }

        var plan = PlanColorTransfer(image, request.Role, TransferDirection.Upload);
        if (!plan.Valid || !plan.Tiled || plan.SwapBgra16 || plan.Tiles.Count != plan.Regions.Count)
        {
            return false;
        }

        var pieces = new List<int>();
        for (var index = 0; index < plan.Tiles.Count; index++)
        {
            if (plan.Tiles[index].TiledOffset >= kept)
            {
                pieces.Add(index);
            }
        }

        if (pieces.Count != 0)
        {
            _tiler.RelieveScratchPressure();
            MarkRemappedPagesWritten(data.Address + kept, data.Size - kept);
            UploadPieceRun(image, plan, pieces, kept, data.Size);
        }

        image.SetGuestPieceHashes(null);
        return true;
    }
}
