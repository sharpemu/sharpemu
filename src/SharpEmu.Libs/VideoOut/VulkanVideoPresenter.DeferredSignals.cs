// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.Libs.Gpu.Vulkan;

namespace SharpEmu.Libs.VideoOut;

internal static unsafe partial class VulkanVideoPresenter
{
    private sealed partial class Presenter
    {
        private ConcurrentDictionary<ulong, PendingGuestPublications.Entry>? _flipPublications;
        private PendingGuestPublications.Entry? _capturePublication;
        private int _partialLabelReadBlocked;
        private SignalBatch? _signalBatch;
        private const int PendingPublicationLimit = 4096;

        // Consecutive publications of one queue with the same tick are one scheduler entry. A store has no signal: its entry says all of it.
        private sealed class SignalBatch(Presenter presenter, int queue)
        {
            public readonly int Queue = queue;
            public readonly List<(PendingGuestPublications.Entry Entry, Action? Signal)> Publications = new();
            public ulong Tick;
            public ulong Sequence;
            public bool Closed;

            public bool TryAdd((PendingGuestPublications.Entry, Action?) publication)
            {
                lock (Publications)
                {
                    if (Closed) return false;
                    Publications.Add(publication);
                    return true;
                }
            }

            // A signal runs behind the stores in front of it, and a held-back write lands right behind the entry it follows.
            public void Publish()
            {
                lock (Publications) Closed = true;
                var stores = presenter._publishedEntries ??= new(Publications.Count);
                stores.Clear();
                foreach (var (entry, signal) in Publications)
                {
                    // Resolve queries in GPU order, even when the guest reads the labels in reverse.
                    if (entry.Time)
                    {
                        if (entry.IsGpuTime || !entry.Completed) entry.Reached = presenter._endOfPipeClock!.Read(entry.Query, entry.IsGpuTime);
                        if (!entry.IsGpuTime) continue;
                        presenter.LandStores(CollectionsMarshal.AsSpan(stores));
                        stores.Clear();
                        presenter.LandTime(entry);
                        presenter._guestPublications.EndTime(entry);
                        continue;
                    }
                    if (entry.Clock) Volatile.Write(ref entry.Value, presenter._endOfPipeClock!.Read(entry.Query, entry.IsGpuTime));
                    if (signal is null)
                    {
                        stores.Add(entry);
                        if (entry.Landings is { } behind) stores.AddRange(behind);
                        continue;
                    }

                    presenter.LandStores(CollectionsMarshal.AsSpan(stores));
                    stores.Clear();
                    signal();
                }

                presenter.LandStores(CollectionsMarshal.AsSpan(stores));
                stores.Clear();
            }
        }

        // Joins the open batch when the publication would take its tick right behind it.
        private ulong QueueBatchedPublication(PendingGuestPublications.Entry entry, ulong dependency, Action? signal = null)
        {
            if (_signalBatch is { } open && open.Queue == entry.Queue &&
                _scheduler.IsLastQueuedPublication(open.Sequence, dependency, open.Tick) && open.TryAdd((entry, signal)))
                return open.Tick;
            var batch = new SignalBatch(this, entry.Queue);
            batch.Publications.Add((entry, signal));
            batch.Tick = _scheduler.QueueMemoryPublication(batch.Publish, dependency, out batch.Sequence);
            _signalBatch = batch;
            return batch.Tick;
        }

        public bool HasPendingMemoryPublication(ulong address, ulong size) => _guestPublications.HasOverlap(address, size);

        public bool TryReadDeferredLabel(int queueId, ulong address, ulong size, out bool deferred, out ulong value)
        {
            SettleFlipDecision(-1, address, size);
            deferred = false;
            value = 0;
            if (size is not (4 or 8)) return !HasPendingMemoryPublication(address, size);
            Span<byte> bytes = stackalloc byte[(int)size];
            if (!_guestPublications.TryOverlayLabels(queueId, address, bytes, out var covered, out var newestForeign))
            {
                return false;
            }
            if (covered == 0) return true;
            if (covered != (1 << (int)size) - 1)
            {
                // Bytes outside the labels are current; GPU-written bytes need the render thread.
                Span<byte> current = stackalloc byte[(int)size];
                if (OnCommandThread) _commandThread!.WaitForPendingRange(address, size);
                if (!OnCommandThread || _bufferCache.MayHaveGpuDirtyPages(address, size) ||
                    !_commandThread!.ReadOverlay(address, current))
                {
                    Volatile.Write(ref _partialLabelReadBlocked, 1);
                    return false;
                }
                for (var index = 0; index < (int)size; index++)
                    if ((covered & (1 << index)) == 0) bytes[index] = current[index];
            }
            deferred = true;
            value = size == 8 ? BinaryPrimitives.ReadUInt64LittleEndian(bytes) : BinaryPrimitives.ReadUInt32LittleEndian(bytes);
            if (newestForeign is not null) FollowForeign(queueId, newestForeign);
            return true;
        }

        // The newest foreign label or store each queue has read; its writes follow that one until it publishes.
        // Accessed on the command thread only.
        private Dictionary<int, PendingGuestPublications.Entry>? _crossQueueWindows;

        private void FollowForeign(int queueId, PendingGuestPublications.Entry foreign)
        {
            KeepOrderAfterForeignLabel(queueId, foreign.LandingOrdinal);
            Follow(queueId, foreign);
        }

        private void Follow(int queueId, PendingGuestPublications.Entry entry)
        {
            // What a held-back write lands with: a transfer can be through on the card before that.
            entry = entry.LandsWith ?? entry;
            var windows = _crossQueueWindows ??= new();
            if (!windows.TryGetValue(queueId, out var current) || current.Completed || current.LandingOrdinal < entry.LandingOrdinal)
                windows[queueId] = entry;
        }

        private bool InCrossQueueOrderWindow(int queueId) =>
            _crossQueueWindows is { } windows && windows.TryGetValue(queueId, out var entry) && !entry.Completed;

        // What the queue stores next follows a held-back write too.
        private PendingGuestPublications.Entry HoldWrite(int queueId, ulong address, ulong size, byte[]? payload = null)
        {
            SettleFlipDecision(-1, address, size);
            var entry = _guestPublications.AddWrite(queueId, address, size, payload, _crossQueueWindows?.GetValueOrDefault(queueId));
            Follow(queueId, entry);
            return entry;
        }

        private bool InAnyCrossQueueOrderWindow()
        {
            if (_crossQueueWindows is not { } windows)
            {
                return false;
            }

            foreach (var entry in windows.Values)
            {
                if (!entry.Completed)
                {
                    return true;
                }
            }

            return false;
        }

        // Test hook: runs between MustHoldForCrossQueueOrder's window check and its wake arm.
        internal Action? CrossQueueHoldCheckedForTest = null;

        public bool MustHoldForCrossQueueOrder(int queueId)
        {
            if (!InCrossQueueOrderWindow(queueId)) return false;
            CrossQueueHoldCheckedForTest?.Invoke();
            // The foreign label is deferred, so its publication must wake this suspended queue. Check again after arming: a
            // publication that completed the entry before the arm saw no armed wake, so holding then would never be woken.
            Volatile.Write(ref _partialLabelReadBlocked, 1);
            return InCrossQueueOrderWindow(queueId);
        }

        // The place of the command thread's next transfer among the publications, when it follows another queue's label.
        private PendingGuestPublications.Entry? _heldTransfer;

        // The queue goes on, and HoldTransfer keeps the order: behind another queue's label, and behind a store that has not landed at
        // the target yet.
        public bool MustHoldTransfer(int queueId, ulong destination, ulong size)
        {
            if (!OnCommandThread) return MustHoldForCrossQueueOrder(queueId);
            _heldTransfer = size != 0 && (InCrossQueueOrderWindow(queueId) || HasPendingMemoryPublication(destination, size)) ? HoldWrite(queueId, destination, size) : null;
            return false;
        }

        // The stream reads the bytes of held-back transfers up to this size before the render thread gets to them.
        private const ulong MaxForwardedBytes = 1 << 16;

        private bool TryTakePayload(PendingGuestPublications.Entry held, ulong source, uint? fill)
        {
            var bytes = new byte[held.Size];
            if (fill is { } value) System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(bytes.AsSpan()).Fill(value);
            else if (!(OnCommandThread ? TryPeekResidentGuestBytes(source, bytes) : TryReadGuest(source, bytes))) return false;
            held.Payload = bytes;
            return true;
        }

        // Holds the transfer back like the queue's own writes when the host would complete it. What the GPU copies is seen no earlier
        // than its submission completes, and a fill of surface metadata takes effect in stream order: both run at once.
        private bool HoldTransfer(PendingGuestPublications.Entry? held, bool onGpu, ulong source, uint? fill = null)
        {
            if (held is null) return false;
            if (onGpu || GpuOwns(held.Address) || GpuOwns(source) || _imageCache.HasStaleHtile(source, held.Size) ||
                _imageCache.MayOverlapMetadata(held.Address, held.Size))
            {
                PublishGuestEntry(held, static () => { });
                return false;
            }

            if (held.Payload is null && !TryTakePayload(held, source, fill))
                throw SubmissionScheduler.Fatal($"Cannot read the source of a held-back copy: address=0x{source:X16} size=0x{held.Size:X}.");
            RecordDeferredWrite(held);
            return true;

            bool GpuOwns(ulong address) => _bufferCache.HasGpuDirtyBytes(address, held.Size) || _imageCache.QueryRegion(address, held.Size).GpuImageBytes;
        }

        // What the stream reads from a range under held-back writes: the bytes they land over those of memory, or the source of a
        // transfer that the render thread has not got to yet. Refused when something behind them may have written the range.
        private bool TryReadHeldWrite(ulong address, Span<byte> destination)
        {
            if (!OnCommandThread) return false;
            var (size, thread) = ((ulong)destination.Length, _commandThread!);
            bool memory, known;
            long since, landed;
            PendingGuestPublications.Entry? foreign;
            do
            {
                landed = _guestPublications.Landed;
                // Where a transfer is queued or the GPU owns bytes, the held-back writes have to give all of them.
                memory = !thread.HasPendingRange(address, size) && !HasDirtyCommandBytes(address, size);
                if (memory && !thread.ReadOverlay(address, destination)) return false;
                known = _guestPublications.TryOverlayHeldWrites(_translation.QueueId, address, destination, out since, out foreign);
            } while (landed != _guestPublications.Landed);

            if (!known)
            {
                if (_guestPublications.NewestHeldWrite(address, size) is not { Payload: null } transfer || !TryReadKnownWrite(address, destination)) return false;
                foreign = transfer.Queue != _translation.QueueId ? transfer : null;
            }
            else if ((since == 0 && !memory) || HasQueuedWriteAfter(address, size, since) || _translation.PendingWrites?.HasUnplacedAfter(since) == true ||
                ((since == 0 || thread.Executed >= since) && HasDirtyCommandBytes(address, size))) return false;

            if (foreign is not null) FollowForeign(_translation.QueueId, foreign);
            return true;
        }

        public bool TryDeferOrderedWrite(int queueId, ulong address, ReadOnlySpan<byte> source)
        {
            if (!InCrossQueueOrderWindow(queueId)) return false;
            var entry = HoldWrite(queueId, address, (ulong)source.Length, source.ToArray());
            try
            {
                if (OnCommandThread)
                {
                    entry.Sequence = _commandThread!.NextSequence;
                    _commandThread.PostHeldWrite(entry, () => RecordDeferredWrite(entry));
                }
                else RecordDeferredWrite(entry);
            }
            catch (Exception exception)
            {
                FailGuestPublications(exception);
                throw;
            }
            return true;
        }

        // Lands together with the foreign label it follows, so nothing the queue stores later lands first.
        private void RecordDeferredWrite(PendingGuestPublications.Entry entry)
        {
            _recording?.NoteDirectStore(entry.Address, entry.Size);
            try
            {
                if (_guestPublications.TryLandAfter(entry, _landStores ??= LandStores)) NoteStreamWrite(entry.Address, entry.Size);
                else LandStores([entry]);
            }
            catch (Exception exception)
            {
                FailGuestPublications(exception);
                throw;
            }
        }

        // On hardware a wait on another queue's label passes only after that label lands, so this
        // queue's later signals must not publish first. An ordering entry holds them behind it.
        private void KeepOrderAfterForeignLabel(int queueId, long foreignOrdinal)
        {
            SettleFlipDecision(queueId);
            // An older pending entry of this queue can publish before the foreign label, so it is not enough.
            if (_guestPublications.QueueFollows(queueId, foreignOrdinal)) return;
            var entry = _guestPublications.AddOrdering(queueId);
            try
            {
                if (OnCommandThread) _commandThread!.Post(() => RecordOrderingEntry(entry));
                else RecordOrderingEntry(entry);
            }
            catch (Exception exception)
            {
                FailGuestPublications(exception);
                throw;
            }
        }

        // The scheduler publishes in queue order, so this entry completes after every earlier publication.
        private void RecordOrderingEntry(PendingGuestPublications.Entry entry)
        {
            try
            {
                var tick = _scheduler.QueueMemoryPublication(
                    () => PublishDeferredSignal(entry, false, static () => { }), _guestPublications.PredecessorTick(entry));
                _guestPublications.Register(entry, tick);
                if (tick == _scheduler.CurrentTick) EnsureBatchedGuestCommands();
                if (_scheduler.IsTickKnownComplete(tick)) _scheduler.RunCompletedOperations();
            }
            catch (Exception exception)
            {
                FailGuestPublications(exception);
                throw;
            }
        }

        public bool TryDeferEndOfPipe(int queueId, in EndOfPipeWrite write)
        {
            SettleFlipDecision(queueId);
            var size = write.Kind switch
            {
                EndOfPipeWriteKind.InterruptOnly or EndOfPipeWriteKind.Flip => 0UL,
                EndOfPipeWriteKind.Write32 or EndOfPipeWriteKind.WriteBack32 or EndOfPipeWriteKind.Interrupt32 or
                    EndOfPipeWriteKind.InterruptWriteBack32 or EndOfPipeWriteKind.FlipWithWrite32 or
                    EndOfPipeWriteKind.FlipWithInterruptWriteBack32 => 4UL,
                EndOfPipeWriteKind.Write64 or EndOfPipeWriteKind.WriteBack64 or EndOfPipeWriteKind.Interrupt64 or
                    EndOfPipeWriteKind.InterruptWriteBack64 or EndOfPipeWriteKind.ClockWrite or
                    EndOfPipeWriteKind.ClockWriteBack => 8UL,
                _ => throw SubmissionScheduler.Fatal("The deferred end-of-pipe kind is not supported."),
            };
            if (size != 0 && write.Destination == 0)
                throw SubmissionScheduler.Fatal("Cannot defer a label at address zero.");
            if (_guestPublications.Count >= PendingPublicationLimit)
            {
                if (OnCommandThread) _commandThread!.Run(() => _scheduler.Finish());
                else _scheduler.Finish();
            }
            // A label with an interrupt lands together with it, once the work in front of both has run: a guest thread that polls the label must not go on before.
            // The time of a clock is known by then.
            var clock = write.IsClock ? _endOfPipeClock : null;
            var entry = _guestPublications.AddAfterPending(queueId, write.Destination, size, write.Value,
                write.WaitForGpu || (size != 0 && HasSignal(write.Kind)), clock: clock is not null);
            if (entry is null) return false;
            var captured = write;
            try
            {
                if (clock is not null) entry.Query = clock.Take();
                if (OnCommandThread && captured.FlipRequestId == 0) _commandThread!.PostInSlice(() => RecordDeferredSignal(entry, captured), clock is not null ? entry : null);
                else if (OnCommandThread) _commandThread!.Post(() => RecordDeferredSignal(entry, captured));
                else RecordDeferredSignal(entry, captured);
            }
            catch (Exception exception)
            {
                FailGuestPublications(exception);
                throw;
            }
            return true;
        }

        // The label holds the time of the read of the packet. The GPU's takes its place when a program or a copy of the GPU reads the label, from the second time it does.
        public void TakeTime(int queueId, ulong address, ulong read)
        {
            if (_endOfPipeClock is not { } clock || _guestPublications.AddTime(queueId, address, read) is not { } entry) return;
            entry.Query = clock.Take();
            if (OnCommandThread) _commandThread!.PostInSlice(() => RecordTime(entry), entry);
            else RecordTime(entry);
        }

        private void RecordTime(PendingGuestPublications.Entry entry)
        {
            _ = CurrentRecording();
            if (!entry.Stamped)
            {
                EnsureBatchedGuestCommands();
                _endOfPipeClock!.Record(_scheduler.Current, entry.Query);
            }
            // The slice that has the time is submitted.
            var tick = entry.Stamped ? _scheduler.CurrentTick - 1 : _scheduler.CurrentTick;
            _guestPublications.Register(entry, QueueBatchedPublication(entry, tick));
        }

        // A label that the guest has written since stays as it is.
        private void LandTimes(ulong address, ulong size)
        {
            foreach (var entry in _guestPublications.TakeTimes(address, size)) LandTime(entry);
        }

        private void LandTime(PendingGuestPublications.Entry entry)
        {
            if (!HoldsPacketTime(entry)) return;
            Span<byte> bytes = stackalloc byte[sizeof(ulong)];
            BinaryPrimitives.WriteUInt64LittleEndian(bytes, entry.Reached);
            if (!TryLand(entry, bytes)) throw SubmissionScheduler.Fatal("Cannot write the time of an end-of-pipe clock.");
            NoteStreamWrite(entry.Address, entry.Size);
        }

        private bool HoldsPacketTime(PendingGuestPublications.Entry entry)
        {
            Span<byte> bytes = stackalloc byte[sizeof(ulong)];
            return (TryReadAliasBytes(entry.Address, bytes) || _guestMemory.TryRead(entry.Address, bytes)) && BinaryPrimitives.ReadUInt64LittleEndian(bytes) == entry.Value;
        }

        private static bool HasSignal(EndOfPipeWriteKind kind) => kind is EndOfPipeWriteKind.InterruptOnly or EndOfPipeWriteKind.Interrupt32 or
            EndOfPipeWriteKind.Interrupt64 or EndOfPipeWriteKind.InterruptWriteBack32 or EndOfPipeWriteKind.InterruptWriteBack64 or
            EndOfPipeWriteKind.Flip or EndOfPipeWriteKind.FlipWithWrite32 or EndOfPipeWriteKind.FlipWithInterruptWriteBack32;

        private void RecordDeferredSignal(PendingGuestPublications.Entry entry, EndOfPipeWrite write)
        {
            try
            {
                using var completionScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.CommandEndOfPipe);
                var hasSignal = HasSignal(write.Kind);
                _ = CurrentRecording();
                var dependency = _guestPublications.PredecessorTick(entry);
                if (hasSignal || write.WaitForGpu || entry.Clock)
                {
                    EnsureBatchedGuestCommands();
                    // Include scheduled image readbacks in this completion before publishing its label. Without any, a slice that has
                    // the time is submitted.
                    var readbacks = _imageCache?.FlushScheduledReadbacks() == true;
                    dependency = entry.Stamped && !readbacks ? _scheduler.CurrentTick - 1 : _scheduler.CurrentTick;
                }
                if (entry is { Clock: true, Stamped: false }) _endOfPipeClock!.Record(_scheduler.Current, entry.Query);
                var isFlip = write.FlipRequestId != 0;
                Action? publication = !hasSignal && !isFlip && entry.Size != 0 ? null : () => PublishDeferredSignal(entry, isFlip, () =>
                {
                    try
                    {
                        if (entry.Size != 0)
                        {
                            Span<byte> bytes = stackalloc byte[8];
                            BinaryPrimitives.WriteUInt64LittleEndian(bytes, entry.Value);
                            if (!TryLand(entry, bytes[..(int)entry.Size]))
                                throw SubmissionScheduler.Fatal("Cannot publish a deferred end-of-pipe label.");
                        }
                        _endOfPipe.CompleteDeferred(in write);
                        if (write.FlipRequestId != 0)
                        {
                            if (write.FlipIndex is -1 or -2) PresentSpecialFlip(write.FlipIndex, write.FlipRequestId);
                            if (_flipPublications?.TryRemove(write.FlipRequestId, out var capture) == true && capture != entry)
                                _guestPublications.Publish(capture, static () => { });
                        }
                    }
                    catch
                    {
                        if (write.FlipRequestId != 0) VideoOutExports.CancelFlip(write.FlipRequestId);
                        throw;
                    }
                });
                ulong tick;
                if (isFlip)
                {
                    _signalBatch = null;
                    tick = _scheduler.QueueMemoryPublication(publication!, dependency);
                }
                else tick = QueueBatchedPublication(entry, dependency, publication);
                _guestPublications.Register(entry, tick);
                if (tick == _scheduler.CurrentTick) EnsureBatchedGuestCommands();
                // A device query per label is costly; the render loop runs later completions.
                if (_scheduler.IsTickKnownComplete(tick)) _scheduler.RunCompletedOperations();
            }
            catch (Exception exception)
            {
                if (write.FlipRequestId != 0) VideoOutExports.CancelFlip(write.FlipRequestId);
                FailGuestPublications(exception);
                throw;
            }
        }

        // A write into a GPU-dirty page lands in guest memory and in the buffer, as a kernel's store does. An ordinary write would
        // download the page first and wait for its newest writer.
        private bool TryWritePublication(ulong address, ReadOnlySpan<byte> bytes)
        {
            var size = (ulong)bytes.Length;
            if (!_scheduler.Active || _scheduler.Current.IsInvalid || !_bufferCache.MayHaveGpuDirtyPages(address, size) ||
                !_bufferCache.HasGpuDirtyPages(address, size) || _imageCache.MayOverlapMetadata(address, size) ||
                !_bufferCache.TryWriteOverGpuBytes(address, bytes))
                return _guestMemory.TryWrite(address, bytes);
            _bufferCache.IndirectArgumentWrites.Invalidate(address, size);
            return true;
        }

        private void PublishGuestEntry(PendingGuestPublications.Entry entry, Action write)
        {
            try { _guestPublications.Publish(entry, write); NoteStreamWrite(entry.Address, entry.Size); }
            catch (Exception exception) { FailGuestPublications(exception); throw; }
            finally { WakePublicationConsumers(); }
        }

        // The command processor already sees deferred label values, so most label publications wake nobody.
        private void PublishDeferredSignal(PendingGuestPublications.Entry entry, bool isFlip, Action write)
        {
            try { _guestPublications.Publish(entry, write); NoteStreamWrite(entry.Address, entry.Size); }
            catch (Exception exception) { FailGuestPublications(exception); throw; }
            if (isFlip || entry.InStream || Interlocked.Exchange(ref _partialLabelReadBlocked, 0) != 0 || !_guestPublications.HasQueue(entry.Queue))
                WakePublicationConsumers();
        }

        private void FailGuestPublications(Exception exception)
        {
            _guestPublications.Fail(exception);
            HashSet<ulong>? uncaptured;
            lock (_gate)
            {
                _flipCaptureFailure ??= exception;
                uncaptured = _uncapturedGpuFlips;
                _uncapturedGpuFlips = null;
            }
            if (uncaptured is not null)
                foreach (var request in uncaptured) VideoOutExports.CancelFlip(request);
            if (_flipPublications is { } flips)
                foreach (var request in flips.Keys)
                    if (flips.TryRemove(request, out _)) VideoOutExports.CancelFlip(request);
            WakePublicationConsumers();
        }

        private void WakePublicationConsumers()
        {
            _commandStream?.NotifyPublicationCompleted();
            WakeRenderThread();
        }
    }
}
