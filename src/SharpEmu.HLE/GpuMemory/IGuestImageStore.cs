// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.HLE.GpuMemory;

public interface IGuestImageStore
{
    // Returns true when recovery completes, even if a later operation adds a new watch.
    bool MarkCpuWrite(ulong address, ulong size);

    // A guest read of a page that a GPU-written image holds. Returns true once the image's bytes are in guest memory.
    bool LandForCpuRead(ulong address, ulong size) => false;

    // Called on the GPU queue before changing a mapping. Unknown stores retain the lifetime barrier.
    bool IsRangeUncached(ulong address, ulong size) => false;

    // As IGuestBufferStore.AwaitsGuestWrites, for the readbacks of images.
    bool AwaitsGuestWrites(ulong address, ulong size) => true;

    void Unregister(ulong address, ulong size);

    // The guest mapped the range (again), before its contents are marked written.
    void NoteMapped(ulong address, ulong size) { }

    // Part of an unmap that was registered (mapped), before Unregister and before its views go away.
    void NoteBackingUnmapped(ulong address, ulong size) { }
}
