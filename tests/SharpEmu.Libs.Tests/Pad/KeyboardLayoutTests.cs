// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.Host;
using SharpEmu.Libs.Pad;
using Xunit;

namespace SharpEmu.Libs.Tests.Pad;

[Collection(HostWindowInputCollection.Name)]
public sealed class KeyboardLayoutTests
{
    [Fact]
    public void ACustomLayoutDrivesThePs5InputsItBinds()
    {
        const int space = 0x20;
        const int m = 0x4D;
        const int leftShift = 0xA0;
        const int z = 0x5A;
        var layout = new KeyboardLayout(new Dictionary<string, int[]>
        {
            ["a"] = [space],
            ["+leftx"] = [m],
            ["lefttrigger"] = [leftShift],
        });

        HostWindowInput.Connect();
        try
        {
            foreach (var key in new[] { space, m, leftShift, z })
            {
                HostWindowInput.SetKey(key, true);
            }

            var state = layout.Read(new WindowHostInput());

            Assert.Equal(OrbisPadButton.Cross | OrbisPadButton.L2, state.Buttons);
            Assert.Equal((byte)255, state.LeftX);
            Assert.Equal((byte)128, state.LeftY);
            Assert.Equal((byte)255, state.L2);
            Assert.False(state.TouchPadLeft || state.TouchPadRight);
        }
        finally
        {
            HostWindowInput.Disconnect();
        }
    }
}
