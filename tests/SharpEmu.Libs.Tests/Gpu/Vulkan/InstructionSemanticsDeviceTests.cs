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
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.Libs.Tests.Gpu.Vulkan;

public sealed class InstructionSemanticsDeviceTests(HeadlessVulkanFixture fixture) : IClassFixture<HeadlessVulkanFixture>
{
    private readonly record struct Row(uint A, uint B, uint C, uint Expected);

    // Source the operands from guest user data so the driver cannot constant-fold the case.
    private void Check(uint[] body, IEnumerable<Row> cases, int nanWidth = 0, uint waveLanes = 1, bool nativeHalf = false, uint ulps = 0,
        bool preserveNan = false, bool preserveDenormals = false)
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan, shaderInt64: true)) return;
        if (nativeHalf && !vulkan.NativeFloat16Conversions)
        {
            Assert.False(GatePrerequisites.DeviceRequired, "The device lacks native half arithmetic.");
            return;
        }
        var program = DecodeHarness.Decode([
            0x7E160300, // save the lane index in v11
            0x7E020208, 0x7E040209, 0x7E06020A, 0x7E00020A, // v1=s8, v2=s9, v3=v0=s10
            .. body, 0x34161682, 0xE0701000, 0x8001000B, 0xBF810000, // store v0 at byte offset 4 * lane
        ]);
        var (plan, resources, layout) = Prepare(program, userDataCount: 16);
        var request = new ShaderCompileRequest(plan, resources, layout)
        {
            LocalSizeX = waveLanes, ThreadCountX = waveLanes, WaveSize = 32, NativeFloat16Conversions = nativeHalf,
            SupportsFmaFloat16 = nativeHalf && vulkan.SupportsFmaFloat16,
            ShaderSignedZeroInfNanPreserveFloat32Supported = preserveNan,
            PreserveFloat32Denormals = preserveDenormals,
        };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        using var harness = new ImageTestHarness(vulkan);
        using var runner = new LayoutComputeRunner(harness, request, shader.Spirv);
        var output = runner.CreateBuffer(waveLanes * 4);
        var buffers = new Dictionary<DescriptorBindingKind, GpuBuffer[]> { [DescriptorBindingKind.Buffers] = [output] };
        var registers = new uint[16];
        registers[6] = waveLanes * 4;
        foreach (var row in cases)
        {
            registers[8] = row.A;
            registers[9] = row.B;
            registers[10] = row.C;
            harness.Run(() => runner.Dispatch(registers, buffers, 1));
            var actual = BinaryPrimitives.ReadUInt32LittleEndian(runner.ReadBack(output, 0, 4));
            bool IsNan(uint word) => nanWidth switch
            {
                16 => (word & 0x7FFF) > 0x7C00,
                32 => (word & 0x7FFFFFFF) > 0x7F800000,
                _ => false,
            };
            bool nearby = ulps != 0 && ((actual ^ row.Expected) & 0x80000000) == 0 &&
                (actual & 0x7FFFFFFF) < 0x7F800000 && (row.Expected & 0x7FFFFFFF) < 0x7F800000 &&
                Math.Abs((long)actual - row.Expected) <= ulps;
            Assert.True(actual == row.Expected || nearby || IsNan(row.Expected) && IsNan(actual),
                $"({row.A:X8}, {row.B:X8}, {row.C:X8}) expected {row.Expected:X8}, got {actual:X8}");
        }
        harness.AssertNoValidationMessages();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PackedHalfNormalizedConversionSelectsAndRoundsBothSources(bool signed)
    {
        uint op = 0xD4000000 | (signed ? 0x312u : 0x313u) << 16;
        // Read the high half of v1 and the low half of v2. Other halves contain NaNs.
        uint[] body = [op | (1u << 11), 257u | (258u << 9)];
        ushort[] halves = [0, 1, 0x8000, 0x03FF, 0x3800, 0xB800, 0x3C00, 0xBC00, 0x3A9B, 0x7C00, 0x7E00];
        uint Code(ushort bits)
        {
            double x = (double)BitConverter.UInt16BitsToHalf(bits);
            return double.IsNaN(x) ? 0 : (uint)(int)Math.Round(Math.Clamp(x, signed ? -1 : 0, 1) * (signed ? 32767 : 65535)) & 0xFFFF;
        }
        Check(body, halves.Select((lo, i) =>
        {
            var hi = halves[halves.Length - 1 - i];
            return new Row(((uint)lo << 16) | 0x7E00, 0x7E000000u | hi, 0, Code(lo) | (Code(hi) << 16));
        }));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PackedNormalizedConversionRoundsOnce(bool signed)
    {
        var scale = signed ? 32767 : 65535;
        uint Code(float x) => float.IsNaN(x) ? 0 : (uint)(int)Math.Round((double)Math.Clamp(x, signed ? -1 : 0, 1) * scale) & 0xFFFF;
        var values = new List<float> { -1, -0f, 0, float.Epsilon, 0.5f, 1, float.PositiveInfinity, float.NaN };
        foreach (int code in new[] { 0, 1, 126, 127, 128, 254, 255, 32766 })
        {
            var threshold = (float)((code + 0.5) / scale);
            values.AddRange([MathF.BitDecrement(threshold), threshold, MathF.BitIncrement(threshold), -threshold]);
        }
        Check([0xD4000000 | ((signed ? 872u : 873u) << 16), 257u | (258u << 9)],
            values.Select((x, i) =>
            {
                var y = values[values.Count - i - 1];
                return new Row(BitConverter.SingleToUInt32Bits(x), BitConverter.SingleToUInt32Bits(y), 0, Code(x) | (Code(y) << 16));
            }));
    }

    [Fact]
    public void ThreadTraceImmediatePreservesShaderRegisters()
    {
        Check([0xBFA81234], [new(0, 0, 0xABCDEF12, 0xABCDEF12)]);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ScalarBitFieldLimitsWidthAndSetsCondition(bool signed, bool condition)
    {
        uint word = 0x80000008 | (signed ? 0x28u : 0x27u) << 23;
        uint[] result = condition ? [0x85028081, 0x7E000202] : [0x7E000200];
        uint Expect(uint value) => condition && value != 0 ? 1u : value;
        Row[] cases = [
            new(0xD2F90159, 0x0010001C, 0, Expect(signed ? 0xFFFFFFFD : 13)),
            new(0x80000000, 0x0004001F, 0, Expect(signed ? uint.MaxValue : 1)),
            new(0x80, 0x00040004, 0, Expect(signed ? 0xFFFFFFF8 : 8)),
            new(0x80000000, 0xFFA0FFE4, 0, Expect(signed ? 0xF8000000 : 0x08000000)),
            new(0xD2F90159, 0x007F001C, 0, Expect(signed ? 0xFFFFFFFD : 13)),
            new(0xF, 0x00400004, 0, 0), new(uint.MaxValue, 0xFF80FFE4, 0, 0),
        ];
        Check([word | 9u << 8, .. result], cases);
        foreach (var row in cases)
        {
            Check([word | 255u << 8, row.B, .. result], [row]);
        }
    }

    [Theory]
    [InlineData(5u)]
    [InlineData(0x8000u)]
    public void ScalarImmediateComparesUseTheOperandSignedness(uint immediate)
    {
        uint[] operands = [0, 4, 5, 6, 0x7FFF, 0x8000, 0xFFFF8000, uint.MaxValue, 0x80000000];
        for (uint op = 3; op <= 14; op++)
        {
            uint Expected(uint operand)
            {
                long left = op < 9 ? (int)operand : (long)operand;
                long right = op < 9 ? (short)immediate : (long)immediate;
                bool holds = ((op - 3) % 6) switch
                {
                    0 => left == right, 1 => left != right, 2 => left > right,
                    3 => left >= right, 4 => left < right, _ => left <= right,
                };
                return holds ? 1u : 0u;
            }
            Check([0xB0080000 | op << 23 | immediate, 0x85028081, 0x7E000202],
                operands.Select(x => new Row(x, 0, 0, Expected(x))));
        }
    }

    [Theory]
    [InlineData(0x152u, true, 0)]
    [InlineData(0x153u, false, 0)]
    [InlineData(0x155u, true, 2)]
    [InlineData(0x156u, false, 2)]
    [InlineData(0x158u, true, 1)]
    [InlineData(0x159u, false, 1)]
    public void IntegerTripleSelectsInGuestOrder(uint opcode, bool signed, int rank)
    {
        uint[] values = [0, 1, int.MaxValue, 0x80000000, uint.MaxValue];
        foreach (uint a in values)
        {
            Check(Ternary(opcode), from b in values from c in values
                select new Row(a, b, c, new[] { a, b, c }.OrderBy(x => signed ? (int)x : (long)x).ElementAt(rank)));
        }
    }

    [Fact]
    public void RoundToIntegerBreaksOnlyExactTiesUpward() =>
        Check([Unary(12)], [new(0x3EFFFFFF, 0, 0, 0), new(0x3F000000, 0, 0, 1),
            new(0xBFC00000, 0, 0, uint.MaxValue), new(0x4B000001, 0, 0, 8388609)]);

    [Fact]
    public void ReciprocalProductKeepsTheCeilingAtTheTileBoundary() =>
        // ceil(rcp(984) * 1968)
        Check([Unary(42), 0x10000500, 0x7E004500], [new(0x44760000, 0x44F60000, 0, 0x40000000)]);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReciprocalPreservesTheSignOfFlushedInputs(bool negative)
    {
        var sign = negative ? 0x8000_0000u : 0u;
        Check([Unary(0x2A)], [new(sign, 0, 0, sign | 0x7F80_0000),
            new(sign | 1, 0, 0, sign | 0x7F80_0000), new(sign | 0x007F_FFFF, 0, 0, sign | 0x7F80_0000),
            new(sign | 0x0080_0000, 0, 0, sign | 0x7E80_0000), new(sign | 0x7F80_0000, 0, 0, sign)]);
        if (fixture.Vulkan is not { ShaderDenormPreserveFloat32: true }) return;
        // The reciprocals of 2^126 and 2^127; the second is a denormal, also where it feeds a rounding.
        Check([Unary(0x2A)], [new(sign | 0x7E80_0000, 0, 0, sign | 0x0080_0000), new(sign | 0x7F00_0000, 0, 0, sign)], preserveDenormals: true);
        if (!negative) Check([Unary(0x2A), 0x7E004500], [new(0x7F00_0000, 0, 0, 0)], preserveDenormals: true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LogAndExpUseBaseTwoAndFlushSingleDenormals(bool logarithm)
    {
        Row[] rows = logarithm
            ? [new(0, 0, 0, 0xFF800000), new(0x80000000, 0, 0, 0xFF800000),
               new(1, 0, 0, 0xFF800000), new(0x807FFFFF, 0, 0, 0xFF800000),
               new(0xBF800000, 0, 0, 0x7FC00000), new(0xFF800000, 0, 0, 0x7FC00000),
               new(0x7F800000, 0, 0, 0x7F800000), new(0x3F000000, 0, 0, 0xBF800000),
               new(0x40800000, 0, 0, 0x40000000), new(0x7FC00001, 0, 0, 0x7FC00000)]
            : [new(0, 0, 0, 0x3F800000), new(0x807FFFFF, 0, 0, 0x3F800000),
               new(0xC2FC0000, 0, 0, 0x00800000), new(0xC2FE0000, 0, 0, 0),
               new(0xC3150000, 0, 0, 0), new(0xFF800000, 0, 0, 0),
               new(0x40000000, 0, 0, 0x40800000), new(0x7F800000, 0, 0, 0x7F800000),
               new(0x7FC00001, 0, 0, 0x7FC00000)];
        Check([Unary(logarithm ? 39u : 37u)], rows, nanWidth: 32);
        if (logarithm)
            Check([Unary(39)], [new(0xBF800000, 0, 0, 0xFFC00000), new(0xFF800000, 0, 0, 0xFFC00000)]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BaseTwoFunctionsFollowNormalInputsWithinOneUlp(bool logarithm)
    {
        float[] values = logarithm
            ? [1f / 3, 0.47f, 0.93f, MathF.BitDecrement(1), MathF.BitIncrement(1), 1.004f, 1.23f,
               1.9f, 3, 7, 127, 128, 255, 32767, 32768]
            : [-125.5f, -126f, -45.4f, -7.75f, -1.5f, -0.023f, 0.018f, 1.75f, 7.91f, 13.67f, 63.5f, 127.5f];
        Check([Unary(logarithm ? 39u : 37u)], values.Select(x => new Row(BitConverter.SingleToUInt32Bits(x), 0, 0,
            BitConverter.SingleToUInt32Bits((float)(logarithm ? Math.Log2(x) : Math.Pow(2, x))))), ulps: 1);
    }

    [Fact]
    public void LogarithmHandlesBothSidesOfTheReductionBoundary()
    {
        uint[] bits = [0x00800000, 0x3F2AAAAA, 0x3F2AAAAB, 0x3FAAAAAA, 0x3FAAAAAB, 0x7F7FFFFF];
        Check([Unary(39)], bits.Select(x => new Row(x, 0, 0,
            BitConverter.SingleToUInt32Bits((float)Math.Log2(BitConverter.UInt32BitsToSingle(x))))), ulps: 1);
        Check([Unary(39)], [new(0x007FFFFF, 0, 0, 0xFF800000), new(0x7F800001, 0, 0, 0xFFC00000)]);
    }

    [Fact]
    public void Log2StaysWithinOneUlpAcrossNormalExponentsAndMantissas()
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan, shaderInt64: true)) return;
        const uint lanes = 64, count = 65536;
        var program = Program(
            Sop2(0, "SLshlB32", 10, Gen5Operand.Scalar(9), Operand(6)),
            Vop2(4, "VAddU32", 1, Gen5Operand.Scalar(10), Gen5Operand.Vector(0)),
            Vop2(8, "VLshlrevB32", 2, Operand(2), Gen5Operand.Vector(1)),
            Vop2(12, "VMulLoU32", 3, Gen5Operand.Scalar(7), Gen5Operand.Vector(1)),
            Vop2(16, "VAddU32", 3, Gen5Operand.Scalar(8), Gen5Operand.Vector(3)),
            Vop1(20, "VLogF32", 3, Gen5Operand.Vector(3)),
            BufferAccess(24, "BufferStoreDword", 0, dwords: 1, vectorData: 3, offsetEnabled: true, vectorAddress: 2),
            EndProgram(32));
        var (plan, resources, layout) = Prepare(program, userDataCount: 9);
        var request = new ShaderCompileRequest(plan, resources, layout)
        {
            LocalSizeX = lanes, ThreadCountX = count, WaveSize = 32,
            ComputeSystemRegisters = new Gen5ComputeSystemRegisters(9, null, null, null),
        };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        using var harness = new ImageTestHarness(vulkan);
        using var runner = new LayoutComputeRunner(harness, request, shader.Spirv);
        var output = runner.CreateBuffer(count * 4);
        var bindings = new Dictionary<DescriptorBindingKind, GpuBuffer[]> { [DescriptorBindingKind.Buffers] = [output] };
        uint[] regs = [0, 0, count * 4, 0, 0, 0, 0, 0, 0];
        foreach (var (first, step) in new[] { (0x00800000u, 0x7E00u), (0x3F000000u, 127u),
                     (0x3F800000u, 127u), (0x40000000u, 127u), (0x3F7F8000u, 1u) })
        {
            regs[7] = step;
            regs[8] = first;
            harness.Run(() => runner.Dispatch(regs, bindings, count / lanes));
            var bytes = runner.ReadBack(output, 0, count * 4);
            for (int i = 0; i < count; i++)
            {
                uint input = first + (uint)i * step;
                uint expected = BitConverter.SingleToUInt32Bits((float)Math.Log2(BitConverter.UInt32BitsToSingle(input)));
                uint actual = BitConverter.ToUInt32(bytes, 4 * i);
                if (Math.Abs((long)expected - actual) > 1)
                    Assert.Fail($"log2(0x{input:X8}) expected 0x{expected:X8} ±1 ULP, received 0x{actual:X8}");
            }
        }
        harness.AssertNoValidationMessages();
    }

    [Fact]
    public void ExposureLogExpRoundTripPreservesHalfStepsAtExponentBoundaries()
    {
        var rows = from exponent in Enumerable.Range(-10, 15)
                   from mantissa in new[] { 0.99951171875f, 1f, 1.0009765625f }
                   let x = MathF.ScaleB(mantissa, exponent)
                   select new Row(BitConverter.SingleToUInt32Bits(x), 0, 0, BitConverter.HalfToUInt16Bits((Half)x));
        // Pack both halves of the result with round-to-zero; sample at half steps with a
        // quarter-half-ULP margin so the permitted log2/exp2 error cannot cross a code.
        var inputs = rows.Select(r => r with { A = r.A + 2048, Expected = r.Expected * 0x10001u });
        Check([Unary(0x27), 0x7E000100 | (0x25u << 9), 0x5E000100], inputs);
    }

    [Fact]
    public void RoundPackedHalfToNearestEven() =>
        Check([0x7E000280, 0x7E001501], [new(0x3F803000, 0, 0, 0x3C02), new(0x3F801000, 0, 0, 0x3C00)]);

    [Theory]
    [InlineData(0x1234FF80u, 0xFFFFFF80u)]
    [InlineData(0xFFFFFF7Fu, 127u)]
    public void ScalarSignExtendByte(uint value, uint expected) =>
        Check([0xBE821908, 0x7E000202], [new(value, 0, 0, expected)]);

    [Fact]
    public void ScalarBitFieldMask64KeepsTheCondition()
    {
        // s_cmp_eq_u32 s8, 1; s_bfm_b64 s[12:13], 12, 44; s_cselect_b32 s2, 1, 0
        Check([0xBF068108, 0x928CAC8C, 0x85028081, 0x7E000202], [new(0, 0, 0, 0), new(1, 0, 0, 1)]);
    }

    [Fact]
    public void ScalarWholeQuadMask64SetsTheCondition()
    {
        // s_cmp_eq_u32 s10, 1; s_wqm_b64 s[12:13], s[8:9]; s_cselect_b32 s2, 1, 0
        Check([0xBF06810A, 0xBE8C0A08, 0x85028081, 0x7E000202],
            [new(0, 0, 1, 0), new(1, 0, 0, 1), new(0, 0x100, 0, 1)]);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public void ScalarShiftAddSetsTheCarry(int shift)
    {
        // s_lshlN_add_u32 s12, s8, s9; s_cselect_b32 s2, 1, 0
        uint[] values = [0, 1, 0x0FFFFFFF, 0x7FFFFFFF, 0x80000000, uint.MaxValue];
        Check([0x970C0908 + ((uint)(shift - 1) << 23), 0x85028081, 0x7E000202], from a in values from b in values
            select new Row(a, b, 0, ((ulong)a << shift) + b > uint.MaxValue ? 1u : 0u));
    }

    [Fact]
    public void IntegerInlineConstantsAreBitsInFloatOperands()
    {
        var nativeHalf = fixture.Vulkan?.NativeFloat16Conversions == true;
        // v_max_f32 v0, 17, v1; v_add_f16 v0, 17, v1; v_cmp_nlt_f16 vcc, v1, 17; v_cndmask_b32 v0, 0, 1, vcc
        Check([0x20000291], [new(0x3F800000, 0, 0, 0x3F800000)], nativeHalf: nativeHalf, preserveNan: nativeHalf);
        Check([0x7E000280, 0x64000291], [new(0, 0, 0, 0x11), new(0x3C00, 0, 0, 0x3C00)], nativeHalf: nativeHalf, preserveNan: nativeHalf);
        Check([0xD4EE006A, 0x00012301, 0xD5010000, 0x01A90280], [new(0x10, 0, 0, 0), new(0x3C00, 0, 0, 1)],
            nativeHalf: nativeHalf, preserveNan: nativeHalf);
    }

    [Fact]
    public void HalfToFloatReadsConstantsModifiersAndTheHighHalf()
    {
        const uint halves = 0xC0003C00; // -2 and 1
        Check([0x7E0016F2], [new(0, 0, 0, 0x3F800000)]); // v_cvt_f32_f16 v0, 1.0
        Check([0x7E001691], [new(0, 0, 0, 0x35880000)]); // v_cvt_f32_f16 v0, 17
        Check([0xD58B0800, 0x00000101], [new(halves, 0, 0, 0xC0000000)]); // v1.h
        Check([0xD58B0900, 0x00000101], [new(halves, 0, 0, 0x40000000)]); // |v1.h|
        Check([0xD58B0000, 0x20000101], [new(halves, 0, 0, 0xBF800000)]); // -v1.l
    }

    [Fact]
    public void CubeMajorAxisKeepsItsSign()
    {
        static uint Bits(float value) => BitConverter.SingleToUInt32Bits(value);
        Check(Ternary(0x147), [new(Bits(-3), Bits(1), Bits(2), Bits(-6)), new(Bits(3), Bits(1), Bits(2), Bits(6)),
            new(Bits(1), Bits(-5), Bits(2), Bits(-10)), new(Bits(1), Bits(2), Bits(-2), Bits(-4)), new(Bits(-2), Bits(2), Bits(1), Bits(4))]);
        // Beside a NaN neither y nor z is the largest.
        Check(Ternary(0x147), [new(Bits(1), 0x7FC0_0000, Bits(-2), Bits(2))], preserveNan: true);
    }

    [Fact]
    public void ScalarConditionalMovePreservesTheOldWordOnFalse()
    {
        Check([0xBF068108, 0xBE8A0509, 0x7E00020A],
            [new(0, 0x1010, 0x2020, 0x2020), new(1, 0x1010, 0x2020, 0x1010)]);
    }

    [Fact]
    public void HalfPackTruncatesBothSignsBelowTheSmallestNormal()
    {
        float[] units = [0, 0.75f, 1, 1.75f, 2.875f, 255.75f, 511.75f, 1023.75f, 1024];
        var rows = units.Select(x =>
        {
            var bits = BitConverter.SingleToUInt32Bits(MathF.ScaleB(x, -24));
            uint code = (uint)x;
            return new Row(bits, bits | 0x80000000u, 0, code | ((code | 0x8000u) << 16));
        });
        Check([0x5E000501], rows); // v_cvt_pkrtz_f16_f32 v0, v1, v2
    }

    private static uint Unary(uint opcode) => 0x7E000101 | opcode << 9;
    private static uint[] Ternary(uint opcode) => [0xD4000000 | opcode << 16, 257 | (258u << 9) | (259u << 18)];

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void FractionIsBelowOneAndPreservesNan(bool half, bool preserveNan)
    {
        uint[] inputs = half
            ? [0x8C00, 0x8E00, 0x8400, 0x8001, 0x9000, 0x9400, 0, 0x3400, 0xB400, 0x4300, 0x3C00, 0x7E00, 0x7C00, 0xFC00]
            : [0xB22BCC77, 0xB3000000, 0xB3800000, 0, 0x80000000, 0x3E800000, 0x40700000, 0xBE800000, 0xC0500000, 0x3F800000, 0xBF800000, 0x7FC00000, 0x7F800000, 0xFF800000];
        uint Fraction(uint bits)
        {
            var x = half ? (double)BitConverter.UInt16BitsToHalf((ushort)bits) : BitConverter.UInt32BitsToSingle(bits);
            var f = x - Math.Floor(x);
            return half ? BitConverter.HalfToUInt16Bits((Half)Math.Min(f, 2047d / 2048))
                : BitConverter.SingleToUInt32Bits((float)Math.Min(f, 1d - Math.ScaleB(1d, -24)));
        }
        Check([Unary(half ? 95u : 32u)], inputs.Select(x => new Row(x, 0, 0, Fraction(x))), half ? 16 : 32, preserveNan: preserveNan);
    }

    [Fact]
    public void FractionOfASquaredFractionKeepsTheFirstClampAndPropagatesNan()
    {
        Check([Unary(32) | (1u << 17), 0x10020301, Unary(32)], [
            new(0xB22BCC77, 0, 0, 0x3F7FFFFE), new(0x80000000, 0, 0, 0),
            new(0x7FC00000, 0, 0, 0x7FC00000), new(0x7F800000, 0, 0, 0x7FC00000)
        ], nanWidth: 32, preserveNan: true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void VectorBitFieldStopsAtBit31(bool signed)
    {
        Check(Ternary(signed ? 0x149u : 0x148u), [
            new(0xD2F90159, 28, 16, signed ? 0xFFFFFFFD : 13), new(0x80000000, 31, 4, signed ? uint.MaxValue : 1),
            new(0x70000000, 28, 8, 7), new(0x80, 4, 4, signed ? 0xFFFFFFF8 : 8), new(0x70, 4, 4, 7),
            new(uint.MaxValue, 4, 0, 0), new(0x80000000, 4, 31, signed ? 0xF8000000 : 0x08000000), new(uint.MaxValue, 0, 32, 0),
        ]);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void TrigonometryReducesTurnsAndReturnsExactQuadrantZeros(bool half, bool cosine)
    {
        uint Bits(float x) => half ? BitConverter.HalfToUInt16Bits((Half)x) : BitConverter.SingleToUInt32Bits(x);
        float[] turns = [-0f, 0, 0.25f, -0.25f, 0.5f, -0.5f, 0.75f, -0.75f, 3, -7, half ? 256.25f : 1048576.25f, half ? 65504 : float.MaxValue, float.PositiveInfinity, float.NegativeInfinity, float.NaN];
        float[] expected = cosine ? [1, 1, 0, 0, -1, -1, 0, 0, 1, 1, 0, 1, float.NaN, float.NaN, float.NaN]
            : [-0f, 0, 1, -1, 0, 0, -1, 1, 0, 0, 1, 0, float.NaN, float.NaN, float.NaN];
        var op = half ? (cosine ? 97u : 96u) : (cosine ? 54u : 53u);
        Check([Unary(op)], turns.Select((x, i) => new Row(Bits(x), 0, 0, Bits(expected[i]))), half ? 16 : 32);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FmacUsesTheModifiedAccumulator(bool absolute)
    {
        (uint A, uint B, uint C)[] inputs =
        [
            (0x3F800000, 0x40000000, 0x3F800000),
            (0x3F800000, 0x40000000, 0xBF800000),
            (0x40000000, 0x40400000, 0xC0C00000),
            (0x40000000, 0xC0400000, 0xC0C00000),
            (0x00000000, 0xBF800000, 0x00000000),
            (0x00000000, 0xBF800000, 0x80000000),
            (0x3F800000, 0x3F800000, 0x7F800000),
            (0x3F800000, 0x3F800000, 0xFF800000),
            (0x7F800000, 0x3F800000, 0xFF800000),
            (0x3F800000, 0x3F800000, 0x7FC00001),
            (0x3F800000, 0x3F800000, 0xFFA00000),
            (0x3F800000, 0x3F800000, 0x00000001),
            (0x00800000, 0x3F800000, 0x80800001),
            (0x40400000, 0x3EAAAAAB, 0xBF800000),
            (0x7F7FFFFF, 0x40000000, 0xFF7FFFFF),
            (0xBF800000, 0x40000000, 0x40000000),
        ];
        uint[] body = [0xD52B0000 | (absolute ? 0x400u : 0), 257 | (258u << 9) | (absolute ? 0 : 0x80000000)];
        float Value(uint word) => BitConverter.UInt32BitsToSingle(word);
        Check(body, inputs.Select(x => new Row(x.A, x.B, x.C, BitConverter.SingleToUInt32Bits(
            MathF.FusedMultiplyAdd(Value(x.A), Value(x.B), absolute ? MathF.Abs(Value(x.C)) : -Value(x.C))))), 32);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LegacyMultiplyAddRoundsOnceAndFlushesInputs(bool accumulate)
    {
        uint[] body = accumulate ? [0x0C000501] : Ternary(0x140);
        Check(body, [new(0x3F800001, 0x3F7FFFFE, 0xBF800000, 0xA8800000), new(1, 0x3F800000, 0, 0),
            new(1, 0x7F800000, 0x3F800000, 0x3F800000), new(0, 0xFF800000, 0x3F800000, 0x3F800000),
            new(0, 0x7FC00000, 0x80000001, 0)]);
    }

    [Fact]
    public void LegacyProductTreatsZeroAndSubnormalFactorsAsPositiveZero() =>
        Check([0x0E000501], [new(1, 0x7F800000, 0, 0), new(0x80000001, 0xFFC00000, 0, 0),
            new(0xFF800000, 0x807FFFFF, 0, 0), new(0x80000000, 0xBF800000, 0, 0),
            new(0xC0000000, 0x40400000, 0, 0xC0C00000)]);


    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HalfNormalizedConversionRoundsTheExactProduct(bool signed)
    {
        ushort[] values = [0, 0x8000, 1, 0x8001, 0x03FF, 0x0400, 0x3800, 0xB800, 0x3801, 0xB801,
            0x37FF, 0x3BFF, 0xBBFF, 0x3C00, 0xBC00, 0x3C01, 0x7BFF, 0x7C00, 0xFC00, 0x7E00, 0xFE00,
            0x7C01, 0x3A9B, 0xBA9B, 0x2E66, 0x1400];
        uint Expected(ushort bits)
        {
            var x = (double)BitConverter.UInt16BitsToHalf(bits);
            if (double.IsNaN(x)) return 0;
            var scaled = Math.Clamp(x, signed ? -1 : 0, 1) * (signed ? 32767 : 65535);
            return (uint)(int)Math.Round(scaled, MidpointRounding.ToEven) & 0xFFFF;
        }
        Check([Unary(signed ? 99u : 100u)], values.Select(x => new Row(x, 0, 0, Expected(x))));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HalfClassTestsTheSelectedBitsWithoutQuietingNan(bool high)
    {
        uint[] examples = [0x7C01, 0xFE00, 0xFC00, 0xBC00, 0x8001, 0x8000, 0, 1, 0x3C00, 0x7C00];
        var rows = new List<Row>();
        for (var i = 0; i < examples.Length; ++i)
        {
            var value = high ? ((examples[i] ^ 0x8000) << 16) | 0xFFFF : examples[i];
            rows.Add(new(value, 1u << i, 0, 1));
            rows.Add(new(value, 0x3FFu ^ (1u << i), 0, 0));
        }
        // Compare into s0:s1, then use the mask to select zero or one.
        Check([0xD48F0000 | (high ? 0x800u : 0), 257 | (258u << 9) | (high ? 0x20000000u : 0),
            0xD5010000, 128 | (129u << 9)], rows);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SwapReadsBothRegistersBeforeOverwritingEither(bool readSource)
    {
        uint[] body = readSource ? [Unary(101), 0x7E000301] : [Unary(101)];
        Check(body, [new(0x13579BDF, 0, 0x2468ACE0, readSource ? 0x2468ACE0 : 0x13579BDFu)]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void XnorComplementsTheBitwiseDifference(bool extended)
    {
        uint[] body = extended ? Ternary(0x11E) : [0x3C000501];
        Check(body, [new(0xCAFEFEED, 0x12345678, 0, ~(0xCAFEFEEDu ^ 0x12345678))]);
    }

    [Theory]
    [InlineData(0x11u, 0x80008000u, false)]
    [InlineData(0x12u, 0u, false)]
    [InlineData(0x11u, 0x80008000u, true)]
    [InlineData(0x12u, 0u, true)]
    public void PackedHalfMinMaxOrdersBothZeros(uint op, uint expected, bool nativeHalf) =>
        Check([0xCC004000 | op << 16, 0x18000000 | 257 | 258u << 9],
            [new(0x80000000, 0x00008000, 0, expected), new(0x00008000, 0x80000000, 0, expected)], nativeHalf: nativeHalf);

    [Theory]
    [InlineData(0x10Fu, true)]
    [InlineData(0x110u, false)]
    [InlineData(0x151u, true)]
    [InlineData(0x154u, false)]
    public void FloatMinMaxOrdersBothZeros(uint op, bool minimum)
    {
        var expected = minimum ? 0x80000000u : 0;
        Check(Ternary(op), [new(0x80000000, 0, 0, expected), new(0, 0x80000000, 0, expected),
            new(0x80000000, 0x80000000, 0x80000000, 0x80000000), new(0, 0, 0, 0)]);
    }

    [Theory]
    [InlineData(0xCC0F4000u, 0x1A0202F8u, 0x00003118u)]
    [InlineData(0xCC0F4000u, 0x120202F8u, 0x31183118u)]
    [InlineData(0xCC0A4000u, 0x1A0202F8u, 0x3E22F983u)]
    public void PackedInlineConstantUsesTheOperandType(uint first, uint second, uint expected) =>
        Check([first, second], [new(0, 0, 0, expected)]);

    [Fact]
    public void DoubleToSingleRoundsHalfwayValuesToEven()
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan, shaderFloat64: true)) return;
        ulong[] words = [0, 0x8000000000000000, 1, 0x7FF0000000000000, 0xFFF0000000000000, 0x7FF123456789ABCD,
            0x3FF0000010000000, 0x3FF0000010000001, 0x3FF000000FFFFFFF, 0x380FFFFFE0000000, 0x3690000000000000];
        Check([Unary(15)], words.Select(x => new Row((uint)x, (uint)(x >> 32), 0,
            BitConverter.SingleToUInt32Bits((float)BitConverter.UInt64BitsToDouble(x)))), 32);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LessOrGreaterIsFalseForUnorderedOperands(bool half)
    {
        uint Bits(float x) => half ? 0x12340000u | BitConverter.HalfToUInt16Bits((Half)x) : BitConverter.SingleToUInt32Bits(x);
        uint nan = half ? 0x56787C01u : 0x7F800001;
        Check([half ? 0xD4CD0000u : 0xD4050000u, 257 | (258u << 9), 0xD5010000, 128 | (129u << 9)], [
            new(Bits(1), Bits(2), 0, 1), new(Bits(2), Bits(1), 0, 1), new(nan, Bits(1), 0, 0), new(Bits(1), nan, 0, 0),
            new(nan, nan, 0, 0), new(Bits(-0f), Bits(0), 0, 0), new(Bits(float.PositiveInfinity), Bits(float.PositiveInfinity), 0, 0),
            new(Bits(float.PositiveInfinity), Bits(float.NegativeInfinity), 0, 1)]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HalfIntegerConversionSaturatesToTheDestinationWidth(bool signed)
    {
        ushort[] inputs = [0, 0x8000, 1, 0x7BFF, 0xFBFF, 0x7800, 0xF800, 0x7C00, 0xFC00, 0x7E00, 0x7C01, 0x3E00, 0xBE00];
        uint Expected(ushort bits)
        {
            var x = (float)BitConverter.UInt16BitsToHalf(bits);
            return float.IsNaN(x) ? 0u : (uint)(int)Math.Clamp(x, signed ? -32768 : 0, signed ? 32767 : 65535) & 65535;
        }
        Check([Unary(signed ? 83u : 82u)], inputs.Select(x => new Row(x, 0, 0, Expected(x))));
    }

    [Fact]
    public void GeneralRegisterWithoutAnEntryValueStartsAtZero() =>
        Check([0x7E00024F], [new(0, 0, 0, 0)]); // v_mov_b32 v0, s79


    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CarryInstructionsExposeTheirOutgoingCondition(bool subtract)
    {
        // s0 = s8 +/- 1 sets the incoming carry/borrow. s1 = s9 +/- s10 +/- SCC.
        Check([subtract ? 0x80808108u : 0x80008108u, subtract ? 0x82810A09u : 0x82010A09u,
            0x85028081, 0x7E000202], [new(0, 0, 0, subtract ? 1u : 0),
            new(uint.MaxValue, uint.MaxValue, 0, subtract ? 0 : 1u), new(1, 1, uint.MaxValue, 1)]);
    }

    [Fact]
    public void ScalarMaskOrNumberAtAJoinCanBeReadAsData()
    {
        // Form a 24-lane mask, replace it with a scalar number along one edge, then AND and OR at the join.
        Check([0x7D881698, 0x87007E6A, 0xBF068008, 0xBF850001, 0x81008109,
            0x8701FF00, 0x00FF00FF, 0x88010A01, 0x7E000201], [
            new(0, 0x12345678, 0x01000000, 0x01FF00FF), new(1, 0x12345678, 0x01000000, 0x01340079)], waveLanes: 32);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MedianSelectsTheSmallerNumberForEachNanPosition(bool half)
    {
        uint nan = half ? 0x7E00u : 0x7FC00000u;
        uint small = half ? 0x4000u : 0x40000000u;
        uint large = half ? 0x4400u : 0x40800000u;
        Check(Ternary(half ? 0x357u : 0x157u),
            [new(nan, large, small, small), new(large, nan, small, small), new(small, large, nan, small),
             new(nan, large, nan, large), new(nan, nan, nan, nan)], nanWidth: half ? 16 : 32);
    }

    [Theory]
    [InlineData(0x0Cu, false, false)]
    [InlineData(0x0Du, false, true)]
    [InlineData(0x0Eu, true, false)]
    [InlineData(0x0Fu, true, true)]
    public void ScalarBitCompareMasksTheIndex(uint opcode, bool wide, bool set)
    {
        uint Expected(bool bit) => bit == set ? 1u : 0u;
        Check([0xBF000A08 | opcode << 16, 0x85028081, 0x7E000202],
            [new(1, 0, 64, Expected(true)), new(0, 0x80000000, 63, Expected(wide)),
             new(0, 1, 32, Expected(wide)), new(2, 0, 1, Expected(true))]);
    }
}
