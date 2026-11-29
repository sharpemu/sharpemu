// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.ShaderCompiler.Vulkan;
using Xunit;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.ShaderCompiler.Tests;

public sealed class Gen5TableBlockPairTests
{
    private const uint AlignedMemoryOperand = 2;
    private const uint MemberDecorateOpcode = 72;

    [Fact]
    public void ATableBlockProgramWithBufferAtomicsReadsItsBuffersCoherently()
    {
        var access = BufferAccess(0, "BufferLoadDwordx2", 4, dwords: 2, vectorData: 2, offsetEnabled: true, vectorAddress: 1);
        access = access with { Control = ((Gen5BufferMemoryControl)access.Control!) with { Glc = true } };
        var program = Program(access, BufferAccess(8, "BufferAtomicAdd", 4, vectorData: 6, offsetEnabled: true, vectorAddress: 7), EndProgram(16));
        var (plan, resources, layout) = Prepare(program, userDataCount: 16, tableBlock: true);
        Assert.True(layout.UsesTableBlock);
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(new ShaderCompileRequest(plan, resources, layout), out var shader, out var error), error);

        var words = new uint[shader.Spirv.Length / sizeof(uint)];
        Buffer.BlockCopy(shader.Spirv, 0, words, 0, shader.Spirv.Length);
        Assert.Equal(1, CountAlignedPairLoads(words));
        Assert.NotEqual(0, CountCoherentMembers(words));
        Gen5MipStatisticsTests.ValidateWhenAvailable(shader.Spirv);
    }

    private static int CountAlignedPairLoads(uint[] words)
    {
        var uints = new HashSet<uint>();
        var pairs = new HashSet<uint>();
        var count = 0;
        for (var offset = 5; offset < words.Length; offset += Math.Max((int)(words[offset] >> 16), 1))
        {
            var length = (int)(words[offset] >> 16);
            var opcode = (SpirvOp)(words[offset] & 0xFFFF);
            if (opcode == SpirvOp.TypeInt && words[offset + 2] == 32)
            {
                uints.Add(words[offset + 1]);
            }
            else if (opcode == SpirvOp.TypeVector && uints.Contains(words[offset + 2]) && words[offset + 3] == 2)
            {
                pairs.Add(words[offset + 1]);
            }
            else if (opcode == SpirvOp.Load && pairs.Contains(words[offset + 1]) && length >= 6 && (words[offset + 4] & AlignedMemoryOperand) != 0 &&
                     words[offset + 5] == 8)
            {
                count++;
            }
        }

        return count;
    }

    private static int CountCoherentMembers(uint[] words)
    {
        var count = 0;
        for (var offset = 5; offset < words.Length; offset += Math.Max((int)(words[offset] >> 16), 1))
        {
            if ((words[offset] & 0xFFFF) == MemberDecorateOpcode && words[offset + 3] == (uint)SpirvDecoration.Coherent)
            {
                count++;
            }
        }

        return count;
    }
}
