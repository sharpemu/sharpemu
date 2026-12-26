// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.Buffers;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.Buffers;

public sealed class PendingRangeTouchesTests
{
    [Fact]
    public void OverlappingAndAdjacentRangesMergeAndGapsStay()
    {
        var touches = new PendingRangeTouches();
        touches.Add([new(0x1000, 0x1000), new(0x2000, 0x1000), new(0x8000, 0x1000)], 5);
        touches.Add([new(0x2800, 0x1800), new(0xA000, 0x1000)], 4);

        Assert.Equal([new(0x1000, 0x3000), new(0x8000, 0x1000), new(0xA000, 0x1000)], touches.Spans.ToArray());
        Assert.Equal(5UL, touches.Tick);
    }

    [Fact]
    public void CoveredRangesOnlyAdvanceTheTick()
    {
        var touches = new PendingRangeTouches();
        touches.Add([new(0x1000, 0x4000)], 1);
        touches.Add([new(0x2000, 0x1000), new(0x4000, 0x1000)], 7);

        Assert.Equal([new(0x1000, 0x4000)], touches.Spans.ToArray());
        Assert.Equal(7UL, touches.Tick);
    }

    [Fact]
    public void ClearingDropsTheRangesAndTheTick()
    {
        var touches = new PendingRangeTouches();
        touches.Add([new(0x1000, 0x1000)], 3);
        touches.Clear();

        Assert.True(touches.IsEmpty);
        Assert.Equal((0UL, 0UL), (touches.Tick, touches.FirstTick));
        touches.Add([new(0x1000, 0x1000)], 4);
        touches.Add([new(0x3000, 0x1000)], 9);
        Assert.Equal((9UL, 4UL), (touches.Tick, touches.FirstTick));
    }

    [Theory]
    [InlineData(0x0, 0x1000, false)]
    [InlineData(0x0, 0x1001, true)]
    [InlineData(0x1FFF, 0x1, true)]
    [InlineData(0x2000, 0x1000, false)]
    [InlineData(0x2000, 0x6001, true)]
    [InlineData(0x8000, 0x10, true)]
    [InlineData(0x9000, 0x1000, false)]
    public void OverlapLooksOnlyInsideTheRanges(ulong address, ulong size, bool expected) =>
        Assert.Equal(expected, PendingRangeTouches.Overlaps([new(0x1000, 0x1000), new(0x8000, 0x1000)], address, size));

    [Fact]
    public void RandomRangesCoverExactlyTheirUnion()
    {
        var random = new System.Random(1);
        var touches = new PendingRangeTouches();
        var expected = new bool[512];
        for (var round = 0; round < 200; round++)
        {
            var spans = new List<GuestSpan>();
            for (var page = random.Next(24); page < expected.Length;)
            {
                var length = Math.Min(random.Next(1, 6), expected.Length - page);
                spans.Add(new GuestSpan((ulong)page, (ulong)length));
                if (round % 20 == 0) touches.Clear();
                page += length + random.Next(60, 200);
            }

            if (round % 20 == 0) Array.Clear(expected);
            foreach (var span in spans) Array.Fill(expected, true, (int)span.Address, (int)span.Size);
            touches.Add(spans.ToArray(), (ulong)round);
            var actual = new bool[expected.Length];
            foreach (var span in touches.Spans) Array.Fill(actual, true, (int)span.Address, (int)span.Size);
            Assert.Equal(expected, actual);
        }
    }
}
