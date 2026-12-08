// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Buffers;
using SharpEmu.Libs.Tests.Memory.HostViews;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;

namespace SharpEmu.Libs.Tests.Gpu.Images;

// Horizon Zero Dawn packs only the resident mip tails of its streamed textures back to back. Each image's whole
// chain overlaps its neighbours' tails, but only the levels it holds are its memory: CPU writes are tracked there.
public sealed partial class GuestImageCacheTests
{
    private static ImageRequest PackedTail(ulong address) => ImageRequestBuilders.Texture(
        RegisterWords.Texture(address, GuestPixelFormat.Bc7UNorm, 2048, 2048, tile: GuestTileMode.Standard256B,
            baseLevel: 4, lastLevel: 11, maxMip: 11), StreamedShape).Request;

    private static ulong Aligned(CacheHarness harness, ulong size) => (size + harness.Granularity - 1) / harness.Granularity * harness.Granularity;

    [Fact]
    public void PackedTails_WatchOnlyTheLevelsTheyHold()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var held = PackedTail(0x1_0000_0000).Description.HeldGuestRange;
        var stride = held.Size;
        Assert.True(PackedTail(0x1_0000_0000).Description.Data.Size > 4 * stride);
        var address = harness.MapBacked(Aligned(harness, PackedTail(0x1_0000_0000).Description.Data.Size + 2 * stride), ReadWrite);
        var first = PackedTail(address);
        var second = PackedTail(address + stride);
        var firstId = harness.Acquire(ref first);
        var secondId = harness.Acquire(ref second);

        var a = harness.Image(firstId);
        var b = harness.Image(secondId);
        Assert.Equal(first.Description.HeldGuestRange.Address, a.WatchBegin);
        Assert.Equal(first.Description.HeldGuestRange.End, a.WatchEnd);
        Assert.Equal(second.Description.HeldGuestRange.Address, b.WatchBegin);
        Assert.Equal(second.Description.HeldGuestRange.End, b.WatchEnd);

        // A write inside the second tail is not memory of the first, whose whole chain reaches over it.
        Assert.True(harness.WriteFault(second.Description.HeldGuestRange.Address + 0x1000));
        Assert.False(a.IsCpuDirty);
        Assert.True(a.IsWatched);
        Assert.True(b.IsCpuDirty);
        harness.Shutdown();
    }

    [Fact]
    public void PackedTails_DoNotOverflowThePageWatchCount()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var stride = PackedTail(0x1_0000_0000).Description.HeldGuestRange.Size;
        const int count = 200;
        var address = harness.MapBacked(Aligned(harness, PackedTail(0x1_0000_0000).Description.Data.Size + count * stride), ReadWrite);
        for (var index = 0; index < count; index++)
        {
            var request = PackedTail(address + (ulong)index * stride);
            harness.Acquire(ref request);
        }

        Assert.Equal(count, harness.Images.ImageCount);
        var request200 = PackedTail(address + (count - 1) * stride);
        Assert.Equal(4u, harness.Image(harness.Acquire(ref request200)).Description.FirstLevel);
        harness.Shutdown();
    }
}
