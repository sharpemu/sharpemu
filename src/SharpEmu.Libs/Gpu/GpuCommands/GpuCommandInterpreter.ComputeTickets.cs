// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using System.Runtime.InteropServices;
using SharpEmu.Libs.Gpu.GpuCommands.Registers;
using SharpEmu.Libs.Gpu.Pipelines;

namespace SharpEmu.Libs.Gpu.GpuCommands;

public sealed partial class GpuCommandInterpreter
{
    private const int TicketScanChunkDwords = 256;
    private const uint TicketTableEntries = 512;

    // The compute registers, through the last compute user scalar: the only ones a prediction reads.
    private const uint FirstComputeRegister = 0x200;
    private const uint ComputeRegisterEnd = 0x250;

    private RegisterBanks? _ticketShadow;
    private uint[]? _ticketWords;
    private ulong[]? _ticketFound;
    private byte[]? _ticketTable;

    internal void DetachTicketShadow(ComputeStageRegisters observed)
    {
        // The scan keeps its local bank until it finishes. Later scans must start with a new one.
        if (ReferenceEquals(_ticketShadow?.Shader.Compute, observed))
        {
            _ticketShadow = null;
        }
    }

    private bool TicketsCoverIndirect => ComputeTickets.CoversIndirect && _host.ResolvesIndirectDispatchOnGpu;

    // SHARPEMU_COMPUTE_TICKETS: requests a ticket for each dispatch that follows this one in its buffer, with the
    // compute registers predicted on a shadow copy. Shader register writes and tables, indirect argument bases, events, waits,
    // releases, memory writes and inert NOPs pass; any other packet ends the scan, so nothing between two scanned dispatches changes a register the
    // prediction does not follow. A wrong prediction only costs the ticket: the dispatch compares the real registers before it takes
    // one, and the bytes the ticket read before it uses one.
    private void ScanComputeTickets(ComputeTickets tickets, in PacketContext packet, ulong requestedThrough)
    {
        var found = _ticketFound ??= new ulong[ComputeTickets.MaxLead];
        var count = 0;
        bool stopped;
        try
        {
            stopped = ScanComputeTicketsCore(tickets, in packet, requestedThrough, found, ref count);
        }
        catch (TicketScanStop)
        {
            // A register write the shadow cannot apply ends the prediction; the dispatch that makes it reports it.
            stopped = true;
        }

        tickets.EndScan(this, packet.PacketAddress, found.AsSpan(0, count), stopped);
    }

    // True when the scan ended at a packet it cannot pass or at the end of the buffer; false when it stopped for its own
    // limits.
    private bool ScanComputeTicketsCore(ComputeTickets tickets, in PacketContext packet, ulong requestedThrough, ulong[] found, ref int count)
    {
        if (packet.Remaining <= packet.Length)
        {
            return true;
        }

        var start = packet.PacketAddress + (ulong)packet.Length * sizeof(uint);
        var remaining = packet.Remaining - packet.Length;
        var available = (int)Math.Min(remaining, (uint)ComputeTickets.MaxScanDwords);
        var words = _ticketWords ??= new uint[ComputeTickets.MaxScanDwords];
        var read = 0;
        var shadow = _ticketShadow ??= new RegisterBanks(static message => new TicketScanStop(message));
        TypedRegisters.Shader.Compute.CopyTo(shadow.Shader.Compute);
        var position = 0;
        // A few deferrable dispatches in a row start a deferred dispatch run, whose workers resolve the last of them and the
        // dispatches after it: tickets past it would go unused.
        var runStops = _runs is { StopsTicketScan: true };
        var chain = runStops ? _runs!.Chain : default;
        var argumentsHeld = _indirectArguments.HasReads;
        var coversIndirect = TicketsCoverIndirect;
        while (position < available)
        {
            if (!EnsureTicketWords(start, words, ref read, position + 1, available))
            {
                return true;
            }

            var header = words[position];
            if (header == PacketHeader.FillerHeader)
            {
                position++;
                continue;
            }

            var length = (int)PacketHeader.Length(header);
            if (header == 0 || length < 2)
            {
                return true;
            }

            if (length > available - position)
            {
                break;
            }

            if (!EnsureTicketWords(start, words, ref read, position + length, available) || PacketHeader.IsPredicated(header))
            {
                return true;
            }

            var opcode = PacketHeader.Opcode(header);
            var address = start + (ulong)position * sizeof(uint);
            var payload = words.AsSpan(position + 1, length - 1);
            if (runStops && EndsRunChain(header, payload, argumentsHeld))
            {
                chain = default;
                argumentsHeld &= opcode != PacketOpcode.EventWrite;
            }

            if (opcode == PacketOpcode.SetBase)
            {
                if (length != 4)
                {
                    return true;
                }
            }
            else if (opcode == PacketOpcode.SetShaderRegister)
            {
                var offset = payload[0];
                var values = (uint)length - 2;
                if (offset != RegisterBankLayout.ShaderRegisterNop)
                {
                    if (offset >= RegisterBankLayout.ShaderRegisterCount || values > RegisterBankLayout.ShaderRegisterCount - offset)
                    {
                        return true;
                    }

                    // Only the compute registers of the run reach the shadow: a graphics stage register cannot change a
                    // prediction, and a mode may write it in another layout (Gnm's PS4 stages) that its own packets translate.
                    var first = Math.Max(offset, FirstComputeRegister);
                    var end = Math.Min(offset + values, ComputeRegisterEnd);
                    if (first < end)
                    {
                        var context = new PacketContext(header & ~1u, address, (uint)position, (uint)(available - position), (uint)available);
                        var written = payload.Slice(1 + (int)(first - offset), (int)(end - first));
                        if (RegisterWriteTable.WriteShaderPacket(shadow, in context, first, written) != (uint)written.Length)
                        {
                            return true;
                        }
                    }
                }
            }
            else if (opcode == PacketOpcode.SetShaderRegisterIndirect)
            {
                if (length != 5 || !ScanShaderRegisterTable(shadow, address, (payload[0] & 0xFFFF_FFFCu) | ((ulong)payload[1] << 32), payload[3] & 0x3FFFu))
                {
                    return true;
                }
            }
            else if (opcode == PacketOpcode.Nop)
            {
                var custom = PacketHeader.CustomCode(header);
                if (custom == PacketCustomCode.ShaderRegisterTable)
                {
                    if (length < 4 || !ScanShaderRegisterTable(shadow, address, Address(payload[1], payload[2]), payload[0]))
                    {
                        return true;
                    }
                }
                else if (custom == PacketCustomCode.Zero && !payload.IsEmpty && (payload[0] & 0xFFFF_0000u) == MarkerMagic)
                {
                    // The marker ids with a side effect (MarkerPacket) are flips. The user-data markers only set an interpreter
                    // property no register write reads.
                    if (MarkerHasSideEffect(payload[0] & 0xFFFu))
                    {
                        return ComputeTickets.NoteScanStop(256 + (int)custom);
                    }
                }
                else if (!(custom is PacketCustomCode.Zero or PacketCustomCode.PushMarker or PacketCustomCode.PopMarker or PacketCustomCode.AcquireMemory or
                    PacketCustomCode.WriteData ||
                    (ComputeTickets.ScansPastWaits && custom is PacketCustomCode.WaitMemory32 or PacketCustomCode.WaitMemory64 or
                        PacketCustomCode.ReleaseMemory or PacketCustomCode.DmaData)))
                {
                    // An acquire is a GPU ordering point and a write-data writes memory only: neither changes a register, and a
                    // ticket checks its reads when it is taken.
                    return ComputeTickets.NoteScanStop(256 + (int)custom);
                }
            }
            else if (opcode is PacketOpcode.EventWrite or PacketOpcode.WriteData ||
                (ComputeTickets.ScansPastWaits && opcode is PacketOpcode.WaitRegisterMemory or PacketOpcode.WaitRegisterMemory64 or
                    PacketOpcode.ReleaseMemory or PacketOpcode.EventWriteEndOfPipe or PacketOpcode.EventWriteEndOfShader or
                    PacketOpcode.AcquireMemory or PacketOpcode.DmaData))
            {
                // Events order GPU work and change no register; a dispatch's ticket checks its reads when it is taken.
            }
            else if (opcode == PacketOpcode.DispatchDirect && length == 5)
            {
                var kept = tickets.FindProgram(shadow.Shader.Compute, payload[3]);
                if (runStops)
                {
                    chain = _runs!.Extend(chain, kept, shadow.Shader.Compute, payload[0], payload[1], payload[2], payload[3]);
                    if (chain.OpensRun)
                    {
                        return ComputeTickets.NoteScanStop(ComputeTickets.ScanStopAtRun);
                    }
                }

                if (address > requestedThrough)
                {
                    tickets.Request(this, address, shadow.Shader.Compute, payload[0], payload[1], payload[2], payload[3], kept);
                    found[count++] = address;
                    if (count == found.Length || tickets.LeadCount >= ComputeTickets.MaxLead)
                    {
                        return false;
                    }
                }
            }
            else if (coversIndirect && (header == PacketHeader.Make(4, PacketOpcode.DispatchIndirect) || header == PacketHeader.Make(3, PacketOpcode.DispatchIndirect)))
            {
                var initiator = payload[^1];
                var threadCounts = (initiator & DispatchInitiatorUseThreadDimensions) != 0;
                var kept = tickets.FindProgram(shadow.Shader.Compute, initiator, threadCounts);
                if (runStops && DeferredIndirectDispatch)
                {
                    chain = _runs!.ExtendIndirect(chain, threadCounts && !_host.ResolvesIndirectThreadDispatchOnGpu ? null : kept);
                    if (chain.OpensRun)
                    {
                        return ComputeTickets.NoteScanStop(ComputeTickets.ScanStopAtRun);
                    }
                }

                argumentsHeld = true;
                if (address > requestedThrough && DispatchCountsOnGpu(initiator))
                {
                    tickets.Request(this, address, shadow.Shader.Compute, 0, 0, 0, initiator, kept);
                    found[count++] = address;
                    if (count == found.Length || tickets.LeadCount >= ComputeTickets.MaxLead)
                    {
                        return false;
                    }
                }
            }
            else
            {
                return ComputeTickets.NoteScanStop((int)opcode);
            }

            position += length;
        }

        return (uint)position >= remaining && ComputeTickets.NoteScanStop(ComputeTickets.ScanStopAtEnd);
    }

    // Reads the command words up to needed, in chunks, so a scan that stops early reads little.
    private bool EnsureTicketWords(ulong start, uint[] words, ref int read, int needed, int available)
    {
        if (needed <= read)
        {
            return true;
        }

        var target = Math.Min(available, Math.Max(needed, read + TicketScanChunkDwords));
        if (!TryReadCommand(start + (ulong)read * sizeof(uint), MemoryMarshal.AsBytes(words.AsSpan(read, target - read)), lookAhead: true))
        {
            return false;
        }

        read = target;
        return true;
    }

    // A shader register table as the packet would apply it: the copy retained at submission when there is one, otherwise
    // the guest bytes. False for a table the GPU wrote, one too large, or one the scan cannot read: the scan ends there.
    private bool ScanShaderRegisterTable(RegisterBanks shadow, ulong packetAddress, ulong tableAddress, uint count)
    {
        if (count == 0)
        {
            return true;
        }

        const int entryBytes = 2 * sizeof(uint);
        if (tableAddress == 0 || count > TicketTableEntries || tableAddress > ulong.MaxValue - (ulong)count * entryBytes)
        {
            return false;
        }

        var bytes = (int)count * entryBytes;
        if (_host.HasGpuWrittenCommandData(tableAddress, (ulong)bytes))
        {
            return false;
        }

        var table = SubmittedTable(packetAddress);
        if (table.Length != bytes)
        {
            var buffer = _ticketTable ??= new byte[(int)TicketTableEntries * entryBytes];
            if (!TryReadCommand(tableAddress, buffer.AsSpan(0, bytes)))
            {
                return false;
            }

            table = buffer.AsSpan(0, bytes);
        }

        for (var index = 0; index < bytes; index += entryBytes)
        {
            var rawOffset = BinaryPrimitives.ReadUInt32LittleEndian(table[index..]);
            var value = BinaryPrimitives.ReadUInt32LittleEndian(table[(index + sizeof(uint))..]);
            var offset = RegisterBankLayout.Normalize(rawOffset);
            if (offset == RegisterBankLayout.ShaderRegisterNop || rawOffset == RegisterTableSentinel)
            {
                continue;
            }

            if (offset >= RegisterBankLayout.ShaderRegisterCount)
            {
                return false;
            }

            if (offset is >= FirstComputeRegister and < ComputeRegisterEnd)
            {
                RegisterWriteTable.WriteShaderEntry(shadow, offset, value, tableAddress);
            }
        }

        return true;
    }
}

// Ends a compute ticket scan at a register write the shadow cannot apply.
internal sealed class TicketScanStop(string message) : Exception(message);
