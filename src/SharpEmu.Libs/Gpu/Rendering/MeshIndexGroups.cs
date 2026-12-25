// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;

namespace SharpEmu.Libs.Gpu.Rendering;

public readonly record struct MeshIndexGroupRequest(ulong Address, uint IndexCount, uint ElementSize, uint VertexCapacity, uint PrimitiveCapacity)
{
    public ulong ByteCount => (ulong)IndexCount * ElementSize;
}

public readonly record struct MeshIndexGroupTable(ulong Address, uint GroupCount);

// The primitive groups of an indexed triangle list, formed as the geometry engine forms them: consecutive triangles share
// their vertices until the group reaches its vertex or primitive limit. A group's record holds its counts, its distinct
// indices and one word per triangle with the positions of its corners among them.
internal static class MeshIndexGroups
{
    public static readonly bool Enabled = Environment.GetEnvironmentVariable("SHARPEMU_MESH_INDEX_GROUPS") != "0";

    public const uint MaximumVertices = 256;

    public static uint WordsPerGroup(uint vertexCapacity, uint primitiveCapacity) => 1 + vertexCapacity + primitiveCapacity;

    public static uint MaximumGroups(in MeshIndexGroupRequest request)
    {
        var fullGroup = Math.Min(request.PrimitiveCapacity, request.VertexCapacity / 3);
        return (request.IndexCount / 3 + fullGroup - 1) / fullGroup;
    }

    public static uint Build(ReadOnlySpan<byte> indices, in MeshIndexGroupRequest request, Span<uint> records)
    {
        const int slotCount = 1024;
        Span<uint> keys = stackalloc uint[slotCount];
        Span<uint> groups = stackalloc uint[slotCount];
        Span<byte> positions = stackalloc byte[slotCount];
        groups.Clear();
        var wordsPerGroup = (int)WordsPerGroup(request.VertexCapacity, request.PrimitiveCapacity);
        var elementSize = (int)request.ElementSize;
        var triangleCount = (int)(request.IndexCount / 3);
        var group = 1u;
        var vertices = 0u;
        var primitives = 0u;
        var record = records[..wordsPerGroup];
        Span<uint> corners = stackalloc uint[3];
        Span<int> slots = stackalloc int[3];
        for (var triangle = 0; triangle < triangleCount; triangle++)
        {
            for (var corner = 0; corner < 3; corner++)
            {
                var element = indices.Slice((triangle * 3 + corner) * elementSize, elementSize);
                corners[corner] = elementSize == 2 ? BinaryPrimitives.ReadUInt16LittleEndian(element) : BinaryPrimitives.ReadUInt32LittleEndian(element);
            }

            if (primitives == request.PrimitiveCapacity || vertices + MissingCorners(corners, keys, groups, group) > request.VertexCapacity)
            {
                record[0] = vertices | (primitives << 16);
                record = records.Slice((int)group * wordsPerGroup, wordsPerGroup);
                group++;
                vertices = 0;
                primitives = 0;
            }

            for (var corner = 0; corner < 3; corner++)
            {
                var slot = FindSlot(corners[corner], keys, groups, group);
                if (groups[slot] != group)
                {
                    keys[slot] = corners[corner];
                    groups[slot] = group;
                    positions[slot] = (byte)vertices;
                    record[(int)(1 + vertices)] = corners[corner];
                    vertices++;
                }

                slots[corner] = slot;
            }

            record[(int)(1 + request.VertexCapacity + primitives)] =
                positions[slots[0]] | ((uint)positions[slots[1]] << 8) | ((uint)positions[slots[2]] << 16);
            primitives++;
        }

        record[0] = vertices | (primitives << 16);
        return group;
    }

    private static uint MissingCorners(ReadOnlySpan<uint> corners, ReadOnlySpan<uint> keys, ReadOnlySpan<uint> groups, uint group)
    {
        var missing = groups[FindSlot(corners[0], keys, groups, group)] != group ? 1u : 0u;
        if (corners[1] != corners[0] && groups[FindSlot(corners[1], keys, groups, group)] != group)
        {
            missing++;
        }

        if (corners[2] != corners[0] && corners[2] != corners[1] && groups[FindSlot(corners[2], keys, groups, group)] != group)
        {
            missing++;
        }

        return missing;
    }

    private static int FindSlot(uint index, ReadOnlySpan<uint> keys, ReadOnlySpan<uint> groups, uint group)
    {
        var slot = (int)((index * 0x9E3779B1u) >> 22);
        while (groups[slot] == group && keys[slot] != index)
        {
            slot = (slot + 1) & (keys.Length - 1);
        }

        return slot;
    }
}
