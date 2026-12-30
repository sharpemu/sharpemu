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
        Assert.Equal([0u, 0x11111111u, 0xDEADBEEFu], Run(program, 256, 3, threads: 32));
    }

    // A multi-dword access that reaches past the allocation is out of range as a whole: the read returns 0 in every dword and
    // the write changes no word, the in-range first dword included (see LoadLds for the evidence).
    [Theory]
    [InlineData("B64", 2)]
    [InlineData("B96", 3)]
    [InlineData("B128", 4)]
    public void WideAccessPastTheAllocationIsOutOfRangeAsAWhole(string width, int dwords)
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan, shaderInt64: true)) return;
        var data = Enumerable.Range(2, dwords).Select(index => Gen5Operand.Vector((uint)index)).ToArray();
        var reads = Enumerable.Range(8, dwords).Select(index => (uint)index).ToArray();
        var program = Program(
            MoveVector(0, 1, 1020), MoveVector(8, 2, 20), MoveVector(16, 3, 30), MoveVector(24, 4, 40), MoveVector(32, 5, 50),
            MoveVector(40, 6, 0), MoveVector(48, 7, 0x77),
            DataShare(56, "DsWriteB32", false, [Gen5Operand.Vector(1), Gen5Operand.Vector(7)], []),    // LDS[1020] = 0x77
            DataShare(64, "DsWriteB32", false, [Gen5Operand.Vector(6), Gen5Operand.Vector(5)], []),    // LDS[0] = 50
            DataShare(72, "DsWrite" + width, false, [Gen5Operand.Vector(1), .. data], []),             // 1020.. : dropped
            DataShare(80, "DsRead" + width, false, [Gen5Operand.Vector(1)], reads),                   // 1020.. : all 0
            DataShare(88, "DsReadB32", false, [Gen5Operand.Vector(1)], [8u + (uint)dwords]),
            DataShare(96, "DsReadB32", false, [Gen5Operand.Vector(6)], [9u + (uint)dwords]),
            BufferAccess(104, "BufferStoreDwordx4", ResultRegister, 0, 4, vectorData: 8),
            BufferAccess(112, "BufferStoreDwordx2", ResultRegister, 16, 2, vectorData: 12),
            EndProgram(120));
        uint[] expected = [.. Enumerable.Repeat(0u, dwords), 0x77, 50];
        Assert.Equal(expected, Run(program, 256, dwords + 2));
    }

    // The two addresses of READ2_B64/WRITE2_B64 are two accesses: one in range is served, the other, which straddles the end,
    // reads 0 and writes nothing.
    [Fact]
    public void PairedB64AccessesAreCheckedPerAddress()
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan, shaderInt64: true)) return;
        var program = Program(
            MoveVector(0, 1, 1012), MoveVector(8, 2, 11), MoveVector(16, 3, 22), MoveVector(24, 4, 33), MoveVector(32, 6, 0),
            DataShare(40, "DsWriteB96", false, [Gen5Operand.Vector(1), Gen5Operand.Vector(2), Gen5Operand.Vector(3), Gen5Operand.Vector(4)], []),
            DataShare(48, "DsRead2B64", false, [Gen5Operand.Vector(1)], [8, 9, 10, 11], 0, 1),          // 1012 in, 1020 straddles
            MoveVector(56, 2, 44), MoveVector(64, 3, 55), MoveVector(72, 4, 66), MoveVector(80, 5, 77),
            DataShare(88, "DsWrite2B64", false,
                [Gen5Operand.Vector(1), Gen5Operand.Vector(2), Gen5Operand.Vector(3), Gen5Operand.Vector(4), Gen5Operand.Vector(5)], [], 0, 1),
            DataShare(96, "DsReadB96", false, [Gen5Operand.Vector(1)], [12, 13, 14]),
            BufferAccess(104, "BufferStoreDwordx4", ResultRegister, 0, 4, vectorData: 8),
            BufferAccess(112, "BufferStoreDwordx3", ResultRegister, 16, 3, vectorData: 12),
            EndProgram(120));
        Assert.Equal([11u, 22u, 0u, 0u, 44u, 55u, 33u], Run(program, 256, 7));
    }

    // An atomic or a sub-dword write past the allocation must not reach the word it wraps onto: at 1024 that is LDS[0], at -4
    // LDS[255]. It changes nothing and a returning atomic returns 0. Both words are read back.
    [Fact]
    public void AtomicsAndSubDwordWritesPastTheAllocationLeaveValidWordsAlone()
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan, shaderInt64: true)) return;
        var program = Program(
            MoveVector(0, 1, 0), MoveVector(8, 2, 1024), MoveVector(16, 3, 0x12345678), MoveVector(24, 4, 3),
            MoveVector(32, 5, 0xFFFFFFFC), MoveVector(40, 6, 1020), MoveVector(48, 7, 0xAAAA5555),
            DataShare(56, "DsWriteB32", false, [Gen5Operand.Vector(1), Gen5Operand.Vector(3)], []),
            DataShare(64, "DsWriteB32", false, [Gen5Operand.Vector(6), Gen5Operand.Vector(7)], []),
            DataShare(72, "DsAddRtnU32", false, [Gen5Operand.Vector(2), Gen5Operand.Vector(4)], [8]),  // 1024: returns 0
            DataShare(80, "DsAddU32", false, [Gen5Operand.Vector(5), Gen5Operand.Vector(4)], []),      // -4: dropped
            DataShare(88, "DsReadB32", false, [Gen5Operand.Vector(1)], [9]),
            DataShare(96, "DsWriteB8", false, [Gen5Operand.Vector(2), Gen5Operand.Vector(4)], []),     // 1024: dropped
            DataShare(104, "DsWriteB16", false, [Gen5Operand.Vector(5), Gen5Operand.Vector(4)], []),   // -4: dropped
            DataShare(112, "DsReadB32", false, [Gen5Operand.Vector(1)], [10]),
            DataShare(120, "DsAddRtnU32", false, [Gen5Operand.Vector(1), Gen5Operand.Vector(4)], [11]),
            DataShare(128, "DsReadB32", false, [Gen5Operand.Vector(6)], [12]),                       // LDS[255]
            BufferAccess(136, "BufferStoreDwordx4", ResultRegister, 0, 4, vectorData: 8),
            BufferAccess(144, "BufferStoreDword", ResultRegister, 16, 1, vectorData: 12),
            EndProgram(152));
        Assert.Equal([0u, 0x12345678u, 0x12345678u, 0x12345678u, 0xAAAA5555u], Run(program, 256, 5));
    }

    // A FLAT access through the shared aperture is a DS access and takes the same bound. A 384-dword allocation has a
    // 512-dword host array. Each value differs: an exchange that seeded the padding (0x33333333), a flat store into it
    // (0x22222222) and a flat store at 2048 that would wrap onto LDS[0]. The flat load and a second exchange read the padding
    // word; LDS[0] is read back.
    [Fact]
    public void SharedApertureFlatAccessPastTheAllocationIsOutOfRange()
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan, shaderInt64: true)) return;
        var program = Program(
            Sop1(0, "SMovB64", 8, Gen5Operand.Source(235)),                  // s[8:9] = the shared aperture base
            MoveVector(4, 1, 0), MoveVector(12, 5, 0x11111111),
            DataShare(20, "DsWriteB32", false, [Gen5Operand.Vector(1), Gen5Operand.Vector(5)], []),
            MoveVector(28, 2, 1536), Vop1(36, "VMovB32", 3, Gen5Operand.Scalar(9)), MoveVector(40, 4, 0x22222222),
            MoveVector(48, 6, 0x33333333), MoveVector(56, 7, 0x44444444),
            MoveVector(64, 12, 2048), Vop1(72, "VMovB32", 13, Gen5Operand.Scalar(9)),
            DataShare(76, "DsWrxchgRtnB32", false, [Gen5Operand.Vector(2), Gen5Operand.Vector(6)], [10]), // dropped, 0
            GlobalMemory(84, "FlatStoreDword", 125, 2, 4, 4, 0),             // aperture + 1536: dropped
            GlobalMemory(92, "FlatStoreDword", 125, 12, 4, 4, 0),            // aperture + 2048: dropped
            GlobalMemory(100, "FlatLoadDword", 125, 2, 8, 8, 0),             // aperture + 1536: 0
            DataShare(108, "DsWrxchgRtnB32", false, [Gen5Operand.Vector(2), Gen5Operand.Vector(7)], [11]), // dropped, 0
            DataShare(116, "DsReadB32", false, [Gen5Operand.Vector(1)], [9]),
            BufferAccess(124, "BufferStoreDwordx4", ResultRegister, 0, 4, vectorData: 8),
            EndProgram(132));
        Assert.Equal([0u, 0x11111111u, 0u, 0u], Run(program, 384, 4));
    }

    // A FLAT dword at byte 1021 of a 1 KiB allocation ends past it (bytes 1021..1024): the store is dropped and the load
    // returns 0, while its dword index (255) alone is in range. LDS[255] keeps its value.
    [Fact]
    public void SharedApertureFlatDwordEndingPastTheAllocationIsOutOfRange()
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan, shaderInt64: true)) return;
        var program = Program(
            Sop1(0, "SMovB64", 8, Gen5Operand.Source(235)),                  // s[8:9] = the shared aperture base
            MoveVector(4, 1, 1020), MoveVector(12, 5, 0x77777777),
            DataShare(20, "DsWriteB32", false, [Gen5Operand.Vector(1), Gen5Operand.Vector(5)], []),
            MoveVector(28, 2, 1021), Vop1(36, "VMovB32", 3, Gen5Operand.Scalar(9)), MoveVector(40, 4, 0x22222222),
            GlobalMemory(48, "FlatStoreDword", 125, 2, 4, 4, 0),             // aperture + 1021: dropped
            GlobalMemory(56, "FlatLoadDword", 125, 2, 8, 8, 0),              // aperture + 1021: 0
            DataShare(64, "DsReadB32", false, [Gen5Operand.Vector(1)], [9]),
            BufferAccess(72, "BufferStoreDwordx2", ResultRegister, 0, 2, vectorData: 8),
            EndProgram(80));
        Assert.Equal([0u, 0x77777777u], Run(program, 256, 2));
    }

    // One invocation (the newer tests) or a wave whose EXEC the program narrows to lane 0 (the fog case).
    private uint[] Run(Gen5ShaderProgram program, uint ldsDwords, int resultDwords, uint threads = 1)
    {
        var (plan, resources, layout) = Prepare(program);
        var request = new ShaderCompileRequest(plan, resources, layout)
        {
            LocalSizeX = threads, ThreadCountX = threads, WaveSize = 32, LocalDataShareDwords = ldsDwords,
        };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        using var harness = new ImageTestHarness(fixture.Vulkan!);
        using var runner = new LayoutComputeRunner(harness, request, shader.Spirv);
        var result = runner.CreateBuffer(ResultBytes);
        var registers = new uint[256];
        registers[ResultRegister + 2] = ResultBytes;
        harness.Run(() => runner.Dispatch(registers,
            new Dictionary<DescriptorBindingKind, GpuBuffer[]> { [DescriptorBindingKind.Buffers] = [result] }, 1));
        var bytes = runner.ReadBack(result, 0, ResultBytes);
        uint[] words = [.. Enumerable.Range(0, resultDwords).Select(index => BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(index * 4)))];
        output.WriteLine(string.Join(", ", words.Select(word => $"0x{word:X8}")));
        return words;
    }
}
