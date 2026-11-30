// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.InteropServices;

namespace SharpEmu.Libs.Gpu.Buffers;

// Fallback entries of the device-address page table: a GPU-mapped page that no cache buffer covers points
// at the imported guest backing (see BackingFallback) instead of 0, so a shader reads the guest's bytes
// rather than zero. A cache buffer keeps priority over the fallback; when it goes, its pages fall back.
public sealed unsafe partial class GuestBufferCache
{
    // Pages per FillEntries call: 64 MiB of guest memory, 32 KiB of entries.
    private const int FallbackChunkPages = 4096;

    private ulong[]? _fallbackEntries;
    private Action<ulong, ulong>? _refreshFallbackRange;
    private long _fallbackPagesInstalled;
    private long _fallbackPagesCleared;

    // Set once, before the first submission, when the device can import the guest backing.
    public BackingFallback? Fallback { get; set; }

    public long FallbackPagesInstalled => Volatile.Read(ref _fallbackPagesInstalled);

    public long FallbackPagesCleared => Volatile.Read(ref _fallbackPagesCleared);

    // Render thread, before the bindings of a draw or dispatch are written: brings the fallback entries
    // up to date with the guest mappings and the pieces imported since the last call.
    public void RefreshFallbackEntries()
    {
        if (Fallback is { } fallback)
        {
            fallback.Pump(_refreshFallbackRange ??= RefreshFallbackRange);
        }
    }

    private void RefreshFallbackRange(ulong address, ulong length)
    {
        if (PageOwnerTable.TryGetPageRange(address, length, out var first, out var lastExclusive))
        {
            WriteFallbackEntries(first, lastExclusive - first);
        }
    }

    // Writes the fallback entry, or 0, of every page in [firstPage, firstPage + pageCount) that no cache
    // buffer covers, in runs of consecutive pages.
    private void WriteFallbackEntries(ulong firstPage, ulong pageCount)
    {
        var fallback = Fallback!;
        var entries = _fallbackEntries ??= new ulong[FallbackChunkPages];
        while (pageCount != 0)
        {
            var count = (int)Math.Min(pageCount, FallbackChunkPages);
            fallback.FillEntries(firstPage << CachingPageBits, entries, count);
            var runStart = -1;
            for (var index = 0; index <= count; index++)
            {
                if (index < count && !_bufferPages.Covers((firstPage + (ulong)index) << CachingPageBits))
                {
                    if (runStart < 0)
                    {
                        runStart = index;
                    }

                    continue;
                }

                if (runStart >= 0)
                {
                    WritePageTableEntries(firstPage + (ulong)runStart, entries.AsSpan(runStart, index - runStart));
                    runStart = -1;
                }
            }

            firstPage += (ulong)count;
            pageCount -= (ulong)count;
        }
    }

    private void WritePageTableEntries(ulong firstPage, ReadOnlySpan<ulong> entries)
    {
        var installed = 0;
        foreach (var entry in entries)
        {
            if (entry != 0)
            {
                installed++;
            }
        }

        Interlocked.Add(ref _fallbackPagesInstalled, installed);
        Interlocked.Add(ref _fallbackPagesCleared, entries.Length - installed);
        var bytes = MemoryMarshal.AsBytes(entries);
        // The bind completes here, on the host, before the write below is recorded or submitted.
        _sparseTable?.Cover(firstPage * sizeof(ulong), (ulong)bytes.Length);
        WriteDataBuffer(_bdaPageTable, firstPage * sizeof(ulong), bytes);
    }
}
