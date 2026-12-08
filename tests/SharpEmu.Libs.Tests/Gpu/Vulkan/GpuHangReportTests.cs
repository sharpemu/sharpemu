// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.Libs.Tests.Gpu.Vulkan;

using SharpEmu.Libs.Gpu.Vulkan;
using Xunit;

public sealed class GpuHangReportTests
{
    [Fact]
    public void MarkerRoundTripsAndNeverEncodesZero()
    {
        Assert.NotEqual((nuint)0, GpuHangReport.EncodeMarker(0));
        Assert.True(GpuHangReport.TryDecodeMarker(GpuHangReport.EncodeMarker(1234), out var sequence));
        Assert.Equal(1234, sequence);
        Assert.False(GpuHangReport.TryDecodeMarker(0, out _));
    }

    [Fact]
    public void AppendedRecordDecodesFromItsMarker()
    {
        var marker = GpuHangReport.Append(GpuHangReport.RecordKind.DrawIndexed, 0xAAAA, 0xBBBB, 7);
        var text = GpuHangReport.Describe(marker);
        Assert.Contains("kind=draw_indexed", text);
        Assert.Contains("vs=0x000000000000AAAA", text);
        Assert.Contains("ps=0x000000000000BBBB", text);

        var dispatch = GpuHangReport.Describe(GpuHangReport.Append(GpuHangReport.RecordKind.Dispatch, 0xCCCC, 0, 9));
        Assert.Contains("cs=0x000000000000CCCC", dispatch);
        Assert.Contains(GpuHangReport.RecentRecords(2), line => line.Contains("kind=dispatch"));
    }

    [Fact]
    public void UnknownMarkerIsReportedNotThrown()
    {
        Assert.Contains("no record", GpuHangReport.Describe(0));
        Assert.Contains("unknown", GpuHangReport.Describe(GpuHangReport.EncodeMarker(long.MaxValue / 2)));
    }
}
