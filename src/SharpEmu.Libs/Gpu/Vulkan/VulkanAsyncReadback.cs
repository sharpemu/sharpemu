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

    // A submit takes the driver a while, so a worker sends the list. Waits and other
    // submissions drain it before under the same queue lock, preserving timeline signal order.
    private int _batchDepth;
    private bool _sending;
    private readonly List<(CommandBuffer Command, ulong WaitTick, ulong Signal)> _pendingSubmits = new();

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
            try
            {
                FlushPendingSubmitsLocked();
            }
            catch (Exception) when (_signals.Failed)
            {
                // Whoever asks for one of the copies gets the failure.
            }
        }
    }

    private void FlushPendingSubmitsLocked()
    {
        var count = _pendingSubmits.Count;
        if (count == 0) return;
        foreach (var (_, writer, _) in _pendingSubmits) _scheduler.WaitForHandedOffSubmissions(writer);
        if (count > 1 && TrySubmitReadyBatch(count)) return;

        var waits = stackalloc SemaphoreSubmitInfo[count];
        var signals = stackalloc SemaphoreSubmitInfo[count];
        var commands = stackalloc CommandBufferSubmitInfo[count];
        var submits = stackalloc SubmitInfo2[count];
        for (var index = 0; index < count; index++)
        {
            var (command, waitTick, signal) = _pendingSubmits[index];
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

        SubmitBatch((uint)count, submits);
    }

    private void SubmitBatch(uint count, SubmitInfo2* submits)
    {
        var last = _pendingSubmits[^1].Signal;
        Result result;
        lock (_queueGate) result = _device.Vk.QueueSubmit2(_queue, count, submits, default);
        _pendingSubmits.Clear();
        if (result != Result.Success) Monitor.PulseAll(_gate);
        _signals.Submitted(result, last, batch: true);
    }

    // Each copy owns a different slot. Once all writers have finished, a single wait on the
    // greatest writer and a signal after every host barrier cover all intermediate tickets.
    private bool TrySubmitReadyBatch(int count)
    {
        var latest = 0UL;
        var commands = stackalloc CommandBufferSubmitInfo[count];
        for (var i = 0; i < count; i++)
        {
            var (command, tick, _) = _pendingSubmits[i];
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
        signal.Value = _pendingSubmits[count - 1].Signal;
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

        SubmitBatch(1, &folded);
        return true;
    }

    internal sealed class Slot(CommandBuffer command, int index)
    {
        public readonly int Index = index;
        public readonly CommandBuffer Command = command;
        public GpuBuffer? Staging;
        public bool Busy;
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
        lock (_gate)
        {
            // The value may belong to a copy that still waits in a batch: submit it before the main queue waits for it.
            FlushPendingSubmitsLocked();
        }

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

            ticket = BeginLocked(slot, pieces, waitTick, defer: false);
        }

        Wait(ticket);
        Complete(ticket, consume);
    }

    public bool TryBegin(ReadbackPiece[] pieces, ulong waitTick, out Ticket? ticket)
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
                    ticket = BeginLocked(_slots[index], pieces, waitTick, defer: true);
                    SendPendingLocked();
                    return true;
                }
            }
        }

        return false;
    }

    // Whether TryBegin finds a slot now.
    internal bool HasFreeSlot
    {
        get { lock (_gate) return !_disposed && Array.Exists(_slots, static slot => slot.Index != 0 && !slot.Busy); }
    }

    public void WaitForFreeSlot(int timeoutMilliseconds)
    {
        lock (_gate)
        {
            _signals.ThrowIfFailed();
            FlushPendingSubmitsLocked();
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
            _signals.ThrowIfRejected(ticket.Value);
            if (_disposed)
            {
                return true;
            }

            return HasReached(ticket);
        }
    }

    private bool HasReached(Ticket ticket)
    {
        var result = _device.Vk.GetSemaphoreCounterValue(_device.Device, _timeline, out var value);
        return CounterReachedTicket(result, value, ticket.Value);
    }

    internal bool TryAcquireReady(ulong earliest, out ulong completed)
    {
        lock (_gate)
        {
            _signals.ThrowIfRejected(earliest);
            completed = 0;
            if (_disposed) return false;
            var result = _device.Vk.GetSemaphoreCounterValue(_device.Device, _timeline, out completed);
            if (!CounterReachedTicket(result, completed, earliest)) return false;

            var semaphore = _timeline;
            var value = completed;
            var waitInfo = new SemaphoreWaitInfo
            {
                SType = StructureType.SemaphoreWaitInfo,
                SemaphoreCount = 1,
                PSemaphores = &semaphore,
                PValues = &value,
            };
            result = _device.Vk.WaitSemaphores(_device.Device, &waitInfo, 0);
            if (result == Result.Timeout) return false;
            Require(result, "vkWaitSemaphores(demand readback poll)");
            return true;
        }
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

    public void Wait(Ticket ticket)
    {
        lock (_gate)
        {
            _signals.ThrowIfRejected(ticket.Value);
            if (_disposed)
            {
                return;
            }

            FlushPendingSubmitsLocked();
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

    public void Complete(Ticket ticket, ReadbackConsumer? consume)
    {
        lock (_gate)
        {
            try
            {
                _signals.ThrowIfRejected(ticket.Value);
                if (!_disposed && consume is not null && ticket.Slot.Staging is { } staging)
                {
                    for (var index = 0; index < ticket.Offsets.Length; index++)
                    {
                        var offset = ticket.Offsets[index];
                        var size = ticket.Sizes[index];
                        staging.Invalidate(offset, size);
                        consume(index, staging.Mapped.Slice((int)offset, (int)size));
                    }
                }
            }
            finally
            {
                ForgetSourceReads(ticket);
                ticket.Slot.Busy = false;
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

    private Ticket BeginLocked(Slot slot, ReadbackPiece[] pieces, ulong waitTick, bool defer)
    {
        var total = 0UL;
        foreach (var piece in pieces)
        {
            total = AlignUp(total, Alignment) + piece.Size;
        }

        var staging = EnsureStaging(slot, total);
        var vk = _device.Vk;
        var command = slot.Command;
        Require(vk.ResetCommandBuffer(command, 0), "vkResetCommandBuffer(readback)");
        var beginInfo = new CommandBufferBeginInfo
        {
            SType = StructureType.CommandBufferBeginInfo,
            Flags = CommandBufferUsageFlags.OneTimeSubmitBit,
        };
        Require(vk.BeginCommandBuffer(command, &beginInfo), "vkBeginCommandBuffer(readback)");
        var offsets = new ulong[pieces.Length];
        var sizes = new ulong[pieces.Length];
        var offset = 0UL;
        for (var index = 0; index < pieces.Length; index++)
        {
            var piece = pieces[index];
            offset = AlignUp(offset, Alignment);
            var region = new BufferCopy(piece.SourceOffset, offset, piece.Size);
            using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
            {
                vk.CmdCopyBuffer(command, piece.Source.Handle, staging.Handle, 1, &region);
            }
            offsets[index] = offset;
            sizes[index] = piece.Size;
            offset += piece.Size;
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

        var signalValue = _signals.Next(_pendingSubmits.Count);
        if (defer)
        {
            _pendingSubmits.Add((command, waitTick, signalValue));
            slot.Busy = true;
            NoteSourceReads(pieces, signalValue);
            return new Ticket(slot, signalValue, waitTick, pieces, offsets, sizes);
        }

        FlushPendingSubmitsLocked();
        // The semaphore wait orders the copies after every write the main queue made
        // up to waitTick and makes those writes visible to them.
        var wait = new SemaphoreSubmitInfo
        {
            SType = StructureType.SemaphoreSubmitInfo,
            Semaphore = new VkSemaphore(_scheduler.Timeline.Handle),
            Value = waitTick,
            StageMask = PipelineStageFlags2.AllCommandsBit,
        };
        var signal = new SemaphoreSubmitInfo
        {
            SType = StructureType.SemaphoreSubmitInfo,
            Semaphore = _timeline,
            Value = signalValue,
            StageMask = PipelineStageFlags2.AllCommandsBit,
        };
        var commandInfo = new CommandBufferSubmitInfo
        {
            SType = StructureType.CommandBufferSubmitInfo,
            CommandBuffer = command,
            DeviceMask = 1,
        };
        var submit = new SubmitInfo2
        {
            SType = StructureType.SubmitInfo2,
            WaitSemaphoreInfoCount = waitTick == 0 ? 0u : 1u,
            PWaitSemaphoreInfos = &wait,
            CommandBufferInfoCount = 1,
            PCommandBufferInfos = &commandInfo,
            SignalSemaphoreInfoCount = 1,
            PSignalSemaphoreInfos = &signal,
        };
        lock (_queueGate) _signals.Submitted(vk.QueueSubmit2(_queue, 1, &submit, default), signalValue);
        slot.Busy = true;
        NoteSourceReads(pieces, signalValue);
        return new Ticket(slot, signalValue, waitTick, pieces, offsets, sizes);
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

    private GpuBuffer EnsureStaging(Slot slot, ulong size)
    {
        slot.LastUse = Environment.TickCount64;
        if (slot.Staging is { } existing && existing.Size >= size)
        {
            return existing;
        }

        slot.Staging?.Dispose();
        var capacity = Math.Max(size, 1UL << 20);
        slot.Staging = new GpuBuffer(_device, _scheduler, GpuBufferUsage.Download, 0, BufferUsageFlags.TransferDstBit, capacity);
        return slot.Staging;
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
                FlushPendingSubmitsLocked();
            }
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
                slot.Staging?.Dispose();
                slot.Staging = null;
            }

            vk.DestroySemaphore(_device.Device, _timeline, null);
            vk.DestroyCommandPool(_device.Device, _pool, null);
        }
    }
}
