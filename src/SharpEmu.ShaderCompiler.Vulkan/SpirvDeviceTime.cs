// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.ShaderCompiler.Vulkan;

public static class SpirvDeviceTime
{
    public const uint Lines = 3;
    public const uint LineWords = 6;
    public const uint PushWords = Lines * LineWords + 2;

    public static byte[] Create()
    {
        var module = new SpirvModuleBuilder();
        module.AddCapability(SpirvCapability.Shader);
        module.AddCapability(SpirvCapability.Int64);
        var voidType = module.TypeVoid();
        var word = module.TypeInt(32, false);
        var wide = module.TypeInt(64, false);
        var boolean = module.TypeBool();
        uint Constant(uint value) => module.Constant(word, value);
        uint Wide(SpirvOp op, uint a, uint b) => module.AddInstruction(op, wide, a, b);
        uint Select(uint condition, uint a, uint b) => module.AddInstruction(SpirvOp.Select, wide, condition, a, b);
        var half = Constant(32);
        var zero = module.Constant64(wide, 0);
        var lowMask = module.Constant64(wide, uint.MaxValue);
        uint Low(uint value) => Wide(SpirvOp.BitwiseAnd, value, lowMask);
        uint High(uint value) => Wide(SpirvOp.ShiftRightLogical, value, half);
        uint Join(uint low, uint high) => Wide(SpirvOp.BitwiseOr, module.AddInstruction(SpirvOp.UConvert, wide, low),
            Wide(SpirvOp.ShiftLeftLogical, module.AddInstruction(SpirvOp.UConvert, wide, high), half));
        uint Scale(uint steps, uint rate)
        {
            var (stepsLow, stepsHigh, rateLow, rateHigh) = (Low(steps), High(steps), Low(rate), High(rate));
            var middle = Wide(SpirvOp.IAdd, Wide(SpirvOp.IMul, stepsLow, rateHigh), Wide(SpirvOp.IMul, stepsHigh, rateLow));
            var ends = Wide(SpirvOp.IAdd, High(Wide(SpirvOp.IMul, stepsLow, rateLow)),
                Wide(SpirvOp.ShiftLeftLogical, Wide(SpirvOp.IMul, stepsHigh, rateHigh), half));
            return Wide(SpirvOp.IAdd, middle, ends);
        }

        var array = module.TypeRuntimeArray(word);
        module.AddDecoration(array, SpirvDecoration.ArrayStride, 4);
        var structure = module.TypeStruct(array);
        module.AddDecoration(structure, SpirvDecoration.Block);
        module.AddMemberDecoration(structure, 0, SpirvDecoration.Offset, 0);
        var times = module.AddGlobalVariable(module.TypePointer(SpirvStorageClass.StorageBuffer, structure), SpirvStorageClass.StorageBuffer);
        module.AddDecoration(times, SpirvDecoration.DescriptorSet, 0);
        module.AddDecoration(times, SpirvDecoration.Binding, 0);
        var wordPointer = module.TypePointer(SpirvStorageClass.StorageBuffer, word);
        var pushArray = module.TypeArray(word, PushWords);
        module.AddDecoration(pushArray, SpirvDecoration.ArrayStride, 4);
        var pushStructure = module.TypeStruct(pushArray);
        module.AddDecoration(pushStructure, SpirvDecoration.Block);
        module.AddMemberDecoration(pushStructure, 0, SpirvDecoration.Offset, 0);
        var push = module.AddGlobalVariable(module.TypePointer(SpirvStorageClass.PushConstant, pushStructure), SpirvStorageClass.PushConstant);
        var pushPointer = module.TypePointer(SpirvStorageClass.PushConstant, word);

        var main = module.BeginFunction(voidType, module.TypeFunction(voidType));
        module.AddLabel();
        uint Push(uint index) => module.AddInstruction(SpirvOp.Load, word,
            module.AddInstruction(SpirvOp.AccessChain, pushPointer, push, Constant(0), Constant(index)));
        uint WidePush(uint index) => Join(Push(index), Push(index + 1));
        var first = Push(Lines * LineWords);
        var unused = Push(Lines * LineWords + 1);
        var lowAddress = module.AddInstruction(SpirvOp.AccessChain, wordPointer, times, Constant(0), first);
        var highAddress = module.AddInstruction(SpirvOp.AccessChain, wordPointer, times, Constant(0),
            module.AddInstruction(SpirvOp.IAdd, word, first, Constant(1)));
        var time = Join(module.AddInstruction(SpirvOp.Load, word, lowAddress), module.AddInstruction(SpirvOp.Load, word, highAddress));
        var result = zero;
        for (var line = (int)Lines - 1; line >= 0; line--)
        {
            var index = (uint)line * LineWords;
            var (start, value, rate) = (WidePush(index), WidePush(index + 2), WidePush(index + 4));
            var steps = Wide(SpirvOp.ShiftRightArithmetic, Wide(SpirvOp.ShiftLeftLogical, Wide(SpirvOp.ISub, time, start), unused), unused);
            var behind = module.AddInstruction(SpirvOp.SGreaterThanEqual, boolean, steps, zero);
            var after = Wide(SpirvOp.IAdd, value, Scale(steps, rate));
            result = line == Lines - 1
                ? Select(behind, after, Wide(SpirvOp.ISub, value, Scale(Wide(SpirvOp.ISub, zero, steps), rate)))
                : Select(behind, after, result);
        }

        module.AddStatement(SpirvOp.Store, lowAddress, module.AddInstruction(SpirvOp.UConvert, word, result));
        module.AddStatement(SpirvOp.Store, highAddress, module.AddInstruction(SpirvOp.UConvert, word, High(result)));
        module.AddStatement(SpirvOp.Return);
        module.EndFunction();
        module.AddEntryPoint(SpirvExecutionModel.GLCompute, main, "main", [times, push]);
        module.AddExecutionMode(main, SpirvExecutionMode.LocalSize, 1, 1, 1);
        return module.Build();
    }
}
