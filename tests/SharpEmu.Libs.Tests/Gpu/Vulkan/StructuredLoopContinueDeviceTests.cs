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

public sealed class StructuredLoopContinueDeviceTests(HeadlessVulkanFixture fixture) : IClassFixture<HeadlessVulkanFixture>
{
    [Fact]
    public void AnSBranchBackToTheHeaderSkipsTheRestOfTheBodyAndTheLatchCondition()
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan, shaderInt64: true)) return;
        var program = Program(
            MoveScalar(0, 0, 5),
            MoveScalar(4, 1, 0),
            Sop2(8, "SSubU32", 0, Gen5Operand.Scalar(0), Operand(1)),
            Sopc(12, "SBitcmp0B32", Gen5Operand.Scalar(0), Operand(0)),
            Branch(16, "SCbranchScc1", 1),
            Branch(20, "SBranch", -4),
            Sop2(24, "SAddU32", 1, Gen5Operand.Scalar(1), Gen5Operand.Scalar(0)),
            Sopc(28, "SCmpLgU32", Gen5Operand.Scalar(0), Operand(0)),
            Branch(32, "SCbranchScc1", -7),
            MoveVectorFromScalar(36, 2, 1),
            BufferAccess(40, "BufferStoreDword", 4, vectorData: 2),
            EndProgram(44));
        var (plan, resources, layout) = Prepare(program);
        var request = new ShaderCompileRequest(plan, resources, layout) { LocalSizeX = 1, ThreadCountX = 1 };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        using var harness = new ImageTestHarness(vulkan);
        using var runner = new LayoutComputeRunner(harness, request, shader.Spirv);
        var result = runner.CreateBuffer(64);
        var registers = new uint[256];
        registers[6] = 64;
        harness.Run(() => runner.Dispatch(registers,
            new Dictionary<DescriptorBindingKind, GpuBuffer[]> { [DescriptorBindingKind.Buffers] = [result] }, 1));
        Assert.Equal(6u, BinaryPrimitives.ReadUInt32LittleEndian(runner.ReadBack(result, 0, sizeof(uint))));
        harness.AssertNoValidationMessages();
    }
}
