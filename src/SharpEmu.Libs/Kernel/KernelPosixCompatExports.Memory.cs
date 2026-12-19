// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE;

namespace SharpEmu.Libs.Kernel;

public static partial class KernelPosixCompatExports
{
    private static bool GuestRead(CpuContext ctx, ulong address, Span<byte> destination) =>
        KernelMemoryCompatExports.TryReadCompat(ctx, address, destination);

    private static bool GuestWrite(CpuContext ctx, ulong address, ReadOnlySpan<byte> source) =>
        KernelMemoryCompatExports.TryWriteGuestCompat(ctx, address, source);

    private static bool GuestReadU16(CpuContext ctx, ulong address, out ushort value)
    {
        Span<byte> bytes = stackalloc byte[2];
        var ok = GuestRead(ctx, address, bytes);
        value = ok ? System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(bytes) : (ushort)0;
        return ok;
    }

    private static bool GuestReadU32(CpuContext ctx, ulong address, out uint value)
    {
        Span<byte> bytes = stackalloc byte[4];
        var ok = GuestRead(ctx, address, bytes);
        value = ok ? System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes) : 0;
        return ok;
    }

    private static bool GuestReadU64(CpuContext ctx, ulong address, out ulong value)
    {
        Span<byte> bytes = stackalloc byte[8];
        var ok = GuestRead(ctx, address, bytes);
        value = ok ? System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(bytes) : 0;
        return ok;
    }

    private static bool GuestWriteU16(CpuContext ctx, ulong address, ushort value)
    {
        Span<byte> bytes = stackalloc byte[2];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(bytes, value);
        return GuestWrite(ctx, address, bytes);
    }

    private static bool GuestWriteU32(CpuContext ctx, ulong address, uint value)
    {
        Span<byte> bytes = stackalloc byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);
        return GuestWrite(ctx, address, bytes);
    }

    private static bool GuestWriteU64(CpuContext ctx, ulong address, ulong value)
    {
        Span<byte> bytes = stackalloc byte[8];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(bytes, value);
        return GuestWrite(ctx, address, bytes);
    }
}
