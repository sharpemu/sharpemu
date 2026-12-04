// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE;

namespace SharpEmu.Libs.SystemUi;

internal static class GuestExecutionPause
{
    private static readonly ManualResetEventSlim Running = new(initialState: true);
    private static int _engaged;

    internal static bool IsEngaged => Volatile.Read(ref _engaged) != 0;

    internal static void Engage()
    {
        Running.Reset();
        Volatile.Write(ref _engaged, 1);
    }

    internal static void Release()
    {
        Volatile.Write(ref _engaged, 0);
        Running.Set();
    }

    internal static void WaitWhileEngaged()
    {
        while (IsEngaged && !HostSessionControl.IsShutdownRequested)
        {
            Running.Wait(50);
        }
    }
}
