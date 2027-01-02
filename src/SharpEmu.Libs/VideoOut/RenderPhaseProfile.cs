// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Diagnostics;
using SharpEmu.HLE.Diagnostics;

namespace SharpEmu.Libs.VideoOut;

/// <summary>
/// Self-time accounting for the render thread, enabled with
/// SHARPEMU_PROFILE_RENDER=1 or the unified performance profile. The existing
/// videoout counters report how much work was done (draws, pipelines, SPIR-V)
/// but not where the render thread's second went, which is the number that
/// decides whether a low frame rate is the emulator recording commands, the
/// GPU executing them, or neither.
///
/// Scopes nest: entering a phase suspends the enclosing one and resumes it on
/// dispose, so a <see cref="Phase.QueueSubmit"/> inside
/// <see cref="Phase.Flush"/> is never counted twice.
/// </summary>
internal static class RenderPhaseProfile
{
    internal enum Phase
    {
        /// <summary>Outside any measured phase — loop overhead.</summary>
        Unattributed = 0,
        /// <summary>Parked because no command stream or newer flip exists.</summary>
        Idle,
        IdleBlockedCommands,
        IdlePendingPresentation,
        IdleNoQueuedWork,
        WindowEventPolling,
        WindowEventHandling,
        /// <summary>Blocked on the frame slot's fence: the GPU is behind.</summary>
        FrameSlotWait,
        /// <summary>Reaping completed guest submissions (fence polls).</summary>
        Collect,
        /// <summary>Selecting the presentation to show this iteration.</summary>
        TakePresentation,
        /// <summary>Running one slice of the guest command stream.</summary>
        CommandStream,
        CommandMemorySync,
        CommandMemoryRead,
        CommandGpuWait,
        CommandMemoryTransfer,
        CommandEndOfPipe,
        CommandDrawTranslation,
        CommandDispatchTranslation,
        CommandDrawStateCreation,
        VertexProgramSetup,
        VertexProgramEvaluation,
        VertexMetadataResolution,
        PixelProgramSetup,
        PixelProgramEvaluation,
        GraphicsProgramCache,
        GraphicsBindingDescription,
        StageResourceDescription,
        ResourceSnapshotCreation,
        VertexInputDescription,
        DrawTargetResolution,
        DrawAttachmentPreparation,
        DrawDynamicStatePreparation,
        DrawDynamicStateRecording,
        DrawRenderingSetup,
        DrawExecutor,
        DrawProgramResolution,
        DrawResourcePreparation,
        DrawVertexBufferAcquisition,
        DrawIndexBufferAcquisition,
        BufferMappedRangeValidation,
        BufferAcquisitionChecks,
        BufferCacheLookup,
        BufferDirtySynchronization,
        BufferDirtySyncWritten,
        BufferDirtySyncTexel,
        BufferDirtySyncUpload,
        BufferStreamUpload,
        BufferStagingUpload,
        DrawVertexShaderSetup,
        DrawVertexEvaluation,
        DrawBindingAssembly,
        ProgramPreparation,
        ProgramSourceRead,
        VertexInputResolution,
        PixelInputResolution,
        ProgramCacheLookup,
        ProgramPermutationLookup,
        ProgramResourceAssembly,
        ResourceMaterialization,
        ProgramCompile,
        PipelineCreation,
        DescriptorPreparation,
        DescriptorCommit,
        Draw,
        /// <summary>Closing and submitting the batched guest command buffer.</summary>
        Flush,
        /// <summary>vkQueueSubmit itself.</summary>
        QueueSubmit,
        /// <summary>vkAcquireNextImageKHR.</summary>
        Acquire,
        /// <summary>Recording + submitting the presentation command buffer.</summary>
        Present,
        /// <summary>vkQueuePresentKHR.</summary>
        QueuePresent,
        BufferFaults,
        ImageReadback,
        ImageCollect,
        BufferCollect,
        ImageLookup,
        ImageAcquire,
        ImageCreate,
        ImageDelete,
        ImageRefresh,
        ImageUpload,
        ImageDownload,
        ImageOverlap,
        ImageTracking,
        ImageTiling,
        ImageTransitions,
        DrawResources,
        BufferResources,
        DescriptorSetup,
        PipelineSetup,
        GraphicsPipelineDriver,
        ComputePipelineDriver,
        DrawRecording,
        ResourceDestroy,
        ImageVersions,
        QueueRelay,
        WindowLoop,
        WindowEvents,
        CursorUpdate,
        GamepadPoll,
        WindowState,
        WindowDelay,
        QueueContext,
        PresentationPreparation,
        GpuCompletionWait,
        SubmissionCapacity,
        CompletedSubmissionCleanup,
        MovieFramePolling,
        ProgramSharedGateWait,
        PipelineSharedGateWait,
        ComputePipelineWait,
        ProgramDecode,
        ProgramPlanning,
        ProgramLayoutRequest,
        ProgramTranslation,
        VulkanCommands,
        DispatchConsume,
        DispatchPipeline,
        CommandPacketRead,
        CommandPacketHandler,
        CommandSpaceWait,
        Count,
    }

    public static readonly bool Enabled =
        string.Equals(
            Environment.GetEnvironmentVariable("SHARPEMU_PROFILE_RENDER"),
            "1",
            StringComparison.Ordinal) ||
        string.Equals(
            Environment.GetEnvironmentVariable("SHARPEMU_PROFILE_PERFORMANCE"),
            "1",
            StringComparison.Ordinal);

    internal static readonly bool FrameTraceEnabled =
        Enabled &&
        string.Equals(
            Environment.GetEnvironmentVariable("SHARPEMU_PROFILE_PERFORMANCE_FRAME_TRACE"),
            "1",
            StringComparison.Ordinal);

    private static readonly double _reportSeconds =
        double.TryParse(
            Environment.GetEnvironmentVariable("SHARPEMU_PROFILE_RENDER_REPORT_S"),
            System.Globalization.CultureInfo.InvariantCulture,
            out var seconds) && seconds > 0
            ? seconds
            : 5.0;

    private static readonly long[] _ticks = new long[(int)Phase.Count];
    private static readonly long[] _entries = new long[(int)Phase.Count];
    private static long _frames;
    private const int FrameTraceCapacity = 4096;
    private static long[] _framePhaseTicks => FrameTraceStorage.PhaseTicks;
    private static long[] _frameTrace => FrameTraceStorage.Records;
    private static class FrameTraceStorage
    {
        internal static readonly long[] PhaseTicks = new long[(int)Phase.Count];
        internal static readonly long[] Records = new long[FrameTraceCapacity * ((int)Phase.Count + 4)];
    }
    private static long _frameTraceCount;
    private static long _previousFrameTimestamp;
    private static long _lastSubmissionTimestamp;
    private static long _submissionCount;

    internal static void RecordSubmissionArrival()
    {
        if (!FrameTraceEnabled) return;
        Interlocked.Exchange(ref _lastSubmissionTimestamp, Stopwatch.GetTimestamp());
        Interlocked.Increment(ref _submissionCount);
    }

    // Keep recent presentation intervals in memory; format them only after the window stops.
    internal static void WriteFrameTrace()
    {
        if (!FrameTraceEnabled) return;
        var stride = (int)Phase.Count + 4;
        var first = Math.Max(0, _frameTraceCount - FrameTraceCapacity);
        Console.Error.WriteLine($"[PERF][FRAME_TRACE] frequency={Stopwatch.Frequency} retained={_frameTraceCount - first} overwritten={first}");
        for (var sequence = first; sequence < _frameTraceCount; sequence++)
        {
            var offset = (int)(sequence % FrameTraceCapacity) * stride;
            var parts = new List<string>();
            for (var phase = 0; phase < (int)Phase.Count; phase++)
            {
                var ticks = _frameTrace[offset + 4 + phase];
                if (ticks != 0) parts.Add($"{(Phase)phase}={ticks * 1000.0 / Stopwatch.Frequency:F3}");
            }
            Console.Error.WriteLine($"[PERF][FRAME] sequence={sequence} timestamp={_frameTrace[offset]} gap_ms={_frameTrace[offset + 1] * 1000.0 / Stopwatch.Frequency:F3} last_submission={_frameTrace[offset + 2]} submissions_total={_frameTrace[offset + 3]} {string.Join(" ", parts)}");
        }
        _frameTraceCount = 0;
        _previousFrameTimestamp = 0;
    }
    internal enum CommandReadKind { Header, Payload, RegisterTable, Operand32, Operand64, Other, Count }
    private static readonly long[] _commandReadCalls = new long[(int)CommandReadKind.Count];
    private static readonly long[] _commandReadBytes = new long[(int)CommandReadKind.Count];

    private static long _cleanReadHits;
    private static long _cleanReadMisses;

    internal static void RecordCleanRead(bool hit)
    {
        if (!Enabled)
        {
            return;
        }

        if (hit)
        {
            _cleanReadHits++;
        }
        else
        {
            _cleanReadMisses++;
        }
    }

    internal static void RecordCommandRead(CommandReadKind kind, int bytes)
    {
        if (!Enabled || _scopeDepth == 0)
        {
            return;
        }

        _commandReadCalls[(int)kind]++;
        _commandReadBytes[(int)kind] += bytes;
    }
    internal static bool ImageUploadDetailsEnabled => Enabled && _scopeDepth > 0;

    private readonly record struct ImageUploadKey(ulong Address, uint Width, uint Height, uint Depth,
        uint Layers, uint Levels, uint Format, uint TileMode, string Reason,
        string UploadPath, ulong WriteAddress, ulong WriteSize);

    internal sealed class ImageUploadStatistics
    {
        public long Count;
        public ulong SourceBytes;
        public long WatchTicks;
        public long SourceTicks;
        public long RecordTicks;

        public void Add(ulong sourceBytes, long watchTicks, long sourceTicks, long recordTicks)
        {
            Count++;
            SourceBytes += sourceBytes;
            WatchTicks += watchTicks;
            SourceTicks += sourceTicks;
            RecordTicks += recordTicks;
        }
    }

    private static readonly Dictionary<ImageUploadKey, ImageUploadStatistics> _imageUploads = new();
    private static ImageUploadStatistics _otherImageUploads = new();

    internal static void RecordImageUpload(in SharpEmu.Libs.Gpu.Images.ImageDescription description,
        string reason, long watchTicks, long sourceTicks, long recordTicks,
        string uploadPath = "unknown", ulong writeAddress = 0, ulong writeSize = 0)
    {
        if (!ImageUploadDetailsEnabled)
        {
            return;
        }

        var key = new ImageUploadKey(description.Data.Address, description.Extent.Width,
            description.Extent.Height, description.Extent.Depth, description.Resources.Layers,
            description.Resources.Levels, (uint)description.PixelFormat, (uint)description.TileMode, reason,
            uploadPath, writeAddress, writeSize);
        if (!_imageUploads.TryGetValue(key, out var statistics))
        {
            // Bound diagnostic memory when a frame creates many distinct images.
            if (_imageUploads.Count >= 256)
            {
                _otherImageUploads.Add(description.Data.Size, watchTicks, sourceTicks, recordTicks);
                return;
            }

            statistics = new ImageUploadStatistics();
            _imageUploads.Add(key, statistics);
        }

        statistics.Add(description.Data.Size, watchTicks, sourceTicks, recordTicks);
    }

    private static string FormatImageUploadStatistics(ImageUploadStatistics statistics) =>
        $"uploads={statistics.Count} source_bytes={statistics.SourceBytes} " +
        $"watch_ms={statistics.WatchTicks * 1000.0 / Stopwatch.Frequency:F2} " +
        $"source_ms={statistics.SourceTicks * 1000.0 / Stopwatch.Frequency:F2} " +
        $"record_ms={statistics.RecordTicks * 1000.0 / Stopwatch.Frequency:F2}";

    private static void ReportImageUploads()
    {
        var ranked = _imageUploads.OrderByDescending(static pair =>
            pair.Value.WatchTicks + pair.Value.SourceTicks + pair.Value.RecordTicks).ToArray();
        foreach (var (key, statistics) in ranked.Take(8))
        {
            Console.Error.WriteLine($"[PERF][IMAGE_UPLOAD] address=0x{key.Address:X16} " +
                $"size={key.Width}x{key.Height}x{key.Depth} layers={key.Layers} levels={key.Levels} " +
                $"format={key.Format} tile={key.TileMode} reason={key.Reason} path={key.UploadPath} " +
                $"write_address=0x{key.WriteAddress:X16} write_bytes={key.WriteSize} {FormatImageUploadStatistics(statistics)}");
        }

        foreach (var (_, statistics) in ranked.Skip(8))
        {
            _otherImageUploads.Count += statistics.Count;
            _otherImageUploads.SourceBytes += statistics.SourceBytes;
            _otherImageUploads.WatchTicks += statistics.WatchTicks;
            _otherImageUploads.SourceTicks += statistics.SourceTicks;
            _otherImageUploads.RecordTicks += statistics.RecordTicks;
        }

        if (_otherImageUploads.Count > 0)
        {
            Console.Error.WriteLine($"[PERF][IMAGE_UPLOAD] other=1 {FormatImageUploadStatistics(_otherImageUploads)}");
        }

        _imageUploads.Clear();
        _otherImageUploads = new ImageUploadStatistics();
    }
    private static long _windowStart = Stopwatch.GetTimestamp();
    // The render loop is single-threaded, so plain fields are enough and keep
    // the per-scope cost to two timestamp reads.
    [ThreadStatic] private static Phase _current;
    [ThreadStatic] private static long _lastTimestamp;
    [ThreadStatic] private static int _scopeDepth;
    [ThreadStatic] private static ThreadCounter[]? _threadTicks;
    [ThreadStatic] private static ThreadCounter[]? _threadEntries;

    private static class ResolveCounters
    {
        internal static readonly ThreadCounter[] Ticks = Enumerable.Range(0, (int)Phase.Count).Select(static _ => new ThreadCounter()).ToArray();
        internal static readonly ThreadCounter[] Entries = Enumerable.Range(0, (int)Phase.Count).Select(static _ => new ThreadCounter()).ToArray();
    }

    internal static void AttachResolveWorker()
    {
        if (!Enabled)
        {
            return;
        }

        _threadTicks = ResolveCounters.Ticks;
        _threadEntries = ResolveCounters.Entries;
        _current = Phase.IdleNoQueuedWork;
        _lastTimestamp = Stopwatch.GetTimestamp();
        _scopeDepth = 1;
    }

    internal static void ReportResolveWorker(double seconds, long frames)
    {
        var parts = new List<string>();
        for (var index = 0; index < (int)Phase.Count; index++)
        {
            var ticks = ResolveCounters.Ticks[index].Take();
            var entries = ResolveCounters.Entries[index].Take();
            if (ticks > 0)
            {
                parts.Add(FormattableString.Invariant($"{(Phase)index}={ticks * 1000.0 / Stopwatch.Frequency:F2}ms/n{entries}"));
            }
        }

        Console.Error.WriteLine(FormattableString.Invariant($"[PERF][RESOLVE_MS] window_s={seconds:F1} frames={frames} ") + string.Join(" ", parts));
    }

    internal readonly ref struct Scope
    {
        private readonly Phase _previous;
        private readonly bool _active;

        internal Scope(Phase previous)
        {
            _previous = previous;
            _active = true;
        }

        public void Dispose()
        {
            if (!_active)
            {
                return;
            }

            Charge(_previous);
            _scopeDepth--;
        }

        // Switch sequential work in this scope. Nested scopes must finish first.
        public void SwitchPhase(Phase phase)
        {
            if (!_active)
            {
                return;
            }

            Charge(phase);
            if (_threadEntries is { } threadEntries)
            {
                threadEntries[(int)phase].Increment();
            }
            else
            {
                _entries[(int)phase]++;
            }
        }
    }

    public static Scope Measure(Phase phase)
    {
        if (!Enabled)
        {
            return default;
        }

        var previous = Charge(phase);
        _scopeDepth++;
        if (_threadEntries is { } threadEntries)
        {
            threadEntries[(int)phase].Increment();
        }
        else
        {
            _entries[(int)phase]++;
        }

        return new Scope(previous);
    }

    // Cache calls on other threads must not enter the render-thread counters.
    // Check the switch first to avoid thread-local storage allocation when profiling is disabled.
    internal static Scope MeasureDetail(Phase phase) =>
        Enabled && _scopeDepth > 0 ? Measure(phase) : default;

    internal static bool DetailMeasurementsEnabled => Enabled && _scopeDepth > 0;

    /// <summary>
    /// Closes out the running phase and switches to <paramref name="next"/>,
    /// returning the phase that was running.
    /// </summary>
    private static Phase Charge(Phase next)
    {
        var now = Stopwatch.GetTimestamp();
        var previous = _current;
        if (_lastTimestamp != 0)
        {
            if (_threadTicks is { } threadTicks)
            {
                threadTicks[(int)previous].Add(now - _lastTimestamp);
            }
            else
            {
                _ticks[(int)previous] += now - _lastTimestamp;
            }

            if (FrameTraceEnabled && _threadTicks is null)
            {
                _framePhaseTicks[(int)previous] += now - _lastTimestamp;
            }
        }

        _lastTimestamp = now;
        _current = next;
        return previous;
    }

    /// <summary>Called once per presented frame; also drives the report.</summary>
    public static void RecordFrame()
    {
        if (!Enabled)
        {
            return;
        }

        _frames++;
        Charge(_current);
        var now = Stopwatch.GetTimestamp();
        if (FrameTraceEnabled)
        {
            var traceOffset = (int)(_frameTraceCount % FrameTraceCapacity) * ((int)Phase.Count + 4);
            _frameTrace[traceOffset] = now;
            _frameTrace[traceOffset + 1] = _previousFrameTimestamp == 0 ? 0 : now - _previousFrameTimestamp;
            _frameTrace[traceOffset + 2] = Interlocked.Read(ref _lastSubmissionTimestamp);
            _frameTrace[traceOffset + 3] = Interlocked.Read(ref _submissionCount);
            Array.Copy(_framePhaseTicks, 0, _frameTrace, traceOffset + 4, (int)Phase.Count);
            Array.Clear(_framePhaseTicks);
            _previousFrameTimestamp = now;
            _frameTraceCount++;
        }

        var elapsedTicks = now - _windowStart;
        if (elapsedTicks < _reportSeconds * Stopwatch.Frequency)
        {
            return;
        }

        _windowStart = now;
        var seconds = elapsedTicks / (double)Stopwatch.Frequency;
        var frames = _frames;
        _frames = 0;

        var parts = new List<(Phase Phase, double Percent, long Entries, double Milliseconds)>((int)Phase.Count);
        var accounted = 0L;
        for (var index = 0; index < (int)Phase.Count; index++)
        {
            var phaseTicks = _ticks[index];
            _ticks[index] = 0;
            var entries = _entries[index];
            _entries[index] = 0;
            accounted += phaseTicks;
            if (phaseTicks <= 0)
            {
                continue;
            }

            parts.Add(((Phase)index, phaseTicks * 100.0 / elapsedTicks, entries,
                phaseTicks * 1000.0 / Stopwatch.Frequency));
        }

        parts.Sort(static (left, right) => right.Percent.CompareTo(left.Percent));
        Console.Error.WriteLine(
            $"[PERF][RENDER] {seconds:F1}s fps={frames / seconds:F1} " +
            $"covered={accounted * 100.0 / elapsedTicks:F0}% " +
            string.Join(
                " ",
                parts.Select(part =>
                    $"{part.Phase}={part.Percent:F1}%" +
                    (part.Entries > 0 ? $"/n{part.Entries}" : string.Empty))));

        Console.Error.WriteLine(
            $"[PERF][RENDER_MS] window_s={seconds:F1} frames={frames} " +
            string.Join(" ", parts.Select(part => $"{part.Phase}={part.Milliseconds:F2}ms/n{part.Entries}")));

        GpuWaitSiteProfile.Report();
        PublicationWaitProfile.Report();
        ComputeCompileProfile.Report();
        SharpEmu.ShaderCompiler.Vulkan.ShaderTranslationProfile.Report();
        SharpEmu.Libs.Diagnostics.SubmitSiteTally.Report();
        SharpEmu.Libs.Diagnostics.PromotionSiteTally.Report();
        ReportImageUploads();
        BufferUploadProfile.Report();
        if (SharpEmu.Libs.Gpu.Rendering.TessellationProfile.TakeReport() is { } tessellationReport)
        {
            Console.Error.WriteLine(tessellationReport);
        }
        Console.Error.WriteLine(BufferUploadProfile.TakeTotalsReport());
        Console.Error.WriteLine(BufferUploadProfile.TakeDirtyTrackingReport());
        Console.Error.WriteLine(BufferUploadProfile.TakeSyncPointReport());
        Console.Error.WriteLine("[PERF][MATERIALIZE] " + SharpEmu.ShaderCompiler.Resources.MaterializationTally.TakeReport());
        Console.Error.WriteLine(SharpEmu.ShaderCompiler.Resources.ResourceMaterializationCache.TakeReport());
        Console.Error.WriteLine(SharpEmu.ShaderCompiler.Resources.ResourceMaterializationCache.TakeOutcomeReport());
        Console.Error.WriteLine(SharpEmu.Libs.Gpu.Buffers.GuestBufferCache.TakeAsyncReadbackReport());
        Console.Error.WriteLine(SharpEmu.Libs.Gpu.Vulkan.GpuSyncProfile.TakeReport());
        Console.Error.WriteLine(SharpEmu.Libs.Gpu.Vulkan.BarrierTally.TakeReport());
        Console.Error.WriteLine(SharpEmu.Libs.Gpu.Rendering.PendingGpuWrites.TakeReport());
        Console.Error.WriteLine(SharpEmu.Libs.Diagnostics.CommandThreadTally.TakeReport());
        if (SharpEmu.Libs.Ampr.AmprExports.TakeIoReport() is { } amprReport)
        {
            Console.Error.WriteLine(amprReport);
        }
        if (SharpEmu.Libs.Gpu.Pipelines.UnavailableProgramTally.TakeReport() is { } unavailableReport)
        {
            Console.Error.WriteLine(unavailableReport);
        }
        Console.Error.WriteLine(SharpEmu.Libs.Diagnostics.DispatchRunTally.TakeReport());
        Console.Error.WriteLine(SharpEmu.Libs.Agc.AgcExports.TakeResolvePoolReport());
        SharpEmu.Libs.Agc.DcbParseProfile.TryReport();
        Console.Error.WriteLine(SharpEmu.Libs.Diagnostics.PacketHandlerTally.TakeReport());
        Console.Error.WriteLine(SharpEmu.Libs.Gpu.Pipelines.ComputeTickets.TakeReport());
        Console.Error.WriteLine(SharpEmu.Libs.Gpu.Pipelines.ShaderPipelineCache.TakeKeptProgramsReport());
        Console.Error.WriteLine(SharpEmu.Libs.Gpu.Pipelines.ShaderPipelineCache.TakeFastPathReport());
        Console.Error.WriteLine(SharpEmu.Libs.Gpu.Pipelines.ShaderPipelineCache.TakeCpuKernelReport());
        Console.Error.WriteLine(SharpEmu.Libs.Gpu.GpuCommands.GpuCommandInterpreter.TakePredicationReport());
        Console.Error.WriteLine(VulkanVideoPresenter.TakeSliceReport());
        if (SharpEmu.Libs.Agc.AgcExports.DirectDrawsEnabled) Console.Error.WriteLine(VulkanVideoPresenter.TakeDirectReport());
        Console.Error.WriteLine(VulkanVideoPresenter.TakeStagePreparationReport());
        Console.Error.WriteLine(SharpEmu.Libs.Gpu.Buffers.ContentUploadArena.TakeReport());
        Console.Error.WriteLine(SharpEmu.Libs.Gpu.Rendering.MeshIndexGroupCache.TakeReport());
        ReportResolveWorker(seconds, frames);
        Console.Error.WriteLine(SharpEmu.Libs.Gpu.Images.GuestImageCache.TakeLookupReport());
        Console.Error.WriteLine(SharpEmu.Libs.Gpu.Images.GuestImageCache.TakeDccReport());
        SharpEmu.ShaderCompiler.Resources.ResourceMaterializationProfile.WriteReport();
        DescriptorStallProfile.WriteReport();
        SharpEmu.Libs.Diagnostics.AgcRegisterPacketProfile.WriteReport();
        SharpEmu.HLE.GpuMemory.GpuMemoryAccessProfile.WriteReport();
        WindowPollProfile.Report();
        SharpEmu.HLE.GuestMemory.GuestMemoryProfile.WriteReport();
        var commandReads = new List<string>();
        for (var index = 0; index < (int)CommandReadKind.Count; index++)
        {
            if (_commandReadCalls[index] != 0)
            {
                commandReads.Add($"{(CommandReadKind)index}={_commandReadCalls[index]}/bytes{_commandReadBytes[index]}");
            }
            _commandReadCalls[index] = 0;
            _commandReadBytes[index] = 0;
        }
        if (commandReads.Count != 0)
        {
            Console.Error.WriteLine($"[PERF][COMMAND_READS] window_s={seconds:F1} {string.Join(" ", commandReads)} " +
                FormattableString.Invariant($"clean_hits={Interlocked.Exchange(ref _cleanReadHits, 0)} clean_misses={Interlocked.Exchange(ref _cleanReadMisses, 0)} ") +
                FormattableString.Invariant($"gpu_version_bumps={SharpEmu.Libs.Gpu.Buffers.GuestBufferCache.TakeGpuVersionBumps()}"));
        }
    }

}
