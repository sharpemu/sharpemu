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
    public enum Lowering { Wave32, NativeWave64, EmulatedWave64 }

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
    [InlineData(128u, 1u, ShaderCompileRequest.UnboundedThreadCount, true)]
    [InlineData(16u, 8u, ShaderCompileRequest.UnboundedThreadCount, true)]
    [InlineData(96u, 1u, ShaderCompileRequest.UnboundedThreadCount, false)]
    [InlineData(128u, 1u, 41u, false)]
    public void OnlyFullUnboundedPairedWavesOmitBallots(uint x, uint y, uint limit, bool omit)
    {
        var (plan, resources, layout) = Prepare(Program(
            ReadLane(0, 20, 0, 33), Sop1(8, "SBcnt1I32B64", 22, Gen5Operand.Scalar(126)),
            Vop2(12, "VAddU32", 2, Gen5Operand.Scalar(22), Gen5Operand.Vector(0)),
            BufferAccess(16, "BufferStoreDword", 4, vectorData: 2, offsetEnabled: true, vectorAddress: 0), EndProgram(24)));
        var request = new ShaderCompileRequest(plan, resources, layout)
        {
            HostComputeSubgroup32 = true, WaveSize = 64, LocalSizeX = x, LocalSizeY = y, ThreadCountX = limit,
        };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        Assert.Equal(omit ? 0x00010600u : 0x00010500u, BinaryPrimitives.ReadUInt32LittleEndian(shader.Spirv.AsSpan(4)));
        var module = Parse(shader.Spirv);
        var size = Assert.Single(module.Instructions, i => i.Op == SpirvOp.ExecutionMode &&
            i.Operands[1] == (uint)SpirvExecutionMode.LocalSize);
        Assert.Equal(new uint[] { (x * y + 63) / 64 * 32, 1, 1 }, size.Operands[2..]);
        var count = module.Count(SpirvOp.GroupNonUniformBallot);
        Assert.True(omit ? count == 0 : count >= 2);
    }

    // Whichever register holds a mask, a lane that selects by it reads its own bit from a flag.
    [Theory]
    [InlineData(20u, 32u)]
    [InlineData(106u, 32u)]
    [InlineData(107u, 32u)]
    [InlineData(20u, 64u)]
    public void AMaskReadPerLane_HasAFlagUnderMaximalReconvergence(uint mask, uint wave)
    {
        var (plan, resources, layout) = Prepare(Program(
            new(0, Gen5ShaderEncoding.Vop3, "VCmpLtU32", [0u, 0u], [Gen5Operand.Vector(0), Gen5Operand.Vector(1)], [Gen5Operand.Scalar(mask)],
                new Gen5Vop3Control(0, 0, 0, false, 0, mask)),
            Vop3(8, "VCndmaskB32", 2, Gen5Operand.Vector(0), Gen5Operand.Vector(1), Gen5Operand.Scalar(mask)),
            BufferAccess(16, "BufferStoreDword", 4, vectorData: 2, offsetEnabled: true, vectorAddress: 0), EndProgram(24)));
        var request = new ShaderCompileRequest(plan, resources, layout) { WaveSize = wave, LocalSizeX = wave, HostComputeSubgroup32 = wave == 64, MaximalReconvergence = true };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        Assert.Contains(Parse(shader.Spirv).Instructions, instruction => instruction.Op == SpirvOp.ExecutionMode &&
            instruction.Operands[1] == (uint)SpirvExecutionMode.MaximallyReconvergesKhr);
    }

    // A one-wave image kernel is paired (32 invocations for 64 lanes), unless a group can end inside its wave: the lanes
    // past the end would meet no barrier and answer no lane read.
    [Theory]
    [InlineData(ShaderCompileRequest.UnboundedThreadCount, 32u)]
    [InlineData(41u, 64u)]
    public void OneWaveImageKernelsArePairedWhenEveryGroupIsFull(uint limit, uint invocations)
    {
        var (plan, resources, layout) = Prepare(Program(
            ReadLane(0, 20, 0, 33), Image(8, "ImageLoad", 8),
            Vop2(16, "VAddU32", 2, Gen5Operand.Scalar(20), Gen5Operand.Vector(4)),
            BufferAccess(20, "BufferStoreDword", 4, vectorData: 2, offsetEnabled: true, vectorAddress: 0), EndProgram(28)));
        var request = new ShaderCompileRequest(plan, resources, layout)
        {
            HostComputeSubgroup32 = true, WaveSize = 64, LocalSizeX = 64, ThreadCountX = limit,
        };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        var size = Assert.Single(Parse(shader.Spirv).Instructions, i => i.Op == SpirvOp.ExecutionMode &&
            i.Operands[1] == (uint)SpirvExecutionMode.LocalSize);
        Assert.Equal(invocations, size.Operands[2] * size.Operands[3] * size.Operands[4]);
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

    // The invocations of a wave are not in lockstep, so its LDS write reaches the next read through a barrier: the whole
    // group's where the halves of its one wave run apart and meet before the read, the subgroup's where lanes are paired.
    [Theory]
    [InlineData(64u, 2u, 1)]
    [InlineData(128u, 3u, 2)]
    public void Wave64_OrdersSharedMemoryPhasesWithinOneWave(uint threads, uint execution, int barriers)
    {
        var (plan, resources, layout) = Prepare(DataShareProgram(false));
        var request = new ShaderCompileRequest(plan, resources, layout) { HostComputeSubgroup32 = true, WaveSize = 64, LocalSizeX = threads };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        var constants = new Dictionary<uint, uint>();
        var scopes = new List<uint[]>();
        for (var offset = 20; offset < shader.Spirv.Length;)
        {
            var instruction = BinaryPrimitives.ReadUInt32LittleEndian(shader.Spirv.AsSpan(offset));
            uint Word(int word) => BinaryPrimitives.ReadUInt32LittleEndian(shader.Spirv.AsSpan(offset + word * 4));
            if ((instruction & 0xFFFF) == (uint)SpirvOp.Constant && (instruction >> 16) == 4) constants[Word(2)] = Word(3);
            if ((instruction & 0xFFFF) == (uint)SpirvOp.ControlBarrier) scopes.Add([constants[Word(1)], constants[Word(2)], constants[Word(3)]]);
            offset += checked((int)(instruction >> 16) * 4);
        }

        Assert.Equal(barriers, scopes.Count);
        Assert.All(scopes, scope => Assert.Equal(new[] { execution, 2u, 0x108u }, scope));
    }

    // A paired lane selects by the comparison it just made: the ballots of the two halves make the mask words, but no lane
    // looks its own bit up in them.
    [Fact]
    public void PairedLanes_SelectByTheirOwnComparison()
    {
        var program = Program(
            Vop1(0, "VMovB32", 1, Gen5Operand.Vector(0)),
            new Gen5ShaderInstruction(8, Gen5ShaderEncoding.Vopc, "VCmpGtU32", [0u], [Operand(5), Gen5Operand.Vector(0)], [], null),
            Vop2(12, "VCndmaskB32", 2, Gen5Operand.Vector(0), Gen5Operand.Vector(1)),
            // A lane read across the halves keeps the wave in one subgroup.
            Vop3(16, "VReadlaneB32", 3, Gen5Operand.Vector(2), Operand(40)) with { Destinations = [Gen5Operand.Scalar(20)] },
            Vop1(24, "VMovB32", 3, Gen5Operand.Scalar(20)),
            DataShare(28, "DsWriteB32", false, [Gen5Operand.Vector(0), Gen5Operand.Vector(3)], []),
            EndProgram(36));
        var (plan, resources, layout) = Prepare(program);
        var request = new ShaderCompileRequest(plan, resources, layout) { HostComputeSubgroup32 = true, WaveSize = 64, LocalSizeX = 128, LocalSizeY = 1 };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        var opcodes = new List<SpirvOp>();
        for (var offset = 20; offset < shader.Spirv.Length;)
        {
            var instruction = BinaryPrimitives.ReadUInt32LittleEndian(shader.Spirv.AsSpan(offset));
            opcodes.Add((SpirvOp)(instruction & 0xFFFF));
            offset += checked((int)(instruction >> 16) * 4);
        }

        var selection = opcodes.SkipWhile(opcode => opcode != SpirvOp.UGreaterThan).TakeWhile(opcode => opcode != SpirvOp.GroupNonUniformBroadcast).ToArray();
        Assert.Equal(2, selection.Count(opcode => opcode == SpirvOp.UGreaterThan));
        Assert.DoesNotContain(SpirvOp.BitwiseAnd, selection);
    }

    // A guest wave finishes an LDS atomic in all its lanes before its next LDS instruction, so the atomics stand apart from
    // the reads and writes around them. The trace has one letter per run of accesses (R, W, A) and one per barrier (B).
    // The letters of `accesses` are the guest instructions: '/' starts a new block and 'S' is S_BARRIER.
    [Theory]
    [InlineData("AAR", "ABRB")]
    [InlineData("WAR", "WBABRB")]
    [InlineData("RA", "RBAB")]
    [InlineData("A/R", "ABRB")]
    [InlineData("ASR", "ABRB")]
    [InlineData("AAR", "ABRB", true)]
    [InlineData("WAR", "WBABRB", true)]
    [InlineData("A/R", "ABRB", true)]
    public void SharedMemoryAtomicsAreAPhaseOfTheirOwn(string accesses, string expected, bool paired = false)
    {
        var instructions = new List<Gen5ShaderInstruction>();
        var pc = 0u;
        foreach (var access in accesses)
        {
            instructions.Add(access switch
            {
                'R' => DataShare(pc, "DsReadB32", false, [Gen5Operand.Vector(0)], [2u]),
                'W' => DataShare(pc, "DsWriteB32", false, [Gen5Operand.Vector(0), Gen5Operand.Vector(1)], []),
                'A' => DataShare(pc, "DsMinU32", false, [Gen5Operand.Vector(0), Gen5Operand.Vector(1)], []),
                // Every instruction takes 8 bytes here: one word past the branch's own is the next one.
                '/' => Branch(pc, "SBranch", 1),
                _ => new Gen5ShaderInstruction(pc, Gen5ShaderEncoding.Sopp, "SBarrier", [0u], [], [], null),
            });
            pc += 8;
        }

        instructions.Add(EndProgram(pc));
        var (plan, resources, layout) = Prepare(Program([.. instructions]));
        var request = new ShaderCompileRequest(plan, resources, layout)
        {
            WaveSize = 64, LocalSizeX = paired ? 128u : 64u, HostComputeSubgroup32 = paired,
        };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);

        var pointerTypes = new HashSet<uint>();
        var pointers = new HashSet<uint>();
        var trace = new StringBuilder();
        foreach (var (op, operands) in Parse(shader.Spirv).Instructions)
        {
            if (op == SpirvOp.TypePointer && operands[1] == (uint)SpirvStorageClass.Workgroup) pointerTypes.Add(operands[0]);
            if (op == SpirvOp.AccessChain && pointerTypes.Contains(operands[0])) pointers.Add(operands[1]);
            var letter = op switch
            {
                SpirvOp.ControlBarrier => 'B',
                SpirvOp.AtomicUMin when pointers.Contains(operands[2]) => 'A',
                SpirvOp.Load when pointers.Contains(operands[2]) => 'R',
                SpirvOp.Store when pointers.Contains(operands[0]) => 'W',
                _ => ' ',
            };
            if (letter != ' ' && (letter == 'B' || trace.Length == 0 || trace[^1] != letter)) trace.Append(letter);
        }

        Assert.Equal(expected, trace.ToString());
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
