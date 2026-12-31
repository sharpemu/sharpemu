// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Numerics;

namespace SharpEmu.ShaderCompiler.Ir;

public readonly record struct VectorRegisterSet(UInt128 Low, UInt128 High)
{
    public bool IsEmpty => Low == UInt128.Zero && High == UInt128.Zero;

    public bool Contains(uint register) =>
        register < 128
            ? ((Low >> (int)register) & UInt128.One) != 0
            : register < 256 && ((High >> (int)(register - 128)) & UInt128.One) != 0;

    public VectorRegisterSet With(uint register) =>
        register < 128 ? this with { Low = Low | (UInt128.One << (int)register) }
        : register < 256 ? this with { High = High | (UInt128.One << (int)(register - 128)) }
        : this;

    public VectorRegisterSet Union(VectorRegisterSet other) => new(Low | other.Low, High | other.High);

    public VectorRegisterSet Except(VectorRegisterSet other) => new(Low & ~other.Low, High & ~other.High);

    public int Count => PopCount(Low) + PopCount(High);

    public Enumerator GetEnumerator() => new(this);

    public struct Enumerator(VectorRegisterSet set)
    {
        private UInt128 _low = set.Low;
        private UInt128 _high = set.High;

        public int Current { get; private set; }

        public bool MoveNext()
        {
            if (_low != UInt128.Zero)
            {
                Current = (int)UInt128.TrailingZeroCount(_low);
                _low &= _low - UInt128.One;
                return true;
            }

            if (_high != UInt128.Zero)
            {
                Current = 128 + (int)UInt128.TrailingZeroCount(_high);
                _high &= _high - UInt128.One;
                return true;
            }

            return false;
        }
    }

    private static int PopCount(UInt128 value) =>
        BitOperations.PopCount((ulong)value) + BitOperations.PopCount((ulong)(value >> 64));
}

public sealed class Gen5VectorObservationPlan(IReadOnlyDictionary<uint, VectorRegisterSet> unobserved)
{
    internal Gen5LaneMasks? Masks { get; init; }

    public VectorRegisterSet UnobservedWrites(uint pc) => unobserved.TryGetValue(pc, out var set) ? set : default;

    public int WriteCount => unobserved.Values.Sum(static set => set.Count);
}

// Walk backwards with the lanes that still need each register. A write may run unguarded if EXEC covers them.
public static class Gen5VectorObservationAnalysis
{
    private const uint ExecLow = 126;
    private const uint ExecHigh = 127;
    private const int RegisterCount = 256;
    // The low halves of the registers, then the high ones.
    private const int HalfCount = 2 * RegisterCount;
    private const int MaxSweeps = 64;

    // Cross-lane reads need every lane. Only a full write replaces the entire dword.
    private readonly record struct Effect(
        VectorRegisterSet Reads,
        VectorRegisterSet CrossReads,
        VectorRegisterSet Writes,
        VectorRegisterSet FullWrites)
    {
        // The registers of which an instruction reads one half only.
        public VectorRegisterSet LowReads { get; init; }
        public VectorRegisterSet HighReads { get; init; }

        // The half a D16 load fills, as an index of the wanted lanes, or -1. It keeps the other half and reads neither.
        private readonly int _half;
        public int FilledHalf { get => _half - 1; init => _half = value + 1; }
    }

    // laneOwnLoad: whether the buffer load at a PC has no effect in a lane that does not run (it reads a bound buffer, or asks
    // EXEC before it reports a page). Nothing wants the address of such a lane then.
    public static Gen5VectorObservationPlan? Analyze(Gen5ShaderProgram program, bool wave32,
        IReadOnlyDictionary<uint, uint[]>? relativeOffsets = null, bool launchIsFull = true, bool quads = true,
        Func<uint, bool>? laneOwnLoad = null)
    {
        var instructions = program.Instructions;
        if (instructions.Count == 0)
        {
            return null;
        }

        var effects = new Effect[instructions.Count];
        for (var index = 0; index < instructions.Count; index++)
        {
            if (!TryDescribe(instructions[index], relativeOffsets, out effects[index], quads))
            {
                return null;
            }

            if (instructions[index].Control is Gen5BufferMemoryControl && laneOwnLoad?.Invoke(instructions[index].Pc) == true)
            {
                effects[index] = effects[index] with { CrossReads = default };
            }

            effects[index] = WithHalves(instructions[index], effects[index]);
        }

        if (BuildSuccessors(instructions) is not { } successors ||
            Gen5LaneMasks.Build(instructions, successors, index => effects[index].Writes, wave32, launchIsFull) is not { } masks)
        {
            return null;
        }

        for (var index = 0; index < instructions.Count; index++)
        {
            // It reads the first lane that runs, and lane 0 when none does.
            if (instructions[index].Opcode == "VReadfirstlaneB32" && masks.RunsSomeLane(index))
            {
                effects[index] = effects[index] with { CrossReads = default };
            }
        }

        // The lanes that want each register as a block starts; null until the block has been walked.
        var wantedIn = new int[]?[masks.BlockCount];
        var wanted = new int[HalfCount];
        var unobserved = new Dictionary<uint, VectorRegisterSet>();
        var settled = false;
        for (var sweep = 0; !settled; sweep++)
        {
            if (sweep == MaxSweeps)
            {
                return null;
            }

            // Only the sweep in which all blocks agree proves which writes need no guard.
            unobserved.Clear();
            settled = true;
            for (var at = masks.Order.Count - 1; at >= 0; at--)
            {
                var block = masks.Order[at];
                WantedAtEnd(masks, block, wantedIn, wanted);
                for (var index = masks.BlockEnd(block) - 1; index >= masks.BlockStart(block); index--)
                {
                    var dead = StepBack(masks, index, instructions[index], effects[index], wanted);
                    if (settled && !dead.IsEmpty) unobserved[instructions[index].Pc] = dead;
                }

                if (wantedIn[block] is not { } known || !wanted.AsSpan().SequenceEqual(known))
                {
                    wanted.CopyTo(wantedIn[block] ??= new int[HalfCount], 0);
                    settled = false;
                }
            }
        }

        return new Gen5VectorObservationPlan(unobserved) { Masks = masks };
    }

    // The global loads from a scalar base whose offset register holds one constant in every lane that runs them, by PC. The
    // register was set by a V_MOV whose EXEC covers the load's, and nothing wrote it on any path between them.
    public static IReadOnlyDictionary<uint, uint> ConstantLoadOffsets(Gen5ShaderProgram program, Gen5VectorObservationPlan plan)
    {
        var instructions = program.Instructions;
        var result = new Dictionary<uint, uint>();
        static bool IsLoad(Gen5ShaderInstruction instruction) =>
            instruction.Control is Gen5GlobalMemoryControl { UsesFlatAddress: false, ScalarAddress: < 125 } &&
            instruction.Opcode.StartsWith("GlobalLoad", StringComparison.Ordinal);
        var offsets = instructions.Where(IsLoad).Select(static load => ((Gen5GlobalMemoryControl)load.Control!).VectorAddress).ToHashSet();
        if (offsets.Count == 0 || plan.Masks is not { } masks)
        {
            return result;
        }

        var written = new VectorRegisterSet[instructions.Count];
        for (var index = 0; index < instructions.Count; index++)
        {
            if (!TryDescribe(instructions[index], null, out var effect, quads: true)) return result;
            written[index] = effect.Writes;
        }

        // Per register: the constant and the lanes that hold it.
        var ends = new Dictionary<uint, (uint Value, int Lanes)>?[masks.BlockCount];
        for (var settled = false; !settled;)
        {
            settled = true;
            result.Clear();
            foreach (var block in masks.Order)
            {
                var state = Enter(block);
                for (var index = masks.BlockStart(block); index < masks.BlockEnd(block); index++)
                {
                    var instruction = instructions[index];
                    if (IsLoad(instruction) && state.TryGetValue(((Gen5GlobalMemoryControl)instruction.Control!).VectorAddress, out var held) &&
                        masks.Covers(held.Lanes, masks.ExecAt(index)))
                    {
                        result[instruction.Pc] = held.Value;
                    }

                    // A mask made again names other lanes.
                    if (masks.Makes(index))
                    {
                        foreach (var register in state.Where(entry => masks.BeforeInstruction(index, entry.Value.Lanes) != entry.Value.Lanes)
                                     .Select(static entry => entry.Key).ToArray())
                            state.Remove(register);
                    }

                    foreach (var register in written[index]) state.Remove((uint)register);
                    if (instruction is { Opcode: "VMovB32", Control: null, Destinations: [{ Kind: Gen5OperandKind.VectorRegister } target], Sources: [var source] } &&
                        offsets.Contains(target.Value) && Constant(source) is { } value)
                    {
                        state[target.Value] = (value, masks.ExecAt(index));
                    }
                }

                if (ends[block] is not { } known || known.Count != state.Count || state.Any(entry => !known.TryGetValue(entry.Key, out var old) || old != entry.Value))
                {
                    ends[block] = state;
                    settled = false;
                }
            }
        }

        return result;

        static uint? Constant(Gen5Operand source) => source.Kind == Gen5OperandKind.LiteralConstant ? source.Value
            : source is { Kind: Gen5OperandKind.EncodedConstant, Value: >= 128 and <= 192 } ? source.Value - 128 : null;

        // What every edge walked so far brings.
        Dictionary<uint, (uint Value, int Lanes)> Enter(int block)
        {
            Dictionary<uint, (uint Value, int Lanes)>? state = null;
            for (var predecessor = 0; predecessor < masks.BlockCount; predecessor++)
            {
                if (ends[predecessor] is not { } end || !masks.Successors(predecessor).Contains(block)) continue;

                var kept = end.Where(entry => masks.BeforeJoin(predecessor, block, entry.Value.Lanes) == entry.Value.Lanes);
                state = state is null ? kept.ToDictionary()
                    : state.Where(entry => kept.Contains(entry)).ToDictionary();
            }

            return block == 0 ? [] : state ?? [];
        }
    }

    private static void WantedAtEnd(Gen5LaneMasks masks, int block, int[]?[] wantedIn, int[] wanted)
    {
        Array.Fill(wanted, Gen5LaneMasks.Empty);
        foreach (var successor in masks.Successors(block))
        {
            if (wantedIn[successor] is not { } next)
            {
                continue;
            }

            // The lanes a skipped arm would have run are none.
            var none = masks.EmptyOnEdge(block, successor);
            for (var register = 0; register < HalfCount; register++)
            {
                if (next[register] != Gen5LaneMasks.Empty)
                {
                    wanted[register] = masks.Union(wanted[register],
                        masks.Without(masks.BeforeJoin(block, successor, next[register]), none));
                }
            }
        }
    }

    // Takes the wanted lanes from after an instruction to before it. Returns its writes that need no guard.
    private static VectorRegisterSet StepBack(Gen5LaneMasks masks, int index, Gen5ShaderInstruction instruction, in Effect effect,
        int[] wanted)
    {
        if (masks.Makes(index))
        {
            for (var register = 0; register < HalfCount; register++)
            {
                wanted[register] = masks.BeforeInstruction(index, wanted[register]);
            }
        }

        var exec = masks.ExecAt(index);
        var dead = default(VectorRegisterSet);
        var filled = effect.FilledHalf;
        foreach (var register in effect.Writes)
        {
            if (filled >= 0 ? masks.Covers(exec, wanted[filled])
                : masks.Covers(exec, wanted[register]) && masks.Covers(exec, wanted[register + RegisterCount]))
            {
                dead = dead.With((uint)register);
            }
        }

        if (filled >= 0) wanted[filled] = masks.Without(wanted[filled], exec);
        foreach (var register in effect.FullWrites)
        {
            wanted[register] = masks.Without(wanted[register], exec);
            wanted[register + RegisterCount] = masks.Without(wanted[register + RegisterCount], exec);
        }

        // V_CNDMASK only needs its second source in lanes that select it.
        var selected = instruction.Opcode == "VCndmaskB32" && !effect.FullWrites.IsEmpty &&
            instruction.Sources is [var other, { Kind: Gen5OperandKind.VectorRegister } taken, ..] && other != taken ? (int)taken.Value : -1;
        foreach (var register in effect.Reads)
        {
            var lanes = register == selected ? masks.SelectedAt(index) : exec;
            if (!effect.HighReads.Contains((uint)register)) wanted[register] = masks.Union(wanted[register], lanes);
            if (!effect.LowReads.Contains((uint)register))
                wanted[register + RegisterCount] = masks.Union(wanted[register + RegisterCount], lanes);
        }

        foreach (var register in effect.CrossReads)
        {
            wanted[register] = wanted[register + RegisterCount] = Gen5LaneMasks.Every;
        }

        return dead;
    }

    // Follow a rounding input back through at most one arithmetic operation under the same EXEC.
    public static HashSet<uint> ReciprocalsFeedingRounding(Gen5ShaderProgram program)
    {
        var result = new HashSet<uint>();
        VectorRegisterSet direct = default, scaled = default;
        for (var index = program.Instructions.Count - 1; index >= 0; index--)
        {
            var instruction = program.Instructions[index];
            var rounds = instruction.Opcode is "VCeilF32" or "VFloorF32" or "VRndneF32" or "VTruncF32" or
                "VCvtI32F32" or "VCvtU32F32" or "VCvtRpiI32F32" or "VCvtFlrI32F32";
            if (!rounds && direct.IsEmpty && scaled.IsEmpty) continue;
            if (Gen5IrBranchResolver.Instance.IsBranch(instruction) || !TryDescribe(instruction, null, out var effect, quads: true) ||
                WritesExec(instruction))
            {
                direct = scaled = default;
                continue;
            }

            var feeds = instruction.Destinations is [{ Kind: Gen5OperandKind.VectorRegister } dst, ..] && direct.Contains(dst.Value);
            if (instruction.Opcode == "VRcpF32" && (feeds || scaled.Contains(instruction.Destinations[0].Value)))
                result.Add(instruction.Pc);
            direct = direct.Except(effect.Writes);
            scaled = scaled.Except(effect.Writes);
            if (rounds) direct = direct.Union(effect.Reads);
            else if (feeds && instruction.Opcode is "VMulF32" or "VAddF32" or "VSubF32" or "VSubrevF32")
                scaled = scaled.Union(effect.Reads);
        }
        return result;
    }

    // The image loads whose texel component a V_CVT_PKRTZ_F16_F32 operand still holds, by the conversion and operand: on the
    // straight path from the load nothing wrote the register or EXEC, so every lane that converts it loaded it. A load does not
    // filter; samples and gathers are left out.
    public static IReadOnlyDictionary<(uint Pc, int Source), uint> TexelsNarrowedToHalves(Gen5ShaderProgram program)
    {
        var result = new Dictionary<(uint Pc, int Source), uint>();
        var instructions = program.Instructions;
        if (!instructions.Any(static instruction => instruction.Opcode == "VCvtPkrtzF16F32") ||
            !instructions.Any(static instruction => instruction.Opcode is "ImageLoad" or "ImageLoadMip") ||
            BuildSuccessors(instructions) is not { } successors)
        {
            return result;
        }

        var joins = new bool[instructions.Count];
        for (var index = 0; index < successors.Length; index++)
        {
            foreach (var successor in successors[index]) joins[successor] |= successor != index + 1;
        }

        var texels = new Dictionary<uint, uint>();
        for (var index = 0; index < instructions.Count; index++)
        {
            var instruction = instructions[index];
            if (joins[index]) texels.Clear();
            if (Gen5IrBranchResolver.Instance.IsBranch(instruction) || !TryDescribe(instruction, null, out var effect, quads: true) ||
                WritesExec(instruction))
            {
                texels.Clear();
                continue;
            }

            if (instruction.Opcode == "VCvtPkrtzF16F32" && instruction.Control is null or Gen5Vop3Control)
            {
                for (var source = 0; source < 2; source++)
                {
                    if (instruction.Sources[source] is { Kind: Gen5OperandKind.VectorRegister, Value: var register } &&
                        texels.TryGetValue(register, out var load))
                    {
                        result[(instruction.Pc, source)] = load;
                    }
                }
            }

            foreach (var register in texels.Keys.Where(effect.Writes.Contains).ToArray()) texels.Remove(register);
            if (instruction is { Opcode: "ImageLoad" or "ImageLoadMip", Control: Gen5ImageControl { D16: false } })
            {
                foreach (var register in effect.Writes) texels[(uint)register] = instruction.Pc;
            }
        }

        return result;
    }

    public static bool PreservesUnreadVector(Gen5ShaderInstruction instruction, uint register) =>
        !Gen5IrBranchResolver.Instance.IsBranch(instruction) && !WritesExec(instruction) &&
        TryDescribe(instruction, null, out var effect, quads: true) && !effect.Reads.Contains(register) &&
        !effect.CrossReads.Contains(register) && !effect.Writes.Contains(register);

    internal static VectorRegisterSet Reads(Gen5ShaderInstruction instruction) =>
        TryDescribe(instruction, null, out var effect, quads: true)
            ? effect.Reads.Union(effect.CrossReads) : new VectorRegisterSet(UInt128.MaxValue, UInt128.MaxValue);

    // The vector registers that something other than these instructions reads.
    internal static VectorRegisterSet ReadsOutside(IEnumerable<Gen5ShaderInstruction> instructions, IEnumerable<uint> pcs) =>
        instructions.Where(instruction => !pcs.Contains(instruction.Pc))
            .Aggregate(default(VectorRegisterSet), static (read, instruction) => read.Union(Reads(instruction)));

    // An export, a GDS access or a lane write may use a value outside EXEC.
    internal static VectorRegisterSet ReadsAcrossLanes(Gen5ShaderInstruction instruction, bool quads) =>
        !TryDescribe(instruction, null, out var effect, quads) ? new VectorRegisterSet(UInt128.MaxValue, UInt128.MaxValue)
        : instruction.Encoding is Gen5ShaderEncoding.Exp || instruction.Control is Gen5DataShareControl { Gds: true } ? effect.Reads
        : instruction.Opcode == "VWritelaneB32" ? effect.Writes
        : effect.CrossReads;

    private static bool WritesExec(Gen5ShaderInstruction instruction) =>
        (Gen5ExecFullAnalysis.WrittenScalars(instruction, Gen5ExecFullAnalysis.IsWide(instruction.Opcode), wave32: false, out _) &
         (Gen5ExecFullAnalysis.Bit(ExecLow) | Gen5ExecFullAnalysis.Bit(ExecHigh))) != 0;

    private static bool TryDescribe(Gen5ShaderInstruction instruction, IReadOnlyDictionary<uint, uint[]>? relativeOffsets,
        out Effect effect, bool quads)
    {
        effect = default;
        var opcode = instruction.Opcode;
        if (opcode.Contains("Raw", StringComparison.Ordinal) ||
            opcode is "SSetpcB64" or "SSwappcB64" or "SRfeB64" or "SCbranchJoin" or "SCbranchGFork" or "SCbranchIFork")
        {
            return false;
        }

        var reads = default(VectorRegisterSet);
        for (var index = 0; index < instruction.Sources.Count; index++)
        {
            var source = instruction.Sources[index];
            if (source.Kind == Gen5OperandKind.VectorRegister)
            {
                reads = reads.With(source.Value);
                // The address of an LDS access and the count of a shift have 32 bits.
                if (opcode.Contains("64", StringComparison.Ordinal) &&
                    (index != 0 || instruction.Encoding != Gen5ShaderEncoding.Ds && opcode is not ("VLshlrevB64" or "VLshrrevB64" or "VAshrrevI64")))
                {
                    reads = reads.With(source.Value + 1);
                }
            }
        }

        var writes = default(VectorRegisterSet);
        for (var index = 0; index < instruction.Destinations.Count; index++)
        {
            var destination = instruction.Destinations[index];
            if (destination.Kind == Gen5OperandKind.VectorRegister)
            {
                writes = writes.With(destination.Value);
            }
        }

        effect = instruction.Encoding switch
        {
            Gen5ShaderEncoding.Vop1 or Gen5ShaderEncoding.Vop3 when opcode.StartsWith("VMovrel", StringComparison.Ordinal) =>
                DescribeRelativeMove(instruction, relativeOffsets, reads, writes),
            Gen5ShaderEncoding.Vop1 or Gen5ShaderEncoding.Vop2 or Gen5ShaderEncoding.Vop3 or Gen5ShaderEncoding.Vop3p or
                Gen5ShaderEncoding.Vopc or Gen5ShaderEncoding.Vintrp => DescribeVector(instruction, reads, writes),
            Gen5ShaderEncoding.Mubuf or Gen5ShaderEncoding.Mtbuf => DescribeBuffer(instruction, reads, writes),
            Gen5ShaderEncoding.Mimg => DescribeImage(instruction, reads, writes, quads),
            Gen5ShaderEncoding.Ds when opcode is "DsSwizzleB32" or "DsBpermuteB32" or "DsPermuteB32" =>
                new Effect(reads.Union(writes), reads, writes, default),
            // A FLAT address is a pair, and so is a GLOBAL one without a scalar base; the sources may name only its low half.
            Gen5ShaderEncoding.Flat when instruction.Control is Gen5GlobalMemoryControl memory =>
                DescribeLoad(opcode, memory is { UsesFlatAddress: false, ScalarAddress: < 125 }
                    ? reads.With(memory.VectorAddress) : reads.With(memory.VectorAddress).With(memory.VectorAddress + 1), writes),
            Gen5ShaderEncoding.Ds => DescribeLoad(opcode, reads, writes),
            _ => new Effect(reads.Union(writes), default, writes, default),
        };
        return true;
    }

    // For the walk back: the halves that an instruction reads or fills. Elsewhere a half counts as its register.
    private static Effect WithHalves(Gen5ShaderInstruction instruction, in Effect effect)
    {
        var opcode = instruction.Opcode;
        if (opcode.EndsWith("D16", StringComparison.Ordinal) || opcode.EndsWith("D16Hi", StringComparison.Ordinal))
        {
            // The sub-dword loads; a formatted one can fill both halves.
            if (!opcode.Contains("Load", StringComparison.Ordinal) || opcode.Contains("Format", StringComparison.Ordinal) ||
                instruction.Destinations is not [{ Kind: Gen5OperandKind.VectorRegister, Value: var target }]) return effect;
            var address = instruction.Control switch
            {
                Gen5GlobalMemoryControl { UsesFlatAddress: false, ScalarAddress: < 125 } global => default(VectorRegisterSet).With(global.VectorAddress),
                Gen5GlobalMemoryControl flat => default(VectorRegisterSet).With(flat.VectorAddress).With(flat.VectorAddress + 1),
                Gen5BufferMemoryControl buffer => (buffer.IndexEnabled || buffer.OffsetEnabled ? default(VectorRegisterSet).With(buffer.VectorAddress) : default)
                    .Union(buffer.IndexEnabled && buffer.OffsetEnabled ? default(VectorRegisterSet).With(buffer.VectorAddress + 1) : default),
                _ => new VectorRegisterSet(UInt128.MaxValue, UInt128.MaxValue),
            };
            return effect with
            {
                Reads = effect.Reads.Except(default(VectorRegisterSet).With(target)).Union(address),
                FilledHalf = (int)target + (opcode.EndsWith("Hi", StringComparison.Ordinal) ? RegisterCount : 0),
            };
        }

        VectorRegisterSet low = default, high = default, whole = effect.Writes.Except(effect.FullWrites);
        for (var index = 0; index < instruction.Sources.Count; index++)
        {
            if (instruction.Sources[index] is not { Kind: Gen5OperandKind.VectorRegister, Value: var register }) continue;

            // Bytes 0 to 3, then the words; 6 is the dword.
            var part = instruction.Control switch
            {
                Gen5SdwaControl sdwa when index < 2 => (index == 0 ? sdwa.Source0Select : sdwa.Source1Select) switch
                {
                    0 or 1 or 4 => 0, 2 or 3 or 5 => 1, _ => -1,
                },
                Gen5Vop3pControl mix when opcode == "VFmaMixF32" && (mix.OpSelHiMask >> index & 1) != 0 => (int)(mix.OpSelMask >> index & 1),
                null when opcode == "VCvtF32F16" => 0,
                _ => -1,
            };
            if (part == 0) low = low.With(register);
            else if (part == 1) high = high.With(register);
            else whole = whole.With(register);
        }

        return effect with { LowReads = low.Except(high.Union(whole)), HighReads = high.Except(low.Union(whole)) };
    }

    // A load fills its registers; the D16 forms keep a half of them, and so may anything else that returns a value.
    private static Effect DescribeLoad(string opcode, VectorRegisterSet reads, VectorRegisterSet writes) =>
        (opcode.Contains("Load", StringComparison.Ordinal) || opcode.StartsWith("DsRead", StringComparison.Ordinal)) &&
        !opcode.Contains("D16", StringComparison.Ordinal)
            ? new Effect(reads, default, writes, writes)
            : new Effect(reads.Union(writes), default, writes, default);

    // M0 picks the registers: any it can name may be read or written, and one that may be written may keep its value.
    private static Effect DescribeRelativeMove(Gen5ShaderInstruction instruction, IReadOnlyDictionary<uint, uint[]>? relativeOffsets,
        VectorRegisterSet reads, VectorRegisterSet writes)
    {
        var opcode = instruction.Opcode;
        var any = new VectorRegisterSet(UInt128.MaxValue, UInt128.MaxValue);
        if (relativeOffsets is null || !relativeOffsets.TryGetValue(instruction.Pc, out var offsets))
        {
            return opcode == "VMovrelsB32" ? new Effect(any, default, writes, writes) : new Effect(any, default, any, default);
        }

        var split = opcode == "VMovrelsd2B32";
        var written = default(VectorRegisterSet);
        foreach (var offset in offsets)
        {
            if (opcode != "VMovreldB32")
            {
                var register = instruction.Sources[0].Value + (split ? offset & 0x3FF : offset);
                reads = reads.With(split ? register : register % RegisterCount);
            }

            var target = instruction.Destinations[0].Value + (split ? (offset >> 16) & 0x3FF : offset);
            written = written.With(split ? target : target % RegisterCount);
        }

        return opcode == "VMovrelsB32" ? new Effect(reads, default, writes, writes) : new Effect(reads.Union(written), default, written, default);
    }

    private static Effect DescribeVector(Gen5ShaderInstruction instruction, VectorRegisterSet reads, VectorRegisterSet writes)
    {
        var opcode = instruction.Opcode;
        var cross = default(VectorRegisterSet);
        // DPP reads a lane that does not run as zero unless FI (fetch inactive) is set.
        if (instruction.Control is Gen5DppControl { FetchInactive: true } or Gen5Dpp8Control { FetchInactive: true } ||
            opcode is "VReadlaneB32" or "VReadfirstlaneB32" or "VPermlane16B32" or "VPermlanex16B32")
        {
            if (instruction.Sources is [{ Kind: Gen5OperandKind.VectorRegister } source, ..])
            {
                cross = cross.With(source.Value);
                if (opcode.Contains("64", StringComparison.Ordinal))
                {
                    cross = cross.With(source.Value + 1);
                }
            }
        }

        // The result is a pair when the first type in the name has 64 bits (V_CVT_F64_F32, not V_CVT_F32_F64).
        var wide = opcode.IndexOf("64", StringComparison.Ordinal);
        var narrow = opcode.IndexOf("32", StringComparison.Ordinal);
        if (wide >= 0 && (narrow < 0 || wide < narrow) && instruction.Destinations is [{ Kind: Gen5OperandKind.VectorRegister } pair, ..])
        {
            writes = writes.With(pair.Value + 1);
        }

        // V_PERMLANE keeps its flags in these bits. With FI and BOUND_CTRL clear a lane whose source lane does not run keeps
        // its old value.
        var permutes = opcode is "VPermlane16B32" or "VPermlanex16B32";
        var select = instruction.Control is Gen5Vop3Control vop3 ? vop3.OperandSelect : 0;

        // Accumulators read their destination without listing it. A 16-bit result, a sub-dword select and a lane DPP
        // turns off keep all or part of it.
        var partial =
            opcode.Contains("mac", StringComparison.OrdinalIgnoreCase) ||
            opcode.StartsWith("VDot", StringComparison.Ordinal) ||
            (!WritesDwordFromHalves(opcode) &&
                (opcode.Contains("16", StringComparison.Ordinal) || opcode.Contains("Pk", StringComparison.Ordinal))) ||
            instruction.Encoding is Gen5ShaderEncoding.Vintrp ||
            instruction.Control is Gen5DppControl or Gen5SdwaControl { DestinationSelect: not 6 } or
                Gen5SdwaControl { DestinationUnused: not 0 } ||
            (permutes ? (select & 3) == 0 : select != 0);
        // A lane write leaves the other lanes as they are, whether they run or not.
        return opcode == "VWritelaneB32" ? new Effect(reads, cross, writes, default)
            : partial ? new Effect(reads.Union(writes), cross, writes, default)
            : new Effect(reads, cross, writes, writes);
    }

    // The name has a 16-bit type, but it is a source's, a lane count or one of two halves that both are written.
    private static bool WritesDwordFromHalves(string opcode) =>
        opcode is "VCvtF32F16" or "VMadU32U16" or "VMadI32I16" or "VPermlane16B32" or "VPermlanex16B32" ||
        opcode.StartsWith("VCvtPk", StringComparison.Ordinal);

    private static Effect DescribeBuffer(Gen5ShaderInstruction instruction, VectorRegisterSet reads, VectorRegisterSet writes)
    {
        var address = default(VectorRegisterSet);
        if (instruction.Control is Gen5BufferMemoryControl buffer)
        {
            // An index, an offset, both or neither.
            reads = default;
            if (buffer.IndexEnabled || buffer.OffsetEnabled)
            {
                reads = reads.With(buffer.VectorAddress);
            }

            if (buffer.IndexEnabled && buffer.OffsetEnabled)
            {
                reads = reads.With(buffer.VectorAddress + 1);
            }

            // A runtime descriptor can report a missing page even for an inactive lane.
            address = reads;

            // Anything but a load reads its data registers, whichever way its operands list them.
            for (var dword = 0u; !instruction.Opcode.Contains("Load", StringComparison.Ordinal) && dword < Math.Max(buffer.DwordCount, 1); dword++)
            {
                reads = reads.With(buffer.VectorData + dword);
            }
        }

        // The decoder lists the data registers of a store as destinations.
        return instruction.Opcode.Contains("Store", StringComparison.Ordinal)
            ? new Effect(reads.Union(writes), default, default, default)
            : DescribeLoad(instruction.Opcode, reads, writes) with { CrossReads = address };
    }

    private static Effect DescribeImage(Gen5ShaderInstruction instruction, VectorRegisterSet reads, VectorRegisterSet writes, bool quads)
    {
        if (instruction.Control is not Gen5ImageControl image)
        {
            return new Effect(reads.Union(writes), default, writes, default);
        }

        // The sources may name only the base, or the unused end of a register list. A sample's address is
        // {offset}{bias}{reference}{gradients}{coordinates}{level or clamp}; A16 only packs it into fewer registers.
        var opcode = instruction.Opcode;
        var modifiers = opcode.StartsWith("ImageSample", StringComparison.Ordinal) ? opcode["ImageSample".Length..]
            : opcode.StartsWith("ImageGather4", StringComparison.Ordinal) ? opcode["ImageGather4".Length..] : "";
        var gradients = modifiers.Contains('D') || modifiers.Contains("Cd", StringComparison.Ordinal);
        var coordinates = image.Dimension switch { 0 => 1, 1 or 4 => 2, 7 => 4, _ => 3 };
        var addresses = coordinates + (gradients ? 6 : 0) + modifiers.Count(static modifier => modifier is 'O' or 'B' or 'C' or 'L') +
            (opcode.Contains("Mip", StringComparison.Ordinal) ? 1 : 0);
        reads = default;
        for (var component = 0; component < addresses; component++)
        {
            reads = reads.With(image.GetAddressRegister(component));
        }

        // An implicit level comes from the quad, including lanes outside EXEC.
        var cross = quads && !gradients && !modifiers.Contains('L') &&
            (opcode is "ImageGetLod" or "ImageGather4CBCl" || opcode.StartsWith("ImageSample", StringComparison.Ordinal)) ? reads : default;
        var gather = opcode.StartsWith("ImageGather", StringComparison.Ordinal);
        if (!gather && !opcode.StartsWith("ImageSample", StringComparison.Ordinal) &&
            !opcode.StartsWith("ImageLoad", StringComparison.Ordinal))
        {
            for (var offset = 0u; offset < 5; offset++)
            {
                reads = reads.With(image.VectorData + offset);
                writes = writes.With(image.VectorData + offset);
            }

            return opcode.StartsWith("ImageStore", StringComparison.Ordinal)
                ? new Effect(reads, cross, default, default)
                : new Effect(reads, cross, writes, default);
        }

        var dwords = gather ? 4 : BitOperations.PopCount(image.Dmask & 0xF);
        var loaded = default(VectorRegisterSet);
        for (var offset = 0; offset < (image.D16 ? (dwords + 1) / 2 : dwords); offset++)
        {
            loaded = loaded.With(image.VectorData + (uint)offset);
        }

        return new Effect(reads, cross, loaded, loaded);
    }

    internal static int[][]? BuildSuccessors(IReadOnlyList<Gen5ShaderInstruction> instructions)
    {
        var indexByPc = new Dictionary<uint, int>(instructions.Count);
        for (var index = 0; index < instructions.Count; index++)
        {
            indexByPc[instructions[index].Pc] = index;
        }

        var last = instructions[^1];
        var endPc = last.Pc + (uint)(last.Words.Count * sizeof(uint));
        var successors = new int[instructions.Count][];
        var resolver = Gen5IrBranchResolver.Instance;
        for (var index = 0; index < instructions.Count; index++)
        {
            var instruction = instructions[index];
            var next = index + 1 < instructions.Count ? index + 1 : -1;
            if (Gen5IrBranchResolver.IsTerminator(instruction))
            {
                successors[index] = [];
                continue;
            }

            var unconditional = Gen5IrBranchResolver.IsUnconditionalBranch(instruction);
            if (!unconditional && !resolver.IsConditional(instruction))
            {
                successors[index] = next < 0 ? [] : [next];
                continue;
            }

            if (!resolver.TryGetBranchTarget(instruction, out var targetPc))
            {
                return null;
            }

            var targets = new List<int>(2);
            if (indexByPc.TryGetValue(targetPc, out var target))
            {
                targets.Add(target);
            }
            else if (targetPc < endPc)
            {
                return null;
            }

            if (!unconditional && next >= 0 && !targets.Contains(next))
            {
                targets.Add(next);
            }

            successors[index] = [.. targets];
        }

        return successors;
    }
}
