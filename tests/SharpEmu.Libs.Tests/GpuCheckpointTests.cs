// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.Libs.Gpu.Vulkan;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu;

public sealed class GpuCheckpointTests
{
    [Fact]
    public void MarkerRoundTripsAllArgumentsAndStartsAtOne()
    {
        var ring = new CheckpointRing(4);
        var sequence = ring.Add(RecordedOperation.DrawIndex, 123, 1, 2, 3, 4, 0xFEDCBA9876543210);
        Assert.Equal(1UL, sequence);
        Assert.Equal(sequence, ring.NewestSequence);
        Assert.Equal("seq=1 op=DrawIndex submit=123 args=1,2,3,4,0xFEDCBA9876543210", ring.Describe(sequence));
        Assert.Null(ring.Decode(0));
    }

    [Fact]
    public void ShaderHashesFollowTheirOwnOperation()
    {
        var ring = new CheckpointRing(4);
        var draw = ring.Add(RecordedOperation.DrawIndex, 7, 24576, 1, 0, 0, 0, 0x1111222233334444, 0x5555666677778888);
        var dispatch = ring.Add(RecordedOperation.DispatchDirect, 7, 8, 4, 1, 65, 0x801E18200, cs: 0x123456789ABCDEF0);
        var copy = ring.Add(RecordedOperation.ReadbackCopy, 8, 0, 0, 0, 0, 4096);
        Assert.EndsWith("vs=0x1111222233334444 ps=0x5555666677778888", ring.Describe(draw));
        Assert.Equal("seq=2 op=DispatchDirect submit=7 args=8,4,1,65,0x0000000801E18200 cs=0x123456789ABCDEF0", ring.Describe(dispatch));
        Assert.Equal("seq=3 op=ReadbackCopy submit=8 args=0,0,0,0,0x0000000000001000", ring.Describe(copy));
    }

    [Fact]
    public void WraparoundReportsEvictedMarkers()
    {
        var ring = new CheckpointRing(2);
        var first = ring.Add(RecordedOperation.DispatchDirect, 10, 0, 0, 0, 0, 0);
        var second = ring.Add(RecordedOperation.DrawIndex, 20, 0, 0, 0, 0, 0);
        var third = ring.Add(RecordedOperation.DrawIndexAuto, 30, 0, 0, 0, 0, 0);
        Assert.Null(ring.Decode(first));
        Assert.Equal("seq=1 evicted", ring.Describe(first));
        Assert.Equal(20UL, ring.Decode(second)!.SubmitId);
        Assert.Equal(30UL, ring.Decode(third)!.SubmitId);
    }

    [Fact]
    public void ConcurrentWritersPreserveTheNewestGenerationOfEverySlot()
    {
        var ring = new CheckpointRing(64);
        Parallel.For(0, 10000, value => ring.Add(RecordedOperation.DispatchDirect,
            (ulong)value, (uint)value, 0, 0, 0, (ulong)value, cs: (ulong)value));
        Assert.Equal(10000UL, ring.NewestSequence);
        for (var sequence = ring.NewestSequence - 63; sequence <= ring.NewestSequence; sequence++)
        {
            var entry = ring.Decode(sequence);
            Assert.NotNull(entry);
            Assert.Equal(entry.SubmitId, entry.Arg4);
            Assert.Equal(entry.SubmitId, (ulong)entry.Arg0);
            Assert.Equal(entry.SubmitId, entry.Cs);
        }
    }
}
