// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using BindingLayout = SharpEmu.ShaderCompiler.Resources.BindingLayout;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Rendering.RenderExecutorFixtures;

namespace SharpEmu.Libs.Tests.Gpu.Rendering;

// Dispatches over a recording host: initiator decode, thread dimensions, both clear consumers and the tail.
[Collection(SchedulingStateCollection.Name)]
public sealed class RenderExecutorComputeTests : IDisposable
{
    private const ulong MetadataAddress = RecordingRenderHost.MemoryBase + 0x60_0000;
    private const uint ClearInitiator = 0x61;
    private const uint ClearValue = 0x8080_8080;

    private readonly RecordingRenderHost _host = new();
    private readonly FakePipelineProvider _pipelines = new();
    private readonly RenderExecutor _executor;
    private readonly FatalScope _fatal = new();

    public RenderExecutorComputeTests() => _executor = new RenderExecutor(_host, _pipelines);

    public void Dispose() => _fatal.Dispose();

    [Fact]
    public void FrontendImageCopyFallbackRunsOnlyWhenTheCommandIsRecorded()
    {
        var fallbackCalls = 0;
        _pipelines.Compute = new ComputeProgram
        {
            ImageCopy = new(default, default, () =>
            {
                fallbackCalls++;
                return new ComputeProgram { Consumed = true };
            }),
        };
        var sink = new CapturedDispatch();
        var resolver = new RenderExecutor(_host, _pipelines, sink);
        resolver.Dispatch(5, Banks(), 1, 1, 1, 0x41);
        Assert.Equal(0, fallbackCalls);
        Assert.NotNull(sink.Command);
        Assert.False(sink.Command.Skipped);
        var recorder = new RenderRecorder(_host, _pipelines, true, returnsRecords: false);
        recorder.Record(sink.Command);
        Assert.Equal(1, fallbackCalls);
    }

    private sealed class CapturedDispatch : IResolvedCommandSink
    {
        public ResolvedDispatch? Command;
        public long NextSequence() => 1;
        public void Record(ResolvedDraw record) => throw new InvalidOperationException();
        public void Record(ResolvedDispatch record) => Command = record;
    }

    // A dispatch queued for the render thread starts its pipeline compile when it resolves, so the compiles of queued
    // dispatches overlap instead of starting one at a time as the recorder reaches them.
    [Fact]
    public void QueuedDispatch_StartsItsPipelineCompileBeforeItIsRecorded()
    {
        _pipelines.PendingComputeCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task;
        var sink = new CapturedDispatch();
        var resolver = new RenderExecutor(_host, _pipelines, sink);
        resolver.Dispatch(5, Banks(), 4, 2, 1, 0x41);
        Assert.NotNull(sink.Command);
        Assert.Equal(0, _pipelines.ComputePipelineAttempts);
        resolver.StartComputePipeline(sink.Command);
        Assert.Equal(1, _pipelines.ComputePipelineAttempts);
        // Through the provider's start, which compiles only when the provider compiles asynchronously.
        Assert.Equal(1, _pipelines.ComputePipelineStarts);

        // A dispatch rebound on a worker starts its compile as it resolves.
        Assert.NotNull(resolver.ResolveDeferredDispatch(6, Banks().Shader.Compute, 4, 2, 1, 0x41, _pipelines.Compute, serialOnly: false));
        Assert.Equal(2, _pipelines.ComputePipelineAttempts);
        Assert.Equal(2, _pipelines.ComputePipelineStarts);
        Assert.DoesNotContain("preparation_begin", _host.Calls);
    }

    [Fact]
    public void CompletedPipeline_RetriesPublicationBeforeDispatch()
    {
        _pipelines.PendingComputeCompletion = Task.CompletedTask;
        _executor.Dispatch(5, Banks(), 4, 2, 1, 0x41);
        Assert.Equal(2, _pipelines.ComputePipelineAttempts);
        AssertDispatched(4, 2, 1);
    }

    [Fact]
    public void FailedPipeline_PropagatesAndEndsPreparationWithoutDispatch()
    {
        var failure = new InvalidOperationException("Compile failed.");
        _pipelines.PendingComputeCompletion = Task.FromException(failure);
        Assert.Same(failure, Assert.Throws<InvalidOperationException>(() =>
            _executor.Dispatch(5, Banks(), 4, 2, 1, 0x41)));
        AssertNotDispatched();
        Assert.Contains("preparation_end", _host.Calls);
        Assert.Equal(1, _pipelines.ComputePipelineAttempts);
    }

    [Fact]
    public async Task PendingPipeline_WaitsWithoutPolling()
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _pipelines.PendingComputeCompletion = completion.Task;
        _pipelines.CompletionRequested = () => requested.TrySetResult();
        var dispatch = Task.Run(() => _executor.Dispatch(5, Banks(), 4, 2, 1, 0x41));
        try
        {
            await requested.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(dispatch.IsCompleted);
            Assert.Equal(1, _pipelines.ComputePipelineAttempts);
        }
        finally
        {
            completion.TrySetResult();
            await dispatch.WaitAsync(TimeSpan.FromSeconds(10));
        }
        Assert.Equal(2, _pipelines.ComputePipelineAttempts);
        AssertDispatched(4, 2, 1);
    }

    [Fact]
    public void AnIndirectDispatchWaitsForItsPipelineOnlyWhenItRunsGroups()
    {
        const ulong counts = RecordingRenderHost.MemoryBase + 0x60_0000;
        _pipelines.PendingComputeCompletion = Task.FromException(new InvalidOperationException("Waited."));
        _executor.Dispatch(5, Banks(), 0, 0, 0, 0x41, counts);
        AssertNotDispatched();

        Assert.True(_host.GuestMemory.TryWrite(counts, [4, 0, 0, 0, 2, 0, 0, 0, 1, 0, 0, 0]));
        Assert.Throws<InvalidOperationException>(() => _executor.Dispatch(6, Banks(), 0, 0, 0, 0x41, counts));
    }

    // A program linked with its callees can take the driver minutes to compile: its dispatch is skipped while the module
    // compiles, before any command is recorded for it, and runs once the module is ready.
    [Fact]
    public void LinkedProgram_SkipsItsDispatchWhileTheModuleCompiles()
    {
        // With no linked compile wait, the dispatch is skipped at once.
        _executor.LinkedCompileWait = 0;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _pipelines.PendingComputeCompletion = completion.Task;
        var program = new ShaderProgramInfo { Stage = ShaderStageKind.Compute, Hash = 0x1234, Bindings = new BindingLayout { CallTargetCount = 1 } };
        _pipelines.Compute = ComputeProgram(Stage(program));
        _executor.Dispatch(5, Banks(), 4, 2, 1, 0x41);
        AssertNotDispatched();
        Assert.Equal(1, _pipelines.ComputePipelineAttempts);
        Assert.DoesNotContain("preparation_begin", _host.Calls);
        Assert.DoesNotContain("reset_bindings", _host.Calls);
        Assert.StartsWith("debug DispatchDirect", _host.Calls[^1]);

        completion.SetResult();
        _executor.Dispatch(6, Banks(), 4, 2, 1, 0x41);
        AssertDispatched(4, 2, 1);
    }

    [Fact]
    public void LinkedProgram_WaitsForAModuleThatCompilesWithinTheBound()
    {
        _executor.LinkedCompileWait = System.Diagnostics.Stopwatch.Frequency * 5;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _pipelines.PendingComputeCompletion = completion.Task;
        var program = new ShaderProgramInfo { Stage = ShaderStageKind.Compute, Hash = 0x1235, Bindings = new BindingLayout { CallTargetCount = 1 } };
        _pipelines.Compute = ComputeProgram(Stage(program));
        _ = Task.Run(async () =>
        {
            await Task.Delay(50);
            completion.SetResult();
        });
        _executor.Dispatch(5, Banks(), 4, 2, 1, 0x41);
        AssertDispatched(4, 2, 1);
    }

    // What a skipped dispatch would have set up is missing for the rest of the session.
    [Fact]
    public void LinkedProgram_WithASmallModuleWaitsLongerThanTheBound()
    {
        _executor.LinkedCompileWait = System.Diagnostics.Stopwatch.Frequency / 100;
        _pipelines.SmallModules = true;
        _pipelines.PendingComputeCompletion = Task.Delay(200);
        var program = new ShaderProgramInfo { Stage = ShaderStageKind.Compute, Hash = 0x123B, Bindings = new BindingLayout { CallTargetCount = 1 } };
        _pipelines.Compute = ComputeProgram(Stage(program));
        _executor.Dispatch(5, Banks(), 4, 2, 1, 0x41);
        AssertDispatched(4, 2, 1);
    }

    [Fact]
    public void LinkedProgram_WithASmallModuleThatIsHeldBackIsSkippedAtOnce()
    {
        _executor.LinkedCompileWait = System.Diagnostics.Stopwatch.Frequency / 100;
        _executor.SlowLinkedCompileRecordTicks = System.Diagnostics.Stopwatch.Frequency * 5;
        _pipelines.SmallModules = true;
        _pipelines.PendingComputeCompletion = new TaskCompletionSource().Task;
        _pipelines.HeldBack = Task.Delay(100);
        var program = new ShaderProgramInfo { Stage = ShaderStageKind.Compute, Hash = 0x123C, Bindings = new BindingLayout { CallTargetCount = 1 } };
        _pipelines.Compute = ComputeProgram(Stage(program));
        _executor.Dispatch(5, Banks(), 4, 2, 1, 0x41);
        AssertNotDispatched();
        Assert.Empty(_pipelines.RecordedLinkedCompiles);
    }

    [Fact]
    public void LinkedProgram_WhoseCompileOutlastsTheBoundIsSkippedWithoutAnotherWait()
    {
        _executor.LinkedCompileWait = System.Diagnostics.Stopwatch.Frequency / 20;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _pipelines.PendingComputeCompletion = completion.Task;
        var program = new ShaderProgramInfo { Stage = ShaderStageKind.Compute, Hash = 0x1236, Bindings = new BindingLayout { CallTargetCount = 1 } };
        _pipelines.Compute = ComputeProgram(Stage(program));
        _executor.Dispatch(5, Banks(), 4, 2, 1, 0x41);
        AssertNotDispatched();
        var attempts = _pipelines.ComputePipelineAttempts;
        Assert.True(attempts > 1);

        _executor.Dispatch(6, Banks(), 4, 2, 1, 0x41);
        AssertNotDispatched();
        Assert.Equal(attempts + 1, _pipelines.ComputePipelineAttempts);

        completion.SetResult();
        _executor.Dispatch(7, Banks(), 4, 2, 1, 0x41);
        AssertDispatched(4, 2, 1);
    }

    [Fact]
    public void LinkedProgram_KnownToCompileForMinutes_WaitsOnlyTheShortBound()
    {
        // A session recorded the program slow, so the 5 s bound is not spent on a compile that outlasts it.
        _executor.LinkedCompileWait = System.Diagnostics.Stopwatch.Frequency * 5;
        _executor.KnownSlowLinkedCompileWait = System.Diagnostics.Stopwatch.Frequency / 20;
        _pipelines.PendingComputeCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task;
        var program = new ShaderProgramInfo { Stage = ShaderStageKind.Compute, Hash = 0x1237, Bindings = new BindingLayout { CallTargetCount = 1 } };
        _pipelines.SlowLinkedPrograms.Add(program.Hash);
        _pipelines.Compute = ComputeProgram(Stage(program));
        _executor.SlowLinkedCompileRecordTicks = System.Diagnostics.Stopwatch.Frequency / 10;
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        _executor.Dispatch(5, Banks(), 4, 2, 1, 0x41);
        AssertNotDispatched();
        Assert.True(System.Diagnostics.Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(2));

        // Still compiling past the record threshold: already known, so nothing new is recorded.
        Thread.Sleep(150);
        _executor.Dispatch(6, Banks(), 4, 2, 1, 0x41);
        AssertNotDispatched();
        Assert.Empty(_pipelines.RecordedLinkedCompiles);
    }

    [Fact]
    public void LinkedProgram_KnownSlowButReadyWithinTheShortBound_IsDispatched()
    {
        // A module created from stored data is ready within the short bound: the dispatch runs and nothing is recorded.
        _executor.LinkedCompileWait = System.Diagnostics.Stopwatch.Frequency * 5;
        _executor.KnownSlowLinkedCompileWait = System.Diagnostics.Stopwatch.Frequency * 2;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _pipelines.PendingComputeCompletion = completion.Task;
        var program = new ShaderProgramInfo { Stage = ShaderStageKind.Compute, Hash = 0x1238, Bindings = new BindingLayout { CallTargetCount = 1 } };
        _pipelines.SlowLinkedPrograms.Add(program.Hash);
        _pipelines.Compute = ComputeProgram(Stage(program));
        _ = Task.Run(async () =>
        {
            await Task.Delay(20);
            completion.SetResult();
        });
        _executor.Dispatch(5, Banks(), 4, 2, 1, 0x41);
        AssertDispatched(4, 2, 1);
        Assert.Empty(_pipelines.RecordedLinkedCompiles);
    }

    [Fact]
    public void LinkedProgram_StillCompilingAfterTheRecordThreshold_IsRecordedSlowOnce()
    {
        _executor.LinkedCompileWait = System.Diagnostics.Stopwatch.Frequency / 50;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _pipelines.PendingComputeCompletion = completion.Task;
        var program = new ShaderProgramInfo { Stage = ShaderStageKind.Compute, Hash = 0x1239, Bindings = new BindingLayout { CallTargetCount = 1 } };
        _pipelines.Compute = ComputeProgram(Stage(program));
        _executor.Dispatch(5, Banks(), 4, 2, 1, 0x41);
        AssertNotDispatched();
        Assert.Empty(_pipelines.RecordedLinkedCompiles);

        _executor.SlowLinkedCompileRecordTicks = _executor.LinkedCompileWait;
        _executor.Dispatch(6, Banks(), 4, 2, 1, 0x41);
        _executor.Dispatch(7, Banks(), 4, 2, 1, 0x41);
        AssertNotDispatched();
        Assert.Equal(new[] { (program.Hash, true) }, _pipelines.RecordedLinkedCompiles);

        completion.SetResult();
        _executor.Dispatch(8, Banks(), 4, 2, 1, 0x41);
        AssertDispatched(4, 2, 1);
        Assert.Single(_pipelines.RecordedLinkedCompiles);
    }

    [Fact]
    public void LinkedProgram_KnownSlowWhoseCompileEndsWithinTheNormalBound_IsRecordedFastAgain()
    {
        _executor.LinkedCompileWait = System.Diagnostics.Stopwatch.Frequency * 5;
        _executor.KnownSlowLinkedCompileWait = System.Diagnostics.Stopwatch.Frequency / 50;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _pipelines.PendingComputeCompletion = completion.Task;
        var program = new ShaderProgramInfo { Stage = ShaderStageKind.Compute, Hash = 0x123A, Bindings = new BindingLayout { CallTargetCount = 1 } };
        _pipelines.SlowLinkedPrograms.Add(program.Hash);
        _pipelines.Compute = ComputeProgram(Stage(program));
        _executor.Dispatch(5, Banks(), 4, 2, 1, 0x41);
        AssertNotDispatched();

        completion.SetResult();
        _executor.Dispatch(6, Banks(), 4, 2, 1, 0x41);
        AssertDispatched(4, 2, 1);
        Assert.Equal(new[] { (program.Hash, false) }, _pipelines.RecordedLinkedCompiles);
    }

    private static BufferResourceInfo ClearResource(bool read = false, bool formatted = true, bool written = true, uint maxByteExtent = 16) =>
        new(read, written, false, formatted, false, maxByteExtent);

    private static uint[] ClearUserData(uint[] descriptor, uint value, uint last = ClearValue) => [descriptor[0], descriptor[1], descriptor[2], descriptor[3], value, value, value, last];

    // A dispatch shaped as the full-buffer fill kernel: 64 threads per group over every record.
    private void ConfigureClearKernel(uint records, BufferResourceInfo? resource = null, uint[]? descriptor = null, uint[]? userData = null, bool exclusiveOr = false)
    {
        descriptor ??= BufferDescriptor(MetadataAddress, 16, records);
        var program = Program(ShaderStageKind.Compute, buffers: [resource ?? ClearResource()], exclusiveOr: exclusiveOr);
        _pipelines.Compute = ComputeProgram(Stage(program, buffers: [descriptor], userData: userData ?? ClearUserData(descriptor, ClearValue)), threadDimensions: true);
    }

    private void AssertDispatched(uint x, uint y, uint z)
    {
        Assert.Contains($"dispatch {x} {y} {z}", _host.Calls);
        Assert.Contains("create_compute_pipeline", _pipelines.Calls);
    }

    private void AssertNotDispatched()
    {
        Assert.DoesNotContain(_host.Calls, c => c.StartsWith("dispatch", StringComparison.Ordinal));
        Assert.DoesNotContain("create_compute_pipeline", _pipelines.Calls);
    }

    [Fact]
    public void Dispatch_RecordsTheTailInOrder()
    {
        _executor.Dispatch(5, Banks(), 4, 2, 1, 0x41);

        var expected = new[]
        {
            "pending", "debug DispatchDirect 5 4 2 1 41 200020000", "end_rendering", "preparation_begin", "prepare_bindings Compute -> 1",
            "bind_resources 1", "commit Compute C1 [1]", "bind_pipeline Compute C1", "dispatch 4 2 1", "access_barrier", "preparation_end", "reset_bindings",
        };
        Assert.Equal(expected, _host.Calls);
        Assert.Equal(["get_compute_program threadDimensions=False", "create_compute_pipeline"], _pipelines.Calls);
    }

    [Fact]
    public void NullComputeShader_IsIgnoredBeforeTheProgramLookup()
    {
        var banks = Banks();
        banks.Shader.Compute.Address = 0;
        _executor.Dispatch(1, banks, 1, 1, 1, 0x41);

        Assert.Empty(_pipelines.Calls);
        Assert.DoesNotContain("end_rendering", _host.Calls);
    }

    [Theory]
    [InlineData(0u, 64u, 0u)]
    [InlineData(1u, 64u, 1u)]
    [InlineData(64u, 64u, 1u)]
    [InlineData(65u, 64u, 2u)]
    [InlineData(7u, 0u, 7u)]
    public void GroupsFromThreads_RoundsUpAndTreatsZeroGroupSizeAsOne(uint threads, uint groupSize, uint expected) =>
        Assert.Equal(expected, RenderExecutor.GroupsFromThreads(threads, groupSize));

    [Fact]
    public void ThreadDimensionInitiator_ConvertsThreadsToGroupsAndRecordsTheThreadCounts()
    {
        _pipelines.Compute = ComputeProgram(threadDimensions: true, threadsX: 8, threadsY: 8);
        var banks = Banks();
        banks.Shader.Compute.ThreadsX = 8;
        banks.Shader.Compute.ThreadsY = 8;
        _executor.Dispatch(1, banks, 100, 17, 1, 0x41 | (1u << 5));

        Assert.True(_pipelines.LastDispatchThreadDimensions);
        Assert.Equal((100u, 17u, 1u), (_pipelines.Compute.Input.DispatchThreadsX, _pipelines.Compute.Input.DispatchThreadsY, _pipelines.Compute.Input.DispatchThreadsZ));
        AssertDispatched(13, 3, 1);
    }

    [Theory]
    [InlineData(0u, 1u, 1u, 0x41u, 0ul)]
    [InlineData(4u, 0u, 1u, 0x41u, 0ul)]
    [InlineData(4u, 1u, 0u, 0x41u, 0ul)]
    [InlineData(0u, 1u, 1u, 0x61u, 0ul)]
    [InlineData(4u, 0u, 1u, 0x61u, 0ul)]
    [InlineData(4u, 1u, 0u, 0x61u, 0ul)]
    [InlineData(0u, 1u, 1u, 0x61u, 0x1000ul)]
    public void ZeroSizedDispatch_IsSkippedBeforeProgramLookupAndClearOperations(
        uint groupsX, uint groupsY, uint groupsZ, uint initiator, ulong indirectArgumentsAddress)
    {
        ConfigureClearKernel(0);
        _host.ClearableMetadata.Add(MetadataAddress);
        _executor.Dispatch(1, Banks(), groupsX, groupsY, groupsZ, initiator, indirectArgumentsAddress);

        AssertNotDispatched();
        Assert.Empty(_pipelines.Calls);
        Assert.Equal(2, _host.Calls.Count);
        Assert.Equal("pending", _host.Calls[0]);
        Assert.StartsWith("debug DispatchDirect", _host.Calls[1]);
        Assert.DoesNotContain("end_rendering", _host.Calls);
        Assert.DoesNotContain("reset_bindings", _host.Calls);
    }

    [Fact]
    public void IndirectGroupDispatch_DoesNotTreatPlaceholderCountsAsAnEmptyDispatch()
    {
        _executor.Dispatch(1, Banks(), 0, 0, 0, 0x41, 0x1000);

        Assert.Contains("create_compute_pipeline", _pipelines.Calls);
    }

    [Fact]
    public void ThreadDimensionInitiator_WithNoThreads_IsSkippedBeforeTheProgramLookup()
    {
        var banks = Banks();
        banks.Shader.Compute.ThreadsX = 8;
        _executor.Dispatch(1, banks, 0, 17, 1, 0x41 | (1u << 5));

        AssertNotDispatched();
        Assert.Empty(_pipelines.Calls);
        Assert.Equal(0, _host.PreparationsOpened);
    }

    [Fact]
    public void StorageWrites_InsertTheHazardBarrierBeforeThePipelineBind()
    {
        var written = new BufferResourceInfo(false, true, false, false, false, 4);
        _pipelines.Compute = ComputeProgram(Stage(Program(ShaderStageKind.Compute, buffers: [written]), buffers: [BufferDescriptor(VertexBase, 4, 16)]));
        _executor.Dispatch(1, Banks(), 1, 1, 1, 0x41);
        Assert.True(_host.Calls.IndexOf("write_hazard_barrier") < _host.Calls.IndexOf("bind_pipeline Compute C1"));

        _host.Calls.Clear();
        _pipelines.Compute = ComputeProgram(Stage(Program(ShaderStageKind.Compute, images: [new ImageResourceInfo(ImageResourceClass.Storage, true)])));
        _executor.Dispatch(1, Banks(), 1, 1, 1, 0x41);
        Assert.Contains("write_hazard_barrier", _host.Calls);

        _host.Calls.Clear();
        _pipelines.Compute = ComputeProgram(Stage(Program(ShaderStageKind.Compute, images: [new ImageResourceInfo(ImageResourceClass.Sampled, true)])));
        _executor.Dispatch(1, Banks(), 1, 1, 1, 0x41);
        Assert.DoesNotContain("write_hazard_barrier", _host.Calls);
    }

    [Fact]
    public void Preparation_IsReleasedWhenTheDispatchFailsInsideTheScope()
    {
        _host.FailPrepareBindings = true;
        Assert.Throws<RenderExecutorFatalException>(() => _executor.Dispatch(1, Banks(), 1, 1, 1, 0x41));

        Assert.Equal("preparation_end", _host.Calls[^1]);
        Assert.Equal((0, 1), (_host.PreparationDepth, _host.PreparationsOpened));
        Assert.DoesNotContain(_host.Calls, c => c.StartsWith("dispatch", StringComparison.Ordinal));
    }

    [Fact]
    public void Preparation_IsNotOpenedForAConsumedOrSkippedDispatch()
    {
        _host.ClearableImages.Add(MetadataAddress);
        ConfigureClearKernel(256);
        _executor.Dispatch(1, Banks(), 256, 1, 1, ClearInitiator);
        _executor.Dispatch(2, Banks(), 4, 0, 1, 0x41);

        Assert.Equal(0, _host.PreparationsOpened);
    }

    [Fact]
    public void DeviceAddresses_ArePreparedBetweenPreparationAndBinding()
    {
        _pipelines.Compute = ComputeProgram(Stage(Program(ShaderStageKind.Compute, usesDeviceAddresses: true)));
        _executor.Dispatch(1, Banks(), 1, 1, 1, 0x41);

        var prepare = _host.Calls.IndexOf("prepare_bindings Compute -> 1");
        var addresses = _host.Calls.IndexOf("prepare_device_addresses");
        var bind = _host.Calls.IndexOf("bind_resources 1");
        Assert.True(prepare < addresses && addresses < bind);
    }

    [Fact]
    public void FullUniformClear_ReachesTheImageClearWithTheExactRangeAndValue()
    {
        _host.ClearableImages.Add(MetadataAddress);
        ConfigureClearKernel(256);
        _executor.Dispatch(1, Banks(), 256, 1, 1, ClearInitiator);

        Assert.Contains($"clear_image {MetadataAddress:X} 1000 {ClearValue:X8}", _host.Calls);
        Assert.Contains("reset_bindings", _host.Calls);
        AssertNotDispatched();
        Assert.DoesNotContain(_host.Calls, c => c.StartsWith("absorb_dcc", StringComparison.Ordinal));
    }

    [Fact]
    public void ImageClear_DecodesOnlyTheFullDispatchShape()
    {
        ConfigureClearKernel(256);
        var input = _pipelines.Compute.Input;
        input.DispatchThreadsX = 256;
        input.DispatchThreadsY = 1;
        input.DispatchThreadsZ = 1;

        var clear = _executor.TryDecodeImageClear(input, 256, 1, 1, ClearInitiator);
        Assert.NotNull(clear);
        Assert.Equal((MetadataAddress, ClearValue, 0x1000ul), (clear.Value.Descriptor.Address, clear.Value.PackedClear, clear.Value.Size));

        Assert.Null(_executor.TryDecodeImageClear(input, 256, 1, 1, 0x41));
        Assert.Null(_executor.TryDecodeImageClear(input, 256, 2, 1, ClearInitiator));
        Assert.Null(_executor.TryDecodeImageClear(input, 255, 1, 1, ClearInitiator));
        input.DispatchThreadsX = 128;
        Assert.Null(_executor.TryDecodeImageClear(input, 256, 1, 1, ClearInitiator));
    }

    // AGC's fill kernel: s_buffer_load_dword the value from a one-record buffer, store it per thread.
    private void ConfigureLoadedValueFill(uint records, ulong valueAddress, uint value)
    {
        Span<byte> bytes = stackalloc byte[sizeof(uint)];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);
        Assert.True(_host.GuestMemory.TryWrite(valueAddress, bytes));
        var target = BufferDescriptor(MetadataAddress, 4, records, format: BufferDescriptorWords.Format32UInt);
        var source = BufferDescriptor(valueAddress, 0, 1);
        var program = Program(ShaderStageKind.Compute, buffers:
        [
            new BufferResourceInfo(Read: true, Written: false, Atomic: false, Formatted: false, Scalar: true, MaxByteExtent: 4),
            ClearResource(maxByteExtent: 4),
        ]);
        _pipelines.Compute = ComputeProgram(Stage(program, buffers: [source, target], userData: [.. target, .. source]));
    }

    [Fact]
    public void LoadedValueFill_DecodesWithTheValueReadFromItsSourceBuffer()
    {
        const ulong valueAddress = RecordingRenderHost.MemoryBase + 0x70_0000;
        ConfigureLoadedValueFill(128 * 64, valueAddress, 0x4040_4040);

        var clear = _executor.TryDecodeImageClear(_pipelines.Compute.Input, 128, 1, 1, 0x41);
        Assert.NotNull(clear);
        Assert.Equal((MetadataAddress, 0x4040_4040u, 0x8000ul), (clear.Value.Descriptor.Address, clear.Value.PackedClear, clear.Value.Size));

        // The dispatch must cover exactly one record per thread.
        Assert.Null(_executor.TryDecodeImageClear(_pipelines.Compute.Input, 127, 1, 1, 0x41));
        Assert.Null(_executor.TryDecodeImageClear(_pipelines.Compute.Input, 128, 2, 1, 0x41));
    }

    [Fact]
    public void DifferentPatternDwords_RefuseTheClearAndRunTheDispatch()
    {
        _host.ClearableImages.Add(MetadataAddress);
        var descriptor = BufferDescriptor(MetadataAddress, 16, 256);
        ConfigureClearKernel(256, descriptor: descriptor, userData: ClearUserData(descriptor, ClearValue, last: ClearValue + 1));
        _executor.Dispatch(1, Banks(), 256, 1, 1, ClearInitiator);

        Assert.DoesNotContain(_host.Calls, c => c.StartsWith("clear_image", StringComparison.Ordinal));
        AssertDispatched(4, 1, 1);
    }

    [Fact]
    public void PartialDispatch_RefusesTheClearAndRunsTheDispatch()
    {
        _host.ClearableImages.Add(MetadataAddress);
        ConfigureClearKernel(256);
        _executor.Dispatch(1, Banks(), 128, 1, 1, ClearInitiator);

        Assert.DoesNotContain(_host.Calls, c => c.StartsWith("clear_image", StringComparison.Ordinal));
        AssertDispatched(2, 1, 1);
    }

    public static TheoryData<string, BufferResourceInfo, uint[]> RefusedClearShapes => new()
    {
        { "read-modify-write", ClearResource(read: true), BufferDescriptor(MetadataAddress, 16, 256) },
        { "unformatted", ClearResource(formatted: false), BufferDescriptor(MetadataAddress, 16, 256) },
        { "narrow extent", ClearResource(maxByteExtent: 4), BufferDescriptor(MetadataAddress, 16, 256) },
        { "stride mismatch", ClearResource(), BufferDescriptor(MetadataAddress, 8, 256) },
        { "other format", ClearResource(), BufferDescriptor(MetadataAddress, 16, 256, format: 10) },
        { "swizzled", ClearResource(), BufferDescriptor(MetadataAddress, 16, 256, swizzle: true) },
        { "thread id added", ClearResource(), BufferDescriptor(MetadataAddress, 16, 256, addThreadId: true) },
    };

    [Theory]
    [MemberData(nameof(RefusedClearShapes))]
    public void OtherKernelShapes_RefuseTheClear(string shape, BufferResourceInfo resource, uint[] descriptor)
    {
        _host.ClearableImages.Add(MetadataAddress);
        ConfigureClearKernel(256, resource, descriptor, ClearUserData(descriptor, ClearValue));
        _executor.Dispatch(1, Banks(), 256, 1, 1, ClearInitiator);

        Assert.True(!_host.Calls.Exists(c => c.StartsWith("clear_image", StringComparison.Ordinal)), shape);
        Assert.Contains(_host.Calls, c => c.StartsWith("dispatch ", StringComparison.Ordinal));
    }

    [Fact]
    public void UnregisteredMetadataAddress_TakesThePendingPathAndStillDispatches()
    {
        ConfigureClearKernel(256);
        _executor.Dispatch(1, Banks(), 256, 1, 1, ClearInitiator);

        Assert.Contains($"clear_image {MetadataAddress:X} 1000 {ClearValue:X8}", _host.Calls);
        Assert.Contains($"absorb_dcc {MetadataAddress:X} 1000 {ClearValue:X8}", _host.Calls);
        Assert.Contains($"fill_dcc {MetadataAddress:X} 1000 {ClearValue:X8}", _host.Calls);
        AssertDispatched(4, 1, 1);
    }

    // A pending surface's metadata the host knows is filled there: as a dispatch it would be GPU-written
    // and read back at every later bind.
    [Fact]
    public void PendingMetadataTheHostKnows_IsFilledOnTheHost()
    {
        _host.HostFillableDcc.Add(MetadataAddress);
        ConfigureClearKernel(256);
        _executor.Dispatch(1, Banks(), 256, 1, 1, ClearInitiator);

        Assert.Contains($"absorb_dcc {MetadataAddress:X} 1000 {ClearValue:X8}", _host.Calls);
        Assert.Contains($"fill_dcc {MetadataAddress:X} 1000 {ClearValue:X8}", _host.Calls);
        AssertNotDispatched();
        Assert.Contains("reset_bindings", _host.Calls);
    }

    [Fact]
    public void RegisteredDccAddress_ConsumesTheFillAndRecordsNothing()
    {
        _host.RegisteredDcc.Add(MetadataAddress);
        ConfigureClearKernel(256);
        _executor.Dispatch(1, Banks(), 256, 1, 1, ClearInitiator);

        Assert.Contains($"absorb_dcc {MetadataAddress:X} 1000 {ClearValue:X8}", _host.Calls);
        AssertNotDispatched();
        Assert.DoesNotContain("end_rendering", _host.Calls);
        Assert.Contains("reset_bindings", _host.Calls);
    }

    [Fact]
    public void MetadataClear_ConsumesAWrittenBufferOverClearableMetadata()
    {
        _host.MetadataAddresses.Add(MetadataAddress);
        _host.ClearableMetadata.Add(MetadataAddress);
        var written = new BufferResourceInfo(false, true, false, false, false, 4);
        _pipelines.Compute = ComputeProgram(Stage(Program(ShaderStageKind.Compute, buffers: [written]), buffers: [BufferDescriptor(MetadataAddress, 4, 16)]));
        _executor.Dispatch(1, Banks(), 4, 1, 1, 0x41);

        Assert.Contains($"clear_metadata {MetadataAddress:X}", _host.Calls);
        AssertNotDispatched();
        Assert.Contains("reset_bindings", _host.Calls);
    }

    [Fact]
    public void MetadataClear_RefusesAReadModifyWriteKernelOverMetadata()
    {
        _host.MetadataAddresses.Add(MetadataAddress);
        _host.ClearableMetadata.Add(MetadataAddress);
        var readWrite = new BufferResourceInfo(true, true, false, false, false, 4);
        _pipelines.Compute = ComputeProgram(Stage(Program(ShaderStageKind.Compute, buffers: [readWrite]), buffers: [BufferDescriptor(MetadataAddress, 4, 16)]));
        _executor.Dispatch(1, Banks(), 4, 1, 1, 0x41);

        Assert.DoesNotContain(_host.Calls, c => c.StartsWith("clear_metadata", StringComparison.Ordinal));
        AssertDispatched(4, 1, 1);
    }

    // Ghost of Yotei clears the HTile of each water shadow map with AGC's masked fill (cs 0xB25B01FF1361E795): every
    // thread stores (old & 0x3F0) | 0 over its four HTile dwords, zeroing the ZMask. The kernel runs; the clear goes to the
    // next bind of the depth target. Without it the shadow depth was never cleared and the stale casters darkened a band
    // of the lake (capture 6, ulake3).
    [Fact]
    public void HtileDepthClear_RecordsTheShadowMapFillAndStillDispatches()
    {
        _host.MetadataAddresses.Add(MetadataAddress);
        _host.ClearableMetadata.Add(MetadataAddress);
        _pipelines.Compute = HtileFill(keep: 0x3F0, set: 0, records: 256);
        _executor.Dispatch(1, Banks(), 4, 1, 1, 0x41);

        Assert.Contains($"clear_rewritten_htile {MetadataAddress:X} 1000", _host.Calls);
        AssertDispatched(4, 1, 1);
    }

    // A dispatch that binds the whole HTile and reads and writes it is not a clear unless it is a fill that zeroes every
    // ZMask over every record (review4 #4): a generic read-modify-write program, a fill that keeps the ZMask (keeps the
    // depth) or sets it (expands the tiles), and a fill whose groups reach only part of the buffer all run unrecorded.
    [Theory]
    [InlineData("generic")]
    [InlineData("keeps-depth")]
    [InlineData("sets-zmask")]
    [InlineData("part")]
    public void HtileDepthClear_NoOtherRewriteOfTheWholeHtileClearsIt(string kind)
    {
        _host.MetadataAddresses.Add(MetadataAddress);
        _host.ClearableMetadata.Add(MetadataAddress);
        var readWrite = new BufferResourceInfo(true, true, false, false, false, 4);
        _pipelines.Compute = kind switch
        {
            "generic" => ComputeProgram(Stage(Program(ShaderStageKind.Compute, buffers: [readWrite]), buffers: [BufferDescriptor(MetadataAddress, 16, 256)])),
            "keeps-depth" => HtileFill(keep: 0xFFFFFFFF, set: 0, records: 256),
            "sets-zmask" => HtileFill(keep: 0x3F0, set: 0xF, records: 256),
            _ => HtileFill(keep: 0x3F0, set: 0, records: 512),
        };
        _executor.Dispatch(1, Banks(), 4, 1, 1, 0x41);

        Assert.DoesNotContain(_host.Calls, c => c.StartsWith("clear_rewritten_htile", StringComparison.Ordinal));
        AssertDispatched(4, 1, 1);
    }

    // A dispatch that counts threads runs that many (review5 #2): 64 threads store 64 of the 256 records, not 64 groups'
    // worth, so the fill is no clear of the whole HTile.
    [Fact]
    public void HtileDepthClear_ADispatchOfThreadCountsCoversOnlyThoseThreads()
    {
        _host.MetadataAddresses.Add(MetadataAddress);
        _host.ClearableMetadata.Add(MetadataAddress);
        _pipelines.Compute = HtileFill(keep: 0x3F0, set: 0, records: 256);
        _executor.Dispatch(1, Banks(), 64, 1, 1, 0x61);

        Assert.DoesNotContain(_host.Calls, c => c.StartsWith("clear_rewritten_htile", StringComparison.Ordinal));
    }

    // The same kernel dispatched with GPU-read counts is not recognized (the CPU does not know them): it runs as written
    // and records no clear, as before this recognizer existed.
    [Fact]
    public void HtileDepthClear_AGpuIndirectDispatchOfTheKernelRunsUnrecognized()
    {
        _host.GuardsIndirectArguments = true;
        _host.MetadataAddresses.Add(MetadataAddress);
        _host.ClearableMetadata.Add(MetadataAddress);
        _pipelines.Compute = HtileFill(keep: 0x3F0, set: 0, records: 256);
        _executor.Dispatch(1, Banks(), 0, 0, 0, 0x41, RecordingRenderHost.MemoryBase + 0x1000);

        Assert.DoesNotContain(_host.Calls, c => c.StartsWith("clear_rewritten_htile", StringComparison.Ordinal));
        Assert.Contains(_host.Calls, c => c.StartsWith("dispatch_indirect", StringComparison.Ordinal));
    }

    // The shadow map kernel's shape (HtileMaskedFillDetectorTests.YoteiHtileFill) with its user data: s[0:3] the HTile's
    // buffer (16-byte records of 32_32_32_32_UINT), s[4:7] set, s[8:11] keep, s12 the group.
    private static ComputeProgram HtileFill(uint keep, uint set, uint records)
    {
        var readWrite = new BufferResourceInfo(true, true, false, false, false, 4);
        var program = new ShaderProgramInfo
        {
            Stage = ShaderStageKind.Compute, Hash = 0xB25B01FF1361E795, Buffers = [readWrite],
            HtileMaskedFill = new SharpEmu.Libs.Gpu.Pipelines.HtileMaskedFill(12, 0, 8, 4),
        };
        var descriptor = BufferDescriptor(MetadataAddress, 16, records);
        descriptor[3] |= 0xFA8;
        uint[] userData = [.. descriptor, set, set, set, set, keep, keep, keep, keep];
        var compute = ComputeProgram(Stage(program, buffers: [descriptor], userData: userData));
        return new ComputeProgram
        {
            Program = compute.Program,
            Input = new ComputeInputInfo
            {
                ThreadsX = 64, ThreadsY = 1, ThreadsZ = 1, GroupIdX = true, ThreadIdCount = 1, WaveSize = 64, WorkgroupRegister = 12,
                Stage = compute.Input.Stage,
            },
        };
    }

    [Fact]
    public void MetadataClear_RefusesAProgramWithBitwiseExclusiveOr()
    {
        _host.ClearableMetadata.Add(MetadataAddress);
        var written = new BufferResourceInfo(false, true, false, false, false, 4);
        _pipelines.Compute = ComputeProgram(Stage(Program(ShaderStageKind.Compute, buffers: [written], exclusiveOr: true), buffers: [BufferDescriptor(MetadataAddress, 4, 16)]));
        _executor.Dispatch(1, Banks(), 4, 1, 1, 0x41);

        Assert.DoesNotContain(_host.Calls, c => c.StartsWith("clear_metadata", StringComparison.Ordinal));
        AssertDispatched(4, 1, 1);
    }

    // The call of a function that the program does not hold is reported only when the program runs.
    [Fact]
    public void MetadataClear_RefusesAProgramWithCalls()
    {
        _host.ClearableMetadata.Add(MetadataAddress);
        var program = new ShaderProgramInfo { Stage = ShaderStageKind.Compute, Buffers = [new(false, true, false, false, false, 4)], IsLinked = true };
        _pipelines.Compute = ComputeProgram(Stage(program, buffers: [BufferDescriptor(MetadataAddress, 4, 16)]));
        _executor.Dispatch(1, Banks(), 4, 1, 1, 0x41);

        Assert.DoesNotContain(_host.Calls, c => c.StartsWith("clear_metadata", StringComparison.Ordinal));
        AssertDispatched(4, 1, 1);
    }

    [Fact]
    public void MetadataClear_WithAMismatchedBufferCountIsFatal()
    {
        var written = new BufferResourceInfo(false, true, false, false, false, 4);
        _pipelines.Compute = ComputeProgram(Stage(Program(ShaderStageKind.Compute, buffers: [written])));
        var fatal = Assert.Throws<RenderExecutorFatalException>(() => _executor.Dispatch(1, Banks(), 4, 1, 1, 0x41));
        Assert.Contains("descriptors=0 program=1", fatal.Message);
    }

    [Fact]
    public void ShortBufferDescriptor_IsFatal()
    {
        var written = new BufferResourceInfo(false, true, false, false, false, 4);
        _pipelines.Compute = ComputeProgram(Stage(Program(ShaderStageKind.Compute, buffers: [written]), buffers: [[1, 2]]));
        var fatal = Assert.Throws<RenderExecutorFatalException>(() => _executor.Dispatch(1, Banks(), 4, 1, 1, 0x41));
        Assert.Contains("index=0 words=2", fatal.Message);
    }

    private const ulong FillParameters = RecordingRenderHost.MemoryBase + 0x70_0000;
    private const uint Format32UInt = 20;

    private void ConfigureBoundedFill(uint start, uint count, uint records)
    {
        _host.WriteGuest(FillParameters, [.. BitConverter.GetBytes(start), .. BitConverter.GetBytes(count)]);
        var fill = new SharpEmu.Libs.Gpu.Pipelines.BoundedFill(
            8,
            new SharpEmu.Libs.Gpu.Pipelines.FillWord(SharpEmu.Libs.Gpu.Pipelines.FillWordSource.BufferResource, 4, 0, 4),
            new SharpEmu.Libs.Gpu.Pipelines.FillWord(SharpEmu.Libs.Gpu.Pipelines.FillWordSource.BufferResource, 4, 0, 0),
            0,
            null,
            [.. Enumerable.Range(0, 4).Select(register =>
                new SharpEmu.Libs.Gpu.Pipelines.FillWord(SharpEmu.Libs.Gpu.Pipelines.FillWordSource.UserData, (uint)register, 0, 0))],
            true);
        var program = new ShaderProgramInfo { Stage = ShaderStageKind.Compute, Hash = 0xF111, BoundedFill = fill };
        var destination = BufferDescriptor(MetadataAddress, 4, records, format: Format32UInt);
        var parameters = BufferDescriptor(FillParameters, 16, 1, format: 0);
        var input = ComputeProgram(Stage(program, userData: [.. destination, .. parameters])).Input;
        _pipelines.Compute = new ComputeProgram
        {
            Program = new ShaderProgram(0x33),
            Input = new ComputeInputInfo
            {
                ThreadsX = 64, ThreadsY = 1, ThreadsZ = 1, GroupIdX = true, ThreadIdCount = 1, WaveSize = 64,
                WorkgroupRegister = 8, Stage = input.Stage,
            },
        };
    }

    // A dispatch taken as a metadata clear hands over the word it fills with and the size of the fill, when its decode knows them:
    // the stencil half of an HTile clear depends on the word, and which layers it clears on the size.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MetadataClear_CarriesTheWordOfAFillItKnows(bool decoded)
    {
        _host.MetadataAddresses.Add(MetadataAddress);
        _host.ClearableMetadata.Add(MetadataAddress);
        static SharpEmu.Libs.Gpu.Pipelines.FillWord User(uint register) =>
            new(SharpEmu.Libs.Gpu.Pipelines.FillWordSource.UserData, register, 0, 0);
        var program = new ShaderProgramInfo
        {
            Stage = ShaderStageKind.Compute, Hash = 0xF112, Buffers = [new BufferResourceInfo(false, true, false, false, false, 4)],
            BoundedFill = decoded
                ? new SharpEmu.Libs.Gpu.Pipelines.BoundedFill(8, User(4), null, 0xFFFC00F0, null, [User(0), User(1), User(2), User(3)], true)
                : null,
        };
        var destination = BufferDescriptor(MetadataAddress, 4, 0x400, format: Format32UInt);
        _pipelines.Compute = new ComputeProgram
        {
            Program = new ShaderProgram(0x33),
            Input = new ComputeInputInfo
            {
                ThreadsX = 64, ThreadsY = 1, ThreadsZ = 1, GroupIdX = true, ThreadIdCount = 1, WaveSize = 64, WorkgroupRegister = 8,
                Stage = Stage(program, buffers: [destination], userData: [.. destination, 0x400]),
            },
        };
        _executor.Dispatch(1, Banks(), 16, 1, 1, 0x41);

        Assert.Equal(decoded ? (0xFFFC00F0u, 0x1000ul) : (null, 0ul), Assert.Single(_host.MetadataClearWords));
        AssertNotDispatched();
    }

    [Fact]
    public void BoundedFillOverDccMetadata_BecomesAFillAndRecordsNothing()
    {
        _host.RegisteredDcc.Add(MetadataAddress + 0x40);
        ConfigureBoundedFill(start: 0x10, count: 0x300, records: 0x400);
        _executor.Dispatch(1, Banks(), 16, 1, 1, 0x41);

        Assert.Contains($"fill_dcc {MetadataAddress + 0x40:X} C00 00000000", _host.Calls);
        AssertNotDispatched();
        Assert.Contains("reset_bindings", _host.Calls);
    }

    [Fact]
    public void BoundedFill_IsClampedToTheThreadsAndTheRecords()
    {
        _host.RegisteredDcc.Add(MetadataAddress + 0x40);
        ConfigureBoundedFill(start: 0x10, count: 0x1000, records: 0x200);
        _executor.Dispatch(1, Banks(), 4, 1, 1, 0x41);

        Assert.Contains($"fill_dcc {MetadataAddress + 0x40:X} 400 00000000", _host.Calls);
        AssertNotDispatched();
    }

    [Fact]
    public void BoundedFillWithThreadDimensions_CoversExactlyTheDispatchedThreads()
    {
        _host.RegisteredDcc.Add(MetadataAddress + 0x40);
        ConfigureBoundedFill(start: 0x10, count: 0x1000, records: 0x400);
        _executor.Dispatch(1, Banks(), 0x123, 1, 1, 0x61);

        Assert.Contains($"fill_dcc {MetadataAddress + 0x40:X} 48C 00000000", _host.Calls);
        AssertNotDispatched();
    }

    private const ulong CopySource = RecordingRenderHost.MemoryBase + 0x71_0000;

    private void ConfigureBoundedCopy(uint count, uint modulus, uint sourceRecords, uint destinationRecords, uint sourceFormat = Format32UInt,
        SharpEmu.Libs.Gpu.Pipelines.IShaderFrontend? frontend = null, bool modulusIsMask = false)
    {
        static SharpEmu.Libs.Gpu.Pipelines.FillWord User(uint register) =>
            new(SharpEmu.Libs.Gpu.Pipelines.FillWordSource.UserData, register, 0, 0);
        _host.WriteGuest(FillParameters, [.. BitConverter.GetBytes(count), .. BitConverter.GetBytes(modulus)]);
        var copy = new SharpEmu.Libs.Gpu.Pipelines.BoundedCopy(
            12,
            new SharpEmu.Libs.Gpu.Pipelines.FillWord(SharpEmu.Libs.Gpu.Pipelines.FillWordSource.BufferResource, 8, 0, 0),
            new SharpEmu.Libs.Gpu.Pipelines.FillWord(SharpEmu.Libs.Gpu.Pipelines.FillWordSource.BufferResource, 8, 0, 4),
            [User(0), User(1), User(2), User(3)],
            [User(4), User(5), User(6), User(7)],
            modulusIsMask);
        var program = new ShaderProgramInfo { Stage = ShaderStageKind.Compute, Hash = 0xF333, BoundedCopy = copy, Frontend = frontend };
        var source = BufferDescriptor(CopySource, 4, sourceRecords, format: sourceFormat);
        var destination = BufferDescriptor(MetadataAddress, 4, destinationRecords, format: frontend is null ? Format32UInt : GcnFormat32UInt);
        var parameters = BufferDescriptor(FillParameters, 16, 1, format: 0);
        if (frontend is not null)
        {
            source[3] |= GcnMemoryType;
            destination[3] |= GcnMemoryType;
            parameters[1] |= GcnIgnoredAddressBits;
        }

        var input = ComputeProgram(Stage(program, userData: [.. source, .. destination, .. parameters])).Input;
        _pipelines.Compute = new ComputeProgram
        {
            Program = new ShaderProgram(0x33),
            Input = new ComputeInputInfo
            {
                ThreadsX = 64, ThreadsY = 1, ThreadsZ = 1, GroupIdX = true, ThreadIdCount = 1, WaveSize = 64,
                WorkgroupRegister = 12, Stage = input.Stage,
            },
        };
    }

    [Fact]
    public void BoundedCopy_BecomesAHostCopyAndRecordsNothing()
    {
        ConfigureBoundedCopy(count: 0x98, modulus: 0x98, sourceRecords: 0x98, destinationRecords: 0x98);
        _executor.Dispatch(1, Banks(), 3, 1, 1, 0x41);

        Assert.Contains($"host_copy {MetadataAddress:X} {CopySource:X} 152 152", _host.Calls);
        AssertNotDispatched();
        Assert.Contains("reset_bindings", _host.Calls);
    }

    private const uint GcnFormat32UInt = (4u << 3) | 4u;
    private const uint GcnFormat32Float = (4u << 3) | 7u;
    private const uint GcnMemoryType = 3u << 28;
    private const uint GcnIgnoredAddressBits = 1u << 12;

    [Theory]
    [InlineData(GcnFormat32UInt, true)]
    [InlineData(GcnFormat32Float, false)]
    public void BoundedCopyOfAGcnProgram_ReadsItsDescriptorsAsGcn(uint sourceFormat, bool copies)
    {
        ConfigureBoundedCopy(count: 0x40, modulus: 4, sourceRecords: 4, destinationRecords: 0x40, sourceFormat, new SharpEmu.GnmMode.Shaders.GcnShaderFrontend());
        _executor.Dispatch(1, Banks(), 1, 1, 1, 0x41);

        Assert.Equal(copies, _host.Calls.Contains($"host_copy {MetadataAddress:X} {CopySource:X} 4 64"));
    }

    [Theory]
    [InlineData(0u, 1u)]
    [InlineData(3u, 4u)]
    [InlineData(2u, null)]
    [InlineData(7u, null)]
    [InlineData(uint.MaxValue, null)]
    public void AnIndexMask_IsTheModulusAboveIt(uint mask, uint? modulus)
    {
        ConfigureBoundedCopy(count: 0x40, modulus: mask, sourceRecords: 4, destinationRecords: 0x40, modulusIsMask: true);
        _executor.Dispatch(1, Banks(), 1, 1, 1, 0x41);

        var copies = _host.Calls.Where(call => call.StartsWith("host_copy", StringComparison.Ordinal));
        Assert.Equal(modulus is { } words ? [$"host_copy {MetadataAddress:X} {CopySource:X} {words} 64"] : [], copies);
    }

    [Theory]
    [InlineData(0x01010101u, true)]
    [InlineData(0x01010102u, false)]
    public void ACopyOfOneWordOverSurfaceMetadata_IsAFill(uint last, bool fills)
    {
        _host.RegisteredDcc.Add(MetadataAddress);
        _host.ReadsWordCopies = true;
        _host.WriteGuest(CopySource, [.. new[] { 0x01010101u, 0x01010101u, 0x01010101u, last }.SelectMany(BitConverter.GetBytes)]);
        ConfigureBoundedCopy(count: 0x40, modulus: 3, sourceRecords: 4, destinationRecords: 0x40, modulusIsMask: true);
        _executor.Dispatch(1, Banks(), 1, 1, 1, 0x41);

        Assert.Equal(fills, _host.Calls.Contains($"fill_dcc {MetadataAddress:X} 100 01010101"));
        Assert.Equal(!fills, _host.Calls.Contains($"host_copy {MetadataAddress:X} {CopySource:X} 4 64"));
        AssertNotDispatched();
    }

    [Theory]
    [InlineData(0x01010101u, true)]
    [InlineData(0x01010102u, false)]
    public void ACopyTheHostDoesNotTake_LeavesKnownContents(uint last, bool fills)
    {
        _host.HostCopyAccepted = false;
        _host.ReadsWordCopies = true;
        _host.WriteGuest(CopySource, [.. new[] { 0x01010101u, 0x01010101u, 0x01010101u, last }.SelectMany(BitConverter.GetBytes)]);
        ConfigureBoundedCopy(count: 0x40, modulus: 4, sourceRecords: 4, destinationRecords: 0x40);
        _executor.Dispatch(1, Banks(), 1, 1, 1, 0x41);

        AssertDispatched(1, 1, 1);
        var dispatched = _host.Calls.IndexOf("dispatch 1 1 1");
        Assert.True(_host.Calls.IndexOf($"known_contents {MetadataAddress:X} 64 {last:X8}") > dispatched);
        Assert.Equal(fills, _host.Calls.IndexOf($"gpu_fill {MetadataAddress:X} 100 01010101") > dispatched);
    }

    [Fact]
    public void LargeLinearBoundedCopy_RunsAsTheGuestDispatch()
    {
        const uint words = 1 << 18;
        var copy = new BoundedCopyCandidate(0x300000, 0x200000, words, words);
        Assert.True(copy.LargeLinearCopy);
        Assert.False((copy with { Source = 0x200004 }).LargeLinearCopy);
        Assert.False((copy with { Modulus = words - 1 }).LargeLinearCopy);
        Assert.False((copy with { Destination = ulong.MaxValue - 3 }).LargeLinearCopy);
        ConfigureBoundedCopy(count: words, modulus: words, sourceRecords: words, destinationRecords: words);
        _executor.Dispatch(1, Banks(), words / 64, 1, 1, 0x41);

        AssertDispatched(words / 64, 1, 1);
        Assert.DoesNotContain(_host.Calls, call => call.StartsWith("host_copy", StringComparison.Ordinal));
    }

    [Fact]
    public void BoundedCopy_IsClampedToTheThreadsAndTheDestinationRecords()
    {
        ConfigureBoundedCopy(count: 0x1000, modulus: 4, sourceRecords: 4, destinationRecords: 0x400);
        _executor.Dispatch(1, Banks(), 4, 1, 1, 0x41);
        Assert.Contains($"host_copy {MetadataAddress:X} {CopySource:X} 4 256", _host.Calls);

        ConfigureBoundedCopy(count: 0x1000, modulus: 4, sourceRecords: 4, destinationRecords: 0x20);
        _executor.Dispatch(1, Banks(), 4, 1, 1, 0x41);
        Assert.Contains($"host_copy {MetadataAddress:X} {CopySource:X} 4 32", _host.Calls);
        AssertNotDispatched();
    }

    [Theory]
    [InlineData(0u, 4u, Format32UInt)]
    [InlineData(8u, 4u, Format32UInt)]
    [InlineData(4u, 4u, 22u)]
    public void BoundedCopyThatIsNotAPlainWordCopy_IsDispatched(uint modulus, uint sourceRecords, uint sourceFormat)
    {
        ConfigureBoundedCopy(count: 0x40, modulus: modulus, sourceRecords: sourceRecords, destinationRecords: 0x40, sourceFormat: sourceFormat);
        _executor.Dispatch(1, Banks(), 1, 1, 1, 0x41);

        Assert.DoesNotContain(_host.Calls, call => call.StartsWith("host_copy", StringComparison.Ordinal));
        AssertDispatched(1, 1, 1);
    }

    // A compute fill or copy the host does not take writes every dword of its range when it runs as a dispatch. The host hears of
    // the range before the dispatch, so the images inside it take the written bytes, those with GPU writes of their own too.
    [Fact]
    public void BoundedFillTheHostDoesNotTake_NotesItsWholeWriteBeforeTheDispatch()
    {
        ConfigureBoundedFill(start: 0x10, count: 0x300, records: 0x400);
        _executor.Dispatch(1, Banks(), 16, 1, 1, 0x41);

        AssertDispatched(16, 1, 1);
        var note = _host.Calls.IndexOf($"whole_write {MetadataAddress + 0x40:X} C00");
        Assert.InRange(note, 0, _host.Calls.IndexOf("dispatch 16 1 1"));
        Assert.True(_host.Calls.IndexOf($"gpu_fill {MetadataAddress + 0x40:X} C00 00000000") > _host.Calls.IndexOf("dispatch 16 1 1"));
    }

    // A dispatch can count threads instead of groups.
    [Theory]
    [InlineData(0x41u, 4096u, true)]
    [InlineData(0x61u, 64u, true)]
    [InlineData(0x61u, 4096u, false)]
    public void AConstantFill_WritesOneWordForEachThread(uint initiator, uint records, bool fills)
    {
        const ulong value = RecordingRenderHost.MemoryBase + 0x70_0000;
        _host.WriteGuest(value, BitConverter.GetBytes(0x44332211u));
        var target = BufferDescriptor(MetadataAddress, 4, records, format: BufferDescriptorWords.Format32UInt);
        var source = BufferDescriptor(value, 4, 1, format: BufferDescriptorWords.Format32UInt);
        var program = new ShaderProgramInfo
        {
            Stage = ShaderStageKind.Compute, UserDataCount = 8, ConstantFill = new(8, 0, 4),
            Buffers = [new(false, true, false, true, false, 4), new(true, false, false, false, true, 4)],
        };
        _pipelines.Compute = new ComputeProgram
        {
            Program = new ShaderProgram(0x33),
            Input = new ComputeInputInfo
            {
                ThreadsX = 64, ThreadsY = 1, ThreadsZ = 1, GroupIdX = true, ThreadIdCount = 1, WaveSize = 64, WorkgroupRegister = 8,
                DispatchThreadDimensions = initiator == 0x61, Stage = Stage(program, [target, source], [.. target, .. source]),
            },
        };
        _executor.Dispatch(1, Banks(), 64, 1, 1, initiator);
        Assert.Equal(fills, _host.Calls.Contains($"gpu_fill {MetadataAddress:X} {records * 4:X} 44332211"));
    }

    [Fact]
    public void BoundedCopyTheHostRefuses_NotesItsWholeWriteBeforeTheDispatch()
    {
        _host.HostCopyAccepted = false;
        ConfigureBoundedCopy(count: 0x40, modulus: 0x40, sourceRecords: 0x40, destinationRecords: 0x40);
        _executor.Dispatch(1, Banks(), 1, 1, 1, 0x41);

        var note = _host.Calls.IndexOf($"whole_write {MetadataAddress:X} 100");
        Assert.InRange(note, 0, _host.Calls.IndexOf("dispatch 1 1 1"));
        Assert.DoesNotContain(_host.Calls, call => call.StartsWith("gpu_fill", StringComparison.Ordinal));
    }

    [Fact]
    public void ADispatchWithoutAProvenFill_NotesNoWholeWrite()
    {
        _host.RegisteredDcc.Add(MetadataAddress + 0x40);
        ConfigureBoundedFill(start: 0x10, count: 0x300, records: 0x400);
        _executor.Dispatch(1, Banks(), 16, 1, 1, 0x41);
        Assert.DoesNotContain(_host.Calls, call => call.StartsWith("whole_write", StringComparison.Ordinal));

        _pipelines.Compute = ComputeProgram(Stage(Program(ShaderStageKind.Compute)));
        _executor.Dispatch(1, Banks(), 4, 2, 1, 0x41);
        AssertDispatched(4, 2, 1);
        Assert.DoesNotContain(_host.Calls, call => call.StartsWith("whole_write", StringComparison.Ordinal));
    }

    [Fact]
    public void BoundedCopyTheHostRefuses_IsDispatched()
    {
        _host.HostCopyAccepted = false;
        ConfigureBoundedCopy(count: 0x40, modulus: 0x40, sourceRecords: 0x40, destinationRecords: 0x40);
        _executor.Dispatch(1, Banks(), 1, 1, 1, 0x41);

        Assert.Contains($"host_copy {MetadataAddress:X} {CopySource:X} 64 64", _host.Calls);
        AssertDispatched(1, 1, 1);
    }

    private void ConfigurePatternFill(uint count, uint length, uint[] pattern)
    {
        static SharpEmu.Libs.Gpu.Pipelines.FillWord User(uint register) =>
            new(SharpEmu.Libs.Gpu.Pipelines.FillWordSource.UserData, register, 0, 0);
        var fill = new SharpEmu.Libs.Gpu.Pipelines.BoundedFill(
            10, User(8), null, null, User(4), [User(0), User(1), User(2), User(3)], true, [User(4), User(5), User(6), User(7)], User(9));
        var program = new ShaderProgramInfo { Stage = ShaderStageKind.Compute, Hash = 0xF222, BoundedFill = fill };
        var destination = BufferDescriptor(MetadataAddress, 4, 0x400, format: Format32UInt);
        _pipelines.Compute = new ComputeProgram
        {
            Program = new ShaderProgram(0x33),
            Input = new ComputeInputInfo
            {
                ThreadsX = 64, ThreadsY = 1, ThreadsZ = 1, GroupIdX = true, ThreadIdCount = 1, WaveSize = 64,
                WorkgroupRegister = 10, Stage = Stage(program, userData: [.. destination, .. pattern, count, length]),
            },
        };
    }

    [Fact]
    public void SingleValuePatternFillOverDccMetadata_BecomesAFill()
    {
        _host.RegisteredDcc.Add(MetadataAddress);
        ConfigurePatternFill(count: 0x400, length: 1, pattern: [0xFFFFFFFF, 0, 0, 0]);
        _executor.Dispatch(1, Banks(), 0x400, 1, 1, 0x61);

        Assert.Contains($"fill_dcc {MetadataAddress:X} 1000 FFFFFFFF", _host.Calls);
        AssertNotDispatched();
    }

    [Fact]
    public void AVaryingPatternFill_RunsTheDispatch()
    {
        _host.RegisteredDcc.Add(MetadataAddress);
        ConfigurePatternFill(count: 0x400, length: 2, pattern: [0xFFFFFFFF, 0, 0, 0]);
        _executor.Dispatch(1, Banks(), 0x400, 1, 1, 0x61);

        Assert.DoesNotContain(_host.Calls, c => c.StartsWith("fill_dcc", StringComparison.Ordinal));
        AssertDispatched(16, 1, 1);
    }

    [Fact]
    public void BoundedFillOutsideDccMetadata_RunsTheDispatch()
    {
        ConfigureBoundedFill(start: 0x10, count: 0x300, records: 0x400);
        _executor.Dispatch(1, Banks(), 16, 1, 1, 0x41);

        Assert.Contains($"fill_dcc {MetadataAddress + 0x40:X} C00 00000000", _host.Calls);
        AssertDispatched(16, 1, 1);
    }

    [Fact]
    public void BoundedFillWithAnotherGroupRegister_RunsTheDispatch()
    {
        _host.RegisteredDcc.Add(MetadataAddress + 0x40);
        ConfigureBoundedFill(start: 0x10, count: 0x300, records: 0x400);
        _pipelines.Compute = new ComputeProgram
        {
            Program = _pipelines.Compute.Program,
            Input = new ComputeInputInfo
            {
                ThreadsX = 64, ThreadsY = 1, ThreadsZ = 1, GroupIdX = true, ThreadIdCount = 1, WaveSize = 64,
                WorkgroupRegister = 9, Stage = _pipelines.Compute.Input.Stage,
            },
        };
        _executor.Dispatch(1, Banks(), 16, 1, 1, 0x41);

        Assert.DoesNotContain(_host.Calls, c => c.StartsWith("fill_dcc", StringComparison.Ordinal));
        AssertDispatched(16, 1, 1);
    }
}
