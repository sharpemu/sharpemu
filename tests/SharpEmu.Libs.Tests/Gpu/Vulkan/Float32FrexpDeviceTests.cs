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

public sealed class Float32FrexpDeviceTests(HeadlessVulkanFixture fixture) : IClassFixture<HeadlessVulkanFixture>
{
    [Theory]
    [InlineData(0x3F800000u, 1u)]            // 1.0 = 0.5 * 2^1
    [InlineData(0x3F000000u, 0u)]            // 0.5
    [InlineData(0x40400000u, 2u)]            // 3.0
    [InlineData(0xC1000000u, 4u)]            // -8.0
    [InlineData(0x00800000u, unchecked((uint)-125))] // smallest normal
    [InlineData(0x00400000u, unchecked((uint)-126))] // denormal 2^-127
    [InlineData(0x00000001u, unchecked((uint)-148))] // smallest denormal
    [InlineData(0x00000000u, 0u)]
    [InlineData(0x80000000u, 0u)]
    [InlineData(0x7F800000u, 0u)]
    [InlineData(0xFF800000u, 0u)]
    [InlineData(0x7FC00000u, 0u)]
    public void ExponentFollowsTheHardware(uint input, uint expected)
        => CheckResult("VFrexpExpI32F32", input, expected);

    [Theory]
    [InlineData(0x3F800000u, 0x3F000000u)]   // 1.0 -> 0.5
    [InlineData(0x40400000u, 0x3F400000u)]   // 3.0 -> 0.75
    [InlineData(0xC1000000u, 0xBF000000u)]   // -8.0 -> -0.5
    [InlineData(0x00000001u, 0x3F000000u)]   // smallest denormal -> 0.5
    [InlineData(0x00600000u, 0x3F400000u)]   // 1.5 * 2^-127 -> 0.75
    [InlineData(0x80000001u, 0xBF000000u)]
    [InlineData(0x00000000u, 0x00000000u)]
    [InlineData(0x80000000u, 0x80000000u)]
    [InlineData(0x7F800000u, 0x7F800000u)]
    [InlineData(0xFF800000u, 0xFF800000u)]
    [InlineData(0x7FC00000u, 0x7FC00000u)]
    public void MantissaFollowsTheHardware(uint input, uint expected)
        => CheckResult("VFrexpMantF32", input, expected);

    private void CheckResult(string opcode, uint input, uint expected)
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan)) return;
        var (plan, resources, layout) = Prepare(Program([
            MoveVector(0, 1, input),
            Vop1(8, opcode, 2, Gen5Operand.Vector(1)),
            BufferAccess(16, "BufferStoreDword", 2, 0, 1, 2),
            EndProgram(24),
        ]));
        var request = new ShaderCompileRequest(plan, resources, layout)
        {
            LocalSizeX = 1, ThreadCountX = 1, WaveSize = 32,
        };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        using var harness = new ImageTestHarness(vulkan);
        using var runner = new LayoutComputeRunner(harness, request, shader.Spirv);
        var output = runner.CreateBuffer(256);
        var registers = new uint[256];
        registers[6] = 256;
        harness.Run(() => runner.Dispatch(registers,
            new Dictionary<DescriptorBindingKind, GpuBuffer[]> { [DescriptorBindingKind.Buffers] = [output] }, 1));
        var bytes = runner.ReadBack(output, 0, 4);
        Assert.Equal(expected, BinaryPrimitives.ReadUInt32LittleEndian(bytes));
        harness.AssertNoValidationMessages();
    }
}
