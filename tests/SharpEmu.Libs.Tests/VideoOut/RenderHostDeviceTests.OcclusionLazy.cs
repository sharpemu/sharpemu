// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Vulkan;
using Xunit;

namespace SharpEmu.Libs.Tests.VideoOut;

public sealed partial class RenderHostDeviceTests
{
    [Theory]
    [InlineData(2, false)]
    [InlineData(258, true)]
    public void OcclusionDumpsReadOnTheGpuMatchTheCpuWithLazySums(int draws, bool submit)
    {
        var saved = VulkanOcclusionQueries.LazyGpuDumps;
        VulkanOcclusionQueries.LazyGpuDumps = true;
        try
        {
            OcclusionDumpsCaptureDrawBoundariesAndResetBeforeSubmission(draws, submit);
        }
        finally
        {
            VulkanOcclusionQueries.LazyGpuDumps = saved;
        }
    }
}
