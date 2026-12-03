// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Buffers;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.Buffers;

public sealed class BufferMergeRangeTests
{
    private const ulong PageSize = GuestBufferCache.CachingPageSize;

    [Fact]
    public void ScoreAtThresholdOnlyUnionsBounds()
    {
        var range = new BufferMergeRange(10 * PageSize, 12 * PageSize);
        Assert.False(range.IncludeBuffer(9 * PageSize, 11 * PageSize, 8));
        Assert.False(range.IncludeBuffer(11 * PageSize, 13 * PageSize, 8));
        Assert.Equal(9 * PageSize, range.Begin);
        Assert.Equal(13 * PageSize, range.End);
        Assert.False(range.HasStreamExpansion);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ThresholdCrossingKeepsCurrentGrowthDirection(bool growsLeft)
    {
        var range = new BufferMergeRange(200 * PageSize, 202 * PageSize);
        Assert.Equal(growsLeft, range.IncludeBuffer(
            (growsLeft ? 199UL : 201UL) * PageSize,
            (growsLeft ? 201UL : 203UL) * PageSize, 17));
        Assert.Equal((growsLeft ? 71UL : 200UL) * PageSize, range.Begin);
        Assert.Equal((growsLeft ? 202UL : 331UL) * PageSize, range.End);
        Assert.True(range.HasStreamExpansion);
    }

    [Fact]
    public void ExpansionClampsToAddressSpaceAndMinimumBegin()
    {
        var range = new BufferMergeRange(10 * PageSize, PageOwnerTable.AddressSpaceSize - PageSize);
        Assert.True(range.IncludeBuffer(9 * PageSize, PageOwnerTable.AddressSpaceSize, 17));
        Assert.Equal(2 * PageSize, range.Begin);
        Assert.Equal(PageOwnerTable.AddressSpaceSize, range.End);
    }

    [Fact]
    public void EarlierBufferCanExtendBelowExpansionFloor()
    {
        var range = new BufferMergeRange(10 * PageSize, 12 * PageSize);
        Assert.True(range.IncludeBuffer(9 * PageSize, 11 * PageSize, 17));
        range.IncludeEarlierBuffer(PageSize);
        Assert.Equal(PageSize, range.Begin);
        range.IncludeEarlierBuffer(3 * PageSize);
        Assert.Equal(PageSize, range.Begin);
    }

    [Fact]
    public void ExpansionOccursOnlyOnceButLaterBuffersStillExtendBounds()
    {
        var range = new BufferMergeRange(200 * PageSize, 202 * PageSize);
        Assert.False(range.IncludeBuffer(201 * PageSize, 203 * PageSize, 17));
        Assert.False(range.IncludeBuffer(330 * PageSize, 333 * PageSize, 17));
        Assert.Equal(333 * PageSize, range.End);
    }

    [Fact]
    public void ContainedBufferCanConsumeExpansionWithoutGrowingBounds()
    {
        var range = new BufferMergeRange(200 * PageSize, 204 * PageSize);
        Assert.False(range.IncludeBuffer(201 * PageSize, 203 * PageSize, 17));
        Assert.True(range.HasStreamExpansion);
        Assert.False(range.IncludeBuffer(203 * PageSize, 205 * PageSize, 17));
        Assert.Equal(205 * PageSize, range.End);
    }

    [Fact]
    public void RequestRunningPastLargeBufferGrowsByAQuarter()
    {
        const ulong mib = 1UL << 20;
        var range = new BufferMergeRange(0x100_0000_0000 + 63 * mib, 0x100_0000_0000 + 67 * mib);
        Assert.False(range.IncludeBuffer(0x100_0000_0000, 0x100_0000_0000 + 64 * mib, 0));
        Assert.Equal(0x100_0000_0000UL, range.Begin);
        Assert.Equal(0x100_0000_0000 + 67 * mib + 16 * mib, range.End);
    }

    [Fact]
    public void LargeBufferGrowthIsClampedAndSmallBuffersDoNotGrow()
    {
        const ulong mib = 1UL << 20;
        var large = new BufferMergeRange(0x100_0000_0000 + 799 * mib, 0x100_0000_0000 + 803 * mib);
        large.IncludeBuffer(0x100_0000_0000, 0x100_0000_0000 + 800 * mib, 0);
        Assert.Equal(0x100_0000_0000 + 803 * mib + 64 * mib, large.End);

        var small = new BufferMergeRange(200 * PageSize, 400 * PageSize);
        small.IncludeBuffer(100 * PageSize, 300 * PageSize, 0);
        Assert.Equal(400 * PageSize, small.End);
    }

    [Fact]
    public void LargeBufferGrowthKeepsPageAlignment()
    {
        // 8 MiB + 3 pages: a quarter of it is not a whole number of pages.
        var bufferEnd = 0x100_0000_0000 + (8UL << 20) + 3 * PageSize;
        var range = new BufferMergeRange(bufferEnd - PageSize, bufferEnd + PageSize);
        range.IncludeBuffer(0x100_0000_0000, bufferEnd, 0);
        Assert.Equal(0UL, range.End % PageSize);
        Assert.True(range.End > bufferEnd + PageSize);
    }

    [Fact]
    public void RequestRunningBelowLargeBufferGrowsItDownwards()
    {
        const ulong mib = 1UL << 20;
        const ulong baseAddress = 0x100_0000_0000;
        // The guest fills downwards: the request starts 16 KiB below a 512 MiB buffer and ends inside it.
        var range = new BufferMergeRange(baseAddress - 4 * PageSize, baseAddress + PageSize);
        Assert.True(range.IncludeBuffer(baseAddress, baseAddress + 512 * mib, 0));
        Assert.Equal(baseAddress - 4 * PageSize - 64 * mib, range.Begin);
        Assert.Equal(baseAddress + 512 * mib, range.End);
        Assert.Equal(0UL, range.Begin % PageSize);
    }
}
