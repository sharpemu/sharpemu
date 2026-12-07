// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections.Concurrent;
using SharpEmu.HLE;
using SharpEmu.Libs.Gpu.Buffers;

namespace SharpEmu.Libs.Gpu.Images;

// SHARPEMU_TRACE_BRANCH_PATHS=1: why an image the worker predicted to publish was not published by the serial run.
// Every entry point tests BranchPathCounters.Enabled first.
public sealed partial class GuestImageCache
{
    [ThreadStatic]
    private static string? _downloadRefusal;

    private static readonly ConcurrentDictionary<string, byte> _publishTraceSeen = new();
    private static readonly ConcurrentDictionary<(ulong Address, ulong Size, string Caller), ResourceSlotIdentifier[]> _publishPredictions = new();

    private static bool DownloadRefused(string reason)
    {
        if (BranchPathCounters.Enabled)
            _downloadRefusal = reason;
        return false;
    }

    private static bool StencilDownloadRefused(CachedImage? depth, CachedImage association, GpuBuffer buffer)
    {
        if (BranchPathCounters.Enabled)
        {
            _downloadRefusal = depth == null ? "stencil: depth owner missing"
                : !depth.Backing.Exists ? "stencil: depth backing missing"
                : depth.Description.Metadata.StencilCompressed ? "stencil: compressed"
                : depth.Description.Samples != 1 || depth.Backing.Samples != 1 ? "stencil: multisampled"
                : "stencil: buffer does not hold the range";
        }

        return false;
    }

    private static string CallerKind(string caller) => caller.StartsWith("PublishImagesUnder", StringComparison.Ordinal) ? caller["PublishImagesUnder".Length..] : caller;

    private static string DescribeImage(ResourceSlotIdentifier id, CachedImage? image)
    {
        if (image == null)
            return $"image=slot{id.Index}/{id.Generation} (gone)";
        ref readonly var d = ref image.Description;
        var uses = image.Uses;
        return $"image=slot{id.Index}/{id.Generation} data=0x{d.Data.Address:X}+0x{d.Data.Size:X} extent={d.Extent.Width}x{d.Extent.Height}x{d.Extent.Depth} " +
            $"levels={d.Resources.Levels} layers={d.Resources.Layers} guest={d.GuestFormat} host={d.PixelFormat} tile={d.TileMode} samples={d.Samples} " +
            $"uses={(uses.Texture ? "T" : "")}{(uses.Storage ? "S" : "")}{(uses.RenderTarget ? "R" : "")}{(uses.DepthTarget ? "D" : "")}{(uses.VideoOut ? "V" : "")}";
    }

    private static void TraceLine(string text, string key)
    {
        if (_publishTraceSeen.TryAdd(key, 0))
            Console.Error.WriteLine(text);
    }

    private static void TracePublishRefused(string caller, ulong address, ulong size, ResourceSlotIdentifier id, CachedImage? image, string reason)
    {
        var kind = CallerKind(caller);
        var d = image == null ? default : image.Description;
        var key = $"R|{d.Data.Address:X}|{d.Data.Size:X}|{d.GuestFormat}|{reason}|{kind}|{(image == null ? id.Index : 0)}";
        TraceLine($"[GPU][INFO] Publish refused: caller={kind} range=0x{address:X}+0x{size:X} {DescribeImage(id, image)} reason={reason}", key);
    }

    // Worker predicate: records which images made it true, once per image and request.
    private static void TracePredicted(string caller, ulong address, ulong size, ResourceSlotIdentifier[] ids, CachedImage?[] images)
    {
        var kind = CallerKind(caller);
        _publishPredictions[(address, size, kind)] = ids;
        for (var i = 0; i < ids.Length; i++)
        {
            var d = images[i]!.Description;
            TraceLine($"[GPU][INFO] Publish predicted: caller={kind} range=0x{address:X}+0x{size:X} {DescribeImage(ids[i], images[i])}",
                $"P|{address:X}|{size:X}|{kind}|{d.Data.Address:X}|{d.Data.Size:X}");
        }
    }

    // Why this image is not in the serial selection, or null when the serial criteria select it. The caller holds the lock.
    private string? SelectionRefusal(ResourceSlotIdentifier id, CachedImage image, ulong address, ulong size, bool wholeImages, bool exactImages, HashSet<ResourceSlotIdentifier> found)
    {
        var range = image.Description.Data;
        if (!found.Contains(id))
            return "not in FindImagesInRange(pageOverlap:false) result";
        if (!image.IsGpuModified)
            return "not GpuModified at serial time";
        if (!image.Overlaps(address, size))
            return "no overlap";
        if (!(wholeImages || (exactImages && address == range.Address && size == range.Size) ||
            address > range.Address || address + size < range.Address + range.Size))
            return $"coverage: serial wholeImages={wholeImages} exact={exactImages} addressEqual={address == range.Address} sizeEqual={size == range.Size}";
        if (!image.SafeToDownload)
            return $"SafeToDownload false: bufferModified={image.IsBufferModified} cpuDirty={image.IsCpuDirty}";
        if (image.RawWriteAfterGpuWrite)
            return "RawWriteAfterGpuWrite";
        if (HasNewerHandedOverImage(id, image))
            return "newer handed-over image exists";
        return null;
    }

    // Serial selection analysis: images the worker predicate would accept, or predicted for this request, that the selection missed.
    private void TraceSelection(string caller, ulong address, ulong size, bool wholeImages, bool exactImages, List<ResourceSlotIdentifier>? selected)
    {
        var found = new HashSet<ResourceSlotIdentifier>();
        foreach (var id in FindImagesInRange(address, size, pageOverlap: false))
            found.Add(id);

        var candidates = new HashSet<ResourceSlotIdentifier>();
        foreach (var id in CollectImagesInRange(address, size))
        {
            var image = _slots[id];
            var range = image.Description.Data;
            if (image.IsGpuModified && !image.DepthOwner.IsValid && image.Overlaps(address, size) &&
                (wholeImages || (address == range.Address && size == range.Size) || address > range.Address || address + size < range.Address + range.Size) &&
                image.SafeToDownload && !image.RawWriteAfterGpuWrite && !HasNewerHandedOverImage(id, image))
                candidates.Add(id);
        }

        if (_publishPredictions.TryGetValue((address, size, CallerKind(caller)), out var predicted))
        {
            foreach (var id in predicted)
                candidates.Add(id);
        }

        foreach (var id in candidates)
        {
            if (selected != null && selected.Contains(id))
                continue;
            var image = _slots.TryGet(id);
            if (image == null)
            {
                TracePublishRefused(caller, address, size, id, null, "image vanished before the serial selection");
                continue;
            }

            var reason = SelectionRefusal(id, image, address, size, wholeImages, exactImages, found);
            TracePublishRefused(caller, address, size, id, image, "not selected: " + (reason ?? "criteria met but absent from selection"));
        }
    }

    private static string RecheckRefusal(CachedImage? image, bool newerHandedOver)
    {
        if (image == null)
            return "recheck: image vanished";
        if (!image.IsGpuModified)
            return "recheck: no longer GpuModified";
        if (!image.SafeToDownload)
            return $"recheck: SafeToDownload false: bufferModified={image.IsBufferModified} cpuDirty={image.IsCpuDirty}";
        if (image.RawWriteAfterGpuWrite)
            return "recheck: RawWriteAfterGpuWrite";
        if (newerHandedOver)
            return "recheck: newer handed-over image exists";
        return "TryDownloadImageToBuffer false: " + (_downloadRefusal ?? "unknown");
    }
}
