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

// S_CBRANCH_VCCZ and S_CBRANCH_VCCNZ test VCC over the whole wave. A ballot compared with zero (SubgroupVotesAsBallots)
// must take the branch exactly as the vote does: over the lanes that run, whether VCC is in the first lane, the last
// running lane or none, in full and partial waves.
public sealed class SubgroupVoteDeviceTests(HeadlessVulkanFixture fixture) : IClassFixture<HeadlessVulkanFixture>
{
    public static TheoryData<uint, uint, uint, bool, bool> Cases()
    {
        var cases = new TheoryData<uint, uint, uint, bool, bool>();
        foreach (var (wave, lanes) in new[] { (32u, 32u), (32u, 20u), (64u, 64u), (64u, 40u) })
        {
            foreach (var target in new[] { 0u, lanes - 1, 99u })
            {
                foreach (var nonZero in new[] { false, true })
                {
                    cases.Add(wave, lanes, target, nonZero, false);
                    cases.Add(wave, lanes, target, nonZero, true);
                }
            }
        }

        return cases;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void ScalarBranchOnVccSeesTheRunningLanes(uint wave, uint lanes, uint target, bool nonZero, bool ballots)
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan, shaderInt64: true)) return;
        // VCC is set in the one lane whose index is the target; both paths leave 2 when some running lane has it, else 1.
        var (plan, resources, layout) = Prepare(Program(
            Vopc(0, "VCmpEqU32", Operand(target), 0),
            Branch(4, nonZero ? "SCbranchVccnz" : "SCbranchVccz", 2),
            MoveVector(8, 1, nonZero ? 1u : 2u),
            Branch(12, "SBranch", 1),
            MoveVector(16, 1, nonZero ? 2u : 1u),
            Vop2(20, "VLshlrevB32", 2, Operand(2), Gen5Operand.Vector(0)),
            BufferAccess(24, "BufferStoreDword", 4, vectorData: 1, offsetEnabled: true, vectorAddress: 2),
            EndProgram(32)));
        var request = new ShaderCompileRequest(plan, resources, layout)
        {
            LocalSizeX = lanes, ThreadCountX = lanes, WaveSize = wave, SubgroupVotesAsBallots = ballots,
            HostComputeSubgroup32 = wave == 64, HostWave64Supported = false,
        };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        using var harness = new ImageTestHarness(vulkan);
        using var runner = new LayoutComputeRunner(harness, request, shader.Spirv);
        const uint size = 64 * sizeof(uint);
        var result = runner.CreateBuffer(new byte[size]);
        var registers = new uint[256];
        registers[6] = size;
        harness.Run(() => runner.Dispatch(registers,
            new Dictionary<DescriptorBindingKind, GpuBuffer[]> { [DescriptorBindingKind.Buffers] = [result] }, 1));
        var actual = runner.ReadBack(result, 0, size);
        var expected = target < lanes ? 2u : 1u;
        for (var lane = 0; lane < 64; lane++)
        {
            Assert.Equal(lane < lanes ? expected : 0u, BinaryPrimitives.ReadUInt32LittleEndian(actual.AsSpan(lane * sizeof(uint))));
        }

        harness.AssertNoValidationMessages();
    }
}
