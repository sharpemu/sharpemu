// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.Host;

namespace SharpEmu.Libs.Pad;

internal readonly record struct KeyboardPadState(
    uint Buttons,
    byte LeftX,
    byte LeftY,
    byte RightX,
    byte RightY,
    byte L2,
    byte R2,
    HostTouchPoint? Touch)
{
    public static KeyboardPadState Released { get; } = new(0, 128, 128, 128, 128, 0, 0, null);
}

public sealed class KeyboardLayout
{
    public const int NumpadEnterKey = 0x0E;

    public static IReadOnlyList<int> ReservedKeys { get; } = [0x70, 0x71, 0x72, 0x74, 0x79, 0x7A, 0x7B];

    public static IReadOnlyDictionary<string, int[]> DefaultKeys { get; } = new Dictionary<string, int[]>(StringComparer.Ordinal)
    {
        ["a"] = [0x5A, 0x0D],
        ["b"] = [0x58, 0x1B],
        ["x"] = [0x43],
        ["y"] = [0x56],
        ["leftshoulder"] = [0x51],
        ["rightshoulder"] = [0x45],
        ["lefttrigger"] = [0x52],
        ["righttrigger"] = [0x46],
        ["leftstick"] = [],
        ["rightstick"] = [],
        ["start"] = [0x09, 0x08],
        ["back"] = [],
        ["touchpad-left"] = [0x54],
        ["touchpad-right"] = [0x59],
        ["dpup"] = [0x26],
        ["dpdown"] = [0x28],
        ["dpleft"] = [0x25],
        ["dpright"] = [0x27],
        ["-leftx"] = [0x41],
        ["+leftx"] = [0x44],
        ["-lefty"] = [0x57],
        ["+lefty"] = [0x53],
        ["-rightx"] = [0x4A],
        ["+rightx"] = [0x4C],
        ["-righty"] = [0x49],
        ["+righty"] = [0x4B],
    };

    private static readonly (string Element, uint Button)[] ButtonElements =
    [
        ("dpleft", OrbisPadButton.Left),
        ("dpright", OrbisPadButton.Right),
        ("dpup", OrbisPadButton.Up),
        ("dpdown", OrbisPadButton.Down),
        ("a", OrbisPadButton.Cross),
        ("b", OrbisPadButton.Circle),
        ("x", OrbisPadButton.Square),
        ("y", OrbisPadButton.Triangle),
        ("leftshoulder", OrbisPadButton.L1),
        ("rightshoulder", OrbisPadButton.R1),
        ("lefttrigger", OrbisPadButton.L2),
        ("righttrigger", OrbisPadButton.R2),
        ("leftstick", OrbisPadButton.L3),
        ("rightstick", OrbisPadButton.R3),
        ("start", OrbisPadButton.Options),
        ("back", OrbisPadButton.Share),
        ("touchpad-left", OrbisPadButton.TouchPad),
        ("touchpad-right", OrbisPadButton.TouchPad),
    ];

    private static KeyboardLayout? _current;

    private readonly (uint Button, int[] Keys)[] _buttons;
    private readonly int[] _leftNegativeX;
    private readonly int[] _leftPositiveX;
    private readonly int[] _leftNegativeY;
    private readonly int[] _leftPositiveY;
    private readonly int[] _rightNegativeX;
    private readonly int[] _rightPositiveX;
    private readonly int[] _rightNegativeY;
    private readonly int[] _rightPositiveY;
    private readonly int[] _leftTrigger;
    private readonly int[] _rightTrigger;
    private readonly int[] _touchLeft;
    private readonly int[] _touchRight;

    public KeyboardLayout(IReadOnlyDictionary<string, int[]>? keys)
    {
        IsDefault = keys is null;
        int[] KeysOf(string element) =>
            keys is not null && keys.TryGetValue(element, out var bound) ? bound : DefaultKeys[element];

        _buttons = Array.ConvertAll(ButtonElements, entry => (entry.Button, KeysOf(entry.Element)));
        _leftNegativeX = KeysOf("-leftx");
        _leftPositiveX = KeysOf("+leftx");
        _leftNegativeY = KeysOf("-lefty");
        _leftPositiveY = KeysOf("+lefty");
        _rightNegativeX = KeysOf("-rightx");
        _rightPositiveX = KeysOf("+rightx");
        _rightNegativeY = KeysOf("-righty");
        _rightPositiveY = KeysOf("+righty");
        _leftTrigger = KeysOf("lefttrigger");
        _rightTrigger = KeysOf("righttrigger");
        _touchLeft = KeysOf("touchpad-left");
        _touchRight = KeysOf("touchpad-right");
    }

    public static KeyboardLayout Current => _current ??= new KeyboardLayout(InputSettings.FromEnvironment().Keyboard);

    public bool IsDefault { get; }

    internal KeyboardPadState Read(IHostInput input)
    {
        uint buttons = 0;
        foreach (var (button, keys) in _buttons)
        {
            if (AnyDown(input, keys))
            {
                buttons |= button;
            }
        }

        HostTouchPoint? touch = AnyDown(input, _touchLeft) ? new HostTouchPoint(true, 0, 0.25f, 0.5f)
            : AnyDown(input, _touchRight) ? new HostTouchPoint(true, 0, 0.75f, 0.5f)
            : null;
        return new KeyboardPadState(
            buttons,
            Axis(input, _leftNegativeX, _leftPositiveX),
            Axis(input, _leftNegativeY, _leftPositiveY),
            Axis(input, _rightNegativeX, _rightPositiveX),
            Axis(input, _rightNegativeY, _rightPositiveY),
            AnyDown(input, _leftTrigger) ? (byte)255 : (byte)0,
            AnyDown(input, _rightTrigger) ? (byte)255 : (byte)0,
            touch);
    }

    private static byte Axis(IHostInput input, int[] negativeKeys, int[] positiveKeys)
    {
        var negative = AnyDown(input, negativeKeys);
        var positive = AnyDown(input, positiveKeys);
        return negative == positive ? (byte)128 : negative ? (byte)0 : (byte)255;
    }

    private static bool AnyDown(IHostInput input, int[] keys)
    {
        foreach (var key in keys)
        {
            if (input.IsKeyDown(key))
            {
                return true;
            }
        }

        return false;
    }
}
