// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections.Concurrent;
using SharpEmu.HLE;

namespace SharpEmu.Libs.Kernel;

public static partial class KernelPosixCompatExports
{
    private const int Ebusy = 16;
    private const ulong BarrierHandleBase = 0x0000_7B00_0000_0000UL;

    private sealed class BarrierState(uint count)
    {
        public readonly object Gate = new();
        public readonly uint Count = count;
        public uint Arrived;
        public uint Active;
        public ulong Generation;
    }

    private static readonly ConcurrentDictionary<ulong, BarrierState> _barriers = new();
    private static long _nextBarrierHandle;

    [SysAbiExport(Nid = "ZsXLFtd2jqQ", ExportName = "pthread_barrier_init", Target = Generation.Gen5, LibraryName = "libkernel")]
    public static int PthreadBarrierInit(CpuContext ctx)
    {
        var barrier = ctx[CpuRegister.Rdi];
        var count = unchecked((uint)ctx[CpuRegister.Rdx]);
        if (barrier == 0 || count == 0 || count > int.MaxValue)
        {
            return ReturnPosix(ctx, Einval);
        }

        var handle = BarrierHandleBase + (ulong)Interlocked.Increment(ref _nextBarrierHandle) * 0x40;
        _barriers[handle] = new BarrierState(count);
        if (!GuestWriteU64(ctx, barrier, handle))
        {
            _barriers.TryRemove(handle, out _);
            return ReturnPosix(ctx, Efault);
        }

        return ReturnPosix(ctx, 0);
    }

    [SysAbiExport(Nid = "CawZgCYqXWk", ExportName = "pthread_barrier_wait", Target = Generation.Gen5, LibraryName = "libkernel")]
    public static int PthreadBarrierWait(CpuContext ctx)
    {
        if (!TryGetBarrier(ctx, ctx[CpuRegister.Rdi], out _, out var state))
        {
            return ReturnPosix(ctx, Einval);
        }

        lock (state.Gate)
        {
            var generation = state.Generation;
            state.Active++;
            if (++state.Arrived == state.Count)
            {
                state.Arrived = 0;
                state.Generation++;
                state.Active--;
                Monitor.PulseAll(state.Gate);
                return ReturnPosix(ctx, -1);
            }

            while (state.Generation == generation)
            {
                Monitor.Wait(state.Gate);
            }

            if (--state.Active == 0)
            {
                Monitor.PulseAll(state.Gate);
            }
        }

        return ReturnPosix(ctx, 0);
    }

    [SysAbiExport(Nid = "+Pqub9HZCPo", ExportName = "pthread_barrier_destroy", Target = Generation.Gen5, LibraryName = "libkernel")]
    public static int PthreadBarrierDestroy(CpuContext ctx)
    {
        var barrier = ctx[CpuRegister.Rdi];
        if (!TryGetBarrier(ctx, barrier, out var handle, out var state))
        {
            return ReturnPosix(ctx, Einval);
        }

        lock (state.Gate)
        {
            if (state.Arrived != 0)
            {
                return ReturnPosix(ctx, Ebusy);
            }

            while (state.Active != 0)
            {
                Monitor.Wait(state.Gate);
            }
        }

        if (!GuestWriteU64(ctx, barrier, 0))
        {
            return ReturnPosix(ctx, Efault);
        }

        _barriers.TryRemove(handle, out _);
        return ReturnPosix(ctx, 0);
    }

    private static bool TryGetBarrier(CpuContext ctx, ulong barrier, out ulong handle, out BarrierState state)
    {
        state = null!;
        handle = 0;
        return barrier != 0 &&
               GuestReadU64(ctx, barrier, out handle) &&
               handle != 0 &&
               _barriers.TryGetValue(handle, out state!);
    }
}
