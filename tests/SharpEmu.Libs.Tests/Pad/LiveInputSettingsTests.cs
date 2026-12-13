// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Diagnostics;
using SharpEmu.Libs.Pad;
using Xunit;

namespace SharpEmu.Libs.Tests.Pad;

[Collection(HostWindowInputCollection.Name)]
public sealed class LiveInputSettingsTests
{
    [Fact]
    public void ALauncherChangeReachesTheNextPadReadOfTheRunningGame()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        const int m = 0x4D;
        using var launcher = InputSettingsChannel.Create();
        using var game = InputSettingsChannel.Open(launcher.Handle)!;
        LiveInputSettings.Attach(game);
        HostWindowInput.Connect();
        try
        {
            HostWindowInput.SetKey(m, true);
            Assert.Equal(0u, PadExports.ReadHostDialogState().Buttons);

            launcher.SendToGame(new InputSettings { Keyboard = new Dictionary<string, int[]> { ["a"] = [m] } }.Normalize());
            LiveInputSettings.Poll(Stopwatch.GetTimestamp() + Stopwatch.Frequency * 60);

            Assert.Equal(OrbisPadButton.Cross, PadExports.ReadHostDialogState().Buttons);
        }
        finally
        {
            HostWindowInput.Disconnect();
            LiveInputSettings.Attach(null);
            LiveInputSettings.Apply(new InputSettings(), sendToLauncher: false);
        }
    }
}
