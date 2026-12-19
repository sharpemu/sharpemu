// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using System.Collections.Concurrent;
using SharpEmu.HLE;

namespace SharpEmu.Libs.Kernel;

public static partial class KernelMemoryCompatExports
{
    private const int Enotdir = 20;
    private const int Enotty = 25;
    private const int Erofs = 30;
    private const int Enosys = 78;
    private const int AccessModeMask = 0x7;
    private const int AccessWrite = 0x2;
    private const int AtCurrentDirectory = -100;
    private const uint IoctlSetNonBlocking = 0x8004667E;
    private const uint IoctlReadableBytes = 0x4004667F;
    private const uint IoctlSetCloseOnExec = 0x20006601;
    private const uint IoctlClearCloseOnExec = 0x20006602;
    private const int MaximumMadviseAdvice = 10;

    private static string? _guestWorkingDirectory;
    private static readonly ConcurrentDictionary<uint, byte> _reportedIoctlRequests = new();
    private static int _shmOpenReported;

    private static int PosixErrno(CpuContext ctx, int errno)
    {
        KernelRuntimeCompatExports.TrySetErrno(ctx, errno);
        ctx[CpuRegister.Rax] = ulong.MaxValue;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    private static int PosixSuccess(CpuContext ctx)
    {
        ctx[CpuRegister.Rax] = 0;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    private static int ReadGuestPathArgument(CpuContext ctx, ulong address, out string guestPath)
    {
        guestPath = string.Empty;
        if (address == 0 || !TryReadNullTerminatedUtf8(ctx, address, MaxGuestStringLength, out guestPath))
        {
            return Efault;
        }

        return guestPath.Length == 0 ? Enoent : 0;
    }

    private static string ApplyGuestWorkingDirectory(string guestPath)
    {
        var directory = Volatile.Read(ref _guestWorkingDirectory);
        if (directory is null || guestPath.Length == 0 || guestPath[0] is '/' or '$')
        {
            return guestPath;
        }

        return NormalizeAbsoluteGuestPath(directory + "/" + guestPath);
    }

    private static string NormalizeAbsoluteGuestPath(string guestPath)
    {
        var parts = new List<string>();
        foreach (var part in guestPath.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".")
            {
                continue;
            }

            if (part == "..")
            {
                if (parts.Count != 0)
                {
                    parts.RemoveAt(parts.Count - 1);
                }

                continue;
            }

            parts.Add(part);
        }

        return "/" + string.Join('/', parts);
    }

    private static bool HostPathExists(string hostPath) =>
        !string.IsNullOrWhiteSpace(hostPath) && (HostFileExists(hostPath) || HostDirectoryExists(hostPath));

    [SysAbiExport(
        Nid = "8vE6Z6VEYyk",
        ExportName = "access",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int PosixAccess(CpuContext ctx)
    {
        var error = ReadGuestPathArgument(ctx, ctx[CpuRegister.Rdi], out var guestPath);
        if (error != 0)
        {
            return PosixErrno(ctx, error);
        }

        var mode = unchecked((int)ctx[CpuRegister.Rsi]);
        if ((mode & ~AccessModeMask) != 0)
        {
            return PosixErrno(ctx, Einval);
        }

        var hostPath = ResolveGuestPath(guestPath, out var readOnly);
        if (!HostPathExists(hostPath))
        {
            return PosixErrno(ctx, Enoent);
        }

        return (mode & AccessWrite) != 0 && readOnly ? PosixErrno(ctx, Erofs) : PosixSuccess(ctx);
    }

    [SysAbiExport(
        Nid = "6mMQ1MSPW-Q",
        ExportName = "chdir",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int PosixChdir(CpuContext ctx)
    {
        var error = ReadGuestPathArgument(ctx, ctx[CpuRegister.Rdi], out var guestPath);
        if (error != 0)
        {
            return PosixErrno(ctx, error);
        }

        var absolute = NormalizeAbsoluteGuestPath(ApplyGuestWorkingDirectory(guestPath));
        var hostPath = ResolveGuestPath(absolute);
        if (!HostDirectoryExists(hostPath))
        {
            return PosixErrno(ctx, HostFileExists(hostPath) ? Enotdir : Enoent);
        }

        Volatile.Write(ref _guestWorkingDirectory, absolute);
        return PosixSuccess(ctx);
    }

    [SysAbiExport(
        Nid = "z0dtnPxYgtg",
        ExportName = "chmod",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int PosixChmod(CpuContext ctx) => PosixPathResult(ctx, KernelChmod(ctx));

    [SysAbiExport(
        Nid = "DRGXpDDh8Ng",
        ExportName = "lstat",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int PosixLstat(CpuContext ctx) => PosixStat(ctx);

    [SysAbiExport(
        Nid = "GDuV00CHrUg",
        ExportName = "utimes",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int PosixUtimes(CpuContext ctx) => PosixPathResult(ctx, KernelUtimes(ctx));

    [SysAbiExport(
        Nid = "+0EDo7YzcoU",
        ExportName = "futimes",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int PosixFutimes(CpuContext ctx)
    {
        var descriptor = unchecked((int)ctx[CpuRegister.Rdi]);
        var timesAddress = ctx[CpuRegister.Rsi];
        string? hostPath;
        var isDirectory = false;
        lock (_fdGate)
        {
            if (_openDirectories.TryGetValue(descriptor, out var directory))
            {
                hostPath = directory.Path;
                isDirectory = true;
            }
            else if (_openFiles.TryGetValue(descriptor, out var stream))
            {
                hostPath = (stream as FileStream)?.Name;
                if (hostPath is null)
                {
                    return PosixErrno(ctx, Einval);
                }
            }
            else
            {
                return PosixErrno(ctx, Ebadf);
            }
        }

        if (IsOnArchiveMount(hostPath) || IsUnderApp0Root(hostPath))
        {
            return PosixErrno(ctx, Erofs);
        }

        var access = DateTime.UtcNow;
        var modified = access;
        if (timesAddress != 0)
        {
            if (!ctx.TryReadUInt64(timesAddress, out var accessSeconds) ||
                !ctx.TryReadUInt64(timesAddress + 8, out var accessMicroseconds) ||
                !ctx.TryReadUInt64(timesAddress + 16, out var modifiedSeconds) ||
                !ctx.TryReadUInt64(timesAddress + 24, out var modifiedMicroseconds))
            {
                return PosixErrno(ctx, Efault);
            }

            if (!TryConvertUtimesTimeval(unchecked((long)accessSeconds), unchecked((long)accessMicroseconds), out access) ||
                !TryConvertUtimesTimeval(unchecked((long)modifiedSeconds), unchecked((long)modifiedMicroseconds), out modified))
            {
                return PosixErrno(ctx, Einval);
            }
        }

        try
        {
            if (isDirectory)
            {
                Directory.SetLastAccessTimeUtc(hostPath, access);
                Directory.SetLastWriteTimeUtc(hostPath, modified);
            }
            else
            {
                File.SetLastAccessTimeUtc(hostPath, access);
                File.SetLastWriteTimeUtc(hostPath, modified);
            }
        }
        catch (UnauthorizedAccessException)
        {
            return PosixErrno(ctx, Eacces);
        }
        catch (IOException)
        {
            return PosixErrno(ctx, Einval);
        }

        return PosixSuccess(ctx);
    }

    private static StringComparison HostPathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static bool IsUnderApp0Root(string hostPath)
    {
        var app0Root = ResolveApp0Root();
        if (string.IsNullOrWhiteSpace(app0Root))
        {
            return false;
        }

        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(app0Root));
        var full = Path.GetFullPath(hostPath);
        return full.Equals(root, HostPathComparison) ||
            full.StartsWith(root + Path.DirectorySeparatorChar, HostPathComparison);
    }

    [SysAbiExport(
        Nid = "bGVEgWXy6dg",
        ExportName = "_openat",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int PosixOpenatUnderscore(CpuContext ctx)
    {
        var directoryFd = unchecked((int)ctx[CpuRegister.Rdi]);
        var pathAddress = ctx[CpuRegister.Rsi];
        var flags = unchecked((int)ctx[CpuRegister.Rdx]);
        var error = ReadGuestPathArgument(ctx, pathAddress, out var guestPath);
        if (error != 0)
        {
            return PosixErrno(ctx, error);
        }

        if (guestPath[0] != '/' && directoryFd != AtCurrentDirectory)
        {
            string? directoryPath;
            lock (_fdGate)
            {
                if (!_openDirectories.TryGetValue(directoryFd, out var directory))
                {
                    return PosixErrno(ctx, _openFiles.ContainsKey(directoryFd) ? Enotdir : Ebadf);
                }

                directoryPath = directory.GuestPath;
            }

            if (directoryPath is null)
            {
                return PosixErrno(ctx, Ebadf);
            }

            guestPath = NormalizeAbsoluteGuestPath(directoryPath + "/" + guestPath);
        }

        var result = KernelOpenGuestPath(ctx, guestPath, flags);
        return result == (int)OrbisGen2Result.ORBIS_GEN2_OK ? 0 : PosixFailure(ctx, result);
    }

    private const string DefaultGuestWorkingDirectory = "/app0";

    [SysAbiExport(
        Nid = "Qsxbb+aty0U",
        ExportName = "__getcwd",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int PosixGetcwdSyscall(CpuContext ctx)
    {
        var buffer = ctx[CpuRegister.Rdi];
        var size = ctx[CpuRegister.Rsi];
        if (size == 0)
        {
            return PosixErrno(ctx, Einval);
        }

        var directory = Volatile.Read(ref _guestWorkingDirectory) ?? DefaultGuestWorkingDirectory;
        var bytes = System.Text.Encoding.UTF8.GetBytes(directory + "\0");
        if ((ulong)bytes.Length > size)
        {
            return PosixErrno(ctx, Erange);
        }

        return buffer != 0 && ctx.Memory.TryWrite(buffer, bytes) ? PosixSuccess(ctx) : PosixErrno(ctx, Efault);
    }

    [SysAbiExport(
        Nid = "pd02UI9TbOA",
        ExportName = "readlink",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int PosixReadlink(CpuContext ctx)
    {
        var error = ReadGuestPathArgument(ctx, ctx[CpuRegister.Rdi], out var guestPath);
        if (error != 0)
        {
            return PosixErrno(ctx, error);
        }

        return PosixErrno(ctx, HostPathExists(ResolveGuestPath(guestPath)) ? Einval : Enoent);
    }

    [SysAbiExport(
        Nid = "t6haf4s-eE0",
        ExportName = "fstatat",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int PosixFstatat(CpuContext ctx)
    {
        var directoryFd = unchecked((int)ctx[CpuRegister.Rdi]);
        var statAddress = ctx[CpuRegister.Rdx];
        var error = ReadGuestPathArgument(ctx, ctx[CpuRegister.Rsi], out var guestPath);
        if (error != 0)
        {
            return PosixErrno(ctx, error);
        }

        if (guestPath[0] != '/' && directoryFd != AtCurrentDirectory)
        {
            string? directoryPath;
            lock (_fdGate)
            {
                if (!_openDirectories.TryGetValue(directoryFd, out var directory))
                {
                    return PosixErrno(ctx, _openFiles.ContainsKey(directoryFd) ? Enotdir : Ebadf);
                }

                directoryPath = directory.GuestPath;
            }

            if (directoryPath is null)
            {
                return PosixErrno(ctx, Ebadf);
            }

            guestPath = NormalizeAbsoluteGuestPath(directoryPath + "/" + guestPath);
        }

        if (statAddress == 0)
        {
            return PosixErrno(ctx, Efault);
        }

        var result = KernelStatGuestPath(ctx, guestPath, statAddress);
        return result == (int)OrbisGen2Result.ORBIS_GEN2_OK ? PosixSuccess(ctx) : PosixFailure(ctx, result);
    }

    [SysAbiExport(
        Nid = "sfKygSjIbI8",
        ExportName = "_getdirentries",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int PosixGetdirentriesUnderscore(CpuContext ctx)
    {
        var result = KernelGetdirentries(ctx);
        return result == (int)OrbisGen2Result.ORBIS_GEN2_OK ? result : PosixFailure(ctx, result, Ebadf);
    }

    [SysAbiExport(
        Nid = "PfccT7qURYE",
        ExportName = "ioctl",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int PosixIoctl(CpuContext ctx)
    {
        var descriptor = unchecked((int)ctx[CpuRegister.Rdi]);
        var request = unchecked((uint)ctx[CpuRegister.Rsi]);
        var argument = ctx[CpuRegister.Rdx];
        Stream? stream;
        bool isDirectory;
        lock (_fdGate)
        {
            _openFiles.TryGetValue(descriptor, out stream);
            isDirectory = _openDirectories.ContainsKey(descriptor);
        }

        var hasSocket = KernelSocketCompatExports.TryDescribeSocket(descriptor, out _, out _, out _, out var socket);
        if (stream is null && !isDirectory && !hasSocket && descriptor is not (0 or 1 or 2))
        {
            return PosixErrno(ctx, Ebadf);
        }

        switch (request)
        {
            case IoctlSetCloseOnExec:
            case IoctlClearCloseOnExec:
                return PosixSuccess(ctx);

            case IoctlSetNonBlocking:
            {
                if (argument == 0 || !ctx.TryReadUInt32(argument, out var enabled))
                {
                    return PosixErrno(ctx, Efault);
                }

                if (stream is GuestPipeEndStream pipeEnd)
                {
                    pipeEnd.NonBlocking = enabled != 0;
                }
                else if (socket is not null)
                {
                    try
                    {
                        socket.Blocking = enabled == 0;
                    }
                    catch (System.Net.Sockets.SocketException exception)
                    {
                        return PosixErrno(ctx, KernelSocketCompatExports.MapSocketErrorToPosixErrno(exception.SocketErrorCode));
                    }
                }

                return PosixSuccess(ctx);
            }

            case IoctlReadableBytes:
            {
                long available = 0;
                if (stream is GuestPipeEndStream pipeEnd)
                {
                    available = pipeEnd.ReadPipe?.Available ?? 0;
                }
                else if (socket is not null)
                {
                    try
                    {
                        available = socket.Available;
                    }
                    catch (System.Net.Sockets.SocketException exception)
                    {
                        return PosixErrno(ctx, KernelSocketCompatExports.MapSocketErrorToPosixErrno(exception.SocketErrorCode));
                    }
                }
                else if (stream is { CanSeek: true })
                {
                    available = Math.Max(0, stream.Length - stream.Position);
                }

                Span<byte> value = stackalloc byte[sizeof(int)];
                BinaryPrimitives.WriteInt32LittleEndian(value, (int)Math.Min(available, int.MaxValue));
                return argument != 0 && ctx.Memory.TryWrite(argument, value) ? PosixSuccess(ctx) : PosixErrno(ctx, Efault);
            }

            default:
                if (_reportedIoctlRequests.TryAdd(request, 0))
                {
                    Console.Error.WriteLine(
                        $"[LOADER][WARN] ioctl: request 0x{request:X8} on fd {descriptor} is not supported; returning ENOTTY.");
                }

                return PosixErrno(ctx, Enotty);
        }
    }

    [SysAbiExport(
        Nid = "wW+k21cmbwQ",
        ExportName = "_ioctl",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int PosixIoctlUnderscore(CpuContext ctx) => PosixIoctl(ctx);

    [SysAbiExport(
        Nid = "Jahsnh4KKkg",
        ExportName = "madvise",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int PosixMadvise(CpuContext ctx)
    {
        var advice = unchecked((int)ctx[CpuRegister.Rdx]);
        return advice is < 0 or > MaximumMadviseAdvice ? PosixErrno(ctx, Einval) : PosixSuccess(ctx);
    }

    [SysAbiExport(
        Nid = "QuJYZ2KVGGQ",
        ExportName = "shm_open",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int PosixShmOpen(CpuContext ctx)
    {
        var pathAddress = ctx[CpuRegister.Rdi];
        var name = pathAddress == 1
            ? "SHM_ANON"
            : TryReadNullTerminatedUtf8(ctx, pathAddress, MaxGuestStringLength, out var text) ? text : $"0x{pathAddress:X}";
        if (Interlocked.Exchange(ref _shmOpenReported, 1) == 0)
        {
            Console.Error.WriteLine(
                $"[LOADER][WARN] shm_open('{name}'): POSIX shared memory objects are not supported; returning ENOSYS.");
        }

        return PosixErrno(ctx, Enosys);
    }
}
