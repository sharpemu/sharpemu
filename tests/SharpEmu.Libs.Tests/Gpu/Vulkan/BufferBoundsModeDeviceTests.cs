// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.InteropServices;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Vulkan;
using Xunit;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.Libs.Tests.Gpu.Vulkan;

// A V# can bound the index of an access alone and leave its offset unchecked.
public sealed class BufferBoundsModeDeviceTests(HeadlessVulkanFixture fixture) : IClassFixture<HeadlessVulkanFixture>
{
    private const uint IndexOnly = 1u << 28, Lanes = 4, Untouched = 0xEEEE_EEEE;

    // The extent is how far the farthest access of the program reaches into its record.
    [Theory]
    [InlineData(IndexOnly, 64, 2, uint.MaxValue, 384)]
    [InlineData(IndexOnly, 64, 2, 65u, 384)]
    [InlineData(IndexOnly, 64, 2, 64u, 128)]
    [InlineData(IndexOnly, 64, 2, null, 384)]
    [InlineData(IndexOnly, 64, 0, 65u, 0)]
    [InlineData(IndexOnly, 0, 100, 65u, 100)]
    [InlineData(0, 64, 2, 65u, 128)]
    public void OnlySuchADescriptorReachesBehindItsRecords(uint word3, uint stride, uint records, uint? extent, ulong bytes) =>
        Assert.Equal(bytes, new BufferDescriptorWords(0x1000, stride << 16, records, word3).Reach(
            extent is { } reached ? new BufferResource { RecordExtent = reached } : null));

    // Runs the program in four lanes on a buffer of two records, whose V# is in s[4:7], and on one for what it loads, in s[8:11]. Returns what they hold then.
    private static (uint[] Memory, uint[] Loaded) Run(HeadlessVulkan vulkan, bool tableBlock, Gen5ShaderProgram program, uint stride, uint format, params uint[] words)
    {
        uint[] records = [0x1_0000, stride << 16, 2, IndexOnly | format], loaded = [0x2_0000, 4 << 16, Lanes, 0x16204];
        uint[] registers = [0, 0, 0, 0, .. records, .. loaded];
        var plan = Extract(program, userDataCount: 12);
        var snapshot = new ResourceSnapshot();
        var specialization = new ResourceSpecialization();
        Assert.True(ResourceMaterializer.Materialize(plan, Inputs(registers), ref snapshot, ref specialization));
        var resources = ResourceMaterializer.ApplyTo(plan, specialization);
        Assert.True(resources.Info.Buffers[0].RecordSlot >= 0);
        var layout = BindingLayout.Allocate(resources.Info,
            BindingLayout.CollectUserDataRegisters(program, plan.UserDataBase, plan.UserDataCount, plan.Graph.ExcludedUserDataRegisters),
            usesGlobalDataShare: false, ShaderCompileRequest.RequiresFlattenedTable(plan, resources), usesShaderBase: false, tableBlock: tableBlock);
        var request = new ShaderCompileRequest(plan, resources, layout) { LocalSizeX = Lanes, ThreadCountX = Lanes, WaveSize = 32 };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        using var harness = new ImageTestHarness(vulkan);
        using var runner = new LayoutComputeRunner(harness, request, shader.Spirv);
        uint[] memory = [.. words, .. Enumerable.Repeat(Untouched, 128 - words.Length)];
        var target = runner.CreateBuffer(MemoryMarshal.AsBytes(memory.AsSpan()));
        var results = runner.CreateBuffer(Lanes * sizeof(uint));
        harness.Run(() => runner.Dispatch(registers,
            new Dictionary<DescriptorBindingKind, GpuBuffer[]> { [DescriptorBindingKind.Buffers] = [target, results] }, 1,
            bufferRanges: [BufferDescriptorWords.From(records).Reach(resources.Info.Buffers[0])!.Value, Lanes * sizeof(uint)],
            bufferStrides: [stride, sizeof(uint)], bufferDescriptors: [records, loaded]));
        uint[] Held(GpuBuffer buffer, int count) => MemoryMarshal.Cast<byte, uint>(runner.ReadBack(buffer, 0, (ulong)count * sizeof(uint))).ToArray();
        var held = (Held(target, memory.Length), Held(results, (int)Lanes));
        harness.AssertNoValidationMessages();
        return held;
    }

    // Four lanes store to and load from a record of their own at an offset behind its 64 bytes. There are two records.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnOffsetPassesTheLastRecordAndAnIndexDoesNot(bool tableBlock)
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan)) return;
        const uint stride = 64, offset = 72;
        var (memory, loaded) = Run(vulkan, tableBlock, Program(
            MoveVector(0, 1, offset),
            Vop2(8, "VAddU32", 4, Operand(20), Gen5Operand.Vector(0)),
            BufferAccess(16, "BufferStoreDword", 4, indexEnabled: true, offsetEnabled: true),
            BufferAccess(24, "BufferLoadDword", 4, vectorData: 5, indexEnabled: true, offsetEnabled: true),
            BufferAccess(32, "BufferStoreDword", 8, vectorData: 5, indexEnabled: true),
            EndProgram(40)), stride, 0x16204);

        var expected = Enumerable.Repeat(Untouched, memory.Length).ToArray();
        (expected[offset / 4], expected[(stride + offset) / 4]) = (20, 21);
        Assert.Equal(expected, memory);
        Assert.Equal([20u, 21u, 0u, 0u], loaded);
    }

    // The load takes the second component alone (DST_SEL_X = Y). Lanes 2 and 3 are behind the two records.
    [Theory]
    [InlineData(false, 4u)]
    [InlineData(false, 5u)]
    [InlineData(true, 4u)]
    [InlineData(true, 5u)]
    public void AFormattedLoadBehindTheRecordsReadsZeroWhateverItSelects(bool tableBlock, uint selector)
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan)) return;
        const uint format = 62;
        var (_, loaded) = Run(vulkan, tableBlock, Program(
            MoveVector(0, 1, 0),
            BufferAccess(8, "BufferLoadFormatX", 4, vectorData: 5, indexEnabled: true, offsetEnabled: true),
            BufferAccess(16, "BufferStoreDword", 8, vectorData: 5, indexEnabled: true),
            EndProgram(24)), stride: 8, format << 12 | selector, 10, 11, 20, 21);

        Assert.Equal(selector == 4 ? [10u, 20u, 0u, 0u] : [11u, 21u, 0u, 0u], loaded);
    }
}
