// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.Diagnostics;
using SharpEmu.ShaderCompiler.Evaluation;

namespace SharpEmu.Libs.Gpu.Images;

internal static class FormattedWriteExact
{
    [Flags]
    internal enum Features
    {
        None = 0,
        Extents = 1,
        ConsumeFill = 2,
        ClearFilledImages = 16,
    }

    private const Features All = Features.Extents | Features.ConsumeFill | Features.ClearFilledImages;
    private const int ReportedPublishers = 4;

    private static readonly string? Setting = Environment.GetEnvironmentVariable("SHARPEMU_FORMATTED_WRITE_EXACT");

    internal static Features Mode { get; set; } =
        uint.TryParse(Setting, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var bits) ? (Features)bits & All : All;

    internal static bool Verify { get; set; } = string.Equals(Setting, "verify", StringComparison.OrdinalIgnoreCase);

    internal static bool Has(Features feature) => (Mode & feature) != 0;

    [ThreadStatic]
    private static ulong t_program;

    [ThreadStatic]
    private static (uint X, uint Y, uint Z) t_groups;

    [ThreadStatic]
    private static bool t_bounded;

    [ThreadStatic]
    private static ulong t_begin;

    [ThreadStatic]
    private static ulong t_end;

    internal readonly ref struct DispatchScope
    {
        private readonly ulong _program;
        private readonly (uint X, uint Y, uint Z) _groups;
        private readonly bool _bounded;
        private readonly ulong _begin;
        private readonly ulong _end;

        public DispatchScope(ulong program, uint groupsX, uint groupsY, uint groupsZ, bool bounded, ulong address, ulong size)
        {
            _program = t_program;
            _groups = t_groups;
            _bounded = t_bounded;
            _begin = t_begin;
            _end = t_end;
            t_program = program;
            t_groups = (groupsX, groupsY, groupsZ);
            t_bounded = bounded;
            t_begin = address;
            t_end = address + size;
        }

        public void Dispose()
        {
            t_program = _program;
            t_groups = _groups;
            t_bounded = _bounded;
            t_begin = _begin;
            t_end = _end;
        }
    }

    internal static bool Bounded => t_bounded;

    internal static ulong Program => t_program;

    internal static bool TryClip(ref ulong address, ref ulong size, bool count)
    {
        if (!t_bounded)
        {
            return true;
        }

        var begin = Math.Max(address, t_begin);
        var end = Math.Min(address + size, t_end);
        if (end <= begin)
        {
            if (count)
            {
                _windowsSkipped.Increment();
                _windowBytesAvoided.Add((long)size);
            }

            return false;
        }

        if (count)
        {
            _windowsClipped.Increment();
            _windowBytesAvoided.Add((long)(size - (end - begin)));
        }

        address = begin;
        size = end - begin;
        return true;
    }

    private sealed class Publisher
    {
        public long Count;
        public long Bytes;
        public (uint X, uint Y, uint Z) Groups;
        public ulong Address;
        public ulong Size;
    }

    private static readonly Dictionary<(ulong Program, string Reason), Publisher> _publishers = [];
    private static readonly ThreadCounter _dense = new();
    private static readonly ThreadCounter _lossy = new();
    private static readonly ThreadCounter _empty = new();
    private static readonly ThreadCounter[] _losses = NewCounters((int)Gen5WriteExtentLoss.Count);
    private static readonly ThreadCounter[] _refusals = NewCounters((int)Gen5WriteExtentRefusal.Count);
    private static readonly ThreadCounter _windowsClipped = new();
    private static readonly ThreadCounter _windowsSkipped = new();
    private static readonly ThreadCounter _windowBytesAvoided = new();
    private static readonly ThreadCounter _imagesLeft = new();
    private static readonly ThreadCounter _imageBytesLeft = new();
    private static readonly ThreadCounter _fillsConsumed = new();
    private static readonly ThreadCounter _imagesCleared = new();
    private static readonly ThreadCounter _imageBytesCleared = new();
    private static readonly ThreadCounter _verified = new();

    private static ThreadCounter[] NewCounters(int count)
    {
        var counters = new ThreadCounter[count];
        for (var index = 0; index < count; index++)
        {
            counters[index] = new ThreadCounter();
        }

        return counters;
    }

    internal static void NoteExtent(in Gen5WriteExtent extent)
    {
        if (!extent.Bounded)
        {
            _refusals[(int)extent.Refusal].Increment();
            return;
        }

        (extent.ByteCount == 0 ? _empty : extent.Dense ? _dense : _lossy).Increment();
        _losses[(int)extent.Loss].Increment();
    }

    internal static void NoteImageLeft(ulong bytes)
    {
        _imagesLeft.Increment();
        _imageBytesLeft.Add((long)bytes);
    }

    internal static void NoteFillConsumed() => _fillsConsumed.Increment();

    internal static void NoteImageCleared(ulong bytes)
    {
        _imagesCleared.Increment();
        _imageBytesCleared.Add((long)bytes);
    }

    internal static void NoteVerified() => _verified.Increment();

    private static string TakeNamed<T>(ThreadCounter[] counters)
        where T : struct, Enum
    {
        var parts = new List<string>();
        for (var index = 1; index < counters.Length; index++)
        {
            var count = counters[index].Take();
            if (count != 0)
            {
                parts.Add(Enum.GetName(typeof(T), index) + ":" + count.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
        }

        return parts.Count == 0 ? "none" : string.Join(",", parts);
    }

    private static string TakePublishers(double frames)
    {
        List<KeyValuePair<(ulong Program, string Reason), Publisher>> top;
        lock (_publishers)
        {
            top = [.. _publishers];
            _publishers.Clear();
        }

        top.Sort(static (left, right) => right.Value.Bytes.CompareTo(left.Value.Bytes));
        var parts = new List<string>();
        for (var index = 0; index < Math.Min(top.Count, ReportedPublishers); index++)
        {
            var ((program, reason), publisher) = top[index];
            parts.Add(FormattableString.Invariant($"{program:X16}/{reason}/") +
                FormattableString.Invariant($"{publisher.Count / frames:F1}x/") +
                FormattableString.Invariant($"{publisher.Bytes / frames / (1 << 20):F2}mb/") +
                FormattableString.Invariant($"{publisher.Groups.X}x{publisher.Groups.Y}x{publisher.Groups.Z}/") +
                FormattableString.Invariant($"0x{publisher.Address:X}+0x{publisher.Size:X}"));
        }

        return parts.Count == 0 ? "none" : string.Join(";", parts);
    }

    internal static string TakeReport(long frameCount)
    {
        var frames = (double)Math.Max(frameCount, 1);
        _losses[0].Take();
        return FormattableString.Invariant($"mode:{(int)Mode}{(Verify ? "v" : "")},") +
            FormattableString.Invariant($"extents:{_dense.Take() / frames:F1}/{_lossy.Take() / frames:F1}/{_empty.Take() / frames:F1},") +
            "loss:" + TakeNamed<Gen5WriteExtentLoss>(_losses) + ",refused:" + TakeNamed<Gen5WriteExtentRefusal>(_refusals) +
            FormattableString.Invariant($",windows:{_windowsClipped.Take() / frames:F1}/{_windowsSkipped.Take() / frames:F1},") +
            FormattableString.Invariant($"window_avoided_mb:{_windowBytesAvoided.Take() / frames / (1 << 20):F2},") +
            FormattableString.Invariant($"images_left:{_imagesLeft.Take() / frames:F1},") +
            FormattableString.Invariant($"left_mb:{_imageBytesLeft.Take() / frames / (1 << 20):F2},") +
            FormattableString.Invariant($"fills_consumed:{_fillsConsumed.Take() / frames:F1},") +
            FormattableString.Invariant($"images_cleared:{_imagesCleared.Take() / frames:F1},") +
            FormattableString.Invariant($"cleared_mb:{_imageBytesCleared.Take() / frames / (1 << 20):F2},") +
            FormattableString.Invariant($"verified:{_verified.Take()},publishers:") + TakePublishers(frames);
    }
}
