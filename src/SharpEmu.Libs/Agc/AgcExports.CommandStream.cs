// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.CompilerServices;
using SharpEmu.HLE;
using SharpEmu.Libs.Gpu;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.GpuCommands.Registers;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.VideoOut;
using SharpEmu.ShaderCompiler;

namespace SharpEmu.Libs.Agc;

// This partial connects the command interpreter's host to draw and dispatch translation.
public static partial class AgcExports
{
    private static readonly bool _traceFramePackets = string.Equals(
        Environment.GetEnvironmentVariable("SHARPEMU_TRACE_FRAME_PACKETS"),
        "1",
        StringComparison.Ordinal);

    internal sealed record RetainedTargetlessDraw(RegisterBanks Banks, TargetlessDrawArguments Arguments);

    // A draw or dispatch the translation deferred, with the banks it was issued under.
    internal abstract record DeferredWork
    {
        public virtual bool IsDispatch => false;

        public virtual int CostKind => IsDispatch ? Diagnostics.ItemCostTally.Dispatch : Diagnostics.ItemCostTally.ResolvedDraw;
    }

    // A guest cache flush in stream order, recorded by whichever thread records its neighbours.
    internal sealed record GlobalBarrierWork : DeferredWork
    {
        public static readonly GlobalBarrierWork Instance = new();

        public override int CostKind => Diagnostics.ItemCostTally.Barrier;
    }

    // Takes the deferred work of a command stream interpreted on its own thread.
    internal interface IDeferredWorkSink
    {
        // True on the thread that interprets the stream; elsewhere the translation runs work itself.
        bool IsProducerThread { get; }

        long NextSequence { get; }

        long EnqueueDeferred(DeferredWork work, bool isDraw);

        void WaitPending(long sequence);

        void NoteKnownWrite(KnownGpuWrite known, long sequence);

        void NoteDeviceCopy(ulong destination, ulong source, ulong bytes, long sequence);

        // fill: the word that the write leaves in all of the range, if it is known.
        void NoteMetadataWrite(long sequence, ulong address, ulong size, uint? fill = null);
    }

    // The snapshots the submit-time prepass captured for one submission.
    private sealed record SubmittedGeometrySnapshots(
        Dictionary<ulong, SubmittedIndexSnapshot>? IndexSnapshots,
        Dictionary<ulong, SubmittedVertexSnapshot>? VertexSnapshots);

    // The host that runs the current slice on this thread; the compute fast paths write through it.
    [ThreadStatic]
    private static ICommandStreamHost? _activeCommandStreamHost;

    internal enum GeometrySnapshotDecision
    {
        None,
        Accepted,
        Rejected,
    }

    // What the last draw decided about its retained geometry; tests read it.
    internal static GeometrySnapshotDecision LastGeometrySnapshotDecisionForTests { get; private set; }

    internal static IReadOnlyDictionary<uint, uint> GetGeometryCaptureRegistersForTests(ICpuMemory memory)
    {
        var gpuState = _submittedGpuStates.GetValue(CanonicalMemory(memory), static _ => new SubmittedGpuState());
        DrainDeferredPrepass(gpuState);
        return new Dictionary<uint, uint>(gpuState.GeometryCapture.ShRegisters);
    }

    // Builds the snapshots of one draw as the prepass would, for tests of the execution-time check.
    internal static object CreateGeometrySnapshotsForTests(
        ulong packetAddress,
        uint indexSize,
        ulong indexAddress,
        uint indexCount,
        uint instanceCount,
        (uint Offset, uint Value)[] shaderRegisters,
        SubmittedVertexData? vertexData = null,
        ulong exportShaderAddress = 0)
    {
        var capture = new GeometryCaptureFingerprint(
            indexSize,
            indexAddress,
            indexCount,
            0,
            instanceCount,
            RecordShaderRegisters(shaderRegisters.ToDictionary(static entry => entry.Offset, static entry => entry.Value)));
        return new SubmittedGeometrySnapshots(
            null,
            new Dictionary<ulong, SubmittedVertexSnapshot>
            {
                [packetAddress] = new SubmittedVertexSnapshot(exportShaderAddress, vertexData, capture),
            });
    }

    // A snapshot is used only when the state it was captured under is the state the draw runs with.
    private static bool IsCaptureStateCurrent(
        GeometryCaptureFingerprint capture,
        SubmittedDcbState state,
        bool indexed,
        ulong indexAddress,
        uint count,
        uint instanceCount)
    {
        if (capture.IndexCount != count)
        {
            DcbSubmissionProfile.RecordCaptureRejection("count", capture.IndexCount, count);
            return false;
        }

        if (capture.InstanceCount != instanceCount)
        {
            DcbSubmissionProfile.RecordCaptureRejection("instances", capture.InstanceCount, instanceCount);
            return false;
        }

        if (indexed &&
            (capture.IndexSize != state.IndexSize || capture.IndexAddress != indexAddress || capture.DrawIndexOffset != state.DrawIndexOffset))
        {
            if (capture.IndexSize != state.IndexSize)
            {
                DcbSubmissionProfile.RecordCaptureRejection("index_size", capture.IndexSize, state.IndexSize);
            }
            else if (capture.IndexAddress != indexAddress)
            {
                DcbSubmissionProfile.RecordCaptureRejection("index_address", capture.IndexAddress, indexAddress);
            }
            else
            {
                DcbSubmissionProfile.RecordCaptureRejection("index_offset", capture.DrawIndexOffset, state.DrawIndexOffset);
            }
            return false;
        }

        var live = RecordShaderRegisters(state.ShRegisters);
        if (live.Length != capture.ShaderRegisters.Length)
        {
            DcbSubmissionProfile.RecordCaptureRejection("register_count", (ulong)capture.ShaderRegisters.Length, (ulong)live.Length);
            return false;
        }

        for (var index = 0; index < live.Length; index++)
        {
            if (live[index].Key != capture.ShaderRegisters[index].Key || live[index].Value != capture.ShaderRegisters[index].Value)
            {
                if (live[index].Key != capture.ShaderRegisters[index].Key)
                {
                    DcbSubmissionProfile.RecordCaptureRejection("register_offset", capture.ShaderRegisters[index].Key, live[index].Key);
                }
                else
                {
                    DcbSubmissionProfile.RecordCaptureRejection($"register_{live[index].Key:X}", capture.ShaderRegisters[index].Value, live[index].Value);
                }

                return false;
            }
        }

        return true;
    }

    internal static CommandStreamTranslation CreateCommandStreamTranslation(ICpuMemory memory, ICommandStreamHost host) =>
        new(memory, host);

    // Translates the draws, dispatches, resets and flips of one interpreter host thread.
    internal sealed partial class CommandStreamTranslation
    {
        private readonly ICommandStreamHost _host;
        private readonly CpuContext _context;
        private readonly SubmittedGpuState _gpuState;
        private SubmittedDcbState? _current;
        private int _currentQueueId;
        internal int QueueId => _currentQueueId;
        internal bool PostingGraphics => _currentQueueId == 0;
        private readonly ShaderPipelineCache? _pipelines;
        private readonly RenderExecutor? _executor;
        private readonly RenderRecorder? _recorder;
        private readonly RecordPool? _pool;
        private readonly bool _retainsTargetlessDraws;

        internal CommandStreamTranslation(ICpuMemory memory, ICommandStreamHost host)
        {
            _host = host;
            _retainsTargetlessDraws = ShaderFrontendOf(memory)?.RetainsTargetlessDraws ?? true;
            _context = new CpuContext(memory, Generation.Gen5);
            _gpuState = _submittedGpuStates.GetValue(CanonicalMemory(memory), static _ => new SubmittedGpuState());
            if (host.RenderHost is { } renderHost && host is IShaderPipelineHost pipelineHost)
            {
                _pipelines = new ShaderPipelineCache(_context, pipelineHost, GuestGpu.Current, CreateShaderHeaderRegistry(_context));
                var pool = new RecordPool();
                _pool = pool;
                _executor = new RenderExecutor(renderHost, _pipelines, new ExecutorSink(this), pool: pool);
                _recorder = new RenderRecorder(renderHost, _pipelines, RenderExecutor.DefaultStrictDrawResources, _executor.PendingWrites, pool);
            }
        }

        internal IndirectArgumentWindow? IndirectArguments => _executor?.IndirectArguments;
        internal PendingGpuWrites? PendingWrites => _executor?.PendingWrites;

        internal SubmittedVertexData? FindSubmittedVertexData(VertexInputInfo input)
        {
            var snapshot = _current?.CurrentVertexSnapshot;
            if (snapshot?.Data is not { } data || snapshot.ExportShaderAddress != input.Stage.ShaderBase || !data.Matches(input))
            {
                DcbSubmissionProfile.RecordVertexSnapshot(snapshot is not null, matched: false);
                return null;
            }

            DcbSubmissionProfile.RecordVertexSnapshot(available: true, matched: true);
            return data;
        }

        private RegisterBanks RequireTypedRegisters(SubmittedDcbState state) =>
            state.TypedRegisters ?? throw _host.Fatal($"The queue state has no typed register banks: queue={state.QueueName} submission={state.ActiveSubmissionId}.");

        // The words of every bound color target, so a flip can replay a retained draw into the display buffer.
        private static void RecordKnownColorTargets(SubmittedDcbState state, RegisterBanks banks)
        {
            var stamp = banks.Stamp(RegisterStamp.ColorTargets);
            if (stamp != 0 && stamp == state.KnownColorTargetStamp) return;
            // The mask and all slot words share this stamp. Publish it only after updating the whole table.
            state.KnownColorTargetStamp = 0;
            var context = banks.Context;
            uint mask = context.RenderTargetMask;
            for (int slot = 0; mask != 0; slot++, mask >>= 4)
            {
                if ((mask & 0xf) == 0) continue;
                ref readonly var words = ref context.ColorTargets[slot];
                if (words.BaseAddress != 0)
                {
                    state.KnownColorTargets[words.BaseAddress] = words;
                }
            }
            state.KnownColorTargetStamp = stamp;
        }

        private sealed record ResolvedDrawWork(ResolvedDraw Record) : DeferredWork;

        private sealed record ResolvedDispatchWork(ResolvedDispatch Record) : DeferredWork
        {
            public override bool IsDispatch => true;
        }

        // With the command stream on its own thread, its resolved draws and dispatches reach the
        // render thread through the sink, which records them with RunDeferred in stream order.
        private IDeferredWorkSink? _sink;

        internal IDeferredWorkSink? Sink
        {
            get => _sink;
            set
            {
                _sink = value;
                _resolvePool?.Dispose();
                _resolvePool = value is not null && _executor is not null && _pipelines!.SupportsParallelResolution &&
                    _host.RenderHost is { } renderHost && _host.ResolveWorkerCount > 0
                    ? new ResolvePool(this, renderHost, _host.ResolveWorkerCount)
                    : null;
                ReplaceDispatchRuns(value is not null);
                _computeTicketPool?.Dispose();
                _computeTicketPool = value is not null && _executor is not null && _pipelines is { SupportsParallelResolution: true } pipelines &&
                    ComputeTickets.Mode != ComputeTickets.TicketMode.Off
                    ? new ComputeTickets(pipelines, reads => _host.BeginWorkerResolve(long.MaxValue, reads), () => _host.EndWorkerResolve(),
                        reads => _host.ValidateTicketReads(reads), ComputeTickets.WorkerCount, verify: ComputeTickets.Mode == ComputeTickets.TicketMode.Verify)
                    : null;
                if (_pipelines is not null)
                {
                    _pipelines.Tickets = _computeTicketPool;
                }
            }
        }

        // SHARPEMU_COMPUTE_TICKETS: worker rebinds for direct dispatches, with the command stream on its own thread.
        private ComputeTickets? _computeTicketPool;

        internal ComputeTickets? ComputeTicketPool => _computeTicketPool;

        private bool Producing => Sink is { IsProducerThread: true };

        private sealed class ExecutorSink(CommandStreamTranslation owner) : IResolvedCommandSink
        {
            public long NextSequence() => owner.Producing ? owner.Sink!.NextSequence : 0;

            public void Record(ResolvedDraw record)
            {
                owner.LearnDrawWrites(record);
                owner.CompleteDirect(ref owner._directCandidate, record, owner._executor!);
                if (owner.Producing)
                {
                    owner.Sink!.EnqueueDeferred(new ResolvedDrawWork(record), isDraw: true);
                }
                else
                {
                    owner._recorder!.Record(record);
                }
            }

            public void Record(ResolvedDispatch record)
            {
                if (!owner.Producing)
                {
                    owner._recorder!.Record(record);
                    return;
                }

                var sink = owner.Sink!;
                if (!record.Skipped && record.IndirectArgumentsAddress == 0 && record.GroupsX != 0 && record.GroupsY != 0 && record.GroupsZ != 0 &&
                    record.Program.KnownWrite is { } known)
                {
                    sink.NoteKnownWrite(known, record.Sequence);
                }
                else if (!record.Skipped && record.DeviceCopy && record.BoundedCopy is { } copy)
                {
                    sink.NoteDeviceCopy(copy.Destination, copy.Source, copy.Words * sizeof(uint), record.Sequence);
                }

                owner._executor!.StartComputePipeline(record);
                var sequence = sink.EnqueueDeferred(new ResolvedDispatchWork(record), isDraw: false);
                if (!record.Skipped)
                {
                    NoteMetadataWrites(sink, record, sequence);
                }
            }

            private static void NoteMetadataWrites(IDeferredWorkSink sink, ResolvedDispatch record, long sequence)
            {
                if (record.ImageClear is { } clear)
                {
                    sink.NoteMetadataWrite(sequence, clear.Descriptor.Address, clear.Size, clear.PackedClear);
                }

                if (record.ConstantFill is { } fill)
                {
                    sink.NoteMetadataWrite(sequence, fill.Address, fill.Size, fill.Value);
                }

                if (record.BoundedFill is { } bounded)
                {
                    sink.NoteMetadataWrite(sequence, bounded.Address, bounded.Size, bounded.Value);
                }

                if (record.BoundedCopy is { } copy)
                {
                    sink.NoteMetadataWrite(sequence, copy.Destination, copy.Words * sizeof(uint));
                }

                if (record.MetadataClear is { } probes)
                {
                    foreach (var probe in probes)
                    {
                        if (probe.Written)
                        {
                            sink.NoteMetadataWrite(sequence, probe.Address, probe.Size);
                        }
                    }
                }
            }
        }

        public void RunDeferred(DeferredWork work)
        {
            if (work is DeferredDraw deferred)
            {
                JoinDeferredDraw(deferred);
                return;
            }

            if (work is DeferredDispatch dispatch)
            {
                JoinDeferredDispatch(dispatch);
                return;
            }

            if (work is Gpu.Direct.DirectBatch batch)
            {
                RunDirectBatch(batch);
                return;
            }

            RunDeferred(work, _recorder!);
        }

        internal void RunDeferred(DeferredWork work, RenderRecorder recorder)
        {
            switch (work)
            {
                case ResolvedDrawWork draw:
                    recorder.Record(draw.Record);
                    break;
                case ResolvedDispatchWork dispatch:
                    recorder.Record(dispatch.Record);
                    break;
                case DeferredDraw deferred:
                    recorder.Record(deferred.Record!);
                    break;
                case DeferredDispatch dispatch:
                    if (!dispatch.Cancelled)
                    {
                        recorder.Record(dispatch.Record!);
                    }

                    break;
                default:
                    throw _host.Fatal($"The deferred work is unknown: {work.GetType().Name}.");
            }
        }

        // A recorder for another recording thread: it neither releases pending writes nor returns the
        // records; ReleaseJoined and RecycleJoined do that once the work is joined in stream order.
        internal RenderRecorder CreateWorkerRecorder(IRenderHost host) =>
            new(host, _pipelines ?? throw _host.Fatal("The translation has no pipelines."), RenderExecutor.DefaultStrictDrawResources, pendingWrites: null, _pool, returnsRecords: false);

        internal static long ReleaseSequence(DeferredWork work) => work switch
        {
            ResolvedDrawWork draw => draw.Record.Sequence,
            ResolvedDispatchWork dispatch => dispatch.Record.Sequence,
            DeferredDraw deferred => deferred.Record!.Sequence,
            DeferredDispatch dispatch => dispatch.Sequence,
            Gpu.Direct.DirectBatch { IsPart: false } batch => batch.Sequence,
            _ => 0,
        };

        internal void ReleaseJoined(long sequence)
        {
            if (sequence != 0) _executor!.PendingWrites.Release(sequence);
        }

        internal void RecycleJoined(DeferredWork work)
        {
            switch (work)
            {
                case ResolvedDrawWork draw:
                    _pool!.Return(draw.Record);
                    break;
                case ResolvedDispatchWork dispatch:
                    _pool!.Return(dispatch.Record);
                    break;
                case DeferredDraw deferred:
                    RecycleDeferredDraw(deferred);
                    break;
                case DeferredDispatch dispatch:
                    RecycleDeferredDispatch(dispatch);
                    break;
                case Gpu.Direct.DirectBatch { IsPart: false } batch:
                    _directDraws?.Recycle(batch, batch.Published, _host.ReleaseDirectStrands(batch));
                    break;
            }
        }

        private bool TryRunExecutorDraw(ulong submitId, SubmittedDcbState state, bool indexed, in DrawIndexedArguments indexedArguments, in DrawAutoArguments autoArguments)
        {
            if (RenderPhaseProfile.Enabled) Diagnostics.DispatchRunTally.NoteDraw();
            if (_executor is null)
            {
                return false;
            }

            var banks = RequireTypedRegisters(state);
            RecordKnownColorTargets(state, banks);
            state.FrameDrawCount++;
            state.SawIndexedDraw |= indexed;
            if (TryDirectDraw(submitId, banks, state, indexed, in indexedArguments, in autoArguments, null, out var candidate))
            {
                state.CurrentIndexSnapshot = null;
                state.CurrentVertexSnapshot = null;
                return true;
            }

            PendingMark[]? predicted = null;
            HeldWriterTemplates.Template? template = null;
            NewDrawPair? newPair = null;
            if (_resolvePool is { } pool && Producing && _executor.DrawHasTargets(banks) &&
                (DrawKnownNotToWrite(banks, out var writer) ||
                 // An automatic draw with its counts in guest memory can resolve into two records.
                 !writer && (indexed || autoArguments.IndirectArgumentsAddress == 0) && (newPair = NewPairWithoutStores(banks)) is not null ||
                 writer && indexed && _currentQueueId == 0 && indexedArguments.Opcode == PacketOpcode.DrawIndexOffset2 &&
                 IndirectArguments is not null && indexedArguments.IndexCount != 0 && indexedArguments.InstanceCount != 0 &&
                 indexedArguments.IndirectArgumentsAddress == 0 && state.CurrentIndexSnapshot is null && state.CurrentVertexSnapshot is null &&
                 (predicted = HeldWriters.Predict((banks.Shader.Vertex.ExportAddress, banks.Shader.Pixel.Address),
                     HeldWriterInputs(banks, indexedArguments.StartInstanceUserData, indexedArguments.BaseVertexUserData), banks, out template)) is not null))
            {
                _executor.PrepareDeferredTargetWrites(banks);
                // Preserve any indirect operands before taking the writer's sequence.
                if (predicted is not null)
                    foreach (var mark in predicted) IndirectArguments!.BeforeShaderWrite(mark.Address, mark.Size);
                var deferStarted = DcbParseProfile.Begin();
                DeferDraw(pool, submitId, banks, indexed, in indexedArguments, in autoArguments, predicted: predicted, template: template, candidate: candidate,
                    newPair: newPair);
                DcbParseProfile.RecordDraw(deferStarted);
                state.CurrentIndexSnapshot = null;
                state.CurrentVertexSnapshot = null;
                return true;
            }

            _directCandidate = candidate;
            RunExecutorDraw(submitId, state, banks, indexed, in indexedArguments, in autoArguments);
            _directCandidate = null;
            return true;
        }

        private void RunExecutorDraw(ulong submitId, SubmittedDcbState state, RegisterBanks banks, bool indexed, in DrawIndexedArguments indexedArguments, in DrawAutoArguments autoArguments)
        {
            var executor = _executor!;
            var drawStarted = DcbParseProfile.Begin();
            _learningKey = (banks.Shader.Vertex.ExportAddress, banks.Shader.Pixel.Address);
            _learningBanks = banks;
            try
            {
                if (indexed)
                {
                    executor.DrawIndexed(submitId, banks, in indexedArguments);
                }
                else
                {
                    executor.DrawAuto(submitId, banks, in autoArguments);
                }
            }
            finally
            {
                _learningKey = default;
                _learningBanks = null;
                DcbParseProfile.RecordDraw(drawStarted);
                state.CurrentIndexSnapshot = null;
                state.CurrentVertexSnapshot = null;
            }
        }

        // Keeps the banks the draw was issued under; the flip replays it into the display buffer.
        internal bool TryRetainTargetlessDraw(RegisterBanks banks, in TargetlessDrawArguments arguments)
        {
            if (!_retainsTargetlessDraws)
                return false;
            var state = RequireCurrent();
            if (RenderTrace.Enabled)
            {
                RenderTrace.Write($"TargetlessRetention submit={arguments.SubmitId} replaced={state.RetainedTargetlessDraw is not null} previousSubmit={state.RetainedTargetlessDraw?.Arguments.SubmitId} export=0x{banks.Shader.Vertex.ExportAddress:X16} pixel=0x{banks.Shader.Pixel.Address:X16}");
            }
            state.RetainedTargetlessDraw = new RetainedTargetlessDraw(banks.Clone(), arguments);
            return true;
        }

        public void BeginSubmission(int queueId, ulong submissionId, object? geometrySnapshots, GpuCommandInterpreter interpreter)
        {
            _activeCommandStreamHost = _host;
            var state = GetQueueState(queueId);
            state.AttachInterpreter(interpreter);
            if (_executor is not null) _executor.IndirectArguments = interpreter.IndirectArguments;
            state.ActiveSubmissionId = submissionId;
            var snapshots = geometrySnapshots as SubmittedGeometrySnapshots;
            state.ActiveIndexSnapshots = snapshots?.IndexSnapshots;
            state.ActiveVertexSnapshots = snapshots?.VertexSnapshots;
            _current = state;
            _currentQueueId = queueId;
            _directSubmissions++;
            _host.NoteDirectSubmission();
        }

        private SubmittedDcbState GetQueueState(int queueId)
        {
            if (queueId == 0)
            {
                _gpuState.Graphics.QueueName = "dcb.graphics";
                return _gpuState.Graphics;
            }

            var owner = (uint)(GpuCommandInterpreter.ComputeQueueBase + queueId - 1);
            if (!_gpuState.ComputeQueues.TryGetValue(owner, out var state))
            {
                state = new SubmittedDcbState
                {
                    QueueName = $"acb.compute[{owner}]",
                    CompletionEventId = owner,
                };
                _gpuState.ComputeQueues.Add(owner, state);
            }

            return state;
        }

        private SubmittedDcbState RequireCurrent() =>
            _current ?? throw _host.Fatal("A draw arrived before its submission began.");

        public void DrawIndexed(ulong submitId, in DrawIndexedArguments arguments)
        {
            RecordIndexedDrawState(in arguments);
            if (!TryRunExecutorDraw(submitId, RequireCurrent(), indexed: true, in arguments, default))
                throw _host.Fatal("The command stream has no render executor.");
        }

        internal void RecordIndexedDrawState(in DrawIndexedArguments arguments)
        {
            var state = RequireCurrent();
            state.IndexBufferAddress = arguments.IndexAddress;
            state.IndexBufferCount = arguments.IndexCount;
            state.DrawIndexOffset = 0;
            state.IndexSize = arguments.IndexTypeAndSize & 0x3u;
            state.InstanceCount = Math.Max(arguments.InstanceCount, 1);
            SelectSnapshots(state, arguments.PacketAddress, indexed: true, arguments.IndexAddress, arguments.IndexCount);
        }

        internal bool TryDrawIndexedRun(ulong submitId, in DrawIndexedArguments first, ReadOnlySpan<uint> offsets)
        {
            var state = RequireCurrent();
            var banks = RequireTypedRegisters(state);
            if (TryDirectRun(submitId, banks, state, in first, offsets, out var candidate)) return true;
            if (_resolvePool is not { } pool || _executor is null || !Producing ||
                state.ActiveVertexSnapshots is { Count: > 0 } || state.ActiveIndexSnapshots is { Count: > 0 } ||
                !_drawWrites.TryGetValue((banks.Shader.Vertex.ExportAddress, banks.Shader.Pixel.Address), out var known) ||
                !known.Group || known.Registrations != ShaderHeaderRegistry.Registrations || !_executor.CanGroupIndexed(banks, in first) ||
                !_executor.PrepareDeferredTargetWrites(banks, first.IndirectArgumentsAddress)) return false;
            if (RenderPhaseProfile.Enabled) Diagnostics.DispatchRunTally.NoteDraw();
            RecordIndexedDrawState(in first);
            RecordKnownColorTargets(state, banks);
            var run = offsets.ToArray();
            DeferDraw(pool, submitId, banks, true, in first, default, run, candidate: candidate);
            state.FrameDrawCount += (uint)run.Length;
            state.SawIndexedDraw = true;
            state.CurrentIndexSnapshot = null;
            state.CurrentVertexSnapshot = null;
            return true;
        }

        public void DrawAuto(ulong submitId, in DrawAutoArguments arguments)
        {
            RecordAutoDrawState(in arguments);
            if (!TryRunExecutorDraw(submitId, RequireCurrent(), indexed: false, default, in arguments))
                throw _host.Fatal("The command stream has no render executor.");
        }

        internal void RecordAutoDrawState(in DrawAutoArguments arguments)
        {
            var state = RequireCurrent();
            state.InstanceCount = Math.Max(arguments.InstanceCount, 1);
            SelectSnapshots(state, arguments.PacketAddress, indexed: false, 0, arguments.VertexCount);
        }

        // Candidates are found by packet address; each is validated against the execution-time state.
        private static void SelectSnapshots(SubmittedDcbState state, ulong packetAddress, bool indexed, ulong indexAddress, uint count)
        {
            using var validationScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.GeometrySnapshotValidation);
            var decision = GeometrySnapshotDecision.None;
            state.CurrentVertexSnapshot = null;
            if (state.ActiveVertexSnapshots is not null &&
                state.ActiveVertexSnapshots.TryGetValue(packetAddress, out var vertexSnapshot))
            {
                if (IsCaptureStateCurrent(vertexSnapshot.Capture, state, indexed, indexAddress, count, state.InstanceCount))
                {
                    state.CurrentVertexSnapshot = vertexSnapshot;
                    decision = GeometrySnapshotDecision.Accepted;
                }
                else
                {
                    decision = GeometrySnapshotDecision.Rejected;
                }
            }

            DcbSubmissionProfile.RecordCaptureSelection(decision);
            state.CurrentIndexSnapshot = null;
            if (indexed &&
                state.ActiveIndexSnapshots is not null &&
                state.ActiveIndexSnapshots.TryGetValue(packetAddress, out var indexSnapshot))
            {
                if (indexSnapshot.SourceAddress == indexAddress &&
                    indexSnapshot.IndexCount == count &&
                    IsCaptureStateCurrent(indexSnapshot.Capture, state, indexed, indexAddress, count, state.InstanceCount))
                {
                    state.CurrentIndexSnapshot = indexSnapshot;
                    if (decision != GeometrySnapshotDecision.Rejected)
                    {
                        decision = GeometrySnapshotDecision.Accepted;
                    }
                }
                else
                {
                    decision = GeometrySnapshotDecision.Rejected;
                }
            }

            LastGeometrySnapshotDecisionForTests = decision;
        }


        public void Dispatch(ulong submitId, uint endX, uint endY, uint endZ, uint dispatchInitiator, ulong indirectArgumentsAddress = 0)
        {
            var state = RequireCurrent();
            if (_executor is { } executor)
            {
                state.FrameDispatchCount++;
                var banks = RequireTypedRegisters(state);
                if (RenderPhaseProfile.Enabled)
                {
                    var compute = banks.Shader.Compute;
                    Diagnostics.DispatchRunTally.NoteDispatch(state, compute.Address, compute.ThreadsX, compute.ThreadsY, compute.ThreadsZ, compute.LocalDataShareSize,
                        compute.UserScalars.ValueSpan((int)Math.Min(compute.UserScalarCount, (uint)UserScalarRegisters.Capacity)), endX, endY, endZ, indirectArgumentsAddress != 0);
                }
                ExecuteDispatch(executor, submitId, banks, endX, endY, endZ, dispatchInitiator, indirectArgumentsAddress);
                return;
            }

            throw _host.Fatal("The command stream has no render executor.");
        }

        private static void ExecuteDispatch(RenderExecutor executor, ulong submitId, RegisterBanks banks, uint endX, uint endY, uint endZ,
            uint dispatchInitiator, ulong indirectArgumentsAddress)
        {
            var executorStarted = DcbParseProfile.Begin();
            try
            {
                executor.Dispatch(submitId, banks, endX, endY, endZ, dispatchInitiator, indirectArgumentsAddress);
            }
            finally
            {
                DcbParseProfile.RecordDispatch(executorStarted);
            }
        }

            // The retained draw runs into the display buffer with the target words it was last bound with.
        private void ReplayRetainedTargetlessDraw(RenderExecutor executor, SubmittedDcbState state, int handle, int displayBufferIndex)
        {
            if (state.RetainedTargetlessDraw is not { } retained)
            {
                return;
            }

            state.RetainedTargetlessDraw = null;
            if (!VideoOutExports.TryGetDisplayBufferInfo(handle, displayBufferIndex, out var displayBuffer) ||
                !state.KnownColorTargets.TryGetValue(displayBuffer.Address, out var words))
            {
                if (RenderTrace.Enabled)
                {
                    RenderTrace.Write($"TargetlessReplay submit={retained.Arguments.SubmitId} outcome=discarded reason=display-buffer-or-target-unavailable handle={handle} index={displayBufferIndex}");
                }
                return;
            }

            var banks = retained.Banks;
            banks.Context.ColorTargets[0] = words;
            banks.Context.RenderTargetMask = 0xF;
            banks.MarkWritten(RegisterStamps.ContextBits);
            var arguments = retained.Arguments;
            if (RenderTrace.Enabled)
            {
                RenderTrace.Write($"TargetlessReplay submit={arguments.SubmitId} outcome=begin destination=0x{displayBuffer.Address:X16}");
            }
            if (arguments.Indexed)
            {
                executor.DrawIndexed(arguments.SubmitId, banks, arguments.Indexed_);
            }
            else
            {
                executor.DrawAuto(arguments.SubmitId, banks, arguments.Auto);
            }

            if (RenderTrace.Enabled)
            {
                RenderTrace.Write($"TargetlessReplay submit={arguments.SubmitId} outcome=executor-returned destination=0x{displayBuffer.Address:X16}");
            }
            TraceAgcShader(
                $"agc.deferred_composite dst=0x{displayBuffer.Address:X16} export=0x{banks.Shader.Vertex.ExportAddress:X16} " +
                $"pixel=0x{banks.Shader.Pixel.Address:X16} size={displayBuffer.Width}x{displayBuffer.Height}");
        }

        public void NoteGuestSync() => _executor?.NoteGuestSync();

        internal long GuestSyncs => _executor?.GuestSyncs ?? 0;

        // The interpreter cleared its banks; the translation state drops what it derived from them.
        public void QueueReset(int queueId)
        {
            var state = GetQueueState(queueId);
            state.GuestDrawKind = GuestDrawKind.None;
            state.IndirectArgsAddress = 0;
            state.SawIndexedDraw = false;
            state.IndexBufferAddress = 0;
            state.IndexBufferCount = 0;
            state.IndexSize = 0;
            state.InstanceCount = 1;
            state.DrawIndexOffset = 0;
            TraceAgc($"agc.queue_reset queue={state.QueueName} submission={state.ActiveSubmissionId}");
        }

        // Runs before the display buffer is captured: the deferred composite lands in it first.
        public void PrepareFlip(int handle, int displayBufferIndex)
        {
            var state = _gpuState.Graphics;
            TraceFramePacketSummary(state);
            SyncFlipImages();
            if (_executor is { } executor)
            {
                ReplayRetainedTargetlessDraw(executor, state, handle, displayBufferIndex);
            }
            ResetFlipDrawState(state);
        }

        // The executor can replay a retained draw using the frame's target bindings. In that
        // case the producer must stay parked until replay and capture have run together.
        internal bool TryEndFrameBeforeCapture(int handle, int index)
        {
            var state = _gpuState.Graphics;
            if (_executor is { } executor && state.RetainedTargetlessDraw is not null)
            {
                // Both facts are known on the parser. Neither a missing display index nor an
                // empty frame target table can reach the executor in the replay below.
                if (index >= 0 && state.KnownColorTargets.Count != 0) return false;
                ReplayRetainedTargetlessDraw(executor, state, handle, index);
            }
            TraceFramePacketSummary(state);
            ResetFlipDrawState(state);
            return true;
        }

        internal void SyncFlipImages() => SyncCpuWrittenGuestImages(_context);

        private static void ResetFlipDrawState(SubmittedDcbState state)
        {
            state.SawIndexedDraw = false;
            state.GuestDrawKind = GuestDrawKind.None;
        }
    }

    private static void TraceFramePacketSummary(SubmittedDcbState state)
    {
        if (!_traceFramePackets)
        {
            return;
        }

        var flip = ++state.FlipCount;
        if (flip <= 8 || flip % 60 == 0 || state.FrameDrawCount == 0)
        {
            Console.Error.WriteLine(
                $"[FRAMEPKT] flip={flip} submission={state.ActiveSubmissionId} " +
                $"draws={state.FrameDrawCount} dispatches={state.FrameDispatchCount}");
        }

        state.FrameDrawCount = 0;
        state.FrameDispatchCount = 0;
    }

    // A host without a GPU: managed transfers, immediate completions, video-out flip requests.
    internal class TranslatingCommandStreamHost : ManagedCommandStreamHost
    {
        private CommandStreamTranslation? _translation;
        private CommandStreamQueue? _queue;

        public TranslatingCommandStreamHost(ICpuMemory memory)
            : base(memory, new Gpu.Scheduling.EndOfPipeEvents(), VideoOutExports.HeadlessFlipTarget)
        {
        }

        public CommandStreamQueue Queue => _queue ?? throw Fatal("The command stream queue is not attached.");

        // The queue and the host reference each other; the queue is created after the host.
        public void AttachQueue(CommandStreamQueue queue)
        {
            _queue = queue;
            _translation = CreateCommandStreamTranslation(Memory, this);
        }

        protected CommandStreamTranslation Translation => _translation ?? throw Fatal("The command stream translation is not attached.");

        public override void BeginSubmission(int queueId, ulong submissionId, object? geometrySnapshots) =>
            Translation.BeginSubmission(queueId, submissionId, geometrySnapshots, Queue.GetInterpreter(queueId));

        public override void DrawIndexed(ulong submitId, in DrawIndexedArguments arguments) =>
            Translation.DrawIndexed(submitId, in arguments);

        public override void DrawAuto(ulong submitId, in DrawAutoArguments arguments) =>
            Translation.DrawAuto(submitId, in arguments);

        public override void DispatchDirect(ulong submitId, uint groupsX, uint groupsY, uint groupsZ, uint dispatchInitiator, ulong indirectArgumentsAddress = 0) =>
            Translation.Dispatch(submitId, groupsX, groupsY, groupsZ, dispatchInitiator, indirectArgumentsAddress);

        public override void OnQueueReset(int queueId) => Translation.QueueReset(queueId);

        public override ulong PrepareFlip(int handle, int index, int flipMode, long flipArgument)
        {
            Translation.PrepareFlip(handle, index);
            return base.PrepareFlip(handle, index, flipMode, flipArgument);
        }
    }

    // The inline command stream of a backend without a presenter thread (test and startup path).
    internal sealed class HeadlessCommandStream
    {
        // Command-state tests record packet state; render tests use the executor's recording host.
        private sealed class CommandStateHost(ICpuMemory memory) : TranslatingCommandStreamHost(memory)
        {
            public override void DrawIndexed(ulong submitId, in DrawIndexedArguments arguments) =>
                Translation.RecordIndexedDrawState(in arguments);

            public override void DrawAuto(ulong submitId, in DrawAutoArguments arguments) =>
                Translation.RecordAutoDrawState(in arguments);

            public override void DispatchDirect(ulong submitId, uint groupsX, uint groupsY, uint groupsZ, uint dispatchInitiator, ulong indirectArgumentsAddress = 0)
            {
                Dispatches.Add((submitId, groupsX, groupsY, groupsZ, dispatchInitiator));
            }

            internal List<(ulong Submission, uint GroupsX, uint GroupsY, uint GroupsZ, uint Initiator)> Dispatches { get; } = [];
        }
        private static readonly ConditionalWeakTable<object, HeadlessCommandStream> _streams = new();
        private readonly object _gate = new();

        private HeadlessCommandStream(ICpuMemory memory)
        {
            Host = new CommandStateHost(memory);
            Queue = new CommandStreamQueue(Host);
            Host.AttachQueue(Queue);
        }

        public TranslatingCommandStreamHost Host { get; }

        public CommandStreamQueue Queue { get; }

        public static HeadlessCommandStream For(ICpuMemory memory) =>
            _streams.GetValue(CanonicalMemory(memory), _ => new HeadlessCommandStream(memory));


        // Runs on the submitting thread until nothing runnable is left; blocked heads wait for the next submit.
        public void Submit(uint queue, ulong address, uint dwordCount, ulong submissionId, object? geometrySnapshots)
        {
            lock (_gate)
            {
                if (queue == 0)
                {
                    Queue.EnqueueGraphics(address, dwordCount, submissionId, geometrySnapshots);
                }
                else
                {
                    Queue.EnqueueCompute(queue, address, dwordCount, submissionId, geometrySnapshots);
                }

                RunRunnable();
            }
        }

        public IdleOutcome Done()
        {
            lock (_gate)
            {
                RunRunnable();
                return Queue.Done();
            }
        }

        private void RunRunnable()
        {
            for (;;)
            {
                switch (Queue.ProcessOne())
                {
                    case SliceResult.Progressed:
                    case SliceResult.Completed:
                        continue;
                    case SliceResult.BlockedWithoutProgress:
                        if (Queue.HasUnblockedPending)
                        {
                            continue;
                        }

                        return;
                    default:
                        return;
                }
            }
        }

        // Retries the blocked heads once; tests use it after they wrote a label.
        public void RetryBlocked()
        {
            lock (_gate)
            {
                Queue.RetryBlocked();
                RunRunnable();
            }
        }
    }

    // Test support: the inline stream of one memory, so a test can retry or inspect blocked heads.
    internal static HeadlessCommandStream GetHeadlessCommandStreamForTests(ICpuMemory memory) =>
        HeadlessCommandStream.For(memory);

    // Test-only view of the index state the last graphics draw translated with.
    internal static bool TryGetGraphicsIndexStateForTests(
        CpuContext ctx,
        out ulong address,
        out uint count,
        out uint offset)
    {
        address = 0;
        count = 0;
        offset = 0;
        if (!_submittedGpuStates.TryGetValue(CanonicalMemory(ctx.Memory), out var gpuState))
        {
            return false;
        }

        address = gpuState.Graphics.IndexBufferAddress;
        count = gpuState.Graphics.IndexBufferCount;
        offset = gpuState.Graphics.DrawIndexOffset;
        return true;
    }

    // Test-only view of the interpreter's index type after the inline stream ran.
    internal static bool TryGetGraphicsIndexSizeForTests(CpuContext ctx, out uint indexSize)
    {
        indexSize = HeadlessCommandStream.For(ctx.Memory).Queue.GetInterpreter(0).IndexTypeAndSize;
        return true;
    }

}
