// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Vulkan;
using Xunit;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.ShaderCompiler.Tests.Resources;

// A store through a device address marks its page once per subgroup, by the lane the subgroup elects. A pixel shader's
// helper invocations store nothing and their atomics have no effect, so they take no part in that election: the module
// reads HelperInvocation before it elects, and a compute module, which has no helpers, does not.
public sealed class DeviceStoreMarkTests
{
    private const ulong OutputAddress = 0x2_0000_0000;
    private const uint HelperInvocation = 23;

    [Theory]
    [InlineData(ShaderStage.Pixel, true)]
    [InlineData(ShaderStage.Compute, false)]
    public void OnlyAPixelShaderKeepsHelpersOutOfTheStoreMarkElection(ShaderStage stage, bool excludesHelpers)
    {
        var program = Program(
            MoveScalar(0x00, 14, unchecked((uint)OutputAddress)),
            MoveScalar(0x08, 15, (uint)(OutputAddress >> 32)),
            MoveVector(0x10, 0, 0),
            MoveVector(0x18, 1, 0xCAFE_F00D),
            GlobalMemory(0x20, "GlobalStoreDword", 14, 0, 0, 1),
            EndProgram(0x28));
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(Request(program, stage, userDataCount: 0), out var shader, out var error), error);
        Gen5MipStatisticsTests.ValidateWhenAvailable(shader.Spirv);

        var words = new uint[shader.Spirv.Length / sizeof(uint)];
        Buffer.BlockCopy(shader.Spirv, 0, words, 0, shader.Spirv.Length);
        uint helper = 0;
        var helperLoad = -1;
        var elect = -1;
        var look = -1;
        var loaded = new HashSet<uint>();
        for (var offset = 5; offset < words.Length; offset += (int)(words[offset] >> 16))
        {
            var op = (SpirvOp)(words[offset] & 0xFFFF);
            if (op == SpirvOp.Decorate && words[offset + 2] == (uint)SpirvDecoration.BuiltIn && words[offset + 3] == HelperInvocation)
            {
                helper = words[offset + 1];
            }
            else if (op == SpirvOp.Load && helper != 0 && words[offset + 3] == helper && helperLoad < 0)
            {
                helperLoad = offset;
            }
            else if (op == SpirvOp.GroupNonUniformElect && elect < 0)
            {
                elect = offset;
            }
            else if (op == SpirvOp.AtomicLoad && elect >= 0)
            {
                look = offset;
            }
        }

        Assert.True(elect >= 0, "the store marks its page by an elected lane");
        Assert.True(look >= 0, "the lane sets the bit only when it is not set yet");
        if (excludesHelpers)
        {
            Assert.True(helperLoad >= 0 && helperLoad < elect, "helpers are left out before the election");
        }
        else
        {
            Assert.Equal(0u, helper);
        }
    }
}
