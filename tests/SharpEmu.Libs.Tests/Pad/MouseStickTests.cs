// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Diagnostics;
using SharpEmu.Libs.Pad;
using Xunit;

namespace SharpEmu.Libs.Tests.Pad;

public sealed class MouseStickTests
{
    private const int MotionMilliseconds = 100;

    [Fact]
    public void MouseSpeedSetsTheRightStickPastTheGuestDeadZoneAndItReturnsToCentreWhenTheMouseStops()
    {
        var start = Stopwatch.Frequency;
        var still = new MouseStick();
        Assert.Equal(((byte)128, (byte)128), still.Stick(start + Milliseconds(MotionMilliseconds)));

        var slow = Move(start, deflection: 0.1f);
        var faster = Move(start, deflection: 0.4f);
        var flick = Move(start, deflection: 3f);
        var end = start + Milliseconds(MotionMilliseconds);

        var slowX = slow.Stick(end).X - 128;
        var fasterX = faster.Stick(end).X - 128;
        Assert.InRange(slowX, ExpectedOffset(0.1f) - 2, ExpectedOffset(0.1f) + 2);
        Assert.InRange(fasterX, ExpectedOffset(0.4f) - 2, ExpectedOffset(0.4f) + 2);
        Assert.True(slowX > PadExports.ReportedStickDeadZone);
        Assert.Equal((byte)128, slow.Stick(end).Y);
        Assert.Equal((byte)255, flick.Stick(end).X);

        var easing = flick.Stick(end + Milliseconds(30)).X;
        Assert.InRange(easing, 129, 254);
        Assert.Equal(((byte)128, (byte)128), flick.Stick(end + Milliseconds(MotionMilliseconds)));
    }

    private static MouseStick Move(long start, float deflection)
    {
        var stick = new MouseStick();
        var countsPerMillisecond = deflection * MouseStick.FullDeflectionCountsPerSecond / 1000f;
        for (var millisecond = 1; millisecond <= MotionMilliseconds; millisecond++)
        {
            stick.AddMotion(countsPerMillisecond, 0, 1f, start + Milliseconds(millisecond));
        }

        return stick;
    }

    private static int ExpectedOffset(float deflection) =>
        (int)MathF.Round(MouseStick.GuestDeadZoneEdge + ((128 - MouseStick.GuestDeadZoneEdge) * deflection));

    private static long Milliseconds(int milliseconds) => milliseconds * Stopwatch.Frequency / 1000;
}
