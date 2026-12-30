// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using System.Runtime.InteropServices;
using SharpEmu.HLE;

namespace SharpEmu.GnmMode.Shaders;

public readonly record struct GcnShaderBinary(ulong InfoAddress, uint CodeSize, byte ShaderType)
{
    public static GcnShaderBinary Read(ICpuMemory memory, ulong codeAddress)
    {
        const uint maximumCodeSize = 1024 * 1024;
        Span<byte> head = stackalloc byte[8];
        if (codeAddress == 0 || codeAddress > ulong.MaxValue - 8 || !memory.TryRead(codeAddress, head))
            throw new InvalidDataException("The GCN shader code is unreadable.");

        var hasLocator = BinaryPrimitives.ReadUInt32LittleEndian(head) == 0xBEEB03FF;
        var offset = hasLocator
            ? ((ulong)BinaryPrimitives.ReadUInt32LittleEndian(head[4..]) + 1) * 8
            : FindMetadata(memory, codeAddress);
        if (offset > maximumCodeSize || offset < 8 || codeAddress > ulong.MaxValue - offset - 28)
            throw new InvalidDataException("The GCN metadata offset is outside the shader object.");
        var infoAddress = codeAddress + offset;
        Span<byte> info = stackalloc byte[28];
        if (!memory.TryRead(infoAddress, info) || !info[..7].SequenceEqual("OrbShdr"u8))
            throw new InvalidDataException("The GCN OrbShdr metadata is unreadable or has an invalid signature.");
        // These revisions share the code length and shader type fields read below.
        if (info[7] is not (1 or 2 or 6 or 7))
            throw new InvalidDataException($"Unsupported GCN binary version {info[7]}.");

        var flags = BinaryPrimitives.ReadUInt32LittleEndian(info[8..]);
        var size = flags >> 8;
        if (size < 12 || size % 4 != 0 || size > offset)
            throw new InvalidDataException($"Invalid GCN code size 0x{size:X} (metadata offset 0x{offset:X}).");
        // Without a locator, a later binary's trailer must not supply this shader's size.
        if (!hasLocator && (!memory.TryRead(codeAddress + size - 4, head[..4]) ||
            BinaryPrimitives.ReadUInt32LittleEndian(head) != 0xBF810000))
            throw new InvalidDataException($"The locatorless GCN code does not end in S_ENDPGM at size 0x{size:X}.");
        return new GcnShaderBinary(infoAddress, size, (byte)((flags >> 2) & 15));
    }

    private static ulong FindMetadata(ICpuMemory memory, ulong codeAddress)
    {
        // GCN binaries can omit the initial S_MOV_B32. Usage tables of variable length
        // separate the code and the dword-aligned trailer. Never scan past a read gap.
        const int limit = 64 * 1024;
        Span<byte> block = stackalloc byte[1024];
        Span<byte> signature = stackalloc byte[8];
        var prefix = BinaryPrimitives.ReadUInt32LittleEndian("OrbS"u8);
        var offset = 0;
        while (offset < limit && codeAddress <= ulong.MaxValue - (ulong)offset)
        {
            var address = codeAddress + (ulong)offset;
            var length = Math.Min(block.Length, limit - offset);
            while (length >= 4 && (address > ulong.MaxValue - (ulong)length || !memory.TryRead(address, block[..length])))
                length /= 2;
            if (length < 4)
                break;

            var words = MemoryMarshal.Cast<byte, uint>(block[..length]);
            var index = words.IndexOf(prefix);
            while (index >= 0)
            {
                var candidate = (ulong)(offset + index * 4);
                if (codeAddress <= ulong.MaxValue - candidate - 28 &&
                    memory.TryRead(codeAddress + candidate, signature) && signature[..7].SequenceEqual("OrbShdr"u8))
                    return candidate;
                var next = words[(index + 1)..].IndexOf(prefix);
                if (next < 0) break;
                index += next + 1;
            }
            offset += length;
        }
        throw new InvalidDataException($"No GCN OrbShdr metadata found in 0x{offset:X} readable bytes at 0x{codeAddress:X}.");
    }
}
