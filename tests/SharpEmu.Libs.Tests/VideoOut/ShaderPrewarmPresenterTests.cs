// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Pipelines;
using SharpEmu.Libs.Tests.Gpu.Vulkan;
using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Vulkan;
using Silk.NET.Vulkan;
using Xunit;
using HostWindowPump = SharpEmu.Libs.VideoOut.HostWindowPump;
using LinkedCompileAdmission = SharpEmu.Libs.VideoOut.LinkedCompileAdmission;

namespace SharpEmu.Libs.Tests.VideoOut;

public sealed class ShaderPrewarmPresenterTests(HeadlessVulkanFixture fixture) : IClassFixture<HeadlessVulkanFixture>, IDisposable
{
    private const ulong CodeAddress = PipelineTestGuest.MemoryBase + 0x1_0000;
    private const ulong HeaderAddress = PipelineTestGuest.MemoryBase + 0x8000;
    private const ulong BufferAddress = PipelineTestGuest.MemoryBase + 0x4_0000;

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "SharpEmuTests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    private static byte[] Compile(ShaderCompileRequest request)
    {
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        return shader.Spirv;
    }

    [Fact]
    public void APrewarmRecordBuildsTheDevicePipeline()
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan)) return;

        using var presenter = new PresenterUnderTest(vulkan);
        byte[] runtime;
        using (var list = ShaderPrewarmList.Open(_directory)!)
        {
            var guest = new PipelineTestGuest(Compile);
            guest.Host.ComputeImageDescriptorLimits = ((IShaderPipelineHost)presenter.Instance).ComputeImageDescriptorLimits;
            guest.Host.ShaderPrewarm = list;
            guest.Host.TableBlocks = true;
            guest.RegisterProgram(CodeAddress, HeaderAddress, PipelineTestGuest.FormatLoadProgram);
            var cursor = 0u;
            guest.Programs.GetOrCompile(
                guest.Source(CodeAddress, ShaderStage.Compute,
                    PipelineTestGuest.BufferDescriptor(BufferAddress, 4, 64, BufferDescriptorWords.Format32UInt)),
                PipelineTestGuest.ComputeOptions(threadsX: 64), ref cursor, out _);
            runtime = Assert.Single(guest.Compiler.Shaders).Spirv;
        }

        using var reloaded = ShaderPrewarmList.Open(_directory)!;
        var (record, code) = Assert.Single(reloaded.LoadedComputes());
        var prewarmed = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        presenter.SetField("_prewarmedShaderIdentities", prewarmed);

        Parallel.For(0, 3, _ =>
            Assert.Equal(true, presenter.InvokeMethod("PrewarmComputePipeline", record, code, new FakeShaderCompiler(Compile), false, true)));

        Assert.Equal(0, presenter.GetField<int>("_shaderPrewarmFailed"));
        Assert.Equal(1, presenter.GetField<int>("_shaderPrewarmCompiled"));
        Assert.True(prewarmed.ContainsKey(SharpEmu.Libs.VideoOut.VulkanPipelineCacheStorage.CompiledShaderIdentity(runtime)));
        // The pipeline waits for the session's request; teardown destroys it when none came.
        var handover = presenter.GetField<ICollection>("_prewarmedComputePipelines");
        Assert.Single(handover);
        presenter.InvokeMethod("DestroyPrewarmedComputePipelines");
        Assert.Empty(handover);
        vulkan.AssertNoValidationMessages();
    }

    // The session's request for the module and layout the prewarm built takes the prewarm's pipeline, with no compile.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheSessionTakesThePrewarmsPipeline(bool translatesOnWorker)
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan)) return;

        using var presenter = new PresenterUnderTest(vulkan);
        var host = (IShaderPipelineHost)presenter.Instance;
        if (translatesOnWorker && !host.TranslatesComputeOnCompiler) return;
        byte[] runtime;
        ShaderProgramInfo info;
        using (var list = ShaderPrewarmList.Open(_directory)!)
        {
            var guest = new PipelineTestGuest(Compile);
            guest.Host.ComputeImageDescriptorLimits = ((IShaderPipelineHost)presenter.Instance).ComputeImageDescriptorLimits;
            guest.Host.ShaderPrewarm = list;
            guest.RegisterProgram(CodeAddress, HeaderAddress, PipelineTestGuest.FormatLoadProgram);
            var cursor = 0u;
            guest.Programs.GetOrCompile(
                guest.Source(CodeAddress, ShaderStage.Compute,
                    PipelineTestGuest.BufferDescriptor(BufferAddress, 4, 64, BufferDescriptorWords.Format32UInt)),
                PipelineTestGuest.ComputeOptions(threadsX: 64), ref cursor, out var stage);
            runtime = Assert.Single(guest.Compiler.Shaders).Spirv;
            info = stage.Program!;
        }

        using var reloaded = ShaderPrewarmList.Open(_directory)!;
        var (record, code) = Assert.Single(reloaded.LoadedComputes());
        presenter.SetField("_prewarmedShaderIdentities", new ConcurrentDictionary<string, byte>(StringComparer.Ordinal));
        presenter.InvokeMethod("PrewarmComputePipeline", record, code, new FakeShaderCompiler(Compile), false, true);
        var handover = presenter.GetField<IDictionary>("_prewarmedComputePipelines");
        var prewarmed = Assert.Single(handover.Values.Cast<object>());
        var layout = (PipelineLayout)prewarmed.GetType().GetProperty("Layout")!.GetValue(prewarmed)!;

        var pipeline = presenter.Run(() =>
        {
            ulong CreateModule() => host.CreateShaderModule(
                new SharpEmu.Libs.Gpu.Vulkan.VulkanCompiledGuestShader(runtime), ShaderStage.Compute, info.Hash, 1);
            var program = new ShaderProgram(1, translatesOnWorker ? 0 : CreateModule());
            if (translatesOnWorker) info.ComputeModule = new Lazy<ulong>(CreateModule);
            var description = new ComputePipelineDescription
            {
                Program = program, Stage = info, Input = PipelineTestGuest.ComputeOptions(threadsX: 64).ComputeInfo!,
            };
            var registered = host.TryCreateComputePipeline(description, out var handle);
            Assert.Equal(!translatesOnWorker, registered);
            if (!registered)
            {
                var completion = host.GetComputePipelineCompletion(program);
                Assert.NotNull(completion);
                completion.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
                Assert.True(host.TryCreateComputePipeline(description, out handle));
            }

            return handle;
        });

        Assert.Equal(layout.Handle, pipeline.Layout);
        Assert.Empty(handover);
        Assert.Equal(1, presenter.GetField<int>("_prewarmedComputeTaken"));
        vulkan.AssertNoValidationMessages();
    }

    // A prewarm thread does not wait for the linked admission: while a large linked compile runs, another large one
    // is refused at once.
    [Fact]
    public async Task ThePrewarmsLinkedAdmissionDoesNotWait()
    {
        var presenter = RuntimeHelpers.GetUninitializedObject(PresenterUnderTest.PresenterType);
        var wait = PresenterUnderTest.PresenterType.GetMethod("WaitForLinkedAdmission", PresenterUnderTest.InstanceMembers)!;
        var admission = (LinkedCompileAdmission)PresenterUnderTest.PresenterType
            .GetField("_linkedCompileAdmission", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        const long large = 8L << 20;
        var running = admission.Admit(large, out _, out _) == LinkedCompileAdmission.Result.Admitted;
        try
        {
            var answer = Task.Run(() => (bool)wait.Invoke(presenter, [1UL, large, LinkedCompileAdmission.Source.BootPrewarm, null])!);
            Assert.False(await answer.WaitAsync(TimeSpan.FromSeconds(10)));
        }
        finally
        {
            if (running)
            {
                admission.Release(large);
            }
        }
    }

    // The compile of a small module that never ends.
    private static object AddSmallCompile(object presenter, ShaderProgram program)
    {
        var type = PresenterUnderTest.PresenterType;
        foreach (var name in new[] { "_pendingComputePipelines", "_closing" })
        {
            var field = type.GetField(name, PresenterUnderTest.InstanceMembers)!;
            if (field.GetValue(presenter) is null) field.SetValue(presenter, Activator.CreateInstance(field.FieldType));
        }

        var pendingType = type.GetNestedType("PendingComputePipeline", BindingFlags.NonPublic)!;
        var pending = Activator.CreateInstance(pendingType)!;
        pendingType.GetField("SpirvBytes")!.SetValue(pending, 1 << 20);
        pendingType.GetField("StartTimestamp")!.SetValue(pending, System.Diagnostics.Stopwatch.GetTimestamp());
        pendingType.GetField("Compile")!.SetValue(pending, new TaskCompletionSource<Pipeline>().Task);
        ((System.Collections.IDictionary)type.GetField("_pendingComputePipelines", PresenterUnderTest.InstanceMembers)!.GetValue(presenter)!).Add(program.Id, pending);
        return pending;
    }

    // The presenter closes while its command thread waits for the module of a dispatch. The queue is drained only when that thread has ended.
    [Fact]
    public void ClosingEndsTheWaitForASmallModule()
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var presenter = new PresenterUnderTest(fixture.Vulkan);
        var program = new ShaderProgram(7);
        AddSmallCompile(presenter.Instance, program);
        using var waits = new ManualResetEventSlim();
        SliceResult Slice()
        {
            var compile = ((IShaderPipelineHost)presenter.Instance).SmallModuleCompile(program);
            waits.Set();
            if (compile is not null) HostWindowPump.Wait(compile, TimeSpan.FromMinutes(1));
            return SliceResult.NoWork;
        }

        var type = PresenterUnderTest.PresenterType.GetField("_commandThread", PresenterUnderTest.InstanceMembers)!.FieldType;
        var command = Activator.CreateInstance(type, [presenter.Instance, presenter.GetField<CommandStreamQueue>("_commandStream"), presenter.Harness.Memory, null,
            (Func<SliceResult>)Slice])!;
        presenter.SetField("_commandThread", command);
        type.GetMethod("Start")!.Invoke(command, null);
        try
        {
            waits.Wait();
            presenter.Run(() => presenter.InvokeMethod("ShutdownScheduler"));
            Assert.False(((Thread)type.GetField("_thread", PresenterUnderTest.InstanceMembers)!.GetValue(command)!).IsAlive);
            // Nobody begins a wait now.
            Assert.Null(((IShaderPipelineHost)presenter.Instance).SmallModuleCompile(program));
        }
        finally
        {
            presenter.Harness.MarkShutDown();
            presenter.GetField<System.Collections.IDictionary>("_pendingComputePipelines").Clear();
        }
    }

    // A dispatch does not wait for a small linked module whose compile waits for memory.
    [Fact]
    public async Task NobodyWaitsForAModuleThatTheAdmissionHoldsBack()
    {
        var type = PresenterUnderTest.PresenterType;
        var presenter = RuntimeHelpers.GetUninitializedObject(type);
        var program = new ShaderProgram(7);
        var pending = AddSmallCompile(presenter, program);
        Task? Awaited() => ((IShaderPipelineHost)presenter).SmallModuleCompile(program);
        var awaited = Awaited()!;
        Assert.False(awaited.IsCompleted);

        // No memory is enough for this estimate. Where the host does not tell how much it has, one linked compile runs at a time.
        const long large = 8L << 20;
        var admission = (LinkedCompileAdmission)type.GetField("_linkedCompileAdmission", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        var running = admission.Admit(large, out _, out _) == LinkedCompileAdmission.Result.Admitted;
        var wait = Task.Run(() => type.GetMethod("WaitForLinkedAdmission", PresenterUnderTest.InstanceMembers)!.Invoke(presenter,
            [1UL, 1L << 50, LinkedCompileAdmission.Source.Demand, pending.GetType().GetField("HeldBack")!.GetValue(pending)]));
        try { await awaited.WaitAsync(TimeSpan.FromSeconds(10)); }
        finally
        {
            type.GetField("_linkedAdmissionClosed", PresenterUnderTest.InstanceMembers)!.SetValue(presenter, true);
            if (running) admission.Release(large);
        }

        Assert.Null(Awaited());
        Assert.Equal(false, await wait);
    }

    [Fact]
    public void Completion_IsCertifiedOnlyByASuccessfulNonemptyCacheSave()
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan)) return;
        using var list = ShaderPrewarmList.Open(_directory)!;
        using var presenter = new PresenterUnderTest(vulkan);
        presenter.SetField("_runtimeComputeIdentities", new ConcurrentDictionary<string, byte>());
        presenter.SetField("_prewarmedShaderIdentities", new ConcurrentDictionary<string, byte>());
        presenter.SetField("_pipelineCacheShardDirectory", _directory);
        var path = Path.Combine(_directory, "cache.bin");
        presenter.SetField("_pipelineCachePath", path);
        var cache = ((Lazy<PipelineCache>)presenter.InvokeMethod("GetGuestPipelineCacheSource", "test")!).Value;
        try
        {
            var stamp = list.CoverageStamp("build");
            presenter.InvokeMethod("FinishShaderPrewarm", list, stamp, Stopwatch.GetTimestamp());
            Assert.False(File.Exists(list.StampPath));

            Directory.CreateDirectory(path);
            Assert.False((bool)presenter.InvokeMethod("SaveDriverPipelineCache", cache, path, ulong.MaxValue, null)!);
            Assert.False(File.Exists(list.StampPath));
            Directory.Delete(path);

            Assert.True((bool)presenter.InvokeMethod("SaveDriverPipelineCache", cache, path, ulong.MaxValue, null)!);
            var signature = (string)presenter.InvokeMethod("DriverCacheSignature")!;
            Assert.True(PipelineCacheSignature.TryUnwrap(signature, File.ReadAllBytes(path), out var saved));
            Assert.True((bool)presenter.InvokeMethod("CanSkipShaderPrewarm", list, stamp, saved)!);

            Assert.True((bool)presenter.InvokeMethod("SaveDriverPipelineCache", cache, path, 1UL, null)!);
            Assert.True(PipelineCacheSignature.TryUnwrap(signature, File.ReadAllBytes(path), out var reset));
            Assert.Empty(reset);
            Assert.False((bool)presenter.InvokeMethod("CanSkipShaderPrewarm", list, stamp, reset)!);
            vulkan.AssertNoValidationMessages();
        }
        finally
        {
            presenter.InvokeMethod("DestroyGuestPipelineCaches");
        }
    }
}
