// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.GuestMemory;
using SharpEmu.HLE.Host;
using SharpEmu.HLE.Host.Windows;
using Xunit;
using static SharpEmu.Libs.Tests.Memory.HostViews.HostViewTestSupport;
using Op = SharpEmu.Libs.Tests.Memory.GuestMemory.FailingHostViews.Op;

namespace SharpEmu.Libs.Tests.Memory.GuestMemory;

[Collection(GuestMemoryStateCollection.Name)]
public sealed unsafe partial class GuestSpaceOwnerTests
{
    private const ulong Page = GuestSpaceOwner.GuestPage;

    [Fact]
    public void ReservationSearchHandlesOutOfOrderRangesAndMappedBoundaries()
    {
        if (!Supported) return;
        var host = new FailingHostViews(HostViewMemory.Create());
        using var owner = new GuestSpaceOwner(host, BackingSize);
        var granularity = Math.Max(host.Granularity, Page);
        var address = ProbeGuestAddress(host, 7 * granularity);
        Assert.True(owner.TryReserveAddressRange(address + 5 * granularity, granularity));
        Assert.True(owner.TryReserveAddressRange(address + granularity, granularity));
        Assert.True(owner.TryReserveAddressRange(address + 3 * granularity, granularity));
        Assert.True(owner.OwnsReservedRange(address + granularity, granularity));
        Assert.False(owner.OwnsReservedRange(address + 2 * granularity, granularity));
        Assert.False(owner.TryReserveAddressRange(address, 2 * granularity));
        Assert.True(owner.MapShared(address + 3 * granularity, granularity, 0,
            HostPageProtection.ReadWrite, out _));

        host.Log.Clear();
        Assert.False(owner.TryReserveFreeRange(address, 4 * granularity));
        Assert.Empty(host.Log);
        Assert.True(owner.TryReserveFreeRange(address, 3 * granularity));
        Assert.True(owner.TryReserveFreeRange(address + 4 * granularity, 3 * granularity));
        Assert.Equal(address + 4 * granularity,
            owner.FindFreeAddress(address + 3 * granularity, address + 7 * granularity, granularity, granularity));
        Assert.Equal(0UL,
            owner.FindFreeAddress(address + 3 * granularity, address + 4 * granularity, granularity, granularity));
    }

    [Fact]
    public void StartupReservation_SurvivesClearAndIsReleasedOnDispose()
    {
        if (!Supported) return;
        var host = new FailingHostViews(HostViewMemory.Create());
        var size = HoleSize(host);
        var address = ProbeGuestAddress(host, size);
        Assert.Equal(address, host.ReserveHole(address, size));
        using var owner = new GuestSpaceOwner(host, BackingSize,
            startupReservation: new HostAddressRange(address, size));
        Assert.True(owner.MapShared(address, Page, 0, HostPageProtection.ReadWrite, out _));
        Assert.True(owner.AllocatePrivate(address + Page, Page, HostPageProtection.ReadWrite));
        *(ulong*)address = Marker;
        *(ulong*)(address + Page) = Marker;

        host.Log.Clear();
        owner.ReleaseAddressRanges();
        Assert.DoesNotContain(Op.FreeOwnedRange, host.Log);
        Assert.DoesNotContain(Op.FreeHole, host.Log);
        Assert.True(owner.ContainsFreeRange(address, size));
        Assert.True(PlatformMemory.Query(address, out var region));
        Assert.NotEqual(HostRegionState.Free, region.State);
        Assert.True(owner.MapShared(address, Page, 0, HostPageProtection.ReadWrite, out _));
        Assert.Equal(Marker, *(ulong*)address);
        owner.ReleaseAddressRanges();
        owner.ReleaseAddressRanges();
        Assert.True(owner.ContainsFreeRange(address, size));

        host.Log.Clear();
        owner.Dispose();
        Assert.Contains(Op.FreeOwnedRange, host.Log);
        Assert.True(PlatformMemory.Query(address, out region));
        Assert.Equal(HostRegionState.Free, region.State);
    }

    [Fact]
    public void NativeGpuInteropKeepsTheApertureFreeWhenTheHostCannotReleaseIt()
    {
        if (!Supported) return;
        var host = new FailingHostViews(HostViewMemory.Create());
        // Free ranges are kept in guest pages, which are larger than a 4 KiB host page.
        var unit = Math.Max(host.Granularity, Page);
        var size = 4 * unit;
        var address = ProbeGuestAddress(host, size);
        Assert.Equal(address, host.ReserveHole(address, size));
        using var owner = new GuestSpaceOwner(host, BackingSize,
            startupReservation: new HostAddressRange(address, size));
        var aperture = address + unit;

        host.FailNext(Op.FreeHole);
        Assert.False(owner.EnableNativeGpuInterop(aperture, unit));
        Assert.True(owner.ContainsFreeRange(aperture, unit));

        Assert.True(owner.EnableNativeGpuInterop(aperture, unit));
        Assert.False(owner.ContainsFreeRange(aperture, unit));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReserveFreeRangeFillsGapsAndRollsBackFailedReservations(bool failSecondGap)
    {
        if (!Supported) return;
        var host = new FailingHostViews(HostViewMemory.Create());
        using var owner = new GuestSpaceOwner(host, BackingSize);
        var granularity = Math.Max(host.Granularity, Page);
        var address = ProbeGuestAddress(host, 5 * granularity);
        Assert.True(owner.TryReserveAddressRange(address + 2 * granularity, granularity));
        host.Log.Clear();
        if (failSecondGap)
        {
            host.FailNext(Op.ReserveHole, afterCalls: 1);
            Assert.False(owner.TryReserveFreeRange(address, 5 * granularity));
            Assert.Equal(new[] { Op.ReserveHole, Op.ReserveHole, Op.FreeHole }, host.Log);
            Assert.True(owner.ContainsFreeRange(address + 2 * granularity, granularity));
            Assert.Equal(address, host.ReserveHole(address, 2 * granularity));
            Assert.True(host.FreeHole(address, 2 * granularity));
        }

        Assert.True(owner.TryReserveFreeRange(address, 5 * granularity));
        Assert.True(owner.ContainsFreeRange(address, 5 * granularity));
        Assert.True(owner.MapShared(address, 5 * granularity, 0, HostPageProtection.ReadWrite, out _));
        *(ulong*)address = Marker;
        Assert.Equal(Marker, *(ulong*)owner.AliasBase);
        Assert.True(owner.UnmapShared(address, 5 * granularity));
        owner.ReleaseAddressRanges();
        Assert.Equal(address, host.ReserveHole(address, 5 * granularity));
        Assert.True(host.FreeHole(address, 5 * granularity));
    }

    [Fact]
    public void ReserveFreeRangeKeepsLiveMappingsInsideHostAlignmentPadding()
    {
        if (!Supported) return;
        var host = new FailingHostViews(HostViewMemory.Create());
        using var owner = new GuestSpaceOwner(host, BackingSize);
        var holeSize = HoleSize(host);
        var address = ProbeGuestAddress(host, 3 * holeSize);
        Assert.True(owner.TryReserveAddressRange(address, holeSize), "The initial reservation failed.");
        Assert.True(owner.MapShared(address, Page, 0, HostPageProtection.ReadWrite, out _), "The initial view failed.");
        *(ulong*)address = Marker;
        host.Log.Clear();
        Assert.False(owner.TryReserveFreeRange(address, 3 * holeSize));
        Assert.Empty(host.Log);
        Assert.True(owner.TryReserveFreeRange(address + Page, 3 * holeSize - Page), "The reservation extension failed.");
        Assert.Equal(Marker, *(ulong*)address);
        Assert.True(owner.UnmapShared(address, Page), "The view release failed.");
        Assert.True(owner.TryReserveFreeRange(address, 3 * holeSize), "The complete free range was not retained.");
    }

    [Fact]
    public void ReserveFreeRangeDoesNotReplaceForeignReservations()
    {
        if (!Supported) return;
        var host = new FailingHostViews(HostViewMemory.Create());
        using var owner = new GuestSpaceOwner(host, BackingSize);
        var holeSize = HoleSize(host);
        var address = ProbeGuestAddress(host, 3 * holeSize);
        Assert.True(owner.TryReserveAddressRange(address, holeSize));
        var foreignAddress = address + 2 * holeSize;
        Assert.Equal(foreignAddress, host.ReserveHole(foreignAddress, holeSize));
        try
        {
            Assert.False(owner.TryReserveFreeRange(address, 3 * holeSize));
            Assert.True(owner.ContainsFreeRange(address, holeSize));
            Assert.False(owner.ContainsFreeRange(foreignAddress, holeSize));
        }
        finally
        {
            Assert.True(host.FreeHole(foreignAddress, holeSize));
        }
    }

    private static ulong AcquireRange(GuestSpaceOwner owner, IHostViewMemory host, ulong size)
    {
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var probe = ProbeGuestAddress(host, size);
            if (owner.TryReserveAddressRange(probe, size))
            {
                return probe;
            }
        }

        Assert.Fail("no range could be acquired after 8 attempts");
        return 0;
    }

    [Fact]
    public void SelfTest_RoundTripsAPrivatePage()
    {
        if (!Supported)
        {
            return;
        }

        var host = HostViewMemory.Create();
        using var owner = new GuestSpaceOwner(host, BackingSize);
        var hole = HoleSize(host);
        var baseAddress = AcquireRange(owner, host, hole);

        var address = owner.FindFreeAddress(baseAddress, baseAddress + hole, Page, Page);
        Assert.Equal(baseAddress, address);
        Assert.True(owner.AllocatePrivate(address, Page, HostPageProtection.ReadWrite));
        *(ulong*)address = Marker;
        Assert.Equal(Marker, *(ulong*)address);
        Assert.True(owner.FreePrivate(address, Page));
        Assert.True(owner.ContainsFreeRange(address, Page));
        Assert.True(owner.ContainsFreeRange(baseAddress, hole));
    }

    [Fact]
    public void MapShared_TwoRangesShareOneOffset()
    {
        if (!Supported)
        {
            return;
        }

        var host = HostViewMemory.Create();
        using var owner = new GuestSpaceOwner(host, BackingSize);
        var hole = HoleSize(host);
        var first = AcquireRange(owner, host, hole);
        var second = AcquireRange(owner, host, hole);

        Assert.True(owner.MapShared(first, Page, 0, HostPageProtection.ReadWrite, out _));
        Assert.True(owner.MapShared(second, Page, 0, HostPageProtection.ReadWrite, out _));
        *(ulong*)first = Marker;
        Assert.Equal(Marker, *(ulong*)second);
        Assert.True(owner.IsBacked(first, Page));

        Assert.True(owner.UnmapShared(first, Page));
        Assert.Equal(Marker, *(ulong*)second);
        Assert.False(owner.IsBacked(first, Page));
        Assert.True(owner.ContainsFreeRange(first, hole));
        Assert.Equal(first, owner.FindFreeAddress(first, first + hole, hole, Page));
        Assert.True(owner.UnmapShared(second, Page));
    }

    // Two views, one in each section of the backing, and one range for everybody else.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AMappingOverTheEndOfASectionIsOneRange(bool failFirst)
    {
        if (!OperatingSystem.IsWindows()) return;
        const ulong section = WindowsHostViews.SectionBytes;
        var host = new FailingHostViews(HostViewMemory.Create());
        using var owner = new GuestSpaceOwner(host, 2 * section);
        var unit = host.Granularity;
        var address = ProbeGuestAddress(host, 12 * unit);
        Assert.True(owner.TryReserveAddressRange(address, 12 * unit));
        var offset = section - 2 * unit;
        if (failFirst)
        {
            host.FailMapViewWhen = static (_, at, _) => at == section;
            Assert.False(owner.MapShared(address, 4 * unit, offset, HostPageProtection.ReadWrite, out _));
            Assert.True(owner.ContainsFreeRange(address, 12 * unit));
            host.FailMapViewWhen = null;
        }

        Assert.True(owner.MapShared(address, 4 * unit, offset, HostPageProtection.ReadWrite, out _));
        *(ulong*)(address + 2 * unit - 4) = Marker;
        Assert.True(owner.TryResolveAlias(address, 4 * unit, out var alias));
        Assert.Equal(owner.AliasBase + offset, alias);
        Assert.Equal(Marker, *(ulong*)(alias + 2 * unit - 4));

        // The same memory at a second address, and a copy of it.
        Assert.True(owner.MapShared(address + 4 * unit, 4 * unit, offset, HostPageProtection.ReadWrite, out _));
        Assert.Equal(Marker, *(ulong*)(address + 6 * unit - 4));
        Assert.True(owner.MapShared(address + 8 * unit, 4 * unit, 0, HostPageProtection.ReadWrite, out _));
        Assert.True(owner.TryCopyBacking(address + 8 * unit, address, 4 * unit));
        Assert.Equal(Marker, *(ulong*)(address + 10 * unit - 4));

        Assert.True(owner.SetAccess(address, 4 * unit, HostPageProtection.ReadOnly));
        Assert.True(owner.UnmapShared(address + unit, 2 * unit));
        Assert.True(owner.IsBacked(address, unit) && owner.IsBacked(address + 3 * unit, unit));
        Assert.False(owner.IsBacked(address + unit, unit) || owner.IsBacked(address + 2 * unit, unit));
        Assert.True(owner.MapShared(address + unit, 2 * unit, offset + unit, HostPageProtection.ReadWrite, out _));
        Assert.Equal(Marker, *(ulong*)(address + 2 * unit - 4));
    }

    // Only the view that the part lies in is mapped again.
    [Fact]
    public void AnUnmappedPartLeavesTheOtherViewsAlone()
    {
        if (!Supported) return;
        const ulong view = SharedBackingViews.LargestView;
        var host = new FailingHostViews(HostViewMemory.Create());
        using var owner = new GuestSpaceOwner(host, 4 * view);
        var address = ProbeGuestAddress(host, 4 * view);
        Assert.True(owner.TryReserveAddressRange(address, 4 * view));
        Assert.True(owner.MapShared(address, 4 * view, 0, HostPageProtection.ReadWrite, out _));

        var unit = Math.Max(host.Granularity, Page);
        Assert.True(owner.UnmapShared(address + view + unit, unit));
        Assert.Equal([false, true, false, false], Enumerable.Range(0, 4).Select(index => owner.IsRestoredView(address + (ulong)index * view)));
        Assert.True(owner.TryResolveAlias(address + 2 * view, 2 * view, out var alias));
        Assert.Equal(owner.AliasBase + 2 * view, alias);
        Assert.False(owner.TryResolveAlias(address, 2 * view, out _));

        host.Log.Clear();
        Assert.True(owner.UnmapShared(address + 2 * view, view));
        Assert.DoesNotContain(FailingHostViews.Op.MapView, host.Log);
    }

    // The rest of a cut view takes stores from the moment it is mapped again until its pages have their access back.
    [Fact]
    public void AStoreToTheRestOfACutViewIsFound()
    {
        if (!Supported) return;
        var host = new FailingHostViews(HostViewMemory.Create());
        using var owner = new GuestSpaceOwner(host, BackingSize);
        var unit = Math.Max(host.Granularity, Page);
        var address = AcquireRange(owner, host, 2 * unit);
        Assert.True(owner.MapShared(address, 2 * unit, 0, HostPageProtection.ReadWrite, out _));
        *(ulong*)(address + 8) = 1;
        Assert.True(owner.SetAccess(address, unit, HostPageProtection.NoAccess));
        host.AfterMapView = () =>
        {
            host.AfterMapView = null;
            *(uint*)(address + 12) = 7;
        };
        Assert.True(owner.UnmapShared(address + unit, unit));
        var (at, bytes) = Assert.Single(owner.TakeUnseenStores()!);
        Assert.Equal((address + 12, 7u), (at, BitConverter.ToUInt32(bytes)));
    }

    // The host changes the access of one view at a time, also after it has refused to unmap them.
    [Fact]
    public void ViewsThatStayMappedKeepTheirBorders()
    {
        if (!Supported) return;
        const ulong view = SharedBackingViews.LargestView;
        var host = new FailingHostViews(HostViewMemory.Create());
        using var owner = new GuestSpaceOwner(host, 2 * view);
        var address = ProbeGuestAddress(host, 2 * view);
        Assert.True(owner.TryReserveAddressRange(address, 2 * view));
        Assert.True(owner.MapShared(address, 2 * view, 0, HostPageProtection.ReadWrite, out _));
        host.FailNext(FailingHostViews.Op.UnmapView);
        Assert.False(owner.UnmapShared(address, 2 * view));

        var changes = new List<(ulong, ulong)>();
        host.BeforeChangeAccess = (start, size) => changes.Add((start - address, size));
        Assert.True(owner.SetAccess(address, 2 * view, HostPageProtection.ReadOnly));
        Assert.Equal([(0, view), (view, view)], changes);
        Assert.True(owner.UnmapShared(address, 2 * view));
    }

    [Fact]
    public void OwnershipRejections_NeverReachTheHost()
    {
        if (!Supported)
        {
            return;
        }

        var host = new FailingHostViews(HostViewMemory.Create());
        using var owner = new GuestSpaceOwner(host, BackingSize);
        var hole = HoleSize(host);
        var owned = AcquireRange(owner, host, hole);
        var foreign = ProbeGuestAddress(host, hole);
        Assert.True(owner.MapShared(owned, Page, 0, HostPageProtection.ReadWrite, out _));
        Assert.True(owner.AllocatePrivate(owned + Page, Page, HostPageProtection.ReadWrite));
        host.Log.Clear();

        Assert.False(owner.MapShared(foreign, Page, 0, HostPageProtection.ReadWrite, out var failure));
        Assert.Equal(HostViewFailure.AddressUnavailable, failure);
        Assert.False(owner.UnmapShared(owned + 2 * Page, Page));
        Assert.False(owner.FreePrivate(owned + 2 * Page, Page));
        Assert.False(owner.MapShared(owned + Page, Page, 0, HostPageProtection.ReadWrite, out failure));
        Assert.Equal(HostViewFailure.AddressUnavailable, failure);
        Assert.False(owner.AllocatePrivate(owned, Page, HostPageProtection.ReadWrite));
        Assert.False(owner.UnmapShared(owned + Page, Page));
        Assert.False(owner.FreePrivate(owned, Page));
        Assert.Empty(host.Log);

        Assert.True(owner.UnmapShared(owned, Page));
        Assert.True(owner.FreePrivate(owned + Page, Page));
    }

    [Fact]
    public void SplitAndCoalesce_FollowTheHoleOperations()
    {
        if (!Supported)
        {
            return;
        }

        var host = new FailingHostViews(HostViewMemory.Create());
        using var owner = new GuestSpaceOwner(host, BackingSize);
        var hole = HoleSize(host);
        var baseAddress = AcquireRange(owner, host, hole);
        host.Log.Clear();

        Assert.True(owner.MapShared(baseAddress + Page, Page, 0, HostPageProtection.ReadWrite, out _));
        Assert.Equal(new[] { Op.SplitHole, Op.SplitHole, Op.MapView }, host.Log);
        Assert.True(owner.ContainsFreeRange(baseAddress, Page));
        Assert.True(owner.ContainsFreeRange(baseAddress + 2 * Page, hole - 2 * Page));
        Assert.False(owner.ContainsFreeRange(baseAddress, hole));

        host.Log.Clear();
        Assert.True(owner.UnmapShared(baseAddress + Page, Page));
        Assert.Equal(new[] { Op.UnmapView, Op.JoinHoles }, host.Log);
        Assert.True(owner.ContainsFreeRange(baseAddress, hole));
        Assert.Equal(baseAddress, owner.FindFreeAddress(baseAddress, baseAddress + hole, hole, Page));
    }

    [Fact]
    public void SetTransientAccess_TouchesOnlyMappedOverlaps()
    {
        if (!Supported)
        {
            return;
        }

        var host = new FailingHostViews(HostViewMemory.Create());
        using var owner = new GuestSpaceOwner(host, BackingSize);
        var hole = HoleSize(host);
        var baseAddress = AcquireRange(owner, host, hole);
        Assert.True(owner.MapShared(baseAddress, Page, 0, HostPageProtection.ReadWrite, out _));
        host.Log.Clear();

        Assert.True(owner.SetTransientAccess(baseAddress, 2 * Page, HostPageProtection.ReadOnly));
        Assert.Equal(new[] { Op.ChangeAccess }, host.Log);
        *(ulong*)owner.AliasBase = Marker;
        Assert.Equal(Marker, *(ulong*)baseAddress);

        host.Log.Clear();
        Assert.True(owner.SetTransientAccess(baseAddress + 2 * Page, Page, HostPageProtection.NoAccess));
        Assert.Empty(host.Log);

        Assert.True(owner.SetAccess(baseAddress, Page, HostPageProtection.ReadWrite));
        Assert.True(owner.UnmapShared(baseAddress, Page));
    }

    [Fact]
    public void FailedTransientAccessReleasesLockAndKeepsMapping()
    {
        if (!Supported) return;
        var host = new FailingHostViews(HostViewMemory.Create());
        using var owner = new GuestSpaceOwner(host, BackingSize);
        var address = AcquireRange(owner, host, HoleSize(host));
        Assert.True(owner.MapShared(address, Page, 0, HostPageProtection.ReadWrite, out _));
        *(ulong*)address = Marker;

        host.FailNext(Op.ChangeAccess);
        Assert.False(owner.SetTransientAccess(address, Page, HostPageProtection.NoAccess));
        Assert.Equal(Marker, *(ulong*)address);
        var protectionApplied = false;
        var retry = new Thread(() => protectionApplied = owner.SetTransientAccess(address, Page, HostPageProtection.ReadOnly))
        {
            IsBackground = true,
        };
        retry.Start();
        Assert.True(retry.Join(TimeSpan.FromSeconds(10)), "The failed protection call retained the owner lock.");
        Assert.True(protectionApplied);
        Assert.Equal(Marker, *(ulong*)address);
        Assert.True(owner.SetTransientAccess(address, Page, HostPageProtection.ReadWrite));
        Assert.True(owner.UnmapShared(address, Page));
    }

    [Fact]
    public void FreePrivate_AcrossTwoAllocationsReleasesBoth()
    {
        if (!Supported)
        {
            return;
        }

        var host = new FailingHostViews(HostViewMemory.Create());
        using var owner = new GuestSpaceOwner(host, BackingSize);
        var hole = HoleSize(host);
        var baseAddress = AcquireRange(owner, host, hole);
        Assert.True(owner.AllocatePrivate(baseAddress, Page, HostPageProtection.ReadWrite));
        Assert.True(owner.AllocatePrivate(baseAddress + Page, Page, HostPageProtection.ReadWrite));
        host.Log.Clear();

        Assert.True(owner.FreePrivate(baseAddress, 2 * Page));
        Assert.Equal(2, host.Log.Count(op => op == Op.ReleasePrivate));
        Assert.Contains(Op.JoinHoles, host.Log);
        Assert.True(owner.ContainsFreeRange(baseAddress, hole));
        Assert.Equal(baseAddress, owner.FindFreeAddress(baseAddress, baseAddress + hole, hole, Page));
    }

    [Fact]
    public void InjectedHostFailures_ReturnRangesToFree()
    {
        if (!Supported)
        {
            return;
        }

        var host = new FailingHostViews(HostViewMemory.Create());
        using var owner = new GuestSpaceOwner(host, BackingSize);
        var hole = HoleSize(host);
        var baseAddress = AcquireRange(owner, host, hole);

        host.FailNext(Op.MapView, failure: HostViewFailure.PlaceholderMapFailed);
        Assert.False(owner.MapShared(baseAddress, Page, 0, HostPageProtection.ReadWrite, out var failure));
        Assert.Equal(HostViewFailure.PlaceholderMapFailed, failure);
        Assert.True(owner.ContainsFreeRange(baseAddress, hole));
        Assert.False(owner.IsBacked(baseAddress, Page));

        host.FailNext(Op.MapView, failure: HostViewFailure.ProtectFailed);
        Assert.False(owner.MapShared(baseAddress, Page, 0, HostPageProtection.ReadWrite, out failure));
        Assert.Equal(HostViewFailure.ProtectFailed, failure);
        Assert.True(owner.ContainsFreeRange(baseAddress, hole));

        host.FailNext(Op.CommitPrivate);
        Assert.False(owner.AllocatePrivate(baseAddress, Page, HostPageProtection.ReadWrite));
        Assert.True(owner.ContainsFreeRange(baseAddress, hole));

        Assert.True(owner.MapShared(baseAddress, Page, 0, HostPageProtection.ReadWrite, out _));
        host.FailNext(Op.UnmapView);
        Assert.False(owner.UnmapShared(baseAddress, Page));
        Assert.True(owner.IsBacked(baseAddress, Page));
        Assert.False(owner.ContainsFreeRange(baseAddress, Page));
        Assert.True(owner.UnmapShared(baseAddress, Page));
    }

    [Fact]
    public void AlignmentAndOverflow_AreRejectedWithoutHostCalls()
    {
        if (!Supported)
        {
            return;
        }

        var host = new FailingHostViews(HostViewMemory.Create());
        using var owner = new GuestSpaceOwner(host, BackingSize);
        var hole = HoleSize(host);
        var baseAddress = AcquireRange(owner, host, hole);
        host.Log.Clear();

        foreach (var (address, size) in new[]
                 {
                     (baseAddress + 0x1000, Page),
                     (baseAddress, Page + 0x1000),
                     (baseAddress, 0UL),
                     (ulong.MaxValue - Page + 1, 2 * Page),
                 })
        {
            Assert.False(owner.MapShared(address, size, 0, HostPageProtection.ReadWrite, out _));
            Assert.False(owner.UnmapShared(address, size));
            Assert.False(owner.AllocatePrivate(address, size, HostPageProtection.ReadWrite));
            Assert.False(owner.FreePrivate(address, size));
            Assert.False(owner.ContainsFreeRange(address, size));
        }

        // Transient access works on host pages; it still rejects misaligned, empty and wrapping ranges.
        Assert.False(owner.SetTransientAccess(baseAddress + 0x800, 0x1000, HostPageProtection.ReadWrite));
        Assert.False(owner.SetTransientAccess(baseAddress, 0, HostPageProtection.ReadWrite));
        Assert.False(owner.SetTransientAccess(ulong.MaxValue - 0x1000 + 1, 0x2000, HostPageProtection.ReadWrite));
        Assert.True(owner.SetTransientAccess(baseAddress + host.PageSize, host.PageSize, HostPageProtection.ReadWrite));

        Assert.False(owner.TryReserveAddressRange(baseAddress + Page, hole));
        Assert.False(owner.TryReserveAddressRange(baseAddress, hole + Page));
        Assert.False(owner.MapShared(baseAddress, Page, 0x1000, HostPageProtection.ReadWrite, out var failure));
        Assert.Equal(HostViewFailure.OffsetOutOfBounds, failure);
        Assert.False(owner.MapShared(baseAddress, Page, BackingSize, HostPageProtection.ReadWrite, out failure));
        Assert.Equal(HostViewFailure.OffsetOutOfBounds, failure);
        Assert.Empty(host.Log);
    }

    [Fact]
    public void Dispose_ReleasesViewsPrivatesAndHoles()
    {
        if (!Supported)
        {
            return;
        }

        var host = HostViewMemory.Create();
        var owner = new GuestSpaceOwner(host, BackingSize);
        var hole = HoleSize(host);
        var baseAddress = AcquireRange(owner, host, hole);
        Assert.True(owner.MapShared(baseAddress, Page, 0, HostPageProtection.ReadWrite, out _));
        Assert.True(owner.AllocatePrivate(baseAddress + Page, Page, HostPageProtection.ReadWrite));

        owner.Dispose();
        owner.Dispose();
        Assert.False(owner.TryReserveAddressRange(baseAddress, hole));
        Assert.False(owner.MapShared(baseAddress, Page, 0, HostPageProtection.ReadWrite, out _));

        using var fresh = new GuestSpaceOwner(host, BackingSize);
        Assert.True(fresh.TryReserveAddressRange(baseAddress, hole));
        Assert.True(fresh.ContainsFreeRange(baseAddress, hole));
    }

    [Fact]
    public void FailedCoalescing_IsStillReleasedCompletelyAtDisposal()
    {
        if (!Supported)
        {
            return;
        }

        var raw = HostViewMemory.Create();
        var host = new FailingHostViews(raw);
        var owner = new GuestSpaceOwner(host, BackingSize);
        var hole = HoleSize(host);
        var baseAddress = AcquireRange(owner, host, hole);
        Assert.True(owner.MapShared(baseAddress + Page, Page, 0, HostPageProtection.ReadWrite, out _));

        host.FailNext(Op.JoinHoles);
        Assert.True(owner.UnmapShared(baseAddress + Page, Page));
        Assert.True(owner.ContainsFreeRange(baseAddress + Page, Page));
        Assert.False(owner.ContainsFreeRange(baseAddress, hole));

        owner.Dispose();

        Assert.Equal(baseAddress, raw.ReserveHole(baseAddress, hole));
        Assert.True(raw.FreeHole(baseAddress, hole));
    }

    [Fact]
    public void ReleaseAddressRanges_ReservesTheGuestAddressSpaceAgain()
    {
        if (!Supported)
        {
            return;
        }

        const ulong start = 0x10_0000_0000;
        const ulong end = 0xFC_0000_0000;
        const ulong size = 0x10_0000_0000;
        const ulong alignment = 0x20_0000;
        using var owner = new GuestSpaceOwner(HostViewMemory.Create(), BackingSize, preReserveGuestAddressSpace: true);
        Assert.NotEqual(0UL, owner.FindFreeAddress(start, end, size, alignment));

        owner.ReleaseAddressRanges();

        var address = owner.FindFreeAddress(start, end, size, alignment);
        Assert.NotEqual(0UL, address);
        Assert.True(owner.ContainsFreeRange(address, size));
    }
}
