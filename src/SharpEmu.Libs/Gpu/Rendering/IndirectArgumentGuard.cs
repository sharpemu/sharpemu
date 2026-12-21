// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.Libs.Gpu.Rendering;

internal readonly record struct DrawIndexedClampResult(uint IndexCount, uint InstanceCount, uint FirstIndex, bool InstanceCapped);

internal static class IndirectArgumentGuard
{
    public const uint MaxInstanceCount = 1u << 20;
    public const uint MaxAutoVertexCount = 1u << 25;
    public const uint SlotBytes = 32;
    public const uint SlotWords = SlotBytes / sizeof(uint);

    // The clamps SpirvIndirectGuard gives an indexed record the GPU reads, for one the CPU reads (a draw the GPU path does
    // not take): a first index past the bound draws no indices, a count stops at the bound, and an instance count over the
    // cap draws nothing. Without them a record holding fill (0x81818181) drew billions of instances and hung the GPU.
    public static DrawIndexedClampResult ClampDrawIndexed(ReadOnlySpan<uint> words, uint boundIndexRange)
    {
        var inRange = words[2] < boundIndexRange;
        var room = inRange ? boundIndexRange - words[2] : 0u;
        var instanceCapped = words[1] > MaxInstanceCount;
        return new DrawIndexedClampResult(Math.Min(words[0], room), instanceCapped ? 0u : words[1], inRange ? words[2] : 0u, instanceCapped);
    }

    public static void GuardDrawRecord(ReadOnlySpan<uint> words, Span<uint> slot, bool indexed, uint boundIndexRange, bool firstInstanceAllowed)
    {
        if (indexed)
        {
            var clamped = ClampDrawIndexed(words, boundIndexRange);
            slot[0] = clamped.IndexCount;
            slot[1] = !firstInstanceAllowed && words[4] != 0 ? 0u : clamped.InstanceCount;
            slot[2] = clamped.FirstIndex;
            slot[3] = words[3];
            slot[4] = firstInstanceAllowed ? words[4] : 0u;
            return;
        }

        slot[0] = words[0] > MaxAutoVertexCount ? 0u : words[0];
        slot[1] = (!firstInstanceAllowed && words[3] != 0) || words[1] > MaxInstanceCount ? 0u : words[1];
        slot[2] = words[2];
        slot[3] = firstInstanceAllowed ? words[3] : 0u;
    }

    public static void GuardDispatchRecord(ReadOnlySpan<uint> words, Span<uint> physical, ReadOnlySpan<int> physicalAxisOfLogical,
        ReadOnlySpan<uint> physicalLimits)
    {
        var over = false;
        for (var axis = 0; axis < 3; axis++)
        {
            over |= words[axis] > physicalLimits[physicalAxisOfLogical[axis]];
        }

        for (var axis = 0; axis < 3; axis++)
        {
            physical[physicalAxisOfLogical[axis]] = over ? 0u : words[axis];
        }
    }
}
