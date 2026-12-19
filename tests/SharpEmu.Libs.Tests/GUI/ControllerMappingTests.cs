// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Text.Json;
using SharpEmu.GUI;
using SharpEmu.Libs.Pad;
using Xunit;

namespace SharpEmu.Libs.Tests.GUI;

public sealed class ControllerMappingTests
{
    [Fact]
    public void ChosenDeviceAndItsMappingSurviveTheSettingsFileAndReachTheLaunch()
    {
        const string guid = "03000000790000000600000000000000";
        var rest = new RawControllerInputs();
        rest.Resize(buttons: 8, axes: 4, hats: 1);
        var pressed = new RawControllerInputs();
        rest.CopyTo(pressed);
        pressed.Buttons[3] = true;
        var profile = ControllerMapping.FromSdl(guid, "Arcade stick", $"{guid},Generic USB Joystick,a:b2,b:b1,platform:Windows,");
        profile.Bindings = ControllerMapping.SetBinding(
            profile.Bindings,
            "a",
            ControllerMapping.DetectSource(rest, pressed, ControllerInputKind.Button));
        profile.LeftDeadZone = 15;
        ControllerMapping.SetControllerBinding(profile, null, "touchpad-right", "+a2");
        var settings = new GuiSettings { Input = { Device = guid, DeviceName = "Arcade stick", Gamepads = [profile] } };
        ControllerMapping.SetKeys(settings.Input, "a", [0x20]);

        var restored = GuiSettings.NormalizeFromJson(JsonSerializer.Serialize(settings));
        var environment = new LaunchConfiguration(EffectiveLaunchSettings.Defaults, []).BuildEnvironment(restored);
        var launched = InputSettings.Parse(environment[InputSettings.EnvironmentVariable]);

        Assert.Equal(guid, launched.Device);
        var launchedProfile = Assert.Single(launched.Gamepads);
        Assert.Equal($"{guid},Arcade stick,b:b1,platform:Windows,a:b3,", launchedProfile.SdlMapping);
        Assert.Equal(new StickDeadZones(0.15f, 0f), launchedProfile.DeadZones);
        Assert.Equal("+a2", launchedProfile.TouchPadRight);
        Assert.Equal(new[] { 0x20 }, launched.Keyboard!["a"]);
        Assert.Equal(KeyboardLayout.DefaultKeys["b"], launched.Keyboard["b"]);
    }

    [Fact]
    public void AnInputTestStopsOnlyAfterAFreshPressHeldForTheWholeHold()
    {
        var hold = new HoldToStop(1000);

        Assert.False(hold.Update(held: true, now: 0));
        Assert.False(hold.Update(held: true, now: 5000));
        Assert.Equal(0, hold.Progress);

        Assert.False(hold.Update(held: false, now: 5016));
        Assert.False(hold.Update(held: true, now: 6000));
        Assert.False(hold.Update(held: true, now: 6500));
        Assert.Equal(0.5, hold.Progress, 3);

        Assert.False(hold.Update(held: false, now: 6600));
        Assert.Equal(0, hold.Progress);

        Assert.False(hold.Update(held: true, now: 7000));
        Assert.True(hold.Update(held: true, now: 8000));
    }
}
