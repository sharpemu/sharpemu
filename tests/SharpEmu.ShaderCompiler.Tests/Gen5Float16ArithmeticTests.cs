// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using SharpEmu.HLE;
using SharpEmu.ShaderCompiler.Tests.Resources;
using SharpEmu.ShaderCompiler.Vulkan;
using Xunit;

namespace SharpEmu.ShaderCompiler.Tests;

public sealed class Gen5Float16ArithmeticTests
{
    private const ulong ShaderAddress = 0x1_0000_0000;
    private const uint SEndpgm = 0xBF810000;

    [Fact]
    public void LogicalLeftShift64DecodesAndCompiles()
    {
        var program = Decode([0xD6FF0021u, 0x00010303u, SEndpgm]);
        Assert.Equal("VLshlrevB64", program.Instructions[0].Opcode);
        Assert.Equal(2u, program.Instructions[0].DestinationWidth);
        var request = ResourceTestProgram.Request(program, userDataCount: 0);
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out _, out var error), error);
    }

    [Fact]
    public void ScalarLeadingZeroCountDecodesAndCompiles()
    {
        var program = Decode([0xBEEA156Au, SEndpgm]);
        var instruction = program.Instructions[0];
        Assert.Equal("SFlbitI32B32", instruction.Opcode);
        Assert.Equal(1u, instruction.DestinationWidth);
        Assert.Equal(106u, instruction.Destinations[0].Value);
        Assert.Equal(106u, instruction.Sources[0].Value);
        var request = ResourceTestProgram.Request(program, userDataCount: 0);
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out _, out var error), error);
    }

    [Fact]
    public void ScalarBitReplicationDecodesLiteralAndCompiles()
    {
        var program = Decode([0xBEEA3BFFu, 0x80010001u, SEndpgm]);
        var instruction = program.Instructions[0];
        Assert.Equal("SBitreplicateB64B32", instruction.Opcode);
        Assert.Equal(2u, instruction.DestinationWidth);
        Assert.Equal(106u, instruction.Destinations[0].Value);
        Assert.Equal(0x80010001u, instruction.Sources[0].Value);
        Assert.Equal(8u, program.Instructions[1].Pc);
        var request = ResourceTestProgram.Request(program, userDataCount: 0);
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out _, out var error), error);
    }

    [Fact]
    public void ScalarQuadMaskDecodesAndCompiles()
    {
        var program = Decode([0xBEEA2D6Au, SEndpgm]);
        var instruction = program.Instructions[0];
        Assert.Equal("SQuadmaskB64", instruction.Opcode);
        Assert.Equal(2u, instruction.DestinationWidth);
        Assert.Equal(106u, instruction.Destinations[0].Value);
        Assert.Equal(106u, instruction.Sources[0].Value);
        var request = ResourceTestProgram.Request(program, userDataCount: 0);
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out _, out var error), error);
    }

    [Fact]
    public void Float16FusedAddLiteralConsumesLiteralAndCompiles()
    {
        var program = Decode([0x700608F5u, 0xDEAD3800u, SEndpgm]);
        var instruction = program.Instructions[0];
        Assert.Equal("VFmaAkF16", instruction.Opcode);
        Assert.Equal(3, instruction.Sources.Count);
        Assert.Equal(Gen5OperandKind.LiteralConstant, instruction.Sources[2].Kind);
        Assert.Equal(0xDEAD3800u, instruction.Sources[2].Value);
        Assert.Equal(8u, program.Instructions[1].Pc);
        var request = ResourceTestProgram.Request(program, userDataCount: 0);
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out _, out var error), error);
    }

    [Fact]
    public void Float16MinimumThreeDecodesSelectedHalvesAndCompiles()
    {
        var program = Decode([0xD751280Au, 0x044A2B09u, SEndpgm]);
        Assert.Equal("VMin3F16", program.Instructions[0].Opcode);
        Assert.Equal(5u, Assert.IsType<Gen5Vop3Control>(program.Instructions[0].Control).OperandSelect);
        var request = ResourceTestProgram.Request(program, userDataCount: 0);
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out _, out var error), error);
    }

    [Theory]
    [InlineData(false, 0x57u, "VLogF16")]
    [InlineData(false, 0x54u, "VRcpF16")]
    [InlineData(false, 0x55u, "VSqrtF16")]
    [InlineData(true, 0x55u, "VSqrtF16")]
    [InlineData(true, 0x54u, "VRcpF16")]
    [InlineData(true, 0x57u, "VLogF16")]
    [InlineData(false, 0x58u, "VExpF16")]
    [InlineData(true, 0x58u, "VExpF16")]
    public void Float16TranscendentalDecodesAndCompiles(bool extended, uint opcode, string name)
    {
        var program = Decode(extended
            ? [(0x35u << 26) | ((0x180u + opcode) << 16), 257u, SEndpgm]
            : [0x7E000101u | (opcode << 9), SEndpgm]);
        Assert.Equal(name, program.Instructions[0].Opcode);
        var request = ResourceTestProgram.Request(program, userDataCount: 0);
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        Assert.DoesNotContain((ushort)SpirvCapability.Float16, ReadCapabilities(shader.Spirv));
    }

    [Fact]
    public void CompactFloat16ArithmeticDecodesAndCompilesWithoutNativeFloat16()
    {
        var program = Decode(
        [
            0x7E00AD01, // v_rsq_f16 v0, v1
            0x64000501, // v_add_f16 v0, v1, v2
            0x66060B04, // v_sub_f16 v3, v4, v5
            0x680C1107, // v_subrev_f16 v6, v7, v8
            0x6A12170A, // v_mul_f16 v9, v10, v11
            0x72181D0D, // v_max_f16 v12, v13, v14
            0x741E2310, // v_min_f16 v15, v16, v17
            SEndpgm,
        ]);

        Assert.Equal(
            ["VRsqF16", "VAddF16", "VSubF16", "VSubrevF16", "VMulF16", "VMaxF16", "VMinF16", "SEndpgm"],
            program.Instructions.Select(instruction => instruction.Opcode));

        var request = ResourceTestProgram.Request(program, userDataCount: 0);

        Assert.True(
            Gen5SpirvTranslator.TryCompileProgram(
                request,
                out var shader,
                out var error),
            error);

        var opcodes = ReadOpcodes(shader.Spirv);
        Assert.Contains((ushort)SpirvOp.FAdd, opcodes);
        Assert.Contains((ushort)SpirvOp.FSub, opcodes);
        Assert.Contains((ushort)SpirvOp.FMul, opcodes);
        // The reciprocal square root and the maximum are GLSL instructions.
        Assert.True(opcodes.Count(opcode => opcode == (ushort)SpirvOp.ExtInst) >= 2);
        Assert.DoesNotContain((ushort)SpirvCapability.Float16, ReadCapabilities(shader.Spirv));
    }

    // With NativeFloat16Conversions v_rcp_f16 widens its operand and narrows its result with OpFConvert, and the module declares
    // 16-bit floats with the float controls of the conversions (round-to-nearest-even, denormals and NaN kept, three execution
    // modes beside LocalSize).
    [Fact]
    public void NativeFloat16ConversionsDeclareTheirFloatControls()
    {
        var (plan, resources, layout) = ResourceTestProgram.Prepare(Decode([0x7E000000u | (0x54u << 9) | 257u, SEndpgm]), userDataCount: 0);
        var request = new ShaderCompileRequest(plan, resources, layout) { NativeFloat16Conversions = true };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        var opcodes = ReadOpcodes(shader.Spirv);
        Assert.Equal(2, opcodes.Count(opcode => opcode == (ushort)SpirvOp.FConvert));
        Assert.Equal(4, opcodes.Count(opcode => opcode == (ushort)SpirvOp.ExecutionMode));
        Assert.Superset(
            new HashSet<ushort>([(ushort)SpirvCapability.Float16, (ushort)SpirvCapability.DenormPreserve,
                (ushort)SpirvCapability.RoundingModeRte, (ushort)SpirvCapability.SignedZeroInfNanPreserve]),
            ReadCapabilities(shader.Spirv).ToHashSet());

        request = new ShaderCompileRequest(plan, resources, layout) { NativeFloat16Conversions = true, KeepsFloat16Denormals = true };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out shader, out error), error);
        Assert.DoesNotContain((ushort)SpirvCapability.DenormPreserve, ReadCapabilities(shader.Spirv));
        Assert.Equal(3, ReadOpcodes(shader.Spirv).Count(opcode => opcode == (ushort)SpirvOp.ExecutionMode));
    }

    // With NativeFloat16Conversions v_add_f16 adds its halves as an f16 OpFAdd, without a conversion, where the f32 forms keep
    // signed zero and NaN; without SignedZeroInfNanPreserve for 32 bits it keeps the f32 add between conversions.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NativeFloat16AddStaysInHalves(bool preserveNan)
    {
        var (plan, resources, layout) = ResourceTestProgram.Prepare(Decode([0x64000501, SEndpgm]), userDataCount: 0);
        var request = new ShaderCompileRequest(plan, resources, layout)
        {
            NativeFloat16Conversions = true, ShaderSignedZeroInfNanPreserveFloat32Supported = preserveNan,
        };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        var opcodes = ReadOpcodes(shader.Spirv);
        Assert.Equal(preserveNan ? 0 : 3, opcodes.Count(opcode => opcode == (ushort)SpirvOp.FConvert));
        // The f32 fallback adds negative zero to the narrowed half.
        Assert.Equal(preserveNan ? 1 : 2, opcodes.Count(opcode => opcode == (ushort)SpirvOp.FAdd));
        // The half that stays is copied, not masked.
        Assert.Equal(preserveNan ? 0 : 1, opcodes.Count(opcode => opcode == (ushort)SpirvOp.BitwiseOr));
        Assert.Contains((ushort)SpirvCapability.Float16, ReadCapabilities(shader.Spirv));
    }

    // v_rcp_f32 flushes its operand by a select, or leaves that to the module's denormal mode.
    [Theory]
    [InlineData(false, 2)]
    [InlineData(true, 1)]
    public void TheDenormalModeReplacesTheFlushSelects(bool flushMode, int selects)
    {
        var (plan, resources, layout) = ResourceTestProgram.Prepare(Decode([0x7E00_0000u | (0x2A << 9) | 257u, SEndpgm]), userDataCount: 0);
        var request = new ShaderCompileRequest(plan, resources, layout)
        {
            ShaderSignedZeroInfNanPreserveFloat32Supported = true, FlushFloat32Denormals = flushMode,
        };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        // One select is the EXEC guard of the write.
        Assert.Equal(selects, ReadOpcodes(shader.Spirv).Count(opcode => opcode == (ushort)SpirvOp.Select));
        Assert.Equal(flushMode, ReadCapabilities(shader.Spirv).Contains((ushort)SpirvCapability.DenormFlushToZero));
    }

    // Where the driver's f16 NMin orders -0 below +0, v_min_f16 is that instruction alone. IEEE mode, whose minimum quiets a
    // signaling NaN, and other drivers keep the written-out order.
    [Theory]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(false, false, false)]
    public void NativeFloat16MinimumIsOneInstruction(bool ordersZeros, bool ieeeMode, bool single)
    {
        var (plan, resources, layout) = ResourceTestProgram.Prepare(Decode([0x74000501, SEndpgm]), userDataCount: 0);
        var request = new ShaderCompileRequest(plan, resources, layout)
        {
            NativeFloat16Conversions = true, ShaderSignedZeroInfNanPreserveFloat32Supported = true,
            OrdersFloat16Zeros = ordersZeros, IeeeMode = ieeeMode,
        };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        // Beside the minimum only the EXEC guard of the write selects.
        var selects = ReadOpcodes(shader.Spirv).Count(opcode => opcode == (ushort)SpirvOp.Select);
        if (single) Assert.Equal(1, selects);
        else Assert.True(selects > 3, $"{selects} selects");
    }

    // With NativeFloat16Conversions and shaderFmaFloat16 v_fma_f16, v_pk_fma_f16 and v_pk_fmac_f16 are one OpFmaKHR, without
    // the conversions and the round-to-odd sequence of the f32 form. Without SignedZeroInfNanPreserve for 32 bits, or without
    // shaderFmaFloat16, they keep the f32 form: Vulkan lets GLSL Fma round the product and the sum apart.
    [Theory]
    [InlineData("VFmaF16", true, true)]
    [InlineData("VPkFmaF16", true, true)]
    [InlineData("VPkFmacF16", true, true)]
    [InlineData("VFmaF16", false, true)]
    [InlineData("VPkFmaF16", false, true)]
    [InlineData("VFmaF16", true, false)]
    [InlineData("VPkFmaF16", true, false)]
    [InlineData("VPkFmacF16", true, false)]
    public void NativeFloat16MultiplyAddIsOneFma(string opcode, bool preserveNan, bool fmaFloat16)
    {
        var a = Gen5Operand.Vector(1);
        var b = Gen5Operand.Vector(2);
        var c = Gen5Operand.Vector(3);
        Gen5ShaderInstruction instruction = opcode switch
        {
            "VFmaF16" => ResourceTestProgram.Vop3(0, opcode, 4, a, b, c),
            "VPkFmaF16" => new(0, Gen5ShaderEncoding.Vop3p, opcode, [0u, 0u], [a, b, c], [Gen5Operand.Vector(4)],
                new Gen5Vop3pControl(0, 7, 0, 0, false)),
            _ => ResourceTestProgram.Vop2(0, opcode, 4, a, b),
        };
        var (plan, resources, layout) = ResourceTestProgram.Prepare(
            ResourceTestProgram.Program(instruction, ResourceTestProgram.EndProgram(8)), userDataCount: 0);
        var request = new ShaderCompileRequest(plan, resources, layout)
        {
            NativeFloat16Conversions = true, ShaderSignedZeroInfNanPreserveFloat32Supported = preserveNan,
            SupportsFmaFloat16 = fmaFloat16,
        };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        var opcodes = ReadOpcodes(shader.Spirv);
        Assert.DoesNotContain(2u, RuntimeBufferFormatTests.FunctionControls(shader.Spirv));
        var native = preserveNan && fmaFloat16;
        Assert.Equal(native, !opcodes.Contains((ushort)SpirvOp.FConvert));
        Assert.Equal(native ? 1 : 0, opcodes.Count(op => op == (ushort)SpirvOp.FmaKhr));
        Assert.Equal(native, DeclaresCapability(shader.Spirv, SpirvCapability.FmaKhr));
        Assert.Equal(0, CountGlslFma(shader.Spirv));
    }

    // A native packed f16 result finds its NaN lanes on the bits (EveryHalfPairComputesAsTheFloatSequence checks them on the
    // device), without OpIsNan.
    [Theory]
    [InlineData("VPkAddF16")]
    [InlineData("VPkMulF16")]
    public void NativePackedFloat16ResultQuietsNanLanesOnTheBits(string opcode)
    {
        var instruction = new Gen5ShaderInstruction(0, Gen5ShaderEncoding.Vop3p, opcode, [0u, 0u],
            [Gen5Operand.Vector(1), Gen5Operand.Vector(2)], [Gen5Operand.Vector(4)], new Gen5Vop3pControl(0, 3, 0, 0, false));
        var (plan, resources, layout) = ResourceTestProgram.Prepare(
            ResourceTestProgram.Program(instruction, ResourceTestProgram.EndProgram(8)), userDataCount: 0);
        var request = new ShaderCompileRequest(plan, resources, layout)
        {
            NativeFloat16Conversions = true, ShaderSignedZeroInfNanPreserveFloat32Supported = true,
        };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        var opcodes = ReadOpcodes(shader.Spirv);
        Assert.Equal(1, opcodes.Count(op => op == (ushort)(opcode == "VPkAddF16" ? SpirvOp.FAdd : SpirvOp.FMul)));
        Assert.DoesNotContain((ushort)SpirvOp.IsNan, opcodes);
    }

    // An SDWA word select only picks the 16 bits an operand reads and the half the result goes to, so with native f16 the SDWA
    // forms of v_add_f16, v_sub_f16, v_mul_f16 and v_max_f16 are f16 ops as their VOP2 forms are (an f16 accumulate kernel of
    // Ghost of Yotei has 44 of them); SDWA abs, neg, clamp and output scaling keep the f32 forms.
    [Theory]
    [InlineData("VAddF16", SpirvOp.FAdd, 0u, false)]
    [InlineData("VSubF16", SpirvOp.FSub, 0u, false)]
    [InlineData("VMulF16", SpirvOp.FMul, 0u, false)]
    [InlineData("VMaxF16", SpirvOp.ExtInst, 0u, false)]
    [InlineData("VAddF16", SpirvOp.FAdd, 2u, false)]
    [InlineData("VMulF16", SpirvOp.FMul, 0u, true)]
    public void NativeFloat16SdwaWordOpsStayInHalves(string opcode, SpirvOp operation, uint negate, bool clamp)
    {
        var instruction = ResourceTestProgram.Vop2(0, opcode, 4, Gen5Operand.Vector(1), Gen5Operand.Vector(2)) with
        {
            Control = new Gen5SdwaControl(5, 2, 5, 4, false, false, 0, negate, 0, clamp, null),
        };
        var (plan, resources, layout) = ResourceTestProgram.Prepare(
            ResourceTestProgram.Program(instruction, ResourceTestProgram.EndProgram(8)), userDataCount: 0);
        var request = new ShaderCompileRequest(plan, resources, layout)
        {
            NativeFloat16Conversions = true, ShaderSignedZeroInfNanPreserveFloat32Supported = true,
        };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        var opcodes = ReadOpcodes(shader.Spirv);
        var native = negate == 0 && !clamp;
        Assert.Equal(native ? 0 : 3, opcodes.Count(op => op == (ushort)SpirvOp.FConvert));
        // Only the fallback for addition has two additions, one at each precision.
        Assert.Equal(!native && operation == SpirvOp.FAdd ? 2 : 1, opcodes.Count(op => op == (ushort)operation));
    }

    [Theory]
    [InlineData(0x7E0016F9u, 0x00060601u, 0, false)]
    [InlineData(0x7E0016F9u, 0x00160601u, 1, false)]
    [InlineData(0x7E0016F9u, 0x00260601u, 0, true)]
    [InlineData(0x7E0016F9u, 0x00150601u, 1, false)]
    [InlineData(0xD58B0000u, 0x00000101u, 0, false)]
    [InlineData(0xD58B0000u, 0x20000101u, 1, false)]
    [InlineData(0xD58B0100u, 0x00000101u, 0, true)]
    public void HalfWideningAppliesTheSourceModifiersToTheHalf(uint word, uint controlWord, int negations, bool absolute)
    {
        var conversion = Decode([word, controlWord, SEndpgm]).Instructions[0];
        Assert.Equal("VCvtF32F16", conversion.Opcode);
        var (plan, resources, layout) = ResourceTestProgram.Prepare(ResourceTestProgram.Program(
            conversion, ResourceTestProgram.BufferAccess(8, "BufferStoreDword", 4, vectorData: 0, vectorAddress: 2),
            ResourceTestProgram.EndProgram(16)));
        var request = new ShaderCompileRequest(plan, resources, layout)
        {
            NativeFloat16Conversions = true, ShaderSignedZeroInfNanPreserveFloat32Supported = true,
        };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        Assert.Equal(negations, ReadOpcodes(shader.Spirv).Count(op => op == (ushort)SpirvOp.FNegate));
        Assert.Equal(absolute ? 1 : 0, CountGlsl(shader.Spirv, 4));
    }

    private static bool DeclaresCapability(byte[] spirv, SpirvCapability capability)
    {
        for (var offset = 5 * sizeof(uint); offset < spirv.Length;)
        {
            var header = BinaryPrimitives.ReadUInt32LittleEndian(spirv.AsSpan(offset));
            if ((ushort)header == (ushort)SpirvOp.Capability &&
                BinaryPrimitives.ReadUInt32LittleEndian(spirv.AsSpan(offset + sizeof(uint))) == (uint)capability) return true;
            offset += (int)(header >> 16) * sizeof(uint);
        }

        return false;
    }

    private static int CountGlslFma(byte[] spirv) => CountGlsl(spirv, 50);

    private static int CountGlsl(byte[] spirv, uint instruction)
    {
        var count = 0;
        for (var offset = 5 * sizeof(uint); offset < spirv.Length;)
        {
            var header = BinaryPrimitives.ReadUInt32LittleEndian(spirv.AsSpan(offset));
            if ((ushort)header == (ushort)SpirvOp.ExtInst &&
                BinaryPrimitives.ReadUInt32LittleEndian(spirv.AsSpan(offset + 4 * sizeof(uint))) == instruction) count++;
            offset += (int)(header >> 16) * sizeof(uint);
        }

        return count;
    }

    [Theory]
    [InlineData(0x54u, "VRcpF16")]
    [InlineData(0x55u, "VSqrtF16")]
    [InlineData(0x57u, "VLogF16")]
    [InlineData(0x58u, "VExpF16")]
    [InlineData(0x5Bu, "VFloorF16")]
    [InlineData(0x5Cu, "VCeilF16")]
    [InlineData(0x5Du, "VTruncF16")]
    [InlineData(0x5Eu, "VRndneF16")]
    [InlineData(0x5Fu, "VFractF16")]
    [InlineData(0x60u, "VSinF16")]
    [InlineData(0x61u, "VCosF16")]
    public void Float16UnaryDecodesAndCompilesInBothEncodings(uint opcode, string name)
    {
        // VOP1 v0, v1 (Silent Hill f: v_log_f16), then the VOP3 form v2, v3.
        var program = Decode(
        [
            0x7E000000u | (opcode << 9) | 257u,
            (0x35u << 26) | ((0x180u + opcode) << 16) | 2u,
            259u,
            SEndpgm,
        ]);

        Assert.Equal([name, name, "SEndpgm"], program.Instructions.Select(instruction => instruction.Opcode));
        var request = ResourceTestProgram.Request(program, userDataCount: 0);
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        Assert.DoesNotContain((ushort)SpirvCapability.Float16, ReadCapabilities(shader.Spirv));
    }

    [Theory]
    [InlineData(0x50u, "VCvtF16U16", SpirvOp.ConvertUToF)]
    [InlineData(0x51u, "VCvtF16I16", SpirvOp.ConvertSToF)]
    [InlineData(0x53u, "VCvtI16F16", SpirvOp.ConvertFToS)]
    public void Float16IntegerConversionsDecodeAndCompileInBothEncodings(
        uint opcode,
        string name,
        SpirvOp conversion)
    {
        // VOP1 v0, v1, then the VOP3 form v2, v3.
        var program = Decode(
        [
            0x7E000000u | (opcode << 9) | 257u,
            (0x35u << 26) | ((0x180u + opcode) << 16) | 2u,
            259u,
            SEndpgm,
        ]);

        Assert.Equal([name, name, "SEndpgm"], program.Instructions.Select(instruction => instruction.Opcode));
        var request = ResourceTestProgram.Request(program, userDataCount: 0);
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        Assert.Contains((ushort)conversion, ReadOpcodes(shader.Spirv));
        Assert.DoesNotContain((ushort)SpirvCapability.Float16, ReadCapabilities(shader.Spirv));
    }

    [Theory]
    [InlineData(0x351u, "VMin3F16")]
    [InlineData(0x354u, "VMax3F16")]
    [InlineData(0x357u, "VMed3F16")]
    public void Vop3Float16ThreeOperandMinMaxDecodesAndCompiles(uint opcode, string name)
    {
        // Silent Hill's pixel shaders use v_min3_f16.
        var program = Decode(
        [
            (0x35u << 26) | (opcode << 16) | 122u,
            261u | (262u << 9) | (263u << 18),
            SEndpgm,
        ]);

        Assert.Equal(name, program.Instructions[0].Opcode);
        var request = ResourceTestProgram.Request(program, userDataCount: 0);
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        Assert.DoesNotContain((ushort)SpirvCapability.Float16, ReadCapabilities(shader.Spirv));
    }

    [Fact]
    public void Vop3Float16FmaDecodesAndCompiles()
    {
        var program = Decode(
        [
            (0x35u << 26) | (0x34Bu << 16) | 122u,
            261u | (262u << 9) | (263u << 18),
            SEndpgm,
        ]);

        Assert.Equal("VFmaF16", program.Instructions[0].Opcode);
        var request = ResourceTestProgram.Request(program, userDataCount: 0);
        Assert.True(
            Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error),
            error);
        // The product and the sum of the round-to-odd fma.
        var opcodes = ReadOpcodes(shader.Spirv);
        Assert.Contains((ushort)SpirvOp.FMul, opcodes);
        Assert.Contains((ushort)SpirvOp.FAdd, opcodes);
        Assert.DoesNotContain((ushort)SpirvCapability.Float16, ReadCapabilities(shader.Spirv));
    }

    [Fact]
    public void PackedFloat16MultiplyAcceptsLiteralOperand()
    {
        var program = Decode(
        [
            (0x33u << 26) | (0x10u << 16) | 1u,
            0xFFu | (258u << 9),
            0x00002C00u,
            SEndpgm,
        ]);

        Assert.Equal("VPkMulF16", program.Instructions[0].Opcode);
        Assert.Equal(Gen5OperandKind.LiteralConstant, program.Instructions[0].Sources[0].Kind);
        Assert.Equal(0x00002C00u, program.Instructions[0].Sources[0].Value);
        var request = ResourceTestProgram.Request(program, userDataCount: 0);
        Assert.True(
            Gen5SpirvTranslator.TryCompileProgram(request, out _, out var error),
            error);
    }

    private static Gen5ShaderProgram Decode(IReadOnlyList<uint> words)
    {
        var memory = new TestCpuMemory(ShaderAddress, words.Count * sizeof(uint));
        var bytes = new byte[words.Count * sizeof(uint)];
        for (var index = 0; index < words.Count; index++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(
                bytes.AsSpan(index * sizeof(uint)),
                words[index]);
        }

        Assert.True(memory.TryWrite(ShaderAddress, bytes));
        var context = new CpuContext(memory, Generation.Gen5);
        Assert.True(
            Gen5ShaderTranslator.TryDecodeProgram(
                context,
                ShaderAddress,
                out var program,
                out var error),
            error);
        return program;
    }

    private static IReadOnlyList<ushort> ReadOpcodes(byte[] spirv) =>
        ReadInstructions(spirv)
            .Select(instruction => instruction.Opcode)
            .ToArray();

    private static IReadOnlyList<ushort> ReadCapabilities(byte[] spirv) =>
        ReadInstructions(spirv)
            .Where(instruction => instruction.Opcode == (ushort)SpirvOp.Capability)
            .Select(instruction => (ushort)instruction.FirstOperand)
            .ToArray();

    private static IReadOnlyList<(ushort Opcode, uint FirstOperand)> ReadInstructions(
        byte[] spirv)
    {
        Assert.Equal(0x07230203u, BinaryPrimitives.ReadUInt32LittleEndian(spirv));
        var instructions = new List<(ushort Opcode, uint FirstOperand)>();
        for (var offset = 5 * sizeof(uint); offset < spirv.Length;)
        {
            var header = BinaryPrimitives.ReadUInt32LittleEndian(spirv.AsSpan(offset));
            var wordCount = checked((int)(header >> 16));
            Assert.InRange(wordCount, 1, (spirv.Length - offset) / sizeof(uint));
            var firstOperand = wordCount > 1
                ? BinaryPrimitives.ReadUInt32LittleEndian(spirv.AsSpan(offset + sizeof(uint)))
                : 0;
            instructions.Add(((ushort)header, firstOperand));
            offset += wordCount * sizeof(uint);
        }

        return instructions;
    }

    private sealed class TestCpuMemory(ulong baseAddress, int size) : ICpuMemory
    {
        private readonly byte[] _storage = new byte[size];

        public bool TryRead(ulong virtualAddress, Span<byte> destination)
        {
            if (!TryResolve(virtualAddress, destination.Length, out var offset))
            {
                return false;
            }

            _storage.AsSpan(offset, destination.Length).CopyTo(destination);
            return true;
        }

        public bool TryWrite(ulong virtualAddress, ReadOnlySpan<byte> source)
        {
            if (!TryResolve(virtualAddress, source.Length, out var offset))
            {
                return false;
            }

            source.CopyTo(_storage.AsSpan(offset, source.Length));
            return true;
        }

        private bool TryResolve(ulong address, int length, out int offset)
        {
            offset = 0;
            if (address < baseAddress || address - baseAddress > int.MaxValue)
            {
                return false;
            }

            offset = (int)(address - baseAddress);
            return offset <= _storage.Length - length;
        }
    }
}
