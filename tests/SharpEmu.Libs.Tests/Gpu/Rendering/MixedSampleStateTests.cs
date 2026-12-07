// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Gpu.Rendering;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.Rendering;

// A draw with one-sample color and four-sample depth must not share a pipeline with a four-sample draw.
public sealed class MixedSampleStateTests
{
    [Fact]
    public void RenderingState_ColorSamplesTakesPartInEquality()
    {
        var plain = new RenderingState { Width = 8, Height = 8, Layers = 1, Samples = 4 };
        var mixed = plain;
        mixed.ColorSamples = 1;

        Assert.NotEqual(plain, mixed);
        Assert.NotEqual(plain.GetHashCode(), mixed.GetHashCode());
        mixed.ColorSamples = 0;
        Assert.Equal(plain, mixed);
    }

    [Fact]
    public void StaticParameters_ColorSamplesChangesKeyAndKeepsSamples()
    {
        var plain = new PipelineStaticParameters { Samples = 4 };
        var mixed = new PipelineStaticParameters { Samples = 4 };
        mixed.ColorSamples = 1;

        Assert.Equal(4u, mixed.Samples);
        Assert.Equal(1u, mixed.ColorSamples);
        Assert.Equal(0u, plain.ColorSamples);
        Assert.NotEqual(plain, mixed);

        mixed.Samples = 8;
        Assert.Equal(1u, mixed.ColorSamples);
        Assert.Equal(PipelineStaticParameters.ByteSize, mixed.Bytes.Length);
    }
}
