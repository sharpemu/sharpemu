// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Text;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.Buffers;

namespace SharpEmu.Libs.Gpu.Images;

// SHARPEMU_TRACE_GUEST_UPLOADS=1: a texture filled from guest bytes, with the images and buffers the GPU may have written over its range.
public sealed partial class GuestImageCache
{
    internal static readonly bool GuestUploadTraceEnabled = string.Equals(
        Environment.GetEnvironmentVariable("SHARPEMU_TRACE_GUEST_UPLOADS"), "1", StringComparison.Ordinal);

    private const int GuestUploadLineLimit = int.MaxValue;
    private const int GuestUploadOverlapLimit = int.MaxValue;
    private const uint GuestUploadMinWidth = 256;

    private static readonly GuestUploadLogLimiter UploadLines = new(GuestUploadLineLimit, 3);
    private static readonly GuestUploadLogLimiter UploadSkipLines = new(GuestUploadLineLimit, 2);
    private static readonly GuestUploadLogLimiter DetilePaths = new(int.MaxValue, 1);

    private static bool TracesGuestUpload(CachedImage image, ImageRole role) =>
        GuestUploadTraceEnabled && role is ImageRole.Texture or ImageRole.StorageImage &&
        image.Description.Extent.Width >= GuestUploadMinWidth && !UploadLines.Exhausted;

    private static string UsesText(CachedImage image)
    {
        var uses = image.Uses;
        if (!uses.Texture && !uses.Storage && !uses.RenderTarget && !uses.DepthTarget && !uses.VideoOut) return "none";
        var text = new StringBuilder();
        if (uses.RenderTarget) text.Append("render_target,");
        if (uses.DepthTarget) text.Append("depth,");
        if (uses.Storage) text.Append("storage,");
        if (uses.Texture) text.Append("texture,");
        if (uses.VideoOut) text.Append("videoout,");
        return text.ToString(0, text.Length - 1);
    }

    private void TraceGuestUpload(ResourceSlotIdentifier imageIdentifier, CachedImage image, in ImageRequest request, string reason, string uploadPath)
    {
        ref readonly var info = ref image.Description;
        var held = info.HeldGuestRange;
        var firstPopulation = image.GuestUploadCount == 0;
        image.GuestUploadCount++;
        var reasonText = firstPopulation ? "first-population/" + reason : reason;
        var key = GuestUploadLogLimiter.Key(info.Data.Address, info.Data.Size, (uint)info.GuestFormat, info.Extent.Width, info.Extent.Height,
            HashCode.Combine(reasonText, uploadPath, (uint)info.PixelFormat, (uint)info.TileMode));
        if (!UploadLines.TryAdmit(key)) return;

        var text = new StringBuilder(512);
        text.Append("[GPU][INFO] Guest upload: slot=").Append(imageIdentifier)
            .Append(" role=").Append(request.Role).Append(" uses=").Append(UsesText(image))
            .Append(" data=0x").Append(info.Data.Address.ToString("X")).Append("+0x").Append(info.Data.Size.ToString("X"))
            .Append(" held=0x").Append(held.Address.ToString("X")).Append("+0x").Append(held.Size.ToString("X"))
            .Append(" extent=").Append(info.Extent.Width).Append('x').Append(info.Extent.Height).Append('x').Append(info.Extent.Depth)
            .Append(" levels=").Append(info.Resources.Levels).Append(" layers=").Append(info.Resources.Layers)
            .Append(" guest=").Append(info.GuestFormat).Append('(').Append((uint)info.GuestFormat).Append(')')
            .Append(" host=").Append(info.PixelFormat).Append(" tile=").Append(info.TileMode).Append("(0x").Append(((uint)info.TileMode).ToString("X")).Append(')')
            .Append(" bpe=").Append(info.BytesPerBlock).Append(" pitch=").Append(info.Pitch).Append(" samples=").Append(info.Samples)
            .Append(" why=").Append(reasonText).Append(" path=").Append(uploadPath)
            .Append(" cpuDirty=").Append(image.IsDefinitelyCpuDirty).Append(" maybeDirty=").Append(image.IsMaybeCpuDirty)
            .Append(" bufferModified=").Append(image.IsBufferModified)
            .Append(" lastCpuWrite=0x").Append(image.LastCpuWriteAddress.ToString("X")).Append("+0x").Append(image.LastCpuWriteSize.ToString("X"))
            .Append(" uploads=").Append(image.GuestUploadCount).Append(" tick=").Append(_scheduler.CurrentTick);
        lock (UploadLines)
        {
            Console.Error.WriteLine(text.ToString());
            AppendOverlaps(imageIdentifier, image, held);
            if (UploadLines.Exhausted) Console.Error.WriteLine($"[GPU][INFO] Guest upload: limit={GuestUploadLineLimit}. Further uploads are omitted.");
        }
    }

    // A command copy of at least 64 KiB: the images over its source, and whether each can publish its contents first.
    internal void TraceDmaSource(ulong source, ulong destination, ulong size, bool gpuImageBytes)
    {
        if (!GuestUploadTraceEnabled || size < 0x10000) return;
        using var held = _lock.Hold();
        var text = new StringBuilder();
        text.Append("[GPU][INFO] Command copy: src=0x").Append(source.ToString("X")).Append(" dst=0x").Append(destination.ToString("X"))
            .Append(" size=0x").Append(size.ToString("X")).Append(" srcGpuImageBytes=").Append(gpuImageBytes)
            .Append(" srcGpuDirtyBytes=").Append(_bufferCache.HasGpuDirtyBytes(source, size)).Append(" tick=").Append(_scheduler.CurrentTick).AppendLine();
        _slots.ForEach((identifier, image) =>
        {
            if (!image.Registered || ImageDescription.IsEmptyRange(image.Description.Data) || !image.Overlaps(source, size)) return;
            ref readonly var o = ref image.Description;
            text.Append("[GPU][INFO]   source image slot=").Append(identifier).Append(" data=0x").Append(o.Data.Address.ToString("X")).Append("+0x").Append(o.Data.Size.ToString("X"))
                .Append(" extent=").Append(o.Extent.Width).Append('x').Append(o.Extent.Height).Append(" guest=").Append(o.GuestFormat).Append(" tile=").Append(o.TileMode)
                .Append(" uses=").Append(UsesText(image)).Append(" gpuModified=").Append(image.IsGpuModified).Append(" safeToDownload=").Append(image.SafeToDownload)
                .Append(" bufferModified=").Append(image.IsBufferModified).Append(" cpuDirty=").Append(image.IsCpuDirty)
                .Append(" rawWriteAfterGpuWrite=").Append(image.RawWriteAfterGpuWrite)
                .Append(" newerHandedOver=").Append(image.IsGpuModified && HasNewerHandedOverImage(identifier, image))
                .Append(" depthOwner=").Append(image.DepthOwner.IsValid).Append(" gpuSeq=").Append(image.GpuWriteSequence).AppendLine();
        });
        Console.Error.Write(text.ToString());
    }

    private void AppendOverlaps(ResourceSlotIdentifier imageIdentifier, CachedImage image, GuestSpan held)
    {
        var shown = 0;
        var total = 0;
        _slots.ForEach((identifier, other) =>
        {
            if (identifier == imageIdentifier || !other.Registered || ImageDescription.IsEmptyRange(other.Description.Data) ||
                !other.Overlaps(held.Address, held.Size)) return;
            total++;
            if (shown >= GuestUploadOverlapLimit) return;
            shown++;
            ref readonly var o = ref other.Description;
            var gpuDirtyBytes = _bufferCache.HasGpuDirtyBytes(o.Data.Address, o.Data.Size);
            Console.Error.WriteLine(
                $"[GPU][INFO]   overlap image slot={identifier} data=0x{o.Data.Address:X}+0x{o.Data.Size:X} extent={o.Extent.Width}x{o.Extent.Height}x{o.Extent.Depth} " +
                $"levels={o.Resources.Levels} layers={o.Resources.Layers} guest={o.GuestFormat} host={o.PixelFormat} tile={o.TileMode} uses={UsesText(other)} " +
                $"gpuModified={other.IsGpuModified} writtenBack={(!other.IsGpuModified && !gpuDirtyBytes ? "yes" : "no")} gpuDirtyBytesInBuffers={gpuDirtyBytes} " +
                $"bufferHoldsGpu={other.BufferHoldsGpuContents} bufferModified={other.IsBufferModified} cpuDirty={other.IsCpuDirty} readbackWindow={other.HasReadbackWindow} " +
                $"gpuSeq={other.GpuWriteSequence} lastAccessTick={other.LastAccessTick}");
        });
        if (total > shown) Console.Error.WriteLine($"[GPU][INFO]   overlap images: {total - shown} more not shown");

        shown = 0;
        total = 0;
        _bufferCache.ForEachBuffer(buffer =>
        {
            if (buffer.RangeSize == 0 || buffer.RangeBegin >= held.Address + held.Size || held.Address >= buffer.RangeEnd) return;
            total++;
            if (shown >= GuestUploadOverlapLimit) return;
            shown++;
            var begin = Math.Max(buffer.RangeBegin, held.Address);
            var end = Math.Min(buffer.RangeEnd, held.Address + held.Size);
            var gpuDirtyBytes = _bufferCache.HasGpuDirtyBytes(begin, end - begin);
            Console.Error.WriteLine(
                $"[GPU][INFO]   overlap buffer usage={buffer.Usage} range=0x{buffer.RangeBegin:X}+0x{buffer.RangeSize:X} intersect=0x{begin:X}+0x{end - begin:X} " +
                $"gpuDirtyBytes={gpuDirtyBytes} writtenBack={(!gpuDirtyBytes ? "yes" : "no")} lastGpuWriteTick={buffer.LastGpuWriteTickIn(buffer.Offset(begin), end - begin)} " +
                $"everGpuWritten={_bufferCache.EverGpuWritten(begin, end - begin)}");
        });
        if (total > shown) Console.Error.WriteLine($"[GPU][INFO]   overlap buffers: {total - shown} more not shown");
    }

    // The lookup did not copy a cached image into the one that is about to be uploaded from guest memory.
    private void TraceOverlapNoCopy(in ImageDescription requested, ImageRole role, CachedImage cached, string reason)
    {
        if (!GuestUploadTraceEnabled || requested.Extent.Width < GuestUploadMinWidth || UploadSkipLines.Exhausted) return;
        ref readonly var c = ref cached.Description;
        var key = GuestUploadLogLimiter.Key(requested.Data.Address, requested.Data.Size, (uint)requested.GuestFormat, requested.Extent.Width, requested.Extent.Height,
            HashCode.Combine(reason, c.Data.Address, c.Data.Size, (uint)c.PixelFormat));
        if (!UploadSkipLines.TryAdmit(key)) return;
        Console.Error.WriteLine(
            $"[GPU][INFO] Guest upload overlap not copied: reason={reason} role={role} gpuModified={cached.IsGpuModified} " +
            $"requested=0x{requested.Data.Address:X}+0x{requested.Data.Size:X} {requested.Extent.Width}x{requested.Extent.Height} guest={requested.GuestFormat} host={requested.PixelFormat} tile={requested.TileMode} bpe={requested.BytesPerBlock} " +
            $"cached=0x{c.Data.Address:X}+0x{c.Data.Size:X} {c.Extent.Width}x{c.Extent.Height} guest={c.GuestFormat} host={c.PixelFormat} tile={c.TileMode} bpe={c.BytesPerBlock} uses={UsesText(cached)}");
    }

    private static void TraceDetilePath(CachedImage image, bool tiled, int tiles, ulong linearSize)
    {
        if (!GuestUploadTraceEnabled) return;
        ref readonly var info = ref image.Description;
        var key = GuestUploadLogLimiter.Key((uint)info.GuestFormat, (uint)info.TileMode, info.BytesPerBlock, tiled ? 1u : 0u, 0, 0);
        if (!DetilePaths.TryAdmit(key)) return;
        Console.Error.WriteLine(
            $"[GPU][INFO] Guest detile path: guest={info.GuestFormat}({(uint)info.GuestFormat}) host={info.PixelFormat} tile={info.TileMode}(0x{(uint)info.TileMode:X}) " +
            $"bpe={info.BytesPerBlock} samples={info.Samples} gpuTiler={tiled} firstTiles={tiles} linearSize=0x{linearSize:X} example={info.Extent.Width}x{info.Extent.Height} pitch={info.Pitch}");
    }
}
