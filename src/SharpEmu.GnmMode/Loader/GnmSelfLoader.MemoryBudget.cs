// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using SharpEmu.Core.Loader;
using SharpEmu.Core.Memory;
using SharpEmu.HLE;

namespace SharpEmu.GnmMode.Loader;

public sealed partial class GnmSelfLoader
{
    private const ulong MiB = 1UL << 20;
    private const ulong Ps4ApplicationMemory = 5248 * MiB;
    private const ulong Ps4ExtendedMemory2 = 128 * MiB;
    private const ulong Ps4FlexibleMemoryBase = 64 * MiB;
    private const ulong Ps4FlexibleMemoryLimit = 512 * MiB;
    private const ulong Ps4ExtendedMemoryDefaultSdk = 0x05000000;
    private const uint ProcParamMagic = 0x4942524F;
    private const int ProcParamSdkVersionOffset = 0x10;
    private const int ProcParamMemParamOffset = 0x40;
    private const int MemParamFlexibleSizeOffset = 0x10;
    private const int MemParamExtendedMemory2Offset = 0x28;

    internal static TitleMemoryBudget ReadPs4MemoryBudget(IVirtualMemory memory, ulong procParamAddress,
        ulong wiredBytes = 0, uint additionalDmemMiB = 0)
    {
        var flexible = Ps4FlexibleMemoryLimit - Ps4FlexibleMemoryBase;
        var extendedMemory2 = true;
        if (procParamAddress != 0 &&
            TryReadUInt64(memory, procParamAddress, out var procParamSize) &&
            procParamSize >= ProcParamMemParamOffset + sizeof(ulong) &&
            TryReadUInt64(memory, procParamAddress + 8, out var magic) && (uint)magic == ProcParamMagic &&
            TryReadUInt64(memory, procParamAddress + ProcParamSdkVersionOffset, out var sdkVersion) &&
            TryReadUInt64(memory, procParamAddress + ProcParamMemParamOffset, out var memParam) && memParam != 0 &&
            TryReadUInt64(memory, memParam, out var memParamSize))
        {
            if (TryReadMemParamPointer(memory, memParam, memParamSize, MemParamFlexibleSizeOffset, out var flexibleAddress) &&
                TryReadUInt64(memory, flexibleAddress, out var requested) && requested != ulong.MaxValue)
            {
                if (requested <= Ps4FlexibleMemoryLimit - Ps4FlexibleMemoryBase && requested % GuestMemoryLayout.GuestPage == 0)
                    flexible = requested;
                else
                    Console.Error.WriteLine($"[GNM][LOADER] Ignoring sceKernelFlexibleMemorySize 0x{requested:X}: expected a 16 KiB multiple up to 448 MiB.");
            }

            if (sdkVersion < Ps4ExtendedMemoryDefaultSdk)
            {
                Span<byte> enabled = stackalloc byte[1];
                extendedMemory2 = TryReadMemParamPointer(memory, memParam, memParamSize, MemParamExtendedMemory2Offset, out var extendedAddress) &&
                    memory.TryRead(extendedAddress, enabled) && enabled[0] == 1;
            }
        }

        if (wiredBytes > flexible)
        {
            Console.Error.WriteLine($"[GNM][LOADER] The 0x{wiredBytes:X} executable bytes exceed the 0x{flexible:X} flexible memory budget; they are not charged.");
            wiredBytes = 0;
        }

        var total = Ps4ApplicationMemory - (extendedMemory2 ? 0 : Ps4ExtendedMemory2);
        var direct = total - Ps4FlexibleMemoryBase - flexible;
        if (additionalDmemMiB * MiB >= GuestMemoryLayout.DirectBytes - direct)
            throw new InvalidDataException($"PS4 patch requests {additionalDmemMiB} MiB of extra direct memory, leaving no host reserve.");
        direct += additionalDmemMiB * MiB;
        var budget = new TitleMemoryBudget(direct, flexible, wiredBytes, GuestMemoryLayout.DirectBytes - direct);
        Console.Error.WriteLine($"[GNM][LOADER] PS4 memory budget: direct=0x{budget.DirectBytes:X} flexible=0x{budget.FlexibleBytes:X} " +
            $"wired=0x{budget.WiredFlexibleBytes:X} host_direct=0x{budget.HostDirectBytes:X} extended_memory_2={extendedMemory2}");
        return budget;
    }

    internal static ulong WiredImageBytes(IReadOnlyList<ProgramHeader> headers)
    {
        ulong total = 0;
        foreach (var header in headers)
        {
            if (!IsLoad(header) || header.MemorySize == 0)
                continue;
            var pageOffset = header.VirtualAddress % GuestMemoryLayout.GuestPage;
            total = checked(total + AlignToGuestPage(checked(pageOffset + header.MemorySize)));
        }
        return total;
    }

    private static ulong AlignToGuestPage(ulong value) =>
        checked(value + GuestMemoryLayout.GuestPage - 1) & ~(GuestMemoryLayout.GuestPage - 1);

    private static bool TryReadMemParamPointer(IVirtualMemory memory, ulong memParam, ulong memParamSize, int offset, out ulong pointer)
    {
        pointer = 0;
        return memParamSize >= (ulong)offset + sizeof(ulong) &&
            TryReadUInt64(memory, memParam + (ulong)offset, out pointer) && pointer != 0;
    }

    private static bool TryReadUInt64(IVirtualMemory memory, ulong address, out ulong value)
    {
        Span<byte> bytes = stackalloc byte[sizeof(ulong)];
        var read = memory.TryRead(address, bytes);
        value = read ? BinaryPrimitives.ReadUInt64LittleEndian(bytes) : 0;
        return read;
    }
}
