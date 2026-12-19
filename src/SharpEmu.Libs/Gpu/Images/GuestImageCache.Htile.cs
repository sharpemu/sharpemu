// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.ShaderCompiler.Vulkan;
using Silk.NET.Vulkan;

namespace SharpEmu.Libs.Gpu.Images;

// The HTile words of depth the host renders to. The DB keeps the HTile of a depth target up to date as it renders; the host
// keeps depth uncompressed and writes none, so a guest shader that reads the words (Rayman Legends Retold classifies tiles by
// ZMask) found stale bytes. A bind that writes depth marks its slices stale; the words are generated from the depth image
// when something reads the memory (PublishStaleHtiles), so a target the guest never reads costs nothing.
public sealed partial class GuestImageCache
{
    private readonly record struct StaleHtile(ulong Address, ResourceSlotIdentifier Image, uint Slices, ulong SliceSize, ulong RangeSize,
        float DepthClear, byte StencilClear);

    // The registrations with stale slices, by HTile address; the count is read without the lock as the fast path of every read.
    // An entry can outlive its registration: PublishStaleHtiles drops it.
    private readonly Dictionary<ulong, SurfaceMetadata> _staleHtiles = new();
    private int _staleHtileCount;

    // Only a single-sample bind of mip 0 is kept, and only its slices below 32 (the width of the stale mask); multisampled
    // targets and the HTile of other mips lie out differently and stay unmaintained, as before the words were generated.
    internal static bool HtileIsMaintained(uint samples, uint baseLevel) => samples == 1 && baseLevel == 0;

    // A bind that writes depth leaves the HTile of the layers it renders to behind the image.
    internal void MarkHtileStale(ulong htileAddress, uint firstLayer, uint layerCount, ResourceSlotIdentifier image, ulong sliceSize,
        ulong rangeSize, float depthClear, byte stencilClear)
    {
        if (SubmissionScheduler.ReadOnlyThread)
        {
            throw SubmissionScheduler.ReadOnlyViolation("htile publication");
        }

        using var held = _lock.Hold();
        if (!_surfaceMetadata.TryGetValue(htileAddress, out var found) || found.Kind != SurfaceMetadataKind.HTile || found.Invalidated)
        {
            return;
        }

        for (var layer = firstLayer; layer < firstLayer + layerCount && layer < 32; layer++)
        {
            found.MarkSliceStale(layer);
        }

        if (found.StaleMask == 0)
        {
            return;
        }

        found.StaleImage = image;
        found.StaleSliceSize = sliceSize;
        found.StaleRangeSize = rangeSize;
        found.StaleDepthClear = depthClear;
        found.StaleStencilClear = stencilClear;
        _staleHtiles[htileAddress] = found;
        Volatile.Write(ref _staleHtileCount, _staleHtiles.Count);
    }

    private readonly record struct HtileRange(ulong Begin, ulong End);

    // The registered HTile ranges, replaced whole under the lock whenever a registration is added, removed or invalidated, and
    // read without it: a worker decides on this, never on the stale state, which a read the render thread has yet to record
    // may still clear (or a bind it has yet to record mark).
    private HtileRange[] _htileRanges = [];

    // Called under the lock after the bind registered (or kept) the HTile at the address.
    private void NoteHtileRegistered(ulong address, SurfaceMetadata metadata)
    {
        var end = address + Math.Max(1UL, metadata.RangeSize);
        foreach (var range in _htileRanges)
        {
            if (range.Begin == address && range.End == end)
            {
                return;
            }
        }

        RebuildHtileRanges();
    }

    // Called under the lock after the registration at the address was removed, replaced or invalidated.
    private void RefreshHtileRanges(ulong address)
    {
        foreach (var range in _htileRanges)
        {
            if (range.Begin == address)
            {
                RebuildHtileRanges();
                return;
            }
        }
    }

    private void RebuildHtileRanges()
    {
        List<HtileRange>? ranges = null;
        foreach (var (address, metadata) in _surfaceMetadata)
        {
            if (metadata.Kind == SurfaceMetadataKind.HTile && !metadata.Invalidated)
            {
                (ranges ??= []).Add(new HtileRange(address, address + Math.Max(1UL, metadata.RangeSize)));
            }
        }

        Volatile.Write(ref _htileRanges, ranges?.ToArray() ?? []);
    }

    // Whether the range touches a registered HTile, stale or not: a worker reading it goes serial, and the render thread decides
    // in stream order whether words are generated first.
    public bool OverlapsRegisteredHtile(ulong address, ulong size)
    {
        var end = address + size;
        foreach (var range in Volatile.Read(ref _htileRanges))
        {
            if (address < range.End && range.Begin < end)
            {
                return true;
            }
        }

        return false;
    }

    // The stale slices of a registration whose words lie in [address, address + size).
    private static uint StaleSlicesIn(ulong htileAddress, SurfaceMetadata metadata, ulong address, ulong size)
    {
        var mask = metadata.StaleMask;
        if (mask == 0 || metadata.Invalidated || metadata.StaleSliceSize == 0 || address >= htileAddress + metadata.StaleRangeSize ||
            address + size <= htileAddress)
        {
            return 0;
        }

        var first = address <= htileAddress ? 0UL : (address - htileAddress) / metadata.StaleSliceSize;
        var last = (Math.Min(address + size, htileAddress + metadata.StaleRangeSize) - 1 - htileAddress) / metadata.StaleSliceSize;
        if (first > 31)
        {
            return 0;
        }

        var through = last >= 31 ? uint.MaxValue : (1u << (int)(last + 1)) - 1;
        return mask & through & ~((1u << (int)first) - 1);
    }

    // Whether the live state has stale words under the range: the render thread's view, not a worker's.
    public bool HasStaleHtile(ulong address, ulong size)
    {
        if (Volatile.Read(ref _staleHtileCount) == 0 || !IsValidRange(address, size))
        {
            return false;
        }

        using var held = _lock.Read();
        foreach (var (htileAddress, metadata) in _staleHtiles)
        {
            if (StaleSlicesIn(htileAddress, metadata, address, size) != 0)
            {
                return true;
            }
        }

        return false;
    }

    // Writes the HTile words of the stale slices over the range from the depth images, before the range is read.
    public void PublishStaleHtiles(ulong address, ulong size)
    {
        if (SubmissionScheduler.ReadOnlyThread)
        {
            if (OverlapsRegisteredHtile(address, size))
            {
                throw SubmissionScheduler.ReadOnlyViolation("htile read");
            }

            return;
        }

        if (Volatile.Read(ref _staleHtileCount) == 0 || !IsValidRange(address, size))
        {
            return;
        }

        List<StaleHtile>? work = null;
        using (var held = _lock.Hold())
        {
            List<ulong>? gone = null;
            foreach (var (htileAddress, metadata) in _staleHtiles)
            {
                if (!_surfaceMetadata.TryGetValue(htileAddress, out var registered) || !ReferenceEquals(registered, metadata) ||
                    metadata.Kind != SurfaceMetadataKind.HTile || metadata.Invalidated || metadata.StaleMask == 0)
                {
                    (gone ??= []).Add(htileAddress);
                    continue;
                }

                var slices = StaleSlicesIn(htileAddress, metadata, address, size);
                if (slices == 0)
                {
                    continue;
                }

                // The bits clear before the buffer is obtained, so nothing that obtains it generates them again.
                metadata.ClearStale(slices);
                (work ??= []).Add(new StaleHtile(htileAddress, metadata.StaleImage, slices, metadata.StaleSliceSize, metadata.StaleRangeSize,
                    metadata.StaleDepthClear, metadata.StaleStencilClear));
                if (metadata.StaleMask == 0)
                {
                    (gone ??= []).Add(htileAddress);
                }
            }

            if (gone != null)
            {
                foreach (var htileAddress in gone)
                {
                    _staleHtiles.Remove(htileAddress);
                }

                Volatile.Write(ref _staleHtileCount, _staleHtiles.Count);
            }
        }

        if (work == null)
        {
            return;
        }

        foreach (var entry in work)
        {
            for (var slice = 0u; slice < 32; slice++)
            {
                if ((entry.Slices & (1u << (int)slice)) != 0)
                {
                    GenerateHtileSlice(entry, slice);
                }
            }
        }
    }

    private static bool TryDepthEncoding(Format format, out HtileDepthEncoding encoding, out uint depthBytes)
    {
        switch (format)
        {
            case Format.D16Unorm:
            case Format.D16UnormS8Uint:
                encoding = HtileDepthEncoding.Unorm16;
                depthBytes = 2;
                return true;
            case Format.X8D24UnormPack32:
            case Format.D24UnormS8Uint:
                encoding = HtileDepthEncoding.Unorm24;
                depthBytes = 4;
                return true;
            case Format.D32Sfloat:
            case Format.D32SfloatS8Uint:
                encoding = HtileDepthEncoding.Float32;
                depthBytes = 4;
                return true;
            default:
                encoding = default;
                depthBytes = 0;
                return false;
        }
    }

    // The clear depth as the host image stores it, so quantisation of a 16 or 24-bit image does not read as a written pixel.
    private static uint StoredClearDepth(HtileDepthEncoding encoding, float clear) => encoding switch
    {
        HtileDepthEncoding.Unorm16 => (uint)Math.Round(Math.Clamp((double)clear, 0.0, 1.0) * 65535.0),
        HtileDepthEncoding.Unorm24 => (uint)Math.Round(Math.Clamp((double)clear, 0.0, 1.0) * 16777215.0),
        _ => BitConverter.SingleToUInt32Bits(clear),
    };

    private void GenerateHtileSlice(in StaleHtile entry, uint slice)
    {
        // A depth image that is gone leaves nothing to generate from: the words stay as the guest left them.
        var sliceAddress = entry.Address + slice * entry.SliceSize;
        if ((slice + 1) * entry.SliceSize > entry.RangeSize)
        {
            return;
        }

        var (buffer, bufferOffset) = _bufferCache.ObtainBufferForGpuSurfaceState(sliceAddress, entry.SliceSize);
        using var held = _lock.Hold();
        if (_slots.TryGet(entry.Image) is not { Registered: true } image || !image.Backing.Exists || image.DepthOwner.IsValid ||
            !image.Description.IsDepth || image.Backing.Samples != 1 || slice >= image.Backing.Layers ||
            !TryDepthEncoding(image.Backing.Format, out var encoding, out var depthBytes))
        {
            return;
        }

        var width = image.Backing.Extent.Width;
        var height = image.Backing.Extent.Height;
        if (width == 0 || height == 0 || HtileAddressing.SliceSize(width, height) != entry.SliceSize)
        {
            return;
        }

        var stencil = image.Description.Metadata.StencilCompressed &&
                      (ViewFormatRules.FullAspects(image.Backing.Format) & ImageAspectFlags.StencilBit) != 0;
        var texels = (ulong)width * height;
        var stencilOffset = (texels * depthBytes + 255) & ~255UL;
        var linear = _tiler.GetScratchBuffer(stencil ? stencilOffset + texels : texels * depthBytes);
        var copies = new BufferImageCopy[stencil ? 2 : 1];
        copies[0] = new BufferImageCopy
        {
            BufferOffset = linear.Offset,
            ImageSubresource = new ImageSubresourceLayers(ImageAspectFlags.DepthBit, 0, slice, 1),
            ImageExtent = new Extent3D(width, height, 1),
        };
        if (stencil)
        {
            copies[1] = copies[0];
            copies[1].BufferOffset = linear.Offset + stencilOffset;
            copies[1].ImageSubresource = new ImageSubresourceLayers(ImageAspectFlags.StencilBit, 0, slice, 1);
        }

        image.DownloadToBuffer(copies, linear.Buffer, linear.Offset, linear.Size);
        var clear = Math.Clamp(entry.DepthClear, 0f, 1f);
        _tiler.GenerateHtile(linear, new TilerBufferSpan(buffer.Handle, bufferOffset, entry.SliceSize), encoding, stencil, new HtileGenerationLayout
        {
            Width = width,
            Height = height,
            Slice = slice,
            StencilOffset = (uint)stencilOffset,
            ClearDepthStored = StoredClearDepth(encoding, entry.DepthClear),
            ClearStencil = entry.StencilClear,
            ClearQuantized = (uint)Math.Round(clear * 16383.0),
        });
    }
}
