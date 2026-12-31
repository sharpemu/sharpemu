// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.ShaderCompiler.Vulkan;
using Silk.NET.Vulkan;

namespace SharpEmu.Libs.Gpu.Images;

// Host depth is uncompressed. Generate HTile words from the written slices only when guest memory is read.
public sealed partial class GuestImageCache
{
    private readonly record struct StaleHtile(ulong Address, ResourceSlotIdentifier Image, uint Slices, ulong SliceSize, ulong RangeSize,
        float DepthClear, byte StencilClear);

    // The registrations with stale slices, by HTile address.
    private readonly Dictionary<ulong, SurfaceMetadata> _staleHtiles = new();

    // Their ranges, replaced whole under the lock and read without it as the fast path of every read. Most reads that touch a
    // registered HTile touch one whose words are current, or memory the guest has given to a buffer since.
    private HtileRange[] _staleHtileRanges = [];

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
        if (Array.IndexOf(_staleHtileRanges, StaleRangeOf(htileAddress, found)) < 0)
        {
            RebuildStaleHtileRanges();
        }
    }

    private static HtileRange StaleRangeOf(ulong address, SurfaceMetadata metadata) => new(address, address + metadata.StaleRangeSize);

    // Called under the lock.
    private void RebuildStaleHtileRanges()
    {
        var ranges = new HtileRange[_staleHtiles.Count];
        var count = 0;
        foreach (var (address, metadata) in _staleHtiles)
        {
            ranges[count++] = StaleRangeOf(address, metadata);
        }

        Volatile.Write(ref _staleHtileRanges, ranges);
    }

    private bool OverlapsStaleHtile(ulong address, ulong size)
    {
        foreach (var range in Volatile.Read(ref _staleHtileRanges))
        {
            if (range.Begin < address + size && address < range.End)
            {
                return true;
            }
        }

        return false;
    }

    private readonly record struct HtileRange(ulong Begin, ulong End);

    // The registered HTile ranges, replaced whole under the lock whenever a registration is added, removed or invalidated, and
    // read without it: a worker decides on this, never on the stale state, which a read the render thread has yet to record
    // may still clear (or a bind it has yet to record mark).
    private HtileRange[] _htileRanges = [];
    private long _htileRangesBuilt;

    // Called under the lock after the bind registered (or kept) the HTile at the address.
    private void NoteHtileRegistered(ulong address, SurfaceMetadata metadata)
    {
        var end = address + RegisteredHtileSize(metadata);
        foreach (var range in _htileRanges)
        {
            if (range.Begin == address && range.End == end)
            {
                return;
            }
        }

        RebuildHtileRanges();
    }

    // The surface can be bound with fewer layers than still have words to write.
    private static ulong RegisteredHtileSize(SurfaceMetadata metadata) =>
        Math.Max(Math.Max(1UL, metadata.RangeSize), metadata.StaleMask == 0 ? 0 : metadata.StaleRangeSize);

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
                (ranges ??= []).Add(new HtileRange(address, address + RegisteredHtileSize(metadata)));
            }
        }

        Volatile.Write(ref _htileRanges, ranges?.ToArray() ?? []);
        Interlocked.Increment(ref _htileRangesBuilt);
        foreach (var (address, metadata) in _staleHtiles)
        {
            if (metadata.Invalidated || !_surfaceMetadata.TryGetValue(address, out var registered) || !ReferenceEquals(registered, metadata))
            {
                _staleHtiles.Remove(address);
            }
        }

        RebuildStaleHtileRanges();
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
        if (!IsValidRange(address, size) || !OverlapsStaleHtile(address, size))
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

    // Writes the HTile words of the stale slices over the range from the depth images, before the range is read. Before a command
    // rewrites the range, a slice it covers whole needs none.
    public void PublishStaleHtiles(ulong address, ulong size, bool rewrites = false)
    {
        if (SubmissionScheduler.ReadOnlyThread)
        {
            if (OverlapsRegisteredHtile(address, size))
            {
                throw SubmissionScheduler.ReadOnlyViolation("htile read");
            }

            return;
        }

        // Every buffer bind asks: the lock is for the few that touch stale words.
        if (Volatile.Read(ref _staleHtileRanges).Length == 0 || !IsValidRange(address, size) || !OverlapsStaleHtile(address, size))
        {
            return;
        }

        List<StaleHtile>? work = null;
        using (var held = _lock.Hold())
        {
            var registrations = _staleHtiles.Count;
            foreach (var (htileAddress, metadata) in _staleHtiles)
            {
                var slices = StaleSlicesIn(htileAddress, metadata, address, size);
                if (slices == 0)
                {
                    continue;
                }

                // Words that hold stencil need the stencil plane, which a color image of the depth lacks: they wait for the next depth image.
                if (metadata.DepthDescription.StencilCompressed && _slots.TryGet(metadata.StaleImage) is { Description.IsDepth: false })
                {
                    continue;
                }

                // The bits clear before the buffer is obtained, so nothing that obtains it generates them again.
                metadata.ClearStale(slices);
                (work ??= []).Add(new StaleHtile(htileAddress, metadata.StaleImage, slices, metadata.StaleSliceSize, metadata.StaleRangeSize,
                    metadata.StaleDepthClear, metadata.StaleStencilClear));
                if (metadata.StaleMask == 0) _staleHtiles.Remove(htileAddress);
            }

            if (_staleHtiles.Count != registrations) RebuildStaleHtileRanges();
        }

        if (work == null)
        {
            return;
        }

        foreach (var entry in work)
        {
            for (var slice = 0u; slice < 32; slice++)
            {
                var sliceAddress = entry.Address + slice * entry.SliceSize;
                var replaced = rewrites && address <= sliceAddress && sliceAddress + entry.SliceSize <= address + size;
                if ((entry.Slices & (1u << (int)slice)) != 0 && !replaced)
                {
                    GenerateHtileSlice(entry, slice);
                }
            }
        }
    }

    // Before the GPU writes an image over a part of a slice: the words beside the image are still read from the memory.
    private void PublishHtilesPartlyUnder(in ImageRequest request)
    {
        if (request.Role != ImageRole.Texture) PublishStaleHtiles(request.Description.Data.Address, request.Description.Data.Size, rewrites: true);
    }

    // The GPU writes an image over these words. They are older than the image, and a later read of the memory would put them over
    // it: a title that changes its render size lays its images over the HTile of the size before. Called under the lock.
    private void EndStaleHtiles(GuestSpan written)
    {
        if (!OverlapsStaleHtile(written.Address, written.Size))
        {
            return;
        }

        foreach (var (htileAddress, metadata) in _staleHtiles)
        {
            metadata.ClearStale(StaleSlicesIn(htileAddress, metadata, written.Address, written.Size));
            if (metadata.StaleMask == 0) _staleHtiles.Remove(htileAddress);
        }

        RebuildStaleHtileRanges();
    }

    private static HtileDepthEncoding? DepthEncoding(Format format) => format switch
    {
        Format.D16Unorm or Format.D16UnormS8Uint or Format.R16Unorm => HtileDepthEncoding.Unorm16,
        Format.D24UnormS8Uint => HtileDepthEncoding.Unorm24,
        Format.D32Sfloat or Format.D32SfloatS8Uint or Format.R32Sfloat or Format.R32Uint => HtileDepthEncoding.Float32,
        _ => null,
    };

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
            image.Backing.ImageType != ImageType.Type2D || image.Backing.Samples != 1 || slice >= image.Backing.Layers ||
            DepthEncoding(image.Backing.Format) is not { } encoding)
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
        var clear = Math.Clamp(entry.DepthClear, 0f, 1f);
        _tiler.GenerateHtile(image, new TilerBufferSpan(buffer.Handle, bufferOffset, entry.SliceSize), encoding, stencil, new HtileGenerationLayout
        {
            Width = width,
            Height = height,
            Slice = slice,
            ClearDepthStored = StoredClearDepth(encoding, entry.DepthClear),
            ClearStencil = entry.StencilClear,
            ClearQuantized = (uint)Math.Round(clear * 16383.0),
        });
    }
}
