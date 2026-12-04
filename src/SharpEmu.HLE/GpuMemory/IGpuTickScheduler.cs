// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.HLE.GpuMemory;

public interface IGpuTickScheduler
{
    bool Active { get; }

    ulong CurrentTick { get; }

    // True while any scheduler runs a tick callback on the calling thread.
    bool InsideTickCallback { get; }

    void Finish();

    void WaitForPriorityOperations(ulong tick);

    // Only pure flip notifications remain. Unknown scheduler implementations retain the drain.
    bool HasOnlyPresentationCompletions => false;

    // Complete GPU memory use and its callbacks before mappings change.
    void FinishMemoryAccess();

    // Raised once, on the thread that starts the scheduler's first recording, before that recording is used: work that
    // needs a recording command buffer can run before anything is recorded.
    event Action? RecordingStarted
    {
        add { }
        remove { }
    }
}
