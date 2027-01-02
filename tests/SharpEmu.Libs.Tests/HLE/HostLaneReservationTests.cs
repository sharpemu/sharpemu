// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Numerics;
using SharpEmu.HLE.Host;
using Xunit;

namespace SharpEmu.Libs.Tests.HLE;

public sealed class HostLaneReservationTests
{
    [Fact]
    public void TheReservedCoreAndTheGuestLanesSplitTheMachine()
    {
        if (!HostLaneReservation.Active)
        {
            Assert.Equal(0ul, HostLaneReservation.GuestMask);
            return;
        }

        var lanes = Environment.ProcessorCount;
        var all = lanes == 64 ? ulong.MaxValue : (1UL << lanes) - 1;
        Assert.Equal(0ul, HostLaneReservation.ReservedMask & HostLaneReservation.GuestMask);
        Assert.Equal(0ul, HostLaneReservation.FrontEndMask & HostLaneReservation.GuestMask);
        Assert.Equal(0ul, HostLaneReservation.ReservedMask & HostLaneReservation.FrontEndMask);
        Assert.Equal(all, HostLaneReservation.ReservedMask | HostLaneReservation.FrontEndMask | HostLaneReservation.GuestMask);
        Assert.InRange(BitOperations.PopCount(HostLaneReservation.ReservedMask), 1, 2);
        Assert.InRange(BitOperations.PopCount(HostLaneReservation.FrontEndMask), lanes >= 12 ? 1 : 0, 2);
    }

    // With 8 lanes the front end has no core of its own, and with 12 the workers need it more.
    [Theory]
    [InlineData(0x3Ful, 0ul, 0x3Ful)]
    [InlineData(0xFFul, 0x300ul, 0x3FFul)]
    [InlineData(0xFFFul, 0x3000ul, 0xFFFul)]
    [InlineData(0xFFFFFFFul, 0x30000000ul, 0xFFFFFFFul)]
    public void TheWorkersStayOffTheFrontEndsCoreWhereEnoughLanesAreLeft(ulong guest, ulong front, ulong workers) =>
        Assert.Equal(workers, HostLaneReservation.WorkerLanes(guest, front));
}
