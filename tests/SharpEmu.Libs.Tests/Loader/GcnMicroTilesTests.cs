// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.GnmMode.Shaders;
using SharpEmu.Libs.Gpu.Images;
using Xunit;

namespace SharpEmu.Libs.Tests.Loader;

public sealed class GcnMicroTilesTests
{
    public static TheoryData<uint, bool, uint, uint, uint> Shapes()
    {
        var shapes = new TheoryData<uint, bool, uint, uint, uint>();
        foreach (var bytes in new uint[] { 1, 2, 4, 8, 12, 16 })
        foreach (var (width, height) in new (uint, uint)[] { (64, 16), (8, 8), (1, 1), (13, 11), (24, 3), (3, 24) })
        {
            shapes.Add(bytes, false, 0, width, height);
            if (bytes == 12) continue;
            for (var slice = 0u; slice < 4; slice++) shapes.Add(bytes, true, slice, width, height);
        }
        return shapes;
    }

    [Theory]
    [MemberData(nameof(Shapes))]
    public void EveryElementLandsInItsRow(uint bytes, bool thick, uint slice, uint width, uint height)
    {
        var (tiledWidth, tiledHeight) = ((width + 7) & ~7u, (height + 7) & ~7u);
        var (pitch, tileElements) = (tiledWidth + 16, thick ? 256u : 64u);
        var tiles = new byte[tiledWidth * tiledHeight * bytes * (thick ? 4 : 1)];
        new System.Random(5).NextBytes(tiles);
        var transfer = new TileTransfer
        {
            BytesPerElement = bytes, Width = width, Height = height, Pitch = pitch, TiledWidth = tiledWidth, TiledHeight = tiledHeight, SurfaceZ = slice,
        };
        var expected = new byte[pitch * height * bytes];
        for (var y = 0u; y < height; y++)
        for (var x = 0u; x < width; x++)
        {
            var element = ((y / 8) * (tiledWidth / 8) + x / 8) * tileElements + GcnMicroTiles.ElementIndex(x, y, slice, bytes, thick);
            tiles.AsSpan((int)(element * bytes), (int)bytes).CopyTo(expected.AsSpan((int)((y * pitch + x) * bytes)));
        }

        var rows = new byte[expected.Length];
        GcnMicroTiles.CopyToLinear(tiles, rows, transfer, thick);
        Assert.Equal(expected, rows);
    }

    [Theory]
    [InlineData(1u, false)]
    [InlineData(1u, true)]
    [InlineData(4u, true)]
    [InlineData(16u, true)]
    public void ATileHoldsEachElementOnce(uint bytes, bool thick)
    {
        var slices = thick ? 4u : 1u;
        var elements = new HashSet<uint>();
        for (var z = 0u; z < slices; z++)
        for (var y = 0u; y < 8; y++)
        for (var x = 0u; x < 8; x++)
            Assert.True(elements.Add(GcnMicroTiles.ElementIndex(x, y, z, bytes, thick)));
        Assert.Equal(slices * 64 - 1, elements.Max());
    }
}
