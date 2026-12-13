// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Globalization;
using SharpEmu.Libs.Pad;

namespace SharpEmu.Libs.SystemUi;

internal enum SystemMenuControl
{
    ImmersiveMouse,
    MouseSensitivity,
    InvertMouse,
    LeftDeadZone,
    RightDeadZone,
}

internal static class SystemMenuControls
{
    public const int SensitivityStep = 5;
    public const int MaximumDeadZone = 50;

    private static readonly SystemMenuControl[] MouseControls =
    [
        SystemMenuControl.ImmersiveMouse,
        SystemMenuControl.MouseSensitivity,
        SystemMenuControl.InvertMouse,
    ];

    private static readonly SystemMenuControl[] AllControls =
    [
        .. MouseControls,
        SystemMenuControl.LeftDeadZone,
        SystemMenuControl.RightDeadZone,
    ];

    public static IReadOnlyList<SystemMenuControl> Available(LiveInputSettings.ActiveController? controller) =>
        controller is null ? MouseControls : AllControls;

    public static bool IsToggle(SystemMenuControl control) =>
        control is SystemMenuControl.ImmersiveMouse or SystemMenuControl.InvertMouse;

    public static InputSettings? Adjust(
        InputSettings current,
        SystemMenuControl control,
        int delta,
        LiveInputSettings.ActiveController? controller)
    {
        var next = current.Clone();
        switch (control)
        {
            case SystemMenuControl.ImmersiveMouse:
                next.ImmersiveMouse = Toggled(next.ImmersiveMouse, delta);
                break;
            case SystemMenuControl.InvertMouse:
                next.InvertMouseY = Toggled(next.InvertMouseY, delta);
                break;
            case SystemMenuControl.MouseSensitivity:
                next.MouseSensitivity = Math.Clamp(
                    next.MouseSensitivity + (delta * SensitivityStep),
                    InputSettings.MinimumMouseSensitivity,
                    InputSettings.MaximumMouseSensitivity);
                break;
            case SystemMenuControl.LeftDeadZone or SystemMenuControl.RightDeadZone when controller is not null:
                AdjustDeadZone(next, controller, control == SystemMenuControl.LeftDeadZone, delta);
                break;
            default:
                return null;
        }

        return next.Serialize() == current.Serialize() ? null : next;
    }

    public static string Value(InputSettings settings, SystemMenuControl control, LiveInputSettings.ActiveController? controller) =>
        control switch
        {
            SystemMenuControl.ImmersiveMouse => SystemMenuLayer.Text(settings.ImmersiveMouse ? "On" : "Off"),
            SystemMenuControl.InvertMouse => SystemMenuLayer.Text(settings.InvertMouseY ? "On" : "Off"),
            SystemMenuControl.MouseSensitivity => Percent(settings.MouseSensitivity),
            SystemMenuControl.LeftDeadZone => Percent(DeadZone(settings, controller, left: true)),
            _ => Percent(DeadZone(settings, controller, left: false)),
        };

    public static bool IsOn(InputSettings settings, SystemMenuControl control) => control switch
    {
        SystemMenuControl.ImmersiveMouse => settings.ImmersiveMouse,
        SystemMenuControl.InvertMouse => settings.InvertMouseY,
        _ => false,
    };

    private static bool Toggled(bool value, int delta) => delta switch
    {
        > 0 => true,
        < 0 => false,
        _ => !value,
    };

    private static void AdjustDeadZone(InputSettings settings, LiveInputSettings.ActiveController controller, bool left, int delta)
    {
        var profile = settings.Find(controller.Guid);
        if (profile is null)
        {
            profile = new GamepadProfile { Guid = controller.Guid, Name = controller.Name };
            settings.Gamepads.Add(profile);
        }

        if (left)
        {
            profile.LeftDeadZone = Math.Clamp(profile.LeftDeadZone + delta, 0, MaximumDeadZone);
        }
        else
        {
            profile.RightDeadZone = Math.Clamp(profile.RightDeadZone + delta, 0, MaximumDeadZone);
        }

        if (profile.IsDefault)
        {
            settings.Gamepads.Remove(profile);
        }
    }

    private static int DeadZone(InputSettings settings, LiveInputSettings.ActiveController? controller, bool left) =>
        controller is not null && settings.Find(controller.Guid) is { } profile
            ? left ? profile.LeftDeadZone : profile.RightDeadZone
            : 0;

    private static string Percent(int value) => value.ToString(CultureInfo.InvariantCulture) + "%";
}
