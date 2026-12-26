// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using System.Runtime.InteropServices;
using SharpEmu.Libs.Gpu.GpuCommands.Registers;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.VideoOut;

namespace SharpEmu.Libs.Gpu.GpuCommands;

public sealed partial class GpuCommandInterpreter
{
    private const uint RegisterTableSentinel = 0xFFFF_FFFFu;

    private readonly uint[] _contextValues = new uint[RegisterBankLayout.ContextRegisterCount];
    private readonly bool[] _contextKnown = new bool[RegisterBankLayout.ContextRegisterCount];
    private readonly ulong[] _contextStamps = new ulong[(int)RegisterStamp.ContextDynamic + 1];
    private uint[]? _pushedValues;
    private bool[]? _pushedKnown;

    // Save packet values and write stamps with the same bank as the typed state.
    private void ApplyContextOperation(ContextStateOperation operation)
    {
        TypedRegisters.ApplyContextState(operation, _contextStamps);
        if (operation is ContextStateOperation.Push or ContextStateOperation.PushClear)
        {
            _contextValues.CopyTo(_pushedValues ??= new uint[_contextValues.Length], 0);
            _contextKnown.CopyTo(_pushedKnown ??= new bool[_contextKnown.Length], 0);
        }

        if (operation == ContextStateOperation.Pop)
        {
            _pushedValues!.CopyTo(_contextValues, 0);
            _pushedKnown!.CopyTo(_contextKnown, 0);
        }
        else if (operation != ContextStateOperation.Push)
        {
            LoadContextDefaults();
        }
    }

    private void LoadContextDefaults()
    {
        ClearShadow.Values.CopyTo(_contextValues, 0);
        ClearShadow.Valid.CopyTo(_contextKnown, 0);
    }

    private static class ClearShadow
    {
        internal static readonly uint[] Values = new uint[RegisterBankLayout.ContextRegisterCount];
        internal static readonly bool[] Valid = new bool[RegisterBankLayout.ContextRegisterCount];

        static ClearShadow()
        {
            // Test the reset encoding once. Some zero writes also set presence bits or depend on other registers.
            var reset = new ContextRegisters();
            Values[ContextRegisterOffset.VgtMultiPrimIbResetIndex] = reset.PrimitiveResetIndex;
            Values[ContextRegisterOffset.DbDepthBoundsMax] = BitConverter.SingleToUInt32Bits(reset.DepthBoundsMax);
            Values[ContextRegisterOffset.PaSuLineCntl] = (uint)(reset.LineWidth * 8);
            Values[ContextRegisterOffset.DbCountControl] = reset.DepthCountControl;
            Valid[ContextRegisterOffset.DbCountControl] = true;
            var scratch = new RegisterBanks(message => new InvalidOperationException(message));
            for (uint i = 0; i < Valid.Length; i++)
            {
                if (Valid[i] || RegisterWriteTable.ContextIndirect[i] is not { } write ||
                    i is >= ContextRegisterOffset.PaClUserClipPlane0X and <= ContextRegisterOffset.PaClUserClipPlane5W)
                    continue;
                write(scratch, i, Values[i]);
                Valid[i] = RegisterContent.SameContext(scratch.Context, reset);
                if (!Valid[i]) scratch.Reset();
            }
        }
    }

    // A clip plane write checks PA_CL_CLIP_CNTL, so an unchanged plane value is still written.
    private static bool Repeatable(uint offset) =>
        offset is not (>= ContextRegisterOffset.PaClUserClipPlane0X and <= ContextRegisterOffset.PaClUserClipPlane5W);

    private static int _contextTableSkipWarnings;
    private static readonly bool TraceRegisterTables =
        Environment.GetEnvironmentVariable("SHARPEMU_LOG_AGC") == "1";

    private enum RegisterBank
    {
        Context,
        Shader,
        UserConfig,
    }

    private void ClearCompositeDepthExtent(uint offset)
    {
        if (offset is RegisterBankLayout.DepthZInfo or RegisterBankLayout.DepthSizeXy)
        {
            // A direct attachment or extent write supersedes a composite binding's extent.
            TypedRegisters.CompositeDepthSizeXy = null;
        }
    }

    private void WriteUserConfigRegister(uint offset, uint value)
    {
        if (offset == RegisterBankLayout.IndexTypeRegister)
        {
            SetIndexType(value);
        }
    }

    internal uint SetContextRegisterPacket(in PacketContext packet, ReadOnlySpan<uint> payload)
    {
        var offset = RegisterBankLayout.Normalize(payload[0]);
        if (offset == RegisterBankLayout.ContextNop)
        {
            return 2;
        }

        if (offset >= RegisterBankLayout.ContextRegisterCount)
        {
            throw _host.Fatal($"The context register is outside the bank: offset=0x{offset:X8} value=0x{payload[1]:X8} header=0x{packet.Header:X8} address=0x{packet.PacketAddress:X16}.");
        }

        var count = packet.Length - 2;
        for (var index = 0u; index < count; index++)
        {
            if (offset + index >= RegisterBankLayout.ContextRegisterCount)
            {
                throw _host.Fatal($"The context register range leaves the bank: offset=0x{offset:X8} count={count} address=0x{packet.PacketAddress:X16}.");
            }

            ClearCompositeDepthExtent(offset + index);
        }

        var consumed = RegisterWriteTable.WriteContextPacket(TypedRegisters, in packet, offset, payload.Slice(1, (int)count));
        // A direct writer can ignore a value that the table writer applies, so a direct write records no repeat.
        _contextKnown.AsSpan((int)offset, (int)Math.Min(consumed, count)).Clear();
        if (ScissorTrace.Instance is { Active: true } trace)
        {
            for (var index = 0u; index < consumed && index < count; index++)
                trace.RegisterWrite(TypedRegisters, SubmitId, QueueId, in packet,
                    offset + index, payload[1 + (int)index], entry: index, count: count);
        }
        if (offset == ContextRegisterOffset.PaScAaSampleLocations0 && count == SampleLocationRegisters.LocationCount)
        {
            RequireCentroidPriorityPacket(in packet);
        }

        if (offset == RegisterBankLayout.DepthZInfo && packet.Length == CompositeDepthBindingLeadLength)
        {
            DetectCompositeDepthExtent(packet);
        }

        return consumed + 1;
    }

    // The sixteen-location sample packet is valid only with the centroid priority packet behind it.
    private void RequireCentroidPriorityPacket(in PacketContext packet)
    {
        const uint centroidPacketDwords = 4;
        var next = packet.PacketAddress + (ulong)packet.Length * sizeof(uint);
        var expectedHeader = PacketHeader.Make(centroidPacketDwords, PacketOpcode.SetContextRegister);
        if (packet.Remaining < packet.Length + centroidPacketDwords ||
            ReadDword(next, RenderPhaseProfile.CommandReadKind.Payload) != expectedHeader ||
            RegisterBankLayout.Normalize(ReadDword(next + sizeof(uint), RenderPhaseProfile.CommandReadKind.Payload)) != ContextRegisterOffset.PaScCentroidPriority0)
        {
            throw _host.Fatal($"The sample location packet is not followed by the centroid priority packet: header=0x{packet.Header:X8} address=0x{packet.PacketAddress:X16} next=0x{next:X16}.");
        }
    }

    private const uint CompositeDepthBindingLeadLength = 10;
    private const uint CompositeDepthBindingDwords = 24;

    // A composite depth binding ends in a NOP that carries the x/y maxima, not padding.
    private void DetectCompositeDepthExtent(in PacketContext packet)
    {
        if (packet.Remaining < CompositeDepthBindingDwords)
        {
            return;
        }

        var address = packet.PacketAddress;
        var registerHeader = PacketHeader.Make(3, PacketOpcode.SetContextRegister);
        if (ReadDword(address + 40, RenderPhaseProfile.CommandReadKind.Payload) != registerHeader || ReadDword(address + 44, RenderPhaseProfile.CommandReadKind.Payload) != RegisterBankLayout.DepthInfo ||
            ReadDword(address + 52, RenderPhaseProfile.CommandReadKind.Payload) != registerHeader || ReadDword(address + 56, RenderPhaseProfile.CommandReadKind.Payload) != RegisterBankLayout.DepthView ||
            ReadDword(address + 64, RenderPhaseProfile.CommandReadKind.Payload) != registerHeader || ReadDword(address + 68, RenderPhaseProfile.CommandReadKind.Payload) != RegisterBankLayout.HtileDataBase ||
            ReadDword(address + 76, RenderPhaseProfile.CommandReadKind.Payload) != registerHeader || ReadDword(address + 80, RenderPhaseProfile.CommandReadKind.Payload) != RegisterBankLayout.HtileSurface ||
            ReadDword(address + 88, RenderPhaseProfile.CommandReadKind.Payload) != PacketHeader.Make(2, PacketOpcode.Nop))
        {
            return;
        }

        var sizeXy = ReadDword(address + 92, RenderPhaseProfile.CommandReadKind.Payload);
        if (sizeXy != 0)
        {
            TypedRegisters.CompositeDepthSizeXy = sizeXy;
        }
    }

    internal uint SetShaderRegisterIndexPacket(in PacketContext packet, ReadOnlySpan<uint> payload)
    {
        var index = payload[0] >> 28;
        if (index is not (0 or 3))
        {
            throw _host.Fatal($"The shader register index mode is not supported: index={index} raw=0x{payload[0]:X8} address=0x{packet.PacketAddress:X16}.");
        }

        return WriteShaderRegisters(in packet, payload[0] & 0x0FFF_FFFFu, payload);
    }

    internal uint SetShaderRegisterPacket(in PacketContext packet, ReadOnlySpan<uint> payload) =>
        WriteShaderRegisters(in packet, payload[0], payload);

    private uint WriteShaderRegisters(in PacketContext packet, uint offset, ReadOnlySpan<uint> payload)
    {
        if (offset == RegisterBankLayout.ShaderRegisterNop)
        {
            return 2;
        }

        if (offset >= RegisterBankLayout.ShaderRegisterCount)
        {
            throw _host.Fatal($"The shader register is outside the bank: offset=0x{offset:X8} header=0x{packet.Header:X8} address=0x{packet.PacketAddress:X16}.");
        }

        var count = packet.Length - 2;
        if (count > RegisterBankLayout.ShaderRegisterCount - offset)
        {
            throw _host.Fatal($"The shader register range leaves the bank: offset=0x{offset:X8} count={count} address=0x{packet.PacketAddress:X16}.");
        }

        var values = payload.Slice(1, (int)count);
        // Inside an open run these writes are in the compute range (IsRunPacket); the rollback puts them back.
        if (_runs is { IsOpen: true })
        {
            for (var index = 0u; index < count; index++)
            {
                NoteRunUndo(offset + index);
            }
        }

        Registers.Shader.SetRange(offset, values);
        if (ReferenceEquals(_packetHandlers, PacketDispatchTable.Opcodes) && !Rendering.RenderTrace.Enabled &&
            TypedRegisters.TryWritePrivateScalars(offset, values)) return count + 1;
        return RegisterWriteTable.WriteShaderPacket(TypedRegisters, in packet, offset, values) + 1;
    }

    internal uint SetUserConfigRegisterPacket(in PacketContext packet, ReadOnlySpan<uint> payload)
    {
        if (payload[0] == 0x342 && payload.Length is 2 or 3)
        {
            TypedRegisters.PrepareUserConfigWrite();
            TypedRegisters.UserConfig.ThreadTraceUserData2 = payload[1];
            if (payload.Length == 3) TypedRegisters.UserConfig.ThreadTraceUserData3 = payload[2];
            TypedRegisters.MarkWritten(RegisterStamps.UserConfigBits);
            return packet.Length - 1;
        }
        if (InternalDataPacket.Matches(packet.Header, payload))
        {
            return packet.Length - 1;
        }

        var rawOffset = payload[0];
        var offset = packet.Opcode == PacketOpcode.SetUserConfigRegisterIndex
            ? rawOffset & 0x0FFF_FFFFu
            : RegisterBankLayout.Normalize(rawOffset);
        if (offset == RegisterBankLayout.UserConfigNop)
        {
            return packet.Length - 1;
        }

        if (offset >= RegisterBankLayout.UserConfigRegisterCount)
        {
            throw _host.Fatal($"The user-config register is outside the bank: offset=0x{offset:X8} raw=0x{rawOffset:X8} header=0x{packet.Header:X8} address=0x{packet.PacketAddress:X16}.");
        }

        var count = packet.Length - 2;
        for (var index = 0u; index < count; index++)
        {
            if (offset + index >= RegisterBankLayout.UserConfigRegisterCount)
            {
                throw _host.Fatal($"The user-config register range leaves the bank: offset=0x{offset:X8} count={count} address=0x{packet.PacketAddress:X16}.");
            }

            WriteUserConfigRegister(offset + index, payload[1 + (int)index]);
        }

        return RegisterWriteTable.WriteUserConfigPacket(TypedRegisters, in packet, offset, payload.Slice(1, (int)count)) + 1;
    }

    // Native table form: 64-bit table address, then a count of (offset, value) pairs.
    internal uint SetContextRegisterTablePacket(in PacketContext packet, ReadOnlySpan<uint> payload) =>
        RegisterTablePacket(packet, payload, RegisterBank.Context);

    internal uint SetShaderRegisterTablePacket(in PacketContext packet, ReadOnlySpan<uint> payload) =>
        RegisterTablePacket(packet, payload, RegisterBank.Shader);

    internal uint SetUserConfigRegisterTablePacket(in PacketContext packet, ReadOnlySpan<uint> payload) =>
        RegisterTablePacket(packet, payload, RegisterBank.UserConfig);

    private uint RegisterTablePacket(in PacketContext packet, ReadOnlySpan<uint> payload, RegisterBank bank)
    {
        if (packet.Length != 5)
        {
            throw _host.Fatal($"The register table header is not supported: header=0x{packet.Header:X8} address=0x{packet.PacketAddress:X16}.");
        }

        var tableAddress = (payload[0] & 0xFFFF_FFFCu) | ((ulong)payload[1] << 32);
        var count = payload[3] & 0x3FFFu;
        ApplyRegisterTable(bank, tableAddress, count, packet, payload);
        return 4;
    }

    private ReadOnlySpan<byte> SubmittedTable(ulong packetAddress)
    {
        if (_execution?.TableBlock is { } block) return block.Find(packetAddress);
        return _submittedRegisterTables is { } tables && tables.TryGetValue(packetAddress, out var bytes) ? bytes : default;
    }

    // Read bounded blocks when the packet executes. Apply entries in table order.
    [System.Runtime.CompilerServices.SkipLocalsInit]
    private void ApplyRegisterTable(RegisterBank bank, ulong tableAddress, uint count, in PacketContext packet,
        ReadOnlySpan<uint> payload)
    {
        if (count == 0)
        {
            return;
        }

        if (tableAddress == 0)
        {
            throw _host.Fatal($"The register table address is zero: bank={bank} count={count} address=0x{packet.PacketAddress:X16}.");
        }

        const int entriesPerBlock = 128;
        const int entryBytes = 2 * sizeof(uint);
        if (tableAddress > ulong.MaxValue - (ulong)count * entryBytes)
        {
            throw _host.Fatal($"The register table range exceeds the address space: address=0x{tableAddress:X16} count={count}.");
        }

        if (bank == RegisterBank.Context && ScissorTrace.Instance is { Active: true } scissorTrace)
            scissorTrace.RegisterTable(TypedRegisters, SubmitId, QueueId, in packet, tableAddress, count);

        Span<byte> tableBlock = stackalloc byte[entriesPerBlock * entryBytes];
        Span<byte> beforeSynchronization = stackalloc byte[entriesPerBlock * entryBytes];
        // A shader table inside an open run is logged before its check, so a member finalized after the check that writes it
        // rolls the run back; a table the check finds GPU-written closes the run before the live read.
        if (_runs is { IsOpen: true } runs)
        {
            if (bank != RegisterBank.Shader || !runs.NoteTable(tableAddress, (ulong)count * entryBytes))
            {
                if (CloseRunInHandler())
                {
                    return;
                }
            }
        }

        var gpuWritten = !_submittedCommands.IsEmpty && _host.HasGpuWrittenCommandData(tableAddress, (ulong)count * entryBytes);
        if (gpuWritten && _runs is { IsOpen: true } && CloseRunInHandler())
        {
            return;
        }

        var skipRepeatedContext = bank == RegisterBank.Context && ScissorTrace.Instance is not { Active: true } &&
            !RenderTrace.Enabled && !TraceRegisterTables;
        var retained = gpuWritten ? default : SubmittedTable(packet.PacketAddress);
        if ((ulong)retained.Length != (ulong)count * entryBytes) retained = default;
        uint first = 0;
        var direct = (!retained.IsEmpty || bank == RegisterBank.Shader && count >= 4) && BitConverter.IsLittleEndian && RunsNativeCommands &&
            !RenderPhaseProfile.Enabled && !SharpEmu.HLE.Diagnostics.LiveComparison.IsActive(SharpEmu.HLE.Diagnostics.LiveComparison.NoDirectTables) &&
            !TraceRegisterTables && !RenderTrace.Enabled && _runs is not { IsOpen: true } &&
            (bank != RegisterBank.Context || skipRepeatedContext);
        if (direct && !retained.IsEmpty)
        {
            first = ApplySubmittedPairs(bank, MemoryMarshal.Cast<byte, ulong>(retained), tableAddress, packet, payload);
            if (first == count) return;
        }

        scoped ReadOnlySpan<byte> entries = default;
        for (var index = first; index < count; index++)
        {
            var blockEntry = (int)(index % entriesPerBlock);
            if (blockEntry == 0 || index == first)
            {
                var start = index - (uint)blockEntry;
                var blockBytes = (int)Math.Min(count - start, entriesPerBlock) * entryBytes;
                var blockAddress = tableAddress + (ulong)start * entryBytes;
                RenderPhaseProfile.RecordCommandRead(RenderPhaseProfile.CommandReadKind.RegisterTable, blockBytes);
                var capturedBeforeSynchronization = TraceRegisterTables &&
                    _host.Memory.TryRead(blockAddress, beforeSynchronization[..blockBytes]);
                entries = tableBlock[..blockBytes];
                if (!retained.IsEmpty)
                {
                    entries = retained.Slice((int)start * entryBytes, blockBytes);
                }
                else if (!(gpuWritten
                    ? _host.TryReadGuest(blockAddress, tableBlock[..blockBytes])
                    : TryReadCommand(blockAddress, tableBlock[..blockBytes])))
                {
                    throw _host.Fatal($"The register table cannot be read: address=0x{blockAddress:X16} size={blockBytes}.");
                }
                if (TraceRegisterTables)
                {
                    TraceRegisterTableRead(bank, packet, tableAddress, count, start,
                        capturedBeforeSynchronization ? beforeSynchronization[..blockBytes] : default,
                        entries);
                }
                if (direct && bank == RegisterBank.Shader && blockEntry == 0)
                {
                    blockEntry = WriteScalarPrefix(MemoryMarshal.Cast<byte, ulong>(entries));
                    index += (uint)blockEntry;
                    if (index == count) return;
                }
            }

            var entryOffset = blockEntry * entryBytes;
            var rawOffset = BinaryPrimitives.ReadUInt32LittleEndian(entries[entryOffset..]);
            var value = BinaryPrimitives.ReadUInt32LittleEndian(entries[(entryOffset + sizeof(uint))..]);
            var offset = RegisterBankLayout.Normalize(rawOffset);
            if (bank == RegisterBank.Context && offset == 0 && (value & 0xCu) != 0)
            {
                var blockStart = index - (uint)blockEntry;
                var capturedBytes = (int)Math.Min(count - blockStart, 16u) * entryBytes;
                Console.Error.WriteLine($"[GPU][ERROR] Register table before unsupported depth copy: " +
                    $"header=0x{packet.Header:X8} packet=0x{packet.PacketAddress:X16} table=0x{tableAddress:X16} " +
                    $"entry={index} count={count} raw=0x{rawOffset:X8} value=0x{value:X8} " +
                    $"payload={string.Join(',', payload.ToArray().Select(word => word.ToString("X8")))} " +
                    $"block_start={blockStart} bytes={Convert.ToHexString(entries[..capturedBytes])}");
            }
            switch (bank)
            {
                case RegisterBank.Context:
                    if (offset == RegisterBankLayout.ContextNop || rawOffset == RegisterTableSentinel)
                    {
                        continue;
                    }

                    if (offset >= RegisterBankLayout.ContextRegisterCount)
                    {
                        if (Interlocked.Increment(ref _contextTableSkipWarnings) <= 16)
                        {
                            Console.Error.WriteLine($"[LOADER][WARN] command_stream.context_table_skip offset=0x{offset:X8} value=0x{value:X8}");
                        }

                        continue;
                    }

                    // Depth writes also clear a composite extent even when the bits are unchanged.
                    if (skipRepeatedContext && _contextKnown[offset] && _contextValues[offset] == value &&
                        offset is not (RegisterBankLayout.DepthZInfo or RegisterBankLayout.DepthSizeXy))
                    {
                        SharpEmu.Libs.Diagnostics.RegisterCopyTally.NoteContextEntry(repeated: true);
                        continue;
                    }

                    _contextValues[offset] = value;
                    _contextKnown[offset] = Repeatable(offset);
                    ClearCompositeDepthExtent(offset);
                    RegisterWriteTable.WriteContextEntry(TypedRegisters, offset, value, tableAddress);
                    if (ScissorTrace.Instance is { Active: true } trace)
                        trace.RegisterWrite(TypedRegisters, SubmitId, QueueId, in packet, offset, value, tableAddress, index, count);
                    break;
                case RegisterBank.Shader:
                    if (offset == RegisterBankLayout.ShaderRegisterNop || rawOffset == RegisterTableSentinel)
                    {
                        continue;
                    }

                    if (offset >= RegisterBankLayout.ShaderRegisterCount)
                    {
                        throw _host.Fatal($"The shader table register is outside the bank: offset=0x{offset:X8} raw=0x{rawOffset:X8} value=0x{value:X8} table=0x{tableAddress:X16}.");
                    }

                    // A rollback restores only the compute registers, so an entry outside them closes the run first.
                    if (_runs is { IsOpen: true })
                    {
                        if (offset < RunComputeRangeStart && CloseRunInHandler())
                        {
                            return;
                        }

                        if (_runs.IsOpen)
                        {
                            NoteRunUndo(offset);
                        }
                    }

                    Registers.Shader[offset] = value;
                    RegisterWriteTable.WriteShaderEntry(TypedRegisters, offset, value, tableAddress);
                    break;
                case RegisterBank.UserConfig:
                    if (offset == RegisterBankLayout.UserConfigNop)
                    {
                        continue;
                    }

                    if (offset >= RegisterBankLayout.UserConfigRegisterCount)
                    {
                        throw _host.Fatal($"The user-config table register is outside the bank: offset=0x{offset:X8} raw=0x{rawOffset:X8} value=0x{value:X8} table=0x{tableAddress:X16}.");
                    }

                    // A depth extent in a user-config table belongs to the context bank.
                    if (offset == RegisterBankLayout.DepthSizeXy)
                    {
                        ClearCompositeDepthExtent(offset);
                        RegisterWriteTable.WriteContextEntry(TypedRegisters, offset, value, tableAddress);
                        continue;
                    }

                    WriteUserConfigRegister(offset, value);
                    RegisterWriteTable.WriteUserConfigEntry(TypedRegisters, offset, value, tableAddress,
                        packet, index, count, rawOffset, payload);
                    break;
            }
        }
    }

    private int WriteScalarPrefix(ReadOnlySpan<ulong> pairs)
    {
        // A marker belongs to one table entry, while a packet applies it to the whole range.
        if (pairs.Length < 4 || TypedRegisters.UserDataMarker != UserScalarKind.Unknown || !RegisterBanks.SkipsRepeatedValues) return 0;

        var offset = RegisterBankLayout.Normalize((uint)pairs[0]);
        Span<uint> values = stackalloc uint[UserScalarRegisters.Capacity];
        var length = 0;
        foreach (var pair in pairs)
        {
            if (length == values.Length || RegisterBankLayout.Normalize((uint)pair) != offset + (uint)length) break;
            values[length++] = (uint)(pair >> 32);
        }
        if (length < 4 || !TypedRegisters.TryWritePrivateScalars(offset, values[..length])) return 0;
        Registers.Shader.SetRange(offset, values[..length]);
        return length;
    }

    // The retained pairs are immutable. Stop before a special entry so the decoder
    // can handle it at its original position with the complete block and packet.
    private uint ApplySubmittedPairs(RegisterBank bank, ReadOnlySpan<ulong> entries, ulong tableAddress,
        in PacketContext packet, ReadOnlySpan<uint> payload)
    {
        var index = 0;
        if (bank == RegisterBank.Context)
        {
            for (; index < entries.Length; index++)
            {
                var pair = entries[index];
                var offset = RegisterBankLayout.Normalize((uint)pair);
                if (offset >= RegisterBankLayout.ContextRegisterCount || offset is 0 or RegisterBankLayout.ContextNop or
                    RegisterBankLayout.DepthSizeXy or RegisterBankLayout.DepthZInfo) break;

                var value = (uint)(pair >> 32);
                if (_contextKnown[offset] && _contextValues[offset] == value) continue;
                _contextValues[offset] = value;
                _contextKnown[offset] = Repeatable(offset);
                RegisterWriteTable.WriteContextEntry(TypedRegisters, offset, value, tableAddress);
            }
        }
        else if (bank == RegisterBank.Shader)
        {
            var shader = Registers.Shader;
            for (index = WriteScalarPrefix(entries); index < entries.Length; index++)
            {
                var pair = entries[index];
                var offset = RegisterBankLayout.Normalize((uint)pair);
                if (offset >= RegisterBankLayout.ShaderRegisterCount) break;
                if (offset == RegisterBankLayout.ShaderRegisterNop) continue;

                var value = (uint)(pair >> 32);
                shader[offset] = value;
                RegisterWriteTable.WriteShaderEntry(TypedRegisters, offset, value, tableAddress);
            }
        }
        else
        {
            for (; index < entries.Length; index++)
            {
                var pair = entries[index];
                var offset = RegisterBankLayout.Normalize((uint)pair);
                if (offset >= RegisterBankLayout.UserConfigRegisterCount || offset == RegisterBankLayout.DepthSizeXy) break;
                if (offset == RegisterBankLayout.UserConfigNop) continue;

                var value = (uint)(pair >> 32);
                WriteUserConfigRegister(offset, value);
                RegisterWriteTable.WriteUserConfigEntry(TypedRegisters, offset, value, tableAddress,
                    packet, (uint)index, (uint)entries.Length, (uint)pair, payload);
            }
        }
        return (uint)index;
    }

    private void TraceRegisterTableRead(RegisterBank bank, in PacketContext packet, ulong tableAddress,
        uint count, uint blockStart, ReadOnlySpan<byte> before, ReadOnlySpan<byte> after)
    {
        var suspicious = false;
        for (var entry = 0; entry < after.Length; entry += 8)
        {
            var rawOffset = BinaryPrimitives.ReadUInt32LittleEndian(after[entry..]);
            var offset = RegisterBankLayout.Normalize(rawOffset);
            var value = BinaryPrimitives.ReadUInt32LittleEndian(after[(entry + 4)..]);
            suspicious |= bank switch
            {
                RegisterBank.Context => rawOffset != RegisterTableSentinel &&
                    (offset >= RegisterBankLayout.ContextRegisterCount || (offset == 0 && (value & 0xCu) != 0)),
                RegisterBank.Shader => rawOffset != RegisterTableSentinel && offset >= RegisterBankLayout.ShaderRegisterCount,
                _ => offset == 0 || offset >= RegisterBankLayout.UserConfigRegisterCount,
            };
        }

        var changed = !before.IsEmpty && !before.SequenceEqual(after);
        if (!suspicious && !changed && !before.IsEmpty)
        {
            return;
        }

        var blockAddress = tableAddress + blockStart * 8UL;
        Console.Error.WriteLine($"[GPU][INFO] command_stream.register_table_read bank={bank} " +
            $"packet=0x{packet.PacketAddress:X16} header=0x{packet.Header:X8} table=0x{tableAddress:X16} " +
            $"count={count} block_start={blockStart} before_read={!before.IsEmpty} changed={changed} " +
            $"before={Convert.ToHexString(before)} after={Convert.ToHexString(after)} " +
            $"mapping={_host.Memory.DescribeReadRange(blockAddress, (ulong)after.Length)}");
    }

    // Wrapped table form: a count, then the 64-bit table address.
    internal uint RegisterTableNopPacket(in PacketContext packet, ReadOnlySpan<uint> payload)
    {
        if (packet.Length < 4)
        {
            throw _host.Fatal($"The wrapped register table is too short: header=0x{packet.Header:X8} address=0x{packet.PacketAddress:X16}.");
        }

        var bank = packet.CustomCode switch
        {
            PacketCustomCode.ContextRegisterTable => RegisterBank.Context,
            PacketCustomCode.ShaderRegisterTable => RegisterBank.Shader,
            _ => RegisterBank.UserConfig,
        };
        ApplyRegisterTable(bank, Address(payload[1], payload[2]), payload[0], packet, payload);
        return packet.Length - 1;
    }
}
