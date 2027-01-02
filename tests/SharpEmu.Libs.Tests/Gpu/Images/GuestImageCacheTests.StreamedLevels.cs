// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Buffers;
using Silk.NET.Vulkan;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;

namespace SharpEmu.Libs.Tests.Gpu.Images;

// A title streams a texture from two sides: a shader copies the small levels through an uncompressed view of the blocks, and
// the large levels are read from disk straight into guest memory.
public sealed unsafe partial class GuestImageCacheTests
{
    private const uint ChainBlocks = 128;
    private const uint ChainLevels = 8;
    private const byte GpuByte = 0x7C;
    private const byte GuestByte = 0x35;

    // 128x128 blocks of 8 bytes: level 0 takes two 64 KiB blocks, which follow the one all smaller levels share.
    private static ImageRequest StreamedChainRequest(ulong address, bool compressed, out ulong size)
    {
        var (guestFormat, format, width) = compressed
            ? (GuestPixelFormat.Bc1Srgb, Format.BC1RgbaSrgbBlock, ChainBlocks * 4)
            : (GuestPixelFormat.Bits16_16_16_16UInt, Format.R16G16B16A16Uint, ChainBlocks);
        size = TileGeometry.TextureTotalSize(guestFormat, width, width, 1, ChainLevels, GuestTileMode.Standard64KB, false).Size;
        var request = LinearRequest(address, size, format, guestFormat, GuestImageType.Color2D, new Extent3D(width, width, 1), 1, 8, 1);
        request.Description.TileMode = GuestTileMode.Standard64KB;
        request.Description.Pitch = TileGeometry.TexturePitch(guestFormat, width, GuestTileMode.Standard64KB);
        request.Description.Resources = new SubresourceCount(ChainLevels, 1);
        request.View = request.View with { LevelCount = ChainLevels };
        ImageRequestBuilders.PopulateTextureMipLayout(ref request.Description);
        return request;
    }

    private static (ulong Address, MipLevelLayout Large) StreamSmallLevels(CacheHarness harness)
    {
        _ = StreamedChainRequest(0, compressed: false, out var size);
        var address = harness.MapBacked(size, ReadWrite);
        var request = AsStorage(StreamedChainRequest(address, compressed: false, out _));
        request.View = request.View with { BaseLevel = 1, LevelCount = 1 };
        var identifier = harness.Acquire(ref request);
        var image = harness.Image(identifier);
        harness.Worker.Run(() =>
        {
            var command = new CommandBuffer(harness.Scheduler.Current.Handle);
            image.Transition(AccessFlags.TransferWriteBit, null, command);
            const uint texel = GpuByte * 0x0101u;
            var color = new ClearColorValue(uint32_0: texel, uint32_1: texel, uint32_2: texel, uint32_3: texel);
            var range = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 1, ChainLevels - 1, 0, 1);
            harness.Vulkan.Vk.CmdClearColorImage(command, image.Backing.Handle, ImageLayout.General, &color, 1, &range);
        });
        harness.MarkGpuWritten(identifier);
        return (address, image.Description.MipLayout[0]);
    }

    private static void GuestWrites(CacheHarness harness, ulong address, ulong size, byte value = GuestByte)
    {
        harness.Write(address, Enumerable.Repeat(value, (int)size).ToArray());
        harness.Images.InvalidateMemory(address, size);
    }

    private static byte[] ReadLevelBlocks(CacheHarness harness, CachedImage image, uint level) => harness.Worker.Run(() =>
    {
        var extent = new Extent3D(Math.Max(image.Backing.Extent.Width >> (int)level, 1), Math.Max(image.Backing.Extent.Height >> (int)level, 1), 1);
        var side = Math.Max(ChainBlocks >> (int)level, 1);
        var size = (ulong)side * side * image.Description.BytesPerBlock;
        using var download = new GpuBuffer(harness.Vulkan.DeviceInfo, harness.Scheduler, GpuBufferUsage.Download, 0, GpuBuffer.AllFlags, size);
        var copy = new BufferImageCopy { ImageSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, level, 0, 1), ImageExtent = extent };
        image.DownloadToBuffer(new[] { copy }, download.Handle, 0, size);
        harness.Scheduler.Finish();
        download.Invalidate(0, size);
        return download.Mapped[..(int)size].ToArray();
    });

    private static void AssertLevels(CacheHarness harness, ulong address, bool compressed, byte large, byte small)
    {
        var request = StreamedChainRequest(address, compressed, out _);
        var image = harness.Image(harness.Acquire(ref request));
        for (var level = 0u; level < ChainLevels; level++)
        {
            var expected = level == 0 ? large : small;
            Assert.True(!ReadLevelBlocks(harness, image, level).AsSpan().ContainsAnyExcept(expected), $"level {level} is not 0x{expected:X2} everywhere");
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AGuestWriteToALargeLevel_KeepsTheSmallLevelsTheGpuWrote(bool compressed)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var (address, large) = StreamSmallLevels(harness);

        GuestWrites(harness, address + large.Offset, large.Size);
        AssertLevels(harness, address, compressed, GuestByte, GpuByte);

        // The level is watched again after its upload.
        GuestWrites(harness, address + large.Offset, large.Size, 0x11);
        AssertLevels(harness, address, compressed, 0x11, GpuByte);
        harness.Shutdown();
    }

    [Fact]
    public void AGuestWriteToTheSmallLevels_ReplacesWhatTheGpuWrote()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var (address, large) = StreamSmallLevels(harness);

        GuestWrites(harness, address + large.Offset, large.Size);
        GuestWrites(harness, address, large.Offset, 0x22);
        AssertLevels(harness, address, compressed: true, GuestByte, 0x22);
        harness.Shutdown();
    }

    // Memory pressure must not free the only copy of the small levels before the texture is first sampled, unless it is critical.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Collection_KeepsTheSmallLevelsBesideAGuestWrite(bool critical)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var (address, large) = StreamSmallLevels(harness);
        GuestWrites(harness, address + large.Offset, large.Size);
        var image = Assert.Single(harness.Images.FindImagesInRangeForTest(address, large.Offset, pageOverlap: false));

        harness.Worker.Run(() =>
        {
            harness.Images.SetCollectionThresholds(1, 1, critical ? 1 : ulong.MaxValue, 1000);
            harness.Images.ResetRecency([image], 1000);
            harness.Images.RunGarbageCollector();
        });
        harness.Finish();

        Assert.Equal(!critical, harness.Images.Contains(image));
        if (!critical) AssertLevels(harness, address, compressed: true, GuestByte, GpuByte);
        harness.Shutdown();
    }
}
