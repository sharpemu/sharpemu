// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Agc;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Buffers;
using Silk.NET.Vulkan;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;

namespace SharpEmu.Libs.Tests.Gpu.Images;

// The mips smaller than half a swizzle block share one tail block at the start of each array slice. A title writes
// that block through a single-level view the size of a block, and the cache copies the tail mips into the chain.
public sealed unsafe partial class GuestImageCacheTests
{
    private const GuestPixelFormat TailFormat = GuestPixelFormat.Bits16_16_16_16Float;
    private const uint TailBytesPerTexel = 8;
    private const byte TailGuestFill = 0x5A;

    private static ImageRequest TailChainRequest(ulong address, uint width, uint levels, uint layers, GuestTileMode mode, out ulong size)
    {
        size = TileGeometry.TextureTotalSize(TailFormat, width, width, layers, levels, mode, false).Size;
        var request = LinearRequest(address, size, Format.R16G16B16A16Sfloat, TailFormat, GuestImageType.Color2D,
            new Extent3D(width, width, 1), layers, TailBytesPerTexel, 1);
        request.Description.TileMode = mode;
        request.Description.Pitch = TileGeometry.TexturePitch(TailFormat, width, mode);
        request.Description.Resources = new SubresourceCount(levels, layers);
        request.View = request.View with { LevelCount = levels };
        ImageRequestBuilders.PopulateTextureMipLayout(ref request.Description);
        return request;
    }

    // The single-level, single-layer view the size of one swizzle block.
    private static ImageRequest TailBlockRequest(ulong address, uint blockWidth, uint blockHeight, GuestTileMode mode)
    {
        var size = TileGeometry.TextureTotalSize(TailFormat, blockWidth, blockHeight, 1, 1, mode, false).Size;
        var request = LinearRequest(address, size, Format.R16G16B16A16Sfloat, TailFormat, GuestImageType.Color2D,
            new Extent3D(blockWidth, blockHeight, 1), 1, TailBytesPerTexel, 1);
        request.Description.TileMode = mode;
        request.Description.Pitch = TileGeometry.TexturePitch(TailFormat, blockWidth, mode);
        ImageRequestBuilders.PopulateTextureMipLayout(ref request.Description);
        return request;
    }

    // Eight bytes per texel that name the mip they stand for.
    private static byte[] TailTexel(int mip)
    {
        var texel = new byte[8];
        for (var index = 0; index < texel.Length; index++)
        {
            texel[index] = (byte)(0x10 * (mip + 1) + index);
        }

        return texel;
    }

    private static byte[] Repeated(byte[] texel, int count)
    {
        var bytes = new byte[texel.Length * count];
        for (var index = 0; index < count; index++)
        {
            texel.CopyTo(bytes, index * texel.Length);
        }

        return bytes;
    }

    // Reads one mip of one layer of an image back through a download buffer.
    private static byte[] ReadMipLayerBytes(CacheHarness harness, CachedImage image, uint mip, uint layer) => harness.Worker.Run(() =>
    {
        var width = Math.Max(image.Backing.Extent.Width >> (int)mip, 1);
        var height = Math.Max(image.Backing.Extent.Height >> (int)mip, 1);
        var size = (ulong)width * height * image.Description.BytesPerBlock;
        using var download = new GpuBuffer(harness.Vulkan.DeviceInfo, harness.Scheduler, GpuBufferUsage.Download, 0, GpuBuffer.AllFlags, size);
        var copy = new BufferImageCopy
        {
            ImageSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, mip, layer, 1),
            ImageExtent = new Extent3D(width, height, 1),
        };
        image.DownloadToBuffer(new[] { copy }, download.Handle, 0, size);
        harness.Scheduler.Finish();
        download.Invalidate(0, size);
        return download.Mapped[..(int)size].ToArray();
    });

    // Fills the block image with a sentinel, writes each tail mip's texel at its tail position through the GPU, and
    // marks the image GPU-written, as a title's pass over the block does.
    private static void WriteTailBlockOnGpu(CacheHarness harness, ResourceSlotIdentifier blockIdentifier, TiledMipPlacement[] placements,
        int blockWidth, int blockHeight)
    {
        var block = harness.Image(blockIdentifier);
        var texels = new byte[blockWidth * blockHeight * (int)TailBytesPerTexel];
        Array.Fill(texels, (byte)0xEE);
        for (var mip = 0; mip < placements.Length; mip++)
        {
            var placement = placements[mip];
            if (!placement.InMipTail)
            {
                continue;
            }

            var texel = TailTexel(mip);
            for (var y = 0; y < placement.ElementsHigh; y++)
            {
                for (var x = 0; x < placement.ElementsWide; x++)
                {
                    var offset = ((placement.TailElementY + y) * blockWidth + placement.TailElementX + x) * (int)TailBytesPerTexel;
                    texel.CopyTo(texels, offset);
                }
            }
        }

        harness.Worker.Run(() =>
        {
            using var upload = new GpuBuffer(harness.Vulkan.DeviceInfo, harness.Scheduler, GpuBufferUsage.Upload, 0, GpuBuffer.AllFlags, (ulong)texels.Length);
            upload.Write(0, texels);
            upload.Flush(0, (ulong)texels.Length);
            var command = new CommandBuffer(harness.Scheduler.Current.Handle);
            block.Transition(AccessFlags.TransferWriteBit, null, command);
            var region = new BufferImageCopy
            {
                ImageSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
                ImageExtent = new Extent3D((uint)blockWidth, (uint)blockHeight, 1),
            };
            harness.Vulkan.Vk.CmdCopyBufferToImage(command, upload.Handle, block.Backing.Handle, ImageLayout.General, 1, &region);
            harness.Scheduler.Finish();
        });
        harness.MarkGpuWritten(blockIdentifier);
    }

    // Writes the tail block of one layer on the GPU, acquires the chain as a texture, and checks every tail mip of
    // every layer: the written layer holds the block's texels, the others keep their guest bytes.
    private void MergeTailBlockOfLayer(GuestTileMode mode, uint layers, uint blockLayer)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        const uint width = 256, levels = 9;
        var request = TailChainRequest(0, width, levels, layers, mode, out var size);
        var address = harness.MapBacked((size + 0xFFFF) & ~0xFFFFUL, ReadWrite);
        request.Description.Data = new GuestSpan(address, size);
        ImageRequestBuilders.PopulateTextureMipLayout(ref request.Description);
        Assert.True(GnmTiling.TryGetBlockElementDimensions((uint)mode, (int)TailBytesPerTexel, out var blockWidth, out var blockHeight));
        Assert.True(GnmTiling.TryGetMipChainPlacement((uint)mode, (int)width, (int)width, (int)TailBytesPerTexel, levels, out var placements, out _));
        var tailMips = Enumerable.Range(0, placements.Length).Where(mip => placements[mip].InMipTail).ToArray();
        Assert.True(tailMips.Length >= 3, "The chain must have several tail mips to tell their positions apart.");

        Assert.Equal(0UL, size % layers);
        var layerStride = size / layers;
        harness.Write(address, Enumerable.Repeat(TailGuestFill, (int)size).ToArray());

        var blockRequest = TailBlockRequest(address + blockLayer * layerStride, (uint)blockWidth, (uint)blockHeight, mode);
        var blockIdentifier = harness.Acquire(ref blockRequest);
        WriteTailBlockOnGpu(harness, blockIdentifier, placements, blockWidth, blockHeight);

        var identifier = harness.Acquire(ref request);
        var chain = harness.Image(identifier);
        Assert.NotSame(harness.Image(blockIdentifier), chain);
        Assert.Equal(levels, chain.Backing.MipLevels);
        Assert.Equal(layers, chain.Backing.Layers);

        var guestTexel = Enumerable.Repeat(TailGuestFill, 8).ToArray();
        foreach (var mip in tailMips)
        {
            var mipWidth = Math.Max(width >> mip, 1);
            var texelCount = (int)(mipWidth * mipWidth);
            for (var layer = 0u; layer < layers; layer++)
            {
                var expected = Repeated(layer == blockLayer ? TailTexel(mip) : guestTexel, texelCount);
                Assert.True(expected.AsSpan().SequenceEqual(ReadMipLayerBytes(harness, chain, (uint)mip, layer)),
                    $"tail mip {mip} of layer {layer} (block written in layer {blockLayer})");
            }
        }

        harness.Shutdown();
    }

    [Theory]
    [InlineData(GuestTileMode.Standard64KB)]
    [InlineData(GuestTileMode.Standard4KB)]
    public void MipTailBlock_OfOneCubeFaceIsMergedIntoThatLayerOnly(GuestTileMode mode) => MergeTailBlockOfLayer(mode, 6, 3);

    [Theory]
    [InlineData(GuestTileMode.Standard64KB)]
    [InlineData(GuestTileMode.Standard4KB)]
    public void MipTailBlock_OfASingleLayerChainIsMerged(GuestTileMode mode) => MergeTailBlockOfLayer(mode, 1, 0);
}
