// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.InteropServices;
using SharpEmu.HLE;

namespace SharpEmu.Libs.Agc;

public static partial class AgcExports
{

    private const int IndirectTableStackBytes = 4096;

    private static void ApplySubmittedRegisters(
        CpuContext ctx,
        SubmittedDcbState state,
        ulong packetAddress,
        uint packetLength,
        uint operation,
        uint register)
    {
        if (operation is ItSetShReg or ItSetUconfigReg or ItSetUconfigRegIndex)
        {
            if (packetLength < 3 || !TryReadPacketUInt32(ctx, packetAddress + 4, out var start))
            {
                return;
            }

            if (operation == ItSetUconfigRegIndex)
            {
                start &= 0x0FFF_FFFFu;
            }

            for (uint index = 0; index < packetLength - 2; index++)
            {
                if (!TryReadPacketUInt32(ctx, packetAddress + 8 + (ulong)index * 4, out var value))
                {
                    return;
                }

                SetSubmittedRegister(state, operation == ItSetShReg, start + index, value);
            }

            return;
        }

        ulong address;
        uint count;
        if (operation is ItSetShRegIndirect or ItSetUconfigRegIndirect)
        {
            if (packetLength < 5 || !TryReadPacketUInt64(ctx, packetAddress + 4, out address) || !TryReadPacketUInt32(ctx, packetAddress + 16, out count))
            {
                return;
            }

            address &= ~3UL;
            count &= 0x3FFFu;
        }
        else if (operation != ItNop || register is not (RShRegsIndirect or RUcRegsIndirect) || packetLength < 4 ||
            !TryReadPacketUInt32(ctx, packetAddress + 4, out count) || !TryReadPacketUInt64(ctx, packetAddress + 8, out address))
        {
            return;
        }

        var shaderBank = operation == ItSetShRegIndirect || operation == ItNop && register == RShRegsIndirect;
        var bytes = checked((int)count * 8);
        var table = _capturedTables is { } tables && operation != ItNop ? tables.Find(packetAddress) : default;
        if (table.Length == bytes)
        {
            ApplySubmittedRegisterTable(state, shaderBank, table);
            return;
        }

        Span<byte> copy = bytes <= IndirectTableStackBytes ? stackalloc byte[bytes] : new byte[bytes];
        if (bytes != 0 && ctx.Memory.TryRead(address, copy))
        {
            ApplySubmittedRegisterTable(state, shaderBank, copy);
            return;
        }

        for (uint index = 0; index < count; index++)
        {
            if (!TryReadPacketUInt32(ctx, address + (ulong)index * 8, out var offset) ||
                !TryReadPacketUInt32(ctx, address + (ulong)index * 8 + 4, out var value))
            {
                return;
            }

            SetSubmittedRegister(state, shaderBank, offset & ~0x7000_0000u, value);
        }
    }

    private static void ApplySubmittedRegisterTable(SubmittedDcbState state, bool shaderBank, ReadOnlySpan<byte> table)
    {
        var words = MemoryMarshal.Cast<byte, uint>(table);
        for (var index = 0; index + 1 < words.Length; index += 2)
        {
            SetSubmittedRegister(state, shaderBank, words[index] & ~0x7000_0000u, words[index + 1]);
        }
    }

    private static void SetSubmittedRegister(SubmittedDcbState state, bool shaderBank, uint offset, uint value)
    {
        if (!shaderBank)
        {
            ApplyUcIndexTypeIfNeeded(state, offset, value);
        }
        else if (IsCapturedShaderRegister(offset))
        {
            state.ShRegisters[offset] = value;
        }
    }

    private static bool IsCapturedShaderRegister(uint offset) =>
        offset is >= SpiShaderPgmLoVs and < VsUserDataRegister + UserDataRegisterWindowLength or
            >= SpiShaderPgmLoGs and < GsUserDataRegister + UserDataRegisterWindowLength or
            >= SpiShaderPgmLoEs and < EsUserDataRegister + UserDataRegisterWindowLength;

    private static void ApplySubmittedCompositeDepthExtent(
        CpuContext ctx,
        SubmittedDcbState state,
        ulong packetAddress,
        uint remainingDwords,
        uint packetLength,
        uint operation)
    {
        const uint DbDepthInfo = 0x00Fu;
        const uint compositeDwordCount = 24;
        if (operation != ItSetContextReg ||
            packetLength != 10 ||
            remainingDwords < compositeDwordCount ||
            !TryReadPacketUInt32(ctx, packetAddress + 4, out var startRegister) ||
            startRegister != DbZInfo ||
            !TryReadPacketUInt32(ctx, packetAddress + 40, out var depthInfoHeader) ||
            depthInfoHeader != Pm4(3, ItSetContextReg, 0) ||
            !TryReadPacketUInt32(ctx, packetAddress + 44, out var depthInfoRegister) ||
            depthInfoRegister != DbDepthInfo ||
            !TryReadPacketUInt32(ctx, packetAddress + 52, out var depthViewHeader) ||
            depthViewHeader != Pm4(3, ItSetContextReg, 0) ||
            !TryReadPacketUInt32(ctx, packetAddress + 56, out var depthViewRegister) ||
            depthViewRegister != DbDepthView ||
            !TryReadPacketUInt32(ctx, packetAddress + 64, out var htileBaseHeader) ||
            htileBaseHeader != Pm4(3, ItSetContextReg, 0) ||
            !TryReadPacketUInt32(ctx, packetAddress + 68, out var htileBaseRegister) ||
            htileBaseRegister != DbHtileDataBase ||
            !TryReadPacketUInt32(ctx, packetAddress + 76, out var htileSurfaceHeader) ||
            htileSurfaceHeader != Pm4(3, ItSetContextReg, 0) ||
            !TryReadPacketUInt32(ctx, packetAddress + 80, out var htileSurfaceRegister) ||
            htileSurfaceRegister != DbHtileSurface ||
            !TryReadPacketUInt32(ctx, packetAddress + 88, out var extentHeader) ||
            extentHeader != Pm4(2, ItNop, 0) ||
            !TryReadPacketUInt32(ctx, packetAddress + 92, out var sizeXy) ||
            sizeXy == 0)
        {
            return;
        }

        // The final NOP payload carries the composite depth extent.
        // Keep it separate so a later standalone write can replace it.
        state.CompositeDepthSizeXy = sizeXy;
    }

    internal static Gpu.GpuCommands.Registers.ContextRegisters? GetGraphicsContextForTests(CpuContext context)
    {
        if (!_submittedGpuStates.TryGetValue(context.Memory, out var gpuState))
        {
            return null;
        }

        lock (gpuState.Gate)
        {
            return gpuState.Graphics.TypedRegisters?.Context.Copy();
        }
    }

    internal static bool TryGetGraphicsCompositeDepthSizeForTests(
        CpuContext ctx,
        out uint sizeXy)
    {
        sizeXy = 0;
        if (!_submittedGpuStates.TryGetValue(ctx.Memory, out var gpuState))
        {
            return false;
        }

        lock (gpuState.Gate)
        {
            if (gpuState.Graphics.CompositeDepthSizeXy is not { } value)
            {
                return false;
            }

            sizeXy = value;
            return true;
        }
    }

    // Test access to the shader words used by compilation.
    internal static bool TryGetGraphicsShRegisterForTests(
        CpuContext ctx,
        uint registerOffset,
        out uint value)
    {
        value = 0;
        if (!_submittedGpuStates.TryGetValue(ctx.Memory, out var gpuState))
        {
            return false;
        }

        lock (gpuState.Gate)
        {
            return gpuState.Graphics.ShRegisters.TryGetValue(registerOffset, out value);
        }
    }

    /// <summary>
    /// GraphicsDcbSetIndexSize writes VGT_INDEX_TYPE via SET_UCONFIG_REG.
    /// Mirror that into <see cref="SubmittedDcbState.IndexSize"/>.
    /// </summary>
    private static void ApplyUcIndexTypeIfNeeded(
        SubmittedDcbState state,
        uint registerOffset,
        uint value)
    {
        if (registerOffset == VgtIndexType)
        {
            state.IndexSize = value & 0x3;
        }
    }
}
