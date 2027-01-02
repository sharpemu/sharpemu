// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.InteropServices;
using System.Collections.Concurrent;
using SharpEmu.HLE;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.ShaderCompiler;

namespace SharpEmu.GnmMode.Shaders;

internal static class GcnImageCopy
{
    private static readonly ConcurrentDictionary<string, byte> ReportedCopies = new();
    // Gnmx's one-dword-per-thread copy, with EXEC masked to the destination record count.
    private static readonly uint[] CopyCode =
    [
        0xBEEB03FF, 7, 0x8F00860C, 0x4A000000, 0xE0002000, 0x80010100,
        0x7D88000A, 0xBE80246A, 0xBF8C0F70, 0xE0102000, 0x80020100, 0xBF810000,
    ];
    private static readonly uint[] CopyCodeFromS0 =
    [
        0xBEEB03FF, 9, 0x936AC008, 0xD2BA0000, 0x0401006A, 0xE0002000, 0x80000100,
        0xD1A80000, 0x00020006, 0xBF8C0F70, 0xE0102000, 0x80010100, 0xBF810000,
    ];
    // Headerless variant: s8 * 64 + v0, load from s[0:3], compare with s6
    // using V_CMPX_GT_U32, then store the same dword through s[4:7].
    private static readonly uint[] CompactCopyFromS0 =
    [
        0x936AC008, 0x4A00006A, 0xE0002000, 0x80000100, 0x7DA80006,
        0xBF8C0F70, 0xE0102000, 0x80010100, 0xBF810000,
    ];

    private static readonly uint[] HeaderedCompactCopy = [0xBEEB03FF, 6, .. CompactCopyFromS0];

    public static bool HasCopySize(uint codeBytes) =>
        codeBytes == CopyCode.Length * sizeof(uint) || codeBytes == CopyCodeFromS0.Length * sizeof(uint) ||
        codeBytes == CompactCopyFromS0.Length * sizeof(uint) || codeBytes == HeaderedCompactCopy.Length * sizeof(uint);

    public static bool TryResolve(ICpuMemory memory, RegisteredShader shader, ReadOnlySpan<uint> userData,
        ComputeInputInfo input, Gen5ComputeSystemRegisters system, uint x, uint y, uint z,
        Func<ulong, ulong?>? allocate, out ImageRequest source, out ImageRequest destination)
    {
        source = destination = default;
        var sourceRegister = shader.CodeSizeBytes == CopyCode.Length * sizeof(uint) ? 4 : 0;
        var expectedCode = sourceRegister == 4 ? CopyCode :
            shader.CodeSizeBytes == HeaderedCompactCopy.Length * sizeof(uint) ? HeaderedCompactCopy :
            shader.CodeSizeBytes == CompactCopyFromS0.Length * sizeof(uint) ? CompactCopyFromS0 : CopyCodeFromS0;
        if (shader.CodeSizeBytes != expectedCode.Length * sizeof(uint) || userData.Length < sourceRegister + 8)
            return false;
        Span<uint> code = stackalloc uint[expectedCode.Length];
        if (!memory.TryRead(shader.CodeAddress, MemoryMarshal.AsBytes(code)) || !code.SequenceEqual(expectedCode))
            return false;
        if (GnmDiagnostics.Log && ReportedCopies.Count < 64)
        {
            var details = $"shader=0x{shader.CodeAddress:X} user={sourceRegister + 8} local={input.ThreadsX}x{input.ThreadsY}x{input.ThreadsZ} " +
                $"groups={x}x{y}x{z} threadDimensions={input.DispatchThreadDimensions} system={system} " +
                $"from={string.Join(',', userData.Slice(sourceRegister, 4).ToArray().Select(word => word.ToString("X8")))} " +
                $"to={string.Join(',', userData.Slice(sourceRegister + 4, 4).ToArray().Select(word => word.ToString("X8")))}";
            if (ReportedCopies.TryAdd(details, 0))
                Console.Error.WriteLine($"[GNMMODE][TRACE] Surface copy candidate {details}.");
        }
        if (system.WorkGroupXRegister != sourceRegister + 8 ||
            system.WorkGroupYRegister is not null || system.WorkGroupZRegister is not null ||
            system.ThreadGroupSizeRegister is not null || input.ThreadsX != 64 || input.ThreadsY != 1 || input.ThreadsZ != 1 ||
            y != 1 || z != 1)
            return false;
        var from = BufferDescriptorWords.From(GcnBufferDescriptor.NormalizeOrUnbind(userData.Slice(sourceRegister, 4)));
        var to = BufferDescriptorWords.From(GcnBufferDescriptor.NormalizeOrUnbind(userData.Slice(sourceRegister + 4, 4)));
        var threads = input.DispatchThreadDimensions ? x : (ulong)x * 64;
        if (!IsWordBuffer(from) || !IsWordBuffer(to) || from.RecordCount != to.RecordCount ||
            threads != from.RecordCount || from.Address == to.Address)
        {
            GcnImageDescriptor.ReportColorCopy(from.Address, to.Address, (ulong)from.RecordCount * 4,
                threads != from.RecordCount ? "dispatch-count-mismatch" : "incompatible-buffers");
            return false;
        }

        // The GCN allocation and the shared host tile layout need not have the same
        // footprint. A full surface copy must preserve texels, not copy a prefix of host tiles.
        var size = (ulong)from.RecordCount * 4;
        if (from.Address > ulong.MaxValue - size || to.Address > ulong.MaxValue - size ||
            from.Address < to.Address + size && to.Address < from.Address + size)
            return false;
        var color = GcnImageDescriptor.TryResolveColorCopy(from.Address, to.Address, size, out source, out destination);
        GcnImageDescriptor.ReportColorCopy(from.Address, to.Address, size, color ? "resolved" : "layout-miss");
        return color || GcnImageDescriptor.TryResolveDepthCopy(from.Address, to.Address, size, allocate, out source, out destination);
    }

    // Full dispatch coverage and equal record counts above prove every index in bounds.
    // GCN word 3 bits 28:29 are not the RDNA out-of-bounds selection.
    private static bool IsWordBuffer(BufferDescriptorWords buffer) =>
        buffer.Address != 0 && (buffer.Address & 255) == 0 && buffer.Stride == 4 &&
        !buffer.SwizzleEnabled && !buffer.AddThreadId && buffer.Type == 0 &&
        buffer.Format == BufferDescriptorWords.Format32UInt && buffer.DestinationSelectX == 4;
}
