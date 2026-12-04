// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.ShaderCompiler;

namespace SharpEmu.ShaderCompiler.Vulkan;

public static partial class Gen5SpirvTranslator
{
    private sealed partial class CompilationContext
    {
        // Each lane owns a ring in LDS. Consecutive entries for one lane are 32 dwords apart.
        // Count, entries above the instance parent, and cursor occupy five bits each.
        private void EmitBvhStack(Gen5ShaderInstruction instruction, uint capacity)
        {
            uint Field(uint word, uint offset, uint width) =>
                _module.AddInstruction(SpirvOp.BitFieldUExtract, _uintType, word, UInt(offset), UInt(width));
            uint SetField(uint word, uint field, uint offset, uint width) =>
                _module.AddInstruction(SpirvOp.BitFieldInsert, _uintType, word, field, UInt(offset), UInt(width));
            uint Index(uint word, uint cursor) => IAdd(Field(word, 15, 14), ShiftLeftLogical(cursor, UInt(5)));
            uint Pointer(uint index) => LdsPointer(ShiftLeftLogical(index, UInt(2)), 0);
            uint Fits(uint index) => UCmp(SpirvOp.ULessThan, index, UInt(_ldsDwordCount));
            uint Sentinel(uint value) => Equal(ShiftRightLogical(value, UInt(3)), 0x1fffffff);

            var control = GetRawSource(instruction, 0);
            var previous = GetRawSource(instruction, 1);
            var nodes = Enumerable.Range(2, 8).Select(i => GetRawSource(instruction, i)).ToArray();
            var walkback = LogicalNot(Sentinel(previous));
            var scanning = Any(LogicalNot(walkback), Any(nodes.Select(node => UCmp(SpirvOp.IEqual, node, previous)).ToArray()));
            var skipLow = _module.ConstantBool(false);
            var skipHigh = skipLow;
            for (var i = 7; i >= 0; i--)
            {
                var node = nodes[i];
                var marker = LogicalAnd(Sentinel(node), LogicalNot(i >= 4 ? skipHigh : skipLow));
                skipLow = Any(skipLow, LogicalAnd(marker, LogicalNot(RayBit(node, 1))));
                if (i >= 4)
                    skipHigh = Any(skipHigh, LogicalAnd(marker, LogicalNot(RayBit(node, 2))));
                scanning = LogicalAnd(scanning, LogicalNot(LogicalAnd(walkback, UCmp(SpirvOp.IEqual, node, previous))));
                var push = LogicalAnd(scanning, LogicalNot(Any(Sentinel(node), i >= 4 ? skipHigh : skipLow)));
                var count = Field(control, 0, 5);
                var parent = Field(control, 5, 5);
                var cursor = Field(control, 10, 5);
                var index = Index(control, cursor);
                EmitConditional(LogicalAnd(push, Fits(index)), () => Store(Pointer(index), node));
                var next = BitwiseOr(control, SelectU(Equal(count, capacity), UInt(1u << 30), UInt(0)));
                next = SelectU(Equal(parent, capacity), BitwiseAnd(next, UInt(~(1u << 29))), next);
                next = SetField(next, Ext(38, _uintType, IAdd(count, UInt(1)), UInt(capacity)), 0, 5);
                next = SetField(next, Ext(38, _uintType, IAdd(parent, UInt(1)), UInt(capacity)), 5, 5);
                var advance = IAdd(cursor, UInt(1));
                next = SetField(next, SelectU(Equal(advance, capacity), UInt(0), advance), 10, 5);
                control = SelectU(push, next, control);
            }

            var remaining = Field(control, 0, 5);
            var parentDepth = Field(control, 5, 5);
            var ring = Field(control, 10, 5);
            var returning = LogicalAnd(RayBit(control, 29), Equal(parentDepth, 0));
            control = SetField(control, SelectU(returning, UInt(1), UInt(0)), 31, 1);
            control = SelectU(returning, BitwiseAnd(control, UInt(~(1u << 29))), control);
            var output = instruction.Destinations[0].Value;
            var controlRegister = instruction.Destinations[1].Value;
            EmitConditional(IsNotZero(remaining), () =>
            {
                var previousSlot = SelectU(Equal(ring, 0), UInt(capacity - 1), ISubU(ring, UInt(1)));
                var index = Index(control, previousSlot);
                var next = SetField(control, ISubU(remaining, UInt(1)), 0, 5);
                next = SetField(next, ISubU(parentDepth, UInt(1)), 5, 5);
                next = SetField(next, previousSlot, 10, 5);
                void Pop(uint node)
                {
                    var nested = RayBit(next, 29);
                    var discarded = BitwiseOr(SetField(next, Field(next, 5, 5), 0, 5), UInt(1u << 30));
                    var instance = BitwiseOr(SetField(SelectU(nested, discarded, next), UInt(0), 5, 5), UInt(1u << 29));
                    StoreV(controlRegister, SelectU(Equal(BitwiseAnd(node, UInt(7)), 6), instance, next));
                    StoreV(output, node);
                }
                EmitConditional(Fits(index), () => Pop(Load(_uintType, Pointer(index))), () => Pop(UInt(0)));
            }, () =>
            {
                StoreV(controlRegister, BitwiseAnd(control, UInt(0x5fffffff)));
                StoreV(output, SelectU(RayBit(control, 30), UInt(0xffffffff), UInt(0xfffffffe)));
            });
        }
    }
}
