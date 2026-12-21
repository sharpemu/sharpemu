// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.ShaderCompiler.Vulkan;
using Xunit;

namespace SharpEmu.ShaderCompiler.Tests;

public sealed class Wave64LoweringChoiceTests
{
    [Theory]
    // unset (as small): a one-wave workgroup runs its halves side by side. Paired, one host subgroup runs both halves in
    // turn, so a serial one-group kernel waits for every memory access twice (Ghost of Yotei's cs B5783DF9).
    [InlineData(null, 32, false)]
    [InlineData(null, 64, false)]
    [InlineData(null, 65, true)]
    [InlineData(null, 1024, true)]
    // small: a one-wave (or partial-wave) workgroup runs its halves as two host subgroups, a larger one is paired.
    [InlineData("small", 32, false)]
    [InlineData("small", 64, false)]
    [InlineData("small", 65, true)]
    [InlineData("small", 1024, true)]
    [InlineData("1", 64, true)]
    [InlineData("1", 1024, true)]
    [InlineData("0", 64, false)]
    [InlineData("0", 1024, false)]
    public void PairedLanesFollowTheModeAndWorkgroupSize(string? mode, ulong threads, bool paired) =>
        Assert.Equal(paired, Gen5SpirvTranslator.PairsWave64Lanes(mode, threads));
}
