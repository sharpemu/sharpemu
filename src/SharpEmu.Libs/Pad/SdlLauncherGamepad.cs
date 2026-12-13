// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.Host;
using SDL;
using static SDL.SDL3;

namespace SharpEmu.Libs.Pad;

public readonly record struct ConnectedController(uint Id, string Name, string Guid, string? Path, bool IsGamepad);

public sealed class RawControllerInputs
{
    public bool[] Buttons { get; private set; } = [];

    public short[] Axes { get; private set; } = [];

    public byte[] Hats { get; private set; } = [];

    public void CopyTo(RawControllerInputs destination)
    {
        destination.Resize(Buttons.Length, Axes.Length, Hats.Length);
        Buttons.CopyTo(destination.Buttons, 0);
        Axes.CopyTo(destination.Axes, 0);
        Hats.CopyTo(destination.Hats, 0);
    }

    public void Resize(int buttons, int axes, int hats)
    {
        if (Buttons.Length != buttons)
        {
            Buttons = new bool[buttons];
        }

        if (Axes.Length != axes)
        {
            Axes = new short[axes];
        }

        if (Hats.Length != hats)
        {
            Hats = new byte[hats];
        }
    }
}

/// <summary>Cross-platform SDL gamepad polling for launcher navigation.</summary>
public static unsafe class SdlLauncherGamepad
{
    private const SDL_InitFlags InitFlags = SDL_InitFlags.SDL_INIT_GAMEPAD;
    private static readonly object Gate = new();
    private static readonly long GamepadScanTicks = System.Diagnostics.Stopwatch.Frequency / 2;
    private static readonly List<nint> Gamepads = new();
    private static SDL_Joystick* _inspectedJoystick;
    private static SDL_Gamepad* _inspectedGamepad;
    private static uint _inspectedId;
    private static InputSettings _mappings = new();
    private static long _nextGamepadScan;
    private static HostGamepadType _navigationType;
    private static bool _mappingsPending;
    private static bool _mappingsApplied;
    private static bool _initialized;
    private static int _suspended;

    public static void EnsureStarted()
    {
        lock (Gate)
        {
            if (_initialized)
            {
                return;
            }

            SdlGamepadStateReader.EnableSonyHidApi();
            if (!SDL_InitSubSystem(InitFlags))
            {
                Console.Error.WriteLine("[GUI][WARN] SDL gamepad initialization failed.");
                return;
            }

            _initialized = true;
            ApplyPendingMappings();
            OpenNewGamepads();
        }
    }

    /// <summary>
    /// Stops the launcher's own gamepad use and closes its handle, until the matching <see cref="Resume"/>: the gamepad
    /// bridge of a sandboxed game then has every SDL gamepad call of this process to itself. A caller already inside
    /// <see cref="TryGetState"/> finishes first (both take the same lock).
    /// </summary>
    public static void Suspend()
    {
        lock (Gate)
        {
            _suspended++;
            CloseGamepads();
            CloseInspected();
        }
    }

    public static void Resume()
    {
        lock (Gate)
        {
            if (_suspended > 0)
            {
                _suspended--;
            }
        }
    }

    public static bool TryGetState(out HostGamepadState state)
    {
        state = default;
        lock (Gate)
        {
            if (!_initialized || _suspended > 0)
            {
                return false;
            }

            ApplyPendingMappings();
            SDL_UpdateGamepads();
            for (var index = Gamepads.Count - 1; index >= 0; index--)
            {
                var gamepad = (SDL_Gamepad*)Gamepads[index];
                if (!SDL_GamepadConnected(gamepad))
                {
                    SDL_CloseGamepad(gamepad);
                    Gamepads.RemoveAt(index);
                }
            }

            if (Gamepads.Count == 0 || System.Diagnostics.Stopwatch.GetTimestamp() >= _nextGamepadScan)
            {
                OpenNewGamepads();
            }

            if (Gamepads.Count == 0)
            {
                return false;
            }

            state = ReadNavigationState();
            return true;
        }
    }

    public static bool IsNavigating(uint controllerId)
    {
        lock (Gate)
        {
            return IndexOfGamepad((SDL_JoystickID)controllerId) >= 0;
        }
    }

    public static void SetMappings(InputSettings mappings)
    {
        lock (Gate)
        {
            _mappings = mappings;
            _mappingsPending = true;
            ApplyPendingMappings();
        }
    }

    public static bool ListControllers(List<ConnectedController> destination)
    {
        destination.Clear();
        lock (Gate)
        {
            if (!_initialized || _suspended > 0)
            {
                return false;
            }

            using var joysticks = SDL_GetJoysticks();
            for (var index = 0; joysticks is not null && index < joysticks.Count; index++)
            {
                var id = joysticks[index];
                if (SdlGamepadStateReader.GetGuid(id) is not { } guid)
                {
                    continue;
                }

                destination.Add(new ConnectedController(
                    (uint)id,
                    SDL_GetJoystickNameForID(id) ?? guid,
                    guid,
                    SDL_GetJoystickPathForID(id),
                    SDL_IsGamepad(id)));
            }

            return true;
        }
    }

    public static string? GetMapping(uint controllerId)
    {
        lock (Gate)
        {
            return _initialized && _suspended == 0 ? SDL_GetGamepadMappingForID((SDL_JoystickID)controllerId) : null;
        }
    }

    public static bool TryReadController(
        uint controllerId,
        RawControllerInputs inputs,
        GamepadProfile? profile,
        out HostGamepadState state)
    {
        state = default;
        lock (Gate)
        {
            if (!_initialized || _suspended > 0)
            {
                return false;
            }

            var id = (SDL_JoystickID)controllerId;
            if (_inspectedJoystick is null || _inspectedId != controllerId)
            {
                CloseInspected();
                _inspectedJoystick = SDL_OpenJoystick(id);
                _inspectedId = controllerId;
            }

            if (_inspectedJoystick is null || !SDL_JoystickConnected(_inspectedJoystick))
            {
                CloseInspected();
                return false;
            }

            if (SDL_IsGamepad(id))
            {
                if (_inspectedGamepad is null)
                {
                    _inspectedGamepad = SDL_OpenGamepad(id);
                }
            }
            else if (_inspectedGamepad is not null)
            {
                SDL_CloseGamepad(_inspectedGamepad);
                _inspectedGamepad = null;
            }

            inputs.Resize(
                Math.Max(0, SDL_GetNumJoystickButtons(_inspectedJoystick)),
                Math.Max(0, SDL_GetNumJoystickAxes(_inspectedJoystick)),
                Math.Max(0, SDL_GetNumJoystickHats(_inspectedJoystick)));
            for (var button = 0; button < inputs.Buttons.Length; button++)
            {
                inputs.Buttons[button] = SDL_GetJoystickButton(_inspectedJoystick, button);
            }

            for (var axis = 0; axis < inputs.Axes.Length; axis++)
            {
                inputs.Axes[axis] = SDL_GetJoystickAxis(_inspectedJoystick, axis);
            }

            for (var hat = 0; hat < inputs.Hats.Length; hat++)
            {
                inputs.Hats[hat] = SDL_GetJoystickHat(_inspectedJoystick, hat);
            }

            if (_inspectedGamepad is not null)
            {
                state = SdlGamepadStateReader.Read(_inspectedGamepad, profile?.DeadZones ?? default, TouchPadBindings.For(profile));
            }

            return true;
        }
    }

    public static void ReleaseController()
    {
        lock (Gate)
        {
            CloseInspected();
        }
    }

    public static void Shutdown()
    {
        lock (Gate)
        {
            if (!_initialized)
            {
                return;
            }

            CloseGamepads();
            CloseInspected();
            SDL_QuitSubSystem(InitFlags);
            _initialized = false;
        }
    }

    private static HostGamepadState ReadNavigationState()
    {
        var merged = new HostGamepadState(true, HostGamepadButtons.None, 128, 128, 128, 128, 0, 0);
        var activeType = (HostGamepadType?)null;
        foreach (var gamepad in Gamepads)
        {
            var state = SdlGamepadStateReader.Read((SDL_Gamepad*)gamepad);
            if (state.Buttons != HostGamepadButtons.None || Math.Abs(state.LeftX - 128) > 64 || Math.Abs(state.LeftY - 128) > 64)
            {
                activeType ??= state.Type;
            }

            merged = merged with
            {
                Buttons = merged.Buttons | state.Buttons,
                LeftX = Farther(state.LeftX, merged.LeftX),
                LeftY = Farther(state.LeftY, merged.LeftY),
                RightX = Farther(state.RightX, merged.RightX),
                RightY = Farther(state.RightY, merged.RightY),
                LeftTrigger = Math.Max(merged.LeftTrigger, state.LeftTrigger),
                RightTrigger = Math.Max(merged.RightTrigger, state.RightTrigger),
            };
        }

        _navigationType = activeType ?? _navigationType;
        return merged with { Type = _navigationType };
    }

    private static byte Farther(byte candidate, byte current) =>
        Math.Abs(candidate - 128) > Math.Abs(current - 128) ? candidate : current;

    private static void ApplyPendingMappings()
    {
        if (!_initialized || _suspended > 0 || !_mappingsPending)
        {
            return;
        }

        _mappingsPending = false;
        if (_mappingsApplied)
        {
            CloseGamepads();
            CloseInspected();
            SDL_ReloadGamepadMappings();
        }

        SdlGamepadStateReader.AddMappings(_mappings);
        _mappingsApplied = _mappings.Gamepads.Any(profile => profile.SdlMapping is not null);
    }

    private static void OpenNewGamepads()
    {
        _nextGamepadScan = System.Diagnostics.Stopwatch.GetTimestamp() + GamepadScanTicks;
        using var connected = SDL_GetGamepads();
        for (var index = 0; connected is not null && index < connected.Count; index++)
        {
            var id = connected[index];
            if (IndexOfGamepad(id) >= 0)
            {
                continue;
            }

            var gamepad = SDL_OpenGamepad(id);
            if (gamepad is null)
            {
                continue;
            }

            if (Gamepads.Count == 0)
            {
                _navigationType = SdlGamepadStateReader.MapGamepadType(SDL_GetRealGamepadType(gamepad));
            }

            Gamepads.Add((nint)gamepad);
        }
    }

    private static int IndexOfGamepad(SDL_JoystickID id)
    {
        for (var index = 0; index < Gamepads.Count; index++)
        {
            if (SDL_GetGamepadID((SDL_Gamepad*)Gamepads[index]) == id)
            {
                return index;
            }
        }

        return -1;
    }

    private static void CloseGamepads()
    {
        foreach (var gamepad in Gamepads)
        {
            SDL_CloseGamepad((SDL_Gamepad*)gamepad);
        }

        Gamepads.Clear();
    }

    private static void CloseInspected()
    {
        if (_inspectedGamepad is not null)
        {
            SDL_CloseGamepad(_inspectedGamepad);
            _inspectedGamepad = null;
        }

        if (_inspectedJoystick is not null)
        {
            SDL_CloseJoystick(_inspectedJoystick);
            _inspectedJoystick = null;
        }
    }
}
