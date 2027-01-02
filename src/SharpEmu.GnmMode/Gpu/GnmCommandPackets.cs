// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using SharpEmu.HLE;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.GpuCommands.Registers;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.GnmMode.Shaders;
using SharpEmu.GnmMode.Libraries.VideoOut;
using SharpEmu.Libs.Gpu.Images;

namespace SharpEmu.GnmMode.Gpu;

internal static class GnmCommandPackets
{
    internal static readonly PacketHandler?[] Handlers = CreateHandlers();

    internal static PacketHandler?[] WithFlipLabels(Action<ulong, uint, bool> capture)
    {
        var handlers = (PacketHandler?[])Handlers.Clone();
        handlers[PacketOpcode.Nop] = Guard(
            (GpuCommandInterpreter interpreter, in PacketContext packet, ReadOnlySpan<uint> payload) =>
            {
                if (packet.CustomCode != PacketCustomCode.Zero || payload.Length == 0 ||
                    payload[0] is not (0x68750778u or 0x68750781u))
                    return Nop(interpreter, in packet, payload);
                var interrupt = payload[0] == 0x68750781u;
                if (payload.Length < (interrupt ? 6 : 4) ||
                    interrupt && (payload[4] != 0x04 || payload[5] != 0x38))
                    throw new InvalidOperationException($"Unsupported GNM flip label at 0x{packet.PacketAddress:X16}: length={packet.Length}.");
                capture((payload[1] & ~3u) | ((ulong)payload[2] << 32), payload[3], interrupt);
                return packet.Length - 1;
            });
        return handlers;
    }

    private const uint GcnRequestedColorMaskKey = 0x400;
    private const uint ColorShaderMaskWritten = 0x403;
    private const uint ColorBase = 0x318;
    private const uint ColorStride = 15;
    private const uint ColorCmask = 7;
    private const uint ColorCmaskSlice = 8;
    private const uint CmaskSliceTileBytes = 128;
    private const uint ExtentHintHeader = 0xC0001000;
    private const uint DepthSetupValues = 8;
    private const ulong DepthHintDistance = 12;
    private const int SampleLocationRegisters = 16;
    private static readonly ConcurrentDictionary<string, byte> Reported = new();
    private static readonly ConcurrentDictionary<uint, byte> ReportedConsumption = new();
    private const uint HullResource1 = 0x10A;
    private const uint HullResource2 = 0x10B;
    private const uint HullUserData = 0x10C;
    private const uint LocalResource1 = 0x14A;
    private const uint LocalResource2 = 0x14B;
    private const uint LocalUserData = 0x14C;
    private const uint StageUserScalars = 16;
    private const uint JoinedHullUserScalars = 1u << 27;
    private const uint ShaderStages = 0x2D5;
    private const uint GcnTessellationStages = 0x45;
    private const uint MergedTessellationStages = 1u | 1u << 2 | 1u << 3 | 1u << 8 | 1u << 13 | 1u << 25;
    private static readonly bool TessellationEnabled = Environment.GetEnvironmentVariable("SHARPEMU_GNM_TESSELLATION") != "0";
    private static ICpuMemory? _memory;

    internal static void Reset(ICpuMemory memory)
    {
        _memory = memory;
        GnmDepthTargets.Reset(memory);
        GnmCommandBufferCopies.Reset(memory);
    }

    internal sealed class StageResources
    {
        public uint Local;
        public uint Hull;
    }

    internal sealed class TargetExtents
    {
        private const int MaxKnownHints = 4096;

        public ulong ColorHintAddress = ulong.MaxValue;
        public int ColorHintSlot = -1;
        public ulong DepthHintAddress = ulong.MaxValue;
        public ulong DepthHintTarget;
        public readonly uint[] Hints = new uint[8];
        public readonly ulong[] GuestAddresses = new ulong[8];
        public readonly Dictionary<ulong, uint> ColorHints = new();
        public readonly Dictionary<ulong, uint> DepthHints = new();

        public static void Remember(Dictionary<ulong, uint> hints, ulong address, uint hint)
        {
            if (address == 0)
                return;
            if (hints.Count >= MaxKnownHints && !hints.ContainsKey(address))
                hints.Clear();
            hints[address] = hint;
        }
    }

    private static PacketHandler?[] CreateHandlers()
    {
        var handlers = new PacketHandler?[256];
        for (var i = 0; i < handlers.Length; i++)
            if (PacketDispatchTable.Opcodes[i] is { } agcHandler)
                handlers[i] = (GpuCommandInterpreter interpreter, in PacketContext packet, ReadOnlySpan<uint> payload) =>
                {
                    // Most AGC handlers encode the queue type implicitly rather than in header bit 1.
                    var normalized = packet with { Header = packet.Header & ~2u };
                    return agcHandler(interpreter, in normalized, payload);
                };
        handlers[PacketOpcode.Nop] = Nop;
        handlers[PacketOpcode.ReleaseMemory] = ReleaseMemory;
        handlers[PacketOpcode.EventWriteEndOfPipe] = EventWriteEndOfPipe;
        handlers[PacketOpcode.EventWriteEndOfShader] = EventWriteEndOfShader;
        handlers[PacketOpcode.MemorySemaphore] = MemorySemaphore;
        handlers[PacketOpcode.DmaData] = DmaData;
        handlers[PacketOpcode.SetContextRegister] = SetContextRegisters;
        handlers[SetConfigRegisterOpcode] = SetConfigRegisters;
        handlers[PacketOpcode.SetShaderRegister] = SetShaderRegisters;
        handlers[PacketOpcode.IndirectBuffer] = IndirectBuffer;
        handlers[PacketOpcode.DispatchDirect] = DispatchDirect;
        handlers[PacketOpcode.DispatchIndirect] = DispatchIndirect;
        handlers[PacketOpcode.DrawIndirect] = DrawIndirect;
        handlers[PacketOpcode.DrawIndexIndirect] = DrawIndirect;
        handlers[PacketOpcode.DrawIndexOffset2] = DrawIndexOffset;
        handlers[PacketOpcode.WaitOnCeCounter] = WaitOnCeCounter;
        handlers[PacketOpcode.IncrementDeCounter] = IncrementDeCounter;
        handlers[PacketOpcode.GetLodStats] = GetLodStats;
        handlers[PacketOpcode.SetBase] = PacketDispatchTable.Opcodes[PacketOpcode.SetBase];
        for (var i = 0; i < handlers.Length; i++)
            if (handlers[i] is { } handler)
                handlers[i] = Guard(handler);
        return handlers;
    }

    private static PacketHandler Guard(PacketHandler handler) =>
        (GpuCommandInterpreter interpreter, in PacketContext packet, ReadOnlySpan<uint> payload) =>
        {
            // GNM uses EOP labels to retire the UI and vertex upload buffers.
            _ = GnmRegisterPackets.Of(interpreter);
            var consumed = handler(interpreter, in packet, payload);
            if (GnmDiagnostics.Log && consumed + 1 != packet.Length && ReportedConsumption.TryAdd(PacketHeader.Opcode(packet.Header), 0))
                Console.Error.WriteLine($"[GNMMODE][TRACE] GNM packet consumed {consumed + 1} dwords " +
                    $"but its header holds {packet.Length}: opcode=0x{PacketHeader.Opcode(packet.Header):X2} address=0x{packet.PacketAddress:X16}. Further occurrences are omitted.");
            return consumed;
        };

    internal static bool DropsOverrunningNop(uint header, uint remaining, ulong address)
    {
        if (header >> 30 != 3 || PacketHeader.Opcode(header) != PacketOpcode.Nop || PacketHeader.Length(header) <= remaining)
            return false;
        Report("nop-overrun-runtime", $"[GNMMODE][WARN] GNM command buffer ends inside a NOP at execution: address=0x{address:X16} " +
            $"header=0x{header:X8} length={PacketHeader.Length(header)} remaining={remaining}; the NOP is dropped. Further occurrences are omitted.");
        return true;
    }

    internal static bool WritesAllSampleLocations(uint offset, int values) =>
        offset == ContextRegisterOffset.PaScAaSampleLocations0 && values == SampleLocationRegisters;

    internal static bool IsTranslated(uint offset) =>
        offset is >= ColorBase and < 0x390 or 0x16 or 0x102 or 0x2A5 || TranslatesRepeatably(offset);

    internal static bool TranslatesRepeatably(uint offset) =>
        offset is ContextRegisterOffset.CbTargetMask or ContextRegisterOffset.CbShaderMask or ContextRegisterOffset.CbColorControl or
            0x2A8 or 0x2A9 or ShaderStages || IsUnmodeledContextRegister(offset);

    // GCN has a 21-bit count. DIS_WC and the two byte-swap fields occupy bits
    // that the native DMA decoder includes in its wider byte count.
    private const uint DmaCountMask = 0x1F_FFFF;
    private const uint DmaDisableWriteConfirm = 1u << 21;
    private const uint DmaL2ToL2 = (3u << 29) | (3u << 20);

    // An asynchronous L2 read back to the same address without confirmation
    // only warms the cache. It neither publishes new bytes nor orders a queue.
    internal static bool OnlyWarmsCache(in PacketContext packet, ReadOnlySpan<uint> payload) =>
        (packet.Header & ~2u) == PacketHeader.Make(7, PacketOpcode.DmaData) && payload.Length == 6 &&
        payload[0] == DmaL2ToL2 && (payload[5] & ~DmaCountMask) == DmaDisableWriteConfirm &&
        (payload[1] | payload[2]) != 0 && payload[1] == payload[3] && payload[2] == payload[4];

    private static uint DmaData(GpuCommandInterpreter interpreter, in PacketContext packet, ReadOnlySpan<uint> payload)
    {
        var normalized = packet with { Header = packet.Header & ~2u };
        var handler = PacketDispatchTable.Opcodes[PacketOpcode.DmaData]!;
        if (normalized.Header != PacketHeader.Make(7, PacketOpcode.DmaData) || payload.Length != 6)
            return handler(interpreter, in normalized, payload);

        const uint swapMask = 0xFu << 22;
        var command = payload[5];
        if ((command & swapMask) != 0)
            throw new InvalidOperationException($"Unsupported GNM DMA byte swap at 0x{packet.PacketAddress:X16}: command=0x{command:X8}.");
        if ((command & DmaDisableWriteConfirm) == 0)
            return handler(interpreter, in normalized, payload);
        if (OnlyWarmsCache(in packet, payload))
            return 6;

        return handler(interpreter, in normalized,
            [payload[0], payload[1], payload[2], payload[3], payload[4], command & ~DmaDisableWriteConfirm]);
    }

    private static uint EventWriteEndOfShader(GpuCommandInterpreter interpreter, in PacketContext packet, ReadOnlySpan<uint> payload)
    {
        var normalized = packet with { Header = packet.Header | 2u };
        var handler = PacketDispatchTable.Opcodes[PacketOpcode.EventWriteEndOfShader]!;
        const uint PixelShaderDone = 0x30;
        const uint ComputeShaderDone = 0x2F;
        const uint EndOfShaderIndex = 6u << 8;
        const uint SignalFence = 2u << 29;
        if (payload.Length == 4 && payload[0] == (EndOfShaderIndex | PixelShaderDone) &&
            (payload[2] & 0xFFFF_0000u) == SignalFence)
        {
            // The scheduled fence waits for prior GPU work for either shader stage.
            return handler(interpreter, in normalized,
                [EndOfShaderIndex | ComputeShaderDone, payload[1], payload[2], payload[3]]);
        }

        return handler(interpreter, in normalized, payload);
    }

    private static uint WaitOnCeCounter(GpuCommandInterpreter interpreter, in PacketContext packet, ReadOnlySpan<uint> payload)
    {
        GnmConstantEngine.WaitOnConstantEngine(interpreter);
        return packet.Length - 1;
    }

    private static uint IncrementDeCounter(GpuCommandInterpreter interpreter, in PacketContext packet, ReadOnlySpan<uint> payload)
    {
        var normalized = packet with { Header = PacketHeader.Make(2, PacketOpcode.IncrementDeCounter) };
        _ = PacketDispatchTable.Opcodes[PacketOpcode.IncrementDeCounter]!(interpreter, in normalized, [0u]);
        return packet.Length - 1;
    }

    private const uint LodStatsSizeBias = 32;
    private const uint LodStatsAddressHighMask = 3;

    private static uint GetLodStats(GpuCommandInterpreter interpreter, in PacketContext packet, ReadOnlySpan<uint> payload)
    {
        if ((packet.Header & ~2u) != PacketHeader.Make(4, PacketOpcode.GetLodStats) || payload.Length != 3)
            throw new InvalidOperationException($"Unsupported GNM LOD statistics packet at 0x{packet.PacketAddress:X16}: " +
                $"header=0x{packet.Header:X8} payload={payload.Length}.");

        var destination = ((ulong)payload[1] << 6) | ((ulong)(payload[2] & LodStatsAddressHighMask) << 38);
        interpreter.WriteLodStatistics(destination, checked(payload[0] + LodStatsSizeBias), repeatCounters: true);
        return 3;
    }

    private static uint DispatchDirect(GpuCommandInterpreter interpreter, in PacketContext packet, ReadOnlySpan<uint> payload)
    {
        var normalized = packet with { Header = packet.Header & ~2u };
        var dispatch = PacketDispatchTable.Opcodes[PacketOpcode.DispatchDirect]!;
        if (_memory is { } memory && GnmScatterCopy.TryRun(interpreter, in normalized, payload, memory, dispatch))
            return packet.Length - 1;
        return dispatch(interpreter, in normalized, payload);
    }

    private static uint DispatchIndirect(GpuCommandInterpreter interpreter, in PacketContext packet, ReadOnlySpan<uint> payload)
    {
        var normalized = packet with { Header = packet.Header & ~3u };
        return PacketDispatchTable.Opcodes[PacketOpcode.DispatchIndirect]!(interpreter, in normalized, payload);
    }

    private static uint MemorySemaphore(GpuCommandInterpreter interpreter, in PacketContext packet, ReadOnlySpan<uint> payload)
    {
        var handler = PacketDispatchTable.Opcodes[PacketOpcode.MemorySemaphore]!;
        var normalized = packet with { Header = packet.Header & ~2u };
        if (payload.Length != 2)
            return handler(interpreter, in normalized, payload);

        // GCN packs the operation and the upper eight address bits into the same dword.
        var control = payload[1];
        if ((control & ~0xE31000FFu) != 0 || ((control >> 24) & 3) == 3)
            throw new InvalidDataException($"Unsupported GNM semaphore control 0x{control:X8} at 0x{packet.PacketAddress:X16}.");
        normalized = normalized with { Header = PacketHeader.Make(4, PacketOpcode.MemorySemaphore) };
        Span<uint> fields = [payload[0], control & 0xFF, control & 0xE0100000];
        _ = handler(interpreter, in normalized, fields);
        return 2;
    }

    private static uint DrawIndirect(GpuCommandInterpreter interpreter, in PacketContext packet, ReadOnlySpan<uint> payload)
    {
        var normalized = packet with { Header = packet.Header & ~3u };
        var handler = PacketDispatchTable.Opcodes[packet.Opcode]!;
        if (packet.Length != 5)
            return handler(interpreter, in normalized, payload);
        Span<uint> fields = stackalloc uint[4];
        payload[..4].CopyTo(fields);
        for (var index = 1; index <= 2; index++)
            if (fields[index] is >= ShaderRegisterOffset.SpiShaderUserDataVs0 and < ShaderRegisterOffset.SpiShaderUserDataVs0 + 16)
                fields[index] += ShaderRegisterOffset.SpiShaderUserDataGs0 - ShaderRegisterOffset.SpiShaderUserDataVs0;
        return handler(interpreter, in normalized, fields);
    }

    private static uint DrawIndexOffset(GpuCommandInterpreter interpreter, in PacketContext packet, ReadOnlySpan<uint> payload)
    {
        var normalized = packet with { Header = packet.Header & ~3u };
        return PacketDispatchTable.Opcodes[PacketOpcode.DrawIndexOffset2]!(interpreter, in normalized, payload);
    }

    private static uint IndirectBuffer(GpuCommandInterpreter interpreter, in PacketContext packet, ReadOnlySpan<uint> payload)
    {
        var normalized = packet with { Header = packet.Header & ~2u };
        var agcHandler = PacketDispatchTable.Opcodes[PacketOpcode.IndirectBuffer]!;
        if (packet.Length != 4 || _memory is not { } memory)
            return agcHandler(interpreter, in normalized, payload);
        var address = (payload[0] & ~3u) | ((ulong)(payload[1] & 0xFFFF) << 32);
        var words = payload[2] & 0xFFFFF;
        var trimmed = address == 0 || words == 0 ? words : WordsBeforeOverrunningNop(memory, address, words);
        if (trimmed == words || trimmed == 0)
            return agcHandler(interpreter, in normalized, payload);
        Span<uint> fields = stackalloc uint[3];
        payload[..3].CopyTo(fields);
        fields[2] = (fields[2] & ~0xFFFFFu) | trimmed;
        return agcHandler(interpreter, in normalized, fields);
    }

    internal static uint WordsBeforeOverrunningNop(ICpuMemory memory, ulong address, uint words)
    {
        var data = ArrayPool<uint>.Shared.Rent((int)words);
        try
        {
            var span = data.AsSpan(0, (int)words);
            return memory.TryRead(address, MemoryMarshal.AsBytes(span)) ? WordsBeforeOverrunningNop(span, address) : words;
        }
        finally
        {
            ArrayPool<uint>.Shared.Return(data);
        }
    }

    internal static uint WordsBeforeOverrunningNop(ReadOnlySpan<uint> data, ulong address)
    {
        var words = (uint)data.Length;
        var complete = CompletePacketWords(data, address, out var header);
        if (complete == words || ((header >> 8) & 0xFF) != PacketOpcode.Nop)
            return words;
        Report("nop-overrun", $"[GNMMODE][WARN] GNM command buffer ends inside a NOP: address=0x{address:X16} offset=0x{complete:X} " +
            $"header=0x{header:X8} length={PacketHeader.Length(header)} remaining={words - complete}; the NOP is dropped. Further occurrences are omitted.");
        return complete;
    }

    internal static uint CompleteRingWords(ICpuMemory memory, ulong address, uint words)
    {
        var data = ArrayPool<uint>.Shared.Rent((int)words);
        try
        {
            var span = data.AsSpan(0, (int)words);
            if (!memory.TryRead(address, MemoryMarshal.AsBytes(span)))
                return words;
            var complete = CompletePacketWords(span, address, out var header);
            if (GnmDiagnostics.Log && complete != words)
                Report("ring-partial", $"[GNMMODE][TRACE] GNM compute ring slice ends inside a packet: address=0x{address:X16} offset=0x{complete:X} " +
                    $"header=0x{header:X8} length={PacketHeader.Length(header)} remaining={words - complete}; the packet waits for the next doorbell. Further occurrences are omitted.");
            return complete;
        }
        finally
        {
            ArrayPool<uint>.Shared.Return(data);
        }
    }

    private static uint CompletePacketWords(ReadOnlySpan<uint> data, ulong address, out uint header)
    {
        header = 0;
        var words = (uint)data.Length;
        for (var offset = 0u; offset < words;)
        {
            var word = data[(int)offset];
            if (word == PacketHeader.FillerHeader)
            {
                offset++;
                continue;
            }
            if (word >> 30 != 3)
            {
                Report("walk-stopped", $"[GNMMODE][WARN] GNM command buffer walk stopped at a non-type-3 header: address=0x{address:X16} " +
                    $"offset=0x{offset:X} header=0x{word:X8} dwords={words}. Further occurrences are omitted.");
                return words;
            }
            var length = PacketHeader.Length(word);
            if (length > words - offset)
            {
                header = word;
                return offset;
            }
            offset += length;
        }
        return words;
    }

    private static void Report(string kind, string message)
    {
        if (Reported.TryAdd(kind, 0))
            Console.Error.WriteLine(message);
    }

    private static uint Nop(GpuCommandInterpreter interpreter, in PacketContext packet, ReadOnlySpan<uint> payload)
    {
        if (GnmConstantEngine.TryHandleMarker(interpreter, _memory, payload))
            return packet.Length - 1;
        if (packet.Header == ExtentHintHeader && payload.Length == 1)
        {
            var extents = GnmRegisterPackets.Of(interpreter).Extents;
            if (packet.PacketAddress == extents.ColorHintAddress)
            {
                extents.ColorHintAddress = ulong.MaxValue;
                extents.Hints[extents.ColorHintSlot] = payload[0];
                TargetExtents.Remember(extents.ColorHints, extents.GuestAddresses[extents.ColorHintSlot], payload[0]);
                TranslateColorTarget(interpreter, extents, extents.ColorHintSlot);
                return packet.Length - 1;
            }
            if (packet.PacketAddress == extents.DepthHintAddress)
            {
                extents.DepthHintAddress = ulong.MaxValue;
                if (IsValidExtent(payload[0]))
                    TargetExtents.Remember(extents.DepthHints, extents.DepthHintTarget, payload[0]);
                ApplyDepthExtent(interpreter, in packet, payload[0]);
                return packet.Length - 1;
            }
        }

        if (packet.CustomCode == PacketCustomCode.Zero && payload.Length != 0 &&
            (payload[0] & 0xFFFF_F000u) == 0x6875_0000u &&
            (payload[0] & 0xFFFu) is 0x777 or 0x778 or 0x781 &&
            interpreter.PendingFlip.Handle == 0)
            return packet.Length - 1;

        var normalized = packet with { Header = packet.Header & ~2u };
        return PacketDispatchTable.Opcodes[PacketOpcode.Nop]!(interpreter, in normalized, payload);
    }

    private const uint CacheActions = 0x3Fu << 12;
    private const uint L1CacheActions = 0x11u << 12;
    private const uint L2CacheActions = 0x2Au << 12;

    private static uint EventWriteEndOfPipe(GpuCommandInterpreter interpreter, in PacketContext packet, ReadOnlySpan<uint> payload)
    {
        var normalized = packet with { Header = packet.Header & ~2u };
        var agcHandler = PacketDispatchTable.Opcodes[PacketOpcode.EventWriteEndOfPipe]!;
        if (payload.Length != 5)
            return agcHandler(interpreter, in normalized, payload);

        var control = payload[0];
        if ((control & L2CacheActions) == 0)
            control &= ~CacheActions;
        var cachePolicy = (control >> 25) & 3u;
        var dataSource = (payload[2] >> 29) & 7u;
        var eventType = control & 0x3Fu;
        var cacheAction = (control >> 12) & 0x3Fu;
        var interruptSelector = (payload[2] >> 24) & 7u;
        var eventWriteDestination = ((control >> 23) & 0x10u) | ((payload[2] >> 16) & 1u);
        // The volatile L1/L2 flush bits on GCN also require publication after prior GPU writes.
        var writeBackLowDword = eventType switch
        {
            0x04 => cacheAction == 0x38,
            0x28 => cacheAction is 0x03 or 0x38 && interruptSelector is 0 or 3,
            _ => false,
        };
        if (dataSource == 1 && eventWriteDestination == 0 &&
            ((control >> 8) & 7u) == 5 && writeBackLowDword)
        {
            interpreter.WriteEndOfPipe(
                is64Bit: false,
                cachePolicy: cachePolicy is 1 or 2 ? 0u : cachePolicy,
                eventWriteDestination: 0,
                eopEventType: 0x2F,
                cacheAction: 0x38,
                eventIndex: 6,
                eventWriteSource: 2,
                destination: payload[1] | ((ulong)(payload[2] & 0xFFFFu) << 32),
                value: payload[3],
                interruptSelector: interruptSelector,
                interruptContextId: 0);
            return 5;
        }

        var eopIndex = ((control >> 8) & 7u) == 5;
        var classicBottomOfPipe = eventType == 0x28 && eopIndex &&
            (dataSource is 2 or 4 || dataSource == 1 && cacheAction == 0);
        var flushAndInvalidateLabel = eventType == 0x14 && eopIndex && dataSource == 2;
        if (!classicBottomOfPipe && !flushAndInvalidateLabel && cachePolicy is not (1 or 2) && dataSource != 3 && control == payload[0])
            return agcHandler(interpreter, in normalized, payload);

        Span<uint> fields = stackalloc uint[5];
        payload.CopyTo(fields);
        fields[0] = control;
        if (dataSource == 3)
        {
            fields[2] = (fields[2] & ~(7u << 29)) | (4u << 29);
            if (eventType == 0x28 && eopIndex)
                fields[0] &= ~(7u << 8);
        }
        // PS4 EOP labels can request stream/bypass cache policy; Vulkan owns cache eviction.
        if (cachePolicy is 1 or 2)
            fields[0] &= ~(3u << 25);
        // GCN uses index 5 for both BOTTOM_OF_PIPE_TS and CACHE_FLUSH_AND_INV_TS.
        // The shared writer takes the 64-bit labels at index 0.
        if (classicBottomOfPipe || flushAndInvalidateLabel)
        {
            if (dataSource == 1)
                fields[0] = (fields[0] & ~0x3Fu) | 0x04u;
            else
                fields[0] &= ~(7u << 8);
        }
        return agcHandler(interpreter, in normalized, fields);
    }

    private const uint SetConfigRegisterOpcode = 0x68;
    private const uint ConfigRegisterWindow = 0x2000;
    private const uint ContextRegisterWindow = 0xA000;

    private static uint SetConfigRegisters(GpuCommandInterpreter interpreter, in PacketContext packet, ReadOnlySpan<uint> payload)
    {
        var register = ConfigRegisterWindow + (payload[0] & 0xFFFFu);
        var values = (uint)payload.Length - 1;
        if (values == 0 || register < ContextRegisterWindow ||
            register - ContextRegisterWindow + values > RegisterBankLayout.ContextRegisterCount)
            throw new InvalidOperationException($"Unsupported GNM config register write at 0x{packet.PacketAddress:X16}: register=0x{register:X} values={values}.");
        Span<uint> fields = payload.Length <= 16 ? stackalloc uint[16] : new uint[payload.Length];
        fields = fields[..payload.Length];
        payload.CopyTo(fields);
        fields[0] = (payload[0] & ~0xFFFFu) | (register - ContextRegisterWindow);
        var context = packet with { Header = PacketHeader.Make(packet.Length, PacketOpcode.SetContextRegister) | (packet.Header & 1u) };
        return SetContextRegisters(interpreter, in context, fields);
    }

    private static uint SetContextRegisters(GpuCommandInterpreter interpreter, in PacketContext packet, ReadOnlySpan<uint> payload)
    {
        var offset = RegisterBankLayout.Normalize(payload[0]);
        var normalized = packet with { Header = packet.Header & ~2u };
        var packets = GnmRegisterPackets.Of(interpreter);
        var run = packets.TryRunContext(interpreter, in normalized, payload);
        if (run != 0)
            return run - 1;
        if (offset < RegisterBankLayout.ContextRegisterCount && (uint)payload.Length - 1 <= RegisterBankLayout.ContextRegisterCount - offset)
            packets.Remember(interpreter, offset, payload[1..]);
        if (GnmDepthTargets.Places(offset, (uint)payload.Length - 1))
            packets.DepthPlanes.TranslatedGeneration = 0;
        var agcHandler = PacketDispatchTable.Opcodes[PacketOpcode.SetContextRegister]!;
        uint? knownDepthExtent = null;
        if (offset == ContextRegisterOffset.DbZInfo && payload.Length - 1 == DepthSetupValues)
        {
            var depthExtents = packets.Extents;
            depthExtents.DepthHintAddress = packet.PacketAddress + (packet.Length + DepthHintDistance) * sizeof(uint);
            depthExtents.DepthHintTarget = (ulong)payload[1 + (int)(ContextRegisterOffset.DbZReadBase - ContextRegisterOffset.DbZInfo)] << 8;
            if (depthExtents.DepthHints.TryGetValue(depthExtents.DepthHintTarget, out var knownDepth))
                knownDepthExtent = knownDepth;
        }
        var hasLegacyFields = false;
        for (var index = 1; index < payload.Length; index++)
        {
            if (IsTranslated(offset + (uint)index - 1))
            {
                hasLegacyFields = true;
                break;
            }
        }

        if (WritesAllSampleLocations(offset, payload.Length - 1))
        {
            Span<uint> location = stackalloc uint[2];
            var single = normalized with { Header = PacketHeader.Make(3, PacketOpcode.SetContextRegister) };
            for (var index = 0; index < SampleLocationRegisters; index++)
            {
                location[0] = payload[0] + (uint)index;
                location[1] = payload[1 + index];
                _ = agcHandler(interpreter, in single, location);
            }
            return packet.Length - 1;
        }

        if (!hasLegacyFields)
        {
            var consumed = agcHandler(interpreter, in normalized, payload);
            if (GnmDepthTargets.Touches(offset, (uint)payload.Length - 1))
                GnmDepthTargets.Observe(interpreter, in packet, offset, payload[1..]);
            return consumed;
        }

        Span<uint> fields = stackalloc uint[2];
        uint changedColors = 0;
        var startOffset = offset;
        normalized = normalized with { Header = PacketHeader.Make(3, PacketOpcode.SetContextRegister) };
        for (var index = 1; index < payload.Length; index++, offset++)
        {
            if (offset >= 0x318 && offset < 0x390)
            {
                KeepRawRegister(interpreter, offset, payload[index]);
                changedColors |= 1u << (int)((offset - 0x318) / 15);
            }
            if (IsLegacyColorField(offset))
            {
                // PS4 color pitch/slice/dimensions and mask slice fields differ from AGC.
                // The raw values kept above feed the GnmMode render-target translator.
                continue;
            }

            if (IsUnmodeledContextRegister(offset))
            {
                if (KeepRawRegister(interpreter, offset, payload[index]) &&
                    offset is >= ContextRegisterOffset.PaClUserClipPlane0X and <= ContextRegisterOffset.PaClUserClipPlane5W)
                    interpreter.TypedRegisters.MarkWritten(1u << (int)RegisterStamp.ShaderInterface);
                continue;
            }

            if (offset is 0x2A8 or 0x2A9)
            {
                // GCN VGT_INSTANCE_STEP_RATE_0/1 have no AGC register writer.
                KeepRawRegister(interpreter, offset, payload[index]);
                if (payload[index] != 1)
                    Console.Error.WriteLine($"[GNMMODE][WARN] GCN instance step rate register 0x{offset:X}={payload[index]}; host vertex divisors need translation.");
                continue;
            }

            if (offset == ContextRegisterOffset.CbTargetMask)
            {
                KeepRawRegister(interpreter, GcnRequestedColorMaskKey, payload[index]);
                fields[0] = offset;
                fields[1] = ActiveColorMask(interpreter, payload[index]);
                _ = agcHandler(interpreter, in normalized, fields);
                continue;
            }

            if (IsColorInfo(offset) || offset is ContextRegisterOffset.CbShaderMask or ContextRegisterOffset.CbColorControl)
            {
                if (offset == ContextRegisterOffset.CbShaderMask)
                    KeepRawRegister(interpreter, ColorShaderMaskWritten, 1);
                fields[0] = offset;
                fields[1] = payload[index];
                _ = agcHandler(interpreter, in normalized, fields);

                // Re-evaluate the guest mask when the bound targets, exports or color mode change.
                var context = interpreter.TypedRegisters.Context;
                var requested = context.UnmodeledTableRegisters.TryGetValue(GcnRequestedColorMaskKey, out var raw)
                    ? raw : context.RenderTargetMask;
                fields[0] = ContextRegisterOffset.CbTargetMask;
                fields[1] = ActiveColorMask(interpreter, requested);
                _ = agcHandler(interpreter, in normalized, fields);
                continue;
            }

            if (offset == 0x16)
            {
                // GCN DB_DEPTH_SIZE is in 8x8 tiles at 0x28058; RDNA2
                // DB_DEPTH_SIZE_XY uses pixel maxima at context offset 0x007.
                var tiles = payload[index];
                var xMax = (((tiles & 0x7FFu) + 1u) << 3) - 1u;
                var yMax = ((((tiles >> 11) & 0x7FFu) + 1u) << 3) - 1u;
                if (knownDepthExtent is { } known && (known & 0xFFFF) - 1 <= xMax && (known >> 16) - 1 <= yMax)
                {
                    xMax = (known & 0xFFFF) - 1;
                    yMax = (known >> 16) - 1;
                }
                fields[0] = ContextRegisterOffset.DbDepthSizeXy;
                fields[1] = xMax | (yMax << 16);
                _ = agcHandler(interpreter, in normalized, fields);
                continue;
            }

            if (offset == ShaderStages)
            {
                fields[0] = offset;
                fields[1] = TessellationEnabled && (payload[index] & 0xFF) == GcnTessellationStages ? MergedTessellationStages : payload[index];
                _ = agcHandler(interpreter, in normalized, fields);
                continue;
            }

            if (offset is 0x102 or 0x2A5)
            {
                fields[0] = offset == 0x102 ? UserConfigRegisterOffset.GeIndexOffset : UserConfigRegisterOffset.GeMultiPrimIbResetEn;
                fields[1] = payload[index];
                var userPacket = normalized with { Header = PacketHeader.Make(3, PacketOpcode.SetUserConfigRegister) };
                _ = PacketDispatchTable.Opcodes[PacketOpcode.SetUserConfigRegister]!(interpreter, in userPacket, fields);
                continue;
            }

            fields[0] = offset;
            fields[1] = payload[index];
            _ = agcHandler(interpreter, in normalized, fields);
        }
        var extents = packets.Extents;
        var values = (uint)payload.Length - 1;
        var hintedBaseSlot = -1;
        if (startOffset >= ColorBase && startOffset < 0x390 && (startOffset - ColorBase) % ColorStride is 0 or ColorCmask)
        {
            var slot = (int)((startOffset - ColorBase) / ColorStride);
            var isBase = (startOffset - ColorBase) % ColorStride == 0;
            if (isBase ? values is 14 or 13 or 11 : values == 4)
            {
                extents.ColorHintAddress = packet.PacketAddress + packet.Length * sizeof(uint);
                extents.ColorHintSlot = slot;
                if (isBase)
                    hintedBaseSlot = slot;
            }
            else if (isBase)
                extents.Hints[slot] = 0;
        }
        for (var slot = 0; slot < 8; slot++)
        {
            if ((changedColors & (1u << slot)) == 0) continue;
            var baseOffset = ColorBase + (uint)slot * ColorStride;
            if (startOffset <= baseOffset && baseOffset < startOffset + values)
                extents.GuestAddresses[slot] = interpreter.TypedRegisters.ColorTargetsForWrite[slot].BaseAddress;
            if (slot == hintedBaseSlot)
                extents.Hints[slot] = extents.ColorHints.GetValueOrDefault(extents.GuestAddresses[slot]);
            TranslateColorTarget(interpreter, extents, slot);
        }
        if (GnmDepthTargets.Touches(startOffset, values))
            GnmDepthTargets.Observe(interpreter, in packet, startOffset, payload[1..]);
        return (uint)payload.Length;
    }

    private static bool IsValidExtent(uint extent) =>
        (extent & 0xFFFF) is not (0 or > 16384) && (extent >> 16) is not (0 or > 16384);

    private static void ApplyDepthExtent(GpuCommandInterpreter interpreter, in PacketContext packet, uint extent)
    {
        var width = extent & 0xFFFF;
        var height = extent >> 16;
        if (!IsValidExtent(extent))
            return;
        Span<uint> fields = [ContextRegisterOffset.DbDepthSizeXy, (width - 1) | ((height - 1) << 16)];
        var normalized = packet with { Header = PacketHeader.Make(3, PacketOpcode.SetContextRegister) };
        _ = PacketDispatchTable.Opcodes[PacketOpcode.SetContextRegister]!(interpreter, in normalized, fields);
        GnmDepthTargets.Translate(interpreter, in packet);
    }

    private static void TranslateColorTarget(GpuCommandInterpreter interpreter, TargetExtents extents, int slot)
    {
        var raw = interpreter.TypedRegisters.Context.UnmodeledTableRegisters;
        var start = ColorBase + (uint)slot * ColorStride;
        if (!raw.TryGetValue(start + 1, out var pitchWord) || !raw.TryGetValue(start + 2, out var sliceWord))
            return;
        var pitch = ((pitchWord & 0x7FF) + 1) * 8;
        var height = ((sliceWord & 0x3FFFFF) + 1) * 64 / pitch;
        if (height is 0 or > 16384) throw new InvalidDataException($"Invalid GCN color extent: pitch={pitch}, slice=0x{sliceWord:X8}.");
        ref var target = ref interpreter.TypedRegisters.ColorTargetsForWrite[slot];
        var tileIndex = raw.GetValueOrDefault(start + 5) & 31;
        var linear = (target.Info & 0x80) != 0 || tileIndex is 8 or 31;
        var guestAddress = extents.GuestAddresses[slot] != 0 ? extents.GuestAddresses[slot] : target.BaseAddress;
        var hintWidth = extents.Hints[slot] & 0xFFFF;
        var hintHeight = extents.Hints[slot] >> 16;
        var width = hintWidth != 0 && hintWidth <= pitch ? hintWidth : pitch;
        if (!linear && hintWidth == width && hintHeight > height && IsValidExtent(extents.Hints[slot]) &&
            TileRows(hintWidth) * TileRows(hintHeight) <= ((sliceWord & 0x3FFFFF) + 1) * 64)
            height = TileRows(hintHeight);
        var hostHeight = hintHeight != 0 && hintHeight <= height ? hintHeight : height;
        target = target with { BaseAddress = guestAddress, View = target.View & LayerViewMask };
        if (!linear && GcnImageDescriptor.TryBindLayeredLevel(guestAddress, pitch, height, tileIndex, ref target))
        {
            interpreter.TypedRegisters.MarkWritten(1u << (int)RegisterStamp.ColorTargets);
            return;
        }
        var hostTile = linear ? GuestTileMode.Linear : GuestTileMode.RenderTarget;
        // GNM's CB_COLOR_SLICE includes padded rows (1088 for a 1080p
        // scanout). VideoOut uses the visible extent and, when necessary,
        // a 64 KiB-aligned shadow. Bind the same image for both paths.
        if (!linear && target.Layout != 0 &&
            GnmVideoOutExports.TryGetDisplayTarget(guestAddress, pitch, height,
                out var originalAddress, out var displayAddress, out var displayHeight))
        {
            guestAddress = originalAddress;
            target = target with { BaseAddress = displayAddress };
            hostHeight = displayHeight;
        }
        else if (!linear)
            hostTile = FittingHostTile(in target, tileIndex, width, hostHeight, pitch, height, sliceWord);
        var (levels, chainAddress) = hostTile == GuestTileMode.RenderTarget && target.BaseAddress == guestAddress && target.SamplesLog2 == 0 &&
            target.FragmentsLog2 == 0 && target.SliceStart == 0 && target.SliceMax == 0
            ? GcnImageDescriptor.AttachmentChain(guestAddress, in target, pitch, tileIndex, width, hostHeight) : (1, target.BaseAddress);
        // GCN has no ATTRIB2/3: derive its allocated extent from pitch/slice,
        // and use the shared image cache's layout for GPU-generated targets.
        target = target with
        {
            BaseAddress = chainAddress,
            Attrib2 = (hostHeight - 1) | ((width - 1) << 14) | ((levels - 1) << 28),
            Attrib3 = (1u << 24) | (((uint)hostTile & 0x1F) << 14),
            TileOverride = TileGeometry.IsExplicitTileMode(hostTile) ? hostTile : null,
            GuestLayoutKey = target.SamplesLog2 == 0 && target.FragmentsLog2 == 0 &&
                target.SliceStart == 0 && target.SliceMax == 0 && target.MipLevel == 0
                ? GcnImageDescriptor.ColorLayoutKey(pitch, tileIndex, linear) : 0,
            CmaskSliceBytes = !linear && raw.TryGetValue(start + ColorCmaskSlice, out var cmaskSlice) ? ((cmaskSlice & 0x3FFF) + 1) * CmaskSliceTileBytes : 0,
        };
        interpreter.TypedRegisters.MarkWritten(1u << (int)RegisterStamp.ColorTargets);
        if (!linear && hostTile == GuestTileMode.Linear)
            HostLayoutTargets.Mark(target.BaseAddress);
        GcnImageDescriptor.ObserveColorTarget(guestAddress, in target, pitch, height, tileIndex);
    }

    private const uint LayerViewMask = 0x03FF_FFFF;

    private static uint TileRows(uint texels) => (texels + 7) & ~7u;

    private static GuestTileMode FittingHostTile(in ColorTargetWords target, uint tileIndex, uint width, uint height, uint pitch, uint rows, uint sliceWord)
    {
        var encoding = GuestPixelFormats.ResolveRenderTargetEncoding(target.Layout, target.NumberType);
        var bytes = encoding.IsValid ? GuestPixelFormats.RenderTargetBytesPerElement(encoding.Format) : 0;
        if (bytes is not (1 or 2 or 4 or 8 or 16) || target.SamplesLog2 != 0 || target.FragmentsLog2 != 0)
            return GuestTileMode.RenderTarget;
        var allocated = Math.Max(((ulong)(sliceWord & 0x3FFFFF) + 1) * 64, (ulong)pitch * rows) * bytes;
        var format = ImageDescription.RenderTargetTransferFormat(bytes);
        var thinMicrotile = TileGeometry.ExplicitTileMode(TileBlockKind.GcnThin1D);
        if (tileIndex == 13 && !target.FastClear && !target.DccEnabled && !target.FmaskCompression &&
            !target.FmaskCompressionDisabled && !target.FmaskOneFragment && target.DccAddress == 0 && !target.DataWriteOnDccClearToRegister &&
            pitch == TileGeometry.TexturePitch(format, width, thinMicrotile) &&
            TileGeometry.TryGetTextureSize(format, width, height, 1, thinMicrotile, out var microtiled, null, null) &&
            microtiled.Size == allocated && target.BaseAddress % microtiled.Align == 0)
            return thinMicrotile;

        if (TileGeometry.TryGetRenderTargetSize(width, height, TileGeometry.RenderTargetPitch(width, bytes), bytes, out var tiled) &&
            tiled.Size <= allocated)
            return GuestTileMode.RenderTarget;
        var linearPitch = TileGeometry.TexturePitch(format, width, GuestTileMode.Linear);
        return linearPitch != 0 && (ulong)linearPitch * height * bytes <= allocated ? GuestTileMode.Linear : GuestTileMode.RenderTarget;
    }

    internal static bool KeepRawRegister(GpuCommandInterpreter interpreter, uint key, uint value)
    {
        var banks = interpreter.TypedRegisters;
        if (banks.Context.UnmodeledTableRegisters.TryGetValue(key, out var held) && held == value)
            return false;
        banks.UnmodeledTableRegistersForWrite[key] = value;
        return true;
    }

    private static bool IsLegacyColorField(uint offset) =>
        offset >= 0x318 && offset < 0x390 &&
        (offset - 0x318) % 15 is 1 or 2 or 6 or 8 or 10 or 13 or 14;

    private static bool IsColorInfo(uint offset) =>
        offset >= ContextRegisterOffset.CbColor0Info && offset < 0x390 &&
        (offset - ContextRegisterOffset.CbColor0Info) % 15 == 0;

    private static uint ActiveColorMask(GpuCommandInterpreter interpreter, uint requested)
    {
        var context = interpreter.TypedRegisters.Context;
        var targets = context.ColorTargets;
        // A normal draw can leave earlier MRTs bound with different sample counts.
        // Only exported channels are writable. Resolves and metadata operations use the raw mask.
        if (context.ColorControl.Mode == 1 && context.UnmodeledTableRegisters.ContainsKey(ColorShaderMaskWritten))
            requested &= context.ShaderInterface.ColorShaderMask;
        for (var slot = 0; slot < targets.Length; slot++)
            if (((targets[slot].Info >> 2) & 0x1Fu) == 0)
                requested &= ~(0xFu << (slot * 4));
        return requested;
    }

    private static uint SetShaderRegisters(GpuCommandInterpreter interpreter, in PacketContext packet, ReadOnlySpan<uint> payload)
    {
        var packets = GnmRegisterPackets.Of(interpreter);
        var normalized = packet with { Header = packet.Header & ~2u };
        var run = packets.TryRunShader(interpreter, in normalized, payload);
        if (run != 0)
            return run - 1;
        var offset = payload[0] & 0xFFFF;
        Span<uint> field = stackalloc uint[2];
        normalized = normalized with { Header = PacketHeader.Make(3, PacketOpcode.SetShaderRegister) };
        for (var index = 1; index < payload.Length; index++, offset++)
        {
            if (GnmRegisterPackets.TryGetProgramSlot(offset, out var slot))
                _ = packets.RememberProgram(interpreter, slot, payload[index]);

            if (offset is 0x216 or 0x217 or 0x219 or 0x21A)
            {
                // PS4 compute CU affinity masks are scheduled by the host GPU on Vulkan.
                interpreter.Registers.Shader[offset] = payload[index];
                continue;
            }

            if (IsMergedStageResourceLimit(offset))
            {
                interpreter.Registers.Shader[offset] = payload[index];
                continue;
            }

            if (TranslateTessellationRegister(interpreter, offset, payload[index], out var target, out var translated))
            {
                if (target == 0) continue;
                field[0] = target;
                field[1] = translated;
                _ = PacketDispatchTable.Opcodes[PacketOpcode.SetShaderRegister]!(interpreter, in normalized, field);
                continue;
            }

            if (IsGeometryStageShaderRegister(offset))
                continue;

            if (offset == 0x4A)
                GcnStageResources.ObserveResource1(interpreter.TypedRegisters.Shader.Vertex.ExportAddress, payload[index]);
            else if (offset == 0x4B)
                GcnStageResources.ObserveResource2(interpreter.TypedRegisters.Shader.Vertex.ExportAddress, payload[index]);

            // The common classic vertex path consumes ES code and the GS user-data/resource bank.
            field[0] = offset switch
            {
                0x48 => 0xC8, 0x49 => 0xC9, 0x4A => 0x8A, 0x4B => 0x8B,
                >= 0x4C and < 0x5C => 0x8C + offset - 0x4C,
                _ => offset,
            };
            field[1] = payload[index];
            _ = PacketDispatchTable.Opcodes[PacketOpcode.SetShaderRegister]!(interpreter, in normalized, field);
        }
        return (uint)payload.Length;
    }

    private static bool TranslateTessellationRegister(GpuCommandInterpreter interpreter, uint offset, uint value,
        out uint target, out uint translated)
    {
        target = 0;
        translated = value;
        switch (offset)
        {
            case >= HullUserData and < HullUserData + StageUserScalars:
                target = offset + StageUserScalars;
                return true;
            case >= LocalUserData and < LocalUserData + StageUserScalars:
                target = HullUserData + offset - LocalUserData;
                return true;
            case HullResource1:
                GcnStageResources.ObserveResource1(interpreter.TypedRegisters.Shader.Vertex.HullAddress, value);
                target = offset;
                return true;
            case LocalResource1:
                GcnStageResources.ObserveResource1(interpreter.TypedRegisters.Shader.Vertex.LocalAddress, value);
                return true;
            case not (HullResource2 or LocalResource2):
                return false;
        }
        var resources = GnmRegisterPackets.Of(interpreter).Stages;
        if (offset == HullResource2)
        {
            resources.Hull = value;
            GcnStageResources.ObserveResource2(interpreter.TypedRegisters.Shader.Vertex.HullAddress, value);
        }
        else
        {
            resources.Local = value;
            GcnStageResources.ObserveResource2(interpreter.TypedRegisters.Shader.Vertex.LocalAddress, value);
        }
        target = HullResource2;
        translated = JoinedHullUserScalars | (((resources.Local >> 7) & 0x1FF) << 18) | ((resources.Hull | resources.Local) & 1);
        return true;
    }

    private static bool IsGeometryStageShaderRegister(uint offset) =>
        offset is >= 0x88 and < 0x9C or >= 0xC8 and < 0xDC;

    private static bool IsMergedStageResourceLimit(uint offset) =>
        offset is 0x46 or 0x47 or 0xC7 or 0x147;

    private static bool IsUnmodeledContextRegister(uint offset) =>
        offset is >= ContextRegisterOffset.PaClUserClipPlane0X and <= ContextRegisterOffset.PaClUserClipPlane5W or
            0x290 or >= 0x295 and <= 0x29B or 0x2AA or 0x2AC or >= 0x2B4 and <= 0x2C3 or
            >= 0x2CA and <= 0x2CE or >= 0x2D7 and <= 0x2DA or 0x2E5 or 0x2E6;

    private static uint ReleaseMemory(GpuCommandInterpreter interpreter, in PacketContext packet, ReadOnlySpan<uint> payload)
    {
        var normalized = packet with { Header = packet.Header & ~2u };
        var agcHandler = PacketDispatchTable.Opcodes[PacketOpcode.ReleaseMemory]!;
        if (packet.Length != 7)
            return agcHandler(interpreter, in normalized, payload);
        Span<uint> fields = stackalloc uint[7];
        payload.CopyTo(fields);
        fields[0] = (fields[0] & ~CacheActions) | CacheInvalidations(fields[0]);
        if ((fields[0] & 0x3Fu) == 0x2F && ((fields[1] >> 29) & 7u) == 3)
            fields[0] = (fields[0] & ~0x73Fu) | 0x504u;
        if (((fields[1] >> 29) & 7u) == GpuCoreClockDataSelection)
        {
            var counter = ReadGpuCoreClockCounter();
            fields[1] = (fields[1] & ~(7u << 29)) | (2u << 29);
            fields[4] = (uint)counter;
            fields[5] = (uint)(counter >> 32);
        }
        // PS4 has no trailing interrupt-context dword; keep the original packet's consumed length.
        fields[6] = 0;
        normalized = normalized with { Header = PacketHeader.Make(8, PacketOpcode.ReleaseMemory) };
        _ = agcHandler(interpreter, in normalized, fields);
        return 6;
    }

    private const uint Gl0VectorInvalidate = 1u << 14;
    private const uint Gl2Invalidate = 1u << 20;

    private static uint CacheInvalidations(uint control) =>
        ((control & L1CacheActions) != 0 ? Gl0VectorInvalidate : 0) | ((control & L2CacheActions) != 0 ? Gl2Invalidate : 0);

    private const uint GpuCoreClockDataSelection = 4;
    private const ulong GpuCoreClockFrequency = 800_000_000;

    internal static ulong ReadGpuCoreClockCounter() =>
        EndOfPipe.ReadReferenceClock() * (GpuCoreClockFrequency / EndOfPipe.ReferenceClockFrequency);
}
