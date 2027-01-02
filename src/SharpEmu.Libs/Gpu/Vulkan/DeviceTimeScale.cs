// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Scheduling;

namespace SharpEmu.Libs.Gpu.Vulkan;

internal sealed class DeviceTimeScale
{
    internal const int LineCount = 3;
    private const int RateBits = 32;
    private const int SecondsUntilRestart = 4;

    internal readonly record struct Line(ulong Start, ulong Value, ulong Rate);

    private readonly Line[] _lines = new Line[LineCount];
    private readonly ulong _rate;
    private readonly ulong _second;
    private ulong _calibrated;
    private bool _known;

    internal DeviceTimeScale(double referenceTicks, int unusedBits)
    {
        UnusedBits = unusedBits;
        _rate = (ulong)Math.Round(referenceTicks * (1UL << RateBits));
        _second = (ulong)(EndOfPipe.ReferenceClockFrequency / referenceTicks);
    }

    internal int UnusedBits { get; }

    internal ReadOnlySpan<Line> Lines => _lines;

    internal void Calibrate(ulong device, ulong reference)
    {
        var age = Steps(device, _calibrated);
        _calibrated = device;
        if (!_known || age < 0 || (ulong)age > SecondsUntilRestart * _second)
        {
            _known = true;
            Array.Fill(_lines, new Line(device, reference, _rate));
            return;
        }

        if (Steps(_lines[0].Start, device) > 0) (_lines[0], _lines[1]) = (_lines[1], _lines[2]);
        var lead = _second / 2;
        var start = device + lead;
        var measured = reference + Scale(lead, _rate);
        var value = Math.Max(Convert(start), measured);
        var reached = measured + Scale(_second, _rate);
        var rate = reached > value ? (ulong)(((UInt128)(reached - value) << RateBits) / _second) : 0;
        (_lines[2], _lines[1], _lines[0]) = (_lines[1], _lines[0], new Line(start, value, Math.Max(rate, _rate / 2)));
    }

    internal ulong Convert(ulong device)
    {
        foreach (ref readonly var line in _lines.AsSpan(0, LineCount - 1))
            if (Steps(device, line.Start) is >= 0 and var steps) return line.Value + Scale((ulong)steps, line.Rate);
        ref readonly var oldest = ref _lines[LineCount - 1];
        var distance = Steps(device, oldest.Start);
        return distance >= 0 ? oldest.Value + Scale((ulong)distance, oldest.Rate) : oldest.Value - Scale((ulong)-distance, oldest.Rate);
    }

    private long Steps(ulong device, ulong start) => (long)((device - start) << UnusedBits) >> UnusedBits;

    private static ulong Scale(ulong steps, ulong rate) => (ulong)(((UInt128)steps * rate) >> RateBits);
}
