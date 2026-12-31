// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.ShaderCompiler.Ir;
using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Tests.Resources;
using Xunit;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.ShaderCompiler.Tests;

// Which V_CVT_PKRTZ_F16_F32 operands are texels as a load read them, and which descriptors make them halves.
public sealed class NarrowedTexelTests
{
    private static Gen5ShaderInstruction Image(uint pc, string opcode, uint data, bool d16 = false) =>
        new(pc, Gen5ShaderEncoding.Mimg, opcode, [0u, 0u], [Gen5Operand.Vector(0)], [Gen5Operand.Vector(data)],
            new Gen5ImageControl(0xF, 0, [0, 1], data, 8, 16, 1, false, false, false, false, d16));

    private static Gen5ShaderInstruction Pack(uint pc) =>
        Vop3(pc, "VCvtPkrtzF16F32", 10, Gen5Operand.Vector(4), Gen5Operand.Vector(7));

    private static readonly Gen5ShaderInstruction WriteExec =
        new(8, Gen5ShaderEncoding.Sop1, "SMovB64", [0u], [Gen5Operand.Source(193)], [Gen5Operand.Scalar(126)], null);

    [Fact]
    public void ALoadedTexelIsFollowedToItsConversion()
    {
        var found = Gen5VectorObservationAnalysis.TexelsNarrowedToHalves(Program(Image(0, "ImageLoad", 4), MoveVector(8, 5, 0), Pack(16), EndProgram(24)));
        Assert.Equal(2, found.Count);
        Assert.Equal(0u, found[(16, 0)]);
        Assert.Equal(0u, found[(16, 1)]);
    }

    // A filtered or gathered value, a D16 texel, a value computed since, and one that other lanes may hold.
    [Theory]
    [InlineData("ImageSampleLz", false, null, 0)]
    [InlineData("ImageGather4Lz", false, null, 0)]
    [InlineData("ImageLoad", true, null, 0)]
    [InlineData("ImageLoad", false, "write", 1)]
    [InlineData("ImageLoad", false, "exec", 0)]
    public void OtherValuesAreRounded(string opcode, bool d16, string? between, int expected)
    {
        var middle = between switch { "write" => Vop2(8, "VAddF32", 4, Gen5Operand.Vector(4), Gen5Operand.Vector(4)), "exec" => WriteExec, _ => MoveVector(8, 20, 0) };
        Assert.Equal(expected, Gen5VectorObservationAnalysis.TexelsNarrowedToHalves(Program(Image(0, opcode, 4, d16), middle, Pack(16), EndProgram(24))).Count);
    }

    // A branch over the load reaches the conversion with whatever the registers held.
    [Fact]
    public void AJoinForgetsTheTexels()
    {
        var program = Program(
            Branch(0, "SCbranchScc0", 2),
            Image(4, "ImageLoad", 4), Pack(12), EndProgram(20));
        Assert.Empty(Gen5VectorObservationAnalysis.TexelsNarrowedToHalves(program));
    }

    [Theory]
    [InlineData(71u, 71u)]
    [InlineData(29u, 29u)]
    [InlineData(13u, 0u)] // 16_FLOAT may view a 16-bit unorm depth image.
    [InlineData(56u, 0u)]
    [InlineData(77u, 0u)]
    public void OnlyAnImageOfHalvesIsRecorded(uint format, uint recorded)
    {
        Assert.Equal(recorded, RawFormat(Program(Image(0, "ImageLoad", 4), Pack(8), EndProgram(16)), format));
        Assert.Equal(0u, RawFormat(Program(Image(0, "ImageLoad", 4), EndProgram(8)), format));
    }

    private static uint RawFormat(Gen5ShaderProgram program, uint format)
    {
        var plan = ShaderResourcePlan.Extract(program, ShaderStage.Compute, Hash, 0, 20);
        var userData = new uint[20];
        userData[8] = 0x20;
        userData[9] = format << 20;
        userData[11] = 9u << 28;
        var snapshot = new ResourceSnapshot();
        var specialization = new ResourceSpecialization();
        Assert.True(ResourceMaterializer.Materialize(plan, Inputs(userData), ref snapshot, ref specialization));
        return Assert.Single(specialization.Images).RawFormat;
    }
}
