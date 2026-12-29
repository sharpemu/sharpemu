// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Core.Loader;
using SharpEmu.Core.Memory;
using SharpEmu.HLE;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.HLE.Host;
using Xunit;
using static SharpEmu.Libs.Tests.Memory.HostViews.HostViewTestSupport;

namespace SharpEmu.Libs.Tests.Memory.GuestMemory;

[Collection(GuestMemoryStateCollection.Name)]
public sealed unsafe class PhysicalVirtualMemoryBackedTests
{
    [Fact]
    public void LowFixedRangesExcludeHostAllocationsAndAcceptDirectMappingsAfterClear()
    {
        if (!OperatingSystem.IsWindows()) return;
        const ulong size = 2UL << 20;
        var host = HostViewMemory.Create();
        using var memory = new PhysicalVirtualMemory(viewHost: host, backingBytes: size);
        var address = memory.EnumerateFreeHostRanges(0x2_0000_0000, 0x7_0000_0000, 32UL << 20, size).First();
        memory.HoldLowFixedAddresses();
        memory.HoldLowFixedAddresses();
        for (var pass = 0; pass < 2; pass++)
        {
            Assert.Equal(0UL, host.ReserveHole(address, host.Granularity));
            Assert.True(memory.TryHoldRange(address, size));
            Assert.True(memory.TryMapBacked(address, size, 0, GuestPageProtection.Read | GuestPageProtection.Write, out _));
            *(ulong*)address = Marker;
            Assert.True(memory.TryResolveBackingAlias(address, size, out var alias));
            Assert.Equal(Marker, *(ulong*)alias);
            memory.Clear();
        }
    }

    [Fact]
    public void PhysicalBackingCommitsOnlyOffsetsMappedOrCleared()
    {
        if (!OperatingSystem.IsWindows()) return;
        var host = HostViewMemory.Create();
        using var memory = new PhysicalVirtualMemory(viewHost: host, backingBytes: BackingSize);
        var address = Hold(memory, host);
        Assert.True(memory.TryMapBacked(address, Segment, 0, GuestPageProtection.Read | GuestPageProtection.Write, out _));
        Assert.True(memory.TryResolveBackingAlias(address, Segment, out var alias));
        Assert.True(PlatformMemory.Query(alias + 8 * Segment, out var untouched));
        Assert.Equal(HostRegionState.Reserved, untouched.State);
        Assert.True(memory.TryClearBacking(8 * Segment, Segment));
        Assert.True(PlatformMemory.Query(alias + 8 * Segment, out var cleared));
        Assert.Equal(HostRegionState.Committed, cleared.State);
        Assert.True(memory.TryMapBacked(address + Segment, Segment, 0, GuestPageProtection.Read, out _));
        *(ulong*)address = Marker;
        Assert.Equal(Marker, *(ulong*)(address + Segment));
        Assert.True(PlatformMemory.Query(alias + 9 * Segment, out untouched));
        Assert.Equal(HostRegionState.Reserved, untouched.State);
    }

    [Fact]
    public void ReadersGoOnWhileTheHostMapsAView()
    {
        if (!OperatingSystem.IsWindows()) return;
        var host = new FailingHostViews(HostViewMemory.Create());
        using var memory = new PhysicalVirtualMemory(viewHost: host, backingBytes: BackingSize);
        var address = Hold(memory, host);
        Assert.True(memory.TryMapBacked(address, Segment, 0, GuestPageProtection.Read | GuestPageProtection.Write, out _));
        var read = false;
        host.AfterMapView = () => read = Task.Run(() => memory.AllowsMappedAccess(address, GuestPageProtection.Read)).Wait(TimeSpan.FromSeconds(5));
        Assert.True(memory.TryMapBacked(address + Segment, Segment, Segment, GuestPageProtection.Read, out _));
        Assert.True(read);
    }

    // While the host takes a whole view away, readers of another one go on, a reader of the range finds it gone, and a new view there waits. The rest of a
    // cut view is mapped again, and its readers wait for that.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReadersGoOnWhileTheHostUnmapsAWholeView(bool cut)
    {
        if (!OperatingSystem.IsWindows()) return;
        const GuestPageProtection access = GuestPageProtection.Read | GuestPageProtection.Write;
        var host = new FailingHostViews(HostViewMemory.Create());
        using var memory = new PhysicalVirtualMemory(viewHost: host, backingBytes: BackingSize);
        var address = Hold(memory, host);
        Assert.True(memory.TryMapBacked(address, cut ? 2 * Segment : Segment, 0, access, out _));
        if (!cut) Assert.True(memory.TryMapBacked(address + Segment, Segment, Segment, access, out _));
        var (other, gone, remapped) = (false, false, false);
        var readers = new Thread(() => (other, gone) = (memory.AllowsMappedAccess(address + Segment, GuestPageProtection.Read), !memory.IsBackedView(address))) { IsBackground = true };
        var next = new Thread(() => remapped = memory.TryMapBacked(address, Segment, 2 * Segment, access, out _)) { IsBackground = true };
        var (read, mapped) = (false, true);
        host.AfterUnmapView = (_, _) =>
        {
            host.AfterUnmapView = null;
            readers.Start();
            read = readers.Join(cut ? 200 : 5000);
            next.Start();
            mapped = next.Join(200);
        };
        Assert.True(memory.TryUnmapBacked(address, Segment));
        Assert.Equal((!cut, false), (read, mapped));
        Assert.True(readers.Join(5000) && next.Join(5000) && remapped);
        Assert.True(other && (cut || gone));

        host.FailNext(FailingHostViews.Op.UnmapView);
        Assert.False(memory.TryUnmapBacked(address, Segment));
        Assert.True(memory.AllowsMappedAccess(address, GuestPageProtection.Write) && memory.IsBackedView(address));
        Assert.True(memory.TryUnmapBacked(address, Segment));
        Assert.False(memory.IsBackedView(address));
    }

    [Fact]
    public void DefaultHostForwardsAllocationQueriesAndReusesReleasedLowerGap()
    {
        if (!OperatingSystem.IsWindows()) return;
        var host = HostViewMemory.Create();
        using var memory = new PhysicalVirtualMemory(viewHost: host, backingBytes: BackingSize);
        var runtimeHost = (IHostMemory)typeof(PhysicalVirtualMemory)
            .GetField("_hostMemory", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(memory)!;
        var size = host.Granularity;
        var start = ProbeGuestAddress(host, 4 * size);
        Assert.Equal(start, PlatformMemory.Reserve(start, size, HostPageProtection.NoAccess));
        var foreignHeld = true;
        try
        {
            Assert.True(runtimeHost.TryQueryAllocation(start + 4096, out var allocation));
            Assert.Equal(new HostAddressRange(start, size), allocation);
            Assert.True(memory.TryHoldRangeAtOrAbove(start, size, size, out var selected));
            Assert.Equal(start + size, selected);
            Assert.True(PlatformMemory.Free(start));
            foreignHeld = false;
            Assert.False(runtimeHost.TryQueryAllocation(start, out _));
            Assert.True(memory.TryHoldRangeAtOrAbove(start, size, size, out selected));
            Assert.Equal(start, selected);
        }
        finally
        {
            if (foreignHeld) Assert.True(PlatformMemory.Free(start));
        }
    }

    private sealed class QueryCountingHostMemory(IHostMemory inner) : IHostMemory
    {
        public int QueryCount { get; set; }
        public int AllocationQueryCount { get; set; }
        public int AllocationQueryMode { get; init; }
        public bool TryQueryAllocation(ulong address, out HostAddressRange range)
        {
            AllocationQueryCount++;
            range = default;
            if (AllocationQueryMode == 2)
            {
                range = new HostAddressRange(address, ulong.MaxValue);
                return true;
            }
            return AllocationQueryMode == 1 && inner.TryQueryAllocation(address, out range);
        }
        public bool RejectExecutableProtection { get; init; }
        public ulong Allocate(ulong address, ulong size, HostPageProtection protection) => inner.Allocate(address, size, protection);
        public ulong Reserve(ulong address, ulong size, HostPageProtection protection) => inner.Reserve(address, size, protection);
        public bool Commit(ulong address, ulong size, HostPageProtection protection) => inner.Commit(address, size, protection);
        public bool Free(ulong address) => inner.Free(address);
        public bool Protect(ulong address, ulong size, HostPageProtection protection, out uint previous)
        {
            previous = 0;
            if (RejectExecutableProtection && protection == HostPageProtection.ReadWriteExecute)
                return false;
            return inner.Protect(address, size, protection, out previous);
        }
        public bool ProtectRaw(ulong address, ulong size, uint protection, out uint previous) => inner.ProtectRaw(address, size, protection, out previous);
        public void FlushInstructionCache(ulong address, ulong size) => inner.FlushInstructionCache(address, size);
        public bool Query(ulong address, out HostRegionInfo info)
        {
            QueryCount++;
            return inner.Query(address, out info);
        }
    }

    [Fact]
    public void SearchSkipsAFreeGapThatCannotFitTheAllocation()
    {
        if (!OperatingSystem.IsWindows()) return;
        var host = HostViewMemory.Create();
        var memoryHost = new QueryCountingHostMemory(PlatformMemory);
        using var memory = new PhysicalVirtualMemory(memoryHost, host, BackingSize);
        const ulong gapSize = 0x100000;
        var start = 0UL;
        for (var candidate = 0x3_0000_0000UL; candidate < 0x4_0000_0000UL; candidate += 0x1000000)
        {
            if (host.ReserveHole(candidate, 4 * gapSize) != candidate) continue;
            Assert.True(host.FreeHole(candidate, 4 * gapSize));
            start = candidate;
            break;
        }
        Assert.NotEqual(0UL, start);
        Assert.Equal(start + gapSize, host.ReserveHole(start + gapSize, gapSize));
        try
        {
            memoryHost.QueryCount = 0;
            Assert.True(memory.TryHoldRangeAtOrAbove(start, 2 * gapSize, host.Granularity, out var address));
            Assert.Equal(start + 2 * gapSize, address);
            Assert.InRange(memoryHost.QueryCount, 1, 3);
        }
        finally
        {
            Assert.True(host.FreeHole(start + gapSize, gapSize));
        }
    }

    [Fact]
    public void SearchSkipsKnownMappingsWithoutHostQueries()
    {
        if (!Supported) return;
        var host = HostViewMemory.Create();
        var memoryHost = new QueryCountingHostMemory(PlatformMemory);
        using var memory = new PhysicalVirtualMemory(memoryHost, host, BackingSize);
        Assert.True(memory.TryHoldRangeAtOrAbove(0x3_0000_0000, 2 * Segment, Segment, out var address));
        Assert.True(memory.TryMapBacked(address, Segment, 0, GuestPageProtection.Read, out _));
        memoryHost.QueryCount = 0;
        Assert.True(memory.TryHoldRangeAtOrAbove(address, Segment, Segment, out var selected));
        Assert.Equal(address + Segment, selected);
        Assert.Equal(0, memoryHost.QueryCount);
    }

    private static ulong Hold(PhysicalVirtualMemory memory, IHostViewMemory host)
    {
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var address = ProbeGuestAddress(host, HoleSize(host));
            if (memory.TryHoldRange(address, HoleSize(host)))
            {
                return address;
            }
        }

        Assert.Fail("could not hold a test range");
        return 0;
    }

    // A probed address can be taken before Map runs; retry like the hole helpers do.
    private static ulong MapPrivate(PhysicalVirtualMemory memory, IHostViewMemory host, ulong size, ProgramHeaderFlags flags)
    {
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var address = ProbeGuestAddress(host, size);
            try
            {
                memory.Map(address, size, 0, ReadOnlySpan<byte>.Empty, flags);
                return address;
            }
            catch (InvalidOperationException)
            {
            }
        }

        Assert.Fail("could not map a private test range");
        return 0;
    }

    [Fact]
    public void RegisterPacketCopiesValuesAcrossBackingViews()
    {
        if (!Supported) return;
        var host = HostViewMemory.Create();
        using var memory = new PhysicalVirtualMemory(viewHost: host, backingBytes: BackingSize);
        var sourceViewAddress = Hold(memory, host);
        var destinationViewAddress = Hold(memory, host);
        Assert.True(memory.TryMapBacked(sourceViewAddress, Segment, 0, GuestPageProtection.Read, out _));
        Assert.True(memory.TryMapBacked(sourceViewAddress + Segment, Segment, 2 * Segment, GuestPageProtection.Read, out _));
        Assert.True(memory.TryMapBacked(destinationViewAddress, Segment, 4 * Segment, GuestPageProtection.Read, out _));
        Assert.True(memory.TryMapBacked(destinationViewAddress + Segment, Segment, 6 * Segment, GuestPageProtection.Read, out _));
        var context = new CpuContext(memory, Generation.Gen5);
        var commandBufferAddress = destinationViewAddress + 0x100;
        var packetAddress = destinationViewAddress + Segment - 24;
        var sourceAddress = sourceViewAddress + Segment - 8;
        byte[] values = Enumerable.Range(1, 16).Select(value => (byte)value).ToArray();
        Assert.True(memory.TryWrite(sourceAddress, values));
        Assert.True(context.TryWriteUInt64(commandBufferAddress + 0x10, packetAddress));
        Assert.True(context.TryWriteUInt64(commandBufferAddress + 0x18, destinationViewAddress + 2 * Segment));
        context[CpuRegister.Rdi] = commandBufferAddress;
        context[CpuRegister.Rsi] = 0x40;
        context[CpuRegister.Rdx] = sourceAddress;
        context[CpuRegister.Rcx] = 4;

        Assert.Equal(0, SharpEmu.Libs.Agc.AgcExports.CbSetShRegisterRangeDirect(context));

        Assert.Equal(packetAddress + 8, context[CpuRegister.Rax]);
        var copiedValues = new byte[16];
        Assert.True(memory.TryRead(packetAddress + 16, copiedValues));
        Assert.Equal(values, copiedValues);
        Assert.True(context.TryReadUInt64(commandBufferAddress + 0x10, out var commandCursor));
        Assert.Equal(packetAddress + 32, commandCursor);
    }

    [Fact]
    public void ViewsShareBackingAndKeepContentsAfterRemapping()
    {
        if (!Supported) return;
        var host = HostViewMemory.Create();
        using var memory = new PhysicalVirtualMemory(viewHost: host, backingBytes: BackingSize);
        var first = Hold(memory, host);
        var second = Hold(memory, host);
        Assert.True(memory.TryMapBacked(first, Segment, 0, GuestPageProtection.Read, out _), "map first");
        Assert.True(memory.TryMapBacked(second, Segment, 0, GuestPageProtection.Read, out _), "map second");
        *(ulong*)first = Marker;
        Assert.Equal(Marker, *(ulong*)second);
        Assert.True(memory.TryProtect(first, Segment, GuestPageProtection.None), "protect");
        Assert.True(memory.TryWrite(first, BitConverter.GetBytes(~Marker)), "alias write");
        Assert.True(memory.TryCompare(second, BitConverter.GetBytes(~Marker)), "compare second");
        Assert.True(memory.TryCompare(first, BitConverter.GetBytes(~Marker)), "compare first");
        Assert.True(memory.TryCopy(first + 16, second, 8), "alias copy");
        Assert.Equal(~Marker, *(ulong*)(second + 16));
        Assert.True(memory.TryUnmapBacked(first, Segment));
        Assert.False(memory.IsBackedView(first));
        Assert.True(memory.TryMapBacked(first, Segment, 0, GuestPageProtection.Read, out _));
        Assert.Equal(~Marker, *(ulong*)first);
        Assert.True(memory.IsBackedView(first));
        Assert.Contains(memory.SnapshotRegions(), r => r.VirtualAddress == first);
    }

    [Fact]
    public void ProtectFindsItsRegionsAmongManyLowerRegions()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var memory = new PhysicalVirtualMemory(hostMemory: PlatformMemory);
        const ulong size = 0x10000;
        var regions = new List<ulong>();
        for (var index = 0; index < 32; index++)
        {
            Assert.True(memory.TryAllocateAtOrAbove(0x2_0000_0000 + (ulong)index * size * 2, size, executable: false, size, out var address));
            regions.Add(address);
        }

        var target = regions[20];
        Assert.True(memory.TryProtect(target + 0x1000, 0x1000, GuestPageProtection.Read));
        Assert.Equal(HostPageProtection.ReadOnly, ProtectionOf(target + 0x1000));
        Assert.Equal(HostPageProtection.ReadWrite, ProtectionOf(target));
        Assert.Equal(HostPageProtection.ReadWrite, ProtectionOf(target + 0x2000));
        Assert.Equal(HostPageProtection.ReadWrite, ProtectionOf(regions[19] + size - 0x1000));

        var last = regions[^1];
        var start = regions[^2] + size - 0x1000;
        Assert.True(memory.TryProtect(start, last + 0x2000 - start, GuestPageProtection.Read));
        Assert.Equal(HostPageProtection.ReadOnly, ProtectionOf(start));
        Assert.Equal(HostPageProtection.ReadOnly, ProtectionOf(last));
        Assert.Equal(HostPageProtection.ReadOnly, ProtectionOf(last + 0x1000));
        Assert.Equal(HostPageProtection.ReadWrite, ProtectionOf(last + 0x2000));
        Assert.Equal(HostPageProtection.ReadWrite, ProtectionOf(regions[^2]));

        static HostPageProtection ProtectionOf(ulong address)
        {
            Assert.True(PlatformMemory.Query(address, out var info));
            return info.Protection;
        }
    }

    [Fact]
    public void ClearKeepsTheSameMemoryObjectUsable()
    {
        if (!Supported) return;
        var host = new FailingHostViews(HostViewMemory.Create());
        using var memory = new PhysicalVirtualMemory(viewHost: host, backingBytes: BackingSize);
        var address = Hold(memory, host);
        Assert.True(memory.TryMapBacked(address, Segment, 0, GuestPageProtection.Read, out _));
        *(ulong*)address = Marker;
        memory.Clear();
        Assert.False(memory.IsBackedView(address));
        Assert.True(memory.TryMapBacked(address, Segment, 0, GuestPageProtection.Read, out _));
        Assert.Equal(Marker, *(ulong*)address);
        Assert.Equal(1, host.Log.Count(op => op == FailingHostViews.Op.CreateBacking));
        memory.Dispose();
        Assert.False(memory.TryHoldRange(address, HoleSize(host)));
        Assert.False(memory.TryMapBacked(address, Segment, 0, GuestPageProtection.Read, out _));
    }

    [Fact]
    public void CopyBetweenAliasesKeepsMoveSemanticsOnTheSharedBacking()
    {
        if (!Supported) return;
        var host = HostViewMemory.Create();
        using var memory = new PhysicalVirtualMemory(viewHost: host, backingBytes: BackingSize);
        var first = Hold(memory, host);
        var second = Hold(memory, host);
        Assert.True(memory.TryMapBacked(first, Segment, 0, GuestPageProtection.Read, out _));
        Assert.True(memory.TryMapBacked(second, Segment, 0, GuestPageProtection.Read, out _));
        for (var i = 0; i < 0x100; i++)
        {
            ((byte*)first)[i] = (byte)i;
        }

        Assert.True(memory.TryCopy(second + 0x10, first, 0x100));
        for (var i = 0; i < 0x100; i++)
        {
            Assert.Equal((byte)i, ((byte*)second)[0x10 + i]);
        }

        Assert.True(memory.TryCopy(first, second + 0x20, 0x100));
        for (var i = 0; i < 0x100; i++)
        {
            Assert.Equal(i < 0xF0 ? (byte)(i + 0x10) : (byte)0, ((byte*)first)[i]);
        }

        var privateRange = memory.AllocateAt(0, 0x4000, false);
        Assert.NotEqual(0UL, privateRange);
        Assert.True(memory.TryCopy(privateRange, first, 0x100));
        Assert.True(memory.TryCopy(second + 0x200, privateRange, 0x100));
        Assert.Equal(((byte*)first)[7], ((byte*)second)[0x207]);
    }

    // Stands in for the GPU thread: each CPU-write notification is answered by an upload that copies
    // the pages and leaves them clean before the managed write lands, a race a real upload can win.
    private sealed class RacingUploadStore(PhysicalVirtualMemory memory, ulong address, int size) : IGuestBufferStore
    {
        public byte[] Uploaded { get; } = new byte[size];

        public bool CpuDirty { get; private set; }

        public bool MarkCpuWrite(ulong writeAddress, ulong writeSize)
        {
            Assert.True(memory.TryReadBacking(address, Uploaded));
            CpuDirty = false;
            return true;
        }

        public void MarkCpuWriteLanded(ulong writeAddress, ulong writeSize) => CpuDirty = true;

        public bool DownloadToCpu(ulong downloadAddress, ulong downloadSize) => true;
    }

    private sealed class ProtectedWrites : IGuestBufferStore
    {
        public readonly List<(ulong, ulong)> Changes = [];
        public bool MayHoldGpuData(ulong address, ulong size) => false;
        public bool MarkCpuWrite(ulong address, ulong size) => throw new InvalidOperationException();
        public bool DownloadToCpu(ulong address, ulong size) => throw new InvalidOperationException();
        public void MarkCpuWriteLanded(ulong address, ulong size) => Changes.Add((address, size));
    }

    [NativePageProtectionFact]
    public void AProtectedCopyLeavesUnchangedPagesCleanAndWatched()
    {
        if (!Supported) return;
        const GuestPageProtection access = GuestPageProtection.Read | GuestPageProtection.Write;
        const ulong page = TrackerLayout.PageBytes;
        var host = HostViewMemory.Create();
        using var memory = new PhysicalVirtualMemory(viewHost: host, backingBytes: BackingSize);
        var source = Hold(memory, host);
        var target = Hold(memory, host);
        Assert.True(memory.TryMapBacked(source, Segment, 0, access, out _));
        Assert.True(memory.TryMapBacked(target, Segment, 2 * Segment, access, out _));
        *(ulong*)(source + page) = Marker;
        using var gpu = new GuestGpuMemory(memory);
        gpu.Register(source, Segment, access);
        gpu.Register(target, Segment, access);
        var writes = new ProtectedWrites();
        gpu.AttachStores(writes, null);
        _ = ReadOnlyPageMap.Address;
        gpu.Pages.AddWatch(target, 2 * page, false);
        try
        {
            Assert.True(gpu.TryWriteProtected(target, source, 2 * page, fill: false));
            Assert.Equal(Marker, *(ulong*)(target + page));
            Assert.True(gpu.TryWriteProtected(target, 0, page, fill: true));
            Assert.Equal((target + page, page), Assert.Single(writes.Changes));
            Assert.True(ReadOnlyPageMap.IsSet(target + page));
            Assert.False(gpu.TryWriteProtected(target, target + 1, page, fill: false));
        }
        finally
        {
            gpu.Pages.RemoveWatch(target, 2 * page, false);
        }
        Assert.False(ReadOnlyPageMap.IsSet(target + page));
    }

    [NativePageProtectionFact]
    public void ManagedWritesMarkTheGpuStoresAgainOnceTheBytesLand()
    {
        if (!Supported) return;
        const GuestPageProtection readWrite = GuestPageProtection.Read | GuestPageProtection.Write;
        var host = HostViewMemory.Create();
        using var memory = new PhysicalVirtualMemory(viewHost: host, backingBytes: BackingSize);
        var source = Hold(memory, host);
        var destination = Hold(memory, host);
        Assert.True(memory.TryMapBacked(source, Segment, 0, readWrite, out _));
        Assert.True(memory.TryMapBacked(destination, Segment, 2 * Segment, readWrite, out _));
        var copied = Enumerable.Range(1, 0x100).Select(value => (byte)value).ToArray();
        Assert.True(memory.TryWrite(source, copied));
        using var gpu = new GuestGpuMemory(memory);
        gpu.Register(destination, Segment, readWrite);
        var store = new RacingUploadStore(memory, destination, copied.Length);
        gpu.AttachStores(store, null);
        GuestGpuMemoryHook.Attach(gpu);
        try
        {
            // memcpy: the upload took the bytes from before the copy, so the store must hear of it again.
            Assert.True(memory.TryCopy(destination, source, (ulong)copied.Length));
            Assert.DoesNotContain(store.Uploaded, value => value != 0);
            Assert.True(store.CpuDirty, "copy");

            // memset and every other managed write.
            var written = Enumerable.Repeat((byte)0xA5, copied.Length).ToArray();
            Assert.True(memory.TryWrite(destination, written));
            Assert.Equal(copied, store.Uploaded);
            Assert.True(store.CpuDirty, "write");
        }
        finally
        {
            GuestGpuMemoryHook.Attach(null);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MixedCopyWithProtectedPrivateMemoryDoesNotUpgradeUnderTheReadLock(bool direct)
    {
        var saved = HostCallTrims.MixedCopyOverrideForTests;
        HostCallTrims.MixedCopyOverrideForTests = direct;
        try
        {
            MixedCopyWithProtectedPrivateMemory();
        }
        finally
        {
            HostCallTrims.MixedCopyOverrideForTests = saved;
        }
    }

    // Copies between backed and private memory leave the same bytes and results with the direct copy as through
    // staging: backed to private (whole and unaligned), private to backed, and a copy that runs past the backed mapping.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MixedCopiesLeaveTheSameBytesDirectlyAsThroughStaging(bool direct)
    {
        if (!Supported) return;
        var saved = HostCallTrims.MixedCopyOverrideForTests;
        HostCallTrims.MixedCopyOverrideForTests = direct;
        try
        {
            var host = HostViewMemory.Create();
            using var memory = new PhysicalVirtualMemory(viewHost: host, backingBytes: BackingSize);
            var view = Hold(memory, host);
            Assert.True(memory.TryMapBacked(view, Segment, 0, GuestPageProtection.Read | GuestPageProtection.Write, out _));
            var writable = MapPrivate(memory, host, 2 * Segment, ProgramHeaderFlags.Read | ProgramHeaderFlags.Write);
            var pattern = new byte[Segment];
            for (var i = 0; i < pattern.Length; i++) pattern[i] = (byte)(i * 7 + 1);
            Assert.True(memory.TryWrite(view, pattern));

            Assert.True(memory.TryCopy(writable, view, Segment));
            Assert.Equal(pattern, Read(memory, writable, (int)Segment));
            Assert.True(memory.TryCopy(writable + Segment + 3, view + 5, 0x1001));
            Assert.Equal(pattern.AsSpan(5, 0x1001).ToArray(), Read(memory, writable + Segment + 3, 0x1001));

            var inverted = new byte[0x2003];
            for (var i = 0; i < inverted.Length; i++) inverted[i] = (byte)~pattern[i];
            Assert.True(memory.TryWrite(writable + 0x100, inverted));
            Assert.True(memory.TryCopy(view + 0x11, writable + 0x100, (ulong)inverted.Length));
            Assert.Equal(inverted, Read(memory, view + 0x11, inverted.Length));

            // Past the backed mapping: fails, and the destination keeps its bytes.
            var sentinel = new byte[0x40];
            Array.Fill(sentinel, (byte)0x5A);
            Assert.True(memory.TryWrite(writable + 0x3000, sentinel));
            Assert.False(memory.TryCopy(writable + 0x3000, view + Segment - 0x10, 0x40));
            Assert.Equal(sentinel, Read(memory, writable + 0x3000, sentinel.Length));
        }
        finally
        {
            HostCallTrims.MixedCopyOverrideForTests = saved;
        }
    }

    private static byte[] Read(PhysicalVirtualMemory memory, ulong address, int length)
    {
        var bytes = new byte[length];
        Assert.True(memory.TryRead(address, bytes));
        return bytes;
    }

    private void MixedCopyWithProtectedPrivateMemory()
    {
        if (!Supported) return;
        var host = HostViewMemory.Create();
        var memoryHost = new QueryCountingHostMemory(PlatformMemory) { RejectExecutableProtection = true };
        using var memory = new PhysicalVirtualMemory(hostMemory: memoryHost, viewHost: host, backingBytes: BackingSize);
        var view = Hold(memory, host);
        Assert.True(memory.TryMapBacked(view, Segment, 0, GuestPageProtection.Read, out _));
        for (var i = 0; i < 0x40; i++)
        {
            ((byte*)view)[i] = (byte)(0x80 + i);
        }

        var readOnly = MapPrivate(memory, host, 2 * Segment, ProgramHeaderFlags.Read);
        var noAccess = readOnly + Segment;
        memory.Map(noAccess, Segment, 0, ReadOnlySpan<byte>.Empty, (ProgramHeaderFlags)0);

        Assert.True(memory.TryCopy(readOnly, view, 0x40));
        Assert.True(memory.TryRead(readOnly, new byte[0x40]));
        Assert.True(memory.TryCompare(readOnly, new ReadOnlySpan<byte>((void*)view, 0x40)));

        Assert.True(memory.TryWrite(noAccess, BitConverter.GetBytes(Marker)));
        Assert.True(memory.TryCopy(view + 0x100, noAccess, 8));
        Assert.Equal(Marker, *(ulong*)(view + 0x100));
    }

    [Fact]
    public void CopyAcrossOverlappingDiscontinuousBackingStagesTheBytes()
    {
        if (!Supported) return;
        var host = HostViewMemory.Create();
        using var memory = new PhysicalVirtualMemory(viewHost: host, backingBytes: BackingSize);
        var a = Hold(memory, host);
        var b = Hold(memory, host);
        Assert.True(memory.TryMapBacked(a, 2 * Segment, 0, GuestPageProtection.Read, out _));
        Assert.True(memory.TryMapBacked(b, Segment, Segment, GuestPageProtection.Read, out _));
        Assert.True(memory.TryMapBacked(b + Segment, Segment, 0, GuestPageProtection.Read, out _));
        *(ulong*)a = 1;
        *(ulong*)(a + Segment) = 2;

        Assert.True(memory.TryCopy(b, a, 2 * Segment));

        Assert.Equal(1UL, *(ulong*)b);
        Assert.Equal(2UL, *(ulong*)(b + Segment));
    }

    [Fact]
    public void SearchStaysBelowTheReferenceUpperBound()
    {
        if (!Supported) return;
        const ulong bound = 0xFC_0000_0000;
        var host = HostViewMemory.Create();
        using var memory = new PhysicalVirtualMemory(viewHost: host, backingBytes: BackingSize);
        Assert.False(memory.TryHoldRangeAtOrAbove(bound, Segment, Segment, out _));
        Assert.False(memory.TryHoldRangeAtOrAbove(bound - Segment, 2 * Segment, Segment, out _));
        if (memory.TryHoldRangeAtOrAbove(bound - HoleSize(host), Segment, Segment, out var address))
        {
            Assert.True(address + Segment <= bound);
        }
    }

    [Fact]
    public void SearchChecksLowerAddressesBeforeReusingAHigherHole()
    {
        if (!Supported) return;
        var host = HostViewMemory.Create();
        var size = HoleSize(host);
        using var memory = new PhysicalVirtualMemory(viewHost: host, backingBytes: BackingSize);
        var lowerAddress = ProbeGuestAddress(host, 3 * size);
        var higherAddress = lowerAddress + 2 * size;
        Assert.True(memory.TryHoldRange(higherAddress, size));
        Assert.True(memory.TryHoldRangeAtOrAbove(lowerAddress, size, size, out var selectedAddress));
        Assert.Equal(lowerAddress, selectedAddress);
    }

    [Fact]
    public void AvailableRangeReusesOwnedSpaceWithoutHostQueries()
    {
        if (!Supported) return;
        var host = HostViewMemory.Create();
        var size = HoleSize(host);
        var memoryHost = new QueryCountingHostMemory(PlatformMemory);
        using var memory = new PhysicalVirtualMemory(memoryHost, host, BackingSize);
        var lowerAddress = ProbeGuestAddress(host, 4 * size);
        var higherAddress = lowerAddress + 2 * size;
        Assert.True(memory.TryHoldRange(higherAddress, 2 * size));
        Assert.True(memory.TryMapBacked(higherAddress, size, 0, GuestPageProtection.Read, out _));
        memoryHost.QueryCount = 0;

        Assert.True(memory.TryHoldAvailableRange(lowerAddress, size, host.Granularity, out var selectedAddress));
        Assert.Equal(higherAddress + size, selectedAddress);
        Assert.Equal(0, memoryHost.QueryCount);
        Assert.Equal(0UL, selectedAddress % host.Granularity);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void ForeignAllocationSearchPreservesLowerGapAfterRelease(int queryMode)
    {
        if (!OperatingSystem.IsWindows()) return;
        var host = HostViewMemory.Create();
        var memoryHost = new QueryCountingHostMemory(PlatformMemory) { AllocationQueryMode = queryMode };
        using var memory = new PhysicalVirtualMemory(memoryHost, host, BackingSize);
        var size = host.Granularity;
        var start = ProbeGuestAddress(host, 4 * size);
        Assert.Equal(start, PlatformMemory.Reserve(start, size, HostPageProtection.NoAccess));
        var foreignHeld = true;
        try
        {
            Assert.True(memory.TryHoldRangeAtOrAbove(start, size, size, out var selected));
            Assert.Equal(start + size, selected);
            Assert.True(memoryHost.AllocationQueryCount > 0);
            if (queryMode == 1)
                Assert.Equal(0, memoryHost.QueryCount);
            else
                Assert.True(memoryHost.QueryCount > 0);
            Assert.True(PlatformMemory.Free(start));
            foreignHeld = false;
            Assert.True(memory.TryHoldRangeAtOrAbove(start, size, size, out selected));
            Assert.Equal(start, selected);
        }
        finally
        {
            if (foreignHeld) Assert.True(PlatformMemory.Free(start));
        }
    }

    [Fact]
    public void OrderedSearchReusesLowerGapAfterPartialUnmap()
    {
        if (!Supported) return;
        var host = HostViewMemory.Create();
        var size = HoleSize(host);
        using var memory = new PhysicalVirtualMemory(viewHost: host, backingBytes: BackingSize);
        var address = ProbeGuestAddress(host, 4 * size);
        Assert.True(memory.TryHoldRange(address, 4 * size));
        Assert.True(memory.TryMapBacked(address, 3 * size, 0, GuestPageProtection.Read, out _));
        Assert.True(memory.TryHoldRangeAtOrAbove(address, size, size, out var tail));
        Assert.Equal(address + 3 * size, tail);
        Assert.True(memory.TryUnmapBacked(address + size, size));
        Assert.True(memory.TryHoldRangeAtOrAbove(address, size, size, out var lower));
        Assert.Equal(address + size, lower);
    }

    [Fact]
    public void PartialUnmapPreservesTheRemainingRegions()
    {
        if (!Supported) return;
        var host = HostViewMemory.Create();
        using var memory = new PhysicalVirtualMemory(viewHost: host, backingBytes: BackingSize);
        var address = Hold(memory, host);
        Assert.True(memory.TryMapBacked(address, 3 * Segment, 0, GuestPageProtection.Read, out _));
        Assert.True(memory.TryUnmapBacked(address + Segment, Segment));
        Assert.True(memory.IsBackedView(address));
        Assert.False(memory.IsBackedView(address + Segment));
        Assert.True(memory.IsBackedView(address + 2 * Segment));
        Assert.True(memory.TryMapBacked(address + Segment, Segment, Segment, GuestPageProtection.Read, out _));
        Assert.True(memory.TryWrite(address, new byte[3 * Segment]));
        Assert.True(memory.TryRead(address, new byte[3 * Segment]));
    }

    // Unmapping part of a backed view, through GuestSpaceOwner, maps the rest of the view again. Its pages must keep the
    // protection the GPU memory derived for them (the guest's own protection and the watches): a CPU store to a page the GPU
    // owns has to fault, or the store goes unseen and a later download or landing writes GPU bytes over it.
    [NativePageProtectionFact]
    public void PartialUnmapKeepsTheGpuProtectionOfTheRestOfTheView()
    {
        if (!Supported) return;
        const GuestPageProtection readWrite = GuestPageProtection.Read | GuestPageProtection.Write;
        var host = HostViewMemory.Create();
        using var memory = new PhysicalVirtualMemory(viewHost: host, backingBytes: BackingSize);
        var view = Hold(memory, host);
        Assert.True(memory.TryMapBacked(view, 3 * Segment, 0, readWrite, out _));
        using var gpu = new GuestGpuMemory(memory);
        gpu.Register(view, 3 * Segment, readWrite);
        GuestGpuMemoryHook.Attach(gpu);
        var writeWatched = view + 0x1000;
        var guestReadOnly = view + 2 * Segment;
        var readWatched = view + 2 * Segment + 0x2000;
        gpu.Pages.AddWatch(writeWatched, 0x1000, blockReads: false);
        gpu.Pages.AddWatch(readWatched, 0x1000, blockReads: true);
        try
        {
            Assert.True(gpu.NoteProtected(guestReadOnly, 0x1000, GuestPageProtection.Read));
            ExpectAccess("before the unmap");
            Assert.True(memory.TryUnmapBacked(view + Segment, Segment));
            ExpectAccess("after the unmap");
        }
        finally
        {
            gpu.Pages.RemoveWatch(writeWatched, 0x1000, blockReads: false);
            gpu.Pages.RemoveWatch(readWatched, 0x1000, blockReads: true);
            GuestGpuMemoryHook.Attach(null);
        }

        void ExpectAccess(string step)
        {
            NativePageProtection.Expect(HostMemory.PAGE_READONLY, writeWatched, $"write-watched page {step}");
            NativePageProtection.Expect(HostMemory.PAGE_READONLY, guestReadOnly, $"guest read-only page {step}");
            NativePageProtection.Expect(HostMemory.PAGE_NOACCESS, readWatched, $"read-watched page {step}");
            NativePageProtection.Expect(HostMemory.PAGE_READWRITE, view, $"left page {step}");
            NativePageProtection.Expect(HostMemory.PAGE_READWRITE, view + 3 * Segment - 0x1000, $"right page {step}");
        }
    }

    [Fact]
    public void SearchSkipsOccupiedMemoryWithoutChangingIt()
    {
        if (!Supported) return;
        var host = HostViewMemory.Create();
        var size = HoleSize(host);
        var candidate = ProbeGuestAddress(host, size);
        var occupied = PlatformMemory.Allocate(candidate, size, HostPageProtection.ReadWrite);

        Assert.NotEqual(0UL, occupied);
        try
        {
            *(ulong*)occupied = Marker;
            using var memory = new PhysicalVirtualMemory(viewHost: host, backingBytes: BackingSize);
            Assert.True(memory.TryHoldRangeAtOrAbove(occupied, Segment, Segment, out var found));
            Assert.True(found >= occupied + size);
            Assert.Equal(Marker, *(ulong*)occupied);
            Assert.True(memory.TryMapBacked(found, Segment, 0, GuestPageProtection.Read, out _));
        }
        finally
        {
            Assert.True(PlatformMemory.Free(occupied));
        }
    }

    [Fact]
    public void AdjacentReservationsCanSupplyOneSpanningView()
    {
        if (!Supported) return;
        var host = HostViewMemory.Create();
        var size = HoleSize(host);
        using var memory = new PhysicalVirtualMemory(viewHost: host, backingBytes: BackingSize);
        ulong address = 0;
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var candidate = ProbeGuestAddress(host, 2 * size);
            if (memory.TryHoldRange(candidate, size) && memory.TryHoldRange(candidate + size, size))
            {
                address = candidate;
                break;
            }
        }

        Assert.NotEqual(0UL, address);
        Assert.True(memory.TryMapBacked(address, 2 * size, 0, GuestPageProtection.Read, out _));
        *(ulong*)(address + size) = Marker;
        Assert.True(memory.TryUnmapBacked(address, 2 * size));
        memory.Dispose();
        Assert.Equal(address, host.ReserveHole(address, 2 * size));
        Assert.True(host.FreeHole(address, 2 * size));
    }
}
