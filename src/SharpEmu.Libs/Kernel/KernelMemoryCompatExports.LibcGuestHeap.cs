// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE;
using SharpEmu.HLE.GuestMemory;
using System.Numerics;
using System.Runtime.InteropServices;

namespace SharpEmu.Libs.Kernel;

/// <summary>
/// Returns the address of a fresh, zeroed, mapped range of at least <paramref name="length"/>
/// bytes aligned to <paramref name="alignment"/>, or 0 on failure.
/// </summary>
internal delegate ulong LibcHeapChunkProvider(object? state, ulong length, ulong alignment);

/// <summary>
/// Size-class and page-range allocator over chunks supplied by a provider. Not thread safe.
/// </summary>
internal sealed class LibcGuestHeap
{
    internal const ulong ChunkSize = 64UL * 1024 * 1024;
    internal const ulong PageSize = 0x1000;
    internal const ulong MaxSmallSize = 32 * 1024;
    internal const ulong MaxSmallAlignment = 16;
    internal const int ClassCount = 44;
    private const ulong DedicatedGranularity = 64 * 1024;

    private readonly LibcHeapChunkProvider _provider;
    private readonly Stack<ulong>[] _freeLists = new Stack<ulong>[ClassCount];
    private readonly SortedList<ulong, ulong> _freeRanges = new();
    private ulong _cursor;
    private ulong _chunkEnd;

    public LibcGuestHeap(LibcHeapChunkProvider provider)
    {
        _provider = provider;
    }

    public int FreeRangeCount => _freeRanges.Count;

    public ulong FreeRangeBytes
    {
        get
        {
            ulong total = 0;
            foreach (var length in _freeRanges.Values)
            {
                total += length;
            }

            return total;
        }
    }

    public static bool IsSmall(ulong size, ulong alignment) =>
        size <= MaxSmallSize && alignment <= MaxSmallAlignment;

    public static int ClassIndex(ulong size)
    {
        if (size <= 256)
        {
            return size == 0 ? 0 : (int)((size + 15) / 16) - 1;
        }

        var msb = 63 - BitOperations.LeadingZeroCount(size - 1);
        var p = 1UL << msb;
        var step = p / 4;
        var k = (size - p + step - 1) / step;
        return 16 + (msb - 8) * 4 + (int)k - 1;
    }

    public static ulong ClassSize(int index)
    {
        if (index < 16)
        {
            return (ulong)(index + 1) * 16;
        }

        var j = index - 16;
        var p = 1UL << (8 + j / 4);
        return p + (ulong)(j % 4 + 1) * (p / 4);
    }

    public bool TryAllocate(
        object? state,
        ulong size,
        ulong alignment,
        out ulong address,
        out ulong capacity,
        out bool large)
    {
        address = 0;
        capacity = 0;
        large = false;
        if (size == 0)
        {
            size = 1;
        }

        if (alignment == 0)
        {
            alignment = MaxSmallAlignment;
        }

        if (IsSmall(size, alignment))
        {
            return TryAllocateSmall(state, size, out address, out capacity);
        }

        large = true;
        return TryAllocateLarge(state, size, alignment, out address, out capacity);
    }

    public void Free(ulong address, ulong capacity, bool large)
    {
        if (large)
        {
            AddFreeRange(address, capacity);
            return;
        }

        var index = ClassIndex(capacity);
        (_freeLists[index] ??= new Stack<ulong>()).Push(address);
    }

    private bool TryAllocateSmall(object? state, ulong size, out ulong address, out ulong capacity)
    {
        var index = ClassIndex(size);
        capacity = ClassSize(index);
        var list = _freeLists[index];
        if (list is { Count: > 0 })
        {
            address = list.Pop();
            return true;
        }

        if (_chunkEnd - _cursor < capacity && !TryStartChunk(state))
        {
            address = 0;
            return false;
        }

        address = _cursor;
        _cursor += capacity;
        return true;
    }

    private bool TryAllocateLarge(object? state, ulong size, ulong alignment, out ulong address, out ulong capacity)
    {
        address = 0;
        capacity = 0;
        var length = AlignUp(size, PageSize);
        if (length < size)
        {
            return false;
        }

        if (TryTakeFreeRange(length, alignment, out address))
        {
            capacity = length;
            return true;
        }

        if (length <= ChunkSize)
        {
            if (!TryCarve(length, alignment, out address))
            {
                if (!TryStartChunk(state) || !TryCarve(length, alignment, out address))
                {
                    return TryAllocateDedicated(state, length, alignment, out address, out capacity);
                }
            }

            capacity = length;
            return true;
        }

        return TryAllocateDedicated(state, length, alignment, out address, out capacity);
    }

    private bool TryAllocateDedicated(object? state, ulong length, ulong alignment, out ulong address, out ulong capacity)
    {
        capacity = AlignUp(length, DedicatedGranularity);
        address = _provider(state, capacity, Math.Max(alignment, PageSize));
        if (address == 0)
        {
            capacity = 0;
            return false;
        }

        return true;
    }

    private bool TryStartChunk(object? state)
    {
        var chunk = _provider(state, ChunkSize, PageSize);
        if (chunk == 0)
        {
            return false;
        }

        // The unused tail of the old chunk stays usable for page-granular requests.
        var tailStart = AlignUp(_cursor, PageSize);
        if (_chunkEnd > tailStart)
        {
            AddFreeRange(tailStart, (_chunkEnd & ~(PageSize - 1)) - tailStart);
        }

        _cursor = chunk;
        _chunkEnd = chunk + ChunkSize;
        return true;
    }

    private bool TryCarve(ulong length, ulong alignment, out ulong address)
    {
        address = 0;
        var aligned = AlignUp(_cursor, Math.Max(alignment, PageSize));
        if (aligned < _cursor || aligned > _chunkEnd || _chunkEnd - aligned < length)
        {
            return false;
        }

        if (aligned > _cursor)
        {
            var gapStart = AlignUp(_cursor, PageSize);
            if (aligned > gapStart)
            {
                AddFreeRange(gapStart, aligned - gapStart);
            }
        }

        address = aligned;
        _cursor = aligned + length;
        return true;
    }

    private bool TryTakeFreeRange(ulong length, ulong alignment, out ulong address)
    {
        address = 0;
        var step = Math.Max(alignment, PageSize);
        var keys = _freeRanges.Keys;
        var values = _freeRanges.Values;
        for (var i = 0; i < _freeRanges.Count; i++)
        {
            var start = keys[i];
            var rangeLength = values[i];
            var aligned = AlignUp(start, step);
            var rangeEnd = start + rangeLength;
            if (aligned < start || aligned > rangeEnd || rangeEnd - aligned < length)
            {
                continue;
            }

            _freeRanges.RemoveAt(i);
            if (aligned > start)
            {
                _freeRanges[start] = aligned - start;
            }

            if (rangeEnd > aligned + length)
            {
                _freeRanges[aligned + length] = rangeEnd - (aligned + length);
            }

            address = aligned;
            return true;
        }

        return false;
    }

    private void AddFreeRange(ulong start, ulong length)
    {
        if (length == 0)
        {
            return;
        }

        var keys = _freeRanges.Keys;
        var lo = 0;
        var hi = _freeRanges.Count;
        while (lo < hi)
        {
            var mid = (lo + hi) >> 1;
            if (keys[mid] < start)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }

        // lo is the first range starting after the new one.
        if (lo < _freeRanges.Count && start + length == keys[lo])
        {
            length += _freeRanges.Values[lo];
            _freeRanges.RemoveAt(lo);
        }

        if (lo > 0)
        {
            var prevStart = keys[lo - 1];
            var prevLength = _freeRanges.Values[lo - 1];
            if (prevStart + prevLength == start)
            {
                _freeRanges[prevStart] = prevLength + length;
                return;
            }
        }

        _freeRanges[start] = length;
    }

    private static ulong AlignUp(ulong value, ulong alignment) =>
        (value + alignment - 1) & ~(alignment - 1);
}

public static partial class KernelMemoryCompatExports
{
    private static readonly bool _libcHostHeapForced =
        string.Equals(Environment.GetEnvironmentVariable("SHARPEMU_LIBC_HOST_HEAP"), "1", StringComparison.Ordinal);

    private static int _libcGuestHeapChunkLogged;

    private static readonly LibcHeapChunkProvider _libcChunkProvider = static (state, length, alignment) =>
    {
        if (state is not CpuContext ctx || !TryAllocateHleData(ctx, length, alignment, out var address))
        {
            return 0;
        }

        if (Interlocked.Exchange(ref _libcGuestHeapChunkLogged, 1) == 0)
        {
            Console.Error.WriteLine($"[LOADER][INFO] libc guest heap: first chunk at 0x{address:X16} size=0x{length:X}");
        }

        return address;
    };

    // Lock order: a heap's own lock is never held while taking _libcAllocGate, and
    // chunks are never mapped while holding _libcAllocGate. GPU-side readers take
    // _libcAllocGate, and mapping a chunk writes through the GPU memory hooks.
    private static LibcGuestHeapMemory? _libcGuestHeapMemory;
    private static int _libcGuestHeapWarned;

    // One heap per guest memory: a new memory (a new run, or a test) starts empty
    // instead of carving from chunks of a disposed address space.
    private sealed record LibcGuestHeapMemory(ICpuMemory Memory, LibcGuestHeap? Heap);

    private static LibcGuestHeap? ResolveLibcGuestHeap(CpuContext? ctx)
    {
        if (_libcHostHeapForced || ctx is null)
        {
            return null;
        }

        var memory = ctx.Memory;
        var cached = Volatile.Read(ref _libcGuestHeapMemory);
        if (cached is not null && ReferenceEquals(cached.Memory, memory))
        {
            return cached.Heap;
        }

        var heap = KernelVirtualRangeAllocator.TryResolveAddressSpace(memory, out _)
            ? new LibcGuestHeap(_libcChunkProvider)
            : null;
        // Two threads racing here each get a working heap; every allocation records
        // the heap that owns it, so frees still go to the right one.
        Volatile.Write(ref _libcGuestHeapMemory, new LibcGuestHeapMemory(memory, heap));
        return heap;
    }

    // Caller must not hold _libcAllocGate.
    private static unsafe bool TryAllocateGuestLibcHeap(
        LibcGuestHeap heap,
        CpuContext ctx,
        nuint actualSize,
        nuint alignment,
        bool zeroFill,
        out ulong address)
    {
        address = 0;
        bool allocated;
        ulong blockAddress, capacity;
        bool large;
        lock (heap)
        {
            allocated = heap.TryAllocate(ctx, actualSize, alignment, out blockAddress, out capacity, out large);
        }

        if (!allocated)
        {
            if (Interlocked.Exchange(ref _libcGuestHeapWarned, 1) == 0)
            {
                Console.Error.WriteLine("[LOADER][WARN] libc guest heap could not map memory; falling back to host allocations");
            }

            return false;
        }

        if (zeroFill)
        {
            NativeMemory.Clear((void*)blockAddress, actualSize);
        }

        lock (_libcAllocGate)
        {
            _libcAllocations[blockAddress] = new LibcHeapAllocation(
                (nint)blockAddress,
                actualSize,
                alignment,
                (nuint)capacity,
                large ? LibcHeapKind.GuestLarge : LibcHeapKind.GuestSmall,
                heap);
        }

        address = blockAddress;
        return true;
    }

    // Caller must not hold _libcAllocGate; the allocation is already out of _libcAllocations.
    private static void FreeGuestLibcHeap(ulong address, in LibcHeapAllocation allocation)
    {
        if (allocation.Heap is not { } heap)
        {
            return;
        }

        lock (heap)
        {
            heap.Free(address, allocation.Capacity, allocation.Kind == LibcHeapKind.GuestLarge);
        }
    }
}
