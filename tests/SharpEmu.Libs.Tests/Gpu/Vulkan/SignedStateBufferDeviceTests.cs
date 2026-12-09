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

// A structured buffer of small signed elements (8_SINT or 16_SINT, stride = element size, X-only swizzle) read and written
// through a V# the program loads from memory, as a per-instance state array is: idxen with the lane as the index. Per the
// RDNA2 ISA an element is in range when index < NUM_RECORDS, so an element in the buffer's last dword reads its own bytes
// even when NUM_RECORDS * stride is not a multiple of four; an element past NUM_RECORDS reads zero. SINT sign-extends on
// load and stores the low bits of an in-range value; a store's neighbours keep their bytes.
public sealed class SignedStateBufferDeviceTests(HeadlessVulkanFixture fixture) : IClassFixture<HeadlessVulkanFixture>
{
    private const ulong PageSize = Gen5SpirvTranslator.DeviceAddressPageSize;
    private const ulong GuestBase = 64 * PageSize;
    private const ulong TableEntries = 4096;
    private const int DataOffset = 512;
    private const int OutputOffset = 1024;
    private const int SourceOffset = 1536;
    private const uint Lanes = 8;
    private const uint XOnlySwizzle = 4;

    // 8_SINT, six records: lanes 4 and 5 read the buffer's last, partial dword; lanes 6 and 7 are past the records.
    // 16_SINT, three records: lane 2 reads the last, partial dword.
    [Theory]
    [InlineData(6u, 1u, 6u, new byte[] { 0x7F, 0x81, 0x00, 0x01, 0x80, 0xFF, 0x55, 0x55 },
        new uint[] { 0x7F, 0xFFFFFF81, 0, 1, 0xFFFFFF80, 0xFFFFFFFF, 0, 0 })]
    [InlineData(12u, 2u, 3u, new byte[] { 0xFF, 0xFF, 0x02, 0x80, 0x34, 0x12, 0x55, 0x55 },
        new uint[] { 0xFFFFFFFF, 0xFFFF8002, 0x1234, 0, 0, 0, 0, 0 })]
    public void LoadSignExtendsEveryRecordUpToTheLast(uint format, uint stride, uint records, byte[] data, uint[] expected)
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan, shaderInt64: true)) return;
        var page = NewPage(format, stride, records);
        data.CopyTo(page, DataOffset);
        var stored = Run(vulkan, page,
            BufferAccess(32, "BufferLoadFormatX", 20, dwords: 1, vectorData: 8, indexEnabled: true, vectorAddress: 0),
            BufferAccess(40, "BufferStoreDword", 24, dwords: 1, vectorData: 8, offsetEnabled: true, vectorAddress: 5));
        for (var lane = 0; lane < Lanes; lane++)
        {
            var actual = BinaryPrimitives.ReadUInt32LittleEndian(stored.AsSpan(OutputOffset + lane * 4));
            Assert.True(expected[lane] == actual, $"format={format} lane={lane} expected=0x{expected[lane]:X8} actual=0x{actual:X8}");
        }
    }

    // Each lane stores its own 8_SINT state byte next to its neighbours' (stride 1, all in two dwords); the lanes past the
    // records store nothing.
    [Fact]
    public void StoreWritesEachByteAndKeepsItsNeighbours()
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan, shaderInt64: true)) return;
        var page = NewPage(6, 1, 6);
        uint[] values = [0x7F, 0xFFFFFF81, 0, 1, 0xFFFFFF80, 5, 9, 9];
        for (var lane = 0; lane < values.Length; lane++)
            BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(SourceOffset + lane * 4), values[lane]);
        var stored = Run(vulkan, page,
            GlobalMemory(32, "GlobalLoadDword", 0, 5, 8, 8, offset: SourceOffset),
            BufferAccess(40, "BufferStoreFormatX", 20, dwords: 1, vectorData: 8, indexEnabled: true, vectorAddress: 0));
        Assert.Equal(new byte[] { 0x7F, 0x81, 0x00, 0x01, 0x80, 0x05, 0xCC, 0xCC }, stored.AsSpan(DataOffset, 8).ToArray());
    }

    // BUFFER_ATOMIC_CMPSWAP: DATA[0] is the new value, DATA[1] the compare value; a lane whose compare value differs
    // leaves the dword.
    [Fact]
    public void CompareSwapTakesTheSourceFromTheFirstDataRegister()
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan, shaderInt64: true)) return;
        var page = NewPage(20, 4, Lanes);
        for (var lane = 0; lane < Lanes; lane++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(DataOffset + lane * 4), 100u + (uint)lane);
            BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(SourceOffset + lane * 8), 0xA0u + (uint)lane);
            // Even lanes compare equal.
            BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(SourceOffset + lane * 8 + 4), lane % 2 == 0 ? 100u + (uint)lane : 7u);
        }

        var stored = Run(vulkan, page,
            Vop2(28, "VLshlrevB32", 6, Operand(3), Gen5Operand.Vector(0)),
            GlobalMemory(32, "GlobalLoadDwordx2", 0, 6, 8, 8, offset: SourceOffset, dwords: 2),
            BufferAccess(40, "BufferAtomicCmpswap", 20, dwords: 2, vectorData: 8, indexEnabled: true, vectorAddress: 0));
        for (var lane = 0; lane < Lanes; lane++)
        {
            var expected = lane % 2 == 0 ? 0xA0u + (uint)lane : 100u + (uint)lane;
            Assert.Equal(expected, BinaryPrimitives.ReadUInt32LittleEndian(stored.AsSpan(DataOffset + lane * 4)));
        }
    }

    // A page of 0xCC whose first 16 bytes are the V#: base = the page's data area, the given stride and record count; the
    // next 16 the raw V# of the output area.
    private static byte[] NewPage(uint format, uint stride, uint records)
    {
        var page = Enumerable.Repeat((byte)0xCC, (int)PageSize).ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(0), (uint)GuestBase + DataOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(4), (uint)(GuestBase >> 32) | (stride << 16));
        BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(8), records);
        BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(12), XOnlySwizzle | (format << 12));
        BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(16), (uint)GuestBase + OutputOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(20), (uint)(GuestBase >> 32));
        BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(24), Lanes * 4);
        BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(28), XOnlySwizzle | (20u << 12));
        return page;
    }

    // s[20:27] = the two V#s at the page's start (loaded on the device), v5 = lane * 4, then the access; returns the page.
    private static byte[] Run(HeadlessVulkan vulkan, byte[] page, params Gen5ShaderInstruction[] access)
    {
        var program = Program(
        [
            Vop2(0, "VAddU32", 2, Operand((uint)GuestBase), Gen5Operand.Vector(0)),
            ReadFirstLane(8, 12, 2),
            MoveScalar(12, 13, (uint)(GuestBase >> 32)),
            ScalarLoad(16, 12, 20, count: 8),
            Vop2(24, "VLshlrevB32", 5, Operand(2), Gen5Operand.Vector(0)),
            .. access,
            EndProgram(48),
        ]);
        var (plan, resources, layout) = Prepare(program);
        var request = new ShaderCompileRequest(plan, resources, layout) { LocalSizeX = Lanes, ThreadCountX = Lanes, ScratchDwords = 32 };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        using var harness = new ImageTestHarness(vulkan);
        using var runner = new LayoutComputeRunner(harness, request, shader.Spirv);
        var pageBuffer = runner.CreateBuffer(page, PageSize);
        var fault = runner.CreateBuffer(TableEntries / 8 + 64);
        var table = runner.CreatePageTable(TableEntries, [(GuestBase, pageBuffer, 0ul)]);
        var registers = new uint[256];
        registers[0] = (uint)GuestBase;
        registers[1] = (uint)(GuestBase >> 32);
        harness.Run(() => runner.Dispatch(registers,
            new Dictionary<DescriptorBindingKind, GpuBuffer[]>
            {
                [DescriptorBindingKind.DeviceAddressPageTable] = [table],
                [DescriptorBindingKind.FaultBuffer] = [fault],
            }, 1, flattenedTable: new uint[Math.Max(plan.FlattenedTableReservedCount, 1)]));
        harness.AssertNoValidationMessages();
        return runner.ReadBack(pageBuffer, 0, PageSize);
    }
}
