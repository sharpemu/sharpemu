// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.InteropServices;
using SharpEmu.Libs.Gpu.GpuCommands.Packets;

namespace SharpEmu.Libs.Gpu.GpuCommands;

public sealed partial class GpuCommandInterpreter
{
    private const uint MaxSettledBlockDwords = 256;

    // The conditional block the queue is paused at: the dwords of it that are done, and the readback of its predicate.
    private readonly record struct ConditionalBlock(ulong SubmitId, ulong PacketAddress, uint SettledDwords, Task Predicate);

    private ConditionalBlock? _conditionalBlock;

    // Reading a predicate the GPU wrote costs a wait for that work. A conditional block of markers and waits needs none once
    // its waits are met: skipped or executed, it leaves nothing behind. Returns the dwords at the front of the block that
    // are done that way, from the given ones on. The first packet with any other effect ends the count; waits: it is a wait whose
    // label does not meet it yet.
    private uint SettleConditionalBlock(ulong address, uint dwords, uint settled, out bool waits)
    {
        waits = false;
        if (dwords is 0 or > MaxSettledBlockDwords)
        {
            return settled;
        }

        Span<uint> copy = stackalloc uint[(int)dwords];
        scoped var words = SubmittedWordsAt(address, dwords);
        if (words.IsEmpty)
        {
            if (!_host.TryPeekGuest(address, MemoryMarshal.AsBytes(copy)))
            {
                return settled;
            }

            words = copy;
        }

        while (settled < dwords)
        {
            var header = words[(int)settled];
            var length = header == PacketHeader.FillerHeader ? 1 : PacketHeader.Length(header);
            if (length > dwords - settled)
            {
                break;
            }

            var body = words.Slice((int)settled + 1, (int)length - 1);
            if (length > 1 && !IsInertMarker(header, length, body))
            {
                if (PacketHeader.PacketType(header) != 3 || LabelWait.Parse(header, body) is not { } wait)
                {
                    break;
                }

                if (!PassesWait(in wait))
                {
                    waits = true;
                    break;
                }
            }

            settled += length;
        }

        return settled;
    }

    // The guest's own markers set state (MarkerPacket).
    private static bool IsInertMarker(uint header, uint length, ReadOnlySpan<uint> body) =>
        PacketHeader.PacketType(header) == 3 && !PacketHeader.IsPredicated(header) && PacketHeader.Opcode(header) == PacketOpcode.Nop &&
        IsInertNop(PacketHeader.CustomCode(header), length, body) &&
        (PacketHeader.CustomCode(header) != PacketCustomCode.Zero || (body[0] & 0xFFFF_0000u) != MarkerMagic);

    // Whether the label meets the wait now, seen without waiting for the GPU. A soft wait (EndOfPipeLandings) would only let other queues run first,
    // and the predicate it spares costs more. It then orders this queue as WaitOnMemory does, which
    // changes no result when the block turns out to be skipped. Whether the list follows whoever wrote the label (NoteMetWait) stays
    // open: the guest may have skipped the wait.
    private bool PassesWait(in LabelWait wait)
    {
        if (LabelWait.Peek(_host, QueueId, wait.Address, wait.Is64Bit) is not { } value || !wait.Accepts(value) ||
            !_host.TryReadDeferredLabel(QueueId, wait.Address, wait.Is64Bit ? 8UL : 4UL, out var deferred, out _))
        {
            return false;
        }

        IndirectArguments?.Clear();
        _host.ComputeTickets?.NoteStreamWait();
        OrderBehindLabel(in wait, deferred, value);
        return true;
    }
}
