// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Buffers;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using Silk.NET.Vulkan;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;

namespace SharpEmu.Libs.Tests.Gpu.Images;

public sealed partial class GuestImageCacheTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ImageTypeReplacementPreservesLayersOutsideTheRequestedRange(bool startWithTwoDimensions, bool gpuModified)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        const uint width = 64;
        const uint deviceValue = 0x50607080;
        var address = harness.MapBacked(0x10000, ReadWrite);
        var original = Enumerable.Range(0, 128).Select(index => 0x10203040u + (uint)index).ToArray();
        harness.Write(address, Bytes(original));
        var source = SingletonRequest(address, 2, startWithTwoDimensions);
        source.Description.Extent.Width = width;
        source.Description.Pitch = width;
        ImageRequestBuilders.PopulateTextureMipLayout(ref source.Description);
        var sourceIdentifier = harness.Acquire(ref source);
        if (gpuModified)
            Assert.True(harness.Worker.Run(() => harness.Images.TryClearImageFromBuffer(address, 512, deviceValue)));

        var destination = SingletonRequest(address, 1, !startWithTwoDimensions);
        destination.Description.Extent.Width = width;
        destination.Description.Pitch = width;
        ImageRequestBuilders.PopulateTextureMipLayout(ref destination.Description);
        var replacementIdentifier = harness.Acquire(ref destination);
        var replacement = harness.Image(replacementIdentifier);
        Assert.NotEqual(sourceIdentifier, replacementIdentifier);
        Assert.Equal(source.Description.Data, replacement.Description.Data);
        Assert.Equal(source.Description.Resources, replacement.Description.Resources);
        Assert.Equal(source.Description.Pitch, replacement.Description.Pitch);
        Assert.True(replacement.SupportsViewType(destination.View));
        Assert.Equal(gpuModified, replacement.IsGpuModified);
        Assert.Equal(Bytes(gpuModified ? Enumerable.Repeat(deviceValue, 128).ToArray() : original), harness.ReadImageBytes(replacement));
        Assert.Equal(Bytes(original), harness.Read(address, 512));
        harness.Shutdown();
    }

    [Theory]
    [InlineData(false, false, 1u)]
    [InlineData(false, true, 1u)]
    [InlineData(true, false, 1u)]
    [InlineData(true, true, 1u)]
    [InlineData(false, false, 2u)]
    [InlineData(false, true, 2u)]
    [InlineData(true, false, 2u)]
    [InlineData(true, true, 2u)]
    public void SingletonImageTypeChangePreservesContentsAndKeepsTheSourceImage(
        bool startWithTwoDimensions, bool gpuModified, uint layers)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        const uint guestValue = 0x10203040;
        const uint deviceValue = 0x50607080;
        const ulong sliceSize = 256;
        var address = harness.MapBacked(0x10000, ReadWrite);
        for (uint layer = 0; layer < layers; layer++)
            harness.Write(address + layer * sliceSize, Bytes(guestValue + layer));

        var source = SingletonRequest(address, layers, startWithTwoDimensions);
        var sourceIdentifier = harness.Acquire(ref source);
        var sourceImage = harness.Image(sourceIdentifier);
        sourceImage.Binding.IsBound = true;
        if (gpuModified)
        {
            Assert.True(harness.Worker.Run(() =>
                harness.Images.TryClearImageFromBuffer(address, layers * sliceSize, deviceValue)));
        }

        var destination = SingletonRequest(address, layers, !startWithTwoDimensions);
        var destinationIdentifier = harness.Acquire(ref destination);
        var destinationImage = harness.Image(destinationIdentifier);
        Assert.NotEqual(sourceIdentifier, destinationIdentifier);
        // The image of the other type is kept beside the new one, which starts with its guest or GPU-written contents.
        Assert.True(sourceImage.Registered);
        Assert.False(sourceImage.Binding.NeedsRebind);
        Assert.NotEqual(0ul, sourceImage.Backing.Handle.Handle);
        Assert.Equal(startWithTwoDimensions ? ImageType.Type1D : ImageType.Type2D, destinationImage.Backing.ImageType);
        Assert.True(destinationImage.SupportsViewType(destination.View));
        Assert.Equal(gpuModified, destinationImage.IsGpuModified);
        Assert.Equal(destinationIdentifier, harness.Find(ref destination));

        var expected = Enumerable.Range(0, (int)layers)
            .Select(layer => gpuModified ? deviceValue : guestValue + (uint)layer).ToArray();
        Assert.Equal(Bytes(expected), harness.ReadImageBytes(destinationImage));
        for (uint layer = 0; layer < layers; layer++)
            Assert.Equal(Bytes(guestValue + layer), harness.Read(address + layer * sliceSize, sizeof(uint)));

        var restoredIdentifier = harness.Acquire(ref source);
        Assert.Equal(sourceIdentifier, restoredIdentifier);
        Assert.Equal(Bytes(expected), harness.ReadImageBytes(harness.Image(restoredIdentifier)));
        harness.Shutdown();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SingletonImageTypeReplacementUsesTheCurrentBufferContents(bool startWithTwoDimensions)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        harness.Write(address, Bytes(0x10203040u));
        var source = SingletonRequest(address, 1, startWithTwoDimensions);
        var sourceIdentifier = harness.Acquire(ref source);
        harness.Worker.Run(() =>
        {
            var (buffer, offset) = harness.Cache.ObtainBuffer(address, 256, isWritten: true, isTexelBuffer: true);
            buffer.Fill(offset, 256, 0x50607080u);
            harness.Images.InvalidateMemoryFromGpu(address, 256);
        });
        Assert.True(harness.Image(sourceIdentifier).IsBufferModified);

        var destination = SingletonRequest(address, 1, !startWithTwoDimensions);
        var destinationIdentifier = harness.Acquire(ref destination);
        Assert.NotEqual(sourceIdentifier, destinationIdentifier);
        Assert.True(harness.Image(destinationIdentifier).SupportsViewType(destination.View));
        Assert.Equal(Bytes(0x50607080u), harness.ReadImageBytes(harness.Image(destinationIdentifier)));
        harness.Shutdown();
    }

    // A texture the guest reads both as 1D and as 2D keeps one image of each type instead of replacing one with the other
    // on every lookup.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ASingleRowTextureReadAsBothTypesKeepsOneImageOfEach(bool startWithTwoDimensions)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        harness.Write(address, Bytes(0x10203040u));
        var first = SingletonRequest(address, 1, startWithTwoDimensions);
        var second = SingletonRequest(address, 1, !startWithTwoDimensions);
        var firstIdentifier = harness.Acquire(ref first);
        var secondIdentifier = harness.Acquire(ref second);
        Assert.NotEqual(firstIdentifier, secondIdentifier);
        for (var round = 0; round < 3; round++)
        {
            first = SingletonRequest(address, 1, startWithTwoDimensions);
            second = SingletonRequest(address, 1, !startWithTwoDimensions);
            Assert.Equal(firstIdentifier, harness.Acquire(ref first));
            Assert.Equal(secondIdentifier, harness.Acquire(ref second));
        }

        Assert.True(harness.Image(firstIdentifier).Registered);
        Assert.True(harness.Image(secondIdentifier).Registered);
        Assert.Equal(Bytes(0x10203040u), harness.ReadImageBytes(harness.Image(firstIdentifier)));
        Assert.Equal(Bytes(0x10203040u), harness.ReadImageBytes(harness.Image(secondIdentifier)));
        harness.Shutdown();
    }

    // A texture the GPU wrote (the game's 1x1 default texture: a 1D T# that a bindless table also reads through its 2D
    // class) and that is then read as both types replaces its image once, not on every lookup.
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void AGpuWrittenSingleRowTextureReadAsBothTypesIsNotRecreatedOnEveryLookup(bool startWithTwoDimensions, bool fill)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        harness.Write(address, Bytes(0x10203040u));
        var first = SingletonRequest(address, 1, startWithTwoDimensions);
        _ = harness.Acquire(ref first);
        if (fill)
        {
            Assert.True(harness.Worker.Run(() => harness.Images.TryClearImageFromBuffer(address, 256, 0x50607080u)));
        }
        else
        {
            harness.Worker.Run(() =>
            {
                var (buffer, offset) = harness.Cache.ObtainBuffer(address, 256, isWritten: true, isTexelBuffer: true);
                buffer.Fill(offset, 256, 0x50607080u);
                harness.Images.InvalidateMemoryFromGpu(address, 256);
            });
        }

        var second = SingletonRequest(address, 1, !startWithTwoDimensions);
        _ = harness.Acquire(ref second);
        first = SingletonRequest(address, 1, startWithTwoDimensions);
        var firstIdentifier = harness.Acquire(ref first);
        second = SingletonRequest(address, 1, !startWithTwoDimensions);
        var secondIdentifier = harness.Acquire(ref second);
        for (var round = 0; round < 3; round++)
        {
            first = SingletonRequest(address, 1, startWithTwoDimensions);
            second = SingletonRequest(address, 1, !startWithTwoDimensions);
            Assert.Equal(firstIdentifier, harness.Acquire(ref first));
            Assert.Equal(secondIdentifier, harness.Acquire(ref second));
        }

        Assert.Equal(Bytes(0x50607080u), harness.ReadImageBytes(harness.Image(firstIdentifier)));
        Assert.Equal(Bytes(0x50607080u), harness.ReadImageBytes(harness.Image(secondIdentifier)));
        harness.Shutdown();
    }

    // Once one twin is GPU-written, the other holds stale contents: its next lookup retires it and grows the written image
    // into its type.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AGpuWriteToOneSingleRowTwinRetiresTheOther(bool writeTwoDimensions)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        harness.Write(address, Bytes(0x10203040u));
        var written = SingletonRequest(address, 1, writeTwoDimensions);
        var other = SingletonRequest(address, 1, !writeTwoDimensions);
        var otherIdentifier = harness.Acquire(ref other);
        var writtenIdentifier = harness.Acquire(ref written);
        var otherImage = harness.Image(otherIdentifier);
        var writtenImage = harness.Image(writtenIdentifier);
        Assert.Same(writtenImage, otherImage.DimensionTwin);
        writtenImage.MarkGpuModified();
        Assert.True(otherImage.DimensionTwinStale);

        other = SingletonRequest(address, 1, !writeTwoDimensions);
        var refreshedIdentifier = harness.Acquire(ref other);
        Assert.NotEqual(otherIdentifier, refreshedIdentifier);
        Assert.False(otherImage.Registered);
        Assert.True(harness.Image(refreshedIdentifier).IsGpuModified);
        Assert.True(harness.Image(refreshedIdentifier).SupportsViewType(other.View));
        harness.Shutdown();
    }

    // Twins hold one texture: after a GPU write to either one (also once the twin was made from a GPU-written partner), a
    // read of either type sees that write, round after round.
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void AGpuWriteToEitherSingleRowTwinIsWhatBothTypesReadNext(bool startWithTwoDimensions, bool partnerGpuWritten)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        harness.Write(address, Bytes(0x10203040u));
        var first = SingletonRequest(address, 1, startWithTwoDimensions);
        var firstIdentifier = harness.Acquire(ref first);
        if (partnerGpuWritten)
        {
            ClearSingleRowImage(harness, firstIdentifier, 0x11111111u);
        }

        var second = SingletonRequest(address, 1, !startWithTwoDimensions);
        _ = harness.Acquire(ref second);
        var writes = new[] { (startWithTwoDimensions, 0x22222222u), (!startWithTwoDimensions, 0x33333333u), (startWithTwoDimensions, 0x44444444u) };
        foreach (var (writeTwoDimensions, value) in writes)
        {
            var written = SingletonRequest(address, 1, writeTwoDimensions);
            ClearSingleRowImage(harness, harness.Acquire(ref written), value);
            foreach (var twoDimensions in new[] { !writeTwoDimensions, writeTwoDimensions })
            {
                var read = SingletonRequest(address, 1, twoDimensions);
                Assert.Equal(Bytes(value), harness.ReadImageBytes(harness.Image(harness.Acquire(ref read))));
            }
        }

        harness.Shutdown();
    }

    // Both twins written before the next lookup (one dispatch storing through a 1D and a 2D view): the later write holds the
    // texture, and the earlier twin is the stale one.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GpuWritesToBothSingleRowTwinsKeepTheLaterOne(bool laterTwoDimensions)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        harness.Write(address, Bytes(0x10203040u));
        var earlier = SingletonRequest(address, 1, !laterTwoDimensions);
        var later = SingletonRequest(address, 1, laterTwoDimensions);
        var earlierIdentifier = harness.Acquire(ref earlier);
        var laterIdentifier = harness.Acquire(ref later);
        Assert.Same(harness.Image(earlierIdentifier), harness.Image(laterIdentifier).DimensionTwin);
        ClearSingleRowImage(harness, earlierIdentifier, 0x22222222u);
        ClearSingleRowImage(harness, laterIdentifier, 0x33333333u);
        foreach (var twoDimensions in new[] { !laterTwoDimensions, laterTwoDimensions })
        {
            var read = SingletonRequest(address, 1, twoDimensions);
            Assert.Equal(Bytes(0x33333333u), harness.ReadImageBytes(harness.Image(harness.Acquire(ref read))));
        }

        Assert.True(harness.Image(laterIdentifier).Registered);

        harness.Shutdown();
    }

    private static unsafe void ClearSingleRowImage(CacheHarness harness, ResourceSlotIdentifier imageIdentifier, uint value)
    {
        var image = harness.Image(imageIdentifier);
        harness.Worker.Run(() =>
        {
            var command = new CommandBuffer(harness.Scheduler.Current.Handle);
            image.Transition(AccessFlags.TransferWriteBit, null, command);
            var clear = new ClearColorValue { Uint32_0 = value };
            var range = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1);
            harness.Vulkan.Vk.CmdClearColorImage(command, image.Backing.Handle, ImageLayout.General, &clear, 1, &range);
        });
        harness.MarkGpuWritten(imageIdentifier);
    }

    // The game's 1x1 default texture: a program writes it as storage every frame and bindless tables read it as a 1D and as
    // a 2D texture. Each write may replace the stale twin once, but the images over its memory stay one of each type (the
    // game reached 127 write watches on the page and failed).
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void ASingleRowImageWrittenAsStorageAndReadAsBothTypesKeepsOneImageOfEachType(bool storageTwoDimensions, bool readTwoDimensionsFirst)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        harness.Write(address, Bytes(0x10203040u));
        var images = new List<CachedImage>();
        var counts = new List<int>();
        for (var round = 0; round < 6; round++)
        {
            var storage = SingletonRequest(address, 1, storageTwoDimensions);
            storage.Role = ImageRole.StorageImage;
            var written = harness.Image(harness.Acquire(ref storage));
            Assert.True(written.SupportsViewType(storage.View));
            written.MarkGpuModified();
            images.Add(written);
            foreach (var twoDimensions in new[] { readTwoDimensionsFirst, !readTwoDimensionsFirst })
            {
                var texture = SingletonRequest(address, 1, twoDimensions);
                var read = harness.Image(harness.Acquire(ref texture));
                Assert.True(read.SupportsViewType(texture.View));
                images.Add(read);
            }

            counts.Add(images.Distinct().Count(image => image.Registered));
        }

        Assert.True(counts.All(count => count <= 2), $"registered images per round: {string.Join(",", counts)}");
        harness.Shutdown();
    }

    [Fact]
    public void SingletonVolumeKeepsItsCompatibleTwoDimensionalView()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        harness.Write(address, Bytes(0x10203040u));
        var volume = SingletonRequest(address, 1, true);
        volume.Description.Type = GuestImageType.Color3D;
        volume.View = volume.View with { Type = ImageViewType.Type3D };
        var volumeIdentifier = harness.Acquire(ref volume);

        var slice = SingletonRequest(address, 1, true);
        Assert.Equal(volumeIdentifier, harness.Acquire(ref slice));
        Assert.Equal(ImageType.Type3D, harness.Image(volumeIdentifier).Backing.ImageType);
        Assert.Equal(Bytes(0x10203040u), harness.ReadImageBytes(harness.Image(volumeIdentifier)));
        harness.Shutdown();
    }

    // A program can read a two-dimensional texture as a volume. Its image is not 3D, and an image made from the texture's
    // description would not be either: the lookup finds the same image again instead of making a new one each time.
    [Fact]
    public void TwoDimensionalTextureReadAsVolumeIsFoundAgain()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var request = VolumeViewOfTexture(address);
        var imageIdentifier = harness.Find(ref request);
        var images = harness.Images.ImageCount;

        for (var lookup = 0; lookup < 3; lookup++)
        {
            var again = VolumeViewOfTexture(address);
            Assert.Equal(imageIdentifier, harness.Find(ref again));
        }

        Assert.Equal(images, harness.Images.ImageCount);
        Assert.False(harness.Image(imageIdentifier).SupportsViewType(request.View));
        harness.Shutdown();
    }

    // The memory of a row of texels now holds a larger picture of the same width and height.
    [Fact]
    public void ALargerPictureOverRowsOfTexelsGetsAnImageOfItsOwn()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var rows = SingletonRequest(address, 1, twoDimensions: false);
        var picture = SingletonRequest(address, 2, twoDimensions: true);
        Assert.NotEqual(harness.Acquire(ref rows), harness.Acquire(ref picture));
        harness.Shutdown();
    }

    // Whatever image holds the memory of a cube map's faces, the cube view gets one that serves it, and the same one each time.
    [Theory]
    [InlineData("color target")]
    [InlineData("depth target")]
    [InlineData("storage of eight layers")]
    [InlineData("one face")]
    [InlineData("row of texels")]
    public void ACubeViewIsServedOverAnyImageOfItsMemory(string earlier)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x20000, ReadWrite);
        var size = earlier == "row of texels" ? 1u : 4u;
        ImageRequest Layers(uint layers) => LinearRequest(address, layers * 256ul, Format.R32Sfloat, GuestPixelFormat.Bits32Float,
            GuestImageType.Color2D, new Extent3D(size, size, 1), layers, sizeof(uint), 1);
        var cube = Layers(6);
        var first = earlier switch
        {
            "color target" => AsColorTarget(Layers(6)),
            "depth target" => AsDepthTarget(Layers(6), Format.D32Sfloat),
            "storage of eight layers" => AsStorage(Layers(8)),
            "one face" => Layers(1),
            _ => SingletonRequest(address, 6, twoDimensions: false),
        };
        harness.Acquire(ref first);
        cube.View = cube.View with { Type = ImageViewType.TypeCubeArray, LayerCount = 6 };
        var again = cube;
        var identifier = harness.Acquire(ref cube);
        Assert.True(harness.Image(identifier).SupportsViewType(cube.View));
        Assert.Equal(identifier, harness.Acquire(ref again));
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }

    // Three 32-bit floats per texel, as in a curve a particle shader reads. The rows of 100 texels are padded from 1200 to 1280 bytes.
    [Theory]
    [InlineData(256, 1)]
    [InlineData(100, 4)]
    public void ThreeChannelFloatTexture_HoldsTheGuestTexels(int width, int height)
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var fatal = new FatalScope();
        using var harness = new CacheHarness(_vulkan);
        var address = harness.MapBacked(0x10000, ReadWrite);
        var rowBytes = (width * 12 + 255) / 256 * 256;
        var guest = new byte[rowBytes * height];
        new System.Random(1).NextBytes(guest);
        harness.Write(address, guest);
        var request = ImageRequestBuilders.Texture(
            RegisterWords.Texture(address, GuestPixelFormat.Bits32_32_32Float, (uint)width, (uint)height), StreamedShape).Request;

        var image = harness.Image(harness.Acquire(ref request));

        Assert.Equal(Enumerable.Range(0, height).SelectMany(row => guest.Skip(row * rowBytes).Take(width * 12)), harness.ReadImageBytes(image));
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }

    private static ImageRequest VolumeViewOfTexture(ulong address)
    {
        var request = LinearRequest(address, 64 * 64 * sizeof(uint), Format.R32Uint, GuestPixelFormat.Bits32UInt, GuestImageType.Color2D,
            new Extent3D(64, 64, 1), 1, sizeof(uint), 1);
        request.View = request.View with { Type = ImageViewType.Type3D };
        return request;
    }

    private static ImageRequest SingletonRequest(ulong address, uint layers, bool twoDimensions)
    {
        var request = LinearRequest(address, layers * 256ul, Format.R32Uint, GuestPixelFormat.Bits32UInt,
            twoDimensions ? GuestImageType.Color2D : GuestImageType.Color1D,
            new Extent3D(1, 1, 1), layers, sizeof(uint), 1);
        request.View = request.View with
        {
            Type = twoDimensions
                ? layers == 1 ? ImageViewType.Type2D : ImageViewType.Type2DArray
                : layers == 1 ? ImageViewType.Type1D : ImageViewType.Type1DArray,
        };
        return request;
    }
}
