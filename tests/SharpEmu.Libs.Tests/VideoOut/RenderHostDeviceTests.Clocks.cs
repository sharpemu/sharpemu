// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Reflection;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Agc;
using SharpEmu.Libs.Gpu.Direct;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.Libs.Gpu.Vulkan;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Vulkan;
using SharpEmu.ShaderCompiler;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.Libs.Tests.VideoOut;

// Programs that read the time of an end-of-pipe clock find that of the GPU, from a worker and by address too.
public sealed unsafe partial class RenderHostDeviceTests
{
    private const ulong ClockMillisecond = EndOfPipe.ReferenceClockFrequency / 1000;

    private static EndOfPipeClock? CreateClock(HeadlessVulkan vulkan) => vulkan.EndOfPipeClockExtension is { } extension
        ? EndOfPipeClock.Create(vulkan.Vk, vulkan.Physical, vulkan.Device, vulkan.QueueFamily, extension, 16) : null;

    // The program loads from the address of the label and has no buffer over it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AProgramThatLoadsFromTheAddressOfAClockReadsTheTimeAtWhichTheGpuGotThere(bool readByAnother)
    {
        if (!GatePrerequisites.Ready(_vulkan, shaderInt64: true) || !Ready() || CreateClock(_vulkan!) is not { } clock) return;
        using var owned = clock;
        using var draws = new RepeatedDraws(_vulkan!, false, Image(0, "ImageLoad", 0, dmask: 1), MoveVector(0, 20, 0), GlobalMemory(0, "GlobalLoadDword", 8, 20, 5, 5),
            Vop2(0, "VAddF32", 4, Gen5Operand.Vector(5), Gen5Operand.Vector(4)), MoveVector(0, 0, 0x3F800000), MoveVector(0, 1, 0), ExportColor(4, 1, 1, 0));
        draws.Presenter.SetField("_endOfPipeClock", clock);
        var host = (ICommandStreamHost)draws.Presenter.Instance;
        var black = RegisterWords.Texture(draws.Map(0u), GuestPixelFormat.Bits32Float, 1, 1);
        var label = draws.Map(0u, 0u);
        var draw = draws.Add(Banks(RegisterWords.Color(draws.Map(), Size, Size)), [.. black, (uint)label, (uint)(label >> 32)]);
        var submitted = 0ul;
        for (var frame = 0; frame < 3; frame++)
            draws.Submit(() =>
            {
                var read = EndOfPipe.ReadReferenceClock();
                draws.Write(label, (uint)read, (uint)(read >> 32));
                host.TakeTime(0, label, read);
                if (readByAnother && frame == 0) _ = draws.Harness.Cache.ObtainBuffer(label, 8, isWritten: false);
                Thread.Sleep(20);
                submitted = EndOfPipe.ReadReferenceClock();
                draws.Record(draw, general: true);
            });
        var time = BitConverter.ToUInt64(draws.Harness.ReadBacking(label, 8));
        Assert.True(time >= submitted - ClockMillisecond, $"The label holds a time {(submitted - time) / (double)ClockMillisecond:F1} ms before the submission.");
    }

    // A worker copies the few bytes of a draw while it records it, long before the GPU gets to the clock.
    [Theory]
    [InlineData("on the render thread")]
    [InlineData("in front of the slice")]
    [InlineData("in the slice")]
    public void ADrawOfAWorkerReadsTheTimeOfAClockInFrontOfIt(string clockAt)
    {
        if (!GatePrerequisites.Ready(_vulkan, shaderInt64: true) || CreateClock(_vulkan!) is not { } clock) return;
        using var owned = clock;
        using var fatal = new FatalScope();
        using var presenter = new PresenterUnderTest(_vulkan);
        presenter.LoadRenderingCommands();
        presenter.SetField("_minStorageBufferOffsetAlignment", 256UL);
        presenter.SetField("_endOfPipeClock", clock);
        var harness = presenter.Harness;
        var target = harness.MapBacked(0x10000, ReadWrite);
        var vertices = harness.MapBacked(0x10000, ReadWrite);
        harness.Write(vertices, Triangle(-1f, -1f, 3f, -1f, -1f, 3f));
        // The last corner, whatever it looks like.
        var label = vertices + 2 * VertexStride;
        var host = (ICommandStreamHost)presenter.Instance;
        var translation = AgcExports.CreateCommandStreamTranslation(host.Memory, host);
        presenter.SetField("_translation", translation);
        var provider = new FixedProgramProvider((IShaderPipelineHost)presenter.Instance, vertices);
        var banks = Banks(RegisterWords.Color(target, Size, Size));
        GuestGpuMemoryHook.Attach(harness.Gpu);
        ulong submitted = 0;
        try
        {
            presenter.Run(() =>
            {
                void Stamp()
                {
                    var read = EndOfPipe.ReadReferenceClock();
                    Assert.True(host.Memory.TryWrite(label, BitConverter.GetBytes(read)));
                    host.TakeTime(0, label, read);
                }

                Stamp();
                new RenderExecutor(presenter.RenderHost, provider).DrawAuto(1, banks, Draw());
                var sink = new SliceDrawSink();
                var resolve = new RenderExecutor(presenter.RenderHost, provider, sink);
                using var cutter = new ShortSliceTests.Cutter(presenter, record: item =>
                {
                    if (item is AgcExports.GlobalBarrierWork) host.EmitGlobalBarrier();
                    else translation.RunDeferred(item);
                });
                cutter.BindToPresenter();
                var draw = typeof(AgcExports.CommandStreamTranslation).GetNestedType("ResolvedDrawWork", BindingFlags.NonPublic)!;
                for (var index = 0; index < 6; index++) cutter.Add(AgcExports.GlobalBarrierWork.Instance);
                cutter.AsProducer(Stamp);
                if (clockAt != "in the slice") cutter.Call(() => { });
                resolve.DrawAuto(2, banks, Draw());
                if (clockAt != "on the render thread") cutter.Add((AgcExports.DeferredWork)Activator.CreateInstance(draw, sink.Draw)!);
                else cutter.Call(() => new RenderExecutor(presenter.RenderHost, provider).DrawAuto(2, banks, Draw()));
                for (var index = 0; index < 12; index++) cutter.Add(AgcExports.GlobalBarrierWork.Instance);
                cutter.Call(() => { });
                try
                {
                    foreach (var slice in cutter.Cut())
                        if (presenter.GetField<object?>("_workers") is not null) Assert.True(slice.Done.Wait(TimeSpan.FromSeconds(10)));
                    Thread.Sleep(20);
                    submitted = EndOfPipe.ReadReferenceClock();
                    cutter.Run();
                    harness.Scheduler.Finish();
                    harness.Scheduler.RunCompletedOperations();
                }
                finally { presenter.SetField("_commandThread", null!); }
            });
        }
        finally { GuestGpuMemoryHook.Attach(null); }
        var time = BitConverter.ToUInt64(harness.Read(label, 8));
        harness.Shutdown();
        Assert.True(time >= submitted - ClockMillisecond, $"The label holds a time {(submitted - time) / (double)ClockMillisecond:F1} ms before the submission.");
    }
}
