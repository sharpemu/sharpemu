// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.ShaderCompiler;

namespace SharpEmu.ShaderCompiler.Vulkan;

public static partial class Gen5SpirvTranslator
{
    private sealed partial class CompilationContext
    {
        private uint[]? _bvh8Results;
        private uint[]? _bvh8SortKeys;

        private uint[] Bvh8Scratch(int count)
        {
            var variables = new uint[count];
            for (var i = 0; i < count; i++)
            {
                variables[i] = _module.AddGlobalVariable(_privateUintPointer, SpirvStorageClass.Private, UInt(0));
                _interfaces.Add(variables[i]);
            }
            return variables;
        }

        private uint RayBit(uint value, int bit) => IsNotZero(BitwiseAnd(value, UInt(1u << bit)));

        private void EmitBvh8(Gen5RayIntersectControl ray)
        {
            var results = _bvh8Results ??= Bvh8Scratch(10);
            var keys = _bvh8SortKeys ??= Bvh8Scratch(8);
            uint Address(int component) => LoadV(ray.GetAddressRegister(component));
            var laneLo = Address(0);
            var laneHi = Address(1);
            var extent = Bitcast(_floatType, Address(2));
            var mask = Address(3);
            var origin = Enumerable.Range(4, 3).Select(i => Bitcast(_floatType, Address(i))).ToArray();
            var direction = Enumerable.Range(7, 3).Select(i => Bitcast(_floatType, Address(i))).ToArray();
            var node = Address(10);
            var kind = BitwiseAnd(node, UInt(7));
            var triangle = UCmp(SpirvOp.ULessThan, kind, UInt(2));
            var instance = Equal(kind, 6);
            var full = Any(Equal(kind, 2), Equal(kind, 5));
            var twoBlocks = Any(Equal(kind, 2), Equal(kind, 3));
            var d0 = LoadS(ray.ScalarResource);
            var d1 = LoadS(ray.ScalarResource + 1);
            var d2 = LoadS(ray.ScalarResource + 2);
            var d3 = LoadS(ray.ScalarResource + 3);
            var flags = SelectU(RayBit(d3, 23), ShiftRightLogical(laneHi, UInt(22)), UInt(0));
            flags = SelectU(RayBit(flags, 2), BitwiseAnd(flags, UInt(~0x30u)), flags);
            flags = BitwiseOr(flags, SelectU(Equal(BitwiseAnd(flags, UInt(0x30)), 0x30), UInt(0x100), UInt(0)));
            var invalid = Any(LogicalNot(Equal(ShiftRightLogical(d3, UInt(28)), 8)), RayBit(laneLo, 0),
                IsNotZero(BitwiseAnd(laneLo, UInt(6))), Equal(kind, 7), LogicalAnd(instance, LogicalNot(RayBit(d3, 22))),
                _module.AddInstruction(SpirvOp.IsNan, _boolType, extent),
                LogicalAnd(RayBit(flags, 0), RayBit(flags, 6)), LogicalAnd(RayBit(flags, 1), RayBit(flags, 7)),
                LogicalAnd(RayBit(flags, 6), RayBit(flags, 7)));
            for (var axis = 0; axis < 3; axis++)
                invalid = Any(invalid, _module.AddInstruction(SpirvOp.IsInf, _boolType, origin[axis]),
                    _module.AddInstruction(SpirvOp.IsNan, _boolType, origin[axis]),
                    _module.AddInstruction(SpirvOp.IsNan, _boolType, direction[axis]));

            // Relative byte offsets keep a large lane base from wrapping back inside the descriptor.
            var baseAddress = ShiftLeftLogical64(Pair64(d0, BitwiseAnd(d1, UInt(255))), ULong(8));
            var laneOffset = ShiftLeftLogical64(Pair64(laneLo, BitwiseAnd(laneHi, UInt(0x3fffff))), ULong(3));
            var offset = IAdd64(laneOffset, ShiftLeftLogical64(Widen(ShiftRightLogical(node, UInt(3))), ULong(6)));
            var capacity = ShiftLeftLogical64(IAdd64(Pair64(d2, BitwiseAnd(d3, UInt(1023))), ULong(1)), ULong(6));
            var stride = _module.AddInstruction(SpirvOp.Select, _ulongType, full, ULong(128), ULong(64));

            void VisitBlock(uint start, uint enabled, Action<RayNode> visit)
            {
                var end = IAdd64(start, stride);
                var endAddress = IAdd64(baseAddress, end);
                var allowed = LogicalAnd(enabled, LogicalAnd(
                    UCmp(SpirvOp.ULessThanEqual, end, capacity),
                    UCmp(SpirvOp.ULessThanEqual, endAddress, ULong(1UL << 48))));
                EmitConditional(allowed, () =>
                {
                    var address = IAdd64(baseAddress, start);
                    var (first, firstMapped) = ResolveDeviceAddress(address);
                    var tail = _module.AddInstruction(SpirvOp.Select, _ulongType, full, IAdd64(address, ULong(64)), address);
                    var (second, secondMapped) = ResolveDeviceAddress(tail);
                    EmitConditional(LogicalAnd(firstMapped, secondMapped), () => visit(new RayNode(first, second)));
                });
            }

            for (var i = 0; i < results.Length; i++)
            {
                var miss = i switch { 0 or 4 => 0x7f800000u, 1 or 5 => 0x3f800000u, 3 or 7 => 0u, _ => InvalidNode };
                Store(results[i], SelectU(triangle, UInt(miss), UInt(InvalidNode)));
            }
            for (var i = 0; i < keys.Length; i++)
                Store(keys[i], UInt(0x7f800000));

            var valid = LogicalNot(invalid);
            VisitBlock(offset, valid, block =>
            {
                EmitConditional(instance, () =>
                {
                    // Preserve six destination registers. The other four and the ray vectors are outputs.
                    foreach (var i in new[] { 0, 1, 4, 5, 8, 9 })
                        Store(results[i], LoadV(ray.VectorData + (uint)i));
                    EmitBvh8Instance(block, flags, mask, ray, origin, direction, results);
                }, () => EmitConditional(triangle,
                    () => EmitBvh8Triangles(block, kind, flags, d3, origin, direction, results),
                    () => EmitBvh8BoxBlock(block, 0, full, flags, d1, d3, extent, origin, direction, results, keys)));
            });
            VisitBlock(IAdd64(offset, stride), LogicalAnd(valid, twoBlocks),
                block => EmitBvh8BoxBlock(block, 4, full, flags, d1, d3, extent, origin, direction, results, keys));
            EmitConditional(LogicalAnd(RayBit(d1, 31), LogicalAnd(LogicalNot(instance), LogicalNot(triangle))),
                () => SortBvh8(results, keys, RayBit(d1, 20), RayBit(d3, 21)));
            for (var i = 0; i < results.Length; i++)
                StoreV(ray.VectorData + (uint)i, Load(_uintType, results[i]));
        }

        private void EmitBvh8Instance(RayNode block, uint flags, uint mask, Gen5RayIntersectControl ray,
            uint[] origin, uint[] direction, uint[] results)
        {
            var high = LoadNodeDword(block, 13);
            var local = ShiftRightLogical(high, UInt(22));
            var combined = BitwiseOr(BitwiseAnd(BitwiseOr(flags, local), UInt(0x3f0)),
                BitwiseOr(BitwiseAnd(local, UInt(4)), BitwiseAnd(BitwiseXor(local, flags), UInt(8))));
            for (var bit = 0; bit < 2; bit++)
            {
                var enabled = Any(RayBit(flags, bit), LogicalAnd(RayBit(local, bit), LogicalNot(RayBit(flags, 1 - bit))));
                combined = BitwiseOr(combined, SelectU(enabled, UInt(1u << bit), UInt(0)));
            }
            var user = LoadNodeDword(block, 15);
            Store(results[2], LoadNodeDword(block, 12));
            Store(results[3], BitwiseOr(BitwiseAnd(high, UInt(0x3fffff)), ShiftLeftLogical(combined, UInt(22))));
            Store(results[6], BitwiseAnd(user, UInt(0xffffff)));
            Store(results[7], SelectU(IsNotZero(BitwiseAnd(mask, ShiftRightLogical(user, UInt(24)))),
                LoadNodeDword(block, 14), UInt(InvalidNode)));
            for (var axis = 0u; axis < 3; axis++)
            {
                var row = axis * 4;
                var x = LoadNodeFloat(block, row);
                var y = LoadNodeFloat(block, row + 1);
                var z = LoadNodeFloat(block, row + 2);
                uint Dot(uint[] vector) => RayArithmetic(SpirvOp.FAdd, RayArithmetic(SpirvOp.FAdd,
                    FMul(x, vector[0]), FMul(y, vector[1])), FMul(z, vector[2]));
                var translated = RayArithmetic(SpirvOp.FAdd, Dot(origin), LoadNodeFloat(block, row + 3));
                var rotated = Dot(direction);
                _module.AddName(translated, $"bvh8InstanceOrigin{axis}");
                // These may alias one of the six preserved destination registers.
                WriteRayRegister(ray.GetAddressRegister(4 + (int)axis), Bitcast(_uintType, translated));
                WriteRayRegister(ray.GetAddressRegister(7 + (int)axis), Bitcast(_uintType, rotated));
            }

            void WriteRayRegister(uint register, uint value)
            {
                if (register >= ray.VectorData && register < ray.VectorData + 10)
                    Store(results[register - ray.VectorData], value);
                else
                    StoreV(register, value);
            }
        }

        private void EmitBvh8Triangles(RayNode block, uint kind, uint flags, uint descriptor,
            uint[] origin, uint[] direction, uint[] results)
        {
            var bary = RayBit(descriptor, 24);
            var pointerFlags = LogicalAnd(bary, RayBit(descriptor, 23));
            Store(results[6], SelectU(bary, UInt(0), UInt(InvalidNode)));
            for (var slot = 0; slot < 2; slot++)
            {
                var index = slot;
                void Intersect()
                {
                    var tag = LoadNodeDword(block, 15);
                    var local = SelectU(pointerFlags, ShiftRightLogical(tag, UInt((uint)index * 8)), UInt(0));
                    var procedural = RayBit(local, 6);
                    var hit = EmitRayTriangle(block, UInt((uint)index), bary, origin, direction);
                    for (var i = 0; i < 4; i++)
                        hit[i] = SelectU(procedural, UInt(i == 0 ? 0u : 0x3f800000u), hit[i]);
                    var miss = Equal(hit[0], 0x7f800000);
                    var flip = LogicalAnd(LogicalNot(Any(miss, procedural)),
                        _module.AddInstruction(SpirvOp.LogicalNotEqual, _boolType, RayBit(flags, 3), RayBit(local, 5)));
                    for (var i = 0; i < 4; i++)
                        hit[i] = BitwiseXor(hit[i], SelectU(i < 2 ? flip : LogicalAnd(flip, bary), UInt(0x80000000), UInt(0)));
                    var front = FCompare(SpirvOp.FOrdGreaterThan, Bitcast(_floatType, hit[1]), Float(0));
                    var opaque = LogicalAnd(Any(RayBit(local, 7), RayBit(flags, 0)), LogicalNot(RayBit(flags, 1)));
                    miss = Any(miss, LogicalAnd(opaque, RayBit(flags, 6)), LogicalAnd(LogicalNot(opaque), RayBit(flags, 7)),
                        LogicalAnd(LogicalNot(Any(RayBit(local, 4), procedural)),
                            _module.AddInstruction(SpirvOp.Select, _boolType, front, RayBit(flags, 5), RayBit(flags, 4))),
                        _module.AddInstruction(SpirvOp.Select, _boolType, procedural, RayBit(flags, 9), RayBit(flags, 8)));
                    for (var i = 2; i < 4; i++)
                    {
                        var negative = i == 2 ? Any(LogicalNot(opaque), procedural) : LogicalNot(opaque);
                        hit[i] = SelectU(pointerFlags, BitwiseOr(BitwiseAnd(hit[i], UInt(0x7fffffff)),
                            SelectU(negative, UInt(0x80000000), UInt(0))), hit[i]);
                    }
                    uint[] missed = [UInt(0x7f800000), UInt(0x3f800000), SelectU(bary, UInt(0), UInt(InvalidNode)), UInt(0)];
                    for (var i = 0; i < 4; i++)
                        Store(results[index * 4 + i], SelectU(miss, missed[i], hit[i]));
                    Store(results[8 + index], LoadNodeDword(block, 14));
                }
                if (slot == 0)
                    Intersect();
                else
                    EmitConditional(Equal(kind, 1), Intersect);
            }
        }
    }
}
