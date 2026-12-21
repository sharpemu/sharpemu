// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.ShaderCompiler;

namespace SharpEmu.Libs.Gpu.Pipelines;

// AGC's masked metadata fill: every thread reads the four dwords of its record (group * 64 + thread) and stores
// (old & keep[i]) | set[i] back in place, with keep and set from user data. Ghost of Yotei clears the HTile of its shadow
// maps so (cs 0xB25B01FF1361E795, keep 0x3F0 and set 0 on every dword: the stencil bits stay, ZMask and the Z range go
// to zero):
//   v_lshl_add_u32           v<index>, s<group>, 6, v0
//   buffer_load_format_xyzw  v[d:d+3], v<index>, s[<resource>:+3], 0 idxen
//   v_and_or_b32             v<d+i>, s<keep+i>, v<d+i>, s<set+i>      (i = 0..3)
//   buffer_store_format_xyzw v[d:d+3], v<index>, s[<resource>:+3], 0 idxen
//   s_endpgm
// The dispatch decides whether it is a depth clear (RenderExecutor.DecodeHtileDepthClear): that depends on the values.
public sealed record HtileMaskedFill(uint GroupScalarRegister, uint ResourceScalarRegister, uint KeepScalarRegister, uint SetScalarRegister);

public static class HtileMaskedFillDetector
{
    private const uint Shift64 = 134; // inline constant 6
    private const uint ZeroConstant = 128;
    private static readonly string[] Opcodes =
    [
        "VLshlAddU32", "BufferLoadFormatXyzw", "VAndOrB32", "VAndOrB32", "VAndOrB32", "VAndOrB32", "BufferStoreFormatXyzw", "SEndpgm",
    ];

    public static HtileMaskedFill? Detect(Gen5ShaderProgram program)
    {
        var instructions = ShaderOpcodePattern.Match(program.Instructions, Opcodes, ignoreMarkers: false);
        if (instructions is null)
        {
            return null;
        }

        var index = instructions[0];
        if (index.Destinations is not [{ Kind: Gen5OperandKind.VectorRegister } indexRegister] ||
            index.Sources is not [{ Kind: Gen5OperandKind.ScalarRegister } group, { Kind: Gen5OperandKind.EncodedConstant, Value: Shift64 },
                { Kind: Gen5OperandKind.VectorRegister, Value: 0 }])
        {
            return null;
        }

        if (!IsRecordAccess(instructions[1], indexRegister.Value, out var load) ||
            !IsRecordAccess(instructions[6], indexRegister.Value, out var store) ||
            load.ScalarResource != store.ScalarResource || load.VectorData != store.VectorData ||
            // The load must not overwrite the index: the store would then name the same VGPR for another record.
            indexRegister.Value - load.VectorData < 4)
        {
            return null;
        }

        uint keep = 0, set = 0;
        for (var lane = 0u; lane < 4; lane++)
        {
            var data = load.VectorData + lane;
            if (instructions[2 + lane].Destinations is not [{ Kind: Gen5OperandKind.VectorRegister } destination] || destination.Value != data ||
                instructions[2 + lane].Sources is not [{ Kind: Gen5OperandKind.ScalarRegister } keepRegister,
                    { Kind: Gen5OperandKind.VectorRegister } value, { Kind: Gen5OperandKind.ScalarRegister } setRegister] ||
                value.Value != data || (lane == 0 ? false : keepRegister.Value != keep + lane || setRegister.Value != set + lane))
            {
                return null;
            }

            if (lane == 0)
            {
                (keep, set) = (keepRegister.Value, setRegister.Value);
            }
        }

        return new HtileMaskedFill(group.Value, load.ScalarResource, keep, set);
    }

    // A four-dword untyped access of record v<index> of s[<resource>:+3], no offsets.
    private static bool IsRecordAccess(Gen5ShaderInstruction instruction, uint indexRegister, out Gen5BufferMemoryControl control)
    {
        control = null!;
        if (instruction.Control is not Gen5BufferMemoryControl
            {
                DwordCount: 4, OffsetBytes: 0, IndexEnabled: true, OffsetEnabled: false, Typed: false, SplitDescriptorFormat: false,
            } access ||
            access.VectorAddress != indexRegister ||
            instruction.Sources is not [_, _, { Kind: Gen5OperandKind.EncodedConstant, Value: ZeroConstant }])
        {
            return false;
        }

        control = access;
        return true;
    }
}
