// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Buffers;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.ShaderCompiler;
using Silk.NET.Vulkan;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;

namespace SharpEmu.Libs.Tests.Gpu.Images;

// Clear keys a host fill wrote change the joins of slice segments recorded before them for uses whose clear is read from
// those bytes (DCC, and native CMask): the keys become a clear at the surface's next lookup, so the segment is recorded
// again. A use whose metadata is HTile reads no key bytes, and a depth use recorded before such a fill over its HTile range
// still joins, as on main.
public sealed partial class GuestImageCacheTests
{
    [Theory]
    [InlineData(MetadataKind.Htile)]
    [InlineData(MetadataKind.Cmask)]
    public void HostWordCopyStopsAtMetadataAndCopiesAdjacentBufferWords(MetadataKind kind)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var memory = harness.MapBacked(0x20000, ReadWrite);
        var metadata = memory + 0x10000;
        const int size = 4096;
        var source = metadata - 0x100;
        harness.Write(source, BitConverter.GetBytes(0x12345678u));
        harness.Write(metadata, Enumerable.Repeat((byte)0xff, size).ToArray());
        var request = kind == MetadataKind.Htile
            ? AsDepthTarget(LinearRequest(memory, 4, Format.D32Sfloat, GuestPixelFormat.Bits32Float,
                GuestImageType.Color2D, new Extent3D(1, 1, 1), 1, 4, 1), Format.D32Sfloat)
            : LinearRequest(memory, 4, Format.R8G8B8A8Unorm, GuestPixelFormat.Bits8_8_8_8UNorm,
                GuestImageType.Color2D, new Extent3D(1, 1, 1), 1, 4, 1);
        request.Description.Metadata.Kind = kind;
        request.Description.Metadata.Range = new GuestSpan(metadata, size);
        request.Description.Metadata.NativeColorClear = kind == MetadataKind.Cmask;
        var id = harness.Acquire(ref request);
        if (kind == MetadataKind.Cmask)
            harness.Worker.Run(() => harness.Images.ApplyNativeColorClear(id, request));

        (bool Predicted, bool Copied) Copy(ulong dst, ulong count) => harness.Worker.Run(() =>
            (harness.Cache.WouldCopyWordsOnHost(dst, source, 1, count),
             harness.Cache.TryCopyWordsOnHost(dst, source, 1, count)));

        Assert.Equal((true, true), Copy(metadata + size, 1));
        Assert.Equal(0x12345678u, BitConverter.ToUInt32(harness.Read(metadata + size, 4)));
        Assert.Equal((false, false), Copy(metadata - 4, 2));
        Assert.Equal((false, false), Copy(metadata + size - 4, 1));
        Assert.Equal(uint.MaxValue, BitConverter.ToUInt32(harness.Read(metadata, 4)));
        harness.Shutdown();
    }

    [Fact]
    public void SliceJoin_KeepsADepthUseAcrossADccKeyFillOverItsHtileRange()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x20000, ReadWrite);
        var htile = address + 0x10000;
        var depth = AsDepthTarget(LinearRequest(address + 0x8000, 4, Format.D32Sfloat,
            GuestPixelFormat.Bits32Float, GuestImageType.Color2D, new Extent3D(1, 1, 1), 1, 4, 1), Format.D32Sfloat);
        depth.Description.Metadata.Kind = MetadataKind.Htile;
        depth.Description.Metadata.Range = new GuestSpan(htile, 0x100);
        var identifier = harness.Acquire(ref depth);
        List<ImageSliceUse> uses = [new ImageSliceUse(identifier, harness.Image(identifier), depth)];
        var lookup = harness.Images.LookupGeneration;
        var metadata = harness.Images.MetadataGeneration;
        Assert.True(harness.Images.ValidateSliceImages(uses, lookup, metadata));

        // A compute clear inside the HTile range: the exact-address lookup leaves a pending DCC fill there, and the host
        // fill writes its keys as a ranged event over the depth target's metadata.
        Assert.False(harness.Images.TryAbsorbDccFill(htile + 0x40, 0x40, 0u));
        harness.Worker.Run(() => harness.Cache.FillDccMetadata(htile + 0x40, 0x40, 0u));
        Assert.False(harness.Images.MetadataUnchangedSinceForTest(metadata, htile, 0x100));
        Assert.True(harness.Images.MetadataUnchangedSinceForTest(metadata, htile, 0x100, keyWrites: false));
        Assert.True(harness.Images.ValidateSliceImages(uses, lookup, metadata));
        harness.Shutdown();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SliceJoin_RecordsAColorUseAgainAfterAKeyFillOverItsDcc(bool registered)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x20000, ReadWrite);
        var metadata = address + 0x10000;
        var target = AsColorTarget(LinearRequest(address, 8, Format.R8G8B8A8Unorm, GuestPixelFormat.Bits8_8_8_8UNorm,
            GuestImageType.Color2D, new Extent3D(1, 1, 1), 2, 4, 1));
        var identifier = harness.Find(ref target);
        target.Description.TileMode = GuestTileMode.RenderTarget;
        target.Description.Metadata.Kind = MetadataKind.Dcc;
        target.Description.Metadata.Range = new GuestSpan(metadata, 0);
        var image = harness.Image(identifier);
        image.Description.TileMode = target.Description.TileMode;
        image.Description.Metadata = target.Description.Metadata;
        var slice = target.Description.DccSliceSize;
        harness.Write(metadata, Enumerable.Repeat((byte)0xff, (int)(2 * slice)).ToArray());
        if (registered)
        {
            harness.Images.RegisterDccMetadataForTest(metadata, 2 * slice);
        }
        else
        {
            // A compute clear seen before its target: a pending DCC fill.
            Assert.False(harness.Images.TryAbsorbDccFill(metadata, 2 * slice, 0x40404040u));
        }

        List<ImageSliceUse> uses = [new ImageSliceUse(identifier, image, target)];
        var lookup = harness.Images.LookupGeneration;
        var generation = harness.Images.MetadataGeneration;
        Assert.True(harness.Images.ValidateSliceImages(uses, lookup, generation));

        harness.Worker.Run(() => harness.Cache.FillDccMetadata(metadata, slice, 0x40404040u));
        Assert.False(harness.Images.MetadataUnchangedSinceForTest(generation, metadata, 2 * slice));
        Assert.False(harness.Images.ValidateSliceImages(uses, lookup, generation));
        harness.Shutdown();
    }

    [Theory]
    [InlineData(false, false, ImageRole.Texture)]
    [InlineData(true, false, ImageRole.Texture)]
    [InlineData(false, true, ImageRole.Texture)]
    [InlineData(false, true, ImageRole.StorageImage)]
    public void SliceJoin_SampledDccOnlyReplaysWhileUniformClearKeysRemain(bool native, bool cachedOnly, ImageRole role)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var memory = harness.MapBacked(0x20000, ReadWrite);
        var metadata = memory + 0x10000;
        const int slice = 0x1000;
        var request = LinearRequest(memory, 8, Format.R8G8B8A8Unorm, GuestPixelFormat.Bits8_8_8_8UNorm,
            GuestImageType.Color2D, new Extent3D(1, 1, 1), 2, 4, 1);
        var id = harness.Find(ref request);
        request.Role = role;
        var image = harness.Image(id);
        image.Description.TileMode = GuestTileMode.RenderTarget;
        image.Description.Metadata.Kind = MetadataKind.Dcc;
        image.Description.Metadata.NativeColorClear = native;
        image.Description.Metadata.Range = new GuestSpan(metadata, cachedOnly ? 0u : 2 * slice);
        harness.Write(metadata, Enumerable.Repeat((byte)0xff, 2 * slice).ToArray());
        if (cachedOnly)
            harness.Images.RegisterDccMetadataForTest(metadata, 2 * slice);
        else
            request.Description = image.Description;
        if (native)
            harness.Worker.Run(() => harness.Images.ApplyNativeColorClear(id, request));
        List<ImageSliceUse> uses = [new ImageSliceUse(id, image, request)];
        var lookup = harness.Images.LookupGeneration;
        var generation = harness.Images.MetadataGeneration;
        void Fill(ulong at, int size, uint value) => harness.Worker.Run(() => harness.Cache.FillDccMetadata(at, (ulong)size, value));
        bool Joins() => harness.Images.ValidateSliceImages(uses, lookup, generation);

        Assert.True(Joins());
        Fill(metadata + slice, slice, 0x40404040);
        Fill(metadata, slice, 0x20202020); // A sample cannot use the target's clear register.
        Assert.False(Joins()); // The older fill on the second layer still decodes.
        Fill(metadata + slice + 4, slice - 4, uint.MaxValue);
        Assert.True(Joins()); // One clear-looking word in a mixed slice cannot clear it.
        Fill(metadata + slice + 4, slice - 4, 0x40404040);
        Assert.False(Joins());
        Fill(metadata + slice, slice, uint.MaxValue);
        Assert.True(Joins()); // The only uniform code left is the register code.
        if (cachedOnly)
        {
            Assert.True(harness.Images.SetMetadataSlice(metadata, 0, true));
            Assert.False(Joins()); // Inert bytes cannot dismiss a tracked clear.
        }
        if (!native && !cachedOnly)
        {
            // A CPU store retires the host stamp. Its own uniform clear is still current.
            harness.ImageStore.MarkCpuWrite(metadata, 2 * slice);
            harness.Write(metadata, new byte[2 * slice]);
            Assert.False(Joins());
        }
        harness.Shutdown();
    }

    [Fact]
    public void SliceJoin_ReplaysExplicitDccSampleThatUnregistersAnotherSurface()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        ImageClearBacking backing = null!;
        using var harness = new CacheHarness(_vulkan, memory => backing = new ImageClearBacking(memory));
        var at = harness.MapBacked(0x40000, ReadWrite);
        var keys = at + 0x20000;
        const uint slice = 4096;
        harness.Write(keys, Enumerable.Repeat((byte)0xff, (int)slice).ToArray());
        harness.Write(at, Enumerable.Repeat((byte)0xad, 65536).ToArray());
        var words = RegisterWords.Texture(at, GuestPixelFormat.Bits10_10_10_2UInt, 1, 1, tile: GuestTileMode.RenderTarget);
        words[6] |= 1u << 21 | (uint)(((keys >> 8) & 255) << 24);
        words[7] = (uint)(keys >> 16);
        var shape = new ShaderImageShape(false, false, false, false, false, TextureNumericClass.Uint);
        var sample = ImageRequestBuilders.Texture(words, shape).Request;
        Assert.Equal(new GuestSpan(keys, slice), sample.Description.Metadata.Range);
        Assert.False(sample.Description.Metadata.NativeColorClear);
        var image = harness.Acquire(ref sample);
        Assert.Equal(0xadadadadu, BitConverter.ToUInt32(harness.ReadImageBytes(harness.Image(image))));
        var color = RegisterWords.Color(at + 0x10000, 64, 64);
        color = color with { Info = color.Info | (1u << 28), DccAddress = keys };
        var target = ImageRequestBuilders.ColorTarget(color, 0xf, 0, false)!.Value.Request;
        Assert.Equal(new GuestSpan(keys, 0), target.Description.Metadata.Range);
        harness.Acquire(ref target);
        Assert.True(harness.Images.IsMetadata(keys));
        var generation = harness.Images.MetadataGeneration;
        var lookup = harness.Images.LookupGeneration;
        Assert.True(harness.Images.TryFindImageForSlice(ref sample, false, out var recorded));
        Assert.Equal(image, recorded);
        Assert.True(harness.Images.TryPrepareTextureViewForSlice(recorded, sample, out _));
        harness.Worker.Run(() => harness.Cache.FillDccMetadata(keys, slice, 0x20202020));
        var reads = backing.ReadCount;
        var joined = harness.Images.ValidateSliceImages([new(image, harness.Image(image), sample)], lookup, generation);
        var validationReads = backing.ReadCount - reads;
        if (joined)
            harness.Worker.Run(() => harness.Images.ApplySliceUse(image, sample));
        else
            Assert.Equal(image, harness.Acquire(ref sample));
        var absorbed = harness.Images.TryAbsorbDccFill(keys, slice, 0u);
        if (!absorbed) harness.Worker.Run(() => harness.Cache.FillDccMetadata(keys, slice, 0));
        Assert.Equal(image, harness.Acquire(ref sample));
        var pixel = BitConverter.ToUInt32(harness.ReadImageBytes(harness.Image(image)));
        harness.Shutdown();
        Assert.Equal(0u, pixel);
        Assert.False(absorbed);
        Assert.False(joined);
        Assert.Equal(0, validationReads);
    }

    [Fact]
    public void SliceJoin_ReplaysACachedDccSampleAfterOnlyItsSecondLayerWasFilled()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var at = harness.MapBacked(0x20000, ReadWrite);
        var keys = at + 0x10000;
        const uint slice = 4096;
        harness.Write(keys, Enumerable.Repeat((byte)0xff, (int)slice * 2).ToArray());
        var request = LinearRequest(at, 8, Format.R8G8B8A8Unorm, GuestPixelFormat.Bits8_8_8_8UNorm,
            GuestImageType.Color2D, new Extent3D(1, 1, 1), 2, 4, 1);
        var id = harness.Find(ref request);
        var image = harness.Image(id);
        image.Description.TileMode = GuestTileMode.RenderTarget;
        image.Description.Metadata.Kind = MetadataKind.Dcc;
        image.Description.Metadata.Range = new GuestSpan(keys, 0);
        harness.Images.RegisterDccMetadataForTest(keys, slice * 2);
        request.View = request.View with { BaseLayer = 1, LayerCount = 1 };
        List<ImageSliceUse> uses = [new(id, image, request)];
        var gen = harness.Images.MetadataGeneration;
        var lookup = harness.Images.LookupGeneration;
        harness.Worker.Run(() => harness.Cache.FillDccMetadata(keys + 2 * slice, slice, 0x40404040));
        Assert.True(harness.Images.ValidateSliceImages(uses, lookup, gen)); // Adjacent to the allocation.
        harness.Worker.Run(() => harness.Cache.FillDccMetadata(keys + slice, slice, 0x40404040));
        Assert.True(harness.Images.TryReadGuestDccClear(keys, slice, 1, out _, out var key));
        Assert.Equal((byte)0x40, key);
        var joins = harness.Images.ValidateSliceImages(uses, lookup, gen);
        harness.Shutdown();
        Assert.False(joins);
    }

    [Theory]
    [InlineData(0x20202020u)]
    [InlineData(0x40404040u)]
    public void SliceJoin_InspectsOnlyTheFirstBytePerLayerForUndecodableSampleKeys(uint fill)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        ImageClearBacking backing = null!;
        using var harness = new CacheHarness(_vulkan, memory => backing = new ImageClearBacking(memory));
        const uint layers = 32, slice = 4096;
        var at = harness.MapBacked(0x40000, ReadWrite);
        var keys = at + 0x10000;
        var sample = LinearRequest(at, layers * 4, Format.R32Uint, GuestPixelFormat.Bits32UInt,
            GuestImageType.Color2D, new Extent3D(1, 1, 1), layers, 4, 1);
        harness.Write(keys, Enumerable.Repeat((byte)0xff, (int)(layers * slice)).ToArray());
        sample.Description.Metadata.Kind = MetadataKind.Dcc;
        sample.Description.Metadata.Range = new GuestSpan(keys, slice * layers);
        var id = harness.Acquire(ref sample);
        var original = sample;
        List<ImageSliceUse> uses = [];
        for (uint layer = 0; layer < layers; layer++)
        {
            sample.View = sample.View with { BaseLayer = layer, LayerCount = 1 };
            uses.Add(new(id, harness.Image(id), sample));
        }
        var gen = harness.Images.MetadataGeneration;
        var lookup = harness.Images.LookupGeneration;
        harness.Acquire(ref original);
        Assert.Equal(gen, harness.Images.MetadataGeneration);
        harness.Worker.Run(() => harness.Cache.FillDccMetadata(keys, layers * slice, fill));
        var reads = backing.ReadCount;
        Assert.True(harness.Images.ValidateSliceImages(uses, lookup, gen));
        Assert.InRange(backing.ReadCount - reads, 0, (long)layers);
        if (fill == 0x40404040u)
        {
            // The same bytes can clear a different sample format in this validation.
            sample.View = sample.View with { Format = Format.R32Sfloat };
            uses.Add(new(id, harness.Image(id), sample));
            Assert.False(harness.Images.ValidateSliceImages(uses, lookup, gen));
        }

        // Even the integer view decodes zero. An earlier validation cannot lend its proof to this one.
        harness.Worker.Run(() => harness.Cache.FillDccMetadata(keys, layers * slice, 0));
        Assert.False(harness.Images.ValidateSliceImages(uses, lookup, gen));

        // Once the sample takes the clear, only a new owner of the keys forces replay.
        harness.Acquire(ref original);
        Assert.True(harness.Images.ValidateSliceImages(uses, lookup, gen));
        harness.Images.RegisterDccMetadataForTest(keys, layers * slice);
        Assert.False(harness.Images.ValidateSliceImages(uses, lookup, gen));
        harness.Shutdown();
    }

    // A target in BGRA order reads its clear keys at the lookup, a texture of it as a native clear: each lookup describes the
    // surface its own way. That alone keeps a recorded target use; keys that hold a clear by then do not.
    [Fact]
    public void SliceJoin_KeepsATargetUseWhileTheSurfaceIsAlsoReadAsATexture()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x20000, ReadWrite);
        var keys = address + 0x10000;
        harness.Write(keys, Enumerable.Repeat((byte)0xff, 4096).ToArray());
        var target = AsColorTarget(LinearRequest(address, 4, Format.B8G8R8A8Unorm, GuestPixelFormat.Bits8_8_8_8UNorm,
            GuestImageType.Color2D, new Extent3D(1, 1, 1), 1, 4, 1));
        target.Description.Metadata.Kind = MetadataKind.Dcc;
        target.Description.Metadata.Range = new GuestSpan(keys, 4096);
        var texture = target;
        texture.Role = ImageRole.Texture;
        texture.View = texture.View with { Usage = ImageUsageFlags.SampledBit };
        texture.Description.Metadata.NativeColorClear = true;
        var identifier = harness.Acquire(ref target);
        List<ImageSliceUse> uses = [new(identifier, harness.Image(identifier), target)];
        var lookup = harness.Images.LookupGeneration;
        var generation = harness.Images.MetadataGeneration;
        for (var round = 0; round < 2; round++)
        {
            Assert.Equal(identifier, harness.Find(ref texture));
            harness.Worker.Run(() => harness.Images.ApplyNativeColorClear(identifier, texture));
            Assert.True(harness.Images.ValidateSliceImages(uses, lookup, generation));
            Assert.Equal(identifier, harness.Find(ref target));
            Assert.True(harness.Images.ValidateSliceImages(uses, lookup, generation));
        }

        Assert.False(harness.Images.MetadataUnchangedSinceForTest(generation, keys));
        harness.Worker.Run(() => harness.Cache.FillDccMetadata(keys, 4096, 0x40404040u));
        Assert.False(harness.Images.ValidateSliceImages(uses, lookup, generation));
        harness.Shutdown();
    }

    // A program of the card wrote the keys of a surface. A worker finds the surface all the same where the native clear check follows, whose use makes the
    // join read the keys back. Without that check, or with other keys than those of the image, nobody would.
    [Fact]
    public void SliceLookup_FindsATextureWhoseNativeKeysTheCardWrote()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x20000, ReadWrite);
        var keys = address + 0x10000;
        harness.Write(keys, Enumerable.Repeat((byte)0xff, 8192).ToArray());
        var texture = AsColorTarget(LinearRequest(address, 4, Format.B8G8R8A8Unorm, GuestPixelFormat.Bits8_8_8_8UNorm,
            GuestImageType.Color2D, new Extent3D(1, 1, 1), 1, 4, 1));
        texture.Description.Metadata.Kind = MetadataKind.Dcc;
        texture.Description.Metadata.Range = new GuestSpan(keys, 4096);
        texture.Description.Metadata.NativeColorClear = true;
        var identifier = harness.Acquire(ref texture);
        // The keys lie as those of a tiled target do.
        texture.Description.TileMode = harness.Image(identifier).Description.TileMode = GuestTileMode.RenderTarget;
        Assert.Equal(4096ul, texture.Description.DccSliceSize);
        harness.Worker.Run(() => harness.Images.ApplyNativeColorClear(identifier, texture));
        texture.Role = ImageRole.Texture;
        texture.View = texture.View with { Usage = ImageUsageFlags.SampledBit };
        Assert.Equal((true, true), Finds(texture));
        harness.Worker.Run(() =>
        {
            var (buffer, offset) = harness.Cache.ObtainBuffer(keys, 8192, isWritten: true);
            buffer.Fill(offset, 8192, 0x40404040);
        });
        Assert.True(harness.Cache.HasGpuDirtyBytes(keys, 4096));

        Assert.Equal((true, true), Finds(texture));
        Assert.False(harness.Images.TryFindImageForSlice(ref texture, false, out _, nativeClearFollows: false));
        var read = texture;
        read.Description.Metadata.NativeColorClear = false;
        Assert.Equal((false, false), Finds(read));
        var moved = texture;
        moved.Description.Metadata.Range = new GuestSpan(keys + 4096, 4096);
        Assert.Equal((false, false), Finds(moved));
        harness.Shutdown();

        (bool Looked, bool Remembered) Finds(ImageRequest request) =>
            (harness.Images.TryFindImageForSlice(ref request, false, out var found, nativeClearFollows: true) && found == identifier,
                harness.Images.CanCompleteLookupForSlice(identifier, request, request.View.BaseLayer, out _));
    }

    [Fact]
    public void SliceJoin_RecordsANativeCmaskColorUseAgainAfterAClearFillOverItsCmask()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x20000, ReadWrite);
        var cmask = address + 0x10000;
        var target = AsColorTarget(LinearRequest(address, 8, Format.R8G8B8A8Unorm, GuestPixelFormat.Bits8_8_8_8UNorm,
            GuestImageType.Color2D, new Extent3D(1, 1, 1), 1, 4, 1));
        var identifier = harness.Find(ref target);
        target.Description.TileMode = GuestTileMode.RenderTarget;
        target.Description.Metadata.Kind = MetadataKind.Cmask;
        target.Description.Metadata.NativeColorClear = true;
        target.Description.Metadata.Range = new GuestSpan(cmask, 0x1000);
        var image = harness.Image(identifier);
        image.Description.TileMode = target.Description.TileMode;
        image.Description.Metadata = target.Description.Metadata;
        harness.Write(cmask, Enumerable.Repeat((byte)0xff, 0x1000).ToArray());
        List<ImageSliceUse> uses = [new ImageSliceUse(identifier, image, target)];
        var lookup = harness.Images.LookupGeneration;
        var generation = harness.Images.MetadataGeneration;
        Assert.True(harness.Images.ValidateSliceImages(uses, lookup, generation));

        var proof = new SliceImageValidationProof(harness.Images);
        proof.Add(identifier, image);
        Assert.True(proof.Holds(harness.Images, 1));
        Assert.False(proof.Holds(harness.Images, 2));

        // A CMask fast clear the host took as a fill of code 0x00: the next lookup reads it from the bytes as a clear.
        harness.Worker.Run(() => harness.Cache.FillDccMetadata(cmask, 0x1000, 0u));
        Assert.False(harness.Images.MetadataUnchangedSinceForTest(generation, cmask, 0x1000));
        Assert.True(harness.Images.ValidateSliceImages(uses, lookup, generation, null, out var recheck, proof));
        Assert.True(recheck);
        Assert.False(harness.Images.ValidateSliceImages(uses, lookup, generation));
        harness.Shutdown();
    }

    // A pending entry over memory that also holds image bytes: the fill invalidates the entry, and its keys still reach the
    // metadata as a ranged event (the invalidation names only the entry's start).
    [Fact]
    public void KeyFillOverAPendingDccFillOnImageBytes_StillChangesItsMetadata()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var memory = harness.MapBacked(0x10000, ReadWrite);
        var texture = LinearRequest(memory, 0x8000, Format.R8G8B8A8Unorm, GuestPixelFormat.Bits8_8_8_8UNorm,
            GuestImageType.Color2D, new Extent3D(128, 64, 1), 1, 4, 1);
        harness.Find(ref texture);
        var metadata = memory + 0x4000;
        Assert.False(harness.Images.TryAbsorbDccFill(metadata, 0x1000, 0x40404040u));
        Assert.True(harness.Images.OverlapsDccMetadata(metadata, 0x1000));
        var generation = harness.Images.MetadataGeneration;

        harness.Worker.Run(() => harness.Cache.FillDccMetadata(metadata, 0x1000, 0x40404040u));
        Assert.False(harness.Images.OverlapsDccMetadata(metadata, 0x1000));
        Assert.False(harness.Images.MetadataUnchangedSinceForTest(generation, metadata + 0x800, 0x100));
        harness.Shutdown();
    }
}
