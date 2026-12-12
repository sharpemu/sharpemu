// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE;

namespace SharpEmu.Libs.Kernel;

public static partial class KernelMemoryCompatExports
{
    internal static bool TryGetOpenFileStream(int descriptor, out Stream stream)
    {
        lock (_fdGate)
        {
            if (_openFiles.TryGetValue(descriptor, out var found))
            {
                stream = found;
                return true;
            }
        }

        stream = Stream.Null;
        return false;
    }

    internal static bool TryWriteGuestCompat(CpuContext ctx, ulong address, ReadOnlySpan<byte> source) =>
        TryWriteCompat(ctx, address, source);

    internal static bool TryGetPipeEndStream(int descriptor, out GuestPipeEndStream pipeEnd) =>
        TryGetPipeEnd(descriptor, out pipeEnd);

    internal static int RegisterOpenFileStream(Stream stream)
    {
        var descriptor = AllocateGuestFileDescriptor();
        lock (_fdGate)
        {
            _openFiles[descriptor] = stream;
        }

        return descriptor;
    }

    internal static bool IsGuestRangeMapped(ulong start, ulong end)
    {
        lock (_memoryGate)
        {
            var cursor = start;
            while (cursor < end)
            {
                if (!TryFindVirtualQueryRegionLocked(cursor, findNext: false, out var region) || region.IsReserved ||
                    !TryAddU64(region.Address, region.Length, out var regionEnd) || regionEnd <= cursor)
                {
                    return false;
                }

                cursor = regionEnd;
            }
        }

        return true;
    }

    internal enum GuestDescriptorKind
    {
        None,
        File,
        Directory,
        Other,
    }

    internal static GuestDescriptorKind DescribeDescriptor(int descriptor, out string? hostPath)
    {
        lock (_fdGate)
        {
            if (_openDirectories.TryGetValue(descriptor, out var directory))
            {
                hostPath = directory.Path;
                return GuestDescriptorKind.Directory;
            }

            if (_openFiles.TryGetValue(descriptor, out var stream))
            {
                hostPath = stream is FileStream file ? file.Name : null;
                return hostPath is null ? GuestDescriptorKind.Other : GuestDescriptorKind.File;
            }

            hostPath = null;
            return _randomDeviceDescriptors.Contains(descriptor) ? GuestDescriptorKind.Other : GuestDescriptorKind.None;
        }
    }
}
