// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.Libs.Gpu.Buffers;

// Tracks allocation bounds without moving buffers or changing their owners.
internal struct BufferMergeRange(ulong begin, ulong end)
{
    private const ulong LargeBufferSize = 8UL << 20;
    private const ulong MinimumGrowth = 2UL << 20;
    private const ulong MaximumGrowth = 64UL << 20;

    private int _streamScore;
    private bool _grewLargeBuffer;

    public ulong Begin { get; private set; } = begin;
    public ulong End { get; private set; } = end;
    public bool HasStreamExpansion { get; private set; }

    // A left expansion requires the caller to include earlier overlapping buffers.
    public bool IncludeBuffer(ulong bufferBegin, ulong bufferEnd, int streamScore)
    {
        var expandsLeft = bufferBegin < Begin;
        var expandsRight = bufferEnd > End;
        // A large buffer that a request runs past grows by a quarter of its size, so a region the
        // guest fills in small consecutive chunks is recreated a few times instead of once per chunk.
        // The guest can fill such a region downwards too: then the buffer grows below its start.
        var largeBuffer = !_grewLargeBuffer && bufferEnd - bufferBegin >= LargeBufferSize;
        var appendsToLargeBuffer = largeBuffer && bufferBegin <= Begin && bufferEnd > Begin && bufferEnd < End;
        var prependsToLargeBuffer = largeBuffer && bufferBegin > Begin && bufferBegin < End && bufferEnd >= End;
        Begin = Math.Min(Begin, bufferBegin);
        End = Math.Max(End, bufferEnd);
        const ulong minimumBegin = GuestBufferCache.CachingPageSize * 2;
        var grewLeft = false;
        if (appendsToLargeBuffer || prependsToLargeBuffer)
        {
            _grewLargeBuffer = true;
            // Whole caching pages: the registry refuses an unaligned range.
            var growth = Math.Clamp((bufferEnd - bufferBegin) / 4, MinimumGrowth, MaximumGrowth) &
                ~(GuestBufferCache.CachingPageSize - 1);
            if (appendsToLargeBuffer)
            {
                End += Math.Min(growth, PageOwnerTable.AddressSpaceSize - End);
            }
            else if (Begin > minimumBegin)
            {
                Begin -= Math.Min(growth, Begin - minimumBegin);
                grewLeft = true;
            }
        }

        if (HasStreamExpansion || (_streamScore += streamScore) <= 16)
        {
            return grewLeft;
        }

        HasStreamExpansion = true;
        const ulong expansionSize = GuestBufferCache.CachingPageSize * 128;
        if (expandsRight)
        {
            End += Math.Min(expansionSize, PageOwnerTable.AddressSpaceSize - End);
        }

        if (!expandsLeft)
        {
            return grewLeft;
        }

        if (Begin > minimumBegin)
        {
            Begin -= Math.Min(expansionSize, Begin - minimumBegin);
        }

        return true;
    }

    public void IncludeEarlierBuffer(ulong bufferBegin) => Begin = Math.Min(Begin, bufferBegin);
}
