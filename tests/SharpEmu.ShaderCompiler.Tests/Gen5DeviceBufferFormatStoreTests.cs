// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Tests.Resources;
using SharpEmu.ShaderCompiler.Vulkan;
using Xunit;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.ShaderCompiler.Tests;

public sealed class Gen5DeviceBufferFormatStoreTests
{
    // A V# read from a lane-chosen address is a runtime descriptor; its format is known only when the shader runs.
    [Theory]
    [InlineData(1u)]
    [InlineData(4u)]
    public void AFormattedStoreThroughARuntimeDescriptorCompiles(uint components)
    {
        var program = Program(
            ReadFirstLane(0, 12, 0),
            MoveScalar(4, 13, 0),
            ScalarLoad(8, 12, 16, count: 4),
            BufferStore(16, 16, dwords: components, formatted: true),
            EndProgram(24));
        Assert.True(Extract(program).Memory.Find(16)!.DeviceDescriptor);
        var request = Request(program);

        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        var module = new SpirvModuleInspector(shader.Spirv);
        // The format picks the one conversion that runs. One masked store per dword, and one for the bits an unaligned element
        // carries into the next, serves every format behind it.
        Assert.Single(module.SwitchTargets, targets => targets.ContainsKey(1) && targets.ContainsKey(56));
        Assert.InRange(module.Opcodes.Count(static opcode => opcode == (ushort)SpirvOp.AtomicCompareExchange), 1, (int)components + 1);
        Gen5MipStatisticsTests.ValidateWhenAvailable(shader.Spirv);
    }

    [Fact]
    public void TypedLoadWithoutCandidatesUsesInstructionFormat()
    {
        var load = BufferLoad(24, 16, dwords: 2, formatted: true);
        load = load with
        {
            Opcode = "TBufferLoadFormatXy",
            Control = ((Gen5BufferMemoryControl)load.Control!) with { Typed = true, TypedFormat = 22 },
        };
        var program = Program(
            Vop1(0, "VRcpIflagF32", 3, Gen5Operand.Vector(0)),
            ReadFirstLane(4, 18, 3),
            MoveScalarRegister(8, 16, 0),
            MoveScalarRegister(12, 17, 1),
            MoveScalar(16, 19, 0),
            load, EndProgram(32));
        var request = Request(program);
        Assert.Empty(request.BufferCandidateTableByMemoryIndex);
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        Assert.True(request.Memory.Find(24)!.DeviceDescriptor);
        Gen5MipStatisticsTests.ValidateWhenAvailable(shader.Spirv);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FormattedStoreLoadsItsDescriptorWithAVectorDerivedOffset(bool d16)
    {
        // After the conditional conversion, the first active lane selects a 16-byte V# in a scalar buffer.
        var program = Program(
            Sopc(0, "SCmpEqU32", Gen5Operand.Scalar(4), Operand(0)),
            Branch(4, "SCbranchScc1", 1),
            Vop1(8, "VCvtU32F32", 0, Gen5Operand.Vector(0)),
            ReadFirstLane(12, 4, 0),
            Sop2(16, "SLshlB32", 4, Gen5Operand.Scalar(4), Operand(4)),
            ScalarBufferLoad(20, 0, 8, count: 4, dynamicOffsetRegister: 4),
            BufferAccess(28, d16 ? "BufferStoreFormatD16X" : "BufferStoreFormatX", 8, vectorData: 0),
            EndProgram(36));
        var request = Request(program, userDataCount: 5);
        var store = request.Memory.Find(28)!;
        Assert.Empty(request.BufferCandidateTableByMemoryIndex);

        if (d16)
        {
            Assert.False(store.DeviceDescriptor);
            Assert.Equal(BufferDescriptorProvenance.Runtime, store.BufferDescriptor?.Provenance);
            return;
        }

        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        Assert.True(store.DeviceDescriptor);
        Gen5MipStatisticsTests.ValidateWhenAvailable(shader.Spirv);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void PhysicalBufferLoadsPreserveGlc(bool glc, bool formatted)
    {
        var load = BufferLoad(16, 16, formatted: formatted);
        load = load with { Control = ((Gen5BufferMemoryControl)load.Control!) with { Glc = glc } };
        var program = formatted ? Program(load with { Pc = 0 }, EndProgram(8)) : Program(
            ReadFirstLane(0, 12, 0),
            MoveScalar(4, 13, 0),
            ScalarLoad(8, 12, 16, count: 4),
            load,
            EndProgram(24));
        var request = Request(program, tableBlock: formatted);
        if (formatted) request.Resources.Info.Buffers[0].DescriptorFormat = 22;
        else Assert.True(request.Memory.Find(16)!.DeviceDescriptor);
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        Gen5MipStatisticsTests.ValidateWhenAvailable(shader.Spirv);

        var words = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(shader.Spirv.AsSpan());
        var physicalPointers = new HashSet<uint>();
        var sawPhysicalLoad = false;
        var sawVolatilePhysicalLoad = false;
        for (var offset = 5; offset < words.Length; offset += (int)(words[offset] >> 16))
        {
            var opcode = (SpirvOp)(ushort)words[offset];
            if (opcode == SpirvOp.ConvertUToPtr) physicalPointers.Add(words[offset + 2]);
            // A GLC access reads the member of a Coherent word in a program that hands data over, else an indexed word.
            if (opcode is SpirvOp.AccessChain or SpirvOp.PtrAccessChain && physicalPointers.Contains(words[offset + 3])) physicalPointers.Add(words[offset + 2]);
            if (opcode != SpirvOp.Load || !physicalPointers.Contains(words[offset + 3])) continue;

            sawPhysicalLoad = true;
            Assert.Equal(6u, words[offset] >> 16);
            Assert.Equal(4u, words[offset + 5]);
            sawVolatilePhysicalLoad |= (words[offset + 4] & 3u) == 3u;
        }
        Assert.True(sawPhysicalLoad);
        Assert.Equal(glc, sawVolatilePhysicalLoad);
    }

    // A typed load through a runtime descriptor converts with the instruction format, not the descriptor's.
    [Theory]
    [InlineData(1u)]
    [InlineData(4u)]
    public void ATypedLoadThroughARuntimeDescriptorCompiles(uint components)
    {
        const uint Format32Float = 22;
        var load = BufferLoad(16, 16, dwords: components, formatted: true);
        load = load with
        {
            Opcode = "T" + load.Opcode,
            Control = ((Gen5BufferMemoryControl)load.Control!) with { Typed = true, TypedFormat = Format32Float },
        };
        var program = Program(
            ReadFirstLane(0, 12, 0),
            MoveScalar(4, 13, 0),
            ScalarLoad(8, 12, 16, count: 4),
            load,
            EndProgram(24));
        Assert.True(Extract(program).Memory.Find(16)!.DeviceDescriptor);
        var request = Request(program);

        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        Gen5MipStatisticsTests.ValidateWhenAvailable(shader.Spirv);
    }
}
