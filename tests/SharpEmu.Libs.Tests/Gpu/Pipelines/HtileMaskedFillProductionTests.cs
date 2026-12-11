// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.GpuCommands.Registers;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Tests.Gpu.Rendering;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.Pipelines;

// Ghost of Yotei's shadow map HTile fill (cs 0xB25B01FF1361E795) with its captured inputs (laptop-harness/spirv-uload1,
// 0000000801EAC500-B25B01FF1361E795.compute.input.ir.txt: 64 threads, s12 the group, user data below) taken through the
// production program cache (decode, HtileMaskedFillDetector, layout) and the executor and recorder, not a hand-made
// program record (review5 #2).
[Collection(SchedulingStateCollection.Name)]
public sealed class HtileMaskedFillProductionTests
{
    private const ulong CodeAddress = PipelineTestGuest.MemoryBase + 0x1000;
    private const ulong HeaderAddress = PipelineTestGuest.MemoryBase + 0x8000;
    private const ulong HtileAddress = 0x50_A0EB_0000;
    private const ulong HtileBytes = 0x1000 * 16;

    // s[0:3] the HTile buffer (0x1000 records of 16 bytes, 32_32_32_32_UINT), s[4:7] set 0, s[8:11] keep 0x3F0.
    private static readonly uint[] CapturedUserData =
        [0xA0EB0000, 0x00100050, 0x00001000, 0x0004BFAC, 0, 0, 0, 0, 0x3F0, 0x3F0, 0x3F0, 0x3F0];

    [Fact]
    public void TheCapturedShadowMapFillRecordsTheClearAndStillRuns()
    {
        var calls = Run(CapturedUserData, groups: 64);

        Assert.Contains($"clear_rewritten_htile {HtileAddress:X} {HtileBytes:X}", calls);
        Assert.Contains("dispatch 64 1 1", calls);
    }

    // The same inputs over 63 groups store 4032 of the 4096 records: no clear.
    [Fact]
    public void TheCapturedFillOverFewerGroupsRecordsNoClear()
    {
        var calls = Run(CapturedUserData, groups: 63);

        Assert.DoesNotContain(calls, call => call.StartsWith("clear_rewritten_htile", StringComparison.Ordinal));
        Assert.Contains("dispatch 63 1 1", calls);
    }

    private static List<string> Run(uint[] userData, uint groups)
    {
        using var fatal = new FatalScope();
        var guest = new PipelineTestGuest();
        guest.RegisterProgram(CodeAddress, HeaderAddress, HtileMaskedFillDetectorTests.YoteiHtileFill);
        var host = new RecordingRenderHost();
        host.MetadataAddresses.Add(HtileAddress);
        host.ClearableMetadata.Add(HtileAddress);
        var executor = new RenderExecutor(host, new ShaderPipelineCache(guest.Context, guest.Host, guest.Compiler, guest.Registry));
        var banks = RenderExecutorFixtures.Banks();
        var compute = new ComputeStageRegisters
        {
            Address = CodeAddress, ThreadsX = 64, ThreadsY = 1, ThreadsZ = 1, UserScalarCount = 12, ThreadGroupIdXEnable = true,
            ThreadIdComponentCount = 0,
        };
        for (var index = 0u; index < userData.Length; index++)
        {
            compute.UserScalars.Set(index, userData[index], default);
        }

        banks.Shader.Compute = compute;
        executor.Dispatch(1, banks, groups, 1, 1, 0x41);
        return host.Calls;
    }
}
