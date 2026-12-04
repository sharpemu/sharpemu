// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Rendering;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;

namespace SharpEmu.Libs.Tests.VideoOut;

public sealed unsafe partial class RenderHostDeviceTests
{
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
