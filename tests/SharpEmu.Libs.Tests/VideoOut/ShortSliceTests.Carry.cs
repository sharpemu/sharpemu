// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Reflection;
using SharpEmu.HLE;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Agc;
using SharpEmu.Libs.Gpu;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.Libs.Gpu.Vulkan;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.Libs.VideoOut;
using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Vulkan;
using Silk.NET.Vulkan;
using Xunit;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.Libs.Tests.VideoOut;

public sealed partial class ShortSliceTests
{
    internal sealed class InterruptProbe(Action<int, uint> observe) : IEndOfPipeSink
    {
        public void TriggerInterrupt(int eventId, uint contextId) => observe(eventId, contextId);
    }

    [Fact]
    public void StealingAndSplittingMixedSlicesExecutesEveryStoreAndCallOnce()
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var presenter = new PresenterUnderTest(fixture.Vulkan!);
        var label = presenter.Harness.MapBacked(0x10000, GuestPageProtection.Read | GuestPageProtection.Write);
        presenter.Run(() =>
        {
            using var cutter = new Cutter(presenter);
            for (var first = -80; first < 0; first++) cutter.Add(first);
            cutter.BetweenSegments(() => cutter.Executed.Add(161));
            for (var i = 0; i < 80; i++)
            {
                cutter.Add(2 * i, dispatch: true);
                cutter.Write(label, (byte)i);
                cutter.BetweenSegments(() => cutter.Executed.Add(2 * presenter.Harness.Read(label, 1)[0] + 1));
            }
            cutter.Call(() => cutter.Executed.Add(160));
            Assert.Equal(80, cutter.Cut().Sum(slice => slice.Count));
            var firstPass = cutter.Run(1);
            Assert.InRange(firstPass, 1, 80);
            Assert.Equal(Enumerable.Range(-80, firstPass), cutter.Executed);
            Assert.Equal(322 - firstPass, cutter.Run());
            Assert.Equal(Enumerable.Range(-80, 80).Append(161).Concat(Enumerable.Range(0, 161)), cutter.Executed);
        });
    }

    [Fact]
    public void ASliceSpansItsLabelsInOrder()
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var presenter = new PresenterUnderTest(fixture.Vulkan!);
        presenter.LoadRenderingCommands();
        var host = (ICommandStreamHost)presenter.Instance;
        var translation = AgcExports.CreateCommandStreamTranslation(host.Memory, host);
        presenter.SetField("_translation", translation);
        var label = presenter.Harness.MapBacked(0x10000, GuestPageProtection.Read | GuestPageProtection.Write);
        presenter.Harness.Write(label, new byte[4]);
        presenter.Run(() =>
        {
            var inline = 0;
            using var cutter = new Cutter(presenter, record: work =>
            {
                inline++;
                host.EmitGlobalBarrier();
            });
            cutter.BindToPresenter();
            var seen = new List<byte>();
            for (byte group = 1; group <= 3; group++)
            {
                for (var i = 0; i < 4; i++) cutter.Add(AgcExports.GlobalBarrierWork.Instance);
                cutter.Write(label, group);
                cutter.InSlice(() => seen.Add(presenter.Harness.Read(label, 1)[0]));
            }

            cutter.Add(AgcExports.GlobalBarrierWork.Instance);
            cutter.Call(() => { });
            var slices = cutter.Cut();
            var workers = presenter.GetField<object?>("_workers") is not null;
            if (workers)
            {
                var slice = Assert.Single(slices);
                Assert.Equal(19, slice.Count);
                Assert.True(slice.Done.Wait(TimeSpan.FromSeconds(10)));
            }

            try
            {
                Assert.Equal(20, cutter.Run());
                Assert.Equal(new byte[] { 1, 2, 3 }, seen);
                Assert.Equal(workers ? 0 : 13, inline);
            }
            finally { presenter.SetField("_commandThread", null!); }
        });
        presenter.Harness.Shutdown();
    }

    // A worker records what reads a range by address while a write from in front of it still has to land there. One from inside its part of the slice has its
    // place between two items, so the reader begins the next part.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AWorkerReadsByAddressBehindAHeldWrite(bool within)
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan, shaderInt64: true)) return;
        using var fatal = new FatalScope();
        using var presenter = new PresenterUnderTest(fixture.Vulkan!);
        presenter.LoadRenderingCommands();
        presenter.SetField("_minStorageBufferOffsetAlignment", 256UL);
        var harness = presenter.Harness;
        var output = harness.MapBacked(0x10000, GuestPageProtection.Read | GuestPageProtection.Write);
        var range = harness.MapBacked(0x10000, GuestPageProtection.Read | GuestPageProtection.Write);
        var label = harness.MapBacked(0x10000, GuestPageProtection.Read | GuestPageProtection.Write);
        var host = (ICommandStreamHost)presenter.Instance;
        var translation = AgcExports.CreateCommandStreamTranslation(host.Memory, host);
        presenter.SetField("_translation", translation);
        var previous = SharpEmu.HLE.GpuMemory.GuestGpuMemoryHook.Current;
        SharpEmu.HLE.GpuMemory.GuestGpuMemoryHook.Attach(harness.Gpu);
        try
        {
            var buffer = presenter.Run(() =>
            {
                var stage = MakeAtomicAddStage(presenter, output, out var program);
                typeof(ResourceSnapshot).GetProperty(nameof(ResourceSnapshot.DeviceAddressRanges))!
                    .SetValue(stage.Resources, new[] { new DeviceAddressRange(0, range, 0x1000, true, false) });
                var input = new ComputeInputInfo { Stage = stage, ThreadsX = 1, ThreadsY = 1, ThreadsZ = 1 };
                var pipelines = (IShaderPipelineProvider)typeof(AgcExports.CommandStreamTranslation)
                    .GetField("_pipelines", PresenterUnderTest.InstanceMembers)!.GetValue(translation)!;
                Assert.True(SpinWait.SpinUntil(() => pipelines.TryCreateComputePipeline(input, program, out _), TimeSpan.FromSeconds(10)));
                _ = harness.Cache.FindBuffer(output, 4);
                var found = harness.Cache.GetBuffer(harness.Cache.FindBuffer(range, 0x1000));
                var inline = 0;
                using var cutter = new Cutter(presenter, record: work =>
                {
                    if (work is AgcExports.GlobalBarrierWork) host.EmitGlobalBarrier();
                    else
                    {
                        inline++;
                        translation.RunDeferred(work);
                    }
                });
                cutter.BindToPresenter();
                void Publish(bool on) => typeof(SubmissionScheduler).GetField("_publishingMemory", PresenterUnderTest.InstanceMembers)!.SetValue(harness.Scheduler, !on);
                void Hold() => cutter.AsProducer(() => Assert.True(host.TryDeferOrderedWrite(0, range + 0x40, [9, 0, 0, 0])));
                try
                {
                    Publish(false);
                    cutter.AsProducer(() =>
                    {
                        Assert.True(host.TryDeferEndOfPipe(33, new(EndOfPipeWriteKind.Write32, 1, label, 7, WaitForGpu: true)));
                        Assert.True(host.TryReadDeferredLabel(0, label, 4, out _, out _));
                    });
                    if (!within) Hold();
                    cutter.Run();
                    for (var i = 0; i < 4; i++) cutter.Add(AgcExports.GlobalBarrierWork.Instance);
                    if (within) Hold();
                    cutter.Add((AgcExports.DeferredWork)Activator.CreateInstance(typeof(AgcExports.CommandStreamTranslation).GetNestedType("ResolvedDispatchWork", BindingFlags.NonPublic)!,
                        new ResolvedDispatch { Sequence = 1, GroupsX = 1, GroupsY = 1, GroupsZ = 1, HasStorageWrites = true, Program = new ComputeProgram { Program = program, Input = input } })!);
                    for (var i = 0; i < 4; i++) cutter.Add(AgcExports.GlobalBarrierWork.Instance);
                    cutter.Call(() => { });
                    var slices = cutter.Cut();
                    var workers = presenter.GetField<object?>("_workers") is not null;
                    if (workers) Assert.True(Assert.Single(slices).Done.Wait(TimeSpan.FromSeconds(10)));
                    cutter.Run();
                    Assert.Equal(workers ? 0 : 1, inline);
                    Assert.Equal(0, harness.ReadBacking(range + 0x40, 1)[0]);
                }
                finally
                {
                    Publish(true);
                    presenter.SetField("_commandThread", null!);
                    harness.Scheduler.Finish();
                }

                return found;
            });
            Assert.Equal(9, harness.ReadBack(buffer, buffer.Offset(range + 0x40), 1)[0]);
        }
        finally { SharpEmu.HLE.GpuMemory.GuestGpuMemoryHook.Attach(previous); }
        harness.Shutdown();
    }

    // Only a store over a buffer is a command for the GPU.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ASegmentWithoutCommandsIsJoinedWithoutASubmission(bool labelInBuffer)
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var presenter = new PresenterUnderTest(fixture.Vulkan!);
        presenter.LoadRenderingCommands();
        var host = (ICommandStreamHost)presenter.Instance;
        presenter.SetField("_translation", AgcExports.CreateCommandStreamTranslation(host.Memory, host));
        var harness = presenter.Harness;
        var label = harness.MapBacked(0x10000, GuestPageProtection.Read | GuestPageProtection.Write);
        harness.Write(label, new byte[4]);
        presenter.Run(() =>
        {
            if (labelInBuffer) _ = harness.Cache.ObtainBuffer(label, 0x1000, isWritten: false, allowStream: false);
            _ = harness.Cache.RefreshSnapshot();
            var inline = 0;
            using var cutter = new Cutter(presenter, record: work =>
            {
                inline++;
                host.EmitGlobalBarrier();
            });
            cutter.BindToPresenter();
            var seen = new List<byte>();
            for (var i = 0; i < 8; i++) cutter.Add(AgcExports.GlobalBarrierWork.Instance);
            cutter.Write(label, 7, 0, 0, 0);
            cutter.InSlice(() => seen.Add(harness.Read(label, 1)[0]));
            cutter.Add(AgcExports.GlobalBarrierWork.Instance);
            cutter.Call(() => { });
            Assert.True(Assert.Single(cutter.Cut()).Done.Wait(TimeSpan.FromSeconds(10)));
            var tick = harness.Scheduler.CurrentTick;
            try
            {
                Assert.Equal(12, cutter.Run());
                Assert.Equal((0, 7), (inline, Assert.Single(seen)));
                Assert.Equal(labelInBuffer ? tick + 1 : tick, harness.Scheduler.CurrentTick);
                Assert.True(harness.Scheduler.Current.HasPendingCommands);
            }
            finally { presenter.SetField("_commandThread", null!); }
        });
        harness.Shutdown();
    }

    // The title blocks on what the segment holds and sends nothing more: only the render loop is left to submit what that waits for.
    [Theory]
    [InlineData("label", false)]
    [InlineData("label", true)]
    [InlineData("interrupt", false)]
    [InlineData("interrupt", true)]
    [InlineData("occlusion", false)]
    [InlineData("occlusion", true)]
    [InlineData("ordered store", true)]
    public void AGuestThatBlocksOnTheLastSegmentWithoutCommandsGoesOn(string what, bool workInFront)
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var presenter = new PresenterUnderTest(fixture.Vulkan!);
        presenter.LoadRenderingCommands();
        presenter.SetField("_supportsPreciseOcclusion", true);
        presenter.SetField("_window", System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(SdlHostWindow)));
        var host = (ICommandStreamHost)presenter.Instance;
        presenter.SetField("_translation", AgcExports.CreateCommandStreamTranslation(host.Memory, host));
        var interrupts = 0;
        presenter.SetField("_endOfPipe", new EndOfPipe(new InterruptProbe((_, _) => interrupts++), (IFlipSubmitter)presenter.Instance));
        var harness = presenter.Harness;
        var scheduler = harness.Scheduler;
        var label = harness.MapBacked(0x10000, GuestPageProtection.Read | GuestPageProtection.Write);
        var target = harness.MapBacked(0x10000, GuestPageProtection.Read | GuestPageProtection.Write);
        harness.Write(label, new byte[64]);
        presenter.Run(() =>
        {
            if (what == "occlusion") Assert.True(host.ResetOcclusionCounter(0));
            using var cutter = new Cutter(presenter, record: _ => host.EmitGlobalBarrier());
            cutter.BindToPresenter();
            try
            {
                var work = 0UL;
                if (workInFront)
                {
                    presenter.InvokeMethod("EnsureBatchedGuestCommands");
                    var (buffer, offset) = harness.Cache.ObtainBuffer(target, 0x10000, isWritten: true);
                    buffer.Fill(offset, 0x10000, 5);
                    work = scheduler.CurrentTick;
                }

                for (var i = 0; i < 8; i++) cutter.Add(AgcExports.GlobalBarrierWork.Instance);
                cutter.AsProducer(() => Assert.True(what switch
                {
                    "label" => host.TryDeferEndOfPipe(1, new(EndOfPipeWriteKind.Write32, 1, label, 7, WaitForGpu: true)),
                    "interrupt" => host.TryDeferEndOfPipe(1, new(EndOfPipeWriteKind.Interrupt32, 1, label, 7, EventId: 1, WaitForGpu: true)),
                    "occlusion" => host.DumpOcclusionCounter(0, label, 1, 16),
                    _ => host.TryDeferEndOfPipe(1, new(EndOfPipeWriteKind.Write32, 1, label + 32, 7, WaitForGpu: true)) &&
                        host.TryReadDeferredLabel(0, label + 32, 4, out _, out _) && host.TryDeferOrderedWrite(0, label, [7, 0, 0, 0]),
                }));
                cutter.Add(AgcExports.GlobalBarrierWork.Instance);
                cutter.Call(() => { });
                var slice = Assert.Single(cutter.Cut());
                Assert.True(slice.Done.Wait(TimeSpan.FromSeconds(10)));
                var tick = scheduler.CurrentTick;
                cutter.Run();
                Assert.Equal(tick, scheduler.CurrentTick);

                var landedBehind = 0UL;
                Assert.True(SpinWait.SpinUntil(() =>
                {
                    // As the render loop does it.
                    presenter.InvokeMethod("CollectCompletedGuestSubmissions", false);
                    scheduler.SubmitDeferred();
                    presenter.InvokeMethod("FlushDueGuestBatch");
                    landedBehind = scheduler.CompletedTick;
                    return harness.Read(label, 8).Any(static value => value != 0);
                }, TimeSpan.FromSeconds(10)), $"{what} never reached the guest");
                // A count of samples is ready before unrelated work in front of it has run.
                Assert.True(what == "occlusion" || landedBehind >= work);
                Assert.Equal(what == "interrupt" ? 1 : 0, interrupts);
                Assert.InRange(scheduler.CurrentTick, tick, tick + 1);
            }
            finally { presenter.SetField("_commandThread", null!); }
        });
        harness.Shutdown();
    }

    [Fact]
    public void AStoreBesideAnImageOnItsPageIsPostedAndOneInsideItIsNot()
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var presenter = new PresenterUnderTest(fixture.Vulkan!);
        presenter.LoadRenderingCommands();
        var host = (ICommandStreamHost)presenter.Instance;
        presenter.SetField("_translation", AgcExports.CreateCommandStreamTranslation(host.Memory, host));
        var counter = presenter.Harness.MapBacked(0x10000, GuestPageProtection.Read | GuestPageProtection.Write);
        var texels = counter + 0x800;
        var request = ImageCacheTestSupport.AsColorTarget(ImageCacheTestSupport.LinearRequest(texels, 8, Format.R16G16B16A16Sfloat,
            GuestPixelFormat.Bits16_16_16_16Float, GuestImageType.Color2D, new Extent3D(1, 1, 1), 1, 8, 1));
        presenter.Harness.Find(ref request);
        presenter.Run(() =>
        {
            using var cutter = new Cutter(presenter, record: _ => { });
            cutter.BindToPresenter();
            try
            {
                var stream = (IKernelWriteStream)presenter.Instance;
                cutter.AsProducer(() =>
                {
                    Assert.Equal(KernelWriteRefusal.None, KernelWritePolicy.Check(stream, counter, 4));
                    Assert.Equal(KernelWriteRefusal.Image, KernelWritePolicy.Check(stream, texels, 4));
                });
            }
            finally { presenter.SetField("_commandThread", null!); }
        });
        presenter.Harness.Shutdown();
    }

    [Fact]
    public void ASmallFillStaysInItsSliceAndLandsInOrder()
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var presenter = new PresenterUnderTest(fixture.Vulkan!);
        presenter.LoadRenderingCommands();
        var host = (ICommandStreamHost)presenter.Instance;
        var translation = AgcExports.CreateCommandStreamTranslation(host.Memory, host);
        presenter.SetField("_translation", translation);
        var label = presenter.Harness.MapBacked(0x10000, GuestPageProtection.Read | GuestPageProtection.Write);
        presenter.Harness.Write(label, new byte[4]);
        presenter.Run(() =>
        {
            var inline = 0;
            using var cutter = new Cutter(presenter, record: work =>
            {
                inline++;
                host.EmitGlobalBarrier();
            });
            cutter.BindToPresenter();
            var seen = new List<byte>();
            for (byte group = 1; group <= 3; group++)
            {
                for (var i = 0; i < 4; i++) cutter.Add(AgcExports.GlobalBarrierWork.Instance);
                var value = group;
                cutter.AsProducer(() => host.FillBuffer(label, 4, value, isGds: false));
                cutter.InSlice(() => seen.Add(presenter.Harness.Read(label, 1)[0]));
            }

            cutter.Add(AgcExports.GlobalBarrierWork.Instance);
            cutter.Call(() => { });
            var slices = cutter.Cut();
            var workers = presenter.GetField<object?>("_workers") is not null;
            if (workers)
            {
                var slice = Assert.Single(slices);
                Assert.Equal(19, slice.Count);
                Assert.True(slice.Done.Wait(TimeSpan.FromSeconds(10)));
            }

            try
            {
                Assert.Equal(20, cutter.Run());
                Assert.Equal(new byte[] { 1, 2, 3 }, seen);
                Assert.Equal(workers ? 0 : 13, inline);
            }
            finally { presenter.SetField("_commandThread", null!); }
        });
        presenter.Harness.Shutdown();
    }

    [Fact]
    public void ASubmissionContextIsPostedWithTheFirstItemOfItsSlice()
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var presenter = new PresenterUnderTest(fixture.Vulkan!);
        presenter.LoadRenderingCommands();
        var host = (ICommandStreamHost)presenter.Instance;
        presenter.SetField("_translation", AgcExports.CreateCommandStreamTranslation(host.Memory, host));
        presenter.Run(() =>
        {
            using var cutter = new Cutter(presenter);
            cutter.BindToPresenter();
            var seen = new List<ulong>();
            cutter.AsProducer(() =>
            {
                host.BeginSubmission(1, 17);
                host.BeginSubmission(2, 18);
                cutter.BetweenSegments(() => seen.Add(presenter.GetField<SubmissionContext>("_submissionContext").SubmissionId));
            });

            Assert.Equal(2, cutter.Run());
            Assert.Equal([18UL], seen);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CarriedStoresSupplyEachIndirectDispatchAtItsOwnSequence(bool refuseSecond)
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan, shaderInt64: true)) return;
        using var fatal = new FatalScope();
        using var presenter = new PresenterUnderTest(fixture.Vulkan!);
        presenter.SetField("_minStorageBufferOffsetAlignment", 256UL);
        presenter.LoadRenderingCommands();
        var harness = presenter.Harness;
        var args = harness.MapBacked(0x10000, GuestPageProtection.Read | GuestPageProtection.Write);
        var output = harness.MapBacked(0x10000, GuestPageProtection.Read | GuestPageProtection.Write);
        harness.Write(args, [2, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0]);
        harness.Write(output, new byte[4]);
        var host = (ICommandStreamHost)presenter.Instance;
        var translation = AgcExports.CreateCommandStreamTranslation(host.Memory, host);
        presenter.SetField("_translation", translation);
        var interrupts = new System.Collections.Concurrent.ConcurrentQueue<(int, uint)>();
        presenter.SetField("_endOfPipe", new EndOfPipe(new InterruptProbe((id, context) => interrupts.Enqueue((id, context))),
            (IFlipSubmitter)presenter.Instance));
        var buffer = presenter.Run(() =>
        {
            var stage = MakeAtomicAddStage(presenter, output, out var program);
            // While its pipeline compiles, only the render thread can tell whether a dispatch runs any group.
            var pipelines = (IShaderPipelineProvider)typeof(AgcExports.CommandStreamTranslation)
                .GetField("_pipelines", PresenterUnderTest.InstanceMembers)!.GetValue(translation)!;
            Assert.True(SpinWait.SpinUntil(() => pipelines.TryCreateComputePipeline(
                new ComputeInputInfo { Stage = stage, ThreadsX = 1, ThreadsY = 1, ThreadsZ = 1 }, program, out _), TimeSpan.FromSeconds(10)));
            var result = harness.Cache.GetBuffer(harness.Cache.FindBuffer(output, 4));
            var type = typeof(AgcExports.CommandStreamTranslation).GetNestedType("ResolvedDispatchWork", BindingFlags.NonPublic)!;
            AgcExports.DeferredWork Dispatch(long sequence, bool permute)
            {
                var input = new ComputeInputInfo { Stage = stage, ThreadsX = 1, ThreadsY = 1, ThreadsZ = 1, GroupIdY = permute };
                return (AgcExports.DeferredWork)Activator.CreateInstance(type, new ResolvedDispatch
                {
                    Sequence = sequence, IndirectArgumentsAddress = args, HasStorageWrites = true,
                    Program = new ComputeProgram { Program = program, Input = input },
                })!;
            }
            var inlineDispatches = 0;
            using var cutter = new Cutter(presenter, record: work =>
            {
                if (work is AgcExports.GlobalBarrierWork) host.EmitGlobalBarrier();
                else
                {
                    inlineDispatches++;
                    translation.RunDeferred(work);
                }
            });
            cutter.BindToPresenter();
            var calls = new List<(byte, long)>();
            void Observe()
            {
                Assert.Equal(17UL, presenter.GetField<SubmissionContext>("_submissionContext").SubmissionId);
                calls.Add((harness.Read(args, 1)[0], translation.PendingWrites!.Released));
            }
            cutter.Add(Dispatch(1, false));
            for (var i = 0; i < 7; i++) cutter.Add(AgcExports.GlobalBarrierWork.Instance);
            cutter.Write(args, 7);
            cutter.AsProducer(() =>
            {
                host.BeginSubmission(0, 16);
                host.BeginSubmission(1, 17);
                cutter.BetweenSegments(Observe);
            });
            for (var i = 0; i < 7; i++) cutter.Add(AgcExports.GlobalBarrierWork.Instance);
            cutter.Add(Dispatch(5, refuseSecond));
            cutter.Write(args, 11);
            cutter.BetweenSegments(Observe);
            cutter.AsProducer(() =>
            {
                host.RecordEndOfPipe(new(EndOfPipeWriteKind.Write32, 17, args, 11));
                host.FlushSlice();
            });
            cutter.Add(AgcExports.GlobalBarrierWork.Instance);
            cutter.Add(AgcExports.GlobalBarrierWork.Instance);
            cutter.AsProducer(() => host.RecordEndOfPipe(new(EndOfPipeWriteKind.InterruptOnly, 17, EventId: 3, ContextId: 9)));
            cutter.Add(AgcExports.GlobalBarrierWork.Instance);
            cutter.Call(() => calls.Add((0, 0)));
            var slices = cutter.Cut();
            var workers = presenter.GetField<object?>("_workers") is not null;
            Assert.Equal(workers ? new[] { 8, 8 } : [], slices.Select(slice => slice.Count));
            foreach (var slice in slices) Assert.True(slice.Done.Wait(TimeSpan.FromSeconds(10)));
            Assert.Empty(calls);
            Assert.Equal(2, harness.Read(args, 1)[0]);
            try
            {
                Assert.Equal(27, cutter.Run());
                Assert.Equal(new (byte, long)[] { (7, 1), (11, 5), (0, 0) }, calls);
                Assert.Equal(workers ? (refuseSecond ? 1 : 0) : 2, inlineDispatches);
            }
            finally
            {
                harness.Scheduler.Finish();
                harness.Scheduler.WaitForAllPriorityOperations();
                presenter.SetField("_commandThread", null!);
            }
            return result;
        });
        // Each invocation atomically increments one word. The first dispatch must read 2,
        // the second 7, and neither may see the final 11, even when both recorded ahead.
        Assert.Equal(9u, BitConverter.ToUInt32(harness.ReadBack(buffer, buffer.Offset(output), 4)));
        Assert.Equal(new[] { (3, 9u) }, interrupts);
        harness.Shutdown();
        fixture.Vulkan!.AssertNoValidationMessages();
    }

    // The store of a label is an item of its own. The label becomes another one only where a landing waits for its tick, or an interrupt comes with it.
    [Theory]
    [InlineData(EndOfPipeWriteKind.Write32, false, 0)]
    [InlineData(EndOfPipeWriteKind.WriteBack64, false, 0)]
    [InlineData(EndOfPipeWriteKind.ClockWrite, false, 0)]
    [InlineData(EndOfPipeWriteKind.Write64, true, 1)]
    [InlineData(EndOfPipeWriteKind.InterruptOnly, false, 1)]
    public void ALabelStoredAtOnceIsNoItemOfTheStream(EndOfPipeWriteKind kind, bool lands, int items)
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var fatal = new FatalScope();
        using var presenter = new PresenterUnderTest(fixture.Vulkan!);
        var host = (ICommandStreamHost)presenter.Instance;
        presenter.SetField("_endOfPipe", new EndOfPipe(new InterruptProbe(static (_, _) => { }), (IFlipSubmitter)presenter.Instance));
        presenter.Run(() =>
        {
            using var cutter = new Cutter(presenter);
            cutter.BindToPresenter();
            var landing = lands ? new EndOfPipeLanding(0, 0x1000, sizeof(ulong), 7, 1) : null;
            cutter.AsProducer(() => host.RecordEndOfPipe(new(kind, 1, kind == EndOfPipeWriteKind.InterruptOnly ? 0ul : 0x1000, 7, Landing: landing)));
            Assert.Equal(items, cutter.Run());
            presenter.Harness.Scheduler.Finish();
            presenter.SetField("_commandThread", null!);
        });
    }

    [Fact]
    public void BoundedCopyRecordedBeforeItsDestinationBecomesMetadataRunsInOrder()
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var fatal = new FatalScope();
        using var presenter = new PresenterUnderTest(fixture.Vulkan!);
        presenter.LoadRenderingCommands();
        presenter.SetField("_minStorageBufferOffsetAlignment", 256UL);
        var harness = presenter.Harness;
        var source = harness.MapBacked(0x10000, ImageCacheTestSupport.ReadWrite);
        var destination = source + 4;
        harness.Write(source, ImageCacheTestSupport.Bytes(0x13579bdfu));
        var host = (ICommandStreamHost)presenter.Instance;
        var translation = AgcExports.CreateCommandStreamTranslation(host.Memory, host);
        presenter.SetField("_translation", translation);
        presenter.Run(() =>
        {
            var kernel = Program(BufferLoad(0, 0), BufferStore(8, 0, 4), EndProgram(16));
            var stage = MakeAtomicAddStage(presenter, source, out var module, kernel, 8);
            var program = new ComputeProgram { Program = module, Input = new ComputeInputInfo
                { Stage = stage, ThreadsX = 1, ThreadsY = 1, ThreadsZ = 1 } };
            var workType = typeof(AgcExports.CommandStreamTranslation).GetNestedType("ResolvedDispatchWork", BindingFlags.NonPublic)!;
            AgcExports.DeferredWork Copy(long seq) => (AgcExports.DeferredWork)Activator.CreateInstance(workType,
                new ResolvedDispatch { Sequence = seq, Program = program, GroupsX = 1, GroupsY = 1, GroupsZ = 1,
                    HasStorageWrites = true, BoundedCopy = new(destination, source, 1, 1) })!;
            var owner = harness.Cache.ObtainBuffer(source, 8, isWritten: true);
            // GPU ownership makes the worker record the copy in both rounds.
            owner.Buffer.Fill(owner.Offset + 4, 4, 0u);
            translation.RunDeferred(Copy(1));
            harness.Cache.RefreshSnapshot();

            foreach (var register in new[] { false, true })
            {
                var expected = register ? 0x2468ace0u : 0x10203040u;
                owner = harness.Cache.ObtainBuffer(source, 8, isWritten: true);
                owner.Buffer.Fill(owner.Offset, 4, expected);
                owner.Buffer.Fill(owner.Offset + 4, 4, 0u);
                harness.Cache.RefreshSnapshot();
                var inline = 0;
                using var cutter = new Cutter(presenter, record: work =>
                {
                    if (work is AgcExports.GlobalBarrierWork) host.EmitGlobalBarrier();
                    else { inline++; translation.RunDeferred(work); }
                });
                cutter.BindToPresenter();
                try
                {
                    cutter.Call(() => { });
                    cutter.Add(Copy(register ? 3 : 2));
                    for (var i = 0; i < 7; i++) cutter.Add(AgcExports.GlobalBarrierWork.Instance);
                    cutter.Call(() => { });
                    var slices = cutter.Cut();
                    var workers = presenter.GetField<object?>("_workers") is not null;
                    if (workers) Assert.True(Assert.Single(slices).Done.Wait(TimeSpan.FromSeconds(10)));
                    else Assert.Empty(slices);
                    if (register) harness.Images.RegisterDccMetadataForTest(destination, 4);
                    cutter.Run();
                    Assert.Equal(register || !workers ? 1 : 0, inline);
                    Assert.True(harness.Cache.TrySynchronizeCpuRead(destination, 4));
                    Assert.Equal(expected, BitConverter.ToUInt32(harness.ReadBacking(destination, 4)));
                }
                finally { presenter.SetField("_commandThread", null!); }
            }
        });
        harness.Shutdown();
    }

    // The render thread runs the fill, and the worker has recorded what follows it.
    [Fact]
    public void AWorkerGoesOnBehindAMetadataFill()
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var presenter = new PresenterUnderTest(fixture.Vulkan!);
        presenter.LoadRenderingCommands();
        var harness = presenter.Harness;
        var keys = harness.MapBacked(0x10000, ImageCacheTestSupport.ReadWrite);
        presenter.Run(() => Assert.Equal(1, RunInASlice(presenter, keys, sizeof(uint), new(new((uint)keys, (uint)(keys >> 32) | 4u << 16, 1024, 0), 0, 4096))));
        harness.Shutdown();
    }

    // Readers keep away from an equal page while a store through an address is unknown. The next submission scans for it, in the middle of the guest's.
    [Fact]
    public void TheSubmissionBehindAStoreThroughAnAddressScansForIt()
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var presenter = new PresenterUnderTest(fixture.Vulkan!);
        var (harness, cache) = (presenter.Harness, presenter.Harness.Cache);
        var address = harness.MapBacked(0x10000, ImageCacheTestSupport.ReadWrite);
        void Submit()
        {
            harness.Scheduler.Flush();
            harness.Scheduler.Wait(harness.Scheduler.CurrentTick - 1);
            harness.Scheduler.RunCompletedOperations();
        }

        presenter.Run(() =>
        {
            cache.ObtainBuffer(address, 0x2000, isWritten: true);
            Assert.True(cache.TryWriteOverGpuBytes(address, new byte[0x2000]));
            cache.ObtainBuffer(address, 0x2000, isWritten: true, reportsPages: true);
            harness.Scheduler.Finish();
            cache.PumpEagerReadbacks();
            Assert.Equal((true, false), (cache.HasGpuDirtyPages(address, 16), cache.HasNewerBytes(address, 16)));
            cache.NoteDeviceAddressWriter();
            Submit();
            Assert.True(cache.HasNewerBytes(address, 16));
            Submit();
            Assert.Equal((true, false), (cache.HasGpuDirtyPages(address, 16), cache.HasNewerBytes(address, 16)));
        });
        harness.Shutdown();
    }

    // The programs of a slice run behind the command buffer that is open when it joins. The next submission copies the marks of the pages they stored to.
    [Fact]
    public void AProgramOfASliceKeepsThePageItStoredTo()
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var presenter = new PresenterUnderTest(fixture.Vulkan!);
        presenter.LoadRenderingCommands();
        presenter.SetField("_minStorageBufferOffsetAlignment", 256UL);
        const uint bytes = 1 << 20;
        var (harness, cache) = (presenter.Harness, presenter.Harness.Cache);
        var heap = harness.MapBacked(bytes, ImageCacheTestSupport.ReadWrite);
        presenter.Run(() =>
        {
            cache.ObtainBuffer(heap, bytes, isWritten: false);
            cache.RefreshSnapshot();
            Assert.Equal(0, RunInASlice(presenter, heap, bytes, null));
            harness.Scheduler.Finish();
            cache.PumpEagerReadbacks();
            Assert.Equal((true, false), (cache.HasNewerBytes(heap, 4), cache.HasNewerBytes(heap + 0x1000, 4)));
        });
        harness.Shutdown();
    }

    public static TheoryData<string, string, bool, bool> PublicationPlaces()
    {
        var data = new TheoryData<string, string, bool, bool>();
        foreach (var place in new[] { "ahead", "inside", "behind" })
            foreach (var what in new[] { "label", "store", "copy" })
                for (var way = 0; way < 4; way++) data.Add(place, what, (way & 1) != 0, (way & 2) != 0);
        return data;
    }

    // A label, a held-back store or a held-back copy of the stream lands under a binding of a program: in front of the program's slice, between the slice's
    // first items and the program, or behind it. A worker records the program all the same, and it finds and leaves what it does from the render thread.
    [Theory]
    [MemberData(nameof(PublicationPlaces))]
    public void AProgramOfAWorkerKeepsItsPlaceBesideAPublication(string place, string what, bool written, bool worker)
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan)) return;
        using var fatal = new FatalScope();
        using var presenter = new PresenterUnderTest(fixture.Vulkan!);
        presenter.LoadRenderingCommands();
        presenter.SetField("_minStorageBufferOffsetAlignment", 256UL);
        var (harness, cache) = (presenter.Harness, presenter.Harness.Cache);
        var page = harness.MapBacked(0x10000, ImageCacheTestSupport.ReadWrite);
        var (word, result, foreign, source) = (page + 0x10, page + 0x8000, page + 0xC000, page + 0xE000);
        var held = what != "label";
        harness.Write(word, [5, 0, 0, 0]);
        harness.Write(source, [7, 0, 0, 0]);
        harness.Write(result, new byte[4]);
        var host = (ICommandStreamHost)presenter.Instance;
        var translation = AgcExports.CreateCommandStreamTranslation(host.Memory, host);
        presenter.SetField("_translation", translation);
        var (inline, reasons) = (0, "");
        uint[] Buffer(ulong address, uint bytes) => [(uint)address, (uint)(address >> 32), bytes, 0];
        presenter.Run(() =>
        {
            foreach (var used in new[] { page, result }) cache.FindBuffer(used, 0x100);
            var program = written ? Program(MoveVector(0, 4, 1), BufferAtomicAdd(8, 0, 0x10), EndProgram(16))
                : Program(BufferLoad(0, 0, 0x10), BufferStore(8, 4), EndProgram(16));
            var stage = MakeAtomicAddStage(presenter, page, out var module, program, userData: [.. Buffer(page, 0x100), .. Buffer(result, 4)]);
            using var cutter = new Cutter(presenter, record: work =>
            {
                inline++;
                if (work is AgcExports.GlobalBarrierWork) host.EmitGlobalBarrier();
                else translation.RunDeferred(work);
            });
            if (!worker) presenter.InvokeMethod("StopRenderWorkers");
            cutter.BindToPresenter();
            try
            {
                void Publish() => cutter.AsProducer(() =>
                {
                    if (what == "store") Assert.True(host.TryDeferOrderedWrite(0, word, [7, 0, 0, 0]));
                    else if (what == "label") Assert.True(host.TryDeferEndOfPipe(33, new(EndOfPipeWriteKind.Write32, 1, word, 7, WaitForGpu: true)));
                    else
                    {
                        Assert.False(host.MustHoldTransfer(0, word, 4));
                        host.CopyBuffer(word, source, 4, false, false);
                        Assert.True(host.HasPendingMemoryPublication(word, 4));
                    }
                });
                void Barriers()
                {
                    for (var i = 0; i < 8; i++) cutter.Add(AgcExports.GlobalBarrierWork.Instance);
                }

                if (held)
                    cutter.AsProducer(() =>
                    {
                        Assert.True(host.TryDeferEndOfPipe(33, new(EndOfPipeWriteKind.Write32, 1, foreign, 3, WaitForGpu: true)));
                        Assert.True(host.TryReadDeferredLabel(0, foreign, 4, out _, out _));
                    });
                if (place == "ahead") Publish();
                cutter.Call(() => { });
                Barriers();
                if (place == "inside") Publish();
                cutter.Add(DispatchOf(stage, module));
                if (place == "behind") Publish();
                Barriers();
                cutter.Call(() => { });
                foreach (var slice in cutter.Cut())
                {
                    Assert.True(slice.Done.Wait(TimeSpan.FromSeconds(10)));
                    foreach (var segment in (System.Collections.IEnumerable)slice.Slice.GetType().GetField("Segments")!.GetValue(slice.Slice)!)
                        reasons += segment.GetType().GetField("SerialReason")!.GetValue(segment) + ";";
                }

                cutter.Run();
                harness.Scheduler.Finish();
                harness.Scheduler.RunCompletedOperations();
            }
            finally { presenter.SetField("_commandThread", null!); }
        });

        Assert.Equal((worker ? 0 : 17, worker ? ";" : ""), (inline, reasons.Replace(";;", ";")));
        uint Word(ulong address)
        {
            cache.TrySynchronizeCpuRead(address, 4);
            return BitConverter.ToUInt32(harness.Read(address, 4));
        }

        if (written) Assert.Equal(place == "behind" ? 7u : 8u, Word(word));
        else
        {
            Assert.Equal(7u, Word(word));
            // A read goes past a label that has not landed, not past a store.
            if (place != "behind" && !held) Assert.Contains(Word(result), new[] { 5u, 7u });
            else Assert.Equal(place == "behind" ? 5u : 7u, Word(result));
        }

        harness.Shutdown();
        fixture.Vulkan!.AssertNoValidationMessages();
    }

    // A buffer of records ends where its mapping ends, as the last one of a heap does. Nothing of it is unmapped, so a worker binds it whatever the
    // bounds mode of the V# is, and the join has no mapping table to ask.
    [Theory]
    [InlineData(0u, true)]
    [InlineData(1u, true)]
    [InlineData(0u, false)]
    [InlineData(1u, false)]
    public void ABufferThatEndsWithItsMappingStaysOnTheWorker(uint bounds, bool span)
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan) || !SparseGuestArena.IsSupported(fixture.Vulkan!.DeviceInfo)) return;
        using var fatal = new FatalScope();
        using var presenter = new PresenterUnderTest(fixture.Vulkan!);
        presenter.LoadRenderingCommands();
        presenter.SetField("_minStorageBufferOffsetAlignment", 256UL);
        var (harness, cache) = (presenter.Harness, presenter.Harness.Cache);
        var result = harness.MapBacked(0x10000, ImageCacheTestSupport.ReadWrite);
        var (first, granule, _) = harness.MapBackedSandwich();
        harness.Write(first, [3, 0, 0, 0]);
        harness.Write(result, new byte[8]);
        presenter.SetField("_guestMemory", new HoledMemory(harness.Memory, new GuestSpan(first + granule, granule)));
        var asked = 0;
        // As the kernel's table answers for a range that runs out of its mapping. Without a span the device or the table has none.
        cache.ResolveSparseSpan = (ulong address, ulong size, ulong limit, List<GuestSpan> mapped, out ulong begin, out ulong end) =>
        {
            asked++;
            mapped.Clear();
            (begin, end) = (first, address + size);
            if (!span || address + size <= first + granule) return false;
            mapped.Add(new GuestSpan(first, granule));
            return true;
        };
        var host = (ICommandStreamHost)presenter.Instance;
        var translation = AgcExports.CreateCommandStreamTranslation(host.Memory, host);
        presenter.SetField("_translation", translation);
        var inline = 0;
        var (cutter, stage, module) = presenter.Run(() =>
        {
            cache.FindBuffer(result, 0x100);
            cache.ObtainBuffer(first, granule, isWritten: false);
            var program = Program(MoveVector(0, 0, 0), MoveVector(8, 1, 0),
                BufferAccess(16, "BufferLoadDword", 0, vectorData: 4, indexEnabled: true, offsetEnabled: true), BufferAtomicAdd(24, 4), EndProgram(32));
            var stage = MakeAtomicAddStage(presenter, first, out var module, program,
                userData: [(uint)first, (uint)(first >> 32) | 16u << 16, (uint)(granule / 16), bounds << 28, (uint)result, (uint)(result >> 32), 8, 0]);
            Assert.Equal(bounds == 1, stage.Program!.Resources!.Info.Buffers[0].RecordSlot >= 0);
            var cutter = new Cutter(presenter, record: work =>
            {
                inline++;
                if (work is AgcExports.GlobalBarrierWork) host.EmitGlobalBarrier();
                else translation.RunDeferred(work);
            });
            cutter.BindToPresenter();
            return (cutter, stage, module);
        });
        var seen = new List<string>();
        try
        {
            for (var round = 0; round < 3; round++)
            {
                (inline, asked) = (0, 0);
                var reason = presenter.Run(() =>
                {
                    cache.RefreshSnapshot();
                    cutter.Call(() => { });
                    cutter.Add(DispatchOf(stage, module));
                    for (var i = 0; i < 8; i++) cutter.Add(AgcExports.GlobalBarrierWork.Instance);
                    cutter.Call(() => { });
                    var (_, done, slice) = Assert.Single(cutter.Cut());
                    Assert.True(done.Wait(TimeSpan.FromSeconds(10)));
                    var segments = (System.Collections.IEnumerable)slice.GetType().GetField("Segments")!.GetValue(slice)!;
                    var segment = segments.Cast<object>().First();
                    cutter.Run();
                    harness.Scheduler.Finish();
                    return (string?)segment.GetType().GetField("SerialReason")!.GetValue(segment);
                });
                seen.Add($"inline={inline} reason={reason ?? "none"} asked={asked}");
            }
        }
        finally
        {
            presenter.Run(cutter.Dispose);
            presenter.SetField("_commandThread", null!);
        }

        cache.TrySynchronizeCpuRead(result, 8);
        Assert.Equal(9u, BitConverter.ToUInt32(harness.Read(result, 4)));
        harness.Shutdown();
        Assert.Equal(Enumerable.Repeat("inline=0 reason=none asked=0", 3), seen);
    }

    // A program reads a range mapped in pieces: the data behind the hole in it, where the span has an arena, and zero there, where none can be made.
    // The render thread binds the range first; from then on a worker does it the same way, as long as that holds when its slice joins.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AWorkerBindsARangeMappedInPiecesAsTheRenderThreadDid(bool arena)
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan) || !SparseGuestArena.IsSupported(fixture.Vulkan!.DeviceInfo)) return;
        using var fatal = new FatalScope();
        using var presenter = new PresenterUnderTest(fixture.Vulkan!);
        presenter.LoadRenderingCommands();
        presenter.SetField("_minStorageBufferOffsetAlignment", 256UL);
        var (harness, cache) = (presenter.Harness, presenter.Harness.Cache);
        // In front of the hole, which would take it otherwise.
        var result = harness.MapBacked(0x10000, ImageCacheTestSupport.ReadWrite);
        var (first, granule, last) = harness.MapBackedSandwich();
        harness.Write(first, [3, 0, 0, 0]);
        harness.Write(last, [5, 0, 0, 0]);
        harness.Write(result, new byte[8]);
        presenter.SetField("_guestMemory", new HoledMemory(harness.Memory, new GuestSpan(first + granule, granule)));
        var pieces = 2;
        cache.ResolveSparseSpan = (ulong address, ulong size, ulong limit, List<GuestSpan> mapped, out ulong begin, out ulong end) =>
        {
            mapped.Clear();
            (begin, end) = (first, first + 3 * granule);
            if (address != first || size != 3 * granule) return false;
            mapped.Add(new GuestSpan(first, granule));
            if (pieces == 2) mapped.Add(new GuestSpan(last, granule));
            return true;
        };
        var refused = (HashSet<ulong>)typeof(GuestBufferCache).GetField("_arenasRefused", PresenterUnderTest.InstanceMembers)!.GetValue(cache)!;
        if (!arena) refused.Add(first);
        var host = (ICommandStreamHost)presenter.Instance;
        var translation = AgcExports.CreateCommandStreamTranslation(host.Memory, host);
        presenter.SetField("_translation", translation);
        var inline = 0;
        var (cutter, stage, module) = presenter.Run(() =>
        {
            cache.FindBuffer(result, 0x100);
            // Adds the first word of each piece to its own sum.
            var program = Program(MoveVector(0, 0, (uint)(2 * granule)), BufferLoad(8, 0), BufferAtomicAdd(16, 4),
                BufferAccess(24, "BufferLoadDword", 0, vectorData: 5, offsetEnabled: true), BufferAccess(32, "BufferAtomicAdd", 4, 4, vectorData: 5), EndProgram(40));
            var stage = MakeAtomicAddStage(presenter, first, out var module, program,
                userData: [(uint)first, (uint)(first >> 32), (uint)(3 * granule), 0, (uint)result, (uint)(result >> 32), 8, 0]);
            var cutter = new Cutter(presenter, record: work =>
            {
                inline++;
                if (work is AgcExports.GlobalBarrierWork) host.EmitGlobalBarrier();
                else translation.RunDeferred(work);
            });
            cutter.BindToPresenter();
            return (cutter, stage, module);
        });
        try
        {
            Assert.Equal((1, "partly mapped buffer range", 3u, arena ? 5u : 0u), Record());
            Assert.Equal((0, null, 6u, arena ? 10u : 0u), Record());
            // The render thread would bind the range in another way by now: without its last piece, or in an arena after all.
            Assert.Equal((9, null, 9u, arena ? 15u : 5u), Record(() => _ = arena ? (pieces = 1) != 0 : refused.Remove(first)));
        }
        finally
        {
            presenter.Run(cutter.Dispose);
            presenter.SetField("_commandThread", null!);
        }

        harness.Shutdown();
        fixture.Vulkan!.AssertNoValidationMessages();

        (int Inline, string? Reason, uint First, uint Last) Record(Action? change = null)
        {
            inline = 0;
            var reason = presenter.Run(() =>
            {
                cutter.Call(() => { });
                cutter.Add(DispatchOf(stage, module));
                for (var i = 0; i < 8; i++) cutter.Add(AgcExports.GlobalBarrierWork.Instance);
                cutter.Call(() => { });
                var (_, done, slice) = Assert.Single(cutter.Cut());
                Assert.True(done.Wait(TimeSpan.FromSeconds(10)));
                var segments = (System.Collections.IEnumerable)slice.GetType().GetField("Segments")!.GetValue(slice)!;
                var first = segments.Cast<object>().First();
                change?.Invoke();
                cutter.Run();
                harness.Scheduler.Finish();
                return (string?)first.GetType().GetField("SerialReason")!.GetValue(first);
            });
            cache.TrySynchronizeCpuRead(result, 8);
            return (inline, reason, BitConverter.ToUInt32(harness.Read(result, 4)), BitConverter.ToUInt32(harness.Read(result + 4, 4)));
        }
    }

    // Programs that load and store through addresses, each behind a store of the stream to the word it reads. A worker records them all the same: each begins
    // a segment, so that the store in front of it has landed when the join brings guest memory in, and the one behind it has not.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AProgramOfAWorkerFindsTheStoreInFrontOfItThroughAddresses(bool worker)
    {
        if (!GatePrerequisites.Ready(fixture.Vulkan, shaderInt64: true)) return;
        using var fatal = new FatalScope();
        using var presenter = new PresenterUnderTest(fixture.Vulkan!);
        presenter.LoadRenderingCommands();
        var (harness, cache) = (presenter.Harness, presenter.Harness.Cache);
        var word = harness.MapBacked(0x10000, ImageCacheTestSupport.ReadWrite);
        var host = (ICommandStreamHost)presenter.Instance;
        var translation = AgcExports.CreateCommandStreamTranslation(host.Memory, host);
        presenter.SetField("_translation", translation);
        var (inline, reasons) = (0, "");
        var previous = GuestGpuMemoryHook.Current;
        GuestGpuMemoryHook.Attach(harness.Gpu);
        try
        {
            presenter.Run(() =>
            {
                cache.ObtainBuffer(word, 0x8000, isWritten: false, allowStream: false);
                using var cutter = new Cutter(presenter, record: work =>
                {
                    inline++;
                    if (work is AgcExports.GlobalBarrierWork) host.EmitGlobalBarrier();
                    else translation.RunDeferred(work);
                });
                if (!worker) presenter.InvokeMethod("StopRenderWorkers");
                cutter.BindToPresenter();
                try
                {
                    // Adds the word to a sum. The first program that uses addresses runs on this thread.
                    var stage = MakeAtomicAddStage(presenter, word, out var module, Program(MoveVector(0, 0, 0), GlobalMemory(4, "GlobalLoadDword", 0, 0, 1, 1),
                        GlobalMemory(12, "GlobalAtomicAdd", 0, 0, 1, 1, offset: 0x100), EndProgram(20)));
                    translation.RunDeferred(DispatchOf(stage, module));
                    cutter.Call(() => { });
                    for (var value = 5u; value < 7; value++)
                    {
                        cutter.Write(word, BitConverter.GetBytes(value));
                        cutter.Add(DispatchOf(stage, module));
                    }

                    cutter.Write(word, BitConverter.GetBytes(9u));
                    for (var i = 0; i < 8; i++) cutter.Add(AgcExports.GlobalBarrierWork.Instance);
                    cutter.Call(() => { });
                    foreach (var slice in cutter.Cut())
                    {
                        Assert.True(slice.Done.Wait(TimeSpan.FromSeconds(10)));
                        foreach (var segment in (System.Collections.IEnumerable)slice.Slice.GetType().GetField("Segments")!.GetValue(slice.Slice)!)
                            reasons += segment.GetType().GetField("SerialReason")!.GetValue(segment) + ";";
                    }

                    cutter.Run();
                    cache.ProcessPendingFaultBuffer();
                    harness.Scheduler.Finish();
                }
                finally { presenter.SetField("_commandThread", null!); }
            });
            Assert.Equal((worker ? 0 : 10, worker ? ";;;" : ""), (inline, reasons));
            Assert.True(cache.TrySynchronizeCpuRead(word, 0x104));
            Assert.Equal(5u + 6u, BitConverter.ToUInt32(harness.Read(word + 0x100, 4)));
            Assert.Equal(9, harness.Read(word, 1)[0]);
        }
        finally { GuestGpuMemoryHook.Attach(previous); }

        harness.Shutdown();
        fixture.Vulkan!.AssertNoValidationMessages();
    }

    private sealed class HoledMemory(ICpuMemory memory, GuestSpan hole) : ICpuMemory
    {
        public bool CanRead(ulong address, ulong size) => memory.CanRead(address, size) && (address >= hole.End || address + size <= hole.Address);

        public bool TryRead(ulong address, Span<byte> bytes) => memory.TryRead(address, bytes);

        public bool TryWrite(ulong address, ReadOnlySpan<byte> bytes) => memory.TryWrite(address, bytes);
    }

    // Records one dispatch and the barriers behind it on a worker. Returns how many of them were left to the render thread.
    private static int RunInASlice(PresenterUnderTest presenter, ulong output, uint bytes, ComputeImageClear? clear)
    {
        var host = (ICommandStreamHost)presenter.Instance;
        var translation = AgcExports.CreateCommandStreamTranslation(host.Memory, host);
        presenter.SetField("_translation", translation);
        var inline = 0;
        using var cutter = new Cutter(presenter, record: work => { inline++; translation.RunDeferred(work); });
        cutter.BindToPresenter();
        try
        {
            cutter.Call(() => { });
            cutter.Add(Dispatch(presenter, output, bytes, clear));
            for (var i = 0; i < 8; i++) cutter.Add(AgcExports.GlobalBarrierWork.Instance);
            cutter.Call(() => { });
            Assert.True(Assert.Single(cutter.Cut()).Done.Wait(TimeSpan.FromSeconds(10)));
            cutter.Run();
            return inline;
        }
        finally { presenter.SetField("_commandThread", null!); }
    }

    private static AgcExports.DeferredWork Dispatch(PresenterUnderTest presenter, ulong output, uint bytes, ComputeImageClear? clear)
    {
        var stage = MakeAtomicAddStage(presenter, output, out var module, bytes: bytes);
        return DispatchOf(stage, module, clear);
    }

    internal static AgcExports.DeferredWork DispatchOf(ShaderStageResources stage, ShaderProgram module, ComputeImageClear? clear = null, long guestSyncs = 0) =>
        (AgcExports.DeferredWork)Activator.CreateInstance(typeof(AgcExports.CommandStreamTranslation).GetNestedType("ResolvedDispatchWork", BindingFlags.NonPublic)!,
            new ResolvedDispatch { Sequence = 1, GroupsX = 1, GroupsY = 1, GroupsZ = 1, HasStorageWrites = true, ImageClear = clear, GuestSyncs = guestSyncs,
                Program = new ComputeProgram { Program = module, Input = new ComputeInputInfo { Stage = stage, ThreadsX = 1, ThreadsY = 1, ThreadsZ = 1 } } })!;

    internal static ShaderStageResources MakeAtomicAddStage(PresenterUnderTest presenter, ulong output, out ShaderProgram program, Gen5ShaderProgram? decoded = null, uint bytes = sizeof(uint),
        uint[]? userData = null, ulong programId = 3)
    {
        decoded ??= Program(MoveVector(0, 4, 1), BufferAtomicAdd(8, 0), EndProgram(16));
        uint[] words = userData ?? [(uint)output, (uint)(output >> 32), bytes, 0];
        var plan = Extract(decoded, userDataCount: (uint)words.Length);
        var snapshot = new ResourceSnapshot();
        var specialization = new ResourceSpecialization();
        Assert.True(ResourceMaterializer.Materialize(plan, Inputs(words), ref snapshot, ref specialization));
        var resources = ResourceMaterializer.ApplyTo(plan, specialization);
        var layout = BindingLayout.Allocate(resources.Info,
            BindingLayout.CollectUserDataRegisters(decoded, 0, (uint)words.Length, plan.Graph.ExcludedUserDataRegisters),
            BindingLayout.UsesGlobalDataShare(decoded), ShaderCompileRequest.RequiresFlattenedTable(plan, resources),
            BindingLayout.ReadsShaderBase(decoded), 0, false,
            callArgumentCount: BindingLayout.CountCallArguments(decoded), callTargetCount: BindingLayout.CountCallTargets(decoded));
        var request = new ShaderCompileRequest(plan, resources, layout) { LocalSizeX = 1, LocalSizeY = 1, LocalSizeZ = 1 };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        var info = new ShaderProgramInfo
        {
            Stage = ShaderStageKind.Compute, Hash = Hash, Plan = plan, UserDataCount = (uint)words.Length, Resources = resources, Bindings = layout,
            UsesDeviceAddresses = resources.Info.UsesDeviceAddresses, WritesDeviceAddresses = resources.Info.WritesDeviceAddresses,
            DeviceAddressReadsBounded = plan.DeviceAddressReadsBounded,
            Buffers = resources.Info.Buffers.Select(buffer => new BufferResourceInfo(buffer.Read, buffer.Written,
                buffer.Atomic, buffer.Formatted, buffer.Scalar, buffer.MaxByteExtent)).ToArray(),
        };
        var pipelines = (IShaderPipelineHost)presenter.Instance;
        program = new ShaderProgram(programId, pipelines.CreateShaderModule(new VulkanCompiledGuestShader(shader.Spirv), ShaderStage.Compute, Hash, programId));
        return new ShaderStageResources(info, snapshot) { CallTargets = Gen5ShaderCallLinker.CallTargets(decoded) };
    }
}
