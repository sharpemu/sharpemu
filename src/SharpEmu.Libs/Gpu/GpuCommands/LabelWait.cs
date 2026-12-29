// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using SharpEmu.Libs.Gpu.GpuCommands.Packets;

namespace SharpEmu.Libs.Gpu.GpuCommands;

// A wait of a command list for a label in memory.
internal readonly record struct LabelWait(uint Function, ulong Address, ulong Reference, ulong Mask, bool Is64Bit)
{
    private const uint MaxDwords = 0x4000;

    internal bool Accepts(ulong value) => WaitOperation.TryCompare(value, Reference, Mask, Function, out var met) && met;

    // Whether the label meets a wait of the queue by now. Null when a look cannot tell.
    internal bool? IsMet(ICommandStreamHost host, int queueId) => Peek(host, queueId, Address, Is64Bit) is { } value ? Accepts(value) : null;

    // What a wait of the queue would find at the label now. Null when a look cannot tell.
    internal static ulong? Peek(ICommandStreamHost host, int queueId, ulong address, bool is64Bit)
    {
        Span<byte> bytes = stackalloc byte[sizeof(ulong)];
        bytes.Clear();
        return host.TryPeekWaitOperand(queueId, address, bytes[..(is64Bit ? sizeof(ulong) : sizeof(uint))])
            ? BinaryPrimitives.ReadUInt64LittleEndian(bytes)
            : null;
    }

    // The first wait of a compute list that has not started, when it waits for a label without a condition. Null without one, or when the
    // GPU may still write the commands up to it. It only helps to order the lists (CommandStreamQueue.RunAhead.cs): the interpreter still
    // runs the packet itself.
    internal static LabelWait? ReadFirst(ICommandStreamHost host, CommandSubmission submission)
    {
        var size = (int)Math.Min(submission.DwordCount, MaxDwords) * sizeof(uint);
        if (submission.Kind != CommandSubmissionKind.Compute || host.HasPendingMemoryPublication(submission.Address, (ulong)size)) return null;
        var buffer = ArrayPool<byte>.Shared.Rent(size);
        try
        {
            var bytes = buffer.AsSpan(0, size);
            return host.Memory.TryRead(submission.Address, bytes) && Find(MemoryMarshal.Cast<byte, uint>(bytes), out var end) is { } wait &&
                !host.HasGpuWrittenCommandData(submission.Address, (ulong)end * sizeof(uint)) ? wait : null;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static LabelWait? Find(ReadOnlySpan<uint> words, out int end)
    {
        for (end = 0; end < words.Length;)
        {
            var start = end;
            var header = words[start];
            var filler = header == PacketHeader.FillerHeader;
            var length = filler ? 1 : (int)PacketHeader.Length(header);
            if ((PacketHeader.PacketType(header) != 3 && !filler) || length > words.Length - start ||
                PacketHeader.Opcode(header) is PacketOpcode.IndirectBuffer or PacketOpcode.ConditionalExecute) return null;
            end += length;
            if (!GpuCommandInterpreter.WaitsForMemory(header)) continue;
            if (Parse(header, words[(start + 1)..end]) is not { } wait) return null;
            // A label the list names before the wait may be written by the list itself: then it waits for nobody else.
            ReadOnlySpan<uint> label = [(uint)wait.Address, (uint)(wait.Address >> 32)];
            return words[..start].IndexOf(label) < 0 ? wait : null;
        }

        return null;
    }

    // The packet forms of GpuCommandInterpreter.WaitRegisterMemoryPacket (bit 4 of the control: memory, not a register) and
    // WrappedWaitPacket.
    internal static LabelWait? Parse(uint header, ReadOnlySpan<uint> body) => (PacketHeader.Opcode(header), PacketHeader.CustomCode(header)) switch
    {
        _ when PacketHeader.IsPredicated(header) => null,
        (PacketOpcode.WaitRegisterMemory, 0) when body.Length == 6 && (body[0] & 0x10u) != 0 =>
            Unconditional(body[0], Wide(body, 1) & 0x3_FFFF_FFFF_FFFC, body[3], body[4], is64Bit: false),
        (PacketOpcode.WaitRegisterMemory64, 0) when body.Length == 8 && (body[0] & 0x10u) != 0 =>
            Unconditional(body[0], Wide(body, 1) & 0x3_FFFF_FFFF_FFF8, Wide(body, 3), Wide(body, 5), is64Bit: true),
        (PacketOpcode.Nop, PacketCustomCode.WaitMemory32) when body.Length == 5 => Unconditional(body[3], Wide(body, 0), body[4], body[2], is64Bit: false),
        (PacketOpcode.Nop, PacketCustomCode.WaitMemory32) when body.Length >= 6 => Unconditional(body[4], Wide(body, 0), body[3], body[2], is64Bit: false),
        (PacketOpcode.Nop, PacketCustomCode.WaitMemory64) when body.Length >= 8 => Unconditional(body[6], Wide(body, 0), Wide(body, 4), Wide(body, 2), is64Bit: true),
        _ => null,
    };

    private static ulong Wide(ReadOnlySpan<uint> body, int index) => body[index] | ((ulong)body[index + 1] << 32);

    private static LabelWait? Unconditional(uint control, ulong address, ulong reference, ulong mask, bool is64Bit) =>
        address != 0 && mask != 0 && WaitOperation.Decode(control, is64Bit) is 0 or 1
            ? new LabelWait(control & 7u, address, reference, mask, is64Bit)
            : null;
}
