// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.Host;
using SharpEmu.HLE.Host.Windows;
using Xunit;

namespace SharpEmu.Libs.Tests.Memory.HostViews;

// A section's pages stay committed once committed. Committing them again costs time that grows with the range, and a
// partial unmap maps the rest of a large view again, so each call would pay for the whole rest of the view.
[Collection(HostViewStateCollection.Name)]
public sealed unsafe class HostViewCommitTests
{
    private const ulong MiB = 1UL << 20;

    [Fact]
    public void CommittedBackingRangesAreNotCommittedAgain()
    {
        if (!OperatingSystem.IsWindows()) return;
        var views = HostViewMemory.Create();
        Assert.True(views.TryCreateDemandCommittedBacking(64 * MiB, out var created, out _));
        using var backing = created!;

        Assert.True(views.CommitBacking(backing, 0, 32 * MiB));
        *(ulong*)(backing.AliasBase + 31 * MiB) = 0x1122334455667788UL;
        Assert.Equal(1, backing.NativeCommits);
        Assert.True(views.CommitBacking(backing, 0, 32 * MiB));
        Assert.True(views.CommitBacking(backing, 4 * MiB, MiB));
        Assert.Equal(1, backing.NativeCommits);
        // Partly new: committed, and the earlier bytes are kept.
        Assert.True(views.CommitBacking(backing, 16 * MiB, 32 * MiB));
        Assert.Equal(2, backing.NativeCommits);
        Assert.Equal(0x1122334455667788UL, *(ulong*)(backing.AliasBase + 31 * MiB));
        *(ulong*)(backing.AliasBase + 47 * MiB) = 1;
        Assert.False(views.CommitBacking(backing, 60 * MiB, 8 * MiB));
    }

    // No view reaches over the end of a section, so each section has few. The alias is one range all the same.
    [Fact]
    public void ABackingHasASectionForEachPart()
    {
        if (!OperatingSystem.IsWindows()) return;
        const ulong section = WindowsHostViews.SectionBytes;
        Assert.InRange(section, MiB, 64 * MiB);
        var views = HostViewMemory.Create();
        Assert.True(views.TryCreateDemandCommittedBacking(3 * section - MiB, out var created, out _));
        using var backing = created!;
        Assert.Equal(3, backing.Sections.Distinct().Count());
        Assert.False(views.TryMapView(backing, MiB, section - MiB, 2 * MiB, HostPageProtection.ReadWrite, out var failure));
        Assert.Equal(HostViewFailure.OffsetOutOfBounds, failure);
        Assert.True(views.CommitBacking(backing, section - MiB, section + 2 * MiB));
        *(ulong*)(backing.AliasBase + section - 4) = 1;
        *(ulong*)(backing.AliasBase + 2 * section - 4) = 1;
        Assert.True(views.CommitBacking(backing, 3 * section - 2 * MiB, MiB));
        *(ulong*)(backing.AliasBase + 3 * section - MiB - 8) = 1;
    }

    [Fact]
    public void ConcurrentCommitsLeaveEveryRangeWritable()
    {
        if (!OperatingSystem.IsWindows()) return;
        var views = HostViewMemory.Create();
        Assert.True(views.TryCreateDemandCommittedBacking(64 * MiB, out var created, out _));
        using var backing = created!;

        Parallel.For(0, 64, new ParallelOptions { MaxDegreeOfParallelism = 8 }, index =>
        {
            var offset = (ulong)(index % 32) * 2 * MiB;
            Assert.True(views.CommitBacking(backing, offset, 2 * MiB));
            *(ulong*)(backing.AliasBase + offset + MiB) = (ulong)index;
        });

        Assert.True(backing.NativeCommits <= 64);
        for (var index = 0; index < 32; index++)
            Assert.True(views.CommitBacking(backing, (ulong)index * 2 * MiB, 2 * MiB));
        var before = backing.NativeCommits;
        Assert.True(views.CommitBacking(backing, 0, 64 * MiB));
        Assert.Equal(before, backing.NativeCommits);
    }
}
