// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Buffers;
using SharpEmu.Libs.Tests.Memory.HostViews;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;

namespace SharpEmu.Libs.Tests.Gpu.Images;

// Horizon Zero Dawn streams every texture through MIN_LOD while BASE_LEVEL stays 0. Each step starts the image at another
// guest level, and every partial image of one chain watches the same pages: copies of one chain must not pile up.
public sealed partial class GuestImageCacheTests
{
    private static ImageRequest MinLodTexture(ulong address, uint minLevel) =>
        ImageRequestBuilders.Texture(
            RegisterWords.Texture(address, GuestPixelFormat.Bits8_8_8_8UNorm, StreamedSize, StreamedSize, tile: GuestTileMode.Standard64KB,
                maxMip: StreamedLevels - 1, lastLevel: StreamedLevels - 1, minLod: minLevel * 256),
            StreamedShape).Request;

    private static ulong ResidentFromLevelOne(CacheHarness harness, out ulong resident)
    {
        var layout = MinLodTexture(0x1_0000_0000, 1).Description;
        resident = layout.MipLayout[0].Offset / harness.Granularity * harness.Granularity;
        return harness.MapBackedPrefix(layout.Data.Size, resident);
    }

    private static int ImagesOfTheChain(CacheHarness harness, in ImageRequest request) =>
        harness.Images.FindImagesInRangeForTest(request.Description.Data.Address, request.Description.Data.Size, pageOverlap: false).Count;

    [Fact]
    public void StreamedChain_DescendingMinLodLeavesOneImage()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = ResidentFromLevelOne(harness, out _);

        for (var level = 6u; level >= 1; level--)
        {
            var request = MinLodTexture(address, level);
            var identifier = harness.Find(ref request);
            Assert.Equal(level, harness.Images.Owner(identifier)!.Description.FirstLevel);
            Assert.Equal(1, ImagesOfTheChain(harness, request));
        }
    }

    [Fact]
    public void StreamedChain_AlternatingMinLodReusesTheLowerImage()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = ResidentFromLevelOne(harness, out _);

        var fine = MinLodTexture(address, 1);
        var fineIdentifier = harness.Find(ref fine);
        for (var pass = 0; pass < 4; pass++)
        {
            var coarse = MinLodTexture(address, 3);
            Assert.Equal(fineIdentifier, harness.Find(ref coarse));
            Assert.Equal(2u, coarse.View.BaseLevel);
            var again = MinLodTexture(address, 1);
            Assert.Equal(fineIdentifier, harness.Find(ref again));
            Assert.Equal(0u, again.View.BaseLevel);
            Assert.Equal(1, ImagesOfTheChain(harness, again));
        }
    }

    [Fact]
    public void StreamedChain_ASupersetWhoseLevelsWereUnmappedIsReplaced()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = ResidentFromLevelOne(harness, out var resident);

        var fine = MinLodTexture(address, 1);
        var fineIdentifier = harness.Find(ref fine);
        // The game streams the finer levels out: only the memory of level 3 and up stays mapped.
        var layout = fine.Description.MipLayout;
        var unmapFrom = HostViewTestSupport.AlignUp(layout[3].Offset + layout[3].Size, harness.Granularity);
        Assert.True(unmapFrom < resident);
        Assert.True(harness.Memory.TryUnmapBacked(address + unmapFrom, resident - unmapFrom));

        var coarse = MinLodTexture(address, 3);
        var coarseIdentifier = harness.Find(ref coarse);
        Assert.False(harness.Images.Contains(fineIdentifier));
        Assert.Equal(3u, harness.Images.Owner(coarseIdentifier)!.Description.FirstLevel);
        Assert.Equal(1, ImagesOfTheChain(harness, coarse));
    }

    [Fact]
    public void StreamedChain_DifferentAdjacentChainsStayTogether()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var layout = MinLodTexture(0x1_0000_0000, 1).Description;
        var spacing = HostViewTestSupport.AlignUp(layout.HeldGuestRange.Size, harness.Granularity);
        Assert.True(spacing < layout.Data.Size);
        var address = harness.MapBackedPrefix(spacing + layout.Data.Size, 2 * spacing);

        var first = MinLodTexture(address, 1);
        var firstIdentifier = harness.Find(ref first);
        var second = MinLodTexture(address + spacing, 1);
        var secondIdentifier = harness.Find(ref second);
        var firstAgain = MinLodTexture(address, 1);

        Assert.NotEqual(firstIdentifier, secondIdentifier);
        Assert.Equal(firstIdentifier, harness.Find(ref firstAgain));
        Assert.True(harness.Images.Contains(secondIdentifier));
    }
}
