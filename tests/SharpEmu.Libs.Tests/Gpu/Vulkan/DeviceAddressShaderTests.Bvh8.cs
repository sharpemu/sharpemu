// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Tests.Agc;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Tests.Resources;
using SharpEmu.ShaderCompiler.Vulkan;
using Xunit;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.Libs.Tests.Gpu.Vulkan;

public sealed partial class DeviceAddressShaderTests
{
    [Theory]
    [InlineData(0xffffffffu, 0x18u, 0x20u)]
    [InlineData(0x18u, 0x20u, 0xfffffffeu)]
    [InlineData(0x30u, 0xfffffffeu, 0xfffffffeu)]
    public void BvhStack_PushesReverseOrderAndResumesAfterPreviousNode(uint previous, uint first, uint second)
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan, shaderInt64: true)) return;
        const ulong address = 0x10000;
        var memory = new FakeCpuMemory(address, 0x1000);
        // ADDR v12 is both the input and updated stack state, DATA0 v13 is the previous node.
        Gen5ShaderAtomicDecodeTests.WriteProgram(memory, address, [0xdb840008, 0x1e140d0c]);
        Assert.True(Gen5ShaderTranslator.TryDecodeProgram(new CpuContext(memory, Generation.Gen5), address,
            out var program, out var error), error);
        var decoded = program.Instructions[0];
        var code = new List<Gen5ShaderInstruction>();
        uint Pc() => (uint)code.Count * 8;
        void V(uint r, uint value) => code.Add(MoveVector(Pc(), r, value));
        V(3, 0);
        code.Add(GlobalMemory(Pc(), "GlobalLoadDword", AddressLow, 3, 31, 31));
        V(12, 0); V(13, previous);
        for (uint i = 0; i < 8; i++) V(20 + i, i switch { 0 => 0x18u, 1 => 0x20u, _ => uint.MaxValue });
        code.Add(decoded with { Pc = Pc() });
        code.Add(BufferAccess(Pc(), "BufferStoreDword", ResultRegister, vectorData: 30));
        V(13, uint.MaxValue); V(20, uint.MaxValue); V(21, uint.MaxValue);
        code.Add(decoded with { Pc = Pc() });
        code.Add(BufferAccess(Pc(), "BufferStoreDword", ResultRegister, 4, vectorData: 30));
        code.Add(EndProgram(Pc()));
        var run = new Run(vulkan, Program([.. code]));
        run.MapPage(GuestBase, new byte[PageSize]);
        run.Dispatch(GuestBase);
        Assert.Equal(first, run.ResultWord(0));
        Assert.Equal(second, run.ResultWord(4));
        run.Finish(output, nameof(BvhStack_PushesReverseOrderAndResumesAfterPreviousNode));
    }

    // In a program that walks a BVH, a dword of a page no buffer backs yet reads as all ones (the absent-node link), so a
    // list walk that ends on a negative link cannot advance over the missing page forever; the page still records its
    // fault. Other programs read zero.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MissingPage_ReadsAllOnesOnlyInAProgramThatWalksABvh(bool walksBvh)
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan, shaderInt64: true)) return;
        var instructions = new List<Gen5ShaderInstruction>();
        uint Pc() => (uint)instructions.Count * 8;
        instructions.Add(MoveVector(Pc(), OffsetRegister, 0));
        instructions.Add(GlobalMemory(Pc(), "GlobalLoadDword", AddressLow, OffsetRegister, 1, 1, 8));
        instructions.Add(BufferAccess(Pc(), "BufferStoreDword", ResultRegister, 0, 1, vectorData: 1));
        if (walksBvh)
            instructions.Add(DecodeBvh8(false) with { Pc = Pc() });
        instructions.Add(EndProgram(Pc()));
        var run = new Run(vulkan, Program([.. instructions]));
        run.Dispatch(GuestBase);
        Assert.Equal(walksBvh ? uint.MaxValue : 0u, run.ResultWord(0));
        Assert.Equal(1u << (int)((GuestBase / PageSize) & 31), run.FaultWord(GuestBase));
        run.Finish(output, nameof(MissingPage_ReadsAllOnesOnlyInAProgramThatWalksABvh));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DeviceWords_NullScalarPointerReadsAsOnHostInBvhProgram(bool compact)
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan, shaderInt64: true)) return;
        var program = Program(
            ScalarLoad(0, AddressLow, 12, 2),
            ScalarLoad(8, 12, 16),
            ScalarLoad(16, 12, 18, 2, immediateOffset: 4),
            MoveVectorFromScalar(24, 1, 16), MoveVectorFromScalar(28, 2, 18), MoveVectorFromScalar(32, 3, 19),
            BufferAccess(36, "BufferStoreDwordx3", ResultRegister, dwords: 3, vectorData: 1),
            DecodeBvh8(false) with { Pc = 44 }, EndProgram(52));
        var registers = new uint[64];
        registers[AddressLow] = (uint)GuestBase;
        registers[ResultRegister + 2] = ResultBytes;
        bool Read(ulong address, out uint word)
        {
            word = 0;
            return address == GuestBase || address == GuestBase + 4;
        }

        foreach (var deviceWords in new[] { false, true })
        {
            var plan = ShaderResourcePlan.Extract(program, ShaderStage.Compute, Hash, 0, 64, scalarDataOnDevice: true, deviceWords: deviceWords);
            Assert.Equal(deviceWords ? 2 : 5, plan.TableReads.Count);
            var evaluator = new RuntimeValueEvaluator(plan, new ResourceRuntimeInputs { UserData = registers, ReadMemory = Read });
            var table = new uint[plan.TableReads.Count];
            foreach (var read in plan.TableReads) Assert.True(evaluator.Evaluate(read.Value, out table[read.FlatOffset]));
            plan.Info.UsesDeviceAddressFallback = compact;
            var resources = ResourceMaterializer.ApplyTo(plan, ResourceSpecialization.Default(plan.Info));
            var layout = BindingLayout.Allocate(resources.Info, BindingLayout.CollectUserDataRegisters(program, 0, 64), false, true, false);
            var request = new ShaderCompileRequest(plan, resources, layout) { WaveSize = 32 };
            Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
            using var harness = new ImageTestHarness(vulkan);
            using var runner = new LayoutComputeRunner(harness, request, shader.Spirv);
            var result = runner.CreateBuffer(Enumerable.Repeat((byte)0xCC, (int)ResultBytes).ToArray());
            harness.Run(() => runner.Dispatch(registers, new Dictionary<DescriptorBindingKind, GpuBuffer[]>
            {
                [DescriptorBindingKind.Buffers] = [result],
                [DescriptorBindingKind.DeviceAddressPageTable] = [runner.CreatePageTable(TableEntries, [])],
                [DescriptorBindingKind.FaultBuffer] = [runner.CreateBuffer(2048)],
            }, 1, flattenedTable: table));
            harness.Finish();
            Assert.Equal(new byte[12], runner.ReadBack(result, 0, 12));
            harness.AssertNoValidationMessages();
        }
    }

    private static Gen5ShaderInstruction DecodeBvh8(bool nsa)
    {
        const ulong address = 0x10000;
        var memory = new FakeCpuMemory(address, 0x1000);
        // v[20:29], s[8:11]; NSA supplies v11, v14 and v18 as origin, direction and node.
        uint[] words = nsa ? [0xf1948f05, 0x00021400, 0x0b030201, 0x0000120e] : [0xf1948f01, 0x00021400];
        Gen5ShaderAtomicDecodeTests.WriteProgram(memory, address, words);
        Assert.True(Gen5ShaderTranslator.TryDecodeProgram(new CpuContext(memory, Generation.Gen5), address,
            out var program, out var error), error);
        return program.Instructions[0];
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Bvh8_DecodesTenResultsAndInstanceWritebacks(bool nsa)
    {
        var instruction = DecodeBvh8(nsa);
        var ray = Assert.IsType<Gen5RayIntersectControl>(instruction.Control);
        Assert.True(ray.Bvh8);
        Assert.Equal(10u, ray.DestinationDwords);
        Assert.Equal(nsa ? new uint[] { 0,1,2,3,11,12,13,14,15,16,18 } : Enumerable.Range(0,11).Select(i => (uint)i),
            Enumerable.Range(0,11).Select(ray.GetAddressRegister));
        Assert.Equal(16, instruction.Destinations.Count);
        Assert.Equal(8u, ray.ScalarResource);
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(3u)]
    [InlineData(6u)]
    public void Bvh8_IntersectsMappedNodeAndReturnsRegisters(uint kind)
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan, shaderInt64: true)) return;
        const uint sentinel = 0xc0ffeeba;
        var bytes = new byte[PageSize];
        void Word(int index, uint value) => WriteWord(bytes, index * 4, value);
        void Real(int index, float value) => Word(index, BitConverter.SingleToUInt32Bits(value));
        if (kind == 6)
        {
            Real(0, 1); Real(5, 1); Real(10, 1);
            Real(3, 10); Real(7, 20); Real(11, 30);
            Word(12, 0xa8); Word(13, 0x51); Word(14, 0x36); Word(15, 0x12040506);
        }
        else if (kind == 3)
        {
            // Two adjacent 64-byte compressed four-child blocks. Each bound spans 18 bits.
            for (var slot = 0; slot < 2; slot++)
            {
                void Pack(int offset, int count, uint value)
                {
                    for (var bit = 0; bit < count; bit++)
                        if ((value & (1u << bit)) != 0)
                            bytes[slot * 64 + (offset + bit) / 8] |= (byte)(1 << ((offset + bit) % 8));
                }
                Pack(0, 29, (uint)(0x120 + slot * 0x20));
                uint[] types = [2, 5, 6, 0];
                for (var axis = 0; axis < 3; axis++) Pack(56 + axis * 8, 8, 127);
                for (var child = 0; child < 4; child++)
                {
                    Pack(29 + child * 3, 3, types[child]);
                    for (var component = 0; component < 6; component++)
                        Pack(80 + child * 108 + component * 18, 18, component < 3 ? 0x30000u : 0x10000u);
                }
            }
        }
        else
        {
            Real(0,-1); Real(1,-1); Real(2,2);
            Real(3,1); Real(4,-1); Real(5,2);
            Real(6,0); Real(7,1); Real(8,2);
            Word(14, 0xd5); Word(15, 0x104);
        }

        var instructions = new List<Gen5ShaderInstruction>();
        uint Pc() => (uint)instructions.Count * 8;
        void V(uint reg, uint value) => instructions.Add(MoveVector(Pc(), reg, value));
        void S(uint reg, uint value) => instructions.Add(MoveScalar(Pc(), reg, value));
        S(8, (uint)(GuestBase >> 8)); S(9, 0); S(10, 1); S(11, 0x80500000);
        V(0,0); V(1,0); V(2,BitConverter.SingleToUInt32Bits(100)); V(3,0x10);
        float[] inputs = [0,0,-2,0.01f,0.02f,1];
        for (var i = 0; i < inputs.Length; i++) V(11u + (uint)i, BitConverter.SingleToUInt32Bits(inputs[i]));
        V(18,kind);
        for (uint reg = 20; reg < 30; reg++) V(reg,sentinel);
        instructions.Add(DecodeBvh8(true) with { Pc = Pc() });
        V(31,0);
        for (int i = 0; i < 16; i++)
            instructions.Add(BufferAccess(Pc(), "BufferStoreDword", ResultRegister, i * 4, 1,
                vectorData: (uint)(i < 10 ? 20 + i : 11 + i - 10), offsetEnabled: true, vectorAddress: 31));
        instructions.Add(EndProgram(Pc()));
        var run = new Run(vulkan, Program([.. instructions]));
        run.MapPage(GuestBase, bytes);
        run.Dispatch(GuestBase);
        var actual = Enumerable.Range(0,16).Select(i => run.ResultWord((uint)i * 4)).ToArray();
        if (kind == 6)
        {
            Assert.Equal(new uint[] { sentinel,sentinel,0xa8,0x51,sentinel,sentinel,0x40506,0x36,sentinel,sentinel }, actual[..10]);
            Assert.Equal(new float[] { 10,20,28,0.01f,0.02f,1 }, actual[10..].Select(BitConverter.UInt32BitsToSingle));
        }
        else
        {
            Assert.Equal(inputs, actual[10..].Select(BitConverter.UInt32BitsToSingle));
            if (kind == 3)
            {
                Assert.Equal(new uint[] { 0x902,0x925,0x936,0x940,0xa02,0xa25,0xa36,0xa40,uint.MaxValue,uint.MaxValue }, actual[..10]);
            }
            else
            {
                Assert.Equal(4f, BitConverter.UInt32BitsToSingle(actual[0]) / BitConverter.UInt32BitsToSingle(actual[1]), 4);
                Assert.Equal(new uint[] { 0x104,1,0x7f800000,0x3f800000,uint.MaxValue,0,0xd5,uint.MaxValue }, actual[2..10]);
            }
        }
        Assert.All(run.FaultWords(), word => Assert.Equal(0u, word));
        run.Finish(output, nameof(Bvh8_IntersectsMappedNodeAndReturnsRegisters));
    }
}
