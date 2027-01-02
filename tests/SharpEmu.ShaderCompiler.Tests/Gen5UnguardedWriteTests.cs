// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.ShaderCompiler.Ir;
using Xunit;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.ShaderCompiler.Tests;

// Random programs of nested ifs, else arms and loops, run lane by lane twice: with every vector register write held back in
// the lanes EXEC leaves out, and with the writes the plan calls unobserved spilling garbage there. The lanes that run must
// see the same values, and every register the same at the end, when all lanes store it.
public sealed class Gen5UnguardedWriteTests
{
    private const uint Exec = 126;
    private const int Lanes = 8;
    private const uint Registers = 7;

    private sealed class Writer(Random random)
    {
        public readonly List<Gen5ShaderInstruction> Code = [];
        private uint _saved = 20;
        private uint _counter = 20;

        private uint Any() => (uint)random.Next((int)Registers);

        private int Add(Gen5ShaderInstruction instruction)
        {
            Code.Add(instruction with { Pc = (uint)Code.Count * 4 });
            return Code.Count - 1;
        }

        private void Compare() => Add(Vopc(0, "VCmpxLtU32", Operand((uint)random.Next(64)), Any()));

        // Skips to the next instruction when no lane runs.
        private void Close(int branch) => Code[branch] = Branch((uint)branch * 4, Code[branch].Opcode, (short)(Code.Count - branch - 1));

        public void Block(int depth)
        {
            for (var count = random.Next(2, 6); count > 0; count--)
            {
                switch (random.Next(depth > 0 ? 15 : 11))
                {
                    case 0: Add(MoveVector(0, Any(), (uint)random.Next(64))); break;
                    case 1 or 2: Add(Vop2(0, "VAddU32", Any(), Operand((uint)random.Next(9)), Gen5Operand.Vector(Any()))); break;
                    case 3: Add(Vop2(0, "VMacF32", Any(), Gen5Operand.Vector(Any()), Gen5Operand.Vector(Any()))); break;
                    case 4:
                        var half = random.Next(2) == 0 ? "LoadShortD16Hi" : "LoadShortD16";
                        Add(random.Next(3) == 0 ? BufferAccess(0, "Buffer" + half, 8, vectorData: Any(), offsetEnabled: true, vectorAddress: Any())
                            : GlobalMemory(0, "Global" + half, 0, Any(), Any(), 0));
                        break;
                    case 5: Add(Vop1(0, "VCvtF32F16", Any(), Gen5Operand.Vector(Any()))); break;
                    case 6: Add(Vop1(0, "VMovB32", Any(), Gen5Operand.Vector(Any())) with { Control = new Gen5SdwaControl(6, 0, 5, 6, false, false, 0, 0, 0, false, null) }); break;
                    case 7: Add(Vop2(0, "VCndmaskB32", Any(), Gen5Operand.Vector(Any()), Gen5Operand.Vector(Any()))); break;
                    case 8:
                        Add(Vop3(0, random.Next(2) == 0 ? "VPermlane16B32" : "VPermlanex16B32", Any(), Gen5Operand.Vector(Any()),
                            Operand((uint)random.Next(Lanes)), Operand(0)) with { Control = new Gen5Vop3Control(0, 0, 0, false, (uint)random.Next(4), null) });
                        break;
                    case 9: Add(DataShare(0, random.Next(2) == 0 ? "DsReadU16D16Hi" : "DsReadU16D16", false, [Gen5Operand.Vector(Any())], [Any()])); break;
                    case 10: Add(Vop1(0, "VMovB32", Any(), Gen5Operand.Vector(Any())) with { Control = new Gen5SdwaControl(5, 2, 4, 6, false, false, 0, 0, 0, false, null) }); break;
                    case 11 or 12: If(depth, arms: random.Next(1, 3)); break;
                    case 13: If(depth, arms: 2); break;
                    default: Loop(depth); break;
                }
            }
        }

        private void If(int depth, int arms)
        {
            var saved = _saved;
            _saved += 2;
            if (random.Next(2) == 0)
            {
                Add(Sop1(0, "SMovB64", saved, Gen5Operand.Scalar(Exec)));
                Compare();
            }
            else
            {
                Add(Vopc(0, "VCmpLtU32", Operand((uint)random.Next(64)), Any()));
                Add(Sop1(0, "SAndSaveexecB64", saved, Gen5Operand.Scalar(106)));
            }

            var skips = random.Next(4) != 0;
            var skip = skips ? Add(Branch(0, "SCbranchExecz", 0)) : -1;
            Block(depth - 1);
            if (skips) Close(skip);
            if (arms == 2)
            {
                Add(Sop2(0, "SAndn2B64", Exec, Gen5Operand.Scalar(saved), Gen5Operand.Scalar(Exec)));
                skip = skips ? Add(Branch(0, "SCbranchExecz", 0)) : -1;
                Block(depth - 1);
                if (skips) Close(skip);
            }

            Add(Sop1(0, "SMovB64", Exec, Gen5Operand.Scalar(saved)));
        }

        // Every lane leaves after at most three turns.
        private void Loop(int depth)
        {
            var saved = _saved;
            _saved += 2;
            var counter = _counter++;
            Add(MoveVector(0, counter, 0));
            Add(Sop1(0, "SMovB64", saved, Gen5Operand.Scalar(Exec)));
            var head = Add(Vopc(0, "VCmpxGtU32", Operand((uint)random.Next(1, 4)), counter));
            if (random.Next(2) == 0) Compare();
            var leave = Add(Branch(0, "SCbranchExecz", 0));
            Block(depth - 1);
            Add(Vop2(0, "VAddU32", counter, Operand(1), Gen5Operand.Vector(counter)));
            Add(Branch(0, "SBranch", (short)(head - Code.Count - 1)));
            Close(leave);
            Add(Sop1(0, "SMovB64", Exec, Gen5Operand.Scalar(saved)));
        }

        public Gen5ShaderProgram Finish()
        {
            for (uint register = 0; register < Registers; register++)
                Add(BufferAccess(0, "BufferStoreDword", 4, vectorData: register, vectorAddress: 30, offsetEnabled: true));
            Add(EndProgram(0));
            return Program([.. Code]);
        }
    }

    // The values the running lanes compute, in order, and the registers at the end.
    private static List<uint> Run(Gen5ShaderProgram program, Gen5VectorObservationPlan? plan, int seed,
        IReadOnlyDictionary<uint, uint>? offsets = null)
    {
        var garbage = new Random(seed);
        var start = new Random(7);
        var registers = new uint[64, Lanes];
        for (var register = 0; register < 64; register++)
            for (var lane = 0; lane < Lanes; lane++) registers[register, lane] = (uint)start.Next(64) | (uint)start.Next(64) << 16;
        var scalars = new uint[128];
        scalars[Exec] = (1u << Lanes) - 1;
        var seen = new List<uint>();
        var instructions = program.Instructions;
        for (int at = 0, steps = 0; instructions[at].Opcode != "SEndpgm"; at++)
        {
            Assert.True(++steps < 100_000);
            var instruction = instructions[at];
            uint Scalar(int source) => scalars[instruction.Sources[source].Value];
            switch (instruction.Opcode)
            {
                case "SMovB64": scalars[instruction.Destinations[0].Value] = Scalar(0); continue;
                case "SAndn2B64": scalars[instruction.Destinations[0].Value] = Scalar(0) & ~Scalar(1); continue;
                case "SAndSaveexecB64":
                    var mask = Scalar(0);
                    scalars[instruction.Destinations[0].Value] = scalars[Exec];
                    scalars[Exec] &= mask;
                    continue;
                case "SBranch" or "SCbranchExecz":
                    if (instruction.Opcode == "SBranch" || scalars[Exec] == 0)
                    {
                        Assert.True(Gen5IrBranchResolver.Instance.TryGetBranchTarget(instruction, out var target));
                        at = (int)target / 4 - 1;
                    }

                    continue;
            }

            var exec = scalars[Exec];
            var compared = 0u;
            // A permute reads the lanes as they were before it.
            var permuted = instruction.Opcode.StartsWith("VPermlane", StringComparison.Ordinal)
                ? Enumerable.Range(0, Lanes).Select(lane => registers[instruction.Sources[0].Value, lane]).ToArray() : [];
            for (var lane = 0; lane < Lanes; lane++)
            {
                var runs = (exec >> lane & 1) != 0;
                uint Read(int source) => instruction.Sources[source] is { Kind: Gen5OperandKind.VectorRegister } operand
                    ? registers[operand.Value, lane] : instruction.Sources[source] is { Kind: Gen5OperandKind.LiteralConstant } literal
                    ? literal.Value : instruction.Sources[source].Value - 128;
                if (instruction.Opcode.StartsWith("VCmp", StringComparison.Ordinal))
                {
                    var holds = instruction.Opcode.Contains("Lt", StringComparison.Ordinal) ? Read(0) < Read(1) % 97 : Read(0) > Read(1);
                    if (runs && holds) compared |= 1u << lane;
                    continue;
                }

                if (instruction.Opcode == "BufferStoreDword" && instruction.Control is Gen5BufferMemoryControl store)
                {
                    if (runs) seen.Add(registers[store.VectorData, lane]);
                    continue;
                }

                var destination = instruction.Destinations[0].Value;
                var old = registers[destination, lane];
                var address = instruction.Control switch
                {
                    Gen5GlobalMemoryControl load => registers[load.VectorAddress, lane],
                    Gen5BufferMemoryControl load => registers[load.VectorAddress, lane],
                    _ => 0u,
                };
                var (result, kept) = instruction.Opcode switch
                {
                    "VMovB32" when instruction.Control is Gen5SdwaControl { DestinationSelect: 5 } => (Read(0) << 16 | (old & 0xFFFF), 0u),
                    "VMovB32" when instruction.Control is Gen5SdwaControl => (Read(0) >> 16, 0u),
                    "VMovB32" => (Read(0), 0u),
                    "VAddU32" => (Read(0) + Read(1), 0u),
                    "VMacF32" => (Read(0) * 5 + Read(1) + old, 0u),
                    "VCvtF32F16" => ((Read(0) & 0xFFFF) * 3, 0u),
                    "VCndmaskB32" => ((scalars[106] >> lane & 1) != 0 ? Read(1) : Read(0), 0u),
                    "GlobalLoadShortD16" or "BufferLoadShortD16" => ((address * 11 & 0xFFFF) | (old & 0xFFFF0000), 0xFFFF0000),
                    "GlobalLoadShortD16Hi" or "BufferLoadShortD16Hi" => (address * 13 << 16 | (old & 0xFFFF), 0xFFFFu),
                    "DsReadU16D16" => ((Read(0) * 11 & 0xFFFF) | (old & 0xFFFF0000), 0u),
                    "DsReadU16D16Hi" => (Read(0) * 13 << 16 | (old & 0xFFFF), 0u),
                    "VPermlane16B32" or "VPermlanex16B32" => (Permute(), 0u),
                    _ => throw new InvalidOperationException(instruction.Opcode),
                };

                // Fetch-inactive (bit 0) reads a lane that does not run too; else it gives zero (bit 1) or keeps the old value.
                uint Permute()
                {
                    var source = (lane + (int)Read(1)) % Lanes;
                    var flags = ((Gen5Vop3Control)instruction.Control!).OperandSelect;
                    return (flags & 1) != 0 || (exec >> source & 1) != 0 ? permuted[source] : (flags & 2) != 0 ? 0 : old;
                }

                if (runs)
                {
                    if (offsets?.TryGetValue(instruction.Pc, out var offset) == true) Assert.Equal(offset, address);
                    seen.Add(result & ~kept);
                    registers[destination, lane] = result;
                }
                else if (plan?.UnobservedWrites(instruction.Pc).Contains(destination) == true)
                {
                    registers[destination, lane] = ((uint)garbage.Next() * 2 & ~kept) | (old & kept);
                }
            }

            if (instruction.Opcode.StartsWith("VCmpx", StringComparison.Ordinal)) scalars[Exec] = compared;
            else if (instruction.Opcode.StartsWith("VCmp", StringComparison.Ordinal)) scalars[106] = compared;
        }

        return seen;
    }

    [Fact]
    public void WritesCalledUnobservedChangeNothingInRandomPrograms()
    {
        long free = 0, writes = 0, constants = 0;
        for (var seed = 0; seed < 5000; seed++)
        {
            var writer = new Writer(new Random(seed));
            writer.Block(3);
            var program = writer.Finish();
            var plan = Gen5VectorObservationAnalysis.Analyze(program, wave32: false, quads: false, laneOwnLoad: static _ => true);
            Assert.NotNull(plan);
            free += plan.WriteCount;
            writes += program.Instructions.Count(static instruction => instruction.Destinations is [{ Kind: Gen5OperandKind.VectorRegister }, ..]);
            var offsets = Gen5VectorObservationAnalysis.ConstantLoadOffsets(program, plan);
            constants += offsets.Count;
            var expected = Run(program, null, seed, offsets);
            Assert.True(expected.SequenceEqual(Run(program, plan, seed)), $"seed {seed}");
        }

        // The plan must be worth testing.
        Assert.True(free * 8 > writes && constants > 100, $"{free} of {writes}, {constants} constants");
    }
}
