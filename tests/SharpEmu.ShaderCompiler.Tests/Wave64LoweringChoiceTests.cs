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

    // A one-wave kernel that reads images and hardly any buffer is paired; one buffer access costs twice when paired, so a
    // kernel with many of them, or without an image, stays emulated. The mode still decides when it is set.
    [Theory]
    [InlineData(null, 1, 18, true)]
    [InlineData(null, 1, 19, false)]
    [InlineData(null, 0, 1, false)]
    [InlineData("small", 1, 0, true)]
    [InlineData("0", 1, 0, false)]
    public void OneWaveImageKernelsArePaired(string? mode, int images, int bufferAccesses, bool paired)
    {
        var instructions = new List<Gen5ShaderInstruction>();
        void Add(string opcode, Gen5InstructionControl control) => instructions.Add(new((uint)instructions.Count * 8,
            Gen5ShaderEncoding.Mimg, opcode, [0, 0], [], [], control));
        for (var i = 0; i < images; i++)
        {
            Add("ImageLoad", new Gen5ImageControl(1, 0, [], 0, 0, 0, 1, false, false, false, false, false));
        }

        for (var i = 0; i < bufferAccesses; i++)
        {
            Add(i % 2 == 0 ? "BufferLoadDword" : "GlobalLoadDword", i % 2 == 0
                ? new Gen5BufferMemoryControl(1, 0, 0, 0, 0, false, false, false, false)
                : new Gen5GlobalMemoryControl(1, 0, 0, 0, 0, 0, false, false));
        }

        Assert.Equal(paired, Gen5SpirvTranslator.PairsWave64Lanes(mode, 64, new Gen5ShaderProgram(0x1000, instructions)));
    }
}
