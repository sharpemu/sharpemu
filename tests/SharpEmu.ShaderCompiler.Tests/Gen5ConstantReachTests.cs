// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.ShaderCompiler.Vulkan;
using Xunit;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.ShaderCompiler.Tests;

public sealed class Gen5ConstantReachTests
{
    private const int PastTheCap = (int)ShaderCompileRequest.MaxConstantReach * sizeof(uint);

    [Fact]
    public void TheReachOfABufferIsItsLastWordReadAtAConstantOffset()
    {
        var request = Compile(true, ScalarBufferLoad(0, 0, 32, 4, 16), ScalarBufferLoad(8, 0, 36, 2), ScalarBufferLoad(16, 4, 40, 1, 96), EndProgram(24));
        Assert.Equal([8u, 25u], request.ConstantReach);
    }

    [Fact]
    public void WordsAtOtherOffsetsHaveNoReach()
    {
        Assert.Equal([0u], Compile(true, ScalarBufferLoad(0, 0, 32, 4, 16, dynamicOffsetRegister: 12), EndProgram(8)).ConstantReach);
        Assert.Equal([1u], Compile(true, ScalarBufferLoad(0, 0, 32), ScalarBufferLoad(8, 0, 33, 1, PastTheCap), EndProgram(16)).ConstantReach);
        Assert.Equal([0u], Compile(true, ScalarBufferLoad(0, 0, 32), BufferStore(8, 0), EndProgram(16)).ConstantReach);
    }

    [Fact]
    public void OnlyAHostThatBoundsConstantsHasTheirChecksLeftOut()
    {
        Gen5ShaderInstruction[] program = [ScalarBufferLoad(0, 0, 32, 4, 16), ScalarBufferLoad(8, 0, 36, 1, 64), EndProgram(16)];
        var (bounded, checkedAlways) = (Compile(true, program), Compile(false, program));
        Assert.Empty(checkedAlways.ConstantReach);
        Assert.Equal(Comparisons(Compile(true, ScalarBufferLoad(0, 0, 32), EndProgram(8))), Comparisons(bounded));
        Assert.True(Comparisons(checkedAlways) > Comparisons(bounded));
        Assert.Equal(Comparisons(checkedAlways), Comparisons(Compile(true, [.. program[..2].Select(static load => load with { Control = Dynamic(load) }), program[2]])));
    }

    private static Gen5ScalarMemoryControl Dynamic(Gen5ShaderInstruction load) => (Gen5ScalarMemoryControl)load.Control! with { DynamicOffsetRegister = 12 };

    private static ShaderCompileRequest Compile(bool hostBoundsConstants, params Gen5ShaderInstruction[] instructions)
    {
        var (plan, resources, layout) = Prepare(Program(instructions), userDataCount: 16, tableBlock: true, hostBoundsConstants: hostBoundsConstants);
        Assert.True(layout.UsesTableBlock);
        return new ShaderCompileRequest(plan, resources, layout);
    }

    private static int Comparisons(ShaderCompileRequest request)
    {
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        Gen5MipStatisticsTests.ValidateWhenAvailable(shader.Spirv);
        var words = new uint[shader.Spirv.Length / sizeof(uint)];
        Buffer.BlockCopy(shader.Spirv, 0, words, 0, shader.Spirv.Length);
        var count = 0;
        for (var offset = 5; offset < words.Length; offset += Math.Max((int)(words[offset] >> 16), 1))
        {
            if ((SpirvOp)(words[offset] & 0xFFFF) == SpirvOp.ULessThan) count++;
        }

        return count;
    }
}
