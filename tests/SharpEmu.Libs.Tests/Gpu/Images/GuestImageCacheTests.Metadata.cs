// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Buffers;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using Silk.NET.Vulkan;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;

namespace SharpEmu.Libs.Tests.Gpu.Images;

// Surface metadata registration, the pending DCC state and compressed surfaces.
public sealed partial class GuestImageCacheTests
{
    [Fact]
    public void MetadataLookBackFindsLongRangesAcrossLaterEntriesAndGrowth()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x200000, ReadWrite);
        var metadata = address + 0x10000;
        harness.Images.RegisterDccMetadataForTest(metadata, 0x10000);
        for (ulong offset = 0x100; offset < 0x10000; offset += 0x100)
            harness.Images.RegisterHtileMetadataForTest(metadata + offset);
        Assert.True(harness.Images.OverlapsDccMetadata(metadata + 0xffff, 1));
        Assert.False(harness.Images.OverlapsDccMetadata(metadata + 0x10000, 1));
        harness.ImageStore.MarkCpuWrite(metadata + 0xfff8, 8);
        Assert.False(harness.Images.IsMetadata(metadata));
        Assert.True(harness.Images.IsMetadata(metadata + 0xff00));
        harness.Images.RegisterDccMetadataForTest(metadata, 0x20000);
        Assert.True(harness.Images.OverlapsDccMetadata(metadata + 0x1ffff, 1));
        harness.ImageStore.MarkCpuWrite(metadata + 0x1ffff, 1);
        Assert.False(harness.Images.IsMetadata(metadata));
        harness.Shutdown();
    }

    // A kernel that reads and rewrites a whole depth HTile in place clears it (Ghost of Yotei's water shadow maps,
    // cs 0xB25B01FF1361E795); a rewrite of part of it, or of memory that is not HTile, is not taken.
    [Fact]
    public void RewrittenHtile_IsClearedOnlyWhenTheWriteCoversIt()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x20000, ReadWrite);
        var metadataAddress = address + 0x10000;
        var depth = LinearRequest(address + 0x4000, 4, Format.D32Sfloat,
            GuestPixelFormat.Bits32Float, GuestImageType.Color2D, new Extent3D(1, 1, 1), 1, 4, 1);
        depth = AsDepthTarget(depth, Format.D32Sfloat);
        depth.Description.Metadata.Kind = MetadataKind.Htile;
        depth.Description.Metadata.Range = new GuestSpan(metadataAddress, 0x100);
        depth.Description.HtileClearMask = 0;
        var depthIdentifier = harness.Acquire(ref depth);
        harness.Worker.Run(() => harness.Images.AcquireDepthTargetView(depthIdentifier, depth));
        Assert.False(harness.Images.IsMetadataCleared(metadataAddress, 0));

        Assert.False(harness.Images.ClearRewrittenHtile(metadataAddress, 0x80));
        Assert.False(harness.Images.IsMetadataCleared(metadataAddress, 0));
        Assert.False(harness.Images.ClearRewrittenHtile(address + 0x8000, 0x100));
        Assert.True(harness.Images.ClearRewrittenHtile(metadataAddress, 0x100));
        Assert.True(harness.Images.IsMetadataCleared(metadataAddress, 0));
        harness.Shutdown();
    }

    // A rewrite clear is the newest clear of the HTile whether or not a masked clear was pending before it: a later write
    // of the HTile's bytes (the rewrite's own words reaching guest memory) treats it the same either way.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RewrittenHtile_ClearOutlivesAMaskedClearPendingBeforeIt(bool maskedBefore)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x20000, ReadWrite);
        var metadataAddress = address + 0x10000;
        var depth = AsDepthTarget(LinearRequest(address + 0x4000, 4, Format.D32Sfloat,
            GuestPixelFormat.Bits32Float, GuestImageType.Color2D, new Extent3D(1, 1, 1), 1, 4, 1), Format.D32Sfloat);
        depth.Description.Metadata.Kind = MetadataKind.Htile;
        depth.Description.Metadata.Range = new GuestSpan(metadataAddress, 0x100);
        depth.Description.HtileClearMask = 0;
        var depthIdentifier = harness.Acquire(ref depth);
        harness.Worker.Run(() => harness.Images.AcquireDepthTargetView(depthIdentifier, depth));
        if (maskedBefore)
        {
            harness.Images.NoteMaskedHtileDepthClear(metadataAddress, 0x100, 1f);
            Assert.True(harness.Images.IsMetadataCleared(metadataAddress, 0));
        }

        Assert.True(harness.Images.ClearRewrittenHtile(metadataAddress, 0x100));
        harness.Images.NoteMetadataBytesWritten(metadataAddress, sizeof(uint));
        Assert.True(harness.Images.IsMetadataCleared(metadataAddress, 0));
        harness.Shutdown();
    }

    [Theory]
    [InlineData(0x10000ul)]
    [InlineData(0x200000ul)]
    public void CpuWrite_InvalidatesComputedDccRange(ulong metadataOffset)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(metadataOffset + 0x10000, ReadWrite);
        var metadataAddress = address + metadataOffset;
        var color = AsColorTarget(LinearRequest(address + 0x4000, 4, Format.R8G8B8A8Srgb,
            GuestPixelFormat.Bits8_8_8_8Srgb, GuestImageType.Color2D, new Extent3D(1, 1, 1), 1, 4, 1));
        color.Description.Metadata.Kind = MetadataKind.Dcc;
        color.Description.Metadata.Range = new GuestSpan(metadataAddress, 0);
        color.Description.TileMode = GuestTileMode.RenderTarget;
        var metadataSize = color.Description.DccSliceSize * color.Description.TransferLayers;
        Assert.True(metadataSize > 8);
        harness.Images.RegisterDccMetadataForTest(metadataAddress, metadataSize);
        Assert.True(harness.Images.IsMetadata(metadataAddress));
        harness.ImageStore.MarkCpuWrite(metadataAddress + metadataSize, 8);
        Assert.True(harness.Images.IsMetadata(metadataAddress));
        harness.ImageStore.MarkCpuWrite(metadataAddress + metadataSize / 2, 8);
        Assert.False(harness.Images.IsMetadata(metadataAddress));
        harness.Shutdown();
    }

    [Theory]
    [InlineData(0x10000ul)]
    [InlineData(0x200000ul)]
    public void CpuWrite_InvalidatesMetadataWithoutDeletingItsImageOrReplacement(ulong metadataOffset)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(metadataOffset + 0x10000, ReadWrite);
        var metadataAddress = address + metadataOffset;
        var depth = LinearRequest(address + 0x4000, 4, Format.D32Sfloat,
            GuestPixelFormat.Bits32Float, GuestImageType.Color2D, new Extent3D(1, 1, 1), 1, 4, 1);
        depth = AsDepthTarget(depth, Format.D32Sfloat);
        depth.Description.Metadata.Kind = MetadataKind.Htile;
        depth.Description.Metadata.Range = new GuestSpan(metadataAddress, 0x100);
        var depthIdentifier = harness.Acquire(ref depth);
        Assert.True(harness.Images.ClearMetadata(metadataAddress));

        harness.ImageStore.MarkCpuWrite(metadataAddress + 0x100, 8);
        Assert.True(harness.Images.IsMetadataCleared(metadataAddress, 0));
        harness.ImageStore.MarkCpuWrite(metadataAddress + 0x80, 8);
        Assert.False(harness.Images.IsMetadata(metadataAddress));
        Assert.False(harness.Images.IsMetadataCleared(metadataAddress, 0));
        Assert.True(harness.Image(depthIdentifier).Registered);
        Assert.True(harness.Image(depthIdentifier).IsGpuModified);

        harness.Worker.Run(() => harness.Images.AcquireDepthTargetView(depthIdentifier, depth));
        Assert.True(harness.Images.IsMetadata(metadataAddress));
        Assert.False(harness.Images.IsMetadataCleared(metadataAddress, 0));
        harness.ImageStore.MarkCpuWrite(metadataAddress + 0x80, 8);

        var color = LinearRequest(address + 0x8000, 4, Format.R8G8B8A8Srgb,
            GuestPixelFormat.Bits8_8_8_8Srgb, GuestImageType.Color2D, new Extent3D(1, 1, 1), 1, 4, 1);
        color = AsColorTarget(color);
        color.Description.Metadata.Kind = MetadataKind.Dcc;
        // A zero range size selects deferred metadata registration.
        color.Description.Metadata.Range = new GuestSpan(metadataAddress, 0);
        color.Description.Metadata.Compression = DisplayCompression.Dcc256_256_0;
        harness.Acquire(ref color);
        Assert.False(harness.Images.IsMetadataCleared(metadataAddress, 0));
        Assert.False(harness.Images.ClearMetadata(metadataAddress));

        harness.Worker.Run(() =>
        {
            harness.Image(depthIdentifier).ClearGpuModified();
            harness.Images.DeleteImageForTest(depthIdentifier);
        });
        Assert.True(harness.Images.IsMetadata(metadataAddress));
        Assert.True(harness.Images.TryAbsorbDccFill(metadataAddress, 0x100, 0xc0c0c0c0u));
        harness.Shutdown();
    }

    // A depth target whose HTile lands where a color target kept its DCC ends that use: the HTile takes the
    // address, and deleting the color target later leaves it.
    [Fact]
    public void DepthTarget_ReplacesTheDccOfAnotherSurfaceAtItsHtileAddress()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x20000, ReadWrite);
        var metadataAddress = address + 0x10000;
        var color = AsColorTarget(LinearRequest(address + 0x4000, 4, Format.R8G8B8A8Srgb,
            GuestPixelFormat.Bits8_8_8_8Srgb, GuestImageType.Color2D, new Extent3D(1, 1, 1), 1, 4, 1));
        color.Description.Metadata.Kind = MetadataKind.Dcc;
        // A zero range size selects deferred metadata registration.
        color.Description.Metadata.Range = new GuestSpan(metadataAddress, 0);
        color.Description.Metadata.Compression = DisplayCompression.Dcc256_256_0;
        color.Description.TileMode = GuestTileMode.RenderTarget;
        var colorIdentifier = harness.Acquire(ref color);
        Assert.True(harness.Images.OverlapsDccMetadata(metadataAddress, 1));

        var depth = AsDepthTarget(LinearRequest(address + 0x8000, 4, Format.D32Sfloat,
            GuestPixelFormat.Bits32Float, GuestImageType.Color2D, new Extent3D(1, 1, 1), 1, 4, 1), Format.D32Sfloat);
        depth.Description.Metadata.Kind = MetadataKind.Htile;
        depth.Description.Metadata.Range = new GuestSpan(metadataAddress, 0x100);
        harness.Acquire(ref depth);

        Assert.True(harness.Images.IsMetadata(metadataAddress));
        Assert.False(harness.Images.OverlapsDccMetadata(metadataAddress, 1));
        Assert.True(harness.Images.IsMetadataCleared(metadataAddress, 0));
        harness.Worker.Run(() =>
        {
            harness.Image(colorIdentifier).ClearGpuModified();
            harness.Images.DeleteImageForTest(colorIdentifier);
        });
        Assert.True(harness.Images.IsMetadata(metadataAddress));
        Assert.True(harness.Images.ClearMetadata(metadataAddress));
        harness.Shutdown();
    }

    [Fact]
    public void MaskedHtileClear_TracksFullRangeUntilDepthUseOrRewrite()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x20000, ReadWrite);
        var metadataAddress = address + 0x10000;
        var depth = AsDepthTarget(LinearRequest(address, 4, Format.D32Sfloat,
            GuestPixelFormat.Bits32Float, GuestImageType.Color2D, new Extent3D(1, 1, 1), 1, 4, 1), Format.D32Sfloat);
        depth.Description.Metadata.Kind = MetadataKind.Htile;
        depth.Description.Metadata.Range = new GuestSpan(metadataAddress, 0x8000);

        harness.Images.NoteMaskedHtileDepthClear(metadataAddress, 0x8000, 1f);
        Assert.False(harness.Images.IsMetadata(metadataAddress));
        var image = harness.Acquire(ref depth);
        var metadata = harness.Image(image).MetadataRegistration!;
        Assert.True(metadata.MaskedDepthClear);
        Assert.False(metadata.HasDepthClearValue);
        Assert.True(harness.Images.IsMetadataCleared(metadataAddress, 0));
        Assert.True(harness.Images.SetMetadataSlice(metadataAddress, 0, false));
        Assert.False(harness.Images.IsMetadataCleared(metadataAddress, 0));

        harness.Images.NoteMaskedHtileDepthClear(metadataAddress, 0x4000, 0f);
        Assert.False(harness.Images.IsMetadataCleared(metadataAddress, 0));
        harness.Images.NoteMaskedHtileDepthClear(metadataAddress, 0x8000, 0f);
        Assert.True(harness.Images.IsMetadataCleared(metadataAddress, 0));
        harness.Images.NoteMetadataBytesWritten(metadataAddress + 0x4000, sizeof(uint));
        Assert.False(harness.Images.IsMetadataCleared(metadataAddress, 0));
        harness.Shutdown();
    }

    // A DCC fill seen before its target leaves a pending registration, and a write over the fill's range leaves
    // it unknown. A depth target that takes the address as its HTile drops the pending DCC state either way, so
    // it starts as at an address nothing registered.
    [Fact]
    public void DepthTarget_StartsAsNewOverAPendingDccFillAWriteLeftUnknown()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x20000, ReadWrite);
        var metadataAddress = address + 0x10000;
        Assert.False(harness.Images.TryAbsorbDccFill(metadataAddress, 0x100, 0));
        Assert.False(harness.ImageStore.MarkCpuWrite(metadataAddress, 8));

        var depth = AsDepthTarget(LinearRequest(address + 0x8000, 4, Format.D32Sfloat,
            GuestPixelFormat.Bits32Float, GuestImageType.Color2D, new Extent3D(1, 1, 1), 1, 4, 1), Format.D32Sfloat);
        depth.Description.Metadata.Kind = MetadataKind.Htile;
        depth.Description.Metadata.Range = new GuestSpan(metadataAddress, 0x100);
        harness.Acquire(ref depth);

        Assert.True(harness.Images.IsMetadataCleared(metadataAddress, 0));
        harness.Shutdown();
    }

    // The guest can clear an HTile before the first bind of its depth target, or before the next one at an address that other
    // memory used in between. The words count as HTile then, whatever they would mean as DCC keys.
    [Theory]
    [InlineData(0x00000000u, 3, "", 0b111u)]
    [InlineData(0xfffc00f0u, 3, "", 0b111u)]
    [InlineData(0x00000000u, 1, "", 0b001u)]
    [InlineData(0xffffffffu, 3, "", 0u)]
    [InlineData(0xfffffff1u, 3, "", 0b111u)]
    [InlineData(0x00000000u, 3, "image", 0b111u)]
    [InlineData(0x00000000u, 3, "color target", 0b111u)]
    [InlineData(0x00000000u, 3, "write", 0b011u)]
    public void AnHtileFilledBeforeItsBindIsClear(uint word, uint layers, string also, uint clear)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x20000, ReadWrite);
        var metadata = address + 0x10000;
        const uint layer = 0x1000;
        harness.Write(metadata, Enumerable.Repeat((byte)0xff, 3 * (int)layer).ToArray());
        if (also == "image")
        {
            var image = LinearRequest(metadata, 0x4000, Format.R32Uint, GuestPixelFormat.Bits32UInt, GuestImageType.Color2D, new Extent3D(64, 64, 1), 1, 4, 1);
            harness.Acquire(ref image);
        }
        else if (also == "color target")
        {
            var color = AsColorTarget(LinearRequest(address + 0x8000, 4, Format.R8G8B8A8Unorm, GuestPixelFormat.Bits8_8_8_8UNorm,
                GuestImageType.Color2D, new Extent3D(1, 1, 1), 1, 4, 1));
            color.Description.Metadata.Kind = MetadataKind.Dcc;
            color.Description.Metadata.Range = new GuestSpan(metadata, layer);
            color.Description.Metadata.NativeColorClear = true;
            var target = harness.Acquire(ref color);
            harness.Worker.Run(() => harness.Images.ApplyNativeColorClear(target, color));
        }

        Assert.False(harness.Images.TryAbsorbDccFill(metadata, layers * layer, word));
        harness.Worker.Run(() => harness.Cache.FillDccMetadata(metadata, layers * layer, word));
        if (also == "write")
        {
            harness.Write(metadata + 3 * layer - 4, [0xff, 0xff, 0xff, 0xff]);
            harness.ImageStore.MarkCpuWrite(metadata + 3 * layer - 4, 4);
        }

        var depth = HtileDepth(address, metadata, 3);
        depth.Description.Metadata.Range = new GuestSpan(metadata, 3 * layer);
        depth.Description.HtileClearMask = 0;
        harness.Acquire(ref depth);

        Assert.Equal(clear, Enumerable.Range(0, 3).Aggregate(0u, (mask, slice) => mask | (harness.Images.IsMetadataCleared(metadata, (uint)slice) ? 1u << slice : 0)));
        // A compressed tile whose depth bounds are both 1 has that depth, whatever the bind clears to.
        Assert.Equal(word == 0xfffffff1u ? 1f : null, harness.Images.FixedHtileClear(metadata, 2));
        harness.Shutdown();
    }

    // A color target whose DCC lands where a depth target kept its HTile takes the address the same way.
    [Fact]
    public void ColorTarget_ReplacesTheHtileOfAnotherSurfaceAtItsDccAddress()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x20000, ReadWrite);
        var metadataAddress = address + 0x10000;
        var depth = AsDepthTarget(LinearRequest(address + 0x8000, 4, Format.D32Sfloat,
            GuestPixelFormat.Bits32Float, GuestImageType.Color2D, new Extent3D(1, 1, 1), 1, 4, 1), Format.D32Sfloat);
        depth.Description.Metadata.Kind = MetadataKind.Htile;
        depth.Description.Metadata.Range = new GuestSpan(metadataAddress, 0x100);
        harness.Acquire(ref depth);
        Assert.True(harness.Images.ClearMetadata(metadataAddress));

        var color = AsColorTarget(LinearRequest(address + 0x4000, 4, Format.R8G8B8A8Srgb,
            GuestPixelFormat.Bits8_8_8_8Srgb, GuestImageType.Color2D, new Extent3D(1, 1, 1), 1, 4, 1));
        color.Description.Metadata.Kind = MetadataKind.Dcc;
        // A zero range size selects deferred metadata registration.
        color.Description.Metadata.Range = new GuestSpan(metadataAddress, 0);
        color.Description.Metadata.Compression = DisplayCompression.Dcc256_256_0;
        color.Description.TileMode = GuestTileMode.RenderTarget;
        harness.Acquire(ref color);

        Assert.True(harness.Images.OverlapsDccMetadata(metadataAddress, 1));
        Assert.False(harness.Images.IsMetadataCleared(metadataAddress, 0));
        Assert.False(harness.Images.ClearMetadata(metadataAddress));
        harness.Shutdown();
    }

    [Fact]
    public void CpuWriteInvalidatesTheExpandedPendingDccFill()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x300000, ReadWrite);
        var metadataAddress = address + 0x200000;
        Assert.False(harness.Images.TryAbsorbDccFill(metadataAddress, 0x100, 0xc0c0c0c0u));
        Assert.False(harness.Images.TryAbsorbDccFill(metadataAddress, 0x300, 0xc0c0c0c0u));
        Assert.False(harness.ImageStore.MarkCpuWrite(metadataAddress + 0x200, 8));

        var color = LinearRequest(address, 4, Format.R8G8B8A8Srgb,
            GuestPixelFormat.Bits8_8_8_8Srgb, GuestImageType.Color2D, new Extent3D(1, 1, 1), 1, 4, 1);
        color = AsColorTarget(color);
        color.Description.Metadata.Kind = MetadataKind.Dcc;
        // Keep this request on the deferred fill path.
        color.Description.Metadata.Range = new GuestSpan(metadataAddress, 0);
        color.Description.Metadata.Compression = DisplayCompression.Dcc256_256_0;
        harness.Acquire(ref color);
        Assert.True(harness.Images.IsMetadata(metadataAddress));
        Assert.False(harness.Images.IsMetadataCleared(metadataAddress, 0));
    }

    [Fact]
    public void ClearStateChanges_AreSeenOnlyForTheirAddress()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var cleared = address + 0x1000;
        var untouched = address + 0x2000;
        harness.Images.RegisterHtileMetadataForTest(cleared);
        harness.Images.RegisterHtileMetadataForTest(untouched);
        var generation = harness.Images.MetadataGeneration;
        Assert.True(harness.Images.MetadataUnchangedSinceForTest(generation, cleared));

        Assert.True(harness.Images.ClearMetadata(cleared));
        Assert.False(harness.Images.MetadataUnchangedSinceForTest(generation, cleared));
        Assert.True(harness.Images.MetadataUnchangedSinceForTest(generation, untouched));

        generation = harness.Images.MetadataGeneration;
        Assert.True(harness.Images.SetMetadataSlice(untouched, 0, true));
        Assert.False(harness.Images.MetadataUnchangedSinceForTest(generation, untouched));
        Assert.True(harness.Images.MetadataUnchangedSinceForTest(generation, cleared));
        harness.Shutdown();
    }

    [Fact]
    public void HtileEntries_ReportRegisteredAndClearedState()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        ulong[] entries = [address + 0x1f00, address + 0x2000, address + 0x2100];
        foreach (var entry in entries)
        {
            harness.Images.RegisterHtileMetadataForTest(entry);
            Assert.True(harness.Images.IsMetadata(entry));
            Assert.False(harness.Images.IsMetadataCleared(entry, 0));
        }

        Assert.True(harness.Images.ClearMetadata(entries[2]));
        Assert.True(harness.Images.IsMetadataCleared(entries[2], 0, out var fill));
        Assert.Equal(0xffffffffu, fill);
        Assert.False(harness.Images.IsMetadataCleared(entries[0], 0));
        // HTile tracks slices past 31 too (a depth array of more than 32 layers).
        Assert.True(harness.Images.IsMetadataCleared(entries[2], 35));
        Assert.False(harness.Images.IsMetadataCleared(entries[0], 35));
        Assert.True(harness.Images.SetMetadataSlice(entries[2], 35, false));
        Assert.False(harness.Images.IsMetadataCleared(entries[2], 35));
        Assert.True(harness.Images.IsMetadataCleared(entries[2], 34));
        Assert.False(harness.Images.IsMetadata(address + 0x3000));
        Assert.False(harness.Images.ClearMetadata(address + 0x3000));
        harness.Shutdown();
    }

    [Fact]
    public void PendingDccAndHtile_StayApart()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x20000, ReadWrite);
        var metadataA = address + 0x13000;
        var metadataB = address + 0x13100;

        ImageRequest MetadataDepth(ulong data, ulong metadata)
        {
            var request = LinearRequest(data, 4, Format.D32Sfloat, GuestPixelFormat.Bits32Float, GuestImageType.Color2D, new Extent3D(1, 1, 1), 1, 4, 1);
            request = AsDepthTarget(request, Format.D32Sfloat);
            request.Description.Metadata.Kind = MetadataKind.Htile;
            request.Description.Metadata.Range = new GuestSpan(metadata, 0x80);
            return request;
        }

        var depthA = MetadataDepth(address + 0x12000, metadataA);
        var depthB = MetadataDepth(address + 0x12100, metadataB);
        depthA.Description.HtileClearMask = 0;
        var depthAId = harness.Find(ref depthA);
        var depthBId = harness.Find(ref depthB);
        Assert.False(harness.Images.TryAbsorbDccFill(metadataA, 0x80, 0));
        Assert.False(harness.Images.IsMetadata(metadataA));

        var localA = depthA;
        var localB = depthB;
        harness.Worker.Run(() =>
        {
            Assert.NotEqual(0UL, harness.Images.AcquireDepthTargetView(depthAId, localA).Handle);
            Assert.NotEqual(0UL, harness.Images.AcquireDepthTargetView(depthBId, localB).Handle);
        });
        // The fill put zero into the HTile before its first bind, which reads as a clear.
        Assert.True(harness.Images.IsMetadataCleared(metadataA, 0));
        Assert.True(harness.Images.ClearMetadata(metadataA));
        Assert.True(harness.Images.ClearMetadata(metadataB));

        var alias = LinearRequest(metadataA, 4, Format.R32Sfloat, GuestPixelFormat.Bits32Float, GuestImageType.Color2D, new Extent3D(1, 1, 1), 1, 4, 1);
        alias = AsColorTarget(alias);
        var aliasId = harness.Acquire(ref alias, exactFormat: true);
        Assert.True(aliasId.IsValid);
        Assert.True(harness.Image(depthAId).IsGpuModified);
        Assert.True(harness.Image(depthBId).IsGpuModified);
        Assert.True(harness.Images.IsMetadata(metadataA));
        Assert.True(harness.Images.IsMetadataCleared(metadataA, 0));
        Assert.True(harness.Images.IsMetadata(metadataB));
        Assert.True(harness.Images.IsMetadataCleared(metadataB, 0));

        Assert.True(harness.Images.SetMetadataSlice(metadataA, 0, false));
        Assert.False(harness.Images.TryAbsorbDccFill(metadataA, 0x80, 0));
        Assert.False(harness.Images.IsMetadataCleared(metadataA, 0));
        Assert.True(harness.Images.SetMetadataSlice(metadataB, 0, true));
        Assert.True(harness.Images.IsMetadataCleared(metadataB, 0));
        Assert.True(harness.Images.SetMetadataSlice(metadataB, 0, false));
        Assert.False(harness.Images.IsMetadataCleared(metadataB, 0));
        harness.Worker.Run(() => harness.Cache.FillBuffer(metadataB, 4, 0, isGds: false));
        Assert.True(harness.Images.IsMetadataCleared(metadataB, 0));
        harness.Shutdown();
    }

    // A fill seen before its target leaves its range known as DCC metadata, so the next fill of it
    // runs on the host and the range stays CPU-readable.
    [Fact]
    public void APendingDccFill_MarksItsRangeAsDccMetadata()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var fatal = new FatalScope();
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x20000, ReadWrite);
        var metadata = address + 0x10000;
        Assert.False(harness.Images.OverlapsDccMetadata(metadata, 0x100));

        Assert.False(harness.Images.TryAbsorbDccFill(metadata, 0x100, 0x00000000u));

        Assert.True(harness.Images.OverlapsDccMetadata(metadata + 0x80, 0x10));
        Assert.False(harness.Images.OverlapsDccMetadata(metadata + 0x100, 0x10));
    }

    [Fact]
    public void DccFills_RemainGuestProducersUntilDescriptorDiscovery()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x20000, ReadWrite);
        var metadata = address + 0x10000;
        harness.Write(metadata, Bytes(0x11223344u));
        Assert.False(harness.Images.TryAbsorbDccFill(metadata, 0x1000, 0x20202020u));
        Assert.False(harness.Images.IsMetadata(metadata));
        Assert.False(harness.Images.TryAbsorbDccFill(metadata, 0x1000, 0x40404040u));

        harness.Write(address + 0xc000, Bytes(0x55667788u));
        var target = LinearRequest(address + 0xc000, 4, Format.R8G8B8A8Srgb, GuestPixelFormat.Bits8_8_8_8Srgb, GuestImageType.Color2D, new Extent3D(1, 1, 1), 1, 4, 1);
        target = AsColorTarget(target);
        target.Description.Metadata.Kind = MetadataKind.Dcc;
        target.Description.Metadata.Range = new GuestSpan(metadata, 0x1000);
        target.Description.Metadata.Compression = DisplayCompression.Dcc256_256_0;
        var targetId = harness.Acquire(ref target);
        Assert.False(harness.Images.IsMetadata(metadata));
        Assert.False(harness.Images.IsMetadataCleared(metadata, 0));
        Assert.Equal(0x11223344u, harness.ReadUInt32(metadata));
        Assert.False(harness.Images.TryAbsorbDccFill(metadata, 0x1000, 0x01010101u));
        Assert.False(harness.Images.TryAbsorbDccFill(metadata, 0x1000, 0xc0c0c0c0u));
        Assert.False(harness.Images.IsMetadataCleared(metadata, 5));
        Assert.Equal(0x11223344u, harness.ReadUInt32(metadata));
        Assert.False(harness.Images.ClearMetadata(metadata));

        // A compressed target rejects readback and read claims but keeps GPU ownership.
        Assert.Equal(0x55667788u, harness.ReadUInt32(address + 0xc000));
        Assert.True(harness.Image(targetId).IsGpuModified);
        Assert.False(harness.Worker.Run(() => harness.Images.TryDownloadForTest(targetId)));
        Assert.True(harness.Image(targetId).IsGpuModified);
        Assert.False(harness.Image(targetId).IsBufferModified);
        var video = target;
        video.Role = ImageRole.DisplaySurface;
        video.View = video.View with { Usage = ImageUsageFlags.SampledBit };
        var videoId = harness.Find(ref video);
        var videoImage = harness.Image(videoId);
        Assert.Equal(targetId, videoId);
        Assert.False(videoImage.Binding.IsBound);
        Assert.False(videoImage.Binding.IsTarget);
        Assert.False(videoImage.Binding.NeedsRebind);
        Assert.False(videoImage.Uses.VideoOut);

        var depth = LinearRequest(address + 0xe000, 4, Format.D32Sfloat, GuestPixelFormat.Bits32Float, GuestImageType.Color2D, new Extent3D(1, 1, 1), 1, 4, 1);
        depth = AsDepthTarget(depth, Format.D32Sfloat);
        depth.Description.Metadata.Kind = MetadataKind.Htile;
        depth.Description.Metadata.Range = new GuestSpan(metadata, 0x100);
        var depthId = harness.Find(ref depth);
        var depthLocal = depth;
        harness.Worker.Run(() => Assert.NotEqual(
            0UL,
            harness.Images.AcquireDepthTargetView(depthId, depthLocal).Handle));
        Assert.True(harness.Images.IsMetadata(metadata));
        harness.Shutdown();
    }

    [Fact]
    public void DccVolumeOverThirtyTwoSlices_MaterializesAndConsumesEveryUniformSlice()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x80000, ReadWrite);
        var imageAddress = address + 0x1000;
        var metadataAddress = address + 0x10000;
        const uint depth = 64;
        const ulong metadataSliceSize = 0x1000;
        var metadataBytes = new byte[checked((int)(depth * metadataSliceSize))];
        Array.Fill(metadataBytes, (byte)0xc0);
        harness.Write(metadataAddress, metadataBytes);

        const uint width = 4;
        const uint height = 4;
        var imageSize = (ulong)width * height * depth * 4;
        var target = LinearRequest(
            imageAddress,
            imageSize,
            Format.R8G8B8A8Unorm,
            GuestPixelFormat.Bits8_8_8_8UNorm,
            GuestImageType.Color3D,
            new Extent3D(width, height, depth),
            1,
            4,
            1);
        target = AsColorTarget(target);
        target.View = target.View with
        {
            Type = ImageViewType.Type2DArray,
            BaseLayer = 0,
            LayerCount = depth,
        };
        target.Description.Metadata.Kind = MetadataKind.Dcc;
        target.Description.Metadata.Range = new GuestSpan(metadataAddress, depth * metadataSliceSize);
        target.Description.Metadata.DccAlphaMsb = true;

        Assert.False(harness.Images.TryAbsorbDccFill(
            metadataAddress,
            depth * metadataSliceSize,
            0xc0c0c0c0u));
        var targetId = harness.Find(ref target);
        harness.Finish();

        Assert.True(targetId.IsValid);
        Assert.Equal(uint.MaxValue, harness.ReadUInt32(metadataAddress));
        Assert.Equal(uint.MaxValue, harness.ReadUInt32(metadataAddress + 31 * metadataSliceSize));
        Assert.Equal(uint.MaxValue, harness.ReadUInt32(metadataAddress + 32 * metadataSliceSize));
        Assert.Equal(uint.MaxValue, harness.ReadUInt32(metadataAddress + (depth - 1) * metadataSliceSize));
        Assert.False(harness.Images.IsMetadataCleared(metadataAddress, 0));
        Assert.False(harness.Images.IsMetadataCleared(metadataAddress, 31));
        Assert.False(harness.Images.IsMetadataCleared(metadataAddress, 32));
        harness.Shutdown();
    }

    [Fact]
    public void SelflossShapeDccVolume_HandlesOneHundredTwentyEightSlicesIndependently()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x140000, ReadWrite);
        var imageAddress = address + 0x1000;
        var metadataAddress = address + 0x20000;
        const uint depth = 128;
        const ulong metadataSliceSize = 0x2000;
        var metadataBytes = new byte[checked((int)(depth * metadataSliceSize))];
        Array.Fill(metadataBytes, (byte)0xc0);
        const uint mixedSlice = 73;
        Array.Fill(
            metadataBytes,
            (byte)0x55,
            checked((int)(mixedSlice * metadataSliceSize + 1)),
            checked((int)metadataSliceSize - 1));
        harness.Write(metadataAddress, metadataBytes);

        const uint width = 4;
        const uint height = 4;
        var imageSize = (ulong)width * height * depth * 8;
        var texture = LinearRequest(
            imageAddress,
            imageSize,
            Format.R16G16B16A16Sfloat,
            GuestPixelFormat.Bits16_16_16_16Float,
            GuestImageType.Color3D,
            new Extent3D(width, height, depth),
            1,
            8,
            1);
        texture.Description.Metadata.Kind = MetadataKind.Dcc;
        texture.Description.Metadata.Range = new GuestSpan(
            metadataAddress,
            depth * metadataSliceSize);
        texture.Description.Metadata.DccAlphaMsb = true;

        var textureId = harness.Find(ref texture);
        harness.Finish();

        Assert.True(textureId.IsValid);
        Assert.Equal(uint.MaxValue, harness.ReadUInt32(metadataAddress));
        Assert.Equal(
            0x555555c0u,
            harness.ReadUInt32(metadataAddress + mixedSlice * metadataSliceSize));
        Assert.Equal(
            uint.MaxValue,
            harness.ReadUInt32(metadataAddress + (depth - 1) * metadataSliceSize));
        Assert.False(harness.Images.IsMetadata(metadataAddress));
        harness.Shutdown();
    }

    [Fact]
    public void DccMetadataScan_RejectsAMismatchBeyondTheFirstPooledChunk()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x50000, ReadWrite);
        var imageAddress = address + 0x1000;
        var metadataAddress = address + 0x10000;
        const uint layers = 2;
        const ulong metadataSliceSize = 0x11000;
        var metadataBytes = new byte[checked((int)(layers * metadataSliceSize))];
        Array.Fill(metadataBytes, (byte)0xc0);
        metadataBytes[^1] = 0x55;
        harness.Write(metadataAddress, metadataBytes);

        const uint width = 4;
        const uint height = 4;
        var texture = LinearRequest(
            imageAddress,
            (ulong)width * height * layers * 4,
            Format.R8G8B8A8Unorm,
            GuestPixelFormat.Bits8_8_8_8UNorm,
            GuestImageType.Color2D,
            new Extent3D(width, height, 1),
            layers,
            4,
            1);
        texture.Description.Metadata.Kind = MetadataKind.Dcc;
        texture.Description.Metadata.Range = new GuestSpan(
            metadataAddress,
            layers * metadataSliceSize);
        texture.Description.Metadata.DccAlphaMsb = true;

        var textureId = harness.Find(ref texture);
        harness.Finish();

        Assert.True(textureId.IsValid);
        Assert.Equal(uint.MaxValue, harness.ReadUInt32(metadataAddress));
        Assert.Equal(0xc0c0c0c0u, harness.ReadUInt32(metadataAddress + metadataSliceSize));
        Assert.Equal(0x55, harness.Read(metadataAddress + 2 * metadataSliceSize - 1, 1)[0]);
        harness.Shutdown();
    }

    // A layer that a texture grew into a mip chain is still looked up as a one-level color target every frame. Its metadata slice lies outside
    // the image's range or, as in a packed allocation, inside it behind the first level.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DccClear_ReachesAOneLevelColorTargetOfAnImageThatHasAMipChain(bool metadataInsideTheImage)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x20000, ReadWrite);
        var imageAddress = address + 0x1000;
        var metadataAddress = address + (metadataInsideTheImage ? 0x3000UL : 0x10000UL);
        var secondLevelOffset = metadataInsideTheImage ? 0x4000UL : 32UL;
        const ulong metadataSliceSize = 0x1000;
        // 0x40 is the fast-clear code of (0, 0, 0, 1).
        harness.Write(metadataAddress, Enumerable.Repeat((byte)0x40, (int)metadataSliceSize).ToArray());

        var chain = LinearRequest(imageAddress, secondLevelOffset + 8, Format.R16G16B16A16Sfloat, GuestPixelFormat.Bits16_16_16_16Float, GuestImageType.Color2D, new Extent3D(2, 2, 1), 1, 8, 1);
        chain.Description.Resources = new SubresourceCount(2, 1);
        chain.Description.MipLayout[0] = new MipLevelLayout { Offset = 0, Size = 32, Pitch = 2, Height = 2 };
        chain.Description.MipLayout[1] = new MipLevelLayout { Offset = secondLevelOffset, Size = 8, Pitch = 1, Height = 1 };
        chain.View = chain.View with { LevelCount = 2 };
        var chainId = harness.Find(ref chain);

        var target = AsColorTarget(chain);
        target.Description.Resources = new SubresourceCount(1, 1);
        target.View = target.View with { LevelCount = 1 };
        target.Description.Metadata.Kind = MetadataKind.Dcc;
        target.Description.Metadata.Range = new GuestSpan(metadataAddress, metadataSliceSize);
        target.Description.Metadata.DccAlphaMsb = true;
        var targetId = harness.Find(ref target);
        Assert.Equal(chainId, targetId);

        // The fill that consumes the code is the emulator's own write to the metadata slice; the image it has just cleared keeps its contents.
        Assert.False(harness.Image(targetId).IsBufferModified);
        var local = target;
        harness.Worker.Run(() => harness.Images.AcquireColorTargetView(targetId, local));
        harness.Finish();

        var opaqueBlack = Enumerable.Range(0, 4).SelectMany(_ => new byte[] { 0, 0, 0, 0, 0, 0, 0, 0x3c }).ToArray();
        Assert.Equal(opaqueBlack, harness.ReadImageBytes(harness.Image(targetId)));
        harness.Shutdown();
    }

    private const ulong LateClearSliceSize = 0x1000;
    private static readonly byte[] LateClearUntouched = [0, 0, 0, 0];
    // 0x40 is the fast-clear code of (0, 0, 0, 1).
    private static readonly byte[] LateClearCleared = [0, 0, 0, 0xff];

    // A 1x1 color target with one DCC slice of uncompressed keys (0xff), in a format a display surface takes too. A color
    // target starts with no guest upload: its contents are zero until something writes it.
    private static (SharpEmu.Libs.Gpu.Buffers.ResourceSlotIdentifier Target, ImageRequest Request, ulong Metadata) LateClearTarget(
        CacheHarness harness)
    {
        var address = harness.MapBacked(0x20000, ReadWrite);
        var metadata = address + 0x10000;
        harness.Write(metadata, Enumerable.Repeat((byte)0xff, (int)LateClearSliceSize).ToArray());
        var target = AsColorTarget(LinearRequest(address + 0xc000, 4, Format.R8G8B8A8Srgb, GuestPixelFormat.Bits8_8_8_8Srgb,
            GuestImageType.Color2D, new Extent3D(1, 1, 1), 1, 4, 1));
        target.Description.Metadata.Kind = MetadataKind.Dcc;
        target.Description.Metadata.Range = new GuestSpan(metadata, LateClearSliceSize);
        target.Description.Metadata.DccAlphaMsb = true;
        var targetId = harness.Find(ref target);
        harness.Finish();
        Assert.Equal(LateClearUntouched, harness.ReadImageBytes(harness.Image(targetId)));
        return (targetId, target, metadata);
    }

    private static void FillLateClearKeys(CacheHarness harness, ulong metadata) =>
        harness.Worker.Run(() => harness.Cache.FillDccMetadata(metadata, LateClearSliceSize, 0x40404040));

    // Host fills of clear keys over other memory, each recorded as the target's own fill is.
    private static void FillUnrelatedDccKeys(CacheHarness harness, int count)
    {
        var unrelated = harness.MapBacked(0x10000, ReadWrite);
        harness.Worker.Run(() =>
        {
            for (var fill = 0; fill < count; fill++)
            {
                harness.Cache.FillDccMetadata(unrelated + (ulong)fill * 0x100, 0x100, 0x40404040);
            }
        });
    }

    private static byte[] LookUp(CacheHarness harness, SharpEmu.Libs.Gpu.Buffers.ResourceSlotIdentifier targetId, ImageRequest request)
    {
        Assert.Equal(targetId, harness.Find(ref request));
        harness.Finish();
        return harness.ReadImageBytes(harness.Image(targetId));
    }

    // A fast clear stands for the surface when its keys were written. Keys a host fill wrote before a GPU write to the
    // surface are consumed without a clear at the next lookup: clearing then would erase that write (a pass that wrote the
    // surface after the game's fast clear, then a later pass's lookup), however many other fills came between. Keys written
    // after the GPU write still clear it.
    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 0)]
    [InlineData(true, 100)]
    [InlineData(false, 100)]
    public void DccKeysFilledBeforeAGpuWrite_DoNotEraseIt(bool gpuWriteAfterKeys, int unrelatedFills)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var (targetId, target, metadata) = LateClearTarget(harness);
        if (gpuWriteAfterKeys)
        {
            FillLateClearKeys(harness, metadata);
            harness.Image(targetId).MarkGpuModified();
        }
        else
        {
            harness.Image(targetId).MarkGpuModified();
            FillLateClearKeys(harness, metadata);
        }

        FillUnrelatedDccKeys(harness, unrelatedFills);

        // The next lookup reads the keys and materializes (or, being late, only consumes) the clear.
        Assert.Equal(gpuWriteAfterKeys ? LateClearUntouched : LateClearCleared, LookUp(harness, targetId, target));
        Assert.False(harness.Images.TryReadGuestDccClear(metadata, LateClearSliceSize, 0, out _, out _));
        harness.Shutdown();
    }

    // Keys the CPU stores after the GPU wrote the surface are a newer fast clear than that write: the next lookup clears
    // the surface, although a host fill wrote the earlier keys before the GPU write.
    [Fact]
    public void DccKeysTheCpuRewritesAfterAGpuWrite_ClearTheSurface()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var (targetId, target, metadata) = LateClearTarget(harness);
        FillLateClearKeys(harness, metadata);
        harness.Image(targetId).MarkGpuModified();

        // The tracker reports the first store on the page only.
        harness.Write(metadata, Enumerable.Repeat((byte)0x40, (int)LateClearSliceSize).ToArray());
        harness.ImageStore.MarkCpuWrite(metadata + 0x800, 8);

        Assert.Equal(LateClearCleared, LookUp(harness, targetId, target));
        harness.Shutdown();
    }

    // A display surface keeps its keys, so every lookup reads them again: keys filled before the GPU drew the surface stay
    // late at each lookup, also after many other fills, and never clear the frame it shows.
    [Fact]
    public void DccKeysOfADisplaySurfaceFilledBeforeAGpuWrite_StayLateAtEveryLookup()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var (targetId, target, metadata) = LateClearTarget(harness);
        FillLateClearKeys(harness, metadata);
        harness.Image(targetId).MarkGpuModified();
        var display = target;
        display.Role = ImageRole.DisplaySurface;
        display.View = display.View with { Usage = ImageUsageFlags.SampledBit };

        Assert.Equal(LateClearUntouched, LookUp(harness, targetId, display));
        Assert.True(harness.Images.TryReadGuestDccClear(metadata, LateClearSliceSize, 0, out _, out _));
        FillUnrelatedDccKeys(harness, 100);
        Assert.Equal(LateClearUntouched, LookUp(harness, targetId, display));
        Assert.True(harness.Images.TryReadGuestDccClear(metadata, LateClearSliceSize, 0, out _, out _));
        harness.Shutdown();
    }

    // One host fill writes the keys of both layers. The clear of the first layer is a GPU write to the surface but not one
    // made after the fill, so the second layer is cleared too.
    [Fact]
    public void DccKeysOfOneHostFillOverTwoLayers_ClearBothLayers()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x20000, ReadWrite);
        var metadata = address + 0x10000;
        harness.Write(metadata, Enumerable.Repeat((byte)0xff, (int)(2 * LateClearSliceSize)).ToArray());
        var target = AsColorTarget(LinearRequest(address + 0xc000, 8, Format.R8G8B8A8Srgb, GuestPixelFormat.Bits8_8_8_8Srgb,
            GuestImageType.Color2D, new Extent3D(1, 1, 1), 2, 4, 1));
        target.Description.Metadata.Kind = MetadataKind.Dcc;
        target.Description.Metadata.Range = new GuestSpan(metadata, 2 * LateClearSliceSize);
        target.Description.Metadata.DccAlphaMsb = true;
        var targetId = harness.Find(ref target);
        harness.Finish();
        Assert.Equal(LateClearUntouched.Concat(LateClearUntouched).ToArray(), harness.ReadImageBytes(harness.Image(targetId)));

        harness.Worker.Run(() => harness.Cache.FillDccMetadata(metadata, 2 * LateClearSliceSize, 0x40404040));
        Assert.Equal(LateClearCleared.Concat(LateClearCleared).ToArray(), LookUp(harness, targetId, target));
        harness.Shutdown();
    }

    // One host fill writes the keys of both layers, and each layer is then looked up on its own. A clear or a draw dates the
    // layer it writes alone: the clear of the first layer (or a draw to it after the fill, whose output its lookup keeps)
    // does not make the second layer's keys late, so the second layer is cleared at its own lookup.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [InlineData(false, true)]
    public void DccKeysOfOneHostFillOverTwoLayers_ClearEachLayerAtItsOwnLookup(bool drawFirstLayer, bool clearsFirstLayerNatively = false)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x20000, ReadWrite);
        var metadata = address + 0x10000;
        harness.Write(metadata, Enumerable.Repeat((byte)0xff, (int)(2 * LateClearSliceSize)).ToArray());
        var target = AsColorTarget(LinearRequest(address + 0xc000, 8, Format.R8G8B8A8Srgb, GuestPixelFormat.Bits8_8_8_8Srgb,
            GuestImageType.Color2D, new Extent3D(1, 1, 1), 2, 4, 1));
        target.Description.Metadata.Kind = MetadataKind.Dcc;
        target.Description.Metadata.Range = new GuestSpan(metadata, 2 * LateClearSliceSize);
        target.Description.Metadata.DccAlphaMsb = true;
        var targetId = harness.Find(ref target);
        harness.Finish();
        ImageRequest Layer(uint layer)
        {
            var request = target;
            request.View = request.View with { BaseLayer = layer, LayerCount = 1 };
            return request;
        }

        harness.Worker.Run(() => harness.Cache.FillDccMetadata(metadata, 2 * LateClearSliceSize, 0x40404040));
        if (drawFirstLayer)
        {
            var first = Layer(0);
            harness.Worker.Run(() => harness.Images.AcquireColorTargetView(targetId, first));
        }

        if (clearsFirstLayerNatively)
        {
            var first = Layer(0);
            first.Description.Metadata.NativeColorClear = true;
            harness.Worker.Run(() => harness.Images.ApplyNativeColorClear(targetId, first));
        }

        var firstLayer = drawFirstLayer ? LateClearUntouched : LateClearCleared;
        Assert.Equal(firstLayer.Concat(LateClearUntouched).ToArray(), LookUp(harness, targetId, Layer(0)));
        Assert.Equal(firstLayer.Concat(LateClearCleared).ToArray(), LookUp(harness, targetId, Layer(1)));
        harness.Shutdown();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GuestDccMetadataFilledOnTheGpu_IsDownloadedWhenTheTargetIsSampled(bool storage)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        const ulong SliceSize = 0x1000;
        var address = harness.MapBacked(0x20000, ReadWrite);
        var metadata = address + 0x10000;
        var sampled = LinearRequest(address + 0xc000, 4, Format.R8G8B8A8Unorm, GuestPixelFormat.Bits8_8_8_8UNorm, GuestImageType.Color2D, new Extent3D(1, 1, 1), 1, 4, 1);
        var target = AsColorTarget(sampled);
        var targetId = harness.Find(ref target);
        var image = harness.Image(targetId);
        image.Description.TileMode = GuestTileMode.RenderTarget;
        image.Description.Metadata.Kind = MetadataKind.Dcc;
        image.Description.Metadata.Range = new GuestSpan(metadata, SliceSize);
        Assert.Equal(SliceSize, image.Description.DccSliceSize);
        harness.Write(metadata, Enumerable.Repeat((byte)0x55, (int)SliceSize).ToArray());
        harness.Worker.Run(() =>
        {
            Assert.NotNull(harness.Cache.ObtainBuffer(metadata, SliceSize, isWritten: true).Buffer);
            harness.Cache.FillBuffer(metadata, SliceSize, 0, isGds: false);
        });
        Assert.True(harness.Cache.HasGpuDirtyBytes(metadata, SliceSize));
        Assert.False(harness.Images.TryReadGuestDccClear(metadata, SliceSize, 0, out _, out _));

        sampled.Description.TileMode = GuestTileMode.RenderTarget;
        if (storage)
        {
            sampled = AsStorage(sampled);
        }

        Assert.Equal(targetId, harness.Find(ref sampled));
        Assert.False(harness.Cache.HasGpuDirtyBytes(metadata, SliceSize));
        Assert.True(harness.Images.TryReadGuestDccClear(metadata, SliceSize, 0, out _, out var code));
        Assert.Equal(0x00, code);
        harness.Shutdown();
    }

    [Theory]
    [InlineData(64u)]
    [InlineData(65u)]
    public void DccVolume_TracksAndConsumesEverySlice(uint depth)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x100000, ReadWrite);
        var metadata = address + 0x80000;
        Assert.False(harness.Images.TryAbsorbDccFill(metadata, depth * 4096ul, 0x40404040));
        var target = AsColorTarget(LinearRequest(address, depth * 4ul, Format.R8G8B8A8Unorm,
            GuestPixelFormat.Bits8_8_8_8UNorm, GuestImageType.Color3D, new Extent3D(1, 1, depth), 1, 4, 1));
        target.View = target.View with { Type = ImageViewType.Type2DArray, LayerCount = depth };
        target.Description.Metadata.Kind = MetadataKind.Dcc;
        // Test deferred slice state without consuming native metadata bytes.
        target.Description.Metadata.Range = new GuestSpan(metadata, 0);
        harness.Acquire(ref target);
        for (uint slice = 0; slice < depth; slice++)
        {
            Assert.True(harness.Images.IsMetadataCleared(metadata, slice, out var fill));
            Assert.Equal(0x40404040u, fill);
        }
        Assert.False(harness.Images.IsMetadataCleared(metadata, depth));
        Assert.False(harness.Images.SetMetadataSlice(metadata, depth, false));
        for (uint slice = 0; slice < depth; slice++)
            Assert.True(harness.Images.SetMetadataSlice(metadata, slice, false));
        for (uint slice = 0; slice < depth; slice++)
            Assert.False(harness.Images.IsMetadataCleared(metadata, slice));
        Assert.True(harness.Images.TryAbsorbDccFill(metadata, depth * 4096ul, 0x40404040));
        Assert.True(harness.Images.IsMetadataCleared(metadata, depth - 1));
        harness.Shutdown();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DccDescriptor_SynchronizesMetadataOnAnImageFoundWithoutIt(bool native)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        const ulong SliceSize = 0x1000;
        var address = harness.MapBacked(0x20000, ReadWrite);
        var metadata = address + 0x10000;
        var plain = LinearRequest(address + 0xc000, 4, Format.R8G8B8A8Unorm, GuestPixelFormat.Bits8_8_8_8UNorm, GuestImageType.Color2D, new Extent3D(1, 1, 1), 1, 4, 1);
        var imageId = harness.Find(ref plain);
        var image = harness.Image(imageId);
        image.Description.TileMode = GuestTileMode.RenderTarget;
        Assert.Equal(MetadataKind.None, image.Description.Metadata.Kind);
        harness.Write(metadata, Enumerable.Repeat((byte)0x55, (int)SliceSize).ToArray());
        harness.Worker.Run(() =>
        {
            Assert.NotNull(harness.Cache.ObtainBuffer(metadata, SliceSize, isWritten: true).Buffer);
            harness.Cache.FillBuffer(metadata, SliceSize, 0, isGds: false);
        });
        Assert.True(harness.Cache.HasGpuDirtyBytes(metadata, SliceSize));

        var compressed = plain;
        compressed.Description.TileMode = GuestTileMode.RenderTarget;
        compressed.Description.Metadata.Kind = MetadataKind.Dcc;
        compressed.Description.Metadata.Range = new GuestSpan(metadata, native ? SliceSize : 0);
        Assert.Equal(imageId, harness.Find(ref compressed));
        Assert.Equal(MetadataKind.Dcc, image.Description.Metadata.Kind);
        Assert.Equal(metadata, image.Description.Metadata.Range.Address);
        Assert.Equal(SliceSize, image.Description.DccSliceSize);
        Assert.False(harness.Cache.HasGpuDirtyBytes(metadata, SliceSize));
        harness.Finish();
        Assert.Equal(native ? uint.MaxValue : 0u, harness.ReadUInt32(metadata));
        Assert.Equal(!native, harness.Images.TryReadGuestDccClear(metadata, SliceSize, 0, out _, out _));
        harness.Shutdown();
    }

    [Fact]
    public void GuestDccClear_ReadsOnlyUniformClearSlices()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        const ulong SliceSize = 0x2000;
        var metadata = harness.MapBacked(0x10000, ReadWrite);
        harness.Write(metadata, Enumerable.Repeat((byte)0x80, (int)SliceSize).ToArray());
        harness.Write(metadata + SliceSize, Enumerable.Repeat((byte)0x00, (int)SliceSize).ToArray());
        var mixed = Enumerable.Repeat((byte)0x40, (int)SliceSize).ToArray();
        mixed[^1] = 0xff;
        harness.Write(metadata + 2 * SliceSize, mixed);
        harness.Write(metadata + 3 * SliceSize, Enumerable.Repeat((byte)0xff, (int)SliceSize).ToArray());

        Assert.True(harness.Images.TryReadGuestDccClear(metadata, SliceSize, 0, out var slice, out var code));
        Assert.Equal(metadata, slice);
        Assert.Equal(0x80, code);
        Assert.True(harness.Images.TryReadGuestDccClear(metadata, SliceSize, 1, out slice, out code));
        Assert.Equal(metadata + SliceSize, slice);
        Assert.Equal(0x00, code);
        Assert.False(harness.Images.TryReadGuestDccClear(metadata, SliceSize, 2, out _, out _));
        Assert.False(harness.Images.TryReadGuestDccClear(metadata, SliceSize, 3, out _, out _));
        Assert.False(harness.Images.TryReadGuestDccClear(metadata, 0, 0, out _, out _));

        harness.Worker.Run(() => harness.Cache.FillBuffer(metadata, SliceSize, uint.MaxValue, isGds: false));
        Assert.False(harness.Images.TryReadGuestDccClear(metadata, SliceSize, 0, out _, out _));
        Assert.True(harness.Images.TryReadGuestDccClear(metadata, SliceSize, 1, out _, out _));
        harness.Shutdown();
    }

    [Fact]
    public void GpuDccFill_IsReadableWithoutSynchronization()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        const ulong SliceSize = 0x2000;
        var memory = harness.MapBacked(0x20000, ReadWrite);
        var metadata = memory + 0x4000;
        var plain = memory + 0x10000;
        harness.Write(metadata, Enumerable.Repeat((byte)0xff, (int)SliceSize).ToArray());
        harness.Write(plain, Enumerable.Repeat((byte)0xff, (int)SliceSize).ToArray());
        harness.Images.RegisterDccMetadataForTest(metadata, SliceSize);
        harness.Worker.Run(() =>
        {
            _ = harness.Cache.ObtainBuffer(metadata, SliceSize, isWritten: true);
            _ = harness.Cache.ObtainBuffer(plain, SliceSize, isWritten: true);
        });
        Assert.True(harness.Cache.HasGpuDirtyBytes(metadata, SliceSize));
        Assert.True(harness.Cache.HasGpuDirtyBytes(plain, SliceSize));

        harness.Worker.Run(() =>
        {
            harness.Cache.FillBuffer(metadata, SliceSize, 0x00000000, isGds: false);
            harness.Cache.FillBuffer(plain, SliceSize, 0x00000000, isGds: false);
        });

        Assert.False(harness.Cache.HasGpuDirtyBytes(metadata, SliceSize));
        Assert.True(harness.Images.TryReadGuestDccClear(metadata, SliceSize, 0, out _, out var code));
        Assert.Equal(0x00, code);
        Assert.True(harness.Cache.HasGpuDirtyBytes(plain, SliceSize));
        harness.Shutdown();
    }

    // The pages inside a filled range are clean after it; a page it shares with another GPU-written
    // range keeps that range's state.
    [Fact]
    public void DirtyDccFill_KeepsASharedBoundaryPageDirty()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        const ulong Page = SharpEmu.HLE.GpuMemory.TrackerLayout.PageBytes;
        var memory = harness.MapBacked(8 * Page, ReadWrite);
        var metadata = memory + Page + Page / 2;
        var size = 3 * Page;
        var neighbour = metadata - 0x100;
        harness.Images.RegisterDccMetadataForTest(metadata, size);
        harness.Worker.Run(() =>
        {
            _ = harness.Cache.ObtainBuffer(neighbour, 0x100, isWritten: true);
            _ = harness.Cache.ObtainBuffer(metadata, size, isWritten: true);
        });

        harness.Worker.Run(() => harness.Cache.FillBuffer(metadata, size, 0x00000000, isGds: false));

        Assert.False(harness.Cache.HasGpuDirtyBytes(metadata, size));
        Assert.False(harness.Cache.HasGpuDirtyPages(memory + 2 * Page, 2 * Page));
        Assert.False(harness.Cache.HasGpuDirtyPages(memory + 4 * Page, Page));
        Assert.True(harness.Cache.HasGpuDirtyPages(memory + Page, Page));
        Assert.True(harness.Cache.HasGpuDirtyBytes(neighbour, 0x100));
        harness.Shutdown();
    }

    // A worker records a slice segment before the render thread runs an earlier stream item that writes DCC clear keys into
    // guest memory (a compute clear the host turned into a fill). The segment found no keys, so the surface's metadata must
    // read as changed at its join; otherwise the segment writes the surface over its pending clear and the next lookup
    // clears the new contents. A fill of a code that clears nothing (0xFF, the consumed state) changes nothing.
    [Fact]
    public void HostDccClearKeyFill_ChangesOverlappingMetadataForSliceJoins()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        const ulong SliceSize = 0x2000;
        var memory = harness.MapBacked(0x10000, ReadWrite);
        var metadata = memory + 0x4000;
        var unrelated = memory + 0xA000;
        harness.Write(metadata, Enumerable.Repeat((byte)0xff, (int)SliceSize).ToArray());
        harness.Images.RegisterDccMetadataForTest(metadata, SliceSize);
        var generation = harness.Images.MetadataGeneration;

        harness.Worker.Run(() => harness.Cache.FillDccMetadata(metadata, SliceSize, 0xFFFFFFFFu));
        Assert.True(harness.Images.MetadataUnchangedSinceForTest(generation, metadata, SliceSize));

        harness.Worker.Run(() => harness.Cache.FillDccMetadata(metadata, SliceSize, 0u));
        Assert.True(harness.Images.TryReadGuestDccClear(metadata, SliceSize, 0, out _, out var code));
        Assert.Equal(0x00, code);
        Assert.False(harness.Images.MetadataUnchangedSinceForTest(generation, metadata, SliceSize));
        // A request that names the metadata without its size still covers its first byte.
        Assert.False(harness.Images.MetadataUnchangedSinceForTest(generation, metadata));
        Assert.True(harness.Images.MetadataUnchangedSinceForTest(generation, unrelated, SliceSize));

        // A write inside the range, not at its start, changes it too.
        generation = harness.Images.MetadataGeneration;
        harness.Images.NoteMetadataBytesWritten(metadata + 0x1000, 0x400);
        Assert.False(harness.Images.MetadataUnchangedSinceForTest(generation, metadata, SliceSize));
        Assert.True(harness.Images.MetadataUnchangedSinceForTest(generation, unrelated, SliceSize));
        harness.Shutdown();
    }

    [Fact]
    public void CleanDccFill_WritesBothCopiesWithoutMarkingTheGpuCopyNewer()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        const ulong SliceSize = 0x2000;
        var metadata = harness.MapBacked(0x10000, ReadWrite) + 0x4000;
        harness.Write(metadata, Enumerable.Repeat((byte)0xff, (int)SliceSize).ToArray());
        harness.Images.RegisterDccMetadataForTest(metadata, SliceSize);
        _ = harness.Worker.Run(() => harness.Cache.ObtainBuffer(metadata, SliceSize, isWritten: false));

        harness.Worker.Run(() => harness.Cache.FillDccMetadata(metadata, SliceSize, 0x20202020));

        Assert.False(harness.Cache.HasGpuDirtyBytes(metadata, SliceSize));
        Assert.False(harness.Cache.HasGpuDirtyPages(metadata, SliceSize));
        Assert.True(harness.Images.TryReadGuestDccClear(metadata, SliceSize, 0, out _, out var code));
        Assert.Equal(0x20, code);
        harness.Finish();
        var (after, afterOffset) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(metadata, SliceSize, isWritten: false));
        Assert.Equal(Enumerable.Repeat((byte)0x20, 16), harness.ReadBack(after, afterOffset + SliceSize - 16, 16));
        harness.Shutdown();
    }

    // Keys the host writes into guest memory are a write: earlier GPU writes over the range publish first, as for any fill,
    // or one landing later puts older keys back over consumed ones and the slice clears again over newer contents.
    [Fact]
    public void CleanDccFill_PublishesEarlierWritesBeforeItsKeys()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        const ulong SliceSize = 0x2000;
        var metadata = harness.MapBacked(0x10000, ReadWrite) + 0x4000;
        harness.Write(metadata, Enumerable.Repeat((byte)0x20, (int)SliceSize).ToArray());
        harness.Images.RegisterDccMetadataForTest(metadata, SliceSize);
        _ = harness.Worker.Run(() => harness.Cache.ObtainBuffer(metadata, SliceSize, isWritten: false));
        var keysAtWrite = new List<byte>();
        harness.Cache.CompleteGuestPublications = (address, size, access) =>
        {
            if (access == SharpEmu.Libs.Gpu.Buffers.GuestBufferCache.PublicationAccess.Write &&
                address <= metadata && metadata + SliceSize <= address + size)
            {
                Span<byte> key = stackalloc byte[1];
                Assert.True(harness.Memory.TryReadBacking(metadata, key));
                keysAtWrite.Add(key[0]);
            }
        };

        harness.Worker.Run(() => harness.Cache.FillDccMetadata(metadata, SliceSize, uint.MaxValue));

        Assert.Equal(new byte[] { 0x20 }, keysAtWrite);
        Span<byte> consumed = stackalloc byte[16];
        Assert.True(harness.Memory.TryReadBacking(metadata + SliceSize - 16, consumed));
        Assert.Equal(Enumerable.Repeat((byte)0xff, 16), consumed.ToArray());
        harness.Shutdown();
    }

    // A published fill over an image that takes it as its clear still writes guest memory: the next metadata inspection
    // reads the consumed keys there.
    [Fact]
    public void ConsumedDccKeysOverAnImageThatTakesTheFillReachGuestMemory()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        const ulong Size = 0x10000;
        var address = harness.MapBacked(0x20000, ReadWrite);
        harness.Write(address, Enumerable.Repeat((byte)0x20, (int)Size).ToArray());
        var image = Color32(address, (uint)(Size / 4));
        harness.Acquire(ref image);
        Assert.True(harness.Worker.Run(() => harness.Images.TryClearImageFromBuffer(address, Size, 0x20202020u)));

        harness.Worker.Run(() => harness.Cache.FillDccMetadata(address, Size, uint.MaxValue));

        Assert.False(harness.Cache.HasGpuDirtyBytes(address, Size));
        var keys = new byte[16];
        Assert.True(harness.Memory.TryReadBacking(address, keys));
        Assert.Equal(Enumerable.Repeat((byte)0xff, 16), keys);
        Assert.True(harness.Memory.TryReadBacking(address + Size - 16, keys));
        Assert.Equal(Enumerable.Repeat((byte)0xff, 16), keys);
        harness.Shutdown();
    }

    [Fact]
    public void Unregister_DropsMetadataInTheRange()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        harness.Images.RegisterHtileMetadataForTest(address + 0x1000);
        harness.Images.RegisterHtileMetadataForTest(address + 0x3000);
        harness.Worker.Run(() => harness.ImageStore.Unregister(address, 0x2000));
        Assert.False(harness.Images.IsMetadata(address + 0x1000));
        Assert.True(harness.Images.IsMetadata(address + 0x3000));
        harness.Shutdown();
    }

    private static ImageViewDescription LayerView(uint baseLayer, uint layerCount, ImageViewType type = ImageViewType.Type2D) =>
        ImageViewDescription.Default with { Type = type, BaseLayer = baseLayer, LayerCount = layerCount };

    [Fact]
    public void ConsumedClears_PassOnlyTheLayersTheyLeft()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var metadata = address + 0x1000;
        harness.Images.RegisterHtileMetadataForTest(metadata);
        var generation = harness.Images.MetadataGeneration;

        Assert.True(harness.Images.ClearMetadata(metadata));
        Assert.False(harness.Images.ConsumedClearsOnlyForTest(generation, metadata, LayerView(0, 1)));

        Assert.True(harness.Images.SetMetadataSlice(metadata, 0, false));
        Assert.True(harness.Images.ConsumedClearsOnlyForTest(generation, metadata, LayerView(0, 1)));
        // Layer 1 still waits on its clear: a view that covers it, or a 3D view, does not pass.
        Assert.False(harness.Images.ConsumedClearsOnlyForTest(generation, metadata, LayerView(0, 2)));
        Assert.False(harness.Images.ConsumedClearsOnlyForTest(generation, metadata, LayerView(0, 1, ImageViewType.Type3D)));
        harness.Shutdown();
    }

    [Fact]
    public void ConsumedClears_IncludeATrackedDccFill()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var metadata = address + 0x4000;
        harness.Images.RegisterDccMetadataForTest(metadata, 0x1000);
        var generation = harness.Images.MetadataGeneration;
        Assert.True(harness.Images.TryAbsorbDccFill(metadata, 0x1000, 0x00000000u));
        Assert.False(harness.Images.ConsumedClearsOnlyForTest(generation, metadata, LayerView(0, 1)));

        Assert.True(harness.Images.SetMetadataSlice(metadata, 0, false));
        Assert.True(harness.Images.ConsumedClearsOnlyForTest(generation, metadata, LayerView(0, 1)));
        harness.Shutdown();
    }

    [Fact]
    public void PendingDccFill_ReportsOnlyTheCoveredHtileLayer()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x20000, ReadWrite);
        var metadata = address + 0x10000;
        const ulong sliceSize = 0x4000;
        const uint word = 0xfffffff0;
        var depth = HtileDepth(address, metadata, 3);
        depth.Description.Metadata.Range = new GuestSpan(metadata, 3 * sliceSize);
        depth.Description.HtileClearMask = 0;
        harness.Acquire(ref depth);

        var second = metadata + sliceSize;
        Assert.False(harness.Images.TryAbsorbDccFill(second, sliceSize, word));
        harness.Worker.Run(() => harness.Cache.FillDccMetadata(second, sliceSize, word));

        Assert.False(harness.Images.IsMetadataCleared(metadata, 0));
        Assert.True(harness.Images.IsMetadataCleared(metadata, 1));
        Assert.False(harness.Images.IsMetadataCleared(metadata, 2));
        harness.Shutdown();
    }

    [Fact]
    public void ConsumedClears_ChecksTheUpperLayerOfADepthArray()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x20000, ReadWrite);
        var metadata = address + 0x10000;
        var depth = HtileDepth(address, metadata, 36);
        depth.Description.HtileClearMask = 0;
        harness.Acquire(ref depth);
        var generation = harness.Images.MetadataGeneration;
        Assert.True(harness.Images.SetMetadataSlice(metadata, 35, true));
        Assert.False(harness.Images.ConsumedClearsOnlyForTest(generation, metadata, LayerView(34, 2)));
        Assert.True(harness.Images.ConsumedClearsOnlyForTest(generation, metadata, LayerView(32, 3)));
        Assert.True(harness.Images.SetMetadataSlice(metadata, 35, false));
        Assert.True(harness.Images.ConsumedClearsOnlyForTest(generation, metadata, LayerView(35, 1)));
        harness.Shutdown();
    }

    [Fact]
    public void ConsumedClears_ExcludeRegistrationsInvalidationsAndAnOverflowedRing()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);

        // A fill seen before its target registers a pending entry.
        var pending = address + 0x1000;
        var generation = harness.Images.MetadataGeneration;
        Assert.False(harness.Images.TryAbsorbDccFill(pending, 0x100, 0xc0c0c0c0u));
        Assert.False(harness.Images.ConsumedClearsOnlyForTest(generation, pending, LayerView(0, 1)));

        // A CPU write over registered DCC metadata invalidates it.
        var dcc = address + 0x4000;
        harness.Images.RegisterDccMetadataForTest(dcc, 0x1000);
        generation = harness.Images.MetadataGeneration;
        harness.ImageStore.MarkCpuWrite(dcc + 0x10, 8);
        Assert.False(harness.Images.IsMetadata(dcc));
        Assert.False(harness.Images.ConsumedClearsOnlyForTest(generation, dcc, LayerView(0, 1)));

        // More events than the ring holds since the segment began.
        var htile = address + 0x8000;
        harness.Images.RegisterHtileMetadataForTest(htile);
        generation = harness.Images.MetadataGeneration;
        for (var index = 0; index < 1100; index++)
        {
            Assert.True(harness.Images.SetMetadataSlice(htile, 0, index % 2 == 0));
        }

        Assert.False(harness.Images.ConsumedClearsOnlyForTest(generation, htile, LayerView(1, 1)));
        harness.Shutdown();
    }
}
