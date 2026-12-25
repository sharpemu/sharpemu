// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Rendering;

namespace SharpEmu.Libs.Gpu.Buffers;

public sealed partial class GuestBufferCache : IMeshIndexSource
{
    MeshIndexStamp IMeshIndexSource.Stamp => new(_tracker.CpuDirtyEpoch, HostWrites.Ordinal);

    bool IMeshIndexSource.MayHaveUnpublishedWrites(ulong address, ulong size) =>
        _tracker.MayHaveCpuDirtyPages(address, size) || _tracker.MayHaveGpuWrittenPages(address, size);

    bool IMeshIndexSource.WrittenSince(ulong address, ulong size, in MeshIndexStamp stamp) =>
        _tracker.CpuDirtiedSince(address, size, stamp.CpuWrites) || HostWrites.WrittenSince(address, size, stamp.HostWrites);

    bool IMeshIndexSource.TryRead(ulong address, Span<byte> destination) => _backing.TryReadBacking(address, destination);
}
