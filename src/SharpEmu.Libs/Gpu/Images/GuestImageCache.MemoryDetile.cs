// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.Libs.Gpu.Images;

public sealed partial class GuestImageCache
{
    public bool TryDetileMemory(ulong tiledAddress, ulong tiledSize, ulong linearAddress, ulong linearSize,
        ReadOnlySpan<TileTransfer> transfers, bool lowTenBitRed = false)
    {
        if (transfers.IsEmpty || !IsValidRange(tiledAddress, tiledSize) || !IsValidRange(linearAddress, linearSize) ||
            (linearAddress & 3) != 0 || (linearSize & 3) != 0 || _scheduler.Current.IsInvalid)
        {
            return false;
        }

        PublishImagesUnderRead(tiledAddress, tiledSize);
        InvalidateMemoryFromGpu(linearAddress, linearSize);
        var (source, sourceOffset) = _bufferCache.ObtainBuffer(tiledAddress, tiledSize, isWritten: false, isTexelBuffer: true);
        var (target, targetOffset) = _bufferCache.ObtainBuffer(linearAddress, linearSize, isWritten: true, isTexelBuffer: true);
        if (!lowTenBitRed)
        {
            _tiler.Detile(source.Handle, sourceOffset, tiledSize, target.Handle, targetOffset, linearSize, transfers);
            return true;
        }

        var texels = _tiler.GetScratchBuffer(linearSize);
        _tiler.Detile(source.Handle, sourceOffset, tiledSize, texels.Buffer, texels.Offset, linearSize, transfers);
        _tiler.MoveRedToElevenBits(new TilerBufferSpan(texels.Buffer, texels.Offset, linearSize), new TilerBufferSpan(target.Handle, targetOffset, linearSize));
        return true;
    }
}
