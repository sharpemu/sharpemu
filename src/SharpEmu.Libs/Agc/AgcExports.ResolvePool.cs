// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections.Concurrent;
using System.Diagnostics;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.GpuCommands.Registers;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.Libs.VideoOut;

namespace SharpEmu.Libs.Agc;

public static partial class AgcExports
{
    // A draw a worker resolves ahead of the stream from a snapshot of the banks it was issued under;
    // the stream position checks what the worker read before it records the result.
    internal sealed record DeferredDraw : DeferredWork
    {
        // Under 4 MiB of additional stage/scalar objects per translation, even after a queue spike.
        internal const int MaxOwnedSnapshots = 4096;
        private bool _ownsSnapshotSlot;
        public RegisterBanks Banks = null!;
        private VertexStageRegisters? _vertex;
        private PixelStageRegisters? _pixel;

        public void CaptureBanks(RegisterBanks live, ref int slots)
        {
            if (!_ownsSnapshotSlot && (Banks is null || slots >= MaxOwnedSnapshots))
            {
                Banks = live.Snapshot(Banks);
                return;
            }
            if (!_ownsSnapshotSlot)
            {
                _ownsSnapshotSlot = true;
                slots++;
            }
            Banks = live.SnapshotForDeferredDraw(Banks, ref _vertex, ref _pixel);
        }

        public ulong SubmitId;
        public bool Indexed;
        public DrawIndexedArguments IndexedArguments;
        public DrawAutoArguments AutoArguments;
        public uint[]? IndirectOffsets;
        public long Sequence;
        public long FrontendImageVersion;
        public ResolvedDraw? Record;
        public PendingMark[]? PredictedMarks;
        public HeldWriterTemplates.Template? PredictedFrom;
        public Gpu.Direct.DirectCandidate? Candidate;
        // The sequence of the deferred draw right before this one when no register was written between them, or 0.
        public long RepeatOf;
        // Set for a draw of programs no resolve has told anything about yet; its resolve does.
        public NewDrawPair? NewPair;
        public string? SerialReason;
        public Exception? Failure;
        public readonly ResolveReadLog Reads = new();
        public readonly ManualResetEventSlim Done = new(false);

        public override int CostKind =>
            (Indexed ? IndexedArguments.OffsetSource : AutoArguments.OffsetSource) == DrawOffsetSource.IndirectArguments
                ? Diagnostics.ItemCostTally.IndirectDraw
                : Diagnostics.ItemCostTally.DirectDraw;

        // A draw can be claimed once. If the slice wins, both the queue and the stream must
        // release the shell before reuse. A refused attempt can hand an unclaimed queue entry back.
        private const int Queued = 1, Pool = 2, Slice = 3, Dropped = 4, Returning = 5;
        private int _owner;

        public bool OwnsSnapshotSlot => _ownsSnapshotSlot;

        public void Offer() => Volatile.Write(ref _owner, Queued);

        public bool TryClaim() => Volatile.Read(ref _owner) == Queued &&
            Interlocked.CompareExchange(ref _owner, Slice, Queued) == Queued;

        public bool TryRelease() => Interlocked.CompareExchange(ref _owner, Queued, Slice) == Slice;

        public bool CanRecycle() => Volatile.Read(ref _owner) != Slice ||
            Interlocked.CompareExchange(ref _owner, Returning, Slice) != Slice;

        public enum QueueAction { Resolve, Skip, Recycle }

        public QueueAction Dequeue()
        {
            while (true)
            {
                switch (Volatile.Read(ref _owner))
                {
                    case 0:
                        return QueueAction.Resolve;
                    case Queued:
                        if (Interlocked.CompareExchange(ref _owner, Pool, Queued) == Queued) return QueueAction.Resolve;
                        break;
                    case Slice:
                        if (Interlocked.CompareExchange(ref _owner, Dropped, Slice) == Slice) return QueueAction.Skip;
                        break;
                    case Returning:
                        return QueueAction.Recycle;
                    default:
                        throw new InvalidOperationException("A deferred draw was dequeued twice.");
                }
            }
        }

        public void Reset()
        {
            _owner = 0;
            Record = null;
            PredictedMarks = null;
            PredictedFrom = null;
            Candidate = null;
            RepeatOf = 0;
            NewPair = null;
            SerialReason = null;
            Failure = null;
            IndirectOffsets = null;
            FrontendImageVersion = 0;
            if (Banks is { IsSnapshot: true })
                Banks.ReleaseSnapshotReferences();
            Reads.ClearForPool();
            Done.Reset();
        }
    }

    // What a resolve told about a pair of programs under one shader registration: whether they store to guest memory, whether
    // draws of them can be grouped, and whether they read it by address.
    internal readonly record struct DrawPairWrites(bool Writes, long Registrations, bool Group, bool DeviceAddressReader);

    // A pair no resolve has told anything about since the last shader registration. StoresNothing comes from its code alone.
    internal sealed class NewDrawPair(long registrations, bool pixelActive, bool storesNothing)
    {
        private readonly object _gate = new();
        private volatile bool _learned;

        public long Registrations => registrations;
        public bool PixelActive => pixelActive;
        public bool StoresNothing => storesNothing;

        // Writes holds from the moment this is true.
        public bool Learned => _learned;
        public DrawPairWrites Writes { get; private set; }

        public void Learn(DrawPairWrites writes)
        {
            lock (_gate)
            {
                if (_learned) return;
                Writes = writes;
                _learned = true;
            }
        }
    }

    private static long _deferredDraws;
    private static long _deferredValid;
    private static long _deferredInvalid;
    private static long _deferredJoinWaitTicks;
    private static long _deferredSerialTicks;
    private static long _workerShadowReads;
    private static long _deferredHeld;
    private static long _deferredHeldWriters;
    private static long _deferredDeviceAddressReaders;
    private static long _deferredSpilled;
    private static long _recordWaits;
    private static long _recordWaitTicks;
    private static long _poolAllocated;
    private static readonly ConcurrentDictionary<string, long> _deferredSerialReasons = new();

    private static readonly long[] _workerShadowSources = new long[4];

    internal static void NoteWorkerShadowRead(int source)
    {
        if (!RenderPhaseProfile.Enabled) return;
        Interlocked.Increment(ref _workerShadowReads);
        Interlocked.Increment(ref _workerShadowSources[source]);
    }

    public static string TakeResolvePoolReport()
    {
        var reasons = _deferredSerialReasons.ToArray();
        foreach (var reason in reasons)
        {
            _deferredSerialReasons.TryRemove(reason.Key, out _);
        }

        return FormattableString.Invariant($"[PERF][RESOLVE_POOL] deferred={Interlocked.Exchange(ref _deferredDraws, 0)} held={Interlocked.Exchange(ref _deferredHeld, 0)} held_writers={Interlocked.Exchange(ref _deferredHeldWriters, 0)} deferred_bda_readers={Interlocked.Exchange(ref _deferredDeviceAddressReaders, 0)} valid={Interlocked.Exchange(ref _deferredValid, 0)} invalid={Interlocked.Exchange(ref _deferredInvalid, 0)} ") +
            FormattableString.Invariant($"join_wait_ms={Interlocked.Exchange(ref _deferredJoinWaitTicks, 0) * 1000.0 / Stopwatch.Frequency:F1} serial_ms={Interlocked.Exchange(ref _deferredSerialTicks, 0) * 1000.0 / Stopwatch.Frequency:F1} ") +
            FormattableString.Invariant($"shadow_reads={Interlocked.Exchange(ref _workerShadowReads, 0)} spilled={Interlocked.Exchange(ref _deferredSpilled, 0)} ") +
            FormattableString.Invariant($"shadow_sources=dispatch:{Interlocked.Exchange(ref _workerShadowSources[0], 0)},fill:{Interlocked.Exchange(ref _workerShadowSources[1], 0)},copy:{Interlocked.Exchange(ref _workerShadowSources[2], 0)} ") +
            FormattableString.Invariant($"record_waits={Interlocked.Exchange(ref _recordWaits, 0)} record_wait_ms={Interlocked.Exchange(ref _recordWaitTicks, 0) * 1000.0 / Stopwatch.Frequency:F1} ") +
            FormattableString.Invariant($"alloc_mb={Interlocked.Exchange(ref _poolAllocated, 0) / 1048576.0:F0} ") +
            "serial=" + string.Join(",", reasons.OrderByDescending(reason => reason.Value)
                .Select(reason => reason.Key.Replace(' ', '_') + ":" + reason.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)));
    }

    internal sealed partial class CommandStreamTranslation
    {
        private ResolvePool? _resolvePool;
        private RenderExecutor? _joinExecutor;
        private CapturingSink? _joinSink;
        private readonly ConcurrentQueue<DeferredDraw> _spareDeferred = new();
        // Only the producer admits retired shells to the reusable snapshot set.
        private int _ownedSnapshotSlots;

        private readonly Dictionary<(ulong Vertex, ulong Pixel), DrawPairWrites> _drawWrites = new();
        private (ulong Vertex, ulong Pixel) _learningKey;

        private (ulong Vertex, ulong Pixel) _lastWritesKey;
        private DrawPairWrites _lastWrites;
        private bool _lastWritesKnown;

        // The pairs drawn since the last shader registration that are in no _drawWrites entry of it yet.
        private readonly Dictionary<(ulong Vertex, ulong Pixel), NewDrawPair> _newPairs = new();

        private static readonly bool DeferDeviceAddressReaders = Environment.GetEnvironmentVariable("SHARPEMU_DEFER_DEVICE_ADDRESS_READERS") != "0";

        private bool DrawKnownNotToWrite(RegisterBanks banks, out bool writer) =>
            DrawKnownNotToWrite((banks.Shader.Vertex.ExportAddress, banks.Shader.Pixel.Address), out writer);
        private bool DrawKnownNotToWrite((ulong Vertex, ulong Pixel) key, out bool writer)
        {
            writer = false;
            if (!_lastWritesKnown || key != _lastWritesKey)
            {
                _lastWritesKnown = _drawWrites.TryGetValue(key, out _lastWrites);
                _lastWritesKey = key;
            }

            var known = _lastWrites;
            if (_lastWritesKnown && known.Registrations == ShaderHeaderRegistry.Registrations)
            {
                if (!known.Writes)
                {
                    if (RenderPhaseProfile.Enabled && known.DeviceAddressReader)
                    {
                        Interlocked.Increment(ref _deferredDeviceAddressReaders);
                    }

                    return true;
                }

                writer = true;
                if (RenderPhaseProfile.Enabled) Interlocked.Increment(ref _deferredHeldWriters);
            }

            if (RenderPhaseProfile.Enabled) Interlocked.Increment(ref _deferredHeld);
            return false;
        }

        // A scene brings hundreds of programs at once. Planning and translating one takes milliseconds, so the draws of a new pair
        // go to the resolve workers too when the code of its programs alone shows that they store nothing: this thread reads on
        // and meets the next new pair meanwhile. The first resolve tells what this thread keeps about the pair.
        private NewDrawPair? NewPairWithoutStores(RegisterBanks banks)
        {
            if (!DeferDeviceAddressReaders) return null;
            var key = (banks.Shader.Vertex.ExportAddress, banks.Shader.Pixel.Address);
            var registrations = ShaderHeaderRegistry.Registrations;
            var pixelActive = _executor!.ProgramTargets(banks).PixelActive;
            if (!_newPairs.TryGetValue(key, out var pair) || pair.Registrations != registrations || pair.PixelActive != pixelActive)
            {
                pair = new NewDrawPair(registrations, pixelActive, _pipelines!.CodeStoresNothing(banks, pixelActive));
                _newPairs[key] = pair;
            }
            else if (pair.Learned)
            {
                _newPairs.Remove(key);
                _drawWrites[key] = pair.Writes;
                _lastWritesKnown = false;
                return pair.Writes.Writes ? null : pair;
            }

            return pair.StoresNothing ? pair : null;
        }

        private static DrawPairWrites WritesOf(ResolvedDraw record, long registrations)
        {
            var writes = DeferDeviceAddressReaders ? record.WritesGuestMemory : record.WritesMemory;
            return new(writes, registrations,
                !record.WritesMemory && RenderExecutor.SafeForRun(record.State.Programs.VertexInput.Stage.Program) &&
                (!record.State.PixelActive || RenderExecutor.SafeForRun(record.State.Programs.PixelInput.Stage.Program)),
                !writes && record.WritesMemory);
        }

        private void LearnDrawWrites(ResolvedDraw record)
        {
            if (record.Kind == ResolvedDrawKind.Draw && _learningKey != default)
            {
                _lastWritesKnown = false;
                var learned = WritesOf(record, ShaderHeaderRegistry.Registrations);
                _drawWrites[_learningKey] = learned;
                if (learned.Writes && _learningBanks is { } banks && _currentQueueId == 0)
                    HeldWriters.Learn(_learningKey, HeldWriterInputs(banks, record.State.StartInstanceUserData, record.State.BaseVertexUserData), record);
            }
        }

        private void DeferDraw(ResolvePool pool, ulong submitId, RegisterBanks banks, bool indexed, in DrawIndexedArguments indexedArguments, in DrawAutoArguments autoArguments,
            uint[]? offsets = null, PendingMark[]? predicted = null, HeldWriterTemplates.Template? template = null, Gpu.Direct.DirectCandidate? candidate = null,
            NewDrawPair? newPair = null)
        {
            var work = _spareDeferred.TryDequeue(out var spare) ? spare : new DeferredDraw();
            work.CaptureBanks(banks, ref _ownedSnapshotSlots);
            work.SubmitId = submitId;
            work.Indexed = indexed;
            work.IndexedArguments = indexedArguments;
            work.AutoArguments = autoArguments;
            work.IndirectOffsets = offsets;
            work.Candidate = candidate;
            work.NewPair = newPair;
            work.Sequence = Sink!.EnqueueDeferred(work, isDraw: true);
            if (predicted is not null)
            {
                work.PredictedMarks = predicted;
                work.PredictedFrom = template;
                foreach (var mark in predicted) _executor!.PendingWrites.Mark(mark.Address, mark.Size, work.Sequence, mark.Kind);
            }
            if (RenderPhaseProfile.Enabled) Interlocked.Increment(ref _deferredDraws);
            var repeatable = indexed && offsets is null && indexedArguments.OffsetSource == DrawOffsetSource.IndirectArguments;
            var route = -1;
            if (repeatable && _repeatPrevious && work.Sequence == _repeatSequence + 1 && submitId == _repeatSubmit &&
                SameRegistersAsRepeatPrevious(work.Banks))
            {
                work.RepeatOf = _repeatSequence;
                route = _repeatRoute;
            }

            // A render worker may take a queued draw, but it cannot translate programs: a draw it gives back too late is resolved
            // on the render thread. Draws whose programs may still be missing stay with the resolve workers.
            if (predicted is null && newPair is not { Learned: false }) work.Offer();
            route = pool.Dispatch(work, route);
            _repeatPrevious = repeatable;
            if (repeatable)
            {
                NoteRepeatPrevious(work.Banks, work.Sequence, submitId, route);
            }
        }

        // The last deferred indexed indirect draw: its banks' write stamps (a group with no write since then is equal) and
        // the draw-time markers, and the worker it went to.
        private bool _repeatPrevious;
        private long _repeatSequence;
        private ulong _repeatSubmit;
        private int _repeatRoute;
        private RegisterStampSet _repeatStamps;
        private uint _repeatIndexType;
        private UserScalarKind _repeatMarker;
        private uint? _repeatDepthSize;

        private void NoteRepeatPrevious(RegisterBanks banks, long sequence, ulong submitId, int route)
        {
            _repeatSequence = sequence;
            _repeatSubmit = submitId;
            _repeatRoute = route;
            for (var group = 0; group < RegisterStamps.Count; group++)
            {
                _repeatStamps[group] = banks.Stamp((RegisterStamp)group);
            }

            _repeatIndexType = banks.IndexTypeAndSize;
            _repeatMarker = banks.UserDataMarker;
            _repeatDepthSize = banks.CompositeDepthSizeXy;
        }

        private bool SameRegistersAsRepeatPrevious(RegisterBanks banks)
        {
            for (var group = 0; group < RegisterStamps.Count; group++)
            {
                if (banks.Stamp((RegisterStamp)group) != _repeatStamps[group])
                {
                    return false;
                }
            }

            return banks.IndexTypeAndSize == _repeatIndexType && banks.UserDataMarker == _repeatMarker && banks.CompositeDepthSizeXy == _repeatDepthSize;
        }

        private static void WaitResolved(DeferredDraw deferred)
        {
            var spinner = new SpinWait();
            while (!deferred.Done.IsSet && spinner.Count < 200)
            {
                spinner.SpinOnce(sleep1Threshold: -1);
            }

            // The worker may be translating the draw's programs, and those of the draws in front of it.
            if (!deferred.Done.IsSet) HostWindowPump.Wait(deferred.Done);
        }

        internal sealed class SliceResolver
        {
            private readonly CapturingSink _sink = new();
            private RenderExecutor? _executor;

            public void Resolve(CommandStreamTranslation owner, DeferredDraw draw)
            {
                var released = false;
                draw.SerialReason = null;
                try
                {
                    _executor ??= new RenderExecutor(owner._host.RenderHost!, owner._pipelines!, _sink,
                        owner._executor!.PendingWrites, owner._pool);
                    draw.FrontendImageVersion = owner._pipelines!.FrontendImageVersion;
                    owner._host.BeginStrictWorkerResolve(draw.Sequence, draw.Reads);
                    ShaderProgramCache.SpeculativeResolve = true;
                    try
                    {
                        draw.Record = owner.CaptureDraw(_executor, _sink, draw);
                        if (draw.Record is null) draw.SerialReason = "slice resolve produced no draw";
                    }
                    finally
                    {
                        ShaderProgramCache.SpeculativeResolve = false;
                        owner._host.EndWorkerResolve();
                    }
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    // The in-order path retries the operation and reports any genuine error.
                    draw.SerialReason = exception.Message;
                }
                finally
                {
                    if (draw.SerialReason is { } reason)
                    {
                        draw.Reads.Clear();
                        draw.SerialReason = null;
                        released = draw.TryRelease();
                        if (!released)
                        {
                            // The pool has passed the draw by. It resolves some that this stricter resolve refuses, such as one with a table pointer to
                            // memory that is not there, which no part of the shader that runs reads. Bytes the GPU owns stop both.
                            if (draw.Reads.Blocked.Size == 0) owner.ResolveAhead(_executor!, _sink, draw);
                            else draw.SerialReason = reason;
                            if (draw.Failure is { } failure) (draw.SerialReason, draw.Failure) = (failure.Message, null);
                        }
                    }
                    if (!released) draw.Done.Set();
                }
            }
        }

        private void ResolveAhead(RenderExecutor executor, CapturingSink sink, DeferredDraw work)
        {
            work.FrontendImageVersion = _pipelines!.FrontendImageVersion;
            var started = RenderPhaseProfile.Enabled ? Stopwatch.GetTimestamp() : 0;
            _host.BeginWorkerResolve(work.Sequence, work.Reads);
            try
            {
                work.Record = CaptureDraw(executor, sink, work);
            }
            catch (SerialResolveRequiredException serial)
            {
                work.SerialReason = serial.Message;
            }
            catch (Exception exception)
            {
                work.Failure = exception;
            }
            finally
            {
                _host.EndWorkerResolve();
                if (RenderPhaseProfile.Enabled)
                    Diagnostics.ItemCostTally.Note(work.CostKind, Diagnostics.ItemCostTally.Resolve, Stopwatch.GetTimestamp() - started);
            }
        }

        private ResolvedDraw? CaptureDraw(RenderExecutor executor, CapturingSink sink, DeferredDraw work)
        {
            sink.Sequence = work.Sequence;
            sink.Draw = null;
            var registrations = RegistrationsFor(work);
            if (work.Indexed)
            {
                if (work.IndirectOffsets is { } offsets)
                    executor.DrawIndexedCore(work.SubmitId, work.Banks, in work.IndexedArguments, offsets);
                else
                    executor.DrawIndexed(work.SubmitId, work.Banks, in work.IndexedArguments);
            }
            else
            {
                executor.DrawAuto(work.SubmitId, work.Banks, in work.AutoArguments);
            }

            CompleteDirect(ref work.Candidate, sink.Draw, executor);
            if (LearnNewPair(work, sink.Draw, registrations)) _pipelines!.StartVertexPart(sink.Draw!);
            return sink.Draw;
        }

        // The programs a resolve finds depend on the shader registrations it began with.
        private static long RegistrationsFor(DeferredDraw work) => work.NewPair is null ? 0 : ShaderHeaderRegistry.Registrations;

        private static bool LearnNewPair(DeferredDraw work, ResolvedDraw? resolved, long registrations)
        {
            if (work.NewPair is not { Learned: false } pair || resolved is not { Kind: ResolvedDrawKind.Draw }) return false;
            pair.Learn(WritesOf(resolved, registrations));
            return true;
        }

        // On a render worker recording a slice: the worker's result when it still holds, otherwise the
        // render thread takes the draw in order through JoinDeferredDraw.
        internal bool CanRecordDeferred(DeferredWork work, SliceResolver? resolver = null, bool again = false)
        {
            if (work is DeferredDispatch dispatch)
            {
                return CanRecordDeferredDispatch(dispatch);
            }

            if (work is not DeferredDraw deferred)
            {
                return true;
            }

            if (resolver is not null && (again || deferred.TryClaim())) resolver.Resolve(this, deferred);
            if (!deferred.Done.IsSet)
            {
                var started = RenderPhaseProfile.Enabled ? Stopwatch.GetTimestamp() : 0;
                WaitResolved(deferred);
                if (RenderPhaseProfile.Enabled)
                {
                    Interlocked.Increment(ref _recordWaits);
                    Interlocked.Add(ref _recordWaitTicks, Stopwatch.GetTimestamp() - started);
                }
            }

            if (deferred.Failure is { } failure)
            {
                throw new InvalidOperationException("A resolve worker failed.", failure);
            }

            return deferred.SerialReason is null && deferred.Record is not null &&
                (deferred.IndirectOffsets is null || deferred.Record.IndirectOffsets is not null) && ValidateDeferredReads(deferred);
        }

        // The bytes a draw is still to be resolved for. The marks of a predicted writer are confirmed in stream order.
        internal static GuestSpan BlockedRead(DeferredWork work) =>
            work is DeferredDraw { SerialReason: not null, PredictedMarks: null } draw ? draw.Reads.Blocked : default;

        // A resolved item whose programs read the bindless heap (set 1).
        internal static bool ReadsBindlessHeap(DeferredWork work) => work switch
        {
            DeferredDraw { Record: { } draw } => DrawReadsHeap(draw),
            ResolvedDrawWork resolved => DrawReadsHeap(resolved.Record),
            DeferredDispatch { Cancelled: false, Record: { } dispatch } => DispatchReadsHeap(dispatch),
            ResolvedDispatchWork resolved => DispatchReadsHeap(resolved.Record),
            _ => false,
        };

        private static bool StageReadsHeap(in ShaderStageResources stage) => stage.Program?.Bindings?.UsesBindlessHeap == true;

        private static bool DrawReadsHeap(ResolvedDraw draw) =>
            draw.Kind is ResolvedDrawKind.Draw or ResolvedDrawKind.Tessellation && draw.State.Programs is { Available: true } programs &&
            (StageReadsHeap(programs.VertexInput.Stage) || (draw.State.PixelActive && StageReadsHeap(programs.PixelInput.Stage)) ||
                (programs.Tessellation is { } tessellation && StageReadsHeap(tessellation.Hull.Input.Stage)));

        private static bool DispatchReadsHeap(ResolvedDispatch dispatch) =>
            !dispatch.Skipped && dispatch.Program is { Available: true, Consumed: false } program && dispatch.MetadataClear is null &&
            dispatch.ConstantFill is null && dispatch.BoundedFill is null && dispatch.BoundedCopy is null && dispatch.ImageClear is null &&
            StageReadsHeap(program.Input.Stage);

        // The stream resolves tessellated draws itself: only ordinary draws are learned as ones a worker may resolve (LearnDrawWrites).
        internal static ResolvedDraw? TessellationOf(DeferredWork? work) =>
            work is ResolvedDrawWork { Record: { Kind: ResolvedDrawKind.Tessellation } record } ? record : null;

        internal bool TryAddHull(DeferredWork? work) => TessellationOf(work) is { } draw && _recorder!.TryAddHull(draw);

        internal void RecordHullRun() => _recorder!.RecordHullRun();

        internal long? KnownFrontendImageVersion => _pipelines?.KnownFrontendImageVersion;

        // At the stream position of a slice segment: whether a worker-resolved draw or dispatch it recorded still holds.
        internal bool ValidateDeferred(DeferredWork work) => work switch
        {
            DeferredDraw deferred => ValidateDeferredReads(deferred),
            DeferredDispatch dispatch => dispatch.Cancelled || ValidateDispatchReads(dispatch),
            _ => true,
        };

        private bool ValidateDeferredReads(DeferredDraw deferred) =>
            deferred.FrontendImageVersion == _pipelines!.FrontendImageVersion && _host.ValidateWorkerReads(deferred.Reads, deferred.Sequence);

        private void ReturnDraw(DeferredDraw deferred)
        {
            deferred.Reset();
            if (deferred.OwnsSnapshotSlot || Volatile.Read(ref _ownedSnapshotSlots) < DeferredDraw.MaxOwnedSnapshots)
            {
                _spareDeferred.Enqueue(deferred);
            }
        }

        private void RecycleDeferredDraw(DeferredDraw deferred)
        {
            var record = deferred.Record!;
            _pool!.Return(record);
            if (RenderPhaseProfile.Enabled) Interlocked.Increment(ref _deferredValid);
            if (deferred.CanRecycle()) ReturnDraw(deferred);
        }

        private void JoinDeferredDraw(DeferredDraw deferred)
        {
            var waitStarted = RenderPhaseProfile.Enabled ? Stopwatch.GetTimestamp() : 0;
            WaitResolved(deferred);
            if (RenderPhaseProfile.Enabled) Interlocked.Add(ref _deferredJoinWaitTicks, Stopwatch.GetTimestamp() - waitStarted);
            if (deferred.Failure is { } failure)
            {
                throw new InvalidOperationException("A resolve worker failed.", failure);
            }

            var record = deferred.Record;
            if (deferred.SerialReason is { } reason)
            {
                if (RenderPhaseProfile.Enabled) _deferredSerialReasons.AddOrUpdate(reason, 1, static (_, count) => count + 1);
                record = ResolveOnThisThread(deferred);
            }
            else if (record is null)
            {
                throw _host.Fatal("A deferred draw resolved to nothing.");
            }
            else if (!ValidateDeferredReads(deferred))
            {
                if (RenderPhaseProfile.Enabled) Interlocked.Increment(ref _deferredInvalid);
                _pool!.Return(record);
                record = ResolveOnThisThread(deferred);
            }
            else if (RenderPhaseProfile.Enabled)
            {
                Interlocked.Increment(ref _deferredValid);
            }

            bool expand = deferred.IndirectOffsets is not null && record.IndirectOffsets is null;
            _recorder!.Record(record);
            if (expand)
            {
                var first = deferred.IndexedArguments;
                var offsets = deferred.IndirectOffsets!;
                for (int i = 1; i < offsets.Length; i++)
                {
                    var next = first with { PacketAddress = first.PacketAddress + (uint)i * 20,
                        IndirectArgumentsAddress = first.IndirectArgumentsAddress + offsets[i] };
                    _recorder.Record(ResolveOnThisThread(deferred, next));
                }
            }
            if (deferred.CanRecycle()) ReturnDraw(deferred);
        }

        private ResolvedDraw ResolveOnThisThread(DeferredDraw deferred, DrawIndexedArguments? next = null)
        {
            var started = RenderPhaseProfile.Enabled ? Stopwatch.GetTimestamp() : 0;
            var sink = _joinSink ??= new CapturingSink();
            var executor = _joinExecutor ??= new RenderExecutor(_host.RenderHost!, _pipelines!, sink, _executor!.PendingWrites, _pool);
            sink.Sequence = deferred.Sequence;
            sink.Draw = null;
            var registrations = RegistrationsFor(deferred);
            if (deferred.Indexed)
            {
                var args = next ?? deferred.IndexedArguments;
                if (next is null && deferred.IndirectOffsets is { } offsets)
                    executor.DrawIndexedCore(deferred.SubmitId, deferred.Banks, in args, offsets);
                else
                    executor.DrawIndexed(deferred.SubmitId, deferred.Banks, in args);
            }
            else
            {
                executor.DrawAuto(deferred.SubmitId, deferred.Banks, in deferred.AutoArguments);
            }

            if (RenderPhaseProfile.Enabled) Interlocked.Add(ref _deferredSerialTicks, Stopwatch.GetTimestamp() - started);
            CompleteDirect(ref deferred.Candidate, sink.Draw, executor);
            // The workers may be refused every draw of a pair, when the GPU writes what its draws read.
            LearnNewPair(deferred, sink.Draw, registrations);
            return sink.Draw ?? throw _host.Fatal("The serial resolve of a deferred draw produced no draw.");
        }

        // Takes the one record an executor produces per draw, with the draw's stream position as its sequence.
        private sealed class CapturingSink : IResolvedCommandSink
        {
            public long Sequence;
            public ResolvedDraw? Draw;

            public long NextSequence() => Sequence;

            public void Record(ResolvedDraw record) => Draw = record;

            public void Record(ResolvedDispatch record) => throw SubmissionScheduler.Fatal("A dispatch reached a draw resolve sink.");
        }

        private sealed class ResolvePool : IDisposable
        {
            private readonly CommandStreamTranslation _owner;
            private readonly Worker[] _workers;
            private int _pending;

            private sealed class Worker
            {
                public readonly WorkQueue<DeferredDraw> Queue = new();
                public readonly CapturingSink Sink = new();
                public Thread Thread = null!;
                public RenderExecutor Executor = null!;

                // The worker's copy of its last repeatable record, with its reads, image version and shader registrations;
                // a repeat of that draw starts from it. TemplateSequence is -1 when there is none.
                public readonly ResolvedDraw Template = new();
                public readonly List<PendingMark> Marks = [];
                public readonly ResolveReadLog TemplateReads = new();
                public long TemplateFrontendVersion;
                public long TemplateRegistrations;
                public long TemplateSequence = -1;
            }

            public ResolvePool(CommandStreamTranslation owner, IRenderHost host, int count)
            {
                _owner = owner;
                _workers = new Worker[count];
                for (var index = 0; index < count; index++)
                {
                    var worker = new Worker();
                    worker.Executor = new RenderExecutor(host, owner._pipelines!, worker.Sink, owner._executor!.PendingWrites, owner._pool);
                    worker.Thread = new Thread(() => Run(worker)) { IsBackground = true, Name = $"SharpEmu resolve worker {index}" };
                    _workers[index] = worker;
                    worker.Thread.Start();
                }
            }

            private const int SpillQueueLength = 32;

            // One shader pair keeps one worker while that worker keeps up; a run of its draws spills to
            // the least loaded worker rather than wait in line. A repeat goes to the worker of the draw it repeats.
            public int Dispatch(DeferredDraw work, int repeatRoute)
            {
                var shader = work.Banks.Shader;
                var route = repeatRoute >= 0 ? repeatRoute : (int)((uint)HashCode.Combine(shader.Vertex.ExportAddress, shader.Pixel.Address) % (uint)_workers.Length);
                if (repeatRoute < 0 && _workers[route].Queue.Count > SpillQueueLength)
                {
                    var preferred = route;
                    for (var index = 0; index < _workers.Length; index++)
                    {
                        if (_workers[index].Queue.Count < _workers[route].Queue.Count)
                        {
                            route = index;
                        }
                    }

                    if (RenderPhaseProfile.Enabled && route != preferred)
                    {
                        Interlocked.Increment(ref _deferredSpilled);
                    }
                }

                if (RenderPhaseProfile.Enabled) Interlocked.Increment(ref _pending);
                _workers[route].Queue.Add(work);
                return route;
            }

            private void NoteDequeued()
            {
                if (RenderPhaseProfile.Enabled) Interlocked.Decrement(ref _pending);
            }

            private void Run(Worker worker)
            {
                SharpEmu.HLE.Host.HostLaneReservation.ApplyToHostWorkerThread();
                RenderPhaseProfile.AttachResolveWorker();
                foreach (var work in worker.Queue.GetConsumingEnumerable())
                {
                    var action = work.Dequeue();
                    if (action != DeferredDraw.QueueAction.Resolve)
                    {
                        if (action == DeferredDraw.QueueAction.Recycle) _owner.ReturnDraw(work);
                        NoteDequeued();
                        continue;
                    }

                    var allocated = RenderPhaseProfile.Enabled ? GC.GetAllocatedBytesForCurrentThread() : 0;
                    Resolve(worker, work);
                    if (allocated != 0)
                    {
                        Interlocked.Add(ref _poolAllocated, GC.GetAllocatedBytesForCurrentThread() - allocated);
                    }

                    NoteDequeued();
                    work.Done.Set();
                }
            }

            private void Resolve(Worker worker, DeferredDraw work)
            {
                if (work.RepeatOf != 0 && work.RepeatOf == worker.TemplateSequence &&
                    worker.TemplateRegistrations == ShaderHeaderRegistry.Registrations && TryRepeat(worker, work))
                {
                    worker.TemplateSequence = work.SerialReason is null ? work.Sequence : -1;
                    return;
                }

                // Kept programs and program keys depend on the shader registrations a resolve began with.
                var registrations = ShaderHeaderRegistry.Registrations;
                _owner.ResolveAhead(worker.Executor, worker.Sink, work);
                if (work.PredictedMarks is not null)
                {
                    worker.TemplateSequence = -1;
                    ConfirmHeldWriter(worker.Executor, worker.Marks, _owner._pool!, work);
                    return;
                }

                if (work.Record is { RepeatableArguments: true } record && work.SerialReason is null && work.Failure is null)
                {
                    worker.Template.CopyFrom(record);
                    worker.TemplateReads.CopyFrom(work.Reads);
                    worker.TemplateFrontendVersion = work.FrontendImageVersion;
                    worker.TemplateRegistrations = registrations;
                    worker.TemplateSequence = work.Sequence;
                }
                else
                {
                    worker.TemplateSequence = -1;
                }
            }

            // The repeat's read log is the template's, with the template's versions, plus the reads of its own arguments when
            // the CPU reads them: the stream position checks every byte the record came from.
            private bool TryRepeat(Worker worker, DeferredDraw work)
            {
                var host = _owner._host;
                var started = RenderPhaseProfile.Enabled ? Stopwatch.GetTimestamp() : 0;
                work.Reads.CopyFrom(worker.TemplateReads);
                host.BeginWorkerResolve(work.Sequence, work.Reads);
                work.Reads.Version = worker.TemplateReads.Version;
                work.Reads.Publications = worker.TemplateReads.Publications;
                work.Reads.HostWrites = worker.TemplateReads.HostWrites;
                try
                {
                    worker.Sink.Sequence = work.Sequence;
                    worker.Sink.Draw = null;
                    if (worker.Executor.TryRepeatIndexed(worker.Template, work.SubmitId, work.Banks, in work.IndexedArguments))
                    {
                        work.Record = worker.Sink.Draw;
                        _owner.CompleteDirect(ref work.Candidate, work.Record, worker.Executor);
                        work.FrontendImageVersion = worker.TemplateFrontendVersion;
                        if (RenderPhaseProfile.Enabled)
                            Diagnostics.ItemCostTally.Note(work.CostKind, Diagnostics.ItemCostTally.Resolve, Stopwatch.GetTimestamp() - started);
                        return true;
                    }
                }
                catch (SerialResolveRequiredException serial)
                {
                    // The full worker resolve would read the same CPU arguments again.
                    // Leave the item for the joiner's ordinary in-order fallback.
                    work.SerialReason = serial.Message;
                    return true;
                }
                finally
                {
                    host.EndWorkerResolve();
                }

                work.Reads.Clear();
                return false;
            }

            public void Dispose()
            {
                foreach (var worker in _workers)
                {
                    worker.Queue.CompleteAdding();
                }

                foreach (var worker in _workers)
                {
                    worker.Thread.Join();
                }
            }
        }
    }
}
