// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.InteropServices;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Tests.Gpu.Buffers;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Rendering;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Vulkan;
using SharpEmu.ShaderCompiler.Vulkan;
using Silk.NET.Vulkan;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;

namespace SharpEmu.Libs.Tests.VideoOut;

public sealed unsafe partial class RenderHostDeviceTests
{
    // A kernel that only stores to a buffer at a bound depth surface's HTILE address stands for a clear of that HTILE,
    // whatever the buffer's size: a title can clear HTILE through a buffer longer or shorter than the HTILE size of the
    // depth bind. Running the kernel instead stores HTILE words nothing reads, the depth attachment never loads a clear,
    // and every later frame tests against the old depth.
    [Theory]
    [InlineData(0x200u)]
    [InlineData(0x400u)]
    [InlineData(0x80u)]
    public void AComputeStoreAtABoundSurfacesHtileIsTakenAsItsClearAtAnySize(uint bytes)
    {
        if (!Ready()) return;
        using var fatal = new FatalScope();
        using var presenter = new PresenterUnderTest(_vulkan);
        var harness = presenter.Harness;
        var address = harness.MapBacked(0x20000, ReadWrite);
        var metadataAddress = address + 0x10000;
        var depth = AsDepthTarget(LinearRequest(address + 0x4000, 4, Format.D32Sfloat,
            GuestPixelFormat.Bits32Float, GuestImageType.Color2D, new Extent3D(1, 1, 1), 1, 4, 1), Format.D32Sfloat);
        depth.Description.Metadata.Kind = MetadataKind.Htile;
        depth.Description.Metadata.Range = new GuestSpan(metadataAddress, 0x200);
        depth.Description.HtileClearMask = 0;
        harness.Acquire(ref depth);
        Assert.False(harness.Images.IsMetadataCleared(metadataAddress, 0));

        // The recording host takes the dispatch; the presenter's render host answers whether the store is a clear.
        var host = new RecordingRenderHost { MetadataHost = presenter.RenderHost };
        var written = new BufferResourceInfo(false, true, false, false, false, 4);
        var pipelines = new FakePipelineProvider
        {
            Compute = RenderExecutorFixtures.ComputeProgram(RenderExecutorFixtures.Stage(
                RenderExecutorFixtures.Program(ShaderStageKind.Compute, buffers: [written]),
                buffers: [RenderExecutorFixtures.BufferDescriptor(metadataAddress, 4, bytes / 4)])),
        };
        var executor = new RenderExecutor(host, pipelines);
        presenter.Run(() => executor.Dispatch(1, RenderExecutorFixtures.Banks(), 4, 1, 1, 0x41));

        Assert.Contains($"clear_metadata {metadataAddress:X}", host.Calls);
        Assert.DoesNotContain(host.Calls, call => call.StartsWith("dispatch", StringComparison.Ordinal));
        Assert.DoesNotContain("create_compute_pipeline", pipelines.Calls);
        Assert.True(harness.Images.IsMetadataCleared(metadataAddress, 0));
        harness.Shutdown();
    }

    // Passes draw a triangle at depth 0 over a target and over layers of a depth surface, whose HTile has 0x8000 bytes a layer.
    private sealed class DepthScene : IDisposable
    {
        public readonly PresenterUnderTest Presenter;
        public readonly ColorTargetWords Target;
        public readonly ulong Surface;
        public readonly DepthTargetWords Depth;
        private readonly FatalScope _fatal = new();
        private readonly HeadlessVulkan _vulkan;
        private readonly ulong _vertices;
        private readonly RenderExecutor _passes;

        public DepthScene(HeadlessVulkan vulkan, bool stencil = false)
        {
            _vulkan = vulkan;
            Presenter = new PresenterUnderTest(vulkan);
            Presenter.LoadRenderingCommands();
            _vertices = Harness.MapBacked(0x10000, ReadWrite);
            Harness.Write(_vertices, Triangle(-1f, -1f, 3f, -1f, -1f, 3f));
            Target = RegisterWords.Color(Harness.MapBacked(0x10000, ReadWrite), Size, Size);
            Surface = Harness.MapBacked(0x50000, ReadWrite);
            // The memory of every layer holds 0.25.
            Harness.Write(Surface, MemoryMarshal.AsBytes(Enumerable.Repeat(0.25f, 0x30000 / sizeof(float)).ToArray().AsSpan()).ToArray());
            Depth = RegisterWords.Depth(Surface, Size, Size, stencilBase: stencil ? Surface + 0x10000 : 0);
            Depth = Depth with { ZInfo = Depth.ZInfo | (1u << 29), HtileBase = Surface + 0x30000 };
            _passes = Executor(SpirvFixedShaders.CreateSolidFragment(0f, 0f, 0f, 1f));
        }

        public CacheHarness Harness => Presenter.Harness;

        public RenderExecutor Executor(byte[] fragment, ulong firstProgramId = 1, ShaderStageResources? resources = null) =>
            new(Presenter.RenderHost, new FixedProgramProvider((IShaderPipelineHost)Presenter.Instance, _vertices, interpolationShader: fragment,
                vertexShader: CreatePositionVertexShader(), firstProgramId: firstProgramId) { FragmentResources = resources });

        // Clears load the depth 0.75 and the stencil 5.
        public void Pass(DepthTargetWords depth)
        {
            var banks = Banks(Target);
            (banks.Context.DepthClearValue, banks.Context.StencilClearValue, banks.Context.DepthTarget) = (0.75f, 5, depth);
            Presenter.Run(() => _passes.DrawAuto(1, banks, Draw()));
        }

        public void FillHtile(uint layers, uint word) => Presenter.Run(() => Harness.Cache.FillBuffer(Depth.HtileBase, layers * 0x8000, word, isGds: false));

        public CachedImage Image(DepthTargetWords depth) => Presenter.Run(() =>
        {
            var request = ImageRequestBuilders.DepthTarget(depth, _vulkan.DeviceInfo)!.Value.Request;
            return Harness.Images.GetImage(Harness.Images.FindImage(ref request));
        });

        // Every texel of the two layers.
        public void AssertLayers(DepthTargetWords depth, Action<float> first, Action<float> second)
        {
            var texels = MemoryMarshal.Cast<byte, float>(Harness.ReadImageBytes(Image(depth), ImageAspectFlags.DepthBit)).ToArray();
            Assert.Equal(2 * Size * Size, (uint)texels.Length);
            Assert.All(texels[..(int)(Size * Size)], first);
            Assert.All(texels[(int)(Size * Size)..], second);
        }

        public void Dispose()
        {
            Harness.Shutdown();
            Presenter.Dispose();
            _fatal.Dispose();
            _vulkan.AssertNoValidationMessages();
        }
    }

    // A pass renders the layers all its targets have. The clear it loads, from the registers or from the HTile, leaves the other layers
    // of its depth view alone.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ADepthClearLeavesTheLayersTheColorTargetLacksAlone(bool throughHtile)
    {
        if (!Ready()) return;
        using var scene = new DepthScene(_vulkan);
        var depth = scene.Depth with { DepthView = 1u << 13 };
        if (!throughHtile) depth = depth with { ZInfo = depth.ZInfo & ~(1u << 29), HtileBase = 0, RenderControl = 1 };
        scene.Pass(depth);
        scene.AssertLayers(depth, texel => Assert.NotEqual(0.25f, texel), texel => Assert.Equal(0.25f, texel));
    }

    // An HTile that holds stencil clears each plane by its own field of the words. After a fill whose stencil field (bits 9:8) is 0
    // the plane reads as DB_STENCIL_CLEAR (5 here), from the first pass that uses stencil. Another field, an HTile without stencil
    // (TILE_STENCIL_DISABLE) and DEPTH_CLEAR_ENABLE alone leave the plane as it is (2).
    [Theory]
    [InlineData(0xFFFC00F0u, 0u, (byte)5)]
    [InlineData(0xFFFC03F0u, 0u, (byte)2)]
    [InlineData(0xFFFC00F0u, 1u << 29, (byte)2)]
    [InlineData(null, 0u, (byte)2)]
    public void AnHtileClearReachesTheStencilItsWordsClear(uint? word, uint stencilInfo, byte expected)
    {
        if (!Ready()) return;
        using var scene = new DepthScene(_vulkan, stencil: true);
        // The stencil test always passes and keeps the plane.
        var depth = scene.Depth with { StencilInfo = scene.Depth.StencilInfo | stencilInfo, DepthControl = 0x2 | (7u << 4) };
        var withStencil = depth with { DepthControl = depth.DepthControl | 1u | (7u << 8) };
        void AssertStencil(byte value) => Assert.All(
            scene.Harness.ReadImageBytes(scene.Image(depth), ImageAspectFlags.StencilBit)[..(int)(Size * Size)], stencil => Assert.Equal(value, stencil));

        scene.Pass(withStencil);
        var image = scene.Image(depth);
        scene.Presenter.Run(() =>
        {
            scene.Presenter.RenderHost.EndRendering();
            image.Transition(AccessFlags.TransferWriteBit, null, scene.Presenter.Command);
            var range = new ImageSubresourceRange(ImageAspectFlags.StencilBit, 0, 1, 0, 1);
            var two = new ClearDepthStencilValue(0f, 2);
            _vulkan.Vk.CmdClearDepthStencilImage(scene.Presenter.Command, image.Backing.Handle, ImageLayout.General, &two, 1, &range);
        });
        if (word is { } value) scene.FillHtile(1, value);
        var clear = word is null ? 1u : 0u;
        scene.Pass(depth with { RenderControl = clear });
        AssertStencil(2);
        scene.Pass(withStencil with { RenderControl = clear });
        AssertStencil(expected);
    }
}
