// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Kernel;
using Silk.NET.Vulkan;

namespace SharpEmu.Libs.Gpu.Images;

public sealed partial class GuestImageCache
{
    private bool TryInvalidateLayers(CachedImage image, ulong address, ulong size)
    {
        var data = image.Description.Data;
        if (!image.TracksLayers || image.WatchBegin != data.Address || image.WatchEnd != data.Address + data.Size)
        {
            return false;
        }

        var (first, last) = image.InvalidateLayers(address, size);
        UnwatchLayers(image, first, last);
        return true;
    }

    private void UnwatchLayers(CachedImage image, uint first, uint last)
    {
        var unwatched = image.UnwatchedLayers!;
        var layerBytes = image.LayerBytes;
        for (var layer = first; layer <= last;)
        {
            if (unwatched.Contains(layer))
            {
                layer++;
                continue;
            }

            var begin = layer;
            while (layer <= last && !unwatched.Contains(layer))
            {
                layer++;
            }

            unwatched.Add(begin, layer - 1);
            _pages.RemoveWatch(image.Description.Data.Address + begin * layerBytes, (layer - begin) * layerBytes, blockReads: false);
        }
    }

    private void WatchLayers(CachedImage image, LayerSet unwatched)
    {
        var layerBytes = image.LayerBytes;
        var cursor = 0u;
        while (unwatched.TryNextRun(true, ref cursor, out var first, out var length))
        {
            _pages.AddWatch(image.Description.Data.Address + first * layerBytes, length * layerBytes, blockReads: false);
        }

        unwatched.Clear();
    }

    private void UnwatchRemainingLayers(CachedImage image, LayerSet unwatched)
    {
        var layerBytes = image.LayerBytes;
        var cursor = 0u;
        while (unwatched.TryNextRun(false, ref cursor, out var first, out var length))
        {
            _pages.RemoveWatch(image.Description.Data.Address + first * layerBytes, length * layerBytes, blockReads: false);
        }

        unwatched.Clear();
    }

    private bool TryKeepOtherLayers(CachedImage image, ulong address, ulong size)
    {
        var data = image.Description.Data;
        if (image.Parked || !image.TracksLayers || !KernelMemoryCompatExports.IsPrtBacking(_backing, data.Address, data.Size))
        {
            return false;
        }

        var (first, last) = image.LayersIn(address, size);
        if (!HoldsMappedLayerOutside(image, first, last))
        {
            return false;
        }

        if (!TryInvalidateLayers(image, address, size))
        {
            image.InvalidateCpuWrite(address, size);
        }

        return true;
    }

    private bool HoldsMappedLayerOutside(CachedImage image, uint first, uint last)
    {
        var address = image.Description.Data.Address;
        var layerBytes = image.LayerBytes;
        for (var layer = 0u; layer < image.Description.Resources.Layers; layer++)
        {
            if ((layer < first || layer > last) && _backing.IsBackedRange(address + layer * layerBytes, 1))
            {
                return true;
            }
        }

        return false;
    }

    private bool TryUploadLayers(CachedImage image, in ImageRequest request)
    {
        if (!image.TracksLayers || image.IsBufferModified)
        {
            return false;
        }

        var data = image.Description.Data;
        var whole = !image.OnlyLayersDirty;
        var canUploadLayers = _backing.IsBackedRange(data.Address, data.Size)
            ? !whole
            : KernelMemoryCompatExports.IsPrtBacking(_backing, data.Address, data.Size);
        if (!canUploadLayers || LayerUploadPlan(image, request) is not { } plan)
        {
            return false;
        }

        _tiler.RelieveScratchPressure();
        if (whole)
        {
            UploadLayers(image, plan, 0, image.Description.Resources.Layers);
            return true;
        }

        var cursor = 0u;
        while (image.DirtyLayers!.TryNextRun(true, ref cursor, out var first, out var count))
        {
            UploadLayers(image, plan, first, count);
        }

        return true;
    }

    private void UploadLayers(CachedImage image, ColorTransferPlan plan, uint first, uint count)
    {
        var address = image.Description.Data.Address + first * image.LayerBytes;
        var size = count * image.LayerBytes;
        var spans = new List<GuestSpan>();
        if (_backing.IsBackedRange(address, size) || !KernelMemoryCompatExports.TryGetPrtMappings(_backing, address, size, spans))
        {
            UploadLayerRun(image, plan, first, count);
            return;
        }

        var mapped = new LayerSet(image.Description.Resources.Layers);
        foreach (var span in spans)
        {
            var (begin, end) = image.LayersIn(span.Address, span.Size);
            mapped.Add(begin, end);
        }

        ClearUnmappedLayers(image, plan, first, count, mapped);
        var cursor = first;
        while (mapped.TryNextRun(true, ref cursor, out var run, out var length))
        {
            UploadLayerRun(image, plan, run, length);
        }
    }

    private static ColorTransferPlan? LayerUploadPlan(CachedImage image, in ImageRequest request)
    {
        ref readonly var info = ref image.Description;
        ColorTransferPlan plan;
        if (request.Role == ImageRole.DepthTarget)
        {
            if (info.Resources.Levels != 1 || image.Backing.Samples != 1 || GuestPixelFormats.BytesPerElement(info.GuestFormat) != info.BytesPerBlock ||
                DepthFormatRule.AspectTransferBytes(info.PixelFormat) != info.BytesPerBlock)
            {
                return null;
            }

            plan = new ColorTransferPlan
            {
                Regions = [.. DepthCopies(info, image.LayerBytes)],
                Tiles = DepthTileTransfers(info, DepthBlock(info), image.LayerBytes),
                Tiled = true,
                Valid = true,
            };
        }
        else
        {
            plan = PlanColorTransfer(image, request.Role, TransferDirection.Upload);
            if (plan.Layout.SourceSliceStride != image.LayerBytes)
            {
                return null;
            }
        }

        return plan.Valid && plan.Tiled && !plan.SwapBgra16 && plan.Tiles.Count == plan.Regions.Count ? plan : null;
    }

    private void UploadLayerRun(CachedImage image, ColorTransferPlan plan, uint first, uint count)
    {
        var pieces = new List<int>();
        for (var index = 0; index < plan.Regions.Count; index++)
        {
            if (plan.Regions[index].ImageSubresource.BaseArrayLayer - first < count)
            {
                pieces.Add(index);
            }
        }

        var begin = first * image.LayerBytes;
        var size = count * image.LayerBytes;
        MarkRemappedPagesWritten(image.Description.Data.Address + begin, size);
        UploadPieceRun(image, plan, pieces, begin, begin + size);
    }

    private void ClearUnmappedLayers(CachedImage image, ColorTransferPlan plan, uint first, uint count, LayerSet mapped)
    {
        var regions = new List<BufferImageCopy>();
        ulong size = 0;
        for (var index = 0; index < plan.Regions.Count; index++)
        {
            var region = plan.Regions[index];
            var layer = region.ImageSubresource.BaseArrayLayer;
            if (layer - first >= count || mapped.Contains(layer))
            {
                continue;
            }

            region.BufferOffset = 0;
            regions.Add(region);
            size = Math.Max(size, plan.Tiles[index].LinearSize);
        }

        if (regions.Count != 0)
        {
            UploadRegions(image, regions, _tiler.GetZeroBuffer(size));
        }
    }
}
