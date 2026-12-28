// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Globalization;

namespace SharpEmu.ShaderCompiler.Resources;

// Chooses the branch-free device-address lowering for a program of any stage that reads many dwords through device
// addresses. Gen5SpirvTranslator's compact memory access was first used only by programs with shader calls (#1120);
// the default lowering gives every device-address dword its own page-table branch, unmapped-page branch, conditional
// load and fault atomic. A 26 KB compute program with ~2,000 such dwords became tens of thousands of SPIR-V blocks,
// and one native driver compilation of it held gigabytes of host memory for minutes. Compact access resolves a page
// with a select, reads an unmade access from the host's fallback address and drops it, shares one page lookup between
// the dwords of a single access, and reports the invocation's missing pages when it ends. The program then binds
// DescriptorBindingKind.DeviceAddressFallback (ShaderResourceInfo.UsesDeviceAddressFallback).
//
// The count is of device-address dwords, not of memory instructions: a program whose buffers are mostly bound keeps the
// default lowering (and its existing driver-cache entries), since compact access makes such a module larger without
// removing a significant number of blocks.
public static class CompactMemoryAccessPolicy
{
    // Device-address dwords of a program at or above which compact access is chosen. The count undercounts what
    // the default lowering emits (it resolved 2.5 to 8 times as many pages in the programs measured). In the Ghost of Yotei
    // compute corpus no program counts between 80 and 280, and the programs at 281 or more lowered by default to 9,000 or
    // more blocks each.
    public const int DefaultThreshold = 256;

    public const string EnvironmentVariable = "SHARPEMU_COMPACT_MEMORY_ACCESS_THRESHOLD";

    // Read once: one process never mixes two lowerings of the same program.
    public static int Threshold { get; } = ParseThreshold(Environment.GetEnvironmentVariable(EnvironmentVariable));

    // Unset or empty keeps the default; "off" or 0 disables the policy; a positive count replaces the threshold.
    public static int ParseThreshold(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return DefaultThreshold;
        }

        var text = value.Trim();
        if (string.Equals(text, "off", StringComparison.OrdinalIgnoreCase))
        {
            return int.MaxValue;
        }

        if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var threshold))
        {
            throw new FormatException($"{EnvironmentVariable} must be a non-negative dword count or 'off', not '{value}'.");
        }

        return threshold == 0 ? int.MaxValue : threshold;
    }

    // A formatted read through a device V# takes its format from the V# at run time, so the default lowering reads the two
    // dwords that may hold each of the four components of every format (DeviceBufferFormatLoadValues): eight device dwords,
    // whatever the number of destinations. Ghost of Yotei's compute program F84BC15C66F7B4DB makes ~128 such reads, ~240
    // dwords by destination: below the threshold, it lowered by default to 6.3 MB of SPIR-V that the NVIDIA compiler did
    // not finish in 13 minutes.
    public const int RunTimeFormatReadDwords = 8;

    // Data dwords of the tracked accesses that go through the device-address page table: buffers whose descriptors are
    // read from device memory, and global, flat and scalar-address accesses. Scratch is the invocation's own.
    public static int CountDeviceAddressDwords(ShaderResourcePlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        return CountDeviceAddressDwords(plan.Memory.Entries);
    }

    public static int CountDeviceAddressDwords(IEnumerable<MemoryAccessInfo> entries)
    {
        var count = 0;
        foreach (var memory in entries)
        {
            if (memory.PlanningOnly)
            {
                continue;
            }

            if (memory.DeviceDescriptor && memory.Formatted && !memory.Typed && memory.Access == MemoryAccess.Read)
            {
                count += RunTimeFormatReadDwords;
            }
            else if (memory.DeviceDescriptor ||
                memory.Kind is MemoryResourceKind.Global or MemoryResourceKind.Flat or MemoryResourceKind.ScalarAddress)
            {
                count += (int)Math.Max(1u, memory.DataDwords);
            }
        }

        return count;
    }

    // Every stage: a vertex program reading ~130 formatted elements through device V#s lowered by default to 3 MB of SPIR-V
    // (each load decodes every buffer format in line), a driver compilation of 20 to 40 s that the draw waits for.
    public static bool Prefers(ShaderResourcePlan plan) => Prefers(plan, Threshold);

    public static bool Prefers(ShaderResourcePlan plan, int threshold) =>
        threshold != int.MaxValue && CountDeviceAddressDwords(plan) >= threshold;
}
