// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections.Concurrent;
using SharpEmu.HLE;
using SharpEmu.Libs.VideoOut;
using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Resources;

namespace SharpEmu.Libs.Gpu.Pipelines;

// Program prefetch. A scene that brings hundreds of new vertex and pixel programs at once (a cutscene's camera cut) used to
// plan and translate each one on the command stream at its first draw, one after the other, while the frame waited: the
// shader prewarm compiles their Vulkan parts but keeps none of that CPU work. The prewarm list's stage records hold those
// programs in the order the session that met the scene first created them. When the stream creates a recorded program, or
// first takes one the prefetch made, the records that followed it are planned and translated on workers, the way the
// stream would (the same source, options, key and translation request), and wait in the cache: the stream then finds the
// entry and builds the permutation from the prefetched translation. A prefetched entry the stream never uses costs its
// memory, so at most PrefetchUnusedCap of them wait at a time.
internal sealed partial class ShaderProgramCache
{
    // Records planned after each program the stream reaches.
    internal const int PrefetchWindow = 96;
    internal const int PrefetchUnusedCap = 512;
    private static readonly int PrefetchWorkerCount = Math.Clamp(Environment.ProcessorCount / 5, 1, 4);

    private sealed record PrefetchedTranslation(ShaderResourcePlan Plan, ResourceSpecialization Specialization, DeferredTranslation Translation);

    private readonly object _prefetchGate = new();
    private IReadOnlyList<PrewarmStage>? _prefetchStages;
    private Dictionary<(ShaderStage Stage, ulong Hash, uint CodeSize, ulong ContinuationAddressOffset), int>? _prefetchPositions;
    private bool[] _prefetchScheduled = [];
    private BlockingCollection<int>? _prefetchQueue;
    private bool _prefetchOff;
    private int _prefetchUnused;
    private long _prefetchPlanned;
    private long _prefetchUsed;
    private long _prefetchTranslationsUsed;
    private long _prefetchWaits;
    private int _prefetchFailures;
    private readonly ConcurrentDictionary<ProgramKey, TaskCompletionSource> _prefetchInFlight = new(ProgramKeyComparer.Instance);
    // Under _gate.
    private readonly Dictionary<ProgramSourceEntry, PrefetchedTranslation> _prefetchedTranslations = new(ReferenceEqualityComparer.Instance);

    internal long PrefetchPlanned => Interlocked.Read(ref _prefetchPlanned);
    internal long PrefetchUsed => Interlocked.Read(ref _prefetchUsed);
    internal long PrefetchTranslationsUsed => Interlocked.Read(ref _prefetchTranslationsUsed);

    // Tests run the prefetch's work on their own thread (PrefetchStage) instead of the workers.
    internal bool PrefetchWorkersDisabled { get; set; }

    // The stream created a vertex or pixel program: the records sessions created after it are planned ahead.
    private void NoteCreatedProgram(ShaderSource source)
    {
        if (_speculative || source.Stage is not (ShaderStage.Vertex or ShaderStage.Pixel) || !PrefetchReady())
        {
            return;
        }

        if (_prefetchPositions!.TryGetValue((source.Stage, source.Hash, source.CodeSize, source.ContinuationAddressOffset), out var position))
        {
            SchedulePrefetch(position);
        }
    }

    // A lookup took an entry the prefetch planned: the records after it are planned next.
    private void NotePrefetchedUse(ProgramSourceEntry entry)
    {
        if (Volatile.Read(ref entry.PrefetchPosition) < 0)
        {
            return;
        }

        var position = Interlocked.Exchange(ref entry.PrefetchPosition, -1);
        if (position < 0)
        {
            return;
        }

        Interlocked.Decrement(ref _prefetchUnused);
        var used = Interlocked.Increment(ref _prefetchUsed);
        if (used is 1 or 10 or 100 or 1000 || used % 500 == 0)
        {
            Console.Error.WriteLine($"[LOADER][INFO] Program prefetch: used={used} planned={PrefetchPlanned} " +
                $"unused={Volatile.Read(ref _prefetchUnused)} translations_used={PrefetchTranslationsUsed} " +
                $"stream_waits={Interlocked.Read(ref _prefetchWaits)}");
        }

        SchedulePrefetch(position);
    }

    private bool PrefetchReady()
    {
        if (Volatile.Read(ref _prefetchStages) is not null)
        {
            return true;
        }

        if (_prefetchOff || _host.ShaderPrewarm is not { } list)
        {
            return false;
        }

        lock (_prefetchGate)
        {
            if (_prefetchStages is not null || _prefetchOff)
            {
                return _prefetchStages is not null;
            }

            var stages = list.LoadedStageSequence();
            if (stages.Count == 0)
            {
                _prefetchOff = true;
                return false;
            }

            var positions = new Dictionary<(ShaderStage, ulong, uint, ulong), int>();
            for (var index = 0; index < stages.Count; index++)
            {
                var code = stages[index].Record.CodeKey;
                positions.TryAdd((stages[index].Record.Stage, code.Hash, code.CodeSize, code.ContinuationAddressOffset), index);
            }

            _prefetchPositions = positions;
            _prefetchScheduled = new bool[stages.Count];
            if (!PrefetchWorkersDisabled)
            {
                var queue = new BlockingCollection<int>();
                for (var worker = 0; worker < PrefetchWorkerCount; worker++)
                {
                    new Thread(() => RunPrefetch(queue)) { IsBackground = true, Name = $"SharpEmu program prefetch {worker}" }.Start();
                }

                _prefetchQueue = queue;
            }

            Volatile.Write(ref _prefetchStages, stages);
            Console.Error.WriteLine($"[LOADER][INFO] Program prefetch: records={stages.Count} workers={(PrefetchWorkersDisabled ? 0 : PrefetchWorkerCount)}");
            return true;
        }
    }

    // Queues the records after a position that are not planned or queued yet, while fewer than PrefetchUnusedCap prefetched
    // entries wait unused.
    private void SchedulePrefetch(int position)
    {
        if (Volatile.Read(ref _prefetchStages) is not { } stages)
        {
            return;
        }

        lock (_prefetchGate)
        {
            _prefetchScheduled[position] = true;
            var end = Math.Min(stages.Count, position + 1 + PrefetchWindow);
            for (var next = position + 1; next < end; next++)
            {
                if (_prefetchScheduled[next])
                {
                    continue;
                }

                if (Volatile.Read(ref _prefetchUnused) + (_prefetchQueue?.Count ?? 0) >= PrefetchUnusedCap)
                {
                    break;
                }

                _prefetchScheduled[next] = true;
                _prefetchQueue?.Add(next);
            }
        }
    }

    // The positions SchedulePrefetch queued; tests that run without workers plan them themselves.
    internal bool IsPrefetchScheduled(int position)
    {
        lock (_prefetchGate)
        {
            return (uint)position < (uint)_prefetchScheduled.Length && _prefetchScheduled[position];
        }
    }

    private void RunPrefetch(BlockingCollection<int> queue)
    {
        foreach (var position in queue.GetConsumingEnumerable())
        {
            try
            {
                if (Volatile.Read(ref _prefetchStages) is { } stages)
                {
                    PrefetchStage(stages[position], position);
                }
            }
            catch (Exception exception)
            {
                // A record the prefetch cannot plan is planned by the stream at its first draw, as without the prefetch.
                if (Interlocked.Increment(ref _prefetchFailures) <= 8)
                {
                    Console.Error.WriteLine($"[LOADER][WARN] Program prefetch failed: position={position} error={exception.Message}");
                }
            }
        }
    }

    // Plans one stage record into the cache as the stream would plan the program, with the translation of the recorded
    // specialization. False when the cache has the program already, another thread plans it, or the record cannot be
    // planned here (another frontend, tessellation, shader calls, a rejected plan).
    internal bool PrefetchStage(PrewarmStage stage, int position)
    {
        var record = stage.Record;
        var code = stage.Code;
        if (record.Stage is not (ShaderStage.Vertex or ShaderStage.Pixel) || record.Options.Tessellation is not null ||
            record.Options.TessellationHull is not null || code.FrontendDomain != 0)
        {
            return false;
        }

        var registered = record.Registered with { Frontend = null, FrontendUserData = code.FrontendUserData };
        var source = new ShaderSource(registered, record.Hash, new uint[record.UserDataCount], record.UserDataBase, record.Stage);
        var key = KeyFor(source, record.Options);
        if (_programs.ContainsKey(key) || _rejectedPrograms.ContainsKey(key))
        {
            return false;
        }

        var planning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_prefetchInFlight.TryAdd(key, planning))
        {
            return false;
        }

        try
        {
            // The program decodes from the recorded code, never from guest memory, whose content at that address may differ.
            var decodedKey = (source.Hash, source.CodeSize, source.ContinuationAddressOffset);
            if (!_decoded.ContainsKey(decodedKey))
            {
                if (!TryDecodeGraphicsPrewarm(code, record.Stage, null, out var program, out _, out _))
                {
                    return false;
                }

                _decoded.TryAdd(decodedKey, program);
            }

            _codeCaptures.TryAdd(decodedKey, code);
            ProgramSourceEntry entry;
            try
            {
                entry = CreateEntry(source, record.Options);
            }
            catch (ShaderProgramRejectedException)
            {
                return false;
            }

            if (entry.HasShaderCalls)
            {
                return false;
            }

            var translation = PrefetchTranslation(source, record, entry, key);
            lock (_gate)
            {
                if (_programs.ContainsKey(key) || _rejectedPrograms.ContainsKey(key))
                {
                    return false;
                }

                if (translation is not null)
                {
                    _prefetchedTranslations[entry] = translation;
                }

                entry.PrefetchPosition = position;
                _programs.TryAdd(key, entry);
            }

            ShaderCacheCounters.CountProgram();
            Interlocked.Increment(ref _prefetchUnused);
            Interlocked.Increment(ref _prefetchPlanned);
            return true;
        }
        finally
        {
            _prefetchInFlight.TryRemove(key, out _);
            planning.TrySetResult();
        }
    }

    // The layout, request and translation of the record's specialization, as CompilePermutation makes them for it; null
    // when the record's specialization no longer fits the plan or the translation fails (the stream then translates).
    private PrefetchedTranslation? PrefetchTranslation(ShaderSource source, StagePrewarmRecord record, ProgramSourceEntry entry, ProgramKey key)
    {
        var plan = entry.Plan;
        try
        {
            if (GraphicsPrewarmResources(plan, record.Specialization, out var specialization) is not { } resources)
            {
                return null;
            }

            var layout = AllocatePermutationLayout(source, record.Options, entry.Program, plan, resources, record.PushDataCursor);
            var request = BuildRequest(source, record.Options, entry, resources, layout);
            var translated = TranslatePermutation(source, key, specialization, layout, request, out var compiled, out var error);
            return translated && compiled is not null
                ? new(plan, specialization, new DeferredTranslation(resources, layout, request, translated, compiled, error))
                : null;
        }
        catch (Exception exception) when (exception is ResourcePlanException or InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }

    // Under _gate: the prefetched translation of the entry when the permutation the stream needs is the one it was made for
    // (the plan, specialization and push-data start FindPermutation would select it by), taken once.
    private DeferredTranslation? TakePrefetchedTranslation(ProgramSourceEntry entry, ShaderResourcePlan plan,
        ResourceSpecialization specialization, uint pushDataCursor)
    {
        if (_prefetchedTranslations.Count == 0 || !_prefetchedTranslations.TryGetValue(entry, out var prefetched))
        {
            return null;
        }

        if (!ReferenceEquals(prefetched.Plan, plan) || !StartsAt(prefetched.Translation.Layout, pushDataCursor) ||
            !prefetched.Specialization.Equals(specialization))
        {
            return null;
        }

        _prefetchedTranslations.Remove(entry);
        Interlocked.Increment(ref _prefetchTranslationsUsed);
        return prefetched.Translation;
    }

    // Waits, outside every lock of the cache, for the prefetch that plans this program now; true when there was one.
    private bool WaitForPrefetch(ShaderSource source, StageCompileOptions options)
    {
        if (_speculative || _prefetchInFlight.IsEmpty)
        {
            return false;
        }

        if (!_prefetchInFlight.TryGetValue(KeyFor(source, options), out var planning))
        {
            return false;
        }

        Interlocked.Increment(ref _prefetchWaits);
        using (GuestClockHold.Scope.Begin())
        using (HostCompileStall.Shared.Begin())
        {
            HostWindowPump.Wait(planning.Task);
        }

        return true;
    }
}
