// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Globalization;
using Avalonia.Input;
using SharpEmu.HLE.Host;
using SharpEmu.Libs.Pad;

namespace SharpEmu.GUI;

public enum ControllerInputKind
{
    Button,
    Trigger,
    StickX,
    StickY,
    Key,
}

public enum ControllerInputGroup
{
    Buttons,
    DPad,
    Sticks,
}

public sealed record ControllerInput(
    string Element,
    string? LabelKey,
    string? LabelText,
    ControllerInputKind Kind,
    ControllerInputGroup Group,
    HostGamepadButtons Button = HostGamepadButtons.None)
{
    public string Label => LabelKey is null ? LabelText ?? Element : Localization.Instance.Get(LabelKey);

    public double Level(in HostGamepadState state) => Element switch
    {
        "lefttrigger" => state.LeftTrigger / 255.0,
        "righttrigger" => state.RightTrigger / 255.0,
        "leftx" => state.LeftX / 255.0,
        "lefty" => state.LeftY / 255.0,
        "rightx" => state.RightX / 255.0,
        "righty" => state.RightY / 255.0,
        _ => (state.Buttons & Button) != 0 ? 1 : 0,
    };
}

public sealed class HoldToStop(long holdMilliseconds)
{
    private bool _armed;
    private long _heldSince = -1;

    public double Progress { get; private set; }

    public bool Update(bool held, long now)
    {
        if (!held)
        {
            _armed = true;
            _heldSince = -1;
            Progress = 0;
            return false;
        }

        if (!_armed)
        {
            return false;
        }

        if (_heldSince < 0)
        {
            _heldSince = now;
        }

        Progress = Math.Min(1, (now - _heldSince) / (double)holdMilliseconds);
        return Progress >= 1;
    }
}

public static class ControllerMapping
{
    private const int AxisThreshold = 16384;
    private const string TouchPadLeft = "touchpad-left";
    private const string TouchPadRight = "touchpad-right";

    public static IReadOnlyList<ControllerInput> ControllerInputs { get; } =
    [
        new("a", "Options.Controllers.Input.Cross", null, ControllerInputKind.Button, ControllerInputGroup.Buttons, HostGamepadButtons.Cross),
        new("b", "Options.Controllers.Input.Circle", null, ControllerInputKind.Button, ControllerInputGroup.Buttons, HostGamepadButtons.Circle),
        new("x", "Options.Controllers.Input.Square", null, ControllerInputKind.Button, ControllerInputGroup.Buttons, HostGamepadButtons.Square),
        new("y", "Options.Controllers.Input.Triangle", null, ControllerInputKind.Button, ControllerInputGroup.Buttons, HostGamepadButtons.Triangle),
        new("leftshoulder", null, "L1", ControllerInputKind.Button, ControllerInputGroup.Buttons, HostGamepadButtons.L1),
        new("rightshoulder", null, "R1", ControllerInputKind.Button, ControllerInputGroup.Buttons, HostGamepadButtons.R1),
        new("leftstick", null, "L3", ControllerInputKind.Button, ControllerInputGroup.Buttons, HostGamepadButtons.L3),
        new("rightstick", null, "R3", ControllerInputKind.Button, ControllerInputGroup.Buttons, HostGamepadButtons.R3),
        new("start", "Options.Controllers.Input.Options", null, ControllerInputKind.Button, ControllerInputGroup.Buttons, HostGamepadButtons.Options),
        new("back", "Options.Controllers.Input.Create", null, ControllerInputKind.Button, ControllerInputGroup.Buttons, HostGamepadButtons.Create),
        new("touchpad", "Options.Controllers.Input.TouchPad", null, ControllerInputKind.Button, ControllerInputGroup.Buttons, HostGamepadButtons.TouchPad),
        new(TouchPadLeft, "Options.Controllers.Input.TouchPadLeft", null, ControllerInputKind.Button, ControllerInputGroup.Buttons, HostGamepadButtons.TouchPadLeft),
        new(TouchPadRight, "Options.Controllers.Input.TouchPadRight", null, ControllerInputKind.Button, ControllerInputGroup.Buttons, HostGamepadButtons.TouchPadRight),
        new("guide","Options.Controllers.Input.Ps", null, ControllerInputKind.Button, ControllerInputGroup.Buttons, HostGamepadButtons.Ps),
        new("misc1", "Options.Controllers.Input.Mute", null, ControllerInputKind.Button, ControllerInputGroup.Buttons, HostGamepadButtons.Mic),
        new("dpup", "Options.Controllers.Input.Up", null, ControllerInputKind.Button, ControllerInputGroup.DPad, HostGamepadButtons.Up),
        new("dpdown", "Options.Controllers.Input.Down", null, ControllerInputKind.Button, ControllerInputGroup.DPad, HostGamepadButtons.Down),
        new("dpleft", "Options.Controllers.Input.Left", null, ControllerInputKind.Button, ControllerInputGroup.DPad, HostGamepadButtons.Left),
        new("dpright", "Options.Controllers.Input.Right", null, ControllerInputKind.Button, ControllerInputGroup.DPad, HostGamepadButtons.Right),
        new("leftx", "Options.Controllers.Input.LeftX", null, ControllerInputKind.StickX, ControllerInputGroup.Sticks),
        new("lefty", "Options.Controllers.Input.LeftY", null, ControllerInputKind.StickY, ControllerInputGroup.Sticks),
        new("rightx", "Options.Controllers.Input.RightX", null, ControllerInputKind.StickX, ControllerInputGroup.Sticks),
        new("righty", "Options.Controllers.Input.RightY", null, ControllerInputKind.StickY, ControllerInputGroup.Sticks),
        new("lefttrigger", null, "L2", ControllerInputKind.Trigger, ControllerInputGroup.Sticks),
        new("righttrigger", null, "R2", ControllerInputKind.Trigger, ControllerInputGroup.Sticks),
    ];

    public static IReadOnlyList<ControllerInput> KeyboardInputs { get; } =
    [
        new("a", "Options.Controllers.Input.Cross", null, ControllerInputKind.Key, ControllerInputGroup.Buttons, HostGamepadButtons.Cross),
        new("b", "Options.Controllers.Input.Circle", null, ControllerInputKind.Key, ControllerInputGroup.Buttons, HostGamepadButtons.Circle),
        new("x", "Options.Controllers.Input.Square", null, ControllerInputKind.Key, ControllerInputGroup.Buttons, HostGamepadButtons.Square),
        new("y", "Options.Controllers.Input.Triangle", null, ControllerInputKind.Key, ControllerInputGroup.Buttons, HostGamepadButtons.Triangle),
        new("leftshoulder", null, "L1", ControllerInputKind.Key, ControllerInputGroup.Buttons, HostGamepadButtons.L1),
        new("rightshoulder", null, "R1", ControllerInputKind.Key, ControllerInputGroup.Buttons, HostGamepadButtons.R1),
        new("lefttrigger", null, "L2", ControllerInputKind.Key, ControllerInputGroup.Buttons, HostGamepadButtons.L2),
        new("righttrigger", null, "R2", ControllerInputKind.Key, ControllerInputGroup.Buttons, HostGamepadButtons.R2),
        new("leftstick", null, "L3", ControllerInputKind.Key, ControllerInputGroup.Buttons, HostGamepadButtons.L3),
        new("rightstick", null, "R3", ControllerInputKind.Key, ControllerInputGroup.Buttons, HostGamepadButtons.R3),
        new("start", "Options.Controllers.Input.Options", null, ControllerInputKind.Key, ControllerInputGroup.Buttons, HostGamepadButtons.Options),
        new("back", "Options.Controllers.Input.Create", null, ControllerInputKind.Key, ControllerInputGroup.Buttons, HostGamepadButtons.Create),
        new("touchpad", "Options.Controllers.Input.TouchPad", null, ControllerInputKind.Key, ControllerInputGroup.Buttons, HostGamepadButtons.TouchPad),
        new(TouchPadLeft, "Options.Controllers.Input.TouchPadLeft", null, ControllerInputKind.Key, ControllerInputGroup.Buttons, HostGamepadButtons.TouchPadLeft),
        new(TouchPadRight, "Options.Controllers.Input.TouchPadRight", null, ControllerInputKind.Key, ControllerInputGroup.Buttons, HostGamepadButtons.TouchPadRight),
        new("dpup", "Options.Controllers.Input.Up", null, ControllerInputKind.Key, ControllerInputGroup.DPad, HostGamepadButtons.Up),
        new("dpdown", "Options.Controllers.Input.Down", null, ControllerInputKind.Key, ControllerInputGroup.DPad, HostGamepadButtons.Down),
        new("dpleft", "Options.Controllers.Input.Left", null, ControllerInputKind.Key, ControllerInputGroup.DPad, HostGamepadButtons.Left),
        new("dpright", "Options.Controllers.Input.Right", null, ControllerInputKind.Key, ControllerInputGroup.DPad, HostGamepadButtons.Right),
        new("-lefty", "Options.Controllers.Input.LeftUp", null, ControllerInputKind.Key, ControllerInputGroup.Sticks),
        new("+lefty", "Options.Controllers.Input.LeftDown", null, ControllerInputKind.Key, ControllerInputGroup.Sticks),
        new("-leftx", "Options.Controllers.Input.LeftLeft", null, ControllerInputKind.Key, ControllerInputGroup.Sticks),
        new("+leftx", "Options.Controllers.Input.LeftRight", null, ControllerInputKind.Key, ControllerInputGroup.Sticks),
        new("-righty", "Options.Controllers.Input.RightUp", null, ControllerInputKind.Key, ControllerInputGroup.Sticks),
        new("+righty", "Options.Controllers.Input.RightDown", null, ControllerInputKind.Key, ControllerInputGroup.Sticks),
        new("-rightx", "Options.Controllers.Input.RightLeft", null, ControllerInputKind.Key, ControllerInputGroup.Sticks),
        new("+rightx", "Options.Controllers.Input.RightRight", null, ControllerInputKind.Key, ControllerInputGroup.Sticks),
    ];

    public static GamepadProfile FromSdl(string guid, string name, string? sdlMapping)
    {
        string? bindings = null;
        if (sdlMapping is not null)
        {
            var guidEnd = sdlMapping.IndexOf(',');
            var nameEnd = guidEnd < 0 ? -1 : sdlMapping.IndexOf(',', guidEnd + 1);
            bindings = nameEnd < 0 ? null : sdlMapping[(nameEnd + 1)..];
        }

        return new GamepadProfile { Guid = guid, Name = name, Bindings = bindings };
    }

    public static string? Binding(string? bindings, string element) => Sources(bindings, element).FirstOrDefault();

    public static string Describe(string? bindings, string element)
    {
        var sources = Sources(bindings, element).ToArray();
        return sources.Length == 0 ? DescribeSource(null) : string.Join(" / ", sources.Select(DescribeSource));
    }

    public static string DescribeController(GamepadProfile? profile, string? defaultBindings, string element)
    {
        var device = element switch
        {
            TouchPadLeft => profile?.TouchPadLeft is { } left ? DescribeSource(left) : null,
            TouchPadRight => profile?.TouchPadRight is { } right ? DescribeSource(right) : null,
            _ => Sources(profile?.Bindings ?? defaultBindings, element).Any() ? Describe(profile?.Bindings ?? defaultBindings, element) : null,
        };
        var keys = DescribeProfileKeys(profile, element);
        return device is null ? keys ?? DescribeSource(null)
            : keys is null ? device
            : $"{device} Â· {keys}";
    }

    public static IReadOnlyList<string> KeyElements(string element) => element switch
    {
        "leftx" => ["-leftx", "+leftx"],
        "lefty" => ["-lefty", "+lefty"],
        "rightx" => ["-rightx", "+rightx"],
        "righty" => ["-righty", "+righty"],
        "guide" or "misc1" => [],
        _ => [element],
    };

    public static void SetControllerBinding(GamepadProfile profile, string? defaultBindings, string element, string? source)
    {
        switch (element)
        {
            case TouchPadLeft:
                profile.TouchPadLeft = source;
                break;
            case TouchPadRight:
                profile.TouchPadRight = source;
                break;
            default:
                var updated = SetBinding(profile.Bindings ?? defaultBindings, element, source);
                profile.Bindings = updated.Length == 0 ? null : updated;
                break;
        }
    }

    public static void SetControllerKeys(GamepadProfile profile, string element, int? key, int? secondKey = null)
    {
        var elements = KeyElements(element);
        if (elements.Count == 0)
        {
            return;
        }

        profile.Keys ??= new Dictionary<string, int[]>(StringComparer.Ordinal);
        profile.Keys.Remove(elements[0]);
        if (elements.Count > 1)
        {
            profile.Keys.Remove(elements[1]);
        }

        if (key is { } first)
        {
            profile.Keys[elements[0]] = [first];
        }

        if (secondKey is { } second && elements.Count > 1)
        {
            profile.Keys[elements[1]] = [second];
        }

        if (profile.Keys.Count == 0)
        {
            profile.Keys = null;
        }
    }

    public static bool IsDefault(GamepadProfile profile) =>
        profile.Bindings is null && profile.LeftDeadZone == 0 && profile.RightDeadZone == 0 &&
        profile.TouchPadLeft is null && profile.TouchPadRight is null && profile.Keys is null;

    public static string SetBinding(string? bindings, string element, string? source)
    {
        var fields = Fields(bindings).Where(field => !BindsElement(field, element)).ToList();
        if (!string.IsNullOrEmpty(source))
        {
            fields.Add($"{element}:{source}");
        }

        return string.Join(',', fields);
    }

    public static int[] KeysOf(InputSettings settings, string element) =>
        settings.Keyboard is { } keyboard && keyboard.TryGetValue(element, out var keys) ? keys : KeyboardLayout.DefaultKeysFor(settings.ImmersiveMouse)[element];

    public static void SetKeys(InputSettings settings, string element, int[] keys)
    {
        settings.Keyboard ??= KeyboardLayout.DefaultKeysFor(settings.ImmersiveMouse).ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal);
        settings.Keyboard[element] = keys;
    }

    public static HostGamepadState KeyboardState(InputSettings settings, IReadOnlySet<int> pressed) =>
        KeyState(element => KeysOf(settings, element), pressed);

    public static HostGamepadState ProfileKeyState(GamepadProfile? profile, IReadOnlySet<int> pressed) =>
        KeyState(element => profile?.Keys is { } keys && keys.TryGetValue(element, out var bound) ? bound : [], pressed);

    public static HostGamepadState WithKeys(in HostGamepadState device, in HostGamepadState keys)
    {
        static byte Axis(byte device, byte key) => key != 128 && Math.Abs(device - 128) <= 10 ? key : device;

        return device with
        {
            Buttons = device.Buttons | keys.Buttons,
            LeftX = Axis(device.LeftX, keys.LeftX),
            LeftY = Axis(device.LeftY, keys.LeftY),
            RightX = Axis(device.RightX, keys.RightX),
            RightY = Axis(device.RightY, keys.RightY),
            LeftTrigger = Math.Max(device.LeftTrigger, keys.LeftTrigger),
            RightTrigger = Math.Max(device.RightTrigger, keys.RightTrigger),
        };
    }

    private static HostGamepadState KeyState(Func<string, int[]> keysOf, IReadOnlySet<int> pressed)
    {
        bool Held(string element) => keysOf(element).Any(pressed.Contains);
        byte Axis(string negative, string positive) =>
            Held(negative) == Held(positive) ? (byte)128 : Held(negative) ? (byte)0 : (byte)255;

        var buttons = HostGamepadButtons.None;
        foreach (var input in KeyboardInputs)
        {
            if (input.Button != HostGamepadButtons.None && Held(input.Element))
            {
                buttons |= input.Button;
            }
        }

        return new HostGamepadState(
            true,
            buttons,
            Axis("-leftx", "+leftx"),
            Axis("-lefty", "+lefty"),
            Axis("-rightx", "+rightx"),
            Axis("-righty", "+righty"),
            Held("lefttrigger") ? (byte)255 : (byte)0,
            Held("righttrigger") ? (byte)255 : (byte)0);
    }

    private static string? DescribeProfileKeys(GamepadProfile? profile, string element)
    {
        if (profile?.Keys is not { } keys)
        {
            return null;
        }

        var elements = KeyElements(element);
        var arrows = elements.Count == 2 ? element.EndsWith('x') ? new[] { "← ", "→ " } : ["↑ ", "↓ "] : [""];
        var parts = elements
            .Select((keyElement, index) => keys.TryGetValue(keyElement, out var bound) && bound.Length > 0
                ? arrows[index] + string.Join(", ", bound.Select(KeyName))
                : null)
            .OfType<string>()
            .ToArray();
        return parts.Length == 0 ? null : Localization.Instance.Format("Options.Controllers.Source.Key", string.Join(" ", parts));
    }

    public static string DescribeKeys(IReadOnlyList<int> keys) =>
        keys.Count == 0 ? DescribeSource(null) : string.Join(", ", keys.Select(KeyName));

    private static IEnumerable<string> Sources(string? bindings, string element) =>
        Fields(bindings).Where(field => BindsElement(field, element)).Select(field => field[(field.IndexOf(':') + 1)..]);

    private static IEnumerable<string> Fields(string? bindings) =>
        (bindings ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static bool BindsElement(string field, string element)
    {
        var start = field.StartsWith('+') || field.StartsWith('-') ? 1 : 0;
        return field.Length > start + element.Length && field[start + element.Length] == ':' &&
            string.CompareOrdinal(field, start, element, 0, element.Length) == 0;
    }

    public static string? DetectSource(RawControllerInputs rest, RawControllerInputs now, ControllerInputKind kind) =>
        kind switch
        {
            ControllerInputKind.StickX or ControllerInputKind.StickY => MovedAxis(rest, now, stick: true),
            ControllerInputKind.Trigger => MovedAxis(rest, now, stick: false) ?? PressedButton(rest, now) ?? PressedHat(rest, now),
            _ => PressedButton(rest, now) ?? PressedHat(rest, now) ?? MovedAxis(rest, now, stick: false),
        };

    private static string? MovedAxis(RawControllerInputs rest, RawControllerInputs now, bool stick)
    {
        for (var axis = 0; axis < Math.Min(rest.Axes.Length, now.Axes.Length); axis++)
        {
            var start = rest.Axes[axis];
            var travel = now.Axes[axis] - start;
            if (Math.Abs(travel) < AxisThreshold)
            {
                continue;
            }

            var positive = travel > 0;
            var index = axis.ToString(CultureInfo.InvariantCulture);
            if (stick)
            {
                return positive ? $"a{index}" : $"a{index}~";
            }

            return start <= -AxisThreshold ? $"a{index}"
                : start >= AxisThreshold ? $"a{index}~"
                : positive ? $"+a{index}" : $"-a{index}";
        }

        return null;
    }

    private static string? PressedButton(RawControllerInputs rest, RawControllerInputs now)
    {
        for (var button = 0; button < Math.Min(rest.Buttons.Length, now.Buttons.Length); button++)
        {
            if (now.Buttons[button] && !rest.Buttons[button])
            {
                return $"b{button.ToString(CultureInfo.InvariantCulture)}";
            }
        }

        return null;
    }

    private static string? PressedHat(RawControllerInputs rest, RawControllerInputs now)
    {
        for (var hat = 0; hat < Math.Min(rest.Hats.Length, now.Hats.Length); hat++)
        {
            var direction = now.Hats[hat];
            if (direction != rest.Hats[hat] && direction is 1 or 2 or 4 or 8)
            {
                return $"h{hat.ToString(CultureInfo.InvariantCulture)}.{direction.ToString(CultureInfo.InvariantCulture)}";
            }
        }

        return null;
    }

    public static void ForgetReleased(RawControllerInputs rest, RawControllerInputs now)
    {
        for (var button = 0; button < Math.Min(rest.Buttons.Length, now.Buttons.Length); button++)
        {
            rest.Buttons[button] &= now.Buttons[button];
        }

        for (var hat = 0; hat < Math.Min(rest.Hats.Length, now.Hats.Length); hat++)
        {
            if (now.Hats[hat] == 0)
            {
                rest.Hats[hat] = 0;
            }
        }
    }

    public static string DescribeSource(string? source)
    {
        var localization = Localization.Instance;
        if (string.IsNullOrEmpty(source))
        {
            return localization.Get("Options.Controllers.Unbound");
        }

        if (source[0] == 'b' && int.TryParse(source.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var button))
        {
            return localization.Format("Options.Controllers.Source.Button", button);
        }

        if (source[0] == 'h' && source.IndexOf('.') is > 1 and var dot &&
            int.TryParse(source.AsSpan(1, dot - 1), NumberStyles.None, CultureInfo.InvariantCulture, out var hat) &&
            int.TryParse(source.AsSpan(dot + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var direction))
        {
            var arrow = direction switch { 1 => "â", 2 => "â", 4 => "â", 8 => "â", _ => direction.ToString(CultureInfo.InvariantCulture) };
            return localization.Format("Options.Controllers.Source.Hat", hat, arrow);
        }

        var half = source[0] is '+' or '-' ? source[0] : '\0';
        var inverted = source.EndsWith('~');
        var axisText = source.AsSpan(half == '\0' ? 0 : 1);
        axisText = inverted ? axisText[..^1] : axisText;
        if (axisText.Length > 1 && axisText[0] == 'a' &&
            int.TryParse(axisText[1..], NumberStyles.None, CultureInfo.InvariantCulture, out var axis))
        {
            var text = localization.Format(
                half switch
                {
                    '+' => "Options.Controllers.Source.AxisPositive",
                    '-' => "Options.Controllers.Source.AxisNegative",
                    _ => "Options.Controllers.Source.Axis",
                },
                axis);
            return inverted ? localization.Format("Options.Controllers.Source.Inverted", text) : text;
        }

        return source;
    }

    public static int? VirtualKey(Key key, PhysicalKey physical) =>
        key is >= Key.A and <= Key.Z
            ? 0x41 + (key - Key.A)
            : physical switch
            {
                >= PhysicalKey.Digit1 and <= PhysicalKey.Digit9 => 0x31 + (physical - PhysicalKey.Digit1),
                PhysicalKey.Digit0 => 0x30,
                PhysicalKey.Enter => 0x0D,
                PhysicalKey.Escape => 0x1B,
                PhysicalKey.Backspace => 0x08,
                PhysicalKey.Tab => 0x09,
                PhysicalKey.Space => 0x20,
                PhysicalKey.Minus => 0xBD,
                PhysicalKey.Equal => 0xBB,
                PhysicalKey.BracketLeft => 0xDB,
                PhysicalKey.BracketRight => 0xDD,
                PhysicalKey.Backslash => 0xDC,
                PhysicalKey.Semicolon => 0xBA,
                PhysicalKey.Quote => 0xDE,
                PhysicalKey.Backquote => 0xC0,
                PhysicalKey.Comma => 0xBC,
                PhysicalKey.Period => 0xBE,
                PhysicalKey.Slash => 0xBF,
                PhysicalKey.IntlBackslash => 0xE2,
                PhysicalKey.CapsLock => 0x14,
                >= PhysicalKey.F1 and <= PhysicalKey.F24 => 0x70 + (physical - PhysicalKey.F1),
                PhysicalKey.PrintScreen => 0x2C,
                PhysicalKey.ScrollLock => 0x91,
                PhysicalKey.Pause => 0x13,
                PhysicalKey.Insert => 0x2D,
                PhysicalKey.Home => 0x24,
                PhysicalKey.PageUp => 0x21,
                PhysicalKey.Delete => 0x2E,
                PhysicalKey.End => 0x23,
                PhysicalKey.PageDown => 0x22,
                PhysicalKey.ArrowRight => 0x27,
                PhysicalKey.ArrowLeft => 0x25,
                PhysicalKey.ArrowDown => 0x28,
                PhysicalKey.ArrowUp => 0x26,
                PhysicalKey.NumLock => 0x90,
                PhysicalKey.NumPadDivide => 0x6F,
                PhysicalKey.NumPadMultiply => 0x6A,
                PhysicalKey.NumPadSubtract => 0x6D,
                PhysicalKey.NumPadAdd => 0x6B,
                PhysicalKey.NumPadEnter => KeyboardLayout.NumpadEnterKey,
                >= PhysicalKey.NumPad0 and <= PhysicalKey.NumPad9 => 0x60 + (physical - PhysicalKey.NumPad0),
                PhysicalKey.NumPadDecimal => 0x6E,
                PhysicalKey.ContextMenu => 0x5D,
                PhysicalKey.ControlLeft => 0xA2,
                PhysicalKey.ShiftLeft => 0xA0,
                PhysicalKey.AltLeft => 0xA4,
                PhysicalKey.MetaLeft => 0x5B,
                PhysicalKey.ControlRight => 0xA3,
                PhysicalKey.ShiftRight => 0xA1,
                PhysicalKey.AltRight => 0xA5,
                PhysicalKey.MetaRight => 0x5C,
                _ => null,
            };

    public static (int Key, bool Down)? MouseButtonKey(PointerUpdateKind kind) => kind switch
    {
        PointerUpdateKind.LeftButtonPressed => (KeyboardLayout.LeftMouseButton, true),
        PointerUpdateKind.LeftButtonReleased => (KeyboardLayout.LeftMouseButton, false),
        PointerUpdateKind.RightButtonPressed => (KeyboardLayout.RightMouseButton, true),
        PointerUpdateKind.RightButtonReleased => (KeyboardLayout.RightMouseButton, false),
        PointerUpdateKind.MiddleButtonPressed => (KeyboardLayout.MiddleMouseButton, true),
        PointerUpdateKind.MiddleButtonReleased => (KeyboardLayout.MiddleMouseButton, false),
        PointerUpdateKind.XButton1Pressed => (KeyboardLayout.BackMouseButton, true),
        PointerUpdateKind.XButton1Released => (KeyboardLayout.BackMouseButton, false),
        PointerUpdateKind.XButton2Pressed => (KeyboardLayout.ForwardMouseButton, true),
        PointerUpdateKind.XButton2Released => (KeyboardLayout.ForwardMouseButton, false),
        _ => null,
    };

    public static string KeyName(int key) => key switch
    {
        KeyboardLayout.LeftMouseButton => Localization.Instance.Get("Options.Controllers.Mouse.Left"),
        KeyboardLayout.RightMouseButton => Localization.Instance.Get("Options.Controllers.Mouse.Right"),
        KeyboardLayout.MiddleMouseButton => Localization.Instance.Get("Options.Controllers.Mouse.Middle"),
        KeyboardLayout.BackMouseButton => Localization.Instance.Get("Options.Controllers.Mouse.Back"),
        KeyboardLayout.ForwardMouseButton => Localization.Instance.Get("Options.Controllers.Mouse.Forward"),
        >= 0x41 and <= 0x5A or >= 0x30 and <= 0x39 => ((char)key).ToString(),
        >= 0x70 and <= 0x87 => $"F{(key - 0x6F).ToString(CultureInfo.InvariantCulture)}",
        >= 0x60 and <= 0x69 => $"Num {(key - 0x60).ToString(CultureInfo.InvariantCulture)}",
        0x08 => "Backspace",
        0x09 => "Tab",
        0x0D => "Enter",
        KeyboardLayout.NumpadEnterKey => "Num Enter",
        0x13 => "Pause",
        0x14 => "Caps Lock",
        0x1B => "Esc",
        0x20 => "Space",
        0x21 => "Page Up",
        0x22 => "Page Down",
        0x23 => "End",
        0x24 => "Home",
        0x25 => "â",
        0x26 => "â",
        0x27 => "â",
        0x28 => "â",
        0x2C => "Print Screen",
        0x2D => "Insert",
        0x2E => "Delete",
        0x5B => "Left Win",
        0x5C => "Right Win",
        0x5D => "Menu",
        0x6A => "Num *",
        0x6B => "Num +",
        0x6D => "Num -",
        0x6E => "Num .",
        0x6F => "Num /",
        0x90 => "Num Lock",
        0x91 => "Scroll Lock",
        0xA0 => "Left Shift",
        0xA1 => "Right Shift",
        0xA2 => "Left Ctrl",
        0xA3 => "Right Ctrl",
        0xA4 => "Left Alt",
        0xA5 => "Right Alt",
        0xBA => ";",
        0xBB => "=",
        0xBC => ",",
        0xBD => "-",
        0xBE => ".",
        0xBF => "/",
        0xC0 => "`",
        0xDB => "[",
        0xDC => "\\",
        0xDD => "]",
        0xDE => "'",
        0xE2 => "<>",
        _ => $"0x{key.ToString("X2", CultureInfo.InvariantCulture)}",
    };
}
