// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.GpuMemory;
using SharpEmu.HLE.GuestMemory;
using SharpEmu.Libs.Gpu.Vulkan;

namespace SharpEmu.Libs.Gpu.Buffers;

public sealed unsafe partial class GuestBufferCache
{
    // A guest can write only reserved bytes. They stay GPU-dirty until publication.
    // Any handoff of those bytes (including TryTakeUnstored on another guest thread) or write into their
    // backing first withdraws the piece. A new GPU writer alone needs no wait: its bytes are in the buffer,
    // and the old copy cannot publish against its tick. A later download withdraws the old one before writing.
    // A landing cannot write under a sweep helper. Its reservation keeps the pages GPU-dirty, so no sweep
    // can take them. A GPU write after a sweep must itself be submitted before its readback lands, and
    // submission ends the sweep copy first.
    private sealed class Landing(int count)
    {
        public readonly List<GuestSpan>[] Ranges = new List<GuestSpan>[count];
        public readonly bool[] Withdrawn = new bool[count];
        // The pages of each piece for the shadows (StoreDiffUploads.PrepareDownloaded).
        public readonly List<(ulong Page, byte[] Bytes)>[] Prepared = new List<(ulong Page, byte[] Bytes)>[count];
        public volatile bool Copied;
    }

    // _reportGate orders reservation, withdrawal and publication. A slot without a Landing is
    // an offer: the queue still owns the read-ahead until a guest replaces it under the gate.
    private readonly PendingDownload?[] _landings = new PendingDownload?[VulkanAsyncReadback.SlotCount];
    private volatile int _landingCount;
    private bool _stoppingLandings;
    private readonly LandingWorker _landingWorker = new();

    private void OfferReadAhead(PendingDownload pending)
    {
        using var gate = _reportGate.EnterScope();
        pending.Writes = pending.Copies[0].Buffer.GpuWrites;
        Volatile.Write(ref _landings[pending.Ticket.Slot.Index], pending);
        _landingCount++;
    }

    // False if a guest took this ticket (the slot may even have been reused).
    private bool ReclaimReadAhead(PendingDownload pending)
    {
        using var gate = _reportGate.EnterScope();
        ref var slot = ref _landings[pending.Ticket.Slot.Index];
        if (!ReferenceEquals(slot, pending)) return false;
        Volatile.Write(ref slot, null);
        _landingCount--;
        return true;
    }

    private PendingDownload? TryTakeOffQueue(ulong address, ulong size, bool write,
        GuestMemoryProfile.ReadbackSource source, VulkanAsyncReadback readback)
    {
        using var gate = _reportGate.EnterScope();
        if (_stoppingLandings || _beingBound.Count != 0 || !ReferenceEquals(AsyncReadback, readback)) return null;
        foreach (var offer in _landings)
        {
            if (offer is not { Landing: null, OfferWithdrawn: false } || address < offer.WindowBegin ||
                address >= offer.WindowEnd || size > offer.WindowEnd - address ||
                offer.Copies[0].Buffer.GpuWrites != offer.Writes || !HoldsEveryStoreSoFar(offer) ||
                MayLackStore(offer.Ticket.WaitTick, address, size)) continue;

            var taken = offer with { GuestAddress = address, Size = size, IsWrite = write, Source = source,
                FaultState = FaultReadbackState.Pending, SharedQueue = readback };
            ReserveLanding(taken);
            _landingCount--; // Replaced the offer without a gap for a writer.
            _landingNotes.Enqueue(() => NoteHotReadback(address, size, !write));
            return taken;
        }
        // Announce before sampling GPU claims. Either we see a claim already in progress,
        // or its withdrawal sees a landing and comes through this gate.
        _landingCount++;
        Thread.MemoryBarrier();
        try
        {
            return TryStartSubmittedWindow(address, size, write, source, readback);
        }
        finally
        {
            _landingCount--;
        }
    }

    // A submitted whole-buffer tick bounds every piece. Do not read the queue's mutable
    // tick maps or hand off a submission here. A generation change costs a retry.
    private PendingDownload? TryStartSubmittedWindow(ulong address, ulong size, bool write,
        GuestMemoryProfile.ReadbackSource source, VulkanAsyncReadback readback)
    {
        if (_registry.OwnerAt(address) is not { } buffer || !buffer.IsInBounds(address, size)) return null;
        var writes = buffer.GpuWrites;
        var writer = buffer.LastGpuWriteTick;
        if (writer == 0 || writer > _scheduler.Timeline.LastSubmittedTick) return null;

        var begin = Math.Max(address & ~(ReadbackWindowBytes - 1), buffer.RangeBegin);
        var end = Math.Min(Math.Max(begin + ReadbackWindowBytes, address + size), buffer.RangeEnd);
        if (end - begin > AsyncReadbackLimit || _managedWrites.MayHaveGpuClaim(begin, end - begin)) return null;
        foreach (var other in _landings)
            if (other is not null && other.WindowBegin < end && begin < other.WindowEnd) return null;
        foreach (var report in _reports)
            if (report.Range.Address < end && begin < report.Range.End) return null;

        var tick = Math.Max(writer, _scheduler.CompletedTick);
        List<DownloadPiece> copies;
        _gpuModifiedGate.EnterReadLock();
        try
        {
            copies = CollectReadbackWindow(buffer, address, size, out begin, out end);
        }
        finally
        {
            _gpuModifiedGate.ExitReadLock();
        }
        if (copies.Count == 0) return null;
        var pieces = new ReadbackPiece[copies.Count];
        for (var index = 0; index < copies.Count; index++)
            pieces[index] = new ReadbackPiece(buffer, copies[index].SourceOffset, copies[index].Size);

        if (!readback.TryBeginSubmitted(pieces, tick, writes, out var ticket)) return null;
        Interlocked.Increment(ref ReadbacksStarted);
        foreach (var copy in copies) copy.Buffer.RetainForeignRead();
        var pending = new PendingDownload
        {
            Ticket = ticket!, Copies = copies, WriteTicks = [writer], Writes = writes, SubmittedWindow = true,
            WindowBegin = begin, WindowEnd = end, GuestAddress = address, Size = size, IsWrite = write,
            Source = source, Started = System.Diagnostics.Stopwatch.GetTimestamp(),
            FaultState = FaultReadbackState.Pending, SharedQueue = readback,
        };
        ReserveLanding(pending);
        _landingNotes.Enqueue(() =>
        {
            if (!buffer.IsMapped) buffer.NoteReadback();
            NoteHotReadback(address, size, !write);
        });
        return pending;
    }

    // Only the queue, after IsComplete, can put a transfer in the worker's hands.
    private void HandOverLanding(PendingDownload pending, VulkanAsyncReadback readback)
    {
        pending.HandedOver = true;
        pending.FaultState = FaultReadbackState.Pending;
        ReserveLanding(pending, asked: []);
        _faultReadbacks.Add(pending);
        if (!Array.Exists(pending.Landing!.Ranges, static spans => spans.Count != 0))
        {
            CompleteFaultReadback(pending);
            return;
        }
        if (!_landingWorker.TryPost(() => CopyHandedLanding(pending, readback))) CopyHandedLanding(pending, readback);
    }

    private void CopyHandedLanding(PendingDownload pending, VulkanAsyncReadback readback)
    {
        try
        {
            CopyLanding(pending, readback);
            TryPublishLanding(pending);
        }
        catch (Exception error)
        {
            pending.Failure = error;
        }
    }

    private void FinishHandedLandings(ulong address, ulong size)
    {
        for (var index = _faultReadbacks.Count - 1; index >= 0; index--)
        {
            var pending = _faultReadbacks[index];
            if (address >= pending.WindowEnd || pending.WindowBegin >= address + size) continue;
            CopyLanding(pending, AsyncReadback!);
            CompleteFaultReadback(pending);
        }
    }

    private void ReserveLanding(PendingDownload pending) => ReserveLanding(pending, [new(pending.GuestAddress, pending.Size)]);

    private void ReserveLanding(PendingDownload pending, GuestSpan[] asked)
    {
        using var gate = _reportGate.EnterScope();
        var landing = pending.Landing = new Landing(pending.Copies.Count);
        // Each window belongs to one retained buffer. An offer was checked at start and
        // has seen neither a write nor a handoff. Only the queue reads the mutable tick maps.
        if (_relay.IsGpuQueueThread) pending.Writes = pending.Copies[0].Buffer.GpuWrites;
        for (var index = 0; index < pending.Copies.Count; index++)
        {
            var copy = pending.Copies[index];
            landing.Ranges[index] = !_relay.IsGpuQueueThread || IsPieceCurrent(pending, index)
                ? LandingRanges(copy.Address, copy.Size, pending.Ticket.WaitTick, asked)
                : [];
            foreach (var range in landing.Ranges[index]) WithdrawLandings(range.Address, range.Size);
        }
        Volatile.Write(ref _landings[pending.Ticket.Slot.Index], pending);
        _landingCount++;
    }

    private void WithdrawWriterPages(ulong address, ulong size)
    {
        if (_landingCount == 0) return;
        const ulong mask = TrackerLayout.PageBytes - 1;
        var first = address & ~mask;
        WithdrawLandings(first, ((address + size + mask) & ~mask) - first, wait: false);
    }

    private void WithdrawLandings(ulong address, ulong size, bool wait = true)
    {
        if (_landingCount == 0) return;
        using var gate = _reportGate.EnterScope();
        foreach (var pending in _landings)
        {
            if (pending is null || (!pending.ShaderWords && (address >= pending.WindowEnd || address + size <= pending.WindowBegin))) continue;
            if (pending.Landing is not { } landing)
            {
                pending.OfferWithdrawn = true;
                continue;
            }
            var overlaps = false;
            for (var index = 0; index < pending.Copies.Count; index++)
            {
                var copy = pending.Copies[index];
                if (address >= copy.Address + copy.Size || copy.Address >= address + size) continue;
                Volatile.Write(ref landing.Withdrawn[index], true);
                overlaps = true;
            }

            // Only the current chunk can be in flight. CopyGate covers a nonblocking alias lookup
            // and at most 64 KiB of memcpy, for the shadows once more, never Vulkan, tracker, mapping or relay waits.
            if (wait && overlaps) lock (pending.Ticket.Slot.CopyGate) { }
        }
    }

    private void CopyLanding(PendingDownload pending, VulkanAsyncReadback readback)
    {
        BeforeImageBackingWrite();
        var landing = pending.Landing!;
        // Guest threads and the landing worker take this lock. Joined faults can do the work for a descheduled reader. The render
        // thread takes it only for a range it reads itself, where the copy is the rest of a download it needs.
        lock (landing)
        {
            if (landing.Copied || !readback.TryAcquireCopy(pending.Ticket)) return;
            for (var index = 0; index < pending.Copies.Count; index++)
            {
                foreach (var range in landing.Ranges[index])
                {
                    if (!CopyRange(pending, index, range))
                    {
                        // An alias can be unavailable during a mapping change. Leave the piece dirty
                        // for a retry, ultimately through the ordinary synchronous backing path.
                        Volatile.Write(ref landing.Withdrawn[index], true);
                        break;
                    }
                }
            }
            landing.Copied = true;
        }
    }

    private bool CopyRange(PendingDownload pending, int index, GuestSpan range)
    {
        var ticket = pending.Ticket;
        var slot = ticket.Slot;
        var address = range.Address;
        while (address < range.End)
        {
            // Whole pages from the second chunk on.
            var length = Math.Min(range.End - address, 64 * 1024 - address % TrackerLayout.PageBytes);
            if (!_backing.TryEnterBackingAliasAccess(out var lease)) return false;
            try
            {
                using var gate = slot.CopyGate.EnterScope();
                if (!ReferenceEquals(slot.Current, ticket) || Volatile.Read(ref pending.Landing!.Withdrawn[index])) return false;
                if (!_backing.TryResolveBackingAlias(address, length, out var target))
                {
                    // Adjacent views need not be adjacent in the backing.
                    length = Math.Min(length, TrackerLayout.PageBytes - address % TrackerLayout.PageBytes);
                    if (!_backing.TryResolveBackingAlias(address, length, out target)) return false;
                }
                var offset = ticket.Offsets[index] + (address - pending.Copies[index].Address);
                var bytes = slot.Staging!.Mapped.Slice((int)offset, (int)length);
                bytes.CopyTo(new Span<byte>((void*)target, (int)length));
                _storeDiff.PrepareDownloaded(address, bytes, pending.Landing.Prepared[index] ??= []);
            }
            finally
            {
                _backing.ExitBackingAliasAccess(lease);
            }
            address += length;
        }
        return true;
    }
}
