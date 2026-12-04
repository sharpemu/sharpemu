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
using PlanImageResourceClass = SharpEmu.ShaderCompiler.Resources.ImageResourceClass;
using ResourceSnapshot = SharpEmu.ShaderCompiler.Resources.ResourceSnapshot;

namespace SharpEmu.Libs.Tests.VideoOut;

// A stage that reads an image through a read-only binding and writes it through a writable one (a temporal history
// updated in place) binds one host image for both, as the GPU does, also when the image cache holds a second host image of
// that guest image. Other levels of one image stay separate views of it.
public sealed unsafe partial class RenderHostDeviceTests
{
    private static readonly ImageResource UintSampledImage = new()
    {
        ResourceClass = PlanImageResourceClass.Sampled,
        NumericClass = ImageNumericClass.Uint,
        Dimension = ImageDimension.Dim2D,
        Read = true,
    };

    private static readonly ImageResource UintStorageImage = new()
    {
        ResourceClass = PlanImageResourceClass.Storage,
        NumericClass = ImageNumericClass.Uint,
        Dimension = ImageDimension.Dim2D,
        Read = true,
        Written = true,
    };

    // Prepares one compute stage, lets `resolved` change the bindings the preparation found, binds the stage and returns,
    // per slot, the image and the view it bound.
    private static (ResourceSlotIdentifier Image, ulong View)[] BindStageImagesAfter(PresenterUnderTest presenter, ShaderProgramInfo program,
        uint[][] images, ulong shaderBase, Action<Array> resolved) =>
        presenter.Run(() =>
        {
            presenter.RenderHost.ResetBindings();
            using var preparation = presenter.RenderHost.BeginPreparation();
            var prepared = presenter.RenderHost.PrepareBindings(
                new ShaderStageResources(program, new ResourceSnapshot { Images = images }, shaderBase));
            var textures = (Array)prepared.GetType().GetProperty("Textures", HostMembers)!.GetValue(prepared)!;
            resolved(textures);
            presenter.RenderHost.BindResources(prepared);
            return textures.Cast<object>().Select(texture => (
                (ResourceSlotIdentifier)texture.GetType().GetField("ImageIdentifier", HostMembers)!.GetValue(texture)!,
                ((Silk.NET.Vulkan.ImageView)texture.GetType().GetField("View", HostMembers)!.GetValue(texture)!).Handle)).ToArray();
        });

    private static void SetBindingImage(Array textures, int slot, ResourceSlotIdentifier image)
    {
        var texture = textures.GetValue(slot)!;
        texture.GetType().GetField("ImageIdentifier", HostMembers)!.SetValue(texture, image);
    }

    [Fact]
    public void ReadWriteAliases_ReadOnlyBindingOfTheWrittenImageBindsTheWrittenImage()
    {
        if (!Ready()) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        using var fatal = new FatalScope();
        presenter.LoadRenderingCommands();
        var history = presenter.Harness.MapBacked(0x10000, ImageCacheTestSupport.ReadWrite);
        var words = RegisterWords.Texture(history, GuestPixelFormat.Bits32UInt, 16, 16);
        // The history's descriptor twice: read-only (slot 0) and writable (slot 1), as an in-place temporal resolve binds it.
        uint[][] images = [words, [.. words]];
        var program = FixedProgramProvider.EmptyProgram(ShaderStageKind.Compute, 0xC1,
            new ShaderResourceInfo { Images = [UintSampledImage, UintStorageImage] });

        var bound = BindStageImagesAfter(presenter, program, images, 0x1000, _ => { });
        Assert.Equal(bound[0].Image, bound[1].Image);

        // A second host image of the same guest image, as the cache held for the glass reflection history: the read-only
        // binding found it while the writable binding found the image the dispatch writes.
        var written = bound[1].Image;
        var description = presenter.Harness.Images.GetImage(written).Description;
        var stale = presenter.Run(() => presenter.Harness.Images.InsertImageForTest(description));
        var split = BindStageImagesAfter(presenter, program, images, 0x2000, textures =>
        {
            var writer = textures.GetValue(1)!;
            var writeImage = (ResourceSlotIdentifier)writer.GetType().GetField("ImageIdentifier", HostMembers)!.GetValue(writer)!;
            SetBindingImage(textures, 0, writeImage == stale ? written : stale);
        });

        Assert.Equal(split[1].Image, split[0].Image);
        Assert.NotEqual(0UL, split[0].View);
        var writtenImage = presenter.Harness.Images.GetImage(split[1].Image);
        Assert.Contains(writtenImage.Views, view => view.View.Handle == split[0].View);
        Assert.Empty(fatal.Messages);
        presenter.Harness.Shutdown();
    }

    [Fact]
    public void ReadWriteAliases_LinearAndTiledDescriptorsKeepSeparateImages()
    {
        if (!Ready()) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        using var fatal = new FatalScope();
        presenter.LoadRenderingCommands();
        var address = presenter.Harness.MapBacked(0x10000, ImageCacheTestSupport.ReadWrite);
        var linear = RegisterWords.Texture(address, GuestPixelFormat.Bits32UInt, 64, 64);
        var tiled = RegisterWords.Texture(address, GuestPixelFormat.Bits32UInt, 64, 64, tile: GuestTileMode.Standard4KB);
        var program = FixedProgramProvider.EmptyProgram(ShaderStageKind.Compute, 0xC3,
            new ShaderResourceInfo { Images = [UintSampledImage, UintStorageImage] });

        var bound = BindStageImagesAfter(presenter, program, [linear, tiled], 0x1000, _ => { });
        Assert.NotEqual(bound[0].Image, bound[1].Image);
        Assert.Equal(GuestTileMode.Linear, presenter.Harness.Images.GetImage(bound[0].Image).Description.TileMode);
        Assert.Equal(GuestTileMode.Standard4KB, presenter.Harness.Images.GetImage(bound[1].Image).Description.TileMode);
        Assert.Empty(fatal.Messages);
        presenter.Harness.Shutdown();
    }

    // A mip chain built in place reads one level and writes the next: one image with a view per level, left as it is.
    [Fact]
    public void ReadWriteAliases_OtherLevelsOfOneImageKeepTheirOwnViews()
    {
        if (!Ready()) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        using var fatal = new FatalScope();
        presenter.LoadRenderingCommands();
        var chain = presenter.Harness.MapBacked(0x10000, ImageCacheTestSupport.ReadWrite);
        var source = RegisterWords.Texture(chain, GuestPixelFormat.Bits32UInt, 16, 16, baseLevel: 0, lastLevel: 0, maxMip: 1);
        var target = RegisterWords.Texture(chain, GuestPixelFormat.Bits32UInt, 16, 16, baseLevel: 1, lastLevel: 1, maxMip: 1);
        var program = FixedProgramProvider.EmptyProgram(ShaderStageKind.Compute, 0xC2,
            new ShaderResourceInfo { Images = [UintSampledImage, UintStorageImage] });

        var bound = BindStageImagesAfter(presenter, program, [source, target], 0x1000, _ => { });
        Assert.Equal(bound[0].Image, bound[1].Image);
        Assert.NotEqual(bound[0].View, bound[1].View);
        Assert.Empty(fatal.Messages);
        presenter.Harness.Shutdown();
    }
}
