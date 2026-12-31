// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.Libs.Gpu.GpuCommands;

internal interface ITranslatedRegisterPackets
{
    uint TryRun(GpuCommandInterpreter interpreter, in PacketContext packet, ReadOnlySpan<uint> payload);

    bool DropsOverrun(uint header, uint remaining, ulong packetAddress);
}

public sealed partial class GpuCommandInterpreter
{
    internal ITranslatedRegisterPackets? TranslatedPackets { get; set; }

    private bool RunTranslatedPackets(PacketCursorStack execution, ref PacketCursor cursor, ReadOnlySpan<uint> words, ITranslatedRegisterPackets translated)
    {
        var start = cursor.Offset;
        while (!words.IsEmpty)
        {
            var header = words[0];
            uint consumed = 1;
            if (header != PacketHeader.FillerHeader && !PacketHeader.IsHeaderOnlyNop(header))
            {
                var length = PacketHeader.Length(header);
                if (length > words.Length || PacketHeader.IsPredicated(header)) break;
                var payload = words.Slice(1, (int)length - 1);
                if (_runs is { } runs && !IsRunPacket(header, payload))
                {
                    if (runs.Active || runs.IsOpen) break;
                    runs.BreakChain();
                }

                _packetAddress = cursor.Address + (ulong)cursor.Offset * sizeof(uint);
                var packet = new PacketContext(header, _packetAddress, cursor.Offset, cursor.Remaining, cursor.DwordCount);
                consumed = translated.TryRun(this, in packet, payload);
                if (consumed == 0) break;
                if (consumed > cursor.Remaining)
                    throw _host.Fatal($"The handler consumed more than the buffer holds: consumed={consumed} remaining={cursor.Remaining} header=0x{header:X8} address=0x{_packetAddress:X16}.");
                if (PacketHeader.Opcode(header) != PacketOpcode.Nop) _lastWriteLength = 0;
            }

            _packetSerial++;
            cursor.Offset += consumed;
            execution.MadeProgress = true;
            if (_pendingCommands.IsRaised || consumed >= words.Length) break;
            words = words[(int)consumed..];
        }

        return cursor.Offset != start;
    }
}
