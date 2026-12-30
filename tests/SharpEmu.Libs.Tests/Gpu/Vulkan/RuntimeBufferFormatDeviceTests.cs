// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.GnmMode.Shaders;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Vulkan;
using Xunit;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.Libs.Tests.Gpu.Vulkan;

// A compute program's formatted loads read the bound V#'s word 3 from shader data (one module for every format). For every
// format a buffer load decodes, and for format 0 (a null V#), each destination select and each element position (in
// range, misaligned, straddling the end, past it), the module reads what the module with that word baked in reads.
public sealed class RuntimeBufferFormatDeviceTests(HeadlessVulkanFixture fixture) : IClassFixture<HeadlessVulkanFixture>
{
    private const uint RangeBytes = 32;
    private const uint OutputBytes = 44;
    private static readonly uint[] Offsets = [0, 3, 24, 40, uint.MaxValue];
    private static readonly uint[] Selects =
    [
        DescriptorConstants.IdentityDestinationSelect,
        4 | (5 << 3) | (6 << 6) | (1 << 9),
        4 | (1 << 9),
        4 | (5 << 3) | (1 << 9),
        0,
        1 | (1 << 3) | (1 << 6) | (1 << 9),
        7 | (6 << 3) | (5 << 6) | (4 << 9),
    ];

    [Fact]
    public void FullRangeSignedNormalizedBufferDecodesBothEndpointsAndTheTwoCodesNearZero()
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan)) return;
        var program = Program(MoveScalar(0, 126, 1), MoveScalar(4, 127, 0), MoveVectorFromScalar(8, 0, 16),
            BufferAccess(16, "BufferLoadFormatXyzw", 8, dwords: 4, vectorData: 4, offsetEnabled: true),
            BufferAccess(24, "BufferStoreDwordx4", 12, dwords: 4, vectorData: 4), EndProgram(32));
        var frontend = new GcnShaderFrontend();
        var plan = ShaderResourcePlan.Extract(program, ShaderStage.Compute, 0, 0, 64, runtimeBufferFormats: true,
            decodeAdditionalBufferFormat: frontend.DecodeAdditionalBufferFormat);
        var resources = ResourceMaterializer.ApplyTo(plan, ResourceSpecialization.Default(plan.Info));
        var layout = BindingLayout.Allocate(resources.Info, BindingLayout.CollectUserDataRegisters(program, 0, 64),
            false, ShaderCompileRequest.RequiresFlattenedTable(plan, resources), false);
        var request = new ShaderCompileRequest(plan, resources, layout) { WaveSize = 64, LocalSizeX = 64 };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        using var harness = new ImageTestHarness(vulkan);
        using var runner = new LayoutComputeRunner(harness, request, shader.Spirv);
        var input = new byte[RangeBytes];
        new byte[] { 0, 0x80, 0xFF, 0xFF, 0, 0, 0xFF, 0x7F }.CopyTo(input, 0);
        var buffers = Buffers(runner, input);
        const uint legacyFormat = (12u << 15) | (6u << 12);
        var descriptor = GcnBufferDescriptor.Normalize([0x1000, 0, RangeBytes, legacyFormat | DescriptorConstants.IdentityDestinationSelect]);

        var values = Run(harness, runner, buffers, descriptor[3], 0);
        Assert.Equal(new[] { -1f, -1f / 65535, 1f / 65535, 1f }, Enumerable.Range(0, 4).Select(i => BitConverter.ToSingle(values, i * 4)));
        Assert.All(Run(harness, runner, buffers, descriptor[3], 40), value => Assert.Equal(0, value));
        harness.AssertNoValidationMessages();
    }

    [Fact]
    public void RuntimeFormatsReadWhatBakedFormatsRead()
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan)) return;
        // XYZW, then X (a single selected component), D16 XY (two halves in one register), XYZ and XY.
        var program = Program(MoveScalar(0, 126, 1), MoveScalar(4, 127, 0), MoveVectorFromScalar(8, 0, 16),
            BufferAccess(16, "BufferLoadFormatXyzw", 8, dwords: 4, vectorData: 4, offsetEnabled: true),
            BufferAccess(24, "BufferLoadFormatX", 8, vectorData: 8, offsetEnabled: true),
            BufferAccess(32, "BufferLoadFormatD16Xy", 8, vectorData: 9, offsetEnabled: true),
            BufferAccess(40, "BufferStoreDwordx4", 12, dwords: 4, vectorData: 4),
            BufferAccess(48, "BufferStoreDwordx2", 12, offset: 16, dwords: 2, vectorData: 8),
            BufferAccess(56, "BufferLoadFormatXyz", 8, dwords: 3, vectorData: 10, offsetEnabled: true),
            BufferAccess(64, "BufferLoadFormatXy", 8, dwords: 2, vectorData: 13, offsetEnabled: true),
            BufferAccess(72, "BufferStoreDwordx3", 12, offset: 24, dwords: 3, vectorData: 10),
            BufferAccess(80, "BufferStoreDwordx2", 12, offset: 36, dwords: 2, vectorData: 13), EndProgram(88));
        using var harness = new ImageTestHarness(vulkan);
        var runtime = Compile(program, null);
        Assert.Equal(0, runtime.Request.Resources.Info.Buffers[0].FormatSlot);
        var input = Enumerable.Range(0, (int)RangeBytes).Select(index => (byte)(index * 0x9D + 0x3C)).ToArray();
        input[4] = 0xFF;
        input[5] = 0x7F;
        input[13] = 0x80;
        var formats = Enumerable.Range(0, 128).Select(format => (uint)format)
            .Where(format => format == 0 || Gfx10UnifiedFormat.TryDecodeBuffer(format, out _, out _)).ToArray();
        var compared = 0;
        var mismatches = new List<string>();
        foreach (var format in formats)
        {
            foreach (var select in Selects)
            {
                var word3 = (format << 12) | select;
                var baked = Compile(program, (format, select));
                using var bakedRunner = new LayoutComputeRunner(harness, baked.Request, baked.Spirv);
                var bakedBuffers = Buffers(bakedRunner, input);
                // One runner per select: each dispatch takes a descriptor set from the runner's pool.
                using var runtimeRunner = new LayoutComputeRunner(harness, runtime.Request, runtime.Spirv);
                var runtimeBuffers = Buffers(runtimeRunner, input);
                foreach (var offset in Offsets)
                {
                    var expected = Run(harness, bakedRunner, bakedBuffers, word3, offset);
                    var actual = Run(harness, runtimeRunner, runtimeBuffers, word3, offset);
                    if (!SameValues(expected, actual))
                        mismatches.Add($"format {format} select 0x{select:X3} offset {offset}: baked {Convert.ToHexString(expected)} " +
                            $"runtime {Convert.ToHexString(actual)}");
                    compared++;
                }
            }
        }

        Assert.True(mismatches.Count == 0, $"{mismatches.Count} mismatches:\n" + string.Join('\n', mismatches.Take(60)));
        Assert.Equal(formats.Length * Selects.Length * Offsets.Length, compared);
        harness.AssertNoValidationMessages();
    }

    // Bit for bit, except that a NaN may come back as another NaN: Vulkan keeps no NaN payload through a float conversion,
    // and the driver folds the baked module's half round trip (D16 of a 16-bit float format) where the run-time one converts.
    private static bool SameValues(byte[] expected, byte[] actual)
    {
        for (var dword = 0; dword < expected.Length / 4; dword++)
        {
            var left = BitConverter.ToUInt32(expected, dword * 4);
            var right = BitConverter.ToUInt32(actual, dword * 4);
            if (left == right || (float.IsNaN(BitConverter.UInt32BitsToSingle(left)) && float.IsNaN(BitConverter.UInt32BitsToSingle(right))))
                continue;
            // The D16 register holds two halves.
            if (dword == 5 && SameHalf(left, right) && SameHalf(left >> 16, right >> 16))
                continue;
            return false;
        }

        return true;

        static bool SameHalf(uint left, uint right) => (ushort)left == (ushort)right ||
            (Half.IsNaN(BitConverter.UInt16BitsToHalf((ushort)left)) && Half.IsNaN(BitConverter.UInt16BitsToHalf((ushort)right)));
    }

    private static (ShaderCompileRequest Request, byte[] Spirv) Compile(Gen5ShaderProgram program, (uint Format, uint Select)? baked)
    {
        var plan = Extract(program, runtimeBufferFormats: true);
        var specialization = ResourceSpecialization.Default(plan.Info);
        if (baked is { } word)
        {
            plan.Info.Buffers[0].FormatSlot = -1;
            specialization.Buffers[0] = new BufferSpecialization(word.Format, word.Select);
        }

        var resources = ResourceMaterializer.ApplyTo(plan, specialization);
        var layout = BindingLayout.Allocate(resources.Info,
            BindingLayout.CollectUserDataRegisters(program, plan.UserDataBase, plan.UserDataCount, plan.Graph.ExcludedUserDataRegisters),
            BindingLayout.UsesGlobalDataShare(program), ShaderCompileRequest.RequiresFlattenedTable(plan, resources),
            BindingLayout.ReadsShaderBase(program));
        var request = new ShaderCompileRequest(plan, resources, layout) { WaveSize = 64, LocalSizeX = 64 };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        return (request, shader.Spirv);
    }

    private static Dictionary<DescriptorBindingKind, GpuBuffer[]> Buffers(LayoutComputeRunner runner, byte[] input) =>
        new() { [DescriptorBindingKind.Buffers] = [runner.CreateBuffer(input), runner.CreateBuffer(OutputBytes)] };

    private static byte[] Run(ImageTestHarness harness, LayoutComputeRunner runner, Dictionary<DescriptorBindingKind, GpuBuffer[]> buffers,
        uint word3, uint offset)
    {
        var registers = new uint[256];
        registers[10] = RangeBytes;
        registers[11] = word3;
        registers[14] = OutputBytes;
        registers[16] = offset;
        var output = buffers[DescriptorBindingKind.Buffers][1];
        output.Write(0, new byte[OutputBytes]);
        uint[][] descriptors = [[0, 0, RangeBytes, word3], [0, 0, OutputBytes, 0]];
        harness.Run(() => runner.Dispatch(registers, buffers, 1, bufferDescriptors: descriptors));
        return runner.ReadBack(output, 0, OutputBytes);
    }
}
