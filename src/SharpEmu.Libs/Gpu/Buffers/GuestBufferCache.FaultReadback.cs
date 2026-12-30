// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Diagnostics;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.Vulkan;

namespace SharpEmu.Libs.Gpu.Buffers;

public sealed partial class GuestBufferCache
{
    private enum FaultReadbackState { Unowned, Pending, Landed, Retry }

    private readonly List<PendingDownload> _faultReadbacks = [];
    private long _lastFaultWriterProbe, _lastFaultReadbackPoll;

    // A lone hot writer can already be done before the next main-queue completion sample.
    // An idle copy queue and a successful zero-time semaphore wait keep read-ahead nonblocking.
    private void TryStartSubmittedFaultWindow(VulkanAsyncReadback readback, ulong completed)
    {
        var entries = _eagerCandidates.GetEnumerator();
        if (!entries.MoveNext()) return;
        var key = entries.Current;
        if (!_eagerWaitTicks.TryGetValue(key, out var writer) || writer <= completed ||
            writer > _scheduler.Timeline.LastSubmittedTick || !_hotWindows.TryGetValue(key, out var hot) ||
            hot.LastGuestFault < 0 || _batchSerial - hot.LastGuestFault > HotWindowLifetime || _batchSerial < hot.MutedUntil)
            return;
        var now = Stopwatch.GetTimestamp();
        if (now - _lastFaultWriterProbe < EagerLandCheckTicks) return;
        _lastFaultWriterProbe = now;
        if (!readback.TryAcquireHostRead(writer, wait: false) || StartEagerReadback(hot, writer) != EagerStart.Started) return;
        _eagerCandidates.Remove(key);
        _eagerWaitTicks.Remove(key);
        _submitWriterTick = _nextEagerTick = ulong.MaxValue;
        _submitExpiry = long.MaxValue;
    }

    // Whether the copy of a transfer under way serves another thread of the guest like one that starts now: a thread can know of every store that has run,
    // and one through an address may not have been told of yet.
    private bool HoldsEveryStoreSoFar(PendingDownload shared)
    {
        var completed = _scheduler.CompletedTick;
        return completed <= shared.Ticket.WaitTick || _faults.HasPublishedWrites(completed);
    }

    // Null when the transfer did not make the access possible, and the caller has to start its own.
    private bool? TryJoinFaultTransfer(PendingDownload shared, ulong address, ulong size, bool isWrite, VulkanAsyncReadback readback)
    {
        lock (shared.Joined) shared.Joined.Add(new GuestSpan(address, size));
        readback.Wait(shared.Ticket);
        CopyLanding(shared, readback);
        if (IsReleasedToCpu(address, size, isWrite, out _)) return true;

        var tracked = false;
        var landed = false;
        if (!_relay.TryRunOnGpuQueue(() =>
        {
            CompleteFaultReadback(shared);
            landed = IsReleasedToCpu(address, size, isWrite, out tracked);
        })) return AwaitShutdown();
        // A region removed meanwhile leaves the fault to the ordinary path, which retries the access.
        if (!tracked) return null;
        return landed ? true : null;
    }

    // Whether the GPU owns none of the pages any more. A write takes them for the CPU under the same region locks.
    private bool IsReleasedToCpu(ulong address, ulong size, bool isWrite, out bool tracked)
    {
        if (isWrite)
        {
            tracked = _tracker.InvalidateRegion(address, size, out var gpuOwned, storeFollows: true);
            return tracked && !gpuOwned;
        }

        tracked = _tracker.HasRegion(address, size);
        return tracked && !_tracker.HasGpuDirtyPages(address, size);
    }

    // Only reserved tickets are shared. A read-ahead joins this set when a guest takes it or when it is handed over to land.
    private PendingDownload? FindSharedTransfer(ulong address, ulong size, VulkanAsyncReadback readback)
    {
        var firstPage = address & ~(TrackerLayout.PageBytes - 1);
        // A fault may be on clean bytes of a page protected for an adjacent writer.
        var lastPage = (address + size - 1) & ~(TrackerLayout.PageBytes - 1);
        foreach (ref var slot in _landings.AsSpan())
        {
            var hint = Volatile.Read(ref slot);
            if (hint is null || !ReferenceEquals(hint.SharedQueue, readback) || address < hint.WindowBegin ||
                address >= hint.WindowEnd || size > hint.WindowEnd - address) continue;
            if (hint.HandedOver && MayLackStore(hint.Ticket.WaitTick, address, size)) continue;
            foreach (var copy in hint.Copies)
                if (copy.Address < lastPage + TrackerLayout.PageBytes && firstPage < copy.Address + copy.Size && HoldsEveryStoreSoFar(hint))
                    return hint;
        }
        return null;
    }

    private void PumpFaultReadbacks()
    {
        if (_faultReadbacks.Count == 0 || AsyncReadback is null) return;
        var now = Stopwatch.GetTimestamp();
        if (now - _lastFaultReadbackPoll < EagerLandCheckTicks) return;
        _lastFaultReadbackPoll = now;

        for (var index = _faultReadbacks.Count - 1; index >= 0; index--)
        {
            var pending = _faultReadbacks[index];
            if (!pending.Landing!.Copied) continue;
            CompleteFaultReadback(pending);
            // Its window may have a newer writer by now.
            if (pending.Eager) _nextEagerTick = 0;
        }
    }

    private bool CompleteFaultReadback(PendingDownload pending)
    {
        var state = pending.FaultState;
        if (state != FaultReadbackState.Pending) return state == FaultReadbackState.Landed;
        _faultReadbacks.Remove(pending);
        var landed = CompleteReadMemoryOnGpu(pending, consumed: !pending.HandedOver);
        pending.FaultState = landed ? FaultReadbackState.Landed : FaultReadbackState.Retry;
        return landed;
    }

    private void DrainFaultReadbacks()
    {
        if (AsyncReadback is not { } readback) return;
        foreach (var pending in _landings)
        {
            if (pending?.FaultState != FaultReadbackState.Pending) continue;
            if (!pending.Landing!.Copied) WithdrawLandings(pending.WindowBegin, pending.WindowEnd - pending.WindowBegin);
            readback.Wait(pending.Ticket);
            CompleteFaultReadback(pending);
        }
    }
}
