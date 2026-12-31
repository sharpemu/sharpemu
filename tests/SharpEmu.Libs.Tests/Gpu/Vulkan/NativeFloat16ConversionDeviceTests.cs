// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using System.Numerics;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.GpuCommands.Registers;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Vulkan;
using Xunit;
using Xunit.Abstractions;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.Libs.Tests.Gpu.Vulkan;

// With NativeFloat16Conversions the f16 conversions are OpFConvert under the 16-bit float controls, and the f16 add, subtract,
// multiply, maximum and median are f16 ops. Each kernel runs translated both ways and must give the same bits, a NaN for a NaN: every f32
// narrowed (all 2^32 patterns, as x * 1 + -0 through V_FMA_MIXLO_F16), every f16 widened (all 2^16, through V_FMA_MIX_F32 from
// either half, V_MAX_F16 and V_PK_MAX_F16), the f16 arithmetic over every ordered pair of halves (all 2^32) and, with its
// modifiers and constants, over every ordered triple of a value set. The narrowing and widening also match System.Half, and a
// NaN stays a NaN, whose bits the native forms leave to the device. V_CVT_F16_F32 rounds like System.Half both ways, and
// V_CVT_F32_F16 (GLSL packing) keeps its bits in a module that declares the float controls.
public sealed class NativeFloat16ConversionDeviceTests(HeadlessVulkanFixture fixture, ITestOutputHelper output)
    : IClassFixture<HeadlessVulkanFixture>
{
    private const uint Lanes = 1024;
    private const uint WorkGroupRegister = 9;

    private static readonly ushort[] Halves =
    [
        0x0000, 0x8000, 0x0001, 0x8001, 0x0002, 0x03FF, 0x83FF, 0x0400, 0x8400, 0x0401,
        0x1400, 0x2E66, 0x3555, 0xB555, 0x3800, 0x3BFF, 0x3C00, 0xBC00, 0x3C01, 0x4000,
        0x4200, 0x4900, 0x5640, 0x5BFF, 0x6BFF, 0x77FF, 0x7800, 0x7BFE, 0x7BFF, 0xFBFF,
        0x7C00, 0xFC00, 0x7E00, 0xFE00, 0x7C01, 0xFC01, 0x7FFF, 0x7D55, 0x0200, 0x8200,
    ];

    public static IEnumerable<object[]> Parts() => Enumerable.Range(0, 16).Select(part => new object[] { (uint)part });

    [Fact]
    public void PreserveSinglePrecisionDenormalsInMixedArithmetic()
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        var vulkan = fixture.Vulkan!;
        // Without a mode for 32 bits, only a driver that applies the 16-bit mode to them keeps their denormals.
        if (!vulkan.ShaderDenormPreserveFloat32 && !(vulkan.NativeFloat16Conversions && vulkan.KeepsFloat16Denormals)) return;
        var compute = new ComputeStageRegisters { FloatMode = 0xF0, ThreadsX = Lanes, ThreadsY = 1, ThreadsZ = 1 };
        var info = ComputeStageInputResolver.Resolve(compute, new RegisteredShader(0, 0, 0, 0, 0, 0, 0), 1u << 15, false, 1, 1, 1);
        var program = Kernel(2, Vop2(0, "VAddF32", 10, Gen5Operand.Vector(1), Gen5Operand.Vector(1)),
            Vop1(0, "VCvtF16F32", 11, Gen5Operand.Vector(1)));
        var (plan, resources, layout) = Prepare(program, userDataCount: WorkGroupRegister);
        var request = ShaderProgramCache.BuildComputeRequest(plan, resources, layout, info,
            new Gen5ComputeSystemRegisters(WorkGroupRegister, null, null, null), false, false, true,
            nativeFloat16Conversions: vulkan.NativeFloat16Conversions, keepsFloat16Denormals: vulkan.KeepsFloat16Denormals,
            denormPreserveFloat32: vulkan.ShaderDenormPreserveFloat32);
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        using var harness = new ImageTestHarness(vulkan);
        using var runner = new LayoutComputeRunner(harness, request, shader.Spirv);
        var buffer = runner.CreateBuffer(new byte[Lanes * 8]);
        var registers = new uint[256];
        registers[6] = Lanes * 8;
        registers[8] = 305;
        harness.Run(() => runner.Dispatch(registers,
            new Dictionary<DescriptorBindingKind, GpuBuffer[]> { [DescriptorBindingKind.Buffers] = [buffer] }, 1));
        Assert.Equal(610u, BinaryPrimitives.ReadUInt32LittleEndian(runner.ReadBack(buffer, 0, 4)));
        harness.AssertNoValidationMessages();
    }

    // FP_DENORM (bits 5:4 for 32 bits): only the mode that flushes inputs and results is the module's DenormFlushToZero. The modes
    // that flush one side compile as on a device without it.
    [Theory]
    [InlineData(0xC0, true)]
    [InlineData(0xD0, false)]
    [InlineData(0xE0, false)]
    [InlineData(0xF0, false)]
    public void OnlyTheModeThatFlushesBothSidesFlushesTheModule(byte floatMode, bool flushes)
    {
        var compute = new ComputeStageRegisters { FloatMode = floatMode, ThreadsX = Lanes, ThreadsY = 1, ThreadsZ = 1 };
        var info = ComputeStageInputResolver.Resolve(compute, new RegisteredShader(0, 0, 0, 0, 0, 0, 0), 1u << 15, false, 1, 1, 1);
        Assert.Equal(info.FloatMode, ShaderFloatMode.Unpack(info.FloatMode.Packed));
        var program = Kernel(2, Vop2(0, "VMulF32", 10, Gen5Operand.Vector(1), Gen5Operand.Vector(1)), Vop1(0, "VRcpF32", 11, Gen5Operand.Vector(1)));
        var (plan, resources, layout) = Prepare(program, userDataCount: WorkGroupRegister);
        byte[] Module(bool supported)
        {
            var request = ShaderProgramCache.BuildComputeRequest(plan, resources, layout, info,
                new Gen5ComputeSystemRegisters(WorkGroupRegister, null, null, null), false, false, true, denormFlushFloat32: supported);
            Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
            return shader.Spirv;
        }

        Assert.Equal(!flushes, Module(true).AsSpan().SequenceEqual(Module(false)));
    }

    // The denormal mode of the module flushes what the selects written out flush: v_rcp, v_rsq, v_sqrt and v_exp of 2^19 patterns, half
    // of them denormal or with a denormal result, while the halves of the same module keep their denormals.
    [Fact]
    public void TheFlushModeFlushesAsTheWrittenOutSelects()
    {
        if (!Ready() || !fixture.Vulkan!.ShaderDenormFlushFloat32) return;
        const uint groups = 512, count = groups * Lanes, words = 8;
        var value = Gen5Operand.Vector(6);
        var program = Kernel(words,
            Vop3(0, "VMulLoU32", 6, Gen5Operand.Vector(1), new Gen5Operand(Gen5OperandKind.LiteralConstant, 0x9E37_79B1)),
            Vop2(0, "VAndB32", 7, new Gen5Operand(Gen5OperandKind.LiteralConstant, 0x807F_FFFF), value),
            Vop2(0, "VAndB32", 8, new Gen5Operand(Gen5OperandKind.LiteralConstant, 0x80FF_FFFF), value),
            Vop2(0, "VOrB32", 8, new Gen5Operand(Gen5OperandKind.LiteralConstant, 0x7E00_0000), Gen5Operand.Vector(8)),
            Vop2(0, "VAndB32", 9, new Gen5Operand(Gen5OperandKind.LiteralConstant, 0x0000_1FFF), value),
            Vop1(0, "VCvtF32U32", 9, Gen5Operand.Vector(9)),
            Vop2(0, "VMulF32", 9, new Gen5Operand(Gen5OperandKind.LiteralConstant, 0xBCA3_D70A), Gen5Operand.Vector(9)),
            Vop1(0, "VRcpF32", 10, Gen5Operand.Vector(7)),
            Vop1(0, "VRcpF32", 11, Gen5Operand.Vector(8)),
            Vop1(0, "VRsqF32", 12, Gen5Operand.Vector(7)),
            Vop1(0, "VSqrtF32", 13, Gen5Operand.Vector(7)),
            Vop1(0, "VExpF32", 14, Gen5Operand.Vector(9)),
            Vop1(0, "VExpF32", 15, value),
            Vop1(0, "VRcpF32", 16, value),
            Mix("VPkMulF16", 17, [Gen5Operand.Vector(7), Gen5Operand.Source(240)], new Gen5Vop3pControl(0, 1, 0, 0, false)));
        using var pair = new KernelPair(fixture.Vulkan!, program, new byte[count * words * 4], preserveNan: true, flushMode: true);
        pair.Dispatch(0, groups);
        var (selects, mode) = pair.Read();
        AssertSame(selects, mode, word => $"0x{(uint)word / words * 0x9E37_79B1u:X8} result {word % words}", word => word % words != 7);
        Assert.Contains(Enumerable.Range(0, (int)count), row => (BinaryPrimitives.ReadUInt32LittleEndian(mode.AsSpan((int)(row * words + 7) * 4)) & 0x7C00) == 0 &&
            (BinaryPrimitives.ReadUInt32LittleEndian(mode.AsSpan((int)(row * words + 7) * 4)) & 0x3FF) != 0);
    }

    // 2^28 patterns per part, in 64 dispatches of 4,096 groups. A result word is the narrowed half (low) and V_CVT_F16_F32 (high).
    [Theory]
    [MemberData(nameof(Parts))]
    public void EveryFloatNarrowsAsTheIntegerSequence(uint part)
    {
        if (!Ready()) return;
        const uint groups = 4096, count = groups * Lanes;
        using var pair = new KernelPair(fixture.Vulkan!, Kernel(1,
            Mix("VFmaMixloF16", 10, [Gen5Operand.Vector(1), Gen5Operand.Source(242), new(Gen5OperandKind.LiteralConstant, 0x8000_0000)],
                new Gen5Vop3pControl(0, 0, 0, 0, false)),
            MoveVector(0, 11, 0),
            Vop1(0, "VCvtF16F32", 11, Gen5Operand.Vector(1)),
            Vop2(0, "VLshlrevB32", 11, Operand(16), Gen5Operand.Vector(11)),
            Vop2(0, "VOrB32", 10, Gen5Operand.Vector(10), Gen5Operand.Vector(11))), new byte[count * 4], preserveNan: true);
        long positiveNans = 0, negativeNans = 0;
        var wrong = new List<string>();
        long integerWrong = 0, nativeWrong = 0, unequal = 0;
        for (var dispatch = 0u; dispatch < 64; dispatch++)
        {
            var first = (part << 28) + dispatch * count;
            pair.Dispatch(first, groups);
            var (integer, native) = pair.Read();
            for (var index = 0; index < count; index++)
            {
                var bits = first + (uint)index;
                var word = BinaryPrimitives.ReadUInt32LittleEndian(integer.AsSpan(index * 4));
                var nativeWord = BinaryPrimitives.ReadUInt32LittleEndian(native.AsSpan(index * 4));
                var value = BitConverter.UInt32BitsToSingle(bits);
                // A NaN reaches the narrowing as the NaN the device's FMA returns, so either sign is right.
                var nan = float.IsNaN(value);
                var expected = nan ? word & 0xFFFF : BitConverter.HalfToUInt16Bits((Half)value);
                var integerOk = nan ? expected is 0x7E00 or 0xFE00 : (word & 0xFFFF) == expected;
                var nativeOk = nan ? IsHalfNan(nativeWord) : (nativeWord & 0xFFFF) == expected;
                bool Converts(uint half) => nan ? IsHalfNan(half) : half == expected;
                if (integerOk && nativeOk && Converts(word >> 16) && Converts(nativeWord >> 16))
                {
                    if (nan && expected == 0x7E00) positiveNans++;
                    else if (nan) negativeNans++;
                    continue;
                }

                integerWrong += integerOk ? 0 : 1;
                nativeWrong += nativeOk ? 0 : 1;
                unequal += SameHalves(word, nativeWord) ? 0 : 1;
                if (wrong.Count < 12)
                    wrong.Add($"f32 0x{bits:X8}: expected 0x{expected:X4}, integer 0x{word:X8}, native 0x{nativeWord:X8}");
            }
        }

        output.WriteLine($"part {part}: NaN results +{positiveNans} -{negativeNans}");
        Assert.True(wrong.Count == 0, $"integer wrong {integerWrong}, native wrong {nativeWrong}, unequal {unequal}:" +
            Environment.NewLine + string.Join(Environment.NewLine, wrong));
    }

    // All 2^16 patterns in one dispatch: V_FMA_MIX_F32 (h * 1 + -0) from the low half and from the high half, V_MAX_F16 (h, h),
    // V_PK_MAX_F16 with h in both halves, and V_CVT_F32_F16.
    [Fact]
    public void EveryHalfWidensAsTheIntegerSequence()
    {
        if (!Ready()) return;
        const uint count = 1u << 16, words = 8;
        using var pair = new KernelPair(fixture.Vulkan!, Kernel(words,
            Vop2(0, "VLshlrevB32", 4, Operand(16), Gen5Operand.Vector(1)),
            Vop2(0, "VOrB32", 5, Gen5Operand.Vector(1), Gen5Operand.Vector(4)),
            Mix("VFmaMixF32", 10, [Gen5Operand.Vector(1), Gen5Operand.Source(242), new(Gen5OperandKind.LiteralConstant, 0x8000_0000)],
                new Gen5Vop3pControl(0, 1, 0, 0, false)),
            Mix("VFmaMixF32", 11, [Gen5Operand.Vector(4), Gen5Operand.Source(242), new(Gen5OperandKind.LiteralConstant, 0x8000_0000)],
                new Gen5Vop3pControl(1, 1, 0, 0, false)),
            Vop2(0, "VMaxF16", 12, Gen5Operand.Vector(1), Gen5Operand.Vector(1)),
            Mix("VPkMaxF16", 13, [Gen5Operand.Vector(5), Gen5Operand.Vector(5)], new Gen5Vop3pControl(0, 3, 0, 0, false)),
            Vop1(0, "VCvtF32F16", 14, Gen5Operand.Vector(1))), new byte[count * words * 4], preserveNan: true);
        pair.Dispatch(0, count / Lanes);
        var (integer, native) = pair.Read();
        AssertSame(integer, native, word => $"f16 0x{word / words:X4} result {word % words}", word => word % words is 0 or 1 or 4);
        var payloadsKept = 0;
        for (var bits = 0u; bits < count; bits++)
        {
            uint Word(int index) => BinaryPrimitives.ReadUInt32LittleEndian(integer.AsSpan((int)(bits * words + index) * 4));
            var half = BitConverter.UInt16BitsToHalf((ushort)bits);
            var widened = BitConverter.SingleToUInt32Bits((float)half);
            var narrowed = Half.IsNaN(half) ? (bits & 0x8000) | 0x7E00 : bits;
            if (Half.IsNaN(half))
            {
                Assert.True(float.IsNaN(BitConverter.UInt32BitsToSingle(Word(0))), $"f16 0x{bits:X4} widened to 0x{Word(0):X8}");
                if (Word(0) == (((bits & 0x8000) << 16) | 0x7F80_0000 | ((bits & 0x3FF) << 13))) payloadsKept++;
            }
            else
            {
                Assert.True(Word(0) == widened && Word(1) == widened,
                    $"f16 0x{bits:X4} widened to 0x{Word(0):X8} and 0x{Word(1):X8}, not 0x{widened:X8}");
            }

            Assert.True(Word(2) == narrowed && Word(3) == (narrowed | (narrowed << 16)),
                $"f16 0x{bits:X4}: maximum 0x{Word(2):X8}, packed maximum 0x{Word(3):X8}");
        }

        output.WriteLine($"{payloadsKept} of 2048 NaN results of V_FMA_MIX_F32 keep the f16 payload");
    }

    // All 2^16 patterns as the f16 sources of V_FMA_MIXLO_F16 and V_FMA_MIXHI_F16 in the shapes the game uses (f32 * f16 + -0,
    // f32 * f16 + f16, f16 * f32 + -0). Results: h (low), h (high, from the high half), 2h and h.
    [Fact]
    public void EveryHalfThroughTheNarrowingMixKeepsItsBits()
    {
        if (!Ready()) return;
        const uint count = 1u << 16, words = 4;
        Gen5Operand minusZero = Gen5Operand.Source(128);
        using var pair = new KernelPair(fixture.Vulkan!, Kernel(words,
            Vop2(0, "VLshlrevB32", 4, Operand(16), Gen5Operand.Vector(1)),
            Vop2(0, "VOrB32", 5, Gen5Operand.Vector(1), Gen5Operand.Vector(4)),
            Mix("VFmaMixloF16", 10, [Gen5Operand.Source(242), Gen5Operand.Vector(1), minusZero], new Gen5Vop3pControl(0, 2, 4, 0, false)),
            Mix("VFmaMixhiF16", 11, [Gen5Operand.Source(242), Gen5Operand.Vector(5), minusZero], new Gen5Vop3pControl(2, 2, 4, 0, false)),
            Mix("VFmaMixloF16", 12, [Gen5Operand.Source(242), Gen5Operand.Vector(1), Gen5Operand.Vector(5)], new Gen5Vop3pControl(4, 6, 0, 0, false)),
            Mix("VFmaMixloF16", 13, [Gen5Operand.Vector(5), Gen5Operand.Source(242), minusZero], new Gen5Vop3pControl(1, 1, 4, 0, false))),
            new byte[count * words * 4], preserveNan: true);
        Assert.Equal(0, CountOpcode(pair.NativeSpirv, (ushort)SpirvOp.IsNan));
        pair.Dispatch(0, count / Lanes);
        var (integer, native) = pair.Read();
        AssertSame(integer, native, word => $"f16 0x{word / words:X4} result {word % words}");
        var negativeNans = 0;
        for (var bits = 0u; bits < count; bits++)
        {
            uint Word(int index) => BinaryPrimitives.ReadUInt32LittleEndian(native.AsSpan((int)(bits * words + index) * 4));
            var half = BitConverter.UInt16BitsToHalf((ushort)bits);
            uint[] results = [Word(0), Word(1) >> 16, Word(2), Word(3)];
            Assert.True(Word(0) >> 16 == 0 && (Word(1) & 0xFFFF) == 0 && Word(2) >> 16 == 0 && Word(3) >> 16 == 0,
                $"f16 0x{bits:X4}: the other half changed ({Word(0):X8} {Word(1):X8} {Word(2):X8} {Word(3):X8})");
            if (Half.IsNaN(half))
            {
                Assert.All(results, result => Assert.True(IsHalfNan(result), $"f16 0x{bits:X4} gave 0x{result:X4}"));
                negativeNans += results.Count(result => (result & 0x8000) != 0);
                continue;
            }

            var doubled = BitConverter.HalfToUInt16Bits((Half)((float)half * 2));
            uint[] expected = [bits, bits, doubled, bits];
            for (var index = 0; index < 4; index++)
                Assert.True(results[index] == expected[index], $"f16 0x{bits:X4} result {index}: 0x{results[index]:X4}, not 0x{expected[index]:X4}");
        }

        output.WriteLine($"{negativeNans} of {4 * 2046} NaN results are negative");
    }

    // Results that a program widens right after it made them, and doubles as floats: each has to be the rounded half's float,
    // not the value from before its conversion.
    [Fact]
    public void AWidenedResultIsTheRoundedHalf()
    {
        if (!Ready()) return;
        const uint count = 1u << 14, words = 8;
        Gen5Operand V(uint register) => Gen5Operand.Vector(register);
        Gen5Operand Literal(uint bits) => new(Gen5OperandKind.LiteralConstant, bits);
        Gen5Operand[] mixed = [V(4), V(5), V(5)];
        using var pair = new KernelPair(fixture.Vulkan!, Kernel(words,
        [
            // v4 = index / 65536 as a float, v5 = a half in [0.125, 0.25) below the half 1.0.
            Vop1(0, "VCvtF32U32", 4, V(1)),
            Vop2(0, "VMulF32", 4, Literal(0x3780_0000), V(4)),
            Vop2(0, "VAndB32", 5, Literal(0x03FF), V(1)),
            Vop2(0, "VOrB32", 5, Literal(0x3C00_3000), V(5)),
            Mix("VFmaMixloF16", 10, mixed, new Gen5Vop3pControl(4, 6, 0, 0, false)),
            Mix("VFmaMixhiF16", 11, mixed, new Gen5Vop3pControl(4, 6, 0, 0, false)),
            Vop2(0, "VLshrrevB32", 11, Operand(16), V(11)),
            Mix("VFmaMixloF16", 12, mixed, new Gen5Vop3pControl(0, 6, 0, 0, true)),
            Vop1(0, "VSqrtF16", 13, V(5)),
            Vop1(0, "VRcpF16", 14, V(5)),
            Vop1(0, "VCvtF16F32", 15, V(4)),
            Vop1(0, "VCvtF16U16", 16, V(1)),
            Vop3With("VMulF16", 17, Modifiers(outputModifier: 1), V(5), V(5)),
            .. Enumerable.Range(10, (int)words).SelectMany(register => new[]
            {
                Vop1(0, "VCvtF32F16", (uint)register, V((uint)register)),
                Vop2(0, "VAddF32", (uint)register, V((uint)register), V((uint)register)),
            }),
        ]), new byte[count * words * 4], preserveNan: true);
        pair.Dispatch(0, count / Lanes);
        var (integer, native) = pair.Read();
        AssertSame(integer, native, word => $"index {word / words} result {word % words}", _ => true);
    }

    // Every ordered triple (a, b, c) of the value set, one 64-byte row each: the inputs, then 13 results.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HalfArithmeticKeepsItsBits(bool preserveNan)
    {
        if (!Ready()) return;
        var program = Program(Numbered(
        [
            Vop2(0, "VAddU32", 1, Gen5Operand.Scalar(8), Gen5Operand.Vector(0)),
            Vop2(0, "VLshlrevB32", 7, Operand(6), Gen5Operand.Vector(1)),
            BufferAccess(0, "BufferLoadDwordx3", 4, dwords: 3, vectorData: 8, offsetEnabled: true, vectorAddress: 7),
            Vop2(0, "VLshlrevB32", 30, Operand(16), Gen5Operand.Vector(9)),
            Vop2(0, "VOrB32", 30, Gen5Operand.Vector(8), Gen5Operand.Vector(30)),
            Vop2(0, "VLshlrevB32", 31, Operand(16), Gen5Operand.Vector(8)),
            Vop2(0, "VOrB32", 31, Gen5Operand.Vector(10), Gen5Operand.Vector(31)),
            .. Enumerable.Range(11, 13).Select(register => MoveVector(0, (uint)register, 0)),
            Vop2(0, "VAddF16", 11, Gen5Operand.Vector(8), Gen5Operand.Vector(9)),
            Vop2(0, "VMulF16", 12, Gen5Operand.Vector(8), Gen5Operand.Vector(9)),
            Vop3(0, "VFmaF16", 13, Gen5Operand.Vector(8), Gen5Operand.Vector(9), Gen5Operand.Vector(10)),
            Vop1(0, "VRcpF16", 14, Gen5Operand.Vector(8)),
            Vop1(0, "VSqrtF16", 15, Gen5Operand.Vector(8)),
            Vop3(0, "VMax3F16", 16, Gen5Operand.Vector(8), Gen5Operand.Vector(9), Gen5Operand.Vector(10)),
            Vop3(0, "VMed3F16", 17, Gen5Operand.Vector(8), Gen5Operand.Vector(9), Gen5Operand.Vector(10)),
            Mix("VFmaMixloF16", 18, [Gen5Operand.Vector(8), Gen5Operand.Vector(9), Gen5Operand.Vector(10)], new Gen5Vop3pControl(0, 7, 0, 0, false)),
            Mix("VFmaMixF32", 19, [Gen5Operand.Vector(8), Gen5Operand.Vector(9), Gen5Operand.Vector(10)], new Gen5Vop3pControl(0, 7, 0, 0, false)),
            Mix("VPkAddF16", 20, [Gen5Operand.Vector(30), Gen5Operand.Vector(31)], new Gen5Vop3pControl(0, 3, 0, 0, false)),
            Mix("VPkMulF16", 21, [Gen5Operand.Vector(30), Gen5Operand.Vector(31)], new Gen5Vop3pControl(0, 3, 0, 0, false)),
            Mix("VPkFmaF16", 22, [Gen5Operand.Vector(30), Gen5Operand.Vector(31), Gen5Operand.Vector(30)], new Gen5Vop3pControl(0, 7, 0, 0, false)),
            Vop2(0, "VMaxF16", 23, Gen5Operand.Vector(8), Gen5Operand.Vector(9)),
            BufferAccess(0, "BufferStoreDwordx4", 4, offset: 12, dwords: 4, vectorData: 11, offsetEnabled: true, vectorAddress: 7),
            BufferAccess(0, "BufferStoreDwordx4", 4, offset: 28, dwords: 4, vectorData: 15, offsetEnabled: true, vectorAddress: 7),
            BufferAccess(0, "BufferStoreDwordx4", 4, offset: 44, dwords: 4, vectorData: 19, offsetEnabled: true, vectorAddress: 7),
            BufferAccess(0, "BufferStoreDword", 4, offset: 60, vectorData: 23, offsetEnabled: true, vectorAddress: 7),
        ]));
        const int rowBytes = 64;
        var count = Halves.Length * Halves.Length * Halves.Length;
        var rows = new byte[(count + (int)Lanes - 1) / (int)Lanes * (int)Lanes * rowBytes];
        var row = 0;
        foreach (var a in Halves)
        foreach (var b in Halves)
        foreach (var c in Halves)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(rows.AsSpan(row * rowBytes), a);
            BinaryPrimitives.WriteUInt32LittleEndian(rows.AsSpan(row * rowBytes + 4), b);
            BinaryPrimitives.WriteUInt32LittleEndian(rows.AsSpan(row * rowBytes + 8), c);
            row++;
        }

        using var pair = new KernelPair(fixture.Vulkan!, program, rows, preserveNan);
        for (var first = 0u; first < rows.Length / rowBytes; first += Lanes)
        {
            pair.Dispatch(first, 1);
        }

        var (integer, native) = pair.Read();
        AssertSame(integer, native, word =>
        {
            var index = word / (rowBytes / 4);
            return index >= count ? $"padding row {index}"
                : $"({Halves[index / (Halves.Length * Halves.Length)]:X4}, {Halves[index / Halves.Length % Halves.Length]:X4}, " +
                    $"{Halves[index % Halves.Length]:X4}) result {word % (rowBytes / 4) - 3}";
        }, word => word % (rowBytes / 4) == 11); // V_FMA_MIX_F32
    }

    // Multiply-adds whose product is not an f16: rounding the product first gives another half (here 0), so the native f16 Fma
    // must round once as the round-to-odd form does. Each (a, b, c) is one 32-byte row: the inputs, then V_FMA_F16 and both
    // lanes of V_PK_FMA_F16 and V_PK_FMAC_F16 on the pairs (a, a), (b, b), (c, c).
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HalfMultiplyAddsRoundOnce(bool preserveNan)
    {
        if (!Ready()) return;
        (ushort A, ushort B, ushort C, ushort Fused)[] cases =
        [
            (0x3C01, 0x3C01, 0xBC02, 0x0010), // (1 + 2^-10)^2 - (1 + 2^-9) = 2^-20
            (0x3BFF, 0x3BFF, 0xBBFE, 0x0004), // (1 - 2^-11)^2 - (1 - 2^-10) = 2^-22
            (0xBC01, 0x3C01, 0x3C02, 0x8010),
            (0x4001, 0x4001, 0xC402, 0x0040), // (2 + 2^-9)^2 - (4 + 2^-7) = 2^-18
            // 99/256 * 331/256 + 1024 = 1024.5 + 2^-16: an f32 Fma loses the 2^-16 and its narrowing ties down to 1024.
            (0x3630, 0x3D2C, 0x6400, 0x6401),
            (0xB630, 0x3D2C, 0xE400, 0xE401),
        ];
        var program = Program(Numbered(
        [
            Vop2(0, "VAddU32", 1, Gen5Operand.Scalar(8), Gen5Operand.Vector(0)),
            Vop2(0, "VLshlrevB32", 7, Operand(5), Gen5Operand.Vector(1)),
            BufferAccess(0, "BufferLoadDwordx3", 4, dwords: 3, vectorData: 8, offsetEnabled: true, vectorAddress: 7),
            .. Enumerable.Range(0, 3).SelectMany(index => new[]
            {
                Vop2(0, "VLshlrevB32", 30 + (uint)index, Operand(16), Gen5Operand.Vector(8 + (uint)index)),
                Vop2(0, "VOrB32", 30 + (uint)index, Gen5Operand.Vector(8 + (uint)index), Gen5Operand.Vector(30 + (uint)index)),
            }),
            MoveVector(0, 11, 0),
            Vop3(0, "VFmaF16", 11, Gen5Operand.Vector(8), Gen5Operand.Vector(9), Gen5Operand.Vector(10)),
            Mix("VPkFmaF16", 12, [Gen5Operand.Vector(30), Gen5Operand.Vector(31), Gen5Operand.Vector(32)], new Gen5Vop3pControl(0, 7, 0, 0, false)),
            Vop1(0, "VMovB32", 13, Gen5Operand.Vector(32)),
            Vop2(0, "VPkFmacF16", 13, Gen5Operand.Vector(30), Gen5Operand.Vector(31)),
            BufferAccess(0, "BufferStoreDwordx3", 4, offset: 16, dwords: 3, vectorData: 11, offsetEnabled: true, vectorAddress: 7),
        ]));
        const int rowBytes = 32;
        var rows = new byte[Lanes * rowBytes];
        for (var row = 0; row < cases.Length; row++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(rows.AsSpan(row * rowBytes), cases[row].A);
            BinaryPrimitives.WriteUInt32LittleEndian(rows.AsSpan(row * rowBytes + 4), cases[row].B);
            BinaryPrimitives.WriteUInt32LittleEndian(rows.AsSpan(row * rowBytes + 8), cases[row].C);
        }

        using var pair = new KernelPair(fixture.Vulkan!, program, rows, preserveNan);
        pair.Dispatch(0, 1);
        var (integer, native) = pair.Read();
        // With shaderFmaFloat16 the multiply-adds are OpFmaKHR (the packed pair's two share one), else the round-to-odd form.
        Assert.Equal(preserveNan && fixture.Vulkan!.SupportsFmaFloat16 ? 2 : 0, CountOpcode(pair.NativeSpirv, 4427));
        AssertSame(integer, native, word => $"row {word / (rowBytes / 4)} result {word % (rowBytes / 4) - 4}");
        for (var row = 0; row < cases.Length; row++)
        {
            var fused = cases[row].Fused;
            var results = native.AsSpan(row * rowBytes + 16, 12);
            Assert.Equal(fused, BinaryPrimitives.ReadUInt32LittleEndian(results) & 0xFFFF);
            Assert.Equal(fused | (uint)fused << 16, BinaryPrimitives.ReadUInt32LittleEndian(results[4..]));
            Assert.Equal(fused | (uint)fused << 16, BinaryPrimitives.ReadUInt32LittleEndian(results[8..]));
        }
    }

    [Fact]
    public void HalfProductsRoundBeforeFusedMultiplyAdd()
    {
        if (!Ready()) return;
        // Combining the two scale factors loses ties in 1 - 0.5 * roundToHalf(scale * input).
        const ushort first = 0x5800;
        var factor = new Gen5Operand(Gen5OperandKind.LiteralConstant, 0x1C04);
        var program = Kernel(2,
            Mix("VPkMulF16", 4, [factor, Gen5Operand.Vector(1)], new Gen5Vop3pControl(0, 0, 0, 0, false)),
            Mix("VPkFmaF16", 10, [Gen5Operand.Source(241), Gen5Operand.Vector(4), Gen5Operand.Source(242)],
                new Gen5Vop3pControl(0, 2, 0, 0, false)),
            Vop2(0, "VMulF16", 5, factor, Gen5Operand.Vector(1)),
            Vop3(0, "VFmaF16", 11, Gen5Operand.Source(241), Gen5Operand.Vector(5), Gen5Operand.Source(242)));
        using var pair = new KernelPair(fixture.Vulkan!, program, new byte[Lanes * 8], preserveNan: true);
        pair.Dispatch(first, 1);
        var (integer, native) = pair.Read();
        AssertSame(integer, native, word => $"lane {word / 2} result {word % 2}");
    }

    // Inline constant 248 of an f16 operand is the half 0x3118, not the f32 1/(2 pi) 0x3E22F983: the f32 value makes the
    // multiply-add's product inexact (0x4429 * 248 + 0xA0E0 gave 0x3938, not 0x3939) and moves rounded products and sums.
    // Each (a, c) is one 32-byte row: the inputs, then V_FMA_F16 (a, 248, c), V_FMA_F16 (248, a, c), V_MUL_F16 (a, 248) and
    // V_ADD_F16 (248, a). The expected halves are the exact results rounded once.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HalfOpsReadOneOverTwoPiAsItsHalf(bool preserveNan)
    {
        if (!Ready()) return;
        (ushort A, ushort C, ushort Fma, ushort Mul, ushort Add)[] cases =
        [
            (0x4429, 0xA0E0, 0x3939, 0x394C, 0x4452),
            (0x44CB, 0x204F, 0x3A2C, 0x3A1B, 0x44F4),
            (0xF9C8, 0x0E83, 0xEF5D, 0xEF5D, 0xF9C8),
            (0x3457, 0xA286, 0x27CB, 0x2987, 0x36E3),
            (0x7004, 0xEB51, 0xE8C2, 0x651D, 0x7004),
            (0x0FA9, 0x3C00, 0x3C00, 0x04E1, 0x311C),
            (0xC32D, 0x0000, 0xB892, 0xB892, 0xC2DC),
            (0x8298, 0x0001, 0x8069, 0x806A, 0x3118),
            (0xB0FF, 0x8400, 0xA661, 0xA65D, 0x1A40),
            (0x11AD, 0x3800, 0x3800, 0x073A, 0x311E),
        ];
        var program = Program(Numbered(
        [
            Vop2(0, "VAddU32", 1, Gen5Operand.Scalar(8), Gen5Operand.Vector(0)),
            Vop2(0, "VLshlrevB32", 7, Operand(5), Gen5Operand.Vector(1)),
            BufferAccess(0, "BufferLoadDwordx2", 4, dwords: 2, vectorData: 8, offsetEnabled: true, vectorAddress: 7),
            .. Enumerable.Range(11, 4).Select(register => MoveVector(0, (uint)register, 0)),
            Vop3With("VFmaF16", 11, Modifiers(), Gen5Operand.Vector(8), Gen5Operand.Source(248), Gen5Operand.Vector(9)),
            Vop3With("VFmaF16", 12, Modifiers(), Gen5Operand.Source(248), Gen5Operand.Vector(8), Gen5Operand.Vector(9)),
            Vop3With("VMulF16", 13, Modifiers(), Gen5Operand.Vector(8), Gen5Operand.Source(248)),
            Vop2(0, "VAddF16", 14, Gen5Operand.Source(248), Gen5Operand.Vector(8)),
            BufferAccess(0, "BufferStoreDwordx4", 4, offset: 16, dwords: 4, vectorData: 11, offsetEnabled: true, vectorAddress: 7),
        ]));
        const int rowBytes = 32;
        var rows = new byte[Lanes * rowBytes];
        for (var row = 0; row < cases.Length; row++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(rows.AsSpan(row * rowBytes), cases[row].A);
            BinaryPrimitives.WriteUInt32LittleEndian(rows.AsSpan(row * rowBytes + 4), cases[row].C);
        }

        using var pair = new KernelPair(fixture.Vulkan!, program, rows, preserveNan);
        pair.Dispatch(0, 1);
        var (integer, native) = pair.Read();
        var wrong = new List<string>();
        foreach (var (name, results) in new[] { ("integer", integer), ("native", native) })
        {
            for (var row = 0; row < cases.Length; row++)
            {
                var (a, c, fma, mul, add) = cases[row];
                ushort[] expected = [fma, fma, mul, add];
                for (var op = 0; op < 4; op++)
                {
                    var actual = BinaryPrimitives.ReadUInt32LittleEndian(results.AsSpan(row * rowBytes + 16 + op * 4));
                    if (actual != expected[op])
                        wrong.Add($"{name} (0x{a:X4}, 0x{c:X4}) result {op}: 0x{actual:X8}, expected 0x{expected[op]:X4}");
                }
            }
        }

        Assert.True(wrong.Count == 0, string.Join(Environment.NewLine, wrong));
    }

    // Every ordered pair of halves, 2^28 per part: a in the low half of v1 and b in the high half. The words are V_ADD_F16,
    // V_SUB_F16, V_MUL_F16 and V_MAX_F16 of (a, b) (VOP3, b through op_sel), then V_PK_ADD_F16, V_PK_MUL_F16, V_PK_MAX_F16 and
    // V_PK_MIN_F16 of the pairs (a, b) and (b, a). A part runs in dispatches of 512 groups (one of 4,096 groups outlasted the
    // Windows driver timeout of a laptop RTX 4070 and lost the device), 64 per kernel pair, as many as a runner has descriptor
    // sets. The 16 parts take several minutes on a desktop GPU, so they run only with SHARPEMU_TEST_EXHAUSTIVE_F16=1;
    // HalfArithmeticModifiersKeepTheirBits always runs.
    [Theory]
    [MemberData(nameof(Parts))]
    public void EveryHalfPairComputesAsTheFloatSequence(uint part)
    {
        if (Environment.GetEnvironmentVariable("SHARPEMU_TEST_EXHAUSTIVE_F16") != "1" || !Ready()) return;
        const uint groups = 512, count = groups * Lanes, words = 8, dispatches = 64;
        string[] names = ["V_ADD_F16", "V_SUB_F16", "V_MUL_F16", "V_MAX_F16", "V_PK_ADD_F16", "V_PK_MUL_F16", "V_PK_MAX_F16", "V_PK_MIN_F16"];
        var program = Kernel(words,
        [
            Vop2(0, "VLshlrevB32", 5, Operand(16), Gen5Operand.Vector(1)),
            Vop2(0, "VLshrrevB32", 6, Operand(16), Gen5Operand.Vector(1)),
            Vop2(0, "VOrB32", 4, Gen5Operand.Vector(5), Gen5Operand.Vector(6)),
            .. new[] { "VAddF16", "VSubF16", "VMulF16", "VMaxF16" }.Select((opcode, index) =>
                Vop3With(opcode, 10 + (uint)index, Modifiers(select: 2), Gen5Operand.Vector(1), Gen5Operand.Vector(1))),
            .. new[] { "VPkAddF16", "VPkMulF16", "VPkMaxF16", "VPkMinF16" }.Select((opcode, index) =>
                Mix(opcode, 14 + (uint)index, [Gen5Operand.Vector(1), Gen5Operand.Vector(4)], new Gen5Vop3pControl(0, 3, 0, 0, false))),
        ]);
        var unequal = new long[words];
        var differences = new List<string>();
        for (var chunk = 0u; chunk < (1u << 28) / (count * dispatches); chunk++)
        {
            using var pair = new KernelPair(fixture.Vulkan!, program, new byte[count * words * 4], preserveNan: true);
            for (var dispatch = 0u; dispatch < dispatches; dispatch++)
            {
                var first = (part << 28) + (chunk * dispatches + dispatch) * count;
                pair.Dispatch(first, groups);
                var (integer, native) = pair.Read();
                if (integer.AsSpan().SequenceEqual(native)) continue;
                for (var word = 0; word < integer.Length / 4; word++)
                {
                    var expected = BinaryPrimitives.ReadUInt32LittleEndian(integer.AsSpan(word * 4));
                    var actual = BinaryPrimitives.ReadUInt32LittleEndian(native.AsSpan(word * 4));
                    if (SameHalves(expected, actual)) continue;
                    var bits = first + (uint)(word / words);
                    if (unequal[word % words]++ == 0 || differences.Count < 12)
                        differences.Add($"{names[word % words]} (0x{bits & 0xFFFF:X4}, 0x{bits >> 16:X4}): f32 forms 0x{expected:X8}, f16 0x{actual:X8}");
                }
            }
        }

        Assert.True(differences.Count == 0, $"unequal results {string.Join(", ", unequal.Select((n, i) => $"{names[i]} {n}"))}:" +
            Environment.NewLine + string.Join(Environment.NewLine, differences));
    }

    // Every ordered triple (a, b, c) of the value set, one 256-byte row each: the inputs, then the f16 ops with abs, neg, clamp,
    // op_sel and output modifiers and inline and literal constants, and the packed ops with op_sel, op_sel_hi, neg_lo, neg_hi,
    // clamp and constants. Among them are the constants and modifiers that keep the f32 forms (NaN, omod). Without
    // SignedZeroInfNanPreserve for 32 bits the f32 forms may fold x + -x, x - x, x * -0, x + 0 and an operand's negated copy
    // (fast math), so those results depend on the code around them and are compared only with it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HalfArithmeticModifiersKeepTheirBits(bool preserveNan)
    {
        if (!Ready()) return;
        var a = Gen5Operand.Vector(8);
        var b = Gen5Operand.Vector(9);
        var c = Gen5Operand.Vector(10);
        var ab = Gen5Operand.Vector(30);
        var ca = Gen5Operand.Vector(31);
        var bc = Gen5Operand.Vector(32);
        Gen5Operand Literal(uint value) => new(Gen5OperandKind.LiteralConstant, value);
        Gen5Vop3pControl Packed(uint select = 0, uint selectHigh = 3, uint negateLow = 0, uint negateHigh = 0, bool clamp = false) =>
            new(select, selectHigh, negateLow, negateHigh, clamp);
        (string Name, Func<uint, Gen5ShaderInstruction> Emit)[] cases =
        [
            ("add a b", d => Vop2(0, "VAddF16", d, a, b)),
            ("subrev a b", d => Vop2(0, "VSubrevF16", d, a, b)),
            ("add -a |b|", d => Vop3With("VAddF16", d, Modifiers(absolute: 2, negate: 1), a, b)),
            ("sub |a| -b clamp", d => Vop3With("VSubF16", d, Modifiers(absolute: 1, negate: 2, clamp: true), a, b)),
            ("mul -a -b clamp", d => Vop3With("VMulF16", d, Modifiers(negate: 3, clamp: true), a, b)),
            ("mul b a to the high half", d => Vop3With("VMulF16", d, Modifiers(select: 11), ab, ca)),
            ("max -a |b|", d => Vop3With("VMaxF16", d, Modifiers(absolute: 2, negate: 1), a, b)),
            ("max -a -b clamp", d => Vop3With("VMaxF16", d, Modifiers(negate: 3, clamp: true), a, b)),
            ("max3 -a b |c|", d => Vop3With("VMax3F16", d, Modifiers(absolute: 4, negate: 1), a, b, c)),
            ("med3 |a| -b c clamp", d => Vop3With("VMed3F16", d, Modifiers(absolute: 1, negate: 2, clamp: true), a, b, c)),
            ("med3 b a -c", d => Vop3With("VMed3F16", d, Modifiers(negate: 4, select: 3), ab, ca, c)),
            ("add a 1.0", d => Vop3With("VAddF16", d, Modifiers(), a, Gen5Operand.Source(242))),
            ("mul a 1/(2 pi)", d => Vop3With("VMulF16", d, Modifiers(), a, Gen5Operand.Source(248))),
            ("mul -a -0.5", d => Vop3With("VMulF16", d, Modifiers(negate: 1), a, Gen5Operand.Source(241))),
            ("add 5 b", d => Vop3With("VAddF16", d, Modifiers(), Gen5Operand.Source(133), b)),
            ("sub a 0x3555", d => Vop3With("VSubF16", d, Modifiers(), a, Literal(0x3555))),
            ("max a NaN", d => Vop3With("VMaxF16", d, Modifiers(), a, Literal(0xFD55))),
            ("mul a -0", d => Vop3With("VMulF16", d, Modifiers(), a, Literal(0x8000))),
            ("add a -0", d => Vop3With("VAddF16", d, Modifiers(), a, Literal(0x8000))),
            ("mul a 1.0", d => Vop3With("VMulF16", d, Modifiers(), a, Gen5Operand.Source(242))),
            ("sub a b omod 2", d => Vop3With("VSubF16", d, Modifiers(outputModifier: 1), a, b)),
            ("max a b", d => Vop2(0, "VMaxF16", d, a, b)),
            ("mul c b", d => Vop2(0, "VMulF16", d, c, b)),
            ("max3 a b c clamp to the high half", d => Vop3With("VMax3F16", d, Modifiers(clamp: true, select: 8), a, b, c)),
            ("pk_add ab ca", d => Mix("VPkAddF16", d, [ab, ca], Packed())),
            ("pk_add bb cc", d => Mix("VPkAddF16", d, [ab, ca], Packed(select: 1, selectHigh: 1))),
            ("pk_mul -ab c-a", d => Mix("VPkMulF16", d, [ab, ca], Packed(negateLow: 1, negateHigh: 2))),
            ("pk_mul aa bb clamp", d => Mix("VPkMulF16", d, [ab, bc], Packed(selectHigh: 0, clamp: true))),
            ("pk_max -a-b -ca", d => Mix("VPkMaxF16", d, [ab, ca], Packed(negateLow: 3, negateHigh: 1))),
            ("pk_min ab cb", d => Mix("VPkMinF16", d, [ab, bc], Packed(select: 2, selectHigh: 1))),
            ("pk_max ca ab clamp", d => Mix("VPkMaxF16", d, [ca, ab], Packed(clamp: true))),
            ("pk_add ab 1.0", d => Mix("VPkAddF16", d, [ab, Gen5Operand.Source(242)], Packed())),
            ("pk_mul ab (0.5, -1)", d => Mix("VPkMulF16", d, [ab, Literal(0xBC00_3800)], Packed())),
            ("pk_min ab -1 (NaN halves)", d => Mix("VPkMinF16", d, [ab, Gen5Operand.Source(193)], Packed())),
            ("pk_add ab -ab", d => Mix("VPkAddF16", d, [ab, ab], Packed(negateLow: 2, negateHigh: 2))),
            ("pk_mul ac cb", d => Mix("VPkMulF16", d, [ca, bc], Packed(select: 3, selectHigh: 0))),
            ("pk_max ab -b-c", d => Mix("VPkMaxF16", d, [ab, bc], Packed(negateHigh: 3))),
            ("pk_min -ab ca clamp", d => Mix("VPkMinF16", d, [ab, ca], Packed(negateLow: 1, clamp: true))),
            ("add a -a", d => Vop3With("VAddF16", d, Modifiers(negate: 2), a, a)),
            ("sub a a", d => Vop2(0, "VSubF16", d, a, a)),
            ("subrev -a -a", d => Vop3With("VSubrevF16", d, Modifiers(negate: 3), a, a)),
            ("max a -a", d => Vop3With("VMaxF16", d, Modifiers(negate: 2), a, a)),
            ("pk_add -ab ab", d => Mix("VPkAddF16", d, [ab, ab], Packed(negateLow: 1, negateHigh: 1))),
            ("pk_mul ab -ab", d => Mix("VPkMulF16", d, [ab, ab], Packed(negateLow: 2, negateHigh: 2))),
            ("pk_add ab ab", d => Mix("VPkAddF16", d, [ab, ab], Packed())),
            ("pk_max ab -ab", d => Mix("VPkMaxF16", d, [ab, ab], Packed(negateLow: 2, negateHigh: 2))),
            ("sdwa add b.hi a to the high half", d => Vop2(0, "VAddF16", d, ab, a) with { Control = Sdwa(5, 5, 4) }),
            ("sdwa mul a.hi b.lo", d => Vop2(0, "VMulF16", d, ca, bc) with { Control = Sdwa(4, 5, 6) }),
            ("sdwa sub c a.hi to the high half", d => Vop2(0, "VSubF16", d, c, ca) with { Control = Sdwa(5, 6, 5) }),
            ("sdwa max b.hi c.lo", d => Vop2(0, "VMaxF16", d, bc, bc) with { Control = Sdwa(4, 6, 4) }),
            ("min a b", d => Vop2(0, "VMinF16", d, a, b)),
            ("min -a |b| clamp", d => Vop3With("VMinF16", d, Modifiers(absolute: 2, negate: 1, clamp: true), a, b)),
            ("min3 a b c", d => Vop3With("VMin3F16", d, Modifiers(), a, b, c)),
            ("min3 -a b.hi -c to the high half", d => Vop3With("VMin3F16", d, Modifiers(negate: 5, select: 10), a, bc, c)),
            ("sdwa min b.hi c.lo", d => Vop2(0, "VMinF16", d, bc, bc) with { Control = Sdwa(4, 6, 4) }),
            ("min a -a", d => Vop3With("VMinF16", d, Modifiers(negate: 2), a, a)),
            ("pk_min -ab -bc", d => Mix("VPkMinF16", d, [ab, bc], Packed(negateLow: 3, negateHigh: 3))),
        ];
        string[] fastMath = ["mul a -0", "add a -0", "pk_add ab 1.0", "add a -a", "sub a a", "subrev -a -a", "max a -a",
            "pk_add -ab ab", "pk_mul ab -ab", "pk_add ab ab", "pk_add ab -ab", "pk_max ab -ab"];
        Assert.All(fastMath, name => Assert.Contains(cases, test => test.Name == name));
        const uint first = 40;
        var results = (uint)cases.Length;
        var program = Program(Numbered(
        [
            Vop2(0, "VAddU32", 1, Gen5Operand.Scalar(8), Gen5Operand.Vector(0)),
            Vop2(0, "VLshlrevB32", 7, Operand(8), Gen5Operand.Vector(1)),
            BufferAccess(0, "BufferLoadDwordx3", 4, dwords: 3, vectorData: 8, offsetEnabled: true, vectorAddress: 7),
            Vop2(0, "VLshlrevB32", 30, Operand(16), b),
            Vop2(0, "VOrB32", 30, a, ab),
            Vop2(0, "VLshlrevB32", 31, Operand(16), a),
            Vop2(0, "VOrB32", 31, c, ca),
            Vop2(0, "VLshlrevB32", 32, Operand(16), c),
            Vop2(0, "VOrB32", 32, b, bc),
            .. Enumerable.Range((int)first, (int)(results + 3) / 4 * 4).Select(register => MoveVector(0, (uint)register, 0)),
            .. cases.Select((test, index) => test.Emit(first + (uint)index)),
            .. Enumerable.Range(0, (int)(results + 3) / 4).Select(store => BufferAccess(0, "BufferStoreDwordx4", 4,
                offset: 16 + store * 16, dwords: 4, vectorData: first + (uint)store * 4, offsetEnabled: true, vectorAddress: 7)),
        ]));
        const int rowBytes = 256;
        var count = Halves.Length * Halves.Length * Halves.Length;
        var rows = new byte[(count + (int)Lanes - 1) / (int)Lanes * (int)Lanes * rowBytes];
        var row = 0;
        foreach (var first16 in Halves)
        foreach (var second in Halves)
        foreach (var third in Halves)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(rows.AsSpan(row * rowBytes), first16);
            BinaryPrimitives.WriteUInt32LittleEndian(rows.AsSpan(row * rowBytes + 4), second);
            BinaryPrimitives.WriteUInt32LittleEndian(rows.AsSpan(row * rowBytes + 8), third);
            row++;
        }

        using var pair = new KernelPair(fixture.Vulkan!, program, rows, preserveNan);
        for (var start = 0u; start < rows.Length / rowBytes; start += Lanes)
        {
            pair.Dispatch(start, 1);
        }

        var (integer, native) = pair.Read();
        var unequal = new int[cases.Length];
        var differences = new List<string>();
        for (var index = 0; index < count; index++)
        {
            for (var result = 0; result < cases.Length; result++)
            {
                if (!preserveNan && fastMath.Contains(cases[result].Name)) continue;
                var offset = index * rowBytes + 16 + result * 4;
                var expected = BinaryPrimitives.ReadUInt32LittleEndian(integer.AsSpan(offset));
                var actual = BinaryPrimitives.ReadUInt32LittleEndian(native.AsSpan(offset));
                if (SameHalves(expected, actual) || unequal[result]++ >= 3) continue;
                differences.Add($"{cases[result].Name} ({Halves[index / (Halves.Length * Halves.Length)]:X4}, " +
                    $"{Halves[index / Halves.Length % Halves.Length]:X4}, {Halves[index % Halves.Length]:X4}): " +
                    $"f32 forms 0x{expected:X8}, f16 0x{actual:X8}");
            }
        }

        Assert.True(differences.Count == 0, string.Join(", ", unequal.Select((n, i) => (n, i)).Where(c => c.n > 0)
            .Select(c => $"{cases[c.i].Name}: {c.n}")) + Environment.NewLine + string.Join(Environment.NewLine, differences));
    }

    // The minimum and maximum of 2^20 pairs of halves spread over all of them, and of their negations: V_MIN_F16, V_MIN3_F16,
    // V_PK_MIN_F16 and V_PK_MAX_F16. Where the driver orders -0 below +0 no compare is left in the module.
    [Fact]
    public void HalfMinimumOrdersZerosAndDropsNan()
    {
        if (!Ready()) return;
        const uint groups = 512, count = groups * Lanes, words = 4;
        var value = Gen5Operand.Vector(6);
        using var pair = new KernelPair(fixture.Vulkan!, Kernel(words,
            Vop3(0, "VMulLoU32", 6, Gen5Operand.Vector(1), new Gen5Operand(Gen5OperandKind.LiteralConstant, 0x9E37_79B1)),
            Vop3With("VMinF16", 10, Modifiers(select: 2), value, value),
            Vop3With("VMin3F16", 11, Modifiers(negate: 2, select: 2), value, value, Gen5Operand.Source(242)),
            Mix("VPkMinF16", 12, [value, value], new Gen5Vop3pControl(2, 1, 1, 0, false)),
            Mix("VPkMaxF16", 13, [value, value], new Gen5Vop3pControl(2, 1, 0, 3, false))), new byte[count * words * 4], preserveNan: true);
        if (fixture.Vulkan!.OrdersFloat16Zeros) Assert.Equal(0, CountOpcode(pair.NativeSpirv, (ushort)SpirvOp.FOrdEqual));
        foreach (var first in new[] { 0u, 0x8000_0000u })
        {
            pair.Dispatch(first, groups);
            var (integer, native) = pair.Read();
            AssertSame(integer, native, word => $"row 0x{first + (uint)word / words:X8} result {word % words}");
        }
    }

    // A 16-bit result leaves the other half of its register as it was, bit for bit, whatever it holds: 2^19 patterns with all
    // 2^16 halves (NaN payloads and denormals among them) on each side, for VOP2, VOP3 op_sel and SDWA destinations.
    [Fact]
    public void HalfResultsKeepTheOtherHalf()
    {
        if (!Ready()) return;
        const uint groups = 512, count = groups * Lanes, words = 4;
        var value = Gen5Operand.Vector(6);
        var one = Gen5Operand.Vector(7);
        using var pair = new KernelPair(fixture.Vulkan!, Kernel(words,
        [
            Vop3(0, "VMulLoU32", 6, Gen5Operand.Vector(1), new Gen5Operand(Gen5OperandKind.LiteralConstant, 0x9E37_79B1)),
            Vop1(0, "VMovB32", 7, Gen5Operand.Source(242)),
            .. Enumerable.Range(10, 4).Select(register => Vop1(0, "VMovB32", (uint)register, value)),
            Vop2(0, "VAddF16", 10, one, value),
            Vop3With("VMulF16", 11, Modifiers(select: 8), one, value),
            Vop2(0, "VAddF16", 12, one, value) with { Control = Sdwa(5, 6, 5) },
            Vop2(0, "VMaxF16", 13, one, value) with { Control = Sdwa(4, 6, 5) },
        ]), new byte[count * words * 4], preserveNan: true);
        pair.Dispatch(0, groups);
        var (integer, native) = pair.Read();
        AssertSame(integer, native, word => $"row {word / words} result {word % words}");
        for (var row = 0u; row < count; row++)
        {
            var bits = row * 0x9E37_79B1u;
            for (var result = 0; result < words; result++)
            {
                var word = BinaryPrimitives.ReadUInt32LittleEndian(native.AsSpan((int)(row * words + result) * 4));
                var kept = result is 0 or 3 ? 0xFFFF_0000u : 0xFFFFu;
                Assert.True(((word ^ bits) & kept) == 0, $"0x{bits:X8} result {result}: 0x{word:X8}");
            }
        }
    }

    private static Gen5Vop3Control Modifiers(
        uint absolute = 0, uint negate = 0, uint outputModifier = 0, bool clamp = false, uint select = 0) =>
        new(absolute, negate, outputModifier, clamp, select, null);

    // SDWA word selects (WORD_0 4, WORD_1 5, DWORD 6) with the rest of the destination kept.
    private static Gen5SdwaControl Sdwa(uint destination, uint source0, uint source1) =>
        new(destination, 2, source0, source1, false, false, 0, 0, 0, false, null);

    private static Gen5ShaderInstruction Vop3With(string opcode, uint destination, Gen5Vop3Control control, params Gen5Operand[] sources) =>
        Vop3(0, opcode, destination, sources) with { Control = control };

    private bool Ready()
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan)) return false;
        if (vulkan.NativeFloat16Conversions) return true;
        Assert.False(GatePrerequisites.DeviceRequired, "The device lacks shaderFloat16 or the 16-bit float controls.");
        return false;
    }

    private static int CountOpcode(byte[] spirv, ushort opcode)
    {
        var count = 0;
        for (var offset = 20; offset < spirv.Length;)
        {
            var header = BinaryPrimitives.ReadUInt32LittleEndian(spirv.AsSpan(offset));
            if ((ushort)header == opcode) count++;
            offset += (int)(header >> 16) * 4;
        }

        return count;
    }

    private static Gen5ShaderInstruction Mix(string opcode, uint destination, Gen5Operand[] sources, Gen5Vop3pControl control) =>
        new(0, Gen5ShaderEncoding.Vop3p, opcode, [0u, 0u], sources, [Gen5Operand.Vector(destination)], control);

    // The instructions with consecutive addresses, then s_endpgm.
    private static Gen5ShaderInstruction[] Numbered(params Gen5ShaderInstruction[] body) =>
        [.. body.Append(EndProgram(0)).Select((instruction, index) => instruction with { Pc = (uint)index * 8 })];

    // v1 = s8 + the invocation's index in the dispatch (its work group in s9); the results v10.., cleared first, are stored as
    // `words` (1, 2, 4 or 8) consecutive dwords per invocation.
    private static Gen5ShaderProgram Kernel(uint words, params Gen5ShaderInstruction[] body)
    {
        var instructions = new List<Gen5ShaderInstruction>
        {
            Sop2(0, "SLshlB32", 10, Gen5Operand.Scalar(WorkGroupRegister), Operand(10)),
            Vop2(0, "VAddU32", 2, Gen5Operand.Scalar(10), Gen5Operand.Vector(0)),
            Vop2(0, "VAddU32", 1, Gen5Operand.Scalar(8), Gen5Operand.Vector(2)),
            Vop2(0, "VLshlrevB32", 3, Operand(2 + (uint)BitOperations.Log2(words)), Gen5Operand.Vector(2)),
        };
        instructions.AddRange(Enumerable.Range(10, (int)words).Select(register => MoveVector(0, (uint)register, 0)));
        instructions.AddRange(body);
        for (var word = 0u; word < words; word += 4)
        {
            var dwords = Math.Min(4, words - word);
            instructions.Add(BufferAccess(0, dwords == 1 ? "BufferStoreDword" : $"BufferStoreDwordx{dwords}", 4, offset: (int)word * 4,
                dwords: dwords, vectorData: 10 + word, offsetEnabled: true, vectorAddress: 3));
        }

        return Program(Numbered([.. instructions]));
    }

    private static bool IsHalfNan(uint bits) => (bits & 0x7FFF) > 0x7C00;

    // Both halves of two words are equal or both NaN.
    private static bool SameHalves(uint left, uint right) =>
        (((left ^ right) & 0xFFFF) == 0 || (IsHalfNan(left) && IsHalfNan(right))) &&
        ((left ^ right) >> 16 == 0 || (IsHalfNan(left >> 16) && IsHalfNan(right >> 16)));

    // The words hold halves, or an f32 where isFloat says so.
    private static void AssertSame(byte[] integer, byte[] native, Func<int, string> describe, Func<int, bool>? isFloat = null)
    {
        if (integer.AsSpan().SequenceEqual(native)) return;
        var differences = new List<string>();
        var count = 0;
        for (var word = 0; word < integer.Length / 4; word++)
        {
            var expected = BinaryPrimitives.ReadUInt32LittleEndian(integer.AsSpan(word * 4));
            var actual = BinaryPrimitives.ReadUInt32LittleEndian(native.AsSpan(word * 4));
            if (expected == actual) continue;
            if (isFloat?.Invoke(word) == true
                    ? float.IsNaN(BitConverter.UInt32BitsToSingle(expected)) && float.IsNaN(BitConverter.UInt32BitsToSingle(actual))
                    : SameHalves(expected, actual)) continue;
            if (count++ < 8) differences.Add($"{describe(word)}: integer conversions 0x{expected:X8}, native 0x{actual:X8}");
        }

        Assert.True(count == 0, $"{count} words differ, first:{Environment.NewLine}{string.Join(Environment.NewLine, differences)}");
    }

    // One kernel translated with the integer conversions and with the native ones, each with a copy of the buffer.
    private sealed class KernelPair : IDisposable
    {
        private readonly ImageTestHarness _harness;
        private readonly (LayoutComputeRunner Runner, GpuBuffer Buffer)[] _kernels;
        private readonly uint _size;

        // The module of the native kernel.
        public byte[] NativeSpirv { get; private set; } = [];

        // With flushMode both kernels are native and the second flushes 32-bit denormals by its mode.
        public KernelPair(HeadlessVulkan vulkan, Gen5ShaderProgram program, byte[] buffer, bool preserveNan, bool flushMode = false)
        {
            _harness = new ImageTestHarness(vulkan);
            _size = (uint)buffer.Length;
            _kernels = [.. new[] { false, true }.Select(second =>
            {
                var native = second || flushMode;
                var (plan, resources, layout) = Prepare(program, userDataCount: WorkGroupRegister);
                var request = new ShaderCompileRequest(plan, resources, layout)
                {
                    LocalSizeX = Lanes, WaveSize = 32, ShaderSignedZeroInfNanPreserveFloat32Supported = preserveNan,
                    ComputeSystemRegisters = new Gen5ComputeSystemRegisters(WorkGroupRegister, null, null, null),
                    NativeFloat16Conversions = native, SupportsFmaFloat16 = native && vulkan.SupportsFmaFloat16,
                    KeepsFloat16Denormals = vulkan.KeepsFloat16Denormals, OrdersFloat16Zeros = native && vulkan.OrdersFloat16Zeros,
                    FlushFloat32Denormals = second && flushMode,
                };
                Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
                Assert.Equal(native, DeclaresFloat16(shader.Spirv));
                if (native) NativeSpirv = shader.Spirv;
                var runner = new LayoutComputeRunner(_harness, request, shader.Spirv);
                return (runner, runner.CreateBuffer(buffer));
            })];
        }

        public void Dispatch(uint first, uint groups)
        {
            var registers = new uint[256];
            registers[6] = _size;
            registers[8] = first;
            foreach (var (runner, buffer) in _kernels)
            {
                _harness.Run(() => runner.Dispatch(registers,
                    new Dictionary<DescriptorBindingKind, GpuBuffer[]> { [DescriptorBindingKind.Buffers] = [buffer] }, groups));
            }
        }

        public (byte[] Integer, byte[] Native) Read()
        {
            var results = _kernels.Select(kernel => kernel.Runner.ReadBack(kernel.Buffer, 0, _size)).ToArray();
            _harness.AssertNoValidationMessages();
            return (results[0], results[1]);
        }

        public void Dispose()
        {
            foreach (var (runner, _) in _kernels) runner.Dispose();
            _harness.Dispose();
        }

        private static bool DeclaresFloat16(byte[] spirv)
        {
            for (var offset = 20; offset < spirv.Length;)
            {
                var header = BinaryPrimitives.ReadUInt32LittleEndian(spirv.AsSpan(offset));
                if ((header & 0xFFFF) == (uint)SpirvOp.Capability &&
                    BinaryPrimitives.ReadUInt32LittleEndian(spirv.AsSpan(offset + 4)) == (uint)SpirvCapability.Float16) return true;
                offset += (int)(header >> 16) * 4;
            }

            return false;
        }
    }
}
