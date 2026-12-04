// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections.Concurrent;
using System.Globalization;

namespace SharpEmu.Libs.Gpu.Rendering;

internal static class DiagnosticComputeSkip
{
    private static readonly HashSet<ulong> Hashes = [];
    private static readonly List<(ulong Start, ulong End)> Ranges = [];
    private static readonly ConcurrentDictionary<ulong, byte> Reported = new();
    private static readonly bool Active = Parse(Environment.GetEnvironmentVariable("SHARPEMU_DIAG_SKIP_COMPUTE"));

    public static bool Matches(ulong hash, ulong shaderBase)
    {
        if (!Active)
        {
            return false;
        }

        var matched = Hashes.Contains(hash);
        foreach (var (start, end) in Ranges)
        {
            matched |= shaderBase >= start && shaderBase < end;
        }

        if (matched && Reported.TryAdd(hash, 0))
        {
            Console.Error.WriteLine($"[GPU][DIAG] Skipping compute dispatches: hash=0x{hash:X16} shader=0x{shaderBase:X16}.");
        }

        return matched;
    }

    private static bool Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        foreach (var entry in text.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var dash = entry.IndexOf('-');
            if (dash > 0 && TryHex(entry[..dash], out var start) && TryHex(entry[(dash + 1)..], out var end) && end > start)
            {
                Ranges.Add((start, end));
            }
            else if (TryHex(entry, out var hash))
            {
                Hashes.Add(hash);
            }
            else
            {
                Console.Error.WriteLine($"[GPU][DIAG] SHARPEMU_DIAG_SKIP_COMPUTE entry is not a hash or range: {entry}");
            }
        }

        Console.Error.WriteLine($"[GPU][DIAG] Compute skip filter: hashes={Hashes.Count} ranges={string.Join(',', Ranges.Select(range => $"0x{range.Start:X}-0x{range.End:X}"))}");
        return Hashes.Count != 0 || Ranges.Count != 0;
    }

    private static bool TryHex(string text, out ulong value)
    {
        text = text.Trim();
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            text = text[2..];
        }

        return ulong.TryParse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
    }
}
