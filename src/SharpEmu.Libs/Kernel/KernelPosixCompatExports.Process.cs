// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Diagnostics;
using System.Runtime.InteropServices;
using SharpEmu.HLE;

namespace SharpEmu.Libs.Kernel;

public static partial class KernelPosixCompatExports
{
    private const int Eagain = 35;
    private const int Erange = 34;
    private const int RusageSize = 144;
    private const int RusageChildren = -1;
    private const int RusageSelf = 0;
    private const int RusageThread = 1;
    private const int SchedFifo = 1;
    private const int SchedRr = 3;
    private const int GuestPriorityMin = 256;
    private const int GuestPriorityMax = 767;
    private const uint ErrorWorkingSetQuota = 1453;
    private const uint ErrorNotLocked = 158;

    private const int CpuLevelRoot = 1;
    private const int CpuLevelWhich = 3;
    private const int CpuWhichTid = 1;
    private const int CpuWhichPid = 2;
    private const int CpuSetBytes = 32;
    private const int CpuSetMaxBytes = 1024;

    private static readonly object _workingSetGate = new();

    private static int _reportedCpusetQuery;

    [SysAbiExport(Nid = "Pdgml4rbxYk", ExportName = "cpuset_getaffinity", Target = Generation.Gen5, LibraryName = "libkernel")]
    public static int CpusetGetaffinity(CpuContext ctx)
    {
        var level = unchecked((int)ctx[CpuRegister.Rdi]);
        var which = unchecked((int)ctx[CpuRegister.Rsi]);
        var id = unchecked((long)ctx[CpuRegister.Rdx]);
        var setSize = ctx[CpuRegister.Rcx];
        var mask = ctx[CpuRegister.R8];
        if (setSize < CpuSetBytes || setSize > CpuSetMaxBytes)
        {
            return PosixFailure(ctx, Erange);
        }

        if (level is < CpuLevelRoot or > CpuLevelWhich || which is not (CpuWhichTid or CpuWhichPid))
        {
            if (Interlocked.Exchange(ref _reportedCpusetQuery, 1) == 0)
            {
                Console.Error.WriteLine($"[LOADER][WARN] cpuset_getaffinity: level={level} which={which} is not emulated; returning EINVAL.");
            }

            return PosixFailure(ctx, Einval);
        }

        var currentProcess = id == -1 || (which == CpuWhichPid && id == Environment.ProcessId);
        if (!currentProcess)
        {
            return PosixFailure(ctx, Esrch);
        }

        var processMask = Environment.ProcessorCount >= 64 ? ulong.MaxValue : (1UL << Environment.ProcessorCount) - 1;
        var affinity = which == CpuWhichTid && level == CpuLevelWhich
            ? KernelPthreadExtendedCompatExports.GetThreadAffinityMask(KernelPthreadState.GetCurrentThreadHandle())
            : processMask;
        var bytes = new byte[(int)setSize];
        BitConverter.TryWriteBytes(bytes, affinity);
        return mask == 0 || !GuestWrite(ctx, mask, bytes) ? PosixFailure(ctx, Efault) : ReturnPosix(ctx, 0);
    }

    [SysAbiExport(Nid = "kg4x8Prhfxw", ExportName = "getuid", Target = Generation.Gen5, LibraryName = "libkernel")]
    public static int Getuid(CpuContext ctx) => ReturnPosix(ctx, 0);

    [SysAbiExport(Nid = "tvpHe5kBO4E", ExportName = "geteuid", Target = Generation.Gen5, LibraryName = "libkernel")]
    public static int Geteuid(CpuContext ctx) => ReturnPosix(ctx, 0);

    [SysAbiExport(Nid = "AfuS23bX6kg", ExportName = "getgid", Target = Generation.Gen5, LibraryName = "libkernel")]
    public static int Getgid(CpuContext ctx) => ReturnPosix(ctx, 0);

    [SysAbiExport(Nid = "72rYuYoDTWk", ExportName = "getegid", Target = Generation.Gen5, LibraryName = "libkernel")]
    public static int Getegid(CpuContext ctx) => ReturnPosix(ctx, 0);

    [SysAbiExport(Nid = "m0iS6jNsXds", ExportName = "sched_get_priority_min", Target = Generation.Gen4 | Generation.Gen5, LibraryName = "libkernel")]
    public static int SchedGetPriorityMin(CpuContext ctx) =>
        unchecked((int)ctx[CpuRegister.Rdi]) is SchedFifo or SchedRr ? ReturnPosix(ctx, GuestPriorityMin) : PosixFailure(ctx, Einval);

    [SysAbiExport(Nid = "CBNtXOoef-E", ExportName = "sched_get_priority_max", Target = Generation.Gen4 | Generation.Gen5, LibraryName = "libkernel")]
    public static int SchedGetPriorityMax(CpuContext ctx) =>
        unchecked((int)ctx[CpuRegister.Rdi]) is SchedFifo or SchedRr ? ReturnPosix(ctx, GuestPriorityMax) : PosixFailure(ctx, Einval);

    [SysAbiExport(Nid = "oxMp8uPqa+U", ExportName = "pthread_set_name_np", Target = Generation.Gen5, LibraryName = "libkernel")]
    public static int PthreadSetNameNp(CpuContext ctx)
    {
        var result = KernelPthreadCompatExports.PthreadRename(ctx);
        if (result != (int)OrbisGen2Result.ORBIS_GEN2_OK)
        {
            KernelRuntimeCompatExports.TrySetErrno(ctx, OrbisToErrno(result));
        }

        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(Nid = "hHlZQUnlxSM", ExportName = "getrusage", Target = Generation.Gen5, LibraryName = "libkernel")]
    public static int Getrusage(CpuContext ctx)
    {
        var who = unchecked((int)ctx[CpuRegister.Rdi]);
        var usageAddress = ctx[CpuRegister.Rsi];
        if (who is not (RusageChildren or RusageSelf or RusageThread)) return PosixFailure(ctx, Einval);
        if (usageAddress == 0) return PosixFailure(ctx, Efault);

        var usage = new byte[RusageSize];
        if (who != RusageChildren && !TryFillHostResourceUsage(who, usage))
        {
            Console.Error.WriteLine($"[LOADER][WARN] getrusage: who={who} has no host source on this platform; returning EINVAL.");
            return PosixFailure(ctx, Einval);
        }

        return GuestWrite(ctx, usageAddress, usage) ? ReturnPosix(ctx, 0) : PosixFailure(ctx, Efault);
    }

    private static bool TryFillHostResourceUsage(int who, byte[] usage)
    {
        if (OperatingSystem.IsWindows())
        {
            long user;
            long kernel;
            if (who == RusageSelf)
            {
                using var process = Process.GetCurrentProcess();
                user = process.UserProcessorTime.Ticks;
                kernel = process.PrivilegedProcessorTime.Ticks;
                BitConverter.GetBytes(process.PeakWorkingSet64 / 1024).CopyTo(usage, 32);
            }
            else if (!GetThreadTimes(GetCurrentThread(), out _, out _, out kernel, out user))
            {
                return false;
            }

            WriteTimeval(usage, 0, user / 10);
            WriteTimeval(usage, 16, kernel / 10);
            return true;
        }

        if (OperatingSystem.IsMacOS() && who == RusageThread)
        {
            return false;
        }

        if (HostGetrusage(who, usage) != 0)
        {
            return false;
        }

        if (OperatingSystem.IsMacOS())
        {
            BitConverter.GetBytes(BitConverter.ToInt64(usage, 32) / 1024).CopyTo(usage, 32);
        }

        return true;
    }

    private static void WriteTimeval(byte[] destination, int offset, long microseconds)
    {
        BitConverter.GetBytes(microseconds / 1_000_000).CopyTo(destination, offset);
        BitConverter.GetBytes(microseconds % 1_000_000).CopyTo(destination, offset + 8);
    }

    [SysAbiExport(Nid = "mTBZfEal2Bw", ExportName = "mlock", Target = Generation.Gen5, LibraryName = "libkernel")]
    public static int Mlock(CpuContext ctx) => ChangePageLock(ctx, lockPages: true);

    [SysAbiExport(Nid = "OG4RsDwLguo", ExportName = "munlock", Target = Generation.Gen5, LibraryName = "libkernel")]
    public static int Munlock(CpuContext ctx) => ChangePageLock(ctx, lockPages: false);

    private static int ChangePageLock(CpuContext ctx, bool lockPages)
    {
        var address = ctx[CpuRegister.Rdi];
        var length = ctx[CpuRegister.Rsi];
        const ulong pageMask = GuestPageSize - 1;
        if (length > ulong.MaxValue - address || address + length > ulong.MaxValue - pageMask) return PosixFailure(ctx, Einval);
        var start = address & ~pageMask;
        var end = (address + length + pageMask) & ~pageMask;
        if (start == end) return ReturnPosix(ctx, 0);
        var operation = lockPages ? "mlock" : "munlock";
        if (!KernelMemoryCompatExports.IsGuestRangeMapped(start, end))
        {
            Console.Error.WriteLine($"[LOADER][WARN] {operation}: 0x{start:X}-0x{end:X} is not fully mapped guest memory; returning ENOMEM.");
            return PosixFailure(ctx, Enomem);
        }

        var error = lockPages ? LockHostPages(start, end - start) : UnlockHostPages(start, end - start);
        if (error != 0)
        {
            Console.Error.WriteLine($"[LOADER][WARN] {operation}: host call failed for 0x{start:X}-0x{end:X}; returning errno {error}.");
            return PosixFailure(ctx, error);
        }

        return ReturnPosix(ctx, 0);
    }

    private static unsafe int LockHostPages(ulong start, ulong size)
    {
        if (!OperatingSystem.IsWindows())
        {
            return HostMlock((nint)start, (nuint)size) == 0 ? 0 : HostErrnoToGuest(Marshal.GetLastPInvokeError());
        }

        lock (_workingSetGate)
        {
            if (VirtualLock((void*)start, (nuint)size)) return 0;
            if ((uint)Marshal.GetLastPInvokeError() != ErrorWorkingSetQuota) return Enomem;
            var process = GetCurrentProcess();
            if (!GetProcessWorkingSetSizeEx(process, out var minimum, out var maximum, out var flags) ||
                size > nuint.MaxValue - maximum ||
                !SetProcessWorkingSetSizeEx(process, minimum + (nuint)size, maximum + (nuint)size, flags))
            {
                return Eagain;
            }

            if (VirtualLock((void*)start, (nuint)size)) return 0;
            return (uint)Marshal.GetLastPInvokeError() == ErrorWorkingSetQuota ? Eagain : Enomem;
        }
    }

    private static unsafe int UnlockHostPages(ulong start, ulong size)
    {
        if (!OperatingSystem.IsWindows())
        {
            return HostMunlock((nint)start, (nuint)size) == 0 ? 0 : HostErrnoToGuest(Marshal.GetLastPInvokeError());
        }

        return VirtualUnlock((void*)start, (nuint)size) || (uint)Marshal.GetLastPInvokeError() == ErrorNotLocked ? 0 : Enomem;
    }

    private static int HostErrnoToGuest(int error) => error switch
    {
        1 => Eperm,
        11 or 35 => Eagain,
        22 => Einval,
        _ => Enomem,
    };

    [DllImport("kernel32", SetLastError = true)]
    private static extern unsafe bool VirtualLock(void* address, nuint size);

    [DllImport("kernel32", SetLastError = true)]
    private static extern unsafe bool VirtualUnlock(void* address, nuint size);

    [DllImport("kernel32")]
    private static extern nint GetCurrentProcess();

    [DllImport("kernel32")]
    private static extern nint GetCurrentThread();

    [DllImport("kernel32", SetLastError = true)]
    private static extern bool GetProcessWorkingSetSizeEx(nint process, out nuint minimum, out nuint maximum, out uint flags);

    [DllImport("kernel32", SetLastError = true)]
    private static extern bool SetProcessWorkingSetSizeEx(nint process, nuint minimum, nuint maximum, uint flags);

    [DllImport("kernel32", SetLastError = true)]
    private static extern bool GetThreadTimes(nint thread, out long creation, out long exit, out long kernel, out long user);

    [DllImport("libc", EntryPoint = "getrusage", SetLastError = true)]
    private static extern int HostGetrusage(int who, byte[] usage);

    [DllImport("libc", EntryPoint = "mlock", SetLastError = true)]
    private static extern int HostMlock(nint address, nuint length);

    [DllImport("libc", EntryPoint = "munlock", SetLastError = true)]
    private static extern int HostMunlock(nint address, nuint length);
}
