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

// Staged recording (on by default; SHARPEMU_STAGED_RECORD=0 turns it off for A/B on dev builds): the render thread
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
        "0" or "off" => 0,
        _ => 1,
    };

    internal static bool Requested => Mode != 0;

    // Decided per command buffer when it begins, so a buffer is recorded entirely on one thread.
    internal static bool StagesNextBuffer => Mode != 0;

    private const int ChunkBytes = 1 << 20;
    private const int MaxFreeChunks = 16;
    // Bytes written before the producer makes them visible to the record thread and checks whether it sleeps. A record
    // that must not wait (a submission) and every wait publish at once. Publishing each record would move the cache line
    // the record thread polls between the two cores for every call.
    private const int PublishBytes = 4096;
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
        s_wrapped = wrapped;
        Console.Error.WriteLine(
            $"[LOADER][INFO] Staged recording: the record thread makes the vkCmd* calls of the scheduler's command buffers and submits them; {_boundCommands} commands staged");
        return wrapped;
    }

    // The Vk Wrap returned: only a tick device created over it stages its pool.
    private static Vk? s_wrapped;

    internal static bool IsWrapped(Vk vk) => Requested && ReferenceEquals(vk, s_wrapped);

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

    // An outside library (DLSS, FSR or XeSS evaluation) records into the staged buffer through its own driver entry
    // points, which no thunk sees. Once the record thread has made every staged call, the buffer is recorded on this
    // thread, thunks included, until the scope ends; the stream then continues after the library's commands.
    internal static DirectRecording RecordDirectly()
    {
        var staged = s_staged;
        if (staged == 0)
        {
            return default;
        }

        WaitIdle();
        s_staged = 0;
        Interlocked.Increment(ref _reportFallbacks);
        return new DirectRecording(staged);
    }

    internal readonly ref struct DirectRecording
    {
        private readonly nint _staged;

        internal DirectRecording(nint staged) => _staged = staged;

        public void Dispose()
        {
            if (_staged != 0)
            {
                s_staged = _staged;
            }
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

    // One producer (the thread that owns the scheduler's recording state) and one consumer (the record thread). The
    // counters each side writes often live on their own cache lines (_lines): a shared line would move between the two
    // cores on every record.
    private sealed class Recorder
    {
        private const int LineLongs = 16;
        // Producer: bytes used in the tail chunk, bytes of it published, records written, the last record that begins or
        // ends a staged buffer (the record thread touches the pool until it is past it).
        private const int TailUsed = 0;
        private const int TailPublished = 1;
        private const int Written = 2;
        private const int LastPoolRecord = 3;
        // Record thread: bytes read in the head chunk, records made.
        private const int HeadRead = LineLongs;
        private const int Processed = LineLongs + 1;
        // Set by the record thread while it sleeps.
        private const int Sleeping = 2 * LineLongs;

        private readonly long* _lines = (long*)NativeMemory.AlignedAlloc(3 * LineLongs * sizeof(long), LineLongs * sizeof(long));
        private readonly ConcurrentQueue<Action> _actions = new();
        private readonly ConcurrentBag<Chunk> _freeChunks = new();
        private readonly SemaphoreSlim _wake = new(0);
        private readonly object _idle = new();
        private readonly Thread _thread;
        private Chunk _tail;
        private Chunk _head;
        private int _idleWaiters;
        private volatile bool _stopping;
        private volatile string? _failure;

        public Recorder()
        {
            NativeMemory.Clear(_lines, 3 * LineLongs * sizeof(long));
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
            if (_lines[TailUsed] + size > _tail.Capacity)
            {
                // Everything in the full chunk is published with the seal; the record thread then moves on.
                var next = RentChunk(size);
                Volatile.Write(ref _tail.Published, (int)_lines[TailUsed]);
                Volatile.Write(ref _tail.Next, next);
                Volatile.Write(ref _tail.Sealed, true);
                _tail = next;
                _lines[TailUsed] = 0;
                _lines[TailPublished] = 0;
            }

            var record = _tail.Data + _lines[TailUsed];
            var header = (Header*)record;
            header->Size = size;
            header->Op = op;
            header->Command = command;
            return record;
        }

        // Completes the record just reserved. It reaches the record thread with the next publication: once PublishBytes
        // have gathered, at once when urgent, and before any wait.
        public void Publish(bool urgent, bool poolAccess = false)
        {
            var used = _lines[TailUsed] + ((Header*)(_tail.Data + _lines[TailUsed]))->Size;
            _lines[TailUsed] = used;
            var written = ++_lines[Written];
            if (poolAccess)
            {
                _lines[LastPoolRecord] = written;
            }

            if (urgent || used - _lines[TailPublished] >= PublishBytes)
            {
                Flush();
            }
        }

        private void Flush()
        {
            var used = _lines[TailUsed];
            _lines[TailPublished] = used;
            Volatile.Write(ref _tail.Published, (int)used);
            // Pairs with the record thread's exchange before it sleeps: one of the two sees the other's write.
            Interlocked.MemoryBarrier();
            if (Volatile.Read(ref _lines[Sleeping]) != 0 && Interlocked.Exchange(ref _lines[Sleeping], 0) != 0)
            {
                Interlocked.Increment(ref _reportWakes);
                _wake.Release();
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
            var target = _lines[LastPoolRecord];
            if (Volatile.Read(ref _lines[Processed]) < target)
            {
                WaitFor(target);
            }
        }

        public void WaitIdle() => WaitFor(_lines[Written]);

        private void WaitFor(long target)
        {
            if (Volatile.Read(ref _lines[Processed]) >= target)
            {
                return;
            }

            var started = Stopwatch.GetTimestamp();
            Interlocked.Increment(ref _reportWaits);
            Flush();
            var spin = new SpinWait();
            while (Volatile.Read(ref _lines[Processed]) < target && !spin.NextSpinWillYield)
            {
                spin.SpinOnce();
            }

            if (Volatile.Read(ref _lines[Processed]) < target)
            {
                lock (_idle)
                {
                    _idleWaiters++;
                    try
                    {
                        while (Volatile.Read(ref _lines[Processed]) < target && _thread.IsAlive)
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
            Flush();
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

            NativeMemory.AlignedFree(_lines);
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
                int ran;
                using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
                {
                    ran = ProcessAvailable();
                }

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
                    Interlocked.Exchange(ref _lines[Sleeping], 1);
                    if (!HasRecord())
                    {
                        // The timeout only bounds the wait for records the producer has not published yet.
                        _wake.Wait(1);
                    }

                    Volatile.Write(ref _lines[Sleeping], 0);
                }
            }
        }

        private bool HasRecord() =>
            _lines[HeadRead] < Volatile.Read(ref _head.Published) || Volatile.Read(ref _head.Sealed);

        // Makes the calls of every record published so far; returns how many it made. The count of records made is
        // published once per batch, not per record.
        private int ProcessAvailable()
        {
            var made = 0;
            var read = (int)_lines[HeadRead];
            while (true)
            {
                var count = 0;
                var bytes = 0L;
                var published = Volatile.Read(ref _head.Published);
                while (read < published)
                {
                    var header = (Header*)(_head.Data + read);
                    Execute(header);
                    read += header->Size;
                    bytes += header->Size;
                    count++;
                }

                _lines[HeadRead] = read;
                if (count != 0)
                {
                    Volatile.Write(ref _lines[Processed], _lines[Processed] + count);
                    Interlocked.Add(ref _reportRecords, count);
                    Interlocked.Add(ref _reportBytes, bytes);
                    made += count;
                }

                if (!Volatile.Read(ref _head.Sealed))
                {
                    return made;
                }

                // The producer published all of the chunk before it sealed it: re-read before moving on.
                if (read < Volatile.Read(ref _head.Published))
                {
                    continue;
                }

                var done = _head;
                _head = Volatile.Read(ref done.Next)!;
                read = 0;
                _lines[HeadRead] = 0;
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
                    var result = ((delegate* unmanaged<CommandBuffer, CommandBufferBeginInfo*, Result>)s_real[(int)Op.Begin])(new CommandBuffer(header->Command), &info);

                    if (result != Result.Success)
                    {
                        _failure ??= $"vkBeginCommandBuffer(staged) failed with {result}";
                    }

                    break;
                }

                case Op.End:
                {
                    var result = ((delegate* unmanaged<CommandBuffer, Result>)s_real[(int)Op.End])(new CommandBuffer(header->Command));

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
                    Replay(header);
                    break;
            }
        }
    }
}
