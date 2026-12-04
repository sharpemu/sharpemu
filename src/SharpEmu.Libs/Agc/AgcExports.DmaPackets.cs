// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Kernel;

namespace SharpEmu.Libs.Agc;

public static partial class AgcExports
{
    // This partial constructs AGC DMA transfer packets.

    private static int _oversizedDmaReported;

    // DMA_DATA counts bytes in 26 bits. A longer transfer has no packet: one written with the count cut short would move
    // nothing (a zero count) or part of the range, so the builders refuse it before they take room in the buffer.
    internal const uint MaxDmaDataBytes = 0x03FF_FFFFu;

    [SysAbiExport(
        Nid = "1rZSWUv1IRc",
        ExportName = "sceAgcDcbCopyData",
        Target = Generation.Gen5,
        LibraryName = "libSceAgc")]
    public static int DcbCopyData(CpuContext ctx) =>
        CopyData(ctx, rawSelectors: false);

    // The DCB selectors carry the CP engine in bit 0 above the hardware selector; the ACB selectors are the MEC's
    // raw hardware values, with no engine.
    private static int CopyData(CpuContext ctx, bool rawSelectors)
    {
        var commandBufferAddress = ctx[CpuRegister.Rdi];
        var destinationSelector = (uint)(ctx[CpuRegister.Rsi] & 0xFF);
        var destinationPolicy = (uint)(ctx[CpuRegister.Rdx] & 0xFF);
        var destinationAddress = ctx[CpuRegister.Rcx];
        var sourceSelector = (uint)(ctx[CpuRegister.R8] & 0xFF);
        var sourcePolicy = (uint)(ctx[CpuRegister.R9] & 0xFF);
        var stackAddress = ctx[CpuRegister.Rsp];

        if (!TryReadUInt64(ctx, stackAddress + sizeof(ulong), out var sourceValue) ||
            !TryReadUInt64(ctx, stackAddress + (2 * sizeof(ulong)), out var elementSizeRaw) ||
            !TryReadUInt64(ctx, stackAddress + (3 * sizeof(ulong)), out var confirmWriteRaw) ||
            commandBufferAddress == 0 ||
            !TryAllocateCommandDwords(ctx, commandBufferAddress, 6, out var packetAddress))
        {
            return ReturnPointer(ctx, 0);
        }

        var elementSize = (uint)(elementSizeRaw & 0xFF);
        var confirmWrite = (uint)(confirmWriteRaw & 0xFF);
        var selectors = rawSelectors
            ? (sourceSelector & 0xFu) | ((destinationSelector & 0xFu) << 8)
            : ((sourceSelector >> 1) & 0xFu) | (((destinationSelector >> 1) & 0xFu) << 8) | ((sourceSelector & 0x1u) << 30);
        var control =
            selectors |
            ((sourcePolicy & 0x3u) << 13) |
            ((elementSize & 0x1u) << 16) |
            ((confirmWrite & 0x1u) << 20) |
            ((destinationPolicy & 0x3u) << 25);

        if (!TryWriteUInt32(ctx, packetAddress, Pm4(6, ItCopyData, 0)) ||
            !TryWriteUInt32(ctx, packetAddress + 4, control) ||
            !TryWriteUInt32(ctx, packetAddress + 8, (uint)sourceValue) ||
            !TryWriteUInt32(ctx, packetAddress + 12, (uint)(sourceValue >> 32)) ||
            !TryWriteUInt32(ctx, packetAddress + 16, (uint)destinationAddress) ||
            !TryWriteUInt32(ctx, packetAddress + 20, (uint)(destinationAddress >> 32)))
        {
            return ReturnPointer(ctx, 0);
        }

        TraceAgc(
            $"agc.{(rawSelectors ? "acb" : "dcb")}_copy_data buf=0x{commandBufferAddress:X16} cmd=0x{packetAddress:X16} " +
            $"dstSel=0x{destinationSelector:X2} srcSel=0x{sourceSelector:X2} " +
            $"dst=0x{destinationAddress:X16} src=0x{sourceValue:X16} control=0x{control:X8}");
        return ReturnPointer(ctx, packetAddress);
    }

    // Matches the fixed 6-dword COPY_DATA packet DcbCopyData and AcbCopyData write.
    [SysAbiExport(
        Nid = "b5u0Jzm8TF8",
        ExportName = "sceAgcDcbCopyDataGetSize",
        Target = Generation.Gen5,
        LibraryName = "libSceAgc")]
    [SysAbiExport(
        Nid = "CbQh3DKMSno",
        ExportName = "sceAgcAcbCopyDataGetSize",
        Target = Generation.Gen5,
        LibraryName = "libSceAgc")]
    public static int CopyDataGetSize(CpuContext ctx)
    {
        ctx[CpuRegister.Rax] = 6u * sizeof(uint);
        return (int)ctx[CpuRegister.Rax];
    }

    // The ACB form takes the same arguments; its selectors are the raw MEC values.
    [SysAbiExport(
        Nid = "qzMN2XKGA4k",
        ExportName = "sceAgcAcbCopyData",
        Target = Generation.Gen5,
        LibraryName = "libSceAgc")]
    public static int AcbCopyData(CpuContext ctx) =>
        CopyData(ctx, rawSelectors: true);

    [SysAbiExport(
        Nid = "WmAc2MEj6Io",
        ExportName = "sceAgcDcbDmaData",
        Target = Generation.Gen5,
        LibraryName = "libSceAgc")]
    public static int DcbDmaData(CpuContext ctx)
    {
        var commandBufferAddress = ctx[CpuRegister.Rdi];
        var engine = (uint)(ctx[CpuRegister.Rsi] & 0xFF);
        var destination = (uint)(ctx[CpuRegister.Rdx] & 0xFF);
        var destinationCachePolicy = (uint)(ctx[CpuRegister.Rcx] & 0xFF);
        var source = (uint)(ctx[CpuRegister.R9] & 0xFF);
        var destinationAddress = ctx[CpuRegister.R8];
        var stackAddress = ctx[CpuRegister.Rsp];
        if (!TryReadUInt64(ctx, stackAddress + sizeof(ulong), out var sourceCachePolicyRaw) ||
            !TryReadUInt64(ctx, stackAddress + (2 * sizeof(ulong)), out var sourceAddress) ||
            !TryReadUInt32(ctx, stackAddress + (3 * sizeof(ulong)), out var byteCount) ||
            !TryReadUInt64(ctx, stackAddress + (4 * sizeof(ulong)), out var waitForPreviousRaw) ||
            !TryReadUInt64(ctx, stackAddress + (5 * sizeof(ulong)), out var writeConfirmRaw) ||
            !TryReadUInt64(ctx, stackAddress + (6 * sizeof(ulong)), out var blockEngineRaw))
        {
            return ReturnPointer(ctx, 0);
        }

        // A copy between two memory ranges moves any number of bytes (a table of 1,024 u16 pairs followed by one
        // half-float is 4,098 bytes); only fills and GDS transfers move whole dwords.
        var memoryCopy = destination is 0 or 3 && source is 0 or 3;
        if (commandBufferAddress == 0 || ((byteCount & 3) != 0 && !memoryCopy))
        {
            return ReturnPointer(ctx, 0);
        }

        sourceAddress = source switch
        {
            0x14 => engine == 1 ? 0x30148u : 0x30174u,
            0x24 => engine == 1 ? 0x30150u : 0x3017Cu,
            0x64 => engine == 1 ? 0x30158u : 0x30184u,
            _ => sourceAddress,
        };
        // One write for the whole packet: each guest write is checked against the GPU caches.
        if (!TryEmitDmaPacket(ctx, commandBufferAddress, engine, destination, destinationCachePolicy,
                destinationAddress, source, (uint)sourceCachePolicyRaw, sourceAddress, byteCount,
                (uint)waitForPreviousRaw, (uint)writeConfirmRaw, (uint)blockEngineRaw, out var commandAddress))
        {
            return ReturnPointer(ctx, 0);
        }

        TraceAgc($"agc.dcb_dma_data buf=0x{commandBufferAddress:X16} cmd=0x{commandAddress:X16} " +
            $"dst=0x{destinationAddress:X16} src=0x{sourceAddress:X16} bytes={byteCount} " +
            $"dst_sel={destination} src_sel={source} engine={engine}");
        return ReturnPointer(ctx, commandAddress);
    }

    [SysAbiExport(
        Nid = "2ccJz9LQI+w",
        ExportName = "sceAgcDcbDmaDataGetSize",
        Target = Generation.Gen5,
        LibraryName = "libSceAgc")]
    public static int DcbDmaDataGetSize(CpuContext ctx)
    {
        ctx[CpuRegister.Rax] = 7u * sizeof(uint);
        return (int)ctx[CpuRegister.Rax];
    }

    [SysAbiExport(
        Nid = "-RnpfpxIhec",
        ExportName = "sceAgcAcbDmaData",
        Target = Generation.Gen5,
        LibraryName = "libSceAgc")]
    public static int AcbDmaData(CpuContext ctx)
    {
        var commandBufferAddress = ctx[CpuRegister.Rdi];
        var destinationSelector = (uint)(ctx[CpuRegister.Rsi] & 0xFF);
        var destinationCachePolicy = (uint)(ctx[CpuRegister.Rdx] & 0xFF);
        var destinationAddress = ctx[CpuRegister.Rcx];
        var sourceSelector = (uint)(ctx[CpuRegister.R8] & 0xFF);
        var sourceCachePolicy = (uint)(ctx[CpuRegister.R9] & 0xFF);
        var stackAddress = ctx[CpuRegister.Rsp];
        if (!TryReadUInt64(ctx, stackAddress + sizeof(ulong), out var sourceOrImmediate) ||
            !TryReadUInt32(ctx, stackAddress + (2 * sizeof(ulong)), out var byteCount) ||
            !TryReadUInt64(ctx, stackAddress + (3 * sizeof(ulong)), out var waitForPrevious) ||
            !TryReadUInt64(ctx, stackAddress + (4 * sizeof(ulong)), out var writeConfirm) ||
            commandBufferAddress == 0)
        {
            return ReturnPointer(ctx, 0);
        }

        sourceOrImmediate = sourceSelector switch
        {
            0x14 => 0x30174,
            0x24 => 0x3017C,
            0x25 => 0x30184,
            _ => sourceOrImmediate,
        };
        if (!TryEmitDmaPacket(ctx, commandBufferAddress, 0, destinationSelector, destinationCachePolicy,
                destinationAddress, sourceSelector, sourceCachePolicy, sourceOrImmediate, byteCount,
                (uint)waitForPrevious, (uint)writeConfirm, 0, out var commandAddress))
        {
            return ReturnPointer(ctx, 0);
        }
        return ReturnPointer(ctx, commandAddress);
    }

    private static bool TryEmitDmaPacket(CpuContext ctx, ulong buffer, uint engine, uint destination,
        uint destinationPolicy, ulong destinationAddress, uint source, uint sourcePolicy, ulong sourceValue,
        uint bytes, uint wait, uint confirm, uint block, out ulong packet)
    {
        if (bytes > MaxDmaDataBytes)
        {
            if (Interlocked.Exchange(ref _oversizedDmaReported, 1) == 0)
            {
                Console.Error.WriteLine($"[AGC][WARN] A DMA of {bytes} bytes is longer than a DMA_DATA packet can count; refused, reported once.");
            }

            packet = 0;
            return false;
        }

        var control = (engine & 1) | ((sourcePolicy & 3) << 13) | ((destination & 3) << 20) |
            ((destinationPolicy & 3) << 25) | ((source & 3) << 29) | ((block & 1) << 31);
        var command = (bytes & 0x03FF_FFFFu) | ((source & 4) << 24) | ((destination & 4) << 25) |
            ((source & 8) << 25) | ((destination & 8) << 26) | ((wait & 1) << 30) | ((confirm & 1) << 31);
        return TryEmitCommandDwords(ctx, buffer, out packet, Pm4(7, PacketOpcode.DmaData, 0), control,
            (uint)sourceValue, (uint)(sourceValue >> 32), (uint)destinationAddress, (uint)(destinationAddress >> 32), command);
    }

    [SysAbiExport(
        Nid = "M0ttm8h7SKA",
        ExportName = "sceAgcAcbDmaDataGetSize",
        Target = Generation.Gen5,
        LibraryName = "libSceAgc")]
    public static int AcbDmaDataGetSize(CpuContext ctx)
    {
        ctx[CpuRegister.Rax] = 7u * sizeof(uint);
        return (int)ctx[CpuRegister.Rax];
    }
}
