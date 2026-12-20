// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.ShaderCompiler.Vulkan;

public static partial class Gen5SpirvTranslator
{
    private sealed partial class CompilationContext
    {
        // The BVH4 intersection unit rounds each operation toward zero, independently of
        // shader FP mode (gfx1030). Keep the guest shader's other math intact.
        private uint BoxSignificand(uint magnitude)
        {
            var fraction = BitwiseAnd(magnitude, UInt(0x007fffff));
            return SelectU(UCmp(SpirvOp.ULessThan, magnitude, UInt(0x00800000)), fraction,
                BitwiseOr(fraction, UInt(0x00800000)));
        }

        private uint BoxExponent(uint magnitude) =>
            Ext(41, _uintType, ShiftRightLogical(magnitude, UInt(23)), UInt(1)); // subnormal grid = exponent 1

        // significand has its leading one at bit 23, or is zero. exponent is biased by 127
        // and may be negative. Insert a subnormal directly on its grid, truncating discarded bits.
        private uint PackBoxMagnitude(uint significand, uint exponent)
        {
            uint Clamp(uint value, uint maximum) => Bitcast(_uintType,
                Ext(45, _intType, Bitcast(_intType, value), _module.Constant(_intType, 0), _module.Constant(_intType, maximum)));
            var shift = Clamp(ISubU(UInt(1), exponent), 24);
            var exponentField = Clamp(ISubU(exponent, UInt(1)), 253);
            var packed = IAdd(ShiftLeftLogical(exponentField, UInt(23)), ShiftRightLogical(significand, shift));
            var overflow = UCmp(SpirvOp.SGreaterThan, exponent, UInt(254));
            return SelectU(Equal(significand, 0), UInt(0), SelectU(overflow, UInt(0x7f7fffff), packed));
        }

        private uint BoxDifference(uint boundBits, uint origin)
        {
            // Add the bound and negated origin in decreasing order of absolute value.
            var a = boundBits;
            var b = BitwiseXor(Bitcast(_uintType, origin), UInt(0x80000000));
            var absA = BitwiseAnd(a, UInt(0x7fffffff));
            var absB = BitwiseAnd(b, UInt(0x7fffffff));
            var largerA = UCmp(SpirvOp.UGreaterThanEqual, absA, absB);
            var major = SelectU(largerA, absA, absB);
            var minor = SelectU(largerA, absB, absA);
            var majorSign = BitwiseAnd(SelectU(largerA, a, b), UInt(0x80000000));
            var opposite = IsNotZero(BitwiseAnd(BitwiseXor(a, b), UInt(0x80000000)));
            var exponent = BoxExponent(major);
            var shift = Ext(38, _uintType, ISubU(exponent, BoxExponent(minor)), UInt(31));

            // One guard bit suffices: exponent gaps 0 and 1 align exactly, and at a
            // larger gap cancellation can remove at most one leading bit. Round a
            // subtracted minor upward so the magnitude of the difference rounds down.
            var large = ShiftLeftLogical(BoxSignificand(major), UInt(1));
            var small = ShiftLeftLogical(BoxSignificand(minor), UInt(1));
            var aligned = ShiftRightLogical(small, shift);
            var discarded = UCmp(SpirvOp.INotEqual, ShiftLeftLogical(aligned, shift), small);
            var difference = ISubU(ISubU(large, aligned), SelectU(discarded, UInt(1), UInt(0)));
            var value = SelectU(opposite, difference, IAdd(large, aligned));
            var top = Ext(75, _uintType, value);
            var normalized = ShiftRightLogical(ShiftLeftLogical(value, ISubU(UInt(31), top)), UInt(8));
            var magnitude = PackBoxMagnitude(normalized, ISubU(IAdd(exponent, top), UInt(24)));

            // Exact cancellation has +0, except for adding two negative zeros.
            var finite = BitwiseOr(SelectU(LogicalAnd(opposite, Equal(value, 0)), UInt(0), majorSign), magnitude);
            var undefined = LogicalOr(UCmp(SpirvOp.UGreaterThan, major, UInt(0x7f800000)),
                LogicalAnd(opposite, Equal(minor, 0x7f800000)));
            var special = SelectU(undefined, UInt(0x7fc00000), BitwiseOr(majorSign, UInt(0x7f800000)));
            return SelectU(UCmp(SpirvOp.ULessThan, major, UInt(0x7f800000)), finite, special);
        }

        private (uint Mantissa, uint Exponent) BoxProductOperand(uint magnitude)
        {
            var significand = BoxSignificand(magnitude);
            var shift = ISubU(UInt(23), Ext(75, _uintType, significand));
            return (ShiftLeftLogical(significand, IAdd(shift, UInt(8))), ISubU(BoxExponent(magnitude), shift));
        }

        private uint BoxPlaneDistance(uint boundBits, uint origin, uint inverseDirection)
        {
            var difference = BoxDifference(boundBits, origin);
            var inverse = Bitcast(_uintType, inverseDirection);
            var sign = BitwiseAnd(BitwiseXor(difference, inverse), UInt(0x80000000));
            var a = BitwiseAnd(difference, UInt(0x7fffffff));
            var b = BitwiseAnd(inverse, UInt(0x7fffffff));
            var left = BoxProductOperand(a);
            var right = BoxProductOperand(b);
            // Both significands start at bit 31. The high product holds at least 31
            // significant bits, sufficient for truncation even if the result is subnormal.
            var product = MultiplyExtended(left.Mantissa, right.Mantissa, signed: false).High;
            var carry = ShiftRightLogical(product, UInt(31));
            var significand = ShiftRightLogical(product, IAdd(UInt(7), carry));
            var exponent = ISubU(IAdd(IAdd(left.Exponent, right.Exponent), carry), UInt(127));
            var magnitude = PackBoxMagnitude(significand, exponent);
            var largest = Ext(41, _uintType, a, b);
            var invalid = LogicalOr(UCmp(SpirvOp.UGreaterThan, largest, UInt(0x7f800000)),
                LogicalOr(Equal(a, 0), Equal(b, 0)));
            var special = SelectU(invalid, UInt(0x7fc00000), UInt(0x7f800000));
            var bits = SelectU(UCmp(SpirvOp.ULessThan, largest, UInt(0x7f800000)), magnitude, special);
            return Bitcast(_floatType, BitwiseOr(sign, bits));
        }

        // BoxPlaneDistance on the device's float operations, which the module rounds to nearest even (RoundingModeRTE) and
        // never contracts (NoContraction). TwoSum gives the exact error of the difference and Dekker's split product that of
        // the product, without a fused operation. An error of the other sign than its rounded value means that value is one
        // unit farther from zero than the truncated one; a finite product rounded to infinity steps back to the largest
        // finite value. The errors are exact while no operand is out of range (BoxOperandOutOfRange, BoxProductOutOfRange).
        // The result can differ from BoxPlaneDistance only in a NaN's sign and payload.
        private uint BoxPlaneDistanceRounded(uint boundBits, uint origin, uint inverseDirection, out uint difference)
        {
            var bound = Bitcast(_floatType, boundBits);
            var sum = RayArithmetic(SpirvOp.FSub, bound, origin);
            var boundPart = RayArithmetic(SpirvOp.FAdd, sum, origin);
            var originPart = RayArithmetic(SpirvOp.FSub, sum, boundPart);
            var error = RayArithmetic(SpirvOp.FSub, RayArithmetic(SpirvOp.FSub, bound, boundPart),
                RayArithmetic(SpirvOp.FAdd, origin, originPart));
            difference = TruncateRounded(sum, error);
            var product = RayArithmetic(SpirvOp.FMul, difference, inverseDirection);
            var (differenceHigh, differenceLow) = SplitProductOperand(difference);
            var (inverseHigh, inverseLow) = SplitProductOperand(inverseDirection);
            var productError = RayArithmetic(SpirvOp.FAdd, RayArithmetic(SpirvOp.FAdd, RayArithmetic(SpirvOp.FAdd,
                    RayArithmetic(SpirvOp.FSub, RayArithmetic(SpirvOp.FMul, differenceHigh, inverseHigh), product),
                    RayArithmetic(SpirvOp.FMul, differenceHigh, inverseLow)),
                RayArithmetic(SpirvOp.FMul, differenceLow, inverseHigh)),
                RayArithmetic(SpirvOp.FMul, differenceLow, inverseLow));
            return TruncateRounded(product, productError);
        }

        // Veltkamp's split: high holds the upper 12 significand bits and low = value - high the rest, each exact.
        private (uint High, uint Low) SplitProductOperand(uint value)
        {
            var scaled = RayArithmetic(SpirvOp.FMul, Float(4097f), value);
            var high = RayArithmetic(SpirvOp.FSub, scaled, RayArithmetic(SpirvOp.FSub, scaled, value));
            return (high, RayArithmetic(SpirvOp.FSub, value, high));
        }

        // rounded + error is the exact value. A zero error, or a NaN one from an infinite or NaN operand, keeps the value.
        private uint TruncateRounded(uint rounded, uint error)
        {
            var bits = Bitcast(_uintType, rounded);
            var away = ShiftRightLogical(BitwiseXor(bits, Bitcast(_uintType, error)), UInt(31));
            return Bitcast(_floatType, ISubU(bits,
                SelectU(_module.AddInstruction(SpirvOp.FOrdNotEqual, _boolType, error, Float(0f)), away, UInt(0))));
        }

        // An operand of the difference outside zero, [2^-102, 2^126), infinity and NaN. Below that range the error of the
        // difference can be subnormal, which a device may flush to zero; above it the difference can round to infinity.
        private uint BoxOperandOutOfRange(uint bits)
        {
            var magnitude = BitwiseAnd(bits, UInt(0x7fffffff));
            return LogicalOr(UCmp(SpirvOp.ULessThan, ISubU(magnitude, UInt(1)), UInt((25u << 23) - 1)),
                UCmp(SpirvOp.ULessThan, ISubU(magnitude, UInt(253u << 23)), UInt(2u << 23)));
        }

        // The split product is exact while every partial product is zero or normal and nothing overflows. The partial
        // products and the error are multiples of 2^(ed + ei - 46) for the operands' exponents, so they are normal when the
        // biased exponents sum to 174 or more; each low half is normal from a biased exponent of 24; the split's scaling
        // (4097 times an operand) stays finite to 241, and the product and its partial products stay below 2^127 to an
        // exponent sum of 379. For one inverse direction: the biased exponents (255 for infinity and NaN) of a nonzero
        // difference inside that range. Every one for a zero or nonfinite inverse direction, whose product keeps its rounded
        // value; none for a subnormal one, which a device may flush, or one out of range.
        // An infinite or NaN difference (only an infinite or NaN operand gives one: operands in range cannot overflow) keeps
        // its rounded product, infinity or NaN as the exact one, for every inverse direction but a subnormal one, which a
        // device may flush to zero and turn infinity into NaN. Builders fill unused children with inverted infinite bounds.
        private (uint Low, uint High, uint Subnormal) BoxProductRange(uint inverseDirection)
        {
            var magnitude = BitwiseAnd(Bitcast(_uintType, inverseDirection), UInt(0x7fffffff));
            var exponent = ShiftRightLogical(magnitude, UInt(23));
            var special = LogicalOr(Equal(magnitude, 0), UCmp(SpirvOp.UGreaterThanEqual, magnitude, UInt(0x7f800000)));
            var usable = LogicalAnd(UCmp(SpirvOp.UGreaterThanEqual, exponent, UInt(24)), UCmp(SpirvOp.ULessThanEqual, exponent, UInt(241)));
            // With 24 <= ei <= 241 both bounds stay between 24 and 241.
            var low = Ext(41, _uintType, ISubU(UInt(174), Ext(38, _uintType, exponent, UInt(150))), UInt(24));
            var high = Ext(38, _uintType, ISubU(UInt(379), Ext(41, _uintType, exponent, UInt(138))), UInt(241));
            var subnormal = UCmp(SpirvOp.ULessThan, ISubU(magnitude, UInt(1)), UInt(0x007fffff));
            return (SelectU(special, UInt(0), SelectU(usable, low, UInt(255))), SelectU(special, UInt(255), SelectU(usable, high, UInt(0))),
                subnormal);
        }

        private uint BoxProductOutOfRange(uint difference, (uint Low, uint High, uint Subnormal) range)
        {
            var magnitude = BitwiseAnd(Bitcast(_uintType, difference), UInt(0x7fffffff));
            var exponent = ShiftRightLogical(magnitude, UInt(23));
            var finite = LogicalOr(UCmp(SpirvOp.ULessThan, exponent, range.Low), UCmp(SpirvOp.UGreaterThan, exponent, range.High));
            return LogicalAnd(LogicalNot(Equal(magnitude, 0)),
                _module.AddInstruction(SpirvOp.Select, _boolType, Equal(exponent, 255), range.Subnormal, finite));
        }

        // The planes of a node with an operand out of range call BoxPlaneDistance in one function, which keeps its integer
        // sequence out of every plane.
        private uint _boxPlaneFunction;

        // A native box plane was emitted: the entry point declares round-to-nearest-even 32-bit float operations.
        private bool _boxRoundingModeRte;

        private uint BoxPlaneDistanceCall(uint boundBits, uint origin, uint inverseDirection)
        {
            if (_boxPlaneFunction == 0) _boxPlaneFunction = _module.AllocateId();
            return _module.AddInstruction(SpirvOp.FunctionCall, _floatType, _boxPlaneFunction, boundBits, origin, inverseDirection);
        }

        // After every function that may call it.
        private void EmitBoxPlaneFunction()
        {
            if (_boxPlaneFunction == 0)
            {
                return;
            }

            const uint dontInline = 2;
            _module.BeginFunction(_floatType, _module.TypeFunction(_floatType, _uintType, _floatType, _floatType), dontInline,
                _boxPlaneFunction);
            _module.AddName(_boxPlaneFunction, "boxPlaneDistance");
            var boundBits = _module.AddFunctionParameter(_uintType);
            var origin = _module.AddFunctionParameter(_floatType);
            var inverseDirection = _module.AddFunctionParameter(_floatType);
            _module.AddLabel();
            _module.AddStatement(SpirvOp.ReturnValue, BoxPlaneDistance(boundBits, origin, inverseDirection));
            _module.EndFunction();
        }
    }
}
