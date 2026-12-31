// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Agc;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.ShaderCompiler.Resources;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;
using ResourceSnapshot = SharpEmu.ShaderCompiler.Resources.ResourceSnapshot;

namespace SharpEmu.Libs.Tests.VideoOut;

public sealed unsafe partial class RenderHostDeviceTests
{
    // The program reads a word by its address, so nothing in the segment names the buffer there: it can be missing when the worker looks or be retired since.
    [Theory]
    [InlineData("first use")]
    [InlineData("retire")]
    [InlineData("store")]
    public void AWorkerReadsAnAddressWhoseBufferIsMissingAtJoin(string change)
    {
        if (!GatePrerequisites.Ready(_vulkan, shaderInt64: true)) return;
        using var presenter = new PresenterUnderTest(_vulkan);
        presenter.LoadRenderingCommands();
        presenter.SetField("_minStorageBufferOffsetAlignment", 256UL);
        var harness = presenter.Harness;
        var cache = harness.Cache;
        var output = harness.MapBacked(0x10000, ReadWrite);
        var input = harness.MapBacked(0x10000, ReadWrite);
        harness.Write(output, BitConverter.GetBytes(uint.MaxValue));
        harness.Write(input, BitConverter.GetBytes(37u));
        var previous = GuestGpuMemoryHook.Current;
        GuestGpuMemoryHook.Attach(harness.Gpu);
        cache.GpuMemory = harness.Gpu;
        var inline = 0;
        try
        {
            presenter.Run(() =>
            {
                var host = (ICommandStreamHost)presenter.Instance;
                var translation = AgcExports.CreateCommandStreamTranslation(host.Memory, host);
                presenter.SetField("_translation", translation);
                var stage = ShortSliceTests.MakeAtomicAddStage(presenter, output, out var module,
                    Program(MoveVector(0, 0, 0), GlobalMemory(4, "GlobalLoadDword", 0, 0, 4, 4), BufferStore(12, 4), EndProgram(20)),
                    userData: [(uint)input, (uint)(input >> 32), 0, 0, (uint)output, (uint)(output >> 32), 4, 0]);
                Assert.True(Assert.Single(stage.Resources.DeviceAddressRanges) is { Planned: true, Written: false });
                Assert.True(stage.Program!.DeviceAddressReadsBounded);
                _ = cache.DeviceAddressFallbackBuffer;
                _ = cache.FaultBuffer;
                if (change == "retire")
                {
                    _ = cache.FindBuffer(input, 0x10000);
                    for (var tick = 0; tick < 161; tick++) cache.RunGarbageCollector();
                }
                _ = cache.ObtainBuffer(output, 4, isWritten: false, allowStream: false);
                using var cutter = new ShortSliceTests.Cutter(presenter, record: work =>
                {
                    if (work is AgcExports.GlobalBarrierWork) host.EmitGlobalBarrier();
                    else { inline++; translation.RunDeferred(work); }
                });
                cutter.BindToPresenter();
                try
                {
                    cutter.Call(() => { });
                    if (change == "store") cutter.Write(input, BitConverter.GetBytes(53u));
                    cutter.Add(ShortSliceTests.DispatchOf(stage, module));
                    for (var index = 0; index < 8; index++) cutter.Add(AgcExports.GlobalBarrierWork.Instance);
                    cutter.Call(() => { });
                    Assert.True(Assert.Single(cutter.Cut()).Done.Wait(TimeSpan.FromSeconds(10)));
                    Assert.Equal(change == "retire", cache.IsRegionRegistered(input, 4));
                    if (change == "retire")
                    {
                        cache.SetCollectionThresholds(1, 1);
                        cache.RunGarbageCollector();
                        Assert.False(cache.IsRegionRegistered(input, 4));
                    }
                    cutter.Run();
                    harness.Scheduler.Finish();
                }
                finally { presenter.SetField("_commandThread", null!); }
            });
            Assert.True(cache.TrySynchronizeCpuRead(output, 4));
            Assert.Equal(change == "store" ? 53u : 37u, harness.ReadUInt32(output));
            Assert.Equal(0, inline);
        }
        finally
        {
            GuestGpuMemoryHook.Attach(previous);
            harness.Shutdown();
        }
    }

    [Fact]
    public void AReusedStageCarriesNoCallRecordsOfThePreviousProgram()
    {
        if (!Ready()) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        presenter.LoadRenderingCommands();
        var harness = presenter.Harness;
        GuestGpuMemoryHook.Attach(harness.Gpu);
        try
        {
            var named = harness.MapBacked(0x10000, ReadWrite);
            var program = FixedProgramProvider.EmptyProgram(ShaderStageKind.Compute, 0xCA11);
            var stage = new ShaderStageResources(program, new ResourceSnapshot { DeviceAddressRanges = [default] });
            presenter.Run(() =>
            {
                // The pooled stage last served a program whose call records named a written range.
                var used = presenter.InvokeMethod("RentStage", stage, program)!;
                var type = used.GetType();
                type.GetProperty("CallRecordWords")!.SetValue(used, new uint[] { 1, 0, 0, 0 });
                type.GetProperty("CallRecordRanges")!.SetValue(used, new DeviceAddressRange[] { new(uint.MaxValue, named, 0x1000, true, true) });
                presenter.InvokeMethod("ReturnStageScratch", used);

                using var preparation = presenter.RenderHost.BeginPreparation();
                var prepared = presenter.RenderHost.PrepareBindings(stage);
                Assert.Same(used, prepared);
                Assert.Empty((uint[])type.GetProperty("CallRecordWords")!.GetValue(prepared)!);
                Assert.Empty((DeviceAddressRange[])type.GetProperty("CallRecordRanges")!.GetValue(prepared)!);
                var host = presenter.RenderHost;
                host.BindResources(prepared);
                host.RebindBuffers(prepared);
                var before = GC.GetAllocatedBytesForCurrentThread();
                host.RebindBuffers(prepared);
                Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
                Assert.False(harness.Cache.IsRegionRegistered(named, 0x1000));
                Assert.False(harness.Cache.HasGpuDirtyBytes(named, 0x1000));
            });
        }
        finally
        {
            GuestGpuMemoryHook.Attach(null);
        }

        harness.Shutdown();
    }
}
