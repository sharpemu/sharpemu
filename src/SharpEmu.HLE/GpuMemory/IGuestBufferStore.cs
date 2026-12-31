// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.HLE.GpuMemory;

public interface IGuestBufferStore
{
    // Returns true when recovery completes, even if a later operation adds a new watch.
    bool MarkCpuWrite(ulong address, ulong size);

    // As MarkCpuWrite, in front of a store that has not landed: guest memory still holds the bytes the store will replace.
    bool MarkCpuStore(ulong address, ulong size) => MarkCpuWrite(address, size);

    // In front of a store that marks its pages only once it has landed (NoteEmulatorWrite).
    void PrepareCpuStore(ulong address, ulong size)
    {
    }

    // Called on the GPU queue before changing a mapping. Unknown stores retain the lifetime barrier.
    bool IsRangeUncached(ulong address, ulong size) => false;

    // Called on the GPU queue before the range is unmapped: whether GPU work has still to write into its guest memory, bytes that only
    // the GPU copy has included.
    bool AwaitsGuestWrites(ulong address, ulong size) => true;

    bool MayTakeShaderStores(ulong address, ulong size) => true;

    // Called on the GPU queue as the range is unmapped: what is mapped there next is other memory.
    void NoteUnmapped(ulong address, ulong size)
    {
    }

    // After a managed write has landed: pages an upload cleaned between MarkCpuWrite and the write
    // turn CPU-dirty again. Never recovers GPU data, which would replace the new bytes.
    void MarkCpuWriteLanded(ulong address, ulong size)
    {
    }

    // Called on the GPU queue after the guest stored these bytes without a fault. Where the GPU copy of a page is the newer one, they
    // go into that copy, as a fault would have put them over what its download brings.
    void StoreOverGpuData(ulong address, ReadOnlySpan<byte> bytes)
    {
    }

    bool DownloadToCpu(ulong address, ulong size);

    bool NoteEmulatorWrite(ulong address, ulong size)
    {
        MarkCpuWriteLanded(address, size);
        return true;
    }

    bool MayHoldGpuData(ulong address, ulong size) => true;

    // The emulator is about to replace the whole range, whatever the GPU stored there.
    void NoteReplaced(ulong address, ulong size)
    {
    }

    // On the GPU queue, after a range of GPU memory was mapped: gives it buffer owners now, so a shader that reaches it
    // through a device address before any binding names it reads and writes the memory instead of faulting.
    void EnsureDeviceAddressCoverage(ulong address, ulong size)
    {
    }

    // True for current CPU data or an untracked range; false when required recovery fails.
    bool TrySynchronizeCpuRead(ulong address, ulong size) => DownloadToCpu(address, size);
}
