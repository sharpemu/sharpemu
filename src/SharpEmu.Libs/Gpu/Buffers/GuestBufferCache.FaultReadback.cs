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

    // Non-owning hints. Only the render thread changes entries or touches the transfer's storage.
    // The guest waits on an immutable timeline value, even if the staging slot has been recycled.
    private readonly PendingDownload?[] _sharedTransfers = new PendingDownload?[VulkanAsyncReadback.SlotCount];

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
        if (IsReleasedToCpu(address, size, isWrite, out _)) return true;

        var tracked = false;
        var landed = false;
        if (!_relay.TryRunOnGpuQueue(() =>
        {
            LandSharedTransfer(shared, readback, address, size, isWrite);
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

    private void ShareTransfer(PendingDownload pending, VulkanAsyncReadback readback)
    {
        pending.SharedQueue = readback;
        Volatile.Write(ref _sharedTransfers[pending.Ticket.Slot.Index], pending);
    }

    private void ForgetTransfer(PendingDownload pending)
    {
        if (pending.SharedQueue is null) return;
        ref var slot = ref _sharedTransfers[pending.Ticket.Slot.Index];
        if (ReferenceEquals(slot, pending)) Volatile.Write(ref slot, null);
    }

    private PendingDownload? FindSharedTransfer(ulong address, ulong size, VulkanAsyncReadback readback)
    {
        var firstPage = address & ~(TrackerLayout.PageBytes - 1);
        // A fault may be on clean bytes of a page protected for an adjacent writer.
        var lastPage = (address + size - 1) & ~(TrackerLayout.PageBytes - 1);
        foreach (ref var slot in _sharedTransfers.AsSpan())
        {
            var hint = Volatile.Read(ref slot);
            if (hint is null || !ReferenceEquals(hint.SharedQueue, readback) || address < hint.WindowBegin ||
                address >= hint.WindowEnd || size > hint.WindowEnd - address) continue;
            foreach (var copy in hint.Copies)
                if (copy.Address < lastPage + TrackerLayout.PageBytes && firstPage < copy.Address + copy.Size && HoldsEveryStoreSoFar(hint))
                    return hint;
        }
        return null;
    }

    private void LandSharedTransfer(PendingDownload hint, VulkanAsyncReadback readback, ulong address, ulong size, bool isWrite)
    {
        if (!ReferenceEquals(_sharedTransfers[hint.Ticket.Slot.Index], hint) ||
            !readback.TryAcquireReady(hint.Ticket.Value, out _))
            return;

        if (hint.FaultState == FaultReadbackState.Unowned)
        {
            // An eager transfer is still owned by the read-ahead list. Taking it by identity
            // prevents an intervening remap, demand or shutdown from handing us a recycled slot.
            var index = _eagerDownloads.FindIndex(entry => ReferenceEquals(entry, hint));
            if (index < 0 || MayLackStore(hint.Ticket.WaitTick, address, size)) return;
            _eagerDownloads.RemoveAt(index);
            ForgetTransfer(hint);
            if (!isWrite) NoteHotReadback(address, size, guestFault: true);
            _ = CompleteReadMemoryOnGpu(hint with { GuestAddress = address, Size = size,
                Source = SharpEmu.HLE.GuestMemory.GuestMemoryProfile.ReadbackSource.StoreDownload }, consumed: true);
        }
        else
        {
            _ = CompleteFaultReadback(hint);
        }
    }

    private void PumpFaultReadbacks()
    {
        if (_faultReadbacks.Count == 0 || AsyncReadback is not { } readback) return;
        var now = Stopwatch.GetTimestamp();
        if (now - _lastFaultReadbackPoll < EagerLandCheckTicks) return;
        _lastFaultReadbackPoll = now;

        if (!readback.TryAcquireReady(_faultReadbacks[0].Ticket.Value, out var completed)) return;
        while (_faultReadbacks.Count != 0 && _faultReadbacks[0].Ticket.Value <= completed)
            CompleteFaultReadback(_faultReadbacks[0]);
    }

    private bool CompleteFaultReadback(PendingDownload pending)
    {
        var state = pending.FaultState;
        if (state == FaultReadbackState.Unowned) return CompleteReadMemoryOnGpu(pending, consumed: true);
        if (state != FaultReadbackState.Pending) return state == FaultReadbackState.Landed;
        if (!pending.Eager) _faultReadbacks.Remove(pending);
        ForgetTransfer(pending);
        var landed = CompleteReadMemoryOnGpu(pending, consumed: true);
        pending.FaultState = landed ? FaultReadbackState.Landed : FaultReadbackState.Retry;
        return landed;
    }

    private void DrainFaultReadbacks()
    {
        if (AsyncReadback is not { } readback) return;
        foreach (var pending in _sharedTransfers)
        {
            if (pending?.FaultState != FaultReadbackState.Pending) continue;
            readback.Wait(pending.Ticket);
            CompleteFaultReadback(pending);
        }
    }
}
