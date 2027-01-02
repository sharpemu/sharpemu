// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.VideoOut;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Scheduling;
using Silk.NET.Vulkan;
using VkSemaphore = Silk.NET.Vulkan.Semaphore;

namespace SharpEmu.Libs.Gpu.Vulkan;

public readonly record struct ReadbackPiece(GpuBuffer Source, ulong SourceOffset, ulong Size);

// Copies GPU-written buffer ranges back to the host on a second queue. The copy waits
// on the main queue's timeline for the tick that last wrote the sources only, so a
// guest read of one GPU-produced value no longer waits behind every later draw that
// is still queued on the main queue (a readback there has to go to the queue's tail).
internal sealed unsafe class VulkanAsyncReadback : IDisposable
{
    private const ulong Alignment = 16;
    internal const int SlotCount = 32;

    private readonly GpuDeviceInfo _device;
    private readonly SubmissionScheduler _scheduler;
    private readonly Queue _queue;
    private readonly CommandPool _pool;
    private readonly Slot[] _slots;
    private readonly VkSemaphore _timeline;
    private readonly object _gate = new();
    private readonly object _queueGate;
    private readonly Dictionary<object, List<SourceRead>> _sourceReads = new(ReferenceEqualityComparer.Instance);
    private volatile bool _hasSourceReads;
    private ulong _writeWaitValue;
    private PipelineStageFlags _writeWaitStages;
    private ulong _lastWriteWaitTick;
    private SubmissionSignals _signals;
    private int _waiters;
    private bool _disposed;

    // A worker submits read-aheads and shader merges. Demand copies have a waiter of their own.
    private int _batchDepth;
    private bool _sending;

    // The command pool and timeline order belong to the submitter. Never acquire this inside _gate:
    // reservations and write tracking must be able to proceed while the driver holds a submit.
    private readonly object _submitGate = new();
    private readonly List<Ticket> _pendingSubmits = new();
    private Exception? _submitFailure;

    // A deferred ticket may already be visible when its submit fails. Never reuse
    // its value or let a later signal make the failed copy appear complete.
    internal struct SubmissionSignals
    {
        private Result _failure;
        public ulong Accepted { get; private set; }
        public readonly bool Failed => _failure != Result.Success;

        public void ThrowIfFailed() => Require(_failure, "vkQueueSubmit2(readback)");

        public ulong Next(int pending)
        {
            ThrowIfFailed();
            return Accepted + (ulong)pending + 1;
        }

        public void Submitted(Result result, ulong last, bool batch = false)
        {
            _failure = result;
            Require(result, batch ? "vkQueueSubmit2(readback batch)" : "vkQueueSubmit2(readback)");
            Accepted = last;
        }

        public void ThrowIfRejected(ulong ticket)
        {
            if (ticket > Accepted) ThrowIfFailed();
        }
    }

    public void BeginBatch()
    {
        lock (_gate)
        {
            _batchDepth++;
        }
    }

    public void EndBatch()
    {
        lock (_gate)
        {
            _batchDepth--;
            SendPendingLocked();
        }
    }

    private void SendPendingLocked()
    {
        if (_batchDepth != 0 || _sending || _pendingSubmits.Count == 0) return;
        _sending = true;
        ThreadPool.UnsafeQueueUserWorkItem(static readback => readback.SendPending(), this, preferLocal: false);
    }

    private void SendPending()
    {
        _scheduler.WaitForSubmissionTurn();
        lock (_gate)
        {
            _sending = false;
            if (_disposed || _batchDepth != 0) return;
        }

        try
        {
            Submit();
        }
        catch (Exception) when (_submitFailure is not null)
        {
            // Whoever asks for one of the copies gets the failure.
        }
    }

    // The first waiter records the pending copies in reservation order. A write that needs their
    // semaphore or a batch of read-aheads can get here first. No guest memory is touched here.
    private void Submit()
    {
        lock (_submitGate)
        {
            Ticket[] pending;
            lock (_gate)
            {
                if (_pendingSubmits.Count == 0) return;
                pending = [.. _pendingSubmits];
            }

            try
            {
                foreach (var ticket in pending)
                {
                    _scheduler.WaitForHandedOffSubmissions(ticket.WaitTick);
                    Record(ticket);
                }

                var result = SubmitRecorded(pending);
                lock (_gate)
                {
                    // Reservations made while recording counted these values as pending.
                    _signals.Submitted(result, pending[^1].Value, batch: pending.Length > 1);
                    _pendingSubmits.RemoveRange(0, pending.Length);
                }
            }
            catch (Exception error)
            {
                lock (_gate)
                {
                    _submitFailure = error;
                    _pendingSubmits.Clear();
                    Monitor.PulseAll(_gate);
                }
                throw;
            }
        }
    }

    private void EnsureSubmitted(ulong value)
    {
        // A write waiting for an earlier copy need not submit unrelated demand reads.
        lock (_gate)
            if (value <= _signals.Accepted) return;
        Submit();
        lock (_gate) CheckSubmission(value);
    }

    private void CheckSubmission(ulong value)
    {
        if (value > _signals.Accepted && _submitFailure is { } error) throw error;
        _signals.ThrowIfRejected(value);
    }

    private Result SubmitRecorded(Ticket[] pending)
    {
        var count = pending.Length;
        if (count > 1 && TrySubmitReadyBatch(pending, out var folded)) return folded;

        var waits = stackalloc SemaphoreSubmitInfo[count];
        var signals = stackalloc SemaphoreSubmitInfo[count];
        var commands = stackalloc CommandBufferSubmitInfo[count];
        var submits = stackalloc SubmitInfo2[count];
        for (var index = 0; index < count; index++)
        {
            var ticket = pending[index];
            var (command, waitTick, signal) = (ticket.Slot.Command, ticket.WaitTick, ticket.Value);
            waits[index] = new SemaphoreSubmitInfo
            {
                SType = StructureType.SemaphoreSubmitInfo,
                Semaphore = new VkSemaphore(_scheduler.Timeline.Handle),
                Value = waitTick,
                StageMask = PipelineStageFlags2.AllCommandsBit,
            };
            signals[index] = new SemaphoreSubmitInfo
            {
                SType = StructureType.SemaphoreSubmitInfo,
                Semaphore = _timeline,
                Value = signal,
                StageMask = PipelineStageFlags2.AllCommandsBit,
            };
            commands[index] = new CommandBufferSubmitInfo
            {
                SType = StructureType.CommandBufferSubmitInfo,
                CommandBuffer = command,
                DeviceMask = 1,
            };
            submits[index] = new SubmitInfo2
            {
                SType = StructureType.SubmitInfo2,
                WaitSemaphoreInfoCount = waitTick == 0 ? 0u : 1u,
                PWaitSemaphoreInfos = &waits[index],
                CommandBufferInfoCount = 1,
                PCommandBufferInfos = &commands[index],
                SignalSemaphoreInfoCount = 1,
                PSignalSemaphoreInfos = &signals[index],
            };
        }

        lock (_queueGate) return _device.Vk.QueueSubmit2(_queue, (uint)count, submits, default);
    }

    // Each copy owns a different slot. Once all writers have finished, a single wait on the
    // greatest writer and a signal after every host barrier cover all intermediate tickets.
    private bool TrySubmitReadyBatch(Ticket[] pending, out Result result)
    {
        result = Result.Success;
        var count = pending.Length;
        var latest = 0UL;
        var commands = stackalloc CommandBufferSubmitInfo[count];
        for (var i = 0; i < count; i++)
        {
            var (command, tick) = (pending[i].Slot.Command, pending[i].WaitTick);
            latest = Math.Max(latest, tick);
            commands[i] = new CommandBufferSubmitInfo
            {
                SType = StructureType.CommandBufferSubmitInfo,
                CommandBuffer = command,
                DeviceMask = 1,
            };
        }
        if (latest > _scheduler.CompletedTick) return false;

        var wait = new SemaphoreSubmitInfo
        {
            SType = StructureType.SemaphoreSubmitInfo,
            Semaphore = new VkSemaphore(_scheduler.Timeline.Handle),
            Value = latest,
            StageMask = PipelineStageFlags2.AllCommandsBit,
        };
        var signal = wait;
        signal.Semaphore = _timeline;
        signal.Value = pending[^1].Value;
        var folded = new SubmitInfo2
        {
            SType = StructureType.SubmitInfo2,
            WaitSemaphoreInfoCount = latest == 0 ? 0u : 1u,
            PWaitSemaphoreInfos = &wait,
            CommandBufferInfoCount = (uint)count,
            PCommandBufferInfos = commands,
            SignalSemaphoreInfoCount = 1,
            PSignalSemaphoreInfos = &signal,
        };

        lock (_queueGate) result = _device.Vk.QueueSubmit2(_queue, 1, &folded, default);
        return true;
    }

    internal sealed class Slot(CommandBuffer command, int index)
    {
        public readonly int Index = index;
        public readonly CommandBuffer Command = command;
        public GpuBuffer? Staging;
        // A cache landing uses the mapped bytes only under this gate, after checking Current.
        // Releasing the slot therefore waits at most for one short copy, even during shutdown.
        public readonly Lock CopyGate = new();
        public Ticket? Current;
        public bool Busy => Current is not null;
        public long LastUse;
    }

    private readonly record struct SourceRead(ulong Begin, ulong End, ulong Value);

    internal sealed class Ticket(Slot slot, ulong value, ulong waitTick, ReadbackPiece[] pieces, ulong[] offsets, ulong[] sizes)
    {
        public Slot Slot { get; } = slot;
        public ulong Value { get; } = value;
        // The copies hold every store of the main queue up to this tick.
        public ulong WaitTick { get; } = waitTick;
        public ReadbackPiece[] Pieces { get; } = pieces;
        public ulong[] Offsets { get; } = offsets;
        public ulong[] Sizes { get; } = sizes;
        public bool Acquired;
    }

    internal object QueueGate => _queueGate;

    // queueGate: for a queue that others submit to as well.
    public VulkanAsyncReadback(GpuDeviceInfo device, SubmissionScheduler scheduler, Queue queue, uint queueFamilyIndex, object? queueGate = null)
    {
        _device = device;
        _scheduler = scheduler;
        _queue = queue;
        _queueGate = queueGate ?? new object();
        var vk = device.Vk;
        var poolInfo = new CommandPoolCreateInfo
        {
            SType = StructureType.CommandPoolCreateInfo,
            QueueFamilyIndex = queueFamilyIndex,
            Flags = CommandPoolCreateFlags.TransientBit | CommandPoolCreateFlags.ResetCommandBufferBit,
        };
        Require(vk.CreateCommandPool(device.Device, &poolInfo, null, out _pool), "vkCreateCommandPool(readback)");
        var allocateInfo = new CommandBufferAllocateInfo
        {
            SType = StructureType.CommandBufferAllocateInfo,
            CommandPool = _pool,
            Level = CommandBufferLevel.Primary,
            CommandBufferCount = SlotCount,
        };
        var commands = stackalloc CommandBuffer[SlotCount];
        Require(vk.AllocateCommandBuffers(device.Device, &allocateInfo, commands), "vkAllocateCommandBuffers(readback)");
        _slots = new Slot[SlotCount];
        for (var index = 0; index < SlotCount; index++)
        {
            _slots[index] = new Slot(commands[index], index);
        }

        var typeInfo = new SemaphoreTypeCreateInfo
        {
            SType = StructureType.SemaphoreTypeCreateInfo,
            SemaphoreType = SemaphoreType.Timeline,
        };
        var semaphoreInfo = new SemaphoreCreateInfo { SType = StructureType.SemaphoreCreateInfo, PNext = &typeInfo };
        Require(vk.CreateSemaphore(device.Device, &semaphoreInfo, null, out _timeline), "vkCreateSemaphore(readback)");
        scheduler.AsyncReadback = this;
    }

    // Write recording and consumption of these waits run on the render thread.
    internal void OrderWriteAfterReads(GpuBuffer buffer, ulong offset, ulong size, PipelineStageFlags stages)
    {
        if (!_hasSourceReads)
        {
            return;
        }

        lock (_gate)
        {
            if (!_sourceReads.TryGetValue(buffer.BackingIdentity, out var reads))
            {
                return;
            }

            var begin = buffer.BackingOffset(offset);
            var end = begin + size;
            foreach (var read in reads)
            {
                if (begin < read.End && read.Begin < end)
                {
                    _writeWaitValue = Math.Max(_writeWaitValue, read.Value);
                    _writeWaitStages |= stages;
                }
            }
        }
    }

    internal bool HasWriteWait => _writeWaitValue != 0;

    internal void AddWriteWait(SubmitBundle bundle)
    {
        EnsureSubmitted(_writeWaitValue);
        bundle.AddWait(_timeline.Handle, _writeWaitValue, (uint)_writeWaitStages);
    }

    internal void NoteWriteWaitSubmitted(ulong tick)
    {
        _lastWriteWaitTick = tick;
        _writeWaitValue = 0;
        _writeWaitStages = 0;
    }

    // Copies the pieces once the main-queue tick has completed and hands each one's bytes
    // to consume, in order. The caller must have submitted waitTick already.
    public void Read(ReadbackPiece[] pieces, ulong waitTick, ReadbackConsumer consume)
    {
        Ticket ticket;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var slot = _slots[0];
            if (slot.Busy)
            {
                throw SubmissionScheduler.Fatal("The synchronous readback slot is already in use.");
            }

            ticket = BeginLocked(slot, pieces, waitTick);
        }

        Wait(ticket);
        Complete(ticket, consume);
    }

    public bool TryBegin(ReadbackPiece[] pieces, ulong waitTick, out Ticket? ticket, bool submitOnWait = false)
    {
        ticket = null;
        lock (_gate)
        {
            if (_disposed)
            {
                return false;
            }

            for (var index = 1; index < _slots.Length; index++)
            {
                if (!_slots[index].Busy)
                {
                    ticket = BeginLocked(_slots[index], pieces, waitTick);
                    if (!submitOnWait) SendPendingLocked();
                    return true;
                }
            }
        }

        return false;
    }

    // Under the reservation lock, arm OrderWriteAfterReads before rechecking the source.
    // A writer that already passed its fast path has published its generation (GpuBuffer.NoteGpuWrite).
    internal bool TryBeginSubmitted(ReadbackPiece[] pieces, ulong waitTick, long writes, out Ticket? ticket)
    {
        lock (_gate)
        {
            _hasSourceReads = true;
            Thread.MemoryBarrier();
            if (pieces[0].Source.GpuWrites == writes && TryBegin(pieces, waitTick, out ticket, submitOnWait: true)) return true;
            _hasSourceReads = _sourceReads.Count != 0;
            ticket = null;
            return false;
        }
    }

    // Whether TryBegin finds a slot now.
    internal bool HasFreeSlot
    {
        get { lock (_gate) return !_disposed && Array.Exists(_slots, static slot => slot.Index != 0 && !slot.Busy); }
    }

    public void WaitForFreeSlot(int timeoutMilliseconds)
    {
        Submit();
        lock (_gate)
        {
            CheckSubmission(ulong.MaxValue);
            for (var index = 1; index < _slots.Length; index++)
            {
                if (_disposed || !_slots[index].Busy)
                {
                    return;
                }
            }

            Monitor.Wait(_gate, timeoutMilliseconds);
        }
    }

    public bool IsComplete(Ticket ticket)
    {
        lock (_gate)
        {
            CheckSubmission(ticket.Value);
            if (_disposed)
            {
                return true;
            }

            return ticket.Value <= _signals.Accepted && HasReached(ticket);
        }
    }

    private bool HasReached(Ticket ticket)
    {
        var result = _device.Vk.GetSemaphoreCounterValue(_device.Device, _timeline, out var value);
        return CounterReachedTicket(result, value, ticket.Value);
    }

    internal static bool CounterReachedTicket(Result result, ulong value, ulong target)
    {
        Require(result, "vkGetSemaphoreCounterValue(readback)");
        return value >= target;
    }

    // A host wait acquires the HOST_READ barrier at the end of the main-queue recording.
    internal bool TryAcquireHostRead(ulong tick, bool wait)
    {
        // The render thread records and publishes the readbacks. Keep the copy-queue order
        // when an earlier ticket still owns a slot, including a completed ticket awaiting publication.
        lock (_gate)
        {
            return SlotsIdle() && AcquireHostRead(tick, wait);
        }
    }

    internal bool Idle
    {
        get { lock (_gate) return SlotsIdle(); }
    }

    private bool SlotsIdle() => !_disposed && !Array.Exists(_slots, static slot => slot.Busy);

    private bool AcquireHostRead(ulong tick, bool wait)
    {
        var semaphore = new VkSemaphore(_scheduler.Timeline.Handle);
        var info = new SemaphoreWaitInfo
        {
            SType = StructureType.SemaphoreWaitInfo,
            SemaphoreCount = 1,
            PSemaphores = &semaphore,
            PValues = &tick,
        };
        var result = _device.Vk.WaitSemaphores(_device.Device, &info, 0);
        if (result == Result.Timeout)
        {
            if (!wait) return false;
            var started = VideoOut.GpuWaitSiteProfile.Begin();
            using (VideoOut.RenderPhaseProfile.MeasureDetail(VideoOut.RenderPhaseProfile.Phase.GpuCompletionWait))
                result = _device.Vk.WaitSemaphores(_device.Device, &info, ulong.MaxValue);
            VideoOut.GpuWaitSiteProfile.End(started);
        }

        Require(result, "vkWaitSemaphores(mapped readback)");
        return true;
    }

    internal bool HasWaiters => Volatile.Read(ref _waiters) != 0;

    public void Wait(Ticket ticket)
    {
        EnsureSubmitted(ticket.Value);
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _waiters++;
        }

        try
        {
            var vk = _device.Vk;
            if (GpuWaitSpin.TrySpin(() => HasReached(ticket)))
            {
                return;
            }

            var semaphore = _timeline;
            var signalValue = ticket.Value;
            var waitInfo = new SemaphoreWaitInfo
            {
                SType = StructureType.SemaphoreWaitInfo,
                SemaphoreCount = 1,
                PSemaphores = &semaphore,
                PValues = &signalValue,
            };
            var waitStart = VideoOut.GpuWaitSiteProfile.Begin();
            using (VideoOut.RenderPhaseProfile.MeasureDetail(VideoOut.RenderPhaseProfile.Phase.GpuCompletionWait))
            {
                Require(vk.WaitSemaphores(_device.Device, &waitInfo, ulong.MaxValue), "vkWaitSemaphores(readback)");
            }

            VideoOut.GpuWaitSiteProfile.End(waitStart);
        }
        finally
        {
            lock (_gate)
            {
                _waiters--;
            }
        }
    }

    // After Wait. Only the guest copying this ticket needs to invalidate its mapping. A late
    // waiter must not even invalidate a slot already taken by another ticket.
    internal bool TryAcquireCopy(Ticket ticket)
    {
        lock (_gate)
        {
            CheckSubmission(ticket.Value);
            if (_disposed || !ReferenceEquals(ticket.Slot.Current, ticket)) return false;
            ticket.Slot.Staging!.Invalidate(0, ticket.Offsets[^1] + ticket.Sizes[^1]);
            ticket.Acquired = true;
            return true;
        }
    }

    public void Complete(Ticket ticket, ReadbackConsumer? consume)
    {
        // A synchronous consumer can take the cache's report gate. A guest publishing another
        // ticket already holds it. Keep the slot busy and pin staging against disposal, but never
        // call back into the cache under the queue lock.
        lock (_gate)
        {
            if (_disposed || !ReferenceEquals(ticket.Slot.Current, ticket)) return;
            _waiters++;
        }
        try
        {
            lock (_gate) CheckSubmission(ticket.Value);
            if (consume is not null && ticket.Slot.Staging is { } staging)
            {
                for (var index = 0; index < ticket.Offsets.Length; index++)
                {
                    var offset = ticket.Offsets[index];
                    var size = ticket.Sizes[index];
                    if (!ticket.Acquired) staging.Invalidate(offset, size);
                    consume(index, staging.Mapped.Slice((int)offset, (int)size));
                }
            }
        }
        finally
        {
            lock (_gate)
            {
                _waiters--;
                ForgetSourceReads(ticket);
                lock (ticket.Slot.CopyGate) ticket.Slot.Current = null;
                Monitor.PulseAll(_gate);
            }
        }
    }

    private void ForgetSourceReads(Ticket ticket)
    {
        Predicate<SourceRead> fromTicket = read => read.Value == ticket.Value;
        object? previous = null;
        foreach (var piece in ticket.Pieces)
        {
            var backing = piece.Source.BackingIdentity;
            if (ReferenceEquals(backing, previous)) continue;
            previous = backing;
            if (_sourceReads.TryGetValue(backing, out var reads))
            {
                reads.RemoveAll(fromTicket);
                if (reads.Count == 0)
                {
                    _sourceReads.Remove(backing);
                }
            }
        }

        _hasSourceReads = _sourceReads.Count != 0;
    }

    private Ticket BeginLocked(Slot slot, ReadbackPiece[] pieces, ulong waitTick)
    {
        CheckSubmission(ulong.MaxValue);
        var offsets = new ulong[pieces.Length];
        var sizes = new ulong[pieces.Length];
        var offset = 0UL;
        for (var index = 0; index < pieces.Length; index++)
        {
            offset = AlignUp(offset, Alignment);
            offsets[index] = offset;
            sizes[index] = pieces[index].Size;
            offset += sizes[index];
        }

        EnsureStaging(slot, offset);
        var value = _signals.Next(_pendingSubmits.Count);
        var ticket = new Ticket(slot, value, waitTick, pieces, offsets, sizes);
        _pendingSubmits.Add(ticket);
        slot.Current = ticket;
        NoteSourceReads(pieces, value);
        return ticket;
    }

    private void Record(Ticket ticket)
    {
        var vk = _device.Vk;
        var command = ticket.Slot.Command;
        var staging = ticket.Slot.Staging!;
        Require(vk.ResetCommandBuffer(command, 0), "vkResetCommandBuffer(readback)");
        var beginInfo = new CommandBufferBeginInfo
        {
            SType = StructureType.CommandBufferBeginInfo,
            Flags = CommandBufferUsageFlags.OneTimeSubmitBit,
        };
        Require(vk.BeginCommandBuffer(command, &beginInfo), "vkBeginCommandBuffer(readback)");
        using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
        {
            for (var index = 0; index < ticket.Pieces.Length; index++)
            {
                var piece = ticket.Pieces[index];
                var region = new BufferCopy(piece.SourceOffset, ticket.Offsets[index], piece.Size);
                vk.CmdCopyBuffer(command, piece.Source.Handle, staging.Handle, 1, &region);
            }
        }

        // Make the copied bytes available to the host once the queue signals.
        var toHost = new MemoryBarrier2
        {
            SType = StructureType.MemoryBarrier2,
            SrcStageMask = PipelineStageFlags2.CopyBit,
            SrcAccessMask = AccessFlags2.TransferWriteBit,
            DstStageMask = PipelineStageFlags2.HostBit,
            DstAccessMask = AccessFlags2.HostReadBit,
        };
        var dependency = new DependencyInfo
        {
            SType = StructureType.DependencyInfo,
            MemoryBarrierCount = 1,
            PMemoryBarriers = &toHost,
        };
        using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
        {
            vk.CmdPipelineBarrier2(command, &dependency);
        }
        Require(vk.EndCommandBuffer(command), "vkEndCommandBuffer(readback)");

    }

    private void NoteSourceReads(ReadbackPiece[] pieces, ulong signalValue)
    {
        foreach (var piece in pieces)
        {
            var backing = piece.Source.BackingIdentity;
            if (!_sourceReads.TryGetValue(backing, out var reads))
            {
                reads = [];
                _sourceReads.Add(backing, reads);
            }

            var begin = piece.Source.BackingOffset(piece.SourceOffset);
            if (reads.Count != 0 && reads[^1].Value == signalValue && reads[^1].End == begin)
                reads[^1] = reads[^1] with { End = begin + piece.Size };
            else
                reads.Add(new SourceRead(begin, begin + piece.Size, signalValue));
        }

        _hasSourceReads = _sourceReads.Count != 0;
    }

    public delegate void ReadbackConsumer(int index, ReadOnlySpan<byte> bytes);

    // A slot keeps the staging of the largest copy it ever made. A burst fills all the slots, the copies after it take the
    // first free ones, and the rest would hold host memory for good.
    internal void TrimIdleStaging(long now)
    {
        lock (_gate)
        {
            foreach (var slot in _slots)
            {
                if (slot.Busy || slot.Staging is null || now - slot.LastUse < StagingIdleMilliseconds) continue;
                slot.Staging.Dispose();
                slot.Staging = null;
            }
        }
    }

    internal const long StagingIdleMilliseconds = 10_000;

    private void EnsureStaging(Slot slot, ulong size)
    {
        slot.LastUse = Environment.TickCount64;
        if (slot.Staging is { } existing && existing.Size >= size)
        {
            return;
        }

        slot.Staging?.Dispose();
        var capacity = Math.Max(size, 1UL << 20);
        slot.Staging = new GpuBuffer(_device, _scheduler, GpuBufferUsage.Download, 0, BufferUsageFlags.TransferDstBit, capacity);
    }

    private static ulong AlignUp(ulong value, ulong alignment) => (value + alignment - 1) / alignment * alignment;

    private static void Require(Result result, string operation)
    {
        if (result != Result.Success)
        {
            throw SubmissionScheduler.Fatal($"{operation} failed: {result}.");
        }
    }

    public void Dispose()
    {
        var release = false;
        try
        {
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                release = true;
            }
            Submit();
        }
        finally
        {
            if (release) Release(_signals.Accepted);
        }
    }

    private void Release(ulong signaled)
    {
        var vk = _device.Vk;
        if (signaled != 0)
        {
            var semaphore = _timeline;
            var waitInfo = new SemaphoreWaitInfo
            {
                SType = StructureType.SemaphoreWaitInfo,
                SemaphoreCount = 1,
                PSemaphores = &semaphore,
                PValues = &signaled,
            };
            _ = vk.WaitSemaphores(_device.Device, &waitInfo, ulong.MaxValue);
        }

        // The signaling submit and any graphics submits waiting on it must all
        // finish before Vulkan allows the readback semaphore to be destroyed.
        _scheduler.Timeline.Wait(_lastWriteWaitTick);
        _scheduler.AsyncReadback = null;

        var spin = new SpinWait();
        while (Volatile.Read(ref _waiters) != 0)
        {
            spin.SpinOnce();
        }

        lock (_gate)
        {
            _sourceReads.Clear();
            _hasSourceReads = false;
            foreach (var slot in _slots)
            {
                lock (slot.CopyGate) slot.Current = null;
                slot.Staging?.Dispose();
                slot.Staging = null;
            }

            vk.DestroySemaphore(_device.Device, _timeline, null);
            vk.DestroyCommandPool(_device.Device, _pool, null);
        }
    }
}
