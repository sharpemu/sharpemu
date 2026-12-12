// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.InteropServices;
using SharpEmu.HLE;

namespace SharpEmu.Libs.Kernel;

public static partial class KernelPosixCompatExports
{
    private const int Eio = 5;
    private const int StatfsSize = 472;
    private const uint StatfsVersion = 0x20030518;
    private const ulong MountReadOnly = 0x1;
    private const uint FileReadOnlyVolume = 0x80000;
    private const int OwnerWriteBit = 0x80;
    private static int _directoryModeReported;

    [SysAbiExport(Nid = "n01yNbQO5W4", ExportName = "fchmod", Target = Generation.Gen5, LibraryName = "libkernel")]
    public static int Fchmod(CpuContext ctx)
    {
        var descriptor = unchecked((int)ctx[CpuRegister.Rdi]);
        var mode = unchecked((int)ctx[CpuRegister.Rsi]) & 0xFFF;
        var kind = KernelMemoryCompatExports.DescribeDescriptor(descriptor, out var path);
        switch (kind)
        {
            case KernelMemoryCompatExports.GuestDescriptorKind.None:
                return PosixFailure(ctx, KernelSocketCompatExports.IsSocketDescriptor(descriptor) ? Einval : Ebadf);
            case KernelMemoryCompatExports.GuestDescriptorKind.Other:
                return PosixFailure(ctx, Einval);
        }

        try
        {
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(path!, (UnixFileMode)mode);
            }
            else if (kind == KernelMemoryCompatExports.GuestDescriptorKind.File)
            {
                var attributes = File.GetAttributes(path!);
                var updated = (mode & OwnerWriteBit) == 0
                    ? attributes | FileAttributes.ReadOnly
                    : attributes & ~FileAttributes.ReadOnly;
                if (updated != attributes)
                {
                    File.SetAttributes(path!, updated);
                }
            }
            else if (Interlocked.Exchange(ref _directoryModeReported, 1) == 0)
            {
                Console.Error.WriteLine($"[LOADER][INFO] fchmod: Windows directories have no permission bits; mode 0{Convert.ToString(mode, 8)} on '{path}' is not stored.");
            }
        }
        catch (UnauthorizedAccessException)
        {
            return PosixFailure(ctx, Eperm);
        }
        catch (IOException)
        {
            return PosixFailure(ctx, Eio);
        }

        return ReturnPosix(ctx, 0);
    }

    [SysAbiExport(Nid = "17Mfe1B3X6U", ExportName = "_fstatfs", Target = Generation.Gen5, LibraryName = "libkernel")]
    public static int Fstatfs(CpuContext ctx)
    {
        var descriptor = unchecked((int)ctx[CpuRegister.Rdi]);
        var output = ctx[CpuRegister.Rsi];
        var kind = KernelMemoryCompatExports.DescribeDescriptor(descriptor, out var path);
        switch (kind)
        {
            case KernelMemoryCompatExports.GuestDescriptorKind.None:
                return PosixFailure(ctx, KernelSocketCompatExports.IsSocketDescriptor(descriptor) ? Einval : Ebadf);
            case KernelMemoryCompatExports.GuestDescriptorKind.Other:
                return PosixFailure(ctx, Einval);
        }

        if (!TryQueryHostVolume(path!, out var volume))
        {
            Console.Error.WriteLine($"[LOADER][WARN] _fstatfs: the host volume of '{path}' could not be queried; returning EIO.");
            return PosixFailure(ctx, Eio);
        }

        var record = new byte[StatfsSize];
        BitConverter.GetBytes(StatfsVersion).CopyTo(record, 0);
        BitConverter.GetBytes(volume.ReadOnly ? MountReadOnly : 0UL).CopyTo(record, 8);
        BitConverter.GetBytes(volume.BlockSize).CopyTo(record, 16);
        BitConverter.GetBytes(volume.BlockSize).CopyTo(record, 24);
        BitConverter.GetBytes(volume.TotalBytes / volume.BlockSize).CopyTo(record, 32);
        BitConverter.GetBytes(volume.FreeBytes / volume.BlockSize).CopyTo(record, 40);
        BitConverter.GetBytes(volume.AvailableBytes / volume.BlockSize).CopyTo(record, 48);
        BitConverter.GetBytes(volume.NameMax).CopyTo(record, 184);
        return GuestWrite(ctx, output, record) ? ReturnPosix(ctx, 0) : PosixFailure(ctx, Efault);
    }

    private readonly record struct HostVolume(ulong BlockSize, ulong TotalBytes, ulong FreeBytes, ulong AvailableBytes, uint NameMax, bool ReadOnly);

    private static bool TryQueryHostVolume(string path, out HostVolume volume)
    {
        volume = default;
        if (OperatingSystem.IsWindows())
        {
            var root = new char[Math.Max(path.Length + 2, 260)];
            if (!GetVolumePathNameW(path, root, (uint)root.Length))
            {
                return false;
            }

            var rootPath = new string(root, 0, Array.IndexOf(root, '\0') is var end and >= 0 ? end : root.Length);
            if (!GetDiskFreeSpaceW(rootPath, out var sectorsPerCluster, out var bytesPerSector, out _, out _) ||
                !GetDiskFreeSpaceExW(rootPath, out var available, out var total, out var totalFree) ||
                !GetVolumeInformationW(rootPath, null, 0, out _, out var nameMax, out var flags, null, 0))
            {
                return false;
            }

            var cluster = (ulong)sectorsPerCluster * bytesPerSector;
            if (cluster == 0)
            {
                return false;
            }

            volume = new HostVolume(cluster, total, totalFree, available, nameMax, (flags & FileReadOnlyVolume) != 0);
            return true;
        }

        var drive = DriveInfo.GetDrives()
            .Where(candidate => path.StartsWith(candidate.RootDirectory.FullName, StringComparison.Ordinal))
            .MaxBy(candidate => candidate.RootDirectory.FullName.Length);
        if (drive is null || !drive.IsReady)
        {
            return false;
        }

        volume = new HostVolume(4096, (ulong)drive.TotalSize, (ulong)drive.TotalFreeSpace, (ulong)drive.AvailableFreeSpace, 255, false);
        return true;
    }

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumePathNameW(string fileName, [Out] char[] volumePathName, uint bufferLength);

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetDiskFreeSpaceW(string rootPathName, out uint sectorsPerCluster, out uint bytesPerSector,
        out uint numberOfFreeClusters, out uint totalNumberOfClusters);

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetDiskFreeSpaceExW(string directoryName, out ulong freeBytesAvailable, out ulong totalNumberOfBytes,
        out ulong totalNumberOfFreeBytes);

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumeInformationW(string rootPathName, char[]? volumeNameBuffer, uint volumeNameSize,
        out uint volumeSerialNumber, out uint maximumComponentLength, out uint fileSystemFlags, char[]? fileSystemNameBuffer,
        uint fileSystemNameSize);
}
