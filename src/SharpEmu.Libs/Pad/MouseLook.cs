// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Diagnostics;
using SharpEmu.Logging;

namespace SharpEmu.Libs.Pad;

public struct MouseStick
{
    public const float FullDeflectionCountsPerSecond = 2000f;
    public const float SmoothingSeconds = 0.010f;
    public const float SaturationHeadroom = 1.25f;
    public const float MinimumDeflection = 0.02f;
    public const int GuestDeadZoneEdge = PadExports.ReportedStickDeadZone + 1;
    private const int FullRadius = 128;

    private float _fastX;
    private float _fastY;
    private float _slowX;
    private float _slowY;
    private long _updatedAt;

    public void AddMotion(float countsX, float countsY, float sensitivity, long timestamp)
    {
        var elapsed = SmoothingIntervals(timestamp);
        var decay = MathF.Exp(-elapsed);
        _slowX = (_slowX + _fastX * elapsed) * decay;
        _slowY = (_slowY + _fastY * elapsed) * decay;
        _fastX *= decay;
        _fastY *= decay;
        _updatedAt = Math.Max(_updatedAt, timestamp);

        var scale = sensitivity / (FullDeflectionCountsPerSecond * SmoothingSeconds);
        _fastX += countsX * scale;
        _fastY += countsY * scale;
        Limit(ref _fastX, ref _fastY);
        Limit(ref _slowX, ref _slowY);
    }

    public readonly (byte X, byte Y) Stick(long timestamp)
    {
        var elapsed = SmoothingIntervals(timestamp);
        var decay = MathF.Exp(-elapsed);
        var x = (_slowX + _fastX * elapsed) * decay;
        var y = (_slowY + _fastY * elapsed) * decay;
        var magnitude = MathF.Sqrt((x * x) + (y * y));
        if (magnitude < MinimumDeflection)
        {
            return (128, 128);
        }

        var radius = GuestDeadZoneEdge + ((FullRadius - GuestDeadZoneEdge) * MathF.Min(magnitude, 1f));
        return (ToAxis(x / magnitude * radius), ToAxis(y / magnitude * radius));
    }

    public void Reset() => this = default;

    private readonly float SmoothingIntervals(long timestamp) =>
        _updatedAt == 0 ? 0f : Math.Max(0, timestamp - _updatedAt) / (float)Stopwatch.Frequency / SmoothingSeconds;

    private static void Limit(ref float x, ref float y)
    {
        var magnitude = MathF.Sqrt((x * x) + (y * y));
        if (magnitude > SaturationHeadroom)
        {
            x *= SaturationHeadroom / magnitude;
            y *= SaturationHeadroom / magnitude;
        }
    }

    private static byte ToAxis(float offset) => (byte)Math.Clamp((int)MathF.Round(128 + offset), 0, 255);
}

public static class MouseLook
{
    private static readonly SharpEmuLogger Log = SharpEmuLog.For("Pad");
    private static readonly object Gate = new();
    private static MouseStick _stick;
    private static bool _captured;
    private static float _sensitivity = 1f;
    private static bool _invertY;

    public static bool Enabled { get; private set; }

    internal static void Configure(InputSettings settings)
    {
        lock (Gate)
        {
            Enabled = settings.ImmersiveMouse;
            _sensitivity = settings.MouseSensitivity / 100f;
            _invertY = settings.InvertMouseY;
            _captured &= settings.ImmersiveMouse;
            _stick.Reset();
        }
    }

    internal static void Announce(InputSettings settings)
    {
        if (settings.ImmersiveMouse)
        {
            Log.Info(
                $"Immersive keyboard and mouse: the mouse moves the right stick at {settings.MouseSensitivity} % sensitivity while the game window has focus; open the system menu (F3) or switch windows to free the cursor.");
        }
    }

    internal static void SetCaptured(bool captured)
    {
        lock (Gate)
        {
            _captured = captured && Enabled;
            _stick.Reset();
        }
    }

    internal static void AddMotion(float countsX, float countsY, long timestamp)
    {
        lock (Gate)
        {
            if (_captured)
            {
                _stick.AddMotion(countsX, _invertY ? -countsY : countsY, _sensitivity, timestamp);
            }
        }
    }

    internal static bool TryRead(long timestamp, out byte x, out byte y)
    {
        lock (Gate)
        {
            (x, y) = _captured ? _stick.Stick(timestamp) : ((byte)128, (byte)128);
        }

        return x != 128 || y != 128;
    }
}
