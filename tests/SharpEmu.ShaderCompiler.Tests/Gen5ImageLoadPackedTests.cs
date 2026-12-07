// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Tests.Resources;
using SharpEmu.ShaderCompiler.Vulkan;
using Xunit;

namespace SharpEmu.ShaderCompiler.Tests;

// IMAGE_LOAD_PCK, _PCK_SGN, _MIP_PCK and _MIP_PCK_SGN return each component's raw bits, not the format-converted value.
public sealed class Gen5ImageLoadPackedTests
{
    private const ulong ShaderAddress = 0x1_0000_C000;
    private const uint ImageType2D = 9;
    private const uint Format8888Unorm = 56;
    private const uint Format8888Snorm = 57;
    private const uint Format1616Float = 29;
    private const uint Format32Float = 22;
    private const uint Format8Uint = 5;
    private const uint Format111110Float = 43;

    [Theory]
    [InlineData(0x00u, "ImageLoad")]
    [InlineData(0x01u, "ImageLoadMip")]
    [InlineData(0x02u, "ImageLoadPck")]
    [InlineData(0x03u, "ImageLoadPckSgn")]
    [InlineData(0x04u, "ImageLoadMipPck")]
    [InlineData(0x05u, "ImageLoadMipPckSgn")]
    public void PackedLoadOpcodesDecode(uint opcode, string expected)
    {
        // image_load_pck* v[0:3], v[4:7], s[8:15] dmask:0xf
        var program = DecodeHarness.Decode(0xF0000000u | (opcode << 18) | (0xFu << 8), 4u | (2u << 16), 0xBF810000u);

        var instruction = program.Instructions[0];
        Assert.Equal(Gen5ShaderEncoding.Mimg, instruction.Encoding);
        Assert.Equal(expected, instruction.Opcode);
        Assert.IsType<Gen5ImageControl>(instruction.Control);
    }

    [Theory]
    [InlineData("ImageLoadMip", true)]
    [InlineData("ImageLoadMipPck", true)]
    [InlineData("ImageLoadMipPckSgn", true)]
    [InlineData("ImageLoadPck", false)]
    [InlineData("ImageLoadPckSgn", false)]
    [InlineData("ImageLoad", false)]
    public void MipPackedLoadsTakeAMipLevel(string opcode, bool mip)
    {
        Assert.Equal(mip, Gen5ShaderTranslator.IsImageLoadMipOperation(opcode));
        Assert.True(Gen5ShaderTranslator.IsImageLoadOperation(opcode));
    }

    private static (List<SpirvOp> Opcodes, string Error, bool Compiled) Compile(string opcode, uint format, uint dmask = 0xF, bool d16 = false)
    {
        var addressCount = Gen5ShaderTranslator.IsImageLoadMipOperation(opcode) ? 3 : 2;
        var control = new Gen5ImageControl(dmask, 0, Enumerable.Range(0, addressCount).Select(static value => (uint)value).ToArray(), 4, 8, 16,
            1, false, false, false, false, d16);
        var program = new Gen5ShaderProgram(ShaderAddress,
        [
            new Gen5ShaderInstruction(0, Gen5ShaderEncoding.Mimg, opcode, [], [], [], control),
            new Gen5ShaderInstruction(8, Gen5ShaderEncoding.Sopp, "SEndpgm", [0xBF810000], [], [], null),
        ]);
        var plan = ShaderResourcePlan.Extract(program, ShaderStage.Pixel, ResourceTestProgram.Hash, 0, 20);
        var userData = new uint[20];
        userData[8] = 0x20;
        userData[9] = format << 20;
        userData[11] = ImageType2D << 28;
        var snapshot = new ResourceSnapshot();
        var specialization = new ResourceSpecialization();
        Assert.True(ResourceMaterializer.Materialize(plan, ResourceTestProgram.Inputs(userData), ref snapshot, ref specialization));
        var resources = ResourceMaterializer.ApplyTo(plan, specialization);
        var layout = BindingLayout.Allocate(resources.Info, BindingLayout.CollectUserDataRegisters(program, 0, 20), false,
            ShaderCompileRequest.RequiresFlattenedTable(plan, resources), false);
        var request = new ShaderCompileRequest(plan, resources, layout)
        {
            PixelOutputs = [new Gen5PixelOutputBinding(0, 0, Gen5PixelOutputKind.Float)],
        };
        var compiled = Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error);
        var opcodes = new List<SpirvOp>();
        if (compiled)
        {
            for (var index = 20; index + 4 <= shader.Spirv.Length;)
            {
                var word = BitConverter.ToUInt32(shader.Spirv, index);
                opcodes.Add((SpirvOp)(word & 0xFFFF));
                index += (int)(word >> 16) * sizeof(uint);
            }
        }

        return (opcodes, error, compiled);
    }

    [Fact]
    public void ThePackedLoadRecordsTheDescriptorFormatInTheSpecialization()
    {
        var control = new Gen5ImageControl(0xF, 0, [0, 1], 4, 8, 16, 1, false, false, false, false, false);
        var program = new Gen5ShaderProgram(ShaderAddress,
        [
            new Gen5ShaderInstruction(0, Gen5ShaderEncoding.Mimg, "ImageLoadPck", [], [], [], control),
            new Gen5ShaderInstruction(8, Gen5ShaderEncoding.Sopp, "SEndpgm", [0xBF810000], [], [], null),
        ]);
        var plan = ShaderResourcePlan.Extract(program, ShaderStage.Pixel, ResourceTestProgram.Hash, 0, 20);
        var userData = new uint[20];
        userData[8] = 0x20;
        userData[9] = Format8888Unorm << 20;
        userData[11] = ImageType2D << 28;
        var snapshot = new ResourceSnapshot();
        var specialization = new ResourceSpecialization();
        Assert.True(ResourceMaterializer.Materialize(plan, ResourceTestProgram.Inputs(userData), ref snapshot, ref specialization));

        Assert.Equal(Format8888Unorm, Assert.Single(specialization.Images).RawFormat);
    }

    [Theory]
    [InlineData("ImageLoadPck", Format8888Unorm)]
    [InlineData("ImageLoadPckSgn", Format8888Snorm)]
    [InlineData("ImageLoadMipPck", Format8888Unorm)]
    public void ANormalizedTextureIsFetchedThenQuantizedBackToItsCodes(string opcode, uint format)
    {
        var (opcodes, error, compiled) = Compile(opcode, format);
        Assert.True(compiled, error);

        Assert.Contains(SpirvOp.ImageFetch, opcodes);
        Assert.Contains(SpirvOp.ConvertFToU, opcodes);
        var plain = Compile("ImageLoad", format).Opcodes;
        var signed = opcode.EndsWith("Sgn", StringComparison.Ordinal);
        Assert.Equal(signed, opcodes.Count(item => item == SpirvOp.BitFieldSExtract) > plain.Count(item => item == SpirvOp.BitFieldSExtract));
    }

    [Theory]
    [InlineData(Format1616Float)]
    [InlineData(Format32Float)]
    [InlineData(Format8Uint)]
    public void FloatAndIntegerTexturesCompile(uint format)
    {
        var (opcodes, error, compiled) = Compile("ImageLoadPck", format);

        Assert.True(compiled, error);
        Assert.Contains(SpirvOp.ImageFetch, opcodes);
    }
    [Fact]
    public void ThePackedLoadAddsNoConversionToAPlainLoad()
    {
        var plain = Compile("ImageLoad", Format8888Unorm).Opcodes;
        var packed = Compile("ImageLoadPck", Format8888Unorm).Opcodes;

        Assert.DoesNotContain(SpirvOp.ConvertFToU, plain);
        Assert.Contains(SpirvOp.ConvertFToU, packed);
    }

    [Fact]
    public void ADmaskOfOneComponentConvertsOnlyThatComponent()
    {
        var all = Compile("ImageLoadPck", Format8888Unorm).Opcodes;
        var one = Compile("ImageLoadPck", Format8888Unorm, dmask: 0x1).Opcodes;

        Assert.True(one.Count(item => item == SpirvOp.ConvertFToU) < all.Count(item => item == SpirvOp.ConvertFToU));
    }

    [Fact]
    public void ARawLoadOfSmallFloatsShiftsTheirHalfBits()
    {
        var (opcodes, error, compiled) = Compile("ImageLoadPck", Format111110Float);

        Assert.True(compiled, error);
        Assert.Contains(SpirvOp.ShiftRightLogical, opcodes);
    }

    [Fact]
    public void APackedLoadOfAPackedD16TexelStillCompiles()
    {
        var (_, error, compiled) = Compile("ImageLoadPck", Format1616Float, dmask: 0x3, d16: true);

        Assert.True(compiled, error);
    }
}
