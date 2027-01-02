// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.ShaderCompiler;

namespace SharpEmu.GnmMode.Shaders;

internal static class GcnWordCopy
{
    internal const uint MaximumCodeBytes = 0x140;

    private const uint VccHigh = 107;
    private const uint Memory = 124;
    private const uint Zero = 128;
    private const uint ThreadsPerGroup = 192;
    private const int RecordCountWord = 2;

    private const int GroupStart = 0;
    private const int CountLoad = 1;
    private const int ThreadIndex = 2;
    private const int CountTest = 3;
    private const int Branch = 4;
    private const int ModulusLoad = 5;
    private const int Conversion = 6;
    private const int ModulusTest = 26;
    private const int Remainder = 30;
    private const int Load = 31;
    private const int RecordTest = 32;
    private const int Store = 33;
    private const int End = 34;
    private static readonly int[] ModulusUses = [10, 19, 21, 29];

    private static readonly string[] Opcodes =
    [
        "SMulI32", "SBufferLoadDword", "VAddI32", GcnAluLowering.CompareExec + "GtU32", "SCbranchExecz", "SBufferLoadDword",
        "VCvtF32U32", "VRcpIflagF32", "VMulF32", "VCvtU32F32", "VMadU64U32", "VCmpNeI32", "VSubI32", "VCndmaskB32", "VMulHiU32",
        "VSubI32", "VAddI32", "VCndmaskB32", "VMulHiU32", "VMulLoU32", "VSubI32", "VCmpLeU32", "VCmpGeU32", "SAndB64",
        "VAddcU32", "VAddcU32", "SCmpLgI32", "SCselectB64", "VCndmaskB32", "VMulLoI32", "VSubI32",
        "BufferLoadFormatX", GcnAluLowering.CompareExec + "GtU32", "BufferStoreFormatX", "SEndpgm",
    ];

    private const int MaskedLoad = 7;
    private const int MaskedRecordTest = 8;
    private const int MaskedStore = 9;
    private const int MaskedEnd = 10;
    private const int Masking = 6;

    private static readonly string[] MaskedOpcodes =
    [
        "SMulI32", "SBufferLoadDword", "VAddI32", GcnAluLowering.CompareExec + "GtU32", "SCbranchExecz", "SBufferLoadDword",
        "VAndB32", "BufferLoadFormatX", GcnAluLowering.CompareExec + "GtU32", "BufferStoreFormatX", "SEndpgm",
    ];

    public static BoundedCopy? Detect(Gen5ShaderProgram program) => DetectModulo(program) ?? DetectMasked(program);

    private static BoundedCopy? DetectMasked(Gen5ShaderProgram program)
    {
        if (Match(program.Instructions, MaskedOpcodes) is not { } code ||
            code[GroupStart].Destinations is not [{ Kind: Gen5OperandKind.ScalarRegister } start] ||
            code[GroupStart].Sources is not [{ Kind: Gen5OperandKind.ScalarRegister } group, { Kind: Gen5OperandKind.EncodedConstant, Value: ThreadsPerGroup }] ||
            code[ThreadIndex].Destinations is not [{ Kind: Gen5OperandKind.VectorRegister } index, ..] ||
            code[ThreadIndex].Sources is not [{ Kind: Gen5OperandKind.ScalarRegister } added, { Kind: Gen5OperandKind.VectorRegister, Value: 0 }] ||
            added.Value != start.Value ||
            !TryReadConstant(code[CountLoad], out var count, out var constants, out var countOffset) ||
            !TryReadConstant(code[ModulusLoad], out var mask, out var maskConstants, out var maskOffset) ||
            maskConstants != constants || count == start.Value ||
            !TryReadBound(code[CountTest], index.Value, out var limit) || limit != count ||
            code[Masking].Destinations is not [{ Kind: Gen5OperandKind.VectorRegister } masked] ||
            code[Masking].Sources is not [{ Kind: Gen5OperandKind.ScalarRegister } applied, { Kind: Gen5OperandKind.VectorRegister } dividend] ||
            applied.Value != mask || dividend.Value != index.Value ||
            !TryReadAccess(code[MaskedLoad], out var load) || !TryReadAccess(code[MaskedStore], out var store) ||
            load.VectorAddress != masked.Value || store.VectorAddress != index.Value || store.VectorData != load.VectorData ||
            !TryReadBound(code[MaskedRecordTest], index.Value, out var records) || records != store.ScalarResource + RecordCountWord ||
            code[Branch].Pc + sizeof(uint) + (uint)((short)code[Branch].Words[0] * sizeof(uint)) != code[MaskedEnd].Pc)
            return null;

        if (WritesVector(code, ThreadIndex + 1, MaskedStore, index.Value) || WritesVector(code, MaskedLoad + 1, MaskedStore, store.VectorData) ||
            WritesScalars(code, 0, ModulusLoad, constants, 4) ||
            WritesScalars(code, 0, MaskedLoad, load.ScalarResource, 4) || WritesScalars(code, 0, MaskedStore, store.ScalarResource, 4))
            return null;

        return new BoundedCopy(
            group.Value,
            new FillWord(FillWordSource.BufferResource, constants, 0, countOffset),
            new FillWord(FillWordSource.BufferResource, constants, 0, maskOffset),
            UserWords(load.ScalarResource),
            UserWords(store.ScalarResource),
            ModulusIsMask: true);
    }

    private static BoundedCopy? DetectModulo(Gen5ShaderProgram program)
    {
        if (Match(program.Instructions, Opcodes) is not { } code ||
            code[GroupStart].Destinations is not [{ Kind: Gen5OperandKind.ScalarRegister } start] ||
            code[GroupStart].Sources is not [{ Kind: Gen5OperandKind.ScalarRegister } group, { Kind: Gen5OperandKind.EncodedConstant, Value: ThreadsPerGroup }] ||
            code[ThreadIndex].Destinations is not [{ Kind: Gen5OperandKind.VectorRegister } index, ..] ||
            code[ThreadIndex].Sources is not [{ Kind: Gen5OperandKind.ScalarRegister } added, { Kind: Gen5OperandKind.VectorRegister, Value: 0 }] ||
            added.Value != start.Value ||
            !TryReadConstant(code[CountLoad], out var count, out var constants, out var countOffset) ||
            !TryReadConstant(code[ModulusLoad], out var modulus, out var modulusConstants, out var modulusOffset) ||
            modulusConstants != constants || count == start.Value ||
            !TryReadBound(code[CountTest], index.Value, out var limit) || limit != count ||
            code[Conversion].Sources is not [{ Kind: Gen5OperandKind.ScalarRegister } converted] || converted.Value != modulus ||
            code[ModulusTest].Sources is not [{ Kind: Gen5OperandKind.EncodedConstant, Value: Zero }, { Kind: Gen5OperandKind.ScalarRegister } tested] ||
            tested.Value != modulus ||
            ModulusUses.Any(at => code[at].Sources is not [{ Kind: Gen5OperandKind.ScalarRegister } used, ..] || used.Value != modulus) ||
            code[Remainder].Destinations is not [{ Kind: Gen5OperandKind.VectorRegister } remainder, ..] ||
            code[Remainder].Sources is not [{ Kind: Gen5OperandKind.VectorRegister } dividend, { Kind: Gen5OperandKind.VectorRegister }] ||
            dividend.Value != index.Value ||
            !TryReadAccess(code[Load], out var load) || !TryReadAccess(code[Store], out var store) ||
            load.VectorAddress != remainder.Value || store.VectorAddress != index.Value || store.VectorData != load.VectorData ||
            !TryReadBound(code[RecordTest], index.Value, out var records) || records != store.ScalarResource + RecordCountWord ||
            code[Branch].Pc + sizeof(uint) + (uint)((short)code[Branch].Words[0] * sizeof(uint)) != code[End].Pc)
            return null;

        if (WritesVector(code, ThreadIndex + 1, Store, index.Value) || WritesVector(code, Load + 1, Store, store.VectorData) ||
            WritesScalars(code, 0, ModulusLoad, constants, 4) || WritesScalars(code, ModulusLoad + 1, Remainder, modulus, 1) ||
            WritesScalars(code, 0, Load, load.ScalarResource, 4) || WritesScalars(code, 0, Store, store.ScalarResource, 4))
            return null;

        return new BoundedCopy(
            group.Value,
            new FillWord(FillWordSource.BufferResource, constants, 0, countOffset),
            new FillWord(FillWordSource.BufferResource, constants, 0, modulusOffset),
            UserWords(load.ScalarResource),
            UserWords(store.ScalarResource));
    }

    private static Gen5ShaderInstruction[]? Match(IReadOnlyList<Gen5ShaderInstruction> instructions, string[] opcodes)
    {
        var code = new Gen5ShaderInstruction[opcodes.Length];
        var count = 0;
        for (var at = 0; at < instructions.Count; at++)
        {
            var instruction = instructions[at];
            if (instruction.Opcode is "SWaitcnt" or "STtraceData" || instruction.Opcode == "SMovB32" &&
                instruction.Destinations is [{ Kind: Gen5OperandKind.ScalarRegister } marker] && (marker.Value == Memory || marker.Value == VccHigh && at == 0))
                continue;
            if (count == code.Length || instruction.Opcode != opcodes[count]) return null;
            code[count++] = instruction;
        }

        return count == code.Length ? code : null;
    }

    private static bool TryReadConstant(Gen5ShaderInstruction load, out uint value, out uint resource, out int offset)
    {
        value = resource = 0;
        offset = 0;
        if (load.Destinations is not [{ Kind: Gen5OperandKind.ScalarRegister } destination] ||
            load.Sources is not [{ Kind: Gen5OperandKind.ScalarRegister } descriptor, ..] ||
            load.Control is not Gen5ScalarMemoryControl { DestinationCount: 1, DynamicOffsetRegister: null, ImmediateOffsetBytes: >= 0 } control)
            return false;
        (value, resource, offset) = (destination.Value, descriptor.Value, control.ImmediateOffsetBytes);
        return true;
    }

    private static bool TryReadAccess(Gen5ShaderInstruction access, out Gen5BufferMemoryControl control)
    {
        control = (access.Control as Gen5BufferMemoryControl)!;
        return control is { DwordCount: 1, OffsetBytes: 0, IndexEnabled: true, OffsetEnabled: false, Typed: false } &&
            access.Sources is [_, _, { Kind: Gen5OperandKind.EncodedConstant, Value: Zero }];
    }

    private static bool TryReadBound(Gen5ShaderInstruction test, uint index, out uint limit)
    {
        limit = 0;
        if (test.Sources is not [{ Kind: Gen5OperandKind.ScalarRegister } bound, { Kind: Gen5OperandKind.VectorRegister } compared] || compared.Value != index)
            return false;
        limit = bound.Value;
        return true;
    }

    private static bool WritesVector(Gen5ShaderInstruction[] code, int from, int to, uint register) =>
        code[from..to].Any(instruction => instruction.Destinations.Any(destination =>
            destination.Kind == Gen5OperandKind.VectorRegister && register - destination.Value < (instruction.Opcode == "VMadU64U32" ? 2u : 1u)));

    private static bool WritesScalars(Gen5ShaderInstruction[] code, int from, int to, uint register, uint count) =>
        code[from..to].Any(instruction => instruction.Destinations.Any(destination =>
            destination.Kind == Gen5OperandKind.ScalarRegister && destination.Value < register + count && register < destination.Value + 2));

    private static FillWord[] UserWords(uint register) =>
        [.. Enumerable.Range(0, 4).Select(word => new FillWord(FillWordSource.UserData, register + (uint)word, 0, 0))];
}
