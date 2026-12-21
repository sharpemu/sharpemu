// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections.Generic;
using System.Linq;
using SharpEmu.HLE.Diagnostics;

namespace SharpEmu.ShaderCompiler.Resources;

public static class MaterializationTally
{
    public enum Outcome
    {
        KeptProven,
        FastHit,
        FastMiss,
        FastFallback,
        KeptRevalidated,
        KeptStale,
        RevalidateRefused,
        CacheHit,
        CacheRebaseHit,
        TableRefresh,
        Volatile,
        Full,
        Failed,
        Count,
    }

    private static readonly ThreadCounter[] Calls = Create();
    private static readonly ThreadCounter[] Ticks = Create();
    private static readonly ThreadCounter[] TableWords = Create();
    private static readonly ThreadCounter[] Images = Create();

    public enum ProofEvent
    {
        Built,
        Unprovable,
        Stale,
        Count,
    }

    private static readonly ThreadCounter[] ProofEvents = Enumerable.Range(0, (int)ProofEvent.Count).Select(_ => new ThreadCounter()).ToArray();

    public static void NoteProof(ProofEvent proofEvent) => ProofEvents[(int)proofEvent].Increment();

    private static readonly bool SamplingEnabled = Environment.GetEnvironmentVariable("SHARPEMU_PROFILE_PERFORMANCE") == "1";

    internal enum ReadKind
    {
        Run,
        RefusedRun,
        Word,
        Count,
    }

    internal enum FastPhase
    {
        Evaluate,
        Memo,
        Assemble,
        Count,
    }

    private const int FastSampleStride = 16;
    private static readonly ThreadCounter FastSamples = new();
    private static readonly ThreadCounter FastSampleReadTicks = new();
    private static readonly ThreadCounter FastSampleBytes = new();
    private static readonly ThreadCounter[] FastPhaseTicks = Enumerable.Range(0, (int)FastPhase.Count).Select(_ => new ThreadCounter()).ToArray();
    private static readonly ThreadCounter[] FastSampleReads = Enumerable.Range(0, (int)ReadKind.Count).Select(_ => new ThreadCounter()).ToArray();

    [ThreadStatic]
    private static int _fastCalls;

    [ThreadStatic]
    private static bool _sampling;

    [ThreadStatic]
    private static long _sampleMark;

    [ThreadStatic]
    private static long _sampleAllocated;

    [ThreadStatic]
    private static long _sampleReadTicks;

    [ThreadStatic]
    private static long[]? _samplePhases;

    [ThreadStatic]
    private static int[]? _sampleReads;

    internal static bool SamplingThread => SamplingEnabled && _sampling;

    internal static bool BeginFastSample()
    {
        if (!SamplingEnabled || _sampling || (++_fastCalls & (FastSampleStride - 1)) != 0)
        {
            return false;
        }

        _sampling = true;
        _sampleReadTicks = 0;
        Array.Clear(_samplePhases ??= new long[(int)FastPhase.Count]);
        Array.Clear(_sampleReads ??= new int[(int)ReadKind.Count]);
        _sampleAllocated = GC.GetAllocatedBytesForCurrentThread();
        _sampleMark = System.Diagnostics.Stopwatch.GetTimestamp();
        return true;
    }

    internal static void Lap(FastPhase phase)
    {
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        _samplePhases![(int)phase] += now - _sampleMark;
        _sampleMark = now;
    }

    internal static void NoteRead(bool sampled, ReadKind kind)
    {
        if (sampled)
        {
            _sampleReads![(int)kind]++;
        }
    }

    internal static void NoteReadTicks(long ticks) => _sampleReadTicks += ticks;

    internal static void EndFastSample(bool hit)
    {
        _sampling = false;
        if (!hit)
        {
            return;
        }

        FastSamples.Increment();
        FastSampleReadTicks.Add(_sampleReadTicks);
        FastSampleBytes.Add(GC.GetAllocatedBytesForCurrentThread() - _sampleAllocated);
        for (var phase = 0; phase < FastPhaseTicks.Length; phase++)
        {
            FastPhaseTicks[phase].Add(_samplePhases![phase]);
        }

        for (var kind = 0; kind < FastSampleReads.Length; kind++)
        {
            FastSampleReads[kind].Add(_sampleReads![kind]);
        }
    }

    private static string TakeFastSplitReport()
    {
        var samples = FastSamples.Take();
        var divisor = Math.Max(1, samples);
        var nanoseconds = 1e9 / System.Diagnostics.Stopwatch.Frequency / divisor;
        var phases = FastPhaseTicks.Select(counter => counter.Take() * nanoseconds).ToArray();
        var reads = FastSampleReads.Select(counter => (double)counter.Take() / divisor).ToArray();
        return FormattableString.Invariant($" fast_split=samples:{samples},evaluate:{phases[0]:F0}ns,reads:{FastSampleReadTicks.Take() * nanoseconds:F0}ns,") +
            FormattableString.Invariant($"memo:{phases[1]:F0}ns,assemble:{phases[2]:F0}ns,alloc:{(double)FastSampleBytes.Take() / divisor:F0}B") +
            FormattableString.Invariant($" fast_reads=run:{reads[0]:F1},refused:{reads[1]:F1},word:{reads[2]:F1}");
    }

    private static ThreadCounter[] Create() => Enumerable.Range(0, (int)Outcome.Count).Select(_ => new ThreadCounter()).ToArray();

    public static void Note(Outcome outcome, long ticks, ResourceSnapshot? snapshot)
    {
        var index = (int)outcome;
        Calls[index].Increment();
        Ticks[index].Add(ticks);
        if (snapshot is not null)
        {
            TableWords[index].Add(snapshot.FlattenedResourceTable.Length);
            Images[index].Add(snapshot.Images.Length);
        }
    }

    public static Outcome FromCache(ResourceMaterializationCache.MaterializeOutcome outcome) => outcome switch
    {
        ResourceMaterializationCache.MaterializeOutcome.Hit => Outcome.CacheHit,
        ResourceMaterializationCache.MaterializeOutcome.RebaseHit => Outcome.CacheRebaseHit,
        ResourceMaterializationCache.MaterializeOutcome.TableRefresh => Outcome.TableRefresh,
        ResourceMaterializationCache.MaterializeOutcome.Volatile or ResourceMaterializationCache.MaterializeOutcome.BecameVolatile => Outcome.Volatile,
        ResourceMaterializationCache.MaterializeOutcome.Failed => Outcome.Failed,
        _ => Outcome.Full,
    };

    public static string TakeReport()
    {
        var parts = new List<string>();
        var frequency = (double)System.Diagnostics.Stopwatch.Frequency;
        for (var index = 0; index < (int)Outcome.Count; index++)
        {
            var calls = Calls[index].Take();
            var ticks = Ticks[index].Take();
            var words = TableWords[index].Take();
            var images = Images[index].Take();
            if (calls == 0)
            {
                continue;
            }

            parts.Add(FormattableString.Invariant($"{(Outcome)index}={calls}/{ticks * 1000.0 / frequency:F1}ms/{ticks * 1e9 / frequency / calls:F0}ns/words{(double)words / calls:F1}/images{(double)images / calls:F1}"));
        }

        return "materialize=" + string.Join(",", parts) +
            FormattableString.Invariant($" proofs=built:{ProofEvents[(int)ProofEvent.Built].Take()},unprovable:{ProofEvents[(int)ProofEvent.Unprovable].Take()},") +
            FormattableString.Invariant($"stale:{ProofEvents[(int)ProofEvent.Stale].Take()}") + TakeFastSplitReport();
    }
}
