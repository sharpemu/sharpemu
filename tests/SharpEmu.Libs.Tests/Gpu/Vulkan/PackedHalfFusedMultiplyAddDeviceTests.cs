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

// The f16 fused multiply-adds (V_PK_FMA_F16 with its op_sel, negate and clamp modifiers, V_PK_FMAC_F16 and V_FMA_F16) over
// every ordered triple of a value set, against a reference that rounds the exact result once: the operands are integers in
// units of 2^-24, so a * b + c is an integer in units of 2^-48, rounded to nearest even at the f16 grid. A NaN result
// matches any NaN.
public sealed class PackedHalfFusedMultiplyAddDeviceTests(HeadlessVulkanFixture fixture) : IClassFixture<HeadlessVulkanFixture>
{
    private const uint Lanes = 1024;
    private const uint WorkGroupRegister = 9;
    private const int RowBytes = 64;

    private static readonly ushort[] Halves =
    [
        0x0000, 0x8000, 0x0001, 0x8001, 0x0002, 0x03FF, 0x83FF, 0x0400, 0x8400, 0x0401,
        0x1400, 0x2E66, 0x3555, 0xB555, 0x3800, 0x3BFF, 0x3C00, 0xBC00, 0x3C01, 0x4000,
        0x4200, 0x4900, 0x5640, 0x5BFF, 0x6BFF, 0x77FF, 0x7800, 0x7BFE, 0x7BFF, 0xFBFF,
        0x7C00, 0xFC00, 0x7E00, 0x0C00, 0x8C01, 0x1001, 0x9002, 0x0200, 0x8200, 0x13FF,
    ];

    // Every ordered triple of the value set: signed zeros, subnormals, the normal range edges, Inf and NaN.
    [Fact]
    public void FusedMultiplyAddsOfEdgeValuesRoundOnce() =>
        Check([.. from a in Halves from b in Halves from c in Halves select (a, b, c)]);

    // 2^20 triples of random halves.
    [Fact]
    public void FusedMultiplyAddsOfRandomValuesRoundOnce()
    {
        var random = new System.Random(0x5EED);
        Check([.. Enumerable.Range(0, 1 << 20).Select(_ =>
            ((ushort)random.Next(0x10000), (ushort)random.Next(0x10000), (ushort)random.Next(0x10000)))]);
    }

    private void Check((ushort A, ushort B, ushort C)[] triples)
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan)) return;

        // v1 = the invocation's row (its work group in s9); v8, v9, v10 = a, b, c; v20 = (a, b), v21 = (b, c), v22 = (c, a) as (low, high) halves.
        var program = Program(Numbered(
        [
            Sop2(0, "SLshlB32", 10, Gen5Operand.Scalar(WorkGroupRegister), Operand(10)),
            Vop2(0, "VAddU32", 1, Gen5Operand.Scalar(10), Gen5Operand.Vector(0)),
            Vop2(0, "VLshlrevB32", 7, Operand(6), Gen5Operand.Vector(1)),
            BufferAccess(0, "BufferLoadDwordx3", 4, dwords: 3, vectorData: 8, offsetEnabled: true, vectorAddress: 7),
            Vop2(0, "VLshlrevB32", 20, Operand(16), Gen5Operand.Vector(9)),
            Vop2(0, "VOrB32", 20, Gen5Operand.Vector(8), Gen5Operand.Vector(20)),
            Vop2(0, "VLshlrevB32", 21, Operand(16), Gen5Operand.Vector(10)),
            Vop2(0, "VOrB32", 21, Gen5Operand.Vector(9), Gen5Operand.Vector(21)),
            Vop2(0, "VLshlrevB32", 22, Operand(16), Gen5Operand.Vector(8)),
            Vop2(0, "VOrB32", 22, Gen5Operand.Vector(10), Gen5Operand.Vector(22)),
            .. Enumerable.Range(11, 5).Select(register => MoveVector(0, (uint)register, 0)),
            Pk(11, new Gen5Vop3pControl(0, 7, 0, 0, false)),
            Pk(12, new Gen5Vop3pControl(7, 0, 5, 2, false)),
            Pk(13, new Gen5Vop3pControl(0, 7, 0, 0, true)),
            Vop1(0, "VMovB32", 14, Gen5Operand.Vector(22)),
            Vop2(0, "VPkFmacF16", 14, Gen5Operand.Vector(20), Gen5Operand.Vector(21)),
            Vop3(0, "VFmaF16", 15, Gen5Operand.Vector(8), Gen5Operand.Vector(9), Gen5Operand.Vector(10)),
            BufferAccess(0, "BufferStoreDwordx4", 4, offset: 12, dwords: 4, vectorData: 11, offsetEnabled: true, vectorAddress: 7),
            BufferAccess(0, "BufferStoreDword", 4, offset: 28, vectorData: 15, offsetEnabled: true, vectorAddress: 7),
        ]));

        var rows = new byte[(triples.Length + (int)Lanes - 1) / (int)Lanes * (int)Lanes * RowBytes];
        var row = 0;
        foreach (var (a, b, c) in triples)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(rows.AsSpan(row * RowBytes), a);
            BinaryPrimitives.WriteUInt32LittleEndian(rows.AsSpan(row * RowBytes + 4), b);
            BinaryPrimitives.WriteUInt32LittleEndian(rows.AsSpan(row * RowBytes + 8), c);
            row++;
        }

        var result = Run(vulkan!, program, rows);
        var failures = new List<string>();
        var wrong = 0;
        row = 0;
        foreach (var (a, b, c) in triples)
        {
            var offset = row * RowBytes + 12;
            uint Word(int index) => BinaryPrimitives.ReadUInt32LittleEndian(result.AsSpan(offset + index * 4));
            static ushort Neg(ushort value) => (ushort)(value ^ 0x8000);
            void Check(string name, uint actual, ushort expected)
            {
                if (Same(actual, expected)) return;
                if (wrong++ < 12) failures.Add($"{name} ({a:X4}, {b:X4}, {c:X4}): 0x{actual:X4}, expected 0x{expected:X4}");
            }

            Check("pk lo", Word(0) & 0xFFFF, Fma(a, b, c));
            Check("pk hi", Word(0) >> 16, Fma(b, c, a));
            Check("pk op_sel neg lo", Word(1) & 0xFFFF, Fma(Neg(b), c, Neg(a)));
            Check("pk op_sel neg hi", Word(1) >> 16, Fma(a, Neg(b), c));
            Check("pk clamp lo", Word(2) & 0xFFFF, Clamp(Fma(a, b, c)));
            Check("pk clamp hi", Word(2) >> 16, Clamp(Fma(b, c, a)));
            Check("pkfmac lo", Word(3) & 0xFFFF, Fma(a, b, c));
            Check("pkfmac hi", Word(3) >> 16, Fma(b, c, a));
            Check("fma", Word(4) & 0xFFFF, Fma(a, b, c));
            row++;
        }

        Assert.True(wrong == 0, $"{wrong} results differ:{Environment.NewLine}{string.Join(Environment.NewLine, failures)}");
    }

    private static Gen5ShaderInstruction Pk(uint destination, Gen5Vop3pControl control) =>
        new(0, Gen5ShaderEncoding.Vop3p, "VPkFmaF16", [0u, 0u],
            [Gen5Operand.Vector(20), Gen5Operand.Vector(21), Gen5Operand.Vector(22)], [Gen5Operand.Vector(destination)], control);

    private static Gen5ShaderInstruction[] Numbered(params Gen5ShaderInstruction[] body) =>
        [.. body.Append(EndProgram(0)).Select((instruction, index) => instruction with { Pc = (uint)index * 8 })];

    private static bool Same(uint actual, ushort expected) =>
        IsNan(expected) ? IsNan((ushort)actual) : actual == expected;

    private static bool IsNan(ushort half) => (half & 0x7FFF) > 0x7C00;

    // The clamp modifier: NaN and every value up to zero (-0 included) become +0, values above one become one.
    private static ushort Clamp(ushort half) =>
        IsNan(half) || (half & 0x8000) != 0 ? (ushort)0 : half > 0x3C00 ? (ushort)0x3C00 : half;

    // a * b + c rounded once to nearest even.
    private static ushort Fma(ushort a, ushort b, ushort c)
    {
        const ushort nan = 0x7E00;
        bool Infinite(ushort half) => (half & 0x7FFF) == 0x7C00;
        bool Zero(ushort half) => (half & 0x7FFF) == 0;
        var productSign = (a ^ b) & 0x8000;
        if (IsNan(a) || IsNan(b) || IsNan(c)) return nan;
        if (Infinite(a) || Infinite(b))
        {
            if (Zero(a) || Zero(b)) return nan;
            if (Infinite(c) && (c & 0x8000) != productSign) return nan;
            return (ushort)(productSign | 0x7C00);
        }

        if (Infinite(c)) return c;
        var exact = Signed(a) * Signed(b) + (Signed(c) << 24);
        if (exact == 0)
        {
            // An exact zero is -0 only when both terms are -0 (round to nearest even).
            var productZero = Zero(a) || Zero(b);
            return (ushort)(productZero && Zero(c) && productSign != 0 && (c & 0x8000) != 0 ? 0x8000 : 0);
        }

        return Round(exact);
    }

    // A finite half as an integer in units of 2^-24.
    private static Int128 Signed(ushort half)
    {
        var exponent = (half >> 10) & 0x1F;
        var mantissa = half & 0x3FF;
        Int128 magnitude = exponent == 0 ? mantissa : (Int128)(mantissa | 0x400) << (exponent - 1);
        return (half & 0x8000) != 0 ? -magnitude : magnitude;
    }

    // Rounds a non-zero integer in units of 2^-48 to the nearest even f16.
    private static ushort Round(Int128 value)
    {
        var sign = value < 0 ? 0x8000 : 0;
        var magnitude = (UInt128)(value < 0 ? -value : value);
        var top = 127 - (int)UInt128.LeadingZeroCount(magnitude);
        var exponent = Math.Max(top - 48, -14);
        var shift = exponent + 38;
        var quotient = magnitude >> shift;
        var remainder = magnitude - (quotient << shift);
        var half = (UInt128)1 << (shift - 1);
        if (remainder > half || (remainder == half && (quotient & 1) != 0)) quotient++;
        if (quotient < 1024) return (ushort)(sign | (int)quotient);
        var biased = exponent + 15;
        if (quotient == 2048)
        {
            quotient = 1024;
            biased++;
        }

        return (ushort)(biased >= 31 ? sign | 0x7C00 : sign | (biased << 10) | ((int)quotient - 1024));
    }

    private static byte[] Run(HeadlessVulkan vulkan, Gen5ShaderProgram program, byte[] rows)
    {
        using var harness = new ImageTestHarness(vulkan);
        var (plan, resources, layout) = Prepare(program, userDataCount: WorkGroupRegister);
        var request = new ShaderCompileRequest(plan, resources, layout)
        {
            LocalSizeX = Lanes, WaveSize = 32,
            ComputeSystemRegisters = new Gen5ComputeSystemRegisters(WorkGroupRegister, null, null, null),
        };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        using var runner = new LayoutComputeRunner(harness, request, shader.Spirv);
        var buffer = runner.CreateBuffer(rows);
        var registers = new uint[256];
        registers[6] = (uint)rows.Length;
        harness.Run(() => runner.Dispatch(registers,
            new Dictionary<DescriptorBindingKind, GpuBuffer[]> { [DescriptorBindingKind.Buffers] = [buffer] },
            (uint)(rows.Length / RowBytes) / Lanes));

        var result = runner.ReadBack(buffer, 0, (uint)rows.Length);
        harness.AssertNoValidationMessages();
        return result;
    }
}
