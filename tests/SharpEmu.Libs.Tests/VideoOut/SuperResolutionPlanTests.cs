// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.VideoOut.Upscaling;
using Xunit;

namespace SharpEmu.Libs.Tests.VideoOut;

public sealed class SuperResolutionPlanTests
{
    [Theory]
    [InlineData(SuperResolutionQuality.Quality, 3840, 2160, 2560, 1440, 3840, 2160)]
    [InlineData(SuperResolutionQuality.Quality, 2560, 1440, 1728, 972, 2560, 1440)]
    [InlineData(SuperResolutionQuality.Quality, 1920, 1080, 1280, 720, 1920, 1080)]
    [InlineData(SuperResolutionQuality.Quality, 1600, 900, 1088, 612, 1600, 900)]
    [InlineData(SuperResolutionQuality.Quality, 3440, 1440, 1728, 972, 2560, 1440)]
    [InlineData(SuperResolutionQuality.Quality, 7680, 4320, 2560, 1440, 3840, 2160)]
    [InlineData(SuperResolutionQuality.Dlaa, 3840, 2160, 3840, 2160, 3840, 2160)]
    [InlineData(SuperResolutionQuality.Dlaa, 2560, 1440, 2560, 1440, 2560, 1440)]
    [InlineData(SuperResolutionQuality.Dlaa, 1920, 1080, 1920, 1080, 1920, 1080)]
    [InlineData(SuperResolutionQuality.Dlaa, 3440, 1440, 2560, 1440, 2560, 1440)]
    [InlineData(SuperResolutionQuality.Dlaa, 1366, 768, 1344, 756, 1344, 756)]
    public void SizesFollowTheDisplayAndStayInTheModeRange(SuperResolutionQuality quality, uint displayWidth, uint displayHeight,
        uint renderWidth, uint renderHeight, uint outputWidth, uint outputHeight)
    {
        var plan = SuperResolutionPlan.Create(quality, displayWidth, displayHeight, 3840, 2160);

        Assert.Equal(new SuperResolutionPlan(renderWidth, renderHeight, outputWidth, outputHeight), plan);
        Assert.True(plan.RenderWidth * 2 >= plan.OutputWidth && plan.RenderHeight * 2 >= plan.OutputHeight);
    }

    [Theory]
    [InlineData(1920, 1080, 32)]
    [InlineData(1280, 720, 72)]
    [InlineData(3840, 2160, 8)]
    public void JitterPhasesGrowWithTheUpscaleRatio(uint renderWidth, uint renderHeight, uint phases) =>
        Assert.Equal(phases, new SuperResolutionPlan(renderWidth, renderHeight, 3840, 2160).JitterPhases);

    [Theory]
    [InlineData("quality", SuperResolutionQuality.Quality)]
    [InlineData(" DLAA ", SuperResolutionQuality.Dlaa)]
    [InlineData("balanced", null)]
    [InlineData("performance", null)]
    [InlineData("ultra_performance", null)]
    [InlineData(null, null)]
    public void QualityNamesAreParsed(string? value, SuperResolutionQuality? expected) =>
        Assert.Equal(expected, SuperResolutionSettings.ParseQuality(value));
}
