// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.ShaderCompiler;

namespace SharpEmu.ShaderCompiler.Vulkan;

public static partial class Gen5SpirvTranslator
{
    private sealed partial class CompilationContext
    {
        private uint _ldsSpillSlot;

        // The first invocation starts at the slot selected by its workgroup ID and probes for a free slot. If all slots are
        // occupied, it waits for a workgroup to finish and release one.
        private void EmitLdsSpillAcquire()
        {
            if (_ldsSpillBase == 0)
            {
                return;
            }

            _ldsSpillSlot = _module.AddGlobalVariable(_module.TypePointer(SpirvStorageClass.Workgroup, _uintType), SpirvStorageClass.Workgroup);
            _module.AddName(_ldsSpillSlot, "ldsSpillSlot");
            _interfaces.Add(_ldsSpillSlot);
            var candidate = _module.AddGlobalVariable(_privateUintPointer, SpirvStorageClass.Private, UInt(0));
            _interfaces.Add(candidate);
            EmitConditional(IsFirstSpillInvocation(), () =>
            {
                var group = Load(_uvec3Type, _workGroupIdInput);
                var start = IAdd(IAdd(_module.AddInstruction(SpirvOp.CompositeExtract, _uintType, group, 0),
                    _module.AddInstruction(SpirvOp.CompositeExtract, _uintType, group, 1)),
                    _module.AddInstruction(SpirvOp.CompositeExtract, _uintType, group, 2));
                Store(candidate, BitwiseAnd(start, UInt(LocalDataShareSpill.SlotCount - 1)));
                var header = _module.AllocateId();
                var body = _module.AllocateId();
                var next = _module.AllocateId();
                var merge = _module.AllocateId();
                _module.AddStatement(SpirvOp.Branch, header);
                _module.DeclareLoopHeader(header);
                _module.AddLabel(header);
                _module.AddStatement(SpirvOp.LoopMerge, merge, next, 0);
                _module.AddStatement(SpirvOp.Branch, body);
                _module.AddLabel(body);
                var slot = Load(_uintType, candidate);
                // Acquire: the slot's previous workgroup has finished with it (EmitLdsSpillRelease).
                var previous = _module.AddInstruction(SpirvOp.AtomicCompareExchange, _uintType, SpillFlagPointer(slot),
                    UInt(1), UInt(0x42), UInt(0x40), UInt(1), UInt(0));
                Store(_ldsSpillSlot, slot);
                Store(candidate, BitwiseAnd(IAdd(slot, UInt(1)), UInt(LocalDataShareSpill.SlotCount - 1)));
                _module.AddStatement(SpirvOp.BranchConditional, Equal(previous, 0), merge, next);
                _module.AddLabel(next);
                _module.AddStatement(SpirvOp.Branch, header);
                _module.AddLabel(merge);
            });
            _module.AddStatement(SpirvOp.ControlBarrier, UInt(2), UInt(2), UInt(0x8 | LdsMemorySemantics));
            Store(_ldsSpillBase, _module.AddInstruction(SpirvOp.IMul, _uintType, Load(_uintType, _ldsSpillSlot),
                UInt(LocalDataShareSpill.SlotDwords)));
        }

        // Every invocation has finished with the slot's words before the first one frees it.
        private void EmitLdsSpillRelease()
        {
            if (_ldsSpillBase == 0)
            {
                return;
            }

            _module.AddStatement(SpirvOp.ControlBarrier, UInt(2), UInt(2), UInt(0x8 | LdsMemorySemantics));
            EmitConditional(IsFirstSpillInvocation(), () => _module.AddInstruction(SpirvOp.AtomicExchange, _uintType,
                SpillFlagPointer(Load(_uintType, _ldsSpillSlot)), UInt(1), UInt(0x44), UInt(0)));
        }

        private uint SpillFlagPointer(uint slot) => BlockWordPointer(_ldsSpill, IAdd(slot, UInt(LocalDataShareSpill.FlagDword)));

        private uint IsFirstSpillInvocation()
        {
            if (_localInvocationIndexInput == 0)
            {
                _localInvocationIndexInput = _module.AddGlobalVariable(
                    _module.TypePointer(SpirvStorageClass.Input, _uintType), SpirvStorageClass.Input);
                _module.AddDecoration(_localInvocationIndexInput, SpirvDecoration.BuiltIn, (uint)SpirvBuiltIn.LocalInvocationIndex);
                _interfaces.Add(_localInvocationIndexInput);
            }

            return Equal(Load(_uintType, _localInvocationIndexInput), 0);
        }
    }
}
