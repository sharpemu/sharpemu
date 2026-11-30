// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.ShaderCompiler.Vulkan;

// Tiny 1-thread compute shader that copies and clamps GPU-written indirect command arguments from a guest
// storage buffer (binding 0) into a scratch indirect buffer (binding 1), and optionally appends a diagnostic
// record to a host-visible ring buffer (binding 2) whenever a clamp fires.
public static class SpirvIndirectGuard
{
    // Push constant layout (14 uint32 words = 56 bytes):
    // [0]  kind: 0 = DispatchIndirect (3 words), 1 = DrawIndexedIndirect (5 words), 2 = DrawIndirect (4 words)
    // [1]  srcWordOffset: dword offset in binding 0
    // [2]  dstWordOffset: dword offset in binding 1
    // [3]  limit0: dispatch physical limit for logical axis 0 | indexed boundIndexRange | auto maxVertexCount
    // [4]  limit1: dispatch physical limit for logical axis 1 | draw maxInstanceCount
    // [5]  limit2: dispatch physical limit for logical axis 2 | 0
    // [6]  axis0: dispatch physical axis for logical 0
    // [7]  axis1: dispatch physical axis for logical 1
    // [8]  axis2: dispatch physical axis for logical 2
    // [9]  logCapacity: 0 = logging disabled; power-of-two ring capacity when logging enabled
    // [10] guestAddressLo
    // [11] guestAddressHi
    // [12] shaderHashLo
    // [13] shaderHashHi
    public const uint PushWordCount = 14;
    public const uint LogHeaderWords = 4;
    public const uint LogRecordWords = 12;

    public const uint KindDispatch = 0;
    public const uint KindDrawIndexed = 1;
    public const uint KindDrawAuto = 2;

    public const uint ReasonCountClamped = 1u << 0;
    public const uint ReasonInstanceCap = 1u << 1;
    public const uint ReasonFirstIndexOutOfRange = 1u << 2;

    private const uint ScopeDevice = 1;
    private const uint SemanticsNone = 0;
    private const uint SemanticsAcquireReleaseUniform = 0x8u | 0x40u;

    public static byte[] Create()
    {
        var module = new SpirvModuleBuilder();
        module.AddCapability(SpirvCapability.Shader);
        var voidType = module.TypeVoid();
        var uintType = module.TypeInt(32, false);
        var boolType = module.TypeBool();
        uint Constant(uint value) => module.Constant(uintType, value);
        uint Op(SpirvOp operation, uint left, uint right) => module.AddInstruction(operation, uintType, left, right);
        uint Cmp(SpirvOp operation, uint left, uint right) => module.AddInstruction(operation, boolType, left, right);
        uint Or(uint left, uint right) => Cmp(SpirvOp.LogicalOr, left, right);
        uint And(uint left, uint right) => Cmp(SpirvOp.LogicalAnd, left, right);
        uint Not(uint value) => module.AddInstruction(SpirvOp.LogicalNot, boolType, value);
        uint Select(uint condition, uint yes, uint no) => module.AddInstruction(SpirvOp.Select, uintType, condition, yes, no);

        var array = module.TypeRuntimeArray(uintType);
        module.AddDecoration(array, SpirvDecoration.ArrayStride, 4);
        var structure = module.TypeStruct(array);
        module.AddDecoration(structure, SpirvDecoration.Block);
        module.AddMemberDecoration(structure, 0, SpirvDecoration.Offset, 0);
        var bufferPointer = module.TypePointer(SpirvStorageClass.StorageBuffer, structure);
        var wordPointer = module.TypePointer(SpirvStorageClass.StorageBuffer, uintType);
        var buffers = new uint[3];
        for (uint index = 0; index < buffers.Length; index++)
        {
            buffers[index] = module.AddGlobalVariable(bufferPointer, SpirvStorageClass.StorageBuffer);
            module.AddDecoration(buffers[index], SpirvDecoration.DescriptorSet, 0);
            module.AddDecoration(buffers[index], SpirvDecoration.Binding, index);
        }

        var pushArray = module.TypeArray(uintType, PushWordCount);
        module.AddDecoration(pushArray, SpirvDecoration.ArrayStride, 4);
        var pushStructure = module.TypeStruct(pushArray);
        module.AddDecoration(pushStructure, SpirvDecoration.Block);
        module.AddMemberDecoration(pushStructure, 0, SpirvDecoration.Offset, 0);
        var push = module.AddGlobalVariable(module.TypePointer(SpirvStorageClass.PushConstant, pushStructure), SpirvStorageClass.PushConstant);
        var pushWord = module.TypePointer(SpirvStorageClass.PushConstant, uintType);
        var funcWord = module.TypePointer(SpirvStorageClass.Function, uintType);

        var main = module.BeginFunction(voidType, module.TypeFunction(voidType));
        module.AddLabel();

        // All Function-scope variables must appear at the start of the entry block.
        var varReason = module.AddFunctionVariable(funcWord, Constant(0));
        var varOrig0 = module.AddFunctionVariable(funcWord, Constant(0));
        var varOrig1 = module.AddFunctionVariable(funcWord, Constant(0));
        var varOrig2 = module.AddFunctionVariable(funcWord, Constant(0));
        var varOrig3 = module.AddFunctionVariable(funcWord, Constant(0));
        var varOrig4 = module.AddFunctionVariable(funcWord, Constant(0));

        uint LoadPush(uint index) => module.AddInstruction(SpirvOp.Load, uintType,
            module.AddInstruction(SpirvOp.AccessChain, pushWord, push, Constant(0), Constant(index)));
        uint Ptr(int buffer, uint index) => module.AddInstruction(SpirvOp.AccessChain, wordPointer, buffers[buffer], Constant(0), index);
        uint Read(int buffer, uint index) => module.AddInstruction(SpirvOp.Load, uintType, Ptr(buffer, index));
        void Write(int buffer, uint index, uint value) => module.AddStatement(SpirvOp.Store, Ptr(buffer, index), value);
        uint LoadLocal(uint local) => module.AddInstruction(SpirvOp.Load, uintType, local);
        void StoreLocal(uint local, uint value) => module.AddStatement(SpirvOp.Store, local, value);

        void If(uint condition, Action thenBody)
        {
            var yes = module.AllocateId();
            var merge = module.AllocateId();
            module.AddStatement(SpirvOp.SelectionMerge, merge, 0);
            module.AddStatement(SpirvOp.BranchConditional, condition, yes, merge);
            module.AddLabel(yes);
            thenBody();
            module.AddStatement(SpirvOp.Branch, merge);
            module.AddLabel(merge);
        }

        void IfElse(uint condition, Action thenBody, Action elseBody)
        {
            var yes = module.AllocateId();
            var no = module.AllocateId();
            var merge = module.AllocateId();
            module.AddStatement(SpirvOp.SelectionMerge, merge, 0);
            module.AddStatement(SpirvOp.BranchConditional, condition, yes, no);
            module.AddLabel(yes);
            thenBody();
            module.AddStatement(SpirvOp.Branch, merge);
            module.AddLabel(no);
            elseBody();
            module.AddStatement(SpirvOp.Branch, merge);
            module.AddLabel(merge);
        }

        var kind = LoadPush(0);
        var srcOffset = LoadPush(1);
        var dstOffset = LoadPush(2);
        var limit0 = LoadPush(3);
        var limit1 = LoadPush(4);
        var limit2 = LoadPush(5);
        var logCapacity = LoadPush(9);

        IfElse(Cmp(SpirvOp.IEqual, kind, Constant(KindDispatch)), () =>
        {
            var w0 = Read(0, srcOffset);
            var w1 = Read(0, Op(SpirvOp.IAdd, srcOffset, Constant(1)));
            var w2 = Read(0, Op(SpirvOp.IAdd, srcOffset, Constant(2)));
            var over = Or(Or(Cmp(SpirvOp.UGreaterThan, w0, limit0), Cmp(SpirvOp.UGreaterThan, w1, limit1)),
                Cmp(SpirvOp.UGreaterThan, w2, limit2));
            Write(1, Op(SpirvOp.IAdd, dstOffset, LoadPush(6)), Select(over, Constant(0), w0));
            Write(1, Op(SpirvOp.IAdd, dstOffset, LoadPush(7)), Select(over, Constant(0), w1));
            Write(1, Op(SpirvOp.IAdd, dstOffset, LoadPush(8)), Select(over, Constant(0), w2));
            StoreLocal(varReason, Select(over, Constant(ReasonCountClamped), Constant(0)));
            StoreLocal(varOrig0, w0);
            StoreLocal(varOrig1, w1);
            StoreLocal(varOrig2, w2);
        }, () =>
        {
            IfElse(Cmp(SpirvOp.IEqual, kind, Constant(KindDrawIndexed)), () =>
            {
                var w0 = Read(0, srcOffset);
                var w1 = Read(0, Op(SpirvOp.IAdd, srcOffset, Constant(1)));
                var w2 = Read(0, Op(SpirvOp.IAdd, srcOffset, Constant(2)));
                var w3 = Read(0, Op(SpirvOp.IAdd, srcOffset, Constant(3)));
                var w4 = Read(0, Op(SpirvOp.IAdd, srcOffset, Constant(4)));

                var inRange = Cmp(SpirvOp.ULessThan, w2, limit0);
                var room = Select(inRange, Op(SpirvOp.ISub, limit0, w2), Constant(0));
                var indexOver = Cmp(SpirvOp.UGreaterThan, w0, room);
                var clampedIndex = Select(indexOver, room, w0);
                var clampedFirst = Select(inRange, w2, Constant(0));
                var instOver = Cmp(SpirvOp.UGreaterThan, w1, limit1);
                var clampedInst = Select(instOver, Constant(0), w1);

                Write(1, dstOffset, clampedIndex);
                Write(1, Op(SpirvOp.IAdd, dstOffset, Constant(1)), clampedInst);
                Write(1, Op(SpirvOp.IAdd, dstOffset, Constant(2)), clampedFirst);
                Write(1, Op(SpirvOp.IAdd, dstOffset, Constant(3)), w3);
                Write(1, Op(SpirvOp.IAdd, dstOffset, Constant(4)), w4);

                var firstOob = And(indexOver, Not(inRange));
                var reason = Op(SpirvOp.BitwiseOr,
                    Op(SpirvOp.BitwiseOr,
                        Select(indexOver, Constant(ReasonCountClamped), Constant(0)),
                        Select(instOver, Constant(ReasonInstanceCap), Constant(0))),
                    Select(firstOob, Constant(ReasonFirstIndexOutOfRange), Constant(0)));
                StoreLocal(varReason, reason);
                StoreLocal(varOrig0, w0);
                StoreLocal(varOrig1, w1);
                StoreLocal(varOrig2, w2);
                StoreLocal(varOrig3, w3);
                StoreLocal(varOrig4, w4);
            }, () =>
            {
                var w0 = Read(0, srcOffset);
                var w1 = Read(0, Op(SpirvOp.IAdd, srcOffset, Constant(1)));
                var w2 = Read(0, Op(SpirvOp.IAdd, srcOffset, Constant(2)));
                var w3 = Read(0, Op(SpirvOp.IAdd, srcOffset, Constant(3)));

                var vtxOver = Cmp(SpirvOp.UGreaterThan, w0, limit0);
                var clampedVtx = Select(vtxOver, Constant(0), w0);
                var instOver = Cmp(SpirvOp.UGreaterThan, w1, limit1);
                var clampedInst = Select(instOver, Constant(0), w1);

                Write(1, dstOffset, clampedVtx);
                Write(1, Op(SpirvOp.IAdd, dstOffset, Constant(1)), clampedInst);
                Write(1, Op(SpirvOp.IAdd, dstOffset, Constant(2)), w2);
                Write(1, Op(SpirvOp.IAdd, dstOffset, Constant(3)), w3);

                var reason = Op(SpirvOp.BitwiseOr,
                    Select(vtxOver, Constant(ReasonCountClamped), Constant(0)),
                    Select(instOver, Constant(ReasonInstanceCap), Constant(0)));
                StoreLocal(varReason, reason);
                StoreLocal(varOrig0, w0);
                StoreLocal(varOrig1, w1);
                StoreLocal(varOrig2, w2);
                StoreLocal(varOrig3, w3);
            });
        });

        var finalReason = LoadLocal(varReason);
        var shouldLog = And(Cmp(SpirvOp.INotEqual, finalReason, Constant(0)), Cmp(SpirvOp.INotEqual, logCapacity, Constant(0)));
        If(shouldLog, () =>
        {
            var seq = module.AddInstruction(SpirvOp.AtomicIAdd, uintType,
                Ptr(2, Constant(0)), Constant(ScopeDevice), Constant(SemanticsNone), Constant(1));
            var mask = Op(SpirvOp.ISub, logCapacity, Constant(1));
            var slot = Op(SpirvOp.BitwiseAnd, seq, mask);
            var entry = Op(SpirvOp.IAdd, Constant(LogHeaderWords), Op(SpirvOp.IMul, slot, Constant(LogRecordWords)));

            var kindAndReason = Op(SpirvOp.BitwiseOr, kind, Op(SpirvOp.ShiftLeftLogical, finalReason, Constant(16)));
            Write(2, Op(SpirvOp.IAdd, entry, Constant(1)), kindAndReason);
            Write(2, Op(SpirvOp.IAdd, entry, Constant(2)), LoadPush(10));
            Write(2, Op(SpirvOp.IAdd, entry, Constant(3)), LoadPush(11));
            Write(2, Op(SpirvOp.IAdd, entry, Constant(4)), LoadPush(12));
            Write(2, Op(SpirvOp.IAdd, entry, Constant(5)), LoadPush(13));
            Write(2, Op(SpirvOp.IAdd, entry, Constant(6)), LoadLocal(varOrig0));
            Write(2, Op(SpirvOp.IAdd, entry, Constant(7)), LoadLocal(varOrig1));
            Write(2, Op(SpirvOp.IAdd, entry, Constant(8)), LoadLocal(varOrig2));
            Write(2, Op(SpirvOp.IAdd, entry, Constant(9)), LoadLocal(varOrig3));
            Write(2, Op(SpirvOp.IAdd, entry, Constant(10)), LoadLocal(varOrig4));
            Write(2, Op(SpirvOp.IAdd, entry, Constant(11)), limit0);

            module.AddStatement(SpirvOp.MemoryBarrier, Constant(ScopeDevice), Constant(SemanticsAcquireReleaseUniform));
            Write(2, entry, Op(SpirvOp.IAdd, seq, Constant(1)));
        });

        module.AddStatement(SpirvOp.Return);
        module.EndFunction();
        module.AddEntryPoint(SpirvExecutionModel.GLCompute, main, "main", [.. buffers, push]);
        module.AddExecutionMode(main, SpirvExecutionMode.LocalSize, 1, 1, 1);
        return module.Build();
    }
}
