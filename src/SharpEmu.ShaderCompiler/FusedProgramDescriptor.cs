// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE;

namespace SharpEmu.ShaderCompiler;

// What the emulator needs from the two descriptors of a fused program, captured when the program is registered.
// The guest only keeps its descriptors alive during the registering call, so nothing reads them afterwards.
// Sizes are 0 and the scratch / register tables null when the descriptor was unreadable.
public sealed record FusedProgramDescriptor(
    uint EntrySizeBytes,
    uint ContinuationSizeBytes,
    uint? ContinuationScratchDwords,
    ulong OriginalEntryAddress,
    uint[]? EntryShRegisters)
{
    private const ulong OriginalCodeOffset = 0x10;
    private const ulong ShRegistersOffset = 0x20;
    private const ulong ShaderSizeOffset = 0x44;
    private const ulong ScratchDwordsPerThreadOffset = 0x54;
    private const ulong NumShRegistersOffset = 0x5C;

    public static FusedProgramDescriptor Capture(CpuContext ctx, ulong entryHeaderAddress, ulong continuationHeaderAddress)
    {
        var entrySize = ctx.TryReadUInt32(entryHeaderAddress + ShaderSizeOffset, out var entry) ? entry : 0;
        var continuationSize = ctx.TryReadUInt32(continuationHeaderAddress + ShaderSizeOffset, out var continuation) ? continuation : 0;
        uint? scratch = ctx.TryReadUInt16(continuationHeaderAddress + ScratchDwordsPerThreadOffset, out var scratchDwords)
            ? scratchDwords
            : null;
        ctx.TryReadUInt64(entryHeaderAddress + OriginalCodeOffset, out var original);

        // The entry's SH register pairs (offset, value), for the stages that read a register of the front half.
        uint[]? registers = null;
        if (ctx.TryReadUInt64(entryHeaderAddress + ShRegistersOffset, out var table) &&
            ctx.TryReadUInt32(entryHeaderAddress + NumShRegistersOffset, out var countWord))
        {
            var words = new uint[(countWord & 0xFF) * 2];
            var bytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes(words.AsSpan());
            if (words.Length == 0 || ctx.Memory.TryRead(table, bytes))
            {
                registers = words;
            }
        }

        return new FusedProgramDescriptor(entrySize, continuationSize, scratch, original, registers);
    }
}
