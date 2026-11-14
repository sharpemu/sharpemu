// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.Host;

namespace SharpEmu.HLE;

public interface IGuestBackedSpace
{
    // Concurrent reads and writes at disjoint offsets within 4 KiB pages cannot alias.
    bool SupportsDisjointPageOffsetAccess => false;

    bool TryHoldRange(ulong address, ulong size);
    bool TryHoldRangeAtOrAbove(ulong searchStart, ulong size, ulong alignment, out ulong address);
    bool TryHoldAvailableRange(ulong searchStart, ulong size, ulong alignment, out ulong address) =>
        TryHoldRangeAtOrAbove(searchStart, size, alignment, out address);
    bool TryMapBacked(ulong address, ulong size, ulong backingOffset, GuestPageProtection protection, out HostViewFailure failure);
    bool TryUnmapBacked(ulong address, ulong size);
    bool TryClearBacking(ulong offset, ulong size);
    bool IsBackedView(ulong address);
    bool IsBackedRange(ulong address, ulong size);

    // Wait for view replacement, then confirm that the restored page allows the access.
    bool CanRetryRestoredViewAccess(ulong address, GuestPageProtection access) => false;

    // Confirm current host access without changing the mapping or its protection.
    bool AllowsMappedAccess(ulong address, GuestPageProtection access) => false;

    // Copies through the backing alias only: no protection change, no store notification.
    bool TryWriteBacking(ulong address, ReadOnlySpan<byte> data);
    bool TryReadBacking(ulong address, Span<byte> data);

    object? BackingAliasSnapshot => null;

    // The host mirror of the whole backing (its first byte) and the backing's size; 0 without a backing.
    // The mirror lives as long as the space, so the GPU side may import ranges of it.
    ulong BackingAliasBase => 0;

    ulong BackingSize => 0;

    bool TryEnterBackingAliasAccess() => false;

    void ExitBackingAliasAccess()
    {
    }

    bool TryResolveBackingAlias(ulong address, ulong size, out ulong alias)
    {
        alias = 0;
        return false;
    }
}
