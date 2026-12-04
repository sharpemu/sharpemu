// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.ShaderCompiler.Vulkan;

public static partial class Gen5SpirvTranslator
{
    private sealed partial class CompilationContext
    {
        // A compressed block is exactly 512 bits. Bits 0..79 describe the four children;
        // each child then has six signed 18-bit bounds, sharing one exponent per axis.
        private uint ReadBvh8Bits(RayNode block, int position, int width)
        {
            var word = (uint)(position / 32);
            var shift = position % 32;
            var value = ShiftRightLogical(LoadNodeDword(block, word), UInt((uint)shift));
            if (shift + width > 32)
                value = BitwiseOr(value, ShiftLeftLogical(LoadNodeDword(block, word + 1), UInt((uint)(32 - shift))));
            return BitwiseAnd(value, UInt((1u << width) - 1));
        }

        private uint DecodeBvh8Bound(uint exponent, uint packed, bool minimum)
        {
            var negative = RayBit(packed, 17);
            var away = minimum ? negative : LogicalNot(negative);
            var magnitude = BitwiseAnd(packed, UInt(0x1ffff));
            var nonzero = IsNotZero(magnitude);
            var top = Ext(75, _uintType, magnitude); // GLSL.std.450 FindUMsb
            var shift = Ext(38, _uintType, ISubU(UInt(16), top), exponent);
            var zeroExponent = SelectU(LogicalAnd(away, UCmp(SpirvOp.UGreaterThan, exponent, UInt(17))),
                ISubU(exponent, UInt(17)), UInt(0));
            var decoded = SelectU(nonzero, ISubU(exponent, shift), zeroExponent);
            var amount = IAdd(UInt(7), SelectU(nonzero, shift, UInt(0)));
            var lowBits = SelectU(LogicalAnd(away, LogicalNot(Equal(decoded, 255))),
                ISubU(ShiftLeftLogical(UInt(1), amount), UInt(1)), UInt(0));
            var fraction = SelectU(nonzero,
                BitwiseAnd(BitwiseOr(ShiftLeftLogical(magnitude, amount), lowBits), UInt(0x7fffff)),
                SelectU(away, UInt(0x7fffff), UInt(0)));
            return Bitcast(_floatType, BitwiseOr(BitwiseOr(ShiftLeftLogical(decoded, UInt(23)), fraction),
                SelectU(negative, UInt(0x80000000), UInt(0))));
        }

        private void EmitBvh8BoxBlock(RayNode block, int firstChild, uint full, uint flags, uint descriptor1,
            uint descriptor3, uint extent, uint[] origin, uint[] direction, uint[] results, uint[] keys)
        {
            var compressed = LogicalAnd(LogicalNot(full), RayBit(descriptor3, 20));
            var index = ReadBvh8Bits(block, 0, 29);
            var exponents = new[] { ReadBvh8Bits(block, 56, 8), ReadBvh8Bits(block, 64, 8), ReadBvh8Bits(block, 72, 8) };
            var inverse = direction.Select(value => _module.AddInstruction(SpirvOp.FDiv, _floatType, Float(1), value)).ToArray();
            var grow = BitwiseAnd(ShiftRightLogical(descriptor1, UInt(23)), UInt(255));
            var heuristic = BitwiseAnd(ShiftRightLogical(descriptor1, UInt(21)), UInt(3));
            var zero = Float(0);
            for (var child = 0; child < 4; child++)
            {
                var kind = ReadBvh8Bits(block, 29 + 3 * child, 3);
                var pointer = SelectU(compressed, BitwiseOr(ShiftLeftLogical(index, UInt(3)), kind),
                    LoadNodeDword(block, (uint)child));
                var units = SelectU(Equal(kind, 2), UInt(4),
                    SelectU(Any(Equal(kind, 3), Equal(kind, 5), Equal(kind, 6)), UInt(2), UInt(1)));
                index = IAdd(index, units);
                var local = SelectU(compressed, ReadBvh8Bits(block, 41 + 4 * child, child == 3 ? 3 : 4), UInt(0));
                var opaque = LogicalAnd(Any(RayBit(local, 0), RayBit(flags, 0)), LogicalNot(RayBit(flags, 1)));
                var nonopaque = LogicalAnd(Any(RayBit(local, 1), RayBit(flags, 1)), LogicalNot(RayBit(flags, 0)));
                var culled = Any(Equal(BitwiseAnd(local, UInt(3)), 3), LogicalAnd(opaque, RayBit(flags, 6)),
                    LogicalAnd(nonopaque, RayBit(flags, 7)), LogicalAnd(RayBit(local, 2), RayBit(flags, 8)),
                    LogicalAnd(RayBit(local, 3), RayBit(flags, 9)));
                uint Bound(int component)
                {
                    var packed = ReadBvh8Bits(block, 80 + 108 * child + 18 * component, 18);
                    var quantized = DecodeBvh8Bound(exponents[component % 3], packed, component < 3);
                    // Compact nodes map both halves of RayNode to the first 64 bytes.
                    return SelectF(compressed, quantized, SelectF(full,
                        BoxBound(block, false, (uint)child, (uint)component),
                        BoxBound(block, true, (uint)child, (uint)component)));
                }
                var valid = LogicalNot(culled);
                var enter = Float(float.NegativeInfinity);
                var leave = Float(float.PositiveInfinity);
                for (var axis = 0; axis < 3; axis++)
                {
                    var lower = Bound(axis);
                    var upper = Bound(axis + 3);
                    valid = LogicalAnd(valid, FCompare(SpirvOp.FOrdLessThanEqual, lower, upper));
                    var a = FMul(FSub(lower, origin[axis]), inverse[axis]);
                    var b = FMul(FSub(upper, origin[axis]), inverse[axis]);
                    var forward = FCompare(SpirvOp.FOrdGreaterThanEqual, inverse[axis], zero);
                    var near = SelectF(forward, a, b);
                    var far = SelectF(forward, b, a);
                    enter = axis == 0 ? near : Ext(40, _floatType, enter, near);
                    leave = axis == 0 ? far : Ext(37, _floatType, leave, far);
                }
                var bits = Bitcast(_uintType, SelectF(FCompare(SpirvOp.FOrdEqual, leave, zero), zero, leave));
                var grown = Bitcast(_floatType, Ext(38, _uintType, IAdd(bits, grow), UInt(0x7f800000)));
                valid = LogicalAnd(valid, LogicalAnd(FCompare(SpirvOp.FOrdGreaterThanEqual, leave, zero),
                    LogicalAnd(FCompare(SpirvOp.FOrdLessThan, enter, extent), FCompare(SpirvOp.FOrdLessThanEqual, enter, grown))));
                var key = SelectF(Equal(heuristic, 1), FSub(enter, leave),
                    SelectF(Equal(heuristic, 2), _module.AddInstruction(SpirvOp.FAdd, _floatType, enter, leave),
                        Ext(40, _floatType, enter, zero)));
                Store(results[firstChild + child], SelectU(valid, pointer, UInt(InvalidNode)));
                Store(keys[firstChild + child], Bitcast(_uintType, SelectF(valid, key, Float(float.PositiveInfinity))));
            }
        }

        private void SortBvh8(uint[] results, uint[] keys, uint trianglesFirst, uint sortAcrossBlocks)
        {
            var indices = results.Take(8).Select(variable => Load(_uintType, variable)).ToArray();
            var depths = keys.Select(variable => Bitcast(_floatType, Load(_uintType, variable))).ToArray();
            void Compare(int left, int right, bool merge)
            {
                uint Triangle(uint pointer) => UCmp(SpirvOp.ULessThan, BitwiseAnd(pointer, UInt(7)), UInt(2));
                var a = Triangle(indices[left]);
                var b = Triangle(indices[right]);
                var different = _module.AddInstruction(SpirvOp.LogicalNotEqual, _boolType, a, b);
                var swap = _module.AddInstruction(SpirvOp.Select, _boolType, LogicalAnd(trianglesFirst, different),
                    b, FCompare(SpirvOp.FOrdGreaterThan, depths[left], depths[right]));
                if (merge)
                    swap = LogicalAnd(swap, sortAcrossBlocks);
                (indices[left], indices[right]) = (SelectU(swap, indices[right], indices[left]), SelectU(swap, indices[left], indices[right]));
                (depths[left], depths[right]) = (SelectF(swap, depths[right], depths[left]), SelectF(swap, depths[left], depths[right]));
            }
            for (var start = 0; start <= 4; start += 4)
            {
                Compare(start, start + 1, false);
                Compare(start + 2, start + 3, false);
                Compare(start, start + 2, false);
                Compare(start + 1, start + 3, false);
                Compare(start + 1, start + 2, false);
            }
            (int, int)[] merge = [(0,4), (1,5), (1,4), (2,6), (3,7), (3,6), (2,4), (3,5), (3,4)];
            foreach (var (left, right) in merge)
                Compare(left, right, true);
            for (var i = 0; i < indices.Length; i++)
                Store(results[i], indices[i]);
        }
    }
}
