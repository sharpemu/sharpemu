// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Images;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.Images;

// Where the HTile dword of an 8x8-pixel tile lies: 32 KiB blocks of 128x64 tiles in row-major order, swizzled by the slice.
public sealed class HtileAddressingTests
{
    [Theory]
    [InlineData(0u)]
    [InlineData(5u)]
    [InlineData(31u)]
    public void ABlocksTilesMapToDistinctDwordsInsideTheBlock(uint slice)
    {
        var seen = new HashSet<ulong>();
        for (uint y = 0; y < HtileAddressing.BlockTilesY; y++)
        {
            for (uint x = 0; x < HtileAddressing.BlockTilesX; x++)
            {
                var offset = HtileAddressing.TileOffsetInSlice(x, y, slice, 1024);
                Assert.True(offset < HtileAddressing.BlockBytes);
                Assert.Equal(0UL, offset & 3);
                Assert.True(seen.Add(offset));
            }
        }

        Assert.Equal(8192, seen.Count);
    }

    [Theory]
    [InlineData(1u, 0u, 0u, 0x104UL)]
    [InlineData(0u, 1u, 0u, 0x100UL)]
    [InlineData(0u, 2u, 0u, 0x208UL)]
    [InlineData(8u, 0u, 0u, 0x410UL)]
    [InlineData(0u, 0u, 8u, 0x100UL)]
    [InlineData(0u, 0u, 4u, 0x200UL)]
    [InlineData(0u, 0u, 2u, 0x400UL)]
    [InlineData(64u, 0u, 0u, 0x4000UL)]
    [InlineData(0u, 32u, 0u, 0x2000UL)]
    public void ATileTakesItsOffsetFromTheBitList(uint x, uint y, uint slice, ulong sliceRelative)
    {
        Assert.Equal(sliceRelative, HtileAddressing.TileOffsetInSlice(x, y, slice, 1024));
    }

    [Fact]
    public void TheSliceIndexAddsItsSizeAndSwizzlesTheLowBit()
    {
        const uint width = 1024;
        const uint height = 512;
        Assert.Equal(32768UL, HtileAddressing.SliceSize(width, height));
        Assert.Equal(32768UL + 0x800, HtileAddressing.TileOffset(0, 0, 1, width, height));
    }

    [Fact]
    public void BlocksFollowInRowMajorOrder()
    {
        Assert.Equal(32768UL, HtileAddressing.TileOffset(128, 0, 0, 2048, 1024));
        Assert.Equal(2UL * 32768, HtileAddressing.TileOffset(0, 64, 0, 2048, 1024));
        Assert.Equal(3UL * 32768 + 0x104, HtileAddressing.TileOffset(129, 64, 0, 2048, 1024));
    }

    [Fact]
    public void TheSliceSizeCoversWholeBlocksOfTheExtent()
    {
        Assert.Equal(32768UL, HtileAddressing.SliceSize(64, 16));
        Assert.Equal(2UL * 2 * 32768, HtileAddressing.SliceSize(1025, 513));
        Assert.Equal(2UL * 3 * 32768, HtileAddressing.SliceSize(1920, 1080));
    }
}
