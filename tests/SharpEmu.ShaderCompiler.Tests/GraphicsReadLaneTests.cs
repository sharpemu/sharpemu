// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Vulkan;
using Xunit;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.ShaderCompiler.Tests;

public sealed class GraphicsReadLaneTests
{
    // A pixel V_READLANE reads the selected lane of its host subgroup (looked up in a ballot, since a fragment
    // subgroup can be partial), not the reading lane's own value.
    [Fact]
    public void PixelReadLaneReadsTheSelectedLane()
    {
        var program = Program(ReadLane(0, 32, 5, 31), MoveVectorFromScalar(8, 6, 32), EndProgram(16));
        var (plan, resources, layout) = Prepare(program, ShaderStage.Pixel);
        var request = new ShaderCompileRequest(plan, resources, layout)
        {
            PixelOutputs = [new Gen5PixelOutputBinding(0, 0, Gen5PixelOutputKind.Float)],
        };

        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        var opcodes = Opcodes(shader.Spirv);
        Assert.Contains((ushort)SpirvOp.GroupNonUniformShuffle, opcodes);
        Assert.Contains((ushort)SpirvOp.GroupNonUniformBallot, opcodes);
        // A lane the host never launched gives every invocation the same present lane's value (found with FindUMsb), not
        // each its own: the scalar result steers branches.
        Assert.True(HasExtendedInstruction(shader.Spirv, 75));
    }

    private static bool HasExtendedInstruction(byte[] spirv, uint number)
    {
        for (var offset = 5 * sizeof(uint); offset < spirv.Length;)
        {
            var instruction = BinaryPrimitives.ReadUInt32LittleEndian(spirv.AsSpan(offset));
            if ((ushort)instruction == (ushort)SpirvOp.ExtInst &&
                BinaryPrimitives.ReadUInt32LittleEndian(spirv.AsSpan(offset + 4 * sizeof(uint))) == number)
            {
                return true;
            }

            offset += checked((int)(instruction >> 16)) * sizeof(uint);
        }

        return false;
    }

    private static HashSet<ushort> Opcodes(byte[] spirv)
    {
        var opcodes = new HashSet<ushort>();
        for (var offset = 5 * sizeof(uint); offset < spirv.Length;)
        {
            var instruction = BinaryPrimitives.ReadUInt32LittleEndian(spirv.AsSpan(offset));
            opcodes.Add((ushort)instruction);
            offset += checked((int)(instruction >> 16)) * sizeof(uint);
        }

        return opcodes;
    }
}
