// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.VideoOut;
using Xunit;

namespace SharpEmu.Libs.Tests.VideoOut;

public sealed class RenderDocCaptureTests
{
    [Theory]
    [InlineData(0, true, false)]
    [InlineData(1, false, false)]
    [InlineData(2, true, true)]
    [InlineData(7, false, false)]
    [InlineData(8, false, true)]
    public void FinishesAtAFlipWithRenderingWorkOrAtTheCopyOnlyLimit(int flips, bool hasRendering, bool finish)
    {
        const long start = 4685;
        Assert.Equal(finish, RenderDocCapture.ShouldEndCapture(start, start + flips, hasRendering));
    }
}
