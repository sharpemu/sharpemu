// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using System.Text;
using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Vulkan;
using Xunit;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.ShaderCompiler.Tests;

public sealed class Gen5FloatContractionTests
{
    // A depth prepass and the pass that tests its depth for equality compute one position in two programs. A driver
    // that fuses a multiply with an add in only one of them moves a vertex by an ulp and the second pass drops the
    // triangle, so programs before rasterization keep each operation's rounding; pixel and compute programs may fuse.
    [Theory]
    [InlineData(ShaderStage.Vertex, true)]
    [InlineData(ShaderStage.Pixel, false)]
    [InlineData(ShaderStage.Compute, false)]
    public void ProgramsBeforeRasterizationKeepEachFloatRounding(ShaderStage stage, bool kept)
    {
        var request = Request(Program(
            Vop2(0, "VMulF32", 2, Gen5Operand.Vector(0), Gen5Operand.Vector(1)),
            Vop2(4, "VAddF32", 3, Gen5Operand.Vector(2), Gen5Operand.Vector(1)),
            Vop2(8, "VSubF32", 4, Gen5Operand.Vector(3), Gen5Operand.Vector(0)),
            Vop3(12, "VFmaF32", 5, Gen5Operand.Vector(0), Gen5Operand.Vector(1), Gen5Operand.Vector(4)),
            EndProgram(20)), stage);
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        var module = ReadInstructions(shader.Spirv);
        var glsl = Assert.Single(module, instruction => instruction.Opcode == SpirvOp.ExtInstImport &&
            Literal(instruction.Operands.AsSpan(1)) == "GLSL.std.450").Operands[0];
        var arithmetic = module.Where(instruction => instruction.Opcode is SpirvOp.FMul or SpirvOp.FAdd or SpirvOp.FSub ||
                instruction.Opcode == SpirvOp.ExtInst && instruction.Operands[2] == glsl && instruction.Operands[3] == 50)
            .Select(instruction => (instruction.Opcode, Result: instruction.Operands[1])).ToArray();
        foreach (var opcode in new[] { SpirvOp.FMul, SpirvOp.FAdd, SpirvOp.FSub, SpirvOp.ExtInst })
            Assert.Contains(arithmetic, operation => operation.Opcode == opcode);
        var decorated = module.Where(instruction => instruction.Opcode == SpirvOp.Decorate && instruction.Operands.Length == 2 &&
            instruction.Operands[1] == (uint)SpirvDecoration.NoContraction).Select(instruction => instruction.Operands[0]).ToList();
        Assert.Equal(decorated.Count, decorated.Distinct().Count());
        Assert.All(arithmetic, operation => Assert.Equal(kept, decorated.Contains(operation.Result)));
        Assert.Equal(kept ? arithmetic.Length : 0, decorated.Count);
    }

    // V_FRACT clamps a fraction that rounds to one at the destination precision to the largest value below one. Where the
    // module preserves NaN the clamp is one compare and one select; its threshold differs from the clamped value, so a driver
    // cannot fold it into a minimum that turns NaN into that value. Otherwise the source bits are classified.
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void FractionClampsBelowOneWithOneCompareWhereNanIsPreserved(bool half, bool preserveNan)
    {
        var (plan, resources, layout) = Prepare(Program(Vop1(0, half ? "VFractF16" : "VFractF32", 0, Gen5Operand.Vector(1)), EndProgram(4)));
        var request = new ShaderCompileRequest(plan, resources, layout) { ShaderSignedZeroInfNanPreserveFloat32Supported = preserveNan };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        var module = ReadInstructions(shader.Spirv);
        uint? Constant(uint id) => module.Where(instruction => instruction.Opcode == SpirvOp.Constant && instruction.Operands[1] == id)
            .Select(instruction => (uint?)instruction.Operands[2]).SingleOrDefault();
        var compares = module.Where(instruction => instruction.Opcode == SpirvOp.FOrdGreaterThanEqual).ToArray();
        if (!preserveNan)
        {
            Assert.Empty(compares);
            Assert.Contains(module, instruction => instruction.Opcode == SpirvOp.Select && Constant(instruction.Operands[4]) == 0x7FC00000);
            return;
        }

        var compare = Assert.Single(compares);
        var select = Assert.Single(module, instruction => instruction.Opcode == SpirvOp.Select && instruction.Operands[2] == compare.Operands[1]);
        Assert.Equal(compare.Operands[2], select.Operands[4]);
        Assert.Equal(BitConverter.SingleToUInt32Bits(half ? 1f - 1f / 4096 : 1f), Constant(compare.Operands[3]));
        Assert.Equal(half ? 0x3F7FE000u : 0x3F7FFFFFu, Constant(select.Operands[3]));
    }

    [Fact]
    public void LogarithmSplitsTheExponentAtTheRoundedMantissaBoundary()
    {
        var (plan, resources, layout) = Prepare(Program(Vop1(0, "VLogF32", 0, Gen5Operand.Vector(1)), EndProgram(4)));
        var request = new ShaderCompileRequest(plan, resources, layout);
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        var module = ReadInstructions(shader.Spirv);
        Assert.Contains(module, i => i.Opcode == SpirvOp.Constant && i.Operands[2] == 0x3F2AAAAB);
        Assert.Single(module, i => i.Opcode == SpirvOp.ShiftRightArithmetic);
        Assert.DoesNotContain(module, i => i.Opcode == SpirvOp.FOrdGreaterThanEqual);
    }

    [Theory]
    [InlineData(0x3F000000u, 1)]
    [InlineData(0xBF000000u, 2)]
    public void FractionOfScaledFractionsKeepsTheClampWhenTheSumCanBeNegative(uint addend, int clamps)
    {
        var (plan, resources, layout) = Prepare(Program(
            Vop1(0, "VFractF32", 2, Gen5Operand.Vector(1)),
            Vop2(4, "VMulF32", 3, Gen5Operand.Vector(2), Gen5Operand.Vector(2)),
            Vop3(8, "VFmaF32", 4, Gen5Operand.Vector(2), Gen5Operand.Vector(3), Gen5Operand.Source(255, addend)),
            Vop1(16, "VFractF32", 0, Gen5Operand.Vector(4)),
            EndProgram(20)));
        var request = new ShaderCompileRequest(plan, resources, layout) { ShaderSignedZeroInfNanPreserveFloat32Supported = true };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        var module = ReadInstructions(shader.Spirv);
        Assert.Equal(2, module.Count(i => i.Opcode == SpirvOp.ExtInst && i.Operands[3] == 10));
        Assert.Equal(clamps, module.Count(i => i.Opcode == SpirvOp.FOrdGreaterThanEqual));
    }

    private static string Literal(ReadOnlySpan<uint> words)
    {
        var bytes = new byte[words.Length * sizeof(uint)];
        for (var index = 0; index < words.Length; index++)
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(index * sizeof(uint)), words[index]);
        var length = Array.IndexOf(bytes, (byte)0);
        return Encoding.ASCII.GetString(bytes, 0, length < 0 ? bytes.Length : length);
    }

    private static List<(SpirvOp Opcode, uint[] Operands)> ReadInstructions(byte[] bytes)
    {
        var words = new uint[bytes.Length / sizeof(uint)];
        for (var index = 0; index < words.Length; index++)
            words[index] = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(index * sizeof(uint)));
        var result = new List<(SpirvOp, uint[])>();
        for (var index = 5; index < words.Length;)
        {
            var count = (int)(words[index] >> 16);
            Assert.InRange(count, 1, words.Length - index);
            result.Add(((SpirvOp)(words[index] & 0xFFFF), words.AsSpan(index + 1, count - 1).ToArray()));
            index += count;
        }
        return result;
    }
}
