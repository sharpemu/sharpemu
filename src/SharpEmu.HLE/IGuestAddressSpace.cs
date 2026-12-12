// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.HLE;

/// <summary>
/// Guest address-space manipulation beyond plain allocation: fixed-address
/// mapping and page-protection changes. Guest addresses are identity-mapped
/// onto host pages by the implementing memory, so HLE exports (mmap, mprotect)
/// reach these operations through <c>ctx.Memory</c> instead of calling host
/// APIs directly. Member signatures deliberately mirror the implementation in
/// SharpEmu.Core so existing call sites migrate call-for-call.
/// </summary>
public interface IGuestAddressSpace : IGuestMemoryAllocator
{
    // The smallest range that this address space can protect independently.
    ulong ProtectionPageSize => (ulong)Environment.SystemPageSize;

    ulong AllocateAt(ulong desiredAddress, ulong size, bool executable = true, bool allowAlternative = true);

    /// <summary>
    /// Backs an entire fixed-address range, matching the guest's
    /// <c>SCE_KERNEL_MAP_FIXED</c> contract. Unlike <see cref="AllocateAt"/>, which
    /// reserves the range in one all-or-nothing host call, this walks the range and
    /// fills only the sub-ranges that are not already backed. That keeps a fixed
    /// mapping whole when part of the requested window is already occupied — the
    /// partial-overlap case where the single-call reservation fails outright and
    /// leaves the remainder unmapped for the guest to fault into.
    /// </summary>
    bool TryBackFixedRange(ulong address, ulong size, bool executable);

    bool TryAllocateAtOrAbove(ulong desiredAddress, ulong size, bool executable, ulong alignment, out ulong actualAddress);

    /// <summary>
    /// Makes an allocated guest range accessible to native guest code.
    /// A sparse reservation can stay uncommitted until the guest maps this range.
    /// </summary>
    bool TryEnsureRangeCommitted(ulong address, ulong size);

    bool TryProtect(ulong address, ulong size, GuestPageProtection protection);

    bool TryAllowExecute(ulong address, ulong size) => true;
}
