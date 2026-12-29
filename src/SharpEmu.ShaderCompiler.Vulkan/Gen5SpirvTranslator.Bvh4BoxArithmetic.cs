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

        // The entry point declares round-to-nearest-even for the rounded box test.
        private bool _boxRoundingModeRte;

        // Rotate the bounds left once per plane, replacing the consumed bound with its exact distance. After 24
        // iterations the distances are in node order. The three axes rotate in step, without dynamically indexed loads.
        private uint[] ExactBoxPlanes(uint[] bounds, IReadOnlyList<uint> origin, IReadOnlyList<uint> inverseDirection)
        {
            var entry = _module.CurrentBlock;
            var header = _module.AllocateId();
            var advance = _module.AllocateId();
            var end = _module.AllocateId();
            var distance = _module.AllocateId();
            var nextRound = _module.AllocateId();

            uint[] Rotate(uint type, IReadOnlyList<uint> initial, uint last = 0)
            {
                var values = initial.Select(_ => _module.AllocateId()).ToArray();
                if (last == 0) last = values[0];
                for (var index = 0; index < values.Length; index++)
                {
                    var next = index + 1 < values.Length ? values[index + 1] : last;
                    _module.AddStatement(SpirvOp.Phi, type, values[index], initial[index], entry, next, advance);
                }

                return values;
            }

            _module.AddStatement(SpirvOp.Branch, header);
            _module.DeclareLoopHeader(header);
            _module.AddLabel(header);
            var round = _module.AddInstruction(SpirvOp.Phi, _uintType, UInt(0), entry, nextRound, advance);
            var planes = Rotate(_uintType, bounds, distance);
            var origins = Rotate(_floatType, origin);
            var inverses = Rotate(_floatType, inverseDirection);
            var more = UCmp(SpirvOp.ULessThan, round, UInt((uint)bounds.Length));
            const uint dontUnroll = 2;
            _module.AddStatement(SpirvOp.LoopMerge, end, advance, dontUnroll);
            _module.AddStatement(SpirvOp.BranchConditional, more, advance, end);

            _module.AddLabel(advance);
            _module.AddStatement(SpirvOp.Bitcast, _uintType, distance, BoxPlaneDistance(planes[0], origins[0], inverses[0]));
            _module.AddStatement(SpirvOp.IAdd, _uintType, nextRound, round, UInt(1));
            _module.AddStatement(SpirvOp.Branch, header);
            _module.AddLabel(end);
            return planes;
        }

        // For normal results each nearest rounding has relative error <= 2^-24 and each truncation < 2^-23.
        // Both operations are monotone in magnitude, so a rounded distance is at least the truncated magnitude
        // and less than (1 + 2^-21) times it. Leave room for rounding the comparisons too.
        private const float BoxMargin = 1f / (1 << 20);
        private const float BoxZeroMargin = 1f / (1L << 36);

        // Compute the same keys as ExactBoxKeys or leave the node open for the integer loop. An exact key on the
        // winning axis handles shared entry planes, ties between children and hits right at the exclusive extent.
        private (uint[] Keys, uint Open) RoundedBoxKeys(uint[] pointers, uint[] bounds, uint[] positive, uint extent,
            IReadOnlyList<uint> origin, IReadOnlyList<uint> inverseDirection)
        {
            uint AtLeast(uint a, uint b) => FCompare(SpirvOp.FOrdGreaterThanEqual, a, b);
            uint Less(uint a, uint b) => FCompare(SpirvOp.FOrdLessThan, a, b);
            // NMin and NMax ignore individual NaNs, including a ray parallel to a plane it starts on.
            uint Min(uint a, uint b) => Ext(79, _floatType, a, b);
            uint Max(uint a, uint b) => Ext(80, _floatType, a, b);
            var zero = Float(0f);
            var usable = AtLeast(extent, Float(BoxZeroMargin));
            var fromZero = new uint[3];
            for (var axis = 0; axis < 3; axis++)
            {
                var from = Bitcast(_uintType, origin[axis]);
                var inverse = Bitcast(_uintType, inverseDirection[axis]);
                fromZero[axis] = IsZeroBits(from);
                var finite = BoxMagnitudeIn(inverse, -40, 60);
                var infinite = Equal(BitwiseAnd(inverse, UInt(0x7fffffff)), 0x7F80_0000);
                usable = LogicalAnd(usable, LogicalOr(LogicalAnd(BoxMagnitudeIn(from, -60, 60), LogicalOr(finite, infinite)),
                    LogicalAnd(fromZero[axis], finite)));
            }

            // A nonzero origin leaves a nonzero difference >= 2^-84. At zero, a flushed bound can move a plane
            // by at most 2^-126 * 2^60. Keep such planes away from decisions at zero and exclude 0 * infinity here.
            var flushed = SelectF(Any(fromZero), Float(BoxZeroMargin), zero);
            var open = LogicalNot(usable);
            var keys = new uint[4];
            for (var child = 0; child < keys.Length; child++)
            {
                var valid = UCmp(SpirvOp.INotEqual, pointers[child], UInt(InvalidNode));
                var proper = valid;
                var nearBounds = new uint[3];
                var near = new uint[3];
                var far = new uint[3];
                for (var axis = 0; axis < 3; axis++)
                {
                    var minimum = bounds[child * 6 + axis];
                    var maximum = bounds[child * 6 + axis + 3];
                    // A float equality could hide inverted subnormals on a flushing device.
                    proper = LogicalAnd(proper, LogicalOr(Less(Bitcast(_floatType, minimum), Bitcast(_floatType, maximum)),
                        _module.AddInstruction(SpirvOp.IEqual, _boolType, minimum, maximum)));
                    uint Distance(uint bits) => RayArithmetic(SpirvOp.FMul,
                        RayArithmetic(SpirvOp.FSub, Bitcast(_floatType, bits), origin[axis]), inverseDirection[axis]);
                    nearBounds[axis] = SelectU(positive[axis], minimum, maximum);
                    near[axis] = Distance(nearBounds[axis]);
                    far[axis] = Distance(SelectU(positive[axis], maximum, minimum));
                }

                // Along a proper axis the exact near plane cannot exceed its own far plane, even on a flat box.
                // Test each exit against the other two entries. A negative gap can prove a miss even for inverted boxes.
                uint[] others = [Max(near[1], near[2]), Max(near[0], near[2]), Max(near[0], near[1])];
                var enter = Max(others[2], near[2]);
                var leave = Min(Min(far[0], far[1]), far[2]);
                uint Gap(int axis) => RayArithmetic(SpirvOp.FSub, far[axis], others[axis]);
                var gap = Min(Min(Gap(0), Gap(1)), Gap(2));
                var first = FCompare(SpirvOp.FOrdEqual, enter, near[0]);
                var second = FCompare(SpirvOp.FOrdEqual, enter, near[1]);
                uint Winner(IReadOnlyList<uint> values, uint type) => _module.AddInstruction(SpirvOp.Select, type, first, values[0],
                    _module.AddInstruction(SpirvOp.Select, type, second, values[1], values[2]));
                var bound = Winner(nearBounds, _uintType);
                var ahead = Less(zero, enter);
                var lower = RayArithmetic(SpirvOp.FMul, enter, Float(1 - BoxMargin));
                // An overflowing finite entry rounds to infinity but truncates to the largest finite number.
                // Only use the extent rejection and reconstruct the winner when its bound rules out overflow.
                var inRange = LogicalOr(BoxMagnitudeIn(bound, -80, 65), IsZeroBits(bound));

                // Keep both scaled margins normal even when only some subnormal operations flush. Growing an
                // exit by at most 255 ULPs adds < 2^-15 of a normal exit. Allow 2^-14 plus the absolute margin.
                var scale = Max(enter, Float(MathF.ScaleB(1f, -100)));
                var allowance = RayArithmetic(SpirvOp.FAdd, RayArithmetic(SpirvOp.FMul, scale, Float(1f / (1 << 14))), flushed);
                var missed = Less(gap, _module.AddInstruction(SpirvOp.FNegate, _floatType, allowance));
                var possible = LogicalAnd(LogicalAnd(valid, AtLeast(leave, _module.AddInstruction(SpirvOp.FNegate, _floatType, flushed))),
                    LogicalAnd(LogicalNot(missed), LogicalOr(Less(lower, extent), LogicalNot(inRange))));
                var ambiguous = LogicalAnd(ahead, AtLeast(Winner(others, _floatType), lower));
                var separated = Less(RayArithmetic(SpirvOp.FMul, scale, Float(2 * BoxMargin)), gap);
                var sure = LogicalAnd(LogicalAnd(proper, inRange), LogicalAnd(separated, LogicalNot(ambiguous)));
                sure = LogicalAnd(sure, LogicalAnd(AtLeast(leave, flushed), AtLeast(Ext(4, _floatType, enter), flushed)));
                open = LogicalOr(open, LogicalAnd(possible, LogicalNot(sure)));

                var entry = SelectF(ahead, TruncatedBoxEntry(Bitcast(_floatType, bound), Winner(origin, _floatType),
                    Winner(inverseDirection, _floatType)), zero);
                keys[child] = SelectU(LogicalAnd(possible, Less(entry, extent)), Bitcast(_uintType, entry), UInt(0x7F80_0000));
            }

            return (keys, open);
        }

        // Inclusive powers of two, tested as bits so an input subnormal cannot look like zero.
        private uint BoxMagnitudeIn(uint bits, int low, int high)
        {
            var first = (uint)(low + 127) << 23;
            return UCmp(SpirvOp.ULessThanEqual, ISubU(BitwiseAnd(bits, UInt(0x7fffffff)), UInt(first)),
                UInt(((uint)(high + 127) << 23) - first));
        }

        // Used only for a positive, finite winner in range. Its nonzero difference is at least 2^-84 and
        // below 2^66, so both it and its product are normal. TwoSum's residual is zero or at least 2^-103.
        private uint TruncatedBoxEntry(uint bound, uint origin, uint inverseDirection)
        {
            var sum = RayArithmetic(SpirvOp.FSub, bound, origin);
            var boundPart = RayArithmetic(SpirvOp.FAdd, sum, origin);
            var originPart = RayArithmetic(SpirvOp.FSub, sum, boundPart);
            var error = RayArithmetic(SpirvOp.FSub, RayArithmetic(SpirvOp.FSub, bound, boundPart),
                RayArithmetic(SpirvOp.FAdd, origin, originPart));
            var bits = Bitcast(_uintType, sum);
            var away = ShiftRightLogical(BitwiseXor(bits, Bitcast(_uintType, error)), UInt(31));
            var difference = ISubU(bits, SelectU(FCompare(SpirvOp.FOrdNotEqual, error, Float(0f)), away, UInt(0)));

            // The rounded and truncated products differ by at most one ULP. Compare their low retained bits.
            // Exponent parity gives the normalization shift (23 or 24). If rounding crossed a power of two,
            // both candidate bits just below that boundary are ones, so the correction still applies.
            var inverse = Bitcast(_uintType, inverseDirection);
            var product = Bitcast(_uintType, RayArithmetic(SpirvOp.FMul, Bitcast(_floatType, difference), inverseDirection));
            uint Significand(uint value) => BitwiseOr(BitwiseAnd(value, UInt(0x007fffff)), UInt(0x00800000));
            var low = _module.AddInstruction(SpirvOp.IMul, _uintType, Significand(difference), Significand(inverse));
            var parity = BitwiseXor(BitwiseXor(product, difference), BitwiseXor(inverse, UInt(0x00800000)));
            var carry = BitwiseAnd(ShiftRightLogical(parity, UInt(23)), UInt(1));
            var kept = ShiftRightLogical(low, IAdd(UInt(23), carry));
            return Bitcast(_floatType, ISubU(product, BitwiseAnd(BitwiseXor(product, kept), UInt(1))));
        }
    }
}
