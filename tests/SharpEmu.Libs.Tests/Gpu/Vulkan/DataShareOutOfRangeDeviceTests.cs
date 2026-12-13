// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Vulkan;
using Xunit;
using Xunit.Abstractions;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.Libs.Tests.Gpu.Vulkan;

// A DS access outside the workgroup's LDS allocation: the hardware returns 0 for a read and drops a write. Yotei's fog
// filter (cs D06A706D2994D2B1, LDS_SIZE 256 dwords) reads 4 entries below address 0 at the edge of a row and relies on
// the 0; wrapped onto the top of the array, the read returned uninitialised shared memory and NaN reached the fog volume.
public sealed class DataShareOutOfRangeDeviceTests(HeadlessVulkanFixture fixture, ITestOutputHelper output) : IClassFixture<HeadlessVulkanFixture>
{
    private const uint ResultRegister = 4;
    private const uint ResultBytes = 256;

    [Fact]
    public void ReadsOutsideTheAllocationReturnZero_WritesThereAreDropped()
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan, shaderInt64: true)) return;

        var program = Program(
            MoveScalar(0, 126, 1), MoveScalar(4, 127, 0),          // EXEC = lane 0
            MoveVector(8, 1, 1020),                                // the last dword of a 256-dword allocation ...
            MoveVector(16, 3, 0xDEADBEEF),
            DataShare(24, "DsWriteB32", false, [Gen5Operand.Vector(1), Gen5Operand.Vector(3)], []),
            MoveVector(32, 6, 0),                                  // ... and the first
            MoveVector(40, 5, 0x11111111),
            DataShare(48, "DsWriteB32", false, [Gen5Operand.Vector(6), Gen5Operand.Vector(5)], []),
            MoveVector(56, 7, 1024),                               // one dword past the allocation: dropped
            MoveVector(64, 8, 0x22222222),
            DataShare(72, "DsWriteB32", false, [Gen5Operand.Vector(7), Gen5Operand.Vector(8)], []),
            MoveVector(80, 9, 0xFFFFFFC0),                         // base -64, as the game's v8 - 64
            DataShare(88, "DsRead2B32", false, [Gen5Operand.Vector(9)], [10, 11], 15, 16), // address -4 and 0
            DataShare(96, "DsReadB32", false, [Gen5Operand.Vector(1)], [12]),              // address 1020
            BufferAccess(104, "BufferStoreDwordx3", ResultRegister, 0, 3, vectorData: 10, offsetEnabled: true, vectorAddress: 6),
            EndProgram(112));
        var (plan, resources, layout) = Prepare(program);
        var request = new ShaderCompileRequest(plan, resources, layout)
        {
            LocalSizeX = 32, ThreadCountX = 32, WaveSize = 32, LocalDataShareDwords = 256,
        };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        using var harness = new ImageTestHarness(vulkan);
        using var runner = new LayoutComputeRunner(harness, request, shader.Spirv);
        var result = runner.CreateBuffer(ResultBytes);
        var registers = new uint[256];
        registers[ResultRegister + 2] = ResultBytes;
        harness.Run(() => runner.Dispatch(registers,
            new Dictionary<DescriptorBindingKind, GpuBuffer[]> { [DescriptorBindingKind.Buffers] = [result] }, 1));
        var bytes = runner.ReadBack(result, 0, ResultBytes);
        uint[] words = [.. Enumerable.Range(0, 3).Select(index => BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(index * 4)))];
        output.WriteLine($"LDS[-4] = 0x{words[0]:X8}, LDS[0] = 0x{words[1]:X8}, LDS[1020] = 0x{words[2]:X8}");
        Assert.Equal([0u, 0x11111111u, 0xDEADBEEFu], words);
    }
}
