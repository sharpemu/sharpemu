// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.CompilerServices;

namespace SharpEmu.HLE.GpuMemory;

internal readonly record struct GuestWordStore(ulong Address, ulong Value, int Size)
{
    internal unsafe void Land(byte* target)
    {
        if (((nuint)target & (nuint)(Size - 1)) != 0)
        {
            Interlocked.MemoryBarrier();
            if (Size == sizeof(ulong)) Unsafe.WriteUnaligned(target, Value);
            else Unsafe.WriteUnaligned(target, (uint)Value);
        }
        else if (Size == sizeof(ulong)) Volatile.Write(ref *(ulong*)target, Value);
        else Volatile.Write(ref *(uint*)target, (uint)Value);
    }
}
