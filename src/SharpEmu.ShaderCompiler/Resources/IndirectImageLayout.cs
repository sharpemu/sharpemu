// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.ShaderCompiler.Resources;

internal static class IndirectImageLayout
{
    // Candidate zero is also the missing-key result. Keep it in place. The remaining
    // candidates use their own typed bindings and the flattened key map selects a slot.
    internal static void Order(List<ImageSpecialization> images, int baseCount, uint[][]? descriptors, uint[]? mapping)
    {
        for (var first = baseCount; first < images.Count;)
        {
            var root = images[first].IndirectRoot;
            var end = first + 1;
            while (end < images.Count && images[end].IndirectRoot == root) end++;
            if (root < baseCount && images[(int)root].IndirectRoot == root &&
                images[(int)root].IndirectSearchIterations != DescriptorConstants.DenseImageTable && NeedsOrdering(images, first, end))
            {
                var order = Enumerable.Range(first, end - first).OrderBy(i => images[i].Dimension)
                    .ThenBy(i => images[i].EmulatedCompareFunction).ToArray();
                var sorted = order.Select(i => images[i]).ToArray();
                for (var i = 0; i < order.Length; i++) images[first + i] = sorted[i];
                if (descriptors != null && mapping != null)
                {
                    var words = order.Select(i => descriptors[i]).ToArray();
                    var newSlot = new uint[order.Length + 1];
                    for (var i = 0; i < order.Length; i++)
                    {
                        descriptors[first + i] = words[i];
                        newSlot[1 + order[i] - first] = (uint)i + 1;
                    }
                    var offset = (int)images[(int)root].IndirectMappingOffset;
                    for (var i = 0; i < mapping[offset]; i++)
                    {
                        ref var slot = ref mapping[offset + 2 + 2 * i];
                        slot = newSlot[slot];
                    }
                }
            }
            first = end;
        }
    }

    private static bool NeedsOrdering(List<ImageSpecialization> images, int first, int end)
    {
        for (var i = first + 1; i < end; i++)
        {
            var a = images[i - 1];
            var b = images[i];
            if (a.Dimension > b.Dimension ||
                (a.Dimension == b.Dimension && a.EmulatedCompareFunction > b.EmulatedCompareFunction))
                return true;
        }
        return false;
    }
}
