// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Tests.Resources;
using SharpEmu.ShaderCompiler.Vulkan;
using Xunit;

namespace SharpEmu.ShaderCompiler.Tests;

public sealed class Gen5PixelOutputMappingTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PixelEarlyDepthControlsFragmentTestOrdering(bool earlyDepth)
    {
        var code = CompilePixelProgram(Gen5ColorComponentMapping.Identity, earlyDepth: earlyDepth);
        Assert.Equal(earlyDepth, ReadInstructions(code).Any(instruction =>
            instruction.Opcode == SpirvOp.ExecutionMode &&
            instruction.Operands[1] == (uint)SpirvExecutionMode.EarlyFragmentTests));
        ValidateDepthModule(code);
    }

    [Theory]
    [InlineData(true, 1u, 8u, true)]
    [InlineData(true, 3u, 8u, true)]
    [InlineData(false, 1u, 8u, false)]
    [InlineData(true, 0u, 8u, false)]
    [InlineData(true, 4u, 8u, false)]
    [InlineData(true, 1u, 9u, false)]
    public void DepthExportRequiresEnabledDepthComponent(bool enabled, uint mask, uint target, bool expected)
    {
        var code = CompilePixelProgram(Gen5ColorComponentMapping.Identity,
            enableMask: mask, target: target, outputs: [], depthExportEnable: enabled,
            prefix: [ResourceTestProgram.Sop1(0, "SMovB64", 126, Gen5Operand.Scalar(0))]);
        var instructions = ReadInstructions(code);
        var depth = instructions.Where(instruction => instruction.Opcode == SpirvOp.Decorate &&
            instruction.Operands.Length == 3 && instruction.Operands[1] == (uint)SpirvDecoration.BuiltIn &&
            instruction.Operands[2] == (uint)SpirvBuiltIn.FragDepth).ToArray();
        Assert.Equal(expected ? 1 : 0, depth.Length);
        Assert.Equal(expected, instructions.Any(instruction => instruction.Opcode == SpirvOp.ExecutionMode &&
            instruction.Operands[1] == (uint)SpirvExecutionMode.DepthReplacing));
        if (expected)
        {
            var variable = depth[0].Operands[0];
            var stores = instructions.Where(instruction => instruction.Opcode == SpirvOp.Store &&
                instruction.Operands[0] == variable).ToArray();
            Assert.Equal(2, stores.Length);
            var selected = Assert.Single(instructions, instruction => instruction.Opcode == SpirvOp.Select &&
                instruction.Operands[1] == stores[1].Operands[1]);
            Assert.Contains(instructions, instruction => instruction.Opcode == SpirvOp.Load &&
                instruction.Operands[1] == selected.Operands[4] && instruction.Operands[2] == variable);
            Assert.Contains(instructions, instruction => instruction.Opcode == SpirvOp.INotEqual &&
                instruction.Operands[1] == selected.Operands[2]);
            Assert.Contains(instructions, instruction => instruction.Opcode == SpirvOp.Kill);
        }
        ValidateDepthModule(code);
    }

    // Without VK_EXT_shader_stencil_export (supported false) the program exports no reference and needs no stencil export
    // capability.
    [Theory]
    [InlineData(true, 2u, false, true, true)]
    [InlineData(true, 3u, true, true, true)]
    [InlineData(true, 1u, false, true, false)]
    [InlineData(false, 2u, false, true, false)]
    [InlineData(true, 2u, false, false, false)]
    [InlineData(true, 3u, true, false, false)]
    public void StencilReferenceUsesTheEnabledMrtzChannel(bool enabled, uint mask, bool compressed, bool supported, bool expected)
    {
        var code = CompilePixelProgram(Gen5ColorComponentMapping.Identity, enableMask: mask, target: 8,
            outputs: [], stencilRefExportEnable: enabled, compressed: compressed, stencilExportSupported: supported);
        Assert.Equal(expected, new SpirvModuleInspector(code).Capabilities.Contains((uint)SpirvCapability.StencilExportExt));
        var instructions = ReadInstructions(code);
        var variable = instructions.SingleOrDefault(i => i.Opcode == SpirvOp.Decorate &&
            i.Operands[1] == (uint)SpirvDecoration.BuiltIn && i.Operands[2] == (uint)SpirvBuiltIn.FragStencilRefExt);
        Assert.Equal(expected, variable.Operands != null);
        Assert.Equal(expected, instructions.Any(i => i.Opcode == SpirvOp.ExecutionMode &&
            i.Operands[1] == (uint)SpirvExecutionMode.StencilRefReplacingExt));
        if (expected)
        {
            var id = variable.Operands![0];
            Assert.Contains(instructions, i => i.Opcode == SpirvOp.Store && i.Operands[0] == id);
        }
        ValidateDepthModule(code);
    }

    private static void ValidateDepthModule(byte[] code)
    {
        var sdk = Environment.GetEnvironmentVariable("VULKAN_SDK");
        if (string.IsNullOrEmpty(sdk)) return;
        var executable = Path.Combine(sdk, OperatingSystem.IsWindows() ? "Bin/spirv-val.exe" : "bin/spirv-val");
        Assert.True(File.Exists(executable), executable);
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, code);
            var start = new ProcessStartInfo(executable)
            {
                UseShellExecute = false,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            start.ArgumentList.Add("--target-env");
            start.ArgumentList.Add("vulkan1.2");
            start.ArgumentList.Add(path);
            using var process = Process.Start(start)!;
            var error = process.StandardError.ReadToEnd();
            process.WaitForExit();
            Assert.True(process.ExitCode == 0, error);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData(Gen5PixelOutputKind.Uint, 3u)]
    [InlineData(Gen5PixelOutputKind.Uint, 12u)]
    [InlineData(Gen5PixelOutputKind.Uint, 15u)]
    [InlineData(Gen5PixelOutputKind.Sint, 3u)]
    [InlineData(Gen5PixelOutputKind.Sint, 12u)]
    [InlineData(Gen5PixelOutputKind.Sint, 15u)]
    public void CompressedIntegerExportExtractsFieldsAndPreservesDisabledComponents(
        Gen5PixelOutputKind kind, uint enableMask)
    {
        var request = CompressedPixelRequest(kind, enableMask);
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        var instructions = ReadInstructions(shader.Spirv);
        var constants = instructions.Where(instruction => instruction.Opcode == SpirvOp.Constant)
            .ToDictionary(instruction => instruction.Operands[1], instruction => instruction.Operands[2]);
        var signed = kind == Gen5PixelOutputKind.Sint;
        var extracts = instructions.Where(instruction => instruction.Opcode ==
            (signed ? SpirvOp.BitFieldSExtract : SpirvOp.BitFieldUExtract)).ToArray();
        var enabledComponents = Enumerable.Range(0, 4)
            .Where(component => (enableMask & (1u << component)) != 0).ToArray();
        Assert.Equal(enabledComponents.Length, extracts.Length);
        for (var index = 0; index < extracts.Length; index++)
        {
            var extract = extracts[index];
            var component = enabledComponents[index];
            Assert.Equal((uint)(component & 1) * 16, constants[extract.Operands[3]]);
            Assert.Equal(16u, constants[extract.Operands[4]]);
            var integerType = Assert.Single(instructions, instruction =>
                instruction.Opcode == SpirvOp.TypeInt && instruction.Operands[0] == extract.Operands[0]);
            Assert.Equal([32u, signed ? 1u : 0u], integerType.Operands[1..]);
            var packedValue = extract.Operands[2];
            if (signed)
            {
                packedValue = Assert.Single(instructions, instruction =>
                    instruction.Opcode == SpirvOp.Bitcast && instruction.Operands[1] == packedValue).Operands[2];
            }
            var load = Assert.Single(instructions, instruction =>
                instruction.Opcode == SpirvOp.Load && instruction.Operands[1] == packedValue);
            var name = Assert.Single(instructions, instruction =>
                instruction.Opcode == SpirvOp.Name && instruction.Operands[0] == load.Operands[2]);
            Assert.Equal($"v{component >> 1}", DecodeString(name.Operands[1..]));
        }
        Assert.DoesNotContain(instructions, instruction => instruction.Opcode is SpirvOp.ConvertFToU or SpirvOp.ConvertFToS);
        Assert.DoesNotContain(instructions, instruction => instruction.Opcode == SpirvOp.ExtInst && instruction.Operands[3] == 62);
        var preserved = instructions.Where(instruction => instruction.Opcode == SpirvOp.CompositeExtract)
            .Select(instruction => instruction.Operands[^1]).ToArray();
        Assert.Equal(Enumerable.Range(0, 4).Where(component => (enableMask & (1u << component)) == 0)
            .Select(component => (uint)component), preserved);
    }

    [Fact]
    public void CompressedFloatExportStillUnpacksHalfFloats()
    {
        var request = CompressedPixelRequest(Gen5PixelOutputKind.Float, 15);
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        var instructions = ReadInstructions(shader.Spirv);
        Assert.Equal(2, instructions.Count(instruction =>
            instruction.Opcode == SpirvOp.ExtInst && instruction.Operands[3] == 62));
    }

    // SPI_SHADER_COL_FORMAT decides what a compressed export carries: two halves, or two normalized
    // 16-bit values (an engine packs integer bits into a UNORM16 target this way).
    [Theory]
    [InlineData(Gen5PixelExportFormat.Unorm16)]
    [InlineData(Gen5PixelExportFormat.Snorm16)]
    public void CompressedNormalizedExportDecodesTheIntegerFields(Gen5PixelExportFormat format)
    {
        var request = CompressedPixelRequest(Gen5PixelOutputKind.Float, 15, format);
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        var instructions = ReadInstructions(shader.Spirv);
        Assert.DoesNotContain(instructions, i => i.Opcode == SpirvOp.ExtInst && i.Operands[3] is 60 or 61 or 62);
        Assert.Contains(instructions, i => i.Opcode == SpirvOp.BitFieldUExtract);
        var precise = instructions.Where(i => i.Opcode == SpirvOp.Decorate && i.Operands[1] == (uint)SpirvDecoration.NoContraction)
            .Select(i => i.Operands[0]).ToHashSet();
        var products = instructions.Where(i => i.Opcode == SpirvOp.FMul && precise.Contains(i.Operands[1]))
            .Select(i => i.Operands[1]).ToHashSet();
        Assert.Contains(instructions, i => i.Opcode == SpirvOp.FAdd && precise.Contains(i.Operands[1])
            && products.Contains(i.Operands[2]) && products.Contains(i.Operands[3]) && i.Operands[2] != i.Operands[3]);
        var snormMaximum = instructions.Where(i => i.Opcode == SpirvOp.Constant && i.Operands.Length == 3 && i.Operands[2] == 32767)
            .Select(i => i.Operands[1]).ToHashSet();
        var clampsMagnitude = instructions.Any(i => i.Opcode == SpirvOp.ExtInst && i.Operands[3] == 38 && snormMaximum.Contains(i.Operands[^1]));
        Assert.Equal(format == Gen5PixelExportFormat.Snorm16, clampsMagnitude);
    }

    [Theory]
    [InlineData(0u, 1u, true)]
    [InlineData(1u, 1u, false)]
    [InlineData(0u, 2u, false)]
    public void DualSourceExportsShareLocationWithDistinctIndices(uint location, uint blendIndex, bool valid)
    {
        var exports = Enumerable.Range(0, 2).Select(index => new Gen5ShaderInstruction(
            (uint)index * 8, Gen5ShaderEncoding.Exp, "Exp", [],
            [Gen5Operand.Vector(0), Gen5Operand.Vector(1), Gen5Operand.Vector(2), Gen5Operand.Vector(3)],
            [], new Gen5ExportControl((uint)index, 15, true, index == 1, true))).ToArray();
        var program = ResourceTestProgram.Program([.. exports, ResourceTestProgram.EndProgram(16)]);
        var (plan, resources, layout) = ResourceTestProgram.Prepare(program, ShaderStage.Pixel);
        var request = new ShaderCompileRequest(plan, resources, layout)
        {
            PixelOutputs = [new(0, 0, Gen5PixelOutputKind.Float),
                new(1, location, Gen5PixelOutputKind.Float) { Index = blendIndex }],
        };
        Assert.Equal(valid, Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error));
        if (!valid) return;
        var instructions = ReadInstructions(shader.Spirv);
        var secondary = Assert.Single(instructions, instruction => instruction.Opcode == SpirvOp.Decorate &&
            instruction.Operands[1] == (uint)SpirvDecoration.Index && instruction.Operands[2] == 1).Operands[0];
        Assert.Contains(instructions, instruction => instruction.Opcode == SpirvOp.Decorate &&
            instruction.Operands.SequenceEqual(new uint[] { secondary, (uint)SpirvDecoration.Location, 0 }));
        Assert.True(instructions.Count(instruction => instruction.Opcode == SpirvOp.Store &&
            instruction.Operands[0] == secondary) >= 2, error);
        ValidateDepthModule(shader.Spirv);
    }

    private static ShaderCompileRequest CompressedPixelRequest(Gen5PixelOutputKind kind, uint enableMask,
        Gen5PixelExportFormat format = Gen5PixelExportFormat.Float16)
    {
        var export = new Gen5ShaderInstruction(
            0, Gen5ShaderEncoding.Exp, "Exp", [],
            [Gen5Operand.Vector(0), Gen5Operand.Vector(1), Gen5Operand.Vector(2), Gen5Operand.Vector(3)],
            [], new Gen5ExportControl(0, enableMask, true, true, true));
        var program = ResourceTestProgram.Program(export, ResourceTestProgram.EndProgram(8));
        var (plan, resources, layout) = ResourceTestProgram.Prepare(program, ShaderStage.Pixel);
        return new ShaderCompileRequest(plan, resources, layout)
        {
            PixelOutputs = [new(0, 0, kind) { ExportFormat = format }],
        };
    }

    [Theory]
    [InlineData(0u, 7u, false)]
    [InlineData(1u, 2u, false)]
    [InlineData(0u, 0u, false)]
    [InlineData(1u, 0u, true)]
    [InlineData(0u, 1u, true)]
    public void EmitterRequiresUniqueContiguousHostLocations(uint firstLocation, uint secondLocation, bool valid)
    {
        var program = ResourceTestProgram.Program(ResourceTestProgram.EndProgram(0));
        var (plan, resources, layout) = ResourceTestProgram.Prepare(program, ShaderStage.Pixel, userDataCount: 0);
        var request = new ShaderCompileRequest(plan, resources, layout)
        {
            PixelOutputs =
            [
                new(0, firstLocation, Gen5PixelOutputKind.Float),
                new(3, secondLocation, Gen5PixelOutputKind.Float),
            ],
        };
        Assert.Equal(valid, Gen5SpirvTranslator.TryCompileProgram(request, out _, out var spirvError));
        if (!valid)
        {
            Assert.Contains("host locations", spirvError);
        }
    }

    [Fact]
    public void IdentityOutputDoesNotAddComponentShuffle()
    {
        var instructions = ReadInstructions(
            CompilePixelProgram(Gen5ColorComponentMapping.Identity));

        Assert.DoesNotContain(
            instructions,
            instruction => instruction.Opcode == SpirvOp.VectorShuffle);
    }

    [Fact]
    public void BgraOutputShufflesGuestComponentsToPhysicalOrder()
    {
        var instructions = ReadInstructions(
            CompilePixelProgram(new Gen5ColorComponentMapping(0xC6)));
        var shuffle = Assert.Single(
            instructions,
            instruction => instruction.Opcode == SpirvOp.VectorShuffle);

        Assert.Equal([2u, 1u, 0u, 3u], shuffle.Operands[^4..]);
    }

    [Fact]
    public void BgraPartialExportPreservesPhysicalComponents()
    {
        var instructions = ReadInstructions(
            CompilePixelProgram(new Gen5ColorComponentMapping(0xC6), enableMask: 0x1));
        var preservedComponents = instructions
            .Where(instruction => instruction.Opcode == SpirvOp.CompositeExtract)
            .Select(instruction => instruction.Operands[^1])
            .ToArray();

        Assert.Equal([1u, 0u, 3u], preservedComponents);
    }

    [Fact]
    public void NullValidMaskExportControlsFragmentValidity()
    {
        var instructions = ReadInstructions(
            CompilePixelProgram(
                Gen5ColorComponentMapping.Identity,
                target: 9,
                outputs: [],
                suffix: [ResourceTestProgram.Sop1(8, "SMovB64", 126, ResourceTestProgram.Operand(0))]));
        var validMaskName = Assert.Single(
            instructions,
            instruction =>
                instruction.Opcode == SpirvOp.Name &&
                DecodeString(instruction.Operands[1..]) == "pixelValidMaskActive");
        var validMaskVariable = validMaskName.Operands[0];

        var stores = instructions.Where(instruction => instruction.Opcode == SpirvOp.Store &&
            instruction.Operands[0] == validMaskVariable).ToArray();
        Assert.Equal(2, stores.Length);
        var merged = Assert.Single(instructions, instruction => instruction.Opcode == SpirvOp.Phi &&
            instruction.Operands[2..].Contains(stores[1].Operands[1]));
        Assert.Contains(stores[0].Operands[1], merged.Operands[2..]);
        var finalBranch = instructions.Last(instruction => instruction.Opcode == SpirvOp.BranchConditional);
        Assert.Contains(instructions, instruction => instruction.Opcode == SpirvOp.INotEqual &&
            instruction.Operands[1] == finalBranch.Operands[0] && instruction.Operands[2] == merged.Operands[1]);
        Assert.Contains(
            instructions,
            instruction => instruction.Opcode == SpirvOp.Kill);
    }

    [Fact]
    public void PixelWaveMaskControlUsesSubgroupBallot()
    {
        var moveVcc = new Gen5ShaderInstruction(
            0,
            Gen5ShaderEncoding.Sop1,
            "SMovB64",
            [0u],
            [Gen5Operand.Scalar(106)],
            [Gen5Operand.Scalar(0)],
            null);
        var instructions = ReadInstructions(
            CompilePixelProgram(
                Gen5ColorComponentMapping.Identity,
                prefix: [moveVcc]));

        Assert.Contains(
            instructions,
            instruction =>
                instruction.Opcode == SpirvOp.Capability &&
                instruction.Operands[0] ==
                    (uint)SpirvCapability.GroupNonUniformBallot);
        var subgroupBuiltIn = Assert.Single(
            instructions,
            instruction =>
                instruction.Opcode == SpirvOp.Decorate &&
                instruction.Operands.Length >= 3 &&
                instruction.Operands[1] == (uint)SpirvDecoration.BuiltIn &&
                instruction.Operands[2] ==
                    (uint)SpirvBuiltIn.SubgroupLocalInvocationId);
        Assert.Contains(
            instructions,
            instruction =>
                instruction.Opcode == SpirvOp.Decorate &&
                instruction.Operands.Length >= 2 &&
                instruction.Operands[0] == subgroupBuiltIn.Operands[0] &&
                instruction.Operands[1] == (uint)SpirvDecoration.Flat);
    }

    [Fact]
    public void PixelWaveMaskControlCanDisableGraphicsSubgroups()
    {
        var moveVcc = new Gen5ShaderInstruction(
            0,
            Gen5ShaderEncoding.Sop1,
            "SMovB64",
            [0u],
            [Gen5Operand.Scalar(106)],
            [Gen5Operand.Scalar(0)],
            null);
        var instructions = ReadInstructions(
            CompilePixelProgram(
                Gen5ColorComponentMapping.Identity,
                prefix: [moveVcc],
                enableGraphicsSubgroupOperations: false));

        Assert.DoesNotContain(
            instructions,
            instruction =>
                instruction.Opcode == SpirvOp.Capability &&
                instruction.Operands[0] ==
                    (uint)SpirvCapability.GroupNonUniformBallot);
        Assert.DoesNotContain(
            instructions,
            instruction =>
                instruction.Opcode == SpirvOp.Decorate &&
                instruction.Operands.Length >= 3 &&
                instruction.Operands[1] == (uint)SpirvDecoration.BuiltIn &&
                instruction.Operands[2] ==
                    (uint)SpirvBuiltIn.SubgroupLocalInvocationId);
    }

    private static byte[] CompilePixelProgram(
        Gen5ColorComponentMapping componentMapping,
        uint enableMask = 0xF,
        uint target = 0,
        IReadOnlyList<Gen5PixelOutputBinding>? outputs = null,
        IReadOnlyList<Gen5ShaderInstruction>? prefix = null,
        bool enableGraphicsSubgroupOperations = true,
        bool depthExportEnable = false,
        IReadOnlyList<Gen5ShaderInstruction>? suffix = null,
        bool earlyDepth = false, bool stencilRefExportEnable = false, bool compressed = false, bool stencilExportSupported = true)
    {
        var prefixInstructions = prefix ?? [];
        var suffixInstructions = suffix ?? [];
        var export = new Gen5ShaderInstruction(
            (uint)(prefixInstructions.Count * sizeof(uint)),
            Gen5ShaderEncoding.Exp,
            "Exp",
            [],
            [
                Gen5Operand.Vector(0),
                Gen5Operand.Vector(1),
                Gen5Operand.Vector(2),
                Gen5Operand.Vector(3),
            ],
            [],
            new Gen5ExportControl(target, enableMask, compressed, true, true));
        var end = new Gen5ShaderInstruction(
            (uint)((prefixInstructions.Count + suffixInstructions.Count + 2) * sizeof(uint)),
            Gen5ShaderEncoding.Sopp,
            "SEndpgm",
            [0xBF810000],
            [],
            [],
            null);
        var program = new Gen5ShaderProgram(0x1_0000_D000, [.. prefixInstructions, export, .. suffixInstructions, end]);
        var (plan, resources, layout) = ResourceTestProgram.Prepare(program, ShaderStage.Pixel, userDataCount: 0);
        var request = new ShaderCompileRequest(plan, resources, layout)
        {
            PixelOutputs = outputs ?? [new Gen5PixelOutputBinding(
                    0,
                    0,
                    Gen5PixelOutputKind.Float,
                    componentMapping)],
            EnableGraphicsSubgroupOperations = enableGraphicsSubgroupOperations,
            PixelDepthExportEnable = depthExportEnable,
            PixelStencilRefExportEnable = stencilRefExportEnable,
            SupportsShaderStencilExport = stencilExportSupported,
            PixelEarlyDepth = earlyDepth,
        };

        Assert.True(
            Gen5SpirvTranslator.TryCompileProgram(
                request,
                out var shader,
                out var error),
            error);
        return shader.Spirv;
    }

    private static string DecodeString(ReadOnlySpan<uint> words)
    {
        var bytes = new byte[words.Length * sizeof(uint)];
        for (var index = 0; index < words.Length; index++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(
                bytes.AsSpan(index * sizeof(uint)),
                words[index]);
        }

        return Encoding.UTF8.GetString(bytes).TrimEnd('\0');
    }

    private static IReadOnlyList<ParsedInstruction> ReadInstructions(byte[] spirv)
    {
        var instructions = new List<ParsedInstruction>();
        for (var offset = 5 * sizeof(uint); offset < spirv.Length;)
        {
            var header = BinaryPrimitives.ReadUInt32LittleEndian(spirv.AsSpan(offset));
            var wordCount = checked((int)(header >> 16));
            Assert.InRange(wordCount, 1, (spirv.Length - offset) / sizeof(uint));
            var operands = new uint[wordCount - 1];
            for (var index = 0; index < operands.Length; index++)
            {
                operands[index] = BinaryPrimitives.ReadUInt32LittleEndian(
                    spirv.AsSpan(offset + (index + 1) * sizeof(uint)));
            }

            instructions.Add(new ParsedInstruction((SpirvOp)(ushort)header, operands));
            offset += wordCount * sizeof(uint);
        }

        return instructions;
    }

    private readonly record struct ParsedInstruction(
        SpirvOp Opcode,
        uint[] Operands);
}
