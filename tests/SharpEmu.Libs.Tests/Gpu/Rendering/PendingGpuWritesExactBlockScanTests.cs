// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Reflection;
using SharpEmu.Libs.Gpu.Rendering;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.Rendering;

// The visited-entry counters are process-wide.
[Collection(AllocationMeasurementCollection.Name)]
public sealed class PendingGpuWritesExactBlockScanTests
{
    [Fact]
    public void SweepingAPartialMarkLeavesAnAliasedTailOwnedByAnotherWriter()
    {
        const ulong start = 514228UL << 14;
        var pending = new PendingGpuWrites();
        var level = typeof(PendingGpuWrites).GetField("_fine", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(pending)!;
        var buckets = level.GetType().GetField("ByBucket")!;
        bool failAtTail = false;
        var comparer = EqualityComparer<int>.Create(static (a, b) => a == b, key =>
        {
            if (failAtTail && key == 0) throw new OutOfMemoryException();
            return key;
        });
        buckets.SetValue(level, Activator.CreateInstance(buckets.FieldType, [comparer]));
        pending.Mark(0x1000, 4, 3);
        failAtTail = true;
        Assert.Throws<OutOfMemoryException>(() => pending.Mark(start, 2UL << 14, 1));
        failAtTail = false;
        pending.Release(1);
        for (uint i = 0; i < 511; i++) pending.Mark(0x12345000 + 8UL * i, 4, 4);
        Assert.True(pending.TryGetPending(0x1000, 1, out var newest));
        Assert.Equal(3, newest);
        Assert.False(pending.HasPending(start + (1UL << 14), 1));
    }

    [Theory]
    [InlineData(14, 4)]
    [InlineData(20, 262148)]
    public void AliasedBlocksShareCoverageButOnlyContributeTheirOwnWritersToAScan(int shift, int size)
    {
        const ulong start = 0x1000;
        ulong alias = (514229UL << shift) + start;
        var pending = new PendingGpuWrites();
        for (uint i = 0; i < 6; i++) pending.Mark(start + 4 * i, (ulong)size, 1);
        for (uint i = 0; i < 13; i++) pending.Mark(alias + 4 * i, (ulong)size, 1);
        pending.Release(1);
        pending.Mark(start, (ulong)size, 2);
        // Both reads pass the shared prefilter. Only one has a live writer.
        Assert.True(pending.MayHavePending(alias, 1));
        PendingGpuWrites.TakeReport();
        Assert.True(pending.TryGetPending(start, 1, out var newest));
        Assert.Equal(2, newest);
        Assert.False(pending.TryGetPending(alias, 1, out _));
        Assert.Contains("locked_scans=2 scanned_entries=19 ", PendingGpuWrites.TakeReport());
    }

    [Theory]
    [InlineData(14, 4)]
    [InlineData(20, 262148)]
    public void SweepingTwoAliasedBlocksPreservesTheThirdAndAllowsReinsertion(int shift, int size)
    {
        const ulong start = 0x1000;
        ulong middle = (514229UL << shift) + start, last = (1346269UL << shift) + start;
        var pending = new PendingGpuWrites();
        pending.Mark(start, (ulong)size, 1);
        pending.Mark(middle, (ulong)size, 3, PendingWriteKind.Image);
        pending.Mark(last, (ulong)size, 2);
        pending.Release(2);
        for (uint i = 0; i < 510; i++) pending.Mark(0x12345000 + 8UL * i, 4, 4);
        Assert.True(pending.MayHavePending(middle, 1));
        Assert.True(pending.TryGetPending(middle, 1, out var newest));
        Assert.Equal(3, newest);
        Assert.True(pending.HasPendingBetween(middle, 1, 2, 4));
        Assert.Equal(PendingWriteKind.Image, pending.KindBetween(middle, 1, 2, 4));
        Assert.False(pending.HasPendingBetween(start, 1, 0, 4));
        Assert.False(pending.TryGetPending(last, 1, out _));
        pending.Mark(last, (ulong)size, 5);
        Assert.True(pending.HasPending(last, 1));
        Assert.False(pending.HasPending(start, 1));
    }
}
