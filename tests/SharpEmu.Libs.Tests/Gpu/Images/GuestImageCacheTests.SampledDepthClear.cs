// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Buffers;
using Silk.NET.Vulkan;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;

namespace SharpEmu.Libs.Tests.Gpu.Images;

// A depth surface the guest clears through its HTile and then samples before binding it as a depth target again.
public sealed partial class GuestImageCacheTests
{
    private static ImageRequest HtileDepth(ulong address, ulong metadataAddress, uint layers)
    {
        var depth = AsDepthTarget(LinearRequest(address, 16 * 4 * layers, Format.D32Sfloat, GuestPixelFormat.Bits32Float,
            GuestImageType.Color2D, new Extent3D(4, 4, 1), layers, 4, 1), Format.D32Sfloat);
        depth.Description.Metadata.Kind = MetadataKind.Htile;
        depth.Description.Metadata.Range = new GuestSpan(metadataAddress, 0x100);
        return depth;
    }

    private static ImageRequest SampledDepth(ImageRequest depth)
    {
        depth.Role = ImageRole.Texture;
        depth.Description.Metadata = default;
        depth.View = depth.View with { Usage = ImageUsageFlags.SampledBit };
        return depth;
    }

    [Fact]
    public void RawUintTexture_ReadsThePendingHtileClearAsFloatBits()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x20000, ReadWrite);
        var depth = HtileDepth(address, address + 0x10000, 1);
        harness.Acquire(ref depth);
        harness.Images.NoteDepthClearValue(address + 0x10000, 0.25f);
        Assert.True(harness.Images.ClearMetadata(address + 0x10000));

        var texture = LinearRequest(address, 64, Format.R32Uint, GuestPixelFormat.Bits32UInt,
            GuestImageType.Color2D, new Extent3D(4, 4, 1), 1, 4, 1);
        var id = harness.Acquire(ref texture);
        Assert.Equal(Format.R32Uint, harness.Image(id).Backing.Format);
        Assert.Equal(Bytes(Enumerable.Repeat(0x3e800000u, 16).ToArray()),
            harness.ReadImageBytes(harness.Image(id), ImageAspectFlags.ColorBit));
        harness.Shutdown();
    }

    [Fact]
    public void SampledDepth_TakesThePendingHtileClearWithTheValueOfItsLastBind()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x20000, ReadWrite);
        var metadataAddress = address + 0x10000;
        var depth = HtileDepth(address, metadataAddress, 1);
        var depthId = harness.Acquire(ref depth);
        harness.Images.NoteDepthClearValue(metadataAddress, 0.25f);
        Assert.True(harness.Images.ClearMetadata(metadataAddress));

        var sampled = SampledDepth(depth);
        Assert.Equal(depthId, harness.Find(ref sampled));
        // The render thread records the clear: a recording worker leaves such a sample to it.
        Assert.False(harness.Images.TryPrepareTextureViewForSlice(depthId, sampled, out _));
        Assert.Equal(depthId, harness.Acquire(ref sampled));

        Assert.False(harness.Images.IsMetadataCleared(metadataAddress, 0));
        Assert.True(harness.Images.TryPrepareTextureViewForSlice(depthId, sampled, out _));
        Assert.Equal(Bytes(Enumerable.Repeat(0.25f, 16).ToArray()), harness.ReadImageBytes(harness.Image(depthId), ImageAspectFlags.DepthBit));
        harness.Shutdown();
    }

    // The guest clears a surface through its HTile and binds it with its stencil plane next: the image that takes over from the
    // depth-only one still loads the clear.
    [Fact]
    public void APendingHtileClearSurvivesTheReplacementOfItsDepthImage()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x40000, ReadWrite);
        var metadataAddress = address + 0x10000;
        var depthOnly = HtileDepth(address, metadataAddress, 1);
        var combined = depthOnly;
        combined.Description.Stencil = new GuestSpan(address + 0x20000, 0x10000);
        combined.Description.PixelFormat = Format.D32SfloatS8Uint;
        combined.View = combined.View with { Format = Format.D32SfloatS8Uint, Aspect = ImageAspectFlags.DepthBit | ImageAspectFlags.StencilBit };
        var depthOnlyId = harness.Acquire(ref depthOnly);
        harness.Images.SetMetadataSlice(metadataAddress, 0, false);
        Assert.True(harness.Images.ClearMetadata(metadataAddress));
        Assert.NotEqual(depthOnlyId, harness.Acquire(ref combined));
        Assert.True(harness.Images.IsMetadataCleared(metadataAddress, 0));
        harness.Shutdown();
    }

    // A title that changes its render size draws the new size into the same memory. The cache deletes the old one later, at any
    // point of a picture: the depth the new one has drawn by then must not be cleared again.
    [Fact]
    public void AConsumedHtileClearOutlivesTheOtherSizeOfTheSurface()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x20000, ReadWrite);
        var metadataAddress = address + 0x10000;
        var small = HtileDepth(address, metadataAddress, 1);
        var large = AsDepthTarget(LinearRequest(address, 256, Format.D32Sfloat, GuestPixelFormat.Bits32Float,
            GuestImageType.Color2D, new Extent3D(8, 8, 1), 1, 4, 1), Format.D32Sfloat);
        large.Description.Metadata = small.Description.Metadata;
        var smallId = harness.Acquire(ref small);
        var largeId = harness.Acquire(ref large);
        Assert.NotEqual(smallId, largeId);
        Assert.True(harness.Images.ClearMetadata(metadataAddress));
        Assert.True(harness.Images.SetMetadataSlice(metadataAddress, 0, false));

        Delete(smallId);
        Assert.Equal(largeId, harness.Acquire(ref large));
        Assert.False(harness.Images.IsMetadataCleared(metadataAddress, 0));

        // The last image takes the registration with it.
        Delete(largeId);
        Assert.False(harness.Images.IsMetadata(metadataAddress));
        harness.Shutdown();

        void Delete(ResourceSlotIdentifier id) => harness.Worker.Run(() =>
        {
            harness.Image(id).ClearGpuModified();
            harness.Images.DeleteImageForTest(id);
        });
    }

    // Both sizes share one registration. A clear of the whole HTile of the smaller one is a whole clear, though the larger one had more.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AWholeHtileClearOfTheSmallerSizeIsTakenBesideTheLargerOne(bool masked)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x40000, ReadWrite);
        var metadataAddress = address + 0x20000;
        var small = HtileDepth(address, metadataAddress, 1);
        small.Description.Metadata.Range = new GuestSpan(metadataAddress, 0x8000);
        var large = AsDepthTarget(LinearRequest(address, 256, Format.D32Sfloat, GuestPixelFormat.Bits32Float,
            GuestImageType.Color2D, new Extent3D(8, 8, 1), 1, 4, 1), Format.D32Sfloat);
        large.Description.Metadata = small.Description.Metadata;
        large.Description.Metadata.Range = new GuestSpan(metadataAddress, 0x10000);
        harness.Acquire(ref large);
        var smallId = harness.Acquire(ref small);
        harness.Images.SetMetadataSlice(metadataAddress, 0, false);

        if (masked) harness.Images.NoteMaskedHtileDepthClear(metadataAddress, 0x8000, 1f);
        else harness.Images.ClearRewrittenHtile(metadataAddress, 0x8000);
        Assert.Equal(smallId, harness.Acquire(ref small));
        Assert.True(harness.Images.IsMetadataCleared(metadataAddress, 0));
        harness.Shutdown();
    }

    // The bits of a color target are no depth. A depth target that a title places in its memory a picture later starts cleared
    // by its HTile, as in unused memory, and does not test against them.
    [Fact]
    public void ADepthTargetInTheMemoryOfAnOlderColorTargetStartsCleared()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x20000, ReadWrite);
        var metadataAddress = address + 0x10000;
        var color = AsColorTarget(LinearRequest(address, 64, Format.A2B10G10R10UnormPack32, GuestPixelFormat.Bits10_10_10_2UNorm,
            GuestImageType.Color2D, new Extent3D(4, 4, 1), 1, 4, 1));
        var colorId = harness.Acquire(ref color);
        for (var picture = 0; picture < 3; picture++) harness.Worker.Run(() => harness.Images.RunGarbageCollector());

        var depth = HtileDepth(address, metadataAddress, 1);
        var depthId = harness.Acquire(ref depth);
        Assert.NotEqual(colorId, depthId);
        Assert.False(harness.Images.Contains(colorId));
        Assert.True(harness.Images.IsMetadataCleared(metadataAddress, 0));
        harness.Shutdown();
    }

    // A color image that takes the surface over writes its memory after the clear: the next depth bind loads those writes and
    // does not clear them.
    [Fact]
    public void APendingHtileClearEndsWithAColorImageOverItsDepthSurface()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x20000, ReadWrite);
        var metadataAddress = address + 0x10000;
        var depth = HtileDepth(address, metadataAddress, 1);
        var depthId = harness.Acquire(ref depth);
        Assert.True(harness.Images.ClearMetadata(metadataAddress));
        var storage = AsStorage(LinearRequest(address, 64, Format.R32Sfloat, GuestPixelFormat.Bits32Float,
            GuestImageType.Color2D, new Extent3D(4, 4, 1), 1, 4, 1));
        Assert.NotEqual(depthId, harness.Acquire(ref storage));
        harness.Acquire(ref depth);
        Assert.True(harness.Images.IsMetadata(metadataAddress));
        Assert.False(harness.Images.IsMetadataCleared(metadataAddress, 0));
        harness.Shutdown();
    }

    // The word of the last HTile fill decides whether its clear covers the stencil (bits 9:8 are 0), an unknown word does not, and
    // the stencil half ends slice by slice, apart from the depth half. A masked clear covers it when it writes that field, and else keeps
    // one that no bind has used. A fill that expands the depth is no clear of the metadata, whatever it does to the stencil.
    [Fact]
    public void AnHtileClearKeepsItsStencilHalfApart()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x20000, ReadWrite);
        var layered = address + 0x10000;
        var images = harness.Images;
        var depth = HtileDepth(address, layered, 3);
        depth.Description.Metadata.Range = new GuestSpan(layered, 0x300);
        bool StencilPending(ulong htile, uint slice) => (images.PendingHtileClears(htile, slice, 1) & ImageAspectFlags.StencilBit) != 0;
        var image = harness.Acquire(ref depth);
        Assert.True(images.IsMetadataCleared(layered, 0));
        Assert.False(StencilPending(layered, 0));

        Assert.True(images.ClearMetadata(layered, 0xFFFC00F0));
        Assert.True(images.SetMetadataSlice(layered, 0, false));
        Assert.True(images.ConsumeStencilClear(layered, 0, 2));
        Assert.False(images.ConsumeStencilClear(layered, 1, 1));
        Assert.True(StencilPending(layered, 2));
        Assert.True(images.ClearMetadata(layered, 0xFFFC03F0));
        Assert.False(StencilPending(layered, 2));
        Assert.True(images.ClearMetadata(layered, 0));
        Assert.True(images.ClearMetadata(layered));
        Assert.False(StencilPending(layered, 2));
        Assert.True(images.IsMetadataCleared(layered, 2));
        Assert.False(images.ClearMetadata(layered, 0xFFFFF00F, depth.Description.Metadata.Range.Size));
        Assert.False(images.IsMetadataCleared(layered, 2));
        Assert.True(StencilPending(layered, 2));

        images.MarkHtileStale(layered, 0, 3, image, 0x100, 0x300, 1f, 0);
        Assert.True(images.ClearMetadata(layered, 0xFFFC03F0, 0x100));
        Assert.True(images.IsMetadataCleared(layered, 0));
        Assert.False(images.IsMetadataCleared(layered, 2));
        Assert.False(StencilPending(layered, 0));
        Assert.True(StencilPending(layered, 2));

        var single = address + 0x18000;
        var one = HtileDepth(address + 0x8000, single, 1);
        images.NoteMaskedHtileDepthClear(single, 0x100, 1f, stencil: true);
        images.NoteMaskedHtileDepthClear(single, 0x100, 0f, stencil: false);
        harness.Acquire(ref one);
        Assert.True(StencilPending(single, 0));
        images.NoteMaskedHtileDepthClear(single, 0x100, 1f, stencil: false);
        Assert.True(StencilPending(single, 0));
        Assert.True(images.ConsumeStencilClear(single, 0, 1));
        images.NoteMaskedHtileDepthClear(single, 0x100, 0f, stencil: false);
        Assert.False(StencilPending(single, 0));
        images.NoteMaskedHtileDepthClear(single, 0x100, 1f, stencil: true);
        Assert.True(StencilPending(single, 0));
        Assert.True(images.SetMetadataSlice(single, 0, false));
        Assert.True(images.ConsumeStencilClear(single, 0, 1));
        images.NoteMaskedHtileDepthClear(single, 0x100, 1f, stencil: false);
        Assert.True(images.IsMetadataCleared(single, 0));
        Assert.False(StencilPending(single, 0));
        harness.Shutdown();
    }

    // A title can clear the memory of another surface that lies where the HTile of an older depth surface did (Ghost of Yotei's
    // second stencil plane). The clear of the HTile is noted, but the fill has to run: it is more than that clear.
    [Theory]
    [InlineData(0x8000u, false, true)]
    [InlineData(0x10000u, false, false)]
    [InlineData(0x8000u, true, false)]
    public void AFillStandsForAnHtileClearOnlyOverTheHtileAlone(uint size, bool image, bool replaced)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x20000, ReadWrite);
        var metadataAddress = address + 0x10000;
        var depth = HtileDepth(address, metadataAddress, 1);
        depth.Description.Metadata.Range = new GuestSpan(metadataAddress, 0x8000);
        harness.Acquire(ref depth);
        Assert.True(harness.Images.SetMetadataSlice(metadataAddress, 0, false));
        if (image)
        {
            var storage = AsStorage(LinearRequest(metadataAddress, 256, Format.R8Unorm, GuestPixelFormat.Bits8UNorm,
                GuestImageType.Color2D, new Extent3D(16, 16, 1), 1, 1, 1));
            harness.Acquire(ref storage);
        }

        Assert.Equal(replaced, harness.Images.ClearMetadata(metadataAddress, 0, size));
        Assert.True(harness.Images.IsMetadataCleared(metadataAddress, 0));
        harness.Shutdown();
    }

    // A rewrite clear replaces a masked clear pending before it: a sample before the next bind reads the value of the last
    // bind (DB_DEPTH_CLEAR 0.25), as after the rewrite alone, not the masked clear's 1.0. A masked clear alone reads 1.0.
    [Theory]
    [InlineData(false, true, 0.25f)]
    [InlineData(true, true, 0.25f)]
    [InlineData(true, false, 1f)]
    public void SampledDepth_TakesARewriteClearWithTheValueOfTheLastBindAfterAMaskedClear(bool maskedBefore, bool rewrite, float expected)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x20000, ReadWrite);
        var metadataAddress = address + 0x10000;
        var depth = HtileDepth(address, metadataAddress, 1);
        var depthId = harness.Acquire(ref depth);
        harness.Images.NoteDepthClearValue(metadataAddress, 0.25f);
        if (maskedBefore)
        {
            harness.Images.NoteMaskedHtileDepthClear(metadataAddress, 0x100, 1f);
            Assert.True(harness.Images.IsMetadataCleared(metadataAddress, 0));
        }

        if (rewrite)
        {
            Assert.True(harness.Images.ClearRewrittenHtile(metadataAddress, 0x100));
            harness.Images.NoteMetadataBytesWritten(metadataAddress, sizeof(uint));
        }

        var sampled = SampledDepth(depth);
        Assert.Equal(depthId, harness.Acquire(ref sampled));
        Assert.True(harness.Images.TryPrepareTextureViewForSlice(depthId, sampled, out _));
        Assert.Equal(Bytes(Enumerable.Repeat(expected, 16).ToArray()), harness.ReadImageBytes(harness.Image(depthId), ImageAspectFlags.DepthBit));
        harness.Shutdown();
    }

    // A fill of the HTile of one layer clears that layer alone, whatever the samples of the target, for a texture read through the HTile, too.
    [Theory]
    [InlineData(1u)]
    [InlineData(2u)]
    public void AnHtileFillClearsTheLayersOfItsSize(uint samples)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x20000, ReadWrite);
        var metadataAddress = address + 0x10000;
        var depth = HtileDepth(address, metadataAddress, 2);
        depth.Description.Samples = samples;
        var image = harness.Image(harness.Acquire(ref depth));
        for (uint layer = 0; layer < 2; layer++) Assert.True(harness.Images.SetMetadataSlice(metadataAddress, layer, false));
        Assert.True(harness.Images.ClearMetadata(metadataAddress, 0xFFFFFFF0, depth.Description.Metadata.Range.Size / 2));
        Assert.Equal((true, false), (harness.Images.IsMetadataCleared(metadataAddress, 0), harness.Images.IsMetadataCleared(metadataAddress, 1)));
        Assert.Equal((metadataAddress, 1u), (image.HtileClear.Htile, image.HtileClear.Layers));
        harness.Shutdown();
    }

    // A layered surface's clear bits are not exact per slice: its pending clear stays for its next depth-target bind.
    [Fact]
    public void SampledDepth_LeavesALayeredSurfacesPendingClearToItsNextBind()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x20000, ReadWrite);
        var metadataAddress = address + 0x10000;
        var depth = HtileDepth(address, metadataAddress, 2);
        var depthId = harness.Acquire(ref depth);
        harness.Images.NoteDepthClearValue(metadataAddress, 0.25f);
        Assert.True(harness.Images.ClearMetadata(metadataAddress));

        var sampled = SampledDepth(depth);
        Assert.Equal(depthId, harness.Acquire(ref sampled));

        Assert.True(harness.Images.IsMetadataCleared(metadataAddress, 0));
        harness.Shutdown();
    }
}
