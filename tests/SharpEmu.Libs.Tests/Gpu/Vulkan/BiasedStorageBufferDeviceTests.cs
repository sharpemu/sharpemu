// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using System.Runtime.InteropServices;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.Libs.VideoOut;
using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Tests;
using SharpEmu.ShaderCompiler.Vulkan;
using Xunit;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.Libs.Tests.Gpu.Vulkan;

// A storage buffer whose guest base is two bytes past a dword: the view starts at the dword before it, and the shader
// adds the two bytes to its byte addresses (the buffer's byte bias).
public sealed class BiasedStorageBufferDeviceTests(HeadlessVulkanFixture fixture) : IClassFixture<HeadlessVulkanFixture>
{
    // The view ends on a whole dword: the last partial one when the buffer holds it, else the one before it, which the
    // shader's ArrayLength leaves out as well. Under four bytes there is no whole dword, and the view keeps its bytes.
    [Theory]
    [InlineData(6ul, 64ul, 8ul)]
    [InlineData(8ul, 64ul, 8ul)]
    [InlineData(6ul, 7ul, 4ul)]
    [InlineData(5ul, 64ul, 8ul)]
    [InlineData(2ul, 3ul, 2ul)]
    public void TheViewEndsOnADwordInsideTheBuffer(ulong bytes, ulong available, ulong expected) =>
        Assert.Equal(expected, VulkanVideoPresenter.StorageBufferViewRange(bytes, available, uint.MaxValue));

    // Two 16-bit elements at guest offsets 0 and 2: both are in range, the second in the view's last partial dword.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SixteenBitLoadsReadTheLastElementOfABiasedBinding(bool tableBlock)
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan)) return;
        var program = Program(
            MoveVector(0, 0, 0),
            BufferAccess(8, "BufferLoadUshort", 4, offset: 0, vectorData: 4),
            BufferAccess(16, "BufferLoadUshort", 4, offset: 2, vectorData: 5),
            BufferAccess(24, "BufferStoreDword", 8, offset: 0, vectorData: 4),
            BufferAccess(32, "BufferStoreDword", 8, offset: 4, vectorData: 5),
            EndProgram(40));
        var input = new byte[16];
        input.AsSpan().Fill(0xEE);
        BinaryPrimitives.WriteUInt16LittleEndian(input.AsSpan(2), 0x1234);
        BinaryPrimitives.WriteUInt16LittleEndian(input.AsSpan(4), 0x5678);
        var range = VulkanVideoPresenter.StorageBufferViewRange(4 + 2, (ulong)input.Length, uint.MaxValue);

        var words = Run(program, input, range, recordBytes: 4, tableBlock);

        Assert.Equal(0x1234u, BinaryPrimitives.ReadUInt32LittleEndian(words));
        Assert.Equal(0x5678u, BinaryPrimitives.ReadUInt32LittleEndian(words.AsSpan(4)));
    }

    // A scalar load ignores the two low bits of the base and of the offset (RDNA2 ISA 7), so with the base two bytes past
    // a dword, offsets 0 and 2 both read the dword that starts at the view, and offset 4 the next one.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ScalarLoadsIgnoreTheLowBitsOfTheBaseAndTheOffset(bool tableBlock)
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan)) return;
        var program = Program(
            MoveVector(0, 0, 0),
            ScalarBufferLoad(8, 4, 20, immediateOffset: 0),
            ScalarBufferLoad(16, 4, 21, immediateOffset: 2),
            ScalarBufferLoad(24, 4, 22, immediateOffset: 4),
            MoveVectorFromScalar(32, 4, 20),
            MoveVectorFromScalar(40, 5, 21),
            MoveVectorFromScalar(48, 6, 22),
            BufferAccess(56, "BufferStoreDword", 8, offset: 0, vectorData: 4),
            BufferAccess(64, "BufferStoreDword", 8, offset: 4, vectorData: 5),
            BufferAccess(72, "BufferStoreDword", 8, offset: 8, vectorData: 6),
            EndProgram(80));
        var input = new byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(input, 0x11111111);
        BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(4), 0x22222222);
        BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(8), 0x33333333);

        var words = Run(program, input, range: 16, recordBytes: 12, tableBlock);

        Assert.Equal(0x11111111u, BinaryPrimitives.ReadUInt32LittleEndian(words));
        Assert.Equal(0x11111111u, BinaryPrimitives.ReadUInt32LittleEndian(words.AsSpan(4)));
        Assert.Equal(0x22222222u, BinaryPrimitives.ReadUInt32LittleEndian(words.AsSpan(8)));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void SubwordStoresShareTheAtomicLoopAndPreserveAdjacentLanes(bool tableBlock, bool explicitLengths)
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan)) return;
        var program = Program(
            BufferAccess(0, "BufferStoreByte", 8, vectorData: 0, offsetEnabled: true),
            Vop2(8, "VLshlrevB32", 1, Operand(2), Gen5Operand.Vector(0)),
            MoveVector(12, 4, 0xBBAA),
            BufferAccess(20, "BufferStoreShort", 8, offset: 67, vectorData: 4, offsetEnabled: true, vectorAddress: 1),
            EndProgram(28));
        var (plan, resources, layout) = Prepare(program, tableBlock: tableBlock, usesBufferLengths: explicitLengths);
        var request = new ShaderCompileRequest(plan, resources, layout) { LocalSizeX = 32, ThreadCountX = 32, WaveSize = 32 };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        var words = MemoryMarshal.Cast<byte, uint>(shader.Spirv.AsSpan());
        var atomicLoops = 0;
        for (var i = 5; i < words.Length; i += (int)(words[i] >> 16))
            if ((ushort)words[i] == (ushort)SpirvOp.AtomicCompareExchange) atomicLoops++;
        Assert.Equal(1, atomicLoops);

        const int range = 96;
        var expected = Enumerable.Repeat((byte)0xCC, 160).ToArray();
        using var harness = new ImageTestHarness(vulkan);
        using var runner = new LayoutComputeRunner(harness, request, shader.Spirv);
        var output = runner.CreateBuffer(expected);
        var registers = new uint[256];
        registers[10] = range;
        harness.Run(() => runner.Dispatch(registers,
            new Dictionary<DescriptorBindingKind, GpuBuffer[]> { [DescriptorBindingKind.Buffers] = [output] }, 1,
            bufferRanges: [range]));
        for (var lane = 0; lane < 32; lane++)
        {
            expected[lane] = (byte)lane;
            var address = 67 + 4 * lane;
            if (address < range) expected[address] = 0xAA;
            if (address + 1 < range) expected[address + 1] = 0xBB;
        }
        harness.AssertNoValidationMessages();
        Assert.Equal(expected, runner.ReadBack(output, 0, (uint)expected.Length));
    }

    // Masked stores inside loops, each losing its first two exchanges to a competing writer (ForceMaskedStoreConflicts),
    // keep their bytes and the writer's bits: a store retries until its exchange succeeds, in a loop or not.
    [Fact]
    public void MaskedStoresInLoopsKeepTheirBytesWhenTheirExchangeFails()
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan)) return;
        var instructions = new List<Gen5ShaderInstruction> { MoveVector(0, 4, 0xAB) };
        uint pc = 4;
        void StoreByte(int word)
        {
            instructions.Add(BufferAccess(pc, "BufferStoreByte", 8, offset: word * 4, vectorData: 4));
            pc += 8;
        }

        for (var nest = 0; nest < 2; nest++)
        {
            var header = pc;
            for (var word = 0; word < 4; word++) StoreByte(4 * nest + word);
            // The runtime scalar is zero, so this loop has exactly one guest iteration.
            instructions.Add(Sopc(pc, "SCmpLgU32", Gen5Operand.Scalar(0), Operand(0)));
            pc += 4;
            instructions.Add(Branch(pc, "SCbranchScc1", checked((short)(((int)header - (int)pc) / 4 - 1))));
            pc += 4;
        }
        StoreByte(8);
        instructions.Add(EndProgram(pc));
        var (plan, resources, layout) = Prepare(Program(instructions.ToArray()));
        var request = new ShaderCompileRequest(plan, resources, layout) { LocalSizeX = 1, ThreadCountX = 1, WaveSize = 32 };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        var module = ForceMaskedStoreConflicts(shader.Spirv);
        Gen5MipStatisticsTests.ValidateWhenAvailable(module);
        using var harness = new ImageTestHarness(vulkan);
        using var runner = new LayoutComputeRunner(harness, request, module);
        uint[] initial = [1, 1, 1, 2, 1, 1, 1, 2, 1];
        var buffer = runner.CreateBuffer(MemoryMarshal.AsBytes(initial.AsSpan()));
        var registers = new uint[256];
        registers[10] = (uint)(initial.Length * 4);
        harness.Run(() => runner.Dispatch(registers,
            new Dictionary<DescriptorBindingKind, GpuBuffer[]> { [DescriptorBindingKind.Buffers] = [buffer] }, 1));
        var observed = MemoryMarshal.Cast<byte, uint>(runner.ReadBack(buffer, 0, registers[10])).ToArray();
        Assert.Equal(Enumerable.Repeat(0x300000ABu, initial.Length), observed);
        harness.AssertNoValidationMessages();
    }

    // Two lanes store different bytes of one word, each against its own competing writer (ForceMaskedStoreConflicts), so
    // each loses its first two exchanges whatever the other lane does, and a writer's second bit lands only after its first
    // exchange failed. Both bytes and all four bits land.
    [Fact]
    public void TwoLanesStoringBytesOfOneWordBothKeepTheirBytes()
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan)) return;
        var program = Program(
            Vop2(0, "VMulU32U24", 4, Operand(0x22), Gen5Operand.Vector(0)),
            Vop2(4, "VAddU32", 4, Operand(0xAB), Gen5Operand.Vector(4)),
            BufferAccess(12, "BufferStoreByte", 8, vectorData: 4, offsetEnabled: true),
            EndProgram(20));
        var (plan, resources, layout) = Prepare(program);
        var request = new ShaderCompileRequest(plan, resources, layout) { LocalSizeX = 2, ThreadCountX = 2, WaveSize = 32 };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        var module = ForceMaskedStoreConflicts(shader.Spirv);
        Gen5MipStatisticsTests.ValidateWhenAvailable(module);
        using var harness = new ImageTestHarness(vulkan);
        using var runner = new LayoutComputeRunner(harness, request, module);
        var buffer = runner.CreateBuffer(new byte[8]);
        var registers = new uint[256];
        registers[10] = 8;
        harness.Run(() => runner.Dispatch(registers,
            new Dictionary<DescriptorBindingKind, GpuBuffer[]> { [DescriptorBindingKind.Buffers] = [buffer] }, 1));
        Assert.Equal(new uint[] { 0xF000CDAB, 0 }, MemoryMarshal.Cast<byte, uint>(runner.ReadBack(buffer, 0, 8)).ToArray());
        harness.AssertNoValidationMessages();
    }

    // Each writer has a competing writer of its own: immediately before each exchange it sets the writer's first bit, and
    // its second once the comparand shows the first, so every store loses its first two comparisons and retries twice;
    // before the third nothing changes. A store into byte 0 (its new value differs from the comparand there) has bits 28
    // and 29, any other store bits 30 and 31, so writers of different bytes of one word do not advance each other. A
    // constant of the old retry credit (the loop limit, 100,000 or 2^21) is cut to one, so a lowering that gave up when its
    // credit ran out, or after one retry, would lose bytes here.
    private static byte[] ForceMaskedStoreConflicts(byte[] spirv)
    {
        var words = MemoryMarshal.Cast<byte, uint>(spirv.AsSpan());
        var result = new List<uint>(words[..5].ToArray());
        uint one = 0;
        uint bit = 0;
        uint otherBit = 0;
        uint lowByte = 0;
        uint zero = 0;
        uint boolType = 0;
        var exchanges = 0;
        for (var i = 5; i < words.Length; i += (int)(words[i] >> 16))
        {
            var op = (SpirvOp)(ushort)words[i];
            var count = (int)(words[i] >> 16);
            if (op == SpirvOp.Constant && count == 4 && words[i + 3] is 100_000 or (1u << 21))
            {
                result.AddRange([words[i], words[i + 1], words[i + 2], 1]);
                continue;
            }
            if (op == SpirvOp.AtomicCompareExchange)
            {
                Assert.NotEqual(0u, bit);
                Assert.NotEqual(0u, boolType);
                // first = (value ^ comparand) & 0xFF ? bit 28 : bit 30; raised = ((comparand & first) << 1) | first, ORed
                // into the word.
                var type = words[i + 1];
                var changed = result[3]++;
                var low = result[3]++;
                var otherByte = result[3]++;
                var first = result[3]++;
                var masked = result[3]++;
                var shifted = result[3]++;
                var raised = result[3]++;
                result.AddRange([(5u << 16) | (uint)SpirvOp.BitwiseXor, type, changed, words[i + 7], words[i + 8]]);
                result.AddRange([(5u << 16) | (uint)SpirvOp.BitwiseAnd, type, low, changed, lowByte]);
                result.AddRange([(5u << 16) | (uint)SpirvOp.IEqual, boolType, otherByte, low, zero]);
                result.AddRange([(6u << 16) | (uint)SpirvOp.Select, type, first, otherByte, otherBit, bit]);
                result.AddRange([(5u << 16) | (uint)SpirvOp.BitwiseAnd, type, masked, words[i + 8], first]);
                result.AddRange([(5u << 16) | (uint)SpirvOp.ShiftLeftLogical, type, shifted, masked, one]);
                result.AddRange([(5u << 16) | (uint)SpirvOp.BitwiseOr, type, raised, shifted, first]);
                result.AddRange([(7u << 16) | (uint)SpirvOp.AtomicOr, type, result[3]++,
                    words[i + 3], words[i + 4], words[i + 5], raised]);
                exchanges++;
            }
            result.AddRange(words.Slice(i, count));
            if (op == SpirvOp.TypeBool)
                boolType = words[i + 1];
            if (op == SpirvOp.TypeInt && words[i + 2] == 32 && words[i + 3] == 0 && bit == 0)
            {
                one = result[3]++;
                bit = result[3]++;
                otherBit = result[3]++;
                lowByte = result[3]++;
                zero = result[3]++;
                result.AddRange([(4u << 16) | (uint)SpirvOp.Constant, words[i + 1], one, 1]);
                result.AddRange([(4u << 16) | (uint)SpirvOp.Constant, words[i + 1], bit, 1u << 28]);
                result.AddRange([(4u << 16) | (uint)SpirvOp.Constant, words[i + 1], otherBit, 1u << 30]);
                result.AddRange([(4u << 16) | (uint)SpirvOp.Constant, words[i + 1], lowByte, 0xFF]);
                result.AddRange([(4u << 16) | (uint)SpirvOp.Constant, words[i + 1], zero, 0]);
            }
        }
        Assert.True(exchanges > 0);
        return MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(result)).ToArray();
    }

    [Theory]
    [InlineData(false, 1u, 0xCCCCCC80u, 0xCCCCCCFFu)]
    [InlineData(true, 22u, 0x3F000000u, 0x3F800000u)]
    [InlineData(false, 13u, 0xCCCC3801u, 0xCCCC3C00u, true)]
    [InlineData(false, 1u, 0xCCCCCC81u, 0xCCCCCCFFu, true)]
    public void FormattedStoresConvertForTheirFormatAndRespectTheView(bool tableBlock, uint format, uint first, uint second, bool atomicallyIncrement = false)
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan)) return;
        var program = Program([
            MoveVector(0, 4, 0x3F000000),
            MoveVector(8, 5, 0x3F800000),
            BufferAccess(16, "BufferStoreFormatX", 8, offset: 0, vectorData: 4),
            BufferAccess(24, "BufferStoreFormatX", 8, offset: 4, vectorData: 5),
            BufferAccess(32, "BufferStoreFormatX", 8, offset: 8, vectorData: 5),
            .. (atomicallyIncrement ? new[] { MoveVector(40, 4, 1), BufferAtomicAdd(44, 8) } : Array.Empty<Gen5ShaderInstruction>()),
            EndProgram(52)]);
        var (plan, resources, layout) = Prepare(program, tableBlock: tableBlock, usesBufferLengths: true,
            stableImageLimits: new(64, 64, 64, 64, 256));
        const uint identitySwizzle = 4u | (5u << 3) | (6u << 6) | (7u << 9);
        // The specialization names the bound format, so the stores convert inline, with no run-time format dispatch.
        resources.Info.Buffers[0].DescriptorFormat = format;
        resources.Info.Buffers[0].DescriptorSwizzle = identitySwizzle;
        Assert.Equal(0u, layout.BufferFormatCount);
        var request = new ShaderCompileRequest(plan, resources, layout) { LocalSizeX = 1, ThreadCountX = 1 };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        var module = MemoryMarshal.Cast<byte, uint>(shader.Spirv.AsSpan());
        var switches = 0;
        for (var index = 5; index < module.Length; index += (int)(module[index] >> 16))
            if ((ushort)module[index] == (ushort)SpirvOp.Switch) switches++;
        Assert.Equal(0, switches);

        using var harness = new ImageTestHarness(vulkan);
        using var runner = new LayoutComputeRunner(harness, request, shader.Spirv);
        var output = runner.CreateBuffer(Enumerable.Repeat((byte)0xCC, 12).ToArray());
        uint[] descriptor = [0, 0, 8, (format << 12) | identitySwizzle];
        var registers = new uint[256];
        descriptor.CopyTo(registers, 8);
        harness.Run(() => runner.Dispatch(registers,
            new Dictionary<DescriptorBindingKind, GpuBuffer[]> { [DescriptorBindingKind.Buffers] = [output] },
            1, bufferRanges: [8], bufferDescriptors: [descriptor]));
        harness.AssertNoValidationMessages();
        Assert.Equal(new uint[] { first, second, 0xCCCCCCCCu }, MemoryMarshal.Cast<byte, uint>(runner.ReadBack(output, 0, 12)).ToArray());
    }

    private byte[] Run(Gen5ShaderProgram program, byte[] input, ulong range, uint recordBytes, bool tableBlock)
    {
        var (plan, resources, layout) = Prepare(program, tableBlock: tableBlock);
        Assert.Equal(tableBlock, layout.UsesTableBlock);
        var request = new ShaderCompileRequest(plan, resources, layout) { LocalSizeX = 32, ThreadCountX = 32, WaveSize = 32 };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        using var harness = new ImageTestHarness(fixture.Vulkan!);
        using var runner = new LayoutComputeRunner(harness, request, shader.Spirv);
        var source = runner.CreateBuffer(input);
        var result = runner.CreateBuffer(64);
        var registers = new uint[256];
        registers[4] = 0x1000; registers[6] = recordBytes;
        registers[8] = 0x2000; registers[10] = 64;
        harness.Run(() => runner.Dispatch(registers,
            new Dictionary<DescriptorBindingKind, GpuBuffer[]> { [DescriptorBindingKind.Buffers] = [source, result] }, 1,
            bufferRanges: [range, 64], memoryOffsets: [2, 0]));
        return runner.ReadBack(result, 0, 12);
    }
}
