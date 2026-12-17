// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.ShaderCompiler.Vulkan;

public static partial class Gen5SpirvTranslator
{
    private sealed partial class CompilationContext
    {
        private uint EmitFlushF32DenormToSignedZero(uint value)
        {
            var bits = Bitcast(_uintType, value);
            var absolute = _module.AddInstruction(
                SpirvOp.BitwiseAnd,
                _uintType,
                bits,
                UInt(0x7FFF_FFFF));
            var sign = _module.AddInstruction(
                SpirvOp.BitwiseAnd,
                _uintType,
                bits,
                UInt(0x8000_0000));
            var nonZero = IsNotZero(absolute);
            var subnormal = _module.AddInstruction(
                SpirvOp.ULessThan,
                _boolType,
                absolute,
                UInt(0x0080_0000));
            var flush = _module.AddInstruction(
                SpirvOp.LogicalAnd,
                _boolType,
                nonZero,
                subnormal);
            var selected = _module.AddInstruction(
                SpirvOp.Select,
                _uintType,
                flush,
                sign,
                bits);
            return Bitcast(_floatType, selected);
        }

        private uint HasZeroExponent(uint value) =>
            Equal(BitwiseAnd(Bitcast(_uintType, value), UInt(0x7F800000)), 0);

        private uint HasZeroProduct(uint a, uint b) =>
            _module.AddInstruction(SpirvOp.LogicalOr, _boolType, HasZeroExponent(a), HasZeroExponent(b));

        private uint NormalizeHalfToInteger(uint bits, bool signed)
        {
            var scale = UInt(signed ? 32767u : 65535u);
            var magnitude = BitwiseAnd(bits, UInt(0x7FFF));
            var exponent = ShiftRightLogical(magnitude, UInt(10));
            var mantissa = BitwiseAnd(magnitude, UInt(1023));
            var significand = SelectU(IsNotZero(exponent), BitwiseOr(mantissa, UInt(1024)), mantissa);
            // For |x| < 1 the exact product has at most 27 bits. Round only after scaling.
            var shift = ISubU(UInt(25), Ext(44, _uintType, exponent, UInt(1), UInt(14)));
            var product = _module.AddInstruction(SpirvOp.IMul, _uintType, significand, scale);
            var integer = ShiftRightLogical(product, shift);
            var unit = ShiftLeftLogical(UInt(1), shift);
            var remainder = BitwiseAnd(product, ISubU(unit, UInt(1)));
            var midpoint = ShiftRightLogical(unit, UInt(1));
            var above = UCmp(SpirvOp.UGreaterThan, remainder, midpoint);
            var tie = _module.AddInstruction(SpirvOp.IEqual, _boolType, remainder, midpoint);
            var increment = SelectU(above, UInt(1), SelectU(tie, BitwiseAnd(integer, UInt(1)), UInt(0)));
            var rounded = _module.AddInstruction(SpirvOp.IAdd, _uintType, integer, increment);
            rounded = SelectU(UCmp(SpirvOp.UGreaterThanEqual, magnitude, UInt(0x3C00)), scale, rounded);
            var negative = IsNotZero(BitwiseAnd(bits, UInt(0x8000)));
            rounded = SelectU(negative, signed ? BitwiseAnd(ISubU(UInt(0), rounded), UInt(0xFFFF)) : UInt(0), rounded);
            return SelectU(UCmp(SpirvOp.UGreaterThan, magnitude, UInt(0x7C00)), UInt(0), rounded);
        }

        private uint EmitLog2F32(uint input)
        {
            var source = EmitFlushF32DenormToSignedZero(input);
            var bits = Bitcast(_uintType, source);
            var mantissa = Bitcast(_floatType, BitwiseOr(BitwiseAnd(bits, UInt(0x7FFFFF)), UInt(0x3F800000)));
            var upper = _module.AddInstruction(SpirvOp.FOrdGreaterThanEqual, _boolType, mantissa, Float(4f / 3));
            var reduced = _module.AddInstruction(SpirvOp.Select, _floatType, upper,
                _module.AddInstruction(SpirvOp.FMul, _floatType, mantissa, Float(0.5f)), mantissa);
            var exponent = ISubU(ShiftRightLogical(bits, UInt(23)), SelectU(upper, UInt(126), UInt(127)));
            var whole = _module.AddInstruction(SpirvOp.ConvertSToF, _floatType, Bitcast(_intType, exponent));
            var x = _module.AddInstruction(SpirvOp.FSub, _floatType, reduced, Float(1));

            // Approximate log2(1+x)/x on [-1/3, 1/3]. The coefficients are its
            // degree-nine Chebyshev projection (40 midpoint nodes), in the power basis.
            // Splitting the leading coefficient preserves precision around x = 0.
            ReadOnlySpan<float> coefficients = [-0.7213475704f, 0.4808958173f, -0.3606685400f,
                0.2887182832f, -0.2407077998f, 0.2016990036f, -0.1751666814f, 0.2032371908f, -0.1882154942f];
            var p = Float(coefficients[^1]);
            for (int i = coefficients.Length - 2; i >= 0; i--)
                p = Ext(50, _floatType, p, x, Float(coefficients[i]));
            var square = _module.AddInstruction(SpirvOp.FMul, _floatType, x, x);
            var low = _module.AddInstruction(SpirvOp.FMul, _floatType, x, Float(2.494222429e-8f));
            var correction = Ext(50, _floatType, square, p, low);
            var fractional = Ext(50, _floatType, x, Float(1.442695022f), correction);
            var value = _module.AddInstruction(SpirvOp.FAdd, _floatType, whole, fractional);

            var positive = _module.AddInstruction(SpirvOp.FOrdGreaterThan, _boolType, source, Float(0));
            value = _module.AddInstruction(SpirvOp.Select, _floatType, Equal(bits, 0x7F800000), source, value);
            var domain = SelectU(Equal(BitwiseAnd(bits, UInt(0x7FFFFFFF)), 0), UInt(0xFF800000), UInt(0xFFC00000));
            return _module.AddInstruction(SpirvOp.Select, _floatType, positive, value, Bitcast(_floatType, domain));
        }

        private uint EmitFraction(uint source, bool half)
        {
            // Rounding a tiny negative fraction to the destination precision must not produce one.
            var fraction = Ext(10, _floatType, source);
            var belowOne = half ? 2047f / 2048f : MathF.BitDecrement(1f);
            if (_request.ShaderSignedZeroInfNanPreserveFloat32Supported)
            {
                // For nonnegative finite f32, x - floor(x) is exactly representable below one.
                // Fract of infinity or NaN stays NaN under the ordered clamp. A narrower result can still round up.
                if (!half && _module.IsNonNegativeOrNanF32(source, _glsl)) return fraction;

                // The fraction of an infinity or a NaN is then a NaN, and an ordered compare keeps it. The threshold
                // differs from the clamped value, so a driver cannot fold the select into a minimum that drops NaN; every
                // half fraction from 1 - 2^-12 up rounds to one.
                var over = _module.AddInstruction(SpirvOp.FOrdGreaterThanEqual, _boolType, fraction, Float(half ? 1f - 1f / 4096 : 1f));
                return _module.AddInstruction(SpirvOp.Select, _floatType, over, Float(belowOne), fraction);
            }

            var magnitude = BitwiseAnd(Bitcast(_uintType, fraction), UInt(0x7FFFFFFF));
            var maximum = Bitcast(_uintType, Float(belowOne));
            var finiteResult = Ext(38, _uintType, magnitude, maximum);
            var sourceMagnitude = BitwiseAnd(Bitcast(_uintType, source), UInt(0x7FFFFFFF));
            var finite = _module.AddInstruction(SpirvOp.ULessThan, _boolType, sourceMagnitude, UInt(0x7F800000));
            return Bitcast(_floatType, SelectU(finite, finiteResult, UInt(0x7FC00000)));
        }

        private uint EmitTrigTurns(uint source, bool cosine)
        {
            var turns = _module.AddInstruction(SpirvOp.FSub, _floatType, source, Ext(2, _floatType, source));
            var magnitude = BitwiseAnd(Bitcast(_uintType, turns), UInt(0x7FFFFFFF));
            var exactZero = Equal(magnitude, cosine ? 0x3E800000u : 0x3F000000u);
            var radians = _module.AddInstruction(SpirvOp.FMul, _floatType, turns, Float(MathF.Tau));
            var value = Ext(cosine ? 14u : 13u, _floatType, radians);
            var bits = SelectU(exactZero, UInt(0), Bitcast(_uintType, value));
            if (!cosine)
            {
                var negativeZero = Equal(Bitcast(_uintType, source), 0x80000000u);
                bits = SelectU(negativeZero, UInt(0x80000000), bits);
            }
            return Bitcast(_floatType, bits);
        }
    }
}
