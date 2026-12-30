// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.Diagnostics;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Direct;
using SharpEmu.Libs.Gpu.Scheduling;

namespace SharpEmu.Libs.Gpu.GpuCommands;

// A read a worker cannot serve ahead of the stream: the draw resolves in stream order instead.
public sealed class SerialResolveRequiredException(string reason) : Exception(reason);

// The guest bytes a worker read while it resolved a draw ahead of the stream, so the stream
// position can check them before it records the draw. Adjacent reads of one class merge into one range: a clean read (one
// the command thread refuses while a GPU write may own its page or an image's bytes) is checked again with that test.
public sealed class ResolveReadLog
{
    private ulong[] _addresses = new ulong[64];
    private int[] _offsets = new int[64];
    private int[] _lengths = new int[64];
    private bool[] _clean = new bool[64];
    private byte[] _bytes = new byte[2048];
    private int _byteCount;

    private readonly bool _compact;

    public ResolveReadLog() : this(GcFootprint.UseCompactBuffers) { }

    internal ResolveReadLog(bool compact)
    {
        _compact = compact;
    }

    internal long CapacityBytes => _bytes.LongLength + _addresses.LongLength * sizeof(ulong) +
        (_offsets.LongLength + _lengths.LongLength) * sizeof(int) + _clean.LongLength;

    public int Count { get; private set; }

    // A ticket may observe that a clean-only branch probe is unavailable. Its
    // result is the failed probe itself, never a substitute value for the word.
    internal bool TrackCleanMisses;
    internal List<ulong>? CleanMisses { get; private set; }

    internal bool RecordCleanMiss(ulong address)
    {
        if (!TrackCleanMisses || CleanMisses is { Count: >= 32 }) return false;
        (CleanMisses ??= []).Add(address);
        return true;
    }

    internal struct PageRead
    {
        public ulong Page;
        public int Stamp;
        public bool Clean;
    }

    private const int PageShift = 12;
    private const int PageCapacity = 8;
    private PageRead[]? _pages;
    private int _pageCount;

    internal bool TracksPages { get; private set; }

    internal int WaitEpoch { get; private set; }

    internal ReadOnlySpan<PageRead> Pages => _pages.AsSpan(0, _pageCount);

    internal void TrackPages(int waitEpoch)
    {
        _pages ??= new PageRead[PageCapacity];
        _pageCount = 0;
        WaitEpoch = waitEpoch;
        TracksPages = true;
    }

    internal void StopTrackingPages() => TracksPages = false;

    internal void BeginRead(ulong address, int size, bool clean = false)
    {
        if (!TracksPages) return;
        var last = address + (ulong)size - 1;
        if (size <= 0 || last < address)
        {
            TracksPages = false;
            return;
        }

        for (var page = address >> PageShift; page <= last >> PageShift; page++)
        {
            var index = FindPage(page);
            if (index < 0)
            {
                if (_pageCount == PageCapacity)
                {
                    TracksPages = false;
                    return;
                }

                index = _pageCount++;
                _pages![index] = new PageRead { Page = page, Stamp = GuestChangeStamps.OfPage(page) };
            }

            _pages![index].Clean |= clean;
        }
    }

    private int FindPage(ulong page)
    {
        var index = _pageCount - 1;
        while (index >= 0 && _pages![index].Page != page) index--;
        return index;
    }

    // The GPU-modified version of the buffer cache when the reads began.
    public long Version;
    public long Publications;
    public long HostWrites;

    // The bytes that stopped the resolve because an earlier GPU write still owned them.
    internal GuestSpan Blocked;

    public void Add(ulong address, ReadOnlySpan<byte> bytes) => Add(address, bytes, clean: false);

    public void Add(ulong address, ReadOnlySpan<byte> bytes, bool clean)
    {
        if (TracksPages && (bytes.IsEmpty || FindPage(address >> PageShift) < 0 || FindPage((address + (ulong)bytes.Length - 1) >> PageShift) < 0))
        {
            TracksPages = false;
        }

        if (_byteCount + bytes.Length > _bytes.Length)
        {
            Array.Resize(ref _bytes, Math.Max(_bytes.Length * 2, _byteCount + bytes.Length));
        }

        bytes.CopyTo(_bytes.AsSpan(_byteCount));
        if (Count != 0 && _clean[Count - 1] == clean && _addresses[Count - 1] + (ulong)_lengths[Count - 1] == address &&
            _offsets[Count - 1] + _lengths[Count - 1] == _byteCount)
        {
            _lengths[Count - 1] += bytes.Length;
            _byteCount += bytes.Length;
            return;
        }

        if (Count == _addresses.Length)
        {
            Array.Resize(ref _addresses, Count * 2);
            Array.Resize(ref _offsets, Count * 2);
            Array.Resize(ref _lengths, Count * 2);
            Array.Resize(ref _clean, Count * 2);
        }

        _addresses[Count] = address;
        _offsets[Count] = _byteCount;
        _lengths[Count] = bytes.Length;
        _clean[Count] = clean;
        _byteCount += bytes.Length;
        Count++;
    }

    public void Add(ulong address, uint word)
    {
        Span<byte> bytes = stackalloc byte[sizeof(uint)];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes, word);
        Add(address, bytes);
    }

    public bool IsClean(int index) => _clean[index];

    internal GuestSpan Range(int index) => new(_addresses[index], (ulong)_lengths[index]);

    // Publication and GPU history cover a page, and the write stamps cover at least that much.
    // Keep the proof only for consecutive reads wholly inside that page.
    internal int SkipUntouchedPages(int start, PendingGuestPublications publications, HostWriteStamps hostWrites,
        HostWriteStamps gpuChanges, GuestPageTracker tracker)
    {
        var untouched = ulong.MaxValue;
        for (var index = start; index < Count; index++)
        {
            var address = _addresses[index];
            var size = (ulong)_lengths[index];
            if (address == 0 || address >= TrackerLayout.SpaceBytes || size == 0 ||
                address % TrackerLayout.PageBytes + size > TrackerLayout.PageBytes) return index;
            var page = address / TrackerLayout.PageBytes;
            if (page == untouched) continue;
            if (publications.MayTouchPageSince(address, Publications) || hostWrites.WrittenSince(address, size, HostWrites) ||
                (gpuChanges.WrittenSince(address, size, Version) && tracker.MayHaveGpuWrittenPages(address, size))) return index;
            untouched = page;
        }
        return Count;
    }

    // The granules of guest memory the reads touch (HostWriteStamps).
    internal void CollectPieces(HashSet<ulong> pieces)
    {
        var known = ulong.MaxValue;
        for (var index = 0; index < Count; index++)
        {
            var last = (Range(index).End - 1) >> HostWriteStamps.GranuleShift;
            for (var piece = _addresses[index] >> HostWriteStamps.GranuleShift; piece <= last; piece++)
                if (piece != known) pieces.Add(known = piece);
        }
    }

    public ReadOnlySpan<byte> Bytes(int index, out ulong address)
    {
        address = _addresses[index];
        return _bytes.AsSpan(_offsets[index], _lengths[index]);
    }

    public void CopyFrom(ResolveReadLog source)
    {
        if (_addresses.Length < source.Count)
        {
            var capacity = CopyCapacity(source.Count, _addresses.Length, source._addresses.Length);
            _addresses = new ulong[capacity];
            _offsets = new int[capacity];
            _lengths = new int[capacity];
            _clean = new bool[capacity];
        }

        if (_bytes.Length < source._byteCount)
        {
            var capacity = CopyCapacity(source._byteCount, _bytes.Length, source._bytes.Length);
            _bytes = new byte[capacity];
        }

        source._addresses.AsSpan(0, source.Count).CopyTo(_addresses);
        source._offsets.AsSpan(0, source.Count).CopyTo(_offsets);
        source._lengths.AsSpan(0, source.Count).CopyTo(_lengths);
        source._clean.AsSpan(0, source.Count).CopyTo(_clean);
        source._bytes.AsSpan(0, source._byteCount).CopyTo(_bytes);
        Count = source.Count;
        _byteCount = source._byteCount;
        TracksPages = false;
        Version = source.Version;
        Publications = source.Publications;
        HostWrites = source.HostWrites;
    }

    // A worker template can have a large high-water mark while this draw uses only a few reads.
    private static int CopyCapacity(int used, int previous, int templateCapacity) =>
        (int)Math.Clamp(2L * previous, used, templateCapacity);

    // A retired work item can spend the rest of the session on its owner's spare queue.
    // Smaller logs retain their storage, and a live template or worker always keeps all of its reads.
    internal void ClearForPool()
    {
        Clear();
        if (!_compact) return;
        if (_bytes.Length > 64 * 1024) _bytes = new byte[2048];
        if (_addresses.Length > 4096)
        {
            _addresses = new ulong[64];
            _offsets = new int[64];
            _lengths = new int[64];
            _clean = new bool[64];
        }
    }

    public void Clear()
    {
        TrackCleanMisses = false;
        TracksPages = false;
        CleanMisses?.Clear();
        Count = 0;
        _byteCount = 0;
        if (_bytes.Length > 1 << 20)
        {
            _bytes = new byte[2048];
        }
    }
}
