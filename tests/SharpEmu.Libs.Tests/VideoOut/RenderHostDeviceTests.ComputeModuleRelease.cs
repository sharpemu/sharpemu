// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections;
using System.Collections.Concurrent;
using SharpEmu.Libs.Gpu.GpuCommands.Registers;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Tests.Gpu.Pipelines;
using SharpEmu.ShaderCompiler.Vulkan;
using SharpEmu.Libs.VideoOut;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Rendering;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;

namespace SharpEmu.Libs.Tests.VideoOut;

public sealed partial class RenderHostDeviceTests
{
    [Fact]
    public async Task PipelineCompilesReuseThreadsAndPropagateFailures()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        var host = (IShaderPipelineHost)presenter.Instance;
        if (!host.TranslatesComputeOnCompiler) return;

        var slots = VulkanVideoPresenter.ComputeCompileLimits(Environment.ProcessorCount,
            OperatingSystem.IsWindows() || OperatingSystem.IsLinux()).Total;
        var threads = new HashSet<int>();
        var failure = new InvalidOperationException("Compile failed.");
        for (var i = 0; i <= slots; i++)
        {
            var program = new ShaderProgram((ulong)i + 1);
            var stage = new ShaderProgramInfo
            {
                Stage = ShaderStageKind.Compute, Bindings = new(),
                ComputeModule = new Lazy<ulong>(() =>
                {
                    threads.Add(Environment.CurrentManagedThreadId);
                    Assert.Equal(ThreadPriority.BelowNormal, Thread.CurrentThread.Priority);
                    if (i == slots) throw failure;
                    return 0;
                }),
            };
            var description = new ComputePipelineDescription { Program = program, Stage = stage, Input = new() };
            Assert.False(host.TryCreateComputePipeline(description, out _));
            var completion = host.GetComputePipelineCompletion(program)!;
            if (i == slots)
            {
                Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => completion));
            }
            else
            {
                await completion;
                Assert.False(host.TryCreateComputePipeline(description, out _));
            }
        }

        Assert.InRange(threads.Count, 1, slots);
    }

    [Fact]
    public void ThePipelineBlockingTheStreamGetsTheNextCompiler()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var fatal = new FatalScope();
        using var started = new BlockingCollection<int>();
        using var release = new SemaphoreSlim(0);
        using var presenter = new PresenterUnderTest(_vulkan!);
        var host = (IShaderPipelineHost)presenter.Instance;
        if (!host.TranslatesComputeOnCompiler) return;

        ShaderProgram Queue(int id, bool spare = false)
        {
            var program = new ShaderProgram((ulong)id);
            var stage = new ShaderProgramInfo
            {
                Stage = ShaderStageKind.Compute, Bindings = new(), SpareCompile = spare,
                ComputeModule = new Lazy<ulong>(() =>
                {
                    started.Add(id);
                    Assert.True(release.Wait(TimeSpan.FromSeconds(15)));
                    return 0; // Reject the translation before it enters the driver.
                }),
            };
            Assert.False(host.TryCreateComputePipeline(new() { Program = program, Stage = stage, Input = new() }, out _));
            return program;
        }

        var limits = VulkanVideoPresenter.ComputeCompileLimits(Environment.ProcessorCount,
            OperatingSystem.IsWindows() || OperatingSystem.IsLinux());
        var slots = VulkanVideoPresenter.CanStartCompiler(limits, limits.Linked, SharpEmu.Logging.HostSystemInfo.GetMemoryAvailability)
            ? limits.Total : limits.Linked;
        try
        {
            for (var i = 1; i <= slots; i++) Queue(i);
            for (var i = 0; i < slots; i++) Assert.True(started.TryTake(out _, TimeSpan.FromSeconds(5)));
            Assert.True((bool)presenter.InvokeMethod("DeferOrReserveCompiler")!);
            Queue(slots + 1, spare: true);
            Queue(slots + 2);
            var needed = Queue(slots + 3, spare: true);
            Assert.NotNull(host.GetComputePipelineCompletion(needed));
            foreach (var id in new[] { slots + 3, slots + 2, slots + 1 })
            {
                release.Release();
                Assert.True(started.TryTake(out var next, TimeSpan.FromSeconds(5)));
                Assert.Equal(id, next);
            }
        }
        finally
        {
            release.Release(slots);
        }
    }

    [Fact]
    public void DispatchAndLabelWaitForOneTranslation()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var fatal = new FatalScope();
        using var presenter = new PresenterUnderTest(_vulkan!);
        presenter.LoadRenderingCommands();
        var host = (IShaderPipelineHost)presenter.Instance;
        if (!host.CompilesComputePipelinesAsynchronously) return;
        using var translating = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var caller = Environment.CurrentManagedThreadId;
        var guest = new PipelineTestGuest(request =>
        {
            Assert.NotEqual(caller, Environment.CurrentManagedThreadId);
            translating.Set();
            Assert.True(release.Wait(TimeSpan.FromSeconds(10)));
            Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
            return shader.Spirv;
        });
        var cache = new ShaderPipelineCache(guest.Context, host, guest.Compiler, guest.Registry);
        const ulong code = PipelineTestGuest.MemoryBase + 0x1000;
        guest.RegisterProgram(code, code + 0x7000, PipelineTestGuest.EndProgram);
        var registers = new ComputeStageRegisters { Address = code, ThreadsX = 1, ThreadsY = 1, ThreadsZ = 1, WaveSize = 32 };
        ComputeProgram Request() => cache.GetComputeProgram(registers, new ShaderInterfaceRegisters(), 0x8001, 1, 1, 1);
        var harness = presenter.Harness;
        var label = harness.MapBacked(0x10000, ReadWrite);
        var first = Request();
        cache.StartComputePipeline(first.Input, first.Program);
        using var recordingStarted = new ManualResetEventSlim();
        var recording = Task.Run(() => presenter.Run(() =>
        {
            var recorder = new RenderRecorder(presenter.RenderHost, cache, true);
            var executor = new RenderExecutor(presenter.RenderHost, cache, recorder);
            var record = executor.ResolveDeferredDispatch(1, registers, 1, 1, 1, 0x8001, first, serialOnly: true);
            Assert.NotNull(record);
            recordingStarted.Set();
            recorder.Record(record);
            harness.Scheduler.QueueMemoryPublication(() => harness.Write(label, BitConverter.GetBytes(1u)));
            harness.Scheduler.FinishMemoryAccess();
        }));
        try
        {
            Assert.True(translating.Wait(TimeSpan.FromSeconds(5)));
            var next = Request();
            Assert.Equal(first.Program.Id, next.Program.Id);
            cache.StartComputePipeline(next.Input, next.Program);
            Assert.False(cache.TryCreateComputePipeline(next.Input, next.Program, out _));
            Assert.True(recordingStarted.Wait(TimeSpan.FromSeconds(5)));
            Assert.False(recording.IsCompleted);
            Assert.Equal(0u, BitConverter.ToUInt32(harness.Read(label, 4)));
        }
        finally
        {
            release.Set();
        }
        Assert.Null(Record.Exception(recording.Wait));
        Assert.Equal(1u, BitConverter.ToUInt32(harness.Read(label, 4)));
        Assert.Single(guest.Compiler.Requests);
        Assert.Equal(1, cache.ComputePipelineCount);
    }

    // A compute program has one pipeline. Once the presenter publishes it, the program's module and the driver's copy of its
    // SPIR-V go, and every dispatch, the first included, runs the published pipeline.
    [Fact]
    public void AComputeProgramsModuleGoesOnceItsPipelineIsPublished()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var fatal = new FatalScope();
        using var presenter = new PresenterUnderTest(_vulkan!);
        presenter.LoadRenderingCommands();
        presenter.SetField("_minStorageBufferOffsetAlignment", 256UL);
        var harness = presenter.Harness;
        var output = harness.MapBacked(0x10000, ReadWrite);
        var modules = presenter.GetField<IDictionary>("_shaderModules");
        FixedProgramProvider? provider = null;
        var owner = presenter.Run(() =>
        {
            var (buffer, offset) = harness.Cache.ObtainBuffer(output, sizeof(uint), isWritten: true);
            buffer.Fill(offset, sizeof(uint), 10u);
            var stage = ShortSliceTests.MakeAtomicAddStage(presenter, output, out var module);
            Assert.True(modules.Contains(module.Id));
            var program = new ComputeProgram { Program = module, Input = new ComputeInputInfo
                { Stage = stage, ThreadsX = 1, ThreadsY = 1, ThreadsZ = 1 } };
            provider = new FixedProgramProvider((IShaderPipelineHost)presenter.Instance, 0)
                { Compute = program, ComputeThroughPresenter = true };
            var recorder = new RenderRecorder(presenter.RenderHost, provider, true);
            var executor = new RenderExecutor(presenter.RenderHost, provider, recorder);
            var registers = RenderExecutorFixtures.Banks().Shader.Compute;
            for (var dispatch = 0; dispatch < 2; dispatch++)
            {
                var record = executor.ResolveDeferredDispatch(1, registers, 3, 1, 1, 0x41, program, serialOnly: true);
                Assert.NotNull(record);
                recorder.Record(record);
                Assert.False(modules.Contains(module.Id));
            }

            return harness.Cache.GetBuffer(harness.Cache.FindBuffer(output, sizeof(uint)));
        });

        // Two dispatches of three groups, each adding one, after the module had gone.
        Assert.Equal(16u, BitConverter.ToUInt32(harness.ReadBack(owner, owner.Offset(output), sizeof(uint))));
        Assert.Equal(1, provider!.ComputePipelinesCreated);
        harness.Shutdown();
        _vulkan!.AssertNoValidationMessages();
    }
}
