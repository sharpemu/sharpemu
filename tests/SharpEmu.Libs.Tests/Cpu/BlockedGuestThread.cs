// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections;
using System.Reflection;
using SharpEmu.Core.Cpu.Native;
using SharpEmu.HLE;

namespace SharpEmu.Libs.Tests.Cpu;

internal static class BlockedGuestThread
{
    internal static Func<int> AttachBlockedWaiter(this DirectExecutionBackend backend, ulong handle,
        IGuestThreadBlockWaiter waiter, long deadline, string? wakeKey = null)
    {
        var backendType = typeof(DirectExecutionBackend);
        var threadType = backendType.GetNestedType("GuestThreadState", BindingFlags.NonPublic)!;
        var thread = Activator.CreateInstance(threadType)!;
        var state = threadType.GetProperty("State")!;
        state.SetValue(thread, Enum.Parse(state.PropertyType, "Blocked"));
        var threads = (IDictionary)backendType.GetField("_guestThreads", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(backend)!;
        threadType.GetProperty("ThreadHandle")!.SetValue(thread, handle);
        threads.Add(handle, thread);
        var continuation = new GuestCpuContinuation { Rip = 0x10000, Rsp = 0x20000 };
        backendType.GetMethod("RegisterBlockedGuestThreadContinuation", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(backend, [handle, continuation, wakeKey ?? string.Empty, waiter, deadline]);
        return backendType.GetMethod("WakeExpiredBlockedGuestThreads", BindingFlags.NonPublic | BindingFlags.Instance)!
            .CreateDelegate<Func<int>>(backend);
    }
}
