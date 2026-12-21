// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using Xunit;

namespace SharpEmu.ShaderCompiler.Tests;

// The slots of a dispatch whose LDS is in device memory (LocalDataShareSpill): one binding never holds more than the device's
// maxStorageBufferRange, a dispatch of more groups runs in chunks, and within a chunk the shader's slot (linear workgroup ID
// from WorkgroupId and NumWorkgroups, modulo the slot count, in 32-bit arithmetic) is distinct for every group.
public sealed class LocalDataShareSpillChunkTests
{
    // Vulkan guarantees 128 MB of maxStorageBufferRange; NVIDIA reports 4 GB - 1.
    [Theory]
    [InlineData(128ul << 20, LocalDataShareSpill.MaxSlots)]
    [InlineData(uint.MaxValue, LocalDataShareSpill.MaxSlots)]
    [InlineData(1ul << 20, 16u)]
    [InlineData(3 * LocalDataShareSpill.SlotBytes, 2u)]
    [InlineData(LocalDataShareSpill.SlotBytes, 1u)]
    public void OneBindingNeverHoldsMoreThanTheDeviceRange(ulong range, uint capacity)
    {
        Assert.Equal(capacity, LocalDataShareSpill.Capacity(range));
        Assert.True(System.Numerics.BitOperations.IsPow2(capacity));
        foreach (var groups in new ulong[] { 0, 1, 30, 2049, 4097, 1ul << 40, (1ul << 63) + 1, ulong.MaxValue })
        {
            var slots = LocalDataShareSpill.Slots(groups, capacity);
            Assert.True(System.Numerics.BitOperations.IsPow2(slots));
            Assert.True(slots * LocalDataShareSpill.SlotBytes <= range, $"{groups} groups bind {slots} slots");
        }
    }

    [Theory]
    [InlineData(3u, 2u, 5u, 32u)]
    [InlineData(3u, 2u, 5u, 4u)]
    [InlineData(2u, 2u, 7u, 8u)]
    [InlineData(9u, 2u, 2u, 4u)]
    [InlineData(5u, 3u, 3u, 1u)]
    [InlineData(4097u, 1u, 1u, 512u)]
    [InlineData(17u, 13u, 11u, 64u)]
    public void EveryGroupRunsOnceAndEachGroupOfAChunkHasItsOwnSlot(uint x, uint y, uint z, uint slots)
    {
        var runs = new int[x * y * z];
        foreach (var chunk in LocalDataShareSpill.Chunks(x, y, z, slots))
        {
            Assert.InRange((ulong)chunk.GroupsX * chunk.GroupsY * chunk.GroupsZ, 1UL, slots);
            var used = new HashSet<uint>();
            for (var gz = chunk.BaseZ; gz < chunk.BaseZ + chunk.GroupsZ; gz++)
                for (var gy = chunk.BaseY; gy < chunk.BaseY + chunk.GroupsY; gy++)
                    for (var gx = chunk.BaseX; gx < chunk.BaseX + chunk.GroupsX; gx++)
                    {
                        runs[gx + x * (gy + y * gz)]++;
                        Assert.True(used.Add(Slot(chunk, gx, gy, gz, slots)), $"group {gx},{gy},{gz} shares a slot in {chunk}");
                    }
        }

        Assert.All(runs, count => Assert.Equal(1, count));
        Assert.Equal((ulong)LocalDataShareSpill.Chunks(x, y, z, slots).Count(), LocalDataShareSpill.ChunkCount(x, y, z, slots));
    }

    // The chunk count a host checks before the first chunk, for grids too large to enumerate.
    [Theory]
    [InlineData(513u, 4096u, 1u, 512u, 8192ul)]
    [InlineData(0u, 7u, 7u, 512u, 0ul)]
    [InlineData(uint.MaxValue, uint.MaxValue, uint.MaxValue, 512u, ulong.MaxValue)]
    [InlineData(65535u, 65535u, 65535u, 1u, 65535ul * 65535ul * 65535ul)]
    public void TheChunkCountOfALargeGrid(uint x, uint y, uint z, uint slots, ulong chunks) =>
        Assert.Equal(chunks, LocalDataShareSpill.ChunkCount(x, y, z, slots));

    // 32768 x 32768 x 5 groups: the linear ID of group (0, 0, 4) is 2^32, which wraps to the slot of group (0, 0, 0) when the
    // whole grid binds one slot each (review finding 6). In chunks of at most the bound slots the wrapped IDs stay distinct.
    [Fact]
    public void AGridPastTwoToTheThirtySecondGroupsKeepsDistinctSlots()
    {
        const uint size = 32768, slots = LocalDataShareSpill.MaxSlots;
        var chunks = LocalDataShareSpill.Chunks(size, size, 5, slots);
        var first = chunks.First();
        var last = chunks.Skip((int)(4 * size * (size / slots))).First();
        Assert.Equal((0u, 0u, 4u), (last.BaseX, last.BaseY, last.BaseZ));
        foreach (var chunk in new[] { first, last })
        {
            var used = new HashSet<uint>();
            for (var gx = chunk.BaseX; gx < chunk.BaseX + chunk.GroupsX; gx++)
                Assert.True(used.Add(Slot(chunk, gx, chunk.BaseY, chunk.BaseZ, slots)));
        }

        Assert.Equal(first.GroupsX, last.GroupsX);
    }

    // As Gen5SpirvTranslator.EmitLdsSpillBase: x + count.x * (y + count.y * z) in 32-bit arithmetic, modulo the slots.
    private static uint Slot(LocalDataShareSpill.Chunk chunk, uint x, uint y, uint z, uint slots) =>
        unchecked(x + chunk.GroupsX * (y + chunk.GroupsY * z)) & (slots - 1);
}
