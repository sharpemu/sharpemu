// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.ShaderCompiler.Vulkan;
using SharpEmu.ShaderCompiler.Resources;
using Xunit;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.ShaderCompiler.Tests.Resources;

// The formatted loads of a compute program with compact device access read their buffer's V# word 3 (format and
// destination selects) from shader data, so dispatches over buffers of different formats, or a null buffer, share one
// specialization and one module. Every other program keeps the word in its module.
[Collection("NullBufferFormatPrediction")]
public sealed class RuntimeBufferFormatTests
{
    private static readonly uint[] Rgba32Float = [0x1000, 0, 64, (74u << 12) | 0x3AC];
    private static readonly uint[] R32Uint = [0x2000, 0, 64, (5u << 12) | 0x204];
    // A null V# whose X selects ONE.
    private static readonly uint[] NullSelectingOne = [0, 0, 0, 1];
    private static readonly uint[] Output = [0x3000, 0, 64, 0];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DispatchesOverBuffersOfDifferentFormatsShareOneModule(bool predictNullFormats)
    {
        var plan = Plan();
        Assert.Equal(0, plan.Info.Buffers[0].FormatSlot);
        Assert.Equal(-1, plan.Info.Buffers[1].FormatSlot);
        var specializations = WithPrediction(predictNullFormats, () =>
            new[] { Rgba32Float, R32Uint, NullSelectingOne }.Select(words => Materialize(plan, words)).ToArray());
        Assert.All(specializations, specialization => Assert.Equal(specializations[0], specialization));
        Assert.Equal(new BufferSpecialization(DescriptorConstants.InvalidFormat, DescriptorConstants.IdentityDestinationSelect),
            specializations[0].Buffers[0]);

        var (spirv, layout) = Compile(plan, specializations[0]);
        Assert.Equal(1u, layout.BufferFormatCount);
        Assert.Equal(spirv, Compile(plan, specializations[1]).Spirv);
    }

    // The descriptor path writes each formatted buffer's word 3 as bound, a null buffer's included: its loads read nothing
    // and return what the selectors name (ONE here), as the module with the word baked in did.
    [Fact]
    public void TheHostWritesEachFormattedBuffersWord3()
    {
        var plan = Plan();
        var (_, layout) = Compile(plan, Materialize(plan, R32Uint));
        var resources = ResourceMaterializer.ApplyTo(plan, Materialize(plan, R32Uint));
        foreach (var words in new[] { Rgba32Float, R32Uint, NullSelectingOne })
        {
            var data = new uint[layout.ShaderDataDwordCount];
            layout.WriteBufferFormats(data, resources.Info.Buffers, [words, Output]);
            Assert.Equal(words[3], data[layout.BufferFormatsDword]);
        }
    }

    // A prewarm record written with the format baked in translates the module the session now uses.
    [Fact]
    public void APrewarmRecordWithABakedFormatTranslatesTheRuntimeModule()
    {
        var plan = Plan();
        var recorded = new ResourceSpecialization
        {
            BaseBufferCount = 2,
            Buffers = [new BufferSpecialization(74, 0x3AC), new BufferSpecialization(DescriptorConstants.InvalidFormat,
                DescriptorConstants.IdentityDestinationSelect)],
        };
        Assert.Equal(Materialize(plan, R32Uint), ResourceMaterializer.CanonicalPrewarm(plan, recorded));
    }

    [Fact]
    public void SmallFormattedStoresAndGraphicsStagesKeepTheirFormat()
    {
        var stored = Extract(Program(BufferStore(0, 0, dwords: 4, formatted: true), EndProgram(8)), userDataCount: 8,
            runtimeBufferFormats: true);
        Assert.Equal(-1, Assert.Single(stored.Info.Buffers).FormatSlot);
        // An unbound output can have the default format even in a specialized program.
        Assert.False(ResourceMaterializer.RecordsRetiredRuntimeFormat(stored, ResourceSpecialization.Default(stored.Info)));

        var pixel = Plan(ShaderStage.Pixel);
        Assert.Equal(-1, pixel.Info.Buffers[0].FormatSlot);
        Assert.NotEqual(Materialize(pixel, Rgba32Float), Materialize(pixel, R32Uint));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OnlyTheRepeatedDecoderStaysOutOfLineWithAGuestFunction(bool call)
    {
        var caller = Program([
            .. Enumerable.Range(0, 16).Select(i => BufferLoad((uint)i * 8, 0, i * 16, 4, formatted: true)),
            BufferLoad(128, 0, formatted: true), BufferStore(136, 4, dwords: 4),
            call ? Sop1(144, "SSwappcB64", 14, Gen5Operand.Scalar(14)) : MoveScalar(144, 14, 0), EndProgram(148)]);
        var body = Program(MoveScalar(0, 8, 1), Sop1(4, "SSetpcB64", 0, Gen5Operand.Scalar(14)));
        var program = call ? Gen5ShaderCallLinker.Link(caller,
            [new(144, 14, 16, 14, 148, [new(0x2000, 0, body), new(0x2000, 1, body)])]) : caller;
        var plan = Extract(program, userDataCount: 8, runtimeBufferFormats: true);
        var controls = FunctionControls(Compile(plan, Materialize(plan, R32Uint)).Spirv);
        Assert.Equal<uint>(call ? [0, 2, 2, 0] : [0, 0, 0], controls);
    }

    // Thousands of stores can convert the same way. Each brings its own address and registers, and the conversion is in the module once,
    // out of line from the third on.
    [Theory]
    [InlineData(2, 0u)]
    [InlineData(3, 2u)]
    public void StoresOfOneBindingAndWidthShareTheConversion(int stores, uint control)
    {
        var plan = Extract(Program([.. Enumerable.Range(0, stores).Select(i => BufferStore((uint)i * 8, 0, i * 4, formatted: true)), EndProgram((uint)stores * 8)]), userDataCount: 4);
        SharedTranslationPolicy.AssignFormatSlots(plan.Info);
        var spirv = Compile(plan, ResourceSpecialization.Default(plan.Info)).Spirv;
        // main, the shared conversion, its half conversion and the write it shares with every other store of the binding
        Assert.Equal([0u, control, 0u, 0u], FunctionControls(spirv));
        Gen5ScalarLaneTransferTests.ValidateWithInstalledSdk(spirv);
    }

    internal static List<uint> FunctionControls(byte[] spirv)
    {
        var words = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(spirv);
        var controls = new List<uint>();
        for (var at = 5; at < words.Length; at += (int)(words[at] >> 16))
        {
            if ((words[at] & 0xFFFF) == 54)
            {
                controls.Add(words[at + 3]);
            }
        }

        return controls;
    }

    [Fact]
    public void AProgramWithoutCompactDeviceAccessBakesItsFormats()
    {
        var plan = Plan(runtimeBufferFormats: null);
        Assert.False(plan.Info.UsesDeviceAddressFallback);
        Assert.Equal(-1, plan.Info.Buffers[0].FormatSlot);
        var floats = Materialize(plan, Rgba32Float);
        var integers = Materialize(plan, R32Uint);
        Assert.Equal(new BufferSpecialization(74, 0x3AC), floats.Buffers[0]);
        Assert.Equal(new BufferSpecialization(5, 0x204), integers.Buffers[0]);
        Assert.Equal(0u, Compile(plan, floats).Layout.BufferFormatCount);
    }

    [Fact]
    public void AProgramWithCompactDeviceAccessReadsItsFormatsAtRunTime()
    {
        var code = new List<Gen5ShaderInstruction>
        {
            BufferLoad(0x00, 0, dwords: 4, formatted: true),
            BufferStore(0x08, 4, dwords: 4),
            MoveScalar(0x10, 12, 0), MoveScalar(0x18, 13, 1), MoveVector(0x20, 0, 0),
        };
        var pc = 0x28u;
        for (var index = 0; index < CompactMemoryAccessPolicy.DefaultThreshold; index++, pc += 8)
        {
            code.Add(GlobalMemory(pc, "GlobalLoadDword", 12, 0, 1, 0));
        }

        code.Add(EndProgram(pc));
        var plan = Extract(Program([.. code]), userDataCount: 8);
        Assert.True(plan.Info.UsesDeviceAddressFallback);
        Assert.Equal(0, Assert.Single(plan.Info.Buffers, buffer => buffer.Formatted).FormatSlot);
    }

    [Fact]
    public void ALargeProgramGivesItsFormattedLoadsAndStoresSlotsOfTheirOwn()
    {
        var code = new List<Gen5ShaderInstruction>
        {
            BufferLoad(0x00, 0, dwords: 4, formatted: true),
            BufferStore(0x08, 4, dwords: 4, formatted: true),
        };
        var pc = 0x10u;
        for (var index = 0; index < SharedTranslationPolicy.LargeProgramInstructions; index++, pc += 8)
        {
            code.Add(MoveVector(pc, 20, (uint)index));
        }

        code.Add(EndProgram(pc));
        var plan = Extract(Program([.. code]), userDataCount: 8);
        Assert.Equal([0, 1], plan.Info.Buffers.Select(static buffer => buffer.FormatSlot).Order());

        uint[] stored = [0x3000, 0, 64, (22u << 12) | 0xFAC];
        var specialization = Materialize(plan, Rgba32Float, stored);
        Assert.Equal(specialization, Materialize(plan, R32Uint, stored));
        Assert.Equal(specialization, Materialize(plan, R32Uint, new uint[4]));
        foreach (var format in (uint[])[5, 13, 20])
            Assert.Equal(specialization, Materialize(plan, R32Uint, [0x2000, 0, 64, format << 12 | 0x204]));
        Assert.NotEqual(specialization, Materialize(plan, R32Uint, [0x2000, 0, 64, 127u << 12 | 0x204]));
        var resources = ResourceMaterializer.ApplyTo(plan, specialization);
        var layout = BindingLayout.Allocate(resources.Info, [], false, false, false);
        var data = new uint[layout.ShaderDataDwordCount];
        layout.WriteBufferFormats(data, resources.Info.Buffers, [R32Uint, stored]);
        Assert.Equal(R32Uint[3], data[layout.BufferFormatsDword + (uint)resources.Info.Buffers[0].FormatSlot]);
        Assert.Equal(stored[3], data[layout.BufferFormatsDword + (uint)resources.Info.Buffers[1].FormatSlot]);
    }

    [Fact]
    public void ARecordOfAModuleWithRuntimeFormatsIsRetiredOnceTheProgramBakesThem()
    {
        var runtime = Plan();
        var baked = Plan(runtimeBufferFormats: null);
        var recorded = Materialize(runtime, Rgba32Float);
        Assert.True(ResourceMaterializer.RecordsRetiredRuntimeFormat(baked, recorded));
        Assert.False(ResourceMaterializer.RecordsRetiredRuntimeFormat(runtime, recorded));
        Assert.False(ResourceMaterializer.RecordsRetiredRuntimeFormat(baked, Materialize(baked, Rgba32Float)));
        Assert.False(ResourceMaterializer.RecordsRetiredRuntimeFormat(baked, Materialize(baked, NullSelectingOne)));
    }

    private static ShaderResourcePlan Plan(ShaderStage stage = ShaderStage.Compute, bool? runtimeBufferFormats = true)
    {
        var plan = Extract(Program(
            BufferLoad(0, 0, dwords: 4, formatted: true),
            BufferStore(8, 4, dwords: 4),
            EndProgram(16)), userDataCount: 8, stage: stage, runtimeBufferFormats: runtimeBufferFormats);
        Assert.Equal(2, plan.Info.Buffers.Count);
        return plan;
    }

    private static ResourceSpecialization Materialize(ShaderResourcePlan plan, uint[] words) => Materialize(plan, words, Output);

    private static ResourceSpecialization Materialize(ShaderResourcePlan plan, uint[] words, uint[] output)
    {
        var snapshot = new ResourceSnapshot();
        var specialization = new ResourceSpecialization();
        Assert.True(ResourceMaterializer.Materialize(plan, Inputs([.. words, .. output]), ref snapshot, ref specialization));
        return specialization;
    }

    private static (byte[] Spirv, BindingLayout Layout) Compile(ShaderResourcePlan plan, ResourceSpecialization specialization)
    {
        var resources = ResourceMaterializer.ApplyTo(plan, specialization);
        var program = plan.Graph.Program;
        var layout = BindingLayout.Allocate(resources.Info,
            BindingLayout.CollectUserDataRegisters(program, plan.UserDataBase, plan.UserDataCount, plan.Graph.ExcludedUserDataRegisters),
            false, ShaderCompileRequest.RequiresFlattenedTable(plan, resources), BindingLayout.ReadsShaderBase(program),
            callArgumentCount: BindingLayout.CountCallArguments(program), callTargetCount: BindingLayout.CountCallTargets(program));
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(new ShaderCompileRequest(plan, resources, layout) { WaveSize = 64, LocalSizeX = 64 },
            out var shader, out var error), error);
        return (shader.Spirv, layout);
    }

    private static T WithPrediction<T>(bool enabled, Func<T> body)
    {
        var previous = ResourceMaterializer.PredictNullBufferFormats;
        ResourceMaterializer.PredictNullBufferFormats = enabled;
        try
        {
            return body();
        }
        finally
        {
            ResourceMaterializer.PredictNullBufferFormats = previous;
        }
    }
}
