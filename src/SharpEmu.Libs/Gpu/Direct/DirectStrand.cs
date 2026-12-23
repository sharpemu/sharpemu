// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.Libs.Gpu.Direct;

internal sealed class DirectStrand(DirectBatch batch, int begin, int end)
{
    internal const int Draws = 64;
    internal const int MinimumDraws = 8;

    private const int Queued = 0;
    private const int Running = 1;
    private const int Done = 2;
    private const int Taken = 3;
    private const int Abandoned = 4;

    internal readonly DirectBatch Batch = batch;
    internal readonly int Begin = begin;
    internal readonly int End = end;
    private object? _record;
    private int _state;

    internal bool IsRunning => Volatile.Read(ref _state) == Running;

    internal object? Record => Volatile.Read(ref _state) == Done ? _record : null;

    internal bool TryStart() => Interlocked.CompareExchange(ref _state, Running, Queued) == Queued;

    internal bool TryTake() => Interlocked.CompareExchange(ref _state, Taken, Queued) == Queued;

    internal bool TryAbandon() => Interlocked.CompareExchange(ref _state, Abandoned, Running) == Running;

    internal bool TryFinish(object record)
    {
        _record = record;
        return Interlocked.CompareExchange(ref _state, Done, Running) == Running;
    }
}
