// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Logging;

namespace SharpEmu.HLE;

public static class GuestMemoryLayout
{
    public const ulong DirectBytes = 16384UL * 1024 * 1024;
    public const ulong FlexibleBytes = 448UL * 1024 * 1024;
    public const ulong FlexibleOffset = DirectBytes;
    public const ulong BackingBytes = DirectBytes + FlexibleBytes;
    public const ulong GuestPage = 0x4000;
}

public readonly record struct TitleMemoryBudget(ulong DirectBytes, ulong FlexibleBytes, ulong WiredFlexibleBytes = 0, ulong HostDirectBytes = 0)
{
    // Base PS5 application pool after its 64 MiB system cache reservation.
    private const ulong MiB = 1UL << 20;
    private const ulong TitleBytes = (12800 - 64) * MiB;
    private const ulong IncludedTable = 64 * MiB;
    // A PS5 Pro gives Pro-enhanced titles 1216 MiB more application memory.
    private const ulong ProExtraBytes = 1216 * MiB;

    // pro: a Pro-enhanced title running on a PS5 Pro, whose page tables are then checked against the larger budget.
    public static TitleMemoryBudget ForPs5(
        ulong? flexible = null, ulong cpuTable = 0, ulong gpuTable = 0, ulong ammTableMiB = 0, bool pro = false)
    {
        ulong size = flexible ?? GuestMemoryLayout.FlexibleBytes;
        if (size < 2 * MiB || size > 1024 * MiB)
        {
            SharpEmuLog.For("LOADER").Warn($"Ignoring kernel.flexibleMemorySize {size}: expected 2 MiB to 1 GiB.");
            size = GuestMemoryLayout.FlexibleBytes;
        }

        ulong title = TitleBytes + (pro ? ProExtraBytes : 0);
        ulong remaining = title - size;
        DeductTable(cpuTable, "kernel.cpuPageTableSize");
        DeductTable(gpuTable, "kernel.gpuPageTableSize");
        if (ammTableMiB > title / MiB)
            SharpEmuLog.For("LOADER").Warn($"Ignoring amm.pagetableMemorySizeInMib {ammTableMiB}: exceeds the title budget.");
        else
            DeductTable(ammTableMiB * MiB, "amm.pagetableMemorySizeInMib");
        return new(remaining, size);

        void DeductTable(ulong requested, string field)
        {
            if (requested <= IncludedTable) return;
            ulong extra = requested - IncludedTable;
            if (extra >= remaining)
            {
                SharpEmuLog.For("LOADER").Warn($"Ignoring {field} ({requested} bytes): exceeds the remaining title budget.");
                return;
            }
            remaining -= extra;
        }
    }
}
