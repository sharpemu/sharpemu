// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.InteropServices;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Vulkan;
using Silk.NET.Vulkan;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.Images;

// Images whose texels move between their tiled bytes and the image in one pass, without a linear buffer in between.
[Collection(SchedulingStateCollection.Name)]
public sealed class DirectTilingTests : IClassFixture<HeadlessVulkanFixture>
{
    private readonly HeadlessVulkan? _vulkan;

    public DirectTilingTests(HeadlessVulkanFixture fixture) => _vulkan = fixture.Vulkan;

    private sealed record Surface(CachedImage Image, List<BufferImageCopy> Regions, List<TileTransfer> Tiles, ulong LinearSize, ulong TiledSize);

    private static Surface Create(ImageTestHarness harness, Format format, GuestPixelFormat guestFormat, GuestTileMode tile, uint width, uint height, uint depth, uint levels,
        bool volume, uint pipeBankXor = 0)
    {
        var layout = TextureTransferLayout.Compute(guestFormat, width, height, levels, depth, tile, 0, allowDepthTile: true, volume, "test");
        layout.PipeBankXor = pipeBankXor;
        var regions = layout.BuildCopies();
        var tiledSize = layout.Surface.TotalSize * (volume ? 1 : depth);
        Assert.True(layout.TryBuildTileTransfers(tiledSize, regions, levels, out var tiles));
        var request = ImageCacheTestSupport.LinearRequest(ArrayBackedSpace.Base, tiledSize, format, guestFormat, volume ? GuestImageType.Color3D : GuestImageType.Color2D,
            new Extent3D(width, height, volume ? depth : 1), volume ? 1 : depth, ViewFormatRules.BlockBytes(format), 1);
        request.Description.Resources = new SubresourceCount(levels, volume ? 1 : depth);
        return new Surface(harness.CreateImage(request.Description), regions, tiles, tiles.Max(transfer => transfer.LinearOffset + transfer.LinearSize), tiledSize);
    }

    // The bytes that the path through a linear buffer leaves, over a target that already holds others.
    private static byte[] TileThroughBuffer(ImageTestHarness harness, Surface surface, byte[] before)
    {
        var tiled = harness.Upload(before);
        harness.Run(() =>
        {
            var linear = harness.Tiler.GetScratchBuffer(surface.LinearSize);
            surface.Image.DownloadToBuffer(CollectionsMarshal.AsSpan(surface.Regions), linear.Buffer, 0, linear.Size);
            harness.Tiler.Tile(linear.Buffer, 0, surface.LinearSize, tiled.Handle, 0, tiled.Size, CollectionsMarshal.AsSpan(surface.Tiles));
        });
        return harness.ReadBack(tiled.Handle, 0, tiled.Size);
    }

    private static byte[] ReadTexels(ImageTestHarness harness, CachedImage image) =>
        harness.ReadImage(image, ImageTestHarness.WholeImageCopies(image.Description, 0), ImageTestHarness.WholeImageBytes(image.Description));

    // The way out of the image against the path through a linear buffer. A scratch would be an allocation of its own.
    private static GpuBuffer CompareTiling(ImageTestHarness harness, Surface surface, uint seed, string name)
    {
        var (image, regions, tiles) = (surface.Image, surface.Regions, surface.Tiles);
        var texels = ImageTestHarness.Pattern((int)ImageTestHarness.WholeImageBytes(image.Description), seed);
        harness.UploadImage(image, texels, ImageTestHarness.WholeImageCopies(image.Description, 0));
        var before = ImageTestHarness.Pattern((int)surface.TiledSize, seed + 1);
        var expected = TileThroughBuffer(harness, surface, before);
        Assert.False(expected.AsSpan().SequenceEqual(before));

        var tiled = harness.Upload(before);
        harness.Finish();
        // One left in the pool would serve without a new allocation.
        harness.Run(() => harness.Tiler.TrimIdleScratch(null, ulong.MaxValue, long.MaxValue));
        var allocations = harness.Device.LiveAllocations;
        harness.Run(() =>
        {
            harness.Tiler.TileImage(image, CollectionsMarshal.AsSpan(regions), tiled.Handle, 0, tiled.Size, surface.LinearSize, CollectionsMarshal.AsSpan(tiles));
            Assert.True(allocations == harness.Device.LiveAllocations, $"{name}: the tiling took a scratch");
        });
        Assert.True(expected.AsSpan().SequenceEqual(harness.ReadBack(tiled.Handle, 0, tiled.Size)), $"{name}: the tiled bytes differ");
        return tiled;
    }

    private static void CompareWithTheLinearPath(ImageTestHarness harness, Surface surface, uint seed, string name)
    {
        var (image, regions, tiles) = (surface.Image, surface.Regions, surface.Tiles);
        var tiled = CompareTiling(harness, surface, seed, name);

        // Other texels first, so that the ones a partial transfer leaves out are seen to stay.
        var old = ImageTestHarness.Pattern((int)ImageTestHarness.WholeImageBytes(image.Description), seed + 2);
        harness.UploadImage(image, old, ImageTestHarness.WholeImageCopies(image.Description, 0));
        harness.Run(() => surface.Image.UploadFromBuffer(CollectionsMarshal.AsSpan(regions),
            harness.Tiler.Detile(tiled.Handle, 0, tiled.Size, surface.LinearSize, CollectionsMarshal.AsSpan(tiles)).Buffer, 0, surface.LinearSize));
        var expectedTexels = ReadTexels(harness, image);
        harness.UploadImage(image, old, ImageTestHarness.WholeImageCopies(image.Description, 0));
        image.HeapChanged = _ => Assert.Fail($"{name}: the detiling told the bindless heap of a change");
        Assert.True(harness.Run(() => harness.Tiler.TryDetileImage(image, CollectionsMarshal.AsSpan(regions), tiled.Handle, 0, tiled.Size, surface.LinearSize,
            CollectionsMarshal.AsSpan(tiles), expandBlocks: false)), $"{name}: the detiling did not take the direct path");
        image.HeapChanged = null;
        Assert.True(expectedTexels.AsSpan().SequenceEqual(ReadTexels(harness, image)), $"{name}: the texels differ");
    }

    // Every tiling of both guest modes with every element size: whole blocks, packed tails and layers that turn the tiling.
    [Fact]
    public void EveryTilingMovesBetweenItsBytesAndAnImage()
    {
        if (!GatePrerequisites.Ready(_vulkan) || !_vulkan.StorageImageExtendedFormats) return;
        using var harness = new ImageTestHarness(_vulkan);
        uint seed = 300;
        foreach (var tilerCase in TilerCases.All())
        {
            var sliceBytes = (ulong)tilerCase.SliceBytes;
            var transfer = tilerCase.Transfer with { LinearSliceStride = sliceBytes };
            var volume = transfer.Depth > 1;
            var (format, guestFormat) = transfer.BytesPerElement switch
            {
                1 => (Format.R8Uint, GuestPixelFormat.Bits8UInt),
                2 => (Format.R16Uint, GuestPixelFormat.Bits16UInt),
                4 => (Format.R32Uint, GuestPixelFormat.Bits32UInt),
                8 => (Format.R32G32Uint, GuestPixelFormat.Bits32_32UInt),
                _ => (Format.R32G32B32A32Uint, GuestPixelFormat.Bits32_32_32_32UInt),
            };
            var regions = new List<BufferImageCopy>();
            for (uint slice = 0; slice < transfer.Depth; slice++)
            {
                regions.Add(new BufferImageCopy
                {
                    BufferOffset = slice * sliceBytes,
                    BufferRowLength = transfer.Pitch,
                    ImageSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, volume ? 0 : transfer.SurfaceZ, 1),
                    ImageOffset = new Offset3D(0, 0, volume ? (int)slice : 0),
                    ImageExtent = new Extent3D(transfer.Width, transfer.Height, 1),
                });
            }

            var request = ImageCacheTestSupport.LinearRequest(ArrayBackedSpace.Base, transfer.TiledSize, format, guestFormat, volume ? GuestImageType.Color3D : GuestImageType.Color2D,
                new Extent3D(transfer.Width, transfer.Height, transfer.Depth), volume ? 1 : transfer.SurfaceZ + 1, transfer.BytesPerElement, 1);
            var surface = new Surface(harness.CreateImage(request.Description), regions, [transfer], transfer.LinearSize, transfer.TiledSize);
            CompareWithTheLinearPath(harness, surface, seed += 3, tilerCase.Name);
            if (volume || transfer.Tail || transfer.Height <= tilerCase.Block.BlockHeight) continue;

            // Without the first row of blocks, as the cache moves the rows under a small write.
            var rowBytes = (ulong)tilerCase.Columns * tilerCase.Block.BlockSize;
            var window = transfer with
            {
                OriginY = tilerCase.Block.BlockHeight, Height = transfer.Height - tilerCase.Block.BlockHeight, TiledHeight = transfer.TiledHeight - tilerCase.Block.BlockHeight,
                TiledOffset = rowBytes, TiledSize = transfer.TiledSize - rowBytes,
            };
            window.LinearSize = (ulong)tilerCase.PitchBytes * window.Height;
            var region = regions[0];
            region.ImageOffset.Y = (int)window.OriginY;
            region.ImageExtent.Height = window.Height;
            CompareWithTheLinearPath(harness, surface with { Regions = [region], Tiles = [window], LinearSize = window.LinearSize }, seed += 3, tilerCase.Name + "/Rows");
        }

        harness.AssertNoValidationMessages();
    }

    // Every color format of a descriptor in either guest mode whose image takes stores moves by its bits, whatever they mean.
    [Fact]
    public void EveryUncompressedColorFormatKeepsItsBits()
    {
        if (!GatePrerequisites.Ready(_vulkan) || !_vulkan.StorageImageExtendedFormats) return;
        using var harness = new ImageTestHarness(_vulkan);
        uint seed = 1000;
        var moved = new HashSet<Format>();
        var refused = new HashSet<Format>();
        foreach (var guestFormat in Enum.GetValues<GuestPixelFormat>())
        {
            var format = GuestPixelFormats.HostFormat(guestFormat);
            if (ViewFormatRules.TexelBitsFormat(format) == Format.Undefined || !TileGeometry.TryGetElementLayout(guestFormat, out var element) ||
                element.TexelWidth != 1 || element.Bytes != ViewFormatRules.BlockBytes(format) ||
                (harness.Device.GetFormatProperties(format).OptimalTilingFeatures & FormatFeatureFlags.SampledImageBit) == 0) continue;
            var surface = Create(harness, format, guestFormat, GuestTileMode.RenderTarget, 61, 37, 2, 1, volume: false);
            if ((surface.Image.Backing.Usage & ImageUsageFlags.StorageBit) == 0)
            {
                refused.Add(format);
                continue;
            }

            CompareWithTheLinearPath(harness, surface, seed += 3, $"{guestFormat} {format}");
            moved.Add(format);
        }

        Assert.True(moved.Count >= 30, $"moved={moved.Count} refused={string.Join(',', refused)}");
        harness.AssertNoValidationMessages();
    }

    public static TheoryData<Format, GuestPixelFormat> Formats => new()
    {
        { Format.R8Unorm, GuestPixelFormat.Bits8UNorm },
        { Format.R16Uint, GuestPixelFormat.Bits16UInt },
        { Format.R16Sfloat, GuestPixelFormat.Bits16Float },
        { Format.R8G8B8A8Srgb, GuestPixelFormat.Bits8_8_8_8Srgb },
        { Format.R32Uint, GuestPixelFormat.Bits32UInt },
        { Format.R32G32Uint, GuestPixelFormat.Bits32_32UInt },
        { Format.R16G16B16A16Sfloat, GuestPixelFormat.Bits16_16_16_16Float },
        { Format.R32G32B32A32Sfloat, GuestPixelFormat.Bits32_32_32_32Float },
    };

    [Theory]
    [MemberData(nameof(Formats))]
    public void LayersAndLevelsMoveWithoutALinearBuffer(Format format, GuestPixelFormat guestFormat)
    {
        if (!GatePrerequisites.Ready(_vulkan) || !_vulkan.StorageImageExtendedFormats) return;
        using var harness = new ImageTestHarness(_vulkan);
        uint seed = 1;
        foreach (var tile in new[] { GuestTileMode.RenderTarget, GuestTileMode.Standard64KB, GuestTileMode.Standard4KB })
        {
            foreach (var (layers, levels) in new[] { (1u, 1u), (3u, 1u), (1u, 6u), (3u, 6u) })
            {
                var surface = Create(harness, format, guestFormat, tile, 301, 179, layers, levels, volume: false, pipeBankXor: tile == GuestTileMode.RenderTarget ? 0x300u : 0);
                CompareWithTheLinearPath(harness, surface, seed += 3, $"{format} {tile} layers={layers} levels={levels}");
            }
        }

        harness.AssertNoValidationMessages();
    }

    // A depth plane cannot take stores, so only its way out is direct. The memory behind it can hold any bits, those of no depth included.
    [Theory]
    [InlineData(Format.D32Sfloat, 1u)]
    [InlineData(Format.D32Sfloat, 3u)]
    [InlineData(Format.D32SfloatS8Uint, 1u)]
    [InlineData(Format.D32SfloatS8Uint, 3u)]
    public void FloatDepthLeavesItsImageWithoutALinearBuffer(Format format, uint layers)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new ImageTestHarness(_vulkan);
        var surface = Create(harness, format, GuestPixelFormat.Bits32Float, GuestTileMode.Depth, 301, 179, layers, 1, volume: false);
        for (var index = 0; index < surface.Regions.Count; index++)
        {
            var region = surface.Regions[index];
            region.ImageSubresource.AspectMask = ImageAspectFlags.DepthBit;
            surface.Regions[index] = region;
        }

        var tiled = CompareTiling(harness, surface, 500, $"{format} layers={layers}");
        Assert.False(harness.Run(() => harness.Tiler.TryDetileImage(surface.Image, CollectionsMarshal.AsSpan(surface.Regions), tiled.Handle, 0, tiled.Size, surface.LinearSize,
            CollectionsMarshal.AsSpan(surface.Tiles), expandBlocks: false)));
        harness.AssertNoValidationMessages();
    }

    // The rows of tiles under a small write, as the cache moves them: a window of each layer, with its place in the image and in the tiling.
    [Theory]
    [MemberData(nameof(Formats))]
    public void ARowWindowMovesWithoutALinearBufferAndLeavesTheOtherRows(Format format, GuestPixelFormat guestFormat)
    {
        if (!GatePrerequisites.Ready(_vulkan) || !_vulkan.StorageImageExtendedFormats) return;
        using var harness = new ImageTestHarness(_vulkan);
        uint seed = 200;
        foreach (var tile in new[] { GuestTileMode.RenderTarget, GuestTileMode.Standard64KB, GuestTileMode.Standard4KB })
        {
            var surface = Create(harness, format, guestFormat, tile, 301, 600, 2, 1, volume: false);
            ulong linear = 0;
            for (var index = 0; index < surface.Tiles.Count; index++)
            {
                var transfer = surface.Tiles[index];
                var region = surface.Regions[index];
                Assert.True(TileGeometry.TryGetBlockLayout(transfer.Kind, transfer.BytesPerElement, out var block));
                var rowBytes = (ulong)transfer.TiledWidth / block.BlockWidth * block.BlockSize;
                transfer.OriginY = block.BlockHeight;
                transfer.Height = transfer.TiledHeight = block.BlockHeight;
                transfer.TiledOffset += rowBytes;
                transfer.TiledSize = rowBytes;
                transfer.LinearOffset = region.BufferOffset = linear;
                transfer.LinearSize = (ulong)transfer.Pitch * transfer.BytesPerElement * transfer.Height;
                region.ImageOffset.Y = (int)transfer.OriginY;
                region.ImageExtent.Height = transfer.Height;
                linear += transfer.LinearSize;
                (surface.Tiles[index], surface.Regions[index]) = (transfer, region);
            }

            CompareWithTheLinearPath(harness, surface with { LinearSize = linear }, seed += 3, $"{format} {tile}");
        }

        harness.AssertNoValidationMessages();
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public void VolumesMoveWithoutALinearBuffer(Format format, GuestPixelFormat guestFormat)
    {
        if (!GatePrerequisites.Ready(_vulkan) || !_vulkan.StorageImageExtendedFormats) return;
        using var harness = new ImageTestHarness(_vulkan);
        uint seed = 100;
        foreach (var tile in new[] { GuestTileMode.Standard64KB, GuestTileMode.Standard4KB, GuestTileMode.RenderTarget })
        {
            foreach (var levels in new[] { 1u, 4u })
            {
                CompareWithTheLinearPath(harness, Create(harness, format, guestFormat, tile, 61, 37, 21, levels, volume: true), seed += 3, $"{format} {tile} levels={levels}");
            }
        }

        harness.AssertNoValidationMessages();
    }
}
