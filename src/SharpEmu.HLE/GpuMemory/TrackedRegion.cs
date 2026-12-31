// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.HLE.GpuMemory;

// Dirty state of one 4 MiB block: a page is CPU-dirty, GPU-dirty or clean, never both dirty.
public sealed class TrackedRegion
{
    private const ulong PageBytes = TrackerLayout.PageBytes;
    private const ulong BlockBytes = TrackerLayout.BlockBytes;

    private readonly PageGuard _pages;
    private PageMask _cpuDirty;
    private PageMask _gpuDirty;
    private PageMask _gpuEver;
    private PageMask _writable;
    private PageMask _protectedWhileDirty;
    private PageMask _publishedCpuDirty;
    private PageMask _readable;
    private PageMask _recentCpuUploads;
    private PageMask _repeatedCpuWrites;
    private PageMask _hotCpuWrites;
    private PageMask _uploadedHotPages;
    private long _uploadBatch = -1;
    private static long _hotUploadsSkipped;
    private readonly CpuDirtySummary? _summary;
    private readonly GuestPageTracker? _owner;
    private bool _gpuProtectionQueued;
    private PageMask _leftAlone;

    public static long TakeHotUploadsSkipped() => Interlocked.Exchange(ref _hotUploadsSkipped, 0);
    private int _cpuDirtyVersion;
    private const int PagesPerStamp = 16;
    private readonly long[] _dirtiedAt = new long[(int)(BlockBytes / PageBytes) / PagesPerStamp];

    public int CpuDirtyVersion => Volatile.Read(ref _cpuDirtyVersion);

    public PageMask CpuDirtyPages(in PageMask pages) => _cpuDirty & pages;

    public TrackedRegion(PageGuard pages, ulong baseAddress, CpuDirtySummary? summary = null, GuestPageTracker? owner = null)
    {
        _owner = owner;
        if (baseAddress % BlockBytes != 0)
        {
            PageGuard.OnFatal("Cannot create the tracking region with these parameters.");
        }

        _pages = pages;
        _summary = summary;
        BaseAddress = baseAddress;
        _cpuDirty.Fill();
        _publishedCpuDirty.Fill();
        _writable.Fill();
        _readable.Fill();
        _summary?.Set(BaseAddress / BlockBytes, dirty: true);
        _summary?.NoteDirtied(BaseAddress / BlockBytes);
    }

    public RegionLock Lock { get; } = new();

    public ulong BaseAddress { get; }

    public bool CpuDirtiedSince(ulong offset, ulong size, long epoch)
    {
        var last = (offset + size - 1) / PageBytes / PagesPerStamp;
        for (var stamp = offset / PageBytes / PagesPerStamp; stamp <= last; stamp++)
        {
            if (Volatile.Read(ref _dirtiedAt[stamp]) > epoch)
            {
                return true;
            }
        }

        return false;
    }

    private void StampDirtied(in PageMask pages, long epoch)
    {
        foreach (var (start, end) in pages)
        {
            for (var stamp = start / PagesPerStamp; stamp <= (end - 1) / PagesPerStamp; stamp++)
            {
                Volatile.Write(ref _dirtiedAt[stamp], epoch);
            }
        }
    }

    public bool IsModified(WriteOrigin side, ulong offset, ulong size)
    {
        var (start, end) = GetPageRange(BaseAddress + offset, size);
        return GetDirtyMask(side).AnyInRange(start, end);
    }

    public bool WasGpuWritten(ulong offset, ulong size)
    {
        var (start, end) = GetPageRange(BaseAddress + offset, size);
        return _gpuEver.AnyInRange(start, end);
    }

    public bool IsCpuDirtyThroughout(ulong offset, ulong size) => AllSet(_cpuDirty, offset, size);

    public bool IsCpuWritableThroughout(ulong offset, ulong size) => AllSet(_writable, offset, size);

    private bool AllSet(in PageMask mask, ulong offset, ulong size)
    {
        var (start, end) = GetPageRange(BaseAddress + offset, size);
        return mask.AllInRange(start, end);
    }

    public bool IsGpuOwned(ulong offset, ulong size)
    {
        var (start, end) = GetPageRange(BaseAddress + offset, size);
        return _gpuDirty.AllInRange(start, end);
    }

    public bool IsCpuWriteHot(ulong offset, ulong size)
    {
        var (start, end) = GetPageRange(BaseAddress + offset, size);
        for (var page = start; page < end; page++)
        {
            if (!_hotCpuWrites.Get(page))
            {
                return false;
            }
        }

        return true;
    }

    public ulong CountCpuWriteHotBytes(ulong offset, ulong size)
    {
        var (start, end) = GetPageRange(BaseAddress + offset, size);
        ulong bytes = 0;
        foreach (var (first, last) in new PageMask(_hotCpuWrites, start, end))
        {
            bytes += Math.Min((ulong)last * PageBytes, offset + size) - Math.Max((ulong)first * PageBytes, offset);
        }
        return bytes;
    }

    // Count only clean-to-dirty transitions. Repeated reads cannot make a page hot.
    // The guest released a clean page. A quiet group can be protected ahead of the
    // next upload, without claiming that its pending CPU writes have reached the GPU.
    private PageMask _prearmCandidates, _prearmed, _prearmExcluded;
    private long _prearmExcludedSince;
    private readonly long[] _releaseStamps = new long[PageMask.Groups];
    private volatile bool _hasPrearmCandidates;

    private void NoteRelease(int start, int end)
    {
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        for (var group = start >> 6; group <= (end - 1) >> 6; group++) Volatile.Write(ref _releaseStamps[group], now);
        var any = false;
        for (var page = start; page < end; page++)
        {
            if (_cpuDirty.Get(page) || _gpuDirty.Get(page)) continue;
            _prearmCandidates.Set(page);
            any = true;
        }

        if (any && !_hasPrearmCandidates)
        {
            _hasPrearmCandidates = true;
            _owner?.NotePrearmCandidates(BaseAddress / BlockBytes);
        }
    }

    internal bool MayArmQuietPages(long now, long quietTicks)
    {
        if (!_hasPrearmCandidates) return false;
        var any = false;
        for (var group = 0; group < PageMask.Groups; group++)
        {
            if (_prearmCandidates.Word(group) == 0) continue;
            if (now - Volatile.Read(ref _releaseStamps[group]) >= quietTicks) return true;
            any = true;
        }

        return !any;
    }

    internal int ArmQuietPages(long now, long quietTicks)
    {
        if (!_hasPrearmCandidates) return 0;
        PageMask quiet = default;
        var left = false;
        for (var group = 0; group < PageMask.Groups; group++)
        {
            var candidates = _prearmCandidates.Word(group);
            if (candidates == 0) continue;
            if (now - _releaseStamps[group] < quietTicks)
            {
                left = true;
                continue;
            }

            quiet.SetWord(group, candidates);
            _prearmCandidates.SetWord(group, 0);
        }

        if (!left)
        {
            _hasPrearmCandidates = false;
            _owner?.ClearPrearmCandidates(BaseAddress / BlockBytes);
        }

        if (quiet.None) return 0;
        var arm = quiet & _cpuDirty & _writable & ~_gpuDirty & ~_leftAlone;
        if (_prearmExcluded.Any)
        {
            if (now - _prearmExcludedSince >= 4 * System.Diagnostics.Stopwatch.Frequency)
                _prearmExcluded = default;
            else
                arm &= ~_prearmExcluded;
        }

        if (arm.None) return 0;
        _protectedWhileDirty |= arm;
        _prearmed |= arm;
        UpdateCpuProtection(ProtectionCause.SweepReprotect, ProtectionCause.CpuWriteRelease);
        return arm.CountPages();
    }

    public void MarkCpuWrite(ulong address, ulong size) => BeginCpuWrite(address, size).Finish();

    // The host takes microseconds to open the page of a store. Finish does it, without the lock of the region.
    internal PageGuard.Opening BeginCpuWrite(ulong address, ulong size, bool goesOn = false, bool storeFollows = false)
    {
        var (start, storeEnd) = GetPageRange(address, size);
        var opensOne = storeEnd - start == 1 && !_writable.Get(start);
        var end = opensOne && goesOn ? EndOfRun(start) : storeEnd;
        var ahead = end != storeEnd && _owner!.BeginOpeningAhead();
        if (!ahead) end = storeEnd;
        if (_owner is { PrearmTracking: true }) NoteRelease(start, end);
        for (var page = start; page < storeEnd; page++)
        {
            if (_cpuDirty.Get(page))
            {
                continue;
            }

            if (_recentCpuUploads.Get(page))
            {
                if (_repeatedCpuWrites.Get(page))
                {
                    _hotCpuWrites.Set(page);
                }
                else
                {
                    _repeatedCpuWrites.Set(page);
                }

                _recentCpuUploads.Unset(page);
            }
            else
            {
                _repeatedCpuWrites.Unset(page);
            }
        }

        if (_gpuDirty.AnyInRange(start, end)) PageGuard.OnFatal("Cannot mark GPU-dirty pages as CPU-dirty.");
        if (storeFollows && _owner?.BeforeCpuStore is { } beforeStore)
        {
            for (var page = start; page < end; page++)
                if (!_cpuDirty.Get(page)) beforeStore(BaseAddress + (ulong)page * PageBytes);
        }

        _protectedWhileDirty.UnsetRange(start, end);
        _cpuDirty.SetRange(start, end);
        var opening = goesOn && start >> 6 == (end - 1) >> 6
            ? ReleaseWriteGroup(start, end, opensOne)
            : UpdateCpuProtection(ProtectionCause.UploadReprotect, ProtectionCause.CpuWriteRelease, opensOne ? (start, end) : default);
        if (ahead) _owner!.EndOpeningAhead();
        return opening;
    }

    // A fault only adds dirty and writable pages. All other groups already agree with
    // their published masks. As in UpdateCpuProtection, reserve the opening before
    // publishing writability so another fault or upload must wait for its completion.
    private PageGuard.Opening ReleaseWriteGroup(int start, int end, bool opensOne)
    {
        var group = start >> 6;
        var dirty = _cpuDirty.Word(group);
        var changed = dirty ^ _publishedCpuDirty.Word(group);
        if (changed != 0)
        {
            _publishedCpuDirty.SetWord(group, dirty);
            Interlocked.Increment(ref _cpuDirtyVersion);
            if (_summary is not null)
            {
                _summary.Set(BaseAddress / BlockBytes, dirty: true);
                var epoch = _summary.NoteDirtied(BaseAddress / BlockBytes);
                for (var stamp = start / PagesPerStamp; stamp <= (end - 1) / PagesPerStamp; stamp++)
                {
                    if ((changed & PageMask.RangeWord(group, stamp * PagesPerStamp, (stamp + 1) * PagesPerStamp)) != 0)
                        Volatile.Write(ref _dirtiedAt[stamp], epoch);
                }
            }
        }

        var writable = dirty & ~_protectedWhileDirty.Word(group);
        var faulted = _prearmed.Word(group) & writable;
        if (faulted != 0)
        {
            if (_prearmExcluded.None) _prearmExcludedSince = System.Diagnostics.Stopwatch.GetTimestamp();
            _prearmExcluded.SetWord(group, _prearmExcluded.Word(group) | faulted);
            _prearmed.SetWord(group, _prearmed.Word(group) & ~faulted);
        }

        var release = writable & ~_writable.Word(group);
        if (opensOne)
        {
            var opening = _pages.BeginOpening(BaseAddress, start, end, !_readable.Get(start), ProtectionCause.CpuWriteRelease);
            _readable.Set(start);
            _writable.SetWord(group, writable);
            return opening;
        }

        _writable.SetWord(group, writable);
        if (release != 0)
        {
            var mask = default(PageMask);
            mask.SetWord(group, release);
            _pages.RemoveWatchMask(BaseAddress, mask, blockReads: false, ProtectionCause.CpuWriteRelease);
            mask.SetWord(group, release & ~_readable.Word(group));
            Open(in mask);
        }
        return default;
    }

    // Whoever fills one page behind the other goes on with it: a store behind dirty pages opens as many again, inside its stamp. Only
    // pages the CPU has filled before and the GPU has not had since.
    private int EndOfRun(int page)
    {
        var filled = 0;
        while (filled < PagesPerStamp && page > filled && _cpuDirty.Get(page - filled - 1)) filled++;
        var end = page + 1;
        while (end % PagesPerStamp != 0 && end - page <= filled && _repeatedCpuWrites.Get(end) && !_cpuDirty.Get(end)) end++;
        return end;
    }

    public void MarkCpuWriteKeepingProtection(ulong address, ulong size)
    {
        var (start, end) = GetPageRange(address, size);
        if (new PageMask(_gpuDirty, start, end).Any)
        {
            PageGuard.OnFatal("Cannot mark GPU-dirty pages as CPU-dirty.");
        }

        foreach (var (runStart, runEnd) in new PageMask(~_cpuDirty, start, end))
        {
            _protectedWhileDirty.SetRange(runStart, runEnd);
        }

        _cpuDirty.SetRange(start, end);
        UpdateCpuProtection(ProtectionCause.UploadReprotect, ProtectionCause.EmulatorWrite);
    }

    public void ChangeState(WriteOrigin side, bool enable, ulong address, ulong size)
    {
        var (start, end) = GetPageRange(address, size);
        if (enable && side == WriteOrigin.Cpu && _gpuDirty.AnyInRange(start, end))
        {
            PageGuard.OnFatal("Cannot mark GPU-dirty pages as CPU-dirty.");
        }

        if (enable && side == WriteOrigin.Gpu && _cpuDirty.AnyInRange(start, end))
        {
            PageGuard.OnFatal("Cannot mark CPU-dirty pages as GPU-dirty.");
        }

        ref var bits = ref GetDirtyMask(side);
        if (enable && side == WriteOrigin.Cpu)
        {
            _protectedWhileDirty.UnsetRange(start, end);
        }

        if (enable && side == WriteOrigin.Gpu)
        {
            bits.SetRangeAndClear(start, end, ref _recentCpuUploads, ref _repeatedCpuWrites, ref _hotCpuWrites);
            _gpuEver.SetRange(start, end);
            NoteLeftPagesUsed(start, end);
        }
        else if (enable)
        {
            bits.SetRange(start, end);
        }
        else
        {
            bits.UnsetRange(start, end);
        }

        if (side == WriteOrigin.Cpu)
        {
            UpdateCpuProtection();
        }
        else
        {
            UpdateGpuProtection(start, end);
        }
    }

    public void ClearGpuDirty(in PageMask pages)
    {
        _gpuDirty &= ~pages;
        Open(pages & ~_readable);
    }

    // The GPU wants the pages no more and has not changed them. It often takes them again before anybody looks at them, so they stay closed until
    // OpenForReads or a store of the CPU.
    public void GiveBack(ulong address, ulong size)
    {
        var (start, end) = GetPageRange(address, size);
        _gpuDirty.UnsetRange(start, end);
    }

    public void OpenForReads(ulong address, ulong size)
    {
        var (start, end) = GetPageRange(address, size);
        Open(new PageMask(~_gpuDirty & ~_readable, start, end));
    }

    // Hot read-only pages stay writable and dirty, so each obtain observes current CPU bytes.
    public void ForEachCpuUploadRange(
        bool preserveHotPages,
        ulong address,
        ulong size,
        List<(TrackedRegion Region, ulong Address, ulong Size)> cleared,
        Action<ulong, ulong> visitUpload,
        long uploadBatch = -1)
    {
        var (start, end) = GetPageRange(address, size);
        if (!_cpuDirty.AnyInRange(start, end))
        {
            UpdateCpuProtection();
            return;
        }

        NoteLeftPagesUsed(start, end);
        var upload = new PageMask(_cpuDirty, start, end);
        var dedupeHotPages = preserveHotPages && uploadBatch >= 0;
        if (dedupeHotPages)
        {
            if (_uploadBatch != uploadBatch)
            {
                _uploadedHotPages = default;
                _uploadBatch = uploadBatch;
            }

            var alreadyUploaded = upload & _hotCpuWrites & _uploadedHotPages;
            if (alreadyUploaded.Any)
            {
                upload = upload & ~alreadyUploaded;
                Interlocked.Increment(ref _hotUploadsSkipped);
            }
        }

        var clearedPages = preserveHotPages ? upload & ~_hotCpuWrites : upload;
        foreach (var (runStart, runEnd) in clearedPages)
        {
            cleared.Add((this, BaseAddress + (ulong)runStart * PageBytes, (ulong)(runEnd - runStart) * PageBytes));
            _cpuDirty.UnsetRange(runStart, runEnd);
            _recentCpuUploads.SetRange(runStart, runEnd);
            _owner?.TakenForUpload?.Invoke(BaseAddress + (ulong)runStart * PageBytes, (ulong)(runEnd - runStart) * PageBytes);
        }

        UpdateCpuProtection();
        foreach (var (runStart, runEnd) in upload)
        {
            visitUpload(BaseAddress + (ulong)runStart * PageBytes, (ulong)(runEnd - runStart) * PageBytes);
        }

        if (dedupeHotPages)
        {
            foreach (var (runStart, runEnd) in upload & _hotCpuWrites)
            {
                _uploadedHotPages.SetRange(runStart, runEnd);
            }
        }
    }

    internal PageMask LeftAlone => _leftAlone;

    internal bool LeavesAny(ulong offset, ulong size)
    {
        var (start, end) = GetPageRange(BaseAddress + offset, size);
        return _leftAlone.AnyInRange(start, end);
    }

    internal bool LeavePages(ulong offset, ulong size)
    {
        var (start, end) = GetPageRange(BaseAddress + offset, size);
        if (_gpuDirty.AnyInRange(start, end)) return false;
        _leftAlone.SetRange(start, end);
        return true;
    }

    internal void TakePagesBack(ulong offset, ulong size)
    {
        var (start, end) = GetPageRange(BaseAddress + offset, size);
        _leftAlone.UnsetRange(start, end);
    }

    internal void NoteLeftPagesUsed(int start, int end)
    {
        if (!_leftAlone.AnyInRange(start, end)) return;
        const int groupPages = (int)(UnreadPageRule.GroupBytes / PageBytes);
        for (var group = start / groupPages * groupPages; group < end; group += groupPages)
        {
            if (!_leftAlone.AnyInRange(group, group + groupPages)) continue;
            _leftAlone.UnsetRange(group, group + groupPages);
            _owner?.UnreadPages?.NoteUsed(BaseAddress + (ulong)group * PageBytes);
        }
    }

    public PageMask TakeCpuDirtyPages(in PageMask candidates)
    {
        var taken = _cpuDirty & candidates & ~_leftAlone;
        if (taken.None)
        {
            return taken;
        }

        foreach (var (runStart, runEnd) in taken)
        {
            _cpuDirty.UnsetRange(runStart, runEnd);
            _recentCpuUploads.SetRange(runStart, runEnd);
            _owner?.TakenForUpload?.Invoke(BaseAddress + (ulong)runStart * PageBytes, (ulong)(runEnd - runStart) * PageBytes);
        }

        UpdateCpuProtection(ProtectionCause.SweepReprotect, ProtectionCause.CpuWriteRelease);
        return taken;
    }

    public void ReturnCpuDirtyPages(in PageMask pages)
    {
        foreach (var (runStart, runEnd) in pages)
        {
            _recentCpuUploads.UnsetRange(runStart, runEnd);
        }

        foreach (var (runStart, runEnd) in pages & ~_gpuDirty)
        {
            _protectedWhileDirty.UnsetRange(runStart, runEnd);
            _cpuDirty.SetRange(runStart, runEnd);
        }

        UpdateCpuProtection();
    }

    public (ulong Address, ulong Size) ExtendCpuDirtyRun(ulong address, ulong size, ulong lowerBound, ulong upperBound, bool preserveHotPages, int budgetPages)
    {
        var (start, end) = GetPageRange(address, size);
        var lowPage = (int)((Math.Max(lowerBound, BaseAddress) - BaseAddress) / PageBytes);
        var highPage = (int)((Math.Min(upperBound, BaseAddress + BlockBytes) - BaseAddress) / PageBytes);
        var first = start;
        while (first > lowPage && budgetPages > 0 && IsCpuUploadable(first - 1, preserveHotPages))
        {
            first--;
            budgetPages--;
        }

        var last = end;
        while (last < highPage && budgetPages > 0 && IsCpuUploadable(last, preserveHotPages))
        {
            last++;
            budgetPages--;
        }

        if (first == start && last == end)
        {
            return (address, size);
        }

        var runAddress = Math.Max(BaseAddress + (ulong)first * PageBytes, Math.Min(address, lowerBound));
        var runEnd = Math.Min(BaseAddress + (ulong)last * PageBytes, Math.Max(address + size, upperBound));
        return (runAddress, runEnd - runAddress);
    }

    private bool IsCpuUploadable(int page, bool preserveHotPages) =>
        _cpuDirty.Get(page) && !(preserveHotPages && _hotCpuWrites.Get(page));

    public void ResetCpuWriteHeat(ulong address, ulong size)
    {
        var (start, end) = GetPageRange(address, size);
        _prearmCandidates.UnsetRange(start, end);
        _prearmExcluded.UnsetRange(start, end);
        _prearmed.UnsetRange(start, end);
        _recentCpuUploads.UnsetRange(start, end);
        _repeatedCpuWrites.UnsetRange(start, end);
        _hotCpuWrites.UnsetRange(start, end);
    }

    public void CancelCpuUpload(ulong address, ulong size)
    {
        var (start, end) = GetPageRange(address, size);
        _recentCpuUploads.UnsetRange(start, end);
    }

    // Visits maximal dirty runs after the bits were cleared and the protection updated.
    public void ForEachModifiedRange(WriteOrigin side, bool clear, ulong address, ulong size, Action<ulong, ulong> visit)
    {
        var (start, end) = GetPageRange(address, size);
        var mask = new PageMask(GetDirtyMask(side), start, end);
        if (clear)
        {
            GetDirtyMask(side).UnsetRange(start, end);
            if (side == WriteOrigin.Cpu)
            {
                UpdateCpuProtection();
            }
            else
            {
                UpdateGpuProtection(start, end);
            }
        }

        foreach (var (runStart, runEnd) in mask)
        {
            visit(BaseAddress + (ulong)runStart * PageBytes, (ulong)(runEnd - runStart) * PageBytes);
        }
    }

    private ref PageMask GetDirtyMask(WriteOrigin side) => ref side == WriteOrigin.Cpu ? ref _cpuDirty : ref _gpuDirty;

    // Publish the block summary with each CPU-dirty change (see also ReleaseWriteGroup).
    private void UpdateCpuProtection() => UpdateCpuProtection(ProtectionCause.UploadReprotect, ProtectionCause.CpuWriteRelease);

    // openedLater: the only pages to open, or none to open all of them here.
    private PageGuard.Opening UpdateCpuProtection(ProtectionCause protectCause, ProtectionCause releaseCause, (int Start, int End) openedLater = default)
    {
        _protectedWhileDirty = _protectedWhileDirty & _cpuDirty;
        _summary?.Set(BaseAddress / BlockBytes, _cpuDirty.Any);
        var changed = _cpuDirty ^ _publishedCpuDirty;
        if (changed.Any)
        {
            _publishedCpuDirty = _cpuDirty;
            Interlocked.Increment(ref _cpuDirtyVersion);
            if (_summary is not null && (_cpuDirty & changed).Any)
            {
                StampDirtied(_cpuDirty & changed, _summary.NoteDirtied(BaseAddress / BlockBytes));
            }
        }

        var writable = _cpuDirty & ~_protectedWhileDirty;
        if (_hasPrearmCandidates) _prearmCandidates &= writable;
        if (_prearmed.Any)
        {
            // A fault beat the upload. Leave those pages writable on subsequent passes.
            var faulted = _prearmed & writable;
            if (faulted.Any)
            {
                if (_prearmExcluded.None) _prearmExcludedSince = System.Diagnostics.Stopwatch.GetTimestamp();
                _prearmExcluded |= faulted;
            }
            _prearmed &= _protectedWhileDirty;
        }
        var protect = _writable & ~writable;
        var release = writable & ~_writable;
        PageGuard.Opening opening = default;
        if (openedLater.End != 0 && release.Any)
        {
            opening = _pages.BeginOpening(BaseAddress, openedLater.Start, openedLater.End, !_readable.Get(openedLater.Start), releaseCause);
            _readable.Set(openedLater.Start);
            release = default;
        }

        _writable = writable;
        if (protect.Any)
        {
            _pages.AddWatchMask(BaseAddress, protect, blockReads: false, protectCause);
        }

        if (release.Any)
        {
            _pages.RemoveWatchMask(BaseAddress, release, blockReads: false, releaseCause);
            // The read watch of a page that was given back keeps stores out as well.
            Open(release & ~_readable);
        }

        return opening;
    }

    private void Open(in PageMask pages)
    {
        if (pages.None) return;
        _readable = _readable ^ pages;
        _pages.RemoveWatchMask(BaseAddress, pages, blockReads: true);
    }

    private void UpdateGpuProtection(int start, int end)
    {
        Open(new PageMask(~_gpuDirty & ~_readable, start, end));
        if ((_readable & _gpuDirty).None)
        {
            return;
        }

        if (_owner is { DefersGpuWriteProtection: true } owner)
        {
            if (!_gpuProtectionQueued)
            {
                _gpuProtectionQueued = true;
                owner.QueueGpuProtection(this);
            }

            return;
        }

        ApplyGpuProtection();
    }

    public void ApplyGpuProtection()
    {
        _gpuProtectionQueued = false;
        var block = _readable & _gpuDirty;
        if (block.None)
        {
            return;
        }

        _readable = _readable ^ block;
        _pages.AddWatchMask(BaseAddress, block, blockReads: true);
    }

    // Diagnostic: the tracker's own watches on a page. Read without the region lock; it runs while the process is dying.
    internal string DescribePage(ulong address)
    {
        var page = (int)((address - BaseAddress) / PageBytes);
        return $"region 0x{BaseAddress:X16}: cpu_write_watch={!_writable.Get(page)} gpu_read_watch={!_readable.Get(page)} " +
            $"cpu_dirty={_cpuDirty.Get(page)} gpu_dirty={_gpuDirty.Get(page)}";
    }

    private (int Start, int End) GetPageRange(ulong address, ulong size)
    {
        if (size == 0 || address < BaseAddress || address >= BaseAddress + BlockBytes || size > BaseAddress + BlockBytes - address)
        {
            PageGuard.OnFatal("The requested range is outside the tracking region.");
            return (0, 0);
        }

        var offset = address - BaseAddress;
        return ((int)(offset / PageBytes), (int)((offset + size + PageBytes - 1) / PageBytes));
    }
}
