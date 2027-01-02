// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.Libs.Gpu.Buffers;

// ImagePages: an image shares a tracker page with the range; ImageBytes: an image overlaps its bytes.
public readonly record struct ImageRegionInfo(bool ImagePages, bool ImageBytes, bool GpuImageBytes);

// Image-cache operations used by the buffer cache.
public interface IGuestImageCache
{
    ImageRegionInfo QueryRegion(ulong address, ulong size);

    bool ClearMetadata(ulong address, uint? word = null, ulong size = 0);

    bool MayOverlapMetadata(ulong address, ulong size);

    bool OverlapsDccMetadata(ulong address, ulong size);

    bool OverlapsRegisteredHtile(ulong address, ulong size) => false;

    // DCC clear keys reached guest memory over the range in stream order (GuestImageCache.NoteMetadataBytesWritten).
    void NoteMetadataBytesWritten(ulong address, ulong size) { }

    void TraceMetadataFill(ulong address, ulong size, uint value) { }

    // Records a memory write for the image-clear trace; see docs/image-clear-tracing.md.
    void TraceGuestWrite(string operation, ulong address, ulong size, ulong source = 0, ulong shaderHash = 0) { }

    void InvalidateMemory(ulong address, ulong size);

    // Before the GPU thread writes a stream store into guest memory itself, over bytes no image in use holds.
    void NoteStoreIntoBacking(ulong address, ulong size) { }

    // Whether the contents of an image are still on their way to these bytes.
    bool AwaitsGuestWrites(ulong address, ulong size) => false;

    void InvalidateMemoryFromGpu(ulong address, ulong size);

    // The same where the images were published already. One whose rows are to return keeps the ownership.
    void InvalidateMemoryFromGpuAfterPublish(ulong address, ulong size) => InvalidateMemoryFromGpu(address, size);

    void InvalidateMemoryFromGpuFill(ulong address, ulong size) => InvalidateMemoryFromGpu(address, size);

    void CompleteFilledRows() { }

    void PublishImagesUnderRead(ulong address, ulong size) { }

    // HTile words of depth the host rendered to are written when something reads them, or rewrites a part of them.
    void PublishStaleHtiles(ulong address, ulong size, bool rewrites = false) { }

    // A raw binding a shader only reads: images it covers in part, or exactly, hand their GPU contents to memory first.
    void PublishImagesUnderRawRead(ulong address, ulong size) { }

    bool TryDetileMemory(ulong tiledAddress, ulong tiledSize, ulong linearAddress, ulong linearSize,
        ReadOnlySpan<SharpEmu.Libs.Gpu.Images.TileTransfer> transfers) => false;

    // A possible shader write through a raw buffer: only images that copy memory become stale.
    void InvalidateMemoryCopiesFromGpu(ulong address, ulong size) { }

    // A device-address store the write scan reported somewhere in these pages: images that copy memory take the new bytes;
    // GPU-modified images keep their contents.
    void InvalidateMemoryCopiesFromDeviceWrite(ulong address, ulong size) { }

    bool TrySynchronizeBufferFromImage(GpuBuffer buffer, ulong address, ulong size);

    bool MayHaveImageBytes(ulong address, ulong size);

    bool TryClearImageFromBuffer(ulong address, ulong size, uint packedClear);

    int ClearImagesUnderFill(ulong address, ulong size, ReadOnlySpan<uint> fill) => 0;
}
