// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.CompilerServices;
using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Ir;
using SharpEmu.ShaderCompiler.Resources;

namespace SharpEmu.Libs.Gpu.Buffers;

// A lane executing a global load also executed
// every vector definition back to the last branch boundary or change of EXEC.
// Analyze just that stretch, without assuming a full wave or a known predicate.
internal static class ActiveAddressWindows
{
    private readonly record struct Band(ulong Start, ulong End);
    private sealed record Handle(int Low, int High, long First, Band[]? Bands);
    private sealed record Proof(Handle[]? Handles);
    private static readonly ConditionalWeakTable<ShaderProgramInfo, Proof> Cache = new();
    private static readonly ConditionalWeakTable<ShaderProgramInfo, Proof> MixedCache = new();

    internal static bool TryAppend(ShaderProgramInfo program, ReadOnlySpan<DeviceAddressRange> ranges,
        ReadOnlySpan<uint> table, List<(ulong Start, ulong End)> windows, out bool narrowed, bool mixed = false)
    {
        narrowed = false;
        var proof = mixed ? MixedCache.GetValue(program, AnalyzeMixed) : Cache.GetValue(program, Analyze);
        if (proof.Handles is not { } handles || handles.Length != ranges.Length)
            return false;

        // Require exactly the same frozen pointer for every load, even in a
        // sibling that retains the full window. No guest memory reads here.
        for (var i = 0; i < handles.Length; ++i)
        {
            var handle = handles[i];
            var range = ranges[i];
            if (range.Handle != i || !range.Planned || range.Written || range.Size != DeviceAddressRangePlanner.MaxRangeBytes ||
                (range.Base & 3) != 0 || range.Base >= 1ul << 48 || program.DeviceAddressWindowBytes > (1ul << 48) - range.Base)
                return false;
            if ((uint)handle.Low >= table.Length || (uint)handle.High >= table.Length)
                return false;
            var pointer = table[handle.Low] | ((ulong)table[handle.High] << 32);
            if (pointer >= 1ul << 48 || (long)pointer + handle.First != (long)range.Base)
                return false;
        }

        for (var i = 0; i < handles.Length; ++i)
        {
            var start = ranges[i].Base;
            if (handles[i].Bands is not { } bands)
            {
                windows.Add((start, start + program.DeviceAddressWindowBytes));
                continue;
            }
            narrowed = true;
            foreach (var band in bands) windows.Add((start + band.Start, start + band.End));
        }
        return true;
    }

    private static Proof Analyze(ShaderProgramInfo program) => AnalyzeCore(program, false);
    private static Proof AnalyzeMixed(ShaderProgramInfo program) => AnalyzeCore(program, true);

    private static Proof AnalyzeCore(ShaderProgramInfo program, bool mixed)
    {
        if (program.Frontend is not null || program.Stage != ShaderStageKind.Compute || program.TessellationFactorBuffer >= 0 ||
            program.CallRecordCallees.Count != 0 || program.WritesDeviceAddresses ||
            program.Bindings is not { UsesFlattenedTable: true } ||
            program.Plan is not { DeviceAddressReadsWindowed: true } plan ||
            !program.DeviceAddressReadsWindowed || plan.DeviceAddressWindowBytes != program.DeviceAddressWindowBytes ||
            plan.Graph.Program.IsFusedProgram || Gen5ShaderCallLinker.IsLinked(plan.Graph.Program))
            return new(Handles: null);

        var analyzer = new Analyzer(plan.Graph.Program.Instructions);
        if (!analyzer.Index()) return new(Handles: null);

        var result = new Handle[plan.DeviceAddressRanges.Count];
        for (var i = 0; i < result.Length; i++)
        {
            var range = plan.DeviceAddressRanges[i];
            if (range.Handle != i || range.Written || range.Bounded ||
                !range.Plannable || range.MemoryIndices.Count == 0 ||
                !Candidate(range.BaseLow, plan, out var low) || !Candidate(range.BaseHigh, plan, out var high))
                return new(Handles: null);

            var first = Math.Min(0, range.FirstByte);
            // Proving only the pointer lets other dispatches in the same join
            // narrow their own windows. Keep every offset of these reads.
            // An SGPR pair can serve both scalar and global
            // loads. Preserve its entire range. For a pure global sibling the actual reaching
            // definitions, including every back edge, still have to prove both SGPRs.
            var retain = mixed
                ? range.MemoryIndices.Any(index => plan.Memory[index].Kind == MemoryResourceKind.ScalarAddress)
                : range.AlignScalarReads &&
                    (range.BaseLow.Kind == ScalarValueKind.Phi || range.BaseHigh.Kind == ScalarValueKind.Phi);
            List<Band>? spans = retain ? null : [];
            foreach (var index in range.MemoryIndices)
            {
                var memory = plan.Memory[index];
                var scalarRead = range.AlignScalarReads || (mixed && memory.Kind == MemoryResourceKind.ScalarAddress);
                if (memory.Access != MemoryAccess.Read || memory.PlanningOnly ||
                    !plan.Memory.TryGetIndex(memory.Pc, scalarRead ? memory.ComponentIndex : 0, out var emitted) || emitted != index ||
                    !analyzer.ByPc.TryGetValue(memory.Pc, out var use)) return new(Handles: null);
                var ins = analyzer.Code[use];
                if (scalarRead)
                {
                    if (memory.Kind != MemoryResourceKind.ScalarAddress ||
                        ins.Opcode is not ("SLoadDword" or "SLoadDwordx2" or "SLoadDwordx4" or "SLoadDwordx8" or "SLoadDwordx16") ||
                        ins.Control is not Gen5ScalarMemoryControl { DestinationCount: >= 1 and <= 16 } scalar ||
                        scalar.DestinationCount != ins.Destinations.Count || memory.ComponentIndex >= scalar.DestinationCount ||
                        ins.Sources is not [{ Kind: Gen5OperandKind.ScalarRegister, Value: < 101 } pointer, ..])
                        return new(Handles: null);
                    var delta = scalar.ImmediateOffsetBytes - first + memory.ComponentIndex * sizeof(uint);
                    if (delta < 0 || (ulong)delta + uint.MaxValue + sizeof(uint) > plan.DeviceAddressWindowBytes)
                        return new(Handles: null);
                    if (!analyzer.TableSource(plan, use, pointer.Value, low) ||
                        !analyzer.TableSource(plan, use, pointer.Value + 1, high)) return new(Handles: null);
                    // Every component must read through the original base. A mixture
                    // of flattened and dynamic destinations could overwrite it.
                    for (uint part = 0; part < scalar.DestinationCount; ++part)
                        if (!plan.Memory.TryGetIndex(memory.Pc, part, out var source) || !range.MemoryIndices.Contains(source))
                            return new(Handles: null);
                    if (spans is null) continue;
                    if (scalar.DynamicOffsetRegister is not { } reg || analyzer.LaneOffsets(use, reg) is not { } offsets)
                    {
                        spans = null;
                        continue;
                    }
                    foreach (var offset in offsets)
                    {
                        var start = ((ulong)delta + offset) & ~3ul;
                        spans.Add(new(start, start + sizeof(uint)));
                    }
                    continue;
                }
                if (memory.Kind != MemoryResourceKind.Global || memory.AddressIsFull || ins is not
                    {
                        Opcode: "GlobalLoadDword" or "GlobalLoadDwordx2" or "GlobalLoadDwordx3" or "GlobalLoadDwordx4",
                        Control: Gen5GlobalMemoryControl { ScalarAddress: < 101, UsesFlatAddress: false,
                            DynamicOffsetRegister: null, DwordCount: >= 1 and <= 4 } load
                    }) return new(Handles: null);

                if (!analyzer.TableSource(plan, use, load.ScalarAddress, low) ||
                    !analyzer.TableSource(plan, use, load.ScalarAddress + 1, high))
                    return new(Handles: null);
                var displacement = load.OffsetBytes - first;
                var width = load.DwordCount * sizeof(uint);
                if (displacement < 0 || (ulong)displacement + uint.MaxValue + width > plan.DeviceAddressWindowBytes)
                    return new(Handles: null);
                if (spans is null) continue;
                var values = analyzer.Read(use, Gen5Operand.Vector(load.VectorAddress));
                if (values is null)
                {
                    // Unknown index: this entire handle stays wide.
                    spans = null;
                    continue;
                }
                foreach (var value in values)
                {
                    var aligned = ((ulong)displacement + value) & ~3ul;
                    spans.Add(new(aligned, aligned + width));
                }
            }
            result[i] = new(low, high, first, spans is null ? null : Merge(spans));
        }
        return new(result);
    }

    // A phi is a hint for which slot to try, never evidence of equality.
    // TableSource must still prove the register at every actual instruction.
    private static bool Candidate(ScalarValue value, ShaderResourcePlan plan, out int word)
    {
        var slot = value.Kind == ScalarValueKind.Phi
            ? value.Operands.FirstOrDefault(static v => v.Kind == ScalarValueKind.ResourceTableWord)
            : value;
        word = -1;
        if (slot is not { Kind: ScalarValueKind.ResourceTableWord } || slot.Payload >= (ulong)plan.TableReads.Count)
            return false;
        word = (int)slot.Payload;
        return true;
    }

    private static Band[] Merge(List<Band> spans)
    {
        spans.Sort(static (a, b) => a.Start.CompareTo(b.Start));
        var last = 0;
        for (var i = 1; i < spans.Count; i++)
        {
            var previous = spans[last];
            // Filling small gaps can only widen the resulting union.
            if (spans[i].Start <= previous.End + 4096)
                spans[last] = new(previous.Start, Math.Max(previous.End, spans[i].End));
            else spans[++last] = spans[i];
        }
        return spans.GetRange(0, last + 1).ToArray();
    }

    private sealed class Analyzer(IReadOnlyList<Gen5ShaderInstruction> instructions)
    {
        internal readonly IReadOnlyList<Gen5ShaderInstruction> Code = instructions;
        internal readonly Dictionary<uint, int> ByPc = [];
        private readonly Dictionary<int, int> _edges = [];
        private readonly HashSet<int> _targets = [];
        private readonly Dictionary<int, uint[]?> _values = [];

        internal bool Index()
        {
            var resolver = Gen5IrBranchResolver.Instance;
            for (var i = 0; i < Code.Count; ++i)
            {
                var instruction = Code[i];
                var op = instruction.Opcode;
                if (!ByPc.TryAdd(instruction.Pc, i) ||
                    op.Contains("Movrel", StringComparison.OrdinalIgnoreCase) || op.Contains("GprIdx", StringComparison.OrdinalIgnoreCase) ||
                    op is "SSetpcB64" or "SSwappcB64" or "SRfeB64" or "SCbranchCallMismatch" ||
                    op.Contains("branch", StringComparison.OrdinalIgnoreCase) && !resolver.IsBranch(instruction))
                    return false;
            }
            for (var i = 0; i < Code.Count; ++i)
            {
                var ins = Code[i];
                if (!resolver.IsBranch(ins) || Gen5IrBranchResolver.IsTerminator(ins)) continue;
                if (!resolver.TryGetBranchTarget(ins, out var pc) || !ByPc.TryGetValue(pc, out var target)) return false;
                _edges.Add(i, target);
                _targets.Add(target);
            }
            return true;
        }

        // A load from an immutable flattened slot writes an SGPR irrespective of EXEC.
        // With a back edge into the live interval, check the entire loop body.
        internal bool TableSource(ShaderResourcePlan plan, int use, uint register, int word)
        {
            var index = plan.TableReads[word].Value.MemoryIndex;
            if ((uint)index >= plan.Memory.Count || !plan.Memory[index].PlanningOnly ||
                !plan.FlattenedSlotByMemoryIndex.TryGetValue(index, out var slot) || slot != word ||
                !ByPc.TryGetValue(plan.Memory[index].Pc, out var definition) || definition >= use ||
                Code[definition].Control is not Gen5ScalarMemoryControl) return false;
            var component = plan.Memory[index].ComponentIndex;
            if (!plan.Memory.TryGetIndex(plan.Memory[index].Pc, component, out var emitted) || emitted != index) return false;
            var dest = Gen5Operand.Scalar(register);
            var writes = Code[definition].Destinations;
            if (component >= writes.Count || writes[(int)component] != dest) return false;
            var end = use;
            int previous;
            do
            {
                previous = end;
                foreach (var (from, to) in _edges)
                {
                    if (to <= definition || to > end) continue;
                    if (from <= definition) return false;
                    end = Math.Max(end, from);
                }
            } while (end != previous);
            for (var i = definition + 1; i < end; ++i)
                if (Writes(Code[i], dest)) return false;
            return true;
        }

        // Native compute enters with at least one active lane. Require an
        // unchanged mask for the whole shader and an acyclic control graph.
        // Follow one SGPR definition through a shift to a first-lane read,
        // then union every reaching definition of that lane's vector input.
        internal uint[]? LaneOffsets(int use, uint offset)
        {
            if (Code.Count > 512 || _edges.Any(e => e.Value <= e.Key) || Code.Any(ChangesExec)) return null;
            int Definition(int read, uint register)
            {
                if (register > 101 && register is not (106 or 107)) return -1;
                var target = Gen5Operand.Scalar(register);
                for (var i = read - 1; i >= 0; --i)
                {
                    if (!Writes(Code[i], target)) continue;
                    return Code[i].Destinations.Count == 1 && Code[i].Destinations[0] == target &&
                        !_edges.Any(e => e.Key < i && e.Value > i && e.Value <= read) ? i : -1;
                }
                return -1;
            }
            var shift = Definition(use, offset);
            if (shift < 0 || Code[shift] is not { Encoding: Gen5ShaderEncoding.Sop2, Opcode: "SLshlB32" or "SLshl4AddU32",
                Sources: [{ Kind: Gen5OperandKind.ScalarRegister } from, var amount] } op || !Constant(amount, out var c) ||
                op.Opcode == "SLshlB32" && c >= 32) return null;
            var read = Definition(shift, from.Value);
            if (read < 0 || Code[read] is not { Opcode: "VReadfirstlaneB32", Control: null,
                Sources: [{ Kind: Gen5OperandKind.VectorRegister } lane] }) return null;
            var pending = new Stack<int>();
            pending.Push(read);
            HashSet<int> visited = [];
            HashSet<uint> inputs = [];
            while (pending.TryPop(out var cursor))
            {
                if (!visited.Add(cursor)) continue;
                if (cursor == 0) return null;
                foreach (var (origin, target) in _edges)
                    if (target == cursor) pending.Push(origin);
                var ins = Code[cursor - 1];
                if (Gen5IrBranchResolver.IsUnconditionalBranch(ins) || Gen5IrBranchResolver.IsTerminator(ins)) continue;
                if (!Writes(ins, lane)) pending.Push(cursor - 1);
                else if (ins.Destinations.Count == 0 || ins.Destinations[0] != lane) return null;
                else if (ins is { Opcode: "VMovB32", Control: null, Sources: [var literal] } && Constant(literal, out var value))
                    inputs.Add(value);
                else if (ins.Opcode == "VCndmaskB32" && Producer(ins) &&
                    Constant(ins.Sources[0], out var a) && Constant(ins.Sources[1], out var b))
                {
                    inputs.Add(a);
                    inputs.Add(b);
                }
                else return null;
            }
            return inputs.Count is 0 or > 64 ? null : inputs.Select(x =>
                op.Opcode == "SLshlB32" ? x << (int)c : unchecked((x << 4) + c)).ToArray();
        }

        internal uint[]? Read(int use, Gen5Operand source, int depth = 0)
        {
            if (Constant(source, out var literal)) return [literal];
            if (source.Kind != Gen5OperandKind.VectorRegister || depth >= 64) return null;
            for (var i = use - 1; i >= 0; --i)
            {
                var ins = Code[i];
                if (_targets.Contains(i + 1) || Gen5IrBranchResolver.Instance.IsBranch(ins) || ChangesExec(ins))
                {
                    return null;
                }
                if (!Writes(ins, source)) continue;
                if (!Producer(ins) || ins.Destinations[0] != source)
                {
                    return null;
                }
                if (_values.TryGetValue(i, out var known)) return known;
                var a = Read(i, ins.Sources[0], depth + 1);
                if (a is null) return _values[i] = null;
                var b = Read(i, ins.Sources[1], depth + 1);
                if (b is null) return _values[i] = null;
                return _values[i] = Evaluate(ins, a, b);
            }
            return null;
        }
    }

    private static bool ChangesExec(Gen5ShaderInstruction ins) =>
        ins.Opcode.Contains("exec", StringComparison.OrdinalIgnoreCase) ||
        ins.Opcode.StartsWith("VCmpx", StringComparison.Ordinal) ||
        Writes(ins, Gen5Operand.Scalar(126)) || Writes(ins, Gen5Operand.Scalar(127));

    private static bool Writes(Gen5ShaderInstruction ins, Gen5Operand operand)
    {
        if (operand.Kind == Gen5OperandKind.ScalarRegister)
        {
            // VCC can be a temporary between comparisons. Its implicit writes
            // need not appear in Destinations.
            if (operand.Value is 106 or 107 && (ins.Opcode.StartsWith("VCmp", StringComparison.Ordinal) ||
                ins.Opcode.StartsWith("VAdd", StringComparison.Ordinal) || ins.Opcode.StartsWith("VSub", StringComparison.Ordinal) ||
                ins.Opcode.StartsWith("VMad", StringComparison.Ordinal))) return true;
            var extra = ins.Control switch
            {
                Gen5SdwaControl sdwa => sdwa.ScalarDestination,
                Gen5Vop3Control vop3 => vop3.ScalarDestination,
                _ => null,
            };
            if (extra is { } reg && operand.Value >= reg && operand.Value - reg < 2) return true;
        }
        // MIMG describes only the first output in Destinations. In particular,
        // a gather may write four registers with just one Dmask bit selected.
        if (operand.Kind == Gen5OperandKind.VectorRegister && ins.Control is Gen5ImageControl image &&
            operand.Value >= image.VectorData && operand.Value - image.VectorData < 4) return true;
        var width = operand.Kind == Gen5OperandKind.ScalarRegister && ins.Opcode.StartsWith("VCmp", StringComparison.Ordinal)
            ? 2u : ins.DestinationWidth;
        foreach (var dest in ins.Destinations)
            if (dest.Kind == operand.Kind && dest.Value <= operand.Value &&
                operand.Value - dest.Value < width) return true;
        return false;
    }

    private static bool Constant(Gen5Operand operand, out uint value)
    {
        value = operand.Value;
        return operand.Kind == Gen5OperandKind.LiteralConstant ||
            operand is { Kind: Gen5OperandKind.EncodedConstant, Value: >= 128 and <= 208 } &&
            Gen5InlineConstants.TryDecode(operand.Value, out value);
    }

    private static bool Producer(Gen5ShaderInstruction ins) =>
        ins.Destinations is [{ Kind: Gen5OperandKind.VectorRegister }, ..] && ins.Sources.Count >= 2 &&
        // SDWA also encodes two scalar sources in a VOP2. Only full dword
        // inputs and a full overwrite have the ordinary selection semantics.
        ins.Control is null or Gen5Vop3Control { AbsoluteMask: 0, NegateMask: 0, Clamp: false, OutputModifier: 0, OperandSelect: 0 }
            or Gen5SdwaControl { DestinationSelect: 6, Source0Select: 6, Source1Select: 6, ScalarDestination: null,
                AbsoluteMask: 0, NegateMask: 0, Clamp: false, OutputModifier: 0 } &&
        ins.Opcode is "VCndmaskB32" or "VAddI32" or "VAddU32" or "VLshlrevB32" or "VLshrrevB32" or "VAddLshlU32" or "VLshlAddU32";

    private static uint[]? Evaluate(Gen5ShaderInstruction ins, uint[] a, uint[] b)
    {
        const int limit = 256;
        var op = ins.Opcode;
        uint c = 0;
        if (op is "VAddLshlU32" or "VLshlAddU32" && (ins.Sources.Count < 3 || !Constant(ins.Sources[2], out c))) return null;
        if (op == "VCndmaskB32")
        {
            var alternatives = a.Union(b).ToArray();
            return alternatives.Length <= limit ? alternatives : null;
        }
        HashSet<uint> values = [];
        foreach (var x in a)
        foreach (var y in b)
        {
            uint value;
            switch (op)
            {
                case "VAddI32" or "VAddU32": value = unchecked(x + y); break;
                case "VLshlrevB32" when x < 32: value = y << (int)x; break;
                case "VLshrrevB32" when x < 32: value = y >> (int)x; break;
                case "VAddLshlU32" when c < 32: value = unchecked(x + y) << (int)c; break;
                case "VLshlAddU32" when y < 32: value = unchecked((x << (int)y) + c); break;
                default: return null;
            }
            values.Add(value);
            if (values.Count > limit) return null;
        }
        return [.. values];
    }
}
