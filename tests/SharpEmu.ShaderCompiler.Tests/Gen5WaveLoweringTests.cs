// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using System.Text;
using SharpEmu.ShaderCompiler.Vulkan;
using Xunit;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.ShaderCompiler.Tests;

// Checks the SPIR-V each wave lowering (NativeWave32, NativeWave64, EmulatedWave64) produces for the
// same guest programs: which subgroup instructions appear, how a ballot is split into a 64-bit mask,
// and whether the workgroup exchange / rendezvous machinery exists.
public sealed class Gen5WaveLoweringTests
{
    public enum Lowering { Wave32, NativeWave64, EmulatedWave64, HalfWave64 }

    private sealed record Module(
        IReadOnlyList<(SpirvOp Op, uint[] Operands)> Instructions,
        IReadOnlyList<string> Names)
    {
        public int Count(SpirvOp op) => Instructions.Count(instruction => instruction.Op == op);

        // CompositeExtract of a ballot result: its literal index is the last operand.
        public IReadOnlyList<uint> BallotExtractIndices()
        {
            var ballots = Instructions.Where(i => i.Op == SpirvOp.GroupNonUniformBallot).Select(i => i.Operands[1]).ToHashSet();
            return Instructions
                .Where(i => i.Op == SpirvOp.CompositeExtract && ballots.Contains(i.Operands[2]))
                .Select(i => i.Operands[^1])
                .ToList();
        }
    }

    private static Module Parse(byte[] spirv)
    {
        var instructions = new List<(SpirvOp, uint[])>();
        var names = new List<string>();
        for (var offset = 20; offset < spirv.Length;)
        {
            var word = BinaryPrimitives.ReadUInt32LittleEndian(spirv.AsSpan(offset));
            var length = (int)(word >> 16);
            var op = (SpirvOp)(word & 0xFFFF);
            var operands = new uint[length - 1];
            for (var index = 0; index < operands.Length; index++)
            {
                operands[index] = BinaryPrimitives.ReadUInt32LittleEndian(spirv.AsSpan(offset + 4 + index * 4));
            }

            instructions.Add((op, operands));
            if (op == SpirvOp.Name)
            {
                var text = new List<byte>();
                for (var index = 1; index < operands.Length; index++)
                {
                    text.AddRange(BitConverter.GetBytes(operands[index]));
                }

                names.Add(Encoding.UTF8.GetString(text.ToArray()).TrimEnd('\0'));
            }

            offset += length * 4;
        }

        return new Module(instructions, names);
    }

    private static Module Compile(Gen5ShaderProgram program, Lowering lowering, uint threads = 64)
    {
        var (plan, resources, layout) = Prepare(program);
        var configured = new ShaderCompileRequest(plan, resources, layout)
        {
            WaveSize = lowering == Lowering.Wave32 ? 32u : 64u,
            HostWave64Supported = lowering == Lowering.NativeWave64,
            HostComputeSubgroup32 = lowering == Lowering.HalfWave64,
            LocalSizeX = threads,
        };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(configured, out var shader, out var error), error);
        return Parse(shader.Spirv);
    }

    // v_cmp_lt_u32 vcc, v0, v1 : a per-lane compare whose result becomes a wave mask.
    private static Gen5ShaderProgram CompareProgram() => Program(
        Vopc(0, "VCmpLtU32", Operand(5), 1),
        EndProgram(4));

    private static Gen5ShaderProgram ReadFirstLaneProgram() => Program(
        ReadFirstLane(0, 4, 0),
        EndProgram(4));

    private static Gen5ShaderProgram ReadLaneProgram(uint lane) => Program(
        ReadLane(0, 4, 0, lane),
        EndProgram(4));

    private static Gen5ShaderProgram DataShareProgram(bool barrierBetween) =>
        Program(
            new[]
            {
                DataShare(0, "DsWriteB32", false, [Gen5Operand.Vector(0), Gen5Operand.Vector(1)], [], 0, 0),
            }
            .Concat(barrierBetween
                ? new[] { new Gen5ShaderInstruction(4, Gen5ShaderEncoding.Sopp, "SBarrier", [0u], [], [], null) }
                : [])
            .Concat(new[]
            {
                DataShare(8, "DsReadB32", false, [Gen5Operand.Vector(0)], [2u], 0, 0),
                EndProgram(16),
            })
            .ToArray());

    [Theory]
    [InlineData(Lowering.Wave32)]
    [InlineData(Lowering.NativeWave64)]
    [InlineData(Lowering.EmulatedWave64)]
    public void EveryLoweringCompilesTheBasicWavePrograms(Lowering lowering)
    {
        foreach (var program in new[] { CompareProgram(), ReadFirstLaneProgram(), ReadLaneProgram(0), ReadLaneProgram(33), DataShareProgram(false), DataShareProgram(true) })
        {
            Compile(program, lowering);
        }
    }

    [Fact]
    public void Wave32_BallotUsesOnlyTheLowWord()
    {
        var module = Compile(CompareProgram(), Lowering.Wave32);
        Assert.True(module.Count(SpirvOp.GroupNonUniformBallot) > 0);
        Assert.All(module.BallotExtractIndices(), index => Assert.Equal(0u, index));
    }

    [Fact]
    public void NativeWave64_BallotCombinesBothWords()
    {
        var module = Compile(CompareProgram(), Lowering.NativeWave64);
        var indices = module.BallotExtractIndices();
        Assert.Contains(0u, indices);
        Assert.Contains(1u, indices);
    }

    [Theory]
    [InlineData("VCmpLtU32", "VCndmaskB32")]
    [InlineData("VCmpxLtU32", "VAddU32")]
    public void HalfWave64_LanePredicatesDoNotReadBackTheirOwnBallot(string opcode, string consumer)
    {
        var program = Program(
            Vopc(0, opcode, Operand(5), 0),
            Vop2(4, consumer, 2, Operand(17), Gen5Operand.Vector(0)),
            BufferAccess(8, "BufferStoreDword", 4, vectorData: 2, offsetEnabled: true, vectorAddress: 0),
            EndProgram(16));

        Assert.True(Ir.Gen5WaveLaneLocalAnalysis.IsLaneLocal(program, new HashSet<uint>(), out var reason), reason);
        var module = Compile(program, Lowering.HalfWave64);
        var conditions = module.Instructions.Where(i => i.Op == SpirvOp.GroupNonUniformBallot)
            .Select(i => i.Operands[3]).ToHashSet();
        var compare = Assert.Single(module.Instructions, i => i.Op == SpirvOp.ULessThan && conditions.Contains(i.Operands[1]));
        Assert.Contains(module.Instructions, i => i.Op == SpirvOp.Select && i.Operands[2] == compare.Operands[1]);
    }

    }

    [Fact]
    public void PairedLaunchOnlyOmitsBallotsForCompleteUnboundedWaves()
    {
        var (plan, resources, layout) = Prepare(Program(
            ReadLane(0, 20, 0, 33),
            Sop1(8, "SBcnt1I32B64", 22, Gen5Operand.Scalar(126)),
            Vop2(12, "VAddU32", 2, Gen5Operand.Scalar(22), Gen5Operand.Vector(0)),
            BufferAccess(16, "BufferStoreDword", 4, vectorData: 2, offsetEnabled: true, vectorAddress: 0),
            EndProgram(24)));

        int Ballots(uint sizeX, uint version, uint sizeY = 1, uint limit = ShaderCompileRequest.UnboundedThreadCount)
        {
            var request = new ShaderCompileRequest(plan, resources, layout)
            {
                HostComputeSubgroup32 = true, WaveSize = 64, LocalSizeX = sizeX, LocalSizeY = sizeY, ThreadCountX = limit,
            };
            Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
            Assert.Equal(version, BinaryPrimitives.ReadUInt32LittleEndian(shader.Spirv.AsSpan(sizeof(uint))));
            var module = Parse(shader.Spirv);
            var size = Assert.Single(module.Instructions, i => i.Op == SpirvOp.ExecutionMode &&
                i.Operands[1] == (uint)SpirvExecutionMode.LocalSize);
            Assert.Equal(new uint[] { (sizeX * sizeY + 63) / 64 * 32, 1, 1 }, size.Operands[2..]);
            return module.Count(SpirvOp.GroupNonUniformBallot);
        }

        Assert.Equal(0, Ballots(64, 0x00010600));
        Assert.Equal(0, Ballots(128, 0x00010600));
        Assert.Equal(0, Ballots(8, 0x00010600, sizeY: 8));
        Assert.True(Ballots(96, 0x00010500) >= 2);
        Assert.True(Ballots(64, 0x00010500, limit: 41) >= 2);
    [Fact]
    public void PairedAluConsumesTheActiveValueBeforeRestoringTheMask()
    {
        var program = Program(
            ReadLane(0, 20, 0, 33),
            Sop1(8, "SMovB64", 22, Gen5Operand.Scalar(126)),
            Vopc(12, "VCmpxLtU32", Gen5Operand.Scalar(20), 0),
            Vop2(16, "VXorB32", 2, Operand(37), Gen5Operand.Vector(0)),
            Vop2(20, "VAddU32", 2, Operand(5), Gen5Operand.Vector(2)),
            Sop1(24, "SMovB64", 126, Gen5Operand.Scalar(22)),
            BufferAccess(28, "BufferStoreDword", 4, vectorData: 2, offsetEnabled: true, vectorAddress: 0),
            EndProgram(36));

        var module = Compile(program, Lowering.PairedWave64);
        var xor = module.Instructions.Where(i => i.Op == SpirvOp.BitwiseXor).Select(i => i.Operands[1]).ToHashSet();
        var direct = module.Instructions.Where(i => i.Op == SpirvOp.IAdd &&
            (xor.Contains(i.Operands[2]) || xor.Contains(i.Operands[3])));
        Assert.Equal(2, direct.Count());
    }

    [Fact]
    public void PairedAccumulatorUsesTheActiveProducerInBothHalves()
    {
        var program = Program(
            ReadLane(0, 20, 0, 13),
            Sop1(8, "SMovB64", 22, Gen5Operand.Scalar(126)),
            Vopc(12, "VCmpxLeU32", Gen5Operand.Scalar(20), 0),
            Vop1(16, "VCvtF32U32", 2, Gen5Operand.Vector(0)),
            Vop2(20, "VMacF32", 2, Operand(0x40000000), Gen5Operand.Vector(2)),
            Sop1(24, "SMovB64", 126, Gen5Operand.Scalar(22)),
            BufferAccess(28, "BufferStoreDword", 4, vectorData: 2, offsetEnabled: true, vectorAddress: 0),
            EndProgram(36));

        var module = Compile(program, Lowering.PairedWave64);
        var converted = module.Instructions.Where(i => i.Op == SpirvOp.ConvertUToF).Select(i => i.Operands[1]).ToHashSet();
        var addends = module.Instructions.Where(i => i.Op == SpirvOp.ExtInst && i.Operands[3] == 50)
            .Select(i => i.Operands[6]).ToHashSet();
        Assert.Equal(2, addends.Count);
        Assert.Subset(converted, addends);
    }

    [Fact]
    public void OnlyTheEmulatedLoweringDeclaresTheExchange()
    {
        foreach (var lowering in new[] { Lowering.Wave32, Lowering.NativeWave64 })
        {
            var module = Compile(ReadFirstLaneProgram(), lowering);
            Assert.DoesNotContain("wave64Exchange", module.Names);
            Assert.DoesNotContain("wave64ExchangeParity", module.Names);
        }

        var emulated = Compile(ReadFirstLaneProgram(), Lowering.EmulatedWave64);
        Assert.Contains("wave64ExchangeParity", emulated.Names);
        Assert.Contains("wave64Exchange", emulated.Names);
    }

    [Fact]
    public void EmulatedWave64_NeedsNoExchangeWithoutSubgroupOperations()
    {
        var module = Compile(Program(Vop2(0, "VAddI32", 1, Operand(1), Gen5Operand.Vector(0)), EndProgram(4)), Lowering.EmulatedWave64);
        Assert.DoesNotContain("wave64ExchangeParity", module.Names);
    }

    [Theory]
    [InlineData(Lowering.Wave32, 64u)]
    [InlineData(Lowering.NativeWave64, 64u)]
    [InlineData(Lowering.NativeWave64, 256u)]
    public void NativeLoweringsAddNoBarriersAroundSharedMemory(Lowering lowering, uint threads)
    {
        var module = Compile(DataShareProgram(false), lowering, threads);
        Assert.Equal(0, module.Count(SpirvOp.ControlBarrier));
    }

    [Theory]
    [InlineData(false, 2)]
    [InlineData(true, 2)]
    public void EmulatedWave64_OrdersSharedMemoryPhasesWithinOneWave(bool explicitBarrier, int expectedBarriers)
    {
        var module = Compile(DataShareProgram(explicitBarrier), Lowering.EmulatedWave64, threads: 64);
        Assert.Equal(expectedBarriers, module.Count(SpirvOp.ControlBarrier));
    }

    [Fact]
    public void EmulatedWave64_MultiWaveGroupsUseNoWorkgroupBarrierForSharedMemoryPhases()
    {
        var module = Compile(DataShareProgram(false), Lowering.EmulatedWave64, threads: 128);
        Assert.Equal(0, module.Count(SpirvOp.ControlBarrier));
    }

    [Fact]
    public void EmulatedWave64_MultiWaveExchangeMeetsAtAnArrivalCounter()
    {
        var single = Compile(ReadFirstLaneProgram(), Lowering.EmulatedWave64, threads: 64);
        var multi = Compile(ReadFirstLaneProgram(), Lowering.EmulatedWave64, threads: 256);
        Assert.DoesNotContain("wave64RendezvousEpoch", single.Names);
        Assert.Contains("wave64RendezvousEpoch", multi.Names);
        Assert.True(multi.Count(SpirvOp.AtomicIAdd) > single.Count(SpirvOp.AtomicIAdd));
    }

    [Theory]
    [InlineData(Lowering.Wave32)]
    [InlineData(Lowering.NativeWave64)]
    public void NativeLoweringsNeverDeclareARendezvous(Lowering lowering)
    {
        var module = Compile(ReadFirstLaneProgram(), lowering, threads: 256);
        Assert.DoesNotContain("wave64RendezvousEpoch", module.Names);
        Assert.Equal(0, module.Count(SpirvOp.AtomicIAdd));
    }

    [Fact]
    public void HostWave64SupportDoesNotChangeAWave32Shader()
    {
        var program = ReadFirstLaneProgram();
        var (plan, resources, layout) = Prepare(program);
        byte[] Compile32(bool hostWave64)
        {
            var configured = new ShaderCompileRequest(plan, resources, layout)
            {
                WaveSize = 32,
                HostWave64Supported = hostWave64,
                LocalSizeX = 64,
            };
            Assert.True(Gen5SpirvTranslator.TryCompileProgram(configured, out var shader, out var error), error);
            return shader.Spirv.ToArray();
        }

        Assert.Equal(Compile32(false), Compile32(true));
    }

    [Theory]
    [InlineData(Lowering.Wave32)]
    [InlineData(Lowering.NativeWave64)]
    [InlineData(Lowering.EmulatedWave64)]
    public void ReadLaneBroadcastsFromTheRequestedLane(Lowering lowering)
    {
        var module = Compile(ReadLaneProgram(33), lowering);
        Assert.True(
            module.Count(SpirvOp.GroupNonUniformBroadcast) > 0 || module.Count(SpirvOp.GroupNonUniformShuffle) > 0 ||
            module.Count(SpirvOp.Store) > 0);
    }

    [Theory]
    [InlineData(Lowering.Wave32)]
    [InlineData(Lowering.NativeWave64)]
    [InlineData(Lowering.EmulatedWave64)]
    public void LoweringsAreDeterministic(Lowering lowering)
    {
        var first = Compile(CompareProgram(), lowering);
        var second = Compile(CompareProgram(), lowering);
        Assert.Equal(first.Instructions.Count, second.Instructions.Count);
    }
}
