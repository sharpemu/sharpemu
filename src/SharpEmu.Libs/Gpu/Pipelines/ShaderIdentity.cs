// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using System.IO.Hashing;
using SharpEmu.HLE;

namespace SharpEmu.Libs.Gpu.Pipelines;

// The binary information block a compiled shader can carry after its first two words.
public readonly record struct ShaderBinaryInfo(uint Hash0, uint Hash1)
{
    public const uint MarkerWord = 0xBEEB03FF;
    public const int ByteSize = 28;

    public ulong DeclaredHash => ((ulong)Hash1 << 32) | Hash0;
}

// A program is identified by its content hash, never by its address.
public static class ShaderIdentity
{
    // The declared hash from the marker block, or zero when the code carries none.
    public static bool TryReadDeclaredHash(ICpuMemory memory, ulong codeAddress, out ulong declaredHash)
    {
        declaredHash = 0;
        Span<byte> head = stackalloc byte[2 * sizeof(uint)];
        if (!memory.TryRead(codeAddress, head))
        {
            return false;
        }

        if (BinaryPrimitives.ReadUInt32LittleEndian(head) != ShaderBinaryInfo.MarkerWord)
        {
            return true;
        }

        var infoAddress = codeAddress + ((ulong)BinaryPrimitives.ReadUInt32LittleEndian(head[4..]) + 1) * 2 * sizeof(uint);
        Span<byte> info = stackalloc byte[ShaderBinaryInfo.ByteSize];
        if (!memory.TryRead(infoAddress, info))
        {
            return false;
        }

        declaredHash = new ShaderBinaryInfo(
            BinaryPrimitives.ReadUInt32LittleEndian(info[16..]),
            BinaryPrimitives.ReadUInt32LittleEndian(info[20..])).DeclaredHash;
        return true;
    }

    // The declared hash when it is not zero, else the content hash of every code range.
    public static ulong Compute(ICpuMemory memory, ulong codeAddress, ReadOnlySpan<(ulong Address, uint SizeBytes)> ranges, string label)
    {
        if (!TryReadDeclaredHash(memory, codeAddress, out var declaredHash))
        {
            throw Scheduling.SubmissionScheduler.Fatal($"The shader code is unreadable: label={label} shader=0x{codeAddress:X16}.");
        }

        if (declaredHash != 0)
        {
            return declaredHash;
        }

        return ComputeContent(memory, ranges, label);
    }

    // Runtime-linked fetch code is not covered by the entry shader's declared hash.
    public static ulong ComputeContent(ICpuMemory memory, ReadOnlySpan<(ulong Address, uint SizeBytes)> ranges, string label)
    {
        if (!TryComputeContent(memory, ranges, out var content, out var unreadable))
        {
            throw Scheduling.SubmissionScheduler.Fatal($"The shader code is unreadable: label={label} shader=0x{unreadable.Address:X16} size=0x{unreadable.SizeBytes:X8}.");
        }

        return content;
    }

    internal static bool TryComputeContent(ICpuMemory memory, ReadOnlySpan<(ulong Address, uint SizeBytes)> ranges, out ulong content,
        out (ulong Address, uint SizeBytes) unreadable)
    {
        content = 0;
        unreadable = default;

        // Shaders without a declared hash are rehashed on every draw, so the hasher and
        // the code buffer are reused per thread instead of allocated per call.
        var hash = _hasher ??= new XxHash3();
        hash.Reset();
        foreach (var (address, sizeBytes) in ranges)
        {
            var buffer = _codeBuffer;
            if (buffer is null || buffer.Length < sizeBytes)
            {
                buffer = _codeBuffer = new byte[Math.Max(sizeBytes, 4096u)];
            }

            var code = buffer.AsSpan(0, (int)sizeBytes);
            if (!memory.TryRead(address, code))
            {
                unreadable = (address, sizeBytes);
                return false;
            }

            hash.Append(code);
        }

        content = hash.GetCurrentHashAsUInt64();
        return true;
    }

    [ThreadStatic]
    private static XxHash3? _hasher;

    [ThreadStatic]
    private static byte[]? _codeBuffer;
}
