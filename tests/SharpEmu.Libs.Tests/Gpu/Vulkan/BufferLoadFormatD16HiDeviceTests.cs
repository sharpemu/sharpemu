// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Vulkan;
using Xunit;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.Libs.Tests.Gpu.Vulkan;

// BUFFER_LOAD_FORMAT_D16_HI_X converts the formatted X component to 16 bits and writes it
// into bits 16..31 of VDATA, keeping bits 0..15.
public sealed class BufferLoadFormatD16HiDeviceTests(HeadlessVulkanFixture fixture) : IClassFixture<HeadlessVulkanFixture>
{
    private const uint Threads = 64;
    private const uint Stride = 16;
    private const uint Previous = 0xDEADBEEFu;
    private const uint IdentitySwizzle = 4u | (5u << 3) | (6u << 6) | (7u << 9);

    public static IEnumerable<object[]> Formats()
    {
        for (uint format = 1; format < 128; format++)
        {
            if (Gfx10UnifiedFormat.TryDecode(format, out var dataFormat, out var numberFormat) &&
                ((numberFormat is 4 or 5) || (dataFormat == 4 && numberFormat == 7)))
            {
                yield return [format];
            }
        }
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public void HiHalfTakesTheConvertedComponentAndKeepsTheLowHalf(uint format)
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan, shaderInt64: true)) return;
        Gfx10UnifiedFormat.TryDecode(format, out _, out var numberFormat);
        var isFloat = numberFormat == 7;
        var data = new byte[Threads * Stride];
        if (isFloat)
        {
            // Exactly representable in half, so the conversion has a single answer.
            for (var index = 0; index < data.Length / 4; index++)
            {
                BitConverter.GetBytes(index * 0.5f - 7.0f).CopyTo(data, index * 4);
            }
        }
        else
        {
            data = ImageTestHarness.Pattern((int)(Threads * Stride), seed: format);
        }

        var component = Run(vulkan, data, format, "BufferLoadFormatX", preload: false);
        var actual = Run(vulkan, data, format, "BufferLoadFormatD16HiX", preload: true);
        for (var thread = 0; thread < Threads; thread++)
        {
            var value = BitConverter.ToUInt32(component, thread * (int)Stride);
            var half = isFloat
                ? BitConverter.HalfToUInt16Bits((Half)BitConverter.UInt32BitsToSingle(value))
                : value & 0xFFFFu;
            var expected = (Previous & 0xFFFFu) | (half << 16);
            Assert.True(expected == BitConverter.ToUInt32(actual, thread * (int)Stride),
                $"format={format} thread={thread} expected=0x{expected:X8} actual=0x{BitConverter.ToUInt32(actual, thread * (int)Stride):X8}");
        }
    }

    [Theory]
    [InlineData(1u, 8, false)]
    [InlineData(2u, 8, true)]
    [InlineData(7u, 16, false)]
    [InlineData(8u, 16, true)]
    [InlineData(50u, 10, false)]
    [InlineData(51u, 10, true)]
    public void NormalizedCodesLoadAsTheNearestFloat(uint format, int bits, bool signed)
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan, shaderInt64: true)) return;
        var mask = (1 << bits) - 1;
        int[] edges = [0, 1, 2, 3, 255, 256, 257, 261, 265, 269, 511, 512, 1000, 0x7FFF, 0x8000, 0x8001, 0xFFFE];
        var codes = Enumerable.Range(0, bits == 16 ? 256 : mask + 1)
            .Select(x => bits == 16 ? 257 * x : x).Concat(edges.Select(x => x & mask));
        foreach (var batch in codes.Chunk((int)Threads))
        {
            var data = new byte[Threads * Stride];
            for (var lane = 0; lane < batch.Length; ++lane)
                BitConverter.TryWriteBytes(data.AsSpan(lane * (int)Stride), batch[lane]);
            var result = Run(vulkan, data, format, "BufferLoadFormatX", false);
            for (var lane = 0; lane < batch.Length; ++lane)
            {
                var x = signed ? batch[lane] << (32 - bits) >> (32 - bits) : batch[lane];
                var exact = Math.Max(-1d, (double)x / (signed ? mask >> 1 : mask));
                Assert.Equal(BitConverter.SingleToUInt32Bits((float)exact), BitConverter.ToUInt32(result, lane * (int)Stride));
            }
        }
    }

    [Theory]
    [InlineData(36u, 6)]
    [InlineData(43u, 5)]
    public void PackedFloatLoadsKeepSubnormalsAndExceptionalValues(uint format, int fractionBits)
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan, shaderInt64: true)) return;
        var infinity = 31 << fractionBits;
        int[] codes = [0, 1, (1 << fractionBits) - 1, 1 << fractionBits, 15 << fractionBits,
            infinity - 1, infinity, infinity + 1, infinity | (1 << (fractionBits - 1))];
        var data = new byte[Threads * Stride];
        for (var lane = 0; lane < codes.Length; lane++)
            BitConverter.TryWriteBytes(data.AsSpan(lane * (int)Stride), codes[lane]);
        var result = Run(vulkan, data, format, "BufferLoadFormatX", false);
        for (var lane = 0; lane < codes.Length; lane++)
        {
            var expected = (float)BitConverter.UInt16BitsToHalf((ushort)(codes[lane] << (10 - fractionBits)));
            var actual = BitConverter.ToSingle(result, lane * (int)Stride);
            if (float.IsNaN(expected)) Assert.True(float.IsNaN(actual));
            else Assert.Equal(BitConverter.SingleToUInt32Bits(expected), BitConverter.SingleToUInt32Bits(actual));
        }
    }

    [Theory]
    [InlineData(30u, 11)] [InlineData(31u, 11)] [InlineData(32u, 11)] [InlineData(33u, 11)] [InlineData(34u, 11)] [InlineData(35u, 11)]
    [InlineData(37u, 10)] [InlineData(38u, 10)] [InlineData(39u, 10)] [InlineData(40u, 10)] [InlineData(41u, 10)] [InlineData(42u, 10)]
    [InlineData(44u, 2)] [InlineData(45u, 2)] [InlineData(46u, 2)] [InlineData(47u, 2)] [InlineData(48u, 2)] [InlineData(49u, 2)]
    public void PackedFormatsReadTheLowComponentUsingItsNumericType(uint format, int width)
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan, shaderInt64: true)) return;
        var kind = (format - 30) % 7;
        var mask = (1 << width) - 1;
        var data = new byte[Threads * Stride];
        for (var lane = 0; lane < Threads; ++lane)
            BitConverter.TryWriteBytes(data.AsSpan(lane * (int)Stride), 0xFFFF0000u | (uint)(lane % 2 == 0 ? mask : 1));
        var result = Run(vulkan, data, format, "BufferLoadFormatX", false);
        for (var lane = 0; lane < Threads; ++lane)
        {
            var code = lane % 2 == 0 ? mask : 1;
            var signed = code << (32 - width) >> (32 - width);
            var expected = kind switch
            {
                0 => BitConverter.SingleToUInt32Bits((float)((double)code / mask)),
                1 => BitConverter.SingleToUInt32Bits((float)Math.Max(-1d, (double)signed / (mask >> 1))),
                2 => BitConverter.SingleToUInt32Bits(code),
                3 => BitConverter.SingleToUInt32Bits(signed),
                4 => (uint)code,
                _ => (uint)signed,
            };
            Assert.Equal(expected, BitConverter.ToUInt32(result, lane * (int)Stride));
        }
    }

    [Theory]
    [InlineData(1u, 8)]
    [InlineData(7u, 16)]
    [InlineData(14u, 8, 8)]
    [InlineData(23u, 16, 16)]
    [InlineData(30u, 11, 11, 10)]
    [InlineData(37u, 10, 11, 11)]
    [InlineData(44u, 2, 10, 10, 10)]
    [InlineData(50u, 10, 10, 10, 2)]
    [InlineData(56u, 8, 8, 8, 8)]
    [InlineData(65u, 16, 16, 16, 16)]
    public void EachNormalizedBufferLayoutReadsAndWritesItsChannelCodes(uint unorm, params int[] widths)
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan, shaderInt64: true)) return;
        int[] edges = [0, 1, 2, 127, 128, 255, 256, 257, 511, 512, 513, 1023, 0x7FFF, 0x8000, 0x8001, 0xFFFF];
        foreach (bool signed in new[] { false, true })
        {
            var data = Enumerable.Repeat((byte)0xCC, (int)(Threads * Stride)).ToArray();
            var expectedData = data.ToArray();
            var oracle = new uint[Threads * 4];
            for (int lane = 0; lane < Threads; lane++)
            {
                ulong raw = 0, stored = 0;
                int offset = 0;
                for (int c = 0; c < widths.Length; c++)
                {
                    int width = widths[c], mask = (1 << width) - 1;
                    int code = edges[(lane + c) % edges.Length] & mask;
                    int value = signed && code > mask / 2 ? code - (1 << width) : code;
                    oracle[4 * lane + c] = BitConverter.SingleToUInt32Bits((float)Math.Max(-1, value / (double)(signed ? mask / 2 : mask)));
                    raw |= (ulong)code << offset;
                    stored |= (ulong)(signed && code == (1 << (width - 1)) ? code + 1 : code) << offset;
                    offset += width;
                }
                if (widths.Length < 4) oracle[4 * lane + 3] = 0x3F800000;
                for (int j = 0; j < offset / 8; j++)
                {
                    data[lane * (int)Stride + j] = (byte)(raw >> (8 * j));
                    expectedData[lane * (int)Stride + j] = (byte)(stored >> (8 * j));
                }
            }
            var result = Run(fixture.Vulkan, data, unorm + (signed ? 1u : 0u), "BufferLoadFormatXyzw", false,
                readback => Assert.Equal(expectedData, readback));
            for (int i = 0; i < oracle.Length; i++)
                Assert.Equal(oracle[i], BitConverter.ToUInt32(result, 4 * i));
        }
    }

    // v1 = v0 * 16; [v4 = previous;] v4 = load(s[8:11], v1); store v4 to s[4:7] at v1.
    private static byte[] Run(HeadlessVulkan vulkan, byte[] data, uint format, string loadOpcode, bool preload, Action<byte[]>? checkWriteback = null)
    {
        var instructions = new List<Gen5ShaderInstruction>
        {
            Vop2(0, "VLshlrevB32", 1, Operand(4), Gen5Operand.Vector(0)),
        };
        var pc = 4u;
        if (preload)
        {
            instructions.Add(MoveVector(pc, 4, Previous));
            pc += 8;
        }

        uint words = checkWriteback is null ? 1u : 4u;
        instructions.Add(BufferAccess(pc, loadOpcode, 8, 0, words, vectorData: 4, offsetEnabled: true, vectorAddress: 1));
        pc += 8;
        if (checkWriteback is not null)
        {
            instructions.Add(BufferAccess(pc, "BufferStoreFormatXyzw", 8, 0, words, vectorData: 4, offsetEnabled: true, vectorAddress: 1));
            pc += 8;
        }
        instructions.Add(BufferAccess(pc, words == 4 ? "BufferStoreDwordx4" : "BufferStoreDword", 4, 0, words, vectorData: 4, offsetEnabled: true, vectorAddress: 1));
        pc += 8;
        instructions.Add(EndProgram(pc));
        var (plan, resources, layout) = Prepare(Program([.. instructions]));
        var loadResource = MemoryAccessInfo.NoResource;
        for (var index = 0; index < plan.Memory.Count; index++)
        {
            if (plan.Memory[index].Opcode == loadOpcode) loadResource = plan.Memory[index].Resource;
        }

        resources.Info.Buffers[(int)loadResource].DescriptorFormat = format;
        resources.Info.Buffers[(int)loadResource].DescriptorSwizzle = IdentitySwizzle;
        var request = new ShaderCompileRequest(plan, resources, layout) { LocalSizeX = Threads };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        using var harness = new ImageTestHarness(vulkan);
        using var runner = new LayoutComputeRunner(harness, request, shader.Spirv);
        var input = runner.CreateBuffer(data);
        var output = runner.CreateBuffer(Threads * Stride);
        var buffers = new GpuBuffer[Math.Max(resources.Info.Buffers.Count, 2)];
        for (var index = 0; index < buffers.Length; index++)
        {
            buffers[index] = index == (int)loadResource ? input : output;
        }

        var registers = new uint[256];
        registers[6] = Threads * Stride;
        registers[10] = Threads * Stride;
        registers[11] = (format << 12) | IdentitySwizzle;
        harness.Run(() => runner.Dispatch(registers, new Dictionary<DescriptorBindingKind, GpuBuffer[]> { [DescriptorBindingKind.Buffers] = buffers }, 1));
        harness.AssertNoValidationMessages();
        checkWriteback?.Invoke(runner.ReadBack(input, 0, Threads * Stride));
        return runner.ReadBack(output, 0, Threads * Stride);
    }
}
