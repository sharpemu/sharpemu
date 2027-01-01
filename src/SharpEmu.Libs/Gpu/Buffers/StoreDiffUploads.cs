// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using SharpEmu.HLE;
using SharpEmu.HLE.GpuMemory;
using Silk.NET.Vulkan;

namespace SharpEmu.Libs.Gpu.Buffers;

// A shader that stores through a run-time device address changes the cache buffer alone, and the host learns of it
// only when the fault scan reports the page. If the guest CPU writes the same 4 KiB page in between, a full-page
// upload puts the stale guest bytes over the shader's. For a reported page the upload therefore sends only the bytes
// the CPU changed since the last upload (a shadow of what guest memory held then), and the shader's bytes stay.
internal sealed class StoreDiffUploads(ICpuMemory guest)
{
    internal const int PageBytes = 4096;
    internal const int MaxShadows = 32768;

    private const ulong PageMask = PageBytes - 1;
    private const byte Set = byte.MaxValue;

    // What guest memory and the buffer last held alike on a page: its last upload, download or write of the queue.
    internal sealed class Shadow
    {
        public byte[] Bytes = new byte[PageBytes];
        // Set where the buffer got the byte from the CPU or the queue since the page was read back for a merge.
        public byte[]? Sent;
        // Set where a write of the emulator replaced the byte since the last upload.
        public byte[]? Replaced;
        // The CPU has stored to the page since the tracker took it for an upload, and the page stays open for it.
        public bool IsStored;
    }

    // Where a shader has stored through an address it soon stores to pages that no report has named, so what the CPU changes there is known from its
    // first store on. The blocks are never taken back.
    private const ulong ExpectedBlockBytes = 2 * 1024 * 1024;
    private readonly long[] _expected = new long[TrackerLayout.SpaceBytes / ExpectedBlockBytes / 64];
    // Pages of these blocks whose buffer holds other bytes than guest memory, so the next upload has to be whole.
    private readonly HashSet<ulong> _differs = [];
    // Pages taken for an upload without a shadow: one they get before it has run lacks what the CPU stored in front of it.
    private readonly HashSet<ulong> _takenBare = [];
    private readonly Stack<Shadow> _spare = new();
    private const int MaxSpare = 4096;
    private readonly Stack<byte[]> _sparePages = new();
    private long _exhausted;

    internal bool ExpectsStores(ulong address) => address < TrackerLayout.SpaceBytes &&
        (Volatile.Read(ref _expected[address / ExpectedBlockBytes / 64]) >> (int)(address / ExpectedBlockBytes % 64) & 1) != 0;

    internal bool ExpectsStores(ulong address, ulong size)
    {
        for (var block = address & ~(ExpectedBlockBytes - 1); block < address + size; block += ExpectedBlockBytes)
            if (ExpectsStores(block)) return true;
        return false;
    }

    // Runs at the first store of a block. Whoever took the bytes of guest memory there for complete may lack it.
    internal Action? BlockNamed { get; init; }

    private void ExpectStores(ulong page)
    {
        if (page >= TrackerLayout.SpaceBytes || ExpectsStores(page)) return;
        var block = page & ~(ExpectedBlockBytes - 1);
        // In front of the bit: whoever sees it finds the pages inside the range.
        _trackedMin = Math.Min(_trackedMin, block);
        _trackedMax = Math.Max(_trackedMax, block + ExpectedBlockBytes - PageBytes);
        // One of them may be on its way up (NoteTaken).
        for (var other = block; other < block + ExpectedBlockBytes; other += PageBytes)
            if (!_shadows.ContainsKey(other)) _takenBare.Add(other);
        Interlocked.Or(ref _expected[block / ExpectedBlockBytes / 64], 1L << (int)(block / ExpectedBlockBytes % 64));
        BlockNamed?.Invoke();
    }

    // The CPU is about to store to a page that has been clean since its upload or download: the bytes are those the buffer got from the CPU.
    internal unsafe void KeepBeforeStore(ulong page, IGuestBackedSpace backing)
    {
        lock (_lock)
        {
            if (!ExpectsStores(page) || _differs.Contains(page)) return;
            if (_shadows.TryGetValue(page, out var known))
            {
                known.IsStored = true;
                return;
            }

            if (_shadows.Count >= MaxShadows)
            {
                if (_exhausted++ == 0) Console.Error.WriteLine($"[GPU][WARN] No room to keep the bytes of more than {MaxShadows} pages: an upload can replace shader stores nobody has reported.");
                return;
            }

            if (!backing.TryEnterBackingAliasAccess(out var lease)) return;
            try
            {
                if (!backing.TryResolveBackingAlias(page, PageBytes, out var bytes) || bytes == 0) return;
                var shadow = _spare.TryPop(out var spare) ? spare : new Shadow();
                new ReadOnlySpan<byte>((void*)bytes, PageBytes).CopyTo(shadow.Bytes);
                shadow.IsStored = true;
                _shadows.Add(page, shadow);
            }
            finally
            {
                backing.ExitBackingAliasAccess(lease);
            }
        }
    }

    internal void NoteTaken(ulong address, ulong size)
    {
        if (IsUntracked(address, size)) return;
        lock (_lock)
        {
            for (var page = address & ~PageMask; page < address + size; page += PageBytes)
            {
                if (!ExpectsStores(page)) continue;
                if (!_shadows.TryGetValue(page, out var shadow)) _takenBare.Add(page);
                else
                {
                    shadow.IsStored = false;
                    _takenBare.Remove(page);
                }
            }
        }
    }

    // Whether the CPU has stored to a page of the range, in a block where shaders store, since the page's upload.
    internal bool AnyKept(ulong address, ulong size)
    {
        if (IsUntracked(address, size)) return false;
        for (var page = address & ~PageMask; page < address + size; page += PageBytes)
        {
            if (!ExpectsStores(page)) continue;
            lock (_lock)
                if (_shadows.ContainsKey(page)) return true;
        }

        return false;
    }

    // Reports come from the thread that records, uploads from the render and command threads, and downloads from
    // either plus readback completions: one lock covers the set and the shadows.
    private readonly object _lock = new();
    private readonly HashSet<ulong> _tracked = [];
    private readonly Dictionary<ulong, Shadow> _shadows = [];
    private readonly byte[] _snapshot = new byte[PageBytes];
    private readonly List<(int Offset, int Length)> _runs = [];
    private readonly List<BufferCopy> _result = [];
    private ulong _trackedMin = ulong.MaxValue;
    private ulong _trackedMax;
    private int _trackedCount;

    public int TrackedPages => Volatile.Read(ref _trackedCount);

    public int ShadowPages
    {
        get
        {
            lock (_lock)
                return _shadows.Count;
        }
    }

    private bool IsUntracked(ulong address, ulong size) =>
        size == 0 || address + size <= Volatile.Read(ref _trackedMin) || address >= Volatile.Read(ref _trackedMax) + PageBytes;

    // Whether a shader stored to a page of the range through a device address (Track; a page stays tracked).
    internal bool AnyTracked(ulong address, ulong size)
    {
        if (IsUntracked(address, size))
            return false;
        lock (_lock)
        {
            for (var page = address & ~PageMask; page < address + size; page += PageBytes)
                if (_tracked.Contains(page))
                    return true;
        }

        return false;
    }

    // The pages that were the CPU's when a scan told of a store there. Only the buffer has it, until the page is merged.
    private readonly HashSet<ulong> _unmerged = [];

    internal bool AnyUnmerged(ulong address, ulong size)
    {
        if (IsUntracked(address, size)) return false;
        lock (_lock)
        {
            for (var page = address & ~PageMask; page < address + size; page += PageBytes)
                if (_unmerged.Contains(page)) return true;
        }

        return false;
    }

    internal void SetUnmerged(ulong page, bool unmerged)
    {
        lock (_lock) _ = unmerged ? _unmerged.Add(page) : _unmerged.Remove(page);
    }

    // The pages of the range that a shader stored to through a device address.
    internal void VisitTracked(ulong address, ulong size, Action<ulong> visit)
    {
        if (IsUntracked(address, size))
            return;
        lock (_lock)
        {
            for (var page = address & ~PageMask; page < address + size; page += PageBytes)
                if (_tracked.Contains(page))
                    visit(page);
        }
    }

    // Apply puts the runs of each diffed page behind each other. A copy crossing a page always takes the ordinary path.
    private static bool FitsPage(ulong bufferAddress, in BufferCopy copy, ulong page)
    {
        var offset = bufferAddress + copy.DstOffset - page;
        return offset < PageBytes && copy.Size <= PageBytes - offset;
    }

    // The report gate stays held across the upload. Removing a tracked page once
    // covers every run on it, but untracked pages still need byte-exact coverage.
    internal void AddReadBack(ReadBackSet readBack, ulong bufferAddress, ReadOnlySpan<BufferCopy> copies)
    {
        var removed = ulong.MaxValue;
        lock (_lock)
        {
            foreach (ref readonly var copy in copies)
            {
                var address = bufferAddress + copy.DstOffset;
                var page = address & ~PageMask;
                if (!FitsPage(bufferAddress, copy, page)) AddReadBack(readBack, address, copy.Size);
                else if (page == removed) continue;
                else if (!_tracked.Contains(page)) readBack.Add(address, copy.Size);
                else readBack.Remove(removed = page, PageBytes);
            }
        }
    }

    // Add only gaps between tracked runs. Even a partial copy of a tracked page takes
    // the whole page out of the ranges that guest memory and the buffer hold alike.
    internal void AddReadBack(ReadBackSet readBack, ulong address, ulong size)
    {
        if (IsUntracked(address, size))
        {
            readBack.Add(address, size);
            return;
        }

        var end = address + size;
        lock (_lock)
        {
            for (var page = address & ~PageMask; page < end; page += PageBytes)
            {
                if (!_tracked.Contains(page)) continue;
                if (address < page) readBack.Add(address, page - address);
                var first = page;
                while (page + PageBytes < end && _tracked.Contains(page + PageBytes)) page += PageBytes;
                address = page + PageBytes;
                readBack.Remove(first, address - first);
            }

            if (address < end) readBack.Add(address, end - address);
        }
    }

    // Marks every tracker page of the range as one a shader stored to.
    public void Track(ulong address, ulong size)
    {
        if (size == 0)
            return;

        lock (_lock)
        {
            for (var page = address & ~PageMask; page < address + size; page += PageBytes)
            {
                if (_tracked.Add(page))
                {
                    ExpectStores(page);
                    _trackedMin = Math.Min(_trackedMin, page);
                    _trackedMax = Math.Max(_trackedMax, page);
                }
            }

            Volatile.Write(ref _trackedCount, _tracked.Count);
        }
    }

    // Rewrites the copies of one upload: a tracked page that has a shadow keeps only the runs the CPU changed, a
    // tracked page without one stays whole and gets its shadow. Source offsets are repacked and totalSize follows.
    // The tracker has already cleared the pages' dirty state, so only the choice of bytes changes here.
    public void Apply(ulong bufferAddress, List<BufferCopy> copies, ref ulong totalSize)
    {
        if (Volatile.Read(ref _trackedCount) == 0 || copies.Count == 0)
            return;

        lock (_lock)
        {
            if (!TouchesTrackedPage(bufferAddress, copies))
                return;

            _result.Clear();
            ulong packed = 0;
            foreach (var copy in copies)
            {
                var address = bufferAddress + copy.DstOffset;
                var end = address + copy.Size;
                var passStart = 0UL;
                var passEnd = 0UL;
                for (var cursor = address; cursor < end;)
                {
                    var page = cursor & ~PageMask;
                    var pieceEnd = Math.Min(end, page + PageBytes);
                    if (!ExpectsStores(page) || !DiffPage(page, cursor, pieceEnd))
                    {
                        // Untracked, or tracked but uploaded whole (no shadow yet, partial piece, cap): as before.
                        Extend(ref passStart, ref passEnd, cursor, pieceEnd);
                    }
                    else
                    {
                        FlushPass(bufferAddress, ref passStart, ref passEnd, ref packed);
                        foreach (var (offset, length) in _runs)
                        {
                            _result.Add(new BufferCopy(packed, page + (ulong)offset - bufferAddress, (ulong)length));
                            packed += (ulong)length;
                        }
                    }

                    cursor = pieceEnd;
                }

                FlushPass(bufferAddress, ref passStart, ref passEnd, ref packed);
            }

            copies.Clear();
            copies.AddRange(_result);
            totalSize = packed;
        }
    }

    private bool TouchesTrackedPage(ulong bufferAddress, List<BufferCopy> copies)
    {
        foreach (var copy in copies)
        {
            var address = bufferAddress + copy.DstOffset;
            var end = address + copy.Size;
            if (end <= _trackedMin || address > _trackedMax + PageBytes)
                continue;

            for (var page = address & ~PageMask; page < end; page += PageBytes)
            {
                if (ExpectsStores(page) && (_tracked.Contains(page) || _shadows.ContainsKey(page) || _differs.Contains(page)))
                    return true;
            }
        }

        return false;
    }

    // Pieces that upload whole join into one copy; a diffed page flushes the pending one first, so they stay adjacent.
    private static void Extend(ref ulong start, ref ulong end, ulong pieceStart, ulong pieceEnd)
    {
        if (end == start)
            start = pieceStart;
        end = pieceEnd;
    }

    private void FlushPass(ulong bufferAddress, ref ulong start, ref ulong end, ref ulong packed)
    {
        if (end == start)
            return;

        _result.Add(new BufferCopy(packed, start - bufferAddress, end - start));
        packed += end - start;
        start = end = 0;
    }

    // True when the page's runs are in _runs and only they should upload; false when the whole piece uploads (partial
    // piece, unreadable page, no shadow yet, cap reached).
    private bool DiffPage(ulong page, ulong pieceStart, ulong pieceEnd)
    {
        if (pieceStart != page || pieceEnd != page + PageBytes)
        {
            // A piece of a page: its shadow no longer says what the buffer holds.
            DropShadow(page);
            return false;
        }

        _differs.Remove(page);
        var takenBare = _takenBare.Remove(page);
        if (!_shadows.TryGetValue(page, out var shadow) && !_tracked.Contains(page))
            return false;

        if (shadow is not null) Prefetch(shadow.Bytes);
        // Snapshot from guest memory, never from staging, which may be write-combined. The staged bytes are read
        // after this and so are as new; a CPU write in between marks the page dirty again for the next diff.
        if (!guest.TryRead(page, _snapshot))
        {
            DropShadow(page);
            return false;
        }

        if (shadow is null)
        {
            if (_shadows.Count >= MaxShadows)
                return false;

            _shadows.Add(page, shadow = new Shadow());
            _snapshot.CopyTo(shadow.Bytes, 0);
            return false;
        }

        if (takenBare)
        {
            _snapshot.CopyTo(shadow.Bytes, 0);
            ReturnReplaced(shadow);
            return false;
        }

        ComputeRuns(shadow.Bytes, _snapshot, _runs);
        if (shadow.Replaced is { } replaced)
        {
            AddReplaced(replaced.AsSpan(0, PageBytes), _runs);
            ArrayPool<byte>.Shared.Return(replaced);
            shadow.Replaced = null;
        }

        // Outside the runs the shadow holds these bytes already. Most pages are rewritten with what they held.
        foreach (var (offset, length) in _runs)
        {
            _snapshot.AsSpan(offset, length).CopyTo(shadow.Bytes.AsSpan(offset));
            shadow.Sent?.AsSpan(offset, length).Fill(Set);
        }

        // No copy brings it to StageFromShadows.
        if (_runs.Count == 0) ReleaseKept(page);
        return true;
    }

    // Neither page is in a cache as a rule: the shadow comes in while the guest page is read.
    private static unsafe void Prefetch(byte[] bytes)
    {
        if (!Sse.IsSupported) return;
        fixed (byte* first = bytes)
            for (var line = 0; line < PageBytes; line += 64) Sse.Prefetch0(first + line);
    }

    // The replaced bytes outside the runs. They equal the old ones, and what lies between them may be a shader's: only they go.
    private static void AddReplaced(Span<byte> replaced, List<(int Offset, int Length)> runs)
    {
        foreach (var (offset, length) in runs)
            replaced.Slice(offset, length).Clear();
        for (var end = 0; replaced[end..].IndexOf(Set) is >= 0 and var skipped;)
        {
            var start = end + skipped;
            var length = replaced[start..].IndexOf((byte)0);
            end = length < 0 ? PageBytes : start + length;
            runs.Add((start, end - start));
        }
    }

    private void DropShadow(ulong page)
    {
        if (_shadows.Remove(page, out var shadow)) ReturnReplaced(shadow);
    }

    private static void ReturnReplaced(Shadow shadow)
    {
        if (shadow.Replaced is { } replaced) ArrayPool<byte>.Shared.Return(replaced);
        shadow.Replaced = null;
    }

    // A write of the emulator (a file read, a copy) replaced the range, whatever a shader stored there before. Where the new bytes
    // equal the old ones of guest memory, no comparison tells them from bytes nobody wrote: the next upload sends them all.
    public void NoteReplaced(ulong address, ulong size)
    {
        if (IsUntracked(address, size))
            return;

        lock (_lock)
        {
            var end = Math.Min(address + size, _trackedMax + PageBytes);
            for (var page = Math.Max(address & ~PageMask, _trackedMin); page < end; page += PageBytes)
            {
                if (!_shadows.TryGetValue(page, out var shadow))
                    continue;

                var from = (int)(Math.Max(address, page) - page);
                var length = (int)(Math.Min(address + size, page + PageBytes) - page) - from;
                if (length == PageBytes)
                {
                    DropShadow(page);
                    continue;
                }

                if (shadow.Replaced is null)
                    Array.Clear(shadow.Replaced = ArrayPool<byte>.Shared.Rent(PageBytes));
                shadow.Replaced.AsSpan(from, length).Fill(Set);
            }
        }
    }

    // Stages the pieces whose pages all have a shadow and returns how many it left, in front of the others. One lock covers them
    // all: unlocking after each short store drains write-combined staging memory before the next one can fill the same cache line.
    internal unsafe int StageShadows(Span<ParallelGuestCopy.Piece> pieces)
    {
        var left = 0;
        lock (_lock)
        {
            foreach (var piece in pieces)
            {
                if (!StageShadow(piece.Address, new Span<byte>((void*)piece.Destination, piece.Length))) pieces[left++] = piece;
            }
        }

        return left;
    }

    private bool StageShadow(ulong address, Span<byte> destination)
    {
        while (!destination.IsEmpty)
        {
            if (!_shadows.TryGetValue(address & ~PageMask, out var shadow)) return false;
            var from = (int)(address & PageMask);
            var length = Math.Min(PageBytes - from, destination.Length);
            shadow.Bytes.AsSpan(from, length).CopyTo(destination);
            destination = destination[length..];
            address += (ulong)length;
        }

        return true;
    }

    // The sweep ring flushes this whole reservation at Commit. Read only the gaps between
    // snapshots from the guest, outside the shadow lock. Keep the snapshots until staging
    // succeeds for every buffer, since a failed helper read retries the entire sweep.
    internal bool StageSweepPiece(ulong address, Span<byte> destination, ParallelGuestCopy.Reader read)
    {
        var offset = 0;
        var readUntil = 0;
        while (true)
        {
            lock (_lock)
            {
                // Recheck each gap after reading it. A fault can keep the old bytes and
                // open the page for a store between the lookup and the guest read.
                while (offset < destination.Length)
                {
                    var cursor = address + (ulong)offset;
                    var page = cursor & ~PageMask;
                    var from = (int)(cursor - page);
                    var length = Math.Min(PageBytes - from, destination.Length - offset);
                    if (_shadows.TryGetValue(page, out var shadow))
                        shadow.Bytes.AsSpan(from, length).CopyTo(destination[offset..]);
                    else if (offset >= readUntil)
                        break;

                    offset += length;
                }

                if (offset == destination.Length) return true;
                var next = ((address + (ulong)offset) & ~PageMask) + PageBytes;
                while (next < address + (ulong)destination.Length && !_shadows.ContainsKey(next)) next += PageBytes;
                readUntil = (int)Math.Min(next - address, (ulong)destination.Length);
            }

            if (!read(address + (ulong)offset, destination[offset..readUntil])) return false;
        }
    }

    // A shadow must say what the cache buffer holds, since the next diff sends only the bytes that differ from it. The
    // shadow is the snapshot Apply took, but the uploader stages the chosen bytes from guest memory again, later. A
    // guest store in between that is undone before the next diff (an allocation fill, then the same record again)
    // would leave staged bytes the shadow does not know, and that diff, finding guest memory equal to the shadow, would
    // never send the record. So the staged bytes of every shadowed page are taken from its shadow before the copy is
    // recorded; a store after the snapshot has dirtied the page again and goes with the next diff. Only the bytes Apply
    // chose can be on a shadowed page: a page it uploaded in part has no shadow.
    public void StageFromShadows(ulong bufferAddress, GpuBuffer source, ReadOnlySpan<BufferCopy> regions)
    {
        if (Volatile.Read(ref _trackedCount) == 0 || !source.IsMapped)
            return;

        lock (_lock)
        {
            if (_shadows.Count == 0)
                return;

            foreach (var copy in regions)
            {
                var address = bufferAddress + copy.DstOffset;
                var end = address + copy.Size;
                if (end <= _trackedMin || address > _trackedMax + PageBytes)
                    continue;

                for (var cursor = address; cursor < end;)
                {
                    var page = cursor & ~PageMask;
                    var pieceEnd = Math.Min(end, page + PageBytes);
                    if (_shadows.TryGetValue(page, out var shadow))
                    {
                        var length = (int)(pieceEnd - cursor);
                        var staged = copy.SrcOffset + (cursor - address);
                        shadow.Bytes.AsSpan((int)(cursor - page), length).CopyTo(source.MappedRange(staged, length));
                        source.Flush(staged, (ulong)length);
                    }

                    cursor = pieceEnd;
                }
            }

            ReleaseStagedPagesLocked(bufferAddress, regions);
        }
    }

    internal void ReleaseStagedPages(ulong bufferAddress, ReadOnlySpan<BufferCopy> regions)
    {
        if (Volatile.Read(ref _trackedCount) == 0) return;
        lock (_lock) ReleaseStagedPagesLocked(bufferAddress, regions);
    }

    private void ReleaseStagedPagesLocked(ulong bufferAddress, ReadOnlySpan<BufferCopy> regions)
    {
        // What was kept of a page no report has named has served its upload. The next store of the CPU keeps the page again, unless it is there already.
        var last = ulong.MaxValue;
        foreach (var copy in regions)
        {
            var address = bufferAddress + copy.DstOffset;
            for (var page = address & ~PageMask; page < address + copy.Size; page += PageBytes)
            {
                if (page != last && ExpectsStores(page)) ReleaseKept(page);
                last = page;
            }
        }
    }

    private void ReleaseKept(ulong page)
    {
        if (_tracked.Contains(page) || !_shadows.TryGetValue(page, out var shadow) || shadow.IsStored) return;
        _shadows.Remove(page);
        ReturnReplaced(shadow);
        if (_spare.Count < MaxSpare) _spare.Push(shadow);
    }

    // The buffer holds none of the shadows' bytes any more, so the next upload of each page must be whole: its owner retired and
    // the pages went back to the CPU, other memory is mapped there, or it took bytes that guest memory never had.
    public void DropShadows(ulong address, ulong size)
    {
        if (IsUntracked(address, size))
            return;

        lock (_lock)
        {
            var end = Math.Min(address + size, _trackedMax + PageBytes);
            for (var page = Math.Max(address & ~PageMask, _trackedMin); page < end; page += PageBytes)
            {
                if (!ExpectsStores(page))
                {
                    page = (page | (ExpectedBlockBytes - 1)) + 1 - PageBytes;
                    continue;
                }

                DropShadow(page);
                _differs.Add(page);
            }
        }
    }

    internal bool HasShadow(ulong page)
    {
        lock (_lock) return _shadows.ContainsKey(page);
    }

    // The bytes a merge readback starts from (TryMergeShaderBytes), or null when the page has no shadow.
    internal byte[]? BeginMerge(ulong page, out Shadow? shadow)
    {
        lock (_lock)
        {
            if (!_shadows.TryGetValue(page, out shadow))
                return null;
            shadow.Sent = new byte[PageBytes];
            return [.. shadow.Bytes];
        }
    }

    // A shader store reported on a page the CPU had written leaves the shader's bytes in the buffer only. Guest memory still
    // holds what the shadow holds there, so a later CPU write of those same bytes (a frame's text written again) looks like
    // no change and never reaches the buffer. read is the page read back from the buffer after the report, begin its shadow
    // when the read started. In a unit that no CPU write since (guest memory) changed, the bytes the shader changed (read differs
    // from begin) and nothing was sent to since go into guest memory and the shadow, as a download would put them; a CPU write of
    // the old bytes is then a change the next diff sends. Guest memory is compared and changed in one step, so that a write
    // landing meanwhile stays; one that landed before with the same bytes is told by Replaced. A page with another shadow by now
    // is other memory, or was uploaded whole: nothing of the read belongs there. False when guest memory cannot be entered now.
    internal unsafe bool TryMergeShaderBytes(ulong page, Shadow shadow, byte[] begin, ReadOnlySpan<byte> read, IGuestBackedSpace backing)
    {
        lock (_lock)
        {
            if (!ReferenceEquals(_shadows.GetValueOrDefault(page), shadow))
                return true;
            if (!backing.TryEnterBackingAliasAccess(out var lease))
                return false;
            try
            {
                if (!backing.TryResolveBackingAlias(page, PageBytes, out var alias))
                    return true;

                // A shader stores words, and the CPU may have changed the one beside. Two that it left alone come in one step: it reads a pointer so.
                for (var at = 0; at < PageBytes; at += sizeof(long))
                {
                    if (TryMergeUnit<long>((byte*)alias + at, shadow, begin, read, at)) continue;
                    TryMergeUnit<int>((byte*)alias + at, shadow, begin, read, at);
                    TryMergeUnit<int>((byte*)alias + at + sizeof(int), shadow, begin, read, at + sizeof(int));
                }

                shadow.Sent = null;
                return true;
            }
            finally
            {
                backing.ExitBackingAliasAccess(lease);
            }
        }
    }

    // False when the CPU has changed the unit since.
    private static unsafe bool TryMergeUnit<T>(byte* current, Shadow shadow, ReadOnlySpan<byte> begin, ReadOnlySpan<byte> read, int at)
        where T : unmanaged, IBinaryInteger<T>
    {
        T Of(ReadOnlySpan<byte> bytes) => MemoryMarshal.Read<T>(bytes[at..]);
        var newer = shadow.Replaced is { } replaced ? Of(shadow.Sent) | Of(replaced) : Of(shadow.Sent);
        var (before, stored) = (Of(begin), Of(read) & ~newer);
        var merged = stored | (before & newer);
        if (merged == before) return true;
        if (Interlocked.CompareExchange(ref *(T*)current, merged, before) != before) return false;
        MemoryMarshal.Write(shadow.Bytes.AsSpan(at), stored | (Of(shadow.Bytes) & newer));
        return true;
    }

    // Guest memory just received bytes that the buffer holds, too, downloaded or written by the queue: they are what the CPU sees
    // now, not a CPU change to upload, and the CPU writing back what they replaced is one. A whole page gets a shadow, so that its
    // next upload spares what a shader has stored there since.
    // prepared: what PrepareDownloaded copied of them.
    public void NoteDownloaded(ulong address, ReadOnlySpan<byte> bytes, List<(ulong Page, byte[] Bytes)>? prepared = null)
    {
        if (IsUntracked(address, (ulong)bytes.Length))
            return;

        var end = address + (ulong)bytes.Length;
        var next = 0;
        lock (_lock)
        {
            for (var page = address & ~PageMask; page < end; page += PageBytes)
            {
                var from = Math.Max(address, page);
                var to = Math.Min(end, page + PageBytes);
                if (!_shadows.TryGetValue(page, out var shadow))
                {
                    if (to - from < PageBytes || _shadows.Count >= MaxShadows || !_tracked.Contains(page))
                        continue;

                    _shadows.Add(page, shadow = new Shadow());
                }

                while (prepared is not null && next < prepared.Count && prepared[next].Page < page) next++;
                if (to - from == PageBytes && prepared is not null && next < prepared.Count && prepared[next].Page == page)
                {
                    // The old page goes back with the list (ReturnPrepared).
                    var old = shadow.Bytes;
                    shadow.Bytes = prepared[next].Bytes;
                    prepared[next] = (page, old);
                }
                else bytes.Slice((int)(from - address), (int)(to - from)).CopyTo(shadow.Bytes.AsSpan((int)(from - page)));
                shadow.Sent?.AsSpan((int)(from - page), (int)(to - from)).Fill(Set);
            }
        }
    }

    // For the thread that writes a readback to guest memory: copies the whole pages of it that a shadow will hold, in address order.
    internal void PrepareDownloaded(ulong address, ReadOnlySpan<byte> bytes, List<(ulong Page, byte[] Bytes)> prepared)
    {
        var end = (address + (ulong)bytes.Length) & ~PageMask;
        var first = prepared.Count;
        var page = (address + PageMask) & ~PageMask;
        if (page >= end || IsUntracked(page, end - page)) return;
        lock (_lock)
        {
            for (; page < end; page += PageBytes)
                if (_shadows.ContainsKey(page) || _tracked.Contains(page))
                    prepared.Add((page, _sparePages.TryPop(out var spare) ? spare : new byte[PageBytes]));
        }

        for (var index = first; index < prepared.Count; index++)
            bytes.Slice((int)(prepared[index].Page - address), PageBytes).CopyTo(prepared[index].Bytes);
    }

    internal void ReturnPrepared(List<(ulong Page, byte[] Bytes)>? prepared)
    {
        if (prepared is null) return;
        lock (_lock)
        {
            foreach (var (_, bytes) in prepared)
                if (_sparePages.Count < MaxSpare) _sparePages.Push(bytes);
        }

        prepared.Clear();
    }

    // The runs of changed dwords, cut to the first and the last byte that differ: right beside them, and between two of them, the buffer may hold what a
    // shader stored and nobody has reported. So none are joined, however many a page has: they are regions of the upload's one copy command.
    internal static void ComputeRuns(ReadOnlySpan<byte> shadow, ReadOnlySpan<byte> current, List<(int Offset, int Length)> runs)
    {
        runs.Clear();
        if (shadow.SequenceEqual(current))
            return;

        const int Chunk = 64;
        var start = -1;
        var last = 0;
        var lastChange = 0u;
        for (var chunk = 0; chunk < current.Length; chunk += Chunk)
        {
            var before = MemoryMarshal.Cast<byte, uint>(shadow.Slice(chunk, Chunk));
            var after = MemoryMarshal.Cast<byte, uint>(current.Slice(chunk, Chunk));
            if (before.SequenceEqual(after))
                continue;

            for (var index = 0; index < after.Length; index++)
            {
                var change = before[index] ^ after[index];
                if (change == 0)
                    continue;

                var offset = chunk + index * sizeof(uint);
                if (start < 0 || offset != last + sizeof(uint))
                {
                    if (start >= 0) runs.Add((start, End() - start));
                    start = offset + BitOperations.TrailingZeroCount(change) / 8;
                }

                (last, lastChange) = (offset, change);
            }
        }

        runs.Add((start, End() - start));

        int End() => last + sizeof(uint) - BitOperations.LeadingZeroCount(lastChange) / 8;
    }
}
