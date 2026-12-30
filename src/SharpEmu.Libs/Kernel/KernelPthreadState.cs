// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Threading;
using SharpEmu.HLE;
using SharpEmu.HLE.Host;

namespace SharpEmu.Libs.Kernel;

internal static class KernelPthreadState
{
    private const ulong ThreadObjectSize = 0x1000;
    private const ulong ThreadObjectBlockSize = 0x400_0000;
    private const ulong ThreadObjectRangeStart = 0x1_0000_0000;
    private const ulong ThreadObjectRangeEnd = 0x8_0000_0000;

    private static readonly ConcurrentDictionary<ulong, ThreadIdentity> Threads = new();
    private static readonly object ThreadObjectGate = new();
    private static ulong _threadObjectBlock = ReserveThreadObjectBlock();
    private static ulong _threadObjectBlockUsed;
    private static long _nextUniqueThreadId = 1;

    [ThreadStatic]
    private static ulong _currentThreadHandle;

    [ThreadStatic]
    private static ulong _currentThreadUniqueId;

    internal readonly record struct ThreadIdentity(ulong UniqueId, string Name);

    internal static ulong GetCurrentThreadHandle()
    {
        var guestThreadHandle = GuestThreadExecution.CurrentGuestThreadHandle;
        // Prefer the bound guest handle even when it is not yet in Threads.
        // Falling through to a synthetic ThreadStatic handle while a guest
        // thread is bound causes mutex owner mismatches (unlock PERM → hang).
        if (guestThreadHandle != 0)
        {
            EnsureGuestThreadIdentity(guestThreadHandle);
            return guestThreadHandle;
        }

        EnsureCurrentThreadRegistered();
        return _currentThreadHandle;
    }

    internal static ulong GetCurrentThreadUniqueId()
    {
        var guestThreadHandle = GuestThreadExecution.CurrentGuestThreadHandle;
        if (guestThreadHandle != 0)
        {
            var uniqueId = EnsureGuestThreadIdentity(guestThreadHandle).UniqueId;
            GuestFastPath.PublishThreadUniqueId(guestThreadHandle, uniqueId);
            return uniqueId;
        }

        EnsureCurrentThreadRegistered();
        GuestFastPath.PublishThreadUniqueId(_currentThreadHandle, _currentThreadUniqueId);
        return _currentThreadUniqueId;
    }

    internal static string DescribeThreadHandle(ulong threadHandle)
    {
        if (threadHandle == 0)
        {
            return "none";
        }

        return TryGetThreadIdentity(threadHandle, out var identity)
            ? $"0x{threadHandle:X16}('{identity.Name}')"
            : $"0x{threadHandle:X16}";
    }

    internal static ulong CreateThreadHandle(string name)
    {
        var uniqueId = unchecked((ulong)Interlocked.Increment(ref _nextUniqueThreadId));
        return AllocateThreadHandle(uniqueId, name);
    }

    internal static bool TryGetThreadIdentity(ulong threadHandle, out ThreadIdentity identity)
    {
        return Threads.TryGetValue(threadHandle, out identity);
    }

    internal static ulong KnownThreadUniqueId(ulong threadHandle) =>
        Threads.TryGetValue(threadHandle, out var identity) ? identity.UniqueId : 0;

    internal static bool TryGetCurrentThreadIdentity(
        out ulong threadHandle,
        out ThreadIdentity identity)
    {
        threadHandle = GuestThreadExecution.CurrentGuestThreadHandle;
        if (threadHandle != 0 && TryGetThreadIdentity(threadHandle, out identity))
        {
            return true;
        }

        threadHandle = _currentThreadHandle;
        if (threadHandle != 0 && TryGetThreadIdentity(threadHandle, out identity))
        {
            return true;
        }

        identity = default;
        return false;
    }

    private static ThreadIdentity EnsureGuestThreadIdentity(ulong guestThreadHandle)
    {
        if (Threads.TryGetValue(guestThreadHandle, out var existing))
        {
            return existing;
        }

        var uniqueId = unchecked((ulong)Interlocked.Increment(ref _nextUniqueThreadId));
        var identity = new ThreadIdentity(uniqueId, $"Guest-0x{guestThreadHandle:X}");
        return Threads.GetOrAdd(guestThreadHandle, identity);
    }

    private static void EnsureCurrentThreadRegistered()
    {
        if (_currentThreadHandle != 0)
        {
            return;
        }

        var uniqueId = unchecked((ulong)Interlocked.Increment(ref _nextUniqueThreadId));
        var name = $"Thread-{uniqueId:X}";
        _currentThreadHandle = AllocateThreadHandle(uniqueId, name);
        _currentThreadUniqueId = uniqueId;

        // Let the native pthread_getspecific stub answer on host threads the
        // guest scheduler does not own, using the very handle this method just
        // made authoritative for them.
        GuestFastPath.BindHostThread(_currentThreadHandle, _currentThreadUniqueId);
    }

    private static ulong AllocateThreadHandle(ulong uniqueId, string name)
    {
        var handle = AllocateThreadObject();
        // A pthread starts with its kernel thread id, which titles read through the pthread_t.
        Marshal.WriteInt64(unchecked((nint)handle), unchecked((long)uniqueId));

        Threads[handle] = new ThreadIdentity(uniqueId, string.IsNullOrWhiteSpace(name) ? $"Thread-{uniqueId:X}" : name);

        return handle;
    }

    private static ulong AllocateThreadObject()
    {
        lock (ThreadObjectGate)
        {
            if (_threadObjectBlock == 0 || _threadObjectBlockUsed == ThreadObjectBlockSize)
            {
                _threadObjectBlock = ReserveThreadObjectBlock();
                _threadObjectBlockUsed = 0;
            }

            var address = _threadObjectBlock + _threadObjectBlockUsed;
            if (_threadObjectBlock == 0 ||
                !HostPlatform.Current.Memory.Commit(address, ThreadObjectSize, HostPageProtection.ReadWrite))
            {
                throw new OutOfMemoryException(
                    $"No host memory is available for thread objects between 0x{ThreadObjectRangeStart:X} and 0x{ThreadObjectRangeEnd:X}.");
            }

            _threadObjectBlockUsed += ThreadObjectSize;
            return address;
        }
    }

    private static ulong ReserveThreadObjectBlock()
    {
        var memory = HostPlatform.Current.Memory;
        for (var address = ThreadObjectRangeEnd - ThreadObjectBlockSize;
             address >= ThreadObjectRangeStart;
             address -= ThreadObjectBlockSize)
        {
            var reserved = memory.Reserve(address, ThreadObjectBlockSize, HostPageProtection.ReadWrite);
            if (reserved == address)
            {
                return address;
            }

            if (reserved != 0)
            {
                memory.Free(reserved);
            }
        }

        return 0;
    }
}
