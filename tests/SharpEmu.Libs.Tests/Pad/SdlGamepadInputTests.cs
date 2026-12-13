// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.Host;
using SharpEmu.Libs.Pad;
using SDL;
using Xunit;
using static SDL.SDL3;

namespace SharpEmu.Libs.Tests.Pad;

[Collection(SdlGamepadInputCollection.Name)]
public sealed unsafe class SdlGamepadInputTests : IDisposable
{
    private static readonly string[] HostDrivers =
    [
        "SDL_JOYSTICK_HIDAPI", "SDL_JOYSTICK_RAWINPUT", "SDL_JOYSTICK_DIRECTINPUT", "SDL_XINPUT_ENABLED",
        "SDL_JOYSTICK_WGI", "SDL_JOYSTICK_GAMEINPUT", "SDL_JOYSTICK_MFI", "SDL_JOYSTICK_IOKIT",
    ];

    private readonly List<SDL_JoystickID> _attached = new();

    public SdlGamepadInputTests()
    {
        foreach (var hint in HostDrivers)
        {
            SDL_SetHint(hint, "0");
        }

        Assert.True(SDL_InitSubSystem(SDL_InitFlags.SDL_INIT_GAMEPAD));
    }

    public void Dispose()
    {
        foreach (var id in _attached)
        {
            SDL_DetachVirtualJoystick(id);
        }

        SDL_QuitSubSystem(SDL_InitFlags.SDL_INIT_GAMEPAD);
        foreach (var hint in HostDrivers)
        {
            SDL_ResetHint(hint);
        }
    }

    [Fact]
    public void MappingTurnsAGenericJoystickIntoThePs5InputsItBinds()
    {
        var id = Attach("SharpEmu mapping test stick", SDL_JoystickType.SDL_JOYSTICK_TYPE_UNKNOWN, 0, 0);
        Assert.False(SDL_IsGamepad(id));

        SdlGamepadStateReader.AddMappings(new InputSettings
        {
            Gamepads =
            [
                new GamepadProfile
                {
                    Guid = SdlGamepadStateReader.GetGuid(id)!,
                    Name = "Mapping test stick",
                    Bindings = "a:b3,lefttrigger:+a2,leftx:a0~,dpup:h0.1",
                },
            ],
        });
        Assert.True(SDL_IsGamepad(id));

        var joystick = SDL_OpenJoystick(id);
        var gamepad = SDL_OpenGamepad(id);
        try
        {
            SDL_SetJoystickVirtualButton(joystick, 3, true);
            SDL_SetJoystickVirtualAxis(joystick, 2, short.MaxValue);
            SDL_SetJoystickVirtualAxis(joystick, 0, short.MinValue);
            SDL_SetJoystickVirtualHat(joystick, 0, (byte)SDL_HAT_UP);
            SDL_UpdateGamepads();

            var state = SdlGamepadStateReader.Read(gamepad);
            Assert.Equal(HostGamepadButtons.Cross | HostGamepadButtons.Up | HostGamepadButtons.L2, state.Buttons);
            Assert.Equal((byte)255, state.LeftTrigger);
            Assert.Equal((byte)255, state.LeftX);
            Assert.Equal((byte)128, state.LeftY);
        }
        finally
        {
            SDL_CloseGamepad(gamepad);
            SDL_CloseJoystick(joystick);
        }
    }

    [Fact]
    public void TheChosenControllerOpensWhenAPs5PadIsAlsoConnected()
    {
        var dualSense = Attach("SharpEmu test DualSense", SDL_JoystickType.SDL_JOYSTICK_TYPE_GAMEPAD, 0x054C, 0x0CE6);
        var chosen = Attach("SharpEmu test pad", SDL_JoystickType.SDL_JOYSTICK_TYPE_GAMEPAD, 0x1209, 0x0001);
        Assert.Equal(SDL_GamepadType.SDL_GAMEPAD_TYPE_PS5, SDL_GetRealGamepadTypeForID(dualSense));

        var gamepad = SdlGamepadStateReader.OpenPreferredGamepad(new InputSettings { Device = SdlGamepadStateReader.GetGuid(chosen) });
        try
        {
            Assert.Equal(chosen, SDL_GetGamepadID(gamepad));
        }
        finally
        {
            SDL_CloseGamepad(gamepad);
        }
    }

    [Fact]
    public void ATouchPadHalfBindingPressesTheTouchPadOnThatHalf()
    {
        var id = Attach("SharpEmu touch test pad", SDL_JoystickType.SDL_JOYSTICK_TYPE_GAMEPAD, 0x1209, 0x0002);
        var profile = new GamepadProfile { Guid = SdlGamepadStateReader.GetGuid(id)!, TouchPadRight = "b5" };
        var joystick = SDL_OpenJoystick(id);
        var gamepad = SDL_OpenGamepad(id);
        HostWindowInput.Connect();
        try
        {
            SDL_SetJoystickVirtualButton(joystick, 5, true);
            SDL_UpdateGamepads();
            var state = SdlGamepadStateReader.Read(gamepad, default, TouchPadBindings.For(profile));
            HostWindowInput.SetGamepad("Touch test pad", state);

            var pad = PadExports.ReadHostDialogState();

            Assert.Equal(
                HostGamepadButtons.TouchPadRight,
                state.Buttons & (HostGamepadButtons.TouchPadLeft | HostGamepadButtons.TouchPadRight));
            Assert.Equal(OrbisPadButton.TouchPad, pad.Buttons & OrbisPadButton.TouchPad);
            Assert.Equal(new HostTouchPoint(true, 0, 0.75f, 0.5f), pad.Touch.First);
            Assert.False(pad.Touch.Second.Active);
        }
        finally
        {
            HostWindowInput.Disconnect();
            SDL_CloseGamepad(gamepad);
            SDL_CloseJoystick(joystick);
        }
    }

    private SDL_JoystickID Attach(string name, SDL_JoystickType type, ushort vendor, ushort product)
    {
        SDL_INIT_INTERFACE(out SDL_VirtualJoystickDesc description);
        description.type = (ushort)type;
        description.vendor_id = vendor;
        description.product_id = product;
        description.naxes = 6;
        description.nbuttons = 15;
        description.nhats = 1;
        var utf8 = System.Text.Encoding.UTF8.GetBytes(name + "\0");
        SDL_JoystickID id;
        fixed (byte* text = utf8)
        {
            description.name = text;
            id = SDL_AttachVirtualJoystick(&description);
        }

        Assert.NotEqual(default, id);
        _attached.Add(id);
        return id;
    }
}

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class SdlGamepadInputCollection
{
    public const string Name = "SDL gamepad input";
}
