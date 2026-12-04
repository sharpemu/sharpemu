// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using SharpEmu.HLE;
using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Tests.Resources;
using SharpEmu.ShaderCompiler.Vulkan;
using Xunit;

namespace SharpEmu.ShaderCompiler.Tests;

public sealed class Gen5InterpolationF16Tests
{
    // VOP3 word 0: encoding D4, opcode [25:16], OPSEL[3] at 14, VDST [7:0].
    private static uint Word0(uint opcode, uint destination, bool highDestination = false) =>
        0xD4000000u | (opcode << 16) | (highDestination ? 1u << 14 : 0) | destination;

    // VOP3 word 1: ATTR [5:0], ATTRCHAN [7:6], HIGH [8] in the SRC0 field, the I/J VGPR in SRC1,
    // SRC2 at [26:18].
    private static uint Word1(uint attribute, uint channel, uint ij, uint source2 = 0, bool high = false) =>
        attribute | (channel << 6) | (high ? 1u << 8 : 0) | ((0x100u + ij) << 9) | (source2 << 18);

    [Theory]
    [InlineData(0x342u, "VInterpP1llF16")]
    [InlineData(0x343u, "VInterpP1lvF16")]
    [InlineData(0x35Au, "VInterpP2F16")]
    public void Decode_ReadsAttributeChannelAndOperands(uint opcode, string name)
    {
        var instruction = Decode(Word0(opcode, 9, highDestination: true), Word1(5, 2, 3, 0x107u, high: true));
        Assert.Equal(name, instruction.Opcode);
        Assert.Equal(Gen5ShaderEncoding.Vop3, instruction.Encoding);
        var control = Assert.IsType<Gen5InterpolationControl>(instruction.Control);
        Assert.Equal(5u, control.Attribute);
        Assert.Equal(2u, control.Channel);
        Assert.True(control.HighAttribute);
        Assert.True(control.HighDestination);
        Assert.Equal(Gen5Operand.Vector(9), Assert.Single(instruction.Destinations));
        Assert.Equal(Gen5Operand.Vector(3), instruction.Sources[0]);
        if (opcode != 0x342)
        {
            Assert.Equal(Gen5Operand.Vector(7), instruction.Sources[1]);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void P1llThenP2_TranslatesToAValidModule(bool perVertexSibling, bool highAttribute)
    {
        var p1 = Decode(Word0(0x342, 8), Word1(1, 0, 3, high: highAttribute)) with { Pc = 0 };
        var p2 = Decode(Word0(0x35A, 9), Word1(1, 0, 4, 0x108u, high: highAttribute)) with { Pc = 8 };
        var instructions = new List<Gen5ShaderInstruction> { p1, p2 };
        if (perVertexSibling)
        {
            instructions.Add(new Gen5ShaderInstruction(16, Gen5ShaderEncoding.Vintrp, "VInterpMovF32",
                [2], [Gen5Operand.Vector(1)], [Gen5Operand.Vector(10)], new Gen5InterpolationControl(1, 1)));
        }

        instructions.Add(ResourceTestProgram.EndProgram(24));
        var program = ResourceTestProgram.Program(instructions.ToArray());
        var (plan, resources, layout) = ResourceTestProgram.Prepare(program, ShaderStage.Pixel, userDataCount: 0);
        var request = new ShaderCompileRequest(plan, resources, layout)
        {
            PixelInputAddress = 2,
            PixelInputEnable = 2,
            PixelInputCntl = [0, 0x1],
            PixelCustomInterpolationMask = 0,
            SupportsPerVertexPixelInputs = true,
        };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        Assert.NotEmpty(shader.Spirv);
        Gen5ScalarLaneTransferTests.ValidateWithInstalledSdk(shader.Spirv);
    }

    // FP16_INTERP_MODE parameters hold f16 deltas, so P1LL and P2 narrow theirs (two f16 conversions). The halves of an
    // unflagged dword keep f32 deltas: the only f16 conversion left is P2 writing its half of the destination.
    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 3)]
    public void OnlyPackedHalvesNarrowTheirVertexDeltas(bool fp16Mode, int narrowings)
    {
        var p1 = Decode(Word0(0x342, 8), Word1(1, 0, 3)) with { Pc = 0 };
        var p2 = Decode(Word0(0x35A, 9), Word1(1, 0, 4, 0x108u)) with { Pc = 8 };
        var program = ResourceTestProgram.Program(p1, p2, ResourceTestProgram.EndProgram(16));
        var (plan, resources, layout) = ResourceTestProgram.Prepare(program, ShaderStage.Pixel, userDataCount: 0);
        var request = new ShaderCompileRequest(plan, resources, layout)
        {
            PixelInputAddress = 2,
            PixelInputEnable = 2,
            PixelInputCntl = [0, 0x1 | (fp16Mode ? 1u << 19 : 0)],
            SupportsPerVertexPixelInputs = true,
            NativeFloat16Conversions = true,
        };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        var module = ReadInstructions(shader.Spirv);
        var half = Assert.Single(module, instruction => instruction.Op == SpirvOp.TypeFloat && instruction.Operands[1] == 16).Operands[0];
        Assert.Equal(narrowings, module.Count(instruction => instruction.Op == SpirvOp.FConvert && instruction.Operands[0] == half));
        Gen5ScalarLaneTransferTests.ValidateWithInstalledSdk(shader.Spirv);
    }

    // A flat slot has zero vertex deltas, so P1LV is its P0 addend: nothing multiplies the weight, which keeps an infinite
    // weight from making the result NaN and keeps the addend's sign of zero.
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public void FlatHalfInterpolationIsItsAddend(bool flat, bool perVertex)
    {
        var p1 = Decode(Word0(0x343, 8), Word1(1, 0, 3, 0x107u)) with { Pc = 0 };
        var program = ResourceTestProgram.Program(p1, ResourceTestProgram.EndProgram(8));
        var (plan, resources, layout) = ResourceTestProgram.Prepare(program, ShaderStage.Pixel, userDataCount: 0);
        var request = new ShaderCompileRequest(plan, resources, layout)
        {
            PixelInputAddress = 2,
            PixelInputEnable = 2,
            PixelInputCntl = [0, 0x1 | (flat ? 0x400u : 0u)],
            SupportsPerVertexPixelInputs = perVertex,
        };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        var module = ReadInstructions(shader.Spirv);
        Assert.Equal(flat ? 0 : 1, module.Count(instruction => instruction.Op == SpirvOp.FMul));
        Assert.Equal(flat ? 0 : 1, module.Count(instruction => instruction.Op == SpirvOp.FAdd));
        Gen5ScalarLaneTransferTests.ValidateWithInstalledSdk(shader.Spirv);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void SmoothHalfInterpolationRequiresAvailableParameters(bool high, bool pullModel)
    {
        var p1 = Decode(Word0(0x342, 8), Word1(1, 0, 3, high: high)) with { Pc = 0 };
        var program = ResourceTestProgram.Program(p1, ResourceTestProgram.EndProgram(8));
        var (plan, resources, layout) = ResourceTestProgram.Prepare(program, ShaderStage.Pixel, userDataCount: 0);
        var request = new ShaderCompileRequest(plan, resources, layout)
        {
            PixelInputAddress = pullModel ? 10u : 2u,
            PixelInputEnable = pullModel ? 10u : 2u,
            PixelInputCntl = [0, 0x1],
            SupportsPerVertexPixelInputs = pullModel,
        };
        Assert.False(Gen5SpirvTranslator.TryCompileProgram(request, out _, out var error));
        Assert.Contains(pullModel ? "Pull-model" : "per-vertex", error);
    }

    // FP16_INTERP_MODE (SPI_PS_INPUT_CNTL bit 19) packs two halves into each exported dword. Without per-vertex inputs a
    // flat slot still reads its one dword from a flat input; a smooth slot needs the three vertices. The vertex program
    // exports a packed location as a uvec4 (Gen5PixelInputMapping.PackedLocations), so the input, which an f32 MOV of
    // another slot at that location shares, is a flat uvec4 too: stages whose types differ do not link.
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public void PackedHalfInterpolationWithoutPerVertexInputsNeedsAFlatSlot(bool high, bool flat)
    {
        var p1 = Decode(Word0(0x342, 8), Word1(1, 0, 3, high: high)) with { Pc = 0 };
        var p2 = Decode(Word0(0x35A, 9), Word1(1, 0, 4, 0x108u, high: high)) with { Pc = 8 };
        var move = new Gen5ShaderInstruction(16, Gen5ShaderEncoding.Vintrp, "VInterpMovF32",
            [2], [Gen5Operand.Vector(1)], [Gen5Operand.Vector(10)], new Gen5InterpolationControl(2, 1));
        var program = ResourceTestProgram.Program(p1, p2, move, ResourceTestProgram.EndProgram(24));
        var (plan, resources, layout) = ResourceTestProgram.Prepare(program, ShaderStage.Pixel, userDataCount: 0);
        uint[] controls = [0, 0x1 | (1u << 19) | (flat ? 0x400u : 0u), 0x1 | 0x400u];
        var request = new ShaderCompileRequest(plan, resources, layout)
        {
            PixelInputAddress = 2,
            PixelInputEnable = 2,
            PixelInputCntl = controls,
            SupportsPerVertexPixelInputs = false,
        };
        var compiled = Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error);
        if (!flat)
        {
            Assert.False(compiled);
            Assert.Contains("per-vertex", error);
            return;
        }

        Assert.True(compiled, error);
        Assert.Equal(1u << 1, Gen5PixelInputMapping.PackedLocations(program, controls));
        var module = ReadInstructions(shader.Spirv);
        var input = Assert.Single(module, instruction => instruction.Op == SpirvOp.Decorate &&
            instruction.Operands is [_, (uint)SpirvDecoration.Location, 1]).Operands[0];
        Assert.Contains(module, instruction => instruction.Op == SpirvOp.Decorate &&
            instruction.Operands is [var target, (uint)SpirvDecoration.Flat] && target == input);
        var variable = Assert.Single(module, instruction => instruction.Op == SpirvOp.Variable && instruction.Operands[1] == input);
        var pointer = Assert.Single(module, instruction => instruction.Op == SpirvOp.TypePointer && instruction.Operands[0] == variable.Operands[0]);
        var vector = Assert.Single(module, instruction => instruction.Op == SpirvOp.TypeVector && instruction.Operands[0] == pointer.Operands[2]);
        Assert.Equal(4u, vector.Operands[2]);
        Assert.Contains(module, instruction => instruction.Op == SpirvOp.TypeInt && instruction.Operands is [var type, 32, 0] &&
            type == vector.Operands[1]);
        Gen5ScalarLaneTransferTests.ValidateWithInstalledSdk(shader.Spirv);
    }

    // A flat slot at a packed location without per-vertex inputs reads its dword from a flat uvec4 (the selectors' values
    // are drawn in RenderHostDeviceTests.PackedFlatSlotWithoutPerVertexInputsReadsEachSelector). Selector 3 of
    // V_INTERP_MOV_F32 is reserved there as on every other path.
    [Theory]
    [InlineData(2u, true)]
    [InlineData(3u, false)]
    public void PackedFlatSlotWithoutPerVertexInputsRejectsTheReservedSelector(uint selector, bool compiles)
    {
        var p1 = Decode(Word0(0x342, 8), Word1(0, 0, 3)) with { Pc = 0 };
        var move = new Gen5ShaderInstruction(8, Gen5ShaderEncoding.Vintrp, "VInterpMovF32",
            [selector], [Gen5Operand.Vector(selector)], [Gen5Operand.Vector(10)], new Gen5InterpolationControl(0, 0));
        var program = ResourceTestProgram.Program(p1, move, ResourceTestProgram.EndProgram(12));
        var (plan, resources, layout) = ResourceTestProgram.Prepare(program, ShaderStage.Pixel, userDataCount: 0);
        uint[] controls = [0x400u | (1u << 19)];
        var request = new ShaderCompileRequest(plan, resources, layout)
        {
            PixelInputAddress = 2,
            PixelInputEnable = 2,
            PixelInputCntl = controls,
            SupportsPerVertexPixelInputs = false,
        };
        Assert.Equal(1u, Gen5PixelInputMapping.PackedLocations(program, controls));
        Assert.Equal(compiles, Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error));
        if (compiles)
        {
            Gen5ScalarLaneTransferTests.ValidateWithInstalledSdk(shader.Spirv);
            return;
        }

        Assert.Contains("reserved interpolation parameter selector", error);
    }

    // A compressed parameter export to a location the pixel program reads packed still compiles in both producers. Its
    // enabled components are the f32 of their halves (UnpackHalf2x16), as on an unpacked location, stored as the uvec4
    // the packed location declares.
    [Theory]
    [InlineData(ShaderStage.Vertex)]
    [InlineData(ShaderStage.Mesh)]
    public void CompressedExportToAPackedLocationCompiles(ShaderStage stage)
    {
        static Gen5ShaderInstruction Export(uint pc, uint target, uint mask, bool compressed = false, bool done = false) =>
            new(pc, Gen5ShaderEncoding.Exp, "Exp", [0, 0],
                [Gen5Operand.Vector(0), Gen5Operand.Vector(1), Gen5Operand.Vector(2), Gen5Operand.Vector(3)], [],
                new Gen5ExportControl(target, mask, compressed, done, false));
        var program = stage == ShaderStage.Mesh
            ? ResourceTestProgram.Program(
                ResourceTestProgram.MoveScalar(0, 124, 3 | (1u << 12)),
                new Gen5ShaderInstruction(8, Gen5ShaderEncoding.Sopp, "SSendmsg", [0xBF900009], [], [], null),
                Export(12, 12, 15), Export(20, 32, 3, compressed: true), Export(28, 20, 1, done: true),
                ResourceTestProgram.EndProgram(36))
            : ResourceTestProgram.Program(Export(0, 12, 15), Export(8, 32, 3, compressed: true, done: true),
                ResourceTestProgram.EndProgram(16));
        var (plan, resources, layout) = ResourceTestProgram.Prepare(program, stage, userDataCount: 0);
        var request = new ShaderCompileRequest(plan, resources, layout)
        {
            WaveSize = 32,
            PackedParameterMask = 1,
            LocalSizeX = stage == ShaderStage.Mesh ? 32u : 1u,
            Mesh = stage == ShaderStage.Mesh ? new MeshShaderConfiguration(32, 16, 0, 8, 24, 0, true, 32) : null,
        };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        var module = ReadInstructions(shader.Spirv);
        var output = Assert.Single(module, instruction => instruction.Op == SpirvOp.Decorate &&
            instruction.Operands is [_, (uint)SpirvDecoration.Location, 0]).Operands[0];
        var variable = Assert.Single(module, instruction => instruction.Op == SpirvOp.Variable && instruction.Operands[1] == output);
        Assert.Equal((uint)SpirvStorageClass.Output, variable.Operands[2]);
        var pointee = Assert.Single(module, instruction => instruction.Op == SpirvOp.TypePointer &&
            instruction.Operands[0] == variable.Operands[0]).Operands[2];
        if (stage == ShaderStage.Mesh)
        {
            pointee = Assert.Single(module, instruction => instruction.Op == SpirvOp.TypeArray && instruction.Operands[0] == pointee).Operands[1];
        }
        var vector = Assert.Single(module, instruction => instruction.Op == SpirvOp.TypeVector && instruction.Operands[0] == pointee);
        Assert.Contains(module, instruction => instruction.Op == SpirvOp.TypeInt && instruction.Operands is [var type, 32, 0] &&
            type == vector.Operands[1]);
        Assert.Contains(module, instruction => instruction.Op == SpirvOp.ExtInst && instruction.Operands[3] == 62);
        Gen5ScalarLaneTransferTests.ValidateWithInstalledSdk(shader.Spirv);
    }

    // One instruction of a module: its opcode and operand words.
    private readonly record struct SpirvInstruction(SpirvOp Op, uint[] Operands);

    private static List<SpirvInstruction> ReadInstructions(byte[] spirv)
    {
        Assert.NotEmpty(spirv);
        var words = new uint[spirv.Length / sizeof(uint)];
        Buffer.BlockCopy(spirv, 0, words, 0, spirv.Length);
        var instructions = new List<SpirvInstruction>();
        for (var offset = 5; offset < words.Length; offset += (int)(words[offset] >> 16))
        {
            instructions.Add(new SpirvInstruction((SpirvOp)(words[offset] & 0xFFFF), words[(offset + 1)..(offset + (int)(words[offset] >> 16))]));
        }

        return instructions;
    }

    private static Gen5ShaderInstruction Decode(params uint[] words)
    {
        var bytes = new byte[(words.Length + 1) * sizeof(uint)];
        for (var index = 0; index < words.Length; index++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(index * sizeof(uint)), words[index]);
        }

        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(words.Length * sizeof(uint)), 0xBF810000);
        var context = new CpuContext(new InstructionMemory(bytes), Generation.Gen5);
        Assert.True(Gen5ShaderTranslator.TryDecodeProgram(context, 0x1000, out var program, out var error), error);
        return program.Instructions[0];
    }

    private sealed class InstructionMemory(byte[] bytes) : ICpuMemory
    {
        public bool TryRead(ulong address, Span<byte> destination)
        {
            if (address < 0x1000 || destination.Length > bytes.Length ||
                address - 0x1000 > (ulong)(bytes.Length - destination.Length)) return false;
            bytes.AsSpan((int)(address - 0x1000), destination.Length).CopyTo(destination);
            return true;
        }

        public bool TryWrite(ulong address, ReadOnlySpan<byte> source) => false;
    }
}
