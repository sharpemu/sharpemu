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

    private uint[] Run(Gen5ShaderProgram program, uint[] inputs)
    {
        var vulkan = fixture.Vulkan;
        var (plan, resources, layout) = Prepare(program);
        var request = new ShaderCompileRequest(plan, resources, layout) { LocalSizeX = 1, ThreadCountX = 1 };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        using var harness = new ImageTestHarness(vulkan);
        using var runner = new LayoutComputeRunner(harness, request, shader.Spirv);
        var outputs = inputs.Select(input =>
        {
            var result = runner.CreateBuffer(64);
            var registers = new uint[256];
            registers[6] = 64;
            registers[20] = input;
            harness.Run(() => runner.Dispatch(registers,
                new Dictionary<DescriptorBindingKind, GpuBuffer[]> { [DescriptorBindingKind.Buffers] = [result] }, 1));
            return BinaryPrimitives.ReadUInt32LittleEndian(runner.ReadBack(result, 0, sizeof(uint)));
        }).ToArray();
        harness.AssertNoValidationMessages();
        return outputs;
    }
}
