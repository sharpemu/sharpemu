// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Logging;

namespace SharpEmu.Libs.Kernel;

internal sealed class GuestConsoleOutput
{
    private const int RepeatWindowMilliseconds = 1_000;
    private const int MaxTrackedLines = 128;
    private const int MaxTrackedLineLength = 1_024;
    private static readonly GuestConsoleOutput Stdout = new();
    private static readonly GuestConsoleOutput Stderr = new();

    private readonly HashSet<string> _recent = new(StringComparer.Ordinal);
    private long _windowStart;
    private long _suppressed;
    private bool _atLineStart = true;

    public static void Write(string text, bool isError)
    {
        var writer = isError ? Console.Error : Console.Out;
        if (SharpEmuLog.MinimumLevel <= LogLevel.Debug)
        {
            writer.Write(text);
            writer.Flush();
            return;
        }

        (isError ? Stderr : Stdout).Write(writer, text, Environment.TickCount64);
    }

    internal void Write(TextWriter writer, string text, long now)
    {
        lock (_recent)
        {
            var recent = _recent.GetAlternateLookup<ReadOnlySpan<char>>();
            var wrote = false;
            var remaining = text.AsSpan();
            while (!remaining.IsEmpty)
            {
                if (_atLineStart && now - _windowStart >= RepeatWindowMilliseconds)
                {
                    if (_suppressed != 0)
                    {
                        writer.WriteLine($"[GUEST] Suppressed {_suppressed} repeated output lines.");
                        wrote = true;
                    }

                    _recent.Clear();
                    _windowStart = now;
                    _suppressed = 0;
                }

                var length = remaining.IndexOf('\n') + 1;
                if (length == 0)
                {
                    writer.Write(remaining.Length == text.Length ? text : remaining.ToString());
                    _atLineStart = false;
                    wrote = true;
                    break;
                }

                var line = remaining[..length];
                var canTrack = _atLineStart && length <= MaxTrackedLineLength;
                if (canTrack && recent.Contains(line))
                {
                    _suppressed++;
                }
                else
                {
                    if (canTrack && _recent.Count < MaxTrackedLines)
                        recent.Add(line);

                    writer.Write(length == text.Length ? text : line.ToString());
                    wrote = true;
                }

                _atLineStart = true;
                remaining = remaining[length..];
            }

            if (wrote)
                writer.Flush();
        }
    }
}
