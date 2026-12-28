// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Tests.Resources;
using SharpEmu.ShaderCompiler.Vulkan;
using Xunit;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.ShaderCompiler.Tests;

public sealed class Gen5DataShareAtomicStageTests
{
    public static TheoryData<string, int, bool> Atomics => new()
    {
        { "DsAddU32", 2, false },
        { "DsSubU32", 2, false },
        { "DsIncU32", 2, false },
        { "DsDecU32", 2, false },
        { "DsMinI32", 2, false },
        { "DsMaxI32", 2, false },
        { "DsMinU32", 2, false },
        { "DsMaxU32", 2, false },
        { "DsAndB32", 2, false },
        { "DsOrB32", 2, false },
        { "DsXorB32", 2, false },
        { "DsAddRtnU32", 2, true },
        { "DsOrRtnB32", 2, true },
        { "DsWrxchgRtnB32", 2, true },
        { "DsCmpstB32", 3, false },
        { "DsCmpstRtnB32", 3, true },
        { "DsMskorB32", 3, false },
        { "DsMinF32", 2, false },
        { "DsMaxF32", 2, false },
        { "DsAddU64", 3, false },
        { "DsOrB64", 3, false },
    };

    [Theory]
    [MemberData(nameof(Atomics))]
    public void DataShareAtomicsAreNotEmittedOnTheLdsOfAGraphicsStage(
        string opcode,
        int sourceCount,
        bool returnsValue)
    {
        var sources = Enumerable
            .Range(0, sourceCount)
            .Select(index => Gen5Operand.Vector((uint)index))
            .ToArray();
        var program = Program(
            DataShare(0, opcode, gds: false, sources, returnsValue ? [4u] : []),
            EndProgram(8));

        // A vertex or pixel stage keeps the LDS in a per-invocation Private array, where an OpAtomic
        // instruction is invalid SPIR-V (and can crash the driver's pipeline compiler).
        Assert.DoesNotContain(CompiledOpcodes(program, ShaderStage.Pixel), IsAtomic);
        // A compute workgroup and a mesh thread group share their LDS, so they keep the atomics.
        Assert.Contains(CompiledOpcodes(program, ShaderStage.Compute), IsAtomic);
        Assert.Contains(CompiledMeshOpcodes(program), IsAtomic);
    }

    [Theory]
    [InlineData("DsAppend", SpirvOp.AtomicIAdd, 0u, 1u, 64u, 0)]
    [InlineData("DsConsume", SpirvOp.AtomicISub, 0u, 5u, 64u, 1)]
    [InlineData("DsAppend", SpirvOp.AtomicIAdd, 4u, 8u, 32u, 3)]
    [InlineData("DsAppend", SpirvOp.AtomicIAdd, 16u, 20u, 64u, 9)]
    [InlineData("DsConsume", SpirvOp.AtomicISub, 60u, 0u, 64u, 15)]
    [InlineData("DsConsume", SpirvOp.AtomicISub, 60u, 4u, 64u, -1)]
    public void LocalCounterAddsM0AndTheByteOffsetWithinTheGroupAllocation(
        string opcode, SpirvOp atomic, uint m0, uint offset, uint waveSize, int expectedWord)
    {
        var program = Program(
            MoveScalar(0, 124, m0),
            DataShare(8, opcode, false, [Gen5Operand.Scalar(124)], [1], offset0: offset),
            EndProgram(16));
        var (plan, resources, layout) = Prepare(program);
        var request = new ShaderCompileRequest(plan, resources, layout)
        {
            LocalSizeX = 128, ThreadCountX = 128, WaveSize = waveSize, LocalDataShareDwords = 16,
            HostComputeSubgroup32 = true, HostWave64Supported = false,
        };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);

        // An atomic can still appear in a block whose only incoming branch is constant false.
        var words = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(shader.Spirv);
        var constants = new Dictionary<uint, uint>();
        var indices = new Dictionary<uint, uint>();
        var guards = new Dictionary<uint, uint>();
        uint block = 0, falseId = 0;
        var updates = 0;
        for (var i = 5; i < words.Length; i += (int)(words[i] >> 16))
        {
            switch ((SpirvOp)(words[i] & 0xffff))
            {
                case SpirvOp.ConstantFalse: falseId = words[i + 2]; break;
                case SpirvOp.Constant: constants[words[i + 2]] = words[i + 3]; break;
                case SpirvOp.AccessChain: indices[words[i + 2]] = words[i + 4]; break;
                case SpirvOp.BranchConditional: guards[words[i + 2]] = words[i + 1]; break;
                case SpirvOp.Label: block = words[i + 1]; break;
                case SpirvOp.AtomicIAdd or SpirvOp.AtomicISub:
                    Assert.Equal(atomic, (SpirvOp)(words[i] & 0xffff));
                    Assert.Equal(expectedWord < 0, guards[block] == falseId);
                    if (expectedWord >= 0)
                        Assert.Equal((uint)expectedWord, constants[indices[words[i + 3]]]);
                    updates++;
                    break;
            }
        }
        Assert.Equal(1, updates);
    }

    // The GDS is shared by every wave of every stage, so its float min and max stay atomic in a pixel shader.
    [Theory]
    [InlineData("DsMinF32")]
    [InlineData("DsMaxF32")]
    public void GlobalDataShareFloatMinMaxStaysAtomicInAPixelStage(string opcode)
    {
        var program = Program(
            DataShare(0, opcode, gds: true, [Gen5Operand.Vector(0), Gen5Operand.Vector(1)], []),
            EndProgram(8));

        Assert.Contains((ushort)SpirvOp.AtomicCompareExchange, CompiledOpcodes(program, ShaderStage.Pixel));
    }

    private static bool IsAtomic(ushort opcode) =>
        opcode is >= (ushort)SpirvOp.AtomicLoad and <= (ushort)SpirvOp.AtomicXor;

    private static HashSet<ushort> CompiledOpcodes(Gen5ShaderProgram program, ShaderStage stage) =>
        CompiledOpcodes(Request(program, stage));

    // A mesh thread group of 64 lanes with 16 dwords of LDS.
    private static HashSet<ushort> CompiledMeshOpcodes(Gen5ShaderProgram program)
    {
        var (plan, resources, layout) = Prepare(program, ShaderStage.Mesh);
        return CompiledOpcodes(new ShaderCompileRequest(plan, resources, layout)
        {
            WaveSize = 64, LocalSizeX = 64,
            Mesh = new MeshShaderConfiguration(64, 64, 0, 21, 63, 16, false, 32),
        });
    }

    private static HashSet<ushort> CompiledOpcodes(ShaderCompileRequest request)
    {
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        return new SpirvModuleInspector(shader.Spirv).Opcodes;
    }
}
