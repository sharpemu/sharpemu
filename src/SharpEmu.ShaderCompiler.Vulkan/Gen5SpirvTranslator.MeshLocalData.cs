// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.ShaderCompiler;

namespace SharpEmu.ShaderCompiler.Vulkan;

public static partial class Gen5SpirvTranslator
{
    private sealed partial class CompilationContext
    {
        private const uint DeviceScope = 1;
        private const uint AcquireBuffer = 0x42;
        private const uint ReleaseBuffer = 0x44;

        private uint _meshLocalDataSlot;
        private uint _coherentWordPointer;

        // Acquire and release of workgroup memory, and of buffers when the local data share lives in one.

        private void DeclareMeshLocalDataPool()
        {
            _ldsRingBase = _module.AddGlobalVariable(_module.TypePointer(SpirvStorageClass.Private, _ulongType),
                SpirvStorageClass.Private, _module.Constant64(_ulongType, 0));
            _module.AddName(_ldsRingBase, "meshLocalData");
            _interfaces.Add(_ldsRingBase);
            _meshLocalDataSlot = _module.AddGlobalVariable(
                _module.TypePointer(SpirvStorageClass.Workgroup, _uintType), SpirvStorageClass.Workgroup);
            _interfaces.Add(_meshLocalDataSlot);
            var word = _module.TypeStruct(_uintType);
            _module.AddDecoration(word, SpirvDecoration.Block);
            _module.AddMemberDecoration(word, 0, SpirvDecoration.Offset, 0);
            _module.AddMemberDecoration(word, 0, SpirvDecoration.Coherent);
            _coherentWordPointer = _module.TypePointer(SpirvStorageClass.PhysicalStorageBuffer, word);
            _ldsElementPointer = _physicalUintPointer;
        }

        private uint MeshLocalDataPointer(uint index) => CoherentWord(IAdd64(Load(_ulongType, _ldsRingBase), Widen(ShiftLeftLogical(index, UInt(2)))));

        private uint CoherentWord(uint address)
        {
            var pointer = _module.AddInstruction(SpirvOp.AccessChain, _physicalUintPointer,
                _module.AddInstruction(SpirvOp.ConvertUToPtr, _coherentWordPointer, address), UInt(0));
            _alignedPointers.Add(pointer);
            return pointer;
        }

        private uint MeshLocalDataPoolAddress(uint offset) => IAdd64(_module.AddInstruction(SpirvOp.ShiftLeftLogical, _ulongType,
            Widen(LoadShaderDataDword(UInt(_request.Bindings.MeshLocalDataPoolDword))), ULong(MeshLocalDataPool.AddressShift)), ULong(offset));

        private uint MeshLocalDataFlag(uint slot) =>
            CoherentWord(IAdd64(MeshLocalDataPoolAddress(MeshLocalDataPool.FlagsOffset), Widen(ShiftLeftLogical(slot, UInt(2)))));

        private void AcquireMeshLocalDataSlot()
        {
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
            var attempt = _module.AddInstruction(SpirvOp.AtomicIAdd, _uintType, CoherentWord(MeshLocalDataPoolAddress(0)),
                UInt(DeviceScope), UInt(0), UInt(1));
            var slot = BitwiseAnd(attempt, UInt(MeshLocalDataPool.SlotCount - 1));
            var taken = _module.AddInstruction(SpirvOp.AtomicExchange, _uintType, MeshLocalDataFlag(slot),
                UInt(DeviceScope), UInt(AcquireBuffer), UInt(1));
            _module.AddStatement(SpirvOp.BranchConditional, IsNotZero(taken), next, merge);
            _module.AddLabel(next);
            _module.AddStatement(SpirvOp.Branch, header);
            _module.AddLabel(merge);
            Store(_meshLocalDataSlot, slot);
        }

        private void SelectMeshLocalDataSlot() => Store(_ldsRingBase, IAdd64(MeshLocalDataPoolAddress(MeshLocalDataPool.DataOffset),
            _module.AddInstruction(SpirvOp.IMul, _ulongType, Widen(Load(_uintType, _meshLocalDataSlot)), ULong(MeshLocalDataPool.SlotBytes))));

        // Every invocation has passed the barrier after its last use of the slot.
        private void ReleaseMeshLocalDataSlot() =>
            EmitConditional(_module.AddInstruction(SpirvOp.IEqual, _boolType, Load(_uintType, _localInvocationIndexInput), UInt(0)), () =>
                _module.AddStatement(SpirvOp.AtomicStore, MeshLocalDataFlag(Load(_uintType, _meshLocalDataSlot)),
                    UInt(DeviceScope), UInt(ReleaseBuffer), UInt(0)));
    }
}
