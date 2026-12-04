// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Diagnostics;
using System.Reflection;
using System.Text.RegularExpressions;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.ShaderCompiler.Resources;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.Pipelines;

// [PERF][PROGRAM_UNAVAILABLE]: the operations skipped because their program was still linking (pending) or was refused,
// per stage and program, most skipped first, and the operations that waited for their program instead; the report
// clears the counts.
[Collection(AllocationMeasurementCollection.Name)]
public sealed class UnavailableProgramTallyTests
{
    [Fact]
    public void IdleReportsDoNotGrowWithRetiredResolveThreads()
    {
        const ulong hash = 0x7E5700000000A007;
        _ = UnavailableProgramTally.TakeReport();
        static long IdleBytes()
        {
            var start = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 100; i++)
            {
                if (UnavailableProgramTally.TakeReport() is not null)
                    throw new InvalidOperationException("Expected an empty report.");
            }
            return GC.GetAllocatedBytesForCurrentThread() - start;
        }
        _ = IdleBytes();
        var before = IdleBytes();
        for (var i = 0; i < 64; i++)
        {
            var thread = new Thread(() => UnavailableProgramTally.Note(ShaderStage.Compute, hash, pending: true));
            thread.Start();
            thread.Join();
        }
        Assert.Contains($"cs:{hash:X16}:64p0r", UnavailableProgramTally.TakeReport());
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        _ = IdleBytes();
        var after = IdleBytes();
        Assert.True(after <= before + 4096, $"100 empty reports, bytes before {before}, after 64 retired writers {after}");
    }

    [Fact]
    public void TheReportCountsPendingAndRefusedSkipsPerProgramAndClears()
    {
        const ulong linked = 0x7E5700000000A001;
        const ulong refused = 0x7E5700000000A002;
        _ = UnavailableProgramTally.TakeReport();
        for (var i = 0; i < 1000; i++)
        {
            UnavailableProgramTally.Note(ShaderStage.Compute, linked, pending: true);
        }

        for (var i = 0; i < 600; i++)
        {
            UnavailableProgramTally.Note(ShaderStage.Pixel, refused, pending: false);
        }

        UnavailableProgramTally.Note(ShaderStage.Compute, linked, pending: false);

        var report = UnavailableProgramTally.TakeReport();
        Assert.NotNull(report);
        Assert.StartsWith("[PERF][PROGRAM_UNAVAILABLE] skips=", report);
        var linkedEntry = report.IndexOf($"cs:{linked:X16}:1000p1r", StringComparison.Ordinal);
        var refusedEntry = report.IndexOf($"ps:{refused:X16}:0p600r", StringComparison.Ordinal);
        Assert.True(linkedEntry >= 0, report);
        Assert.True(refusedEntry > linkedEntry, report);

        var next = UnavailableProgramTally.TakeReport();
        Assert.True(next is null || !next.Contains($"{linked:X16}", StringComparison.Ordinal), next);
    }

    [Fact]
    public void ConcurrentWritersCountSkipsWhileTheReportGateIsHeld()
    {
        const ulong hash = 0x7E5700000000A005;
        _ = UnavailableProgramTally.TakeReport();
        var gate = typeof(UnavailableProgramTally).GetField("Gate", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        using var ready = new CountdownEvent(6);
        using var start = new ManualResetEventSlim();
        using var done = new CountdownEvent(6);
        var writers = Enumerable.Range(0, 6).Select(_ => new Thread(() =>
        {
            ready.Signal();
            start.Wait();
            for (var i = 0; i < 5000; i++)
                UnavailableProgramTally.Note(ShaderStage.Pixel, hash, pending: (i & 1) == 0);
            done.Signal();
        })).ToArray();
        foreach (var writer in writers)
            writer.Start();
        ready.Wait();
        var reports = new List<string>();
        void Drain()
        {
            if (UnavailableProgramTally.TakeReport() is { } report)
                reports.Add(report);
        }

        bool completed;
        lock (gate)
        {
            var timer = Stopwatch.StartNew();
            start.Set();
            do
            {
                Drain();
                completed = done.Wait(1);
            } while (!completed && timer.Elapsed < TimeSpan.FromSeconds(2));
        }
        foreach (var writer in writers)
            writer.Join();
        Drain();
        Assert.True(completed, "The resolve threads waited for the global reporting lock.");

        long pending = 0, refused = 0;
        foreach (var report in reports)
        {
            var counts = Regex.Match(report, $@"ps:{hash:X16}:(\d+)p(\d+)r");
            Assert.True(counts.Success, report);
            pending += long.Parse(counts.Groups[1].Value);
            refused += long.Parse(counts.Groups[2].Value);
        }
        Assert.Equal(15000, pending);
        Assert.Equal(15000, refused);
    }

    [Fact]
    public void EquallySkippedProgramsAreReportedInFirstSeenOrderAcrossWriters()
    {
        _ = UnavailableProgramTally.TakeReport();
        UnavailableProgramTally.Note(ShaderStage.Compute, 1, pending: true);
        var writer = new Thread(() => UnavailableProgramTally.Note(ShaderStage.Compute, 2, pending: true));
        writer.Start();
        writer.Join();
        UnavailableProgramTally.Note(ShaderStage.Compute, 3, pending: false);

        Assert.Equal("[PERF][PROGRAM_UNAVAILABLE] skips=3 pending=2 refused=1 programs=3 top=" +
            "cs:0000000000000001:1p0r,cs:0000000000000002:1p0r,cs:0000000000000003:0p1r",
            UnavailableProgramTally.TakeReport());
    }

    // The draws and dispatches that waited for their program's link or translation instead of being skipped, with the
    // longest wait and its program.
    [Fact]
    public void TheReportAddsTheWaitsForLinksAndTranslationsWithTheLongest()
    {
        const ulong shortWait = 0x7E5700000000A003;
        const ulong longWait = 0x7E5700000000A004;
        UnavailableProgramTally.NoteWait(ShaderStage.Compute, shortWait, System.Diagnostics.Stopwatch.Frequency / 1000);
        UnavailableProgramTally.NoteWait(ShaderStage.Mesh, longWait, System.Diagnostics.Stopwatch.Frequency * 3600);

        var report = UnavailableProgramTally.TakeReport();
        Assert.NotNull(report);
        Assert.StartsWith("[PERF][PROGRAM_UNAVAILABLE] skips=", report);
        Assert.Contains(" waits=", report);
        Assert.Contains($"longest=ms:{longWait:X16}", report);
    }
}
