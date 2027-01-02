// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using SharpEmu.HLE;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Memory.GpuMemory;
using SharpEmu.Libs.VideoOut;
using SharpEmu.ShaderCompiler.Vulkan;
using Silk.NET.Vulkan;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.Scheduling;

[Collection(SchedulingStateCollection.Name)]
public sealed class PresenterSubmissionTests
{
    private const BindingFlags InstanceMembers = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private static readonly Type PresenterType = typeof(VulkanVideoPresenter).GetNestedType("Presenter", BindingFlags.NonPublic)!;
    private static readonly Type RecordingHostType = typeof(VulkanVideoPresenter).GetNestedType("RecordingHost", BindingFlags.NonPublic)!;

    [Theory]
    [InlineData(0x000u, false)]
    [InlineData(0x001u, false)]
    [InlineData(0x002u, false)]
    [InlineData(0x003u, false)]
    [InlineData(0x100u, true)]
    [InlineData(0x101u, false)]
    [InlineData(0x102u, true)]
    [InlineData(0x103u, false)]
    [InlineData(0x170u, true)]
    [InlineData(0x172u, true)]
    [InlineData(0x200u, false)]
    [InlineData(0xE00u, false)]
    [InlineData(0xF00u, true)]
    [InlineData(0xF01u, false)]
    [InlineData(0xFF000000u, false)]
    [InlineData(0xFF000102u, true)]
    public void OcclusionCounting_UsesCounterZeroEnableAndIncrementDisable(uint control, bool expected)
    {
        var presenter = RuntimeHelpers.GetUninitializedObject(PresenterType);
        var host = RuntimeHelpers.GetUninitializedObject(RecordingHostType);
        Set(host, "_presenter", presenter);
        var commands = new CommandStreamQueue((ICommandStreamHost)presenter);
        Set(presenter, "_commandStream", commands);

        foreach (var queueId in new[] { 0, 2 })
        {
            Set(presenter, "_occlusionQueueId", queueId);
            Set(host, "_occlusionCounting", !expected);
            commands.GetInterpreter(queueId).TypedRegisters.Context.DepthCountControl = control;
            commands.GetInterpreter(queueId == 0 ? 2 : 0).TypedRegisters.Context.DepthCountControl = expected ? 0u : 0x100u;

            Invoke(host, "SetOcclusionCounting", control);

            Assert.Equal(expected, (bool)Get(host, "_occlusionCounting"));
            Assert.False((bool)Get(host, "_renderingActive"));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OcclusionCounting_CreatesQueriesBeforeFirstReadAndReusesThem(bool supported)
    {
        var presenter = RuntimeHelpers.GetUninitializedObject(PresenterType);
        var host = RuntimeHelpers.GetUninitializedObject(RecordingHostType);
        Set(host, "_presenter", presenter);
        var commands = new CommandStreamQueue((ICommandStreamHost)presenter);
        Set(presenter, "_commandStream", commands);
        Set(presenter, "_supportsPreciseOcclusion", supported);
        var context = commands.GetInterpreter(0).TypedRegisters.Context;

        context.DepthCountControl = 0;
        Invoke(host, "SetOcclusionCounting", context.DepthCountControl);
        Assert.Null(Get(presenter, "_occlusionQueries"));
        context.DepthCountControl = 0x100;
        Invoke(host, "SetOcclusionCounting", context.DepthCountControl);
        var queries = Get(presenter, "_occlusionQueries");
        if (supported) Assert.NotNull(queries);
        else Assert.Null(queries);

        context.DepthCountControl = 0;
        Invoke(host, "SetOcclusionCounting", context.DepthCountControl);
        Assert.Same(queries, Get(presenter, "_occlusionQueries"));
        context.DepthCountControl = 0x100;
        Invoke(host, "SetOcclusionCounting", context.DepthCountControl);
        Assert.Same(queries, Get(presenter, "_occlusionQueries"));
    }

    [Theory]
    [InlineData(SpirvCapability.ClipDistance, false, "shaderClipDistance")]
    [InlineData(SpirvCapability.ClipDistance, true, "fragmentShaderBarycentric")]
    [InlineData(SpirvCapability.CullDistance, false, "shaderCullDistance")]
    [InlineData(SpirvCapability.CullDistance, true, "fragmentShaderBarycentric")]
    [InlineData(SpirvCapability.ShaderViewportIndex, false, "shaderOutputViewportIndex")]
    [InlineData(SpirvCapability.ShaderViewportIndex, true, "fragmentShaderBarycentric")]
    public void ShaderOutput_ChecksDeviceSupportBeforeModuleCreation(SpirvCapability capability, bool supported, string missingFeature)
    {
        var presenter = RuntimeHelpers.GetUninitializedObject(PresenterType);
        Set(presenter, "_supportsShaderClipDistance", supported);
        Set(presenter, "_supportsShaderCullDistance", supported);
        Set(presenter, "_supportsShaderViewportIndex", supported);
        // Capability declarations are sufficient for this check before the device call.
        uint[] words =
        {
            0x07230203, 0x00010500, 0, 1, 0,
            (2u << 16) | (uint)SpirvOp.Capability, (uint)capability,
            (2u << 16) | (uint)SpirvOp.Capability, (uint)SpirvCapability.FragmentBarycentricKhr,
        };
        var code = new byte[words.Length * sizeof(uint)];
        for (var index = 0; index < words.Length; index++)
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(code.AsSpan(index * sizeof(uint)), words[index]);

        var createModule = PresenterType.GetMethod("CreateShaderModule", InstanceMembers, null, new[] { typeof(byte[]) }, null)!;
        var wrapper = Assert.Throws<TargetInvocationException>(() => createModule.Invoke(presenter, new object[] { code }));
        var error = Assert.IsType<NotSupportedException>(wrapper.InnerException);
        Assert.Contains(missingFeature, error.Message);
    }

    [Fact]
    public void FlipCapacity_SuspendsAtTheBoundAndReopensAfterDequeue()
    {
        var queueField = typeof(VulkanVideoPresenter).GetField("_pendingGuestImagePresentations", BindingFlags.Static | BindingFlags.NonPublic)!;
        var queue = queueField.GetValue(null)!;
        var enqueue = queue.GetType().GetMethod("Enqueue")!;
        var dequeue = queue.GetType().GetMethod("Dequeue")!;
        var clear = queue.GetType().GetMethod("Clear")!;
        var presentation = Activator.CreateInstance(queue.GetType().GenericTypeArguments[0])!;
        var host = (ICommandStreamHost)RuntimeHelpers.GetUninitializedObject(PresenterType);
        var capacity = (int)typeof(VulkanVideoPresenter).GetField("MaxPendingGuestFlipVersions", BindingFlags.Static | BindingFlags.NonPublic)!.GetRawConstantValue()!;
        Assert.Empty((IEnumerable)queue);
        try
        {
            for (var index = 0; index < capacity; index++)
            {
                Assert.True(host.HasFlipSlot());
                enqueue.Invoke(queue, new[] { presentation });
            }
            Assert.False(host.HasFlipSlot());
            dequeue.Invoke(queue, null);
            Assert.True(host.HasFlipSlot());
        }
        finally
        {
            clear.Invoke(queue, null);
        }
    }

    [Fact]
    public void ClosedPortFrame_IsRemovedBeforeCheckingTheNextFramesGpuTick()
    {
        var context = new CpuContext(new FakeCpuMemory(0x10000, 0x1000), Generation.Gen5);
        var closedHandle = VideoOutExports.VideoOutOpen(context);
        var liveHandle = VideoOutExports.VideoOutOpen(context);
        Assert.True(closedHandle > 0);
        Assert.True(liveHandle > 0);
        Assert.Equal(0, VideoOutExports.TryReserveFlipRequest(closedHandle, -1, 0, 0, true, out var closedRequest));
        Assert.Equal(0, VideoOutExports.TryReserveFlipRequest(liveHandle, -1, 0, 0, true, out var liveRequest));
        const BindingFlags staticMembers = BindingFlags.Static | BindingFlags.NonPublic;
        var queue = typeof(VulkanVideoPresenter).GetField("_pendingGuestImagePresentations", staticMembers)!.GetValue(null)!;
        var presentationType = queue.GetType().GenericTypeArguments[0];
        var enqueue = queue.GetType().GetMethod("Enqueue")!;
        var clear = queue.GetType().GetMethod("Clear")!;
        var presenter = RuntimeHelpers.GetUninitializedObject(PresenterType);
        var commands = new CommandStreamQueue((ICommandStreamHost)presenter);
        Set(presenter, "_commandStream", commands);
        Assert.Empty((IEnumerable)queue);
        try
        {
            foreach (var requestId in new[] { closedRequest, liveRequest })
            {
                var frame = Activator.CreateInstance(presentationType)!;
                presentationType.GetProperty("Sequence")!.SetValue(frame, requestId == closedRequest ? 1L : 2L);
                presentationType.GetProperty("FlipRequestId")!.SetValue(frame, requestId);
                presentationType.GetProperty("RequiredTick")!.SetValue(frame, ulong.MaxValue);
                enqueue.Invoke(queue, new[] { frame });
            }
            context[CpuRegister.Rdi] = (ulong)closedHandle;
            VideoOutExports.VideoOutClose(context);
            Assert.True((bool)PresenterType.GetMethod("HasReadyPresentationLocked", InstanceMembers)!.Invoke(presenter, null)!);
            var take = PresenterType.GetMethod("TryTakePresentation", InstanceMembers)!;
            Assert.False((bool)take.Invoke(presenter, new object?[] { null })!);
            var remaining = Assert.Single(((IEnumerable)queue).Cast<object>());
            Assert.Equal(liveRequest, presentationType.GetProperty("FlipRequestId")!.GetValue(remaining));
            Assert.True(VideoOutExports.IsFlipPresentationPending(liveRequest));
            Assert.False((bool)PresenterType.GetMethod("HasReadyPresentationLocked", InstanceMembers)!.Invoke(presenter, null)!);
            Assert.Equal(1L, (long)commands.BlockedRetries);
        }
        finally
        {
            clear.Invoke(queue, null);
            context[CpuRegister.Rdi] = (ulong)closedHandle;
            VideoOutExports.VideoOutClose(context);
            context[CpuRegister.Rdi] = (ulong)liveHandle;
            VideoOutExports.VideoOutClose(context);
        }
    }

    [Fact]
    public void AcquireTimeout_DiscardsTheTakenOlderFlipAndReopensItsBuffer()
    {
        var context = new CpuContext(new FakeCpuMemory(0x10000, 0x1000), Generation.Gen5);
        var handle = VideoOutExports.VideoOutOpen(context);
        Assert.True(handle > 0);
        const BindingFlags staticMembers = BindingFlags.Static | BindingFlags.NonPublic;
        var queue = typeof(VulkanVideoPresenter).GetField("_pendingGuestImagePresentations", staticMembers)!.GetValue(null)!;
        var presentationType = queue.GetType().GenericTypeArguments[0];
        var enqueue = queue.GetType().GetMethod("Enqueue")!;
        var clear = queue.GetType().GetMethod("Clear")!;
        var presenter = RuntimeHelpers.GetUninitializedObject(PresenterType);
        var commands = new CommandStreamQueue((ICommandStreamHost)presenter);
        Set(presenter, "_commandStream", commands);
        Assert.Empty((IEnumerable)queue);
        try
        {
            // Register display buffers 0 and 1 without starting a native presenter.
            var ports = (IDictionary)typeof(VideoOutExports).GetField("_ports", staticMembers)!.GetValue(null)!;
            var port = ports[handle]!;
            var slots = (Array)port.GetType().GetProperty("BufferSlots")!.GetValue(port)!;
            foreach (var index in new[] { 0, 1 })
            {
                var slot = slots.GetValue(index)!;
                slot.GetType().GetProperty("GroupIndex")!.SetValue(slot, 0);
            }

            // An older flip on buffer 0 and a newer one on buffer 1, neither paced by the display clock.
            Assert.Equal(0, VideoOutExports.TryReserveFlipRequest(handle, 0, 0, 0, false, out var olderRequest));
            Assert.Equal(0, VideoOutExports.TryReserveFlipRequest(handle, 1, 0, 0, false, out var newerRequest));
            foreach (var (sequence, requestId) in new[] { (1L, olderRequest), (2L, newerRequest) })
            {
                var frame = Activator.CreateInstance(presentationType)!;
                presentationType.GetProperty("Sequence")!.SetValue(frame, sequence);
                presentationType.GetProperty("FlipRequestId")!.SetValue(frame, requestId);
                enqueue.Invoke(queue, new[] { frame });
            }

            // The render loop takes the older frame, then gets no swapchain image within the acquire timeout.
            var take = PresenterType.GetMethod("TryTakePresentation", InstanceMembers)!;
            var arguments = new object?[] { null };
            Assert.True((bool)take.Invoke(presenter, arguments)!);
            var taken = arguments[0]!;
            Assert.Equal(olderRequest, presentationType.GetProperty("FlipRequestId")!.GetValue(taken));
            Assert.False(VideoOutExports.IsFlipDone(handle, 0));
            var retries = (long)commands.BlockedRetries;

            Invoke(presenter, "DropPresentationAfterAcquireTimeout", taken, 0, false, null);

            Assert.Equal(VideoOutExports.FlipOutcome.Discarded, VideoOutExports.GetFlipOutcomeForTests(olderRequest));
            Assert.True(VideoOutExports.IsFlipDone(handle, 0));
            Assert.Equal(retries + 1, (long)commands.BlockedRetries);

            // Only the taken frame is dropped: the newer flip still waits for the presenter.
            Assert.Equal(VideoOutExports.FlipOutcome.Pending, VideoOutExports.GetFlipOutcomeForTests(newerRequest));
            Assert.False(VideoOutExports.IsFlipDone(handle, 1));
            var remaining = Assert.Single(((IEnumerable)queue).Cast<object>());
            Assert.Equal(newerRequest, presentationType.GetProperty("FlipRequestId")!.GetValue(remaining));
        }
        finally
        {
            clear.Invoke(queue, null);
            context[CpuRegister.Rdi] = (ulong)handle;
            VideoOutExports.VideoOutClose(context);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CapturedCpuFlip_HoldsTheNextFlipUntilItsTickEndsOrTheWaitFails(bool failWait)
    {
        var presenter = RuntimeHelpers.GetUninitializedObject(PresenterType);
        var device = new FakeTickDevice();
        using var scheduler = SchedulingTestSupport.NewActiveScheduler(device);
        Set(presenter, "_scheduler", scheduler);
        try
        {
            Invoke(presenter, "WaitForCapturedCpuFlip");
            var tick = scheduler.Flush();
            Set(presenter, "_cpuFlipTick", tick);
            device.FailWait = failWait;
            var wait = Task.Run(() => Invoke(presenter, "WaitForCapturedCpuFlip"));
            Assert.Equal(failWait, await SchedulingTestSupport.CompletesWithin(wait, failWait ? 5000 : 50));
            device.Complete(tick);
            await wait.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            device.FailWait = false;
            device.CompleteOnSubmit = true;
            device.Complete(ulong.MaxValue);
        }
    }

    [Fact]
    public void DroppedPicture_IsReusedOnlyAfterTheSubmissionThatWritesIt()
    {
        var presenter = RuntimeHelpers.GetUninitializedObject(PresenterType);
        foreach (var name in new[] { "_deferredGuestImageVersionDestroys", "_flipSnapshotPool" })
        {
            var field = PresenterType.GetField(name, InstanceMembers)!;
            field.SetValue(presenter, Activator.CreateInstance(field.FieldType));
        }

        Set(presenter, "_flipSnapshotPoolGate", new object());
        Set(presenter, "_flipSnapshotPoolOpen", true);
        var picture = NewNested("GuestImageResource");
        Set(picture, "Image", new Image(1));
        Set(picture, "Memory", new DeviceMemory(1));
        var slots = Array.CreateInstance(picture.GetType(), 1);
        slots.SetValue(picture, 0);
        Set(presenter, "_frameGuestImageVersions", slots);
        Set(presenter, "_submitTimeline", 7UL);
        Set(presenter, "_completedTimeline", 6UL);

        Invoke(presenter, "ReleaseUnsubmittedPresentationResources", 0, true, picture);
        Invoke(presenter, "ProcessDeferredTextureDestroys");
        Assert.Null(slots.GetValue(0));
        Assert.Equal(0, (int)Get(presenter, "_pooledFlipSnapshots"));

        Set(presenter, "_completedTimeline", 7UL);
        Invoke(presenter, "ProcessDeferredTextureDestroys");
        Assert.Equal(1, (int)Get(presenter, "_pooledFlipSnapshots"));
    }

    [Fact]
    public void ImageUploadProfile_AddsBytesAndSeparatesPreparationCosts()
    {
        var statistics = new RenderPhaseProfile.ImageUploadStatistics();
        statistics.Add(256, 10, 20, 30);
        statistics.Add(512, 40, 50, 60);
        Assert.Equal(2, statistics.Count);
        Assert.Equal(768UL, statistics.SourceBytes);
        Assert.Equal(50, statistics.WatchTicks);
        Assert.Equal(70, statistics.SourceTicks);
        Assert.Equal(90, statistics.RecordTicks);
    }

    [Fact]
    public void ImageUploadProfile_BoundsDetailsPreservesOverflowAndResets()
    {
        var report = typeof(RenderPhaseProfile).GetMethod("ReportImageUploads", BindingFlags.Static | BindingFlags.NonPublic)!;
        var previousError = Console.Error;
        using var output = new StringWriter();
        try
        {
            Console.SetError(output);
            report.Invoke(null, null);
            output.GetStringBuilder().Clear();
            using (RenderPhaseProfile.Measure(RenderPhaseProfile.Phase.Draw))
            {
                for (var index = 0; index < 260; index++)
                {
                    var description = SharpEmu.Libs.Gpu.Images.ImageDescription.Create();
                    description.Data = new GuestSpan((ulong)(index + 1) * 4096, 256);
                    RenderPhaseProfile.RecordImageUpload(description, "cpu-dirty", 1, 2, 3,
                        "before-clear", description.Data.Address, 256);
                }
            }

            report.Invoke(null, null);
            if (RenderPhaseProfile.Enabled)
            {
                Assert.Equal(9, output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries).Length);
                Assert.Contains("other=1 uploads=252 source_bytes=64512", output.ToString());
                Assert.Contains("path=before-clear", output.ToString());
                Assert.Contains("write_bytes=256", output.ToString());
            }
            else
            {
                Assert.Empty(output.ToString());
            }

            output.GetStringBuilder().Clear();
            report.Invoke(null, null);
            Assert.Empty(output.ToString());
        }
        finally
        {
            report.Invoke(null, null);
            Console.SetError(previousError);
        }
    }

    [Fact]
    public async Task SubmissionCompletion_WakesForTheSubmittedTickBeforeFutureCallbacks()
    {
        var device = new FakeTickDevice();
        var firstCompletion = new TaskCompletionSource<ulong>(TaskCreationOptions.RunContinuationsAsynchronously);
        var futureCallback = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var scheduler = new SubmissionScheduler(device, new RecordingRenderingState(),
            completed: tick => firstCompletion.TrySetResult(tick));
        scheduler.Begin(new SubmissionContext { QueueName = "test.queue" });
        try
        {
            Assert.Equal(1UL, scheduler.Flush());
            scheduler.QueuePriorityCompletionAction(() => futureCallback.TrySetResult());
            Assert.False(firstCompletion.Task.IsCompleted);
            device.Complete(1);
            Assert.Equal(1UL, await firstCompletion.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.False(futureCallback.Task.IsCompleted);
            Assert.Equal(2UL, scheduler.CurrentTick);
            scheduler.Flush();
            device.Complete(2);
            await futureCallback.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            device.CompleteOnSubmit = true;
            device.Complete(ulong.MaxValue);
        }
    }

    [Fact]
    public void SubmissionCompletion_AlreadyFinishedTicksAreNotLost()
    {
        var device = new FakeTickDevice { CompleteOnSubmit = true };
        var completedTicks = new System.Collections.Concurrent.ConcurrentQueue<ulong>();
        using var scheduler = new SubmissionScheduler(device, new RecordingRenderingState(),
            completed: completedTicks.Enqueue);
        scheduler.Begin(new SubmissionContext { QueueName = "test.queue" });
        scheduler.Flush();
        scheduler.Flush();
        scheduler.WaitForAllPriorityOperations();
        Assert.Equal(new ulong[] { 1, 2 }, completedTicks.ToArray());
        scheduler.Shutdown();
        Assert.Equal(new ulong[] { 1, 2, 3 }, completedTicks.ToArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SubmissionCompletion_WakesThePresenterWithoutLosingEarlyCompletion(bool completeBeforeWait)
    {
        const BindingFlags staticMembers = BindingFlags.Static | BindingFlags.NonPublic;
        var gate = typeof(VulkanVideoPresenter).GetField("_gate", staticMembers)!.GetValue(null)!;
        var wake = PresenterType.GetMethod("WakeRenderThread", staticMembers)!.CreateDelegate<Action>();
        var device = new FakeTickDevice();
        using var scheduler = new SubmissionScheduler(device, new RecordingRenderingState(), completed: _ => wake());
        scheduler.Begin(new SubmissionContext { QueueName = "test.queue" });
        scheduler.Flush();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? waiter = null;
        try
        {
            if (completeBeforeWait)
            {
                device.Complete(1);
                scheduler.WaitForAllPriorityOperations();
            }

            waiter = Task.Run(() =>
            {
                lock (gate)
                {
                    entered.SetResult();
                    while (scheduler.Timeline.CompletedTick < 1)
                    {
                        Assert.True(Monitor.Wait(gate, TimeSpan.FromSeconds(5)), "Completion did not wake the presenter.");
                    }
                }
            });
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            device.Complete(1);
            await waiter.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            device.CompleteOnSubmit = true;
            device.Complete(ulong.MaxValue);
            wake();
            if (waiter is not null)
            {
                await waiter.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
    }

    [Fact]
    public void RenderProfile_DetailRequiresAnActiveScopeAndRestoresItsParent()
    {
        const BindingFlags staticMembers = BindingFlags.Static | BindingFlags.NonPublic;
        var profile = typeof(RenderPhaseProfile);
        var entries = (long[])profile.GetField("_entries", staticMembers)!.GetValue(null)!;
        var depth = profile.GetField("_scopeDepth", staticMembers)!;
        var current = profile.GetField("_current", staticMembers)!;
        var initialEntries = entries[(int)RenderPhaseProfile.Phase.ImageLookup];
        Assert.Equal(0, (int)depth.GetValue(null)!);

        using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.ImageLookup)) { }
        Assert.Equal(initialEntries, entries[(int)RenderPhaseProfile.Phase.ImageLookup]);

        using (RenderPhaseProfile.Measure(RenderPhaseProfile.Phase.Draw))
        {
            try
            {
                using var detail = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.ImageLookup);
                if (RenderPhaseProfile.Enabled)
                {
                    Assert.Equal(2, (int)depth.GetValue(null)!);
                    Assert.Equal(RenderPhaseProfile.Phase.ImageLookup, current.GetValue(null));
                }

                throw new InvalidOperationException("Test scope cleanup.");
            }
            catch (InvalidOperationException)
            {
                if (RenderPhaseProfile.Enabled)
                {
                    Assert.Equal(1, (int)depth.GetValue(null)!);
                    Assert.Equal(RenderPhaseProfile.Phase.Draw, current.GetValue(null));
                }
            }
        }

        Assert.Equal(0, (int)depth.GetValue(null)!);
        Assert.Equal(initialEntries + (RenderPhaseProfile.Enabled ? 1 : 0),
            entries[(int)RenderPhaseProfile.Phase.ImageLookup]);
    }

    [Fact]
    public void RenderProfile_DetailScopesRestoreTheRenderPhase()
    {
        const BindingFlags staticMembers = BindingFlags.Static | BindingFlags.NonPublic;
        var profile = typeof(RenderPhaseProfile);
        var entries = (long[])profile.GetField("_entries", staticMembers)!.GetValue(null)!;
        var depth = profile.GetField("_scopeDepth", staticMembers)!;
        var current = profile.GetField("_current", staticMembers)!;
        var phases = new[]
        {
            RenderPhaseProfile.Phase.WindowEvents,
            RenderPhaseProfile.Phase.CursorUpdate,
            RenderPhaseProfile.Phase.GamepadPoll,
            RenderPhaseProfile.Phase.WindowState,
            RenderPhaseProfile.Phase.WindowDelay,
            RenderPhaseProfile.Phase.QueueContext,
            RenderPhaseProfile.Phase.PresentationPreparation,
            RenderPhaseProfile.Phase.CommandMemorySync,
            RenderPhaseProfile.Phase.CommandMemoryRead,
            RenderPhaseProfile.Phase.CommandGpuWait,
            RenderPhaseProfile.Phase.CommandMemoryTransfer,
            RenderPhaseProfile.Phase.CommandEndOfPipe,
            RenderPhaseProfile.Phase.CommandDrawTranslation,
            RenderPhaseProfile.Phase.CommandDispatchTranslation,
            RenderPhaseProfile.Phase.CommandDrawStateCreation,
            RenderPhaseProfile.Phase.GpuCompletionWait,
            RenderPhaseProfile.Phase.SubmissionCapacity,
            RenderPhaseProfile.Phase.CompletedSubmissionCleanup,
            RenderPhaseProfile.Phase.MovieFramePolling,
        };
        var initialEntries = phases.Select(phase => entries[(int)phase]).ToArray();
        Assert.Equal(0, (int)depth.GetValue(null)!);

        using (RenderPhaseProfile.Measure(RenderPhaseProfile.Phase.WindowLoop))
        {
            foreach (var phase in phases)
            {
                using (RenderPhaseProfile.MeasureDetail(phase))
                {
                    using (RenderPhaseProfile.Measure(RenderPhaseProfile.Phase.Unattributed)) { }
                    if (RenderPhaseProfile.Enabled)
                    {
                        Assert.Equal(phase, current.GetValue(null));
                        Assert.Equal(2, (int)depth.GetValue(null)!);
                    }
                }
                if (RenderPhaseProfile.Enabled)
                {
                    Assert.Equal(RenderPhaseProfile.Phase.WindowLoop, current.GetValue(null));
                }
            }
        }

        Assert.Equal(0, (int)depth.GetValue(null)!);
        for (var index = 0; index < phases.Length; index++)
        {
            Assert.Equal(initialEntries[index] + (RenderPhaseProfile.Enabled ? 1 : 0),
                entries[(int)phases[index]]);
        }
    }

    [Fact]
    public void RenderProfile_CommandReadsCountOnlyInsideRenderScopes()
    {
        const BindingFlags staticMembers = BindingFlags.Static | BindingFlags.NonPublic;
        var profile = typeof(RenderPhaseProfile);
        var calls = (long[])profile.GetField("_commandReadCalls", staticMembers)!.GetValue(null)!;
        var bytes = (long[])profile.GetField("_commandReadBytes", staticMembers)!.GetValue(null)!;
        var category = RenderPhaseProfile.CommandReadKind.RegisterTable;
        var index = (int)category;
        var initialCalls = calls[index];
        var initialBytes = bytes[index];
        try
        {
            RenderPhaseProfile.RecordCommandRead(category, 4);
            Assert.Equal(initialCalls, calls[index]);
            Assert.Equal(initialBytes, bytes[index]);
            using (RenderPhaseProfile.Measure(RenderPhaseProfile.Phase.CommandStream))
            {
                RenderPhaseProfile.RecordCommandRead(category, 4);
                RenderPhaseProfile.RecordCommandRead(category, 8);
            }
            Assert.Equal(initialCalls + (RenderPhaseProfile.Enabled ? 2 : 0), calls[index]);
            Assert.Equal(initialBytes + (RenderPhaseProfile.Enabled ? 12 : 0), bytes[index]);
        }
        finally
        {
            calls[index] = initialCalls;
            bytes[index] = initialBytes;
        }
    }

    [Fact]
    public void RenderProfile_SequentialPhasesRestoreTheParentAfterAnException()
    {
        const BindingFlags staticMembers = BindingFlags.Static | BindingFlags.NonPublic;
        var profile = typeof(RenderPhaseProfile);
        var current = profile.GetField("_current", staticMembers)!;
        var depth = profile.GetField("_scopeDepth", staticMembers)!;
        using (RenderPhaseProfile.Measure(RenderPhaseProfile.Phase.CommandDrawTranslation))
        {
            Assert.Throws<InvalidOperationException>((Action)(() =>
            {
                using var creation = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.CommandDrawStateCreation);
                creation.SwitchPhase(RenderPhaseProfile.Phase.DrawVertexShaderSetup);
                using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.DrawVertexEvaluation)) { }
                if (RenderPhaseProfile.Enabled)
                {
                    Assert.Equal(RenderPhaseProfile.Phase.DrawVertexShaderSetup, current.GetValue(null));
                }
                creation.SwitchPhase(RenderPhaseProfile.Phase.DrawBindingAssembly);
                if (RenderPhaseProfile.Enabled)
                {
                    Assert.Equal(RenderPhaseProfile.Phase.DrawBindingAssembly, current.GetValue(null));
                    Assert.Equal(2, (int)depth.GetValue(null)!);
                }
                throw new InvalidOperationException();
            }));
            if (RenderPhaseProfile.Enabled)
            {
                Assert.Equal(RenderPhaseProfile.Phase.CommandDrawTranslation, current.GetValue(null));
                Assert.Equal(1, (int)depth.GetValue(null)!);
            }
        }
        Assert.Equal(0, (int)depth.GetValue(null)!);
    }

    [Theory]
    [InlineData("unmap")]
    [InlineData("shutdown")]
    [InlineData("wait")]
    [InlineData("flush")]
    [InlineData("slice")]
    public void EverySubmissionRoutePublishesAndRetiresTheExactBatch(string route)
    {
        // Use the presenter bookkeeping without creating a window or Vulkan resources.
        var presenter = RuntimeHelpers.GetUninitializedObject(PresenterType);
        Set(presenter, "_commandStream", new CommandStreamQueue((ICommandStreamHost)presenter));
        foreach (var name in new[]
        {
            "_batchResources", "_batchRetireBuffers",
            "_pendingGuestSubmissions",
            "_deferredGuestImageVersionDestroys",
        })
        {
            var field = PresenterType.GetField(name, InstanceMembers)!;
            field.SetValue(presenter, Activator.CreateInstance(field.FieldType, nonPublic: true));
        }

        Set(presenter, "_batchOpen", true);
        Set(presenter, "_activeGuestQueue", new VulkanGuestQueueIdentity("test.queue", 7));

        var resources = NewNested("SubmissionUploadResources");
        ((IList)Get(presenter, "_batchResources")).Add(resources);

        var device = new FakeTickDevice { CompleteOnSubmit = route != "flush" };
        using var scheduler = new SubmissionScheduler(
            device,
            (IRenderingState)presenter,
            PresenterType.GetMethod("PrepareGuestSubmission", InstanceMembers)!.CreateDelegate<Action<SubmitBundle>>(presenter),
            PresenterType.GetMethod("CompleteGuestSubmission", InstanceMembers)!.CreateDelegate<Action<ulong>>(presenter));
        Set(presenter, "_scheduler", scheduler);
        scheduler.Begin(new SubmissionContext { QueueName = "test.queue", SubmissionId = 7 });

        switch (route)
        {
            case "unmap":
                using (var memory = new GuestGpuMemory(new RecordingAddressSpace()))
                {
                    memory.Register(0x10000, 0x1000, GuestPageProtection.Read | GuestPageProtection.Write);
                    memory.AttachGpuQueue(null, scheduler);
                    memory.Unregister(0x10000, 0x1000);
                    Assert.False(memory.Covers(0x10000, 0x1000));
                }
                break;
            case "shutdown": scheduler.Shutdown(); break;
            case "wait": scheduler.Wait(scheduler.CurrentTick); break;
            case "flush": Invoke(presenter, "FlushBatchedGuestCommands"); break;
            case "slice":
                ((ICommandStreamHost)presenter).FlushSlice();
                Assert.Empty(device.Submits);
                scheduler.Wait(1);
                break;
        }

        Assert.Equal(1UL, Assert.Single(device.Submits).Tick);
        Assert.Equal(1, device.Submits[0].Signals);
        Assert.False((bool)Get(presenter, "_batchOpen"));
        Assert.Empty((IEnumerable)Get(presenter, "_batchResources"));
        Assert.Equal(1UL, Get(presenter, "_submitTimeline"));
        var pending = Assert.Single(((IEnumerable)Get(presenter, "_pendingGuestSubmissions")).Cast<object>());
        Assert.Equal(1UL, pending.GetType().GetProperty("Tick")!.GetValue(pending));
        Assert.Same(resources, Assert.Single(((IEnumerable)pending.GetType().GetProperty("Resources")!.GetValue(pending)!).Cast<object>()));

        if (route == "flush")
        {
            Invoke(presenter, "CollectCompletedGuestSubmissions", false);
            Assert.Single(((IEnumerable)Get(presenter, "_pendingGuestSubmissions")).Cast<object>());
            device.Complete(1);
            device.CompleteOnSubmit = true;
        }

        Invoke(presenter, "CollectCompletedGuestSubmissions", false);
        Assert.Empty((IEnumerable)Get(presenter, "_pendingGuestSubmissions"));
        Assert.Equal(1UL, Get(presenter, "_completedTimeline"));

        if (route != "shutdown")
        {
            scheduler.Finish();
            Assert.Equal(2UL, Get(presenter, "_submitTimeline"));
            Assert.Equal(1, device.Submits[1].Signals);
            Assert.Empty((IEnumerable)Get(presenter, "_pendingGuestSubmissions"));
            Invoke(presenter, "CollectCompletedGuestSubmissions", false);
            Assert.Equal(2UL, Get(presenter, "_completedTimeline"));
        }
    }

    [Fact]
    public void RetirementPacketsStayWithinTheirSubmissionCapacityAndOwner()
    {
        var type = NewNested("SubmissionUploadResources").GetType();
        var batch = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(type))!;
        var begin = type.GetMethod("BeginPacket")!;
        object Next(int count, bool pack = true, bool worker = false) =>
            begin.Invoke(null, [batch, null, "draw", count, pack, worker])!;
        var first = Next(0);
        Assert.Same(first, Next(60));
        Set(first, "TextureCount", 60);
        Assert.Same(first, Next(4));
        Assert.NotSame(first, Next(5));
        Assert.NotSame(batch[1], Next(0, worker: true));
        var standalone = Next(0, pack: false);
        Assert.NotSame(standalone, Next(0));
    }

    // Only a staging buffer must outlive the draw's preparation. A stage memo reuses its bindings for later draws, on a
    // worker too: a packet that held them would reset them under it.
    [Fact]
    public void ARetirementPacketHoldsOnlyTheBindingsWithStagingBuffers()
    {
        var type = NewNested("SubmissionUploadResources").GetType();
        var batch = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(type))!;
        var packet = type.GetMethod("BeginPacket")!.Invoke(null, [batch, null, "draw", 1, true, false])!;
        object Texture(string? field = null, object? value = null)
        {
            var texture = NewNested("TextureResource");
            if (field is not null) Set(texture, field, value!);
            return texture;
        }

        var pooled = Texture("Pooled", true);
        var movie = Texture("StagingBuffer", new Silk.NET.Vulkan.Buffer(7));
        var memoized = Texture("Preparation", NewNested("StagePreparationMemo"));
        var bindings = Array.CreateInstance(pooled.GetType(), 3);
        bindings.SetValue(memoized, 0);
        bindings.SetValue(pooled, 1);
        bindings.SetValue(movie, 2);
        packet.GetType().GetMethod("Retire")!.Invoke(packet, [bindings]);
        Assert.Equal(1, Get(packet, "TextureCount"));
        Assert.Same(movie, ((Array)Get(packet, "Textures")).GetValue(0));
    }

    [Fact]
    public void CollectingCompletedSubmissionsReadsTheTimelineOnce()
    {
        var presenter = RuntimeHelpers.GetUninitializedObject(PresenterType);
        Set(presenter, "_commandStream", new CommandStreamQueue((ICommandStreamHost)presenter));
        foreach (var name in new[]
        {
            "_batchResources", "_batchRetireBuffers",
            "_pendingGuestSubmissions",
            "_deferredGuestImageVersionDestroys",
        })
        {
            var field = PresenterType.GetField(name, InstanceMembers)!;
            field.SetValue(presenter, Activator.CreateInstance(field.FieldType, nonPublic: true));
        }

        Set(presenter, "_batchOpen", true);
        Set(presenter, "_activeGuestQueue", new VulkanGuestQueueIdentity("test.queue", 7));
        ((IList)Get(presenter, "_batchResources")).Add(NewNested("SubmissionUploadResources"));

        var device = new FakeTickDevice();
        using var scheduler = new SubmissionScheduler(
            device,
            (IRenderingState)presenter,
            PresenterType.GetMethod("PrepareGuestSubmission", InstanceMembers)!.CreateDelegate<Action<SubmitBundle>>(presenter),
            PresenterType.GetMethod("CompleteGuestSubmission", InstanceMembers)!.CreateDelegate<Action<ulong>>(presenter));
        Set(presenter, "_scheduler", scheduler);
        scheduler.Begin(new SubmissionContext { QueueName = "test.queue", SubmissionId = 7 });
        Invoke(presenter, "FlushBatchedGuestCommands");

        var reads = TimelineReads(device);
        Invoke(presenter, "CollectCompletedGuestSubmissions", false);
        Assert.Equal(reads + 1, TimelineReads(device));
        Assert.Single(((IEnumerable)Get(presenter, "_pendingGuestSubmissions")).Cast<object>());

        device.Complete(1);
        device.CompleteOnSubmit = true;
        reads = TimelineReads(device);
        Invoke(presenter, "CollectCompletedGuestSubmissions", false);
        Assert.Equal(reads + 1, TimelineReads(device));
        Assert.Empty((IEnumerable)Get(presenter, "_pendingGuestSubmissions"));
        Assert.Equal(1UL, Get(presenter, "_completedTimeline"));
    }

    private static int TimelineReads(FakeTickDevice device) => device.Log.Count(entry => entry == "read");

    private static object NewNested(string name) =>
        Activator.CreateInstance(typeof(VulkanVideoPresenter).GetNestedType(name, BindingFlags.NonPublic)!, nonPublic: true)!;

    private static object Get(object target, string name) => target.GetType().GetField(name, InstanceMembers)!.GetValue(target)!;

    private static void Set(object target, string name, object value) => target.GetType().GetField(name, InstanceMembers)!.SetValue(target, value);

    private static void Invoke(object target, string name, params object?[] args) =>
        target.GetType().GetMethod(name, InstanceMembers)!.Invoke(target, args);
}
