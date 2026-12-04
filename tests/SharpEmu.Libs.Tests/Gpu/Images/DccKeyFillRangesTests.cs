// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Images;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.Images;

public sealed class DccKeyFillRangesTests
{
    [Fact]
    public void ANewerFillReplacesOnlyThePartItCovers()
    {
        var fills = new DccKeyFillRanges();
        fills.Note(0x1000, 0x3000, 5);
        fills.Note(0x2000, 0x1000, 9);

        Assert.Equal(5, fills.Newest(0x1000, 0x1000));
        Assert.Equal(9, fills.Newest(0x2000, 0x1000));
        Assert.Equal(5, fills.Newest(0x3000, 0x1000));
        Assert.Equal(9, fills.Newest(0x1800, 0x1000));
        Assert.Equal(-1, fills.Newest(0x4000, 0x1000));
        Assert.Equal(3, fills.Count);
    }

    // Surfaces fill the same keys every frame: the records stay one per outstanding range.
    [Fact]
    public void RefillsOfTheSameKeysKeepOneRecordEach()
    {
        var fills = new DccKeyFillRanges();
        for (var frame = 0; frame < 1000; frame++)
        {
            fills.Note(0x1000, 0x1000, frame);
            fills.Note(0x8000, 0x2000, frame);
        }

        Assert.Equal(2, fills.Count);
        Assert.Equal(999, fills.Newest(0x8800, 4));
    }

    [Fact]
    public void RefillOfASplitRangeChangesOnlyItsSequence()
    {
        var fills = new DccKeyFillRanges();
        fills.Note(0x1800, 0x3000, 1);
        fills.Forget(0x2000, 0x1000);
        fills.Note(0x3000, 0x1800, 2);

        Assert.Equal(1, fills.Newest(0x1800, 1));
        Assert.Equal(-1, fills.Newest(0x2000, 1));
        Assert.Equal(2, fills.Newest(0x47ff, 1));
        Assert.False(fills.MayTouchPages(0x2000, 1));
        Assert.True(fills.MayTouchPages(0x4fff, 1));
        fills.Forget(0x3000, 0x1800);
        Assert.False(fills.MayTouchPages(0x4000, 1));
    }

    [Fact]
    public void ForgetKeepsThePartsOfARecordOutsideTheRange()
    {
        var fills = new DccKeyFillRanges();
        fills.Note(0x1000, 0x3000, 5);
        fills.Forget(0x2000, 0x1000);
        Assert.Equal(-1, fills.Newest(0x2000, 0x1000));
        Assert.Equal(5, fills.Newest(0x1000, 0x1000));
        Assert.Equal(5, fills.Newest(0x3000, 0x1000));

        fills.Forget(0x0, 0x1800);
        fills.Forget(0x3800, 0x10000);
        Assert.Equal(-1, fills.Newest(0x1000, 0x800));
        Assert.Equal(5, fills.Newest(0x1800, 4));
        Assert.Equal(5, fills.Newest(0x37FC, 4));
        Assert.Equal(-1, fills.Newest(0x3800, 0x800));
        Assert.Equal(2, fills.Count);
    }

    // A CPU write checks the pages of the live records without the lock. A consumed or unmapped record's pages leave that
    // check, so fills over ever new memory leave nothing behind; a record across two pages keeps the page it still holds.
    [Fact]
    public void PagesFollowTheLiveRecords()
    {
        var fills = new DccKeyFillRanges();
        for (var round = 0UL; round < 1000; round++)
        {
            var address = 0x10_0000 + round * 0x2000;
            fills.Note(address + 0x80, 0x100, (long)round);
            Assert.True(fills.MayTouchPages(address + 0xFFC, 4));
            Assert.False(fills.MayTouchPages(address + 0x1000, 4));
            Assert.Equal(1, fills.PageRangeCount);
            fills.Forget(address, 0x1000);
            Assert.False(fills.MayTouchPages(address, 0x1000));
        }

        Assert.Equal(0, fills.Count);
        Assert.Equal(0, fills.PageRangeCount);
        fills.Note(0x1F80, 0x100, 1);
        fills.Forget(0x1F80, 0x80);
        Assert.False(fills.MayTouchPages(0x1000, 0x1000));
        Assert.True(fills.MayTouchPages(0x2000, 4));
    }
}
