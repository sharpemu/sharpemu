// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.InteropServices;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Vulkan;
using Xunit;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.Libs.Tests.Gpu.Vulkan;

public sealed class StoredPageMarkDeviceTests(HeadlessVulkanFixture fixture) : IClassFixture<HeadlessVulkanFixture>
{
    private const uint Bytes = 4 << 20;
    private const uint MarkBytes = 8 << 20;
    private const ulong Base = (16ul << 30) - 0x8000;
    private const uint Trips = 3;
    private const uint TripBytes = 0x4_0100;
    private const uint LoopStart = 0x1_0000;
    private const uint SkippedLanes = 5;

    [Theory]
    [InlineData(32u, Bytes)]
    [InlineData(64u, Bytes)]
    [InlineData(32u, 0x8_0000u)]
    public void EachStoreMarksItsBlocksAndNoOthers(uint lanes, uint boundBytes)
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

        Add(Vop2(pc, "VLshlrevB32", 2, Operand(10), Gen5Operand.Vector(0)));
        Add(Vop2(pc, "VLshlrevB32", 3, Operand(9), Gen5Operand.Vector(0)));
        Add(Vop2(pc, "VAddU32", 3, Operand(LoopStart), Gen5Operand.Vector(3)));
        Add(Vop1(pc, "VMovB32", 4, Operand(7)));
        Add(Vop1(pc, "VMovB32", 5, Operand(8)));
        Add(BufferAccess(pc, "BufferStoreDword", 4, vectorData: 4, offsetEnabled: true, vectorAddress: 2));
        Add(Vopc(pc, "VCmpxLeU32", Operand(SkippedLanes), 0));
        Add(BufferAccess(pc, "BufferStoreDwordx2", 4, offset: 0x1F8, dwords: 2, vectorData: 4, offsetEnabled: true, vectorAddress: 2));
        Add(MoveScalar(pc, 20, 0));
        var header = pc;
        Add(BufferAccess(pc, "BufferStoreDword", 4, vectorData: 4, offsetEnabled: true, vectorAddress: 3));
        Add(Vop2(pc, "VAddU32", 3, Operand(TripBytes), Gen5Operand.Vector(3)));
        Add(Sop2(pc, "SAddU32", 20, Gen5Operand.Scalar(20), Operand(1)));
        Add(Sopc(pc, "SCmpLtU32", Gen5Operand.Scalar(20), Operand(Trips)));
        Add(Branch(pc, "SCbranchScc1", checked((short)(((int)header - (int)pc) / 4 - 1))));
        Add(EndProgram(pc));
        var program = Program(instructions.ToArray());

        uint[] Registers(uint size)
        {
            var registers = new uint[64];
            uint[] words = [unchecked((uint)Base), (uint)(Base >> 32), size, 0];
            words.CopyTo(registers, 4);
            return registers;
        }

        var plan = Extract(program);
        var snapshot = new ResourceSnapshot();
        var specialization = new ResourceSpecialization();
        Assert.True(ResourceMaterializer.Materialize(plan, Inputs(Registers(Bytes)), ref snapshot, ref specialization));
        var resources = ResourceMaterializer.ApplyTo(plan, specialization);
        Assert.True(Assert.Single(resources.Info.Buffers).ReportsPages);
        var layout = BindingLayout.Allocate(resources.Info,
            BindingLayout.CollectUserDataRegisters(program, plan.UserDataBase, plan.UserDataCount, plan.Graph.ExcludedUserDataRegisters),
            usesGlobalDataShare: false, ShaderCompileRequest.RequiresFlattenedTable(plan, resources), usesShaderBase: false);
        var request = new ShaderCompileRequest(plan, resources, layout)
        {
            LocalSizeX = lanes, ThreadCountX = lanes, WaveSize = lanes, HostComputeSubgroup32 = lanes == 64,
        };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);

        var expectedMarks = new uint[MarkBytes / 4];
        var expectedData = new uint[Bytes / 4];
        void Store(uint offset, uint extent, params uint[] values)
        {
            values.CopyTo(expectedData, offset / 4);
            if (boundBytes != Bytes) return;
            foreach (var address in new[] { Base + offset, Base + offset + extent })
            {
                var block = address >> BindingLayout.StoredBlockBits;
                expectedMarks[block / 32 % (ulong)expectedMarks.Length] |= 1u << (int)(block % 32);
            }
        }

        for (var lane = 0u; lane < lanes; lane++)
        {
            Store(lane << 10, 0, 7);
            if (lane < SkippedLanes) continue;
            Store((lane << 10) + 0x1F8, 15, 7, 8);
            for (var trip = 0u; trip < Trips; trip++)
            {
                var offset = LoopStart + (lane << 9) + trip * TripBytes;
                if (offset < boundBytes) Store(offset, 0, 7);
            }
        }

        using var harness = new ImageTestHarness(vulkan);
        using (var runner = new LayoutComputeRunner(harness, request, shader.Spirv))
        {
            var (data, marks) = (runner.CreateBuffer(Bytes), runner.CreateBuffer(MarkBytes));
            harness.Run(() =>
            {
                data.Fill(0, Bytes, 0);
                marks.Fill(0, MarkBytes, 0);
                var registers = Registers(boundBytes);
                runner.Dispatch(registers, new Dictionary<DescriptorBindingKind, GpuBuffer[]>
                {
                    [DescriptorBindingKind.Buffers] = [data], [DescriptorBindingKind.StoredPages] = [marks],
                }, 1, bufferRanges: [boundBytes], bufferDescriptors: [registers[4..8]]);
            });
            Assert.Equal(expectedData, MemoryMarshal.Cast<byte, uint>(runner.ReadBack(data, 0, Bytes)).ToArray());
            Assert.Equal(expectedMarks, MemoryMarshal.Cast<byte, uint>(runner.ReadBack(marks, 0, MarkBytes)).ToArray());
        }

        harness.AssertNoValidationMessages();
    }
}
