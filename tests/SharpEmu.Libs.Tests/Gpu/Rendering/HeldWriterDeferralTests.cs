// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Agc;
using SharpEmu.Libs.Gpu.GpuCommands.Registers;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Tests.Resources;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Rendering.RenderExecutorFixtures;

namespace SharpEmu.Libs.Tests.Gpu.Rendering;

public sealed class HeldWriterDeferralTests
{
    [Fact]
    public void PredictCurrentWritesAndRejectDifferentResolvedRanges()
    {
        var pair = (VertexShader, PixelShader);
        var banks = Banks();
        banks.Shader.Pixel.UserScalars.SetRange(0, [0x1000, 0], UserScalarKind.Unknown);
        var memory = new TestWordMemory { Base = 0x1000, Words = BufferDescriptor(0x20000, 4, 16) };
        var plan = ResourceTestProgram.Extract(
            ResourceTestProgram.Program(ResourceTestProgram.ScalarLoad(0, 0, 4, 4), ResourceTestProgram.BufferStore(8, 4), ResourceTestProgram.EndProgram(16)),
            userDataCount: 2, stage: ShaderStage.Pixel);
        var userData = banks.Shader.Pixel.UserScalars.ValueSpan(2).ToArray();
        var snapshot = new ResourceSnapshot();
        var specialization = new ResourceSpecialization();
        Assert.True(ResourceMaterializer.Materialize(plan, ResourceTestProgram.Inputs(userData, memory.Read, memory.Read), ref snapshot, ref specialization,
            out var failure), failure.ToString());
        var resources = ResourceMaterializer.ApplyTo(plan, specialization);
        var program = new ShaderProgramInfo
        {
            Stage = ShaderStageKind.Pixel,
            UserDataCount = (uint)userData.Length,
            Plan = plan,
            Resources = resources,
            Buffers = [.. resources.Info.Buffers.Select(static buffer =>
                new BufferResourceInfo(buffer.Read, buffer.Written, buffer.Atomic, buffer.Formatted, buffer.Scalar, buffer.MaxByteExtent))],
        };
        var record = new ResolvedDraw { Kind = ResolvedDrawKind.Draw };
        record.State.PixelActive = true;
        record.State.Programs = Programs(pixelStage: new ShaderStageResources(program, snapshot));
        var executor = new RenderExecutor(new RecordingRenderHost(), new FakePipelineProvider());
        var inputs = new AgcExports.HeldWriterTemplates.Inputs(1, 0, banks.Context.ShaderStages, -1, -1, executor.ProgramTargets(banks));
        var templates = new AgcExports.HeldWriterTemplates(memory.Read, null);
        templates.Learn(pair, inputs, record);
        Assert.Equal(new PendingMark(0x20000, 64, PendingWriteKind.Buffer), Assert.Single(templates.Predict(pair, inputs, banks, out _)!));
        memory.FailAddress = 0x1008;
        Assert.Null(templates.Predict(pair, inputs, banks, out _));
        memory.FailAddress = ulong.MaxValue;
        BufferDescriptor(0x30000, 4, 8).CopyTo(memory.Words, 0);
        var marks = templates.Predict(pair, inputs, banks, out var template);
        Assert.Equal(new PendingMark(0x30000, 32, PendingWriteKind.Buffer), Assert.Single(marks!));
        var draw = new AgcExports.DeferredDraw { PredictedMarks = marks, PredictedFrom = template, Record = record };
        AgcExports.CommandStreamTranslation.ConfirmHeldWriter(executor, [], new RecordPool(), draw);
        Assert.NotNull(draw.SerialReason);
        Assert.Null(draw.Record);
        Assert.Null(templates.Predict(pair, inputs, banks, out _));
    }
}
