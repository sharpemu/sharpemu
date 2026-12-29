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
    // One lane per record in binding 2. Words 1 and 9 hold the source address, 10-12 the group sizes
    // and 13 the thread limits offset in binding 0. Mesh records use 6-8 and 10 for primitive size, group size, parameter offset and instance packing.
    public const uint KindMesh = 3;
    public const uint KindThreads = 4;
    public const uint BatchRecords = 128;
    public const uint BatchHeaderWords = 4;
    public const uint RecordWords = 14;

    public static byte[] Create(bool batch = false)
    {
        var module = new SpirvModuleBuilder();
        module.AddCapability(SpirvCapability.Shader);
        if (batch)
        {
            module.AddCapability(SpirvCapability.Int64);
            module.AddCapability(SpirvCapability.PhysicalStorageBufferAddresses);
            module.SetPhysicalStorageBuffer64MemoryModel();
        }
        var voidType = module.TypeVoid();
        var uintType = module.TypeInt(32, false);
        var boolType = module.TypeBool();
        uint Constant(uint value) => module.Constant(uintType, value);
        uint Op(SpirvOp operation, uint left, uint right) => module.AddInstruction(operation, uintType, left, right);
        uint Cmp(SpirvOp operation, uint left, uint right) => module.AddInstruction(operation, boolType, left, right);
        uint Or(uint left, uint right) => Cmp(SpirvOp.LogicalOr, left, right);
        uint Select(uint condition, uint yes, uint no) => module.AddInstruction(SpirvOp.Select, uintType, condition, yes, no);
        uint Min(uint a, uint b) => Select(Cmp(SpirvOp.ULessThan, a, b), a, b);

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
        void Store(uint start, uint index, uint value) => Write(1, Op(SpirvOp.IAdd, start, Constant(index)), value);

        void IfElse(uint condition, Action? thenBody = null, Action? elseBody = null, bool returns = false)
        {
            var yes = module.AllocateId();
            var no = module.AllocateId();
            var merge = module.AllocateId();
            module.AddStatement(SpirvOp.SelectionMerge, merge, 0);
            module.AddStatement(SpirvOp.BranchConditional, condition, yes, no);
            module.AddLabel(yes);
            thenBody?.Invoke();
            if (returns) module.AddStatement(SpirvOp.Return);
            else module.AddStatement(SpirvOp.Branch, merge);
            module.AddLabel(no);
            elseBody?.Invoke();
            module.AddStatement(SpirvOp.Branch, merge);
            module.AddLabel(merge);
        }

        uint lane = 0;
        if (batch)
        {
            lane = module.AddGlobalVariable(module.TypePointer(SpirvStorageClass.Input, uintType), SpirvStorageClass.Input);
            module.AddDecoration(lane, SpirvDecoration.BuiltIn, (uint)SpirvBuiltIn.LocalInvocationIndex);
            var index = module.AddInstruction(SpirvOp.Load, uintType, lane);
            IfElse(Cmp(SpirvOp.UGreaterThanEqual, index, Read(2, Constant(0))), returns: true);
            record = Op(SpirvOp.IAdd, Constant(BatchHeaderWords), Op(SpirvOp.IMul, index, Constant(RecordWords)));
        }

        var kind = LoadPush(0);
        var srcOffset = LoadPush(1);
        var dstOffset = LoadPush(2);
        var limit0 = LoadPush(3);
        var limit1 = LoadPush(4);
        var limit2 = LoadPush(5);

        uint address = 0;
        uint Argument(uint index)
        {
            if (!batch) return Read(0, Op(SpirvOp.IAdd, srcOffset, Constant(index)));
            var wide = module.TypeInt(64, false);
            var pointer = module.TypePointer(SpirvStorageClass.PhysicalStorageBuffer, uintType);
            var offset = module.AddInstruction(SpirvOp.IAdd, wide, address, module.Constant64(wide, index * 4));
            return module.AddInstruction(SpirvOp.Load, uintType, module.AddInstruction(SpirvOp.ConvertUToPtr, pointer, offset), 2u, 4u);
        }

        if (batch)
        {
            address = module.AddInstruction(SpirvOp.Bitcast, module.TypeInt(64, false),
                module.AddInstruction(SpirvOp.CompositeConstruct, module.TypeVector(uintType, 2), srcOffset, LoadPush(9)));
        }

        var w0 = Argument(0);
        var w1 = Argument(1);
        var w2 = Argument(2);
        if (batch)
        {
            uint Nonzero(uint value) => Cmp(SpirvOp.INotEqual, value, Constant(0));
            uint DivideUp(uint n, uint d) => Select(Nonzero(n),
                Op(SpirvOp.IAdd, Op(SpirvOp.UDiv, Op(SpirvOp.ISub, n, Constant(1)), d), Constant(1)), Constant(0));

            IfElse(Cmp(SpirvOp.IEqual, kind, Constant(KindMesh)), () =>
            {
                var count = Min(w0, Op(SpirvOp.ISub, Constant(uint.MaxValue), w2));
                var vertices = LoadPush(6);
                var primitives = Op(SpirvOp.UDiv, count, vertices);
                var perGroup = LoadPush(7);
                var groups = DivideUp(primitives, perGroup);
                var (instanceGroups, packedInstances) = SpirvMeshIndirect.PackInstances(module, uintType, boolType, LoadPush(10), perGroup, primitives, w1);
                var total = Op(SpirvOp.UDiv, limit2, Select(Nonzero(groups), groups, Constant(1)));
                var invalid = Or(Cmp(SpirvOp.UGreaterThan, groups, limit0), Cmp(SpirvOp.UGreaterThan, instanceGroups, Min(total, limit1)));
                Store(dstOffset, 0, Select(invalid, Constant(0), groups));
                Store(dstOffset, 1, Select(invalid, Constant(0), instanceGroups));
                Store(dstOffset, 2, Constant(1));
                var parameters = LoadPush(8);
                Store(parameters, 0, Op(SpirvOp.IMul, primitives, vertices));
                Store(parameters, 1, w2);
                Store(parameters, 2, Argument(3));
                for (uint i = 3; i < 6; i++) Store(parameters, i, Constant(0));
                Store(parameters, 6, packedInstances);
            }, returns: true);

            IfElse(Cmp(SpirvOp.IEqual, kind, Constant(KindThreads)), () =>
            {
                uint[] counts = [w0, w1, w2];
                var empty = Or(Cmp(SpirvOp.IEqual, counts[0], Constant(0)), Or(Cmp(SpirvOp.IEqual, counts[1], Constant(0)),
                    Cmp(SpirvOp.IEqual, counts[2], Constant(0))));
                for (uint i = 0; i < 3; i++)
                {
                    var groups = Min(DivideUp(counts[i], LoadPush(10 + i)), LoadPush(3 + i));
                    Write(1, Op(SpirvOp.IAdd, dstOffset, LoadPush(6 + i)), Select(empty, Constant(0), groups));
                }
                var limits = LoadPush(13);
                IfElse(Cmp(SpirvOp.INotEqual, limits, Constant(uint.MaxValue)), () =>
                {
                    for (uint i = 0; i < 3; i++) Write(0, Op(SpirvOp.IAdd, limits, Constant(i)), counts[i]);
                });
            }, returns: true);
        }

        IfElse(Cmp(SpirvOp.IEqual, kind, Constant(KindDispatch)), () =>
        {
            // Any axis over the device limit invalidates the whole dispatch.
            var over = Or(Or(Cmp(SpirvOp.UGreaterThan, w0, limit0), Cmp(SpirvOp.UGreaterThan, w1, limit1)),
                Cmp(SpirvOp.UGreaterThan, w2, limit2));
            Write(1, Op(SpirvOp.IAdd, dstOffset, LoadPush(6)), Select(over, Constant(0), w0));
            Write(1, Op(SpirvOp.IAdd, dstOffset, LoadPush(7)), Select(over, Constant(0), w1));
            Write(1, Op(SpirvOp.IAdd, dstOffset, LoadPush(8)), Select(over, Constant(0), w2));
        }, () =>
        {
            var w3 = Argument(3);
            var firstAllowed = Cmp(SpirvOp.INotEqual, limit2, Constant(0));
            var instances = Select(Cmp(SpirvOp.UGreaterThan, w1, limit1), Constant(0), w1);
            void StoreInstances(uint first, uint slot)
            {
                // Without drawIndirectFirstInstance a nonzero firstInstance suppresses the draw.
                var allowed = Or(firstAllowed, Cmp(SpirvOp.IEqual, first, Constant(0)));
                Store(dstOffset, 1, Select(allowed, instances, Constant(0)));
                Store(dstOffset, slot, Select(firstAllowed, first, Constant(0)));
            }

            IfElse(Cmp(SpirvOp.IEqual, kind, Constant(KindDrawIndexed)), () =>
            {
                var w4 = Argument(4);
                var inRange = Cmp(SpirvOp.ULessThan, w2, limit0);
                var room = Select(inRange, Op(SpirvOp.ISub, limit0, w2), Constant(0));
                Write(1, dstOffset, Min(w0, room));
                Store(dstOffset, 2, Select(inRange, w2, Constant(0)));
                Store(dstOffset, 3, w3);
                StoreInstances(w4, 4);
            }, () =>
            {
                Write(1, dstOffset, Select(Cmp(SpirvOp.UGreaterThan, w0, limit0), Constant(0), w0));
                Store(dstOffset, 2, w2);
                StoreInstances(w3, 3);
            });
        });

        module.AddStatement(SpirvOp.Return);
        module.EndFunction();
        module.AddEntryPoint(SpirvExecutionModel.GLCompute, main, "main", batch ? [.. buffers, push, lane] : [.. buffers, push]);
        module.AddExecutionMode(main, SpirvExecutionMode.LocalSize, batch ? BatchRecords : 1, 1, 1);
        return module.Build();
    }
}
