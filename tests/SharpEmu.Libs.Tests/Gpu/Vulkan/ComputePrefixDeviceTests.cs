// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using System.Runtime.InteropServices;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Vulkan;
using Xunit;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.Libs.Tests.Gpu.Vulkan;

public sealed class ComputePrefixDeviceTests(HeadlessVulkanFixture fixture) : IClassFixture<HeadlessVulkanFixture>
{
    // Each loop counts its own iterations from each entry, so a finite nest whose loops each stay under the limit runs to its
    // end however many iterations the nest adds up to (512 x 256 is more than one loop's limit). In an endless nest every
    // loop stops at the limit, the inner one on each entry: under a limit of 17, 17 outer trips of 17 inner iterations.
    [Theory]
    [InlineData(true, 0u, 0u)]
    [InlineData(false, 4_000u, 20u)]
    [InlineData(false, 512u, 256u)]
    public void EachLoopCountsItsOwnEntries(bool endless, uint outerTrips, uint innerTrips)
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan)) return;
        var instructions = new List<Gen5ShaderInstruction>();
        uint pc = 0;
        void Add(Gen5ShaderInstruction instruction)
        {
            instructions.Add(instruction);
            pc += (uint)instruction.Words.Count * 4;
        }
        void Repeat(uint header) => Add(Branch(pc, endless ? "SBranch" : "SCbranchScc1",
            checked((short)(((int)header - (int)pc) / 4 - 1))));

        // Write both counters inside the endless nest so even the guarded exit is observable.
        // Two sequential finite nests must both finish.
        for (var nest = 0; nest < (endless ? 1 : 2); nest++)
        {
            Add(MoveScalar(pc, 20, 0));
            Add(MoveScalar(pc, 22, 0));
            var outer = pc;
            Add(Sop2(pc, "SAddU32", 20, Gen5Operand.Scalar(20), Operand(1)));
            Add(MoveScalar(pc, 21, 0));
            var inner = pc;
            Add(Sop2(pc, "SAddU32", 21, Gen5Operand.Scalar(21), Operand(1)));
            Add(Sop2(pc, "SAddU32", 22, Gen5Operand.Scalar(22), Operand(1)));
            if (endless) WriteCounts(0);
            Add(Sopc(pc, "SCmpLtU32", Gen5Operand.Scalar(21), Operand(innerTrips)));
            Repeat(inner);
            Add(Sopc(pc, "SCmpLtU32", Gen5Operand.Scalar(20), Operand(outerTrips)));
            Repeat(outer);
            if (!endless) WriteCounts(nest * 8);
        }
        Add(EndProgram(pc));

        void WriteCounts(int offset)
        {
            Add(MoveVectorFromScalar(pc, 2, 20));
            Add(MoveVectorFromScalar(pc, 3, 22));
            Add(BufferAccess(pc, "BufferStoreDwordx2", 4, offset, 2, 2));
        }

        var (plan, resources, layout) = Prepare(Program(instructions.ToArray()));
        var request = new ShaderCompileRequest(plan, resources, layout)
        {
            LocalSizeX = 1, ThreadCountX = 1, WaveSize = 32,
        };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        using var harness = new ImageTestHarness(vulkan);
        if (endless)
        {
            // The default limit would run 10^10 inner iterations; the limit is shortened to 17.
            var module = shader.Spirv.ToArray();
            var words = MemoryMarshal.Cast<byte, uint>(module.AsSpan());
            var shortened = false;
            for (var i = 5; i < words.Length; i += (int)(words[i] >> 16))
            {
                if ((SpirvOp)(ushort)words[i] == SpirvOp.Constant && (words[i] >> 16) == 4 &&
                    words[i + 3] == 100_000)
                {
                    words[i + 3] = 17;
                    shortened = true;
                }
            }
            Assert.True(shortened);
            Check(module, [17, 17 * 17]);
        }
        else
        {
            Check(shader.Spirv, [outerTrips, outerTrips * innerTrips, outerTrips, outerTrips * innerTrips]);
        }

        void Check(byte[] module, uint[] expected)
        {
            using var runner = new LayoutComputeRunner(harness, request, module);
            var output = runner.CreateBuffer(16);
            var registers = new uint[256];
            registers[6] = 16;
            harness.Run(() => runner.Dispatch(registers,
                new Dictionary<DescriptorBindingKind, GpuBuffer[]> { [DescriptorBindingKind.Buffers] = [output] }, 1));
            var counts = MemoryMarshal.Cast<byte, uint>(runner.ReadBack(output, 0, (uint)expected.Length * 4)).ToArray();
            Assert.Equal(expected, counts);
        }
        harness.AssertNoValidationMessages();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ForwardBlocksPreserveSharedValuesAcrossWaveHalves(bool executeUpperHalf)
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan, shaderInt64: true)) return;
        var (plan, resources, layout) = Prepare(Program(
            Vop3(0, "VLshlAddU32", 6, Gen5Operand.Vector(1), Operand(3), Gen5Operand.Vector(0)),
            Vop2(8, "VLshlrevB32", 2, Operand(2), Gen5Operand.Vector(6)),
            Vop2(12, "VAddU32", 3, Operand(100), Gen5Operand.Vector(6)),
            DataShare(16, "DsWriteB32", false, [Gen5Operand.Vector(2), Gen5Operand.Vector(3)], []),
            Vopc(24, executeUpperHalf ? "VCmpxLeU32" : "VCmpxGtU32", Operand(32), 6),
            Branch(28, "SCbranchExecz", 3),
            Vop2(32, "VAddU32", 3, Operand(200), Gen5Operand.Vector(6)),
            DataShare(36, "DsWriteB32", false, [Gen5Operand.Vector(2), Gen5Operand.Vector(3)], []),
            Sop1(44, "SMovB64", 126, Gen5Operand.Source(193)),
            Vop2(48, "VXorB32", 4, Operand(32), Gen5Operand.Vector(6)),
            Vop2(52, "VLshlrevB32", 4, Operand(2), Gen5Operand.Vector(4)),
            DataShare(56, "DsReadB32", false, [Gen5Operand.Vector(4)], [5]),
            BufferAccess(64, "BufferStoreDword", 8, vectorData: 5, offsetEnabled: true, vectorAddress: 2),
            EndProgram(72)));
        var request = new ShaderCompileRequest(plan, resources, layout)
        {
            LocalSizeX = 8, LocalSizeY = 8, ThreadCountX = 8, ThreadCountY = 8, WaveSize = 64,
        };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        using var harness = new ImageTestHarness(vulkan);
        using var runner = new LayoutComputeRunner(harness, request, shader.Spirv);
        var output = runner.CreateBuffer(256);
        var registers = new uint[256];
        registers[10] = 256;
        harness.Run(() => runner.Dispatch(registers,
            new Dictionary<DescriptorBindingKind, GpuBuffer[]> { [DescriptorBindingKind.Buffers] = [output] }, 1));
        var bytes = runner.ReadBack(output, 0, 256);
        for (var lane = 0; lane < 64; lane++)
        {
            var sourceLane = lane ^ 32;
            var updated = executeUpperHalf ? sourceLane >= 32 : sourceLane < 32;
            Assert.Equal((uint)(sourceLane + (updated ? 200 : 100)),
                BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(lane * 4)));
        }
        harness.AssertNoValidationMessages();
    }

    [Theory]
    [InlineData(false, 1u)]
    [InlineData(true, 1u)]
    [InlineData(false, 3u)]
    [InlineData(true, 3u)]
    public void ForwardPrefixSelectsOnePathBeforeTheRepeatedSuffix(bool firstPath, uint iterations)
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan)) return;
        var (plan, resources, layout) = Prepare(Program(
            MoveScalar(0, 20, 0),
            Sopc(4, "SCmpEqU32", Operand(firstPath ? 1u : 0u), Operand(1u)),
            Branch(8, "SCbranchScc0", 2),
            MoveScalar(12, 20, 10),
            Branch(16, "SBranch", 1),
            MoveScalar(20, 20, 20),
            MoveScalar(24, 21, 0),
            Sop2(28, "SAddU32", 21, Gen5Operand.Scalar(21), Operand(1u)),
            Sopc(32, "SCmpLtU32", Gen5Operand.Scalar(21), Operand(iterations)),
            Branch(36, "SCbranchScc1", -3),
            MoveVectorFromScalar(40, 2, 20),
            MoveVectorFromScalar(44, 3, 21),
            BufferAccess(48, "BufferStoreDwordx2", 4, 0, 2, 2),
            EndProgram(56)));
        var request = new ShaderCompileRequest(plan, resources, layout)
        {
            LocalSizeX = 1, ThreadCountX = 1, WaveSize = 32,
        };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        using var harness = new ImageTestHarness(vulkan);
        using var runner = new LayoutComputeRunner(harness, request, shader.Spirv);
        var output = runner.CreateBuffer(256);
        var registers = new uint[256];
        registers[6] = 256;
        harness.Run(() => runner.Dispatch(registers,
            new Dictionary<DescriptorBindingKind, GpuBuffer[]> { [DescriptorBindingKind.Buffers] = [output] }, 1));
        var bytes = runner.ReadBack(output, 0, 8);
        Assert.Equal(firstPath ? 10u : 20u, BinaryPrimitives.ReadUInt32LittleEndian(bytes));
        Assert.Equal(iterations, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4)));
        harness.AssertNoValidationMessages();
    }
}
