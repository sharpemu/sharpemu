// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Text.Json;
using System.Text.Json.Serialization;
using SharpEmu.Logging;

namespace SharpEmu.Libs.Pad;

public sealed class GamepadProfile
{
    public string Guid { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string? Bindings { get; set; }

    public int LeftDeadZone { get; set; }

    public int RightDeadZone { get; set; }

    public string? TouchPadLeft { get; set; }

    public string? TouchPadRight { get; set; }

    public Dictionary<string, int[]>? Keys { get; set; }

    [JsonIgnore]
    public bool IsDefault =>
        Bindings is null && LeftDeadZone == 0 && RightDeadZone == 0 && TouchPadLeft is null && TouchPadRight is null && Keys is null;

    [JsonIgnore]
    public StickDeadZones DeadZones => new(LeftDeadZone / 100f, RightDeadZone / 100f);

    [JsonIgnore]
    public string? SdlMapping =>
        string.IsNullOrWhiteSpace(Bindings) ? null : $"{Guid},{Name.Replace(',', ' ')},{Bindings.Trim().TrimEnd(',')},";

    public static bool IsValidGuid(string? guid) => guid is { Length: 32 } && guid.All(char.IsAsciiHexDigit);
}

public sealed class InputSettings
{
    public const string EnvironmentVariable = "SHARPEMU_INPUT";
    public const string KeyboardDevice = "keyboard";
    public const int MaximumDeadZone = 90;
    public const int MinimumMouseSensitivity = 10;
    public const int MaximumMouseSensitivity = 400;
    public const int DefaultMouseSensitivity = 100;

    private static readonly SharpEmuLogger Log = SharpEmuLog.For("Pad");
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public string? Device { get; set; }

    public string? DevicePath { get; set; }

    public string? DeviceName { get; set; }

    public List<GamepadProfile> Gamepads { get; set; } = new();

    public Dictionary<string, int[]>? Keyboard { get; set; }

    public bool ImmersiveMouse { get; set; }

    public int MouseSensitivity { get; set; } = DefaultMouseSensitivity;

    public bool InvertMouseY { get; set; }

    [JsonIgnore]
    public bool KeyboardOnly => string.Equals(Device, KeyboardDevice, StringComparison.OrdinalIgnoreCase);

    [JsonIgnore]
    public bool IsDefault => Device is null && Gamepads.Count == 0 && Keyboard is null && !ImmersiveMouse;

    public static InputSettings FromEnvironment() => Parse(Environment.GetEnvironmentVariable(EnvironmentVariable));

    public static InputSettings Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new InputSettings();
        }

        try
        {
            return (JsonSerializer.Deserialize<InputSettings>(json) ?? new InputSettings()).Normalize();
        }
        catch (JsonException exception)
        {
            Log.Warn($"{EnvironmentVariable} does not hold valid input settings, so the default input applies: {exception.Message}");
            return new InputSettings();
        }
    }

    public string? ToEnvironment() => IsDefault ? null : Serialize();

    public string Serialize() => JsonSerializer.Serialize(this, SerializerOptions);

    public InputSettings Clone() => Parse(Serialize());

    public GamepadProfile? Find(string guid) =>
        Gamepads.FirstOrDefault(profile => string.Equals(profile.Guid, guid, StringComparison.OrdinalIgnoreCase));

    public StickDeadZones DeadZonesFor(string? guid) => guid is not null && Find(guid) is { } profile ? profile.DeadZones : default;

    internal TouchPadBindings TouchPadFor(string? guid) => TouchPadBindings.For(guid is null ? null : Find(guid));

    public byte ProfileSlot(string? guid)
    {
        var index = guid is null ? -1 : Gamepads.FindIndex(profile => string.Equals(profile.Guid, guid, StringComparison.OrdinalIgnoreCase));
        return index is >= 0 and < byte.MaxValue ? (byte)(index + 1) : (byte)0;
    }

    public InputSettings Normalize()
    {
        Gamepads = (Gamepads ?? [])
            .OfType<GamepadProfile>()
            .Where(profile => GamepadProfile.IsValidGuid(profile.Guid))
            .GroupBy(profile => profile.Guid, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.Last())
            .ToList();
        foreach (var profile in Gamepads)
        {
            profile.Name ??= string.Empty;
            profile.LeftDeadZone = Math.Clamp(profile.LeftDeadZone, 0, MaximumDeadZone);
            profile.RightDeadZone = Math.Clamp(profile.RightDeadZone, 0, MaximumDeadZone);
            profile.TouchPadLeft = JoystickSource.Parse(profile.TouchPadLeft).Kind == JoystickSourceKind.None ? null : profile.TouchPadLeft;
            profile.TouchPadRight = JoystickSource.Parse(profile.TouchPadRight).Kind == JoystickSourceKind.None ? null : profile.TouchPadRight;
        }

        Keyboard = NormalizeKeys(Keyboard);
        MouseSensitivity = Math.Clamp(MouseSensitivity, MinimumMouseSensitivity, MaximumMouseSensitivity);
        foreach (var profile in Gamepads)
        {
            profile.Keys = NormalizeKeys(profile.Keys) is { Count: > 0 } keys ? keys : null;
        }

        Device = KeyboardOnly ? KeyboardDevice : GamepadProfile.IsValidGuid(Device) ? Device : null;
        if (Device is null || KeyboardOnly || string.IsNullOrEmpty(DevicePath))
        {
            DevicePath = null;
        }

        if (Device is null || KeyboardOnly)
        {
            DeviceName = null;
        }

        return this;
    }

    private static Dictionary<string, int[]>? NormalizeKeys(Dictionary<string, int[]>? keys) =>
        keys?
            .Where(entry => KeyboardLayout.DefaultKeys.ContainsKey(entry.Key))
            .ToDictionary(
                entry => entry.Key,
                entry => (entry.Value ?? []).Where(key => key is > 0 and < 256 && !KeyboardLayout.ReservedKeys.Contains(key)).Distinct().ToArray(),
                StringComparer.Ordinal);
}
