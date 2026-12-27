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
        // The first buffer ends inside the request, so the range doubles it: 2 pages past the end.
        Assert.Equal(14 * PageSize, range.End);
        Assert.False(range.HasStreamExpansion);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ThresholdCrossingKeepsCurrentGrowthDirection(bool growsLeft)
    {
        var range = new BufferMergeRange(200 * PageSize, 202 * PageSize);
        Assert.Equal(growsLeft, range.IncludeBuffer(
            (growsLeft ? 199UL : 200UL) * PageSize,
            (growsLeft ? 202UL : 203UL) * PageSize, 17));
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
        Assert.False(range.IncludeBuffer(200 * PageSize, 203 * PageSize, 17));
        Assert.False(range.IncludeBuffer(331 * PageSize, 333 * PageSize, 17));
        Assert.Equal(333 * PageSize, range.End);
    }

    [Fact]
    public void ContainedBufferCanConsumeExpansionWithoutGrowingBounds()
    {
        var range = new BufferMergeRange(200 * PageSize, 204 * PageSize);
        Assert.False(range.IncludeBuffer(201 * PageSize, 203 * PageSize, 17));
        Assert.True(range.HasStreamExpansion);
        Assert.False(range.IncludeBuffer(204 * PageSize, 205 * PageSize, 17));
        Assert.Equal(205 * PageSize, range.End);
    }

    private const ulong Base = 0x40_0000_0000;

    [Fact]
    public void RequestRunningPastBufferDoublesItUpwards()
    {
        // The existing buffer is 100 pages; the request starts inside it and runs 4 pages past.
        var range = new BufferMergeRange(Base + 99 * PageSize, Base + 104 * PageSize);
        Assert.False(range.IncludeBuffer(Base, Base + 100 * PageSize, 0));
        Assert.Equal(Base, range.Begin);
        Assert.Equal(Base + 204 * PageSize, range.End);
    }

    [Fact]
    public void RequestRunningBelowBufferDoublesItDownwards()
    {
        var range = new BufferMergeRange(Base - 4 * PageSize, Base + PageSize);
        Assert.True(range.IncludeBuffer(Base, Base + 100 * PageSize, 0));
        Assert.Equal(Base - 104 * PageSize, range.Begin);
        Assert.Equal(Base + 100 * PageSize, range.End);
    }

    [Fact]
    public void SmallBuffersGrowToo()
    {
        var range = new BufferMergeRange(Base + 3 * PageSize, Base + 5 * PageSize);
        range.IncludeBuffer(Base, Base + 4 * PageSize, 0);
        Assert.Equal(Base + 9 * PageSize, range.End);
    }

    [Fact]
    public void GrowthIsClampedByMappingEnd()
    {
        var range = new BufferMergeRange(Base + 99 * PageSize, Base + 104 * PageSize, Base, Base + 150 * PageSize);
        range.IncludeBuffer(Base, Base + 100 * PageSize, 0);
        Assert.Equal(Base + 150 * PageSize, range.End);
    }

    [Fact]
    public void GrowthIsClampedByMappingBegin()
    {
        var range = new BufferMergeRange(Base - 4 * PageSize, Base + PageSize, Base - 20 * PageSize, Base + 200 * PageSize);
        Assert.True(range.IncludeBuffer(Base, Base + 100 * PageSize, 0));
        Assert.Equal(Base - 20 * PageSize, range.Begin);
    }

    [Fact]
    public void RequestFillingTheMappingDoesNotGrow()
    {
        var range = new BufferMergeRange(Base + 99 * PageSize, Base + 104 * PageSize, Base, Base + 104 * PageSize);
        range.IncludeBuffer(Base, Base + 100 * PageSize, 0);
        Assert.Equal(Base + 104 * PageSize, range.End);

        var down = new BufferMergeRange(Base - 4 * PageSize, Base + PageSize, Base - 4 * PageSize, Base + 200 * PageSize);
        Assert.False(down.IncludeBuffer(Base, Base + 100 * PageSize, 0));
        Assert.Equal(Base - 4 * PageSize, down.Begin);
    }

    [Fact]
    public void UnknownBoundsFallBackToAddressSpaceLimits()
    {
        var up = new BufferMergeRange(PageOwnerTable.AddressSpaceSize - 3 * PageSize, PageOwnerTable.AddressSpaceSize - PageSize);
        up.IncludeBuffer(PageOwnerTable.AddressSpaceSize - 100 * PageSize, PageOwnerTable.AddressSpaceSize - 2 * PageSize, 0);
        Assert.Equal(PageOwnerTable.AddressSpaceSize, up.End);

        var down = new BufferMergeRange(10 * PageSize, 13 * PageSize);
        Assert.True(down.IncludeBuffer(12 * PageSize, 100 * PageSize, 0));
        Assert.Equal(2 * PageSize, down.Begin);
    }

    [Fact]
    public void OnlyTheFirstBufferOfARangeGrows()
    {
        var range = new BufferMergeRange(Base + 99 * PageSize, Base + 304 * PageSize);
        range.IncludeBuffer(Base, Base + 100 * PageSize, 0);
        Assert.Equal(Base + 404 * PageSize, range.End);
        // A second buffer the range runs past does not compound the growth.
        Assert.False(range.IncludeBuffer(Base + 300 * PageSize, Base + 410 * PageSize, 0));
        Assert.Equal(Base, range.Begin);
        Assert.Equal(Base + 410 * PageSize, range.End);
    }
    [Fact]
    public void GrowthKeepsPageAlignment()
    {
        // A buffer of 3 pages plus 5 bytes: its size is not a whole number of pages.
        var bufferEnd = Base + 3 * PageSize + 5;
        var range = new BufferMergeRange(Base + 2 * PageSize, Base + 4 * PageSize);
        range.IncludeBuffer(Base, bufferEnd, 0);
        Assert.Equal(0UL, range.End % PageSize);
        Assert.Equal(Base + 7 * PageSize, range.End);

        var down = new BufferMergeRange(Base - PageSize, Base + PageSize);
        down.IncludeBuffer(Base, bufferEnd, 0);
        Assert.Equal(0UL, down.Begin % PageSize);
        Assert.Equal(Base - 4 * PageSize, down.Begin);
    }


    // A buffer that already has the large size is not grown at all: a request that runs past it is trimmed out of it.
    [Fact]
    public void ABufferAtTheSizeLimitDoesNotGrow()
    {
        const ulong begin = 0x2_0000_0000;
        const ulong size = 0xCB144000;
        var range = new BufferMergeRange(begin + size - PageSize, begin + size + PageSize, begin, begin + 0x4_0000_0000)
        {
            SizeLimit = BufferMergeRange.LargeBufferSize,
        };

        range.IncludeBuffer(begin, begin + size, 0);

        Assert.Equal(begin, range.Begin);
        Assert.Equal(begin + size + PageSize, range.End);
    }

    [Fact]
    public void GrowthStopsAtTheSizeLimit()
    {
        var limit = 10 * PageSize;
        var range = new BufferMergeRange(100 * PageSize, 106 * PageSize) { SizeLimit = limit };

        range.IncludeBuffer(98 * PageSize, 103 * PageSize, 0);

        Assert.Equal(98 * PageSize, range.Begin);
        Assert.Equal(98 * PageSize + limit, range.End);
    }

    [Fact]
    public void GrowthStopsBeforeANeighbouringLargeBuffer()
    {
        var range = new BufferMergeRange(100 * PageSize, 106 * PageSize) { NeighborCeiling = 108 * PageSize, NeighborFloor = 99 * PageSize };

        Assert.False(range.IncludeBuffer(98 * PageSize, 103 * PageSize, 0));
        Assert.Equal(98 * PageSize, range.Begin);
        Assert.Equal(108 * PageSize, range.End);

        var prepending = new BufferMergeRange(100 * PageSize, 106 * PageSize) { NeighborFloor = 99 * PageSize };
        Assert.True(prepending.IncludeBuffer(103 * PageSize, 108 * PageSize, 0));
        Assert.Equal(99 * PageSize, prepending.Begin);
    }

    private const ulong MiB = 1UL << 20;

    // What growth reserves is allocated in device memory and bound to nothing the guest asked for.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ABufferThatGrowsInPlaceGrowsByABoundedStep(bool growsLeft)
    {
        const ulong size = 480 * MiB;
        var range = growsLeft
            ? new BufferMergeRange(Base - MiB, Base + PageSize) { InPlaceSize = 256 * MiB }
            : new BufferMergeRange(Base + size - PageSize, Base + size + MiB) { InPlaceSize = 256 * MiB };
        Assert.Equal(growsLeft, range.IncludeBuffer(Base, Base + size, 0));
        Assert.Equal(growsLeft ? Base - 33 * MiB : Base, range.Begin);
        Assert.Equal(growsLeft ? Base + size : Base + size + 33 * MiB, range.End);
    }

    // A region of 1 GiB filled in chunks of 64 KiB, upwards. A standalone buffer stays allocated until the GPU is done with
    // the copy out of it, so the sizes of the replaced ones add up: at most to twice the size where growth stops copying.
    [Theory]
    [InlineData(ulong.MaxValue, 16, 2048)]
    [InlineData(256 * MiB, 40, 512)]
    public void AFillReplacesFewStandaloneBytes(ulong inPlaceSize, int maximumRecreations, ulong maximumReplacedMib)
    {
        const ulong chunk = 64 * 1024;
        var (begin, end, recreations, replaced) = (Base, Base + chunk, 0, 0UL);
        for (var at = Base; at < Base + 1024 * MiB; at += chunk)
        {
            // Each request starts in the bytes before it, as an unaligned chunk does.
            if (at + chunk <= end) continue;
            replaced += end - begin < inPlaceSize ? end - begin : 0;
            var range = new BufferMergeRange(at - PageSize, at + chunk) { InPlaceSize = inPlaceSize };
            range.IncludeBuffer(begin, end, 0);
            (begin, end) = (range.Begin, range.End);
            recreations++;
        }

        Assert.InRange(recreations, 1, maximumRecreations);
        Assert.InRange(replaced, 0UL, maximumReplacedMib * MiB);
    }

    // Every recreation adds one to the stream score, so a long fill reaches the stream expansion. It stays in the
    // mapping as growth does: a range that leaves it no longer fits the mapping's sparse arena.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AFillAcrossTheStreamExpansionStaysInsideTheMapping(bool downwards)
    {
        const ulong chunk = 64 * 1024, mapping = 1024 * MiB;
        var mappingEnd = Base + mapping;
        var (begin, end, score, expansions) = downwards ? (mappingEnd - chunk, mappingEnd, 0, 0) : (Base, Base + chunk, 0, 0);
        for (var filled = chunk; filled < mapping; filled += chunk)
        {
            var at = downwards ? mappingEnd - filled - chunk : Base + filled;
            if (at >= begin && at + chunk <= end) continue;
            var range = downwards
                ? new BufferMergeRange(at, at + chunk + PageSize, Base, mappingEnd) { InPlaceSize = 256 * MiB }
                : new BufferMergeRange(at - PageSize, at + chunk, Base, mappingEnd) { InPlaceSize = 256 * MiB };
            range.IncludeBuffer(begin, end, score);
            (begin, end) = (range.Begin, range.End);
            score = range.HasStreamExpansion ? 0 : score + 1;
            expansions += range.HasStreamExpansion ? 1 : 0;
            Assert.InRange(begin, Base, mappingEnd);
            Assert.InRange(end, Base, mappingEnd);
        }

        Assert.True(expansions > 0);
    }
}
