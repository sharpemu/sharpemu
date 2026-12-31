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
using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Vulkan;
using Silk.NET.Vulkan;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;
using ResourceSnapshot = SharpEmu.ShaderCompiler.Resources.ResourceSnapshot;

namespace SharpEmu.Libs.Tests.VideoOut;

public sealed unsafe partial class RenderHostDeviceTests
{
    // A kernel that only stores to a buffer at a bound depth surface's HTILE address stands for a clear of that HTILE,
    // whatever the buffer's size: a title can clear HTILE through a buffer longer or shorter than the HTILE size of the
    // depth bind. Running the kernel instead stores HTILE words nothing reads, the depth attachment never loads a clear,
    // and every later frame tests against the old depth. So does a fill of a known word and size after a pass over the surface.
    // Values that differ, in a smaller or a larger buffer, are the title's own in memory where the HTILE of an older size lay.
    [Theory]
    [InlineData(0x200u, true, true)]
    [InlineData(0x400u, true, true)]
    [InlineData(0x80u, true, true)]
    [InlineData(0x200u, false, true)]
    [InlineData(0x80u, false, false)]
    [InlineData(0x400u, false, false)]
    public void AComputeStoreAtABoundSurfacesHtileIsTakenAsItsClearAtAnySize(uint bytes, bool storesOneValue, bool isClear)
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
        var image = harness.Acquire(ref depth);
        Assert.False(harness.Images.IsMetadataCleared(metadataAddress, 0));

        // The recording host takes the dispatch; the presenter's render host answers whether the store is a clear.
        var host = new RecordingRenderHost { MetadataHost = presenter.RenderHost };
        var written = new BufferResourceInfo(false, true, false, false, false, 4);
        var pipelines = new FakePipelineProvider
        {
            Compute = RenderExecutorFixtures.ComputeProgram(RenderExecutorFixtures.Stage(
                new ShaderProgramInfo { Stage = ShaderStageKind.Compute, Hash = 1, Buffers = [written], StoresUniformValues = storesOneValue },
                buffers: [RenderExecutorFixtures.BufferDescriptor(metadataAddress, 4, bytes / 4)])),
        };
        var executor = new RenderExecutor(host, pipelines);
        presenter.Run(() => executor.Dispatch(1, RenderExecutorFixtures.Banks(), 4, 1, 1, 0x41));

        Assert.Equal(isClear, host.Calls.Contains($"clear_metadata {metadataAddress:X}"));
        Assert.Equal(!isClear, host.Calls.Exists(call => call.StartsWith("dispatch", StringComparison.Ordinal)));
        Assert.Equal(isClear, harness.Images.IsMetadataCleared(metadataAddress, 0));

        harness.Images.SetMetadataSlice(metadataAddress, 0, false);
        harness.Images.MarkHtileStale(metadataAddress, 0, 1, image, 0x200, 0x200, 1f, 0);
        presenter.Run(() => harness.Cache.FillBuffer(metadataAddress, bytes, 0xFFFFFFF0, isGds: false));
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
        private readonly Dictionary<(uint Layer, bool ThroughHtile), RenderExecutor> _readers = [];

        public DepthScene(HeadlessVulkan vulkan, bool stencil = false, uint layers = 1)
        {
            _vulkan = vulkan;
            Presenter = new PresenterUnderTest(vulkan);
            Presenter.LoadRenderingCommands();
            _vertices = Harness.MapBacked(0x10000, ReadWrite);
            Harness.Write(_vertices, Triangle(-1f, -1f, 3f, -1f, -1f, 3f));
            Target = RegisterWords.Color(Harness.MapBacked(0x10000, ReadWrite), Size, Size, sliceMax: layers - 1);
            Surface = Harness.MapBacked(0x50000, ReadWrite);
            // The memory of every layer holds 0.25.
            Harness.Write(Surface, MemoryMarshal.AsBytes(Enumerable.Repeat(0.25f, 0x30000 / sizeof(float)).ToArray().AsSpan()).ToArray());
            Depth = RegisterWords.Depth(Surface, Size, Size, stencilBase: stencil ? Harness.MapBacked(layers * 0x10000, ReadWrite) : 0);
            Depth = Depth with { ZInfo = Depth.ZInfo | (1u << 29), HtileBase = Surface + 0x30000 };
            _passes = Executor(SpirvFixedShaders.CreateSolidFragment(0f, 0f, 0f, 1f));
        }

        public CacheHarness Harness => Presenter.Harness;

        public RenderExecutor Executor(byte[] fragment, ulong firstProgramId = 1, ShaderStageResources? resources = null) =>
            new(Presenter.RenderHost, new FixedProgramProvider((IShaderPipelineHost)Presenter.Instance, _vertices, interpolationShader: fragment,
                vertexShader: CreatePositionVertexShader(), firstProgramId: firstProgramId) { FragmentResources = resources });

        public void Pass(DepthTargetWords depth, float clearDepth = 0.75f, byte clearStencil = 5)
        {
            var banks = Banks(Target);
            (banks.Context.DepthClearValue, banks.Context.StencilClearValue, banks.Context.DepthTarget) = (clearDepth, clearStencil, depth);
            Presenter.Run(() => _passes.DrawAuto(1, banks, Draw()));
        }

        public void FillHtile(uint layers, uint word, uint first = 0) =>
            Presenter.Run(() => Harness.Cache.FillBuffer(Depth.HtileBase + first * 0x8000, layers * 0x8000, word, isGds: false));

        public CachedImage Image(DepthTargetWords depth) => Presenter.Run(() =>
        {
            var request = ImageRequestBuilders.DepthTarget(depth, _vulkan.DeviceInfo)!.Value.Request;
            return Harness.Images.GetImage(Harness.Images.FindImage(ref request));
        });

        // One minus the depth that a texture read of the layer finds, through the HTile or in the memory alone. The channels that depth lacks read as 0, 0 and 1.
        public byte Read(uint layer, uint layers, bool throughHtile = true)
        {
            if (!_readers.TryGetValue((layer, throughHtile), out var reader))
            {
                var words = RegisterWords.Texture(Surface, GuestPixelFormat.Bits32Float, Size, Size, GuestImageType.Color2DArray,
                    GuestTileMode.Depth, layers: layers, baseArray: layer);
                words[3] = (words[3] & ~0xFFFu) | ViewFormatRules.PackDestinationSelect(4, 5, 6, 7);
                if (throughHtile)
                {
                    words[6] = (1u << 21) | ((uint)(Depth.HtileBase >> 8) << 24);
                    words[7] = (uint)(Depth.HtileBase >> 16);
                }

                var program = 2 * layer + (throughHtile ? 0u : 1);
                _readers[(layer, throughHtile)] = reader = Executor(CreateInvertingFragment(), 3 + 2 * program, new ShaderStageResources(
                    FixedProgramProvider.EmptyProgram(ShaderStageKind.Pixel, 0x60 + program, new ShaderResourceInfo { Images = [FloatSampledImage] }),
                    new ResourceSnapshot { Images = [words] }));
            }

            Presenter.Run(() => reader.DrawAuto(1, Banks(Target), Draw()));
            Presenter.Run(() => Presenter.InvokeMethod("FlushBatchedGuestCommands"));
            var pixel = Harness.ReadImageBytes(TargetImage(Presenter, Target))[..4];
            Assert.Equal([255, 255, 0], pixel[1..]);
            return pixel[0];
        }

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

    // The pass after the fill draws over layer zero. A read through HTile sees the clear only on untouched, filled layers, and not where the words
    // of a layer have been replaced since.
    [Theory]
    [InlineData(3u, 3u, true, false, (byte)64, (byte)64)]
    [InlineData(3u, 3u, true, false, (byte)64, (byte)64, true)]
    [InlineData(3u, 3u, false, false, (byte)255, (byte)255)]
    [InlineData(3u, 1u, true, false, (byte)255, (byte)255)]
    [InlineData(3u, 2u, true, false, (byte)255, (byte)64)]
    [InlineData(1u, 1u, true, false, (byte)64, (byte)64)]
    [InlineData(3u, 3u, true, true, (byte)255, (byte)255)]
    [InlineData(3u, 3u, true, true, (byte)64, (byte)255, false, "filled")]
    [InlineData(3u, 3u, true, true, (byte)64, (byte)255, false, "copied")]
    [InlineData(3u, 3u, true, true, (byte)255, (byte)255, false, "by the CPU")]
    public void SampledDepth_ReadsTheClearOfTheLayersNoPassRendered(uint layers, uint filled, bool throughHtile, bool expanded, byte last, byte middle,
        bool readOnly = false, string? words = null)
    {
        if (!Ready()) return;
        using var scene = new DepthScene(_vulkan);
        void Pass(uint layer) => scene.Pass(scene.Depth with { DepthView = layer | (layer << 13) });
        byte Read(uint layer) => scene.Read(layer, layers, throughHtile);

        for (uint layer = 0; layer < layers; layer++) Pass(layer);
        // The host remembers a draw's resources at the second one and keeps their views from the third on.
        for (uint draw = 0; draw < 3 * layers; draw++) Assert.Equal(255, Read(draw % layers));
        scene.FillHtile(filled, 0xFFFFFFF0);
        // The new words of the middle layer, or of all.
        if (words == "copied") scene.Presenter.Run(() => scene.Harness.Images.NoteMetadataCopy(scene.Depth.HtileBase + 0x8000, 0x8000));
        else if (words == "by the CPU") scene.Harness.ImageStore.MarkCpuWrite(scene.Depth.HtileBase, layers * 0x8000);
        else if (expanded) scene.FillHtile(words is null ? layers : 1, uint.MaxValue, words is null ? 0u : 1);
        if (readOnly) scene.Pass(scene.Depth with { DepthControl = scene.Depth.DepthControl & ~4u });
        else if (layers > 1) Pass(0);
        // A direct draw asks the image.
        var image = scene.Harness.Images.GetImage(Assert.Single(scene.Harness.ImagesInRange(scene.Surface, 0x8000)));
        var pending = image.MayClearDepthBeforeSample;
        if (layers > 1) Assert.Equal(readOnly ? 64 : 255, Read(0));
        Assert.Equal(last, Read(layers - 1));
        Assert.Equal(middle, Read(layers / 2));
        Assert.Equal((!expanded || words is "filled" or "copied") && (layers == 1 || filled > 1), pending);
    }

    // A read clears the layers of its own view. The clear of another layer stays pending for a read of that one: without the HTile it still finds what the
    // pass drew, and so does a read behind words that replace the clear. The draws that keep a view need not ask for a layer that no view has had.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SampledDepth_ClearsNoLayerItsViewLacks(bool expanded)
    {
        if (!Ready()) return;
        using var scene = new DepthScene(_vulkan);
        for (uint layer = 0; layer < 3; layer++) scene.Pass(scene.Depth with { DepthView = layer | (layer << 13) });
        scene.FillHtile(2, 0xFFFFFFF0);
        Assert.Equal((255, 64), (scene.Read(2, 3), scene.Read(1, 3)));
        var image = scene.Harness.Images.GetImage(Assert.Single(scene.Harness.ImagesInRange(scene.Surface, 0x8000)));
        Assert.Equal((1u, false), (image.HtileClear.Layers, image.MayClearDepthBeforeSample));
        Assert.Equal(255, scene.Read(0, 3, throughHtile: false));
        Assert.Equal((1u, true), (image.HtileClear.Layers, image.MayClearDepthBeforeSample));
        if (expanded) scene.FillHtile(1, uint.MaxValue);
        Assert.Equal(expanded ? 255 : 64, scene.Read(0, 3));
        Assert.Equal((64, 255), (scene.Read(1, 3), scene.Read(2, 3)));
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

    // The words of an HTile fill say whether it clears the depth: a depth field (ZMASK, bits 3:0) of 0 is a cleared tile, 13 an expanded
    // one that holds the clear value (0.75 here). A fill with expanded words (15), with or without stencil, keeps what a pass drew (0)
    // and the memory of a layer no pass rendered (0.25). A layer the fill does not reach still loads the clear a new surface starts with.
    // A compressed tile (1) whose depth bounds are both 1 or both 0 has that depth.
    [Theory]
    [InlineData(0xFFFFFFFFu, 2u, 0f, 0.25f)]
    [InlineData(0xFFFFF30Fu, 2u, 0f, 0.25f)]
    [InlineData(0xFFFFFFFFu, 1u, 0f, 0.75f)]
    [InlineData(0xFFFFFFF0u, 2u, 0.75f, 0.75f)]
    [InlineData(0xFFFFFFFDu, 2u, 0.75f, 0.75f)]
    [InlineData(0xFFFFFFF1u, 2u, 1f, 1f)]
    [InlineData(0xFFFFFFF1u, 1u, 1f, 0.75f)]
    [InlineData(0x00000001u, 2u, 0f, 0f)]
    public void AnHtileFill_ClearsTheDepthOnlyWithWordsThatReadAsClear(uint word, uint layers, float first, float second)
    {
        if (!Ready()) return;
        using var scene = new DepthScene(_vulkan);
        // The color target has one layer, so this pass over a view of both renders the first.
        scene.Pass(scene.Depth with { DepthView = 1u << 13 });
        scene.FillHtile(layers, word);
        var tests = scene.Depth with { DepthControl = scene.Depth.DepthControl & ~4u };
        scene.Pass(tests);
        scene.Pass(tests with { DepthView = 1 | (1u << 13) });
        scene.AssertLayers(scene.Depth with { DepthView = 1u << 13 }, texel => Assert.Equal(first, texel), texel => Assert.Equal(second, texel));
    }

    // The first pass clears both planes, or it writes nothing: then depth loads the clear a new surface starts with, and stencil its memory (0).
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void ALayeredPassLoadsOnlyTheHtileClearsOfEachPlane(bool depthFirst, bool readOnly)
    {
        if (!Ready()) return;
        using var scene = new DepthScene(_vulkan, stencil: true, layers: 2);
        var depth = scene.Depth with { DepthView = 1u << 13, DepthControl = 3u | (7u << 4) | (7u << 8) };
        scene.Pass(depth with { RenderControl = readOnly ? 0u : 3u }, 0.5f, 2);
        const uint depthOnly = 0xFFFFFFF0, stencilOnly = 0xFFFFFC0F;
        scene.FillHtile(2, depthFirst ? stencilOnly : depthOnly);
        scene.FillHtile(1, depthFirst ? depthOnly : stencilOnly);
        scene.Pass(depth);
        var image = scene.Image(depth);
        var stencil = scene.Harness.ReadImageBytes(image, ImageAspectFlags.StencilBit);
        var z = MemoryMarshal.Cast<byte, float>(scene.Harness.ReadImageBytes(image, ImageAspectFlags.DepthBit));
        for (var layer = 0; layer < 2; layer++)
        {
            var clearDepth = (layer == 0) == depthFirst;
            var offset = layer * (int)(Size * Size);
            Assert.False(z.Slice(offset, (int)(Size * Size)).ContainsAnyExcept(clearDepth ? 0.75f : 0.5f));
            Assert.False(stencil.AsSpan(offset, (int)(Size * Size)).ContainsAnyExcept((byte)(!clearDepth ? 5 : readOnly ? 0 : 2)));
        }

        Assert.Equal(default, scene.Harness.Images.PendingHtileClears(depth.HtileBase, 0, 2));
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
