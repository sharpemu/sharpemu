// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SharpEmu.Libs.Tests.VideoOut;

internal static class PinnedRaceThreads
{
    private static readonly byte[] Allowed = GetAllowed();
    private static readonly int[] Cpus = Enumerable.Range(0, 8 * Allowed.Length)
        .Where(cpu => (Allowed[cpu / 8] & (1 << (cpu % 8))) != 0).ToArray();

    // A failure in pinning or in the action runs onFailure first, so the other threads of the schedule can stop.
    internal static Task Run(int lane, Action action, Action? onFailure = null) => Task.Factory.StartNew(() =>
    {
        try
        {
            Pin(lane);
            action();
        }
        catch
        {
            onFailure?.Invoke();
            throw;
        }
    }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    // A stress test's default count is short and still catches the race it guards; SHARPEMU_STRESS_SCALE multiplies it for
    // a longer local run.
    internal static int Scaled(int count) =>
        int.TryParse(Environment.GetEnvironmentVariable("SHARPEMU_STRESS_SCALE"), out var scale) && scale > 1 ? checked(count * scale) : count;

    // Only used on dedicated threads which exit with the test. Honor process affinity on constrained runners.
    internal static void Pin(int lane)
    {
        if (Cpus.Length == 0) return;
        int cpu = Cpus[lane % Cpus.Length];
        if (OperatingSystem.IsWindows())
        {
            if (SetThreadAffinityMask(GetCurrentThread(), (nuint)1 << cpu) == 0)
                throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
        else if (OperatingSystem.IsLinux())
        {
            var mask = new byte[Allowed.Length];
            mask[cpu / 8] = (byte)(1 << (cpu % 8));
            if (sched_setaffinity(0, (nuint)mask.Length, mask) != 0)
                throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
    }

    private static byte[] GetAllowed()
    {
        if (OperatingSystem.IsWindows())
        {
            using var process = Process.GetCurrentProcess();
            return BitConverter.GetBytes(process.ProcessorAffinity.ToInt64());
        }
        if (!OperatingSystem.IsLinux()) return [];
        var mask = new byte[128];
        if (sched_getaffinity(Environment.ProcessId, (nuint)mask.Length, mask) != 0)
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        return mask;
    }

    [DllImport("kernel32.dll")] private static extern nint GetCurrentThread();
    [DllImport("kernel32.dll", SetLastError = true)] private static extern nuint SetThreadAffinityMask(nint thread, nuint mask);
    [DllImport("libc", SetLastError = true)] private static extern int sched_getaffinity(int pid, nuint size, [Out] byte[] mask);
    [DllImport("libc", SetLastError = true)] private static extern int sched_setaffinity(int pid, nuint size, byte[] mask);
}
