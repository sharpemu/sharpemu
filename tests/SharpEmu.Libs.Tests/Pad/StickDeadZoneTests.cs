// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Pad;
using Xunit;

namespace SharpEmu.Libs.Tests.Pad;

public sealed class StickDeadZoneTests
{
    [Fact]
    public void RadialDeadZoneIsZeroInsideContinuousOutsideAndFullAtTheEdge()
    {
        const float deadZone = 0.2f;

        Assert.Equal(((short)0, (short)0), StickDeadZone.Apply(4000, -3000, deadZone));

        var (edgeX, edgeY) = StickDeadZone.Apply(6600, 0, deadZone);
        Assert.InRange(edgeX, (short)0, (short)200);
        Assert.Equal(0, edgeY);

        var (x, y) = StickDeadZone.Apply(12000, -16000, deadZone);
        Assert.Equal(-16000.0 / 12000.0, y / (double)x, 2);
        Assert.InRange(Math.Sqrt((x * (double)x) + (y * (double)y)) / short.MaxValue, 0.50, 0.53);

        Assert.Equal((short.MaxValue, (short)0), StickDeadZone.Apply(short.MaxValue, 0, deadZone));
        var (diagonalX, diagonalY) = StickDeadZone.Apply(23170, 23170, deadZone);
        Assert.Equal(diagonalX, diagonalY);
        Assert.InRange(Math.Sqrt(2.0) * diagonalX / short.MaxValue, 0.995, 1.005);
    }
}
