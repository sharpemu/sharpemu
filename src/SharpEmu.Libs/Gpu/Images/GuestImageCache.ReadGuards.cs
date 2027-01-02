// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.Scheduling;

namespace SharpEmu.Libs.Gpu.Images;

// Guest reads of the linear images the GPU wrote. A label behind a write is stored as soon as the write is recorded, so until
// the image's readback lands its pages stop the guest's reads, as the buffer cache stops reads of the buffer pages the GPU wrote.
public sealed partial class GuestImageCache
{
    // The closed pages over the bytes of an image. An image that takes over the contents of another takes its guard too.
    internal sealed class ReadGuard(CachedImage owner)
    {
        public readonly GuestSpan Bytes = owner.Description.Data;
        public CachedImage? Owner = owner;
        public ulong Begin;
        public ulong End;

        // The newest write, the write that the last queued readback carries, and the one that has landed, as GpuWriteSequence.
        public long Written;
        public long Queued;
        public long Landed;
        public ulong QueuedTick;

        public bool Closed => Begin < End;
    }

    private const ulong PageMask = TrackerLayout.PageBytes - 1;

    // Guards the fields of every guard. The thread that lands a readback takes it, so nothing waits for the GPU under it.
    private readonly object _readGuardGate = new();
    private ReadGuard[] _closedReads = [];

    // Caller holds the lock. A label behind the write that is being prepared is stored later, on this thread.
    private void CloseReads(CachedImage image)
    {
        ref readonly var data = ref image.Description.Data;
        if (!_readbackLinearImages || image.DepthOwner.IsValid || !MayReadOnCpu(image) || ImageDescription.IsEmptyRange(data) ||
            HostLayoutTargets.Holds(data.Address))
        {
            return;
        }

        lock (_readGuardGate)
        {
            var guard = image.ReadGuard ??= new ReadGuard(image);
            guard.Written = image.GpuWriteSequence;
            var (begin, end) = (data.Address & ~PageMask, (data.End + PageMask) & ~PageMask);
            if (!guard.Closed)
            {
                _pages.AddWatch(begin, end - begin, blockReads: true);
                _closedReads = [.. _closedReads, guard];
            }
            else
            {
                if (begin < guard.Begin) _pages.AddWatch(begin, guard.Begin - begin, blockReads: true);
                if (guard.End < end) _pages.AddWatch(guard.End, end - guard.End, blockReads: true);
            }

            (guard.Begin, guard.End) = (begin, end);
        }
    }

    // Caller holds the gate. Opens the pages at an end of the guard; pages in its middle open all of it.
    private void OpenReads(ReadGuard guard, ulong begin = 0, ulong end = ulong.MaxValue)
    {
        var (from, to) = (guard.Begin, guard.End);
        if (begin >= to || end <= from) return;
        if (begin > from && end >= to) guard.End = from = begin;
        else if (begin <= from && end < to) guard.Begin = to = end;
        else guard.Begin = guard.End = 0;
        if (from < to) _pages.RemoveWatch(from, to - from, blockReads: true);
        if (!guard.Closed)
        {
            // Nobody waits any more for a write so far, also when the pages close for a later one before the waiting thread has run on.
            guard.Landed = guard.Written;
            _closedReads = Array.FindAll(_closedReads, closed => closed != guard);
        }

        Monitor.PulseAll(_readGuardGate);
    }

    // The bytes a replacement has are the ones the readback of the replaced image carries.
    private void HandOverReads(CachedImage from, CachedImage to)
    {
        lock (_readGuardGate)
        {
            if (from.ReadGuard is not { } guard) return;
            if (to.ReadGuard is { } older) OpenReads(older);
            guard.Owner = to;
            (from.ReadGuard, to.ReadGuard) = (null, guard);
        }
    }

    // Caller holds the lock. A readback under way opens the pages when it lands. Contents that went to a buffer have its read watch.
    private void DropReads(CachedImage image)
    {
        if (image.ReadGuard is not { } guard) return;
        image.ReadGuard = null;
        if (guard.Closed) _bufferCache.ApplyPendingGpuProtections();
        lock (_readGuardGate)
        {
            guard.Owner = null;
            if (guard.Queued < guard.Written || guard.Landed >= guard.Written) OpenReads(guard);
        }
    }

    private void OpenAllReads()
    {
        lock (_readGuardGate)
        {
            foreach (var guard in _closedReads) OpenReads(guard);
        }
    }

    // Caller holds the lock and queues the readback for the current tick.
    private ReadGuard? NoteReadsQueued(CachedImage image)
    {
        lock (_readGuardGate)
        {
            if (image.ReadGuard is not { } guard) return null;
            guard.Queued = image.GpuWriteSequence;
            guard.QueuedTick = _scheduler.CurrentTick;
            return guard;
        }
    }

    // A write recorded since the readback was queued keeps the pages closed.
    private void NoteReadsLanded(ReadGuard guard, long write)
    {
        lock (_readGuardGate)
        {
            guard.Landed = Math.Max(guard.Landed, write);
            if (guard.Closed && guard.Written <= write) OpenReads(guard);
            else Monitor.PulseAll(_readGuardGate);
        }
    }

    private static ReadGuard? FindClosedReads(ReadGuard[] guards, ulong address, ulong size)
    {
        foreach (var guard in guards)
        {
            if (address < guard.End && guard.Begin < address + size) return guard;
        }

        return null;
    }

    // For the emulator's own stores: a store of the guest finds the pages open (GuestGpuMemory.TryResolveFault). It opens the pages it goes to and waits
    // for nothing: a readback that lands later leaves the stored pages alone.
    private bool OpenReadsForStore(ulong address, ulong size)
    {
        if (FindClosedReads(Volatile.Read(ref _closedReads), address, size) is null) return false;
        lock (_readGuardGate)
        {
            foreach (var guard in _closedReads) OpenReads(guard, address & ~PageMask, (address + size + PageMask) & ~PageMask);
        }

        return true;
    }

    // A guest read of a closed page. Returns once the bytes of the newest write recorded so far are in guest memory, also for other data on a page the
    // image shares: the page opens for the image's bytes, too.
    bool IGuestImageStore.LandForCpuRead(ulong address, ulong size)
    {
        var handled = false;
        while (FindClosedReads(Volatile.Read(ref _closedReads), address, size) is { } guard)
        {
            handled = true;
            AwaitLanding(guard);
        }

        // The page may be closing on the GPU thread right now, or have opened for another reader since the fault. The access is tried again, as over the
        // regions of the buffer cache.
        return handled || (_pageOwners.Find(address >> ImagePageOwnerTable.PageBits) is { IsEmpty: false } && _backing.IsBackedRange(address, size));
    }

    private void AwaitLanding(ReadGuard guard)
    {
        if (!_bufferCache.Relay.IsGpuQueueThread && SubmissionScheduler.InDeferredOperation)
        {
            throw SubmissionScheduler.Fatal($"unsupported image readback from an asynchronous GPU completion, addr=0x{guard.Bytes.Address:X16} size=0x{guard.Bytes.Size:X}");
        }

        long wanted;
        bool onItsWay;
        lock (_readGuardGate)
        {
            wanted = guard.Written;
            onItsWay = guard.Queued >= wanted && guard.QueuedTick <= _scheduler.HandedOffTick;
        }

        if (!onItsWay && !_bufferCache.Relay.TryRunOnGpuQueue(() => QueueLanding(guard)))
        {
            // The renderer shuts down and lands nothing any more.
            lock (_readGuardGate) OpenReads(guard);
        }

        lock (_readGuardGate)
        {
            while (guard.Closed && guard.Landed < wanted) Monitor.Wait(_readGuardGate);
        }
    }

    // On the GPU queue: queues the readback of the newest write unless one is queued, and submits it.
    private void QueueLanding(ReadGuard guard)
    {
        using (var held = _lock.Hold())
        {
            if (guard.Closed && guard.Queued < guard.Written)
            {
                if (_scheduler.Active && guard.Owner is { Registered: true } image && TryPublishScheduledReadback(image.RegistrationSlot, out _))
                {
                    _scheduledReadbacks.Remove(image.RegistrationSlot);
                    // The guest reads this image, so its next writes are read back without being asked for.
                    image.ReadbackUntilFrame = _collectionTick + CpuReadbackFrames;
                }
                else
                {
                    // The bytes are a buffer's by now, whose own watch stops the read, or they cannot be read back.
                    _bufferCache.ApplyPendingGpuProtections();
                    lock (_readGuardGate) OpenReads(guard);
                    return;
                }
            }
        }

        _scheduler.HandOff(guard.QueuedTick);
    }
}
