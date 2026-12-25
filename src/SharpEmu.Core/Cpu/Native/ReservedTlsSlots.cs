// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections.Concurrent;
using SharpEmu.HLE.Host;

namespace SharpEmu.Core.Cpu.Native;

public static class ReservedTlsSlots
{
    private const int EmulatorSlotCount = 6;

    private static readonly ConcurrentQueue<uint> _slots = new();

    public static void Reserve()
    {
        while (OperatingSystem.IsWindows() && _slots.Count < EmulatorSlotCount)
        {
            _slots.Enqueue(HostPlatform.Current.Threading.AllocateTlsSlot());
        }
    }

    internal static uint Take() =>
        _slots.TryDequeue(out var slot) ? slot : HostPlatform.Current.Threading.AllocateTlsSlot();
}
