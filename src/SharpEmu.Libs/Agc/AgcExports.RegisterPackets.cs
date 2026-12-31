// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using SharpEmu.HLE;
using SharpEmu.Libs.Diagnostics;
using SharpEmu.Libs.Kernel;

namespace SharpEmu.Libs.Agc;

public static partial class AgcExports
{
    // This partial constructs AGC register-programming command packets.

    private const uint CbSetShRegisterRangeMarker = 0x6875000D;

    [SysAbiExport(
        Nid = "UZbQjYAwwXM",
        ExportName = "sceAgcCbSetShRegistersDirect",
        Target = Generation.Gen5,
        LibraryName = "libSceAgc")]
    public static int CbSetShRegistersDirect(CpuContext ctx) =>
        CbSetRegistersDirect(ctx, ItSetShReg);

    // The size is asked for before the table exists, so it covers a table without two consecutive offsets.
    [SysAbiExport(
        Nid = "yUBESvCCJ4I",
        ExportName = "sceAgcCbSetShRegistersDirectGetSize",
        Target = Generation.Gen5,
        LibraryName = "libSceAgc")]
    public static int CbSetShRegistersDirectGetSize(CpuContext ctx)
    {
        ctx[CpuRegister.Rax] = (uint)ctx[CpuRegister.Rdi] * 3UL * sizeof(uint);
        return (int)ctx[CpuRegister.Rax];
    }

    // A title that sets its uconfig registers through this call issues no draw until they reach the command stream.
    [SysAbiExport(
        Nid = "03RZmELWWzw",
        ExportName = "sceAgcCbSetUcRegistersDirect",
        Target = Generation.Gen5,
        LibraryName = "libSceAgc")]
    public static int CbSetUcRegistersDirect(CpuContext ctx) =>
        CbSetRegistersDirect(ctx, ItSetUconfigReg);

    // Cb*RegistersDirect(cb, {u32 offset, u32 value}[], count): one SET_*_REG packet per run of consecutive
    // offsets, in table order. Returns the first packet's address.
    private static int CbSetRegistersDirect(CpuContext ctx, uint op)
    {
        var commandBufferAddress = ctx[CpuRegister.Rdi];
        var registersAddress = ctx[CpuRegister.Rsi];
        var registerCount = (uint)ctx[CpuRegister.Rdx];
        var tableBytes = (ulong)registerCount * 8;
        if (commandBufferAddress == 0 || registersAddress == 0 || registerCount == 0 ||
            tableBytes - 1 > ulong.MaxValue - registersAddress)
        {
            return ReturnPointer(ctx, 0);
        }

        // The PM4 count limits one run. A guest table may contain any number of runs.
        var capacity = (int)Math.Min(registerCount, 0x3FFFu);
        var entries = new byte[capacity * 8];
        if (registerCount > capacity && !ctx.Memory.CanRead(registersAddress, tableBytes))
        {
            // CanRead is optional. Check the complete source before emitting the first packet.
            for (ulong offset = 0; offset < tableBytes; offset += (ulong)entries.Length)
            {
                var bytes = (int)Math.Min((ulong)entries.Length, tableBytes - offset);
                if (!ctx.Memory.TryRead(registersAddress + offset, entries.AsSpan(0, bytes)))
                    return ReturnPointer(ctx, 0);
            }
        }

        var packet = new uint[capacity + 2];
        var count = 0;
        uint previousOffset = 0;
        ulong firstCommandAddress = 0;
        for (ulong offset = 0; offset < tableBytes; offset += (ulong)entries.Length)
        {
            var bytes = (int)Math.Min((ulong)entries.Length, tableBytes - offset);
            if (!ctx.Memory.TryRead(registersAddress + offset, entries.AsSpan(0, bytes)))
                return ReturnPointer(ctx, 0);

            for (var index = 0; index < bytes; index += 8)
            {
                var register = BinaryPrimitives.ReadUInt32LittleEndian(entries.AsSpan(index));
                if (count != 0 && (register != previousOffset + 1 || count == capacity))
                {
                    if (!FinishRun())
                        return ReturnPointer(ctx, 0);
                    count = 0;
                }

                if (count == 0)
                    packet[1] = register & 0xFFFFu;
                packet[2 + count++] = BinaryPrimitives.ReadUInt32LittleEndian(entries.AsSpan(index + 4));
                previousOffset = register;
            }
        }

        if (!FinishRun())
            return ReturnPointer(ctx, 0);
        return ReturnPointer(ctx, firstCommandAddress);

        bool FinishRun()
        {
            var length = (uint)count + 2;
            // Allocation is per run. A shorter following run can fit even if this one did not.
            if (!TryAllocateCommandDwords(ctx, commandBufferAddress, length, out var commandAddress))
                return true;

            packet[0] = Pm4(length, op, 0);
            if (!TryWriteCommandDwords(ctx, commandAddress, packet.AsSpan(0, (int)length)))
                return false;

            if (firstCommandAddress == 0)
                firstCommandAddress = commandAddress;
            return true;
        }
    }

    [SysAbiExport(
        Nid = "n2fD4A+pb+g",
        ExportName = "sceAgcCbSetShRegisterRangeDirect",
        Target = Generation.Gen5,
        LibraryName = "libSceAgc")]
    public static int CbSetShRegisterRangeDirect(CpuContext ctx)
    {
        using var emitterMeasurement = AgcRegisterPacketProfile.Measure(AgcRegisterPacketProfile.Phase.Emitter);
        var commandBufferAddress = ctx[CpuRegister.Rdi];
        var offset = (uint)ctx[CpuRegister.Rsi] & 0xFFFFu;
        var valuesAddress = ctx[CpuRegister.Rdx];
        var valueCount = (uint)ctx[CpuRegister.Rcx];
        if (commandBufferAddress == 0 ||
            !TryGetCbSetShRegisterRangeDirectLayout(valueCount, out var packetDwords, out _))
        {
            AgcRegisterPacketProfile.RecordResult(false);
            return ReturnPointer(ctx, 0);
        }

        ulong commandAddress;
        using (AgcRegisterPacketProfile.Measure(AgcRegisterPacketProfile.Phase.PacketSetup))
        {
            // The marker and the SET_SH_REG packet take one allocation, and the marker and header one write, when both
            // packets fit without the buffer-full callback. Otherwise they are allocated apart, so a callback runs
            // between them as it would for two separate packets.
            if (TryAllocateFittingCommandDwords(ctx, commandBufferAddress, 2 + packetDwords, out var markerAddress))
            {
                if (!TryWriteCommandDwords(ctx, markerAddress, Pm4(2, ItNop, RZero), CbSetShRegisterRangeMarker,
                        Pm4(packetDwords, ItSetShReg, 0), offset))
                {
                    AgcRegisterPacketProfile.RecordResult(false);
                    return ReturnPointer(ctx, 0);
                }

                commandAddress = markerAddress + 8;
            }
            else if (!TryEmitCommandDwords(ctx, commandBufferAddress, out _, Pm4(2, ItNop, RZero), CbSetShRegisterRangeMarker) ||
                !TryAllocateCommandDwords(ctx, commandBufferAddress, packetDwords, out commandAddress) ||
                !TryWriteCommandDwords(ctx, commandAddress, Pm4(packetDwords, ItSetShReg, 0), offset))
            {
                AgcRegisterPacketProfile.RecordResult(false);
                return ReturnPointer(ctx, 0);
            }
        }

        var payloadAddress = commandAddress + 8;
        var payloadSize = (ulong)valueCount * sizeof(uint);
        var validRanges = valuesAddress <= ulong.MaxValue - payloadSize &&
            payloadAddress <= ulong.MaxValue - payloadSize;
        var separateRanges = validRanges &&
            (valuesAddress + payloadSize <= payloadAddress || payloadAddress + payloadSize <= valuesAddress);
        var copied = false;
        if (valuesAddress != 0 && separateRanges)
        {
            using (AgcRegisterPacketProfile.Measure(AgcRegisterPacketProfile.Phase.BulkCopy))
                copied = ctx.Memory.TryCopy(payloadAddress, valuesAddress, payloadSize);
            AgcRegisterPacketProfile.RecordPath(copied
                ? AgcRegisterPacketProfile.PayloadPath.BulkCopied
                : AgcRegisterPacketProfile.PayloadPath.BulkDeclined, valueCount);
        }
        else
        {
            AgcRegisterPacketProfile.RecordPath(valuesAddress == 0
                ? AgcRegisterPacketProfile.PayloadPath.NullSource
                : validRanges ? AgcRegisterPacketProfile.PayloadPath.Overlap
                : AgcRegisterPacketProfile.PayloadPath.WrappedRange, valueCount);
        }
        // A null source reserves the payload for the caller to fill later.
        // Keep forward word-copy behavior when a bulk copy is not available.
        if (valuesAddress != 0 && !copied)
        {
            using var payloadMeasurement = AgcRegisterPacketProfile.Measure(AgcRegisterPacketProfile.Phase.ScalarCopy);
            for (uint valueIndex = 0; valueIndex < valueCount; valueIndex++)
            {
                if (!TryReadUInt32(ctx, valuesAddress + (valueIndex * sizeof(uint)), out var value))
                {
                    AgcRegisterPacketProfile.RecordResult(false);
                    return ReturnPointer(ctx, 0);
                }

                if (!TryWriteUInt32(ctx, payloadAddress + (valueIndex * sizeof(uint)), value))
                {
                    AgcRegisterPacketProfile.RecordResult(false);
                    return ReturnPointer(ctx, 0);
                }
            }
        }

        TraceAgc($"agc.cb_set_sh_range buf=0x{commandBufferAddress:X16} cmd=0x{commandAddress:X16} offset=0x{offset:X8} count={valueCount}");
        AgcRegisterPacketProfile.RecordResult(true);
        return ReturnPointer(ctx, commandAddress);
    }

    [SysAbiExport(
        Nid = "bxGoVxpdSPQ",
        ExportName = "sceAgcCbSetShRegisterRangeDirectGetSize",
        Target = Generation.Gen5,
        LibraryName = "libSceAgc")]
    public static int CbSetShRegisterRangeDirectGetSize(CpuContext ctx)
    {
        var valueCount = (uint)ctx[CpuRegister.Rdi];
        if (!TryGetCbSetShRegisterRangeDirectLayout(valueCount, out _, out var sizeBytes))
        {
            ctx[CpuRegister.Rax] = 0;
            return 0;
        }

        ctx[CpuRegister.Rax] = sizeBytes;
        return (int)sizeBytes;
    }

    private static bool TryGetCbSetShRegisterRangeDirectLayout(
        uint valueCount,
        out uint packetDwords,
        out uint sizeBytes)
    {
        // The PM4 count field can encode at most 0x4001 dwords. This packet
        // uses two header dwords. The SharpEmu marker uses two more dwords.
        if (valueCount == 0 || valueCount > 0x3FFF)
        {
            packetDwords = 0;
            sizeBytes = 0;
            return false;
        }

        packetDwords = valueCount + 2;
        sizeBytes = (valueCount + 4) * sizeof(uint);
        return true;
    }

    [SysAbiExport(
        Nid = "ZvwO9euwYzc",
        ExportName = "sceAgcDcbSetCxRegistersIndirect",
        Target = Generation.Gen5,
        LibraryName = "libSceAgc")]
    public static int DcbSetCxRegistersIndirect(CpuContext ctx) =>
        DcbSetRegistersIndirect(ctx, RCxRegsIndirect, "cx");

    [SysAbiExport(
        Nid = "GBCh3zCihoU",
        ExportName = "sceAgcDcbSetCxRegistersIndirectGetSize",
        Target = Generation.Gen5,
        LibraryName = "libSceAgc")]
    public static int DcbSetCxRegistersIndirectGetSize(CpuContext ctx) =>
        DcbSetRegistersIndirectGetSize(ctx);

    [SysAbiExport(
        Nid = "-HOOCn0JY48",
        ExportName = "sceAgcDcbSetShRegistersIndirect",
        Target = Generation.Gen5,
        LibraryName = "libSceAgc")]
    public static int DcbSetShRegistersIndirect(CpuContext ctx) =>
        DcbSetRegistersIndirect(ctx, RShRegsIndirect, "sh");

    [SysAbiExport(
        Nid = "nNlUtdDDvZ0",
        ExportName = "sceAgcDcbSetShRegistersIndirectGetSize",
        Target = Generation.Gen5,
        LibraryName = "libSceAgc")]
    public static int DcbSetShRegistersIndirectGetSize(CpuContext ctx) =>
        DcbSetRegistersIndirectGetSize(ctx);

    [SysAbiExport(
        Nid = "pFLArOT53+w",
        ExportName = "sceAgcDcbSetShRegisterDirect",
        Target = Generation.Gen5,
        LibraryName = "libSceAgc")]
    public static int SetShaderRegisterDirect(CpuContext context) =>
        DcbSetRegisterDirect(context, ItSetShReg, "sh");

    [SysAbiExport(
        Nid = "QhPDD513V0w",
        ExportName = "sceAgcDcbSetShRegisterDirectGetSize",
        Target = Generation.Gen5,
        LibraryName = "libSceAgc")]
    public static int GetShaderRegisterDirectSize(CpuContext context)
    {
        context[CpuRegister.Rax] = 3u * sizeof(uint);
        return (int)context[CpuRegister.Rax];
    }

    [SysAbiExport(
        Nid = "hvUfkUIQcOE",
        ExportName = "sceAgcDcbSetUcRegistersIndirect",
        Target = Generation.Gen5,
        LibraryName = "libSceAgc")]
    public static int DcbSetUcRegistersIndirect(CpuContext ctx) =>
        DcbSetRegistersIndirect(ctx, RUcRegsIndirect, "uc");

    [SysAbiExport(
        Nid = "UQGTw4xRlcM",
        ExportName = "sceAgcDcbSetUcRegistersIndirectGetSize",
        Target = Generation.Gen5,
        LibraryName = "libSceAgc")]
    public static int DcbSetUcRegistersIndirectGetSize(CpuContext ctx) =>
        DcbSetRegistersIndirectGetSize(ctx);

    [SysAbiExport(
        Nid = "w4-d0n60hdo",
        ExportName = "sceAgcDcbSetUcRegisterDirect",
        Target = Generation.Gen5,
        LibraryName = "libSceAgc")]
    public static int DcbSetUcRegisterDirect(CpuContext ctx) =>
        DcbSetRegisterDirect(ctx, ItSetUconfigReg, "uc");

    [SysAbiExport(
        Nid = "aP1Ki9G3++4",
        ExportName = "sceAgcDcbSetUcRegisterDirectGetSize",
        Target = Generation.Gen5,
        LibraryName = "libSceAgc")]
    public static int DcbSetUcRegisterDirectGetSize(CpuContext ctx)
    {
        // SET_UCONFIG_REG header + offset + value.
        ctx[CpuRegister.Rax] = 3u * sizeof(uint);
        return (int)ctx[CpuRegister.Rax];
    }

    // DcbSetRegistersIndirect writes the same five dwords for every register space.
    private static int DcbSetRegistersIndirectGetSize(CpuContext ctx) => ctx.SetReturn(5 * sizeof(uint));

    private static int DcbSetRegistersIndirect(CpuContext ctx, uint packetRegister, string registerSpace)
    {
        var commandBufferAddress = ctx[CpuRegister.Rdi];
        var registersAddress = ctx[CpuRegister.Rsi];
        var registerCount = (uint)ctx[CpuRegister.Rdx];
        if (commandBufferAddress == 0)
        {
            return ReturnPointer(ctx, 0);
        }


        var op = packetRegister switch
        {
            RCxRegsIndirect => ItSetContextRegIndirect,
            RShRegsIndirect => ItSetShRegIndirect,
            RUcRegsIndirect => ItSetUconfigRegIndirect,
            _ => 0u,
        };
        if (op == 0 ||
            !TryEmitCommandDwords(ctx, commandBufferAddress, out var commandAddress, Pm4(5, op, 0), (uint)(registersAddress & 0xFFFF_FFFCUL), (uint)(registersAddress >> 32), 0x8000_0000u, registerCount & 0x3FFFu))
        {
            return ReturnPointer(ctx, 0);
        }

        TraceAgc($"agc.dcb_set_{registerSpace}_indirect buf=0x{commandBufferAddress:X16} cmd=0x{commandAddress:X16} regs=0x{registersAddress:X16} count={registerCount}");
        if (_traceAgc && (registerCount & 0x3FFFu) != 0)
        {
            Span<byte> tableSnapshot = stackalloc byte[(int)Math.Min(registerCount & 0x3FFFu, 16u) * 8];
            var tableAddress = registersAddress & ~3UL;
            var captured = ctx.Memory.TryRead(tableAddress, tableSnapshot);
            TraceAgc($"agc.register_table_created cmd=0x{commandAddress:X16} bank={registerSpace} " +
                $"table=0x{tableAddress:X16} count={registerCount & 0x3FFFu} captured={captured} " +
                $"bytes={(captured ? Convert.ToHexString(tableSnapshot) : string.Empty)}");
        }
        return ReturnPointer(ctx, commandAddress);
    }

    private static int DcbSetRegisterDirect(CpuContext ctx, uint op, string registerSpace)
    {
        var commandBufferAddress = ctx[CpuRegister.Rdi];
        // Uc/Cx/Sh register is passed by value as {u32 offset, u32 value} in RSI.
        var packedRegister = ctx[CpuRegister.Rsi];
        var registerOffset = (uint)(packedRegister & 0xFFFF_FFFFUL);
        var registerValue = (uint)(packedRegister >> 32);
        if (commandBufferAddress == 0)
        {
            return ReturnPointer(ctx, 0);
        }

        const uint packetDwords = 3;
        if (!TryAllocateCommandDwords(ctx, commandBufferAddress, packetDwords, out var commandAddress) ||
            !TryWriteUInt32(ctx, commandAddress, Pm4(packetDwords, op, 0)) ||
            !TryWriteUInt32(ctx, commandAddress + 4, registerOffset & 0xFFFFu) ||
            !TryWriteUInt32(ctx, commandAddress + 8, registerValue))
        {
            return ReturnPointer(ctx, 0);
        }

        TraceAgc(
            $"agc.dcb_set_{registerSpace}_direct buf=0x{commandBufferAddress:X16} " +
            $"cmd=0x{commandAddress:X16} offset=0x{registerOffset:X4} value=0x{registerValue:X8}");
        return ReturnPointer(ctx, commandAddress);
    }

    // Sony SetCf* range writer — SET_CONTEXT_REG packet (same shape as SH range).
    [SysAbiExport(
        Nid = "BVFg3CWU6Eo",
        ExportName = "sceAgcDcbSetCfRegisterRangeDirect",
        Target = Generation.Gen5,
        LibraryName = "libSceAgc")]
    public static int DcbSetCfRegisterRangeDirect(CpuContext ctx) =>
        DcbSetRegisterRangeDirect(ctx, ItSetContextReg, "cf");

    // Logged unresolved as LHFXRrlTPD8 during North Yankton load.
    [SysAbiExport(
        Nid = "LHFXRrlTPD8",
        ExportName = "sceAgcDcbSetCxRegisterDirect",
        Target = Generation.Gen5,
        LibraryName = "libSceAgc")]
    public static int DcbSetCxRegisterDirect(CpuContext ctx) =>
        DcbSetRegisterDirect(ctx, ItSetContextReg, "cx");

    // Matches the 3-dword SET_CONTEXT_REG packet DcbSetCxRegisterDirect writes.
    [SysAbiExport(
        Nid = "1DeUNpRIDDA",
        ExportName = "sceAgcDcbSetCxRegisterDirectGetSize",
        Target = Generation.Gen5,
        LibraryName = "libSceAgc")]
    public static int DcbSetCxRegisterDirectGetSize(CpuContext ctx)
    {
        ctx[CpuRegister.Rax] = 3u * sizeof(uint);
        return (int)ctx[CpuRegister.Rax];
    }

    private static int DcbSetRegisterRangeDirect(CpuContext ctx, uint op, string registerSpace)
    {
        var commandBufferAddress = ctx[CpuRegister.Rdi];
        var offset = (uint)ctx[CpuRegister.Rsi];
        var valuesAddress = ctx[CpuRegister.Rdx];
        var valueCount = (uint)ctx[CpuRegister.Rcx];
        if (commandBufferAddress == 0 || valueCount == 0 || valueCount > 0x3FFE)
        {
            return ReturnPointer(ctx, 0);
        }

        var packetDwords = valueCount + 2;
        if (!TryAllocateCommandDwords(ctx, commandBufferAddress, packetDwords, out var commandAddress) ||
            !TryWriteUInt32(ctx, commandAddress, Pm4(packetDwords, op, 0)) ||
            !TryWriteUInt32(ctx, commandAddress + 4, offset & 0xFFFFu))
        {
            return ReturnPointer(ctx, 0);
        }

        for (uint i = 0; i < valueCount; i++)
        {
            var value = 0u;
            if (valuesAddress != 0 &&
                !TryReadUInt32(ctx, valuesAddress + (i * sizeof(uint)), out value))
            {
                return ReturnPointer(ctx, 0);
            }

            if (!TryWriteUInt32(ctx, commandAddress + 8 + (i * sizeof(uint)), value))
            {
                return ReturnPointer(ctx, 0);
            }
        }

        TraceAgc(
            $"agc.dcb_set_{registerSpace}_range buf=0x{commandBufferAddress:X16} " +
            $"cmd=0x{commandAddress:X16} offset=0x{offset:X4} count={valueCount}");
        return ReturnPointer(ctx, commandAddress);
    }
}
