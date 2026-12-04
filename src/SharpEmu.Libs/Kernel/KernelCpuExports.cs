// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE;

namespace SharpEmu.Libs.Kernel;

public static class KernelCpuExports
{
    /// <summary>
    /// Returns the guest CPU the calling thread runs on. EA's job system uses it to index per-core queues, so the value
    /// must be a CPU the thread may run on: the host processor id is folded onto the set bits of the thread's affinity
    /// mask (CPUs 0-6 unless the title chose others).
    /// </summary>
    [SysAbiExport(
        Nid = "g0VTBxfJyu0",
        ExportName = "sceKernelGetCurrentCpu",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int KernelGetCurrentCpu(CpuContext ctx)
    {
        var mask = KernelPthreadExtendedCompatExports.GetThreadAffinityMask(KernelPthreadState.GetCurrentThreadHandle());
        ctx[CpuRegister.Rax] = (ulong)GuestCpuOf(mask, Thread.GetCurrentProcessorId());
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    // The n-th allowed CPU of the mask, n being the host processor id modulo the number of allowed CPUs.
    internal static int GuestCpuOf(ulong affinityMask, int hostProcessor)
    {
        if (affinityMask == 0)
            return 0;
        var skip = (int)((uint)hostProcessor % (uint)System.Numerics.BitOperations.PopCount(affinityMask));
        for (; skip > 0; skip--)
            affinityMask &= affinityMask - 1;
        return System.Numerics.BitOperations.TrailingZeroCount(affinityMask);
    }

    [SysAbiExport(
        Nid = "fFkhOgztiCA",
        ExportName = "sceCoredumpUnregisterCoredumpHandler",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libSceCoredump")]
    public static int CoredumpUnregisterHandler(CpuContext ctx)
    {
        ctx[CpuRegister.Rax] = 0;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }
}
