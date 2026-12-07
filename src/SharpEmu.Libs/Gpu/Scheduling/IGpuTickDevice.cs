// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.Libs.Gpu.Scheduling;

public interface IGpuCommandBufferSource
{
    nint[] AllocateBuffers(int count);

    void FreeBuffer(nint buffer) => throw new NotSupportedException();
    void Trim() { }

    void BeginBuffer(nint buffer);

    void EndBuffer(nint buffer, bool hostRead);
}

// Provide the scheduler with one timeline semaphore, one queue, its own command pool and further
// command pools for other recording threads.
public interface IGpuTickDevice : IGpuCommandBufferSource, IDisposable
{
    object QueueGate { get; }

    ulong TimelineHandle { get; }

    ulong ReadTimeline();

    bool TryWaitTimeline(ulong tick, out string failure);

    IGpuCommandBufferSource CreateBufferSource();
    void ReleaseBufferSource(IGpuCommandBufferSource source) => throw new NotSupportedException();

    bool TrySubmit(ReadOnlySpan<nint> buffers, SubmitBundle bundle, out string failure);

    // TrySubmit only hands the buffers to a thread that submits them in call order (staged recording). Holding
    // finished buffers back to batch the driver call then saves the caller nothing and only starts the GPU later.
    // That thread takes QueueGate for each queue call itself, so the caller does not: the order of the hand-offs is
    // the order on the queue.
    bool HandsOffSubmissions => false;
}
