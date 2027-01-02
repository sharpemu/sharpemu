// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Diagnostics;

namespace SharpEmu.Libs.Ngs2;

public static partial class Ngs2Exports
{
    private static readonly bool RenderStatisticsEnabled = string.Equals(
        Environment.GetEnvironmentVariable("SHARPEMU_LOG_AUDIO_QUEUE"), "1", StringComparison.Ordinal);

    private static readonly int[] OutputSources = new int[32];
    private static long _statisticsStarted;
    private static long _renderTicks;
    private static long _longestRenderTicks;
    private static int _renders;
    private static int _mostVoices;

    private static void CountOutput(uint output) => OutputSources[output]++;

    private static void RecordRender(long started, int voices)
    {
        var now = Stopwatch.GetTimestamp();
        var ticks = now - started;
        if (_statisticsStarted == 0) _statisticsStarted = started;
        _renders++;
        _renderTicks += ticks;
        _longestRenderTicks = Math.Max(_longestRenderTicks, ticks);
        _mostVoices = Math.Max(_mostVoices, voices);
        if (now - _statisticsStarted < Stopwatch.Frequency) return;
        var milliseconds = 1000.0 / Stopwatch.Frequency;
        Console.Error.WriteLine(
            $"[PERF][NGS2] renders={_renders} avg_ms={_renderTicks * milliseconds / _renders:F2} max_ms={_longestRenderTicks * milliseconds:F2} " +
            $"voices={_mostVoices} output_mixes={string.Join('/', OutputSources.Take(4))}");
        _statisticsStarted = now;
        _renderTicks = _longestRenderTicks = 0;
        _renders = _mostVoices = 0;
        Array.Clear(OutputSources);
    }
}
