// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections.Concurrent;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.GpuCommands.Registers;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.ShaderCompiler.Resources;

namespace SharpEmu.Libs.Agc;

public static partial class AgcExports
{
    // A dispatch the command thread issued to the deferred dispatch workers. It is queued at its stream position at
    // issue; Done is set when the finalizer, in stream order, found it valid or cancelled it. A cancelled member records
    // nothing: the command thread runs it again after the rollback.
    internal sealed record DeferredDispatch : DeferredWork
    {
        public override bool IsDispatch => true;

        public readonly DeferredDispatchInputs Inputs = new();
        public ulong SubmitId;
        public long Sequence;
        public long GuestSyncs;
        public int Index;
        public int TableMark;
        public int Depth;
        public ulong CursorAddress;
        public uint PacketOffset;
        public uint PacketDwords;
        public ulong DrawIndirectArgumentsBase;
        public ulong DispatchIndirectArgumentsBase;
        public int RawUndoMark;
        public uint UserDataMarker;
        public long FrontendImageVersion;
        public ResolvedDispatch? Record;
        // The worker could not resolve the member: the run rolls back to it and the command thread runs it.
        public Gpu.Pipelines.KeptComputeProgram? Kept;
        // Its full writes are already visible to command reads, so only its stream position waits.
        public bool Published;
        public bool Refused;
        public bool Cancelled;
        // 1 once the worker no longer touches the member.
        public int Resolved;
        public int Checked;
        public int Run;
        public IndirectArgumentWindow? ArgumentWindow;
        public long WindowGeneration;
        public IndirectArgumentWindow.Read[] ArgumentReads = [];
        public readonly List<PendingMark> Marks = new();
        public readonly ResolveReadLog Reads = new();
        public readonly ManualResetEventSlim Done = new(false);

        public void Reset()
        {
            Inputs.Reset();
            Record = null;
            Kept = null;
            Refused = false;
            Cancelled = false;
            Resolved = 0;
            Checked = DeferredDispatchCheck.Pending;
            FrontendImageVersion = 0;
            ArgumentWindow = null;
            ArgumentReads = [];
            Marks.Clear();
            Reads.ClearForPool();
            Done.Reset();
        }
    }

    internal static class DeferredDispatchCheck
    {
        public const int Pending = 0;
        public const int Holds = 1;
        public const int Fails = 2;
    }

    internal sealed partial class CommandStreamTranslation
    {
        // Six workers, but never more than half the logical processors.
        private static readonly int DeferredDispatchWorkers =
            int.TryParse(Environment.GetEnvironmentVariable("SHARPEMU_DEFERRED_DISPATCH_WORKERS"), out var workers) && workers >= 1
                ? Math.Min(workers, 16)
                : Math.Clamp(Environment.ProcessorCount / 2, 1, 6);

        private DeferredDispatchRuns? _dispatchRuns;

        internal IDeferredDispatchRuns? DispatchRuns => _dispatchRuns;

        private void ReplaceDispatchRuns(bool create)
        {
            _dispatchRuns?.Dispose();
            _dispatchRuns = create && _executor is not null && _pipelines is { SupportsParallelResolution: true } && _host.RenderHost is { } renderHost
                ? new DeferredDispatchRuns(this, renderHost, DeferredDispatchWorkers)
                : null;
        }

        private static void WaitDone(DeferredDispatch deferred)
        {
            var spinner = new SpinWait();
            while (!deferred.Done.IsSet && spinner.Count < 200)
            {
                spinner.SpinOnce(sleep1Threshold: -1);
            }

            deferred.Done.Wait();
        }

        private bool ValidateDispatchReads(DeferredDispatch deferred) =>
            deferred.FrontendImageVersion == _pipelines!.FrontendImageVersion && _host.ValidateWorkerReads(deferred.Reads, deferred.Sequence);

        // On a render worker: a cancelled member records nothing; a valid one records the worker's record while its reads hold.
        private bool CanRecordDeferredDispatch(DeferredDispatch deferred)
        {
            WaitDone(deferred);
            return deferred.Cancelled || (deferred.Record is not null && ValidateDispatchReads(deferred));
        }

        private void RecycleDispatch(DeferredDispatch deferred)
        {
            if (Volatile.Read(ref deferred.Resolved) != 1 || _dispatchRuns is not { } runs ||
                (DeferredDispatchRuns.ChecksOnWorkers && Volatile.Read(ref deferred.Checked) < DeferredDispatchCheck.Holds))
            {
                // The worker may still hold a cancelled member; the collector takes it.
                return;
            }

            deferred.Reset();
            runs.Return(deferred);
        }

        private void RecycleDeferredDispatch(DeferredDispatch deferred)
        {
            if (Volatile.Read(ref deferred.Resolved) == 1 && deferred.Record is { } record)
            {
                _pool!.Return(record);
                deferred.Record = null;
            }

            RecycleDispatch(deferred);
        }

        // On the render thread at the member's stream position.
        private void JoinDeferredDispatch(DeferredDispatch deferred)
        {
            WaitDone(deferred);
            if (deferred.Cancelled)
            {
                _executor!.PendingWrites.Release(deferred.Sequence);
                if (Volatile.Read(ref deferred.Resolved) == 1 && deferred.Record is { } dropped)
                {
                    _pool!.Return(dropped);
                    deferred.Record = null;
                }

                RecycleDispatch(deferred);
                return;
            }

            var record = deferred.Record;
            if (record is null || !ValidateDispatchReads(deferred))
            {
                if (record is not null) _pool!.Return(record);
                record = ResolveDispatchOnThisThread(deferred);
            }

            deferred.Record = null;
            _recorder!.Record(record);
            RecycleDispatch(deferred);
        }

        // The member resolved on the render thread from its inputs, as the command thread would have resolved it.
        private ResolvedDispatch ResolveDispatchOnThisThread(DeferredDispatch deferred)
        {
            var executor = _joinExecutor ??= new RenderExecutor(_host.RenderHost!, _pipelines!, _joinSink ??= new CapturingSink(), _executor!.PendingWrites, _pool);
            var inputs = deferred.Inputs;
            if (!_pipelines!.RunDeferredRebind(inputs, out var program))
            {
                program = new ComputeProgram { Available = false };
            }

            var record = executor.ResolveDeferredDispatch(deferred.SubmitId, inputs.Compute, inputs.GroupsX, inputs.GroupsY, inputs.GroupsZ, inputs.Initiator,
                program, serialOnly: true, inputs.IndirectArgumentsAddress, inputs.GpuThreadCounts) ?? throw _host.Fatal("The serial resolve of a deferred dispatch produced no record.");
            if (deferred.Published && !RenderExecutor.MatchesDispatchWrites(record, deferred.Marks))
                throw _host.Fatal($"A dispatch changed its published writes: shader=0x{inputs.Compute.Address:X16} sequence={deferred.Sequence}.");
            record.Sequence = deferred.Sequence;
            record.GuestSyncs = deferred.GuestSyncs;
            return record;
        }

        // The command thread queues each eligible dispatch with its compute registers at its stream position.
        // Workers rebind and decode the members in any order.
        // Whichever thread finishes a member finalizes every member that is ready, in stream order, under the finalize lock:
        // it checks the member's reads against the marks of the members before it and publishes the member's own write
        // marks. A shader table the command thread applied during the run is logged; a member found to write one, or a
        // member a worker could not resolve, rolls the run back to that point. The command thread waits for the run at the
        // barrier before any packet a run cannot hold.
        private sealed class DeferredDispatchRuns : IDeferredDispatchRuns, IDisposable
        {
            private const int Capacity = 1024;
            private const int TableCapacity = 4096;

            internal static readonly bool StartsMixedRuns = Environment.GetEnvironmentVariable("SHARPEMU_MIXED_DISPATCH_RUNS") != "0";

            internal static readonly bool ChecksOnWorkers = Environment.GetEnvironmentVariable("SHARPEMU_PARALLEL_RUN_VALIDATION") != "0";

            private static readonly int RunStart =
                StartsMixedRuns && int.TryParse(Environment.GetEnvironmentVariable("SHARPEMU_DISPATCH_RUN_START"), out var start) && start >= 1 ? start : 1;

            // Only the command thread finds the exact extent of formatted stores (ShaderPipelineCache.WithPrediction).
            private static int RunStartOf(KeptComputeProgram kept) => kept.Stores is null ? RunStart : Math.Max(RunStart, 3);

            private readonly CommandStreamTranslation _owner;
            private readonly Thread[] _threads;
            private readonly ConcurrentQueue<DeferredDispatch> _queue = new();
            private readonly SemaphoreSlim _wake = new(0);
            private readonly ConcurrentQueue<DeferredDispatch> _spare = new();
            private int _parked;
            private volatile bool _stopping;

            // The open run. The command thread writes _items, _issued and the table log; the finalizer reads them and writes
            // _cursor, _poison and _rewind under _finalize.
            private readonly DeferredDispatch?[] _items = new DeferredDispatch?[Capacity];
            private int _issued;
            private int _cursor;
            private int _prefix;
            private int _checkNext;
            private int _settling;
            private int _run;
            private int _poison = int.MaxValue;
            private DeferredRewind? _rewind;
            private readonly (ulong Address, ulong Size, int Member)[] _tables = new (ulong, ulong, int)[TableCapacity];
            private int _tableCount;
            private ulong _tableLow = ulong.MaxValue;
            private ulong _tableHigh;
            private readonly object _finalize = new();
            private readonly ManualResetEventSlim _drained = new(true);

            // Command thread only.
            private RenderExecutor? _helper;
            private bool _suppressed;
            private KeptComputeProgram? _lastKept;
            private int _sameCount;
            private readonly (uint X, uint Y, uint Z) _maxComputeWorkGroupCount;
            private int _chain;

            public DeferredDispatchRuns(CommandStreamTranslation owner, IRenderHost host, int workers)
            {
                _owner = owner;
                _maxComputeWorkGroupCount = host.MaxComputeWorkGroupCount;
                _threads = new Thread[workers];
                for (var index = 0; index < workers; index++)
                {
                    var executor = new RenderExecutor(host, owner._pipelines!, new CapturingSink(), owner._executor!.PendingWrites, owner._pool);
                    _threads[index] = new Thread(() => Run(executor)) { IsBackground = true, Name = $"SharpEmu deferred dispatch worker {index}" };
                    _threads[index].Start();
                }
            }

            public bool IsOpen => _issued != 0;

            public bool Active => _issued != 0 || _suppressed;

            public bool StopsTicketScan => !_suppressed;

            public DeferredChain Chain => new(_lastKept, _sameCount, _lastKept is { } last && _sameCount >= RunStartOf(last));

            public DeferredChain Extend(DeferredChain chain, object? program, ComputeStageRegisters compute, uint groupsX, uint groupsY, uint groupsZ, uint initiator) =>
                RunsNothing(compute, initiator, groupsX, groupsY, groupsZ) ? default : ExtendIndirect(chain, program);

            public DeferredChain ExtendIndirect(DeferredChain chain, object? program)
            {
                if (program is not KeptComputeProgram kept || !ShaderPipelineCache.CanDefer(kept))
                {
                    return default;
                }

                var length = StartsMixedRuns || ReferenceEquals(kept, chain.Program) ? chain.Length + 1 : 1;
                return new DeferredChain(kept, length, length >= RunStartOf(kept));
            }

            private bool RunsNothing(ComputeStageRegisters compute, uint initiator, uint groupsX, uint groupsY, uint groupsZ) =>
                RenderExecutor.IsEmptyDirectDispatch(compute, initiator, groupsX, groupsY, groupsZ) ||
                RenderExecutor.ExceedsDeviceGroups(compute, initiator, groupsX, groupsY, groupsZ, _maxComputeWorkGroupCount);

            public void Return(DeferredDispatch deferred) => _spare.Enqueue(deferred);

            public void BreakChain()
            {
                if (_chain != 0)
                {
                    _chain = 0;
                }

                _lastKept = null;
                _sameCount = 0;
            }

            public DeferredIssue TryIssue(in DeferredIssueSite site, uint groupsX, uint groupsY, uint groupsZ, uint initiator, ulong indirectArgumentsAddress = 0)
            {
                var tally = VideoOut.RenderPhaseProfile.Enabled;
                if (Volatile.Read(ref _poison) != int.MaxValue)
                {
                    if (tally) Diagnostics.DispatchRunTally.NoteDeferral(Diagnostics.DispatchRunTally.Deferral.Rewind);
                    return DeferredIssue.Rewind;
                }

                var state = _owner.RequireCurrent();
                var banks = _owner.RequireTypedRegisters(state);
                var compute = banks.Shader.Compute;
                var indirect = indirectArgumentsAddress != 0;
                var gpuThreadCounts = indirect && _owner._executor!.GpuThreadCountsFor(initiator, indirectArgumentsAddress);
                if (compute.Address == 0 || (indirect
                    ? !GpuCommandInterpreter.DeferredIndirectDispatch || (!gpuThreadCounts && RenderExecutor.UsesThreadDimensions(initiator))
                    : RunsNothing(compute, initiator, groupsX, groupsY, groupsZ)))
                {
                    BreakChain();
                    if (tally) Diagnostics.DispatchRunTally.NoteDeferral(Diagnostics.DispatchRunTally.Deferral.Empty);
                    return DeferredIssue.NotEligible;
                }

                var kept = _owner._pipelines!.FindWorkerRebind(compute, initiator, gpuThreadCounts);
                // An open run may still roll back, including the register writes after its first dispatch.
                var direct = IsOpen || !DirectDrawsEnabled || !_owner.Producing ? null
                    : kept ?? _owner._pipelines.FindFrontendRebind(compute, initiator, gpuThreadCounts, _owner._host.DirectOrder + _owner._directSubmissions);
                if (direct is not null)
                {
                    if (ReferenceEquals(direct, kept) && ShaderPipelineCache.NeedsIdentityCheck(direct))
                    {
                        direct.Program = null;
                        return DeferredIssue.NotEligible;
                    }

                    if (_owner._pipelines.TryDirectDispatch(_owner._host, direct, compute, groupsX, groupsY, groupsZ, indirect) is { } program)
                    {
                        state.FrameDispatchCount++;
                        // As GpuCommandInterpreter.DispatchIndirectAt: a later dispatch of the record may still need the counts this one overwrites.
                        var window = indirect ? _owner._executor!.IndirectArguments : null;
                        if (window is not null) (window.DispatchOperand, window.Executing) = (window.Fetch(indirectArgumentsAddress, 12), (indirectArgumentsAddress, 12));
                        try
                        {
                            _owner._executor!.Dispatch(site.SubmitId, banks, groupsX, groupsY, groupsZ, initiator, indirectArgumentsAddress, program);
                        }
                        finally
                        {
                            if (window is not null) (window.DispatchOperand, window.Executing) = (null, default);
                        }

                        return DeferredIssue.Issued;
                    }
                }

                if (_suppressed)
                {
                    if (tally) Diagnostics.DispatchRunTally.NoteDeferral(Diagnostics.DispatchRunTally.Deferral.Suppressed);
                    return DeferredIssue.NotEligible;
                }

                if (kept is null || !ShaderPipelineCache.CanDefer(kept))
                {
                    BreakChain();
                    if (tally) Diagnostics.DispatchRunTally.NoteDeferral(_owner._pipelines.DeferralBlocker(compute, initiator));
                    return DeferredIssue.NotEligible;
                }

                // An open run takes any deferrable dispatch; a run's start can need several of them in a row.
                var joins = _issued != 0;
                _chain++;
                if (StartsMixedRuns)
                {
                    _lastKept = kept;
                    if (++_sameCount < RunStartOf(kept) && !joins)
                    {
                        return DeferredIssue.NotEligible;
                    }
                }
                else if (!ReferenceEquals(kept, _lastKept))
                {
                    _lastKept = kept;
                    _sameCount = 1;
                    if (!joins)
                    {
                        if (tally) Diagnostics.DispatchRunTally.NoteDeferral(Diagnostics.DispatchRunTally.Deferral.Chain);
                        return DeferredIssue.NotEligible;
                    }
                }
                else if (++_sameCount < RunStartOf(kept) && !joins)
                {
                    if (tally) Diagnostics.DispatchRunTally.NoteDeferral(Diagnostics.DispatchRunTally.Deferral.Chain);
                    return DeferredIssue.NotEligible;
                }

                if (_issued == Capacity || _tableCount >= TableCapacity - 1)
                {
                    if (tally) Diagnostics.DispatchRunTally.NoteDeferral(Diagnostics.DispatchRunTally.Deferral.Capacity);
                    return DeferredIssue.NotEligible;
                }

                var item = _spare.TryDequeue(out var spare) ? spare : new DeferredDispatch();
                if (!_owner._pipelines.ClaimDeferral(kept, compute, groupsX, groupsY, groupsZ, initiator, item.Inputs, indirectArgumentsAddress))
                {
                    item.Reset();
                    _spare.Enqueue(item);
                    if (tally) Diagnostics.DispatchRunTally.NoteDeferral(Diagnostics.DispatchRunTally.Deferral.Claim);
                    return DeferredIssue.NotEligible;
                }

                if (tally) Diagnostics.DispatchRunTally.NoteDeferral(Diagnostics.DispatchRunTally.Deferral.Issued);

                var index = _issued;
                item.Kept = kept;
                item.ArgumentWindow = _owner._executor!.IndirectArguments;
                item.SubmitId = site.SubmitId;
                item.GuestSyncs = _owner._executor!.GuestSyncs;
                item.Index = index;
                item.Run = _run;
                item.TableMark = _tableCount;
                item.Depth = site.Depth;
                item.CursorAddress = site.CursorAddress;
                item.PacketOffset = site.PacketOffset;
                item.RawUndoMark = site.RawUndoMark;
                item.UserDataMarker = site.UserDataMarker;
                item.PacketDwords = site.PacketDwords;
                item.DrawIndirectArgumentsBase = site.DrawIndirectArgumentsBase;
                item.DispatchIndirectArgumentsBase = site.DispatchIndirectArgumentsBase;
                state.FrameDispatchCount++;
                item.Sequence = _owner.Sink!.EnqueueDeferred(item, isDraw: false);
                item.Published = index == 0 && TryPublish(item);
                if (!item.Published)
                {
                    item.WindowGeneration = item.ArgumentWindow?.Generation ?? 0;
                    item.ArgumentReads = item.ArgumentWindow?.WorkerReads ?? [];
                    item.Marks.Clear();
                    if (index == 0)
                    {
                        // No release may pass the run's first member until the run closes (PendingGpuWrites.HoldFrom).
                        _owner._executor!.PendingWrites.HoldFrom(item.Sequence);
                    }

                    _items[index] = item;
                    Volatile.Write(ref _issued, index + 1);
                }

                _queue.Enqueue(item);
                Interlocked.MemoryBarrier();
                if (Volatile.Read(ref _parked) > 0)
                {
                    _wake.Release();
                }

                return DeferredIssue.Issued;
            }

            // Only descriptors fixed by the register snapshot survive a rebind without a rollback point.
            private bool TryPublish(DeferredDispatch item)
            {
                var inputs = item.Inputs;
                var entry = inputs.Entry!;
                var plan = entry.Plan;
                var arguments = inputs.IndirectArgumentsAddress;
                if (item.ArgumentWindow is null || plan.ResourceBranches.Count != 0 ||
                    plan.NormalizeBufferDescriptor is not null || plan.Info.Images.Exists(static image => image.Written) ||
                    plan.DeviceAddressRanges.Any(static range => range.Written)) return false;

                if (arguments == 0)
                {
                    if (entry.ConstantFill is not null || entry.BoundedFill is not null || entry.BoundedCopy is not null ||
                        entry.HtileMaskShader is not null || entry.HtileMaskedFill is not null) return false;
                }
                else if (Volatile.Read(ref entry.LastPermutation) is not { } last ||
                    last.Bindings.Find(DescriptorBindingKind.LocalDataShareSpill) is not null) return false;

                var data = inputs.Compute.UserScalars.ValueSpan((int)inputs.Compute.UserScalarCount);
                Span<uint> words = stackalloc uint[4];
                foreach (var buffer in plan.Info.Buffers)
                {
                    if (!buffer.Written) continue;
                    if (arguments == 0 && buffer.Formatted) return false;
                    var source = plan.DescriptorSources[(int)buffer.Source];
                    if (source is not { DwordCount: 4, Heap: null, CallRecord: null, IndirectImage: null }) return false;
                    for (var i = 0; i < words.Length; i++)
                    {
                        var value = source.Dwords[i];
                        if (value.IsConstant) words[i] = value.ConstantU32;
                        else if (value.Kind == ScalarValueKind.UserData && value.UserDataRegister - plan.UserDataBase < data.Length)
                            words[i] = data[(int)(value.UserDataRegister - plan.UserDataBase)];
                        else return false;
                    }

                    var descriptor = BufferDescriptorWords.From(words);
                    if (descriptor.Type == 0 && descriptor.Address != 0 && descriptor.Footprint() is { } size and not 0)
                        item.Marks.Add(new(descriptor.Address, size, PendingWriteKind.Buffer));
                }

                if (arguments != 0 && Overlaps(item.Marks, arguments, 12)) return false;
                if (item.ArgumentWindow.HasReads)
                    foreach (var mark in item.Marks)
                        if (item.ArgumentWindow.Overlaps(mark.Address, mark.Size)) return false;

                var metadata = arguments == 0 && (ulong)inputs.GroupsX * inputs.GroupsY * inputs.GroupsZ > 1 &&
                    plan.Info.Images.Count == 0 && plan.Info.Samplers.Count == 0;
                foreach (var mark in item.Marks)
                {
                    item.ArgumentWindow.BeforeShaderWrite(mark.Address, mark.Size);
                    _owner._executor!.PendingWrites.Mark(mark.Address, mark.Size, item.Sequence, mark.Kind);
                    if (metadata) _owner.Sink!.NoteMetadataWrite(item.Sequence, mark.Address, mark.Size);
                }

                return true;
            }

            public bool NoteTable(ulong address, ulong size)
            {
                var member = _issued;
                if (member == 0)
                {
                    return true;
                }

                var count = _tableCount;
                if (count == TableCapacity)
                {
                    return false;
                }

                if (address < _tableLow)
                {
                    Volatile.Write(ref _tableLow, address);
                }

                if (address + size > _tableHigh)
                {
                    Volatile.Write(ref _tableHigh, address + size);
                }

                _tables[count] = (address, size, member);
                Volatile.Write(ref _tableCount, count + 1);
                // The finalizer publishes marks and then reads the log; this logs and then reads the marks: one of the two sees
                // the other.
                Interlocked.MemoryBarrier();
                return true;
            }

            public DeferredRewind? Barrier()
            {
                var issued = _issued;
                if (issued == 0)
                {
                    _suppressed = false;
                    return null;
                }

                if (Volatile.Read(ref _cursor) != issued)
                {
                    // The members no worker took yet are resolved here instead of waiting for them.
                    var helper = _helper ??= new RenderExecutor(_owner._host.RenderHost!, _owner._pipelines!, new CapturingSink(),
                        _owner._executor!.PendingWrites, _owner._pool);
                    while (Volatile.Read(ref _cursor) != issued && _queue.TryDequeue(out var queued))
                    {
                        Process(helper, queued);
                    }

                    var spinner = new SpinWait();
                    while (Volatile.Read(ref _cursor) != issued && spinner.Count < 100)
                    {
                        spinner.SpinOnce(sleep1Threshold: -1);
                    }

                    while (Volatile.Read(ref _cursor) != issued)
                    {
                        _drained.Reset();
                        Interlocked.MemoryBarrier();
                        if (Volatile.Read(ref _cursor) != issued)
                        {
                            // The barrier finalizes what is ready itself, so a member no worker finalized cannot stall the run.
                            do
                            {
                                lock (_finalize)
                                {
                                    PublishLocked();
                                    AdvanceLocked();
                                }
                            }
                            while (ChecksOnWorkers && CheckReady() != 0);

                            if (Volatile.Read(ref _cursor) != issued)
                            {
                                _drained.Wait(1);
                            }
                        }
                    }
                }

                Interlocked.Increment(ref _run);
                var settled = new SpinWait();
                while (Volatile.Read(ref _settling) != 0)
                {
                    settled.SpinOnce(sleep1Threshold: -1);
                }

                DeferredRewind? rewind;
                lock (_finalize)
                {
                    rewind = _poison != int.MaxValue ? _rewind : null;
                    Array.Clear(_items, 0, issued);
                    _cursor = 0;
                    _prefix = 0;
                    _checkNext = 0;
                    _tableCount = 0;
                    _tableLow = ulong.MaxValue;
                    _tableHigh = 0;
                    _poison = int.MaxValue;
                    _rewind = null;
                    Volatile.Write(ref _issued, 0);
                }

                _owner._executor!.PendingWrites.EndHold();
                if (rewind is not null)
                {
                    _suppressed = true;
                    BreakChain();
                }

                return rewind;
            }

            private void Run(RenderExecutor executor)
            {
                SharpEmu.HLE.Host.HostLaneReservation.ApplyToHostWorkerThread();
                VideoOut.RenderPhaseProfile.AttachResolveWorker();
                while (!_stopping || !_queue.IsEmpty)
                {
                    if (!_queue.TryDequeue(out var item))
                    {
                        var spinner = new SpinWait();
                        while (spinner.Count < 50 && _queue.IsEmpty)
                        {
                            spinner.SpinOnce(sleep1Threshold: -1);
                        }

                        if (!_queue.TryDequeue(out item))
                        {
                            Interlocked.Increment(ref _parked);
                            if (!_queue.TryDequeue(out item))
                            {
                                _wake.Wait();
                                Interlocked.Decrement(ref _parked);
                                continue;
                            }

                            Interlocked.Decrement(ref _parked);
                        }
                    }

                    Process(executor, item);
                }
            }

            // On a worker, or on the command thread helping at a barrier.
            private void Process(RenderExecutor executor, DeferredDispatch item)
            {
                if (item.Published)
                {
                    Resolve(executor, item);
                    item.Checked = DeferredDispatchCheck.Holds;
                    Interlocked.Exchange(ref item.Resolved, 1);
                    item.Done.Set();
                    return;
                }

                if (!Volatile.Read(ref item.Cancelled))
                {
                    Resolve(executor, item);
                }

                if (ChecksOnWorkers)
                {
                    Interlocked.Increment(ref _settling);
                    Interlocked.Exchange(ref item.Resolved, 1);
                    if (item.Run == Volatile.Read(ref _run))
                    {
                        Settle();
                    }

                    Interlocked.Decrement(ref _settling);
                    return;
                }

                // A full fence: a failed TryEnter below takes no lock, and the holder's last look at the head must see this
                // store.
                Interlocked.Exchange(ref item.Resolved, 1);
                // A worker that finds the finalizer busy goes on resolving; the holder looks at the head once more after it
                // leaves, so it finalizes this member too.
                while (Monitor.TryEnter(_finalize))
                {
                    try
                    {
                        AdvanceLocked();
                    }
                    finally
                    {
                        Monitor.Exit(_finalize);
                    }

                    Interlocked.MemoryBarrier();
                    if (!HeadReady())
                    {
                        return;
                    }
                }
            }

            private void Settle()
            {
                for (;;)
                {
                    var entered = Monitor.TryEnter(_finalize);
                    if (entered)
                    {
                        try
                        {
                            PublishLocked();
                            AdvanceLocked();
                        }
                        finally
                        {
                            Monitor.Exit(_finalize);
                        }

                        Interlocked.MemoryBarrier();
                    }

                    if (CheckReady() == 0 && (!entered || (!HeadReady() && !PublishReady())))
                    {
                        return;
                    }
                }
            }

            private bool PublishReady()
            {
                var prefix = Volatile.Read(ref _prefix);
                return prefix < Volatile.Read(ref _issued) && _items[prefix] is { } head && Volatile.Read(ref head.Resolved) != 0;
            }

            private void PublishLocked()
            {
                if (!ChecksOnWorkers)
                {
                    return;
                }

                var issued = Volatile.Read(ref _issued);
                var pending = _owner._executor!.PendingWrites;
                var prefix = _prefix;
                while (prefix < issued)
                {
                    var item = _items[prefix]!;
                    if (Volatile.Read(ref item.Resolved) == 0)
                    {
                        break;
                    }

                    if (prefix < _poison && !item.Refused && !Volatile.Read(ref item.Cancelled))
                    {
                        PublishMarks(item, pending);
                    }

                    Volatile.Write(ref _prefix, ++prefix);
                }
            }

            private int CheckReady()
            {
                var pending = _owner._executor!.PendingWrites;
                var checkedMembers = 0;
                for (;;)
                {
                    var next = Volatile.Read(ref _checkNext);
                    if (next >= Volatile.Read(ref _prefix))
                    {
                        return checkedMembers;
                    }

                    if (Interlocked.CompareExchange(ref _checkNext, next + 1, next) != next)
                    {
                        continue;
                    }

                    var item = _items[next]!;
                    var holds = next < Volatile.Read(ref _poison) && !Volatile.Read(ref item.Cancelled) && !item.Refused && ReadsHold(item, pending);
                    Interlocked.Exchange(ref item.Checked, holds ? DeferredDispatchCheck.Holds : DeferredDispatchCheck.Fails);
                    checkedMembers++;
                }
            }

            // A member at the cursor the finalizer can take now.
            private bool HeadReady()
            {
                var cursor = Volatile.Read(ref _cursor);
                if (cursor >= Volatile.Read(ref _issued))
                {
                    return false;
                }

                return cursor >= Volatile.Read(ref _poison) || (_items[cursor] is { } head &&
                    (ChecksOnWorkers ? Volatile.Read(ref head.Checked) >= DeferredDispatchCheck.Holds : Volatile.Read(ref head.Resolved) != 0));
            }

            private void Resolve(RenderExecutor executor, DeferredDispatch item)
            {
                var host = _owner._host;
                var pipelines = _owner._pipelines!;
                item.FrontendImageVersion = pipelines.FrontendImageVersion;
                host.BeginStrictWorkerResolve(item.Sequence, item.Reads);
                ShaderProgramCache.SpeculativeResolve = true;
                try
                {
                    var inputs = item.Inputs;
                    // A missing permutation or a busy descriptor can be available at the next dispatch.
                    var rebound = pipelines.RunDeferredRebind(inputs, out var program);
                    if (!rebound ||
                        executor.ResolveDeferredDispatch(item.SubmitId, inputs.Compute, inputs.GroupsX, inputs.GroupsY, inputs.GroupsZ, inputs.Initiator,
                            program, serialOnly: false, inputs.IndirectArgumentsAddress, inputs.GpuThreadCounts) is not { } record)
                    {
                        if (rebound) item.Kept!.WorkerRefused = true;
                        item.Refused = true;
                        return;
                    }

                    record.Sequence = item.Sequence;
                    record.GuestSyncs = item.GuestSyncs;
                    if (item.Published)
                    {
                        if (RenderExecutor.MatchesDispatchWrites(record, item.Marks)) item.Record = record;
                        else _owner._pool!.Return(record);
                        return;
                    }

                    RenderExecutor.CollectDispatchWrites(record, item.Marks);
                    item.Record = record;
                    // Only the command thread can preserve the operand of a dispatch that overwrites its own counts.
                    if (item.ArgumentWindow is not null && record.IndirectArgumentsAddress != 0 &&
                        Overlaps(item.Marks, record.IndirectArgumentsAddress, 12)) item.Refused = true;
                    foreach (var read in item.ArgumentReads)
                    {
                        if (read.Invalidated || !Overlaps(item.Marks, read.Address, (uint)read.Size)) continue;
                        // A run member never fetched the record itself: the command thread ends the record's window in
                        // stream order (IndirectArgumentWindow.BeforeShaderWrite).
                        record.WritesFetchedArguments = true;
                        item.Refused = true;
                        break;
                    }
                }
                catch (Exception)
                {
                    // SerialResolveRequiredException where the command thread would compile, raise a fatal or read what the
                    // worker cannot log: the command thread runs the member again and reports any real failure itself.
                    item.Refused = true;
                }
                finally
                {
                    ShaderProgramCache.SpeculativeResolve = false;
                    host.EndWorkerResolve();
                }
            }

            // Under _finalize: finalizes the members that are ready, in stream order.
            private void AdvanceLocked()
            {
                var issued = Volatile.Read(ref _issued);
                var pending = _owner._executor!.PendingWrites;
                while (_cursor < issued)
                {
                    var item = _items[_cursor]!;
                    if (_cursor >= _poison)
                    {
                        Cancel(item);
                        Volatile.Write(ref _cursor, _cursor + 1);
                        continue;
                    }

                    bool holds;
                    if (ChecksOnWorkers)
                    {
                        var check = Volatile.Read(ref item.Checked);
                        if (check < DeferredDispatchCheck.Holds)
                        {
                            break;
                        }

                        holds = check == DeferredDispatchCheck.Holds;
                    }
                    else
                    {
                        if (Volatile.Read(ref item.Resolved) == 0)
                        {
                            break;
                        }

                        holds = !item.Refused && ReadsHold(item, pending);
                    }

                    if (!holds)
                    {
                        PoisonAt(_cursor, table: false);
                        Cancel(item);
                        Volatile.Write(ref _cursor, _cursor + 1);
                        continue;
                    }

                    if (!ChecksOnWorkers)
                    {
                        PublishMarks(item, pending);
                    }

                    Interlocked.MemoryBarrier();
                    var tables = Volatile.Read(ref _tableCount);
                    if (tables > item.TableMark && Overlaps(item.Marks, Volatile.Read(ref _tableLow), Volatile.Read(ref _tableHigh) - Volatile.Read(ref _tableLow)))
                    {
                        for (var index = item.TableMark; index < tables; index++)
                        {
                            var (address, size, member) = _tables[index];
                            if (member > item.Index && Overlaps(item.Marks, address, size))
                            {
                                PoisonAt(member, table: true);
                                break;
                            }
                        }
                    }

                    item.Done.Set();
                    Volatile.Write(ref _cursor, _cursor + 1);
                }

                if (_cursor == issued)
                {
                    _drained.Set();
                }
            }

            private static void PublishMarks(DeferredDispatch item, PendingGpuWrites pending)
            {
                if (item.ArgumentWindow is { } window)
                {
                    foreach (var mark in item.Marks)
                    {
                        window.NoteWrite(mark.Address, mark.Size, item.WindowGeneration);
                    }
                }

                pending.MarkBatch(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(item.Marks), item.Sequence);
            }

            // The member's reads against the marks before it: the marks of the run's earlier members stay pending until the
            // run closes, so every write they make before this member is seen here.
            private static bool ReadsHold(DeferredDispatch item, PendingGpuWrites pending)
            {
                var released = pending.Released;
                var reads = item.Reads;
                for (var index = 0; index < reads.Count; index++)
                {
                    var bytes = reads.Bytes(index, out var address);
                    var size = (ulong)bytes.Length;
                    if (pending.MayHavePending(address, size) && pending.HasPendingBetween(address, size, released, item.Sequence))
                    {
                        return false;
                    }
                }

                return true;
            }

            private static bool Overlaps(List<PendingMark> marks, ulong address, ulong size)
            {
                foreach (var mark in marks)
                {
                    if (mark.Address < address + size && address < mark.Address + mark.Size)
                    {
                        return true;
                    }
                }

                return false;
            }

            // Members from member on are cancelled. A table a member writes rolls back to the state at the issue of the member
            // before it, and the packets run again from just after that member's dispatch; a member a worker could not resolve
            // rolls back to its own issue, and the packets run again from its dispatch.
            private void PoisonAt(int member, bool table)
            {
                if (member >= _poison)
                {
                    return;
                }

                var source = table ? _items[member - 1]! : _items[member]!;
                _rewind = new DeferredRewind
                {
                    Depth = source.Depth,
                    CursorAddress = source.CursorAddress,
                    Offset = table ? source.PacketOffset + source.PacketDwords : source.PacketOffset,
                    Compute = source.Inputs.Compute.Copy(),
                    RawUndoMark = source.RawUndoMark,
                    UserDataMarker = source.UserDataMarker,
                    DrawIndirectArgumentsBase = source.DrawIndirectArgumentsBase,
                    DispatchIndirectArgumentsBase = source.DispatchIndirectArgumentsBase,
                };
                Volatile.Write(ref _poison, member);
            }

            private static void Cancel(DeferredDispatch item)
            {
                item.Cancelled = true;
                item.Done.Set();
            }

            public void Dispose()
            {
                _stopping = true;
                _wake.Release(_threads.Length);
                foreach (var thread in _threads)
                {
                    thread.Join();
                }
            }
        }
    }
}
