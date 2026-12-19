// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.ShaderCompiler;

namespace SharpEmu.Libs.Gpu.Pipelines;

internal sealed record HtileMaskShader(uint GroupRegister, uint AddressRegister, uint KeepRegister, uint ValueRegister)
{
    private static readonly Gen5Vop3Control Unmodified = new(0, 0, 0, false, 0, null);

    public static HtileMaskShader? Detect(Gen5ShaderProgram program)
    {
        // index = (groupX << 6) + localX; byteOffset = index << 4.
        // Four words at base + byteOffset are loaded, masked, and written back in place.
        if (program.Instructions is not [
                { Opcode: "VLshlAddU32" } index, { Opcode: "VLshlrevB32", Control: null } shift,
                { Opcode: "GlobalLoadDwordx4" } load, { Opcode: "SWaitcnt" } wait,
                { Opcode: "VAndOrB32" } first, { Opcode: "VAndOrB32" }, { Opcode: "VAndOrB32" }, { Opcode: "VAndOrB32" },
                { Opcode: "GlobalStoreDwordx4" } store, { Opcode: "SEndpgm" }] ||
            index.Control != Unmodified ||
            index.Sources is not [{ Kind: Gen5OperandKind.ScalarRegister } group,
                { Kind: Gen5OperandKind.EncodedConstant, Value: 134 }, { Kind: Gen5OperandKind.VectorRegister, Value: 0 }] ||
            index.Destinations is not [{ Kind: Gen5OperandKind.VectorRegister } element] ||
            shift.Sources is not [{ Kind: Gen5OperandKind.EncodedConstant, Value: 132 }, var shifted] || shifted != element ||
            shift.Destinations is not [{ Kind: Gen5OperandKind.VectorRegister } offset] ||
            load.Control is not Gen5GlobalMemoryControl { DwordCount: 4, OffsetBytes: 0, UsesFlatAddress: false,
                DynamicOffsetRegister: null } read || read.VectorAddress != offset.Value || read.ScalarAddress >= 104 ||
            store.Control is not Gen5GlobalMemoryControl { DwordCount: 4, OffsetBytes: 0, UsesFlatAddress: false,
                DynamicOffsetRegister: null, SourceIsScalar: false } write ||
            write.VectorAddress != read.VectorAddress || write.ScalarAddress != read.ScalarAddress ||
            (wait.Words[0] & 0xc00fu) != 0 || // VMCNT must reach zero before the read values are used.
            offset.Value - read.DestinationVectorRegister < 4 || offset.Value - write.SourceVectorRegister < 4 ||
            first.Sources is not [{ Kind: Gen5OperandKind.ScalarRegister } keep, _, { Kind: Gen5OperandKind.ScalarRegister } value])
        {
            return null;
        }

        for (var word = 0u; word < 4; word++)
        {
            var mask = program.Instructions[4 + (int)word];
            var firstUnread = read.DestinationVectorRegister + word + 1;
            var result = write.SourceVectorRegister + word;
            if (mask.Control != Unmodified || mask.Sources is not [var and, var data, var or] ||
                and != keep || data != Gen5Operand.Vector(read.DestinationVectorRegister + word) || or != value ||
                mask.Destinations is not [var masked] || masked != Gen5Operand.Vector(result) ||
                (result >= firstUnread && result < read.DestinationVectorRegister + 4))
            {
                return null;
            }
        }

        return new HtileMaskShader(group.Value, read.ScalarAddress, keep.Value, value.Value);
    }
}
