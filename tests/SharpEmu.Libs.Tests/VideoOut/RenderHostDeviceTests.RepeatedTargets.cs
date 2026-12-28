// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.GpuCommands.Registers;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.ShaderCompiler;
using Xunit;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.Libs.Tests.VideoOut;

// Repeated draws whose targets get new images between two passes.
public sealed unsafe partial class RenderHostDeviceTests
{
    // Red from the texel of the texture in s[0:7].
    private static Gen5ShaderInstruction[] ExportTexel() => [Image(0, "ImageLoad", 0, dmask: 1), MoveVector(0, 0, 0x3F800000), MoveVector(0, 1, 0), ExportColor(4, 1, 1, 0)];

    // Lets go of the images of the targets as the resolution of an overlap does: the stencil of a depth image stays with the cache. The next draw to them gets new ones.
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
            image.DiscardBackingOnRetirement();
            Invoke("ReleaseImage", identifier);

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
}
