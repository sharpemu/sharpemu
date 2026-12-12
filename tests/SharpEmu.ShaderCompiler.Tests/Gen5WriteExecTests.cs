// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using Xunit;

namespace SharpEmu.ShaderCompiler.Tests;

public sealed class Gen5WriteExecTests
{
    [Theory]
    [InlineData(0xbe843904u, "SAndn1WrexecB64")]
    [InlineData(0xbe843a04u, "SAndn2WrexecB64")]
    [InlineData(0xbe844604u, "SAndn1WrexecB32")]
    [InlineData(0xbe844704u, "SAndn2WrexecB32")]
    public void DecodesWriteExecOpcodes(uint word, string opcode)
    {
        var program = DecodeHarness.Decode(word, 0xbf810000);
        var instruction = program.Instructions[0];
        Assert.Equal(opcode, instruction.Opcode);
        Assert.Equal(Gen5Operand.Scalar(4), Assert.Single(instruction.Sources));
        Assert.Equal(Gen5Operand.Scalar(4), Assert.Single(instruction.Destinations));
    }
}
