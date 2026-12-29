// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Globalization;
using System.Text.RegularExpressions;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.Libs.VideoOut;
using SharpEmu.ShaderCompiler.Resources;
using Xunit;
using ResourceSnapshot = SharpEmu.ShaderCompiler.Resources.ResourceSnapshot;

namespace SharpEmu.Libs.Tests.VideoOut;

// Image slots of one stage that repeat an earlier slot, as an image table's unused room (null descriptors) and two tables
// over one record list do: the stage looks each distinct binding up once and every repeated slot binds its earlier slot's
// image and view.
public sealed unsafe partial class RenderHostDeviceTests
{
    private static int TakeBindingLookups()
    {
        var report = GuestImageCache.TakeLookupReport();
        var counts = Regex.Match(report, @"\bbinding_hits=(\d+) binding_misses=(\d+)\b");
        Assert.True(counts.Success, report);
        return int.Parse(counts.Groups[1].Value, CultureInfo.InvariantCulture) +
            int.Parse(counts.Groups[2].Value, CultureInfo.InvariantCulture);
    }

    // Prepares and binds one compute stage and returns, per slot, the image and the view it bound.
    private static (ResourceSlotIdentifier Image, ulong View)[] BindStageImages(PresenterUnderTest presenter, ShaderProgramInfo program,
        uint[][] images, ulong shaderBase) =>
        presenter.Run(() =>
        {
            presenter.RenderHost.ResetBindings();
            using var preparation = presenter.RenderHost.BeginPreparation();
            var prepared = presenter.RenderHost.PrepareBindings(
                new ShaderStageResources(program, new ResourceSnapshot { Images = images }, shaderBase));
            presenter.RenderHost.BindResources(prepared);
            var textures = (Array)prepared.GetType().GetProperty("Textures", HostMembers)!.GetValue(prepared)!;
            return textures.Cast<object>().Select(texture => (
                (ResourceSlotIdentifier)texture.GetType().GetField("ImageIdentifier", HostMembers)!.GetValue(texture)!,
                ((Silk.NET.Vulkan.ImageView)texture.GetType().GetField("View", HostMembers)!.GetValue(texture)!).Handle)).ToArray();
        });

    [Fact]
    public void RepeatedImageBindings_EachDistinctSlotIsLookedUpOnce()
    {
        const int lookups = 3;
        if (!Ready()) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        using var fatal = new FatalScope();
        presenter.LoadRenderingCommands();
        var harness = presenter.Harness;
        var firstTexture = harness.MapBacked(0x10000, ImageCacheTestSupport.ReadWrite);
        var secondTexture = harness.MapBacked(0x10000, ImageCacheTestSupport.ReadWrite);
        var first = RegisterWords.Texture(firstTexture, GuestPixelFormat.Bits32Float, 8, 8);
        var second = RegisterWords.Texture(secondTexture, GuestPixelFormat.Bits32Float, 16, 16);
        var unused = new uint[8];
        // Slot 2 repeats slot 0 with its own copy of the words; slots 3 and 4 repeat slot 1, one with its own zeros.
        uint[][] images = [first, unused, [.. first], unused, new uint[8], second];
        var program = FixedProgramProvider.EmptyProgram(ShaderStageKind.Compute, 0xB6,
            new ShaderResourceInfo { Images = images.Select(_ => SampledImage).ToList() });

        _ = GuestImageCache.TakeLookupReport();
        _ = VulkanVideoPresenter.TakeRepeatedImageBindingReport();
        var bound = BindStageImages(presenter, program, images, 0x1000);
        Assert.Equal(lookups, TakeBindingLookups());
        Assert.Equal("repeated_images=slots:6,served:3", VulkanVideoPresenter.TakeRepeatedImageBindingReport());
        Assert.Equal(bound[0], bound[2]);
        Assert.Equal(bound[1], bound[3]);
        Assert.Equal(bound[1], bound[4]);
        Assert.NotEqual(bound[0].Image, bound[1].Image);
        Assert.NotEqual(bound[0].Image, bound[5].Image);
        Assert.All(bound, slot => Assert.NotEqual(0UL, slot.View));

        // The stage's second preparation of this content looks every slot up again and captures it; the next one reuses it,
        // repeated slots included, without another lookup.
        Assert.Equal(bound, BindStageImages(presenter, program, images, 0x1000));
        Assert.Equal(lookups, TakeBindingLookups());
        var again = BindStageImages(presenter, program, images, 0x1000);
        Assert.Equal(bound, again);
        Assert.Equal(0, TakeBindingLookups());
        Assert.Empty(fatal.Messages);
        presenter.Harness.Shutdown();
    }

    [Fact]
    public void RepeatedImageBindings_RevalidateEveryDistinctImageAfterRemoval()
    {
        if (!Ready()) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        presenter.LoadRenderingCommands();
        var harness = presenter.Harness;
        var address = harness.MapBacked(0x50000, ImageCacheTestSupport.ReadWrite);
        uint[] Texture(int i) => RegisterWords.Texture(address + (uint)i * 4096, GuestPixelFormat.Bits32Float, 8, 8);
        var sampled = Texture(0);
        uint[][] images = [new uint[8], new uint[8], sampled, [.. sampled], .. Enumerable.Range(1, 63).Select(Texture)];
        var program = FixedProgramProvider.EmptyProgram(ShaderStageKind.Compute, 0xB6,
            new ShaderResourceInfo { Images = images.Select(_ => SampledImage).ToList() });
        var first = BindStageImages(presenter, program, images, 0x1000);
        _ = BindStageImages(presenter, program, images, 0x1000);
        Assert.Equal(first, BindStageImages(presenter, program, images, 0x1000));

        // A new collection rechecks all 65 distinct slots without allocating another array.
        presenter.Run(() =>
        {
            harness.Images.RunGarbageCollector();
            presenter.RenderHost.ResetBindings();
            using var preparation = presenter.RenderHost.BeginPreparation();
            var stage = new ShaderStageResources(program, new ResourceSnapshot { Images = images }, 0x1000);
            var before = GC.GetAllocatedBytesForCurrentThread();
            presenter.RenderHost.PrepareBindings(stage);
            Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        });

        var old = presenter.Run(() => harness.Images.GetImage(first[2].Image));
        presenter.Run(() => harness.Images.DeleteImageForTest(first[2].Image));
        var rebound = BindStageImages(presenter, program, images, 0x1000);
        Assert.Equal(first[0], rebound[0]);
        Assert.Equal(rebound[2], rebound[3]);
        Assert.NotSame(old, presenter.Run(() => harness.Images.GetImage(rebound[2].Image)));
        Assert.Equal(rebound, BindStageImages(presenter, program, images, 0x1000));
        harness.Shutdown();
    }

    [Theory]
    [InlineData(8)]
    [InlineData(32)]
    public void RepeatedImageBindings_CompareTheWholeKeyAtBothTableSizes(int count)
    {
        if (!Ready()) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        presenter.LoadRenderingCommands();
        var address = presenter.Harness.MapBacked(0x10000, ImageCacheTestSupport.ReadWrite);
        var first = RegisterWords.Texture(address, GuestPixelFormat.Bits32Float, 8, 8);
        var wider = RegisterWords.Texture(address, GuestPixelFormat.Bits32Float, 16, 8);
        var images = Enumerable.Range(0, count).Select(_ => first.ToArray()).ToArray();
        images[1] = wider;
        images[2] = [.. first, 123u];
        images[3] = [.. first, 456u];
        var info = new ShaderResourceInfo { Images = images.Select(_ => SampledImage.Clone()).ToList() };
        var program = FixedProgramProvider.EmptyProgram(ShaderStageKind.Compute, 0xB8, info);
        _ = VulkanVideoPresenter.TakeRepeatedImageBindingReport();
        var bound = BindStageImages(presenter, program, images, 0x1000);
        Assert.Equal($"repeated_images=slots:{count},served:{count - 3}", VulkanVideoPresenter.TakeRepeatedImageBindingReport());
        Assert.Equal(bound[2], bound[3]);
        Assert.Equal(bound[0], bound[^1]);
        presenter.Harness.Shutdown();
    }

    [Fact]
    public void RepeatedImageBindings_NormalizeCompareAliasesBeforeCheckingAddresses()
    {
        if (!Ready()) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        presenter.LoadRenderingCommands();
        var address = presenter.Harness.MapBacked(0x20000, ImageCacheTestSupport.ReadWrite);
        var first = RegisterWords.Texture(address, GuestPixelFormat.Bits32Float, 8, 8);
        var second = RegisterWords.Texture(address + 0x10000, GuestPixelFormat.Bits32Float, 8, 8);
        var alias = SampledImage.Clone();
        alias.NativeCompareView = 0;
        // This compare alias binds the canonical null for both depth-equivalent descriptors.
        Assert.NotEqual(first[0], second[0]);
        Assert.False(RuntimeDepthCompare.UsesColor(first));
        Assert.False(RuntimeDepthCompare.UsesColor(second));
        var otherShape = alias.Clone();
        otherShape.R128 = !alias.R128;
        var program = FixedProgramProvider.EmptyProgram(ShaderStageKind.Compute, 0xB9,
            new ShaderResourceInfo { Images = [alias, otherShape, alias.Clone()] });
        _ = VulkanVideoPresenter.TakeRepeatedImageBindingReport();
        var bound = BindStageImages(presenter, program, [first, first, second], 0x1000);
        Assert.Equal("repeated_images=slots:3,served:1", VulkanVideoPresenter.TakeRepeatedImageBindingReport());
        Assert.Equal(bound[0], bound[2]);
        presenter.Harness.Shutdown();
    }

    // A storage slot is looked up on its own even when its words repeat an earlier slot's.
    [Fact]
    public void RepeatedImageBindings_StorageSlotsAreLookedUpOnTheirOwn()
    {
        if (!Ready()) return;
        using var presenter = new PresenterUnderTest(_vulkan!);
        using var fatal = new FatalScope();
        presenter.LoadRenderingCommands();
        var storage = new ImageResource
        {
            ResourceClass = SharpEmu.ShaderCompiler.Resources.ImageResourceClass.Storage,
            NumericClass = ImageNumericClass.Float,
            Dimension = ImageDimension.Dim2D,
            Read = true,
            Written = true,
        };
        var unused = new uint[8];
        var program = FixedProgramProvider.EmptyProgram(ShaderStageKind.Compute, 0xB7,
            new ShaderResourceInfo { Images = [storage, storage, SampledImage, SampledImage] });

        _ = GuestImageCache.TakeLookupReport();
        _ = VulkanVideoPresenter.TakeRepeatedImageBindingReport();
        _ = BindStageImages(presenter, program, [unused, unused, unused, unused], 0x1000);
        Assert.Equal(3, TakeBindingLookups());
        Assert.Equal("repeated_images=slots:4,served:1", VulkanVideoPresenter.TakeRepeatedImageBindingReport());
        Assert.Empty(fatal.Messages);
        presenter.Harness.Shutdown();
    }
}
