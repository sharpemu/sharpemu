// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.Libs.VideoOut;
using SharpEmu.ShaderCompiler.Resources;
using Xunit;

namespace SharpEmu.Libs.Tests.VideoOut;

// Image lookups of one memory with one texel layout find one cached image; another texel size at the same base is another
// image.
public sealed unsafe partial class RenderHostDeviceTests
{
    private static readonly ImageResource FloatSampledImage = new()
    {
        ResourceClass = SharpEmu.ShaderCompiler.Resources.ImageResourceClass.Sampled,
        NumericClass = ImageNumericClass.Float,
        Dimension = ImageDimension.Dim2D,
        Read = true,
    };

    // A history written as 32_UINT through a storage binding in one frame and read as 9_9_9_E5 through a texture in the next is
    // one memory with one 32-bit texel layout. The read finds the written image and views it in its own format, so it reads
    // what the GPU wrote, not a second image that only guest uploads refresh. Either order finds one image.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ImageLookup_SharedExponentReadAndUintWriteOfOneMemoryBindOneImage(bool writeFirst)
    {
        if (!Ready()) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        using var fatal = new FatalScope();
        presenter.LoadRenderingCommands();
        var history = presenter.Harness.MapBacked(0x10000, ImageCacheTestSupport.ReadWrite);
        var writer = FixedProgramProvider.EmptyProgram(ShaderStageKind.Compute, 0xE1, new ShaderResourceInfo { Images = [UintStorageImage] });
        var reader = FixedProgramProvider.EmptyProgram(ShaderStageKind.Compute, 0xE2, new ShaderResourceInfo { Images = [FloatSampledImage] });
        uint[] written = RegisterWords.Texture(history, GuestPixelFormat.Bits32UInt, 16, 16);
        uint[] read = RegisterWords.Texture(history, GuestPixelFormat.Bits9_9_9_5Float, 16, 16);

        (ResourceSlotIdentifier Image, ulong View) Write(ulong shaderBase) => BindStageImagesAfter(presenter, writer, [written], shaderBase, _ => { })[0];
        (ResourceSlotIdentifier Image, ulong View) Read(ulong shaderBase) => BindStageImagesAfter(presenter, reader, [read], shaderBase, _ => { })[0];
        var first = writeFirst ? Write(0x1000) : Read(0x1000);
        var second = writeFirst ? Read(0x2000) : Write(0x2000);
        var stored = writeFirst ? first : second;
        var sampled = writeFirst ? second : first;

        Assert.Equal(stored.Image, sampled.Image);
        var image = presenter.Harness.Images.GetImage(stored.Image);
        Assert.Equal(Silk.NET.Vulkan.Format.E5B9G9R9UfloatPack32, Assert.Single(image.Views, view => view.View.Handle == sampled.View).Description.Format);
        Assert.Equal(Silk.NET.Vulkan.Format.R32Uint, Assert.Single(image.Views, view => view.View.Handle == stored.View).Description.Format);
        if (writeFirst)
        {
            // The read did not refresh the image from guest memory over what the GPU wrote.
            Assert.True(image.IsGpuModified);
            Assert.False(image.IsCpuDirty);
        }

        // The next frame's write and read find the same image again.
        Assert.Equal(stored.Image, Write(0x3000).Image);
        Assert.Equal(stored.Image, Read(0x4000).Image);
        Assert.Empty(fatal.Messages);
        presenter.Harness.Shutdown();
    }

    // A read of another texel size at the written base is another layout of that memory: no view can show it, so it is
    // another image.
    [Fact]
    public void ImageLookup_ReadOfAnotherTexelSizeAtAWrittenBaseIsAnotherImage()
    {
        if (!Ready()) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        using var fatal = new FatalScope();
        presenter.LoadRenderingCommands();
        var history = presenter.Harness.MapBacked(0x10000, ImageCacheTestSupport.ReadWrite);
        var writer = FixedProgramProvider.EmptyProgram(ShaderStageKind.Compute, 0xE3, new ShaderResourceInfo { Images = [UintStorageImage] });
        var reader = FixedProgramProvider.EmptyProgram(ShaderStageKind.Compute, 0xE4, new ShaderResourceInfo { Images = [FloatSampledImage] });

        var stored = BindStageImagesAfter(presenter, writer, [RegisterWords.Texture(history, GuestPixelFormat.Bits32UInt, 16, 16)], 0x1000, _ => { })[0];
        var sampled = BindStageImagesAfter(presenter, reader, [RegisterWords.Texture(history, GuestPixelFormat.Bits16_16_16_16Float, 16, 16)],
            0x2000, _ => { })[0];

        Assert.NotEqual(stored.Image, sampled.Image);
        Assert.NotEqual(presenter.Harness.Images.GetImage(stored.Image).Backing.Handle.Handle,
            presenter.Harness.Images.GetImage(sampled.Image).Backing.Handle.Handle);
        Assert.Empty(fatal.Messages);
        presenter.Harness.Shutdown();
    }
}
