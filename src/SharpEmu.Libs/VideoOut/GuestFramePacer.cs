// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Diagnostics;
using SharpEmu.HLE;

namespace SharpEmu.Libs.VideoOut;

// Once a frame has taken longer than 250 ms of wall time while the GPU command
// stream is still producing it, the guest clock stands still until that frame's flip (GuestClockHold, as while the stream
// waits for shader programs). A title whose scenes run on the clock (a cutscene's shots, a streamer that advances one stage
// per presented frame, exposure that adapts per frame) then has four frames per guest second as its target: emulation slower than
// that plays its scenes in slow motion instead of skipping the streaming and per-frame work between their shots. Blocking
// audio outputs wait while it holds, as they do for the compile hold. The hold ends as soon as the stream stops producing
// (no queued work, or every queue blocked on a label), so a guest thread that waits on the clock before it submits more
// work cannot stall the frame it would complete. A stream blocked on a label while the GPU still runs work it submitted
// (gpuProducing) is producing as well: that frame waits on the emulated GPU, not on the guest, and the GPU finishes its work
// whatever the guest clock does. Without that, GPU-bound frames ran the clock for every second the stream waited on the
// GPU's labels: under one frame per guest second.
internal sealed class GuestFramePacer : IDisposable
{
    public static double MinGuestFps { get; } =
        Environment.GetEnvironmentVariable("SHARPEMU_MIN_GUEST_FPS") == "0" ? 0 : 4;

    public static long Holds;
    public static long HeldTicks;
    // Held time in which only the GPU was producing (the stream blocked on a label).
    public static long GpuHeldTicks;

    private readonly Func<bool> _producing;
    private readonly Func<bool>? _gpuProducing;
    private readonly long _budget;
    private readonly object _gate = new();
    private readonly Thread _thread;
    private long _lastFlip;
    private long _heldSince;
    private long _lastPoll;
    private bool _held;
    private bool _gpuOnly;
    private volatile bool _stopping;

    public GuestFramePacer(Func<bool> producing, double minGuestFps, Func<bool>? gpuProducing = null)
    {
        _producing = producing;
        _gpuProducing = gpuProducing;
        _budget = (long)(Stopwatch.Frequency / minGuestFps);
        _lastFlip = Stopwatch.GetTimestamp();
        _lastPoll = _lastFlip;
        _thread = new Thread(Run) { IsBackground = true, Name = "SharpEmu guest frame pacer" };
        _thread.Start();
    }

    public bool Holding
    {
        get
        {
            lock (_gate) return _held;
        }
    }

    // The command stream reached a guest flip: the next frame's budget starts now.
    public void OnGuestFlip()
    {
        lock (_gate)
        {
            _lastFlip = Stopwatch.GetTimestamp();
            Release();
        }
    }

    // One check, as the pacer thread runs it every 2 ms.
    internal void Poll()
    {
        lock (_gate)
        {
            if (_stopping) return;
            var now = Stopwatch.GetTimestamp();
            if (_held && _gpuOnly) Interlocked.Add(ref GpuHeldTicks, now - _lastPoll);
            _lastPoll = now;
            var producing = _producing();
            _gpuOnly = !producing && _gpuProducing?.Invoke() == true;
            producing |= _gpuOnly;
            if (!_held && producing && now - _lastFlip > _budget)
            {
                _held = true;
                _heldSince = now;
                Interlocked.Increment(ref Holds);
                GuestClockHold.Pause();
            }
            else if (_held && !producing)
            {
                Release();
            }
        }
    }

    private void Run()
    {
        while (!_stopping)
        {
            Thread.Sleep(2);
            Poll();
        }
    }

    private void Release()
    {
        if (!_held) return;
        _held = false;
        Interlocked.Add(ref HeldTicks, Stopwatch.GetTimestamp() - _heldSince);
        GuestClockHold.Resume();
    }

    public static string TakeReport()
    {
        var holds = Interlocked.Exchange(ref Holds, 0);
        var ticks = Interlocked.Exchange(ref HeldTicks, 0);
        var gpuTicks = Interlocked.Exchange(ref GpuHeldTicks, 0);
        return FormattableString.Invariant(
            $"guest_pacer=holds:{holds},held_ms:{ticks * 1000 / Stopwatch.Frequency},gpu_held_ms:{gpuTicks * 1000 / Stopwatch.Frequency}");
    }

    public void Dispose()
    {
        _stopping = true;
        _thread.Join(1000);
        lock (_gate) Release();
    }
}
