// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Core.Cpu.Native;
using SharpEmu.HLE;
using SharpEmu.Libs.Kernel;
using SharpEmu.Libs.LibcStdio;
using SharpEmu.Libs.Tests.Agc;
using System.Runtime.InteropServices;
using Xunit;

namespace SharpEmu.Libs.Tests.Cpu;

[Collection(AgcCommandBufferChainCollection.Name)]
public sealed unsafe class GuestFastPathStubTests
{
    private const ulong Sentinel = 0x5EEDFACE_0BADF00DUL;
    private const string KeyCreateNid = "mqULNdimTn0";
    private const string KeyDeleteNid = "6BpEZuDT7YI";
    private const string SetspecificNid = "WrOLvHU0yQM";
    private const int ScanRegionBytes = 0x2000;

    [DllImport("kernel32.dll")]
    private static extern uint TlsAlloc();

    [DllImport("kernel32.dll")]
    private static extern bool TlsFree(uint index);

    [DllImport("kernel32.dll")]
    private static extern bool TlsSetValue(uint index, nint value);

    private static bool NativeWindows => OperatingSystem.IsWindows() && RuntimeInformation.ProcessArchitecture == Architecture.X64;

    private static ModuleManager CreateManager()
    {
        var manager = new ModuleManager();
        manager.RegisterExports(SharpEmu.Generated.SysAbiExportRegistry.CreateExports(Generation.Gen5));
        return manager;
    }

    private static ulong Dispatch(ModuleManager manager, ICpuMemory memory, string nid, ulong rdi, ulong rsi = 0)
    {
        var context = new CpuContext(memory, Generation.Gen5);
        context[CpuRegister.Rdi] = rdi;
        context[CpuRegister.Rsi] = rsi;
        manager.Dispatch(nid, context);
        return context[CpuRegister.Rax];
    }

    [Theory]
    [InlineData(DirectExecutionBackend.PthreadSelfStubNid)]
    [InlineData(DirectExecutionBackend.PosixPthreadSelfStubNid)]
    public void TheSelfStubAnswersOnlyForABoundGuestThread(string nid)
    {
        if (!NativeWindows)
        {
            return;
        }

        var tlsIndex = TlsAlloc();
        var block = (byte*)NativeMemory.AllocZeroed(GuestFastPath.BlockSize);
        try
        {
            if (tlsIndex >= DirectExecutionBackend.WindowsTlsMaximumSlots)
            {
                return;
            }

            using var self = new GuestStubTests.GuestStubHarness(fallback => DirectExecutionBackend.EmitGuestThreadStub(nid, tlsIndex, fallback));
            Assert.True(TlsSetValue(tlsIndex, 0));
            Assert.Equal(Sentinel, self.Call(0, 0, 0, 0, 0));
            Assert.True(TlsSetValue(tlsIndex, (nint)block));
            Assert.Equal(Sentinel, self.Call(0, 0, 0, 0, 0));
            const ulong handle = 0x0000_7F12_3456_7890UL;
            *(ulong*)(block + GuestFastPath.BlockSelfHandleOffset) = handle;
            Assert.Equal(handle, self.Call(0, 0, 0, 0, 0));
            Assert.Equal(handle, self.Call(0, 0, 0, 0, 0));
            Assert.Equal(2L, *(long*)(block + GuestFastPath.BlockSelfHitsOffset));
        }
        finally
        {
            if (tlsIndex != uint.MaxValue)
            {
                TlsSetValue(tlsIndex, 0);
                TlsFree(tlsIndex);
            }

            NativeMemory.Free(block);
        }
    }

    [Theory]
    [InlineData(DirectExecutionBackend.PthreadGetthreadidStubNid)]
    [InlineData(DirectExecutionBackend.PosixPthreadGetthreadidStubNid)]
    public void TheThreadIdStubAnswersTheIdTheExportPublished(string nid)
    {
        if (!NativeWindows)
        {
            return;
        }

        var tlsIndex = TlsAlloc();
        var block = (byte*)NativeMemory.AllocZeroed(GuestFastPath.BlockSize);
        try
        {
            if (tlsIndex >= DirectExecutionBackend.WindowsTlsMaximumSlots)
            {
                return;
            }

            using var threadId = new GuestStubTests.GuestStubHarness(fallback => DirectExecutionBackend.EmitGuestThreadStub(nid, tlsIndex, fallback));
            Assert.True(TlsSetValue(tlsIndex, 0));
            Assert.Equal(Sentinel, threadId.Call(0, 0, 0, 0, 0));
            Assert.True(TlsSetValue(tlsIndex, (nint)block));
            *(ulong*)(block + GuestFastPath.BlockOwnerHandleOffset) = KernelPthreadState.GetCurrentThreadHandle();
            Assert.Equal(Sentinel, threadId.Call(0, 0, 0, 0, 0));
            var expected = Dispatch(CreateManager(), new GuestMutexStubTests.DirectMemory(), nid, 0);
            Assert.NotEqual(0UL, expected);
            *(ulong*)(block + GuestFastPath.BlockThreadUniqueIdOffset) = expected;
            Assert.Equal(expected, threadId.Call(0, 0, 0, 0, 0));
        }
        finally
        {
            if (tlsIndex != uint.MaxValue)
            {
                TlsSetValue(tlsIndex, 0);
                TlsFree(tlsIndex);
            }

            NativeMemory.Free(block);
        }
    }

    [Theory]
    [InlineData(DirectExecutionBackend.PthreadGetspecificStubNid)]
    [InlineData(DirectExecutionBackend.PosixPthreadGetspecificStubNid)]
    public void TheGetspecificStubReturnsWhatTheExportReturns(string nid)
    {
        if (!NativeWindows)
        {
            return;
        }

        var manager = CreateManager();
        var memory = new GuestMutexStubTests.DirectMemory();
        var tlsIndex = TlsAlloc();
        var block = (byte*)NativeMemory.AllocZeroed(GuestFastPath.BlockSize);
        var keys = new List<int>();
        try
        {
            if (tlsIndex >= DirectExecutionBackend.WindowsTlsMaximumSlots)
            {
                return;
            }

            using var getspecific = new GuestStubTests.GuestStubHarness(fallback => DirectExecutionBackend.EmitGuestThreadStub(nid, tlsIndex, fallback));
            Assert.True(TlsSetValue(tlsIndex, (nint)block));
            Assert.Equal(Sentinel, getspecific.Call(1, 0, 0, 0, 0));

            var handle = KernelPthreadState.GetCurrentThreadHandle();
            *(nint*)(block + GuestFastPath.BlockTlsValuesOffset) = GuestFastPath.GetOrCreateTable(handle);
            var keyAddress = memory.Allocate(8);
            for (var index = 0; index < 6; index++)
            {
                Assert.Equal(0UL, Dispatch(manager, memory, KeyCreateNid, keyAddress));
                var key = *(int*)keyAddress;
                keys.Add(key);
                if (index % 2 == 0)
                {
                    Assert.Equal(0UL, Dispatch(manager, memory, SetspecificNid, (ulong)key, 0xABCD_0000_0000_1000UL + (ulong)index));
                }
            }

            var probes = new List<ulong> { 0, 7, GuestFastPath.TlsSlotCount - 1, GuestFastPath.TlsSlotCount, uint.MaxValue };
            foreach (var key in keys)
            {
                probes.Add((ulong)key);
                probes.Add(0xFFFF_FFFF_0000_0000UL | (uint)key);
            }

            foreach (var probe in probes)
            {
                var expected = Dispatch(manager, memory, nid, probe);
                var actual = getspecific.Call(probe, 0, 0, 0, 0);
                if ((uint)probe >= GuestFastPath.TlsSlotCount)
                {
                    Assert.Equal(Sentinel, actual);
                    continue;
                }

                Assert.Equal(expected, actual);
            }

            Assert.Equal(0UL, Dispatch(manager, memory, KeyDeleteNid, (ulong)keys[0]));
            Assert.Equal(Dispatch(manager, memory, nid, (ulong)keys[0]), getspecific.Call((ulong)keys[0], 0, 0, 0, 0));
            Assert.Equal(0UL, getspecific.Call((ulong)keys[0], 0, 0, 0, 0));
            keys.RemoveAt(0);
            Assert.True(*(long*)(block + GuestFastPath.BlockGetspecificHitsOffset) > 0);
        }
        finally
        {
            foreach (var key in keys)
            {
                Dispatch(manager, memory, KeyDeleteNid, (ulong)key);
            }

            if (tlsIndex != uint.MaxValue)
            {
                TlsSetValue(tlsIndex, 0);
                TlsFree(tlsIndex);
            }

            NativeMemory.Free(block);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheStringScanStubFindsWhatTheExportFinds(bool wide)
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
        {
            return;
        }

        var nid = wide ? DirectExecutionBackend.WcschrStubNid : DirectExecutionBackend.StrchrStubNid;
        using var harness = new GuestStubTests.GuestStubHarness(fallback => DirectExecutionBackend.TryEmitGuestQueryStub(nid, fallback)!);
        var manager = CreateManager();
        var unit = wide ? 2 : 1;
        var managedRegion = (byte*)NativeMemory.AlignedAlloc(ScanRegionBytes, 0x1000);
        var stubRegion = (byte*)NativeMemory.AlignedAlloc(ScanRegionBytes, 0x1000);
        var random = new System.Random(wide ? 0x3C4 : 0x3C1);
        var found = 0;
        try
        {
            for (var iteration = 0; iteration < 2000; iteration++)
            {
                var alphabet = random.Next(2, wide ? 0x10000 : 0x100);
                var units = ScanRegionBytes / unit;
                for (var index = 0; index < units; index++)
                {
                    var value = (uint)random.Next(1, alphabet);
                    if (random.Next(40) == 0)
                    {
                        value = 0;
                    }

                    WriteUnit(managedRegion, index, value, wide);
                }

                WriteUnit(managedRegion, units - 1, 0, wide);
                Buffer.MemoryCopy(managedRegion, stubRegion, ScanRegionBytes, ScanRegionBytes);
                var start = random.Next(0, units - 1) * unit;
                var needle = random.Next(4) switch
                {
                    0 => 0u,
                    1 => ReadUnit(managedRegion, Math.Min(start / unit + random.Next(0, 8), units - 1), wide),
                    _ => (uint)random.Next(1, alphabet),
                };
                var rsi = ((ulong)random.NextInt64() << 16) | needle;
                var expected = Dispatch(manager, new GuestStubTests.RegionMemory(managedRegion, ScanRegionBytes), nid, (ulong)(managedRegion + start), rsi);
                var actual = harness.Call((ulong)(stubRegion + start), rsi, 0, 0, 0);
                Assert.NotEqual(Sentinel, actual);
                if (expected == 0)
                {
                    Assert.Equal(0UL, actual);
                    continue;
                }

                found++;
                Assert.Equal(expected - (ulong)managedRegion, actual - (ulong)stubRegion);
            }

            Assert.True(found > 500, $"the scan found a needle only {found} times");
            Assert.Equal(Sentinel, harness.Call(0, 'a', 0, 0, 0));
            Assert.Equal(Sentinel, harness.Call(0x1000, 'a', 0, 0, 0));
            Assert.Equal(Sentinel, harness.Call(0x8000_0000_0000UL, 'a', 0, 0, 0));
        }
        finally
        {
            NativeMemory.AlignedFree(managedRegion);
            NativeMemory.AlignedFree(stubRegion);
        }
    }

    [Fact]
    public void TheCtypeStubReturnsTheExportTable()
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
        {
            return;
        }

        using var harness = new GuestStubTests.GuestStubHarness(fallback => DirectExecutionBackend.TryEmitGuestQueryStub(DirectExecutionBackend.GetpctypeStubNid, fallback)!);
        var manager = CreateManager();
        var expected = Dispatch(manager, new GuestMutexStubTests.DirectMemory(), DirectExecutionBackend.GetpctypeStubNid, 0);
        Assert.Equal(unchecked((ulong)LibcStdioExports.CtypeTableAddress), expected);
        Assert.Equal(expected, harness.Call(0, 0, 0, 0, 0));
    }

    [Fact]
    public void TheGettimeofdayStubReadsTheClockTheExportReads()
    {
        if (!NativeWindows)
        {
            return;
        }

        var stub = DirectExecutionBackend.TryEmitGuestQueryStub(DirectExecutionBackend.GettimeofdayStubNid, 0x1000);
        Assert.NotNull(stub);
        using var harness = new GuestStubTests.GuestStubHarness(fallback => DirectExecutionBackend.TryEmitGuestQueryStub(DirectExecutionBackend.GettimeofdayStubNid, fallback)!);
        var manager = CreateManager();
        var memory = new GuestMutexStubTests.DirectMemory();
        var managedTime = memory.Allocate(16);
        var stubTime = memory.Allocate(16);
        for (var iteration = 0; iteration < 20; iteration++)
        {
            Assert.Equal(0UL, Dispatch(manager, memory, DirectExecutionBackend.GettimeofdayStubNid, managedTime));
            Assert.Equal(0UL, harness.Call(stubTime, 0, 0, 0, 0));
            var managedMicroseconds = *(long*)managedTime * 1_000_000 + *(long*)(managedTime + 8);
            var stubMicroseconds = *(long*)stubTime * 1_000_000 + *(long*)(stubTime + 8);
            Assert.InRange(*(long*)(stubTime + 8), 0, 999_999);
            Assert.InRange(stubMicroseconds - managedMicroseconds, -1_000_000, 1_000_000);
        }

        var managedZone = memory.Allocate(8);
        var stubZone = memory.Allocate(8);
        *(ulong*)managedZone = ulong.MaxValue;
        *(ulong*)stubZone = ulong.MaxValue;
        Assert.Equal(0UL, Dispatch(manager, memory, DirectExecutionBackend.GettimeofdayStubNid, managedTime, managedZone));
        Assert.Equal(0UL, harness.Call(stubTime, stubZone, 0, 0, 0));
        Assert.Equal(*(ulong*)managedZone, *(ulong*)stubZone);
        Assert.Equal(0UL, *(ulong*)stubZone);
        Assert.Equal(Sentinel, harness.Call(stubTime, 0x1000, 0, 0, 0));
        Assert.Equal(Sentinel, harness.Call(0, 0, 0, 0, 0));
        Assert.Equal(Sentinel, harness.Call(0x8000_0000_0000UL, 0, 0, 0, 0));
    }

    [Fact]
    public void ThePosixMutexCallsShareTheSceStubs()
    {
        Assert.True(DirectExecutionBackend.IsMutexStubImport(DirectExecutionBackend.PosixMutexLockStubNid));
        Assert.True(DirectExecutionBackend.IsMutexStubImport(DirectExecutionBackend.PosixMutexUnlockStubNid));
        Assert.Equal(
            DirectExecutionBackend.EmitGuestMutexStub(DirectExecutionBackend.MutexLockStubNid, 3, 0x1000),
            DirectExecutionBackend.EmitGuestMutexStub(DirectExecutionBackend.PosixMutexLockStubNid, 3, 0x1000));
        Assert.Equal(
            DirectExecutionBackend.EmitGuestMutexStub(DirectExecutionBackend.MutexUnlockStubNid, 3, 0x1000),
            DirectExecutionBackend.EmitGuestMutexStub(DirectExecutionBackend.PosixMutexUnlockStubNid, 3, 0x1000));
        Assert.True(DirectExecutionBackend.IsThreadStubImport(DirectExecutionBackend.PosixPthreadSelfStubNid));
        Assert.True(DirectExecutionBackend.IsQueryStubImport(DirectExecutionBackend.WcschrStubNid));
    }

    [Theory]
    [InlineData(DirectExecutionBackend.ClockGettimeStubNid, 0)]
    [InlineData(DirectExecutionBackend.ClockGettimeStubNid, 4)]
    [InlineData(DirectExecutionBackend.KernelClockGettimeStubNid, 0)]
    [InlineData(DirectExecutionBackend.KernelClockGettimeStubNid, 4)]
    public void TheClockStubsReadTheClockTheExportReads(string nid, int clockId)
    {
        if (!NativeWindows)
        {
            return;
        }

        using var harness = new GuestStubTests.GuestStubHarness(fallback => DirectExecutionBackend.TryEmitGuestQueryStub(nid, fallback)!);
        var manager = CreateManager();
        var memory = new GuestMutexStubTests.DirectMemory();
        var managedTime = memory.Allocate(16);
        var stubTime = memory.Allocate(16);
        for (var iteration = 0; iteration < 20; iteration++)
        {
            Assert.Equal(0UL, Dispatch(manager, memory, nid, (ulong)clockId, managedTime));
            Assert.Equal(0UL, harness.Call((ulong)clockId, stubTime, 0, 0, 0));
            var managedNanoseconds = *(long*)managedTime * 1_000_000_000 + *(long*)(managedTime + 8);
            var stubNanoseconds = *(long*)stubTime * 1_000_000_000 + *(long*)(stubTime + 8);
            Assert.InRange(*(long*)(stubTime + 8), 0, 999_999_999);
            Assert.InRange(stubNanoseconds - managedNanoseconds, clockId == 0 ? -1_000_000_000 : 0, 1_000_000_000);
        }

        Assert.Equal(Sentinel, harness.Call(15, stubTime, 0, 0, 0));
        Assert.Equal(Sentinel, harness.Call((ulong)clockId, 0, 0, 0, 0));
        Assert.Equal(Sentinel, harness.Call((ulong)clockId, 0x8000_0000_0000UL, 0, 0, 0));
    }

    [Fact]
    public void TheMonotonicClockStubTakesTheExportWhileTheHoldChanges()
    {
        if (!NativeWindows)
        {
            return;
        }

        using var harness = new GuestStubTests.GuestStubHarness(fallback =>
            DirectExecutionBackend.TryEmitGuestQueryStub(DirectExecutionBackend.ClockGettimeStubNid, fallback)!);
        var memory = new GuestMutexStubTests.DirectMemory();
        var time = memory.Allocate(16);
        var sequence = (long*)(GuestClockHold.NativeState + GuestClockHold.NativeSequenceOffset);
        var paused = (long*)(GuestClockHold.NativeState + GuestClockHold.NativePausedOffset);
        var savedSequence = *sequence;
        var savedPaused = *paused;
        try
        {
            *sequence = savedSequence | 1;
            Assert.Equal(Sentinel, harness.Call(4, time, 0, 0, 0));
            *sequence = savedSequence & ~1L;
            *paused = 1;
            Assert.Equal(Sentinel, harness.Call(4, time, 0, 0, 0));
        }
        finally
        {
            *paused = savedPaused;
            *sequence = savedSequence;
        }

        Assert.Equal(0UL, harness.Call(4, time, 0, 0, 0));
    }

    [Fact]
    public void TheProcessTimeCounterStubFollowsTheExportAndItsHolds()
    {
        const string nid = DirectExecutionBackend.ProcessTimeCounterStubNid;
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64 || !KernelRuntimeCompatExports.HostTscIsRdtsc)
        {
            return;
        }

        using var harness = new GuestStubTests.GuestStubHarness(fallback => DirectExecutionBackend.TryEmitGuestQueryStub(nid, fallback)!);
        var manager = CreateManager();
        var memory = new GuestMutexStubTests.DirectMemory();
        void CountsUp()
        {
            var last = KernelRuntimeCompatExports.ReadProcessTimeCounter();
            for (var iteration = 0; iteration < 200; iteration++)
            {
                var stub = harness.Call(0, 0, 0, 0, 0);
                var managed = Dispatch(manager, memory, nid, 0);
                Assert.True(stub > last, $"{stub} after {last}");
                Assert.True(managed > stub, $"{managed} after {stub}");
                last = managed;
            }
        }

        CountsUp();
        GuestClockHold.Pause();
        try
        {
            Assert.Equal(Sentinel, harness.Call(0, 0, 0, 0, 0));
            Thread.Sleep(20);
        }
        finally
        {
            GuestClockHold.Resume();
        }

        CountsUp();
    }

    [Theory]
    [InlineData(DirectExecutionBackend.SchedYieldStubNid)]
    [InlineData(DirectExecutionBackend.PosixPthreadYieldStubNid)]
    [InlineData(DirectExecutionBackend.PthreadYieldStubNid)]
    public void TheYieldStubsReturnZero(string nid)
    {
        if (!NativeWindows)
        {
            return;
        }

        using var harness = new GuestStubTests.GuestStubHarness(fallback => DirectExecutionBackend.TryEmitGuestQueryStub(nid, fallback)!);
        for (var iteration = 0; iteration < 20; iteration++)
        {
            Assert.Equal(0UL, harness.Call(0, 0, 0, 0, 0));
        }
    }

    [Theory]
    [InlineData(DirectExecutionBackend.PosixPthreadOnceStubNid)]
    [InlineData(DirectExecutionBackend.PthreadOnceStubNid)]
    public void TheOnceStubAnswersOnlyACompletedOnce(string nid)
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
        {
            return;
        }

        using var harness = new GuestStubTests.GuestStubHarness(fallback => DirectExecutionBackend.TryEmitGuestQueryStub(nid, fallback)!);
        var manager = CreateManager();
        var memory = new GuestMutexStubTests.DirectMemory();
        var once = memory.Allocate(16);
        const ulong routine = 0x1000;
        *(int*)once = DirectExecutionBackend.PthreadOnceDoneState;
        Assert.Equal(0UL, Dispatch(manager, memory, nid, once, routine));
        Assert.Equal(0UL, harness.Call(once, routine, 0, 0, 0));
        Assert.Equal(Sentinel, harness.Call(once, 0, 0, 0, 0));
        Assert.Equal(Sentinel, harness.Call(0, routine, 0, 0, 0));
        foreach (var state in new[] { 0, 1 })
        {
            *(int*)once = state;
            Assert.Equal(Sentinel, harness.Call(once, routine, 0, 0, 0));
        }
    }

    private static void WriteUnit(byte* region, int index, uint value, bool wide)
    {
        if (wide)
        {
            ((ushort*)region)[index] = (ushort)value;
        }
        else
        {
            region[index] = (byte)value;
        }
    }

    private static uint ReadUnit(byte* region, int index, bool wide) => wide ? ((ushort*)region)[index] : region[index];
}
