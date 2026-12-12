// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.Host;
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
