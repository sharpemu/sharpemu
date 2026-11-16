// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using SharpEmu.HLE.Diagnostics;
using SharpEmu.Libs.VideoOut;
using Silk.NET.Core.Contexts;
using Silk.NET.Vulkan;

namespace SharpEmu.Libs.Gpu.Vulkan;

// SHARPEMU_STAGED_RECORD (default off; =1 on; =ab only in the on periods of SHARPEMU_AB_TOGGLE_S): the render thread
// no longer makes the driver calls that record the scheduler's command buffers. It stays the only thread that decides
// what is recorded (guest order, caches, hazards and barriers), but every vkCmd* call on such a buffer is copied into an
// ordered stream at the call, pointed-to arrays included, and the record thread makes the driver calls, begins and ends
// the buffers and submits them, in the order the render thread made them. Nothing is merged, re-checked or reordered,
// so a buffer holds the same commands as without the switch.
//
// The calls are taken over where every caller makes them: the presenter's Vk resolves the vkCmd* entry points (and the
// ones handed out by vkGetDeviceProcAddr) to the thunks in StagedRecording.Commands.cs. A thunk records into the stream
// when its command buffer is the one being staged and calls the driver at once otherwise, so other pools and threads are
// unaffected.
//
// Rules the stream relies on:
// - Only the scheduler's own pool is staged, and while a staged buffer is open only the record thread touches that pool:
//   its buffers are allocated after the stream has drained (VulkanCommandPool.AllocateBuffers).
// - Submissions are made by the record thread in stream order (StagedRecording.Run from VulkanTickDevice); everything
//   that needs the queue itself to have seen them waits in WaitIdle first (VulkanTickDevice.WaitForSubmits).
// - Objects a staged command uses outlive it as before: they are destroyed after the GPU finished their tick, and a tick
//   finishes only after the record thread recorded and submitted it.
internal static unsafe partial class StagedRecording
{
    // Tests set it; everything else reads it.
    internal static int Mode { get; set; } = ParseMode(Environment.GetEnvironmentVariable("SHARPEMU_STAGED_RECORD"));

    internal static int ParseMode(string? text) => text switch
    {
        "1" or "on" => 1,
        "ab" => 2,
        _ => 0,
    };

    internal static bool Requested => Mode != 0;

    // Decided per command buffer when it begins, so a buffer is recorded entirely on one thread.
    internal static bool StagesNextBuffer => Mode != 0;

    private const int ChunkBytes = 1 << 20;
    private const int MaxFreeChunks = 16;
    // Records published before the producer checks whether the record thread sleeps (a submission always checks).
    private const int WakeBatch = 64;
    // How long the record thread spins for more work before it sleeps.
    private static readonly long SpinTicks = Stopwatch.Frequency / 20_000;

    // The command buffer the stream records into; zero while none is open. Written only by the thread that owns the
    // scheduler's recording state (the render thread, or a thread it lends that state to).
    private static nint s_staged;
    private static Recorder? s_recorder;

    // The record thread, or zero.
    private static int s_recordThreadId;

    internal static bool OnRecordThread => s_recordThreadId != 0 && Environment.CurrentManagedThreadId == s_recordThreadId;

    // Returns a Vk whose vkCmd* entry points record into the stream (a passthrough for buffers that are not staged),
    // or the given one when the switch is off. Call once the device exists and before anything records with it.
    internal static Vk Wrap(Vk real, Device device)
    {
        if (!Requested)
        {
            return real;
        }

        var wrapped = Stage(real, device);
        Console.Error.WriteLine(
            $"[LOADER][INFO] SHARPEMU_STAGED_RECORD={(Mode == 2 ? "ab" : "1")}: the record thread makes the vkCmd* calls of the scheduler's command buffers and submits them; {_boundCommands} commands staged");
        return wrapped;
    }

    internal static Vk Stage(Vk real, Device device)
    {
        var getDeviceProcAddr = real.Context.GetProcAddress("vkGetDeviceProcAddr");
        var wrapped = Create(real.Context, name =>
        {
            var bytes = (byte*)Marshal.StringToHGlobalAnsi(name);
            try
            {
                return ((delegate* unmanaged<Device, byte*, nint>)getDeviceProcAddr)(device, bytes);
            }
            finally
            {
                Marshal.FreeHGlobal((nint)bytes);
            }
        }, getDeviceProcAddr);
        return wrapped;
    }

    // Tests pass their own driver: realCommand resolves a Vulkan command name to the function the stream calls.
    internal static Vk Create(INativeContext baseContext, Func<string, nint> realCommand, nint realGetDeviceProcAddr = 0)
    {
        Bind(realCommand, realGetDeviceProcAddr);
        return new Vk(new StagedContext(baseContext));
    }

    // Silk.NET asks its context for every entry point on first use; the staged commands resolve to thunks.
    private sealed class StagedContext(INativeContext inner) : INativeContext
    {
        public nint GetProcAddress(string proc, int? slot = null) =>
            TryResolve(proc, out var address) ? address : inner.GetProcAddress(proc, slot);

        public bool TryGetProcAddress(string proc, out nint addr, int? slot = null) =>
            TryResolve(proc, out addr) || inner.TryGetProcAddress(proc, out addr, slot);

        public void Dispose() => inner.Dispose();
    }

    // A command buffer of the scheduler's pool begins. True when the stream records it: the caller then makes no
    // driver call for it until it ends.
    internal static bool BeginBuffer(nint buffer, CommandBufferUsageFlags flags)
    {
        if (!Requested)
        {
            return false;
        }

        if (!StagesNextBuffer)
        {
            // The record thread may still be recording an earlier buffer of the same pool.
            s_recorder?.WaitForPool();
            return false;
        }

        var recorder = RequireRecorder();
        var args = recorder.Write(Op.Begin, buffer, 1);
        args[0] = (ulong)flags;
        recorder.Publish(urgent: false, poolAccess: true);
        s_staged = buffer;
        return true;
    }

    // True when the stream ends the buffer (it was staged when it began).
    internal static bool EndBuffer(nint buffer)
    {
        if (buffer == 0 || buffer != s_staged)
        {
            return false;
        }

        var recorder = s_recorder!;
        recorder.Write(Op.End, buffer, 0);
        recorder.Publish(urgent: false, poolAccess: true);
        s_staged = 0;
        return true;
    }

    // The pool is touched by the calling thread next (an allocation): the record thread must be done with it.
    internal static void BeforeDirectPoolAccess() => s_recorder?.WaitForPool();

    // Runs the action on the record thread after everything the stream holds so far (a submission).
    internal static void Run(Action action)
    {
        var recorder = RequireRecorder();
        recorder.Enqueue(action);
    }

    // Returns once the record thread has made every call handed over so far. Never call it while holding a lock a
    // queued action takes (VulkanTickDevice.QueueGate).
    internal static void WaitIdle()
    {
        if (s_recorder is { } recorder && !OnRecordThread)
        {
            recorder.WaitIdle();
        }
    }

    // The first failure the record thread met (a failed vkBeginCommandBuffer, vkEndCommandBuffer or submission).
    internal static string? Failure => s_recorder?.Failure;

    internal static void Stop()
    {
        var recorder = Interlocked.Exchange(ref s_recorder, null);
        if (recorder is null)
        {
            return;
        }

        recorder.WaitIdle();
        recorder.Stop();
        s_staged = 0;
    }

    private static readonly object CreateLock = new();

    private static Recorder RequireRecorder()
    {
        if (s_recorder is { } recorder)
        {
            return recorder;
        }

        lock (CreateLock)
        {
            return s_recorder ??= new Recorder();
        }
    }

    private static long _reportRecords;
    private static long _reportBytes;
    private static long _reportBusyTicks;
    private static long _reportWaits;
    private static long _reportWaitTicks;
    private static long _reportFallbacks;
    private static long _reportWakes;

    // Appended to the videoout fps line: records and bytes staged, ms the record thread spent in the driver, how often
    // and how long the render thread waited for it, calls it made itself because a record could not hold them.
    internal static string TakeReport()
    {
        if (!Requested)
        {
            return "";
        }

        static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;
        return FormattableString.Invariant(
            $" staged=records:{Interlocked.Exchange(ref _reportRecords, 0)},kb:{Interlocked.Exchange(ref _reportBytes, 0) / 1024},record_ms:{Ms(Interlocked.Exchange(ref _reportBusyTicks, 0)):F1},waits:{Interlocked.Exchange(ref _reportWaits, 0)},wait_ms:{Ms(Interlocked.Exchange(ref _reportWaitTicks, 0)):F1},direct:{Interlocked.Exchange(ref _reportFallbacks, 0)},wakes:{Interlocked.Exchange(ref _reportWakes, 0)}");
    }

    // Records: a header, then the command's arguments as ulongs, then the arrays the arguments point to. Pointers in a
    // record point into its chunk, which stays allocated until the record thread has passed it.
    [StructLayout(LayoutKind.Sequential)]
    private struct Header
    {
        public int Size;
        public Op Op;
        public nint Command;
    }

    private sealed class Chunk(int capacity)
    {
        public readonly byte* Data = (byte*)NativeMemory.AlignedAlloc((nuint)capacity, 64);
        public readonly int Capacity = capacity;
        // Bytes the record thread may read; written last by the producer for each record.
        public int Published;
        // Set once no more records go into this chunk; Next is valid from then on.
        public Chunk? Next;
        public bool Sealed;

        public void Reset()
        {
            Published = 0;
            Next = null;
            Sealed = false;
        }

        public void Free() => NativeMemory.AlignedFree(Data);
    }

    // One producer (the thread that owns the scheduler's recording state) and one consumer (the record thread).
    private sealed class Recorder
    {
        private readonly ConcurrentQueue<Action> _actions = new();
        private readonly ConcurrentBag<Chunk> _freeChunks = new();
        private readonly SemaphoreSlim _wake = new(0);
        private readonly object _idle = new();
        private readonly Thread _thread;

        // Producer side.
        private Chunk _tail;
        private int _tailUsed;
        private long _published;
        private long _sinceWakeCheck;
        // The last record that begins or ends a staged buffer: the record thread touches the pool until it is past it.
        private long _lastPoolRecord;

        // Consumer side.
        private Chunk _head;
        private int _headRead;
        private long _processed;
        private int _sleeping;
        private int _idleWaiters;
        private volatile bool _stopping;
        private volatile string? _failure;

        public Recorder()
        {
            _tail = _head = new Chunk(ChunkBytes);
            _thread = new Thread(Run) { IsBackground = true, Name = "SharpEmu GPU record" };
            _thread.Start();
        }

        public string? Failure => _failure;

        public ulong* Write(Op op, nint command, int argumentCount, int arrayBytes = 0)
        {
            var record = Reserve(op, command, argumentCount * sizeof(ulong) + arrayBytes);
            return (ulong*)(record + sizeof(Header));
        }

        // A record of the given payload size, 8-byte aligned, in one chunk.
        public byte* Reserve(Op op, nint command, int payloadBytes)
        {
            var size = (sizeof(Header) + payloadBytes + 7) & ~7;
            if (_tailUsed + size > _tail.Capacity)
            {
                var next = RentChunk(size);
                Volatile.Write(ref _tail.Next, next);
                Volatile.Write(ref _tail.Sealed, true);
                _tail = next;
                _tailUsed = 0;
            }

            var record = _tail.Data + _tailUsed;
            var header = (Header*)record;
            header->Size = size;
            header->Op = op;
            header->Command = command;
            return record;
        }

        // Makes the record just reserved visible to the record thread.
        public void Publish(bool urgent, bool poolAccess = false)
        {
            var header = (Header*)(_tail.Data + _tailUsed);
            _tailUsed += header->Size;
            Volatile.Write(ref _tail.Published, _tailUsed);
            _published++;
            if (poolAccess)
            {
                _lastPoolRecord = _published;
            }

            if (urgent || ++_sinceWakeCheck >= WakeBatch)
            {
                _sinceWakeCheck = 0;
                // Pairs with the record thread's exchange before it sleeps: one of the two sees the other's write.
                Interlocked.MemoryBarrier();
                if (Volatile.Read(ref _sleeping) != 0 && Interlocked.Exchange(ref _sleeping, 0) != 0)
                {
                    Interlocked.Increment(ref _reportWakes);
                    _wake.Release();
                }
            }
        }

        public void Enqueue(Action action)
        {
            _actions.Enqueue(action);
            Write(Op.Callback, 0, 0);
            Publish(urgent: true);
        }

        public void WaitForPool()
        {
            if (Volatile.Read(ref _processed) < _lastPoolRecord)
            {
                WaitFor(_lastPoolRecord);
            }
        }

        public void WaitIdle() => WaitFor(_published);

        private void WaitFor(long target)
        {
            if (Volatile.Read(ref _processed) >= target)
            {
                return;
            }

            var started = Stopwatch.GetTimestamp();
            Interlocked.Increment(ref _reportWaits);
            Interlocked.MemoryBarrier();
            if (Interlocked.Exchange(ref _sleeping, 0) != 0)
            {
                _wake.Release();
            }

            var spin = new SpinWait();
            while (Volatile.Read(ref _processed) < target && !spin.NextSpinWillYield)
            {
                spin.SpinOnce();
            }

            if (Volatile.Read(ref _processed) < target)
            {
                lock (_idle)
                {
                    _idleWaiters++;
                    try
                    {
                        while (Volatile.Read(ref _processed) < target && _thread.IsAlive)
                        {
                            Monitor.Wait(_idle, 1);
                        }
                    }
                    finally
                    {
                        _idleWaiters--;
                    }
                }
            }

            Interlocked.Add(ref _reportWaitTicks, Stopwatch.GetTimestamp() - started);
        }

        public void Stop()
        {
            _stopping = true;
            _wake.Release();
            _thread.Join();
            for (var chunk = _head; chunk is not null; chunk = chunk.Next)
            {
                chunk.Free();
            }

            while (_freeChunks.TryTake(out var free))
            {
                free.Free();
            }
        }

        private Chunk RentChunk(int size)
        {
            if (size <= ChunkBytes && _freeChunks.TryTake(out var chunk))
            {
                chunk.Reset();
                return chunk;
            }

            return new Chunk(Math.Max(size, ChunkBytes));
        }

        private void ReturnChunk(Chunk chunk)
        {
            if (chunk.Capacity == ChunkBytes && _freeChunks.Count < MaxFreeChunks)
            {
                _freeChunks.Add(chunk);
            }
            else
            {
                chunk.Free();
            }
        }

        private void Run()
        {
            s_recordThreadId = Environment.CurrentManagedThreadId;
            SharpEmu.HLE.Host.HostLaneReservation.ApplyToHostWorkerThread();
            // Spins only for a moment after work: a run of records usually continues within microseconds.
            var lastWork = Stopwatch.GetTimestamp();
            while (true)
            {
                var busyStart = Stopwatch.GetTimestamp();
                var ran = ProcessAvailable();
                if (ran != 0)
                {
                    lastWork = Stopwatch.GetTimestamp();
                    Interlocked.Add(ref _reportBusyTicks, lastWork - busyStart);
                    continue;
                }

                if (_idleWaiters != 0)
                {
                    lock (_idle)
                    {
                        Monitor.PulseAll(_idle);
                    }
                }

                if (_stopping)
                {
                    return;
                }

                if (Stopwatch.GetTimestamp() - lastWork < SpinTicks)
                {
                    Thread.SpinWait(32);
                    continue;
                }

                using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.Idle))
                {
                    Interlocked.Exchange(ref _sleeping, 1);
                    if (!HasRecord())
                    {
                        // The timeout only bounds a wake the producer chose not to send (fewer than WakeBatch records,
                        // none of them a submission).
                        _wake.Wait(1);
                    }

                    Volatile.Write(ref _sleeping, 0);
                }
            }
        }

        private bool HasRecord() =>
            _headRead < Volatile.Read(ref _head.Published) || Volatile.Read(ref _head.Sealed);

        // Makes the calls of every record published so far; returns how many it made.
        private int ProcessAvailable()
        {
            var count = 0;
            var bytes = 0L;
            while (true)
            {
                var published = Volatile.Read(ref _head.Published);
                if (_headRead < published)
                {
                    var header = (Header*)(_head.Data + _headRead);
                    Execute(header);
                    _headRead += header->Size;
                    bytes += header->Size;
                    count++;
                    Volatile.Write(ref _processed, _processed + 1);
                    continue;
                }

                if (!Volatile.Read(ref _head.Sealed))
                {
                    if (count != 0)
                    {
                        Interlocked.Add(ref _reportRecords, count);
                        Interlocked.Add(ref _reportBytes, bytes);
                    }

                    return count;
                }

                // The producer sealed the chunk after its last record: re-read what it published before moving on.
                if (_headRead < Volatile.Read(ref _head.Published))
                {
                    continue;
                }

                var done = _head;
                _head = Volatile.Read(ref done.Next)!;
                _headRead = 0;
                ReturnChunk(done);
            }
        }

        private void Execute(Header* header)
        {
            switch (header->Op)
            {
                case Op.Begin:
                {
                    var args = (ulong*)(header + 1);
                    var info = new CommandBufferBeginInfo
                    {
                        SType = StructureType.CommandBufferBeginInfo,
                        Flags = (CommandBufferUsageFlags)args[0],
                    };
                    Result result;
                    using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
                    {
                        result = ((delegate* unmanaged<CommandBuffer, CommandBufferBeginInfo*, Result>)s_real[(int)Op.Begin])(new CommandBuffer(header->Command), &info);
                    }

                    if (result != Result.Success)
                    {
                        _failure ??= $"vkBeginCommandBuffer(staged) failed with {result}";
                    }

                    break;
                }

                case Op.End:
                {
                    Result result;
                    using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
                    {
                        result = ((delegate* unmanaged<CommandBuffer, Result>)s_real[(int)Op.End])(new CommandBuffer(header->Command));
                    }

                    if (result != Result.Success)
                    {
                        _failure ??= $"vkEndCommandBuffer(staged) failed with {result}";
                    }

                    break;
                }

                case Op.Callback:
                {
                    if (!_actions.TryDequeue(out var action))
                    {
                        _failure ??= "A staged callback record has no action.";
                        break;
                    }

                    try
                    {
                        using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.QueueSubmit))
                        {
                            action();
                        }
                    }
                    catch (Exception exception)
                    {
                        // The thread must keep counting, or a waiter would wait for ever.
                        _failure ??= exception.Message;
                    }

                    break;
                }

                default:
                    using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
                    {
                        Replay(header);
                    }

                    break;
            }
        }
    }
}
