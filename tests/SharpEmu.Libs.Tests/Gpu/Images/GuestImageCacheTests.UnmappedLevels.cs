// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.HLE.Host;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Buffers;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.ShaderCompiler.Resources;
using Silk.NET.Vulkan;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.Images;

// Ghost of Yotei streams a texture out by unmapping its largest levels while its descriptor still names the whole
// chain (base level 0): a BC4 2048x2048 texture of 12 levels in the 4 KB standard tiling, 0x2AB000 bytes, of which
// the game keeps +0x0..+0xC0000 mapped and unmaps the rest. The chain puts level 0 last (+0xAB000..+0x2AB000), so
// only level 0 holds unmapped bytes. The image holds the levels whose bytes are all mapped; level 0 is not read until
// the game maps its pages again.
public sealed partial class GuestImageCacheTests
{
    private const ulong YoteiChainSize = 0x2AB000;
    private const ulong YoteiMapped = 0xC0000;

    private static ImageRequest YoteiStreamedTexture(ulong address) =>
        ImageRequestBuilders.Texture(
            RegisterWords.Texture(address, GuestPixelFormat.Bc4UNorm, 2048, 2048, tile: GuestTileMode.Standard4KB,
                baseLevel: 0, lastLevel: 11, maxMip: 11),
            StreamedShape).Request;

    private static ulong YoteiMappedSpan(CacheHarness harness) =>
        (YoteiChainSize + harness.Granularity - 1) / harness.Granularity * harness.Granularity;

    // Maps the whole chain filled with one byte, then the guest unmaps everything after the first 0xC0000 bytes.
    private static ulong MapThenUnmapYoteiTail(CacheHarness harness, byte value)
    {
        var description = YoteiStreamedTexture(0x1_0000_0000).Description;
        Assert.Equal(YoteiChainSize, description.Data.Size);
        Assert.Equal(0xAB000UL, description.MipLayout[0].Offset);
        Assert.Equal(0, (long)(YoteiMapped % harness.Granularity));
        var address = harness.MapBacked(YoteiMappedSpan(harness), GuestPageProtection.Read | GuestPageProtection.Write);
        var fill = new byte[YoteiChainSize];
        Array.Fill(fill, value);
        harness.Write(address, fill);
        UnmapRange(harness, address + YoteiMapped, YoteiMappedSpan(harness) - YoteiMapped);
        return address;
    }

    private static void UnmapRange(CacheHarness harness, ulong address, ulong size)
    {
        var aligned = (size + harness.Granularity - 1) / harness.Granularity * harness.Granularity;
        harness.Gpu.Unregister(address, size);
        Assert.True(harness.Memory.TryUnmapBacked(address, aligned));
        harness.Worker.Run(static () => { });
    }

    // Reads one BC4 level of one layer of the host image (8 bytes per 4x4 block).
    private static byte[] ReadBc4Level(CacheHarness harness, CachedImage image, uint level, uint layer = 0) => harness.Worker.Run(() =>
    {
        var width = Math.Max(1u, image.Backing.Extent.Width >> (int)level);
        var height = Math.Max(1u, image.Backing.Extent.Height >> (int)level);
        var size = (ulong)((width + 3) / 4) * ((height + 3) / 4) * 8;
        using var download = new GpuBuffer(harness.Vulkan.DeviceInfo, harness.Scheduler, GpuBufferUsage.Download, 0, GpuBuffer.AllFlags, size);
        var copy = new BufferImageCopy
        {
            ImageSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, level, layer, 1),
            ImageExtent = new Extent3D(width, height, 1),
        };
        image.DownloadToBuffer(new[] { copy }, download.Handle, 0, size);
        harness.Scheduler.Finish();
        download.Invalidate(0, size);
        return download.Mapped[..(int)size].ToArray();
    });

    [Fact]
    public void UnmappedLevelZero_TheMappedLevelsUploadAndLevelZeroIsNotRead()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = MapThenUnmapYoteiTail(harness, 0x5A);

        var request = YoteiStreamedTexture(address);
        var image = harness.Images.Owner(harness.Acquire(ref request))!;

        Assert.Equal(0u, image.Description.FirstLevel);
        Assert.Equal(12u, image.Backing.MipLevels);
        for (var level = 1u; level < 12; level++)
        {
            Assert.All(ReadBc4Level(harness, image, level), value => Assert.Equal(0x5A, value));
        }

        // Level 0 was not read: the 84 KB of it that stay mapped are not copied into a half level.
        Assert.All(ReadBc4Level(harness, image, 0), value => Assert.Equal(0, value));
    }

    [Fact]
    public void UnmappedLevelZero_IsUploadedWhenTheGameMapsItAgain()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = MapThenUnmapYoteiTail(harness, 0x5A);
        var request = YoteiStreamedTexture(address);
        var identifier = harness.Acquire(ref request);
        Assert.All(ReadBc4Level(harness, harness.Images.Owner(identifier)!, 0), value => Assert.Equal(0, value));

        // The game maps the pages again (the harness's first map used backing offset 0) and streams level 0 in.
        Assert.True(harness.Memory.TryMapBacked(address + YoteiMapped, YoteiMappedSpan(harness) - YoteiMapped, YoteiMapped,
            GuestPageProtection.Read | GuestPageProtection.Write, out _));
        var level0 = new byte[0x200000];
        Array.Fill(level0, (byte)0x77);
        harness.Write(address + 0xAB000, level0);
        harness.Gpu.Register(address + YoteiMapped, YoteiMappedSpan(harness) - YoteiMapped, GuestPageProtection.Read | GuestPageProtection.Write);
        harness.Worker.Run(static () => { });

        request = YoteiStreamedTexture(address);
        var image = harness.Images.Owner(harness.Acquire(ref request))!;
        Assert.All(ReadBc4Level(harness, image, 0), value => Assert.Equal(0x77, value));
        Assert.All(ReadBc4Level(harness, image, 1), value => Assert.Equal(0x5A, value));
    }

    // A heap element or call record of the streamed-out chain is an image of its held levels, as its upload is; a chain
    // whose level 0 was never mapped holds no mapped texels (its upload fails).
    [Fact]
    public void UnmappedLevelZero_HoldsMappedTexelsForTheHeap()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var streamed = YoteiStreamedTexture(MapThenUnmapYoteiTail(harness, 0x5A));
        Assert.True(harness.Images.HoldsMappedTexels(streamed.Description));
        Assert.True(harness.Images.CanMakeImageOf(streamed));

        var neverMapped = YoteiStreamedTexture(harness.MapBackedPrefix(YoteiChainSize, YoteiMapped));
        Assert.False(harness.Images.HoldsMappedTexels(neverMapped.Description));
    }

    // The same shape with pages that were never mapped (no unmap by the guest): a real bug, the upload still fails.
    [Fact]
    public void NeverMappedLevelZero_StillFailsTheUpload()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var fatal = new FatalScope();
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBackedPrefix(YoteiChainSize, YoteiMapped);

        var request = YoteiStreamedTexture(address);
        Assert.ThrowsAny<Exception>(() => harness.Acquire(ref request));
        Assert.Contains(fatal.Messages, message => message.Contains("Could not read the mapped guest image backing", StringComparison.Ordinal));
    }

    // Releasing a reservation (sceKernelMunmap of a range that never had a view) notifies an unmap, but no backing went
    // away: the never-mapped level 0 is still a hole, and the upload still fails.
    [Fact]
    public void ReleasedReservationOverNeverMappedLevelZero_StillFailsTheUpload()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var fatal = new FatalScope();
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBackedPrefix(YoteiChainSize, YoteiMapped);
        harness.Gpu.Unregister(address + YoteiMapped, YoteiMappedSpan(harness) - YoteiMapped);
        harness.Worker.Run(static () => { });

        var request = YoteiStreamedTexture(address);
        Assert.ThrowsAny<Exception>(() => harness.Acquire(ref request));
        Assert.Contains(fatal.Messages, message => message.Contains("Could not read the mapped guest image backing", StringComparison.Ordinal));
    }

    // Mapping the pages again ends their unmap history: when they later lose their backing without a guest unmap, the
    // hole is not a streamed-out level and the upload fails.
    [Fact]
    public void MappedAgainThenHoleWithoutUnmap_StillFailsTheUpload()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var fatal = new FatalScope();
        using var harness = new CacheHarness(_vulkan);
        var address = MapThenUnmapYoteiTail(harness, 0x5A);
        var tail = YoteiMappedSpan(harness) - YoteiMapped;
        Assert.True(harness.Memory.TryMapBacked(address + YoteiMapped, tail, YoteiMapped, GuestPageProtection.Read | GuestPageProtection.Write, out _));
        harness.Gpu.Register(address + YoteiMapped, tail, GuestPageProtection.Read | GuestPageProtection.Write);
        harness.Worker.Run(static () => { });
        Assert.True(harness.Memory.TryUnmapBacked(address + YoteiMapped, tail));

        var request = YoteiStreamedTexture(address);
        Assert.ThrowsAny<Exception>(() => harness.Acquire(ref request));
        Assert.Contains(fatal.Messages, message => message.Contains("Could not read the mapped guest image backing", StringComparison.Ordinal));
    }

    // Writes one value over a guest range through a device buffer (a GPU write the CPU copy does not have).
    private static void GpuFill(CacheHarness harness, ulong address, ulong size, uint value) => harness.Worker.Run(() =>
    {
        var (buffer, offset) = harness.Cache.ObtainBuffer(address, size, isWritten: true);
        harness.Images.InvalidateMemoryFromGpu(address, size);
        buffer.Fill(offset, size, value);
    });

    // A device buffer owns the chain and the GPU wrote level 1 (held) and level 0 (later unmapped). The upload takes
    // level 1 from the buffer, not the stale CPU copy, and never takes level 0's bytes from the buffer.
    [Fact]
    public void UnmappedLevelZero_HeldLevelWrittenByTheGpuUploadsTheGpuBytes()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var description = YoteiStreamedTexture(0x1_0000_0000).Description;
        var address = harness.MapBacked(YoteiMappedSpan(harness), GuestPageProtection.Read | GuestPageProtection.Write);
        var fill = new byte[YoteiChainSize];
        Array.Fill(fill, (byte)0x5A);
        harness.Write(address, fill);
        harness.Worker.Run(() => Assert.NotNull(harness.Cache.ObtainBuffer(address, YoteiChainSize, isWritten: false).Buffer));
        GpuFill(harness, address + description.MipLayout[1].Offset, description.MipLayout[1].Size, 0x33333333);
        GpuFill(harness, address + description.MipLayout[0].Offset, description.MipLayout[0].Size, 0x99999999);
        UnmapRange(harness, address + YoteiMapped, YoteiMappedSpan(harness) - YoteiMapped);

        var request = YoteiStreamedTexture(address);
        var image = harness.Images.Owner(harness.Acquire(ref request))!;
        Assert.All(ReadBc4Level(harness, image, 1), value => Assert.Equal(0x33, value));
        Assert.All(ReadBc4Level(harness, image, 2), value => Assert.Equal(0x5A, value));
        Assert.All(ReadBc4Level(harness, image, 0), value => Assert.Equal(0, value));
    }

    // The same with only level 1 written by the GPU: the owner holds the newest held bytes.
    [Fact]
    public void UnmappedLevelZero_OnlyTheHeldLevelWrittenByTheGpu()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var description = YoteiStreamedTexture(0x1_0000_0000).Description;
        var address = harness.MapBacked(YoteiMappedSpan(harness), GuestPageProtection.Read | GuestPageProtection.Write);
        var fill = new byte[YoteiChainSize];
        Array.Fill(fill, (byte)0x5A);
        harness.Write(address, fill);
        harness.Worker.Run(() => Assert.NotNull(harness.Cache.ObtainBuffer(address, YoteiChainSize, isWritten: false).Buffer));
        GpuFill(harness, address + description.MipLayout[1].Offset, description.MipLayout[1].Size, 0x33333333);
        UnmapRange(harness, address + YoteiMapped, YoteiMappedSpan(harness) - YoteiMapped);

        var request = YoteiStreamedTexture(address);
        var image = harness.Images.Owner(harness.Acquire(ref request))!;
        Assert.All(ReadBc4Level(harness, image, 1), value => Assert.Equal(0x33, value));
        Assert.All(ReadBc4Level(harness, image, 2), value => Assert.Equal(0x5A, value));
        Assert.All(ReadBc4Level(harness, image, 0), value => Assert.Equal(0, value));
    }

    // Maps the pages of the given range (filled with one value) the first time the upload asks whether that exact range
    // is backed: a fixed map on a guest thread that lands between two backing checks, before its invalidation runs.
    private sealed class MapDuringCheckBacking(IGuestBackedSpace inner) : IGuestBackedSpace
    {
        public ulong TriggerAddress;
        public ulong TriggerSize;
        public ulong MapAddress;
        public ulong MapSize;
        public ulong MapBackingOffset;
        public byte MapValue;
        public bool Fired;

        public bool TryHoldRange(ulong address, ulong size) => inner.TryHoldRange(address, size);
        public bool TryHoldRangeAtOrAbove(ulong searchStart, ulong size, ulong alignment, out ulong address) =>
            inner.TryHoldRangeAtOrAbove(searchStart, size, alignment, out address);
        public bool TryMapBacked(ulong address, ulong size, ulong backingOffset, GuestPageProtection protection, out HostViewFailure failure) =>
            inner.TryMapBacked(address, size, backingOffset, protection, out failure);
        public bool TryUnmapBacked(ulong address, ulong size) => inner.TryUnmapBacked(address, size);
        public bool TryClearBacking(ulong offset, ulong size) => inner.TryClearBacking(offset, size);
        public bool IsBackedView(ulong address) => inner.IsBackedView(address);
        public bool TryWriteBacking(ulong address, ReadOnlySpan<byte> data) => inner.TryWriteBacking(address, data);
        public bool TryReadBacking(ulong address, Span<byte> data) => inner.TryReadBacking(address, data);
        public bool TryGetMappingBounds(ulong address, out ulong begin, out ulong end) => inner.TryGetMappingBounds(address, out begin, out end);

        public bool IsBackedRange(ulong address, ulong size)
        {
            var backed = inner.IsBackedRange(address, size);
            if (!Fired && TriggerSize != 0 && address == TriggerAddress && size == TriggerSize)
            {
                Fired = true;
                Assert.True(inner.TryMapBacked(MapAddress, MapSize, MapBackingOffset, GuestPageProtection.Read | GuestPageProtection.Write, out _));
                var bytes = new byte[MapSize];
                Array.Fill(bytes, MapValue);
                Assert.True(inner.TryWriteBacking(MapAddress, bytes));
            }

            return backed;
        }
    }

    // Levels 0 and 1 were unmapped; the game maps them again while the upload sorts the levels. The upload does not
    // mix the two states (level 1 new, level 0 left out though now mapped): it uploads one consistent chain.
    [Fact]
    public void MapDuringTheLevelCheck_UploadsOneConsistentChain()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        MapDuringCheckBacking? backing = null;
        using var harness = new CacheHarness(_vulkan, memory => backing = new MapDuringCheckBacking(memory));
        var description = YoteiStreamedTexture(0x1_0000_0000).Description;
        var granule = harness.Granularity;
        var cut = (description.MipLayout[1].Offset + granule - 1) / granule * granule;
        Assert.True(cut < description.MipLayout[1].Offset + description.MipLayout[1].Size);
        var address = harness.MapBacked(YoteiMappedSpan(harness), GuestPageProtection.Read | GuestPageProtection.Write);
        var fill = new byte[YoteiChainSize];
        Array.Fill(fill, (byte)0x5A);
        harness.Write(address, fill);
        UnmapRange(harness, address + cut, YoteiMappedSpan(harness) - cut);

        backing!.TriggerAddress = address + description.MipLayout[0].Offset;
        backing.TriggerSize = description.MipLayout[0].Size;
        backing.MapAddress = address + cut;
        backing.MapSize = YoteiMappedSpan(harness) - cut;
        backing.MapBackingOffset = cut;
        backing.MapValue = 0x77;

        var request = YoteiStreamedTexture(address);
        var image = harness.Images.Owner(harness.Acquire(ref request))!;
        Assert.True(backing.Fired);
        Assert.All(ReadBc4Level(harness, image, 0), value => Assert.Equal(0x77, value));
        Assert.All(ReadBc4Level(harness, image, 2), value => Assert.Equal(0x5A, value));
    }

    // An unmapped page inside level 1 while level 0 stays mapped is not a streamed-out chain: the upload still fails.
    [Fact]
    public void UnmappedPageInsideAHeldLevel_StillFailsTheUpload()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var fatal = new FatalScope();
        using var harness = new CacheHarness(_vulkan);
        var description = YoteiStreamedTexture(0x1_0000_0000).Description;
        var address = harness.MapBacked(YoteiMappedSpan(harness), GuestPageProtection.Read | GuestPageProtection.Write);
        var granule = harness.Granularity;
        var inside = (description.MipLayout[1].Offset + granule - 1) / granule * granule;
        Assert.True(inside + granule <= description.MipLayout[1].Offset + description.MipLayout[1].Size);
        UnmapRange(harness, address + inside, granule);

        var request = YoteiStreamedTexture(address);
        Assert.ThrowsAny<Exception>(() => harness.Acquire(ref request));
        Assert.Contains(fatal.Messages, message => message.Contains("Could not read the mapped guest image backing", StringComparison.Ordinal));
    }

    // A clean device buffer covers the whole chain, with level 0 never mapped (the buffer uploader stages those pages as
    // zero). The hole has no unmap history, so the upload still fails: the buffer's zeros do not stand for level 0.
    [Fact]
    public void NeverMappedLevelZeroUnderACleanBuffer_StillFailsTheUpload()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var fatal = new FatalScope();
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBackedPrefix(YoteiChainSize, YoteiMapped);
        harness.Worker.Run(() => Assert.NotNull(harness.Cache.ObtainBuffer(address, YoteiChainSize, isWritten: false).Buffer));

        var request = YoteiStreamedTexture(address);
        Assert.ThrowsAny<Exception>(() => harness.Acquire(ref request));
        Assert.Contains(fatal.Messages, message => message.Contains("Could not read the mapped guest image backing", StringComparison.Ordinal));
    }

    // The same clean buffer with level 0 really unmapped by the guest: the held levels upload, level 0 is left out.
    [Fact]
    public void UnmappedLevelZeroUnderACleanBuffer_TheMappedLevelsUpload()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(YoteiMappedSpan(harness), GuestPageProtection.Read | GuestPageProtection.Write);
        var fill = new byte[YoteiChainSize];
        Array.Fill(fill, (byte)0x5A);
        harness.Write(address, fill);
        harness.Worker.Run(() => Assert.NotNull(harness.Cache.ObtainBuffer(address, YoteiChainSize, isWritten: false).Buffer));
        UnmapRange(harness, address + YoteiMapped, YoteiMappedSpan(harness) - YoteiMapped);

        var request = YoteiStreamedTexture(address);
        var image = harness.Images.Owner(harness.Acquire(ref request))!;
        Assert.All(ReadBc4Level(harness, image, 1), value => Assert.Equal(0x5A, value));
        Assert.All(ReadBc4Level(harness, image, 0), value => Assert.Equal(0, value));
    }

    // A clean device buffer took the chain while level 0 was unmapped (the buffer uploader staged its pages as zero), and
    // the game maps level 0 again while the upload sorts the levels, its invalidation still queued (review4 #3). The
    // retry sees level 0 resident; its bytes come from the guest, not from the buffer's zeros that predate the mapping.
    [Fact]
    public void MapDuringTheLevelCheckUnderACleanBuffer_UploadsTheMappedLevel()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        MapDuringCheckBacking? backing = null;
        using var harness = new CacheHarness(_vulkan, memory => backing = new MapDuringCheckBacking(memory));
        var description = YoteiStreamedTexture(0x1_0000_0000).Description;
        var address = MapThenUnmapYoteiTail(harness, 0x5A);
        harness.Worker.Run(() => Assert.NotNull(harness.Cache.ObtainBuffer(address, YoteiChainSize, isWritten: false).Buffer));

        backing!.TriggerAddress = address + description.MipLayout[0].Offset;
        backing.TriggerSize = description.MipLayout[0].Size;
        backing.MapAddress = address + YoteiMapped;
        backing.MapSize = YoteiMappedSpan(harness) - YoteiMapped;
        backing.MapBackingOffset = YoteiMapped;
        backing.MapValue = 0x77;

        var request = YoteiStreamedTexture(address);
        var image = harness.Images.Owner(harness.Acquire(ref request))!;
        Assert.True(backing.Fired);
        AssertRemappedLevelZero(ReadBc4Level(harness, image, 0));
        Assert.All(ReadBc4Level(harness, image, 1), value => Assert.Equal(0x5A, value));
    }

    // The same clean buffer with level 0 mapped again before the upload starts, its invalidation still queued: level 0
    // is resident and its bytes come from the guest.
    [Fact]
    public void MappedAgainBeforeItsInvalidationUnderACleanBuffer_UploadsTheMappedLevel()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = MapThenUnmapYoteiTail(harness, 0x5A);
        harness.Worker.Run(() => Assert.NotNull(harness.Cache.ObtainBuffer(address, YoteiChainSize, isWritten: false).Buffer));
        var tail = YoteiMappedSpan(harness) - YoteiMapped;
        Assert.True(harness.Memory.TryMapBacked(address + YoteiMapped, tail, YoteiMapped, GuestPageProtection.Read | GuestPageProtection.Write, out _));
        var bytes = new byte[tail];
        Array.Fill(bytes, (byte)0x77);
        Assert.True(harness.Memory.TryWriteBacking(address + YoteiMapped, bytes));

        var request = YoteiStreamedTexture(address);
        var image = harness.Images.Owner(harness.Acquire(ref request))!;
        AssertRemappedLevelZero(ReadBc4Level(harness, image, 0));
        Assert.All(ReadBc4Level(harness, image, 1), value => Assert.Equal(0x5A, value));
    }

    // The same with a writable binding of the buffer (a shader that has not stored yet) taking GPU ownership of the chain
    // after level 0 was mapped again and before its queued invalidation runs (review5 #5): the buffer's bytes there are
    // the zeros it staged while level 0 was unmapped. The upload drops that ownership instead of downloading it, so the
    // guest's new bytes stay in the backing and level 0 uploads them.
    [Fact]
    public void MappedAgainBeforeItsInvalidationUnderAWritableBuffer_DoesNotDownloadItsOlderBytes()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = MapThenUnmapYoteiTail(harness, 0x5A);
        harness.Worker.Run(() => Assert.NotNull(harness.Cache.ObtainBuffer(address, YoteiChainSize, isWritten: false).Buffer));
        var tail = YoteiMappedSpan(harness) - YoteiMapped;
        Assert.True(harness.Memory.TryMapBacked(address + YoteiMapped, tail, YoteiMapped, GuestPageProtection.Read | GuestPageProtection.Write, out _));
        var bytes = new byte[tail];
        Array.Fill(bytes, (byte)0x77);
        Assert.True(harness.Memory.TryWriteBacking(address + YoteiMapped, bytes));
        harness.Worker.Run(() => Assert.NotNull(harness.Cache.ObtainBuffer(address, YoteiChainSize, isWritten: true).Buffer));

        var request = YoteiStreamedTexture(address);
        var image = harness.Images.Owner(harness.Acquire(ref request))!;
        var backing = new byte[tail];
        Assert.True(harness.Memory.TryReadBacking(address + YoteiMapped, backing));
        Assert.All(backing, value => Assert.Equal(0x77, value));
        AssertRemappedLevelZero(ReadBc4Level(harness, image, 0));
        Assert.All(ReadBc4Level(harness, image, 1), value => Assert.Equal(0x5A, value));
    }

    // Level 0 after the game mapped +0xC0000 onwards again with 0x77: its first 0x15000 bytes (+0xAB000..+0xC0000) stayed
    // mapped with 0x5A, the rest is the new bytes, none of it the zeros a buffer staged while it was unmapped.
    private static void AssertRemappedLevelZero(byte[] level)
    {
        Assert.Equal(0x15000, level.Count(value => value == 0x5A));
        Assert.Equal(level.Length - 0x15000, level.Count(value => value == 0x77));
    }

    // Maps one more of the given ranges (filled with one value) each time the upload asks again whether the whole read
    // range is backed: a guest thread mapping one streamed-in layer between each staging pass and its recheck.
    private sealed class MapOneRangePerCheckBacking(IGuestBackedSpace inner) : IGuestBackedSpace
    {
        public ulong TriggerAddress;
        public ulong TriggerSize;
        public readonly List<(ulong Address, ulong Size, ulong BackingOffset)> Ranges = [];
        public byte MapValue;
        public int Checks;
        public int Mapped;

        public bool TryHoldRange(ulong address, ulong size) => inner.TryHoldRange(address, size);
        public bool TryHoldRangeAtOrAbove(ulong searchStart, ulong size, ulong alignment, out ulong address) =>
            inner.TryHoldRangeAtOrAbove(searchStart, size, alignment, out address);
        public bool TryMapBacked(ulong address, ulong size, ulong backingOffset, GuestPageProtection protection, out HostViewFailure failure) =>
            inner.TryMapBacked(address, size, backingOffset, protection, out failure);
        public bool TryUnmapBacked(ulong address, ulong size) => inner.TryUnmapBacked(address, size);
        public bool TryClearBacking(ulong offset, ulong size) => inner.TryClearBacking(offset, size);
        public bool IsBackedView(ulong address) => inner.IsBackedView(address);
        public bool TryWriteBacking(ulong address, ReadOnlySpan<byte> data) => inner.TryWriteBacking(address, data);
        public bool TryReadBacking(ulong address, Span<byte> data) => inner.TryReadBacking(address, data);
        public bool TryGetMappingBounds(ulong address, out ulong begin, out ulong end) => inner.TryGetMappingBounds(address, out begin, out end);

        public bool IsBackedRange(ulong address, ulong size)
        {
            if (TriggerSize != 0 && address == TriggerAddress && size == TriggerSize && Checks++ > 0 && Mapped < Ranges.Count)
            {
                var (mapAddress, mapSize, backingOffset) = Ranges[Mapped++];
                Assert.True(inner.TryMapBacked(mapAddress, mapSize, backingOffset, GuestPageProtection.Read | GuestPageProtection.Write, out _));
                var bytes = new byte[mapSize];
                Array.Fill(bytes, MapValue);
                Assert.True(inner.TryWriteBacking(mapAddress, bytes));
            }

            return inner.IsBackedRange(address, size);
        }
    }

    // A 10-layer array of the game's chain with level 0 of every layer unmapped; the game maps one layer's level 0 back
    // between each staging pass and its recheck. Ten legitimate changes (more than the old limit of 8) end with the whole chain backed: the upload
    // takes the whole chain and does not give up after a fixed number of passes.
    [Fact]
    public void ArrayRemappedOneLayerPerPass_UploadsTheWholeChain()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        const uint layers = 10;
        MapOneRangePerCheckBacking? backing = null;
        using var harness = new CacheHarness(_vulkan, memory => backing = new MapOneRangePerCheckBacking(memory));
        static ImageRequest ArrayTexture(ulong address) => ImageRequestBuilders.Texture(
            RegisterWords.Texture(address, GuestPixelFormat.Bc4UNorm, 2048, 2048, GuestImageType.Color2DArray, GuestTileMode.Standard4KB,
                baseLevel: 0, lastLevel: 11, maxMip: 11, layers: layers),
            StreamedShape with { Arrayed = true }).Request;
        var description = ArrayTexture(0x1_0000_0000).Description;
        Assert.Equal(layers * YoteiChainSize, description.Data.Size);
        var granule = harness.Granularity;
        var span = (description.Data.Size + granule - 1) / granule * granule;
        var address = harness.MapBacked(span, GuestPageProtection.Read | GuestPageProtection.Write);
        var fill = new byte[description.Data.Size];
        Array.Fill(fill, (byte)0x5A);
        harness.Write(address, fill);

        // Inside level 0 of each layer (layer stride = one chain; the level's size counts every layer), granule aligned;
        // the harness's first map is at backing 0.
        var levelSize = description.MipLayout[0].Size / layers;
        Assert.Equal(0x200000UL, levelSize);
        for (var layer = 0UL; layer < layers; layer++)
        {
            var levelBegin = layer * YoteiChainSize + description.MipLayout[0].Offset;
            var begin = (levelBegin + granule - 1) / granule * granule;
            var end = (levelBegin + levelSize) / granule * granule;
            Assert.True(begin < end);
            UnmapRange(harness, address + begin, end - begin);
            backing!.Ranges.Add((address + begin, end - begin, begin));
        }

        backing!.TriggerAddress = address;
        backing.TriggerSize = description.Data.Size;
        backing.MapValue = 0x77;

        var request = ArrayTexture(address);
        var image = harness.Images.Owner(harness.Acquire(ref request))!;
        Assert.Equal((int)layers, backing.Mapped);
        for (var layer = 0u; layer < layers; layer++)
        {
            var level0 = ReadBc4Level(harness, image, 0, layer);
            Assert.All(level0, value => Assert.True(value is 0x77 or 0x5A, $"layer {layer} level 0 byte 0x{value:X2}"));
            Assert.Contains((byte)0x77, level0);
            Assert.All(ReadBc4Level(harness, image, 1, layer), value => Assert.Equal(0x5A, value));
        }
    }
}
