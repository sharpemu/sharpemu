// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Numerics;
using System.Runtime.CompilerServices;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Resources;

namespace SharpEmu.Libs.Gpu.Buffers;

// Immutable shader facts only. Each interval encloses all results, including 32-bit wrap.
// No descriptor, guest word or per-dispatch address is cached here.
internal static class FiniteAddressWindows
{
    internal readonly record struct Interval(uint Low, uint High);
    private static readonly Interval[] Unknown = [new(0, uint.MaxValue)];
    private static readonly ConditionalWeakTable<ShaderResourcePlan, GuestSpan[]?[]> Cache = new();

    internal static GuestSpan[]? ForHandle(ShaderResourcePlan? plan, uint handle) =>
        plan is { DeviceAddressReadsWindowed: true } && handle < plan.DeviceAddressRanges.Count
            ? Cache.GetValue(plan, Build)[handle] : null;

    internal static bool CanUseGraph(ShaderResourcePlan plan)
    {
        var instructions = plan.Graph.Program.Instructions;
        // The symbolic graph starts with full EXEC. The backend can enter a partial wave.
        // A shader reading that mask can fold it into an apparently constant offset.
        // The graph writes only an image result's first register; the others would keep stale values.
        return !(Gen5ShaderCallLinker.IsLinked(plan.Graph.Program) || instructions.Any(i =>
            i.Control is Gen5ImageControl image && !i.Opcode.StartsWith("ImageStore", StringComparison.Ordinal) &&
                (BitOperations.PopCount(image.Dmask) > 1 || i.Opcode.StartsWith("ImageGather", StringComparison.Ordinal)) ||
            i.Opcode.Contains("exec", StringComparison.OrdinalIgnoreCase) ||
            i.Opcode.Contains("Movrel", StringComparison.OrdinalIgnoreCase) || i.Opcode.Contains("GprIdx", StringComparison.OrdinalIgnoreCase) ||
            i.Opcode is "SSetpcB64" or "SSwappcB64" or "SRfeB64" or "VReadfirstlaneB32" or "VReadlaneB32" or "VWritelaneB32" ||
            i.Sources.Any(s => s is { Kind: Gen5OperandKind.ScalarRegister, Value: 126 or 127 } or
                { Kind: Gen5OperandKind.EncodedConstant, Value: 252 })));
    }

    internal static bool HasSteadyExec(ShaderResourcePlan plan)
    {
        var instructions = plan.Graph.Program.Instructions;
        // A masked vector register write retains the old value in inactive lanes. The uniform
        // value graph alone cannot prove a global VGPR offset when a later EXEC can admit them.
        return !instructions.Any(i => i.Opcode.StartsWith("VCmpx", StringComparison.Ordinal) ||
            i.Opcode is "SSetpcB64" or "SSwappcB64" or "SRfeB64" ||
            i.Opcode.Contains("Movrel", StringComparison.OrdinalIgnoreCase) ||
            i.Destinations.Any(d => d.Kind == Gen5OperandKind.ScalarRegister && d.Value <= 127 && d.Value + i.DestinationWidth > 126) ||
            i.Control is Gen5Vop3Control { ScalarDestination: >= 125 } or Gen5SdwaControl { ScalarDestination: >= 125 });
    }

    internal static ScalarValue? OffsetOf(ShaderResourcePlan plan, DeviceAddressRangePlan range, int index, bool steadyExec)
    {
        var memory = plan.Memory[index];
        return memory.Kind switch
        {
            MemoryResourceKind.ScalarAddress when range.AlignScalarReads && plan.Accesses[index]?.Read is { Operands.Length: 2 } read
                => read.Operands[1],
            MemoryResourceKind.Global when steadyExec && !memory.AddressIsFull && plan.Graph.Program.Instructions.FirstOrDefault(i => i.Pc == memory.Pc)?.Control
                is Gen5GlobalMemoryControl { ScalarAddress: < 125, UsesFlatAddress: false } => plan.Accesses[index]?.Offset,
            _ => null,
        };
    }

    private static GuestSpan[]?[] Build(ShaderResourcePlan plan)
    {
        var result = new GuestSpan[]?[plan.DeviceAddressRanges.Count];
        if (!CanUseGraph(plan)) return result;
        var steadyExec = HasSteadyExec(plan);
        foreach (var range in plan.DeviceAddressRanges)
        {
            if (range.Bounded || range.Written || !range.Plannable) continue;
            var spans = new List<GuestSpan>();
            foreach (var index in range.MemoryIndices)
            {
                var memory = plan.Memory[index];
                var offset = OffsetOf(plan, range, index, steadyExec);
                if (memory.Access != MemoryAccess.Read || offset is null || !AddAccess(spans, offset, memory, range, plan.DeviceAddressWindowBytes))
                {
                    spans.Clear();
                    break;
                }
            }
            if (spans.Count != 0)
            {
                spans.Sort(static (a, b) => a.Address.CompareTo(b.Address));
                var last = 0;
                for (var i = 1; i < spans.Count; i++)
                {
                    var prior = spans[last];
                    if (spans[i].Address <= prior.End)
                        spans[last] = new(prior.Address, Math.Max(prior.End, spans[i].End) - prior.Address);
                    else spans[++last] = spans[i];
                }
                result[range.Handle] = spans.GetRange(0, last + 1).ToArray();
            }
        }
        return result;
    }

    private static bool AddAccess(List<GuestSpan> spans, ScalarValue offset, MemoryAccessInfo memory,
        DeviceAddressRangePlan range, ulong windowBytes)
    {
        var displacement = (long)unchecked((int)memory.Offset) - Math.Min(0, range.FirstByte);
        var width = Math.Max((memory.DataBits + 7) / 8, 1u) * Math.Max(memory.DataDwords, 1u);
        var budget = 512;
        foreach (var interval in Bounds(offset, ref budget))
        {
            if ((ulong)interval.High - interval.Low >= DeviceAddressRangePlanner.MaxRangeBytes) return false;
            // EvaluateRange aligns the base of a scalar-only handle down. Include both the
            // effective dword's rounding and the possible difference from the aligned base.
            var first = (ulong)Math.Max(0, displacement + interval.Low - 3);
            var end = displacement + interval.High + width + 3;
            if (end <= 0 || (ulong)end <= first || (ulong)end > windowBytes) return false;
            spans.Add(new(first, (ulong)end - first));
        }
        return true;
    }

    internal static Interval[] Bounds(ScalarValue value, ref int budget, int depth = 0)
    {
        if (--budget < 0 || depth > 24 || value.Type != ScalarValueType.U32) return Unknown;
        if (value.IsConstant) return [new(value.ConstantU32, value.ConstantU32)];
        var operands = value.Operands;
        if (value.Kind is ScalarValueKind.Select or ScalarValueKind.Phi)
        {
            var alternatives = new List<Interval>();
            for (var i = value.Kind == ScalarValueKind.Select ? 1 : 0; i < operands.Length; ++i)
            {
                var part = Bounds(operands[i], ref budget, depth + 1);
                if (ReferenceEquals(part, Unknown)) return Unknown;
                alternatives.AddRange(part);
            }
            return Merge(alternatives);
        }
        if (value.Kind != ScalarValueKind.Operation) return Unknown;
        if (value.Operation is ScalarOperation.FindLowestBit32 or ScalarOperation.FindHighestBit32)
            return [new(0, 31), new(uint.MaxValue, uint.MaxValue)];
        if (value.Operation == ScalarOperation.BitCount32) return [new(0, 32)];
        if (value.Operation == ScalarOperation.BitFieldUExtract && operands is [_, { IsConstant: true } pos, { IsConstant: true } width] &&
            width.ConstantU32 < 32 && pos.ConstantU32 <= 32 - width.ConstantU32)
            return [new(0, (1u << (int)width.ConstantU32) - 1)];
        if (operands.Length != 2) return Unknown;
        var left = Bounds(operands[0], ref budget, depth + 1);
        var right = Bounds(operands[1], ref budget, depth + 1);
        // Bias signed comparisons into unsigned order, splitting at the sign boundary.
        var signed = value.Operation is ScalarOperation.SMin32 or ScalarOperation.SMax32;
        if (signed) { left = Bias(left); right = Bias(right); }
        if (left.Length * right.Length > 128) return Unknown;
        var ranges = new List<Interval>();
        foreach (var a in left)
        foreach (var b in right)
        {
            switch (value.Operation)
            {
                case ScalarOperation.UMin32 or ScalarOperation.SMin32:
                    ranges.Add(new(Math.Min(a.Low, b.Low), Math.Min(a.High, b.High))); break;
                case ScalarOperation.UMax32 or ScalarOperation.SMax32:
                    ranges.Add(new(Math.Max(a.Low, b.Low), Math.Max(a.High, b.High))); break;
                case ScalarOperation.And32:
                    // A constant sparse mask can select two distant tables.
                    var mask = a.Low == a.High ? a.Low : b.Low == b.High ? b.Low : uint.MaxValue;
                    if (System.Numerics.BitOperations.PopCount(mask) <= 5)
                    {
                        var sub = mask;
                        while (true)
                        {
                            ranges.Add(new(sub, sub));
                            if (sub == 0) break;
                            sub = (sub - 1) & mask;
                        }
                    }
                    else ranges.Add(new(0, Math.Min(a.High, b.High)));
                    break;
                case ScalarOperation.IAdd32:
                    AddModulo(ranges, (ulong)a.Low + b.Low, (ulong)a.High + b.High); break;
                case ScalarOperation.ISub32:
                    AddModulo(ranges, (1ul << 32) + a.Low - b.High, (1ul << 32) + a.High - b.Low); break;
                case ScalarOperation.IMul32:
                    AddModulo(ranges, (ulong)a.Low * b.Low, (ulong)a.High * b.High); break;
                case ScalarOperation.ShiftLeft32 when b.Low == b.High:
                    AddModulo(ranges, (ulong)a.Low << (int)(b.Low & 31), (ulong)a.High << (int)(b.Low & 31)); break;
                case ScalarOperation.ShiftRightLogical32 when b.Low == b.High:
                    ranges.Add(new(a.Low >> (int)(b.Low & 31), a.High >> (int)(b.Low & 31))); break;
                case ScalarOperation.Or32 or ScalarOperation.Xor32 when a.Low == a.High && b.Low == b.High:
                    var bits = value.Operation == ScalarOperation.Or32 ? a.Low | b.Low : a.Low ^ b.Low;
                    ranges.Add(new(bits, bits)); break;
                default: return Unknown;
            }
        }
        var merged = Merge(ranges);
        return signed ? Bias(merged) : merged;
    }

    private static Interval[] Bias(Interval[] intervals)
    {
        var result = new List<Interval>();
        foreach (var part in intervals) AddModulo(result, (1ul << 31) + part.Low, (1ul << 31) + part.High);
        return Merge(result);
    }

    private static void AddModulo(List<Interval> result, ulong low, ulong high)
    {
        if (high - low >= uint.MaxValue) result.Add(Unknown[0]);
        else if ((uint)low <= (uint)high) result.Add(new((uint)low, (uint)high));
        else { result.Add(new(0, (uint)high)); result.Add(new((uint)low, uint.MaxValue)); }
    }

    private static Interval[] Merge(List<Interval> ranges)
    {
        if (ranges.Count == 0) return Unknown;
        ranges.Sort(static (a, b) => a.Low.CompareTo(b.Low));
        var last = 0;
        for (var i = 1; i < ranges.Count; i++)
        {
            var previous = ranges[last];
            if (ranges[i].Low <= (ulong)previous.High + 1)
                ranges[last] = new(previous.Low, Math.Max(previous.High, ranges[i].High));
            else ranges[++last] = ranges[i];
        }
        if (last >= 64 || ranges[0] == Unknown[0]) return Unknown;
        return ranges.GetRange(0, last + 1).ToArray();
    }
}
