// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.ShaderCompiler;

// A compute program may declare up to 64 KB of LDS; a device can have less shared memory (48 KB on NVIDIA). Such a program
// keeps its LDS in device memory instead: a buffer of a power of two of 64 KB slots, and each workgroup uses the slot at its
// linear workgroup ID modulo the slot count. The host dispatches the groups in chunks of at most that many consecutive
// linear IDs (Chunks), with a barrier between chunks, so no two workgroups that can run at the same time share a slot, no
// workgroup ever waits for another and every group runs.
public static class LocalDataShareSpill
{
    public const uint SlotDwords = 16384;
    public const ulong SlotBytes = SlotDwords * sizeof(uint);

    // The most slots the buffer takes (32 MB); a dispatch of more groups runs in chunks of this many.
    public const uint MaxSlots = 512;

    // The most chunks one dispatch records (ChunkCount): a dispatch that needs more runs nothing, decided before its first
    // chunk, so a dispatch either runs every group or none.
    public const ulong MaxChunks = 65536;

    // A dispatch's groups on each axis, at most what the device dispatches (maxComputeWorkGroupCount), as the GPU thread
    // count conversion clamps them (SpirvDispatchThreads): a chunk's base plus its groups then stays within the limit.
    public static (uint X, uint Y, uint Z) ClampGroups(uint x, uint y, uint z, (uint X, uint Y, uint Z) max) =>
        (Math.Min(x, max.X), Math.Min(y, max.Y), Math.Min(z, max.Z));

    // Whether a group count is past what the device dispatches on any axis.
    public static bool ExceedsDevice(uint x, uint y, uint z, (uint X, uint Y, uint Z) max) =>
        x > max.X || y > max.Y || z > max.Z;

    // The chunks Chunks yields for the dispatch, without enumerating them, saturated at ulong.MaxValue.
    public static ulong ChunkCount(uint x, uint y, uint z, uint slots)
    {
        if (x == 0 || y == 0 || z == 0)
        {
            return 0;
        }

        var plane = (ulong)x * y;
        return plane <= slots && plane * z <= slots ? 1
            : plane <= slots ? DivideUp(z, slots / plane)
            : x <= slots ? z * DivideUp(y, slots / x)
            : (ulong)UInt128.Min((UInt128)z * y * DivideUp(x, slots), ulong.MaxValue);

        static ulong DivideUp(ulong value, ulong size) => (value - 1) / size + 1;
    }

    public static bool Required(uint localDataShareDwords, uint maxComputeSharedMemoryBytes) =>
        localDataShareDwords > maxComputeSharedMemoryBytes / sizeof(uint);

    // The most slots one storage-buffer binding of the device holds (maxStorageBufferRange), as a power of two up to MaxSlots.
    public static uint Capacity(ulong maxStorageBufferRange)
    {
        var slots = Math.Min(maxStorageBufferRange / SlotBytes, MaxSlots);
        if (slots == 0)
        {
            throw new InvalidOperationException($"A storage buffer binding cannot hold one LDS slot: maxStorageBufferRange={maxStorageBufferRange}.");
        }

        return (uint)System.Numerics.BitOperations.RoundUpToPowerOf2(slots + 1) / 2;
    }

    // The slots a dispatch of this many groups binds: a power of two, at most capacity (a power of two). The count is
    // clamped before rounding, which would wrap to 0 above 2^63.
    public static uint Slots(ulong groups, uint capacity) =>
        (uint)System.Numerics.BitOperations.RoundUpToPowerOf2(Math.Clamp(groups, 1, capacity));

    // The groups of an x * y * z dispatch, saturated at ulong.MaxValue.
    public static ulong GroupCount(uint x, uint y, uint z)
    {
        var count = (UInt128)x * y * z;
        return count > ulong.MaxValue ? ulong.MaxValue : (ulong)count;
    }

    // One part of a dispatch, at a group base (vkCmdDispatchBase).
    public readonly record struct Chunk(uint BaseX, uint BaseY, uint BaseZ, uint GroupsX, uint GroupsY, uint GroupsZ);

    // The parts of a dispatch of x * y * z groups for a buffer of `slots` slots (a power of two). The shader takes
    // x + countX * (y + countY * z) modulo slots, with the chunk's counts (NumWorkgroups) and the group's ID (WorkgroupId,
    // which includes the base): within each chunk these are at most `slots` consecutive integers, so each group of a chunk
    // has its own slot (also after 32-bit wrap, since slots divides 2^32). Whole planes, else whole rows, else runs of a row.
    public static IEnumerable<Chunk> Chunks(uint x, uint y, uint z, uint slots)
    {
        if (x == 0 || y == 0 || z == 0)
        {
            yield break;
        }

        var plane = (ulong)x * y;
        if (plane <= slots && plane * z <= slots)
        {
            yield return new Chunk(0, 0, 0, x, y, z);
        }
        else if (plane <= slots)
        {
            var depth = (uint)(slots / plane);
            for (var baseZ = 0u; baseZ < z; baseZ += Math.Min(depth, z - baseZ))
                yield return new Chunk(0, 0, baseZ, x, y, Math.Min(depth, z - baseZ));
        }
        else if (x <= slots)
        {
            var rows = slots / x;
            for (var baseZ = 0u; baseZ < z; baseZ++)
                for (var baseY = 0u; baseY < y; baseY += Math.Min(rows, y - baseY))
                    yield return new Chunk(0, baseY, baseZ, x, Math.Min(rows, y - baseY), 1);
        }
        else
        {
            for (var baseZ = 0u; baseZ < z; baseZ++)
                for (var baseY = 0u; baseY < y; baseY++)
                    for (var baseX = 0u; baseX < x; baseX += Math.Min(slots, x - baseX))
                        yield return new Chunk(baseX, baseY, baseZ, Math.Min(slots, x - baseX), 1, 1);
        }
    }
}
