// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using SharpEmu.HLE;
using SharpEmu.Libs.Gpu.GpuCommands.Packets;
using SharpEmu.Libs.Gpu;
using SharpEmu.Libs.Kernel;
using SharpEmu.Libs.VideoOut;

namespace SharpEmu.Libs.Agc;

public static partial class AgcExports
{
    // This partial handles AGC event signaling, including flips and queued interrupts.

    private static readonly bool _traceAgcEqAccessors = string.Equals(
        Environment.GetEnvironmentVariable("SHARPEMU_TRACE_AGC_EQ_ACCESSORS"),
        "1",
        StringComparison.Ordinal);
    private static long _agcEqAccessorTraceCount;

    [SysAbiExport(
        Nid = "cFazmnXpJOE",
        ExportName = "sceAgcAcbEventWrite",
        Target = Generation.Gen5,
        LibraryName = "libSceAgc")]
    public static int AcbEventWrite(CpuContext ctx)
    {
        var commandBufferAddress = ctx[CpuRegister.Rdi];
        var eventType = (byte)ctx[CpuRegister.Rsi];
        var eventWord = (uint)(eventType & 0x3F) | (eventType == 7 ? 4u << 8 : 0u);
        if (commandBufferAddress == 0 ||
            !TryEmitCommandDwords(ctx, commandBufferAddress, out var commandAddress,
                Pm4(2, ItEventWrite, 0), eventWord))
        {
            return ReturnPointer(ctx, 0);
        }

        return ReturnPointer(ctx, commandAddress);
    }

    [SysAbiExport(
        Nid = "aJf+j5yntiU",
        ExportName = "sceAgcDcbEventWrite",
        Target = Generation.Gen5,
        LibraryName = "libSceAgc")]
    public static int DcbEventWrite(CpuContext ctx)
    {
        var commandBufferAddress = ctx[CpuRegister.Rdi];
        var eventType = (uint)(ctx[CpuRegister.Rsi] & 0xFF);
        var eventAddress = ctx[CpuRegister.Rdx];
        if (commandBufferAddress == 0 || eventType > 0x3F)
        {
            return ReturnPointer(ctx, 0);
        }

        var hasAddress = eventType is 0x38 or 0x39;
        var packetDwords = hasAddress ? 4u : 2u;
        var eventIndex = hasAddress ? 1u : eventType is 0x07 or 0x0F or 0x10 ? 4u : 0u;
        Span<uint> packet = stackalloc uint[4]
        {
            Pm4(packetDwords, ItEventWrite, 0), eventType | (eventIndex << 8),
            (uint)eventAddress & ~7u, (uint)(eventAddress >> 32),
        };
        if (!TryEmitCommandDwords(ctx, commandBufferAddress, out var commandAddress, packet[..(int)packetDwords]))
        {
            return ReturnPointer(ctx, 0);
        }

        TraceAgc($"agc.dcb_event_write buf=0x{commandBufferAddress:X16} cmd=0x{commandAddress:X16} type={eventType}");
        return ReturnPointer(ctx, commandAddress);
    }

    // The compute queue always uses the two-dword EVENT_WRITE.
    [SysAbiExport(
        Nid = "Y-5vneiBtzk",
        ExportName = "sceAgcAcbEventWriteGetSize",
        Target = Generation.Gen5,
        LibraryName = "libSceAgc")]
    public static int AcbEventWriteGetSize(CpuContext ctx) => ctx.SetReturn(2 * sizeof(uint));

    // Matches the packet DcbEventWrite writes: 4 dwords for the two event types that carry an address, 2 for the rest.
    [SysAbiExport(
        Nid = "C4l9fB17t8w",
        ExportName = "sceAgcDcbEventWriteGetSize",
        Target = Generation.Gen5,
        LibraryName = "libSceAgc")]
    public static int DcbEventWriteGetSize(CpuContext ctx)
    {
        ctx[CpuRegister.Rax] = (uint)(ctx[CpuRegister.Rdi] & 0xFF) switch
        {
            0x38 or 0x39 => 4u * sizeof(uint),
            <= 0x3F => 2u * sizeof(uint),
            _ => 0,
        };
        return (int)ctx[CpuRegister.Rax];
    }

    [SysAbiExport(
        Nid = "MWiElSNE8j8",
        ExportName = "sceAgcDcbWaitUntilSafeForRendering",
        Target = Generation.Gen5,
        LibraryName = "libSceAgc")]
    public static int DcbWaitUntilSafeForRendering(CpuContext ctx)
    {
        var buffer = ctx[CpuRegister.Rdi];
        var handle = (int)ctx[CpuRegister.Rsi];
        var index = (int)ctx[CpuRegister.Rdx];
        Span<uint> words = stackalloc uint[RenderingWaitPacketDwords];
        if (buffer == 0 || !TryBuildRenderingWaitPacket(ctx, handle, index, words))
            return ReturnPointer(ctx, 0);

        return ReturnPointer(ctx, TryEmitCommandDwords(ctx, buffer, out var cmd, words) ? cmd : 0);
    }

    private const int RenderingWaitPacketDwords = 32;

    private static bool TryBuildRenderingWaitPacket(CpuContext ctx, int handle, int index, Span<uint> words)
    {
        if (!VideoOutExports.TryGetAgcBufferLabel(ctx, handle, index, out var label))
            return false;

        words.Clear();
        uint tag = 0xcb000000u | ((uint)index & 31);
        words[0] = words[12] = 0xc0017904;
        words[1] = words[13] = 0x342;
        words[2] = tag;
        words[14] = tag | 0x20;
        words[3] = index >= 0 ? Pm4(9, 0x93, 0) : Pm4(9, ItNop, 0);
        words[15] = Pm4(17, ItNop, 0);
        if (index >= 0)
        {
            words[4] = 0x06000113;
            words[5] = (uint)label;
            words[6] = (uint)(label >> 32);
            words[9] = words[10] = uint.MaxValue;
            words[11] = 0x40;
            var before = VideoOutExports.NextFlipRequestId;
            words[16] = VideoOutExports.WaitFlipPadMagic;
            words[17] = (uint)handle;
            words[18] = (uint)index;
            words[19] = (uint)before;
            words[20] = (uint)(before >> 32);
            words[21] = words[22] = uint.MaxValue;
        }
        return true;
    }

    [SysAbiExport(
        Nid = "0MtUJ3BpGhE",
        ExportName = "sceAgcDriverGetWaitRenderingPacketSizeInDwords",
        Target = Generation.Gen5,
        LibraryName = "libSceAgcDriver")]
    public static int DriverGetWaitRenderingPacketSizeInDwords(CpuContext ctx)
    {
        ctx[CpuRegister.Rax] = RenderingWaitPacketDwords;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "u8BkdHb1+Po",
        ExportName = "sceAgcDriverWaitUntilSafeForRendering",
        Target = Generation.Gen5,
        LibraryName = "libSceAgcDriver")]
    public static int DriverWaitUntilSafeForRendering(CpuContext ctx)
    {
        var cursorAddress = ctx[CpuRegister.Rdi];
        var capacity = (uint)ctx[CpuRegister.Rsi];
        var mode = (uint)ctx[CpuRegister.Rdx];
        var handle = (int)ctx[CpuRegister.Rcx];
        var index = (int)ctx[CpuRegister.R8];
        if (cursorAddress == 0 || capacity < RenderingWaitPacketDwords || mode != 0 || index < 0)
            return SetReturn(ctx, OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT);

        if (!ctx.TryReadUInt64(cursorAddress, out var target) || target == 0)
            return SetReturn(ctx, OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT);

        Span<uint> words = stackalloc uint[RenderingWaitPacketDwords];
        if (!TryBuildRenderingWaitPacket(ctx, handle, index, words))
            return SetReturn(ctx, OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT);

        if (!ctx.Memory.TryWrite(target, System.Runtime.InteropServices.MemoryMarshal.AsBytes(words)) ||
            !ctx.TryWriteUInt64(cursorAddress, target + RenderingWaitPacketDwords * sizeof(uint)))
            return SetReturn(ctx, OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT);

        return SetReturn(ctx, OrbisGen2Result.ORBIS_GEN2_OK);
    }

    [SysAbiExport(
        Nid = "YUeqkyT7mEQ",
        ExportName = "sceAgcDcbSetFlip",
        Target = Generation.Gen5,
        LibraryName = "libSceAgc")]
    public static int DcbSetFlip(CpuContext ctx)
    {
        var buffer = ctx[CpuRegister.Rdi];
        int handle = (int)ctx[CpuRegister.Rsi], index = (int)ctx[CpuRegister.Rdx], mode = (int)ctx[CpuRegister.Rcx];
        var arg = ctx[CpuRegister.R8];
        if (buffer == 0 || index is < -2 or > 15 || !TryPrepareCommandDwords(ctx, buffer, 64, false, out _) ||
            !VideoOutExports.TryGetAgcBufferLabel(ctx, handle, index, out var label) ||
            !VideoOutExports.ReserveAgcFlip(handle, index, mode, (long)arg, out var id))
            return ReturnPointer(ctx, 0);

        Span<uint> words = stackalloc uint[64];
        words.Clear();
        var context = 0x08000000u | (uint)(id & 255);
        words[0] = 0xc0027904;
        words[1] = 0x342;
        words[2] = 0xc7010000u | (((uint)mode & 15) << 8) | (((uint)index & 31) << 3);
        words[4] = 0xc0043704;
        words[5] = 0x06010000;
        words[6] = 0xc343;
        words[8] = (uint)arg;
        words[9] = (uint)(arg >> 32);
        words[10] = Pm4(8, 0x49, 0);
        words[11] = 0x06200504;
        words[12] = label == 0 ? 0x02010000u : 0x42010000u;
        words[13] = (uint)label;
        words[14] = (uint)(label >> 32);
        words[15] = label == 0 ? 0u : 1u;
        words[17] = context;
        words[18] = Pm4(46, ItNop, 0);
        words[20] = (uint)handle;
        words[21] = (uint)index;
        words[22] = (uint)mode;
        words[23] = (uint)arg;
        words[24] = (uint)(arg >> 32);
        words[25] = context;
        if (TryEmitCommandDwords(ctx, buffer, out var cmd, words)) return ReturnPointer(ctx, cmd);
        VideoOutExports.CancelFlip(id);
        return ReturnPointer(ctx, 0);
    }

    // AsyncCommandBuffer::setFlip(handle, index, mode, arg) takes the draw buffer's arguments and records the same
    // packets: the interpreter handles the flip marker and its end-of-pipe label on either queue.
    [SysAbiExport(
        Nid = "ebixW91gpPw",
        ExportName = "sceAgcAcbSetFlip",
        Target = Generation.Gen5,
        LibraryName = "libSceAgc")]
    public static int AcbSetFlip(CpuContext ctx) => DcbSetFlip(ctx);

    [SysAbiExport(
        Nid = "w2rJhmD+dsE",
        ExportName = "sceAgcDriverAddEqEvent",
        Target = Generation.Gen5,
        LibraryName = "libSceAgcDriver")]
    public static int DriverAddEqEvent(CpuContext ctx)
    {
        var equeue = ctx[CpuRegister.Rdi];
        var eventId = ctx[CpuRegister.Rsi];
        var userData = ctx[CpuRegister.Rdx];
        if (!KernelEventQueueCompatExports.RegisterEvent(
                equeue,
                eventId,
                KernelEventQueueCompatExports.KernelEventFilterGraphics,
                userData))
        {
            return SetReturn(ctx, OrbisGen2Result.ORBIS_GEN2_ERROR_NOT_FOUND);
        }

        TraceAgc($"agc.driver_add_eq_event eq=0x{equeue:X16} id=0x{eventId:X16} udata=0x{userData:X16}");
        return SetReturn(ctx, OrbisGen2Result.ORBIS_GEN2_OK);
    }

    [SysAbiExport(
        Nid = "DL2RXaXOy88",
        ExportName = "sceAgcDriverDeleteEqEvent",
        Target = Generation.Gen5,
        LibraryName = "libSceAgcDriver")]
    public static int DriverDeleteEqEvent(CpuContext ctx)
    {
        var equeue = ctx[CpuRegister.Rdi];
        var eventId = ctx[CpuRegister.Rsi];
        if (!KernelEventQueueCompatExports.DeleteRegisteredEvent(
                equeue,
                eventId,
                KernelEventQueueCompatExports.KernelEventFilterGraphics))
        {
            return SetReturn(ctx, OrbisGen2Result.ORBIS_GEN2_ERROR_NOT_FOUND);
        }

        TraceAgc($"agc.driver_delete_eq_event eq=0x{equeue:X16} id=0x{eventId:X16}");
        return SetReturn(ctx, OrbisGen2Result.ORBIS_GEN2_OK);
    }

    [SysAbiExport(
        Nid = "5CdQTZIQPxM",
        ExportName = "sceAgcDriverGetEqEventType",
        Target = Generation.Gen5,
        LibraryName = "libSceAgcDriver")]
    public static int DriverGetEqEventType(CpuContext ctx)
    {
        var eventAddress = ctx[CpuRegister.Rdi];
        if (!TryReadUInt32(ctx, eventAddress, out var eventType))
        {
            return SetReturn(ctx, OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT);
        }

        ctx[CpuRegister.Rax] = eventType;
        TraceAgcEqAccessor(ctx, "event_type", eventAddress, eventType);
        return unchecked((int)eventType);
    }

    [SysAbiExport(
        Nid = "Zw7uUVPulbw",
        ExportName = "sceAgcDriverGetEqContextId",
        Target = Generation.Gen5,
        LibraryName = "libSceAgcDriver")]
    public static int DriverGetEqContextId(CpuContext ctx)
    {
        var eventAddress = ctx[CpuRegister.Rdi];
        if (!TryReadUInt64(ctx, eventAddress + 0x10, out var eventData))
        {
            return SetReturn(ctx, OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT);
        }

        var contextId = (uint)eventData & 0x07FF_FFFFu;
        ctx[CpuRegister.Rax] = contextId;
        TraceAgcEqAccessor(ctx, "context_id", eventAddress, contextId);
        return unchecked((int)contextId);
    }

    private static void TraceAgcEqAccessor(
        CpuContext ctx,
        string accessor,
        ulong eventAddress,
        uint result)
    {
        if (!_traceAgcEqAccessors)
        {
            return;
        }

        var count = Interlocked.Increment(ref _agcEqAccessorTraceCount);
        if (count > 64 && (count & (count - 1)) != 0)
        {
            return;
        }

        Span<byte> eventBytes = stackalloc byte[0x20];
        if (!ctx.Memory.TryRead(eventAddress, eventBytes))
        {
            Console.Error.WriteLine(
                $"[LOADER][TRACE] agc.eq_accessor count={count} " +
                $"accessor={accessor} event=0x{eventAddress:X16} " +
                $"result=0x{result:X8} snapshot=unreadable");
            return;
        }

        var ident = BinaryPrimitives.ReadUInt64LittleEndian(eventBytes[0x00..]);
        var filter = BinaryPrimitives.ReadInt16LittleEndian(eventBytes[0x08..]);
        var flags = BinaryPrimitives.ReadUInt16LittleEndian(eventBytes[0x0A..]);
        var filterFlags = BinaryPrimitives.ReadUInt32LittleEndian(eventBytes[0x0C..]);
        var data = BinaryPrimitives.ReadUInt64LittleEndian(eventBytes[0x10..]);
        var userData = BinaryPrimitives.ReadUInt64LittleEndian(eventBytes[0x18..]);
        Console.Error.WriteLine(
            $"[LOADER][TRACE] agc.eq_accessor count={count} accessor={accessor} " +
            $"event=0x{eventAddress:X16} result=0x{result:X8} " +
            $"ident=0x{ident:X16} filter={filter} flags=0x{flags:X4} " +
            $"fflags=0x{filterFlags:X8} data=0x{data:X16} " +
            $"udata=0x{userData:X16} thread='{Thread.CurrentThread.Name}' " +
            $"managed={Environment.CurrentManagedThreadId}");
    }
    private static bool TryReadQueuedInterruptCondition(
        CpuContext ctx,
        uint interrupt,
        ulong address,
        out ulong value)
    {
        value = 0;
        if (interrupt == 5)
        {
            if (!TryReadLiveUInt32(ctx, address, out var value32))
            {
                return false;
            }

            value = value32;
            return true;
        }

        return interrupt == 6 && TryReadLiveUInt64(ctx, address, out value);
    }

}
