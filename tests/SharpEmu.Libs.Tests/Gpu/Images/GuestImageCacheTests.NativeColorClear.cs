// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.GpuMemory;
using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Buffers;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.Libs.Tests.VideoOut;
using SharpEmu.Libs.VideoOut;
using Silk.NET.Vulkan;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;

namespace SharpEmu.Libs.Tests.Gpu.Images;

public sealed partial class GuestImageCacheTests
{
    [Theory]
    [InlineData(0x00, false)]
    [InlineData(0x80, false)]
    [InlineData(0x80, true)]
    public void DccClearUsesTheGuestFormatOfAnAtomicStorageView(byte code, bool native)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x20000, ReadWrite);
        var metadata = address + 0x10000;
        var (surface, guest) = code == 0 ? (Format.R32G32Uint, GuestPixelFormat.Bits32_32UInt) :
            (Format.R32G32Sfloat, GuestPixelFormat.Bits32_32Float);
        var request = AsStorage(LinearRequest(address, 8, surface, guest,
            GuestImageType.Color2D, new Extent3D(1, 1, 1), 1, 8, 1));
        request.View = request.View with { Format = Format.R64Uint };
        request.Description.Metadata.Kind = MetadataKind.Dcc;
        request.Description.Metadata.Range = new GuestSpan(metadata, 4096);
        request.Description.Metadata.DccAlphaMsb = true;
        request.Description.Metadata.NativeColorClear = native;
        harness.Write(address, Enumerable.Repeat((byte)0xff, 8).ToArray());
        harness.Write(metadata, Enumerable.Repeat(code, 4096).ToArray());

        var id = harness.Find(ref request);
        if (native)
            harness.Worker.Run(() => harness.Images.ApplyNativeColorClear(id, request));

        var bytes = harness.ReadImageBytes(harness.Image(id));
        Assert.Equal(code == 0 ? 0f : 1f, BitConverter.ToSingle(bytes, 0));
        Assert.Equal(0f, BitConverter.ToSingle(bytes, 4));
        Assert.Equal(uint.MaxValue, harness.ReadUInt32(metadata));
        Assert.Equal(Format.R64Uint, request.View.Format);
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }

    [Fact]
    public void DccClearSetsAnIntegerStorageImageToItsLargestValueAtEveryUse()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x20000, ReadWrite);
        var metadata = address + 0x10000;
        var request = AsStorage(LinearRequest(address, 4, Format.R32Uint, GuestPixelFormat.Bits32UInt,
            GuestImageType.Color2D, new Extent3D(1, 1, 1), 1, 4, 1));
        request.Description.Metadata.Kind = MetadataKind.Dcc;
        request.Description.Metadata.Range = new GuestSpan(metadata, 4096);
        request.Description.Metadata.NativeColorClear = true;
        request.Description.Metadata.ColorAlphaOnLeastSignificantBits = true;
        var id = harness.Find(ref request);

        // A draw that keeps its images does not look them up again: the clear of a later fill must reach the image without that.
        foreach (var (key, value) in new[] { (0x80808080u, uint.MaxValue), (0u, 0u), (0x80808080u, uint.MaxValue) })
        {
            harness.Worker.Run(() => harness.Cache.FillDccMetadata(metadata, 4096, key));
            harness.Worker.Run(() => harness.Images.ApplyNativeColorClear(id, request));
            Assert.Equal(value, BitConverter.ToUInt32(harness.ReadImageBytes(harness.Image(id))));
            Assert.Equal(uint.MaxValue, harness.ReadUInt32(metadata));
        }

        harness.Shutdown();
    }

    [Fact]
    public void PackedColorDccClearWritesGuestOrderToTheTitleImage()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x30000, ReadWrite);
        var metadataAddress = address + 0x20000;
        var target = AsColorTarget(LinearRequest(address, 4, Format.R4G4B4A4UnormPack16,
            GuestPixelFormat.Bits4_4_4_4UNorm, GuestImageType.Color2D, new Extent3D(2, 1, 1), 1, 2, 1));
        target.Description.Metadata.Kind = MetadataKind.Dcc;
        target.Description.Metadata.Range = new GuestSpan(metadataAddress, 4096);
        target.Description.Metadata.NativeColorClear = true;
        target.Description.Metadata.PackedColorClearSupported = true;
        Assert.True(PackedClearValue.TryDecodeColor(target.View.Format, 0x4321, out target.Description.Metadata.PackedColorClear));
        harness.Write(metadataAddress, Enumerable.Repeat((byte)0x20, 4096).ToArray());
        var id = harness.Find(ref target);
        harness.Worker.Run(() => harness.Images.ApplyNativeColorClear(id, target));
        byte[] expected = [0x21, 0x43, 0x21, 0x43];
        Assert.Equal(expected, harness.ReadImageBytes(harness.Image(id)));
        Assert.Equal(uint.MaxValue, harness.ReadUInt32(metadataAddress));
        var alias = AsColorTarget(LinearRequest(address, 4, Format.R16Uint, GuestPixelFormat.Bits16UInt,
            GuestImageType.Color2D, new Extent3D(2, 1, 1), 1, 2, 1));
        var aliasId = harness.Find(ref alias);
        Assert.True((harness.Image(aliasId).Backing.Usage & ImageUsageFlags.ColorAttachmentBit) != 0);
        Assert.Equal(expected, harness.ReadImageBytes(harness.Image(aliasId)));
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }

    // A clear to the color of the clear registers (CMASK 0, DCC key 0x20) leaves the registers' bits in every pixel of the target.
    [Fact]
    public void RegisterColorClearWritesTheBitsOfTheClearWords()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        const uint size = 64, clearWord0 = 0x3C003801, clearWord1 = 0x3A003900;
        (ChannelLayout Layout, ChannelType[] Types)[] targets =
        [
            (ChannelLayout.Bits8, [ChannelType.UNorm, ChannelType.SNorm, ChannelType.UInt, ChannelType.SInt, ChannelType.Srgb]),
            (ChannelLayout.Bits8_8, [ChannelType.UNorm, ChannelType.SNorm, ChannelType.UInt, ChannelType.SInt, ChannelType.Srgb]),
            (ChannelLayout.Bits8_8_8_8, [ChannelType.UNorm, ChannelType.SNorm, ChannelType.UInt, ChannelType.SInt, ChannelType.Srgb]),
            (ChannelLayout.Bits16, [ChannelType.UNorm, ChannelType.SNorm, ChannelType.UInt, ChannelType.SInt, ChannelType.Float]),
            (ChannelLayout.Bits16_16, [ChannelType.UNorm, ChannelType.SNorm, ChannelType.UInt, ChannelType.SInt, ChannelType.Float]),
            (ChannelLayout.Bits16_16_16_16, [ChannelType.UNorm, ChannelType.SNorm, ChannelType.UInt, ChannelType.SInt, ChannelType.Float]),
            (ChannelLayout.Bits32, [ChannelType.UInt, ChannelType.SInt, ChannelType.Float]),
            (ChannelLayout.Bits32_32, [ChannelType.UInt, ChannelType.SInt, ChannelType.Float]),
            (ChannelLayout.Bits32_32_32_32, [ChannelType.UInt, ChannelType.SInt, ChannelType.Float]),
            (ChannelLayout.Bits11_11_10, [ChannelType.Float]),
            (ChannelLayout.Bits10_10_10_2, [ChannelType.UNorm, ChannelType.UInt]),
            (ChannelLayout.Bits5_6_5, [ChannelType.UNorm]),
            (ChannelLayout.Bits5_5_5_1, [ChannelType.UNorm]),
        ];
        foreach (var (layout, types) in targets)
        {
            foreach (var type in types)
            {
                foreach (var dcc in new[] { false, true })
                {
                    var address = harness.MapBacked(0x20000, ReadWrite);
                    var metadata = address + 0x10000;
                    var words = RegisterWords.Color(address, size, size, GuestTileMode.RenderTarget, layout: layout, type: type) with
                    {
                        CmaskAddress = metadata, DccAddress = dcc ? metadata : 0, ClearWord0 = clearWord0, ClearWord1 = clearWord1,
                    };
                    words = words with { Info = words.Info | (dcc ? 1u << 28 : 1u << 13) };
                    var request = ImageRequestBuilders.ColorTarget(words, 0xF, 0, false)!.Value.Request;
                    harness.Write(address, Enumerable.Repeat((byte)0x55, 0x10000).ToArray());
                    harness.Write(metadata, Enumerable.Repeat(dcc ? (byte)0x20 : (byte)0, 0x10000).ToArray());
                    var identifier = harness.Find(ref request);
                    harness.Worker.Run(() =>
                    {
                        harness.Images.ApplyNativeColorClear(identifier, request);
                        harness.Images.AcquireColorTargetView(identifier, request);
                    });
                    var pixels = harness.ReadImageBytes(harness.Image(identifier));
                    byte[] pixel = request.Description.BytesPerBlock == 16
                        ? Bytes(clearWord0, clearWord0, clearWord0, clearWord1)
                        : Bytes(clearWord0, clearWord1).Take((int)request.Description.BytesPerBlock).ToArray();
                    Assert.True(pixel.AsSpan().SequenceEqual(pixels.AsSpan(0, pixel.Length)) &&
                        pixels.AsSpan(pixel.Length, (int)(size * size - 1) * pixel.Length).SequenceEqual(pixels.AsSpan(0, (int)(size * size - 1) * pixel.Length)),
                        $"{layout} {type} dcc={dcc}: {Convert.ToHexString(pixels, 0, pixel.Length)}, expected {Convert.ToHexString(pixel)}");
                }
            }
        }

        harness.Shutdown();
    }

    // A clear whose keys were filled in front of a later write of the layer was due before that write: its keys are used up, and what was written stays. The
    // layer beside it, with the same keys and no later write, is cleared, and so are both by keys filled behind the write. A storage view of one layer writes
    // that layer alone.
    [Theory]
    [InlineData(true, -1)]
    [InlineData(false, -1)]
    [InlineData(true, 1)]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    public void AnIntegerFastClearErasesNoLaterWriteOfTheLayer(bool writtenLater, int storageLayer)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        const uint size = 64, layerBytes = 0x10000, clearWord = 7, written = 0x55555555;
        var address = harness.MapBacked(0x40000, ReadWrite);
        var metadata = address + 0x20000;
        var words = RegisterWords.Color(address, size, size, GuestTileMode.RenderTarget, sliceMax: 1, layout: ChannelLayout.Bits32, type: ChannelType.UInt) with
        {
            DccAddress = metadata, ClearWord0 = clearWord,
        };
        var request = ImageRequestBuilders.ColorTarget(words with { Info = words.Info | (1u << 28) }, 0xF, 0, false)!.Value.Request;
        Assert.True(request.Description.Metadata.NativeColorClear);
        harness.Write(address, Enumerable.Repeat((byte)0x55, 2 * (int)layerBytes).ToArray());
        harness.Write(metadata, Enumerable.Repeat((byte)0xFF, 0x2000).ToArray());
        var identifier = harness.Acquire(ref request);
        var layer = storageLayer == 0 ? 0u : 1;
        var storage = AsStorage(request);
        storage.Description.Metadata = default;
        storage.View = storage.View with { BaseLayer = layer, LayerCount = 1 };
        void WriteOne() => harness.Worker.Run(() =>
        {
            if (storageLayer >= 0) _ = harness.Images.AcquireTextureView(identifier, storage);
            else harness.Image(identifier).MarkGpuModified(packedAttachment: false, firstLayer: layer, layerCount: 1);
        });
        void Clear(ImageRequest request) => harness.Worker.Run(() => harness.Images.ApplyNativeColorClear(identifier, request));
        uint[] Layers() => [.. System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(harness.ReadImageBytes(harness.Image(identifier))).ToArray().Chunk((int)(size * size)).Select(layer => Assert.Single(layer.Distinct()))];

        if (!writtenLater) WriteOne();
        harness.Worker.Run(() => harness.Cache.FillDccMetadata(metadata, 0x2000, 0x20202020));
        if (writtenLater) WriteOne();
        Clear(request);
        Assert.Equal([writtenLater && layer == 0 ? written : clearWord, writtenLater && layer == 1 ? written : clearWord], Layers());
        Assert.All(harness.ReadBacking(metadata, 0x2000), key => Assert.Equal(0xFF, key));

        // The fill is used up: keys that the card itself stores later count on their own.
        WriteOne();
        harness.Worker.Run(() =>
        {
            var (buffer, offset) = harness.Cache.ObtainBuffer(metadata, 0x2000, isWritten: true);
            buffer.Fill(offset, 0x2000, 0u);
            harness.Images.SynchronizeColorMetadata(request);
        });
        Clear(request);
        Assert.Equal([0, 0], Layers());
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }

    [Theory]
    [InlineData(MetadataKind.Dcc, MetadataKind.Cmask)]
    [InlineData(MetadataKind.Cmask, MetadataKind.Dcc)]
    public void NativeColorClearReplacesAnotherMetadataKindWithoutChangingItsOwner(MetadataKind previousKind, MetadataKind nextKind)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x30000, ReadWrite);
        var metadataAddress = address + 0x20000;
        var previous = AsColorTarget(LinearRequest(address, 8, Format.R16G16B16A16Sfloat,
            GuestPixelFormat.Bits16_16_16_16Float, GuestImageType.Color2D, new Extent3D(1, 1, 1), 1, 8, 1));
        previous.Description.Metadata.Kind = previousKind;
        previous.Description.Metadata.Range = new GuestSpan(metadataAddress, 4096);
        previous.Description.Metadata.NativeColorClear = true;
        previous.Description.Metadata.PackedColorClearSupported = true;
        previous.Description.Metadata.PackedColorClear = new ClearColorValue(1f, 0f, 0f, 1f);
        harness.Write(metadataAddress, new byte[4096]);
        var previousIdentifier = harness.Find(ref previous);
        harness.Worker.Run(() => harness.Images.ApplyNativeColorClear(previousIdentifier, previous));
        var previousRegistration = harness.Image(previousIdentifier).MetadataRegistration;
        var previousPixels = harness.ReadImageBytes(harness.Image(previousIdentifier));
        var next = previous;
        next.Description.Data = new GuestSpan(address + 0x10000, 8);
        next.Description.Metadata.Kind = nextKind;
        next.Description.Metadata.PackedColorClear = new ClearColorValue(0f, 0f, 1f, 1f);
        var nextIdentifier = harness.Find(ref next);
        harness.Worker.Run(() =>
        {
            var (buffer, offset) = harness.Cache.ObtainBuffer(metadataAddress, 4096, isWritten: true);
            buffer.Fill(offset, 4096, nextKind == MetadataKind.Cmask ? 0u : 0x20202020u);
            harness.Images.SynchronizeColorMetadata(next);
            Assert.False(previousRegistration!.Invalidated);
            harness.Images.ApplyNativeColorClear(nextIdentifier, next);
            harness.Images.AcquireColorTargetView(nextIdentifier, next);
        });
        Assert.NotSame(previousRegistration, harness.Image(nextIdentifier).MetadataRegistration);
        Assert.Same(previousRegistration, harness.Image(previousIdentifier).MetadataRegistration);
        Assert.Equal(previousPixels, harness.ReadImageBytes(harness.Image(previousIdentifier)));
        Assert.Equal(Bytes((ushort)0, (ushort)0, (ushort)0x3c00, (ushort)0x3c00), harness.ReadImageBytes(harness.Image(nextIdentifier)));
        Assert.Equal(uint.MaxValue, harness.ReadUInt32(metadataAddress));
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void NativeColorClear_ExpandsDccBlocksDirectlyOnlyOnTiledSurfaces(bool tiled, bool observationGated)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        harness.Cache.ObservationGated = observationGated;
        var address = harness.MapBacked(0x20000, ReadWrite);
        var metadataAddress = address + 0x10000;
        var target = AsColorTarget(tiled
            ? ImageRequestBuilders.Texture(RegisterWords.Texture(address, GuestPixelFormat.Bits8_8_8_8UNorm,
                128, 128, tile: GuestTileMode.Standard64KB), StreamedShape).Request
            : LinearRequest(address, 8, Format.R16G16B16A16Sfloat, GuestPixelFormat.Bits16_16_16_16Float,
                GuestImageType.Color2D, new Extent3D(1, 1, 1), 1, 8, 1));
        var data = new byte[65536];
        for (var i = 0; i < data.Length; i += 256) data.AsSpan(i, 4).Fill(0x37);
        if (tiled) harness.Write(address, data);
        target.Description.Metadata.Kind = MetadataKind.Dcc;
        target.Description.Metadata.Range = new GuestSpan(metadataAddress, 4096);
        target.Description.Metadata.NativeColorClear = true;
        harness.Write(metadataAddress, Enumerable.Repeat((byte)0x10, 4096).ToArray());
        var identifier = harness.Find(ref target);

        harness.Worker.Run(() => harness.Images.ApplyNativeColorClear(identifier, target));
        Assert.Equal(tiled ? uint.MaxValue : 0x10101010u, harness.ReadUInt32(metadataAddress));
        Assert.Equal(tiled ? Enumerable.Repeat((byte)0x37, data.Length).ToArray() : new byte[8], harness.ReadImageBytes(harness.Image(identifier)));
        Assert.True(harness.Images.NativeColorClearSettled(identifier, target));
        Assert.Equal(0UL, harness.Worker.Run(() => harness.Images.TilerForTest.TrimIdleScratch(null, ulong.MaxValue, long.MaxValue)));
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }

    [Theory]
    [InlineData(1u, 0u)]
    [InlineData(2u, 1u)]
    public void NativeColorClear_ExpandsOnlyTheBaseLevelOfACachedMipChain(uint layers, uint layer)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        const GuestTileMode mode = GuestTileMode.Standard64KB;
        var address = harness.MapBacked(0x200000, ReadWrite);
        var chain = TailChainRequest(address, 256, 2, layers, mode, out var size);
        var metadata = address + size;
        var offset = chain.Description.MipLayout[0].Offset + layer * (size / layers);
        Assert.NotEqual(0UL, offset);
        var target = AsColorTarget(TailBlockRequest(address + offset, 256, 256, mode));
        target.Description.Metadata.Kind = MetadataKind.Dcc;
        target.Description.Metadata.Range = new GuestSpan(metadata, 4096);
        target.Description.Metadata.NativeColorClear = true;

        var data = Enumerable.Repeat((byte)0x5a, (int)size).ToArray();
        for (var i = (int)offset; i < (int)offset + 256 * 256 * 8; i += 256) data.AsSpan(i, 8).Fill(0x37);
        harness.Write(address, data);
        harness.Write(metadata, Enumerable.Repeat((byte)0x10, 4096).ToArray());
        var id = harness.Acquire(ref chain);
        Assert.Equal(id, harness.Find(ref target));
        Assert.Equal(layer, target.View.BaseLayer);
        var image = harness.Image(id);

        // A surface of another size is not the first level of the chain: its clear leaves the keys and the pixels alone.
        var mismatch = target;
        mismatch.Description.Extent.Width--;
        harness.Worker.Run(() => harness.Images.ApplyNativeColorClear(id, mismatch));
        Assert.Equal(0x10101010u, harness.ReadUInt32(metadata));
        Assert.Contains((byte)0x5a, ReadMipLayerBytes(harness, image, 0, layer));

        harness.Worker.Run(() => harness.Images.ApplyNativeColorClear(id, target));

        Assert.Equal(uint.MaxValue, harness.ReadUInt32(metadata));
        Assert.True(harness.Images.NativeColorClearSettled(id, target));
        for (uint index = 0; index < layers; index++)
        {
            var fill = index == layer ? (byte)0x37 : (byte)0x5a;
            Assert.Equal(Enumerable.Repeat(fill, 256 * 256 * 8).ToArray(), ReadMipLayerBytes(harness, image, 0, index));
            Assert.Equal(Enumerable.Repeat((byte)0x5a, 128 * 128 * 8).ToArray(), ReadMipLayerBytes(harness, image, 1, index));
        }
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }

    // A one-level target in the memory of an older mip chain is drawn in the first level of that image. Its blocks lie in its own layout: the first level
    // of the chain lies behind the smaller ones.
    [Fact]
    public void ABlockFirstElementClearFillsATargetInTheImageOfAnOlderMipChain()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        const uint size = 512;
        const ushort color = 0x7BFF;
        var address = harness.MapBacked(0x200000, ReadWrite);
        var metadata = address + 0x180000;
        ImageRequest Target(uint maxMip, ulong keys)
        {
            var words = RegisterWords.Color(address, size, size, GuestTileMode.RenderTarget, maxMip, layout: ChannelLayout.Bits16, type: ChannelType.Float);
            if (keys != 0) words = words with { DccAddress = keys, Info = words.Info | (1u << 28) };
            return ImageRequestBuilders.ColorTarget(words, 0xF, 0, false)!.Value.Request;
        }

        var chain = Target(3, 0);
        var older = harness.Acquire(ref chain);
        var target = Target(0, metadata);
        Assert.True(target.Description.Metadata.NativeColorClear);
        Assert.NotEqual(target.Description.MipLayout[0].Offset, chain.Description.MipLayout[0].Offset);
        var blocks = new ushort[target.Description.Data.Size / sizeof(ushort)];
        blocks.AsSpan().Fill(0x5555);
        for (var i = 0; i < blocks.Length; i += 128) blocks[i] = color;
        harness.Write(address, System.Runtime.InteropServices.MemoryMarshal.AsBytes(blocks.AsSpan()).ToArray());
        harness.Write(metadata, Enumerable.Repeat((byte)0x10, 4096).ToArray());
        var identifier = harness.Find(ref target);
        Assert.Equal(older, identifier);

        harness.Worker.Run(() => harness.Images.ApplyNativeColorClear(identifier, target));

        var pixels = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ushort>(harness.ReadImageBytes(harness.Image(identifier))).ToArray();
        Assert.All(pixels, pixel => Assert.Equal(color, pixel));
        Assert.Equal(uint.MaxValue, harness.ReadUInt32(metadata));
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }

    [Fact]
    public void RepeatedNativeColorClearRegistrationKeepsTheMetadataGeneration()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x20000, ReadWrite);
        var metadataAddress = address + 0x10000;
        var target = AsColorTarget(LinearRequest(address, 8, Format.R16G16B16A16Sfloat,
            GuestPixelFormat.Bits16_16_16_16Float, GuestImageType.Color2D, new Extent3D(1, 1, 1), 1, 8, 1));
        target.Description.Metadata.Kind = MetadataKind.Dcc;
        target.Description.Metadata.Range = new GuestSpan(metadataAddress, 4096);
        target.Description.Metadata.NativeColorClear = true;
        target.Description.Metadata.PackedColorClearSupported = true;
        target.Description.Metadata.PackedColorClear = new ClearColorValue(0f, 0f, 1f, 1f);
        harness.Write(metadataAddress, Enumerable.Repeat((byte)0xFF, 4096).ToArray());
        var identifier = harness.Find(ref target);
        harness.Worker.Run(() => harness.Images.ApplyNativeColorClear(identifier, target));
        var generation = harness.Images.MetadataGeneration;

        harness.Worker.Run(() => harness.Images.ApplyNativeColorClear(identifier, target));

        Assert.Equal(generation, harness.Images.MetadataGeneration);
        harness.Shutdown();
    }

    [Fact]
    public void NativeColorClearIsSettledOnlyWhileTheRegistrationIsCurrentAndNoSliceHoldsAClearCode()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x20000, ReadWrite);
        var metadataAddress = address + 0x10000;
        var target = AsColorTarget(LinearRequest(address, 8, Format.R16G16B16A16Sfloat,
            GuestPixelFormat.Bits16_16_16_16Float, GuestImageType.Color2D, new Extent3D(1, 1, 1), 1, 8, 1));
        target.Description.Metadata.Kind = MetadataKind.Dcc;
        target.Description.Metadata.Range = new GuestSpan(metadataAddress, 4096);
        target.Description.Metadata.NativeColorClear = true;
        target.Description.Metadata.PackedColorClearSupported = true;
        target.Description.Metadata.PackedColorClear = new ClearColorValue(0f, 0f, 1f, 1f);
        harness.Write(metadataAddress, Enumerable.Repeat((byte)0xFF, 4096).ToArray());
        var identifier = harness.Find(ref target);
        Assert.False(harness.Images.NativeColorClearSettled(identifier, target));

        harness.Worker.Run(() => harness.Images.ApplyNativeColorClear(identifier, target));
        Assert.True(harness.Images.NativeColorClearSettled(identifier, target));

        var otherClear = target;
        otherClear.Description.Metadata.PackedColorClear = new ClearColorValue(1f, 0f, 0f, 1f);
        Assert.False(harness.Images.NativeColorClearSettled(identifier, otherClear));

        harness.Write(metadataAddress, Enumerable.Repeat((byte)0x20, 4096).ToArray());
        Assert.False(harness.Images.NativeColorClearSettled(identifier, target));
        harness.Shutdown();
    }

    [Fact]
    public void WorkerLookupCanUseTheSeparateNativeClearPathOnlyWhenTheCallerHandlesIt()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x20000, ReadWrite);
        var metadataAddress = address + 0x10000;
        var target = AsColorTarget(LinearRequest(address, 8, Format.R16G16B16A16Sfloat,
            GuestPixelFormat.Bits16_16_16_16Float, GuestImageType.Color2D, new Extent3D(1, 1, 1), 1, 8, 1));
        target.Description.Metadata.Kind = MetadataKind.Dcc;
        target.Description.Metadata.Range = new GuestSpan(metadataAddress, 4096);
        target.Description.Metadata.NativeColorClear = true;
        target.Description.Metadata.PackedColorClearSupported = true;
        harness.Write(metadataAddress, Enumerable.Repeat((byte)0xff, 4096).ToArray());
        var image = harness.Find(ref target);
        harness.Worker.Run(() => harness.Images.ApplyNativeColorClear(image, target));
        target.Description.Metadata.PackedColorClear = new ClearColorValue(1f, 0f, 1f, 0f);
        var request = target;
        Assert.False(harness.Images.TryFindImageForSlice(ref request, false, out _));
        request = target;
        var found = harness.Images.TryFindImageForSlice(ref request, false, out var candidate, nativeClearFollows: true);
        Assert.True(found);
        Assert.Equal(image, candidate);
        Assert.Equal(NativeColorClearPrediction.RegistrationOnly, harness.Images.PredictNativeColorClear(image, target));

        var hostType = PresenterUnderTest.RecordingHostType;
        var host = RuntimeHelpers.GetUninitializedObject(hostType);
        PresenterUnderTest.AttachIdleCommandStream(host);
        var segmentType = typeof(VulkanVideoPresenter).GetNestedType("SliceSegment", BindingFlags.NonPublic)!;
        var segment = Activator.CreateInstance(segmentType)!;
        void Set(string name, object value) => hostType.GetField(name, PresenterUnderTest.InstanceMembers)!.SetValue(host, value);
        Set("_worker", true);
        Set("_imageCache", harness.Images);
        Set("_bufferCache", harness.Cache);
        Set("_buffers", BufferSnapshot.Empty);
        Set("_failedSliceLookups", new List<(ulong, long)>());
        Set("_segment", segment);
        var find = hostType.GetMethod("FindImage", PresenterUnderTest.InstanceMembers)!;
        Assert.Equal(image, find.Invoke(host, [target, false]));
        var requests = segmentType.GetField("Requests")!.GetValue(segment)!;
        Assert.Single((IEnumerable)requests.GetType().GetField("NativeColorEntries")!.GetValue(requests)!);
        harness.Write(metadataAddress, Enumerable.Repeat((byte)0x20, 4096).ToArray());
        Assert.Equal(NativeColorClearPrediction.ClearCode, harness.Images.PredictNativeColorClear(image, target));
        // A segment looks at the keys once.
        Assert.Equal(image, find.Invoke(host, [target, false]));
        Assert.Single((IEnumerable)requests.GetType().GetField("NativeColorEntries")!.GetValue(requests)!);
        Set("_segment", Activator.CreateInstance(segmentType)!);
        var error = Assert.Throws<TargetInvocationException>(() => find.Invoke(host, [target, false]));
        Assert.IsType<SerialRequiredException>(error.InnerException);
        // The join asks nothing for the uses of an item that the worker gave up.
        ((IList)requests.GetType().GetField("Images")!.GetValue(requests)!).Add(new ImageSliceUse(image, harness.Image(image), target));
        hostType.GetMethod("DropRequests", PresenterUnderTest.InstanceMembers)!.Invoke(host, [requests]);
        Assert.Equal(1, requests.GetType().GetField("LeftImages")!.GetValue(requests));
        harness.Shutdown();
    }

    [Fact]
    public void NativeColorClearPredictionSeparatesARegistrationUpdateFromAClear()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x20000, ReadWrite);
        var metadataAddress = address + 0x10000;
        var target = AsColorTarget(LinearRequest(address, 8, Format.R16G16B16A16Sfloat,
            GuestPixelFormat.Bits16_16_16_16Float, GuestImageType.Color2D, new Extent3D(1, 1, 1), 1, 8, 1));
        target.Description.Metadata.Kind = MetadataKind.Dcc;
        target.Description.Metadata.Range = new GuestSpan(metadataAddress, 4096);
        target.Description.Metadata.NativeColorClear = true;
        target.Description.Metadata.PackedColorClearSupported = true;
        target.Description.Metadata.PackedColorClear = new ClearColorValue(0f, 0f, 1f, 1f);
        harness.Write(metadataAddress, Enumerable.Repeat((byte)0xFF, 4096).ToArray());
        var identifier = harness.Find(ref target);

        // No slice holds a clear code: the apply would only register the metadata.
        Assert.Equal(NativeColorClearPrediction.RegistrationOnly, harness.Images.PredictNativeColorClear(identifier, target));
        harness.Worker.Run(() => harness.Images.ApplyNativeColorClear(identifier, target));
        Assert.Equal(NativeColorClearPrediction.Settled, harness.Images.PredictNativeColorClear(identifier, target));

        harness.Write(metadataAddress, Enumerable.Repeat((byte)0x20, 4096).ToArray());
        Assert.Equal(NativeColorClearPrediction.ClearCode, harness.Images.PredictNativeColorClear(identifier, target));

        var outside = target;
        outside.Description.Metadata.ColorMetadataBaseLayer = 1;
        Assert.Equal(NativeColorClearPrediction.BadView, harness.Images.PredictNativeColorClear(identifier, outside));
        harness.Shutdown();
    }

    // Color metadata the guest unmaps after its image registered it holds no clear to apply: a stale bindless record can
    // still name the image. The apply and the settled check return without a fatal, whether the slice's first byte is gone
    // or only a later part of the slice; a prediction refuses metadata whose first byte is gone.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void UnmappedNativeColorMetadataHoldsNoClear(bool firstByteGone)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var fatal = new FatalScope();
        using var harness = new CacheHarness(_vulkan);
        var granule = harness.Granularity;
        var address = harness.MapBacked(0x20000, ReadWrite);
        var metadataSize = firstByteGone ? 4096 : 2 * granule;
        var metadataAddress = harness.MapBacked(firstByteGone ? granule : 2 * granule, ReadWrite);
        var target = AsColorTarget(LinearRequest(address, 8, Format.R16G16B16A16Sfloat,
            GuestPixelFormat.Bits16_16_16_16Float, GuestImageType.Color2D, new Extent3D(1, 1, 1), 1, 8, 1));
        target.Description.Metadata.Kind = MetadataKind.Dcc;
        target.Description.Metadata.Range = new GuestSpan(metadataAddress, metadataSize);
        target.Description.Metadata.NativeColorClear = true;
        target.Description.Metadata.PackedColorClearSupported = true;
        target.Description.Metadata.PackedColorClear = new ClearColorValue(0f, 0f, 1f, 1f);
        harness.Write(metadataAddress, Enumerable.Repeat((byte)0xFF, (int)metadataSize).ToArray());
        var identifier = harness.Find(ref target);
        harness.Worker.Run(() => harness.Images.ApplyNativeColorClear(identifier, target));
        Assert.True(harness.Images.NativeColorClearSettled(identifier, target));

        // The guest unmaps the metadata, or only its second granule; the image's data stays mapped. A clear code in what
        // remains makes the scan reach the unmapped part.
        var gone = firstByteGone ? metadataAddress : metadataAddress + granule;
        harness.Gpu.Unregister(gone, granule);
        Assert.True(harness.Memory.TryUnmapBacked(gone, granule));
        if (!firstByteGone)
            harness.Write(metadataAddress, Enumerable.Repeat((byte)0x20, (int)granule).ToArray());

        Assert.Equal(firstByteGone ? NativeColorClearPrediction.BadView : NativeColorClearPrediction.Settled,
            harness.Images.PredictNativeColorClear(identifier, target));
        harness.Worker.Run(() => harness.Images.ApplyNativeColorClear(identifier, target));
        Assert.True(harness.Images.NativeColorClearSettled(identifier, target));
        Assert.Empty(fatal.Messages);
        harness.Shutdown();
    }

    [Theory]
    [InlineData(0u, false, true)]
    [InlineData(0u, true, false)]
    [InlineData(0x40404040u, false, false)]
    public void NativeCmaskClearPublishesExpandedKeysAfterTheRegisterClear(uint fill, bool mixed, bool clears)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x20000, ReadWrite);
        var metadataAddress = address + 0x10000;
        var target = AsColorTarget(LinearRequest(address, 8, Format.R16G16B16A16Sfloat,
            GuestPixelFormat.Bits16_16_16_16Float, GuestImageType.Color2D, new Extent3D(1, 1, 1), 1, 8, 1));
        target.Description.Metadata.Kind = MetadataKind.Cmask;
        target.Description.Metadata.Range = new GuestSpan(metadataAddress, 4096);
        target.Description.Metadata.NativeColorClear = true;
        target.Description.Metadata.PackedColorClearSupported = true;
        target.Description.Metadata.PackedColorClear = new ClearColorValue(0f, 0f, 1f, 1f);
        harness.Worker.Run(() =>
        {
            var (buffer, offset) = harness.Cache.ObtainBuffer(metadataAddress, 4096, isWritten: true);
            buffer.Fill(offset, 4096, fill);
            if (mixed) buffer.Fill(offset + 4092, 4, uint.MaxValue);
            harness.Images.SynchronizeColorMetadata(target);
        });
        var identifier = harness.Find(ref target);
        harness.Worker.Run(() =>
        {
            harness.Images.ApplyNativeColorClear(identifier, target);
            harness.Images.AcquireColorTargetView(identifier, target);
        });
        var pixels = harness.ReadImageBytes(harness.Image(identifier));
        Assert.Equal(clears ? Bytes((ushort)0, (ushort)0, (ushort)0x3c00, (ushort)0x3c00) : new byte[8], pixels);
        Assert.Equal(clears ? uint.MaxValue : fill, harness.ReadUInt32(metadataAddress));
        Assert.False(harness.Images.ClearMetadata(metadataAddress));
        Assert.False(harness.Images.TryAbsorbDccFill(metadataAddress, 4096, 0));
        harness.Worker.Run(() => harness.Images.ApplyNativeColorClear(identifier, target));
        Assert.Equal(pixels, harness.ReadImageBytes(harness.Image(identifier)));
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public unsafe void NativeColorClear_VolumeFirstUsePreservesMixedSlicesAndLaterWrites(bool storage)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x80000, ReadWrite);
        var metadataAddress = address + 0x40000;
        var request = LinearRequest(address, 0x4000, Format.R16G16B16A16Sfloat,
            GuestPixelFormat.Bits16_16_16_16Float, GuestImageType.Color3D, new Extent3D(1, 1, 64), 1, 8, 1);
        if (storage) request = AsStorage(request);
        request.Description.Metadata.Kind = MetadataKind.Dcc;
        request.Description.Metadata.Range = new GuestSpan(metadataAddress, 64 * 4096);
        request.Description.Metadata.NativeColorClear = true;
        Assert.False(harness.Images.TryAbsorbDccFill(metadataAddress, 64 * 4096, 0x40404040));
        harness.Worker.Run(() =>
        {
            var (buffer, offset) = harness.Cache.ObtainBuffer(metadataAddress, 64 * 4096, isWritten: true);
            buffer.Fill(offset, 64 * 4096, 0x40404040);
            buffer.Fill(offset + 32 * 4096 + 4092, 4, uint.MaxValue);
            buffer.Fill(offset + 63 * 4096, 4096, 0x20202020);
            harness.Images.SynchronizeColorMetadata(request);
        });
        var identifier = harness.Find(ref request);
        harness.Worker.Run(() =>
        {
            harness.Images.ApplyNativeColorClear(identifier, request);
            harness.Images.AcquireTextureView(identifier, request);
        });
        var image = harness.Image(identifier);
        var pixels = harness.ReadImageBytes(image);
        for (var slice = 0; slice < 64; slice++)
        {
            Assert.Equal(slice is 32 or 63 ? (ushort)0 : (ushort)0x3c00, BitConverter.ToUInt16(pixels, slice * 8 + 6));
            var expected = slice == 32 ? 0x40404040u : slice == 63 ? 0x20202020u : uint.MaxValue;
            Assert.Equal(expected, harness.ReadUInt32(metadataAddress + (ulong)slice * 4096));
        }
        harness.Worker.Run(() =>
        {
            var command = new CommandBuffer(harness.Scheduler.Current.Handle);
            image.Transition(AccessFlags.TransferWriteBit, null, command);
            var range = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1);
            var color = new ClearColorValue(1f, 0f, 0f, 0.5f);
            _vulkan.Vk.CmdClearColorImage(command, image.Backing.Handle, ImageLayout.General, &color, 1, &range);
            harness.Images.MarkGpuWritten(identifier);
        });
        var written = harness.ReadImageBytes(image);
        harness.Worker.Run(() => harness.Images.ApplyNativeColorClear(identifier, request));
        Assert.Equal(written, harness.ReadImageBytes(image));
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }

    // Slices in a row with one clear code take one key fill and one clear. Every byte ends as it does when each slice is bound and
    // cleared alone, also where the keys lie in the memory of another image that the GPU wrote, and in a format most devices
    // clear through a proxy.
    [Theory]
    [InlineData(GuestImageType.Color2D, false, false)]
    [InlineData(GuestImageType.Color2D, true, false)]
    [InlineData(GuestImageType.Color3D, false, false)]
    [InlineData(GuestImageType.Color3D, true, false)]
    [InlineData(GuestImageType.Color2D, false, true)]
    [InlineData(GuestImageType.Color3D, false, true)]
    public unsafe void SlicesInARowWithOneClearCodeClearAtOnceWithTheBytesOfOneClearEach(GuestImageType type, bool keysUnderAnotherImage, bool packed)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        const uint slices = 16, mixed = 5, sliceBytes = 0x1000;
        var texelBytes = packed ? 2u : 4u;
        var opaque = packed ? 0xF000F000u : 0xFF000000u;
        const ulong keyBytes = 0x2000, otherSize = 32 * RowsBlockBytes;
        var expected = Run(together: false);
        var actual = Run(together: true);
        Assert.Equal([(0UL, 5 * keyBytes), (6 * keyBytes, 2 * keyBytes), (8 * keyBytes, 8 * keyBytes)], actual.KeyFills);
        Assert.Equal(expected.Pixels, actual.Pixels);
        Assert.Equal(expected.Keys, actual.Keys);
        Assert.Equal(expected.Other, actual.Other);
        for (uint slice = 0; slice < slices; slice++)
        {
            Assert.Equal(slice == mixed ? 0x55555555u : slice < 8 ? opaque : 0u, BitConverter.ToUInt32(actual.Pixels, (int)(slice * sliceBytes)));
            Assert.Equal(slice == mixed ? 0x40404040u : uint.MaxValue, BitConverter.ToUInt32(actual.Keys, (int)(slice * keyBytes)));
        }

        // The keys replaced only their own bytes of the other image.
        Assert.Equal((int)((otherSize - (keysUnderAnotherImage ? slices * keyBytes : 0)) / 4),
            System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(actual.Other).ToArray().Count(texel => texel == 0x77777777u));
        _vulkan.AssertNoValidationMessages();

        (byte[] Pixels, byte[] Keys, byte[] Other, List<(ulong Offset, ulong Size)> KeyFills) Run(bool together)
        {
            using var harness = new CacheHarness(_vulkan);
            var address = harness.MapBacked(otherSize + 4 * RowsBlockBytes, ReadWrite);
            var other = address + 4 * RowsBlockBytes;
            var keys = keysUnderAnotherImage ? other + 2 * RowsBlockBytes + 0x1000 : address + 2 * RowsBlockBytes;
            harness.Write(address, Enumerable.Repeat((byte)0x55, (int)(slices * sliceBytes)).ToArray());
            var written = LinearRequest(other, otherSize, Format.R32Uint, GuestPixelFormat.Bits32UInt,
                GuestImageType.Color2D, new Extent3D(128, 4096, 1), 1, 4, 1);
            written.Description.TileMode = GuestTileMode.RenderTarget;
            var otherIdentifier = harness.Acquire(ref written);
            harness.Worker.Run(() =>
            {
                var image = harness.Image(otherIdentifier);
                var command = new CommandBuffer(harness.Scheduler.Current.Handle);
                image.Transition(AccessFlags.TransferWriteBit, null, command);
                var color = new ClearColorValue { Uint32_0 = 0x77777777 };
                var range = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1);
                _vulkan.Vk.CmdClearColorImage(command, image.Backing.Handle, ImageLayout.General, &color, 1, &range);
                harness.Images.MarkGpuWritten(otherIdentifier);

                harness.Cache.FillDccMetadata(keys, 8 * keyBytes, 0x40404040);
                harness.Cache.FillDccMetadata(keys + mixed * keyBytes + keyBytes / 2, keyBytes / 2, uint.MaxValue);
                harness.Cache.FillDccMetadata(keys + 8 * keyBytes, 8 * keyBytes, 0);
            });

            var volume = type == GuestImageType.Color3D;
            var request = AsColorTarget(LinearRequest(address, slices * sliceBytes, packed ? Format.R4G4B4A4UnormPack16 : Format.R8G8B8A8Unorm,
                packed ? GuestPixelFormat.Bits4_4_4_4UNorm : GuestPixelFormat.Bits8_8_8_8UNorm,
                type, new Extent3D(256 / texelBytes, 16, volume ? slices : 1), volume ? 1 : slices, texelBytes, 1));
            request.Description.Metadata.Kind = MetadataKind.Dcc;
            request.Description.Metadata.Range = new GuestSpan(keys, slices * keyBytes);
            request.Description.Metadata.NativeColorClear = true;
            var fills = new List<(ulong, ulong)>();
            var identifier = ResourceSlotIdentifier.Invalid;
            for (uint slice = 0; slice < (together ? 1 : slices); slice++)
            {
                var bound = request;
                bound.View = request.View with { Type = ImageViewType.Type2DArray, BaseLayer = slice, LayerCount = together ? slices : 1 };
                bound.Description.Metadata.ColorMetadataBaseLayer = slice;
                harness.Worker.Run(() => harness.Images.SynchronizeColorMetadata(bound));
                identifier = harness.Find(ref bound);
                harness.Cache.CompleteGuestPublications = (start, size, access) =>
                {
                    if (access == GuestBufferCache.PublicationAccess.Write && start >= keys && start + size <= keys + slices * keyBytes &&
                        !fills.Contains((start - keys, size))) fills.Add((start - keys, size));
                };
                harness.Worker.Run(() => harness.Images.ApplyNativeColorClear(identifier, bound));
                harness.Cache.CompleteGuestPublications = null;
            }

            var pixels = harness.ReadImageBytes(harness.Image(identifier));
            Assert.Equal(otherIdentifier, harness.Acquire(ref written));
            var texels = harness.ReadImageBytes(harness.Image(otherIdentifier));
            var held = harness.Read(keys, (int)(slices * keyBytes));
            harness.Shutdown();
            return (pixels, held, texels, fills);
        }
    }

    // The first key of the next slice ends a run, so the keys of each slice are read through once, behind the fill in front of it.
    [Fact]
    public void SlicesWithAlternatingClearCodesAreReadThroughOnce()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        const int slices = 8;
        ImageClearBacking? backing = null;
        using var harness = new CacheHarness(_vulkan, backing: memory => backing = new ImageClearBacking(memory));
        var address = harness.MapBacked(0x20000, ReadWrite);
        var keys = address + 0x10000;
        for (var slice = 0; slice < slices; slice++)
            harness.Write(keys + (ulong)slice * 4096, Enumerable.Repeat(slice % 2 == 0 ? (byte)0x40 : (byte)0xC0, 4096).ToArray());
        var request = AsColorTarget(LinearRequest(address, slices * 256, Format.R16G16B16A16Sfloat,
            GuestPixelFormat.Bits16_16_16_16Float, GuestImageType.Color2D, new Extent3D(1, 1, 1), slices, 8, 1));
        request.View = request.View with { Type = ImageViewType.Type2DArray, LayerCount = slices };
        request.Description.Metadata.Kind = MetadataKind.Dcc;
        request.Description.Metadata.Range = new GuestSpan(keys, slices * 4096);
        request.Description.Metadata.NativeColorClear = true;
        var identifier = harness.Find(ref request);
        backing!.CountsFrom = keys;
        var reads = backing.ReadCount;
        harness.Worker.Run(() => harness.Images.ApplyNativeColorClear(identifier, request));
        // Its first key and its page, the upload in front of its fill, and that key once more at the end of the run in front of it.
        Assert.Equal(slices * 4 - 1, backing.ReadCount - reads);
        var pixels = harness.ReadImageBytes(harness.Image(identifier));
        for (var slice = 0; slice < slices; slice++)
            Assert.Equal(slice % 2 == 0 ? (ushort)0 : (ushort)0x3c00, BitConverter.ToUInt16(pixels, slice * 8));
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }

    [Fact]
    public void NativeColorClear_VolumeTargetConsumesOnlyItsDepthWindow()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x80000, ReadWrite);
        var metadataAddress = address + 0x40000;
        harness.Write(metadataAddress, Enumerable.Repeat((byte)0x40, 64 * 4096).ToArray());
        var request = AsColorTarget(LinearRequest(address, 0x4000, Format.R16G16B16A16Sfloat,
            GuestPixelFormat.Bits16_16_16_16Float, GuestImageType.Color3D, new Extent3D(1, 1, 64), 1, 8, 1));
        request.View = request.View with { Type = ImageViewType.Type2DArray, BaseLayer = 31, LayerCount = 2 };
        request.Description.Metadata.Kind = MetadataKind.Dcc;
        request.Description.Metadata.Range = new GuestSpan(metadataAddress, 64 * 4096);
        request.Description.Metadata.NativeColorClear = true;
        request.Description.Metadata.ColorMetadataBaseLayer = 31;
        harness.Worker.Run(() => harness.Images.SynchronizeColorMetadata(request));
        var identifier = harness.Find(ref request);
        harness.Worker.Run(() => harness.Images.ApplyNativeColorClear(identifier, request));
        var pixels = harness.ReadImageBytes(harness.Image(identifier));
        for (var slice = 0; slice < 64; slice++)
        {
            var cleared = slice is 31 or 32;
            Assert.Equal(cleared ? (ushort)0x3c00 : (ushort)0, BitConverter.ToUInt16(pixels, slice * 8 + 6));
            Assert.Equal(cleared ? uint.MaxValue : 0x40404040u, harness.ReadUInt32(metadataAddress + (ulong)slice * 4096));
        }
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }

    [Fact]
    public void NativeColorMetadataIsInvalidatedBeforeTargetViewAcquisition()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x210000, ReadWrite);
        var metadataAddress = address + 0x200000;
        harness.Write(metadataAddress, Enumerable.Repeat((byte)0x10, 4096).ToArray());
        var target = AsColorTarget(LinearRequest(address, 8, Format.R16G16B16A16Sfloat,
            GuestPixelFormat.Bits16_16_16_16Float, GuestImageType.Color2D, new Extent3D(1, 1, 1), 1, 8, 1));
        target.Description.Metadata.Kind = MetadataKind.Dcc;
        target.Description.Metadata.Range = new GuestSpan(metadataAddress, 4096);
        target.Description.Metadata.NativeColorClear = true;
        var identifier = harness.Find(ref target);
        harness.Worker.Run(() => harness.Images.ApplyNativeColorClear(identifier, target));
        Assert.True(harness.Images.IsMetadata(metadataAddress));
        Assert.False(harness.ImageStore.MarkCpuWrite(metadataAddress + 128, 4));
        Assert.False(harness.Images.IsMetadata(metadataAddress));
        Assert.True(harness.Image(identifier).Registered);
        harness.Shutdown();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void NativeColorClear_UsesGpuBytesAndConsumesOnlyUniformSlices(bool gpuWrite, bool mixed)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x20000, ReadWrite);
        var metadataAddress = address + 0x10000;
        harness.Write(address, Bytes((ushort)0, (ushort)0, (ushort)0, (ushort)0));
        harness.Write(metadataAddress, Enumerable.Repeat((byte)0x40, 4096).ToArray());
        var target = AsColorTarget(LinearRequest(address, 8, Format.R16G16B16A16Sfloat,
            GuestPixelFormat.Bits16_16_16_16Float, GuestImageType.Color2D, new Extent3D(1, 1, 1), 1, 8, 1));
        target.Description.Metadata.Kind = MetadataKind.Dcc;
        target.Description.Metadata.Range = new GuestSpan(metadataAddress, 4096);
        target.Description.Metadata.NativeColorClear = true;
        if (gpuWrite)
        {
            harness.Worker.Run(() =>
            {
                var (buffer, offset) = harness.Cache.ObtainBuffer(metadataAddress, 4096, isWritten: true);
                buffer.Fill(offset, 4096, 0x40404040);
                if (mixed) buffer.Fill(offset + 4092, 4, 0xffffffff);
            });
        }
        harness.Worker.Run(() => harness.Images.SynchronizeColorMetadata(target));
        var identifier = harness.Find(ref target);
        harness.Worker.Run(() => harness.Images.ApplyNativeColorClear(identifier, target));
        harness.Worker.Run(() => harness.Images.AcquireColorTargetView(identifier, target));
        var registration = harness.Image(identifier).MetadataRegistration;
        var pixels = harness.ReadImageBytes(harness.Image(identifier));
        Assert.Equal(mixed ? (ushort)0 : (ushort)0x3c00, BitConverter.ToUInt16(pixels, 6));
        Assert.Equal(mixed ? 0x40404040u : uint.MaxValue, harness.ReadUInt32(metadataAddress));
        if (!mixed)
        {
            Assert.False(harness.Images.TryAbsorbDccFill(metadataAddress, 4096, 0x40404040));
            harness.Worker.Run(() => harness.Images.ApplyNativeColorClear(identifier, target));
            Assert.Same(registration, harness.Image(identifier).MetadataRegistration);
            Assert.Equal(pixels, harness.ReadImageBytes(harness.Image(identifier)));
        }
        harness.Shutdown();
    }

    [Theory]
    [InlineData(0x20, true)]
    [InlineData(0x10, false)]
    public void NativeColorClear_PreservesOtherLayersAndUnsupportedMetadata(int code, bool clears)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x20000, ReadWrite);
        var metadataAddress = address + 0x10000;
        var original = Bytes((ushort)0x3c00, (ushort)0, (ushort)0, (ushort)0,
            (ushort)0, (ushort)0x3c00, (ushort)0, (ushort)0);
        harness.Write(address, original[..8]);
        harness.Write(address + 256, original[8..]);
        harness.Write(metadataAddress, Enumerable.Repeat((byte)0x40, 4096).ToArray());
        harness.Write(metadataAddress + 4096, Enumerable.Repeat((byte)code, 4096).ToArray());
        var target = AsColorTarget(LinearRequest(address, 512, Format.R16G16B16A16Sfloat,
            GuestPixelFormat.Bits16_16_16_16Float, GuestImageType.Color2D, new Extent3D(1, 1, 1), 2, 8, 1));
        target.View = target.View with { BaseLayer = 1, LayerCount = 1, Type = ImageViewType.Type2D };
        target.Description.Metadata.Kind = MetadataKind.Dcc;
        target.Description.Metadata.Range = new GuestSpan(metadataAddress, 8192);
        target.Description.Metadata.NativeColorClear = true;
        target.Description.Metadata.ColorMetadataBaseLayer = 1;
        target.Description.Metadata.PackedColorClearSupported = true;
        target.Description.Metadata.PackedColorClear = new ClearColorValue(0f, 0f, 1f, 1f);
        harness.Worker.Run(() => harness.Images.SynchronizeColorMetadata(target));
        var identifier = harness.Find(ref target);
        harness.Worker.Run(() => harness.Images.ApplyNativeColorClear(identifier, target));
        harness.Worker.Run(() => harness.Images.AcquireColorTargetView(identifier, target));
        var pixels = harness.ReadImageBytes(harness.Image(identifier));
        Assert.Equal(original[..8], pixels[..8]);
        Assert.Equal(clears ? Bytes((ushort)0, (ushort)0, (ushort)0x3c00, (ushort)0x3c00) : original[8..], pixels[8..]);
        Assert.Equal(0x40404040u, harness.ReadUInt32(metadataAddress));
        Assert.Equal(clears ? uint.MaxValue : 0x10101010u, harness.ReadUInt32(metadataAddress + 4096));
        harness.Shutdown();
    }

    // A texture can grow a surface into a mip chain whose range covers the surface's metadata slice. The fill that
    // consumes the clear code then writes inside the image, and the clear must survive it.
    [Fact]
    public void NativeColorClear_SurvivesTheFillThatConsumesItsCodeInsideTheImage()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x20000, ReadWrite);
        var metadataAddress = address + 0x3000;
        harness.Write(metadataAddress, Enumerable.Repeat((byte)0x40, 4096).ToArray());
        var chain = LinearRequest(address, 0x4008, Format.R16G16B16A16Sfloat,
            GuestPixelFormat.Bits16_16_16_16Float, GuestImageType.Color2D, new Extent3D(2, 2, 1), 1, 8, 1);
        chain.Description.Resources = new SubresourceCount(2, 1);
        chain.Description.MipLayout[0] = new MipLevelLayout { Offset = 0, Size = 32, Pitch = 2, Height = 2 };
        chain.Description.MipLayout[1] = new MipLevelLayout { Offset = 0x4000, Size = 8, Pitch = 1, Height = 1 };
        chain.View = chain.View with { LevelCount = 2 };
        var chainIdentifier = harness.Find(ref chain);
        var target = AsColorTarget(chain);
        target.Description.Resources = new SubresourceCount(1, 1);
        target.View = target.View with { LevelCount = 1 };
        target.Description.Metadata.Kind = MetadataKind.Dcc;
        target.Description.Metadata.Range = new GuestSpan(metadataAddress, 4096);
        target.Description.Metadata.NativeColorClear = true;
        harness.Worker.Run(() => harness.Images.SynchronizeColorMetadata(target));
        var identifier = harness.Find(ref target);
        Assert.Equal(chainIdentifier, identifier);
        harness.Worker.Run(() => harness.Images.ApplyNativeColorClear(identifier, target));
        Assert.False(harness.Image(identifier).IsBufferModified);
        harness.Worker.Run(() => harness.Images.AcquireColorTargetView(identifier, target));
        var opaqueBlack = Enumerable.Range(0, 4).SelectMany(_ => Bytes((ushort)0, (ushort)0, (ushort)0, (ushort)0x3c00)).ToArray();
        Assert.Equal(opaqueBlack, harness.ReadImageBytes(harness.Image(identifier)));
        Assert.Equal(uint.MaxValue, harness.ReadUInt32(metadataAddress));
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }
}
