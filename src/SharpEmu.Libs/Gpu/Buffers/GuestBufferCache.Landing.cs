// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.Vulkan;

namespace SharpEmu.Libs.Gpu.Buffers;

public sealed unsafe partial class GuestBufferCache
{
    // A guest can write only the parts the render thread reserved. They stay GPU-dirty until publication.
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

    // Entries change under _reportGate. A write on the render thread can also visit them without the gate.
    private readonly PendingDownload?[] _landings = new PendingDownload?[VulkanAsyncReadback.SlotCount];
    private int _landingCount;

    // A read-ahead with fewer bytes is copied where its end is noticed: a hand-over costs more.
    internal const ulong HandedLandingBytes = 32 * 1024;
    private readonly LandingWorker _landingWorker = new();

    // The transfer of a read-ahead is through. Nobody waits for it, so the worker copies, and PumpFaultReadbacks publishes.
    // No fault joins it: it can be older than what has run by then. A reader comes to the queue as before, which ends it first (FinishHandedLandings).
    private bool TryHandOverLanding(PendingDownload pending, VulkanAsyncReadback readback)
    {
        var bytes = 0UL;
        foreach (var copy in pending.Copies) bytes += copy.Size;
        if (bytes < HandedLandingBytes) return false;
        pending.HandedOver = true;
        pending.FaultState = FaultReadbackState.Pending;
        ReserveLanding(pending, asked: []);
        _faultReadbacks.Add(pending);
        if (!_landingWorker.TryPost(() => CopyHandedLanding(pending, readback))) CopyLanding(pending, readback);
        return true;
    }

    private void CopyHandedLanding(PendingDownload pending, VulkanAsyncReadback readback)
    {
        try
        {
            CopyLanding(pending, readback);
        }
        catch (Exception)
        {
            // The device is lost: the render thread meets the same error, and the drain ends the landing.
        }
    }

    // For a reader on the GPU queue, which cannot join: the read-ahead over the range ends now. Not one that a reader took: its transfer can still run.
    private void FinishHandedLandings(ulong address, ulong size)
    {
        for (var index = _faultReadbacks.Count - 1; index >= 0; index--)
        {
            var pending = _faultReadbacks[index];
            if (!pending.HandedOver || address >= pending.WindowEnd || pending.WindowBegin >= address + size) continue;
            CopyLanding(pending, AsyncReadback!);
            CompleteFaultReadback(pending);
        }
    }

    private void ReserveLanding(PendingDownload pending) => ReserveLanding(pending, [new(pending.GuestAddress, pending.Size)]);

    private void ReserveLanding(PendingDownload pending, GuestSpan[] asked)
    {
        using var gate = _reportGate.EnterScope();
        var landing = pending.Landing = new Landing(pending.Copies.Count);
        for (var index = 0; index < pending.Copies.Count; index++)
        {
            var copy = pending.Copies[index];
            landing.Ranges[index] = IsPieceCurrent(pending, index)
                ? LandingRanges(copy.Address, copy.Size, pending.Ticket.WaitTick, asked)
                : [];
            foreach (var range in landing.Ranges[index]) WithdrawLandings(range.Address, range.Size);
        }
        Volatile.Write(ref _landings[pending.Ticket.Slot.Index], pending);
        _landingCount++;
    }

    private void WithdrawLandings(ulong address, ulong size, bool wait = true)
    {
        if (_landingCount == 0) return;
        foreach (var pending in _landings)
        {
            if (pending is null || address >= pending.WindowEnd || address + size <= pending.WindowBegin) continue;
            var landing = pending.Landing!;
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
