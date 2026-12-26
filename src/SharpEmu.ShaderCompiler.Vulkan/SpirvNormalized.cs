// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.ShaderCompiler.Vulkan;

internal static class SpirvNormalized
{
    // The leading whole repetitions fit exactly in a float. The next two supply the rounding bit.
    public static (uint Copies, float High, float Low) DecodeScale(int width)
    {
        var digits = 24 / width * width;
        var unit = MathF.ScaleB(1, -digits);
        return (((1u << digits) - 1) / ((1u << width) - 1), unit, unit * unit * (1 + unit));
    }

    // Round n * 16777215 / 65535 before converting to float. A rounded D16 float can select the adjacent D24 code.
    public static uint WidenDepth16(SpirvModuleBuilder module, uint value)
    {
        var u = module.TypeInt(32, signed: false);
        var high = module.AddInstruction(SpirvOp.IMul, u, value, module.Constant(u, 256));
        var biased = module.AddInstruction(SpirvOp.IAdd, u, value, module.Constant(u, 128));
        return module.AddInstruction(SpirvOp.IAdd, u, high, module.AddInstruction(SpirvOp.UDiv, u, biased, module.Constant(u, 257)));
    }

    public static uint DecodeMagnitude(SpirvModuleBuilder module, uint code, int width)
    {
        var u = module.TypeInt(32, signed: false);
        var f = module.TypeFloat(32);
        var scale = DecodeScale(width);
        var digits = module.AddInstruction(SpirvOp.ConvertUToF, f,
            module.AddInstruction(SpirvOp.IMul, u, code, module.Constant(u, scale.Copies)));

        // Reassociating the two multipliers loses the low term.
        uint Precise(SpirvOp op, uint left, uint right)
        {
            var result = module.AddInstruction(op, f, left, right);
            module.AddDecoration(result, SpirvDecoration.NoContraction);
            return result;
        }

        uint Term(float factor) => Precise(SpirvOp.FMul, digits, module.ConstantFloat(f, factor));
        return module.AddInstruction(SpirvOp.Bitcast, u, Precise(SpirvOp.FAdd, Term(scale.High), Term(scale.Low)));
    }

    public static uint Encode(SpirvModuleBuilder module, uint glsl, uint bits, uint width, bool signed)
    {
        var u = module.TypeInt(32, signed: false);
        var f = module.TypeFloat(32);
        var b = module.TypeBool();
        uint U(uint x) => module.Constant(u, x);
        var magnitude = module.AddInstruction(SpirvOp.BitwiseAnd, u, bits, U(0x7FFFFFFF));
        var bounded = module.AddInstruction(SpirvOp.ExtInst, u, glsl, 38, magnitude, U(0x3F800000)); // UMin
        var x = module.AddInstruction(SpirvOp.Bitcast, f, bounded);
        var scale = 1u << (int)(signed ? width - 1 : width);
        var scaled = module.AddInstruction(SpirvOp.FMul, f, x, module.ConstantFloat(f, scale));
        var integer = module.AddInstruction(SpirvOp.ConvertFToU, u, scaled);
        var fraction = module.AddInstruction(SpirvOp.ExtInst, f, glsl, 10, scaled); // Fract
        var odd = module.AddInstruction(SpirvOp.INotEqual, b,
            module.AddInstruction(SpirvOp.BitwiseAnd, u, integer, U(1)), U(0));

        // x * (scale - 1) = integer + fraction - x. Scaling by a power of two is exact.
        // A nonnegative a - 0.5 is exact for a in [0.5, 1]. Compare on that side of
        // the midpoint, before rounding can turn a nearly-half result into a false tie.
        uint BeyondMidpoint(uint a, uint other)
        {
            var excess = module.AddInstruction(SpirvOp.FSub, f, a, module.ConstantFloat(f, 0.5f));
            var above = module.AddInstruction(SpirvOp.FOrdGreaterThan, b, excess, other);
            var tie = module.AddInstruction(SpirvOp.FOrdEqual, b, excess, other);
            var adjust = module.AddInstruction(SpirvOp.LogicalOr, b, above,
                module.AddInstruction(SpirvOp.LogicalAnd, b, tie, odd));
            return module.AddInstruction(SpirvOp.Select, u, adjust, U(1), U(0));
        }

        var incremented = module.AddInstruction(SpirvOp.IAdd, u, integer, BeyondMidpoint(fraction, x));
        var rounded = module.AddInstruction(SpirvOp.ISub, u, incremented, BeyondMidpoint(x, fraction));
        var negative = module.AddInstruction(SpirvOp.UGreaterThan, b, bits, U(0x7FFFFFFF));
        var negativeCode = signed ? module.AddInstruction(SpirvOp.BitwiseAnd, u,
            module.AddInstruction(SpirvOp.ISub, u, U(0), rounded), U((1u << (int)width) - 1)) : U(0);
        var result = module.AddInstruction(SpirvOp.Select, u, negative, negativeCode, rounded);
        var nan = module.AddInstruction(SpirvOp.UGreaterThan, b, magnitude, U(0x7F800000));
        return module.AddInstruction(SpirvOp.Select, u, nan, U(0), result);
    }
}
