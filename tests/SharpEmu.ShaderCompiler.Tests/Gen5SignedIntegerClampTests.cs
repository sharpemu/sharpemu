// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Tests.Resources;
using SharpEmu.ShaderCompiler.Vulkan;
using Xunit;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.ShaderCompiler.Tests;

// V_ADD_NC_I32 and V_SUB_NC_I32 (VOP3 opcodes 0x37F and 0x376) wrap like their unsigned forms; CLAMP saturates them to
// the signed 32-bit range instead.
public sealed class Gen5SignedIntegerClampTests
{
    private const ulong OutputAddress = 0x2_0000_0000;

    [Theory]
    [InlineData(0x37Fu, false, "VAddI32")]
    [InlineData(0x37Fu, true, "VAddNcI32")]
    [InlineData(0x376u, false, "VSubI32")]
    [InlineData(0x376u, true, "VSubNcI32")]
    public void ClampSelectsTheSignedForm(uint opcode, bool clamp, string name)
    {
        var instruction = Decode(opcode, clamp);
        Assert.Equal(name, instruction.Opcode);
        Assert.Equal(clamp, Assert.IsType<Gen5Vop3Control>(instruction.Control).Clamp);
        Assert.Equal(new[] { Gen5Operand.Vector(1), Gen5Operand.Vector(2) }, instruction.Sources.Take(2));
        Assert.Equal(Gen5Operand.Vector(3), Assert.Single(instruction.Destinations));
    }

    [Theory]
    [InlineData(0x37Fu, true, 0x7FFF_FFFFu, 1u, 0x7FFF_FFFFu)]
    [InlineData(0x37Fu, false, 0x7FFF_FFFFu, 1u, 0x8000_0000u)]
    [InlineData(0x37Fu, true, 0x8000_0000u, 0xFFFF_FFFFu, 0x8000_0000u)]
    [InlineData(0x37Fu, true, 0x8000_0000u, 0x7FFF_FFFFu, 0xFFFF_FFFFu)]
    [InlineData(0x37Fu, true, 5u, 0xFFFF_FFFDu, 2u)]
    [InlineData(0x376u, true, 0x8000_0000u, 1u, 0x8000_0000u)]
    [InlineData(0x376u, false, 0x8000_0000u, 1u, 0x7FFF_FFFFu)]
    [InlineData(0x376u, true, 0x7FFF_FFFFu, 0xFFFF_FFFFu, 0x7FFF_FFFFu)]
    [InlineData(0x376u, true, 0u, 0x8000_0000u, 0x7FFF_FFFFu)]
    [InlineData(0x376u, true, 3u, 5u, 0xFFFF_FFFEu)]
    public void ClampSaturatesTheSignedResult(uint opcode, bool clamp, uint left, uint right, uint expected)
    {
        var program = Program(
            MoveScalar(0x00, 14, unchecked((uint)OutputAddress)),
            MoveScalar(0x08, 15, (uint)(OutputAddress >> 32)),
            MoveVector(0x10, 0, 0),
            MoveVector(0x18, 1, left),
            MoveVector(0x20, 2, right),
            Decode(opcode, clamp) with { Pc = 0x28 },
            GlobalMemory(0x30, "GlobalStoreDword", 14, 0, 0, 3),
            EndProgram(0x38));
        var plan = Extract(program, userDataCount: 0);
        var resources = ResourceMaterializer.ApplyTo(plan, ResourceSpecialization.Default(plan.Info));
        var layout = BindingLayout.Allocate(resources.Info, [], false, ShaderCompileRequest.RequiresFlattenedTable(plan, resources),
            BindingLayout.ReadsShaderBase(program));
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(new ShaderCompileRequest(plan, resources, layout), out var shader, out var error), error);
        Gen5MipStatisticsTests.ValidateWhenAvailable(shader.Spirv);

        var written = new Dictionary<ulong, uint>();
        // The flattened table holds the store range: the output, 64 KiB.
        ulong? HostWord(string name, string path) => name != "flattenedResourceTable" ? null : path switch
        {
            ".0.0" => unchecked((uint)OutputAddress),
            ".0.1" => OutputAddress >> 32,
            ".0.2" => 0x10000ul,
            _ => null,
        };
        new SpirvExecutor(shader.Spirv) { HostWord = HostWord }.Run(_ => 0, (address, value) => written[address] = value);
        Assert.Equal(expected, written[OutputAddress]);
    }

    // VOP3: encoding D4, OP [25:16], CLAMP [15], VDST v3; SRC0 v1, SRC1 v2 and an unused inline zero in SRC2.
    private static Gen5ShaderInstruction Decode(uint opcode, bool clamp) =>
        DecodeHarness.Decode(0xD4000000u | (opcode << 16) | (clamp ? 1u << 15 : 0) | 3, 0x101u | (0x102u << 9) | (0x80u << 18),
            0xBF810000).Instructions[0];
}
