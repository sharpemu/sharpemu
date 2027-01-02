// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections.Concurrent;

namespace SharpEmu.Libs.Gpu.Images;

internal static class GrownTargets
{
    private static readonly ConcurrentDictionary<ulong, ulong> Sources = new();

    public static void Note(ulong chainAddress, ulong sourceAddress) => Sources[chainAddress] = sourceAddress;

    public static bool TryTake(ulong chainAddress, out ulong sourceAddress)
    {
        sourceAddress = 0;
        return !Sources.IsEmpty && Sources.TryRemove(chainAddress, out sourceAddress);
    }

    public static void Reset() => Sources.Clear();
}
