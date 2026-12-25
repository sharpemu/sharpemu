// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.ShaderCompiler;

// The device buffer that holds the local data share of mesh workgroups whose shared memory would slow the device down. A
// workgroup takes a free slot when it starts and gives it back when it ends: word 0 counts the attempts, one word per slot
// says whether it is taken, and the slots follow.
public static class MeshLocalDataPool
{
    public const uint SlotCount = 4096;
    public const uint SlotBytes = 16 * 1024;
    public const uint FlagsOffset = 64;
    public const uint DataOffset = 64 * 1024;
    public const int AddressShift = 16;
    public const ulong Size = DataOffset + (ulong)SlotCount * SlotBytes;
}
