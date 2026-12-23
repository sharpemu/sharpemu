// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.GpuCommands.Registers;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Vulkan;
using Silk.NET.Vulkan;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;
using ResourceSnapshot = SharpEmu.ShaderCompiler.Resources.ResourceSnapshot;

namespace SharpEmu.Libs.Tests.VideoOut;

// A 4_4_4_4 color target, which the device cannot render, draws into a proxy. The scope's draws reach the target in one pack
// when the scope ends, and every reader of the target ends the scope first.
public sealed unsafe partial class RenderHostDeviceTests
{
    // Opaque white in 4_4_4_4, whatever the channel order; the target holds black before the draws under test.
    private const ushort PackedWhite = 0xFFFF;

    private sealed class PackedScope : IDisposable
    {
        public PackedScope(RenderHostDeviceTests owner)
        {
            Presenter = new PresenterUnderTest(owner._vulkan!);
            Presenter.LoadRenderingCommands();
            var harness = Presenter.Harness;
            Target = harness.MapBacked(0x10000, ReadWrite);
            Vertices = harness.MapBacked(0x10000, ReadWrite);
            harness.Write(Vertices, Triangle(-1f, -1f, 3f, -1f, -1f, 3f));
            Words = RegisterWords.Color(Target, Size, Size, layout: ChannelLayout.Bits4_4_4_4);
            Banks = RenderHostDeviceTests.Banks(Words);
            Executor = CreateExecutor(firstProgramId: 1, white: true, fragment: null);
            // Black draws first: the vertex buffer leaves the stream path, whose copy into a new buffer would end a scope,
            // and white in the target then shows that the draws under test arrived.
            Draw(3, CreateExecutor(firstProgramId: 3, white: false, fragment: null));
            Flush();
        }

        // Another provider takes other program ids: a pixel program with other bindings or another color is another pipeline.
        public RenderExecutor CreateExecutor(ulong firstProgramId, bool white, ShaderStageResources? fragment, byte[]? shader = null)
        {
            var value = white ? 1f : 0f;
            return new(Presenter.RenderHost, new FixedProgramProvider((SharpEmu.Libs.Gpu.Pipelines.IShaderPipelineHost)Presenter.Instance, Vertices,
                interpolationShader: shader ?? SpirvFixedShaders.CreateSolidFragment(value, value, value, value), vertexShader: CreatePositionVertexShader(),
                firstProgramId: firstProgramId) { FragmentResources = fragment });
        }

        // Draws the inverse of the target's texel under each fragment.
        public RenderExecutor CreateInvertingExecutor(ulong firstProgramId)
        {
            var reader = FixedProgramProvider.EmptyProgram(ShaderStageKind.Pixel, 0x5E, new ShaderResourceInfo { Images = [FloatSampledImage] });
            return CreateExecutor(firstProgramId, white: false, new ShaderStageResources(reader,
                new ResourceSnapshot { Images = [RegisterWords.Texture(Target, GuestPixelFormat.Bits4_4_4_4UNorm, Size, Size)] }),
                CreateInvertingFragment());
        }

        public PresenterUnderTest Presenter { get; }
        public ulong Target { get; }
        public ulong Vertices { get; }
        public ColorTargetWords Words { get; }
        public RegisterBanks Banks { get; }
        public RenderExecutor Executor { get; }
        public long Packs => Presenter.Harness.Images.PackedColors.Packs;
        public long Unpacks => Presenter.Harness.Images.PackedColors.Unpacks;

        public void Draw(int count, RenderExecutor? executor = null) => Presenter.Run(() =>
        {
            for (var draw = 0; draw < count; draw++) (executor ?? Executor).DrawAuto(1, Banks, RenderHostDeviceTests.Draw());
        });

        public void Flush() => Presenter.Run(() => Presenter.InvokeMethod("FlushBatchedGuestCommands"));

        public ushort Center()
        {
            var pixels = Presenter.Harness.ReadImageBytes(TargetImage(Presenter, Words));
            return BitConverter.ToUInt16(pixels, (int)((Size / 2 * Size + Size / 2) * 2));
        }

        public void Dispose()
        {
            Presenter.Harness.Shutdown();
            Presenter.Dispose();
        }
    }

    // outColor = 1 - the sampled image's texel under the fragment.
    private static byte[] CreateInvertingFragment()
    {
        var module = new SpirvModuleBuilder();
        module.AddCapability(SpirvCapability.Shader);
        var voidType = module.TypeVoid();
        var intType = module.TypeInt(32, true);
        var floatType = module.TypeFloat(32);
        var vec2Type = module.TypeVector(floatType, 2);
        var ivec2Type = module.TypeVector(intType, 2);
        var vec4Type = module.TypeVector(floatType, 4);
        var imageType = module.TypeImage(floatType, SpirvImageDim.Dim2D, depth: false, arrayed: false, multisampled: false, sampled: 1, SpirvImageFormat.Unknown);
        var images = module.AddGlobalVariable(module.TypePointer(SpirvStorageClass.UniformConstant, module.TypeArray(imageType, 1)), SpirvStorageClass.UniformConstant);
        module.AddDecoration(images, SpirvDecoration.DescriptorSet, 0u);
        module.AddDecoration(images, SpirvDecoration.Binding, BindingLayout.NativeBindingIndex(ShaderStage.Pixel, ImageDescriptorBinding.ForImage(FloatSampledImage)!.Value));
        var position = module.AddGlobalVariable(module.TypePointer(SpirvStorageClass.Input, vec4Type), SpirvStorageClass.Input);
        module.AddDecoration(position, SpirvDecoration.BuiltIn, (uint)SpirvBuiltIn.FragCoord);
        var output = module.AddGlobalVariable(module.TypePointer(SpirvStorageClass.Output, vec4Type), SpirvStorageClass.Output);
        module.AddDecoration(output, SpirvDecoration.Location, 0);
        var main = module.BeginFunction(voidType, module.TypeFunction(voidType));
        module.AddLabel();
        var view = module.AddInstruction(SpirvOp.Load, imageType,
            module.AddInstruction(SpirvOp.AccessChain, module.TypePointer(SpirvStorageClass.UniformConstant, imageType), images, module.Constant(intType, 0)));
        var fragment = module.AddInstruction(SpirvOp.Load, vec4Type, position);
        var coordinate = module.AddInstruction(SpirvOp.ConvertFToS, ivec2Type, module.AddInstruction(SpirvOp.VectorShuffle, vec2Type, fragment, fragment, 0, 1));
        var texel = module.AddInstruction(SpirvOp.ImageFetch, vec4Type, view, coordinate, 2, module.Constant(intType, 0));
        var one = module.ConstantFloat(floatType, 1f);
        module.AddStatement(SpirvOp.Store, output, module.AddInstruction(SpirvOp.FSub, vec4Type, module.ConstantComposite(vec4Type, one, one, one, one), texel));
        module.AddStatement(SpirvOp.Return);
        module.EndFunction();
        module.AddEntryPoint(SpirvExecutionModel.Fragment, main, "main", [images, position, output]);
        module.AddExecutionMode(main, SpirvExecutionMode.OriginUpperLeft);
        return module.Build();
    }

    // The one- and two-channel sRGB texture formats decode as they are read: 0x80 is 0.216 linear, so the inverting draw writes
    // 0xC8. A device without the format reads the stored value (0x7F), and so does a texture over an image the game draws to: a
    // target in these formats is written without the encoding.
    [Theory]
    [InlineData(GuestPixelFormat.Bits8Srgb, ChannelLayout.Bits8, Format.R8Srgb)]
    [InlineData(GuestPixelFormat.Bits8_8Srgb, ChannelLayout.Bits8_8, Format.R8G8Srgb)]
    public void NarrowSrgbTexture_DecodesWhereTheDeviceCan(GuestPixelFormat format, ChannelLayout layout, Format host)
    {
        if (!Ready()) return;
        using var presenter = new PresenterUnderTest(_vulkan);
        presenter.LoadRenderingCommands();
        var harness = presenter.Harness;
        var vertices = harness.MapBacked(0x10000, ReadWrite);
        harness.Write(vertices, Triangle(-1f, -1f, 3f, -1f, -1f, 3f));
        var target = RegisterWords.Color(harness.MapBacked(0x10000, ReadWrite), Size, Size);
        var texture = harness.MapBacked(0x10000, ReadWrite);
        harness.Write(texture, Enumerable.Repeat((byte)0x80, 0x10000).ToArray());

        RenderExecutor Executor(ulong firstProgramId, byte[] fragment, ShaderStageResources? resources) =>
            new(presenter.RenderHost, new FixedProgramProvider((SharpEmu.Libs.Gpu.Pipelines.IShaderPipelineHost)presenter.Instance, vertices,
                interpolationShader: fragment, vertexShader: CreatePositionVertexShader(), firstProgramId: firstProgramId) { FragmentResources = resources });

        var reader = Executor(1, CreateInvertingFragment(), new ShaderStageResources(
            FixedProgramProvider.EmptyProgram(ShaderStageKind.Pixel, 0x5F, new ShaderResourceInfo { Images = [FloatSampledImage] }),
            new ResourceSnapshot { Images = [RegisterWords.Texture(texture, format, Size, Size)] }));
        byte Read()
        {
            presenter.Run(() => reader.DrawAuto(1, Banks(target), Draw()));
            presenter.Run(() => presenter.InvokeMethod("FlushBatchedGuestCommands"));
            return harness.ReadImageBytes(TargetImage(presenter, target))[0];
        }

        var decodes = (_vulkan.DeviceInfo.GetFormatProperties(host).OptimalTilingFeatures & FormatFeatureFlags.SampledImageFilterLinearBit) != 0;
        // The later draws keep the view of an earlier one.
        for (var draw = 0; draw < 4; draw++) Assert.Equal(decodes ? 0xC8 : 0x7F, Read());

        const float half = 0x80 / 255f;
        var writer = Executor(3, SpirvFixedShaders.CreateSolidFragment(half, half, half, half), null);
        presenter.Run(() => writer.DrawAuto(1, Banks(RegisterWords.Color(texture, Size, Size, layout: layout, type: ChannelType.Srgb)), Draw()));
        Assert.Equal(0x7F, Read());
        harness.Shutdown();
    }

    private bool ProxiesPackedTargets()
    {
        if (!Ready()) return false;
        if (!_vulkan!.DeviceInfo.SupportsColorAttachment(Format.R4G4B4A4UnormPack16)) return true;
        Console.Error.WriteLine("[TEST][SKIP] The device renders 4_4_4_4 targets natively; no proxy to pack.");
        return false;
    }

    // Draws with one rendering state stay in one scope: the target takes their result in one pack.
    [Fact]
    public void PackedTarget_DrawsOfOneScopePackOnce()
    {
        if (!ProxiesPackedTargets()) return;
        using var scope = new PackedScope(this);
        var before = scope.Packs;
        scope.Draw(3);
        Assert.Equal(before, scope.Packs);
        scope.Flush();
        Assert.Equal(before + 1, scope.Packs);
        Assert.Equal(PackedWhite, scope.Center());
        _vulkan!.AssertNoValidationMessages();
    }

    // A draw that samples the target while its scope is open ends the scope before its bindings, also when it keeps the texture
    // set of the draw before it, which commits no transition: it reads the packed draws, though its rendering state continues.
    // The draws write the inverse of what they sample: over white, the first writes black, and the second, which reads that
    // black, white again; a second draw that read the white from before the scope would leave black.
    [Fact]
    public void PackedTarget_ADrawThatSamplesItEndsTheScopeFirst()
    {
        if (!ProxiesPackedTargets()) return;
        using var scope = new PackedScope(this);
        var inverting = scope.CreateInvertingExecutor(firstProgramId: 5);
        scope.Draw(1);
        scope.Flush();
        scope.Draw(1, inverting);
        var before = scope.Packs;
        scope.Draw(1, inverting);
        Assert.Equal(before + 1, scope.Packs);
        scope.Flush();
        Assert.Equal(before + 2, scope.Packs);
        Assert.Equal(PackedWhite, scope.Center());
        _vulkan!.AssertNoValidationMessages();
    }

    // A scope that opens over the pack of the scope before it finds the proxy in step with the target: no unpack refills it.
    [Fact]
    public void PackedTarget_AScopeAfterAPackKeepsTheProxy()
    {
        if (!ProxiesPackedTargets()) return;
        using var scope = new PackedScope(this);
        var unpacks = scope.Unpacks;
        scope.Draw(1);
        scope.Flush();
        scope.Draw(1);
        scope.Flush();
        Assert.Equal(unpacks, scope.Unpacks);
        Assert.Equal(PackedWhite, scope.Center());
        _vulkan!.AssertNoValidationMessages();
    }

    // A scope that starts with a clear and continues commits the clear in its one pack.
    [Fact]
    public void PackedTarget_AClearedScopeCommitsOnce()
    {
        if (!ProxiesPackedTargets()) return;
        using var scope = new PackedScope(this);
        var before = scope.Packs;
        scope.Presenter.Run(() =>
        {
            var images = scope.Presenter.Harness.Images;
            var request = ImageRequestBuilders.ColorTarget(scope.Words, 0xF, 0, ignoreTargetMask: false)!.Value.Request;
            var image = images.FindImage(ref request);
            images.AcquireColorTargetView(image, request, PackedColorTarget.TryEncoding(Format.R4G4B4A4UnormPack16)!.Value, out var packed);
            var clear = packed!.Encoding.ConvertClear(new ClearColorValue(1f, 1f, 1f, 1f));
            var state = new RenderingState { Width = Size, Height = Size, Layers = 1, Samples = 1, ColorAttachmentCount = 1 };
            state.ColorAttachments[0] = new RenderingAttachment(packed.Attachment, packed.Encoding.AttachmentFormat,
                clear.Uint32_0, clear.Uint32_1, clear.Uint32_2, clear.Uint32_3, true, false, false, false, false) { Packed = packed };
            for (var draw = 0; draw < 3; draw++) scope.Presenter.RenderHost.BeginRendering(in state);
            scope.Presenter.RenderHost.EndRendering();
        });
        Assert.Equal(before + 1, scope.Packs);
        Assert.Equal(PackedWhite, scope.Center());
        _vulkan!.AssertNoValidationMessages();
    }

    // A download of the target while its scope is open ends the scope first and reads the packed draws.
    [Fact]
    public void PackedTarget_ADownloadDuringTheScopeReadsThePackedDraws()
    {
        if (!ProxiesPackedTargets()) return;
        using var scope = new PackedScope(this);
        var before = scope.Packs;
        scope.Draw(2);
        Assert.Equal(before, scope.Packs);
        Assert.Equal(PackedWhite, scope.Center());
        Assert.Equal(before + 1, scope.Packs);
        _vulkan!.AssertNoValidationMessages();
    }
}
