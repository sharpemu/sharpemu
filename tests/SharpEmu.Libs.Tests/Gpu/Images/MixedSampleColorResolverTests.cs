// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.InteropServices;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Vulkan;
using SharpEmu.ShaderCompiler.Vulkan;
using Silk.NET.Vulkan;
using Xunit;

namespace SharpEmu.Libs.Tests.Gpu.Images;

// The decisions of the temporary-multisample fallback for mixed color and depth sample counts, which need no device.
public sealed class MixedSampleFallbackDecisionTests
{
    [Theory]
    [InlineData(false, 1u, 4u, true)]
    [InlineData(false, 1u, 2u, true)]
    [InlineData(false, 2u, 4u, true)]
    [InlineData(true, 1u, 4u, false)]
    [InlineData(false, 4u, 4u, false)]
    [InlineData(false, 1u, 1u, false)]
    [InlineData(false, 4u, 1u, false)]
    [InlineData(false, 0u, 4u, false)]
    public void ASubstitutionIsNeededOnlyWithoutTheExtensionsAndWithFewerColorSamples(bool extensions, uint color, uint depth, bool expected) =>
        Assert.Equal(expected, MixedSampleColorResolver.NeedsSubstitution(extensions, color, depth));

    [Theory]
    [InlineData(1u, false)]
    [InlineData(2u, true)]
    [InlineData(3u, false)]
    [InlineData(4u, true)]
    [InlineData(8u, true)]
    [InlineData(16u, true)]
    [InlineData(32u, false)]
    public void OnlyPowerOfTwoSampleCountsUpToSixteenResolve(uint samples, bool expected) =>
        Assert.Equal(expected, MixedSampleColorResolver.IsSupportedSampleCount(samples));

    [Theory]
    [InlineData(Format.R8Unorm, 1u)]
    [InlineData(Format.R8Uint, 1u)]
    [InlineData(Format.R16Sfloat, 2u)]
    [InlineData(Format.R8G8B8A8Unorm, 4u)]
    [InlineData(Format.R8G8B8A8Srgb, 4u)]
    [InlineData(Format.B8G8R8A8Unorm, 4u)]
    [InlineData(Format.A2B10G10R10UnormPack32, 4u)]
    [InlineData(Format.B10G11R11UfloatPack32, 4u)]
    [InlineData(Format.R32Uint, 4u)]
    [InlineData(Format.R32Sint, 4u)]
    [InlineData(Format.R16G16B16A16Sfloat, 8u)]
    [InlineData(Format.R16G16B16A16Unorm, 8u)]
    [InlineData(Format.R32G32B32A32Sfloat, 16u)]
    [InlineData(Format.R32G32B32A32Uint, 16u)]
    [InlineData(Format.D32Sfloat, 0u)]
    [InlineData(Format.D24UnormS8Uint, 0u)]
    [InlineData(Format.Undefined, 0u)]
    public void EveryColorFormatClassMapsToAnIntegerStorageTexelSize(Format format, uint expected) =>
        Assert.Equal(expected, MixedSampleColorResolver.TexelBytes(format));

    [Fact]
    public void TemporariesAreKeyedByFormatExtentLayersAndSamples()
    {
        var key = new MixedSampleColorResolver.TemporaryKey(Format.R8G8B8A8Unorm, 960, 1080, 1, 4);
        Assert.Equal(key, new MixedSampleColorResolver.TemporaryKey(Format.R8G8B8A8Unorm, 960, 1080, 1, 4));
        Assert.NotEqual(key, key with { Format = Format.R8G8B8A8Srgb });
        Assert.NotEqual(key, key with { Width = 961 });
        Assert.NotEqual(key, key with { Height = 1081 });
        Assert.NotEqual(key, key with { Layers = 2 });
        Assert.NotEqual(key, key with { Samples = 2 });
        Assert.Equal(new MixedSampleColorResolver.PassKey(4, 4, true), new MixedSampleColorResolver.PassKey(4, 4, true));
        Assert.NotEqual(new MixedSampleColorResolver.PassKey(4, 4, true), new MixedSampleColorResolver.PassKey(4, 4, false));
    }

    [Fact]
    public void ARenderingStateThatSubstitutesDiffersFromOneThatDoesNot()
    {
        var plain = new RenderingState { Width = 8, Height = 8, Layers = 1, Samples = 4 };
        var substituted = plain;
        substituted.SubstitutedColorSamples = 1;
        Assert.NotEqual(plain, substituted);
        Assert.NotEqual(plain.GetHashCode(), substituted.GetHashCode());
        // It is not the mixed-samples path, whose pipelines carry the color sample count.
        Assert.Equal(0u, substituted.ColorSamples);
        substituted.SubstitutedColorSamples = 0;
        Assert.Equal(plain, substituted);
    }

    [Theory]
    [InlineData(1u)]
    [InlineData(2u)]
    [InlineData(4u)]
    [InlineData(8u)]
    [InlineData(16u)]
    public void EveryTexelSizeAssemblesBothModules(uint texelBytes)
    {
        foreach (var samples in new[] { 2u, 4u, 8u, 16u })
        {
            var broadcast = MixedSampleShaders.CreateBroadcast(texelBytes, samples);
            var resolve = MixedSampleShaders.CreateResolve(texelBytes, samples);
            Assert.Equal(0x07230203u, BitConverter.ToUInt32(broadcast, 0));
            Assert.Equal(0x07230203u, BitConverter.ToUInt32(resolve, 0));
            Assert.NotEqual(broadcast.Length, resolve.Length);
        }

        // One unrolled step per sample: a larger count assembles a larger module.
        Assert.True(MixedSampleShaders.CreateResolve(texelBytes, 8).Length > MixedSampleShaders.CreateResolve(texelBytes, 2).Length);
        Assert.Throws<ArgumentOutOfRangeException>(() => MixedSampleShaders.CreateResolve(texelBytes, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => MixedSampleShaders.CreateBroadcast(3, 4));
    }
}

[Collection(SchedulingStateCollection.Name)]
public sealed unsafe class MixedSampleColorResolverDeviceTests(HeadlessVulkanFixture fixture) : IClassFixture<HeadlessVulkanFixture>
{
    private const uint Size = 8;
    private const Format ColorFormat = Format.R8G8B8A8Unorm;
    private static readonly byte[] Original = [0x40, 0x80, 0xC0, 0xFF];
    private static readonly byte[] Shaded = [0xFF, 0x00, 0x00, 0xFF];

    private static ImageDescription Color() => Describe(ColorFormat, GuestPixelFormat.Bits8_8_8_8UNorm, 4, 1, ArrayBackedSpace.Base);

    private static ImageDescription Depth(uint samples) => Describe(Format.D32Sfloat, GuestPixelFormat.Bits32Float, 4, samples, ArrayBackedSpace.Base + 0x100000);

    private static ImageDescription Describe(Format format, GuestPixelFormat guest, uint bytes, uint samples, ulong address)
    {
        var description = ImageDescription.Create();
        description.Data = new SharpEmu.HLE.GpuMemory.GuestSpan(address, (ulong)Size * Size * bytes * samples);
        description.PixelFormat = format;
        description.GuestFormat = guest;
        description.Extent = new Extent3D(Size, Size, 1);
        description.Pitch = Size;
        description.BytesPerBlock = bytes;
        description.Samples = samples;
        return description;
    }

    private static byte[] Pixels(byte[] texel)
    {
        var bytes = new byte[Size * Size * 4];
        for (var index = 0; index < bytes.Length; index++) bytes[index] = texel[index % 4];
        return bytes;
    }

    private static byte[] Texel(byte[] image, uint x, uint y) => image.AsSpan((int)((y * Size + x) * 4), 4).ToArray();

    // The triangle (-1,-1) (1,-1) (-1,1): its hypotenuse runs along the anti-diagonal of the target, through the pixels with
    // x + y == 7, which it covers in part.
    private static byte[] HalfTriangleVertex()
    {
        var m = new SpirvModuleBuilder();
        m.AddCapability(SpirvCapability.Shader);
        var voidType = m.TypeVoid();
        var intType = m.TypeInt(32, true);
        var uintType = m.TypeInt(32, false);
        var floatType = m.TypeFloat(32);
        var vec2 = m.TypeVector(floatType, 2);
        var vec4 = m.TypeVector(floatType, 4);
        var index = m.AddGlobalVariable(m.TypePointer(SpirvStorageClass.Input, intType), SpirvStorageClass.Input);
        m.AddDecoration(index, SpirvDecoration.BuiltIn, (uint)SpirvBuiltIn.VertexIndex);
        var position = m.AddGlobalVariable(m.TypePointer(SpirvStorageClass.Output, vec4), SpirvStorageClass.Output);
        m.AddDecoration(position, SpirvDecoration.BuiltIn, (uint)SpirvBuiltIn.Position);
        var main = m.BeginFunction(voidType, m.TypeFunction(voidType));
        m.AddLabel();
        var vertex = m.AddInstruction(SpirvOp.Bitcast, uintType, m.AddInstruction(SpirvOp.Load, intType, index));
        var x = m.AddInstruction(SpirvOp.BitwiseAnd, uintType, vertex, m.Constant(uintType, 1));
        var y = m.AddInstruction(SpirvOp.BitwiseAnd, uintType, m.AddInstruction(SpirvOp.ShiftRightLogical, uintType, vertex, m.Constant(uintType, 1)), m.Constant(uintType, 1));
        var two = m.ConstantFloat(floatType, 2f);
        var one = m.ConstantFloat(floatType, 1f);
        var fx = m.AddInstruction(SpirvOp.FSub, floatType, m.AddInstruction(SpirvOp.FMul, floatType, m.AddInstruction(SpirvOp.ConvertUToF, floatType, x), two), one);
        var fy = m.AddInstruction(SpirvOp.FSub, floatType, m.AddInstruction(SpirvOp.FMul, floatType, m.AddInstruction(SpirvOp.ConvertUToF, floatType, y), two), one);
        var zero = m.ConstantFloat(floatType, 0.5f);
        m.AddStatement(SpirvOp.Store, position, m.AddInstruction(SpirvOp.CompositeConstruct, vec4, fx, fy, zero, one));
        m.AddStatement(SpirvOp.Return);
        m.EndFunction();
        _ = vec2;
        m.AddEntryPoint(SpirvExecutionModel.Vertex, main, "main", [index, position]);
        return m.Build();
    }

    private static byte[] ShadedFragment()
    {
        var m = new SpirvModuleBuilder();
        m.AddCapability(SpirvCapability.Shader);
        var voidType = m.TypeVoid();
        var floatType = m.TypeFloat(32);
        var vec4 = m.TypeVector(floatType, 4);
        var output = m.AddGlobalVariable(m.TypePointer(SpirvStorageClass.Output, vec4), SpirvStorageClass.Output);
        m.AddDecoration(output, SpirvDecoration.Location, 0);
        var main = m.BeginFunction(voidType, m.TypeFunction(voidType));
        m.AddLabel();
        var color = m.ConstantComposite(vec4, m.ConstantFloat(floatType, 1f), m.ConstantFloat(floatType, 0f), m.ConstantFloat(floatType, 0f), m.ConstantFloat(floatType, 1f));
        m.AddStatement(SpirvOp.Store, output, color);
        m.AddStatement(SpirvOp.Return);
        m.EndFunction();
        m.AddExecutionMode(main, SpirvExecutionMode.OriginUpperLeft);
        m.AddEntryPoint(SpirvExecutionModel.Fragment, main, "main", [output]);
        return m.Build();
    }

    private sealed class TrianglePipeline : IDisposable
    {
        private readonly HeadlessVulkan _vulkan;
        public readonly PipelineLayout Layout;
        public readonly Pipeline Pipeline;

        public TrianglePipeline(HeadlessVulkan vulkan, uint samples)
        {
            _vulkan = vulkan;
            var info = new PipelineLayoutCreateInfo { SType = StructureType.PipelineLayoutCreateInfo };
            Assert.Equal(Result.Success, vulkan.Vk.CreatePipelineLayout(vulkan.DeviceInfo.Device, &info, null, out Layout));
            Pipeline = CreatePipeline(vulkan, samples, Layout);
        }

        private static Pipeline CreatePipeline(HeadlessVulkan vulkan, uint samples, PipelineLayout layout)
        {
            var vk = vulkan.Vk;
            var device = vulkan.DeviceInfo.Device;
            ShaderModule Module(byte[] code)
            {
                fixed (byte* pointer = code)
                {
                    var info = new ShaderModuleCreateInfo { SType = StructureType.ShaderModuleCreateInfo, CodeSize = (nuint)code.Length, PCode = (uint*)pointer };
                    Assert.Equal(Result.Success, vk.CreateShaderModule(device, &info, null, out var module));
                    return module;
                }
            }

            var vertex = Module(HalfTriangleVertex());
            var fragment = Module(ShadedFragment());
            var entry = (byte*)Marshal.StringToHGlobalAnsi("main");
            try
            {
                var stages = stackalloc PipelineShaderStageCreateInfo[2];
                stages[0] = new PipelineShaderStageCreateInfo { SType = StructureType.PipelineShaderStageCreateInfo, Stage = ShaderStageFlags.VertexBit, Module = vertex, PName = entry };
                stages[1] = new PipelineShaderStageCreateInfo { SType = StructureType.PipelineShaderStageCreateInfo, Stage = ShaderStageFlags.FragmentBit, Module = fragment, PName = entry };
                var vertexInput = new PipelineVertexInputStateCreateInfo { SType = StructureType.PipelineVertexInputStateCreateInfo };
                var assembly = new PipelineInputAssemblyStateCreateInfo { SType = StructureType.PipelineInputAssemblyStateCreateInfo, Topology = PrimitiveTopology.TriangleList };
                var viewport = new PipelineViewportStateCreateInfo { SType = StructureType.PipelineViewportStateCreateInfo, ViewportCount = 1, ScissorCount = 1 };
                var raster = new PipelineRasterizationStateCreateInfo { SType = StructureType.PipelineRasterizationStateCreateInfo, PolygonMode = PolygonMode.Fill, CullMode = CullModeFlags.None, LineWidth = 1f };
                var multisample = new PipelineMultisampleStateCreateInfo { SType = StructureType.PipelineMultisampleStateCreateInfo, RasterizationSamples = ImageDescription.VulkanSampleCount(samples) };
                var depth = new PipelineDepthStencilStateCreateInfo { SType = StructureType.PipelineDepthStencilStateCreateInfo, DepthTestEnable = true, DepthWriteEnable = true, DepthCompareOp = CompareOp.LessOrEqual };
                var attachment = new PipelineColorBlendAttachmentState { ColorWriteMask = ColorComponentFlags.RBit | ColorComponentFlags.GBit | ColorComponentFlags.BBit | ColorComponentFlags.ABit };
                var blend = new PipelineColorBlendStateCreateInfo { SType = StructureType.PipelineColorBlendStateCreateInfo, AttachmentCount = 1, PAttachments = &attachment };
                var states = stackalloc DynamicState[2] { DynamicState.Viewport, DynamicState.Scissor };
                var dynamic = new PipelineDynamicStateCreateInfo { SType = StructureType.PipelineDynamicStateCreateInfo, DynamicStateCount = 2, PDynamicStates = states };
                var format = ColorFormat;
                var rendering = new PipelineRenderingCreateInfo
                {
                    SType = StructureType.PipelineRenderingCreateInfo,
                    ColorAttachmentCount = 1,
                    PColorAttachmentFormats = &format,
                    DepthAttachmentFormat = Format.D32Sfloat,
                };
                var create = new GraphicsPipelineCreateInfo
                {
                    SType = StructureType.GraphicsPipelineCreateInfo,
                    PNext = &rendering,
                    StageCount = 2,
                    PStages = stages,
                    PVertexInputState = &vertexInput,
                    PInputAssemblyState = &assembly,
                    PViewportState = &viewport,
                    PRasterizationState = &raster,
                    PMultisampleState = &multisample,
                    PDepthStencilState = &depth,
                    PColorBlendState = &blend,
                    PDynamicState = &dynamic,
                    Layout = layout,
                };
                Assert.Equal(Result.Success, vk.CreateGraphicsPipelines(device, default, 1, &create, null, out var pipeline));
                return pipeline;
            }
            finally
            {
                Marshal.FreeHGlobal((nint)entry);
                vk.DestroyShaderModule(device, vertex, null);
                vk.DestroyShaderModule(device, fragment, null);
            }
        }

        public void Dispose()
        {
            _vulkan.Vk.DestroyPipeline(_vulkan.DeviceInfo.Device, Pipeline, null);
            _vulkan.Vk.DestroyPipelineLayout(_vulkan.DeviceInfo.Device, Layout, null);
        }
    }

    private static MixedSampleTarget Target(CachedImage real, bool clear = false, ClearColorValue clearValue = default) =>
        new(real, ColorFormat, new SubresourceRange(0, 1, 0, 1), clear, clearValue);

    private bool Ready(out HeadlessVulkan vulkan)
    {
        vulkan = fixture.Vulkan!;
        return GatePrerequisites.Ready(fixture.Vulkan) && fixture.Vulkan!.DeviceInfo.StorageImageMultisampleSupported;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ADrawIntoTheTemporaryWritesEveryPixelAnySampleCovered(bool clear)
    {
        if (!Ready(out var vulkan)) return;
        using var harness = new ImageTestHarness(vulkan);
        var real = harness.CreateImage(Color());
        var depth = harness.CreateImage(Depth(4));
        harness.UploadImage(real, Pixels(Original), ImageTestHarness.WholeImageCopies(Color(), 0));
        using var triangle = new TrianglePipeline(vulkan, 4);
        using var resolver = harness.Run(() => new MixedSampleColorResolver(harness.Device, harness.Scheduler, harness.Guest));
        harness.Run(() =>
        {
            var command = new CommandBuffer(harness.Scheduler.Current.Handle);
            var green = new ClearColorValue { Float32_1 = 1f, Float32_3 = 1f };
            var scope = resolver.Begin(command, [Target(real, clear, green)], Size, Size, 1, 4, allowLoadClear: true);
            Assert.Equal(clear, scope.Items[0].ClearOnLoad);
            Assert.Equal(clear ? 0L : 1L, resolver.Broadcasts);
            depth.Transition(AccessFlags.DepthStencilAttachmentReadBit | AccessFlags.DepthStencilAttachmentWriteBit, null, command);
            var depthView = depth.GetOrCreateView(ImageViewDescription.Default with
            {
                Format = Format.D32Sfloat, Aspect = ImageAspectFlags.DepthBit, Usage = ImageUsageFlags.DepthStencilAttachmentBit,
            });
            var color = new RenderingAttachmentInfo
            {
                SType = StructureType.RenderingAttachmentInfo, ImageView = scope.Items[0].Attachment, ImageLayout = ImageLayout.General,
                LoadOp = scope.Items[0].ClearOnLoad ? AttachmentLoadOp.Clear : AttachmentLoadOp.Load,
                ClearValue = new ClearValue { Color = green }, StoreOp = AttachmentStoreOp.Store,
            };
            var depthInfo = new RenderingAttachmentInfo
            {
                SType = StructureType.RenderingAttachmentInfo, ImageView = depthView, ImageLayout = ImageLayout.General,
                LoadOp = AttachmentLoadOp.Clear, StoreOp = AttachmentStoreOp.Store,
                ClearValue = new ClearValue { DepthStencil = new ClearDepthStencilValue(1f, 0) },
            };
            var rendering = new RenderingInfo
            {
                SType = StructureType.RenderingInfo, RenderArea = new Rect2D(default, new Extent2D(Size, Size)), LayerCount = 1,
                ColorAttachmentCount = 1, PColorAttachments = &color, PDepthAttachment = &depthInfo,
            };
            var vk = harness.Vk;
            vk.CmdBeginRendering(command, &rendering);
            vk.CmdBindPipeline(command, PipelineBindPoint.Graphics, triangle.Pipeline);
            var viewport = new Viewport(0, 0, Size, Size, 0, 1);
            var scissor = new Rect2D(default, new Extent2D(Size, Size));
            vk.CmdSetViewport(command, 0, 1, &viewport);
            vk.CmdSetScissor(command, 0, 1, &scissor);
            vk.CmdDraw(command, 3, 1, 0, 0);
            vk.CmdEndRendering(command);
            resolver.End(command, scope);
        });

        var pixels = harness.ReadImage(real, ImageTestHarness.WholeImageCopies(Color(), 0), Size * Size * 4);
        Assert.Equal(Shaded, Texel(pixels, 0, 0));
        Assert.Equal(Shaded, Texel(pixels, 3, 3));
        // The hypotenuse crosses these pixels: some of their samples are covered, so the pixel takes the shaded value.
        for (uint x = 0; x < Size; x++) Assert.Equal(Shaded, Texel(pixels, x, Size - 1 - x));
        // Beyond the hypotenuse nothing is covered and the pixel keeps its value.
        byte[] untouched = clear ? [0, 255, 0, 255] : Original;
        Assert.Equal(untouched, Texel(pixels, 7, 7));
        Assert.Equal(untouched, Texel(pixels, 6, 5));
        Assert.Equal(1, resolver.TemporaryCount);
        Assert.Equal(1, resolver.FreeTemporaryCount);
        Assert.Equal(1, resolver.Begins);
        Assert.Equal(1, resolver.Resolves);
        harness.AssertNoValidationMessages();
    }

    [Fact]
    public void AScopeWithoutDrawsLeavesTheImageAndReusesItsTemporary()
    {
        if (!Ready(out var vulkan)) return;
        using var harness = new ImageTestHarness(vulkan);
        var real = harness.CreateImage(Color());
        var other = harness.CreateImage(Color() with { Data = new SharpEmu.HLE.GpuMemory.GuestSpan(ArrayBackedSpace.Base + 0x200000, Size * Size * 4) });
        var pattern = ImageTestHarness.Pattern((int)(Size * Size * 4), 7);
        harness.UploadImage(real, pattern, ImageTestHarness.WholeImageCopies(Color(), 0));
        using var resolver = harness.Run(() => new MixedSampleColorResolver(harness.Device, harness.Scheduler, harness.Guest));
        harness.Run(() =>
        {
            var command = new CommandBuffer(harness.Scheduler.Current.Handle);
            resolver.End(command, resolver.Begin(command, [Target(real)], Size, Size, 1, 4));
            // The temporary returns to the pool; a second scope of the same key takes it, a third image needs a second one.
            var first = resolver.Begin(command, [Target(real)], Size, Size, 1, 4);
            Assert.Equal(1, resolver.TemporaryCount);
            var both = resolver.Begin(command, [Target(other)], Size, Size, 1, 4);
            Assert.Equal(2, resolver.TemporaryCount);
            resolver.End(command, both);
            resolver.End(command, first);
        });

        Assert.Equal(pattern, harness.ReadImage(real, ImageTestHarness.WholeImageCopies(Color(), 0), Size * Size * 4));
        Assert.Equal(2, resolver.FreeTemporaryCount);
        harness.AssertNoValidationMessages();
    }

    [Fact]
    public void APendingClearReachesTheRealImageBeforeTheBroadcast()
    {
        if (!Ready(out var vulkan)) return;
        using var harness = new ImageTestHarness(vulkan);
        var real = harness.CreateImage(Color());
        harness.UploadImage(real, Pixels(Original), ImageTestHarness.WholeImageCopies(Color(), 0));
        using var resolver = harness.Run(() => new MixedSampleColorResolver(harness.Device, harness.Scheduler, harness.Guest));
        var clear = new ClearColorValue { Float32_0 = 0f, Float32_1 = 1f, Float32_2 = 0f, Float32_3 = 1f };
        harness.Run(() =>
        {
            var command = new CommandBuffer(harness.Scheduler.Current.Handle);
            resolver.End(command, resolver.Begin(command, [Target(real, clear: true, clearValue: clear)], Size, Size, 1, 4));
        });

        var pixels = harness.ReadImage(real, ImageTestHarness.WholeImageCopies(Color(), 0), Size * Size * 4);
        Assert.Equal(new byte[] { 0x00, 0xFF, 0x00, 0xFF }, Texel(pixels, 0, 0));
        Assert.Equal(new byte[] { 0x00, 0xFF, 0x00, 0xFF }, Texel(pixels, 7, 7));
        harness.AssertNoValidationMessages();
    }

    [Fact]
    public void ARealImageWithoutAnIntegerStorageClassIsRefusedPrecisely()
    {
        if (!Ready(out var vulkan)) return;
        using var fatal = new FatalScope();
        using var harness = new ImageTestHarness(vulkan);
        var real = harness.CreateImage(Color());
        using var resolver = harness.Run(() => new MixedSampleColorResolver(harness.Device, harness.Scheduler, harness.Guest));
        harness.Run(() =>
        {
            var command = new CommandBuffer(harness.Scheduler.Current.Handle);
            var depthLike = new MixedSampleTarget(real, Format.D32Sfloat, new SubresourceRange(0, 1, 0, 1), false, default);
            Assert.ThrowsAny<Exception>(() => resolver.Begin(command, [depthLike], Size, Size, 1, 4));
            Assert.ThrowsAny<Exception>(() => resolver.Begin(command, [Target(real)], Size, Size, 1, 3));
        });

        Assert.Equal(2, fatal.Messages.Count);
        Assert.Contains("no integer storage class", fatal.Messages[0]);
        Assert.Contains("not a power of two", fatal.Messages[1]);
        harness.AssertNoValidationMessages();
    }
}
