// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.Libs.Gpu.Buffers;

// Tracks allocation bounds without moving buffers or changing their owners.
internal struct BufferMergeRange(ulong begin, ulong end, ulong limitBegin, ulong limitEnd)
{
    public const ulong MaximumGrowth = 256UL << 20;

    // A buffer this large is never grown, and one that a request only partly overlaps is trimmed instead of merged.
    public const ulong LargeBufferSize = 1UL << 30;

    // Growth stops here: a range that reaches the limit by merging alone is not grown further.
    public ulong SizeLimit { get; init; } = ulong.MaxValue;

    // Growth and stream expansion never cross these addresses (a large neighbour, or the point a buffer is trimmed at).
    public ulong NeighborFloor { get; init; }
    public ulong NeighborCeiling { get; init; } = ulong.MaxValue;

    private int _streamScore;
    private bool _grewBuffer;

    public ulong Begin { get; private set; } = begin;
    public ulong End { get; private set; } = end;
    public bool HasStreamExpansion { get; private set; }

    // Without known mapping bounds, growth is limited only by the address-space floor and ceiling.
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
        var grewLeft = false;
        if (appendsToBuffer || prependsToBuffer)
        {
            _grewBuffer = true;
            // Whole caching pages: the registry refuses an unaligned range.
            // Doubling a buffer of several GiB reserves as much again in device memory (Horizon Zero Dawn asked for
            // 6.8 GB); a buffer grows by at most MaximumGrowth, and never past SizeLimit, so a region filled in chunks
            // is recreated a few times and then stays below the large-buffer size (a larger one is trimmed, not grown).
            var growth = Math.Min(bufferEnd - bufferBegin, MaximumGrowth) & ~pageMask;
            growth = Math.Min(growth, Room() & ~pageMask);
            if (appendsToBuffer)
            {
                var ceiling = Math.Min(Math.Min(limitEnd & ~pageMask, PageOwnerTable.AddressSpaceSize), NeighborCeiling & ~pageMask);
                if (End < ceiling)
                {
                    End += Math.Min(growth, ceiling - End);
                }
            }
            else
            {
                var floor = Math.Max(Math.Max((limitBegin + pageMask) & ~pageMask, minimumBegin), (NeighborFloor + pageMask) & ~pageMask);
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
        if (expandsRight && End < NeighborCeiling)
        {
            End += Math.Min(Math.Min(expansionSize, Room()), Math.Min(PageOwnerTable.AddressSpaceSize - End, NeighborCeiling - End));
        }

        if (!expandsLeft)
        {
            return grewLeft;
        }

        var expansionFloor = Math.Max(minimumBegin, (NeighborFloor + pageMask) & ~pageMask);
        if (Begin > expansionFloor)
        {
            Begin -= Math.Min(Math.Min(expansionSize, Room()), Begin - expansionFloor);
        }

        return true;
    }

    public void IncludeEarlierBuffer(ulong bufferBegin) => Begin = Math.Min(Begin, bufferBegin);

    private readonly ulong Room() => SizeLimit > End - Begin ? SizeLimit - (End - Begin) : 0;
}
