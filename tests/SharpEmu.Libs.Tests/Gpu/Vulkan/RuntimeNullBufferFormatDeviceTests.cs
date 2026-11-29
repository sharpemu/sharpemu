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

// A load-only formatted buffer whose V# has format 0 (a null slot) takes the run-time format specialization: its word 3
// in shader data must decode exactly as the format-0 specialization did, selects of one and zero included.
public sealed class RuntimeNullBufferFormatDeviceTests(HeadlessVulkanFixture fixture) : IClassFixture<HeadlessVulkanFixture>
{
    [Theory]
    [InlineData(1u | (4u << 3) | (0u << 6) | (7u << 9))]
    [InlineData(4u | (5u << 3) | (6u << 6) | (7u << 9))]
    [InlineData(7u | (1u << 3) | (5u << 6) | (1u << 9))]
    public void AFormatZeroVSharpDecodesAtRunTimeAsItsSpecializationDoes(uint select)
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan)) return;
        var program = Program(MoveScalar(0, 126, 1), MoveScalar(4, 127, 0), MoveVector(8, 0, 0),
            BufferAccess(16, "BufferLoadFormatXyzw", 8, dwords: 4, vectorData: 4, offsetEnabled: true),
            BufferAccess(24, "BufferStoreDwordx4", 12, dwords: 4, vectorData: 4), EndProgram(32));
        var registers = new uint[64];
        registers[10] = 64;
        registers[11] = select;
        registers[14] = 16;
        var plan = ShaderResourcePlan.Extract(program, ShaderStage.Compute, Hash, 0, 64, scalarDataOnDevice: false);
        var snapshot = new ResourceSnapshot();
        var specialization = new ResourceSpecialization();
        Assert.True(ResourceMaterializer.Materialize(plan, Inputs(registers), ref snapshot, ref specialization));
        Assert.Equal(DescriptorConstants.RuntimeBufferFormat, specialization.Buffers[0].DescriptorFormat);
        var formatZero = specialization.Clone();
        formatZero.Buffers[0] = new BufferSpecialization(DescriptorConstants.InvalidFormat, select);

        var runtime = Run(vulkan, program, plan, specialization, registers);
        var specialized = Run(vulkan, program, plan, formatZero, registers);

        Assert.Equal(specialized, runtime);
        // A select of 1 reads one in every number format, so a dispatch that never ran cannot pass.
        Assert.Contains(runtime, value => value != 0);
    }

    private static uint[] Run(HeadlessVulkan vulkan, Gen5ShaderProgram program, ShaderResourcePlan plan,
        ResourceSpecialization specialization, uint[] userData)
    {
        var resources = ResourceMaterializer.ApplyTo(plan, specialization);
        var layout = BindingLayout.Allocate(resources.Info,
            BindingLayout.CollectUserDataRegisters(program, 0, 64, plan.Graph.ExcludedUserDataRegisters),
            BindingLayout.UsesGlobalDataShare(program), ShaderCompileRequest.RequiresFlattenedTable(plan, resources),
            BindingLayout.ReadsShaderBase(program));
        var request = new ShaderCompileRequest(plan, resources, layout) { WaveSize = 64, LocalSizeX = 64 };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        using var harness = new ImageTestHarness(vulkan);
        using var runner = new LayoutComputeRunner(harness, request, shader.Spirv);
        var input = runner.CreateBuffer(Enumerable.Range(0, 64).Select(index => (byte)(index * 7 + 3)).ToArray());
        var output = runner.CreateBuffer(16);
        var registers = new uint[256];
        userData.CopyTo(registers, 0);
        harness.Run(() => runner.Dispatch(registers,
            new Dictionary<DescriptorBindingKind, GpuBuffer[]> { [DescriptorBindingKind.Buffers] = [input, output] }, 1,
            bufferWord3s: layout.BufferFormatCount != 0 ? [userData[11], userData[15]] : null));
        harness.AssertNoValidationMessages();
        var bytes = runner.ReadBack(output, 0, 16);
        return Enumerable.Range(0, 4).Select(index => BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(index * 4))).ToArray();
    }
}
