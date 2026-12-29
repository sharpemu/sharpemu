// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.ShaderCompiler.Vulkan;

// Assembles the fullscreen-triangle vertex shader, the color-to-multisample-depth fragment
// shader, and the multisample depth readback the tests use to check it.
public static class BlitShaders
{
    public static byte[] CreateJitterCompensatedBlit() => CreateComputeBlit(area: false);

    public static byte[] CreateAreaUpscaleBlit() => CreateComputeBlit(area: true);

    private static byte[] CreateComputeBlit(bool area)
    {
        const uint floatFloor = 8; // GLSL.std.450 Floor
        const uint floatClamp = 43; // GLSL.std.450 FClamp
        var module = new SpirvModuleBuilder();
        module.AddCapability(SpirvCapability.Shader);
        module.AddCapability(SpirvCapability.StorageImageWriteWithoutFormat);
        var glsl = module.ImportExtInst("GLSL.std.450");
        var voidType = module.TypeVoid();
        var uintType = module.TypeInt(32, signed: false);
        var floatType = module.TypeFloat(32);
        var boolType = module.TypeBool();
        var bvec2 = module.TypeVector(boolType, 2);
        var uvec2 = module.TypeVector(uintType, 2);
        var uvec3 = module.TypeVector(uintType, 3);
        var vec2 = module.TypeVector(floatType, 2);
        var vec4 = module.TypeVector(floatType, 4);

        var inputType = module.TypeSampledImage(module.TypeImage(floatType, SpirvImageDim.Dim2D,
            depth: false, arrayed: false, multisampled: false, sampled: 1, SpirvImageFormat.Unknown));
        var outputType = module.TypeImage(floatType, SpirvImageDim.Dim2D,
            depth: false, arrayed: false, multisampled: false, sampled: 2, SpirvImageFormat.Unknown);
        uint ImageBinding(uint type, uint binding)
        {
            var variable = module.AddGlobalVariable(module.TypePointer(SpirvStorageClass.UniformConstant, type),
                SpirvStorageClass.UniformConstant);
            module.AddDecoration(variable, SpirvDecoration.DescriptorSet, 0);
            module.AddDecoration(variable, SpirvDecoration.Binding, binding);
            return variable;
        }

        var input = ImageBinding(inputType, 0);
        var output = ImageBinding(outputType, 1);
        uint[] pushMembers = area ? [vec2, vec2, vec2, vec2, uvec2, vec2] : [vec2, vec2, vec2, vec2, uvec2];
        var pushType = module.TypeStruct(pushMembers);
        module.AddDecoration(pushType, SpirvDecoration.Block);
        for (uint index = 0; index < pushMembers.Length; index++)
        {
            module.AddMemberDecoration(pushType, index, SpirvDecoration.Offset, index * 8);
        }
        var push = module.AddGlobalVariable(module.TypePointer(SpirvStorageClass.PushConstant, pushType), SpirvStorageClass.PushConstant);
        var invocation = module.AddGlobalVariable(module.TypePointer(SpirvStorageClass.Input, uvec3), SpirvStorageClass.Input);
        module.AddDecoration(invocation, SpirvDecoration.BuiltIn, (uint)SpirvBuiltIn.GlobalInvocationId);

        uint LoadPush(uint type, uint index) => module.AddInstruction(SpirvOp.Load, type,
            module.AddInstruction(SpirvOp.AccessChain, module.TypePointer(SpirvStorageClass.PushConstant, type),
                push, module.Constant(uintType, index)));

        var main = module.BeginFunction(voidType, module.TypeFunction(voidType));
        module.AddLabel();
        var xyz = module.AddInstruction(SpirvOp.Load, uvec3, invocation);
        var pixel = module.AddInstruction(SpirvOp.VectorShuffle, uvec2, xyz, xyz, 0, 1);
        var outside = module.AddInstruction(SpirvOp.Any, boolType,
            module.AddInstruction(SpirvOp.UGreaterThanEqual, bvec2, pixel, LoadPush(uvec2, 4)));
        var writeLabel = module.AllocateId();
        var endLabel = module.AllocateId();
        module.AddStatement(SpirvOp.SelectionMerge, endLabel, 0);
        module.AddStatement(SpirvOp.BranchConditional, outside, endLabel, writeLabel);
        module.AddLabel(writeLabel);

        var pixelFloat = module.AddInstruction(SpirvOp.ConvertUToF, vec2, pixel);
        var scale = LoadPush(vec2, 1);
        var step = module.AddInstruction(SpirvOp.FMul, vec2, pixelFloat, scale);
        var uv = module.AddInstruction(SpirvOp.FAdd, vec2, LoadPush(vec2, 0), step);
        if (area)
        {
            var positive = module.ConstantFloat(floatType, 0.5f);
            var negative = module.ConstantFloat(floatType, -0.5f);
            var half = module.ConstantComposite(vec2, positive, positive);
            var seam = module.AddInstruction(SpirvOp.ExtInst, vec2, glsl, floatFloor, module.AddInstruction(SpirvOp.FAdd, vec2, uv, half));
            var distance = module.AddInstruction(SpirvOp.FDiv, vec2, module.AddInstruction(SpirvOp.FSub, vec2, uv, seam), scale);
            var offset = module.AddInstruction(SpirvOp.ExtInst, vec2, glsl, floatClamp, distance,
                module.ConstantComposite(vec2, negative, negative), half);
            uv = module.AddInstruction(SpirvOp.FMul, vec2, module.AddInstruction(SpirvOp.FAdd, vec2, seam, offset), LoadPush(vec2, 5));
        }

        var clamped = module.AddInstruction(SpirvOp.ExtInst, vec2, glsl, floatClamp, uv, LoadPush(vec2, 2), LoadPush(vec2, 3));
        var source = module.AddInstruction(SpirvOp.Load, inputType, input);
        var color = module.AddInstruction(SpirvOp.ImageSampleExplicitLod, vec4, source, clamped, 2, module.ConstantFloat(floatType, 0));
        var destination = module.AddInstruction(SpirvOp.Load, outputType, output);
        module.AddStatement(SpirvOp.ImageWrite, destination, pixel, color);
        module.AddStatement(SpirvOp.Branch, endLabel);

        module.AddLabel(endLabel);
        module.AddStatement(SpirvOp.Return);
        module.EndFunction();
        module.AddExecutionMode(main, SpirvExecutionMode.LocalSize, 8, 8, 1);
        module.AddEntryPoint(SpirvExecutionModel.GLCompute, main, "main", [invocation, input, output, push]);
        return module.Build();
    }

    public static byte[] CreateSparseMotionResolve()
    {
        const uint floatNClamp = 81;
        const uint lodOperand = 2;
        var module = new SpirvModuleBuilder();
        module.AddCapability(SpirvCapability.Shader);
        module.AddCapability(SpirvCapability.StorageImageWriteWithoutFormat);
        var glsl = module.ImportExtInst("GLSL.std.450");
        var voidType = module.TypeVoid();
        var uintType = module.TypeInt(32, signed: false);
        var floatType = module.TypeFloat(32);
        var boolType = module.TypeBool();
        var bvec2 = module.TypeVector(boolType, 2);
        var uvec2 = module.TypeVector(uintType, 2);
        var uvec3 = module.TypeVector(uintType, 3);
        var uvec4 = module.TypeVector(uintType, 4);
        var vec2 = module.TypeVector(floatType, 2);
        var vec4 = module.TypeVector(floatType, 4);
        var inputType = module.TypeImage(floatType, SpirvImageDim.Dim2D,
            depth: false, arrayed: false, multisampled: false, sampled: 1, SpirvImageFormat.Unknown);
        var outputType = module.TypeImage(floatType, SpirvImageDim.Dim2D,
            depth: false, arrayed: false, multisampled: false, sampled: 2, SpirvImageFormat.Unknown);
        uint ImageBinding(uint type, uint binding)
        {
            var variable = module.AddGlobalVariable(module.TypePointer(SpirvStorageClass.UniformConstant, type),
                SpirvStorageClass.UniformConstant);
            module.AddDecoration(variable, SpirvDecoration.DescriptorSet, 0);
            module.AddDecoration(variable, SpirvDecoration.Binding, binding);
            return variable;
        }

        var velocity = ImageBinding(inputType, 0);
        var depth = ImageBinding(inputType, 1);
        var output = ImageBinding(outputType, 2);
        uint[] pushMembers = [vec4, vec4, vec4, vec4, vec4, uvec4];
        var pushType = module.TypeStruct(pushMembers);
        module.AddDecoration(pushType, SpirvDecoration.Block);
        for (uint index = 0; index < pushMembers.Length; index++)
        {
            module.AddMemberDecoration(pushType, index, SpirvDecoration.Offset, index * 16);
        }
        var push = module.AddGlobalVariable(module.TypePointer(SpirvStorageClass.PushConstant, pushType), SpirvStorageClass.PushConstant);
        var invocation = module.AddGlobalVariable(module.TypePointer(SpirvStorageClass.Input, uvec3), SpirvStorageClass.Input);
        module.AddDecoration(invocation, SpirvDecoration.BuiltIn, (uint)SpirvBuiltIn.GlobalInvocationId);

        uint LoadPush(uint type, uint index) => module.AddInstruction(SpirvOp.Load, type,
            module.AddInstruction(SpirvOp.AccessChain, module.TypePointer(SpirvStorageClass.PushConstant, type),
                push, module.Constant(uintType, index)));
        uint Pair(float x, float y) => module.ConstantComposite(vec2, module.ConstantFloat(floatType, x), module.ConstantFloat(floatType, y));
        uint Low(uint type, uint value) => module.AddInstruction(SpirvOp.VectorShuffle, type, value, value, 0, 1);
        uint High(uint type, uint value) => module.AddInstruction(SpirvOp.VectorShuffle, type, value, value, 2, 3);
        uint Component(uint value, uint index) => module.AddInstruction(SpirvOp.CompositeExtract, floatType, value, index);
        uint Repeat(uint type, uint value, int count) => module.AddInstruction(SpirvOp.CompositeConstruct, type, Enumerable.Repeat(value, count).ToArray());

        var main = module.BeginFunction(voidType, module.TypeFunction(voidType));
        module.AddLabel();
        var xyz = module.AddInstruction(SpirvOp.Load, uvec3, invocation);
        var pixel = module.AddInstruction(SpirvOp.VectorShuffle, uvec2, xyz, xyz, 0, 1);
        var region = LoadPush(uvec4, 5);
        var size = High(uvec2, region);
        var outside = module.AddInstruction(SpirvOp.Any, boolType,
            module.AddInstruction(SpirvOp.UGreaterThanEqual, bvec2, pixel, size));
        var writeLabel = module.AllocateId();
        var endLabel = module.AllocateId();
        module.AddStatement(SpirvOp.SelectionMerge, endLabel, 0);
        module.AddStatement(SpirvOp.BranchConditional, outside, endLabel, writeLabel);
        module.AddLabel(writeLabel);

        var texel = module.AddInstruction(SpirvOp.IAdd, uvec2, pixel, Low(uvec2, region));
        var level = module.Constant(uintType, 0);
        var encoded = module.AddInstruction(SpirvOp.ImageFetch, vec4,
            module.AddInstruction(SpirvOp.Load, inputType, velocity), texel, lodOperand, level);
        var sceneDepth = Component(module.AddInstruction(SpirvOp.ImageFetch, vec4,
            module.AddInstruction(SpirvOp.Load, inputType, depth), texel, lodOperand, level), 0);

        var extent = module.AddInstruction(SpirvOp.ConvertUToF, vec2, size);
        var center = module.AddInstruction(SpirvOp.FAdd, vec2, module.AddInstruction(SpirvOp.ConvertUToF, vec2, pixel), Pair(0.5f, 0.5f));
        var clip = module.AddInstruction(SpirvOp.FAdd, vec2,
            module.AddInstruction(SpirvOp.FMul, vec2, module.AddInstruction(SpirvOp.FDiv, vec2, center, extent), Pair(2f, -2f)), Pair(-1f, 1f));
        var previous = LoadPush(vec4, 3);
        foreach (var (factor, row) in new[] { (Component(clip, 0), 0u), (Component(clip, 1), 1u), (sceneDepth, 2u) })
        {
            previous = module.AddInstruction(SpirvOp.FAdd, vec4, previous,
                module.AddInstruction(SpirvOp.FMul, vec4, LoadPush(vec4, row), Repeat(vec4, factor, 4)));
        }

        var cameraMotion = module.AddInstruction(SpirvOp.FSub, vec2, clip,
            module.AddInstruction(SpirvOp.FDiv, vec2, Low(vec2, previous), Repeat(vec2, Component(previous, 3), 2)));
        var decode = LoadPush(vec4, 4);
        var objectMotion = module.AddInstruction(SpirvOp.FAdd, vec2,
            module.AddInstruction(SpirvOp.FMul, vec2, Low(vec2, encoded), Low(vec2, decode)), High(vec2, decode));
        var written = module.AddInstruction(SpirvOp.FOrdGreaterThan, boolType, Component(encoded, 0), module.ConstantFloat(floatType, 0));
        var motion = module.AddInstruction(SpirvOp.ExtInst, vec2, glsl, floatNClamp,
            module.AddInstruction(SpirvOp.Select, vec2, Repeat(bvec2, written, 2), objectMotion, cameraMotion), Pair(-2f, -2f), Pair(2f, 2f));
        var pixels = module.AddInstruction(SpirvOp.FMul, vec2, module.AddInstruction(SpirvOp.FMul, vec2, motion, Pair(-0.5f, 0.5f)), extent);
        module.AddStatement(SpirvOp.ImageWrite, module.AddInstruction(SpirvOp.Load, outputType, output), texel,
            module.AddInstruction(SpirvOp.VectorShuffle, vec4, pixels, Pair(0, 0), 0, 1, 2, 3));
        module.AddStatement(SpirvOp.Branch, endLabel);

        module.AddLabel(endLabel);
        module.AddStatement(SpirvOp.Return);
        module.EndFunction();
        module.AddExecutionMode(main, SpirvExecutionMode.LocalSize, 8, 8, 1);
        module.AddEntryPoint(SpirvExecutionModel.GLCompute, main, "main", [invocation, velocity, depth, output, push]);
        return module.Build();
    }

    public static byte[] CreateFullscreenTriangleVertex()
    {
        var module = new SpirvModuleBuilder();
        module.AddCapability(SpirvCapability.Shader);
        var voidType = module.TypeVoid();
        var intType = module.TypeInt(32, signed: true);
        var uintType = module.TypeInt(32, signed: false);
        var floatType = module.TypeFloat(32);
        var vec2Type = module.TypeVector(floatType, 2);
        var vec4Type = module.TypeVector(floatType, 4);

        var vertexIndexVar = module.AddGlobalVariable(module.TypePointer(SpirvStorageClass.Input, intType), SpirvStorageClass.Input);
        module.AddName(vertexIndexVar, "gl_VertexIndex");
        module.AddDecoration(vertexIndexVar, SpirvDecoration.BuiltIn, (uint)SpirvBuiltIn.VertexIndex);
        var positionVar = module.AddGlobalVariable(module.TypePointer(SpirvStorageClass.Output, vec4Type), SpirvStorageClass.Output);
        module.AddName(positionVar, "gl_Position");
        module.AddDecoration(positionVar, SpirvDecoration.BuiltIn, (uint)SpirvBuiltIn.Position);
        var uvVar = module.AddGlobalVariable(module.TypePointer(SpirvStorageClass.Output, vec2Type), SpirvStorageClass.Output);
        module.AddName(uvVar, "uv");
        module.AddDecoration(uvVar, SpirvDecoration.Location, 0);

        var main = module.BeginFunction(voidType, module.TypeFunction(voidType));
        module.AddName(main, "main");
        module.AddLabel();
        var vertexIndex = module.AddInstruction(SpirvOp.Bitcast, uintType, module.AddInstruction(SpirvOp.Load, intType, vertexIndexVar));
        var xBits = module.AddInstruction(SpirvOp.ShiftLeftLogical, uintType, module.AddInstruction(SpirvOp.BitwiseAnd, uintType, vertexIndex, module.Constant(uintType, 1)), module.Constant(uintType, 2));
        var yBits = module.AddInstruction(SpirvOp.ShiftLeftLogical, uintType, module.AddInstruction(SpirvOp.BitwiseAnd, uintType, vertexIndex, module.Constant(uintType, 2)), module.Constant(uintType, 1));
        var x = module.AddInstruction(SpirvOp.ConvertUToF, floatType, xBits);
        var y = module.AddInstruction(SpirvOp.ConvertUToF, floatType, yBits);
        var position = module.AddInstruction(SpirvOp.CompositeConstruct, vec2Type, x, y);
        var one = module.ConstantFloat(floatType, 1.0f);
        var ones = module.ConstantComposite(vec2Type, one, one);
        var centered = module.AddInstruction(SpirvOp.FSub, vec2Type, position, ones);
        var centeredX = module.AddInstruction(SpirvOp.CompositeExtract, floatType, centered, 0);
        var centeredY = module.AddInstruction(SpirvOp.CompositeExtract, floatType, centered, 1);
        var clip = module.AddInstruction(SpirvOp.CompositeConstruct, vec4Type, centeredX, centeredY, module.ConstantFloat(floatType, 0.0f), one);
        module.AddStatement(SpirvOp.Store, positionVar, clip);
        var half = module.ConstantFloat(floatType, 0.5f);
        var halves = module.ConstantComposite(vec2Type, half, half);
        module.AddStatement(SpirvOp.Store, uvVar, module.AddInstruction(SpirvOp.FMul, vec2Type, position, halves));
        module.AddStatement(SpirvOp.Return);
        module.EndFunction();
        module.AddEntryPoint(SpirvExecutionModel.Vertex, main, "main", [vertexIndexVar, positionVar, uvVar]);
        return module.Build();
    }

    // Each sample of the depth output takes one component of the source color texel.
    public static byte[] CreateColorToMultisampleDepthFragment(int depthBits = 0)
    {
        var module = new SpirvModuleBuilder();
        module.AddCapability(SpirvCapability.Shader);
        module.AddCapability(SpirvCapability.SampleRateShading);
        module.AddCapability(SpirvCapability.ImageQuery);
        var voidType = module.TypeVoid();
        var intType = module.TypeInt(32, signed: true);
        var floatType = module.TypeFloat(32);
        var vec2Type = module.TypeVector(floatType, 2);
        var component = depthBits == 0 ? floatType : module.TypeInt(32, signed: false);
        var vec4Type = module.TypeVector(component, 4);
        var ivec2Type = module.TypeVector(intType, 2);
        var imageType = module.TypeImage(component, SpirvImageDim.Dim2D, depth: false, arrayed: false, multisampled: false, sampled: 1, SpirvImageFormat.Unknown);

        var colorVar = module.AddGlobalVariable(module.TypePointer(SpirvStorageClass.UniformConstant, imageType), SpirvStorageClass.UniformConstant);
        module.AddName(colorVar, "color");
        module.AddDecoration(colorVar, SpirvDecoration.DescriptorSet, 0);
        module.AddDecoration(colorVar, SpirvDecoration.Binding, 0);
        var uvVar = module.AddGlobalVariable(module.TypePointer(SpirvStorageClass.Input, vec2Type), SpirvStorageClass.Input);
        module.AddName(uvVar, "uv");
        module.AddDecoration(uvVar, SpirvDecoration.Location, 0);
        var sampleIdVar = module.AddGlobalVariable(module.TypePointer(SpirvStorageClass.Input, intType), SpirvStorageClass.Input);
        module.AddName(sampleIdVar, "gl_SampleID");
        module.AddDecoration(sampleIdVar, SpirvDecoration.BuiltIn, (uint)SpirvBuiltIn.SampleId);
        module.AddDecoration(sampleIdVar, SpirvDecoration.Flat);
        var fragDepthVar = module.AddGlobalVariable(module.TypePointer(SpirvStorageClass.Output, floatType), SpirvStorageClass.Output);
        module.AddName(fragDepthVar, "gl_FragDepth");
        module.AddDecoration(fragDepthVar, SpirvDecoration.BuiltIn, (uint)SpirvBuiltIn.FragDepth);

        var main = module.BeginFunction(voidType, module.TypeFunction(voidType));
        module.AddName(main, "main");
        module.AddLabel();
        var uv = module.AddInstruction(SpirvOp.Load, vec2Type, uvVar);
        var image = module.AddInstruction(SpirvOp.Load, imageType, colorVar);
        var size = module.AddInstruction(SpirvOp.ImageQuerySizeLod, ivec2Type, image, module.Constant(intType, 0));
        var sizeF = module.AddInstruction(SpirvOp.ConvertSToF, vec2Type, size);
        var scaled = module.AddInstruction(SpirvOp.FMul, vec2Type, uv, sizeF);
        var coord = module.AddInstruction(SpirvOp.ConvertFToS, ivec2Type, scaled);
        var texel = module.AddInstruction(SpirvOp.ImageFetch, vec4Type, image, coord, 0x2, module.Constant(intType, 0));
        var sampleId = module.AddInstruction(SpirvOp.Load, intType, sampleIdVar);
        var depth = module.AddInstruction(SpirvOp.VectorExtractDynamic, component, texel, sampleId);
        if (depthBits != 0)
        {
            if (depthBits == 24) depth = SpirvNormalized.WidenDepth16(module, depth);
            depth = module.AddInstruction(SpirvOp.Bitcast, floatType, SpirvNormalized.DecodeMagnitude(module, depth, depthBits));
        }
        module.AddStatement(SpirvOp.Store, fragDepthVar, depth);
        module.AddStatement(SpirvOp.Return);
        module.EndFunction();
        module.AddExecutionMode(main, SpirvExecutionMode.OriginUpperLeft);
        module.AddExecutionMode(main, SpirvExecutionMode.DepthReplacing);
        module.AddEntryPoint(SpirvExecutionModel.Fragment, main, "main", [colorVar, uvVar, sampleIdVar, fragDepthVar]);
        return module.Build();
    }

    // Writes each texel of a depth plane (binding 0) to an R32F storage image of its size (binding 1).
    public static byte[] CreateDepthToColorCopy()
    {
        var module = new SpirvModuleBuilder();
        module.AddCapability(SpirvCapability.Shader);
        var voidType = module.TypeVoid();
        var intType = module.TypeInt(32, signed: true);
        var uintType = module.TypeInt(32, signed: false);
        var floatType = module.TypeFloat(32);
        var vec4Type = module.TypeVector(floatType, 4);
        var uvec2Type = module.TypeVector(uintType, 2);
        var uvec3Type = module.TypeVector(uintType, 3);
        var ivec2Type = module.TypeVector(intType, 2);
        uint ImageBinding(uint type, uint binding)
        {
            var variable = module.AddGlobalVariable(module.TypePointer(SpirvStorageClass.UniformConstant, type), SpirvStorageClass.UniformConstant);
            module.AddDecoration(variable, SpirvDecoration.DescriptorSet, 0);
            module.AddDecoration(variable, SpirvDecoration.Binding, binding);
            return variable;
        }

        var depthType = module.TypeImage(floatType, SpirvImageDim.Dim2D, depth: false, arrayed: false, multisampled: false, sampled: 1, SpirvImageFormat.Unknown);
        var colorType = module.TypeImage(floatType, SpirvImageDim.Dim2D, depth: false, arrayed: false, multisampled: false, sampled: 2, SpirvImageFormat.R32f);
        var depthVar = ImageBinding(depthType, 0);
        var colorVar = ImageBinding(colorType, 1);
        var invocationVar = module.AddGlobalVariable(module.TypePointer(SpirvStorageClass.Input, uvec3Type), SpirvStorageClass.Input);
        module.AddDecoration(invocationVar, SpirvDecoration.BuiltIn, (uint)SpirvBuiltIn.GlobalInvocationId);

        var main = module.BeginFunction(voidType, module.TypeFunction(voidType));
        module.AddLabel();
        var invocation = module.AddInstruction(SpirvOp.Load, uvec3Type, invocationVar);
        // A write past the edge of the image does nothing.
        var pixel = module.AddInstruction(SpirvOp.Bitcast, ivec2Type, module.AddInstruction(SpirvOp.VectorShuffle, uvec2Type, invocation, invocation, 0, 1));
        var texel = module.AddInstruction(SpirvOp.ImageFetch, vec4Type, module.AddInstruction(SpirvOp.Load, depthType, depthVar), pixel, 0x2, module.Constant(intType, 0));
        module.AddStatement(SpirvOp.ImageWrite, module.AddInstruction(SpirvOp.Load, colorType, colorVar), pixel, texel);
        module.AddStatement(SpirvOp.Return);
        module.EndFunction();
        module.AddExecutionMode(main, SpirvExecutionMode.LocalSize, 8, 8, 1);
        module.AddEntryPoint(SpirvExecutionModel.GLCompute, main, "main", [invocationVar, depthVar, colorVar]);
        return module.Build();
    }

    // Test helper: writes the depth of each sample of texel (0, 0) as raw float bits.
    public static byte[] CreateMultisampleDepthSampleReadback()
    {
        var module = new SpirvModuleBuilder();
        module.AddCapability(SpirvCapability.Shader);
        var voidType = module.TypeVoid();
        var boolType = module.TypeBool();
        var intType = module.TypeInt(32, signed: true);
        var uintType = module.TypeInt(32, signed: false);
        var floatType = module.TypeFloat(32);
        var vec4Type = module.TypeVector(floatType, 4);
        var uvec3Type = module.TypeVector(uintType, 3);
        var ivec2Type = module.TypeVector(intType, 2);
        var imageType = module.TypeImage(floatType, SpirvImageDim.Dim2D, depth: false, arrayed: false, multisampled: true, sampled: 1, SpirvImageFormat.Unknown);

        var depthVar = module.AddGlobalVariable(module.TypePointer(SpirvStorageClass.UniformConstant, imageType), SpirvStorageClass.UniformConstant);
        module.AddName(depthVar, "input_depth");
        module.AddDecoration(depthVar, SpirvDecoration.DescriptorSet, 0);
        module.AddDecoration(depthVar, SpirvDecoration.Binding, 0);
        var runtimeArray = module.TypeRuntimeArray(uintType);
        module.AddDecoration(runtimeArray, SpirvDecoration.ArrayStride, 4);
        var bufferStruct = module.TypeStruct(runtimeArray);
        module.AddDecoration(bufferStruct, SpirvDecoration.Block);
        module.AddMemberDecoration(bufferStruct, 0, SpirvDecoration.Offset, 0);
        var outputVar = module.AddGlobalVariable(module.TypePointer(SpirvStorageClass.StorageBuffer, bufferStruct), SpirvStorageClass.StorageBuffer);
        module.AddName(outputVar, "output_data");
        module.AddDecoration(outputVar, SpirvDecoration.DescriptorSet, 0);
        module.AddDecoration(outputVar, SpirvDecoration.Binding, 1);
        var pushStruct = module.TypeStruct(uintType);
        module.AddDecoration(pushStruct, SpirvDecoration.Block);
        module.AddMemberDecoration(pushStruct, 0, SpirvDecoration.Offset, 0);
        var pushVar = module.AddGlobalVariable(module.TypePointer(SpirvStorageClass.PushConstant, pushStruct), SpirvStorageClass.PushConstant);
        module.AddName(pushVar, "push");
        var invocationVar = module.AddGlobalVariable(module.TypePointer(SpirvStorageClass.Input, uvec3Type), SpirvStorageClass.Input);
        module.AddDecoration(invocationVar, SpirvDecoration.BuiltIn, (uint)SpirvBuiltIn.LocalInvocationId);

        var main = module.BeginFunction(voidType, module.TypeFunction(voidType));
        module.AddName(main, "main");
        module.AddLabel();
        var invocation = module.AddInstruction(SpirvOp.Load, uvec3Type, invocationVar);
        var sampleId = module.AddInstruction(SpirvOp.CompositeExtract, uintType, invocation, 0);
        var samplesPointer = module.AddInstruction(SpirvOp.AccessChain, module.TypePointer(SpirvStorageClass.PushConstant, uintType), pushVar, module.Constant(uintType, 0));
        var samples = module.AddInstruction(SpirvOp.Load, uintType, samplesPointer);
        var inRange = module.AddInstruction(SpirvOp.ULessThan, boolType, sampleId, samples);
        var bodyLabel = module.AllocateId();
        var mergeLabel = module.AllocateId();
        module.AddStatement(SpirvOp.SelectionMerge, mergeLabel, 0);
        module.AddStatement(SpirvOp.BranchConditional, inRange, bodyLabel, mergeLabel);
        module.AddLabel(bodyLabel);
        var image = module.AddInstruction(SpirvOp.Load, imageType, depthVar);
        var zero = module.Constant(intType, 0);
        var origin = module.ConstantComposite(ivec2Type, zero, zero);
        var sampleIndex = module.AddInstruction(SpirvOp.Bitcast, intType, sampleId);
        var texel = module.AddInstruction(SpirvOp.ImageFetch, vec4Type, image, origin, 0x40, sampleIndex);
        var depth = module.AddInstruction(SpirvOp.CompositeExtract, floatType, texel, 0);
        var bits = module.AddInstruction(SpirvOp.Bitcast, uintType, depth);
        var target = module.AddInstruction(SpirvOp.AccessChain, module.TypePointer(SpirvStorageClass.StorageBuffer, uintType), outputVar, module.Constant(uintType, 0), sampleId);
        module.AddStatement(SpirvOp.Store, target, bits);
        module.AddStatement(SpirvOp.Branch, mergeLabel);
        module.AddLabel(mergeLabel);
        module.AddStatement(SpirvOp.Return);
        module.EndFunction();
        module.AddExecutionMode(main, SpirvExecutionMode.LocalSize, 4, 1, 1);
        module.AddEntryPoint(SpirvExecutionModel.GLCompute, main, "main", [invocationVar, depthVar, outputVar, pushVar]);
        return module.Build();
    }
}
