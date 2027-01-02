// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.Libs.Gpu.Vulkan;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.ShaderCompiler.Resources;
using Silk.NET.Vulkan;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;

namespace SharpEmu.Libs.Tests.VideoOut;

public sealed unsafe partial class RenderHostDeviceTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CpuReaderTakesTheOcclusionResultFromTheWritingSubmission(bool wordCopy)
    {
        if (!Ready()) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        presenter.LoadRenderingCommands();
        presenter.SetField("_supportsPreciseOcclusion", true);
        var harness = presenter.Harness;
        var target = harness.MapBacked(0x10000, ReadWrite);
        var vertices = harness.MapBacked(0x10000, ReadWrite);
        var source = harness.MapBacked(0x10000, ReadWrite);
        var destination = source + 0x4000;
        harness.Write(vertices, Triangle(-1f, -1f, 3f, -1f, -1f, 3f));
        var banks = Banks(RegisterWords.Color(target, Size, Size));
        var shaderHost = (IShaderPipelineHost)presenter.Instance;
        var executor = new RenderExecutor(presenter.RenderHost, new FixedProgramProvider(shaderHost, vertices));
        var observed = presenter.Run(() =>
        {
            harness.Scheduler.Finish();
            var writer = harness.Scheduler.CurrentTick;
            executor.DrawAuto(1, banks, Draw());
            Assert.True(((ICommandStreamHost)presenter.Instance).DumpOcclusionCounter(0, source, 1, 16));
            Assert.Equal(writer, harness.Scheduler.CurrentTick);
            if (wordCopy)
            {
                Assert.True(harness.Cache.TryCopyWordsOnHost(destination, source, 2, 4));
                return harness.ReadBacking(destination + 8, 8);
            }
            var bytes = new byte[8];
            Assert.False(shaderHost.TryPeekResidentGuestBytes(source, bytes));
            Assert.True(shaderHost.TryReadResidentGuestBytes(source, bytes, false));
            return bytes;
        });
        harness.Finish();
        Assert.Equal((1UL << 63) | Size * Size, BinaryPrimitives.ReadUInt64LittleEndian(observed));
        _vulkan!.AssertNoValidationMessages();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PendingDumpReachesLaterGpuReadBeforeCpuPublication(bool byAddress)
    {
        if (!Ready()) return;
        _vulkan!.Vk.GetPhysicalDeviceFeatures(_vulkan.Physical, out var features);
        if (!features.OcclusionQueryPrecise) return;
        using var fatal = new FatalScope();
        using var presenter = new PresenterUnderTest(_vulkan);
        presenter.LoadRenderingCommands();
        presenter.SetField("_supportsPreciseOcclusion", true);
        var harness = presenter.Harness;
        var target = harness.MapBacked(0x10000, ReadWrite);
        var vertices = harness.MapBacked(0x10000, ReadWrite);
        var results = harness.MapBacked(0x10000, ReadWrite);
        var copy = harness.MapBacked(0x10000, ReadWrite);
        harness.Write(vertices, Triangle(-1f, -1f, 3f, -1f, -1f, 3f));
        var banks = Banks(RegisterWords.Color(target, Size, Size));
        Assert.Equal(0x1100_0100u, banks.Context.DepthCountControl);
        var executor = new RenderExecutor(presenter.RenderHost,
            new FixedProgramProvider((IShaderPipelineHost)presenter.Instance, vertices));
        presenter.Run(() =>
        {
            var host = (ICommandStreamHost)presenter.Instance;
            executor.DrawAuto(1, banks, Draw());
            Assert.True(host.DumpOcclusionCounter(0, results + 8, 0b101, 16));
            var tick = harness.Scheduler.CurrentTick;
            // A wait on the unsubmitted dump tick would never return; the read must take the GPU value.
            var (source, sourceOffset) = byAddress ? ReadByAddress() : harness.Cache.ObtainBuffer(results, 0x100, false);
            Assert.Equal(tick, harness.Scheduler.CurrentTick);
            Assert.Equal(1, presenter.GetField<PendingGuestPublications>("_guestPublications").Count);
            var (destination, destinationOffset) = harness.Cache.ObtainBuffer(copy, 0x100, true);
            var native = new CommandBuffer(harness.Scheduler.Current.Handle);
            var region = new BufferCopy(sourceOffset, destinationOffset, 0x100);
            _vulkan.Vk.CmdCopyBuffer(native, source.Handle, destination.Handle, 1, &region);
            var barrier = new MemoryBarrier2
            {
                SType = StructureType.MemoryBarrier2,
                SrcAccessMask = AccessFlags2.MemoryReadBit | AccessFlags2.MemoryWriteBit,
                DstAccessMask = AccessFlags2.MemoryReadBit | AccessFlags2.MemoryWriteBit,
            };
            VulkanSynchronization.PipelineBarrier(_vulkan.Vk, native, PipelineStageFlags.AllCommandsBit,
                PipelineStageFlags.AllCommandsBit, 0, 1, &barrier, 0, null, 0, null);
            harness.Scheduler.Finish();
        });

        (GpuBuffer, ulong) ReadByAddress()
        {
            var previous = GuestGpuMemoryHook.Current;
            GuestGpuMemoryHook.Attach(harness.Gpu);
            using var preparation = presenter.RenderHost.BeginPreparation();
            var prepared = presenter.RenderHost.PrepareBindings(new ShaderStageResources(FixedProgramProvider.EmptyProgram(ShaderStageKind.Compute, 3),
                new ResourceSnapshot { DeviceAddressRanges = [new DeviceAddressRange(0, results, 0x100, true, false)] }));
            presenter.RenderHost.PrepareDeviceAddresses();
            presenter.RenderHost.BindResources(prepared);
            GuestGpuMemoryHook.Attach(previous);
            var buffer = harness.Cache.GetBuffer(harness.Cache.FindBuffer(results, 0x100));
            return (buffer, buffer.Offset(results));
        }

        Assert.True(harness.Cache.DownloadToCpu(copy, 0x100));
        var copied = harness.Read(copy, 0x100);
        const ulong ready = 1UL << 63;
        Assert.Equal(0UL, BinaryPrimitives.ReadUInt64LittleEndian(copied));
        Assert.Equal(ready | Size * Size, BinaryPrimitives.ReadUInt64LittleEndian(copied.AsSpan(8)));
        Assert.Equal(0UL, BinaryPrimitives.ReadUInt64LittleEndian(copied.AsSpan(24)));
        Assert.Equal(ready, BinaryPrimitives.ReadUInt64LittleEndian(copied.AsSpan(40)));
        presenter.Run(() => harness.Scheduler.RunCompletedOperations());
        Assert.Equal(ready | Size * Size, BinaryPrimitives.ReadUInt64LittleEndian(harness.Read(results + 8, 8)));
    }
}
