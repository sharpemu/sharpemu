// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Vulkan;
using SharpEmu.Libs.VideoOut;
using Xunit;

namespace SharpEmu.Libs.Tests.VideoOut;

[Collection(SchedulingStateCollection.Name)]
public sealed class SliceArenaCompareTests(HeadlessVulkanFixture fixture) : IClassFixture<HeadlessVulkanFixture>
{
    [Theory]
    [InlineData(1)]
    [InlineData(64)]
    [InlineData(100)]
    [InlineData(8192 + 33)]
    public void AReservationHoldsOnlyTheBytesItWasFilledWith(int size)
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var presenter = new PresenterUnderTest(fixture.Vulkan!);
        var harness = presenter.Harness;
        using var pool = new SliceArenaPool(harness.Vulkan.DeviceInfo, harness.Scheduler);
        var arena = new SliceArena(pool, harness.Vulkan.DeviceInfo.NonCoherentAtomSize);
        var bytes = new byte[size];
        new System.Random(1).NextBytes(bytes);
        foreach (var alignment in new[] { 64UL, 16UL })
        {
            Assert.True(arena.TryReserve((ulong)size, alignment, out var reservation));
            bytes.CopyTo(reservation.Destination);
            Assert.True(reservation.Holds(bytes));
            Assert.False(reservation.Holds(bytes.AsSpan(1)));
            foreach (var at in new[] { 0, size / 3, size / 2, size - 1 })
            {
                bytes[at] ^= 0x10;
                Assert.False(reservation.Holds(bytes));
                bytes[at] ^= 0x10;
            }
        }

        harness.Shutdown();
    }
}
