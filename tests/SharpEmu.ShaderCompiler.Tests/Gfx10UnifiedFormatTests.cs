// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.ShaderCompiler;
using Xunit;

namespace SharpEmu.ShaderCompiler.Tests;

public sealed class Gfx10UnifiedFormatTests
{
    // 2_10_10_10 is R10G10B10A2: X in the low ten bits and W in the top two, like the
    // A2B10G10R10 host format the image and fixed-function vertex paths use for it.
    [Theory]
    [InlineData(50u)]
    [InlineData(51u)]
    public void TwoTenTenTenReadsXFromTheLowBits(uint unifiedFormat)
    {
        Assert.True(Gfx10UnifiedFormat.TryDecode(unifiedFormat, out var dataFormat, out _));
        Assert.Equal(9u, dataFormat);
        (uint BitOffset, uint BitCount)[] expected = [(0, 10), (10, 10), (20, 10), (30, 2)];
        for (uint component = 0; component < 4; component++)
        {
            Assert.True(Gfx10UnifiedFormat.TryGetComponentLayout(dataFormat, component, out var byteOffset, out var bitOffset, out var bitCount));
            Assert.Equal((0u, expected[component].BitOffset, expected[component].BitCount), (byteOffset, bitOffset, bitCount));
        }

        Assert.Equal(4u, Gfx10UnifiedFormat.GetAccessByteSize(dataFormat, 4));
    }

    // Ghost of Yotei's bird vertex shader reads its bone rotations through a 10_11_11_SNORM V# (31): X and Y in
    // 11 bits, Z in the top 10. A reserved reading of the format returned zero and the birds never left their rest pose.
    [Theory]
    [InlineData(30u, 6u, 0u)]
    [InlineData(31u, 6u, 1u)]
    [InlineData(34u, 6u, 4u)]
    [InlineData(35u, 6u, 5u)]
    [InlineData(37u, 7u, 0u)]
    [InlineData(38u, 7u, 1u)]
    [InlineData(42u, 7u, 5u)]
    public void PackedElevenElevenTenFormatsDecodeEveryNumberFormat(uint unifiedFormat, uint expectedData, uint expectedNumber)
    {
        Assert.True(Gfx10UnifiedFormat.TryDecode(unifiedFormat, out var dataFormat, out var numberFormat));
        Assert.Equal((expectedData, expectedNumber), (dataFormat, numberFormat));
        Assert.Equal(3u, Gfx10UnifiedFormat.ComponentCount(dataFormat));
        Assert.Equal(4u, Gfx10UnifiedFormat.GetAccessByteSize(dataFormat, 3));
    }

    [Theory]
    [InlineData(46u)]
    [InlineData(47u)]
    public void TenTenTenTwoScaledFormatsStayReserved(uint unifiedFormat) =>
        Assert.False(Gfx10UnifiedFormat.TryDecode(unifiedFormat, out _, out _));
}
