// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Kernel;
using Xunit;

namespace SharpEmu.Libs.Tests.Logging;

public sealed class GuestConsoleOutputTests
{
    [Fact]
    public void LimitsInterleavedRepeatsAndPreservesPartialWrites()
    {
        var output = new GuestConsoleOutput();
        using var writer = new StringWriter { NewLine = "\n" };

        output.Write(writer, "status\nresult\n", 0);
        output.Write(writer, "status\nchanged result\nresult\n", 1);
        output.Write(writer, "new ", 2);
        output.Write(writer, "status\n", 3);

        Assert.Equal("status\nresult\nchanged result\nnew status\n", writer.ToString());

        output.Write(writer, "status\n", 1_000);

        Assert.Equal("status\nresult\nchanged result\nnew status\n[GUEST] Suppressed 2 repeated output lines.\nstatus\n",
            writer.ToString());
    }
}
