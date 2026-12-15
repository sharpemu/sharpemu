// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.ShaderCompiler.Vulkan;

public static partial class Gen5SpirvTranslator
{
    private sealed partial class CompilationContext
    {
        // These virtual segments are outside the guest global address space.
        private const ulong SharedApertureBase = Gen5InlineConstants.SharedApertureBase;
        private const ulong PrivateApertureBase = Gen5InlineConstants.PrivateApertureBase;

        private uint EmitPackedIntegerAddSubtract(Gen5ShaderInstruction instruction)
        {
            var control = (Gen5Vop3pControl)instruction.Control!;
            uint Half(bool high)
            {
                uint Operand(int index)
                {
                    var mask = high ? control.OpSelHiMask : control.OpSelMask;
                    var negate = high ? control.NegHiMask : control.NegLoMask;
                    var offset = (mask & (1u << index)) != 0 ? 16 : 0;
                    var raw = GetRawSource(instruction, index);
                    if ((negate & (1u << index)) != 0)
                    {
                        // The negate bit flips bit 15 of the selected half, as for the other packed ops.
                        raw = BitwiseXor(raw, UInt(0x8000u << offset));
                    }

                    var value = _module.AddInstruction(SpirvOp.BitFieldSExtract, _intType,
                        Bitcast(_intType, raw), UInt((uint)offset), UInt(16));
                    return value;
                }
                var value = _module.AddInstruction(instruction.Opcode == "VPkAddI16" ? SpirvOp.IAdd : SpirvOp.ISub,
                    _intType, Operand(0), Operand(1));
                if (control.Clamp)
                    value = Ext(45, _intType, value, Bitcast(_intType, UInt(0xFFFF8000)), Bitcast(_intType, UInt(0x7FFF)));
                return BitwiseAnd(Bitcast(_uintType, value), UInt(0xFFFF));
            }
            return BitwiseOr(Half(false), ShiftLeftLogical(Half(true), UInt(16)));
        }

        private bool TryEmitFlatDwordMemory(Gen5ShaderInstruction instruction, Gen5GlobalMemoryControl control, out string error)
        {
            var address = IAdd64(Pair64(LoadV(control.VectorAddress), LoadV(control.VectorAddress + 1)),
                SignedOffset64(control.OffsetBytes));
            var segment = And64(address, ULong(0xFFFFFFFF00000000));
            var shared = _module.AddInstruction(SpirvOp.IEqual, _boolType, segment, ULong(SharedApertureBase));
            var privateMemory = _module.AddInstruction(SpirvOp.IEqual, _boolType, segment, ULong(PrivateApertureBase));
            shared = _module.AddInstruction(SpirvOp.LogicalOr, _boolType, shared,
                _module.AddInstruction(SpirvOp.IEqual, _boolType, segment, ULong(Gen5InlineConstants.SharedFlatApertureBase)));
            privateMemory = _module.AddInstruction(SpirvOp.LogicalOr, _boolType, privateMemory,
                _module.AddInstruction(SpirvOp.IEqual, _boolType, segment, ULong(Gen5InlineConstants.PrivateFlatApertureBase)));
            var local = _module.AddInstruction(SpirvOp.LogicalOr, _boolType, shared, privateMemory);
            var success = true;
            var failure = string.Empty;
            EmitConditional(local, () => EmitExecConditional(() =>
            {
                var offset = _module.AddInstruction(SpirvOp.UConvert, _uintType, address);
                EmitConditional(shared,
                    () => EmitFlatSharedDwords(control, offset, instruction.Opcode.StartsWith("FlatStore", StringComparison.Ordinal)),
                    () => EmitFlatScratchDwords(instruction, control, offset));
            }), () =>
            {
                // Invalid segments must not alias global memory after address truncation.
                EmitConditional(ULessThan64(address, ULong(1ul << 48)), () =>
                {
                    success = TryEmitLayoutGlobalMemory(instruction with { Opcode = "Global" + instruction.Opcode[4..] },
                        control with { UsesFlatAddress = false, ScalarAddress = 125 }, out failure);
                }, () => EmitExecConditional(() =>
                {
                    if (instruction.Opcode.StartsWith("FlatLoad", StringComparison.Ordinal))
                        for (uint index = 0; index < control.DwordCount; index++)
                            StoreV(control.DestinationVectorRegister + index, UInt(0));
                }));
            });
            error = failure;
            return success;
        }

        // A FLAT access through the shared aperture is a DS access at the aperture offset: the same bound, checked over the whole
        // operand as LoadLds does. With an unknown allocation the backing array bounds it. The caller has checked EXEC.
        private void EmitFlatSharedDwords(Gen5GlobalMemoryControl control, uint offset, bool store)
        {
            var index = ShiftRightLogical(offset, UInt(2));
            var dwords = (int)control.DwordCount;
            var count = _ldsGuestDwords != 0 ? _ldsGuestDwords : _ldsDwordCount;
            // The operand's last byte must lie inside: a FLAT offset need not be dword aligned, and one at byte 1021 of 1 KiB
            // has an in-range dword index but ends past the allocation. No array to bound it (the tessellation LDS ring):
            // reads return 0 and writes are dropped, as before.
            var operandBytes = control.DwordCount * sizeof(uint);
            var inRange = count * sizeof(uint) < operandBytes ? _module.ConstantBool(false)
                : UCmp(SpirvOp.ULessThan, offset, UInt(count * sizeof(uint) - operandBytes + 1));
            if (store)
            {
                var values = Enumerable.Range(0, dwords).Select(dword => LoadV(control.SourceVectorRegister + (uint)dword)).ToArray();
                EmitConditional(inRange, () => StoreLdsWords(index, values));
                return;
            }

            var loaded = LoadLdsWhen(index, dwords, inRange);
            for (var dword = 0; dword < dwords; dword++)
                StoreV(control.DestinationVectorRegister + (uint)dword, loaded[dword]);
        }

        private void EmitFlatScratchDwords(Gen5ShaderInstruction instruction, Gen5GlobalMemoryControl control, uint offset)
        {
            var count = _scratchDwordCount;
            var store = instruction.Opcode.StartsWith("FlatStore", StringComparison.Ordinal);
            for (uint index = 0; index < control.DwordCount; index++)
            {
                var byteOffset = IAdd64(Widen(offset), ULong(index * 4ul));
                var valid = ULessThan64(IAdd64(byteOffset, ULong(3)), ULong(count * 4ul));
                if (!store) StoreV(control.DestinationVectorRegister + index, UInt(0));
                if (count == 0) continue;
                var component = index;
                EmitConditional(valid, () =>
                {
                    var pointer = ScratchPointer(offset, component * 4);
                    if (store)
                    {
                        Store(pointer, LoadV(control.SourceVectorRegister + component));
                    }
                    else
                    {
                        StoreV(control.DestinationVectorRegister + component, Load(_uintType, pointer));
                    }
                });
            }
        }
    }
}
