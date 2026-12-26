// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Reflection;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Agc;
using SharpEmu.Libs.Gpu;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;

namespace SharpEmu.Libs.Tests.VideoOut;

public sealed unsafe partial class RenderHostDeviceTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void OcclusionDumpsInsideASliceCountOnlyTheDrawsBeforeThem(bool held, bool overwriteVertices)
    {
        if (!GatePrerequisites.Ready(_vulkan, shaderInt64: true)) return;
        using var fatal = new FatalScope();
        using var presenter = new PresenterUnderTest(_vulkan);
        presenter.LoadRenderingCommands();
        presenter.SetField("_supportsPreciseOcclusion", true);
        presenter.SetField("_minStorageBufferOffsetAlignment", 256UL);
        var harness = presenter.Harness;
        var target = harness.MapBacked(0x10000, ReadWrite);
        var vertices = harness.MapBacked(0x10000, ReadWrite);
        var samples = harness.MapBacked(0x10000, ReadWrite);
        harness.Write(vertices, Triangle(-1f, -1f, 3f, -1f, -1f, 3f));
        var host = (ICommandStreamHost)presenter.Instance;
        var translation = AgcExports.CreateCommandStreamTranslation(host.Memory, host);
        presenter.SetField("_translation", translation);
        var provider = new FixedProgramProvider((IShaderPipelineHost)presenter.Instance, vertices);
        var banks = Banks(RegisterWords.Color(target, Size, Size));
        banks.Context.DepthCountControl = 0x100;
        GuestGpuMemoryHook.Attach(harness.Gpu);
        try
        {
            presenter.Run(() =>
            {
                new RenderExecutor(presenter.RenderHost, provider).DrawAuto(1, banks, Draw());
                Assert.True(host.ResetOcclusionCounter(0));
                var sink = new SliceDrawSink();
                var resolve = new RenderExecutor(presenter.RenderHost, provider, sink);
                var inline = 0;
                using var cutter = new ShortSliceTests.Cutter(presenter, record: item =>
                {
                    inline++;
                    if (item is AgcExports.GlobalBarrierWork) host.EmitGlobalBarrier();
                    else translation.RunDeferred(item);
                });
                cutter.BindToPresenter();
                if (held) cutter.AsProducer(() =>
                {
                    Assert.True(host.TryDeferEndOfPipe(1, new(EndOfPipeWriteKind.Write32, 1, samples + 64, 7, WaitForGpu: true)));
                    Assert.True(host.TryReadDeferredLabel(0, samples + 64, 4, out var forwarded, out var value));
                    Assert.Equal((true, 7UL), (forwarded, value));
                });
                var draw = typeof(AgcExports.CommandStreamTranslation).GetNestedType("ResolvedDrawWork", BindingFlags.NonPublic)!;
                for (var index = 0; index < 4; index++)
                {
                    resolve.DrawAuto((ulong)index + 2, banks, Draw());
                    cutter.Add((AgcExports.DeferredWork)Activator.CreateInstance(draw, sink.Draw)!);
                    var address = samples + (ulong)index * 8;
                    cutter.AsProducer(() => Assert.True(host.DumpOcclusionCounter(0, address, 1, 16)));
                    if (held && index == 1)
                    {
                        for (var i = 0; i < 6; i++) cutter.Add(AgcExports.GlobalBarrierWork.Instance);
                        cutter.AsProducer(() => Assert.True(host.TryDeferOrderedWrite(0, overwriteVertices ? vertices : vertices + 1024,
                            overwriteVertices ? new byte[24] : [9, 0, 0, 0])));
                    }
                }

                for (var index = 0; index < 4; index++) cutter.Add(AgcExports.GlobalBarrierWork.Instance);
                cutter.Call(() => { });
                try
                {
                    var slices = cutter.Cut();
                    var workers = presenter.GetField<object?>("_workers") is not null;
                    if (workers) Assert.True(Assert.Single(slices).Done.Wait(TimeSpan.FromSeconds(10)));
                    cutter.Run();
                    if (!overwriteVertices) Assert.Equal(workers ? 0 : held ? 14 : 8, inline);
                    harness.Scheduler.Finish();
                    harness.Scheduler.WaitForAllPriorityOperations();
                    harness.Scheduler.RunCompletedOperations();
                }
                finally { presenter.SetField("_commandThread", null!); }
            });
            var counts = harness.Read(samples, 32);
            for (var index = 0; index < 4; index++)
                Assert.Equal((1UL << 63) | ((ulong)Math.Min(index + 1, overwriteVertices ? 2 : 4) * Size * Size), BitConverter.ToUInt64(counts, index * 8));
            if (held && !overwriteVertices) Assert.Equal(9, harness.Read(vertices + 1024, 1)[0]);
        }
        finally { GuestGpuMemoryHook.Attach(null); }
        harness.Shutdown();
    }
}
