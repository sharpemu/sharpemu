// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.Libs.Gpu.Images;

// Admits at most a total number of log lines, and a few per key: a repeatedly refreshed image logs each reason a few times.
internal sealed class GuestUploadLogLimiter(int totalLimit, int perKeyLimit)
{
    private readonly Dictionary<ulong, int> _counts = new();
    private readonly object _gate = new();
    private int _admitted;

    internal int Admitted => _admitted;

    // True while the line may be written; the line that reaches the total limit is the last one.
    internal bool TryAdmit(ulong key)
    {
        lock (_gate)
        {
            if (_admitted >= totalLimit) return false;
            _counts.TryGetValue(key, out var count);
            if (count >= perKeyLimit) return false;
            _counts[key] = count + 1;
            _admitted++;
            return true;
        }
    }

    internal bool Exhausted => Volatile.Read(ref _admitted) >= totalLimit;

    internal static ulong Key(ulong address, ulong size, uint format, uint width, uint height, int reason)
    {
        var hash = 14695981039346656037UL;
        foreach (var part in stackalloc ulong[] { address, size, format, width, height, (ulong)reason })
        {
            hash = (hash ^ part) * 1099511628211UL;
            hash ^= hash >> 29;
        }

        return hash;
    }
}
