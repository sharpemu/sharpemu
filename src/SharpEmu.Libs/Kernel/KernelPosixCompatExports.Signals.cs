// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE;

namespace SharpEmu.Libs.Kernel;

public static partial class KernelPosixCompatExports
{
    private const int Efault = 14;
    private const int Einval = 22;
    private const int MaxSignal = 128;
    private const int Sigkill = 9;
    private const int Sigsegv = 11;
    private const int Sigstop = 17;
    private const int SigactionSize = 32;
    private const int SigactionFlagsOffset = 8;
    private const int SignalSetSize = 16;
    private const int SaDefinedFlags = 0x7F;

    private static readonly object _signalGate = new();
    private static readonly byte[][] _signalDispositions = Enumerable.Range(0, MaxSignal + 1).Select(_ => new byte[SigactionSize]).ToArray();
    private static int _signalDeliveryReported;

    private static int ReturnPosix(CpuContext ctx, long value)
    {
        ctx[CpuRegister.Rax] = unchecked((ulong)value);
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    private static int OrbisToErrno(int result) => result & 0xFFFF;

    [SysAbiExport(Nid = "+F7C-hdk7+E", ExportName = "sigemptyset", Target = Generation.Gen5, LibraryName = "libkernel")]
    public static int Sigemptyset(CpuContext ctx)
    {
        return GuestWrite(ctx, ctx[CpuRegister.Rdi], new byte[SignalSetSize]) ? ReturnPosix(ctx, 0) : PosixFailure(ctx, Efault);
    }

    [SysAbiExport(Nid = "Nd-u09VFSCA", ExportName = "sigdelset", Target = Generation.Gen5, LibraryName = "libkernel")]
    public static int Sigdelset(CpuContext ctx)
    {
        var set = ctx[CpuRegister.Rdi];
        var signal = unchecked((int)ctx[CpuRegister.Rsi]);
        if (signal is < 1 or > MaxSignal) return PosixFailure(ctx, Einval);
        var word = set + (ulong)((signal - 1) / 32 * 4);
        if (!GuestReadU32(ctx, word, out var bits)) return PosixFailure(ctx, Efault);
        bits &= ~(1u << ((signal - 1) % 32));
        return GuestWriteU32(ctx, word, bits) ? ReturnPosix(ctx, 0) : PosixFailure(ctx, Efault);
    }

    [SysAbiExport(Nid = "KiJEPEWRyUY", ExportName = "sigaction", Target = Generation.Gen5, LibraryName = "libkernel")]
    public static int Sigaction(CpuContext ctx)
    {
        var signal = unchecked((int)ctx[CpuRegister.Rdi]);
        var action = ctx[CpuRegister.Rsi];
        var previous = ctx[CpuRegister.Rdx];
        byte[]? requested = null;
        if (action != 0)
        {
            requested = new byte[SigactionSize];
            if (!GuestRead(ctx, action, requested)) return PosixFailure(ctx, Efault);
        }

        if (signal is < 1 or > MaxSignal) return PosixFailure(ctx, Einval);
        if (requested is not null)
        {
            var handler = BitConverter.ToUInt64(requested, 0);
            var flags = BitConverter.ToInt32(requested, SigactionFlagsOffset);
            if (handler > 1 && (flags & ~SaDefinedFlags) != 0) return PosixFailure(ctx, Einval);
            if (signal is Sigkill or Sigstop && handler != 0) return PosixFailure(ctx, Einval);
            if (handler > 1 && signal != Sigsegv && Interlocked.Exchange(ref _signalDeliveryReported, 1) == 0)
            {
                Console.Error.WriteLine(
                    $"[LOADER][WARN] sigaction: guest handler 0x{handler:X16} for signal {signal} is recorded, but SharpEmu delivers only SIGSEGV for guest memory faults.");
            }
        }

        lock (_signalGate)
        {
            var old = (byte[])_signalDispositions[signal].Clone();
            if (requested is not null) _signalDispositions[signal] = requested;
            if (previous != 0 && !GuestWrite(ctx, previous, old)) return PosixFailure(ctx, Efault);
        }

        return ReturnPosix(ctx, 0);
    }

    [SysAbiExport(Nid = "UDCI-WazohQ", ExportName = "_sigaction", Target = Generation.Gen5, LibraryName = "libkernel")]
    public static int SigactionUnderscore(CpuContext ctx) => Sigaction(ctx);

    public static bool TryGetSignalAction(int signal, out ulong handler, out int flags)
    {
        handler = 0;
        flags = 0;
        if (signal is < 1 or > MaxSignal) return false;
        lock (_signalGate)
        {
            var disposition = _signalDispositions[signal];
            handler = BitConverter.ToUInt64(disposition, 0);
            flags = BitConverter.ToInt32(disposition, SigactionFlagsOffset);
        }

        return handler > 1;
    }

    public static void ResetSignalAction(int signal)
    {
        if (signal is < 1 or > MaxSignal) return;
        lock (_signalGate)
        {
            _signalDispositions[signal] = new byte[SigactionSize];
        }
    }

    [SysAbiExport(Nid = "2G6i6hMIUUY", ExportName = "getdents", Target = Generation.Gen5, LibraryName = "libkernel")]
    public static int Getdents(CpuContext ctx)
    {
        var result = KernelMemoryCompatExports.KernelGetdents(ctx);
        return result == (int)OrbisGen2Result.ORBIS_GEN2_OK ? result : PosixFailure(ctx, OrbisToErrno(result));
    }

    [SysAbiExport(Nid = "Jb2uGFMr688", ExportName = "pthread_getaffinity_np", Target = Generation.Gen5, LibraryName = "libkernel")]
    public static int PthreadGetaffinityNp(CpuContext ctx)
    {
        var size = ctx[CpuRegister.Rsi];
        var set = ctx[CpuRegister.Rdx];
        if (set == 0 || size < sizeof(ulong)) return ReturnPosix(ctx, Einval);
        if (size > sizeof(ulong) && !GuestWrite(ctx, set + sizeof(ulong), new byte[(int)Math.Min(size - sizeof(ulong), 1024UL)]))
        {
            return ReturnPosix(ctx, Efault);
        }

        ctx[CpuRegister.Rsi] = set;
        var result = KernelPthreadExtendedCompatExports.PthreadGetaffinity(ctx);
        return ReturnPosix(ctx, result == (int)OrbisGen2Result.ORBIS_GEN2_OK ? 0 : OrbisToErrno(result));
    }

    [SysAbiExport(Nid = "-Jp7F+pXxNg", ExportName = "pipe", Target = Generation.Gen5, LibraryName = "libkernel")]
    public static int Pipe(CpuContext ctx)
    {
        var descriptors = ctx[CpuRegister.Rdi];
        var pipe = new GuestPipe();
        var reader = new GuestPipeEndStream(pipe, null);
        var writer = new GuestPipeEndStream(null, pipe);
        var readDescriptor = KernelMemoryCompatExports.RegisterOpenFileStream(reader);
        var writeDescriptor = KernelMemoryCompatExports.RegisterOpenFileStream(writer);
        if (!GuestWriteU32(ctx, descriptors, unchecked((uint)readDescriptor)) ||
            !GuestWriteU32(ctx, descriptors + 4, unchecked((uint)writeDescriptor)))
        {
            return PosixFailure(ctx, Efault);
        }

        return ReturnPosix(ctx, 0);
    }
}
