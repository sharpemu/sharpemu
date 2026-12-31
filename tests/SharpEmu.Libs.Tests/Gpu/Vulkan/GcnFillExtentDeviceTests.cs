// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using System.Runtime.InteropServices;
using SharpEmu.GnmMode.Shaders;
using SharpEmu.HLE;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Evaluation;
using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Tests.Evaluation;
using SharpEmu.ShaderCompiler.Vulkan;
using Xunit;
using static SharpEmu.ShaderCompiler.Tests.Evaluation.EvaluationTestSupport;

namespace SharpEmu.Libs.Tests.Gpu.Vulkan;

public sealed class GcnFillExtentDeviceTests(HeadlessVulkanFixture fixture) : IClassFixture<HeadlessVulkanFixture>
{
    private const byte Untouched = 0xCD;
    private const uint GuardBytes = 256;
    private const uint UserDataCount = 12;
    private static readonly uint[] Load = [0x8F01860C, 0x4A060001, 0xC2880900];
    private static readonly uint[] Move = [0xBF8C007F, 0x7E080210, 0x7E0A0211, 0x7E0C0212, 0x7E0E0213];

    public enum FillKernel
    {
        OneRun,
        MaskedRuns,
        SubtractedRuns,
    }

    private static uint[] Words(FillKernel kernel) => kernel switch
    {
        FillKernel.OneRun => [.. Load, .. Move, 0xE01C2000, 0x80010403, 0xBF810000],
        FillKernel.MaskedRuns =>
            [.. Load, 0x2C100686, 0x361206BF, 0x34101087, 0x4A061109, .. Move, 0x4A1406C0, 0xE01C2000, 0x80010403, 0xE01C2000, 0x8001040A, 0xBF810000],
        _ =>
            [.. Load, 0x2C100686, 0x4C121080, 0x34121286, 0x4A121303, 0x34101087, 0x4A061109, .. Move, 0x4A1406C0, 0xE01C2000, 0x80010403, 0xE01C2000, 0x8001040A,
                0xBF810000],
    };

    private static uint RunThreads(FillKernel kernel) => kernel == FillKernel.OneRun ? 64u : 128u;

    private static uint[] Floats(float x, float y, float z, float w) => [Bits(x), Bits(y), Bits(z), Bits(w)];

    private static uint Bits(float value) => BitConverter.SingleToUInt32Bits(value);

    private static readonly uint[][] FloatValues =
    [
        Floats(0, 0, 0, 0), Floats(1, 1, 1, 1), Floats(0.5f, 0.25f, 0.75f, 1), Floats(-0.3f, 0.3f, 1.5f, -2), Floats(0.0019607844f, 0.50196081f, 65520, 1e-3f),
        Floats(-70000, 1e6f, 0.33333334f, 65504), Floats(float.PositiveInfinity, float.NaN, -0f, 1e-7f), Floats(1.9990234f, 0.12494f, 3.9999f, 6.1e-5f),
    ];

    private static readonly uint[][] IntegerValues = [[0, 0, 0, 0], [1, 2, 3, 4], [uint.MaxValue, 0x80000000, 0x7FFFFFFF, 300], [0x1234, 0x7F, 0x80, 0xFFFFFF80]];

    private static readonly uint[] SharedFormats = [(1 << 3) | 4, (10 << 3) | 0, (12 << 3) | 7, (6 << 3) | 7, (14 << 3) | 7];

    [Theory]
    [InlineData(FillKernel.OneRun)]
    [InlineData(FillKernel.MaskedRuns)]
    [InlineData(FillKernel.SubtractedRuns)]
    public void TheExtentAndItsWords_AreWhatTheDeviceWrites(FillKernel kernel)
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan)) return;
        var program = Decode(Words(kernel));
        var stores = Gen5EvaluableProgram.Create(program);
        Assert.True(Gen5WriteExtentAnalysis.MayBound(stores));
        using var harness = new ImageTestHarness(vulkan);
        var formats = kernel == FillKernel.OneRun ? Enumerable.Range(8, 120).Select(static format => (uint)format) : SharedFormats;
        var encoded = 0;
        foreach (var format in formats)
        {
            uint[] words = [0, 0, 0, (format << 12) | DescriptorConstants.IdentityDestinationSelect];
            if (!GcnBufferDescriptor.TryNormalize(words) || Gen5StoredElement.WholeBytes((words[3] >> 12) & 0x7F, 4) is not (> 0 and var stride)) continue;
            encoded += CompareFormat(harness, kernel, program, stores, format, stride);
        }

        Assert.True(encoded > (kernel == FillKernel.OneRun ? 150 : 40), $"only {encoded} fills were encoded");
        harness.AssertNoValidationMessages();
    }

    private static int CompareFormat(ImageTestHarness harness, FillKernel kernel, Gen5ShaderProgram program, Gen5EvaluableProgram stores, uint format, uint stride)
    {
        const uint groups = 3;
        var threads = groups * RunThreads(kernel);
        var number = format & 7;
        var encoded = 0;
        LayoutComputeRunner? runner = null;
        ShaderCompileRequest? request = null;
        try
        {
            foreach (var records in (uint[])[threads, threads - 24, threads + 40])
            {
                foreach (var value in number is 4 or 5 ? IntegerValues : FloatValues)
                {
                    var memory = new EvaluationMemory();
                    memory.WriteWords(ControlAddress, value);
                    uint[] userData = [0, 0, 0, 0, (uint)DestinationAddress, stride << 16, records, (format << 12) | DescriptorConstants.IdentityDestinationSelect,
                        (uint)ControlAddress, 16u << 16, 1, (14u << 15) | (7u << 12) | DescriptorConstants.IdentityDestinationSelect];
                    var extent = Gen5WriteExtentAnalysis.Resolve(stores, Request(userData, groups), memory);
                    var name = $"{kernel} format {format >> 3}/{number} records {records} value {string.Join(' ', value.Select(static word => word.ToString("X8")))}";
                    Assert.True(extent.Dense, $"{name}: {extent.Refusal} {extent.Loss}");
                    Assert.Equal((DestinationAddress, (ulong)Math.Min(records, threads) * stride), (extent.Address, extent.ByteCount));
                    var compiled = Compile(program, userData, memory, out var descriptors);
                    if (runner is null)
                    {
                        request = compiled;
                        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
                        runner = new LayoutComputeRunner(harness, request, shader.Spirv);
                    }

                    var written = Run(harness, runner, request!, descriptors, userData, value, groups, records * stride);
                    Assert.Equal(-1, written.AsSpan((int)extent.ByteCount).IndexOfAnyExcept(Untouched));
                    if (extent.Fill is not { } fill) continue;
                    encoded++;
                    var words = MemoryMarshal.Cast<byte, uint>(written.AsSpan(0, (int)extent.ByteCount));
                    for (var index = 0; index < words.Length; index++)
                    {
                        Assert.True(words[index] == fill[index % fill.Length], $"{name}: word {index} is {words[index]:X8}, not {fill[index % fill.Length]:X8}");
                    }
                }
            }
        }
        finally
        {
            runner?.Dispose();
        }

        return encoded;
    }

    [Fact]
    public void ARunThatSkipsRecords_IsBoundedButNotDense()
    {
        uint[] words = [.. Load, 0x2C100686, 0x361206BF, 0x34101087, 0x4A061109, .. Move, 0xE01C2000, 0x80010403, 0xBF810000];
        var stores = Gen5EvaluableProgram.Create(Decode(words));

        var extent = Gen5WriteExtentAnalysis.Resolve(stores, Request(RgbaHalfFill(1000), 3), new EvaluationMemory());

        Assert.Equal(Gen5WriteExtentRefusal.None, extent.Refusal);
        Assert.Equal(Gen5WriteExtentLoss.Sparse, extent.Loss);
        Assert.Equal((DestinationAddress, (2ul * 128 + 64) * 8), (extent.Address, extent.ByteCount));
    }

    [Fact]
    public void ADescriptorTheFrontendRefuses_HasNoExtent()
    {
        var stores = Gen5EvaluableProgram.Create(Decode(Words(FillKernel.OneRun)));
        var userData = RgbaHalfFill(1000);
        userData[5] |= 1u << 31;

        Assert.Equal(Gen5WriteExtentRefusal.Descriptor, Gen5WriteExtentAnalysis.Resolve(stores, Request(userData, 3), new EvaluationMemory()).Refusal);
    }

    private static uint[] RgbaHalfFill(uint records) =>
        [0, 0, 0, 0, (uint)DestinationAddress, 8u << 16, records, (12u << 15) | (7u << 12) | DescriptorConstants.IdentityDestinationSelect,
            (uint)ControlAddress, 16u << 16, 1, (14u << 15) | (7u << 12) | DescriptorConstants.IdentityDestinationSelect];

    private static Gen5DispatchRequest Request(uint[] userData, uint groups) => new()
    {
        UserData = userData,
        SystemRegisters = new Gen5ComputeSystemRegisters(UserDataCount, null, null, null),
        ThreadsX = 64,
        GroupsX = groups,
        WaveSize = 64,
        NormalizeBuffer = GcnBufferDescriptor.TryNormalize,
        ExactBufferBounds = true,
    };

    private static Gen5ShaderProgram Decode(uint[] words)
    {
        Assert.True(GcnShaderDecoder.TryDecode(new CodeMemory(words), CodeMemory.Address, (uint)words.Length * sizeof(uint), out var raw, out var error), error);
        Assert.True(GcnStorageImageLowering.TryLower(raw, out var program, out error), error);
        return program;
    }

    private static ShaderCompileRequest Compile(Gen5ShaderProgram program, uint[] userData, EvaluationMemory memory, out IReadOnlyList<uint[]> descriptors)
    {
        var plan = ShaderResourcePlan.Extract(program, ShaderStage.Compute, 0xBB128, 0, UserDataCount,
            normalizeBufferDescriptor: GcnBufferDescriptor.Normalize, normalizeImageDescriptor: GcnImageDescriptor.Normalize);
        var snapshot = new ResourceSnapshot();
        var specialization = new ResourceSpecialization();
        GuestWordReader read = (ulong address, out uint word) =>
        {
            Span<byte> bytes = stackalloc byte[sizeof(uint)];
            var held = memory.TryRead(address, bytes);
            word = held ? BinaryPrimitives.ReadUInt32LittleEndian(bytes) : 0;
            return held;
        };
        var inputs = new ResourceRuntimeInputs { UserData = userData, ReadMemory = read, ReadCleanMemory = read };
        Assert.True(ResourceMaterializer.Materialize(plan, inputs, ref snapshot, ref specialization, out var failure), failure.ToString());
        descriptors = snapshot.Buffers;
        var resources = ResourceMaterializer.ApplyTo(plan, specialization);
        var layout = BindingLayout.Allocate(resources.Info, BindingLayout.CollectUserDataRegisters(program, 0, UserDataCount), false,
            ShaderCompileRequest.RequiresFlattenedTable(plan, resources), false, 0, usesBufferLengths: true);
        return new ShaderCompileRequest(plan, resources, layout)
        {
            LocalSizeX = 64, WaveSize = 64, HostComputeSubgroup32 = true,
            ComputeSystemRegisters = new Gen5ComputeSystemRegisters(UserDataCount, null, null, null),
        };
    }

    private static byte[] Run(ImageTestHarness harness, LayoutComputeRunner runner, ShaderCompileRequest request, IReadOnlyList<uint[]> descriptors, uint[] userData,
        uint[] value, uint groups, uint range)
    {
        var size = Math.Max(range, groups * 128 * 16) + GuardBytes;
        var initial = new byte[size];
        Array.Fill(initial, Untouched);
        var destination = runner.CreateBuffer(initial);
        var constants = runner.CreateBuffer(MemoryMarshal.AsBytes<uint>(value));
        static bool IsDestination(uint[] words) => words[0] == (uint)DestinationAddress;
        var registers = new uint[256];
        userData.CopyTo(registers, 0);
        harness.Run(() => runner.Dispatch(registers,
            new Dictionary<DescriptorBindingKind, GpuBuffer[]>
            {
                [DescriptorBindingKind.Buffers] = [.. descriptors.Select(words => IsDestination(words) ? destination : constants)],
            }, groups,
            bufferRanges: [.. descriptors.Select(words => IsDestination(words) ? range : 16ul)],
            bufferStrides: request.Bindings.BufferStrideCount != 0 ? [.. descriptors.Select(static words => (words[1] >> 16) & 0x3FFF)] : null,
            bufferDescriptors: descriptors));
        return runner.ReadBack(destination, 0, size);
    }

    private sealed class CodeMemory(uint[] words) : ICpuMemory
    {
        public const ulong Address = 0x100000000;

        public bool TryRead(ulong address, Span<byte> destination)
        {
            if (address != Address || destination.Length != words.Length * sizeof(uint)) return false;
            MemoryMarshal.AsBytes<uint>(words).CopyTo(destination);
            return true;
        }

        public bool TryWrite(ulong address, ReadOnlySpan<byte> source) => false;
    }
}
