// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.GpuCommands.Registers;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.ShaderCompiler;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.Libs.Tests.VideoOut;

// Repeated draws whose targets get new images between two passes.
public sealed unsafe partial class RenderHostDeviceTests
{
    // Red from the texel of the texture in s[0:7].
    private static Gen5ShaderInstruction[] ExportTexel() => [Image(0, "ImageLoad", 0, dmask: 1), MoveVector(0, 0, 0x3F800000), MoveVector(0, 1, 0), ExportColor(4, 1, 1, 0)];

    // Lets go of the images of the targets as the resolution of an overlap does: the stencil and the HTile record of a depth image stay with the cache. The next
    // draw to them gets new ones.
    private void DropTargets(RepeatedDraws draws, DepthTargetWords depth, params ColorTargetWords[] colors)
    {
        draws.Presenter.Run(() =>
        {
            foreach (var color in colors) Drop(ImageRequestBuilders.ColorTarget(color, 0xF, 0, ignoreTargetMask: false)!.Value.Request);
            Drop(ImageRequestBuilders.DepthTarget(depth, _vulkan!.DeviceInfo)!.Value.Request);
        });

        void Drop(ImageRequest request)
        {
            var images = draws.Harness.Images;
            var identifier = images.FindImage(ref request);
            var image = images.GetImage(identifier);
            if (image.Description.HasStencil) Invoke("PreserveStencilBeforeDepthSplit", identifier, image);
            image.MetadataRegistration = null;
            image.DiscardBackingOnRetirement();
            Invoke("ReleaseImage", identifier, false);

            void Invoke(string name, params object[] arguments) => typeof(GuestImageCache).GetMethod(name, PresenterUnderTest.InstanceMembers)!.Invoke(images, arguments);
        }
    }

    // A depth bind claims the stencil plane of a new image only when the draw tests or writes stencil. A draw that tests it behind draws that do not has to bring
    // the stencil that the former image held.
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public void AStencilTestBehindDrawsWithoutOneFindsTheStencilOfTheFormerImage(bool repeated, bool strand, bool writesDepth)
    {
        if (!GatePrerequisites.Ready(_vulkan, shaderInt64: true) || !Ready() || (strand && !_vulkan!.SupportsSecondaryScopes)) return;
        using var draws = new RepeatedDraws(_vulkan!, false, ExportTexel());
        var red = RegisterWords.Texture(draws.Map(0x3F800000), GuestPixelFormat.Bits32Float, 1, 1);
        var target = RegisterWords.Color(draws.Map(), Size, Size);
        var depth = RegisterWords.Depth(draws.Map(), Size, Size, stencilBase: draws.Map());
        int Add(RegisterBanks banks, uint depthControl)
        {
            banks.Context.DepthTarget = depth with { DepthControl = depthControl };
            banks.Context.StencilMask = new StencilMaskRegisters { TestValue = 23, Mask = 0xFF, WriteMask = 0xFF };
            return draws.Add(banks, red);
        }

        // The first draw writes 23 everywhere. The left half uses no stencil, the right half passes where it is 23.
        var whole = Banks(target);
        whole.Context.StencilControl.Pass = 3;
        var writer = Add(whole, depth.DepthControl | 1u | (7u << 8));
        var plain = Add(HalfBanks(target, right: false), depth.DepthControl);
        var tester = Add(HalfBanks(target, right: true), (writesDepth ? depth.DepthControl : depth.DepthControl & ~4u) | 1u | (2u << 8));
        draws.Submit(() => draws.Record(writer, general: true));
        int[] order = [plain, plain, plain, plain, tester, tester, tester, tester];
        for (var pass = 0; pass < 2; pass++)
        {
            draws.Submit(() =>
            {
                draws.Record(plain, general: !repeated);
                draws.Record(tester, general: !repeated);
            });
        }

        for (var pass = 0; pass < 2; pass++)
        {
            DropTargets(draws, depth, target);
            draws.Submit(() =>
            {
                if (strand) draws.RecordStrand(order);
                else Array.ForEach(order, draw => draws.Record(draw, general: !repeated));
            });
            Assert.Equal((Red, Red), draws.Halves(target));
        }
    }

    // The cache makes the images of the targets anew, in some titles in every frame. The first draw finds them for the others of its pass or its piece, whether
    // their recipes were made with the same former images or with others.
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void RepeatedDrawsFollowTheFirstToTheNewImagesOfTheirTargets(bool strand, bool apart)
    {
        if (!GatePrerequisites.Ready(_vulkan, shaderInt64: true) || !Ready() || (strand && !_vulkan!.SupportsSecondaryScopes)) return;
        using var draws = new RepeatedDraws(_vulkan!, false, ExportTexel());
        var red = RegisterWords.Texture(draws.Map(0x3F800000), GuestPixelFormat.Bits32Float, 1, 1);
        var target = RegisterWords.Color(draws.Map(), Size, Size);
        var depth = RegisterWords.Depth(draws.Map(), Size, Size);
        int Add(bool right)
        {
            var banks = HalfBanks(target, right);
            banks.Context.DepthTarget = depth;
            return draws.Add(banks, red);
        }

        var (left, right) = (Add(false), Add(true));
        draws.Submit(() => draws.Record(left));
        if (apart) DropTargets(draws, depth, target);
        draws.Submit(() => draws.Record(right));
        draws.Submit(() =>
        {
            draws.Record(left);
            draws.Record(right);
        });
        int[] order = [left, left, left, left, right, right, right, right];
        for (var pass = 0; pass < 2; pass++)
        {
            DropTargets(draws, depth, target);
            draws.Submit(() =>
            {
                if (strand) Assert.Equal(1, draws.RecordStrand(order));
                else Array.ForEach(order, draw => draws.Record(draw));
            });
            Assert.Equal((Red, Red), draws.Halves(target));
            Assert.Same(ScopeOf(left), ScopeOf(right));
        }

        object ScopeOf(int draw)
        {
            var recipe = draws.Recipe(draw);
            return recipe.GetType().GetField("Replacement", PresenterUnderTest.InstanceMembers)!.GetValue(recipe)!;
        }
    }

    // A clear that waits in the HTile of a depth target outlives the image (GuestImageCache.MoveHtileRegistration). The draw that finds the new image loads it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ARepeatedDrawLoadsTheClearThatWaitsForItsNewDepthImage(bool strand)
    {
        if (!GatePrerequisites.Ready(_vulkan, shaderInt64: true) || !Ready() || (strand && !_vulkan!.SupportsSecondaryScopes)) return;
        using var draws = new RepeatedDraws(_vulkan!, false, ExportTexel());
        var red = RegisterWords.Texture(draws.Map(0x3F800000), GuestPixelFormat.Bits32Float, 1, 1);
        var target = RegisterWords.Color(draws.Map(), Size, Size);
        var surface = draws.Harness.MapBacked(0x50000, ReadWrite);
        // The draws pass where the depth is above 0 and leave it as it is.
        var depth = RegisterWords.Depth(surface, Size, Size);
        depth = depth with { ZInfo = depth.ZInfo | (1u << 29), HtileBase = surface + 0x30000, DepthControl = 2u | (1u << 4) };
        int Add(bool right)
        {
            var banks = HalfBanks(target, right);
            (banks.Context.DepthClearValue, banks.Context.DepthTarget) = (1f, depth);
            return draws.Add(banks, red);
        }

        var (left, right) = (Add(false), Add(true));
        for (var pass = 0; pass < 2; pass++)
        {
            draws.Submit(() =>
            {
                draws.Record(left);
                draws.Record(right);
            });
        }

        int[] order = [left, left, left, left, right, right, right, right];
        for (var pass = 0; pass < 2; pass++)
        {
            DropTargets(draws, depth, target);
            draws.Submit(() =>
            {
                Assert.True(draws.Presenter.RenderHost.ClearMetadata(depth.HtileBase, 0, 0x8000));
                if (strand) Assert.Equal(1, draws.RecordStrand(order));
                else Array.ForEach(order, draw => draws.Record(draw));
            });
            Assert.Equal((Red, Red), draws.Halves(target));
        }
    }

    // Draws to one target and draws to that and another, and the images of both are new.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RepeatedDrawsWithFewerTargetsFollowThoseWithAll(bool strand)
    {
        if (!GatePrerequisites.Ready(_vulkan, shaderInt64: true) || !Ready() || !_vulkan!.SupportsUnusedAttachments || (strand && !_vulkan.SupportsSecondaryScopes)) return;
        using var draws = new RepeatedDraws(_vulkan, false, Image(0, "ImageLoad", 0, dmask: 1), MoveVector(0, 0, 0x3F800000), MoveVector(0, 1, 0),
            ExportTarget(1, false, 4, 1, 1, 0), ExportColor(4, 1, 1, 0));
        draws.Presenter.SetField("_supportsUnusedAttachments", true);
        var red = RegisterWords.Texture(draws.Map(0x3F800000), GuestPixelFormat.Bits32Float, 1, 1);
        var (first, second) = (RegisterWords.Color(draws.Map(), Size, Size), RegisterWords.Color(draws.Map(), Size, Size));
        var depth = RegisterWords.Depth(draws.Map(), Size, Size);
        var (single, both) = (HalfBanks(first, right: true), HalfBanks(first, right: false));
        single.Context.DepthTarget = both.Context.DepthTarget = depth;
        both.Context.ColorTargets[1] = second;
        both.Context.RenderTargetMask = both.Context.ShaderInterface.ColorShaderMask = 0xFF;
        var (one, two) = (draws.Add(single, red), draws.Add(both, red));
        for (var pass = 0; pass < 2; pass++)
        {
            draws.Submit(() =>
            {
                draws.Record(two);
                draws.Record(one);
            });
        }

        for (var pass = 0; pass < 2; pass++)
        {
            DropTargets(draws, depth, first, second);
            draws.Submit(() =>
            {
                if (strand) Assert.Equal(1, draws.RecordStrand(one, one, one, one, two, two, two, two));
                else Array.ForEach(new[] { two, one, two, one }, draw => draws.Record(draw));
            });
            Assert.Equal(((Red, Red), (Red, 0u)), (draws.Halves(first), draws.Halves(second)));
        }
    }

    // Two color targets of one shape beside the same depth target. Each draw stays with its own when all their images are new.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ARepeatedDrawDoesNotFollowToAnotherTargetOfTheSameShape(bool strand)
    {
        if (!GatePrerequisites.Ready(_vulkan, shaderInt64: true) || !Ready() || (strand && !_vulkan!.SupportsSecondaryScopes)) return;
        using var draws = new RepeatedDraws(_vulkan!, false, ExportTexel());
        var red = RegisterWords.Texture(draws.Map(0x3F800000), GuestPixelFormat.Bits32Float, 1, 1);
        var (first, second) = (RegisterWords.Color(draws.Map(), Size, Size), RegisterWords.Color(draws.Map(), Size, Size));
        var depth = RegisterWords.Depth(draws.Map(), Size, Size);
        int Add(ColorTargetWords target, bool right)
        {
            var banks = HalfBanks(target, right);
            banks.Context.DepthTarget = depth;
            return draws.Add(banks, red);
        }

        var (left, right) = (Add(first, false), Add(second, true));
        for (var pass = 0; pass < 2; pass++)
        {
            draws.Submit(() =>
            {
                draws.Record(left);
                draws.Record(right);
            });
        }

        int[] order = [left, left, left, left, right, right, right, right];
        for (var pass = 0; pass < 2; pass++)
        {
            DropTargets(draws, depth, first, second);
            draws.Submit(() =>
            {
                if (strand) Assert.Equal(2, draws.RecordStrand(order));
                else Array.ForEach(order, draw => draws.Record(draw));
            });
            Assert.Equal(((Red, 0u), (0u, Red)), (draws.Halves(first), draws.Halves(second)));
        }
    }
}
