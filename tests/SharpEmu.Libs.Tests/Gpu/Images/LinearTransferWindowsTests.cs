// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Images;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.Images;

public sealed class LinearTransferWindowsTests
{
    // A 616 MiB volume took one 512 MiB linear scratch, half the in-flight budget.
    [Fact]
    public void ALargeVolumeSplitsIntoBoundedWindows()
    {
        const uint side = 448, levels = 6;
        const ulong limit = 64UL << 20;
        var size = TileGeometry.TextureTotalSize(GuestPixelFormat.Bits32UInt, side, side, side, levels, GuestTileMode.RenderTarget, true).Size;
        Assert.Equal(645922816UL, (ulong)size);
        var layout = TextureTransferLayout.Compute(GuestPixelFormat.Bits32UInt, side, side, levels, side, GuestTileMode.RenderTarget, size, true, true, "test", 0);
        var regions = layout.BuildCopies();
        Assert.True(layout.TryBuildTileTransfers(size, regions, levels, out var tiles));
        var linear = tiles.Max(tile => tile.LinearOffset + tile.LinearSize);
        Assert.True(linear > 256UL << 20, $"linear={linear}");

        var windows = LinearTransferWindows.Split(regions, tiles, limit);

        Assert.All(windows, window =>
        {
            Assert.InRange(window.Size, 1UL, limit);
            Assert.All(window.Tiles, tile => Assert.True(tile.LinearOffset + tile.LinearSize <= window.Size));
            Assert.All(window.Regions, region => Assert.True(region.BufferOffset +
                (ulong)region.ImageExtent.Width * region.ImageExtent.Height * 4 <= window.Size));
        });
        Assert.Equal(tiles.Count, windows.Sum(window => window.Tiles.Count));
        Assert.Equal(regions.Select(region => (region.ImageSubresource.MipLevel, region.ImageOffset.Z)).Order(),
            windows.SelectMany(window => window.Regions).Select(region => (region.ImageSubresource.MipLevel, region.ImageOffset.Z)).Order());
    }
}
