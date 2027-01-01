// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.Libs.VideoOut;

using System.Buffers;
using SharpEmu.HLE;
using TrackerLayout = SharpEmu.HLE.GpuMemory.TrackerLayout;
using SharpEmu.Libs.Agc;
using SharpEmu.Libs.Gpu;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.ShaderCompiler;
using SharpEmu.Libs.Gpu.Vulkan;
using Silk.NET.Vulkan;

internal static unsafe partial class VulkanVideoPresenter
{
    // The presenter whose render thread runs the command stream; null while no window runs.
    private static Presenter? _activePresenter;
    private static Exception? _presenterStartupFailure;
    internal static Func<ICpuMemory, AgcExports.HeadlessCommandStream>? TestCommandStreamFactory { get; set; }

    public static void SubmitCommandStream(ICpuMemory memory, uint queue, ulong address, uint dwordCount, ulong submissionId, object? payload)
    {
        SubmissionFlowProfile.RecordGuest(SubmissionFlowProfile.EventKind.PresenterEntered,
            queue, submissionId, address, dwordCount);
        lock (_gate)
        {
            if (_closed || HostSessionControl.IsShutdownRequested || Volatile.Read(ref _presenterCloseRequested))
            {
                if (_presenterStartupFailure is { } failure)
                    throw new InvalidOperationException("The graphics presenter could not start.", failure);
                throw new OperationCanceledException("The graphics session is shutting down.");
            }
        }
        if (TestCommandStreamFactory?.Invoke(memory) is { } testStream)
        {
            testStream.Submit(queue, address, dwordCount, submissionId, payload);
            return;
        }

        EnsureStarted(1280, 720);
        WaitForShaderPrewarm("first GPU submission");
        // Queue publication precedes device initialization; only the render thread consumes it.
        lock (_gate)
        {
            while (_activePresenter is null && !_closed && !HostSessionControl.IsShutdownRequested &&
                   !Volatile.Read(ref _presenterCloseRequested))
            {
                System.Threading.Monitor.Wait(_gate);
            }

            if (_presenterStartupFailure is { } failure)
            {
                throw new InvalidOperationException("The graphics presenter could not start.", failure);
            }
            if (_closed || HostSessionControl.IsShutdownRequested || Volatile.Read(ref _presenterCloseRequested))
            {
                throw new OperationCanceledException("The graphics session is shutting down.");
            }
            _activePresenter!.EnqueueCommandStream(queue, address, dwordCount, submissionId, payload);
            Presenter.WakeRenderThread();
        }
    }

    public static IdleOutcome SubmitDone(ICpuMemory memory) =>
        Volatile.Read(ref _presenterStartupFailure) is not null ? IdleOutcome.Failed :
        HostSessionControl.IsShutdownRequested || Volatile.Read(ref _closed) || Volatile.Read(ref _presenterCloseRequested) ? IdleOutcome.Cancelled :
        TryGetActivePresenter(out var presenter)
            ? presenter.CommandStream.Done()
            : TestCommandStreamFactory?.Invoke(memory) is { } testStream
                ? testStream.Done()
                : IdleOutcome.Completed;

    public static void RunAfterPendingCommandStreams(Action work)
    {
        ArgumentNullException.ThrowIfNull(work);
        if (TryGetActivePresenter(out var presenter))
        {
            if (presenter.Relay.TryRunAfterAcceptedCommandStreams(() => presenter.RunOrderedVideoOutChange(work)))
            {
                return;
            }

            if (!HostSessionControl.IsShutdownRequested && !Volatile.Read(ref _closed) &&
                !Volatile.Read(ref _presenterCloseRequested))
            {
                throw SubmissionScheduler.Fatal("The GPU worker rejected an ordered video-out state change.");
            }
        }

        work();
    }

    public static void WaitForCapturedFlip()
    {
        if (TryGetActivePresenter(out var presenter))
        {
            presenter.WaitForCapturedCpuFlip();
        }
    }

    // The blocked heads of the stream this memory submits to; null when no stream exists for it.
    internal static BlockedSnapshot? SnapshotBlockedCommandStream(ICpuMemory? memory)
    {
        if (TryGetActivePresenter(out var presenter))
        {
            return presenter.CommandStream.SnapshotBlocked();
        }

        return memory is not null && TestCommandStreamFactory?.Invoke(memory) is { } testStream
            ? testStream.Queue.SnapshotBlocked()
            : null;
    }

    private static bool TryGetActivePresenter([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Presenter? presenter)
    {
        lock (_gate)
        {
            presenter = _closed ? null : _activePresenter;
            return presenter is not null;
        }
    }

    // A draw or dispatch reaches the presenter only from the render thread; none is queued.
    private static bool TryGetRenderThreadPresenter([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Presenter? presenter)
    {
        presenter = Volatile.Read(ref _activePresenter);
        if (presenter is null || !presenter.IsVulkanReady)
        {
            presenter = null;
            return false;
        }

        if (!presenter.Relay.IsGpuQueueThread)
        {
            throw SubmissionScheduler.Fatal("A guest draw was submitted from a thread other than the render thread.");
        }

        return true;
    }

    // A video-out export flip: queued on the graphics queue, so it captures after the draws before it.
    public static bool TrySubmitGuestImage(int videoOutHandle, int displayBufferIndex, ulong address, uint width, uint height, uint pitchInPixel, ulong flipRequestId)
    {
        _ = width;
        _ = height;
        _ = pitchInPixel;
        WaitForShaderPrewarm("first flip");
        if (!IsKnownDisplayBuffer(address) || !TryGetActivePresenter(out var presenter))
        {
            return false;
        }

        if (!presenter.CommandStream.TryEnqueueFlipPreparation(videoOutHandle, displayBufferIndex, flipRequestId))
        {
            return false;
        }

        Presenter.WakeRenderThread();
        return true;
    }

    private static readonly string[] _commandQueueNames = CreateCommandQueueNames();

    private static string[] CreateCommandQueueNames()
    {
        var names = new string[CommandStreamQueue.QueueCount];
        names[0] = "dcb.graphics";
        for (var queueId = 1; queueId < names.Length; queueId++)
        {
            names[queueId] = $"acb.compute[{GpuCommandInterpreter.ComputeQueueBase + queueId - 1}]";
        }

        return names;
    }

    private sealed partial class Presenter : ICommandStreamHost, IFlipSubmitter
    {
        // This partial hosts the command interpreter on the render thread.

        private readonly CommandStreamQueue _commandStream;
        private readonly EndOfPipeEvents _endOfPipeEvents = new();
        private EndOfPipe _endOfPipe = null!;
        internal AgcExports.CommandStreamTranslation _translation = null!;
        internal ICpuMemory _guestMemory = null!;

        public CommandStreamQueue CommandStream => _commandStream;

        private void CreateCommandStream()
        {
            var (_, guest, _) = RequireGuestMemory("command stream");
            _guestMemory = guest;
            _endOfPipe = new EndOfPipe(_endOfPipeEvents, this);
            _recording = new RecordingHost(this);
            _translation = AgcExports.CreateCommandStreamTranslation(((ICommandStreamHost)this).Memory, this);
            CreateRenderWorkers();
        }

        public void EnqueueCommandStream(uint queue, ulong address, uint dwordCount, ulong submissionId, object? payload)
        {
            RenderPhaseProfile.RecordSubmissionArrival();
            if (queue == 0)
            {
                _commandStream.EnqueueGraphics(address, dwordCount, submissionId, payload);
            }
            else
            {
                _commandStream.EnqueueCompute(queue, address, dwordCount, submissionId, payload);
            }
        }

        // The command stream thread interprets the submissions; this thread runs what it hands over
        // until the budget ends or nothing is queued. Null until the first render tick.
        internal CommandThread? _commandThread;
        private Action? _betweenCommandItems;
        // SHARPEMU_MIN_GUEST_FPS: holds the guest clock while a frame overruns its budget (GuestFramePacer).
        private GuestFramePacer? _framePacer;

        private bool OnCommandThread => _commandThread is { IsProducerThread: true };

        // Observations the render thread made: guest CPU stores before one reach the items after it. A device-address sweep
        // uploads them, and a draw or dispatch replay or a kept texture set from before it binds again.
        internal long Observations { get; private set; }

        internal void NoteObservation()
        {
            _bufferCache.NoteObservation();
            Observations++;
            _recording?.ForgetTextureSets();
        }

        // With the stream on its own thread, the items queued after the point observe guest memory before they run
        // (CommandThread.NoteOrderPoint); otherwise the stream runs on this thread.
        public void NoteGuestOrderPoint(long guestTime)
        {
            if (_commandThread is { } thread) thread.NoteOrderPoint(guestTime);
            else ObserveGuestStores(guestTime);
        }

        public long NewestGuestOrderPoint => _commandThread?.OrderPoints ?? long.MaxValue;

        // The items from here on see what the guest stored before the given time.
        internal void ObserveGuestStores(long before)
        {
            NoteObservation();
            _bufferCache.NoteGuestStores(before);
            NoteHeapMemoryChanged();
        }

        private static readonly int ResolveWorkerCount =
            int.TryParse(Environment.GetEnvironmentVariable("SHARPEMU_RESOLVE_WORKERS"), out var resolveWorkers) && resolveWorkers >= 0
                ? resolveWorkers
                : Math.Clamp(Environment.ProcessorCount / 4, 1, 6);

        private sealed class ResolveWorkerState
        {
            public Presenter? Owner;
            public long Sequence;
            // A compute ticket's worker: it resolves ahead of every stream position, and the take checks again only the reads it
            // logged.
            public bool Ticket;
            // A deferred dispatch member's worker: a read it cannot serve and log refuses the member.
            public bool Strict;
            public ResolveReadLog Reads = null!;
            public CleanReadPages? CleanReads;
            private const int DirectPageCapacity = 16;

            public readonly ulong[] DirectPages = new ulong[DirectPageCapacity];
            public readonly nint[] DirectAliases = new nint[DirectPageCapacity];
            public int DirectCount;
            public int DirectNext;
            public object? DirectSnapshot;

            public void ForgetDirectPages()
            {
                DirectCount = 0;
                DirectNext = 0;
            }

            public bool TryFindDirectPage(ulong page, out nint alias)
            {
                for (var index = 0; index < DirectCount; index++)
                {
                    if (DirectPages[index] == page)
                    {
                        alias = DirectAliases[index];
                        return true;
                    }
                }

                alias = 0;
                return false;
            }

            public void RememberDirectPage(ulong page, nint alias, object snapshot)
            {
                if (!ReferenceEquals(DirectSnapshot, snapshot))
                {
                    ForgetDirectPages();
                    DirectSnapshot = snapshot;
                }
                else if (TryFindDirectPage(page, out _))
                {
                    return;
                }

                DirectPages[DirectNext] = page;
                DirectAliases[DirectNext] = alias;
                DirectNext = (DirectNext + 1) % DirectPages.Length;
                DirectCount = Math.Min(DirectCount + 1, DirectPages.Length);
            }
        }

        [ThreadStatic]
        private static ResolveWorkerState? _resolveWorker;

        private bool OnResolveWorker => _resolveWorker is { Sequence: not 0 } worker && ReferenceEquals(worker.Owner, this);

        // A read a compute ticket's worker cannot serve and log (unreadable, GPU-owned, pending, or served from a known GPU write)
        // refuses the ticket. The take checks again only the logged reads, and the serial rebind there may serve the same read
        // once the GPU work is done, so a ticket resolved without those bytes could differ from it. A deferred dispatch member
        // refuses the same reads.
        private bool RefuseOnTicketWorker(string reason)
        {
            if (OnResolveWorker && (_resolveWorker!.Ticket || _resolveWorker.Strict))
            {
                throw new SerialResolveRequiredException("ticket read " + reason);
            }

            return false;
        }

        int ICommandStreamHost.ResolveWorkerCount => ResolveWorkerCount;

        PendingCommandSignal ICommandStreamHost.CommandSignal => _relay.CommandSignal;

        void ICommandStreamHost.BeginWorkerResolve(long sequence, ResolveReadLog reads)
        {
            var worker = _resolveWorker ??= new ResolveWorkerState();
            if (!ReferenceEquals(worker.Owner, this))
            {
                worker.Owner = this;
                worker.CleanReads = null;
            }

            worker.Sequence = sequence;
            worker.Ticket = sequence == long.MaxValue;
            worker.Strict = false;
            worker.Reads = reads;
            worker.ForgetDirectPages();
            reads.Version = _bufferCache.GpuModifiedVersion;
            reads.Publications = _guestPublications.Ordinal;
            reads.HostWrites = _bufferCache.HostWrites.Ordinal;
            reads.Blocked = default;
        }

        void ICommandStreamHost.BeginStrictWorkerResolve(long sequence, ResolveReadLog reads)
        {
            ((ICommandStreamHost)this).BeginWorkerResolve(sequence, reads);
            _resolveWorker!.Strict = true;
        }

        IDeferredDispatchRuns? ICommandStreamHost.DispatchRuns => _translation.DispatchRuns;

        void ICommandStreamHost.EndWorkerResolve()
        {
            var worker = _resolveWorker!;
            worker.Sequence = 0;
            worker.Reads = null!;
        }

        bool ICommandStreamHost.ValidateWorkerReads(ResolveReadLog reads) => ValidateWorkerReads(reads, 0);

        bool ICommandStreamHost.ValidateWorkerReads(ResolveReadLog reads, long sequence) => ValidateWorkerReads(reads, sequence);

        private bool ValidateWorkerReads(ResolveReadLog reads, long sequence)
        {
            var published = reads.Publications != _guestPublications.Ordinal;
            var hostWrites = _bufferCache.HostWrites;
            var hostWritten = reads.HostWrites != hostWrites.Ordinal;
            if (!published && !hostWritten && reads.Version == _bufferCache.GpuModifiedVersion)
            {
                return true;
            }

            var stores = sequence != 0 ? _commandThread : null;
            Span<byte> current = stackalloc byte[256];
            for (var index = 0; index < reads.Count; index++)
            {
                if (published || hostWritten)
                {
                    index = reads.SkipUntouchedPages(index, _guestPublications, hostWrites, _bufferCache.GpuRangeChanges, _bufferCache.HistoryTracker);
                    if (index == reads.Count) break;
                }

                var (address, size) = reads.Range(index);
                var added = published && _guestPublications.AddedSince(address, size, reads.Publications);
                if (!added && !(hostWritten && hostWrites.WrittenSince(address, size, reads.HostWrites)) &&
                    !(_bufferCache.GpuRangeChanges.WrittenSince(address, size, reads.Version) && _bufferCache.EverGpuWritten(address, size)))
                {
                    continue;
                }

                if (added && HasPendingMemoryPublication(address, size))
                {
                    return false;
                }

                if (_bufferCache.HasNewerBytes(address, size))
                {
                    return false;
                }

                var bytes = reads.Bytes(index, out _);
                var rented = bytes.Length > current.Length ? ArrayPool<byte>.Shared.Rent(bytes.Length) : null;
                try
                {
                    var now = rented is null ? current[..bytes.Length] : rented.AsSpan(0, bytes.Length);
                    var read = stores is not null && stores.HasPendingStores(address, size)
                        ? stores.ReadOverlayBefore(address, now, sequence)
                        : _guestMemory.TryRead(address, now);
                    if (!read || !now.SequenceEqual(bytes))
                    {
                        return false;
                    }
                }
                catch (SerialResolveRequiredException)
                {
                    return false;
                }
                finally
                {
                    if (rented is not null) ArrayPool<byte>.Shared.Return(rented);
                }
            }

            return true;
        }

        SharpEmu.Libs.Gpu.Pipelines.ComputeTickets? ICommandStreamHost.ComputeTickets => _translation.ComputeTicketPool;

        // A ticket was requested before the dispatches between its request and its take posted their writes, so a pending GPU
        // write, publication, store or GPU-dirty byte over any range it read refuses it, and every range must read the same now.
        bool ICommandStreamHost.ValidateTicketReads(ResolveReadLog reads)
        {
            // Repeat the command thread's clean-word test. An intervening
            // publication, release or mapping change can require a real read.
            if (reads.CleanMisses is { Count: > 0 } misses)
            {
                if (!OnCommandThread) return false;
                foreach (var address in misses)
                {
                    if (HasPendingMemoryPublication(address, sizeof(uint)) || !_guestMemory.CanRead(address, sizeof(uint)) ||
                        !(IsGpuOwnedForCleanRead(address, sizeof(uint)) || IsPendingOnCommandThread(address, sizeof(uint)))) return false;
                }
            }

            if (reads.TracksPages && TicketPagesHold(reads)) return true;
            var uncleanPage = ulong.MaxValue;
            for (var index = 0; index < reads.Count; index++)
            {
                if (OnCommandThread && !CompareCleanTicketPages(reads, ref index, ref uncleanPage)) return false;
                if (index != reads.Count && !ValidateTicketRead(reads, index)) return false;
            }

            return true;
        }

        private bool TicketPagesHold(ResolveReadLog reads)
        {
            var pending = _translation.PendingWrites;
            var hostWrites = _bufferCache.HostWrites;
            foreach (ref readonly var read in reads.Pages)
            {
                var address = read.Page * CleanReadPageBytes;
                if (read.Stamp != Gpu.Direct.GuestChangeStamps.OfPage(read.Page) || HasPendingMemoryPublication(address, CleanReadPageBytes) ||
                    hostWrites.WrittenSince(address, CleanReadPageBytes, reads.HostWrites) ||
                    (pending is not null && pending.MayHavePending(address, CleanReadPageBytes)) || _bufferCache.MayHaveGpuDirtyPages(address, CleanReadPageBytes) ||
                    (read.Clean && IsGpuOwnedForCleanRead(address, CleanReadPageBytes)))
                {
                    return false;
                }
            }

            return true;
        }

        private bool CompareCleanTicketPages(ResolveReadLog reads, ref int index, ref ulong uncleanPage)
        {
            if (index == reads.Count || _guestBacking is not { } backing || !backing.TryEnterBackingAliasAccess(out var lease)) return true;
            try
            {
                var page = ulong.MaxValue;
                byte* alias = null;
                var imagesTested = false;
                for (; index < reads.Count; index++)
                {
                    var bytes = reads.Bytes(index, out var address);
                    if (alias == null || address - page >= CleanReadPageBytes || address - page + (ulong)bytes.Length > CleanReadPageBytes)
                    {
                        if (!TryGetCleanReadPage(address, (ulong)bytes.Length, out page, out _) || page == uncleanPage) return true;
                        if (!TryGetCleanTicketPage(page, out alias))
                        {
                            uncleanPage = page;
                            return true;
                        }

                        imagesTested = false;
                    }

                    if (reads.IsClean(index) && !imagesTested)
                    {
                        if (_imageCache.HasGpuModifiedImageBytes(page, CleanReadPageBytes)) return true;
                        imagesTested = true;
                    }

                    if (!new ReadOnlySpan<byte>(alias + (address - page), bytes.Length).SequenceEqual(bytes)) return false;
                }

                return true;
            }
            finally
            {
                backing.ExitBackingAliasAccess(lease);
            }
        }

        private bool TryGetCleanTicketPage(ulong page, out byte* alias)
        {
            alias = null;
            if (HasPendingMemoryPublication(page, CleanReadPageBytes)) return false;
            if (!IsCleanReadPage(page, CleanReadPageBytes))
            {
                NoteCleanReadPage(page, CleanReadPageBytes);
                if (!IsCleanReadPage(page, CleanReadPageBytes)) return false;
            }

            return TryGetAliasPointer(page, CleanReadPageBytes, out alias);
        }

        private bool ValidateTicketRead(ResolveReadLog reads, int index)
        {
            Span<byte> current = stackalloc byte[256];
            var thread = _commandThread;
            var bytes = reads.Bytes(index, out var address);
            var size = (ulong)bytes.Length;
            // A queued fill or copy over the range, or a store, may have been queued after the ticket read and not run
            // yet, so raw guest memory still matches: a fill refuses the ticket, and stores are read through the overlay,
            // the view the serial rebind reads. The lock-free MayHavePending filters the locked pending-write query. A clean
            // read is checked again with the command thread's clean test, which also refuses a page a GPU write may own and an
            // image's GPU-modified bytes: the serial rebind would see that read refused and could take another branch.
            // The render thread makes a write GPU-owned before it releases the write's pending mark or retires its queued
            // range, so ownership is tested again after the pending and queued states: a write that retires between the
            // two ownership tests is refused as GPU-owned, and one a resolve worker marks before the pending test as pending.
            if (HasPendingMemoryPublication(address, size) || IsGpuOwnedForWorkerRead(address, size) ||
                (reads.IsClean(index) && IsGpuOwnedForCleanRead(address, size)) ||
                (_translation.PendingWrites is { } pending && pending.MayHavePending(address, size) &&
                 pending.HasPendingBetween(address, size, pending.Released, long.MaxValue)) ||
                (thread is not null && (thread.HasShadowBefore(address, size, long.MaxValue) || thread.HasPendingRange(address, size))) ||
                IsGpuOwnedForWorkerRead(address, size) || (reads.IsClean(index) && IsGpuOwnedForCleanRead(address, size)))
            {
                return false;
            }

            var rented = bytes.Length > current.Length ? ArrayPool<byte>.Shared.Rent(bytes.Length) : null;
            try
            {
                var now = rented is null ? current[..bytes.Length] : rented.AsSpan(0, bytes.Length);
                var read = thread is not null && thread.HasPendingStores(address, size)
                    ? thread.ReadOverlay(address, now)
                    : _guestMemory.TryRead(address, now);
                if (!read || !now.SequenceEqual(bytes))
                {
                    return false;
                }
            }
            finally
            {
                if (rented is not null) ArrayPool<byte>.Shared.Return(rented);
            }

            return true;
        }

        // A read for a draw resolving ahead of the stream: a range earlier GPU work may still write
        // sends the draw to the stream thread; everything else reads with the stores before it applied.
        private bool ReadOnResolveWorker(ulong address, Span<byte> destination)
        {
            var size = (ulong)destination.Length;
            var worker = _resolveWorker!;
            worker.Reads.BeginRead(address, destination.Length);
            if (HasPendingMemoryPublication(address, size))
            {
                throw new SerialResolveRequiredException("pending publication read");
            }

            if (IsCleanReadPage(address, size) && TryReadAliasBytes(address, destination))
            {
                worker.Reads.Add(address, destination);
                return true;
            }

            if (!_guestMemory.CanRead(address, size))
            {
                return RefuseOnTicketWorker("unreadable");
            }

            if (TryReadShadowForWorker(address, destination))
            {
                RefuseOnTicketWorker("shadow");
                return true;
            }

            if (IsGpuOwnedForWorkerRead(address, size))
            {
                if (TryReadCopiedForWorker(address, destination)) return true;
                worker.Reads.Blocked = new(address, size);
                throw new SerialResolveRequiredException("gpu owned read");
            }

            // A write that has run between the two tests is owned by now.
            if (IsPendingForWorker(address, size) || IsGpuOwnedForWorkerRead(address, size))
            {
                throw new SerialResolveRequiredException(PendingReadReason(address, size, worker.Sequence));
            }

            if (!_commandThread!.ReadOverlayBefore(address, destination, worker.Sequence))
            {
                return RefuseOnTicketWorker("overlay");
            }

            worker.Reads.Add(address, destination);
            NoteCleanReadPage(address, size);
            return true;
        }

        // A known GPU write before the draw serves the read as it does on the stream thread; a write
        // marked between the two makes the known bytes stale, so the draw resolves in order instead.
        private bool TryReadShadowForWorker(ulong address, Span<byte> destination)
        {
            var sequence = _resolveWorker!.Sequence;
            if (!_commandThread!.TryReadShadowBefore(address, destination, sequence, out var shadowSequence, out var shadowSource))
            {
                return false;
            }

            if (_translation.PendingWrites is { } pending && pending.HasPendingBetween(address, (ulong)destination.Length, shadowSequence, sequence))
            {
                throw new SerialResolveRequiredException("shadowed pending write read");
            }

            if (_commandThread.HasPendingRangeBetween(address, (ulong)destination.Length, shadowSequence, sequence) || _commandThread.HasRun(shadowSequence))
            {
                throw new SerialResolveRequiredException("shadowed pending range read");
            }

            AgcExports.NoteWorkerShadowRead((int)shadowSource);
            return true;
        }

        // What a copy of the stream brought there, unless something queued in front of the draw writes there. The stream's thread no longer asks the GPU for such bytes,
        // so without them the draw would be resolved in order. As with a known write, they are not in the log of the reads, and a ticket is refused.
        private bool TryReadCopiedForWorker(ulong address, Span<byte> destination)
        {
            var (size, sequence) = ((ulong)destination.Length, _resolveWorker!.Sequence);
            if (IsPendingForWorker(address, size) || _commandThread!.HasPendingRangeBetween(address, size, 0, sequence) ||
                !_commandThread.TryReadCopied(address, destination, sequence) || TryRefuseStrictRead()) return false;
            RefuseOnTicketWorker("copied");
            return true;
        }

        private static readonly string[] PendingReadReasons =
            [.. Enum.GetNames<Gpu.Rendering.PendingWriteKind>().Select(static name => "pending write read " + name.ToLowerInvariant())];

        private string PendingReadReason(ulong address, ulong size, long sequence)
        {
            if (!RenderPhaseProfile.Enabled)
            {
                return "pending write read";
            }

            if (_translation.PendingWrites is { } pending && pending.KindBetween(address, size, pending.Released, sequence) is { } kind)
            {
                return PendingReadReasons[(int)kind];
            }

            return "pending write read shadow";
        }

        // For readers ahead of the render thread.
        internal bool IsGpuOwnedForWorkerRead(ulong address, ulong size) => _bufferCache.HasNewerBytes(address, size);

        // As IsGpuOwnedForCleanRead by whole pages, which a worker cannot bring back.
        private bool IsGpuOwnedForWorkerCleanRead(ulong address, ulong size)
        {
            var page = address & ~(CleanReadPageBytes - 1);
            return IsGpuOwnedForWorkerRead(page, ((address + size + CleanReadPageBytes - 1) & ~(CleanReadPageBytes - 1)) - page);
        }

        private bool IsPendingForWorker(ulong address, ulong size)
        {
            var sequence = _resolveWorker!.Sequence;
            return (_translation.PendingWrites is { } pending && pending.MayHavePending(address, size) &&
                    pending.HasPendingBetween(address, size, pending.Released, sequence)) ||
                _commandThread!.HasShadowBefore(address, size, sequence);
        }

        // Items run in batches; completions are collected between them so blocked waits retry.
        private const int CommandItemBatch = 256;

        // Work submitted to the GPU has not completed. The frame pacer asks while the stream waits on a label, when the render
        // thread may be idle, so it polls the timeline itself; a failed poll answers no, which keeps the pacer's old rule.
        private static bool GpuWorkOutstanding(SharpEmu.Libs.Gpu.Scheduling.TickTimeline timeline)
        {
            var last = timeline.LastSubmittedTick;
            if (timeline.IsTickComplete(last))
            {
                return false;
            }

            try
            {
                timeline.RefreshCompletedTick();
            }
            catch (Exception)
            {
                return false;
            }

            return !timeline.IsTickComplete(last);
        }

        private void RunCommandStreamSlices(long renderWorkDeadline, bool yieldForPresentation = false)
        {
            if (_commandThread is null)
            {
                _commandThread = new CommandThread(this, _commandStream, _guestMemory, RunDeferredWork, RunCommandSlice);
                _bufferCache.ObservationGated = true;
                _betweenCommandItems = RunRelayBetweenCommandItems;
                _translation.Sink = _commandThread;
                _commandThread.Start();
                if (GuestFramePacer.MinGuestFps > 0)
                {
                    var producer = _commandThread;
                    var timeline = _scheduler.Timeline;
                    _framePacer = new GuestFramePacer(() => producer.Producing, GuestFramePacer.MinGuestFps,
                        () => producer.Blocked && GpuWorkOutstanding(timeline));
                    Console.Error.WriteLine(FormattableString.Invariant(
                        $"[LOADER][INFO] Guest frame pacer: the guest clock holds once a frame takes longer than {1000 / GuestFramePacer.MinGuestFps:F0} ms (SHARPEMU_MIN_GUEST_FPS={GuestFramePacer.MinGuestFps})"));
                }
            }

            var thread = _commandThread;
            for (;;)
            {
                using (RenderPhaseProfile.Measure(RenderPhaseProfile.Phase.Collect))
                {
                    CollectCompletedGuestSubmissions(waitForOldest: false);
                }

                if (yieldForPresentation)
                {
                    if (_queuedPresent is { Completed: true, NeedsAttention: true }) break;
                    lock (_gate)
                    {
                        if (HasReadyPresentationLocked()) break;
                    }
                }

                int ran;
                using (RenderPhaseProfile.Measure(RenderPhaseProfile.Phase.CommandStream))
                {
                    ran = thread.RunBatch(renderWorkDeadline, CommandItemBatch, _betweenCommandItems!);
                }

                if (ran == 0 || System.Diagnostics.Stopwatch.GetTimestamp() >= renderWorkDeadline)
                {
                    break;
                }
            }
            if (_scheduler.SubmissionsHeld) _scheduler.HandOff(_scheduler.CurrentTick - 1);
            else _scheduler.SubmitDeferred();
        }

        private SliceResult RunCommandSlice() => _commandStream.ProcessOne();

        private void RunDeferredWork(AgcExports.DeferredWork work)
        {
            if (work is AgcExports.GlobalBarrierWork)
            {
                EmitGlobalBarrier();
                return;
            }

            using var translationScope = RenderPhaseProfile.MeasureDetail(work.IsDispatch
                ? RenderPhaseProfile.Phase.CommandDispatchTranslation
                : RenderPhaseProfile.Phase.CommandDrawTranslation);
            var started = VideoOutExports.LogFrameRate ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            try
            {
                _translation.RunDeferred(work);
            }
            finally
            {
                if (VideoOutExports.LogFrameRate) Interlocked.Add(ref _perfDrawTicks, System.Diagnostics.Stopwatch.GetTimestamp() - started);
            }
        }

        private void RunRelayBetweenCommandItems()
        {
            _bufferCache.PumpEagerReadbacks();
            if (_relay.HasPendingCommands)
            {
                using var relayScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.QueueRelay);
                _relay.RunPendingCommands();
            }
        }

        private DrainingWriteMemory? _commandMemory;

        ICpuMemory ICommandStreamHost.Memory => _commandMemory ??= new DrainingWriteMemory(_guestMemory, this);

        // On the command stream thread a store is queued behind the work before it and reads see
        // the queued stores.
        private sealed class DrainingWriteMemory(ICpuMemory inner, Presenter presenter) : ICpuMemory, ICpuMemoryWrapper
        {
            public ICpuMemory Inner => inner;

            public bool TryRead(ulong virtualAddress, Span<byte> destination)
            {
                if (presenter.OnResolveWorker)
                    return presenter.ReadOnResolveWorker(virtualAddress, destination);
                if (presenter.HasPendingMemoryPublication(virtualAddress, (ulong)destination.Length))
                {
                    if (presenter.TryReadHeldWrite(virtualAddress, destination)) return true;
                    presenter.CompleteOverlappingPublications(virtualAddress, (ulong)destination.Length);
                }
                return presenter.OnCommandThread
                    ? presenter._commandThread!.ReadOverlay(virtualAddress, destination)
                    : inner.TryRead(virtualAddress, destination);
            }

            public bool TryWrite(ulong virtualAddress, ReadOnlySpan<byte> source)
            {
                presenter.CompleteOverlappingPublications(virtualAddress, (ulong)source.Length);
                if (presenter.OnCommandThread)
                {
                    presenter._commandThread!.PostWrite(virtualAddress, source);
                    return true;
                }
                presenter._bufferCache?.ApplyPendingGpuProtections();
                return inner.TryWrite(virtualAddress, source);
            }

            public bool TryCompare(ulong virtualAddress, ReadOnlySpan<byte> expected, out bool equal)
            {
                if (presenter.OnResolveWorker)
                {
                    // The read fallback tracks the bytes for validation and defers pending publications to the stream thread.
                    equal = false;
                    return false;
                }

                if (presenter.OnCommandThread)
                {
                    var bytes = expected.ToArray();
                    var compared = false;
                    var result = presenter._commandThread!.Run(() => TryCompare(virtualAddress, bytes, out compared));
                    equal = compared;
                    return result;
                }

                presenter.CompleteOverlappingPublications(virtualAddress, (ulong)expected.Length);
                return inner.TryCompare(virtualAddress, expected, out equal);
            }

            public bool TryCopy(ulong destinationAddress, ulong sourceAddress, ulong length)
            {
                if (presenter.OnCommandThread)
                {
                    return presenter._commandThread!.Run(() => TryCopy(destinationAddress, sourceAddress, length));
                }

                presenter.CompleteOverlappingPublications(destinationAddress, length);
                presenter.CompleteOverlappingPublications(sourceAddress, length);
                return inner.TryCopy(destinationAddress, sourceAddress, length);
            }

            public bool TryScanCString(ulong address, byte needle, bool findLast, ulong maxLength, out ulong match) =>
                inner.TryScanCString(address, needle, findLast, maxLength, out match);

            public bool CanRead(ulong address, ulong size) => inner.CanRead(address, size);

            public string DescribeReadRange(ulong address, ulong size) => inner.DescribeReadRange(address, size);
        }

        private static string ReadSite()
        {
            foreach (var frame in new System.Diagnostics.StackTrace(2, false).GetFrames())
            {
                if (frame.GetMethod() is { DeclaringType: { } type } method &&
                    type.Name.StartsWith(nameof(SharpEmu.Libs.Gpu.GpuCommands.GpuCommandInterpreter), StringComparison.Ordinal) &&
                    method.Name is not ("ReadDword" or "ReadQword" or "ReadBytes" or "ReadWaitOperand" or "TryReadCommand" or
                        "ObtainPacketWindow" or "ReadPayload" or "ReadBehindEarlierWork"))
                {
                    return method.Name;
                }
            }

            return "unknown";
        }

        // The rest of the command buffer a command read starts into (TryReadCommandSpan), for the round trip that read may
        // make; zero bytes outside such a read. Command thread only.
        private ulong _commandSpanAddress;
        private ulong _commandSpanBytes;

        // Round trips that brought the rest of a command buffer in, for the slice report (command_span_syncs=).
        private static long _commandSpanSyncs;

        internal static long TakeCommandSpanSyncs() => Interlocked.Exchange(ref _commandSpanSyncs, 0);

        public bool TryReadCommandSpan(ulong address, Span<byte> destination, ulong spanBytes, bool operand)
        {
            if (!OnCommandThread || spanBytes <= (ulong)destination.Length)
            {
                return operand ? TryReadGuestOperand(address, destination) : TryReadGuest(address, destination);
            }

            _commandSpanAddress = address;
            _commandSpanBytes = Math.Min(spanBytes, GpuCommandInterpreter.MaxCommandSpanBytes);
            try
            {
                return operand ? TryReadGuestOperand(address, destination) : TryReadGuest(address, destination);
            }
            finally
            {
                _commandSpanBytes = 0;
            }
        }

        // Before the round trip or download that a command read makes: the rest of its command buffer comes in too,
        // publications (on the render thread) first and then the GPU-written bytes, as the reads of its packets would bring
        // them in one by one. A range the guest cannot read is left to those reads.
        private void SynchronizeCommandSpan(ulong address, ulong size)
        {
            if (!_guestMemory.CanRead(address, size))
            {
                return;
            }

            using var syncScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.CommandMemorySync);
            if (HasPendingMemoryPublication(address, size))
            {
                CompleteOverlappingPublications(address, size);
            }

            if (_bufferCache.MayHaveGpuDirtyPages(address, size))
            {
                Interlocked.Increment(ref _commandSpanSyncs);
                // A failed download leaves the pages GPU-dirty; each read of them then fails as it did before.
                _ = _bufferCache.TrySynchronizeCpuReadRange(address, size,
                    SharpEmu.HLE.GuestMemory.GuestMemoryProfile.ReadbackSource.CommandMemoryRead);
            }
        }

        // The read a round trip runs on the render thread (RunRenderRead). The command thread sets it before it waits for the
        // round trip and reads the result after, one round trip at a time, so a round trip allocates no buffer or closure.
        private byte[] _renderReadBuffer = new byte[256];
        private ulong _renderReadAddress;
        private int _renderReadLength;
        private RenderReadSource _renderReadSource;
        private ulong _renderReadSpanAddress;
        private ulong _renderReadSpanBytes;
        private bool _renderReadResult;
        private Action? _runRenderRead;

        private void RunRenderRead()
        {
            if (_renderReadSpanBytes != 0)
            {
                SynchronizeCommandSpan(_renderReadSpanAddress, _renderReadSpanBytes);
            }

            var buffer = _renderReadBuffer.AsSpan(0, _renderReadLength);
            _renderReadResult = TryReadGuest(_renderReadAddress, buffer, _renderReadSource);
        }

        // A read the render thread runs after everything queued before it, for the command thread.
        private bool ReadOnRenderThread(ulong address, Span<byte> destination, RenderReadSource source, bool publication)
        {
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            if (_renderReadBuffer.Length < destination.Length)
            {
                _renderReadBuffer = new byte[Math.Max(destination.Length, _renderReadBuffer.Length * 2)];
            }

            _renderReadAddress = address;
            _renderReadLength = destination.Length;
            _renderReadSource = source;
            _renderReadSpanAddress = _commandSpanAddress;
            _renderReadSpanBytes = _commandSpanBytes;
            _commandSpanBytes = 0;
            _renderReadResult = false;
            _commandThread!.Run(_runRenderRead ??= RunRenderRead);
            var read = _renderReadResult;
            _renderReadBuffer.AsSpan(0, destination.Length).CopyTo(destination);
            NoteReadRoundTrip(System.Diagnostics.Stopwatch.GetTimestamp() - started, address, source, publication);
            return read;
        }

        // A round trip the command thread made for a read, in the round trip tallies.
        private static void NoteReadRoundTrip(long elapsed, ulong address, RenderReadSource source, bool publication)
        {
            Diagnostics.CommandThreadTally.NoteRoundTrip(elapsed);
            RoundTripTotals.NoteRead((int)source * 2 + (publication ? 0 : 1), elapsed, address, ReadSite());
            if (!publication) Gpu.Pipelines.ShaderProgramCache.NoteGpuWait();
        }

        // Command memory and polled labels: pages with a pending publication go through the render thread, the
        // rest is read here with the stream's queued stores applied.
        private bool ReadOnCommandThread(ulong address, Span<byte> destination, RenderReadSource source = RenderReadSource.Memory)
        {
            var size = (ulong)destination.Length;
            if (HasPendingMemoryPublication(address, size))
            {
                return TryReadHeldWrite(address, destination) || ReadOnRenderThread(address, destination, source, publication: true);
            }

            if (IsCleanReadPage(address, size) && TryReadAliasBytes(address, destination))
            {
                RenderPhaseProfile.RecordCleanRead(hit: true);
                return true;
            }

            RenderPhaseProfile.RecordCleanRead(hit: false);
            if (!_guestMemory.CanRead(address, size))
            {
                return false;
            }

            var thread = _commandThread!;
            if (TryReadKnownWrite(address, destination) || thread.TryReadQueuedStore(address, destination)) return true;
            thread.WaitForPendingRange(address, size);
            AwaitPendingGpuWrite(address, size);
            // The words of a resource are read as in IsGpuOwnedForResidentRead.
            if (source == RenderReadSource.Word ? _bufferCache.HasGpuDirtyBytes(address, size) : HasDirtyCommandBytes(address, size))
            {
                if (thread.TryReadCopied(address, destination)) return true;
                if (!TryDownloadOnCommandThread(address, size, source)) return ReadOnRenderThread(address, destination, source, publication: false);
            }

            if (!thread.ReadOverlay(address, destination))
            {
                return false;
            }

            NoteCleanReadPage(address, size);
            return true;
        }

        // The bytes of a queued write that are known, unless something queued behind it writes the range too.
        private bool TryReadKnownWrite(ulong address, Span<byte> destination)
        {
            var size = (ulong)destination.Length;
            if (!_commandThread!.TryReadShadow(address, destination, out var sequence, out var source))
            {
                if (!_commandThread.TryReadPendingFill(address, destination, out sequence) ||
                    _translation.PendingWrites?.HasUnplacedAfter(sequence) == true) return false;
                source = CommandThread.ShadowSource.Fill;
            }

            if (HasQueuedWriteAfter(address, size, sequence) || _commandThread.HasRun(sequence)) return false;
            Diagnostics.CommandThreadTally.NoteShadowRead((int)source);
            return true;
        }

        // No queued item writes the range any more, so it downloads as for a guest read, without waiting for the items the
        // render thread still holds, unless one of them may turn out to write it. The rest of the command buffer comes in first,
        // unless a publication there is pending.
        private bool TryDownloadOnCommandThread(ulong address, ulong size, RenderReadSource source)
        {
            if (_translation.PendingWrites is { HasUnplaced: true })
            {
                return false;
            }

            if (_commandSpanBytes != 0)
            {
                if (HasPendingMemoryPublication(_commandSpanAddress, _commandSpanBytes))
                {
                    return false;
                }

                SynchronizeCommandSpan(_commandSpanAddress, _commandSpanBytes);
            }

            return _bufferCache.TrySynchronizeCpuRead(address, size, ReadbackSourceFor(source));
        }

        private static SharpEmu.HLE.GuestMemory.GuestMemoryProfile.ReadbackSource ReadbackSourceFor(RenderReadSource source) =>
            source == RenderReadSource.Word
                ? SharpEmu.HLE.GuestMemory.GuestMemoryProfile.ReadbackSource.ShaderResourceRead
                : SharpEmu.HLE.GuestMemory.GuestMemoryProfile.ReadbackSource.CommandMemoryRead;

        private void AwaitPendingGpuWrite(ulong address, ulong size)
        {
            if (_translation.PendingWrites is { } pending && pending.TryGetPending(address, size, out var sequence))
            {
                _commandThread!.WaitPending(sequence);
            }
        }

        private bool HasQueuedWriteAfter(ulong address, ulong size, long afterSequence) =>
            (_translation.PendingWrites is { } pending && pending.TryGetPending(address, size, out var sequence) && sequence > afterSequence) ||
            _commandThread!.HasPendingRangeAfter(address, size, afterSequence);

        private bool IsPendingOnCommandThread(ulong address, ulong size) =>
            (_translation.PendingWrites is { } pending && pending.TryGetPending(address, size, out _)) || _commandThread!.HasShadow(address, size);

        public bool HasGpuWrittenCommandData(ulong address, ulong size) =>
            HasPendingMemoryPublication(address, size) ||
            (_translation.PendingWrites is { } pending && pending.HasPending(address, size)) ||
            (OnCommandThread && (_commandThread!.HasShadow(address, size) || _commandThread.HasPendingRangeAfter(address, size, 0))) ||
            HasDirtyCommandBytes(address, size);

        // A queued store through a device address has no place yet: it may be meant for the packets.
        private bool HasDirtyCommandBytes(ulong address, ulong size) => _bufferCache.MayHaveGpuDirtyPages(address, size) &&
            (_translation.PendingWrites is { HasUnplaced: true } ? _bufferCache.HasGpuDirtyBytes(address, size) : _bufferCache.HasNewerBytes(address, size));

        public bool TryReadGuestWaitOperand(ulong address, Span<byte> destination) =>
            OnCommandThread ? ReadOnCommandThread(address, destination, RenderReadSource.Wait) : TryReadGuestOperand(address, destination);

        public bool TryPeekGuest(ulong address, Span<byte> destination) => TryPeekResidentGuestBytes(address, destination);

        public Task? BeginGuestReadback(ulong address, ulong size)
        {
            if (!OnCommandThread || !_bufferCache.WaitsForReadbacksOffQueue)
            {
                return null;
            }

            var landed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            // Behind the queued work, so the writers are recorded. A thread of its own waits for the GPU, as a guest thread does after a
            // read fault: neither the render thread nor the other queues stand still for it.
            _commandThread!.Post(() => new Thread(() =>
            {
                try
                {
                    // A readback that fails leaves the bytes with the GPU; the read behind it then reports why.
                    _ = _bufferCache.TrySynchronizeCpuRead(address, size,
                        SharpEmu.HLE.GuestMemory.GuestMemoryProfile.ReadbackSource.CommandMemoryRead);
                }
                finally
                {
                    landed.SetResult();
                    _commandStream.NotifyPublicationCompleted();
                }
            }) { IsBackground = true, Name = "SharpEmu operand readback" }.Start());
            return landed.Task;
        }

        public bool TryPeekWaitOperand(int queueId, ulong address, Span<byte> destination)
        {
            if (!OnCommandThread || _pendingFlipDecision is not null ||
                !_guestPublications.TryOverlayLabels(queueId, address, destination, out var covered, out _)) return false;
            if (covered == (1 << destination.Length) - 1) return true;
            var size = (ulong)destination.Length;
            return covered == 0 && !HasGpuWrittenCommandData(address, size) && _guestMemory.CanRead(address, size) &&
                _commandThread!.ReadOverlay(address, destination);
        }

        internal static readonly bool ReadbacksOff =
            string.Equals(Environment.GetEnvironmentVariable("SHARPEMU_GPU_READBACKS"), "off", StringComparison.OrdinalIgnoreCase);

        public bool TryReadGuestWaitOperand(ulong address, Span<byte> destination, bool allowStale, out bool stale)
        {
            stale = false;
            if (allowStale && ReadbacksOff && OnCommandThread && TryReadStaleOnCommandThread(address, destination))
            {
                stale = true;
                return true;
            }

            return TryReadGuestWaitOperand(address, destination);
        }

        private bool TryReadStaleOnCommandThread(ulong address, Span<byte> destination)
        {
            var size = (ulong)destination.Length;
            var needsRenderThread = HasPendingMemoryPublication(address, size) ||
                _bufferCache.MayHaveGpuDirtyPages(address, size) && _bufferCache.HasGpuDirtyBytes(address, size);
            return needsRenderThread && _commandThread!.ReadOverlay(address, destination);
        }

        public bool TryReadGuestOperand(ulong address, Span<byte> destination) => TryReadGuest(address, destination, RenderReadSource.Operand);

        public bool TryReadGuest(ulong address, Span<byte> destination) => TryReadGuest(address, destination, RenderReadSource.Memory);

        private bool TryReadGuest(ulong address, Span<byte> destination, RenderReadSource source)
        {
            if (OnResolveWorker)
            {
                return ReadOnResolveWorker(address, destination);
            }

            if (OnCommandThread)
            {
                return ReadOnCommandThread(address, destination, source);
            }

            using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.CommandMemorySync))
            {
                if (HasPendingMemoryPublication(address, (ulong)destination.Length))
                    CompleteOverlappingPublications(address, (ulong)destination.Length);
                if (!_bufferCache.TrySynchronizeCpuRead(address, (ulong)destination.Length, ReadbackSourceFor(source)))
                {
                    return false;
                }
            }

            using var readScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.CommandMemoryRead);
            return _guestMemory.TryRead(address, destination);
        }

        public void RunPendingCommands()
        {
            // With the stream on its own thread the render thread runs them between its items.
            if (OnCommandThread || !_relay.HasPendingCommands)
            {
                return;
            }

            using var relayScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.QueueRelay);
            _relay.RunPendingCommands();
        }

        public void BeginSubmission(int queueId, ulong submissionId)
        {
            if (OnCommandThread)
            {
                // The translation state belongs to this thread; the queue context to the render thread.
                _translation.BeginSubmission(queueId, submissionId, _commandStream.GetInterpreter(queueId));
                // Workers use queue-independent recording buffers. The join binds their
                // submission context and adopts occlusion queries on the render thread.
                _commandThread!.PostSubmissionContext(() => BeginSubmissionContext(queueId, submissionId));
                return;
            }
            BeginSubmissionContext(queueId, submissionId);
            _translation.BeginSubmission(queueId, submissionId, _commandStream.GetInterpreter(queueId));
        }

        private void BeginSubmissionContext(int queueId, ulong submissionId)
        {
            if (_occlusionQueueId != queueId)
                _recording?.EndRendering();
            _occlusionQueueId = queueId;
            _imageCache.SetMetadataTraceSubmission(queueId, submissionId);
            using var contextScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.QueueContext);
            _activeGuestQueue = new VulkanGuestQueueIdentity(_commandQueueNames[queueId], submissionId);
            BindSubmissionContext(_activeGuestQueue);
            _ = CurrentRecordingBuffer();
        }

        public void Flush()
        {
            if (OnCommandThread)
            {
                _commandThread!.Post(Flush);
                return;
            }
            using var flushScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.Flush);
            FlushBatchedGuestCommands();
        }

        public void FlushSlice()
        {
            if (OnCommandThread)
            {
                _commandThread!.PostBetweenSegments(FlushSlice);
                return;
            }

            using var flushScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.Flush);
            FlushGuestBatch(deferSubmit: true);
        }

        // The guest reuses the frame's memory (descriptor tables, rings) once the boundary returns,
        // so the draws queued before it are recorded first.
        public void FlushFrame()
        {
            BufferUploadProfile.NoteGuestFrameLead(++_framesEnded - _bufferCache.FrameTicks.CompletedFrame(_scheduler.CompletedTick));
            if (OnCommandThread)
            {
                _commandThread!.Post(EndFrame);
                return;
            }

            EndFrame();
        }

        private long _framesEnded;

        public bool TryDeferFrameBoundary(Action acknowledge)
        {
            if (!OnCommandThread || _commandThread!.Executed >= _lastAsyncFlipSequence) return false;
            FlushFrame();
            _commandThread.Post(acknowledge);
            return true;
        }

        private void EndFrame()
        {
            Flush();
            _bufferCache.FrameTicks.NoteFrameSubmitted(_scheduler.CurrentTick - 1);
        }

        public void FlushAndWait()
        {
            if (OnCommandThread)
            {
                _commandThread!.Run(FlushAndWait);
                return;
            }
            using var waitScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.CommandGpuWait);
            _ = CurrentRecordingBuffer();
            _scheduler.FlushAndWait();
            CollectCompletedGuestSubmissions(waitForOldest: false);
        }

        public void SynchronizeGpu()
        {
            if (OnCommandThread)
            {
                _commandThread!.Run(SynchronizeGpu);
                return;
            }
            using var waitScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.CommandGpuWait);
            _ = CurrentRecordingBuffer();
            _scheduler.Finish();
            CollectCompletedGuestSubmissions(waitForOldest: false);
        }

        public void RunGarbageCollector()
        {
            if (OnCommandThread)
            {
                _commandThread!.Post(RunGarbageCollector);
                return;
            }
            RunGuestCacheCollection(endsFrame: false);
        }

        public void NoteGuestSync()
        {
            _commandThread?.OrderDispatches();
            _translation.NoteGuestSync();
            if (_commandThread is null) _recording?.NoteGuestSyncs(_translation.GuestSyncs);
        }

        public void EmitGlobalBarrier()
        {
            if (OnCommandThread)
            {
                _commandThread!.EnqueueDeferred(AgcExports.GlobalBarrierWork.Instance, isDraw: false);
                return;
            }

            Recording.RecordGuestCacheFlush();
        }

        internal void RecordGlobalBarrier(CommandBuffer commandBuffer)
        {
            var barrier = new MemoryBarrier2
            {
                SType = StructureType.MemoryBarrier2,
                SrcAccessMask = AccessFlags2.MemoryWriteBit,
                DstAccessMask = AccessFlags2.MemoryReadBit | AccessFlags2.MemoryWriteBit,
            };
            VulkanSynchronization.PipelineBarrier(_vk,
                commandBuffer,
                PipelineStageFlags.AllCommandsBit,
                PipelineStageFlags.AllCommandsBit,
                0,
                1,
                &barrier,
                0,
                null,
                0,
                null, BarrierSource.Global);
        }

        // A small fill writes known bytes, so it can go through a slice as a store does.
        private static readonly bool SmallFillsAsStores = Environment.GetEnvironmentVariable("SHARPEMU_SMALL_FILL_STORES") != "0";

        public void FillBuffer(ulong address, ulong size, uint value, bool isGds)
        {
            if (OnCommandThread)
            {
                (var held, _heldTransfer) = (_heldTransfer, null);
                var aligned = ((address | size) & 3) == 0;
                if (held is not null && aligned && size <= MaxForwardedBytes) TryTakePayload(held, address, value);
                uint[]? words = null;
                if (!isGds && size != 0 && size <= CommandThread.SmallTransferBytes && aligned)
                {
                    words = new uint[size / sizeof(uint)];
                    Array.Fill(words, value);
                    if (held is null && SmallFillsAsStores && KernelWritePolicy.TryPost(this, address, words) == SharpEmu.Libs.Gpu.Pipelines.KernelWriteRefusal.None)
                    {
                        return;
                    }
                }

                var sequence = _commandThread!.PostRange(() =>
                {
                    if (HoldTransfer(held, onGpu: !aligned, address, value)) return;
                    FillBuffer(address, size, value, isGds);
                    if (held is not null) _bufferCache.ApplyPendingGpuProtections();
                }, address, isGds ? 0 : size, CommandThread.RangeKind.Fill, aligned && !isGds ? value : null);
                if (held is not null) held.Sequence = sequence;
                if (words is not null)
                {
                    _commandThread.NoteKnownWrite(new SharpEmu.Libs.Gpu.Rendering.KnownGpuWrite(address, words, words.Length), sequence, CommandThread.ShadowSource.Fill);
                    Diagnostics.CommandThreadTally.NoteSmallTransfer(copy: false);
                }

                return;
            }
            using var transferScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.CommandMemoryTransfer);
            // Transfers the buffer cache completes in guest memory leave the rendering scope open;
            // its GPU paths end the scope before they record.
            EnsureBatchedGuestCommands();
            _bufferCache.FillBuffer(address, size, value, isGds);
        }

        public void CopyBuffer(ulong destination, ulong source, ulong size, bool destinationIsGds, bool sourceIsGds)
        {
            if (OnCommandThread)
            {
                uint[]? words = null;
                // The words of an HTile are generated when the render thread gets to the copy, and the time of a clock is known by then, so nothing
                // stands in for them before.
                var known = !sourceIsGds && !NoteTimeRead(source, size) && !_imageCache.OverlapsRegisteredHtile(source, size);
                if (known && !destinationIsGds && size != 0 && size <= CommandThread.SmallTransferBytes && ((destination | size) & 3) == 0)
                {
                    var settled = new uint[size / sizeof(uint)];
                    if (TryReadSettledSource(source, System.Runtime.InteropServices.MemoryMarshal.AsBytes(settled.AsSpan())))
                    {
                        words = settled;
                    }
                }

                (var held, _heldTransfer) = (_heldTransfer, null);
                if (held is not null && known)
                {
                    if (size <= MaxForwardedBytes) TryTakePayload(held, source, null);
                    else if (TryCopyOnGpu(held, destination, source, size)) return;
                }

                var sequence = _commandThread!.PostRange(() =>
                {
                    if (HoldTransfer(held, onGpu: sourceIsGds, source)) return;
                    CopyBuffer(destination, source, size, destinationIsGds, sourceIsGds);
                    // What the queue stores next can land before this recording is submitted, and the processor then reads the target.
                    if (held is not null) _bufferCache.ApplyPendingGpuProtections();
                }, destination, destinationIsGds ? 0 : size, CommandThread.RangeKind.Copy);
                if (held is not null) held.Sequence = sequence;
                if (words is not null)
                {
                    _commandThread.NoteKnownWrite(new SharpEmu.Libs.Gpu.Rendering.KnownGpuWrite(destination, words, words.Length), sequence, CommandThread.ShadowSource.Copy);
                    Diagnostics.CommandThreadTally.NoteSmallTransfer(copy: true);
                }
                else if (known && !destinationIsGds)
                {
                    // Until the render thread gets to the copy, its target reads as its source.
                    _commandThread.NoteDeviceCopy(destination, source, size, sequence);
                }

                return;
            }
            using var transferScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.CommandMemoryTransfer);
            // Transfers the buffer cache completes in guest memory leave the rendering scope open;
            // its GPU paths end the scope before they record.
            EnsureBatchedGuestCommands();
            _bufferCache.CopyBuffer(destination, source, size, destinationIsGds, sourceIsGds);
        }

        // A large copy that is held back runs on the card and is through before what it follows has landed. Its target is closed to the processor until the card is done.
        private bool TryCopyOnGpu(PendingGuestPublications.Entry held, ulong destination, ulong source, ulong size)
        {
            if (destination == 0 || source == 0 || size > ulong.MaxValue - destination || size > ulong.MaxValue - source ||
                (source < destination + size && destination < source + size) || !IsPlainMemory(destination, size) || HasPendingMemoryPublication(source, size)) return false;
            held.Sequence = _commandThread!.PostRange(() =>
            {
                HoldTransfer(held, onGpu: true, source);
                using var transferScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.CommandMemoryTransfer);
                EnsureBatchedGuestCommands();
                _bufferCache.CopyBuffer(destination, source, size, dstGds: false, srcGds: false, onGpu: true);
                _bufferCache.ApplyPendingGpuProtections();
            }, destination, size, CommandThread.RangeKind.Copy);
            _commandThread.NoteDeviceCopy(destination, source, size, held.Sequence);
            return true;
        }

        public void TraceGuestWrite(string operation, ulong address, ulong size) =>
            _imageCache.TraceGuestWrite(operation, address, size);

        public void TraceWritersOf(string subject, ulong address, ulong size) =>
            _imageCache.TraceWritersOf(subject, address, size);

        public void TraceDrawTarget(string disposition, ulong address, ulong pixelShaderAddress, ulong vertexShaderAddress) =>
            _imageCache.TraceGuestWrite($"draw-target-{disposition}", address, 1, pixelShaderAddress, vertexShaderAddress);

        private bool TryReadSettledSource(ulong source, Span<byte> destination)
        {
            var size = (ulong)destination.Length;
            if (_commandThread!.HasPendingRange(source, size) || HasPendingMemoryPublication(source, size) || !IsCleanReadPage(source, size))
            {
                return false;
            }

            return TryReadAliasBytes(source, destination);
        }

        public void ReadGds(Span<uint> destination, uint wordOffset, uint wordCount)
        {
            if (OnCommandThread)
            {
                var words = new uint[destination.Length];
                _commandThread!.Run(() => ReadGds(words, wordOffset, wordCount));
                words.CopyTo(destination);
                return;
            }
            var gds = _bufferCache.GdsBuffer;
            var offset = (ulong)wordOffset * sizeof(uint);
            var size = (ulong)wordCount * sizeof(uint);
            var writer = gds.LastGpuWriteTickIn(offset, size);
            if (writer != 0 && !_scheduler.IsTickKnownComplete(writer)) _scheduler.Wait(writer);
            gds.Invalidate(offset, size);
            EndOfPipe.ReadGdsWords(gds.Mapped, destination, wordOffset, wordCount);
        }

        public void RecordEndOfPipe(in EndOfPipeWrite write)
        {
            if (OnCommandThread)
            {
                // These forms annotate the recording. The actual guest store has its own
                // ordered item, so only a landing needs one. Keep completion actions as cuts.
                var annotates = write.Kind is EndOfPipeWriteKind.Write32 or EndOfPipeWriteKind.Write64 or
                    EndOfPipeWriteKind.WriteBack32 or EndOfPipeWriteKind.WriteBack64 or
                    EndOfPipeWriteKind.ClockWrite or EndOfPipeWriteKind.ClockWriteBack;
                if (!annotates || write.Landing is not null)
                {
                    var queued = write;
                    Action record = () => RecordEndOfPipe(in queued);
                    if (annotates) _commandThread!.PostInSlice(record);
                    else _commandThread!.Post(record);
                }

                return;
            }
            using var completionScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.CommandEndOfPipe);
            EnsureBatchedGuestCommands();
            if (write.Kind == EndOfPipeWriteKind.InterruptOnly)
            {
                // The guest reads what the pass wrote as soon as it sees the interrupt, as behind a deferred label (RecordDeferredSignal).
                _imageCache?.FlushScheduledReadbacks();
                EnsureBatchedGuestCommands();
            }

            var buffer = _scheduler.Current;
            switch (write.Kind)
            {
                case EndOfPipeWriteKind.Write32:
                    _endOfPipe.RecordWrite32(write.SubmitId, buffer, write.Destination, (uint)write.Value);
                    break;
                case EndOfPipeWriteKind.Write64:
                    _endOfPipe.RecordWrite64(write.SubmitId, buffer, write.Destination, write.Value);
                    break;
                case EndOfPipeWriteKind.WriteBack32:
                    _endOfPipe.RecordWrite32WithWriteBack(write.SubmitId, buffer, write.Destination, (uint)write.Value);
                    break;
                case EndOfPipeWriteKind.WriteBack64:
                    _endOfPipe.RecordWrite64WithWriteBack(write.SubmitId, buffer, write.Destination, write.Value);
                    break;
                case EndOfPipeWriteKind.InterruptOnly:
                    _endOfPipe.QueueInterruptOnCompletion(buffer, write.EventId, write.ContextId);
                    break;
                case EndOfPipeWriteKind.Interrupt32:
                    _endOfPipe.RecordWrite32WithInterrupt(write.SubmitId, buffer, write.Destination, (uint)write.Value, write.EventId, write.ContextId);
                    break;
                case EndOfPipeWriteKind.Interrupt64:
                    _endOfPipe.RecordWrite64WithInterrupt(write.SubmitId, buffer, write.Destination, write.Value, write.EventId, write.ContextId);
                    break;
                case EndOfPipeWriteKind.InterruptWriteBack32:
                    _endOfPipe.RecordWrite32WithInterruptAndWriteBack(write.SubmitId, buffer, write.Destination, (uint)write.Value, write.EventId, write.ContextId);
                    break;
                case EndOfPipeWriteKind.InterruptWriteBack64:
                    _endOfPipe.RecordWrite64WithInterruptAndWriteBack(write.SubmitId, buffer, write.Destination, write.Value, write.EventId, write.ContextId);
                    break;
                case EndOfPipeWriteKind.GdsWrite32:
                    _endOfPipe.RecordGdsWrite32(write.SubmitId, buffer, write.Destination, write.GdsWordOffset, write.GdsWordCount);
                    break;
                case EndOfPipeWriteKind.ClockWrite:
                    _endOfPipe.RecordClockWrite(write.SubmitId, buffer, write.Destination);
                    break;
                case EndOfPipeWriteKind.ClockWriteBack:
                    _endOfPipe.RecordClockWriteWithWriteBack(write.SubmitId, buffer, write.Destination);
                    break;
                case EndOfPipeWriteKind.Flip:
                    _endOfPipe.RecordFlipCompletion(write.SubmitId, buffer, write.FlipHandle, write.FlipIndex, write.FlipMode, write.FlipArgument, write.FlipRequestId);
                    break;
                case EndOfPipeWriteKind.FlipWithWrite32:
                    _endOfPipe.RecordWrite32WithFlip(write.SubmitId, buffer, write.Destination, (uint)write.Value, write.FlipHandle, write.FlipIndex, write.FlipMode, write.FlipArgument, write.FlipRequestId);
                    break;
                case EndOfPipeWriteKind.FlipWithInterruptWriteBack32:
                    _endOfPipe.RecordWrite32WithInterruptWriteBackAndFlip(write.SubmitId, buffer, write.Destination, (uint)write.Value, write.FlipHandle, write.FlipIndex, write.FlipMode, write.FlipArgument, write.FlipRequestId, write.EventId);
                    break;
                default:
                    throw SubmissionScheduler.Fatal($"The end-of-pipe write kind is unknown: kind={write.Kind}.");
            }

            // SHARPEMU_END_OF_PIPE_SOFT_WAITS: the release completes with the recording it is in now; batching is unchanged.
            write.Landing?.Recorded(_scheduler.CurrentTick);
        }

        public void TriggerInterrupt(int eventId, uint contextId)
        {
            if (OnCommandThread)
            {
                _commandThread!.Post(() => TriggerInterrupt(eventId, contextId));
                return;
            }
            _endOfPipeEvents.TriggerInterrupt(eventId, contextId);
        }

        // The command thread admits flips. A reserved slot transfers to the presentation FIFO
        // under the same lock as ordered capture.
        private HashSet<ulong>? _uncapturedGpuFlips;
        private Exception? _flipCaptureFailure;
        private long _lastAsyncFlipSequence;

        // A render failure can stop the consumer before the posted capture even starts.
        private void AbortPendingFlipCaptures(Exception exception)
        {
            lock (_gate)
            {
                _flipCaptureFailure ??= exception;
                if (_uncapturedGpuFlips is not { Count: > 0 }) return;
            }
            _commandThread?.ReportFailure(exception);
            FailGuestPublications(exception);
        }

        // Ordered control callbacks execute on the parser. A port close or buffer unregister
        // must see every earlier capture finish.
        internal void RunOrderedVideoOutChange(Action work)
        {
            WaitForPendingFlipCapture();
            work();
        }

        public void WaitForPendingFlipCapture()
        {
            if (OnCommandThread) _commandThread!.WaitPending(_lastAsyncFlipSequence);
        }

        public bool HasFlipSlot()
        {
            lock (_gate)
            {
                return _pendingGuestImagePresentations.Count + (_uncapturedGpuFlips?.Count ?? 0) < MaxPendingGuestFlipVersions;
            }
        }

        public bool HasCpuFlipSlot() => HasFlipSlot() || _deviceLost || _window.IsMinimized;

        public bool IsFlipPictureWaiting(ulong requestId)
        {
            var waiting = false;
            lock (_gate)
            {
                foreach (var presentation in _pendingGuestImagePresentations)
                {
                    waiting |= presentation.FlipRequestId == requestId;
                }
            }

            return waiting && !_deviceLost && !_window.IsMinimized;
        }

        public ulong PrepareFlip(int handle, int index, int flipMode, long flipArgument) =>
            PrepareFlip(0, handle, index, flipMode, flipArgument);

        public ulong PrepareFlip(int queueId, int handle, int index, int flipMode, long flipArgument)
        {
            if (OnCommandThread)
            {
                if (!_guestPublications.HasQueue(queueId) && _translation.TryEndFrameBeforeCapture(handle, index))
                    return PostGpuFlip(handle, index, flipMode, flipArgument);
                var started = Diagnostics.CommandThreadTally.Enabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                var waited = _commandThread!.Run(() => PrepareFlip(queueId, handle, index, flipMode, flipArgument));
                if (Diagnostics.CommandThreadTally.Enabled) Diagnostics.CommandThreadTally.NoteFlipWait(System.Diagnostics.Stopwatch.GetTimestamp() - started);
                return waited;
            }
            EnsureBatchedGuestCommands();
            var publication = _guestPublications.LastRecorded(queueId) is null
                ? null : _guestPublications.AddAfterPending(queueId, 0, 0);
            if (publication is not null) _guestPublications.Register(publication, _scheduler.CurrentTick);
            _capturePublication = publication;
            try
            {
                var request = _endOfPipe.PrepareVideoOutFlip(_scheduler.Current, handle, index, flipMode, flipArgument);
                if (publication is not null && !(_flipPublications ??= new()).TryAdd(request, publication))
                    throw SubmissionScheduler.Fatal("The flip publication is already registered.");
                return request;
            }
            catch (Exception exception)
            {
                FailGuestPublications(exception);
                throw;
            }
            finally { _capturePublication = null; }
        }

        private ulong PostGpuFlip(int handle, int index, int flipMode, long flipArgument, FlipPublicationDecision? decision = null, ulong recordedId = 0)
        {
            ulong request = 0;
            try
            {
                request = recordedId != 0 ? recordedId : VideoOutExports.AllocateGpuFlipId(handle, index);
                int ahead;
                lock (_gate)
                {
                    // Failure closes admission before it takes this lock to cancel queued flips.
                    if (_flipCaptureFailure is { } failure)
                        throw new InvalidOperationException("GPU flip capture has failed.", failure);
                    (_uncapturedGpuFlips ??= new()).Add(request);
                    ahead = _uncapturedGpuFlips.Count;
                }
                if (Diagnostics.CommandThreadTally.Enabled) Diagnostics.CommandThreadTally.NotePostedFlip(ahead);
                _commandThread!.Post(() => CaptureReservedFlip(handle, index, flipMode, flipArgument, request, decision, recordedId != 0));
                _lastAsyncFlipSequence = _commandThread.NextSequence - 1;
                return request;
            }
            catch (Exception exception)
            {
                if (request != 0) VideoOutExports.CancelFlip(request);
                FailGuestPublications(exception);
                throw;
            }
        }

        private void CaptureReservedFlip(int handle, int index, int flipMode, long flipArgument, ulong request, FlipPublicationDecision? decision, bool recorded)
        {
            try
            {
                _commandThread!.ThrowIfFailed();
                EnsureBatchedGuestCommands();
                if (decision is not null) CaptureAndPublishFlip(decision, request);
                else if (recorded)
                {
                    _translation.SyncFlipImages();
                    CaptureFlip(handle, index, request, flipMode, flipArgument);
                }
                else PublishAndCaptureGpuFlip(handle, index, request, flipMode, flipArgument);
                // No-buffer and lost-device captures do not enqueue a presentation.
                lock (_gate) _uncapturedGpuFlips?.Remove(request);
            }
            catch (Exception exception)
            {
                VideoOutExports.CancelFlip(request);
                FailGuestPublications(exception);
                throw;
            }
        }

        public bool IsFlipDone(int handle, int index) => VideoOutExports.IsFlipDone(handle, index);

        private void PublishAndCaptureGpuFlip(int handle, int index, ulong request, int flipMode, long flipArgument)
        {
            _translation.SyncFlipImages();
            var result = VideoOutExports.TryReserveFlipRequest(handle, index, flipMode, flipArgument, gpuQueued: true, out _, request);
            if (result != 0)
                throw SubmissionScheduler.Fatal($"Could not submit the GPU flip: result={result} handle={handle} index={index} mode={flipMode} arg={flipArgument}");
            CaptureFlip(handle, index, request, flipMode, flipArgument);
        }

        public void PrepareRecordedGpuFlip(int queueId, int handle, int index, ulong requestId, int mode, long argument)
        {
            if (OnCommandThread)
            {
                // An open label of the queue holds back the picture and the completion of such a flip, not the stream.
                if (_translation.TryEndFrameBeforeCapture(handle, index))
                {
                    PostGpuFlip(handle, index, mode, argument, recordedId: requestId);
                    return;
                }
                _commandThread!.Run(() => PrepareRecordedGpuFlip(queueId, handle, index, requestId, mode, argument));
                return;
            }
            EnsureBatchedGuestCommands();
            _translation.PrepareFlip(handle, index);
            CaptureFlip(handle, index, requestId, mode, argument);
        }

        public void PrepareCpuFlip(int handle, int index, ulong requestId)
        {
            if (OnCommandThread)
            {
                _commandThread!.Run(() => PrepareCpuFlip(handle, index, requestId));
                return;
            }
            Volatile.Write(ref _cpuFlipTick, CaptureFlip(handle, index, requestId, flipMode: 0, flipArg: 0, presentWhenRendered: false));
        }

        private ulong _cpuFlipTick;

        internal void WaitForCapturedCpuFlip()
        {
            var tick = Volatile.Read(ref _cpuFlipTick);
            if (tick != 0 && !_deviceLost)
            {
                _scheduler.Timeline.TryWait(tick);
            }
        }

        public void DrawIndexed(ulong submitId, in DrawIndexedArguments arguments)
        {
            if (OnCommandThread)
            {
                _translation.DrawIndexed(submitId, in arguments);
                return;
            }

            using var translationScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.CommandDrawTranslation);
            var started = VideoOutExports.LogFrameRate ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            try
            {
                _translation.DrawIndexed(submitId, in arguments);
            }
            finally
            {
                if (VideoOutExports.LogFrameRate) Interlocked.Add(ref _perfDrawTicks, System.Diagnostics.Stopwatch.GetTimestamp() - started);
            }
        }

        public void DrawAuto(ulong submitId, in DrawAutoArguments arguments)
        {
            if (OnCommandThread)
            {
                _translation.DrawAuto(submitId, in arguments);
                return;
            }

            using var translationScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.CommandDrawTranslation);
            var started = VideoOutExports.LogFrameRate ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            try
            {
                _translation.DrawAuto(submitId, in arguments);
            }
            finally
            {
                if (VideoOutExports.LogFrameRate) Interlocked.Add(ref _perfDrawTicks, System.Diagnostics.Stopwatch.GetTimestamp() - started);
            }
        }

        // RenderExecutor records indirect workgroup dispatches with vkCmdDispatchIndirect.
        // SHARPEMU_CPU_INDIRECT_DISPATCH=1 reads the counts back on the CPU as before.
        public bool ResolvesIndirectDispatchOnGpu => !_cpuIndirectDispatch;

        IndirectArgumentWrites? ICommandStreamHost.IndirectArgumentWrites => _bufferCache.IndirectArgumentWrites;
        bool ICommandStreamHost.TryReadIndirectBacking(ulong address, Span<byte> bytes) => _guestBacking?.TryReadBacking(address, bytes) == true;

        // RenderExecutor records indexed indirect draws with vkCmdDrawIndexedIndirect.
        // SHARPEMU_CPU_INDIRECT_DRAW=1 reads the arguments back on the CPU as before.
        public bool ResolvesIndirectDrawOnGpu => !_cpuIndirectDraw;

        bool ICommandStreamHost.TryDrawIndexedRun(ulong submitId, in DrawIndexedArguments first, ReadOnlySpan<uint> offsets) =>
            OnCommandThread && _translation.TryDrawIndexedRun(submitId, in first, offsets);

        private static readonly bool _cpuIndirectDraw = string.Equals(
            Environment.GetEnvironmentVariable("SHARPEMU_CPU_INDIRECT_DRAW"), "1", StringComparison.Ordinal);

        private static readonly bool _cpuIndirectDispatch = string.Equals(
            Environment.GetEnvironmentVariable("SHARPEMU_CPU_INDIRECT_DISPATCH"), "1", StringComparison.Ordinal);

        public void DispatchDirect(ulong submitId, uint groupsX, uint groupsY, uint groupsZ, uint dispatchInitiator, ulong indirectArgumentsAddress = 0)
        {
            if (OnCommandThread)
            {
                _translation.Dispatch(submitId, groupsX, groupsY, groupsZ, dispatchInitiator, indirectArgumentsAddress);
                return;
            }
            using var translationScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.CommandDispatchTranslation);
            var started = VideoOutExports.LogFrameRate ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            try
            {
                _translation.Dispatch(submitId, groupsX, groupsY, groupsZ, dispatchInitiator, indirectArgumentsAddress);
            }
            finally
            {
                if (VideoOutExports.LogFrameRate) Interlocked.Add(ref _perfDrawTicks, System.Diagnostics.Stopwatch.GetTimestamp() - started);
            }
        }

        public void OnQueueReset(int queueId)
        {
            if (OnCommandThread)
            {
                _translation.QueueReset(queueId);
                return;
            }
            _translation.QueueReset(queueId);
        }

        public Exception Fatal(string message) => SubmissionScheduler.Fatal(message);

        // The flip packet: translation first, then the request, then the capture in stream order.
        public int SubmitFlipFromGpu(RecordingBuffer buffer, int handle, int index, int flipMode, long flipArg, out ulong requestId)
        {
            _ = buffer;
            _translation.PrepareFlip(handle, index);
            var result = VideoOutExports.TryReserveFlipRequest(handle, index, flipMode, flipArg, gpuQueued: true, out requestId);
            if (result != 0)
            {
                return result;
            }

            try
            {
                CaptureFlip(handle, index, requestId, flipMode, flipArg);
            }
            catch
            {
                VideoOutExports.CancelFlip(requestId);
                throw;
            }
            return 0;
        }

        // The interpreter must suspend before capture so this worker can present queued frames.
        public void WaitForSubmitSlot() => throw SubmissionScheduler.Fatal("The GPU worker cannot wait for a flip slot. Suspend the command stream before capture.");

        public void CompleteFlip(ulong requestId)
        {
            VideoOutExports.CompleteFlip(requestId);
        }

        private static void PresentSpecialFlip(int index, ulong request)
        {
            if (!VideoOutExports.IsFlipPresentationPending(request)) return;
            if (index == -2)
            {
                lock (_gate)
                {
                    if (_windowWidth != 0 && _windowHeight != 0 && !_closed)
                        Submit(CreateBlackFrame(_windowWidth, _windowHeight), _windowWidth, _windowHeight);
                }
            }
            VideoOutExports.ReleaseNoBufferFlip(index, request);
        }

        internal Action? FlipCaptureStartedForTest = null;

        // Copies the display surface through the store; presentation shows the copy once its tick retires.
        internal ulong CaptureFlip(int handle, int index, ulong requestId, int flipMode, long flipArg, bool presentWhenRendered = true)
        {
            var publication = _capturePublication ?? _guestPublications.LastRecorded(0);
            FlipCaptureStartedForTest?.Invoke();
            // A no-buffer flip has no image to capture; its completion still retires in order.
            if (index is -1 or -2)
            {
                _framePacer?.OnGuestFlip();
                if (_capturePublication is not null) return 0;
                if (publication is null) PresentSpecialFlip(index, requestId);
                else _scheduler.QueueMemoryPublication(() => PresentSpecialFlip(index, requestId), publication.Tick);
                return 0;
            }
            if (!VideoOutExports.TryGetDisplayBufferInfo(handle, index, out var displayBuffer))
            {
                throw SubmissionScheduler.Fatal($"The flip names a display buffer that is not registered: handle={handle} index={index} request={requestId}.");
            }

            if (_deviceLost)
            {
                VideoOutExports.DiscardFlip(requestId);
                return 0;
            }

            FlushBatchedGuestCommands();
            RunGuestCacheCollection(endsFrame: true);
            ReleaseIdleSuperResolution();
            EnsureGuestSubmissionCapacity(collectNow: true);
            long version;
            lock (_gate)
            {
                version = ++_guestFlipVersionSequence;
            }

            _framePacer?.OnGuestFlip();

            var submitted = false;
            GuestImageResource? snapshot = null;
            try
            {
                var surface = new DisplaySurfaceWords(
                    displayBuffer.Address, 0, displayBuffer.PixelFormat, displayBuffer.Width, displayBuffer.Height, displayBuffer.TilingMode, displayBuffer.Option, 0, 0, false);
                var request = ImageRequestBuilders.DisplaySurface(surface);
                EnsureBatchedGuestCommands();
                var imageIdentifier = _imageCache.FindImage(ref request);
                var source = _imageCache.GetImage(imageIdentifier);
                source.Uses.VideoOut = true;
                _imageCache.RefreshImage(imageIdentifier);
                // The refresh can end the tick; the copy records into the buffer that is current now.
                var commandBuffer = BeginBatchedGuestCommands();
                var extent = source.Backing.Extent;
                snapshot = CreateGuestFlipSnapshot(GetFlipSnapshotFormat(request.Description.PixelFormat, source.Backing.Format),
                    extent.Width, extent.Height, displayBuffer.Address, version);
                source.Transition(AccessFlags.TransferReadBit, null, commandBuffer);
                var toTransferDst = new ImageMemoryBarrier2
                {
                    SType = StructureType.ImageMemoryBarrier2,
                    SrcAccessMask = 0,
                    DstAccessMask = AccessFlags2.TransferWriteBit,
                    OldLayout = ImageLayout.Undefined,
                    NewLayout = ImageLayout.TransferDstOptimal,
                    SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
                    DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
                    Image = snapshot.Image,
                    SubresourceRange = ColorSubresourceRange(),
                };
                VulkanSynchronization.PipelineBarrier(_vk,
                    commandBuffer, PipelineStageFlags.TopOfPipeBit, PipelineStageFlags.TransferBit, 0, 0, null, 0, null, 1, &toTransferDst);
                var copy = new ImageCopy
                {
                    SrcSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
                    DstSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
                    Extent = new Extent3D(extent.Width, extent.Height, 1),
                };
                using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
                {
                    _vk.CmdCopyImage(
                        commandBuffer, source.Backing.Handle, ImageLayout.General, snapshot.Image, ImageLayout.TransferDstOptimal, 1, &copy);
                }
                var toShaderRead = new ImageMemoryBarrier2
                {
                    SType = StructureType.ImageMemoryBarrier2,
                    SrcAccessMask = AccessFlags2.TransferWriteBit,
                    DstAccessMask = AccessFlags2.ShaderReadBit | AccessFlags2.TransferReadBit,
                    OldLayout = ImageLayout.TransferDstOptimal,
                    NewLayout = ImageLayout.ShaderReadOnlyOptimal,
                    SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
                    DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
                    Image = snapshot.Image,
                    SubresourceRange = ColorSubresourceRange(),
                };
                VulkanSynchronization.PipelineBarrier(_vk,
                    commandBuffer, PipelineStageFlags.TransferBit, PipelineStageFlags.AllCommandsBit, 0, 0, null, 0, null, 1, &toShaderRead);

                // The tick of this flush, not the shared field: the presenter thread also
                // writes _submitTimeline, so reading it here can name an older tick that is
                // already complete and let the blit run before the copy above.
                var captureTick = FlushBatchedGuestCommands();
                submitted = true;
                _guestImageVersions.Add(version, snapshot);

                lock (_gate)
                {
                    var sequence = (_latestPresentation?.Sequence ?? 0) + 1;
                    var presentation = new Presentation(
                        null,
                        displayBuffer.Width,
                        displayBuffer.Height,
                        sequence,
                        GuestDrawKind.None,
                        IsSplash: false,
                        GuestImageAddress: displayBuffer.Address,
                        GuestImageVersion: version,
                        IsHdr: VideoOutExports.IsHdrPixelFormat(displayBuffer.PixelFormat),
                        RequiredTick: presentWhenRendered ? captureTick : 0,
                        FlipRequestId: requestId,
                        Publication: presentWhenRendered ? publication : null);
                    _latestPresentation = presentation;
                    _pendingGuestImagePresentations.Enqueue(presentation);
                    _uncapturedGpuFlips?.Remove(requestId);
                    while (_pendingGuestImagePresentations.Count > MaxPendingGuestFlipVersions)
                    {
                        RetirePresentation(_pendingGuestImagePresentations.Dequeue());
                    }
                }

                CollectAbandonedGuestImageVersions();
                TraceVulkanShader(
                    $"vk.flip_capture version={version} " +
                    $"queue={_activeGuestQueue.Name} submission={_activeGuestQueue.SubmissionId} " +
                    $"request={requestId} addr=0x{displayBuffer.Address:X16} " +
                    $"size={extent.Width}x{extent.Height}");
                IndexedDrawTrace.OnFlip(version);
                VisibilityResultTrace.OnFlip(version);
                RenderDocCapture.OnGuestFlipBoundary(version);
                VideoOutExports.TraceGpuFlip(_guestMemory, handle, index, flipMode, flipArg, displayBuffer.Address, VideoOutExports.GetFlipEventCount(requestId));
                return captureTick;
            }
            finally
            {
                if (!submitted)
                {
                    VideoOutExports.DiscardFlip(requestId);
                    if (snapshot is not null)
                    {
                        DestroyGuestImage(snapshot);
                    }
                }
            }
        }

        // The presenter drops a frame it will never show: its flip no longer blocks the stream.
        private static void RetirePresentation(in Presentation presentation)
        {
            if (presentation.FlipRequestId != 0)
            {
                VideoOutExports.DiscardFlip(presentation.FlipRequestId);
            }
        }

        // The presenter is done with the frame; only a successful present counts as presented.
        private void CompletePresentation(in Presentation presentation, bool presented)
        {
            _presentedSequence = presentation.Sequence;
            if (presentation.FlipRequestId == 0)
            {
                return;
            }

            if (presented)
            {
                VideoOutExports.MarkFlipPresented(presentation.FlipRequestId);
            }
            else
            {
                VideoOutExports.DiscardFlip(presentation.FlipRequestId);
            }

            _commandStream.RetryBlocked();
        }

        // Keep GPU completion separate from refresh eligibility.
        private bool IsPresentationReadyLocked(in Presentation presentation) =>
            IsPresentationRenderedLocked(in presentation) &&
            VideoOutExports.CanPresentFlip(presentation.FlipRequestId, System.Diagnostics.Stopwatch.GetTimestamp());

        private bool IsPresentationRenderedLocked(in Presentation presentation) =>
            (presentation.Publication is null || presentation.Publication.Completed) &&
            (presentation.RequiredTick == 0 || (_scheduler is not null && _scheduler.Timeline.CompletedTick >= presentation.RequiredTick));

        private bool TryTakePresentation(out Presentation presentation)
        {
            lock (_gate)
            {
                // Remove cancelled frames without releasing their in-flight image resources.
                while (_pendingGuestImagePresentations.Count > 0 &&
                       (_pendingGuestImagePresentations.Peek().Sequence <= _presentedSequence ||
                        !VideoOutExports.IsFlipPresentationPending(_pendingGuestImagePresentations.Peek().FlipRequestId)))
                {
                    var retired = _pendingGuestImagePresentations.Dequeue();
                    RetirePresentation(retired);
                    if (_latestPresentation is { } last && last.Sequence == retired.Sequence)
                    {
                        _latestPresentation = null;
                    }
                    _commandStream.RetryBlocked();
                }

                if (_pendingGuestImagePresentations.Count > 0)
                {
                    var pending = _pendingGuestImagePresentations.Peek();
                    if (IsPresentationReadyLocked(in pending))
                    {
                        presentation = _pendingGuestImagePresentations.Dequeue();
                        if (presentation.RequiredTick == 0) _commandStream.RetryBlocked();
                        TryReplaceWithHostMovieFrame(ref presentation);
                        TryReplaceWithHeldSplash(ref presentation);
                        return true;
                    }

                    presentation = default;
                    return false;
                }

                while (_pendingVideoPresentations.Count > 0 &&
                       _pendingVideoPresentations.Peek().Sequence <= _presentedSequence)
                {
                    _pendingVideoPresentations.Dequeue();
                }

                if (_pendingVideoPresentations.Count > 0)
                {
                    presentation = _pendingVideoPresentations.Dequeue();
                    return true;
                }

                if (_latestPresentation is not { } latest ||
                    latest.Sequence == _presentedSequence && !(latest.IsSplash && ShaderCacheSplashNeedsRefresh) ||
                    !IsPresentationReadyLocked(in latest))
                {
                    if (_latestPresentation is { } rejected &&
                        rejected.GuestImageAddress != 0 &&
                        rejected.Sequence != _presentedSequence &&
                        _tracedGuestImagePresentRejections.Add(rejected.Sequence))
                    {
                        Console.Error.WriteLine(
                            $"[LOADER][WARN] vk.guest_present_rejected addr=0x{rejected.GuestImageAddress:X16} " +
                            $"seq={rejected.Sequence} presentedSeq={_presentedSequence} " +
                            $"required_tick={rejected.RequiredTick} completed_tick={_scheduler.Timeline.CompletedTick}");
                    }

                    presentation = default;
                    return false;
                }

                presentation = latest;
                TryReplaceWithHostMovieFrame(ref presentation);
                TryReplaceWithHeldSplash(ref presentation);
                return true;
            }
        }

        // True when a guest frame can be shown now; the wait loop wakes for it.
        private bool HasReadyPresentationLocked()
        {
            if (PresentOutstanding)
            {
                return false;
            }

            if (_pendingGuestImagePresentations.Count > 0)
            {
                var pending = _pendingGuestImagePresentations.Peek();
                return pending.Sequence <= _presentedSequence ||
                    !VideoOutExports.IsFlipPresentationPending(pending.FlipRequestId) ||
                    IsPresentationReadyLocked(in pending);
            }

            return _pendingVideoPresentations.Count > 0 ||
                (_latestPresentation is { } latest &&
                 (latest.Sequence != _presentedSequence || latest.IsSplash && ShaderCacheSplashNeedsRefresh) &&
                 IsPresentationReadyLocked(in latest));
        }
    }
}
