// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Vulkan;
using Xunit;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.Libs.Tests.Gpu.Vulkan;

public sealed class StructuredBlockOrderDeviceTests(HeadlessVulkanFixture fixture) : IClassFixture<HeadlessVulkanFixture>
{
    [Fact]
    public void TheElsePartRunsWhenOnlyTheSecondConditionFails()
    {
        var program = Program(
            Sopc(0, "SBitcmp0B32", Gen5Operand.Scalar(20), Operand(0)),
            Branch(4, "SCbranchScc1", 4),
            Sopc(8, "SBitcmp0B32", Gen5Operand.Scalar(20), Operand(1)),
            Branch(12, "SCbranchScc1", 2),
            MoveScalar(16, 1, 5),
            Branch(20, "SBranch", 1),
            MoveScalar(24, 1, 9),
            MoveVectorFromScalar(28, 2, 1),
            BufferAccess(32, "BufferStoreDword", 4, vectorData: 2),
            EndProgram(36));
        if (!GatePrerequisites.Ready(fixture.Vulkan, shaderInt64: true)) return;
        Assert.Equal([9u, 9u, 9u, 5u], Run(program, [0, 1, 2, 3]));
    }

    [Fact]
    public void ABlockPlacedAfterTheEndAndABranchOutOfTwoLoopsRunAsWritten()
    {
        var program = Program(
            MoveScalar(0, 1, 0),
            MoveScalar(4, 0, 0),
            Sopc(8, "SBitcmp1B32", Gen5Operand.Scalar(20), Operand(0)),
            Branch(12, "SCbranchScc1", 14),
            MoveScalar(16, 3, 0),
            Sop2(20, "SAddU32", 1, Gen5Operand.Scalar(1), Operand(1)),
            Sop2(24, "SAddU32", 3, Gen5Operand.Scalar(3), Operand(1)),
            Sopc(28, "SCmpGeU32", Gen5Operand.Scalar(1), Gen5Operand.Scalar(21)),
            Branch(32, "SCbranchScc1", 6),
            Sopc(36, "SCmpLtU32", Gen5Operand.Scalar(3), Operand(3)),
            Branch(40, "SCbranchScc1", -6),
            Sop2(44, "SAddU32", 0, Gen5Operand.Scalar(0), Operand(1)),
            Sopc(48, "SCmpLtU32", Gen5Operand.Scalar(0), Operand(4)),
            Branch(52, "SCbranchScc1", -10),
            Sop2(56, "SAddU32", 1, Gen5Operand.Scalar(1), Operand(50)),
            MoveVectorFromScalar(60, 2, 1),
            BufferAccess(64, "BufferStoreDword", 4, vectorData: 2),
            EndProgram(68),
            MoveScalar(72, 1, 30),
            Branch(76, "SBranch", -16));
        if (!GatePrerequisites.Ready(fixture.Vulkan, shaderInt64: true)) return;
        Assert.Equal([7u, 31u], Run(program, [0, 1], limit: 7));
        Assert.Equal([62u, 92u], Run(program, [0, 1], limit: 1000));
    }

    private uint[] Run(Gen5ShaderProgram program, uint[] inputs, uint limit = 0)
    {
        var vulkan = fixture.Vulkan;
        var (plan, resources, layout) = Prepare(program);
        var request = new ShaderCompileRequest(plan, resources, layout) { LocalSizeX = 1, ThreadCountX = 1 };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        using var harness = new ImageTestHarness(vulkan!);
        using var runner = new LayoutComputeRunner(harness, request, shader.Spirv);
        var outputs = inputs.Select(input =>
        {
            var result = runner.CreateBuffer(64);
            var registers = new uint[256];
            registers[6] = 64;
            registers[20] = input;
            registers[21] = limit;
            harness.Run(() => runner.Dispatch(registers,
                new Dictionary<DescriptorBindingKind, GpuBuffer[]> { [DescriptorBindingKind.Buffers] = [result] }, 1));
            return BinaryPrimitives.ReadUInt32LittleEndian(runner.ReadBack(result, 0, sizeof(uint)));
        }).ToArray();
        harness.AssertNoValidationMessages();
        return outputs;
    }
}
