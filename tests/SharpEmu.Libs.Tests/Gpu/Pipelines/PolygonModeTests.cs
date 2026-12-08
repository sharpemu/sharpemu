// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.GpuCommands.Registers;
using SharpEmu.Libs.Gpu.Pipelines;
using Silk.NET.Vulkan;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.Pipelines;

// The guest's PA_SU_SC_MODE_CNTL polygon types reach the pipeline as the one Vulkan polygon mode.
public sealed class PolygonModeTests
{
    [Fact]
    public void Decode_ReadsThePolygonModeAndBothTypes()
    {
        var mode = RasterModeRegisters.Decode((1u << 3) | (1u << 5) | (1u << 8));

        Assert.Equal(1, mode.PolygonMode);
        Assert.Equal(1, mode.FrontPolygonType);
        Assert.Equal(1, mode.BackPolygonType);
    }

    [Fact]
    public void Resolve_DualModeOffFillsWhateverTheTypesSay()
    {
        var mode = new RasterModeRegisters { PolygonMode = 0, FrontPolygonType = 1, BackPolygonType = 1 };

        Assert.Equal(PolygonMode.Fill, ShaderPipelineCache.ResolvePolygonMode(in mode, PrimitiveTopology.TriangleList, false));
    }

    [Theory]
    [InlineData(0, PolygonMode.Point)]
    [InlineData(1, PolygonMode.Line)]
    [InlineData(2, PolygonMode.Fill)]
    public void Resolve_DualModeMapsTheType(byte type, PolygonMode expected)
    {
        var mode = new RasterModeRegisters { PolygonMode = 1, FrontPolygonType = type, BackPolygonType = type };

        Assert.Equal(expected, ShaderPipelineCache.ResolvePolygonMode(in mode, PrimitiveTopology.TriangleList, false));
    }

    [Fact]
    public void Resolve_FollowsTheFaceThatIsNotCulled()
    {
        var backCulled = new RasterModeRegisters { PolygonMode = 1, FrontPolygonType = 1, BackPolygonType = 2, CullBack = true };
        var frontCulled = new RasterModeRegisters { PolygonMode = 1, FrontPolygonType = 2, BackPolygonType = 1, CullFront = true };
        var bothCulled = new RasterModeRegisters { PolygonMode = 1, FrontPolygonType = 1, BackPolygonType = 1, CullFront = true, CullBack = true };

        Assert.Equal(PolygonMode.Line, ShaderPipelineCache.ResolvePolygonMode(in backCulled, PrimitiveTopology.TriangleList, false));
        Assert.Equal(PolygonMode.Line, ShaderPipelineCache.ResolvePolygonMode(in frontCulled, PrimitiveTopology.TriangleList, false));
        Assert.Equal(PolygonMode.Fill, ShaderPipelineCache.ResolvePolygonMode(in bothCulled, PrimitiveTopology.TriangleList, false));
    }

    [Theory]
    [InlineData(PrimitiveTopology.PatchList, true)]
    [InlineData(PrimitiveTopology.PointList, false)]
    [InlineData(PrimitiveTopology.LineList, false)]
    [InlineData(PrimitiveTopology.LineStrip, false)]
    public void Resolve_RectangleListsAndNonTriangleTopologiesStayFilled(PrimitiveTopology topology, bool rectangleList)
    {
        var mode = new RasterModeRegisters { PolygonMode = 1, FrontPolygonType = 1, BackPolygonType = 1 };

        Assert.Equal(PolygonMode.Fill, ShaderPipelineCache.ResolvePolygonMode(in mode, topology, rectangleList));
    }

    [Fact]
    public void StaticParameters_DefaultToFillAndKeepTheModeInTheirBytes()
    {
        var parameters = new PipelineStaticParameters();
        Assert.Equal(PolygonMode.Fill, parameters.PolygonMode);

        parameters.PolygonMode = PolygonMode.Line;
        var copy = PipelineStaticParameters.FromBytes(parameters.Bytes);
        Assert.Equal(PolygonMode.Line, copy.PolygonMode);
        Assert.NotEqual(new PipelineStaticParameters(), copy);

        parameters.Reset();
        Assert.Equal(PolygonMode.Fill, parameters.PolygonMode);
    }
}
