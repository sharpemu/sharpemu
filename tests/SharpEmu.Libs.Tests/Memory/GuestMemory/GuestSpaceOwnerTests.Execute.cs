// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.GuestMemory;
using SharpEmu.HLE.Host;
using Xunit;
using static SharpEmu.Libs.Tests.Memory.HostViews.HostViewTestSupport;

namespace SharpEmu.Libs.Tests.Memory.GuestMemory;

public sealed unsafe partial class GuestSpaceOwnerTests
{
    [Fact]
    public void TryAllowExecute_LetsAWritableViewBecomeExecutableAndKeepsBytesAndPageAccess()
    {
        if (!Supported) return;
        var host = new FailingHostViews(HostViewMemory.Create());
        using var owner = new GuestSpaceOwner(host, BackingSize);
        var address = AcquireRange(owner, host, HoleSize(host));
        Assert.True(owner.MapShared(address, 2 * Page, 0, HostPageProtection.ReadWrite, out var failure), failure.ToString());
        *(ulong*)(address + Page) = Marker;
        Assert.True(owner.SetAccess(address, Page, HostPageProtection.ReadOnly));

        Assert.True(owner.TryAllowExecute(address, 2 * Page));

        Assert.True(owner.SetAccess(address + Page, Page, HostPageProtection.ReadWriteExecute));
        Assert.Equal(HostPageProtection.ReadWriteExecute,
            Assert.Single(host.QueryAccess(address + Page, Page)).Protection);
        Assert.Equal(HostPageProtection.ReadOnly, Assert.Single(host.QueryAccess(address, Page)).Protection);
        Assert.Equal(Marker, *(ulong*)(address + Page));
        Assert.Equal(Marker, *(ulong*)(owner.AliasBase + Page));

        Assert.True(owner.SetAccess(address, 2 * Page, HostPageProtection.ReadWrite));
        Assert.True(owner.UnmapShared(address, 2 * Page));
    }
}
