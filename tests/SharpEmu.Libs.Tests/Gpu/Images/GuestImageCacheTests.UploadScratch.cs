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
    [InlineData(GuestPixelFormat.Bc7UNorm, true, false)]
    [InlineData(GuestPixelFormat.Bc7UNorm, true, true)]
    [InlineData(GuestPixelFormat.Bits16UNorm, false, false)]
    [InlineData(GuestPixelFormat.Bits8_8_8_8UNorm, false, false)]
    public void ConsecutiveTiledUploadsPreserveBothImagesAndOnlyUseScratchForCompressedBlocks(GuestPixelFormat format, bool scratch, bool ownCommandBuffers)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        if (!scratch && !_vulkan.StorageImageExtendedFormats) return;
        using var harness = new CacheHarness(_vulkan);
        // A compressed image fills one sixteenth of the bytes that its texels would at a block each.
        bool Holds(CachedImage image, byte value)
        {
            var bytes = harness.ReadImageBytes(image);
            return bytes.AsSpan(0, scratch ? bytes.Length / 16 : bytes.Length).IndexOfAnyExcept(value) < 0;
        }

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
        Assert.True(Holds(first, 0x3c));
        Assert.True(Holds(second, 0xa5));
        var tiler = harness.Images.TilerForTest;
        // One that the open command buffer holds does not keep it from going back.
        _ = harness.Worker.Run(() => tiler.GetScratchBuffer(0x10000));
        Assert.Equal(scratch, harness.Worker.Run(() => tiler.TrimIdleScratch(null, ulong.MaxValue, long.MaxValue, 1)) > 0);
        Assert.Equal(0UL, harness.Worker.Run(() => tiler.TrimIdleScratch(null, ulong.MaxValue, long.MaxValue)));
        Assert.True(Holds(Upload(0x71), 0x71));
        _vulkan.AssertNoValidationMessages();
    }

    // However many a frame takes, they wait for the next one instead of being made again, unless the device runs short of allocations.
    // The largest goes first when memory is asked back.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AllScratchesOfATickReturnToThePool(bool fewAllocations)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var tiler = harness.Images.TilerForTest;
        const int count = 20;
        const ulong bytes = 0x10000;
        var device = harness.Vulkan.DeviceInfo;
        var limit = device.MaxMemoryAllocationCount;
        try
        {
            if (fewAllocations) device.MaxMemoryAllocationCount = (uint)device.LiveAllocations;
            var kept = harness.Worker.Run(() =>
            {
                for (var index = 0; index < count; index++) _ = tiler.GetScratchBuffer(bytes);
                _ = tiler.GetScratchBuffer(16 * bytes);
                harness.Scheduler.Finish();
                return (First: tiler.TrimIdleScratch(null, ulong.MaxValue, long.MaxValue, 1), Others: tiler.TrimIdleScratch(null, ulong.MaxValue, long.MaxValue));
            });
            Assert.True(kept.First >= 16 * bytes, $"{kept.First:X}");
            Assert.InRange(kept.Others, (fewAllocations ? 8UL : count) * bytes, (fewAllocations ? 9UL : 2 * count) * bytes);

            // An idle one makes room for one of another size when the device runs short of allocations later, and the others stay.
            harness.Worker.Run(() =>
            {
                for (var index = 0; index < 8; index++) _ = tiler.GetScratchBuffer(bytes);
                harness.Scheduler.Finish();
                var live = device.LiveAllocations;
                device.MaxMemoryAllocationCount = (uint)live;
                _ = tiler.GetScratchBuffer(16 * bytes);
                Assert.Equal(live, device.LiveAllocations);
            });
        }
        finally
        {
            device.MaxMemoryAllocationCount = limit;
        }
    }
}
