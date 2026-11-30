// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections.Concurrent;

namespace SharpEmu.ShaderCompiler.Resources;

// The largest layout each program's indirect image tables reached in the sessions the shader prewarm list recorded. A
// padded table (FitSharedImageTables, FitVariableImageTables) grows through the powers of two as a session binds more
// candidates, and every size is another specialization and another driver compile of the program; a GTA VI world program
// went 8, 16, 32 and 64 candidates in each session. Starting each table at its recorded largest layout gives a session the
// one specialization the earlier sessions ended with, which the caches already hold.
public static class IndirectTableHistory
{
    private static readonly ConcurrentDictionary<(ulong Hash, uint Root), (int Candidates, int Keys)> Largest = new();

    // Records the layout of every table of a recorded specialization.
    public static void Note(ulong hash, ResourceSpecialization specialization)
    {
        foreach (var (root, candidates, keys) in Tables(specialization))
        {
            Largest.AddOrUpdate((hash, root), (candidates, keys),
                (_, known) => (Math.Max(known.Candidates, candidates), Math.Max(known.Keys, keys)));
        }
    }

    // The largest recorded layout of a program's table, or zeros.
    public static (int Candidates, int Keys) Seed(ulong hash, uint root) =>
        Largest.TryGetValue((hash, root), out var layout) ? layout : default;

    // Whether a recorded specialization has a table smaller than the program's largest recorded layout: a session that
    // starts at that layout never asks for it.
    public static bool Outgrown(ulong hash, ResourceSpecialization specialization)
    {
        foreach (var (root, candidates, keys) in Tables(specialization))
        {
            var seed = Seed(hash, root);
            if (candidates < seed.Candidates || keys < seed.Keys)
            {
                return true;
            }
        }

        return false;
    }

    // Tests and a new recording start empty.
    public static void Clear() => Largest.Clear();

    // Each table root with its candidate count (the root not counted) and its key mapping capacity.
    private static IEnumerable<(uint Root, int Candidates, int Keys)> Tables(ResourceSpecialization specialization)
    {
        var images = specialization.Images;
        for (var index = 0; index < images.Count; index++)
        {
            var root = images[index];
            if (root.IndirectRoot != index || root.IndirectSearchIterations == 0)
            {
                continue;
            }

            var count = 0;
            foreach (var image in images)
            {
                if (image.IndirectRoot == index)
                {
                    count++;
                }
            }

            yield return ((uint)index, count - 1, 1 << (int)Math.Min(root.IndirectSearchIterations - 1, 30));
        }
    }
}
