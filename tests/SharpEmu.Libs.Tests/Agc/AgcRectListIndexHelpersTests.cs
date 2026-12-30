// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Agc;
using Xunit;

namespace SharpEmu.Libs.Tests.Agc;

/// <summary>
/// Regression coverage for the AGC UI path: rect-list vertex counts / topology selection.
/// </summary>
public sealed class AgcRectListIndexHelpersTests
{
    [Theory]
    // NGG single-rect UI (DualSense): expand even when VBs are present
    [InlineData(7u, 3u, false, true, 4u)]
    [InlineData(7u, 1u, false, false, 4u)]
    [InlineData(7u, 4u, false, true, 4u)]
    // Indexed / multi-vert auto: keep guest count (loading video)
    [InlineData(7u, 3u, true, false, 3u)]
    [InlineData(7u, 6u, false, true, 6u)]
    [InlineData(7u, 4u, true, true, 4u)]
    [InlineData(0x11u, 3u, false, false, 4u)]
    [InlineData(0x11u, 6u, false, false, 6u)]
    [InlineData(4u, 3u, false, false, 3u)]
    public void RectListDrawVertexCount_MatchesExpansion(
        uint primitiveType,
        uint vertexCount,
        bool indexed,
        bool hasVertexBuffers,
        uint expected)
    {
        Assert.Equal(
            expected,
            AgcPrimitiveHelpers.GetRectListDrawVertexCount(
                primitiveType,
                vertexCount,
                indexed,
                hasVertexBuffers));
    }

    [Theory]
    [InlineData(7u, false, 3u, true, true)]
    [InlineData(7u, false, 6u, true, false)]
    [InlineData(7u, true, 3u, false, false)]
    [InlineData(0x11u, false, 3u, true, true)]
    [InlineData(0x11u, true, 3u, false, false)]
    public void RectListTriangleStrip_MatchesGuards(
        uint primitiveType,
        bool indexed,
        uint vertexCount,
        bool hasVertexBuffers,
        bool expected) =>
        Assert.Equal(
            expected,
            AgcPrimitiveHelpers.ShouldDrawRectListAsTriangleStrip(
                primitiveType,
                indexed,
                vertexCount,
                hasVertexBuffers));

    [Theory]
    [InlineData(7u, (uint)AgcPrimitiveHelpers.GsOutputPrimitiveType.Rectangle2D)]
    [InlineData(0x11u, (uint)AgcPrimitiveHelpers.GsOutputPrimitiveType.RectList)]
    [InlineData(4u, (uint)AgcPrimitiveHelpers.GsOutputPrimitiveType.Triangles)]
    [InlineData(1u, (uint)AgcPrimitiveHelpers.GsOutputPrimitiveType.Points)]
    public void PrimitiveTypeToGsOut_MatchesProspero(uint primitiveType, uint expected) =>
        Assert.Equal(expected, AgcPrimitiveHelpers.PrimitiveTypeToGsOut(primitiveType));
}
