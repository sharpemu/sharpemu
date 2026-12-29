// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.Libs.Gpu.Buffers;

public sealed unsafe partial class GuestBufferCache
{
    internal long WrittenRangeMarks { get; private set; }

    internal long CpuModificationEpoch(ulong guestAddress, ulong size) => _tracker.CpuModificationEpoch(guestAddress, size);

    internal GpuBuffer? FindRegistered(ulong guestAddress, ulong size) => FindOwner(guestAddress, size);

    internal void TouchHeldBuffer(ResourceSlotIdentifier identifier)
    {
        if (_registry.TryGetRegisteredBuffer(identifier) is not null) TouchBuffer(identifier);
    }
}
