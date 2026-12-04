// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.Host;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.Pipelines;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Gpu.Vulkan;
using SharpEmu.Libs.Tests.Gpu.Images;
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
