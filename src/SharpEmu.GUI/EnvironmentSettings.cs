// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Globalization;

namespace SharpEmu.GUI;

public enum EnvironmentSettingKind
{
    /// <summary>On or off; values matching the emulator's default are omitted from storage.</summary>
    Toggle,

    /// <summary>One of <see cref="EnvironmentSetting.Choices"/>.</summary>
    Choice,

    /// <summary>A number between the setting's minimum and maximum, shown as a slider.</summary>
    Slider,
}

public enum EnvironmentSettingGroup
{
    Performance,
    Compatibility,
    Audio,
    Debug,
}

/// <param name="Value">What the variable is set to. The default one is omitted from storage.</param>
/// <param name="Label">Language-neutral label ("4 GB"), or null to look the label up per language.</param>
public sealed record EnvironmentSettingChoice(string Value, string? Label = null);

/// <summary>
/// One emulator switch the launcher exposes. The emulator's default is authoritative: a value
/// equal to it is stored as no entry at all. The launch configuration resolves the current
/// defaults explicitly, so inherited shell variables cannot override GUI choices.
/// </summary>
/// <param name="Id">Names the setting's strings ("Setting.&lt;Id&gt;.Label") and its controls.</param>
/// <param name="Variable">The environment variable the emulator reads.</param>
/// <param name="DefaultEnabled">Toggles only: the state the emulator is in when the variable is absent.</param>
/// <param name="OffValue">Toggles only: what the variable is set to for the state that is not the default.</param>
/// <param name="DefaultChoice">Choices and sliders: the value the emulator uses when the variable is absent.</param>
/// <param name="SliderMinimum">Sliders only: the smallest accepted value, in stored units.</param>
/// <param name="SliderMaximum">Sliders only: the largest accepted value, in stored units.</param>
/// <param name="SliderStep">Sliders only: the increment between values, in stored units.</param>
/// <param name="SliderDisplayScale">Sliders only: multiplies the value for display.</param>
/// <param name="SliderSuffix">Sliders only: text appended to the displayed value.</param>
public sealed record EnvironmentSetting(
    string Id,
    string Variable,
    EnvironmentSettingKind Kind,
    EnvironmentSettingGroup Group,
    bool DefaultEnabled = false,
    string OffValue = "0",
    string DefaultChoice = "",
    IReadOnlyList<EnvironmentSettingChoice>? Choices = null,
    double SliderMinimum = 0,
    double SliderMaximum = 100,
    double SliderStep = 1,
    double SliderDisplayScale = 1,
    string SliderSuffix = "");

public static class EnvironmentSettings
{
    private static readonly string[] OffValues = ["0", "off", "false", "no", "disabled"];

    // Every variable here is read by the Windows/Linux emulator; check the reader before adding
    // one, since a switch nothing reads still looks like it works.
    public static IReadOnlyList<EnvironmentSetting> All { get; } =
    [
        // Performance.
        Toggle("ShaderPrewarm", "SHARPEMU_SHADER_PREWARM", EnvironmentSettingGroup.Performance, enabled: true),
        Toggle("ShaderPrewarmWait", "SHARPEMU_SHADER_PREWARM_WAIT", EnvironmentSettingGroup.Performance, enabled: true),
        // Unset persists the Vulkan pipeline cache file on Linux only; "1" also persists it on
        // Windows and "0" turns every on-disk pipeline cache off.
        Choice("PipelineCache", "SHARPEMU_VK_PIPELINE_CACHE", EnvironmentSettingGroup.Performance, "auto",
            [new("auto"), new("1"), new("0")]),
        Toggle("NoFlipPacing", "SHARPEMU_NO_FLIP_PACING", EnvironmentSettingGroup.Performance, enabled: false),

        // Compatibility.
        Toggle("Tessellation", "SHARPEMU_GNM_TESSELLATION", EnvironmentSettingGroup.Compatibility, enabled: true),
        Choice("MovieClock", "SHARPEMU_MOVIE_CLOCK", EnvironmentSettingGroup.Compatibility, "audio",
            [new("audio"), new("wall")]),
        Toggle("IgnoreGuestExceptions", "SHARPEMU_IGNORE_GUEST_EXCEPTIONS", EnvironmentSettingGroup.Compatibility, enabled: false),
        Toggle("HoldSleepsDuringCompiles", "SHARPEMU_HOLD_SLEEPS_DURING_COMPILES", EnvironmentSettingGroup.Compatibility, enabled: true),

        // Audio.
        Slider("AudioVolume", "SHARPEMU_AUDIO_VOLUME", EnvironmentSettingGroup.Audio, "100", 0, 100, 1),
        Toggle("AudioMute", "SHARPEMU_AUDIO_MUTE", EnvironmentSettingGroup.Audio, enabled: false),
        Choice("AudioLatency", "SHARPEMU_AUDIO_LATENCY_MS", EnvironmentSettingGroup.Audio, "60",
            [new("20", "20 ms"), new("30", "30 ms"), new("40", "40 ms"), new("60", "60 ms"), new("90", "90 ms"),
             new("120", "120 ms"), new("200", "200 ms")]),
        Choice("AudioBackend", "SHARPEMU_AUDIO_BACKEND", EnvironmentSettingGroup.Audio, "auto",
            [new("auto", "Auto"), new("sdl", "SDL3"), new("winmm", "WinMM"), new("alsa", "ALSA")]),
        Choice("AudioDevice", "SHARPEMU_AUDIO_DEVICE", EnvironmentSettingGroup.Audio, "auto",
            [new("auto", "System default")]),
        Toggle("AudioControllerSpeaker", "SHARPEMU_CONTROLLER_SPEAKER", EnvironmentSettingGroup.Audio, enabled: true),
        Slider("AudioControllerSpeakerVolume", "SHARPEMU_CONTROLLER_SPEAKER_VOLUME", EnvironmentSettingGroup.Audio,
            "100", 0, 100, 1),
        Slider("AudioControllerHapticVolume", "SHARPEMU_CONTROLLER_HAPTIC_VOLUME", EnvironmentSettingGroup.Audio,
            "100", 0, 100, 1),
        Slider("AudioHapticRumble", "SHARPEMU_HAPTIC_RUMBLE_GAIN", EnvironmentSettingGroup.Audio, "0.5", 0, 1, 0.01,
            displayScale: 100),
        Toggle("Microphone", "SHARPEMU_MICROPHONE", EnvironmentSettingGroup.Audio, enabled: true),
        Choice("MicrophoneDevice", "SHARPEMU_MICROPHONE_DEVICE", EnvironmentSettingGroup.Audio, "auto",
            [new("auto"), new("default")]),
        Choice("AudioReserve", "SHARPEMU_AUDIO_RESERVE_MS", EnvironmentSettingGroup.Audio, "20",
            [new("0", "0 ms"), new("10", "10 ms"), new("20", "20 ms"), new("30", "30 ms"), new("40", "40 ms"),
             new("60", "60 ms"), new("80", "80 ms"), new("100", "100 ms"), new("150", "150 ms"),
             new("200", "200 ms")]),
        Toggle("AudioStretch", "SHARPEMU_AUDIO_STRETCH", EnvironmentSettingGroup.Audio, enabled: true, offValue: "0"),
        Toggle("AudioAdvanceSleep", "SHARPEMU_AUDIOOUT2_ADVANCE_SLEEP", EnvironmentSettingGroup.Audio, enabled: false),

        // Debug.
        Toggle("LogVideoOutFps", "SHARPEMU_LOG_VIDEOOUT_FPS", EnvironmentSettingGroup.Debug, enabled: false),
    ];

    public static EnvironmentSetting? Find(string variable)
    {
        foreach (var setting in All)
        {
            if (string.Equals(setting.Variable, variable, StringComparison.OrdinalIgnoreCase))
            {
                return setting;
            }
        }

        return null;
    }

    /// <summary>Whether <paramref name="entry"/> ("NAME" or "NAME=value") belongs to a setting above.</summary>
    public static bool IsManagedEntry(string entry) =>
        Find(entry.Split('=', 2, StringSplitOptions.TrimEntries)[0]) is not null;

    /// <summary>The state of a toggle: the last entry for its variable, else the emulator's default.</summary>
    public static bool IsEnabled(IEnumerable<string> entries, EnvironmentSetting setting)
    {
        var enabled = setting.DefaultEnabled;
        foreach (var entry in entries)
        {
            var parts = entry.Split('=', 2, StringSplitOptions.TrimEntries);
            if (string.Equals(parts[0], setting.Variable, StringComparison.OrdinalIgnoreCase))
            {
                enabled = parts.Length == 1 ||
                    !OffValues.Contains(parts[1], StringComparer.OrdinalIgnoreCase);
            }
        }

        return enabled;
    }

    /// <summary>
    /// The selected value of a choice or slider: the last entry naming one of its choices, else
    /// the default. Slider values are clamped to their range and normalized (hand-edited negative
    /// or out-of-range values fall back inside the range, and non-numbers fall back to the default).
    /// </summary>
    public static string GetChoice(IEnumerable<string> entries, EnvironmentSetting setting)
    {
        var selected = setting.DefaultChoice;
        foreach (var entry in entries)
        {
            var parts = entry.Split('=', 2, StringSplitOptions.TrimEntries);
            if (parts.Length == 2 &&
                string.Equals(parts[0], setting.Variable, StringComparison.OrdinalIgnoreCase))
            {
                selected = parts[1];
            }
        }

        return setting.Kind == EnvironmentSettingKind.Slider
            ? NormalizeSliderValue(setting, selected)
            : selected;
    }

    /// <summary>Parses a slider value, clamping it to the setting's range and using the default for invalid text.</summary>
    public static double ParseSliderValue(EnvironmentSetting setting, string? value)
    {
        var parsed = TryParseSliderNumber(value, out var number)
            ? number
            : TryParseSliderNumber(setting.DefaultChoice, out var defaultValue)
                ? defaultValue
                : setting.SliderMinimum;
        return ClampSliderValue(setting, parsed);
    }

    internal static string NormalizeSliderValue(EnvironmentSetting setting, string? value) =>
        FormatSliderNumber(ParseSliderValue(setting, value));

    internal static string FormatSliderNumber(double value)
    {
        var rounded = Math.Round(value, 6);
        if (rounded == 0)
        {
            rounded = 0;
        }

        return rounded.ToString("0.######", CultureInfo.InvariantCulture);
    }

    internal static string FormatSliderDisplay(EnvironmentSetting setting, double value)
    {
        var scaled = Math.Round(ClampSliderValue(setting, value) * setting.SliderDisplayScale, 4);
        if (scaled == 0)
        {
            scaled = 0;
        }

        return scaled.ToString("0.####", CultureInfo.InvariantCulture) + setting.SliderSuffix;
    }

    private static bool TryParseSliderNumber(string? value, out double number)
    {
        number = 0;
        return !string.IsNullOrWhiteSpace(value) &&
            double.TryParse(value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out number) &&
            double.IsFinite(number);
    }

    private static double ClampSliderValue(EnvironmentSetting setting, double value)
    {
        var minimum = Math.Min(setting.SliderMinimum, setting.SliderMaximum);
        var maximum = Math.Max(setting.SliderMinimum, setting.SliderMaximum);
        var clamped = Math.Clamp(value, minimum, maximum);
        return clamped == 0 ? 0 : clamped;
    }

    /// <summary>Stores a toggle's state: nothing for the default, an entry for the other state.</summary>
    public static void SetEnabled(List<string> entries, EnvironmentSetting setting, bool enabled)
    {
        Remove(entries, setting);
        if (enabled == setting.DefaultEnabled)
        {
            return;
        }

        entries.Add(enabled ? setting.Variable : $"{setting.Variable}={setting.OffValue}");
    }

    /// <summary>Stores a choice or slider: nothing for the default value, an entry for any other.</summary>
    public static void SetChoice(List<string> entries, EnvironmentSetting setting, string value)
    {
        Remove(entries, setting);
        if (setting.Kind == EnvironmentSettingKind.Slider)
        {
            value = NormalizeSliderValue(setting, value);
        }

        if (!string.Equals(value, GetDefaultChoice(setting), StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(value))
        {
            entries.Add($"{setting.Variable}={value}");
        }
    }

    /// <summary>
    /// The normalized entry for <paramref name="setting"/> inside <paramref name="entries"/>, or null
    /// while it is at the emulator's default. Two entry lists that differ only in spelling agree.
    /// </summary>
    internal static string? Canonical(IEnumerable<string> entries, EnvironmentSetting setting)
    {
        if (setting.Kind == EnvironmentSettingKind.Toggle)
        {
            return IsEnabled(entries, setting) == setting.DefaultEnabled
                ? null
                : $"{setting.Variable}={(setting.DefaultEnabled ? setting.OffValue : "1")}";
        }

        var value = GetChoice(entries, setting);
        return string.Equals(value, GetDefaultChoice(setting), StringComparison.OrdinalIgnoreCase)
            ? null
            : $"{setting.Variable}={value}";
    }

    private static string GetDefaultChoice(EnvironmentSetting setting) =>
        setting.Kind == EnvironmentSettingKind.Slider
            ? NormalizeSliderValue(setting, setting.DefaultChoice)
            : setting.DefaultChoice;

    private static void Remove(List<string> entries, EnvironmentSetting setting) =>
        entries.RemoveAll(entry => string.Equals(
            entry.Split('=', 2, StringSplitOptions.TrimEntries)[0],
            setting.Variable,
            StringComparison.OrdinalIgnoreCase));

    private static EnvironmentSetting Toggle(
        string id,
        string variable,
        EnvironmentSettingGroup group,
        bool enabled,
        string offValue = "0") =>
        new(id, variable, EnvironmentSettingKind.Toggle, group, DefaultEnabled: enabled, OffValue: offValue);

    private static EnvironmentSetting Choice(
        string id,
        string variable,
        EnvironmentSettingGroup group,
        string defaultChoice,
        EnvironmentSettingChoice[] choices) =>
        new(id, variable, EnvironmentSettingKind.Choice, group, DefaultChoice: defaultChoice, Choices: choices);

    private static EnvironmentSetting Slider(
        string id,
        string variable,
        EnvironmentSettingGroup group,
        string defaultChoice,
        double minimum,
        double maximum,
        double step,
        double displayScale = 1) =>
        new(
            id,
            variable,
            EnvironmentSettingKind.Slider,
            group,
            DefaultChoice: defaultChoice,
            SliderMinimum: minimum,
            SliderMaximum: maximum,
            SliderStep: step,
            SliderDisplayScale: displayScale,
            SliderSuffix: "%");
}
