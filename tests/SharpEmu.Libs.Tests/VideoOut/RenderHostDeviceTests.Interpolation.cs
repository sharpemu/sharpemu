// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.InteropServices;
using SharpEmu.HLE.Host;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Gpu.Vulkan;
using SharpEmu.Libs.VideoOut;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Vulkan;
using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Vulkan;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.Libs.Tests.VideoOut;

public sealed unsafe partial class RenderHostDeviceTests
{
    [Fact]
    public void PixelShaderLoadsTheTextureSelectedByEachDraw()
    {
        if (!Ready()) return;
        using var fatal = new FatalScope();
        using var device = HeadlessVulkan.TryCreate(bindlessHeap: true);
        if (!GatePrerequisites.Ready(device)) return;
        using var presenter = new PresenterUnderTest(device);
        device.Vk.GetPhysicalDeviceProperties(device.Physical, out var properties);
        presenter.SetField("_minStorageBufferOffsetAlignment", properties.Limits.MinStorageBufferOffsetAlignment);
        presenter.LoadRenderingCommands();
        var harness = presenter.Harness;
        var target = RegisterWords.Color(harness.MapBacked(0x10000, ReadWrite), Size, Size);
        var vertices = harness.MapBacked(0x10000, ReadWrite);
        harness.Write(vertices, Triangle(-1f, -1f, 3f, -1f, -1f, 3f));
        var material = harness.MapBacked(0x10000, ReadWrite);
        var heap = harness.MapBacked(0x10000, ReadWrite);
        for (uint key = 0; key < 2; key++)
        {
            var address = harness.MapBacked(0x10000, ReadWrite);
            harness.Write(address, BitConverter.GetBytes((float)key));
            var texture = RegisterWords.Texture(address, GuestPixelFormat.Bits32Float, 1, 1, GuestImageType.Color2D);
            harness.Write(heap + key * 32, MemoryMarshal.AsBytes(texture.AsSpan()).ToArray());
            harness.Write(material + key * 224 + 4, BitConverter.GetBytes(key));
        }
        uint[] userData = [(uint)material, (uint)(material >> 32) | 224u << 16, 2, 0,
            (uint)heap, (uint)(heap >> 32) | 32u << 16, 2, 0, 0];
        bool ReadWord(ulong address, out uint word)
        {
            Span<byte> bytes = stackalloc byte[4];
            var read = harness.Memory.TryRead(address, bytes);
            word = read ? BitConverter.ToUInt32(bytes) : 0;
            return read;
        }
        var program = Program(Vop1(0, "VMovB32", 1, Gen5Operand.Scalar(8)), ReadFirstLane(4, 9, 1),
            Sop2(8, "SMulI32", 10, Gen5Operand.Scalar(9), Operand(224)),
            Sop2(16, "SAddU32", 11, Gen5Operand.Scalar(10), Operand(4)),
            ScalarBufferLoad(20, 0, destination: 12, dynamicOffsetRegister: 11),
            Sop2(28, "SLshlB32", 13, Gen5Operand.Scalar(12), Operand(5)),
            ScalarBufferLoad(32, 4, destination: 16, count: 8, dynamicOffsetRegister: 13),
            MoveVector(40, 0, 0), MoveVector(48, 1, 0), Image(56, "ImageLoad", 16, dmask: 1),
            MoveVector(64, 5, 0x3F800000), new Gen5ShaderInstruction(72, Gen5ShaderEncoding.Exp, "Exp", [],
                [Gen5Operand.Vector(4), Gen5Operand.Vector(4), Gen5Operand.Vector(4), Gen5Operand.Vector(5)],
                [], new Gen5ExportControl(0, 15, false, true, true)), EndProgram(80));
        var plan = ShaderResourcePlan.Extract(program, ShaderStage.Pixel, Hash, 0, 9,
            bindlessHeap: true, scalarDataOnDevice: false, stableImageLimits: new(128, 64, 64, 64, 256));
        var initial = new ResourceSnapshot();
        var first = new ResourceSpecialization();
        Assert.True(ResourceMaterializer.Materialize(plan, Inputs(userData, ReadWord, ReadWord), ref initial, ref first));
        var resources = ResourceMaterializer.ApplyTo(plan, first);
        Assert.NotEqual(0u, resources.Info.Images[0].IndirectMappingOffset & DescriptorConstants.IndirectMapPointer);
        var layout = BindingLayout.Allocate(resources.Info, BindingLayout.CollectUserDataRegisters(program, 0, 9), false, true, false);
        var request = new ShaderCompileRequest(plan, resources, layout) { PixelOutputs = [new(0, 0, Gen5PixelOutputKind.Float)] };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        var pixel = new ShaderProgramInfo { Stage = ShaderStageKind.Pixel, Hash = 2, Resources = resources, Bindings = layout,
            UserDataCount = 9, Buffers = resources.Info.Buffers.Select(b => new BufferResourceInfo(b.Read, b.Written, b.Atomic,
                b.Formatted, b.Scalar, b.MaxByteExtent)).ToArray(),
            Images = resources.Info.Images.Select(_ => new ImageResourceInfo(SharpEmu.Libs.Gpu.Rendering.ImageResourceClass.Sampled, false)).ToArray() };
        var provider = new FixedProgramProvider((IShaderPipelineHost)presenter.Instance, vertices,
            interpolationShader: shader.Spirv, vertexShader: CreatePositionVertexShader());
        var executor = new RenderExecutor(presenter.RenderHost, provider);
        foreach (var key in new uint[] { 0, 1 })
        {
            userData[8] = key;
            var snapshot = new ResourceSnapshot();
            var specialization = new ResourceSpecialization();
            Assert.True(ResourceMaterializer.Materialize(plan, Inputs(userData, ReadWord, ReadWord), ref snapshot, ref specialization));
            Assert.Equal(first, specialization);
            provider.FragmentResources = new(pixel, snapshot);
            presenter.Run(() => executor.DrawAuto(1, Banks(target), Draw()));
            presenter.Run(() => presenter.InvokeMethod("FlushBatchedGuestCommands"));
            harness.Finish();
            var color = Pixel(harness.ReadImageBytes(TargetImage(presenter, target)), Size / 2, Size / 2);
            Assert.Equal(key == 0 ? 0xFF000000u : 0xFFFFFFFFu, color);
        }
        harness.Shutdown();
        device.AssertNoValidationMessages();
    }

    [Fact]
    public void IndependentPixelSamplersReadTheirOwnBorderColorsOnTheNextDraw()
    {
        if (!Ready()) return;
        using var presenter = new PresenterUnderTest(_vulkan);
        presenter.LoadRenderingCommands();
        var harness = presenter.Harness;
        var target = RegisterWords.Color(harness.MapBacked(0x10000, ReadWrite), Size, Size);
        var vertices = harness.MapBacked(0x10000, ReadWrite);
        harness.Write(vertices, Triangle(-1f, -1f, 3f, -1f, -1f, 3f));
        var texture = RegisterWords.Texture(harness.MapBacked(0x10000, ReadWrite), GuestPixelFormat.Bits32Float, 1, 1,
            GuestImageType.Color2D);
        var clamp = (uint)SamplerClampMode.ClampBorder;
        uint[] sampler = [clamp | clamp << 3 | clamp << 6, 0xFFF000, 0, (uint)SamplerBorderColor.OpaqueBlack << 30];
        uint[] userData = [.. texture, .. sampler, .. sampler];
        var program = Program(MoveVector(0, 0, 0xC0000000), MoveVector(8, 1, 0xC0000000),
            Image(16, "ImageSampleLz", 0, 8, dmask: 1), Vop1(24, "VMovB32", 6, Gen5Operand.Vector(4)),
            Image(28, "ImageSampleLz", 0, 12, dmask: 1), MoveVector(36, 7, 0x3F800000), MoveVector(44, 8, 0),
            new Gen5ShaderInstruction(52, Gen5ShaderEncoding.Exp, "Exp", [],
                [Gen5Operand.Vector(6), Gen5Operand.Vector(4), Gen5Operand.Vector(8), Gen5Operand.Vector(7)],
                [], new Gen5ExportControl(0, 15, false, true, true)), EndProgram(60));
        var plan = ShaderResourcePlan.Extract(program, ShaderStage.Pixel, Hash, 0, 16,
            stableImageLimits: new(16, 16, 16, 16, 64));
        var snapshot = new ResourceSnapshot();
        var original = new ResourceSpecialization();
        Assert.True(ResourceMaterializer.Materialize(plan, Inputs(userData), ref snapshot, ref original));
        var resources = ResourceMaterializer.ApplyTo(plan, original);
        var layout = BindingLayout.Allocate(resources.Info, BindingLayout.CollectUserDataRegisters(program, 0, 16), false, false, false);
        Assert.Equal(2, layout.Find(DescriptorBindingKind.Samplers)!.Resources.Count);
        var request = new ShaderCompileRequest(plan, resources, layout) { PixelOutputs = [new(0, 0, Gen5PixelOutputKind.Float)] };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        var pixel = new ShaderProgramInfo { Stage = ShaderStageKind.Pixel, Hash = 2, Resources = resources, Bindings = layout,
            UserDataCount = 16, Images = [new(SharpEmu.Libs.Gpu.Rendering.ImageResourceClass.Sampled, false)], SamplerCount = 2 };
        var provider = new FixedProgramProvider((IShaderPipelineHost)presenter.Instance, vertices,
            interpolationShader: shader.Spirv, vertexShader: CreatePositionVertexShader());
        var executor = new RenderExecutor(presenter.RenderHost, provider);
        foreach (var white in new[] { false, true })
        {
            userData[15] = (uint)(white ? SamplerBorderColor.OpaqueWhite : SamplerBorderColor.OpaqueBlack) << 30;
            var current = new ResourceSnapshot();
            var specialization = new ResourceSpecialization();
            Assert.True(ResourceMaterializer.Materialize(plan, Inputs(userData), ref current, ref specialization));
            Assert.Equal(original, specialization);
            provider.FragmentResources = new(pixel, current);
            presenter.Run(() => executor.DrawAuto(1, Banks(target), Draw()));
            presenter.Run(() => presenter.InvokeMethod("FlushBatchedGuestCommands"));
            harness.Finish();
            var color = Pixel(harness.ReadImageBytes(TargetImage(presenter, target)), Size / 2, Size / 2);
            Assert.Equal(white ? 0xFF00FF00u : 0xFF000000u, color);
        }
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 128)]
    public void ArrayImageLodUsesTheSpatialDerivatives(bool varySlice, int expectedRed)
    {
        if (!Ready()) return;
        using var presenter = new PresenterUnderTest(_vulkan);
        presenter.LoadRenderingCommands();
        var harness = presenter.Harness;
        var target = RegisterWords.Color(harness.MapBacked(0x10000, ReadWrite), Size, Size);
        var vertices = harness.MapBacked(0x10000, ReadWrite);
        harness.Write(vertices, Triangle(-1f, -1f, 3f, -1f, -1f, 3f));
        var texture = RegisterWords.Texture(harness.MapBacked(0x10000, ReadWrite), GuestPixelFormat.Bits32Float,
            4, 4, GuestImageType.Color2DArray, lastLevel: 2, maxMip: 2, layers: 2);
        var code = new List<Gen5ShaderInstruction>();
        uint pc = 0;
        for (uint i = 0; i < 8; i++, pc += 8) code.Add(MoveScalar(pc, 8 + i, texture[i]));
        uint[] sampler = [0, 0xFFF000, (uint)SamplerMipFilter.Point << 26, 0];
        for (uint i = 0; i < 4; i++, pc += 8) code.Add(MoveScalar(pc, 16 + i, sampler[i]));
        // The pixel's x position arrives in v0. Move it to the slice or leave it as u.
        code.Add(Vop1(pc, "VMovB32", 2, Gen5Operand.Vector(0))); pc += 4;
        code.Add(MoveVector(pc, varySlice ? 0u : 2u, 0)); pc += 8;
        code.Add(MoveVector(pc, 1, 0)); pc += 8;
        code.Add(Image(pc, "ImageGetLod", 8, 16, dimension: 5, dmask: 1)); pc += 8;
        code.Add(MoveVector(pc, 5, 0x3E800000)); pc += 8;
        code.Add(Vop2(pc, "VMulF32", 4, Gen5Operand.Vector(4), Gen5Operand.Vector(5))); pc += 4;
        code.Add(MoveVector(pc, 6, 0x3F800000)); pc += 8;
        code.Add(new(pc, Gen5ShaderEncoding.Exp, "Exp", [],
            [Gen5Operand.Vector(4), Gen5Operand.Vector(4), Gen5Operand.Vector(4), Gen5Operand.Vector(6)],
            [], new Gen5ExportControl(0, 15, false, true, true))); pc += 8;
        code.Add(EndProgram(pc));

        var program = Program([.. code]);
        var plan = ShaderResourcePlan.Extract(program, ShaderStage.Pixel, Hash, 0, 0);
        var snapshot = new ResourceSnapshot();
        var spec = new ResourceSpecialization();
        Assert.True(ResourceMaterializer.Materialize(plan, Inputs([]), ref snapshot, ref spec));
        var resources = ResourceMaterializer.ApplyTo(plan, spec);
        var layout = BindingLayout.Allocate(resources.Info, [], false, false, false);
        var request = new ShaderCompileRequest(plan, resources, layout)
        {
            PixelOutputs = [new(0, 0, Gen5PixelOutputKind.Float)],
            PixelInputEnable = 1u << 8, PixelInputAddress = 1u << 8,
        };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        var pixel = new ShaderProgramInfo { Stage = ShaderStageKind.Pixel, Hash = 2, Resources = resources, Bindings = layout,
            Images = [new(SharpEmu.Libs.Gpu.Rendering.ImageResourceClass.Sampled, false)], SamplerCount = 1 };
        var provider = new FixedProgramProvider((IShaderPipelineHost)presenter.Instance, vertices, interpolationShader: shader.Spirv)
        {
            FragmentResources = new(pixel, snapshot),
        };
        var executor = new RenderExecutor(presenter.RenderHost, provider);
        presenter.Run(() => executor.DrawAuto(1, Banks(target), Draw()));
        presenter.Run(() => presenter.InvokeMethod("FlushBatchedGuestCommands"));
        harness.Finish();
        var color = Pixel(harness.ReadImageBytes(TargetImage(presenter, target)), Size / 2, Size / 2);
        Assert.InRange((int)(color & 255), Math.Max(0, expectedRed - 1), expectedRed + 1);
        Assert.Equal(255u, color >> 24);
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PackedLightingExportPreservesTheExecutedRegisterPath(bool skipPack)
    {
        if (!Ready()) return;
        using var presenter = new PresenterUnderTest(_vulkan);
        presenter.LoadRenderingCommands();
        var harness = presenter.Harness;
        var vertices = harness.MapBacked(0x10000, ReadWrite);
        harness.Write(vertices, Triangle(-1f, -1f, 3f, -1f, -1f, 3f));
        var target = RegisterWords.Color(harness.MapBacked(0x10000, ReadWrite), Size, Size,
            layout: ChannelLayout.Bits10_10_10_2);
        var program = Program(
            Vop2(0, "VMulF32", 1, Operand(BitConverter.SingleToUInt32Bits(1f / Size)), Gen5Operand.Vector(0)),
            Vop1(8, "VLogF32", 2, Gen5Operand.Vector(1)),
            Vop1(12, "VExpF32", 3, Gen5Operand.Vector(2)),
            MoveVector(16, 7, 0x34003800), MoveVector(24, 8, 0x3C000000),
            Sopc(32, "SCmpEqU32", Operand(0), Operand(skipPack ? 0u : 1u)),
            Branch(36, "SCbranchScc1", 1),
            Vop2(40, "VCvtPkrtzF16F32", 7, Gen5Operand.Vector(3), Gen5Operand.Vector(3)),
            new Gen5ShaderInstruction(44, Gen5ShaderEncoding.Exp, "Exp", [],
                [Gen5Operand.Vector(7), Gen5Operand.Vector(8), Gen5Operand.Vector(0), Gen5Operand.Vector(0)],
                [], new Gen5ExportControl(0, 15, true, true, true)), EndProgram(52));
        var (plan, resources, layout) = Prepare(program, ShaderStage.Pixel);
        var request = new ShaderCompileRequest(plan, resources, layout)
        {
            PixelInputEnable = 1u << 8, PixelInputAddress = 1u << 8,
            PixelOutputs = [new(0, 0, Gen5PixelOutputKind.Float) { ExportFormat = Gen5PixelExportFormat.Float16 }],
        };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        var provider = new FixedProgramProvider((IShaderPipelineHost)presenter.Instance, vertices,
            interpolationShader: shader.Spirv, vertexShader: CreatePositionVertexShader());
        var executor = new RenderExecutor(presenter.RenderHost, provider);
        presenter.Run(() => executor.DrawAuto(1, Banks(target), Draw()));
        presenter.Run(() => presenter.InvokeMethod("FlushBatchedGuestCommands"));
        harness.Finish();
        var bytes = harness.ReadImageBytes(TargetImage(presenter, target));
        for (uint x = 0; x < Size; x++)
        {
            var word = Pixel(bytes, x, Size / 2);
            int red = skipPack ? 512 : (int)MathF.Round((x + 0.5f) * 1023f / Size);
            Assert.InRange((int)(word & 1023), red - 1, red + 1);
            int green = skipPack ? 256 : red;
            Assert.InRange((int)((word >> 10) & 1023), green - 1, green + 1);
            Assert.Equal(3u, word >> 30);
        }
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }

    // The pixel program writes the stencil reference only with VK_EXT_shader_stencil_export. Without it (on any device) the
    // program exports none, its module is created, and the pass replaces the stencil with the fixed reference.
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void FragmentStencilExportReplacesTheStencilAttachment(bool compressed, bool exportSupported)
    {
        if (!Ready() || (exportSupported && !_vulkan.SupportsStencilExport)) return;
        using var presenter = new PresenterUnderTest(_vulkan);
        presenter.SetField("_supportsShaderStencilExport", exportSupported);
        presenter.LoadRenderingCommands();
        var harness = presenter.Harness;
        var vertices = harness.MapBacked(0x10000, ReadWrite);
        harness.Write(vertices, Triangle(-1f, -1f, 3f, -1f, -1f, 3f));
        var target = RegisterWords.Color(harness.MapBacked(0x10000, ReadWrite), Size, Size);
        var depth = RegisterWords.Depth(harness.MapBacked(0x10000, ReadWrite), Size, Size,
            stencilBase: harness.MapBacked(0x10000, ReadWrite)) with { DepthControl = 0x701 };
        var banks = Banks(target);
        banks.Context.DepthTarget = depth;
        banks.Context.StencilControl.Pass = 3; // replace with the test reference
        banks.Context.StencilMask.WriteMask = 255;
        banks.Context.StencilMask.TestValue = 23;
        banks.Context.ShaderInterface.DepthShaderControl.StencilRefExportEnable = true;
        var program = Program(MoveVector(0, 0, 0x00A50000), MoveVector(8, 1, 0x35),
            new Gen5ShaderInstruction(16, Gen5ShaderEncoding.Exp, "Exp", [],
                [Gen5Operand.Vector(0), Gen5Operand.Vector(1), Gen5Operand.Vector(2), Gen5Operand.Vector(3)],
                [], new Gen5ExportControl(8, compressed ? 3u : 2u, compressed, true, true)), EndProgram(24));
        var (plan, resources, layout) = Prepare(program, ShaderStage.Pixel);
        var request = new ShaderCompileRequest(plan, resources, layout)
        {
            PixelStencilRefExportEnable = true,
            SupportsShaderStencilExport = ((IShaderPipelineHost)presenter.Instance).ShaderStencilExportSupported,
        };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        var provider = new FixedProgramProvider((IShaderPipelineHost)presenter.Instance, vertices, interpolationShader: shader.Spirv,
            vertexShader: CreatePositionVertexShader());
        var executor = new RenderExecutor(presenter.RenderHost, provider);
        presenter.Run(() => executor.DrawAuto(1, banks, Draw()));
        presenter.Run(() => presenter.InvokeMethod("FlushBatchedGuestCommands"));
        harness.Finish();
        var attachment = presenter.Run(() =>
        {
            var resolved = ImageRequestBuilders.DepthTarget(depth, _vulkan.DeviceInfo)!.Value.Request;
            return harness.Images.GetImage(harness.Images.FindImage(ref resolved));
        });
        var bytes = harness.ReadImageBytes(attachment, Silk.NET.Vulkan.ImageAspectFlags.StencilBit);
        Assert.Equal(exportSupported ? (compressed ? 0xA5 : 0x35) : 23, bytes[(Size / 2) * Size + Size / 2]);
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }

    // FRONT_FACE holds +1.0 for a front face and -1.0 for a back face, or all bits and zero with
    // SPI_BARYC_CNTL.FRONT_FACE_ALL_BITS. The pixel program stores the register unchanged to a 32-bit integer target; one draw
    // covers the left half with a triangle and the right half with its mirror image, which has the other winding.
    [Theory]
    [InlineData(false, 0x3F800000u, 0xBF800000u)]
    [InlineData(true, 0xFFFFFFFFu, 0u)]
    public void FrontFaceInput_ReadsTheBarycentricControlFormat(bool allBits, uint front, uint back)
    {
        if (!Ready()) return;
        using var presenter = new PresenterUnderTest(_vulkan);
        presenter.LoadRenderingCommands();
        var harness = presenter.Harness;
        var program = Program(
            new Gen5ShaderInstruction(0, Gen5ShaderEncoding.Exp, "Exp", [],
                [Gen5Operand.Vector(0), Gen5Operand.Vector(0), Gen5Operand.Vector(0), Gen5Operand.Vector(0)],
                [], new Gen5ExportControl(0, 15, false, true, true)), EndProgram(8));
        var (plan, resources, layout) = Prepare(program, ShaderStage.Pixel);
        var request = new ShaderCompileRequest(plan, resources, layout)
        {
            PixelInputEnable = 1u << 12, PixelInputAddress = 1u << 12, PixelFrontFaceAllBits = allBits,
            PixelOutputs = [new(0, 0, Gen5PixelOutputKind.Uint)],
        };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        var target = RegisterWords.Color(harness.MapBacked(0x10000, ReadWrite), Size, Size,
            layout: ChannelLayout.Bits32, type: ChannelType.UInt);
        var vertices = harness.MapBacked(0x10000, ReadWrite);
        harness.Write(vertices, [.. Triangle(-1f, -1f, 0f, -1f, -1f, 3f), .. Triangle(1f, -1f, 0f, -1f, 1f, 3f)]);
        var provider = new FixedProgramProvider((IShaderPipelineHost)presenter.Instance, vertices,
            interpolationShader: shader.Spirv, vertexCount: 2 * VertexCount, vertexShader: CreatePositionVertexShader());
        var executor = new RenderExecutor(presenter.RenderHost, provider);
        presenter.Run(() => executor.DrawAuto(1, Banks(target), new DrawAutoArguments(0, 0, 2 * VertexCount, 1, 0, 0, DrawOffsetSource.Packet)));
        presenter.Run(() => presenter.InvokeMethod("FlushBatchedGuestCommands"));
        harness.Finish();
        var bytes = harness.ReadImageBytes(TargetImage(presenter, target));
        var left = Pixel(bytes, Size / 4, Size / 2);
        var right = Pixel(bytes, Size * 3 / 4, Size / 2);
        Assert.Equal(new[] { front, back }.Order(), new[] { left, right }.Order());
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }

    [Fact]
    public void FragmentLayer_RejectsMissingDeviceFeatureBeforeModuleCreation()
    {
        if (!Ready()) return;
        var (plan, resources, layout) = Prepare(Program(EndProgram(0)), ShaderStage.Pixel);
        var request = new ShaderCompileRequest(plan, resources, layout)
        {
            PixelInputAddress = 1u << 13,
            PixelInputEnable = 1u << 13,
        };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var compiled, out var compilationError), compilationError);
        using var presenter = new PresenterUnderTest(_vulkan);
        presenter.SetField("_supportsShaderLayer", false);
        presenter.Run(() =>
        {
            var error = Assert.Throws<NotSupportedException>(() =>
                ((IShaderPipelineHost)presenter.Instance).CreateShaderModule(
                    new VulkanCompiledGuestShader(compiled.Spirv), ShaderStage.Pixel, 1, 1));
            Assert.Contains("shaderOutputLayer", error.Message);
        });
        presenter.Harness.Shutdown();
    }

    [Theory]
    [InlineData(0u, true, 191)]
    [InlineData(1u, true, 64)]
    [InlineData(2u, true, 64)]
    [InlineData(0u, false, 128)]
    [InlineData(1u, false, 0)]
    [InlineData(2u, false, 64)]
    public void InterpolationParameter_DrawReadsSelectedVertex(uint selector, bool custom, int expected)
    {
        VerifyInterpolationDraw(selector, custom, interpolate: false, expected);
    }

    [Theory]
    [InlineData(false, 64)]
    [InlineData(true, 159)]
    public void FirstInterpolationPhaseRetainsItsPartialValue(bool paired, int expected)
    {
        // The first two vertices have the same varying; P1 alone returns 0.25 everywhere.
        var words = new List<uint> { 0xC8080000 }; // P1 v2, v0, attr0.x
        if (paired)
        {
            words.AddRange([0x7E060302, 0xC8090001, 0x06040503]); // save P1; P2; add the saved P1
        }
        words.AddRange([0x7E0A02F2, 0xF800180F, 0x05020202, 0xBF810000]);
        var program = SharpEmu.ShaderCompiler.Tests.DecodeHarness.Decode([.. words]);
        var (plan, resources, layout) = Prepare(program, ShaderStage.Pixel);
        var request = new ShaderCompileRequest(plan, resources, layout)
        {
            PixelInputAddress = 2, PixelInputEnable = 2, PixelInputCntl = [0],
            PixelOutputs = [new(0, 0, Gen5PixelOutputKind.Float)],
        };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        VerifyFragmentDraw(shader.Spirv, expected, CreatePositionVertexShader(interpolationOutput: true, varyY: true));
    }

    [Fact]
    public void InterpolationPhases_DrawUsesBarycentricRegisters()
    {
        VerifyInterpolationDraw(2, false, interpolate: true, expected: 96);
    }

    // The f16 forms read the half of each vertex's parameter dword that attr_word selects. The vertex
    // program packs (0.375 + x / 8, 0.875 - x / 8) into one dword, so in the middle of the target the low
    // half interpolates to 0.375 and the high half to 0.875. A high half or FP16_INTERP_MODE packs the
    // location: the vertex program then exports it as a uvec4, as the production packed mask has the
    // pipeline cache compile it, and both stages must agree on that type.
    [Theory]
    [InlineData(false, false, 96)]
    [InlineData(true, false, 223)]
    [InlineData(false, true, 64)]
    [InlineData(true, true, 255)]
    [InlineData(false, true, 64, false)]
    [InlineData(true, true, 255, false)]
    [InlineData(false, false, 96, true, true)]
    [InlineData(false, true, 64, true, true)]
    [InlineData(false, true, 64, false, true)]
    public void HalfInterpolationPhases_DrawReadTheSelectedHalfOfEachVertex(bool high, bool flat, int expected, bool perVertex = true,
        bool fp16Mode = false)
    {
        var (fragment, packed) = CompileHalfInterpolationFragment(high, flat, perVertex, fp16Mode);
        Assert.Equal(high || fp16Mode, packed);
        VerifyFragmentDraw(fragment, expected, CreatePackedHalfVertexShader(packed), requiresBarycentrics: perVertex);
    }

    // The halves of an unflagged dword keep f32 vertex deltas. The low half is -65504 at the first vertex
    // and 63488 at the others: both deltas, 128992, are past the f16 range, yet in the middle of the target
    // the value is -0.25, which draws black. Narrowed to f16 the deltas would be infinite and the pixel white.
    [Fact]
    public void UnflaggedHalfInterpolationKeepsF32VertexDeltas()
    {
        var (fragment, packed) = CompileHalfInterpolationFragment(high: false, flat: false, perVertex: true);
        Assert.False(packed);
        VerifyFragmentDraw(fragment, 0, CreatePackedHalfVertexShader(packed, wideDeltas: true));
    }

    // A flat slot's P1LV is its P0 addend, 0.5 here, also for an infinite weight, which times the zero
    // delta would make the result NaN (a black pixel).
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FlatHalfInterpolationKeepsItsAddendForAnInfiniteWeight(bool perVertex)
    {
        var attribute = new Gen5InterpolationControl(0, 0);
        var (plan, resources, layout) = Prepare(Program(
            MoveVector(0, 0, 0x7F80_0000),
            MoveVector(8, 7, 0x3800),
            new Gen5ShaderInstruction(16, Gen5ShaderEncoding.Vop3, "VInterpP1lvF16", [0u, 0u],
                [Gen5Operand.Vector(0), Gen5Operand.Vector(7)], [Gen5Operand.Vector(4)], attribute),
            MoveVector(24, 5, 0x3F80_0000),
            new Gen5ShaderInstruction(32, Gen5ShaderEncoding.Exp, "Exp", [],
                [Gen5Operand.Vector(4), Gen5Operand.Vector(4), Gen5Operand.Vector(4), Gen5Operand.Vector(5)],
                [], new Gen5ExportControl(0, 15, false, true, true)),
            EndProgram(40)), ShaderStage.Pixel, userDataCount: 0);
        var request = new ShaderCompileRequest(plan, resources, layout)
        {
            PixelInputAddress = 2,
            PixelInputEnable = 2,
            PixelInputCntl = [0x400u],
            SupportsPerVertexPixelInputs = perVertex,
            PixelOutputs = [new Gen5PixelOutputBinding(0, 0, Gen5PixelOutputKind.Float)],
            EnableGraphicsSubgroupOperations = false,
        };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        VerifyFragmentDraw(shader.Spirv, 128, CreatePackedHalfVertexShader(packed: false), requiresBarycentrics: perVertex);
    }

    // A flat slot at a packed location without per-vertex inputs reads the provoking vertex's dword, whose halves are 0.25
    // and 1.0, from a flat uvec4. Its vertex deltas are zero: P10 and P20 read zero, P1 gives P0, and P2 keeps the value it
    // adds to, which holds 0.5 in its low half here. The low half of the result is drawn.
    [Theory]
    [InlineData("VInterpMovF32", 0u, 0)]
    [InlineData("VInterpMovF32", 1u, 0)]
    [InlineData("VInterpMovF32", 2u, 64)]
    [InlineData("VInterpP1F32", 0u, 64)]
    [InlineData("VInterpP2F32", 1u, 128)]
    public void PackedFlatSlotWithoutPerVertexInputsReadsEachSelector(string opcode, uint source, int expected)
    {
        var attribute = new Gen5InterpolationControl(0, 0);
        var program = Program(
            new Gen5ShaderInstruction(0, Gen5ShaderEncoding.Vop3, "VInterpP1llF16", [0u, 0u],
                [Gen5Operand.Vector(0)], [Gen5Operand.Vector(6)], attribute),
            MoveVector(8, 4, 0x3800_3800),
            new Gen5ShaderInstruction(16, Gen5ShaderEncoding.Vintrp, opcode, [source],
                [Gen5Operand.Vector(source)], [Gen5Operand.Vector(4)], attribute),
            Vop1(20, "VCvtF32F16", 4, Gen5Operand.Vector(4)),
            MoveVector(24, 5, 0x3F800000),
            new Gen5ShaderInstruction(32, Gen5ShaderEncoding.Exp, "Exp", [],
                [Gen5Operand.Vector(4), Gen5Operand.Vector(4), Gen5Operand.Vector(4), Gen5Operand.Vector(5)],
                [], new Gen5ExportControl(0, 15, false, true, true)),
            EndProgram(40));
        var (plan, resources, layout) = Prepare(program, ShaderStage.Pixel, userDataCount: 0);
        uint[] controls = [0x400u | (1u << 19)];
        var request = new ShaderCompileRequest(plan, resources, layout)
        {
            PixelInputAddress = 2,
            PixelInputEnable = 2,
            PixelInputCntl = controls,
            SupportsPerVertexPixelInputs = false,
            PixelOutputs = [new Gen5PixelOutputBinding(0, 0, Gen5PixelOutputKind.Float)],
            EnableGraphicsSubgroupOperations = false,
        };
        Assert.Equal(1u, Gen5PixelInputMapping.PackedLocations(program, controls));
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        VerifyFragmentDraw(shader.Spirv, expected, CreatePackedHalfVertexShader(packed: true), requiresBarycentrics: false);
    }

    // Slot 0 (FP16_INTERP_MODE) and slot 1 (unflagged) share location 0, which slot 0's f16 read packs. Each slot's own
    // mode decides its deltas: the low half is -65504 at the first vertex and 63488 at the others, so slot 1 keeps f32
    // deltas and draws -0.25 (black) in the middle of the target, while slot 0's f16 deltas are infinite (white).
    [Theory]
    [InlineData(1u, 0)]
    [InlineData(0u, 255)]
    public void SlotsSharingAPackedLocationKeepTheirOwnDeltaMode(uint consumer, int expected)
    {
        var program = Program(
            new Gen5ShaderInstruction(0, Gen5ShaderEncoding.Vop3, "VInterpP1llF16", [0u, 0u],
                [Gen5Operand.Vector(0)], [Gen5Operand.Vector(6)], new Gen5InterpolationControl(1 - consumer, 0)),
            new Gen5ShaderInstruction(8, Gen5ShaderEncoding.Vop3, "VInterpP1llF16", [0u, 0u],
                [Gen5Operand.Vector(0)], [Gen5Operand.Vector(4)], new Gen5InterpolationControl(consumer, 0)),
            new Gen5ShaderInstruction(16, Gen5ShaderEncoding.Vop3, "VInterpP2F16", [0u, 0u],
                [Gen5Operand.Vector(1), Gen5Operand.Vector(4)], [Gen5Operand.Vector(4)], new Gen5InterpolationControl(consumer, 0)),
            Vop1(24, "VCvtF32F16", 4, Gen5Operand.Vector(4)),
            MoveVector(28, 5, 0x3F800000),
            new Gen5ShaderInstruction(36, Gen5ShaderEncoding.Exp, "Exp", [],
                [Gen5Operand.Vector(4), Gen5Operand.Vector(4), Gen5Operand.Vector(4), Gen5Operand.Vector(5)],
                [], new Gen5ExportControl(0, 15, false, true, true)),
            EndProgram(44));
        var (plan, resources, layout) = Prepare(program, ShaderStage.Pixel, userDataCount: 0);
        uint[] controls = [1u << 19, 0];
        var request = new ShaderCompileRequest(plan, resources, layout)
        {
            PixelInputAddress = 2,
            PixelInputEnable = 2,
            PixelInputCntl = controls,
            SupportsPerVertexPixelInputs = true,
            PixelOutputs = [new Gen5PixelOutputBinding(0, 0, Gen5PixelOutputKind.Float)],
            EnableGraphicsSubgroupOperations = false,
        };
        Assert.Equal(1u, Gen5PixelInputMapping.PackedLocations(program, controls));
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        VerifyFragmentDraw(shader.Spirv, expected, CreatePackedHalfVertexShader(packed: true, wideDeltas: true));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void RectangleList_PreservesInterpolationAndProvokingVertexOutsideTheInputTriangle(bool flat, bool geometryFallback = false)
    {
        if (!Ready()) return;
        if (!_vulkan.SupportsFillRectangle || !_vulkan.SupportsFragmentShaderBarycentric)
        {
            Assert.False(GatePrerequisites.DeviceRequired, "The required device lacks rectangle fill or fragment barycentrics.");
            return;
        }

        using var presenter = new PresenterUnderTest(_vulkan);
        if (geometryFallback)
        {
            _vulkan.Vk.GetPhysicalDeviceFeatures(_vulkan.Physical, out var features);
            Assert.True(features.GeometryShader);
            presenter.SetField("_supportsFillRectangle", false);
            presenter.SetField("_supportsRectangleGeometry", true);
        }
        presenter.LoadRenderingCommands();
        var harness = presenter.Harness;
        var target = harness.MapBacked(0x10000, ReadWrite);
        var vertices = harness.MapBacked(0x10000, ReadWrite);
        var words = RegisterWords.Color(target, Size, Size);
        harness.Write(vertices, Triangle(-1, -1, 1, -1, -1, 1));
        var provider = new FixedProgramProvider((IShaderPipelineHost)presenter.Instance, vertices,
            interpolationShader: CompileInterpolationFragment(2, flat, !flat));
        var banks = Banks(words);
        banks.UserConfig.PrimitiveType = 7;
        banks.Context.ShaderInterface.GeometryOutputPrimitiveType = 3;
        var executor = new RenderExecutor(presenter.RenderHost, provider);
        presenter.Run(() => executor.DrawAuto(1, banks, Draw()));
        presenter.Run(() => presenter.InvokeMethod("FlushBatchedGuestCommands"));
        harness.Finish();
        var pixels = harness.ReadImageBytes(TargetImage(presenter, words));
        // This corner lies outside the input triangle. The smooth value continues its
        // plane across the rectangle; flat input still comes from original vertex zero.
        var actual = Pixel(pixels, Size - 2, Size - 2);
        var expected = flat ? 64 : 126;
        Assert.InRange((int)(actual & 255), expected - 1, expected + 1);
        Assert.Equal(255u, actual >> 24);
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }

    [Fact]
    public void InterpolationShader_RejectsMissingDeviceFeatureBeforeModuleCreation()
    {
        if (!Ready()) return;
        using var presenter = new PresenterUnderTest(_vulkan);
        presenter.SetField("_supportsFragmentShaderBarycentric", false);
        var shader = new VulkanCompiledGuestShader(CompileInterpolationFragment(2, true, false));
        presenter.Run(() =>
        {
            var error = Assert.Throws<NotSupportedException>(() =>
                ((IShaderPipelineHost)presenter.Instance).CreateShaderModule(shader, ShaderStage.Pixel, 1, 1));
            Assert.Contains("fragmentShaderBarycentric", error.Message);
        });
        presenter.Harness.Shutdown();
    }

    private void VerifyInterpolationDraw(uint selector, bool custom, bool interpolate, int expected) =>
        VerifyFragmentDraw(CompileInterpolationFragment(selector, custom, interpolate), expected);

    [Theory]
    [InlineData(0u, 64)]
    [InlineData(1u, 191)]
    public void FragmentRelativeReadSelectsTheColorRegister(uint offset, int expected)
    {
        var program = Program(
            MoveVector(0, 3, offset),
            MoveVector(8, 4, 0x3E800000),
            MoveVector(16, 5, 0x3F400000),
            MoveVector(24, 6, 0x3F800000),
            new Gen5ShaderInstruction(32, Gen5ShaderEncoding.Vop1, "VReadfirstlaneB32", [0u],
                [Gen5Operand.Vector(3)], [Gen5Operand.Scalar(124)], null),
            Vop1(36, "VMovrelsB32", 7, Gen5Operand.Vector(4)),
            new Gen5ShaderInstruction(40, Gen5ShaderEncoding.Exp, "Exp", [],
                [Gen5Operand.Vector(7), Gen5Operand.Vector(7), Gen5Operand.Vector(7), Gen5Operand.Vector(6)],
                [], new Gen5ExportControl(0, 15, false, true, true)),
            EndProgram(48));
        var (plan, resources, layout) = Prepare(program, ShaderStage.Pixel, userDataCount: 0);
        var request = new ShaderCompileRequest(plan, resources, layout)
        {
            PixelOutputs = [new Gen5PixelOutputBinding(0, 0, Gen5PixelOutputKind.Float)],
        };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        VerifyFragmentDraw(shader.Spirv, expected, requiresBarycentrics: false);
    }

    private void VerifyFragmentDraw(byte[] fragment, int expected, byte[]? vertexShader = null, bool requiresBarycentrics = true)
    {
        if (!Ready()) return;
        if (requiresBarycentrics && !_vulkan.SupportsFragmentShaderBarycentric)
        {
            Assert.False(GatePrerequisites.DeviceRequired, "The required device lacks fragmentShaderBarycentric.");
            Console.Error.WriteLine("[TEST][SKIP] The device lacks fragmentShaderBarycentric.");
            return;
        }

        using var presenter = new PresenterUnderTest(_vulkan);
        presenter.LoadRenderingCommands();
        var harness = presenter.Harness;
        var target = harness.MapBacked(0x10000, ReadWrite);
        var vertices = harness.MapBacked(0x10000, ReadWrite);
        var words = RegisterWords.Color(target, Size, Size);
        harness.Write(vertices, Triangle(-1f, -1f, 3f, -1f, -1f, 3f));
        var provider = new FixedProgramProvider((IShaderPipelineHost)presenter.Instance, vertices,
            interpolationShader: fragment, vertexShader: vertexShader);
        var executor = new RenderExecutor(presenter.RenderHost, provider);
        presenter.Run(() => executor.DrawAuto(1, Banks(words), Draw()));
        presenter.Run(() => presenter.InvokeMethod("FlushBatchedGuestCommands"));
        harness.Finish();
        var pixels = harness.ReadImageBytes(TargetImage(presenter, words));
        var actual = Pixel(pixels, Size / 2, Size / 2);
        Assert.InRange((int)(actual & 255), Math.Max(0, expected - 1), expected + 1);
        Assert.Equal(255u, actual >> 24);
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }

    private static byte[] CompileInterpolationFragment(uint selector, bool custom, bool interpolate)
    {
        var instructions = new List<Gen5ShaderInstruction>();
        void Parameter(string opcode, uint source) => instructions.Add(new Gen5ShaderInstruction(
            (uint)instructions.Count * 4, Gen5ShaderEncoding.Vintrp, opcode, [source],
            [Gen5Operand.Vector(source)], [Gen5Operand.Vector(4)], new Gen5InterpolationControl(0, 0)));
        Parameter("VInterpMovF32", selector);
        if (interpolate)
        {
            Parameter("VInterpP1F32", 0);
            Parameter("VInterpP2F32", 1);
        }
        instructions.Add(MoveVector((uint)instructions.Count * 4, 5, 0x3F800000));
        instructions.Add(new Gen5ShaderInstruction((uint)instructions.Count * 4, Gen5ShaderEncoding.Exp,
            "Exp", [], [Gen5Operand.Vector(4), Gen5Operand.Vector(4), Gen5Operand.Vector(4), Gen5Operand.Vector(5)],
            [], new Gen5ExportControl(0, 15, false, true, true)));
        instructions.Add(EndProgram((uint)instructions.Count * 4));
        var (plan, resources, layout) = Prepare(Program([.. instructions]), ShaderStage.Pixel, userDataCount: 0);
        var request = new ShaderCompileRequest(plan, resources, layout)
        {
            PixelInputAddress = 2,
            PixelInputEnable = 2,
            PixelInputCntl = [custom ? 0x400u : 0u],
            PixelCustomInterpolationMask = custom ? 1u : 0u,
            PixelOutputs = [new Gen5PixelOutputBinding(0, 0, Gen5PixelOutputKind.Float)],
            EnableGraphicsSubgroupOperations = false,
        };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        return shader.Spirv;
    }

    // v4 = P10 * I + P0 and then P20 * J + v4 on the selected half of attribute 0's x dword, widened to f32
    // and written to the red, green and blue channels. Packed: whether location 0 is packed, which decides the vertex
    // program's export type (Gen5PixelInputMapping.PackedLocations).
    private static (byte[] Spirv, bool Packed) CompileHalfInterpolationFragment(bool high, bool flat, bool perVertex, bool fp16Mode = false)
    {
        var attribute = new Gen5InterpolationControl(0, 0, HighAttribute: high);
        var program = Program(
            new Gen5ShaderInstruction(0, Gen5ShaderEncoding.Vop3, "VInterpP1llF16", [0u, 0u],
                [Gen5Operand.Vector(0)], [Gen5Operand.Vector(4)], attribute),
            new Gen5ShaderInstruction(8, Gen5ShaderEncoding.Vop3, "VInterpP2F16", [0u, 0u],
                [Gen5Operand.Vector(1), Gen5Operand.Vector(4)], [Gen5Operand.Vector(4)], attribute),
            Vop1(16, "VCvtF32F16", 4, Gen5Operand.Vector(4)),
            MoveVector(20, 5, 0x3F800000),
            new Gen5ShaderInstruction(28, Gen5ShaderEncoding.Exp, "Exp", [],
                [Gen5Operand.Vector(4), Gen5Operand.Vector(4), Gen5Operand.Vector(4), Gen5Operand.Vector(5)],
                [], new Gen5ExportControl(0, 15, false, true, true)),
            EndProgram(36));
        var (plan, resources, layout) = Prepare(program, ShaderStage.Pixel, userDataCount: 0);
        uint[] controls = [(flat ? 0x400u : 0u) | (fp16Mode ? 1u << 19 : 0u)];
        var request = new ShaderCompileRequest(plan, resources, layout)
        {
            PixelInputAddress = 2,
            PixelInputEnable = 2,
            PixelInputCntl = controls,
            SupportsPerVertexPixelInputs = perVertex,
            PixelOutputs = [new Gen5PixelOutputBinding(0, 0, Gen5PixelOutputKind.Float)],
            EnableGraphicsSubgroupOperations = false,
        };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        return (shader.Spirv, (Gen5PixelInputMapping.PackedLocations(program, controls) & 1u) != 0);
    }

    // position = (input.xy, 0, 1); parameter 0 x = packHalf2x16(0.375 + x / 8, 0.875 - x / 8), or with wideDeltas
    // packHalf2x16(-1008 + 32248 * (x + y), 0): -65504 at the first vertex and 63488 at the others. A packed location
    // is exported as a uvec4 of the dwords, as the vertex program compiled for a packed mask does; otherwise as a vec4.
    private static byte[] CreatePackedHalfVertexShader(bool packed, bool wideDeltas = false)
    {
        var module = new SpirvModuleBuilder();
        module.AddCapability(SpirvCapability.Shader);
        var glsl = module.ImportExtInst("GLSL.std.450");
        var voidType = module.TypeVoid();
        var floatType = module.TypeFloat(32);
        var uintType = module.TypeInt(32, false);
        var vec2Type = module.TypeVector(floatType, 2);
        var vec4Type = module.TypeVector(floatType, 4);
        var uvec4Type = module.TypeVector(uintType, 4);
        var outputPointer = module.TypePointer(SpirvStorageClass.Output, vec4Type);
        var input = module.AddGlobalVariable(module.TypePointer(SpirvStorageClass.Input, vec2Type), SpirvStorageClass.Input);
        module.AddDecoration(input, SpirvDecoration.Location, 0);
        var position = module.AddGlobalVariable(outputPointer, SpirvStorageClass.Output);
        module.AddDecoration(position, SpirvDecoration.BuiltIn, (uint)SpirvBuiltIn.Position);
        var parameter = module.AddGlobalVariable(
            packed ? module.TypePointer(SpirvStorageClass.Output, uvec4Type) : outputPointer, SpirvStorageClass.Output);
        module.AddDecoration(parameter, SpirvDecoration.Location, 0);
        var main = module.BeginFunction(voidType, module.TypeFunction(voidType));
        module.AddLabel();
        var value = module.AddInstruction(SpirvOp.Load, vec2Type, input);
        var x = module.AddInstruction(SpirvOp.CompositeExtract, floatType, value, 0);
        var y = module.AddInstruction(SpirvOp.CompositeExtract, floatType, value, 1);
        var zero = module.ConstantFloat(floatType, 0f);
        var one = module.ConstantFloat(floatType, 1f);
        module.AddStatement(SpirvOp.Store, position, module.AddInstruction(SpirvOp.CompositeConstruct, vec4Type, x, y, zero, one));
        uint low, high;
        if (wideDeltas)
        {
            var sum = module.AddInstruction(SpirvOp.FAdd, floatType, x, y);
            low = module.AddInstruction(SpirvOp.FAdd, floatType, module.ConstantFloat(floatType, -1008f),
                module.AddInstruction(SpirvOp.FMul, floatType, sum, module.ConstantFloat(floatType, 32248f)));
            high = zero;
        }
        else
        {
            var eighth = module.AddInstruction(SpirvOp.FMul, floatType, x, module.ConstantFloat(floatType, 0.125f));
            low = module.AddInstruction(SpirvOp.FAdd, floatType, module.ConstantFloat(floatType, 0.375f), eighth);
            high = module.AddInstruction(SpirvOp.FSub, floatType, module.ConstantFloat(floatType, 0.875f), eighth);
        }
        var halves = module.AddInstruction(SpirvOp.ExtInst, uintType, glsl, 58u,
            module.AddInstruction(SpirvOp.CompositeConstruct, vec2Type, low, high));
        if (packed)
        {
            var none = module.Constant(uintType, 0);
            module.AddStatement(SpirvOp.Store, parameter, module.AddInstruction(SpirvOp.CompositeConstruct, uvec4Type, halves, none, none, none));
        }
        else
        {
            var word = module.AddInstruction(SpirvOp.Bitcast, floatType, halves);
            module.AddStatement(SpirvOp.Store, parameter, module.AddInstruction(SpirvOp.CompositeConstruct, vec4Type, word, zero, zero, one));
        }
        module.AddStatement(SpirvOp.Return);
        module.EndFunction();
        module.AddEntryPoint(SpirvExecutionModel.Vertex, main, "main", [input, position, parameter]);
        return module.Build();
    }
}
