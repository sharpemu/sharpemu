// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.Host;
using SharpEmu.Libs.Pad;
using Xunit;

namespace SharpEmu.Libs.Tests.Pad;

[Collection(HostWindowInputCollection.Name)]
public sealed class PadStickMergeTests
{
    [Fact]
    public void SmallStickDeflectionsReachTheGameWhenNoKeyMovesTheAxis()
    {
        HostWindowInput.Connect();
        try
        {
            HostWindowInput.SetGamepad(
                "Stick test pad",
                new HostGamepadState(true, HostGamepadButtons.None, 133, 124, 128, 128, 0, 0));

            var state = PadExports.ReadHostDialogState();

            Assert.Equal((byte)133, state.LeftX);
            Assert.Equal((byte)124, state.LeftY);
        }
        finally
        {
            HostWindowInput.Disconnect();
        }
    }
}
