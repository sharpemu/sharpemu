// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.InteropServices;

namespace SharpEmu.HLE.Diagnostics;

// On a Windows host with little memory a big title loses its pages to the compressed store, down to a tenth of what it has
// committed, and stands still for seconds when it needs them back. A hard minimum keeps the ones in use.
public static class HostWorkingSet
{
    private const uint HardMinimum = 0x1;
    private const uint SoftMaximum = 0x8;

    internal static long ReservedBytes(long totalPhysicalBytes) =>
        totalPhysicalBytes is > 0 and <= GcFootprint.SmallHostBytes ? totalPhysicalBytes / 5 : 0;

    public static void Reserve()
    {
        if (!OperatingSystem.IsWindows()) return;
        var total = GcFootprint.ReadMemory().TotalPhysicalBytes;
        var minimum = ReservedBytes(total);
        if (minimum == 0) return;
        var reserved = TryReserve(minimum, total);
        Console.Error.WriteLine($"[LOADER][INFO] Working set of at least {minimum >> 20} MiB: {(reserved ? "reserved" : $"refused, error {Marshal.GetLastPInvokeError()}")}");
    }

    internal static bool TryReserve(long minimum, long maximum) =>
        SetProcessWorkingSetSizeEx(GetCurrentProcess(), (nuint)minimum, (nuint)maximum, HardMinimum | SoftMaximum);

    [DllImport("kernel32")]
    private static extern nint GetCurrentProcess();

    [DllImport("kernel32", SetLastError = true)]
    private static extern bool SetProcessWorkingSetSizeEx(nint process, nuint minimum, nuint maximum, uint flags);
}
