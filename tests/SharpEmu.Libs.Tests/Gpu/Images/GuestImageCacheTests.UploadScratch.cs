// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Buffers;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;

namespace SharpEmu.Libs.Tests.Gpu.Images;

public sealed partial class GuestImageCacheTests
{
    [Theory]
    [InlineData(GuestPixelFormat.Bits16UNorm, true, false)]
    [InlineData(GuestPixelFormat.Bits16UNorm, true, true)]
    [InlineData(GuestPixelFormat.Bits8_8_8_8UNorm, false, false)]
    public void ConsecutiveTiledUploadsPreserveBothImagesAndOnlyUseScratchForNarrowTexels(GuestPixelFormat format, bool scratch, bool ownCommandBuffers)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        CachedImage Upload(byte value)
        {
            var address = harness.MapBacked(65536, ReadWrite);
            var bytes = new byte[65536];
            Array.Fill(bytes, value);
            harness.Write(address, bytes);
            var request = ImageRequestBuilders.Texture(RegisterWords.Texture(address, format,
                128, 128, tile: GuestTileMode.Standard64KB), StreamedShape).Request;
            return harness.Image(harness.Acquire(ref request));
        }

        var first = Upload(0x3c);
        // The first command buffer is not submitted yet when the second upload takes the same scratch.
        if (ownCommandBuffers) harness.Worker.Run(() => harness.Scheduler.FlushDeferred(default));
        var second = Upload(0xa5);
        Assert.True(harness.ReadImageBytes(first).AsSpan().IndexOfAnyExcept((byte)0x3c) < 0);
        Assert.True(harness.ReadImageBytes(second).AsSpan().IndexOfAnyExcept((byte)0xa5) < 0);
        var tiler = harness.Images.TilerForTest;
        // One that the open command buffer holds does not keep it from going back.
        _ = harness.Worker.Run(() => tiler.GetScratchBuffer(0x10000));
        Assert.Equal(scratch, harness.Worker.Run(() => tiler.TrimIdleScratch(null, ulong.MaxValue, long.MaxValue, 1)) > 0);
        Assert.Equal(0UL, harness.Worker.Run(() => tiler.TrimIdleScratch(null, ulong.MaxValue, long.MaxValue)));
        Assert.True(harness.ReadImageBytes(Upload(0x71)).AsSpan().IndexOfAnyExcept((byte)0x71) < 0);
        _vulkan.AssertNoValidationMessages();
    }
}
