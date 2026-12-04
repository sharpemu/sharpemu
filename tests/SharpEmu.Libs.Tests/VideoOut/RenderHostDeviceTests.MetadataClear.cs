// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Tests.Gpu.Rendering;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using Silk.NET.Vulkan;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;

namespace SharpEmu.Libs.Tests.VideoOut;

public sealed unsafe partial class RenderHostDeviceTests
{
    // A kernel that only stores to a buffer at a bound depth surface's HTILE address stands for a clear of that HTILE,
    // whatever the buffer's size: a title can clear HTILE through a buffer longer or shorter than the HTILE size of the
    // depth bind. Running the kernel instead stores HTILE words nothing reads, the depth attachment never loads a clear,
    // and every later frame tests against the old depth.
    [Theory]
    [InlineData(0x200u)]
    [InlineData(0x400u)]
    [InlineData(0x80u)]
    public void AComputeStoreAtABoundSurfacesHtileIsTakenAsItsClearAtAnySize(uint bytes)
    {
        if (!Ready()) return;
        using var fatal = new FatalScope();
        using var presenter = new PresenterUnderTest(_vulkan);
        var harness = presenter.Harness;
        var address = harness.MapBacked(0x20000, ReadWrite);
        var metadataAddress = address + 0x10000;
        var depth = AsDepthTarget(LinearRequest(address + 0x4000, 4, Format.D32Sfloat,
            GuestPixelFormat.Bits32Float, GuestImageType.Color2D, new Extent3D(1, 1, 1), 1, 4, 1), Format.D32Sfloat);
        depth.Description.Metadata.Kind = MetadataKind.Htile;
        depth.Description.Metadata.Range = new GuestSpan(metadataAddress, 0x200);
        depth.Description.HtileClearMask = 0;
        harness.Acquire(ref depth);
        Assert.False(harness.Images.IsMetadataCleared(metadataAddress, 0));

        // The recording host takes the dispatch; the presenter's render host answers whether the store is a clear.
        var host = new RecordingRenderHost { MetadataHost = presenter.RenderHost };
        var written = new BufferResourceInfo(false, true, false, false, false, 4);
        var pipelines = new FakePipelineProvider
        {
            Compute = RenderExecutorFixtures.ComputeProgram(RenderExecutorFixtures.Stage(
                RenderExecutorFixtures.Program(ShaderStageKind.Compute, buffers: [written]),
                buffers: [RenderExecutorFixtures.BufferDescriptor(metadataAddress, 4, bytes / 4)])),
        };
        var executor = new RenderExecutor(host, pipelines);
        presenter.Run(() => executor.Dispatch(1, RenderExecutorFixtures.Banks(), 4, 1, 1, 0x41));

        Assert.Contains($"clear_metadata {metadataAddress:X}", host.Calls);
        Assert.DoesNotContain(host.Calls, call => call.StartsWith("dispatch", StringComparison.Ordinal));
        Assert.DoesNotContain("create_compute_pipeline", pipelines.Calls);
        Assert.True(harness.Images.IsMetadataCleared(metadataAddress, 0));
        harness.Shutdown();
    }
}
