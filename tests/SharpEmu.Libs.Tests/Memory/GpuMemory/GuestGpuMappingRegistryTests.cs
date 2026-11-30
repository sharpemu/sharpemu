// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.GpuMemory;
using Xunit;

namespace SharpEmu.Libs.Tests.Memory.GpuMemory;

public sealed class GuestGpuMappingRegistryTests
{
    private const ulong Page = 0x4000;
    private const GpuMappingAccess Rw = GpuMappingAccess.Read | GpuMappingAccess.Write;

    [Fact]
    public void ForEachIntervalInGuestRangeClipsEachIntervalAndGivesTheOffsetOfItsClippedStart()
    {
        var registry = new GuestGpuMappingRegistry();
        registry.Map(0x1000_0000, 2 * Page, 0x40_0000, Rw);
        registry.Map(0x1000_0000 + 3 * Page, Page, 0x10_0000, GpuMappingAccess.Read);
        registry.Map(0x1000_0000 + 8 * Page, Page, 0x20_0000, GpuMappingAccess.Read);

        var hits = new List<(ulong, ulong, ulong)>();
        registry.ForEachIntervalInGuestRange(0x1000_0000 + Page / 2, 4 * Page, (a, l, o) => hits.Add((a, l, o)));
        Assert.Equal(
        [
            (0x1000_0000 + Page / 2, 3 * Page / 2, 0x40_0000 + Page / 2),
            (0x1000_0000 + 3 * Page, Page, 0x10_0000UL),
        ], hits);

        hits.Clear();
        registry.ForEachIntervalInGuestRange(0x1000_0000 + 4 * Page, 4 * Page, (a, l, o) => hits.Add((a, l, o)));
        Assert.Empty(hits);
    }

    [Fact]
    public void PageCoverageCoversExactlyTheTrackerPagesThatWereSet()
    {
        var coverage = new PageCoverage();
        coverage.Set(0x1000_0000, Page, covered: true);
        Assert.True(coverage.Covers(0x1000_0000));
        Assert.True(coverage.Covers(0x1000_0000 + Page - 1));
        Assert.False(coverage.Covers(0x1000_0000 + Page));
        Assert.False(coverage.Covers(0x0FFF_FFFF));
        coverage.Set(0x1000_0000, 0x1000, covered: false);
        Assert.False(coverage.Covers(0x1000_0000));
        Assert.True(coverage.Covers(0x1000_1000));
        Assert.False(coverage.Covers(ulong.MaxValue));
    }

    [Fact]
    public void MapAnswersForwardLookupsPerPageAndReverseLookups()
    {
        var registry = new GuestGpuMappingRegistry();
        registry.Map(0x1_0000_0000, 4 * Page, 0x80_0000, Rw);

        for (ulong page = 0; page < 4; page++)
        {
            Assert.True(registry.TryGetBackingOffset(0x1_0000_0000 + page * Page, out var offset));
            Assert.Equal(0x80_0000 + page * Page, offset);
        }
        Assert.True(registry.TryGetBackingOffset(0x1_0000_0000 + 4 * Page - 1, out _));
        Assert.False(registry.TryGetBackingOffset(0x1_0000_0000 + 4 * Page, out _));
        Assert.False(registry.TryGetBackingOffset(0x1_0000_0000 - 1, out _));

        var hits = Reverse(registry, 0x80_0000 + Page, 2 * Page);
        Assert.Equal([(0x1_0000_0000 + Page, 2 * Page, 0x80_0000 + Page)], hits);
        Assert.Empty(Reverse(registry, 0x80_0000 + 4 * Page, Page));
    }

    [Fact]
    public void AliasesOfTheSameBackingBothAppearInTheReverseLookup()
    {
        var registry = new GuestGpuMappingRegistry();
        registry.Map(0x2_0000_0000, 2 * Page, 0x10_0000, GpuMappingAccess.Read);
        registry.Map(0x3_0000_0000, 2 * Page, 0x10_0000, Rw);

        var hits = Reverse(registry, 0x10_0000, 2 * Page);
        Assert.Equal(2, hits.Count);
        Assert.Contains((0x2_0000_0000UL, 2 * Page, 0x10_0000UL), hits);
        Assert.Contains((0x3_0000_0000UL, 2 * Page, 0x10_0000UL), hits);
    }

    [Fact]
    public void PartialUnmapSplitsAndFullUnmapRemoves()
    {
        var registry = new GuestGpuMappingRegistry();
        registry.Map(0x1000_0000, 4 * Page, 0x40_0000, Rw);
        registry.Unmap(0x1000_0000 + Page, 2 * Page);

        Assert.True(registry.TryGetBackingOffset(0x1000_0000, out var first));
        Assert.Equal(0x40_0000UL, first);
        Assert.False(registry.TryGetBackingOffset(0x1000_0000 + Page, out _));
        Assert.False(registry.TryGetBackingOffset(0x1000_0000 + 2 * Page, out _));
        Assert.True(registry.TryGetBackingOffset(0x1000_0000 + 3 * Page, out var last));
        Assert.Equal(0x40_0000 + 3 * Page, last);
        Assert.Equal(2, registry.Count);
        Assert.Equal(2, Reverse(registry, 0x40_0000, 4 * Page).Count);

        registry.Unmap(0x1000_0000, 4 * Page);
        Assert.Equal(0, registry.Count);
        Assert.Empty(Reverse(registry, 0x40_0000, 4 * Page));
    }

    [Fact]
    public void RemapAtAnotherOffsetUpdatesBothDirections()
    {
        var registry = new GuestGpuMappingRegistry();
        registry.Map(0x1000_0000, 2 * Page, 0x40_0000, Rw);
        registry.Map(0x1000_0000, 2 * Page, 0x90_0000, Rw);

        Assert.True(registry.TryGetBackingOffset(0x1000_0000 + Page, out var offset));
        Assert.Equal(0x90_0000 + Page, offset);
        Assert.Empty(Reverse(registry, 0x40_0000, 2 * Page));
        Assert.Single(Reverse(registry, 0x90_0000, 2 * Page));
    }

    [Fact]
    public void ProtectionWithoutGpuBitsLeavesTheRegistryAndMapRestoresIt()
    {
        var registry = new GuestGpuMappingRegistry();
        registry.Map(0x1000_0000, 4 * Page, 0x40_0000, Rw);

        registry.ChangeProtection(0x1000_0000 + Page, 2 * Page, GpuMappingAccess.None);
        Assert.True(registry.TryGetBackingOffset(0x1000_0000, out _));
        Assert.False(registry.TryGetBackingOffset(0x1000_0000 + Page, out _));
        Assert.True(registry.TryGetBackingOffset(0x1000_0000 + 3 * Page, out _));

        registry.ChangeProtection(0x1000_0000, Page, GpuMappingAccess.Read);
        Assert.True(registry.TryGetAccess(0x1000_0000, out var access));
        Assert.Equal(GpuMappingAccess.Read, access);

        registry.Map(0x1000_0000 + Page, 2 * Page, 0x40_0000 + Page, GpuMappingAccess.Read);
        Assert.True(registry.TryGetBackingOffset(0x1000_0000 + 2 * Page, out var offset));
        Assert.Equal(0x40_0000 + 2 * Page, offset);
    }

    [Fact]
    public void MappingWithoutGpuAccessIsNotRecorded()
    {
        var registry = new GuestGpuMappingRegistry();
        registry.Map(0x1000_0000, Page, 0x40_0000, GpuMappingAccess.None);

        Assert.Equal(0, registry.Count);
        Assert.False(registry.TryGetBackingOffset(0x1000_0000, out _));
        Assert.Empty(Drain(registry));
    }

    [Fact]
    public void ChangeFeedReportsMappedAndUnmappedInOrder()
    {
        var registry = new GuestGpuMappingRegistry();
        var before = registry.Generation;
        registry.Map(0x1000_0000, 4 * Page, 0x40_0000, Rw);
        registry.Unmap(0x1000_0000 + Page, Page);
        registry.Map(0x1000_0000, Page, 0x70_0000, GpuMappingAccess.Read);

        Assert.True(registry.Generation > before);
        var changes = Drain(registry);
        Assert.Equal(
        [
            new GpuMappingChange(GpuMappingChangeKind.Mapped, 0x1000_0000, 4 * Page, 0x40_0000, Rw),
            new GpuMappingChange(GpuMappingChangeKind.Unmapped, 0x1000_0000 + Page, Page, 0x40_0000 + Page, Rw),
            new GpuMappingChange(GpuMappingChangeKind.Unmapped, 0x1000_0000, Page, 0x40_0000, Rw),
            new GpuMappingChange(GpuMappingChangeKind.Mapped, 0x1000_0000, Page, 0x70_0000, GpuMappingAccess.Read),
        ], changes);
        Assert.Empty(Drain(registry));
    }

    private static List<(ulong Address, ulong Length, ulong Offset)> Reverse(
        GuestGpuMappingRegistry registry, ulong start, ulong length)
    {
        var hits = new List<(ulong, ulong, ulong)>();
        registry.ForEachGuestRangeInBacking(start, length, (a, l, o) => hits.Add((a, l, o)));
        return hits;
    }

    private static List<GpuMappingChange> Drain(GuestGpuMappingRegistry registry)
    {
        var changes = new List<GpuMappingChange>();
        registry.DrainChanges(changes);
        return changes;
    }
}
