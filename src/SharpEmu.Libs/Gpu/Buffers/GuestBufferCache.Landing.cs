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
        public volatile bool Copied;
    }

    // Entries change under _reportGate. A write on the render thread can also visit them without the gate.
    private readonly PendingDownload?[] _landings = new PendingDownload?[VulkanAsyncReadback.SlotCount];
    private int _landingCount;

    private void ReserveLanding(PendingDownload pending)
    {
        using var gate = _reportGate.EnterScope();
        var landing = pending.Landing = new Landing(pending.Copies.Count);
        GuestSpan[] asked = [new(pending.GuestAddress, pending.Size)];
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
            // and at most 64 KiB of memcpy, never Vulkan, tracker, shadow, mapping or relay waits.
            if (wait && overlaps) lock (pending.Ticket.Slot.CopyGate) { }
        }
    }

    private void CopyLanding(PendingDownload pending, VulkanAsyncReadback readback)
    {
        var landing = pending.Landing!;
        // Only guest threads take this lock. Joined faults can do the work for a descheduled reader.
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
            var length = Math.Min(range.End - address, 64 * 1024);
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
                slot.Staging!.Mapped.Slice((int)offset, (int)length).CopyTo(new Span<byte>((void*)target, (int)length));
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
