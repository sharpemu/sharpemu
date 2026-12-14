// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Tests;
using SharpEmu.ShaderCompiler.Vulkan;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.Vulkan;

public sealed class ComputeLdsSpillDeviceTests(HeadlessVulkanFixture fixture) : IClassFixture<HeadlessVulkanFixture>
{
    // A workgroup of 63.5 KB LDS compiled for a 48 KB device keeps the words above 48 KB across its barrier: lane L reads
    // what lane L + 1 wrote at 0xF000 + 4 * (L + 1), not what it wrote at 0x3000, where the word wrapped before.
    [Theory]
    [InlineData(32u)]
    [InlineData(64u)]
    public void ComputeLdsAboveTheDeviceLimitKeepsItsValuesAcrossBarriers(uint waveSize)
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan, shaderInt64: true)) return;
        var request = Gen5ComputeLdsSpillTests.HighLdsExchangeRequest(waveSize, Gen5ComputeLdsSpillTests.DeviceBytes,
            LocalDataShareSpill.Required(Gen5ComputeLdsSpillTests.DeclaredDwords, Gen5ComputeLdsSpillTests.DeviceBytes));
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        using var harness = new ImageTestHarness(vulkan);
        using var runner = new LayoutComputeRunner(harness, request, shader.Spirv);
        const int workgroupCount = 2, lanesPerWorkgroup = 64;
        const int bytesPerWorkgroup = lanesPerWorkgroup * sizeof(uint);
        const int resultBytes = workgroupCount * bytesPerWorkgroup;
        var result = runner.CreateBuffer(resultBytes);
        var slots = runner.CreateBuffer(LocalDataShareSpill.BufferBytes);
        var registers = new uint[256];
        registers[6] = resultBytes;
        harness.Run(() => runner.Dispatch(registers, new Dictionary<DescriptorBindingKind, GpuBuffer[]>
        {
            [DescriptorBindingKind.Buffers] = [result],
            [DescriptorBindingKind.LocalDataShareSpill] = [slots],
        }, workgroupCount));
        var actual = runner.ReadBack(result, 0, resultBytes);
        for (var workgroup = 0; workgroup < workgroupCount; workgroup++)
        {
            var workgroupOffset = workgroup * bytesPerWorkgroup;
            for (var lane = 0; lane < lanesPerWorkgroup; lane++)
            {
                var neighbor = (lane + 1) % lanesPerWorkgroup;
                Assert.Equal(Gen5ComputeLdsSpillTests.HighValue + (uint)(workgroupOffset + neighbor),
                    BinaryPrimitives.ReadUInt32LittleEndian(actual.AsSpan(workgroupOffset + lane * sizeof(uint))));
            }
        }

        // Both workgroups freed their slots.
        var flags = runner.ReadBack(slots, LocalDataShareSpill.FlagDword * sizeof(uint), LocalDataShareSpill.SlotCount * sizeof(uint));
        Assert.All(flags, value => Assert.Equal((byte)0, value));
        harness.AssertNoValidationMessages();
    }
}
