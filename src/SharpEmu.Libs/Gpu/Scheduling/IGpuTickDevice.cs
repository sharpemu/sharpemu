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

    // The queue owner finishes recording and any owner-local accounting before the driver call is handed over.
    void PrepareWorkerSubmit(ReadOnlySpan<nint> buffers) { }

    bool TrySubmitOnWorker(ReadOnlySpan<nint> buffers, SubmitBundle bundle, out string failure) =>
        TrySubmit(buffers, bundle, out failure);
}
