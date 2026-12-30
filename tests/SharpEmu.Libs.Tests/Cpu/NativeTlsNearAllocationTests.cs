// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.InteropServices;
using SharpEmu.Core.Cpu.Native;
using Xunit;

namespace SharpEmu.Libs.Tests.Cpu;

public sealed class NativeTlsNearAllocationTests
{
    private const ulong Entry = 0x0F20_0000;
    private const ulong Size = 0x10000;

    [Fact]
    public void OrderNearEntryCandidates_PicksNearestFreeGapAcrossBothSides()
    {
        var free = new List<(ulong Start, ulong End)>
        {
            (0x1_0000, 0x5_0000),
            (0x0F00_0000, 0x0F10_0000),
            (0x1000_0000, 0x1001_0000),
            (0x5000_0000, 0x6000_0000),
        };

        var result = DirectExecutionBackend.OrderNearEntryCandidates(free, Entry, Size, 0x1_0000, Entry + 0x7000_0000);

        Assert.Equal(0x0F0F_0000ul, result[0]);
        Assert.Equal(0x1000_0000ul, result[1]);
        Assert.Equal(0x0004_0000ul, result[2]);
        Assert.Equal(0x5000_0000ul, result[3]);
    }

    [Fact]
    public void OrderNearEntryCandidates_SkipsGapsTooSmallOrOutsideTheWindow()
    {
        var free = new List<(ulong Start, ulong End)>
        {
            (0x0F30_0000, 0x0F30_8000),
            (0x1_4E00_0000, 0x1_5000_0000),
        };

        var result = DirectExecutionBackend.OrderNearEntryCandidates(free, Entry, Size, 0x1_0000, Entry + 0x7000_0000);

        Assert.Empty(result);
    }

    [Fact]
    public void OrderNearEntryCandidates_AlignsToAllocationGranularity()
    {
        var free = new List<(ulong Start, ulong End)> { (0x0F40_1000, 0x0F42_0000) };

        var result = DirectExecutionBackend.OrderNearEntryCandidates(free, Entry, Size, 0x1_0000, Entry + 0x7000_0000);

        Assert.Equal(0x0F41_0000ul, result[0]);
    }

    [Fact]
    public unsafe void TryAllocateNearAddress_FindsRoomWhenOtherThreadsTakeTheSameGap()
    {
        if (!OperatingSystem.IsWindows()) return;
        const int threadCount = 8;
        const int allocationsPerThread = 32;
        var reservation = unchecked((nuint)0x2_0000_0000);
        var probe = VirtualAlloc(0, reservation, 0x2000, 0x04);
        Assert.NotEqual(0, probe);
        Assert.True(VirtualFree(probe, 0, 0x8000));
        var address = (ulong)probe + reservation / 2;

        using var start = new Barrier(threadCount);
        var workers = Enumerable.Range(0, threadCount).Select(_ => TestThread.Run(() =>
        {
            var allocations = new nint[allocationsPerThread];
            start.SignalAndWait();
            for (var index = 0; index < allocations.Length; index++)
                allocations[index] = (nint)DirectExecutionBackend.TryAllocateNearAddress(address, (nuint)Size);
            return allocations;
        })).ToArray();
        var results = workers.SelectMany(static worker => worker.Result).ToArray();

        foreach (var allocation in results.Where(static allocation => allocation != 0))
            Assert.True(VirtualFree(allocation, 0, 0x8000));
        Assert.DoesNotContain(0, results);
        Assert.Equal(results.Length, results.Distinct().Count());
    }

    [DllImport("kernel32.dll")] private static extern nint VirtualAlloc(nint address, nuint size, uint type, uint protection);
    [DllImport("kernel32.dll")] private static extern bool VirtualFree(nint address, nuint size, uint type);
}
