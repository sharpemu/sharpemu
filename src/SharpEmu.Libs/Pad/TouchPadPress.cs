// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Globalization;
using SharpEmu.HLE.Host;
using SDL;
using static SDL.SDL3;

namespace SharpEmu.Libs.Pad;

internal static class TouchPadPress
{
    public static HostTouchPoint? Touch(bool left, bool right) =>
        left ? new HostTouchPoint(true, 0, 0.25f, 0.5f)
        : right ? new HostTouchPoint(true, 0, 0.75f, 0.5f)
        : null;
}

internal enum JoystickSourceKind : byte
{
    None,
    Button,
    Hat,
    AxisAbove,
    AxisBelow,
}

internal readonly record struct JoystickSource(JoystickSourceKind Kind, int Index, int Value)
{
    private const int HalfAxis = 16384;

    public static JoystickSource Parse(string? source)
    {
        if (string.IsNullOrEmpty(source))
        {
            return default;
        }

        if (source[0] == 'b' && TryIndex(source.AsSpan(1), out var button))
        {
            return new JoystickSource(JoystickSourceKind.Button, button, 0);
        }

        if (source[0] == 'h' && source.IndexOf('.') is > 1 and var dot &&
            TryIndex(source.AsSpan(1, dot - 1), out var hat) && TryIndex(source.AsSpan(dot + 1), out var mask) && mask is > 0 and < 16)
        {
            return new JoystickSource(JoystickSourceKind.Hat, hat, mask);
        }

        var inverted = source.EndsWith('~');
        var text = source.AsSpan(0, source.Length - (inverted ? 1 : 0));
        var half = text.Length > 0 && text[0] is '+' or '-' ? text[0] : '\0';
        text = half == '\0' ? text : text[1..];
        if (text.Length < 2 || text[0] != 'a' || !TryIndex(text[1..], out var axis) || (half != '\0' && inverted))
        {
            return default;
        }

        return half switch
        {
            '+' => new JoystickSource(JoystickSourceKind.AxisAbove, axis, HalfAxis),
            '-' => new JoystickSource(JoystickSourceKind.AxisBelow, axis, -HalfAxis),
            _ => new JoystickSource(inverted ? JoystickSourceKind.AxisBelow : JoystickSourceKind.AxisAbove, axis, 0),
        };
    }

    public unsafe bool IsHeld(SDL_Joystick* joystick) => Kind switch
    {
        JoystickSourceKind.Button => (bool)SDL_GetJoystickButton(joystick, Index),
        JoystickSourceKind.Hat => (SDL_GetJoystickHat(joystick, Index) & Value) != 0,
        JoystickSourceKind.AxisAbove => SDL_GetJoystickAxis(joystick, Index) > Value,
        JoystickSourceKind.AxisBelow => SDL_GetJoystickAxis(joystick, Index) < Value,
        _ => false,
    };

    private static bool TryIndex(ReadOnlySpan<char> text, out int value) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);
}

internal readonly record struct TouchPadBindings(JoystickSource Left, JoystickSource Right)
{
    public bool IsBound => Left.Kind != JoystickSourceKind.None || Right.Kind != JoystickSourceKind.None;

    public static TouchPadBindings For(GamepadProfile? profile) =>
        profile is null ? default : new(JoystickSource.Parse(profile.TouchPadLeft), JoystickSource.Parse(profile.TouchPadRight));
}
