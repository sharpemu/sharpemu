// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.Libs.Gpu.Buffers;

// Tracks allocation bounds without moving buffers or changing their owners.
internal struct BufferMergeRange(ulong begin, ulong end, ulong limitBegin, ulong limitEnd)
{
    // A buffer this large is never grown, and one that a request only partly overlaps is trimmed instead of merged.
    public const ulong LargeBufferSize = 1UL << 30;

    // The most one growth adds to a buffer that grows in place. The added range takes device memory although no request
    // named it, and it joins the buffers it reaches, so a buffer of hundreds of MiB must not double.
    public const ulong GrowthLimit = 32UL << 20;

    // Growth stops here: a range that reaches the limit by merging alone is not grown further.
    public ulong SizeLimit { get; init; } = ulong.MaxValue;

    // From this size a buffer grows in place, in a sparse arena, and a small step costs no copy. Below it, or without an
    // arena (the default), growth copies the whole buffer and keeps the old one until the GPU is done, so it must double.
    public ulong InPlaceSize { get; init; } = ulong.MaxValue;

    // Growth and stream expansion do not cross these addresses either (a large neighbour, or the point a buffer is trimmed at).
    public ulong NeighborFloor { get; init; }
    public ulong NeighborCeiling { get; init; } = ulong.MaxValue;

    private int _streamScore;
    private bool _grewBuffer;

    public ulong Begin { get; private set; } = begin;
    public ulong End { get; private set; } = end;
    public bool HasStreamExpansion { get; private set; }

    // Without known mapping bounds, growth and stream expansion are limited only by the address-space floor and ceiling.
    public BufferMergeRange(ulong begin, ulong end)
        : this(begin, end, 0, PageOwnerTable.AddressSpaceSize)
    {
    }

    // A left expansion requires the caller to include earlier overlapping buffers.
    public bool IncludeBuffer(ulong bufferBegin, ulong bufferEnd, int streamScore)
    {
        var expandsLeft = bufferBegin < Begin;
        var expandsRight = bufferEnd > End;
        // A buffer that a request runs past grows by its own size in that direction (it doubles), so a
        // region the guest fills in consecutive chunks, upwards or downwards, is recreated O(log n)
        // times instead of once per chunk, whatever the chunk size. Growth is limited to the guest
        // mapping that holds the request: it never reserves address space the guest has not mapped.
        // Only the first buffer of a range grows, so several included buffers do not compound.
        var canGrow = !_grewBuffer;
        var appendsToBuffer = canGrow && bufferBegin <= Begin && bufferEnd > Begin && bufferEnd < End;
        var prependsToBuffer = canGrow && bufferBegin > Begin && bufferBegin < End && bufferEnd >= End;
        Begin = Math.Min(Begin, bufferBegin);
        End = Math.Max(End, bufferEnd);
        const ulong pageMask = GuestBufferCache.CachingPageSize - 1;
        const ulong minimumBegin = GuestBufferCache.CachingPageSize * 2;
        // Growth and stream expansion stop at the guest mapping: a range that leaves it reserves memory the guest has not
        // mapped, and it no longer fits the sparse arena of that mapping.
        var ceiling = Math.Min(Math.Min(limitEnd & ~pageMask, PageOwnerTable.AddressSpaceSize), NeighborCeiling & ~pageMask);
        var floor = Math.Max(Math.Max((limitBegin + pageMask) & ~pageMask, minimumBegin), (NeighborFloor + pageMask) & ~pageMask);
        var grewLeft = false;
        if (appendsToBuffer || prependsToBuffer)
        {
            _grewBuffer = true;
            // Whole caching pages: the registry refuses an unaligned range.
            // Growth never passes SizeLimit: a buffer past the large-buffer size is trimmed, not grown.
            var untilInPlace = InPlaceSize > End - Begin ? InPlaceSize - (End - Begin) : 0;
            var growth = Math.Min(bufferEnd - bufferBegin, Math.Max(untilInPlace, GrowthLimit)) & ~pageMask;
            growth = Math.Min(growth, Room() & ~pageMask);
            if (appendsToBuffer)
            {
                if (End < ceiling)
                {
                    End += Math.Min(growth, ceiling - End);
                }
            }
            else
            {
                if (Begin > floor)
                {
                    Begin -= Math.Min(growth, Begin - floor);
                    grewLeft = true;
                }
            }
        }

        if (HasStreamExpansion || (_streamScore += streamScore) <= 16)
        {
            return grewLeft;
        }

        HasStreamExpansion = true;
        const ulong expansionSize = GuestBufferCache.CachingPageSize * 128;
        if (expandsRight && End < ceiling)
        {
            End += Math.Min(Math.Min(expansionSize, Room()), ceiling - End);
        }

        if (!expandsLeft)
        {
            return grewLeft;
        }

        if (Begin > floor)
        {
            Begin -= Math.Min(Math.Min(expansionSize, Room()), Begin - floor);
        }

        return true;
    }

    public void IncludeEarlierBuffer(ulong bufferBegin) => Begin = Math.Min(Begin, bufferBegin);

    private readonly ulong Room() => SizeLimit > End - Begin ? SizeLimit - (End - Begin) : 0;
}
