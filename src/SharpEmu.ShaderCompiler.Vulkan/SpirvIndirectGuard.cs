// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.ShaderCompiler.Vulkan;

// Copies and clamps GPU-written indirect arguments from guest storage (binding 0) to scratch (binding 1).
public static class SpirvIndirectGuard
{
    // Push constant layout (9 uint32 words = 36 bytes):
    // [0]  kind: 0 = DispatchIndirect (3 words), 1 = DrawIndexedIndirect (5 words), 2 = DrawIndirect (4 words)
    // [1]  srcWordOffset: dword offset in binding 0
    // [2]  dstWordOffset: dword offset in binding 1
    // [3]  limit0: dispatch physical limit for logical axis 0 | indexed boundIndexRange | auto maxVertexCount
    // [4]  limit1: dispatch physical limit for logical axis 1 | draw maxInstanceCount
    // [5]  limit2: dispatch physical limit for logical axis 2 | draws: 1 when the device takes a nonzero firstInstance
    //      (drawIndirectFirstInstance); 0 makes firstInstance 0, and a record that starts at a nonzero instance draws
    //      nothing (no instance), since it cannot draw the instances it names
    // [6]  axis0: dispatch physical axis for logical 0
    // [7]  axis1: dispatch physical axis for logical 1
    // [8]  axis2: dispatch physical axis for logical 2
    public const uint PushWordCount = 9;
    public const uint KindDispatch = 0;
    public const uint KindDrawIndexed = 1;
    public const uint KindDrawAuto = 2;
    // The batch variant runs one workgroup per record and reads its words from binding 2 instead of the push constants:
    // word 0 holds the record count, record i starts at word BatchHeaderWords + i * PushWordCount.
    public const uint BatchHeaderWords = 4;

    public static byte[] Create(bool batch = false)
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
        uint Select(uint condition, uint yes, uint no) => module.AddInstruction(SpirvOp.Select, uintType, condition, yes, no);

        var array = module.TypeRuntimeArray(uintType);
        module.AddDecoration(array, SpirvDecoration.ArrayStride, 4);
        var structure = module.TypeStruct(array);
        module.AddDecoration(structure, SpirvDecoration.Block);
        module.AddMemberDecoration(structure, 0, SpirvDecoration.Offset, 0);
        var bufferPointer = module.TypePointer(SpirvStorageClass.StorageBuffer, structure);
        var wordPointer = module.TypePointer(SpirvStorageClass.StorageBuffer, uintType);
        var buffers = new uint[batch ? 3 : 2];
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

        var main = module.BeginFunction(voidType, module.TypeFunction(voidType));
        module.AddLabel();

        uint record = 0;
        uint LoadPush(uint index) => batch
            ? Read(2, Op(SpirvOp.IAdd, record, Constant(index)))
            : module.AddInstruction(SpirvOp.Load, uintType,
                module.AddInstruction(SpirvOp.AccessChain, pushWord, push, Constant(0), Constant(index)));
        uint Ptr(int buffer, uint index) => module.AddInstruction(SpirvOp.AccessChain, wordPointer, buffers[buffer], Constant(0), index);
        uint Read(int buffer, uint index) => module.AddInstruction(SpirvOp.Load, uintType, Ptr(buffer, index));
        void Write(int buffer, uint index, uint value) => module.AddStatement(SpirvOp.Store, Ptr(buffer, index), value);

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

        uint workgroup = 0;
        uint unused = 0;
        if (batch)
        {
            var vector = module.TypeVector(uintType, 3);
            workgroup = module.AddGlobalVariable(module.TypePointer(SpirvStorageClass.Input, vector), SpirvStorageClass.Input);
            module.AddDecoration(workgroup, SpirvDecoration.BuiltIn, (uint)SpirvBuiltIn.WorkgroupId);
            var index = module.AddInstruction(SpirvOp.CompositeExtract, uintType,
                module.AddInstruction(SpirvOp.Load, vector, workgroup), 0);
            var used = module.AllocateId();
            unused = module.AllocateId();
            var isUsed = Cmp(SpirvOp.ULessThan, index, Read(2, Constant(0)));
            module.AddStatement(SpirvOp.SelectionMerge, unused, 0);
            module.AddStatement(SpirvOp.BranchConditional, isUsed, used, unused);
            module.AddLabel(used);
            record = Op(SpirvOp.IAdd, Constant(BatchHeaderWords), Op(SpirvOp.IMul, index, Constant(PushWordCount)));
        }

        var kind = LoadPush(0);
        var firstInstanceAllowed = Cmp(SpirvOp.INotEqual, LoadPush(5), Constant(0));

        // A draw's instance count and firstInstance: without drawIndirectFirstInstance a nonzero firstInstance draws no
        // instance, and firstInstance is always 0.
        (uint Instances, uint First) FirstInstance(uint instances, uint first)
        {
            var blocked = Cmp(SpirvOp.LogicalAnd, module.AddInstruction(SpirvOp.LogicalNot, boolType, firstInstanceAllowed),
                Cmp(SpirvOp.INotEqual, first, Constant(0)));
            return (Select(blocked, Constant(0), instances), Select(firstInstanceAllowed, first, Constant(0)));
        }

        var srcOffset = LoadPush(1);
        var dstOffset = LoadPush(2);
        var limit0 = LoadPush(3);
        var limit1 = LoadPush(4);
        var limit2 = LoadPush(5);

        IfElse(Cmp(SpirvOp.IEqual, kind, Constant(KindDispatch)), () =>
        {
            var w0 = Read(0, srcOffset);
            var w1 = Read(0, Op(SpirvOp.IAdd, srcOffset, Constant(1)));
            var w2 = Read(0, Op(SpirvOp.IAdd, srcOffset, Constant(2)));
            // Any axis over the device limit invalidates the whole dispatch.
            var over = Or(Or(Cmp(SpirvOp.UGreaterThan, w0, limit0), Cmp(SpirvOp.UGreaterThan, w1, limit1)),
                Cmp(SpirvOp.UGreaterThan, w2, limit2));
            Write(1, Op(SpirvOp.IAdd, dstOffset, LoadPush(6)), Select(over, Constant(0), w0));
            Write(1, Op(SpirvOp.IAdd, dstOffset, LoadPush(7)), Select(over, Constant(0), w1));
            Write(1, Op(SpirvOp.IAdd, dstOffset, LoadPush(8)), Select(over, Constant(0), w2));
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
                var (instances, firstInstance) = FirstInstance(Select(instOver, Constant(0), w1), w4);

                Write(1, dstOffset, clampedIndex);
                Write(1, Op(SpirvOp.IAdd, dstOffset, Constant(1)), instances);
                Write(1, Op(SpirvOp.IAdd, dstOffset, Constant(2)), clampedFirst);
                Write(1, Op(SpirvOp.IAdd, dstOffset, Constant(3)), w3);
                Write(1, Op(SpirvOp.IAdd, dstOffset, Constant(4)), firstInstance);
            }, () =>
            {
                var w0 = Read(0, srcOffset);
                var w1 = Read(0, Op(SpirvOp.IAdd, srcOffset, Constant(1)));
                var w2 = Read(0, Op(SpirvOp.IAdd, srcOffset, Constant(2)));
                var w3 = Read(0, Op(SpirvOp.IAdd, srcOffset, Constant(3)));

                var vtxOver = Cmp(SpirvOp.UGreaterThan, w0, limit0);
                var clampedVtx = Select(vtxOver, Constant(0), w0);
                var instOver = Cmp(SpirvOp.UGreaterThan, w1, limit1);
                var (instances, firstInstance) = FirstInstance(Select(instOver, Constant(0), w1), w3);

                Write(1, dstOffset, clampedVtx);
                Write(1, Op(SpirvOp.IAdd, dstOffset, Constant(1)), instances);
                Write(1, Op(SpirvOp.IAdd, dstOffset, Constant(2)), w2);
                Write(1, Op(SpirvOp.IAdd, dstOffset, Constant(3)), firstInstance);
            });
        });

        if (batch)
        {
            module.AddStatement(SpirvOp.Branch, unused);
            module.AddLabel(unused);
        }

        module.AddStatement(SpirvOp.Return);
        module.EndFunction();
        module.AddEntryPoint(SpirvExecutionModel.GLCompute, main, "main", batch ? [.. buffers, push, workgroup] : [.. buffers, push]);
        module.AddExecutionMode(main, SpirvExecutionMode.LocalSize, 1, 1, 1);
        return module.Build();
    }
}
