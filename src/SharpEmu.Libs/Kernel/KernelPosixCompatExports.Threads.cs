// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections.Concurrent;
using SharpEmu.HLE;

namespace SharpEmu.Libs.Kernel;

public static partial class KernelPosixCompatExports
{
    private const ulong ThreadCanceled = 1;

    private static readonly ConcurrentDictionary<ulong, byte> _pendingCancellations = new();
    private static int _cancellationReported;
    private static int _cpuClockReported;

    [ThreadStatic]
    private static Stack<(ulong Routine, ulong Argument)>? _cleanupHandlers;

    [SysAbiExport(Nid = "1xvtUVx1-Sg", ExportName = "__pthread_cleanup_push_imp", Target = Generation.Gen5, LibraryName = "libkernel")]
    public static int PthreadCleanupPush(CpuContext ctx)
    {
        (_cleanupHandlers ??= new()).Push((ctx[CpuRegister.Rdi], ctx[CpuRegister.Rsi]));
        return ReturnPosix(ctx, 0);
    }

    [SysAbiExport(Nid = "iWsFlYMf3Kw", ExportName = "__pthread_cleanup_pop_imp", Target = Generation.Gen5, LibraryName = "libkernel")]
    public static int PthreadCleanupPop(CpuContext ctx)
    {
        var execute = unchecked((int)ctx[CpuRegister.Rdi]) != 0;
        if (_cleanupHandlers is { Count: > 0 } handlers)
        {
            var (routine, argument) = handlers.Pop();
            if (execute)
            {
                CallCleanupHandler(ctx, routine, argument);
            }
        }

        return ReturnPosix(ctx, 0);
    }

    internal static void RunCleanupHandlers(CpuContext ctx)
    {
        while (_cleanupHandlers is { Count: > 0 } handlers)
        {
            var (routine, argument) = handlers.Pop();
            CallCleanupHandler(ctx, routine, argument);
        }
    }

    private static void CallCleanupHandler(CpuContext ctx, ulong routine, ulong argument)
    {
        if (routine == 0 || GuestThreadExecution.Scheduler is not { } scheduler)
        {
            return;
        }

        if (!scheduler.TryCallGuestFunction(ctx, routine, argument, 0, 0, 0, "pthread_cleanup_handler", out var error))
        {
            Console.Error.WriteLine($"[LOADER][WARN] pthread cleanup handler 0x{routine:X16} could not run: {error}");
        }
    }

    [SysAbiExport(Nid = "0D4-FVvEikw", ExportName = "pthread_cancel", Target = Generation.Gen4 | Generation.Gen5, LibraryName = "libkernel")]
    public static int PthreadCancel(CpuContext ctx)
    {
        var thread = ctx[CpuRegister.Rdi];
        if (thread == 0) return ReturnPosix(ctx, Esrch);
        _pendingCancellations[thread] = 0;
        if (Interlocked.Exchange(ref _cancellationReported, 1) == 0)
        {
            Console.Error.WriteLine(
                $"[LOADER][WARN] pthread_cancel(0x{thread:X16}): the target acts on the request at pthread_testcancel; other cancellation points are not emulated.");
        }

        return ReturnPosix(ctx, 0);
    }

    [SysAbiExport(Nid = "nYBrkGDqxh8", ExportName = "pthread_testcancel", Target = Generation.Gen4 | Generation.Gen5, LibraryName = "libkernel")]
    public static int PthreadTestcancel(CpuContext ctx)
    {
        var self = KernelPthreadState.GetCurrentThreadHandle();
        if (!KernelPthreadCompatExports.IsCancellationEnabled || !_pendingCancellations.TryRemove(self, out _))
        {
            return ReturnPosix(ctx, 0);
        }

        ctx[CpuRegister.Rdi] = ThreadCanceled;
        return KernelExports.PosixPthreadExit(ctx);
    }

    [SysAbiExport(Nid = "nnoxZUHK+SA", ExportName = "pthread_getcpuclockid", Target = Generation.Gen5, LibraryName = "libkernel")]
    public static int PthreadGetcpuclockid(CpuContext ctx)
    {
        if (Interlocked.Exchange(ref _cpuClockReported, 1) == 0)
        {
            Console.Error.WriteLine("[LOADER][WARN] pthread_getcpuclockid: per-thread CPU-time clocks are not emulated; returning ENOENT.");
        }

        return ReturnPosix(ctx, Enoent);
    }
}
