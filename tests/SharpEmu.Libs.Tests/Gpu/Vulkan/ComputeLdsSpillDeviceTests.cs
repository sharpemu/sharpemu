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

// Runs only with the Vulkan validation layer (SHARPEMU_TEST_VK_VALIDATION=1): without it the test is skipped, not passed, and
// with it a missing device fails.
public sealed class ValidatedVulkanTheoryAttribute : TheoryAttribute
{
    public ValidatedVulkanTheoryAttribute()
    {
        if (Environment.GetEnvironmentVariable("SHARPEMU_TEST_VK_VALIDATION") != "1")
        {
            Skip = "Needs a Vulkan device with the validation layer (SHARPEMU_TEST_VK_VALIDATION=1).";
        }
    }
}

public sealed class ComputeLdsSpillDeviceTests(HeadlessVulkanFixture fixture) : IClassFixture<HeadlessVulkanFixture>
{
    // 3 x 2 x 5 groups over a buffer of 4 slots: the dispatch runs in the chunks the recorder records
    // (LocalDataShareSpill.Chunks), each group at the slot of its linear ID modulo 4 within its chunk.
    private const uint GroupsX = 3, GroupsY = 2, GroupsZ = 5, Slots = 4;
    private const int Groups = (int)(GroupsX * GroupsY * GroupsZ), LanesPerGroup = 64, BytesPerGroup = LanesPerGroup * sizeof(uint);

    // A workgroup of 63.5 KB LDS compiled for a 48 KB device keeps the words above 48 KB: lane L reads what its neighbor
    // wrote at 0xF000 + 4 * neighbor, not what it wrote at 0x3000, where the word wrapped before. The neighbor is lane L + 1
    // across s_barrier, or lane L ^ 1 of the same wave after only s_waitcnt lgkmcnt(0) (waveLocal). Every group of a grid
    // with more groups than slots runs, and each finds its own values.
    [ValidatedVulkanTheory]
    [InlineData(32u, false)]
    [InlineData(64u, false)]
    [InlineData(32u, true)]
    [InlineData(64u, true)]
    public void ComputeLdsAboveTheDeviceLimitKeepsItsValuesInEveryGroup(uint waveSize, bool waveLocal)
    {
        var vulkan = fixture.Vulkan;
        Assert.True(vulkan is { ValidationEnabled: true }, "SHARPEMU_TEST_VK_VALIDATION=1 needs a device with the validation layer.");
        Assert.True(GatePrerequisites.Ready(vulkan, shaderInt64: true), "The device lacks shaderInt64.");
        var request = Request(vulkan, waveSize, waveLocal);
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        using var harness = new ImageTestHarness(vulkan);
        using (var runner = new LayoutComputeRunner(harness, request, shader.Spirv))
        {
            RunGrid(harness, runner, waveLocal);
        }

        harness.AssertNoValidationMessages();
    }

    // The presenter's compiler of the async builder and the shader prewarm (CompileComputePipeline) gives a program whose
    // LDS is in device memory the dispatch base flag, also when the pipeline-binary capture's flags structure replaces the
    // create info's flags and when the pipeline comes from its binaries: its chunks at a nonzero base pass validation
    // (review3 #1: VUID-vkCmdDispatchBase-baseGroupX-00427 on the second chunk).
    [ValidatedVulkanTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public unsafe void APipelineFromThePresentersCompilerRunsTheChunks(bool prewarm, bool pipelineBinaries)
    {
        using var owned = pipelineBinaries ? HeadlessVulkan.TryCreate(pipelineBinaries: true) : null;
        var vulkan = pipelineBinaries ? owned : fixture.Vulkan;
        Assert.True(vulkan is { ValidationEnabled: true }, "SHARPEMU_TEST_VK_VALIDATION=1 needs a device with the validation layer (and VK_KHR_pipeline_binary).");
        Assert.True(GatePrerequisites.Ready(vulkan, shaderInt64: true), "The device lacks shaderInt64.");
        var request = Request(vulkan, 32, waveLocal: false);
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        using var harness = new ImageTestHarness(vulkan);
        using var presenter = new VideoOut.PresenterUnderTest(vulkan);
        var directory = Directory.CreateTempSubdirectory("SharpEmuLdsSpill");
        try
        {
            if (pipelineBinaries)
            {
                vulkan.Vk.GetPhysicalDeviceProperties(vulkan.Physical, out var properties);
                presenter.SetField("_physicalDeviceVendorId", properties.VendorID);
                presenter.InvokeMethod("InitializePipelineBinaries", directory.FullName);
                presenter.SetField("_pipelineBinarySlowMilliseconds", 0.0);
                presenter.SetField("_sharedPipelineBinaryBytes", 1);
            }

            // With binaries: the first pipeline is built and captured, the second created from the stored binaries.
            for (var pass = 0; pass < (pipelineBinaries ? 2 : 1); pass++)
            {
                using var runner = new LayoutComputeRunner(harness, request, shader.Spirv, (module, layout, subgroup) =>
                    (Silk.NET.Vulkan.Pipeline)presenter.InvokeMethod("CompileComputePipeline", vulkan.Vk, vulkan.Device,
                        default(Silk.NET.Vulkan.PipelineCache), module, layout, request.Bindings, subgroup, prewarm)!);
                RunGrid(harness, runner, waveLocal: false);
            }

            if (pipelineBinaries)
            {
                Assert.True(presenter.GetField<int>("_pipelineBinaryLoads") >= 1, "the second pipeline came from its binaries");
            }

            harness.AssertNoValidationMessages();
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    // As the presenter requests a wave64 on this host: on 32-lane subgroups where the device can pin them. A wave-local LDS
    // wait in the slot buffer emits nothing, as in shared memory.
    private static ShaderCompileRequest Request(HeadlessVulkan vulkan, uint waveSize, bool waveLocal) =>
        Gen5ComputeLdsSpillTests.HighLdsExchangeRequest(waveSize, Gen5ComputeLdsSpillTests.DeviceBytes,
            LocalDataShareSpill.Required(Gen5ComputeLdsSpillTests.DeclaredDwords, Gen5ComputeLdsSpillTests.DeviceBytes),
            waveLocal, groupsXyz: true, hostComputeSubgroup32: waveSize == 64 && vulkan.CanRequireComputeSubgroup32);

    private static void RunGrid(ImageTestHarness harness, LayoutComputeRunner runner, bool waveLocal)
    {
        const int resultBytes = Groups * BytesPerGroup;
        var result = runner.CreateBuffer(resultBytes);
        var slots = runner.CreateBuffer(Slots * LocalDataShareSpill.SlotBytes);
        var chunks = LocalDataShareSpill.Chunks(GroupsX, GroupsY, GroupsZ, Slots).ToArray();
        Assert.True(chunks.Length > 1);
        var registers = new uint[256];
        registers[6] = resultBytes;
        harness.Run(() => runner.Dispatch(registers, new Dictionary<DescriptorBindingKind, GpuBuffer[]>
        {
            [DescriptorBindingKind.Buffers] = [result],
            [DescriptorBindingKind.LocalDataShareSpill] = [slots],
        }, GroupsX, GroupsY, GroupsZ, chunks: chunks));
        var actual = runner.ReadBack(result, 0, resultBytes);
        for (var group = 0; group < Groups; group++)
        {
            var groupOffset = group * BytesPerGroup;
            for (var lane = 0; lane < LanesPerGroup; lane++)
            {
                var neighbor = waveLocal ? lane ^ 1 : (lane + 1) % LanesPerGroup;
                Assert.Equal(Gen5ComputeLdsSpillTests.HighValue + (uint)(groupOffset + neighbor),
                    BinaryPrimitives.ReadUInt32LittleEndian(actual.AsSpan(groupOffset + lane * sizeof(uint))));
            }
        }
    }
}
