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
    [Fact]
    public void OcclusionDumpsInsideASliceCountOnlyTheDrawsBeforeThem()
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
                var draw = typeof(AgcExports.CommandStreamTranslation).GetNestedType("ResolvedDrawWork", BindingFlags.NonPublic)!;
                for (var index = 0; index < 4; index++)
                {
                    resolve.DrawAuto((ulong)index + 2, banks, Draw());
                    cutter.Add((AgcExports.DeferredWork)Activator.CreateInstance(draw, sink.Draw)!);
                    var address = samples + (ulong)index * 8;
                    cutter.AsProducer(() => Assert.True(host.DumpOcclusionCounter(0, address, 1, 16)));
                }

                for (var index = 0; index < 4; index++) cutter.Add(AgcExports.GlobalBarrierWork.Instance);
                cutter.Call(() => { });
                try
                {
                    var slices = cutter.Cut();
                    var workers = presenter.GetField<object?>("_workers") is not null;
                    if (workers) Assert.True(Assert.Single(slices).Done.Wait(TimeSpan.FromSeconds(10)));
                    cutter.Run();
                    Assert.Equal(workers ? 0 : 8, inline);
                    harness.Scheduler.Finish();
                    harness.Scheduler.WaitForAllPriorityOperations();
                    harness.Scheduler.RunCompletedOperations();
                }
                finally { presenter.SetField("_commandThread", null!); }
            });
            var counts = harness.Read(samples, 32);
            for (var index = 0; index < 4; index++)
                Assert.Equal((1UL << 63) | ((ulong)(index + 1) * Size * Size), BitConverter.ToUInt64(counts, index * 8));
        }
        finally { GuestGpuMemoryHook.Attach(null); }
        harness.Shutdown();
    }
}
