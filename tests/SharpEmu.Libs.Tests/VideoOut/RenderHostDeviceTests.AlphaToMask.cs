// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.GpuCommands.Registers;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.ShaderCompiler.Vulkan;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;

namespace SharpEmu.Libs.Tests.VideoOut;

// DB_ALPHA_TO_MASK on the device. A blue draw lays down depth 0.75. A second draw in front of it (0.5, depth writes on)
// exports red with alpha 0 or 1. With alpha to mask, MRT0's alpha is the coverage: alpha 0 writes neither color nor depth, so
// the blue draw and its depth stay. A depth-only cutout (no color target) keeps its pixel shader for that alpha and gates its
// depth the same way. Without alpha to mask the alpha gates nothing.
public sealed unsafe partial class RenderHostDeviceTests
{
    [Theory]
    [InlineData(true, true, 0f, false)]
    [InlineData(true, true, 1f, true)]
    [InlineData(false, true, 0f, true)]
    [InlineData(true, false, 0f, false)]
    [InlineData(true, false, 1f, true)]
    [InlineData(false, false, 0f, true)]
    public void AlphaToMask_GatesColorAndDepthWritesByMrtZeroAlpha(bool alphaToMask, bool withColor, float alpha, bool written)
    {
        if (DrawCutoutOverFirstDepth(alphaToMask, withColor, alpha) is not { } result) return;

        var red = 0x0000_00FFu | ((uint)MathF.Round(alpha * 255f) << 24);
        for (uint y = 0; y < Size; y++)
        {
            for (uint x = 0; x < Size; x++)
            {
                Assert.Equal(written && withColor ? red : Blue, Pixel(result.Colors, x, y));
                Assert.Equal(written ? 0.5f : 0.75f, result.Depth[y * Size + x]);
            }
        }
    }

    // PA_SC_CONSERVATIVE_RASTERIZATION_CNTL: a triangle inside the first pixel misses its center.
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void OverRasterization_CoversEveryPixelATriangleTouches(bool overRasterize, bool libraries)
    {
        if (!Ready() || !_vulkan.SupportsConservativeRasterization || (libraries && !_vulkan.SupportsGraphicsPipelineLibrary)) return;
        using var fatal = new FatalScope();
        using var presenter = new PresenterUnderTest(_vulkan);
        presenter.LoadRenderingCommands();
        presenter.SetField("_graphicsPipelineLibraries", libraries);
        var harness = presenter.Harness;
        var vertices = harness.MapBacked(0x10000, ReadWrite);
        const float pixel = 2f / Size;
        harness.Write(vertices, Triangle(-1f + 0.1f * pixel, -1f + 0.1f * pixel, -1f + 0.3f * pixel, -1f + 0.1f * pixel, -1f + 0.1f * pixel, -1f + 0.3f * pixel));
        var target = RegisterWords.Color(harness.MapBacked(0x10000, ReadWrite), Size, Size);
        var banks = Banks(target);
        banks.Context.RasterMode.OverRasterize = overRasterize;
        banks.Context.RasterMode.CullFront = true;
        banks.Context.Clip.NearZClipDisable = banks.Context.Clip.FarZClipDisable = true;
        var programs = new FixedProgramProvider((IShaderPipelineHost)presenter.Instance, vertices,
            interpolationShader: SpirvFixedShaders.CreateSolidFragment(0f, 0f, 1f, 1f), vertexShader: CreatePositionVertexShader(z: 0f));
        presenter.Run(() => new RenderExecutor(presenter.RenderHost, programs).DrawAuto(1, banks, Draw()));
        presenter.Run(() => presenter.InvokeMethod("FlushBatchedGuestCommands"));
        harness.Finish();
        var colors = harness.ReadImageBytes(TargetImage(presenter, target));
        var covered = Enumerable.Range(0, (int)(Size * Size)).Count(index => Pixel(colors, (uint)index % Size, (uint)index / Size) == Blue);
        harness.Shutdown();
        Assert.Equal(overRasterize ? 1 : 0, covered);
    }

    private DepthOrderResult? DrawCutoutOverFirstDepth(bool alphaToMask, bool withColor, float alpha)
    {
        if (!Ready()) return null;
        using var fatal = new FatalScope();
        using var presenter = new PresenterUnderTest(_vulkan);
        presenter.LoadRenderingCommands();
        var harness = presenter.Harness;
        var vertices = harness.MapBacked(0x10000, ReadWrite);
        harness.Write(vertices, Triangle(-1f, -1f, 3f, -1f, -1f, 3f));
        var target = RegisterWords.Color(harness.MapBacked(0x10000, ReadWrite), Size, Size);
        var depth = RegisterWords.Depth(harness.MapBacked(0x10000, ReadWrite), Size, Size);

        RegisterBanks DepthBanks(uint depthControl)
        {
            var banks = Banks(target);
            // Clip-space z in [0, 1] covers the depth range [0.5, 1] of the viewport.
            banks.Context.Clip.DirectXClipSpace = true;
            banks.Context.DepthTarget = depth with { DepthControl = depthControl };
            return banks;
        }

        var first = new FixedProgramProvider((IShaderPipelineHost)presenter.Instance, vertices,
            interpolationShader: SpirvFixedShaders.CreateSolidFragment(0f, 0f, 1f, 1f), vertexShader: CreatePositionVertexShader(z: 0.5f));
        var firstExecutor = new RenderExecutor(presenter.RenderHost, first);
        presenter.Run(() => firstExecutor.DrawAuto(1, DepthBanks(0x2 | DepthWrite | (7u << 4)), Draw()));

        var second = DepthBanks(DepthLess | DepthWrite);
        second.Context.ShaderInterface.AlphaToMaskEnable = alphaToMask;
        if (!withColor)
        {
            second.Context.RenderTargetMask = 0;
        }

        var cutout = new FixedProgramProvider((IShaderPipelineHost)presenter.Instance, vertices,
            interpolationShader: SpirvFixedShaders.CreateSolidFragment(1f, 0f, 0f, alpha), vertexShader: CreatePositionVertexShader(z: 0f),
            firstProgramId: 3);
        var cutoutExecutor = new RenderExecutor(presenter.RenderHost, cutout);
        presenter.Run(() => cutoutExecutor.DrawAuto(1, second, Draw()));
        presenter.Run(() => presenter.InvokeMethod("FlushBatchedGuestCommands"));
        harness.Finish();

        var colors = harness.ReadImageBytes(TargetImage(presenter, target));
        var attachment = presenter.Run(() =>
        {
            var resolved = ImageRequestBuilders.DepthTarget(depth, _vulkan.DeviceInfo)!.Value.Request;
            return harness.Images.GetImage(harness.Images.FindImage(ref resolved));
        });
        var depthBytes = harness.ReadImageBytes(attachment, Silk.NET.Vulkan.ImageAspectFlags.DepthBit);
        var depthValues = new float[Size * Size];
        Buffer.BlockCopy(depthBytes, 0, depthValues, 0, depthValues.Length * sizeof(float));
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
        return new DepthOrderResult(0, colors, depthValues);
    }
}
