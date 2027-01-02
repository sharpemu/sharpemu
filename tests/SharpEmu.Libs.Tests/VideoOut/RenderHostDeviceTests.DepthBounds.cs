// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Agc;
using SharpEmu.Libs.Gpu.Direct;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.GpuCommands.Registers;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Gpu.Vulkan;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Pipelines;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using Silk.NET.Vulkan;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;

namespace SharpEmu.Libs.Tests.VideoOut;

public sealed unsafe partial class RenderHostDeviceTests
{
    private static readonly uint[] PlainHalf = [0x7E0202F0, 0xF800180F, 0x01010101, 0xBF810000];

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RepeatedDirectDrawsTestAgainstTheirOwnDepthBounds(bool enabled)
    {
        if (!Ready() || !GatePrerequisites.Ready(_vulkan, shaderInt64: true)) return;
        _vulkan!.Vk.GetPhysicalDeviceFeatures(_vulkan.Physical, out var features);
        if (!features.DepthBounds) return;
        const ulong code = PipelineTestGuest.MemoryBase;
        using var fatal = new FatalScope();
        using var presenter = new PresenterUnderTest(_vulkan);
        presenter.SetField("_minStorageBufferOffsetAlignment", 256UL);
        presenter.SetField("_supportsDepthBounds", true);
        presenter.LoadRenderingCommands();
        var host = (ICommandStreamHost)presenter.Instance;
        presenter.SetField("_translation", AgcExports.CreateCommandStreamTranslation(host.Memory, host));
        var guest = new PipelineTestGuest();
        guest.RegisterProgram(code + 0x1000, code + 0x8000, CoveringTriangle, userDataAddress: code + 0x9000);
        guest.RegisterProgram(code + 0x2000, code + 0x8100, PlainHalf);
        var cache = new ShaderPipelineCache(guest.Context, (IShaderPipelineHost)presenter.Instance, new VulkanGuestGpuBackend(), guest.Registry);
        var harness = presenter.Harness;
        var target = RegisterWords.Color(harness.MapBacked(0x10000, ReadWrite), Size, Size);
        var depth = RegisterWords.Depth(harness.MapBacked(0x10000, ReadWrite), Size, Size) with { DepthControl = 2u | (enabled ? 1u << 3 : 0) | (7u << 4) };
        var data = harness.MapBacked(0x10000, ReadWrite);
        harness.Write(data, BitConverter.GetBytes(0.25f));
        uint[] user = [(uint)data, (uint)(data >> 32), 16, 0];
        (float Min, float Max)[] bounds = [(0f, 1f), (0.5f, 1f), (0f, 0.25f)];

        var recorder = new RenderRecorder(presenter.RenderHost, cache, true, returnsRecords: false);
        var sink = new SliceDrawSink();
        var executor = new RenderExecutor(presenter.RenderHost, cache, sink);
        using var cutter = presenter.Run(() => new ShortSliceTests.Cutter(presenter));
        presenter.Run(cutter.BindToPresenter);
        var banks = Banks(target);
        var context = banks.Context;
        banks.Shader.Vertex.ExportAddress = code + 0x1000;
        banks.Shader.Vertex.GeometryUserScalars.SetRange(0, user, default);
        banks.Shader.Pixel.Address = code + 0x2000;
        context.BlendControls[0] = new BlendRegisters { Enable = true, SeparateAlpha = false, ColorSourceFactor = 1, ColorDestinationFactor = 1 };
        context.Clip.DirectXClipSpace = true;
        context.DepthTarget = depth;
        (context.DepthBoundsMin, context.DepthBoundsMax) = bounds[0];
        presenter.Run(() => executor.DrawAuto(1, banks, Draw()));

        var batch = new DirectBatch();
        var key = new DirectKey((ulong)Environment.TickCount64, enabled ? 0xB0D1ul : 0xB0D0ul);
        var state = new DirectState(key, false);
        state.Learn(sink.Draw);
        Assert.Null(state.Refusal);
        var expected = 0;
        for (var index = 0; index < bounds.Length; index++)
        {
            var words = batch.Words + batch.Used;
            fixed (ulong* scratch = new ulong[ushort.MaxValue + 1])
            {
                Assert.True(host.TryEvaluateDirect(state.Vertex!.Table, user, state.Vertex.ShaderBase, words, scratch));
                user.CopyTo(new Span<uint>(words + state.Vertex.UserDataOffset, state.Vertex.UserDataWords));
                Assert.True(host.TryEvaluateDirect(state.Pixel!.Table, new uint[state.Pixel.UserDataWords], state.Pixel.ShaderBase, words + state.Pixel.WordOffset, scratch));
            }

            if (index == 0) DirectDraws.Complete(new DirectCandidate(state, key, new ReadOnlySpan<uint>(words, state.WordCount).ToArray()), sink.Draw, executor);
            batch.Draws[index] = new DirectDraw
            {
                Variant = Assert.IsType<DirectVariant>(DirectDraws.Find(key)),
                Count = VertexCount,
                Instances = 1,
                Words = batch.Used,
                DepthBoundsMin = bounds[index].Min,
                DepthBoundsMax = bounds[index].Max,
            };
            batch.Used += state.WordCount;
            Assert.True(batch.TryPublish());
            var draw = index;
            presenter.Run(() =>
            {
                presenter.InvokeMethod("NoteObservation");
                if (draw != 0)
                {
                    Assert.Equal(1, presenter.InvokeMethod("RecordDirect", batch, draw, draw + 1, recorder));
                    return;
                }

                var record = new ResolvedDraw();
                DirectDraws.Fill(record, in batch.Draws[0], batch.Words);
                Assert.Equal(bounds[0], (record.Dynamic.DepthMinBounds, record.Dynamic.DepthMaxBounds));
                presenter.InvokeMethod("BeginDirectCapture", batch.Draws[0].Variant);
                recorder.Record(record);
                presenter.InvokeMethod("EndDirectCapture");
            });
            presenter.Run(() => presenter.InvokeMethod("FlushBatchedGuestCommands"));
            harness.Finish();
            if (!enabled || index != 1) expected = Math.Min(255, expected + 128);
            Assert.InRange(Pixel(harness.ReadImageBytes(TargetImage(presenter, target)), Size / 2, Size / 2) & 0xFF, (uint)expected - 2, (uint)expected + 1);
        }

        presenter.Run(() => presenter.InvokeMethod("DisposeDirect"));
        presenter.SetField("_commandThread", null!);
        harness.Shutdown();
    }
}
