// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Vulkan;
using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Tests.Resources;
using Xunit;

namespace SharpEmu.ShaderCompiler.Tests;

public sealed class Gen5ImageTests
{

    private const ulong ShaderAddress = 0x1_0000_C000;

    [Fact]
    public void ArrayLodQueryUsesOnlyTheSpatialCoordinates()
    {
        var module = CompileImageOperation("ImageGetLod", 5, descriptorType: 13, arrayed: true);
        Gen5MipStatisticsTests.ValidateWhenAvailable(module);
        AssertCoordinateVectorWidth(ReadSpirvInstructions(module), SpirvOp.ImageQueryLod, 3, 2);
    }

    [Theory]
    [InlineData("ImageStore", SpirvOp.ImageWrite, 1)]
    [InlineData("ImageLoad", SpirvOp.ImageFetch, 3)]
    public void ArrayImageAccess_PreservesTheLayerCoordinate(string opcode, SpirvOp operation, int coordinateOperand)
    {
        var instructions = ReadSpirvInstructions(CompileImageOperation(opcode, 5,
            descriptorType: 13, arrayed: true));
        var imageType = Assert.Single(instructions, item => item.Opcode == SpirvOp.TypeImage);
        Assert.Equal(1u, imageType.Operands[4]);
        AssertCoordinateVectorWidth(instructions, operation, coordinateOperand, 3);
    }

    [Theory]
    [InlineData("ImageSampleLz", 2u, 9u, SpirvImageDim.Dim2D)]
    [InlineData("ImageStore", 2u, 9u, SpirvImageDim.Dim2D)]
    [InlineData("ImageSampleLz", 1u, 10u, SpirvImageDim.Dim3D)]
    [InlineData("ImageStore", 1u, 10u, SpirvImageDim.Dim3D)]
    public void BoundDescriptorControlsVolumeImageType(
        string opcode, uint instructionDimension, uint descriptorType, SpirvImageDim expected)
    {
        var instructions = ReadSpirvInstructions(CompileImageOperation(opcode, instructionDimension,
            descriptorType: descriptorType));
        var imageType = Assert.Single(instructions, item => item.Opcode == SpirvOp.TypeImage);
        Assert.Equal((uint)expected, imageType.Operands[2]);
        if (opcode == "ImageStore")
            AssertCoordinateVectorWidth(instructions, SpirvOp.ImageWrite, 1, expected == SpirvImageDim.Dim3D ? 3u : 2u);
    }
    private const uint SEndpgm = 0xBF810000;

    [Theory]
    [InlineData(1u, SpirvImageDim.Dim2D, 2u)]
    [InlineData(2u, SpirvImageDim.Dim3D, 3u)]
    public void ImageStoreDimensionControlsImageAndCoordinateTypes(
        uint dimension,
        SpirvImageDim expectedImageDimension,
        uint expectedCoordinateComponents)
    {
        var instructions = ReadSpirvInstructions(
            CompileImageOperation("ImageStore", dimension));
        var imageType = Assert.Single(
            instructions,
            item => item.Opcode == SpirvOp.TypeImage);

        Assert.Equal((uint)expectedImageDimension, imageType.Operands[2]);
        Assert.Equal(2u, imageType.Operands[6]);
        AssertCoordinateVectorWidth(
            instructions,
            SpirvOp.ImageWrite,
            coordinateOperand: 1,
            expectedComponents: expectedCoordinateComponents);

        // Image stores outside the image bounds are discarded by the host API.
        Assert.DoesNotContain(instructions, item => item.Opcode == SpirvOp.ImageQuerySize);
    }

    [Fact]
    public void ImageSampleDim3DUsesThreeComponentSampleCoordinates()
    {
        var instructions = ReadSpirvInstructions(
            CompileImageOperation("ImageSampleLz", dimension: 2));
        var imageType = Assert.Single(
            instructions,
            item => item.Opcode == SpirvOp.TypeImage);

        Assert.Equal((uint)SpirvImageDim.Dim3D, imageType.Operands[2]);
        Assert.Equal(1u, imageType.Operands[6]);
        AssertCoordinateVectorWidth(
            instructions,
            SpirvOp.ImageSampleExplicitLod,
            coordinateOperand: 3,
            expectedComponents: 3);
    }

    [Theory]
    [InlineData("ImageSampleLz", 5u, SpirvImageDim.Cube)]
    [InlineData("ImageSampleCLz", 5u, SpirvImageDim.Cube)]
    [InlineData("ImageSampleLz", 4u, SpirvImageDim.Dim2D)]
    [InlineData("ImageGather4Lz", 5u, SpirvImageDim.Dim2D)]
    public void OnlyPlainSamplesOfSixFacesTakeACubeView(string opcode, uint lastSlice, SpirvImageDim expected)
    {
        var spirv = CompileImageOperation(opcode, dimension: 3, descriptorType: 11, arrayed: true, lastSlice: lastSlice);
        var images = ReadSpirvInstructions(spirv).Where(item => item.Opcode == SpirvOp.TypeImage).ToArray();
        Assert.NotEmpty(images);
        Assert.All(images, image => Assert.Equal(((uint)expected, 1u), (image.Operands[2], image.Operands[4])));
        Gen5MipStatisticsTests.ValidateWhenAvailable(spirv);
    }

    [Fact]
    public void CubeSampleWithGradients_RebasesOnlyTheFaceCoordinates()
    {
        var instructions = ReadSpirvInstructions(CompileImageOperation("ImageSampleD", dimension: 3, descriptorType: 11));
        var sample = Assert.Single(instructions, item => item.Opcode == SpirvOp.ImageSampleExplicitLod);
        Assert.Equal(4u, sample.Operands[4]); // Grad
        var coordinates = FindResult(instructions, SpirvOp.CompositeConstruct, sample.Operands[3]);
        foreach (var component in coordinates.Operands.Skip(2).Take(2))
            FindResult(instructions, SpirvOp.FSub, component);

        foreach (var operand in sample.Operands.Skip(5))
        {
            var gradient = FindResult(instructions, SpirvOp.CompositeConstruct, operand);
            Assert.Equal(4, gradient.Operands.Length);
            foreach (var component in gradient.Operands.Skip(2))
                FindResult(instructions, SpirvOp.Bitcast, component);
        }
    }

    [Theory]
    [InlineData(1u)]
    [InlineData(2u)]
    [InlineData(3u)]
    [InlineData(4u)]
    [InlineData(5u)]
    [InlineData(6u)]
    public void ImageSampleCompareUsesNativeDepthComparison(
        uint compareFunction)
    {
        var instructions = ReadSpirvInstructions(
            CompileImageOperation(
                "ImageSampleCLz",
                dimension: 1,
                samplerWord0: compareFunction << 12,
                unifiedFormat: 22u));

        Assert.Contains(instructions, item => item.Opcode == SpirvOp.ImageSampleDrefExplicitLod);
    }

    [Fact]
    public void ImageSampleCompareOnAColorFormatUsesOneModuleForAllSamplerFunctions()
    {
        // RGBA8 has no Vulkan depth-compare view, so the shader samples and compares.
        var module = CompileImageOperation("ImageSampleCLz", dimension: 1);
        for (var function = 0u; function < 8; function++)
            Assert.Equal(module, CompileImageOperation("ImageSampleCLz", dimension: 1, samplerWord0: function << 12));
        var instructions = ReadSpirvInstructions(module);

        Assert.DoesNotContain(instructions, item => item.Opcode == SpirvOp.ImageSampleDrefExplicitLod);
        Assert.Contains(instructions, item => item.Opcode == SpirvOp.ImageSampleExplicitLod);
        Assert.Contains(instructions, item => item.Opcode == SpirvOp.FOrdLessThan);
        Assert.Contains(instructions, item => item.Opcode == SpirvOp.FOrdEqual);
        Assert.Contains(instructions, item => item.Opcode == SpirvOp.FOrdGreaterThan);
    }

    [Fact]
    public void ImageSampleCompareLzUsesNativeFilteringWithTheSampler()
    {
        var instructions = ReadSpirvInstructions(
            CompileImageOperation(
                "ImageSampleCLz",
                dimension: 1,
                samplerWord0: 0x00006012,
                samplerWord2: 0x00500000,
                unifiedFormat: 22u));

        Assert.Single(instructions, item => item.Opcode == SpirvOp.ImageSampleDrefExplicitLod);
        Assert.DoesNotContain(instructions, item => item.Opcode == SpirvOp.ImageFetch);
        Assert.DoesNotContain(instructions, item => item.Opcode == SpirvOp.ImageSampleExplicitLod);
    }

    [Fact]
    public void ImageGatherWithALevelOfDetailSamplesTheFourTexelsOfThatLevel()
    {
        var instructions = ReadSpirvInstructions(
            CompileImageOperation("ImageGather4L", dimension: 1, unifiedFormat: 22u));

        // OpImageGather has no level operand and would read the base level.
        Assert.DoesNotContain(instructions, item => item.Opcode == SpirvOp.ImageGather);
        var size = Assert.Single(instructions, item => item.Opcode == SpirvOp.ImageQuerySizeLod);
        var samples = instructions.Where(item => item.Opcode == SpirvOp.ImageSampleExplicitLod).ToArray();
        Assert.Equal(4, samples.Length);
        // Result type, result id, sampled image, coordinates, the Lod operand mask and the level.
        Assert.All(samples, sample => Assert.Equal(2u, sample.Operands[4]));
        var level = Assert.Single(samples.Select(sample => sample.Operands[5]).Distinct());
        Assert.Equal(size.Operands[3], FindResult(instructions, SpirvOp.ConvertSToF, level).Operands[2]);
    }

    [Fact]
    public void ImageGatherWithALevelAndAnOffsetShiftsTheFourTexelsOfThatLevel()
    {
        var instructions = ReadSpirvInstructions(
            CompileImageOperation("ImageGather4LO", dimension: 1, unifiedFormat: 22u));

        Assert.DoesNotContain(instructions, item => item.Opcode == SpirvOp.ImageGather);
        Assert.Single(instructions, item => item.Opcode == SpirvOp.ImageQuerySizeLod);
        Assert.Equal(4, instructions.Count(item => item.Opcode == SpirvOp.ImageSampleExplicitLod));
        // The packed signed 6-bit offset is extracted and converted to texels.
        Assert.Contains(instructions, item => item.Opcode == SpirvOp.BitFieldSExtract);
        Assert.Contains(instructions, item => item.Opcode == SpirvOp.ConvertSToF && item.Operands[0] != 0);
    }

    [Fact]
    public void ImageGatherCompareLzUsesNativeDepthGather()
    {
        var instructions = ReadSpirvInstructions(
            CompileImageOperation("ImageGather4CLz", dimension: 1, unifiedFormat: 22u));

        Assert.Contains(instructions, item => item.Opcode == SpirvOp.ImageDrefGather);
    }

    [Fact]
    public void GatherWithOffsetUsesTheAlphaComponentAndDynamicOffset()
    {
        var module = CompileImageOperation("ImageGather4O", dimension: 1, dmask: 8, unifiedFormat: 22u);
        Gen5MipStatisticsTests.ValidateWhenAvailable(module);
        var instructions = ReadSpirvInstructions(module);
        var gather = Assert.Single(instructions, item => item.Opcode == SpirvOp.ImageGather);
        var component = Assert.Single(instructions, item => item.Opcode == SpirvOp.Constant &&
            item.Operands[1] == gather.Operands[4]);
        Assert.Equal(3u, component.Operands[2]);
        Assert.Equal(0x10u, gather.Operands[5]);
        Assert.NotEqual(0u, gather.Operands[6]);
    }

    [Theory]
    [InlineData("ImageGather4")]
    [InlineData("ImageGather4Lz")]
    [InlineData("ImageGather4O")]
    public void ImageGatherOnAVolumeSamplesTheFootprintThroughTheSampler(string opcode)
    {
        var module = CompileImageOperation(opcode, dimension: 2, descriptorType: 10, unifiedFormat: 22u);
        Gen5MipStatisticsTests.ValidateWhenAvailable(module);
        var instructions = ReadSpirvInstructions(module);

        var imageType = Assert.Single(instructions, item => item.Opcode == SpirvOp.TypeImage);
        Assert.Equal((uint)SpirvImageDim.Dim3D, imageType.Operands[2]);
        Assert.DoesNotContain(instructions, item => item.Opcode == SpirvOp.ImageGather);
        Assert.DoesNotContain(instructions, item => item.Opcode == SpirvOp.ImageDrefGather);
        // Each texel centre goes through the sampler, which applies its own wrap or border mode: no texel fetch, no clamp.
        Assert.DoesNotContain(instructions, item => item.Opcode == SpirvOp.ImageFetch);
        var samples = instructions.Where(item => item.Opcode == SpirvOp.ImageSampleExplicitLod).ToArray();
        Assert.Equal(4, samples.Length);
        // Result type, result id, sampled image, coordinates, the Lod operand mask and level 0.
        Assert.All(samples, sample => Assert.Equal(2u, sample.Operands[4]));
        const uint glslSClamp = 45;
        Assert.DoesNotContain(instructions, item => item.Opcode == SpirvOp.ExtInst && item.Operands[3] == glslSClamp);
    }

    [Theory]
    [InlineData(0xFACu, 0xFu, 4, 5, 6, 7)]
    [InlineData(0x9F5u, 0xFu, 7, 4, 5, 6)]
    [InlineData(0xF2Eu, 0xFu, 6, 5, 4, 7)]
    [InlineData(0x3ACu, 0xFu, 4, 5, 6, -1)]
    [InlineData(0xFA4u, 0xFu, 4, -1, 6, 7)]
    [InlineData(0xFACu, 0x0u, 4, -1, -1, -1)]
    public void ImageStoreAppliesInverseDescriptorSwizzle(
        uint dstSelect,
        uint dmask,
        int physicalX,
        int physicalY,
        int physicalZ,
        int physicalW)
    {
        var spirv = CompileImageOperation(
            "ImageStore",
            dimension: 1,
            dmask,
            dstSelect);

        Assert.Equal(
            [physicalX, physicalY, physicalZ, physicalW],
            GetStoredVgprRegisters(spirv));
    }

    [Fact]
    public void ImageStoreMipAppliesInverseDescriptorSwizzle()
    {
        var spirv = CompileImageOperation(
            "ImageStoreMip",
            dimension: 1,
            dmask: 0xF,
            dstSelect: 0x9F5u);

        Assert.Equal([7, 4, 5, 6], GetStoredVgprRegisters(spirv));
    }

    [Fact]
    public void UintImageStoreUsesUintTexelAndInverseDescriptorSwizzle()
    {
        var spirv = CompileImageOperation(
            "ImageStore",
            dimension: 1,
            dmask: 0xF,
            dstSelect: 0xF2Eu,
            unifiedFormat: 69u); // FORMAT_16_16_16_16_UINT
        var instructions = ReadSpirvInstructions(spirv);
        var imageType = Assert.Single(
            instructions,
            item => item.Opcode == SpirvOp.TypeImage);
        var scalarType = Assert.Single(
            instructions,
            item =>
                item.Opcode == SpirvOp.TypeInt &&
                item.Operands[0] == imageType.Operands[1]);

        Assert.Equal(0u, scalarType.Operands[2]);
        Assert.Equal([6, 5, 4, 7], GetStoredVgprRegisters(spirv));
    }

    // With storage image selects as shader data, every select compiles to one module, whose store reads its channel map.
    [Theory]
    [InlineData("ImageStore", 0xFu, 71u)]
    [InlineData("ImageStore", 0x5u, 71u)]
    [InlineData("ImageStoreMip", 0xFu, 71u)]
    [InlineData("ImageStore", 0xFu, 69u)] // FORMAT_16_16_16_16_UINT
    public void RuntimeSwizzleStoresOfEverySelectShareOneModule(string opcode, uint dmask, uint unifiedFormat)
    {
        var selects = new[] { 0xFACu, 0x9F5u, 0xF2Eu, 0x3ACu, 0xFA4u, 0x204u, 0x924u, 0x000u };
        var modules = selects.Select(select => CompileImageOperation(opcode, dimension: 1, dmask, select, unifiedFormat,
            runtimeImageSwizzles: true)).ToArray();
        foreach (var module in modules.Skip(1))
        {
            Assert.Equal(modules[0], module);
        }

        var request = ImageOperationRequest(opcode, dimension: 1, dmask, 0x9F5u, unifiedFormat, runtimeImageSwizzles: true);
        Assert.Equal(1u, request.Bindings.StorageImageSwizzleCount);
        Assert.Equal(DescriptorConstants.IdentityImageSwizzle, Assert.Single(request.Resources.Info.Images).ShaderSwizzle);
        var instructions = ReadSpirvInstructions(modules[0]);
        Assert.Equal(4, instructions.Count(item => item.Opcode == SpirvOp.VectorExtractDynamic));
        Assert.Single(instructions, item => item.Opcode == SpirvOp.ImageWrite);
    }

    // A function decodes the map once, in its entry block, the half-float flag included; each further store adds a pick
    // and a select per channel. A float store (16_16_16_16_FLOAT here) also keeps the console's half range when the flag
    // is set, in its own branch: each channel's value takes a range compare and a select (SaturateToHalfRange), which depend
    // on the stored value and so are per store. An integer store (32_32_32_32_UINT) has no such step.
    [Theory]
    [InlineData(75u, 0)]
    [InlineData(71u, 4)]
    public void RuntimeSwizzleStoresShareTheMapDecode(uint unifiedFormat, int saturatedChannels)
    {
        var one = ReadSpirvInstructions(CompileImageOperation("ImageStore", dimension: 1, 0xF, 0xF2E, unifiedFormat: unifiedFormat,
            runtimeImageSwizzles: true));
        var two = ReadSpirvInstructions(CompileImageOperation("ImageStore", dimension: 1, 0xF, 0xF2E, unifiedFormat: unifiedFormat,
            runtimeImageSwizzles: true, instructions: 2));
        int Count(IReadOnlyList<ParsedSpirvInstruction> module, SpirvOp opcode) => module.Count(item => item.Opcode == opcode);
        Assert.Equal(2, Count(two, SpirvOp.ImageWrite));
        Assert.Equal(8, Count(two, SpirvOp.VectorExtractDynamic));
        Assert.Equal(Count(one, SpirvOp.Select) + 4 + saturatedChannels, Count(two, SpirvOp.Select));
        Assert.Equal(Count(one, SpirvOp.ULessThan) + saturatedChannels, Count(two, SpirvOp.ULessThan));
        foreach (var decode in new[] { SpirvOp.BitFieldUExtract, SpirvOp.BitwiseXor })
        {
            Assert.Equal(Count(one, decode), Count(two, decode));
        }
    }

    private static byte[] CompileImageOperation(
        string opcode,
        uint dimension,
        uint dmask = 0xF,
        uint dstSelect = Gen5ShaderTranslator.IdentityImageDstSelect,
        uint unifiedFormat = 71u,
        uint samplerWord0 = 0u,
        uint samplerWord2 = 0u,
        uint? descriptorType = null,
        bool arrayed = false,
        bool runtimeImageSwizzles = false,
        int instructions = 1,
        uint lastSlice = 0)
    {
        var request = ImageOperationRequest(opcode, dimension, dmask, dstSelect, unifiedFormat, samplerWord0, samplerWord2, descriptorType, arrayed,
            runtimeImageSwizzles, instructions, lastSlice);
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        return shader.Spirv;
    }

    private static ShaderCompileRequest ImageOperationRequest(
        string opcode,
        uint dimension,
        uint dmask = 0xF,
        uint dstSelect = Gen5ShaderTranslator.IdentityImageDstSelect,
        uint unifiedFormat = 71u,
        uint samplerWord0 = 0u,
        uint samplerWord2 = 0u,
        uint? descriptorType = null,
        bool arrayed = false,
        bool runtimeImageSwizzles = false,
        int instructions = 1,
        uint lastSlice = 0)
    {
        var coordinateCount = dimension == 2 || arrayed ? 3 : 2;
        var addressCount = coordinateCount +
            (opcode.Contains("SampleC", StringComparison.Ordinal) ? 1 : 0);
        var addressRegisters = Enumerable.Range(0, addressCount)
            .Select(static value => (uint)value)
            .ToArray();
        var control = new Gen5ImageControl(
            Dmask: dmask,
            VectorAddress: 0,
            AddressRegisters: addressRegisters,
            VectorData: 4,
            ScalarResource: 8,
            ScalarSampler: 16,
            Dimension: dimension,
            IsArray: arrayed,
            Glc: false,
            Slc: false,
            A16: false,
            D16: false);
        // Each further instruction reads its data from the next four registers.
        var imageInstructions = Enumerable.Range(0, instructions).Select(index => new Gen5ShaderInstruction(
            (uint)index * 8,
            Gen5ShaderEncoding.Mimg,
            opcode,
            [],
            [],
            [],
            control with { VectorData = 4 + (uint)index * 4 }));
        var end = new Gen5ShaderInstruction(
            (uint)instructions * 8,
            Gen5ShaderEncoding.Sopp,
            "SEndpgm",
            [SEndpgm],
            [],
            [],
            null);
        var program = new Gen5ShaderProgram(ShaderAddress, [.. imageInstructions, end]);
        var plan = ShaderResourcePlan.Extract(program, opcode == "ImageGetLod" ? ShaderStage.Pixel : ShaderStage.Compute, ResourceTestProgram.Hash, 0, 20,
            runtimeImageSwizzles: runtimeImageSwizzles);
        var userData = new uint[20];
        userData[8] = 0x20;
        userData[9] = unifiedFormat << 20;
        userData[11] = ((descriptorType ?? (dimension == 2 ? 10u : 9u)) << 28) | dstSelect;
        userData[12] = lastSlice;
        userData[16] = samplerWord0;
        userData[18] = samplerWord2;
        var snapshot = new ResourceSnapshot();
        var specialization = new ResourceSpecialization();
        Assert.True(ResourceMaterializer.Materialize(plan, ResourceTestProgram.Inputs(userData),
            ref snapshot, ref specialization));
        if (opcode.Contains("Sample", StringComparison.Ordinal))
        {
            Assert.Equal(samplerWord0, Assert.Single(snapshot.Samplers)[0]);
            Assert.Equal(samplerWord2, snapshot.Samplers[0][2]);
        }

        var resources = ResourceMaterializer.ApplyTo(plan, specialization);
        var layout = BindingLayout.Allocate(resources.Info,
            BindingLayout.CollectUserDataRegisters(program, 0, 20), false,
            ShaderCompileRequest.RequiresFlattenedTable(plan, resources), false);
        return new ShaderCompileRequest(plan, resources, layout);
    }

    private static int[] GetStoredVgprRegisters(byte[] spirv)
    {
        var instructions = ReadSpirvInstructions(spirv);
        var write = Assert.Single(
            instructions,
            item => item.Opcode == SpirvOp.ImageWrite);
        var texel = FindResult(
            instructions,
            SpirvOp.CompositeConstruct,
            write.Operands[2]);
        Assert.Equal(6, texel.Operands.Length);

        var result = new int[4];
        for (var component = 0; component < result.Length; component++)
        {
            var valueId = texel.Operands[component + 2];
            var value = FindValueDefinition(instructions, valueId);
            if (value.Opcode == SpirvOp.Constant)
            {
                result[component] = -1;
                continue;
            }

            if (value.Opcode == SpirvOp.Bitcast)
            {
                value = FindValueDefinition(instructions, value.Operands[2]);
            }

            Assert.Equal(SpirvOp.Load, value.Opcode);
            result[component] = VgprIndexOfPointer(instructions, value.Operands[2]);
        }

        return result;
    }

    // A VGPR is either its own Private variable named "v<N>" or an access chain into the register array.
    private static int VgprIndexOfPointer(IReadOnlyList<ParsedSpirvInstruction> instructions, uint pointerId)
    {
        var names = instructions.Where(item =>
            item.Opcode == SpirvOp.Name && item.Operands.Length > 1 && item.Operands[0] == pointerId).ToArray();
        if (names.Length == 1)
        {
            var name = names[0];
            var bytes = name.Operands.Skip(1).SelectMany(BitConverter.GetBytes).TakeWhile(static b => b != 0).ToArray();
            var text = System.Text.Encoding.UTF8.GetString(bytes);
            Assert.StartsWith("v", text);
            return int.Parse(text[1..], System.Globalization.CultureInfo.InvariantCulture);
        }

        var pointer = FindResult(instructions, SpirvOp.AccessChain, pointerId);
        var register = FindResult(instructions, SpirvOp.Constant, pointer.Operands[^1]);
        return checked((int)register.Operands[2]);
    }

    private static ParsedSpirvInstruction FindValueDefinition(
        IReadOnlyList<ParsedSpirvInstruction> instructions,
        uint resultId) =>
        Assert.Single(
            instructions,
            item =>
                item.Operands.Length > 1 &&
                item.Operands[1] == resultId &&
                item.Opcode is SpirvOp.Bitcast or SpirvOp.Load or SpirvOp.Constant);

    private static ParsedSpirvInstruction FindResult(
        IReadOnlyList<ParsedSpirvInstruction> instructions,
        SpirvOp opcode,
        uint resultId) =>
        Assert.Single(
            instructions,
            item =>
                item.Opcode == opcode &&
                item.Operands.Length > 1 &&
                item.Operands[1] == resultId);

    private static IReadOnlyList<ParsedSpirvInstruction> ReadSpirvInstructions(
        byte[] spirv)
    {
        var instructions = new List<ParsedSpirvInstruction>();
        for (var offset = 5 * sizeof(uint); offset < spirv.Length;)
        {
            var instruction = BinaryPrimitives.ReadUInt32LittleEndian(
                spirv.AsSpan(offset));
            var wordCount = checked((int)(instruction >> 16));
            Assert.InRange(wordCount, 1, (spirv.Length - offset) / sizeof(uint));
            var operands = new uint[wordCount - 1];
            for (var operand = 0; operand < operands.Length; operand++)
            {
                operands[operand] = BinaryPrimitives.ReadUInt32LittleEndian(
                    spirv.AsSpan(offset + (operand + 1) * sizeof(uint)));
            }

            instructions.Add(
                new ParsedSpirvInstruction((SpirvOp)(ushort)instruction, operands));
            offset += wordCount * sizeof(uint);
        }

        return instructions;
    }

    private static void AssertCoordinateVectorWidth(
        IReadOnlyList<ParsedSpirvInstruction> instructions,
        SpirvOp operation,
        int coordinateOperand,
        uint expectedComponents)
    {
        var imageOperation = Assert.Single(
            instructions,
            item => item.Opcode == operation);
        var coordinateId = imageOperation.Operands[coordinateOperand];
        // A fetch from an array ends its coordinates with the clamped layer.
        var coordinate = Assert.Single(
            instructions,
            item =>
                item.Opcode is SpirvOp.CompositeConstruct or SpirvOp.CompositeInsert &&
                item.Operands.Length >= 2 &&
                item.Operands[1] == coordinateId);
        AssertVectorTypeWidth(
            instructions,
            coordinate.Operands[0],
            expectedComponents);
    }

    private static void AssertVectorTypeWidth(
        IReadOnlyList<ParsedSpirvInstruction> instructions,
        uint vectorTypeId,
        uint expectedComponents)
    {
        var vectorType = Assert.Single(
            instructions,
            item =>
                item.Opcode == SpirvOp.TypeVector &&
                item.Operands[0] == vectorTypeId);
        Assert.Equal(expectedComponents, vectorType.Operands[2]);
    }

    private readonly record struct ParsedSpirvInstruction(
        SpirvOp Opcode,
        uint[] Operands);
}
