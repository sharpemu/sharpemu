// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using SharpEmu.HLE;

namespace SharpEmu.Libs.Kernel;

public static partial class KernelPosixCompatExports
{
    private const int Echild = 10;
    private const int Enosys = 78;
    private const int ResourceLimitCount = 15;
    private const int ResourceStack = 3;
    private const int ResourceCore = 4;
    private const int ResourceOpenFiles = 8;
    private const ulong ResourceInfinity = 0x7FFFFFFFFFFFFFFFUL;
    private const ulong MainThreadStackBytes = 0x0020_0000UL;
    private const ulong OpenFileLimit = 0x10000;
    private const int ShellNotFoundStatus = 127 << 8;
    private const int SignalAbort = 6;
    private const int SignalAlternateStackDisabled = 4;
    private const int MinimumSignalStackBytes = 2048;
    private const int SignalInfoSize = 80;
    private const int SignalInfoCodeUser = 0x10001;
    private const int SignalActionInfo = 0x40;
    private const int IntervalTimerCount = 3;

    private static readonly object _resourceLimitGate = new();
    private static readonly (ulong Current, ulong Maximum)[] _resourceLimits = CreateResourceLimits();
    private static readonly ConcurrentDictionary<string, byte> _reportedUnsupportedProcessCalls = new(StringComparer.Ordinal);

    [ThreadStatic]
    private static (ulong Base, ulong Size, int Flags) _signalAlternateStack;

    private static (ulong Current, ulong Maximum)[] CreateResourceLimits()
    {
        var limits = new (ulong Current, ulong Maximum)[ResourceLimitCount];
        Array.Fill(limits, (ResourceInfinity, ResourceInfinity));
        limits[ResourceStack] = (MainThreadStackBytes, MainThreadStackBytes);
        limits[ResourceCore] = (0, 0);
        limits[ResourceOpenFiles] = (OpenFileLimit, OpenFileLimit);
        return limits;
    }

    private static void ReportUnsupportedProcessCall(string call, string detail)
    {
        if (_reportedUnsupportedProcessCalls.TryAdd(call, 0))
        {
            Console.Error.WriteLine($"[LOADER][WARN] {call}: {detail}");
        }
    }

    [SysAbiExport(Nid = "AxUhC3zNrhk", ExportName = "issetugid", Target = Generation.Gen5, LibraryName = "libkernel")]
    public static int Issetugid(CpuContext ctx) => ReturnPosix(ctx, 0);

    [SysAbiExport(Nid = "Wh7HbV7JFqc", ExportName = "getrlimit", Target = Generation.Gen5, LibraryName = "libkernel")]
    public static int Getrlimit(CpuContext ctx)
    {
        var resource = unchecked((int)ctx[CpuRegister.Rdi]);
        var output = ctx[CpuRegister.Rsi];
        if (resource is < 0 or >= ResourceLimitCount) return PosixFailure(ctx, Einval);
        (ulong Current, ulong Maximum) limit;
        lock (_resourceLimitGate)
        {
            limit = _resourceLimits[resource];
        }

        return GuestWriteU64(ctx, output, limit.Current) && GuestWriteU64(ctx, output + 8, limit.Maximum)
            ? ReturnPosix(ctx, 0)
            : PosixFailure(ctx, Efault);
    }

    [SysAbiExport(Nid = "4X0QwvuCfjc", ExportName = "setrlimit", Target = Generation.Gen5, LibraryName = "libkernel")]
    public static int Setrlimit(CpuContext ctx)
    {
        var resource = unchecked((int)ctx[CpuRegister.Rdi]);
        var input = ctx[CpuRegister.Rsi];
        if (resource is < 0 or >= ResourceLimitCount) return PosixFailure(ctx, Einval);
        if (!GuestReadU64(ctx, input, out var current) || !GuestReadU64(ctx, input + 8, out var maximum))
        {
            return PosixFailure(ctx, Efault);
        }

        if (current > maximum) return PosixFailure(ctx, Einval);
        lock (_resourceLimitGate)
        {
            if (maximum > _resourceLimits[resource].Maximum) return PosixFailure(ctx, Eperm);
            _resourceLimits[resource] = (current, maximum);
        }

        return ReturnPosix(ctx, 0);
    }

    [SysAbiExport(Nid = "W0xkN0+ZkCE", ExportName = "kill", Target = Generation.Gen5, LibraryName = "libkernel")]
    public static int Kill(CpuContext ctx)
    {
        var processId = unchecked((int)ctx[CpuRegister.Rdi]);
        var signal = unchecked((int)ctx[CpuRegister.Rsi]);
        if (processId != 0 && processId != -1 && processId != Environment.ProcessId)
        {
            return PosixFailure(ctx, Esrch);
        }

        return RaiseSignal(ctx, signal, "kill");
    }

    [SysAbiExport(Nid = "0t0-MxQNwK4", ExportName = "raise", Target = Generation.Gen5, LibraryName = "libkernel")]
    public static int Raise(CpuContext ctx) => RaiseSignal(ctx, unchecked((int)ctx[CpuRegister.Rdi]), "raise");

    private static int RaiseSignal(CpuContext ctx, int signal, string call)
    {
        if (signal is < 0 or > MaxSignal) return PosixFailure(ctx, Einval);
        if (signal == 0) return ReturnPosix(ctx, 0);

        ulong handler;
        int flags;
        lock (_signalGate)
        {
            handler = BitConverter.ToUInt64(_signalDispositions[signal], 0);
            flags = BitConverter.ToInt32(_signalDispositions[signal], SigactionFlagsOffset);
        }

        if (handler == 1) return ReturnPosix(ctx, 0);
        if (handler > 1) return CallSignalHandler(ctx, signal, handler, flags, call);

        switch (signal)
        {
            case 16 or 19 or 20 or 28 or 29 or 32 or 33:
                return ReturnPosix(ctx, 0);
            case 17 or 18 or 21 or 22:
                ReportUnsupportedProcessCall($"{call}-stop", $"signal {signal} would stop the process; stopping is not emulated, so the guest keeps running.");
                return ReturnPosix(ctx, 0);
        }

        if (signal == SignalAbort)
        {
            Console.Error.WriteLine($"[LOADER][INFO] {call}(SIGABRT) by guest - terminating");
            GuestThreadExecution.RequestCurrentEntryExit("abort", -1);
            return ReturnPosix(ctx, -1);
        }

        Console.Error.WriteLine($"[LOADER][INFO] {call}({signal}) by guest with the default action - terminating");
        GuestThreadExecution.RequestCurrentEntryExit(call, 128 + signal);
        return ReturnPosix(ctx, 0);
    }

    private static unsafe int CallSignalHandler(CpuContext ctx, int signal, ulong handler, int flags, string call)
    {
        if (GuestThreadExecution.Scheduler is not { } scheduler)
        {
            return PosixFailure(ctx, Enosys);
        }

        var information = (byte*)NativeMemory.AllocZeroed(SignalInfoSize);
        try
        {
            *(int*)information = signal;
            *(int*)(information + 8) = SignalInfoCodeUser;
            *(int*)(information + 12) = Environment.ProcessId;
            var informationAddress = (flags & SignalActionInfo) != 0 ? (ulong)information : 0;
            if (!scheduler.TryCallGuestFunction(ctx, handler, (ulong)signal, informationAddress, 0, 0, 0,
                    $"{call}_signal_handler", out _, out var error))
            {
                Console.Error.WriteLine($"[LOADER][WARN] {call}({signal}): the guest handler 0x{handler:X16} could not run: {error}");
                return PosixFailure(ctx, Enosys);
            }
        }
        finally
        {
            NativeMemory.Free(information);
        }

        return ReturnPosix(ctx, 0);
    }

    [SysAbiExport(Nid = "sHziAegVp74", ExportName = "sigaltstack", Target = Generation.Gen5, LibraryName = "libkernel")]
    public static int Sigaltstack(CpuContext ctx)
    {
        var requested = ctx[CpuRegister.Rdi];
        var previous = ctx[CpuRegister.Rsi];
        var current = _signalAlternateStack;
        if (current.Flags == 0 && current.Base == 0)
        {
            current = (0, 0, SignalAlternateStackDisabled);
        }

        if (requested != 0)
        {
            if (!GuestReadU64(ctx, requested, out var stackBase) ||
                !GuestReadU64(ctx, requested + 8, out var stackSize) ||
                !GuestReadU32(ctx, requested + 16, out var stackFlags))
            {
                return PosixFailure(ctx, Efault);
            }

            if ((stackFlags & ~SignalAlternateStackDisabled) != 0) return PosixFailure(ctx, Einval);
            if ((stackFlags & SignalAlternateStackDisabled) == 0 && stackSize < MinimumSignalStackBytes)
            {
                return PosixFailure(ctx, Enomem);
            }
        }

        if (previous != 0 &&
            (!GuestWriteU64(ctx, previous, current.Base) ||
             !GuestWriteU64(ctx, previous + 8, current.Size) ||
             !GuestWriteU32(ctx, previous + 16, unchecked((uint)current.Flags))))
        {
            return PosixFailure(ctx, Efault);
        }

        if (requested != 0)
        {
            GuestReadU64(ctx, requested, out var stackBase);
            GuestReadU64(ctx, requested + 8, out var stackSize);
            GuestReadU32(ctx, requested + 16, out var stackFlags);
            _signalAlternateStack = (stackFlags & SignalAlternateStackDisabled) != 0
                ? (0, 0, SignalAlternateStackDisabled)
                : (stackBase, stackSize, 0);
        }

        return ReturnPosix(ctx, 0);
    }

    [SysAbiExport(Nid = "hPWDGx8ioXQ", ExportName = "setitimer", Target = Generation.Gen5, LibraryName = "libkernel")]
    public static int Setitimer(CpuContext ctx)
    {
        var which = unchecked((int)ctx[CpuRegister.Rdi]);
        var requested = ctx[CpuRegister.Rsi];
        var previous = ctx[CpuRegister.Rdx];
        if (which is < 0 or >= IntervalTimerCount) return PosixFailure(ctx, Einval);
        var arms = false;
        if (requested != 0)
        {
            var value = new byte[32];
            if (!GuestRead(ctx, requested, value)) return PosixFailure(ctx, Efault);
            arms = value.AsSpan(16).IndexOfAnyExcept((byte)0) >= 0;
        }

        if (previous != 0 && !GuestWrite(ctx, previous, new byte[32])) return PosixFailure(ctx, Efault);
        if (!arms) return ReturnPosix(ctx, 0);

        ReportUnsupportedProcessCall("setitimer", $"timer {which} would deliver a signal; interval timers are not emulated, returning ENOSYS.");
        return PosixFailure(ctx, Enosys);
    }

    [SysAbiExport(Nid = "KaK52lYTBIs", ExportName = "execv", Target = Generation.Gen5, LibraryName = "libkernel")]
    public static int Execv(CpuContext ctx) => RejectExec(ctx, "execv");

    [SysAbiExport(Nid = "kdguLiAheLI", ExportName = "execve", Target = Generation.Gen5, LibraryName = "libkernel")]
    public static int Execve(CpuContext ctx) => RejectExec(ctx, "execve");

    private static int RejectExec(CpuContext ctx, string call)
    {
        var path = KernelMemoryCompatExports.TryReadNullTerminatedUtf8(ctx, ctx[CpuRegister.Rdi], 1024, out var text) ? text : "?";
        Console.Error.WriteLine($"[LOADER][WARN] {call}('{path}'): replacing the process image is not supported; returning ENOSYS.");
        return PosixFailure(ctx, Enosys);
    }

    [SysAbiExport(Nid = "Jc6E7N+dHz0", ExportName = "system", Target = Generation.Gen5, LibraryName = "libkernel")]
    public static int SystemCommand(CpuContext ctx)
    {
        var command = ctx[CpuRegister.Rdi];
        if (command == 0) return ReturnPosix(ctx, 0);
        var text = KernelMemoryCompatExports.TryReadNullTerminatedUtf8(ctx, command, 4096, out var value) ? value : "?";
        Console.Error.WriteLine($"[LOADER][WARN] system('{text}'): there is no command interpreter; reporting exit status 127.");
        return ReturnPosix(ctx, ShellNotFoundStatus);
    }

    [SysAbiExport(Nid = "ldVb3lc75PE", ExportName = "wait", Target = Generation.Gen5, LibraryName = "libkernel")]
    public static int Wait(CpuContext ctx) => PosixFailure(ctx, Echild);

    [SysAbiExport(Nid = "dTnYqqLIQ6c", ExportName = "waitpid", Target = Generation.Gen5, LibraryName = "libkernel")]
    public static int Waitpid(CpuContext ctx) => PosixFailure(ctx, Echild);

    [SysAbiExport(Nid = "U9t5kJAWPnA", ExportName = "pthread_atfork", Target = Generation.Gen5, LibraryName = "libkernel")]
    public static int PthreadAtfork(CpuContext ctx) => ReturnPosix(ctx, 0);
}
