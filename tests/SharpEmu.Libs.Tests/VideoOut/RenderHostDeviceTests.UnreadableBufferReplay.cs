// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Reflection;
using SharpEmu.HLE;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Agc;
using SharpEmu.Libs.Ampr;
using SharpEmu.Libs.Gpu;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Gpu.Vulkan;
using SharpEmu.Libs.Kernel;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;

namespace SharpEmu.Libs.Tests.VideoOut;

public sealed unsafe partial class RenderHostDeviceTests
{
    // Equal dispatches add one to a word in a PRT page. Those before the map bind the unmapped page as a null buffer; the
    // page is mapped before the last one, which must write it. A map into memory no cache buffer owned leaves the buffer
    // owners unchanged, so a replay of the earlier descriptors would drop the last write. With three dispatches before the
    // map, the third reuses the stage memo the second captured.
    [Theory]
    [InlineData(true, false, 1)]
    [InlineData(false, false, 1)]
    [InlineData(true, true, 1)]
    [InlineData(false, true, 1)]
    [InlineData(true, false, 3)]
    [InlineData(true, true, 3)]
    public void ADispatchAfterANullBindingWritesThePageOnceItIsMapped(bool keepRecorder, bool ammRange, int nullDispatches)
    {
        if (!Ready()) return;
        using var fatal = new FatalScope();
        using var p = new PresenterUnderTest(_vulkan!);
        p.SetField("_minStorageBufferOffsetAlignment", 256UL);
        p.LoadRenderingCommands();
        var h = p.Harness;
        var size = h.Granularity;
        var baseAddress = ammRange ? 0x80_0100_0000UL : 0x2_0100_0000UL;
        Assert.True(h.Memory.TryHoldRangeAtOrAbove(baseAddress, size, size, out var address));
        var reserved = typeof(AmprExports).GetField("_ammAreaReserved", BindingFlags.NonPublic | BindingFlags.Static)!;
        var oldReserved = (bool)reserved.GetValue(null)!;
        if (ammRange) reserved.SetValue(null, true);
        Assert.Equal(ammRange, AmprExports.ContainsAmmRange(address, size));
        Assert.False(h.Memory.CanRead(address, 1));
        var apertures = ((ulong Base, ulong Size)[])typeof(KernelRuntimeCompatExports)
            .GetField("_prtApertures", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        var oldAperture = apertures[2];
        if (!ammRange) apertures[2] = (address, size);
        Assert.True(KernelRuntimeCompatExports.ContainsPrtRange(address, 1));
        Assert.Null(GuestGpuMemoryHook.Current);
        GuestGpuMemoryHook.Attach(h.Gpu);
        h.Cache.GpuMemory = h.Gpu;
        try
        {
            var written = p.Run(() =>
            {
                var stage = ShortSliceTests.MakeAtomicAddStage(p, address, out var module);
                var info = new ComputeProgram { Program = module, Input = new ComputeInputInfo
                    { Stage = stage, ThreadsX = 1, ThreadsY = 1, ThreadsZ = 1 } };
                var provider = new FixedProgramProvider((IShaderPipelineHost)p.Instance, 0) { Compute = info, ComputeThroughPresenter = true };
                RenderRecorder Recorder() => new(p.RenderHost, provider, true);
                var recorder = Recorder();
                ResolvedDispatch Dispatch() => new() { Program = info, GroupsX = 1, GroupsY = 1, GroupsZ = 1, HasStorageWrites = true };
                var inline = new Queue<Action>();
                var host = (ICommandStreamHost)p.Instance;
                p.SetField("_translation", AgcExports.CreateCommandStreamTranslation(host.Memory, host));
                using var cutter = new ShortSliceTests.Cutter(p, record: _ => inline.Dequeue()());
                var deferred = typeof(AgcExports.CommandStreamTranslation).GetNestedType("ResolvedDispatchWork", BindingFlags.NonPublic)!;
                void Add(Action action)
                {
                    inline.Enqueue(action);
                    cutter.Add((AgcExports.DeferredWork)Activator.CreateInstance(deferred, Dispatch())!);
                }

                cutter.BindToPresenter();
                try
                {
                    long version = h.Gpu.SpanVersion, owners = h.Cache.OwnerGeneration;
                    var observations = p.GetField<long>("<Observations>k__BackingField");
                    var sealedNull = true;
                    var type = PresenterUnderTest.RecordingHostType;
                    var members = PresenterUnderTest.InstanceMembers;
                    for (var index = 1; index < nullDispatches; index++)
                    {
                        Add(() => recorder.Record(Dispatch()));
                    }

                    Add(() =>
                    {
                        recorder.Record(Dispatch());
                        sealedNull = (bool)type.GetField("_dispatchSealed", members)!.GetValue(p.Recording)!;
                        // The guest maps the page; the change waits for the render thread, which runs it before the next item.
                        Task.Run(() => h.Worker.Relay.Post(() =>
                        {
                            Assert.True(h.Memory.TryMapBacked(address, size, 2 * size, ReadWrite, out _));
                            h.Gpu.Register(address, size, ReadWrite);
                            h.Gpu.EnsureGpuCoverage(address, size);
                            Assert.True(h.Memory.CanRead(address, 1));
                        })).GetAwaiter().GetResult();
                        Assert.True(h.Worker.Relay.HasPendingCommands);
                    });
                    Add(() => (keepRecorder ? recorder : Recorder()).Record(Dispatch()));
                    Assert.Equal(nullDispatches + 1, cutter.Run());
                    Assert.False(sealedNull, "A dispatch that bound an unreadable buffer as null must not be kept for replay.");
                    Assert.True(h.Memory.CanRead(address, 1));
                    // What a replay checks stayed equal across the map.
                    Assert.True(h.Gpu.SpanVersion > version);
                    Assert.Equal(owners, h.Cache.OwnerGeneration);
                    Assert.Equal(observations, p.GetField<long>("<Observations>k__BackingField"));
                    var dirty = h.Cache.HasGpuDirtyBytes(address, 4);
                    h.Scheduler.Finish();
                    h.Scheduler.WaitForAllPriorityOperations();
                    return dirty;
                }
                finally
                {
                    p.SetField("_commandThread", null!);
                }
            });
            Assert.True(h.Cache.TrySynchronizeCpuRead(address, 4));
            Assert.Equal(1u, BitConverter.ToUInt32(h.Read(address, 4)));
            Assert.True(written);
        }
        finally
        {
            GuestGpuMemoryHook.Attach(null);
            apertures[2] = oldAperture;
            if (ammRange) reserved.SetValue(null, oldReserved);
            h.Shutdown();
        }
    }

    // As above, with the page mapped through the kernel's mapping transactions: a pure add runs on the guest thread and
    // keeps the recording, and a full transaction runs on the render thread before the next item.
    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, false, true)]
    [InlineData(true, true, true)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    public void ADispatchAfterANullBindingWritesThePageMappedByATransaction(bool keepRecorder, bool ammRange, bool onlyAdds)
    {
        if (!Ready()) return;
        using var fatal = new FatalScope();
        using var p = new PresenterUnderTest(_vulkan!);
        p.SetField("_minStorageBufferOffsetAlignment", 256UL);
        p.LoadRenderingCommands();
        var h = p.Harness;
        var size = h.Granularity;
        var baseAddress = ammRange ? 0x80_0100_0000UL : 0x2_0100_0000UL;
        Assert.True(h.Memory.TryHoldRangeAtOrAbove(baseAddress, size, size, out var address));
        var reserved = typeof(AmprExports).GetField("_ammAreaReserved", BindingFlags.NonPublic | BindingFlags.Static)!;
        var oldReserved = (bool)reserved.GetValue(null)!;
        if (ammRange) reserved.SetValue(null, true);
        Assert.Equal(ammRange, AmprExports.ContainsAmmRange(address, size));
        Assert.False(h.Memory.CanRead(address, 1));
        var apertures = ((ulong Base, ulong Size)[])typeof(KernelRuntimeCompatExports)
            .GetField("_prtApertures", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        var oldAperture = apertures[2];
        if (!ammRange) apertures[2] = (address, size);
        Assert.True(KernelRuntimeCompatExports.ContainsPrtRange(address, 1));
        Assert.Null(GuestGpuMemoryHook.Current);
        GuestGpuMemoryHook.Attach(h.Gpu);
        h.Cache.GpuMemory = h.Gpu;
        try
        {
            var written = p.Run(() =>
            {
                var stage = ShortSliceTests.MakeAtomicAddStage(p, address, out var module);
                var info = new ComputeProgram { Program = module, Input = new ComputeInputInfo
                    { Stage = stage, ThreadsX = 1, ThreadsY = 1, ThreadsZ = 1 } };
                var provider = new FixedProgramProvider((IShaderPipelineHost)p.Instance, 0) { Compute = info, ComputeThroughPresenter = true };
                RenderRecorder Recorder() => new(p.RenderHost, provider, true);
                var recorder = Recorder();
                ResolvedDispatch Dispatch() => new() { Program = info, GroupsX = 1, GroupsY = 1, GroupsZ = 1, HasStorageWrites = true };
                var inline = new Queue<Action>();
                var host = (ICommandStreamHost)p.Instance;
                p.SetField("_translation", AgcExports.CreateCommandStreamTranslation(host.Memory, host));
                using var cutter = new ShortSliceTests.Cutter(p, record: _ => inline.Dequeue()());
                var deferred = typeof(AgcExports.CommandStreamTranslation).GetNestedType("ResolvedDispatchWork", BindingFlags.NonPublic)!;
                void Add(Action action)
                {
                    inline.Enqueue(action);
                    cutter.Add((AgcExports.DeferredWork)Activator.CreateInstance(deferred, Dispatch())!);
                }

                cutter.BindToPresenter();
                try
                {
                    long version = h.Gpu.SpanVersion, owners = h.Cache.OwnerGeneration;
                    var observations = p.GetField<long>("<Observations>k__BackingField");
                    var sealedNull = true;
                    Task? transaction = null;
                    var type = PresenterUnderTest.RecordingHostType;
                    var members = PresenterUnderTest.InstanceMembers;
                    Add(() =>
                    {
                        recorder.Record(Dispatch());
                        sealedNull = (bool)type.GetField("_dispatchSealed", members)!.GetValue(p.Recording)!;
                        int Apply()
                        {
                            Assert.True(h.Memory.TryMapBacked(address, size, 2 * size, ReadWrite, out _));
                            h.Gpu.Register(address, size, ReadWrite);
                            h.Gpu.EnsureGpuCoverage(address, size);
                            Assert.True(h.Memory.CanRead(address, 1));
                            return 0;
                        }

                        transaction = Task.Run(() =>
                        {
                            if (onlyAdds)
                            {
                                Assert.True(KernelMemoryCompatExports.TryRunNewMappings(
                                    () => KernelMemoryCompatExports.IsUntouchedByGpu(address, size), Apply, out var mapped));
                                Assert.Equal(0, mapped);
                            }
                            else
                            {
                                Assert.Equal(0, KernelMemoryCompatExports.RunMappingTransaction(Apply));
                            }
                        });
                        if (onlyAdds) Assert.True(transaction.Wait(TimeSpan.FromSeconds(5)));
                        Assert.True(SpinWait.SpinUntil(() => h.Worker.Relay.HasPendingCommands, 5000));
                    });
                    Add(() => (keepRecorder ? recorder : Recorder()).Record(Dispatch()));
                    Assert.Equal(2, cutter.Run());
                    Assert.True(transaction!.Wait(TimeSpan.FromSeconds(5)));
                    Assert.False(sealedNull, "A dispatch that bound an unreadable buffer as null must not be kept for replay.");
                    Assert.True(h.Memory.CanRead(address, 1));
                    // What a replay checks stayed equal across the map.
                    Assert.True(h.Gpu.SpanVersion > version);
                    Assert.Equal(owners, h.Cache.OwnerGeneration);
                    Assert.Equal(observations, p.GetField<long>("<Observations>k__BackingField"));
                    var dirty = h.Cache.HasGpuDirtyBytes(address, 4);
                    h.Scheduler.Finish();
                    h.Scheduler.WaitForAllPriorityOperations();
                    return dirty;
                }
                finally
                {
                    p.SetField("_commandThread", null!);
                }
            });
            Assert.True(h.Cache.TrySynchronizeCpuRead(address, 4));
            Assert.Equal(1u, BitConverter.ToUInt32(h.Read(address, 4)));
            Assert.True(written);
        }
        finally
        {
            GuestGpuMemoryHook.Attach(null);
            apertures[2] = oldAperture;
            if (ammRange) reserved.SetValue(null, oldReserved);
            h.Shutdown();
        }
    }
}
