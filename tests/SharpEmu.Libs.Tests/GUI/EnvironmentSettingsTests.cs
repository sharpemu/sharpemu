// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.GUI;
using Xunit;

namespace SharpEmu.Libs.Tests.GUI;

public sealed class EnvironmentSettingsTests
{
    private static EnvironmentSetting Setting(string id) => EnvironmentSettings.All.Single(s => s.Id == id);

    [Fact]
    public void EverySettingNamesAnEmulatorVariableOnce()
    {
        Assert.All(EnvironmentSettings.All, setting => Assert.StartsWith("SHARPEMU_", setting.Variable));
        Assert.Equal(EnvironmentSettings.All.Count, EnvironmentSettings.All.Select(s => s.Variable).Distinct().Count());
        Assert.Equal(EnvironmentSettings.All.Count, EnvironmentSettings.All.Select(s => s.Id).Distinct().Count());
    }

    [Fact]
    public void EveryChoiceSettingListsItsDefault()
    {
        foreach (var setting in EnvironmentSettings.All.Where(s => s.Kind == EnvironmentSettingKind.Choice))
        {
            Assert.Contains(setting.Choices!, choice => choice.Value == setting.DefaultChoice);
        }
    }

    [Fact]
    public void EverySliderSettingHasAValidRangeDefaultAndStep()
    {
        foreach (var setting in EnvironmentSettings.All.Where(s => s.Kind == EnvironmentSettingKind.Slider))
        {
            Assert.True(setting.SliderMaximum > setting.SliderMinimum);
            Assert.True(setting.SliderStep > 0);
            var defaultValue = EnvironmentSettings.ParseSliderValue(setting, setting.DefaultChoice);
            Assert.Equal(setting.DefaultChoice, EnvironmentSettings.FormatSliderNumber(defaultValue));
        }
    }

    [Theory]
    [InlineData("-20", "0")]
    [InlineData("150", "100")]
    [InlineData("-0.0", "0")]
    [InlineData("40", "40")]
    [InlineData("bogus", "100")]
    [InlineData("NaN", "100")]
    [InlineData("Infinity", "100")]
    public void SliderVolumeClampsInvalidAndOutOfRangeValues(string raw, string expected)
    {
        var setting = Setting("AudioVolume");

        Assert.Equal(expected, EnvironmentSettings.GetChoice([$"{setting.Variable}={raw}"], setting));
        Assert.Equal(expected, EnvironmentSettings.ParseSliderValue(setting, raw).ToString(
            System.Globalization.CultureInfo.InvariantCulture));
    }

    [Theory]
    [InlineData("-0.5", "0", 0)]
    [InlineData("1.5", "1", 1)]
    [InlineData("0.25", "0.25", 0.25)]
    [InlineData("bogus", "0.5", 0.5)]
    public void HapticRumbleSliderClampsFractionsAndFallsBackToDefault(string raw, string expected, double value)
    {
        var setting = Setting("AudioHapticRumble");

        Assert.Equal(expected, EnvironmentSettings.GetChoice([$"{setting.Variable}={raw}"], setting));
        Assert.Equal(value, EnvironmentSettings.ParseSliderValue(setting, raw), precision: 4);
    }

    [Fact]
    public void NegativeSliderValuesAreClampedWhenStoredAndResolvedOverrides()
    {
        var setting = Setting("AudioVolume");
        var entries = new List<string>();
        EnvironmentSettings.SetChoice(entries, setting, "-25");

        Assert.Equal(["SHARPEMU_AUDIO_VOLUME=0"], entries);
        Assert.Equal("SHARPEMU_AUDIO_VOLUME=0", EnvironmentOverrides.StateOf(["SHARPEMU_AUDIO_VOLUME=-25"], setting.Variable));

        var environment = new LaunchConfiguration(
            EffectiveLaunchSettings.Resolve(new PerGameSettings
            {
                EnvironmentChanges = ["SHARPEMU_AUDIO_VOLUME=-25", "SHARPEMU_HAPTIC_RUMBLE_GAIN=-0.5"],
            }),
            []).BuildEnvironment(new GuiSettings());

        Assert.Equal("0", environment["SHARPEMU_AUDIO_VOLUME"]);
        Assert.Equal("0", environment["SHARPEMU_HAPTIC_RUMBLE_GAIN"]);
    }

    [Fact]
    public void HapticRumbleSliderDisplaysAsAPercentage()
    {
        var setting = Setting("AudioHapticRumble");

        Assert.Equal("50%", EnvironmentSettings.FormatSliderDisplay(setting, 0.5));
        Assert.Equal("0%", EnvironmentSettings.FormatSliderDisplay(setting, -0.5));
        Assert.Equal("100%", EnvironmentSettings.FormatSliderDisplay(setting, 1.5));
    }

    [Fact]
    public void DefaultStateStoresNothing()
    {
        var entries = new List<string>();
        foreach (var setting in EnvironmentSettings.All)
        {
            if (setting.Kind == EnvironmentSettingKind.Toggle)
                EnvironmentSettings.SetEnabled(entries, setting, setting.DefaultEnabled);
            else
                EnvironmentSettings.SetChoice(entries, setting, setting.DefaultChoice);
        }

        Assert.Empty(entries);
    }

    [Fact]
    public void DefaultOnToggleStoresOnlyItsOffValue()
    {
        var entries = new List<string> { "SHARPEMU_WRITABLE_APP0" };
        var prewarm = Setting("ShaderPrewarm");
        var tessellation = Setting("Tessellation");

        EnvironmentSettings.SetEnabled(entries, prewarm, enabled: false);
        EnvironmentSettings.SetEnabled(entries, tessellation, enabled: false);

        Assert.Equal(["SHARPEMU_WRITABLE_APP0", "SHARPEMU_SHADER_PREWARM=0", "SHARPEMU_GNM_TESSELLATION=0"], entries);
        Assert.False(EnvironmentSettings.IsEnabled(entries, prewarm));
        Assert.False(EnvironmentSettings.IsEnabled(entries, tessellation));

        EnvironmentSettings.SetEnabled(entries, prewarm, enabled: true);
        Assert.Equal(["SHARPEMU_WRITABLE_APP0", "SHARPEMU_GNM_TESSELLATION=0"], entries);
        Assert.True(EnvironmentSettings.IsEnabled(entries, prewarm));
    }

    [Fact]
    public void DefaultOffToggleIsStoredAsBareNameAndReadBack()
    {
        var entries = new List<string>();
        var pacing = Setting("NoFlipPacing");

        Assert.False(EnvironmentSettings.IsEnabled(entries, pacing));
        EnvironmentSettings.SetEnabled(entries, pacing, enabled: true);

        Assert.Equal(["SHARPEMU_NO_FLIP_PACING"], entries);
        Assert.True(EnvironmentSettings.IsEnabled(entries, pacing));
        Assert.True(EnvironmentSettings.IsEnabled(["SHARPEMU_NO_FLIP_PACING=1"], pacing));
        Assert.False(EnvironmentSettings.IsEnabled(["SHARPEMU_NO_FLIP_PACING=0"], pacing));
    }

    [Fact]
    public void ChoiceStoresOnlyNonDefaultValues()
    {
        var entries = new List<string>();
        var latency = Setting("AudioLatency");

        Assert.Equal("60", EnvironmentSettings.GetChoice(entries, latency));
        EnvironmentSettings.SetChoice(entries, latency, "120");
        Assert.Equal(["SHARPEMU_AUDIO_LATENCY_MS=120"], entries);
        Assert.Equal("120", EnvironmentSettings.GetChoice(entries, latency));

        EnvironmentSettings.SetChoice(entries, latency, "60");
        Assert.Empty(entries);
    }

    [Fact]
    public void ManagedEntriesAreRecognizedWithOrWithoutValue()
    {
        Assert.True(EnvironmentSettings.IsManagedEntry("SHARPEMU_VK_PIPELINE_CACHE=0"));
        Assert.True(EnvironmentSettings.IsManagedEntry("sharpemu_no_flip_pacing"));
        Assert.False(EnvironmentSettings.IsManagedEntry("SHARPEMU_WRITABLE_APP0"));
    }

    [Fact]
    public void AudioSettingsStoreOnlyChangesAndLaunchWithTheEmulatorValues()
    {
        var entries = new List<string>();
        EnvironmentSettings.SetChoice(entries, Setting("AudioVolume"), "40");
        EnvironmentSettings.SetEnabled(entries, Setting("AudioMute"), enabled: true);
        EnvironmentSettings.SetChoice(entries, Setting("AudioBackend"), "winmm");
        EnvironmentSettings.SetChoice(entries, Setting("AudioDevice"), "Speakers");
        EnvironmentSettings.SetChoice(entries, Setting("AudioReserve"), "0");
        EnvironmentSettings.SetEnabled(entries, Setting("AudioStretch"), enabled: false);
        EnvironmentSettings.SetEnabled(entries, Setting("AudioAdvanceSleep"), enabled: true);

        Assert.Equal(
            [
                "SHARPEMU_AUDIO_VOLUME=40",
                "SHARPEMU_AUDIO_MUTE",
                "SHARPEMU_AUDIO_BACKEND=winmm",
                "SHARPEMU_AUDIO_DEVICE=Speakers",
                "SHARPEMU_AUDIO_RESERVE_MS=0",
                "SHARPEMU_AUDIO_STRETCH=0",
                "SHARPEMU_AUDIOOUT2_ADVANCE_SLEEP",
            ],
            entries);

        var launch = new LaunchConfiguration(
            EffectiveLaunchSettings.Resolve(new PerGameSettings { EnvironmentChanges = entries }),
            []);
        var environment = launch.BuildEnvironment(new GuiSettings());

        Assert.Equal("40", environment["SHARPEMU_AUDIO_VOLUME"]);
        Assert.Equal("1", environment["SHARPEMU_AUDIO_MUTE"]);
        Assert.Equal("winmm", environment["SHARPEMU_AUDIO_BACKEND"]);
        Assert.Equal("Speakers", environment["SHARPEMU_AUDIO_DEVICE"]);
        Assert.Equal("0", environment["SHARPEMU_AUDIO_RESERVE_MS"]);
        Assert.Equal("0", environment["SHARPEMU_AUDIO_STRETCH"]);
        Assert.Equal("1", environment["SHARPEMU_AUDIOOUT2_ADVANCE_SLEEP"]);
    }

    [Fact]
    public void ControllerAudioSettingsStoreOnlyChangesAndLaunchWithTheEmulatorValues()
    {
        var entries = new List<string>();
        EnvironmentSettings.SetEnabled(entries, Setting("AudioControllerSpeaker"), enabled: false);
        EnvironmentSettings.SetChoice(entries, Setting("AudioControllerSpeakerVolume"), "50");
        EnvironmentSettings.SetChoice(entries, Setting("AudioControllerHapticVolume"), "25");
        EnvironmentSettings.SetChoice(entries, Setting("AudioHapticRumble"), "1");

        Assert.Equal(
            [
                "SHARPEMU_CONTROLLER_SPEAKER=0",
                "SHARPEMU_CONTROLLER_SPEAKER_VOLUME=50",
                "SHARPEMU_CONTROLLER_HAPTIC_VOLUME=25",
                "SHARPEMU_HAPTIC_RUMBLE_GAIN=1",
            ],
            entries);

        var launcher = new LaunchConfiguration(
            EffectiveLaunchSettings.Resolve(new PerGameSettings { EnvironmentChanges = entries }),
            []);
        var environment = launcher.BuildEnvironment(new GuiSettings());

        Assert.Equal("0", environment["SHARPEMU_CONTROLLER_SPEAKER"]);
        Assert.Equal("50", environment["SHARPEMU_CONTROLLER_SPEAKER_VOLUME"]);
        Assert.Equal("25", environment["SHARPEMU_CONTROLLER_HAPTIC_VOLUME"]);
        Assert.Equal("1", environment["SHARPEMU_HAPTIC_RUMBLE_GAIN"]);
    }

    [Fact]
    public void DefaultAudioSettingsLeaveAutomaticChoicesAndStretchOn()
    {
        var environment = new LaunchConfiguration(EffectiveLaunchSettings.Defaults, [])
            .BuildEnvironment(new GuiSettings());

        Assert.Equal("100", environment["SHARPEMU_AUDIO_VOLUME"]);
        Assert.Equal("0", environment["SHARPEMU_AUDIO_MUTE"]);
        Assert.Equal("60", environment["SHARPEMU_AUDIO_LATENCY_MS"]);
        Assert.Null(environment["SHARPEMU_AUDIO_BACKEND"]);
        Assert.Null(environment["SHARPEMU_AUDIO_DEVICE"]);
        Assert.Equal("1", environment["SHARPEMU_CONTROLLER_SPEAKER"]);
        Assert.Equal("100", environment["SHARPEMU_CONTROLLER_SPEAKER_VOLUME"]);
        Assert.Equal("100", environment["SHARPEMU_CONTROLLER_HAPTIC_VOLUME"]);
        Assert.Equal("0.5", environment["SHARPEMU_HAPTIC_RUMBLE_GAIN"]);
        Assert.Equal("20", environment["SHARPEMU_AUDIO_RESERVE_MS"]);
        Assert.Equal("1", environment["SHARPEMU_AUDIO_STRETCH"]);
        Assert.Equal("0", environment["SHARPEMU_AUDIOOUT2_ADVANCE_SLEEP"]);
    }

    [Fact]
    public void PerGameOverrideOfADefaultOnSettingSurvivesDefaultCleanup()
    {
        var perGame = new PerGameSettings
        {
            EnvironmentToggles = [.. EffectiveLaunchSettings.Defaults.EnvironmentToggles, "SHARPEMU_GNM_TESSELLATION=0"],
        };

        perGame.RemoveDefaultValues();

        Assert.NotNull(perGame.EnvironmentToggles);
        Assert.False(EnvironmentSettings.IsEnabled(
            EffectiveLaunchSettings.Resolve(perGame).EnvironmentToggles, Setting("Tessellation")));
    }

    [Fact]
    public void PerGameListMatchingDefaultsOnlyInSpellingIsDropped()
    {
        var perGame = new PerGameSettings
        {
            EnvironmentToggles = ["SHARPEMU_WRITABLE_APP0=1", "sharpemu_disable_import_loop_guard"],
        };

        perGame.RemoveDefaultValues();

        Assert.Null(perGame.EnvironmentToggles);
    }

    [Fact]
    public void LegacyDefaultProfileAndConsoleFieldsAreTolerated()
    {
        const string json =
            """{ "DefaultProfile": "Player", "ConsoleType": "PS5", "RenderResolutionScale": 0.5, "EnvironmentToggles": ["SHARPEMU_DEFAULT_PROFILE=Player", "SHARPEMU_WRITABLE_APP0"] }""";

        GuiSettings.NormalizeFromJson(json);

        Assert.Equal(["SHARPEMU_WRITABLE_APP0"], SettingsSplitMigration.CarriedValues(json).EnvironmentToggles);
    }
}
