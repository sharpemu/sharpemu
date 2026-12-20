// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Diagnostics;
using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Tests.Resources;
using SharpEmu.ShaderCompiler.Vulkan;
using Xunit;

namespace SharpEmu.ShaderCompiler.Tests;

public sealed class Gen5InterpolationParameterTests
{
    [Theory]
    [InlineData(0x2000u, 0x2000u, 0u, true)]
    [InlineData(0x3002u, 0x3002u, 3u, true)]
    [InlineData(0x3f02u, 0x2000u, 7u, true)]
    [InlineData(0x2000u, 0u, 0u, false)]
    [InlineData(0u, 0x2000u, 0u, false)]
    public void AncillaryInput_PacksLayerAtTheAssignedRegister(
        uint address, uint enable, uint register, bool hasLayer)
    {
        var request = Request(0, false, address, "VInterpP2F32", enabledInputs: enable);
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        var instructions = Instructions(shader.Spirv);
        var layers = instructions.Where(instruction => instruction.Opcode == SpirvOp.Decorate &&
            instruction.Operands[1] == (uint)SpirvDecoration.BuiltIn &&
            instruction.Operands[2] == (uint)SpirvBuiltIn.Layer).ToArray();
        Assert.Equal(hasLayer ? 1 : 0, layers.Length);
        Assert.DoesNotContain(instructions, instruction => instruction.Opcode == SpirvOp.Capability &&
            instruction.Operands[0] == (uint)SpirvCapability.SampleRateShading);
        if (hasLayer)
        {
            var constants = instructions.Where(instruction => instruction.Opcode == SpirvOp.Constant &&
                instruction.Operands.Length == 3).ToDictionary(instruction => instruction.Operands[1], instruction => instruction.Operands[2]);
            var layer = Assert.Single(instructions, instruction => instruction.Opcode == SpirvOp.Load &&
                instruction.Operands[2] == layers[0].Operands[0]).Operands[1];
            var masked = Assert.Single(instructions, instruction => instruction.Opcode == SpirvOp.BitwiseAnd &&
                instruction.Operands[2] == layer && constants[instruction.Operands[3]] == 0x7ff).Operands[1];
            var packed = Assert.Single(instructions, instruction => instruction.Opcode == SpirvOp.ShiftLeftLogical &&
                instruction.Operands[2] == masked && constants[instruction.Operands[3]] == 16).Operands[1];
            var destination = Assert.Single(instructions, instruction => instruction.Opcode == SpirvOp.Store &&
                instruction.Operands[1] == packed).Operands[0];
            var name = Assert.Single(instructions, instruction => instruction.Opcode == SpirvOp.Name &&
                instruction.Operands[0] == destination);
            var nameBytes = new byte[(name.Operands.Length - 1) * sizeof(uint)];
            Buffer.BlockCopy(name.Operands, sizeof(uint), nameBytes, 0, nameBytes.Length);
            Assert.Equal($"v{register}", System.Text.Encoding.UTF8.GetString(nameBytes).TrimEnd('\0'));
            Assert.Contains(instructions, instruction => instruction.Opcode == SpirvOp.Capability &&
                instruction.Operands[0] == (uint)SpirvCapability.ShaderLayer);
        }
        ValidateWhenAvailable(shader.Spirv);
    }

    [Theory]
    [InlineData(0u, false, 1u, true)]
    [InlineData(1u, false, 2u, true)]
    [InlineData(2u, false, 0u, false)]
    [InlineData(0u, true, 1u, false)]
    [InlineData(1u, true, 2u, false)]
    [InlineData(2u, true, 0u, false)]
    public void ParameterMove_SelectsVertexAndPreservesCustomData(
        uint selector, bool custom, uint vertex, bool subtractOrigin)
    {
        var request = Request(selector, custom);
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        var instructions = Instructions(shader.Spirv);
        Assert.Contains(instructions, instruction => instruction.Opcode == SpirvOp.Capability &&
            instruction.Operands[0] == (uint)SpirvCapability.FragmentBarycentricKhr);
        var input = Assert.Single(instructions, instruction => instruction.Opcode == SpirvOp.Decorate &&
            instruction.Operands[1] == (uint)SpirvDecoration.PerVertexKhr).Operands[0];
        Assert.DoesNotContain(instructions, instruction => instruction.Opcode == SpirvOp.Decorate &&
            instruction.Operands[0] == input && instruction.Operands[1] == (uint)SpirvDecoration.Flat);
        var firstAccess = instructions.First(instruction => instruction.Opcode == SpirvOp.AccessChain &&
            instruction.Operands[2] == input);
        Assert.Contains(instructions, instruction => instruction.Opcode == SpirvOp.Constant &&
            instruction.Operands[1] == firstAccess.Operands[3] && instruction.Operands[2] == vertex);
        Assert.Equal(subtractOrigin, instructions.Any(instruction => instruction.Opcode == SpirvOp.FSub));
        ValidateWhenAvailable(shader.Spirv);
    }

    [Theory]
    [InlineData(3u)]
    [InlineData(255u)]
    public void ReservedSelector_Fails(uint selector)
    {
        Assert.False(Gen5SpirvTranslator.TryCompileProgram(Request(selector, false), out _, out var error));
        Assert.Contains("reserved interpolation parameter selector", error);
    }

    [Fact]
    public void MixedBarycentricLocations_ShareBuiltIns()
    {
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(Request(2, true, 0x77), out var shader, out var error), error);
        var builtIns = Instructions(shader.Spirv)
            .Where(instruction => instruction.Opcode == SpirvOp.Decorate &&
                instruction.Operands[1] == (uint)SpirvDecoration.BuiltIn)
            .Select(instruction => instruction.Operands[2]).ToArray();
        Assert.Equal(builtIns.Length, builtIns.Distinct().Count());
        Assert.Contains((uint)SpirvBuiltIn.BaryCoordKhr, builtIns);
        Assert.Contains((uint)SpirvBuiltIn.BaryCoordNoPerspKhr, builtIns);
        Assert.Contains((uint)SpirvBuiltIn.SampleId, builtIns);
        ValidateWhenAvailable(shader.Spirv);
    }

    [Theory]
    [InlineData(0x1u, false)]
    [InlineData(0x401u, true)]
    public void FixedFunctionInterpolation_DoesNotRequireBarycentricFeature(uint inputCntl, bool supportsPerVertex)
    {
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(
            Request(0, false, opcode: "VInterpP2F32", inputCntl: inputCntl, supportsPerVertex: supportsPerVertex),
            out var shader, out var error), error);
        var instructions = Instructions(shader.Spirv);
        Assert.DoesNotContain(instructions, instruction => instruction.Opcode == SpirvOp.Capability &&
            instruction.Operands[0] == (uint)SpirvCapability.FragmentBarycentricKhr);
        Assert.Equal(supportsPerVertex, instructions.Any(instruction => instruction.Opcode == SpirvOp.Decorate &&
            instruction.Operands[1] == (uint)SpirvDecoration.Flat));
        ValidateWhenAvailable(shader.Spirv);
    }

    [Theory]
    [InlineData(0x01u, 0u, SpirvBuiltIn.BaryCoordKhr, 77u, false, false)]
    [InlineData(0x02u, 0u, SpirvBuiltIn.BaryCoordKhr, 78u, false, false)]
    [InlineData(0x04u, 0u, SpirvBuiltIn.BaryCoordKhr, 76u, false, false)]
    [InlineData(0x10u, 0u, SpirvBuiltIn.BaryCoordNoPerspKhr, 77u, false, false)]
    [InlineData(0x20u, 0u, SpirvBuiltIn.BaryCoordNoPerspKhr, 78u, false, false)]
    [InlineData(0x40u, 0u, SpirvBuiltIn.BaryCoordNoPerspKhr, 76u, false, false)]
    [InlineData(0x02u, 0u, SpirvBuiltIn.BaryCoordKhr, 78u, true, false)]
    [InlineData(0x02u, 0u, SpirvBuiltIn.BaryCoordKhr, 78u, false, true)]
    [InlineData(0x02u, 0u, SpirvBuiltIn.BaryCoordKhr, 78u, true, true)]
    [InlineData(0x42u, 2u, SpirvBuiltIn.BaryCoordNoPerspKhr, 76u, true, true)]
    public void SmoothInterpolation_UsesGuestCoordinatesAndPreservesEqualValues(
        uint modes, uint iRegister, SpirvBuiltIn builtIn, uint interpolateAt, bool sharesParameter, bool distinct)
    {
        const float phase = 47f / 64f;
        var vertices = distinct ? new[] { 2f, 5f, -3f } : new[] { phase, phase, phase };
        var program = ResourceTestProgram.Program(
            new Gen5ShaderInstruction(0, Gen5ShaderEncoding.Vintrp, "VInterpP1F32",
                [iRegister], [Gen5Operand.Vector(iRegister)], [Gen5Operand.Vector(5)], new Gen5InterpolationControl(2, 2)),
            new Gen5ShaderInstruction(4, Gen5ShaderEncoding.Vintrp, "VInterpP2F32",
                [iRegister + 1], [Gen5Operand.Vector(iRegister + 1)], [Gen5Operand.Vector(5)], new Gen5InterpolationControl(2, 2)),
            sharesParameter
                ? new Gen5ShaderInstruction(8, Gen5ShaderEncoding.Vintrp, "VInterpMovF32",
                    [2], [Gen5Operand.Vector(2)], [Gen5Operand.Vector(4)], new Gen5InterpolationControl(1, 2))
                : ResourceTestProgram.Vop1(8, "VMovB32", 4, Gen5Operand.Vector(5)),
            new Gen5ShaderInstruction(12, Gen5ShaderEncoding.Exp, "Exp",
                [0, 0], [Gen5Operand.Vector(5), Gen5Operand.Vector(4), Gen5Operand.Vector(5), Gen5Operand.Vector(5)],
                [], new Gen5ExportControl(0, 0xF, false, true, false)),
            ResourceTestProgram.EndProgram(20));
        var (plan, resources, layout) = ResourceTestProgram.Prepare(program, ShaderStage.Pixel, userDataCount: 0);
        var request = new ShaderCompileRequest(plan, resources, layout)
        {
            PixelInputAddress = modes,
            PixelInputEnable = modes,
            PixelInputCntl = [0, 1, 1],
            PixelOutputs = [new Gen5PixelOutputBinding(0, 0, Gen5PixelOutputKind.Float)],
            SupportsPerVertexPixelInputs = true,
        };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        var instructions = Instructions(shader.Spirv);
        var parameter = Assert.Single(instructions, instruction => instruction.Opcode == SpirvOp.Decorate &&
            instruction.Operands[1] == (uint)SpirvDecoration.Location && instruction.Operands[2] == 1).Operands[0];
        var perVertex = instructions.Any(instruction => instruction.Opcode == SpirvOp.Decorate &&
            instruction.Operands[0] == parameter && instruction.Operands[1] == (uint)SpirvDecoration.PerVertexKhr);
        var barycentric = instructions.SingleOrDefault(instruction => instruction.Opcode == SpirvOp.Decorate &&
            instruction.Operands[1] == (uint)SpirvDecoration.BuiltIn && instruction.Operands[2] == (uint)builtIn)?.Operands[0];
        var barycentrics = instructions.Where(instruction => instruction.Opcode == SpirvOp.Decorate &&
            instruction.Operands[1] == (uint)SpirvDecoration.BuiltIn &&
            instruction.Operands[2] is (uint)SpirvBuiltIn.BaryCoordKhr or (uint)SpirvBuiltIn.BaryCoordNoPerspKhr)
            .Select(instruction => instruction.Operands[0]).ToHashSet();

        foreach (var (i, j) in new[] { (1f / 27f, 5f / 31f), (3f / 27f, 1f / 31f), (0.375f, 0.25f) })
        {
            var partial = vertices[0] + i * (vertices[1] - vertices[0]);
            var expected = partial + j * (vertices[2] - vertices[0]);
            var executor = new SpirvExecutor(shader.Spirv)
            {
                InputWord = (id, path) => id == parameter ? path switch
                {
                    ".0.2" => BitConverter.SingleToUInt32Bits(vertices[0]),
                    ".1.2" => BitConverter.SingleToUInt32Bits(vertices[1]),
                    ".2.2" => BitConverter.SingleToUInt32Bits(vertices[2]),
                    // The captured fixed-function input landed one ULP above the constant phase.
                    ".2" => BitConverter.SingleToUInt32Bits(distinct ? expected : MathF.BitIncrement(phase)),
                    _ => null,
                } : barycentrics.Contains(id) ? path switch
                {
                    ".0" => BitConverter.SingleToUInt32Bits(id == barycentric ? (float)(1.0 - i - j) : 0.5f),
                    ".1" => BitConverter.SingleToUInt32Bits(id == barycentric ? i : 0.25f),
                    ".2" => BitConverter.SingleToUInt32Bits(id == barycentric ? j : 0.25f),
                    _ => null,
                } : null,
            };
            executor.Run(_ => 0, (_, _) => { });
            Assert.Equal((ulong)BitConverter.SingleToUInt32Bits(expected), executor.ReadVariable("mrt0", ".0"));
            if (sharesParameter)
            {
                Assert.Equal((ulong)BitConverter.SingleToUInt32Bits(vertices[0]), executor.ReadVariable("mrt0", ".1"));
            }
        }

        Assert.True(perVertex);
        Assert.NotNull(barycentric);
        Assert.Contains(instructions, instruction => instruction.Opcode == SpirvOp.ExtInst &&
            instruction.Operands[3] == interpolateAt && instruction.Operands[4] == barycentric);
        var precise = instructions.Where(instruction => instruction.Opcode == SpirvOp.Decorate &&
            instruction.Operands[1] == (uint)SpirvDecoration.NoContraction)
            .Select(instruction => instruction.Operands[0]).ToHashSet();
        var arithmetic = instructions.Where(instruction => instruction.Opcode is SpirvOp.FSub or SpirvOp.FMul or SpirvOp.FAdd).ToArray();
        Assert.Equal(6, arithmetic.Length);
        Assert.All(arithmetic, instruction => Assert.Contains(instruction.Operands[1], precise));
        ValidateWhenAvailable(shader.Spirv);
    }

    [Fact]
    public void PullModel_DoesNotSilentlyUseZeroCoordinates()
    {
        Assert.False(Gen5SpirvTranslator.TryCompileProgram(Request(2, true, 8), out _, out var error));
        Assert.Contains("Pull-model interpolation", error);
    }

    [Fact]
    public void LastProvokingVertex_FlatP10UsesTheNativeFlatInput()
    {
        var request = Request(0, false, lastProvokingVertex: true);
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        var instructions = Instructions(shader.Spirv);
        Assert.DoesNotContain(instructions, instruction => instruction.Opcode == SpirvOp.Capability &&
            instruction.Operands[0] == (uint)SpirvCapability.FragmentBarycentricKhr);
        var input = Assert.Single(instructions, instruction => instruction.Opcode == SpirvOp.Decorate &&
            instruction.Operands[1] == (uint)SpirvDecoration.Location).Operands[0];
        Assert.Contains(instructions, instruction => instruction.Opcode == SpirvOp.Decorate &&
            instruction.Operands[0] == input && instruction.Operands[1] == (uint)SpirvDecoration.Flat);
        Assert.Contains(instructions, instruction => instruction.Opcode == SpirvOp.Load && instruction.Operands[2] == input);
        Assert.DoesNotContain(instructions, instruction => instruction.Opcode == SpirvOp.FSub);
        ValidateWhenAvailable(shader.Spirv);
    }

    // Vulkan may reorder per-vertex inputs of strips and fans in last provoking vertex mode, and the pipeline refuses
    // them there, so a smooth slot keeps the host's interpolation.
    [Fact]
    public void LastProvokingVertex_SmoothSlotKeepsHostInterpolation()
    {
        var request = Request(0, false, opcode: "VInterpP2F32", inputCntl: 0x1, lastProvokingVertex: true);
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        var instructions = Instructions(shader.Spirv);
        Assert.DoesNotContain(instructions, instruction => instruction.Opcode == SpirvOp.Capability &&
            instruction.Operands[0] == (uint)SpirvCapability.FragmentBarycentricKhr);
        Assert.DoesNotContain(instructions, instruction => instruction.Opcode == SpirvOp.Decorate &&
            instruction.Operands[1] == (uint)SpirvDecoration.PerVertexKhr);
        ValidateWhenAvailable(shader.Spirv);
    }

    [Fact]
    public void ProvokingVertexMove_UsesAFlatInputWithoutPerVertexSupport()
    {
        var request = Request(2, false, inputCntl: 0x1, supportsPerVertex: false);
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        var instructions = Instructions(shader.Spirv);
        Assert.DoesNotContain(instructions, instruction => instruction.Opcode == SpirvOp.Capability &&
            instruction.Operands[0] == (uint)SpirvCapability.FragmentBarycentricKhr);
        Assert.DoesNotContain(instructions, instruction => instruction.Opcode == SpirvOp.Decorate &&
            instruction.Operands[1] == (uint)SpirvDecoration.PerVertexKhr);
        var input = Assert.Single(instructions, instruction => instruction.Opcode == SpirvOp.Decorate &&
            instruction.Operands[1] == (uint)SpirvDecoration.Location).Operands[0];
        Assert.Contains(instructions, instruction => instruction.Opcode == SpirvOp.Decorate &&
            instruction.Operands[0] == input && instruction.Operands[1] == (uint)SpirvDecoration.Flat);
        ValidateWhenAvailable(shader.Spirv);
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(1u)]
    public void VertexDifferenceMove_FallsBackToInterpolatedInputWithoutPerVertexSupport(uint selector)
    {
        var request = Request(selector, false, inputCntl: 0x1, supportsPerVertex: false);
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        var instructions = Instructions(shader.Spirv);
        Assert.DoesNotContain(instructions, instruction => instruction.Opcode == SpirvOp.Capability &&
            instruction.Operands[0] == (uint)SpirvCapability.FragmentBarycentricKhr);
        Assert.DoesNotContain(instructions, instruction => instruction.Opcode == SpirvOp.Decorate &&
            instruction.Operands[1] == (uint)SpirvDecoration.PerVertexKhr);
        Assert.DoesNotContain(instructions, instruction => instruction.Opcode == SpirvOp.Decorate &&
            instruction.Operands[1] == (uint)SpirvDecoration.Flat);
        ValidateWhenAvailable(shader.Spirv);
    }

    [Fact]
    public void PixelSystemInputs_ReadTheirBuiltIns()
    {
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(
            Request(0, false, inputs: 0xF002, opcode: "VInterpP2F32"), out var shader, out var error), error);
        var instructions = Instructions(shader.Spirv);
        var builtIns = instructions
            .Where(instruction => instruction.Opcode == SpirvOp.Decorate &&
                instruction.Operands[1] == (uint)SpirvDecoration.BuiltIn)
            .Select(instruction => instruction.Operands[2]).ToArray();
        Assert.Contains((uint)SpirvBuiltIn.FrontFacing, builtIns);
        Assert.Contains((uint)SpirvBuiltIn.Layer, builtIns);
        Assert.Contains((uint)SpirvBuiltIn.SampleMask, builtIns);
        Assert.Contains(instructions, instruction => instruction.Opcode == SpirvOp.ShiftLeftLogical);
        ValidateWhenAvailable(shader.Spirv);
    }

    // FRONT_FACE reads +1.0 and -1.0, or all bits and zero with SPI_BARYC_CNTL.FRONT_FACE_ALL_BITS.
    [Theory]
    [InlineData(false, 0x3F800000u, 0xBF800000u)]
    [InlineData(true, 0xFFFFFFFFu, 0u)]
    public void FrontFaceInput_SelectsTheBarycentricControlFormat(bool allBits, uint front, uint back)
    {
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(
            Request(0, false, inputs: 0x1002, opcode: "VInterpP2F32", frontFaceAllBits: allBits), out var shader, out var error), error);
        var instructions = Instructions(shader.Spirv);
        var constants = instructions.Where(instruction => instruction.Opcode == SpirvOp.Constant &&
            instruction.Operands.Length == 3).ToDictionary(instruction => instruction.Operands[1], instruction => instruction.Operands[2]);
        var frontFacing = Assert.Single(instructions, instruction => instruction.Opcode == SpirvOp.Decorate &&
            instruction.Operands[1] == (uint)SpirvDecoration.BuiltIn &&
            instruction.Operands[2] == (uint)SpirvBuiltIn.FrontFacing).Operands[0];
        var loaded = Assert.Single(instructions, instruction => instruction.Opcode == SpirvOp.Load &&
            instruction.Operands[2] == frontFacing).Operands[1];
        var select = Assert.Single(instructions, instruction => instruction.Opcode == SpirvOp.Select &&
            instruction.Operands[2] == loaded);
        Assert.Equal(front, constants[select.Operands[3]]);
        Assert.Equal(back, constants[select.Operands[4]]);
        ValidateWhenAvailable(shader.Spirv);
    }

    [Fact]
    public void SlotsReadingOneParameter_ShareOneInput()
    {
        // PS slots 1 and 2 both read VS parameter 1; the second slot must not move to a
        // location the vertex program never writes.
        Gen5ShaderInstruction Move(uint pc, uint attribute, uint destination) =>
            new(pc, Gen5ShaderEncoding.Vintrp, "VInterpMovF32",
                [1], [Gen5Operand.Vector(1)], [Gen5Operand.Vector(destination)], new Gen5InterpolationControl(attribute, 0));
        var program = ResourceTestProgram.Program(Move(0, 1, 4), Move(4, 2, 5), ResourceTestProgram.EndProgram(8));
        var (plan, resources, layout) = ResourceTestProgram.Prepare(program, ShaderStage.Pixel, userDataCount: 0);
        var request = new ShaderCompileRequest(plan, resources, layout)
        {
            PixelInputAddress = 2,
            PixelInputEnable = 2,
            PixelInputCntl = [0, 0x1, 0x1],
            PixelCustomInterpolationMask = 6,
            SupportsPerVertexPixelInputs = true,
        };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        var instructions = Instructions(shader.Spirv);
        var input = Assert.Single(instructions, instruction => instruction.Opcode == SpirvOp.Decorate &&
            instruction.Operands[1] == (uint)SpirvDecoration.PerVertexKhr).Operands[0];
        var location = Assert.Single(instructions, instruction => instruction.Opcode == SpirvOp.Decorate &&
            instruction.Operands[0] == input && instruction.Operands[1] == (uint)SpirvDecoration.Location);
        Assert.Equal(1u, location.Operands[2]);
        Assert.Equal(2u, shader.InputLocationMask);
        Assert.Equal(1, instructions.Count(instruction => instruction.Opcode == SpirvOp.AccessChain &&
            instruction.Operands[2] == input));
        ValidateWhenAvailable(shader.Spirv);
    }

    [Fact]
    public void SmoothSlotSharingAPerVertexParameter_InterpolatesThePerVertexInput()
    {
        // Slot 1 is read per vertex, slot 2 interpolates the same VS parameter: one per-vertex
        // input serves both, and slot 2 is rebuilt from the vertices with the barycentrics.
        var move = new Gen5ShaderInstruction(0, Gen5ShaderEncoding.Vintrp, "VInterpMovF32",
            [1], [Gen5Operand.Vector(1)], [Gen5Operand.Vector(4)], new Gen5InterpolationControl(1, 0));
        var p1 = new Gen5ShaderInstruction(4, Gen5ShaderEncoding.Vintrp, "VInterpP1F32",
            [0], [Gen5Operand.Vector(0)], [Gen5Operand.Vector(5)], new Gen5InterpolationControl(2, 0));
        var p2 = new Gen5ShaderInstruction(8, Gen5ShaderEncoding.Vintrp, "VInterpP2F32",
            [1], [Gen5Operand.Vector(1)], [Gen5Operand.Vector(5)], new Gen5InterpolationControl(2, 0));
        var program = ResourceTestProgram.Program(move, p1, p2, ResourceTestProgram.EndProgram(12));
        var (plan, resources, layout) = ResourceTestProgram.Prepare(program, ShaderStage.Pixel, userDataCount: 0);
        var request = new ShaderCompileRequest(plan, resources, layout)
        {
            PixelInputAddress = 2,
            PixelInputEnable = 2,
            PixelInputCntl = [0, 0x1, 0x1],
            PixelCustomInterpolationMask = 2,
            SupportsPerVertexPixelInputs = true,
        };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        var instructions = Instructions(shader.Spirv);
        var input = Assert.Single(instructions, instruction => instruction.Opcode == SpirvOp.Decorate &&
            instruction.Operands[1] == (uint)SpirvDecoration.PerVertexKhr).Operands[0];
        var inputLocations = instructions.Where(instruction => instruction.Opcode == SpirvOp.Decorate &&
            instruction.Operands[1] == (uint)SpirvDecoration.Location && instruction.Operands[0] == input).ToArray();
        Assert.Equal(1u, Assert.Single(inputLocations).Operands[2]);
        Assert.Equal(2u, shader.InputLocationMask);
        Assert.Contains(instructions, instruction => instruction.Opcode == SpirvOp.Decorate &&
            instruction.Operands[1] == (uint)SpirvDecoration.BuiltIn && instruction.Operands[2] == (uint)SpirvBuiltIn.BaryCoordKhr);
        Assert.Equal(3, instructions.Count(instruction => instruction.Opcode == SpirvOp.AccessChain &&
            instruction.Operands[2] == input));
        ValidateWhenAvailable(shader.Spirv);
    }

    [Theory]
    [InlineData(0x800u, 1)]
    [InlineData(0x400u, 0)]
    public void PositionW_IsTheReciprocalOfTheFragmentCoordinate(uint inputs, int reciprocals)
    {
        var program = ResourceTestProgram.Program(ResourceTestProgram.EndProgram(0));
        var (plan, resources, layout) = ResourceTestProgram.Prepare(program, ShaderStage.Pixel, userDataCount: 0);
        var request = new ShaderCompileRequest(plan, resources, layout) { PixelInputAddress = inputs, PixelInputEnable = inputs };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        var instructions = Instructions(shader.Spirv);
        var position = Assert.Single(instructions, instruction => instruction.Opcode == SpirvOp.Decorate &&
            instruction.Operands[1] == (uint)SpirvDecoration.BuiltIn && instruction.Operands[2] == (uint)SpirvBuiltIn.FragCoord).Operands[0];
        var loaded = instructions.Where(instruction => instruction.Opcode == SpirvOp.Load && instruction.Operands[2] == position)
            .Select(instruction => instruction.Operands[1]).ToHashSet();
        var w = instructions.Where(instruction => instruction.Opcode == SpirvOp.CompositeExtract &&
            loaded.Contains(instruction.Operands[2]) && instruction.Operands[3] == 3).Select(instruction => instruction.Operands[1]).ToHashSet();
        Assert.Equal(reciprocals, instructions.Count(instruction => instruction.Opcode == SpirvOp.FDiv && w.Contains(instruction.Operands[3])));
        ValidateWhenAvailable(shader.Spirv);
    }

    [Theory]
    [InlineData(ShaderStage.Pixel, 32u)]
    [InlineData(ShaderStage.Pixel, 64u)]
    [InlineData(ShaderStage.Vertex, 32u)]
    [InlineData(ShaderStage.Vertex, 64u)]
    public void LaneSpills_AreReadBackWithoutTheHostSubgroup(ShaderStage stage, uint waveSize)
    {
        // Lane bits above the wave size are ignored: 37 would alias lane 5 in a wave32.
        var second = waveSize == 32 ? 21u : 37u;
        var program = ResourceTestProgram.Program(
            ResourceTestProgram.WriteLane(0, vectorRegister: 18, scalarRegister: 84, lane: 5),
            ResourceTestProgram.WriteLane(8, vectorRegister: 18, scalarRegister: 85, lane: second),
            ResourceTestProgram.ReadLane(16, scalarRegister: 86, vectorRegister: 18, lane: 5),
            ResourceTestProgram.ReadLane(24, scalarRegister: 87, vectorRegister: 18, lane: second),
            ResourceTestProgram.EndProgram(32));
        var (plan, resources, layout) = ResourceTestProgram.Prepare(program, stage, userDataCount: 0);
        var request = new ShaderCompileRequest(plan, resources, layout) { WaveSize = waveSize, EnableGraphicsSubgroupOperations = true };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        Assert.DoesNotContain(Instructions(shader.Spirv), instruction => instruction.Opcode == SpirvOp.GroupNonUniformBroadcast);
        var text = System.Text.Encoding.ASCII.GetString(shader.Spirv);
        Assert.Contains("v18_lane5", text, StringComparison.Ordinal);
        Assert.Contains($"v18_lane{second}", text, StringComparison.Ordinal);
        ValidateWhenAvailable(shader.Spirv);
    }

    [Theory]
    [InlineData(ShaderStage.Pixel)]
    [InlineData(ShaderStage.Vertex)]
    public void LaneSpillsPastLane31_KeepTheirOwnSlotInAGraphicsRequest(ShaderStage stage)
    {
        // A graphics request is wave32 even for a wave64 program: lane 52's spill must not replace lane 20's.
        var program = ResourceTestProgram.Program(
            ResourceTestProgram.WriteLane(0, vectorRegister: 13, scalarRegister: 84, lane: 20),
            ResourceTestProgram.WriteLane(8, vectorRegister: 13, scalarRegister: 85, lane: 52),
            ResourceTestProgram.ReadLane(16, scalarRegister: 86, vectorRegister: 13, lane: 20),
            ResourceTestProgram.ReadLane(24, scalarRegister: 87, vectorRegister: 13, lane: 52),
            ResourceTestProgram.EndProgram(32));
        var (plan, resources, layout) = ResourceTestProgram.Prepare(program, stage, userDataCount: 0);
        var request = new ShaderCompileRequest(plan, resources, layout) { WaveSize = 32, EnableGraphicsSubgroupOperations = true };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        var text = System.Text.Encoding.ASCII.GetString(shader.Spirv);
        Assert.Contains("v13_lane20", text, StringComparison.Ordinal);
        Assert.Contains("v13_lane52", text, StringComparison.Ordinal);
        ValidateWhenAvailable(shader.Spirv);
    }

    [Theory]
    [InlineData(ShaderStage.Pixel, 0)]
    [InlineData(ShaderStage.Vertex, 0)]
    [InlineData(ShaderStage.Compute, 2)]
    public void ReadlaneOfAnUnspilledLane_UsesTheHostSubgroupOnlyInCompute(ShaderStage stage, int broadcasts)
    {
        var program = ResourceTestProgram.Program(
            ResourceTestProgram.WriteLane(0, vectorRegister: 18, scalarRegister: 84, lane: 5),
            ResourceTestProgram.ReadLane(8, scalarRegister: 86, vectorRegister: 18, lane: 6),
            ResourceTestProgram.ReadLane(16, scalarRegister: 87, vectorRegister: 19, lane: 5),
            ResourceTestProgram.EndProgram(24));
        var (plan, resources, layout) = ResourceTestProgram.Prepare(program, stage, userDataCount: 0);
        var request = new ShaderCompileRequest(plan, resources, layout) { WaveSize = 32, EnableGraphicsSubgroupOperations = true };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        Assert.Equal(broadcasts, Instructions(shader.Spirv).Count(instruction => instruction.Opcode == SpirvOp.GroupNonUniformBroadcast));
        ValidateWhenAvailable(shader.Spirv);
    }

    [Theory]
    [InlineData(ShaderStage.Pixel)]
    [InlineData(ShaderStage.Vertex)]
    public void ReadlaneInAWave32GraphicsShader_ShufflesFromThePresentSelectedLane(ShaderStage stage)
    {
        var program = ResourceTestProgram.Program(
            ResourceTestProgram.ReadLane(0, scalarRegister: 86, vectorRegister: 19, lane: 63),
            ResourceTestProgram.EndProgram(8));
        var (plan, resources, layout) = ResourceTestProgram.Prepare(program, stage, userDataCount: 0);
        var request = new ShaderCompileRequest(plan, resources, layout) { WaveSize = 32, EnableGraphicsSubgroupOperations = true };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        var instructions = Instructions(shader.Spirv);
        Assert.Contains(instructions, instruction => instruction.Opcode == SpirvOp.GroupNonUniformShuffle);
        Assert.Contains(instructions, instruction => instruction.Opcode == SpirvOp.GroupNonUniformBallot);
        Assert.DoesNotContain(instructions, instruction => instruction.Opcode == SpirvOp.GroupNonUniformBroadcast);
        ValidateWhenAvailable(shader.Spirv);
    }

    [Fact]
    public void ReadlaneWithoutGraphicsSubgroups_StaysOnTheCurrentLane()
    {
        var program = ResourceTestProgram.Program(
            ResourceTestProgram.ReadLane(0, scalarRegister: 86, vectorRegister: 19, lane: 31),
            ResourceTestProgram.EndProgram(8));
        var (plan, resources, layout) = ResourceTestProgram.Prepare(program, ShaderStage.Pixel, userDataCount: 0);
        var request = new ShaderCompileRequest(plan, resources, layout) { WaveSize = 32, EnableGraphicsSubgroupOperations = false };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        Assert.DoesNotContain(Instructions(shader.Spirv), instruction => instruction.Opcode == SpirvOp.GroupNonUniformShuffle);
    }

    [Theory]
    [InlineData(0x3u, false)]
    [InlineData(0x3u, true)]
    [InlineData(0x12u, false)]
    [InlineData(0x12u, true)]
    public void SampleRateBarycentrics_ReadTheSampleIdUnlessTheDrawShadesOncePerPixel(uint inputs, bool perPixel)
    {
        const uint interpolateAtSample = 77, interpolateAtOffset = 78;
        var request = Request(0, custom: true, inputs: inputs, perPixelSamples: perPixel);
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        var instructions = Instructions(shader.Spirv);
        var sampleIds = instructions.Count(instruction => instruction.Opcode == SpirvOp.Decorate &&
            instruction.Operands[1] == (uint)SpirvDecoration.BuiltIn && instruction.Operands[2] == (uint)SpirvBuiltIn.SampleId);
        var sampleRate = instructions.Count(instruction => instruction.Opcode == SpirvOp.Capability &&
            instruction.Operands[0] == (uint)SpirvCapability.SampleRateShading);
        var atSample = instructions.Count(instruction => instruction.Opcode == SpirvOp.ExtInst && instruction.Operands[3] == interpolateAtSample);
        var atOffset = instructions.Count(instruction => instruction.Opcode == SpirvOp.ExtInst && instruction.Operands[3] == interpolateAtOffset);
        if (perPixel)
        {
            Assert.Equal(0, sampleIds);
            Assert.Equal(0, sampleRate);
            Assert.Equal(0, atSample);
            // PERSP_SAMPLE (bit 0) and PERSP_CENTER (bit 1) each read at the pixel center.
            Assert.True(atOffset >= 1);
        }
        else
        {
            Assert.Equal(1, sampleIds);
            Assert.Equal(1, sampleRate);
            Assert.True(atSample >= 1);
        }

        ValidateWhenAvailable(shader.Spirv);
    }

    private static ShaderCompileRequest Request(
        uint selector, bool custom, uint inputs = 2, string opcode = "VInterpMovF32",
        uint inputCntl = 0x401, bool supportsPerVertex = true, uint? enabledInputs = null, bool frontFaceAllBits = false,
        bool perPixelSamples = false, bool lastProvokingVertex = false)
    {
        var interpolation = new Gen5ShaderInstruction(0, Gen5ShaderEncoding.Vintrp, opcode,
            [selector], [Gen5Operand.Vector(selector)], [Gen5Operand.Vector(4)], new Gen5InterpolationControl(1, 2));
        var program = ResourceTestProgram.Program(interpolation, ResourceTestProgram.EndProgram(4));
        var (plan, resources, layout) = ResourceTestProgram.Prepare(program, ShaderStage.Pixel, userDataCount: 0);
        return new ShaderCompileRequest(plan, resources, layout)
        {
            PixelInputAddress = inputs,
            PixelInputEnable = enabledInputs ?? inputs,
            PixelInputCntl = [0, inputCntl],
            PixelCustomInterpolationMask = custom ? 2u : 0u,
            SupportsPerVertexPixelInputs = supportsPerVertex,
            PixelFrontFaceAllBits = frontFaceAllBits,
            PixelPerPixelSampleInputs = perPixelSamples,
            PixelProvokingVertexLast = lastProvokingVertex,
        };
    }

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

    private static void ValidateWhenAvailable(byte[] code)
    {
        var sdk = Environment.GetEnvironmentVariable("VULKAN_SDK");
        if (string.IsNullOrWhiteSpace(sdk))
        {
            return;
        }
        var executable = Path.Combine(sdk, OperatingSystem.IsWindows() ? "Bin/spirv-val.exe" : "bin/spirv-val");
        if (!File.Exists(executable))
        {
            return;
        }
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, code);
            var start = new ProcessStartInfo(executable)
            {
                UseShellExecute = false,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            start.ArgumentList.Add("--target-env");
            start.ArgumentList.Add("vulkan1.2");
            start.ArgumentList.Add(path);
            using var process = Process.Start(start)!;
            var error = process.StandardError.ReadToEnd();
            process.WaitForExit();
            Assert.True(process.ExitCode == 0, error);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private sealed record Instruction(SpirvOp Opcode, uint[] Operands);
}
