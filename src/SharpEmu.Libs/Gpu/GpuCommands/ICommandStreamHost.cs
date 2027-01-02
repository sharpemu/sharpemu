// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Gpu.Scheduling;

namespace SharpEmu.Libs.Gpu.GpuCommands;

public enum DrawOffsetSource
{
    Packet,
    IndirectArguments,
}

// Arguments of an indexed draw as the packet stream describes them.
public readonly record struct DrawIndexedArguments(
    ulong PacketAddress,
    uint Opcode,
    uint IndexCount,
    ulong IndexAddress,
    uint IndexTypeAndSize,
    uint InstanceCount,
    int BaseVertex,
    uint FirstInstance,
    DrawOffsetSource OffsetSource,
    // Nonzero when the counts are still in guest memory at this address, laid out as
    // (indexCount, instanceCount, firstIndex, vertexOffset, firstInstance). IndexCount is
    // then the index buffer size and IndexAddress its base.
    ulong IndirectArgumentsAddress = 0,
    // The guest set no index buffer size: IndexCount is only the range seen so far and
    // must not clamp the count read from the arguments.
    bool UnboundedIndexBuffer = false,
    int StartInstanceUserData = -1,
    // The indirect packet named a shader register for the base vertex or the start instance: the
    // value is in that register, and BaseVertex or FirstInstance is 0.
    bool BaseVertexInRegister = false,
    bool FirstInstanceInRegister = false,
    // The vertex program's user data index the indirect packet names for the base vertex, or -1 (StartInstanceUserData
    // likewise): the draw passes BaseVertex and the program stores it there.
    int BaseVertexUserData = -1)
{
    // Retained when CPU argument resolution folds firstIndex into IndexAddress.
    internal uint FirstIndex { get; init; }
}

// Arguments of a non-indexed draw as the packet stream describes them.
public readonly record struct DrawAutoArguments(
    ulong PacketAddress,
    uint Opcode,
    uint VertexCount,
    uint InstanceCount,
    uint FirstVertex,
    uint FirstInstance,
    DrawOffsetSource OffsetSource,
    int StartInstanceUserData = -1,
    // Nonzero when the counts are still in guest memory at this address, laid out as
    // (vertexCount, instanceCount, firstVertex, firstInstance).
    ulong IndirectArgumentsAddress = 0,
    // The indirect packet named a shader register for the start vertex or the start instance: the
    // value is in that register, and FirstVertex or FirstInstance is 0.
    bool FirstVertexInRegister = false,
    bool FirstInstanceInRegister = false,
    int BaseVertexUserData = -1);

public enum EndOfPipeWriteKind
{
    Write32,
    Write64,
    WriteBack32,
    WriteBack64,
    InterruptOnly,
    Interrupt32,
    Interrupt64,
    InterruptWriteBack32,
    InterruptWriteBack64,
    GdsWrite32,
    ClockWrite,
    ClockWriteBack,
    Flip,
    FlipWithWrite32,
    FlipWithInterruptWriteBack32,
}

// A completion the host records on the current command buffer. The label itself is
// already in guest memory when this is recorded.
public readonly record struct EndOfPipeWrite(
    EndOfPipeWriteKind Kind,
    ulong SubmitId,
    ulong Destination = 0,
    ulong Value = 0,
    int EventId = 0,
    uint ContextId = 0,
    uint GdsWordOffset = 0,
    uint GdsWordCount = 0,
    int FlipHandle = 0,
    int FlipIndex = 0,
    int FlipMode = 0,
    long FlipArgument = 0,
    ulong FlipRequestId = 0,
    bool WaitForGpu = false,
    // SHARPEMU_END_OF_PIPE_SOFT_WAITS: the host names the GPU tick that completes this write.
    EndOfPipeLanding? Landing = null,
    // The value is a time, that of the read of the packet. The interrupt comes with that of the GPU when the host can tell it.
    bool IsClock = false);

// Everything a packet handler needs from the renderer, the caches, the scheduler and video out.
public interface ICommandStreamHost
{
    ICpuMemory Memory { get; }

    internal IndirectArgumentWrites? IndirectArgumentWrites => null;
    internal bool TryReadIndirectBacking(ulong address, Span<byte> bytes) => false;

    internal unsafe bool TryEvaluateDirect(Direct.DirectTable table, ReadOnlySpan<uint> userData, ulong shaderBase, uint* output, ulong* registers,
        Direct.DirectVertexInput? vertices = null) => false;

    internal long DirectOrder => 0;

    internal void NoteDirectSubmission()
    {
    }

    internal void RunBetweenDirectDraws()
    {
    }

    internal int RecordDirect(Direct.DirectBatch batch, int index, int end, RenderRecorder recorder) => 0;

    internal bool RecordsDirectStrands => false;

    internal void DispatchDirectStrand(Direct.DirectStrand strand)
    {
    }

    internal bool ReleaseDirectStrands(Direct.DirectBatch batch) => true;

    internal void BeginDirectCapture(Direct.DirectVariant variant)
    {
    }

    internal void EndDirectCapture()
    {
    }

    IRenderHost? RenderHost => this as IRenderHost;

    bool TryRecordLodStatistics(ulong destination, uint size) => false;

    bool TryRecordLodStatistics(int queueId, ulong destination, uint size, bool repeatCounters = false) =>
        !repeatCounters && TryRecordLodStatistics(destination, size);

    // Reads guest memory the GPU may have written; the host synchronizes GPU-owned pages first.
    bool TryReadGuest(ulong address, Span<byte> destination);

    // Reads a packet operand (a label, a predicate, indirect arguments): memory earlier work may
    // write, unlike the packets themselves. A host that defers work completes it first.
    bool TryReadGuestOperand(ulong address, Span<byte> destination) => TryReadGuest(address, destination);

    // A read of a command buffer whose packets the stream reads next, through TryReadGuestOperand or TryReadGuest:
    // spanBytes from the address on are that buffer. A host that must wait for earlier work before this read also
    // brings in the whole span then, so the reads of the packets that follow need no wait of their own. The bytes
    // read are the same.
    bool TryReadCommandSpan(ulong address, Span<byte> destination, ulong spanBytes, bool operand) =>
        operand ? TryReadGuestOperand(address, destination) : TryReadGuest(address, destination);

    // Reads the label a wait polls. A stale value only suspends the wait until a retry, so a host
    // that runs work behind the stream need not complete it first.
    bool TryReadGuestWaitOperand(ulong address, Span<byte> destination) => TryReadGuestOperand(address, destination);
    bool TryReadGuestWaitOperand(ulong address, Span<byte> destination, bool allowStale, out bool stale)
    {
        stale = false;
        return TryReadGuestWaitOperand(address, destination);
    }

    // What a wait of the queue would read now, without an effect and without waiting. False when only the wait can tell.
    bool TryPeekWaitOperand(int queueId, ulong address, Span<byte> destination) => false;

    // Reads guest bytes at this point of the stream without waiting. False when earlier work the GPU has still to do writes a byte of
    // them, or its bytes are not in guest memory.
    bool TryPeekGuest(ulong address, Span<byte> destination) => false;

    // Starts to bring what the work before this packet writes there into guest memory. The task completes once a read no longer waits
    // for that work, and the host then retries the suspended queues. Null: only a read brings the bytes in.
    Task? BeginGuestReadback(ulong address, ulong size) => null;

    // Draws resolve ahead of the stream on this many worker threads; zero resolves them on the stream thread.
    int ResolveWorkerCount => 0;

    // Accept the complete run or leave every packet for the normal draw handler.
    bool TryDrawIndexedRun(ulong submitId, in DrawIndexedArguments first, ReadOnlySpan<uint> offsets) => false;

    // Reads on this thread now serve a draw at this stream position: a range earlier work may still
    // write refuses with SerialResolveRequiredException, every other read lands in the log.
    void BeginWorkerResolve(long sequence, ResolveReadLog reads)
    {
    }

    void EndWorkerResolve()
    {
    }

    // At the stream position of the draw: whether the bytes a worker read are what it would read now.
    bool ValidateWorkerReads(ResolveReadLog reads) => true;

    bool ValidateWorkerReads(ResolveReadLog reads, long sequence) => ValidateWorkerReads(reads);

    // As BeginWorkerResolve, but a read the worker cannot serve and log refuses the resolve (SerialResolveRequiredException):
    // a deferred dispatch member rolls back to the command thread instead.
    void BeginStrictWorkerResolve(long sequence, ResolveReadLog reads) => BeginWorkerResolve(sequence, reads);

    // The deferred dispatch runs of the stream thread, or null.
    IDeferredDispatchRuns? DispatchRuns => null;

    // SHARPEMU_COMPUTE_TICKETS: the worker rebinds direct dispatches take ahead of the stream, or null.
    SharpEmu.Libs.Gpu.Pipelines.ComputeTickets? ComputeTickets => null;

    // At a compute ticket's take: whether the bytes its worker read are what the stream would read now. The ticket was
    // requested ahead of earlier dispatches, so writes they posted since must refuse it.
    bool ValidateTicketReads(ResolveReadLog reads) => ValidateWorkerReads(reads);

    // Runs commands other threads posted to this worker. Called before every packet.
    void RunPendingCommands();

    PendingCommandSignal CommandSignal => PendingCommandSignal.AlwaysRaised;

    // Starts a slice of a submission.
    void BeginSubmission(int queueId, ulong submissionId);

    // The stream passed a point the guest orders its stores against: a submission, a wait the guest can meet (a label it stored, a
    // semaphore, an atomic compare, a flip, a display buffer) or a rewind made valid. The commands after it must see what the guest
    // stored before the given time (GuestClock), so a host that captures guest memory once per stretch of the stream starts a new one here.
    void NoteGuestOrderPoint(long guestTime)
    {
    }

    // The newest of these times.
    long NewestGuestOrderPoint => long.MaxValue;

    // The stream passed a wait (on memory, a semaphore, an atomic compare, a rewind, a flip or a display buffer), signaled
    // a semaphore, applied an atomic operation or released a completion (a label, an interrupt, a flip): the guest may
    // rely on the order of the dispatches on either side of it, so the host orders them as the rule before did.
    void NoteGuestSync()
    {
    }

    void Flush();

    void FlushSlice() => Flush();

    // A frame boundary: submits what the frame recorded. The submitter resumes once it returns, so a
    // host that runs the stream ahead of its recording returns only after the frame is recorded.
    void FlushFrame() => Flush();

    // A run-ahead host may acknowledge this boundary from the renderer after an earlier flip
    // capture. The queue can parse on while Done still enforces its configured frame lead.
    bool TryDeferFrameBoundary(Action acknowledge) => false;

    void WaitForPendingFlipCapture() { }

    void FlushAndWait();

    void SynchronizeGpu();

    void RunGarbageCollector();

    void EmitGlobalBarrier();

    void FillBuffer(ulong address, ulong size, uint value, bool isGds);

    void CopyBuffer(ulong destination, ulong source, ulong size, bool destinationIsGds, bool sourceIsGds);

    // Records a direct packet write for the image-clear trace; see docs/image-clear-tracing.md.
    void TraceGuestWrite(string operation, ulong address, ulong size) { }

    // Prints recorded writers of a range for the image-clear trace.
    void TraceWritersOf(string subject, ulong address, ulong size) { }

    void ReadGds(Span<uint> destination, uint wordOffset, uint wordCount);

    // Return completed samples for counter zero. False keeps the legacy fallback.
    bool TryReadOcclusionCounter(int queueId, out ulong value)
    {
        value = 0;
        return false;
    }

    bool ResetOcclusionCounter(int queueId) => false;

    bool DumpOcclusionCounter(int queueId, ulong address, uint instanceMask, uint strideBytes) => false;

    bool HasPendingPublications(int queueId) => false;

    bool HasGpuWrittenCommandData(ulong address, ulong size) => true;

    bool HasPendingMemoryPublication(ulong address, ulong size) => false;

    // After a wait on another queue's unpublished label, this queue's writes must not land first.
    // True when the write was held back; the host publishes it after that label.
    bool TryDeferOrderedWrite(int queueId, ulong address, ReadOnlySpan<byte> source) => false;

    // True when a read-modify-write must wait for the same reason; the caller suspends and retries.
    bool MustHoldForCrossQueueOrder(int queueId) => false;

    // The same before a fill or copy, which the host may order behind that label itself.
    bool MustHoldTransfer(int queueId, ulong destination, ulong size) => MustHoldForCrossQueueOrder(queueId);

    // Returns false when a pending publication hides the bytes from the command processor.
    bool TryReadDeferredLabel(int queueId, ulong address, ulong size, out bool deferred, out ulong value)
    {
        deferred = false;
        value = 0;
        return true;
    }

    bool TryDeferEndOfPipe(int queueId, in EndOfPipeWrite write) => false;

    // The label at the address holds the time of the read of its packet. A host that can tell when the GPU gets there gives its programs that time.
    void TakeTime(int queueId, ulong address, ulong read)
    {
    }

    void RecordEndOfPipe(in EndOfPipeWrite write);

    // Delivers the interrupt now, without waiting for the GPU.
    void TriggerInterrupt(int eventId, uint contextId);

    bool HasFlipSlot();

    bool HasCpuFlipSlot() => HasFlipSlot();

    bool IsFlipPictureWaiting(ulong requestId) => false;

    // Capture and choose the publication path at the flip's stream position. For a label,
    // the returned predicate says whether it took the ordinary immediate-store path.
    bool TryPostPublicationFlip(int queueId, in EndOfPipeWrite write, out Func<bool>? immediateLabel)
    {
        immediateLabel = null;
        return false;
    }

    // Reserves and prepares a flip; the request id is never zero.
    ulong PrepareFlip(int handle, int index, int flipMode, long flipArgument);
    ulong PrepareFlip(int queueId, int handle, int index, int flipMode, long flipArgument) =>
        PrepareFlip(handle, index, flipMode, flipArgument);

    // True when no request still targets the buffer, so the stream may render into it.
    bool IsFlipDone(int handle, int index);

    // A video-out export flip reached its place in the graphics queue: capture the buffer now.
    void PrepareRecordedGpuFlip(int queueId, int handle, int index, ulong requestId, int mode, long argument) =>
        PrepareCpuFlip(handle, index, requestId);
    void PrepareCpuFlip(int handle, int index, ulong requestId);

    void DrawIndexed(ulong submitId, in DrawIndexedArguments arguments);

    void DrawAuto(ulong submitId, in DrawAutoArguments arguments);

    void DispatchDirect(ulong submitId, uint groupsX, uint groupsY, uint groupsZ, uint dispatchInitiator, ulong indirectArgumentsAddress = 0);

    void DispatchSuperResolution(Upscaling.SuperResolutionDispatch dispatch)
    {
    }

    // True when an indirect dispatch in workgroup units reads its group counts on the
    // GPU, so the interpreter need not wait for the GPU to read them back first.
    bool ResolvesIndirectDispatchOnGpu => false;

    // True when an indirect dispatch whose arguments count threads (DISPATCH_INITIATOR.USE_THREAD_DIMENSIONS) also keeps
    // its counts on the GPU (IRenderHost.PrepareThreadDispatch).
    bool ResolvesIndirectThreadDispatchOnGpu => false;

    // True when an indirect draw may be handed over with its arguments still in guest
    // memory (the IndirectArgumentsAddress of DrawIndexedArguments and DrawAutoArguments).
    bool ResolvesIndirectDrawOnGpu => false;

    // Called when a queue reset packet clears the processor.
    void OnQueueReset(int queueId);

    Exception Fatal(string message);
}
