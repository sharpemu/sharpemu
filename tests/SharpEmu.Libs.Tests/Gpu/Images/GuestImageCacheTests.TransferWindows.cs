// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Buffers;
using Silk.NET.Vulkan;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;

namespace SharpEmu.Libs.Tests.Gpu.Images;

public sealed partial class GuestImageCacheTests
{
    // Going through the scratch window by window changes no texel and no guest byte, for thin and thick volumes and arrays.
    [Theory]
    [InlineData(GuestTileMode.RenderTarget, true)]
    [InlineData(GuestTileMode.Standard64KB, true)]
    [InlineData(GuestTileMode.RenderTarget, false)]
    [InlineData(GuestTileMode.Standard64KB, false)]
    public void ATiledImageIsTheSameWhenItsLinearBytesAreSplit(GuestTileMode tile, bool volume)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        var whole = Transfer(ulong.MaxValue);
        var split = Transfer(0x10000);
        Assert.Contains(whole.Image, value => value != 0);
        Assert.Equal(whole.Image, split.Image);
        Assert.Equal(whole.Guest, split.Guest);
        Assert.True(whole.ScratchBytes > split.ScratchBytes, $"whole={whole.ScratchBytes} split={split.ScratchBytes}");
        _vulkan.AssertNoValidationMessages();

        (byte[] Image, byte[] Guest, ulong ScratchBytes) Transfer(ulong window)
        {
            const uint width = 70, height = 50, slices = 40;
            var levels = volume ? 3u : 1u;
            ulong size = TileGeometry.TextureTotalSize(GuestPixelFormat.Bits32UInt, width, height, volume ? slices : 1, levels, tile, volume).Size;
            if (!volume) size *= slices;
            using var harness = new CacheHarness(_vulkan);
            var address = harness.MapBacked((size + 0xFFFF) & ~0xFFFFUL, ReadWrite);
            var bytes = new byte[size];
            new System.Random(7).NextBytes(bytes);
            harness.Write(address, bytes);
            var request = LinearRequest(address, size, Format.R32Uint, GuestPixelFormat.Bits32UInt,
                volume ? GuestImageType.Color3D : GuestImageType.Color2D,
                new Extent3D(width, height, volume ? slices : 1), volume ? 1 : slices, sizeof(uint), 1);
            request.Description.TileMode = tile;
            request.Description.Pitch = TileGeometry.TexturePitch(GuestPixelFormat.Bits32UInt, width, tile);
            request.Description.Resources = new SubresourceCount(levels, volume ? 1 : slices);
            request.View = request.View with { LevelCount = levels };
            harness.Images.TilerForTest.LinearWindowBytes = window;
            var id = harness.Acquire(ref request);
            var scratch = harness.Images.TilerForTest.ScratchInFlightBytes;
            var image = harness.ReadImageBytes(harness.Image(id));

            harness.Write(address, new byte[size]);
            harness.MarkGpuWritten(id);
            Assert.True(harness.Worker.Run(() => harness.Images.TryDownloadForTest(id)));
            harness.Finish();
            var guest = harness.Read(address, (int)size);
            Assert.Contains(guest, value => value != 0);
            harness.Shutdown();
            return (image, guest, scratch);
        }
    }
}
