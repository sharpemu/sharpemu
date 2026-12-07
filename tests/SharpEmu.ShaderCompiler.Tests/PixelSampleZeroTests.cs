// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Tests.Resources;
using SharpEmu.ShaderCompiler.Vulkan;
using Xunit;

namespace SharpEmu.ShaderCompiler.Tests;

// A pixel program the guest shades once per pixel while PA_SC_AA_CONFIG declares more samples than the host rasterizes reads
// its sample inputs at sample 0's programmed location (PixelSampleZero).
public sealed class PixelSampleZeroTests
{
    // Horizon Zero Dawn: sample 0 at x = -4/16 on the even rows (X0Y0, X1Y0) and +4/16 on the odd rows (X0Y1, X1Y1).
    private static readonly uint[] HorizonLocations =
        [0x0Cu, 0x4C80u, 0u, 0u, 0x0Cu, 0u, 0u, 0u, 0x04u, 0u, 0u, 0u, 0x04u, 0u, 0u, 0u];

    private const uint InterpolateAtSample = 77, InterpolateAtOffset = 78;
    private const uint PerspectiveSample = 1u << 0;
    private const uint PositionX = 1u << 8;
    private const uint PositionY = 1u << 9;
    private const uint IteratedSamplePosition = 2u << 16;

    [Fact]
    public void PackLocations_TakesSampleZeroOfEachQuadPosition()
    {
        Assert.Equal(0x04040C0Cu, PixelSampleZero.PackLocations(HorizonLocations));
        Assert.Equal(0u, PixelSampleZero.PackLocations([]));
    }

    [Fact]
    public void Offset_SelectsByQuadPositionAndDecodesTheSignedNibbles()
    {
        var state = PixelSampleZero.PackLocations(HorizonLocations);
        Assert.Equal((-0.25f, 0f), PixelSampleZero.Offset(state, 0, 0));
        Assert.Equal((-0.25f, 0f), PixelSampleZero.Offset(state, 1, 4));
        Assert.Equal((0.25f, 0f), PixelSampleZero.Offset(state, 0, 1));
        Assert.Equal((0.25f, 0f), PixelSampleZero.Offset(state, 3, 3));
        // 0xF8 holds X = -8/16 (bits 3:0) and Y = -1/16 (bits 7:4); 0x7 is +7/16.
        Assert.Equal((-0.5f, -0.0625f), PixelSampleZero.Offset(0xF8u, 0, 0));
        Assert.Equal((0.4375f, 0f), PixelSampleZero.Offset(0x7u << 24, 1, 1));
    }

    [Theory]
    // Checkerboard: two coverage samples, one raster sample, one shader iteration per pixel.
    [InlineData(2u, 1u, false, false, true)]
    // A real multisampled draw keeps sample-rate interpolation.
    [InlineData(2u, 2u, false, false, false)]
    [InlineData(1u, 1u, false, false, false)]
    // PS_ITER_SAMPLE shades every sample.
    [InlineData(2u, 1u, false, true, false)]
    // Mixed color and depth sample counts shade once per pixel.
    [InlineData(4u, 4u, true, false, true)]
    [InlineData(4u, 4u, true, true, false)]
    public void ReadsSampleZero_OnlyWhenTheAaSamplesAreNotRasterized(uint aaSamples, uint rasterSamples, bool mixed, bool iterate, bool expected) =>
        Assert.Equal(expected, PixelSampleZero.ReadsSampleZero(aaSamples, rasterSamples, mixed, iterate));

    [Theory]
    [InlineData(PerspectiveSample, 0x01020000u, true, false)]
    [InlineData(PerspectiveSample | PositionX | PositionY, 0x01020000u, true, true)]
    [InlineData(PerspectiveSample | PositionX | PositionY, 0x01000000u, true, false)]
    [InlineData(PositionX, 0x01020000u, false, true)]
    [InlineData(PositionX, 0x01000000u, false, false)]
    [InlineData(1u << 1, 0x01020000u, false, false)]
    public void Create_MovesOnlyTheInputsTheProgramReads(uint inputs, uint barycentricControl, bool barycentrics, bool position)
    {
        var state = PixelSampleZero.Create(true, HorizonLocations, inputs, inputs, barycentricControl);
        Assert.Equal(barycentrics, PixelSampleZero.InterpolatesBarycentrics(state));
        Assert.Equal(position, PixelSampleZero.MovesPosition(state));
        Assert.Equal(barycentrics || position, state != 0);
        Assert.Equal(0ul, PixelSampleZero.Create(false, HorizonLocations, inputs, inputs, barycentricControl));
        // An input the hardware does not enable is not read.
        Assert.Equal(0ul, PixelSampleZero.Create(true, HorizonLocations, inputs, 0, barycentricControl));
    }

    [Fact]
    public void SampleRateBarycentrics_InterpolateAtTheQuadPositionsOffset_WithoutASampleId()
    {
        var state = PixelSampleZero.Create(true, HorizonLocations, PerspectiveSample, PerspectiveSample, 0x01020000u);
        var request = Request(PerspectiveSample, state);
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        var instructions = Instructions(shader.Spirv);
        Assert.DoesNotContain(instructions, instruction => instruction.Opcode == SpirvOp.Decorate &&
            instruction.Operands[1] == (uint)SpirvDecoration.BuiltIn && instruction.Operands[2] == (uint)SpirvBuiltIn.SampleId);
        Assert.DoesNotContain(instructions, instruction => instruction.Opcode == SpirvOp.Capability &&
            instruction.Operands[0] == (uint)SpirvCapability.SampleRateShading);
        Assert.DoesNotContain(instructions, instruction => instruction.Opcode == SpirvOp.ExtInst && instruction.Operands[3] == InterpolateAtSample);
        Assert.Contains(instructions, instruction => instruction.Opcode == SpirvOp.ExtInst && instruction.Operands[3] == InterpolateAtOffset);
        var floats = FloatConstants(instructions);
        Assert.Contains(-0.25f, floats);
        Assert.Contains(0.25f, floats);
    }

    [Fact]
    public void SampleRateBarycentrics_KeepTheSampleIdWhenTheAaSamplesAreRasterized()
    {
        var request = Request(PerspectiveSample, 0);
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        var instructions = Instructions(shader.Spirv);
        Assert.Contains(instructions, instruction => instruction.Opcode == SpirvOp.Decorate &&
            instruction.Operands[1] == (uint)SpirvDecoration.BuiltIn && instruction.Operands[2] == (uint)SpirvBuiltIn.SampleId);
        Assert.Contains(instructions, instruction => instruction.Opcode == SpirvOp.ExtInst && instruction.Operands[3] == InterpolateAtSample);
    }

    [Fact]
    public void IteratedSamplePosition_AddsTheOffsetToTheWindowPosition()
    {
        const uint inputs = PositionX | PositionY;
        var moved = PixelSampleZero.Create(true, HorizonLocations, inputs, inputs, IteratedSamplePosition);
        var centered = PixelSampleZero.Create(true, HorizonLocations, inputs, inputs, 0x01000000u);
        Assert.Equal(0ul, centered);
        Assert.True(PixelSampleZero.MovesPosition(moved));
        Assert.False(PixelSampleZero.InterpolatesBarycentrics(moved));
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(Request(inputs, moved), out var movedShader, out var movedError), movedError);
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(Request(inputs, centered), out var centeredShader, out var centeredError), centeredError);
        var movedFloats = FloatConstants(Instructions(movedShader.Spirv));
        Assert.Contains(-0.25f, movedFloats);
        Assert.Contains(0.25f, movedFloats);
        var centeredFloats = FloatConstants(Instructions(centeredShader.Spirv));
        Assert.DoesNotContain(-0.25f, centeredFloats);
        Assert.DoesNotContain(0.25f, centeredFloats);
    }

    private sealed record Instruction(SpirvOp Opcode, uint[] Operands);

    private static ShaderCompileRequest Request(uint inputs, ulong sampleZero)
    {
        var interpolation = new Gen5ShaderInstruction(0, Gen5ShaderEncoding.Vintrp, "VInterpMovF32",
            [0u], [Gen5Operand.Vector(0)], [Gen5Operand.Vector(4)], new Gen5InterpolationControl(1, 2));
        var program = ResourceTestProgram.Program(interpolation, ResourceTestProgram.EndProgram(4));
        var (plan, resources, layout) = ResourceTestProgram.Prepare(program, ShaderStage.Pixel, userDataCount: 0);
        return new ShaderCompileRequest(plan, resources, layout)
        {
            PixelInputAddress = inputs,
            PixelInputEnable = inputs,
            PixelInputCntl = [0, 0x401u],
            PixelCustomInterpolationMask = 2u,
            PixelSampleZeroState = sampleZero,
        };
    }

    private static List<float> FloatConstants(List<Instruction> instructions) =>
        instructions.Where(instruction => instruction.Opcode == SpirvOp.Constant && instruction.Operands.Length == 3)
            .Select(instruction => BitConverter.UInt32BitsToSingle(instruction.Operands[2])).ToList();

    private static List<Instruction> Instructions(byte[] code)
    {
        var words = new uint[code.Length / 4];
        Buffer.BlockCopy(code, 0, words, 0, code.Length);
        var result = new List<Instruction>();
        for (var index = 5; index < words.Length;)
        {
            var count = (int)(words[index] >> 16);
            result.Add(new Instruction((SpirvOp)(words[index] & 0xFFFF), words[(index + 1)..(index + count)]));
            index += count;
        }
        return result;
    }
}
