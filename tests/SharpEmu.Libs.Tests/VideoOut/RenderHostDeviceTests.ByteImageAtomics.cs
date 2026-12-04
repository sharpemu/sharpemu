// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Images;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Gpu.Vulkan;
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
    public void PixelPrepassAccumulatesCoveredFragmentsIntoQuarterResolutionBytes()
    {
        if (!Ready()) return;
        using var fatal = new FatalScope();
        using var presenter = new PresenterUnderTest(_vulkan);
        presenter.LoadRenderingCommands();
        var harness = presenter.Harness;
        var vertices = harness.MapBacked(0x10000, ReadWrite);
        harness.Write(vertices, Triangle(-1f, -1f, 1f, -1f, -1f, 1f));
        var target = RegisterWords.Color(harness.MapBacked(0x10000, ReadWrite), Size, Size);
        var map = RegisterWords.Texture(harness.MapBacked(0x10000, ReadWrite), GuestPixelFormat.Bits8UInt, Size / 4, Size / 4);

        // Four horizontal pixels share a byte. A fragment ORs its bit and exports white when it is covered.
        var program = Program(
            Vop1(0, "VCvtU32F32", 0, Gen5Operand.Vector(0)), Vop1(4, "VCvtU32F32", 1, Gen5Operand.Vector(1)),
            Vop2(8, "VAndB32", 3, Operand(3), Gen5Operand.Vector(0)),
            Vop2(12, "VLshlrevB32", 4, Gen5Operand.Vector(3), Operand(1)),
            Vop2(16, "VLshrrevB32", 0, Operand(2), Gen5Operand.Vector(0)),
            Vop2(20, "VLshrrevB32", 1, Operand(2), Gen5Operand.Vector(1)),
            Image(24, "ImageAtomicOr", 0, dmask: 1), MoveVector(32, 5, 0x3F800000),
            new Gen5ShaderInstruction(40, Gen5ShaderEncoding.Exp, "Exp", [],
                Enumerable.Repeat(Gen5Operand.Vector(5), 4).ToArray(), [], new Gen5ExportControl(0, 15, false, true, true)),
            EndProgram(48));
        var plan = Extract(program, userDataCount: 8, stage: ShaderStage.Pixel);
        var snapshot = new ResourceSnapshot();
        var spec = new ResourceSpecialization();
        Assert.True(ResourceMaterializer.Materialize(plan, Inputs(map), ref snapshot, ref spec));
        var resources = ResourceMaterializer.ApplyTo(plan, spec);
        var layout = BindingLayout.Allocate(resources.Info, BindingLayout.CollectUserDataRegisters(program, 0, 8), false, false, false);
        var request = new ShaderCompileRequest(plan, resources, layout) { PixelOutputs = [new(0, 0, Gen5PixelOutputKind.Float)],
            PixelInputEnable = 3u << 8, PixelInputAddress = 3u << 8 };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        var pixel = new ShaderProgramInfo { Stage = ShaderStageKind.Pixel, Hash = Hash, UserDataCount = 8, Resources = resources,
            Bindings = layout, Images = [new ImageResourceInfo(SharpEmu.Libs.Gpu.Rendering.ImageResourceClass.Storage, true)] };
        var provider = new FixedProgramProvider((IShaderPipelineHost)presenter.Instance, vertices,
            interpolationShader: shader.Spirv, vertexShader: CreatePositionVertexShader())
            { FragmentResources = new ShaderStageResources(pixel, snapshot) };
        var executor = new RenderExecutor(presenter.RenderHost, provider);
        presenter.Run(() => executor.DrawAuto(1, Banks(target), Draw()));
        presenter.Run(() => presenter.InvokeMethod("FlushBatchedGuestCommands"));
        harness.Finish();
        var actualImage = presenter.Run(() =>
        {
            var image = ImageRequestBuilders.Texture(map, ImageRequestBuilders.ShapeOf(resources.Info.Images[0])).Request;
            return harness.Images.GetImage(harness.Images.FindImage(ref image));
        });
        var color = harness.ReadImageBytes(TargetImage(presenter, target));
        var expected = new byte[Size / 4 * (Size / 4)];
        for (uint y = 0; y < Size; y++)
            for (uint x = 0; x < Size; x++)
                if (Pixel(color, x, y) == uint.MaxValue)
                    expected[(y / 4) * (Size / 4) + x / 4] |= (byte)(1u << (int)(x % 4));
        Assert.Contains((byte)15, expected);
        Assert.Contains((byte)0, expected);
        Assert.Equal(expected, harness.ReadImageBytes(actualImage));
        harness.Shutdown();
        _vulkan.AssertNoValidationMessages();
    }
}
