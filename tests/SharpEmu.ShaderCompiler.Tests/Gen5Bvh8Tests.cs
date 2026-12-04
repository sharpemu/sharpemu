// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Vulkan;
using Xunit;

namespace SharpEmu.ShaderCompiler.Tests;

public sealed class Gen5Bvh8Tests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Bvh8DeclaresResultsAndInOutRayRegisters(bool nsa)
    {
        var opcode = 0xF1949F01u;
        var operands = 0x000A200Cu;
        var program = nsa
            ? DecodeHarness.Decode(opcode | 4, operands, 0x301E1D1C, 0x00003E38, 0xBF810000)
            : DecodeHarness.Decode(opcode, operands, 0xBF810000);
        var intersect = program.Instructions[0];
        Assert.Equal("ImageBvh8IntersectRay", intersect.Opcode);

        uint[] addressRegisters = nsa
            ? [12, 28, 29, 30, 48, 49, 50, 56, 57, 58, 62]
            : [12, 13, 14, 15, 16, 17, 18, 19, 20, 21, 22];
        Assert.Equal(addressRegisters.Select(Gen5Operand.Vector).Append(Gen5Operand.Scalar(40)), intersect.Sources);
        Assert.Equal(Enumerable.Range(32, 10).Select(register => Gen5Operand.Vector((uint)register))
            .Concat(addressRegisters.Skip(4).Take(6).Select(Gen5Operand.Vector)), intersect.Destinations);

        var plan = ShaderResourcePlan.Extract(program, ShaderStage.Compute, 1, 40, 4);
        Assert.True(plan.Info.UsesDeviceAddresses);
        Assert.False(plan.DeviceAddressReadsBounded);
        Assert.False(plan.DeviceAddressReadsWindowed);
        Assert.Empty(plan.Info.Images);
        var resources = ResourceMaterializer.ApplyTo(plan, new ResourceSpecialization());
        var layout = BindingLayout.Allocate(resources.Info, BindingLayout.CollectUserDataRegisters(program, 40, 4),
            false, ShaderCompileRequest.RequiresFlattenedTable(plan, resources), false, 0);
        var request = new ShaderCompileRequest(plan, resources, layout) { WaveSize = 32, LocalSizeX = 32 };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var compiled, out var error), error);
        Gen5MipStatisticsTests.ValidateWhenAvailable(compiled.Spirv);
    }

    [Theory]
    [InlineData(0xF1949F01u, 0x000A0E0Cu)]
    [InlineData(0xF1940F01u, 0x000A200Cu)]
    [InlineData(0xF1949F01u, 0x400A200Cu)]
    public void Bvh8RejectsUnsupportedEncodings(uint word, uint extra)
    {
        Assert.False(DecodeHarness.TryDecode(out _, out var error, word, extra, 0xBF810000));
        Assert.Contains("BVH8", error, StringComparison.Ordinal);
    }

    [Fact]
    public void BvhStackReadsChildrenAndWritesNodeAndStackAddress()
    {
        var program = DecodeHarness.Decode(0xDB840010, 0x00003C35, 0xBF810000);
        var stack = program.Instructions[0];
        Assert.Equal("DsBvhStackPush8Pop1RtnB32", stack.Opcode);
        Assert.Equal(new uint[] { 53, 60, 0, 1, 2, 3, 4, 5, 6, 7 }.Select(Gen5Operand.Vector), stack.Sources);
        Assert.Equal([Gen5Operand.Vector(0), Gen5Operand.Vector(53)], stack.Destinations);

        var plan = ShaderResourcePlan.Extract(program, ShaderStage.Compute, 1, 0, 0);
        var access = Assert.Single(plan.Memory.Entries, entry => entry.Kind == MemoryResourceKind.LocalDataShare);
        Assert.Equal(MemoryAccess.Atomic, access.Access);
        Assert.Equal(0u, access.Offset);
        var resources = ResourceMaterializer.ApplyTo(plan, new ResourceSpecialization());
        var layout = BindingLayout.Allocate(resources.Info, BindingLayout.CollectUserDataRegisters(program, 0, 0),
            false, ShaderCompileRequest.RequiresFlattenedTable(plan, resources), false, 0);
        var request = new ShaderCompileRequest(plan, resources, layout)
        {
            WaveSize = 32, LocalSizeX = 32, LocalDataShareDwords = 16 * 32,
        };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var compiled, out var error), error);
        Gen5MipStatisticsTests.ValidateWhenAvailable(compiled.Spirv);
    }

    [Theory]
    [InlineData(0xDB840007u, 0x00003C35u)]
    [InlineData(0xDB840020u, 0x00003C35u)]
    [InlineData(0xDB860010u, 0x00003C35u)]
    [InlineData(0xDB840010u, 0x35003C35u)]
    [InlineData(0xDB840010u, 0x00F93C35u)]
    public void BvhStackRejectsUnsupportedOperands(uint word, uint extra)
    {
        Assert.False(DecodeHarness.TryDecode(out _, out var error, word, extra, 0xBF810000));
        Assert.Contains("BVH stack", error, StringComparison.Ordinal);
    }
}
