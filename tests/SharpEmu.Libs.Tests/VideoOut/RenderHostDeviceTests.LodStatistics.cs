// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.VideoOut;
using SharpEmu.ShaderCompiler.Resources;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;

namespace SharpEmu.Libs.Tests.VideoOut;

public sealed unsafe partial class RenderHostDeviceTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(33)]
    public void LodReportsPublishTheirOwnCountersBeforeAnOverlappingRead(int reports)
    {
        if (!Ready()) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        var harness = presenter.Harness;
        var addresses = harness.MapBacked(0x40000, ReadWrite);
        var previous = ResourceMaterializer.RecordMipStatistics;
        ResourceMaterializer.RecordMipStatistics = true;
        try
        {
            presenter.Run(() =>
            {
                var recorder = (VulkanVideoPresenter.LodStatisticsRecorder)presenter.InvokeMethod("LodStatistics")!;
                var counters = recorder.Counters;
                recorder.EnsureInitialized();
                harness.Scheduler.Finish();
                var firstWriter = harness.Scheduler.CurrentTick;
                var host = (ICommandStreamHost)presenter.Instance;
                for (uint i = 0; i < reports; i++)
                {
                    counters.Fill(MipStatistics.CounterWords * sizeof(uint), sizeof(uint), i + 17);
                    Assert.True(host.TryRecordLodStatistics(7, addresses + 4096 * i, MipStatistics.ReportBytes));
                }
                var shaderHost = (IShaderPipelineHost)presenter.Instance;
                for (uint i = 0; i < reports; i++)
                {
                    Assert.True(shaderHost.TryReadGuestWord(addresses + 4096 * i + MipStatistics.FirstCounterOffset, out var value));
                    Assert.Equal(i + 17, value);
                }
                Assert.True(harness.Scheduler.CompletedTick >= firstWriter);
            });
        }
        finally
        {
            ResourceMaterializer.RecordMipStatistics = previous;
            harness.Finish();
            presenter.GetField<VulkanVideoPresenter.LodStatisticsRecorder>("_lodStatistics")?.Dispose();
        }
        _vulkan!.AssertNoValidationMessages();
    }
}
