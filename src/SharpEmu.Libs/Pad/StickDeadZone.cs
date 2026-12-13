// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.Libs.Pad;

public readonly record struct StickDeadZones(float Left, float Right);

public static class StickDeadZone
{
    public static (short X, short Y) Apply(short x, short y, float deadZone)
    {
        if (deadZone <= 0)
        {
            return (x, y);
        }

        var horizontal = Math.Max(x, (short)-short.MaxValue) / (float)short.MaxValue;
        var vertical = Math.Max(y, (short)-short.MaxValue) / (float)short.MaxValue;
        var magnitude = MathF.Sqrt((horizontal * horizontal) + (vertical * vertical));
        if (magnitude <= deadZone || deadZone >= 1)
        {
            return (0, 0);
        }

        var scale = (magnitude - deadZone) / (1 - deadZone) / magnitude;
        return (ToAxis(horizontal * scale), ToAxis(vertical * scale));
    }

    private static short ToAxis(float value) =>
        (short)MathF.Round(Math.Clamp(value, -1f, 1f) * short.MaxValue);
}
