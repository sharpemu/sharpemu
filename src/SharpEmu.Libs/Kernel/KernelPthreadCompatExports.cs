// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections.Concurrent;
using SharpEmu.HLE;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Threading;
using System.Diagnostics.CodeAnalysis;
using SharpEmu.Libs.Diagnostics;

namespace SharpEmu.Libs.Kernel;

public static class KernelPthreadCompatExports
{
    private const int MutexTypeErrorCheck = 1;
    private const int MutexTypeRecursive = 2;
    private const int MutexTypeNormal = 3;
    private const int MutexTypeAdaptiveNp = 4;
    private const ulong StaticAdaptiveMutexInitializer = 1;
    private const int MutexObjectSize = 0x100;
    private const int MutexAttrObjectSize = 0x40;
    private const int CondObjectSize = 0x100;
    private const int CondAttrObjectSize = 0x40;
    private const int ClockRealtime = 0;
    private const int ClockMonotonic = 4;
    private const int PthreadProcessPrivate = 0;
    private const int PthreadProcessShared = 1;
    private const int PosixOutOfMemory = 12;
    private const int PosixBadAddress = 14;
    private const int PosixInvalidArgument = 22;
    private const int PthreadOnceUninitialized = 0;
    private const int PthreadOnceInProgress = 1;
    private const int PthreadOnceDone = 2;

    private static readonly object _stateGate = new();
    private static readonly ConcurrentDictionary<ulong, PthreadMutexState> _mutexStates = new();
    private static readonly Dictionary<ulong, PthreadMutexAttrState> _mutexAttrStates = new();
    private static readonly Dictionary<ulong, PthreadCondState> _condStates = new();
    private static readonly Dictionary<ulong, object> _onceGates = new();
    private static readonly Dictionary<ulong, PthreadCondAttrState> _condAttrStates = new();
    // Only these exact allocation bases are owned by the pthread compatibility
    // layer. Guest pthread objects are commonly stored inside reusable blocks;
    // never pass one of those storage addresses to TryFreeGuestMemory when a
    // stale handle is destroyed.
    private static readonly ConcurrentDictionary<ulong, byte> _opaqueAllocations = new();
    private static readonly bool _tracePthreads =
        string.Equals(Environment.GetEnvironmentVariable("SHARPEMU_LOG_PTHREADS"), "1", StringComparison.Ordinal);
    private static readonly bool _tracePthreadConds =
        _tracePthreads ||
        string.Equals(Environment.GetEnvironmentVariable("SHARPEMU_LOG_PTHREAD_CONDS"), "1", StringComparison.Ordinal);
    private static readonly bool _tracePthreadFastPath =
        string.Equals(Environment.GetEnvironmentVariable("SHARPEMU_LOG_PTHREAD_FASTPATH"), "1", StringComparison.Ordinal);
    private static readonly HashSet<ulong>? _tracePthreadMutexFilter = ParseTraceAddressFilter(
        Environment.GetEnvironmentVariable("SHARPEMU_LOG_PTHREAD_MUTEX_FILTER"));
    private static long _nextSynchronizationWaiterId;
    private static int _pthreadFastPathTraceWritten;
    private static readonly ConcurrentDictionary<ulong, byte> _pthreadFastPathBusyTraced = new();

    internal const int NativeMutexOwnerOffset = 0xC0;
    internal const int NativeMutexRecursionOffset = 0xC8;
    internal const int NativeMutexMagicOffset = 0xD0;
    internal const int NativeMutexTypeOffset = 0xD8;
    internal const int NativeMutexRecursiveType = MutexTypeRecursive;
    internal const ulong NativeMutexMagic = 0x5845_544D_5545_4D53UL;
    internal const ulong NativeMutexWaitersBit = 1UL << 63;
    internal const int NativeMutexBusy = (int)OrbisGen2Result.ORBIS_GEN2_ERROR_BUSY;
    internal const int NativeMutexPosixBusy = (int)OrbisGen2Result.ORBIS_GEN2_ERROR_BUSY & 0xFFFF;

    private static volatile bool _nativeMutexWords;

    internal static bool NativeMutexStubsAllowed =>
        !_tracePthreads && !_tracePthreadFastPath && _tracePthreadMutexFilter is not { Count: > 0 } && !MutexHandoffProfile.Enabled;

    internal static bool NativeThreadStubsAllowed => !_tracePthreads;

    internal static void EnableNativeMutexWords()
    {
        GuestFastPath.UseThreadIds(KernelPthreadState.KnownThreadUniqueId);
        _nativeMutexWords = true;
    }

    private sealed unsafe class PthreadMutexState
    {
        private const long WaitersBit = unchecked((long)NativeMutexWaitersBit);

        public long ProfileIdentity { get; } = MutexHandoffProfile.CreateIdentity();
        private long _ownerWord;
        private int _recursionWord;
        private long* _nativeOwner;
        private int* _nativeRecursion;
        private ulong _nativeObject;
        private int _queuedWaiterCount;

        private ref long OwnerWord => ref _nativeOwner != null ? ref *_nativeOwner : ref _ownerWord;

        private ref int RecursionWord => ref _nativeRecursion != null ? ref *_nativeRecursion : ref _recursionWord;

        public Lock SyncRoot { get; } = new();
        public ulong OwnerThreadId
        {
            get => unchecked((ulong)(Volatile.Read(ref OwnerWord) & ~WaitersBit));
            set
            {
                ref var word = ref OwnerWord;
                while (true)
                {
                    var current = Volatile.Read(ref word);
                    if (Interlocked.CompareExchange(ref word, (current & WaitersBit) | unchecked((long)value), current) == current)
                    {
                        return;
                    }
                }
            }
        }

        public int RecursionCount
        {
            get => Volatile.Read(ref RecursionWord);
            set => Volatile.Write(ref RecursionWord, value);
        }

        public int QueuedWaiterCount => Volatile.Read(ref _queuedWaiterCount);
        public int Type { get; init; } = MutexTypeErrorCheck;
        public int Protocol { get; set; }
        public LinkedList<PthreadMutexWaiter> Waiters { get; } = new();

        public bool TryAcquireUncontended(ulong threadId, bool allowWaiterBarge)
        {
            if (!allowWaiterBarge && QueuedWaiterCount != 0)
            {
                return false;
            }

            return TryAcquireOwner(threadId);
        }

        public bool TryAcquireOwner(ulong threadId)
        {
            ref var word = ref OwnerWord;
            while (true)
            {
                var current = Volatile.Read(ref word);
                if ((current & ~WaitersBit) != 0)
                {
                    return false;
                }

                if (Interlocked.CompareExchange(ref word, (current & WaitersBit) | unchecked((long)threadId), current) == current)
                {
                    Volatile.Write(ref RecursionWord, 1);
                    return true;
                }
            }
        }

        public bool TryReleaseUncontended(ulong threadId)
        {
            if (QueuedWaiterCount != 0 || RecursionCount != 1)
            {
                return false;
            }

            ref var recursion = ref RecursionWord;
            Volatile.Write(ref recursion, 0);
            if (Interlocked.CompareExchange(
                    ref OwnerWord,
                    0,
                    unchecked((long)threadId)) == unchecked((long)threadId))
            {
                return true;
            }

            Volatile.Write(ref recursion, 1);
            return false;
        }

        public int IncrementRecursion() => Interlocked.Increment(ref RecursionWord);

        public int DecrementRecursion() => Interlocked.Decrement(ref RecursionWord);

        public void WaiterAddedLocked()
        {
            if (Interlocked.Increment(ref _queuedWaiterCount) == 1)
            {
                SetWaitersBit(true);
            }
        }

        public void WaiterRemovedLocked()
        {
            if (Interlocked.Decrement(ref _queuedWaiterCount) == 0)
            {
                SetWaitersBit(false);
            }
        }

        private void SetWaitersBit(bool waiters)
        {
            ref var word = ref OwnerWord;
            while (true)
            {
                var current = Volatile.Read(ref word);
                var next = waiters ? current | WaitersBit : current & ~WaitersBit;
                if (next == current || Interlocked.CompareExchange(ref word, next, current) == current)
                {
                    return;
                }
            }
        }

        public void BindNativeWords(ulong objectAddress)
        {
            if (!_nativeMutexWords || _nativeOwner != null)
            {
                return;
            }

            var owner = (long*)(objectAddress + NativeMutexOwnerOffset);
            var recursion = (int*)(objectAddress + NativeMutexRecursionOffset);
            Volatile.Write(ref *owner, Volatile.Read(ref _ownerWord));
            Volatile.Write(ref *recursion, Volatile.Read(ref _recursionWord));
            _nativeObject = objectAddress;
            _nativeRecursion = recursion;
            _nativeOwner = owner;
            Volatile.Write(ref *(int*)(objectAddress + NativeMutexTypeOffset), Type);
            Volatile.Write(ref *(ulong*)(objectAddress + NativeMutexMagicOffset), NativeMutexMagic);
        }

        public void UnbindNativeWords()
        {
            if (_nativeOwner == null)
            {
                return;
            }

            Volatile.Write(ref *(ulong*)(_nativeObject + NativeMutexMagicOffset), 0UL);
            _ownerWord = Volatile.Read(ref *_nativeOwner);
            _recursionWord = Volatile.Read(ref *_nativeRecursion);
            _nativeOwner = null;
            _nativeRecursion = null;
            _nativeObject = 0;
        }
    }

    private sealed class PthreadMutexWaiter
    {
        public required ulong ThreadId { get; init; }
        public required string WakeKey { get; init; }
        public required bool Cooperative { get; set; }
        public ManualResetEventSlim? HostSignal { get; set; }
        public LinkedListNode<PthreadMutexWaiter>? Node { get; set; }
        public long DeadlineTimestamp { get; set; }
        public bool TimedOut { get; set; }
        public int Granted;
        // Recursion count to install when ownership is granted. A condition
        // waiter that released a recursive mutex held N times re-acquires it
        // with N (FreeBSD libthr _mutex_cv_lock); plain lockers use 1.
        public int RestoreRecursion { get; set; } = 1;
    }

    private sealed class PthreadCondState
    {
        public object SyncRoot { get; } = new();
        public LinkedList<PthreadCondWaiter> WaiterQueue { get; } = new();
        public ulong SignalEpoch { get; set; }
        public int Waiters { get; set; }
        public int ClockId { get; init; } = ClockRealtime;
        public int ProcessShared { get; init; } = PthreadProcessPrivate;
    }

    private sealed class PthreadCondWaiter(PthreadCondState state, ulong condAddress, ulong mutexAddress) : IGuestThreadBlockWaiter
    {
        public required ulong ThreadId { get; init; }
        public required PthreadMutexState MutexState { get; init; }
        public required string WakeKey { get; init; }
        public required bool Cooperative { get; init; }
        public bool PosixErrors { get; init; }
        public int SavedRecursionCount { get; set; } = 1;
        public LinkedListNode<PthreadCondWaiter>? Node { get; set; }
        public PthreadMutexWaiter? MutexWaiter { get; set; }
        public GuestTimer? TimeoutTimer { get; set; }
        // The low two bits are the guest result. Parked and queued waits are still pending.
        private const int Parked = 4, RearmQueued = 8;
        private int _waitState;
        public bool TimeoutParked => Volatile.Read(ref _waitState) >= Parked;
        public KernelWaitDeadline Deadline { get; init; }
        // 0 = waiting, 1 = signaled, 2 = timed out.
        public int CompletionState
        {
            get => Volatile.Read(ref _waitState) & 3;
            set => Volatile.Write(ref _waitState, value);
        }

        public int Resume() => CompleteBlockedCondWait(condAddress, mutexAddress, state, this);
        public bool TryWake() => TryGrantCondWaiterMutex(this);
        public void Abandon() => AbandonCondWaiter(state, this);
        public void OnTimeout() => TimeoutCondWaiter(state, this);

        public void ParkTimeoutLocked(long generation)
        {
            Volatile.Write(ref _waitState, Parked);
            GuestClockHold.Resumed += OnClockResumed;
            // The clock may have resumed before the subscription was installed.
            if (generation != GuestClockHold.Generation)
                RearmTimeoutLocked();
        }

        public void UnparkTimeoutLocked()
        {
            if (!TimeoutParked) return;
            Volatile.Write(ref _waitState, 0);
            GuestClockHold.Resumed -= OnClockResumed;
        }

        private void OnClockResumed()
        {
            if (Interlocked.CompareExchange(ref _waitState, RearmQueued, Parked) == Parked)
                GuestTimerThread.Shared.Post(RearmTimeout);
        }

        private void RearmTimeout()
        {
            lock (state.SyncRoot)
            {
                if (Interlocked.CompareExchange(ref _waitState, Parked, RearmQueued) == RearmQueued)
                    RearmTimeoutLocked();
            }
        }

        private void RearmTimeoutLocked()
        {
            if (!TimeoutParked || CompletionState != 0 || TimeoutTimer is not { } timer)
                return;
            var generation = GuestClockHold.Generation;
            var remaining = Deadline.RemainingMicroseconds();
            if ((generation & 1) != 0 && remaining != 0)
                return;

            UnparkTimeoutLocked();
            timer.Change(remaining * 1000L);
        }
    }

    private readonly record struct PthreadMutexAttrState(int Type, int Protocol);

    private readonly record struct PthreadCondAttrState(int ClockId, int ProcessShared);

    static KernelPthreadCompatExports()
    {
        RunSynchronizationSelfChecks();
        GuestThreadExecution.GuestThreadAbandoned += AbandonMutexesOwnedByThread;
    }

    /// <summary>
    /// Force-release mutexes still owned by a guest thread that is being torn
    /// down without a clean unlock (TBB worker_abort, abrupt exit). Otherwise
    /// waiters can spin forever and block splash→first GPU submit.
    /// </summary>
    public static int AbandonMutexesOwnedByThread(ulong threadId, string reason)
    {
        if (threadId == 0)
        {
            return 0;
        }

        var released = 0;
        var wakeKeys = new List<string>();
        foreach (var pair in _mutexStates)
        {
            var state = pair.Value;
            string? wakeKey = null;
            lock (state)
            {
                if (state.OwnerThreadId != threadId || state.RecursionCount <= 0)
                {
                    continue;
                }

                state.OwnerThreadId = 0;
                state.RecursionCount = 0;
                wakeKey = state.Waiters.First?.Value.Cooperative == true
                    ? state.Waiters.First.Value.WakeKey
                    : null;
                Monitor.PulseAll(state);
                released++;
                Console.Error.WriteLine(
                    $"[LOADER][WARN] pthread_mutex_abandon mutex=0x{pair.Key:X16} " +
                    $"owner={KernelPthreadState.DescribeThreadHandle(threadId)} " +
                    $"reason={reason} waiters={state.Waiters.Count}");
            }

            if (wakeKey is not null)
            {
                wakeKeys.Add(wakeKey);
            }
        }

        foreach (var wakeKey in wakeKeys)
        {
            _ = GuestThreadExecution.Scheduler?.WakeBlockedThreads(wakeKey, 1);
        }

        if (released > 0)
        {
            Console.Error.Flush();
        }

        return released;
    }

    [SysAbiExport(
        Nid = "aI+OeCz8xrQ",
        ExportName = "scePthreadSelf",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int PthreadSelf(CpuContext ctx)
    {
        var currentThreadHandle = KernelPthreadState.GetCurrentThreadHandle();
        if (GuestThreadExecution.CurrentGuestThreadHandle != currentThreadHandle)
        {
            GuestThreadExecution.Scheduler?.RegisterGuestThreadContext(currentThreadHandle, ctx);
        }
        ctx[CpuRegister.Rax] = currentThreadHandle;
        TracePthreadSelf(ctx, currentThreadHandle);
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "EotR8a3ASf4",
        ExportName = "pthread_self",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int PosixPthreadSelf(CpuContext ctx) => PthreadSelf(ctx);

    [SysAbiExport(
        Nid = "3PtV6p3QNX4",
        ExportName = "scePthreadEqual",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int PthreadEqual(CpuContext ctx)
    {
        var left = ctx[CpuRegister.Rdi];
        var right = ctx[CpuRegister.Rsi];
        ctx[CpuRegister.Rax] = left == right ? 1UL : 0UL;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "7Xl257M4VNI",
        ExportName = "pthread_equal",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libc")]
    public static int PosixPthreadEqual(CpuContext ctx) => PthreadEqual(ctx);

    [SysAbiExport(
        Nid = "T72hz6ffq08",
        ExportName = "scePthreadYield",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int PthreadYield(CpuContext ctx)
    {
        _ = ctx;
        if (!Thread.Yield())
        {
            Thread.Sleep(0);
        }

        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "B5GmVDKwpn0",
        ExportName = "pthread_yield",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int PosixPthreadYield(CpuContext ctx) => PthreadYield(ctx);

    [SysAbiExport(
        Nid = "6XG4B33N09g",
        ExportName = "sched_yield",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int SchedYield(CpuContext ctx) => PthreadYield(ctx);

    [SysAbiExport(
        Nid = "GBUY7ywdULE",
        ExportName = "scePthreadRename",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int PthreadRename(CpuContext ctx)
    {
        if (_tracePthreads)
        {
            var nameAddress = ctx[CpuRegister.Rsi];
            Span<byte> nameBytes = stackalloc byte[64];
            var name = "<unreadable>";
            if (nameAddress != 0 && ctx.Memory.TryRead(nameAddress, nameBytes))
            {
                var length = nameBytes.IndexOf((byte)0);
                name = System.Text.Encoding.UTF8.GetString(length >= 0 ? nameBytes[..length] : nameBytes);
            }
            Console.Error.WriteLine(
                $"[LOADER][TRACE] pthread.rename thread=0x{ctx[CpuRegister.Rdi]:X16} name=\"{name}\"");
        }

        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "EI-5-jlq2dE",
        ExportName = "scePthreadGetthreadid",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int PthreadGetthreadid(CpuContext ctx) => PthreadGetthreadidCore(ctx);

    [SysAbiExport(
        Nid = "3eqs37G74-s",
        ExportName = "pthread_getthreadid_np",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int PosixPthreadGetthreadidNp(CpuContext ctx) => PthreadGetthreadidCore(ctx);

    [SysAbiExport(
        Nid = "cmo1RIYva9o",
        ExportName = "scePthreadMutexInit",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int PthreadMutexInit(CpuContext ctx) => PthreadMutexInitCore(ctx, ctx[CpuRegister.Rdi], ctx[CpuRegister.Rsi]);

    [SysAbiExport(
        Nid = "2Of0f+3mhhE",
        ExportName = "scePthreadMutexDestroy",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int PthreadMutexDestroy(CpuContext ctx) => PthreadMutexDestroyCore(ctx, ctx[CpuRegister.Rdi]);

    [SysAbiExport(
        Nid = "9UK1vLZQft4",
        ExportName = "scePthreadMutexLock",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int PthreadMutexLock(CpuContext ctx) => PthreadMutexLockCore(ctx, ctx[CpuRegister.Rdi], tryOnly: false);

    internal static int PthreadMutexRelativeTimedlock(CpuContext ctx)
    {
        var now = Stopwatch.GetTimestamp();
        var ticks = (UInt128)ctx[CpuRegister.Rsi] * (ulong)Stopwatch.Frequency / 1_000_000;
        var deadline = ticks >= (UInt128)(long.MaxValue - now) ? long.MaxValue : now + (long)ticks;
        return PthreadMutexLockCore(ctx, ctx[CpuRegister.Rdi], tryOnly: false, deadline);
    }

    [SysAbiExport(
        Nid = "upoVrzMHFeE",
        ExportName = "scePthreadMutexTrylock",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int PthreadMutexTrylock(CpuContext ctx) => PthreadMutexLockCore(ctx, ctx[CpuRegister.Rdi], tryOnly: true);

    [SysAbiExport(
        Nid = "tn3VlD0hG60",
        ExportName = "scePthreadMutexUnlock",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int PthreadMutexUnlock(CpuContext ctx) => PthreadMutexUnlockCore(ctx, ctx[CpuRegister.Rdi], requireOwner: true);

    [SysAbiExport(
        Nid = "ttHNfU+qDBU",
        ExportName = "pthread_mutex_init",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int PosixPthreadMutexInit(CpuContext ctx) => PthreadMutexInitCore(ctx, ctx[CpuRegister.Rdi], ctx[CpuRegister.Rsi]);

    [SysAbiExport(
        Nid = "ltCfaGr2JGE",
        ExportName = "pthread_mutex_destroy",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int PosixPthreadMutexDestroy(CpuContext ctx) => PthreadMutexDestroyCore(ctx, ctx[CpuRegister.Rdi]);

    [SysAbiExport(
        Nid = "7H0iTOciTLo",
        ExportName = "pthread_mutex_lock",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int PosixPthreadMutexLock(CpuContext ctx) => PthreadMutexLockCore(ctx, ctx[CpuRegister.Rdi], tryOnly: false);

    [SysAbiExport(
        Nid = "K-jXhbt2gn4",
        ExportName = "pthread_mutex_trylock",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int PosixPthreadMutexTrylock(CpuContext ctx) => PosixErrno(ctx, PthreadMutexLockCore(ctx, ctx[CpuRegister.Rdi], tryOnly: true));

    // The POSIX mutex calls share the sce cores, which answer with SCE kernel errors
    // (0x8002xxxx), while POSIX returns the errno itself. Mono's mono_os_mutex_trylock takes EBUSY (16) as "held" and
    // aborts on anything else, so 0x80020010 halted the game. Only for calls that return at once (trylock, unlock).
    private static int PosixErrno(CpuContext ctx, int result)
    {
        if (((uint)result & 0xFFFF_0000u) != 0x8002_0000u)
        {
            return result;
        }

        var errno = result & 0xFFFF;
        ctx[CpuRegister.Rax] = (ulong)errno;
        return errno;
    }

    [SysAbiExport(
        Nid = "2Z+PpY6CaJg",
        ExportName = "pthread_mutex_unlock",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int PosixPthreadMutexUnlock(CpuContext ctx) => PosixErrno(ctx, PthreadMutexUnlockCore(ctx, ctx[CpuRegister.Rdi], requireOwner: true));

    private static int PthreadGetthreadidCore(CpuContext ctx)
    {
        ctx[CpuRegister.Rax] = KernelPthreadState.GetCurrentThreadUniqueId();
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "F8bUHwAG284",
        ExportName = "scePthreadMutexattrInit",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int PthreadMutexattrInit(CpuContext ctx) => PthreadMutexattrInitCore(ctx, ctx[CpuRegister.Rdi]);

    [SysAbiExport(
        Nid = "smWEktiyyG0",
        ExportName = "scePthreadMutexattrDestroy",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int PthreadMutexattrDestroy(CpuContext ctx) => PthreadMutexattrDestroyCore(ctx, ctx[CpuRegister.Rdi]);

    [SysAbiExport(
        Nid = "iMp8QpE+XO4",
        ExportName = "scePthreadMutexattrSettype",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int PthreadMutexattrSettype(CpuContext ctx) => PthreadMutexattrSettypeCore(ctx, ctx[CpuRegister.Rdi], unchecked((int)ctx[CpuRegister.Rsi]));

    [SysAbiExport(
        Nid = "1FGvU0i9saQ",
        ExportName = "scePthreadMutexattrSetprotocol",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int PthreadMutexattrSetprotocol(CpuContext ctx) => PthreadMutexattrSetprotocolCore(ctx, ctx[CpuRegister.Rdi], unchecked((int)ctx[CpuRegister.Rsi]));

    [SysAbiExport(
        Nid = "dQHWEsJtoE4",
        ExportName = "pthread_mutexattr_init",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int PosixPthreadMutexattrInit(CpuContext ctx) => PthreadMutexattrInitCore(ctx, ctx[CpuRegister.Rdi]);

    [SysAbiExport(
        Nid = "HF7lK46xzjY",
        ExportName = "pthread_mutexattr_destroy",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int PosixPthreadMutexattrDestroy(CpuContext ctx) => PthreadMutexattrDestroyCore(ctx, ctx[CpuRegister.Rdi]);

    [SysAbiExport(
        Nid = "mDmgMOGVUqg",
        ExportName = "pthread_mutexattr_settype",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int PosixPthreadMutexattrSettype(CpuContext ctx) => PthreadMutexattrSettypeCore(ctx, ctx[CpuRegister.Rdi], unchecked((int)ctx[CpuRegister.Rsi]), posixErrors: true);

    [SysAbiExport(
        Nid = "5txKfcMUAok",
        ExportName = "pthread_mutexattr_setprotocol",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int PosixPthreadMutexattrSetprotocol(CpuContext ctx) => PthreadMutexattrSetprotocolCore(ctx, ctx[CpuRegister.Rdi], unchecked((int)ctx[CpuRegister.Rsi]));

    [SysAbiExport(
        Nid = "2Tb92quprl0",
        ExportName = "scePthreadCondInit",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int PthreadCondInit(CpuContext ctx) =>
        PthreadCondInitCore(ctx, ctx[CpuRegister.Rdi], ctx[CpuRegister.Rsi], posixErrors: false);

    [SysAbiExport(
        Nid = "0TyVk4MSLt0",
        ExportName = "pthread_cond_init",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int PosixPthreadCondInit(CpuContext ctx) =>
        PthreadCondInitCore(ctx, ctx[CpuRegister.Rdi], ctx[CpuRegister.Rsi], posixErrors: true);

    [SysAbiExport(
        Nid = "g+PZd2hiacg",
        ExportName = "scePthreadCondDestroy",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int PthreadCondDestroy(CpuContext ctx) => PthreadCondDestroyCore(ctx, ctx[CpuRegister.Rdi]);

    [SysAbiExport(
        Nid = "RXXqi4CtF8w",
        ExportName = "pthread_cond_destroy",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int PosixPthreadCondDestroy(CpuContext ctx) => PthreadCondDestroyCore(ctx, ctx[CpuRegister.Rdi]);

    [SysAbiExport(
        Nid = "WKAXJ4XBPQ4",
        ExportName = "scePthreadCondWait",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int PthreadCondWait(CpuContext ctx) => PthreadCondWaitCore(ctx, ctx[CpuRegister.Rdi], ctx[CpuRegister.Rsi], timed: false);

    [SysAbiExport(
        Nid = "BmMjYxmew1w",
        ExportName = "scePthreadCondTimedwait",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int PthreadCondTimedwait(CpuContext ctx) => PthreadCondWaitCore(ctx, ctx[CpuRegister.Rdi], ctx[CpuRegister.Rsi], timed: true, timeoutUsec: unchecked((uint)ctx[CpuRegister.Rdx]));

    [SysAbiExport(
        Nid = "kDh-NfxgMtE",
        ExportName = "scePthreadCondSignal",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int PthreadCondSignal(CpuContext ctx) => PthreadCondSignalCore(ctx, ctx[CpuRegister.Rdi], broadcast: false);

    [SysAbiExport(
        Nid = "o69RpYO-Mu0",
        ExportName = "scePthreadCondSignalto",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int PthreadCondSignalto(CpuContext ctx) =>
        PthreadCondSignalToCore(ctx, ctx[CpuRegister.Rdi], ctx[CpuRegister.Rsi]);

    [SysAbiExport(
        Nid = "JGgj7Uvrl+A",
        ExportName = "scePthreadCondBroadcast",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int PthreadCondBroadcast(CpuContext ctx) => PthreadCondSignalCore(ctx, ctx[CpuRegister.Rdi], broadcast: true);

    [SysAbiExport(
        Nid = "Op8TBGY5KHg",
        ExportName = "pthread_cond_wait",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int PosixPthreadCondWait(CpuContext ctx) => PthreadCondWaitCore(ctx, ctx[CpuRegister.Rdi], ctx[CpuRegister.Rsi], timed: false);

    [SysAbiExport(
        Nid = "27bAgiJmOh0",
        ExportName = "pthread_cond_timedwait",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int PosixPthreadCondTimedwait(CpuContext ctx)
    {
        var deadlineAddress = ctx[CpuRegister.Rdx];
        if (deadlineAddress == 0 ||
            !KernelMemoryCompatExports.TryReadUInt64Compat(ctx, deadlineAddress, out var rawSeconds) ||
            !KernelMemoryCompatExports.TryReadUInt64Compat(
                ctx,
                deadlineAddress + sizeof(long),
                out var rawNanoseconds))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        var seconds = unchecked((long)rawSeconds);
        var nanoseconds = unchecked((long)rawNanoseconds);
        if (seconds < 0 || nanoseconds is < 0 or >= 1_000_000_000)
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        }

        var clockId = ResolveCondClockId(ctx, ctx[CpuRegister.Rdi]);
        var deadline = KernelWaitDeadline.Absolute(clockId, seconds, nanoseconds, out var timeoutUsec);

        return PthreadCondWaitCore(
            ctx,
            ctx[CpuRegister.Rdi],
            ctx[CpuRegister.Rsi],
            timed: true,
            timeoutUsec,
            posixErrors: true,
            absoluteDeadline: deadline);
    }

    [SysAbiExport(
        Nid = "mkx2fVhNMsg",
        ExportName = "pthread_cond_broadcast",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int PosixPthreadCondBroadcast(CpuContext ctx) => PthreadCondSignalCore(ctx, ctx[CpuRegister.Rdi], broadcast: true);

    [SysAbiExport(
        Nid = "2MOy+rUfuhQ",
        ExportName = "pthread_cond_signal",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int PosixPthreadCondSignal(CpuContext ctx) => PthreadCondSignalCore(ctx, ctx[CpuRegister.Rdi], broadcast: false);

    [SysAbiExport(
        Nid = "m5-2bsNfv7s",
        ExportName = "scePthreadCondattrInit",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int PthreadCondattrInit(CpuContext ctx)
        => PthreadCondattrInitCore(ctx, ctx[CpuRegister.Rdi], posixErrors: false);

    [SysAbiExport(
        Nid = "mKoTx03HRWA",
        ExportName = "pthread_condattr_init",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int PosixPthreadCondattrInit(CpuContext ctx)
        => PthreadCondattrInitCore(ctx, ctx[CpuRegister.Rdi], posixErrors: true);

    [SysAbiExport(
        Nid = "waPcxYiR3WA",
        ExportName = "scePthreadCondattrDestroy",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int PthreadCondattrDestroy(CpuContext ctx)
        => PthreadCondattrDestroyCore(ctx, ctx[CpuRegister.Rdi], posixErrors: false);

    [SysAbiExport(
        Nid = "dJcuQVn6-Iw",
        ExportName = "pthread_condattr_destroy",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int PosixPthreadCondattrDestroy(CpuContext ctx)
        => PthreadCondattrDestroyCore(ctx, ctx[CpuRegister.Rdi], posixErrors: true);

    // Per guest thread; guest threads run 1:1 on host threads. 0 = PTHREAD_CANCEL_ENABLE (default).
    [ThreadStatic]
    private static int _cancelState;

    internal static bool IsCancellationEnabled => _cancelState == 0;

    [SysAbiExport(
        Nid = "lZzFeSxPl08",
        ExportName = "pthread_setcancelstate",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int PosixPthreadSetcancelstate(CpuContext ctx)
    {
        var state = unchecked((int)ctx[CpuRegister.Rdi]);
        var oldStateAddress = ctx[CpuRegister.Rsi];
        if (state is not (0 or 1))
        {
            return PosixInvalidArgument;
        }

        var previous = _cancelState;
        if (oldStateAddress != 0 && !TryWriteUInt32(ctx, oldStateAddress, unchecked((uint)previous)))
        {
            return PosixBadAddress;
        }

        _cancelState = state;
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    [SysAbiExport(
        Nid = "cTDYxTUNPhM",
        ExportName = "pthread_condattr_getclock",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int PosixPthreadCondattrGetclock(CpuContext ctx)
        => PthreadCondattrGetValueCore(
            ctx,
            ctx[CpuRegister.Rdi],
            ctx[CpuRegister.Rsi],
            getClock: true);

    [SysAbiExport(
        Nid = "EjllaAqAPZo",
        ExportName = "pthread_condattr_setclock",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int PosixPthreadCondattrSetclock(CpuContext ctx)
        => PthreadCondattrSetValueCore(
            ctx,
            ctx[CpuRegister.Rdi],
            unchecked((int)ctx[CpuRegister.Rsi]),
            setClock: true);

    [SysAbiExport(
        Nid = "h0qUqSuOmC8",
        ExportName = "pthread_condattr_getpshared",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int PosixPthreadCondattrGetpshared(CpuContext ctx)
        => PthreadCondattrGetValueCore(
            ctx,
            ctx[CpuRegister.Rdi],
            ctx[CpuRegister.Rsi],
            getClock: false);

    [SysAbiExport(
        Nid = "3BpP850hBT4",
        ExportName = "pthread_condattr_setpshared",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int PosixPthreadCondattrSetpshared(CpuContext ctx)
        => PthreadCondattrSetValueCore(
            ctx,
            ctx[CpuRegister.Rdi],
            unchecked((int)ctx[CpuRegister.Rsi]),
            setClock: false);

    [SysAbiExport(
        Nid = "14bOACANTBo",
        ExportName = "scePthreadOnce",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int PthreadOnce(CpuContext ctx)
    {
        var onceAddress = ctx[CpuRegister.Rdi];
        var initRoutine = ctx[CpuRegister.Rsi];
        if (onceAddress == 0 || initRoutine == 0)
        {
            return SetReturn(ctx, OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT);
        }

        if (!TryReadInt32(ctx, onceAddress, out var onceValue))
        {
            return SetReturn(ctx, OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT);
        }

        if (onceValue == PthreadOnceDone)
        {
            return SetReturn(ctx, OrbisGen2Result.ORBIS_GEN2_OK);
        }

        var gate = GetPthreadOnceGate(onceAddress);
        var shouldCall = false;
        lock (gate)
        {
            if (!TryReadInt32(ctx, onceAddress, out onceValue))
            {
                return SetReturn(ctx, OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT);
            }

            while (onceValue == PthreadOnceInProgress)
            {
                Monitor.Wait(gate, TimeSpan.FromMilliseconds(1));
                if (!TryReadInt32(ctx, onceAddress, out onceValue))
                {
                    return SetReturn(ctx, OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT);
                }
            }

            if (onceValue != PthreadOnceDone)
            {
                if (!TryWriteInt32(ctx, onceAddress, PthreadOnceInProgress))
                {
                    return SetReturn(ctx, OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT);
                }

                shouldCall = true;
            }
        }

        if (shouldCall)
        {
            var scheduler = GuestThreadExecution.Scheduler;
            string? error = null;
            if (scheduler is null ||
                !scheduler.TryCallGuestFunction(ctx, initRoutine, 0, 0, 0, 0, "pthread_once", out error))
            {
                lock (gate)
                {
                    _ = TryWriteInt32(ctx, onceAddress, PthreadOnceUninitialized);
                    Monitor.PulseAll(gate);
                }

                TracePthreadOnce(onceAddress, initRoutine, "failed", error);
                return SetReturn(ctx, OrbisGen2Result.ORBIS_GEN2_ERROR_TRY_AGAIN);
            }

            lock (gate)
            {
                if (!TryWriteInt32(ctx, onceAddress, PthreadOnceDone))
                {
                    _ = TryWriteInt32(ctx, onceAddress, PthreadOnceUninitialized);
                    Monitor.PulseAll(gate);
                    return SetReturn(ctx, OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT);
                }

                Monitor.PulseAll(gate);
            }
        }

        TracePthreadOnce(onceAddress, initRoutine, shouldCall ? "call" : "done", null);
        return SetReturn(ctx, OrbisGen2Result.ORBIS_GEN2_OK);
    }

    /// <summary>
    /// The POSIX-named alias of <see cref="PthreadOnce"/>. libKernel exports the
    /// same routine under two NIDs, and shipped middleware links the plain name:
    /// DOOM's libcohtml, PlayFab and party modules all import this one rather
    /// than scePthreadOnce.
    /// </summary>
    [SysAbiExport(
        Nid = "Z4QosVuAsA0",
        ExportName = "pthread_once",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int PthreadOncePOSIX(CpuContext ctx) => PthreadOnce(ctx);

    /// <summary>
    /// The POSIX-named alias of <see cref="PthreadRename"/>, following the same
    /// two-NID pattern as <see cref="PthreadOncePOSIX"/>.
    /// </summary>
    [SysAbiExport(
        Nid = "9vyP6Z7bqzc",
        ExportName = "pthread_rename_np",
        Target = Generation.Gen4 | Generation.Gen5,
        LibraryName = "libKernel")]
    public static int PthreadRenameNpPOSIX(CpuContext ctx) => PthreadRename(ctx);

    private static int PthreadMutexInitCore(CpuContext ctx, ulong mutexAddress, ulong attrAddress)
    {
        if (mutexAddress == 0)
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        }

        var attr = ResolveMutexAttrState(ctx, attrAddress);
        var state = new PthreadMutexState
        {
            Type = attr.Type,
            Protocol = attr.Protocol,
        };

        if (!TryAllocateOpaqueObject(ctx, MutexObjectSize, out var handle))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }
        if (!InitializeMutexObject(ctx, handle, state))
        {
            FreeOpaqueObject(ctx, handle);
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        _mutexStates[mutexAddress] = state;
        _mutexStates[handle] = state;

        if (!KernelMemoryCompatExports.TryWriteUInt64Compat(ctx, mutexAddress, handle))
        {
            _mutexStates.TryRemove(mutexAddress, out _);
            _mutexStates.TryRemove(handle, out _);
            state.UnbindNativeWords();
            FreeOpaqueObject(ctx, handle);

            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    private static int PthreadMutexDestroyCore(CpuContext ctx, ulong mutexAddress)
    {
        if (mutexAddress == 0)
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        }

        var resolvedAddress = ResolveMutexHandle(ctx, mutexAddress);
        if (!_mutexStates.TryGetValue(resolvedAddress, out var state))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_NOT_FOUND;
        }

        lock (state.SyncRoot)
        {
            if (state.OwnerThreadId != 0 || state.RecursionCount != 0 || state.Waiters.Count != 0)
            {
                return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_BUSY;
            }

            var allocationAddress = ResolveMutexAllocationAddress(ctx, mutexAddress, resolvedAddress, state);
            _mutexStates.TryRemove(resolvedAddress, out _);
            if (resolvedAddress != mutexAddress)
            {
                _mutexStates.TryRemove(mutexAddress, out _);
            }
            if (allocationAddress != resolvedAddress)
            {
                _mutexStates.TryRemove(allocationAddress, out _);
            }

            _ = KernelMemoryCompatExports.TryWriteUInt64Compat(ctx, mutexAddress, 0);
            state.UnbindNativeWords();
            FreeOpaqueObject(ctx, allocationAddress);
        }

        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    private static int PthreadMutexLockCore(CpuContext ctx, ulong mutexAddress, bool tryOnly, long deadlineTimestamp = 0)
    {
        if (mutexAddress == 0)
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        }

        if (!TryResolveMutexState(ctx, mutexAddress, createIfZero: true, out var resolvedAddress, out var state))
        {
            TracePthreadFastPathBusy(tryOnly ? "trylock_missing" : "lock_missing", mutexAddress, resolvedAddress, null, KernelPthreadState.GetCurrentThreadHandle(), (int)OrbisGen2Result.ORBIS_GEN2_ERROR_NOT_FOUND);
            TracePthreadMutex(ctx, tryOnly ? "trylock" : "lock", mutexAddress, resolvedAddress, null, KernelPthreadState.GetCurrentThreadHandle(), (int)OrbisGen2Result.ORBIS_GEN2_ERROR_NOT_FOUND);
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_NOT_FOUND;
        }

        var currentThreadId = KernelPthreadState.GetCurrentThreadHandle();
        if (state.TryAcquireUncontended(currentThreadId, allowWaiterBarge: tryOnly))
        {
            TracePthreadMutex(ctx, tryOnly ? "trylock" : "lock", mutexAddress, resolvedAddress, state, currentThreadId, (int)OrbisGen2Result.ORBIS_GEN2_OK);
            return (int)OrbisGen2Result.ORBIS_GEN2_OK;
        }

        if (state.OwnerThreadId == currentThreadId &&
            (deadlineTimestamp == 0 || state.Type is MutexTypeRecursive or MutexTypeErrorCheck))
        {
            if (state.Type == MutexTypeRecursive)
            {
                state.IncrementRecursion();
                TracePthreadMutex(ctx, tryOnly ? "trylock" : "lock", mutexAddress, resolvedAddress, state, currentThreadId, (int)OrbisGen2Result.ORBIS_GEN2_OK);
                return (int)OrbisGen2Result.ORBIS_GEN2_OK;
            }

            if (!tryOnly && state.Type == MutexTypeAdaptiveNp &&
                IsGuestTrackedSelfLock(ctx, mutexAddress, currentThreadId))
            {
                TracePthreadFastPathBusy("lock_guest_self", mutexAddress, resolvedAddress, state, currentThreadId, (int)OrbisGen2Result.ORBIS_GEN2_ERROR_DEADLOCK);
                TracePthreadMutex(ctx, "lock", mutexAddress, resolvedAddress, state, currentThreadId, (int)OrbisGen2Result.ORBIS_GEN2_ERROR_DEADLOCK);
                return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_DEADLOCK;
            }

            if (state.Type == MutexTypeAdaptiveNp)
            {
                var adaptiveResult = tryOnly
                    ? (int)OrbisGen2Result.ORBIS_GEN2_ERROR_BUSY
                    : (int)OrbisGen2Result.ORBIS_GEN2_OK;
                TracePthreadMutex(ctx, tryOnly ? "trylock" : "lock-idempotent", mutexAddress, resolvedAddress, state, currentThreadId, adaptiveResult);
                return adaptiveResult;
            }

            if (state.Type == MutexTypeNormal)
            {
                if (tryOnly)
                {
                    TracePthreadMutex(ctx, "trylock", mutexAddress, resolvedAddress, state, currentThreadId, (int)OrbisGen2Result.ORBIS_GEN2_ERROR_BUSY);
                    return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_BUSY;
                }

                TracePthreadMutex(ctx, "lock", mutexAddress, resolvedAddress, state, currentThreadId, (int)OrbisGen2Result.ORBIS_GEN2_ERROR_DEADLOCK);
                return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_DEADLOCK;
            }

            // The guest re-entered a mutex it already owns. Errorcheck answers
            // EDEADLK/EAGAIN here, but the only way a guest reaches this point is by
            // treating the mutex as re-entrant, so honour the duplicate acquisition
            // as a recursive one (the same shape as the adaptive-NP workaround
            // below) and let the matching unlock release it. Answering an error
            // instead wedges a spin-on-trylock loop forever: the loop can never
            // observe a state in which it both owns the mutex and can acquire it.
            state.IncrementRecursion();
            TracePthreadMutex(ctx, tryOnly ? "trylock" : "lock", mutexAddress, resolvedAddress, state, currentThreadId, (int)OrbisGen2Result.ORBIS_GEN2_OK);
            return (int)OrbisGen2Result.ORBIS_GEN2_OK;
        }

        var canCooperativelyBlock = !tryOnly &&
            GuestThreadExecution.IsGuestThread &&
            GuestThreadExecution.TryGetCurrentImportCallFrame(out _);
        PthreadMutexWaiter? waiter = null;
        var acquiredWhileQueueing = false;
        lock (state.SyncRoot)
        {
            if (state.OwnerThreadId == currentThreadId &&
                (deadlineTimestamp == 0 || state.Type is MutexTypeRecursive or MutexTypeErrorCheck))
            {
                if (state.Type == MutexTypeRecursive)
                {
                    state.RecursionCount++;
                    TracePthreadMutex(ctx, tryOnly ? "trylock" : "lock", mutexAddress, resolvedAddress, state, currentThreadId, (int)OrbisGen2Result.ORBIS_GEN2_OK);
                    return (int)OrbisGen2Result.ORBIS_GEN2_OK;
                }

                if (!tryOnly && state.Type == MutexTypeAdaptiveNp &&
                    IsGuestTrackedSelfLock(ctx, mutexAddress, currentThreadId))
                {
                    TracePthreadFastPathBusy("lock_guest_self", mutexAddress, resolvedAddress, state, currentThreadId, (int)OrbisGen2Result.ORBIS_GEN2_ERROR_DEADLOCK);
                    TracePthreadMutex(ctx, "lock", mutexAddress, resolvedAddress, state, currentThreadId, (int)OrbisGen2Result.ORBIS_GEN2_ERROR_DEADLOCK);
                    return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_DEADLOCK;
                }

                if (state.Type == MutexTypeAdaptiveNp)
                {
                    if (tryOnly)
                    {
                        TracePthreadMutex(ctx, "trylock", mutexAddress, resolvedAddress, state, currentThreadId, (int)OrbisGen2Result.ORBIS_GEN2_ERROR_BUSY);
                        return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_BUSY;
                    }

                    // Gen5 runtime wrappers can layer an adaptive lock call over
                    // scePthreadMutexLock for one logical acquisition, followed by
                    // only one unlock. Keep the duplicate acquisition idempotent so
                    // the matching unlock fully releases the HLE mutex.
                    TracePthreadMutex(ctx, "lock-idempotent", mutexAddress, resolvedAddress, state, currentThreadId, (int)OrbisGen2Result.ORBIS_GEN2_OK);
                    return (int)OrbisGen2Result.ORBIS_GEN2_OK;
                }

                if (state.Type == MutexTypeNormal)
                {
                    if (tryOnly)
                    {
                        TracePthreadMutex(ctx, "trylock", mutexAddress, resolvedAddress, state, currentThreadId, (int)OrbisGen2Result.ORBIS_GEN2_ERROR_BUSY);
                        return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_BUSY;
                    }

                    TracePthreadMutex(ctx, "lock", mutexAddress, resolvedAddress, state, currentThreadId, (int)OrbisGen2Result.ORBIS_GEN2_ERROR_DEADLOCK);
                    return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_DEADLOCK;
                }
                else
                {
                    // See the matching comment on the uncontended path above: a
                    // guest that re-enters its own lock is using it as a recursive
                    // lock, so grant the duplicate acquisition rather than erroring.
                    state.RecursionCount++;
                    TracePthreadMutex(ctx, tryOnly ? "trylock" : "lock", mutexAddress, resolvedAddress, state, currentThreadId, (int)OrbisGen2Result.ORBIS_GEN2_OK);
                    return (int)OrbisGen2Result.ORBIS_GEN2_OK;
                }
            }

            // pthread_mutex_trylock succeeds whenever the mutex is not currently
            // held; unlike the blocking lock it does not queue behind waiters
            // (POSIX gives it no fairness obligation). Gating trylock on an empty
            // wait queue is wrong and, worse, lets a single stale/undrainable
            // waiter wedge a spin-on-trylock loop forever even though the mutex
            // is free (owner==0). The blocking lock still honours FIFO so real
            // blocked waiters are not starved by a barging locker.
            if (state.OwnerThreadId == 0 &&
                (tryOnly || state.Waiters.Count == 0) &&
                state.TryAcquireOwner(currentThreadId))
            {
                TracePthreadMutex(ctx, tryOnly ? "trylock" : "lock", mutexAddress, resolvedAddress, state, currentThreadId, (int)OrbisGen2Result.ORBIS_GEN2_OK);
                return (int)OrbisGen2Result.ORBIS_GEN2_OK;
            }

            if (tryOnly)
            {
                TracePthreadFastPathBusy("trylock", mutexAddress, resolvedAddress, state, currentThreadId, (int)OrbisGen2Result.ORBIS_GEN2_ERROR_BUSY);
                TracePthreadMutex(ctx, "trylock", mutexAddress, resolvedAddress, state, currentThreadId, (int)OrbisGen2Result.ORBIS_GEN2_ERROR_BUSY);
                return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_BUSY;
            }

            waiter = EnqueueMutexWaiterLocked(state, currentThreadId, canCooperativelyBlock);
            waiter.DeadlineTimestamp = deadlineTimestamp;
            acquiredWhileQueueing = TryGrantMutexWaiterLocked(state, waiter);
        }

        if (acquiredWhileQueueing)
        {
            waiter!.HostSignal?.Dispose();
            TracePthreadMutex(ctx, "lock", mutexAddress, resolvedAddress, state, currentThreadId, (int)OrbisGen2Result.ORBIS_GEN2_OK);
            return (int)OrbisGen2Result.ORBIS_GEN2_OK;
        }

        if (waiter!.TimedOut)
        {
            waiter.HostSignal?.Dispose();
            WakeFirstMutexWaiter(state);
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_TIMED_OUT;
        }

        if (canCooperativelyBlock && waiter is not null &&
            GuestThreadExecution.RequestCurrentThreadBlock(
                ctx,
                "pthread_mutex_lock",
                waiter.WakeKey,
                () => CompleteBlockedMutexLock(ctx, mutexAddress, resolvedAddress, state, waiter),
                () => TryGrantBlockedMutexLock(ctx, mutexAddress, resolvedAddress, state, waiter),
                deadlineTimestamp))
        {
            TracePthreadMutex(ctx, "lock-block", mutexAddress, resolvedAddress, state, currentThreadId, (int)OrbisGen2Result.ORBIS_GEN2_OK);
            return (int)OrbisGen2Result.ORBIS_GEN2_OK;
        }

        var hostResult = WaitForHostMutexLock(ctx, state, waiter!);
        TracePthreadMutex(ctx, "lock", mutexAddress, resolvedAddress, state, currentThreadId, hostResult);
        return hostResult;
    }

    private static int PthreadMutexUnlockCore(CpuContext ctx, ulong mutexAddress, bool requireOwner)
    {
        if (mutexAddress == 0)
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        }

        if (!TryResolveMutexState(ctx, mutexAddress, createIfZero: true, out var resolvedAddress, out var state))
        {
            TracePthreadMutex(ctx, "unlock", mutexAddress, resolvedAddress, null, KernelPthreadState.GetCurrentThreadHandle(), (int)OrbisGen2Result.ORBIS_GEN2_ERROR_NOT_FOUND);
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_NOT_FOUND;
        }

        var currentThreadId = KernelPthreadState.GetCurrentThreadHandle();
        if (state.OwnerThreadId == currentThreadId)
        {
            if (state.RecursionCount > 1)
            {
                state.DecrementRecursion();
                TracePthreadMutex(ctx, "unlock", mutexAddress, resolvedAddress, state, currentThreadId, (int)OrbisGen2Result.ORBIS_GEN2_OK);
                return (int)OrbisGen2Result.ORBIS_GEN2_OK;
            }

            if (state.TryReleaseUncontended(currentThreadId))
            {
                ProfileMutexHandoff(state, "Released", mutexAddress);
                if (state.QueuedWaiterCount != 0)
                {
                    WakeFirstMutexWaiter(state);
                }

                TracePthreadMutex(ctx, "unlock", mutexAddress, resolvedAddress, state, currentThreadId, (int)OrbisGen2Result.ORBIS_GEN2_OK);
                return (int)OrbisGen2Result.ORBIS_GEN2_OK;
            }
        }

        PthreadMutexWaiter? nextWaiter = null;
        lock (state.SyncRoot)
        {
            if (state.RecursionCount <= 0)
            {
                TracePthreadFastPathUnlock(ctx, mutexAddress, resolvedAddress, state, currentThreadId);
                TracePthreadMutex(ctx, "unlock", mutexAddress, resolvedAddress, state, currentThreadId, (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT);
                return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
            }

            if (requireOwner && state.OwnerThreadId != currentThreadId)
            {
                TracePthreadMutex(ctx, "unlock", mutexAddress, resolvedAddress, state, currentThreadId, (int)OrbisGen2Result.ORBIS_GEN2_ERROR_PERMISSION_DENIED);
                return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_PERMISSION_DENIED;
            }

            state.RecursionCount--;
            if (state.RecursionCount == 0)
            {
                state.OwnerThreadId = 0;
                ProfileMutexHandoff(state, "Released", mutexAddress);

                // Hand the mutex directly to the head waiter instead of only
                // waking it and relying on it to re-acquire. A woken waiter that
                // fails to self-grant (its wake races or is lost) would leave the
                // mutex "free with a queued waiter"; the fast-acquire path refuses
                // such a mutex (OwnerThreadId == 0 && Waiters.Count == 0), so every
                // later locker — including the game's main thread — then queues
                // behind a head that never advances and the process wedges.
                if (state.Waiters.First is { } headNode &&
                    TryGrantMutexWaiterLocked(state, headNode.Value))
                {
                    nextWaiter = headNode.Value;
                    if (!nextWaiter.Cooperative)
                    {
                        nextWaiter.HostSignal!.Set();
                    }
                }
            }
        }

        if (nextWaiter is { Cooperative: true })
        {
            WakeProfiledMutexWaiter(state, nextWaiter);
        }

        TracePthreadMutex(ctx, "unlock", mutexAddress, resolvedAddress, state, currentThreadId, (int)OrbisGen2Result.ORBIS_GEN2_OK);
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    private static int PthreadMutexattrInitCore(CpuContext ctx, ulong attrAddress)
    {
        if (attrAddress == 0)
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        }

        if (!TryAllocateOpaqueObject(ctx, MutexAttrObjectSize, out var handle))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        var initialState = new PthreadMutexAttrState(MutexTypeErrorCheck, 0);
        if (!WriteMutexAttrObject(ctx, handle, initialState))
        {
            FreeOpaqueObject(ctx, handle);
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        lock (_stateGate)
        {
            _mutexAttrStates[attrAddress] = initialState;
            _mutexAttrStates[handle] = initialState;
        }

        if (!KernelMemoryCompatExports.TryWriteUInt64Compat(ctx, attrAddress, handle))
        {
            lock (_stateGate)
            {
                _mutexAttrStates.Remove(attrAddress);
                _mutexAttrStates.Remove(handle);
            }
            FreeOpaqueObject(ctx, handle);

            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    private static int PthreadMutexattrDestroyCore(CpuContext ctx, ulong attrAddress)
    {
        if (attrAddress == 0)
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        }

        var resolvedAddress = ResolveMutexAttrHandle(ctx, attrAddress);
        var allocationAddress = resolvedAddress;
        lock (_stateGate)
        {
            if (KernelMemoryCompatExports.TryReadUInt64Compat(ctx, attrAddress, out var pointedHandle) &&
                pointedHandle != 0 &&
                _mutexAttrStates.ContainsKey(pointedHandle))
            {
                allocationAddress = pointedHandle;
            }

            _mutexAttrStates.Remove(resolvedAddress);
            if (resolvedAddress != attrAddress)
            {
                _mutexAttrStates.Remove(attrAddress);
            }
        }

        FreeOpaqueObject(ctx, allocationAddress);
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    private static int PthreadMutexattrSettypeCore(CpuContext ctx, ulong attrAddress, int type, bool posixErrors = false)
    {
        // The POSIX export reports errno values, the sce export the kernel's error codes.
        var invalidArgument = posixErrors ? PosixInvalidArgument : (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        if (attrAddress == 0)
        {
            return invalidArgument;
        }

        // FreeBSD libthr (and therefore Orbis) rejects types outside
        // [ERRORCHECK, ADAPTIVE_NP] with EINVAL and leaves the attribute untouched.
        // EA's mutex wrapper calls settype(RECURSIVE) then settype(0); normalising
        // 0 to ERRORCHECK silently turned its recursive mutexes into error-checking
        // ones, which then spun on trylock and returned DEADLOCK on re-entry.
        if (type is < MutexTypeErrorCheck or > MutexTypeAdaptiveNp)
        {
            if (_tracePthreads)
            {
                Console.Error.WriteLine(
                    $"[LOADER][TRACE] pthread_mutexattr_settype: attr=0x{attrAddress:X16} requested={type} rejected=EINVAL");
            }

            return invalidArgument;
        }

        var resolvedAddress = ResolveMutexAttrHandle(ctx, attrAddress);
        PthreadMutexAttrState updatedState;
        lock (_stateGate)
        {
            if (!_mutexAttrStates.TryGetValue(resolvedAddress, out var state))
            {
                state = new PthreadMutexAttrState(MutexTypeErrorCheck, 0);
            }

            updatedState = state with { Type = NormalizeMutexType(type) };
            _mutexAttrStates[resolvedAddress] = updatedState;
            if (resolvedAddress != attrAddress)
            {
                _mutexAttrStates[attrAddress] = updatedState;
            }
        }

        if (_tracePthreads)
        {
            Console.Error.WriteLine(
                $"[LOADER][TRACE] pthread_mutexattr_settype: attr=0x{attrAddress:X16} requested={type} normalized={updatedState.Type}");
        }

        return WriteMutexAttrObject(ctx, resolvedAddress, updatedState)
            ? (int)OrbisGen2Result.ORBIS_GEN2_OK
            : (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
    }

    private static int PthreadMutexattrSetprotocolCore(CpuContext ctx, ulong attrAddress, int protocol)
    {
        if (attrAddress == 0)
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        }

        var resolvedAddress = ResolveMutexAttrHandle(ctx, attrAddress);
        PthreadMutexAttrState updatedState;
        lock (_stateGate)
        {
            if (!_mutexAttrStates.TryGetValue(resolvedAddress, out var state))
            {
                state = new PthreadMutexAttrState(MutexTypeErrorCheck, 0);
            }

            updatedState = state with { Protocol = protocol };
            _mutexAttrStates[resolvedAddress] = updatedState;
            if (resolvedAddress != attrAddress)
            {
                _mutexAttrStates[attrAddress] = updatedState;
            }
        }

        return WriteMutexAttrObject(ctx, resolvedAddress, updatedState)
            ? (int)OrbisGen2Result.ORBIS_GEN2_OK
            : (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
    }

    private static int PthreadCondattrInitCore(CpuContext ctx, ulong attrAddress, bool posixErrors)
    {
        if (attrAddress == 0)
        {
            return CondAttrInvalidArgument(posixErrors);
        }

        if (!TryAllocateOpaqueObject(ctx, CondAttrObjectSize, out var handle))
        {
            return posixErrors
                ? PosixOutOfMemory
                : (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        var initialState = new PthreadCondAttrState(ClockRealtime, PthreadProcessPrivate);
        if (!WriteCondAttrObject(ctx, handle, initialState))
        {
            FreeOpaqueObject(ctx, handle);
            return posixErrors
                ? PosixBadAddress
                : (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        lock (_stateGate)
        {
            _condAttrStates[attrAddress] = initialState;
            _condAttrStates[handle] = initialState;
        }

        if (!KernelMemoryCompatExports.TryWriteUInt64Compat(ctx, attrAddress, handle))
        {
            lock (_stateGate)
            {
                _condAttrStates.Remove(attrAddress);
                _condAttrStates.Remove(handle);
            }

            FreeOpaqueObject(ctx, handle);
            return posixErrors
                ? PosixBadAddress
                : (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    private static int PthreadCondattrDestroyCore(CpuContext ctx, ulong attrAddress, bool posixErrors)
    {
        if (!TryResolveCondAttrState(ctx, attrAddress, out var resolvedAddress, out _))
        {
            return CondAttrInvalidArgument(posixErrors);
        }

        lock (_stateGate)
        {
            _condAttrStates.Remove(resolvedAddress);
            if (resolvedAddress != attrAddress)
            {
                _condAttrStates.Remove(attrAddress);
            }
        }

        FreeOpaqueObject(ctx, resolvedAddress);
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    private static int PthreadCondattrGetValueCore(
        CpuContext ctx,
        ulong attrAddress,
        ulong valueAddress,
        bool getClock)
    {
        if (valueAddress == 0 ||
            !TryResolveCondAttrState(ctx, attrAddress, out _, out var state))
        {
            return PosixInvalidArgument;
        }

        var value = getClock ? state.ClockId : state.ProcessShared;
        return TryWriteUInt32(ctx, valueAddress, unchecked((uint)value))
            ? (int)OrbisGen2Result.ORBIS_GEN2_OK
            : PosixBadAddress;
    }

    private static int PthreadCondattrSetValueCore(
        CpuContext ctx,
        ulong attrAddress,
        int value,
        bool setClock)
    {
        if ((setClock && value is not ClockRealtime and not ClockMonotonic) ||
            (!setClock && value is not PthreadProcessPrivate and not PthreadProcessShared) ||
            !TryResolveCondAttrState(ctx, attrAddress, out var resolvedAddress, out var state))
        {
            return PosixInvalidArgument;
        }

        var updatedState = setClock
            ? state with { ClockId = value }
            : state with { ProcessShared = value };
        lock (_stateGate)
        {
            _condAttrStates[resolvedAddress] = updatedState;
            if (resolvedAddress != attrAddress)
            {
                _condAttrStates[attrAddress] = updatedState;
            }
        }

        return WriteCondAttrObject(ctx, resolvedAddress, updatedState)
            ? (int)OrbisGen2Result.ORBIS_GEN2_OK
            : PosixBadAddress;
    }

    private static bool TryResolveCondAttrState(
        CpuContext ctx,
        ulong attrAddress,
        out ulong resolvedAddress,
        out PthreadCondAttrState state)
    {
        resolvedAddress = 0;
        state = default;
        if (attrAddress == 0)
        {
            return false;
        }

        if (KernelMemoryCompatExports.TryReadUInt64Compat(ctx, attrAddress, out var pointedHandle) &&
            pointedHandle != 0)
        {
            lock (_stateGate)
            {
                if (_condAttrStates.TryGetValue(pointedHandle, out state))
                {
                    resolvedAddress = pointedHandle;
                    return true;
                }
            }
        }

        lock (_stateGate)
        {
            if (_condAttrStates.TryGetValue(attrAddress, out state))
            {
                resolvedAddress = attrAddress;
                return true;
            }
        }

        return false;
    }

    private static int CondAttrInvalidArgument(bool posixErrors) =>
        posixErrors
            ? PosixInvalidArgument
            : (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;

    private static ulong ResolveMutexHandle(CpuContext ctx, ulong mutexAddress)
    {
        if (mutexAddress == 0)
        {
            return 0;
        }

        var hasPointedHandle =
            KernelMemoryCompatExports.TryReadUInt64Compat(ctx, mutexAddress, out var pointedHandle) &&
            pointedHandle != 0 &&
            pointedHandle != mutexAddress;

        if (_mutexStates.TryGetValue(mutexAddress, out var cachedState))
        {
            return hasPointedHandle &&
                   _mutexStates.TryGetValue(pointedHandle, out var pointedState) &&
                   !ReferenceEquals(pointedState, cachedState)
                ? pointedHandle
                : mutexAddress;
        }

        if (hasPointedHandle && _mutexStates.ContainsKey(pointedHandle))
        {
            return pointedHandle;
        }

        return mutexAddress;
    }

    private static ulong ResolveMutexAllocationAddress(
        CpuContext ctx,
        ulong mutexAddress,
        ulong resolvedAddress,
        PthreadMutexState state)
    {
        if (KernelMemoryCompatExports.TryReadUInt64Compat(ctx, mutexAddress, out var pointedHandle) &&
            pointedHandle != 0 &&
            _mutexStates.TryGetValue(pointedHandle, out var pointedState) &&
            ReferenceEquals(pointedState, state))
        {
            return pointedHandle;
        }

        return resolvedAddress;
    }

    private static bool TryResolveMutexState(CpuContext ctx, ulong mutexAddress, bool createIfZero, out ulong resolvedAddress, [NotNullWhen(true)] out PthreadMutexState? state)
    {
        resolvedAddress = 0;
        state = null;
        if (mutexAddress == 0)
        {
            return false;
        }

        var hasPointedHandle = KernelMemoryCompatExports.TryReadUInt64Compat(ctx, mutexAddress, out var pointedHandle);

        if (_mutexStates.TryGetValue(mutexAddress, out state))
        {
            // `mutexAddress` is often the address of the guest's ScePthreadMutex
            // variable rather than the handle itself, and that storage is
            // reusable — a stack frame recycles the slot, or the guest assigns a
            // different mutex to it. The slot therefore outranks anything cached
            // under its address: keeping the stale entry would resolve a release
            // onto the wrong mutex, leave the real one owned forever and wedge
            // every waiter on it (Demon's Souls' Scream audio engine did exactly
            // this and spun on scePthreadMutexTrylock).
            if (hasPointedHandle &&
                pointedHandle != 0 &&
                pointedHandle != mutexAddress &&
                _mutexStates.TryGetValue(pointedHandle, out var pointedState) &&
                !ReferenceEquals(pointedState, state))
            {
                _mutexStates[mutexAddress] = pointedState;
                resolvedAddress = pointedHandle;
                state = pointedState;
                return true;
            }

            resolvedAddress = mutexAddress;
            return true;
        }

        if (!hasPointedHandle)
        {
            return false;
        }

        if (pointedHandle == StaticAdaptiveMutexInitializer)
        {
            return CreateImplicitMutexState(ctx, mutexAddress, MutexTypeAdaptiveNp, out resolvedAddress, out state);
        }

        if (pointedHandle != 0 && pointedHandle != mutexAddress && _mutexStates.TryGetValue(pointedHandle, out state))
        {
            _mutexStates[mutexAddress] = state;
            resolvedAddress = pointedHandle;
            return true;
        }

        if (pointedHandle != 0)
        {
            resolvedAddress = pointedHandle;
            return false;
        }

        if (!createIfZero)
        {
            resolvedAddress = mutexAddress;
            return false;
        }

        return CreateImplicitMutexState(ctx, mutexAddress, MutexTypeErrorCheck, out resolvedAddress, out state);
    }

    private static ulong ResolveMutexAttrHandle(CpuContext ctx, ulong attrAddress)
    {
        if (attrAddress == 0)
        {
            return 0;
        }

        if (KernelMemoryCompatExports.TryReadUInt64Compat(ctx, attrAddress, out var pointedHandle) && pointedHandle != 0)
        {
            lock (_stateGate)
            {
                if (_mutexAttrStates.ContainsKey(pointedHandle))
                {
                    return pointedHandle;
                }
            }
        }

        lock (_stateGate)
        {
            if (_mutexAttrStates.ContainsKey(attrAddress))
            {
                return attrAddress;
            }
        }

        return attrAddress;
    }

    private static PthreadMutexAttrState ResolveMutexAttrState(CpuContext ctx, ulong attrAddress)
    {
        if (attrAddress == 0)
        {
            return new PthreadMutexAttrState(MutexTypeErrorCheck, 0);
        }

        var resolvedAddress = ResolveMutexAttrHandle(ctx, attrAddress);
        lock (_stateGate)
        {
            return _mutexAttrStates.TryGetValue(resolvedAddress, out var state)
                ? state
                : new PthreadMutexAttrState(MutexTypeErrorCheck, 0);
        }
    }

    private static ulong ResolveCondHandle(CpuContext ctx, ulong condAddress)
    {
        if (condAddress == 0)
        {
            return 0;
        }

        lock (_stateGate)
        {
            if (_condStates.ContainsKey(condAddress))
            {
                return condAddress;
            }
        }

        if (KernelMemoryCompatExports.TryReadUInt64Compat(ctx, condAddress, out var pointedHandle) && pointedHandle != 0)
        {
            lock (_stateGate)
            {
                if (_condStates.ContainsKey(pointedHandle))
                {
                    return pointedHandle;
                }
            }
        }

        return condAddress;
    }

    private static bool TryResolveCondState(CpuContext? ctx, ulong condAddress, bool createIfZero, out ulong resolvedAddress, [NotNullWhen(true)] out PthreadCondState? state)
    {
        resolvedAddress = 0;
        state = null;
        if (condAddress == 0)
        {
            return false;
        }

        lock (_stateGate)
        {
            if (_condStates.TryGetValue(condAddress, out state))
            {
                resolvedAddress = condAddress;
                return true;
            }
        }

        if (ctx is null || !KernelMemoryCompatExports.TryReadUInt64Compat(ctx, condAddress, out var pointedHandle))
        {
            return false;
        }

        if (pointedHandle != 0)
        {
            lock (_stateGate)
            {
                if (_condStates.TryGetValue(pointedHandle, out state))
                {
                    _condStates[condAddress] = state;
                    resolvedAddress = pointedHandle;
                    return true;
                }
            }

            resolvedAddress = pointedHandle;
            return false;
        }

        if (!createIfZero)
        {
            resolvedAddress = condAddress;
            return false;
        }

        var createdState = new PthreadCondState();
        if (!TryAllocateOpaqueObject(ctx, CondObjectSize, out var handle))
        {
            return false;
        }

        lock (_stateGate)
        {
            _condStates[condAddress] = createdState;
            _condStates[handle] = createdState;
        }

        if (!KernelMemoryCompatExports.TryWriteUInt64Compat(ctx, condAddress, handle))
        {
            lock (_stateGate)
            {
                _condStates.Remove(condAddress);
                _condStates.Remove(handle);
            }
            FreeOpaqueObject(ctx, handle);

            return false;
        }

        resolvedAddress = handle;
        state = createdState;
        return true;
    }

    private static bool TryAllocateOpaqueObject(CpuContext ctx, int size, out ulong address)
    {
        address = 0;
        if (ctx.Memory is not IGuestMemoryAllocator allocator ||
            !allocator.TryAllocateGuestMemory((ulong)size, alignment: 0x10, out address))
        {
            return false;
        }

        _opaqueAllocations[address] = 0;

        Span<byte> initialData = stackalloc byte[size];
        initialData.Clear();
        if (ctx.Memory.TryWrite(address, initialData))
        {
            return true;
        }

        FreeOpaqueObject(ctx, address);
        address = 0;
        return false;
    }

    private static void FreeOpaqueObject(CpuContext ctx, ulong address)
    {
        if (address != 0 &&
            _opaqueAllocations.TryRemove(address, out _) &&
            ctx.Memory is IGuestMemoryAllocator allocator)
        {
            _ = allocator.TryFreeGuestMemory(address);
        }
    }

    private static bool InitializeMutexObject(CpuContext ctx, ulong address, PthreadMutexState state)
    {
        if (!TryWriteUInt32(ctx, address + 0x20, unchecked((uint)state.Type)) ||
            !TryWriteUInt32(ctx, address + 0x3C, unchecked((uint)state.Protocol)))
        {
            return false;
        }

        if (HostAddressableMemory.Is(ctx.Memory))
        {
            state.BindNativeWords(address);
        }

        return true;
    }

    private static bool WriteMutexAttrObject(CpuContext ctx, ulong address, PthreadMutexAttrState state) =>
        TryWriteUInt32(ctx, address, unchecked((uint)state.Type)) &&
        TryWriteUInt32(ctx, address + 4, unchecked((uint)state.Protocol));

    private static bool WriteCondAttrObject(CpuContext ctx, ulong address, PthreadCondAttrState state) =>
        TryWriteUInt32(ctx, address, unchecked((uint)state.ClockId)) &&
        TryWriteUInt32(ctx, address + 4, unchecked((uint)state.ProcessShared));

    private static bool TryWriteUInt32(CpuContext ctx, ulong address, uint value)
    {
        Span<byte> bytes = stackalloc byte[sizeof(uint)];
        BitConverter.TryWriteBytes(bytes, value);
        return ctx.Memory.TryWrite(address, bytes);
    }

    private static int PthreadCondInitCore(
        CpuContext ctx,
        ulong condAddress,
        ulong attrAddress,
        bool posixErrors)
    {
        if (condAddress == 0)
        {
            return posixErrors
                ? PosixInvalidArgument
                : (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        }

        var attrState = new PthreadCondAttrState(ClockRealtime, PthreadProcessPrivate);
        if (attrAddress != 0 &&
            !TryResolveCondAttrState(ctx, attrAddress, out _, out attrState))
        {
            return posixErrors
                ? PosixInvalidArgument
                : (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        }

        if (!TryAllocateOpaqueObject(ctx, CondObjectSize, out var handle))
        {
            return posixErrors
                ? PosixOutOfMemory
                : (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        lock (_stateGate)
        {
            var state = new PthreadCondState
            {
                ClockId = attrState.ClockId,
                ProcessShared = attrState.ProcessShared,
            };
            _condStates[condAddress] = state;
            _condStates[handle] = state;
        }

        if (!KernelMemoryCompatExports.TryWriteUInt64Compat(ctx, condAddress, handle))
        {
            lock (_stateGate)
            {
                _condStates.Remove(condAddress);
                _condStates.Remove(handle);
            }
            FreeOpaqueObject(ctx, handle);

            return posixErrors
                ? PosixBadAddress
                : (int)OrbisGen2Result.ORBIS_GEN2_ERROR_MEMORY_FAULT;
        }

        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    private static int ResolveCondClockId(CpuContext ctx, ulong condAddress)
    {
        var resolvedAddress = ResolveCondHandle(ctx, condAddress);
        lock (_stateGate)
        {
            return _condStates.TryGetValue(resolvedAddress, out var state)
                ? state.ClockId
                : ClockRealtime;
        }
    }

    private static int PthreadCondDestroyCore(CpuContext ctx, ulong condAddress)
    {
        if (condAddress == 0)
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        }

        var resolvedAddress = ResolveCondHandle(ctx, condAddress);
        var allocationAddress = resolvedAddress;
        lock (_stateGate)
        {
            if (!_condStates.TryGetValue(resolvedAddress, out var state))
            {
                return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_NOT_FOUND;
            }

            lock (state.SyncRoot)
            {
                if (state.WaiterQueue.Count != 0)
                {
                    return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_BUSY;
                }
            }

            if (KernelMemoryCompatExports.TryReadUInt64Compat(ctx, condAddress, out var pointedHandle) &&
                pointedHandle != 0 &&
                _condStates.TryGetValue(pointedHandle, out var pointedState) &&
                ReferenceEquals(pointedState, state))
            {
                allocationAddress = pointedHandle;
            }

            _condStates.Remove(resolvedAddress);
            if (resolvedAddress != condAddress)
            {
                _condStates.Remove(condAddress);
            }
            if (allocationAddress != resolvedAddress)
            {
                _condStates.Remove(allocationAddress);
            }
        }

        _ = KernelMemoryCompatExports.TryWriteUInt64Compat(ctx, condAddress, 0);
        FreeOpaqueObject(ctx, allocationAddress);
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    private static int PthreadCondWaitCore(
        CpuContext ctx,
        ulong condAddress,
        ulong mutexAddress,
        bool timed,
        uint timeoutUsec = 0,
        bool posixErrors = false,
        KernelWaitDeadline? absoluteDeadline = null)
    {
        if (condAddress == 0 || mutexAddress == 0)
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        }

        if (!TryResolveCondState(ctx, condAddress, createIfZero: true, out _, out var state))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_NOT_FOUND;
        }

        if (!TryResolveMutexState(ctx, mutexAddress, createIfZero: true, out _, out var mutexState))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_NOT_FOUND;
        }

        var currentThreadId = KernelPthreadState.GetCurrentThreadHandle();
        var savedRecursionCount = 1;
        lock (mutexState.SyncRoot)
        {
            if (mutexState.OwnerThreadId == 0 && mutexState.RecursionCount == 0)
            {
                // The guest holds the mutex through a path our host-side tracking
                // never observed — most commonly libkernel's uncontended userspace
                // fast-path, which locks the mutex word directly without an HLE
                // call. Real pthread_cond_wait requires the caller to own the
                // mutex and does not verify it for normal mutexes, so returning
                // EPERM here is wrong: it spins the guest and, worse, leaves the
                // mutex held (the unlock below is skipped), wedging every thread
                // that later blocks on pthread_mutex_lock. Adopt ownership so the
                // unlock/wait/re-lock cycle is balanced and releases the mutex.
                _ = mutexState.TryAcquireOwner(currentThreadId);
            }

            if (mutexState.OwnerThreadId != currentThreadId || mutexState.RecursionCount < 1)
            {
                return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_PERMISSION_DENIED;
            }

            // FreeBSD libthr _mutex_cv_unlock: a recursive mutex held N times is
            // fully released for the wait and re-acquired with N on wake.
            savedRecursionCount = mutexState.RecursionCount;
        }

        var cooperative = GuestThreadExecution.IsGuestThread &&
            GuestThreadExecution.TryGetCurrentImportCallFrame(out _);
        var waiter = new PthreadCondWaiter(state, condAddress, mutexAddress)
        {
            ThreadId = currentThreadId,
            MutexState = mutexState,
            Cooperative = cooperative,
            PosixErrors = posixErrors,
            Deadline = absoluteDeadline ?? (timed ? KernelWaitDeadline.AfterMicroseconds(timeoutUsec, out _) : default),
            SavedRecursionCount = savedRecursionCount,
            WakeKey = cooperative
                ? $"pthread_cond_waiter:{Interlocked.Increment(ref _nextSynchronizationWaiterId)}"
                : string.Empty,
        };

        lock (state.SyncRoot)
        {
            waiter.Node = state.WaiterQueue.AddLast(waiter);
            state.Waiters++;
            TracePthreadCond("wait-enter", condAddress, mutexAddress, state, timed, (int)OrbisGen2Result.ORBIS_GEN2_OK);

            if (savedRecursionCount > 1)
            {
                lock (mutexState.SyncRoot)
                {
                    if (mutexState.OwnerThreadId == currentThreadId)
                    {
                        mutexState.RecursionCount = 1;
                    }
                }
            }

            var unlockResult = PthreadMutexUnlockCore(ctx, mutexAddress, requireOwner: true);
            if (unlockResult != (int)OrbisGen2Result.ORBIS_GEN2_OK)
            {
                if (savedRecursionCount > 1)
                {
                    lock (mutexState.SyncRoot)
                    {
                        if (mutexState.OwnerThreadId == currentThreadId)
                        {
                            mutexState.RecursionCount = savedRecursionCount;
                        }
                    }
                }

                RemoveCondWaiterLocked(state, waiter);
                TracePthreadCond("wait-unlock-fail", condAddress, mutexAddress, state, timed, unlockResult);
                return unlockResult;
            }

            if (cooperative && timed)
            {
                waiter.TimeoutTimer = GuestTimerThread.Shared.Schedule(
                    (long)timeoutUsec * 1000L,
                    waiter.OnTimeout);
            }
        }

        if (cooperative &&
            GuestThreadExecution.RequestCurrentThreadBlock(
                ctx,
                timed ? "pthread_cond_timedwait" : "pthread_cond_wait",
                waiter.WakeKey,
                waiter))
        {
            TracePthreadCond("wait-block", condAddress, mutexAddress, state, timed, (int)OrbisGen2Result.ORBIS_GEN2_OK);
            return (int)OrbisGen2Result.ORBIS_GEN2_OK;
        }

        // Non-guest callers have no resumable CPU continuation. Park only
        // those host-side compatibility callers, preserving the same FIFO
        // mutex reacquisition rules as cooperative guest waiters.
        var deadline = timed
            ? GuestThreadExecution.ComputeDeadlineTimestamp(GetCondWaitTimeout(timeoutUsec))
            : long.MaxValue;
        while (true)
        {
            var completed = false;
            lock (state.SyncRoot)
            {
                if (waiter.CompletionState != 0)
                {
                    break;
                }

                var waitDuration = TimeSpan.FromMilliseconds(10);
                if (timed)
                {
                    var remaining = GetRemainingTimeout(deadline, waiter);
                    if (remaining <= TimeSpan.Zero)
                    {
                        CompleteCondWaiterLocked(state, waiter, timedOut: true);
                        break;
                    }

                    if (remaining < waitDuration)
                    {
                        waitDuration = remaining;
                    }
                }

                _ = Monitor.Wait(state.SyncRoot, waitDuration);
                if (waiter.CompletionState == 0 &&
                    timed &&
                    GetRemainingTimeout(deadline, waiter) <= TimeSpan.Zero)
                {
                    CompleteCondWaiterLocked(state, waiter, timedOut: true);
                }

                completed = waiter.CompletionState != 0;
            }

            if (completed)
            {
                break;
            }

            if (GuestThreadExecution.Scheduler?.HasPendingGuestExceptionForCurrentThread() == true)
            {
                lock (state.SyncRoot)
                {
                    _ = CompleteCondWaiterLocked(state, waiter, timedOut: false);
                }
            }
        }

        if (waiter.MutexWaiter is null)
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        }

        _ = WaitForHostMutexLock(ctx, mutexState, waiter.MutexWaiter);
        var waitResult = waiter.CompletionState == 2
            ? CondTimedOutResult(waiter)
            : (int)OrbisGen2Result.ORBIS_GEN2_OK;
        TracePthreadCond(waiter.CompletionState == 2 ? "wait-exit-timeout" : "wait-exit", condAddress, mutexAddress, state, timed, waitResult);
        return waitResult;
    }

    private static int PthreadCondSignalCore(CpuContext ctx, ulong condAddress, bool broadcast)
    {
        if (condAddress == 0)
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        }

        if (!TryResolveCondState(ctx, condAddress, createIfZero: true, out _, out var state))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_NOT_FOUND;
        }

        List<PthreadCondWaiter>? completedWaiters = null;
        lock (state.SyncRoot)
        {
            state.SignalEpoch++;
            for (var node = state.WaiterQueue.First; node is not null;)
            {
                var next = node.Next;
                var waiter = node.Value;
                if (waiter.CompletionState == 0 && CompleteCondWaiterLocked(state, waiter, timedOut: false))
                {
                    (completedWaiters ??= new List<PthreadCondWaiter>()).Add(waiter);
                    if (!broadcast)
                    {
                        break;
                    }
                }

                node = next;
            }

            TracePthreadCond(broadcast ? "broadcast" : "signal", condAddress, mutexAddress: 0, state, timed: false, (int)OrbisGen2Result.ORBIS_GEN2_OK);
        }

        if (completedWaiters is not null)
        {
            foreach (var waiter in completedWaiters)
            {
                WakeCooperativeWaiter(waiter);
            }
        }

        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    private static int PthreadCondSignalToCore(CpuContext ctx, ulong condAddress, ulong threadId)
    {
        if (threadId == 0)
        {
            return PthreadCondSignalCore(ctx, condAddress, broadcast: false);
        }

        if (condAddress == 0)
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_INVALID_ARGUMENT;
        }

        if (!TryResolveCondState(ctx, condAddress, createIfZero: true, out _, out var state))
        {
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_NOT_FOUND;
        }

        PthreadCondWaiter? completedWaiter = null;
        lock (state.SyncRoot)
        {
            state.SignalEpoch++;
            for (var node = state.WaiterQueue.First; node is not null; node = node.Next)
            {
                var waiter = node.Value;
                if (waiter.ThreadId != threadId ||
                    waiter.CompletionState != 0 ||
                    !CompleteCondWaiterLocked(state, waiter, timedOut: false))
                {
                    continue;
                }

                completedWaiter = waiter;
                break;
            }

            TracePthreadCond("signalto", condAddress, mutexAddress: 0, state, timed: false,
                completedWaiter is null ? 1 : (int)OrbisGen2Result.ORBIS_GEN2_OK);
        }

        if (completedWaiter is null)
        {
            // Matches pthread_cond_signalto_np: a valid target that is not
            // currently waiting on this condition returns EPERM (1), which
            // the Orbis wrapper maps to its kernel error form.
            return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_PERMISSION_DENIED;
        }

        WakeCooperativeWaiter(completedWaiter);
        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
    }

    private static PthreadMutexWaiter EnqueueMutexWaiterLocked(
        PthreadMutexState state,
        ulong threadId,
        bool cooperative,
        string? wakeKey = null)
    {
        // A guest thread can have at most one pending acquisition on a mutex —
        // it is either running or blocked on exactly one wait. If a waiter for
        // this thread is still queued when it comes back for a fresh
        // acquisition, that entry is a stale leftover the thread abandoned
        // (most often a cond_timedwait timeout whose re-acquire hand-off was
        // lost). Stale entries clog the FIFO head with waiters no thread is
        // blocked on, so the unlock hand-off wakes a dead wake-key and the
        // mutex wedges permanently (observed deadlocking Hades: several
        // re-acquire waiters from one thread piled ahead of a live locker).
        // Prune any prior entry for this thread before enqueueing the new one.
        if (threadId != 0)
        {
            for (var node = state.Waiters.First; node is not null;)
            {
                var next = node.Next;
                if (node.Value.ThreadId == threadId)
                {
                    state.Waiters.Remove(node);
                    state.WaiterRemovedLocked();
                    node.Value.Node = null;
                }

                node = next;
            }
        }

        var waiter = new PthreadMutexWaiter
        {
            ThreadId = threadId,
            Cooperative = cooperative,
            WakeKey = cooperative
                ? wakeKey ?? $"pthread_mutex_waiter:{Interlocked.Increment(ref _nextSynchronizationWaiterId)}"
                : string.Empty,
            HostSignal = cooperative ? null : new ManualResetEventSlim(initialState: false),
        };
        waiter.Node = state.Waiters.AddLast(waiter);
        state.WaiterAddedLocked();
        ProfileMutexHandoff(state, "Queued", waiter: waiter);
        return waiter;
    }

    [Conditional("DEBUG")]
    private static void RunSynchronizationSelfChecks()
    {
        var mutex = new PthreadMutexState();
        PthreadMutexWaiter first;
        PthreadMutexWaiter second;
        lock (mutex.SyncRoot)
        {
            first = EnqueueMutexWaiterLocked(mutex, 0x101, cooperative: false);
            second = EnqueueMutexWaiterLocked(mutex, 0x202, cooperative: false);
            Debug.Assert(!TryGrantMutexWaiterLocked(mutex, second), "A mutex waiter bypassed FIFO order.");
            Debug.Assert(TryGrantMutexWaiterLocked(mutex, first), "The FIFO mutex head was not granted.");
            Debug.Assert(mutex.OwnerThreadId == first.ThreadId && mutex.RecursionCount == 1, "Mutex ownership was not transferred atomically.");
            mutex.OwnerThreadId = 0;
            mutex.RecursionCount = 0;
            Debug.Assert(TryGrantMutexWaiterLocked(mutex, second), "The second mutex waiter was not granted after release.");
        }

        var cond = new PthreadCondState();
        var condMutex = new PthreadMutexState();
        var condWaiter = new PthreadCondWaiter(cond, 0, 0)
        {
            ThreadId = 0x303,
            MutexState = condMutex,
            WakeKey = string.Empty,
            Cooperative = false,
        };
        lock (cond.SyncRoot)
        {
            condWaiter.Node = cond.WaiterQueue.AddLast(condWaiter);
            cond.Waiters++;
            Debug.Assert(CompleteCondWaiterLocked(cond, condWaiter, timedOut: false), "A condition waiter was not completed.");
            Debug.Assert(cond.WaiterQueue.Count == 0 && cond.Waiters == 0 && condWaiter.MutexWaiter is not null, "Condition completion did not atomically queue mutex reacquisition.");
        }
    }

    private static bool TryGrantMutexWaiterLocked(PthreadMutexState state, PthreadMutexWaiter waiter)
    {
        if (Volatile.Read(ref waiter.Granted) != 0)
        {
            return true;
        }

        if (waiter.TimedOut)
            return false;
        if (waiter.DeadlineTimestamp != 0 && Stopwatch.GetTimestamp() >= waiter.DeadlineTimestamp)
        {
            if (waiter.Node is not null)
            {
                state.Waiters.Remove(waiter.Node);
                state.WaiterRemovedLocked();
                waiter.Node = null;
            }
            waiter.TimedOut = true;
            return false;
        }

        if (state.OwnerThreadId != 0 ||
            waiter.Node is null ||
            !ReferenceEquals(state.Waiters.First, waiter.Node))
        {
            return false;
        }

        if (!state.TryAcquireOwner(waiter.ThreadId))
        {
            return false;
        }

        if (waiter.RestoreRecursion > 1)
        {
            state.RecursionCount = waiter.RestoreRecursion;
        }

        state.Waiters.Remove(waiter.Node);
        state.WaiterRemovedLocked();
        waiter.Node = null;
        Volatile.Write(ref waiter.Granted, 1);
        ProfileMutexHandoff(state, "Granted", waiter: waiter);
        return true;
    }

    private static void WakeFirstMutexWaiter(PthreadMutexState state)
    {
        PthreadMutexWaiter? nextWaiter;
        lock (state.SyncRoot)
        {
            if (state.OwnerThreadId != 0)
            {
                return;
            }

            nextWaiter = state.Waiters.First?.Value;
            if (nextWaiter is { Cooperative: false })
            {
                nextWaiter.HostSignal!.Set();
            }
        }

        if (nextWaiter is { Cooperative: true })
        {
            WakeProfiledMutexWaiter(state, nextWaiter);
        }
    }

    private static void WakeProfiledMutexWaiter(PthreadMutexState state, PthreadMutexWaiter waiter)
    {
        ProfileMutexHandoff(state, "WakeStarted", waiter: waiter);
        var wakeCount = GuestThreadExecution.Scheduler?.WakeBlockedThreads(waiter.WakeKey, 1) ?? 0;
        ProfileMutexHandoff(state, "WakeFinished", waiter: waiter, result: wakeCount);
    }

    private static void ProfileMutexHandoff(PthreadMutexState state, string stage, ulong address = 0,
        PthreadMutexWaiter? waiter = null, int result = 0)
    {
        if (!MutexHandoffProfile.Enabled) return;
        MutexHandoffProfile.Record(state.ProfileIdentity, stage, address, state.OwnerThreadId,
            waiter?.ThreadId ?? 0, waiter?.WakeKey ?? "none", state.QueuedWaiterCount, result);
    }

    private static int WaitForHostMutexLock(CpuContext ctx, PthreadMutexState state, PthreadMutexWaiter waiter)
    {
        ManualResetEventSlim? hostSignal = null;
        try
        {
            while (true)
            {
                lock (state.SyncRoot)
                {
                    if (waiter.HostSignal is null)
                    {
                        waiter.Cooperative = false;
                        waiter.HostSignal = new ManualResetEventSlim(initialState: false);
                    }

                    hostSignal = waiter.HostSignal;
                    if (TryGrantMutexWaiterLocked(state, waiter))
                    {
                        return (int)OrbisGen2Result.ORBIS_GEN2_OK;
                    }

                    if (waiter.TimedOut)
                        return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_TIMED_OUT;

                    hostSignal.Reset();
                }

                var timeout = waiter.DeadlineTimestamp == 0 ? 10 :
                    Math.Clamp((waiter.DeadlineTimestamp - Stopwatch.GetTimestamp()) * 1000.0 / Stopwatch.Frequency, 0, 10);
                if (!hostSignal.Wait(TimeSpan.FromMilliseconds(timeout)))
                {
                    // Deliver the exception outside the mutex lock, then resume the wait.
                    GuestThreadExecution.Scheduler?.DeliverPendingGuestExceptionIfReady(ctx);
                }
            }
        }
        finally
        {
            hostSignal?.Dispose();
            if (waiter.TimedOut)
                WakeFirstMutexWaiter(state);
        }
    }

    private static bool TryGrantBlockedMutexLock(
        CpuContext ctx,
        ulong mutexAddress,
        ulong resolvedAddress,
        PthreadMutexState state,
        PthreadMutexWaiter waiter)
    {
        var granted = false;
        lock (state.SyncRoot)
        {
            granted = TryGrantMutexWaiterLocked(state, waiter);
        }

        TracePthreadMutex(
            ctx,
            granted ? "lock-reserve" : "lock-reserve-busy",
            mutexAddress,
            resolvedAddress,
            state,
            waiter.ThreadId,
            granted ? (int)OrbisGen2Result.ORBIS_GEN2_OK : (int)OrbisGen2Result.ORBIS_GEN2_ERROR_BUSY);
        if (waiter.TimedOut)
            WakeFirstMutexWaiter(state);
        return granted || waiter.TimedOut;
    }

    private static int CompleteBlockedMutexLock(
        CpuContext ctx,
        ulong mutexAddress,
        ulong resolvedAddress,
        PthreadMutexState state,
        PthreadMutexWaiter waiter)
    {
        var currentThreadId = KernelPthreadState.GetCurrentThreadHandle();
        if (waiter.DeadlineTimestamp != 0 && Volatile.Read(ref waiter.Granted) == 0)
        {
            lock (state.SyncRoot)
                TryGrantMutexWaiterLocked(state, waiter);
            if (waiter.TimedOut)
            {
                WakeFirstMutexWaiter(state);
                return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_TIMED_OUT;
            }
        }
        if (Volatile.Read(ref waiter.Granted) == 1)
        {
            TracePthreadMutex(ctx, "lock-resume", mutexAddress, resolvedAddress, state, currentThreadId, (int)OrbisGen2Result.ORBIS_GEN2_OK);
            return (int)OrbisGen2Result.ORBIS_GEN2_OK;
        }

        TracePthreadMutex(ctx, "lock-resume-ungranted", mutexAddress, resolvedAddress, state, currentThreadId, (int)OrbisGen2Result.ORBIS_GEN2_ERROR_BUSY);
        return (int)OrbisGen2Result.ORBIS_GEN2_ERROR_BUSY;
    }

    private static bool IsGuestTrackedSelfLock(CpuContext ctx, ulong mutexAddress, ulong currentThreadId) =>
        KernelMemoryCompatExports.TryReadUInt64Compat(ctx, mutexAddress + 8, out var guestOwner) &&
        guestOwner == currentThreadId;

    private static bool CompleteCondWaiterLocked(
        PthreadCondState state,
        PthreadCondWaiter waiter,
        bool timedOut)
    {
        if (waiter.CompletionState != 0)
        {
            return false;
        }

        RemoveCondWaiterLocked(state, waiter);
        waiter.CompletionState = timedOut ? 2 : 1;
        // Keep the disarmed timer until resume or abandonment so teardown can drain an in-flight callback.
        waiter.TimeoutTimer?.Change(-1);

        lock (waiter.MutexState.SyncRoot)
        {
            waiter.MutexWaiter = EnqueueMutexWaiterLocked(
                waiter.MutexState,
                waiter.ThreadId,
                waiter.Cooperative,
                waiter.WakeKey);
            waiter.MutexWaiter.RestoreRecursion = waiter.SavedRecursionCount;
        }

        Monitor.PulseAll(state.SyncRoot);
        return true;
    }

    private static void TimeoutCondWaiter(PthreadCondState state, PthreadCondWaiter waiter)
    {
        lock (state.SyncRoot)
        {
            if (waiter.CompletionState != 0 || waiter.TimeoutTimer is null)
                return;

            var generation = GuestClockHold.Generation;
            var remaining = waiter.Deadline.OverlappedHoldAt(generation) ? waiter.Deadline.RemainingMicroseconds() : 0;
            if (remaining > 0)
            {
                if ((generation & 1) != 0)
                    waiter.ParkTimeoutLocked(generation);
                else
                    waiter.TimeoutTimer.Change(remaining * 1000L);
                return;
            }
            CompleteCondWaiterLocked(state, waiter, timedOut: true);
        }
        WakeCooperativeWaiter(waiter);
    }

    private static void AbandonCondWaiter(PthreadCondState state, PthreadCondWaiter waiter)
    {
        GuestTimer? timer;
        PthreadMutexWaiter? acquisition;
        var mutex = waiter.MutexState;
        lock (state.SyncRoot)
        {
            RemoveCondWaiterLocked(state, waiter);
            timer = waiter.TimeoutTimer;
            waiter.TimeoutTimer = null;
            // A signal or timeout may already have queued or granted reacquisition.
            acquisition = waiter.MutexWaiter;
            if (acquisition is not null)
            {
                lock (mutex.SyncRoot)
                {
                    if (acquisition.Node is { } node)
                    {
                        mutex.Waiters.Remove(node);
                        mutex.WaiterRemovedLocked();
                        acquisition.Node = null;
                    }
                    else if (acquisition.Granted != 0)
                    {
                        if (mutex.OwnerThreadId == waiter.ThreadId)
                        {
                            mutex.RecursionCount = 0;
                            mutex.OwnerThreadId = 0;
                        }
                        Volatile.Write(ref acquisition.Granted, 0);
                    }
                    waiter.MutexWaiter = null;
                }
            }
        }

        timer?.CancelAndWait();
        if (acquisition is not null)
            WakeFirstMutexWaiter(mutex);
    }

    private static void RemoveCondWaiterLocked(PthreadCondState state, PthreadCondWaiter waiter)
    {
        if (waiter.Node is not null)
        {
            waiter.UnparkTimeoutLocked();
            state.WaiterQueue.Remove(waiter.Node);
            waiter.Node = null;
            state.Waiters = Math.Max(0, state.Waiters - 1);
        }
    }

    private static bool TryGrantCondWaiterMutex(PthreadCondWaiter waiter)
    {
        var mutexWaiter = waiter.MutexWaiter;
        if (waiter.CompletionState == 0 || mutexWaiter is null)
        {
            return false;
        }

        lock (waiter.MutexState.SyncRoot)
        {
            return TryGrantMutexWaiterLocked(waiter.MutexState, mutexWaiter);
        }
    }

    private static int CompleteBlockedCondWait(
        ulong condAddress,
        ulong mutexAddress,
        PthreadCondState state,
        PthreadCondWaiter waiter)
    {
        waiter.TimeoutTimer?.Cancel();
        waiter.TimeoutTimer = null;
        var result = waiter.MutexWaiter is not null &&
            Volatile.Read(ref waiter.MutexWaiter.Granted) == 1
                ? (waiter.CompletionState == 2
                    ? CondTimedOutResult(waiter)
                    : (int)OrbisGen2Result.ORBIS_GEN2_OK)
                : (int)OrbisGen2Result.ORBIS_GEN2_ERROR_BUSY;
        TracePthreadCond(
            waiter.CompletionState == 2 ? "wait-resume-timeout" : "wait-resume",
            condAddress,
            mutexAddress,
            state,
            waiter.CompletionState == 2,
            result);
        return result;
    }

    private static int CondTimedOutResult(PthreadCondWaiter waiter) =>
        waiter.PosixErrors
            ? 60 // ETIMEDOUT on Orbis/FreeBSD; pthread APIs return errno directly.
            : (int)OrbisGen2Result.ORBIS_GEN2_ERROR_TIMED_OUT;

    private static void WakeCooperativeWaiter(PthreadCondWaiter waiter)
    {
        if (waiter.Cooperative)
        {
            _ = GuestThreadExecution.Scheduler?.WakeBlockedThreads(waiter.WakeKey, 1);
        }
    }

    private static TimeSpan GetCondWaitTimeout(uint timeoutUsec)
    {
        if (timeoutUsec == 0)
        {
            return TimeSpan.Zero;
        }

        return TimeSpan.FromTicks((long)timeoutUsec * 10L);
    }

    private static TimeSpan GetRemainingTimeout(long deadlineTimestamp, PthreadCondWaiter waiter)
    {
        var ticks = Math.Max(0, deadlineTimestamp - Stopwatch.GetTimestamp());
        var remaining = TimeSpan.FromSeconds(ticks / (double)Stopwatch.Frequency);
        return remaining > TimeSpan.Zero
            ? remaining
            : TimeSpan.FromMilliseconds((waiter.Deadline.RemainingAfterHostTimeout() + 999L) / 1000);
    }

    private static int NormalizeMutexType(int type)
    {
        return type switch
        {
            0 => MutexTypeErrorCheck,
            1 => MutexTypeErrorCheck,
            2 => MutexTypeRecursive,
            3 => MutexTypeNormal,
            4 => MutexTypeAdaptiveNp,
            _ => MutexTypeErrorCheck,
        };
    }

    private static object GetPthreadOnceGate(ulong onceAddress)
    {
        lock (_stateGate)
        {
            if (!_onceGates.TryGetValue(onceAddress, out var gate))
            {
                gate = new object();
                _onceGates[onceAddress] = gate;
            }

            return gate;
        }
    }

    private static int SetReturn(CpuContext ctx, OrbisGen2Result result)
    {
        ctx[CpuRegister.Rax] = unchecked((ulong)(int)result);
        return (int)result;
    }

    private static bool TryReadInt32(CpuContext ctx, ulong address, out int value)
    {
        Span<byte> bytes = stackalloc byte[sizeof(int)];
        if (!ctx.Memory.TryRead(address, bytes))
        {
            value = 0;
            return false;
        }

        value = BinaryPrimitives.ReadInt32LittleEndian(bytes);
        return true;
    }

    private static bool TryWriteInt32(CpuContext ctx, ulong address, int value)
    {
        Span<byte> bytes = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, value);
        return ctx.Memory.TryWrite(address, bytes);
    }

    private static bool CreateImplicitMutexState(CpuContext ctx, ulong mutexAddress, int type, out ulong resolvedAddress, [NotNullWhen(true)] out PthreadMutexState? state)
    {
        var createdState = new PthreadMutexState
        {
            Type = type,
        };

        if (!TryAllocateOpaqueObject(ctx, MutexObjectSize, out var handle))
        {
            resolvedAddress = 0;
            state = null;
            return false;
        }
        if (!InitializeMutexObject(ctx, handle, createdState))
        {
            FreeOpaqueObject(ctx, handle);
            resolvedAddress = 0;
            state = null;
            return false;
        }

        lock (_stateGate)
        {
            if (_mutexStates.TryGetValue(mutexAddress, out state))
            {
                createdState.UnbindNativeWords();
                FreeOpaqueObject(ctx, handle);
                resolvedAddress = mutexAddress;
                return true;
            }

            if (_mutexStates.TryGetValue(handle, out state))
            {
                createdState.UnbindNativeWords();
                FreeOpaqueObject(ctx, handle);
                resolvedAddress = handle;
                return true;
            }

            _mutexStates[mutexAddress] = createdState;
            _mutexStates[handle] = createdState;
        }

        if (!KernelMemoryCompatExports.TryWriteUInt64Compat(ctx, mutexAddress, handle))
        {
            _mutexStates.TryRemove(mutexAddress, out _);
            _mutexStates.TryRemove(handle, out _);
            createdState.UnbindNativeWords();
            FreeOpaqueObject(ctx, handle);

            resolvedAddress = 0;
            state = null;
            return false;
        }

        resolvedAddress = handle;
        state = createdState;
        return true;
    }

    private static void TracePthreadSelf(CpuContext ctx, ulong currentThreadHandle)
    {
        if (!ShouldTracePthread())
        {
            return;
        }

        var currentThreadId = KernelPthreadState.GetCurrentThreadUniqueId();
        Console.Error.WriteLine(
            $"[LOADER][TRACE] pthread_self: stale_rdi=0x{ctx[CpuRegister.Rdi]:X16} thread=0x{currentThreadHandle:X16} tid=0x{currentThreadId:X16}");
    }

    private static void TracePthreadOnce(ulong onceAddress, ulong initRoutine, string operation, string? error)
    {
        if (!ShouldTracePthread())
        {
            return;
        }

        var suffix = string.IsNullOrWhiteSpace(error) ? string.Empty : $" error={error}";
        Console.Error.WriteLine(
            $"[LOADER][TRACE] pthread_once_{operation}: once=0x{onceAddress:X16} init=0x{initRoutine:X16}{suffix}");
    }

    private static void TracePthreadMutex(CpuContext ctx, string operation, ulong mutexAddress, ulong resolvedAddress, PthreadMutexState? state, ulong currentThreadId, int result)
    {
        if (MutexHandoffProfile.Enabled)
            MutexHandoffProfile.Record(state?.ProfileIdentity ?? 0, operation, mutexAddress,
                state?.OwnerThreadId ?? 0, currentThreadId, waiting: state?.QueuedWaiterCount ?? 0, result: result);
        if (!ShouldTracePthreadMutex(mutexAddress, resolvedAddress))
        {
            return;
        }

        _ = KernelMemoryCompatExports.TryReadUInt64Compat(ctx, mutexAddress, out var guestWord0);
        _ = KernelMemoryCompatExports.TryReadUInt64Compat(ctx, mutexAddress + 8, out var guestWord1);
        Console.Error.WriteLine(
            $"[LOADER][TRACE] pthread_{operation}: mutex=0x{mutexAddress:X16} resolved=0x{resolvedAddress:X16} " +
            $"guest[0]=0x{guestWord0:X16} guest[8]=0x{guestWord1:X16} " +
            $"current=0x{currentThreadId:X16} owner=0x{(state?.OwnerThreadId ?? 0):X16} " +
            $"recursion={(state?.RecursionCount ?? 0)} type={(state?.Type ?? 0)} result=0x{unchecked((uint)result):X8}");
    }

    private static void TracePthreadFastPathUnlock(
        CpuContext ctx,
        ulong mutexAddress,
        ulong resolvedAddress,
        PthreadMutexState state,
        ulong currentThreadId)
    {
        if (!_tracePthreadFastPath || Interlocked.Increment(ref _pthreadFastPathTraceWritten) > 16)
        {
            return;
        }

        Span<byte> objectBytes = stackalloc byte[0x50];
        if (!ctx.Memory.TryRead(resolvedAddress, objectBytes))
        {
            Console.Error.WriteLine(
                $"[LOADER][TRACE] pthread_fastpath_unlock: mutex=0x{mutexAddress:X16} resolved=0x{resolvedAddress:X16} read=failed");
            return;
        }

        Span<ulong> words = stackalloc ulong[10];
        for (var index = 0; index < words.Length; index++)
        {
            words[index] = BinaryPrimitives.ReadUInt64LittleEndian(objectBytes.Slice(index * sizeof(ulong), sizeof(ulong)));
        }

        Console.Error.WriteLine(
            $"[LOADER][TRACE] pthread_fastpath_unlock: mutex=0x{mutexAddress:X16} resolved=0x{resolvedAddress:X16} " +
            $"current=0x{currentThreadId:X16} owner=0x{state.OwnerThreadId:X16} recursion={state.RecursionCount} " +
            $"q00=0x{words[0]:X16} q08=0x{words[1]:X16} q10=0x{words[2]:X16} q18=0x{words[3]:X16} " +
            $"q20=0x{words[4]:X16} q28=0x{words[5]:X16} q30=0x{words[6]:X16} q38=0x{words[7]:X16} " +
            $"q40=0x{words[8]:X16} q48=0x{words[9]:X16}");
    }

    private static void TracePthreadFastPathBusy(
        string operation,
        ulong mutexAddress,
        ulong resolvedAddress,
        PthreadMutexState? state,
        ulong currentThreadId,
        int result)
    {
        if (!_tracePthreadFastPath || !_pthreadFastPathBusyTraced.TryAdd(mutexAddress, 0))
        {
            return;
        }

        Console.Error.WriteLine(
            $"[LOADER][TRACE] pthread_fastpath_{operation}: mutex=0x{mutexAddress:X16} resolved=0x{resolvedAddress:X16} " +
            $"current=0x{currentThreadId:X16} owner=0x{(state?.OwnerThreadId ?? 0):X16} " +
            $"recursion={(state?.RecursionCount ?? 0)} type={(state?.Type ?? 0)} " +
            $"waiters={(state?.QueuedWaiterCount ?? 0)} result=0x{unchecked((uint)result):X8}");
    }

    private static void TracePthreadCond(string operation, ulong condAddress, ulong mutexAddress, PthreadCondState? state, bool timed, int result)
    {
        if (!_tracePthreadConds)
        {
            return;
        }

        Console.Error.WriteLine(
            $"[LOADER][TRACE] pthread_cond_{operation}: cond=0x{condAddress:X16} mutex=0x{mutexAddress:X16} " +
            $"waiters={(state?.Waiters ?? 0)} epoch=0x{(state?.SignalEpoch ?? 0):X} timed={timed} result=0x{unchecked((uint)result):X8}");
    }

    private static bool ShouldTracePthread()
    {
        return _tracePthreads;
    }

    private static bool ShouldTracePthreadMutex(ulong mutexAddress, ulong resolvedAddress)
    {
        if (_tracePthreadMutexFilter is null || _tracePthreadMutexFilter.Count == 0)
        {
            return _tracePthreads;
        }

        return _tracePthreadMutexFilter.Contains(mutexAddress) ||
            _tracePthreadMutexFilter.Contains(resolvedAddress);
    }

    private static HashSet<ulong>? ParseTraceAddressFilter(string? filter)
    {
        if (string.IsNullOrWhiteSpace(filter))
        {
            return null;
        }

        var addresses = new HashSet<ulong>();
        foreach (var token in filter.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var normalized = token.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                ? token[2..]
                : token;
            normalized = normalized.TrimStart('0');

            if (ulong.TryParse(
                    normalized.Length == 0 ? "0" : normalized,
                    System.Globalization.NumberStyles.HexNumber,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out var address))
            {
                addresses.Add(address);
            }
        }

        return addresses.Count == 0 ? null : addresses;
    }
}
