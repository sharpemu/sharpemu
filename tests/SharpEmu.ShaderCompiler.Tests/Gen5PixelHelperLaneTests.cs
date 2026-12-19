// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Vulkan;
using Xunit;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.ShaderCompiler.Tests;

public sealed class Gen5PixelHelperLaneTests
{
    private const uint HelperInvocation = 23;

    // A helper's memory atomic returns an undefined value: a lock taken by compare-swap must not wait on helpers.
    [Theory]
    [InlineData("ImageAtomicCmpswap", 3u)]
    [InlineData("ImageAtomicAdd", 1u)]
    public void APixelMemoryAtomicStartsWithOnlyCoveredLanesInExec(string opcode, uint dmask)
    {
        var shader = Compile(ShaderStage.Pixel, Image(0, opcode, 0, dmask: dmask, vectorAddress: 1));

        Assert.Contains(HelperInvocation, BuiltIns(shader));
    }

    [Fact]
    public void APixelProgramWithoutAtomicsKeepsHelpersInExec()
    {
        var shader = Compile(ShaderStage.Pixel, Image(0, "ImageLoad", 0, dmask: 1, vectorAddress: 1));

        Assert.DoesNotContain(HelperInvocation, BuiltIns(shader));
    }

    private static byte[] Compile(ShaderStage stage, params Gen5ShaderInstruction[] instructions)
    {
        var program = Program([.. instructions, EndProgram((uint)instructions.Length * 8)]);
        var (plan, resources, layout) = Prepare(program, stage);
        var request = new ShaderCompileRequest(plan, resources, layout)
        {
            PixelOutputs = [new Gen5PixelOutputBinding(0, 0, Gen5PixelOutputKind.Float)],
        };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        return shader.Spirv;
    }

    // The BuiltIn values of every OpDecorate in the module.
    private static HashSet<uint> BuiltIns(byte[] spirv)
    {
        const ushort Decorate = 71;
        const uint BuiltIn = 11;
        var builtIns = new HashSet<uint>();
        for (var offset = 20; offset + 4 <= spirv.Length;)
        {
            var word = BitConverter.ToUInt32(spirv, offset);
            var count = (int)(word >> 16);
            if (count == 0)
            {
                break;
            }

            if ((ushort)word == Decorate && count == 4 && BitConverter.ToUInt32(spirv, offset + 8) == BuiltIn)
            {
                builtIns.Add(BitConverter.ToUInt32(spirv, offset + 12));
            }

            offset += count * 4;
        }

        return builtIns;
    }
}
