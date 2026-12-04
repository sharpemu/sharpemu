// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.Host;
using SharpEmu.Libs.Overlay;

namespace SharpEmu.Libs.Pad;

internal static class SystemDialogInput
{
    internal const uint InterceptedButton = 0x80000000;

    private static readonly System.Collections.Concurrent.ConcurrentQueue<int> Keys = new();
    private static readonly System.Collections.Concurrent.ConcurrentQueue<string> Texts = new();
    private static readonly System.Collections.Concurrent.ConcurrentQueue<int> MenuKeys = new();
    private static int _capturing;
    private static int _wantsText;
    private static int _menuActive;
    private static uint _residualButtons;
    private static uint _menuResidualButtons;

    internal static bool Capturing => Volatile.Read(ref _capturing) != 0;

    internal static bool MenuActive => Volatile.Read(ref _menuActive) != 0;

    internal static bool WantsText => Volatile.Read(ref _wantsText) != 0 && !MenuActive;

    internal static uint MenuResidualButtons => Volatile.Read(ref _menuResidualButtons);

    internal static void BeginMenu()
    {
        MenuKeys.Clear();
        Volatile.Write(ref _menuActive, 1);
    }

    internal static void EndMenu()
    {
        var state = PadExports.ReadHostDialogState();
        Volatile.Write(ref _residualButtons, Volatile.Read(ref _residualButtons) | state.Buttons);
        Volatile.Write(ref _menuResidualButtons, state.ControllerButtons);
        PadExports.DiscardUnreadStates();
        MenuKeys.Clear();
        Volatile.Write(ref _menuActive, 0);
    }

    internal static void TakeMenuKeys(List<int> keys)
    {
        while (MenuKeys.TryDequeue(out var key))
        {
            keys.Add(key);
        }
    }

    internal static PadState MaskMenuResidual(in PadState state)
    {
        var residual = Volatile.Read(ref _menuResidualButtons);
        if (residual == 0)
        {
            return state;
        }

        var held = residual & state.ControllerButtons;
        Interlocked.CompareExchange(ref _menuResidualButtons, held, residual);
        return held == 0 ? state : state with { ControllerButtons = state.ControllerButtons & ~held };
    }

    internal static void Capture(bool wantsText = false)
    {
        Keys.Clear();
        Texts.Clear();
        Volatile.Write(ref _wantsText, wantsText ? 1 : 0);
        Volatile.Write(ref _capturing, 1);
    }

    internal static void OnText(string text)
    {
        if (Capturing && WantsText && !string.IsNullOrEmpty(text))
        {
            Texts.Enqueue(text);
        }
    }

    internal static void TakeTexts(List<string> texts)
    {
        while (Texts.TryDequeue(out var text))
        {
            texts.Add(text);
        }
    }

    internal static OverlayInputScheme CurrentScheme() => PadExports.ConnectedGamepadType() switch
    {
        null => OverlayInputScheme.Keyboard,
        HostGamepadType.DualSense or HostGamepadType.DualShock4 => OverlayInputScheme.PlayStation,
        _ => OverlayInputScheme.Xbox,
    };

    internal static void OnKeyDown(int virtualKey)
    {
        if (MenuActive)
        {
            MenuKeys.Enqueue(virtualKey);
        }
        else if (Capturing)
        {
            Keys.Enqueue(virtualKey);
        }
    }

    internal static void TakeKeys(List<int> keys)
    {
        while (Keys.TryDequeue(out var key))
        {
            keys.Add(key);
        }
    }

    internal static void Release()
    {
        Volatile.Write(ref _residualButtons, PadExports.ReadSystemDialogState().Buttons);
        PadExports.DiscardUnreadStates();
        Volatile.Write(ref _wantsText, 0);
        Texts.Clear();
        Volatile.Write(ref _capturing, 0);
    }

    internal static PadState Filter(in PadState state)
    {
        if (Capturing || MenuActive)
        {
            return state with
            {
                Buttons = InterceptedButton,
                LeftX = 128,
                LeftY = 128,
                RightX = 128,
                RightY = 128,
                L2 = 0,
                R2 = 0,
                Motion = default,
                Touch = default,
            };
        }

        var residual = Volatile.Read(ref _residualButtons);
        if (residual == 0)
        {
            return state;
        }

        var held = residual & state.Buttons;
        Interlocked.CompareExchange(ref _residualButtons, held, residual);
        return held == 0 ? state : state with { Buttons = state.Buttons & ~held };
    }
}
