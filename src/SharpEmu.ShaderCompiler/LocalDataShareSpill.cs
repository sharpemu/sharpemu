// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.ShaderCompiler;

// A compute program may declare up to 64 KB of LDS; a device can have less shared memory (48 KB on NVIDIA). Such a program
// keeps its LDS in device memory instead: one buffer of slots, each the size of the largest LDS, shared by every dispatch.
// A workgroup takes a free slot when it starts and frees it when it ends, so the buffer needs no size per dispatch and
// workgroups in flight never share one; a workgroup that finds every slot taken waits for one.
public static class LocalDataShareSpill
{
    public const uint SlotCount = 64;
    public const uint SlotDwords = 16384;

    // The slots, then one flag per slot (zero when free).
    public const uint FlagDword = SlotCount * SlotDwords;
    public const ulong BufferBytes = (FlagDword + SlotCount) * sizeof(uint);

    public static bool Required(uint localDataShareDwords, uint maxComputeSharedMemoryBytes) =>
        localDataShareDwords > maxComputeSharedMemoryBytes / sizeof(uint);
}
