// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.Libs.Gpu.Vulkan;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.Vulkan;

public sealed class GpuReferenceClockTests
{
    private const ulong Reference = 5_000_000_000;

    [Theory]
    [InlineData(1_000_000L)]
    [InlineData(-1_000_000L)]
    [InlineData(0L)]
    public void ATimestampKeepsItsDistanceToTheCalibration(long nanoseconds)
    {
        const ulong device = 40_000_000_000;
        var value = GpuReferenceClock.Convert(device + (ulong)nanoseconds, device, Reference, 1.0, 64);
        Assert.Equal(nanoseconds * (EndOfPipe.ReferenceClockFrequency / 1e9), (double)(long)(value - Reference), 1.0);
    }

    [Fact]
    public void TheTickPeriodScalesTheDistance()
    {
        var value = GpuReferenceClock.Convert(1_100_000, 100_000, Reference, 10.0, 64);
        Assert.Equal(10_000_000 * (EndOfPipe.ReferenceClockFrequency / 1e9), (double)(value - Reference), 1.0);
    }

    [Fact]
    public void ATimestampThatWrappedInItsValidBitsIsLaterThanTheCalibration()
    {
        const ulong device = (1UL << 36) - 500_000;
        var value = GpuReferenceClock.Convert(500_000, device, Reference, 1.0, 36);
        Assert.Equal(1_000_000 * (EndOfPipe.ReferenceClockFrequency / 1e9), (double)(long)(value - Reference), 1.0);
    }
}
