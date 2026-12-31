// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Reflection;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Buffers;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using Silk.NET.Vulkan;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;

namespace SharpEmu.Libs.Tests.Gpu.Images;

public sealed partial class GuestImageCacheTests
{
    private static ImageRequest GrowthRequest(ulong address, uint layers, GuestTileMode tile)
    {
        var request = LinearRequest(address, 65536UL * layers, Format.R32Uint, GuestPixelFormat.Bits32UInt,
            GuestImageType.Color2D, new Extent3D(128, 128, 1), layers, 4, 1);
        request.Description.TileMode = tile;
        return request;
    }

    // The views of a cube's faces can name last slices past its end (5, 11, 17, ... 35) when their draws select no slice. The memory
    // after the cube is not the cube's.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SlicesNoDrawReaches_DoNotEnlargeTheTarget(bool depth)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var fatal = new FatalScope();
        using var harness = new CacheHarness(_vulkan);
        const uint slice = 0x10000;
        ImageRequest View(ulong address, uint first, uint last)
        {
            var request = depth
                ? ImageRequestBuilders.DepthTarget(RegisterWords.Depth(address, 128, 128) with { DepthView = first | (last << 13) },
                    harness.Vulkan.DeviceInfo)!.Value.Request
                : ImageRequestBuilders.ColorTarget(RegisterWords.Color(address, 128, 128, GuestTileMode.RenderTarget, sliceStart: first, sliceMax: last),
                    0xF, 0, false)!.Value.Request;
            request.ReachedLayers = first + 1;
            harness.Images.LeaveOutUnreachedLayers(ref request);
            Assert.Equal(request.Description.Resources.Layers * slice, request.Description.Data.Size);
            return request;
        }

        var cube = harness.MapBackedPrefix(36 * slice, 12 * slice);
        var whole = View(cube, 0, 5);
        var image = harness.Acquire(ref whole);
        Assert.Equal((6u, 6u), (whole.Description.Resources.Layers, whole.View.LayerCount));
        for (var face = 1u; face < 6; face++)
        {
            var view = View(cube, face, face * 6 + 5);
            Assert.Equal((6u, face, 1u), (view.Description.Resources.Layers, view.View.BaseLayer, view.View.LayerCount));
            Assert.Equal(image, harness.Acquire(ref view));
        }

        // Without an image, a view keeps its slices while all of them are mapped.
        var other = harness.MapBackedPrefix(36 * slice, 12 * slice);
        Assert.Equal(12u, View(other, 1, 11).Description.Resources.Layers);
        Assert.Equal(3u, View(other, 2, 17).Description.Resources.Layers);
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }

    [Theory]
    [InlineData(GuestTileMode.Linear, false)]
    [InlineData(GuestTileMode.RenderTarget, false)]
    [InlineData(GuestTileMode.Linear, true)]
    [InlineData(GuestTileMode.RenderTarget, true)]
    public unsafe void ArrayGrowth_PreservesNativePrefixAndUploadsNewLayer(GuestTileMode tile, bool cpuWrite)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(8 * 65536, ReadWrite);
        var bytes = Enumerable.Repeat((byte)0x33, 3 * 65536).ToArray();
        for (var index = 2 * 65536; index < bytes.Length; index++) bytes[index] = (byte)(index * 37 + (index >> 8));
        harness.Write(address, bytes);
        harness.Write(address + 4 * 65536, bytes);
        var reference = GrowthRequest(address + 4 * 65536, 3, tile);
        var referenceId = harness.Acquire(ref reference);
        var expected = harness.ReadImageBytes(harness.Image(referenceId));
        var original = GrowthRequest(address, 2, tile);
        var sourceId = harness.Acquire(ref original);
        var source = harness.Image(sourceId);
        harness.Worker.Run(() =>
        {
            var command = new CommandBuffer(harness.Scheduler.Current.Handle);
            source.Transition(AccessFlags.TransferWriteBit, null, command);
            var clear = new ClearColorValue { Uint32_0 = 0x77777777 };
            var range = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 2);
            harness.Vulkan.Vk.CmdClearColorImage(command, source.Backing.Handle, ImageLayout.General, &clear, 1, &range);
        });
        harness.MarkGpuWritten(sourceId);
        if (cpuWrite)
        {
            for (ulong offset = 0; offset < 2 * 65536; offset += 4096) harness.WriteFault(address + offset);
            harness.Write(address, Enumerable.Repeat((byte)0x55, 2 * 65536).ToArray());
        }

        var grown = GrowthRequest(address, 3, tile);
        Assert.True(GuestImageCache.CanUploadArrayGrowthSuffix(original.Description, grown.Description));
        var grownId = harness.Acquire(ref grown);
        Assert.NotEqual(sourceId, grownId);
        Assert.False(source.Registered);
        Assert.True(source.Backing.Exists);
        var pixels = harness.ReadImageBytes(harness.Image(grownId));
        Assert.Equal(3 * 65536, pixels.Length);
        Assert.True(pixels.Take(2 * 65536).All(value => value == (cpuWrite ? (byte)0x55 : (byte)0x77)));
        Assert.True(pixels.AsSpan(2 * 65536).SequenceEqual(expected.AsSpan(2 * 65536)));
        harness.Finish();
        Assert.False(source.Backing.Exists);
        _vulkan.AssertNoValidationMessages();
    }

    // A program writes the first layer of an array through a raw integer view, and the array is read in its own format later. It
    // starts with the layer the GPU wrote; the other layers come from guest memory.
    [Fact]
    public unsafe void ArrayGrowth_KeepsALayerWrittenInAnotherFormat()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(6 * 65536, ReadWrite);
        harness.Write(address, Enumerable.Repeat((byte)0x33, 6 * 65536).ToArray());
        var face = AsStorage(GrowthRequest(address, 1, GuestTileMode.RenderTarget));
        var faceId = harness.Acquire(ref face);
        harness.Worker.Run(() =>
        {
            var image = harness.Image(faceId);
            var command = new CommandBuffer(harness.Scheduler.Current.Handle);
            image.Transition(AccessFlags.TransferWriteBit, null, command);
            var clear = new ClearColorValue { Uint32_0 = 0x77777777 };
            var range = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1);
            harness.Vulkan.Vk.CmdClearColorImage(command, image.Backing.Handle, ImageLayout.General, &clear, 1, &range);
        });
        harness.MarkGpuWritten(faceId);

        var cube = GrowthRequest(address, 6, GuestTileMode.RenderTarget);
        cube.Description.PixelFormat = Format.B10G11R11UfloatPack32;
        cube.Description.GuestFormat = GuestPixelFormat.Bits11_11_10Float;
        cube.View = cube.View with { Format = Format.B10G11R11UfloatPack32 };
        var pixels = harness.ReadImageBytes(harness.Image(harness.Acquire(ref cube)));
        Assert.Equal(6 * 65536, pixels.Length);
        Assert.All(pixels[..65536], value => Assert.Equal(0x77, value));
        Assert.All(pixels[65536..], value => Assert.Equal(0x33, value));
        harness.Shutdown();
    }

    // An array of one level takes the memory of a chain of five levels the GPU wrote, in its format or in another one of the same
    // texels. Neither holds the other, so the array gets an image of its own with every layer. Its second layer lies where level 0
    // of the chain does, behind the block of the smaller levels, and holds what the GPU wrote there, before the array was made or since.
    [Theory]
    [InlineData(GuestPixelFormat.Bits32_32_32_32Float)]
    [InlineData(GuestPixelFormat.Bits32_32_32_32UInt)]
    [InlineData(GuestPixelFormat.Bits32_32_32_32Float, true)]
    public void AnArrayOverAChainOfLevelsGetsItsOwnImage(GuestPixelFormat format, bool target = false)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var fatal = new FatalScope();
        using var harness = new CacheHarness(_vulkan);
        const uint layers = 6;
        var address = harness.MapBacked(0x20000, ReadWrite);
        var bytes = Enumerable.Range(0, 0x10000).Select(value => (byte)(value * 37 + (value >> 8))).ToArray();
        harness.Write(address, bytes);
        harness.Write(address + 0x10000, bytes);
        var chain = ImageRequestBuilders.Texture(RegisterWords.Texture(address, GuestPixelFormat.Bits32_32_32_32Float, 16, 16,
            tile: GuestTileMode.Standard4KB, lastLevel: 4, maxMip: 4), StreamedShape).Request;
        var chainId = harness.Acquire(ref chain);
        harness.MarkGpuWritten(chainId);
        harness.Write(address, new byte[0x2000]);

        ImageRequest Array(ulong at) => ImageRequestBuilders.Texture(RegisterWords.Texture(at, format, 16, 16, GuestImageType.Color2DArray,
            GuestTileMode.Standard4KB, layers: layers), StreamedShape with { Arrayed = true }).Request;
        var request = target ? AsColorTarget(Array(address)) : Array(address);
        var imageId = harness.Acquire(ref request);
        var image = harness.Image(imageId);
        Assert.Equal(new SubresourceCount(1, layers), image.Description.Resources);
        var reference = Array(address + 0x10000);
        Assert.Equal(harness.ReadImageBytes(harness.Image(harness.Acquire(ref reference)))[0x1000..], harness.ReadImageBytes(image)[0x1000..]);

        if (!target)
        {
            ClearColor(harness, chainId, 0x11111111u);
            ReuseOrAcquireTexture(harness, imageId, request);
            Assert.All(harness.ReadImageBytes(image)[0x1000..0x2000].Chunk(4), word => Assert.Equal(Bytes(0x11111111u), word));
        }

        Assert.Empty(fatal.Messages);
        harness.Shutdown();
    }

    [Fact]
    public void ArrayGrowth_RejectsUnprovenLayouts()
    {
        var source = GrowthRequest(0x10000, 2, GuestTileMode.RenderTarget).Description;
        var target = GrowthRequest(0x10000, 3, GuestTileMode.RenderTarget).Description;
        Assert.True(GuestImageCache.CanUploadArrayGrowthSuffix(source, target));
        var changed = target;
        changed.Pitch++;
        Assert.False(GuestImageCache.CanUploadArrayGrowthSuffix(source, changed));
        changed = target; changed.Resources = changed.Resources with { Levels = 2 };
        Assert.False(GuestImageCache.CanUploadArrayGrowthSuffix(source, changed));
        changed = target; changed.TileMode = GuestTileMode.Linear;
        Assert.False(GuestImageCache.CanUploadArrayGrowthSuffix(source, changed));
        changed = target; changed.Metadata.Kind = MetadataKind.Dcc; changed.Metadata.Range = new(0x80000, 4096);
        Assert.False(GuestImageCache.CanUploadArrayGrowthSuffix(source, changed));
        changed = target; changed.Type = GuestImageType.Color3D;
        Assert.False(GuestImageCache.CanUploadArrayGrowthSuffix(source, changed));
        changed = target; changed.Samples = 2;
        Assert.False(GuestImageCache.CanUploadArrayGrowthSuffix(source, changed));
        changed = target; changed.Data = new(target.Data.Address, target.Data.Size - 4);
        Assert.False(GuestImageCache.CanUploadArrayGrowthSuffix(source, changed));
    }

    [Fact]
    public void ArrayGrowth_FailedInitializationKeepsSourceRegistered()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var fatal = new FatalScope();
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(4 * 65536, ReadWrite);
        var request = GrowthRequest(address, 2, GuestTileMode.Linear);
        var sourceId = harness.Acquire(ref request);
        var source = harness.Image(sourceId);
        harness.MarkGpuWritten(sourceId);
        source.Binding.IsBound = true;
        var bad = GrowthRequest(address, 3, GuestTileMode.Linear).Description;
        bad.GuestFormat = (GuestPixelFormat)uint.MaxValue;
        var grow = typeof(GuestImageCache).GetMethod("GrowImage", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Assert.Throws<TargetInvocationException>(() => harness.Worker.Run(() => grow.Invoke(harness.Images, [bad, sourceId])));
        Assert.True(source.Registered);
        Assert.True(source.IsGpuModified);
        Assert.True(source.Backing.Exists);
        Assert.False(source.Binding.NeedsRebind);
        Assert.Equal(sourceId, harness.Find(ref request));
        harness.Finish();
        _vulkan.AssertNoValidationMessages();
    }
}
