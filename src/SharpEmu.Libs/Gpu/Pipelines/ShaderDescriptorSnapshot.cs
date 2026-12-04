// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using System.Runtime.InteropServices;
using SharpEmu.HLE;
using SharpEmu.Libs.Gpu.Rendering;

namespace SharpEmu.Libs.Gpu.Pipelines;

// Everything the emulator reads from a shader's AGC descriptor, captured on the host while sceAgcCreateShader runs.
// The hardware never reads the descriptor afterwards, so the guest may reuse its memory (UFC 6 builds descriptors
// on its stack); nothing reads the guest descriptor once the snapshot exists. HeaderAddress is for logs and identity.
public sealed record ShaderDescriptorSnapshot(
    ulong HeaderAddress,
    uint CodeSizeBytes,
    uint ScratchDwords,
    uint InputSemanticsCount,
    uint[] InputSemantics,
    bool HasUserData,
    uint DirectResourceCount,
    ushort[]? DirectResourceOffsets,
    byte[] HeaderBytes,
    bool UserDataReadable = true)
{
    public const int HeaderStructBytes = 0x60;
    private const int UserDataOffset = 0x08;
    private const int InputSemanticsOffset = 0x30;
    private const int ShaderSizeOffset = 0x44;
    private const int InputSemanticsCountOffset = 0x50;
    private const int ScratchDwordsPerThreadOffset = 0x54;
    // The user-data struct: the direct-resource offsets pointer at +0x00 and the u16 count at +0x2C.
    private const int UserDataStructBytes = 0x30;
    private const int DirectResourceOffsetField = 0x00;
    private const int DirectResourceCountField = 0x2C;
    private const int MaxCapturedSemantics = 32;

    // Reads the (relocated) header and the tables behind it; false only when the header itself is unreadable. A table
    // that cannot be read is left out, and the draw that needs it reports it as it did when it read guest memory.
    public static bool TryCapture(ICpuMemory memory, ulong headerAddress, out ShaderDescriptorSnapshot snapshot)
    {
        snapshot = null!;
        var header = new byte[HeaderStructBytes];
        if (!memory.TryRead(headerAddress, header))
        {
            return false;
        }

        var codeSize = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(ShaderSizeOffset));
        var scratch = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(ScratchDwordsPerThreadOffset));
        var userData = BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(UserDataOffset));
        var semanticsAddress = BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(InputSemanticsOffset));
        var semanticsCount = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(InputSemanticsCountOffset));

        var semantics = Array.Empty<uint>();
        var captured = (int)Math.Min(semanticsCount, (uint)Math.Max(MaxCapturedSemantics, VertexInputInfo.MaxBuffers));
        if (semanticsAddress != 0 && captured != 0)
        {
            semantics = new uint[captured];
            if (!memory.TryRead(semanticsAddress, MemoryMarshal.AsBytes(semantics.AsSpan())))
            {
                semantics = [];
            }
        }

        ushort[]? directOffsets = null;
        uint directCount = 0;
        var userDataReadable = true;
        var block = new byte[UserDataStructBytes];
        if (userData != 0 && !memory.TryRead(userData, block))
        {
            userDataReadable = false;
        }
        else if (userData != 0)
        {

            var table = BinaryPrimitives.ReadUInt64LittleEndian(block.AsSpan(DirectResourceOffsetField));
            directCount = BinaryPrimitives.ReadUInt16LittleEndian(block.AsSpan(DirectResourceCountField));
            if (table != 0 && directCount <= VertexInputResolver.DirectResourceCount)
            {
                directOffsets = new ushort[directCount];
                if (directCount != 0 && !memory.TryRead(table, MemoryMarshal.AsBytes(directOffsets.AsSpan())))
                {
                    directOffsets = null;
                }
            }
        }

        snapshot = new ShaderDescriptorSnapshot(
            headerAddress, codeSize, scratch, semanticsCount, semantics, userData != 0, directCount, directOffsets, header, userDataReadable);
        return true;
    }
}
